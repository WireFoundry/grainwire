using GrainWire.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>What becomes of a process's subscriptions to rooms' events when its host stops, a client's or a silo's.</summary>
public sealed class RoomEventHostTests : IAsyncLifetime
{
    private const string Topic = "task-1";
    private readonly TestClusterInfo _cluster = new();
    private TestNode _silo = null!;

    public async Task InitializeAsync() => _silo = await TestNode.StartSiloOnly(_cluster, primary: true);

    public async Task DisposeAsync() => await _silo.DisposeAsync();

    private async Task<(RoomAddress Room, string Incarnation)> Created(string type)
    {
        RoomAddress room = Rooms.New(type);
        return (room, (await new FakeGateway(_silo.Grains).Join(room, "alice", "a1")).Incarnation!);
    }

    private static IRoomEvents Events(TestNode node) => node.App.Services.GetRequiredService<IRoomEvents>();

    [Fact]
    public async Task A_client_that_stops_ends_its_subscriptions_and_the_room_need_not_wait_for_the_lease()
    {
        (RoomAddress room, string incarnation) = await Created("counter");
        TestNode client = await TestNode.StartGatewayOnly(_cluster);
        IRoomEvents events = Events(client);
        RoomEventSubscription subscription = await events.SubscribeAsync(room, incarnation, Topic);
        RoomTable table = _silo.App.Services.GetRequiredService<RoomTable>();
        Assert.Equal(("counter", 1, 1), Assert.Single(table.Listeners));

        await client.StopAsync();

        Assert.Equal(RoomEventsEnd.Disposed, subscription.End);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => events.SubscribeAsync(room, incarnation, Topic));

        // The lease is 25 s, and this waits for 15 at most.
        await Until(() => table.Listeners.Single() == ("counter", 0, 0), "the room to forget the client");
        await client.DisposeAsync();
    }

    [Fact]
    public async Task A_silo_that_stops_ends_its_own_subscriptions()
    {
        (RoomAddress room, string incarnation) = await Created("counter");
        IRoomEvents events = Events(_silo);
        RoomEventSubscription subscription = await events.SubscribeAsync(room, incarnation, Topic);

        await _silo.StopAsync();

        Assert.Equal(RoomEventsEnd.Disposed, subscription.End);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => events.SubscribeAsync(room, incarnation, Topic));
    }
}
