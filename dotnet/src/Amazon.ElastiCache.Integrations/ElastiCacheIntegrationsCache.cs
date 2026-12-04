// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text.Json;
using Amazon.Runtime;

namespace Amazon.ElastiCache.Integrations;

/// <summary>An authenticated cache session. Instances support concurrent requests.</summary>
public sealed class ElastiCacheIntegrationsCache : IDisposable, IAsyncDisposable
{
    private readonly ElastiCacheIntegrationsClientOptions _options;
    private readonly IamAuthTokenProvider _auth;
    private readonly byte[] _overrides;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _admission;
    private readonly Task _supervisor;
    private ElastiCacheIntegrationsConnector? _connection;
    private TaskCompletionSource<ElastiCacheIntegrationsConnector> _available = NewAvailability();
    private Exception? _lastReconnectError;
    private Task? _closeTask;
    private bool _disposed;

    private ElastiCacheIntegrationsCache(ElastiCacheIntegrationsClientOptions options, IamAuthTokenProvider auth,
        byte[] overrides, ElastiCacheIntegrationsConnector connection)
    {
        _options = options;
        _auth = auth;
        _overrides = overrides;
        _connection = connection;
        _admission = new SemaphoreSlim(options.MaxPending, options.MaxPending);
        _supervisor = SuperviseAsync(connection, _stop.Token);
    }

