using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class SurvivorBattleTests
{
    /// <summary>The match's tick, its key and its stage change all belong to the room's map loop (Q167 E1.3 and item 6).</summary>
    [ClientDataFact]
    public async Task TheMatchTickRunsOnTheRoomsMapLoop()
    {
        await HostAsync(2, 1, mapLoops: 2);
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        var stage0 = await StartAsync(alice, bob);
        var shards = Service<LoopShards>();
        await OnLoop(() =>
        {
            Assert.NotEqual(LoopShards.World, shards.ShardOf(Session(alice)));
            shards.Reset();
            return Task.CompletedTask;
        });
        // The world's ticker posts each match's tick; every participant is in the room, so it runs on the room's map
        // loop (stage E1.3, Q167) and its stage change reaches both players from there.
        await NextStageAsync([alice, bob], stage0);

        string snapshot = "";
        await OnLoop(() => { snapshot = System.Text.Json.JsonSerializer.Serialize(shards.Snapshot()); return Task.CompletedTask; });
        var origins = System.Text.Json.JsonDocument.Parse(snapshot).RootElement.GetProperty("byOrigin").EnumerateObject()
            .Select(o => $"{o.Name}={o.Value}").ToList();
        // The match's own key (Entity timed_match) belongs to the room's map (Q167 item 6), so the tick touches nothing
        // of another loop.
        Assert.Empty(origins);
    }

    /// <summary>
    /// A match's start touches each player's own state (its battle slot, faction) on that player's loop, whichever
    /// player readied last and wherever the room opened (stage E1.4).
    /// </summary>
    [ClientDataFact]
    public async Task TheMatchStartTouchesEachPlayerOnItsOwnLoop()
    {
        await HostAsync(2, 1, mapLoops: 2);
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        var players = new[] { alice, bob };
        var shards = Service<LoopShards>();
        await OnLoop(() => { shards.Reset(); return Task.CompletedTask; });

        await StartAsync(players);
        await OnLoop(() => Task.CompletedTask);

        string snapshot = "";
        await OnLoop(() => { snapshot = System.Text.Json.JsonSerializer.Serialize(shards.Snapshot(top: 1000)); return Task.CompletedTask; });
        // Only the start's own touches: the login's tail (activity reconciliation) may still land in the window, and the
        // matchmaking queue is the world's until its commands move there (next step).
        var origins = System.Text.Json.JsonDocument.Parse(snapshot).RootElement.GetProperty("byOrigin").EnumerateObject()
            .Where(o => o.Name.EndsWith(" timed battle ready", StringComparison.Ordinal)).Select(o => $"{o.Name}={o.Value}").ToList();
        Assert.Empty(origins);
    }

    /// <summary>
    /// The matchmaking queue is the world's (stage E1.5): a start, a cancel and a ready check from players on map loops
    /// are the queue's requests on the world's loop, and none of them reserves the queue or another player from a map.
    /// </summary>
    [ClientDataFact]
    public async Task MatchmakingCommandsFromMapLoopsAreTheQueuesRequests()
    {
        await HostAsync(2, 1, mapLoops: 2);
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        var shards = Service<LoopShards>();
        await OnLoop(() => { shards.Reset(); return Task.CompletedTask; });

        await alice.SendGameAsync(TimedBattleService.StartMatch, new StartMatchReq { MatchEntryId = 2 });
        Assert.Equal(0, (await Next(alice, TimedBattleService.StartMatch, StartMatchResp.Parser)).Result);
        await alice.SendGameAsync(TimedBattleService.CancelMatch, new CancelMatchReq { MatchEntryId = 2 });
        Assert.Equal(0, (await Next(alice, TimedBattleService.CancelMatch, CancelMatchResp.Parser)).Result);
        await StartAsync(alice, bob);

        string snapshot = "";
        await OnLoop(() => { snapshot = System.Text.Json.JsonSerializer.Serialize(shards.Snapshot(top: 1000)); return Task.CompletedTask; });
        var root = System.Text.Json.JsonDocument.Parse(snapshot).RootElement;
        Assert.Equal(2, root.GetProperty("mapLoops").GetInt32());
        var origins = root.GetProperty("byOrigin").EnumerateObject()
            .Where(o => o.Name.Contains(" timed battle ", StringComparison.Ordinal) || o.Name.EndsWith("/economic request", StringComparison.Ordinal))
            .Select(o => $"{o.Name}={o.Value}").ToList();
        Assert.Empty(origins);
    }

    /// <summary>
    /// The queue's clock is the world's too (stage E1.5): the queue's expiry check and a lapsed ready check reserve their
    /// players as the queue's requests on the world's loop, not as stray reservations of players on map loops.
    /// </summary>
    [ClientDataFact]
    public async Task TheQueuesClockReservesItsPlayersAsTheQueuesRequests()
    {
        await HostAsync(2, 1, mapLoops: 2);
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        await alice.SendGameAsync(TimedBattleService.StartMatch, new StartMatchReq { MatchEntryId = 2 });
        Assert.Equal(0, (await Next(alice, TimedBattleService.StartMatch, StartMatchResp.Parser)).Result);
        var shards = Service<LoopShards>();
        await OnLoop(() => { shards.Reset(); return Task.CompletedTask; });
        async Task<long> RemoteAsync()
        {
            long remote = 0;
            await OnLoop(() =>
            {
                remote = System.Text.Json.JsonSerializer.SerializeToElement(shards.Snapshot()).GetProperty("remote").GetInt64();
                return Task.CompletedTask;
            });
            return remote;
        }

        // Alice waits alone: the second's expiry check reserves her as the queue's.
        long before = await RemoteAsync();
        await Tick(_clock.GetUtcNow().ToUnixTimeSeconds() + 1);
        await OnLoop(() => Task.CompletedTask);
        await OnLoop(() => Task.CompletedTask);
        Assert.True(await RemoteAsync() - before >= 1);
        // Bob completes the match; nobody confirms and the ready check lapses.
        await bob.SendGameAsync(TimedBattleService.StartMatch, new StartMatchReq { MatchEntryId = 2 });
        Assert.Equal(0, (await Next(bob, TimedBattleService.StartMatch, StartMatchResp.Parser)).Result);
        foreach (var player in new[] { alice, bob })
            await Next(player, TimedBattleService.ReadyNotify, MatchReadyNotify.Parser);
        before = await RemoteAsync();
        await Tick(_clock.GetUtcNow().ToUnixTimeSeconds() + 31);
        foreach (var player in new[] { alice, bob })
            Assert.Equal(Id(alice), (await Next(player, DungeonMatchService.FailNotify, FailMatchNtf.Parser)).FailPlayer);
        Assert.True(await RemoteAsync() - before >= 2); // both participants, as the queue's

        string snapshot = "";
        await OnLoop(() => { snapshot = System.Text.Json.JsonSerializer.Serialize(shards.Snapshot(top: 1000)); return Task.CompletedTask; });
        var root = System.Text.Json.JsonDocument.Parse(snapshot).RootElement;
        Assert.Equal(2, root.GetProperty("mapLoops").GetInt32());
        var origins = root.GetProperty("byOrigin").EnumerateObject()
            .Where(o => o.Name.Contains("timed match", StringComparison.Ordinal) || o.Name.Contains("runtime/Tick", StringComparison.Ordinal))
            .Select(o => $"{o.Name}={o.Value}").ToList();
        Assert.Empty(origins);
    }

    /// <summary>
    /// A role leaving on a map's loop leaves the queue and a ready check by the queue's request on the world's loop
    /// (stage E1.5): its handover reserves neither the queue nor a preparing match from the map.
    /// </summary>
    [ClientDataFact]
    public async Task ARoleLeavingOnAMapLeavesTheQueueByTheQueuesRequest()
    {
        await HostAsync(2, 1, mapLoops: 2);
        var shards = Service<LoopShards>();
        var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        await using var carol = await InWorld("Carol");
        await alice.SendGameAsync(TimedBattleService.StartMatch, new StartMatchReq { MatchEntryId = 2 });
        Assert.Equal(0, (await Next(alice, TimedBattleService.StartMatch, StartMatchResp.Parser)).Result);
        var queued = Session(alice);
        await OnLoop(() => { Assert.NotEqual(LoopShards.World, shards.ShardOf(queued)); shards.Reset(); return Task.CompletedTask; });

        // Alice waits alone and disconnects: the queue's request takes her out.
        await alice.DisposeAsync();
        await UntilOnLoopAsync(() => !Battles.IsMatching(queued) && queued.Role == null);

        // Bob and Carol meet in a ready check; Bob disconnects: Carol's search ends.
        foreach (var player in new[] { bob, carol })
        {
            await player.SendGameAsync(TimedBattleService.StartMatch, new StartMatchReq { MatchEntryId = 2 });
            Assert.Equal(0, (await Next(player, TimedBattleService.StartMatch, StartMatchResp.Parser)).Result);
        }
        await Next(carol, TimedBattleService.ReadyNotify, MatchReadyNotify.Parser);
        var preparing = Session(bob);
        await bob.DisposeAsync();
        Assert.Equal(2, (await Next(carol, TimedBattleService.CancelMatchNotify, CancelMatchNotify.Parser)).MatchEntryId);
        await UntilOnLoopAsync(() => !Battles.IsMatching(preparing) && !Battles.IsMatching(Session(carol)));

        string snapshot = "";
        await OnLoop(() => { snapshot = System.Text.Json.JsonSerializer.Serialize(shards.Snapshot(top: 1000)); return Task.CompletedTask; });
        var root = System.Text.Json.JsonDocument.Parse(snapshot).RootElement;
        Assert.Equal(2, root.GetProperty("mapLoops").GetInt32());
        var origins = root.GetProperty("byOrigin").EnumerateObject()
            .Where(o => o.Name.StartsWith("reserve-", StringComparison.Ordinal) && (o.Name.Contains("handover", StringComparison.OrdinalIgnoreCase)
                || o.Name.Contains("timed battle", StringComparison.Ordinal) || o.Name.Contains("timed match", StringComparison.Ordinal)))
            .Select(o => $"{o.Name}={o.Value}").ToList();
        Assert.Empty(origins);
    }

    /// <summary>Polls <paramref name="check"/> on the loop until it holds.</summary>
    private async Task UntilOnLoopAsync(Func<bool> check)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            bool holds = false;
            await OnLoop(() => { holds = check(); return Task.CompletedTask; });
            if (holds) return;
            if (DateTime.UtcNow > end) throw new TimeoutException("condition never held");
            await Task.Yield();
        }
    }

    /// <summary>
    /// The end of a match runs on the room's map loop like the match's other work (Q167 item 6), and what it does to a
    /// player that already left the room (its battle slot, faction, stats) runs on that player's new loop (stage E1.4).
    /// The settlement's obligation rows are each one role's: reserved and written on that role's loop.
    /// </summary>
    [ClientDataFact]
    public async Task TheMatchEndRunsOnTheRoomsMapLoop()
    {
        await HostAsync(2, 1, mapLoops: 2);
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        var players = new[] { alice, bob };
        var battle = await BattleAsync(players, await StartAsync(players));
        await PastFreeReviveAsync(players, battle);
        var shards = Service<LoopShards>();
        await OnLoop(() => { shards.Reset(); return Task.CompletedTask; });

        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Battles.SettlementCompletedForTest = () => settled.TrySetResult();
        await bob.SendGameAsync(TimedBattleService.ForceDead, new ChickenPlayerForceDeadReq());
        Assert.Equal(0, (await Next(bob, TimedBattleService.ForceDead, ChickenPlayerForceDeadResp.Parser)).Result);
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await OnLoop(() => Task.CompletedTask);

        string snapshot = "";
        await OnLoop(() => { snapshot = System.Text.Json.JsonSerializer.Serialize(shards.Snapshot(top: 1000)); return Task.CompletedTask; });
        var origins = System.Text.Json.JsonDocument.Parse(snapshot).RootElement.GetProperty("byOrigin").EnumerateObject()
            .Select(o => $"{o.Name}={o.Value}").ToList();
        Assert.Empty(origins);
    }

    /// <summary>
    /// 30012 to the main city is allowed from any map (SceneService.TravelAllowed), so a player can leave a running
    /// match with it. Leaving runs the match's own leave, which reserves the match and every participant: the
    /// teleport must take those keys instead of failing inside the sender's role scope and dropping the player.
    /// </summary>
    [ClientDataFact]
    public async Task TeleportingToTheCityOutOfARunningMatchLeavesItCleanly()
    {
        const long City = 10100; // LC_TransitionBase: a failed load returns here; allowed from any map
        await HostAsync(2, 1);
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        await StartAsync(alice, bob);

        await alice.SendGameAsync(SceneService.SceneTeleport, new SceneTeleportReq { TargetMapId = City });
        Assert.Equal(0, (await Next(alice, SceneService.SceneTeleport, SceneTeleportRsp.Parser)).Result);
        await Next(alice, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, s => s.SceneEntry == City);
        await alice.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = City });
        Assert.Equal(0, (await Next(alice, MsgId.SceneLoaded, SceneLoadedResp.Parser, s => s.SceneId == City)).Result);
        await OnLoop(() =>
        {
            var s = Session(alice);
            Assert.Equal(City, s.SceneEntry);
            Assert.Equal(0, s.InstanceId);
            Assert.False(s.WorldState.SceneRecoveryRequired);
            return Task.CompletedTask;
        });
    }
}
