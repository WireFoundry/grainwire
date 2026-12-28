namespace GrainWire;

/// <summary>
/// Thrown by <see cref="IRoomEvents.SubscribeAsync"/> when there is no subscription to be had: the room does not
/// exist, or is another one by now, or a limit is reached. Nothing was subscribed, and no room was created.
/// </summary>
public sealed class RoomEventsRefusedException : Exception
{
    /// <summary>The <see cref="Code"/> when a limit is reached.</summary>
    internal const string TooManySubscriptions = "too-many-subscriptions";

    // In Data, which crosses a grain call: see RoomExceptionCodec.
    private const string CodeKey = "GrainWire.Code";

    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="code">Why, for a program: see <see cref="Code"/>.</param>
    /// <param name="reason">Why, for a person.</param>
    public RoomEventsRefusedException(string code, string reason)
        : base(reason) => Data[CodeKey] = code;

    /// <summary>
    /// <c>room-not-found</c>: no room is at the address. <c>stale-room</c>: the room there has another incarnation.
    /// <c>too-many-subscriptions</c>: the room or this process has as many as it takes.
    /// </summary>
    public string Code => Data[CodeKey] as string ?? "";
}
