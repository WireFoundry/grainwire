using GrainWire.Internal;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>
/// What reaches which subscription when requests, answers and batches between a room and a listening process arrive late
/// or in another order. Both sides are the real ones (<see cref="RoomEventRegistrations"/>,
/// <see cref="RoomEventReaders"/>). The test carries what they send, so it decides when each of it arrives.
/// </summary>
public class RoomEventDeliveryTests
{
    private const string Incarnation = "i1";
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);
    private static readonly RoomAddress s_room = new("tasks", "agent-1");

    // Never called: the test hands the batches over itself.
    private static readonly RoomEventProcess s_process = new() { Id = "p1" };

    private readonly RoomEventReaders _process = new(new JsonRoomSerializer());

    // The room's memory. A test that lets the room start again puts a new one here.
    private RoomEventRegistrations _registrations = NewActivation();

    private static RoomEventRegistrations NewActivation() => new(s_room, Incarnation, TimeProvider.System);

    private static RoomEventSubscribeRequest Request(long number, string topic = "task-1", RoomEventProcess? process = null) =>
        new() { Process = process ?? s_process, Incarnation = Incarnation, Topic = topic, Number = number };

    /// <summary>A subscription the room has registered and confirmed.</summary>
    private (long Number, RoomEventSubscription Subscription) Subscribed(string topic = "task-1")
    {
        (long number, RoomEventSubscription subscription) = _process.Add(s_room, Incarnation, topic, askedAt: 0);
        Assert.True(_registrations.TryAdd(Request(number, topic)));
        Assert.True(_process.Confirm(subscription, number));
        return (number, subscription);
    }

    /// <summary>What the room sends for one event, or null when nobody listens to its topic.</summary>
    private RoomEventBatch? Send(int revision, string topic = "task-1") =>
        _registrations.Address([(topic, "changed", new JsonRoomSerializer().Serialize(revision))])
            .Select(sent => sent.Batch).SingleOrDefault();

    /// <summary>The numbers one event of the room goes to in a process.</summary>
    private List<long> Send(int revision, string topic, RoomEventProcess process) =>
        _registrations.Address([(topic, "changed", new JsonRoomSerializer().Serialize(revision))])
            .Where(sent => sent.Observer == process.Observer).SelectMany(sent => sent.Batch.Items.Single().Numbers).ToList();

    private void SendNow(int revision, string topic = "task-1")
    {
        RoomEventBatch? batch = Send(revision, topic);
        Assert.NotNull(batch);
        _process.Deliver(batch);
    }

    private RoomEventRenewRequest Renewal() => _process.Renewal(s_process, s_room, Incarnation);

    private RoomEventRenewReply Answer(RoomEventRenewRequest request) =>
        new() { RoomExists = true, Unknown = _registrations.Renew(request) };

    /// <summary>Ends the subscription as a closing room does, which leaves what waits, and reads that.</summary>
    private static async Task<List<int>> Received(RoomEventSubscription subscription)
    {
        subscription.Finish(RoomEventsEnd.RoomClosed);
        using CancellationTokenSource limit = new(s_limit);
        List<int> revisions = [];
        await foreach (RoomServerEvent change in subscription.ReadAllAsync(limit.Token))
        {
            revisions.Add(change.Data.As<int>());
        }

        return revisions;
    }

    // ---------------------------------------------------------------- removals that were lost

    [Fact]
    public void A_request_to_subscribe_removes_what_its_process_gave_up_before_and_nothing_else()
    {
        RoomEventProcess other = new() { Id = "p2", Observer = new RecordingListener() };
        Assert.True(_registrations.TryAdd(Request(1)));
        Assert.True(_registrations.TryAdd(Request(2)));
        Assert.True(_registrations.TryAdd(Request(1, process: other)));

        // 1 was given up, 2 not. The request for 3 was made before the one for 4 and arrives after it.
        RoomEventSubscribeRequest late = Request(3);
        late.Lowest = 2;
        RoomEventSubscribeRequest next = Request(4);
        next.Lowest = 2;
        Assert.True(_registrations.TryAdd(next));
        Assert.Equal([2, 4], Send(1, "task-1", s_process).Order());
        Assert.True(_registrations.TryAdd(late));

        Assert.Equal([2, 3, 4], Send(1, "task-1", s_process).Order());
        Assert.Equal([1], Send(1, "task-1", other));
    }

    [Fact]
    public void What_was_given_up_makes_room_for_the_request_that_says_so()
    {
        for (int number = 1; number <= RoomEventRegistrations.MaxSubscriptions; number++)
        {
            Assert.True(_registrations.TryAdd(Request(number)));
        }

        RoomEventSubscribeRequest request = Request(RoomEventRegistrations.MaxSubscriptions + 1);
        Assert.False(_registrations.TryAdd(request));
        request.Lowest = 2;

        Assert.True(_registrations.TryAdd(request));
        Assert.Equal(RoomEventRegistrations.MaxSubscriptions, _registrations.Subscriptions);
    }

    [Fact]
    public void An_answer_counts_only_for_the_subscriptions_the_room_had_when_it_gave_it()
    {
        (long one, RoomEventSubscription first) = _process.Add(s_room, Incarnation, "task-1", askedAt: 1);
        Assert.True(_registrations.TryAdd(Request(one)));
        Assert.True(_process.Confirm(first, one));
        (long two, RoomEventSubscription second) = _process.Add(s_room, Incarnation, "task-1", askedAt: 2);
        Assert.Equal(1, _process.OldestKnownFrom(s_room, Incarnation));

        // The renewal comes before the request for the second one, and its answer after the confirmation.
        RoomEventRenewRequest renewal = Renewal();
        RoomEventRenewReply answer = Answer(renewal);
        Assert.True(_registrations.TryAdd(Request(two)));
        Assert.True(_process.Confirm(second, two));
        _process.Renewed(s_room, renewal, answer, askedAt: 5);
        Assert.Equal(2, _process.OldestKnownFrom(s_room, Incarnation));

        RoomEventRenewRequest next = Renewal();
        _process.Renewed(s_room, next, Answer(next), askedAt: 6);
        Assert.Equal(6, _process.OldestKnownFrom(s_room, Incarnation));
    }

    // ---------------------------------------------------------------- late batches

    [Fact]
    public async Task A_late_event_reaches_the_subscription_it_was_sent_to_and_no_later_one_to_the_same_topic()
    {
        (_, RoomEventSubscription first) = Subscribed();
        RoomEventBatch late = Send(1)!;
        (_, RoomEventSubscription second) = Subscribed();

        _process.Deliver(late);
        SendNow(2);

        Assert.Equal([1, 2], await Received(first));
        Assert.Equal([2], await Received(second));
    }

    [Fact]
    public async Task A_late_event_does_not_reach_a_subscription_that_replaced_a_disposed_one()
    {
        (_, RoomEventSubscription first) = Subscribed();
        RoomEventBatch late = Send(1)!;
        await first.DisposeAsync();
        (_, RoomEventSubscription second) = Subscribed();

        _process.Deliver(late);

        Assert.Empty(await Received(second));
    }

    [Theory]
    [InlineData(RoomEventsEnd.Interrupted)]
    [InlineData(RoomEventsEnd.RoomClosed)]
    public async Task A_late_end_from_an_earlier_activation_ends_the_subscriptions_it_had_and_leaves_a_later_one_alone(RoomEventsEnd end)
    {
        (_, RoomEventSubscription first) = Subscribed();
        RoomEventBatch late = _registrations.EndAll(end).Single().Batch;
        _registrations = NewActivation();
        (_, RoomEventSubscription second) = Subscribed();

        _process.Deliver(late);
        SendNow(2);

        Assert.Equal(end, first.End);
        Assert.Null(second.End);
        Assert.Equal([2], await Received(second));
    }

    [Fact]
    public async Task An_event_goes_to_every_subscription_to_its_topic_and_to_no_other_topic_or_process()
    {
        (long one, RoomEventSubscription first) = Subscribed();
        (long two, RoomEventSubscription second) = Subscribed();
        (_, RoomEventSubscription other) = Subscribed("task-2");
        Assert.True(_registrations.TryAdd(Request(1, "task-3", new RoomEventProcess { Id = "p2" })));

        RoomEventBatch batch = Send(1)!;
        Assert.Equal([one, two], batch.Items.Single().Numbers.Order());
        _process.Deliver(batch);

        Assert.Null(Send(1, "task-4"));
        Assert.Equal([1], await Received(first));
        Assert.Equal([1], await Received(second));
        Assert.Empty(await Received(other));
    }

    // ---------------------------------------------------------------- renewals while a confirmation is awaited

    [Fact]
    public async Task A_renewal_that_comes_after_the_request_keeps_a_registration_whose_confirmation_is_on_its_way()
    {
        (long one, _) = Subscribed();
        (long two, RoomEventSubscription second) = _process.Add(s_room, Incarnation, "task-1", askedAt: 0);
        Assert.True(_registrations.TryAdd(Request(two)));

        RoomEventRenewRequest renewal = Renewal();
        Assert.Equal([one], renewal.Numbers);
        Assert.Equal([two], renewal.Pending);
        Assert.Equal(two, renewal.UpTo);
        RoomEventRenewReply answer = Answer(renewal);
        Assert.Empty(answer.Unknown);
        _process.Renewed(s_room, renewal, answer, askedAt: 0);

        Assert.True(_process.Confirm(second, two));
        SendNow(1);
        Assert.Equal([1], await Received(second));
    }

    [Fact]
    public async Task A_renewal_that_comes_before_the_request_makes_the_confirmation_worthless_when_its_answer_is_there_first()
    {
        (_, RoomEventSubscription first) = Subscribed();
        (long two, RoomEventSubscription second) = _process.Add(s_room, Incarnation, "task-1", askedAt: 0);
        RoomEventRenewRequest renewal = Renewal();
        RoomEventRenewReply answer = Answer(renewal);
        Assert.Equal([two], answer.Unknown);
        Assert.True(_registrations.TryAdd(Request(two)));

        _process.Renewed(s_room, renewal, answer, askedAt: 0);

        // It cannot tell this from a room that has lost the subscription, so it takes another number.
        Assert.False(_process.Confirm(second, two));
        Assert.Equal(RoomEventsEnd.Disposed, second.End);
        (_, RoomEventSubscription third) = Subscribed();
        SendNow(1);
        Assert.Equal([1], await Received(third));
        Assert.Null(first.End);

        // The next renewal removes what the number left in the room.
        Assert.Contains(two, Send(2)!.Items.Single().Numbers);
        Assert.Empty(Answer(Renewal()).Unknown);
        Assert.DoesNotContain(two, Send(3)!.Items.Single().Numbers);
    }

    [Fact]
    public async Task A_renewal_that_comes_before_the_request_ends_nothing_when_its_answer_comes_after_the_confirmation()
    {
        (long two, RoomEventSubscription second) = _process.Add(s_room, Incarnation, "task-1", askedAt: 0);
        RoomEventRenewRequest renewal = Renewal();
        RoomEventRenewReply answer = Answer(renewal);
        Assert.True(_registrations.TryAdd(Request(two)));
        Assert.True(_process.Confirm(second, two));

        _process.Renewed(s_room, renewal, answer, askedAt: 0);

        Assert.Null(second.End);
        RoomEventRenewRequest next = Renewal();
        Assert.Equal([two], next.Numbers);
        _process.Renewed(s_room, next, Answer(next), askedAt: 0);
        SendNow(1);
        Assert.Null(second.End);
        Assert.Equal([1], await Received(second));
    }

    [Fact]
    public void A_confirmation_from_before_the_room_started_again_is_worthless_once_a_renewal_has_found_that_out()
    {
        (long number, RoomEventSubscription subscription) = _process.Add(s_room, Incarnation, "task-1", askedAt: 0);
        Assert.True(_registrations.TryAdd(Request(number)));
        _registrations = NewActivation();
        RoomEventRenewRequest renewal = Renewal();

        _process.Renewed(s_room, renewal, Answer(renewal), askedAt: 0);

        Assert.False(_process.Confirm(subscription, number));
    }

    [Fact]
    public void A_registration_lost_just_after_its_confirmation_ends_with_the_next_renewal()
    {
        (long number, RoomEventSubscription subscription) = _process.Add(s_room, Incarnation, "task-1", askedAt: 0);
        Assert.True(_registrations.TryAdd(Request(number)));
        _registrations = NewActivation();
        RoomEventRenewRequest renewal = Renewal();
        RoomEventRenewReply answer = Answer(renewal);
        Assert.True(_process.Confirm(subscription, number));
        _process.Renewed(s_room, renewal, answer, askedAt: 0);

        // This answer could also be from before the registration, so it ends nothing. The next one could not.
        Assert.Null(subscription.End);
        RoomEventRenewRequest next = Renewal();
        _process.Renewed(s_room, next, Answer(next), askedAt: 0);
        Assert.Equal(RoomEventsEnd.Interrupted, subscription.End);
    }

    [Theory]
    [InlineData(RoomEventsEnd.Interrupted)]
    [InlineData(RoomEventsEnd.RoomClosed)]
    public void An_end_that_overtakes_the_confirmation_makes_it_worthless(RoomEventsEnd end)
    {
        (long number, RoomEventSubscription subscription) = _process.Add(s_room, Incarnation, "task-1", askedAt: 0);
        Assert.True(_registrations.TryAdd(Request(number)));

        _process.Deliver(_registrations.EndAll(end).Single().Batch);

        Assert.False(_process.Confirm(subscription, number));
    }

    [Fact]
    public async Task An_event_that_overtakes_the_confirmation_waits_in_the_subscription()
    {
        (long number, RoomEventSubscription subscription) = _process.Add(s_room, Incarnation, "task-1", askedAt: 0);
        Assert.True(_registrations.TryAdd(Request(number)));
        SendNow(1);

        Assert.True(_process.Confirm(subscription, number));

        Assert.Equal([1], await Received(subscription));
    }

    [Fact]
    public void A_subscription_that_overflows_before_its_confirmation_is_given_to_the_app_and_says_so()
    {
        (long number, RoomEventSubscription subscription) = _process.Add(s_room, Incarnation, "task-1", askedAt: 0);
        Assert.True(_registrations.TryAdd(Request(number)));
        for (int revision = 0; revision <= RoomEventSubscription.MaxWaitingEvents; revision++)
        {
            SendNow(revision);
        }

        Assert.True(_process.Confirm(subscription, number));
        Assert.Equal(RoomEventsEnd.Overflow, subscription.End);
    }

    // ---------------------------------------------------------------- what a renewal ends and removes

    [Fact]
    public void A_renewal_registers_nothing_and_ends_what_the_room_has_lost()
    {
        (long one, RoomEventSubscription first) = Subscribed();
        _registrations = NewActivation();
        (_, RoomEventSubscription second) = Subscribed();
        RoomEventRenewRequest renewal = Renewal();
        RoomEventRenewReply answer = Answer(renewal);
        Assert.Equal([one], answer.Unknown);

        _process.Renewed(s_room, renewal, answer, askedAt: 0);

        Assert.Equal(RoomEventsEnd.Interrupted, first.End);
        Assert.Null(second.End);
        Assert.DoesNotContain(one, Send(1)!.Items.Single().Numbers);
    }

    [Fact]
    public void A_renewal_to_a_room_that_is_gone_closes_the_confirmed_ones_and_leaves_the_others_without_a_confirmation()
    {
        (_, RoomEventSubscription first) = Subscribed();
        (long two, RoomEventSubscription second) = _process.Add(s_room, Incarnation, "task-1", askedAt: 0);
        RoomEventRenewRequest renewal = Renewal();

        _process.Renewed(s_room, renewal, new RoomEventRenewReply { RoomExists = false }, askedAt: 0);

        Assert.Equal(RoomEventsEnd.RoomClosed, first.End);
        Assert.False(_process.Confirm(second, two));
    }

    [Fact]
    public async Task A_late_renewal_removes_what_was_given_up_and_not_what_was_made_after_it()
    {
        (long one, RoomEventSubscription first) = Subscribed();
        Subscribed();
        await first.DisposeAsync();
        RoomEventRenewRequest late = Renewal();
        (long three, RoomEventSubscription third) = Subscribed();

        Assert.Empty(Answer(late).Unknown);

        Assert.DoesNotContain(one, Send(1)!.Items.Single().Numbers);
        Assert.Contains(three, Send(1)!.Items.Single().Numbers);
        Assert.Null(third.End);
    }

    [Fact]
    public async Task A_late_request_to_remove_a_subscription_leaves_a_later_one_to_the_same_topic()
    {
        (long one, RoomEventSubscription first) = Subscribed();
        await first.DisposeAsync();
        (long two, _) = Subscribed();

        _registrations.Remove(s_process.Id, one);
        _registrations.Remove(s_process.Id, one);

        Assert.Equal([two], Send(1)!.Items.Single().Numbers);
        _registrations.Remove(s_process.Id, two);
        Assert.Null(Send(1));
    }

    [Fact]
    public void A_renewal_is_for_one_incarnation_of_one_room()
    {
        (long one, _) = Subscribed();
        _process.Add(s_room, "i2", "task-1", askedAt: 0);
        _process.Add(new RoomAddress("tasks", "agent-2"), Incarnation, "task-1", askedAt: 0);

        RoomEventRenewRequest renewal = Renewal();

        Assert.Equal([one], renewal.Numbers);
        Assert.Empty(renewal.Pending);
        Assert.Equal(3, renewal.UpTo);
    }
}
