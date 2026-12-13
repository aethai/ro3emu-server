namespace Ro3Emu.Server.Game;

/// <summary>
/// Cancellable, replaceable wall-clock deadlines for game-loop work. The loop owns all methods and
/// callbacks; callers outside the loop marshal through GameLoop.InvokeAsync. Unlike a timer per
/// player through GameLoop.Schedule, removing an entry here also removes its callback immediately.
/// Only a bounded number of due entries is posted on each game-loop tick. Publication can be
/// several ticks late under load; callbacks receive their original due instant, while services
/// continue to check eligibility against the configured boundary.
/// A session's deadlines live on the session (one slot, so one Deadlines per session) and its callbacks are posted on the
/// loop that owns the session; the due queue and the global deadlines stay with the world loop.
/// With Loops:Threads every session loop sets and cancels its sessions' entries while the world's loop takes the due
/// ones, so the shared queue, live set, global table and generation counter are kept under <see cref="_sync"/>; an
/// owner's entries are its session's loop's own.
/// </summary>
public sealed class Deadlines : IGameTicker, IDisposable
{
    private readonly GameLoop _loop;
    private readonly TimeProvider _clock;
    private readonly int _perTickLimit;
    private static readonly SessionSlot<Owner> OwnerSlot = new(clearOnRoleReset: false);
    private readonly Dictionary<string, Entry> _global = new(StringComparer.Ordinal);
    private readonly SortedSet<Entry> _due = new(EntryComparer.Instance);
    /// <summary>Every session and global entry not finished or cancelled yet (waiting or posted).</summary>
    private readonly HashSet<Entry> _live = [];
    /// <summary>The one record every detached session holds: it carries no session and no entries.</summary>
    private readonly Owner _detached;
    private long _nextGeneration;
    private readonly Lock _sync = new();
    private int _disposed;
    private readonly TaskCompletionSource _disposalComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task DisposalComplete => _disposalComplete.Task;

