using System.Diagnostics;
using GrainWire.Internal;
using GrainWire.Protocol;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Orleans.TestingHost;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// Server code that hears rooms through <see cref="IRoomEvents"/>, on a real silo. There are two listening processes: the
/// cluster's client, which is only an Orleans client, and the silo itself.
/// </summary>
[Collection(ClusterCollection.Name)]
public class RoomEventListeningTests(ClusterFixture fixture)
{
    private const string Topic = "task-1";
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(15);

    private readonly FakeGateway _gateway = new(fixture.Cluster.Client);

    private IServiceProvider SiloServices => Assert.IsType<InProcessSiloHandle>(fixture.Cluster.Primary).SiloHost.Services;

    private IRoomEvents Client => fixture.Cluster.Client.ServiceProvider.GetRequiredService<IRoomEvents>();

    private IRoomEvents Silo => SiloServices.GetRequiredService<IRoomEvents>();

    private IScriptedRoom Grain(RoomAddress room) => fixture.Cluster.Client.GetGrain<IScriptedRoom>(room.ToGrainId());

    private async Task<(RoomAddress Room, string Incarnation)> Created(string type = "scripted")
    {
        RoomAddress room = Rooms.New(type);
        RoomReply join = await _gateway.Join(room, "alice", "a1");
        Assert.Equal(ReplyStatus.Ok, join.Status);
        return (room, join.Incarnation!);
    }

    private async Task Run(RoomAddress room, Action<ScriptedRoom> code)
    {
        RoomScript.For(room.Id).Run = r =>
        {
            code(r);
            return Task.FromResult<object?>(null);
        };
        Assert.Equal(ReplyStatus.Ok, (await _gateway.Command(room, "alice", "a1", "run")).Status);
    }

    private Task Send(RoomAddress room, string name) => Run(room, r => r.ToServer(Topic, name));

    /// <summary>Reads as many events as asked for; fewer when the subscription ends before.</summary>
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

    private static Task<List<string>> ReadToEnd(RoomEventSubscription subscription) => Read(subscription, int.MaxValue);

    /// <summary>
    /// Subscribes to a room that was full when another subscription was given back. That is told one way, so the room can
    /// get this request first.
    /// </summary>
    private async Task<RoomEventSubscription> SubscribeOnceThereIsRoom(RoomAddress room, string incarnation, string topic)
    {
        RoomEventSubscription? subscription = null;
        DateTime deadline = DateTime.UtcNow + s_limit;
        while (subscription is null)
        {
            try
            {
                subscription = await Client.SubscribeAsync(room, incarnation, topic);
            }
            catch (RoomEventsRefusedException refused) when (refused.Code == "too-many-subscriptions" && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }
        }

        return subscription;
    }

    // ---------------------------------------------------------------- hearing a room

    [Theory]
    [InlineData("scripted")]
    [InlineData("pscripted")]
    [InlineData("scripted-none")]
    [InlineData("pscripted-none")]
    public async Task Two_processes_hear_a_room_and_each_subscription_that_is_disposed_leaves_the_others_live(string type)
    {
        (RoomAddress room, string incarnation) = await Created(type);
        await using RoomEventSubscription one = await Client.SubscribeAsync(room, incarnation, Topic);
        await using RoomEventSubscription two = await Client.SubscribeAsync(room, incarnation, Topic);
        await using RoomEventSubscription silo = await Silo.SubscribeAsync(room, incarnation, Topic);
        await using RoomEventSubscription other = await Client.SubscribeAsync(room, incarnation, "task-2");

        await Run(room, r =>
        {
            r.ToServer(Topic, "first", new { Text = "é" });
            r.ToServer("task-2", "other");
        });
        await one.DisposeAsync();
        await Send(room, "second");
        Assert.Equal(["first", "second"], await Read(two, 2));
        Assert.Equal(["first", "second"], await Read(silo, 2));
        Assert.Equal(["other"], await Read(other, 1));

        // Now a whole process leaves.
        await two.DisposeAsync();
        await other.DisposeAsync();
        await Send(room, "third");
        Assert.Equal(["third"], await Read(silo, 1));
        Assert.Null(silo.End);
        Assert.Empty(await ReadToEnd(one));
        Assert.Equal(RoomEventsEnd.Disposed, one.End);
    }

