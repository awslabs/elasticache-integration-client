// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Sockets;
using System.Text;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;

namespace Amazon.ElastiCache.Integrations.Tests;

public sealed class IntegrationFoundationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task InstalledInterceptorCanServeAnSdkRequest()
    {
        var origin = new RecordingOrigin("origin");
        var interceptor = new RecordingInterceptor(_ => Response("intercepted"));
        var config = Config();
        ClientConfig sdkConfig = config;
        await using var handle = ElastiCacheIntegrationsClient.Install(sdkConfig, interceptor, origin);
        using var client = new AmazonDynamoDBClient(new AnonymousAWSCredentials(), config);

        var response = await GetAsync(client);

        Assert.Equal("intercepted", response.Item["pk"].S);
        Assert.Equal(1, interceptor.Calls);
        Assert.Equal(0, origin.Calls);
    }

    [Fact]
    public async Task PassThroughUsesTheSameSignedRequestObject()
    {
        var origin = new RecordingOrigin("origin");
        var interceptor = new RecordingInterceptor(_ => null);
        var config = Config();
        await using var handle = ElastiCacheIntegrationsClient.Install(config, interceptor, origin);
        using var client = new AmazonDynamoDBClient(new AnonymousAWSCredentials(), config);

        var response = await GetAsync(client);

        Assert.Equal("origin", response.Item["pk"].S);
        Assert.Same(interceptor.LastRequest, origin.LastRequest);
        Assert.Equal(HttpMethod.Post, origin.LastRequest!.Method);
        Assert.Equal("DynamoDB_20120810.GetItem", Assert.Single(origin.LastRequest.Headers.GetValues("X-Amz-Target")));
    }

    [Theory]
    [InlineData(RequestRetryMode.Adaptive)]
    [InlineData(RequestRetryMode.Standard)]
    public async Task SdkRetriesWhenTheCacheIsTemporarilyUnavailable(RequestRetryMode retryMode)
    {
        using var origin = new RecordingOrigin("origin");
        var calls = 0;
        var interceptor = new RecordingInterceptor(_ => ++calls == 1
            ? throw new ElastiCacheIntegrationsCacheUnavailableException("The cache is reconnecting.")
            : Response("intercepted"));
        var config = Config();
        config.RetryMode = retryMode;
        config.MaxErrorRetry = 1;
        await using var handle = ElastiCacheIntegrationsClient.Install(config, interceptor, origin);
        using var client = new AmazonDynamoDBClient(new AnonymousAWSCredentials(), config);

        Assert.Equal("intercepted", (await GetAsync(client)).Item["pk"].S);
        Assert.Equal(2, interceptor.Calls);
        Assert.Equal(0, origin.Calls);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task SdkHonorsRetryLimitAndPropagatesTheNamedCacheException(int retryLimit, bool overridesRejected)
    {
        using var origin = new RecordingOrigin("origin");
        var error = overridesRejected
            ? new ElastiCacheIntegrationsCacheUnavailableException(
                "Reconnect stopped.", new ElastiCacheIntegrationsOverridesRejectedException(
                    "Overrides rejected.", new ElastiCacheIntegrationsRejectedException("CONFIG_INVALID", "invalid overrides")))
            : new ElastiCacheIntegrationsCacheUnavailableException("The cache is reconnecting.");
        var interceptor = new RecordingInterceptor(_ => throw error);
        var config = Config();
        config.RetryMode = RequestRetryMode.Standard;
        config.MaxErrorRetry = retryLimit;
        await using var handle = ElastiCacheIntegrationsClient.Install(config, interceptor, origin);
        using var client = new AmazonDynamoDBClient(new AnonymousAWSCredentials(), config);

        Assert.Same(error, await Assert.ThrowsAsync<ElastiCacheIntegrationsCacheUnavailableException>(() => GetAsync(client)));
        Assert.Equal(retryLimit + 1, interceptor.Calls);
        Assert.Equal(0, origin.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SdkPropagatesCacheFailuresThatShouldNotBeRetried(bool rejected)
    {
        using var origin = new RecordingOrigin("origin");
        ElastiCacheIntegrationsException error = rejected
            ? new ElastiCacheIntegrationsRejectedException("UNSUPPORTED", "operation")
            : new ElastiCacheIntegrationsConnectionLostException("The connection closed in flight.");
        var interceptor = new RecordingInterceptor(_ => throw error);
        var config = Config();
        config.RetryMode = RequestRetryMode.Standard;
        config.MaxErrorRetry = 1;
        await using var handle = ElastiCacheIntegrationsClient.Install(config, interceptor, origin);
        using var client = new AmazonDynamoDBClient(new AnonymousAWSCredentials(), config);

        Assert.Same(error, await Record.ExceptionAsync(() => GetAsync(client)));
        Assert.Equal(1, interceptor.Calls);
        Assert.Equal(0, origin.Calls);
    }

    [Fact]
    public async Task OwnedOriginUsesConfiguredProxyWhenInterceptionDeclines()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var config = Config();
        config.ServiceURL = $"http://127.0.0.1:{port}/";
        config.ProxyHost = "127.0.0.1";
        config.ProxyPort = port;
        config.ProxyCredentials = new NetworkCredential();
        config.Timeout = TimeSpan.FromSeconds(10);
        var interceptor = new RecordingInterceptor(_ => null);
        await using var client = ElastiCacheIntegrationsClient.CreateDynamoDBClient(
            new AnonymousAWSCredentials(), config, interceptor);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(config.Timeout.Value);
        var request = GetAsync(client);
        using var connection = await listener.AcceptTcpClientAsync(deadline.Token);
        using var stream = connection.GetStream();
        using var reader = new StreamReader(stream);
        var requestLine = await reader.ReadLineAsync(deadline.Token);
        using var originResponse = Response("forwarded");
        var body = await originResponse.Content.ReadAsByteArrayAsync(deadline.Token);
        var headers = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/x-amz-json-1.0\r\nContent-Length: {body.Length}\r\n\r\n");
        await stream.WriteAsync(headers, deadline.Token);
        await stream.WriteAsync(body, deadline.Token);

        Assert.Equal("forwarded", (await request).Item["pk"].S);
        // A direct request to the same listener would send POST / instead.
        Assert.Equal($"POST {config.ServiceURL} HTTP/1.1", requestLine);
        Assert.Same(config.ProxyCredentials, config.GetWebProxy().Credentials);
        Assert.Equal(1, interceptor.Calls);
    }

    [Fact]
    public void ExistingSdkFactoryIsRejectedWithoutReplacement()
    {
        var original = new StubFactory();
        var config = Config();
        config.HttpClientFactory = original;
        var interceptor = new RecordingInterceptor(_ => null);

        var exception = Assert.Throws<ElastiCacheIntegrationsConfigurationException>(
            () => ElastiCacheIntegrationsClient.Install(config, interceptor));

        Assert.Contains("already has an HttpClientFactory", exception.Message);
        Assert.Same(original, config.HttpClientFactory);
        Assert.Equal(1, interceptor.DisposeCalls);
    }

    [Fact]
    public async Task OneHandleCanAttachToMultipleDynamoDbConfigs()
    {
        var first = Config();
        var second = Config();
        var interceptor = new RecordingInterceptor(_ => Response("intercepted"));
        using var origin = new RecordingOrigin("origin");
        using var handle = ElastiCacheIntegrationsClient.Install(
            first,
            interceptor,
            origin);

        ClientConfig sdkConfig = second;
        handle.Attach(sdkConfig);
        using var firstClient = new AmazonDynamoDBClient(new AnonymousAWSCredentials(), first);
        using var secondClient = new AmazonDynamoDBClient(new AnonymousAWSCredentials(), second);

        Assert.Equal("intercepted", (await GetAsync(firstClient)).Item["pk"].S);
        Assert.Equal("intercepted", (await GetAsync(secondClient)).Item["pk"].S);
        Assert.Equal(2, interceptor.Calls);
        Assert.Equal(0, origin.Calls);
        Assert.Throws<ElastiCacheIntegrationsConfigurationException>(() => handle.Attach(first));
    }

    [Fact]
    public void ClientConstructorFailureRollsBackTheInstallation()
    {
        var config = new InvalidDynamoDbConfig();
        var interceptor = new RecordingInterceptor(_ => null);
        using var origin = new RecordingOrigin("origin");

        var exception = Assert.Throws<AmazonClientException>(() =>
            ElastiCacheIntegrationsClient.CreateDynamoDBClient(
                new AnonymousAWSCredentials(), config, interceptor, origin));

        Assert.Equal("invalid test config", exception.Message);
        Assert.Null(config.HttpClientFactory);
        Assert.Equal(1, interceptor.DisposeCalls);
        Assert.False(origin.Disposed);
    }

    [Fact]
    public void OwnedClientDisposesItsInterceptorExactlyOnce()
    {
        var interceptor = new RecordingInterceptor(_ => null);
        var client = ElastiCacheIntegrationsClient.CreateDynamoDBClient(
            new AnonymousAWSCredentials(),
            Config(),
            interceptor,
            new RecordingOrigin("origin"));

        client.Dispose();
        client.Dispose();

        Assert.True(client.Handle.IsDisposed);
        Assert.Equal(1, interceptor.DisposeCalls);
    }

    [Fact]
    public async Task ThrowingInterceptorDisposeStillDisposesTheSdkClient()
    {
        var interceptor = new ThrowingDisposeInterceptor();
        var client = ElastiCacheIntegrationsClient.CreateDynamoDBClient(
            new AnonymousAWSCredentials(),
            Config(),
            interceptor,
            new RecordingOrigin("origin"));

        var exception = Assert.Throws<InvalidOperationException>(client.Dispose);

        Assert.Equal("interceptor dispose failed", exception.Message);
        Assert.Equal(1, interceptor.DisposeCalls);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => GetAsync(client));
    }

    [Fact]
    public async Task ThrowingInterceptorDisposeAsyncStillDisposesTheSdkClient()
    {
        var interceptor = new ThrowingDisposeInterceptor();
        var client = ElastiCacheIntegrationsClient.CreateDynamoDBClient(
            new AnonymousAWSCredentials(),
            Config(),
            interceptor,
            new RecordingOrigin("origin"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.DisposeAsync().AsTask());

        Assert.Equal("interceptor async dispose failed", exception.Message);
        Assert.Equal(1, interceptor.DisposeAsyncCalls);
        Assert.Equal(0, interceptor.DisposeCalls);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => GetAsync(client));
    }

    [Fact]
    public async Task AsyncDisposalDrainsAnActiveInterception()
    {
        var interceptor = new BlockingInterceptor();
        var client = ElastiCacheIntegrationsClient.CreateDynamoDBClient(
            new AnonymousAWSCredentials(),
            Config(),
            interceptor,
            new RecordingOrigin("origin"));
        var request = GetAsync(client);
        await interceptor.Started.Task.WaitAsync(Token);

        var disposal = client.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);

        interceptor.Release.TrySetResult(Response("intercepted"));
        Assert.Equal("intercepted", (await request).Item["pk"].S);
        await disposal;

        Assert.Equal(1, interceptor.DisposeAsyncCalls);
        Assert.Equal(0, interceptor.DisposeCalls);
    }

    [Fact]
    public async Task ADisposedManualHandlePassesNewCallsThroughToOrigin()
    {
        var origin = new RecordingOrigin("origin");
        var interceptor = new RecordingInterceptor(_ => Response("intercepted"));
        var config = Config();
        var handle = ElastiCacheIntegrationsClient.Install(config, interceptor, origin);
        using var client = new AmazonDynamoDBClient(new AnonymousAWSCredentials(), config);

        handle.Dispose();
        var response = await GetAsync(client);

        Assert.Equal("origin", response.Item["pk"].S);
        Assert.Equal(0, interceptor.Calls);
        Assert.Equal(1, origin.Calls);
        Assert.Throws<ObjectDisposedException>(() => handle.Attach(Config()));
    }

    [Fact]
    public async Task SynchronousHandleDisposalDoesNotWaitForAnActiveInterception()
    {
        var interceptor = new BlockingInterceptor();
        using var origin = new RecordingOrigin("origin");
        var config = Config();
        using var handle = ElastiCacheIntegrationsClient.Install(config, interceptor, origin);
        using var client = new AmazonDynamoDBClient(new AnonymousAWSCredentials(), config);
        var request = GetAsync(client);
        await interceptor.Started.Task.WaitAsync(Token);

        try
        {
            await Task.Run(handle.Dispose, Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.True(handle.IsDisposed);
            Assert.Equal(1, interceptor.DisposeCalls);
            Assert.False(request.IsCompleted);
            Assert.Equal("origin", (await GetAsync(client).WaitAsync(TimeSpan.FromSeconds(10), Token)).Item["pk"].S);
        }
        finally
        {
            interceptor.Release.TrySetResult(Response("intercepted"));
        }

        Assert.Equal("intercepted", (await request).Item["pk"].S);
        Assert.Equal(1, origin.Calls);
    }

    [Fact]
    public async Task ConcurrentSdkCallsShareOneThreadSafeInstallation()
    {
        var interceptor = new ConcurrentInterceptor();
        await using var client = ElastiCacheIntegrationsClient.CreateDynamoDBClient(
            new AnonymousAWSCredentials(),
            Config(),
            interceptor,
            new RecordingOrigin("origin"));

        var calls = Enumerable.Range(0, 64).Select(_ => GetAsync(client));
        var responses = await Task.WhenAll(calls);

        Assert.All(responses, response => Assert.Equal("intercepted", response.Item["pk"].S));
        Assert.Equal(64, interceptor.Calls);
        Assert.True(interceptor.MaximumConcurrentCalls > 1);
    }

    [Fact]
    public async Task CallerOwnedOriginHandlerIsNotDisposed()
    {
        var origin = new RecordingOrigin("origin");
        var config = Config();
        var handle = ElastiCacheIntegrationsClient.Install(
            config,
            new RecordingInterceptor(_ => null),
            origin);
        using (var client = new AmazonDynamoDBClient(new AnonymousAWSCredentials(), config))
        {
            await GetAsync(client);
        }

        await handle.DisposeAsync();

        Assert.False(origin.Disposed);
    }

    [Fact]
    public void SynchronousTransportPreservesTheOriginPath()
    {
        var origin = new RecordingOrigin("origin");
        var interceptor = new RecordingInterceptor(_ => Response("intercepted"));
        var config = Config();
        using var handle = ElastiCacheIntegrationsClient.Install(config, interceptor, origin);
        using var http = config.HttpClientFactory!.CreateHttpClient(config);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://dynamodb.us-east-1.amazonaws.com/");

        using var response = http.Send(request, Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, interceptor.Calls);
        Assert.Equal(1, origin.Calls);
        Assert.Same(request, origin.LastRequest);
    }

    private static AmazonDynamoDBConfig Config() => new()
    {
        RegionEndpoint = RegionEndpoint.USEast1,
        MaxErrorRetry = 0,
    };

    private static Task<GetItemResponse> GetAsync(IAmazonDynamoDB client) =>
        client.GetItemAsync(
            new GetItemRequest
            {
                TableName = "table",
                Key = new Dictionary<string, AttributeValue>
                {
                    ["pk"] = new() { S = "key" },
                },
            },
            Token);

    private static HttpResponseMessage Response(string value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            "{\"Item\":{\"pk\":{\"S\":\"" + value + "\"}}}",
            Encoding.UTF8,
            "application/x-amz-json-1.0"),
    };

    private sealed class RecordingInterceptor(
        Func<HttpRequestMessage, HttpResponseMessage?> response) : IElastiCacheIntegrationsRequestInterceptor
    {
        public int Calls { get; private set; }

        public int DisposeCalls { get; private set; }

        public HttpRequestMessage? LastRequest { get; private set; }

        public ValueTask<HttpResponseMessage?> InterceptAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;
            return ValueTask.FromResult(response(request));
        }

        public void Dispose() => DisposeCalls++;

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingInterceptor : IElastiCacheIntegrationsRequestInterceptor
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<HttpResponseMessage?> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int DisposeCalls { get; private set; }

        public int DisposeAsyncCalls { get; private set; }

        public async ValueTask<HttpResponseMessage?> InterceptAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            return await Release.Task.WaitAsync(cancellationToken);
        }

        public void Dispose() => DisposeCalls++;

        public ValueTask DisposeAsync()
        {
            DisposeAsyncCalls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ConcurrentInterceptor : IElastiCacheIntegrationsRequestInterceptor
    {
        private readonly TaskCompletionSource _overlap = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        private int _calls;
        private int _maximum;

        public int Calls => _calls;

        public int MaximumConcurrentCalls => _maximum;

        public async ValueTask<HttpResponseMessage?> InterceptAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var active = Interlocked.Increment(ref _active);
            SetMaximum(active);
            if (active > 1)
            {
                _overlap.TrySetResult();
            }

            try
            {
                await _overlap.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                return Response("intercepted");
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void SetMaximum(int active)
        {
            var maximum = Volatile.Read(ref _maximum);
            while (active > maximum)
            {
                var observed = Interlocked.CompareExchange(ref _maximum, active, maximum);
                if (observed == maximum)
                {
                    return;
                }

                maximum = observed;
            }
        }
    }

    private sealed class ThrowingDisposeInterceptor : IElastiCacheIntegrationsRequestInterceptor
    {
        public int DisposeCalls { get; private set; }

        public int DisposeAsyncCalls { get; private set; }

        public ValueTask<HttpResponseMessage?> InterceptAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => ValueTask.FromResult<HttpResponseMessage?>(null);

        public void Dispose()
        {
            DisposeCalls++;
            throw new InvalidOperationException("interceptor dispose failed");
        }

        public ValueTask DisposeAsync()
        {
            DisposeAsyncCalls++;
            return ValueTask.FromException(new InvalidOperationException("interceptor async dispose failed"));
        }
    }

    private sealed class InvalidDynamoDbConfig : AmazonDynamoDBConfig
    {
        public override void Validate() => throw new AmazonClientException("invalid test config");
    }

    private sealed class RecordingOrigin(string responseValue) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public bool Disposed { get; private set; }

        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(Record(request));
        }

        protected override HttpResponseMessage Send(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Record(request);

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        private HttpResponseMessage Record(HttpRequestMessage request)
        {
            Calls++;
            LastRequest = request;
            return Response(responseValue);
        }
    }

    private sealed class StubFactory : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new();
    }
}
