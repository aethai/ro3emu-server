using Microsoft.Data.Sqlite;

using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Accounts;

/// <summary>
/// One item instance (ItemBaseInfo): <see cref="Guid"/> is the client's itemGuid, <see cref="Entry"/> the ItemConfig id.
/// In the bag when <see cref="Grid"/> is 0 (pack = BackpackConfig tab, sort = sortedIndex), else equipped in that
/// EquipGridType slot.
/// </summary>
public sealed class InvItem
{
    public long Guid { get; set; }
    public int Entry { get; set; }
    public int Stack { get; set; }
    public int Pack { get; set; }
    public long Sort { get; set; }
    public int Grid { get; set; }

    /// <summary>Decomposition protection: ItemBaseInfo.isLocked, not an itemInfos key.</summary>
    public bool IsLocked { get; set; }

    /// <summary>
    /// Per-instance ItemBaseInfo.itemInfos (ItemAttrTypeEnum keys: rolled base stats 30-49 / 60-79, entries, appraisal
    /// ...), stored as JSON; null for plain stackable items.
    /// </summary>
    public Dictionary<int, long>? Attrs { get; set; }
    /// <summary>String itemInfos values (card cost history 510-529).</summary>
    public Dictionary<int, string>? StringAttrs { get; set; }
    public int BindType { get; set; }
    public long BindExpire { get; set; }
    /// <summary>Legacy award name for ItemBindInfo.expireTimeStamp.</summary>
    public long ExpireTimeStamp { get => BindExpire; set => BindExpire = value; }

    private Dictionary<int, ItemEnchantment>? _enchantments;
    internal int EnchantmentCount => _enchantments?.Count ?? 0;

    /// <summary>ItemBaseInfo.enchantment, keyed by Enchantment row id. Plain items and their
    /// snapshots need no dictionary until a caller actually asks for one.</summary>
    public Dictionary<int, ItemEnchantment> Enchantments
    {
        get => LazyInitializer.EnsureInitialized(ref _enchantments, static () => []);
        set => _enchantments = value;
    }

    /// <summary>A detached candidate; publish its changed state only after its database transaction commits.</summary>
    internal InvItem Clone() => new()
    {
        Guid = Guid, Entry = Entry, Stack = Stack, Pack = Pack, Sort = Sort, Grid = Grid,
        Attrs = Attrs == null ? null : new(Attrs),
        StringAttrs = StringAttrs == null ? null : new(StringAttrs), BindType = BindType, BindExpire = BindExpire, IsLocked = IsLocked,
        _enchantments = EnchantmentCount == 0 ? null : Enchantments.ToDictionary(p => p.Key,
            p => new ItemEnchantment { Attr = new(p.Value.Attr), GetTime = p.Value.GetTime }),
    };

    /// <summary>Takes <paramref name="source"/>'s values (not its guid), sharing its dictionaries.</summary>
    internal void CopyFrom(InvItem source)
    {
        Entry = source.Entry; Stack = source.Stack; Pack = source.Pack; Sort = source.Sort; Grid = source.Grid;
        IsLocked = source.IsLocked; Attrs = source.Attrs; StringAttrs = source.StringAttrs;
        BindType = source.BindType; BindExpire = source.BindExpire; Enchantments = source.Enchantments;
    }

