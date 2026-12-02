using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Net;
using System.Net;
using System.Net.Sockets;

namespace Ro3Emu.Tests;

/// <summary>The single game-logic thread: ordering, await continuations and ticks.</summary>
public sealed class GameLoopTests : IAsyncLifetime
{
    private readonly GameLoop _loop = new(NullLogger<GameLoop>.Instance);

    public Task InitializeAsync() => _loop.StartAsync(default);

    public async Task DisposeAsync()
    {
        await _loop.StopAsync(default);
        _loop.Dispose();
    }

    [Fact]
    public async Task WorkRunsInOrderOnTheLoopThread()
    {
        var seen = new List<int>();
        var tasks = Enumerable.Range(0, 100).Select(i => _loop.InvokeAsync(() =>
        {
            Assert.True(_loop.IsOnLoop);
            seen.Add(i);
            return Task.CompletedTask;
        })).ToList();
        await Task.WhenAll(tasks);
        Assert.Equal(Enumerable.Range(0, 100), seen);
    }

    [Fact]
    public async Task NowMsAdvancesWithLoopTimeUnderPinnedWallClockAndDoesNotDoubleCountFakeClock()
    {
        var pinned = new PinnedWallClock(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        using var pinnedLoop = new GameLoop(NullLogger<GameLoop>.Instance, time: pinned);
        await pinnedLoop.StartAsync(default);
        try
        {
            long start = pinnedLoop.NowMs;
            Assert.True(SpinWait.SpinUntil(() => pinnedLoop.NowMs - start >= 40, TimeSpan.FromSeconds(2)),
                $"Expected pinned-wall-clock NowMs to advance, delta was {pinnedLoop.NowMs - start} ms");
            pinned.Advance(TimeSpan.FromMinutes(10));
            Assert.Equal(pinned.GetUtcNow().ToUnixTimeMilliseconds(), pinnedLoop.NowMs);
        }
        finally { await pinnedLoop.StopAsync(default); }

        var fake = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        using var fakeLoop = new GameLoop(NullLogger<GameLoop>.Instance, time: fake);
        await fakeLoop.StartAsync(default);
        try
        {
            long t0 = fakeLoop.NowMs;
            fake.Advance(TimeSpan.FromMilliseconds(350));
            Assert.Equal(t0 + 350, fakeLoop.NowMs);
            Assert.Equal(t0 + 350, fakeLoop.NowMs);
        }
        finally { await fakeLoop.StopAsync(default); }
    }

    [Fact]
    public async Task NowMsUnderTheSystemClockIsTheWallClock()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        await loop.StartAsync(default);
        try
        {
            long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long now = loop.NowMs;
            long after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.InRange(now, before, after);
        }
        finally { await loop.StopAsync(default); }
    }

