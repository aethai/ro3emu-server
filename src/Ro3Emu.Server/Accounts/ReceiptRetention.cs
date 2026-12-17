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

    /// <summary>How long one batch may keep the writer (inferred; server tuning): a game write that arrives meanwhile waits
    /// for it, so it stays near group commit's 25 ms however slow the disk is.</summary>
    internal static readonly TimeSpan TargetBatch = TimeSpan.FromMilliseconds(20);

    /// <summary>The size a phase's first batch takes (inferred; server tuning).</summary>
    internal const int FirstBatch = 16;

    /// <summary>A date this far ahead of the clock is a wrong clock, not a young receipt.</summary>
    private static readonly TimeSpan FutureMargin = TimeSpan.FromDays(1);

    /// <summary>Most receipts in one writer transaction: about 20 ms on a desktop disk (500, the default, about 10 ms; 10000
    /// measured 240 ms). That stays near group commit's 25 ms, the time other game writes are ready to wait.</summary>
    internal const int MaxBatch = 1000;

    /// <summary>How much one run takes per phase before it leaves the rest to the next run (inferred; server tuning): the rows
    /// of this many full batches (or <see cref="PhaseBudget"/>), so a realm that switches retention on with millions of old
    /// rows (issue #667) catches up over a few hourly runs, and batches shrunk on a slow disk do not slow the catch-up down.</summary>
    internal const int MaxBatchesPerRun = 600;

    /// <summary>Space return per run on an <c>auto_vacuum=INCREMENTAL</c> file (inferred; server tuning): steps of 1024 pages
    /// (4 MB at the default page size), at most 64 steps' worth of pages, once more than 1024 pages are free.</summary>
    internal const int VacuumStepPages = 1024, MaxVacuumSteps = 64;

    /// <summary>The share of the file kept free rather than given back (inferred; server tuning). Compaction frees about an
    /// hour's worth of receipt pages every hour and new receipts fill them again: giving all of them back would move the
    /// file's tail into the holes and truncate it each run, only for the next hour's receipts to grow it again.</summary>
    internal const int FreeReservePercent = 10;

    /// <summary>The free pages a run leaves in the file: <see cref="FreeReservePercent"/> of it.</summary>
    internal static long ReservePages(RetentionStatusRead.Status status) => status.PageCount * FreeReservePercent / 100;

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
            var pace = Pacer(batch);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var result = await pace.RunAsync<ReceiptCompactionPlan.Batch>(size => new ReceiptCompactionPlan(cutoff, future, size), ct);
                total += result.Compacted;
                passed += result.Passed;
                misdated += result.Future;
                backfilled += result.Backfilled;
                LastPassed = passed;
                if (!result.More || pace.Spent) break;
                await pace.PauseAsync(ct);
            }
        }
        if (settings.LedgerDays > 0 || settings.MailDays > 0)
        {
            long ledgerCutoff = settings.LedgerDays > 0 ? now.AddDays(-settings.LedgerDays).ToUnixTimeMilliseconds() : 0;
            long mailCutoff = settings.MailDays > 0 ? now.AddDays(-settings.MailDays).ToUnixTimeMilliseconds() : 0;
            var pace = Pacer(batch);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var retained = await pace.RunAsync<EconomyRetentionPlan.Batch>(
                    size => new EconomyRetentionPlan(ledgerCutoff, mailCutoff, future, size), ct);
                LastMailCompacted += retained.MailCompacted;
                LastLedgerEntriesPruned += retained.LedgerEntriesPruned;
                if (!retained.More || pace.Spent) break;
                await pace.PauseAsync(ct);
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
        var pace = Pacer(batch);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var result = await pace.RunAsync<ReceiptExpiryPlan.Batch>(size => new ReceiptExpiryPlan(cutoff, now.ToUnixTimeMilliseconds(), future, size, keep), ct);
            LastExpired += result.Expired;
            if (!result.More || pace.Spent) break;
            await pace.PauseAsync(ct);
        }
        if (LastExpired > 0) LogExpired(log, LastExpired, days);
        return LastExpired;
    }

    private BatchPacer Pacer(int largest, int batches = MaxBatchesPerRun) => new(accounts, clock, largest, (long)largest * batches);

    /// <summary>Wall time one phase of a run may take (inferred; server tuning): on a slow disk, where batches shrink to a
    /// few rows, a run still stops and leaves the rest to the next one.</summary>
    internal static readonly TimeSpan PhaseBudget = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Runs one phase's batches on the writer's background lane (they start only when no game write is queued) and sizes
    /// them by time: a batch that took longer than <see cref="TargetBatch"/> shrinks the next one in proportion, a quick one
    /// doubles it up to the configured size. Between batches it waits at least as long as the last one took, so retention
    /// never has more than half the writer. On a cold file on a slow disk (#692, a 4 GB realm) a 500-receipt batch took
    /// seconds and every write of a login waited behind one.
    /// </summary>
    internal sealed class BatchPacer(AccountStore accounts, TimeProvider clock, int largest, long rowsPerRun)
    {
        private readonly long _started = clock.GetTimestamp();
        private long _requested;

        /// <summary>The phase used its share of the run: as many rows as its configured batches would hold (the cap counts
        /// rows, not batches, so shrunken batches still catch up), or <see cref="PhaseBudget"/>.</summary>
        internal bool Spent => _requested >= rowsPerRun || clock.GetElapsedTime(_started) >= PhaseBudget;

        // A run starts small and doubles while batches stay quick: the first one on a cold file must not be the slow one.
        internal int Size { get; private set; } = Math.Clamp(FirstBatch, 1, Math.Max(1, largest));

        internal async Task<T> RunAsync<T>(Func<int, Persistence.DbPlan> plan, CancellationToken ct)
        {
            // The time the batch held the writer, not the time it waited for an idle one.
            TimeSpan held = TimeSpan.Zero;
            _requested += Size;
            T result = await accounts.WriteInBackgroundAsync<T>(plan(Size), ran => held = ran);
            _took = held;
            Size = Next(Size, _took, largest);
            return result;
        }

        private TimeSpan _took;

        /// <summary>The wait before the next batch: as long as the last one took, at least <see cref="BatchPause"/>.</summary>
        internal Task PauseAsync(CancellationToken ct) => Task.Delay(_took > BatchPause ? _took : BatchPause, clock, ct);

        internal static int Next(int size, TimeSpan took, int largest) =>
            took > TargetBatch ? Math.Max(1, (int)(size * (TargetBatch / took)))
            : took < TargetBatch / 2 ? (int)Math.Min(largest, size * 2L) : size;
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
        long free = status.FreelistCount, reserve = ReservePages(status);
        var pace = Pacer(VacuumStepPages, MaxVacuumSteps);
        while (!pace.Spent && free - reserve > VacuumStepPages)
        {
            ct.ThrowIfCancellationRequested();
            long left = await pace.RunAsync<long>(size => new IncrementalVacuumPlan((int)Math.Min(size, free - reserve)), ct);
            LastPagesReturned += Math.Max(0, free - left);
            if (left >= free) break; // nothing moved: another writer reused the pages
            free = left;
            await pace.PauseAsync(ct);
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
