using GrainWire.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrainWire.Tests.Support;

/// <summary>
/// A process that listens to rooms' events, beside the one its node has, on a clock that only the test moves. So it renews
/// when the test says so, and what it learns before that it was told.
/// </summary>
internal sealed class ListeningProcess : IDisposable
{
    private readonly FakeTimeProvider _time = new();
    private readonly RoomEvents _events;

    /// <summary>Starts one.</summary>
    /// <param name="node">The silo or client through which it reaches the rooms.</param>
    public ListeningProcess(TestNode node)
    {
        IServiceProvider services = node.App.Services;
        _events = new RoomEvents(node.Grains, services.GetRequiredService<IRoomSerializer>(), _time, services.GetRequiredService<LogIds>(),
            NullLogger<RoomEvents>.Instance, meters: null);
    }

    /// <summary>The app's side.</summary>
    public IRoomEvents Events => _events;

    /// <summary>Lets the time to the next renewal pass, with the default lease of a room. The answer comes later.</summary>
    public void Renew() => _time.Advance(RoomEvents.LongestRenewInterval);

    /// <summary>Ends what it has.</summary>
    public void Dispose() => _events.Dispose();
}
