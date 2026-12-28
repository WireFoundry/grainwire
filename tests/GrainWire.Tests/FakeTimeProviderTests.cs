using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>The clock of the other tests, where a fault in it would hide a fault in the code under test.</summary>
public class FakeTimeProviderTests
{
    [Fact]
    public void A_timer_that_is_armed_for_the_same_moment_again_and_again_fails_the_test_and_does_not_hang_it()
    {
        FakeTimeProvider clock = new();
        ITimer? timer = null;
        timer = clock.CreateTimer(_ => timer!.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() => clock.Advance(TimeSpan.FromSeconds(2)));

        Assert.Contains(nameof(FakeTimeProviderTests), failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_timer_that_is_armed_for_a_later_moment_each_time_fires_as_often_as_it_is_due()
    {
        FakeTimeProvider clock = new();
        int fired = 0;
        ITimer? timer = null;
        timer = clock.CreateTimer(_ =>
        {
            fired++;
            timer!.Change(TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
        }, null, TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(20));

        Assert.Equal(20_000, fired);
    }
}
