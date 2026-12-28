using System.Collections.Concurrent;
using GrainWire.Internal;
using GrainWire.Protocol;

namespace GrainWire.Tests.Support;

/// <summary>
/// Fails the first of a process's calls of each kind that follow a room: the subscribing and the reading. As when the
/// room's silo is stopping. Registered as an <see cref="IOutgoingGrainCallFilter"/> of the process.
/// </summary>
/// <param name="read">The command that reads the room.</param>
internal sealed class UnsteadyRooms(string read) : IOutgoingGrainCallFilter
{
    private readonly ConcurrentDictionary<string, bool> _failed = new();

    /// <summary>The kinds of calls that have failed.</summary>
    public IEnumerable<string> Failed => _failed.Keys.Order();

    /// <inheritdoc />
    public Task Invoke(IOutgoingGrainCallContext context)
    {
        if (context.InterfaceMethod.Name == nameof(IRoomEventGrain.SubscribeEvents) && _failed.TryAdd("subscribe", true))
        {
            throw new OrleansException("The room's silo is stopping.");
        }

        if (context.Request.GetArgumentCount() > 0 && context.Request.GetArgument(0) is ServerCommandRequest command
            && command.Name == read && _failed.TryAdd("read", true))
        {
            throw new TimeoutException("The room's silo did not answer.");
        }

        return context.Invoke();
    }
}
