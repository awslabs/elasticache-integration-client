// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Amazon.ElastiCache.Integrations.Tests;

public class OptionsValidatorTests
{
    [Theory]
    [InlineData("cache.example.com:6379", "cache.example.com", 6379)]
    [InlineData("127.0.0.1:11211", "127.0.0.1", 11211)]
    [InlineData("::1:6379", "::1", 6379)]
    [InlineData("[::1]:6379", "::1", 6379)]
    public void ParsesEndpoint(string endpoint, string host, int port) =>
        Assert.Equal((host, port), OptionsValidator.ParseEndpoint(endpoint));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("noport")]
    [InlineData("host:")]
    [InlineData(":6379")]
    [InlineData("   :6379")]
    [InlineData("host:0")]
    [InlineData("host:70000")]
    [InlineData("host:abc")]
    public void RejectsInvalidEndpoint(string? endpoint) =>
        Assert.StartsWith("ElastiCacheIntegrationsClientOptions.Endpoint",
            Assert.Throws<ElastiCacheIntegrationsConfigurationException>(() => OptionsValidator.ParseEndpoint(endpoint)).Message);

    [Fact]
    public void ValidatesDefaults()
    {
        var options = ValidOptions();
        OptionsValidator.Validate(options);
        Assert.Equal(900, options.ReauthIntervalSeconds);
    }

    [Fact]
    public void RejectsNullOptions() =>
        Assert.Throws<ArgumentNullException>("options", () => OptionsValidator.Validate(null!));

    [Theory]
    [InlineData("Endpoint", "\"host:abc\"", "Endpoint")]
    [InlineData("CacheName", "\" \"", "CacheName")]
    [InlineData("CacheName", "\"cache/name\"", "CacheName")]
    [InlineData("Region", "\" \"", "Region")]
    [InlineData("Region", "\"us.east.1\"", "Region")]
    [InlineData("UserId", "\" \"", "UserId")]
    [InlineData("TlsServerName", "\" \"", "TlsServerName")]
    [InlineData("ConnectTimeoutMs", "0", "ConnectTimeoutMs")]
    [InlineData("CacheRequestTimeoutMs", "0", "CacheRequestTimeoutMs")]
    [InlineData("ReauthIntervalSeconds", "0", "ReauthIntervalSeconds")]
    [InlineData("ReauthIntervalSeconds", "43200", "ReauthIntervalSeconds")]
    [InlineData("CachePolicyTimeoutSeconds", "0", "CachePolicyTimeoutSeconds")]
    [InlineData("Reconnect", "null", "Reconnect")]
    [InlineData("Reconnect", """{"AttemptTimeoutMs":0}""", "Reconnect.AttemptTimeoutMs")]
    [InlineData("Reconnect", """{"FallbackDurationSeconds":-1}""", "Reconnect.FallbackDurationSeconds")]
    [InlineData("Reconnect", """{"BaseDelayMs":0}""", "Reconnect.BaseDelayMs")]
    [InlineData("Reconnect", """{"MaxDelayMs":99}""", "Reconnect.MaxDelayMs")]
    [InlineData("Reconnect", """{"Jitter":1}""", "Reconnect.Jitter")]
    [InlineData("Reconnect", """{"Jitter":-0.1}""", "Reconnect.Jitter")]
    [InlineData("CachePolicyOverrides", "null", "CachePolicyOverrides")]
    [InlineData("CachePolicyOverrides", """{"cached_tables":[" "]}""", "CachePolicyOverrides.CachedTables")]
    [InlineData("CachePolicyOverrides", """{"cached_operations":[null]}""", "CachePolicyOverrides.CachedOperations")]
    [InlineData("CachePolicyOverrides", """{"table_overrides":{" ":{}}}""", "CachePolicyOverrides.TableOverrides key")]
    [InlineData("CachePolicyOverrides", """{"table_overrides":{"t":null}}""", "CachePolicyOverrides.TableOverrides[\"t\"]")]
    [InlineData("CachePolicyOverrides", """{"item_ttl":-1}""", "CachePolicyOverrides.ItemTtl")]
    [InlineData("CachePolicyOverrides", """{"item_negative_ttl":-1}""", "CachePolicyOverrides.ItemNegativeTtl")]
    [InlineData("CachePolicyOverrides", """{"query_ttl":-1}""", "CachePolicyOverrides.QueryTtl")]
    [InlineData("CachePolicyOverrides", """{"table_overrides":{"t":{"scan_ttl":-1}}}""", "CachePolicyOverrides.TableOverrides[\"t\"].ScanTtl")]
    public void RejectsInvalidField(string property, string value, string field)
    {
        var json = Assert.IsType<JsonObject>(JsonSerializer.SerializeToNode(ValidOptions()));
        json[property] = JsonNode.Parse(value);
        AssertInvalid(json.Deserialize<ElastiCacheIntegrationsClientOptions>()!, field);
    }

    [Fact]
    public void RejectsUndefinedWriteBehavior() =>
        AssertInvalid(ValidOptions(new() { ItemWriteBehavior = (ItemWriteBehavior)999 }), "CachePolicyOverrides.ItemWriteBehavior");

    [Fact]
    public void RejectsModeledFieldsInExtra() =>
        AssertInvalid(ValidOptions(new() { Extra = new Dictionary<string, JsonElement> { ["cached_tables"] = JsonSerializer.SerializeToElement("t") } }),
            "CachePolicyOverrides.Extra[\"cached_tables\"]");

    [Fact]
    public void RejectsUndefinedExtraValues() =>
        AssertInvalid(ValidOptions(new() { Extra = new Dictionary<string, JsonElement> { ["future"] = default } }),
            "CachePolicyOverrides.Extra[\"future\"]");

    [Fact]
    public void SnapshotOwnsItsCertificatesAndSerializesOverrides()
    {
        using var original = CreateCertificate();
        var expected = original.RawData;
        var certificates = new X509Certificate2Collection(original);
        var tables = new List<string> { "original" };
        var (copy, overrides) = ValidOptions(new() { CachedTables = tables }, certificates).Snapshot();
        try
        {
            original.Dispose();
            certificates.Clear();
            tables[0] = "changed";

            Assert.Equal(expected, Assert.Single(copy.CaCertificates!.Cast<X509Certificate2>()).RawData);
            Assert.Equal("""{"version":"1.0","cached_tables":["original"]}"""u8.ToArray(), overrides);
        }
        finally
        {
            ElastiCacheIntegrationsClientOptions.DisposeAll(copy.CaCertificates);
        }
    }

    [Fact]
    public void SnapshotRejectsDisposedCertificates()
    {
        using var valid = CreateCertificate();
        using var disposed = CreateCertificate();
        var certificates = new X509Certificate2Collection { valid, disposed };
        disposed.Dispose();

        Assert.StartsWith("CaCertificates", Assert.Throws<ElastiCacheIntegrationsConfigurationException>(
            () => ValidOptions(certificates: certificates).Snapshot()).Message);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=cache.example.com", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
    }

    private static ElastiCacheIntegrationsClientOptions ValidOptions(
        ElastiCacheIntegrationsOverrides? overrides = null, X509Certificate2Collection? certificates = null) =>
        new()
        {
            Endpoint = "cache.example.com:6379",
            CacheName = "cache",
            Region = "us-east-1",
            CachePolicyOverrides = overrides ?? new(),
            CaCertificates = certificates,
        };

    private static void AssertInvalid(ElastiCacheIntegrationsClientOptions options, string field) =>
        Assert.StartsWith($"ElastiCacheIntegrationsClientOptions.{field} ",
            Assert.Throws<ElastiCacheIntegrationsConfigurationException>(() => OptionsValidator.Validate(options)).Message);
}
