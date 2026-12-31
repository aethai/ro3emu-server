using Ro3Emu.Server.Diagnostics;

namespace Ro3Emu.Tests;

public sealed class HighResolutionWaiterTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(9_999, 1)]
    [InlineData(10_000, 1)]
    [InlineData(10_001, 2)]
    [InlineData(499_999, 50)]
    [InlineData(500_000, 50)]
    public void FallbackRoundsUpOnlyTheFractionalMillisecond(long ticks, int expected) =>
        Assert.Equal(expected, HighResolutionWaiter.FallbackMilliseconds(TimeSpan.FromTicks(ticks)));

    [Fact]
    public void ExpiredDeadlinePreservesQueuedSignalForTheNextWait()
    {
        using var work = new AutoResetEvent(true);
        using var waiter = new HighResolutionWaiter(work);
        waiter.Wait(TimeSpan.Zero);
        waiter.Wait(TimeSpan.FromTicks(-1));
        Assert.True(work.WaitOne(0));
        work.Set();
        waiter.Wait(TimeSpan.FromSeconds(1));
        Assert.False(work.WaitOne(0));
    }
}
