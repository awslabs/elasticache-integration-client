// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations;

/// <summary>Runs a maintenance callback at jittered intervals until canceled.</summary>
internal static class Refresher
{
    public static async Task RunAsync(Func<TimeSpan> interval, Func<CancellationToken, Task> refresh,
        double jitter, CancellationToken stop, Func<int, TimeSpan>? failureDelay = null)
    {
        var failures = 0;
        try
        {
            while (true)
            {
                var delay = failures > 0 && failureDelay is not null
                    ? failureDelay(failures)
                    : JitteredDelay(interval(), jitter);
                await Task.Delay(delay, stop).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                try
                {
                    await refresh(stop).ConfigureAwait(false);
                    failures = 0;
                }
                catch (ElastiCacheIntegrationsException)
                {
                    failures = Math.Min(failures + 1, 32);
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
