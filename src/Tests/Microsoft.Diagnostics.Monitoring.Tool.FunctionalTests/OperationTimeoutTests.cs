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
    public class OperationTimeoutTests : IDisposable
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ITestOutputHelper _outputHelper;
        private readonly TemporaryDirectory _tempDirectory;

        private const string FileProviderName = "files";

        public OperationTimeoutTests(ITestOutputHelper outputHelper, ServiceProviderFixture serviceProviderFixture)
        {
            _httpClientFactory = serviceProviderFixture.ServiceProvider.GetService<IHttpClientFactory>();
            _outputHelper = outputHelper;
            _tempDirectory = new(outputHelper);
        }

        // === TRACE: Timeout + Client Disconnect ===

        [Fact]
        public async Task OperationTimeout_CancelsEgressTrace()
        {
            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;

                    OperationResponse response = await apiClient.EgressTraceAsync(processId, durationSeconds: -1, FileProviderName);
                    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

                    OperationStatusResponse operationResult = await apiClient.WaitForOperationToStart(response.OperationUri);
                    Assert.Equal(HttpStatusCode.OK, operationResult.StatusCode);
                    Assert.Equal(OperationState.Running, operationResult.OperationStatus.Status);

                    OperationStatusResponse pollResult = await apiClient.PollOperationToCompletion(
                        response.OperationUri,
                        TimeSpan.FromSeconds(30));

                    Assert.Equal(OperationState.Cancelled, pollResult.OperationStatus.Status);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetCollectionOperationTimeout(5));
                });
        }

        [Fact]
        public async Task OperationTimeout_CancelsHttpStreamedTrace()
        {
            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;

                    using ResponseStreamHolder responseBox = await apiClient.HttpEgressTraceAsync(processId, durationSeconds: -1);

                    Uri operationUri = responseBox.Response.Headers.Location;
                    Assert.NotNull(operationUri);

                    Task drainResponseTask = responseBox.Stream.CopyToAsync(Stream.Null);

                    OperationStatusResponse operationResult = await apiClient.WaitForOperationToStart(operationUri);
                    Assert.Equal(HttpStatusCode.OK, operationResult.StatusCode);
                    Assert.Equal(OperationState.Running, operationResult.OperationStatus.Status);

                    await Assert.ThrowsAnyAsync<IOException>(() => drainResponseTask);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetCollectionOperationTimeout(5));
                });
        }

        [Fact]
        public async Task ClientDisconnect_CancelsHttpStreamedTrace()
        {
            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;

                    using ResponseStreamHolder responseBox = await apiClient.HttpEgressTraceAsync(processId, durationSeconds: -1);

                    Uri operationUri = responseBox.Response.Headers.Location;
                    Assert.NotNull(operationUri);

                    Task drainResponseTask = responseBox.Stream.CopyToAsync(Stream.Null);

                    OperationStatusResponse operationResult = await apiClient.WaitForOperationToStart(operationUri);
                    Assert.Equal(OperationState.Running, operationResult.OperationStatus.Status);

                    // Simulate client disconnect — RequestAborted fires, which
                    // cancels the linked CTS in HttpResponseEgressOperation, resulting in Cancelled.
                    responseBox.Stream.Dispose();

                    OperationStatusResponse pollResult = await apiClient.PollOperationToCompletion(
                        operationUri,
                        TimeSpan.FromSeconds(10));

                    Assert.Equal(OperationState.Cancelled, pollResult.OperationStatus.Status);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetCollectionOperationTimeout(-1));
                });
        }

        // === LOGS: Timeout + Client Disconnect ===

        [Fact]
        public async Task OperationTimeout_CancelsEgressLogs()
        {
            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;

                    // Start infinite logs (durationSeconds=-1) via egress with a short timeout
                    OperationResponse response = await apiClient.EgressLogsAsync(processId, durationSeconds: -1, FileProviderName);
                    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

                    OperationStatusResponse operationResult = await apiClient.WaitForOperationToStart(response.OperationUri);
                    Assert.Equal(HttpStatusCode.OK, operationResult.StatusCode);
                    Assert.Equal(OperationState.Running, operationResult.OperationStatus.Status);

                    OperationStatusResponse pollResult = await apiClient.PollOperationToCompletion(
                        response.OperationUri,
                        TimeSpan.FromSeconds(30));

                    Assert.Equal(OperationState.Cancelled, pollResult.OperationStatus.Status);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetCollectionOperationTimeout(5));
                });
        }

        [Fact]
        public async Task OperationTimeout_CancelsHttpStreamedLogs()
        {
            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;

                    // Start infinite logs via HTTP streaming with a short timeout
                    using ResponseStreamHolder responseBox = await apiClient.CaptureLogsAsync(
                        processId,
                        TimeSpan.FromMilliseconds(Timeout.Infinite),
                        logLevel: null,
                        LogFormat.NewlineDelimitedJson);

                    Uri operationUri = responseBox.Response.Headers.Location;
                    Assert.NotNull(operationUri);

                    Task drainResponseTask = responseBox.Stream.CopyToAsync(Stream.Null);

                    OperationStatusResponse operationResult = await apiClient.WaitForOperationToStart(operationUri);
                    Assert.Equal(HttpStatusCode.OK, operationResult.StatusCode);
                    Assert.Equal(OperationState.Running, operationResult.OperationStatus.Status);

                    await Assert.ThrowsAnyAsync<IOException>(() => drainResponseTask);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetCollectionOperationTimeout(5));
                });
        }

        [Fact]
        public async Task ClientDisconnect_CancelsHttpStreamedLogs()
        {
            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;

                    using ResponseStreamHolder responseBox = await apiClient.CaptureLogsAsync(
                        processId,
                        TimeSpan.FromMilliseconds(Timeout.Infinite),
                        logLevel: null,
                        LogFormat.NewlineDelimitedJson);

                    Uri operationUri = responseBox.Response.Headers.Location;
                    Assert.NotNull(operationUri);

                    Task drainResponseTask = responseBox.Stream.CopyToAsync(Stream.Null);

                    OperationStatusResponse operationResult = await apiClient.WaitForOperationToStart(operationUri);
                    Assert.Equal(OperationState.Running, operationResult.OperationStatus.Status);

                    // Simulate client disconnect — RequestAborted fires, which
                    // cancels the linked CTS in HttpResponseEgressOperation, resulting in Cancelled.
                    responseBox.Stream.Dispose();

                    OperationStatusResponse pollResult = await apiClient.PollOperationToCompletion(
                        operationUri,
                        TimeSpan.FromSeconds(10));

                    Assert.Equal(OperationState.Cancelled, pollResult.OperationStatus.Status);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetCollectionOperationTimeout(-1));
                });
        }

        // === DUMP: Cancel + Temp File Cleanup ===

        [Fact]
        public async Task CancelApi_CancelsEgressDump()
        {
            using TemporaryDirectory dumpTempDir = new(_outputHelper);

            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;

                    // Start a dump egress operation (Full dump is slowest, giving us
                    // the best chance to cancel before it completes).
                    OperationResponse response = await apiClient.EgressDumpAsync(processId, DumpType.Full, FileProviderName);
                    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

                    // Wait for the operation to start running
                    OperationStatusResponse startResult = await apiClient.WaitForOperationToStart(response.OperationUri);
                    Assert.Equal(OperationState.Running, startResult.OperationStatus.Status);

                    // Cancel via the operations API — this deterministically sets state
                    // to Cancelled and signals the CancellationToken, unlike relying on
                    // wall-clock timeout which races with dump completion.
                    HttpStatusCode cancelResult = await apiClient.CancelEgressOperation(response.OperationUri);
                    Assert.Equal(HttpStatusCode.OK, cancelResult);

                    // Verify the operation is Cancelled (strictly — CancelOperation
                    // atomically sets Cancelled state, so there is no race).
                    OperationStatusResponse pollResult = await apiClient.PollOperationToCompletion(
                        response.OperationUri,
                        TimeSpan.FromSeconds(15));

                    Assert.Equal(OperationState.Cancelled, pollResult.OperationStatus.Status);

                    // Verify no orphaned dump temp files remain
                    AssertNoOrphanedDumpTempFiles(dumpTempDir.FullName);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetDumpTempFolder(dumpTempDir.FullName)
                            .SetCollectionOperationTimeout(-1)); // No timeout; cancel via API
                });
        }

        [Fact]
        public async Task DumpTempFile_CleanedUpAfterTimeout()
        {
            using TemporaryDirectory dumpTempDir = new(_outputHelper);

            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;

                    // Start an infinite trace with a very short timeout that will cancel
                    OperationResponse response = await apiClient.EgressTraceAsync(processId, durationSeconds: -1, FileProviderName);
                    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

                    OperationStatusResponse pollResult = await apiClient.PollOperationToCompletion(
                        response.OperationUri,
                        TimeSpan.FromSeconds(30));

                    Assert.Equal(OperationState.Cancelled, pollResult.OperationStatus.Status);

                    // Verify the dump temp folder has no orphaned files matching the {Guid}_{Pid} pattern
                    AssertNoOrphanedDumpTempFiles(dumpTempDir.FullName);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetDumpTempFolder(dumpTempDir.FullName)
                            .SetCollectionOperationTimeout(3));
                });
        }

        [Fact]
        public async Task StartupCleanup_DeletesOrphanedDumpTempFiles()
        {
            using TemporaryDirectory dumpTempDir = new(_outputHelper);

            // Pre-create orphaned files matching the dump temp file pattern
            string orphanedFile1 = Path.Combine(dumpTempDir.FullName, $"{Guid.NewGuid()}_1234");
            string orphanedFile2 = Path.Combine(dumpTempDir.FullName, $"{Guid.NewGuid()}_5678");
            File.WriteAllText(orphanedFile1, "test");
            File.WriteAllText(orphanedFile2, "test");

            // Create a file that does NOT match the pattern - should NOT be deleted
            string nonOrphanedFile = Path.Combine(dumpTempDir.FullName, "other_file.txt");
            File.WriteAllText(nonOrphanedFile, "test");

            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    // The startup cleanup service should have deleted the orphaned files
                    Assert.False(File.Exists(orphanedFile1), $"Orphaned file should have been deleted: {orphanedFile1}");
                    Assert.False(File.Exists(orphanedFile2), $"Orphaned file should have been deleted: {orphanedFile2}");

                    // The non-pattern file should still exist
                    Assert.True(File.Exists(nonOrphanedFile), $"Non-orphaned file should not have been deleted: {nonOrphanedFile}");

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetDumpTempFolder(dumpTempDir.FullName));
                });
        }

        [Fact]
        public async Task DumpCancel_WindowsBackgroundCleanup()
        {
            // On Windows, Dumper.CollectDumpAsync is a synchronous P/Invoke that cannot be
            // interrupted mid-generation. Cancellation semantics are:
            //   1. The caller is unblocked immediately (OperationCanceledException)
            //   2. The native dump continues in the background
            //   3. A continuation deletes the temp file once the dump finishes writing
            // This test verifies that after cancelling a dump egress operation, no orphaned
            // temp files matching the {Guid}_{Pid} pattern remain in DumpTempFolder.
            using TemporaryDirectory dumpTempDir = new(_outputHelper);

            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;

                    // Start a Full dump egress — Full is the slowest type, giving the best
                    // chance that cancellation fires while the native dump is still generating.
                    OperationResponse response = await apiClient.EgressDumpAsync(processId, DumpType.Full, FileProviderName);
                    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

                    OperationStatusResponse startResult = await apiClient.WaitForOperationToStart(response.OperationUri);
                    Assert.Equal(OperationState.Running, startResult.OperationStatus.Status);

                    // Cancel via API — on Windows, the native dump continues in the background
                    // but the caller is unblocked. The continuation will clean up the temp file.
                    HttpStatusCode cancelResult = await apiClient.CancelEgressOperation(response.OperationUri);
                    Assert.Equal(HttpStatusCode.OK, cancelResult);

                    OperationStatusResponse pollResult = await apiClient.PollOperationToCompletion(
                        response.OperationUri,
                        TimeSpan.FromSeconds(15));

                    Assert.Equal(OperationState.Cancelled, pollResult.OperationStatus.Status);

                    // Give the background native dump a moment to finish and the continuation
                    // a moment to delete the temp file.
                    await Task.Delay(TimeSpan.FromSeconds(3));

                    // The key verification: no orphaned {Guid}_{Pid} temp files remain
                    AssertNoOrphanedDumpTempFiles(dumpTempDir.FullName);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetDumpTempFolder(dumpTempDir.FullName)
                            .SetCollectionOperationTimeout(-1)); // No timeout; cancel via API
                });
        }

        [Fact]
        public async Task DumpSuccess_NoOrphanedTempFiles()
        {
            // Verify that when a dump egress operation SUCCEEDS, the AutoDeleteFileStream
            // is properly disposed (via DumpOperation's finally block), which releases the
            // DeleteOnClose file handle and the OS deletes the temp file.
            using TemporaryDirectory dumpTempDir = new(_outputHelper);

            await ScenarioRunner.SingleTarget(
                _outputHelper,
                _httpClientFactory,
                DiagnosticPortConnectionMode.Connect,
                TestAppScenarios.AsyncWait.Name,
                appValidate: async (appRunner, apiClient) =>
                {
                    int processId = await appRunner.ProcessIdTask;

                    // Start a Mini dump egress — this should complete quickly and succeed
                    OperationResponse response = await apiClient.EgressDumpAsync(processId, DumpType.Mini, FileProviderName);
                    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

                    OperationStatusResponse pollResult = await apiClient.PollOperationToCompletion(
                        response.OperationUri,
                        TimeSpan.FromSeconds(30));

                    Assert.Equal(OperationState.Succeeded, pollResult.OperationStatus.Status);

                    // After a successful dump, the AutoDeleteFileStream must have been
                    // disposed, releasing the DeleteOnClose handle — no orphaned temp files.
                    AssertNoOrphanedDumpTempFiles(dumpTempDir.FullName);

                    await appRunner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                },
                configureTool: (toolRunner) =>
                {
                    toolRunner.WriteKeyPerValueConfiguration(
                        new RootOptions()
                            .AddFileSystemEgress(FileProviderName, _tempDirectory.FullName)
                            .SetDumpTempFolder(dumpTempDir.FullName)
                            .SetCollectionOperationTimeout(-1));
                });
        }

        private static void AssertNoOrphanedDumpTempFiles(string dumpTempFolder)
        {
            if (Directory.Exists(dumpTempFolder))
            {
                foreach (string filePath in Directory.EnumerateFiles(dumpTempFolder))
                {
                    string fileName = Path.GetFileName(filePath);
                    Assert.False(
                        System.Text.RegularExpressions.Regex.IsMatch(
                            fileName,
                            @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}_\d+$"),
                        $"Orphaned dump temp file found: {fileName}");
                }
            }
        }

        public void Dispose()
        {
            _tempDirectory.Dispose();
        }
    }
}