    /// <summary>The current server config as JSON, or null while disconnected.</summary>
    public JsonElement? CurrentConfig
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _connection is { IsOpen: true } connection ? connection.Config?.Raw : null;
            }
        }
    }

    /// <summary>Opens a TLS connection, authenticates with IAM, and negotiates the cache config.</summary>
    /// <param name="options">Cache endpoint, identity and session settings.</param>
    /// <param name="credentials">AWS credential provider. Use the same provider as the origin SDK client.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    public static async Task<ElastiCacheIntegrationsCache> OpenAsync(
        ElastiCacheIntegrationsClientOptions options, AWSCredentials credentials, CancellationToken cancellationToken = default)
    {
        OptionsValidator.Validate(options);
        OptionsValidator.ValidateRuntime(options);
        ArgumentNullException.ThrowIfNull(credentials);
        cancellationToken.ThrowIfCancellationRequested();

        var auth = new IamAuthTokenProvider(options.CacheName, options.UserId, options.Region, credentials);
        var (snapshot, overrides) = options.Snapshot();
        try
        {
            var connection = await ConnectInitiallyAsync(snapshot, auth, overrides, cancellationToken).ConfigureAwait(false);
            return new ElastiCacheIntegrationsCache(snapshot, auth, overrides, connection);
        }
        catch
        {
            ElastiCacheIntegrationsClientOptions.DisposeAll(snapshot.CaCertificates);
            throw;
        }
    }

    /// <summary>Sends one request to the cache. A failed request is never replayed.</summary>
    /// <exception cref="ElastiCacheIntegrationsCacheUnavailableException">
    /// The outage has lasted at least <see cref="ElastiCacheIntegrationsReconnectPolicy.AttemptTimeoutMs"/>.
    /// </exception>
    public async Task<ElastiCacheIntegrationsResponse> SendAsync(
        ElastiCacheIntegrationsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        Task<ElastiCacheIntegrationsConnector>? available = null;
        ElastiCacheIntegrationsConnector connection;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_admission.Wait(0))
            {
                throw new ElastiCacheIntegrationsRequestNotSentException($"The cache session already has {_options.MaxPending} requests in flight.");
            }

            connection = _connection!;
            if (!connection.IsOpen)
            {
                available = _available.Task;
            }
        }

        try
        {
            if (available is not null)
            {
                try
                {
                    var elapsedMs = (long)Stopwatch.GetElapsedTime(connection.ClosedAt).TotalMilliseconds;
                    var wait = TimeSpan.FromMilliseconds(Math.Max(0, _options.Reconnect.AttemptTimeoutMs - elapsedMs));
                    connection = await available.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    throw new ElastiCacheIntegrationsCacheUnavailableException(
                        "The cache did not reconnect within the configured wait.", Volatile.Read(ref _lastReconnectError));
                }
            }

            return await connection.RequestAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _admission.Release();
        }
    }

    private static async Task<ElastiCacheIntegrationsConnector> ConnectInitiallyAsync(ElastiCacheIntegrationsClientOptions options,
        IamAuthTokenProvider auth, byte[] overrides, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.Reconnect.AttemptTimeoutMs);
        Exception? lastFailure = null;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    return await ConnectAsync(options, auth, overrides, deadline.Token).ConfigureAwait(false);
                }
                catch (ElastiCacheIntegrationsConnectionException error) when (attempt < options.Reconnect.ConnectAttempts)
                {
                    lastFailure = error;
                    await BackoffAsync(options.Reconnect, attempt, deadline.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ElastiCacheIntegrationsConnectionException(
                $"Opening the cache connection timed out after {options.Reconnect.AttemptTimeoutMs} ms.", lastFailure);
        }
    }

    private static async Task<ElastiCacheIntegrationsConnector> ConnectAsync(ElastiCacheIntegrationsClientOptions options,
        IamAuthTokenProvider auth, byte[] overrides, CancellationToken cancellationToken)
    {
        try
        {
            var connection = await ElastiCacheIntegrationsConnector.OpenAsync(options, auth, overrides, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return connection;
        }
        catch (ElastiCacheIntegrationsException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private async Task SuperviseAsync(ElastiCacheIntegrationsConnector connection, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await RunUntilClosedAsync(connection, stop).ConfigureAwait(false);
                await connection.DisposeAsync().ConfigureAwait(false);
                connection = await ReconnectForeverAsync(stop).ConfigureAwait(false);

                lock (_gate)
                {
                    if (!_disposed)
                    {
                        _connection = connection;
                        Volatile.Write(ref _lastReconnectError, null);
                        _available.TrySetResult(connection);
                        _available = NewAvailability();
                        continue;
                    }
                }

                await connection.DisposeAsync().ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private async Task<ElastiCacheIntegrationsConnector> ReconnectForeverAsync(CancellationToken stop)
    {
        for (var attempt = 1; ; attempt = Math.Min(attempt + 1, 32))
        {
            stop.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(_options.Reconnect.AttemptTimeoutMs);
            try
            {
                return await ConnectAsync(_options, _auth, _overrides, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                Volatile.Write(ref _lastReconnectError, new ElastiCacheIntegrationsConnectionException("The cache connection attempt timed out."));
            }
            catch (ElastiCacheIntegrationsException error) when (!stop.IsCancellationRequested)
            {
                Volatile.Write(ref _lastReconnectError, error);
            }

            await BackoffAsync(_options.Reconnect, attempt, stop).ConfigureAwait(false);
        }
    }

    private async Task RunUntilClosedAsync(ElastiCacheIntegrationsConnector connection, CancellationToken stop)
    {
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var confirmed = Stopwatch.GetTimestamp();
        var maxConfigAge = TimeSpan.FromSeconds(_options.CachePolicyTimeoutSeconds);
        var jitter = _options.Reconnect.Jitter;
        var config = Refresher.RunAsync(() => connection.Config!.RefreshInterval, RefreshConfigAsync, jitter, refresh.Token);
        var authInterval = TimeSpan.FromSeconds(_options.ReauthIntervalSeconds);
        var auth = Refresher.RunAsync(() => authInterval, connection.ReauthenticateAsync, jitter, refresh.Token,
            failures => ReconnectDelay(_options.Reconnect, failures));
        try
        {
            await connection.Closed.WaitAsync(stop).ConfigureAwait(false);
        }
        finally
        {
            refresh.Cancel();
            await Task.WhenAll(config, auth).ConfigureAwait(false);
        }

        async Task RefreshConfigAsync(CancellationToken cancellationToken)
        {
            try
            {
                await connection.RefreshConfigAsync(cancellationToken).ConfigureAwait(false);
                confirmed = Stopwatch.GetTimestamp();
            }
            catch (ElastiCacheIntegrationsException)
            {
                if (Stopwatch.GetElapsedTime(confirmed) >= maxConfigAge)
                {
                    connection.Dispose();
                }
            }
        }
    }

    private static Task BackoffAsync(ElastiCacheIntegrationsReconnectPolicy policy, int attempt, CancellationToken cancellationToken) =>
        Task.Delay(ReconnectDelay(policy, attempt), cancellationToken);

    private static TimeSpan ReconnectDelay(ElastiCacheIntegrationsReconnectPolicy policy, int attempt)
    {
        var delay = Math.Min((long)policy.BaseDelayMs << Math.Min(attempt - 1, 31), policy.MaxDelayMs);
        var jittered = delay * (1 - policy.Jitter * Random.Shared.NextDouble());
        return TimeSpan.FromMilliseconds(Math.Max(1, (int)jittered));
    }

    private static TaskCompletionSource<ElastiCacheIntegrationsConnector> NewAvailability() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Closes the cache connection immediately and signals background work to stop.</summary>
    public void Dispose() => _ = BeginClose();

    /// <summary>Closes the cache immediately and waits for background work to exit.</summary>
    public ValueTask DisposeAsync() => new(BeginClose());

    private Task BeginClose()
    {
        lock (_gate)
        {
            if (_closeTask is not null)
            {
                return _closeTask;
            }

            _disposed = true;
            _available.TrySetException(new ObjectDisposedException(nameof(ElastiCacheIntegrationsCache)));
            _ = _available.Task.Exception;
            var connection = _connection;
            _connection = null;
            connection?.Dispose();
            _stop.Cancel();
            return _closeTask = CloseAsync(connection);
        }
    }

    private async Task CloseAsync(ElastiCacheIntegrationsConnector? connection)
    {
        try
        {
            await _supervisor.ConfigureAwait(false);
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            _stop.Dispose();
            ElastiCacheIntegrationsClientOptions.DisposeAll(_options.CaCertificates);
        }
    }
}
