using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>CombatService regenerates each role once per AutoRecoverInterval in its own phase slot.</summary>
public sealed class CombatRegenPhaseTests
{
    private static readonly long Slots = CombatService.RegenIntervalMs / GameLoop.TickInterval.Milliseconds;
    private const long Phase = 7;
    private static long RoleId => Slots * 1000 + Phase;

    private static bool Due(long slot, ref long served) => CombatService.RegenDue(RoleId, slot, ref served);

    [Fact]
    public void ARoleFirstSeenWaitsForItsPhaseThenRegeneratesOncePerCycle()
    {
        long served = long.MinValue;
        Assert.False(Due(10 * Slots, ref served));
        Assert.False(Due(10 * Slots + Phase - 1, ref served));
        Assert.True(Due(10 * Slots + Phase, ref served));
        Assert.False(Due(10 * Slots + Phase, ref served)); // the same slot twice
        Assert.False(Due(11 * Slots + Phase - 1, ref served));
        Assert.True(Due(11 * Slots + Phase, ref served));
    }

    [Fact]
    public void ARoleFirstSeenOnItsPhaseSlotRegeneratesAtOnce()
    {
        long served = long.MinValue;
        Assert.True(Due(10 * Slots + Phase, ref served));
    }

    [Fact]
    public void ALateTickServesTheSkippedPhaseOnce()
    {
        long served = 10 * Slots + Phase;
        Assert.True(Due(13 * Slots + 50, ref served)); // three cycles late: one regeneration, not three
        Assert.False(Due(13 * Slots + 51, ref served));
        Assert.True(Due(14 * Slots + Phase, ref served));
    }

    [Fact]
    public void AMoveToALoopWhoseClockIsBehindDoesNotRegenerateTwice()
    {
        long served = long.MinValue;
        Assert.True(Due(10 * Slots + Phase, ref served)); // served on a loop a slot ahead
        Assert.False(Due(10 * Slots + Phase - 1, ref served)); // the new loop is a slot behind
        Assert.False(Due(10 * Slots + Phase, ref served));
        Assert.True(Due(11 * Slots + Phase, ref served));
    }

    [Fact]
    public void AMoveToALoopWhoseClockIsAheadDoesNotSkipACycle()
    {
        long served = 10 * Slots + Phase;
        Assert.False(Due(11 * Slots + Phase - 1, ref served)); // the old loop, one slot before the phase
        Assert.True(Due(11 * Slots + Phase + 1, ref served)); // the new loop already past it
    }
}
