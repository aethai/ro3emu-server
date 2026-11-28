using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Server.Accounts;

/// <summary>
/// Keeps <c>operation_receipt</c> and <c>owner_operation_receipt</c> from growing with every kill and activity. A
/// receipt's payload, outcome, child results and owner acknowledgement are needed while its operation can still be
/// replayed after a lost acknowledgement or resolved after a crash, which happens within seconds of the commit; after
/// <c>ReceiptRetention:Days</c> (2) they are dropped by <see cref="ReceiptCompactionPlan"/>, in small writer transactions
/// off the game loop. Hashes, legs and source claims stay, so idempotency holds (a late replay is refused, never granted
/// twice) and the offline ledger audit still checks the sequence, legs and claims; it skips the intent checks of a
/// compacted receipt. SQLite reuses the freed pages for new rows, so the file stops growing; it shrinks only with an
/// offline VACUUM.
/// </summary>
public sealed partial class ReceiptRetention(IOptions<ServerOptions> options, AccountStore accounts, TimeProvider clock,
    ILogger<ReceiptRetention> log) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(3), BatchPause = TimeSpan.FromMilliseconds(50);

    /// <summary>A date this far ahead of the clock is a wrong clock, not a young receipt.</summary>
    private static readonly TimeSpan FutureMargin = TimeSpan.FromDays(1);

    /// <summary>Most receipts in one writer transaction: about 20 ms on a desktop disk (500, the default, about 10 ms; 10000
    /// measured 240 ms). That stays near group commit's 25 ms, the time other game writes are ready to wait.</summary>
    internal const int MaxBatch = 1000;

    /// <summary>Batches one run takes per phase before it leaves the rest to the next run (inferred; server tuning): a realm
    /// that switches retention on with millions of old rows (issue #667) catches up over a few hourly runs instead of keeping
    /// the shared writer busy for many minutes at once.</summary>
    internal const int MaxBatchesPerRun = 600;

    /// <summary>Space return per run on an <c>auto_vacuum=INCREMENTAL</c> file (inferred; server tuning): steps of 1024 pages
    /// (4 MB at the default page size), at most 64 of them, once more than 1024 pages are free.</summary>
    internal const int VacuumStepPages = 1024, MaxVacuumSteps = 64;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(FirstRun, clock, stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CompactAsync(stoppingToken);
                await ExpireAsync(stoppingToken);
                await ReturnFreePagesAsync(await ReadStatusAsync(), stoppingToken);
                if (LastPagesReturned > 0) await ReadStatusAsync(); // the sizes the metrics show after the pages went back
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is SqliteException or IOException or PersistenceException or InvalidOperationException)
            { LogFailed(log, e); }
            var interval = TimeSpan.FromMinutes(Math.Max(1, options.Value.ReceiptRetention.IntervalMinutes));
            try { await Task.Delay(interval, clock, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Receipts the last run walked past (compacted or not due for compaction); 0 when it found nothing new.</summary>
    internal long LastPassed { get; private set; }
    /// <summary>Mail receipts compacted in the last run.</summary>
    internal long LastMailCompacted { get; private set; }
    /// <summary>Raw economy_entry rows rolled into economy_daily_aggregate and pruned in the last run.</summary>
    internal long LastLedgerEntriesPruned { get; private set; }

    /// <summary>
    /// One run: batches from the stored watermark until the first receipt that is not due yet. Returns how many receipts
    /// were compacted. A run right after another walks nothing, so its cost no longer grows with the realm's age.
    /// </summary>
    internal async Task<long> CompactAsync(CancellationToken ct = default)
    {
        LastPassed = 0;
        LastMailCompacted = 0;
        LastLedgerEntriesPruned = 0;
        var settings = options.Value.ReceiptRetention;
        if (settings.Days <= 0 && settings.LedgerDays <= 0 && settings.MailDays <= 0) return 0;
        var now = clock.GetUtcNow();
        long future = now.Add(FutureMargin).ToUnixTimeMilliseconds();
        int batch = Math.Clamp(settings.BatchSize, 1, MaxBatch);
        long total = 0, passed = 0, misdated = 0, backfilled = 0;
        if (settings.Days > 0)
        {
            long cutoff = now.AddDays(-settings.Days).ToUnixTimeMilliseconds();
            for (int round = 1; ; round++)
            {
                ct.ThrowIfCancellationRequested();
                var result = await accounts.WriteAsync<ReceiptCompactionPlan.Batch>(new ReceiptCompactionPlan(cutoff, future, batch));
                total += result.Compacted;
                passed += result.Passed;
                misdated += result.Future;
                backfilled += result.Backfilled;
                LastPassed = passed;
                if (!result.More || round >= MaxBatchesPerRun) break;
                // Game writes share the single writer: leave it room between batches.
                await Task.Delay(BatchPause, clock, ct);
            }
        }
        if (settings.LedgerDays > 0 || settings.MailDays > 0)
        {
            long ledgerCutoff = settings.LedgerDays > 0 ? now.AddDays(-settings.LedgerDays).ToUnixTimeMilliseconds() : 0;
            long mailCutoff = settings.MailDays > 0 ? now.AddDays(-settings.MailDays).ToUnixTimeMilliseconds() : 0;
            for (int round = 1; ; round++)
            {
                ct.ThrowIfCancellationRequested();
                var retained = await accounts.WriteAsync<EconomyRetentionPlan.Batch>(
                    new EconomyRetentionPlan(ledgerCutoff, mailCutoff, future, batch));
                LastMailCompacted += retained.MailCompacted;
                LastLedgerEntriesPruned += retained.LedgerEntriesPruned;
                if (!retained.More || round >= MaxBatchesPerRun) break;
                await Task.Delay(BatchPause, clock, ct);
            }
        }
        if (total > 0) LogCompacted(log, total, settings.Days);
        if (misdated > 0) LogMisdated(log, misdated);
        if (backfilled > 0) LogBackfilled(log, backfilled);
        if (LastMailCompacted > 0) LogMailCompacted(log, LastMailCompacted, settings.MailDays);
        if (LastLedgerEntriesPruned > 0) LogLedgerPruned(log, LastLedgerEntriesPruned, settings.LedgerDays);
        return total;
    }

    /// <summary>Single-use receipts deleted whole in the last run (<see cref="ReceiptExpiryPlan"/>).</summary>
    internal long LastExpired { get; private set; }

    /// <summary>
    /// Deletes old single-use receipts whole (monster kills, closed quest windows, gathering...), behind the compaction and ledger pruning watermarks, after the longest
    /// retention window (ExpireDays, never before Days, LedgerDays or MailDays). Needs compaction and pruning on.
    /// </summary>
    internal async Task<long> ExpireAsync(CancellationToken ct = default)
    {
        LastExpired = 0;
        var settings = options.Value.ReceiptRetention;
        if (settings.ExpireDays <= 0 || settings.Days <= 0 || settings.LedgerDays <= 0) return 0;
        int days = Math.Max(Math.Max(settings.ExpireDays, settings.Days), Math.Max(settings.LedgerDays, settings.MailDays));
        var now = clock.GetUtcNow();
        long cutoff = now.AddDays(-days).ToUnixTimeMilliseconds(), future = now.Add(FutureMargin).ToUnixTimeMilliseconds();
        int batch = Math.Clamp(settings.BatchSize, 1, MaxBatch);
        HashSet<string> keep;
        try { keep = await accounts.ReadAsync<HashSet<string>>(new DungeonKillSourcesRead()); }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException)
        {
            LogObligationUnreadable(log, e); // which kill it names is unknown: nothing expires this run
            return 0;
        }
        for (int round = 1; ; round++)
        {
            ct.ThrowIfCancellationRequested();
            var result = await accounts.WriteAsync<ReceiptExpiryPlan.Batch>(new ReceiptExpiryPlan(cutoff, now.ToUnixTimeMilliseconds(), future, batch, keep));
            LastExpired += result.Expired;
            if (!result.More || round >= MaxBatchesPerRun) break;
            await Task.Delay(BatchPause, clock, ct);
        }
        if (LastExpired > 0) LogExpired(log, LastExpired, days);
        return LastExpired;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A dungeon reward obligation cannot be read, so no receipt expires this run")]
    private static partial void LogObligationUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} single-use receipts older than {Days} days")]
    private static partial void LogExpired(ILogger logger, long count, int days);

    /// <summary>Where retention stood after its last run (null before the first).</summary>
    internal RetentionStatusRead.Status? LastStatus { get; private set; }
    private DateTimeOffset? _lastStatusUtc;

    /// <summary>Reads where compaction and ledger pruning stand, and warns when a due receipt or leg waits a day past its
    /// window: compaction then lags behind the write rate or is stuck behind a receipt.</summary>
    internal async Task<RetentionStatusRead.Status> ReadStatusAsync()
    {
        var status = await accounts.ReadAsync<RetentionStatusRead.Status>(new RetentionStatusRead());
        (LastStatus, _lastStatusUtc) = (status, clock.GetUtcNow());
        var settings = options.Value.ReceiptRetention;
        if (Overdue(status.OldestUncompactedUtcMs, settings.Days) is { } receiptDays) LogLagging(log, "receipts", receiptDays, settings.Days);
        if (Overdue(status.OldestUnprunedEntryUtcMs, settings.LedgerDays) is { } legDays) LogLagging(log, "ledger legs", legDays, settings.LedgerDays);
        if (Overdue(status.OldestUncompactedMailUtcMs, settings.MailDays) is { } mailDays) LogLagging(log, "mail receipts", mailDays, settings.MailDays);
        return status;
    }

    /// <summary>Pages the last run gave back to the disk.</summary>
    internal long LastPagesReturned { get; private set; }

    /// <summary>Gives the pages retention freed back to the disk, in small writer steps, on a file in incremental
    /// auto-vacuum mode; an older file keeps reusing them until it is shrunk with <c>--vacuum</c>.</summary>
    internal async Task ReturnFreePagesAsync(RetentionStatusRead.Status status, CancellationToken ct = default)
    {
        LastPagesReturned = 0;
        const long IncrementalMode = 2;
        if (status.AutoVacuum != IncrementalMode) return;
        long free = status.FreelistCount;
        for (int step = 0; step < MaxVacuumSteps && free > VacuumStepPages; step++)
        {
            ct.ThrowIfCancellationRequested();
            long left = await accounts.WriteAsync<long>(new IncrementalVacuumPlan(VacuumStepPages));
            LastPagesReturned += Math.Max(0, free - left);
            if (left >= free) break; // nothing moved: another writer reused the pages
            free = left;
            await Task.Delay(BatchPause, clock, ct);
        }
    }

    /// <summary>The age in days of the oldest record behind a watermark when it is more than a day past its window.</summary>
    private double? Overdue(long? oldestUtcMs, int windowDays)
    {
        if (windowDays <= 0 || oldestUtcMs is not { } oldest) return null;
        double age = (clock.GetUtcNow().ToUnixTimeMilliseconds() - oldest) / 86_400_000.0;
        return age > windowDays + 1 ? age : null;
    }

    /// <summary>The <c>retention</c> block of /ro3emu/metrics/persistence. The <c>...SinceWatermark</c> counts include the records
    /// still inside their window, so they never reach 0 on a live realm; the <c>oldest...Hours</c> ages show a backlog.</summary>
    public object Snapshot()
    {
        var s = LastStatus;
        long now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        static double? Hours(long now, long? utcMs) => utcMs is { } t ? Math.Round((now - t) / 3_600_000.0, 1) : null;
        return new
        {
            statusUtc = _lastStatusUtc,
            lastPassed = LastPassed,
            lastLedgerEntriesPruned = LastLedgerEntriesPruned,
            lastMailCompacted = LastMailCompacted,
            lastExpired = LastExpired,
            receiptsSinceCompactionWatermark = s is { } a ? a.LatestSeq - a.CompactedSeq : (long?)null,
            oldestUncompactedReceiptHours = Hours(now, s?.OldestUncompactedUtcMs),
            receiptsSincePruningWatermark = s is { } b ? b.LatestSeq - b.PrunedEntrySeq : (long?)null,
            oldestUnprunedLegHours = Hours(now, s?.OldestUnprunedEntryUtcMs),
            oldestUncompactedMailHours = Hours(now, s?.OldestUncompactedMailUtcMs),
            databaseMegabytes = s is { } c ? Math.Round(c.PageCount * c.PageSize / 1048576.0, 1) : (double?)null,
            freeMegabytes = s is { } d ? Math.Round(d.FreelistCount * d.PageSize / 1048576.0, 1) : (double?)null,
            incrementalVacuum = s?.AutoVacuum == 2,
            lastPagesReturned = LastPagesReturned,
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention lags: the oldest {What} behind the watermark are {Age:F1} days old, "
        + "more than a day past the {Days}-day window")]
    private static partial void LogLagging(ILogger logger, string what, double age, int days);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compacted {Count} mail delivery receipts older than {Days} days")]
    private static partial void LogMailCompacted(ILogger logger, long count, int days);

    [LoggerMessage(Level = LogLevel.Information, Message = "Aggregated and pruned {Count} economy_entry rows older than {Days} days")]
    private static partial void LogLedgerPruned(ILogger logger, long count, int days);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compacted {Count} economic receipts older than {Days} days")]
    private static partial void LogCompacted(ILogger logger, long count, int days);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} economic receipts are dated more than a day ahead of the clock, "
        + "so the clock was wrong when they were written or is wrong now; compaction passed them and kept their data")]
    private static partial void LogMisdated(ILogger logger, long count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped the child results and owner acknowledgements of {Count} receipts compacted by an earlier version")]
    private static partial void LogBackfilled(ILogger logger, long count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Receipt compaction failed; it runs again at the next interval")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