    public Deadlines(GameLoop loop, TimeProvider? clock = null, int perTickLimit = 4)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(perTickLimit);
        _loop = loop;
        _clock = clock ?? TimeProvider.System;
        _perTickLimit = perTickLimit;
        _detached = new Owner(this, null, 0) { Detached = true };
    }

    /// <summary>Explicitly begin a new attachment, invalidating any work from the previous one.</summary>
    public void Attach(GameSession session)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        DetachEntries(session);
        session.SetSlot(OwnerSlot, new Owner(this, session, NextGeneration()));
    }

    /// <summary>Invalidate all work and release this connection, including queued callbacks.</summary>
    public void Detach(GameSession session)
    {
        DetachEntries(session);
        session.SetSlot(OwnerSlot, _detached);
    }

    /// <summary>
    /// Replace one service deadline for a session. A never-attached session attaches on first use,
    /// so isolated service tests work; an explicitly detached session must be reattached explicitly.
    /// Use the session argument in the callback instead of closing over the session.
    /// After each await, check IsCurrent(session, lease) before changing role state.
    /// A default lease means the session was detached and no deadline was installed.
    /// <paramref name="realmScope"/> runs the callback on the world's loop, which then reads and ends the owner's entries
    /// there: with Loops:Threads only for a session whose entries no other loop touches meanwhile (no caller uses it).
    /// </summary>
    public DeadlineLease Set(GameSession session, string key, DateTimeOffset dueUtc,
        Func<GameSession, DateTimeOffset, DeadlineLease, CancellationToken, Task> callback, bool realmScope = false,
        bool callbackOwnsScope = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(callback);
        if (realmScope && callbackOwnsScope)
            throw new ArgumentException("A deadline cannot request both a realm scope and a callback-owned scope.");
        if (AttachedOrNew(session) is not { } owner) return default;
        if (owner.Entries.Remove(key, out var old)) CancelEntry(old);
        var lease = new DeadlineLease(owner.Generation, NextGeneration(), session.Role?.Id,
            session.AccountEntitySerial, key, false);
        var entry = new Entry(dueUtc, lease.ScheduleGeneration, owner, key, lease, callback, null)
        { RealmScope = realmScope, CallbackOwnsScope = callbackOwnsScope };
        owner.Entries.Add(key, entry);
        lock (_sync)
        {
            _due.Add(entry);
            _live.Add(entry);
        }
        return lease;
    }

    public void Cancel(GameSession session, string key)
    {
        if (Attached(session) is { } owner && owner.Entries.Remove(key, out var entry))
            CancelEntry(entry);
    }

    /// <summary>Replace one process-wide deadline, sharing the same due-work quota.</summary>
    public DeadlineLease SetGlobal(string key, DateTimeOffset dueUtc,
        Func<DateTimeOffset, DeadlineLease, CancellationToken, Task> callback)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(callback);
        var lease = new DeadlineLease(0, NextGeneration(), null, 0, key, true);
        var entry = new Entry(dueUtc, lease.ScheduleGeneration, null, key, lease, null, callback);
        Entry? old;
        lock (_sync)
        {
            _global.Remove(key, out old);
            _global[key] = entry;
            _due.Add(entry);
            _live.Add(entry);
        }
        if (old != null) CancelEntry(old);
        return lease;
    }

    public void CancelGlobal(string key)
    {
        Entry? entry;
        lock (_sync) _global.Remove(key, out entry);
        if (entry != null) CancelEntry(entry);
    }

    /// <summary>Capture the current attachment and role before awaiting a service gate.</summary>
    public DeadlineLease Capture(GameSession session)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (AttachedOrNew(session) is not { } owner) return default;
        return new DeadlineLease(owner.Generation, 0, session.Role?.Id, session.AccountEntitySerial, null, false);
    }

    /// <summary>True only for the same attachment, role and (when present) latest service schedule.</summary>
    public bool IsCurrent(GameSession session, DeadlineLease lease)
    {
        if (Volatile.Read(ref _disposed) != 0 || lease.IsGlobal || lease.AttachmentGeneration == 0 ||
            Attached(session) is not { } owner || owner.Generation != lease.AttachmentGeneration ||
            session.Role?.Id != lease.RoleId || session.AccountEntitySerial != lease.AccountEntitySerial)
            return false;
        return lease.Key == null ||
            (owner.Entries.TryGetValue(lease.Key, out var entry) &&
             entry.Generation == lease.ScheduleGeneration && !entry.Cancellation.IsCancellationRequested);
    }

    public bool IsGlobalCurrent(DeadlineLease lease)
    {
        if (Volatile.Read(ref _disposed) != 0 || !lease.IsGlobal || lease.Key == null) return false;
        Entry? entry;
        lock (_sync) _global.TryGetValue(lease.Key, out entry);
        return entry != null && entry.Generation == lease.ScheduleGeneration && !entry.Cancellation.IsCancellationRequested;
    }

    public void Tick(GameTime time)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var now = _clock.GetUtcNow();
        for (var i = 0; i < _perTickLimit && TakeDue(now) is { } entry; i++)
        {
            // A session's callback runs on the session's loop; a global or realm-scoped one stays on the world's.
            if (entry.Owner?.Session is { } session && !entry.RealmScope) _loop.PostOn(session, () => RunAsync(entry));
            else _loop.PostOnWorld(() => RunAsync(entry));
        }
    }

    private Entry? TakeDue(DateTimeOffset now)
    {
        lock (_sync)
        {
            if (_due.Count == 0 || _due.Min!.DueUtc > now) return null;
            var entry = _due.Min;
            _due.Remove(entry);
            return entry;
        }
    }

    private long NextGeneration() => Interlocked.Increment(ref _nextGeneration);

    /// <summary>Number of live scheduled entries, including work posted but not yet completed.</summary>
    public int Count { get { lock (_sync) return _live.Count; } }

    internal int WaitingCount { get { lock (_sync) return _due.Count; } }

    internal DateTimeOffset? ScheduledDue(GameSession session, string key) =>
        Attached(session) is { } owner && owner.Entries.TryGetValue(key, out var entry)
            ? entry.DueUtc : null;

    internal DeadlineLease? ScheduledLease(GameSession session, string key) =>
        Attached(session) is { } owner && owner.Entries.TryGetValue(key, out var entry)
            ? entry.Lease : null;

    // Test-only completion observation; the exact lease excludes older callbacks with the same key.
    internal Action<DeadlineLease>? CallbackCompletedForTest { get; set; }

    /// <summary>The session's attachment, attaching a never-attached session; null for a detached one.</summary>
    private Owner? AttachedOrNew(GameSession session)
    {
        if (OwnerOf(session) is { } owner) return owner.Detached ? null : owner;
        owner = new Owner(this, session, NextGeneration());
        session.SetSlot(OwnerSlot, owner);
        return owner;
    }

    /// <summary>The session's owner record (attached or detached), refusing one of another Deadlines: the slot is
    /// shared by every instance, so a session must stay with one.</summary>
    private Owner? OwnerOf(GameSession session)
    {
        var owner = session.GetSlot(OwnerSlot);
        if (owner != null && !ReferenceEquals(owner.Store, this))
            throw new InvalidOperationException("The session's deadlines belong to another Deadlines instance.");
        return owner;
    }

    private Owner? Attached(GameSession session) => OwnerOf(session) is { Detached: false } owner ? owner : null;

    private async Task RunAsync(Entry entry)
    {
        var owner = entry.Owner;
        try
        {
            if (entry.Cancellation.IsCancellationRequested) return;
            var session = owner?.Session;
            // The callbacks are read once: a cancel on another loop clears them (ClearEntry) while this runs.
            var sessionCallback = entry.SessionCallback;
            var globalCallback = entry.GlobalCallback;
            if (session != null && sessionCallback != null && IsCurrent(session, entry.Lease))
            {
                try
                {
                    if (entry.CallbackOwnsScope && _loop.Owners is { } owners)
                        await owners.RunRuntimeAsync("deadline/" + entry.Key, async () =>
                        {
                            if (IsCurrent(session, entry.Lease))
                                await sessionCallback(session, entry.DueUtc, entry.Lease, entry.Cancellation.Token);
                        });
                    else
                    {
                        using var scope = _loop.Owners == null ? null : await _loop.Owners.EnterAsync("deadline/" + entry.Key,
                            entry.RealmScope ? Ownership.ReservationKey.Realm : Ownership.ReservationKey.Role(session.Role!.Id));
                        if (IsCurrent(session, entry.Lease))
                            await sessionCallback(session, entry.DueUtc, entry.Lease, entry.Cancellation.Token);
                    }
                }
                catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested) { }
            }
            else if (globalCallback != null && IsGlobalCurrent(entry.Lease))
            {
                try
                {
                    using var scope = _loop.Owners == null ? null : await _loop.Owners.EnterAsync("deadline/" + entry.Key,
                        Ownership.ReservationKey.Realm);
                    if (IsGlobalCurrent(entry.Lease)) await globalCallback(entry.DueUtc, entry.Lease, entry.Cancellation.Token);
                }
                catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested) { }
            }
        }
        finally
        {
            if (owner != null && owner.Entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
                owner.Entries.Remove(entry.Key);
            lock (_sync)
            {
                if (owner == null && _global.TryGetValue(entry.Key, out var global) && ReferenceEquals(global, entry))
                    _global.Remove(entry.Key);
                _live.Remove(entry);
            }
            ClearEntry(entry);
            CallbackCompletedForTest?.Invoke(entry.Lease);
        }
    }

    private void DetachEntries(GameSession session)
    {
        if (Attached(session) is not { } owner) return;
        session.SetSlot(OwnerSlot, null);
        foreach (var entry in owner.Entries.Values.ToArray()) CancelEntry(entry);
        owner.Entries.Clear();
        owner.Session = null;
    }

    private void CancelEntry(Entry entry)
    {
        lock (_sync)
        {
            _due.Remove(entry);
            _live.Remove(entry);
        }
        entry.Cancellation.Cancel();
        ClearEntry(entry);
    }

    private static void ClearEntry(Entry entry)
    {
        entry.Owner = null;
        entry.SessionCallback = null;
        entry.GlobalCallback = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            // While accepting, ticker removal and collection teardown execute together on the
            // game loop. After quiesce no new ticks run, but an admitted callback may still finish.
            if (_loop.TryRemove(this, CompleteClear)) return;
        }
        catch
        {
            DeferClearUntilWorkerExited();
            throw;
        }
        DeferClearUntilWorkerExited();
    }

    private void DeferClearUntilWorkerExited()
    {
        if (_loop.IsOnLoop || !_loop.IsWorkerActive) CompleteClear();
        else _ = _loop.WorkerExited.ContinueWith(_ => CompleteClear(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void CompleteClear()
    {
        try
        {
            ClearEntries();
            _disposalComplete.TrySetResult();
        }
        catch (Exception e)
        {
            _loop.ReportCleanupFailure("deadline disposal: " + e);
            _disposalComplete.TrySetException(e);
        }
    }

    private void ClearEntries()
    {
        // Every owner with work loses it and its session; an owner without entries stays on its session, fenced by
        // the disposal (IsCurrent, Set, Capture and Attach check it).
        Entry[] live;
        lock (_sync) live = [.. _live];
        foreach (var entry in live)
        {
            if (entry.Owner is { } owner) { owner.Entries.Clear(); owner.Session = null; }
            CancelEntry(entry);
        }
        lock (_sync)
        {
            _global.Clear();
            _live.Clear();
        }
    }

    private sealed class Owner(Deadlines store, GameSession? session, long generation)
    {
        public Deadlines Store { get; } = store;
        /// <summary>Explicitly detached: no deadline is installed until the session is attached again.</summary>
        public bool Detached { get; init; }
        public GameSession? Session = session;
        public long Generation { get; } = generation;
        public Dictionary<string, Entry> Entries { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Entry(DateTimeOffset dueUtc, long generation, Owner? owner, string key,
        DeadlineLease lease,
        Func<GameSession, DateTimeOffset, DeadlineLease, CancellationToken, Task>? sessionCallback,
        Func<DateTimeOffset, DeadlineLease, CancellationToken, Task>? globalCallback)
    {
        public DateTimeOffset DueUtc { get; } = dueUtc;
        public bool RealmScope { get; init; }
        public bool CallbackOwnsScope { get; init; }
        public long Generation { get; } = generation;
        public Owner? Owner = owner;
        public string Key { get; } = key;
        public DeadlineLease Lease { get; } = lease;
        public CancellationTokenSource Cancellation { get; } = new();
        public Func<GameSession, DateTimeOffset, DeadlineLease, CancellationToken, Task>? SessionCallback = sessionCallback;
        public Func<DateTimeOffset, DeadlineLease, CancellationToken, Task>? GlobalCallback = globalCallback;
    }

    private sealed class EntryComparer : IComparer<Entry>
    {
        public static EntryComparer Instance { get; } = new();
        public int Compare(Entry? x, Entry? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            var byDue = x.DueUtc.CompareTo(y.DueUtc);
            return byDue != 0 ? byDue : x.Generation.CompareTo(y.Generation);
        }
    }
}

/// <summary>Attachment, role and optional service-schedule generation captured before asynchronous work.</summary>
public readonly record struct DeadlineLease(
    long AttachmentGeneration, long ScheduleGeneration, long? RoleId, int AccountEntitySerial,
    string? Key, bool IsGlobal);
