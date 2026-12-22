namespace Ro3Emu.Server.Game;

public sealed partial class GameLoop
{
    /// <summary>The registered sessions the shard views are built from (the session registry, wired at composition).</summary>
    internal Func<IReadOnlyList<GameSession>>? ShardSessions { get; set; }

    /// <summary>
    /// Steps <paramref name="ticker"/> once per loop when its <see cref="IShardTicker.Interval"/> is up, each step inside
    /// that loop's shard with the sessions it owns. A step that throws does not stop the other loops' steps. With a lane
    /// per loop (Loops:Threads) each lane steps only its own loop's view, but the world's lane with the others parked runs
    /// every loop (<see cref="InvokeExclusiveAsync{T}"/>), as does a step from off the loop (a test's).
    /// </summary>
    public void TickShards(IShardTicker ticker, GameTime time)
    {
        var lane = CurrentLane ?? W;
        if (lane.ShardTickerDue.TryGetValue(ticker, out var due) ? time.Now < due : time.Now < ticker.Interval) return;
        lane.ShardTickerDue[ticker] = time.Now + ticker.Interval;
        var views = ShardViews(lane);
        var steps = views.AsSpan();
        if (Threaded && CurrentLane != null && !(_parked && lane == W)) steps = steps.Slice(lane.Index, 1);
        foreach (var view in steps)
        {
            using var shard = Shards is { } shards ? shards.Enter(view.Shard) : default;
            try { ticker.Tick(time, view); }
            catch (Exception e) { LogShardTickerFailed(_log, e, ticker.GetType().Name, view.Shard); }
        }
    }

    /// <summary>The sessions with a role grouped by the loop that owns them, built once per tick of the lane.</summary>
    /// <remarks>The tick whose ticker pass built the views is kept; other callers (tests stepping a ticker) always rebuild.</remarks>
    private ShardView[] ShardViews(Lane lane)
    {
        if (lane.InTickerPass && lane.ShardViewsTick == lane.TickSerial && lane.ShardViews.Length > 0) return lane.ShardViews;
        lane.ShardViewsTick = lane.InTickerPass ? lane.TickSerial : -1;
        int count = (Shards?.MapLoops ?? 0) + 1;
        if (lane.ShardViews.Length != count)
        {
            lane.ShardViews = new ShardView[count];
            for (int i = 0; i < count; i++) lane.ShardViews[i] = new ShardView(i);
        }
        foreach (var view in lane.ShardViews) { view.SessionList.Clear(); view.PlayerList.Clear(); }
        foreach (var session in ShardSessions?.Invoke() ?? [])
        {
            if (session.Role == null) continue;
            var view = lane.ShardViews[Shards?.ShardOf(session) ?? LoopShards.World];
            view.SessionList.Add(session);
            if (!session.IsBot) view.PlayerList.Add(session);
        }
        return lane.ShardViews;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Ticker {Ticker} failed on shard {Shard}")]
    private static partial void LogShardTickerFailed(ILogger logger, Exception exception, string ticker, int shard);
}
