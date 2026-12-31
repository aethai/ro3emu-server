using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Stage E1 of the loop split, on one thread: which logical map loop would own a runtime map and a session, which loop
/// the running work belongs to, and how often work touches a session or a map another loop would own. Off unless
/// <see cref="LoopOptions.MapLoops"/> is above 0, and even then nothing behaves differently: the counts are the list of
/// what the split has to change (/ro3emu/metrics/shards).
/// <list type="bullet">
/// <item>Shard 0 is the world loop: a session without a map, and work no client request started (tickers, timers
/// and posts made outside a request).</item>
/// <item>A map runtime is placed on the map loop with the fewest maps when work first asks for it, and stays there
/// until the world drops it (<see cref="Unplace"/>).</item>
/// <item>A session belongs to its map's loop once its role is attached to a scene; while the role loads (and while a
/// broken scene waits for a reconnect) it is the world's.</item>
/// <item>A map's tick runs on its map's shard.</item>
/// <item>A client request runs on its session's shard; posts and timers it starts carry that shard
/// (<see cref="GameLoop.Post"/>, <see cref="GameLoop.Schedule"/>), awaits carry it as an async local.</item>
/// <item>Work that holds the Realm key may touch any loop's state: after the split Realm stops every map loop while it
/// runs (E-design §3), so its touches are counted apart (underRealm), not as violations.</item>
/// <item>The world's loop may reserve a role of a map loop and write its row (stage E1.5, Q167): a world family (a
/// team, a guild) owns the operation, reserves its members' keys from the world (E-design §3 phase 2) and publishes to
/// them on their loops (phase 3). Those reservations and row writes are counted apart (remote), not as violations;
/// any other touch of the member's state from the world is one.</item>
/// </list>
/// </summary>
public sealed class LoopShards
{
    public const int World = 0;
    private const int StackSampleEvery = 64, MaxStackFrames = 4, MaxKeys = 400;

    private readonly AsyncLocal<int?> _current = new();
    private readonly GameLoop _loop;
    private readonly object _sync = new();
    private readonly ConcurrentDictionary<long, int> _placement = [];
    private readonly ConcurrentDictionary<long, int> _handovers = new(); // role id -> the loop its handover runs on
    private readonly int[] _mapsPerShard;
    private readonly Dictionary<string, long> _byOrigin = [];
    private readonly Dictionary<string, long> _bySite = [];
    private long _touches, _violations, _underRealm, _remote;

    public LoopShards(GameLoop loop, IOptions<ServerOptions> options)
    {
        _loop = loop;
        MapLoops = Math.Clamp(options.Value.Loops.MapLoops, 0, 64);
        YieldHops = Enabled && options.Value.Loops.YieldHops;
        _mapsPerShard = new int[MapLoops + 1];
        if (Enabled) loop.Shards = this;
        if (Enabled && options.Value.Loops.Threads) loop.UseLanes(MapLoops, options.Value.Loops.StaggerTicks);
    }

    public int MapLoops { get; }
    public bool Enabled => MapLoops > 0;

    /// <summary>Hops yield to the loop's queue (<see cref="LoopOptions.YieldHops"/>).</summary>
    public bool YieldHops { get; }

    /// <summary>The shard the running work belongs to.</summary>
    public int Current => _current.Value ?? World;

    /// <summary>The map loop of a runtime map (its WorldScene), placed on first use.</summary>
    public int ShardOf(long worldScene)
    {
        if (!Enabled) return World;
        if (_placement.TryGetValue(worldScene, out int placed)) return placed;
        lock (_sync)
        {
            if (_placement.TryGetValue(worldScene, out placed)) return placed;
            int shard = 1;
            for (int i = 2; i <= MapLoops; i++) if (_mapsPerShard[i] < _mapsPerShard[shard]) shard = i;
            _mapsPerShard[shard]++;
            _placement[worldScene] = shard;
            return shard;
        }
    }

    /// <summary>Whether the map has a loop now (diagnostics and tests; never places it).</summary>
    internal bool Placed(long worldScene) => _placement.ContainsKey(worldScene);

    /// <summary>The world dropped a runtime map (a closed instance, a retired line).</summary>
    public void Unplace(long worldScene)
    {
        if (!Enabled) return;
        lock (_sync)
            if (_placement.TryRemove(worldScene, out int shard)) _mapsPerShard[shard]--;
    }

