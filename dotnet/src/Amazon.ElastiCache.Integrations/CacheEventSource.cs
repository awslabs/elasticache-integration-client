// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Tracing;

namespace Amazon.ElastiCache.Integrations;

/// <summary>
/// Diagnostic events. A server error reply contributes only its code to a payload, and other
/// failures appear as their exception message. Repeated reauthentication failures are written for
/// the first and then every 100th consecutive failure, as in the other clients.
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

    internal static bool ShouldReport(long consecutiveFailures) =>
        consecutiveFailures == 1 || consecutiveFailures % RepeatedFailureInterval == 0;

    /// <summary>
    /// Describes a failure for an event payload. A server error keeps only its code, because the
    /// server's text can echo what it was sent.
    /// </summary>
    internal static string Describe(Exception error) => Bounded(error switch
    {
        ElastiCacheIntegrationsRejectedException { Code: { Length: > 0 and <= 64 } code }
            when code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') => $"The cache returned {code}.",
        ElastiCacheIntegrationsRejectedException => "The cache returned ERR.",
        _ => error.Message,
    });

    internal static string Bounded(string detail) =>
        detail.Length <= MaxDetailLength ? detail : string.Concat(detail.AsSpan(0, MaxDetailLength), "...");

    [Event(1, Level = EventLevel.Error,
        Message = "Config refresh failed: the cache rejected the overrides (CONFIG_INVALID). " +
            "Keeping the last good config until the staleness window drops the connection")]
    public void ConfigRefreshRejected() => WriteEvent(1);

    [Event(2, Level = EventLevel.Error,
        Message = "Config refresh failed: the config has a predicate this client cannot evaluate. " +
            "Keeping the last good config until the staleness window drops the connection")]
    public void RefreshConfigUnevaluable() => WriteEvent(2);

    [Event(3, Level = EventLevel.Error,
        Message = "Configuring a connection failed: the config has a predicate this client cannot evaluate. " +
            "The connection is closed and retried")]
    public void ReconnectConfigUnevaluable() => WriteEvent(3);

    [Event(4, Level = EventLevel.Warning, Message = "Ignoring predicate variable '{0}': reserved context name")]
    public void ReservedPredicateVariable(string name) => WriteEvent(4, name);

    [Event(5, Level = EventLevel.Warning,
        Message = "A DynamoDB request was signed with credentials other than the cache's, so it went to DynamoDB directly.")]
    public void RequestSignedWithOtherCredentials() => WriteEvent(5);

    [Event(6, Level = EventLevel.Warning,
        Message = "aws_elasticache_integration_client connection lost; reconnecting in the background, retry connection; " +
            "upon failure requests fall back to the origin service")]
    public void ConnectionLost(string reason) => WriteEvent(6, reason);

    [Event(7, Level = EventLevel.Informational,
        Message = "aws_elasticache_integration_client connection re-established after {0} attempt(s)")]
    public void Reconnected(long attempts) => WriteEvent(7, attempts);

    [Event(8, Level = EventLevel.Verbose,
        Message = "aws_elasticache_integration_client reconnect attempt {0} failed ({1}); retrying in {2}s")]
    public void ReconnectFailed(long attempt, string error, double delaySeconds) => WriteEvent(8, attempt, error, delaySeconds);

    [Event(9, Level = EventLevel.Error,
        Message = "Configuring a connection failed: the cache rejected the overrides (CONFIG_INVALID). " +
            "The connection is closed and retried")]
    public void ReconnectConfigRejected() => WriteEvent(9);

    [Event(10, Level = EventLevel.Warning,
        Message = "ElastiCacheIntegrations background task aws-elasticache-integration-client-reauth failed ({1} in a row); " +
            "retrying. The cache keeps serving meanwhile.")]
    public void ReauthenticationFailed(string error, long failures) => WriteEvent(10, error, failures);

    [Event(11, Level = EventLevel.Warning, Message = "Config refresh failed; keeping the current config: {0}")]
    public void ConfigRefreshFailed(string error) => WriteEvent(11, error);

    [Event(12, Level = EventLevel.Warning,
        Message = "No config confirmed for {0}s; dropping the connection so a new one resolves it")]
    public void StaleConfigDropped(int seconds) => WriteEvent(12, seconds);
}
