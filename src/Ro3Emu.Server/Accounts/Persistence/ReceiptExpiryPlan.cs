using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// One batch of <see cref="ReceiptRetention"/>'s receipt expiry (issue #667): walks the receipts after
/// <c>economy_meta.expired_seq</c> in commit order, no further than both the compaction and the ledger pruning watermarks,
/// and deletes whole the old monster kills among them (the receipt and its source claim). A compacted kill still kept
/// about 1 KB per kill forever, for an idempotency no later request can need:
/// - **Single use:** the source key is <c>kill/{realm}/{process run}/{spawn generation}</c> (RewardSourceId), three server
///   GUIDs of which the run changes at every start and the generation at every spawn, so no later kill can claim it again; a
///   replay of the kill itself comes within seconds of its commit (a lost acknowledgement or a crash).
/// - **Settled:** only receipts behind both watermarks, so the payload is compacted and the ledger legs are already rolled
///   into <c>economy_daily_aggregate</c>; a receipt that still has legs or an owner acknowledgement is skipped.
/// - **Kept:** every other kind, any key of another shape, and the terminal kills dungeon reward obligations name
///   (<paramref name="keep"/>), which the ledger audit re-checks while their earned receipt is whole.
/// - **Accounted:** each batch that deleted something records <c>economy_expiry(from_seq, to_seq, expired)</c>, so the ledger
///   audit tells the gaps from a lost receipt: a range must miss exactly that many sequences.
/// </summary>
internal sealed partial class ReceiptExpiryPlan(long cutoffUtcMs, long futureUtcMs, int batch, IReadOnlySet<string> keep) : DbPlan
{
    internal const string Kind = "monster-kill";

    internal override int Bytes => 256;
    internal override string Label => "economy/receipt-expiry";

    /// <summary>A batch's result: receipts deleted, receipts the watermark moved past, whether more may be due.</summary>
    internal readonly record struct Batch(int Expired, int Passed, bool More);

    [GeneratedRegex("^kill/[0-9a-f]{32}/[0-9a-f]{32}/[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex SingleUseKill();

    /// <summary>Whether a receipt may be expired whole: a monster kill under a server-minted single-use key.</summary>
    internal static bool SingleUse(string commandKind, string sourceKey) => commandKind == Kind && SingleUseKill().IsMatch(sourceKey);

    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        long after, limit;
        using (var meta = DbSql.Command(db, tx, "SELECT expired_seq,MIN(compacted_seq,pruned_entry_seq) FROM economy_meta WHERE singleton=1"))
        using (var row = meta.ExecuteReader())
            (after, limit) = row.Read() ? (row.GetInt64(0), row.GetInt64(1)) : (0, 0);
        if (limit <= after) return new Batch(0, 0, false);
        var due = new List<(string Operation, long Sequence, string Source)>(batch);
        long watermark = after;
        int read = 0, passed = 0;
        bool reachedRecent = false;
        using (var scan = DbSql.Command(db, tx, """
            SELECT operation_id,commit_seq,recorded_utc_ms,command_kind,source_key FROM operation_receipt
            WHERE commit_seq>$after AND commit_seq<=$limit ORDER BY commit_seq LIMIT $batch
            """))
        {
            scan.Parameters.AddWithValue("$after", after);
            scan.Parameters.AddWithValue("$limit", limit);
            scan.Parameters.AddWithValue("$batch", batch);
            using var row = scan.ExecuteReader();
            while (row.Read())
            {
                read++;
                long recorded = row.GetInt64(2);
                // A receipt dated a day ahead was written under a wrong clock: passed and kept, as compaction does.
                if (recorded < futureUtcMs && recorded >= cutoffUtcMs) { reachedRecent = true; break; }
                if (recorded < cutoffUtcMs && SingleUse(row.GetString(3), row.GetString(4)) && !keep.Contains(row.GetString(4)))
                    due.Add((row.GetString(0), row.GetInt64(1), row.GetString(4)));
                watermark = row.GetInt64(1);
                passed++;
            }
        }
        int expired = Delete(db, tx, due);
        if (expired > 0)
        {
            using var range = DbSql.Command(db, tx, "INSERT INTO economy_expiry(from_seq,to_seq,expired) VALUES($from,$to,$expired)");
            range.Parameters.AddWithValue("$from", after + 1);
            range.Parameters.AddWithValue("$to", watermark);
            range.Parameters.AddWithValue("$expired", expired);
            range.ExecuteNonQuery();
        }
        if (watermark > after)
        {
            using var advance = DbSql.Command(db, tx, "UPDATE economy_meta SET expired_seq=$seq WHERE singleton=1 AND expired_seq<$seq");
            advance.Parameters.AddWithValue("$seq", watermark);
            advance.ExecuteNonQuery();
        }
        return new Batch(expired, passed, !reachedRecent && read == batch);
    }

    /// <summary>Deletes the due receipts with their source claims, skipping one that still has legs or an acknowledgement.</summary>
    private static int Delete(SqliteConnection db, SqliteTransaction tx, List<(string Operation, long Sequence, string Source)> due)
    {
        using var held = DbSql.Command(db, tx, """
            SELECT (SELECT COUNT(*) FROM economy_entry WHERE operation_id=$op)+(SELECT COUNT(*) FROM owner_operation_receipt WHERE operation_id=$op)
            """);
        var heldOp = held.Parameters.Add("$op", SqliteType.Text);
        using var source = DbSql.Command(db, tx, "DELETE FROM operation_source WHERE source_key=$source AND operation_id=$op");
        var sourceOp = source.Parameters.Add("$op", SqliteType.Text);
        var sourceKey = source.Parameters.Add("$source", SqliteType.Text); // operation_source_key: the claim is found by its key
        using var receipt = DbSql.Command(db, tx, "DELETE FROM operation_receipt WHERE operation_id=$op AND commit_seq=$seq");
        var receiptOp = receipt.Parameters.Add("$op", SqliteType.Text);
        var receiptSeq = receipt.Parameters.Add("$seq", SqliteType.Integer);
        int expired = 0;
        foreach (var (op, seq, key) in due)
        {
            heldOp.Value = op;
            if ((long)held.ExecuteScalar()! != 0) continue;
            (sourceOp.Value, sourceKey.Value) = (op, key);
            source.ExecuteNonQuery();
            (receiptOp.Value, receiptSeq.Value) = (op, seq);
            expired += receipt.ExecuteNonQuery();
        }
        return expired;
    }
}
