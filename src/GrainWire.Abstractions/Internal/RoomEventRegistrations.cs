namespace GrainWire.Internal;

/// <summary>
/// The room's side of the subscriptions to its events for server code: which process has which number for which topic.
/// It decides who gets an event, what a renewal keeps and whose lease has run out. It sends nothing: the room does that. Not
/// safe for concurrent use, as everything in a room.
/// </summary>
/// <param name="room">The room.</param>
/// <param name="incarnation">
/// The incarnation all of them are for. Kept here, since the room's record can be another one by the time they end.
/// </param>
/// <param name="time">The room's clock.</param>
internal sealed class RoomEventRegistrations(RoomAddress room, string incarnation, TimeProvider time)
{
    /// <summary>The most processes that listen to one room.</summary>
    internal const int MaxProcesses = 64;

    /// <summary>The most subscriptions to one room.</summary>
    internal const int MaxSubscriptions = 4_096;

    // What an app sets as RoomOptions.LeaseTimeout comes unchecked. Outside these bounds a process would renew without a
    // pause, or wait longer than a timer can.
    private static readonly TimeSpan s_shortestLease = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan s_longestLease = TimeSpan.FromDays(1);

    private readonly Dictionary<string, Listener> _listeners = new(StringComparer.Ordinal);

    /// <summary>The incarnation of the room the subscriptions are for.</summary>
    public string Incarnation => incarnation;

    /// <summary>How many processes listen.</summary>
    public int Processes => _listeners.Count;

    /// <summary>How many subscriptions they have together.</summary>
    public int Subscriptions { get; private set; }

    /// <summary>What the room has counted of them in the silo's totals. For the room alone.</summary>
    public (int Processes, int Subscriptions) Counted { get; set; }

    /// <summary>
    /// How long a room keeps the subscriptions of a process it does not hear from. The room both keeps to it and tells it to
    /// the process, so that the two never count with different ones.
    /// </summary>
    /// <param name="leaseTimeout">The room type's <see cref="RoomOptions.LeaseTimeout"/>.</param>
    /// <returns>That, but at least 250 ms and at most a day.</returns>
    public static TimeSpan LeaseFor(TimeSpan leaseTimeout) =>
        leaseTimeout < s_shortestLease ? s_shortestLease : leaseTimeout > s_longestLease ? s_longestLease : leaseTimeout;

    /// <summary>
    /// Registers a subscription, removes what its process has given up below it, and renews the lease of the process. A
    /// number that is registered already stays as it is.
    /// </summary>
    /// <param name="request">Who subscribes, and to what.</param>
    /// <returns>False when the room has as many processes or subscriptions as it takes: nothing is registered then.</returns>
    public bool TryAdd(RoomEventSubscribeRequest request)
    {
        RemoveGivenUp(request);
        bool known = _listeners.TryGetValue(request.Process.Id, out Listener? listener);
        if (listener?.Topics.ContainsKey(request.Number) != true)
        {
            if (Subscriptions >= MaxSubscriptions || (!known && _listeners.Count >= MaxProcesses))
            {
                return false;
            }

            _listeners[request.Process.Id] = listener ??= new Listener();
            listener.Topics.Add(request.Number, request.Topic);
            Subscriptions++;
        }

        Heard(listener, request.Process);
        return true;
    }

    /// <summary>
    /// Takes a renewal: renews the process's lease, refreshes its observer and removes what it has given up. Registers
    /// nothing.
    /// </summary>
    /// <param name="request">The subscriptions the process has, and those it waits for.</param>
    /// <returns>The numbers of the request that are not registered.</returns>
    public List<long> Renew(RoomEventRenewRequest request)
    {
        if (!_listeners.TryGetValue(request.Process.Id, out Listener? listener))
        {
            return [.. request.Numbers, .. request.Pending];
        }

        Heard(listener, request.Process);
        HashSet<long> kept = [.. request.Numbers, .. request.Pending];
        foreach (long number in listener.Topics.Keys.Where(number => number <= request.UpTo && !kept.Contains(number)).ToList())
        {
            Remove(request.Process.Id, number);
        }

        return [.. kept.Where(number => !listener.Topics.ContainsKey(number))];
    }

