namespace GrainWire;

/// <summary>
/// Why a <see cref="RoomEventSubscription"/> has ended.
/// </summary>
[GenerateSerializer]
public enum RoomEventsEnd
{
    /// <summary>
    /// The app disposed it, or its host stopped.
    /// </summary>
    Disposed = 0,

    /// <summary>
    /// The app read too slowly, and the events waiting for it reached the limit. What waited was dropped. Subscribe
    /// again, and then read what the events are about.
    /// </summary>
    Overflow = 1,

    /// <summary>
    /// The room no longer has the subscription: it started again, on this silo or on another, or could not be reached
    /// for too long. Events may be missing. Subscribe again, and then read what the events are about.
    /// </summary>
    Interrupted = 2,

    /// <summary>
    /// The room was closed, or has no storage and was deactivated or lost with its silo. This incarnation of it sends
    /// nothing any more, and subscribing to it again is refused.
    /// </summary>
    RoomClosed = 3,
}
