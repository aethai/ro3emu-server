using Microsoft.Data.Sqlite;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// Stage C2: the item rows of one field-kill checkpoint (EconomyMutation.FieldCheckpoint). By the time a checkpoint is
/// written its kills already changed the bag in memory, so the plan only states what the loop did: stacks grown in
/// place, and new rows whose guids the loop handed out from a reserved block (<see cref="ItemGuidBlocks"/>). It never
/// moves, deletes, rebinds, locks or re-metas a row. A grown row that no longer holds its captured stack, or a new guid
/// that is already taken, fails the whole checkpoint; neither has a benign cause (a barrier missed, an allocator bug).
/// </summary>
internal sealed class FieldCheckpointItemPlan : DbPlan
{
    private readonly long _role;
    private readonly ItemValue[] _grownBefore, _grownAfter, _created;

    /// <summary>One guid per written row: grown rows first, then new ones, in the order given.</summary>
    internal int ExpectedReceiptCount => _grownAfter.Length + _created.Length;

    internal FieldCheckpointItemPlan(long role, IReadOnlyList<(InvItem Before, InvItem After)> grown, IReadOnlyList<InvItem> created)
    {
        _role = role;
        _grownBefore = [.. grown.Select(x => ItemValue.Capture(x.Before))];
        _grownAfter = [.. grown.Select(x => ItemValue.Capture(x.After))];
        _created = [.. created.Select(ItemValue.Capture)];
        for (int i = 0; i < _grownAfter.Length; i++)
        {
            var (before, after) = (_grownBefore[i], _grownAfter[i]);
            if (before.Guid <= 0 || before.Entry <= 0 || before.Stack <= 0 || after.Stack <= before.Stack || after with { Stack = before.Stack } != before)
                throw new InvalidOperationException("A checkpoint only grows an existing stack in place.");
        }
        if (_created.Any(x => x.Guid <= 0 || x.Entry <= 0 || x.Stack <= 0))
            throw new InvalidOperationException("A checkpoint row needs a reserved guid and a positive stack.");
        var guids = _grownAfter.Concat(_created).Select(x => x.Guid).ToArray();
        if (guids.Distinct().Count() != guids.Length)
            throw new InvalidOperationException("A checkpoint names one item row twice.");
    }

    /// <summary>Whether a committed receipt wrote exactly these rows: a retry or a resolved acknowledgement under the same
    /// operation must not report another reserved guid than the one memory already holds.</summary>
    internal bool Wrote(object? receipt) => receipt is long[] ids &&
        ids.SequenceEqual(_grownAfter.Concat(_created).Select(x => x.Guid));

    internal override int Bytes => 128 + _grownAfter.Concat(_created).Sum(i => 160 + (i.Attrs?.Length ?? 0) * 2 +
        (i.Enchantments?.Length ?? 0) * 2 + (i.StringAttrs?.Length ?? 0) * 2);
    internal override string Label => "item/write-checkpoint";
    internal override IReadOnlyList<RoleRevisionKey> RoleWrites => [RevisionStore.Role(_role, RevisionStore.Inventory)];

    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        var guids = new long[ExpectedReceiptCount];
        for (int i = 0; i < _grownAfter.Length; i++)
        {
            using var grow = DbSql.Command(db, tx,
                "UPDATE item SET stack=$s WHERE guid=$id AND role_id=$r AND entry=$e AND stack=$b");
            grow.Parameters.AddWithValue("$s", _grownAfter[i].Stack);
            grow.Parameters.AddWithValue("$id", _grownAfter[i].Guid);
            grow.Parameters.AddWithValue("$r", _role);
            grow.Parameters.AddWithValue("$e", _grownAfter[i].Entry);
            grow.Parameters.AddWithValue("$b", _grownBefore[i].Stack);
            if (grow.ExecuteNonQuery() != 1) throw new RolePlanConflictException();
            guids[i] = _grownAfter[i].Guid;
        }
        for (int i = 0; i < _created.Length; i++)
        {
            var item = _created[i];
            // A plain INSERT: a taken guid is a constraint error, never an update of someone else's row.
            using var insert = DbSql.Command(db, tx,
                "INSERT INTO item(guid,role_id,entry,stack,pack,sort,grid,attrs,is_locked,enchantments,str_attrs,bind_type,bind_expire) " +
                "VALUES($id,$r,$e,$s,$p,$o,$g,$a,$l,$n,$sa,$bt,$be)");
            insert.Parameters.AddWithValue("$id", item.Guid);
            insert.Parameters.AddWithValue("$r", _role);
            item.Bind(insert);
            insert.ExecuteNonQuery();
            guids[_grownAfter.Length + i] = item.Guid;
        }
        return guids;
    }
}

/// <summary>
/// Stage C2: reserves <c>size</c> item guids for the loop to hand out before their rows exist. Raising the table's
/// AUTOINCREMENT counter past the block keeps every ordinary insert out of it, also after a restart; a crash only
/// leaves the unused rest of a block as a gap (guids carry no meaning). Returns the last guid of the block.
/// </summary>
internal sealed class ItemGuidBlockPlan(int size) : DbPlan
{
    private readonly int _size = size > 0 ? size : throw new ArgumentOutOfRangeException(nameof(size));

    internal override int Bytes => 64;
    internal override string Label => "item/guid-block";

    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        using var bump = DbSql.Command(db, tx, """
            UPDATE sqlite_sequence SET seq = MAX(IFNULL(seq, 0), IFNULL((SELECT MAX(guid) FROM item), 0)) + $n
            WHERE name = 'item' RETURNING seq
            """);
        bump.Parameters.AddWithValue("$n", _size);
        return bump.ExecuteScalar() is long last ? last
            : throw new InvalidOperationException("The item table has no AUTOINCREMENT counter.");
    }
}

/// <summary>How many guids an economy child's item part returns (its first child receipt), or -1 for no item part.</summary>
internal static class ItemReceiptPlans
{
    internal static int ExpectedIds(DbPlan? part) => part switch
    {
        ItemDeltaWritePlan delta => delta.ExpectedReceiptCount,
        FieldCheckpointItemPlan checkpoint => checkpoint.ExpectedReceiptCount,
        _ => -1,
    };
}
