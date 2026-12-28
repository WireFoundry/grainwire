using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using GrainWire.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrainWire.Tests.Support;

/// <summary>
/// The rooms of a test of <see cref="RoomEvents"/> and the process that listens to them, on a clock the test moves. A
/// room keeps its registrations as a real one does, and a test decides when, and whether, its answers arrive.
/// </summary>
internal sealed class FakeEventRooms : IDisposable
{
    private readonly ConcurrentDictionary<GrainId, FakeEventRoom> _rooms = new();
    private int _observers;

    public FakeEventRooms()
    {
        IGrainFactory grains = DispatchProxy.Create<IGrainFactory, Grains>();
        ((Grains)(object)grains).Rooms = this;
        Events = new RoomEvents(grains, new JsonRoomSerializer(), Time, new LogIds(new GrainWireLogOptions(), "tests"), NullLogger<RoomEvents>.Instance,
            Services.GetRequiredService<IMeterFactory>());
    }

    public FakeTimeProvider Time { get; } = new();

    /// <summary>The host's services: a meter factory, for a <see cref="MetricRecorder"/>.</summary>
    public ServiceProvider Services { get; } = new ServiceCollection().AddMetrics().BuildServiceProvider();

    /// <summary>The service under test.</summary>
    public RoomEvents Events { get; }

    /// <summary>How many observers the process has made.</summary>
    public int Observers => Volatile.Read(ref _observers);

    public FakeEventRoom Room(string id = "agent-1") => _rooms.GetOrAdd(new RoomAddress("tasks", id).ToGrainId(), _ => new FakeEventRoom(new RoomAddress("tasks", id), Time));

    public void Dispose()
    {
        Events.Dispose();
        Services.Dispose();
    }

    /// <summary>Has the two methods that <see cref="RoomEvents"/> calls.</summary>
    public class Grains : DispatchProxy
    {
        internal FakeEventRooms Rooms { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case nameof(IGrainFactory.CreateObjectReference):
                    Interlocked.Increment(ref Rooms._observers);
                    return args![0];
                case nameof(IGrainFactory.GetGrain) when args is [GrainId id]:
                    return Rooms._rooms[id];
                default:
                    throw new NotSupportedException(method?.Name);
            }
        }
    }
}

/// <summary>A room of <see cref="FakeEventRooms"/>. Unless the test says otherwise it answers inside the call.</summary>
internal sealed class FakeEventRoom(RoomAddress address, TimeProvider time) : IRoomEventGrain
{
    private readonly Lock _turn = new();
    private readonly List<RoomEventRenewRequest> _renewals = [];
    private readonly List<string> _calls = [];
    private RoomEventRegistrations _registrations = new(address, "i1", time);

    public RoomAddress Address => address;

    /// <summary>What the app has set as the room type's <see cref="RoomOptions.LeaseTimeout"/>.</summary>
    public TimeSpan LeaseTimeout { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>How many of the next requests to remove a subscription are lost on their way.</summary>
    public int LoseUnsubscribes { get; set; }

    private TimeSpan Lease => RoomEventRegistrations.LeaseFor(LeaseTimeout);

    /// <summary>Whether the room exists: a renewal of one that does not says so.</summary>
    public bool Exists { get; set; } = true;

    /// <summary>What <see cref="SubscribeEvents"/> does; by default <see cref="Register"/>.</summary>
    public Func<RoomEventSubscribeRequest, Task<RoomEventSubscribeReply>>? OnSubscribe { get; set; }

    /// <summary>What <see cref="RenewEvents"/> does; by default <see cref="Renew"/>.</summary>
    public Func<RoomEventRenewRequest, Task<RoomEventRenewReply>>? OnRenew { get; set; }

    public IReadOnlyList<RoomEventRenewRequest> Renewals
    {
        get
        {
            lock (_turn)
            {
                return [.. _renewals];
            }
        }
    }

    /// <summary>The numbers in the order in which their registration ("+1") and removal ("-1") reached the room.</summary>
    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_turn)
            {
                return [.. _calls];
            }
        }
    }

    public int Subscriptions
    {
        get
        {
            lock (_turn)
            {
                return _registrations.Subscriptions;
            }
        }
    }

    /// <summary>The room starts again: it has forgotten who listens, and tells nobody.</summary>
    public void StartAgain()
    {
        lock (_turn)
        {
            _registrations = new RoomEventRegistrations(address, "i1", time);
        }
    }

    /// <summary>Looks for processes that are gone, as a real room does every <see cref="RoomOptions.LeaseCheckInterval"/>.</summary>
    public void CheckLeases()
    {
        lock (_turn)
        {
            _registrations.DropExpired(Lease);
        }
    }

    public RoomEventSubscribeReply Register(RoomEventSubscribeRequest request)
    {
        lock (_turn)
        {
            _calls.Add($"+{request.Number}");
            return new RoomEventSubscribeReply { Lease = Lease, Refusal = _registrations.TryAdd(request) ? null : "too-many-subscriptions" };
        }
    }

    public RoomEventRenewReply Renew(RoomEventRenewRequest request)
    {
        lock (_turn)
        {
            return new RoomEventRenewReply { RoomExists = Exists, Lease = Lease, Unknown = Exists ? _registrations.Renew(request) : [] };
        }
    }

    /// <summary>What the room sends in one operation.</summary>
    public void Send(params (string Topic, string Name, byte[]? Data)[] events)
    {
        List<(IRoomEventObserver Observer, RoomEventBatch Batch)> batches;
        lock (_turn)
        {
            batches = _registrations.Address(events);
        }

        foreach ((IRoomEventObserver observer, RoomEventBatch batch) in batches)
        {
            _ = observer.Deliver(batch);
        }
    }

    public Task<RoomEventSubscribeReply> SubscribeEvents(RoomEventSubscribeRequest request) =>
        OnSubscribe is { } subscribe ? subscribe(request) : Task.FromResult(Register(request));

    public Task<RoomEventRenewReply> RenewEvents(RoomEventRenewRequest request)
    {
        lock (_turn)
        {
            _renewals.Add(request);
        }

        return OnRenew is { } renew ? renew(request) : Task.FromResult(Renew(request));
    }

    public Task UnsubscribeEvents(RoomEventUnsubscribeRequest request)
    {
        lock (_turn)
        {
            if (LoseUnsubscribes > 0)
            {
                LoseUnsubscribes--;
                return Task.CompletedTask;
            }

            _calls.Add($"-{request.Number}");
            _registrations.Remove(request.ProcessId, request.Number);
        }

        return Task.CompletedTask;
    }
}
