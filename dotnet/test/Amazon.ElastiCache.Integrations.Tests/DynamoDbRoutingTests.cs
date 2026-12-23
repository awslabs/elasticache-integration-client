// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;

namespace Amazon.ElastiCache.Integrations.Tests;

public sealed class DynamoDbRoutingTests
{
    private const string AllowAll = """{"refresh_interval":60,"predicates":[{"expr":"true"}]}""";
    private const string CachedTableOnly = """
        {"refresh_interval":60,"predicates":[{"expr":"has(body.TableName) && body.TableName == 'Cached'"}]}
        """;
    private const string CachedItem = """{"Item":{"Artist":{"S":"cache"}}}""";
    private static readonly JsonElement Fixture = SharedFixtures.Load("sdk-request-cases.json");

    public static TheoryData<string> Cases => SharedFixtures.Names(Fixture, "cases");

    [Theory(Timeout = 15000)]
    [Trait("Category", "alignment")]
    [MemberData(nameof(Cases))]
    public async Task SdkRequestMatchesSharedCase(string name)
    {
        var entry = SharedFixtures.Find(Fixture, "cases", name);
        Assert.Equal("dynamodb", entry.GetProperty("service").GetString());
        var parameters = entry.GetProperty("params");
        var expected = entry.GetProperty("expected");
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, Fixture.GetProperty("config").GetRawText());

        var operation = entry.GetProperty("operation").GetString()!;
        Task<AmazonWebServiceResponse> call = operation switch
        {
            "GetItem" => Send(client.GetItemAsync(Parse<GetItemRequest>(parameters), TestContext.Current.CancellationToken)),
            "Query" => Send(client.QueryAsync(Parse<QueryRequest>(parameters), TestContext.Current.CancellationToken)),
            "BatchGetItem" => Send(client.BatchGetItemAsync(Parse<BatchGetItemRequest>(parameters), TestContext.Current.CancellationToken)),
            "PutItem" => Send(client.PutItemAsync(Parse<PutItemRequest>(parameters), TestContext.Current.CancellationToken)),
            _ => throw new InvalidOperationException($"Unknown fixture operation {operation}."),
        };
        var frame = await server.ReadCommandAsync();
        await server.SendAsync(MockCache.Served(operation == "GetItem" ? CachedItem : "{}"));
        var response = await call;
        Assert.Equal(HttpStatusCode.OK, response.HttpStatusCode);
        Assert.Equal(0, origin.Calls);

        Assert.Equal("aws.request", frame[0]);
        Assert.Equal(expected.GetProperty("method").GetString(), frame[1]);
        Assert.Equal(expected.GetProperty("url").GetString(), frame[2]);
        using var actualBody = JsonDocument.Parse(frame[4]);
        Assert.True(SharedFixtures.JsonEquals(parameters, actualBody.RootElement), frame[4]);
        Assert.Equal(expected.GetProperty("metadata").GetString(), frame[5]);

        var headers = frame[3].Split('\n').Select(line => line.Split(':', 2))
            .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
        foreach (var excluded in Fixture.GetProperty("excluded_headers").EnumerateArray())
        {
            Assert.DoesNotContain(excluded.GetString()!, headers.Keys);
        }

        var expectedHeaders = expected.GetProperty("headers");
        // AWSSDK.DynamoDBv2 sends the API version as an additional header.
        Assert.Equal(expectedHeaders.EnumerateObject().Select(header => header.Name).Append("x-amz-api-version")
            .Order(StringComparer.Ordinal), headers.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("2012-08-10", headers["x-amz-api-version"]);
        foreach (var header in expectedHeaders.EnumerateObject())
        {
            if (header.Value.ValueKind != JsonValueKind.Null)
            {
                Assert.Equal(header.Value.GetString(), headers[header.Name]);
            }
        }
    }

    [Fact(Timeout = 15000)]
    public async Task ServesAHitAndADeferredMissThroughTheSdk()
    {
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, AllowAll);
        var miss = client.GetItemAsync(Get("Missing"), TestContext.Current.CancellationToken);
        Assert.Equal("service=dynamodb&op=GetItem", (await server.ReadCommandAsync())[5]);
        await server.SendAsync("+miss\r\n");

