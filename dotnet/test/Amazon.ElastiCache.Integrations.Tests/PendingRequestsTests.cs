// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations.Tests;

public class PendingRequestsTests
{
    [Fact]
    public async Task DuplicateDeferredIdPreservesBothPendingSlots()
    {
        var pending = new PendingRequests(2);
        var first = Assert.IsType<PendingSlot>(pending.TryAdd(deferrable: true));
        Assert.True(pending.TryDefer("request-42"));
        var second = Assert.IsType<PendingSlot>(pending.TryAdd(deferrable: true));

        var error = Assert.Throws<ElastiCacheIntegrationsProtocolException>(() => pending.TryDefer("request-42"));
        Assert.Equal("Duplicate deferred request id 'request-42'.", error.Message);

        Assert.True(pending.TryResolveDeferred("request-42", new RespInteger(1)));
        pending.ResolveHead(new RespInteger(2));
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(new RespInteger(1), await first.Reply.WaitAsync(token));
        Assert.Equal(new RespInteger(2), await second.Reply.WaitAsync(token));
    }

    [Fact]
    public async Task AbandoningADeferredRequestFreesItsSlot()
    {
        var pending = new PendingRequests(1);
        var slot = Assert.IsType<PendingSlot>(pending.TryAdd(deferrable: true));
        Assert.True(pending.TryDefer("request-42"));

        pending.Abandon(slot);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slot.Reply.WaitAsync(TestContext.Current.CancellationToken));
        Assert.False(pending.TryResolveDeferred("request-42", new RespInteger(1)));
        Assert.IsType<PendingSlot>(pending.TryAdd(deferrable: true));
    }

    [Fact]
    public void ResolveHeadRejectsAnUnsolicitedReply()
    {
        var pending = new PendingRequests(1);

        Assert.Throws<ElastiCacheIntegrationsProtocolException>(() => pending.ResolveHead(new RespInteger(1)));
    }

    [Fact]
    public async Task TryAddAfterFailAllReturnsAFailedSlot()
    {
        var pending = new PendingRequests(1);
        var cause = new IOException("Connection closed.");
        pending.FailAll("Connection lost.", cause);

        var slot = Assert.IsType<PendingSlot>(pending.TryAdd(deferrable: true));
        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionLostException>(
            () => slot.Reply.WaitAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Connection lost.", error.Message);
        Assert.Same(cause, error.InnerException);
    }
}
