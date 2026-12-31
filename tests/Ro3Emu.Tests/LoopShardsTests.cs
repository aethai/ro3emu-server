using Ro3Emu.Server.Game.Ownership;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Diagnostics;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>Stage E1 accounting (LoopShards): placement, the running shard, and what counts as touching another loop.</summary>
public sealed class LoopShardsTests
{
    private static LoopShards Shards(GameLoop loop, int mapLoops) =>
        new(loop, Options.Create(new ServerOptions { Loops = { MapLoops = mapLoops } }));

    private static JsonElement Snapshot(LoopShards shards) => JsonSerializer.SerializeToElement(shards.Snapshot());

    [Fact]
    public void OffByDefaultAndThenEveryMapIsTheWorlds()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 0);
        Assert.False(shards.Enabled);
        Assert.Null(loop.Shards);
        Assert.Equal(LoopShards.World, shards.ShardOf(10));
        shards.TouchMap(10, "t");
        Assert.Equal(0, Snapshot(shards).GetProperty("touches").GetInt64());
    }

    [Fact]
    public async Task MapsGoToTheEmptiestLoopAndForeignTouchesAreCounted()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        Assert.Same(shards, loop.Shards);
        int[] placed = [shards.ShardOf(10), shards.ShardOf(20), shards.ShardOf(30), shards.ShardOf(10)];
        Assert.Equal([1, 2, 1, 1], placed);

        await shards.RunAsync(1, async () =>
        {
            await Task.Yield();
            shards.TouchMap(10, "t"); // its own map
            shards.TouchMap(20, "t"); // the other loop's
        });
        shards.TouchMap(30, "t"); // from the world loop
        using (shards.Enter(2)) shards.TouchMap(20, "t");
        Assert.Equal(LoopShards.World, shards.Current);

        var snapshot = Snapshot(shards);
        Assert.Equal(4, snapshot.GetProperty("touches").GetInt64());
        Assert.Equal(2, snapshot.GetProperty("violations").GetInt64());
        Assert.Equal([2, 1], snapshot.GetProperty("mapsPerShard").EnumerateArray().Select(x => x.GetInt32()));
        shards.Reset();
        Assert.Equal(0, Snapshot(shards).GetProperty("violations").GetInt64());
    }

    [Fact]
    public async Task QueuedWorkKeepsTheShardThatQueuedIt()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        int seen = -1;
        Func<Task>? bound = null;
        await shards.RunAsync(2, () =>
        {
            bound = shards.Bind(() => { seen = shards.Current; return Task.CompletedTask; });
            return Task.CompletedTask;
        });
        Assert.NotNull(bound);
        await bound(); // run later, from the world loop
        Assert.Equal(2, seen);
        // Unbound work (a ticker's post), and work queued from the world loop, stays as it is.
        var plain = () => Task.CompletedTask;
        Assert.Same(plain, shards.Bind(plain));
        await shards.RunAsync(LoopShards.World, () => { Assert.Same(plain, shards.Bind(plain)); return Task.CompletedTask; });
    }

    [Fact]
    public void ASessionIsTheWorldsUntilItsRoleIsInAScene()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        var session = new GameSession(null!, null!);
        Assert.Equal(LoopShards.World, shards.ShardOf(session)); // no role
        session.Role = new Ro3Emu.Server.Accounts.Role(7, "a7", 1, "role7", 1, 1000, 1, 1, 0, 0, 10100, 0, 0, 0, 0);
        Assert.Equal(LoopShards.World, shards.ShardOf(session)); // no scene
        session.SceneEntry = 10100;
        session.SceneLoading = true;
        Assert.Equal(LoopShards.World, shards.ShardOf(session)); // the first scene still loading, no map placed
        Assert.Equal(0, Snapshot(shards).GetProperty("mapsPerShard").EnumerateArray().Sum(x => x.GetInt32()));
        session.SceneLoading = false;
        int shard = shards.ShardOf(session);
        Assert.NotEqual(LoopShards.World, shard);
        Assert.Equal(shard, shards.ShardOf(session.WorldScene));
        shards.Unplace(session.WorldScene);
        Assert.Equal(0, Snapshot(shards).GetProperty("mapsPerShard").EnumerateArray().Sum(x => x.GetInt32()));
    }

    [Fact]
    public void ATickersStepForOneSessionRunsOnThatSessionsLoop()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var session = new GameSession(null!, null!)
        {
            Role = new Ro3Emu.Server.Accounts.Role(7, "a7", 1, "role7", 1, 1000, 1, 1, 0, 0, 10100, 0, 0, 0, 0),
            SceneEntry = 10100,
        };
        using (loop.EnterSession(session)) { } // the split off: nothing to enter or restore
        var shards = Shards(loop, 2);
        using (loop.EnterSession(session))
        {
            Assert.Equal(shards.ShardOf(session), shards.Current);
            shards.Touch(session, "slot");
        }
        Assert.Equal(LoopShards.World, shards.Current);
        Assert.Equal(0, Snapshot(shards).GetProperty("violations").GetInt64());
    }

    private sealed class StepRecorder(GameLoop loop, LoopShards shards, TimeSpan interval) : IShardTicker
    {
        public List<string> Steps { get; } = [];
        public TimeSpan Interval => interval;
        public void Tick(GameTime time) => loop.TickShards(this, time);

        public void Tick(GameTime time, ShardView shard)
        {
            Steps.Add($"{shard.Shard}@{shards.Current}:{string.Join(",", shard.Sessions.Select(s => s.Role!.Id))}");
            if (shard.Shard == 1) throw new InvalidOperationException("one loop's step fails");
        }
    }

    [Fact]
    public void AShardTickerStepsEachLoopWithItsOwnSessionsOnItsInterval()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        static GameSession Online(long id, long scene) => new(null!, null!)
        {
            Role = new Ro3Emu.Server.Accounts.Role(id, "a" + id, 1, "role" + id, 1, 1000, 1, 1, 0, 0, 10100, 0, 0, 0, 0),
            SceneEntry = scene,
        };
        // Two maps (one per map loop), a role without a scene (the world's) and a session without a role (left out).
        GameSession[] all = [Online(1, 10100), Online(2, 10200), Online(3, 10100), new(null!, null!), Online(4, 0)];
        loop.ShardSessions = () => all;
        var ticker = new StepRecorder(loop, shards, TimeSpan.FromSeconds(1));

        ticker.Tick(new GameTime(TimeSpan.FromMilliseconds(500), default));
        Assert.Empty(ticker.Steps); // not due yet
        ticker.Tick(new GameTime(TimeSpan.FromSeconds(1), default));
        // Every loop steps inside its own shard; the step that throws on loop 1 does not stop loop 2's.
        Assert.Equal(["0@0:4", "1@1:1,3", "2@2:2"], ticker.Steps);
        ticker.Tick(new GameTime(TimeSpan.FromSeconds(1.5), default));
        Assert.Equal(3, ticker.Steps.Count); // the loop keeps one due time for all loops' steps
        Assert.Equal(LoopShards.World, shards.Current);
        Assert.Equal(0, Snapshot(shards).GetProperty("violations").GetInt64());

        // Outside the loop's own ticker pass every call sees the sessions as they are now, even at the same time.
        var everyTick = new StepRecorder(loop, shards, TimeSpan.Zero);
        everyTick.Tick(new GameTime(TimeSpan.FromSeconds(1), default));
        all = [all[0]];
        everyTick.Tick(new GameTime(TimeSpan.FromSeconds(1), default));
        Assert.Equal(["0@0:4", "1@1:1,3", "2@2:2", "0@0:", "1@1:1", "2@2:"], everyTick.Steps);
    }

    private sealed class NoSink : IAoiSink
    {
        public Task EnterAsync(GameSession viewer, GameSession subject) => Task.CompletedTask;
        public Task MoveAsync(GameSession viewer, GameSession subject, Romsg.WalkReq walk) => Task.CompletedTask;
        public Task TurnAsync(GameSession viewer, GameSession subject, float face) => Task.CompletedTask;
        public Task LeaveAsync(GameSession viewer, GameSession subject) => Task.CompletedTask;
        public Task UnitsChangedAsync(GameSession viewer, IReadOnlyList<WorldUnit> entered, IReadOnlyList<long> left) => Task.CompletedTask;
        public Task UnitMoveAsync(GameSession viewer, Romsg.MovementChangeNtf movement) => Task.CompletedTask;
    }

    /// <summary>Records the loop each enter is sent from, per viewer's map.</summary>
    private sealed class LoopSink(Func<int> current) : IAoiSink
    {
        public List<(long Scene, int Loop)> Enters { get; } = [];
        public Task EnterAsync(GameSession viewer, GameSession subject) { Enters.Add((viewer.WorldScene, current())); return Task.CompletedTask; }
        public Task MoveAsync(GameSession viewer, GameSession subject, Romsg.WalkReq walk) => Task.CompletedTask;
        public Task TurnAsync(GameSession viewer, GameSession subject, float face) => Task.CompletedTask;
        public Task LeaveAsync(GameSession viewer, GameSession subject) => Task.CompletedTask;
        public Task UnitsChangedAsync(GameSession viewer, IReadOnlyList<WorldUnit> entered, IReadOnlyList<long> left) => Task.CompletedTask;
        public Task UnitMoveAsync(GameSession viewer, Romsg.MovementChangeNtf movement) => Task.CompletedTask;
    }

    private sealed class ProbeUnit : WorldUnit
    {
        public override Romsg.EntityBase Entity() => new();
    }

    private static readonly UnitSlot<List<int>> FirstSlot = new();
    private static readonly UnitSlot<string> SecondSlot = new();

    [Fact]
    public void AUnitSlotHoldsItsOwnUnitsStateAndAMapOfItHasTheTableCalls()
    {
        var a = new ProbeUnit { Uid = 1, SceneEntry = 10100 };
        var b = new ProbeUnit { Uid = 2, SceneEntry = 10100 };
        Assert.NotEqual(FirstSlot.Index, SecondSlot.Index);
        Assert.Null(a.GetSlot(FirstSlot));
        a.SetSlot(SecondSlot, null); // clearing an unset slot allocates nothing
        var map = new UnitMap<List<int>>(FirstSlot);
        map.GetOrCreateValue(a, static () => []).Add(7);
        Assert.Equal([7], map[a]);
        Assert.False(map.ContainsKey(b));
        Assert.False(map.TryGetValue(b, out _));
        a.SetSlot(SecondSlot, "x");
        Assert.True(map.Remove(a));
        Assert.False(map.Remove(a));
        Assert.Equal("x", a.GetSlot(SecondSlot));
        map.AddOrUpdate(b, [1]);
        Assert.Equal([1], map[b]);
        Assert.Throws<KeyNotFoundException>(() => map[a]);
    }

    [Fact]
    public async Task AUnitSlotCountsATouchOfItsUnitsMap()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        var world = new World(new NoSink(), loop, NullLogger<World>.Instance);
        var unit = new ProbeUnit { Uid = 1, SceneEntry = 10100 };
        world.Map(unit.WorldScene).Add(unit); // a map hands its units the loop split
        shards.Reset();
        int own = shards.ShardOf(unit.WorldScene);
        await shards.RunAsync(own, () => { unit.SetSlot(SecondSlot, "x"); return Task.CompletedTask; });
        Assert.Equal(0, Snapshot(shards).GetProperty("violations").GetInt64());
        Assert.Equal("x", unit.GetSlot(SecondSlot)); // from the world loop
        var snapshot = Snapshot(shards);
        Assert.Equal(2, snapshot.GetProperty("touches").GetInt64());
        Assert.Equal("unit-slot W->M off-loop", Assert.Single(snapshot.GetProperty("byOrigin").EnumerateObject()).Name);
    }

    [Fact]
    public async Task AViolationNamesTheWorkAndTheCaller()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        await shards.RunAsync(1, () => { TouchOtherMap(shards); return Task.CompletedTask; });
        var snapshot = Snapshot(shards);
        Assert.Equal("t M->M off-loop", Assert.Single(snapshot.GetProperty("byOrigin").EnumerateObject()).Name);
        // The first violation is sampled, with the caller's own method rather than its compiler-generated types.
        Assert.Contains("LoopShardsTests.TouchOtherMap", Assert.Single(snapshot.GetProperty("bySite").EnumerateObject()).Name);
    }

    private static void TouchOtherMap(LoopShards shards)
    {
        shards.ShardOf(10);
        shards.TouchMap(20, "t");
    }

    private readonly TaskCompletionSource<int> _posted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _scheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private LoopShards? _shards;

    private Task PostedOnSession() { _posted.SetResult(_shards?.Current ?? -1); return Task.CompletedTask; }
    private Task ScheduledOnMap() { _scheduled.SetResult(_shards?.Current ?? -1); return Task.CompletedTask; }
    private readonly TaskCompletionSource<int> _onWorld = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task ScheduledOnWorld() { _onWorld.SetResult(_shards?.Current ?? -1); return Task.CompletedTask; }

    [Fact]
    public async Task ASessionDeadlineRunsOnTheSessionsLoopAndAGlobalOneOnTheWorlds()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        await loop.StartAsync(default);
        var session = new GameSession(null!, null!)
        {
            Role = new Ro3Emu.Server.Accounts.Role(7, "a7", 1, "role7", 1, 1000, 1, 1, 0, 0, 10100, 0, 0, 0, 0),
            SceneEntry = 10100,
            Shards = shards,
        };
        int own = shards.ShardOf(session);
        Assert.NotEqual(LoopShards.World, own);
        var deadlines = new Deadlines(loop);
        var onSession = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var onWorld = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var onRealm = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var due = DateTimeOffset.UtcNow.AddSeconds(-1);
        await loop.InvokeAsync(async () =>
        {
            // The session's own work sets its deadline; the world sets the global one. Even a tick run from a map's work
            // posts the global callback on the world's loop.
            await shards.RunAsync(own, () =>
            {
                deadlines.Set(session, "k", due, (_, _, _, _) => { onSession.TrySetResult(shards.Current); return Task.CompletedTask; });
                return Task.CompletedTask;
            });
            deadlines.SetGlobal("g", due, (_, _, _) => { onWorld.TrySetResult(shards.Current); return Task.CompletedTask; });
            await shards.RunAsync(own, () => { deadlines.Tick(default); return Task.CompletedTask; });
        });
        Assert.Equal(own, await onSession.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(LoopShards.World, await onWorld.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        var snapshot = Snapshot(shards);
        Assert.True(snapshot.GetProperty("touches").GetInt64() > 0);
        Assert.Equal(0, snapshot.GetProperty("violations").GetInt64());
        // A realm-scoped session deadline runs on the world's loop (its check of the session counts under Realm).
        await loop.InvokeAsync(() => shards.RunAsync(own, () =>
        {
            deadlines.Set(session, "r", due, (_, _, _, _) => { onRealm.TrySetResult(shards.Current); return Task.CompletedTask; },
                realmScope: true);
            deadlines.Tick(default);
            return Task.CompletedTask;
        }));
        Assert.Equal(LoopShards.World, await onRealm.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await loop.StopAsync(default);
        deadlines.Dispose();
    }

    [Fact]
    public async Task SessionAndMapWorkRunsOnItsOwnersLoopUnderTheCallersName()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, metrics);
        var shards = _shards = Shards(loop, 2);
        await loop.StartAsync(default);
        var session = new GameSession(null!, null!)
        {
            Role = new Ro3Emu.Server.Accounts.Role(7, "a7", 1, "role7", 1, 1000, 1, 1, 0, 0, 10100, 0, 0, 0, 0),
            SceneEntry = 10100,
        };
        int own = shards.ShardOf(session), map = shards.ShardOf(30);
        Assert.NotEqual(own, map);
        int trackedOnSession = -1, trackedOnMap = -1, detachedOnSession = -1;
        await loop.InvokeAsync(() => shards.RunAsync(map, () =>
        {
            // Each is queued from the other loop: it runs where its session or map is, not where it was queued.
            loop.PostRuntimeOn(session, PostedOnSession);
            loop.TrackRuntimeDetached(session, "t", () => { trackedOnSession = shards.Current; return Task.CompletedTask; });
            loop.TrackDetachedOn(session, "t", () => { detachedOnSession = shards.Current; return Task.CompletedTask; });
            return shards.RunAsync(own, () =>
            {
                loop.ScheduleRuntime(30, TimeSpan.Zero, ScheduledOnMap);
                loop.ScheduleRuntimeOnWorld(TimeSpan.Zero, ScheduledOnWorld); // not the map loop that queued it
                loop.TrackRuntimeDetached(30, "t", () => { trackedOnMap = shards.Current; return Task.CompletedTask; });
                return Task.CompletedTask;
            });
        }));
        Assert.Equal(own, await _posted.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(map, await _scheduled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(LoopShards.World, await _onWorld.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal((own, map, own), (trackedOnSession, trackedOnMap, detachedOnSession));

        await loop.InvokeAsync(() => Task.CompletedTask); // the items before it are recorded once this one runs
        var names = JsonSerializer.SerializeToElement(metrics.Snapshot(), JsonSerializerOptions.Web).GetProperty("loop").GetProperty("itemWork")
            .EnumerateObject().Select(x => x.Name).ToList();
        // Named through the loop's and the shards' own wrappers for the caller's work.
        Assert.Contains("LoopShardsTests." + nameof(PostedOnSession), names);
        Assert.Contains("LoopShardsTests." + nameof(ScheduledOnMap), names);
        Assert.Contains("LoopShardsTests." + nameof(ScheduledOnWorld), names);
        Assert.DoesNotContain(names, n => n.StartsWith("GameLoop", StringComparison.Ordinal) || n.StartsWith("LoopShards.", StringComparison.Ordinal));
        await loop.StopAsync(default); // the loop thread is done before the metrics it writes are disposed
    }

    [Fact]
    public async Task ARunningServerCountsWithoutChangingWhatPlayersSee()
    {
        // A fake clock: no regeneration or other timed work touches the players between the reset and the read.
        await using var server = await TestServer.StartSyntheticAsync(o => o.Loops.MapLoops = 2, TestServer.CreateFakeClock());
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        // EnterWorldAsync sees SelfInfoEndFrame before the scene hooks finish. Wait for both
        // connections to finish that request so their remaining work cannot race the metrics reset.
        await Task.WhenAll(alice.HeartbeatAsync(), bob.HeartbeatAsync());
        Assert.NotNull(server.Session(alice).Shards);

        using var http = Operator.Client(server.Http);
        var snapshot = await http.GetFromJsonAsync<JsonElement>("/ro3emu/metrics/shards");
        Assert.True(snapshot.GetProperty("enabled").GetBoolean());
        Assert.True(snapshot.GetProperty("touches").GetInt64() > 0);
        // Role work queued from the world loop (a service ticker's post) runs on the loop of the session's map.
        var session = server.Session(alice);
        var shards = server.Service<LoopShards>();
        var ran = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await server.OnLoopAsync(() => server.Loop.PostOwned(session, () => { ran.SetResult(shards.Current); return Task.CompletedTask; }));
        int expected = await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(session)));
        Assert.NotEqual(LoopShards.World, expected);
        Assert.Equal(expected, await ran.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        (await http.PostAsync("/ro3emu/metrics/reset", null)).EnsureSuccessStatusCode();
        Assert.Equal(0, (await http.GetFromJsonAsync<JsonElement>("/ro3emu/metrics/shards")).GetProperty("touches").GetInt64());
    }

    [ClientDataFact]
    public async Task WithTheLoopSplitStatusEffectsTickAndEndOnTheLoopOfTheirBearer()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        await using var alice = await server.InWorldAsync("Alice");
        var s = server.Session(alice);
        var monsters = server.Service<MonsterService>();
        var buffs = server.Service<BuffService>();
        var shards = server.Service<LoopShards>();
        var monster = await server.OnLoopAsync(async () => (await monsters.SpawnSingleAsync(s.SceneEntry, 5000001,
            new MapPoint(s.Position.X + 1, s.Position.Y, s.Position.Z, 0), s.InstanceId,
            customTemplate: monsters.Template(5000001)! with { RoamDistance = 0, Atk = 1, Matk = 1 }))!);
        await server.OnLoopAsync(async () =>
        {
            shards.Reset();
            // A field curse that ticks on Alice, a stun on the monster: both short.
            await buffs.AddAsync(s, 5001801, 2500, monster.Uid);
            await buffs.AddSupportAsync(monster, 901601, 500, s.Role!.Id);
        });
        await server.UntilAsync(() => !s.Buffs.Any(b => b.ConfigId == 5001801)
            && buffs.UnitBuffs(monster).Count == 0 && buffs.PeriodicCountOf(s) == 0, "the buffs ticked and ended");
        // The ticker's steps, the periodic ticks and the expiries ("periodic buff tick", "buff expiration", "unit buff
        // expiration") read the session's and the unit's slots on the loop of their map. Only the test's own reads from
        // the world loop count, under its name.
        var origins = JsonSerializer.SerializeToElement(shards.Snapshot()).GetProperty("byOrigin").EnumerateObject()
            .Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("buff", StringComparison.OrdinalIgnoreCase));
        Assert.All(origins.Where(o => o.StartsWith("slot ", StringComparison.Ordinal) || o.StartsWith("unit-slot ", StringComparison.Ordinal)),
            o => Assert.True(o.Contains(nameof(TestServer), StringComparison.Ordinal) || o.Contains(nameof(LoopShardsTests), StringComparison.Ordinal), o));
    }

    [ClientDataFact]
    public async Task WithTheLoopSplitAnAuraStaysOnItsMapAndStartsAgainWhereItsCarrierLoads()
    {
        const int HolyLight = 2328101, HolyLightBuff = 2328301; // the carrier keeps it across maps (_iSceneClear 0)
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        var (a, b) = (server.Session(alice), server.Session(bob));
        var buffs = server.Service<BuffService>();
        var scenes = server.Service<SceneService>();
        var shards = server.Service<LoopShards>();
        await server.OnLoopAsync(() => scenes.TeleportInMapAsync(b, new MapPoint(a.Position.X + 2, a.Position.Y, a.Position.Z, 0)));
        await server.OnLoopAsync(() => buffs.AddAsync(a, HolyLight, 60_000, a.Role!.Id));
        await server.UntilAsync(() => b.Buffs.Any(x => x.ConfigId == HolyLightBuff), "the aura on Bob");
        // Alice goes to a map of the other loop: Bob, left behind, loses the aura on his map's loop, and Alice's aura
        // carries starts again once her new scene is loaded.
        long start = a.SceneEntry, away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, start)));
        await server.OnLoopAsync(() => shards.Reset());
        await server.OnLoopAsync(async () => Assert.True(await scenes.EnterSceneAsync(a, away)));
        await TestServer.NextAsync(alice, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await alice.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !b.Buffs.Any(x => x.ConfigId == HolyLightBuff), "Bob losing the aura");
        await server.UntilAsync(() => a.Buffs.Any(x => x.ConfigId == HolyLight) && buffs.HaloCount == 1, "Alice's aura registered on her new map");
        var origins = JsonSerializer.SerializeToElement(shards.Snapshot()).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("aura", StringComparison.Ordinal));
    }

    [ClientDataFact]
    public async Task WithTheLoopSplitALinesRespawnRunsOnTheLoopOfItsMap()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var monsters = server.Service<MonsterService>();
        var world = server.Service<World>();
        var shards = server.Service<LoopShards>();
        var line = RuntimeMapKey.Public(10640); // Shipwreck Labyrinth Floor 1: one pool group
        MonsterUnit dead = null!;
        int alive = 0;
        int Kin() => world.UnitsIn(line.WorldScene).OfType<MonsterUnit>().Count(m => m.Group == dead.Group && !m.Dead);
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(line.WorldScene), async () =>
        {
            await monsters.EnsureSpawnedAsync(line);
            dead = world.UnitsIn(line.WorldScene).OfType<MonsterUnit>().First(m => m.Group.Pool);
            alive = Kin();
            await monsters.KillAsync(dead);
        }));
        await server.OnLoopAsync(() => shards.Reset());
        // The corpse deadline, then the replacement's, each stepped by the line's own loop.
        for (int step = 1; step <= 2; step++)
        {
            var at = server.Loop.Now + TimeSpan.FromMinutes(step * 10);
            await server.OnLoopAsync(() => monsters.Tick(new GameTime(at, TimeSpan.Zero)));
            await server.UntilAsync(() => !world.UnitsIn(line.WorldScene).Contains(dead), "the corpse removed");
        }
        await server.UntilAsync(() => Kin() == alive, "the replacement");
        var origins = JsonSerializer.SerializeToElement(shards.Snapshot()).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.StartsWith("map-local", StringComparison.Ordinal) || o.Contains("monster deadline", StringComparison.Ordinal));
    }

    [ClientDataFact]
    public async Task WithTheLoopSplitAFieldMvpIsSteppedByTheLoopOfItsMap()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var mvps = server.Service<MvpService>();
        var shards = server.Service<LoopShards>();
        var world = server.Service<World>();
        await server.OnLoopAsync(() => shards.Reset());
        // The loop's own ticks spawn the field MVPs (born on a fresh realm) within a second, each on its map's loop.
        await server.UntilAsync(() => world.AllUnits().OfType<MonsterUnit>().Any(m => m.SpecialsOwnedByMvp), "a field MVP spawned");
        // A few more one-second checks with the boss alive (its skills, its notices).
        var at = server.Loop.Now;
        for (int step = 1; step <= 3; step++)
        {
            var now = at + TimeSpan.FromSeconds(step);
            await server.OnLoopAsync(() => mvps.Tick(new GameTime(now, TimeSpan.FromSeconds(1))));
        }
        var origins = JsonSerializer.SerializeToElement(shards.Snapshot()).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.StartsWith("map-local", StringComparison.Ordinal) || o.Contains("MVP", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EachLoopRebalancesThePlayersOfItsOwnMaps()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        var sink = new LoopSink(() => shards.Current);
        var world = new World(sink, loop, NullLogger<World>.Instance);
        int nextId = 1;
        GameSession Player(long scene, float x, int limit = World.MaxViewLimit)
        {
            var channel = new Ro3Emu.Server.Net.PhonestChannel(
                new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream,
                    System.Net.Sockets.ProtocolType.Tcp), NullLogger.Instance);
            int id = nextId++;
            return new GameSession(channel, null!)
            {
                Role = new Ro3Emu.Server.Accounts.Role(id, "a" + id, 1, "role" + id, 1, 1000, 1, 1, 0, 0, scene, x, 0, 100, 0),
                SceneEntry = scene,
                Position = new Romsg.Vec3 { X = x, Z = 100 },
                ViewLimit = limit,
            };
        }
        // On each of two maps a viewer with a cap of one shows the farther player; a nearer one came after it was full.
        var viewers = new List<GameSession>();
        var all = new List<GameSession>();
        loop.ShardSessions = () => all;
        await loop.StartAsync(default);
        await loop.InvokeAsync(async () =>
        {
            foreach (long scene in new long[] { 10100, 10200 })
            {
                var far = Player(scene, 130);
                await world.JoinAsync(far);
                var low = Player(scene, 100, limit: 1);
                await world.JoinAsync(low);
                var near = Player(scene, 101);
                await world.JoinAsync(near);
                Assert.Equal([far], low.Visible);
                viewers.Add(low);
                all.AddRange([far, low, near]);
            }
            Assert.NotEqual(shards.ShardOf(10100), shards.ShardOf(10200));
            shards.Reset();
            sink.Enters.Clear();
            // A second of ticks: every viewer's slot comes once, and each loop swaps on its own map. The loop's own timer
            // cannot step in between: the sink completes at once, so this invocation never yields.
            var ticker = world.AoiRebalancer;
            for (int tick = 1; tick <= 20; tick++) ticker.Tick(new GameTime(TimeSpan.FromMilliseconds(50 * tick), default));
        });
        foreach (var low in viewers) Assert.Equal(101, Assert.Single(low.Visible).Position.X);
        // Each swap was sent from the loop of its viewer's map (the one rebalancer ran on the world loop before).
        Assert.Equal(2, sink.Enters.Count);
        Assert.All(sink.Enters, e => Assert.Equal(shards.ShardOf(e.Scene), e.Loop));
        Assert.Equal(0, Snapshot(shards).GetProperty("violations").GetInt64());
        await loop.StopAsync(default);
    }

    [Fact]
    public async Task AClosedMapTakesItsSceneEffectsWithIt()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.Loops.MapLoops = 2);
        var effects = server.Service<WorldEffectsService>();
        var world = server.Service<World>();
        const long room = 9_000_001; // a private room's map, empty
        var field = new Romsg.ForceFieldInfo
        {
            Uuid = 17,
            CustomField = new Romsg.CustomForceField
            {
                FieldType = Romsg.ForceFieldType.Direction, ForceDir = 90, ForceSpeed = 3,
                ForceRangeInfo = new Romsg.ShapeRange
                {
                    Type = Romsg.RangeType.Circle, CircleRange = new Romsg.CircleShape { Center = new Romsg.Vec3(), Radius = 5 },
                },
            },
        };
        var shards = server.Service<LoopShards>();
        var life = TimeSpan.FromMilliseconds(200);
        bool expired = false;
        await server.OnLoopAsync(async () =>
        {
            Assert.True(await effects.PutForceFieldAsync(room, field, life));
            Assert.False(await effects.PutForceFieldAsync(room, field, life)); // the id is taken on that map
            Assert.True(world.TryRemoveInstance(room));
            Assert.False(shards.Placed(room));
            Assert.True(await effects.PutForceFieldAsync(room, field, life)); // gone with the map (it stayed before)
            Assert.True(world.TryRemoveInstance(room));
            // A mark queued after both expiries, with a longer delay: it runs once they have.
            server.Loop.ScheduleRuntime(life * 2, () => { expired = true; return Task.CompletedTask; });
        });
        // Both fields' expiries fire after their map closed: neither places it again.
        await server.UntilAsync(() => expired, "the expiries ran");
        Assert.False(await server.OnLoopAsync(() => Task.FromResult(shards.Placed(room))));
    }

    private sealed class SilentSink : IAoiSink
    {
        public Task EnterAsync(GameSession a, GameSession b) => Task.CompletedTask;
        public Task LeaveAsync(GameSession a, GameSession b) => Task.CompletedTask;
        public Task MoveAsync(GameSession a, GameSession b, Romsg.WalkReq w) => Task.CompletedTask;
        public Task TurnAsync(GameSession a, GameSession b, float f) => Task.CompletedTask;
        public Task UnitsChangedAsync(GameSession a, IReadOnlyList<WorldUnit> b, IReadOnlyList<long> c) => Task.CompletedTask;
        public Task UnitMoveAsync(GameSession a, Romsg.MovementChangeNtf b) => Task.CompletedTask;
    }

    [Fact]
    public async Task AnEmptyLineIsRetiredOnTheLoopOfItsMapAndRemovedOnTheWorlds()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        var data = new Ro3Emu.Server.Data.GameData(Options.Create(new ServerOptions { GameDataDir = SyntheticData.Dir }),
            NullLogger<Ro3Emu.Server.Data.GameData>.Instance);
        ((IDictionary<string, JsonElement>)data.Table("MapConfig"))["10100"] =
            JsonSerializer.SerializeToElement(new { _iRoleAlert = 1, _iRoleCntLimit = 2, _iAllowCreateLine = 1 });
        var lines = new PublicLineManager(data, new World(new SilentSink(), loop, NullLogger<World>.Instance));
        GameSession a = new(null!, null!), b = new(null!, null!);
        lines.TryReserve(a, 10100);
        var extra = lines.TryReserve(b, 10100)!;
        long scene = extra.Map.WorldScene;
        int expected = shards.ShardOf(scene);
        Assert.NotEqual(LoopShards.World, expected);
        int checkedOn = -1, retiredOn = -1;
        lines.HasPendingWork.Subscribe(_ => { checkedOn = shards.Current; return false; });
        lines.Retiring.Subscribe(_ => { retiredOn = shards.Current; return Task.CompletedTask; });
        lines.Release(b, extra);
        shards.Reset();

        await lines.RetireEmptyAsync();

        Assert.Equal((expected, expected), (checkedOn, retiredOn));
        Assert.False(shards.Placed(scene)); // the world removed the map after its owners let it go
        Assert.Single(lines.Snapshot(10100));
        Assert.Equal(0, Snapshot(shards).GetProperty("violations").GetInt64());
    }

    [Fact]
    public async Task ADisconnectedRoleIsHandedOverOnTheLoopOfItsMap()
    {
        await using var server = await TestServer.StartSyntheticAsync(o =>
        {
            o.Loops.MapLoops = 2;
            o.ReconnectGraceSeconds = 0; // the drop logs the role out at once
        }, TestServer.CreateFakeClock());
        var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        var (a, b) = (server.Session(alice), server.Session(bob));
        var shards = server.Service<LoopShards>();
        int map = await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(a)));
        Assert.NotEqual(LoopShards.World, map);
        Assert.Equal(map, await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(b))));
        var phases = new List<(string Phase, int Shard)>();
        server.Service<Ro3Emu.Server.Game.Ownership.RoleHandover>().PhaseForTest = (phase, s) =>
        {
            if (ReferenceEquals(s, a)) phases.Add((phase, shards.Current));
        };
        await server.OnLoopAsync(() => shards.Reset());

        await alice.DisposeAsync(); // the connection closes on the world's loop
        await server.UntilAsync(() => phases.Any(p => p.Phase == "Detached"), "Alice's role handed over");

        // Every step ran on Alice's map loop, after the scene step had taken her off the map too.
        Assert.All(phases, p => Assert.Equal(map, p.Shard));
        Assert.Equal(LoopShards.World, await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(a))));
        // A role without a guild takes no guild key (the world's) in its cleanup either.
        Assert.Equal(0, Snapshot(shards).GetProperty("violations").GetInt64());
    }

    /// <summary>
    /// Stage E2.2: work queued for a session's loop that lands after the session moved to another loop (here its handover
    /// pinned it elsewhere while the hop was on its way) is forwarded to that loop instead of running on the one it left.
    /// </summary>
    [Fact]
    public async Task WorkForASessionThatMovedWhileItsHopWasQueuedFollowsItToItsNewLoop()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => { o.Loops.MapLoops = 2; o.Loops.YieldHops = true; },
            TestServer.CreateFakeClock());
        await using var alice = await server.InWorldAsync("Alice");
        var a = server.Session(alice);
        var shards = server.Service<LoopShards>();
        var loop = server.Service<GameLoop>();
        int map = await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(a)));
        Assert.NotEqual(LoopShards.World, map);
        int other = map == 1 ? 2 : 1;
        int ranOn = -1;
        await server.OnLoopAsync(async () =>
        {
            Assert.Equal(LoopShards.World, shards.Current);
            var hop = loop.OnSessionAsync(a, () => { ranOn = shards.Current; return Task.CompletedTask; });
            Assert.Equal(-1, ranOn); // queued, not run
            a.HandoverShard = other;
            try { await hop; }
            finally { a.HandoverShard = null; }
        });
        Assert.Equal(other, ranOn);
    }

    /// <remarks>With hops yielding (stage E2.0) the handover's cleanup starts later on the world's loop: the pin must
    /// hold until it ends, not be dropped as if the loop had refused the cleanup.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARoleHandedOverWhileItsFirstSceneIsPreparedStaysTheWorlds(bool yieldHops)
    {
        await using var server = await TestServer.StartSyntheticAsync(o => { o.Loops.MapLoops = 2; o.Loops.YieldHops = yieldHops; },
            TestServer.CreateFakeClock());
        var shards = server.Service<LoopShards>();
        var handover = server.Service<Ro3Emu.Server.Game.Ownership.RoleHandover>();
        var sessions = server.Service<SessionRegistry>();
        GameSession? alice = null;
        int? arrival = null, pinned = null;
        var phases = new List<int>();
        handover.PhaseForTest = (_, s) => { if (ReferenceEquals(s, alice)) phases.Add(shards.Current); };
        // A drop while the login's first scene is prepared on the map's loop: the role select, still loading, unwinds on
        // the world's loop, so its handover runs there too.
        server.Service<SceneService>().PlayerEntering.Subscribe(map =>
        {
            alice ??= sessions.All().First(s => s.Role?.Name == "Alice");
            arrival = shards.Current;
            using (shards.Enter(LoopShards.World)) _ = handover.Begin(alice);
            pinned = alice.HandoverShard;
            return Task.CompletedTask;
        });
        await Assert.ThrowsAnyAsync<Exception>(() => server.InWorldAsync("Alice"));
        await server.UntilAsync(() => alice?.Owner == null && alice?.HandoverShard == null, "Alice's role handed over");

        Assert.NotEqual(LoopShards.World, arrival);
        Assert.Equal(LoopShards.World, pinned);
        Assert.NotEmpty(phases);
        Assert.All(phases, shard => Assert.Equal(LoopShards.World, shard));
        Assert.Null(alice!.ArrivalShard);
    }

    [Fact]
    public async Task AGuildlessRolePublishesItsSceneLoadWithoutTheGuildCatalogsKey()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.Loops.MapLoops = 2, TestServer.CreateFakeClock());
        var shards = server.Service<LoopShards>();
        await server.OnLoopAsync(() => shards.Reset());

        // The login's scene load runs on the map's loop and publishes the online state and the scene guild id there.
        await using var alice = await server.InWorldAsync("Alice");
        await server.UntilAsync(() => server.Session(alice).GuildOnlinePublished, "Alice's scene publication");

        var origins = Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        // The scene loaded hooks still take their families' world keys (escort, territories: stage E1.5).
        Assert.DoesNotContain(origins, o => o.Contains("scene online publication", StringComparison.Ordinal));
    }

    [ClientDataFact]
    public async Task ARoleSwitchLoadsTheRoleOnTheWorldsLoopLikeALogin()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        await using var alice = await server.InWorldAsync("Alice");
        Assert.NotEqual(LoopShards.World, await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(server.Session(alice)))));
        await server.OnLoopAsync(() => shards.Reset());
        // A select sent while the role is in the world arrives on its map loop; the old role is handed over there and
        // the selected one loads on the world's (stage E1.4, Q167).
        await alice.EnterWorldAsync(alice.Roles.Single().Id);

        var origins = Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("role select", StringComparison.Ordinal));
    }

    [ClientDataFact]
    public async Task ALogoutRepliesOnTheWorldsLoopAfterTheHandover()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        await using var alice = await server.InWorldAsync("Alice");
        Assert.NotEqual(LoopShards.World, await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(server.Session(alice)))));
        await server.OnLoopAsync(() => shards.Reset());
        // The logout arrives on the role's map loop; the handover hands the session to the world's loop, which replies.
        await alice.SendGameAsync(MsgId.Logout, new Romsg.LogoutReq());
        await TestServer.NextAsync(alice, MsgId.Logout, Romsg.LogoutResp.Parser);

        var origins = Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.StartsWith("send ", StringComparison.Ordinal));
    }

    /// <summary>A role's own claims (Realm of Gods first pass and honor) reserve only the role: nothing of the world's.</summary>
    [ClientDataFact]
    public async Task ARolesOwnClaimsReserveNothingOfTheWorlds()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        await using var alice = await server.InWorldAsync("Alice");
        await server.OnLoopAsync(() =>
        {
            Assert.NotEqual(LoopShards.World, shards.ShardOf(server.Session(alice)));
            shards.Reset();
            return Task.CompletedTask;
        });
        await alice.SendGameAsync(DungeonService.ClaimFirstPass, new Romsg.ClaimFirstPassAwardReq { MultiDungeonId = 1, MarkId = 1 });
        await TestServer.NextAsync(alice, DungeonService.ClaimFirstPass, Romsg.ClaimFirstPassAwardResp.Parser);
        await alice.SendGameAsync(DungeonService.ClaimHonor, new Romsg.MultiDungeonClaimHonorAwardReq { MultiDungeonId = 1, MarkId = 1 });
        await TestServer.NextAsync(alice, DungeonService.ClaimHonor, Romsg.MultiDungeonClaimHonorAwardResp.Parser);
        await server.OnLoopAsync(() => Task.CompletedTask);

        Assert.Empty(Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    [ClientDataFact]
    public async Task AScenesFirstVisitPopulatesItsStallsOnTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        await using var alice = await server.InWorldAsync("Alice");
        await server.OnLoopAsync(() => shards.Reset());
        // Prontera's first visit, beside its system stalls (StallSystemTrigger 2: 10100 at 585, 4). The scene load on
        // the map's loop only asks; the market's maintenance runs on the world's loop, each stall actor on its line's
        // map loop and the AOI notice to Alice on her session's loop (stage E1.5, Q167/Q168).
        await server.GmAsync(alice, "!warp 10100 583 10");
        await TestServer.NextAsync(alice, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == 10100);
        await alice.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = 10100 });
        await TestServer.NextAsync(alice, GameAoiSink.SyncAoiView, Romsg.AoIViewChangeData.Parser,
            view => view.Bases.Any(b => b.EntityType == 9));
        Assert.True(server.Service<StallsService>().KeepsScene(10100));

        var origins = Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("stall", StringComparison.Ordinal));
    }

    [ClientDataFact]
    public async Task ALoginAndAMapChangePrepareTheArrivalOnTheLoopOfTheDestination()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        await server.OnLoopAsync(() => shards.Reset());
        // The role select runs on the world's loop (the role loads there); its first scene's monsters, PlayerEntering
        // and 70010 are prepared on the loop of that map.
        await using var alice = await server.InWorldAsync("Alice");
        var a = server.Session(alice);
        // A warp from Alice's map's loop to a town of the other loop: the town is prepared on its own loop.
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(a), async () => Assert.True(await scenes.EnterSceneAsync(a, away))));
        await TestServer.NextAsync(alice, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await alice.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !a.SceneLoading, "Alice in the town");

        var origins = Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("W->M role select", StringComparison.Ordinal));
        Assert.DoesNotContain(origins, o => o.Contains(" M->M ", StringComparison.Ordinal));
        Assert.Null(a.ArrivalShard);
    }

    /// <summary>
    /// Regeneration that waited at the character gate while a map change held it (stage E1.4, the Moving step) must not
    /// go on from the old map's loop once the role moved: it starts over on the new one.
    /// </summary>
    [ClientDataFact]
    public async Task FollowingWorkThatWaitedThroughAMoveStartsOverOnTheNewLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        await using var alice = await server.InWorldAsync("Alice");
        var a = server.Session(alice);
        var ran = new TaskCompletionSource<(int Current, int Owner)>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0, from = 0, to = 0;
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(a), async () =>
        {
            shards.Reset();
            from = shards.Current;
            to = from == 1 ? 2 : 1;
            // The map change: it holds Alice's gate while she moves to the other map loop.
            using (await CharacterService.LockAsync(a, flush: false))
            {
                server.Service<GameLoop>().TrackRuntimeDetachedFollowing(a, "test regeneration", async () =>
                {
                    attempts++;
                    using var held = await CharacterService.LockAsync(a, flush: false);
                    ran.TrySetResult((shards.Current, shards.ShardOf(a)));
                });
                a.HandoverShard = to;
            }
        }));
        try
        {
            var (current, owner) = await ran.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(to, owner);
            Assert.Equal(to, current);
            Assert.Equal(2, attempts);
        }
        finally { await server.OnLoopAsync(() => { a.HandoverShard = null; return Task.CompletedTask; }); }
        Assert.Empty(Snapshot(shards).GetProperty("byOrigin").EnumerateObject()
            .Where(o => o.Name.Contains("test regeneration", StringComparison.Ordinal)).Select(o => o.Name));
    }

    [ClientDataFact]
    public async Task RoleWorkQueuedWhileTheRoleLoadsRunsOnItsMapsLoopOnceAdmitted()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        await server.OnLoopAsync(() => shards.Reset());
        // The role select (the world's loop) queues the role's activity refresh and its quest refreshes; they wait for
        // the role's key, which the select holds until the role is attached to its map, and then run on that map's loop.
        await using var alice = await server.InWorldAsync("Alice");
        var a = server.Session(alice);
        await server.UntilAsync(() => a.Activities.ActivitiesReady, "Alice's activities");
        for (int i = 0; i < 5; i++) await server.OnLoopAsync(() => Task.CompletedTask);

        var origins = Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("W->M activity reconciliation", StringComparison.Ordinal)
            || o.Contains("W->M runtime/QueueRefresh", StringComparison.Ordinal) || o.Contains("W->M timer/", StringComparison.Ordinal));
    }

    /// <summary>A town on another loop than <paramref name="scene"/>'s.</summary>
    [ClientDataFact]
    public async Task ATeamOfTwoMapLoopsIsRunOnTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        var (a, b) = (server.Session(alice), server.Session(bob));
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(b), async () => Assert.True(await scenes.EnterSceneAsync(b, away))));
        await TestServer.NextAsync(bob, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await bob.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !b.SceneLoading, "Bob in the town");
        Assert.NotEqual(await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(a))),
            await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(b))));
        long bobId = b.Role!.Id, aliceId = a.Role!.Id;
        await server.OnLoopAsync(() => shards.Reset());

        // A team across two map loops: its routes run on the world's loop (E1.5, Q167), the members' sessions and
        // replies on their own loops.
        await alice.SendGameAsync(TeamService.TeamCreate, new Romsg.TeamCreateReq { TeamType = Romsg.TeamType.Five, TargetId = 1001 });
        var created = await TestServer.NextAsync(alice, TeamService.TeamCreate, Romsg.TeamCreateResp.Parser);
        Assert.Equal(0, created.Result);
        await alice.SendGameAsync(TeamService.TeamInvite, new Romsg.InviteIntoTeamReq { Guid = bobId });
        Assert.Equal(0, (await TestServer.NextAsync(alice, TeamService.TeamInvite, Romsg.InviteIntoTeamResp.Parser)).Result);
        await TestServer.NextAsync(bob, TeamService.TeamNotifyInvitee, Romsg.NotifyInvitee.Parser);
        await bob.SendGameAsync(TeamService.TeamInviteeResp, new Romsg.InviteeResp { TeamId = created.TeamId, IsAgree = true, InviteGuid = aliceId });
        Assert.Equal(0, (await TestServer.NextAsync(bob, TeamService.TeamInviteeResp, Romsg.InviteeRespResp.Parser)).Result);
        var joined = await TestServer.NextAsync(alice, TeamService.TeamNewMember, Romsg.BroadCastNewMemberEnter.Parser, m => m.DetailInfo.Guid == bobId);
        // Bob's card was taken on his own loop when he answered: his town and his real HP, not a login-time card.
        Assert.Equal(away, joined.DetailInfo.MapId);
        Assert.True(joined.DetailInfo.BattleInfo.MaxHpValue > 1);
        await bob.SendGameAsync(TeamService.TeamLeave, new Romsg.LeaveTeamReq());
        Assert.Equal(0, (await TestServer.NextAsync(bob, TeamService.TeamLeave, Romsg.LeaveTeamResp.Parser)).Result);
        await TestServer.NextAsync(alice, TeamService.TeamBroadcastLeave, Romsg.BroadCastMemberLeave.Parser);

        // The members' roles are reserved and their rows written from the world (remote); nothing else of theirs is touched.
        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.True(snapshot.GetProperty("remote").GetInt64() > 0);
        var origins = snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("team", StringComparison.OrdinalIgnoreCase) || o.Contains("dispatcher/economic", StringComparison.Ordinal));
    }

    /// <summary>
    /// A guild member's scene load: its own part (team entry) on its map loop under its own keys, the guild's part
    /// (online state, scene guild id) on the world's loop once those are released (E-design §12).
    /// </summary>
    [ClientDataFact]
    public async Task AGuildMembersSceneLoadPublishesToTheGuildFromTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => { o.Loops.MapLoops = 2; o.SeasonStart = "2026-10-05"; o.PlayBook = 101; });
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        await using var alice = await server.InWorldAsync("Alice");
        await server.GmAsync("alice", "!lvl 40");
        var a = server.Session(alice);
        await alice.SendGameAsync(GuildService.Create, new Romsg.GuildCreateReq
        {
            Name = "Hearth", Icon = new Romsg.GuildHeadIcon { BackgroundType = 100101, IconType = 200101 },
        });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildService.Create, Romsg.GuildCreateResp.Parser)).Result);
        long guild = (await TestServer.NextAsync(alice, GuildService.Full, Romsg.GuildFullInfoNtf.Parser, x => x.Guid > 0)).Guid;
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(a), async () => Assert.True(await scenes.EnterSceneAsync(a, away))));
        await TestServer.NextAsync(alice, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await server.OnLoopAsync(() => shards.Reset());

        await alice.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await TestServer.NextAsync(alice, GuildService.SceneGuildId, Romsg.SwitchSceneSyncGuildId.Parser, x => x.Guildid == guild);
        await server.OnLoopAsync(() => Task.CompletedTask);

        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.True(snapshot.GetProperty("remote").GetInt64() > 0);
        Assert.Empty(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    /// <summary>A guild member's logout: its handover cleanup on its map loop takes only its own keys, and its offline
    /// state reaches the guild from the world's loop once the handover ended (E-design §12).</summary>
    [ClientDataFact]
    public async Task AGuildMembersLogoutPublishesOfflineFromTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => { o.Loops.MapLoops = 2; o.SeasonStart = "2026-10-05"; o.PlayBook = 101; });
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        var alice = await server.InWorldAsync("Alice");
        await server.GmAsync("alice", "!lvl 40");
        var a = server.Session(alice);
        long role = a.Role!.Id;
        await alice.SendGameAsync(GuildService.Create, new Romsg.GuildCreateReq
        {
            Name = "Hearth", Icon = new Romsg.GuildHeadIcon { BackgroundType = 100101, IconType = 200101 },
        });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildService.Create, Romsg.GuildCreateResp.Parser)).Result);
        long guild = (await TestServer.NextAsync(alice, GuildService.Full, Romsg.GuildFullInfoNtf.Parser, x => x.Guid > 0)).Guid;
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(a), async () => Assert.True(await scenes.EnterSceneAsync(a, away))));
        await TestServer.NextAsync(alice, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await alice.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await TestServer.NextAsync(alice, GuildService.SceneGuildId, Romsg.SwitchSceneSyncGuildId.Parser, x => x.Guildid == guild);
        await server.UntilAsync(() => server.Service<Ro3Emu.Server.Accounts.GuildStore>().Get(guild)!.Members[role].OfflineTime == -1, "Alice online");
        await server.OnLoopAsync(() => shards.Reset());

        await alice.DisposeAsync();
        await server.UntilAsync(() => server.Service<Ro3Emu.Server.Accounts.GuildStore>().Get(guild)!.Members[role].OfflineTime > 0, "Alice offline");
        await server.OnLoopAsync(() => Task.CompletedTask);

        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.Empty(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    /// <summary>
    /// The offline publication of a logout yields only to a later login that already published itself online. A login
    /// that has not (it may drop before its scene loads and publish nothing) does not stop it (review of #986).
    /// </summary>
    [ClientDataFact]
    public async Task AGuildMembersOfflineYieldsOnlyToALoginThatPublishedOnline()
    {
        await using var server = await TestServer.StartClientAsync(o => { o.Loops.MapLoops = 2; o.SeasonStart = "2026-10-05"; o.PlayBook = 101; });
        await using var alice = await server.InWorldAsync("Alice");
        await server.GmAsync("alice", "!lvl 40");
        var a = server.Session(alice);
        long role = a.Role!.Id;
        await alice.SendGameAsync(GuildService.Create, new Romsg.GuildCreateReq
        {
            Name = "Hearth", Icon = new Romsg.GuildHeadIcon { BackgroundType = 100101, IconType = 200101 },
        });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildService.Create, Romsg.GuildCreateResp.Parser)).Result);
        long guild = (await TestServer.NextAsync(alice, GuildService.Full, Romsg.GuildFullInfoNtf.Parser, x => x.Guid > 0)).Guid;
        var store = server.Service<Ro3Emu.Server.Accounts.GuildStore>();
        var guilds = server.Service<GuildService>();
        await server.UntilAsync(() => store.Get(guild)!.Members[role].OfflineTime == -1, "Alice online");
        // An earlier attachment's offline publication, with Alice's current login online and published: it yields.
        Task Offline() => server.OnLoopAsync(() => guilds.RunGuildAsync(null, [guild], [],
            () => guilds.RosterOnlineAsync(role, null, null, false, guild, leaving: null)));
        await Offline();
        Assert.Equal(-1, store.Get(guild)!.Members[role].OfflineTime);
        // The same with a login that has not published itself yet: the offline state lands.
        await server.OnLoopAsync(() => { a.GuildOnlinePublished = false; return Task.CompletedTask; });
        await Offline();
        Assert.True(store.Get(guild)!.Members[role].OfflineTime > 0);
    }

    /// <summary>The territory reconciliation is the world's (stage E1.5): it reserves a participant on another loop as a
    /// world family and changes that participant's session (its fatigue, buff, siege data) on the participant's loop.</summary>
    [ClientDataFact]
    public async Task TheTerritoryReconciliationReachesAParticipantOnItsOwnLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => { o.Loops.MapLoops = 2; o.SeasonStart = "2026-10-05"; o.PlayBook = 101; });
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        var territory = server.Service<TerritoryWarsService>();
        var roles = server.Service<Ro3Emu.Server.Accounts.RoleStore>();
        var owners = server.Service<OwnerRegistry>();
        await using var alice = await server.InWorldAsync("Alice");
        var a = server.Session(alice);
        long id = a.Role!.Id;
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(a), async () => Assert.True(await scenes.EnterSceneAsync(a, away))));
        await TestServer.NextAsync(alice, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await alice.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !a.SceneLoading && a.GuildOnlinePublished, "Alice in the town");
        // Alice has fatigue that has run out.
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(a), async () =>
        {
            using var scope = await owners.EnterAsync("test fatigue", ReservationKey.Role(id));
            var r = territory.LoadRole(id);
            r.Fatigue = 5;
            r.LastFatigue = 0;
            var transaction = roles.NewTransaction();
            TerritoryWarsService.SaveRole(id, r, transaction);
            await roles.CommitAsync(transaction, "test fatigue");
            a.Instances.TerritoryWars = r;
        }));
        await server.OnLoopAsync(() => shards.Reset());

        await server.OnLoopAsync(territory.ReconcileAsync);
        await server.OnLoopAsync(() => Task.CompletedTask);

        Assert.Equal(0, a.Instances.TerritoryWars!.Fatigue);
        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.Empty(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    [ClientDataFact]
    public async Task AGuildOfTwoMapLoopsIsRunOnTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => { o.Loops.MapLoops = 2; o.SeasonStart = "2026-10-05"; o.PlayBook = 101; });
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        await server.GmAsync("alice", "!lvl 40");
        await server.GmAsync("bob", "!lvl 40");
        var (a, b) = (server.Session(alice), server.Session(bob));
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(b), async () => Assert.True(await scenes.EnterSceneAsync(b, away))));
        await TestServer.NextAsync(bob, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await bob.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !b.SceneLoading, "Bob in the town");
        await server.OnLoopAsync(() => shards.Reset());

        // A guild across two map loops: create, invite, accept (E1.5, Q167).
        await alice.SendGameAsync(GuildService.Create, new Romsg.GuildCreateReq
        {
            Name = "Hearth", Icon = new Romsg.GuildHeadIcon { BackgroundType = 100101, IconType = 200101 },
        });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildService.Create, Romsg.GuildCreateResp.Parser)).Result);
        long guild = (await TestServer.NextAsync(alice, GuildService.Full, Romsg.GuildFullInfoNtf.Parser, x => x.Guid > 0)).Guid;
        await alice.SendGameAsync(GuildService.Invite, new Romsg.GuildInviteReq { TarPlayerID = { b.Role!.Id } });
        var invite = await TestServer.NextAsync(bob, GuildService.InviteNtf, Romsg.GuildInviteNtf.Parser);
        await bob.SendGameAsync(GuildService.InviteAck, new Romsg.GuildInviteAckReq { GuildID = guild, Token = invite.Token, Accept = true });
        Assert.Equal(0, (await TestServer.NextAsync(bob, GuildService.InviteAck, Romsg.GuildInviteAckResp.Parser)).Result);
        await TestServer.NextAsync(bob, GuildService.Full, Romsg.GuildFullInfoNtf.Parser, x => x.Guid == guild);

        // Bob's own guild view and what follows from it reach him on his loop.
        await server.UntilAsync(() => b.Guild?.GuildId == guild, "Bob's guild view");
        await alice.SendGameAsync(GuildService.Kick, new Romsg.GuildMemberKickReq { TarPlayerIDs = { b.Role!.Id }, IfSingleKick = true });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildService.Kick, Romsg.GuildMemberKickResp.Parser)).Result);
        await server.UntilAsync(() => b.Guild is not { GuildId: > 0 }, "Bob out of the guild");
        await server.OnLoopAsync(() => Task.CompletedTask); // the follow-ups the kick posted
        // Nothing crossed loops: not the guild's work, nor what it set off on Bob (chat, guild tech, quests).
        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.True(snapshot.GetProperty("remote").GetInt64() > 0);
        Assert.Empty(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    [ClientDataFact]
    public async Task AGuildCaravanAcrossTwoMapLoopsIsRunOnTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => { o.Loops.MapLoops = 2; o.SeasonStart = "2026-10-05"; o.PlayBook = 101; });
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        var data = server.Service<Ro3Emu.Server.Data.GameData>();
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        await server.GmAsync("alice", "!lvl 40");
        await server.GmAsync("bob", "!lvl 40");
        var (a, b) = (server.Session(alice), server.Session(bob));
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(b), async () => Assert.True(await scenes.EnterSceneAsync(b, away))));
        await TestServer.NextAsync(bob, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await bob.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !b.SceneLoading, "Bob in the town");
        await alice.SendGameAsync(GuildService.Create, new Romsg.GuildCreateReq
        {
            Name = "Wagons", Icon = new Romsg.GuildHeadIcon { BackgroundType = 100101, IconType = 200101 },
        });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildService.Create, Romsg.GuildCreateResp.Parser)).Result);
        long guild = (await TestServer.NextAsync(alice, GuildService.Full, Romsg.GuildFullInfoNtf.Parser, x => x.Guid > 0)).Guid;
        await alice.SendGameAsync(GuildService.Invite, new Romsg.GuildInviteReq { TarPlayerID = { b.Role!.Id } });
        var invite = await TestServer.NextAsync(bob, GuildService.InviteNtf, Romsg.GuildInviteNtf.Parser);
        await bob.SendGameAsync(GuildService.InviteAck, new Romsg.GuildInviteAckReq { GuildID = guild, Token = invite.Token, Accept = true });
        Assert.Equal(0, (await TestServer.NextAsync(bob, GuildService.InviteAck, Romsg.GuildInviteAckResp.Parser)).Result);
        await server.UntilAsync(() => b.Guild?.GuildId == guild, "Bob's guild view");
        await alice.SendGameAsync(GuildCaravanService.Show, new Romsg.GuildCatShopShowReq());
        var show = await TestServer.NextAsync(alice, GuildCaravanService.Show, Romsg.GuildCatShopShowResp.Parser);
        Assert.Equal(0, show.Result);
        (int Entry, int Count) Cargo(Romsg.DBGuildCatShopSku sku)
        {
            var row = data.Row("GuildTransportConfig", sku.CfgId)!.Value;
            return ((int)Ro3Emu.Server.Data.GameData.Int(row, "_iItem"), (int)Ro3Emu.Server.Data.GameData.Int(row, "_iNum"));
        }
        var (own, help) = (show.SkuData[0], show.SkuData[1]);
        // Four orders loaded before the count starts: asking for help needs a nearly loaded caravan.
        foreach (var sku in show.SkuData.Skip(2).Take(4).Prepend(own))
            await server.GmAsync("alice", $"!item {Cargo(sku).Entry} {Cargo(sku).Count}");
        await server.GmAsync("bob", $"!item {Cargo(help).Entry} {Cargo(help).Count}");
        foreach (var sku in show.SkuData.Skip(2).Take(4))
        {
            await alice.SendGameAsync(GuildCaravanService.Submit, new Romsg.GuildCatShopItemSubmitReq { SkuIndex = sku.Index, DayVersion = show.DayVersion });
            Assert.Equal(0, (await TestServer.NextAsync(alice, GuildCaravanService.Submit, Romsg.GuildCatShopItemSubmitResp.Parser)).Result);
        }
        await server.OnLoopAsync(() => Task.CompletedTask);
        await server.OnLoopAsync(() => shards.Reset());

        // A caravan across two map loops: Alice loads an order and asks for help, Bob on the other loop delivers it
        // (E1.5, Q167). The guild's rows, both bags and both roles are the world's work; the replies reach each on its loop.
        await alice.SendGameAsync(GuildCaravanService.Submit, new Romsg.GuildCatShopItemSubmitReq { SkuIndex = own.Index, DayVersion = show.DayVersion });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildCaravanService.Submit, Romsg.GuildCatShopItemSubmitResp.Parser)).Result);
        await alice.SendGameAsync(GuildCaravanService.WantHelp, new Romsg.GuildCatShopItemWantHelpReq { SkuIndex = help.Index, DayVersion = show.DayVersion });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildCaravanService.WantHelp, Romsg.GuildCatShopItemWantHelpResp.Parser)).Result);
        await bob.SendGameAsync(GuildCaravanService.HelpList, new Romsg.GuildCatShopItemHelpListReq());
        var list = await TestServer.NextAsync(bob, GuildCaravanService.HelpList, Romsg.GuildCatShopItemHelpListResp.Parser);
        await bob.SendGameAsync(GuildCaravanService.HelpOther, new Romsg.GuildCatShopItemHelpOtherReq
        { PlayerID = a.Role!.Id, SkuIndex = help.Index, DayVersion = list.DayVersion });
        Assert.Equal(0, (await TestServer.NextAsync(bob, GuildCaravanService.HelpOther, Romsg.GuildCatShopItemHelpOtherResp.Parser)).Result);
        await TestServer.NextAsync(alice, GuildCaravanService.HelpNotify, Romsg.GuildCatShopHelpNotify.Parser);
        // Alice's loaded caravan departs, her tasks refresh and the next order shows.
        await alice.SendGameAsync(GuildCaravanService.Depart, new Romsg.GuildCatShopDepartReq());
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildCaravanService.Depart, Romsg.GuildCatShopDepartResp.Parser)).Result);
        await alice.SendGameAsync(GuildCaravanService.Show, new Romsg.GuildCatShopShowReq());
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildCaravanService.Show, Romsg.GuildCatShopShowResp.Parser,
            x => x.DayVersion > show.DayVersion)).Result);
        await server.OnLoopAsync(() => Task.CompletedTask);

        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.True(snapshot.GetProperty("remote").GetInt64() > 0);
        Assert.Equal(0, snapshot.GetProperty("underRealm").GetInt64()); // no send hidden under the help notice's Realm
        Assert.Empty(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    [ClientDataFact]
    public async Task ATerritoryRequestFromAMapLoopIsRunOnTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => { o.Loops.MapLoops = 2; o.PlayBook = 101; o.SeasonStart = "2026-05-19"; });
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        await server.GmAsync("alice", "!lvl 99");
        var (a, b) = (server.Session(alice), server.Session(bob));
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(b), async () => Assert.True(await scenes.EnterSceneAsync(b, away))));
        await TestServer.NextAsync(bob, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await bob.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !b.SceneLoading, "Bob in the town");
        await alice.SendGameAsync(GuildService.Create, new Romsg.GuildCreateReq
        {
            Name = "Banners", Icon = new Romsg.GuildHeadIcon { BackgroundType = 100101, IconType = 200101 },
        });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GuildService.Create, Romsg.GuildCreateResp.Parser)).Result);
        await server.OnLoopAsync(() => shards.Reset());

        // Territory requests from both map loops: the season, its guilds and their rows are the world's (E1.5, Q167).
        foreach (var bot in new[] { alice, bob })
        {
            await bot.SendGameAsync(TerritoryWarsService.MapQuery, new Romsg.TerritoryWarsGetMapDataReq());
            await TestServer.NextAsync(bot, TerritoryWarsService.MapQuery, Romsg.TerritoryWarsGetMapDataResp.Parser);
            await bot.SendGameAsync(TerritoryWarsService.AuctionQuery, new Romsg.TerritoryAuctionQueryReq());
            await TestServer.NextAsync(bot, TerritoryWarsService.RankNotify, Romsg.TerritoryAuctionRankDataNtf.Parser);
            // The member's own camp and minimap are its loop's, under the territories' keys held by the world's loop.
            await bot.SendGameAsync(TerritoryWarsService.Camp, new Romsg.PvpSetRoleCampReq { Type = (Romsg.EPvpRoleCampNum)1 });
            await TestServer.NextAsync(bot, TerritoryWarsService.Camp, Romsg.PvpSetRoleCampResp.Parser);
            await bot.SendGameAsync(TerritoryWarsService.Minimap, new Romsg.TerritoryWarsMapOpenMinimapStatus { IsOpen = true });
        }
        await server.OnLoopAsync(() => Task.CompletedTask);

        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.True(snapshot.GetProperty("remote").GetInt64() > 0);
        Assert.Equal(0, snapshot.GetProperty("underRealm").GetInt64());
        Assert.Empty(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    [ClientDataFact]
    public async Task AnAuctionBidFromTwoMapLoopsIsRunOnTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        var (a, b) = (server.Session(alice), server.Session(bob));
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(b), async () => Assert.True(await scenes.EnterSceneAsync(b, away))));
        await TestServer.NextAsync(bob, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await bob.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !b.SceneLoading, "Bob in the town");
        foreach (var bot in new[] { alice, bob }) await server.GmAsync(bot, "!zeny 10000");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Ro3Emu.Server.Accounts.AuctionStore.Item Lot(string key, long end) => new()
        {
            SourceKey = key, Type = Romsg.AuctionType.Dungeon, SrcType = 5001, RunId = 999,
            Entry = 1200000, State = Romsg.AuctionState.Bidding, Start = now - 10, End = end, Price = 500, Raise = 100,
            FixedPrice = 2000, MaxPrice = 2000, Currency = 1, Eligible = [a.Role!.Id, b.Role!.Id],
        };
        var (row, fixedLot, ending) = (Lot("test:loops", now + 600), Lot("test:fixed", now + 600), Lot("test:ending", now + 4));
        var accounts = server.Service<Ro3Emu.Server.Accounts.AccountStore>();
        var lots = server.Service<Ro3Emu.Server.Accounts.AuctionStore>();
        var plan = accounts.NewTransaction();
        foreach (var lot in new[] { row, fixedLot, ending }) lots.EnlistSave(lot, plan);
        plan.Commit(accounts, "test/auction-seed");
        await server.OnLoopAsync(() => shards.Reset());

        // The lot and its bidders' escrow are the world's (E1.5, Q167); each bidder's bag is paid on its own loop.
        int price = 1000;
        foreach (var bot in new[] { alice, bob, alice })
        {
            await bot.SendGameAsync(AuctionService.Self, new Romsg.QuerySelfAuctionReq { AuctionType = Romsg.AuctionType.Dungeon });
            await TestServer.NextAsync(bot, AuctionService.Self, Romsg.QuerySelfAuctionRes.Parser);
            await bot.SendGameAsync(AuctionService.Bid, new Romsg.BiddingAuctionReq { AuctionId = row.Id, Price = price, OpType = Romsg.BiddingType.Auto });
            Assert.Equal(0, (await TestServer.NextAsync(bot, AuctionService.Bid, Romsg.BiddingAuctionRes.Parser)).Result);
            price += 200;
        }
        // A fixed buy settles in the bid; a lot both joined ends under the world's sweep.
        await bob.SendGameAsync(AuctionService.Bid, new Romsg.BiddingAuctionReq { AuctionId = fixedLot.Id, Price = 2000, OpType = Romsg.BiddingType.Fixed });
        Assert.Equal(0, (await TestServer.NextAsync(bob, AuctionService.Bid, Romsg.BiddingAuctionRes.Parser)).Result);
        foreach (var (bot, bid) in new[] { (alice, 600), (bob, 800) })
        {
            await bot.SendGameAsync(AuctionService.Bid, new Romsg.BiddingAuctionReq { AuctionId = ending.Id, Price = bid, OpType = Romsg.BiddingType.Auto });
            Assert.Equal(0, (await TestServer.NextAsync(bot, AuctionService.Bid, Romsg.BiddingAuctionRes.Parser)).Result);
        }
        await server.UntilAsync(() => lots.Get(ending.Id)?.State == Romsg.AuctionState.Settled, "the ending lot settled", TimeSpan.FromSeconds(20));
        await server.OnLoopAsync(() => Task.CompletedTask);

        Assert.Equal(a.Role!.Id, lots.Get(row.Id)!.Owner);
        Assert.Equal(Romsg.AuctionState.Settled, lots.Get(fixedLot.Id)!.State);
        Assert.Equal(b.Role!.Id, lots.Get(ending.Id)!.Winner);
        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.True(snapshot.GetProperty("remote").GetInt64() > 0);
        Assert.Equal(0, snapshot.GetProperty("underRealm").GetInt64());
        Assert.Empty(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    [ClientDataFact]
    public async Task AnAdventureGroupApplicationFromTwoMapLoopsIsRunOnTheWorldsLoop()
    {
        // Function 1000000 (the group) is base level 9999 in the export: OpenContent opens it.
        await using var server = await TestServer.StartClientAsync(o =>
        { o.Loops.MapLoops = 2; o.SeasonStart = "2026-10-05"; o.PlayBook = 101; o.OpenContent.Enabled = true; });
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        foreach (var bot in new[] { alice, bob }) await server.GmAsync(bot, "!lvl 40");
        var (a, b) = (server.Session(alice), server.Session(bob));
        await server.UntilAsync(() => a.Progress!.Level >= 40 && b.Progress!.Level >= 40, "level 40");
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(b), async () => Assert.True(await scenes.EnterSceneAsync(b, away))));
        await TestServer.NextAsync(bob, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await bob.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !b.SceneLoading, "Bob in the town");
        await server.GmAsync(alice, "!advguild create Bravo");
        var created = await TestServer.NextAsync(alice, AdventureGroupService.FullData, Romsg.AdventureGroupDataNotify.Parser,
            n => n.Data?.Data?.Name == "Bravo");
        long group = created.Data.Uuid;
        await server.GmAsync(bob, "!item 1200900 1"); // [118,101]: unlocks the group's card background 101
        await server.UntilAsync(() => b.Items.Any(i => i.Entry == 1200900), "the card item");
        await server.OnLoopAsync(() => shards.Reset());

        // The group and its members' rows are the world's (E1.5, Q167): Bob applies from his loop, Alice admits him.
        async Task<Romsg.NormalAdventureGroupOpeRes> Ope(Ro3Emu.Bot.BotClient bot, Romsg.OpeType op, Romsg.NormalOpeData data)
        {
            await bot.SendGameAsync(AdventureGroupService.NormalOpe, new Romsg.NormalAdventureGroupOpeReq { Tp = op, Opedata = data });
            return await TestServer.NextAsync(bot, AdventureGroupService.NormalOpe, Romsg.NormalAdventureGroupOpeRes.Parser);
        }
        Assert.Equal(0, (await Ope(bob, Romsg.OpeType.OpeApply, new Romsg.NormalOpeData { AdventureId = group })).Result);
        Assert.Equal(0, (await Ope(alice, Romsg.OpeType.OpeAgreeApply, new Romsg.NormalOpeData { InvitedPlayerId = b.Role!.Id, IsAgree = true })).Result);
        await TestServer.NextAsync(bob, AdventureGroupService.FullData, Romsg.AdventureGroupDataNotify.Parser,
            n => n.Data?.Uuid == group && n.Data.MemberData.Count == 2);
        // A member's item whose action is the group's: the world's loop holds the group, his loop spends the item.
        await bob.SendGameAsync(CharacterService.ItemUse, new Romsg.ItemUseReq { ItemGuid = b.Items.First(i => i.Entry == 1200900).Guid, ItemCount = 1 });
        Assert.Equal(0, (await TestServer.NextAsync(bob, CharacterService.ItemUse, Romsg.ItemUseResp.Parser)).Result);
        await server.UntilAsync(() => server.Service<Ro3Emu.Server.Accounts.AdventureGroupStore>().Get(group)?.AvailableBackgrounds.Contains(101) == true, "background 101");
        // His level reward is paid into his bag, then he leaves: his own rows and views, on his loop.
        long coins = b.Progress!.Currency.GetValueOrDefault(2);
        Assert.Equal(0, (await Ope(bob, Romsg.OpeType.OpeTakenLevelUpReward, new Romsg.NormalOpeData { LevelReward = 1 })).Result);
        await server.UntilAsync(() => b.Progress.Currency.GetValueOrDefault(2) > coins, "the level reward");
        Assert.Equal(0, (await Ope(bob, Romsg.OpeType.OpeLeave, new Romsg.NormalOpeData { AdventureId = group })).Result);
        await server.OnLoopAsync(() => Task.CompletedTask);

        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.True(snapshot.GetProperty("remote").GetInt64() > 0);
        Assert.Equal(0, snapshot.GetProperty("underRealm").GetInt64());
        Assert.Empty(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    [ClientDataFact]
    public async Task AMarketPurchaseAcrossTwoMapLoopsIsRunOnTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        var market = server.Service<MarketStore>();
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        var (a, b) = (server.Session(alice), server.Session(bob));
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(b), async () => Assert.True(await scenes.EnterSceneAsync(b, away))));
        await TestServer.NextAsync(bob, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await bob.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !b.SceneLoading, "Bob in the town");
        long aliceId = a.Role!.Id, bobId = b.Role!.Id;
        long aliceBefore = a.Progress!.Currency.GetValueOrDefault(1), bobBefore = b.Progress!.Currency.GetValueOrDefault(1);
        await server.OnLoopAsync(() => shards.Reset());

        // Bob, on the other map loop, pays Alice and she gets an item: two purses and a bag change in one market
        // transaction (E1.5). Her bag sync and item hooks are hers: captured on her loop under the keys.
        using var aliceBag = alice.Inbox.Expect(e => e.IsGame(CharacterService.ItemsSync)
            && Romsg.DBItemsInfoIncrement.Parser.ParseFrom(e.Body).ToString().Contains("1000000", StringComparison.Ordinal));
        int code = await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(b), () => market.RunAsync(b, tx =>
        {
            tx.Economy.Source(new(Ro3Emu.Server.Economy.EconomyAssetKind.Item, 1000000), 1, Ro3Emu.Server.Economy.EconomyReason.GmGrant);
            tx.Role(bobId).Currency[1] = tx.Role(bobId).Currency.GetValueOrDefault(1) - 10;
            tx.Role(aliceId).Currency[1] = tx.Role(aliceId).Currency.GetValueOrDefault(1) + 10;
            tx.Role(aliceId).Items.Add(new Ro3Emu.Server.Accounts.InvItem { Entry = 1000000, Stack = 1, Pack = 1 });
            return 0;
        })));
        Assert.Equal(0, code);
        await aliceBag.WaitAsync(TimeSpan.FromSeconds(10));
        await server.OnLoopAsync(() => Task.CompletedTask);
        Assert.Equal(bobBefore - 10, b.Progress!.Currency.GetValueOrDefault(1));
        Assert.Equal(aliceBefore + 10, a.Progress!.Currency.GetValueOrDefault(1));
        // The participants' rows are the world's remote work; their bag syncs and hooks ran on their own loops.
        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.True(snapshot.GetProperty("remote").GetInt64() > 0);
        Assert.Empty(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    [ClientDataFact]
    public async Task AGenreRecommendationAcrossTwoMapLoopsIsRunOnTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        var scenes = server.Service<SceneService>();
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        await server.GmAsync("alice", "!lvl 40");
        await server.GmAsync("bob", "!lvl 40");
        var (a, b) = (server.Session(alice), server.Session(bob));
        long away = await server.OnLoopAsync(() => Task.FromResult(OtherLoopsMap(shards, a.SceneEntry)));
        await server.OnLoopAsync(() => shards.RunAsync(shards.ShardOf(b), async () => Assert.True(await scenes.EnterSceneAsync(b, away))));
        await TestServer.NextAsync(bob, MsgId.SwitchSceneLine, Romsg.SwitchSceneLineResp.Parser, r => r.SceneEntry == away);
        await bob.SendGameAsync(MsgId.SceneLoaded, new Romsg.SceneLoadedReq { SceneId = away });
        await server.UntilAsync(() => !b.SceneLoading, "Bob in the town");
        await server.OnLoopAsync(() => shards.Reset());

        // Bob asks for a recommendation code; Alice, on the other map loop, answers it and sends a plan; Bob applies it.
        await bob.SendGameAsync(GenreService.Code, new Romsg.GenreSeekerCodeReq());
        string code = (await TestServer.NextAsync(bob, GenreService.Code, Romsg.GenreSeekerCodeResp.Parser)).Code;
        await alice.SendGameAsync(GenreService.RespondCode, new Romsg.GenreResponseCodeReq { Code = code });
        var response = await TestServer.NextAsync(alice, GenreService.RespondCode, Romsg.GenreResponseCodeResp.Parser);
        Assert.Equal(0, response.Result);
        var totem = new Romsg.TotemPlan();
        for (int slot = 1; slot <= 3; slot++) totem.SetUpTotem[slot] = 0;
        await alice.SendGameAsync(GenreService.SaveRec, new Romsg.GenreResponserSaveReq
        {
            SeekUserId = response.SeekUserId, ResponseId = response.ResponseId,
            Plan = new Romsg.GenrePlanConcrete { EquipPlan = new Romsg.DBEquipPlan(), TotemPlan = totem },
        });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GenreService.SaveRec, Romsg.GenreResponserSaveResp.Parser)).Result);
        await alice.SendGameAsync(GenreService.SendPlan, new Romsg.GenreResponserSendPlanReq { SeekUserId = response.SeekUserId, ResponseId = response.ResponseId });
        Assert.Equal(0, (await TestServer.NextAsync(alice, GenreService.SendPlan, Romsg.GenreResponserSendPlanResp.Parser)).Result);
        await bob.SendGameAsync(GenreService.ApplyRec, new Romsg.GenreSeekerApplyPlanReq
        {
            PlanId = 1, ResponseId = response.ResponseId, ResponseUserId = a.Role!.Id, SystemType = { [3] = 1, [5] = 0 },
        });
        Assert.Equal(0, (await TestServer.NextAsync(bob, GenreService.ApplyRec, Romsg.GenreSeekerApplyPlanResp.Parser)).Result);
        await server.OnLoopAsync(() => Task.CompletedTask);

        // The code registry and the pair of records were the world's (remote); applying the plan stayed Bob's.
        var snapshot = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000));
        Assert.True(snapshot.GetProperty("remote").GetInt64() > 0);
        Assert.Empty(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"));
    }

    private static long OtherLoopsMap(LoopShards shards, long scene)
    {
        foreach (long candidate in (long[])[10100, 10200, 10300, 10400, 10500, 10600, 10700])
            if (candidate != scene && shards.ShardOf(candidate) != shards.ShardOf(scene)) return candidate;
        throw new InvalidOperationException("No town on another loop.");
    }

    [Fact]
    public async Task AHeartbeatQueuesTheRealmsGuildMaintenanceOnTheWorldsLoop()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.Loops.MapLoops = 2, TestServer.CreateFakeClock());
        await using var alice = await server.InWorldAsync("Alice");
        var shards = server.Service<LoopShards>();
        int map = await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(server.Session(alice))));
        Assert.NotEqual(LoopShards.World, map);
        await server.OnLoopAsync(() => shards.Reset());

        // A heartbeat's step on Alice's map loop starts the maintenance (every guild, the catalog, the market); the
        // first heartbeat of a host always does.
        var guilds = server.Service<GuildService>();
        await server.OnLoopAsync(() => shards.RunAsync(map, guilds.ReconcileOnHeartbeatAsync));
        await server.OnLoopAsync(() => Task.CompletedTask); // the maintenance was queued before this

        var origins = Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("guild reconcile", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LegacyWorkQueuedOnAMapLoopRunsUnderTheRealmOnTheWorlds()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.Loops.MapLoops = 2, TestServer.CreateFakeClock());
        await using var alice = await server.InWorldAsync("Alice");
        var shards = server.Service<LoopShards>();
        int map = await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(server.Session(alice))));
        Assert.NotEqual(LoopShards.World, map);
        await server.OnLoopAsync(() => shards.Reset());

        // A map's work queues each legacy helper; each runs on the world's loop, the only one that may hold Realm.
        var ran = new[] { NewDone(), NewDone(), NewDone() };
        Task Probe(TaskCompletionSource done)
        {
            Assert.Equal(LoopShards.World, shards.Current);
            shards.TouchWorld("legacy probe");
            done.SetResult();
            return Task.CompletedTask;
        }
        await server.OnLoopAsync(() => shards.RunAsync(map, () =>
        {
            server.Loop.PostLegacy(() => Probe(ran[0]), "post probe");
            server.Loop.ScheduleLegacy(TimeSpan.Zero, () => Probe(ran[1]), "schedule probe");
            server.Loop.TrackLegacyDetached("detached probe", () => Probe(ran[2]));
            Assert.Equal(map, shards.Current); // the detached start does not leak the world's loop to its caller
            return Task.CompletedTask;
        }));
        await server.AdvanceAsync(TimeSpan.FromSeconds(1));
        await Task.WhenAll(ran.Select(r => r.Task)).WaitAsync(TimeSpan.FromSeconds(10));

        var snapshot = Snapshot(shards);
        Assert.DoesNotContain(snapshot.GetProperty("byOrigin").EnumerateObject(), o => o.Name.Contains("probe", StringComparison.Ordinal));
        static TaskCompletionSource NewDone() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [ClientDataFact]
    public async Task ARealmRouteRunsOnTheWorldsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        await using var alice = await server.InWorldAsync("Alice");
        Assert.NotEqual(LoopShards.World, await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(server.Session(alice)))));
        await server.OnLoopAsync(() => shards.Reset());
        // 1009 is in the client's table without a route, so it is still admitted under Realm (dispatcher-admission.txt):
        // it arrives on Alice's map loop and runs on the world's. The activity list after it marks it handled.
        await alice.SendGameBytesAsync(1009, []);
        await alice.SendGameAsync(NewActivityService.GetList, new Romsg.GetActivityListReq());
        await TestServer.NextAsync(alice, NewActivityService.GetList, Romsg.GetActivityListResp.Parser);

        var origins = Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.StartsWith("reserve-world M->W", StringComparison.Ordinal));
    }

    [ClientDataFact]
    public async Task ARoomsUnitsAreSpawnedAndRemovedOnItsMapsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        var instances = server.Service<InstanceService>();
        await using var alice = await server.InWorldAsync("Alice");
        var room = await server.OnLoopAsync(() => Task.FromResult(instances.Create(3120401, [server.Session(alice)])));
        await server.OnLoopAsync(() => shards.Reset());

        // The world's work (an event, a settlement) spawns into and clears a room: the units are the room map's state, so
        // their adds and removals run on its loop (stage E1.3, Q167).
        var point = server.Service<SceneService>().BornPoint(3120401)!.Value;
        var boss = await server.OnLoopAsync(() => instances.SpawnAsync(room, 4300001, point));
        Assert.NotNull(boss);
        await server.OnLoopAsync(() => instances.ClearMonstersAsync(room));

        var origins = Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("InstanceService", StringComparison.Ordinal) || o.Contains("room ", StringComparison.Ordinal));
    }

    [ClientDataFact]
    public async Task AReplacedConnectionsHandoverTouchesItsRoleOnTheLoopItBeganOn()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2);
        var shards = server.Service<LoopShards>();
        await using var first = await server.InWorldAsync("Alice");
        Assert.NotEqual(LoopShards.World, await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(server.Session(first)))));
        int? detachedOn = null;
        server.Service<RoleHandover>().PhaseForTest = (phase, _) => { if (phase == "Detached") detachedOn = shards.Current; };
        await server.OnLoopAsync(() => shards.Reset());
        // A second login replaces the first connection: the registry drops the old session from the role index before
        // its handover finishes on the map's loop, and the handover's own role writes still belong to that loop.
        await using var second = await server.InWorldAsync("Alice", create: false);

        Assert.NotNull(detachedOn); // the handover ran (on its map's loop)
        Assert.NotEqual(LoopShards.World, detachedOn);
        var origins = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000)).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("handover", StringComparison.OrdinalIgnoreCase) || o.Contains("RoleHandover", StringComparison.Ordinal));
    }

    [ClientDataFact]
    public async Task ARoomCorpseLeavesOnItsMapsLoop()
    {
        await using var server = await TestServer.StartClientAsync(o => o.Loops.MapLoops = 2, TestServer.CreateFakeClock());
        var shards = server.Service<LoopShards>();
        var instances = server.Service<InstanceService>();
        await using var alice = await server.InWorldAsync("Alice");
        var room = await server.OnLoopAsync(() => Task.FromResult(instances.Create(3120401, [server.Session(alice)])));
        var point = server.Service<SceneService>().BornPoint(3120401)!.Value;
        var boss = await server.OnLoopAsync(() => instances.SpawnAsync(room, 4300001, point));
        Assert.NotNull(boss);
        int map = await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(room.WorldScene)));
        int? removedOn = null;
        server.Service<World>().UnitRemoved.Add(unit =>
        {
            if (unit.Uid == boss!.Uid) removedOn = shards.Current;
            return Task.CompletedTask;
        });
        await server.OnLoopAsync(() => shards.Reset());

        // A room monster dies on its map's loop; its corpse timer removes it there too, without the realm (Q167 4b).
        await server.OnLoopAsync(() => shards.RunAsync(map, () => server.Service<MonsterService>().KillAsync(boss!)));
        Assert.False(boss!.Removed); // the corpse stays until its timer
        await server.AdvanceAsync(TimeSpan.FromMilliseconds(boss!.Template.BodyRemainMs + 1000));

        Assert.DoesNotContain(server.Service<World>().UnitsIn(room.WorldScene), u => u.Uid == boss.Uid);
        Assert.Equal(map, removedOn);
        var origins = JsonSerializer.SerializeToElement(shards.Snapshot(top: 1000)).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.Contains("KillAsync", StringComparison.Ordinal) || o.Contains("corpse", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkUnderTheRealmKeyTouchesAnyLoopWithoutAViolation()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.Loops.MapLoops = 2, TestServer.CreateFakeClock());
        await using var alice = await server.InWorldAsync("Alice");
        var shards = server.Service<LoopShards>();
        var a = server.Session(alice);
        Assert.NotEqual(LoopShards.World, await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(a))));
        await server.OnLoopAsync(() => shards.Reset());

        // The same message to Alice from the world's loop: a legacy timer holds Realm (every map loop stops for it after
        // the split), a runtime post does not.
        var legacy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await server.OnLoopAsync(() =>
        {
            server.Loop.PostLegacy(async () => { await a.SendGameAsync(MsgId.SelfInfoEndFrameNotify, new Romsg.SelfInfoEndFrameNotify()); legacy.SetResult(); }, "realm probe");
            server.Loop.PostRuntime(async () => { await a.SendGameAsync(MsgId.SelfInfoEndFrameNotify, new Romsg.SelfInfoEndFrameNotify()); runtime.SetResult(); }, "runtime probe");
            return Task.CompletedTask;
        });
        await Task.WhenAll(legacy.Task, runtime.Task).WaitAsync(TimeSpan.FromSeconds(10));

        var snapshot = Snapshot(shards);
        Assert.Equal(1, snapshot.GetProperty("underRealm").GetInt64());
        var origins = snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.Contains(origins, o => o.Contains("send W->M runtime/runtime probe", StringComparison.Ordinal));
        Assert.DoesNotContain(origins, o => o.Contains("realm probe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASessionOnlyFanOutReachesEachRoleOnItsOwnLoop()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.Loops.MapLoops = 2, TestServer.CreateFakeClock());
        await using var alice = await server.InWorldAsync("Alice");
        var shards = server.Service<LoopShards>();
        var a = server.Session(alice);
        int map = await server.OnLoopAsync(() => Task.FromResult(shards.ShardOf(a)));
        Assert.NotEqual(LoopShards.World, map);
        await server.OnLoopAsync(() => shards.Reset());

        // A realm pass on the world's loop: the session-only step runs on Alice's map loop, the plain one where it began.
        int fannedOn = -1, plainOn = -1;
        await server.OnLoopAsync(() => shards.RunAsync(LoopShards.World, async () =>
        {
            await RoleFanout.EachOnSessionAsync([a], s => { fannedOn = shards.Current; return s.SendGameAsync(MsgId.SelfInfoEndFrameNotify, new Romsg.SelfInfoEndFrameNotify()); });
            await RoleFanout.EachAsync([a], _ => { plainOn = shards.Current; return Task.CompletedTask; });
            Assert.Equal(LoopShards.World, shards.Current);
        }));
        Assert.Equal(map, fannedOn);
        Assert.Equal(LoopShards.World, plainOn);
        Assert.True(Snapshot(shards).GetProperty("touches").GetInt64() > 0); // the message was counted
        var origins = Snapshot(shards).GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.StartsWith("send W->M", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OffByDefaultOnARunningServer()
    {
        await using var server = await TestServer.StartSyntheticAsync();
        await using var alice = await server.InWorldAsync("Alice");
        Assert.Null(server.Session(alice).Shards);
        Assert.Null(server.Loop.Shards);
        using var http = Operator.Client(server.Http);
        var snapshot = await http.GetFromJsonAsync<JsonElement>("/ro3emu/metrics/shards");
        Assert.False(snapshot.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, snapshot.GetProperty("touches").GetInt64());
    }
}
