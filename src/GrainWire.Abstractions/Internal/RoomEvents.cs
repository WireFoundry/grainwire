using System.Diagnostics.Metrics;
using GrainWire.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace GrainWire.Internal;

/// <summary>
/// The subscriptions of this process to rooms' events for server code: asks the rooms, renews the leases, and hands on
/// what the rooms send. One for each host, and with it one observer, whatever it subscribes to. The design is
/// docs/specs/2026-12-27-room-events-for-server-code-amendment-design.md.
/// </summary>
/// <remarks>
/// <see cref="RoomEventReaders"/> has the subscriptions and decides what each message means for them. Here are the calls,
/// the clock and the limits. Each incarnation of a room with a subscription has a <see cref="Lease"/> with a timer of its
/// own, so that one room that does not answer holds up no other.
/// </remarks>
internal sealed class RoomEvents : IRoomEvents, IRoomEventObserver, IDisposable
{
    /// <summary>The most subscriptions of one process.</summary>
    internal const int MaxSubscriptions = 10_000;

    /// <summary>The longest time between two renewals. Two fifths of the lease when that is sooner.</summary>
    internal static readonly TimeSpan LongestRenewInterval = TimeSpan.FromSeconds(10);

    // Until the room has said how long its lease is: the default of RoomOptions.LeaseTimeout.
    private static readonly TimeSpan s_assumedLease = TimeSpan.FromSeconds(25);

    // What an app sets as the lease comes from the room unchecked. Outside these bounds the process would renew without
    // a pause, or wait longer than a timer can.
    private static readonly TimeSpan s_shortestLease = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan s_longestLease = TimeSpan.FromDays(1);

    // How long a host that stops waits for the rooms to hear it.
    private static readonly TimeSpan s_farewell = TimeSpan.FromSeconds(2);

    private static readonly TimerCallback s_tick = static lease => ((Lease)lease!).Owner.Tick((Lease)lease);

    private readonly IGrainFactory _grains;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly LogIds _logIds;
    private readonly RoomEventReaders _readers;
    private readonly RoomEventMetrics _metrics;
    private readonly CancellationTokenSource _stopping = new();

    // Guards the fields below, and keeps _leases in step with _readers: there is a lease exactly for the rooms with a
    // subscription that has not ended. Taken before the lock of _readers, never the other way round, and no room and no
    // subscription is called while it is held.
    private readonly Lock _gate = new();
    private readonly Dictionary<(RoomAddress Room, string Incarnation), Lease> _leases = [];
    private RoomEventProcess? _process;
    private bool _stopped;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="grains">Reaches the rooms.</param>
    /// <param name="serializer">Reads the payloads.</param>
    /// <param name="time">The clock of the leases.</param>
    /// <param name="logIds">How log lines name rooms.</param>
    /// <param name="log">The log.</param>
    /// <param name="meters">The host's meter factory, or null when it has none.</param>
    public RoomEvents(IGrainFactory grains, IRoomSerializer serializer, TimeProvider time, LogIds logIds, ILogger<RoomEvents> log,
        IMeterFactory? meters)
    {
        _grains = grains;
        _time = time;
        _logIds = logIds;
        _log = log;
        _readers = new RoomEventReaders(serializer, Ended);
        _metrics = new RoomEventMetrics(_readers, meters);
    }

    /// <summary>
    /// Registers the service. <see cref="RoomEventsLifetime"/> goes with it, as the participant of the silo or the client.
    /// </summary>
    /// <param name="services">The host's services.</param>
    internal static void Register(IServiceCollection services)
    {
        services.TryAddSingleton(static provider => new RoomEvents(
            provider.GetRequiredService<IGrainFactory>(), provider.GetRequiredService<IRoomSerializer>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System, provider.GetRequiredService<LogIds>(),
            provider.GetRequiredService<ILogger<RoomEvents>>(), provider.GetService<IMeterFactory>()));
        services.TryAddSingleton<IRoomEvents>(static provider => provider.GetRequiredService<RoomEvents>());
    }

