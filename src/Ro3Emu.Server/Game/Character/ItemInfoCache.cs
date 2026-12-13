using Romsg;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game;

/// <summary>
/// A session's built bag entries: 5009 is rebuilt whole after every bag change (each pickup), but an entry is built again
/// only when its item's persisted value changed. The entries are shared with the last sent snapshot, which is only read
/// (diffed), so an unchanged item costs one comparison and no allocation.
/// </summary>
internal sealed class ItemInfoCache
{
    private static readonly SessionSlot<ItemInfoCache> Slot = new();
    private readonly Dictionary<long, (InvItem Seen, ItemBaseInfo Info)> _byGuid = [];
    private int _season;

    /// <summary>The session's cache, emptied when the season (which an entry may carry) changed.</summary>
    internal static ItemInfoCache Of(GameSession session, int season)
    {
        if (session.GetSlot(Slot) is not { } cache) session.SetSlot(Slot, cache = new ItemInfoCache { _season = season });
        if (cache._season != season) { cache._byGuid.Clear(); cache._season = season; }
        return cache;
    }

    internal ItemBaseInfo Get(InvItem item, Func<InvItem, ItemBaseInfo> build)
    {
        if (item.Guid == 0) return build(item);
        if (_byGuid.TryGetValue(item.Guid, out var hit) && InvItem.SamePersistedValue(hit.Seen, item)) return hit.Info;
        var info = build(item);
        _byGuid[item.Guid] = (item.Clone(), info);
        return info;
    }

    /// <summary>Drops the entries of items no longer in <paramref name="items"/> once they outnumber them.</summary>
    internal static void Prune(GameSession session, IReadOnlyCollection<InvItem> items)
    {
        if (session.GetSlot(Slot) is not { } cache || cache._byGuid.Count <= items.Count + 64) return;
        var live = items.Select(i => i.Guid).ToHashSet();
        foreach (long guid in cache._byGuid.Keys.Where(g => !live.Contains(g)).ToArray()) cache._byGuid.Remove(guid);
    }
}
