// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations.Tests;

public sealed class RefresherTests
{
    private static readonly Func<TimeSpan> Soon = () => TimeSpan.FromMilliseconds(1);

    [Theory(Timeout = 5000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndsWithoutAFailureWhenStoppingFailsTheRefreshInProgress(bool canceled)
    {
        using var stop = new CancellationTokenSource();
        var refreshes = 0;
        var failures = new List<long>();

        await Refresher.RunAsync(Soon, token =>
        {
            refreshes++;
            stop.Cancel();
            return canceled ? Task.FromCanceled(token) : Task.FromException(new ObjectDisposedException("connection"));
        }, jitter: 0, stop.Token, onFailure: (_, count) => failures.Add(count))
            .WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, refreshes);
        Assert.Empty(failures);
    }

    [Fact(Timeout = 5000)]
    public async Task CountsAnyOtherFailureUntilARefreshSucceeds()
    {
        using var stop = new CancellationTokenSource();
        var outcomes = new Queue<Func<Task>>([
            () => Task.FromException(new InvalidOperationException("A failure.")),
            // A cancellation that does not come from stop is a failure too.
            () => Task.FromCanceled(new CancellationToken(canceled: true)),
            () => Task.CompletedTask,
            () => Task.FromException(new TimeoutException("Another failure.")),
        ]);
        var failures = new List<(Type, long)>();
        var backoffs = new List<long>();

        await Refresher.RunAsync(Soon, _ =>
        {
            if (outcomes.TryDequeue(out var outcome))
            {
                return outcome();
            }

            stop.Cancel();
            return Task.CompletedTask;
        }, jitter: 0, stop.Token,
            failureDelay: count =>
            {
                backoffs.Add(count);
                return TimeSpan.FromMilliseconds(1);
            },
            onFailure: (error, count) => failures.Add((error.GetType(), count)))
            .WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [(typeof(InvalidOperationException), 1L), (typeof(TaskCanceledException), 2L), (typeof(TimeoutException), 1L)],
            failures);
        Assert.Equal([1L, 2L, 1L], backoffs);
    }
}
