using System.Collections.Concurrent;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game.Ownership;

/// <summary>Loop-owned role identities and migration reservations; SessionRegistry remains a connection directory.</summary>
public sealed partial class OwnerRegistry
{
    private readonly GameLoop _loop;
    internal GameLoop Loop => _loop;
    private readonly RoleStore _roles;
    private readonly ILogger<OwnerRegistry>? _log;
    private long _rolesInRecovery;
    /// <summary>Roles that cannot log in again until a restart (RoleOwnerState.RecoveryRequired). Any thread may read it.</summary>
    public long RolesInRecovery => Interlocked.Read(ref _rolesInRecovery);
    // Stage E2.3: the loop's lanes use one registry from their own threads. Ids and counters are interlocked, the maps
    // concurrent, the queue-age pair under the wait table's lock; a role owner itself changes only under its role key.
    private readonly ConcurrentDictionary<long, RoleOwner> _rolesById = [];
    private long _operation, _admissionSequence;
    private long NextOperation() => Interlocked.Increment(ref _operation);
    private long NextAdmission() => Interlocked.Increment(ref _admissionSequence);
    public ReservationCoordinator Reservations { get; } = new();
    private long _deferred, _realmScopes, _runtimeIntents, _handovers, _handoverConflicts;
    public long Deferred => Interlocked.Read(ref _deferred);
    public double MaxQueueAgeMs { get { lock (_waitByOrigin) return _maxQueueAgeMs; } }
    public double TotalQueueWaitMs { get { lock (_waitByOrigin) return _totalQueueWaitMs; } }
    private double _maxQueueAgeMs, _totalQueueWaitMs;
    public long RealmScopes => Interlocked.Read(ref _realmScopes);
    public long RuntimeIntents => Interlocked.Read(ref _runtimeIntents);
    public long HandoverCount => Interlocked.Read(ref _handovers);
    internal void CountHandover() => Interlocked.Increment(ref _handovers);
    /// <summary>Replacement admissions that encountered an unresolved predecessor handover/readiness fence.</summary>
    public long HandoverConflicts => Interlocked.Read(ref _handoverConflicts);
    internal void CountHandoverConflict() => Interlocked.Increment(ref _handoverConflicts);
    private void CountDeferred(string origin) { Interlocked.Increment(ref _deferred); DeferredForTest?.Invoke(origin); }
    internal Action<string>? DeferredForTest { get; set; }
    public OwnerRegistry(GameLoop loop, RoleStore roles, ILogger<OwnerRegistry>? log = null)
    {
        _loop = loop; _roles = roles; _log = log; loop.Owners = this;
        // Ownership diagnostics: RO3EMU_OWNER_AUDIT=<file> appends every uncovered expansion to the file
        // and lets it proceed under its parent, so one full test run lists every dependency of a narrowed scope.
        if (Environment.GetEnvironmentVariable("RO3EMU_OWNER_AUDIT") is { Length: > 0 } auditFile)
            UncoveredForTest = line => { lock (AuditFileLock) File.AppendAllText(auditFile, line + Environment.NewLine); };
    }
    private static readonly object AuditFileLock = new();

