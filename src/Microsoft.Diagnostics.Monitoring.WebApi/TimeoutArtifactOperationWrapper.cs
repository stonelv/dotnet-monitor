// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Diagnostics.Monitoring.WebApi
{
    internal sealed class TimeoutArtifactOperationWrapper : IArtifactOperation
    {
        private readonly IArtifactOperation _inner;
        private readonly TimeSpan _timeout;

        public TimeoutArtifactOperationWrapper(IArtifactOperation inner, TimeSpan timeout)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _timeout = timeout;
        }

        public async Task ExecuteAsync(Stream outputStream, CancellationToken token)
        {
            using CancellationTokenSource timeoutCts = new(_timeout);
            using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);
            await _inner.ExecuteAsync(outputStream, linkedCts.Token);
        }

        public Task StopAsync(CancellationToken token) => _inner.StopAsync(token);

        public string GenerateFileName() => _inner.GenerateFileName();

        public string ContentType => _inner.ContentType;

        public bool IsStoppable => _inner.IsStoppable;

        public Task Started => _inner.Started;
    }
}
