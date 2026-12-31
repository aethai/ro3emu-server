using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Tests;

/// <summary>
/// Stage E2.3 (Loops:Threads): each logical loop runs on a lane of its own. A hop is a message to the target's thread, work
/// queued by a loop runs on that loop's thread, and the loop drains and stops with every lane.
/// </summary>
public sealed class LoopLaneTests
{
    private static LoopShards Shards(GameLoop loop, bool threads) =>
        new(loop, Options.Create(new ServerOptions { Loops = { MapLoops = 2, Threads = threads } }));

    private static string Here(LoopShards shards) => $"{Thread.CurrentThread.Name}@{shards.Current}";

    [Fact]
    public async Task NestedFaultingHopKeepsTheCallingLanePermitAndAmbientState()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads: true);
        var marker = new AsyncLocal<string?>();
        await loop.StartAsync(default);
        await loop.InvokeSharedAsync(async () =>
        {
            var parent = loop.CurrentWork;
            marker.Value = "outer";
            await shards.RunAsync(1, async () =>
            {
                var child = loop.CurrentWork;
                Assert.NotSame(parent, child);
                Assert.Equal("outer", marker.Value);
                marker.Value = "inner";
                await Assert.ThrowsAsync<InvalidOperationException>(() => shards.RunAsync(2, async () =>
                {
                    Assert.Equal("inner", marker.Value);
                    marker.Value = "deep";
                    await Task.Yield();
                    Assert.Equal("game-loop-2@2", Here(shards));
                    Assert.NotSame(child, loop.CurrentWork);
                    throw new InvalidOperationException("test");
                }));
                Assert.Same(child, loop.CurrentWork);
                Assert.Equal("inner", marker.Value);
                Assert.Equal("game-loop-1@1", Here(shards));
            });
            Assert.Same(parent, loop.CurrentWork);
            Assert.Equal("outer", marker.Value);
            Assert.Equal("game-loop@0", Here(shards));
            return true;
        });
        await loop.StopAsync(default);
        Assert.True(loop.DrainStatus.Clean);
    }

    [Theory]
    [InlineData(false, "game-loop@1", "game-loop@1")]
    [InlineData(true, "game-loop-1@1", "game-loop-1@1")]
    public async Task AHopRunsOnTheTargetsThreadAndTheCallerResumesOnItsOwn(bool threads, string landed, string resumedThere)
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads);
        await loop.StartAsync(default);
        var (before, inside, after) = await loop.InvokeSharedAsync(async () =>
        {
            string start = Here(shards);
            string there = await shards.RunAsync(1, async () =>
            {
                string first = Here(shards);
                await Task.Yield(); // an await inside the hop comes back to the target's lane
                return first + " " + Here(shards);
            });
            return (start, there, Here(shards));
        });
        Assert.Equal("game-loop@0", before);
        Assert.Equal($"{landed} {resumedThere}", inside);
        Assert.Equal("game-loop@0", after);
        await loop.StopAsync(default);
        Assert.True(loop.DrainStatus.Clean);
    }

    /// <summary>Two hops of one caller to two loops run at once on two threads: each under a permit of its own (a permit's
    /// state is one thread's), with work serials no other work shares.</summary>
    [Fact]
    public async Task HopsOfOneCallerToTwoLoopsRunUnderPermitsOfTheirOwn()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads: true);
        await loop.StartAsync(default);
        var (caller, first, second) = await loop.InvokeSharedAsync(async () =>
        {
            var one = shards.RunAsync(1, () => Task.FromResult((loop.CurrentWork, loop.WorkSerial)));
            var two = shards.RunAsync(2, () => Task.FromResult((loop.CurrentWork, loop.WorkSerial)));
            return ((loop.CurrentWork, loop.WorkSerial), await one, await two);
        });
        Assert.NotNull(first.CurrentWork);
        Assert.NotNull(second.CurrentWork);
        Assert.Equal(3, new[] { caller.CurrentWork, first.CurrentWork, second.CurrentWork }.Distinct().Count());
        Assert.Equal(3, new[] { caller.WorkSerial, first.WorkSerial, second.WorkSerial }.Distinct().Count());
        await loop.StopAsync(default);
        Assert.True(loop.DrainStatus.Clean);
    }

    /// <summary>Work from off the loop sees the whole realm still, as with one thread: while it runs the map lanes are parked
    /// (a lane spinning on its own thread makes no progress) and a hop to a map loop runs in place on the world's lane.</summary>
    [Fact]
    public async Task AnInvokeFromOffTheLoopRunsWithTheMapLanesParked()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads: true);
        await loop.StartAsync(default);
        int spins = 0;
        bool stop = false;
        var spinning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spinner = loop.InvokeSharedAsync(() => shards.RunAsync(1, async () =>
        {
            spinning.TrySetResult();
            while (!Volatile.Read(ref stop)) { Interlocked.Increment(ref spins); await Task.Yield(); }
        }));
        await spinning.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var (moved, hopped) = await loop.InvokeAsync(async () =>
        {
            int before = Volatile.Read(ref spins);
            Thread.Sleep(200);
            int after = Volatile.Read(ref spins);
            string where = "";
            await shards.RunAsync(1, () => { where = Here(shards); return Task.CompletedTask; });
            return (after - before, where);
        });
        Volatile.Write(ref stop, true);
        await spinner.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, moved);
        Assert.Equal("game-loop@1", hopped);
        Assert.True(Volatile.Read(ref spins) > 0);
        await loop.StopAsync(default);
        Assert.True(loop.DrainStatus.Clean);
    }

    /// <summary>The map lanes are parked only while the work runs, not while it waits: it can wait for work of a map loop
    /// (a reservation that loop holds) without a deadlock.</summary>
    [Fact]
    public async Task AnInvokeFromOffTheLoopCanWaitForAMapLoopsWork()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads: true);
        await loop.StartAsync(default);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? resumed = null;
        var holder = loop.InvokeSharedAsync(() => shards.RunAsync(2, async () =>
        {
            await gate.Task; // resumes on the map loop's own thread
            resumed = Thread.CurrentThread.Name;
        }));
        var invoke = loop.InvokeAsync(async () =>
        {
            waiting.TrySetResult();
            await holder;
        });
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        gate.TrySetResult();
        await invoke.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("game-loop-2", resumed);
        await loop.StopAsync(default);
        Assert.True(loop.DrainStatus.Clean);
    }

    /// <summary>Stopping (E-design §12 "Zamknięcie"): work in flight on a map loop finishes before the loop stops, even
    /// when it then needs the world's loop and its own again; the loop counts as stopped only once every lane exited.</summary>
    [Fact]
    public async Task QuiescingRejectsNewRootsButDrainsMapPostsAndReservedCleanup()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads: true);
        await loop.StartAsync(default);
        using var reservation = loop.ReserveCompletion("connection")!;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int posted = 0, cleaned = 0;
        var work = loop.InvokeSharedAsync(() => Task.WhenAll(Enumerable.Range(1, 2).Select(id =>
            shards.RunAsync(id, async () =>
            {
                await gate.Task;
                loop.Post(async () => { await Task.Yield(); Interlocked.Increment(ref posted); });
            }))));
        loop.Quiesce();
        Assert.Equal(GameLoopPhase.Quiescing, loop.Phase);
        Assert.True(loop.InvokeSharedAsync(() => Task.CompletedTask).IsCanceled);
        Assert.True(loop.InvokeAsync(() => Task.CompletedTask).IsCanceled);
        Assert.Throws<InvalidOperationException>(() => loop.Post(() => Task.CompletedTask));
        var stopping = loop.StopAsync(default);
        Assert.Equal(GameLoopPhase.Draining, loop.Phase);
        gate.SetResult();
        await loop.InvokeCleanupAsync(reservation, async () => { await Task.Yield(); cleaned++; });
        reservation.Dispose();
        await work.WaitAsync(TimeSpan.FromSeconds(10));
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, posted);
        Assert.Equal(1, cleaned);
        Assert.Equal(GameLoopPhase.Stopped, loop.Phase);
        Assert.True(loop.DrainStatus.Clean);
        Assert.Equal(0, loop.DrainStatus.Outstanding);
    }

    [Fact]
    public async Task StoppingFinishesAMapLoopsWorkInFlightThatHopsAcrossLoops()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads: true);
        await loop.StartAsync(default);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steps = new List<string>();
        var work = loop.InvokeSharedAsync(() => shards.RunAsync(2, async () =>
        {
            await gate.Task;
            steps.Add(Here(shards));
            await shards.RunAsync(LoopShards.World, () => { steps.Add(Here(shards)); return Task.CompletedTask; });
            await shards.RunAsync(1, () => { steps.Add(Here(shards)); return Task.CompletedTask; });
            steps.Add(Here(shards));
        }));
        var stopping = loop.StopAsync(default);
        Assert.False(loop.WorkerExited.IsCompleted);
        gate.TrySetResult();
        await work.WaitAsync(TimeSpan.FromSeconds(10));
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(loop.WorkerExited.IsCompleted);
        Assert.True(loop.DrainStatus.Clean);
        Assert.Equal(StopSteps, steps);
    }

    private static readonly string[] StopSteps = ["game-loop-2@2", "game-loop@0", "game-loop-1@1", "game-loop-2@2"];

    /// <summary>A Realm scope sees the realm still (E2.3-threads.md §3): admitted on the world's loop, even by work that
    /// does not park (a client message's dispatch), it parks the map lanes while it runs; work without it does not.</summary>
    [Fact]
    public async Task ARealmScopeOnTheWorldsLoopParksTheMapLanes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ro3-lanes-" + Guid.NewGuid().ToString("N"));
        var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads: true);
        var accounts = new AccountStore(Options.Create(new ServerOptions { DataDir = dir }), loop: loop);
        var owners = new OwnerRegistry(loop, new RoleStore(accounts));
        await loop.StartAsync(default);
        int spins = 0;
        bool stop = false;
        var spinning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spinner = loop.InvokeSharedAsync(() => shards.RunAsync(1, async () =>
        {
            spinning.TrySetResult();
            while (!Volatile.Read(ref stop)) { Interlocked.Increment(ref spins); await Task.Yield(); }
        }));
        try
        {
            await spinning.Task.WaitAsync(TimeSpan.FromSeconds(10));
            int Moved()
            {
                int before = Volatile.Read(ref spins);
                Thread.Sleep(200);
                return Volatile.Read(ref spins) - before;
            }
            int free = await loop.InvokeSharedAsync(() => Task.FromResult(Moved()));
            int underRealm = await loop.InvokeSharedAsync(async () =>
            {
                using var realm = await owners.EnterAsync("realm test", ReservationKey.Realm);
                return Moved();
            });
            Assert.True(free > 0, "a map lane runs beside work that holds no Realm");
            Assert.Equal(0, underRealm);
            Assert.Equal(1, System.Text.Json.JsonSerializer.SerializeToElement(loop.ParkStats).GetProperty("realmParks").GetInt64());
            // A timer on the world's loop that takes the realm unparks the lanes when it ends, without an item to follow.
            var timerRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await loop.InvokeSharedAsync(() =>
            {
                loop.Schedule(TimeSpan.Zero, async () =>
                {
                    using var realm = await owners.EnterAsync("realm timer", ReservationKey.Realm);
                    timerRan.TrySetResult();
                });
                return Task.CompletedTask;
            });
            await timerRan.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(Moved() > 0, "the map lane runs again after the realm timer");
        }
        finally
        {
            Volatile.Write(ref stop, true);
            await spinner.WaitAsync(TimeSpan.FromSeconds(10));
            await loop.StopAsync(default);
            loop.Dispose();
            accounts.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    private static Task StopsEveryone() => Task.CompletedTask;

    /// <summary>A park is in the metrics (and so in the loop profile of the log) under the work that asked for it.</summary>
    [Fact]
    public async Task AParkIsRecordedUnderTheWorkThatStoppedTheMapLoops()
    {
        using var metrics = new Ro3Emu.Server.Diagnostics.ServerMetrics(observeRuntime: false);
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, metrics);
        Shards(loop, threads: true);
        await loop.StartAsync(default);
        for (int i = 0; i < 3; i++) await loop.InvokeAsync(StopsEveryone);
        await loop.InvokeSharedAsync(() => Task.CompletedTask); // the last park is over and recorded
        var census = new Ro3Emu.Server.Diagnostics.SessionCensus(new SessionRegistry(NullLogger<SessionRegistry>.Instance));
        var parks = System.Text.Json.JsonSerializer.SerializeToElement(metrics.Snapshot(census.Current), WebJson).GetProperty("loop").GetProperty("parks");
        var entry = Assert.Single(parks.EnumerateObject(), p => p.Name.Contains(nameof(StopsEveryone), StringComparison.Ordinal));
        Assert.Equal(3, entry.Value.GetProperty("count").GetInt64());
        await loop.StopAsync(default);
    }

    private sealed class MicroProbe(string name, Ro3Emu.Server.Micro.MicroAdmission admission) : Ro3Emu.Server.Micro.IMicroService
    {
        public string Name => name;
        public Ro3Emu.Server.Micro.MicroAdmission Admission => admission;
        public ValueTask<object?> InvokeAsync(Ro3Emu.Server.Micro.MicroSession session, string method, object? args) => new((object?)true);
    }

    /// <summary>A micro call (an RPC of every client, often) stops no map loop for an account's own work; one that takes
    /// the realm parks them while it holds it.</summary>
    [Fact]
    public async Task AMicroCallParksTheMapLanesOnlyForTheRealm()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ro3-lanes-" + Guid.NewGuid().ToString("N"));
        var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        Shards(loop, threads: true);
        var accounts = new AccountStore(Options.Create(new ServerOptions { DataDir = dir }), loop: loop);
        var owners = new OwnerRegistry(loop, new RoleStore(accounts));
        var router = new Ro3Emu.Server.Micro.MicroServiceRouter(
            [new MicroProbe("Mine", Ro3Emu.Server.Micro.MicroAdmission.Account), new MicroProbe("World", Ro3Emu.Server.Micro.MicroAdmission.Realm)],
            NullLogger<Ro3Emu.Server.Micro.MicroServiceRouter>.Instance, loop, owners);
        var session = new Ro3Emu.Server.Micro.MicroSession(null!, 1) { Account = "probe" };
        await loop.StartAsync(default);
        try
        {
            long Stat(string name) => System.Text.Json.JsonSerializer.SerializeToElement(loop.ParkStats).GetProperty(name).GetInt64();
            for (int i = 0; i < 3; i++) await router.InvokeAsync(session, "Mine", "get", default);
            Assert.Equal(0, Stat("parks"));
            await router.InvokeAsync(session, "World", "get", default);
            Assert.Equal(1, Stat("realmParks"));
        }
        finally
        {
            await loop.StopAsync(default);
            loop.Dispose();
            accounts.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>A map's later work queued from the world's loop (a cast's later hit) waits on the map's lane: it fires
    /// there even while the world's lane is busy, instead of waiting for it and then hopping.</summary>
    [Fact]
    public async Task AMapsTimerQueuedFromTheWorldWaitsOnTheMapsLane()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads: true);
        await loop.StartAsync(default);
        using var fired = new ManualResetEventSlim();
        string? on = null;
        bool firedWhileBusy = await loop.InvokeSharedAsync(() =>
        {
            Assert.NotEqual(LoopShards.World, shards.ShardOf(10111));
            loop.ScheduleRuntime(10111, TimeSpan.FromMilliseconds(50), () =>
            {
                on = Thread.CurrentThread.Name;
                fired.Set();
                return Task.CompletedTask;
            });
            return Task.FromResult(fired.Wait(TimeSpan.FromSeconds(5))); // the world's lane stays busy meanwhile
        });
        Assert.True(firedWhileBusy);
        Assert.Equal($"game-loop-{shards.ShardOf(10111)}", on);
        await loop.StopAsync(default);
    }

    [Fact]
    public async Task PostsAndTimersQueuedByAMapLoopRunOnItsThread()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads: true);
        await loop.StartAsync(default);
        var posted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var world = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await loop.InvokeSharedAsync(() => shards.RunAsync(2, () =>
        {
            loop.Post(() => { posted.TrySetResult(Here(shards)); return Task.CompletedTask; });
            loop.Schedule(TimeSpan.FromMilliseconds(10), () => { timed.TrySetResult(Here(shards)); return Task.CompletedTask; });
            loop.PostOnWorld(() => { world.TrySetResult(Here(shards)); return Task.CompletedTask; });
            return Task.CompletedTask;
        }));
        Assert.Equal("game-loop-2@2", await posted.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("game-loop-2@2", await timed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("game-loop@0", await world.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await loop.StopAsync(default);
        Assert.True(loop.DrainStatus.Clean);
    }

    private sealed class LaneRecorder(GameLoop loop, LoopShards shards) : IShardTicker
    {
        public ConcurrentDictionary<int, string> Steps { get; } = [];
        public TaskCompletionSource EveryLoop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan Interval => GameLoop.TickInterval;
        public void Tick(GameTime time) => loop.TickShards(this, time);
        public void Tick(GameTime time, ShardView shard)
        {
            Steps[shard.Shard] = $"{Here(shards)}:{string.Join(",", shard.Sessions.Select(s => s.Role!.Id))}";
            if (Steps.Count == 3) EveryLoop.TrySetResult();
        }
    }

    [Fact]
    public async Task EachLaneStepsAShardTickerWithItsOwnLoopsSessions()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, threads: true);
        static GameSession Online(long id, long scene) => new(null!, null!)
        {
            Role = new Ro3Emu.Server.Accounts.Role(id, "a" + id, 1, "role" + id, 1, 1000, 1, 1, 0, 0, scene, 0, 0, 0, 0),
            SceneEntry = scene,
        };
        GameSession[] all = [Online(1, 10100), Online(2, 10200), Online(3, 0)];
        loop.ShardSessions = () => all;
        var recorder = new LaneRecorder(loop, shards);
        loop.Add(recorder);
        await loop.StartAsync(default);
        int first = shards.ShardOf(10100), second = shards.ShardOf(10200);
        await recorder.EveryLoop.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("game-loop@0:3", recorder.Steps[LoopShards.World]);
        Assert.Equal($"game-loop-{first}@{first}:1", recorder.Steps[first]);
        Assert.Equal($"game-loop-{second}@{second}:2", recorder.Steps[second]);
        Assert.True(loop.TryRemove(recorder, null));
        await loop.StopAsync(default);
        Assert.True(loop.DrainStatus.Clean);
    }

    private static readonly string[] EveryLane = ["game-loop-1@1", "game-loop-2@2", "game-loop@0"];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MapPhasesPreserveTimerDeadlinesAndTheWorldCadence(bool stagger)
    {
        var clock = TestServer.CreateFakeClock();
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, time: clock);
        var shards = new LoopShards(loop, Options.Create(new ServerOptions
        {
            Loops = { MapLoops = 2, Threads = true, StaggerTicks = stagger },
        }));
        await loop.StartAsync(default);
        var fired = new ConcurrentBag<int>();
        try
        {
            await loop.InvokeSharedAsync(async () =>
            {
                for (int shard = 0; shard <= 2; shard++)
                    await shards.RunAsync(shard, () =>
                    {
                        loop.Schedule(TimeSpan.FromMilliseconds(10), () => { fired.Add(shards.Current); return Task.CompletedTask; });
                        return Task.CompletedTask;
                    });
            });
            await loop.AdvanceAsync(TimeSpan.FromMilliseconds(9), clock.Advance);
            Assert.Empty(fired);
            await loop.AdvanceAsync(TimeSpan.FromMilliseconds(11), clock.Advance);
            if (stagger) Assert.Equal([1], fired);
            else Assert.Empty(fired);
            await loop.AdvanceAsync(TimeSpan.FromMilliseconds(20), clock.Advance);
            if (stagger) Assert.Equal([1, 2], fired.Order());
            else Assert.Empty(fired);
            await loop.AdvanceAsync(TimeSpan.FromMilliseconds(10), clock.Advance);
            Assert.Equal([0, 1, 2], fired.Order());
        }
        finally { await loop.StopAsync(default); }
        Assert.True(loop.DrainStatus.Clean);
    }

    [Fact]
    public async Task AdvancingTheClockRunsTheDueTimersOfEveryLane()
    {
        var clock = TestServer.CreateFakeClock();
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, time: clock);
        var shards = Shards(loop, threads: true);
        await loop.StartAsync(default);
        var fired = new ConcurrentBag<string>();
        await loop.InvokeSharedAsync(async () =>
        {
            for (int shard = 0; shard <= 2; shard++)
                await shards.RunAsync(shard, () =>
                {
                    loop.Schedule(TimeSpan.FromSeconds(1), () => { fired.Add(Here(shards)); return Task.CompletedTask; });
                    return Task.CompletedTask;
                });
        });
        await loop.AdvanceAsync(TimeSpan.FromMilliseconds(900), clock.Advance);
        Assert.Empty(fired);
        await loop.AdvanceAsync(TimeSpan.FromMilliseconds(200), clock.Advance);
        Assert.Equal(EveryLane, fired.Order(StringComparer.Ordinal));
        await loop.StopAsync(default);
    }
}
