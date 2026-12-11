// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using Amazon.Runtime;
using AWS.DeveloperToolkit.ElastiCache;

namespace Amazon.ElastiCache.Integrations;

/// <summary>Adapts the toolkit's fresh IAM tokens to the cache connection lifecycle.</summary>
internal sealed class IamAuthTokenProvider
{
    internal const string NoCredentialsMessage = "No AWS credentials available for IAM auth token generation";
    internal const string FailedMessage = "Failed to generate IAM auth token";

    private readonly ElastiCacheIamAuthTokenProvider _provider;
    private readonly object _gate = new();
    private Task<string>? _pendingToken;

    public IamAuthTokenProvider(string cacheName, string userId, string region, AWSCredentials credentials, TimeProvider? timeProvider = null)
    {
        try
        {
            _provider = new ElastiCacheIamAuthTokenProvider(new IamAuthTokenOptions
            {
                ServerlessCacheName = cacheName,
                UserId = userId,
                Region = region,
            }, credentials, timeProvider);
        }
        catch (InvalidParameterException e)
        {
            var parameter = e.ParamName == nameof(IamAuthTokenOptions.ServerlessCacheName)
                ? nameof(ElastiCacheIntegrationsClientOptions.CacheName)
                : nameof(ElastiCacheIntegrationsClientOptions.UserId);
            throw new ElastiCacheIntegrationsConfigurationException($"Invalid IAM authentication settings for {parameter}.", e);
        }
    }

    public async ValueTask<(string UserId, string Token)> GetAuthAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<string> pending;
        lock (_gate)
        {
            // The toolkit cannot cancel an SDK credential read. Share an unfinished
            // request if reconnect or reauthentication needs a token before it finishes.
            if (_pendingToken is null || _pendingToken.IsCompleted)
            {
                _pendingToken = _provider.GetTokenAsync();
                _ = _pendingToken.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            pending = _pendingToken;
        }

        try
        {
            return (_provider.UserId, await pending.WaitAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (ConfigurationException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw e.InnerException is null
                ? new ElastiCacheIntegrationsConnectionException(NoCredentialsMessage)
                : new ElastiCacheIntegrationsConnectionException(FailedMessage, e.InnerException);
        }
    }
}
