namespace Ro3Emu.Server.Game.Ownership;

/// <summary>Checked capability for nested legacy helpers; unrelated Post/TrackDetached work never inherits it.</summary>
public sealed class OwnerContext
{
    internal OwnerContext(OwnerRegistry registry, long operation, long admissionSequence, string origin, bool runtimeOnly = false)
    { Registry = registry; Operation = operation; AdmissionSequence = admissionSequence; Origin = origin; RuntimeOnly = runtimeOnly; }
    internal OwnerRegistry Registry { get; }
    public long Operation { get; }
    internal long AdmissionSequence { get; }
    public string Origin { get; }
    // Runtime intent retains loop/completion identity, but cannot authorize a persistence mutation.
    internal bool RuntimeOnly { get; }
    internal bool Active = true;
    /// <summary>Stopwatch timestamp of a Realm admission (0 when the scope holds no Realm), for the held-time metric.</summary>
    internal long RealmAdmittedAt { get; init; }
    /// <summary>The Realm metric's label (the origin, or a finer one such as the dispatched message id).</summary>
    internal string? RealmLabel { get; init; }
    internal OwnerNotices? Notices;
    internal Func<bool>? RequestCurrent;
    internal GameSession? RequestSession;
    internal void AssertRequest()
    {
        if (RequestCurrent?.Invoke() == false)
            throw new OperationCanceledException("Economic request attachment changed before admission.");
    }
    internal bool CanPresent(GameSession session) => !ReferenceEquals(RequestSession, session) || RequestCurrent?.Invoke() != false;
    // Most operations pin just the caller. Keep the same epoch check and completion order
    // without building two dictionaries for every one-role read.
    private RoleOwner? _first;
    private long _firstEpoch;
    private Dictionary<long, (RoleOwner Owner, long Epoch)>? _others;
    private HashSet<long>? _cleanup;
    internal void PermitCleanup(RoleOwner owner, AttachmentLease lease)
    {
        Registry.AssertCurrent(this);
        if (owner.State != RoleOwnerState.Quiescing || !ReferenceEquals(owner.Attachment, lease))
            throw new InvalidOperationException("Cleanup capability requires the current quiescing attachment.");
        (_cleanup ??= []).Add(owner.RoleId);
    }
    internal void Pin(RoleOwner owner)
    {
        Registry.AssertCurrent(this);
        if (RuntimeOnly) throw new InvalidOperationException("Runtime intent cannot pin a durable role mutation.");
        // The check and the add in one step: a handover quiescing the owner on another lane sees either this
        // operation pinned or the owner refusing it.
        lock (owner.Sync)
        {
            if (!CanPin(owner))
                throw new RoleNotAdmittingException($"Role {owner.RoleId} is not admitting new mutations.");
            if (_first == null) (_first, _firstEpoch) = (owner, owner.LifecycleEpoch);
            else if (_first.RoleId == owner.RoleId || !(_others ??= []).TryAdd(owner.RoleId, (owner, owner.LifecycleEpoch))) return;
            owner.Operations.Add(Operation);
        }
    }
    /// <summary>Read-only admission probe for multi-role plans that must decide every participant
    /// before claiming a shared outcome. Pin remains the authoritative mutation admission.</summary>
    internal bool CanPin(RoleOwner owner)
    {
        Registry.AssertCurrent(this);
        if (RuntimeOnly || owner.State is RoleOwnerState.Deleting or RoleOwnerState.Deleted or RoleOwnerState.RecoveryRequired
            || owner.State == RoleOwnerState.Quiescing && AdmissionSequence > owner.QuiesceAdmission && _cleanup?.Contains(owner.RoleId) != true)
            return false;
        if (PinnedEpoch(owner.RoleId) is long epoch && epoch != owner.LifecycleEpoch)
            throw new InvalidOperationException("An admitted operation cannot change its role epoch.");
        return true;
    }
    internal void UnpinAll()
    {
        _first?.OperationFinished(Operation);
        _first = null;
        if (_others == null) return;
        foreach (var pair in _others) pair.Value.Owner.OperationFinished(Operation);
        _others.Clear();
    }
    private long? PinnedEpoch(long roleId)
    {
        if (_first?.RoleId == roleId) return _firstEpoch;
        return _others != null && _others.TryGetValue(roleId, out var pin) ? pin.Epoch : null;
    }
    internal long? ExpectedRoleEpoch(long roleId)
    {
        Registry.AssertCurrent(this);
        return PinnedEpoch(roleId);
    }
    public void AssertRole(long id)
    {
        Registry.AssertCurrent(this);
        if (!Registry.Reservations.Covers(Operation, [ReservationKey.Role(id)]) &&
            !Registry.AuditUncovered($"{Origin} touches role {id} without reserving it"))
            throw new InvalidOperationException($"{Origin} did not reserve role {id} before entering its legacy gate.");
    }
    internal void BindPresentation(GameSession session)
    {
        AssertRole(session.Role!.Id);
        Registry.BindPresentation(this, session);
    }
    internal void AssertPart(long id, string part)
    {
        Registry.AssertCurrent(this);
        if (!Registry.Reservations.Covers(Operation, [ReservationKey.Role(id, part)]) &&
            !Registry.AuditUncovered($"{Origin} writes role {id} part {part} without reserving it"))
            throw new InvalidOperationException($"{Origin} did not reserve role {id} part {part} before writer admission.");
    }
}

