namespace Ro3Emu.Server.Game;

/// <summary>
/// A ticker that steps the sessions of each loop separately (stage E1.2 of the loop split). Its
/// <see cref="IGameTicker.Tick"/> hands over to <see cref="GameLoop.TickShards"/>, which calls
/// <see cref="Tick(GameTime, ShardView)"/> once per loop every <see cref="Interval"/>, inside that loop's shard, with the
/// sessions that loop owns. With the split off there is one call with every session. A step must stay synchronous and
/// must not move or detach a session; work it starts goes through the session's own posts (PostOwned, PostRuntimeOn).
/// </summary>
public interface IShardTicker : IGameTicker
{
    /// <summary>How often the loop steps this ticker (zero: every tick). The loop keeps the due time, so a step never
    /// throttles itself with a field shared by all loops.</summary>
    TimeSpan Interval { get; }

    void Tick(GameTime time, ShardView shard);
}

/// <summary>The sessions with a role that one loop owns during this tick (built once per tick by the loop).</summary>
public sealed class ShardView(int shard)
{
    internal readonly List<GameSession> SessionList = [], PlayerList = [];

    public int Shard { get; } = shard;
    public bool IsWorld => Shard == LoopShards.World;

    /// <summary>Every session with a role, in-process bots included.</summary>
    public IReadOnlyList<GameSession> Sessions => SessionList;

    /// <summary>The sessions of real players (no bots): what persistence tickers walk.</summary>
    public IReadOnlyList<GameSession> Players => PlayerList;
}

/// <summary>
/// State a service keeps once per loop (a dirty set, a sweep cursor, a scratch list). Sized from the loop split when
/// used, so a service may create it before <see cref="LoopShards"/> exists (a value made before keeps its place as
/// the world's). Lanes of the loop (Loops:Threads) size it under a lock.
/// </summary>
public sealed class ShardLocal<T>(GameLoop loop, Func<T> create)
{
    private T[] _items = [];
    private readonly Lock _grow = new();

    public T this[int shard] => Items()[shard];

    /// <summary>The value of the loop that owns <paramref name="session"/> now.</summary>
    public T For(GameSession session) => this[loop.Shards?.ShardOf(session) ?? LoopShards.World];

    /// <summary>The value of the loop that runs the map <paramref name="worldScene"/>: state of that map, so stage E1 counts
    /// the access as a touch of the map.</summary>
    public T ForMap(long worldScene) => this[loop.Shards?.OwnerOfMap(worldScene, "map-local") ?? LoopShards.World];

    /// <summary>Every loop's value (the split off: one).</summary>
    public IReadOnlyList<T> All => Items();

    private T[] Items()
    {
        int count = (loop.Shards?.MapLoops ?? 0) + 1;
        var current = Volatile.Read(ref _items);
        if (current.Length == count) return current;
        // Loops:Threads: lanes may size it at once; one of them builds it.
        lock (_grow)
        {
            current = _items;
            if (current.Length == count) return current;
            var items = new T[count];
            for (int i = 0; i < count; i++) items[i] = i < current.Length ? current[i] : create();
            Volatile.Write(ref _items, items);
            return items;
        }
    }
}