    /// <inheritdoc />
    public async Task<RoomEventSubscription> SubscribeAsync(
        RoomAddress room, string incarnation, string topic, CancellationToken cancellationToken = default)
    {
        if (!RoomAddress.IsValidSegment(room.Type) || !RoomAddress.IsValidSegment(room.Id))
        {
            throw new ArgumentException("A room type and a room id are 1 to 128 characters of [A-Za-z0-9_.~-].", nameof(room));
        }

        ArgumentException.ThrowIfNullOrEmpty(incarnation);
        if (!RoomAddress.IsValidSegment(topic))
        {
            throw new ArgumentException("A topic is 1 to 128 characters of [A-Za-z0-9_.~-].", nameof(topic));
        }

        cancellationToken.ThrowIfCancellationRequested();
        RoomEventProcess process = await ProcessAsync().ConfigureAwait(false);
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        while (true)
        {
            (Lease lease, long number, RoomEventSubscription subscription) = Begin(room, incarnation, topic);
            long askedAt = _time.GetTimestamp();
            Task<RoomEventSubscribeReply> asked = Ask(lease.Grain,
                new RoomEventSubscribeRequest { Process = process, Incarnation = incarnation, Topic = topic, Number = number });
            RoomEventSubscribeReply reply;
            try
            {
                reply = await asked.WaitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The room may have registered it all the same, or may still.
                subscription.Finish(RoomEventsEnd.Disposed);
                _ = RemoveAfterAsync(asked, subscription, number);
                cancellationToken.ThrowIfCancellationRequested();
                if (ex is OperationCanceledException && _stopping.IsCancellationRequested)
                {
                    throw Stopped();
                }

                throw;
            }

            if (reply.Refusal is { } code)
            {
                subscription.Finish(RoomEventsEnd.Disposed);
                throw Refused(code);
            }

            // A confirmation that was under way for a whole lease is one the room may have forgotten again.
            if (Heard(lease, askedAt, reply.Lease))
            {
                _readers.Doubt(room, incarnation, [number]);
            }

            bool confirmed = _readers.Confirm(subscription, number);
            if (!confirmed || subscription.End is not null)
            {
                // Out of date, or it has ended before this. Ended leaves this case to here, since only now is it sure that
                // the request to remove it comes after the request to register it.
                Unsubscribe(subscription, number);
            }

            if (confirmed)
            {
                return subscription;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <inheritdoc />
    Task IRoomEventObserver.Deliver(RoomEventBatch batch)
    {
        _readers.Deliver(batch);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Ends every subscription as disposed, refuses new ones and tells the rooms, for <see cref="s_farewell"/> at most.
    /// Called while the rooms can still be reached. A room that is not told forgets the process when its lease runs out.
    /// </summary>
    /// <param name="cancellationToken">Stops the telling.</param>
    /// <returns>A task that completes when the rooms have answered, or the time is over.</returns>
    internal async Task StopAsync(CancellationToken cancellationToken)
    {
        List<(Lease Lease, RoomEventRenewRequest Farewell)> farewells = End();
        using CancellationTokenSource time = new(s_farewell, _time);
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(time.Token, cancellationToken);
        try
        {
            await Parallel.ForEachAsync(farewells, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = limit.Token },
                static async (room, token) =>
                {
                    try
                    {
                        Task asked = room.Lease.Grain.RenewEvents(room.Farewell);
                        Forget(asked);
                        await asked.WaitAsync(token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // This room cannot be told; the others can.
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The leases do the rest.
        }
    }

    /// <summary>Ends what a host that did not stop properly has left, without telling the rooms, and disposes the meter.</summary>
    public void Dispose()
    {
        End();
        _metrics.Dispose();
    }

    /// <summary>
    /// Ends every subscription as disposed, and refuses new ones. A second call does nothing.
    /// </summary>
    /// <returns>
    /// For each room with a subscription a renewal that lists none, which removes all of them. One request that is
    /// answered, and not a one-way request for each: those are lost when the connections close right after.
    /// </returns>
    private List<(Lease Lease, RoomEventRenewRequest Farewell)> End()
    {
        List<Lease> leases;
        lock (_gate)
        {
            if (_stopped)
            {
                return [];
            }

            _stopped = true;
            leases = [.. _leases.Values];
        }

        _stopping.Cancel();
        foreach (RoomEventSubscription subscription in _readers.All)
        {
            subscription.Finish(RoomEventsEnd.Disposed);
        }

        // There is no lease without a subscription, and no subscription without the process.
        return [.. leases.Select(lease => (lease, _readers.Renewal(_process!, lease.Room, lease.Incarnation)))];
    }

    private static ObjectDisposedException Stopped() => new(nameof(IRoomEvents), "The host is stopping: nothing can be subscribed to any more.");

    private static RoomEventsRefusedException Refused(string code) => new(code, code switch
    {
        Wire.Codes.RoomNotFound => "There is no room at this address.",
        Wire.Codes.StaleRoom => "The room at this address is another incarnation.",
        RoomEventsRefusedException.TooManySubscriptions => "The room or this process has as many subscriptions as it takes.",
        _ => "The room refused the subscription.",
    });

    /// <summary>
    /// This process, as rooms see it. Its observer is made with the first subscription, and not on the caller's thread:
    /// Orleans refuses to make one inside a grain, and a grain may subscribe.
    /// </summary>
    private async ValueTask<RoomEventProcess> ProcessAsync() => Volatile.Read(ref _process) ?? await Task.Run(() =>
    {
        lock (_gate)
        {
            // The Orleans client may be gone by now, and would answer with an exception of its own.
            if (_stopped)
            {
                throw Stopped();
            }

            // Orleans keeps the observer by a weak reference; this service lives as long as the host.
            return _process ??= new RoomEventProcess
            {
                Id = Guid.NewGuid().ToString("N"), Observer = _grains.CreateObjectReference<IRoomEventObserver>(this)
            };
        }
    }).ConfigureAwait(false);

    /// <summary>Makes a pending subscription and, for the first one to a room, the room's lease.</summary>
    private (Lease Lease, long Number, RoomEventSubscription Subscription) Begin(RoomAddress room, string incarnation, string topic)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                throw Stopped();
            }

            if (_readers.Count >= MaxSubscriptions)
            {
                throw Refused(RoomEventsRefusedException.TooManySubscriptions);
            }

            (long number, RoomEventSubscription subscription) = _readers.Add(room, incarnation, topic);
            if (!_leases.TryGetValue((room, incarnation), out Lease? lease))
            {
                long now = _time.GetTimestamp();
                lease = new Lease(this, room, incarnation, _grains.GetGrain<IRoomEventGrain>(room.ToGrainId()))
                {
                    Length = s_assumedLease, HeardFrom = now, RenewedAt = now
                };
                lease.Timer = CreateTimer(lease);
                _leases[(room, incarnation)] = lease;
                Arm(lease);
            }

            return (lease, number, subscription);
        }
    }

    private ITimer CreateTimer(Lease lease)
    {
        // The timer would otherwise carry the ExecutionContext of whoever subscribed first, its HTTP request and Orleans'
        // RequestContext included, into every renewal.
        if (ExecutionContext.IsFlowSuppressed())
        {
            return _time.CreateTimer(s_tick, lease, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        using (ExecutionContext.SuppressFlow())
        {
            return _time.CreateTimer(s_tick, lease, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Sets the lease's timer for its next renewal or its end, whichever is first. Called with the gate held.</summary>
    private void Arm(Lease lease)
    {
        TimeSpan wait = RenewInterval(lease.Length) - _time.GetElapsedTime(lease.RenewedAt);
        TimeSpan left = lease.Length - _time.GetElapsedTime(lease.HeardFrom);
        wait = left < wait ? left : wait;

        // Up to the next millisecond, which is what a timer counts in: one that fired a little early would find nothing due.
        lease.Timer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(Math.Max(0, wait.TotalMilliseconds))), Timeout.InfiniteTimeSpan);
    }

    private static TimeSpan RenewInterval(TimeSpan lease) => lease * 0.4 < LongestRenewInterval ? lease * 0.4 : LongestRenewInterval;

    /// <summary>
    /// Notes that the room has answered a request.
    /// </summary>
    /// <param name="lease">The room's lease.</param>
    /// <param name="askedAt">When the request was made: the room has heard from the process no earlier than that.</param>
    /// <param name="length">How long the room says its lease is.</param>
    /// <returns>True when the answer is so late that the lease the room counted from the request has run out again.</returns>
    private bool Heard(Lease lease, long askedAt, TimeSpan length)
    {
        length = length < s_shortestLease ? s_shortestLease : length > s_longestLease ? s_longestLease : length;
        lock (_gate)
        {
            // Not the time of the next renewal: this answer says nothing about the subscriptions made before, and an app
            // that keeps subscribing must not put off the renewal that does.
            lease.Length = length;
            lease.HeardFrom = Math.Max(lease.HeardFrom, askedAt);
            if (!lease.Ended)
            {
                Arm(lease);
            }
        }

        return _time.GetElapsedTime(askedAt) >= length;
    }

    /// <summary>The timer's callback: gives up a room that has not answered for a whole lease, and renews when it is time.</summary>
    private void Tick(Lease lease)
    {
        List<RoomEventSubscription> lost = [];
        lock (_gate)
        {
            if (lease.Ended)
            {
                return;
            }

            if (_time.GetElapsedTime(lease.HeardFrom) >= lease.Length)
            {
                lost = _readers.Lose(lease.Room, lease.Incarnation);

                // For those that still wait for their confirmation, and those that come: a new time begins.
                lease.HeardFrom = _time.GetTimestamp();
            }
        }

        if (lost.Count > 0)
        {
            _log.LogDebug("Room {RoomType}/{Room} has not answered for {Lease}: {Count} subscriptions to its events end.",
                lease.Room.Type, _logIds.Room(lease.Room), lease.Length, lost.Count);
            foreach (RoomEventSubscription subscription in lost)
            {
                subscription.Finish(RoomEventsEnd.Interrupted);
            }
        }

        RoomEventRenewRequest? renewal = null;
        lock (_gate)
        {
            if (lease.Ended)
            {
                return;
            }

            // There is no lease without a subscription, and no subscription without the process.
            if (_time.GetElapsedTime(lease.RenewedAt) >= RenewInterval(lease.Length))
            {
                lease.RenewedAt = _time.GetTimestamp();
                renewal = _readers.Renewal(_process!, lease.Room, lease.Incarnation);
            }

            Arm(lease);
        }

        if (renewal is not null)
        {
            _ = RenewAsync(lease, renewal);
        }
    }

    /// <summary>
    /// Sends one renewal. It is not waited for longer than the lease, so that no more than three are under way to a room
    /// that does not answer. One that fails is not repeated: the next one follows, or the lease runs out.
    /// </summary>
    private async Task RenewAsync(Lease lease, RoomEventRenewRequest request)
    {
        long askedAt = _time.GetTimestamp();
        try
        {
            Task<RoomEventRenewReply> asked = lease.Grain.RenewEvents(request);
            Forget(asked);
            RoomEventRenewReply reply = await asked.WaitAsync(lease.Length, _time).ConfigureAwait(false);
            Heard(lease, askedAt, reply.Lease);
            _readers.Renewed(lease.Room, request, reply);
        }
        catch (Exception ex)
        {
            if (_log.IsEnabled(LogLevel.Debug))
            {
                _log.LogDebug(_logIds.Exception(ex, lease.Room), "Room {RoomType}/{Room} did not answer a renewal of the subscriptions to its events.",
                    lease.Room.Type, _logIds.Room(lease.Room));
            }
        }
    }

    /// <summary>What follows the end of a subscription, whatever ended it.</summary>
    private void Ended(RoomEventSubscription subscription, long number, bool confirmed)
    {
        bool stopped;
        lock (_gate)
        {
            stopped = _stopped;
            if (!_readers.Has(subscription.Room, subscription.Incarnation)
                && _leases.Remove((subscription.Room, subscription.Incarnation), out Lease? lease))
            {
                lease.Ended = true;
                lease.Timer.Dispose();
            }
        }

        // It has ended, so this is never null.
        RoomEventsEnd end = subscription.End!.Value;

        // One without a confirmation is one the app does not have. It gets one that overflows before, which says so.
        if (confirmed || end is RoomEventsEnd.Overflow)
        {
            _metrics.Ended(subscription.Room.Type, end, subscription.Overflowed);
        }

        // After the other two ends the room has it no more. SubscribeAsync removes one that is not confirmed, and a host that
        // stops tells the room once for all of them.
        if (confirmed && !stopped && end is RoomEventsEnd.Disposed or RoomEventsEnd.Overflow)
        {
            Unsubscribe(subscription, number);
        }
    }

    /// <summary>
    /// Asks the room to remove a subscription, one way. When that is lost, the next renewal or the end of the lease does
    /// the same.
    /// </summary>
    private void Unsubscribe(RoomEventSubscription subscription, long number)
    {
        // Set before anything was subscribed.
        RoomEventProcess process = Volatile.Read(ref _process)!;
        try
        {
            Forget(_grains.GetGrain<IRoomEventGrain>(subscription.Room.ToGrainId()).UnsubscribeEvents(
                new RoomEventUnsubscribeRequest { ProcessId = process.Id, Incarnation = subscription.Incarnation, Number = number }));
        }
        catch (Exception)
        {
            // The host has stopped, or the cluster cannot be reached. The lease ends it.
        }
    }

    /// <summary>
    /// Removes a subscription nobody waits for any more, once the room has answered the request to register it. Sent at
    /// once, the request to remove it could come first.
    /// </summary>
    private async Task RemoveAfterAsync(Task<RoomEventSubscribeReply> asked, RoomEventSubscription subscription, long number)
    {
        try
        {
            if ((await asked.ConfigureAwait(false)).Refusal is not null)
            {
                return;
            }
        }
        catch (Exception)
        {
            // Nobody knows whether the room has it.
        }

        Unsubscribe(subscription, number);
    }

    // An exception that Orleans throws at once comes out of the task too, so that both are handled in one place.
    private static async Task<RoomEventSubscribeReply> Ask(IRoomEventGrain room, RoomEventSubscribeRequest request) =>
        await room.SubscribeEvents(request).ConfigureAwait(false);

    // Reads the exception of a task that nobody waits for, or not to its end, so that it is not reported as unobserved.
    private static void Forget(Task task) => _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>
    /// What this process knows of its lease in one incarnation of a room, for as long as it has a subscription there that
    /// has not ended. Guarded by the gate.
    /// </summary>
    private sealed class Lease(RoomEvents owner, RoomAddress room, string incarnation, IRoomEventGrain grain)
    {
        public readonly RoomEvents Owner = owner;
        public readonly RoomAddress Room = room;
        public readonly string Incarnation = incarnation;
        public readonly IRoomEventGrain Grain = grain;

        // Set right after the lease is made, and used by nobody before.
        public ITimer Timer = null!;

        // How long the room keeps the subscriptions after it last heard from the process.
        public TimeSpan Length;

        // When the latest request was made that the room has answered: the lease counts from here.
        public long HeardFrom;

        // When the latest renewal was made.
        public long RenewedAt;

        // The last subscription has ended, and the timer is disposed.
        public bool Ended;
    }
}

/// <summary>
/// Creates <see cref="RoomEvents"/> when the silo or the Orleans client has started, so that its instruments are there from
/// the start, and stops it first when that stops, while the rooms can still be told.
/// </summary>
/// <param name="services">Asked only then: a client cannot have a participant that needs the client.</param>
internal sealed class RoomEventsLifetime(IServiceProvider services)
    : ILifecycleParticipant<ISiloLifecycle>, ILifecycleParticipant<IClusterClientLifecycle>
{
    /// <inheritdoc />
    public void Participate(ISiloLifecycle lifecycle) => Subscribe(lifecycle);

    /// <inheritdoc />
    public void Participate(IClusterClientLifecycle lifecycle) => Subscribe(lifecycle);

    private void Subscribe(ILifecycleObservable lifecycle) => lifecycle.Subscribe(nameof(RoomEvents), ServiceLifecycleStage.Active,
        _ =>
        {
            services.GetRequiredService<RoomEvents>();
            return Task.CompletedTask;
        },
        cancellationToken => services.GetRequiredService<RoomEvents>().StopAsync(cancellationToken));
}
