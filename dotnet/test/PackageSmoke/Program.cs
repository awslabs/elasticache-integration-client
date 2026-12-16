// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.ElastiCache.Integrations;
using Amazon.Runtime;

using var origin = new RejectingOrigin();
await using var client = ElastiCacheIntegrationsClient.CreateDynamoDBClient(
    new AnonymousAWSCredentials(),
    new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USWest2 },
    new SmokeInterceptor(),
    origin);

var response = await client.GetItemAsync(new GetItemRequest
{
    TableName = "Smoke",
    Key = new Dictionary<string, AttributeValue> { ["pk"] = new() { S = "42" } },
});
if (response.Item["pk"].S != "42")
{
    throw new InvalidOperationException("The packaged interceptor did not serve the SDK request.");
}

try
{
    await using var cache = await ElastiCacheIntegrationsCache.OpenAsync(
        new ElastiCacheIntegrationsClientOptions
        {
            Endpoint = "localhost:6379",
            CacheName = "smoke",
            Region = "us-west-2",
            UserId = "invalid.user",
        },
        new AnonymousAWSCredentials());
    throw new InvalidOperationException("The packaged IAM toolkit accepted an invalid user ID.");
}
catch (ElastiCacheIntegrationsConfigurationException error) when (error.Message.Contains("UserId"))
{
    // Toolkit validation runs before opening a cache connection.
}

sealed class SmokeInterceptor : IElastiCacheIntegrationsRequestInterceptor
{
    public ValueTask<HttpResponseMessage?> InterceptAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
        => ValueTask.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"Item":{"pk":{"S":"42"}}}"""),
        });

    public void Dispose() { }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class RejectingOrigin : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
        => throw new InvalidOperationException("The package smoke test must not contact origin.");
}
