using Microsoft.Data.Sqlite;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// Where <see cref="ReceiptRetention"/> stands after a run: the newest committed sequence, the receipt compaction, mail
/// compaction and ledger pruning watermarks with the date of the first receipt, mail receipt and leg behind each, and the
/// file's page counts. Every lookup goes through a commit_seq index, so the read costs the same on a large realm.
/// </summary>
internal sealed class RetentionStatusRead : DbReadPlan
{
    internal override int Bytes => 256;
    internal override string Label => "economy/retention-status";

    internal readonly record struct Status(long LatestSeq, long CompactedSeq, long? OldestUncompactedUtcMs, long PrunedEntrySeq,
        long? OldestUnprunedEntryUtcMs, long PageSize, long PageCount, long FreelistCount, long CompactedMailSeq = 0,
        long? OldestUncompactedMailUtcMs = null, long AutoVacuum = 0);

    internal override object Execute(SqliteConnection db, SqliteTransaction tx)
    {
        long latest = 0, compacted = 0, pruned = 0, mail = 0;
        using (var exists = DbSql.Command(db, tx, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='economy_meta'"))
            if ((long)exists.ExecuteScalar()! > 0)
            {
                using var meta = DbSql.Command(db, tx,
                    "SELECT next_sequence,compacted_seq,pruned_entry_seq,compacted_mail_seq FROM economy_meta WHERE singleton=1");
                using var row = meta.ExecuteReader();
                if (row.Read()) (latest, compacted, pruned, mail) = (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3));
            }
        long? oldestReceipt = latest > compacted
            ? First(db, tx, "SELECT recorded_utc_ms FROM operation_receipt WHERE commit_seq>$seq ORDER BY commit_seq LIMIT 1", compacted)
            : null;
        long? oldestLeg = latest > pruned
            ? First(db, tx, "SELECT recorded_utc_ms FROM economy_entry WHERE commit_seq>$seq ORDER BY commit_seq LIMIT 1", pruned)
            : null;
        long? oldestMail = latest > mail
            ? First(db, tx, """
                SELECT recorded_utc_ms FROM operation_receipt
                WHERE commit_seq>$seq AND command_kind >= 'mail/' AND command_kind < 'mail0' ORDER BY commit_seq LIMIT 1
                """, mail)
            : null;
        return new Status(latest, compacted, oldestReceipt, pruned, oldestLeg, Pragma(db, tx, "page_size"),
            Pragma(db, tx, "page_count"), Pragma(db, tx, "freelist_count"), mail, oldestMail, Pragma(db, tx, "auto_vacuum"));
    }

    private static long? First(SqliteConnection db, SqliteTransaction tx, string sql, long after)
    {
        using var command = DbSql.Command(db, tx, sql);
        command.Parameters.AddWithValue("$seq", after);
        return command.ExecuteScalar() is long value ? value : null;
    }

    private static long Pragma(SqliteConnection db, SqliteTransaction tx, string name)
    {
        using var command = DbSql.Command(db, tx, "PRAGMA " + name);
        return command.ExecuteScalar() is long value ? value : 0;
    }
}
