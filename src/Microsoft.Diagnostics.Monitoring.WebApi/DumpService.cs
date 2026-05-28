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

            // Guaranteed to not be null by StoragePostConfigureOptions.PostConfigure.
            string dumpTempFolder = _storageOptions.CurrentValue.DumpTempFolder!;

            // Ensure folder exists before issue command.
            if (!Directory.Exists(dumpTempFolder))
            {
                Directory.CreateDirectory(dumpTempFolder);
            }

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
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    // Windows semantics: Dumper.CollectDumpAsync is a synchronous P/Invoke that
                    // does NOT accept a CancellationToken and cannot be interrupted mid-generation.
                    // Cancellation semantics are "request fast cancel + background completion + file cleanup":
                    //   1. The call is offloaded to the thread pool so cancellation unblocks the caller.
                    //   2. If cancelled while the native dump is still running, the caller receives
                    //      OperationCanceledException immediately (the operation is marked Cancelled).
                    //   3. The native dump continues to completion in the background — it cannot be killed.
                    //   4. A continuation deletes the temp file once the native dump finishes writing,
                    //      so no orphaned file remains on disk.
                    Process process = Process.GetProcessById(endpointInfo.ProcessId);
                    using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    Task dumpTask = Task.Run(() => Dumper.CollectDumpAsync(process, dumpFilePath, dumpType), linkedCts.Token);
                    try
                    {
                        await dumpTask.WaitAsync(token);
                    }
                    catch (OperationCanceledException) when (!dumpTask.IsCompleted)
                    {
                        // Native dump is still running in the background after cancellation.
                        // Schedule cleanup: when the native dump eventually completes, delete
                        // the temp file since the caller is no longer interested.
                        _ = dumpTask.ContinueWith(static (_, state) =>
                        {
                            string path = (string)state!;
                            try { if (File.Exists(path)) File.Delete(path); }
                            catch { }
                        }, dumpFilePath, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                        throw;
                    }
                }
                else
                {
                    var client = new DiagnosticsClient(endpointInfo.Endpoint);
                    await client.WriteDumpAsync(dumpType, dumpFilePath, logDumpGeneration: false, token);
                }
            }
            catch
            {
                // On any failure (including cancellation), attempt to delete the temp dump file
                // since it won't have an AutoDeleteFileStream to clean it up.
                try
                {
                    if (File.Exists(dumpFilePath))
                    {
                        File.Delete(dumpFilePath);
                    }
                }
                catch
                {
                    // Best effort cleanup - the startup cleanup service will handle orphans
                }
                throw;
            }
            finally
            {
                operationRegistration?.Dispose();
            }

            return new AutoDeleteFileStream(dumpFilePath);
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
