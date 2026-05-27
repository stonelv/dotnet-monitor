// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Diagnostics.Monitoring.Options;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.Diagnostics.Monitoring.WebApi
{
    public class StorageOptions
    {
        /// <summary>
        /// Represents no operation timeout (operations run until client disconnect or
        /// their own duration elapses). This is the sentinel used internally when the
        /// user does not configure <see cref="OperationTimeoutSeconds"/>.
        /// </summary>
        public const int NoOperationTimeout = -1;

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
        /// operations. When set to a positive value, the server will cancel any
        /// operation whose elapsed wall-clock time exceeds this threshold. The
        /// timeout is linked with the HTTP client disconnect token so that either
        /// signal aborts the collection. A value of <c>-1</c> (or <c>null</c>)
        /// disables the server-side timeout — operations run until the client
        /// disconnects or their own <c>durationSeconds</c> elapses.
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
        [Range(0, int.MaxValue)]
        public int? OperationTimeoutSeconds { get; set; }
    }
}
