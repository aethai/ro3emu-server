using System.Collections.Concurrent;
using System.Diagnostics;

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
        public Diagnostics.TickHistory? History;
        public long? CombatScene;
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
        public bool CheckLeftovers;
        public TimeSpan NextTick = TickInterval;
        /// <summary>The serial of the lane's tick, from the loop's one counter: a cache keyed by it ("the tick moved on")
        /// never matches a tick of another lane.</summary>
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
    internal void UseLanes(int mapLoops, bool staggerTicks)
    {
        using (EnterLifecycle())
        {
            if (_started) throw new InvalidOperationException("Lanes are set before the game loop starts.");
            _lanes = [W, .. Enumerable.Range(1, mapLoops).Select(NewLane)];
            // All lanes use the same monotonic start. Stagger the first map deadlines only.
            // Run adds whole intervals, preserving these offsets even after a missed tick.
            if (staggerTicks)
                for (int i = 1; i < _lanes.Length; i++)
                    _lanes[i].NextTick = TimeSpan.FromTicks(TickInterval.Ticks * i / _lanes.Length);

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
    /// <remarks>Not while the map lanes are parked (<see cref="InvokeExclusiveAsync{T}"/>): the world's lane runs every loop then.</remarks>
    internal bool OnOtherLane(int shard) => Threaded && CurrentLane is { } lane && LaneOf(shard) != lane && !(_parked && lane == W);

    private long _workSerial, _tickSerial;

    /// <summary>A new work serial for <paramref name="lane"/>'s next item: one counter for every lane, so a memo keyed by it
    /// (CharacterService.Stats) never matches work of another lane.</summary>
    private void NextWork(Lane lane) => lane.WorkSerial = Interlocked.Increment(ref _workSerial);

    /// <summary>The items queued on every lane.</summary>
    private int QueuedTotal()
    {
        int total = 0;
        foreach (var lane in _lanes) total += lane.Queue.Count;
        return total;
    }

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
    internal Task<T> HopAsync<T>(LoopShards shards, int shard, Func<Task<T>> work)
    {
        var lane = LaneOf(shard);
        var context = ExecutionContext.Capture();
        using (EnterLifecycle())
        {
            if (!TryAdmitLocked("hop", cleanup: false, out var permit)) return Task.FromCanceled<T>(new CancellationToken(true));
            permit.Ownership = CurrentWork?.Ownership; // awaited nested work borrows the scope, as TrackAsync's does
            permit.Hop = true;
            permit.Work = work;
            var hop = new LaneHop<T>(context, permit, shards, shard, work);
            EnqueueAdmittedLocked(static state => ((LaneHop<T>)state!).Run(), hop, permit, lane);
            return hop.Done.Task;
        }
    }

    // Both callbacks are static. Only this message carries per-hop state, including the
    // captured caller context and the child permit that must replace the caller's permit.
    private sealed class LaneHop<T>(ExecutionContext? context, WorkPermit permit, LoopShards shards,
        int shard, Func<Task<T>> work)
    {
        internal readonly TaskCompletionSource<T> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Run()
        {
            if (context == null) Start();
            else ExecutionContext.Run(context, static state => ((LaneHop<T>)state!).Start(), this);
        }

        private void Start()
        {
            var loop = permit.Owner;
            if (loop._currentPermit.Value != permit) loop._currentPermit.Value = permit;
            using var scope = shards.Enter(shard);
            _ = loop.Complete(work, Done, permit);
        }
    }

    // Parking (stage E2.3d, E2.3-threads.md §3 "Realm v1"): while exclusive work runs on the world's lane, the map lanes
    // wait at a barrier, as the one thread let nothing else run. Only between its awaits, as with one thread: while it
    // waits (a reservation, a write) the other loops run on, so it never waits for work a parked lane holds.
    private int _parkDepth, _itemParks;
    private ManualResetEventSlim? _release;
    private volatile bool _parked;
    private long _parks, _parkWaitTicks, _realmParks, _realmOffWorld, _parkedFrom;

    /// <summary>What parked the map lanes, for the metrics: the reservation it holds (a Realm admission), else its work.</summary>
    private string ParkerName() => _currentPermit.Value is { } permit ? permit.Ownership is { } scope ? scope.RealmLabel ?? scope.Origin : PermitWork(permit) : "(no work)";

    private string _parker = "";

    /// <summary>How often the map lanes were parked, how long the world's lane waited for them to arrive, how many of the
    /// parks were Realm admissions (<see cref="HoldRealm"/>), and how many Realm admissions ran on a map lane (not
    /// parked: the realm is not still for them).</summary>
    internal object ParkStats => new
    {
        parks = Interlocked.Read(ref _parks), parkWaitMs = Interlocked.Read(ref _parkWaitTicks) * 1000.0 / Stopwatch.Frequency,
        realmParks = Interlocked.Read(ref _realmParks), realmOffWorld = Interlocked.Read(ref _realmOffWorld),
    };

    /// <summary>
    /// A Realm admission (E2.3-threads.md §3 "Realm v1"): a scope that holds the realm still sees it still with Loops:Threads.
    /// On the world's lane the scope's work becomes exclusive: the map lanes park now, for the rest of the running work
    /// unit (an item, a timer or a ticker: <see cref="UnparkItem"/>), and for its later items until
    /// <see cref="ReleaseRealm"/>. Returns whether it did (to undo).
    /// </summary>
    internal bool HoldRealm(WorkPermit permit)
    {
        if (!Threaded || CurrentLane is not { } lane) return false;
        if (lane != W) { Interlocked.Increment(ref _realmOffWorld); return false; }
        if (permit.Exclusive) return false;
        long parks = Interlocked.Read(ref _parks);
        Park();
        _itemParks++;
        permit.Exclusive = true;
        if (Interlocked.Read(ref _parks) != parks) Interlocked.Increment(ref _realmParks);
        return true;
    }

    internal static void ReleaseRealm(WorkPermit permit, bool held)
    {
        if (held) permit.Exclusive = false;
    }

    /// <summary>Unparks what <see cref="HoldRealm"/> parked in the work unit that ends on the world's lane.</summary>
    private void UnparkItem()
    {
        for (; _itemParks > 0; _itemParks--) Unpark();
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the world's lane with every map lane parked while it runs (not while it awaits):
    /// none of them ticks, runs a timer or takes an item, and a hop to a map loop runs in place on the world's lane.
    /// What <see cref="InvokeAsync{T}"/> from off the loop does with Loops:Threads; on the loop it runs in place.
    /// </summary>
    internal Task<T> InvokeExclusiveAsync<T>(Func<Task<T>> work)
    {
        if (!Threaded || IsOnLoop) return InvokeAsync(work);
        return InvokeOnAsync(W, work, exclusive: true);
    }

    /// <summary>Whether an item of <paramref name="permit"/> runs with the map lanes parked: exclusive work on the world's
    /// lane and the nested work it awaits (TrackAsync); not work it posts or detaches, which is ordinary work.</summary>
    private bool ParksLanes(Lane lane, WorkPermit permit) => permit.Exclusive && lane == W && Threaded;

    /// <summary>Stops every map lane at a barrier and returns once all of them are there. A lane only finishes the item it
    /// runs: no item of a lane waits for the world's lane on its thread, so this does not deadlock.</summary>
    private void Park()
    {
        if (_parkDepth++ > 0) return;
        _parker = ParkerName();
        var release = _release = new ManualResetEventSlim(false);
        var arrived = new CountdownEvent(1); // not disposed: the last lane may still be signalling it
        foreach (var lane in _lanes.AsSpan(1))
        {
            // The map lanes start before the world's, so one not alive has exited (the loop stopped).
            if (!lane.Thread.IsAlive) continue;
            // A follow-up of the exclusive work's permit: admitted while the loop drains as well. A lane left running
            // would run beside work that takes its loop for its own: refuse rather than run it.
            if (!TryAdmit("park", cleanup: false, out var permit))
            {
                release.Set();
                _release = null;
                _parkDepth--;
                throw new InvalidOperationException("The game loop could not park its map lanes.");
            }
            arrived.AddCount();
            EnqueueAdmitted(_ =>
            {
                try
                {
                    arrived.Signal();
                    long start = lane.History != null ? Stopwatch.GetTimestamp() : 0;
                    release.Wait();
                    lane.History?.Park(start);
                }
                finally { Release(permit); }
            }, null, permit, lane);
        }
        long waitFrom = _parkedFrom = Stopwatch.GetTimestamp();
        arrived.Signal();
        arrived.Wait();
        W.History?.Park(waitFrom);
        _parked = true;
        Interlocked.Increment(ref _parks);
        Interlocked.Add(ref _parkWaitTicks, Stopwatch.GetTimestamp() - waitFrom);
    }

    private void Unpark()
    {
        if (--_parkDepth > 0) return;
        _parked = false;
        _release!.Set();
        _release = null;
        _metrics?.RecordPark(_parker, Stopwatch.GetElapsedTime(_parkedFrom).TotalMilliseconds);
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
