// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Amazon.Runtime;

namespace Amazon.ElastiCache.Integrations.Tests;

public class CacheRuntimeTests
{
    private const string Config = """{"version":"1.0","refresh_interval":60}""";
    private static readonly ElastiCacheIntegrationsRequest Request = new(
        "POST", "https://dynamodb.us-east-1.amazonaws.com/", new Dictionary<string, string>
        {
            ["X-Amz-Target"] = "DynamoDB_20120810.GetItem",
            ["Authorization"] = "origin-only",
            ["X-Amz-Security-Token"] = "origin-only",
        }, "{}"u8.ToArray(), "DynamoDB", "GetItem");

    [Fact(Timeout = 15000)]
    public async Task SendsRequestsAndHandlesInBandAndDeferredReplies()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = OpenAsync(server, root, cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;
        Assert.Equal("1.0", cache.CurrentConfig!.Value.GetProperty("version").GetString());

        var first = cache.SendAsync(Request, cancellationToken);
        var request = await server.ReadCommandAsync();
        Assert.Equal(["aws.request", "POST", Request.Url, "x-amz-target:DynamoDB_20120810.GetItem", "{}", "service=dynamodb&op=GetItem"], request);
        await server.SendAsync("+first\r\n");

        var second = cache.SendAsync(Request, cancellationToken);
        Assert.Equal(request, await server.ReadCommandAsync());
        await server.SendAsync(MockCache.Served("second"));
        Assert.Equal("second", Encoding.UTF8.GetString((await second).Body.Span));
        Assert.False(first.IsCompleted);
        await server.SendAsync(MockCache.Push("first", MockCache.Served("first")));
        Assert.Equal("first", Encoding.UTF8.GetString((await first).Body.Span));
    }

