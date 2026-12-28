namespace GrainWire.Internal;

/// <summary>
/// How many bytes of payloads wait in the subscriptions of a process, with a limit for all of them together. One that has
/// ended counts until its events are read or dropped. An event that goes to several subscriptions counts for each. Safe for concurrent use.
/// </summary>
/// <param name="limit">The most bytes that may wait.</param>
internal sealed class WaitingPayloads(long limit = WaitingPayloads.MaxBytes)
{
    /// <summary>The limit of a process.</summary>
    public const long MaxBytes = 64 * 1024 * 1024;

    private long _bytes;

    /// <summary>What waits now.</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>
    /// Counts a payload that is to wait, if it fits.
    /// </summary>
    /// <param name="bytes">Its size.</param>
    /// <returns>False when it does not fit; nothing is counted then.</returns>
    public bool TryTake(int bytes)
    {
        long current = Interlocked.Read(ref _bytes);
        while (bytes <= limit - current)
        {
            long seen = Interlocked.CompareExchange(ref _bytes, current + bytes, current);
            if (seen == current)
            {
                return true;
            }

            current = seen;
        }

        return false;
    }

    /// <summary>
    /// Gives back what waits no longer.
    /// </summary>
    /// <param name="bytes">How much of what was taken.</param>
    public void Return(int bytes) => Interlocked.Add(ref _bytes, -bytes);
}
