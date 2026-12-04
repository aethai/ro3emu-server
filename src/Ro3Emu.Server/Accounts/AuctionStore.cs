using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts.Persistence;
using Romsg;

namespace Ro3Emu.Server.Accounts;

/// <summary>Server-owned auction rows and idempotent dungeon clear journal (MG_Auction.proto).</summary>
public sealed class AuctionStore(AccountStore accounts)
{
    private readonly AccountStore _accounts = accounts;

    public sealed class Item
    {
        public long Id { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        internal byte[]? OriginalBytes { get; set; }
        internal OwnerRevisionValue? SourceRevision { get; set; }
        public string SourceKey { get; set; } = "";
        public AuctionType Type { get; set; }
        public int SrcType { get; set; }
        public long GuildId { get; set; }
        public int Entry { get; set; }
        public int Bind { get; set; }
        public long Start { get; set; }
        public long End { get; set; }
        public AuctionState State { get; set; } = AuctionState.Bidding;
        public long Owner { get; set; }
        public int Price { get; set; }
        public int Reserve { get; set; }
        public int Currency { get; set; } = 1;
        public int Raise { get; set; }
        public int FixedPrice { get; set; }
        public int MaxPrice { get; set; }
        public int TypeAttr { get; set; }
        public long LastBid { get; set; }
        public long Revision { get; set; }
        public bool Auto { get; set; }
        public bool AutoPaused { get; set; }
        public long RunId { get; set; }
        public List<long> Eligible { get; set; } = [];
        public List<long> GiveUp { get; set; } = [];
        public List<long> Joined { get; set; } = [];
        public long Winner { get; set; }
        public bool RandomAward { get; set; }
        // Durable terminal routing obligation: escrow and lot remain intact for operator reconciliation.
        public string SettlementRecoveryReason { get; set; } = "";
    }

    public sealed class Run
    {
        internal OwnerRevisionValue? SourceRevision { get; set; }
        public long Id { get; set; }
        public long GuildId { get; set; }
        public int SrcType { get; set; }
        public int PlayBook { get; set; }
        public Dictionary<int, long> TierGroups { get; set; } = [];
        public List<long> Eligible { get; set; } = [];
        public bool Finalized { get; set; }
        public bool Ready { get; set; }
    }

    /// <summary>Every lot ever minted. Not for the game loop's recurring work: it grows with the server's age.</summary>
    internal IReadOnlyList<Item> Items()
        => _accounts.ReadSync<List<Item>>(new AuctionReadPlan(AuctionReadKind.All));

    /// <summary>Every lot not settled yet: what the sweep, the market and the prebuys work on.
    /// Shared instances for reading only: never mutate or save them (read the lot again with <see cref="Get"/> for that).</summary>
    public IReadOnlyList<Item> OpenItems()
    {
        long generation = _accounts.Caches.Current(WrittenCache.Auction);
        lock (_cacheLock)
            if (_open is { } hit && hit.Generation == generation) return hit.Items;
        var items = _accounts.ReadSync<List<Item>>(new AuctionReadPlan(AuctionReadKind.Open));
        lock (_cacheLock)
            if (_accounts.Caches.Current(WrittenCache.Auction) == generation) _open = (generation, items);
        return items;
    }

    /// <summary>Async variant of <see cref="OpenItems"/>: serves from cache without blocking the loop on miss.</summary>
    internal async Task<IReadOnlyList<Item>> OpenItemsAsync()
    {
        long generation = _accounts.Caches.Current(WrittenCache.Auction);
        lock (_cacheLock)
            if (_open is { } hit && hit.Generation == generation) return hit.Items;
        var items = await _accounts.ReadAsync<List<Item>>(new AuctionReadPlan(AuctionReadKind.Open));
        lock (_cacheLock)
            if (_accounts.Caches.Current(WrittenCache.Auction) == generation) _open = (generation, items);
        return items;
    }

