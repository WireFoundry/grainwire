using System.Runtime.CompilerServices;
using GrainWire.Internal;

namespace GrainWire;

/// <summary>
/// A subscription to one topic of one room, from <see cref="IRoomEvents.SubscribeAsync"/>. Read its events with
/// <see cref="ReadAllAsync"/>, and dispose it when nobody needs them any more.
/// </summary>
/// <remarks>
/// As long as it has not ended, no event is known to be missing. Once one may be, it ends, and <see cref="End"/> says
/// why. It never goes on with a gap, so there is one way to recover: subscribe again, then read the room.
/// </remarks>
public sealed class RoomEventSubscription : IAsyncDisposable
{
    /// <summary>The most events that wait to be read.</summary>
    internal const int MaxWaitingEvents = 256;

    /// <summary>The most payload bytes that wait to be read.</summary>
    internal const int MaxWaitingBytes = 256 * 1024;

    private readonly IRoomSerializer _serializer;
    private readonly WaitingPayloads _all;
    private readonly Action<RoomEventSubscription> _ended;

    // Guards everything below. Nothing is called and nothing is awaited while it is held.
    private readonly Lock _lock = new();
    private readonly Queue<(RoomServerEvent Event, int Bytes)> _waiting = new();
    private int _waitingBytes;
    private RoomEventsEnd? _end;
    private bool _reading;

    // What a reader with nothing to read waits for. Null while no reader waits.
    private TaskCompletionSource? _news;

    /// <summary>
    /// Creates a subscription that has not ended.
    /// </summary>
    /// <param name="room">The room.</param>
    /// <param name="incarnation">The room's incarnation.</param>
    /// <param name="topic">The topic.</param>
    /// <param name="serializer">Reads the payloads.</param>
    /// <param name="all">What waits in all subscriptions of the process.</param>
    /// <param name="ended">
    /// Called once, when the subscription has ended for whatever reason, so that its registration can be removed. It
    /// must not block or throw.
    /// </param>
    internal RoomEventSubscription(
        RoomAddress room, string incarnation, string topic, IRoomSerializer serializer, WaitingPayloads all,
        Action<RoomEventSubscription> ended)
    {
        Room = room;
        Incarnation = incarnation;
        Topic = topic;
        _serializer = serializer;
        _all = all;
        _ended = ended;
    }

    /// <summary>
    /// The room.
    /// </summary>
    public RoomAddress Room { get; }

    /// <summary>
    /// The incarnation of the room the subscription is for.
    /// </summary>
    public string Incarnation { get; }

    /// <summary>
    /// The topic.
    /// </summary>
    public string Topic { get; }

    /// <summary>
    /// Why the subscription has ended, or null while it has not. It can be set while events that came before the end
    /// still wait to be read; once <see cref="ReadAllAsync"/> has completed, it is never null.
    /// </summary>
    public RoomEventsEnd? End
    {
        get
        {
            lock (_lock)
            {
                return _end;
            }
        }
    }

    /// <summary>
    /// How many events an overflow threw away: the one that did not fit and those that waited. 0 for any other end.
    /// </summary>
    internal int Overflowed { get; private set; }

    /// <summary>
    /// Reads the events as they come, until the subscription ends.
    /// </summary>
    /// <remarks>
    /// The events that came before <see cref="RoomEventsEnd.Interrupted"/> and <see cref="RoomEventsEnd.RoomClosed"/>
    /// are still read. After <see cref="RoomEventsEnd.Overflow"/> and after disposal there are none any more. The end is
    /// no exception: see <see cref="End"/> for what to do next. Reading can be stopped and started again; the events
    /// that come meanwhile wait, up to the limit.
    /// </remarks>
    /// <param name="cancellationToken">Stops the reading. The subscription goes on, and loses no event for it.</param>
    /// <returns>The events, in the order in which they reached this process.</returns>
    /// <exception cref="InvalidOperationException">Somebody else is reading: a subscription has one reader at a time.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public async IAsyncEnumerable<RoomServerEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_reading)
            {
                throw new InvalidOperationException("A subscription has one reader at a time.");
            }

