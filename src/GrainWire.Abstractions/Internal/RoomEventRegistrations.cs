namespace GrainWire.Internal;

/// <summary>
/// The room's side of the subscriptions to its events for server code: which process has which number for which topic.
/// It decides who gets an event and what a renewal keeps. It sends nothing, and knows no clock and no limits: the room
/// does that. Not safe for concurrent use, as everything in a room.
/// </summary>
internal sealed class RoomEventRegistrations
{
    private readonly Dictionary<string, Listener> _listeners = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers a subscription. A number that is registered already stays as it is.
    /// </summary>
    /// <param name="request">Who subscribes, and to what.</param>
    public void Add(RoomEventSubscribeRequest request)
    {
        if (!_listeners.TryGetValue(request.Process.Id, out Listener? listener))
        {
            _listeners[request.Process.Id] = listener = new Listener();
        }

        listener.Observer = request.Process.Observer;
        listener.Topics.TryAdd(request.Number, request.Topic);
    }

    /// <summary>
    /// Takes a renewal: refreshes the process's observer and removes what the process has given up. Registers nothing.
    /// </summary>
    /// <param name="request">The subscriptions the process has, and those it waits for.</param>
    /// <returns>The numbers of the request that are not registered.</returns>
    public List<long> Renew(RoomEventRenewRequest request)
    {
        if (!_listeners.TryGetValue(request.Process.Id, out Listener? listener))
        {
            return [.. request.Numbers, .. request.Pending];
        }

        listener.Observer = request.Process.Observer;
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
        if (_listeners.TryGetValue(processId, out Listener? listener) && listener.Topics.Remove(number) && listener.Topics.Count == 0)
        {
            _listeners.Remove(processId);
        }
    }

    /// <summary>
    /// Addresses the events of one operation to the subscriptions that are registered now.
    /// </summary>
    /// <param name="room">The room.</param>
    /// <param name="incarnation">Its incarnation.</param>
    /// <param name="events">The events, in the order in which the room sent them.</param>
    /// <returns>One batch for each process with a subscription to one of the topics.</returns>
    public List<(IRoomEventObserver Observer, RoomEventBatch Batch)> Address(
        RoomAddress room, string incarnation, IReadOnlyList<(string Topic, string Name, byte[]? Data)> events)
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
    /// <param name="room">The room.</param>
    /// <param name="incarnation">Its incarnation.</param>
    /// <param name="end">Why they end.</param>
    /// <returns>The notice for each process, which names the subscriptions it had.</returns>
    public List<(IRoomEventObserver Observer, RoomEventBatch Batch)> EndAll(RoomAddress room, string incarnation, RoomEventsEnd end)
    {
        List<(IRoomEventObserver, RoomEventBatch)> notices =
        [
            .. _listeners.Values.Select(listener => (listener.Observer,
                new RoomEventBatch { Room = room, Incarnation = incarnation, End = end, Ended = [.. listener.Topics.Keys] })),
        ];
        _listeners.Clear();
        return notices;
    }

    /// <summary>A process with at least one subscription to the room.</summary>
    private sealed class Listener
    {
        public IRoomEventObserver Observer = null!;

        // The topic of each registered number.
        public readonly Dictionary<long, string> Topics = [];
    }
}
