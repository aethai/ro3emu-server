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
/// <item>A map runtime is placed on the map loop with the fewest maps when work first asks for it, and stays there.</item>
/// <item>A map's tick runs on its map's shard.</item>
/// <item>A client request runs on its session's shard; posts and timers it starts carry that shard
/// (<see cref="GameLoop.Post"/>, <see cref="GameLoop.Schedule"/>), awaits carry it as an async local.</item>
/// </list>
/// </summary>
public sealed class LoopShards
{
    public const int World = 0;
    private const int StackSampleEvery = 64, MaxStackFrames = 4, MaxKeys = 400;

    private readonly AsyncLocal<int?> _current = new();
    private readonly GameLoop _loop;
    private readonly object _sync = new();
    private readonly Dictionary<long, int> _placement = [];
    private readonly int[] _mapsPerShard;
    private readonly Dictionary<string, long> _byOrigin = [];
    private readonly Dictionary<string, long> _bySite = [];
    private long _touches, _violations;

    public LoopShards(GameLoop loop, IOptions<ServerOptions> options)
    {
        _loop = loop;
        MapLoops = Math.Clamp(options.Value.Loops.MapLoops, 0, 64);
        _mapsPerShard = new int[MapLoops + 1];
        if (Enabled) loop.Shards = this;
    }

    public int MapLoops { get; }
    public bool Enabled => MapLoops > 0;

    /// <summary>The shard the running work belongs to.</summary>
    public int Current => _current.Value ?? World;

    /// <summary>The map loop of a runtime map (its WorldScene), placed on first use.</summary>
    public int ShardOf(long worldScene)
    {
        if (!Enabled) return World;
        lock (_sync)
        {
            if (_placement.TryGetValue(worldScene, out int shard)) return shard;
            shard = 1;
            for (int i = 2; i <= MapLoops; i++) if (_mapsPerShard[i] < _mapsPerShard[shard]) shard = i;
            _mapsPerShard[shard]++;
            _placement[worldScene] = shard;
            return shard;
        }
    }

    /// <summary>The loop that would own the session: its map's, or the world's before it has one.</summary>
    public int ShardOf(GameSession session) =>
        !Enabled || session.Role == null || session.SceneEntry == 0 ? World : ShardOf(session.WorldScene);

    /// <summary>Runs <paramref name="work"/> (and everything it awaits) on <paramref name="shard"/>.</summary>
    public async Task RunAsync(int shard, Func<Task> work)
    {
        _current.Value = shard;
        await work();
    }

    /// <summary>Synchronous work (a map's tick) on <paramref name="shard"/> until the scope is disposed.</summary>
    internal Scope Enter(int shard)
    {
        var previous = _current.Value;
        _current.Value = shard;
        return new Scope(this, previous);
    }

    internal readonly struct Scope(LoopShards shards, int? previous) : IDisposable
    {
        public void Dispose() => shards._current.Value = previous;
    }

    /// <summary>Queued work keeps the shard of the work that queued it.</summary>
    internal Func<Task> Bind(Func<Task> work)
    {
        if (_current.Value is not { } shard) return work;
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
        if (!Enabled) return;
        Count(ShardOf(worldScene), kind);
    }

    private void Count(int owner, string kind)
    {
        int current = Current;
        bool violation = owner != current;
        string? origin = null, site = null;
        long n;
        lock (_sync)
        {
            _touches++;
            if (!violation) return;
            n = ++_violations;
        }
        origin = $"{kind} {(current == World ? "W" : "M")}->{(owner == World ? "W" : "M")} {Origin()}";
        if (n % StackSampleEvery == 1) site = $"{kind} {Site()}";
        lock (_sync)
        {
            Add(_byOrigin, origin);
            if (site != null) Add(_bySite, site);
        }
    }

    private static void Add(Dictionary<string, long> counts, string key)
    {
        if (counts.TryGetValue(key, out long count)) counts[key] = count + 1;
        else if (counts.Count < MaxKeys) counts[key] = 1;
    }

    private string Origin()
    {
        var work = _loop.CurrentWork;
        return work?.Ownership?.Origin ?? work?.WorkName ?? work?.Name ?? "off-loop";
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
            if (type == null) continue;
            // An async method's body is MoveNext of a compiler-generated type nested in the real one.
            var owner = type.Name.StartsWith('<') && type.DeclaringType != null ? type.DeclaringType : type;
            string? ns = owner.Namespace;
            if (ns == null || !ns.StartsWith("Ro3Emu", StringComparison.Ordinal)) continue;
            if (owner == typeof(LoopShards) || owner == typeof(GameSession) || owner == typeof(GameLoop)) continue;
            string name = type == owner ? method!.Name : type.Name.Split('>')[0].TrimStart('<');
            string label = $"{owner.Name}.{name}";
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
                enabled = Enabled, mapLoops = MapLoops, touches = _touches, violations = _violations,
                mapsPerShard = _mapsPerShard.Skip(1).ToArray(), sampleEvery = StackSampleEvery,
                byOrigin = _byOrigin.OrderByDescending(x => x.Value).Take(top).ToDictionary(x => x.Key, x => x.Value),
                bySite = _bySite.OrderByDescending(x => x.Value).Take(top).ToDictionary(x => x.Key, x => x.Value),
            };
    }

    public void Reset()
    {
        lock (_sync) { _touches = 0; _violations = 0; _byOrigin.Clear(); _bySite.Clear(); }
    }
}