    /// <summary>
    /// The loop that would own the session: its map's once the role is attached to a scene. A role still loading
    /// (role select sets the saved scene before the scene entry picks the line) and a scene that broke and waits for a
    /// reconnect are the world's; a map switch in flight (a handoff) keeps the map's, a role arriving on a map (a login's
    /// first scene included) is the loop of that map, and a role being handed over keeps the loop its handover began on.
    /// </summary>
    public int ShardOf(GameSession session) =>
        !Enabled ? World : session.HandoverShard is { } handover ? handover : session.ArrivalShard is { } arrival ? arrival
        : session.Role == null || session.SceneEntry == 0
            || session.Owner?.State == Ownership.RoleOwnerState.Loading
            || session.SceneLoading && session.Handoff == null
            ? World : ShardOf(session.WorldScene);

    /// <summary>Who answers <see cref="TouchRole"/> for an online role (the session registry).</summary>
    internal Func<long, GameSession?>? Sessions { get; set; }

    /// <summary>Runs <paramref name="work"/> (and everything it awaits) on <paramref name="shard"/>.</summary>
    public async Task RunAsync(int shard, Func<Task> work)
    {
        // With a lane per loop (Loops:Threads) the hop is a message to the target's lane; the caller's own await comes
        // back to its lane through its context.
        if (_loop.OnOtherLane(shard))
        {
            await HopAsync(shard, work);
            return;
        }
        bool hop = YieldHops && shard != Current && _loop.IsOnLoop;
        if (hop) await Task.Yield(); // the hop is a message: other work runs before it lands
        if (Current != shard) _current.Value = shard;
        await work();
        if (hop) await Task.Yield(); // and so is the reply
    }

    /// <summary>Runs <paramref name="work"/> (and everything it awaits) on <paramref name="shard"/>.</summary>
    public async Task<T> RunAsync<T>(int shard, Func<Task<T>> work)
    {
        if (_loop.OnOtherLane(shard)) return await _loop.HopAsync(this, shard, work);
        bool hop = YieldHops && shard != Current && _loop.IsOnLoop;
        if (hop) await Task.Yield();
        if (Current != shard) _current.Value = shard;
        var result = await work();
        if (hop) await Task.Yield();
        return result;
    }

    // Keep the result adapter off the same-lane path. Those calls need no closure.
    private Task<bool> HopAsync(int shard, Func<Task> work) =>
        _loop.HopAsync(this, shard, async () => { await work(); return true; });

    /// <summary>Hops a session's work may be forwarded before it runs where it landed (a session that keeps moving).</summary>
    internal const int MaxForwards = 3;

    /// <summary>
    /// Runs <paramref name="work"/> on the loop that owns <paramref name="session"/> when it arrives there (stage E2.2): a
    /// session that moved to another loop while the hop was queued has the work forwarded after it rather than run on the
    /// loop it left. After <see cref="MaxForwards"/> forwards it runs where it is (and counts as touching another loop).
    /// </summary>
    public Task RunOnSessionAsync(GameSession session, Func<Task> work, int forwards = 0)
    {
        int target = ShardOf(session);
        return RunAsync(target, () => forwards < MaxForwards && ShardOf(session) != target
            ? RunOnSessionAsync(session, work, forwards + 1) : work());
    }

    /// <summary><see cref="RunOnSessionAsync(GameSession, Func{Task}, int)"/> with a result.</summary>
    public Task<T> RunOnSessionAsync<T>(GameSession session, Func<Task<T>> work, int forwards = 0)
    {
        int target = ShardOf(session);
        return RunAsync(target, () => forwards < MaxForwards && ShardOf(session) != target
            ? RunOnSessionAsync(session, work, forwards + 1) : work());
    }

    /// <summary>Synchronous work (a map's tick) on <paramref name="shard"/> until the scope is disposed.</summary>
    internal Scope Enter(int shard)
    {
        var previous = _current.Value;
        if ((previous ?? World) == shard) return default;
        _current.Value = shard;
        return new Scope(this, previous);
    }

    /// <summary>The default scope (the split off) restores nothing.</summary>
    internal readonly struct Scope(LoopShards? shards, int? previous) : IDisposable
    {
        public void Dispose()
        {
            if (shards != null) shards._current.Value = previous;
        }
    }

    /// <summary>Queued work keeps the shard of the work that queued it.</summary>
    internal Func<Task> Bind(Func<Task> work)
    {
        // The loop runs unbound work on the world, so binding the world changes nothing.
        if (_current.Value is not { } shard || shard == World) return work;
        return () => RunAsync(shard, work);
    }

