// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations;

public sealed partial class ElastiCacheIntegrationsClientOptions
{
    /// <summary>Timeout in milliseconds for each AUTH, HELLO and config exchange, and for draining on async shutdown.</summary>
    public int ConfigTimeoutMs { get; init; } = 2000;

    /// <summary>Time in milliseconds that a request waits for a reconnect. Zero fails immediately.</summary>
    public int ReconnectWaitMs { get; init; } = 100;

    internal int MaxPending { get; init; } = 100;

    internal int MaxResponseSize { get; init; } = 16 * 1024 * 1024;
}

internal static partial class OptionsValidator
{
    public static void ValidateRuntime(ElastiCacheIntegrationsClientOptions options)
    {
        AtLeastOne(options.ConfigTimeoutMs, nameof(options.ConfigTimeoutMs));
        AtLeastOne(options.MaxPending, nameof(options.MaxPending));
        AtLeastOne(options.MaxResponseSize, nameof(options.MaxResponseSize));
        if (options.ReconnectWaitMs < 0)
        {
            throw Invalid(nameof(options.ReconnectWaitMs), "cannot be negative");
        }
    }
}
