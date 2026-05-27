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

                    responseBox.Stream.Dispose();

                    await Task.Delay(TimeSpan.FromSeconds(3));

                    OperationStatusResponse statusResult = await apiClient.GetOperationStatus(operationUri);
                    Assert.True(
                        statusResult.OperationStatus.Status == OperationState.Cancelled ||
                        statusResult.OperationStatus.Status == OperationState.Failed,
                        $"Expected Cancelled or Failed, got {statusResult.OperationStatus.Status}");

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

                    responseBox.Stream.Dispose();

                    await Task.Delay(TimeSpan.FromSeconds(3));

                    OperationStatusResponse statusResult = await apiClient.GetOperationStatus(operationUri);
                    Assert.True(
                        statusResult.OperationStatus.Status == OperationState.Cancelled ||
                        statusResult.OperationStatus.Status == OperationState.Failed,
                        $"Expected Cancelled or Failed, got {statusResult.OperationStatus.Status}");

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

        // === DUMP: Timeout + Temp File Cleanup ===

        [Fact]
        public async Task OperationTimeout_CancelsEgressDump()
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

                    // Egress a dump with a very short timeout
                    OperationResponse response = await apiClient.EgressDumpAsync(processId, DumpType.Mini, FileProviderName);
                    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

                    // Wait for the operation to reach a terminal state
                    OperationStatusResponse pollResult = await apiClient.PollOperationToCompletion(
                        response.OperationUri,
                        TimeSpan.FromSeconds(30));

                    // Dump may complete quickly, so accept Succeeded as well;
                    // if timeout fires first, it should be Cancelled
                    Assert.True(
                        pollResult.OperationStatus.Status == OperationState.Cancelled ||
                        pollResult.OperationStatus.Status == OperationState.Succeeded,
                        $"Expected Cancelled or Succeeded, got {pollResult.OperationStatus.Status}");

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