    /// <summary>Every lot of one auction type, settled ones included. Shared instances for reading only: never mutate or
    /// save them (read the lot again with <see cref="Get"/> for that).</summary>
    public IReadOnlyList<Item> ItemsOfType(AuctionType type)
    {
        long generation = _accounts.Caches.Current(WrittenCache.Auction);
        lock (_cacheLock)
        {
            // A write drops every type's list (and the self index built on it), not only the type asked again.
            if (_ofTypeGeneration != generation) { _ofType.Clear(); _ofTypeGeneration = generation; }
            if (_ofType.TryGetValue(type, out var hit) && hit.Generation == generation) return hit.Items;
        }
        var items = _accounts.ReadSync<List<Item>>(new AuctionReadPlan(AuctionReadKind.OfType, (long)type));
        lock (_cacheLock)
            if (Enum.IsDefined(type) && _accounts.Caches.Current(WrittenCache.Auction) == generation) _ofType[type] = (generation, items);
        return items;
    }

    // Each client asks for its own lots about once a second, and SweepAsync checks open lots, prebuys and pending runs
    // every second on the game loop. Write plans bump their WrittenCache generation after their job; a read during which
    // it changed is not cached.
    private readonly object _cacheLock = new();
    private (long Generation, IReadOnlyList<Item> Items)? _open;
    private readonly Dictionary<AuctionType, (long Generation, IReadOnlyList<Item> Items)> _ofType = [];
    private long _ofTypeGeneration = -1;

    /// <summary>
    /// The lots of one type a role's self list (QuerySelfAuction) can show, in <see cref="ItemsOfType"/> order: for the
    /// dungeon type every lot not settled, for the others the lots the role owns or joined. Each client asks about once
    /// a second and the request filtered every lot of the type, settled ones included, three times; at 1000 players
    /// that was two thirds of all messages. The index belongs to the list it was built from, which a write replaces.
    /// </summary>
    public IReadOnlyList<Item> SelfCandidates(AuctionType type, long role)
    {
        if (!Enum.IsDefined(type) || role <= 0) return []; // a client may send any number as the type
        var index = _selfIndex.GetValue(ItemsOfType(type), items => new SelfIndex(type, items));
        return type == AuctionType.Dungeon ? index.Unsettled : index.ByRole.GetValueOrDefault(role) ?? [];
    }