            _reading = true;
        }

        try
        {
            while (await NextAsync(cancellationToken).ConfigureAwait(false) is { } next)
            {
                yield return next;
            }
        }
        finally
        {
            lock (_lock)
            {
                _reading = false;
            }
        }
    }

    /// <summary>
    /// Ends the subscription. Events that wait or are still on their way are dropped, and a reader that waits for the
    /// next one completes. Disposing it again does nothing.
    /// </summary>
    /// <returns>
    /// A task that completes without waiting for the room. If the room cannot be told, it forgets the subscription when
    /// its lease runs out.
    /// </returns>
    public ValueTask DisposeAsync()
    {
        Finish(RoomEventsEnd.Disposed);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Hands the subscription an event of its topic. Never waits for the reader: an event that does not fit ends the
    /// subscription.
    /// </summary>
    /// <param name="name">The event name.</param>
    /// <param name="data">The serialized payload, or null for none. It is shared, not copied.</param>
    /// <returns>False when the event was dropped, because the subscription has ended or ends with it.</returns>
    internal bool Offer(string name, byte[]? data)
    {
        int bytes = data?.Length ?? 0;
        bool fits;
        TaskCompletionSource? news;
        lock (_lock)
        {
            if (_end is not null)
            {
                return false;
            }

            // The process's share last: what it takes there is given back only by a subscription that keeps the event.
            fits = _waiting.Count < MaxWaitingEvents && bytes <= MaxWaitingBytes - _waitingBytes && _all.TryTake(bytes);
            if (fits)
            {
                _waiting.Enqueue((new RoomServerEvent(Room, Incarnation, Topic, name, new RoomPayload(data, _serializer)), bytes));
                _waitingBytes += bytes;
            }
            else
            {
                // In the same step as the refusal, so that no reader ever gets a later event with this one missing.
                EndWith(RoomEventsEnd.Overflow);
                Overflowed = _waiting.Count + 1;
                DropWaiting();
            }

            news = TakeNews();
        }

        news?.TrySetResult();
        if (!fits)
        {
            _ended(this);
        }

        return fits;
    }

    /// <summary>
    /// Ends the subscription, unless it has ended: the first reason stays.
    /// </summary>
    /// <param name="end">
    /// Why. Overflow drops the events that wait when it is what ends the subscription, and disposal always does.
    /// </param>
    internal void Finish(RoomEventsEnd end)
    {
        TaskCompletionSource? news;
        bool first;
        lock (_lock)
        {
            first = _end is null;
            if (first)
            {
                EndWith(end);
            }

            if (end is RoomEventsEnd.Disposed || (first && end is RoomEventsEnd.Overflow))
            {
                DropWaiting();
            }

            news = TakeNews();
        }

        news?.TrySetResult();
        if (first)
        {
            _ended(this);
        }
    }

    // These are called with the lock held.

    // What still waits counts for the process no longer, whether or not the app ever reads it: nothing is added to it, and
    // an app that forgets an ended subscription must not take its share from the others for good.
    private void EndWith(RoomEventsEnd end)
    {
        _end = end;
        _all.Return(_waitingBytes);
    }

    private void DropWaiting()
    {
        _waiting.Clear();
        _waitingBytes = 0;
    }

    private TaskCompletionSource? TakeNews()
    {
        TaskCompletionSource? news = _news;
        _news = null;
        return news;
    }

    /// <summary>
    /// Takes the next event, waiting for it when there is none.
    /// </summary>
    /// <returns>The event, or null when the subscription has ended and nothing is left to read.</returns>
    private async ValueTask<RoomServerEvent?> NextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task news;
            lock (_lock)
            {
                if (_waiting.TryDequeue(out (RoomServerEvent Event, int Bytes) next))
                {
                    _waitingBytes -= next.Bytes;
                    if (_end is null)
                    {
                        _all.Return(next.Bytes);
                    }

                    return next.Event;
                }

                if (_end is not null)
                {
                    return null;
                }

                // Continuations run elsewhere, never inside the call that brings the event.
                _news ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                news = _news.Task;
            }

            await news.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
