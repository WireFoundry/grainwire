using System.Diagnostics.Metrics;

namespace GrainWire.Internal;

/// <summary>
/// The instruments of the subscriptions that a process has to rooms' events for server code. They are in the
/// <c>GrainWire</c> meter, which a host that is only an Orleans client then has for these alone.
/// </summary>
internal sealed class RoomEventMetrics : IDisposable
{
    private const string EndTag = "grainwire.events.end";

    private readonly Meter _meter;
    private readonly RoomEventReaders _readers;

    // Null when a listener threw while it was told of the instrument: see SafeInstruments.Create.
    private readonly Counter<long>? _ended;
    private readonly Counter<long>? _dropped;

    // The room types that have been reported. Each keeps being reported, as zero: see RoomMetrics.
    private readonly HashSet<string> _types = new(StringComparer.Ordinal);
    private readonly Lock _typesGate = new();

    /// <summary>
    /// Creates the instruments.
    /// </summary>
    /// <param name="readers">The process's subscriptions, read when a listener asks.</param>
    /// <param name="factory">The host's meter factory, or null to create a meter directly.</param>
    public RoomEventMetrics(RoomEventReaders readers, IMeterFactory? factory)
    {
        _readers = readers;
        _meter = RoomMetrics.CreateMeter(factory);
        SafeInstruments.Create(() => _meter.CreateObservableUpDownCounter("grainwire.events.subscriptions", Observe,
            unit: "{subscription}", description: "Subscriptions to rooms' events that this process has."));
        _ended = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.events.ended", "{subscription}",
            "Subscriptions of this process that have ended."));
        _dropped = SafeInstruments.Create(() => _meter.CreateCounter<long>("grainwire.events.dropped", "{event}",
            "Events that an overflow threw away: the one that did not fit and those that waited."));
    }

    /// <summary>Counts a subscription that has ended.</summary>
    /// <param name="roomType">The room type.</param>
    /// <param name="end">Why it ended.</param>
    /// <param name="dropped">How many events an overflow threw away.</param>
    public void Ended(string roomType, RoomEventsEnd end, int dropped)
    {
        SafeInstruments.Add(_ended, 1, new KeyValuePair<string, object?>(RoomMetrics.RoomTypeTag, roomType),
            new KeyValuePair<string, object?>(EndTag, end switch
            {
                RoomEventsEnd.Disposed => "disposed",
                RoomEventsEnd.Overflow => "overflow",
                RoomEventsEnd.Interrupted => "interrupted",
                _ => "room_closed",
            }));
        if (dropped > 0)
        {
            SafeInstruments.Add(_dropped, dropped, new KeyValuePair<string, object?>(RoomMetrics.RoomTypeTag, roomType));
        }
    }

    /// <summary>Disposes the meter. One the host's factory made goes away with the factory, too.</summary>
    public void Dispose() => _meter.Dispose();

    private List<Measurement<int>> Observe()
    {
        Dictionary<string, int> byType = _readers.ConfirmedByRoomType;
        lock (_typesGate)
        {
            _types.UnionWith(byType.Keys);
            return
            [
                .. _types.Select(type => new Measurement<int>(byType.GetValueOrDefault(type),
                    new KeyValuePair<string, object?>(RoomMetrics.RoomTypeTag, type))),
            ];
        }
    }
}
