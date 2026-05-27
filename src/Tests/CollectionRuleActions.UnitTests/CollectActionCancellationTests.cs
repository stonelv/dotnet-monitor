// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Diagnostics.Monitoring.TestCommon;
using Microsoft.Diagnostics.Monitoring.TestCommon.Options;
using Microsoft.Diagnostics.Monitoring.TestCommon.Runners;
using Microsoft.Diagnostics.Monitoring.WebApi;
using Microsoft.Diagnostics.Monitoring.WebApi.Models;
using Microsoft.Diagnostics.Tools.Monitor.CollectionRules;
using Microsoft.Diagnostics.Tools.Monitor.CollectionRules.Actions;
using Microsoft.Diagnostics.Tools.Monitor.CollectionRules.Options;
using Microsoft.Diagnostics.Tools.Monitor.CollectionRules.Options.Actions;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace CollectionRuleActions.UnitTests
{
    /// <summary>
    /// Integration tests for the OperationTimeout functionality on CollectDump, CollectTrace, and CollectLogs actions.
    /// Verifies that operations are properly cancelled when timeout is reached, and that temporary files are cleaned up.
    /// </summary>
    [TargetFrameworkMonikerTrait(TargetFrameworkMonikerExtensions.CurrentTargetFrameworkMoniker)]
    [Collection(TestCollections.CollectionRuleActions)]
    public sealed class CollectActionCancellationTests
    {
        private const string DefaultRuleName = nameof(CollectActionCancellationTests);

        private readonly ITestOutputHelper _outputHelper;
        private readonly EndpointUtilities _endpointUtilities;

        // Generous timeouts to prevent false failures in CI
        private static readonly TimeSpan TestTimeout = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan CleanupPollTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan CleanupPollInterval = TimeSpan.FromMilliseconds(100);

        public CollectActionCancellationTests(ITestOutputHelper outputHelper)
        {
            _outputHelper = outputHelper;
            _endpointUtilities = new(_outputHelper);
        }

        #region Dump Timeout Tests

        /// <summary>
        /// Tests that the CollectDump action is cancelled when the OperationTimeout is reached.
        /// Uses a very short timeout (1 second) with a Full dump type which takes longer to complete.
        /// Verifies that:
        /// 1. The operation throws OperationCanceledException (or derived TaskCanceledException)
        /// 2. No partial dump files are left behind
        /// </summary>
        [Theory]
        [MemberData(nameof(ActionTestsHelper.GetTfms), MemberType = typeof(ActionTestsHelper))]
        public Task CollectDumpAction_OperationTimeout_CancelsAndCleansUp(TargetFrameworkMoniker tfm)
        {
            return RetryUtilities.RetryAsync(
                func: () => CollectDumpAction_OperationTimeout_CancelsAndCleansUpCore(tfm),
                shouldRetry: (Exception ex) => ex is TaskCanceledException,
                outputHelper: _outputHelper);
        }

        private async Task CollectDumpAction_OperationTimeout_CancelsAndCleansUpCore(TargetFrameworkMoniker tfm)
        {
            using TemporaryDirectory tempDirectory = new(_outputHelper);
            string egressDirectory = tempDirectory.FullName;

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, egressDirectory);

                CollectionRuleOptions options = rootOptions.CreateCollectionRule(DefaultRuleName)
                    .AddCollectDumpAction(ActionTestsConstants.ExpectedEgressProvider, o =>
                    {
                        o.Type = DumpType.Full;
                        // Set a very short timeout - the dump operation should not complete in time
                        o.OperationTimeout = TimeSpan.FromSeconds(1);
                    })
                    .SetStartupTrigger();
            }, async host =>
            {
                CollectDumpOptions options = ActionTestsHelper.GetActionOptions<CollectDumpOptions>(host, DefaultRuleName);

                ICollectionRuleActionFactoryProxy factory;
                Assert.True(host.Services.GetService<ICollectionRuleActionOperations>().TryCreateFactory(KnownCollectionRuleActions.CollectDump, out factory));

                EndpointInfoSourceCallback callback = new(_outputHelper);
                await using ServerSourceHolder sourceHolder = await _endpointUtilities.StartServerAsync(callback);

                await using AppRunner runner = _endpointUtilities.CreateAppRunner(Assembly.GetExecutingAssembly(), sourceHolder.TransportName, tfm);

                Task<IProcessInfo> newProcessInfoTask = callback.WaitAddedProcessInfoAsync(runner, CommonTestTimeouts.StartProcess);

                await runner.ExecuteAsync(async () =>
                {
                    IProcessInfo processInfo = await newProcessInfoTask;

                    ICollectionRuleAction action = factory.Create(processInfo, options);

                    // Record file count before operation
                    int fileCountBefore = Directory.GetFiles(egressDirectory).Length;

                    // The operation should fail due to timeout with OperationCanceledException
                    OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => ActionTestsHelper.ExecuteAndDisposeAsync(action, TestTimeout));

                    _outputHelper.WriteLine($"Operation cancelled as expected with exception: {exception.GetType().Name}");

                    // Verify no partial dump files are left behind using polling
                    await WaitForFileCleanup(egressDirectory, fileCountBefore, "dump files");

                    await runner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
            });
        }

        #endregion

        #region Trace Timeout Tests

        /// <summary>
        /// Tests that the CollectTrace action is cancelled when the OperationTimeout is reached.
        /// Uses a long Duration but a short OperationTimeout to trigger the timeout.
        /// Verifies that:
        /// 1. The operation throws OperationCanceledException (or derived TaskCanceledException)
        /// 2. No partial trace files are left behind
        /// </summary>
        [Theory]
        [MemberData(nameof(ActionTestsHelper.GetTfms), MemberType = typeof(ActionTestsHelper))]
        public Task CollectTraceAction_OperationTimeout_CancelsAndCleansUp(TargetFrameworkMoniker tfm)
        {
            return RetryUtilities.RetryAsync(
                func: () => CollectTraceAction_OperationTimeout_CancelsAndCleansUpCore(tfm),
                shouldRetry: (Exception ex) => ex is TaskCanceledException,
                outputHelper: _outputHelper);
        }

        private async Task CollectTraceAction_OperationTimeout_CancelsAndCleansUpCore(TargetFrameworkMoniker tfm)
        {
            using TemporaryDirectory tempDirectory = new(_outputHelper);
            string egressDirectory = tempDirectory.FullName;

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, egressDirectory);

                rootOptions.CreateCollectionRule(DefaultRuleName)
                    .AddCollectTraceAction(TraceProfile.Cpu, ActionTestsConstants.ExpectedEgressProvider, options =>
                    {
                        // Set a long duration (how long to collect trace data)
                        options.Duration = TimeSpan.FromMinutes(5);
                        // But a very short operation timeout (how long to wait for the entire operation)
                        options.OperationTimeout = TimeSpan.FromSeconds(1);
                    })
                    .SetStartupTrigger();
            }, async host =>
            {
                CollectTraceOptions options = ActionTestsHelper.GetActionOptions<CollectTraceOptions>(host, DefaultRuleName);

                ICollectionRuleActionFactoryProxy factory;
                Assert.True(host.Services.GetService<ICollectionRuleActionOperations>().TryCreateFactory(KnownCollectionRuleActions.CollectTrace, out factory));

                EndpointInfoSourceCallback callback = new(_outputHelper);
                await using ServerSourceHolder sourceHolder = await _endpointUtilities.StartServerAsync(callback);

                await using AppRunner runner = _endpointUtilities.CreateAppRunner(Assembly.GetExecutingAssembly(), sourceHolder.TransportName, tfm);

                Task<IProcessInfo> processInfoTask = callback.WaitAddedProcessInfoAsync(runner, CommonTestTimeouts.StartProcess);

                await runner.ExecuteAsync(async () =>
                {
                    IProcessInfo processInfo = await processInfoTask;

                    ICollectionRuleAction action = factory.Create(processInfo, options);

                    int fileCountBefore = Directory.GetFiles(egressDirectory).Length;

                    // The operation should fail due to timeout with OperationCanceledException
                    OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => ActionTestsHelper.ExecuteAndDisposeAsync(action, TestTimeout));

                    _outputHelper.WriteLine($"Operation cancelled as expected with exception: {exception.GetType().Name}");

                    // Verify no partial trace files are left behind using polling
                    await WaitForFileCleanup(egressDirectory, fileCountBefore, "trace files");

                    await runner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
            });
        }

        /// <summary>
        /// Tests that when OperationTimeout is null (not set), the operation uses the default behavior
        /// and completes successfully even with a long-running collection.
        /// </summary>
        [Theory]
        [MemberData(nameof(ActionTestsHelper.GetTfms), MemberType = typeof(ActionTestsHelper))]
        public Task CollectTraceAction_NoOperationTimeout_CompletesSuccessfully(TargetFrameworkMoniker tfm)
        {
            return RetryUtilities.RetryAsync(
                func: () => CollectTraceAction_NoOperationTimeout_CompletesSuccessfullyCore(tfm),
                shouldRetry: (Exception ex) => ex is TaskCanceledException,
                outputHelper: _outputHelper);
        }

        private async Task CollectTraceAction_NoOperationTimeout_CompletesSuccessfullyCore(TargetFrameworkMoniker tfm)
        {
            using TemporaryDirectory tempDirectory = new(_outputHelper);
            string egressDirectory = tempDirectory.FullName;

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, egressDirectory);

                rootOptions.CreateCollectionRule(DefaultRuleName)
                    .AddCollectTraceAction(TraceProfile.Logs, ActionTestsConstants.ExpectedEgressProvider, options =>
                    {
                        // Short duration so the test completes quickly
                        options.Duration = TimeSpan.FromSeconds(2);
                        // Explicitly set OperationTimeout to null (no timeout)
                        options.OperationTimeout = null;
                    })
                    .SetStartupTrigger();
            }, async host =>
            {
                CollectTraceOptions options = ActionTestsHelper.GetActionOptions<CollectTraceOptions>(host, DefaultRuleName);

                ICollectionRuleActionFactoryProxy factory;
                Assert.True(host.Services.GetService<ICollectionRuleActionOperations>().TryCreateFactory(KnownCollectionRuleActions.CollectTrace, out factory));

                EndpointInfoSourceCallback callback = new(_outputHelper);
                await using ServerSourceHolder sourceHolder = await _endpointUtilities.StartServerAsync(callback);

                await using AppRunner runner = _endpointUtilities.CreateAppRunner(Assembly.GetExecutingAssembly(), sourceHolder.TransportName, tfm);

                Task<IProcessInfo> processInfoTask = callback.WaitAddedProcessInfoAsync(runner, CommonTestTimeouts.StartProcess);

                await runner.ExecuteAsync(async () =>
                {
                    IProcessInfo processInfo = await processInfoTask;

                    ICollectionRuleAction action = factory.Create(processInfo, options);

                    // The operation should complete successfully
                    CollectionRuleActionResult result = await ActionTestsHelper.ExecuteAndDisposeAsync(action, TestTimeout);

                    // Verify the trace file was created
                    string egressPath = ActionTestsHelper.ValidateEgressPath(result);
                    Assert.NotNull(egressPath);
                    _outputHelper.WriteLine($"Trace file created successfully: {egressPath}");

                    await runner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
            });
        }

        #endregion

        #region Logs Timeout Tests

        /// <summary>
        /// Tests that the CollectLogs action is cancelled when the OperationTimeout is reached.
        /// Uses a long Duration but a short OperationTimeout to trigger the timeout.
        /// Verifies that:
        /// 1. The operation throws OperationCanceledException (or derived TaskCanceledException)
        /// 2. No partial log files are left behind
        /// </summary>
        [Theory]
        [MemberData(nameof(ActionTestsHelper.GetTfms), MemberType = typeof(ActionTestsHelper))]
        public Task CollectLogsAction_OperationTimeout_CancelsAndCleansUp(TargetFrameworkMoniker tfm)
        {
            return RetryUtilities.RetryAsync(
                func: () => CollectLogsAction_OperationTimeout_CancelsAndCleansUpCore(tfm),
                shouldRetry: (Exception ex) => ex is TaskCanceledException,
                outputHelper: _outputHelper);
        }

        private async Task CollectLogsAction_OperationTimeout_CancelsAndCleansUpCore(TargetFrameworkMoniker tfm)
        {
            using TemporaryDirectory tempDirectory = new(_outputHelper);
            string egressDirectory = tempDirectory.FullName;

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, egressDirectory);

                rootOptions.CreateCollectionRule(DefaultRuleName)
                    .AddCollectLogsAction(ActionTestsConstants.ExpectedEgressProvider, options =>
                    {
                        // Set a long duration (how long to collect logs)
                        options.Duration = TimeSpan.FromMinutes(5);
                        // But a very short operation timeout (how long to wait for the entire operation)
                        options.OperationTimeout = TimeSpan.FromSeconds(1);
                    })
                    .SetStartupTrigger();
            }, async host =>
            {
                CollectLogsOptions options = ActionTestsHelper.GetActionOptions<CollectLogsOptions>(host, DefaultRuleName);

                ICollectionRuleActionFactoryProxy factory;
                Assert.True(host.Services.GetService<ICollectionRuleActionOperations>().TryCreateFactory(KnownCollectionRuleActions.CollectLogs, out factory));

                EndpointInfoSourceCallback callback = new(_outputHelper);
                await using ServerSourceHolder sourceHolder = await _endpointUtilities.StartServerAsync(callback);

                await using AppRunner runner = _endpointUtilities.CreateAppRunner(Assembly.GetExecutingAssembly(), sourceHolder.TransportName, tfm);

                Task<IProcessInfo> processInfoTask = callback.WaitAddedProcessInfoAsync(runner, CommonTestTimeouts.StartProcess);

                await runner.ExecuteAsync(async () =>
                {
                    IProcessInfo processInfo = await processInfoTask;

                    ICollectionRuleAction action = factory.Create(processInfo, options);

                    int fileCountBefore = Directory.GetFiles(egressDirectory).Length;

                    // The operation should fail due to timeout with OperationCanceledException
                    OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => ActionTestsHelper.ExecuteAndDisposeAsync(action, TestTimeout));

                    _outputHelper.WriteLine($"Operation cancelled as expected with exception: {exception.GetType().Name}");

                    // Verify no partial log files are left behind using polling
                    await WaitForFileCleanup(egressDirectory, fileCountBefore, "log files");

                    await runner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
            });
        }

        #endregion

        #region Success with Timeout Tests

        /// <summary>
        /// Tests that operations complete successfully when OperationTimeout is set to a generous value.
        /// Verifies that the timeout mechanism doesn't interfere with normal operation completion.
        /// </summary>
        [Theory]
        [MemberData(nameof(ActionTestsHelper.GetTfms), MemberType = typeof(ActionTestsHelper))]
        public Task CollectDumpAction_GenerousOperationTimeout_CompletesSuccessfully(TargetFrameworkMoniker tfm)
        {
            return RetryUtilities.RetryAsync(
                func: () => CollectDumpAction_GenerousOperationTimeout_CompletesSuccessfullyCore(tfm),
                shouldRetry: (Exception ex) => ex is TaskCanceledException,
                outputHelper: _outputHelper);
        }

        private async Task CollectDumpAction_GenerousOperationTimeout_CompletesSuccessfullyCore(TargetFrameworkMoniker tfm)
        {
            using TemporaryDirectory tempDirectory = new(_outputHelper);
            string egressDirectory = tempDirectory.FullName;

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, egressDirectory);

                CollectionRuleOptions options = rootOptions.CreateCollectionRule(DefaultRuleName)
                    .AddCollectDumpAction(ActionTestsConstants.ExpectedEgressProvider, o =>
                    {
                        o.Type = DumpType.Mini;
                        // Set a generous timeout - the dump should complete well before this
                        o.OperationTimeout = TimeSpan.FromMinutes(2);
                    })
                    .SetStartupTrigger();
            }, async host =>
            {
                CollectDumpOptions options = ActionTestsHelper.GetActionOptions<CollectDumpOptions>(host, DefaultRuleName);

                ICollectionRuleActionFactoryProxy factory;
                Assert.True(host.Services.GetService<ICollectionRuleActionOperations>().TryCreateFactory(KnownCollectionRuleActions.CollectDump, out factory));

                EndpointInfoSourceCallback callback = new(_outputHelper);
                await using ServerSourceHolder sourceHolder = await _endpointUtilities.StartServerAsync(callback);

                await using AppRunner runner = _endpointUtilities.CreateAppRunner(Assembly.GetExecutingAssembly(), sourceHolder.TransportName, tfm);

                Task<IProcessInfo> newProcessInfoTask = callback.WaitAddedProcessInfoAsync(runner, CommonTestTimeouts.StartProcess);

                await runner.ExecuteAsync(async () =>
                {
                    IProcessInfo processInfo = await newProcessInfoTask;

                    ICollectionRuleAction action = factory.Create(processInfo, options);

                    // The operation should complete successfully
                    CollectionRuleActionResult result = await ActionTestsHelper.ExecuteAndDisposeAsync(action, TestTimeout);

                    // Verify the dump file was created
                    string egressPath = ActionTestsHelper.ValidateEgressPath(result);
                    Assert.NotNull(egressPath);
                    _outputHelper.WriteLine($"Dump file created successfully: {egressPath}");

                    await runner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
            });
        }

        #endregion

        #region Disposal Cancellation Tests

        /// <summary>
        /// Tests that disposing an action while it's running cancels the underlying operation.
        /// Verifies that the action throws OperationCanceledException (not CollectionRuleActionException).
        /// </summary>
        [Theory]
        [MemberData(nameof(ActionTestsHelper.GetTfms), MemberType = typeof(ActionTestsHelper))]
        public Task CollectTraceAction_DisposalCancelsOperation(TargetFrameworkMoniker tfm)
        {
            return RetryUtilities.RetryAsync(
                func: () => CollectTraceAction_DisposalCancelsOperationCore(tfm),
                shouldRetry: (Exception ex) => ex is TaskCanceledException,
                outputHelper: _outputHelper);
        }

        private async Task CollectTraceAction_DisposalCancelsOperationCore(TargetFrameworkMoniker tfm)
        {
            using TemporaryDirectory tempDirectory = new(_outputHelper);
            string egressDirectory = tempDirectory.FullName;

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, egressDirectory);

                rootOptions.CreateCollectionRule(DefaultRuleName)
                    .AddCollectTraceAction(TraceProfile.Cpu, ActionTestsConstants.ExpectedEgressProvider, options =>
                    {
                        // Long duration so the operation doesn't complete before we dispose
                        options.Duration = TimeSpan.FromMinutes(5);
                    })
                    .SetStartupTrigger();
            }, async host =>
            {
                CollectTraceOptions options = ActionTestsHelper.GetActionOptions<CollectTraceOptions>(host, DefaultRuleName);

                ICollectionRuleActionFactoryProxy factory;
                Assert.True(host.Services.GetService<ICollectionRuleActionOperations>().TryCreateFactory(KnownCollectionRuleActions.CollectTrace, out factory));

                EndpointInfoSourceCallback callback = new(_outputHelper);
                await using ServerSourceHolder sourceHolder = await _endpointUtilities.StartServerAsync(callback);

                await using AppRunner runner = _endpointUtilities.CreateAppRunner(Assembly.GetExecutingAssembly(), sourceHolder.TransportName, tfm);

                Task<IProcessInfo> processInfoTask = callback.WaitAddedProcessInfoAsync(runner, CommonTestTimeouts.StartProcess);

                await runner.ExecuteAsync(async () =>
                {
                    IProcessInfo processInfo = await processInfoTask;

                    ICollectionRuleAction action = factory.Create(processInfo, options);

                    int fileCountBefore = Directory.GetFiles(egressDirectory).Length;

                    // Start the action but dispose it shortly after
                    using CancellationTokenSource startCts = new(TestTimeout);
                    await action.StartAsync(startCts.Token);

                    // Give the operation time to start writing
                    await Task.Delay(500);

                    // Dispose the action - this should cancel the operation
                    await DisposableHelper.DisposeAsync(action);

                    // Wait for completion should throw OperationCanceledException (not CollectionRuleActionException)
                    // because disposal cancels the internal token
                    OperationCanceledException exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => action.WaitForCompletionAsync(startCts.Token));

                    _outputHelper.WriteLine($"Disposal cancellation verified with exception: {exception.GetType().Name}");

                    // Verify no partial trace files are left behind
                    await WaitForFileCleanup(egressDirectory, fileCountBefore, "trace files after disposal");

                    await runner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
            });
        }

        #endregion

        #region Exception Semantics Tests

        /// <summary>
        /// Tests that cancellation via OperationTimeout throws OperationCanceledException directly,
        /// NOT wrapped in CollectionRuleActionException. This verifies no double-wrapping occurs.
        /// </summary>
        [Theory]
        [MemberData(nameof(ActionTestsHelper.GetTfms), MemberType = typeof(ActionTestsHelper))]
        public Task CollectLogsAction_Timeout_ThrowsOperationCanceledExceptionNotWrapped(TargetFrameworkMoniker tfm)
        {
            return RetryUtilities.RetryAsync(
                func: () => CollectLogsAction_Timeout_ThrowsOperationCanceledExceptionNotWrappedCore(tfm),
                shouldRetry: (Exception ex) => ex is TaskCanceledException,
                outputHelper: _outputHelper);
        }

        private async Task CollectLogsAction_Timeout_ThrowsOperationCanceledExceptionNotWrappedCore(TargetFrameworkMoniker tfm)
        {
            using TemporaryDirectory tempDirectory = new(_outputHelper);
            string egressDirectory = tempDirectory.FullName;

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, egressDirectory);

                rootOptions.CreateCollectionRule(DefaultRuleName)
                    .AddCollectLogsAction(ActionTestsConstants.ExpectedEgressProvider, options =>
                    {
                        options.Duration = TimeSpan.FromMinutes(5);
                        options.OperationTimeout = TimeSpan.FromSeconds(1);
                    })
                    .SetStartupTrigger();
            }, async host =>
            {
                CollectLogsOptions options = ActionTestsHelper.GetActionOptions<CollectLogsOptions>(host, DefaultRuleName);

                ICollectionRuleActionFactoryProxy factory;
                Assert.True(host.Services.GetService<ICollectionRuleActionOperations>().TryCreateFactory(KnownCollectionRuleActions.CollectLogs, out factory));

                EndpointInfoSourceCallback callback = new(_outputHelper);
                await using ServerSourceHolder sourceHolder = await _endpointUtilities.StartServerAsync(callback);

                await using AppRunner runner = _endpointUtilities.CreateAppRunner(Assembly.GetExecutingAssembly(), sourceHolder.TransportName, tfm);

                Task<IProcessInfo> processInfoTask = callback.WaitAddedProcessInfoAsync(runner, CommonTestTimeouts.StartProcess);

                await runner.ExecuteAsync(async () =>
                {
                    IProcessInfo processInfo = await processInfoTask;

                    ICollectionRuleAction action = factory.Create(processInfo, options);

                    try
                    {
                        // The operation should throw OperationCanceledException directly
                        // (or TaskCanceledException which derives from it),
                        // NOT CollectionRuleActionException wrapping an OCE
                        Exception caughtException = null;
                        try
                        {
                            await ActionTestsHelper.ExecuteAndDisposeAsync(action, TestTimeout);
                        }
                        catch (Exception ex)
                        {
                            caughtException = ex;
                        }

                        Assert.NotNull(caughtException);

                        // Verify it's OperationCanceledException or TaskCanceledException
                        // but NOT CollectionRuleActionException
                        Assert.True(
                            caughtException is OperationCanceledException,
                            $"Expected OperationCanceledException (or derived), got {caughtException.GetType().FullName}. " +
                            $"This indicates double-wrapping may have occurred.");

                        _outputHelper.WriteLine($"Exception type verified: {caughtException.GetType().FullName} (no double-wrapping)");
                    }
                    finally
                    {
                        await DisposableHelper.DisposeAsync(action);
                    }

                    await runner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
            });
        }

        #endregion

        #region Helper Methods

        /// <summary>
        /// Polls the directory until the file count returns to the expected value, or timeout is reached.
        /// This is more reliable than fixed delays for handling async file cleanup.
        /// </summary>
        private async Task WaitForFileCleanup(string directory, int expectedFileCount, string fileType)
        {
            using CancellationTokenSource cts = new(CleanupPollTimeout);
            CancellationToken token = cts.Token;

            while (!token.IsCancellationRequested)
            {
                string[] files = Directory.GetFiles(directory);
                if (files.Length == expectedFileCount)
                {
                    _outputHelper.WriteLine($"File cleanup verified: {expectedFileCount} files in {directory}");
                    return;
                }

                _outputHelper.WriteLine($"Waiting for {fileType} cleanup: expected {expectedFileCount} files, found {files.Length}. Files: {string.Join(", ", files.Select(Path.GetFileName))}");
                await Task.Delay(CleanupPollInterval, token);
            }

            // Final check after timeout
            string[] finalFiles = Directory.GetFiles(directory);
            Assert.True(
                finalFiles.Length == expectedFileCount,
                $"File cleanup timeout: expected {expectedFileCount} {fileType}, found {finalFiles.Length}. Files: {string.Join(", ", finalFiles.Select(Path.GetFileName))}");
        }

        #endregion
    }
}
