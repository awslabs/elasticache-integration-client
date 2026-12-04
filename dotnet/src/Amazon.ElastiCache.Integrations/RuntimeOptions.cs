// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations;

public sealed partial class ElastiCacheIntegrationsClientOptions
{
    internal int MaxPending { get; init; } = 100;

    internal int MaxResponseSize { get; init; } = 16 * 1024 * 1024;
}

internal static partial class OptionsValidator
{
    public static void ValidateRuntime(ElastiCacheIntegrationsClientOptions options)
    {
        AtLeastOne(options.MaxPending, nameof(options.MaxPending));
        AtLeastOne(options.MaxResponseSize, nameof(options.MaxResponseSize));
    }
}
