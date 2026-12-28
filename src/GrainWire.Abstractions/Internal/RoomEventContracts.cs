using Orleans.Concurrency;

namespace GrainWire.Internal;

// What a room and the processes that listen to its events for server code send each other. The design is
// docs/specs/2026-12-27-room-events-for-server-code-amendment-design.md.

/// <summary>
/// The side of a room that server code subscribes to. A grain interface of its own rather than more methods on
/// <see cref="Protocol.IRoomGrain"/>, which gateways and commands use, so that nothing changes for those.
/// </summary>
internal interface IRoomEventGrain : IGrainWithStringKey
{
    /// <summary>
    /// Registers a subscription. The answer is the confirmation that it is ready. A room that does not exist is not
    /// created, and one of another incarnation registers nothing. A process asks once with each number, so that a request
    /// never takes back without a word what the room has lost.
    /// </summary>
    /// <param name="request">Who subscribes, and to what.</param>
    /// <returns>Whether the subscription is registered, and for how long without a renewal.</returns>
    Task<RoomEventSubscribeReply> SubscribeEvents(RoomEventSubscribeRequest request);

    /// <summary>
    /// Renews the lease of a process on all its subscriptions to the room, and refreshes its observer. It registers
    /// nothing: a confirmed subscription the room does not know has missed events, and its process has to hear that.
    /// </summary>
    /// <param name="request">The subscriptions the process has, and those it waits for.</param>
    /// <returns>Which of them the room does not have.</returns>
    Task<RoomEventRenewReply> RenewEvents(RoomEventRenewRequest request);

    /// <summary>
    /// Removes one subscription. One the room does not have is ignored.
    /// </summary>
    /// <param name="request">Which one.</param>
    /// <returns>A task that completes when the call is handed over.</returns>
    [OneWay]
    Task UnsubscribeEvents(RoomEventUnsubscribeRequest request);
}

/// <summary>
/// Implemented once by each process that listens to rooms. It gets nothing that a gateway gets, and a gateway nothing
/// of this.
/// </summary>
internal interface IRoomEventObserver : IGrainObserver
{
    /// <summary>
    /// Brings what one operation of a room sent to the topics this process listens to. It hands the events on and
    /// returns: it never waits for a reader.
    /// </summary>
    /// <param name="batch">The events, or the end of the process's subscriptions to the room.</param>
    /// <returns>A task that completes when the batch is handed over.</returns>
    [OneWay]
    Task Deliver(RoomEventBatch batch);
}

/// <summary>A process as a room sees it: its id, new at each start, and the observer the room sends to.</summary>
[GenerateSerializer]
internal sealed class RoomEventProcess
{
    /// <summary>The process's id.</summary>
    [Id(0)] public string Id { get; set; } = "";

    /// <summary>Where the room sends the events.</summary>
    [Id(1)] public IRoomEventObserver Observer { get; set; } = null!;
}

/// <summary>A request to register one subscription.</summary>
[GenerateSerializer]
internal sealed class RoomEventSubscribeRequest
{
    /// <summary>The process that subscribes.</summary>
    [Id(0)] public RoomEventProcess Process { get; set; } = null!;

    /// <summary>The incarnation of the room that is meant.</summary>
    [Id(1)] public string Incarnation { get; set; } = "";

    /// <summary>The topic, exactly.</summary>
    [Id(2)] public string Topic { get; set; } = "";

    /// <summary>
    /// The subscription's number. A process counts up over all its subscriptions and never uses a number twice, so a
    /// late request about one subscription cannot touch a later one to the same topic.
    /// </summary>
    [Id(3)] public long Number { get; set; }

    /// <summary>
    /// The lowest number the process still has for this incarnation of the room. The room removes its registrations below
    /// it: they were given up, and the requests to remove them were lost. An app whose subscriptions are all short makes no
    /// renewal that could tell.
    /// </summary>
    [Id(4)] public long Lowest { get; set; }
}

/// <summary>The answer to a <see cref="RoomEventSubscribeRequest"/>.</summary>
[GenerateSerializer]
internal sealed class RoomEventSubscribeReply
{
    /// <summary>
    /// Null when the subscription is registered, else the <see cref="RoomEventsRefusedException.Code"/>.
    /// </summary>
    [Id(0)] public string? Refusal { get; set; }

    /// <summary>How long the room keeps the process's subscriptions after it last heard from it.</summary>
    [Id(1)] public TimeSpan Lease { get; set; }
}

