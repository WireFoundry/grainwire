namespace GrainWire;

/// <summary>
/// Thrown by <c>Reject</c> to end a command without changing anything. With <see cref="RollbackMode.None"/> the room
/// trusts it to have changed nothing, except the one <see cref="RoomPayload.As{T}"/> throws for a payload it cannot read.
/// </summary>
// The alias keeps the type from older silos: see RoomExceptionCodec.
[Alias("grainwire-rejection")]
public sealed class RoomRejectedException : Exception
{
    // In Data, which crosses a grain call: see RoomExceptionCodec.
    private const string CodeKey = "GrainWire.Code";
    private const string MayHaveChangedStateKey = "GrainWire.MayHaveChangedState";

    // Not in Data: an exception that comes from another process was not made here.
    private readonly TaskScheduler? _madeOn = TaskScheduler.Current;

    /// <summary>
    /// Creates a rejection a room made on purpose.
    /// </summary>
    /// <param name="reason">Why the command was rejected. It is sent to the client.</param>
    /// <param name="code">Optional machine-readable code for the client.</param>
    public RoomRejectedException(string reason, string? code = null)
        : base(reason)
    {
        SetCode(code);
    }

    /// <summary>
    /// Creates the rejection of a payload that could not be read. Unlike a rejection the room made on purpose, it is
    /// not trusted to have changed nothing: the handler may have changed the state before it read the payload.
    /// </summary>
    /// <param name="reason">Why the command was rejected. It is sent to the client.</param>
    /// <param name="code">The machine-readable code for the client.</param>
    /// <param name="inner">The serializer's exception.</param>
    internal RoomRejectedException(string reason, string code, Exception inner)
        : base(reason, inner)
    {
        SetCode(code);
        Data[MayHaveChangedStateKey] = true;
    }

    /// <summary>
    /// The machine-readable code sent to the client, or null to use the default.
    /// </summary>
    public string? Code => Data[CodeKey] as string;

    /// <summary>
    /// True when the rejection came from code that may already have changed the state, so that
    /// <see cref="RollbackMode.None"/> cannot trust it to have changed nothing.
    /// </summary>
    internal bool MayHaveChangedState => Data[MayHaveChangedStateKey] is true;

    /// <summary>
    /// Whether the code of the grain that asks made the rejection. Orleans runs each grain on a scheduler of its own, and
    /// hands an exception from one grain to another of the same silo as it is. False for one that was made off any grain's
    /// scheduler, after a <c>ConfigureAwait(false)</c>: nothing says whose code that was.
    /// </summary>
    internal bool MadeHere => ReferenceEquals(_madeOn, TaskScheduler.Current) && !ReferenceEquals(_madeOn, TaskScheduler.Default);

    private void SetCode(string? code)
    {
        if (code is not null)
        {
            Data[CodeKey] = code;
        }
    }
}