    private void RecoveryChanged(RoleOwner owner, bool entered)
    {
        long now = entered ? Interlocked.Increment(ref _rolesInRecovery) : Interlocked.Decrement(ref _rolesInRecovery);
        if (entered && _log != null) LogRecoveryRequired(_log, owner.RoleId, now);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Role {Role} needs recovery: it cannot log in again until the server restarts ({Count} such roles now)")]
    private static partial void LogRecoveryRequired(ILogger logger, long role, long count);

    public RoleOwner Get(long id)
    {
        AssertLoop();
        if (!_rolesById.TryGetValue(id, out var owner))
        {
            var vector = _roles.ReadRevisionVector(id);
            if (vector.Deleted) throw new InvalidOperationException($"Deleted role {id}.");
            // Another lane may have registered it meanwhile: the first one stays.
            owner = _rolesById.GetOrAdd(id, new RoleOwner(id, vector.Epoch) { Revisions = vector.Parts, RecoveryChanged = RecoveryChanged });
        }
        return owner;
    }
    internal RoleOwner? Cached(long id)
    { AssertLoop(); return _rolesById.GetValueOrDefault(id); }
    /// <summary>Register an offline identity from a read-worker snapshot without another loop read.
    /// An existing owner's vector is never replaced: the caller must revalidate its snapshot after reservation.</summary>
    internal RoleOwner GetOrRegister(Accounts.Persistence.RoleRevisionVector snapshot)
    {
        AssertLoop();
        if (snapshot.Deleted) throw new Accounts.Persistence.OwnerRevisionConflictException();
        if (!_rolesById.TryGetValue(snapshot.RoleId, out var owner))
            owner = _rolesById.GetOrAdd(snapshot.RoleId, new RoleOwner(snapshot.RoleId, snapshot.Epoch)
            {
                Revisions = snapshot.Parts.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                RecoveryChanged = RecoveryChanged,
            });
        if (owner.LifecycleEpoch != snapshot.Epoch || owner.State == RoleOwnerState.Deleted)
            throw new Accounts.Persistence.OwnerRevisionConflictException();
        return owner;
    }
    /// <summary>Tick work is speculative: a captured attachment must still be the published owner
    /// when the timer is ready to enter its mutating section. Handover cleanup uses its own capability.</summary>
    internal bool IsCurrentAttachedTimer(GameSession session, RoleOwner? owner, AttachmentLease? lease)
    {
        AssertLoop();
        return owner != null && lease != null && !lease.Cancelled &&
            ReferenceEquals(session.Owner, owner) && ReferenceEquals(session.Attachment, lease) &&
            ReferenceEquals(owner.Attachment, lease) && owner.State == RoleOwnerState.Attached &&
            session.Role?.Id == owner.RoleId;
    }
    internal long BeginQuiescing(RoleOwner owner, AttachmentLease lease)
    {
        AssertLoop();
        if (!ReferenceEquals(owner.Attachment, lease))
            throw new InvalidOperationException("Only the current role attachment can quiesce its owner.");
        lock (owner.Sync) // a pin on another lane checks these two together (LegacyOwnerScope.Pin)
        {
            if (owner.State is RoleOwnerState.Deleting or RoleOwnerState.Deleted or RoleOwnerState.RecoveryRequired)
                throw new InvalidOperationException($"Role {owner.RoleId} cannot begin handover from {owner.State}.");
            owner.State = RoleOwnerState.Quiescing;
            owner.QuiesceAdmission = Interlocked.Read(ref _admissionSequence);
            return owner.QuiesceAdmission;
        }
    }
    internal void RoleDeleted(long roleId, long epoch)
    {
        AssertLoop();
        if (_rolesById.TryGetValue(roleId, out var owner))
        {
            owner.LifecycleEpoch = epoch;
            owner.State = RoleOwnerState.Deleted;
            owner.Attachment = null;
            owner.Revisions = new Dictionary<string, long>();
        }
    }
    /// <summary>A deleted role came back (the web panel's restore, under its lifecycle reservation, with a new lifecycle
    /// epoch): its owner of an earlier life, detached, is dropped, so the next use registers it from the database.</summary>
    internal void RoleRestored(long roleId)
    {
        AssertLoop();
        if (_rolesById.TryGetValue(roleId, out var owner) && owner.State is RoleOwnerState.Deleted or RoleOwnerState.Detached
            && owner.Attachment == null && owner.Detaching == null)
            _rolesById.TryRemove(KeyValuePair.Create(roleId, owner));
    }
    internal void BindLegacySelection(GameSession session)
    {
        AssertLoop();
        var owner = Get(session.Role!.Id);
        if (owner.State != RoleOwnerState.Detached || owner.Attachment != null || owner.Detaching != null)
            throw new InvalidOperationException($"Role {owner.RoleId} still has an attachment or recovery debt.");
        var vector = _roles.ReadRevisionVector(owner.RoleId);
        if (vector.Deleted || vector.Epoch != owner.LifecycleEpoch)
            throw new InvalidOperationException($"Role {owner.RoleId} changed lifecycle during selection.");
        owner.Revisions = vector.Parts;
        Current?.Pin(owner);
        session.Owner = owner;
        if (session.Attachment is { } previous) previous.Cancelled = true;
        session.Attachment = new(session.Account!, owner.RoleId, ++owner.NextGeneration,
            _loop.CurrentWork?.Id ?? throw new InvalidOperationException("Selection has no admitted request."));
        owner.Attachment = session.Attachment;
        owner.State = RoleOwnerState.Loading;
    }
    internal void RecordCommittedRole(Accounts.Persistence.RoleRevisionVector before, IEnumerable<string> parts)
    {
        AssertLoop();
        if (!_rolesById.TryGetValue(before.RoleId, out var owner)) return;
        if (owner.LifecycleEpoch != before.Epoch) throw new InvalidOperationException("Commit applied to another role lifecycle.");
        string[] written = [.. parts.Distinct()];
        // Commits of different parts of one role can come from two lanes: the copy and the replace in one step.
        lock (owner.Sync)
        {
            var next = owner.Revisions.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
            // Revisions only grow within a lifecycle. A lazy write's continuation can run after a later synchronous write of the
            // same part already recorded a newer revision; taking its own "before + 1" then moved the cache back, and the next
            // write expecting it failed its revision check (a field kill's reward, #484).
            foreach (string part in written)
                next[part] = Math.Max(next.GetValueOrDefault(part), checked(before.Revision(part) + 1));
            owner.Revisions = next;
        }
    }
    internal OwnerContext? Current => _loop.CurrentWork?.Ownership is { Active: true } context ? context : null;
    internal void BindPresentation(OwnerContext context, GameSession session)
    {
        AssertCurrent(context);
        var lease = session.Attachment ?? throw new InvalidOperationException("Owned presentation needs an attachment.");
        var permit = _loop.CurrentWork ?? throw new InvalidOperationException("Owned presentation needs an admitted operation.");
        var bound = permit.PresentationLeases ??= new(ReferenceEqualityComparer.Instance);
        if (bound.TryGetValue(session, out var existing) && !ReferenceEquals(existing, lease))
            throw new InvalidOperationException("One operation cannot present two attachments of the same session.");
        bound[session] = lease;
    }
    internal bool AllowsPresentation(GameSession session)
    {
        // Off-loop transport calls and unmigrated work keep their existing policy.
        var leases = _loop.CurrentWork?.PresentationLeases;
        if (leases == null || !leases.TryGetValue(session, out var lease)) return true;
        return !lease.Cancelled && ReferenceEquals(session.Attachment, lease);
    }
    internal void AssertLoop()
    { if (!_loop.IsOnLoop) throw new InvalidOperationException("Owner state must run on its game loop."); }
    // Deferred admissions by origin (diagnostics): count, total and max queued time, and which origin held a
    // conflicting key when the admission first had to wait. Read off the loop by the metrics endpoint, hence the lock.
    private readonly ConcurrentDictionary<long, string> _origins = [];
    // Admission time of each keyed operation and the gate it waits at while keeping its keys, for the stuck-work report.
    private readonly ConcurrentDictionary<long, long> _admittedAt = [];
    private readonly ConcurrentDictionary<long, string> _waitingAt = [];
    private sealed class WaitUse { public long Count; public double WaitMs, MaxWaitMs; public readonly Dictionary<string, long> BlockedBy = []; }
    private readonly Dictionary<string, WaitUse> _waitByOrigin = [];
    internal void Forget(long operation) { _origins.TryRemove(operation, out _); _admittedAt.TryRemove(operation, out _); }
    // The blocking origin and the kind of key it holds: entity kind only, never an id or an account name, so there is
    // one label per conflict shape and the 16 slots per origin do not fill with individual keys.
    private string BlockerLabel(ReservationKey[] keys) => Reservations.Blocker(keys) is { } blocker
        ? $"{_origins.GetValueOrDefault(blocker.Operation, "?")} @ {blocker.Key.Kind}:{blocker.Key.Kind switch
        {
            ReservationKind.Entity => blocker.Key.Id.Split(':')[0],
            ReservationKind.Realm => blocker.Key.Id,
            _ => "#",
        }}"
        : "?";
    private WaitUse WaitOf(string origin)
    {
        if (_waitByOrigin.TryGetValue(origin, out var use)) return use;
        if (_waitByOrigin.Count >= MaxRealmOrigins) origin = "(other)";
        if (!_waitByOrigin.TryGetValue(origin, out use)) _waitByOrigin[origin] = use = new WaitUse();
        return use;
    }
    private void RecordWait(string origin, string? blockedBy, long queuedAt)
    {
        double waited = System.Diagnostics.Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
        lock (_waitByOrigin)
        {
            var use = WaitOf(origin);
            use.Count++; use.WaitMs += waited; use.MaxWaitMs = Math.Max(use.MaxWaitMs, waited);
            if (blockedBy != null && (use.BlockedBy.Count < 16 || use.BlockedBy.ContainsKey(blockedBy)))
                use.BlockedBy[blockedBy] = use.BlockedBy.GetValueOrDefault(blockedBy) + 1;
        }
    }
    private void NoteBlocked(string origin, string blockedBy)
    {
        lock (_waitByOrigin)
        {
            var use = WaitOf(origin);
            if (use.BlockedBy.Count < 16 || use.BlockedBy.ContainsKey(blockedBy))
                use.BlockedBy[blockedBy] = use.BlockedBy.GetValueOrDefault(blockedBy) + 1;
        }
    }
    /// <summary>Starts the by-origin wait and Realm tables over (metrics reset); live reservations are untouched.</summary>
    internal void ResetOriginStats()
    {
        lock (_waitByOrigin) _waitByOrigin.Clear();
        lock (_realmByOrigin) _realmByOrigin.Clear();
    }
    private object WaitByOrigin()
    {
        lock (_waitByOrigin)
            return _waitByOrigin.OrderByDescending(x => x.Value.WaitMs).Take(40).ToDictionary(x => x.Key, x => new
            {
                count = x.Value.Count, waitMs = Math.Round(x.Value.WaitMs, 1), maxWaitMs = Math.Round(x.Value.MaxWaitMs, 1),
                blockedBy = x.Value.BlockedBy.OrderByDescending(b => b.Value).Take(5).ToDictionary(b => b.Key, b => b.Value),
            });
    }

