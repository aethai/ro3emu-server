using Microsoft.Extensions.Options;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Stage C3 (Ro3Emu:FieldKillCheckpoint): the gains of one role's deferred field kills since its last durable state.
/// <see cref="BaseItems"/> and <see cref="BaseProgress"/> are that durable state (every other write flushes the journal
/// first, so memory equalled SQL when the first deferred kill opened it); the sums are what the kills granted, checked
/// against the difference before the checkpoint writes it (CharacterInventoryService.FieldGains).
/// </summary>
internal sealed class FieldGainsJournal(GameSession session, long roleId)
{
    /// <summary>A role part the deferred kills changed in memory (Codex counts, Monster Hunt, Bonus Time): the checkpoint
    /// writes what <see cref="Capture"/> returns and then runs its acknowledgement (the part's persisted marker);
    /// <see cref="Released"/> runs when the journal is cleared (written, or its role has left).</summary>
    internal sealed record Part(string Column, Func<(byte[] Bytes, Action Written)> Capture, Action? Released = null);

    internal GameSession Session { get; } = session;
    internal long RoleId { get; } = roleId;
    /// <summary>A durable row as the journal opened, by its stack and <see cref="InvItem.PersistedFingerprint"/>; whether it
    /// was plain (the only rows a deferred kill may grow). Copying every row of an aged bag per open was the largest gen0
    /// survivor of a 300-player soak: the checkpoint rebuilds a grown row's base from the live row and this stack.</summary>
    internal readonly record struct BaseRow(int Stack, ulong Fingerprint, bool Plain);
    internal Dictionary<long, BaseRow> BaseItems { get; private set; } = [];
    internal RoleProgress? BaseProgress { get; private set; }
    /// <summary>Granted goods by item/currency entry (Base/Job EXP items excluded), summed over the deferred kills.</summary>
    internal Dictionary<int, long> Goods { get; } = [];
    internal long BaseExp { get; private set; }
    internal long JobExp { get; private set; }
    internal int Kills { get; private set; }
    internal long OpenedMs { get; private set; }
    internal long DueMs { get; private set; }
    /// <summary>Bumped by every deferred kill: a check that read the role's revisions also reads this (they do not move).</summary>
    internal long Version { get; private set; }
    /// <summary>Writers outside the character lock that hold deferral off while they capture and write.</summary>
    internal int Holds { get; set; }
    /// <summary>Open: memory holds gains SQL does not (kills, or a party share's EXP alone).</summary>
    internal bool Dirty => BaseProgress != null;
    /// <summary>A checkpoint failed: these gains are never written. The role reloads from SQL; until it has left, no
    /// other write of its inventory or progress is admitted (AccountStore keeps it marked).</summary>
    internal bool Abandoned { get; private set; }
    internal void Abandon() => Abandoned = true;
    /// <summary>A write of this journal is queued or was refused: no more kills join it (they are written on their own,
    /// after it), so a slow writer cannot stretch the window a crash may lose.</summary>
    internal bool Sealed { get; set; }
    /// <summary>Writes the journal as one checkpoint; the caller holds the character lock (CharacterInventoryService).</summary>
    internal Func<FieldGainsJournal, Task>? Writer { get; set; }

    internal Task FlushLockedAsync() => Abandoned
        ? Task.FromException(new InvalidOperationException("The role's field gains were abandoned; it reloads."))
        : Dirty ? Writer!(this) : Task.CompletedTask;

    /// <summary>The parts touched since the journal opened, by column.</summary>
    internal Dictionary<string, Part> Parts { get; } = new(StringComparer.Ordinal);
    /// <summary>The Codex as it stood before the first deferred kill counted in it, and the kills counted per NPC since.</summary>
    internal Romsg.DBLibraryInfo? LibraryBase { get; set; }
    internal Dictionary<int, int> LibraryKills { get; } = [];
    /// <summary>Told when a part is first touched (the store guard then covers its column too).</summary>
    internal Action<FieldGainsJournal>? PartsChanged { get; set; }

    internal void Touch(Part part)
    {
        if (!Parts.TryAdd(part.Column, part)) return;
        PartsChanged?.Invoke(this);
    }

    internal void Open(IReadOnlyList<InvItem> baseItems, Func<InvItem, bool> plain, RoleProgress baseProgress, long nowMs, int intervalMs)
    {
        if (Dirty) throw new InvalidOperationException("The field gains journal is already open.");
        // The checkpoint only reads this index while the journal is dirty. Reuse its value-only
        // buffers for the next window of the same role, without keeping any item references.
        BaseItems.EnsureCapacity(baseItems.Count);
        try
        {
            foreach (var item in baseItems)
                BaseItems.Add(item.Guid, new(item.Stack, InvItem.PersistedFingerprint(item), plain(item)));
        }
        catch
        {
            ClearRows();
            throw;
        }
        BaseProgress = baseProgress;
        // Spread the roles' due times so a crowd that started together does not write in one burst.
        long interval = Math.Max(1, intervalMs);
        (OpenedMs, DueMs) = (nowMs, nowMs + interval * 3 / 4 + Random.Shared.NextInt64(Math.Max(1, interval / 2)));
    }

