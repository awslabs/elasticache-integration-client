// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography.X509Certificates;
using Amazon.DynamoDBv2;
using Amazon.Runtime;
using Amazon.Runtime.Credentials;

[assembly: AssemblyFixture(typeof(Amazon.ElastiCache.Integrations.LiveTests.Clients))]

namespace Amazon.ElastiCache.Integrations.LiveTests;

/// <summary>
/// The DynamoDB clients of a live run, created once because installing connects. <see cref="Origin"/>
/// is a plain client that seeds and checks the table. <see cref="Cached"/> has ElastiCache
/// Integrations installed and fails a GetItem, Query, Scan, BatchGetItem, PutItem, DeleteItem or
/// BatchWriteItem that reaches DynamoDB directly instead of through the cache.
/// </summary>
public sealed class Clients : IAsyncLifetime
{
    /// <summary>Operations the live cache serves. <see cref="Cached"/> fails one that reaches DynamoDB directly.</summary>
    private static readonly HashSet<string> CachedOperations =
        ["GetItem", "Query", "Scan", "BatchGetItem", "PutItem", "DeleteItem", "BatchWriteItem"];

    private RefuseDirectRequestsHandler? _originHandler;

    public Settings Settings { get; private set; } = null!;

    public AmazonDynamoDBClient Origin { get; private set; } = null!;

    public ElastiCacheIntegrationsDynamoDBClient Cached { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Settings = Settings.FromEnvironment();
        var credentials = DefaultAWSCredentialsIdentityResolver.GetCredentials();
        var region = RegionEndpoint.GetBySystemName(Settings.Region);
        Origin = new AmazonDynamoDBClient(credentials, region);
        _originHandler = new RefuseDirectRequestsHandler(new SocketsHttpHandler());

        // The options copy the roots when the client opens, so this collection can go afterwards.
        X509Certificate2Collection? caCertificates = null;
        try
        {
            if (Settings.CaCertPath is { } path)
            {
                caCertificates = [];
                caCertificates.ImportFromPemFile(path);
            }

            var options = new ElastiCacheIntegrationsClientOptions
            {
                // With a tunnel, connect to it and still check the certificate against the cache's name.
                Endpoint = $"{Settings.TunnelHost ?? Settings.Host}:{Settings.Port}",
                TlsServerName = Settings.Host,
                CacheName = Settings.CacheName,
                UserId = Settings.UserId,
                Region = Settings.Region,
                CaCertificates = caCertificates,
            };
            Cached = await ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
                credentials, new AmazonDynamoDBConfig { RegionEndpoint = region }, options, _originHandler);
        }
        finally
        {
            foreach (var certificate in caCertificates ?? [])
            {
                certificate.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        // The cached client does not own the origin handler it was given, so it closes first.
        if (Cached is not null)
        {
            await Cached.DisposeAsync();
        }

        _originHandler?.Dispose();
        Origin?.Dispose();
    }

    /// <summary>
    /// The origin handler of <see cref="Cached"/>. The client sends a request through it only when the
    /// cache did not serve it, so a cached operation here means the client went to DynamoDB itself.
    /// </summary>
    private sealed class RefuseDirectRequestsHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var target = request.Headers.TryGetValues("X-Amz-Target", out var values) ? values.FirstOrDefault() ?? "" : "";
            var operation = target[(target.LastIndexOf('.') + 1)..];
            if (CachedOperations.Contains(operation))
            {
                throw new InvalidOperationException($"{operation} went to DynamoDB directly instead of through the cache");
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
