// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using Amazon.DynamoDBv2.Model;

namespace Amazon.ElastiCache.Integrations.LiveTests;

/// <summary>DynamoDB errors reach the caller unchanged.</summary>
public sealed class ErrorsLiveTests(Clients clients) : LiveTestBase(clients)
{
    [Fact]
    public async Task OriginErrorReachesTheCaller()
    {
        // The test role may read eic-live-* tables, so DynamoDB, not IAM, answers this one.
        // The cached client fails the test if this read skips the cache, so the error came through it.
        var missing = new GetItemRequest
        {
            TableName = $"{Items.Prefix}-missing-table",
            Key = new() { ["id"] = new() { S = "missing" } },
        };

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Clients.Cached.GetItemAsync(missing, TestContext.Current.CancellationToken));
    }
}
