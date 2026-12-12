using System.Diagnostics;

namespace Ro3Emu.Server.Game.Persistence;

/// <summary>
/// A lazily persisted role part. A change only marks the part dirty; this ticker captures the latest
/// value and writes it on the writer's lazy lane, so the loop never waits on SQLite for it.
/// - **When:** an urgent change is written on the next tick; otherwise at most one <see cref="Interval"/> after the
///   first unpersisted change. Sustained changes never postpone it.
/// - **Ordering:** a CAS chain on the part's revision, taken from the owner's committed vector. A capture that was
///   overtaken by any other write of the part (a barrier) is refused by the writer and dropped, so an older value
///   can never overwrite a newer one; the chain is then refreshed and the current value written again.
/// - **Barriers:** saves that must be durable now (leave world, coupled state) stay synchronous and call
///   <see cref="Persisted"/>.
/// </summary>
public abstract class LazyRolePart(GameLoop loop, Accounts.RoleStore roles, ILogger log) : IShardTicker
{
    public sealed class State
    {
        public long Applied, Persisted, Submitted;
        public long DirtySince;          // Stopwatch timestamp of the first change not yet persisted
        public long DirtyAfterCapture;   // first change after the in-flight capture (becomes DirtySince on completion)
        public bool Urgent, InFlight;
        public int FailureStreak;        // consecutive failed writes (not overtaken captures)
        /// <summary>Completes when the in-flight write ends, however it ends.</summary>
        public TaskCompletionSource? Done { get; set; }
    }

    private readonly GameLoop _loop = loop;
    private readonly Accounts.RoleStore _roles = roles;
    private readonly ILogger _log = log;
    /// <summary>The sessions with a dirty part, per loop (a session that moved is handed to its new loop).</summary>
    private readonly ShardLocal<HashSet<GameSession>> _dirty = new(loop, () => new(ReferenceEqualityComparer.Instance));
    private readonly ShardLocal<List<GameSession>> _scan = new(loop, () => []);
    private long _writes, _overtaken, _failures;
    private double _maxDirtyMs;

    /// <summary>The revision part guarded by the CAS chain (RevisionStore part name).</summary>
    protected abstract string RevisionPart { get; }
    /// <summary>The session's state slot for this part.</summary>
    protected abstract State? Get(GameSession s);
    protected abstract void Set(GameSession s, State state);
    /// <summary>Whether this session's current value may be written lazily (e.g. not on a private floor).</summary>
    protected virtual bool Eligible(GameSession s) => s.Role != null;
    /// <summary>Whether the session's dirty value must wait before it is submitted (it stays dirty meanwhile).</summary>
    protected virtual bool Held(GameSession s) => false;
    /// <summary>Captures the current value now and returns its lazy write (role, epoch, expected revision).</summary>
    protected abstract Func<long, long, long, Task<bool>> Capture(GameSession s);

    internal TimeSpan Interval { get; set; }

    /// <summary>The ticker steps every tick; <see cref="Interval"/> is the write delay of a dirty part.</summary>
    TimeSpan IShardTicker.Interval => TimeSpan.Zero;

    private void Dirty(GameSession s)
    {
        _loop.Shards?.Touch(s, "dirty");
        _dirty.For(s).Add(s);
    }

    public void MarkDirty(GameSession s, bool urgent)
    {
        // Checked here, not in Eligible: subclasses override Eligible without the base. Bots persist nothing.
        if (s.IsBot || !Eligible(s)) return;
        var part = Get(s) ?? new State();
        Set(s, part);
        part.Applied++;
        long now = Stopwatch.GetTimestamp();
        if (part.InFlight) { if (part.DirtyAfterCapture == 0) part.DirtyAfterCapture = now; }
        else if (part.DirtySince == 0) part.DirtySince = now;
        part.Urgent |= urgent;
        Dirty(s);
    }

    /// <summary>A barrier saved the session's current value durably: nothing older may be written after it.</summary>
    public void Persisted(GameSession s)
    {
        if (Get(s) is not { } part) return;
        part.Persisted = part.Applied;
        part.DirtySince = part.DirtyAfterCapture = 0;
        part.Urgent = false;
        if (!part.InFlight) _dirty.For(s).Remove(s); // a copy on a loop the session left is dropped by its next step
    }

    /// <summary>The version of the session's current value: a write outside this ticker that captures the value now
    /// reports it to <see cref="PersistedUpTo"/> once it commits.</summary>
    public long Version(GameSession s) => Get(s)?.Applied ?? 0;

    /// <summary>A write outside this ticker (a reward's transaction) committed the value of <paramref name="version"/>,
    /// captured at <paramref name="capturedAt"/> (a Stopwatch timestamp). Changes made after it stay dirty, counted from
    /// the capture: the first of them cannot be older.</summary>
    public void PersistedUpTo(GameSession s, long version, long capturedAt)
    {
        if (Get(s) is not { } part || part.Persisted >= version) return;
        part.Persisted = version;
        if (part.Applied > part.Persisted)
        {
            if (!part.InFlight) part.DirtySince = Math.Max(part.DirtySince, capturedAt);
            return;
        }
        part.DirtySince = part.DirtyAfterCapture = 0;
        part.Urgent = false;
        if (!part.InFlight) _dirty.For(s).Remove(s);
    }

    /// <summary>Whether a change has not been persisted yet (a barrier then has something to save).</summary>
    public bool IsDirty(GameSession s) => Get(s) is { } part && part.Applied > part.Persisted;

