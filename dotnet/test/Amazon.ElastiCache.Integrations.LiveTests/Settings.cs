// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations.LiveTests;

/// <summary>
/// The live test settings. The variable names match <c>.env.example</c>. An empty value counts as unset.
/// <paramref name="TunnelHost"/> is set when a local tunnel, such as an SSM port forward, reaches the cache.
/// </summary>
public sealed record Settings(
    string Host,
    string Port,
    string CacheName,
    string UserId,
    string? CaCertPath,
    string TableName,
    string Region,
    string? TunnelHost)
{
    /// <summary>Reads the settings. A missing required variable fails, because running these tests means the caller expects a cache.</summary>
    public static Settings FromEnvironment()
    {
        string[] missing = [.. new[] { "ELASTICACHE_CACHE_HOST", "ELASTICACHE_CACHE_NAME" }.Where(name => Env(name) is null)];
        if (missing.Length > 0)
        {
            throw new InvalidOperationException($"set {string.Join(" and ", missing)} to run the live tests");
        }

        return new Settings(
            Host: Env("ELASTICACHE_CACHE_HOST")!,
            Port: Env("ELASTICACHE_CACHE_PORT") ?? "6379",
            CacheName: Env("ELASTICACHE_CACHE_NAME")!,
            UserId: Env("ELASTICACHE_CACHE_USER_ID") ?? "default.iam-user",
            CaCertPath: Env("ELASTICACHE_CA_CERT"),
            TableName: Env("ELASTICACHE_TABLE_NAME") ?? "ElastiCacheIntegrationsTestTable",
            Region: Env("AWS_REGION") ?? "us-east-1",
            TunnelHost: Env("ELASTICACHE_TUNNEL_HOST"));
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
