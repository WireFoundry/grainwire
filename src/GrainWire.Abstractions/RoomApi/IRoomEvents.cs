namespace GrainWire;

/// <summary>
/// Lets server code hear what a room tells it: a Web API endpoint that streams a room's progress, a background job or
/// another grain. A room sends such events with <c>RoomGrain.SendToServer</c>, each to a topic, once the operation
/// that sent them has committed.
/// </summary>
/// <remarks>
/// <para>
/// <c>AddGrainWire</c> and <c>AddGrainWireClient</c> register it. Upgrade every silo to a version with these events before
/// the first host that subscribes.
/// </para>
/// <para>
/// <b>An event is a hint, not a record.</b> It may be lost, come twice or come out of order, and there is no history.
/// So put a revision into the payload, keep the truth in the room, and read it from there: subscribe first, then read,
/// then follow the events with a higher revision. When the subscription ends for another reason than
/// <see cref="RoomEventsEnd.Disposed"/> or <see cref="RoomEventsEnd.RoomClosed"/>, begin again. The last event can be
/// lost without a sign, so read again also after a time without any. Subscribing and reading can fail while a silo
/// stops: wait a little and try again, which the example leaves out.
/// </para>
/// <code>
/// RoomEventsEnd? end;
/// do
/// {
///     await using RoomEventSubscription subscription = await events.SubscribeAsync(room, incarnation, taskId, ct);
///     await Show(await ReadTask(taskId));
///     await foreach (RoomServerEvent change in subscription.ReadAllAsync(ct))
///     {
///         await ShowIfNewer(change.Data.As&lt;TaskChanged&gt;());
///     }
///
///     end = subscription.End;
/// }
/// while (end is RoomEventsEnd.Overflow or RoomEventsEnd.Interrupted);
/// </code>
/// <para>
/// A subscription makes nobody a member of the room, and gets none of the events the room sends its members. The room
/// does not ask who listens: server code is trusted, and has to check itself what it may show to whom.
/// </para>
/// <para>
/// A subscription ends as <see cref="RoomEventsEnd.Disposed"/> when Orleans stops in its host, which is after the web server
/// has waited for its requests. An endpoint that streams for long ends sooner when it also watches
/// <c>IHostApplicationLifetime.ApplicationStopping</c>.
/// </para>
/// </remarks>
public interface IRoomEvents
{
    /// <summary>
    /// Subscribes to one topic of one room.
    /// </summary>
    /// <param name="room">The room. It has to exist: a subscription never creates one.</param>
    /// <param name="incarnation">
    /// The creation of the room that is meant, from <see cref="RoomCommandResult.Incarnation"/> or from the room itself
    /// (<c>RoomGrain.Incarnation</c>). A room created again at the same address is another one.
    /// </param>
    /// <param name="topic">
    /// The topic, exactly as the room names it. There is no wildcard. A topic nobody has sent to is not an error.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the wait. Nothing stays subscribed: what the room has registered by then is removed, at the latest when
    /// its lease runs out.
    /// </param>
    /// <returns>
    /// The subscription, once the room has confirmed it: every operation the room begins from now on sends to it. So a
    /// read of the room that starts now, and the events after it, leave nothing out unless an event is lost on its way.
    /// Dispose it.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The room type, the room id or the topic is not 1 to 128 characters of <c>[A-Za-z0-9_.~-]</c>, or
    /// <paramref name="incarnation"/> is null or empty. The room is not asked.
    /// </exception>
    /// <exception cref="RoomEventsRefusedException">
    /// The room does not exist or has another incarnation, or a limit is reached.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ObjectDisposedException">The host is stopping, or has stopped.</exception>
    /// <remarks>
    /// <para>
    /// An exception from Orleans (a timeout, a lost silo, a silo of a version without these events) means that there is
    /// no subscription. Trying again is safe.
    /// </para>
    /// <para>
    /// The room confirms in a turn of its own. So a handler or hook must not wait for a subscription to its own room: the
    /// room would wait for itself, until Orleans gives up the call.
    /// </para>
    /// </remarks>
    Task<RoomEventSubscription> SubscribeAsync(
        RoomAddress room, string incarnation, string topic, CancellationToken cancellationToken = default);
}
