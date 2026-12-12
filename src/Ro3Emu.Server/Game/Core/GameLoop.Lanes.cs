using System.Collections.Concurrent;

namespace Ro3Emu.Server.Game;

public sealed partial class GameLoop
{
    /// <summary>
    /// One thread of the loop with its own queue, timers, tickers and tick phase. Without Loops:Threads the loop has one
    /// lane, which runs every logical loop (<see cref="LoopShards"/>); with it (stage E2.3,
    /// re/arch-review-2026-12-01/E2.3-threads.md) each logical loop has a lane of its own: lane i runs shard i. Admission,
    /// drain and permits stay the loop's.
    /// </summary>
    internal sealed class Lane(GameLoop loop, int index)
    {
        /// <summary>The lane whose thread is running (null off every loop).</summary>
        [ThreadStatic] internal static Lane? Current;

        public GameLoop Loop { get; } = loop;
        /// <summary>The logical loop the lane runs (<see cref="LoopShards.World"/> for lane 0).</summary>
        public int Index { get; } = index;
        public Thread Thread { get; set; } = null!;
        /// <summary>The lane's context outside any admitted work.</summary>
        public LoopContext Context { get; set; } = null!;
        public BlockingCollection<(SendOrPostCallback Callback, object? State, long EnqueuedAt, WorkPermit Permit)> Queue { get; } = [];
        public AutoResetEvent WorkAvailable { get; } = new(false);
        public List<IGameTicker> Tickers { get; } = [];
        public IGameTicker[] TickersSnapshot { get; set; } = [];
        // Ordered by deadline, then by the order they were scheduled in (Seq).
        public PriorityQueue<Func<Task>, (TimeSpan Due, long Seq)> Timers { get; } = new();
        public long TimerSeq;
        public TimeSpan LastTick;
        /// <summary>The last tick's time: a timer due by then that the tick did not start is a leftover (Run).</summary>
        public TimeSpan LeftoverDueBy = TimeSpan.MinValue;
        public long LeftoverSeq;
        public bool LeftoversRefused;
        public TimeSpan NextTick = TickInterval;
        public long TickSerial;
        /// <summary>The serial of the work running on the lane, from the loop's one counter (unique across lanes).</summary>
        public long WorkSerial;
        public long LastBurst;
        // Shard tickers (GameLoop.ShardTickers.cs): each lane steps them on its own schedule and views.
        public readonly Dictionary<IShardTicker, TimeSpan> ShardTickerDue = new(ReferenceEqualityComparer.Instance);
        public ShardView[] ShardViews = [];
        public long ShardViewsTick = -1;
        public bool InTickerPass;
    }

    private Lane NewLane(int index)
    {
        var lane = new Lane(this, index);
        lane.Thread = new Thread(() => Run(lane)) { IsBackground = true, Name = index == 0 ? "game-loop" : $"game-loop-{index}" };
        lane.Context = new LoopContext(this, null, lane);
        return lane;
    }

    /// <summary>
    /// Loops:Threads (stage E2.3): a lane per map loop besides the world's, from <see cref="LoopShards"/> before the loop
    /// starts.
    /// </summary>
    internal void UseLanes(int mapLoops)
    {
        lock (_lifecycle)
        {
            if (_started) throw new InvalidOperationException("Lanes are set before the game loop starts.");
            _lanes = [W, .. Enumerable.Range(1, mapLoops).Select(NewLane)];
            // Tickers registered before the split was known move to their lanes.
            foreach (var ticker in W.Tickers.ToArray())
            {
                var lanes = TickerLanes(ticker);
                _tickerLanes[ticker] = lanes;
                if (lanes is [var only] && only == W) continue;
                W.Tickers.Remove(ticker);
                foreach (var lane in lanes) lane.Tickers.Add(ticker);
            }
            foreach (var lane in _lanes) lane.TickersSnapshot = [.. lane.Tickers];
        }
    }

    /// <summary>Whether each logical loop has a thread of its own (Loops:Threads).</summary>
    internal bool Threaded => _lanes.Length > 1;

    /// <summary>The lane running now, when it is one of this loop's.</summary>
    private Lane? CurrentLane => Lane.Current is { } lane && lane.Loop == this ? lane : null;

    /// <summary>The lane that runs <paramref name="shard"/>: its own with Loops:Threads, otherwise the only one.</summary>
    private Lane LaneOf(int shard) => (uint)shard < (uint)_lanes.Length ? _lanes[shard] : W;

    /// <summary>The lane for work queued now: the lane of the logical loop it keeps (<see cref="LoopShards.Bind"/>).</summary>
    private Lane QueueLane(bool bind) => bind && Shards is { } shards ? LaneOf(shards.Current) : W;

    /// <summary>Whether <paramref name="shard"/> runs on another lane than the running one (a hop is a message).</summary>
    internal bool OnOtherLane(int shard) => Threaded && CurrentLane is { } lane && LaneOf(shard) != lane;

    private long _workSerial;

    /// <summary>A new work serial for <paramref name="lane"/>'s next item: one counter for every lane, so a memo keyed by it
    /// (CharacterService.Stats) never matches work of another lane.</summary>
    private void NextWork(Lane lane) => lane.WorkSerial = Interlocked.Increment(ref _workSerial);

    private void WakeLanes()
    {
        foreach (var lane in _lanes) lane.WorkAvailable.Set();
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the lane of <paramref name="shard"/> (stage E2.3): a message to that lane's thread
    /// under a permit of its own, a child of the caller's (two hops of one caller to two loops run at once, and a permit's
    /// state is one thread's). The work keeps the caller's execution context (its logical loop, owner scope, followed
    /// session) and its awaits come back to that lane; the caller's own await comes back to the caller's lane.
    /// </summary>
    internal Task<T> HopAsync<T>(int shard, Func<Task<T>> work)
    {
        var lane = LaneOf(shard);
        if (!TryAdmit("hop", cleanup: false, out var permit)) return Task.FromCanceled<T>(new CancellationToken(true));
        permit.Ownership = CurrentWork?.Ownership; // awaited nested work borrows the scope, as TrackAsync's does
        permit.Work = work;
        var context = ExecutionContext.Capture();
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Start()
        {
            _currentPermit.Value = permit; // the captured context carries the caller's
            _ = Complete(work, done, permit);
        }
        EnqueueAdmitted(_ =>
        {
            if (context == null) Start();
            else ExecutionContext.Run(context, static state => ((Action)state!)(), (Action)Start);
        }, null, permit, lane);
        return done.Task;
    }

    /// <summary>Runs an action on <paramref name="lane"/>'s thread: in place when it is running or not started.</summary>
    private void OnLane(Lane lane, Action action)
    {
        if (CurrentLane == lane || !lane.Thread.IsAlive) action();
        else PostCore(() => { action(); return Task.CompletedTask; }, bind: false, lane: lane);
    }

    // The lanes a ticker runs on: a map's on its map loop's, a shard ticker on every lane (each steps its own view).
    private readonly ConcurrentDictionary<IGameTicker, Lane[]> _tickerLanes = new(ReferenceEqualityComparer.Instance);

    private Lane[] TickerLanes(IGameTicker ticker)
    {
        if (!Threaded) return [W];
        if (ticker is IShardTicker) return _lanes;
        if (ticker is Maps.MapInstance map && Shards is { } shards) return [LaneOf(shards.ShardOf(map.SceneEntry))];
        return [W];
    }
}
