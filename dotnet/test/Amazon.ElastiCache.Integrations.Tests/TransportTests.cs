// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Sockets;

namespace Amazon.ElastiCache.Integrations.Tests;

public class TransportTests
{
    [Fact(Timeout = 15000)]
    public async Task StalledTlsHandshakeReportsConnectTimeout()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = Options(listener, connectTimeoutMs: 250);

        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionException>(
            () => Transport.ConnectAsync(options, TestContext.Current.CancellationToken));

        Assert.Equal($"Timed out connecting to {options.Endpoint}.", error.Message);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
    }

    [Fact(Timeout = 15000)]
    public async Task CallerCancellationDuringTlsHandshakeRemainsCancellation()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = Options(listener, connectTimeoutMs: 30000);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var connect = Transport.ConnectAsync(options, caller.Token);
        using var peer = await listener.AcceptTcpClientAsync(caller.Token);
        Assert.Equal(1, await peer.GetStream().ReadAsync(new byte[1], caller.Token));

        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
    }

    private static ElastiCacheIntegrationsClientOptions Options(TcpListener listener, int connectTimeoutMs) => new()
    {
        Endpoint = ((IPEndPoint)listener.LocalEndpoint).ToString(),
        CacheName = "cache",
        Region = "us-east-1",
        ConnectTimeoutMs = connectTimeoutMs,
    };
}