    [Theory(Timeout = 15000)]
    [InlineData("-ERR unsupported\r\n", "HELLO 3 rejected: ERR")]
    [InlineData("-NOPROTO RESP2 only\r\n", "HELLO 3 rejected: NOPROTO")]
    [InlineData("%1\r\n+proto\r\n:2\r\n", "Malformed HELLO 3 reply: expected a map reporting proto 3.")]
    public async Task RefusesFailedResp3Negotiation(string reply, string message)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = OpenAsync(server, root, cancellationToken);
        await server.AcceptAsync();
        Assert.Equal("AUTH", (await server.ReadCommandAsync())[0]);
        await server.SendAsync("+OK\r\n");
        Assert.Equal(["HELLO", "3"], await server.ReadCommandAsync());
        await server.SendAsync(reply);
        Assert.Equal(message, (await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionException>(() => startup)).Message);
        await server.WaitForCloseAsync();
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsCertificateBeforeReadingCredentials(bool wrongName)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var credentials = new RotatingCredentials();
        var options = Options(server, wrongName ? root : null, tlsName: wrongName ? "wrong.example" : null);
        var accept = server.AcceptAsync();
        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionException>(
            () => ElastiCacheIntegrationsCache.OpenAsync(options, credentials, cancellationToken));
        Assert.IsType<AuthenticationException>(error.InnerException);
        await Record.ExceptionAsync(() => accept);
        Assert.Equal(0, credentials.Reads);
    }

    [Fact(Timeout = 15000)]
    public async Task AuthRejectionRedactsEchoedTokenAndSkipsConfig()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = OpenAsync(server, root, cancellationToken);
        await server.AcceptAsync();
        var auth = await server.ReadCommandAsync();
        await server.SendAsync($"-ERR {auth[2]}\r\n");
        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionException>(() => startup);
        Assert.Equal("AUTH_ERROR", Assert.IsType<ElastiCacheIntegrationsRejectedException>(error.InnerException).Code);
        Assert.DoesNotContain("X-Amz-", error.ToString());
        await server.WaitForCloseAsync();
    }

    [Fact(Timeout = 15000)]
    public async Task RejectedOverridesFailStartupWithoutRetrying()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, reconnect: new() { ConnectAttempts = 2, BaseDelayMs = 1, MaxDelayMs = 1 });
        var credentials = new RotatingCredentials();
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, credentials, cancellationToken);
        await server.AcceptAsync();
        Assert.Equal("AUTH", (await server.ReadCommandAsync())[0]);
        await NegotiateAsync(server);
        await server.SendAsync("-CONFIG_INVALID overrides rejected\r\n");

        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsOverridesRejectedException>(() => startup);
        Assert.Equal("CONFIG_INVALID", Assert.IsType<ElastiCacheIntegrationsRejectedException>(error.InnerException).Code);
        await server.WaitForCloseAsync();
        Assert.False(server.HasPendingConnection);
        Assert.Equal(1, credentials.Reads);
    }

    [Fact(Timeout = 15000)]
    public async Task RefreshesCredentialsAndConfigAndRetainsConfigOnNull()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var credentials = new RotatingCredentials();
        var startup = ElastiCacheIntegrationsCache.OpenAsync(Options(server, root, reauthSeconds: 1), credentials, cancellationToken);
        var initial = await HandshakeAsync(server, config: """{"version":"1.0","refresh_interval":1}""");
        Assert.Contains("X-Amz-Credential=TEST1%2F", initial);
        await using var cache = await startup;

        var rotated = false;
        var refreshed = 0;
        while (!rotated || refreshed < 2)
        {
            var command = await server.ReadCommandAsync();
            if (command[0] == "AUTH")
            {
                Assert.DoesNotContain("X-Amz-Credential=TEST1%2F", command[2]);
                Assert.Contains("X-Amz-Security-Token=session", command[2]);
                rotated = true;
                await server.SendAsync("+OK\r\n");
            }
            else
            {
                Assert.Equal(["aws.config"], command);
                await server.SendAsync(refreshed++ == 0 ? MockCache.Bulk("""
                    {"version":"1.1","refresh_interval":1,"marker":true}
                    """) : "_\r\n");
            }
        }

        Assert.True(cache.CurrentConfig!.Value.GetProperty("marker").GetBoolean());
    }

    [Fact(Timeout = 15000)]
    public async Task MaintenanceCommandsCanBothRunWhileAnApplicationRequestIsPending()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, maxPending: 1, requestTimeoutMs: 5000, reauthSeconds: 1);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new RotatingCredentials(), cancellationToken);
        await HandshakeAsync(server, config: """{"version":"1.0","refresh_interval":1}""");
        await using var cache = await startup;

        var request = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        var first = (await server.ReadCommandAsync())[0];
        var second = (await server.ReadCommandAsync())[0];
        Assert.Equal(["AUTH", "aws.config"], new[] { first, second }.Order(StringComparer.Ordinal));
        await server.SendAsync(MockCache.Served("application response"));
        await server.SendAsync(first == "AUTH" ? "+OK\r\n_\r\n" : "_\r\n+OK\r\n");
        Assert.Equal(200, (await request).StatusCode);
    }

    [Fact(Timeout = 15000)]
    public async Task ConnectionLossFailsSentRequestAndReconnectsForTheNextRequest()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = OpenAsync(server, root, cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;

        var first = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        server.Drop();
        await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionLostException>(() => first);
        await HandshakeAsync(server);

        var next = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Served("fresh", 202));
        Assert.Equal(202, (await next).StatusCode);
        await cache.DisposeAsync();
        await server.WaitForCloseAsync();
    }

    [Fact(Timeout = 15000)]
    public async Task RejectsMalformedRepliesAndBoundsPendingRequestsAndFrameSize()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(Options(server, root, maxPending: 1, maxResponseSize: 128), new RotatingCredentials(), cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;

        var malformed = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await Assert.ThrowsAsync<ElastiCacheIntegrationsRequestNotSentException>(() => cache.SendAsync(Request, cancellationToken));
        await server.SendAsync(":123\r\n");
        await Assert.ThrowsAsync<ElastiCacheIntegrationsProtocolException>(() => malformed);

        var oversized = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Served(new string('x', 128)));
        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionLostException>(() => oversized);
        Assert.Equal("reply exceeded the maximum response size of 128 bytes",
            Assert.IsType<ElastiCacheIntegrationsProtocolException>(error.InnerException).Message);
    }

    [Fact(Timeout = 15000)]
    public async Task InBandTimeoutClosesTheWireAndDoesNotReplay()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(Options(server, root, requestTimeoutMs: 500), new RotatingCredentials(), cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;
        var timedOut = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await Assert.ThrowsAsync<ElastiCacheIntegrationsTimeoutException>(() => timedOut);
        await server.WaitForCloseAsync();
        await HandshakeAsync(server);
        await cache.DisposeAsync();
        await server.WaitForCloseAsync();
    }

    [Fact(Timeout = 15000)]
    public async Task DeferredTimeoutReleasesCapacityAndLatePushDoesNotAffectNextRequest()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(Options(server, root, maxPending: 1, requestTimeoutMs: 750), new RotatingCredentials(), cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;
        var timedOut = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync("+deferred\r\n");
        await Assert.ThrowsAsync<ElastiCacheIntegrationsTimeoutException>(() => timedOut);

        var next = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Push("deferred", MockCache.Served("late")));
        await server.SendAsync(MockCache.Served("next", 201));
        Assert.Equal(201, (await next).StatusCode);
    }

    [Theory(Timeout = 15000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeStopsAdmissionAndAbortsPendingReplies(bool asyncDispose)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = OpenAsync(server, root, cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;
        var pending = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);

        if (!asyncDispose)
        {
            cache.Dispose();
        }

        var close = cache.DisposeAsync().AsTask();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => cache.SendAsync(Request, cancellationToken));
        await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionLostException>(() => pending);
        await close;
        await server.WaitForCloseAsync();
        Assert.Null(cache.CurrentConfig);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacesStaleConfigAfterAFailedRefresh(bool unusableConfig)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, cachePolicyTimeoutSeconds: 1);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new RotatingCredentials(), cancellationToken);
        await HandshakeAsync(server, config: """{"version":"1.0","refresh_interval":1}""");
        await using var cache = await startup;

        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        if (unusableConfig)
        {
            await server.SendAsync(MockCache.Bulk("""{"version":"2.0","refresh_interval":0}"""));

        }
        else
        {
            await server.SendAsync("-ERR refresh unavailable\r\n");
        }

        await server.WaitForCloseAsync();
        Assert.Null(cache.CurrentConfig);
        await HandshakeAsync(server, config: """{"version":"1.1","refresh_interval":60}""");
        var request = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Served("replacement"));
        Assert.Equal(200, (await request).StatusCode);
        Assert.Equal("1.1", cache.CurrentConfig!.Value.GetProperty("version").GetString());
    }

    [Fact(Timeout = 15000)]
    public async Task ScheduledConfigRefreshUsesTheReplacementConnection()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = OpenAsync(server, root, cancellationToken);
        await HandshakeAsync(server, config: """{"version":"1.0","refresh_interval":3}""");
        await using var cache = await startup;

        server.Drop();
        await HandshakeAsync(server, config: """{"version":"1.1","refresh_interval":60}""");

        // The tick scheduled at startup still fires on the replacement connection.
        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        Assert.Equal("1.1", cache.CurrentConfig!.Value.GetProperty("version").GetString());
        await server.SendAsync("_\r\n");
    }

    [Fact(Timeout = 15000)]
    public async Task NullRefreshRenewsConfigAfterAnUnusableReply()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, cachePolicyTimeoutSeconds: 3);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new RotatingCredentials(), cancellationToken);
        await HandshakeAsync(server, config: """{"version":"1.0","refresh_interval":1}""");
        await using var cache = await startup;

        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        await server.SendAsync(MockCache.Bulk("""{"version":"2.0","refresh_interval":0}"""));
        for (var refresh = 0; refresh < 3; refresh++)
        {
            Assert.Equal(["aws.config"], await server.ReadCommandAsync());
            Assert.Equal("1.0", cache.CurrentConfig!.Value.GetProperty("version").GetString());
            await server.SendAsync("_\r\n");
        }
    }

    [Fact(Timeout = 15000)]
    public async Task SendsShareTheDeadlineForAnOutage()
    {
        const int attemptTimeoutMs = 1500;
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, reconnect: new()
        {
            AttemptTimeoutMs = attemptTimeoutMs,
            BaseDelayMs = 2000,
            MaxDelayMs = 2000,
            Jitter = 0,
        });
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new RotatingCredentials(), cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;

        server.Drop();
        await server.AcceptAsync();
        Assert.Equal("AUTH", (await server.ReadCommandAsync())[0]);
        var sendStartedAt = Stopwatch.GetTimestamp();
        var send = cache.SendAsync(Request, cancellationToken);
        Assert.False(send.IsCompleted);
        await Assert.ThrowsAsync<ElastiCacheIntegrationsCacheUnavailableException>(() => send);

        // The timer can fire early due to millisecond rounding. The outage started before this send.
        var remaining = TimeSpan.FromMilliseconds(attemptTimeoutMs) - Stopwatch.GetElapsedTime(sendStartedAt);
        while (remaining > TimeSpan.Zero)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), cancellationToken);
            remaining = TimeSpan.FromMilliseconds(attemptTimeoutMs) - Stopwatch.GetElapsedTime(sendStartedAt);
        }

        var lateSend = cache.SendAsync(Request, cancellationToken);
        Assert.True(lateSend.IsCompleted);
        await Assert.ThrowsAsync<ElastiCacheIntegrationsCacheUnavailableException>(() => lateSend);
    }

    [Fact(Timeout = 15000)]
    public async Task ReconnectRetriesRejectedConfigAndReportsTheLastFailureWhenTheWaitExpires()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, reconnect: new()
        {
            ConnectAttempts = 1,
            AttemptTimeoutMs = 1500,
            BaseDelayMs = 2000,
            MaxDelayMs = 2000,
            Jitter = 0,
        });
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new RotatingCredentials(), cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;

        server.Drop();
        await server.AcceptAsync();
        Assert.Equal("AUTH", (await server.ReadCommandAsync())[0]);
        await NegotiateAsync(server);

        var waiting = cache.SendAsync(Request, cancellationToken);
        await server.SendAsync("-CONFIG_INVALID overrides rejected\r\n");
        await server.WaitForCloseAsync();
        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsCacheUnavailableException>(() => waiting);
        var cause = Assert.IsType<ElastiCacheIntegrationsOverridesRejectedException>(error.InnerException);
        Assert.Equal("CONFIG_INVALID", Assert.IsType<ElastiCacheIntegrationsRejectedException>(cause.InnerException).Code);

        await HandshakeAsync(server);
        while (cache.CurrentConfig is null)
        {
            await Task.Delay(10, cancellationToken);
        }

        var request = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Served("reconnected"));
        Assert.Equal(200, (await request).StatusCode);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupRetriesWithinTheOverallDeadline(bool stalls)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, reconnect: new() { AttemptTimeoutMs = 1500 });
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new RotatingCredentials(), cancellationToken);
        await server.AcceptAsync();
        Assert.Equal("AUTH", (await server.ReadCommandAsync())[0]);
        await server.SendAsync("-ERR temporary authentication failure\r\n");
        await server.WaitForCloseAsync();

        if (stalls)
        {
            await server.AcceptAsync();
            Assert.Equal("AUTH", (await server.ReadCommandAsync())[0]);
            var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionException>(() => startup);
            Assert.Equal("Opening the cache connection timed out after 1500 ms.", error.Message);
            Assert.IsType<ElastiCacheIntegrationsConnectionException>(error.InnerException);
            await server.WaitForCloseAsync();
            Assert.False(server.HasPendingConnection);
            return;
        }

        var retryToken = await HandshakeAsync(server);
        await using var cache = await startup;
        Assert.Contains("X-Amz-Credential=TEST2%2F", retryToken);
        Assert.NotNull(cache.CurrentConfig);
    }

    [Fact(Timeout = 15000)]
    public async Task StartupDeadlineIncludesRetryBackoff()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, reconnect: new()
        {
            AttemptTimeoutMs = 1500,
            BaseDelayMs = 2000,
            MaxDelayMs = 2000,
            Jitter = 0,
        });
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new RotatingCredentials(), cancellationToken);
        await server.AcceptAsync();
        Assert.Equal("AUTH", (await server.ReadCommandAsync())[0]);
        await server.SendAsync("-ERR temporary authentication failure\r\n");
        await server.WaitForCloseAsync();

        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionException>(() => startup);
        Assert.Equal("Opening the cache connection timed out after 1500 ms.", error.Message);
        Assert.False(server.HasPendingConnection);
    }

    [Fact(Timeout = 15000)]
    public async Task CancelingOpenDuringAuthClosesTheSocket()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, reconnect: new() { ConnectAttempts = 2 });
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new RotatingCredentials(), cancel.Token);
        await server.AcceptAsync();
        Assert.Equal("AUTH", (await server.ReadCommandAsync())[0]);

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup);
        await server.WaitForCloseAsync();
        Assert.False(server.HasPendingConnection);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReauthenticationRetriesOnTheSameConnection(bool providerFails)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, reauthSeconds: 1);
        var credentials = new RotatingCredentials { FailSecondRead = providerFails };
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, credentials, cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;

        if (!providerFails)
        {
            var auth = await server.ReadCommandAsync();
            Assert.Equal("AUTH", auth[0]);
            Assert.Contains("X-Amz-Credential=TEST2%2F", auth[2]);
            await server.SendAsync("-AUTH_ERROR reauthentication refused\r\n");
        }

        var retry = await server.ReadCommandAsync();
        Assert.Equal("AUTH", retry[0]);
        Assert.Contains("X-Amz-Credential=TEST3%2F", retry[2]);
        await server.SendAsync("+OK\r\n");
        Assert.NotNull(cache.CurrentConfig);
        Assert.False(server.HasPendingConnection);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReauthenticationTimeoutOrUnexpectedReplyClosesTheConnection(bool timeout)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var options = Options(server, root, reauthSeconds: 1, requestTimeoutMs: 750);
        var startup = ElastiCacheIntegrationsCache.OpenAsync(options, new RotatingCredentials(), cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;

        Assert.Equal("AUTH", (await server.ReadCommandAsync())[0]);
        if (!timeout)
        {
            await server.SendAsync(":3\r\n");
        }

        await server.WaitForCloseAsync();
        await HandshakeAsync(server);
    }

    [Theory(Timeout = 15000)]
    [InlineData("AUTH_ERROR", true)]
    [InlineData("MOVED", false)]
    [InlineData("NOAUTH", false)]
    public async Task OnlyAuthErrorOnARequestCausesReconnect(string code, bool reconnect)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        var startup = OpenAsync(server, root, cancellationToken);
        await HandshakeAsync(server);
        await using var cache = await startup;

        var rejected = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync($"-{code} rejected\r\n");
        Assert.Equal(code, (await Assert.ThrowsAsync<ElastiCacheIntegrationsRejectedException>(() => rejected)).Code);
        if (reconnect)
        {
            await server.WaitForCloseAsync();
            await HandshakeAsync(server);
        }

        var next = cache.SendAsync(Request, cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Served("next"));
        Assert.Equal(200, (await next).StatusCode);
    }

    private static Task<ElastiCacheIntegrationsCache> OpenAsync(MockCache server, X509Certificate2 root, CancellationToken cancellationToken) =>
        ElastiCacheIntegrationsCache.OpenAsync(Options(server, root), new RotatingCredentials(), cancellationToken);

    private static ElastiCacheIntegrationsClientOptions Options(MockCache server, X509Certificate2? root, string? tlsName = null,
        int maxPending = 100, int maxResponseSize = 4096, int requestTimeoutMs = 3000, int reauthSeconds = 1800,
        int cachePolicyTimeoutSeconds = 3600, ElastiCacheIntegrationsReconnectPolicy? reconnect = null) => new()
        {
            Endpoint = server.Endpoint,
            CacheName = "test-cache",
            Region = "us-east-1",
            CaCertificates = root is null ? null : [root],
            TlsServerName = tlsName,
            MaxPending = maxPending,
            MaxResponseSize = maxResponseSize,
            CacheRequestTimeoutMs = requestTimeoutMs,
            ConnectTimeoutMs = 3000,
            CachePolicyTimeoutSeconds = cachePolicyTimeoutSeconds,
            ReauthIntervalSeconds = reauthSeconds,
            Reconnect = reconnect ?? new() { ConnectAttempts = 1, Jitter = 0 },
        };

    private static async Task<string> HandshakeAsync(MockCache server, string config = Config)
    {
        await server.AcceptAsync();
        var auth = await server.ReadCommandAsync();
        Assert.Equal(3, auth.Length);
        Assert.Equal("AUTH", auth[0]);
        Assert.Equal("default.iam-user", auth[1]);
        Assert.StartsWith("test-cache/?Action=connect&User=default.iam-user&ResourceType=ServerlessCache", auth[2]);
        await FinishHandshakeAsync(server, config);
        return auth[2];
    }

    private static async Task FinishHandshakeAsync(MockCache server, string config = Config)
    {
        await NegotiateAsync(server);
        await server.SendAsync(MockCache.Bulk(config));
    }

    private static async Task NegotiateAsync(MockCache server)
    {
        await server.SendAsync("+OK\r\n");
        Assert.Equal(["HELLO", "3"], await server.ReadCommandAsync());
        await server.SendAsync("%1\r\n+proto\r\n:3\r\n");
        Assert.Equal(["aws.config", """{"version":"1.0"}"""], await server.ReadCommandAsync());
    }

    private sealed class RotatingCredentials : AWSCredentials
    {
        private int _reads;

        public bool FailSecondRead { get; init; }

        public int Reads => Volatile.Read(ref _reads);

        public override ImmutableCredentials GetCredentials() => new($"TEST{Interlocked.Increment(ref _reads)}", "test-signing-key", "session");

        public override Task<ImmutableCredentials> GetCredentialsAsync()
        {
            var credentials = GetCredentials();
            return FailSecondRead && Reads == 2
                ? Task.FromException<ImmutableCredentials>(new InvalidOperationException("Credentials temporarily unavailable."))
                : Task.FromResult(credentials);
        }
    }
}