    // Realm admissions by origin: count, time queued for Realm, time Realm was held (every other reservation waits for
    // it). Read by the metrics endpoint off the loop, hence the lock.
    private sealed class RealmUse { public long Count; public double WaitMs, HeldMs, MaxHeldMs; }
    private readonly Dictionary<string, RealmUse> _realmByOrigin = [];
    private const int MaxRealmOrigins = 256;

    private long RealmAdmitted(string origin, ReservationKey[] keys, long queuedAt)
    {
        if (!keys.Any(x => x.Kind == ReservationKind.Realm)) return 0;
        Interlocked.Increment(ref _realmScopes);
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_realmByOrigin)
        {
            if (RealmOrigin(origin) is { } use)
            {
                use.Count++;
                if (queuedAt != 0) use.WaitMs += System.Diagnostics.Stopwatch.GetElapsedTime(queuedAt, now).TotalMilliseconds;
            }
        }
        return now;
    }

    internal void RealmReleased(OwnerContext context)
    {
        double held = System.Diagnostics.Stopwatch.GetElapsedTime(context.RealmAdmittedAt).TotalMilliseconds;
        lock (_realmByOrigin)
        {
            if (RealmOrigin(context.RealmLabel ?? context.Origin) is not { } use) return;
            use.HeldMs += held;
            use.MaxHeldMs = Math.Max(use.MaxHeldMs, held);
        }
    }

    private RealmUse? RealmOrigin(string origin)
    {
        if (_realmByOrigin.TryGetValue(origin, out var use)) return use;
        if (_realmByOrigin.Count >= MaxRealmOrigins) origin = "(other)";
        if (!_realmByOrigin.TryGetValue(origin, out use)) _realmByOrigin[origin] = use = new RealmUse();
        return use;
    }

    /// <summary>For a service's own retry loop, once its scope is admitted (records the wait under that scope).</summary>
    internal void RecordQueueAge(long queuedAt)
    {
        if (Current is { } admitted) RecordWait(admitted.Origin, null, queuedAt);
        RecordQueueAgeCore(queuedAt);
    }
    private void RecordQueueAgeCore(long queuedAt)
    {
        AssertLoop();
        double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
        lock (_waitByOrigin)
        {
            _maxQueueAgeMs = Math.Max(_maxQueueAgeMs, elapsed);
            _totalQueueWaitMs += elapsed;
        }
    }
    internal void AssertCurrent(OwnerContext context)
    {
        AssertLoop();
        if (!context.Active || context.Registry != this || !ReferenceEquals(Current, context))
            throw new InvalidOperationException("Owner capability is inactive or belongs to another operation.");
    }
    /// <summary>Ownership audit (tests only): when set, a nested request or write its scope does not cover is reported
    /// here and proceeds under the parent instead of throwing, so one run lists every expansion.</summary>
    internal Action<string>? UncoveredForTest { get; set; }
    internal bool AuditUncovered(string what)
    {
        if (UncoveredForTest is not { } audit) return false;
        audit(what);
        return true;
    }
    /// <summary>True outside a durable scope, or when the current durable scope already holds the keys (a nested
    /// request for them borrows instead of throwing).</summary>
    internal bool CurrentCovers(params ReservationKey[] keys) =>
        Current is not { RuntimeOnly: false } parent || Reservations.Covers(parent.Operation, keys);
    /// <summary>
    /// Stage E1 accounting (<see cref="LoopShards"/>): a reservation of the realm or a shared entity belongs to the world
    /// loop, one of an entity on a runtime map (<see cref="ReservationKey.Scene"/>) to that map's loop, one of a role to
    /// the loop of that role's session. A nested request that borrows its parent's keys counts too.
    /// </summary>
    private void TouchShards(ReservationKey[] keys)
    {
        if (_loop.Shards is not { } shards) return;
        foreach (var key in keys)
            if (key is { Kind: ReservationKind.Entity, OwnerRole: not 0 }) shards.ReserveRole(key.OwnerRole, "reserve-role");
            // A map that closed since its key was made is no loop's any more: placing it again would never be undone.
            else if (key is { Kind: ReservationKind.Entity, Scene: not 0 } && shards.Placed(key.Scene)) shards.TouchMap(key.Scene, "reserve-map");
            else if (key.Kind is ReservationKind.Realm or ReservationKind.Entity) shards.TouchWorld("reserve-world");
            else if (key.Kind is ReservationKind.RolePart or ReservationKind.RoleLifecycle
                && long.TryParse(key.Id, System.Globalization.CultureInfo.InvariantCulture, out long role))
                shards.ReserveRole(role, "reserve-role");
    }

    public Task<LegacyOwnerScope> EnterAsync(string origin, params ReservationKey[] keys)
        => EnterAsync(origin, keys, CancellationToken.None);
    internal async Task<LegacyOwnerScope> EnterAsync(string origin, ReservationKey[] keys, CancellationToken cancellation,
        string? realmLabel = null)
    {
        AssertLoop();
        cancellation.ThrowIfCancellationRequested();
        TouchShards(keys);
        var permit = _loop.CurrentWork ?? throw new InvalidOperationException("Owner scope needs an admitted operation.");
        var request = Current;
        if (request?.RuntimeOnly == true) request.AssertRequest();
        if (Current is { RuntimeOnly: false } parent)
        {
            if (!Reservations.Covers(parent.Operation, keys) &&
                !AuditUncovered($"{origin} expands {parent.Origin}: {string.Join(",", keys)}"))
                throw new InvalidOperationException($"{origin} expands {parent.Origin}'s reservations after mutation admission.");
            return new(this, permit, parent, owns: false);
        }
        long operation = NextOperation();
        long queuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        bool deferred = false;
        string? blockedBy = null;
        try
        {
            while (Reservations.TryReserveOrWait(operation, keys) is { } released)
            {
                if (!deferred)
                {
                    CountDeferred(origin); deferred = true;
                    blockedBy = BlockerLabel(keys);
                }
                await released.WaitAsync(cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (request?.RuntimeOnly == true) request.AssertRequest();
            }
        }
        catch { Reservations.Abandon(operation); throw; }
        if (deferred) { RecordQueueAgeCore(queuedAt); RecordWait(realmLabel ?? origin, blockedBy!, queuedAt); }
        _origins[operation] = realmLabel ?? origin;
        _admittedAt[operation] = System.Diagnostics.Stopwatch.GetTimestamp();
        return new(this, permit, new OwnerContext(this, operation, NextAdmission(), origin)
        {
            RequestCurrent = request?.RequestCurrent, RequestSession = request?.RequestSession,
            RealmAdmittedAt = RealmAdmitted(realmLabel ?? origin, keys, deferred ? queuedAt : 0),
            RealmLabel = realmLabel ?? origin,
        }, owns: true);
    }
    /// <summary>One operation id across a caller's own admission retries, so a writer mark (ReservationCoordinator)
    /// survives them. Dispose it when the loop ends: a retry that never got in drops its mark.</summary>
    internal sealed class AdmissionRetry(OwnerRegistry registry, long operation) : IDisposable
    {
        internal long Operation => operation;
        internal long QueuedAt;
        internal string? BlockedBy;
        internal bool Touched;
        public void Dispose() => registry.Reservations.Abandon(operation);
    }
    internal AdmissionRetry Retries() { AssertLoop(); return new(this, NextOperation()); }
    internal LegacyOwnerScope? TryEnter(string origin, params ReservationKey[] keys) => TryEnter(origin, keys, null, out _);
    /// <summary>One attempt; <paramref name="released"/> is what to await before the next one when it is refused.</summary>
    internal LegacyOwnerScope? TryEnter(string origin, ReservationKey[] keys, out Task released) =>
        TryEnter(origin, keys, null, out released);
    /// <summary>One attempt; with <paramref name="retry"/> the wait is recorded once, at admission. A refused attempt
    /// sets <paramref name="released"/> to the signal of the next change, taken in the same step as the refusal: read
    /// before the attempt it could already be complete (a refusal that drops its writer mark signals), read after it a
    /// release on another lane in between could be missed.</summary>
    internal LegacyOwnerScope? TryEnter(string origin, ReservationKey[] keys, AdmissionRetry? retry, out Task released)
    {
        released = Task.CompletedTask;
        AssertLoop();
        // A retried admission counts its keys once, where it starts (stage E1): a wakeup may run after the role moved.
        if (retry is not { Touched: true }) TouchShards(keys);
        if (retry != null) retry.Touched = true;
        var permit = _loop.CurrentWork ?? throw new InvalidOperationException("Owner scope needs an admitted operation.");
        var request = Current;
        if (request?.RuntimeOnly == true) request.AssertRequest();
        if (Current is { RuntimeOnly: false } parent)
        {
            if (!Reservations.Covers(parent.Operation, keys) &&
                !AuditUncovered($"{origin} (try) expands {parent.Origin}: {string.Join(",", keys)}"))
                throw new InvalidOperationException("Nested ticker expanded its scope.");
            return new(this, permit, parent, owns: false);
        }
        long operation = retry?.Operation ?? NextOperation();
        var refused = retry == null ? Reservations.TryReserveOrAbandon(operation, keys) : Reservations.TryReserveOrWait(operation, keys);
        if (refused != null)
        {
            released = refused;
            if (retry == null)
            {
                CountDeferred(origin);
                // A retry loop records its wait at admission (RecordQueueAge); note who blocked this attempt.
                NoteBlocked(origin, BlockerLabel(keys));
            }
            else if (retry.QueuedAt == 0)
            {
                retry.QueuedAt = System.Diagnostics.Stopwatch.GetTimestamp(); retry.BlockedBy = BlockerLabel(keys);
                CountDeferred(origin);
            }
            return null;
        }
        if (retry is { QueuedAt: not 0 }) { RecordQueueAgeCore(retry.QueuedAt); RecordWait(origin, retry.BlockedBy, retry.QueuedAt); }
        _origins[operation] = origin;
        _admittedAt[operation] = System.Diagnostics.Stopwatch.GetTimestamp();
        return new(this, permit, new OwnerContext(this, operation, NextAdmission(), origin)
        {
            RequestCurrent = request?.RequestCurrent, RequestSession = request?.RequestSession,
            RealmAdmittedAt = RealmAdmitted(origin, keys, 0),
            RealmLabel = origin,
        }, owns: true);
    }
    /// <summary>Declare the complete scope together with an old semaphore. Independent intents do not
    /// retain owner keys while queued at that gate. At wake-up, TryEnter either admits both in the same
    /// loop turn or releases the gate before waiting for an owner. The caller releases the gate.</summary>
    /// <remarks><paramref name="moved"/>: checked each time an admission of its own takes the gate (not when a held
    /// scope is borrowed), before any key is counted or reserved; true refuses the caller with
    /// <see cref="SessionMovedException"/>.</remarks>
    internal Task<LegacyOwnerScope> EnterWithGateAsync(string origin, SemaphoreSlim gate,
        ReservationKey[] keys, CancellationToken cancellation = default) => EnterWithGateAsync(origin, gate, keys, null, cancellation);

    internal async Task<LegacyOwnerScope> EnterWithGateAsync(string origin, SemaphoreSlim gate,
        ReservationKey[] keys, Func<bool>? moved, CancellationToken cancellation)
    {
        AssertLoop();
        if (Current is { RuntimeOnly: false } parent)
        {
            var borrowed = await EnterAsync(origin, keys, cancellation);
            _waitingAt[parent.Operation] = origin;
            try { await gate.WaitAsync(cancellation); return borrowed; }
            catch { borrowed.Dispose(); throw; }
            finally { _waitingAt.TryRemove(parent.Operation, out _); }
        }
        using var retry = Retries();
        while (true)
        {
            await gate.WaitAsync(cancellation);
            Task changed;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (moved?.Invoke() == true) throw new SessionMovedException();
                if (TryEnter(origin, keys, retry, out changed) is { } scope) return scope;
            }
            catch { gate.Release(); throw; }
            gate.Release();
            await changed.WaitAsync(cancellation);
        }
    }
    /// <summary>Stuck-work report (GameLoop): the keyed operations admitted longer than <paramref name="age"/> ago, oldest
    /// first, with their origin, keys and the gate they wait at.</summary>
    internal string LongHeld(TimeSpan age)
    {
        AssertLoop();
        static string Key(ReservationKey key) => $"{key.Kind}:{key.Id}{(key.Part.Length == 0 ? "" : "/" + key.Part)}";
        var held = Reservations.Held
            .Select(x => (x.Key, Keys: x.Value, At: _admittedAt.GetValueOrDefault(x.Key))) // one read: another lane may forget it
            .Where(x => x.Keys.Length != 0 && x.At != 0)
            .Select(x => (x.Key, x.Keys, Age: System.Diagnostics.Stopwatch.GetElapsedTime(x.At)))
            .Where(x => x.Age >= age).OrderByDescending(x => x.Age).Take(8)
            .Select(x => $"{x.Key}:{_origins.GetValueOrDefault(x.Key, "?")}:{x.Age.TotalMilliseconds:F0}ms[{string.Join(",", x.Keys.Select(Key))}]"
                + (_waitingAt.TryGetValue(x.Key, out var gate) ? " waiting at " + gate : ""))
            .ToArray();
        return held.Length == 0 ? "none" : string.Join("; ", held);
    }

    public async Task RunAsync(string origin, ReservationKey[] keys, Func<Task> work)
    { using var scope = await EnterAsync(origin, keys); await work(); }
    /// <summary>Combat/scene continuations retain their existing runtime guards. Their durable sections
    /// must enter an exclusive scope; a suspended publication cannot reserve resources needed to finish itself.</summary>
    internal async Task RunRuntimeAsync(string origin, Func<Task> work)
    {
        AssertLoop();
        var permit = _loop.CurrentWork ?? throw new InvalidOperationException("Runtime intent needs an admitted operation.");
        if (Current is { RuntimeOnly: false })
            throw new InvalidOperationException("A runtime root cannot borrow an exclusive operation.");
        long operation = NextOperation();
        if (!Reservations.TryReserve(operation, [])) throw new InvalidOperationException("Empty runtime declaration conflicted.");
        using var scope = new LegacyOwnerScope(this, permit, new OwnerContext(this, operation, NextAdmission(), origin, runtimeOnly: true), owns: true);
        Interlocked.Increment(ref _runtimeIntents);
        await work();
    }
    internal Task RunEconomicRequestAsync(GameSession session, Func<Task> work)
    {
        var role = session.Role;
        var owner = session.Owner;
        var attachment = session.Attachment;
        return RunRuntimeAsync("dispatcher/economic request", async () =>
        {
            var context = Current!;
            context.RequestSession = session;
            context.RequestCurrent = () => ReferenceEquals(session.Role, role) && ReferenceEquals(session.Owner, owner)
                && ReferenceEquals(session.Attachment, attachment) && attachment?.Cancelled != true;
            await work();
        });
    }
    internal async Task RunSessionAsync(string origin, ReservationKey[] keys, GameSession session, Func<Task> work,
        string? realmLabel = null)
    {
        var owner = session.Owner;
        long? role = session.Role?.Id, epoch = owner?.LifecycleEpoch;
        var attachment = session.Attachment;
        using var scope = await EnterAsync(origin, keys, CancellationToken.None, realmLabel);
        if (session.Role?.Id != role || !ReferenceEquals(session.Owner, owner) ||
            !ReferenceEquals(session.Attachment, attachment) || attachment?.Cancelled == true || owner?.LifecycleEpoch != epoch)
            throw new OperationCanceledException("Role attachment changed while the legacy intent waited for its reservation.");
        if (owner != null) scope.Context.Pin(owner);
        await work();
    }
    public async Task<T> RunAsync<T>(string origin, ReservationKey[] keys, Func<Task<T>> work)
    { using var scope = await EnterAsync(origin, keys); return await work(); }
    public object Snapshot() => new
    {
        conflicts = Reservations.Conflicts, deferred = Deferred, maxQueueAgeMs = MaxQueueAgeMs,
        totalQueueWaitMs = TotalQueueWaitMs, realmScopes = RealmScopes, realmHoldBacks = Reservations.RealmHoldBacks,
        runtimeIntents = RuntimeIntents,
        handovers = HandoverCount, handoverConflicts = HandoverConflicts, rolesInRecovery = RolesInRecovery, realmByOrigin = RealmByOrigin(), waitByOrigin = WaitByOrigin()
    };

    private object RealmByOrigin()
    {
        lock (_realmByOrigin)
            return _realmByOrigin.OrderByDescending(x => x.Value.HeldMs + x.Value.WaitMs).Take(40)
                .ToDictionary(x => x.Key, x => new
                {
                    count = x.Value.Count, waitMs = Math.Round(x.Value.WaitMs, 1),
                    heldMs = Math.Round(x.Value.HeldMs, 1), maxHeldMs = Math.Round(x.Value.MaxHeldMs, 1)
                });
    }
}
