using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using GrainWire.Internal;

namespace GrainWire.Tests.Support;

[GenerateSerializer]
public sealed class AnnouncerState
{
    [Id(0)] public int Changes { get; set; }
}

/// <summary>What a test asks <see cref="AnnouncerRoom"/> to send to server code.</summary>
public sealed record AnnounceRequest(string? Topic, string? Name);

/// <summary>A room's own grain interface, to call it outside its operations.</summary>
public interface IAnnouncerRoom : IGrainWithStringKey
{
    /// <summary>Calls <c>SendToServer</c> outside an operation.</summary>
    /// <returns>The name of the exception's type, or null when there was none.</returns>
    Task<string?> AnnounceOutside();
}

/// <summary>A room that sends events to server code (<see cref="IRoomEvents"/>).</summary>
[RoomType("announcer")]
public sealed class AnnouncerRoom : RoomGrain<AnnouncerState>, IAnnouncerRoom
{
    /// <summary>Sends, and answers the name of the exception's type and of the argument it blames.</summary>
    [OnMessage("try-announce")]
    public string? TryAnnounce(PlayerId player, AnnounceRequest request) =>
        Failure(() => SendToServer(request.Topic!, request.Name!));

    public Task<string?> AnnounceOutside() => Task.FromResult(Failure(() => SendToServer("task-1", "changed")));

    private static string? Failure(Action send)
    {
        try
        {
            send();
            return null;
        }
        catch (ArgumentException ex)
        {
            return $"{ex.GetType().Name}:{ex.ParamName}";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }
}

/// <summary>
/// What a test lets a <see cref="ScriptedRoom"/> do, by room id. The silo of the room tests runs in the test's process, so
/// a test writes the room's code where it checks what comes of it.
/// </summary>
internal sealed class RoomScript
{
    private static readonly ConcurrentDictionary<string, RoomScript> s_scripts = new();

    /// <summary>The handler of the command "run", and what <see cref="IScriptedRoom.Execute"/> runs.</summary>
    public Func<ScriptedRoom, Task<object?>> Run { get; set; } = _ => Task.FromResult<object?>(null);

    /// <summary><c>OnPresenceChanged</c>.</summary>
    public Func<ScriptedRoom, PlayerId, PresenceStatus, Task> Presence { get; set; } = (_, _, _) => Task.CompletedTask;

    /// <summary><c>OnPlayerLeft</c>.</summary>
    public Action<ScriptedRoom> Left { get; set; } = _ => { };

    /// <summary>The processes that listen, by id, as <see cref="IScriptedRoom.ListenHere"/> registers them.</summary>
    public ConcurrentDictionary<string, RecordingListener> Listeners { get; } = new();

    public static RoomScript For(string roomId) => s_scripts.GetOrAdd(roomId, _ => new RoomScript());
}

/// <summary>
/// A listening process that notes what the room hands it. It is the object itself and no reference to it, so it has the
/// batch before the room's turn is over: once the reply to a command is there, what is not here was not sent.
/// </summary>
internal sealed class RecordingListener : IRoomEventObserver
{
    private readonly ConcurrentQueue<RoomEventBatch> _batches = new();

    /// <summary>What each delivery answers after it was noted; by default that it worked.</summary>
    public Func<Task> Answer { get; set; } = () => Task.CompletedTask;

    public IReadOnlyList<RoomEventBatch> Batches => [.. _batches];

    /// <summary>The events of all batches, each as "name" or "name:payload".</summary>
    public IReadOnlyList<string> Events =>
        [.. _batches.SelectMany(batch => batch.Items).Select(item => item.Data is null ? item.Name : $"{item.Name}:{Encoding.UTF8.GetString(item.Data)}")];

    public Task Deliver(RoomEventBatch batch)
    {
        _batches.Enqueue(batch);
        return Answer();
    }
}

/// <summary>The calls of a <see cref="ScriptedRoom"/> that are not a gateway's.</summary>
internal interface IScriptedRoom : IGrainWithStringKey
{
    /// <summary>
    /// Registers a subscription of one of <see cref="RoomScript.Listeners"/>, as the request of a process does.
    /// </summary>
    /// <returns>Why the room refused it, or null.</returns>
    Task<string?> ListenHere(string process, long number, string topic);

    /// <summary>Lets Orleans stop the activation once this call is over.</summary>
    Task Deactivate();

    /// <summary>Runs <see cref="RoomScript.Run"/> through <c>ExecuteAsync</c>, up to the given number of times.</summary>
    /// <returns>The name of the first exception's type, which ends it, or null when there was none.</returns>
    Task<string?> Execute(int times);

    /// <summary>
    /// Runs <see cref="RoomScript.Run"/> through <c>ExecuteAsync</c>, as a grain method of an app does: what it throws goes to
    /// the caller.
    /// </summary>
    Task Change();

    /// <summary>Runs <see cref="RoomScript.Run"/> as it is, as a grain method does that checks before it calls <c>ExecuteAsync</c>.</summary>
    Task Check();

    /// <summary>What the dashboard is shown of the room's state and members, as JSON, without the times of joining.</summary>
    Task<string> Inspect();
}

/// <summary>A room that does what its <see cref="RoomScript"/> says.</summary>
public abstract class ScriptedRoom : RoomGrain<AnnouncerState>, IScriptedRoom
{
    private RoomScript Script => RoomScript.For(RoomId);