    /// <summary>
    /// The newest dungeon lots (up to <paramref name="limit"/>) the role was eligible for, any state: what its client may
    /// still list after a relog or a restart when the self list has no row for it. A role that never had a dungeon lot gets
    /// none. Kept in the same index as <see cref="SelfCandidates"/>, so no request scans the lots.
    /// </summary>
    public IReadOnlyList<long> RecentDungeonLots(long role, int limit)
    {
        if (role <= 0) return [];
        var index = _selfIndex.GetValue(ItemsOfType(AuctionType.Dungeon), items => new SelfIndex(AuctionType.Dungeon, items));
        return index.RecentByRole.TryGetValue(role, out var ids) ? ids.Count <= limit ? ids : ids[..limit] : [];
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<Item>, SelfIndex> _selfIndex = [];

    private sealed class SelfIndex
    {
        public readonly List<Item> Unsettled = [];
        public readonly Dictionary<long, List<Item>> ByRole = [];
        /// <summary>Dungeon lots by eligible role, newest (highest id) first.</summary>
        public readonly Dictionary<long, List<long>> RecentByRole = [];

        public SelfIndex(AuctionType type, IReadOnlyList<Item> items)
        {
            foreach (var item in items)
            {
                if (type == AuctionType.Dungeon)
                {
                    if (item.State != AuctionState.Settled) Unsettled.Add(item);
                    foreach (long role in item.Eligible.Where(r => r > 0).Distinct())
                    {
                        if (!RecentByRole.TryGetValue(role, out var ids)) RecentByRole[role] = ids = [];
                        ids.Add(item.Id);
                    }
                    continue;
                }
                if (item.Owner > 0) Add(item.Owner, item); // a lot nobody bid on or bought has no owner
                foreach (long role in item.Joined) if (role > 0 && role != item.Owner) Add(role, item);
            }
            SortRecent();
        }

        private void SortRecent()
        {
            foreach (var ids in RecentByRole.Values) ids.Sort((a, b) => b.CompareTo(a));
        }

        private void Add(long role, Item item)
        {
            if (!ByRole.TryGetValue(role, out var list)) ByRole[role] = list = [];
            if (list.Count == 0 || !ReferenceEquals(list[^1], item)) list.Add(item);
        }
    }
    private (long Generation, IReadOnlyList<Prebuy> Orders)? _pendingPrebuys;
    private (long Generation, IReadOnlyList<Run> Runs)? _pendingRuns;

    /// <summary>Settled lots of one type, latest end first.</summary>
    public IReadOnlyList<Item> SettledItems(AuctionType type)
        => _accounts.ReadSync<List<Item>>(new AuctionReadPlan(AuctionReadKind.Settled, (long)type));

    /// <summary>The lots one dungeon run minted, in any state.</summary>
    public IReadOnlyList<Item> RunItems(long runId)
        => _accounts.ReadSync<List<Item>>(new AuctionReadPlan(AuctionReadKind.Run, runId));

    public IReadOnlyList<Item> ItemsById(IReadOnlyCollection<long> ids)
        => _accounts.ReadSync<List<Item>>(new AuctionReadPlan(AuctionReadKind.Ids, ids: ids));

    public Item? Get(long id)
        => _accounts.ReadSync<Item?>(new AuctionReadPlan(AuctionReadKind.Item, id));

    public Task<Item?> GetAsync(long id)
        => _accounts.ReadAsync<Item?>(new AuctionReadPlan(AuctionReadKind.Item, id));

    internal void EnlistSave(Item item, RoleItemPlanBuilder transaction)
    {
        var revision = transaction.CaptureEntity(RevisionStore.Entity("auction_item", item.SourceKey), item.SourceRevision);
        if (item.Id != 0 && item.SourceRevision is null && revision.Exists)
            throw new InvalidOperationException("Auction item lacks a source revision.");
        transaction.Add(new AuctionItemWritePlan(item), receipt =>
        {
            var saved = (AuctionItemWriteReceipt)receipt!;
            item.Id = saved.Id;
            item.OriginalBytes = (byte[])saved.State.Clone();
            item.SourceRevision = new OwnerRevisionValue(revision.Key, revision.Revision + 1, true);
        });
    }

    internal void EnlistPrebuy(Prebuy order, RoleItemPlanBuilder transaction)
    {
        if (order.Id != 0)
        {
            var revision = transaction.CaptureEntity(RevisionStore.Entity("auction_prebuy", order.Id), order.SourceRevision);
            if (order.SourceRevision is null && revision.Exists)
                throw new InvalidOperationException("Auction prebuy lacks a source revision.");
        }
        transaction.Add(new AuctionPrebuyWritePlan(order));
    }

    internal void EnlistBonus(long role, string key, int amount, long guild, RoleItemPlanBuilder transaction) =>
        transaction.Add(new AuctionBonusWritePlan(role, key, amount, guild));

    internal void EnlistSource(string key, RoleItemPlanBuilder transaction)
    {
        transaction.CaptureEntity(RevisionStore.Entity("auction_source", key));
        transaction.Add(new AuctionSourceClaimPlan(key));
    }

    internal bool HasSource(string key) =>
        _accounts.ReadSync<bool>(new AuctionReadPlan(AuctionReadKind.SourceExists, sourceKey: key));

    internal void EnlistRunSave(Run run, byte[]? expected, RoleItemPlanBuilder transaction)
    {
        var revision = transaction.CaptureEntity(RevisionStore.Entity("auction_run", run.Id), run.SourceRevision);
        if (expected is not null && run.SourceRevision is null && revision.Exists)
            throw new InvalidOperationException("Auction run lacks a source revision.");
        transaction.Add(new AuctionRunSavePlan(run, expected), _ =>
            run.SourceRevision = new OwnerRevisionValue(revision.Key, revision.Revision + 1, true));
    }

    internal void EnlistBonusClaim(long role, string key, RoleItemPlanBuilder transaction) =>
        transaction.Add(new AuctionBonusClaimPlan(role, key));

    internal void EnlistRunClear(long runId, long roleId, long guildId, int sourceType, int playBook,
        IReadOnlyDictionary<int, long> tiers, RoleItemPlanBuilder transaction) =>
        transaction.Add(new AuctionRunClearPlan(runId, roleId, guildId, sourceType, playBook, tiers));

    public sealed record Prebuy(long Id, long Role, AuctionType Type, int SrcType, int Entry,
        int Quantity, int UnitPrice, int Currency, long Revision, bool Processed, long RequestedId, bool Paused)
    {
        internal Prebuy? Original { get; init; }
        internal OwnerRevisionValue? SourceRevision { get; init; }
    }

    public IReadOnlyList<Prebuy> Prebuys(bool pendingOnly = true)
    {
        if (!pendingOnly) return _accounts.ReadSync<List<Prebuy>>(new AuctionReadPlan(AuctionReadKind.Prebuys, pendingOnly: false));
        long generation = _accounts.Caches.Current(WrittenCache.AuctionPrebuy);
        lock (_cacheLock)
            if (_pendingPrebuys is { } hit && hit.Generation == generation) return hit.Orders;
        var orders = _accounts.ReadSync<List<Prebuy>>(new AuctionReadPlan(AuctionReadKind.Prebuys, pendingOnly: true));
        lock (_cacheLock)
            if (_accounts.Caches.Current(WrittenCache.AuctionPrebuy) == generation) _pendingPrebuys = (generation, orders);
        return orders;
    }

    internal async Task<IReadOnlyList<Prebuy>> PrebuysAsync()
    {
        long generation = _accounts.Caches.Current(WrittenCache.AuctionPrebuy);
        lock (_cacheLock)
            if (_pendingPrebuys is { } hit && hit.Generation == generation) return hit.Orders;
        var orders = await _accounts.ReadAsync<List<Prebuy>>(new AuctionReadPlan(AuctionReadKind.Prebuys, pendingOnly: true));
        lock (_cacheLock)
            if (_accounts.Caches.Current(WrittenCache.AuctionPrebuy) == generation) _pendingPrebuys = (generation, orders);
        return orders;
    }

    public IReadOnlyList<Run> PendingRuns()
    {
        long generation = _accounts.Caches.Current(WrittenCache.AuctionRun);
        lock (_cacheLock)
            if (_pendingRuns is { } hit && hit.Generation == generation) return hit.Runs;
        var runs = _accounts.ReadSync<List<Run>>(new AuctionReadPlan(AuctionReadKind.PendingRuns));
        lock (_cacheLock)
            if (_accounts.Caches.Current(WrittenCache.AuctionRun) == generation) _pendingRuns = (generation, runs);
        return runs;
    }

    internal async Task<IReadOnlyList<Run>> PendingRunsAsync()
    {
        long generation = _accounts.Caches.Current(WrittenCache.AuctionRun);
        lock (_cacheLock)
            if (_pendingRuns is { } hit && hit.Generation == generation) return hit.Runs;
        var runs = await _accounts.ReadAsync<List<Run>>(new AuctionReadPlan(AuctionReadKind.PendingRuns));
        lock (_cacheLock)
            if (_accounts.Caches.Current(WrittenCache.AuctionRun) == generation) _pendingRuns = (generation, runs);
        return runs;
    }

    internal AuctionRunSnapshot GetRunSnapshot(long id)
        => _accounts.ReadSync<AuctionRunSnapshot>(new AuctionReadPlan(AuctionReadKind.RunSnapshot, id));

    public Run? GetRun(long id) => GetRunSnapshot(id).Run;

    public sealed record Bonus(long Role, string Key, int Amount, bool Claimed, long Guild);

    public IReadOnlyList<Bonus> Bonuses(long role)
        => _accounts.ReadSync<List<Bonus>>(new AuctionReadPlan(AuctionReadKind.Bonuses, role));

}
