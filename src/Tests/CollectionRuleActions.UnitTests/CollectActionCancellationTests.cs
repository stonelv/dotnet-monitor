// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Diagnostics.Monitoring.TestCommon;
using Microsoft.Diagnostics.Monitoring.TestCommon.Options;
using Microsoft.Diagnostics.Monitoring.TestCommon.Runners;
using Microsoft.Diagnostics.Monitoring.WebApi;
using Microsoft.Diagnostics.Monitoring.WebApi.Models;
using Microsoft.Diagnostics.Tools.Monitor.CollectionRules;
using Microsoft.Diagnostics.Tools.Monitor.CollectionRules.Actions;
using Microsoft.Diagnostics.Tools.Monitor.CollectionRules.Exceptions;
using Microsoft.Diagnostics.Tools.Monitor.CollectionRules.Options;
using Microsoft.Diagnostics.Tools.Monitor.CollectionRules.Options.Actions;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace CollectionRuleActions.UnitTests
{
    /// <summary>
    /// Tests for the OperationTimeout functionality on CollectDump, CollectTrace, and CollectLogs actions.
    /// Verifies that operations are cancelled when the timeout is reached and that temporary files are cleaned up.
    /// </summary>
    [TargetFrameworkMonikerTrait(TargetFrameworkMonikerExtensions.CurrentTargetFrameworkMoniker)]
    [Collection(TestCollections.CollectionRuleActions)]
    public sealed class CollectActionCancellationTests
    {
        private const string DefaultRuleName = nameof(CollectActionCancellationTests);

        private readonly ITestOutputHelper _outputHelper;
        private readonly EndpointUtilities _endpointUtilities;

        public CollectActionCancellationTests(ITestOutputHelper outputHelper)
        {
            _outputHelper = outputHelper;
            _endpointUtilities = new(_outputHelper);
        }

        /// <summary>
        /// Tests that the CollectDump action is cancelled when the OperationTimeout is reached.
        /// Uses a very short timeout (1 second) with a Full dump type which takes longer to complete.
        /// </summary>
        [Theory]
        [MemberData(nameof(ActionTestsHelper.GetTfms), MemberType = typeof(ActionTestsHelper))]
        public Task CollectDumpAction_OperationTimeout_CancelsOperation(TargetFrameworkMoniker tfm)
        {
            return RetryUtilities.RetryAsync(
                func: () => CollectDumpAction_OperationTimeout_CancelsOperationCore(tfm),
                shouldRetry: (Exception ex) => ex is TaskCanceledException,
                outputHelper: _outputHelper);
        }

        private async Task CollectDumpAction_OperationTimeout_CancelsOperationCore(TargetFrameworkMoniker tfm)
        {
            using TemporaryDirectory tempDirectory = new(_outputHelper);

            // Capture the file count before the test
            int fileCountBefore = Directory.Exists(tempDirectory.FullName)
                ? Directory.GetFiles(tempDirectory.FullName).Length
                : 0;

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, tempDirectory.FullName);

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

                    // The operation should fail due to timeout
                    CollectionRuleActionException exception = await Assert.ThrowsAsync<CollectionRuleActionException>(
                        () => ActionTestsHelper.ExecuteAndDisposeAsync(action, CommonTestTimeouts.DumpTimeout));

                    // Verify the inner exception is OperationCanceledException or TaskCanceledException
                    Assert.True(
                        exception.InnerException is OperationCanceledException ||
                        exception.InnerException is TaskCanceledException,
                        $"Expected OperationCanceledException or TaskCanceledException, got {exception.InnerException?.GetType().Name}");

                    // Allow time for file cleanup
                    await Task.Delay(500);

                    // Verify no partial dump files are left behind
                    string[] filesAfter = Directory.GetFiles(tempDirectory.FullName);
                    Assert.True(
                        filesAfter.Length == fileCountBefore,
                        $"Expected {fileCountBefore} files after cancellation, found {filesAfter.Length}. Files: {string.Join(", ", filesAfter.Select(Path.GetFileName))}");

                    await runner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
            });
        }

        /// <summary>
        /// Tests that the CollectTrace action is cancelled when the OperationTimeout is reached.
        /// Uses a long Duration but a short OperationTimeout to trigger the timeout.
        /// </summary>
        [Theory]
        [MemberData(nameof(ActionTestsHelper.GetTfms), MemberType = typeof(ActionTestsHelper))]
        public Task CollectTraceAction_OperationTimeout_CancelsOperation(TargetFrameworkMoniker tfm)
        {
            return RetryUtilities.RetryAsync(
                func: () => CollectTraceAction_OperationTimeout_CancelsOperationCore(tfm),
                shouldRetry: (Exception ex) => ex is TaskCanceledException,
                outputHelper: _outputHelper);
        }

        private async Task CollectTraceAction_OperationTimeout_CancelsOperationCore(TargetFrameworkMoniker tfm)
        {
            using TemporaryDirectory tempDirectory = new(_outputHelper);

            int fileCountBefore = Directory.Exists(tempDirectory.FullName)
                ? Directory.GetFiles(tempDirectory.FullName).Length
                : 0;

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, tempDirectory.FullName);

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

                    // The operation should fail due to timeout
                    CollectionRuleActionException exception = await Assert.ThrowsAsync<CollectionRuleActionException>(
                        () => ActionTestsHelper.ExecuteAndDisposeAsync(action, CommonTestTimeouts.TraceTimeout));

                    Assert.True(
                        exception.InnerException is OperationCanceledException ||
                        exception.InnerException is TaskCanceledException,
                        $"Expected OperationCanceledException or TaskCanceledException, got {exception.InnerException?.GetType().Name}");

                    await Task.Delay(500);

                    // Verify no partial trace files are left behind
                    string[] filesAfter = Directory.GetFiles(tempDirectory.FullName);
                    Assert.True(
                        filesAfter.Length == fileCountBefore,
                        $"Expected {fileCountBefore} files after cancellation, found {filesAfter.Length}. Files: {string.Join(", ", filesAfter.Select(Path.GetFileName))}");

                    await runner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
            });
        }

        /// <summary>
        /// Tests that the CollectLogs action is cancelled when the OperationTimeout is reached.
        /// Uses a long Duration but a short OperationTimeout to trigger the timeout.
        /// </summary>
        [Theory]
        [MemberData(nameof(ActionTestsHelper.GetTfms), MemberType = typeof(ActionTestsHelper))]
        public Task CollectLogsAction_OperationTimeout_CancelsOperation(TargetFrameworkMoniker tfm)
        {
            return RetryUtilities.RetryAsync(
                func: () => CollectLogsAction_OperationTimeout_CancelsOperationCore(tfm),
                shouldRetry: (Exception ex) => ex is TaskCanceledException,
                outputHelper: _outputHelper);
        }

        private async Task CollectLogsAction_OperationTimeout_CancelsOperationCore(TargetFrameworkMoniker tfm)
        {
            using TemporaryDirectory tempDirectory = new(_outputHelper);

            int fileCountBefore = Directory.Exists(tempDirectory.FullName)
                ? Directory.GetFiles(tempDirectory.FullName).Length
                : 0;

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, tempDirectory.FullName);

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

                    // The operation should fail due to timeout
                    CollectionRuleActionException exception = await Assert.ThrowsAsync<CollectionRuleActionException>(
                        () => ActionTestsHelper.ExecuteAndDisposeAsync(action, CommonTestTimeouts.LogsTimeout));

                    Assert.True(
                        exception.InnerException is OperationCanceledException ||
                        exception.InnerException is TaskCanceledException,
                        $"Expected OperationCanceledException or TaskCanceledException, got {exception.InnerException?.GetType().Name}");

                    await Task.Delay(500);

                    // Verify no partial log files are left behind
                    string[] filesAfter = Directory.GetFiles(tempDirectory.FullName);
                    Assert.True(
                        filesAfter.Length == fileCountBefore,
                        $"Expected {fileCountBefore} files after cancellation, found {filesAfter.Length}. Files: {string.Join(", ", filesAfter.Select(Path.GetFileName))}");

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

            await TestHostHelper.CreateCollectionRulesHost(_outputHelper, rootOptions =>
            {
                rootOptions.AddFileSystemEgress(ActionTestsConstants.ExpectedEgressProvider, tempDirectory.FullName);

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
                    CollectionRuleActionResult result = await ActionTestsHelper.ExecuteAndDisposeAsync(action, CommonTestTimeouts.TraceTimeout);

                    // Verify the trace file was created
                    string egressPath = ActionTestsHelper.ValidateEgressPath(result);
                    Assert.NotNull(egressPath);

                    await runner.SendCommandAsync(TestAppScenarios.AsyncWait.Commands.Continue);
                });
            });
        }
    }
}
