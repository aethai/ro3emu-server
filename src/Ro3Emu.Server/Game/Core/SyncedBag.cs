using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The bag (5009) the client was last sent. Keep each item's snapshot separately so that changing
/// one slot does not decode a whole bag. Ordinary snapshots can omit sort entries. A server
/// projection supplies the complete sort map or proves the existing one still matches exactly.
/// </summary>
internal sealed class SyncedBag
{
    private readonly Dictionary<int, SentPack> _packs = [];
    private byte[] _rest = [];

    private sealed class SentPack
    {
        internal readonly Dictionary<long, ItemInfoCache.Entry> Items = [];
        internal readonly Dictionary<long, long> Sort = [];
    }

    /// <summary>The packs the client has.</summary>
    internal IReadOnlyCollection<int> Packs => _packs.Keys;

    /// <summary>Whether the client was sent a storagePack (socketed cards).</summary>
    internal bool HasStoragePack { get; private set; }

    internal bool Matches(InvItem item, int season) =>
        _packs.TryGetValue(item.Pack, out var pack) && pack.Items.TryGetValue(item.Guid, out var previous)
        && pack.Sort.TryGetValue(item.Guid, out long sort) && sort == item.Sort && previous.Matches(item, season);

    // Compare the full sequence. Counts alone miss a replacement or a duplicate. Different
    // enumeration order is safe too: it simply takes the ordinary complete-index path.
    internal bool SameLayout(int id, IEnumerable<InvItem> items)
    {
        if (!_packs.TryGetValue(id, out var pack) || pack.Sort.Count != pack.Items.Count) return false;
        using var sorted = pack.Sort.GetEnumerator();
        foreach (var item in items)
            if (item.Pack != id || !sorted.MoveNext() || sorted.Current.Key != item.Guid ||
                sorted.Current.Value != item.Sort || !pack.Items.ContainsKey(item.Guid)) return false;
        return !sorted.MoveNext();
    }

    internal static SyncedBag Of(DBItemsInfo sent, ItemInfoCache? projection = null)
    {
        var bag = new SyncedBag();
        foreach (var (id, pack) in sent.PackInfo) bag.Apply(id, pack, projection);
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
            foreach (var (guid, item) in sent.Items) pack.Items[guid] = item.Read(guid);
            foreach (var (guid, sort) in sent.Sort) pack.SortedIndex[guid] = sort;
        }
        return info;
    }

    /// <summary>The increment from the bag the client has to <paramref name="now"/> (null when nothing changed), which
    /// becomes the bag the client has. <paramref name="now"/> is left as it was.</summary>
    internal IMessage? Advance(DBItemsInfo now, long version, ItemInfoCache? projection = null)
    {
        var before = DBItemsInfo.Parser.ParseFrom(_rest);
        var whole = new List<KeyValuePair<int, DBPackInfo>>(now.PackInfo);
        now.PackInfo.Clear();
        try
        {
            foreach (var (id, pack) in whole) now.PackInfo[id] = Changed(id, pack, before, projection);
            var increment = AutoSync.Changes(before, now, version);
            now.PackInfo.Clear();
            foreach (var (id, pack) in whole) now.PackInfo[id] = pack;
            byte[] rest = Rest(now); // before the packs change, so a failure leaves the bag the client has as it was
            foreach (var (id, pack) in whole) Apply(id, pack, projection);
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
    private DBPackInfo Changed(int id, DBPackInfo pack, DBItemsInfo before, ItemInfoCache? projection)
    {
        if (!_packs.TryGetValue(id, out var sent) || !before.PackInfo.TryGetValue(id, out var old)) return pack;
        var changed = new DBPackInfo { PackCapacity = pack.PackCapacity };
        foreach (var (guid, item) in pack.Items)
        {
            var had = sent.Items.TryGetValue(guid, out var entry) ? entry.Read(guid) : null;
            if (item.Equals(had)) continue;
            changed.Items[guid] = item;
            if (had != null) old.Items[guid] = had;
        }
        if (projection?.ReusesLayout(id) == true) return changed;
        foreach (var (guid, sort) in pack.SortedIndex)
        {
            if (sent.Sort.TryGetValue(guid, out long had) && had == sort) continue;
            changed.SortedIndex[guid] = sort;
            if (sent.Sort.ContainsKey(guid)) old.SortedIndex[guid] = had;
        }
        foreach (var (guid, had) in sent.Items)
            if (!Present(pack, guid, projection != null)) old.Items[guid] = had.Read(guid);
        foreach (var (guid, had) in sent.Sort)
            if (!pack.SortedIndex.ContainsKey(guid)) old.SortedIndex[guid] = had;
        return changed;
    }

    private static bool Present(DBPackInfo pack, long guid, bool projected) =>
        projected ? pack.SortedIndex.ContainsKey(guid) : pack.Items.ContainsKey(guid);

    private void Apply(int id, DBPackInfo pack, ItemInfoCache? projection)
    {
        if (!_packs.TryGetValue(id, out var sent))
        {
            _packs[id] = sent = new SentPack();
            sent.Items.EnsureCapacity(pack.Items.Count);
            sent.Sort.EnsureCapacity(pack.SortedIndex.Count);
        }
        foreach (var (guid, item) in pack.Items)
            sent.Items[guid] = projection?.Freeze(id, guid, item) ?? new ItemInfoCache.Entry(item.ToByteArray(), null, 0);
        if (projection?.ReusesLayout(id) == true) return;
        if (sent.Items.Count != (projection == null ? pack.Items.Count : pack.SortedIndex.Count))
            foreach (long gone in sent.Items.Keys.Where(g => !Present(pack, g, projection != null)).ToArray()) sent.Items.Remove(gone);
        foreach (var (guid, sort) in pack.SortedIndex) sent.Sort[guid] = sort;
        if (sent.Sort.Count != pack.SortedIndex.Count)
            foreach (long gone in sent.Sort.Keys.Where(g => !pack.SortedIndex.ContainsKey(g)).ToArray()) sent.Sort.Remove(gone);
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
