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
/// State a service keeps once per loop (a dirty set, a sweep cursor, a scratch list). Sized from the loop split on
/// first use, so a service may create it before <see cref="LoopShards"/> exists.
/// </summary>
public sealed class ShardLocal<T>(GameLoop loop, Func<T> create)
{
    private T[]? _items;

    public T this[int shard] => (_items ??= Create())[shard];

    /// <summary>The value of the loop that owns <paramref name="session"/> now.</summary>
    public T For(GameSession session) => this[loop.Shards?.ShardOf(session) ?? LoopShards.World];

    /// <summary>Every loop's value (the split off: one).</summary>
    public IReadOnlyList<T> All => _items ??= Create();

    private T[] Create()
    {
        var items = new T[(loop.Shards?.MapLoops ?? 0) + 1];
        for (int i = 0; i < items.Length; i++) items[i] = create();
        return items;
    }
}
