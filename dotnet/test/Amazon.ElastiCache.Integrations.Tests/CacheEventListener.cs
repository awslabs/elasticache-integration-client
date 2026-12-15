// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Tracing;
using System.Threading.Channels;

namespace Amazon.ElastiCache.Integrations.Tests;

internal sealed class CacheEventListener(int eventId) : EventListener
{
    public Channel<EventWrittenEventArgs> Events { get; } = Channel.CreateUnbounded<EventWrittenEventArgs>();

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "Amazon-ElastiCache-Integrations")
        {
            EnableEvents(eventSource, EventLevel.Warning);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventId == eventId)
        {
            Events.Writer.TryWrite(eventData);
        }
    }
}
