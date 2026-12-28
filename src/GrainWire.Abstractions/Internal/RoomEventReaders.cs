namespace GrainWire.Internal;

/// <summary>
/// The process's side of the subscriptions to rooms' events: gives each its number, brings it what is meant for it, and
/// knows which confirmations can be trusted. It calls no room and knows no clock: the times are timestamps of the caller's.
/// </summary>
/// <remarks>
/// A subscription is pending until the room's confirmation has arrived. What arrives before it can mean that the room does
/// not have it, or not any more: then the confirmation is worth nothing, and the process subscribes again with another
/// number. So a subscription that is given to the app was registered after everything the process had heard of the room.
/// </remarks>
/// <param name="serializer">Reads the payloads.</param>
/// <param name="ended">
/// Called once for each subscription, when it has ended and is not here any more, with its number and whether the room had
/// confirmed it. It must not block or throw.
/// </param>
internal sealed class RoomEventReaders(IRoomSerializer serializer, Action<RoomEventSubscription, long, bool>? ended = null)
{
    private readonly WaitingPayloads _waiting = new();

    // Guards the fields below. No subscription is called while it is held: its end comes back here.
    private readonly Lock _lock = new();

    // The subscriptions that have not ended, by room and incarnation and then by number. A room without one has no entry.
    private readonly Dictionary<(RoomAddress Room, string Incarnation), SortedDictionary<long, Reader>> _rooms = [];
    private int _count;
    private long _last;