    /// <summary>Work touched a session (a send, its state lock): counted when the session belongs to another loop.</summary>
    public void Touch(GameSession session, string kind)
    {
        if (!Enabled) return;
        Count(ShardOf(session), kind);
    }

    /// <summary>Work touched the units of a runtime map.</summary>
    public void TouchMap(long worldScene, string kind)
    {
        if (!Enabled || worldScene == 0) return;
        Count(ShardOf(worldScene), kind);
    }

    /// <summary>The loop of a runtime map, counting the access as a touch of that map (a loop's state of the map). No
    /// map (0) is the world's and is not placed.</summary>
    public int OwnerOfMap(long worldScene, string kind)
    {
        if (!Enabled || worldScene == 0) return World;
        int owner = ShardOf(worldScene);
        Count(owner, kind);
        return owner;
    }

    /// <summary>Work touched what the world loop owns (a shared entity's reservation or write, the realm).</summary>
    public void TouchWorld(string kind)
    {
        if (!Enabled) return;
        Count(World, kind);
    }

    /// <summary>Work touched a role: the loop its handover runs on while it is handed over, else its session's loop
    /// when online, the world's when offline.</summary>
    public void TouchRole(long roleId, string kind)
    {
        if (!Enabled) return;
        Count(RoleShard(roleId), kind);
    }

    /// <summary>
    /// A reservation of a role, or a write of its row: inside a world family's operation on the world's loop it is a
    /// remote reservation (counted as remote), anywhere else a <see cref="TouchRole"/>.
    /// </summary>
    public void ReserveRole(long roleId, string kind)
    {
        if (!Enabled) return;
        int owner = RoleShard(roleId);
        if (owner != World && Current == World && (_family.Value || _commitFrom.Value == owner))
        {
            Interlocked.Increment(ref _touches);
            Interlocked.Increment(ref _remote);
            return;
        }
        Count(owner, kind);
    }

    /// <summary>Runs a world family's operation (a team's) on the world's loop: its members' role reservations and row
    /// writes are remote (<see cref="ReserveRole"/>). Other world work that reserves a member's role still counts.</summary>
    public async Task RunWorldFamilyAsync(Func<Task> work)
    {
        _family.Value = true;
        await work();
    }

    /// <summary>A shared entity's write from a map loop (stage E1): its check, write and record run on the world's loop;
    /// the caller resumes on its own loop. Only the roles of the caller's loop are its remote work there: a role of
    /// another map loop still counts. Counted apart (worldCommits): the hop still holds the map loop's keys (E2).</summary>
    public async Task<T> RunOnWorldAsync<T>(Func<Task<T>> work)
    {
        Interlocked.Increment(ref _worldCommits);
        _commitFrom.Value = Current;
        if (_loop.OnOtherLane(World)) return await _loop.HopAsync(this, World, work);
        if (Current != World) _current.Value = World;
        return await work();
    }

    private readonly AsyncLocal<int?> _commitFrom = new();
    private long _worldCommits, _heldHops, _heldHopsToWorld;

    /// <summary>A hop to a session's loop under another loop's keys (<see cref="GameLoop.OnSessionAsync"/>). One from a
    /// map loop to the world is counted apart too (heldHopsToWorld): with a thread per loop (stage E2.3) the map's lane
    /// then waits on the world's with keys held, the direction the design keeps at zero. A world commit from a map loop
    /// (<see cref="RunOnWorldAsync{T}"/>) is the same direction and is counted as worldCommits only.</summary>
    internal void CountHeldHop(int target)
    {
        Interlocked.Increment(ref _heldHops);
        if (target == World && Current != World) Interlocked.Increment(ref _heldHopsToWorld);
    }

    /// <summary>The world's loop holding Realm: after the split Realm stops every map loop while it runs (E-design §3), so
    /// its work touches any loop's state in place. Only the world's loop may hold Realm, and only while the scope lasts.</summary>
    internal bool UnderRealm => Current == World && _loop.CurrentWork?.Ownership is { RealmAdmittedAt: not 0, Active: true };

    private readonly AsyncLocal<bool> _family = new();

    private int RoleShard(long roleId) => _handovers.TryGetValue(roleId, out int handover) ? handover
        : Sessions?.Invoke(roleId) is { } session ? ShardOf(session) : World;