    [Fact]
    public async Task A_subscription_followed_by_a_read_of_the_room_leaves_no_change_out()
    {
        (RoomAddress room, string incarnation) = await Created();
        RoomScript.For(room.Id).Run = r =>
        {
            r.State.Changes++;
            r.ToServer(Topic, "changed", r.State.Changes);
            return Task.FromResult<object?>(null);
        };
        using CancellationTokenSource done = new();
        Task changes = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                await _gateway.Command(room, "alice", "a1", "run");
            }
        });

        for (int i = 0; i < 20; i++)
        {
            await using RoomEventSubscription subscription = await (i % 2 == 0 ? Client : Silo).SubscribeAsync(room, incarnation, Topic);
            int read = FakeGateway.Read<int>((await _gateway.Command(room, "alice", "a1", "changes")).Data);

            // Events can change places, so wait for those that should be there and not for the first ones.
            HashSet<int> missing = [.. Enumerable.Range(read + 1, 5)];
            using CancellationTokenSource limit = new(s_limit);
            await foreach (RoomServerEvent change in subscription.ReadAllAsync(limit.Token))
            {
                missing.Remove(change.Data.As<int>());
                if (missing.Count == 0)
                {
                    break;
                }
            }

            Assert.Empty(missing);
        }

        await done.CancelAsync();
        await changes.WaitAsync(s_limit);
    }

    [Fact]
    public async Task A_room_can_subscribe_to_another_one()
    {
        (RoomAddress room, string incarnation) = await Created();
        (RoomAddress listening, _) = await Created();
        RoomEventSubscription? subscription = null;
        RoomScript.For(listening.Id).Run = async _ =>
        {
            subscription = await Silo.SubscribeAsync(room, incarnation, Topic);
            return null;
        };

        Assert.Equal(ReplyStatus.Ok, (await _gateway.Command(listening, "alice", "a1", "run")).Status);
        await Send(room, "changed");

        Assert.Equal(["changed"], await Read(subscription!, 1));
        await subscription!.DisposeAsync();
    }

    [Fact]
    public async Task A_reader_that_does_not_read_holds_up_neither_the_room_nor_the_other_readers()
    {
        (RoomAddress room, string incarnation) = await Created();
        await using RoomEventSubscription slow = await Client.SubscribeAsync(room, incarnation, Topic);
        await using RoomEventSubscription fast = await Client.SubscribeAsync(room, incarnation, Topic);

        // Twice of what may wait in a subscription. The fast one is read after each operation, since a reader that the
        // machine holds up for four of them would be a slow one too.
        for (int i = 0; i < 8; i++)
        {
            await Run(room, r =>
            {
                for (int n = 0; n < 64; n++)
                {
                    r.ToServer(Topic, "changed");
                }
            });
            Assert.Equal(64, (await Read(fast, 64)).Count);
        }

        Assert.Null(fast.End);
        Assert.Empty(await ReadToEnd(slow));
        Assert.Equal(RoomEventsEnd.Overflow, slow.End);
    }

    // ---------------------------------------------------------------- rooms that cannot be heard

    [Theory]
    [InlineData("scripted")]
    [InlineData("pscripted")]
    public async Task A_room_that_does_not_exist_is_not_found_and_is_not_created(string type)
    {
        RoomAddress room = Rooms.New(type);

        RoomEventsRefusedException refused = await Assert.ThrowsAsync<RoomEventsRefusedException>(() => Client.SubscribeAsync(room, "i1", Topic));

        Assert.Equal("room-not-found", refused.Code);
        Assert.Equal(Wire.Codes.RoomNotFound, (await _gateway.Join(room, "alice", "a1", create: false)).Code);
    }

    [Theory]
    [InlineData("scripted")]
    [InlineData("pscripted")]
    public async Task A_room_created_again_is_another_one_and_gives_nothing_to_those_who_listened_to_the_first(string type)
    {
        (RoomAddress room, string incarnation) = await Created(type);
        await using RoomEventSubscription first = await Client.SubscribeAsync(room, incarnation, Topic);
        await Run(room, r => r.Close());
        string next = (await _gateway.Join(room, "alice", "a1")).Incarnation!;
        Assert.NotEqual(incarnation, next);

        RoomEventsRefusedException refused = await Assert.ThrowsAsync<RoomEventsRefusedException>(() => Client.SubscribeAsync(room, incarnation, Topic));
        await using RoomEventSubscription second = await Client.SubscribeAsync(room, next, Topic);
        await Send(room, "changed");

        Assert.Equal("stale-room", refused.Code);
        Assert.Equal(["changed"], await Read(second, 1));
        Assert.Empty(await ReadToEnd(first));
        Assert.Equal(RoomEventsEnd.RoomClosed, first.End);
    }

    // ---------------------------------------------------------------- how a room ends its subscriptions

    [Theory]
    [InlineData("scripted")]
    [InlineData("pscripted")]
    public async Task A_room_that_closes_ends_its_subscriptions_after_what_it_sent_before(string type)
    {
        (RoomAddress room, string incarnation) = await Created(type);
        await using RoomEventSubscription client = await Client.SubscribeAsync(room, incarnation, Topic);
        await using RoomEventSubscription silo = await Silo.SubscribeAsync(room, incarnation, "task-2");
        await Send(room, "before");
        Assert.Equal(["before"], await Read(client, 1));

        await Run(room, r =>
        {
            r.ToServer(Topic, "dropped");
            r.Close();
        });

        Assert.Empty(await ReadToEnd(client));
        Assert.Empty(await ReadToEnd(silo));
        Assert.Equal((RoomEventsEnd.RoomClosed, RoomEventsEnd.RoomClosed), (client.End, silo.End));
    }

    [Fact]
    public async Task An_in_memory_room_ends_with_its_last_member_whoever_listens()
    {
        (RoomAddress room, string incarnation) = await Created();
        await using RoomEventSubscription subscription = await Client.SubscribeAsync(room, incarnation, Topic);

        await _gateway.Detach(room, "a1");

        Assert.Empty(await ReadToEnd(subscription));
        Assert.Equal(RoomEventsEnd.RoomClosed, subscription.End);
        Assert.Equal(Wire.Codes.RoomNotFound, (await _gateway.Join(room, "alice", "a1", create: false)).Code);
    }

    [Fact]
    public async Task A_stored_room_that_is_deactivated_interrupts_and_can_be_heard_again()
    {
        (RoomAddress room, string incarnation) = await Created("pscripted");
        await using RoomEventSubscription first = await Client.SubscribeAsync(room, incarnation, Topic);
        await Send(room, "before");

        await Grain(room).Deactivate();

        Assert.Equal(["before"], await ReadToEnd(first));
        Assert.Equal(RoomEventsEnd.Interrupted, first.End);
        await using RoomEventSubscription second = await Client.SubscribeAsync(room, incarnation, Topic);
        await Send(room, "after");
        Assert.Equal(["after"], await Read(second, 1));
    }

    [Fact]
    public async Task An_in_memory_room_that_is_deactivated_is_lost_and_says_that_it_has_closed()
    {
        (RoomAddress room, string incarnation) = await Created();
        await using RoomEventSubscription subscription = await Client.SubscribeAsync(room, incarnation, Topic);

        await Grain(room).Deactivate();

        Assert.Empty(await ReadToEnd(subscription));
        Assert.Equal(RoomEventsEnd.RoomClosed, subscription.End);
        Assert.Equal("room-not-found", (await Assert.ThrowsAsync<RoomEventsRefusedException>(
            () => Client.SubscribeAsync(room, incarnation, Topic))).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_delete_ends_the_subscriptions_only_when_the_room_is_gone_all_the_same(bool gone)
    {
        (RoomAddress room, string incarnation) = await Created("pscripted");
        await using RoomEventSubscription first = await Client.SubscribeAsync(room, incarnation, Topic);
        System.Collections.Concurrent.ConcurrentDictionary<string, bool> fails = gone ? SharedTestStorage.FailAfterRecordClears : SharedTestStorage.FailWrites;
        fails[room.Id] = true;
        try
        {
            RoomScript.For(room.Id).Run = r =>
            {
                r.Close();
                return Task.FromResult<object?>(null);
            };
            Assert.Equal(Wire.Codes.NotCommitted, (await _gateway.Command(room, "alice", "a1", "run")).Code);
        }
        finally
        {
            fails.TryRemove(room.Id, out _);
        }

        // The same activation may have a new room now.
        string next = (await _gateway.Join(room, "alice", "a1")).Incarnation!;
        Assert.Equal(gone, next != incarnation);
        await Send(room, "changed");

        if (gone)
        {
            Assert.Empty(await ReadToEnd(first));
            Assert.Equal(RoomEventsEnd.RoomClosed, first.End);
        }
        else
        {
            Assert.Equal(["changed"], await Read(first, 1));
        }
    }

    // ---------------------------------------------------------------- leases and limits

    [Fact]
    public async Task A_room_forgets_a_process_that_has_gone_and_keeps_one_that_renews()
    {
        using MetricRecorder recorder = new(SiloServices, RoomMetrics.MeterName);
        (string, string) type = ("grainwire.room.type", "scripted-lease");
        double Observed(string instrument)
        {
            recorder.Observe();
            return recorder.Sum(instrument, type);
        }

        (RoomAddress room, string incarnation) = await Created("scripted-lease");
        RecordingListener gone = RoomScript.For(room.Id).Listeners.GetOrAdd("gone", _ => new RecordingListener());
        await using RoomEventSubscription alive = await Client.SubscribeAsync(room, incarnation, Topic);
        Assert.Null(await Grain(room).ListenHere("gone", 1, Topic));
        Assert.Null(await Grain(room).ListenHere("gone", 2, "task-2"));
        await Send(room, "both");
        Assert.Equal(["both"], gone.Events);
        Assert.Equal((2, 3), (Observed("grainwire.room.listeners"), Observed("grainwire.room.subscriptions")));

        // The client subscribed before the process that has gone was last heard from. So a room that drops the one for its
        // age would drop the client with it, unless a renewal has come since. The lease is 6 seconds and the client renews
        // every 2.4, so only a pause of the test process of more than 3 seconds takes the client along, far longer than a
        // busy machine stops for.
        await Until(() => Observed("grainwire.room.listeners") == 1, "the room to forget the process that has gone");
        await Send(room, "one");

        Assert.Equal(["both"], gone.Events);
        Assert.Equal(["both", "one"], await Read(alive, 2));
        Assert.Equal((1, 1), (Observed("grainwire.room.listeners"), Observed("grainwire.room.subscriptions")));
        await Run(room, r => r.Close());
        Assert.Equal((0, 0), (Observed("grainwire.room.listeners"), Observed("grainwire.room.subscriptions")));
    }

    [Fact]
    public async Task A_room_keeps_to_the_lease_it_tells_a_process()
    {
        const string type = "scripted-tiny-lease";
        RoomTable table = SiloServices.GetRequiredService<RoomTable>();
        (RoomAddress room, string incarnation) = await Created(type);
        RoomEventSubscribeRequest request = Request(incarnation, 1);
        long asked = Stopwatch.GetTimestamp();

        RoomEventSubscribeReply reply = await Events(room).SubscribeEvents(request);

        Assert.Equal((null, TimeSpan.FromMilliseconds(250)), (reply.Refusal, reply.Lease));
        await Until(() => table.Listeners.Single(entry => entry.RoomType == type).Subscriptions == 0, "the lease to run out");
        Assert.True(Stopwatch.GetElapsedTime(asked) >= reply.Lease);
        RoomEventRenewReply renewed = await Events(room).RenewEvents(
            new RoomEventRenewRequest { Process = request.Process, Incarnation = incarnation, Numbers = [1], UpTo = 1 });
        Assert.Equal(reply.Lease, renewed.Lease);
        Assert.Equal([1], renewed.Unknown);
    }

    [Fact]
    public async Task A_request_to_subscribe_tells_the_room_what_its_process_has_given_up()
    {
        (RoomAddress room, string incarnation) = await Created();
        RoomEventSubscribeRequest request = Request(incarnation, 1);
        Assert.Null((await Events(room).SubscribeEvents(request)).Refusal);
        request.Number = 2;
        request.Lowest = 2;
        Assert.Null((await Events(room).SubscribeEvents(request)).Refusal);

        RoomEventRenewReply reply = await Events(room).RenewEvents(
            new RoomEventRenewRequest { Process = request.Process, Incarnation = incarnation, Numbers = [1, 2], UpTo = 2 });

        Assert.Equal([1], reply.Unknown);
    }

    private IRoomEventGrain Events(RoomAddress room) => fixture.Cluster.Client.GetGrain<IRoomEventGrain>(room.ToGrainId());

    /// <summary>The request of a process that never renews and is never told anything.</summary>
    private RoomEventSubscribeRequest Request(string incarnation, long number) => new()
    {
        Process = new RoomEventProcess
        {
            Id = Guid.NewGuid().ToString("N"),
            Observer = fixture.Cluster.Client.CreateObjectReference<IRoomEventObserver>(new RecordingListener())
        },
        Incarnation = incarnation,
        Topic = Topic,
        Number = number,
    };

    [Fact]
    public async Task A_room_takes_64_processes_and_one_that_leaves_makes_room()
    {
        (RoomAddress room, string incarnation) = await Created();
        for (int i = 0; i < 64; i++)
        {
            RoomScript.For(room.Id).Listeners[$"p{i}"] = new RecordingListener();
            Assert.Null(await Grain(room).ListenHere($"p{i}", 1, Topic));
        }

        RoomEventsRefusedException refused = await Assert.ThrowsAsync<RoomEventsRefusedException>(() => Client.SubscribeAsync(room, incarnation, Topic));
        Assert.Equal("too-many-subscriptions", refused.Code);
        Assert.Null(await Grain(room).ListenHere("p0", 2, "task-2"));

        await fixture.Cluster.Client.GetGrain<IRoomEventGrain>(room.ToGrainId())
            .UnsubscribeEvents(new RoomEventUnsubscribeRequest { ProcessId = "p1", Incarnation = incarnation, Number = 1 });
        await using RoomEventSubscription subscription = await SubscribeOnceThereIsRoom(room, incarnation, Topic);
        await Send(room, "changed");
        Assert.Equal(["changed"], await Read(subscription, 1));
    }

    [Fact]
    public async Task A_room_takes_4096_subscriptions_and_goes_on_sending_to_them()
    {
        (RoomAddress room, string incarnation) = await Created();
        List<RoomEventSubscription> subscriptions = [];
        for (int i = 0; i < 4_096; i += 256)
        {
            subscriptions.AddRange(await Task.WhenAll(Enumerable.Range(i, 256).Select(n => Client.SubscribeAsync(room, incarnation, $"task-{n}"))));
        }

        Assert.Equal("too-many-subscriptions", (await Assert.ThrowsAsync<RoomEventsRefusedException>(
            () => Silo.SubscribeAsync(room, incarnation, Topic))).Code);
        await Send(room, "changed");
        Assert.Equal(["changed"], await Read(subscriptions[1], 1));

        await subscriptions[0].DisposeAsync();
        await using RoomEventSubscription next = await SubscribeOnceThereIsRoom(room, incarnation, "task-0");
        foreach (RoomEventSubscription subscription in subscriptions)
        {
            await subscription.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------- what is measured in a process

    [Fact]
    public async Task A_process_reports_its_subscriptions_how_they_ended_and_what_an_overflow_dropped()
    {
        using MetricRecorder recorder = new(fixture.Cluster.Client.ServiceProvider, RoomMetrics.MeterName);
        const string type = "pscripted-none";
        double Observed()
        {
            recorder.Observe();
            return recorder.Sum("grainwire.events.subscriptions", ("grainwire.room.type", type));
        }

        double Ended(string end) => recorder.Sum("grainwire.events.ended", ("grainwire.room.type", type), ("grainwire.events.end", end));
        (RoomAddress room, string incarnation) = await Created(type);
        double before = Observed();
        RoomEventSubscription disposed = await Client.SubscribeAsync(room, incarnation, "task-2");
        RoomEventSubscription overflows = await Client.SubscribeAsync(room, incarnation, Topic);
        await Assert.ThrowsAsync<RoomEventsRefusedException>(() => Client.SubscribeAsync(room, "another", Topic));
        Assert.Equal(before + 2, Observed());

        await disposed.DisposeAsync();
        for (int i = 0; i < 5; i++)
        {
            await Run(room, r =>
            {
                for (int n = 0; n < 60; n++)
                {
                    r.ToServer(Topic, "changed");
                }
            });
        }

        await Until(() => overflows.End is not null, "the overflow");
        RoomEventSubscription interrupted = await Client.SubscribeAsync(room, incarnation, Topic);
        await Grain(room).Deactivate();
        await Until(() => interrupted.End is not null, "the deactivation");
        RoomEventSubscription closed = await Client.SubscribeAsync(room, incarnation, Topic);
        await Run(room, r => r.Close());
        await Until(() => Ended("room_closed") == 1, "the close");

        Assert.Equal(RoomEventsEnd.RoomClosed, closed.End);
        Assert.Equal((1, 1, 1), (Ended("disposed"), Ended("overflow"), Ended("interrupted")));

        // The 256 that waited and the one after them. What came for it later had nobody to go to.
        Assert.Equal(257, recorder.Sum("grainwire.events.dropped", ("grainwire.room.type", type)));
        Assert.Equal(before, Observed());
    }
}