    private sealed class PinnedWallClock(DateTimeOffset now) : TimeProvider
    {
        private long _ticks = now.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    [Fact]
    public async Task AssertOnLoopPassesOnLoopAndThrowsOffLoop()
    {
        Assert.Throws<InvalidOperationException>(() => _loop.AssertOnLoop());
        await _loop.InvokeAsync(() =>
        {
            _loop.AssertOnLoop();
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task LateUntrackedContinuationRunsOnTheLoopInsteadOfThrowing()
    {
        var resumed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Late()
        {
            await release.Task;
            resumed.TrySetResult(_loop.IsOnLoop);
        }
        // The dropped task outlives the invocation's permit; its continuation used to throw on a timer thread.
        // It resumes only after the invocation has finished (a fixed delay could fire before that under load).
        await _loop.InvokeAsync(() => { _ = Late(); return Task.CompletedTask; });
        // The result reaches this thread before the loop closes the invocation's permit; release after it closed.
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (_loop.DrainStatus.Outstanding != 0 && DateTime.UtcNow < until) await Task.Delay(5);
        Assert.Equal(0, _loop.DrainStatus.Outstanding);
        release.SetResult();
        Assert.True(await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, _loop.OrphanContinuations);
        Assert.Equal(0, _loop.DrainStatus.Outstanding);
    }

    [Fact]
    public async Task AwaitContinuationsComeBackToTheLoop()
    {
        bool onLoopAfterAwait = await _loop.InvokeAsync(async () =>
        {
            await Task.Delay(20);
            await Task.Run(() => { });
            return _loop.IsOnLoop;
        });
        Assert.True(onLoopAfterAwait);
    }

    [Fact]
    public async Task OverrunTickCountsTheDeadlinesItSkipped()
    {
        using var metrics = new Ro3Emu.Server.Diagnostics.ServerMetrics(false);
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, metrics);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticker = new SlowTicker(done);
        loop.Add(ticker);
        await loop.StartAsync(default);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await loop.StopAsync(default);
        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(metrics.Snapshot(), WebJson).GetProperty("loop");
        Assert.True(snapshot.GetProperty("skippedTicks").GetInt64() >= 3); // a 160 ms tick overruns three 50 ms deadlines
        Assert.True(snapshot.GetProperty("tickStartDelayMs").GetProperty("count").GetInt64() >= 3);
    }

    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    private sealed class SlowTicker(TaskCompletionSource done) : IGameTicker
    {
        private int _ticks;
        public void Tick(GameTime time)
        {
            if (++_ticks == 1) Thread.Sleep(160);
            if (_ticks == 3) done.TrySetResult();
        }
    }

    [Fact]
    public async Task SuspendedInvokeCompletesAfterStopBeginsAndRejectsNewOrdinaryWork()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        await loop.StartAsync(default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocation = loop.InvokeAsync(async () =>
        {
            entered.SetResult();
            await resume.Task;
            return loop.IsOnLoop;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = loop.StopAsync(default);
        Assert.Equal(GameLoopPhase.Draining, loop.Phase);
        Assert.False(stop.IsCompleted);
        Assert.True(loop.InvokeAsync(() => Task.CompletedTask).IsCanceled);
        resume.SetResult();
        Assert.True(await invocation.WaitAsync(TimeSpan.FromSeconds(5)));
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GameLoopPhase.Stopped, loop.Phase);
        Assert.True(loop.DrainStatus.Clean);
        Assert.Empty(loop.DrainStatus.Debt);
    }

    [Fact]
    public async Task OffLoopCompletionCanResumeAndPostRequiredFollowupDuringDrain()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        await loop.StartAsync(default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var followup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = loop.InvokeAsync(async () =>
        {
            entered.SetResult();
            await receipt.Task;
            Assert.True(loop.IsOnLoop);
            loop.Post(() => { followup.SetResult(); return Task.CompletedTask; });
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = loop.StopAsync(default);
        await Task.Run(receipt.SetResult);
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        await followup.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(loop.DrainStatus.Clean);
    }

    [Fact]
    public async Task OneTickStartsSeveralDueTimersThatCostMilliseconds()
    {
        // Each timer spins past the old 2 ms budget, which started only one of them per tick.
        const int count = 12;
        int tick = 0, ran = 0;
        var perTick = new Dictionary<int, int>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _loop.Add(new CallbackTicker(() => tick++));
        await _loop.InvokeAsync(() =>
        {
            for (int i = 0; i < count; i++)
                _loop.Schedule(TimeSpan.Zero, () =>
                {
                    perTick[tick] = perTick.GetValueOrDefault(tick) + 1;
                    var work = System.Diagnostics.Stopwatch.StartNew();
                    while (work.Elapsed.TotalMilliseconds < 3) Thread.SpinWait(100);
                    if (++ran == count) finished.TrySetResult();
                    return Task.CompletedTask;
                });
            return Task.CompletedTask;
        });
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(perTick.Values.Max() >= 2, "every tick started one timer: " + string.Join(",", perTick.Values));
    }

    [Fact]
    public async Task ABurstOfDueTimersLargerThanOneTickDrainsBeforeTheTickAfter()
    {
        // Many fighters' hits fall due together: the tick starts its share and the rest run before the next tick, instead
        // of 64 per tick (300 timers used to take five ticks, a growing delay for every hit).
        const int count = GameLoop.TimersPerTick * 4 + 44;
        int tick = 0, ran = 0;
        var ticksSeen = new HashSet<int>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _loop.Add(new CallbackTicker(() => tick++));
        await _loop.InvokeAsync(() =>
        {
            for (int i = 0; i < count; i++)
                _loop.Schedule(TimeSpan.Zero, () =>
                {
                    ticksSeen.Add(tick);
                    if (++ran == count) finished.TrySetResult();
                    return Task.CompletedTask;
                });
            return Task.CompletedTask;
        });
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(ticksSeen.Count <= 2, "timers ran over ticks " + string.Join(",", ticksSeen.Order()));
    }

    [Fact]
    public async Task AdvanceReturnsOnlyAfterTheTicksLeftoverTimersRan()
    {
        // Under a test clock, a step with more due timers than one tick starts returns once all of them ran, and a timer
        // that schedules itself again at zero delay waits for the next step instead of running forever.
        var fake = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, time: fake);
        await loop.StartAsync(default);
        int ran = 0, again = 0;
        await loop.InvokeAsync(() =>
        {
            for (int i = 0; i < GameLoop.TimersPerTick * 3; i++) loop.Schedule(TimeSpan.Zero, () => { ran++; return Task.CompletedTask; });
            Task Repeat() { again++; loop.Schedule(TimeSpan.Zero, Repeat); return Task.CompletedTask; }
            loop.Schedule(TimeSpan.Zero, Repeat);
            return Task.CompletedTask;
        });
        await loop.AdvanceAsync(GameLoop.TickInterval, fake.Advance);
        Assert.Equal(GameLoop.TimersPerTick * 3, await loop.InvokeAsync(() => Task.FromResult(ran)));
        Assert.Equal(1, await loop.InvokeAsync(() => Task.FromResult(again)));
        await loop.StopAsync(default);
    }

    [Fact]
    public async Task AVeryLongChainOfDetachedRunsReleasesWithoutOverflowingTheStack()
    {
        // Each run starts the next from its own continuation, so every permit is the parent of the next one and stays open
        // until the end of the chain.
        const int Length = 100_000;
        int ran = 0;
        var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Spawn(int left) => _loop.TrackDetached("chain", async () =>
        {
            await Task.Yield();
            ran++;
            if (left > 1) Spawn(left - 1);
            else last.SetResult();
        });
        await _loop.InvokeAsync(() => { Spawn(Length); return Task.CompletedTask; });
        await last.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (_loop.DrainStatus.Outstanding != 0 && DateTime.UtcNow < until) await Task.Delay(5);
        Assert.Equal(Length, ran);
        Assert.Equal(0, _loop.DrainStatus.Outstanding);
    }

    [Fact]
    public async Task StopWaitsForTickerStartedDetachedCompletion()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        using var releaseTick = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Add(new CallbackTicker(() =>
        {
            entered.TrySetResult();
            releaseTick.Wait();
            loop.TrackDetached("ticker writer receipt", async () =>
            {
                detached.TrySetResult();
                await receipt.Task;
                Assert.True(loop.IsOnLoop);
            });
        }));
        await loop.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = loop.StopAsync(default);
        releaseTick.Set();
        await detached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(stop.IsCompleted);
        receipt.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(loop.DrainStatus.Clean);
    }

    [Fact]
    public async Task ReservedConnectionCleanupRunsDuringDrain()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        await loop.StartAsync(default);
        using var reservation = loop.ReserveCompletion("accepted connection")!;
        loop.Quiesce();
        Assert.Null(loop.ReserveCompletion("late connection"));
        var cleanup = loop.InvokeCleanupAsync(reservation, () => Task.CompletedTask);
        var stop = loop.StopAsync(default);
        await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(stop.IsCompleted);
        reservation.Dispose();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(loop.DrainStatus.Clean);
    }

    [Fact]
    public async Task DeadlinesDisposeAfterWorkerExitNeedsNoOrdinaryAdmission()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var deadlines = new Deadlines(loop);
        loop.Add(deadlines);
        await loop.StartAsync(default);
        await loop.StopAsync(default);
        long rejected = loop.DrainStatus.Rejected;
        deadlines.Dispose();
        deadlines.Dispose();
        await deadlines.DisposalComplete.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(rejected, loop.DrainStatus.Rejected);
        Assert.True(loop.DrainStatus.Clean);
    }

    [Fact]
    public async Task DeadlinesDisposeDuringHeldDrainDefersCollectionTeardown()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var deadlines = new Deadlines(loop);
        loop.Add(deadlines);
        await loop.StartAsync(default);
        await loop.InvokeAsync(() =>
        {
            deadlines.SetGlobal("held", DateTimeOffset.UtcNow.AddHours(1), (_, _, _) => Task.CompletedTask);
            return Task.CompletedTask;
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = loop.InvokeAsync(async () => { entered.TrySetResult(); await release.Task; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = loop.StopAsync(default);
        try
        {
            Assert.Equal(GameLoopPhase.Draining, loop.Phase);
            await Task.WhenAll(Task.Run(deadlines.Dispose), Task.Run(deadlines.Dispose));
            Assert.Equal(1, deadlines.Count); // live worker still owns the collection
            Assert.Equal(0, loop.DrainStatus.Rejected);
        }
        finally { release.TrySetResult(); }
        await admitted.WaitAsync(TimeSpan.FromSeconds(5));
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        await loop.WorkerExited.WaitAsync(TimeSpan.FromSeconds(5));
        await deadlines.DisposalComplete.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, deadlines.Count);
        Assert.True(loop.DrainStatus.Clean);
    }

    [Fact]
    public async Task OrdinaryPostCapacityRefusesTheNextJobExplicitly()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await loop.StartAsync(default);
        loop.Post(() => { entered.TrySetResult(); release.Wait(); return Task.CompletedTask; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 1; i < 4096; i++) loop.Post(() => Task.CompletedTask);
        Assert.Throws<InvalidOperationException>(() => loop.Post(() => Task.CompletedTask));
        Assert.Equal(1, loop.DrainStatus.Rejected);
        release.Set();
        await loop.StopAsync(default);
        Assert.True(loop.DrainStatus.Clean);
    }

    [Fact]
    public async Task SaturatedRootsStillAdmitAlreadyCountedSpawnCompletion()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        using var releaseBlocker = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int pending = 0;
        await loop.StartAsync(default);
        var root = loop.InvokeAsync(async () =>
        {
            entered.SetResult();
            await receipt.Task;
            pending++;
            loop.TrackDetached("admitted spawn", () =>
            {
                pending--;
                spawnDone.SetResult();
                return Task.CompletedTask;
            });
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        loop.Post(() => { blocked.SetResult(); releaseBlocker.Wait(); return Task.CompletedTask; });
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 4094; i++) loop.Post(() => Task.CompletedTask);
        Assert.Throws<InvalidOperationException>(() => loop.Post(() => Task.CompletedTask));
        receipt.SetResult();
        var stop = loop.StopAsync(default);
        releaseBlocker.Set();
        await root.WaitAsync(TimeSpan.FromSeconds(5));
        await spawnDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, pending);
        Assert.True(loop.DrainStatus.Clean);
    }

    [Fact]
    public async Task GateStopPreservesQueuedOutputFromAdmittedFrame()
    {
        int port = TestPorts.FreePort();
        using var gate = new SuspendedGate(port, respond: true);
        await gate.StartAsync(default);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.SendAsync(new byte[] { 2, 0, 0, 0, 1, 0 }, SocketFlags.None);
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = gate.StopAsync(default);
        Assert.False(stop.IsCompleted);
        gate.Release();
        var response = new byte[7];
        int received = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (received < response.Length)
        {
            int n = await client.ReceiveAsync(response.AsMemory(received), SocketFlags.None, timeout.Token);
            Assert.True(n > 0);
            received += n;
        }
        Assert.Equal(new byte[] { 3, 0, 0, 0, 2, 0, 42 }, response);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(gate.DrainSucceeded);
    }

    [Fact]
    public async Task QuiescingGateRefusesSecondFrameAndFlushesFirstResponse()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        await loop.StartAsync(default);
        int port = TestPorts.FreePort();
        using var gate = new SuspendedGate(port, respond: true, admission: loop);
        await gate.StartAsync(default);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.SendAsync(new byte[] { 2, 0, 0, 0, 1, 0, 2, 0, 0, 0, 1, 0 }, SocketFlags.None);
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        loop.Quiesce();
        var stop = gate.StopAsync(default);
        gate.Release();
        var response = new byte[7];
        int received = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (received < response.Length)
        {
            int n = await client.ReceiveAsync(response.AsMemory(received), SocketFlags.None, timeout.Token);
            Assert.True(n > 0);
            received += n;
        }
        Assert.Equal(new byte[] { 3, 0, 0, 0, 2, 0, 42 }, response);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        await loop.StopAsync(default);
        Assert.Equal(2, gate.Seen);
        Assert.True(gate.DrainSucceeded);
    }

    [Fact]
    public void DrainBudgetCountsFromQuiesce()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance) { DrainBudget = TimeSpan.FromSeconds(30) };
        loop.Quiesce();
        var left = loop.DrainRemaining();
        Assert.InRange(left, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(30));
        // One budget for the whole stop: every later caller sees the same clock, not a fresh 30 seconds.
        loop.DrainBudget = TimeSpan.Zero;
        Assert.Equal(TimeSpan.Zero, loop.DrainRemaining());
    }

