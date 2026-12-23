// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using Amazon.DynamoDBv2.Model;

namespace Amazon.ElastiCache.Integrations.LiveTests;

/// <summary>Reads through the cache: GetItem, Query, BatchGetItem and Scan.</summary>
public sealed class ReadsLiveTests(Clients clients) : LiveTestBase(clients)
{
    private const int Concurrency = 16;

    [Fact]
    public async Task CacheServesAnItemAfterItIsDeletedFromDynamoDb()
    {
        var item = await Items.SeedAsync("hit");

        Assert.Equal(Items.Describe(item), Items.Describe(await GetCachedAsync(item)));
        await Items.DeleteFromOriginAsync(item);

        Assert.Equal(Items.Describe(item), Items.Describe(await GetCachedAsync(item)));
    }

    [Fact]
    public async Task ConcurrentReadsMatchTheirKeysAndHitTheCache()
    {
        var seeded = new List<Dictionary<string, AttributeValue>>();
        for (var index = 0; index < Concurrency; index++)
        {
            seeded.Add(await Items.SeedAsync($"concurrent-{index}"));
        }

        async Task<string> ReadAllAsync() =>
            Items.Describe(await Task.WhenAll(seeded.Select(GetCachedAsync)));

        // A response that reached the wrong caller would carry another key's item.
        Assert.Equal(Items.Describe(seeded), await ReadAllAsync());
        foreach (var item in seeded)
        {
            await Items.DeleteFromOriginAsync(item);
        }

        Assert.Equal(Items.Describe(seeded), await ReadAllAsync());
    }

    [Fact]
    public async Task QueryReturnsTheSeededItem()
    {
        var item = await Items.SeedAsync("query");

        var response = await Clients.Cached.QueryAsync(new QueryRequest
        {
            TableName = Items.Table,
            KeyConditionExpression = "id = :id",
            ExpressionAttributeValues = new() { [":id"] = item["id"] },
        }, TestContext.Current.CancellationToken);

        Assert.Equal(Items.Describe(item), Items.Describe(response.Items));
    }

    [Fact]
    public async Task LargeBinaryItemSurvivesAMissAndAHitByteForByte()
    {
        // DynamoDB caps an item at 400 KB, so this stays just under the limit.
        var item = await Items.SeedAsync("large", new()
        {
            ["payload"] = new() { B = new MemoryStream(RandomNumberGenerator.GetBytes(380_000)) },
            ["text"] = new() { S = "café ✓ 日本語 \U0001f680" },
        });

        Assert.Equal(Items.Describe(item), Items.Describe(await GetCachedAsync(item)));
        await Items.DeleteFromOriginAsync(item);

        Assert.Equal(Items.Describe(item), Items.Describe(await GetCachedAsync(item)));
    }

    [Fact]
    public async Task BatchGetItemAndScanReturnEverySeededItem()
    {
        var seeded = new List<Dictionary<string, AttributeValue>>();
        for (var index = 0; index < 3; index++)
        {
            seeded.Add(await Items.SeedAsync($"batch-{index}"));
        }

        var batch = await Clients.Cached.BatchGetItemAsync(new BatchGetItemRequest
        {
            RequestItems = new() { [Items.Table] = new KeysAndAttributes { Keys = [.. seeded.Select(Items.Key)] } },
        }, TestContext.Current.CancellationToken);
        // A Scan page covers at most 1 MB before the filter runs, and the shared table is larger.
        var scanned = new List<Dictionary<string, AttributeValue>>();
        var request = new ScanRequest
        {
            TableName = Items.Table,
            FilterExpression = "begins_with(id, :prefix)",
            ExpressionAttributeValues = new() { [":prefix"] = new() { S = $"{Items.Prefix}-batch-" } },
        };
        do
        {
            var page = await Clients.Cached.ScanAsync(request, TestContext.Current.CancellationToken);
            scanned.AddRange(page.Items);
            request.ExclusiveStartKey = page.LastEvaluatedKey;
        }
        while (request.ExclusiveStartKey is { Count: > 0 });

        Assert.True(batch.UnprocessedKeys is null or { Count: 0 });
        Assert.Equal(Items.Describe(seeded), Items.Describe(ById(batch.Responses[Items.Table])));
        Assert.Equal(Items.Describe(seeded), Items.Describe(ById(scanned)));
    }

    private static IEnumerable<Dictionary<string, AttributeValue>> ById(IEnumerable<Dictionary<string, AttributeValue>> found) =>
        found.OrderBy(item => item["id"].S, StringComparer.Ordinal);

    private async Task<Dictionary<string, AttributeValue>> GetCachedAsync(Dictionary<string, AttributeValue> item) =>
        (await Clients.Cached.GetItemAsync(new GetItemRequest { TableName = Items.Table, Key = Items.Key(item) })).Item;
}
