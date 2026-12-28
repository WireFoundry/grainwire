namespace GrainWire;

/// <summary>
/// Thrown by <see cref="RoomGrain{TState}.UnknownCommand"/>: the room has no command of this name. The sender gets the
/// same <c>unknown-command</c> error as for a command with no handler, and nothing the command did is kept or sent.
/// </summary>
// The alias keeps the type from older silos: see RoomExceptionCodec.
[Alias("grainwire-unknown-command")]
public sealed class RoomUnknownCommandException : Exception
{
    // In Data, which crosses a grain call: see RoomExceptionCodec.
    private const string CommandKey = "GrainWire.Command";

    // Not in Data: an exception that comes from another process was not made here.
    private readonly TaskScheduler? _madeOn = TaskScheduler.Current;

    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="command">The command name the room does not know.</param>
    public RoomUnknownCommandException(string command)
        : base($"This room has no command '{command}'.") => Data[CommandKey] = command;

    /// <summary>
    /// The command name the room does not know.
    /// </summary>
    public string Command => Data[CommandKey] as string ?? "";

    /// <summary>Whether the code of the grain that asks made it: see <see cref="RoomRejectedException.MadeHere"/>.</summary>
    internal bool MadeHere => ReferenceEquals(_madeOn, TaskScheduler.Current) && !ReferenceEquals(_madeOn, TaskScheduler.Default);
}
