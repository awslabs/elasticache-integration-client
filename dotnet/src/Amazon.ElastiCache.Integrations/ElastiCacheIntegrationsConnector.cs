// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Buffers;
using System.Diagnostics;

namespace Amazon.ElastiCache.Integrations;

/// <summary>
/// One connection to the cache. Requests are pipelined: a lock covers registering the slot and
/// writing the command, so the FIFO order is the wire order, and one reader task resolves the
/// slots. Thread safe. A dead connection stays dead; reconnecting is the session's job.
/// </summary>
internal sealed class ElastiCacheIntegrationsConnector : IDisposable, IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly ReplyReader _reader;
    private readonly PendingRequests _pending;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ElastiCacheIntegrationsClientOptions _options;
    private readonly IamAuthTokenProvider _auth;
    private readonly Action<ResolvedConfig>? _validateConfig;
    private ResolvedConfig? _config;
    private Task _readLoop = Task.CompletedTask;
    private const string ClosedReason = "The connection was closed.";

    private long _closedAt;
    private string? _closeReason;

    private ElastiCacheIntegrationsConnector(Stream stream, ElastiCacheIntegrationsClientOptions options, IamAuthTokenProvider auth,
        Action<ResolvedConfig>? validateConfig)
    {
        _stream = stream;
        _auth = auth;
        _validateConfig = validateConfig;
        _options = options;
        _reader = new ReplyReader(stream, options.MaxResponseSize);
        // Config refresh and reauthentication each need a slot even when application admission is full.
        _pending = new PendingRequests((int)Math.Min(int.MaxValue, (long)options.MaxPending + 2));
    }

    public bool IsOpen => ClosedAt == 0;

    /// <summary>Monotonic timestamp when the connection was marked dead, or zero while open.</summary>
    internal long ClosedAt => Volatile.Read(ref _closedAt);

    /// <summary>Completes once the connection dies or is closed.</summary>
    public Task Closed => _closed.Task;

    /// <summary>Why the connection closed, for diagnostics. Null while open.</summary>
    internal string? CloseReason => Volatile.Read(ref _closeReason);

    internal CancellationToken ClosingToken => _shutdown.Token;

    /// <summary>The config from bring-up, or from the last refresh that changed it.</summary>
    public ResolvedConfig? Config => Volatile.Read(ref _config);

    private void Start() => _readLoop = ReadLoopAsync();

    /// <summary>
    /// One bring-up attempt: TCP, TLS, <c>HELLO 3 AUTH</c>, then
    /// <c>aws.config</c> with the overrides. The session retries failed attempts.
    /// </summary>
    /// <exception cref="ElastiCacheIntegrationsConfigurationException">The auth provider found the options invalid.</exception>
    /// <exception cref="ElastiCacheIntegrationsOverridesRejectedException">The cache rejected the overrides.</exception>
    /// <exception cref="ElastiCacheIntegrationsAuthException">The cache rejected the IAM credentials.</exception>
    /// <exception cref="ElastiCacheIntegrationsConnectionException">Any other bring-up failure.</exception>
    public static async Task<ElastiCacheIntegrationsConnector> OpenAsync(
        ElastiCacheIntegrationsClientOptions options,
        IamAuthTokenProvider auth,
        ReadOnlyMemory<byte> overridesJson,
        CancellationToken cancellationToken,
        Action<ResolvedConfig>? validateConfig = null)
    {
        var stream = await Transport.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
        var connection = new ElastiCacheIntegrationsConnector(stream, options, auth, validateConfig);
        connection.Start();
        try
        {
            await connection.HelloAsync(cancellationToken).ConfigureAwait(false);
            var frame = new ArrayBufferWriter<byte>();
            ElastiCacheIntegrationsProtocol.WriteConfig(frame, overridesJson);
            var reply = await connection.ExecuteAsync(ElastiCacheIntegrationsProtocol.ConfigCommand, frame.WrittenMemory, false, Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            try
            {
                connection.InstallConfig(ElastiCacheIntegrationsProtocol.ParseConfigReply(reply, noArgumentForm: false)!);
            }
            catch (ElastiCacheIntegrationsRejectedException e)
            {
                throw new ElastiCacheIntegrationsConnectionException($"aws.config rejected: {e.Code}", e);
            }

            if (!connection.IsOpen)
            {
                throw new ElastiCacheIntegrationsConnectionException("aws.config failed: the connection closed during bring-up.");
            }

            return connection;
        }
        catch (Exception e)
        {
            connection.Dispose();
            await connection._readLoop.ConfigureAwait(false);
            if (e is ElastiCacheIntegrationsConfigurationException or ElastiCacheIntegrationsOverridesRejectedException
                or ElastiCacheIntegrationsConnectionException or ElastiCacheIntegrationsAuthException
                or ElastiCacheIntegrationsConfigUnevaluableException
                || (e is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                throw;
            }

            throw new ElastiCacheIntegrationsConnectionException(e.Message, e);
        }
    }

    /// <summary><c>AUTH</c> with a fresh token from the auth provider.</summary>
    /// <exception cref="ElastiCacheIntegrationsConnectionException">The auth provider failed or took longer than <see cref="ElastiCacheIntegrationsClientOptions.CacheRequestTimeoutMs"/>. The connection stays open.</exception>
    /// <exception cref="ElastiCacheIntegrationsRejectedException">The cache rejected the token.</exception>
    /// <exception cref="ElastiCacheIntegrationsTimeoutException">No reply within <see cref="ElastiCacheIntegrationsClientOptions.CacheRequestTimeoutMs"/>.</exception>
    /// <exception cref="ElastiCacheIntegrationsConnectionLostException">The connection died.</exception>
    /// <exception cref="ElastiCacheIntegrationsProtocolException">A reply other than <c>+OK</c> or an error.</exception>
    public async Task ReauthenticateAsync(CancellationToken cancellationToken)
    {
        // Getting credentials has its own budget, as in the Java client: a slow credential provider
        // fails this attempt without dropping a healthy connection.
        (string UserId, string Token) auth;
        using (var credentialsDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            credentialsDeadline.CancelAfter(_options.CacheRequestTimeoutMs);
            try
            {
                auth = await _auth.GetAuthAsync(credentialsDeadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ElastiCacheIntegrationsConnectionException(
                    $"No IAM credentials within {_options.CacheRequestTimeoutMs}ms for reauthentication.");
            }
        }

        var frame = new ArrayBufferWriter<byte>();
        RespEncoder.WriteCommand(frame, "AUTH", auth.UserId, auth.Token);
        switch (await ExecuteAsync("AUTH", frame.WrittenMemory, false, _options.CacheRequestTimeoutMs, cancellationToken).ConfigureAwait(false))
        {
            case RespSimpleString { Value: "OK" }:
                return;
            case RespError:
                // AUTH errors can echo the submitted token.
                throw new ElastiCacheIntegrationsRejectedException(ServerErrors.AuthError, "AUTH rejected: the cache rejected IAM authentication.");
            default:
                var error = new ElastiCacheIntegrationsProtocolException("Malformed AUTH reply: expected +OK.");
                Kill(error.Message, error);
                throw error;
        }
    }

    /// <summary>Sends the no-argument <c>aws.config</c>. A null reply keeps the current config.</summary>
    /// <exception cref="ElastiCacheIntegrationsRejectedException">An error reply; the config is kept.</exception>
    /// <exception cref="ElastiCacheIntegrationsOverridesRejectedException">The cache rejected the overrides.</exception>
    /// <exception cref="ElastiCacheIntegrationsTimeoutException">No reply within <see cref="ElastiCacheIntegrationsClientOptions.CacheRequestTimeoutMs"/>.</exception>
    /// <exception cref="ElastiCacheIntegrationsConnectionLostException">The connection died.</exception>
    /// <exception cref="ElastiCacheIntegrationsProtocolException">A reply that is not a config.</exception>
    public async Task RefreshConfigAsync(CancellationToken cancellationToken)
    {
        var frame = new ArrayBufferWriter<byte>();
        ElastiCacheIntegrationsProtocol.WriteConfigRefresh(frame);
        var reply = await ExecuteAsync(ElastiCacheIntegrationsProtocol.ConfigCommand, frame.WrittenMemory, false, _options.CacheRequestTimeoutMs, cancellationToken)
            .ConfigureAwait(false);
        var config = ElastiCacheIntegrationsProtocol.ParseConfigReply(reply, noArgumentForm: true);
        if (config is not null)
        {
            InstallConfig(config);
        }
    }

    private void InstallConfig(ResolvedConfig config)
    {
        _validateConfig?.Invoke(config);
        Volatile.Write(ref _config, config);
    }

    private async Task HelloAsync(CancellationToken cancellationToken)
    {
        var auth = await _auth.GetAuthAsync(cancellationToken).ConfigureAwait(false);
        var frame = new ArrayBufferWriter<byte>();
        WriteHello(frame, auth.UserId, auth.Token);
        var reply = await ExecuteAsync("HELLO 3", frame.WrittenMemory, false, Timeout.Infinite, cancellationToken)
            .ConfigureAwait(false);
        if (reply is RespError error)
        {
            // A server can echo the token anywhere in its error reply. Include only a short error identifier.
            var code = error.Code.Length is > 0 and <= 64
                && error.Code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                ? error.Code
                : "ERR";
            var message = $"HELLO 3 rejected: {code}";
            if (code is "WRONGPASS" or "invalid-iam-credentials")
            {
                throw new ElastiCacheIntegrationsAuthException(message);
            }

            throw new ElastiCacheIntegrationsConnectionException(message);
        }

        if (reply is not RespMap map || !map.Entries.Any(entry => entry.Value is RespInteger { Value: 3 }
                && (entry.Key is RespSimpleString { Value: "proto" }
                    || entry.Key is RespBlobString blob && blob.Value.Span.SequenceEqual("proto"u8))))
        {
            throw new ElastiCacheIntegrationsProtocolException("Malformed HELLO 3 reply: expected a map reporting proto 3.");
        }
    }

    internal static void WriteHello(IBufferWriter<byte> frame, string userId, string token) =>
        RespEncoder.WriteCommand(frame, "HELLO", "3", "AUTH", userId, token);

    /// <summary>Sends <c>aws.request</c> and returns its final reply: served, or rejected by the cache.</summary>
    /// <exception cref="ElastiCacheIntegrationsRequestNotSentException">The request had insufficient capacity or reply time before sending.</exception>
    /// <exception cref="ElastiCacheIntegrationsTimeoutException">No reply within <see cref="ElastiCacheIntegrationsClientOptions.CacheRequestTimeoutMs"/>.</exception>
    /// <exception cref="ElastiCacheIntegrationsConnectionLostException">The connection died before the reply.</exception>
    /// <exception cref="ElastiCacheIntegrationsProtocolException">The reply has the wrong shape; the connection stays up.</exception>
    public async Task<ElastiCacheIntegrationsResponse> RequestAsync(RespEncoder.PreparedCommand request, CancellationToken cancellationToken, long? startedAt = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var frame = new ArrayBufferWriter<byte>();
        request.WriteTo(frame);
        var timeout = _options.CacheRequestTimeoutMs;
        if (startedAt is { } start)
        {
            var remaining = timeout - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (remaining <= timeout / 4.0)
            {
                throw new ElastiCacheIntegrationsRequestNotSentException($"request timed out waiting for connection capacity after {timeout}ms");
            }

            timeout = (int)Math.Ceiling(remaining);
        }

        var value = await ExecuteAsync(
            ElastiCacheIntegrationsProtocol.RequestCommand, frame.WrittenMemory, true, timeout, cancellationToken).ConfigureAwait(false);

        if (value is RespError { Code: ServerErrors.AuthError })
        {
            Kill("The cache requires a new connection.", null);
        }

        // A deferred request resolves with the push's inner reply, and +id is not valid there.
        return ElastiCacheIntegrationsProtocol.ParseRequestReply(value, inBand: false) switch
        {
            RequestReply.Served reply => reply.Response,
            RequestReply.Rejected reply => throw reply.Error,
            _ => throw new ElastiCacheIntegrationsProtocolException("Unexpected deferred response."),
        };
    }

    private async Task<RespValue> ExecuteAsync(
        string command, ReadOnlyMemory<byte> frame, bool deferrable, int timeoutMs, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(timeoutMs);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token, _shutdown.Token);
        PendingSlot? slot = null;
        var written = false;
        try
        {
            await _writeLock.WaitAsync(wait.Token).ConfigureAwait(false);
            try
            {
                if (!IsOpen)
                {
                    throw new ElastiCacheIntegrationsConnectionLostException($"{command} failed: the cache connection is closed.");
                }

                wait.Token.ThrowIfCancellationRequested();
                slot = _pending.TryAdd(deferrable) ?? throw new ElastiCacheIntegrationsRequestNotSentException(
                    $"too many in-flight requests (max {_options.MaxPending})");
                if (!slot.Reply.IsCompleted)
                {
                    await _stream.WriteAsync(frame, wait.Token).ConfigureAwait(false);
                    await _stream.FlushAsync(wait.Token).ConfigureAwait(false);
                    written = true;
                }
            }
            finally
            {
                _writeLock.Release();
            }

            return await slot.Reply.WaitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested)
        {
            if (slot is not null && !slot.Reply.IsCompleted)
            {
                if (!written)
                {
                    // A partial write leaves the stream unusable.
                    Kill("A command was interrupted while it was being written.", null);
                }
                else if (cancellationToken.IsCancellationRequested && !deadline.IsCancellationRequested)
                {
                    // The caller cancelled. The reply is still read in order and discarded, as in the
                    // other clients, so the other requests on this connection are unaffected.
                    _pending.Abandon(slot);
                }
                else if (!_pending.TryAbandonDeferred(slot) && !slot.Reply.IsCompleted)
                {
                    // A deferred request times out alone. A late in-band reply means the connection is stuck.
                    Kill("A command timed out waiting for its in-band reply.", null);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
            {
                throw new ElastiCacheIntegrationsTimeoutException($"request timed out after {timeoutMs}ms");
            }

            if (slot?.Reply.IsCompleted == true)
            {
                return await slot.Reply.ConfigureAwait(false);
            }

            throw new ElastiCacheIntegrationsConnectionLostException($"{command} failed: the cache connection is closed.");
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            Kill("Writing to the cache failed.", e);
            throw new ElastiCacheIntegrationsConnectionLostException($"{command} failed: the cache connection was lost.", e);
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                Dispatch(await _reader.ReadAsync(_shutdown.Token).ConfigureAwait(false));
            }
        }
        catch (Exception) when (!IsOpen)
        {
            // Closed on purpose; the cause is already recorded.
        }
        catch (ElastiCacheIntegrationsConnectionLostException e)
        {
            Kill(e.Message, e.InnerException);
        }
        catch (ElastiCacheIntegrationsProtocolException e)
        {
            Kill("The reply stream is corrupt.", e);
        }
        catch (Exception e)
        {
            Kill("Reading from the cache failed.", e);
        }
    }

    private void Dispatch(RespValue value)
    {
        switch (value)
        {
            case RespPush push:
                var (requestId, reply) = ElastiCacheIntegrationsProtocol.ParseResponsePush(push);
                _pending.TryResolveDeferred(requestId, reply);
                break;
            case RespSimpleString { Value: { Length: > 0 } id } when id != "OK" && _pending.TryDefer(id):
                break;
            default:
                _pending.ResolveHead(value);
                break;
        }
    }

    /// <summary>Marks the connection dead once: fails every pending request and closes the stream.</summary>
    private void Kill(string reason, Exception? cause)
    {
        if (Interlocked.CompareExchange(ref _closedAt, Stopwatch.GetTimestamp(), 0) != 0)
        {
            return;
        }

        Volatile.Write(ref _closeReason, cause is null || cause.Message == reason ? reason : $"{reason} ({cause.Message})");
        _pending.FailAll(reason, cause);
        try
        {
            _shutdown.Cancel();
            _stream.Dispose();
        }
        finally
        {
            _closed.TrySetResult();
        }
    }

    /// <summary>Closes at once: pending requests fail with <see cref="ElastiCacheIntegrationsConnectionLostException"/>.</summary>
    public void Dispose() => Kill(ClosedReason, null);

    /// <summary>Closes immediately and waits for the reader to exit.</summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _readLoop.ConfigureAwait(false);
    }
}
