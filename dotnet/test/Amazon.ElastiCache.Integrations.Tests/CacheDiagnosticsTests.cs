// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using Amazon.Runtime;

namespace Amazon.ElastiCache.Integrations.Tests;

// Connection events carry no session identity, so these tests run alone.
[CollectionDefinition(nameof(CacheDiagnosticsTests), DisableParallelization = true)]
public sealed class CacheDiagnosticsCollection;

[Collection(nameof(CacheDiagnosticsTests))]
public sealed class CacheDiagnosticsTests
{
    [Fact(Timeout = 15000)]
    public async Task ReportsConnectionLossReconnectFailuresAndRecovery()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new CacheEventListener(6, 7, 8, 9);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = CacheRuntimeTests.Options(server, root,
            reconnect: new() { BaseDelayMs = 10, MaxDelayMs = 10, Jitter = 0 });
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new CacheRuntimeTests.RotatingCredentials(), cancellationToken);
        await CacheRuntimeTests.HandshakeAsync(server);
        var cache = await startup;

        server.Drop();
        var lost = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.ConnectionLost), lost.EventName);
        Assert.Equal(EventLevel.Warning, lost.Level);
        Assert.Equal(new object?[] { "The cache closed the connection." }, lost.Payload!.ToArray());

        await server.AcceptAsync();
        await CacheRuntimeTests.ReadHelloAsync(server);
        await server.SendAsync("-NOPE private server detail\r\n");
        var failed = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.ReconnectFailed), failed.EventName);
        Assert.Equal(EventLevel.Warning, failed.Level);
        Assert.Equal(new object?[] { "HELLO 3 rejected: NOPE", 1L }, failed.Payload!.ToArray());

        await server.AcceptAsync();
        await CacheRuntimeTests.ReadHelloAsync(server);
        await CacheRuntimeTests.NegotiateAsync(server);
        await server.SendAsync("-CONFIG_INVALID private server detail\r\n");
        var rejected = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.ReconnectConfigRejected), rejected.EventName);
        Assert.Equal(EventLevel.Error, rejected.Level);
        Assert.Empty(rejected.Payload!);

        await CacheRuntimeTests.HandshakeAsync(server);
        var reconnected = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.Reconnected), reconnected.EventName);
        Assert.Equal(EventLevel.Informational, reconnected.Level);

        // Disposal is not a lost connection.
        await cache.DisposeAsync();
        Assert.False(listener.Events.Reader.TryRead(out _));
    }

    [Fact(Timeout = 15000)]
    public async Task SlowCredentialsFailReauthenticationWithoutDroppingTheConnection()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new CacheEventListener(6, 10);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var credentials = new GatedCredentials();
        var options = CacheRuntimeTests.Options(server, root, reauthSeconds: 1, requestTimeoutMs: 750);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, credentials, cancellationToken);
        await CacheRuntimeTests.HandshakeAsync(server);
        await using var cache = await startup;

        var failure = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.ReauthenticationFailed), failure.EventName);
        Assert.Equal(new object?[] { "No IAM credentials within 750ms for reauthentication.", 1L }, failure.Payload!.ToArray());
        credentials.Release();

        Assert.Equal("AUTH", (await server.ReadCommandAsync())[0]);
        await server.SendAsync("+OK\r\n");
        var request = cache.SendAsync(CacheRuntimeTests.Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Served("same connection"));
        Assert.Equal(200, (await request).StatusCode);
        Assert.False(server.HasPendingConnection);
        Assert.False(listener.Events.Reader.TryRead(out _));
    }

    [Fact(Timeout = 15000)]
    public async Task ConfigRefreshFailuresAreReportedWithoutServerTextAndDoNotStopRefresh()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new CacheEventListener(11);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(
            CacheRuntimeTests.Options(server, root), new CacheRuntimeTests.RotatingCredentials(), cancellationToken,
            config =>
            {
                if (config.Raw.GetProperty("version").GetString() == "unexpected")
                {
                    throw new InvalidOperationException("A failure from outside the library.");
                }
            });
        await CacheRuntimeTests.HandshakeAsync(server, config: """{"version":"1.0","refresh_interval":1}""");
        var cache = await startup;

        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        await server.SendAsync("-ERR private server detail\r\n");
        var failed = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.ConfigRefreshFailed), failed.EventName);
        Assert.Equal(EventLevel.Warning, failed.Level);
        Assert.Equal(new object?[] { "The cache returned ERR.", 1L }, failed.Payload!.ToArray());
        Assert.Equal("Config refresh failed; keeping the current config: The cache returned ERR.", Rendered(failed));

        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        await server.SendAsync(MockCache.Bulk("""{"version":"unexpected","refresh_interval":1}"""));
        // The refresher keeps running after an exception of any type.
        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        await server.SendAsync("_\r\n");
        Assert.Equal("1.0", cache.CurrentConfig!.Value.GetProperty("version").GetString());

        // A faulted background loop would make disposal throw.
        await cache.DisposeAsync();
        Assert.False(listener.Events.Reader.TryRead(out _));
    }

    [Fact(Timeout = 15000)]
    public async Task DisposingDuringAConfigRefreshWritesNoFailure()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new CacheEventListener(1, 2, 11, 12);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var validating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var startup = ElastiCacheIntegrationsCache.OpenAsync(
            CacheRuntimeTests.Options(server, root), new CacheRuntimeTests.RotatingCredentials(), cancellationToken,
            config =>
            {
                if (config.Raw.GetProperty("version").GetString() == "2.0")
                {
                    validating.SetResult();
                    resume.Wait(cancellationToken);
                    throw new InvalidOperationException("A refresh that fails after disposal.");
                }
            });
        await CacheRuntimeTests.HandshakeAsync(server, config: """{"version":"1.0","refresh_interval":1}""");
        await using var cache = await startup;

        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        await server.SendAsync(MockCache.Bulk("""{"version":"2.0","refresh_interval":1}"""));
        await validating.Task.WaitAsync(cancellationToken);
        var disposal = cache.DisposeAsync();
        resume.Set();
        await disposal;
        Assert.False(listener.Events.Reader.TryRead(out _));
    }

    [Fact(Timeout = 15000)]
    public async Task WritesNoReauthenticationFailureOnceDisposed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new CacheEventListener(10);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(
            CacheRuntimeTests.Options(server, root), new CacheRuntimeTests.RotatingCredentials(), cancellationToken);
        await CacheRuntimeTests.HandshakeAsync(server);
        await using var cache = await startup;
        var error = new ElastiCacheIntegrationsConnectionLostException("AUTH failed: the cache connection is closed.");
        cache.ReportReauthenticationFailure(error, 1);
        Assert.Equal(nameof(CacheEventSource.ReauthenticationFailed), (await listener.Events.Reader.ReadAsync(cancellationToken)).EventName);

        // Disposal closes the connection before it signals stop, so the refresher can still report.
        await cache.DisposeAsync();
        cache.ReportReauthenticationFailure(error, 1);
        Assert.False(listener.Events.Reader.TryRead(out _));
    }

    [Fact(Timeout = 15000)]
    public async Task ReportsDroppingAStaleConfig()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new CacheEventListener(6, 12);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = CacheRuntimeTests.Options(server, root, cachePolicyTimeoutSeconds: 1);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new CacheRuntimeTests.RotatingCredentials(), cancellationToken);
        await CacheRuntimeTests.HandshakeAsync(server, config: """{"version":"1.0","refresh_interval":1}""");
        await using var cache = await startup;
        var configReadyAt = Stopwatch.GetTimestamp();

        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        await CacheRuntimeTests.WaitUntilElapsedAsync(configReadyAt, TimeSpan.FromSeconds(1), cancellationToken);
        await server.SendAsync("-ERR refresh unavailable\r\n");

        var stale = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.StaleConfigDropped), stale.EventName);
        Assert.Equal(EventLevel.Warning, stale.Level);
        Assert.Equal(new object?[] { 1 }, stale.Payload!.ToArray());
        Assert.Equal("No config confirmed for 1s; dropping the connection so a new one resolves it", Rendered(stale));
        var lost = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.ConnectionLost), lost.EventName);
        await server.WaitForCloseAsync();
    }

    [Theory]
    [InlineData("NOPE", "The cache returned NOPE.")]
    [InlineData("AUTH_ERROR", "The cache returned AUTH_ERROR.")]
    [InlineData("tok/en=secret", "The cache returned ERR.")]
    public void DescribesServerErrorsByCodeOnly(string code, string expected)
    {
        var error = ServerErrors.ToException(new RespError(code, "the server's own words"));
        Assert.Equal(expected, CacheEventSource.Describe(error));
    }

    [Fact]
    public void BoundsEventDetail()
    {
        var detail = CacheEventSource.Describe(new InvalidOperationException(new string('x', 1000)));
        Assert.Equal(new string('x', 256) + "...", detail);
        Assert.Equal("The cache rejected the config overrides (CONFIG_INVALID).", CacheEventSource.Describe(
            new ElastiCacheIntegrationsOverridesRejectedException("The cache rejected the config overrides: secret detail",
                ServerErrors.ToException(new RespError("CONFIG_INVALID", "secret detail")))));
    }

    [Fact]
    public void ReportsTheFirstAndThenEveryHundredthRepeatedFailure()
    {
        var reported = Enumerable.Range(1, 250).Where(failures => CacheEventSource.ShouldReport(failures));
        Assert.Equal([1, 100, 200], reported);
    }

    /// <summary>The event's message as a log sink shows it, with its payload filled in.</summary>
    private static string Rendered(EventWrittenEventArgs written) =>
        string.Format(CultureInfo.InvariantCulture, written.Message!, [.. written.Payload!]);

    private sealed class GatedCredentials : AWSCredentials
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public void Release() => _released.TrySetResult();

        public override ImmutableCredentials GetCredentials() =>
            new($"TEST{Interlocked.Increment(ref _reads)}", "test-signing-key", "session");

        public override async Task<ImmutableCredentials> GetCredentialsAsync()
        {
            var credentials = GetCredentials();
            if (credentials.AccessKey != "TEST1")
            {
                // Only the startup read is immediate.
                await _released.Task.ConfigureAwait(false);
            }

            return credentials;
        }
    }
}