    /// <summary>How many subscriptions have not ended, those that wait for their confirmation included.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _count;
            }
        }
    }

    /// <summary>The subscriptions that have not ended, those that wait for their confirmation included.</summary>
    public List<RoomEventSubscription> All
    {
        get
        {
            lock (_lock)
            {
                return [.. _rooms.Values.SelectMany(readers => readers.Values).Select(reader => reader.Subscription)];
            }
        }
    }

    /// <summary>How many confirmed subscriptions there are to rooms of each type that has one.</summary>
    public Dictionary<string, int> ConfirmedByRoomType
    {
        get
        {
            Dictionary<string, int> confirmed = new(StringComparer.Ordinal);
            lock (_lock)
            {
                foreach (((RoomAddress room, _), SortedDictionary<long, Reader> readers) in _rooms)
                {
                    int count = readers.Values.Count(reader => reader.Confirmed);
                    if (count > 0)
                    {
                        confirmed[room.Type] = confirmed.GetValueOrDefault(room.Type) + count;
                    }
                }
            }

            return confirmed;
        }
    }

    /// <summary>Whether there is a subscription to an incarnation of a room that has not ended.</summary>
    /// <param name="room">The room.</param>
    /// <param name="incarnation">The room's incarnation.</param>
    /// <returns>True when there is one, confirmed or not.</returns>
    public bool Has(RoomAddress room, string incarnation)
    {
        lock (_lock)
        {
            return _rooms.ContainsKey((room, incarnation));
        }
    }

    /// <summary>
    /// Makes a pending subscription. From now on it gets what a batch has for its number, also before it is confirmed.
    /// </summary>
    /// <param name="room">The room.</param>
    /// <param name="incarnation">The room's incarnation.</param>
    /// <param name="topic">The topic.</param>
    /// <param name="askedAt">When the room is asked for it, which is now.</param>
    /// <returns>Its number, for the request to the room, and the subscription.</returns>
    public (long Number, RoomEventSubscription Subscription) Add(RoomAddress room, string incarnation, string topic, long askedAt)
    {
        lock (_lock)
        {
            long number = ++_last;
            RoomEventSubscription subscription = new(room, incarnation, topic, serializer, _waiting, it => Remove(it, number));
            if (!_rooms.TryGetValue((room, incarnation), out SortedDictionary<long, Reader>? readers))
            {
                _rooms[(room, incarnation)] = readers = [];
            }

            readers.Add(number, new Reader(subscription) { KnownFrom = askedAt });
            _count++;
            return (number, subscription);
        }
    }

    /// <summary>
    /// The lowest number of a subscription to an incarnation of a room that has not ended. Lower ones never come back, so
    /// a request that names it can arrive however late.
    /// </summary>
    /// <param name="room">The room.</param>
    /// <param name="incarnation">The room's incarnation.</param>
    /// <returns>The number, or null when there is none.</returns>
    public long? Lowest(RoomAddress room, string incarnation)
    {
        lock (_lock)
        {
            return _rooms.TryGetValue((room, incarnation), out SortedDictionary<long, Reader>? readers) ? readers.Keys.First() : null;
        }
    }

    /// <summary>
    /// When the request was made that the room has answered for the subscription it has answered for the longest time ago,
    /// those that wait for their confirmation included.
    /// </summary>
    /// <param name="room">The room.</param>
    /// <param name="incarnation">The room's incarnation.</param>
    /// <returns>The time, or null when there is no subscription, or only some whose confirmation is worth nothing.</returns>
    public long? OldestKnownFrom(RoomAddress room, string incarnation)
    {
        lock (_lock)
        {
            return _rooms.TryGetValue((room, incarnation), out SortedDictionary<long, Reader>? readers)
                ? readers.Values.Where(reader => !reader.Doubtful).Min(reader => (long?)reader.KnownFrom)
                : null;
        }
    }

    /// <summary>
    /// Takes the room's confirmation of a pending subscription.
    /// </summary>
    /// <param name="subscription">The subscription.</param>
    /// <param name="number">Its number.</param>
    /// <returns>
    /// True when the app can have the subscription; it may have ended meanwhile, and then says so. False when the
    /// confirmation is out of date: the subscription is given up, and the process has to subscribe again.
    /// </returns>
    public bool Confirm(RoomEventSubscription subscription, long number)
    {
        lock (_lock)
        {
            if (Reading(subscription.Room, subscription.Incarnation, number) is not { } reader)
            {
                return true;
            }

            if (!reader.Doubtful)
            {
                reader.Confirmed = true;
                return true;
            }
        }

        subscription.Finish(RoomEventsEnd.Disposed);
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
            if (_rooms.TryGetValue((room, incarnation), out SortedDictionary<long, Reader>? readers))
            {
                foreach ((long number, Reader reader) in readers)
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
    /// <param name="room">The room.</param>
    /// <param name="request">The renewal.</param>
    /// <param name="reply">The answer.</param>
    /// <param name="askedAt">When the renewal was made: the room had its subscriptions no earlier than that.</param>
    public void Renewed(RoomAddress room, RoomEventRenewRequest request, RoomEventRenewReply reply, long askedAt)
    {
        HashSet<long> missing = reply.RoomExists ? [.. reply.Unknown] : [.. request.Numbers, .. request.Pending];
        lock (_lock)
        {
            foreach (long number in request.Numbers.Concat(request.Pending).Where(number => !missing.Contains(number)))
            {
                if (Reading(room, request.Incarnation, number) is { } reader)
                {
                    reader.KnownFrom = Math.Max(reader.KnownFrom, askedAt);
                }
            }
        }

        // Confirmed before the renewal was made, so registered before the room answered it: it was lost.
        End(room, request.Incarnation, request.Numbers.Where(missing.Contains), reply.RoomExists ? RoomEventsEnd.Interrupted : RoomEventsEnd.RoomClosed);

        // Pending then. One that was confirmed since may have been registered after the room answered, so the answer says
        // nothing about it. The next renewal lists it as confirmed and finds out.
        Doubt(room, request.Incarnation, request.Pending.Where(missing.Contains));
    }

    /// <summary>
    /// Gives up the subscriptions the room is not known to have any more, because it has not answered for them for a whole
    /// lease: the confirmed ones are to end, and the confirmation of a pending one does not count when it comes. That the
    /// room has answered for others says nothing about them: it can have started again before.
    /// </summary>
    /// <param name="room">The room.</param>
    /// <param name="incarnation">The room's incarnation.</param>
    /// <param name="expired">Whether a whole lease has passed since a time.</param>
    /// <returns>The confirmed ones, for the caller to end once it holds no lock.</returns>
    public List<RoomEventSubscription> Lose(RoomAddress room, string incarnation, Func<long, bool> expired)
    {
        List<RoomEventSubscription> confirmed = [];
        lock (_lock)
        {
            if (_rooms.TryGetValue((room, incarnation), out SortedDictionary<long, Reader>? readers))
            {
                foreach (Reader reader in readers.Values.Where(reader => expired(reader.KnownFrom)))
                {
                    if (reader.Confirmed)
                    {
                        confirmed.Add(reader.Subscription);
                    }
                    else
                    {
                        reader.Doubtful = true;
                    }
                }
            }
        }

        return confirmed;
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
                Find(batch.Room, batch.Incarnation, number)?.Offer(item.Name, item.Data);
            }
        }

        if (batch.End is { } end)
        {
            Doubt(batch.Room, batch.Incarnation, batch.Ended);
            End(batch.Room, batch.Incarnation, batch.Ended, end);
        }
    }

    /// <summary>
    /// Marks those that are still pending: their confirmation is worth nothing.
    /// </summary>
    /// <param name="room">The room.</param>
    /// <param name="incarnation">The room's incarnation.</param>
    /// <param name="numbers">Their numbers. One that is confirmed or not here is passed over.</param>
    public void Doubt(RoomAddress room, string incarnation, IEnumerable<long> numbers)
    {
        lock (_lock)
        {
            foreach (long number in numbers)
            {
                if (Reading(room, incarnation, number) is { Confirmed: false } reader)
                {
                    reader.Doubtful = true;
                }
            }
        }
    }

    /// <summary>Ends those that are confirmed.</summary>
    private void End(RoomAddress room, string incarnation, IEnumerable<long> numbers, RoomEventsEnd end)
    {
        List<RoomEventSubscription> ending = [];
        lock (_lock)
        {
            foreach (long number in numbers)
            {
                if (Reading(room, incarnation, number) is { Confirmed: true } reader)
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

    private RoomEventSubscription? Find(RoomAddress room, string incarnation, long number)
    {
        lock (_lock)
        {
            return Reading(room, incarnation, number)?.Subscription;
        }
    }

    // Called with the lock held.
    private Reader? Reading(RoomAddress room, string incarnation, long number) =>
        _rooms.TryGetValue((room, incarnation), out SortedDictionary<long, Reader>? readers) ? readers.GetValueOrDefault(number) : null;

    private void Remove(RoomEventSubscription subscription, long number)
    {
        Reader? reader;
        lock (_lock)
        {
            (RoomAddress, string) key = (subscription.Room, subscription.Incarnation);
            if (!_rooms.TryGetValue(key, out SortedDictionary<long, Reader>? readers) || !readers.Remove(number, out reader))
            {
                return;
            }

            _count--;
            if (readers.Count == 0)
            {
                _rooms.Remove(key);
            }
        }

        ended?.Invoke(subscription, number, reader.Confirmed);
    }

    /// <summary>A subscription that has not ended.</summary>
    private sealed class Reader(RoomEventSubscription subscription)
    {
        public readonly RoomEventSubscription Subscription = subscription;

        // When the last request was made whose answer says that the room has it. For a pending one that is the request to
        // register it, as if it had been answered.
        public long KnownFrom;

        // The room's confirmation has arrived, and nothing before it said otherwise.
        public bool Confirmed;

        // Something arrived while it was pending that says that the room does not have it, or did not when it answered.
        public bool Doubtful;
    }
}
