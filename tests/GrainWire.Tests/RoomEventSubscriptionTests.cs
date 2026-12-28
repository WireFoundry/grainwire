using System.Collections.Concurrent;
using GrainWire.Internal;

namespace GrainWire.Tests;

/// <summary>
/// What a reader of a room's events gets, above all when its subscription ends before an event has reached it. The
/// room's side is played by the test: it offers events and ends the subscription.
/// </summary>
public class RoomEventSubscriptionTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);
    private static readonly RoomAddress s_room = new("tasks", "agent-1");

    private readonly ConcurrentQueue<RoomEventsEnd?> _ended = new();

    // What waits in all subscriptions of the process.
    private readonly WaitingPayloads _all = new();

    private RoomEventSubscription Subscribe() =>
        new(s_room, "i1", "task-1", new JsonRoomSerializer(), _all, subscription => _ended.Enqueue(subscription.End));

    private static bool Offer(RoomEventSubscription subscription, int revision) =>
        subscription.Offer("changed", new JsonRoomSerializer().Serialize(revision));

    /// <summary>Reads until the subscription ends.</summary>
    private static async Task<List<int>> ReadToEnd(RoomEventSubscription subscription)
    {
        List<int> revisions = [];
        await foreach (RoomServerEvent change in subscription.ReadAllAsync())
        {
            revisions.Add(change.Data.As<int>());
        }

        return revisions;
    }

    /// <summary>Reads <paramref name="count"/> events and stops.</summary>
    private static async Task<List<int>> Read(RoomEventSubscription subscription, int count)
    {
        List<int> revisions = [];
        await foreach (RoomServerEvent change in subscription.ReadAllAsync())
        {
            revisions.Add(change.Data.As<int>());
            if (revisions.Count == count)
            {
                break;
            }
        }

        return revisions;
    }

    [Fact]
    public async Task An_event_names_its_room_incarnation_topic_and_name_and_carries_its_payload()
    {
        await using RoomEventSubscription subscription = Subscribe();
        Assert.True(subscription.Offer("changed", """{"revision":4}"""u8.ToArray()));
        Assert.True(subscription.Offer("ping", null));

        await using IAsyncEnumerator<RoomServerEvent> reader = subscription.ReadAllAsync().GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(s_limit));
        RoomServerEvent changed = reader.Current;
        Assert.Equal((s_room, "i1", "task-1", "changed"), (changed.Room, changed.Incarnation, changed.Topic, changed.Name));
        Assert.Equal("""{"revision":4}"""u8.ToArray(), changed.Data.Raw.ToArray());
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(s_limit));
        Assert.Equal("ping", reader.Current.Name);
        Assert.True(reader.Current.Data.IsEmpty);
        Assert.Null(subscription.End);
    }

    [Fact]
    public async Task A_reader_that_waits_gets_the_next_event()
    {
        await using RoomEventSubscription subscription = Subscribe();
        Task<List<int>> reading = Read(subscription, 2);
        Assert.False(reading.IsCompleted);

        Offer(subscription, 1);
        Offer(subscription, 2);

        Assert.Equal([1, 2], await reading.WaitAsync(s_limit));
    }

    [Fact]
    public async Task Disposing_drops_the_events_that_were_not_read_and_those_still_on_their_way()
    {
        RoomEventSubscription subscription = Subscribe();
        Offer(subscription, 1);
        Offer(subscription, 2);

        await subscription.DisposeAsync();

        Assert.False(Offer(subscription, 3));
        Assert.Empty(await ReadToEnd(subscription).WaitAsync(s_limit));
        Assert.Equal(RoomEventsEnd.Disposed, subscription.End);
    }

    [Fact]
    public async Task Disposing_completes_a_reader_that_waits()
    {
        RoomEventSubscription subscription = Subscribe();
        Task<List<int>> reading = ReadToEnd(subscription);
        Assert.False(reading.IsCompleted);

        await subscription.DisposeAsync();

        Assert.Empty(await reading.WaitAsync(s_limit));
    }

    [Theory]
    [InlineData(RoomEventsEnd.Interrupted)]
    [InlineData(RoomEventsEnd.RoomClosed)]
    public async Task Events_that_came_before_the_room_was_lost_or_closed_are_read_before_the_end_and_none_after_it(RoomEventsEnd end)
    {
        await using RoomEventSubscription subscription = Subscribe();
        Offer(subscription, 1);
        Offer(subscription, 2);

        subscription.Finish(end);

        Assert.Equal(end, subscription.End);
        Assert.False(Offer(subscription, 3));
        Assert.Equal([1, 2], await ReadToEnd(subscription).WaitAsync(s_limit));
        Assert.Equal(end, subscription.End);
    }

    [Theory]
    [InlineData(RoomEventsEnd.Interrupted)]
    [InlineData(RoomEventsEnd.RoomClosed)]
    public async Task A_reader_that_waits_completes_when_the_room_is_lost_or_closed(RoomEventsEnd end)
    {
        await using RoomEventSubscription subscription = Subscribe();
        Task<List<int>> reading = ReadToEnd(subscription);
        Assert.False(reading.IsCompleted);

        subscription.Finish(end);

        Assert.Empty(await reading.WaitAsync(s_limit));
    }

    [Fact]
    public async Task Too_many_waiting_events_end_the_subscription_and_drop_them_all_instead_of_leaving_a_gap()
    {
        await using RoomEventSubscription subscription = Subscribe();
        for (int revision = 1; revision <= RoomEventSubscription.MaxWaitingEvents; revision++)
        {
            Assert.True(Offer(subscription, revision));
        }

        Assert.Null(subscription.End);
        Assert.False(Offer(subscription, 0));

        Assert.Equal(RoomEventsEnd.Overflow, subscription.End);
        Assert.False(Offer(subscription, 0));
        Assert.Empty(await ReadToEnd(subscription).WaitAsync(s_limit));
    }

    [Fact]
    public async Task Too_many_waiting_bytes_end_the_subscription_and_what_was_read_no_longer_counts()
    {
        await using RoomEventSubscription subscription = Subscribe();
        byte[] half = [.. "\""u8, .. Enumerable.Repeat((byte)'x', (RoomEventSubscription.MaxWaitingBytes / 2) - 2), .. "\""u8];
        Assert.True(subscription.Offer("half", half));
        Assert.True(subscription.Offer("half", half));

        // Full to the byte: an event without a payload still fits, and one more half does once a half was read.
        Assert.True(subscription.Offer("empty", null));
        await foreach (RoomServerEvent _ in subscription.ReadAllAsync())
        {
            break;
        }

        Assert.True(subscription.Offer("half", half));
        Assert.Null(subscription.End);
        Assert.False(subscription.Offer("one", "1"u8.ToArray()));
        Assert.Equal(RoomEventsEnd.Overflow, subscription.End);
    }

    [Fact]
    public async Task An_overflow_that_the_process_finds_drops_what_waits_too()
    {
        // The limit for all subscriptions of a process can be reached while this one has room left.
        await using RoomEventSubscription subscription = Subscribe();
        Offer(subscription, 1);

        subscription.Finish(RoomEventsEnd.Overflow);

        Assert.Empty(await ReadToEnd(subscription).WaitAsync(s_limit));
        Assert.Equal(RoomEventsEnd.Overflow, subscription.End);
        Assert.Equal([RoomEventsEnd.Overflow], _ended);
    }

    [Theory]
    [InlineData(RoomEventsEnd.Interrupted)]
    [InlineData(RoomEventsEnd.RoomClosed)]
    public async Task An_overflow_after_another_end_leaves_what_waits_to_be_read(RoomEventsEnd end)
    {
        await using RoomEventSubscription subscription = Subscribe();
        Offer(subscription, 1);
        subscription.Finish(end);

        subscription.Finish(RoomEventsEnd.Overflow);

        Assert.Equal([1], await ReadToEnd(subscription).WaitAsync(s_limit));
        Assert.Equal(end, subscription.End);
        Assert.Equal([end], _ended);
    }

    [Fact]
    public async Task The_first_reason_stays_and_the_registration_is_given_back_once()
    {
        RoomEventSubscription subscription = Subscribe();
        Offer(subscription, 1);
        subscription.Finish(RoomEventsEnd.RoomClosed);
        subscription.Finish(RoomEventsEnd.Interrupted);

        await subscription.DisposeAsync();
        await subscription.DisposeAsync();

        Assert.Equal(RoomEventsEnd.RoomClosed, subscription.End);
        Assert.Equal([RoomEventsEnd.RoomClosed], _ended);

        // Disposed all the same: what was left to read is gone.
        Assert.Empty(await ReadToEnd(subscription).WaitAsync(s_limit));
    }

    [Fact]
    public async Task A_subscription_that_overflowed_gives_its_registration_back_without_being_disposed()
    {
        RoomEventSubscription subscription = Subscribe();
        for (int revision = 0; revision <= RoomEventSubscription.MaxWaitingEvents; revision++)
        {
            Offer(subscription, revision);
        }

        Assert.Equal([RoomEventsEnd.Overflow], _ended);
        await subscription.DisposeAsync();
        Assert.Equal([RoomEventsEnd.Overflow], _ended);
        Assert.Equal(RoomEventsEnd.Overflow, subscription.End);
    }

    [Fact]
    public async Task Canceling_a_read_ends_the_read_only_and_no_event_is_lost_for_it()
    {
        await using RoomEventSubscription subscription = Subscribe();
        using CancellationTokenSource stop = new();
        await using IAsyncEnumerator<RoomServerEvent> reader = subscription.ReadAllAsync(stop.Token).GetAsyncEnumerator();
        Task<bool> next = reader.MoveNextAsync().AsTask();
        Assert.False(next.IsCompleted);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(s_limit));
        Assert.Null(subscription.End);
        Offer(subscription, 1);
        Offer(subscription, 2);

        // A token that is canceled already takes no event out either.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (RoomServerEvent _ in subscription.ReadAllAsync(stop.Token))
            {
                Assert.Fail("A canceled read gave an event.");
            }
        });
        Assert.Equal([1, 2], await Read(subscription, 2).WaitAsync(s_limit));
    }

    [Fact]
    public async Task A_second_reader_at_the_same_time_is_refused_and_the_first_goes_on()
    {
        await using RoomEventSubscription subscription = Subscribe();
        Task<List<int>> first = Read(subscription, 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadToEnd(subscription).WaitAsync(s_limit));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadToEnd(subscription).WaitAsync(s_limit));

        Offer(subscription, 1);
        Assert.Equal([1], await first.WaitAsync(s_limit));
        Offer(subscription, 2);
        Assert.Equal([2], await Read(subscription, 1).WaitAsync(s_limit));
    }

    [Fact]
    public async Task A_reader_never_sees_a_gap_while_events_come_faster_than_it_reads()
    {
        for (int round = 0; round < 50; round++)
        {
            await using RoomEventSubscription subscription = Subscribe();
            Task<List<int>> reading = Task.Run(async () =>
            {
                List<int> revisions = [];
                await foreach (RoomServerEvent change in subscription.ReadAllAsync())
                {
                    revisions.Add(change.Data.As<int>());
                    Thread.SpinWait(200);
                }

                return revisions;
            });

            // No pause between them, and more work for the reader: one does not fit while the reader takes others out.
            int offered = 0;
            while (offered < 1_000_000 && Offer(subscription, offered + 1))
            {
                offered++;
            }

            // Whatever comes after the one that did not fit must not reach the reader.
            Offer(subscription, offered + 2);
            subscription.Finish(RoomEventsEnd.RoomClosed);
            List<int> read = await reading.WaitAsync(s_limit);
            Assert.Equal(Enumerable.Range(1, read.Count), read);
            Assert.True(read.Count <= offered);
        }

        Assert.Equal(50, _ended.Count);
        Assert.Contains(RoomEventsEnd.Overflow, _ended);
    }

    [Fact]
    public async Task Ending_it_from_many_sides_at_once_gives_the_registration_back_once_and_completes_the_reader()
    {
        for (int round = 0; round < 200; round++)
        {
            RoomEventSubscription subscription = Subscribe();
            Task<List<int>> reading = ReadToEnd(subscription);
            using Barrier start = new(4);
            Task[] sides =
            [
                Task.Run(() => { start.SignalAndWait(s_limit); Offer(subscription, 1); }),
                Task.Run(() => { start.SignalAndWait(s_limit); subscription.Finish(RoomEventsEnd.RoomClosed); }),
                Task.Run(() => { start.SignalAndWait(s_limit); subscription.Finish(RoomEventsEnd.Interrupted); }),
                Task.Run(async () => { start.SignalAndWait(s_limit); await subscription.DisposeAsync(); }),
            ];

            await Task.WhenAll(sides).WaitAsync(s_limit);
            await reading.WaitAsync(s_limit);
            Assert.Equal(round + 1, _ended.Count);
        }
    }
}
