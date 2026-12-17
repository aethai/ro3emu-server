using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>The last-sent AUTO_SYNC datasets: the large ones kept serialized, the rest as objects.</summary>
public sealed class SyncedViewsTests
{
    [Fact]
    public void APackedDatasetIsKeptAsBytesAndReadBackEqual()
    {
        var views = new SyncedViews();
        var sent = new DBParagonLevel { Lv = 3, Exp = 40 };
        sent.ActiveGroup[1] = 2;
        views[ParagonService.Sync] = sent;
        sent.Lv = 9; // a later change of the sent object is not what the client got
        var read = Assert.IsType<DBParagonLevel>(views.GetValueOrDefault(ParagonService.Sync));
        Assert.Equal(3, read.Lv);
        Assert.Equal(2, read.ActiveGroup[1]);
        Assert.Same(read, views[ParagonService.Sync]); // parsed once for the reads of one sync
        Assert.True(views.Same(ParagonService.Sync, read));
        Assert.False(views.Same(ParagonService.Sync, sent));
    }

    [Fact]
    public void WritingOrRemovingADatasetDropsItsParsedCopy()
    {
        var views = new SyncedViews();
        views[ParagonService.Sync] = new DBParagonLevel { Lv = 1 };
        var first = views[ParagonService.Sync];
        views[ParagonService.Sync] = new DBParagonLevel { Lv = 2 };
        Assert.Equal(2, ((DBParagonLevel)views[ParagonService.Sync]).Lv);
        Assert.NotSame(first, views[ParagonService.Sync]);
        Assert.True(views.Remove(ParagonService.Sync));
        Assert.False(views.ContainsKey(ParagonService.Sync));
        Assert.Null(views.GetValueOrDefault(ParagonService.Sync));
        Assert.False(views.Remove(ParagonService.Sync));
    }

    [Fact]
    public void AnOrdinaryDatasetIsKeptAsTheObjectSent()
    {
        var views = new SyncedViews();
        var info = new FunctionOpenInfo();
        views[FunctionService.FunctionOpenSync] = info;
        Assert.Same(info, views[FunctionService.FunctionOpenSync]);
        Assert.True(views.TryGetValue(FunctionService.FunctionOpenSync, out var read) && read == info);
        views.Clear();
        Assert.False(views.ContainsKey(FunctionService.FunctionOpenSync));
    }
}
