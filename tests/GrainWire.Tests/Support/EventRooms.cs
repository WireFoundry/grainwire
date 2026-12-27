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
    /// <summary>Changes the state, then sends: the change stays only if the command commits.</summary>
    [OnMessage("announce")]
    public int Announce(PlayerId player, AnnounceRequest request)
    {
        State.Changes++;
        SendToServer(request.Topic!, request.Name!, new { State.Changes });
        return State.Changes;
    }

    /// <summary>Sends, and answers the name of the exception's type and of the argument it blames.</summary>
    [OnMessage("try-announce")]
    public string? TryAnnounce(PlayerId player, AnnounceRequest request) =>
        Failure(() => SendToServer(request.Topic!, request.Name!));

    [OnMessage("changes")]
    public int Changes(PlayerId player) => State.Changes;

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