    public new AnnouncerState State => base.State;

    [OnMessage("run")]
    public Task<object?> Run(PlayerId player) => Script.Run(this);

    [OnMessage("changes")]
    public int Changes(PlayerId player) => State.Changes;

    protected override object? GetSnapshot(PlayerId viewer) => new { State.Changes };

    protected override Task OnPresenceChanged(PlayerId player, PresenceStatus status) => Script.Presence(this, player, status);

    protected override Task OnPlayerLeft(PlayerId player, LeaveReason reason)
    {
        Script.Left(this);
        return Task.CompletedTask;
    }

    // The room API, for the script.
    public void ToServer(string topic, string name, object? data = null) => SendToServer(topic, name, data);

    public void ToAll(string name, object? data = null, bool keep = false) => Broadcast(name, data, keep: keep);

    public void ToOne(string player, string name, object? data = null) => SendTo(new PlayerId(player), name, data);

    public void Refuse() => Reject("No.");

    public void Close() => CloseRoom("Over.");

    public Task Nested(Func<Task> work) => ExecuteAsync(work);

    async Task<string?> IScriptedRoom.ListenHere(string process, long number, string topic) =>
        (await ((IRoomEventGrain)this).SubscribeEvents(new RoomEventSubscribeRequest
        {
            Process = new RoomEventProcess { Id = process, Observer = Script.Listeners[process] },
            Incarnation = Incarnation!,
            Topic = topic,
            Number = number,
        })).Refusal;

    Task IScriptedRoom.Deactivate()
    {
        DeactivateOnIdle();
        return Task.CompletedTask;
    }

    async Task<string?> IScriptedRoom.Execute(int times)
    {
        try
        {
            for (int i = 0; i < times; i++)
            {
                await ExecuteAsync(() => Script.Run(this));
            }

            return null;
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    Task IScriptedRoom.Change() => ExecuteAsync(() => Script.Run(this));

    Task IScriptedRoom.Check() => Script.Run(this);

    Task<string> IScriptedRoom.Inspect()
    {
        RoomDetails details = ((IInspectedRoom)this).Inspect()!;
        return Task.FromResult(JsonSerializer.Serialize(new
        {
            details.State,
            Members = details.Members.Select(member => new { member.Player, member.Role, member.Presence, member.Connections }),
        }));
    }
}

/// <summary>In memory.</summary>
[RoomType("scripted")]
public sealed class MemoryScriptedRoom : ScriptedRoom;

/// <summary>Saved to the shared test storage.</summary>
[RoomType("pscripted")]
public sealed class PersistentScriptedRoom : ScriptedRoom;

/// <summary>In memory, RollbackMode.None.</summary>
[RoomType("scripted-none")]
public sealed class TrustingScriptedRoom : ScriptedRoom;

/// <summary>Saved to the shared test storage, RollbackMode.None.</summary>
[RoomType("pscripted-none")]
public sealed class PersistentTrustingScriptedRoom : ScriptedRoom;

/// <summary>
/// In memory, with a lease of 6 seconds that is checked every 0.1 seconds: short enough to wait for, and long enough that a
/// pause of the test process does not cut off a process that renews.
/// </summary>
[RoomType("scripted-lease")]
public sealed class ShortLeaseScriptedRoom : ScriptedRoom;

/// <summary>Saved to the shared test storage, with the lease of <see cref="ShortLeaseScriptedRoom"/>.</summary>
[RoomType("pscripted-lease")]
public sealed class PersistentShortLeaseScriptedRoom : ScriptedRoom;

/// <summary>In memory, with a lease shorter than any that listening processes can keep, checked every 10 ms.</summary>
[RoomType("scripted-tiny-lease")]
public sealed class TinyLeaseScriptedRoom : ScriptedRoom;

/// <summary>The settings of the rooms that send events to server code.</summary>
public static class EventRooms
{
    public static void Configure(GrainWireSiloBuilder gw) => gw
        .ConfigureRoom("scripted", Short)
        .ConfigureRoom("pscripted", o =>
        {
            Short(o);
            o.StorageProvider = TestSilo.Storage;
        })
        .ConfigureRoom("scripted-lease", ShortLease)
        .ConfigureRoom("pscripted-lease", o =>
        {
            ShortLease(o);
            o.StorageProvider = TestSilo.Storage;
        })
        .ConfigureRoom("scripted-tiny-lease", o =>
        {
            o.LeaseTimeout = TimeSpan.FromMilliseconds(50);
            o.LeaseCheckInterval = TimeSpan.FromMilliseconds(10);
        })
        .ConfigureRoom("scripted-none", o => o.Rollback = RollbackMode.None)
        .ConfigureRoom("pscripted-none", o =>
        {
            o.StorageProvider = TestSilo.Storage;
            o.Rollback = RollbackMode.None;
        });

    private static void Short(RoomOptions options) => options.GracePeriod = TimeSpan.FromSeconds(1);

    private static void ShortLease(RoomOptions options)
    {
        options.LeaseTimeout = TimeSpan.FromSeconds(6);
        options.LeaseCheckInterval = TimeSpan.FromMilliseconds(100);
    }
}
