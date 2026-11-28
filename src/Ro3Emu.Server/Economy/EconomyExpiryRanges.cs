using Microsoft.Data.Sqlite;

namespace Ro3Emu.Server.Economy;

/// <summary>
/// The ledger audit's account of receipts deleted by expiry (<c>economy_expiry</c>, Accounts.Persistence.ReceiptExpiryPlan,
/// issue #667). Each row says that exactly <c>expired</c> receipts in <c>[from_seq, to_seq]</c> were deleted. A sequence gap is
/// history only when every missing sequence falls in a row, and at the end each row must miss exactly its count, so a
/// receipt lost among the kept ones is still corruption.
/// </summary>
internal sealed class EconomyExpiryRanges
{
    private readonly (long From, long To, long Expired)[] _ranges;
    private readonly long[] _missing;

    private EconomyExpiryRanges((long From, long To, long Expired)[] ranges)
    {
        _ranges = ranges;
        _missing = new long[ranges.Length];
    }

    internal static EconomyExpiryRanges Load(SqliteConnection db, SqliteTransaction tx)
    {
        var ranges = new List<(long, long, long)>();
        if (EconomySchema.Has(db, tx, "economy_expiry"))
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "SELECT from_seq,to_seq,expired FROM economy_expiry ORDER BY from_seq";
            using var row = command.ExecuteReader();
            while (row.Read()) ranges.Add((row.GetInt64(0), row.GetInt64(1), row.GetInt64(2)));
        }
        return new([.. ranges]);
    }

    /// <summary>Counts the missing sequences <paramref name="first"/>..<paramref name="last"/> against the rows covering them;
    /// false when any of them lies outside every row.</summary>
    internal bool Credit(long first, long last)
    {
        long covered = 0;
        for (int i = FirstEndingAtOrAfter(first); i < _ranges.Length && _ranges[i].From <= last; i++)
        {
            long overlap = Math.Min(last, _ranges[i].To) - Math.Max(first, _ranges[i].From) + 1;
            if (overlap <= 0) continue;
            _missing[i] += overlap;
            covered += overlap;
        }
        return covered == last - first + 1;
    }

    /// <summary>After the walk up to <paramref name="through"/>: a row inside the cut must miss exactly its count; a row the cut
    /// splits cannot be checked; any row in the window (after <paramref name="fromExclusive"/>) means the window's history is
    /// not whole.</summary>
    internal void Verify(long fromExclusive, long through, List<EconomyIssue> issues)
    {
        bool partial = false, inWindow = false;
        for (int i = 0; i < _ranges.Length && _ranges[i].From <= through; i++)
        {
            var (from, to, expired) = _ranges[i];
            if (to > fromExclusive) inWindow = true;
            if (to > through) partial = true;
            // A split row cannot say how many it deleted before the cut, but never more than its count.
            if (to > through ? _missing[i] > expired : _missing[i] != expired)
                issues.Add(new(EconomyIssueKind.Corruption, "ledger/expiry/" + from,
                    "Receipts missing from an expiry range differ from the receipts it deleted."));
        }
        if (partial)
            issues.Add(new(EconomyIssueKind.Coverage, "ledger/expiry-cut", "The requested cut ends inside an expiry range."));
        if (inWindow)
            issues.Add(new(EconomyIssueKind.Coverage, "ledger/expired",
                "Requested range includes monster kill receipts deleted after their retention window."));
    }

    private int FirstEndingAtOrAfter(long sequence)
    {
        int low = 0, high = _ranges.Length;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (_ranges[mid].To < sequence) low = mid + 1; else high = mid;
        }
        return low;
    }
}
