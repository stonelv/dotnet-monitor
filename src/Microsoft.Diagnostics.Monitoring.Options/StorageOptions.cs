// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Diagnostics.Monitoring.Options;
using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.Diagnostics.Monitoring.WebApi
{
    public class StorageOptions
    {
        /// <summary>
        /// Sentinel value indicating "no timeout" — operations run indefinitely until client disconnect.
        /// Use -1 to explicitly disable server-side timeout.
        /// </summary>
        public const int NoTimeout = -1;

        [Display(
            ResourceType = typeof(OptionsDisplayStrings),
            Description = nameof(OptionsDisplayStrings.DisplayAttributeDescription_StorageOptions_DefaultSharedPath))]
        public string? DefaultSharedPath { get; set; }

        [Display(
            ResourceType = typeof(OptionsDisplayStrings),
            Description = nameof(OptionsDisplayStrings.DisplayAttributeDescription_StorageOptions_DumpTempFolder))]
        public string? DumpTempFolder { get; set; }

        [Experimental]
        [Display(
            ResourceType = typeof(OptionsDisplayStrings),
            Description = nameof(OptionsDisplayStrings.DisplayAttributeDescription_StorageOptions_SharedLibraryPath))]
        public string? SharedLibraryPath { get; set; }

        /// <summary>
        /// Server-side timeout (in seconds) for dump, trace, and logs collection
        /// operations. When set, this timeout will abort any operation that exceeds
        /// the specified duration.
        ///
        /// Valid values:
        /// <list type="bullet">
        /// <item><c>-1</c> (or <see cref="NoTimeout"/>): Disables server-side timeout (operations run until client disconnect)</item>
        /// <item><c>null</c>: No timeout configured (same as -1)</item>
        /// <item>Positive integer ≥ 1: Timeout in seconds (e.g., 300 = 5 minutes)</item>
        /// </list>
        ///
        /// A value of 0 is invalid and will cause validation to fail.
        /// </summary>
        /// <remarks>
        /// This timeout applies to all artifact types uniformly:
        /// <list type="bullet">
        /// <item>Dump: caps how long the server waits for the target process to
        /// produce the dump file.</item>
        /// <item>Trace / Logs: provides a safety net when
        /// <c>durationSeconds</c> is <c>-1</c> (infinite) or the pipeline
        /// hangs.</item>
        /// </list>
        /// </remarks>
        [Range(NoTimeout, int.MaxValue)]
        public int? OperationTimeoutSeconds { get; set; }

        /// <summary>
        /// Gets the configured operation timeout as a <see cref="TimeSpan"/>, or
        /// <c>null</c> if timeout is disabled (<see cref="NoTimeout"/> or not set).
        /// </summary>
        /// <returns>
        /// <see cref="TimeSpan"/> representing the timeout, or <c>null</c> if timeout
        /// is disabled.
        /// </returns>
        /// <exception cref="InvalidOperationException">
        /// Thrown when <see cref="OperationTimeoutSeconds"/> is set to <c>0</c>, which
        /// is an invalid value.
        /// </exception>
        public TimeSpan? GetOperationTimeout()
        {
            if (!OperationTimeoutSeconds.HasValue)
            {
                return null;
            }

            int seconds = OperationTimeoutSeconds.Value;

            switch (seconds)
            {
                case NoTimeout:
                    return null;
                case 0:
                    throw new InvalidOperationException(
                        "OperationTimeoutSeconds cannot be 0. Use -1 (or null) to disable, " +
                        "or a positive integer (≥1 second) to specify a timeout.");
                default:
                    return seconds > 0
                        ? TimeSpan.FromSeconds(seconds)
                        // Any other negative value (e.g., -2) — treat as disabled for safety.
                        : null;
            }
        }
    }
}
