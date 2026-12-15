// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.Runtime.Identity;

namespace Amazon.ElastiCache.Integrations.Tests;

public sealed class DynamoDbAuthorizationTests
{
    private const string ClientKey = "synthetic-client-key";
    private const string DefaultKey = "synthetic-default-key";
    private const string ResolverKey = "synthetic-resolver-key";
    private const string Allowed = """{"Item":{"pk":{"S":"allowed"}}}""";
    private const string Denied = """
        {"__type":"com.amazonaws.dynamodb.v20120810#AccessDeniedException","message":"Denied by test policy"}
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory(Timeout = 15000)]
    [InlineData("in-band", true)]
    [InlineData("in-band", false)]
    [InlineData("deferred", true)]
    [InlineData("deferred", false)]
    [InlineData("predicate decline", true)]
    [InlineData("predicate decline", false)]
    [InlineData("auth fallback", true)]
    [InlineData("auth fallback", false)]
    public async Task CacheIntegrationPreservesThePlainSdkDecision(string path, bool allowed)
    {
        var table = allowed ? "Allowed" : "Denied";
        using var baselineOrigin = new PolicyOrigin(ClientKey);
        var baselineConfig = Config();
        baselineConfig.HttpClientFactory = new OriginFactory(baselineOrigin);
        using var baseline = new AmazonDynamoDBClient(Credentials(ClientKey), baselineConfig);
        await AssertDecisionAsync(baseline, table, allowed);
        Assert.Equal(1, baselineOrigin.Calls);

        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new PolicyOrigin(ClientKey);
        var startup = ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
            Credentials(ClientKey), OverrideConfig(configDefault: true), new()
            {
                Endpoint = server.Endpoint,
                CacheName = "test-cache",
                Region = "us-east-1",
                CaCertificates = new X509Certificate2Collection(root),
            }, origin, TestContext.Current.CancellationToken);

        await server.AcceptAsync();
        var hello = await server.ReadCommandAsync();
        Assert.Equal(5, hello.Length);
        Assert.Equal(["HELLO", "3", "AUTH", "default.iam-user"], hello[..4]);
        var query = Uri.UnescapeDataString(new Uri("https://" + hello[4]).Query);
        var credentialScope = query.Split('&').Single(parameter => parameter.StartsWith("X-Amz-Credential=", StringComparison.Ordinal));
        var cacheKey = credentialScope["X-Amz-Credential=".Length..].Split('/')[0];
        Assert.True(cacheKey == ClientKey, "Cache IAM authentication used an unexpected access key.");
        Assert.True(query.Split('&').Contains("X-Amz-Security-Token=" + SessionToken(ClientKey)),
            "Cache IAM authentication used an unexpected session token.");

        await server.SendAsync("%1\r\n+proto\r\n:3\r\n");
        Assert.Equal("aws.config", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Bulk(path == "predicate decline"
            ? """{"refresh_interval":60,"predicates":[{"expr":"false"}]}"""
            : """{"refresh_interval":60,"predicates":[{"expr":"true"}]}"""));

        var usesOrigin = path is "predicate decline" or "auth fallback";
        await using (var integrated = await startup)
        {
            var call = AssertDecisionAsync(integrated, table, allowed);
            if (path != "predicate decline")
            {
                var frame = await server.ReadCommandAsync();
                Assert.Equal("aws.request", frame[0]);
                Assert.Equal("service=dynamodb&op=GetItem", frame[5]);
                var headers = frame[3].Split('\n').Select(line => line.Split(':', 2)[0]).ToArray();
                Assert.Contains("x-amz-target", headers);
                Assert.DoesNotContain("authorization", headers);
                Assert.DoesNotContain("x-amz-date", headers);
                Assert.DoesNotContain("x-amz-security-token", headers);
                Assert.DoesNotContain("x-amz-content-sha256", headers);
                Assert.False(frame.Any(argument => argument.Contains(SessionToken(ClientKey), StringComparison.Ordinal)),
                    "The SDK session token appeared in an aws.request argument.");

                var permits = PolicyAllows(cacheKey, frame[4]);
                var reply = MockCache.Served(permits ? Allowed : Denied, permits ? 200 : 400);
                await server.SendAsync(path switch
                {
                    "auth fallback" => "-AUTH_ERROR session expired\r\n",
                    "deferred" => "+decision\r\n" + MockCache.Push("decision", reply),
                    _ => reply,
                });
            }

            await call;
        }

        Assert.Equal(usesOrigin ? 1 : 0, origin.Calls);
        await server.WaitForCloseAsync();
    }

    [Theory]
    [InlineData(true, true, ClientKey)]
    [InlineData(false, true, DefaultKey)]
    [InlineData(false, false, ResolverKey)]
    public async Task InstallPreservesSdkCredentialPrecedence(bool explicitCredentials, bool configDefault, string expectedKey)
    {
        using var origin = new PolicyOrigin(expectedKey);
        var baselineConfig = OverrideConfig(configDefault);
        baselineConfig.HttpClientFactory = new OriginFactory(origin);
        using var baseline = NewSdkClient(baselineConfig, explicitCredentials);
        var installedConfig = OverrideConfig(configDefault);
        var interceptor = new DecliningInterceptor();
        await using var handle = ElastiCacheIntegrationsClient.Install(installedConfig, interceptor, origin);
        using var integrated = NewSdkClient(installedConfig, explicitCredentials);

        await AssertDecisionAsync(baseline, "Allowed", expectedKey != ResolverKey);
        await AssertDecisionAsync(integrated, "Allowed", expectedKey != ResolverKey);
        Assert.Equal(2, origin.Calls);
        Assert.Equal(1, interceptor.Calls);
    }

    private static async Task AssertDecisionAsync(AmazonDynamoDBClient client, string table, bool allowed)
    {
        var call = client.GetItemAsync(new GetItemRequest { TableName = table, Key = new() { ["pk"] = new("key") } }, Token);
        if (allowed)
        {
            var response = await call;
            Assert.Equal(HttpStatusCode.OK, response.HttpStatusCode);
            Assert.Equal("allowed", response.Item["pk"].S);
        }
        else
        {
            var error = await Assert.ThrowsAnyAsync<AmazonDynamoDBException>(() => call);
            Assert.Equal("AccessDeniedException", error.ErrorCode);
            Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        }
    }

    private static bool PolicyAllows(string key, string body) =>
        key is ClientKey or DefaultKey && body.Contains("\"TableName\":\"Allowed\"", StringComparison.Ordinal);

    private static string SessionToken(string key) => key + "-token";

    private static SessionAWSCredentials Credentials(string key) => new(key, "synthetic-secret", SessionToken(key));

    private static AmazonDynamoDBConfig Config() => new()
    {
        RegionEndpoint = RegionEndpoint.USEast1,
        MaxErrorRetry = 1,
        RetryMode = RequestRetryMode.Standard,
    };

    private static AmazonDynamoDBConfig OverrideConfig(bool configDefault)
    {
        var config = Config();
        config.DefaultAWSCredentials = configDefault ? Credentials(DefaultKey) : null;
        config.IdentityResolverConfiguration = new FixedResolver();
        return config;
    }

    private static AmazonDynamoDBClient NewSdkClient(AmazonDynamoDBConfig config, bool explicitCredentials) =>
        explicitCredentials ? new(Credentials(ClientKey), config) : new(config);

    private sealed class PolicyOrigin(string expectedKey) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            const string prefix = "AWS4-HMAC-SHA256 Credential=";
            Assert.True(request.Headers.NonValidated.TryGetValues("Authorization", out var values) && values.Count == 1,
                "DynamoDB signing did not produce a single Authorization header.");
            var authorization = values.ToString();
            Assert.True(authorization.StartsWith(prefix, StringComparison.Ordinal), "DynamoDB signing did not use SigV4.");
            var key = authorization[prefix.Length..].Split('/')[0];
            Assert.True(key == expectedKey, "DynamoDB signing used an unexpected access key.");
            Assert.True(request.Headers.TryGetValues("x-amz-security-token", out var tokens)
                && tokens.Single() == SessionToken(expectedKey), "DynamoDB signing used an unexpected session token.");
            Assert.True(request.Headers.Contains("x-amz-date"));

            var allowed = PolicyAllows(key, await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(allowed ? HttpStatusCode.OK : HttpStatusCode.BadRequest)
            {
                Content = new StringContent(allowed ? Allowed : Denied, Encoding.UTF8, "application/x-amz-json-1.0"),
                RequestMessage = request,
            };
        }
    }

    private sealed class OriginFactory(PolicyOrigin origin) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(origin, disposeHandler: false);
    }

    private sealed class DecliningInterceptor : IElastiCacheIntegrationsRequestInterceptor
    {
        public int Calls { get; private set; }

        public ValueTask<HttpResponseMessage?> InterceptAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult<HttpResponseMessage?>(null);
        }

        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FixedResolver : IIdentityResolverConfiguration, IIdentityResolver<AWSCredentials>
    {
        public IIdentityResolver GetIdentityResolver<T>() where T : BaseIdentity =>
            typeof(T) == typeof(AWSCredentials) ? this : throw new NotSupportedException();

        public AWSCredentials ResolveIdentity(IClientConfig clientConfig) => Credentials(ResolverKey);

        public Task<AWSCredentials> ResolveIdentityAsync(IClientConfig clientConfig, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResolveIdentity(clientConfig));

        BaseIdentity IIdentityResolver.ResolveIdentity(IClientConfig clientConfig) => ResolveIdentity(clientConfig);

        Task<BaseIdentity> IIdentityResolver.ResolveIdentityAsync(IClientConfig clientConfig, CancellationToken cancellationToken) =>
            Task.FromResult<BaseIdentity>(ResolveIdentity(clientConfig));
    }
}