    [Fact]
    public async Task GateStopWaitsOnlyForTheSharedStopBudget()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance) { DrainBudget = TimeSpan.FromSeconds(1) };
        int port = TestPorts.FreePort();
        using var gate = new SuspendedGate(port, drain: loop);
        await gate.StartAsync(default);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.SendAsync(new byte[] { 2, 0, 0, 0, 1, 0 }, SocketFlags.None);
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        loop.Quiesce();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await gate.StopAsync(default);
        // The realm's budget (1 s here), not the gate's own 5 s fallback.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"stop took {watch.Elapsed}");
        Assert.False(gate.DrainSucceeded);
        gate.Release();
        await gate.Disconnected.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SpentBudgetFailsNoStageThatHasNothingLeft()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance) { DrainBudget = TimeSpan.Zero };
        await loop.StartAsync(default);
        int port = TestPorts.FreePort();
        using var gate = new SuspendedGate(port, drain: loop);
        await gate.StartAsync(default);
        loop.Quiesce();
        // An earlier stage used the whole budget; an idle gate and an idle loop still stop cleanly.
        await gate.StopAsync(default);
        await loop.StopAsync(default);
        Assert.True(gate.DrainSucceeded);
        Assert.True(loop.DrainStatus.Clean);
    }

    [Fact]
    public void ShutdownDrainSecondsOutsideItsRangeIsRefused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Ro3Emu.Server.ServerHost.ResolveOptions(["--Ro3Emu:ShutdownDrainSeconds=1"]));

    [Fact]
    public async Task UnstartedAdmittedWorkIsReportedAsDebt()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        loop.Post(() => Task.CompletedTask);
        await loop.StopAsync(default);
        Assert.Equal(GameLoopPhase.Stopped, loop.Phase);
        Assert.False(loop.DrainStatus.Clean);
        Assert.Single(loop.DrainStatus.Debt);
        Assert.Contains(loop.DrainStatus.FailedObligations, x => x.Contains("unstarted"));
    }

    [Fact]
    public async Task GateStopReportsOutstandingServeTaskUntilFrameHandlerCompletes()
    {
        int port = TestPorts.FreePort();
        using var gate = new SuspendedGate(port);
        await gate.StartAsync(default);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.SendAsync(new byte[] { 2, 0, 0, 0, 1, 0 }, SocketFlags.None);
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await gate.StopAsync(cancellation.Token);
        Assert.False(gate.DrainSucceeded);
        Assert.Equal(1, gate.OutstandingServeTasks);
        gate.Release();
        await gate.Disconnected.WaitAsync(TimeSpan.FromSeconds(5));
        await gate.StopAsync(default);
        Assert.Equal(0, gate.OutstandingServeTasks);
    }

    [Fact]
    public async Task TickersAdvanceWithTheClock()
    {
        var ticker = new CountingTicker(_loop);
        _loop.Add(ticker);
        // 50 ms ticks; wait for a few (the test host may be busy with other tests).
        for (int i = 0; i < 100 && ticker.Ticks < 4; i++) await Task.Delay(50);
        Assert.True(ticker.Ticks >= 4);
        // Off-loop Remove only queues removal; wait for it before enumerating the ticker's list.
        await _loop.InvokeAsync(() => { _loop.Remove(ticker); return Task.CompletedTask; });
        Assert.True(ticker.AllOnLoop);
        Assert.All(ticker.Deltas, d => Assert.True(d.TotalMilliseconds >= 1));
    }

    [Fact]
    public async Task CanceledShutdownDefersQueueDisposalUntilBlockedWorkerDrains()
    {
        var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await loop.StartAsync(default);
        loop.Post(() =>
        {
            entered.TrySetResult();
            release.Wait();
            return Task.CompletedTask;
        });
        loop.Post(() => { drained.TrySetResult(); return Task.CompletedTask; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Task stop = Task.Run(() => loop.StopAsync(cancellation.Token));
        Task? dispose = null;
        try
        {
            await stop.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(loop.DrainStatus.Clean);
            Assert.NotEmpty(loop.DrainStatus.Debt);
            Assert.True(loop.InvokeAsync(() => Task.CompletedTask).IsCanceled);
            dispose = Task.Run(loop.Dispose);
            await dispose.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(drained.Task.IsCompleted);
            release.Set();
            await drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await loop.StopAsync(default); // worker has now used the queue safely after Dispose returned
        }
        finally
        {
            release.Set();
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            if (dispose != null) await dispose.WaitAsync(TimeSpan.FromSeconds(5));
            loop.Dispose();
        }

        Assert.True(loop.InvokeAsync(() => Task.CompletedTask).IsCanceled);
    }

    [Fact]
    public async Task UnstartedLoopCanStopAndDisposeRepeatedly()
    {
        var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        await loop.StopAsync(default);
        loop.Dispose();
        loop.Dispose();
        await loop.StopAsync(default);
        Assert.True(loop.InvokeAsync(() => Task.CompletedTask).IsCanceled);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => loop.StartAsync(default));
    }

    [Fact]
    public async Task LoopReadsMonotonicAndWallClockFromInjectedTimeProvider()
    {
        var start = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, time: clock);
        Assert.Equal(TimeSpan.Zero, loop.Now);
        Assert.Equal(start.ToUnixTimeMilliseconds(), loop.NowMs);
        Assert.Equal(start.ToUnixTimeSeconds(), loop.NowSec);

        await loop.StartAsync(default);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(TimeSpan.FromSeconds(5), loop.Now);
            Assert.Equal(start.AddSeconds(5).ToUnixTimeMilliseconds(), loop.NowMs);
            Assert.Equal(start.AddSeconds(5).ToUnixTimeSeconds(), loop.NowSec);
        }
        finally
        {
            await loop.StopAsync(default);
        }
    }

    [Fact]
    public async Task AdvanceAsyncRunsTimersAndTickersDeterministicallyWithoutRealTimeSleep()
    {
        var start = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, time: clock);
        var ticker = new CountingTicker(loop);
        loop.Add(ticker);
        await loop.StartAsync(default);
        try
        {
            var fired = new List<(string Name, TimeSpan At)>();
            await loop.InvokeAsync(() =>
            {
                loop.Schedule(TimeSpan.FromMilliseconds(500), () => { fired.Add(("first", loop.Now)); return Task.CompletedTask; });
                loop.Schedule(TimeSpan.FromSeconds(3), () => { fired.Add(("second", loop.Now)); return Task.CompletedTask; });
                loop.Schedule(TimeSpan.FromSeconds(10), () => { fired.Add(("third", loop.Now)); return Task.CompletedTask; });
                return Task.CompletedTask;
            });

            var wall = System.Diagnostics.Stopwatch.StartNew();
            await loop.AdvanceAsync(TimeSpan.FromSeconds(10), clock.Advance);
            wall.Stop();

            Assert.Equal(200, ticker.Ticks);
            Assert.True(ticker.AllOnLoop);
            Assert.Equal(
                [("first", TimeSpan.FromMilliseconds(500)), ("second", TimeSpan.FromSeconds(3)), ("third", TimeSpan.FromSeconds(10))],
                fired);
            Assert.True(wall.Elapsed < TimeSpan.FromSeconds(3), $"AdvanceAsync(10s) took {wall.Elapsed.TotalMilliseconds:F0} ms");
        }
        finally
        {
            await loop.StopAsync(default);
        }
    }

    [Fact]
    public async Task AdvanceAsyncHandlesSubTickRemaindersAndZeroDuration()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, time: clock);
        var ticker = new CountingTicker(loop);
        loop.Add(ticker);
        await loop.StartAsync(default);
        try
        {
            await loop.AdvanceAsync(TimeSpan.Zero, clock.Advance);
            Assert.Equal(0, ticker.Ticks);

            await loop.AdvanceAsync(TimeSpan.FromMilliseconds(20), clock.Advance);
            Assert.Equal(0, ticker.Ticks);

            await loop.AdvanceAsync(TimeSpan.FromMilliseconds(30), clock.Advance);
            Assert.Equal(1, ticker.Ticks);

            await loop.AdvanceAsync(TimeSpan.FromMilliseconds(75), clock.Advance);
            Assert.Equal(2, ticker.Ticks);
            Assert.Equal(TimeSpan.FromMilliseconds(125), loop.Now);
        }
        finally
        {
            await loop.StopAsync(default);
        }
    }

    private sealed class CountingTicker(GameLoop loop) : IGameTicker
    {
        public int Ticks;
        public bool AllOnLoop = true;
        public readonly List<TimeSpan> Deltas = [];

        public void Tick(GameTime time)
        {
            Ticks++;
            AllOnLoop &= loop.IsOnLoop;
            Deltas.Add(time.Delta);
        }
    }

    private sealed class CallbackTicker(Action callback) : IGameTicker
    {
        public void Tick(GameTime time) => callback();
    }

    private sealed class SuspendedGate(int port, bool respond = false, GameLoop? admission = null, GameLoop? drain = null)
        : GateListener(IPAddress.Loopback, port, NullLogger.Instance)
    {
        protected override TimeSpan? SharedDrainRemaining() => drain?.DrainRemaining();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => _entered.Task;
        public Task Disconnected => _disconnected.Task;
        public int Seen { get; private set; }
        public void Release() => _release.TrySetResult();
        protected override string Name => "SuspendedTestGate";
        protected override async ValueTask OnFrameAsync(PhonestChannel channel, ushort index, ReadOnlyMemory<byte> body)
        {
            Seen++;
            if (admission != null && admission.Phase != GameLoopPhase.Accepting)
                throw new OperationCanceledException("Test gate is quiescing.");
            _entered.TrySetResult();
            await _release.Task;
            if (respond) await channel.SendRawAsync(2, new byte[] { 42 });
        }
        protected override ValueTask OnDisconnectedAsync(PhonestChannel channel)
        {
            _disconnected.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
