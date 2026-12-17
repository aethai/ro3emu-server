using Google.Protobuf;
using Romsg;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The bag (5009) the client was last sent, kept per item: for each pack every item's ItemBaseInfo (the object
/// ItemInfoCache hands out while the item is unchanged) and sort index, and the rest of DBItemsInfo serialized with
/// its packs emptied. A sync compares the new bag with it item by item and diffs only what changed, so it neither parses
/// a whole copy of the old bag nor walks two whole bags (17.12: with 300 farming players of 500 items, parsing the
/// serialized last bag for every sync was the largest single source of allocation). The map is changed in place, so a
/// sync leaves no new graph behind either. The increment equals what AutoSync.Changes gives for the two whole bags
/// (SyncedBagTests).
/// </summary>
internal sealed class SyncedBag
{
    private readonly Dictionary<int, SentPack> _packs = [];
    private byte[] _rest = [];

    private sealed class SentPack
    {
        internal readonly Dictionary<long, ItemBaseInfo> Items = [];
        internal readonly Dictionary<long, long> Sort = [];
    }

    /// <summary>The packs the client has.</summary>
    internal IReadOnlyCollection<int> Packs => _packs.Keys;

    /// <summary>Whether the client was sent a storagePack (socketed cards).</summary>
    internal bool HasStoragePack { get; private set; }

    internal static SyncedBag Of(DBItemsInfo sent)
    {
        var bag = new SyncedBag();
        foreach (var (id, pack) in sent.PackInfo) bag._packs[id] = Copy(pack);
        bag.StoreRest(sent, Rest(sent));
        return bag;
    }

    /// <summary>The whole bag as sent (a new object).</summary>
    internal DBItemsInfo ToMessage()
    {
        var info = DBItemsInfo.Parser.ParseFrom(_rest);
        foreach (var (id, sent) in _packs)
        {
            var pack = info.PackInfo[id];
            foreach (var (guid, item) in sent.Items) pack.Items[guid] = item;
            foreach (var (guid, sort) in sent.Sort) pack.SortedIndex[guid] = sort;
        }
        return info;
    }

    /// <summary>The increment from the bag the client has to <paramref name="now"/> (null when nothing changed), which
    /// becomes the bag the client has. <paramref name="now"/> is left as it was.</summary>
    internal IMessage? Advance(DBItemsInfo now, long version)
    {
        var before = DBItemsInfo.Parser.ParseFrom(_rest);
        var whole = new List<KeyValuePair<int, DBPackInfo>>(now.PackInfo);
        now.PackInfo.Clear();
        try
        {
            foreach (var (id, pack) in whole) now.PackInfo[id] = Changed(id, pack, before);
            var increment = AutoSync.Changes(before, now, version);
            now.PackInfo.Clear();
            foreach (var (id, pack) in whole) now.PackInfo[id] = pack;
            byte[] rest = Rest(now); // before the packs change, so a failure leaves the bag the client has as it was
            foreach (var (id, pack) in whole) Apply(id, pack);
            if (_packs.Count != whole.Count) RemoveGone(whole); // every pack of now is kept: more means some are gone
            StoreRest(now, rest);
            return increment;
        }
        finally
        {
            now.PackInfo.Clear();
            foreach (var (id, pack) in whole) now.PackInfo[id] = pack;
        }
    }

    private void RemoveGone(List<KeyValuePair<int, DBPackInfo>> now)
    {
        foreach (int gone in _packs.Keys.Where(id => now.TrueForAll(p => p.Key != id)).ToArray()) _packs.Remove(gone);
    }

    /// <summary>The pack as the diff should see it: a pack the client lacks whole; else its scalars and the items and
    /// sort entries that differ from what the client has, with the client's values of those (and of the removed ones)
    /// put into <paramref name="before"/>'s copy of the pack.</summary>
    private DBPackInfo Changed(int id, DBPackInfo pack, DBItemsInfo before)
    {
        if (!_packs.TryGetValue(id, out var sent) || !before.PackInfo.TryGetValue(id, out var old)) return pack;
        var changed = new DBPackInfo { PackCapacity = pack.PackCapacity };
        foreach (var (guid, item) in pack.Items)
        {
            if (sent.Items.TryGetValue(guid, out var had) && had.Equals(item)) continue;
            changed.Items[guid] = item;
            if (had != null) old.Items[guid] = had;
        }
        foreach (var (guid, sort) in pack.SortedIndex)
        {
            if (sent.Sort.TryGetValue(guid, out long had) && had == sort) continue;
            changed.SortedIndex[guid] = sort;
            if (sent.Sort.ContainsKey(guid)) old.SortedIndex[guid] = had;
        }
        foreach (var (guid, had) in sent.Items)
            if (!pack.Items.ContainsKey(guid)) old.Items[guid] = had;
        foreach (var (guid, had) in sent.Sort)
            if (!pack.SortedIndex.ContainsKey(guid)) old.SortedIndex[guid] = had;
        return changed;
    }

    private void Apply(int id, DBPackInfo pack)
    {
        if (!_packs.TryGetValue(id, out var sent))
        {
            _packs[id] = Copy(pack);
            return;
        }
        Mirror(sent.Items, pack.Items);
        Mirror(sent.Sort, pack.SortedIndex);
    }

    /// <summary>Makes <paramref name="sent"/> hold <paramref name="now"/>'s entries. An equal item is taken too: the item
    /// cache hands out the new object from then on, and the next diff finds it by reference instead of comparing it.</summary>
    private static void Mirror<TValue>(Dictionary<long, TValue> sent, IDictionary<long, TValue> now)
    {
        foreach (var (guid, value) in now) sent[guid] = value;
        if (sent.Count != now.Count) // sent holds every entry of now: more means some are gone
            foreach (long gone in sent.Keys.Where(guid => !now.ContainsKey(guid)).ToArray()) sent.Remove(gone);
    }

    private static SentPack Copy(DBPackInfo pack)
    {
        var sent = new SentPack();
        foreach (var (guid, item) in pack.Items) sent.Items[guid] = item;
        foreach (var (guid, sort) in pack.SortedIndex) sent.Sort[guid] = sort;
        return sent;
    }

    /// <summary>Everything but the packs' items and sort entries, serialized: a later change of an object the bag was
    /// built from (a profile preference) is not what the client got.</summary>
    private void StoreRest(DBItemsInfo info, byte[] rest)
    {
        HasStoragePack = info.StoragePack != null;
        _rest = rest;
    }

    private static byte[] Rest(DBItemsInfo info)
    {
        var packs = new List<KeyValuePair<int, DBPackInfo>>(info.PackInfo);
        info.PackInfo.Clear();
        try
        {
            foreach (var (id, pack) in packs) info.PackInfo[id] = new DBPackInfo { PackCapacity = pack.PackCapacity };
            return info.ToByteArray();
        }
        finally
        {
            info.PackInfo.Clear();
            foreach (var (id, pack) in packs) info.PackInfo[id] = pack;
        }
    }
}