/// <summary>Reserves before old semaphores; synchronous writer behavior and StateLock remain unchanged.</summary>
public sealed class LegacyOwnerScope : IDisposable
{
    private readonly OwnerRegistry _registry;
    private readonly GameLoop.WorkPermit _permit;
    private readonly OwnerContext? _previous;
    private readonly bool _owns;
    private readonly bool _realmParked;
    private readonly OwnerNotices? _captured, _request;
    private bool _disposed;
    public OwnerContext Context { get; }
    internal LegacyOwnerScope(OwnerRegistry registry, GameLoop.WorkPermit permit, OwnerContext context, bool owns)
    {
        _registry = registry; _permit = permit; Context = context; _owns = owns;
        _previous = permit.Ownership; permit.Ownership = context;
        // Under a world request its sends join the request's batch (OwnerNotices.CaptureNested).
        if (_previous?.Notices is { CaptureNested: true } request && context.Notices == null && context.Active)
            (_captured, _request) = (new OwnerNotices(context) { CaptureNested = true }, request);
        if (!owns || context.RealmAdmittedAt == 0) return;
        // A park that fails (the loop stops) must not leak the admitted Realm: every later admission would wait for it.
        try { _realmParked = registry.Loop.HoldRealm(permit); }
        catch { Dispose(); throw; }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _registry.AssertLoop(); // reservations are loop-only state
        _disposed = true;
        // A scope disposed out of order still releases its keys: a leaked reservation (Realm above all) would stall
        // every later admission. The misuse is reported after the cleanup.
        bool current = Context.Active && Context.Registry == _registry && ReferenceEquals(_registry.Current, Context);
        if (_captured != null)
        {
            if (current) _captured.Dispose();
            else if (ReferenceEquals(Context.Notices, _captured)) Context.Notices = null;
            _captured.MoveTo(_request!);
        }
        if (current) _permit.Ownership = _previous;
        GameLoop.ReleaseRealm(_permit, _realmParked);
        if (_owns && Context.Active)
        {
            Context.UnpinAll(); Context.Active = false; _registry.Reservations.Release(Context.Operation);
            _registry.Forget(Context.Operation);
            if (Context.RealmAdmittedAt != 0) _registry.RealmReleased(Context);
        }
        if (!current) throw new InvalidOperationException("Owner capability is inactive or belongs to another operation.");
    }
}
