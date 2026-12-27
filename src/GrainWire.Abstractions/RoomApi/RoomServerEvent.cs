namespace GrainWire;

/// <summary>
/// An event a room sent to server code, as a <see cref="RoomEventSubscription"/> gives it.
/// </summary>
public sealed class RoomServerEvent
{
    internal RoomServerEvent(RoomAddress room, string incarnation, string topic, string name, RoomPayload data)
    {
        Room = room;
        Incarnation = incarnation;
        Topic = topic;
        Name = name;
        Data = data;
    }

    /// <summary>
    /// The room that sent it.
    /// </summary>
    public RoomAddress Room { get; }

    /// <summary>
    /// The incarnation of the room that sent it: the one the subscription is for.
    /// </summary>
    public string Incarnation { get; }

    /// <summary>
    /// The topic it was sent to: the one the subscription is for.
    /// </summary>
    public string Topic { get; }

    /// <summary>
    /// The event name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The payload, as the room's <see cref="IRoomSerializer"/> wrote it; empty when the event has none. Read it with
    /// <see cref="RoomPayload.As{T}"/>, which uses the serializer of this host's services.
    /// </summary>
    public RoomPayload Data { get; }
}
