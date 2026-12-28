using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Configuration;
using Orleans.Messaging;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// Rooms' events for server code on clusters of several silos: who hears a room that is active elsewhere, and what a
/// subscription learns when a silo or a listening process goes away. Each test starts its own cluster because it stops nodes.
/// </summary>
public class RoomEventClusterTests
{
    private const string Topic = "task-1";
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(15);

    private static Task<TestNode> StartSilo(TestClusterInfo cluster, bool primary, IOutgoingGrainCallFilter? filter = null) =>
        TestNode.StartSiloOnly(cluster, primary, EventRooms.Configure, services =>
        {
            if (filter is not null)
            {
                services.AddSingleton(filter);
            }
        });

    private static IRoomEvents Events(TestNode node) => node.App.Services.GetRequiredService<IRoomEvents>();

    private static RoomTable Table(TestNode silo) => silo.App.Services.GetRequiredService<RoomTable>();

    /// <summary>Creates a room on a silo, with Alice as its member.</summary>
    private static async Task<(RoomAddress Room, string Incarnation)> CreatedOn(TestNode silo, FakeGateway gateway, string type)
    {
        RoomAddress room = Rooms.New(type);
        RoomReply join = await Rooms.PlacedOn(silo.SiloAddress, () => gateway.Join(room, "alice", "a1"));
        Assert.Equal(ReplyStatus.Ok, join.Status);
        Assert.True(Table(silo).TryGet(room.ToGrainId(), out _), "the room is active on another silo");
        return (room, join.Incarnation!);
    }

    private static async Task Send(FakeGateway gateway, RoomAddress room, params string[] names)
    {
        RoomScript.For(room.Id).Run = r =>
        {
            foreach (string name in names)
            {
                r.ToServer(Topic, name);
            }

            return Task.FromResult<object?>(null);
        };

        // As server code of the room's own, since Alice is in no gateway's care once a room has moved.
        Assert.Null(await gateway.Grain<IScriptedRoom>(room).Execute(1));
    }

    private static async Task<List<string>> Read(RoomEventSubscription subscription, int count)
    {
        using CancellationTokenSource limit = new(s_limit);
        List<string> names = [];
        await foreach (RoomServerEvent change in subscription.ReadAllAsync(limit.Token))
        {
            names.Add(change.Name);
            if (names.Count == count)
            {
                break;
            }
        }

        return names;
    }

