// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Diagnostics.Monitoring.WebApi
{
    internal sealed class DumpTempFileCleanupService : IHostedService
    {
        private static readonly Regex DumpFilePattern = new(
            @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}_\d+$",
            RegexOptions.Compiled);

        private readonly IOptionsMonitor<StorageOptions> _storageOptions;
        private readonly ILogger<DumpTempFileCleanupService> _logger;

        public DumpTempFileCleanupService(
            IOptionsMonitor<StorageOptions> storageOptions,
            ILogger<DumpTempFileCleanupService> logger)
        {
            _storageOptions = storageOptions;
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            CleanupOrphanedFiles();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            CleanupOrphanedFiles();
            return Task.CompletedTask;
        }

        private void CleanupOrphanedFiles()
        {
            string? dumpTempFolder = _storageOptions.CurrentValue.DumpTempFolder;
            if (!string.IsNullOrEmpty(dumpTempFolder) && Directory.Exists(dumpTempFolder))
            {
                int deletedCount = 0;
                foreach (string filePath in Directory.EnumerateFiles(dumpTempFolder))
                {
                    string fileName = Path.GetFileName(filePath);
                    if (DumpFilePattern.IsMatch(fileName))
                    {
                        try
                        {
                            File.Delete(filePath);
                            deletedCount++;
                        }
                        catch (Exception ex)
                        {
                            _logger.FailedToDeleteOrphanedTempFile(filePath, ex);
                        }
                    }
                }
                if (deletedCount > 0)
                {
                    _logger.DeletedOrphanedDumpTempFiles(deletedCount, dumpTempFolder);
                }
            }
        }
    }
}
