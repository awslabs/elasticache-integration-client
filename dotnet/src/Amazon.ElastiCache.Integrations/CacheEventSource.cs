// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Tracing;

namespace Amazon.ElastiCache.Integrations;

/// <summary>
/// Diagnostic events. Payloads hold library messages only, never tokens or request data. Events
/// for repeated failures are written for the first and then every 100th consecutive failure.
/// </summary>
[EventSource(Name = "Amazon-ElastiCache-Integrations")]
internal sealed class CacheEventSource : EventSource
{
    internal static readonly CacheEventSource Log = new();

    /// <summary>How often a repeated failure is written: the first, then every this many.</summary>
    internal const int RepeatedFailureInterval = 100;

    private CacheEventSource()
    {
    }

    private const int MaxDetailLength = 256;

    internal static bool ShouldReport(long consecutiveFailures) => consecutiveFailures % RepeatedFailureInterval == 1;

    /// <summary>
    /// Describes a failure for an event payload. A server error keeps only its code, because the
    /// server's text can echo what it was sent.
    /// </summary>
    internal static string Describe(Exception error) => Bounded(error switch
    {
        ElastiCacheIntegrationsOverridesRejectedException => "The cache rejected the config overrides (CONFIG_INVALID).",
        ElastiCacheIntegrationsRejectedException rejected => $"The cache returned {SafeCode(rejected.Code)}.",
        _ => error.Message,
    });

    internal static string Bounded(string detail) =>
        detail.Length <= MaxDetailLength ? detail : string.Concat(detail.AsSpan(0, MaxDetailLength), "...");

    private static string SafeCode(string code) =>
        code.Length is > 0 and <= 64 && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? code : "ERR";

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

    [Event(4, Level = EventLevel.Warning, Message = "Ignoring predicate variable '{0}': reserved context name")]
    public void ReservedPredicateVariable(string name) => WriteEvent(4, name);

    [Event(5, Level = EventLevel.Warning,
        Message = "A DynamoDB request was signed with credentials other than the cache's, so it went to DynamoDB directly.")]
    public void RequestSignedWithOtherCredentials() => WriteEvent(5);

    [Event(6, Level = EventLevel.Warning, Message = "The cache connection was lost: {0} Reconnecting in the background.")]
    public void ConnectionLost(string reason) => WriteEvent(6, reason);

    [Event(7, Level = EventLevel.Informational, Message = "Reconnected to the cache.")]
    public void Reconnected() => WriteEvent(7);

    [Event(8, Level = EventLevel.Warning, Message = "Reconnect attempt {1} failed: {0} The client will continue to retry the connection.")]
    public void ReconnectFailed(string error, long attempt) => WriteEvent(8, error, attempt);

    [Event(9, Level = EventLevel.Error,
        Message = "Reconnect rejected: the cache rejected the overrides (CONFIG_INVALID). The client will continue to retry the connection.")]
    public void ReconnectConfigRejected() => WriteEvent(9);

    [Event(10, Level = EventLevel.Warning,
        Message = "Reauthentication failed {1} times in a row: {0} Keeping the connection and retrying with backoff.")]
    public void ReauthenticationFailed(string error, long failures) => WriteEvent(10, error, failures);

    [Event(11, Level = EventLevel.Warning, Message = "Config refresh failed {1} times in a row: {0} Keeping the last good config.")]
    public void ConfigRefreshFailed(string error, long failures) => WriteEvent(11, error, failures);

    [Event(12, Level = EventLevel.Warning,
        Message = "The cache has not confirmed its policy for {0} seconds (CachePolicyTimeoutSeconds). Dropping the connection to fetch a current policy.")]
    public void StaleConfigDropped(int seconds) => WriteEvent(12, seconds);
}
