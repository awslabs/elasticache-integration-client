// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime.Credentials;

namespace Amazon.ElastiCache.Integrations.Tests;

[Trait("Category", "live")]
public sealed class LiveDynamoDbTests
{
    public static bool Enabled => Environment.GetEnvironmentVariable("ELASTICACHE_RUN_LIVE_TESTS") == "1";

    [Fact(SkipUnless = nameof(Enabled), Skip = "Set ELASTICACHE_RUN_LIVE_TESTS=1 to use a live cache.", Timeout = 90000)]
    public Task ConcurrentReadsReturnTheCorrectItemsOnMissesAndHits() => RunAsync(TestContext.Current.CancellationToken, async (live, token) =>
    {
        var ids = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => live.SeedAsync(token)));
        await ReadAllAsync();
        await Task.WhenAll(ids.Select(id => live.DeleteFromOriginAsync(id, token)));
        await ReadAllAsync();

        async Task ReadAllAsync()
        {
            var responses = await Task.WhenAll(ids.Select(id => live.Cached.GetItemAsync(live.Get(id), token)));
            Assert.Equal(ids, responses.Select(response => response.Item["id"].S));
        }
    });

    [Fact(SkipUnless = nameof(Enabled), Skip = "Set ELASTICACHE_RUN_LIVE_TESTS=1 to use a live cache.", Timeout = 90000)]
    public Task LargeBinaryItemSurvivesAMissAndAHit() => RunAsync(TestContext.Current.CancellationToken, async (live, token) =>
    {
        var payload = RandomNumberGenerator.GetBytes(380_000);
        using var stream = new MemoryStream(payload, writable: false);
        var id = await live.SeedAsync(token, new AttributeValue { B = stream });
        await VerifyAsync();
        await live.DeleteFromOriginAsync(id, token);
        await VerifyAsync();

        async Task VerifyAsync()
        {
            var item = (await live.Cached.GetItemAsync(live.Get(id), token)).Item;
            Assert.Equal(id, item["id"].S);
            Assert.Equal("café ✓ 日本語 🚀", item["name"].S);
            Assert.Equal(payload, item["payload"].B.ToArray());
        }
    });

    [Fact(SkipUnless = nameof(Enabled), Skip = "Set ELASTICACHE_RUN_LIVE_TESTS=1 to use a live cache.", Timeout = 90000)]
    public Task QueryBatchGetAndPaginatedScanReturnSeededItems() => RunAsync(TestContext.Current.CancellationToken, async (live, token) =>
    {
        var ids = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => live.SeedAsync(token)));
        var query = await live.Cached.QueryAsync(new QueryRequest
        {
            TableName = live.Table,
            KeyConditionExpression = "id = :id",
            ExpressionAttributeValues = new() { [":id"] = new(ids[0]) },
        }, token);
        Assert.Equal(ids[0], Assert.Single(query.Items)["id"].S);

        var batch = await live.Cached.BatchGetItemAsync(new BatchGetItemRequest
        {
            RequestItems = new() { [live.Table] = new KeysAndAttributes { Keys = ids.Select(Live.Key).ToList() } },
        }, token);
        Assert.Empty(batch.UnprocessedKeys ?? []);
        Assert.Equal(ids.Order(), batch.Responses[live.Table].Select(item => item["id"].S).Order());

        var scan = new ScanRequest
        {
            TableName = live.Table,
            FilterExpression = "begins_with(id, :prefix)",
            ExpressionAttributeValues = new() { [":prefix"] = new(live.Prefix) },
        };
        var scanned = new List<string>();
        do
        {
            var page = await live.Cached.ScanAsync(scan, token);
            scanned.AddRange((page.Items ?? []).Select(item => item["id"].S));
            scan.ExclusiveStartKey = page.LastEvaluatedKey;
        }
        while (scan.ExclusiveStartKey is { Count: > 0 });
        Assert.Equal(ids.Order(), scanned.Order());
    });

    [Fact(SkipUnless = nameof(Enabled), Skip = "Set ELASTICACHE_RUN_LIVE_TESTS=1 to use a live cache.", Timeout = 90000)]
    public Task PutDeleteAndBatchWriteChangeDynamoDb() => RunAsync(TestContext.Current.CancellationToken, async (live, token) =>
    {
        var id = live.NewId();
        await live.Cached.PutItemAsync(new PutItemRequest { TableName = live.Table, Item = Live.Key(id) }, token);
        Assert.Equal(id, (await live.ReadOriginAsync(id, token, consistent: true))["id"].S);

        var batchId = live.NewId();
        var response = await live.Cached.BatchWriteItemAsync(new BatchWriteItemRequest
        {
            RequestItems = new()
            {
                [live.Table] =
                [
                    new WriteRequest { PutRequest = new PutRequest { Item = Live.Key(batchId) } },
                    new WriteRequest { DeleteRequest = new DeleteRequest { Key = Live.Key(id) } },
                ],
            },
        }, token);
        Assert.Empty(response.UnprocessedItems ?? []);
        Assert.Empty(await live.ReadOriginAsync(id, token, consistent: true));
        Assert.Equal(batchId, (await live.ReadOriginAsync(batchId, token, consistent: true))["id"].S);

        await live.Cached.DeleteItemAsync(new DeleteItemRequest { TableName = live.Table, Key = Live.Key(batchId) }, token);
        Assert.Empty(await live.ReadOriginAsync(batchId, token, consistent: true));
    });

    [Fact(SkipUnless = nameof(Enabled), Skip = "Set ELASTICACHE_RUN_LIVE_TESTS=1 to use a live cache.", Timeout = 90000)]
    public Task OriginErrorReachesTheSdkCaller() => RunAsync(TestContext.Current.CancellationToken, async (live, token) =>
    {
        var request = new GetItemRequest { TableName = live.Prefix + "missing-table", Key = Live.Key("missing") };
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => live.Cached.GetItemAsync(request, token));
    });

    private static async Task RunAsync(CancellationToken token, Func<Live, CancellationToken, Task> test)
    {
        var host = Required("ELASTICACHE_CACHE_HOST");
        var cacheName = Required("ELASTICACHE_CACHE_NAME");
        var port = Setting("ELASTICACHE_CACHE_PORT") ?? "6379";
        var table = Setting("ELASTICACHE_TABLE_NAME") ?? "ElastiCacheIntegrationsTestTable";
        var region = Setting("AWS_REGION") ?? "us-east-1";
        var sdkRegion = RegionEndpoint.GetBySystemName(region);
        var config = new AmazonDynamoDBConfig { RegionEndpoint = sdkRegion };
        var roots = new X509Certificate2Collection();
        try
        {
            if (Setting("ELASTICACHE_CA_CERT") is { } caBundle)
            {
                roots.ImportFromPemFile(caBundle);
            }

            var tunnel = Setting("ELASTICACHE_TUNNEL_HOST");
            var options = new ElastiCacheIntegrationsClientOptions
            {
                Endpoint = $"{tunnel ?? host}:{port}",
                TlsServerName = tunnel is null ? null : host,
                CacheName = cacheName,
                Region = region,
                UserId = Setting("ELASTICACHE_CACHE_USER_ID") ?? "default.iam-user",
                CaCertificates = roots.Count == 0 ? null : roots,
                Reconnect = new() { FallbackDurationSeconds = 0 },
            };
            var credentials = await DefaultAWSCredentialsIdentityResolver.GetCredentialsAsync(config).WaitAsync(token);
            using var origin = new AmazonDynamoDBClient(credentials, sdkRegion);
            using var blockedOrigin = new BlockedOrigin();
            await using var cached = await ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
                credentials, config, options, blockedOrigin, token);
            await using var live = new Live(origin, cached, table);
            await test(live, token);
        }
        finally
        {
            foreach (var root in roots)
            {
                root.Dispose();
            }
        }
    }

    private static string Required(string name) => Setting(name)
        ?? throw new InvalidOperationException($"Set {name} to run the .NET live tests.");

    private static string? Setting(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : null;

    private sealed class BlockedOrigin : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A request from the live cache client went directly to DynamoDB.");
    }

    private sealed class Live(AmazonDynamoDBClient origin, AmazonDynamoDBClient cached, string table) : IAsyncDisposable
    {
        private readonly List<string> _ids = [];

        public string Prefix { get; } = $"eic-live-{Guid.NewGuid():N}-";
        public AmazonDynamoDBClient Cached => cached;
        public string Table => table;

        public string NewId()
        {
            var id = Prefix + _ids.Count;
            _ids.Add(id);
            return id;
        }

        public static Dictionary<string, AttributeValue> Key(string id) => new() { ["id"] = new(id) };

        public GetItemRequest Get(string id) => new() { TableName = Table, Key = Key(id) };

        public async Task<string> SeedAsync(CancellationToken token, AttributeValue? payload = null)
        {
            var id = NewId();
            var item = Key(id);
            item["name"] = new("café ✓ 日本語 🚀");
            if (payload is not null)
            {
                item["payload"] = payload;
            }

            await origin.PutItemAsync(new PutItemRequest { TableName = Table, Item = item }, token);
            await WaitForOriginAsync(id, present: true, token);
            return id;
        }

        public async Task DeleteFromOriginAsync(string id, CancellationToken token)
        {
            await origin.DeleteItemAsync(new DeleteItemRequest { TableName = Table, Key = Key(id) }, token);
            await WaitForOriginAsync(id, present: false, token);
        }

        public async Task<Dictionary<string, AttributeValue>> ReadOriginAsync(string id, CancellationToken token, bool consistent = false)
        {
            var request = Get(id);
            request.ConsistentRead = consistent;
            return (await origin.GetItemAsync(request, token)).Item ?? [];
        }

        private async Task WaitForOriginAsync(string id, bool present, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            while (((await ReadOriginAsync(id, deadline.Token)).Count > 0) != present)
            {
                await Task.Delay(200, deadline.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            // Cleanup also runs when the test's own token has been canceled.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await Task.WhenAll(_ids.Select(id =>
                origin.DeleteItemAsync(new DeleteItemRequest { TableName = Table, Key = Key(id) }, cleanup.Token)));
        }
    }
}
