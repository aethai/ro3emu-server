using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class StatSheetShareTests
{
    [Fact]
    public void AShareWritesOnItselfAndLeavesTheMemoizedSheetAlone()
    {
        var memo = new StatSheet { [101] = 500, [2000] = 400 };
        var share = memo.Share();
        share[2000] = 120;
        share[2003] = 7;

        Assert.Equal(400, memo[2000]);
        Assert.Equal(0, memo[2003]);
        Assert.Equal(500, share[101]);
        Assert.Equal(120, share[2000]);
        Assert.Equal([101, 2000, 2003], share.Ids.Order());
        Assert.Equal(2, memo.Data.Count);
    }

    [Fact]
    public void AShareCopiesTheValuesOnlyWhenItsDictionaryIsAskedFor()
    {
        var memo = new StatSheet { [101] = 500, [2000] = 400 };
        var share = memo.Share();
        share[2000] = 120;

        var data = share.Data;
        data[101] = 1;
        share[102] = 9;

        Assert.Equal(new Dictionary<int, long> { [101] = 1, [2000] = 120, [102] = 9 }, data);
        Assert.Equal(500, memo[101]);
        Assert.Equal(0, memo[102]);
        Assert.Equal(1, share.Clone()[101]);
        var again = memo.Share();
        again[2000] = 5;
        Assert.Equal(5, again.Share()[2000]);
    }
}