    /// <summary>Whether a lazy write of the part has been submitted and not completed yet.</summary>
    public bool InFlight(GameSession s) => Get(s)?.InFlight == true;

    /// <summary>Completes when the part's in-flight write has ended (at once when none is). The caller awaits it on the loop
    /// instead of writing over the in-flight value synchronously.</summary>
    public Task WhenSettled(GameSession s) => Get(s) is { InFlight: true, Done: { } done } ? done.Task : Task.CompletedTask;

    public void Tick(GameTime time) => _loop.TickShards(this, time);

    public void Tick(GameTime time, ShardView shard)
    {
        var dirty = _dirty[shard.Shard];
        if (dirty.Count == 0) return;
        long now = Stopwatch.GetTimestamp();
        var scan = _scan[shard.Shard];
        scan.AddRange(dirty);
        foreach (var s in scan)
        {
            int owner = _loop.Shards?.ShardOf(s) ?? LoopShards.World;
            // Moved to another loop since the change: that loop writes it (without this one reading it).
            if (owner != shard.Shard) { dirty.Remove(s); _dirty[owner].Add(s); continue; }
            var part = Get(s);
            if (part == null || s.Role == null) { dirty.Remove(s); continue; }
            if (part.InFlight || Held(s)) continue;
            if (part.Applied <= part.Persisted) { dirty.Remove(s); part.DirtySince = 0; continue; }
            if (!part.Urgent && Stopwatch.GetElapsedTime(part.DirtySince, now) < Interval) continue;
            Submit(s, part, dirty);
        }
        scan.Clear();
    }

    private void Submit(GameSession s, State part, HashSet<GameSession> dirty)
    {
        var role = s.Role!;
        var owner = s.Owner;
        if (!Eligible(s) || owner == null || owner.State is not (Ownership.RoleOwnerState.Attached or Ownership.RoleOwnerState.Loading)
            || !owner.Revisions.TryGetValue(RevisionPart, out long revision))
        {
            dirty.Remove(s); // detached or ineligible: the barrier path owns the value now
            return;
        }
        var write = Capture(s);
        long version = part.Applied, dirtySince = part.DirtySince;
        part.InFlight = true;
        var done = part.Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        part.Urgent = false;
        part.Submitted = version;
        _loop.TrackDetachedOn(s, "lazy/" + RevisionPart, async () =>
        {
            bool written = false, failed = false;
            try
            {
                written = await write(role.Id, owner.LifecycleEpoch, revision);
                if (written)
                {
                    Interlocked.Increment(ref _writes);
                    double ms = Stopwatch.GetElapsedTime(dirtySince).TotalMilliseconds;
                    if (ms > _maxDirtyMs) _maxDirtyMs = ms;
                }
                else
                {
                    // Overtaken by another write of the part (a barrier): drop this capture, refresh the chain from
                    // the committed vector and write the current value on the next tick.
                    Interlocked.Increment(ref _overtaken);
                    var vector = await _roles.ReadRevisionVectorAsync(role.Id);
                    // The read is asynchronous: a barrier recorded meanwhile may be newer. Revisions only grow
                    // within an epoch, so keep the larger one.
                    if (ReferenceEquals(s.Owner, owner) && owner.LifecycleEpoch == vector.Epoch && !vector.Deleted
                        && vector.Parts.TryGetValue(RevisionPart, out long current))
                    {
                        lock (owner.Sync) // a commit of another part may replace the cache on another lane (RecordCommittedRole)
                            owner.Revisions = new Dictionary<string, long>(owner.Revisions, StringComparer.Ordinal)
                            { [RevisionPart] = Math.Max(current, owner.Revisions.GetValueOrDefault(RevisionPart)) };
                    }
                    part.Urgent = true;
                }
            }
            catch (Exception e)
            {
                Interlocked.Increment(ref _failures);
                failed = true;
                // A full lazy lane fails every capture: log the first of a streak and every hundredth.
                if (++part.FailureStreak % 100 == 1)
                    _log.LogWarning(e, "Lazy {Part} write for role {Role} failed ({Streak} in a row); it stays dirty",
                        RevisionPart, role.Id, part.FailureStreak);
            }
            finally
            {
                part.InFlight = false;
                done.TrySetResult();
                if (!failed) part.FailureStreak = 0;
                if (written && part.Persisted < version) part.Persisted = version;
                if (part.Applied > part.Persisted)
                {
                    // Still dirty: the next deadline counts from the first change this capture did not include.
                    // A failure waits one Interval before the retry instead of resubmitting on every tick.
                    part.DirtySince = written ? (part.DirtyAfterCapture != 0 ? part.DirtyAfterCapture : Stopwatch.GetTimestamp())
                        : failed ? Stopwatch.GetTimestamp() : part.DirtySince;
                    if (failed) part.Urgent = false;
                    if (ReferenceEquals(s.Role, role)) Dirty(s);
                }
                else { part.DirtySince = 0; part.Urgent = false; } // an overtaken capture of a value a barrier saved since
                part.DirtyAfterCapture = 0;
            }
        });
    }

    public object Snapshot() => new
    {
        lazyWrites = Interlocked.Read(ref _writes), overtaken = Interlocked.Read(ref _overtaken),
        failures = Interlocked.Read(ref _failures), dirty = _dirty.All.SelectMany(set => set).Distinct().Count(), maxFirstDirtyToCommitMs = _maxDirtyMs,
    };
}
