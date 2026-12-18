// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using Amazon.DynamoDBv2.Model;

namespace Amazon.ElastiCache.Integrations.LiveTests;

/// <summary>Writes through the cache reach DynamoDB.</summary>
public sealed class WritesLiveTests(Clients clients) : LiveTestBase(clients)
{
    [Fact]
    public async Task PutItemIsVisibleToAConsistentOriginRead()
    {
        var item = Items.New("write");

        await Clients.Cached.PutItemAsync(new PutItemRequest { TableName = Items.Table, Item = item }, TestContext.Current.CancellationToken);

        Assert.Equal(Items.Describe(item), Items.Describe(await Items.StoredAsync(item)));
    }

    [Fact]
    public async Task DeleteItemAndBatchWriteItemChangeDynamoDb()
    {
        var deleted = await Items.SeedAsync("delete");
        var batchDeleted = await Items.SeedAsync("batch-delete");
        var batchPut = Items.New("batch-put");

        await Clients.Cached.DeleteItemAsync(new DeleteItemRequest { TableName = Items.Table, Key = Items.Key(deleted) }, TestContext.Current.CancellationToken);
        await Clients.Cached.BatchWriteItemAsync(new BatchWriteItemRequest
        {
            RequestItems = new()
            {
                [Items.Table] =
                [
                    new WriteRequest { PutRequest = new PutRequest { Item = batchPut } },
                    new WriteRequest { DeleteRequest = new DeleteRequest { Key = Items.Key(batchDeleted) } },
                ],
            },
        }, TestContext.Current.CancellationToken);

        Assert.Null(await Items.StoredAsync(deleted));
        Assert.Null(await Items.StoredAsync(batchDeleted));
        Assert.Equal(Items.Describe(batchPut), Items.Describe(await Items.StoredAsync(batchPut)));
    }
}
