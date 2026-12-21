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
    private readonly Action<ResolvedConfig>? _validateConfig;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _admission;
    private readonly Task _reconnectLoop;
    private readonly Task _configRefresher;
    private readonly Task _reauthRefresher;
    private ElastiCacheIntegrationsConnector? _connection;
    private TimeSpan _configRefreshInterval;
    private long _configConfirmedAt;
    private TaskCompletionSource<ElastiCacheIntegrationsConnector> _available = NewAvailability();
    private Exception? _lastReconnectError;
    private Task? _closeTask;
    private bool _disposed;

    // Only the config refresher reads and writes this.
    private long _configRefreshFailures;

    private ElastiCacheIntegrationsCache(ElastiCacheIntegrationsClientOptions options, IamAuthTokenProvider auth,
        byte[] overrides, ElastiCacheIntegrationsConnector connection, Action<ResolvedConfig>? validateConfig)
    {
        _options = options;
        _auth = auth;
        _overrides = overrides;
        _validateConfig = validateConfig;
        _connection = connection;
        ConfirmConfig(connection);
        _admission = new SemaphoreSlim(options.MaxPending, options.MaxPending);
        var jitter = options.Reconnect.Jitter;
        _configRefresher = Refresher.RunAsync(ConfigRefreshInterval, RefreshConfigAsync, jitter, _stop.Token);
        var authInterval = TimeSpan.FromSeconds(options.ReauthIntervalSeconds);
        _reauthRefresher = Refresher.RunAsync(() => authInterval, ReauthenticateAsync, jitter, _stop.Token,
            failures => ReconnectDelay(options.Reconnect, (int)Math.Min(failures, MaxBackoffAttempt), Random.Shared.NextDouble()),
            ReportReauthenticationFailure);
        _reconnectLoop = ReconnectLoopAsync(connection, _stop.Token);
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
    public static Task<ElastiCacheIntegrationsCache> OpenAsync(
        ElastiCacheIntegrationsClientOptions options, AWSCredentials credentials, CancellationToken cancellationToken = default) =>
        OpenAsync(options, credentials, cancellationToken, validateConfig: null);

    internal static async Task<ElastiCacheIntegrationsCache> OpenAsync(
        ElastiCacheIntegrationsClientOptions options, AWSCredentials credentials, CancellationToken cancellationToken,
        Action<ResolvedConfig>? validateConfig)
    {
        OptionsValidator.Validate(options);
        OptionsValidator.ValidateRuntime(options);
        ArgumentNullException.ThrowIfNull(credentials);
        cancellationToken.ThrowIfCancellationRequested();

        var auth = new IamAuthTokenProvider(options.CacheName, options.UserId, options.Region, credentials);
        var (snapshot, overrides) = options.Snapshot();
        try
        {
            var connection = await ConnectInitiallyAsync(snapshot, auth, overrides, cancellationToken, validateConfig).ConfigureAwait(false);
            return new ElastiCacheIntegrationsCache(snapshot, auth, overrides, connection, validateConfig);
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
        var (connection, reconnect, _) = ConnectionSnapshot();
        if (!_admission.Wait(0))
        {
            throw new ElastiCacheIntegrationsRequestNotSentException($"too many in-flight requests (max {_options.MaxPending})");
        }

        try
        {
            var prepared = ElastiCacheIntegrationsProtocol.PrepareRequest(request);
            if (reconnect is not null)
            {
                connection = await WaitForReconnectAsync(connection, reconnect, cancellationToken).ConfigureAwait(false);
            }

            return await connection.RequestAsync(prepared, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _admission.Release();
        }
    }

    internal async Task<ElastiCacheIntegrationsResponse?> TrySendAsync(
        ElastiCacheIntegrationsRequest request, Func<ResolvedConfig, bool> shouldSend, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (connection, reconnect, stop) = ConnectionSnapshot();
        // The disconnected connector retains the last confirmed policy until replaced.
        var config = connection.Config!;
        if (!shouldSend(config))
        {
            return null;
        }

        var prepared = ElastiCacheIntegrationsProtocol.PrepareRequest(request);
        if (reconnect is not null)
        {
            try
            {
                connection = await WaitForReconnectAsync(connection, reconnect, cancellationToken).ConfigureAwait(false);
            }
            catch (ElastiCacheIntegrationsCacheUnavailableException) when (IsOriginFallbackAllowed(connection.ClosedAt))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }
        }

        var startedAt = Stopwatch.GetTimestamp();
        var admitted = await WaitForAdmissionAsync(connection, cancellationToken, stop).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            stop.ThrowIfCancellationRequested();
            if (!connection.IsOpen)
            {
                throw new ElastiCacheIntegrationsConnectionLostException("The cache connection closed while waiting for capacity.");
            }

            var selectedConfig = connection.Config!;
            if (selectedConfig != config && !shouldSend(selectedConfig))
            {
                return null;
            }

            if (!admitted)
            {
                if (_options.Reconnect.FallbackDurationSeconds == 0)
                {
                    throw new ElastiCacheIntegrationsCacheUnavailableException("The cache connection had no free capacity in time.");
                }

                return null;
            }

            return await connection.RequestAsync(prepared, cancellationToken, startedAt).ConfigureAwait(false);
        }
        catch (ElastiCacheIntegrationsRejectedException error) when (error.Code == ServerErrors.AuthError)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsOriginFallbackAllowed(connection.ClosedAt))
            {
                return null;
            }

            throw new ElastiCacheIntegrationsCacheUnavailableException("The cache rejected the request's authentication.", error);
        }
        catch (ElastiCacheIntegrationsRequestNotSentException error) when (_options.Reconnect.FallbackDurationSeconds == 0)
        {
            throw new ElastiCacheIntegrationsCacheUnavailableException("The cache connection had no free capacity in time.", error);
        }
        catch (ElastiCacheIntegrationsException error) when (!stop.IsCancellationRequested &&
            IsRetryableRequestFailure(error, connection.IsOpen))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The SDK owns retries after a transport failure.
            throw new HttpRequestException(error.Message, error);
        }
        finally
        {
            if (admitted)
            {
                _admission.Release();
            }
        }
    }

    private async Task<bool> WaitForAdmissionAsync(
        ElastiCacheIntegrationsConnector connection, CancellationToken cancellationToken, CancellationToken stop)
    {
        if (_admission.Wait(0))
        {
            return true;
        }

        // Reserve a quarter of the request timeout for the reply, as in the other clients.
        var timeout = _options.CacheRequestTimeoutMs;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop, connection.ClosingToken);
        try
        {
            return await _admission.WaitAsync(timeout - (int)Math.Ceiling(timeout / 4.0), wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!connection.IsOpen && !cancellationToken.IsCancellationRequested && !stop.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static bool IsRetryableRequestFailure(ElastiCacheIntegrationsException error, bool connectionOpen) => error switch
    {
        ElastiCacheIntegrationsTimeoutException => true,
        ElastiCacheIntegrationsConnectionLostException => !connectionOpen,
        ElastiCacheIntegrationsRejectedException { Code: "ORIGIN_ERROR" or "INTERNAL_ERROR" } => connectionOpen,
        _ => false,
    };

    private (ElastiCacheIntegrationsConnector Connection, Task<ElastiCacheIntegrationsConnector>? Reconnect, CancellationToken Stop)
        ConnectionSnapshot()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var connection = _connection!;
            return (connection, connection.IsOpen ? null : _available.Task, _stop.Token);
        }
    }

    private async Task<ElastiCacheIntegrationsConnector> WaitForReconnectAsync(
        ElastiCacheIntegrationsConnector connection, Task<ElastiCacheIntegrationsConnector> reconnect, CancellationToken cancellationToken)
    {
        var closedAt = connection.ClosedAt;
        var timeoutMs = _options.Reconnect.AttemptTimeoutMs;
        while (true)
        {
            var remaining = timeoutMs - Stopwatch.GetElapsedTime(closedAt).TotalMilliseconds;
            try
            {
                return await reconnect.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(0, Math.Ceiling(remaining))), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Timer resolution can report a timeout before the monotonic deadline.
                if (Stopwatch.GetElapsedTime(closedAt).TotalMilliseconds >= timeoutMs)
                {
                    throw new ElastiCacheIntegrationsCacheUnavailableException(
                        "The cache did not reconnect within the configured wait.", Volatile.Read(ref _lastReconnectError));
                }
            }
        }
    }

    private bool IsOriginFallbackAllowed(long closedAt) =>
        _options.Reconnect.FallbackDurationSeconds switch
        {
            null or < 0 => true,
            0 => false,
            var seconds => Stopwatch.GetElapsedTime(closedAt).TotalMilliseconds <
                _options.Reconnect.AttemptTimeoutMs + (seconds.Value * 1000L),
        };

    private static async Task<ElastiCacheIntegrationsConnector> ConnectInitiallyAsync(ElastiCacheIntegrationsClientOptions options,
        IamAuthTokenProvider auth, byte[] overrides, CancellationToken cancellationToken, Action<ResolvedConfig>? validateConfig)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.Reconnect.AttemptTimeoutMs);
        Exception? lastFailure = null;
        try
        {
            for (var attempt = 1; ; attempt = Math.Min(attempt + 1, MaxBackoffAttempt))
            {
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    return await ConnectAsync(options, auth, overrides, deadline.Token, validateConfig).ConfigureAwait(false);
                }
                catch (ElastiCacheIntegrationsConnectionException error)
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
                $"opening a connection timed out after {options.Reconnect.AttemptTimeoutMs}ms", lastFailure);
        }
    }

    private static async Task<ElastiCacheIntegrationsConnector> ConnectAsync(ElastiCacheIntegrationsClientOptions options,
        IamAuthTokenProvider auth, byte[] overrides, CancellationToken cancellationToken, Action<ResolvedConfig>? validateConfig)
    {
        try
        {
            var connection = await ElastiCacheIntegrationsConnector.OpenAsync(options, auth, overrides, cancellationToken, validateConfig).ConfigureAwait(false);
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

    private async Task ReconnectLoopAsync(ElastiCacheIntegrationsConnector connection, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await connection.Closed.WaitAsync(stop).ConfigureAwait(false);
                if (!IsDisposed())
                {
                    CacheEventSource.Log.ConnectionLost(CacheEventSource.Bounded(connection.CloseReason ?? "The connection closed."));
                }

                await connection.DisposeAsync().ConfigureAwait(false);
                connection = await ReconnectForeverAsync(stop).ConfigureAwait(false);

                var published = false;
                lock (_gate)
                {
                    if (!_disposed)
                    {
                        _connection = connection;
                        ConfirmConfig(connection);
                        Volatile.Write(ref _lastReconnectError, null);
                        _available.TrySetResult(connection);
                        _available = NewAvailability();
                        published = true;
                    }
                }

                if (published)
                {
                    CacheEventSource.Log.Reconnected();
                    continue;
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
        for (long failures = 1; ; failures++)
        {
            stop.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(_options.Reconnect.AttemptTimeoutMs);
            Exception error;
            try
            {
                return await ConnectAsync(_options, _auth, _overrides, deadline.Token, _validateConfig).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                error = new ElastiCacheIntegrationsConnectionException("The cache connection attempt timed out.");
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                // Any failure is retried: this loop is the only way back to the cache.
                error = e;
            }

            switch (error)
            {
                case ElastiCacheIntegrationsConfigUnevaluableException:
                    CacheEventSource.Log.ReconnectConfigUnevaluable();
                    break;
                case ElastiCacheIntegrationsOverridesRejectedException:
                    CacheEventSource.Log.ReconnectConfigRejected();
                    break;
                default:
                    if (CacheEventSource.ShouldReport(failures))
                    {
                        CacheEventSource.Log.ReconnectFailed(CacheEventSource.Describe(error), failures);
                    }

                    break;
            }

            Volatile.Write(ref _lastReconnectError, error);
            await BackoffAsync(_options.Reconnect, (int)Math.Min(failures, MaxBackoffAttempt), stop).ConfigureAwait(false);
        }
    }

    private TimeSpan ConfigRefreshInterval()
    {
        lock (_gate)
        {
            return _configRefreshInterval;
        }
    }

    private ElastiCacheIntegrationsConnector? GetOpenConnection()
    {
        lock (_gate)
        {
            return _connection is { IsOpen: true } connection ? connection : null;
        }
    }

    private Task ReauthenticateAsync(CancellationToken cancellationToken) =>
        GetOpenConnection()?.ReauthenticateAsync(cancellationToken) ?? Task.CompletedTask;

    private async Task RefreshConfigAsync(CancellationToken cancellationToken)
    {
        var connection = GetOpenConnection();
        if (connection is null)
        {
            return;
        }

        try
        {
            await connection.RefreshConfigAsync(cancellationToken).ConfigureAwait(false);
            _configRefreshFailures = 0;
            lock (_gate)
            {
                if (_connection == connection && connection.IsOpen)
                {
                    ConfirmConfig(connection);
                }
            }
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            bool disposed;
            bool stale;
            lock (_gate)
            {
                disposed = _disposed;
                stale = _connection == connection &&
                    Stopwatch.GetElapsedTime(_configConfirmedAt).TotalSeconds >= _options.CachePolicyTimeoutSeconds;
            }

            if (disposed)
            {
                // Disposal closes the connection before it signals stop, which can fail this refresh.
                return;
            }

            switch (error)
            {
                case ElastiCacheIntegrationsOverridesRejectedException:
                    CacheEventSource.Log.ConfigRefreshRejected();
                    break;
                case ElastiCacheIntegrationsConfigUnevaluableException:
                    CacheEventSource.Log.RefreshConfigUnevaluable();
                    break;
                default:
                    if (CacheEventSource.ShouldReport(++_configRefreshFailures))
                    {
                        CacheEventSource.Log.ConfigRefreshFailed(CacheEventSource.Describe(error), _configRefreshFailures);
                    }

                    break;
            }

            if (stale)
            {
                CacheEventSource.Log.StaleConfigDropped(_options.CachePolicyTimeoutSeconds);
                connection.Dispose();
            }
        }
    }

    /// <summary>Writes a reauthentication failure unless the cache is disposed.</summary>
    internal void ReportReauthenticationFailure(Exception error, long failures)
    {
        // Disposal closes the connection before it signals stop, which can fail a reauthentication.
        if (CacheEventSource.ShouldReport(failures) && !IsDisposed())
        {
            CacheEventSource.Log.ReauthenticationFailed(CacheEventSource.Describe(error), failures);
        }
    }

    private bool IsDisposed()
    {
        lock (_gate)
        {
            return _disposed;
        }
    }

    // Called during construction or under _gate.
    private void ConfirmConfig(ElastiCacheIntegrationsConnector connection)
    {
        _configRefreshInterval = connection.Config!.RefreshInterval;
        _configConfirmedAt = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// The highest attempt number that backoff uses. <see cref="ReconnectDelay"/> stops growing before
    /// it, and failure counts are capped at it so they fit an <see cref="int"/>.
    /// </summary>
    internal const int MaxBackoffAttempt = 32;

    private static Task BackoffAsync(ElastiCacheIntegrationsReconnectPolicy policy, int attempt, CancellationToken cancellationToken) =>
        Task.Delay(ReconnectDelay(policy, attempt, Random.Shared.NextDouble()), cancellationToken);

    internal static TimeSpan ReconnectDelay(ElastiCacheIntegrationsReconnectPolicy policy, int attempt, double sample)
    {
        var delay = Math.Min((long)policy.BaseDelayMs << Math.Min(attempt - 1, 31), policy.MaxDelayMs);
        var jittered = delay * (1 + policy.Jitter * (2 * sample - 1));
        return TimeSpan.FromMilliseconds((int)Math.Clamp(jittered, 1, int.MaxValue));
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
            await Task.WhenAll(_reconnectLoop, _configRefresher, _reauthRefresher).ConfigureAwait(false);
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