/// <summary>A process's renewal of all its subscriptions to a room.</summary>
[GenerateSerializer]
internal sealed class RoomEventRenewRequest
{
    /// <summary>The process that renews.</summary>
    [Id(0)] public RoomEventProcess Process { get; set; } = null!;

    /// <summary>The incarnation of the room the subscriptions are to.</summary>
    [Id(1)] public string Incarnation { get; set; } = "";

    /// <summary>The numbers of the subscriptions the room had confirmed to the process when it made this request.</summary>
    [Id(2)] public List<long> Numbers { get; set; } = [];

    /// <summary>
    /// The numbers the process had given out and not yet given up, without a confirmation so far. The room may have
    /// registered them or may still get the request to. It removes none of them.
    /// </summary>
    [Id(3)] public List<long> Pending { get; set; } = [];

    /// <summary>
    /// The highest number the process had given out when it made this request, in one step with both lists. The room
    /// removes registrations of the process that are in neither list only up to here: a later one was made while this was
    /// on its way.
    /// </summary>
    [Id(4)] public long UpTo { get; set; }
}

/// <summary>The answer to a <see cref="RoomEventRenewRequest"/>.</summary>
[GenerateSerializer]
internal sealed class RoomEventRenewReply
{
    /// <summary>
    /// False when no room of that incarnation is there any more: all of the process's subscriptions to it end with
    /// <see cref="RoomEventsEnd.RoomClosed"/>.
    /// </summary>
    [Id(0)] public bool RoomExists { get; set; }

    /// <summary>
    /// The numbers of both lists that the room does not have. A confirmed one was lost, because the room started again or
    /// its lease had run out, and ends with <see cref="RoomEventsEnd.Interrupted"/>. A pending one was lost or has not
    /// arrived yet: its process trusts no confirmation of it any more and subscribes again with another number.
    /// </summary>
    [Id(1)] public List<long> Unknown { get; set; } = [];

    /// <summary>How long the room keeps the others without another renewal.</summary>
    [Id(2)] public TimeSpan Lease { get; set; }
}

/// <summary>A request to remove one subscription.</summary>
[GenerateSerializer]
internal sealed class RoomEventUnsubscribeRequest
{
    /// <summary>The id of the process that had it.</summary>
    [Id(0)] public string ProcessId { get; set; } = "";

    /// <summary>The incarnation of the room it was to.</summary>
    [Id(1)] public string Incarnation { get; set; } = "";

    /// <summary>The subscription's number.</summary>
    [Id(2)] public long Number { get; set; }
}

/// <summary>What one operation of a room has for one process: events, or the end.</summary>
[GenerateSerializer]
internal sealed class RoomEventBatch
{
    /// <summary>The room, for the process's log lines and counts.</summary>
    [Id(0)] public RoomAddress Room { get; set; }

    /// <summary>The room's incarnation.</summary>
    [Id(1)] public string Incarnation { get; set; } = "";

    /// <summary>The events, in the order in which the room sent them.</summary>
    [Id(2)] public List<RoomEventItem> Items { get; set; } = [];

    /// <summary>
    /// Set when the room ends the subscriptions in <see cref="Ended"/>: <see cref="RoomEventsEnd.RoomClosed"/> when it
    /// closes or an in-memory room is deactivated, <see cref="RoomEventsEnd.Interrupted"/> when a stored one is. There are no
    /// <see cref="Items"/> then: what the room sends in the operation that closes it is dropped.
    /// </summary>
    [Id(3)] public RoomEventsEnd? End { get; set; }

    /// <summary>
    /// With <see cref="End"/>: the numbers of the subscriptions the room had for the process. A later one is not meant,
    /// however late this arrives.
    /// </summary>
    [Id(4)] public List<long> Ended { get; set; } = [];
}

/// <summary>
/// One event in a <see cref="RoomEventBatch"/>. It names the subscriptions it is for and not its topic: a subscription
/// to the same topic that is made while the event is on its way must not get it.
/// </summary>
[GenerateSerializer]
internal sealed class RoomEventItem
{
    /// <summary>The numbers of the subscriptions the room had for the event's topic when it sent the event.</summary>
    [Id(0)] public List<long> Numbers { get; set; } = [];

    /// <summary>The event name.</summary>
    [Id(1)] public string Name { get; set; } = "";

    /// <summary>The serialized payload, or null for none.</summary>
    [Id(2)] public byte[]? Data { get; set; }
}
