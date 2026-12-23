// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Reflection;
using System.Reflection.PortableExecutable;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.ElastiCache.Integrations;
using Amazon.Runtime;

var clientToken = RequireStrongName("Amazon.ElastiCache.Integrations.dll");
if (clientToken != "9DAC2EFCA822EA67")
{
    throw new InvalidOperationException("The packaged ElastiCache integration assembly identity changed.");
}

var toolkitToken = RequireStrongName("AWS.DeveloperToolkit.ElastiCache.dll");
if (toolkitToken == clientToken)
{
    throw new InvalidOperationException("The ElastiCache integration and Toolkit must use distinct strong-name keys.");
}

RequireStrongName("PackageSmoke.dll");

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

static string RequireStrongName(string fileName)
{
    var path = Path.Combine(AppContext.BaseDirectory, fileName);
    var token = AssemblyName.GetAssemblyName(path).GetPublicKeyToken();
    using var assembly = new PEReader(File.OpenRead(path));
    var header = assembly.PEHeaders.CorHeader;
    if (token is not { Length: 8 } || header is null || !header.Flags.HasFlag(CorFlags.StrongNameSigned)
        || header.StrongNameSignatureDirectory.Size == 0
        || !assembly.GetSectionData(header.StrongNameSignatureDirectory.RelativeVirtualAddress)
            .GetContent(0, header.StrongNameSignatureDirectory.Size).AsSpan().ContainsAnyExcept((byte)0))
    {
        throw new InvalidOperationException($"{fileName} must have a strong-name signature.");
    }

    var publicKeyToken = Convert.ToHexString(token);
    Console.WriteLine($"{fileName} public key token: {publicKeyToken}");
    return publicKeyToken;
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
