using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>The stall upkeep reads the saved tax data once per stall and week, not every second.</summary>
public sealed class StallTaxChecksTests
{
    [Fact]
    public void AStallIsDueUntilItIsCheckedAndThenOnlyInANewWeek()
    {
        var checks = new StallTaxChecks();
        Assert.True(checks.Due("a", 100));
        checks.Done("a", 100);
        for (int second = 0; second < 5; second++) Assert.False(checks.Due("a", 100));
        Assert.True(checks.Due("a", 200));
        checks.Done("a", 200);
        Assert.False(checks.Due("a", 200));
    }

    [Fact]
    public void CheckingOneStallLeavesTheOthersDue()
    {
        var checks = new StallTaxChecks();
        checks.Done("a", 100);
        Assert.True(checks.Due("b", 100));
        Assert.False(checks.Due("a", 100));
    }

    [Fact]
    public void RetainForgetsStallsThatAreNoLongerOpen()
    {
        var checks = new StallTaxChecks();
        checks.Done("a", 100);
        checks.Done("b", 100);
        checks.Retain(["b"]);
        Assert.Equal(1, checks.Count);
        Assert.True(checks.Due("a", 100));
        Assert.False(checks.Due("b", 100));
    }
}
