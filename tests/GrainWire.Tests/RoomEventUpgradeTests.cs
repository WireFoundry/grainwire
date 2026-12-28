using System.Text.Json;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// A cluster in the middle of an upgrade: one silo of this version, one of the published 0.1.0-preview.1, which knows nothing
/// of rooms' events for server code, and a client of this version (section 8 of
/// docs/specs/2026-12-27-room-events-for-server-code-amendment-design.md).
/// </summary>
public sealed class RoomEventUpgradeTests : IAsyncLifetime
{
    private const string Topic = UpgradeRoom.Topic;
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(15);

    private readonly TestClusterInfo _cluster = new();
    private readonly ListenerSilence _silence = new();
    private readonly string _storage = Directory.CreateTempSubdirectory("grainwire-upgrade-").FullName;
    private TestNode? _new;
    private PreviewSilo? _old;
    private TestNode? _client;

    private TestNode New => _new!;   // set by InitializeAsync, like the other two

    private PreviewSilo Old => _old!;

    private TestNode Client => _client!;

    public async Task InitializeAsync()
    {
        _new = await TestNode.StartSiloOnly(_cluster, primary: true, gw => UpgradeRoom.Configure(gw, _storage),
            services => services.AddSingleton<IOutgoingGrainCallFilter>(_silence));
        _old = await PreviewSilo.Start(_cluster, _storage);
        _client = await TestNode.StartGatewayOnly(_cluster);
    }

    public async Task DisposeAsync()
    {
        foreach (IAsyncDisposable? node in new IAsyncDisposable?[] { _client, _old, _new })
        {
            if (node is not null)
            {
                await node.DisposeAsync();
            }
        }

        Directory.Delete(_storage, recursive: true);
    }

    private static IRoomEvents Events(TestNode node) => node.App.Services.GetRequiredService<IRoomEvents>();

    private static IRoomCommands Commands(TestNode node) => node.App.Services.GetRequiredService<IRoomCommands>();

    private bool IsOnNewSilo(RoomAddress room) => New.App.Services.GetRequiredService<RoomTable>().TryGet(room.ToGrainId(), out _);

    private async Task<(RoomAddress Room, string Incarnation)> CreatedOn(SiloAddress silo, FakeGateway gateway, string type = UpgradeRoom.Type)
    {
        RoomAddress room = Rooms.New(type);
        RoomReply join = await Rooms.PlacedOn(silo, () => gateway.Join(room, "alice", "a1"));
        Assert.Equal(ReplyStatus.Ok, join.Status);
        Assert.Equal(silo.Equals(New.SiloAddress), IsOnNewSilo(room));
        return (room, join.Incarnation!);
    }

    private static async Task<List<int>> Read(RoomEventSubscription subscription, int count)
    {
        using CancellationTokenSource limit = new(s_limit);
        List<int> values = [];
        await foreach (RoomServerEvent change in subscription.ReadAllAsync(limit.Token))
        {
            values.Add(change.Data.As<int>());
            if (values.Count == count)
            {
                break;
            }
        }

        return values;
    }

    /// <summary>
    /// Subscribing fails, and not with a refusal, which would say something about the room. Which exception it is depends on
    /// Orleans.
    /// </summary>
    private static async Task CannotSubscribe(IRoomEvents events, RoomAddress room, string incarnation)
    {
        // The limit is outside of what is recorded: a call that never ends fails the test, and Orleans' own timeout counts.
        Exception? failure = await Record.ExceptionAsync(() => events.SubscribeAsync(room, incarnation, Topic)).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.NotNull(failure);
        Assert.IsNotType<RoomEventsRefusedException>(failure);
    }

    /// <summary>
    /// Sends the command "add" until it is answered, once however often it is sent. After a message it cannot read, Orleans
    /// handles those that came in the same read only when more comes over that connection, so a call right behind an attempt to
    /// subscribe can wait for the next one.
    /// </summary>
    private static async Task<int> Add(TestNode process, RoomAddress room, int by)
    {
        string id = Guid.NewGuid().ToString("N");
        RoomCommandResult result = await Patiently(token => Commands(process).SendAsync(room, "add", by, id, cancellationToken: token));
        Assert.Equal(ReplyStatus.Ok, result.Status);
        return result.Data.As<int>();
    }

    [Fact]
    public async Task A_room_on_an_older_silo_cannot_be_subscribed_to_and_works_as_before_until_the_upgrade_is_over()
    {
        FakeGateway gateway = new(Client.Grains);
        (RoomAddress room, string incarnation) = await CreatedOn(Old.SiloAddress, gateway);

        await CannotSubscribe(Events(Client), room, incarnation);
        Assert.Equal(1, await Add(Client, room, 1));
        await CannotSubscribe(Events(New), room, incarnation);
        Assert.Equal(2, await Add(New, room, 1));

        await Old.StopAsync();
        Assert.Equal(ReplyStatus.Ok, (await gateway.JoinOnceReachable(room, "alice", "a1")).Status);

        // The same room, with what it had, on the silo that is left.
        await using RoomEventSubscription onClient = await Events(Client).SubscribeAsync(room, incarnation, Topic);
        await using RoomEventSubscription onSilo = await Events(New).SubscribeAsync(room, incarnation, Topic);
        Assert.Equal(3, await Add(Client, room, 1));
        Assert.Equal([3], await Read(onClient, 1));
        Assert.Equal([3], await Read(onSilo, 1));
    }

