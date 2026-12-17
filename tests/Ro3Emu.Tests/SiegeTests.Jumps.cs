using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>The city wall's ways up and down (SiegeService.SiegeJumps.cs): a placed ladder lifts the attackers at its
/// foot, the rampart regions lend Jump off / onto the Rampart, and both move with a MoveTransJumpWall.</summary>
public sealed partial class SiegeTests
{
    private const int JumpOff = 4902101, JumpOn = 4902001;

    private static Task<MovementChangeNtf> Leap(BotClient bot, long role) => Next(bot, GameAoiSink.MovementChange, MovementChangeNtf.Parser,
        m => m.Uid == role && m.TransType == MovementTransitionType.MoveTransJumpWall);

    private static bool Leapt(BotClient bot) => bot.Inbox.Snapshot().Any(e => e.IsGame(GameAoiSink.MovementChange)
        && MovementChangeNtf.Parser.ParseFrom(e.Body).TransType == MovementTransitionType.MoveTransJumpWall);

    /// <summary>The lent skills as the client holds them: SkillWheel.dungeonSkills from the 5025 syncs, in order.</summary>
    private static int[] ClientLent(BotClient bot)
    {
        var held = new SortedDictionary<int, int>();
        foreach (var e in bot.Inbox.Snapshot().Where(e => e.IsGame(SkillService.SkillDataSync)))
        {
            if (DBSkillDataIncrement.Parser.ParseFrom(e.Body).SkillWheel is not { } wheel) continue;
            if (wheel.All is { } all)
            {
                held.Clear();
                foreach (var (key, slot) in all.DungeonSkills) held[key] = slot.SkillConfigId;
            }
            else if (wheel.Inc is { } inc)
                foreach (var (key, field) in inc.DungeonSkills)
                    if (field.Del) held.Remove(key);
                    else if (field.All is { } slot) held[key] = slot.SkillConfigId;
                    else if (field.Inc is { HasSkillConfigId: true } changed) held[key] = changed.SkillConfigId;
        }
        return [.. held.Values];
    }

    private static async Task<int> CastAt(BotClient bot, int skill, MapPoint at)
    {
        await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq
        { SkillId = skill, Face = at.Face, TargetPos = new Vec3 { X = at.X, Y = at.Y, Z = at.Z } });
        return (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result;
    }

    [ClientDataFact]
    public async Task APlacedLadderLiftsTheAttackersAtItsFootOntoTheWallTop()
    {
        var (attack, defense) = await SeededSiege("J1");
        await using var _ = attack;
        await using var __ = defense;
        var run = Run(attack);
        var wars = Service<TerritoryWarsService>();
        var map = Service<WorldData>().Map(2230101)!;
        var a = Session(attack);
        await GateStage(run);
        var ladder = run.Objects[LeftLadder];

        // Beside a ladder still on its way: nothing.
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(a, new MapPoint(ladder.X + 4, ladder.Y, ladder.Z, 270)));
        await OnLoop(wars.ReconcileAsync);
        Assert.False(Leapt(attack));

        // Against the wall (46 at 18): an attacker within LadderScan's 15 m leaps onto the wall top facing it (region 22).
        await Arrive(ladder);
        await OnLoop(wars.ReconcileAsync);
        Assert.Contains(LeftLadder, run.State.PlacedLadders);
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(a, new MapPoint(ladder.X + 4, ladder.Y, ladder.Z, 270)));
        Assert.True(a.Position.Y < 20);
        await OnLoop(wars.ReconcileAsync);
        var leap = await Leap(attack, a.Role!.Id);
        Assert.True(leap.MovementInfo.Pos.Y > 25, $"landed at y {leap.MovementInfo.Pos.Y}");
        Assert.Equal(map.Regions[22].Z, leap.MovementInfo.Pos.Z, 1);
        Assert.True(a.Position.Y > 25);
        // The rampart leaps are the defenders' (inferred): an attacker on the wall top is lent none.
        await OnLoop(wars.ReconcileAsync);
        Assert.Empty(a.Combat.DungeonSkills);
    }

    [ClientDataFact]
    public async Task TheRampartRegionsLendTheLeapsOnlyThereAndTheLeapLandsOnTheFacingRegion()
    {
        // Two map loops: the castle's clock decides on its map's loop and lends on each member's own loop.
        _mapLoops = 2;
        await _app.StopAsync(); await _app.DisposeAsync(); await StartAsync();
        var (attack, defense) = await SeededSiege("J2");
        await using var _ = attack;
        await using var __ = defense;
        var wars = Service<TerritoryWarsService>();
        var map = Service<WorldData>().Map(2230101)!;
        var d = Session(defense);
        var top = Layer(map, map.Regions[22], highest: true, 90);
        var ground = Layer(map, map.Regions[25], highest: false, 270);
        Assert.True(top.Y > 25 && ground.Y < 20, $"top {top.Y}, ground {ground.Y}");

        // An attacker at the wall's foot is lent nothing: the leap up is the defenders' way back, not a way past the gate.
        var a = Session(attack);
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(a, ground));
        await OnLoop(wars.ReconcileAsync);
        Assert.Empty(a.Combat.DungeonSkills);
        Assert.Equal(ErrorCodes.SkillNotLearned, await CastAt(attack, JumpOn, top));

        // Not lent, not castable, away from the regions.
        Assert.Empty(d.Combat.DungeonSkills);
        Assert.Equal(ErrorCodes.SkillNotLearned, await CastAt(defense, JumpOff, ground));

        // On the wall top (region 22): Jump off the Rampart, which lands on region 25 below.
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(d, top));
        await OnLoop(wars.ReconcileAsync);
        Assert.Equal([JumpOff], d.Combat.DungeonSkills);
        await Until(() => ClientLent(defense) is [JumpOff]);
        Assert.Equal(0, await CastAt(defense, JumpOff, ground));
        var down = await Leap(defense, d.Role!.Id);
        Assert.Equal((ground.X, ground.Z), (down.MovementInfo.Pos.X, down.MovementInfo.Pos.Z));
        Assert.True(d.Position.Y < 20);

        // Below: Jump onto the Rampart instead; the pair's shared 30 s cooldown (group 49020) holds it.
        await OnLoop(wars.ReconcileAsync);
        Assert.Equal([JumpOn], d.Combat.DungeonSkills);
        await Until(() => ClientLent(defense) is [JumpOn]);
        Assert.Equal(ErrorCodes.SkillCooldown, await CastAt(defense, JumpOn, top));
        _clock.AdvanceMs(31_000);
        Assert.Equal(0, await CastAt(defense, JumpOn, top));
        var up = await Leap(defense, d.Role.Id);
        Assert.True(up.MovementInfo.Pos.Y > 25);

        // Leaving the regions takes the leap back.
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(d, new MapPoint(top.X - 30, top.Y, top.Z, 90)));
        await OnLoop(wars.ReconcileAsync);
        Assert.Empty(d.Combat.DungeonSkills);
        await Until(() => ClientLent(defense) is []);
    }

    /// <summary>A region's centre on its highest or lowest walkable layer.</summary>
    private static MapPoint Layer(MapWorld map, MapRegion region, bool highest, float face)
    {
        var heights = new List<float>();
        foreach (var (walkable, h) in map.Nav!.Layers(region.X, region.Z)) if (walkable) heights.Add(h);
        return new MapPoint(region.X, highest ? heights.Max() : heights.Min(), region.Z, face);
    }
}
