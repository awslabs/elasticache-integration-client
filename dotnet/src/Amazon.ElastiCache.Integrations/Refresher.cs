// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations;

/// <summary>Runs a maintenance callback at jittered intervals until canceled.</summary>
internal static class Refresher
{
    /// <summary>
    /// Runs <paramref name="refresh"/> until <paramref name="stop"/> is canceled. Any other exception
    /// counts as a failure, so the loop lasts as long as the session, as in the Java client.
    /// <paramref name="onFailure"/> receives each failure and the number of consecutive failures.
    /// </summary>
    public static async Task RunAsync(Func<TimeSpan> interval, Func<CancellationToken, Task> refresh,
        double jitter, CancellationToken stop, Func<int, TimeSpan>? failureDelay = null,
        Action<Exception, long>? onFailure = null)
    {
        long failures = 0;
        try
        {
            while (true)
            {
                var delay = failures > 0 && failureDelay is not null
                    ? failureDelay((int)Math.Min(failures, 32))
                    : JitteredDelay(interval(), jitter);
                await Task.Delay(delay, stop).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                try
                {
                    await refresh(stop).ConfigureAwait(false);
                    failures = 0;
                }
                catch (Exception error) when (error is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    if (stop.IsCancellationRequested)
                    {
                        // Closing the session can fail the refresh in progress.
                        break;
                    }

                    failures++;
                    onFailure?.Invoke(error, failures);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private static TimeSpan JitteredDelay(TimeSpan interval, double jitter)
    {
        var milliseconds = interval.TotalMilliseconds * (1 + jitter * (2 * Random.Shared.NextDouble() - 1));
        return TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 1, int.MaxValue));
    }
}
