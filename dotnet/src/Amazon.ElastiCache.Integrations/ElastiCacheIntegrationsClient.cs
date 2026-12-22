// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using Amazon.DynamoDBv2;
using Amazon.Runtime;

namespace Amazon.ElastiCache.Integrations;

/// <summary>Installs an HTTP interceptor into AWS SDK clients.</summary>
public static class ElastiCacheIntegrationsClient
{
    /// <summary>
    /// Opens a cache session and creates an SDK client that routes eligible DynamoDB requests
    /// through it. The returned client owns the cache session.
    /// </summary>
    /// <remarks>
    /// The cache serves only requests signed with <paramref name="credentials"/>, the identity it
    /// signed in with. <paramref name="config"/> keeps the integration installed, so another client
    /// created from it also uses the cache for requests signed with the same credentials.
    /// </remarks>
    public static async Task<ElastiCacheIntegrationsDynamoDBClient> CreateDynamoDBClientAsync(
        AWSCredentials credentials,
        AmazonDynamoDBConfig config,
        ElastiCacheIntegrationsClientOptions options,
        HttpMessageHandler? originHandler = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(config);
        OptionsValidator.Validate(options);
        using var installation = new ElastiCacheIntegrationsHandle.ConfigInstallation(config);
        EnsureSameRegion(config, options);

        var predicates = new RoutingPredicates();
        var cache = await ElastiCacheIntegrationsCache.OpenAsync(options, credentials, cancellationToken, predicates.Validate)
            .ConfigureAwait(false);
        try
        {
            var handle = new ElastiCacheIntegrationsHandle(
                new DynamoDbCacheInterceptor(cache, predicates, credentials), originHandler);
            return AttachAndCreateClient(credentials, config, handle, installation);
        }
        catch
        {
            await cache.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Installs <paramref name="interceptor"/> into an AWS SDK client configuration.
    /// The returned handle owns the interceptor; the caller continues to own
    /// <paramref name="originHandler"/>.
    /// </summary>
    public static ElastiCacheIntegrationsHandle Install(
        ClientConfig config,
        IElastiCacheIntegrationsRequestInterceptor interceptor,
        HttpMessageHandler? originHandler = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(interceptor);

        var handle = new ElastiCacheIntegrationsHandle(interceptor, originHandler);
        try
        {
            handle.Attach(config);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates a DynamoDB client that owns its installed integration.
    /// Credentials remain the AWS SDK's responsibility and are not used by the
    /// integration foundation.
    /// </summary>
    public static ElastiCacheIntegrationsDynamoDBClient CreateDynamoDBClient(
        AWSCredentials credentials,
        AmazonDynamoDBConfig config,
        IElastiCacheIntegrationsRequestInterceptor interceptor,
        HttpMessageHandler? originHandler = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(interceptor);

        var handle = new ElastiCacheIntegrationsHandle(interceptor, originHandler);
        ElastiCacheIntegrationsHandle.ConfigInstallation? installation = null;
        try
        {
            installation = new(config);
            return AttachAndCreateClient(credentials, config, handle, installation);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        finally
        {
            installation?.Dispose();
        }
    }

    private static ElastiCacheIntegrationsDynamoDBClient AttachAndCreateClient(
        AWSCredentials credentials,
        AmazonDynamoDBConfig config,
        ElastiCacheIntegrationsHandle handle,
        ElastiCacheIntegrationsHandle.ConfigInstallation installation)
    {
        installation.Attach(handle);
        try
        {
            return new ElastiCacheIntegrationsDynamoDBClient(credentials, config, handle);
        }
        catch
        {
            config.HttpClientFactory = null;
            throw;
        }
    }

    // The cache token is signed for options.Region. The Java, Node.js and Python clients take that
    // Region from the DynamoDB client, so they cannot send a Region's requests to another Region's cache.
    private static void EnsureSameRegion(AmazonDynamoDBConfig config, ElastiCacheIntegrationsClientOptions options)
    {
        // Reading RegionEndpoint resolves the default Region, as the SDK client constructor does.
        // It is null when the configuration uses only a ServiceURL.
        if (config.RegionEndpoint is { } region
            && !string.Equals(region.SystemName, options.Region, StringComparison.OrdinalIgnoreCase))
        {
            throw new ElastiCacheIntegrationsConfigurationException(
                $"ElastiCacheIntegrationsClientOptions.Region is {options.Region}, but the DynamoDB client uses "
                + $"{region.SystemName}. Set both to the Region of the cache and the table.");
        }
    }
}

/// <summary>An AWS SDK DynamoDB client that owns its integration handle.</summary>
public sealed class ElastiCacheIntegrationsDynamoDBClient : AmazonDynamoDBClient, IAsyncDisposable
{
    internal ElastiCacheIntegrationsDynamoDBClient(
        AWSCredentials credentials,
        AmazonDynamoDBConfig config,
        ElastiCacheIntegrationsHandle handle)
        : base(credentials, config) => Handle = handle;

    /// <summary>The installed integration owned by this client.</summary>
    public ElastiCacheIntegrationsHandle Handle { get; }

    /// <summary>Drains active interception calls before disposing the SDK client.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await Handle.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            Dispose();
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
            {
                Handle.Dispose();
            }
        }
        finally
        {
            base.Dispose(disposing);
        }
    }
}
