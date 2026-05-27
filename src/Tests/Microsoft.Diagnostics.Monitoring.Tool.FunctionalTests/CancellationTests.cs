// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Diagnostics.Monitoring.Options;
using Microsoft.Diagnostics.Monitoring.TestCommon;
using Microsoft.Diagnostics.Monitoring.TestCommon.Options;
using Microsoft.Diagnostics.Monitoring.TestCommon.Runners;
using Microsoft.Diagnostics.Monitoring.Tool.FunctionalTests.Fixtures;
using Microsoft.Diagnostics.Monitoring.Tool.FunctionalTests.HttpApi;
using Microsoft.Diagnostics.Monitoring.Tool.FunctionalTests.Runners;
using Microsoft.Diagnostics.Monitoring.WebApi;
using Microsoft.Diagnostics.Monitoring.WebApi.Models;
using Microsoft.Diagnostics.Tools.Monitor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Diagnostics.Monitoring.Tool.FunctionalTests
{
    [TargetFrameworkMonikerTrait(TargetFrameworkMonikerExtensions.CurrentTargetFrameworkMoniker)]
    [Collection(DefaultCollectionFixture.Name)]
    public class CancellationTests
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ITestOutputHelper _outputHelper;
        private readonly TemporaryDirectory _tempDirectory;

        private const string FileProviderName = "files";

        public CancellationTests(ITestOutputHelper outputHelper, ServiceProviderFixture serviceProviderFixture)
        {
            _httpClientFactory = serviceProviderFixture.ServiceProvider.GetService<IHttpClientFactory>();
            _outputHelper = outputHelper;
            _tempDirectory = new(outputHelper);
        }

        /// <summary>
        /// Verifies that disconnecting the client while a long-running trace is being
        /// streamed aborts the collection cleanly: the server does not crash, the target
        /// process remains discoverable, and a subsequent short trace can still succeed.
        /// </summary>
        [Theory]
        [InlineData(DiagnosticPortConnectionMode.Connect)]
        [InlineData(DiagnosticPortConnectionMode.Listen)]
        public Task Trace_ClientDisconnect_AbortsCollection(DiagnosticPortConnectionMode mode)
        {
            return ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                mode,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;
                    _ = await apiClient.GetProcessWithRetryAsync(_outputHelper, pid: processId);

                    // Start a long trace (60 seconds) and disconnect after 1 second.
                    // The CancellationToken passed to CaptureTraceAsync only governs
                    // sending the initial request; disposing the ResponseStreamHolder
                    // aborts the underlying HTTP connection and triggers
                    // HttpContext.RequestAborted on the server.
                    ResponseStreamHolder holder = await apiClient.CaptureTraceAsync(
                        processId,
                        TimeSpan.FromSeconds(60),
                        TraceProfile.Cpu,
                        CancellationToken.None);
                    Assert.NotNull(holder);
                    Assert.Equal(HttpStatusCode.OK, holder.Response.StatusCode);

                    await Task.Delay(TimeSpan.FromSeconds(1));
                    holder.Dispose();

                    // Give the server time to observe the disconnect and clean up.
                    await Task.Delay(TimeSpan.FromSeconds(2));

                    // Verify the server is still responsive and the process still discoverable.
                    ProcessInfo processInfo = await apiClient.GetProcessWithRetryAsync(_outputHelper, pid: processId);
                    Assert.NotNull(processInfo);

                    // Verify the server can still handle a new (short) trace request.
                    using ResponseStreamHolder shortHolder = await apiClient.CaptureTraceAsync(
                        processId,
                        TimeSpan.FromSeconds(2),
                        TraceProfile.Cpu,
                        CancellationToken.None);
                    Assert.Equal(HttpStatusCode.OK, shortHolder.Response.StatusCode);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
        }

        /// <summary>
        /// Verifies that disconnecting the client while logs are being streamed (60s
        /// duration) aborts the collection cleanly: the server continues to run and
        /// the target process remains accessible.
        /// </summary>
        [Theory]
        [InlineData(DiagnosticPortConnectionMode.Connect)]
        [InlineData(DiagnosticPortConnectionMode.Listen)]
        public Task Logs_ClientDisconnect_AbortsCollection(DiagnosticPortConnectionMode mode)
        {
            return ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                mode,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;
                    _ = await apiClient.GetProcessWithRetryAsync(_outputHelper, pid: processId);

                    // Start long-running logs capture and simulate a client disconnect.
                    ResponseStreamHolder holder = await apiClient.CaptureLogsAsync(
                        processId,
                        duration: TimeSpan.FromSeconds(60),
                        logLevel: LogLevel.Information,
                        logFormat: LogFormat.NewlineDelimitedJson,
                        token: CancellationToken.None);
                    Assert.NotNull(holder);
                    Assert.Equal(HttpStatusCode.OK, holder.Response.StatusCode);

                    await Task.Delay(TimeSpan.FromSeconds(1));
                    holder.Dispose();

                    // Give the server time to observe the disconnect.
                    await Task.Delay(TimeSpan.FromSeconds(2));

                    // Server and process should still be healthy.
                    ProcessInfo processInfo = await apiClient.GetProcessWithRetryAsync(_outputHelper, pid: processId);
                    Assert.NotNull(processInfo);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
        }

        /// <summary>
        /// Verifies that after a dump completes successfully, the server's
        /// <c>DumpTempFolder</c> contains no leftover temporary files. The
        /// <see cref="DumpService"/> wraps the file in an
        /// <c>AutoDeleteFileStream</c> (FileOptions.DeleteOnClose) so that the
        /// temporary dump file is removed once the HTTP response stream is consumed.
        /// </summary>
        [Theory]
        [InlineData(DiagnosticPortConnectionMode.Connect, DumpType.WithHeap)]
        [InlineData(DiagnosticPortConnectionMode.Connect, DumpType.Mini)]
        [InlineData(DiagnosticPortConnectionMode.Listen, DumpType.WithHeap)]
        [InlineData(DiagnosticPortConnectionMode.Listen, DumpType.Mini)]
        public Task Dump_Completed_CleansUpTempFolder(DiagnosticPortConnectionMode mode, DumpType type)
        {
            string? dumpTempFolder = null;

            return ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                mode,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;
                    _ = await apiClient.GetProcessWithRetryAsync(_outputHelper, pid: processId);

                    Assert.NotNull(dumpTempFolder);

                    // Perform a dump and consume the entire response stream.
                    using ResponseStreamHolder holder = await RetryUtilities.RetryAsync(
                        func: async () =>
                        {
                            ResponseStreamHolder h = await apiClient.CaptureDumpAsync(
                                processId, type, CancellationToken.None);
                            Assert.NotNull(h);
                            h.Response.EnsureSuccessStatusCode();
                            return h;
                        },
                        shouldRetry: (Exception e) =>
                            (e is HttpRequestException re) && re.StatusCode == HttpStatusCode.BadRequest,
                        outputHelper: _outputHelper);

                    // Read the dump stream to completion so the server's AutoDeleteFileStream
                    // is disposed and the temporary file is deleted.
                    byte[] buffer = new byte[8192];
                    int read;
                    while ((read = await holder.Stream.ReadAsync(buffer, 0, buffer.Length)) > 0) { }

                    // Wait briefly to let the server finish disposal.
                    await Task.Delay(TimeSpan.FromSeconds(1));

                    // The DumpTempFolder must be empty: no orphaned temporary files.
                    if (Directory.Exists(dumpTempFolder))
                    {
                        string[] remainingFiles = Directory.GetFiles(dumpTempFolder);
                        Assert.Empty(remainingFiles);
                    }

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: runner =>
                {
                    dumpTempFolder = Path.Combine(runner.TempPath, "Dumps");
                    Assert.False(Directory.Exists(dumpTempFolder), "Dump temp folder should not pre-exist.");
                    runner.ConfigurationFromEnvironment.SetDumpTempFolder(dumpTempFolder);
                });
        }

        /// <summary>
        /// Verifies that cancelling a dump operation via the operations API (egress
        /// path) leaves the server's <c>DumpTempFolder</c> empty. This exercises the
        /// <c>DumpService</c> cancellation code path: when the linked cancellation
        /// token fires mid-collection, the temporary dump file is cleaned up via
        /// <c>TryDeleteFile</c> (or a <c>ContinueWith</c> on Windows where the
        /// underlying <c>Dumper.CollectDumpAsync</c> cannot be aborted).
        /// </summary>
        [Fact]
        public Task Dump_EgressCancel_CleansUpTempFolder()
        {
            string? dumpTempFolder = null;

            return ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;
                    _ = await apiClient.GetProcessWithRetryAsync(_outputHelper, pid: processId);

                    Assert.NotNull(dumpTempFolder);

                    // Start a dump via the egress path. If the dump finishes before we
                    // manage to cancel it, the operation state will be Succeeded; if we
                    // cancel in time it will be Cancelled. In both scenarios the
                    // DumpTempFolder must be empty afterward.
                    OperationResponse response = await apiClient.EgressDumpAsync(
                        processId, DumpType.WithHeap, FileProviderName);
                    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

                    // Poll until the operation is no longer Starting.
                    OperationStatusResponse status;
                    do
                    {
                        status = await apiClient.GetOperationStatus(response.OperationUri);
                        if (status.OperationStatus.Status == OperationState.Starting)
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(100));
                        }
                    } while (status.OperationStatus.Status == OperationState.Starting);

                    // Attempt to cancel. If the operation already completed successfully,
                    // a BadRequest is returned — that is acceptable for this test.
                    try
                    {
                        await apiClient.CancelEgressOperation(response.OperationUri);
                    }
                    catch (ValidationProblemDetailsException)
                    {
                        // Already finished before cancel; not a test failure.
                    }

                    // Wait for any background cleanup (ContinueWith on Windows).
                    await Task.Delay(TimeSpan.FromSeconds(3));

                    // The DumpTempFolder must be empty: no orphaned temporary files.
                    if (Directory.Exists(dumpTempFolder))
                    {
                        string[] remainingFiles = Directory.GetFiles(dumpTempFolder);
                        Assert.Empty(remainingFiles);
                    }

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: runner =>
                {
                    dumpTempFolder = Path.Combine(runner.TempPath, "Dumps");
                    runner.ConfigurationFromEnvironment.SetDumpTempFolder(dumpTempFolder);
                    runner.WriteKeyPerValueConfiguration(
                        new RootOptions().AddFileSystemEgress(FileProviderName, _tempDirectory.FullName));
                });
        }

        /// <summary>
        /// Verifies that cancelling a dump before the HTTP request is issued
        /// (pre-cancelled token) raises <see cref="OperationCanceledException"/>
        /// without ever contacting the server.
        /// </summary>
        [Theory]
        [InlineData(DiagnosticPortConnectionMode.Connect)]
        [InlineData(DiagnosticPortConnectionMode.Listen)]
        public Task Dump_PreCancelledToken_ThrowsImmediately(DiagnosticPortConnectionMode mode)
        {
            return ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                mode,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;
                    _ = await apiClient.GetProcessWithRetryAsync(_outputHelper, pid: processId);

                    using CancellationTokenSource cts = new();
                    cts.Cancel();

                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        apiClient.CaptureDumpAsync(processId, DumpType.WithHeap, cts.Token));

                    // Server must still be alive.
                    ProcessInfo info = await apiClient.GetProcessWithRetryAsync(_outputHelper, pid: processId);
                    Assert.NotNull(info);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
        }
    }
}