    [Fact]
    public async Task A_subscription_ends_when_its_room_goes_on_on_an_older_silo()
    {
        FakeGateway gateway = new(Client.Grains);
        (RoomAddress room, string incarnation) = await CreatedOn(New.SiloAddress, gateway);
        using ListeningProcess process = new(New);
        RoomEventSubscription subscription = await process.Events.SubscribeAsync(room, incarnation, Topic);

        // The room moves, and the process misses that it was told.
        _silence.Fallen = true;
        await Commands(New).SendAsync(room, "move", Old.SiloAddress.ToParsableString());
        await Until(() => !IsOnNewSilo(room), "the room to leave its silo");
        await gateway.JoinOnceReachable(room, "alice", "a1");
        Assert.False(IsOnNewSilo(room));
        Assert.Equal(1, _silence.Kept);

        // The older silo cannot answer a renewal, so the lease runs out: 25 seconds, and a renewal every 10.
        for (int i = 0; i < 3; i++)
        {
            Assert.Null(subscription.End);
            process.Renew();
            await Add(New, room, 1);
        }

        Assert.Equal(RoomEventsEnd.Interrupted, subscription.End);
        await CannotSubscribe(process.Events, room, incarnation);
    }

    [Fact]
    public async Task A_client_that_reaches_the_cluster_through_an_older_silo_cannot_subscribe_to_any_room()
    {
        _cluster.GatewayPorts.Clear();
        _cluster.GatewayPorts.Add(Old.GatewayPort);
        await using TestNode client = await TestNode.StartGatewayOnly(_cluster);
        (RoomAddress room, string incarnation) = await CreatedOn(New.SiloAddress, new FakeGateway(client.Grains));

        await CannotSubscribe(Events(client), room, incarnation);

        Assert.Equal(1, await Add(client, room, 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Members_and_server_code_of_both_versions_share_a_room_on_either_silo(bool roomIsOnOlderSilo)
    {
        (RoomAddress address, string incarnation) = await CreatedOn(roomIsOnOlderSilo ? Old.SiloAddress : New.SiloAddress, new FakeGateway(Client.Grains));
        string room = $"{address.Type}/{address.Id}";
        await using RoomEventSubscription? listening = roomIsOnOlderSilo ? null : await Events(New).SubscribeAsync(address, incarnation, Topic);
        await using TestClient bob = await TestClient.ConnectAsync(Old.MqttUrl, "bob");
        await using TestClient carol = await TestClient.ConnectAsync(Client.MqttUrl, "carol");
        TestClient[] members = [bob, carol];
        foreach (TestClient member in members)
        {
            Assert.Equal("ok", (await member.Join(room, create: false)).Status());
        }

        Assert.Equal(1, (await bob.Command(room, "add", 1)).GetProperty("d").GetInt32());
        Assert.Equal(3, (await carol.Command(room, "add", 2)).GetProperty("d").GetInt32());
        Assert.Equal("Ok", await Old.Add(address, 4));
        Assert.Equal(15, await Add(Client, address, 8));

        int[] values = [1, 3, 7, 15];
        foreach (TestClient member in members)
        {
            List<JsonElement> inbox = await member.WaitForType(room, "changed", count: values.Length);
            Assert.Equal(values, inbox.Where(m => m.Str("t") == "changed").Select(m => m.GetProperty("d").GetInt32()));
        }

        if (listening is not null)
        {
            // Events of different operations can change places.
            Assert.Equal(values, (await Read(listening, values.Length)).Order());
        }
    }

    [Theory]
    [InlineData("reject", "UnavailableExceptionFallbackException: The room is full.")]
    [InlineData("unknown-command", "UnavailableExceptionFallbackException: This room has no command 'fly'.")]
    [InlineData("not-committed", "RoomNotCommittedException: The change could not be saved and was rolled back.")]
    public async Task What_a_rooms_own_grain_method_throws_reaches_a_caller_on_an_older_silo_with_its_message(string how, string expected)
    {
        (RoomAddress room, _) = await CreatedOn(New.SiloAddress, new FakeGateway(Client.Grains));

        Assert.Equal(expected, await Old.Fail(room, how));
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("unknown-command")]
    public async Task A_room_without_rollback_on_an_older_silo_does_not_save_what_a_rejection_of_a_room_on_a_new_one_ended(string how)
    {
        FakeGateway gateway = new(Client.Grains);
        (RoomAddress called, _) = await CreatedOn(New.SiloAddress, gateway);
        (RoomAddress calling, _) = await CreatedOn(Old.SiloAddress, gateway, UpgradeRoomWithoutRollback.Type);
        Assert.Equal(1, await Add(Client, calling, 1));

        RoomReply failed = await gateway.Command(calling, "alice", "a1", "add-and-call", new UpgradeCall(10, called.Id, how));

        // The next command saves the state, with whatever the failed one left in it.
        Assert.Equal(101, await Add(Client, calling, 100));
        Assert.Equal("handler-error", failed.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_room_throws_is_lost_until_the_upgrade_is_over_when_an_older_silo_sends_it_or_passes_it_on(bool roomIsOnOlderSilo)
    {
        (RoomAddress room, _) = await CreatedOn(roomIsOnOlderSilo ? Old.SiloAddress : New.SiloAddress, new FakeGateway(Client.Grains));
        _cluster.GatewayPorts.Clear();
        _cluster.GatewayPorts.Add(Old.GatewayPort);
        await using TestNode client = await TestNode.StartGatewayOnly(_cluster);

        IUpgradeRoom grain = client.Grains.GetGrain<IUpgradeRoom>(room.ToGrainId());
        await Assert.ThrowsAsync<CodecNotFoundException>(() => grain.Fail("not-committed").WaitAsync(s_limit));
        await Assert.ThrowsAsync<CodecNotFoundException>(() => grain.Fail("reject").WaitAsync(s_limit));
    }
}
