// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations.Tests;

public class RuntimeOptionsTests
{
    [Theory]
    [InlineData(0, 16 * 1024 * 1024, nameof(ElastiCacheIntegrationsClientOptions.MaxPending))]
    [InlineData(100, 0, nameof(ElastiCacheIntegrationsClientOptions.MaxResponseSize))]
    public void RejectsInvalidRuntimeSettings(int maxPending, int maxResponseSize, string field)
    {
        var options = new ElastiCacheIntegrationsClientOptions
        {
            Endpoint = "cache.example.com:6379",
            CacheName = "cache",
            Region = "us-east-1",
            MaxPending = maxPending,
            MaxResponseSize = maxResponseSize,
        };
        Assert.StartsWith($"ElastiCacheIntegrationsClientOptions.{field} ",
            Assert.Throws<ElastiCacheIntegrationsConfigurationException>(() => OptionsValidator.ValidateRuntime(options)).Message);
    }
}
