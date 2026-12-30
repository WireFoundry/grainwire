namespace NightjarSample.Server.Heist;

/// <summary>
/// How many heists the server takes at once. A heist costs memory and time whoever made it, and it outlives its players
/// by the grace period, so a limit on connections alone does not bound them. It counts the heists of this process, which
/// are all there are: the sample runs as one server.
/// </summary>
public sealed class HeistPlaces(int limit)
{
    private int _taken;

    /// <summary>Takes a place for a new heist. False when there is none left, and then nothing has changed.</summary>
    public bool TryTake()
    {
        if (Interlocked.Increment(ref _taken) <= limit)
        {
            return true;
        }

        Interlocked.Decrement(ref _taken);
        return false;
    }

    /// <summary>Gives back a place that <see cref="TryTake"/> gave.</summary>
    public void Leave() => Interlocked.Decrement(ref _taken);
}
