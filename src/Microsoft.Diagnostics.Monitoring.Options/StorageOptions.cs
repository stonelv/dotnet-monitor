// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Diagnostics.Monitoring.Options;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.Diagnostics.Monitoring.WebApi
{
    public class StorageOptions
    {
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

        [Display(
            ResourceType = typeof(OptionsDisplayStrings),
            Description = nameof(OptionsDisplayStrings.DisplayAttributeDescription_StorageOptions_CollectionOperationTimeoutSeconds))]
        [Range(-1, int.MaxValue)]
        public int? CollectionOperationTimeoutSeconds { get; set; }
    }

    internal static class StorageOptionsDefaults
    {
        public const int CollectionOperationTimeoutSeconds = 300; // 5 minutes
    }

    internal static class StorageOptionsExtensions
    {
        public static int GetCollectionOperationTimeoutSeconds(this StorageOptions options) =>
            options.CollectionOperationTimeoutSeconds.GetValueOrDefault(StorageOptionsDefaults.CollectionOperationTimeoutSeconds);
    }
}