        var hit = client.GetItemAsync(Get("Cached"), TestContext.Current.CancellationToken);
        Assert.Equal("service=dynamodb&op=GetItem", (await server.ReadCommandAsync())[5]);
        var headers = MockCache.Bulk("content-type:application/x-amz-json-1.0\nx-amzn-requestid:from-cache");
        await server.SendAsync($"*3\r\n:200\r\n{headers}{MockCache.Bulk(CachedItem)}");
        var hitResponse = await hit;
        Assert.Equal("cache", hitResponse.Item["Artist"].S);
        Assert.Equal("from-cache", hitResponse.ResponseMetadata.RequestId);
        Assert.False(miss.IsCompleted);

        await server.SendAsync(MockCache.Push("miss", MockCache.Served("{}")));
        Assert.Empty((await miss).Item ?? []);
        Assert.Equal(0, origin.Calls);
    }

    [Theory(Timeout = 15000)]
    [InlineData("predicate", false)]
    [InlineData("stream", false)]
    [InlineData("oversized", false)]
    [InlineData("predicate", true)]
    [InlineData("oversized", true)]
    public async Task BypassReachesOriginWithSignedBody(string reason, bool duringReconnect)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        var config = reason == "predicate" ? CachedTableOnly : AllowAll;
        await using (var client = await OpenAsync(server, root, origin, config,
            duringReconnect ? new() { AttemptTimeoutMs = 30000 } : null))
        {
            if (duringReconnect)
            {
                await DropInFlightReadAsync(client, server, cancellationToken);
                // Hold the config reply. The origin call must finish while reconnect is still blocked.
                await ReadConfigRequestAsync(server);
            }

            if (reason == "stream")
            {
                const string body = """{"TableName":"Cached"}""";
                using var invoker = new HttpMessageInvoker(new ElastiCacheIntegrationsHttpHandler(client.Handle, origin, disposeOrigin: false));
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://dynamodb.us-east-1.amazonaws.com/")
                {
                    Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(body))),
                };
                request.Headers.TryAddWithoutValidation("x-amz-target", "DynamoDB_20120810.GetItem");
                request.Headers.TryAddWithoutValidation("authorization", "test-signature");
                request.Headers.TryAddWithoutValidation("x-amz-date", "20261208T000000Z");
                request.Headers.TryAddWithoutValidation("x-amz-security-token", "test-session-token");
                using var response = await invoker.SendAsync(request, cancellationToken);
                Assert.Same(request, response.RequestMessage);
                Assert.Equal(body, origin.Body);
            }
            else if (reason == "oversized")
            {
                // The body fits by itself. Adding the RESP metadata and headers crosses the frame limit.
                var value = new string('x', ElastiCacheIntegrationsProtocol.MaxRequestFrameBytes - 128);
                await client.PutItemAsync(new PutItemRequest
                {
                    TableName = "Cached",
                    Item = new() { ["Artist"] = new(value) },
                }, cancellationToken);
                Assert.Equal("DynamoDB_20120810.PutItem", origin.Target);
                Assert.InRange(origin.Body!.Length, value.Length, ElastiCacheIntegrationsProtocol.MaxRequestFrameBytes - 1);
                Assert.Contains(value, origin.Body);
            }
            else
            {
                Assert.Equal("origin", (await client.GetItemAsync(Get("Uncached"), cancellationToken)).Item["Artist"].S);
                Assert.Contains("Uncached", origin.Body);
            }
        }

        Assert.Equal(1, origin.Calls);
        Assert.True(origin.Signed);
        await server.WaitForCloseAsync();
    }

    [Fact(Timeout = 15000)]
    public async Task LetsCachePolicyRouteAnOperationOutsideTheDataPlaneAllowlist()
    {
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, AllowAll);
        var call = client.ListTablesAsync(new ListTablesRequest(), TestContext.Current.CancellationToken);
        Assert.Equal("service=dynamodb&op=ListTables", (await server.ReadCommandAsync())[5]);
        await server.SendAsync(MockCache.Served("""{"TableNames":["Cache"]}"""));
        Assert.Equal(["Cache"], (await call).TableNames);
        Assert.Equal(0, origin.Calls);
    }

    [Theory(Timeout = 20000)]
    [InlineData(null, false)]
    [InlineData(2, false)]
    [InlineData(0, false)]
    [InlineData(2, true)]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    [InlineData(int.MinValue, true)]
    public async Task AppliesTheFallbackWindowDuringAnOutage(int? fallbackSeconds, bool write)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        var reconnect = new ElastiCacheIntegrationsReconnectPolicy
        {
            AttemptTimeoutMs = 5000,
            FallbackDurationSeconds = fallbackSeconds,
        };
        await using var client = await OpenAsync(server, root, origin, AllowAll, reconnect);
        var outageStartedAt = await DropInFlightReadAsync(client, server, cancellationToken);
        var call = CallAsync(client, write, cancellationToken);
        if (fallbackSeconds == 0)
        {
            await Assert.ThrowsAsync<ElastiCacheIntegrationsCacheUnavailableException>(() => call);
            Assert.True(Stopwatch.GetElapsedTime(outageStartedAt).TotalMilliseconds >= reconnect.AttemptTimeoutMs);
            Assert.Equal(0, origin.Calls);
            return;
        }

        Assert.Equal(HttpStatusCode.OK, (await call).HttpStatusCode);
        Assert.Equal(write ? "DynamoDB_20120810.PutItem" : "DynamoDB_20120810.GetItem", origin.Target);
        Assert.Contains("Cached", origin.Body);
        Assert.True(origin.Signed);
        var elapsed = Stopwatch.GetElapsedTime(outageStartedAt).TotalMilliseconds;
        Assert.True(elapsed >= reconnect.AttemptTimeoutMs);
        if (fallbackSeconds is int seconds && seconds > 0)
        {
            Assert.True(elapsed < reconnect.AttemptTimeoutMs + seconds * 1000);
            await Task.Delay(TimeSpan.FromSeconds(seconds) + TimeSpan.FromMilliseconds(100), cancellationToken);
            await Assert.ThrowsAsync<ElastiCacheIntegrationsCacheUnavailableException>(
                () => CallAsync(client, write, cancellationToken));
        }

        Assert.Equal(1, origin.Calls);
    }

    [Theory(Timeout = 15000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationWhileWaitingDoesNotUseOrigin(bool duringReconnect)
    {
        var testToken = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, AllowAll, new() { AttemptTimeoutMs = 30000 }, maxPending: 1);
        Task<GetItemResponse>? pending = null;
        if (duringReconnect)
        {
            await DropInFlightReadAsync(client, server, testToken);
            await ReadConfigRequestAsync(server);
        }
        else
        {
            pending = client.GetItemAsync(Get("First"), testToken);
            Assert.Contains("First", (await server.ReadCommandAsync())[4]);
        }

        var call = client.GetItemAsync(Get("Cancelled"), cancellation.Token);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(0, origin.Calls);

        if (pending is not null)
        {
            await server.SendAsync(MockCache.Served(CachedItem));
            Assert.Equal("cache", (await pending).Item["Artist"].S);
            var next = client.GetItemAsync(Get("Next"), testToken);
            Assert.Contains("Next", (await server.ReadCommandAsync())[4]);
            await server.SendAsync(MockCache.Served(CachedItem));
            Assert.Equal("cache", (await next).Item["Artist"].S);
        }
    }

    [Theory(Timeout = 15000)]
    [InlineData(null, false)]
    [InlineData(0, false)]
    [InlineData(2, true)]
    [InlineData(0, true)]
    [InlineData(-1, true)]
    public async Task AuthenticationRejectionReconnectsAndHonorsFallback(int? fallbackSeconds, bool write)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, AllowAll, new()
        {
            FallbackDurationSeconds = fallbackSeconds,
        });
        var call = CallAsync(client, write, cancellationToken);
        Assert.Equal(write ? "service=dynamodb&op=PutItem" : "service=dynamodb&op=GetItem", (await server.ReadCommandAsync())[5]);
        const string rejection = "-AUTH_ERROR request rejected\r\n";
        await server.SendAsync(write ? "+write\r\n" + MockCache.Push("write", rejection) : rejection);
        if (fallbackSeconds == 0)
        {
            var failure = await Assert.ThrowsAsync<ElastiCacheIntegrationsCacheUnavailableException>(() => call);
            Assert.Equal("AUTH_ERROR", Assert.IsType<ElastiCacheIntegrationsRejectedException>(failure.InnerException).Code);
            Assert.Equal(0, origin.Calls);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, (await call).HttpStatusCode);
            Assert.Equal(write ? "DynamoDB_20120810.PutItem" : "DynamoDB_20120810.GetItem", origin.Target);
            Assert.Equal(1, origin.Calls);
            Assert.True(origin.Signed);
        }

        await ReadConfigRequestAsync(server);
        await server.SendAsync(MockCache.Bulk(AllowAll));
    }

    [Theory(Timeout = 15000)]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, 0)]
    public async Task WaitsForCapacityWithoutSendingTheQueuedRequest(bool holdSlot, int? fallbackSeconds)
    {
        const int requestTimeoutMs = 4000;
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, AllowAll,
            new() { FallbackDurationSeconds = fallbackSeconds }, requestTimeoutMs: requestTimeoutMs, maxPending: 1);
        var first = client.GetItemAsync(Get("First"), cancellationToken);
        Assert.Contains("First", (await server.ReadCommandAsync())[4]);
        var waitStartedAt = Stopwatch.GetTimestamp();
        var second = client.GetItemAsync(Get("Second"), cancellationToken);

        if (holdSlot)
        {
            if (fallbackSeconds == 0)
            {
                await Assert.ThrowsAsync<ElastiCacheIntegrationsCacheUnavailableException>(() => second);
                Assert.Equal(0, origin.Calls);
            }
            else
            {
                Assert.Equal("origin", (await second).Item["Artist"].S);
                Assert.Equal(1, origin.Calls);
                Assert.True(origin.Signed);
                Assert.Contains("Second", origin.Body);
            }

            // The queued call times out near the three-quarter mark while the holder still
            // has time to get its reply. Allow for timer and scheduler granularity.
            var capacityBudgetMs = requestTimeoutMs * 0.75;
            Assert.InRange(Stopwatch.GetElapsedTime(waitStartedAt).TotalMilliseconds, capacityBudgetMs - 100, capacityBudgetMs + 300);
            Assert.False(first.IsCompleted);
        }

        await server.SendAsync(MockCache.Served(CachedItem));
        Assert.Equal("cache", (await first).Item["Artist"].S);
        if (!holdSlot)
        {
            Assert.Contains("Second", (await server.ReadCommandAsync())[4]);
            await server.SendAsync(MockCache.Served(CachedItem));
            Assert.Equal("cache", (await second).Item["Artist"].S);
            Assert.Equal(0, origin.Calls);
        }
    }

    [Theory]
    [InlineData("ORIGIN_ERROR")]
    [InlineData("INTERNAL_ERROR")]
    public void CacheRejectionRequiresAHealthyConnectionToBeRetryable(string code)
    {
        var rejection = new ElastiCacheIntegrationsRejectedException(code, "outcome unknown");
        Assert.False(ElastiCacheIntegrationsCache.IsRetryableRequestFailure(rejection, connectionOpen: false));
        Assert.True(ElastiCacheIntegrationsCache.IsRetryableRequestFailure(rejection, connectionOpen: true));
    }

    [Theory(Timeout = 15000)]
    [InlineData("ORIGIN_ERROR")]
    [InlineData("INTERNAL_ERROR")]
    [InlineData("UNSUPPORTED")]
    [InlineData("disconnect")]
    [InlineData("timeout")]
    public async Task SdkRetriesOnlyRetryableCacheFailures(string failure)
    {
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, AllowAll, retries: 1, requestTimeoutMs: 750);
        var call = client.GetItemAsync(Get("Cached"), TestContext.Current.CancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        switch (failure)
        {
            case "disconnect":
                server.Drop();
                await ReadConfigRequestAsync(server);
                await server.SendAsync(MockCache.Bulk(AllowAll));
                break;
            case "timeout":
                await server.SendAsync("+miss\r\n");
                break;
            default:
                await server.SendAsync($"-{failure} request rejected\r\n");
                break;
        }

        if (failure == "UNSUPPORTED")
        {
            Assert.Equal(failure, (await Assert.ThrowsAsync<ElastiCacheIntegrationsRejectedException>(() => call)).Code);
        }
        else
        {
            Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
            await server.SendAsync(MockCache.Served(CachedItem));
            Assert.Equal("cache", (await call).Item["Artist"].S);
        }

        Assert.Equal(0, origin.Calls);
    }

    [Fact(Timeout = 15000)]
    public async Task ReconnectPolicyDeclineSendsWaitingRequestToOrigin()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using (var client = await OpenAsync(server, root, origin, AllowAll, new() { AttemptTimeoutMs = 30000 }))
        {
            await DropInFlightReadAsync(client, server, cancellationToken);
            await ReadConfigRequestAsync(server);

            var waiting = client.GetItemAsync(Get("Uncached"), cancellationToken);
            Assert.False(waiting.IsCompleted);
            await server.SendAsync(MockCache.Bulk(CachedTableOnly));

            Assert.Equal("origin", (await waiting).Item["Artist"].S);
        }

        Assert.Equal(1, origin.Calls);
        Assert.True(origin.Signed);
        Assert.Contains("Uncached", origin.Body);
        await server.WaitForCloseAsync();
    }

    [Fact(Timeout = 15000)]
    public async Task QueuedWriteFailsWithConnectionLossBeforeReconnect()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, AllowAll,
            new() { AttemptTimeoutMs = 30000, FallbackDurationSeconds = 0 }, maxPending: 1);

        var inFlight = client.GetItemAsync(Get("Cached"), cancellationToken);
        Assert.Equal("service=dynamodb&op=GetItem", (await server.ReadCommandAsync())[5]);
        var waiting = CallAsync(client, write: true, cancellationToken);
        Assert.False(waiting.IsCompleted);
        server.Drop();
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => inFlight);
        Assert.IsType<ElastiCacheIntegrationsConnectionLostException>(failure.InnerException);

        // Keep reconnect blocked so the queued request must fail on its original attempt.
        var queuedFailure = await Assert.ThrowsAsync<HttpRequestException>(() => waiting);
        Assert.IsType<ElastiCacheIntegrationsConnectionLostException>(queuedFailure.InnerException);
        Assert.Equal(0, origin.Calls);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false, "disconnect", typeof(ElastiCacheIntegrationsConnectionLostException))]
    [InlineData(true, "disconnect", typeof(ElastiCacheIntegrationsConnectionLostException))]
    [InlineData(false, "timeout", typeof(ElastiCacheIntegrationsTimeoutException))]
    [InlineData(true, "timeout", typeof(ElastiCacheIntegrationsTimeoutException))]
    [InlineData(false, "ORIGIN_ERROR", typeof(ElastiCacheIntegrationsRejectedException))]
    [InlineData(true, "ORIGIN_ERROR", typeof(ElastiCacheIntegrationsRejectedException))]
    [InlineData(false, "INTERNAL_ERROR", typeof(ElastiCacheIntegrationsRejectedException))]
    [InlineData(true, "INTERNAL_ERROR", typeof(ElastiCacheIntegrationsRejectedException))]
    public async Task AmbiguousFailuresReachTheSdkWithoutOriginReplay(bool write, string failure, Type cause)
    {
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, AllowAll, requestTimeoutMs: 1000);
        var call = CallAsync(client, write, TestContext.Current.CancellationToken);
        Assert.Equal(write ? "service=dynamodb&op=PutItem" : "service=dynamodb&op=GetItem", (await server.ReadCommandAsync())[5]);
        switch (failure)
        {
            case "disconnect":
                server.Drop();
                break;
            case "timeout":
                // Cover both timeout paths, before and after the server assigns a deferred id.
                if (!write)
                {
                    await server.SendAsync("+read\r\n");
                }

                break;
            default:
                await server.SendAsync($"-{failure} request rejected\r\n");
                break;
        }

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => call);
        Assert.IsType(cause, error.InnerException);
        if (error.InnerException is ElastiCacheIntegrationsRejectedException rejection)
        {
            Assert.Equal(failure, rejection.Code);
        }

        Assert.Equal(0, origin.Calls);
    }

    [Fact(Timeout = 15000)]
    public async Task DeliversDeferredServiceErrorToTheSdk()
    {
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, AllowAll);
        var call = client.PutItemAsync(new PutItemRequest { TableName = "Cached", Item = Get("Cached").Key },
            TestContext.Current.CancellationToken);
        Assert.Equal("service=dynamodb&op=PutItem", (await server.ReadCommandAsync())[5]);
        await server.SendAsync("+write\r\n");
        await server.SendAsync(MockCache.Push("write", MockCache.Served(
            """{"__type":"com.amazonaws.dynamodb.v20120810#ConditionalCheckFailedException","message":"condition failed"}""", 400)));
        var failure = await Assert.ThrowsAsync<ConditionalCheckFailedException>(() => call);
        Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
        Assert.Equal(0, origin.Calls);
    }

    [Fact(Timeout = 15000)]
    public async Task RejectsAnUnevaluableConfigBeforeUsingAnyPredicate()
    {
        const string invalid = """
            {"refresh_interval":60,"predicates":[{"expr":"true"},{"expr":"unknown_variable == 1"}]}
            """;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await Assert.ThrowsAsync<ElastiCacheIntegrationsConfigUnevaluableException>(() => OpenAsync(server, root, origin, invalid).WaitAsync(TestContext.Current.CancellationToken));
        await server.WaitForCloseAsync();
    }

    [Fact(Timeout = 15000)]
    public async Task ConfigRefreshPublishesOnlyCompiledPredicates()
    {
        using var listener = new CacheEventListener(2);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin,
            """{"refresh_interval":1,"predicates":[{"expr":"true"}]}""");

        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        await server.SendAsync(MockCache.Bulk(
            """{"refresh_interval":1,"predicates":[{"expr":"false"},{"expr":"undeclared"}]}"""));
        var diagnostic = await listener.Events.Reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(nameof(CacheEventSource.RefreshConfigUnevaluable), diagnostic.EventName);
        Assert.Equal(EventLevel.Error, diagnostic.Level);
        Assert.Empty(diagnostic.Payload!);
        Assert.Equal("Config refresh failed: the config has a predicate this client cannot evaluate. " +
            "Keeping the last good config until the staleness window drops the connection", CacheEventListener.Rendered(diagnostic));

        // Seeing the second refresh means the runtime finished processing the invalid reply.
        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        var cached = client.GetItemAsync(Get("Cached"), TestContext.Current.CancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Bulk("""{"refresh_interval":1,"predicates":[{"expr":"false"}]}"""));
        await server.SendAsync(MockCache.Served(CachedItem));
        Assert.Equal("cache", (await cached).Item["Artist"].S);

        Assert.Equal(["aws.config"], await server.ReadCommandAsync());
        await server.SendAsync("_\r\n");
        Assert.Equal("origin", (await client.GetItemAsync(Get("Cached"), TestContext.Current.CancellationToken)).Item["Artist"].S);
        Assert.Equal(1, origin.Calls);
    }

    [Fact(Timeout = 15000)]
    public async Task ReconnectEmitsAnErrorWhenPredicatesCannotCompile()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new CacheEventListener(3);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        await using var client = await OpenAsync(server, root, origin, AllowAll);
        await DropInFlightReadAsync(client, server, cancellationToken);
        await ReadConfigRequestAsync(server);
        await server.SendAsync(MockCache.Bulk("""{"refresh_interval":60,"predicates":[{"expr":"undeclared"}]}"""));

        var diagnostic = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.ReconnectConfigUnevaluable), diagnostic.EventName);
        Assert.Equal(EventLevel.Error, diagnostic.Level);
        Assert.Empty(diagnostic.Payload!);
        Assert.Equal("Configuring a connection failed: the config has a predicate this client cannot evaluate. " +
            "The connection is closed and retried", CacheEventListener.Rendered(diagnostic));
        await ReadConfigRequestAsync(server);
        await server.SendAsync(MockCache.Bulk(AllowAll));
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServesOnlyRequestsSignedWithTheCacheCredentials(bool attachToAnotherConfig)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new CacheEventListener(5);
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        var config = new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USEast1, MaxErrorRetry = 0 };
        await using var client = await OpenAsync(server, root, origin, AllowAll, config: config);
        var sharedConfig = config;
        if (attachToAnotherConfig)
        {
            sharedConfig = new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USEast1, MaxErrorRetry = 0 };
            client.Handle.Attach(sharedConfig);
        }

        // The installed integration outlives the client it was created for.
        using (var other = new AmazonDynamoDBClient(
            new SessionAWSCredentials("other-access-key", "other-secret-key", "other-session-token"), sharedConfig))
        {
            Assert.Equal("origin", (await other.GetItemAsync(Get("Cached"), cancellationToken)).Item["Artist"].S);
        }

        Assert.Equal(1, origin.Calls);
        Assert.True(origin.Signed);
        var diagnostic = await listener.Events.Reader.ReadAsync(cancellationToken);
        Assert.Equal(nameof(CacheEventSource.RequestSignedWithOtherCredentials), diagnostic.EventName);
        Assert.Equal(EventLevel.Warning, diagnostic.Level);
        Assert.Empty(diagnostic.Payload!);

        using var same = new AmazonDynamoDBClient(CacheCredentials(), sharedConfig);
        var cached = same.GetItemAsync(Get("Cached"), cancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Served(CachedItem));
        Assert.Equal("cache", (await cached).Item["Artist"].S);
        Assert.Equal(1, origin.Calls);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendsARequestToDynamoDBWhenTheCacheCredentialsCannotBeRead(bool canceled)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        var credentials = new FailingCredentials(() => canceled
            ? new TaskCanceledException("The credentials endpoint timed out.")
            : new InvalidOperationException("The credentials endpoint failed."));
        var config = new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USEast1, MaxErrorRetry = 0 };
        await using var client = await OpenAsync(server, root, origin, AllowAll, config: config, credentials: credentials);
        credentials.Fail();

        // This client signs with its own copy of the cache's keys, so only the cache's read fails.
        using var signer = new AmazonDynamoDBClient(CacheCredentials(), config);
        Assert.Equal("origin", (await signer.GetItemAsync(Get("Cached"), cancellationToken)).Item["Artist"].S);
        Assert.Equal(1, origin.Calls);
        Assert.True(origin.Signed);
    }

    [Theory]
    [InlineData("AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20261218/us-east-1/dynamodb/aws4_request, SignedHeaders=host, Signature=0", "AKIDEXAMPLE")]
    [InlineData("AWS4-HMAC-SHA256 Credential=/20261218/us-east-1/dynamodb/aws4_request, Signature=0", null)]
    [InlineData("test-signature", null)]
    [InlineData(null, null)]
    public void ReadsTheAccessKeyThatSignedARequest(string? authorization, string? expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://dynamodb.us-east-1.amazonaws.com/");
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("authorization", authorization);
        }

        Assert.Equal(expected, DynamoDbCacheInterceptor.SigningAccessKey(request));
    }

    [Fact(Timeout = 15000)]
    public async Task RejectsACacheRegionThatDiffersFromTheClientRegion()
    {
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        var config = new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USWest2 };
        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsConfigurationException>(() =>
            ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
                CacheCredentials(), config, CacheOptions(server, root), origin, TestContext.Current.CancellationToken));
        Assert.Equal(
            "ElastiCacheIntegrationsClientOptions.Region is us-east-1, but the DynamoDB client uses us-west-2. "
            + "Set both to the Region of the cache and the table.",
            error.Message);
        Assert.Null(config.HttpClientFactory);
        Assert.False(server.HasPendingConnection);
    }

    [Fact(Timeout = 15000)]
    public async Task AcceptsAServiceUrlWithoutARegionEndpoint()
    {
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        var config = new AmazonDynamoDBConfig
        {
            ServiceURL = "https://dynamodb.us-east-1.amazonaws.com",
            AuthenticationRegion = "us-east-1",
            MaxErrorRetry = 0,
        };
        await using var client = await OpenAsync(server, root, origin, AllowAll, config: config);
        Assert.Null(config.RegionEndpoint);

        var cached = client.GetItemAsync(Get("Cached"), TestContext.Current.CancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Served(CachedItem));
        Assert.Equal("cache", (await cached).Item["Artist"].S);
        Assert.Equal(0, origin.Calls);
    }

    [Theory(Timeout = 15000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneInstallationStartsPerConfigAndFailedStartupAllowsRetry(bool failStartup)
    {
        using var root = TestCertificate.Create();
        await using var server = new MockCache(root);
        using var origin = new Origin();
        var config = new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USEast1 };
        var options = CacheOptions(server, root);
        var credentials = CacheCredentials();
        Task<ElastiCacheIntegrationsDynamoDBClient> StartAsync() =>
            ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
                credentials, config, options, origin, TestContext.Current.CancellationToken);

        var startup = StartAsync();
        await ReadConfigRequestAsync(server);

        Assert.Null(config.HttpClientFactory);
        var duplicate = await Assert.ThrowsAsync<ElastiCacheIntegrationsConfigurationException>(StartAsync);
        Assert.Equal(
            "This AWS SDK client configuration already has ElastiCache Integrations installed; install once per configuration.",
            duplicate.Message);
        Assert.False(server.HasPendingConnection);

        await using var otherServer = new MockCache(root);
        await using var otherClient = await OpenAsync(otherServer, root, origin, AllowAll);
        Assert.Throws<ElastiCacheIntegrationsConfigurationException>(() => otherClient.Handle.Attach(config));
        Assert.Null(config.HttpClientFactory);

        if (failStartup)
        {
            await server.SendAsync(MockCache.Bulk("""{"refresh_interval":60,"predicates":[{"expr":"undeclared"}]}"""));
            await Assert.ThrowsAsync<ElastiCacheIntegrationsConfigUnevaluableException>(() => startup);
            Assert.Null(config.HttpClientFactory);
            startup = StartAsync();
            await ReadConfigRequestAsync(server);
        }

        await server.SendAsync(MockCache.Bulk(AllowAll));
        await using var client = await startup;
        var installed = await Assert.ThrowsAsync<ElastiCacheIntegrationsConfigurationException>(StartAsync);
        Assert.Contains("already has an HttpClientFactory", installed.Message);
        Assert.False(server.HasPendingConnection);

        var request = client.GetItemAsync(Get("Cached"), TestContext.Current.CancellationToken);
        Assert.Equal("aws.request", (await server.ReadCommandAsync())[0]);
        await server.SendAsync(MockCache.Served(CachedItem));
        Assert.Equal("cache", (await request).Item["Artist"].S);
        Assert.Equal(0, origin.Calls);
    }

    private static Task<AmazonWebServiceResponse> CallAsync(AmazonDynamoDBClient client, bool write, CancellationToken cancellationToken) =>
        write
            ? Send(client.PutItemAsync(new PutItemRequest { TableName = "Cached", Item = Get("Cached").Key }, cancellationToken))
            : Send(client.GetItemAsync(Get("Cached"), cancellationToken));

    private static T Parse<T>(JsonElement parameters) => parameters.Deserialize<T>()!;

    private static async Task<AmazonWebServiceResponse> Send<T>(Task<T> call) where T : AmazonWebServiceResponse => await call;

    private static GetItemRequest Get(string table) => new()
    {
        TableName = table,
        Key = new() { ["Artist"] = new("Acme") },
    };

    private static async Task<ElastiCacheIntegrationsDynamoDBClient> OpenAsync(
        MockCache server, X509Certificate2 root, Origin origin, string resolvedConfig,
        ElastiCacheIntegrationsReconnectPolicy? reconnect = null, int retries = 0, int requestTimeoutMs = 5000,
        int maxPending = 100, AmazonDynamoDBConfig? config = null, AWSCredentials? credentials = null)
    {
        var startup = ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
            credentials ?? CacheCredentials(),
            config ?? new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USEast1, MaxErrorRetry = retries, RetryMode = RequestRetryMode.Standard },
            CacheOptions(server, root, reconnect, requestTimeoutMs, maxPending), origin, TestContext.Current.CancellationToken);
        await ReadConfigRequestAsync(server);
        await server.SendAsync(MockCache.Bulk(resolvedConfig));
        return await startup;
    }

    private static SessionAWSCredentials CacheCredentials() => new("test-access-key", "test-secret-key", "test-session-token");

    /// <summary>The cache credentials until <see cref="Fail"/>, which makes every later read throw.</summary>
    private sealed class FailingCredentials(Func<Exception> failure) : AWSCredentials
    {
        private volatile bool _failing;

        public void Fail() => _failing = true;

        public override ImmutableCredentials GetCredentials() =>
            _failing ? throw failure() : CacheCredentials().GetCredentials();

        public override Task<ImmutableCredentials> GetCredentialsAsync() =>
            _failing ? Task.FromException<ImmutableCredentials>(failure()) : CacheCredentials().GetCredentialsAsync();
    }

    private static ElastiCacheIntegrationsClientOptions CacheOptions(MockCache server, X509Certificate2 root,
        ElastiCacheIntegrationsReconnectPolicy? reconnect = null, int requestTimeoutMs = 5000, int maxPending = 100) => new()
        {
            Endpoint = server.Endpoint,
            CacheName = "test-cache",
            Region = "us-east-1",
            CaCertificates = new X509Certificate2Collection(root),
            Reconnect = reconnect ?? new(),
            CacheRequestTimeoutMs = requestTimeoutMs,
            MaxPending = maxPending,
        };

    private static async Task ReadConfigRequestAsync(MockCache server)
    {
        await server.AcceptAsync();
        Assert.Equal("HELLO", (await server.ReadCommandAsync())[0]);
        await server.SendAsync("%1\r\n+proto\r\n:3\r\n");
        Assert.Equal("aws.config", (await server.ReadCommandAsync())[0]);
    }

    private static async Task<long> DropInFlightReadAsync(AmazonDynamoDBClient client, MockCache server, CancellationToken cancellationToken)
    {
        var call = client.GetItemAsync(Get("Cached"), cancellationToken);
        Assert.Equal("service=dynamodb&op=GetItem", (await server.ReadCommandAsync())[5]);
        var startedAt = Stopwatch.GetTimestamp();
        server.Drop();
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => call);
        Assert.IsType<ElastiCacheIntegrationsConnectionLostException>(failure.InnerException);
        return startedAt;
    }

    private sealed class Origin : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Target { get; private set; }
        public bool Signed { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Target = request.Headers.GetValues("x-amz-target").Single();
            Signed = request.Headers.Contains("Authorization") && request.Headers.Contains("x-amz-date")
                && request.Headers.Contains("x-amz-security-token");
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var body = Target switch
            {
                "DynamoDB_20120810.GetItem" => """{"Item":{"Artist":{"S":"origin"}}}""",
                "DynamoDB_20120810.ListTables" => """{"TableNames":["Origin"]}""",
                _ => "{}",
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/x-amz-json-1.0"),
                RequestMessage = request,
            };
        }
    }
}
