// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Tracing;

namespace Amazon.ElastiCache.Integrations;

[EventSource(Name = "Amazon-ElastiCache-Integrations")]
internal sealed class CacheEventSource : EventSource
{
    internal static readonly CacheEventSource Log = new();

    private CacheEventSource()
    {
    }

    [Event(1, Level = EventLevel.Error, Message = "Config refresh rejected (CONFIG_INVALID). Keeping the last confirmed config until it expires.")]
    public void ConfigRefreshRejected() => WriteEvent(1);
}
