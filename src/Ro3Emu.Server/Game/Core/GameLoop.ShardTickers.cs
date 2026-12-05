namespace Ro3Emu.Server.Game;

public sealed partial class GameLoop
{
    private readonly Dictionary<IShardTicker, TimeSpan> _shardTickerDue = new(ReferenceEqualityComparer.Instance);
    private ShardView[] _shardViews = [];
    /// <summary>The tick whose ticker pass built the views; other callers (tests stepping a ticker) always rebuild.</summary>
    private long _shardViewsTick = -1;
    private bool _inTickerPass;

    /// <summary>The registered sessions the shard views are built from (the session registry, wired at composition).</summary>
    internal Func<IReadOnlyList<GameSession>>? ShardSessions { get; set; }

    /// <summary>
    /// Steps <paramref name="ticker"/> once per loop when its <see cref="IShardTicker.Interval"/> is up, each step inside
    /// that loop's shard with the sessions it owns. A step that throws does not stop the other loops' steps.
    /// </summary>
    public void TickShards(IShardTicker ticker, GameTime time)
    {
        if (_shardTickerDue.TryGetValue(ticker, out var due) ? time.Now < due : time.Now < ticker.Interval) return;
        _shardTickerDue[ticker] = time.Now + ticker.Interval;
        foreach (var view in ShardViews())
        {
            using var shard = Shards is { } shards ? shards.Enter(view.Shard) : default;
            try { ticker.Tick(time, view); }
            catch (Exception e) { LogShardTickerFailed(_log, e, ticker.GetType().Name, view.Shard); }
        }
    }

    /// <summary>The sessions with a role grouped by the loop that owns them, built once per tick.</summary>
    private ShardView[] ShardViews()
    {
        if (_inTickerPass && _shardViewsTick == TickSerial && _shardViews.Length > 0) return _shardViews;
        _shardViewsTick = _inTickerPass ? TickSerial : -1;
        int count = (Shards?.MapLoops ?? 0) + 1;
        if (_shardViews.Length != count)
        {
            _shardViews = new ShardView[count];
            for (int i = 0; i < count; i++) _shardViews[i] = new ShardView(i);
        }
        foreach (var view in _shardViews) { view.SessionList.Clear(); view.PlayerList.Clear(); }
        foreach (var session in ShardSessions?.Invoke() ?? [])
        {
            if (session.Role == null) continue;
            var view = _shardViews[Shards?.ShardOf(session) ?? LoopShards.World];
            view.SessionList.Add(session);
            if (!session.IsBot) view.PlayerList.Add(session);
        }
        return _shardViews;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Ticker {Ticker} failed on shard {Shard}")]
    private static partial void LogShardTickerFailed(ILogger logger, Exception exception, string ticker, int shard);
}
