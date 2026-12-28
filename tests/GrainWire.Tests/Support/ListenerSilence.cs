using GrainWire.Internal;

namespace GrainWire.Tests.Support;

/// <summary>
/// Keeps back what the rooms of a silo tell listening processes, from when the test says so: as when the silo dies before
/// it can tell them, or the message is lost. Registered as an <see cref="IOutgoingGrainCallFilter"/> of the silo.
/// </summary>
internal sealed class ListenerSilence : IOutgoingGrainCallFilter
{
    private int _kept;

    /// <summary>Whether the silo is silent.</summary>
    public volatile bool Fallen;

    /// <summary>How many calls were kept back.</summary>
    public int Kept => Volatile.Read(ref _kept);

    /// <inheritdoc />
    public Task Invoke(IOutgoingGrainCallContext context)
    {
        if (!Fallen || context.InterfaceMethod.DeclaringType != typeof(IRoomEventObserver))
        {
            return context.Invoke();
        }

        Interlocked.Increment(ref _kept);
        return Task.CompletedTask;
    }
}
