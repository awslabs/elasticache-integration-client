// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations.Tests;

public class RuntimeOptionsTests
{
    [Theory]
    [InlineData(0, 100, 16 * 1024 * 1024, 100, nameof(ElastiCacheIntegrationsClientOptions.ConfigTimeoutMs))]
    [InlineData(2000, 0, 16 * 1024 * 1024, 100, nameof(ElastiCacheIntegrationsClientOptions.MaxPending))]
    [InlineData(2000, 100, 0, 100, nameof(ElastiCacheIntegrationsClientOptions.MaxResponseSize))]
    [InlineData(2000, 100, 16 * 1024 * 1024, -1, nameof(ElastiCacheIntegrationsClientOptions.ReconnectWaitMs))]
    public void RejectsInvalidRuntimeSettings(int configTimeout, int maxPending, int maxResponseSize, int reconnectWait, string field)
    {
        var options = new ElastiCacheIntegrationsClientOptions
        {
            Endpoint = "cache.example.com:6379",
            CacheName = "cache",
            Region = "us-east-1",
            ConfigTimeoutMs = configTimeout,
            MaxPending = maxPending,
            MaxResponseSize = maxResponseSize,
            ReconnectWaitMs = reconnectWait,
        };
        Assert.StartsWith($"ElastiCacheIntegrationsClientOptions.{field} ",
            Assert.Throws<ElastiCacheIntegrationsConfigurationException>(() => OptionsValidator.ValidateRuntime(options)).Message);
    }
}
