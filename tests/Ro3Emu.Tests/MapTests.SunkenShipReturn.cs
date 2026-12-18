using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

public sealed partial class MapTests
{
    [ClientDataFact]
    public async Task SunkenShipSecondFloorPortalReturnsToWalkableGroundWithoutWings()
    {
        const int upper = 10641, lower = 10640;
        var world = _app.Services.GetRequiredService<WorldData>();
        var exit = Assert.IsType<WorldNpc>(world.Map(upper)?.Portal(46));
        var landing = Assert.IsType<WorldNpc>(world.Map(lower)?.Portal(81));
        Assert.Equal(((long)lower, 81), exit.Target);
        Assert.Equal(((long)upper, 46), landing.Target);
        await using var alice = await InWorld("Alice");
        await Gm("alice", FormattableString.Invariant($"!warp {upper} {exit.X} {exit.Z}"));
        var first = await Next(alice, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, packet => packet.SceneEntry == upper);
        Assert.Equal(0, first.Result);
        await alice.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = upper });
        Assert.Equal(0, (await Next(alice, MsgId.SceneLoaded, SceneLoadedResp.Parser)).Result);
        await Next(alice, MsgId.EntitySelf, EntitySelf.Parser);
        await WaitSceneOnlinePublicationAsync(alice);

        var interaction = new NpcInteractionReq
        {
            NpcUid = exit.Uid, InteractionId = 8, SceneConfigId = upper,
            Pos = new Vec3 { X = exit.X, Y = exit.Y, Z = exit.Z },
        };
        await alice.SendGameAsync(SceneService.NpcInteraction, interaction);
        Assert.Equal(0, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser,
            response => response.Req?.NpcUid == exit.Uid)).Result);
        await Next(alice, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, packet => packet.Result == 0 && packet.SceneEntry == lower);
        await alice.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = lower });
        Assert.Equal(0, (await Next(alice, MsgId.SceneLoaded, SceneLoadedResp.Parser)).Result);
        var entered = await Next(alice, MsgId.EntitySelf, EntitySelf.Parser);
        var map = Assert.IsType<MapWorld>(world.Map(lower));
        var nav = Assert.IsType<NavGrid>(map.Nav);
        var arrive = map.Standable(landing.Arrival);
        var position = entered.Base.MovementInfo.Pos;
        Assert.True(nav.IsWalkable(position.X, position.Y, position.Z),
            $"Portal 46 -> 81 landed on unwalkable terrain at {position}; authored foothold {landing.Arrival}, nearest standable {arrive}.");
        Assert.True(MonsterService.Distance(position.X, position.Z, landing.Arrival.X, landing.Arrival.Z) <= 0.1f
            || MonsterService.Distance(position.X, position.Z, arrive.X, arrive.Z) <= 0.1f,
            $"Portal 46 -> 81 landed away from its authored foothold at {position}.");
        await AssertCanWalkAfterPortalAsync(alice, position, lower);
    }

    private async Task AssertCanWalkAfterPortalAsync(BotClient bot, Vec3 from, long scene = Prontera)
    {
        await WaitSceneOnlinePublicationAsync(bot);
        var loop = _app.Services.GetRequiredService<GameLoop>();
        var sessions = _app.Services.GetRequiredService<SessionRegistry>();
        var nav = Assert.IsType<NavGrid>(_app.Services.GetRequiredService<WorldData>().Map(scene)?.Nav);
        (float X, float Z)[] offsets = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        var step = offsets.First(d => nav.CanWalk(from.X, from.Y, from.Z, from.X + d.X, from.Z + d.Z));
        float x = from.X + step.X, z = from.Z + step.Z;
        float y = Assert.IsType<float>(nav.WalkHeight(x, z, from.Y));
        await bot.WalkAsync(x, y, z, stop: true);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (!await loop.InvokeAsync(() => Task.FromResult(sessions.All().Any(s =>
                   s.Account == bot.Account && s.Role != null && s.Handoff == null && !s.SceneLoading && s.SceneEntry == scene
                   && Math.Abs(s.Position.X - x) < 0.05f && Math.Abs(s.Position.Z - z) < 0.05f))))
        {
            if (elapsed.Elapsed >= Wait) throw new TimeoutException("The role could not walk after the portal load.");
            await tick.WaitForNextTickAsync();
        }
    }
}
