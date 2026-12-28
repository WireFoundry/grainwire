using GrainWire.Internal;
using GrainWire.Tests.Support;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// The process's side of the subscriptions to rooms' events (<see cref="RoomEvents"/>): its renewals, what it does when a
/// room does not answer or has forgotten it, and its limits. The rooms are <see cref="FakeEventRooms"/>.
/// </summary>
public sealed class RoomEventsTests : IDisposable
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);
    private readonly FakeEventRooms _rooms = new();

    public void Dispose() => _rooms.Dispose();

    private Task<RoomEventSubscription> Subscribe(FakeEventRoom room, string topic = "task-1", CancellationToken cancellationToken = default) =>
        _rooms.Events.SubscribeAsync(room.Address, "i1", topic, cancellationToken).WaitAsync(s_limit);

    private void Pass(double seconds) => _rooms.Time.Advance(TimeSpan.FromSeconds(seconds));

    /// <summary>
    /// Moves the clock to the next renewal. A room answers inside the call unless the test says otherwise, so the process has
    /// the answer when this returns.
    /// </summary>
    private void Renew(FakeEventRoom room)
    {
        int before = room.Renewals.Count;
        Pass(10);
        Assert.True(room.Renewals.Count > before);
    }

    private static async Task<List<string>> ReadToEnd(RoomEventSubscription subscription)
    {
        using CancellationTokenSource limit = new(s_limit);
        List<string> names = [];
        await foreach (RoomServerEvent change in subscription.ReadAllAsync(limit.Token))
        {
            names.Add(change.Name);
        }

        return names;
    }

    // ---------------------------------------------------------------- subscribing and disposing

    [Theory]
    [InlineData("", "agent-1", "i1", "task-1", "room")]
    [InlineData("tasks", "agent/1", "i1", "task-1", "room")]
    [InlineData("tasks", "agent-1", "", "task-1", "incarnation")]
    [InlineData("tasks", "agent-1", null, "task-1", "incarnation")]
    [InlineData("tasks", "agent-1", "i1", "*", "topic")]
    [InlineData("tasks", "agent-1", "i1", null, "topic")]
    public async Task What_no_room_can_have_is_refused_without_asking_one(string type, string id, string? incarnation, string? topic, string blamed)
    {
        ArgumentException refused = await Assert.ThrowsAnyAsync<ArgumentException>(
            () => _rooms.Events.SubscribeAsync(new RoomAddress(type, id), incarnation!, topic!));

        Assert.Equal(blamed, refused.ParamName);
        Assert.Equal(0, _rooms.Observers);
    }

    [Fact]
    public async Task Disposing_one_subscription_leaves_the_others_and_removes_its_own_registration()
    {
        FakeEventRoom room = _rooms.Room();
        RoomEventSubscription first = await Subscribe(room);
        RoomEventSubscription second = await Subscribe(room);

        await first.DisposeAsync();
        room.Send(("task-1", "changed", null));

        Assert.Equal(["+1", "+2", "-1"], room.Calls);
        Assert.Null(second.End);
        await second.DisposeAsync();
        await second.DisposeAsync();
        Assert.Equal(["+1", "+2", "-1", "-2"], room.Calls);
        Assert.Equal(0, room.Subscriptions);

        // Nothing is renewed for a room nobody listens to.
        Assert.Equal(0, _rooms.Time.Timers);
    }

    [Fact]
    public async Task A_process_makes_one_observer_also_when_its_first_subscriptions_come_together()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => Subscribe(_rooms.Room($"agent-{i % 4}")))));

        Assert.Equal(1, _rooms.Observers);
    }

    [Theory]
    [InlineData("room-not-found")]
    [InlineData("stale-room")]
    [InlineData("too-many-subscriptions")]
    public async Task A_refusal_of_the_room_says_why_and_leaves_nothing_behind(string code)
    {
        FakeEventRoom room = _rooms.Room();
        room.OnSubscribe = _ => Task.FromResult(new RoomEventSubscribeReply { Refusal = code });

        RoomEventsRefusedException refused = await Assert.ThrowsAsync<RoomEventsRefusedException>(() => Subscribe(room));

        Assert.Equal(code, refused.Code);
        Assert.Empty(room.Calls);
        Assert.Equal(0, _rooms.Time.Timers);
    }

    [Fact]
    public async Task A_canceled_subscription_is_removed_only_after_the_room_has_answered()
    {
        FakeEventRoom room = _rooms.Room();
        TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        room.OnSubscribe = async request =>
        {
            await answer.Task;
            return room.Register(request);
        };
        using CancellationTokenSource cancel = new();
        Task<RoomEventSubscription> subscribing = _rooms.Events.SubscribeAsync(room.Address, "i1", "task-1", cancel.Token);
        await Until(() => _rooms.Time.Timers == 1, "the request");

        await cancel.CancelAsync();
        OperationCanceledException canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscribing.WaitAsync(s_limit));

        Assert.Equal(cancel.Token, canceled.CancellationToken);
        Assert.Empty(room.Calls);
        Assert.Equal(0, _rooms.Time.Timers);
        answer.SetResult();
        await Until(() => room.Calls.Count == 2, "the removal");
        Assert.Equal(["+1", "-1"], room.Calls);
    }

    [Fact]
    public async Task A_token_that_is_canceled_already_asks_nobody()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Subscribe(_rooms.Room(), cancellationToken: new CancellationToken(canceled: true)));

        Assert.Empty(_rooms.Room().Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_that_fails_surfaces_and_what_the_room_registered_all_the_same_is_removed(bool atOnce)
    {
        FakeEventRoom room = _rooms.Room();
        room.OnSubscribe = request =>
        {
            room.Register(request);
            return atOnce ? throw new TimeoutException("lost") : Task.FromException<RoomEventSubscribeReply>(new TimeoutException("lost"));
        };

        await Assert.ThrowsAsync<TimeoutException>(() => Subscribe(room));

        await Until(() => room.Subscriptions == 0, "the removal");
        Assert.Equal(0, _rooms.Time.Timers);
        room.OnSubscribe = null;
        Assert.Null((await Subscribe(room)).End);
    }

    // ---------------------------------------------------------------- renewals

    [Fact]
    public async Task A_room_is_renewed_every_ten_seconds_with_all_its_subscriptions_in_one_request()
    {
        FakeEventRoom room = _rooms.Room();
        FakeEventRoom other = _rooms.Room("agent-2");
        await Subscribe(room);
        await Subscribe(other);
        await Subscribe(room, "task-2");

        Pass(9.999);
        Assert.Empty(room.Renewals);
        Pass(0.001);

        RoomEventRenewRequest renewal = Assert.Single(room.Renewals);
        Assert.Equal([1, 3], renewal.Numbers.Order());
        Assert.Equal(3, renewal.UpTo);
        Assert.Equal([2], Assert.Single(other.Renewals).Numbers);
    }

    [Fact]
    public async Task A_room_with_a_shorter_lease_is_renewed_after_two_fifths_of_it()
    {
        FakeEventRoom room = _rooms.Room();
        room.LeaseTimeout = TimeSpan.FromSeconds(5);
        await Subscribe(room);

        Pass(1.999);
        Assert.Empty(room.Renewals);
        Pass(0.001);
        Assert.Single(room.Renewals);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1_000_000)]
    public async Task A_lease_no_app_should_set_neither_stops_the_renewals_nor_lets_them_follow_without_a_pause(int days)
    {
        FakeEventRoom room = _rooms.Room();
        room.LeaseTimeout = TimeSpan.FromDays(days);
        RoomEventSubscription subscription = await Subscribe(room);

        Pass(0.099);
        Assert.Empty(room.Renewals);
        Renew(room);
        Assert.Null(subscription.End);

        // The answers count too.
        room.StartAgain();
        Renew(room);
        await Until(() => subscription.End is RoomEventsEnd.Interrupted, "the answer that the subscription is lost");
    }

    [Fact]
    public async Task An_app_that_keeps_subscribing_does_not_put_off_the_renewal_that_finds_a_lost_subscription()
    {
        FakeEventRoom room = _rooms.Room();
        RoomEventSubscription lost = await Subscribe(room);
        room.StartAgain();
        List<RoomEventSubscription> later = [];

        for (int second = 0; second < 10; second++)
        {
            Assert.Null(lost.End);
            later.Add(await Subscribe(room));
            Pass(1);
        }

        Assert.Equal(RoomEventsEnd.Interrupted, lost.End);
        Assert.All(later, subscription => Assert.Null(subscription.End));
    }

    [Fact]
    public async Task A_subscription_to_a_room_that_started_again_ends_and_the_next_one_works()
    {
        FakeEventRoom room = _rooms.Room();
        RoomEventSubscription first = await Subscribe(room);
        room.Send(("task-1", "before", null));
        room.StartAgain();
        room.Send(("task-1", "missed", null));

        Pass(10);

        Assert.Equal(["before"], await ReadToEnd(first));
        Assert.Equal(RoomEventsEnd.Interrupted, first.End);
        RoomEventSubscription second = await Subscribe(room);
        room.Send(("task-1", "after", null));
        room.Exists = false;
        Pass(10);
        Assert.Equal(["after"], await ReadToEnd(second));
        Assert.Equal(RoomEventsEnd.RoomClosed, second.End);

        // The room has neither any more, so nobody has to tell it.
        Assert.Equal(["+1", "+2"], room.Calls);
        Assert.Equal(0, _rooms.Time.Timers);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Confirmations_of_later_subscriptions_do_not_keep_a_lost_one_alive_when_no_renewal_is_answered(bool hangs)
    {
        FakeEventRoom room = _rooms.Room();
        RoomEventSubscription lost = await Subscribe(room);
        room.StartAgain();
        room.OnRenew = _ => hangs
            ? new TaskCompletionSource<RoomEventRenewReply>().Task
            : Task.FromException<RoomEventRenewReply>(new TimeoutException("no answer"));
        List<RoomEventSubscription> later = [];
        for (int i = 0; i < 4; i++)
        {
            Pass(5);
            later.Add(await Subscribe(room));
        }

        Pass(4.999);
        Assert.Null(lost.End);
        Pass(0.001);
        Assert.Equal(RoomEventsEnd.Interrupted, lost.End);
        Assert.All(later, subscription => Assert.Null(subscription.End));

        // Each later one ends a lease after its own request, at 5, 10, 15 and 20 s. The renewal at 40 s, the first that is
        // answered, comes in time for the last one.
        Pass(5);
        Assert.Equal([RoomEventsEnd.Interrupted, null, null, null], later.Select(subscription => subscription.End));
        room.OnRenew = null;
        Pass(60);
        Assert.Equal([RoomEventsEnd.Interrupted, RoomEventsEnd.Interrupted, RoomEventsEnd.Interrupted, null],
            later.Select(subscription => subscription.End));
    }

    [Fact]
    public async Task A_lost_removal_is_made_good_by_the_next_subscription_when_all_are_too_short_for_a_renewal()
    {
        FakeEventRoom room = _rooms.Room();
        room.LoseUnsubscribes = 1;
        await (await Subscribe(room)).DisposeAsync();
        Assert.Equal(1, room.Subscriptions);

        for (int i = 0; i < 8; i++)
        {
            Pass(4);
            room.CheckLeases();
            RoomEventSubscription next = await Subscribe(room);
            Assert.Equal(1, room.Subscriptions);
            Pass(1);
            await next.DisposeAsync();
            Assert.Equal(0, room.Subscriptions);
        }

        Assert.Empty(room.Renewals);
    }

    [Fact]
    public async Task A_lost_removal_is_made_good_also_when_the_short_subscriptions_overlap_and_no_renewal_is_answered()
    {
        FakeEventRoom room = _rooms.Room();
        room.OnRenew = _ => Task.FromException<RoomEventRenewReply>(new TimeoutException("no answer"));
        room.LoseUnsubscribes = 1;
        RoomEventSubscription last = await Subscribe(room);
        for (int i = 0; i < 8; i++)
        {
            Pass(5);
            room.CheckLeases();
            RoomEventSubscription next = await Subscribe(room);
            await last.DisposeAsync();
            last = next;
        }

        Assert.NotEmpty(room.Renewals);
        Assert.Equal(1, room.Subscriptions);
        Assert.Null(last.End);
    }

    [Fact]
    public async Task A_very_short_lease_is_the_same_one_for_the_room_and_the_process()
    {
        FakeEventRoom room = _rooms.Room();
        room.LeaseTimeout = TimeSpan.FromMilliseconds(50);
        TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        room.OnSubscribe = async request =>
        {
            RoomEventSubscribeReply reply = room.Register(request);
            await answer.Task;
            return reply;
        };
        void PassAndCheck(int times)
        {
            for (int i = 0; i < times; i++)
            {
                Pass(0.01);
                room.CheckLeases();
            }
        }

        Task<RoomEventSubscription> subscribing = _rooms.Events.SubscribeAsync(room.Address, "i1", "task-1");
        await Until(() => room.Calls.Count == 1, "the request");
        PassAndCheck(8);
        answer.SetResult();
        RoomEventSubscription subscription = await subscribing.WaitAsync(s_limit);
        Assert.Equal(1, room.Subscriptions);

        PassAndCheck(200);
        Assert.Equal(1, room.Subscriptions);
        Assert.Null(subscription.End);
        Assert.Equal(["+1"], room.Calls);
    }

    [Fact]
    public async Task What_a_renewal_leaves_out_is_removed_when_the_request_to_remove_it_was_lost()
    {
        FakeEventRoom room = _rooms.Room();
        await Subscribe(room);
        room.OnSubscribe = async request =>
        {
            room.Register(request);
            await Task.Yield();
            return new RoomEventSubscribeReply { Refusal = "too-many-subscriptions" };
        };
        await Assert.ThrowsAsync<RoomEventsRefusedException>(() => Subscribe(room));
        Assert.Equal(2, room.Subscriptions);

        Renew(room);

        Assert.Equal(1, room.Subscriptions);
    }

    // ---------------------------------------------------------------- a room that does not answer

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_room_that_has_not_answered_for_a_whole_lease_interrupts_counted_from_the_last_request_it_answered(bool hangs)
    {
        FakeEventRoom room = _rooms.Room();
        RoomEventSubscription subscription = await Subscribe(room);
        RoomEventSubscription lost = await Subscribe(room);
        TaskCompletionSource<RoomEventRenewReply> answer = new();
        room.OnRenew = _ => answer.Task;
        Pass(10);
        room.OnRenew = _ => hangs
            ? new TaskCompletionSource<RoomEventRenewReply>().Task
            : Task.FromException<RoomEventRenewReply>(new TimeoutException("no answer"));

        // Asked at 10 s and answered at 14 s: the lease lasts until 35 s, not until 39 s.
        Pass(4);
        answer.SetResult(new RoomEventRenewReply { RoomExists = true, Lease = room.LeaseTimeout, Unknown = [2] });
        await Until(() => lost.End is not null, "the answer");
        Pass(20.999);
        Assert.Null(subscription.End);
        Assert.Equal(3, room.Renewals.Count);
        Pass(0.001);

        Assert.Equal(RoomEventsEnd.Interrupted, subscription.End);
        Pass(60);
        Assert.Equal(3, room.Renewals.Count);
        Assert.Equal(0, _rooms.Time.Timers);
    }

    [Fact]
    public async Task One_answer_within_the_lease_keeps_the_subscription()
    {
        FakeEventRoom room = _rooms.Room();
        RoomEventSubscription subscription = await Subscribe(room);
        room.OnRenew = _ => room.Renewals.Count % 2 == 0
            ? Task.FromResult(room.Renew(room.Renewals[^1]))
            : Task.FromException<RoomEventRenewReply>(new TimeoutException("no answer"));

        for (int i = 0; i < 12; i++)
        {
            Renew(room);
        }

        Assert.Null(subscription.End);
    }

    [Fact]
    public async Task A_room_that_does_not_answer_holds_up_no_other()
    {
        FakeEventRoom silent = _rooms.Room();
        FakeEventRoom other = _rooms.Room("agent-2");
        RoomEventSubscription interrupted = await Subscribe(silent);
        RoomEventSubscription kept = await Subscribe(other);
        silent.OnRenew = _ => new TaskCompletionSource<RoomEventRenewReply>().Task;

        Pass(60);

        Assert.Equal(6, other.Renewals.Count);
        Assert.Equal(RoomEventsEnd.Interrupted, interrupted.End);
        Assert.Null(kept.End);
    }

    // ---------------------------------------------------------------- confirmations that are out of date

    [Fact]
    public async Task A_confirmation_that_a_renewal_has_overtaken_is_not_trusted_and_the_call_subscribes_again()
    {
        FakeEventRoom room = _rooms.Room();
        await Subscribe(room);
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        room.OnSubscribe = async request =>
        {
            // Registered, and forgotten before the confirmation arrives.
            RoomEventSubscribeReply reply = room.Register(request);
            if (request.Number == 2)
            {
                room.StartAgain();
                await first.Task;
            }

            return reply;
        };
        Task<RoomEventSubscription> subscribing = _rooms.Events.SubscribeAsync(room.Address, "i1", "task-1");
        await Until(() => room.Calls.Count == 2, "the request");
        Renew(room);

        first.SetResult();
        RoomEventSubscription subscription = await subscribing.WaitAsync(s_limit);
        room.Send(("task-1", "changed", null));
        await subscription.DisposeAsync();

        Assert.Equal(["+1", "+2", "-2", "+3", "-3"], room.Calls);
        Assert.Equal([2], room.Renewals[0].Pending);
    }

    [Theory]
    [InlineData(25, 24.999, 1)]
    [InlineData(25, 25, 2)]

    // Shorter than the process can know before the first answer.
    [InlineData(1, 0.999, 1)]
    [InlineData(1, 1, 2)]
    public async Task A_confirmation_that_was_under_way_for_a_whole_lease_is_not_trusted(int lease, double seconds, int requests)
    {
        FakeEventRoom room = _rooms.Room();
        room.LeaseTimeout = TimeSpan.FromSeconds(lease);
        TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        room.OnSubscribe = async request =>
        {
            RoomEventSubscribeReply reply = room.Register(request);
            await answer.Task;
            return reply;
        };
        room.OnRenew = _ => new TaskCompletionSource<RoomEventRenewReply>().Task;
        Task<RoomEventSubscription> subscribing = _rooms.Events.SubscribeAsync(room.Address, "i1", "task-1");
        await Until(() => room.Calls.Count == 1, "the request");

        Pass(seconds);
        answer.SetResult();

        Assert.Null((await subscribing.WaitAsync(s_limit)).End);
        Assert.Equal(requests, room.Calls.Count(call => call[0] == '+'));
        Assert.Equal(1, room.Subscriptions);
    }

    [Fact]
    public async Task A_subscription_under_way_while_an_older_one_is_given_up_counts_from_its_own_request()
    {
        FakeEventRoom room = _rooms.Room();
        RoomEventSubscription older = await Subscribe(room);
        room.OnRenew = _ => new TaskCompletionSource<RoomEventRenewReply>().Task;
        TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        room.OnSubscribe = async request =>
        {
            RoomEventSubscribeReply reply = room.Register(request);
            await answer.Task;
            return reply;
        };

        Pass(20);
        Task<RoomEventSubscription> subscribing = _rooms.Events.SubscribeAsync(room.Address, "i1", "task-1");
        await Until(() => room.Calls.Count == 2, "the request");
        Pass(5);
        Assert.Equal(RoomEventsEnd.Interrupted, older.End);
        answer.SetResult();

        RoomEventSubscription subscription = await subscribing.WaitAsync(s_limit);
        Assert.Equal(["+1", "+2"], room.Calls);
        Pass(19.999);
        Assert.Null(subscription.End);
        Pass(0.001);
        Assert.Equal(RoomEventsEnd.Interrupted, subscription.End);
    }

    [Fact]
    public async Task A_subscription_that_overflows_before_its_confirmation_is_given_out_ended_and_is_removed_from_the_room()
    {
        using MetricRecorder recorder = new(_rooms.Services, RoomMetrics.MeterName);
        FakeEventRoom room = _rooms.Room();
        room.OnSubscribe = request =>
        {
            RoomEventSubscribeReply reply = room.Register(request);
            for (int i = 0; i <= RoomEventSubscription.MaxWaitingEvents; i++)
            {
                room.Send(("task-1", "changed", null));
            }

            return Task.FromResult(reply);
        };

        RoomEventSubscription subscription = await Subscribe(room);

        Assert.Equal(RoomEventsEnd.Overflow, subscription.End);
        Assert.Equal(["+1", "-1"], room.Calls);
        Assert.Equal(0, _rooms.Time.Timers);

        // The app got it, so it counts, unlike the subscriptions that are given up without a word.
        Assert.Equal(1, recorder.Sum("grainwire.events.ended", ("grainwire.events.end", "overflow")));
        Assert.Equal(257, recorder.Sum("grainwire.events.dropped"));
    }

    // ---------------------------------------------------------------- limits

    [Fact]
    public async Task A_process_has_at_most_10000_subscriptions_and_one_that_ended_makes_room()
    {
        FakeEventRoom[] rooms = [.. Enumerable.Range(0, 5).Select(i => _rooms.Room($"agent-{i}"))];
        List<RoomEventSubscription> subscriptions = [];
        for (int i = 0; i < 10_000; i++)
        {
            subscriptions.Add(await Subscribe(rooms[i % rooms.Length]));
        }

        FakeEventRoom other = _rooms.Room("other");
        RoomEventsRefusedException refused = await Assert.ThrowsAsync<RoomEventsRefusedException>(() => Subscribe(other));
        Assert.Equal("too-many-subscriptions", refused.Code);
        Assert.Empty(other.Calls);

        await subscriptions[17].DisposeAsync();
        Assert.Null((await Subscribe(other)).End);
    }

    [Fact]
    public async Task What_waits_in_all_subscriptions_has_a_limit_that_ends_only_the_one_an_event_is_for()
    {
        const int full = RoomEventSubscription.MaxWaitingBytes;
        FakeEventRoom room = _rooms.Room();
        List<RoomEventSubscription> slow = [];
        for (int i = 0; i < WaitingPayloads.MaxBytes / full; i++)
        {
            slow.Add(await Subscribe(room, "large"));
        }

        RoomEventSubscription next = await Subscribe(room, "small");
        byte[] payload = new byte[full];
        room.Send(("large", "changed", payload));
        room.Send(("small", "empty", null));
        Assert.Null(next.End);

        room.Send(("small", "one-byte", new byte[1]));

        Assert.Equal(RoomEventsEnd.Overflow, next.End);
        Assert.Empty(await ReadToEnd(next));
        Assert.All(slow, subscription => Assert.Null(subscription.End));

        // One that has ended keeps its share while its events can still be read.
        slow[2].Finish(RoomEventsEnd.Interrupted);
        slow[3].Finish(RoomEventsEnd.RoomClosed);
        RoomEventSubscription refused = await Subscribe(room, "small");
        room.Send(("small", "one-byte", new byte[1]));
        Assert.Equal(RoomEventsEnd.Overflow, refused.End);

        // What is read or dropped makes room, each only once.
        await foreach (RoomServerEvent _ in slow[0].ReadAllAsync())
        {
            break;
        }

        await slow[0].DisposeAsync();
        await slow[1].DisposeAsync();
        Assert.Equal(["changed"], await ReadToEnd(slow[2]));
        await slow[2].DisposeAsync();
        await slow[3].DisposeAsync();
        RoomEventSubscription[] four =
            [await Subscribe(room, "again"), await Subscribe(room, "again"), await Subscribe(room, "again"), await Subscribe(room, "again")];
        room.Send(("again", "changed", payload));
        Assert.All(four, subscription => Assert.Null(subscription.End));
        RoomEventSubscription last = await Subscribe(room, "small");
        room.Send(("small", "one-byte", new byte[1]));
        Assert.Equal(RoomEventsEnd.Overflow, last.End);
    }

    // ---------------------------------------------------------------- the host stops

    [Fact]
    public async Task A_host_that_stops_ends_what_there_is_and_what_is_being_made_and_takes_nothing_new()
    {
        FakeEventRoom room = _rooms.Room();
        RoomEventSubscription subscription = await Subscribe(room);
        FakeEventRoom silent = _rooms.Room("agent-2");
        silent.OnSubscribe = _ => new TaskCompletionSource<RoomEventSubscribeReply>().Task;
        Task<RoomEventSubscription> subscribing = _rooms.Events.SubscribeAsync(silent.Address, "i1", "task-1");
        await Until(() => _rooms.Time.Timers == 2, "the request");

        await _rooms.Events.StopAsync(CancellationToken.None).WaitAsync(s_limit);

        Assert.Equal(RoomEventsEnd.Disposed, subscription.End);
        Assert.Equal(0, room.Subscriptions);
        Assert.Equal(["+1"], room.Calls);
        Assert.Empty(Assert.Single(room.Renewals).Numbers);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => subscribing.WaitAsync(s_limit));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Subscribe(room));
        Assert.Equal(0, _rooms.Time.Timers);
    }

    [Fact]
    public async Task A_host_that_stops_before_its_first_subscription_refuses_that_too()
    {
        await _rooms.Events.StopAsync(CancellationToken.None).WaitAsync(s_limit);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => Subscribe(_rooms.Room()));
        Assert.Equal(0, _rooms.Observers);
    }

    [Fact]
    public async Task A_host_that_stops_waits_two_seconds_for_a_room_that_does_not_answer_and_tells_the_others()
    {
        FakeEventRoom silent = _rooms.Room();
        FakeEventRoom failing = _rooms.Room("agent-2");
        FakeEventRoom other = _rooms.Room("agent-3");
        await Subscribe(silent);
        await Subscribe(failing);
        await Subscribe(other);
        silent.OnRenew = _ => new TaskCompletionSource<RoomEventRenewReply>().Task;
        failing.OnRenew = _ => throw new TimeoutException("no answer");

        Task stopping = _rooms.Events.StopAsync(CancellationToken.None);
        await Until(() => silent.Renewals.Count == 1 && failing.Renewals.Count == 1 && other.Subscriptions == 0, "the rooms to be told");
        Pass(1.999);
        Assert.False(stopping.IsCompleted);
        Pass(0.001);

        await stopping.WaitAsync(s_limit);
        Assert.Equal(0, _rooms.Time.Timers);
    }

    // ---------------------------------------------------------------- all at once

    [Fact]
    public async Task Subscribing_disposing_renewing_and_starting_again_at_the_same_time_leave_nothing_behind()
    {
        FakeEventRoom[] rooms = [.. Enumerable.Range(0, 3).Select(i => _rooms.Room($"agent-{i}"))];
        using CancellationTokenSource done = new();
        Task clock = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                Pass(3);
                rooms[Random.Shared.Next(rooms.Length)].StartAgain();
                await Task.Yield();
            }
        });

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 300; i++)
            {
                await using RoomEventSubscription subscription = await Subscribe(rooms[Random.Shared.Next(rooms.Length)]);
                await Task.Yield();
            }
        })));
        await done.CancelAsync();
        await clock.WaitAsync(s_limit);

        await Until(() => rooms.All(room => room.Subscriptions == 0) && _rooms.Time.Timers == 0, "everything to be gone");
    }

    private static readonly AsyncLocal<string?> s_ambient = new();

    [Fact]
    public async Task A_renewal_does_not_carry_what_flowed_with_the_first_subscriber()
    {
        FakeEventRoom room = _rooms.Room();
        string? seen = "none";
        room.OnRenew = request =>
        {
            seen = s_ambient.Value;
            return Task.FromResult(room.Renew(request));
        };
        await Task.Run(async () =>
        {
            s_ambient.Value = "a request";
            await Subscribe(room);
        });

        Pass(10);

        Assert.Null(seen);
    }
}
