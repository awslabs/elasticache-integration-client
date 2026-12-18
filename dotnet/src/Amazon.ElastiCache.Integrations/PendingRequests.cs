// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations;

/// <summary>One command waiting for its reply.</summary>
internal sealed class PendingSlot
{
    private readonly TaskCompletionSource<RespValue> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PendingSlot(bool deferrable) => Deferrable = deferrable;

    /// <summary>A <c>+id</c> reply moves this slot to the deferred map.</summary>
    public bool Deferrable { get; }

    public Task<RespValue> Reply => _reply.Task;

    // Accessed under the owning queue's lock.
    internal string? RequestId { get; set; }

    internal void Resolve(RespValue value) => _reply.TrySetResult(value);

    /// <summary>Ends the wait for a slot whose caller stopped waiting. The slot can stay in the FIFO.</summary>
    internal void Cancel() => _reply.TrySetCanceled();

    /// <summary>Fails the slot and observes the fault if its caller has already stopped waiting.</summary>
    internal void Fail(Exception error)
    {
        if (_reply.TrySetException(error))
        {
            _ = _reply.Task.Exception;
        }
    }
}

/// <summary>
/// The commands waiting for replies: a FIFO in wire order, and a map of the requests the cache
/// deferred with <c>+id</c>. Thread safe.
/// </summary>
internal sealed class PendingRequests(int maxPending)
{
    private readonly object _lock = new();
    private readonly Queue<PendingSlot> _fifo = new();
    private readonly Dictionary<string, PendingSlot> _deferred = new(StringComparer.Ordinal);
    private (string Message, Exception? Cause)? _failure;

    /// <summary>
    /// Adds a slot at the FIFO tail. Null when <c>maxPending</c> slots are in use. After
    /// <see cref="FailAll"/> the slot is returned already failed.
    /// </summary>
    public PendingSlot? TryAdd(bool deferrable)
    {
        var slot = new PendingSlot(deferrable);
        lock (_lock)
        {
            if (_failure is { } failure)
            {
                slot.Fail(new ElastiCacheIntegrationsConnectionLostException(failure.Message, failure.Cause));
                return slot;
            }

            if (_fifo.Count + _deferred.Count >= maxPending)
            {
                return null;
            }

            _fifo.Enqueue(slot);
            return slot;
        }
    }

    /// <summary>Gives an in-band reply to the oldest command.</summary>
    /// <exception cref="ElastiCacheIntegrationsProtocolException">Nothing is pending.</exception>
    public void ResolveHead(RespValue value)
    {
        PendingSlot? slot;
        lock (_lock)
        {
            if (!_fifo.TryDequeue(out slot))
            {
                throw new ElastiCacheIntegrationsProtocolException("Reply with no request pending.");
            }

            slot.Resolve(value);
        }
    }

    /// <summary>
    /// Moves the oldest command to the deferred map under <paramref name="requestId"/>. False when
    /// that command cannot be deferred.
    /// </summary>
    /// <exception cref="ElastiCacheIntegrationsProtocolException">Nothing is pending, or the id is already in use.</exception>
    public bool TryDefer(string requestId)
    {
        lock (_lock)
        {
            if (!_fifo.TryPeek(out var head))
            {
                throw new ElastiCacheIntegrationsProtocolException("Deferred reply with no request pending.");
            }

            if (!head.Deferrable)
            {
                return false;
            }

            if (_deferred.ContainsKey(requestId))
            {
                throw new ElastiCacheIntegrationsProtocolException($"Duplicate deferred request id '{requestId}'.");
            }

            _fifo.Dequeue();
            if (head.Reply.IsCompleted)
            {
                // Its caller stopped waiting, so the push for this id is discarded.
                return true;
            }

            head.RequestId = requestId;
            _deferred.Add(requestId, head);

            return true;
        }
    }

    /// <summary>Resolves a deferred request. False for a late response to an abandoned request.</summary>
    public bool TryResolveDeferred(string requestId, RespValue value)
    {
        lock (_lock)
        {
            if (!_deferred.Remove(requestId, out var slot))
            {
                return false;
            }

            slot.Resolve(value);
            return true;
        }
    }

    /// <summary>Releases a request once a server-assigned id makes its late reply safe to ignore.</summary>
    public bool TryAbandonDeferred(PendingSlot slot)
    {
        lock (_lock)
        {
            if (slot.RequestId is not { } id || !_deferred.TryGetValue(id, out var active) || !ReferenceEquals(slot, active))
            {
                return false;
            }

            _deferred.Remove(id);
            return true;
        }
    }

    /// <summary>
    /// Stops waiting for a sent command whose caller cancelled. A deferred command is released now
    /// and its late push is discarded. A command still waiting in band keeps its FIFO place until
    /// its reply is read and discarded, so later replies still reach their own commands.
    /// </summary>
    public void Abandon(PendingSlot slot)
    {
        lock (_lock)
        {
            if (slot.RequestId is { } id && _deferred.TryGetValue(id, out var active) && ReferenceEquals(slot, active))
            {
                _deferred.Remove(id);
            }

            slot.Cancel();
        }
    }

    /// <summary>Fails every pending slot, and every later <see cref="TryAdd"/>.</summary>
    public void FailAll(string message, Exception? cause)
    {
        List<PendingSlot> slots;
        lock (_lock)
        {
            _failure ??= (message, cause);
            slots = [.. _fifo, .. _deferred.Values];
            _fifo.Clear();
            _deferred.Clear();
        }

        foreach (var slot in slots)
        {
            slot.Fail(new ElastiCacheIntegrationsConnectionLostException(message, cause));
        }
    }
}
