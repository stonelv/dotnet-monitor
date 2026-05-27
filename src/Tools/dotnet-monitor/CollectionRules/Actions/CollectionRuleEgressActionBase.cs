// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Diagnostics.Monitoring.WebApi;
using Microsoft.Diagnostics.Tools.Monitor.CollectionRules.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Diagnostics.Tools.Monitor.CollectionRules.Actions
{
    internal abstract class CollectionRuleEgressActionBase<TOptions> : CollectionRuleActionBase<TOptions>
    {
        protected IServiceProvider ServiceProvider { get; }

        protected IEgressOperationStore EgressOperationStore { get; }

        protected CollectionRuleEgressActionBase(IServiceProvider serviceProvider, IProcessInfo processInfo, TOptions options)
            : base(processInfo, options)
        {
            ServiceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            EgressOperationStore = ServiceProvider.GetRequiredService<IEgressOperationStore>();
        }

        protected abstract EgressOperation CreateArtifactOperation(CollectionRuleMetadata? collectionRuleMetadata);

        /// <summary>
        /// Gets the operation timeout for the artifact collection. If null, no timeout is applied.
        /// Derived classes can override this to provide a timeout value.
        /// </summary>
        protected virtual TimeSpan? OperationTimeout => null;

        protected override async Task<CollectionRuleActionResult> ExecuteCoreAsync(CollectionRuleMetadata? collectionRuleMetadata, CancellationToken token)
        {
            EgressOperation egressOperation = CreateArtifactOperation(collectionRuleMetadata);

            // If an operation timeout is specified, create a linked CTS that will cancel after the timeout.
            // This ensures the operation is cancelled (and resources cleaned up) if it takes too long.
            CancellationToken effectiveToken = token;
            using CancellationTokenSource? timeoutCts = CreateTimeoutCts(token, ref effectiveToken);

            Task<ExecutionResult<EgressResult>> executeTask = EgressOperationStore.ExecuteOperation(egressOperation, effectiveToken);

            await egressOperation.Started.WaitAsync(effectiveToken).ConfigureAwait(false);
            TrySetStarted();

            ExecutionResult<EgressResult> result = await executeTask.WaitAsync(effectiveToken).ConfigureAwait(false);
            if (null != result.Exception)
            {
                throw new CollectionRuleActionException(result.Exception);
            }
            string artifactPath = result.Result.Value;

            return new CollectionRuleActionResult()
            {
                OutputValues = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { CollectionRuleActionConstants.EgressPathOutputValueName, artifactPath }
                    }
            };
        }

        private CancellationTokenSource? CreateTimeoutCts(CancellationToken token, ref CancellationToken effectiveToken)
        {
            TimeSpan? timeout = OperationTimeout;
            if (timeout.HasValue)
            {
                CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(timeout.Value);
                effectiveToken = timeoutCts.Token;
                return timeoutCts;
            }
            return null;
        }
    }
}
