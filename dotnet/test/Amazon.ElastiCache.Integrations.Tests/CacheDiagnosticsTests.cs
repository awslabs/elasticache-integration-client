// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Tracing;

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
        Assert.Equal("aws_elasticache_integration_client connection lost; reconnecting in the background, retry connection; " +
            "upon failure requests fall back to the origin service", CacheEventListener.Rendered(lost));

        await server.AcceptAsync();
        await CacheRuntimeTests.ReadHelloAsync(server);
        await server.SendAsync("-NOPE private server detail\r\n");
        var failed = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.ReconnectFailed), failed.EventName);
        Assert.Equal(EventLevel.Verbose, failed.Level);
        Assert.Equal(new object?[] { 1L, "HELLO 3 rejected: NOPE", 0.01 }, failed.Payload!.ToArray());
        Assert.Equal("aws_elasticache_integration_client reconnect attempt 1 failed (HELLO 3 rejected: NOPE); retrying in 0.01s",
            CacheEventListener.Rendered(failed));

        // Every failed attempt is written.
        await server.AcceptAsync();
        await CacheRuntimeTests.ReadHelloAsync(server);
        await server.SendAsync("-NOPE private server detail\r\n");
        failed = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(new object?[] { 2L, "HELLO 3 rejected: NOPE", 0.01 }, failed.Payload!.ToArray());

        await server.AcceptAsync();
        await CacheRuntimeTests.ReadHelloAsync(server);
        await CacheRuntimeTests.NegotiateAsync(server);
        await server.SendAsync("-CONFIG_INVALID private server detail\r\n");
        var rejected = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.ReconnectConfigRejected), rejected.EventName);
        Assert.Equal(EventLevel.Error, rejected.Level);
        Assert.Empty(rejected.Payload!);
        Assert.Equal("Configuring a connection failed: the cache rejected the overrides (CONFIG_INVALID). " +
            "The connection is closed and retried", CacheEventListener.Rendered(rejected));

        await CacheRuntimeTests.HandshakeAsync(server);
        var reconnected = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.Reconnected), reconnected.EventName);
        Assert.Equal(EventLevel.Informational, reconnected.Level);
        Assert.Equal(new object?[] { 4L }, reconnected.Payload!.ToArray());
        Assert.Equal("aws_elasticache_integration_client connection re-established after 4 attempt(s)", CacheEventListener.Rendered(reconnected));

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
        var credentials = new CacheRuntimeTests.RotatingCredentials { HoldLaterReads = true };
        var options = CacheRuntimeTests.Options(server, root, reauthSeconds: 1, requestTimeoutMs: 750);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, credentials, cancellationToken);
        await CacheRuntimeTests.HandshakeAsync(server);
        await using var cache = await startup;

        var failure = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.ReauthenticationFailed), failure.EventName);
        Assert.Equal(EventLevel.Warning, failure.Level);
        Assert.Equal(new object?[] { "No IAM credentials within 750ms for reauthentication.", 1L }, failure.Payload!.ToArray());
        Assert.Equal("ElastiCacheIntegrations background task aws-elasticache-integration-client-reauth failed (1 in a row); " +
            "retrying. The cache keeps serving meanwhile.", CacheEventListener.Rendered(failure));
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
        Assert.Equal(new object?[] { "The cache returned ERR." }, failed.Payload!.ToArray());
        Assert.Equal("Config refresh failed; keeping the current config: The cache returned ERR.", CacheEventListener.Rendered(failed));

        // Every failure is written, and RefreshConfigAsync keeps the loop alive after any exception.
        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        await server.SendAsync(MockCache.Bulk("""{"version":"unexpected","refresh_interval":1}"""));
        failed = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(new object?[] { "A failure from outside the library." }, failed.Payload!.ToArray());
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

    [Theory]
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
    }

    [Fact]
    public void ReportsTheFirstAndThenEveryHundredthRepeatedFailure()
    {
        var reported = Enumerable.Range(1, 250).Where(failures => CacheEventSource.ShouldReport(failures));
        Assert.Equal([1, 100, 200], reported);
    }
}
