using System.Collections.Immutable;

namespace Ro3Emu.Server.Game.Ownership;

public enum RoleOwnerState { Detached, Loading, Attached, Quiescing, Deleting, Deleted, RecoveryRequired }

/// <summary>Persistent role identity, independent of a socket (C/D design, steps 06–07).</summary>
public sealed class RoleOwner(long roleId, long lifecycleEpoch)
{
    public long RoleId { get; } = roleId;
    public long LifecycleEpoch { get; internal set; } = lifecycleEpoch;
    private RoleOwnerState _state = RoleOwnerState.Detached;
    public RoleOwnerState State
    {
        get => _state;
        internal set
        {
            RoleOwnerState was;
            lock (Sync) { was = _state; _state = value; } // two lanes entering recovery count it once; the callback runs outside
            if (was != value && (was == RoleOwnerState.RecoveryRequired || value == RoleOwnerState.RecoveryRequired))
                RecoveryChanged?.Invoke(this, value == RoleOwnerState.RecoveryRequired);
        }
    }
    /// <summary>Tells the registry when the role enters or leaves RecoveryRequired, wherever that was decided.</summary>
    internal Action<RoleOwner, bool>? RecoveryChanged;
    public AttachmentLease? Attachment { get; internal set; }
    private static readonly ImmutableDictionary<string, long> NoRevisions = ImmutableDictionary.Create<string, long>(StringComparer.Ordinal);
    private ImmutableDictionary<string, long> _revisions = NoRevisions;
    /// <summary>The role's committed part revisions, replaced whole (readers on other lanes hold no lock). Immutable, so
    /// a commit of one part copies a few tree nodes instead of all ~80 parts: the copy lives until the role's next
    /// commit and was the largest gen0 survivor of the ownership layer (S10 300-player soak trace).</summary>
    public IReadOnlyDictionary<string, long> Revisions
    {
        get => _revisions;
        internal set => _revisions = value as ImmutableDictionary<string, long> is { } same && same.KeyComparer == StringComparer.Ordinal
            ? same : value.Count == 0 ? NoRevisions : value.ToImmutableDictionary(StringComparer.Ordinal);
    }
    /// <summary>The revisions with these parts raised to at least the given values (revisions only grow).</summary>
    internal ImmutableDictionary<string, long> RaisedRevisions(IEnumerable<(string Part, long Revision)> parts)
    {
        var next = _revisions;
        foreach (var (part, revision) in parts)
            if (!next.TryGetValue(part, out long held) || revision > held) next = next.SetItem(part, revision);
        return next;
    }
    /// <summary>Stage E2.3: operations on several loop threads pin and finish on one owner, and a handover on another
    /// waits for them. Pinning (its admission check with the add), finishing, quiescing and the revision cache's
    /// replace each run under this lock.</summary>
    internal readonly Lock Sync = new();
    internal readonly HashSet<long> Operations = [];
    internal Task? Detaching;
    internal TaskCompletionSource OperationsChanged = NewSignal();
    internal long QuiesceAdmission;
    internal long NextGeneration;
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal void OperationFinished(long operation)
    {
        TaskCompletionSource changed;
        lock (Sync)
        {
            if (!Operations.Remove(operation)) return;
            changed = OperationsChanged;
            OperationsChanged = NewSignal();
        }
        changed.TrySetResult();
    }
    /// <summary>What to await while operations are still pinned, or null when none is: one step, so a finish on another
    /// lane between the count and the wait is not missed.</summary>
    internal Task? OperationsPending()
    {
        lock (Sync) return Operations.Count == 0 ? null : OperationsChanged.Task;
    }
}

/// <summary>One attachment. Account admission and role generation are intentionally separate.</summary>
public sealed record AttachmentLease(string AccountId, long RoleId, long Generation, long RequestId)
{
    public bool Cancelled { get; internal set; }
}