    [Fact]
    public async Task Every_process_hears_a_room_on_whichever_silo_it_is_and_the_events_of_an_operation_in_order()
    {
        TestClusterInfo cluster = new();
        await using TestNode one = await StartSilo(cluster, primary: true);
        await using TestNode two = await StartSilo(cluster, primary: false);
        await using TestNode client = await TestNode.StartGatewayOnly(cluster);
        FakeGateway gateway = new(client.Grains);
        string[] names = [.. Enumerable.Range(1, 64).Select(n => $"n{n}")];

        foreach (TestNode silo in new[] { one, two })
        {
            (RoomAddress room, string incarnation) = await CreatedOn(silo, gateway, "scripted");
            List<RoomEventSubscription> subscriptions = [];
            foreach (TestNode process in new[] { one, two, client })
            {
                subscriptions.Add(await Events(process).SubscribeAsync(room, incarnation, Topic));
            }

            await Send(gateway, room, names);

            foreach (RoomEventSubscription subscription in subscriptions)
            {
                Assert.Equal(names, await Read(subscription, names.Length));
                Assert.Null(subscription.End);
                await subscription.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// A silo is told while the rooms of the one that stops are deactivated. A process that is only a client may not be: the
    /// silo that stops sends its clients away before that. Its next renewal finds out.
    /// </summary>
    [Theory]
    [InlineData("pscripted")]
    [InlineData("scripted")]
    public async Task A_silo_that_stops_ends_the_subscriptions_to_its_rooms_and_a_stored_room_can_be_subscribed_to_again(string type)
    {
        TestClusterInfo cluster = new();
        await using TestNode stays = await StartSilo(cluster, primary: true);
        await using TestNode stops = await StartSilo(cluster, primary: false);
        await using TestNode client = await TestNode.StartGatewayOnly(cluster);
        FakeGateway gateway = new(client.Grains);
        (RoomAddress room, string incarnation) = await CreatedOn(stops, gateway, type);
        using ListeningProcess onSilo = new(stays);
        using ListeningProcess onClient = new(client);
        RoomEventSubscription silos = await onSilo.Events.SubscribeAsync(room, incarnation, Topic);
        RoomEventSubscription clients = await onClient.Events.SubscribeAsync(room, incarnation, Topic);
        await Send(gateway, room, "before");

        await stops.StopAsync();

        await Until(() => silos.End is not null, "the silo to be told");
        string? answer = (await gateway.JoinOnceReachable(room, "alice", "a1")).Code;
        onClient.Renew();
        await Until(() => clients.End is not null, "the client to find out");
        bool stored = type == "pscripted";
        foreach ((RoomEventSubscription subscription, ListeningProcess process) in new[] { (silos, onSilo), (clients, onClient) })
        {
            Assert.Equal(["before"], await Read(subscription, int.MaxValue));
            Assert.Equal(stored ? RoomEventsEnd.Interrupted : RoomEventsEnd.RoomClosed, subscription.End);
            if (stored)
            {
                await using RoomEventSubscription again = await process.Events.SubscribeAsync(room, incarnation, Topic);
                await Send(gateway, room, "after");
                Assert.Equal(["after"], await Read(again, 1));
            }
            else
            {
                Assert.Equal(Wire.Codes.RoomNotFound, answer);
                Assert.Equal(Wire.Codes.RoomNotFound, (await Assert.ThrowsAsync<RoomEventsRefusedException>(
                    () => process.Events.SubscribeAsync(room, incarnation, Topic))).Code);
            }
        }
    }

    [Theory]
    [InlineData("pscripted")]
    [InlineData("scripted")]
    public async Task A_silo_that_dies_without_a_word_is_found_out_by_the_next_renewal(string type)
    {
        TestClusterInfo cluster = new();
        ListenerSilence silence = new();
        await using TestNode stays = await StartSilo(cluster, primary: true);
        await using TestNode dies = await StartSilo(cluster, primary: false, silence);
        await using TestNode client = await TestNode.StartGatewayOnly(cluster);
        FakeGateway gateway = new(client.Grains);
        (RoomAddress room, string incarnation) = await CreatedOn(dies, gateway, type);
        using ListeningProcess onSilo = new(stays);
        using ListeningProcess onClient = new(client);
        RoomEventSubscription silos = await onSilo.Events.SubscribeAsync(room, incarnation, Topic);
        RoomEventSubscription clients = await onClient.Events.SubscribeAsync(room, incarnation, Topic);

        silence.Fallen = true;
        await dies.KillAsync();
        await gateway.JoinOnceReachable(room, "alice", "a1");

        // The room is active elsewhere, or gone, and neither process knows it.
        Assert.Equal((null, null), (silos.End, clients.End));
        onSilo.Renew();
        onClient.Renew();

        await Until(() => silos.End is not null && clients.End is not null, "the renewals to find out");
        RoomEventsEnd expected = type == "pscripted" ? RoomEventsEnd.Interrupted : RoomEventsEnd.RoomClosed;
        Assert.Equal((expected, expected), (silos.End, clients.End));
        Assert.True(silence.Kept > 0, "the silo tried to tell nobody, so this test shows nothing");
    }

    [Fact]
    public async Task A_client_that_dies_is_forgotten_after_its_lease_and_the_others_hear_the_room_all_the_while()
    {
        TestClusterInfo cluster = new();
        await using TestNode home = await StartSilo(cluster, primary: true);
        await using TestNode other = await StartSilo(cluster, primary: false);
        await using TestNode dies = await TestNode.StartGatewayOnly(cluster);
        await using TestNode client = await TestNode.StartGatewayOnly(cluster);
        FakeGateway gateway = new(client.Grains);
        (RoomAddress room, string incarnation) = await CreatedOn(home, gateway, "scripted-lease");
        await using RoomEventSubscription onSilo = await Events(other).SubscribeAsync(room, incarnation, Topic);
        await using RoomEventSubscription onClient = await Events(client).SubscribeAsync(room, incarnation, Topic);
        await Events(dies).SubscribeAsync(room, incarnation, Topic);
        (string, long, long) Listeners() => Table(home).Listeners.Single(entry => entry.RoomType == "scripted-lease");
        Assert.Equal(("scripted-lease", 3, 3), Listeners());

        await dies.KillAsync();

        // It has told nobody.
        Assert.Equal(("scripted-lease", 3, 3), Listeners());
        int sent = 0;
        DateTime deadline = DateTime.UtcNow + s_limit;
        while (Listeners() != ("scripted-lease", 2, 2))
        {
            Assert.True(DateTime.UtcNow < deadline, "the room did not forget the client that died");
            string name = $"n{++sent}";
            await Send(gateway, room, name).WaitAsync(s_limit);
            Assert.Equal([name], await Read(onSilo, 1));
            Assert.Equal([name], await Read(onClient, 1));
            await Task.Delay(50);
        }

        Assert.Equal((null, null), (onSilo.End, onClient.End));
    }

    [Fact]
    public async Task A_client_whose_way_to_the_room_was_a_silo_that_stops_hears_the_room_again_through_another()
    {
        TestClusterInfo cluster = new();
        await using TestNode home = await StartSilo(cluster, primary: true);

        // The client knows one silo only, which is not the room's, so everything the room sends it goes through that one.
        cluster.GatewayPorts.Clear();
        await using TestNode stops = await StartSilo(cluster, primary: false);
        await using TestNode stays = await StartSilo(cluster, primary: false);
        ChangingGateways gateways = new(cluster.GatewayPorts[0]);
        await using TestNode client = await TestNode.StartGatewayOnly(cluster, services: services => services
            .AddSingleton<IGatewayListProvider>(gateways)
            .Configure<GatewayOptions>(options => options.GatewayListRefreshPeriod = TimeSpan.FromMilliseconds(200)));
        FakeGateway gateway = new(home.Grains);
        (RoomAddress room, string incarnation) = await CreatedOn(home, gateway, "pscripted-lease");
        RoomEventSubscription subscription = await Events(client).SubscribeAsync(room, incarnation, Topic);
        await Send(gateway, room, "before");
        Assert.Equal(["before"], await Read(subscription, 1));

        // Only now it learns of another. When it asks a second time, it has taken in the first answer.
        gateways.Add(cluster.GatewayPorts[1]);
        int asked = gateways.Asked;
        await Until(() => gateways.Asked >= asked + 2, "the client to ask for the silos again");
        await stops.StopAsync();

        // A client that calls nothing has no way to the room until it renews, here after 2.4 seconds, and what is sent meanwhile
        // is lost, often without a sign. When the silo that stopped held the room's entry in the grain
        // directory, Orleans deactivates the room, and the subscription ends for that reason.
        Task<List<string>> heard = Read(subscription, 1);
        DateTime deadline = DateTime.UtcNow + s_limit;
        while (!heard.IsCompleted || (await heard).Count == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the client did not hear the room again");
            if (heard.IsCompleted)
            {
                Assert.Equal(RoomEventsEnd.Interrupted, subscription.End);
                subscription = await Patiently(token => Events(client).SubscribeAsync(room, incarnation, Topic, token));
                heard = Read(subscription, 1);
            }

            await Patiently(async _ =>
            {
                await Send(gateway, room, "after");
                return true;
            });
            await Task.Delay(50);
        }

        Assert.Equal(["after"], await heard);
        await subscription.DisposeAsync();
    }

    /// <summary>
    /// The way that docs/rooms.md shows to follow a room. Silos stop under it, so subscriptions end, events are lost
    /// and calls fail.
    /// </summary>
    [Fact]
    public async Task Server_code_that_follows_a_room_as_the_guide_says_ends_at_the_rooms_last_state_while_silos_stop()
    {
        string storage = Directory.CreateTempSubdirectory("grainwire-follow-").FullName;
        Task<TestNode> Start(TestClusterInfo cluster, bool primary, Action<IServiceCollection>? services = null) =>
            TestNode.StartSiloOnly(cluster, primary, gw => UpgradeRoom.Configure(gw, storage, lease: TimeSpan.FromSeconds(6)), services);

        // The first calls of both followers fail for sure, and later ones when a silo goes away under them.
        UnsteadyRooms fromSilo = new("read");
        UnsteadyRooms fromClient = new("read");
        try
        {
            TestClusterInfo cluster = new();
            await using TestNode stays = await Start(cluster, primary: true, services => services
                .AddSingleton<IOutgoingGrainCallFilter>(fromSilo)
                .Configure<SiloMessagingOptions>(options => options.ResponseTimeout = TimeSpan.FromSeconds(2)));
            await using TestNode first = await Start(cluster, primary: false);
            await using TestNode second = await Start(cluster, primary: false);
            await using TestNode client = await TestNode.StartGatewayOnly(cluster, services: services => services
                .AddSingleton<IOutgoingGrainCallFilter>(fromClient)
                .Configure<ClientMessagingOptions>(options => options.ResponseTimeout = TimeSpan.FromSeconds(2)));
            FakeGateway gateway = new(client.Grains);
            RoomAddress room = Rooms.New(UpgradeRoom.Type);
            string incarnation = (await Rooms.PlacedOn(first.SiloAddress, () => gateway.Join(room, "alice", "a1"))).Incarnation!;
            IRoomCommands commands = client.App.Services.GetRequiredService<IRoomCommands>();
            using CancellationTokenSource done = new();
            Follower onSilo = new(stays, room, incarnation);
            Follower onClient = new(client, room, incarnation);
            Task following = Task.WhenAll(onSilo.FollowAsync(done.Token), onClient.FollowAsync(done.Token));

            int last = 0;
            async Task Change(int times)
            {
                for (int i = 0; i < times; i++)
                {
                    // A retry with the same id does not count twice.
                    string id = Guid.NewGuid().ToString("N");
                    last = (await Patiently(token => commands.SendAsync(room, "add", 1, id, incarnation, token))).Data.As<int>();
                }
            }

            await Change(20);
            Task stopping = first.StopAsync();
            await Change(100);
            await stopping;

            // Alice's grace period and the followers' subscriptions keep the room active, wherever it is now.
            await second.KillAsync();
            await Change(100);

            Assert.Equal(220, last);
            await Until(() => onSilo.Shown == last && onClient.Shown == last, "both to show the room's last state");
            Assert.False(following.IsCompleted);
            Assert.Equal(["read", "subscribe"], fromSilo.Failed);
            Assert.Equal(["read", "subscribe"], fromClient.Failed);
            await done.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => following.WaitAsync(s_limit));
        }
        finally
        {
            Directory.Delete(storage, recursive: true);
        }
    }

    /// <summary>Server code that shows the value of an <see cref="UpgradeRoom"/>.</summary>
    private sealed class Follower(TestNode node, RoomAddress room, string incarnation)
    {
        private static readonly TimeSpan s_quiet = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan s_retry = TimeSpan.FromMilliseconds(100);

        private readonly IRoomEvents _events = Events(node);
        private readonly IRoomCommands _rooms = node.App.Services.GetRequiredService<IRoomCommands>();

        public volatile int Shown = -1;

        // The loop of docs/rooms.md with shorter times. A change here belongs there too.
        public async Task FollowAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                RoomEventSubscription? subscribed = await TrySubscribeAsync(cancellationToken);
                if (subscribed is null)
                {
                    await Task.Delay(s_retry, cancellationToken);
                    continue;
                }

                await using RoomEventSubscription changes = subscribed;
                bool ended = false;
                while (!ended)
                {
                    int? now = await TryReadAsync(cancellationToken);
                    if (now is not null)
                    {
                        Show(now.Value);
                    }

                    using CancellationTokenSource quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    quiet.CancelAfter(now is null ? s_retry : s_quiet);
                    try
                    {
                        await foreach (RoomServerEvent change in changes.ReadAllAsync(quiet.Token))
                        {
                            Show(change.Data.As<int>());
                            quiet.CancelAfter(s_quiet);
                        }

                        ended = true;
                    }
                    catch (OperationCanceledException) when (quiet.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        // Quiet for a while, or the read failed: read the room again.
                    }
                }

                if (changes.End is RoomEventsEnd.RoomClosed or RoomEventsEnd.Disposed)
                {
                    return;
                }
            }
        }

        private async Task<RoomEventSubscription?> TrySubscribeAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await _events.SubscribeAsync(room, incarnation, UpgradeRoom.Topic, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && ex is not (RoomEventsRefusedException or ArgumentException or ObjectDisposedException))
            {
                return null;
            }
        }

        private async Task<int?> TryReadAsync(CancellationToken cancellationToken)
        {
            try
            {
                RoomCommandResult now = await _rooms.SendAsync(room, "read", incarnation: incarnation, cancellationToken: cancellationToken);
                return now.Status == ReplyStatus.Ok ? now.Data.As<int>() : null;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        private void Show(int value)
        {
            if (value > Shown)
            {
                Shown = value;
            }
        }
    }
}
