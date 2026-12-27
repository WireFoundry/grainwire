namespace GrainWire.Internal;

/// <summary>
/// The process's side of the subscriptions to rooms' events: gives each its number, brings it what is meant for it, and
/// knows which confirmations can be trusted. It calls no room and knows no clock and no limits.
/// </summary>
/// <remarks>
/// A subscription is pending until the room's confirmation has arrived. What arrives before it can mean that the room does
/// not have it, or not any more: then the confirmation is worth nothing, and the process subscribes again with another
/// number. So a subscription that is given to the app was registered after everything the process had heard of the room.
/// </remarks>
/// <param name="serializer">Reads the payloads.</param>
internal sealed class RoomEventReaders(IRoomSerializer serializer)
{
    // Guards the fields below. No subscription is called while it is held: its end comes back here.
    private readonly Lock _lock = new();
    private readonly Dictionary<long, Reader> _readers = [];
    private long _last;

    /// <summary>
    /// Makes a pending subscription. From now on it gets what a batch has for its number, also before it is confirmed.
    /// </summary>
    /// <param name="room">The room.</param>
    /// <param name="incarnation">The room's incarnation.</param>
    /// <param name="topic">The topic.</param>
    /// <returns>Its number, for the request to the room, and the subscription.</returns>
    public (long Number, RoomEventSubscription Subscription) Add(RoomAddress room, string incarnation, string topic)
    {
        lock (_lock)
        {
            long number = ++_last;
            RoomEventSubscription subscription = new(room, incarnation, topic, serializer, _ => Remove(number));
            _readers.Add(number, new Reader(subscription));
            return (number, subscription);
        }
    }

    /// <summary>
    /// Takes the room's confirmation of a pending subscription.
    /// </summary>
    /// <param name="number">Its number.</param>
    /// <returns>
    /// True when the app can have the subscription; it may have ended meanwhile, and then says so. False when the
    /// confirmation is out of date: the subscription is given up, and the process has to subscribe again.
    /// </returns>
    public bool Confirm(long number)
    {
        RoomEventSubscription outdated;
        lock (_lock)
        {
            if (!_readers.TryGetValue(number, out Reader? reader))
            {
                return true;
            }

            if (!reader.Doubtful)
            {
                reader.Confirmed = true;
                return true;
            }

            outdated = reader.Subscription;
        }

        outdated.Finish(RoomEventsEnd.Disposed);
        return false;
    }

    /// <summary>
    /// Makes the renewal of all subscriptions to a room, confirmed and pending, in one step with the highest number.
    /// </summary>
    /// <param name="process">This process.</param>
    /// <param name="room">The room.</param>
    /// <param name="incarnation">The room's incarnation.</param>
    /// <returns>The request.</returns>
    public RoomEventRenewRequest Renewal(RoomEventProcess process, RoomAddress room, string incarnation)
    {
        RoomEventRenewRequest request = new() { Process = process, Incarnation = incarnation };
        lock (_lock)
        {
            request.UpTo = _last;
            foreach ((long number, Reader reader) in _readers)
            {
                if (reader.Subscription.Room == room && reader.Subscription.Incarnation == incarnation)
                {
                    (reader.Confirmed ? request.Numbers : request.Pending).Add(number);
                }
            }
        }

        return request;
    }

    /// <summary>
    /// Takes the room's answer to a renewal.
    /// </summary>
    /// <param name="request">The renewal.</param>
    /// <param name="reply">The answer.</param>
    public void Renewed(RoomEventRenewRequest request, RoomEventRenewReply reply)
    {
        HashSet<long> missing = reply.RoomExists ? [.. reply.Unknown] : [.. request.Numbers, .. request.Pending];

        // Confirmed before the renewal was made, so registered before the room answered it: it was lost.
        End(request.Numbers.Where(missing.Contains), reply.RoomExists ? RoomEventsEnd.Interrupted : RoomEventsEnd.RoomClosed);

        // Pending then. One that was confirmed since may have been registered after the room answered, so the answer says
        // nothing about it. The next renewal lists it as confirmed and finds out.
        Doubt(request.Pending.Where(missing.Contains));
    }

    /// <summary>
    /// Brings the subscriptions a batch names their events, or their end. A number that is not here any more is passed
    /// over, and a subscription the batch does not name gets nothing of it.
    /// </summary>
    /// <param name="batch">What a room sent.</param>
    public void Deliver(RoomEventBatch batch)
    {
        foreach (RoomEventItem item in batch.Items)
        {
            foreach (long number in item.Numbers)
            {
                Find(number)?.Offer(item.Name, item.Data);
            }
        }

        if (batch.End is { } end)
        {
            Doubt(batch.Ended);
            End(batch.Ended, end);
        }
    }

    /// <summary>Marks those that are still pending: their confirmation is worth nothing.</summary>
    private void Doubt(IEnumerable<long> numbers)
    {
        lock (_lock)
        {
            foreach (long number in numbers)
            {
                if (_readers.TryGetValue(number, out Reader? reader) && !reader.Confirmed)
                {
                    reader.Doubtful = true;
                }
            }
        }
    }

    /// <summary>Ends those that are confirmed.</summary>
    private void End(IEnumerable<long> numbers, RoomEventsEnd end)
    {
        List<RoomEventSubscription> ending = [];
        lock (_lock)
        {
            foreach (long number in numbers)
            {
                if (_readers.TryGetValue(number, out Reader? reader) && reader.Confirmed)
                {
                    ending.Add(reader.Subscription);
                }
            }
        }

        foreach (RoomEventSubscription subscription in ending)
        {
            subscription.Finish(end);
        }
    }

    private RoomEventSubscription? Find(long number)
    {
        lock (_lock)
        {
            return _readers.TryGetValue(number, out Reader? reader) ? reader.Subscription : null;
        }
    }

    private void Remove(long number)
    {
        lock (_lock)
        {
            _readers.Remove(number);
        }
    }

    /// <summary>A subscription that has not ended.</summary>
    private sealed class Reader(RoomEventSubscription subscription)
    {
        public readonly RoomEventSubscription Subscription = subscription;

        // The room's confirmation has arrived, and nothing before it said otherwise.
        public bool Confirmed;

        // Something arrived while it was pending that says that the room does not have it, or did not when it answered.
        public bool Doubtful;
    }
}