    /// <summary>A refused write (queue full) retries at <paramref name="dueMs"/>; the overdue rule still counts from
    /// <see cref="OpenedMs"/>.</summary>
    internal void Postpone(long dueMs) => (DueMs, Sealed) = (dueMs, true);

    internal void Add(IEnumerable<(int Entry, long Count)> goods, long baseExp, long jobExp)
    {
        foreach (var (entry, count) in goods) Goods[entry] = checked(Goods.GetValueOrDefault(entry) + count);
        BaseExp = checked(BaseExp + baseExp);
        JobExp = checked(JobExp + jobExp);
        Kills++;
        Version++;
    }

    /// <summary>EXP a party member's share of a field kill brought (no kill of its own).</summary>
    internal void AddExp(long baseExp, long jobExp)
    {
        if (!Dirty) throw new InvalidOperationException("EXP joins an open field gains journal only.");
        (BaseExp, JobExp) = (checked(BaseExp + baseExp), checked(JobExp + jobExp));
        Version++;
    }

    /// <summary>A good the kills' follow-up granted into an open journal (a kill's Pass EXP): no kill of its own.</summary>
    internal void AddGoods(int entry, long count)
    {
        if (!Dirty) throw new InvalidOperationException("Goods join an open field gains journal only.");
        Goods[entry] = checked(Goods.GetValueOrDefault(entry) + count);
        Version++;
    }

    private void ClearRows()
    {
        if (BaseItems.EnsureCapacity(0) > 2048) BaseItems = [];
        else BaseItems.Clear();
    }

    internal void Clear()
    {
        ClearRows();
        BaseProgress = null;
        Goods.Clear();
        foreach (var part in Parts.Values) part.Released?.Invoke();
        Parts.Clear();
        LibraryBase = null;
        LibraryKills.Clear();
        (BaseExp, JobExp, Kills, OpenedMs, DueMs, Sealed) = (0, 0, 0, 0, 0, false);
        Version++;
    }
}

/// <summary>A deferrable kill turned out to need its own write while the role's journal is dirty: the reward undoes its
/// stages, writes the journal and stages the kill again (RewardService.CommitKillAsync).</summary>
internal sealed class FieldJournalFirstException() : Exception("The field journal is written before this kill.");

