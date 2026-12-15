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

    [Event(1, Level = EventLevel.Error,
        Message = "Config refresh failed: the cache rejected the overrides (CONFIG_INVALID). " +
            "Keeping the last good config until the staleness window drops the connection")]
    public void ConfigRefreshRejected() => WriteEvent(1);

    [Event(2, Level = EventLevel.Error,
        Message = "Config refresh rejected: the cache policy contains an unevaluable predicate. Keeping the last good config until it becomes stale.")]
    public void RefreshConfigUnevaluable() => WriteEvent(2);

    [Event(3, Level = EventLevel.Error,
        Message = "Reconnect rejected: the cache policy contains an unevaluable predicate. The client will continue to retry the connection.")]
    public void ReconnectConfigUnevaluable() => WriteEvent(3);

    [Event(4, Level = EventLevel.Warning, Message = "Ignoring predicate variable '{0}': reserved request context name.")]
    public void ReservedPredicateVariable(string name) => WriteEvent(4, name);
}
