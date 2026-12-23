// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace Amazon.ElastiCache.Integrations.LiveTests;

/// <summary>
/// Builds, seeds and cleans up one test's items. Each test gets its own ID prefix, so its first read
/// is a cache miss and concurrent runs against the shared table stay apart.
/// </summary>
internal sealed class Items(AmazonDynamoDBClient origin, string table) : IAsyncDisposable
{
    private const int OriginSettleTimeoutMs = 5000;

    private readonly List<string> _ids = [];

    public string Table { get; } = table;

    public string Prefix { get; } = $"eic-live-{Guid.NewGuid()}";

    /// <summary>Returns an item that cleanup will delete, without writing it.</summary>
    public Dictionary<string, AttributeValue> New(string suffix, Dictionary<string, AttributeValue>? attributes = null)
    {
        var id = $"{Prefix}-{suffix}";
        _ids.Add(id);
        var item = new Dictionary<string, AttributeValue>
        {
            ["id"] = new() { S = id },
            ["name"] = new() { S = "elasticache-integrations-widget" },
            ["description"] = new() { S = "e2e test item for ElastiCache Integrations caching" },
        };
        foreach (var (name, value) in attributes ?? [])
        {
            item[name] = value;
        }

        return item;
    }

    /// <summary>
    /// Writes an item straight to DynamoDB, waits until a normal read returns it, and returns it. On a
    /// miss the cache reads DynamoDB without strong consistency, and such a read can miss an item
    /// written moments earlier.
    /// </summary>
    public async Task<Dictionary<string, AttributeValue>> SeedAsync(string suffix, Dictionary<string, AttributeValue>? attributes = null)
    {
        var item = New(suffix, attributes);
        await origin.PutItemAsync(new PutItemRequest { TableName = Table, Item = item });
        await WaitForOriginAsync(item, present: true);
        return item;
    }

    /// <summary>The key of <paramref name="item"/>, for a GetItem or DeleteItem.</summary>
    public static Dictionary<string, AttributeValue> Key(Dictionary<string, AttributeValue> item) => new() { ["id"] = item["id"] };

    /// <summary>The item as DynamoDB holds it now, read with strong consistency, or null when it is gone.</summary>
    public async Task<Dictionary<string, AttributeValue>?> StoredAsync(Dictionary<string, AttributeValue> item)
    {
        var response = await origin.GetItemAsync(new GetItemRequest { TableName = Table, Key = Key(item), ConsistentRead = true });
        return response.Item is { Count: > 0 } stored ? stored : null;
    }

    /// <summary>
    /// Deletes an item straight from DynamoDB, so only the cache still has it. Waits until a normal read
    /// misses the item too. A cached read that still returns it is then a cache hit, not a cache miss
    /// that read stale data from DynamoDB.
    /// </summary>
    public async Task DeleteFromOriginAsync(Dictionary<string, AttributeValue> item)
    {
        await origin.DeleteItemAsync(new DeleteItemRequest { TableName = Table, Key = Key(item) });
        Assert.Null(await StoredAsync(item));
        await WaitForOriginAsync(item, present: false);
    }

    /// <summary>Renders items so that equal items compare equal and a mismatch prints readably. A binary value shows as its hash.</summary>
    public static string Describe(IEnumerable<Dictionary<string, AttributeValue>?> items) =>
        string.Join('\n', items.Select(item => item is null
            ? "(none)"
            : string.Join(',', item.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={DescribeValue(pair.Value)}"))));

    public static string Describe(Dictionary<string, AttributeValue>? item) => Describe([item]);

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _ids)
        {
            await origin.DeleteItemAsync(new DeleteItemRequest { TableName = Table, Key = new() { ["id"] = new() { S = id } } });
        }
    }

    private static string DescribeValue(AttributeValue value) =>
        value.S is not null ? $"S:{value.S}" : value.B is not null ? $"B:{Convert.ToHexString(SHA256.HashData(value.B.ToArray()))}" : "(unsupported)";

    /// <summary>Waits until a normal, eventually consistent DynamoDB read finds <paramref name="item"/> or misses it.</summary>
    private async Task WaitForOriginAsync(Dictionary<string, AttributeValue> item, bool present)
    {
        // The deadline also cancels a read in flight, so a slow request or SDK retry cannot outlast it.
        using var deadline = new CancellationTokenSource(OriginSettleTimeoutMs);
        try
        {
            while (true)
            {
                var response = await origin.GetItemAsync(new GetItemRequest { TableName = Table, Key = Key(item) }, deadline.Token);
                if ((response.Item is { Count: > 0 }) == present)
                {
                    return;
                }

                await Task.Delay(10, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"DynamoDB did not {(present ? "return" : "stop returning")} {item["id"].S} within {OriginSettleTimeoutMs} ms of the write");
        }
    }
}
