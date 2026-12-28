namespace GrainWire.Tests.Support;

/// <summary>Waiting in tests, always for a bounded time.</summary>
public static class Polling
{
    /// <summary>Waits until <paramref name="condition"/> holds; fails the test after 15 seconds.</summary>
    public static async Task Until(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for: " + what);
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Makes a call to the cluster again until it is answered: while the cluster has not noticed yet that a silo is gone, a
    /// call to it fails, or is lost without an answer. The test fails after 15 seconds.
    /// </summary>
    /// <param name="call">The call. It must do no harm twice. Its token is canceled when it is given up.</param>
    /// <returns>What the call returns.</returns>
    public static async Task<T> Patiently<T>(Func<CancellationToken, Task<T>> call)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            using CancellationTokenSource attempt = new(TimeSpan.FromSeconds(2));
            try
            {
                return await call(attempt.Token).WaitAsync(attempt.Token);
            }
            catch (Exception ex) when (DateTime.UtcNow < deadline && ex is OrleansException or OperationCanceledException or TimeoutException)
            {
                await Task.Delay(50);
            }
        }
    }
}