    /// <summary>
    /// Removes one subscription, if it is registered.
    /// </summary>
    /// <param name="processId">The process that had it.</param>
    /// <param name="number">Its number.</param>
    public void Remove(string processId, long number)
    {
        if (!_listeners.TryGetValue(processId, out Listener? listener) || !listener.Topics.Remove(number))
        {
            return;
        }

        Subscriptions--;
        if (listener.Topics.Count == 0)
        {
            _listeners.Remove(processId);
        }
    }

    /// <summary>
    /// Forgets the processes that have not been heard from for longer than the lease. They are not told: one that is still
    /// there learns it with its next renewal.
    /// </summary>
    /// <param name="lease">The lease, from <see cref="LeaseFor"/>.</param>
    public void DropExpired(TimeSpan lease)
    {
        foreach ((string processId, Listener listener) in _listeners.Where(entry => time.GetElapsedTime(entry.Value.HeardAt) > lease).ToList())
        {
            Subscriptions -= listener.Topics.Count;
            _listeners.Remove(processId);
        }
    }

    /// <summary>
    /// Addresses the events of one operation to the subscriptions that are registered now.
    /// </summary>
    /// <param name="events">The events, in the order in which the room sent them.</param>
    /// <returns>One batch for each process with a subscription to one of the topics.</returns>
    public List<(IRoomEventObserver Observer, RoomEventBatch Batch)> Address(
        IReadOnlyList<(string Topic, string Name, byte[]? Data)> events)
    {
        List<(IRoomEventObserver, RoomEventBatch)> batches = [];
        foreach (Listener listener in _listeners.Values)
        {
            ILookup<string, long> numbers = listener.Topics.ToLookup(entry => entry.Value, entry => entry.Key, StringComparer.Ordinal);
            List<RoomEventItem> items =
            [
                .. events.Where(sent => numbers.Contains(sent.Topic))
                    .Select(sent => new RoomEventItem { Numbers = [.. numbers[sent.Topic]], Name = sent.Name, Data = sent.Data }),
            ];
            if (items.Count > 0)
            {
                batches.Add((listener.Observer, new RoomEventBatch { Room = room, Incarnation = incarnation, Items = items }));
            }
        }

        return batches;
    }

    /// <summary>
    /// Removes every subscription, because the room closes or is deactivated.
    /// </summary>
    /// <param name="end">Why they end.</param>
    /// <returns>The notice for each process, which names the subscriptions it had.</returns>
    public List<(IRoomEventObserver Observer, RoomEventBatch Batch)> EndAll(RoomEventsEnd end)
    {
        List<(IRoomEventObserver, RoomEventBatch)> notices =
        [
            .. _listeners.Values.Select(listener => (listener.Observer,
                new RoomEventBatch { Room = room, Incarnation = incarnation, End = end, Ended = [.. listener.Topics.Keys] })),
        ];
        _listeners.Clear();
        Subscriptions = 0;
        return notices;
    }

    private void RemoveGivenUp(RoomEventSubscribeRequest request)
    {
        if (_listeners.TryGetValue(request.Process.Id, out Listener? listener))
        {
            foreach (long number in listener.Topics.Keys.Where(number => number < request.Lowest).ToList())
            {
                Remove(request.Process.Id, number);
            }
        }
    }

    private void Heard(Listener listener, RoomEventProcess process)
    {
        listener.Observer = process.Observer;
        listener.HeardAt = time.GetTimestamp();
    }

    /// <summary>A process with at least one subscription to the room.</summary>
    private sealed class Listener
    {
        public IRoomEventObserver Observer = null!;

        // When the process last subscribed or renewed, as a timestamp of the clock: a change of the time of day neither
        // ends a lease nor makes it longer.
        public long HeardAt;

        // The topic of each registered number.
        public readonly Dictionary<long, string> Topics = [];
    }
}
