using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class SurvivorBattleTests
{
    /// <summary>
    /// 30012 to the main city is allowed from any map (SceneService.TravelAllowed), so a player can leave a running
    /// match with it. Leaving runs the match's own leave, which reserves the match and every participant: the
    /// teleport must take those keys instead of failing inside the sender's role scope and dropping the player.
    /// </summary>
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
        var origins = System.Text.Json.JsonDocument.Parse(snapshot).RootElement.GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        // The match's own key (Entity timed_match) is still counted as the world's: where a room's entity keys belong is
        // the open accounting point of Q167 (6), so only the tick's touches of the room's sessions and map are checked.
        Assert.DoesNotContain(origins, o => o.Contains("W->M", StringComparison.Ordinal)
            && (o.Contains("ChickenTickAsync", StringComparison.Ordinal) || o.Contains("chicken tick", StringComparison.Ordinal)));
    }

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
