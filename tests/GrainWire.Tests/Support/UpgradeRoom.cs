using Microsoft.Extensions.DependencyInjection;
using Orleans.Runtime.Placement;
using Orleans.Serialization;
using Orleans.Storage;

namespace GrainWire.Tests.Support;

[GenerateSerializer]
public sealed class UpgradeState
{
    [Id(0)] public int Value { get; set; }
}

/// <summary>The room's own grain method. The aliases let the processes of both versions send the same call.</summary>
[Alias("upgrade-room")]
public interface IUpgradeRoom : IGrainWithStringKey
{
    /// <summary>Rejects, whatever it is asked.</summary>
    [Alias("refuse")]
    Task Refuse();
}

/// <summary>
/// A stored room that a silo of 0.1.0-preview.1 (tests/GrainWire.PreviewSilo, which compiles this file too) and one of this
/// version both have. Only here does it tell server code what has changed.
/// </summary>
[RoomType(Type)]
public sealed class UpgradeRoom : RoomGrain<UpgradeState>, IUpgradeRoom
{
    public const string Type = "upgrade";
    public const string Topic = "task-1";
    private const string Storage = "folder";

    /// <summary>Registers the room's storage, which the silos of both versions share.</summary>
    /// <param name="gw">The silo's builder.</param>
    /// <param name="folder">Where the rooms are stored.</param>
    /// <param name="lease">The room's <see cref="RoomOptions.LeaseTimeout"/>, or null for the default.</param>
    public static void Configure(GrainWireSiloBuilder gw, string folder, TimeSpan? lease = null)
    {
        gw.Services.AddKeyedSingleton<IGrainStorage>(Storage, (services, _) => new FolderStorage(services.GetRequiredService<Serializer>(), folder));
        gw.ConfigureRoom(Type, o =>
        {
            o.StorageProvider = Storage;
            o.LeaseTimeout = lease ?? o.LeaseTimeout;
        });
    }

    [OnMessage("add", From = CommandSenders.Any)]
    public int Add(PlayerId player, int by)
    {
        State.Value += by;
        Broadcast("changed", State.Value);
#if !PREVIEW_SILO
        SendToServer(Topic, "changed", State.Value);
#endif
        return State.Value;
    }

    [OnMessage("read", From = CommandSenders.Any)]
    public int Read(PlayerId player) => State.Value;

    public Task Refuse() => ExecuteAsync(() => throw new RoomRejectedException("The room is full.", "full"));

    /// <summary>Lets the room go on on another silo, as Orleans does when it spreads the grains of a cluster.</summary>
    [OnMessage("move", From = CommandSenders.Any)]
    public void Move(PlayerId player, string silo)
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, SiloAddress.FromParsableString(silo));
        MigrateOnIdle();
    }
}

/// <summary>Stores each state in a file, for silos in more than one process.</summary>
public sealed class FolderStorage(Serializer serializer, string folder) : IGrainStorage
{
    public async Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        string path = PathOf(stateName, grainId);
        grainState.RecordExists = File.Exists(path);
        grainState.State = grainState.RecordExists ? serializer.Deserialize<T>(await File.ReadAllBytesAsync(path)) : Activator.CreateInstance<T>();
    }

    public async Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        // Moved into its place, so that a silo that stops in the middle leaves the last one whole.
        string path = PathOf(stateName, grainId);
        await File.WriteAllBytesAsync(path + ".new", serializer.SerializeToArray(grainState.State));
        File.Move(path + ".new", path, overwrite: true);
        grainState.RecordExists = true;
    }

    public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        File.Delete(PathOf(stateName, grainId));
        grainState.State = Activator.CreateInstance<T>();
        grainState.RecordExists = false;
        return Task.CompletedTask;
    }

    private string PathOf(string stateName, GrainId grainId) => Path.Combine(folder, $"{grainId.Key}-{stateName}");
}
