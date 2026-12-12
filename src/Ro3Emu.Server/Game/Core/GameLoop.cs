using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Ro3Emu.Server.Diagnostics;

namespace Ro3Emu.Server.Game;

/// <summary>Something advanced by the game loop's clock (map simulation, regeneration...).</summary>
public interface IGameTicker
{
    void Tick(GameTime time);
}

/// <summary>A tick: monotonic time since the loop started and the step since the previous tick.</summary>
public readonly record struct GameTime(TimeSpan Now, TimeSpan Delta);

public enum GameLoopPhase { Accepting, Quiescing, Draining, Stopped }

public sealed record GameLoopDrainDebt(long Id, string Name, TimeSpan Age, int PendingCallbacks);

public sealed record GameLoopDrainStatus(GameLoopPhase Phase, int Outstanding, int Queued,
    long Rejected, bool Clean, IReadOnlyList<GameLoopDrainDebt> Debt, IReadOnlyList<string> FailedObligations);

/// <summary>
/// The one thread all game logic runs on. Network readers parse messages and hand them over with
/// <see cref="InvokeAsync(Func{Task})"/>; the loop runs them in arrival order and advances every
/// <see cref="IGameTicker"/> every <see cref="TickInterval"/>. A synchronization context keeps <c>await</c>
/// continuations on this thread, so game state needs no locks. Sends to clients are queued per connection
/// (PhonestChannel) and never block the loop.
/// </summary>
public sealed partial class GameLoop : IHostedService, IDisposable
{
    public static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>Time one tick may spend starting due timers (inferred; server tuning). Swing impacts and cast ends are timers
    /// that cost milliseconds each, so 2 ms ran one or two a tick and left them hundreds of milliseconds late on a busy realm.
    /// Stays under the 15 ms tick target.</summary>
    internal const double TimerBudgetMs = 10;
    /// <summary>At most this many timers start inside one tick; the rest run between ticks (Run).</summary>
    internal const int TimersPerTick = 64;

    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State, long EnqueuedAt, WorkPermit Permit)> _queue = [];
    private readonly AutoResetEvent _workAvailable = new(false);
    private readonly ServerMetrics? _metrics;
    private readonly List<IGameTicker> _tickers = [];
    private IGameTicker[] _tickersSnapshot = [];
    // Ordered by deadline, then by the order they were scheduled in (Seq).
    private readonly PriorityQueue<Func<Task>, (TimeSpan Due, long Seq)> _timers = new();
    private long _timerSeq;
    private readonly TimeProvider _time;
    private readonly ILogger<GameLoop> _log;
    private readonly Thread _thread;
    private readonly LoopContext _context;
    private readonly TaskCompletionSource _workerExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lifecycle = new();
    private readonly Dictionary<long, WorkPermit> _outstanding = [];
    private readonly List<string> _failedObligations = [];
    private readonly AsyncLocal<WorkPermit?> _currentPermit = new();
    private long _nextOperationId, _rejected;
    private const int MaxOrdinaryWork = 4096;
    private const int MaxCleanupWork = 4096;
    private int _ordinaryWork, _cleanupWork;
    private GameLoopPhase _phase = GameLoopPhase.Accepting;
    private bool _drainFailed;
    private long _orphanContinuations;
    private readonly HashSet<string> _orphanSites = [];
    /// <summary>Never closes and is never counted as outstanding work.</summary>
    private WorkPermit _orphan = null!;
    private long _startedAt;
    private readonly object _clockSync = new();
    private readonly bool _systemClock;
    private long _wallAnchorMs;
    private long _wallAnchorElapsedMs;
    private volatile bool _started;
    private bool _disposeRequested;
    private bool _queueDisposed;
    private TimeSpan _lastTick;
    /// <summary>The last tick's time: a timer due by then that the tick did not start is a leftover (Run).</summary>
    private TimeSpan _leftoverDueBy = TimeSpan.MinValue;
    private long _leftoverSeq;
    private bool _leftoversRefused;
    private TimeSpan _nextTick = TickInterval;
    private TimeSpan _nextStuckScan;

    public GameLoop(ILogger<GameLoop> log, ServerMetrics? metrics = null, TimeProvider? time = null)
    {
        _log = log;
        _metrics = metrics;
        _time = time ?? TimeProvider.System;
        // A test zone (Ro3Emu:Testing:LocalUtcOffsetMinutes) changes only the local zone: the time is the system's.
        _systemClock = ReferenceEquals(_time, TimeProvider.System) || _time is TestZoneClock;
        _orphan = new WorkPermit(this, 0, "orphan continuation", false, 0) { RefCount = int.MaxValue / 2 };
        _context = new LoopContext(this);
        _thread = new Thread(Run) { IsBackground = true, Name = "game-loop" };
    }

    /// <summary>The realm's unified clock.</summary>
    public TimeProvider Time => _time;

    /// <summary>Monotonic game time.</summary>
    public TimeSpan Now => _started ? _time.GetElapsedTime(_startedAt) : TimeSpan.Zero;

    /// <summary>
    /// Current realm UTC wall clock in Unix milliseconds. Tracks <see cref="TimeProvider.GetUtcNow"/> under real and
    /// controllable fake clocks without double-counting, and advances with monotonic loop time when a test clock pins
    /// its calendar date without overriding <see cref="TimeProvider.GetTimestamp"/>.
    /// The system clock's date moves every millisecond, which is all the anchor would add: it is read without the lock
    /// (the loop reads this hundreds of thousands of times a second, and the lock was 12% of its time at 200 players).
    /// </summary>
    public long NowMs
    {
        get
        {
            long wallMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            if (!_started || _systemClock) return wallMs;
            long elapsedMs = (long)Now.TotalMilliseconds;
            lock (_clockSync)
            {
                if (wallMs != _wallAnchorMs)
                {
                    _wallAnchorMs = wallMs;
                    _wallAnchorElapsedMs = elapsedMs;
                    return wallMs;
                }
                return wallMs + Math.Max(0, elapsedMs - _wallAnchorElapsedMs);
            }
        }
    }

    /// <summary>Current realm UTC wall clock in Unix seconds.</summary>
    public long NowSec => _time.GetUtcNow().ToUnixTimeSeconds();

    internal Ownership.OwnerRegistry? Owners { get; set; }

    /// <summary>Stage E1 accounting: posts and timers keep the shard of the work that queued them.</summary>
    internal LoopShards? Shards { get; set; }
    /// <summary>Admitted work older than this is reported once as stuck, connections excepted (inferred; server tuning).</summary>
    internal TimeSpan StuckWorkAge { get; set; } = TimeSpan.FromSeconds(30);
    // Actual executing callback capability, not an AsyncLocal inherited by detached work.
    internal WorkPermit? CurrentWork => IsOnLoop && SynchronizationContext.Current is LoopContext context ? context.Permit : null;

    public bool IsOnLoop => Thread.CurrentThread == _thread;

    /// <summary>Throws if called from any thread other than the game loop thread.</summary>
    public void AssertOnLoop([CallerMemberName] string? caller = null)
    {
        if (!IsOnLoop)
            throw new InvalidOperationException($"{caller ?? "Operation"} must run on the game loop thread.");
    }

    public Task WorkerExited => _workerExited.Task;
    public bool IsWorkerActive => _started && !_workerExited.Task.IsCompleted;

    public GameLoopPhase Phase { get { lock (_lifecycle) return _phase; } }

    public GameLoopDrainStatus DrainStatus
    {
        get
        {
            lock (_lifecycle)
                return new(_phase, _outstanding.Count, _queueDisposed ? 0 : _queue.Count, _rejected,
                    _phase == GameLoopPhase.Stopped && !_drainFailed,
                    [.. _outstanding.Values.Select(p => new GameLoopDrainDebt(p.Id, p.Name,
                        Stopwatch.GetElapsedTime(p.StartedAt), p.PendingCallbacks))],
                    [.. _failedObligations]);
        }
    }

    /// <summary>Registers a ticker (from the loop or before start).</summary>
    public void Add(IGameTicker ticker)
    {
        if (_thread.IsAlive && !IsOnLoop) Post(() => { _tickers.Add(ticker); _tickersSnapshot = [.. _tickers]; return Task.CompletedTask; });
        else { _tickers.Add(ticker); _tickersSnapshot = [.. _tickers]; }
    }

    public void Remove(IGameTicker ticker) => TryRemove(ticker, null);

    /// <summary>Remove a ticker and run its disposal on the loop. Once shutdown has stopped
    /// ticking, the caller can defer disposal until WorkerExited instead of mutating live state.</summary>
    internal bool TryRemove(IGameTicker ticker, Action? onRemoved)
    {
        if (_thread.IsAlive && !IsOnLoop)
        {
            lock (_lifecycle)
            {
                // A stopped loop never ticks this list again. Test phase and ordinary admission
                // together so shutdown cannot begin between them.
                if (_phase != GameLoopPhase.Accepting) return false;
                Post(() => { RemoveTicker(ticker); onRemoved?.Invoke(); return Task.CompletedTask; });
                return true;
            }
        }
        RemoveTicker(ticker);
        onRemoved?.Invoke();
        return true;
    }

    private void RemoveTicker(IGameTicker ticker)
    {
        _tickers.Remove(ticker);
        _tickersSnapshot = [.. _tickers];
        if (ticker is IShardTicker shardTicker) _shardTickerDue.Remove(shardTicker);
    }

    /// <summary>Runs work on the loop after a delay (hit moments, corpse removal, respawns). Call from the loop.</summary>
    public void Schedule(TimeSpan delay, Func<Task> work) => ScheduleCore(delay, work, bind: true);

    /// <summary>
    /// <paramref name="bind"/> keeps the queueing work's logical loop (<see cref="LoopShards.Bind"/>); work that already
    /// picks its own loop when it runs passes false, so it is not wrapped twice.
    /// </summary>
    private void ScheduleCore(TimeSpan delay, Func<Task> work, bool bind)
    {
        if (Phase != GameLoopPhase.Accepting) return;
        if (bind && Shards != null) work = Shards.Bind(work);
        if (IsOnLoop || !_thread.IsAlive) _timers.Enqueue(work, (Now + delay, ++_timerSeq));
        else PostCore(() => { _timers.Enqueue(work, (Now + delay, ++_timerSeq)); return Task.CompletedTask; }, bind: false);
    }

    /// <summary>Queues work on the loop without waiting for it.</summary>
    public void Post(Func<Task> work) => PostCore(work, bind: true);

    /// <summary><see cref="ScheduleCore"/>'s <paramref name="bind"/> for queued work.</summary>
    private void PostCore(Func<Task> work, bool bind, string name = "post")
    {
        if (bind && Shards != null) work = Shards.Bind(work);
        if (!TryAdmit(name, cleanup: false, out var permit))
            throw new InvalidOperationException("Game loop ordinary work admission is closed or full.");
        permit.Work = work;
        EnqueueAdmitted(_ => _ = RunGuarded(work, permit), null, permit);
    }

    /// <summary>Rejects new ordinary work while retaining already admitted continuations.</summary>
    public void Quiesce()
    {
        StartDrainClock();
        lock (_lifecycle)
        {
            if (_phase == GameLoopPhase.Accepting) _phase = GameLoopPhase.Quiescing;
            _metrics?.RecordLoopLifecycle((int)_phase, _outstanding.Count, _rejected, _drainFailed);
            if (!_queueDisposed) _workAvailable.Set();
        }
    }

    public void ReportCleanupFailure(string obligation)
    {
        lock (_lifecycle)
        {
            _drainFailed = true;
            if (_failedObligations.Count < 64) _failedObligations.Add(obligation);
            _metrics?.RecordLoopLifecycle((int)_phase, _outstanding.Count, _rejected, true);
        }
    }

    private bool TryAdmit(string name, bool cleanup, out WorkPermit permit)
    {
        lock (_lifecycle)
        {
            var parent = _currentPermit.Value;
            bool continuation = IsOnLoop && parent != null && parent.IsOpen && ReferenceEquals(parent.Owner, this);
            if (_phase == GameLoopPhase.Stopped ||
                (cleanup && _phase != GameLoopPhase.Accepting) ||
                (!cleanup && !continuation && _phase != GameLoopPhase.Accepting) ||
                (cleanup ? _cleanupWork >= MaxCleanupWork : !continuation && _ordinaryWork >= MaxOrdinaryWork))
            {
                _rejected++;
                _metrics?.RecordLoopLifecycle((int)_phase, _outstanding.Count, _rejected, _drainFailed);
                permit = null!;
                return false;
            }
            permit = new WorkPermit(this, ++_nextOperationId, name, cleanup, Stopwatch.GetTimestamp());
            permit.OrdinarySlot = !cleanup && !continuation;
            if (continuation)
            {
                permit.Parent = parent;
                parent!.RefCount++; // the original admission stays charged until detached follow-ups finish
            }
            _outstanding.Add(permit.Id, permit);
            if (cleanup) _cleanupWork++; else if (permit.OrdinarySlot) _ordinaryWork++;
            _metrics?.RecordLoopLifecycle((int)_phase, _outstanding.Count, _rejected, _drainFailed);
            return true;
        }
    }

    /// <summary>
    /// An await continuation. Its permit can already be closed when untracked work (a dropped task started from a
    /// ticker or handler) resumes late; throwing here would run on a socket or timer thread and kill the process,
    /// so the continuation still runs on the loop under an unaccounted orphan permit and the call site is reported.
    /// </summary>
    private void EnqueueContinuation(SendOrPostCallback callback, object? state, WorkPermit? permit)
    {
        lock (_lifecycle)
        {
            if (permit != null && permit.IsOpen && _phase != GameLoopPhase.Stopped)
            {
                permit.PendingCallbacks++;
                _queue.Add((callback, state, Stopwatch.GetTimestamp(), permit));
                _workAvailable.Set();
                return;
            }
            _orphanContinuations++;
            string site = Describe(callback, state);
            bool first = _orphanSites.Add(site);
            if (_phase == GameLoopPhase.Stopped)
            {
                _log.LogError("Game loop continuation {Site} arrived after the loop stopped and is dropped", site);
                return;
            }
            if (first) _log.LogWarning("Untracked game loop continuation {Site} (permit {Permit}) runs as an orphan; track its root", site, permit?.Name ?? "none");
            _orphan.PendingCallbacks++;
            _queue.Add((callback, state, Stopwatch.GetTimestamp(), _orphan));
            _workAvailable.Set();
        }
    }

    /// <summary>Continuations that resumed after their permit closed (see <see cref="EnqueueContinuation"/>).</summary>
    public long OrphanContinuations { get { lock (_lifecycle) return _orphanContinuations; } }

    private void EnqueueAdmitted(SendOrPostCallback callback, object? state, WorkPermit permit)
    {
        lock (_lifecycle)
        {
            if (_phase == GameLoopPhase.Stopped || !permit.IsOpen)
                throw new InvalidOperationException($"A game loop continuation {Describe(callback, state)} lost permit {permit.Id}:{permit.Name} in {_phase}.");
            permit.PendingCallbacks++;
            _queue.Add((callback, state, Stopwatch.GetTimestamp(), permit));
            _workAvailable.Set();
        }
    }

    /// <summary>Runs work on the loop and completes when it has finished (inline when already on the loop).</summary>
    public Task InvokeAsync(Func<Task> work) => InvokeAsync(async () => { await work(); return true; });

    /// <summary>
    /// Advances a controllable clock in <see cref="TickInterval"/> slices, executing every due timer and ticker on the
    /// loop thread deterministically without sleeping for wall time.
    /// </summary>
    public async Task AdvanceAsync(TimeSpan duration, Action<TimeSpan> advanceClock)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(advanceClock);
        if (!_started) throw new InvalidOperationException("The game loop has not started.");
        if (IsOnLoop) throw new InvalidOperationException("Cannot advance the game loop clock from the loop thread.");

        var remaining = duration;
        while (remaining > TimeSpan.Zero && Phase == GameLoopPhase.Accepting)
        {
            var step = remaining > TickInterval ? TickInterval : remaining;
            remaining -= step;
            advanceClock(step);
            while (Phase == GameLoopPhase.Accepting
                && await InvokeAsync(() => Task.FromResult(Now >= _nextTick || LeftoverDue(out _, out _))).ConfigureAwait(false))
            {
            }
            if (Phase == GameLoopPhase.Accepting)
                await InvokeAsync(() => Task.CompletedTask).ConfigureAwait(false);
        }
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> work)
    {
        if (IsOnLoop)
        {
            if (Phase != GameLoopPhase.Accepting && _currentPermit.Value?.IsOpen != true)
                return Task.FromCanceled<T>(new CancellationToken(true));
            return TrackAsync("invoke inline", work);
        }
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryAdmit("invoke", cleanup: false, out var permit)) done.TrySetCanceled();
        else
        {
            permit.Work = work;
            EnqueueAdmitted(_ => _ = Complete(work, done, permit), null, permit);
        }
        return done.Task;
    }

    /// <summary>Reserve a connection's final unlink before its serve task can outlive ordinary admission.</summary>
    public CompletionReservation? ReserveCompletion(string name)
    {
        if (!TryAdmit(name, cleanup: true, out var permit)) return null;
        permit.LongLived = true; // a connection's completion lives as long as the connection
        return new CompletionReservation(this, permit);
    }

    public Task InvokeCleanupAsync(CompletionReservation reservation, Func<Task> work)
    {
        var permit = reservation.Permit;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lifecycle)
        {
            if (!ReferenceEquals(permit.Owner, this) || !permit.IsOpen || _phase == GameLoopPhase.Stopped)
                throw new InvalidOperationException("Connection cleanup has no live completion reservation.");
            permit.RefCount++; // one reservation may run several cleanups: it keeps its own name (loop.itemWork)
        }
        EnqueueAdmitted(_ => _ = CompleteCleanup(work, done, permit), null, permit);
        return done.Task;
    }

    /// <summary>Counts a real asynchronous room handover, spawn or removal through its final continuation.</summary>
    public Task<T> TrackAsync<T>(string name, Func<Task<T>> work)
    {
        if (!IsOnLoop) throw new InvalidOperationException("Tracked game work must start on the loop.");
        if (Phase != GameLoopPhase.Accepting && _currentPermit.Value?.IsOpen != true)
            return Task.FromCanceled<T>(new CancellationToken(true));
        if (!TryAdmit(name, cleanup: false, out var permit)) return Task.FromCanceled<T>(new CancellationToken(true));
        // Explicitly awaited nested work; detached work gets a fresh capability.
        permit.Ownership = CurrentWork?.Ownership;
        permit.Work = work;
        return StartTracked(work, permit);
    }

    public Task TrackAsync(string name, Func<Task> work) => TrackAsync(name, async () => { await work(); return true; });

    /// <summary>Starts detached ticker work in the current turn while retaining its async completion.</summary>
    /// <returns>Whether the loop admitted the work: once admitted it runs, though maybe later on another loop.</returns>
    public bool TrackDetached(string name, Func<Task> work)
    {
        if (!IsOnLoop) throw new InvalidOperationException("Detached game work must start on the loop.");
        if (!TryAdmit(name, cleanup: false, out var permit))
        {
            ReportCleanupFailure($"detached work admission refused: {name}");
            _log.LogError("Detached game loop work {Name} was refused admission", name);
            return false;
        }
        permit.Work = work;
        _ = StartTracked(async () =>
        {
            try { await work(); }
            catch (Exception e) { _log.LogError(e, "Detached game loop work {Name} failed", name); }
            return true;
        }, permit);
        return true;
    }

    private Task<T> StartTracked<T>(Func<Task<T>> work, WorkPermit permit)
    {
        var previous = SynchronizationContext.Current;
        var priorPermit = _currentPermit.Value;
        var priorFollowed = FollowedSession.Value;
        SynchronizationContext.SetSynchronizationContext(permit.Context);
        _currentPermit.Value = permit;
        FollowedSession.Value = null; // work started from following work does not follow (it has no retry around it)
        try { return FinishTracked(work, permit); }
        finally
        {
            FollowedSession.Value = priorFollowed;
            _currentPermit.Value = priorPermit; SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private async Task<T> FinishTracked<T>(Func<Task<T>> work, WorkPermit permit)
    {
        try { return await work(); }
        finally { Release(permit); }
    }

    private async Task Complete<T>(Func<Task<T>> work, TaskCompletionSource<T> done, WorkPermit permit)
    {
        try { done.TrySetResult(await work()); }
        catch (Exception e) { done.TrySetException(e); }
        finally { Release(permit); }
    }

    private async Task CompleteCleanup(Func<Task> work, TaskCompletionSource done, WorkPermit permit)
    {
        try { await work(); done.TrySetResult(); }
        catch (Exception e) { done.TrySetException(e); }
        finally { Release(permit); }
    }

    private async Task RunGuarded(Func<Task> work, WorkPermit permit)
    {
        try { await work(); }
        catch (Exception e) { _log.LogError(e, "Game loop work failed"); }
        finally { Release(permit); }
    }

    /// <summary>
    /// Drops one reference to the permit and closes it at zero, then its parent the same way. The parents are walked in a
    /// loop: a detached run started from another detached run chains its permit to the previous one, and such a chain can be
    /// too deep to release recursively.
    /// </summary>
    private void Release(WorkPermit permit)
    {
        lock (_lifecycle)
        {
            for (WorkPermit? next = permit; next != null && Close(next); next = next.Parent) { }
            TryFinishDrain();
        }
    }

    /// <summary>One reference less; true when that was the last one and the permit is now closed. Holds _lifecycle.</summary>
    private bool Close(WorkPermit permit)
    {
        if (!permit.IsOpen || --permit.RefCount < 0) throw new InvalidOperationException("Game loop completion released twice.");
        if (permit.RefCount != 0) return false;
        permit.IsOpen = false;
        _outstanding.Remove(permit.Id);
        if (permit.Cleanup) _cleanupWork--;
        else if (permit.OrdinarySlot) _ordinaryWork--;
        _metrics?.RecordLoopLifecycle((int)_phase, _outstanding.Count, _rejected, _drainFailed);
        return true;
    }

    private void TryFinishDrain()
    {
        if (_phase == GameLoopPhase.Draining && _outstanding.Count == 0 && _queue.Count == 0)
        {
            _phase = GameLoopPhase.Stopped;
            _queue.CompleteAdding();
            _workAvailable.Set();
            _metrics?.RecordLoopLifecycle((int)_phase, 0, _rejected, _drainFailed);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            if (_phase != GameLoopPhase.Accepting) throw new InvalidOperationException("The game loop has stopped.");
            if (_started) throw new InvalidOperationException("The game loop has already started.");
            _startedAt = _time.GetTimestamp();
            lock (_clockSync)
            {
                _wallAnchorMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
                _wallAnchorElapsedMs = 0;
            }
            _started = true;
            _thread.Start();
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        bool started;
        lock (_lifecycle)
        {
            if (_phase is GameLoopPhase.Accepting or GameLoopPhase.Quiescing)
            {
                _phase = GameLoopPhase.Draining;
                _workAvailable.Set();
                TryFinishDrain();
                _metrics?.RecordLoopLifecycle((int)_phase, _outstanding.Count, _rejected, _drainFailed);
            }
            started = _started;
            if (!started && _outstanding.Count > 0 && _phase != GameLoopPhase.Stopped)
            {
                _drainFailed = true;
                _failedObligations.Add("unstarted loop stopped with admitted work");
                _phase = GameLoopPhase.Stopped;
                _queue.CompleteAdding();
                _metrics?.RecordLoopLifecycle((int)_phase, _outstanding.Count, _rejected, true);
            }
        }
        if (!started)
        {
            if (DrainStatus.Outstanding > 0)
                _log.LogError("Unstarted game loop stopped with {Count} admitted operations; drain failed", DrainStatus.Outstanding);
            return;
        }
        if (IsOnLoop) return;
        try { await WaitForDrainAsync(cancellationToken); }
        catch (Exception e) when (e is TimeoutException || (e is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            lock (_lifecycle)
            {
                _drainFailed = true;
                _metrics?.RecordLoopLifecycle((int)_phase, _outstanding.Count, _rejected, true);
            }
            var debt = DrainStatus;
            _log.LogError("Game loop drain incomplete: phase={Phase}, outstanding={Outstanding}, queued={Queued}, debt={Debt}",
                debt.Phase, debt.Outstanding, debt.Queued,
                string.Join(", ", debt.Debt.Select(d => $"{d.Id}:{d.Name}:{d.Age.TotalMilliseconds:F0}ms")));
        }
    }

    private void Run()
    {
        try
        {
            SynchronizationContext.SetSynchronizationContext(_context);
            ServerMetrics.LoopOwner = _metrics;
            using var waiter = new HighResolutionWaiter(_workAvailable);
            _nextTick = TickInterval;
            long itemTicks = 0;
            int items = 0;
            while (!_queue.IsCompleted)
            {
                var now = Now;
                if (now >= _nextTick)
                {
                    long tickStart = Stopwatch.GetTimestamp();
                    _metrics?.RecordTickStart((now - _nextTick).TotalMilliseconds);
                    // Independent deadlines cannot monopolize the tick: the rest of the due timers keep their deadline
                    // (the lateness metric exposes the debt) and take turns with queued work until the next tick.
                    int timers = 0;
                    _leftoversRefused = false;
                    while (Phase == GameLoopPhase.Accepting && timers < TimersPerTick && Stopwatch.GetElapsedTime(tickStart).TotalMilliseconds < TimerBudgetMs &&
                           _timers.TryPeek(out var timer, out var key) && key.Due <= now && RunTimer(timer, key.Due))
                        timers++;
                    _leftoverDueBy = now;
                    _leftoverSeq = _timerSeq;
                    if (Phase != GameLoopPhase.Accepting) _timers.Clear();
                    var time = new GameTime(now, now - _lastTick);
                    _lastTick = now;
                    if (Owners?.Reservations.Pulse() == true)
                        LogRealmPriorityStoodAside(_log, Ownership.ReservationCoordinator.StallGrace.TotalSeconds, Owners.LongHeld(TimeSpan.Zero));
                    long tickerStart = Stopwatch.GetTimestamp();
                    TickSerial++;
                    // Each ticker's failure is caught below, so the pass always ends here (the shard views' cache).
                    _inTickerPass = true;
                    foreach (var ticker in Phase == GameLoopPhase.Accepting ? _tickersSnapshot : [])
                    {
                        if (!TryAdmit("ticker " + ticker.GetType().Name, cleanup: false, out var tickerPermit)) break;
                        long one = Stopwatch.GetTimestamp();
                        var prior = SynchronizationContext.Current;
                        var priorPermit = _currentPermit.Value;
                        SynchronizationContext.SetSynchronizationContext(tickerPermit.Context);
                        _currentPermit.Value = tickerPermit;
                        WorkSerial++;
                        try { TickOwned(ticker, time); }
                        catch (Exception e) { _log.LogError(e, "Ticker {Ticker} failed", ticker.GetType().Name); }
                        finally
                        {
                            _currentPermit.Value = priorPermit;
                            SynchronizationContext.SetSynchronizationContext(prior);
                            Release(tickerPermit);
                        }
                        _metrics?.RecordTicker(ticker.GetType().Name, Stopwatch.GetElapsedTime(one).TotalMilliseconds);
                    }
                    _inTickerPass = false;
                    try { ReportStuckWork(now); }
                    catch (Exception e) { LogStuckReportFailed(_log, e); }
                    long finished = Stopwatch.GetTimestamp();
                    _metrics?.RecordTick((itemTicks + finished - tickStart) * 1000.0 / Stopwatch.Frequency,
                        time.Delta.TotalMilliseconds, Stopwatch.GetElapsedTime(tickerStart, finished).TotalMilliseconds,
                        finished - tickStart, items, _queue.Count);
                    if (_metrics != null && _queue.Count > BurstQueueLength) RecordBurst();
                    items = 0; itemTicks = 0;
                    // Keep the 50 ms phase; skip missed deadlines rather than running a catch-up ticker storm.
                    _nextTick += TickInterval;
                    var after = Now;
                    if (_nextTick <= after)
                    {
                        long skipped = (after - _nextTick).Ticks / TickInterval.Ticks + 1;
                        _nextTick += TimeSpan.FromTicks(skipped * TickInterval.Ticks);
                        _metrics?.RecordSkippedTicks(skipped);
                    }
                }
                // A timer that was due at the last tick but did not fit in it runs now, one per turn, so a burst of
                // deadlines (hits and impacts of many fighters) drains within the tick instead of over many ticks. A
                // deadline that falls between ticks still waits for the next tick, as before.
                bool ranLeftover = false;
                if (LeftoverDue(out var left, out var leftDue))
                {
                    long leftoverStart = Stopwatch.GetTimestamp();
                    ranLeftover = RunTimer(left, leftDue);
                    if (ranLeftover) itemTicks += Stopwatch.GetTimestamp() - leftoverStart; // loop busy counts it like queued work
                }
                // Always give queued work one turn after a timer/ticker batch, even if that batch overran.
                if (_queue.TryTake(out var item))
                {
                    long started = Stopwatch.GetTimestamp();
                    Execute(item);
                    long finished = Stopwatch.GetTimestamp();
                    itemTicks += finished - started; items++;
                    _metrics?.RecordQueueItem(item.EnqueuedAt, started, finished);
                    if (_metrics != null)
                    {
                        string work = WorkName(item);
                        double ms = Stopwatch.GetElapsedTime(started, finished).TotalMilliseconds;
                        _metrics.RecordItemWork(work, ms);
                        if (ms >= SlowItemMs) _metrics.RecordSlowItem(work, ms);
                    }
                }
                else if (!ranLeftover && !_queue.IsCompleted) waiter.Wait(_nextTick - Now);
            }
        }
        finally
        {
            ServerMetrics.LoopOwner = null;
            // Dispose may be requested from a callback on this thread; the queue is safe to free only after Run exits.
            lock (_lifecycle)
            {
                if (_disposeRequested) DisposeQueue();
                _workerExited.TrySetResult();
            }
        }
    }

    /// <summary>
    /// A timer the last tick could not start: due by that tick and scheduled before it. One scheduled later (a zero
    /// delay under a frozen test clock) waits for the next tick, so leftovers cannot feed themselves.
    /// </summary>
    private bool LeftoverDue([NotNullWhen(true)] out Func<Task>? timer, out TimeSpan due)
    {
        timer = null; due = default;
        if (Phase != GameLoopPhase.Accepting || _leftoversRefused || !_timers.TryPeek(out var next, out var key)
            || key.Due > _leftoverDueBy || key.Seq > _leftoverSeq) return false;
        timer = next; due = key.Due;
        return true;
    }

    /// <summary>Starts one due timer under its own permit; false when ordinary admission refused it (it stays queued).</summary>
    private bool RunTimer(Func<Task> timer, TimeSpan due)
    {
        if (!TryAdmit("timer", cleanup: false, out var permit))
        {
            _leftoversRefused = true; // admission is full: leftovers wait for the next tick instead of retrying every turn
            return false;
        }
        _timers.Dequeue();
        permit.Work = timer;
        long started = Stopwatch.GetTimestamp();
        double lateness = (Now - due).TotalMilliseconds;
        var prior = SynchronizationContext.Current;
        var priorPermit = _currentPermit.Value;
        SynchronizationContext.SetSynchronizationContext(permit.Context);
        _currentPermit.Value = permit;
        WorkSerial++;
        try { _ = RunGuarded(timer, permit); }
        finally { _currentPermit.Value = priorPermit; SynchronizationContext.SetSynchronizationContext(prior); }
        double timerMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _metrics?.RecordTimer(lateness, timerMs);
        if (_metrics != null)
        {
            string work = PermitWork(permit);
            _metrics.RecordItemWork(work, timerMs);
            if (timerMs >= SlowItemMs) _metrics.RecordSlowItem(work, timerMs);
        }
        return true;
    }

    private const double SlowItemMs = 10;
    private const int BurstQueueLength = 200;
    private long _lastBurst;

    /// <summary>
    /// What a queue burst consists of (loop.slowItems "queue burst: X" counts queued items by the work they run), at
    /// most every 5 s: the queue-length histogram shows a burst happened, not who posted it.
    /// </summary>
    private void RecordBurst()
    {
        long now = Stopwatch.GetTimestamp();
        if (_lastBurst != 0 && Stopwatch.GetElapsedTime(_lastBurst, now).TotalSeconds < 5) return;
        _lastBurst = now;
        foreach (var group in _queue.ToArray().GroupBy(WorkName).OrderByDescending(g => g.Count()).Take(5))
            _metrics!.RecordSlowItem("queue burst: " + group.Key, group.Count());
    }

    /// <summary>Counts the work the loop runs: each queued item, timer and ticker gets a new number. A memo keyed by it
    /// (CharacterService.Stats) can never outlive the work it was made in.</summary>
    public long WorkSerial { get; private set; }

    /// <summary>Counts 50 ms game loop ticks.</summary>
    public long TickSerial { get; private set; }

    private void Execute((SendOrPostCallback Callback, object? State, long EnqueuedAt, WorkPermit Permit) item)
    {
        WorkSerial++;
        var previous = SynchronizationContext.Current;
        var priorPermit = _currentPermit.Value;
        SynchronizationContext.SetSynchronizationContext(item.Permit.Context);
        _currentPermit.Value = item.Permit;
        try { item.Callback(item.State); }
        catch (Exception e)
        {
            _log.LogError(e, "Game loop callback failed");
            if (item.Permit.IsOpen) Release(item.Permit);
        }
        finally
        {
            Interlocked.Decrement(ref item.Permit.PendingCallbacks);
            _currentPermit.Value = priorPermit;
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_queueDisposed) return;
            _disposeRequested = true;
            if (_phase is GameLoopPhase.Accepting or GameLoopPhase.Quiescing)
            {
                _phase = GameLoopPhase.Draining;
                _workAvailable.Set();
                TryFinishDrain();
            }
            if (!_started && _outstanding.Count > 0 && _phase != GameLoopPhase.Stopped)
            {
                _drainFailed = true;
                _failedObligations.Add("unstarted loop disposed with admitted work");
                _phase = GameLoopPhase.Stopped;
                _queue.CompleteAdding();
                _metrics?.RecordLoopLifecycle((int)_phase, _outstanding.Count, _rejected, true);
                _log.LogError("Unstarted game loop disposed with {Count} admitted operations; drain failed", _outstanding.Count);
            }
            // A still-running worker owns its queue. Run's finally disposes it after the last use.
            if (!_started || _workerExited.Task.IsCompleted) DisposeQueue();
        }
    }

    /// <summary>
    /// Watchdog: admitted work older than <see cref="StuckWorkAge"/> is reported once, with the reservations held as long and
    /// the gate each waits at. Before this, nothing named such work until the shutdown's drain report.
    /// </summary>
    private void ReportStuckWork(TimeSpan now)
    {
        if (now < _nextStuckScan) return;
        _nextStuckScan = now + (StuckWorkAge < TimeSpan.FromSeconds(5) ? StuckWorkAge : TimeSpan.FromSeconds(5));
        List<WorkPermit> stuck;
        lock (_lifecycle)
            stuck = [.. _outstanding.Values.Where(p => !p.LongLived && !p.StuckReported
                && Stopwatch.GetElapsedTime(p.StartedAt) >= StuckWorkAge)];
        if (stuck.Count == 0) return;
        foreach (var permit in stuck) permit.StuckReported = true;
        var oldest = stuck.MinBy(p => p.StartedAt)!;
        LogStuckWork(_log, stuck.Count, StuckWorkAge.TotalSeconds, oldest.Id, oldest.Name,
            Stopwatch.GetElapsedTime(oldest.StartedAt).TotalMilliseconds, oldest.Ownership?.Origin ?? "no scope",
            string.Join(", ", stuck.GroupBy(p => p.Name).OrderByDescending(g => g.Count()).Take(6).Select(g => $"{g.Key} x{g.Count()}")),
            Owners?.LongHeld(StuckWorkAge) ?? "none");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Game loop work stuck: {Count} item(s) older than {Age:0.#} s, "
        + "oldest {Id}:{Name}:{Ms:F0}ms under {Scope}; by name {Names}; reservations held as long: {Held}")]
    private static partial void LogStuckWork(ILogger logger, int count, double age, long id, string name, double ms, string scope, string names, string held);

    [LoggerMessage(Level = LogLevel.Error, Message = "Stuck game loop work report failed")]
    private static partial void LogStuckReportFailed(ILogger logger, Exception exception);

    private void DisposeQueue()
    {
        if (_queueDisposed) return;
        _queue.Dispose();
        _workAvailable.Dispose();
        _queueDisposed = true;
    }

    /// <summary>Sends every continuation that started on the loop back to the loop.</summary>
    internal sealed class WorkPermit(GameLoop owner, long id, string name, bool cleanup, long startedAt)
    {
        public readonly GameLoop Owner = owner;
        public readonly long Id = id;
        public readonly string Name = name;
        public readonly bool Cleanup = cleanup;
        public readonly long StartedAt = startedAt;
        private LoopContext? _context;
        internal LoopContext Context => _context ??= new LoopContext(Owner, this);
        public bool OrdinarySlot;
        public bool LongLived, StuckReported;
        public WorkPermit? Parent;
        internal Ownership.OwnerContext? Ownership;
        /// <summary>The work this permit was admitted for (named lazily on the loop, loop.itemWork).</summary>
        public Delegate? Work;
        internal string? WorkName;
        // Only explicitly migrated owned commands bind a role presentation lease. The binding
        // survives nested legacy scope disposal for the caller's remaining replies in this permit.
        internal Dictionary<GameSession, Ownership.AttachmentLease>? PresentationLeases;
        public int RefCount = 1;
        public bool IsOpen = true;
        public int PendingCallbacks;
    }

    public sealed class CompletionReservation : IDisposable
    {
        private readonly GameLoop _owner;
        private WorkPermit? _permit;
        internal CompletionReservation(GameLoop owner, WorkPermit permit) { _owner = owner; _permit = permit; }
        internal WorkPermit Permit => _permit ?? throw new ObjectDisposedException(nameof(CompletionReservation));
        public void Dispose()
        {
            var permit = Interlocked.Exchange(ref _permit, null);
            if (permit != null) _owner.Release(permit);
        }
    }

    internal sealed class LoopContext(GameLoop loop, WorkPermit? permit = null) : SynchronizationContext
    {
        internal WorkPermit? Permit => permit;
        public override void Post(SendOrPostCallback d, object? state)
        {
            loop.EnqueueContinuation(d, state, permit);
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (loop.IsOnLoop) d(state);
            else throw new InvalidOperationException("synchronous Send to the game loop from another thread");
        }

        public override SynchronizationContext CreateCopy() => this;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realm priority stood aside: nothing was released for {Grace} s while a realm request waited. Holders: {Held}")]
    private static partial void LogRealmPriorityStoodAside(ILogger logger, double grace, string held);
}