/// <summary>
/// Stage C3: writes due field-kill checkpoints, and the barrier other writers use. A role's checkpoint runs under its
/// character lock: <see cref="CharacterService.LockAsync"/> flushes a dirty journal before its caller proceeds (unless the
/// caller only presents or syncs), and writers that do not take that lock call <see cref="HoldAsync"/> first.
/// </summary>
public sealed class FieldGainsService(IOptions<ServerOptions> options, GameLoop loop, TimeProvider clock, AccountStore accounts)
    : IShardTicker
{
    private readonly TaskCompletionSource _primed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _priming;
    /// <summary>The roles with an open journal, per loop (a session that moved is handed to its new loop).</summary>
    private readonly ShardLocal<HashSet<GameSession>> _dirty = new(loop, () => []);
    private readonly ShardLocal<List<GameSession>> _due = new(loop, () => []);
    private long _sequence;

    internal FieldKillCheckpointOptions Options => options.Value.FieldKillCheckpoint;
    internal long NowMs => clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>A checkpoint sequence unique in this process run (FieldCheckpointKey also carries the run).</summary>
    internal long NextSequence() => Interlocked.Increment(ref _sequence);

    internal void Opened(GameSession session)
    {
        loop.Shards?.Touch(session, "dirty");
        var dirty = _dirty.For(session);
        lock (dirty) dirty.Add(session);
    }

    /// <summary>The journal was written or abandoned. A copy left on a loop the session has left is dropped by that
    /// loop's next step (its journal is no longer dirty).</summary>
    internal void Closed(GameSession session)
    {
        var dirty = _dirty.For(session);
        lock (dirty) dirty.Remove(session);
    }

    /// <summary>Tests: the first guid block is in hand (fetched at the first tick when checkpoints are on).</summary>
    internal Task PrimedForTest => _primed.Task;

    public TimeSpan Interval => TimeSpan.Zero;

    public void Tick(GameTime time) => loop.TickShards(this, time);

    public void Tick(GameTime time, ShardView shard)
    {
        if (shard.IsWorld && !_priming && Options.Enabled)
        {
            _priming = true;
            // The first kills that create a row find guids in hand instead of being written on their own.
            var guids = accounts.ItemGuids;
            guids.Prime();
            guids.PendingRefill.ContinueWith(_ => _primed.TrySetResult(), TaskScheduler.Default);
        }
        long now = NowMs;
        var dirty = _dirty[shard.Shard];
        var due = _due[shard.Shard];
        lock (dirty)
        {
            if (dirty.Count == 0) return;
            foreach (var session in dirty)
            {
                // Moved to another loop since the journal opened: handed over below, without this loop reading it.
                if ((loop.Shards?.ShardOf(session) ?? LoopShards.World) != shard.Shard) due.Add(session);
                // A full journal is due at once, unless a refused write already set its retry time.
                else if (session.FieldGains is not { Dirty: true } journal || journal.DueMs <= now || !journal.Sealed && journal.Kills >= Options.MaxKills)
                    due.Add(session);
            }
            foreach (var session in due) dirty.Remove(session);
        }
        try
        {
            foreach (var session in due)
            {
                int owner = loop.Shards?.ShardOf(session) ?? LoopShards.World;
                if (owner != shard.Shard)
                {
                    var moved = _dirty[owner];
                    lock (moved) moved.Add(session);
                }
                else if (session.FieldGains is { Dirty: true, Abandoned: false } journal)
                {
                    journal.Sealed = true;
                    loop.PostOwned(session, () => Started(FlushAsync(session)), "field checkpoint");
                }
            }
        }
        finally { due.Clear(); }
    }

    /// <summary>Tests: each due checkpoint the ticker started.</summary>
    internal Action<Task>? FlushStartedForTest { get; set; }

    private Task Started(Task flush)
    {
        FlushStartedForTest?.Invoke(flush);
        return flush;
    }

    /// <summary>Takes the character lock, whose barrier writes the journal. A failed write re-arms the timer.</summary>
    private async Task FlushAsync(GameSession session)
    {
        // The writer has logged a failure and either re-armed the journal for a retry or abandoned it; a role that left
        // is written by its cleanup.
        try { using var held = await CharacterService.LockAsync(session); }
        catch (Exception)
        {
            if (session.FieldGains is { Dirty: true, Abandoned: false }) Opened(session);
        }
    }

    /// <summary>
    /// Barrier for a writer that does not take the character lock (market, daily rollover, guild gates holding the state
    /// lock themselves): writes the role's journal now and keeps new kills from deferring until the hold is disposed, so
    /// what the writer captures from memory is what SQL holds.
    /// </summary>
    internal static async Task<IDisposable> HoldAsync(GameSession session)
    {
        if (session.Role is not { } role) return NoHold.Instance;
        // Created even when nothing is deferred yet, so that a kill during the hold sees it.
        if (session.FieldGains is not { } journal || journal.RoleId != role.Id)
        {
            if (session.FieldGains is { Dirty: true }) throw new InvalidOperationException("Another role's field gains are not written.");
            session.FieldGains = journal = new FieldGainsJournal(session, role.Id);
        }
        journal.Holds++;
        var hold = new Hold(journal);
        try
        {
            await FlushNowAsync(session);
            return hold;
        }
        catch { hold.Dispose(); throw; }
    }

    /// <summary>How long a writer outside the character gate waits for it to write a dirty journal: another flow holding the
    /// gate may itself wait on a gate this writer holds (Bonus Time), so the wait ends in a refusal instead of a deadlock.</summary>
    internal static readonly TimeSpan FlushPatience = TimeSpan.FromSeconds(5);

    /// <summary>Writes the role's journal now: directly when this flow holds the character gate, else under the gate,
    /// waiting at most <see cref="FlushPatience"/> (then a TimeoutException refuses the caller).</summary>
    internal static async Task FlushNowAsync(GameSession session)
    {
        if (session.FieldGains is not { Dirty: true } journal) return;
        if (CharacterService.HoldsStateLock(session)) { await journal.FlushLockedAsync(); return; }
        using var patience = new CancellationTokenSource(FlushPatience);
        IDisposable held;
        try { held = await CharacterService.LockAsync(session, cancellation: patience.Token); }
        catch (OperationCanceledException) when (patience.IsCancellationRequested)
        {
            throw new TimeoutException("The character gate stayed busy; the role's field kills were not written.");
        }
        held.Dispose();
    }

    /// <summary>Runs <paramref name="work"/> under <see cref="HoldAsync"/>.</summary>
    internal static async Task WithHoldAsync(GameSession session, Func<Task> work)
    {
        using var hold = await HoldAsync(session);
        await work();
    }

    /// <summary><see cref="HoldAsync"/> for each of <paramref name="sessions"/>, released together.</summary>
    internal static async Task<IDisposable> HoldAllAsync(IEnumerable<GameSession> sessions)
    {
        var holds = new Holds();
        try
        {
            foreach (var session in sessions.Distinct().ToArray())
            {
                // A player already leaving is written by its own cleanup; the caller's admission drops it.
                try { holds.Add(await HoldAsync(session)); }
                catch (OperationCanceledException) { }
            }
        }
        catch { holds.Dispose(); throw; }
        return holds;
    }

    private sealed class Holds : List<IDisposable>, IDisposable
    {
        public void Dispose() { foreach (var hold in this) hold.Dispose(); }
    }

    private sealed class Hold(FieldGainsJournal journal) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            journal.Holds--;
        }
    }

    private sealed class NoHold : IDisposable
    {
        internal static readonly NoHold Instance = new();
        public void Dispose() { }
    }
}
