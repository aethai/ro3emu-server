using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class ProjectedBagTests
{
    private static ItemBaseInfo Wire(InvItem source, int season)
    {
        var item = new ItemBaseInfo { ItemGuid = source.Guid, ItemEntry = source.Entry, Stack = source.Stack, Season = season };
        if (source.Attrs != null)
            foreach (var (id, value) in source.Attrs) item.ItemInfos[id] = new ItemAttrValue { LongVal = value };
        return item;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PartialPacksMatchWholeSnapshotsEvenWithInPlaceMutationsAndResends(bool compact)
    {
        var views = new SyncedViews();
        var a = new InvItem { Guid = 9, Pack = 1, Sort = 5, Entry = 100, Stack = 4, Attrs = new() { [1] = 3 } };
        var b = new InvItem { Guid = 7, Pack = 1, Sort = 3, Entry = 66, Stack = 1 };
        List<InvItem> live = [a, b];
        int season = 1;
        long version = 0;
        DBItemsInfo? last = null;
        void Sync(int rebuilt)
        {
            var next = new DBItemsInfo();
            var projected = new DBItemsInfo();
            var cache = new ItemInfoCache(views.Bag, season, compact ? Wire : null);
            foreach (int id in new[] { 1, 2 })
            {
                next.PackInfo[id] = new DBPackInfo { PackCapacity = 80 };
                projected.PackInfo[id] = new DBPackInfo { PackCapacity = 80 };
                cache.CheckLayout(id, live.Where(i => i.Pack == id));
            }
            foreach (var item in live)
            {
                var pack = projected.PackInfo[item.Pack];
                next.PackInfo[item.Pack].Items[item.Guid] = Wire(item, season);
                if (cache.NeedsInfo(item)) pack.Items[item.Guid] = Wire(item, season);
                next.PackInfo[item.Pack].SortedIndex[item.Guid] = item.Sort;
                if (!cache.ReusesLayout(item.Pack)) pack.SortedIndex[item.Guid] = item.Sort;
            }
            if (version == 1) Assert.True(cache.ReusesLayout(1));
            Assert.Equal(rebuilt, projected.PackInfo.Values.Sum(p => p.Items.Count));
            ++version;
            var expected = last == null ? AutoSync.Full(next, version) : AutoSync.Changes(last, next, version);
            Assert.Equal(expected?.ToByteArray(), views.AdvanceItems(projected, cache, version)?.ToByteArray());
            Assert.Equal(next, views[CharacterService.ItemsSync]);
            last = next;
        }
        Sync(2);
        Sync(0);
        a.Attrs![1] = 0;
        a.Stack++;
        Sync(1);
        live.Reverse();
        Sync(0);
        live.Reverse();
        a.Sort = 0;
        Sync(1);
        a.Pack = 2;
        Sync(1);
        live.Remove(b);
        Sync(0);
        live.Add(b);
        Sync(1);
        season++;
        Sync(2);
        Sync(0);
        views.Remove(CharacterService.ItemsSync);
        last = null;
        Sync(2);
        live.Clear();
        Sync(0);
    }

    [Fact]
    public void FrozenValuesPreserveOrderAndSeasonAndDetectEveryScalarChange()
    {
        var item = new InvItem
        {
            Guid = 4, Pack = 2, Entry = 100, Stack = 1, BindType = 3, BindExpire = 123, IsLocked = true,
            Attrs = new() { [72] = 5, [3] = 9, [8] = 0 },
        };
        var cache = new ItemInfoCache(null, 7, Wire);
        Assert.True(cache.NeedsInfo(item));
        var info = Wire(item, 7);
        var expected = info.ToByteArray();
        var entry = cache.Freeze(2, 4, info);
        Assert.True(entry.Matches(item, 7));
        Assert.False(entry.Matches(item, 8));
        void Change(Action<InvItem> edit)
        {
            var copy = item.Clone();
            edit(copy);
            Assert.False(entry.Matches(copy, 7));
        }
        Change(i => i.Stack++);
        Change(i => i.Entry++);
        Change(i => i.Grid++);
        Change(i => i.BindType++);
        Change(i => i.BindExpire++);
        Change(i => i.IsLocked = false);
        Change(i => i.StringAttrs = new() { [1] = "new" });
        Change(i => i.Attrs!.Remove(8));
        item.Attrs![72] = 0;
        info.ItemInfos.Clear();
        Assert.False(entry.Matches(item, 7));
        entry.Read(4).ItemInfos.Clear();
        Assert.Equal(expected, entry.Read(4).ToByteArray());
    }

    [Fact]
    public void RichItemsKeepExactWireDataInsteadOfReprojecting()
    {
        var item = new InvItem { Guid = 3, Pack = 1, StringAttrs = new() { [8] = "abc" } };
        var cache = new ItemInfoCache(null, 2, (_, _) => throw new InvalidOperationException());
        Assert.True(cache.NeedsInfo(item));
        var info = Wire(item, 2);
        info.ItemInfos[8] = new ItemAttrValue { StrVal = "abc" };
        var expected = info.ToByteArray();
        var entry = cache.Freeze(1, 3, info);
        item.StringAttrs[8] = "changed";
        info.ItemInfos.Clear();
        Assert.False(entry.Matches(item, 2));
        Assert.Equal(expected, entry.Read(3).ToByteArray());
    }

    [Fact]
    public void DiscardedProjectionsDoNotAdvanceTheCacheOrMaskFutureChanges()
    {
        var views = new SyncedViews();
        var item = new InvItem { Guid = 123, Pack = 2, Stack = 1 };
        var cache = new ItemInfoCache(null, 3);
        Assert.True(cache.NeedsInfo(item));
        var pack = new DBPackInfo();
        pack.Items[123] = Wire(item, 3);
        pack.SortedIndex[123] = 0;
        var bag = new DBItemsInfo();
        bag.PackInfo[2] = pack;
        views.AdvanceItems(bag, cache, 1);
        item.Stack++;
        pack.Items[123].Stack++;
        var pending = new ItemInfoCache(views.Bag, 3);
        Assert.True(pending.NeedsInfo(item));
        Assert.True(new ItemInfoCache(views.Bag, 3).NeedsInfo(item));
        Assert.Equal(1, Assert.IsType<DBItemsInfo>(views[CharacterService.ItemsSync]).PackInfo[2].Items[123].Stack);
        views.Remove(CharacterService.ItemsSync);
        Assert.Throws<InvalidOperationException>(() => views.AdvanceItems(bag, pending, 2));
    }
}