    /// <summary>True when two snapshots have identical persisted values, without JSON serialization.</summary>
    internal static bool SamePersistedValue(InvItem a, InvItem b, bool ignoreStack = false)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Guid != b.Guid || a.Entry != b.Entry || (!ignoreStack && a.Stack != b.Stack) || a.Pack != b.Pack
            || a.Sort != b.Sort || a.Grid != b.Grid || a.IsLocked != b.IsLocked
            || a.BindType != b.BindType || a.BindExpire != b.BindExpire) return false;
        if (!SameDict(a.Attrs, b.Attrs) || !SameDict(a.StringAttrs, b.StringAttrs)) return false;
        if (a.EnchantmentCount != b.EnchantmentCount) return false;
        if (a.EnchantmentCount == 0) return true;
        foreach (var (k, v) in a.Enchantments)
            if (!b.Enchantments.TryGetValue(k, out var ov) || v.GetTime != ov.GetTime || !SameDict(v.Attr, ov.Attr))
                return false;
        return true;
    }

    /// <summary>A 64-bit digest of the persisted value without the stack: equal values give equal digests (dictionary
    /// order does not count). An in-memory guard only (string hashes are per process), never stored.</summary>
    internal static ulong PersistedFingerprint(InvItem item)
    {
        ulong h = Mix(0x9E3779B97F4A7C15UL, (ulong)item.Guid);
        h = Mix(h, (ulong)item.Entry); h = Mix(h, (ulong)item.Pack); h = Mix(h, (ulong)item.Sort); h = Mix(h, (ulong)item.Grid);
        h = Mix(h, item.IsLocked ? 1UL : 0UL); h = Mix(h, (ulong)item.BindType); h = Mix(h, (ulong)item.BindExpire);
        ulong attrs = 0, strings = 0, enchants = 0;
        if (item.Attrs != null) foreach (var (k, v) in item.Attrs) attrs += Mix((ulong)k, (ulong)v);
        if (item.StringAttrs != null) foreach (var (k, v) in item.StringAttrs) strings += Mix((ulong)k, (ulong)StringComparer.Ordinal.GetHashCode(v));
        if (item._enchantments is { } stored)
        {
            foreach (var (k, v) in stored)
            {
                ulong attr = 0;
                foreach (var (a, b) in v.Attr) attr += Mix((ulong)a, (ulong)b);
                enchants += Mix(Mix((ulong)k, (ulong)v.GetTime), Mix(attr, (ulong)v.Attr.Count));
            }
        }
        h = Mix(h, Mix(attrs, (ulong)(item.Attrs?.Count ?? 0)));
        h = Mix(h, Mix(strings, (ulong)(item.StringAttrs?.Count ?? 0)));
        return Mix(h, Mix(enchants, (ulong)item.EnchantmentCount));
    }

    private static ulong Mix(ulong h, ulong v)
    {
        ulong z = h ^ (v + 0x9E3779B97F4A7C15UL + (h << 6) + (h >> 2));
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static bool SameDict<TValue>(Dictionary<int, TValue>? a, Dictionary<int, TValue>? b)
    {
        int ac = a?.Count ?? 0, bc = b?.Count ?? 0;
        if (ac != bc) return false;
        if (ac == 0) return true;
        var cmp = EqualityComparer<TValue>.Default;
        foreach (var (k, v) in a!)
            if (!b!.TryGetValue(k, out var ov) || !cmp.Equals(v, ov)) return false;
        return true;
    }
}

/// <summary>One persisted EnchantAttr: actual rolled stats and acquisition time, separate from itemInfos.</summary>
public sealed class ItemEnchantment
{
    public Dictionary<int, int> Attr { get; set; } = [];
    public long GetTime { get; set; }
}

/// <summary>Items of all roles, in the shared SQLite file.</summary>
public sealed class ItemStore(AccountStore accounts)
{
    private readonly AccountStore _accounts = accounts;

    public List<InvItem> Load(long roleId)
    {
        if (_accounts.Snapshots.TryItems(roleId, out var snapshot) && snapshot != null)
            return SnapshotVerify.Same(snapshot, () => _accounts.ReadSync<List<InvItem>>(new ItemReadPlan(roleId)), $"role {roleId} items")!;
        return _accounts.ReadSync<List<InvItem>>(new ItemReadPlan(roleId));
    }

