// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Tracing;
using System.Threading.Channels;

namespace Amazon.ElastiCache.Integrations.Tests;

internal sealed class CacheEventListener(params int[] eventIds) : EventListener
{
    public Channel<EventWrittenEventArgs> Events { get; } = Channel.CreateUnbounded<EventWrittenEventArgs>();

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "Amazon-ElastiCache-Integrations")
        {
            EnableEvents(eventSource, EventLevel.Informational);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (Array.IndexOf(eventIds, eventData.EventId) >= 0)
        {
            Events.Writer.TryWrite(eventData);
        }
    }
}
