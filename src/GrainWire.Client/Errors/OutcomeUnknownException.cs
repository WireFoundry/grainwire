namespace GrainWire.Client;

/// <summary>
/// No reply arrived in time, or before the client was closed. Or the command was sent more than once and the server
/// refused one copy, and no reply said what became of another: <see cref="Exception.InnerException"/> is the refusal then,
/// a <see cref="RejectedException"/> or a <see cref="RoomException"/>. The command may or may not have been applied: this
/// is not a rejection.
/// The room's next snapshot or events will show what happened.
/// </summary>
public sealed class OutcomeUnknownException : GrainWireClientException
{
    /// <summary>Creates the error of a command that got no reply.</summary>
    public OutcomeUnknownException(string commandId)
        : base("No reply arrived; the outcome of the request is unknown.") => CommandId = commandId;

    internal OutcomeUnknownException(string commandId, Exception refusal)
        : base("Only some copies of the request were refused; its outcome is unknown.", refusal) => CommandId = commandId;

    /// <summary>The command id the request was sent with.</summary>
    public string CommandId { get; }
}