    internal static List<InvItem> ReadItems(SqliteConnection db, SqliteTransaction tx, long roleId)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT guid, entry, stack, pack, sort, grid, attrs, is_locked, enchantments, str_attrs, bind_type, bind_expire FROM item WHERE role_id = $r ORDER BY guid";
        cmd.Parameters.AddWithValue("$r", roleId);
        using var r = cmd.ExecuteReader();
        var items = new List<InvItem>();
        while (r.Read()) items.Add(Row(r));
        return items;
    }

    /// <summary>
    /// Instances with per-instance itemInfos (equipment, Soul Echoes, cards) of every live role, for leaderboards that
    /// rank offline roles too. Plain stackables (attrs NULL) are skipped.
    /// </summary>
    internal static Dictionary<long, List<InvItem>> ReadAttributedItems(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT i.guid, i.entry, i.stack, i.pack, i.sort, i.grid, i.attrs, i.is_locked, i.enchantments, i.str_attrs, i.bind_type, i.bind_expire, i.role_id "
            + "FROM item i JOIN role r ON r.id = i.role_id WHERE r.deleted_time = 0 AND i.attrs IS NOT NULL ORDER BY i.guid";
        using var r = cmd.ExecuteReader();
        var items = new Dictionary<long, List<InvItem>>();
        while (r.Read())
        {
            long role = r.GetInt64(12);
            if (!items.TryGetValue(role, out var list)) items[role] = list = [];
            list.Add(Row(r));
        }
        return items;
    }

    private static InvItem Row(SqliteDataReader r)
    {
        var item = new InvItem
        {
            Guid = r.GetInt64(0), Entry = r.GetInt32(1), Stack = r.GetInt32(2), Pack = r.GetInt32(3), Sort = r.GetInt64(4), Grid = r.GetInt32(5),
            Attrs = r.IsDBNull(6) ? null : System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, long>>(r.GetString(6)),
            IsLocked = r.GetBoolean(7),
            StringAttrs = r.IsDBNull(9) ? null : System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, string>>(r.GetString(9)),
            BindType = r.GetInt32(10), BindExpire = r.GetInt64(11),
        };
        if (!r.IsDBNull(8) && System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, ItemEnchantment>>(r.GetString(8)) is { } enchants)
            item.Enchantments = enchants;
        return item;
    }

    /// <summary>Stores a new instance and assigns its guid.</summary>
    public void Insert(long roleId, InvItem item, RoleItemPlanBuilder? transaction = null)
    {
        var plan = new ItemWritePlan(ItemWriteKind.Insert, role: roleId, items: [item]);
        if (transaction == null) item.Guid = _accounts.WriteLegacySync<long[]>(plan)[0];
        else transaction.Add(plan, receipt => item.Guid = ((long[])receipt!)[0]);
    }

    public void Update(InvItem item, RoleItemPlanBuilder? transaction = null)
    {
        var plan = new ItemWritePlan(ItemWriteKind.Update, items: [item]);
        if (transaction == null) _accounts.WriteLegacySync<long[]>(plan);
        else transaction.Add(plan);
    }

    public void Delete(long guid, RoleItemPlanBuilder? transaction = null)
    {
        var plan = new ItemWritePlan(ItemWriteKind.Delete, guid: guid);
        if (transaction == null) _accounts.WriteLegacySync<int>(plan);
        else transaction.Add(plan);
    }

    /// <summary>Commit grid moves and their selected/saved plans together (inferred crash-consistency invariant).</summary>
    public void SaveEquipment(long roleId, IEnumerable<InvItem> moved, byte[] plans)
    {
        _accounts.WriteLegacySync<int>(new ItemWritePlan(ItemWriteKind.Equipment, role: roleId,
            items: [.. moved.DistinctBy(i => i.Guid)], plans: plans));
    }

    /// <summary>Appraisal batches are all-or-nothing in SQLite as well as under the session lock.</summary>
    internal void UpdateBatch(IEnumerable<InvItem> items)
    {
        _accounts.WriteLegacySync<long[]>(new ItemWritePlan(ItemWriteKind.UpdateBatch, items: [.. items]));
    }

    /// <summary>
    /// Commits an item-only exchange as one durable change (emblem payment plus upgraded attrs).
    /// Zero stacks delete their instance; callers publish these staged values to the session only after commit.
    /// </summary>
    internal void ApplyChanges(long roleId, IReadOnlyList<InvItem> changes)
    {
        _accounts.WriteLegacySync<long[]>(new ItemWritePlan(ItemWriteKind.ApplyChanges, role: roleId, items: changes));
    }

}