    /// <summary>
    /// A role's handover pins its loop (<see cref="GameSession.HandoverShard"/>) until it finishes; null ends the pin. A
    /// replaced connection leaves the registry's role index before its handover finishes, so the role is found here.
    /// </summary>
    internal void HandingOver(long roleId, int? shard)
    {
        if (shard is { } pinned) _handovers[roleId] = pinned;
        else _handovers.TryRemove(roleId, out _);
    }

    private void Count(int owner, string kind)
    {
        int current = Current;
        Interlocked.Increment(ref _touches);
        if (owner == current) return;
        if (UnderRealm) { Interlocked.Increment(ref _underRealm); return; }
        long n = Interlocked.Increment(ref _violations);
        string origin = $"{kind} {Label(current)}->{Label(owner)} {Origin()}";
        string? site = n % StackSampleEvery == 1 ? $"{kind} {Site()}" : null;
        lock (_sync)
        {
            Add(_byOrigin, origin);
            if (site != null) Add(_bySite, site);
        }
    }

    private static string Label(int shard) => shard == World ? "W" : "M";

    private static void Add(Dictionary<string, long> counts, string key)
    {
        if (counts.TryGetValue(key, out long count)) counts[key] = count + 1;
        else if (counts.Count < MaxKeys) counts[key] = 1;
    }

    private string Origin()
    {
        var work = _loop.CurrentWork;
        return work == null ? "off-loop" : work.Ownership?.Origin ?? _loop.PermitWork(work);
    }

    /// <summary>The first frames of the caller outside the plumbing (this class, the session, async machinery).</summary>
    private static string Site()
    {
        var frames = new StackTrace(2, false).GetFrames();
        var names = new List<string>(MaxStackFrames);
        foreach (var frame in frames)
        {
            var method = frame.GetMethod();
            var type = method?.DeclaringType;
            if (method == null || type == null) continue;
            // Compiler types (async state machines, lambdas, closures) nest in the type that declared the method.
            var owner = type;
            while (owner.Name.StartsWith('<') && owner.DeclaringType != null) owner = owner.DeclaringType;
            string? ns = owner.Namespace;
            if (ns == null || !ns.StartsWith("Ro3Emu", StringComparison.Ordinal)) continue;
            if (owner == typeof(LoopShards) || owner == typeof(GameSession) || owner == typeof(GameLoop) || owner == typeof(Maps.WorldUnit)
                || owner.IsGenericType && (owner.GetGenericTypeDefinition() == typeof(Maps.UnitMap<>) || owner.GetGenericTypeDefinition() == typeof(SessionMap<>)
                    || owner.GetGenericTypeDefinition() == typeof(ShardLocal<>)))
                continue;
            string label = GameLoop.Friendly(type, method.Name == "MoveNext" && type != owner ? "" : method.Name);
            if (names.Count == 0 || names[^1] != label) names.Add(label);
            if (names.Count == MaxStackFrames) break;
        }
        return names.Count == 0 ? "?" : string.Join(" < ", names);
    }

    public object Snapshot(int top = 40)
    {
        lock (_sync)
            return new
            {
                enabled = Enabled, mapLoops = MapLoops, touches = Interlocked.Read(ref _touches),
                violations = Interlocked.Read(ref _violations), underRealm = Interlocked.Read(ref _underRealm),
                remote = Interlocked.Read(ref _remote), worldCommits = Interlocked.Read(ref _worldCommits),
                heldHops = Interlocked.Read(ref _heldHops), heldHopsToWorld = Interlocked.Read(ref _heldHopsToWorld),
                mapsPerShard = _mapsPerShard.Skip(1).ToArray(), sampleEvery = StackSampleEvery,
                lanes = _loop.ParkStats,
                byOrigin = _byOrigin.OrderByDescending(x => x.Value).Take(top).ToDictionary(x => x.Key, x => x.Value),
                bySite = _bySite.OrderByDescending(x => x.Value).Take(top).ToDictionary(x => x.Key, x => x.Value),
            };
    }

    public void Reset()
    {
        lock (_sync)
        {
            Interlocked.Exchange(ref _touches, 0);
            Interlocked.Exchange(ref _violations, 0);
            Interlocked.Exchange(ref _underRealm, 0);
            Interlocked.Exchange(ref _worldCommits, 0);
            Interlocked.Exchange(ref _heldHops, 0);
            Interlocked.Exchange(ref _heldHopsToWorld, 0);
            Interlocked.Exchange(ref _remote, 0);
            _byOrigin.Clear();
            _bySite.Clear();
        }
    }
}
