using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>The bag kept per item gives the client the increment a diff of the two whole bags gives.</summary>
public sealed class SyncedBagTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void EachSyncSendsWhatTheWholeBagDiffSends(int seed)
    {
        var random = new Random(seed);
        var views = new SyncedViews();
        var items = new Dictionary<long, (int Pack, ItemBaseInfo Info, long Sort)>();
        var capacity = new Dictionary<int, int> { [1] = 40, [2] = 30 };
        long nextGuid = 1;
        for (int i = 0; i < 40; i++) items[nextGuid] = (1 + i % 2, Item(nextGuid++, random), i);
        DBItemsInfo? sent = null;
        for (int sync = 1; sync <= 300; sync++)
        {
            Mutate(random, items, capacity, ref nextGuid);
            var now = Bag(items, capacity, random, sent);
            var expected = sent == null ? AutoSync.Full(now, sync) : AutoSync.Changes(sent, now, sync);
            var copy = now.Clone();
            if (sent != null && random.Next(40) == 0) // a resend (WorldCoreService.AssetsAsync): forgotten, then sent whole
            {
                Assert.True(views.Remove(CharacterService.ItemsSync));
                expected = AutoSync.Full(now, sync);
            }
            var actual = views.Advance(CharacterService.ItemsSync, now, sync);
            Assert.Equal(expected, actual);
            Assert.Equal(copy, now); // the bag it was given is left as it was
            Assert.Equal(now, views[CharacterService.ItemsSync]);
            sent = now.Clone();
        }
    }

    [Fact]
    public void ThePacksAndStoragePackTheClientHasAreKnownWithoutParsingTheBag()
    {
        var views = new SyncedViews();
        var bag = new DBItemsInfo();
        bag.PackInfo[3] = new DBPackInfo { PackCapacity = 10 };
        views[CharacterService.ItemsSync] = bag;
        Assert.Equal([3], views.Bag!.Packs);
        Assert.False(views.Bag.HasStoragePack);
        bag.StoragePack = new DBStoragePack();
        views.Advance(CharacterService.ItemsSync, bag, 2);
        Assert.True(views.Bag.HasStoragePack);
        Assert.True(views.Same(CharacterService.ItemsSync, bag));
        Assert.True(views.Remove(CharacterService.ItemsSync));
        Assert.Null(views.Bag);
        Assert.False(views.ContainsKey(CharacterService.ItemsSync));
    }

    private static ItemBaseInfo Item(long guid, Random random)
    {
        var item = new ItemBaseInfo { ItemGuid = guid, ItemEntry = random.Next(1000, 1010), Stack = random.Next(1, 5) };
        if (random.Next(3) == 0) item.ItemInfos[1] = new ItemAttrValue();
        return item;
    }

    private static void Mutate(Random random, Dictionary<long, (int Pack, ItemBaseInfo Info, long Sort)> items,
        Dictionary<int, int> capacity, ref long nextGuid)
    {
        for (int n = random.Next(0, 4); n > 0; n--)
        {
            var keys = items.Keys.ToArray();
            long guid = keys.Length == 0 ? 0 : keys[random.Next(keys.Length)];
            switch (random.Next(10))
            {
                case 0: items[nextGuid] = (random.Next(1, 5), Item(nextGuid++, random), random.Next(100)); break;
                case 1 when guid != 0: items.Remove(guid); break;
                case 2 when guid != 0: // a changed item is a new object (ItemInfoCache builds it again)
                    var changed = items[guid].Info.Clone();
                    changed.Stack++;
                    items[guid] = items[guid] with { Info = changed };
                    break;
                case 3 when guid != 0: items[guid] = items[guid] with { Sort = random.Next(100) }; break;
                case 4 when guid != 0: items[guid] = items[guid] with { Info = items[guid].Info.Clone() }; break; // equal, new object
                case 5 when guid != 0: items[guid] = items[guid] with { Pack = random.Next(1, 5) }; break;
                case 6: capacity[random.Next(1, 5)] = random.Next(10, 50); break;
                case 7: capacity.Remove(random.Next(1, 5)); break;
                case 8 when guid != 0: // a changed attribute of the item's own map
                    var attributed = items[guid].Info.Clone();
                    attributed.ItemInfos[random.Next(1, 3)] = new ItemAttrValue { LongVal = random.Next(3) };
                    items[guid] = items[guid] with { Info = attributed };
                    break;
                case 9 when guid != 0: items[guid] = items[guid] with { Sort = -1 }; break; // an item without a sort entry
                default: break;
            }
        }
    }

    /// <summary>The bag as BuildItems makes it: every pack with items or a capacity, plus the client's packs kept.</summary>
    private static DBItemsInfo Bag(Dictionary<long, (int Pack, ItemBaseInfo Info, long Sort)> items, Dictionary<int, int> capacity,
        Random random, DBItemsInfo? sent)
    {
        var bag = new DBItemsInfo { CurrentArrowID = random.Next(3) };
        bag.Currency[1] = random.Next(2) * 100;
        if (random.Next(4) == 0) bag.StoragePack = new DBStoragePack();
        if (random.Next(2) == 0) bag.GuidToNew[items.Keys.FirstOrDefault()] = true;
        var packs = items.Values.Select(i => i.Pack).Concat(capacity.Keys).ToHashSet();
        if (sent != null && random.Next(5) != 0) packs.UnionWith(sent.PackInfo.Keys); // now and then a pack goes
        foreach (int pack in packs.Order())
        {
            var info = new DBPackInfo { PackCapacity = capacity.GetValueOrDefault(pack) };
            foreach (var (guid, item) in items.Where(i => i.Value.Pack == pack))
            {
                info.Items[guid] = item.Info;
                if (item.Sort >= 0) info.SortedIndex[guid] = item.Sort;
            }
            bag.PackInfo[pack] = info;
        }
        return bag;
    }
}
