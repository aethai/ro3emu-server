using Microsoft.Extensions.ObjectPool;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The bag an exchange (CharacterInventoryService.ExchangeOwnedCoreAsync) stages its changes on. Copying all of it cost
/// every kill a copy of the whole bag, the largest allocation of a farming crowd with full bags. An exchange changes items only
/// by entry (a cost, a picked stack, a good stacked onto its kind), so only the items of those entries are copied and the
/// rest are the live items, which nothing in the exchange changes; an auto-decompose return, whose entry is known only
/// once it is planned, copies its stack first (<see cref="Own"/>). A caller's own staging (StageItems, StageAfterGoods)
/// or a life item use copies all.
/// </summary>
internal static class StagedBag
{
    // Only the few GUIDs referenced by plans can go missing. One GUID can occupy two
    // grids or appear in several plans, so remove all its references when it is absent.
    internal static bool PruneEquipmentPlans(DBEquipInfo plans, IReadOnlyList<InvItem> items)
    {
        var missing = new HashSet<long>();
        foreach (var plan in plans.EquipPlans.Values)
            foreach (var guid in plan.ItemsEquipGrid.Values) missing.Add(guid);
        if (missing.Count == 0) return false;
        foreach (var item in items)
            if (missing.Remove(item.Guid) && missing.Count == 0) return false;
        bool changed = false;
        foreach (var plan in plans.EquipPlans.Values)
            foreach (var grid in plan.ItemsEquipGrid.Where(p => missing.Contains(p.Value)).Select(p => p.Key).ToArray())
                changed |= plan.ItemsEquipGrid.Remove(grid);
        return changed;
    }

    // These indexes are only used by synchronous staging steps. A nested exchange gets
    // its own index, and neither a failed fill nor a failed publish can retain live items.
    private sealed class IndexPolicy<T> : PooledObjectPolicy<Dictionary<long, T>>
    {
        public override Dictionary<long, T> Create() => [];
        public override bool Return(Dictionary<long, T> obj)
        {
            if (obj.EnsureCapacity(0) > 2048) return false;
            obj.Clear();
            return true;
        }
    }

    internal readonly ref struct Index<T>
    {
        private readonly ObjectPool<Dictionary<long, T>> _pool;
        internal readonly Dictionary<long, T> Rows;

        internal Index(ObjectPool<Dictionary<long, T>> pool, IReadOnlyList<InvItem> items, Func<InvItem, T> select)
        {
            _pool = pool;
            Rows = pool.Get();
            try
            {
                Rows.EnsureCapacity(items.Count);
                foreach (var item in items) Rows.Add(item.Guid, select(item));
            }
            catch { pool.Return(Rows); throw; }
        }

        public void Dispose() => _pool.Return(Rows);
    }

    internal static Index<InvItem> ByGuid(GameData data, IReadOnlyList<InvItem> items) =>
        new(data.Derived("StagedBag.Items", static _ =>
            new DefaultObjectPool<Dictionary<long, InvItem>>(new IndexPolicy<InvItem>(), 16)), items, static item => item);

    internal static Index<int> Stacks(GameData data, IReadOnlyList<InvItem> items) =>
        new(data.Derived("StagedBag.Stacks", static _ =>
            new DefaultObjectPool<Dictionary<long, int>>(new IndexPolicy<int>(), 16)), items, static item => item.Stack);

    /// <summary>Publish in staging order, keeping surviving objects and the undo records for recovery.
    /// Only grants need a staged-to-live lookup (including grants merged into an existing stack).</summary>
    internal static void Publish(List<InvItem> items, List<InvItem> staged, List<InvItem> granted,
        List<(InvItem Live, InvItem Previous)> changes, GameData data)
    {
        using var surviving = ByGuid(data, items);
        var mapped = new Dictionary<InvItem, InvItem?>(granted.Count, ReferenceEqualityComparer.Instance);
        foreach (var grant in granted) mapped[grant] = null;
        items.Clear();
        foreach (var item in staged)
        {
            var live = surviving.Rows.GetValueOrDefault(item.Guid) ?? item;
            if (!InvItem.SamePersistedValue(live, item))
            {
                changes.Add((live, live.Clone()));
                live.CopyFrom(item);
            }
            if (mapped.ContainsKey(item)) mapped[item] = live;
            items.Add(live);
        }
        for (int i = 0; i < granted.Count; i++)
            granted[i] = mapped[granted[i]] ?? throw new KeyNotFoundException("Granted item missing from staged inventory.");
    }

    // A grant of EXP/currencies with no costs cannot edit an item or produce a decomposition
    // source. Keep a private list, but share existing positive-GUID rows as in StagedBag. The
    // transaction still captures and checks the same inventory and assigns new GUIDs only to copies.
    internal static List<InvItem> ForAward(CharacterService character, List<InvItem> items, AwardPlan plan,
        IReadOnlyList<(int Entry, int Count)>? costs)
    {
        bool virtualOnly = costs is not { Count: > 0 };
        foreach (var grant in plan.Grants)
            if (grant.Entry is not (CharacterService.BaseExpItem or CharacterService.JobExpItem) && !character.IsCurrency(grant.Entry)) { virtualOnly = false; break; }
        var staged = new List<InvItem>(items.Count);
        foreach (var item in items) staged.Add(virtualOnly && item.Guid > 0 ? item : item.Clone());
        return staged;
    }

    internal static List<InvItem> Copy(List<InvItem> items, ExchangeRequest request, List<(int Entry, long Count)> need,
        List<(InvItem Item, int Count)> picked, bool lifeUse)
    {
        if (request.StageItems != null || request.StageAfterGoods != null || lifeUse) return [.. items.Select(item => item.Clone())];
        var touched = TouchedEntries(request, need, picked);
        var staged = new List<InvItem>(items.Count);
        foreach (var item in items) staged.Add(touched.Contains(item.Entry) ? item.Clone() : item);
        return staged;
    }

    /// <summary>The staging's own copy of <paramref name="item"/>, put in place of a live item <paramref name="staged"/>
    /// shares with <paramref name="live"/>.</summary>
    internal static InvItem Own(List<InvItem> staged, InvItem[] live, InvItem item)
    {
        if (Array.IndexOf(live, item) < 0) return item; // a copy already, or new
        var copy = item.Clone();
        staged[staged.IndexOf(item)] = copy;
        return copy;
    }

    private static HashSet<int> TouchedEntries(ExchangeRequest request, List<(int Entry, long Count)> need,
        List<(InvItem Item, int Count)> picked)
    {
        var entries = new HashSet<int>();
        foreach (var (entry, _) in need) entries.Add(entry);
        foreach (var (item, _) in picked) entries.Add(item.Entry);
        if (request.ItemUpdate is { } update) entries.Add(update.Item.Entry);
        foreach (var (entry, _) in request.Goods) entries.Add(entry);
        foreach (var (entry, _, _) in request.BoundGoods ?? []) entries.Add(entry);
        foreach (var good in request.AttributedGoods ?? []) entries.Add(good.Entry);
        foreach (var (entry, _) in request.RewardSettlement?.AdditionalGoods ?? []) entries.Add(entry);
        return entries;
    }
}
