// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Extensions.Options;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Diagnostics.Monitoring.WebApi
{
    internal class DumpService : IDumpService
    {
        private readonly OperationTrackerService _operationTrackerService;
        private readonly IOptionsMonitor<DiagnosticPortOptions> _portOptions;
        private readonly IOptionsMonitor<StorageOptions> _storageOptions;

        public DumpService(
            IOptionsMonitor<StorageOptions> storageOptions,
            IOptionsMonitor<DiagnosticPortOptions> portOptions,
            OperationTrackerService operationTrackerService)
        {
            _portOptions = portOptions ?? throw new ArgumentNullException(nameof(portOptions));
            _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(StorageOptions));
            _operationTrackerService = operationTrackerService ?? throw new ArgumentNullException(nameof(operationTrackerService));
        }

        public async Task<Stream> DumpAsync(IEndpointInfo endpointInfo, Models.DumpType mode, CancellationToken token)
        {
            if (endpointInfo == null)
            {
                throw new ArgumentNullException(nameof(endpointInfo));
            }

            // Read current options once to ensure consistency throughout the operation.
            StorageOptions options = _storageOptions.CurrentValue;

            // Guaranteed to not be null by StoragePostConfigureOptions.PostConfigure.
            string dumpTempFolder = options.DumpTempFolder!;

            // Ensure folder exists before issue command.
            if (!Directory.Exists(dumpTempFolder))
            {
                Directory.CreateDirectory(dumpTempFolder);
            }

            // Link the caller's cancellation token with the configured server-side timeout.
            // If OperationTimeoutSeconds is null or negative (-1), no timeout is applied.
            int? timeoutSeconds = options.OperationTimeoutSeconds;
            using CancellationTokenSource? timeoutCts = (timeoutSeconds.HasValue && timeoutSeconds.Value >= 0)
                ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds.Value))
                : null;
            using CancellationTokenSource? linkedCts = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token)
                : null;
            CancellationToken effectiveToken = linkedCts?.Token ?? token;

            string dumpFilePath = Path.Combine(dumpTempFolder, FormattableString.Invariant($"{Guid.NewGuid()}_{endpointInfo.ProcessId}"));
            DumpType dumpType = MapDumpType(mode);

            IDisposable? operationRegistration = null;
            // Only track operation status for endpoints from a listening server because:
            // 1) Each process only ever has a single instance of an IEndpointInfo
            // 2) Only the listening server will query the dump service for the operation status of an endpoint.
            if (IsListenMode)
            {
                // This is a quick fix to prevent the polling algorithm in the ServerEndpointInfoSource
                // from removing IEndpointInfo instances when they don't respond in a timely manner to
                // a dump operation causing the runtime to temporarily be unresponsive. Long term, this
                // concept should be folded into RequestLimitTracker with registered endpoint information
                // and allowing to query the status of an endpoint for a given artifact.
                operationRegistration = _operationTrackerService.Register(endpointInfo);
            }

            try
            {
                token.ThrowIfCancellationRequested();

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    // Get the process
                    Process process = Process.GetProcessById(endpointInfo.ProcessId);
                    // Dumper.CollectDumpAsync does not accept a cancellation token; use
                    // WaitAsync(token) so the caller observes the token immediately.
                    Task dumpTask = Dumper.CollectDumpAsync(process, dumpFilePath, dumpType);
                    try
                    {
                        await dumpTask.WaitAsync(token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        // The Windows dump cannot be aborted mid-collection. Register a
                        // continuation that cleans up the temp file once the underlying
                        // dump task eventually completes (whether successfully or not).
                        // The returned task is fire-and-forget and intentionally not awaited.
                        _ = dumpTask.ContinueWith(
                            static (_, state) => TryDeleteFile((string)state!),
                            dumpFilePath,
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                        throw;
                    }
                }
                else
                {
                    var client = new DiagnosticsClient(endpointInfo.Endpoint);
                    await client.WriteDumpAsync(dumpType, dumpFilePath, logDumpGeneration: false, token);
                }
            }
            catch (Exception)
            {
                // Clean up the dump temp file on any failure (cancellation, target process
                // gone, I/O error, etc.). On the success path the AutoDeleteFileStream
                // wrapper handles deletion via FileOptions.DeleteOnClose.
                TryDeleteFile(dumpFilePath);
                throw;
            }
            finally
            {
                operationRegistration?.Dispose();
            }

            return new AutoDeleteFileStream(dumpFilePath);
        }

        /// <summary>
        /// Best-effort deletion of a file. Used to clean up dump temp files when the dump
        /// operation fails or is cancelled before the <see cref="AutoDeleteFileStream"/> can
        /// be created. Silently swallows exceptions because on Windows the file may still be
        /// locked by a non-cancellable <c>Dumper.CollectDumpAsync</c> that completed in the
        /// background after a <c>WaitAsync(token)</c> timeout — in that scenario, the
        /// <c>ContinueWith</c> registered above will perform the cleanup.
        /// </summary>
        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        private bool IsListenMode => _portOptions.CurrentValue.GetConnectionMode() == DiagnosticPortConnectionMode.Listen;

        /// <summary>
        /// We want to make sure we destroy files we finish streaming.
        /// We want to make sure that we stream out files since we compress on the fly; the size cannot be known upfront.
        /// CONSIDER The above implies knowledge of how the file is used by the rest api.
        /// </summary>
        private sealed class AutoDeleteFileStream : FileStream
        {
            public AutoDeleteFileStream(string path) : base(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete,
                StreamDefaults.BufferSize, FileOptions.DeleteOnClose)
            {
            }

            public override bool CanSeek => false;
        }

        private static DumpType MapDumpType(Models.DumpType dumpType)
        {
            switch (dumpType)
            {
                case Models.DumpType.Full:
                    return DumpType.Full;
                case Models.DumpType.WithHeap:
                    return DumpType.WithHeap;
                case Models.DumpType.Triage:
                    return DumpType.Triage;
                case Models.DumpType.Mini:
                    return DumpType.Normal;
                default:
                    throw new ArgumentException(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            Strings.ErrorMessage_UnexpectedType,
                            nameof(DumpType),
                            dumpType),
                        nameof(dumpType));
            }
        }


    }
}
