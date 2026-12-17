using System.Text.Json;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;
using static Ro3Emu.Server.Game.TerritoryWarsService;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The city wall's ways up and down (docs/systems/territory-wars.md "Ladders and rampart jumps"). Both move the player
/// with a MoveTransJumpWall (SceneService.JumpWallAsync), whose leap the client plays from the landing point alone.
/// <list type="bullet">
/// <item>A ladder standing against the wall (SiegeRunState.PlacedLadders) lifts the attackers at its foot onto the wall
/// top. (inferred) Its LadderScan 4900001 (_kRange 1500, _kBuff1 4900101) and LadderAction 4900101 are server scripts
/// the client does not hold: every attacker on the ground within the scan's reach of a placed ladder is lifted to the
/// wall top facing it.</item>
/// <item>The rampart regions of sc_gvg_gongchengzhan_001_dg01 (regionType 2, no action, so the client never reports them
/// with 31209): group 27 on the wall top (21-23, 49, 51, 52) and group 28 on the ground below (24-26, 62-64), each top
/// region facing the ground region at the same z. A siege member standing in one is lent the leap to the other
/// (SessionCombatState.DungeonSkills): Jump off the Rampart 4902101 ("Use to leap down from the city wall.") on top,
/// Jump onto the Rampart 4902001 below. The cast path checks its range and its 30 s and group 49020 cooldowns; it lands
/// on the facing region's centre. (inferred) Who may leap (every siege member) and the landing point.</item>
/// </list>
/// </summary>
public sealed partial class SiegeService
{
    private const int JumpOffSkill = 4902101, JumpOnSkill = 4902001, LadderScanSkill = 4900001;

    /// <summary>Each group 27 (wall top) region with the group 28 (ground) region facing it (the same z, about 10 m off).</summary>
    private static readonly (long Top, long Ground)[] SiegeRampart = [(21, 24), (22, 25), (23, 26), (49, 62), (51, 63), (52, 64)];

    /// <summary>(inferred) A lifted climber is not lifted again before its leap is over.</summary>
    private const long SiegeClimbAgainMs = 5000;

    /// <summary>Per siege run: role id → when a ladder last lifted it. Kept beside the run, gone with it.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SiegeRun, Dictionary<long, long>> _climbs = [];

    /// <summary>How far from a layer's height a player still stands on it (the leap's ends are 15 m apart).</summary>
    private const float SiegeLayerSlack = 3f;

    /// <summary>The 1 s siege clock: lift the climbers, then lend or take back each member's rampart leap.</summary>
    private async Task SiegeJumpsClockAsync(SiegeRun battle)
    {
        if (battle.Room.Closed || _maps.Map(SiegeScene) is not { } map) return;
        await RoleFanout.EachAsync(SiegeLoadedMembers(battle), async s =>
        {
            if (!s.Dead) await SiegeClimbAsync(battle, map, s);
            await SiegeLendAsync(s, !s.Dead && SiegeRampartLeap(s, map) is { } leap ? [leap.Skill] : []);
        });
    }

    /// <summary>The leap the member's spot lends and where it lands, or null outside the rampart regions.</summary>
    private static (int Skill, MapPoint Landing)? SiegeRampartLeap(GameSession s, MapWorld map)
    {
        foreach (var (topId, groundId) in SiegeRampart)
        {
            if (!map.Regions.TryGetValue(topId, out var top) || !map.Regions.TryGetValue(groundId, out var ground)) continue;
            MapPoint up = SiegeLayer(map, top, float.MaxValue, s.Face), down = SiegeLayer(map, ground, float.MinValue, s.Face);
            if (top.Contains(s.Position.X, s.Position.Z) && Math.Abs(s.Position.Y - up.Y) <= SiegeLayerSlack) return (JumpOffSkill, down);
            if (ground.Contains(s.Position.X, s.Position.Z) && Math.Abs(s.Position.Y - down.Y) <= SiegeLayerSlack) return (JumpOnSkill, up);
        }
        return null;
    }

    /// <summary>A region's centre on its highest (wall top) or lowest (ground) walkable layer: the regions' own y is not
    /// reliable (49/51/52 are "右上", top right, with y 14).</summary>
    private static MapPoint SiegeLayer(MapWorld map, MapRegion region, float probe, float face)
    {
        var at = map.Grounded(new MapPoint(region.X, probe, region.Z, face));
        return at.Y == probe ? new MapPoint(region.X, region.Y, region.Z, face) : at;
    }

    /// <summary>Lend <paramref name="skills"/> in place of the current ones; a change resyncs the skill wheel (5025).</summary>
    private async Task SiegeLendAsync(GameSession s, int[] skills)
    {
        if (s.Combat.DungeonSkills.SequenceEqual(skills)) return;
        s.Combat.DungeonSkills = skills;
        if (_skills != null) await _skills.SyncAsync(s);
    }

    /// <summary>An attacker on the ground within LadderScan's reach of a placed ladder leaps onto the wall top facing it.</summary>
    private async Task SiegeClimbAsync(SiegeRun battle, MapWorld map, GameSession s)
    {
        if (CampOf(s) != 1 || battle.State.Stage < SiegeGateStage || s.Role is not { } role) return;
        float reach = (SkillConfig.Get(_data, LadderScanSkill)?.Range is [> 0 and var cm, ..] ? cm : 0) / 100f;
        var climbs = _climbs.GetOrCreateValue(battle);
        if (climbs.TryGetValue(role.Id, out long last) && _loop.NowMs - last < SiegeClimbAgainMs) return;
        foreach (var ladder in SiegeLadders)
        {
            if (!battle.State.PlacedLadders.Contains(ladder.Point) || battle.Objects.GetValueOrDefault(ladder.Point) is not { Dead: false } unit
                || MonsterService.Distance(unit, s) > reach || SiegeLadderTop(map, ladder, s.Face) is not { } top
                || s.Position.Y > top.Y - SiegeLayerSlack) continue;
            climbs[role.Id] = _loop.NowMs;
            await _scene.JumpWallAsync(s, top);
            return;
        }
    }

    /// <summary>The wall top a ladder leans on: the group 27 region nearest its end (18 → 22, 30 → 51).</summary>
    private static MapPoint? SiegeLadderTop(MapWorld map, SiegeLadder ladder, float face)
    {
        if (!map.Points.TryGetValue(ladder.End, out var end)) return null;
        var top = SiegeRampart.Select(p => map.Regions.GetValueOrDefault(p.Top)).OfType<MapRegion>()
            .MinBy(r => Math.Abs(r.Z - end.Z));
        return top == null ? null : SiegeLayer(map, top, float.MaxValue, face);
    }

    /// <summary>CombatService.CastLanded: a rampart leap the member still stands for lands on the facing region.</summary>
    private async Task SiegeLeapLandedAsync(GameSession s, JsonElement row)
    {
        int skill = (int)new SkillConfig(row).Id;
        if (skill is not (JumpOffSkill or JumpOnSkill) || s.Instances.SiegeBattle is not { Room.Closed: false } battle
            || !SiegeMember(s, battle) || _maps.Map(SiegeScene) is not { } map) return;
        if (SiegeRampartLeap(s, map) is { } leap && leap.Skill == skill) await _scene.JumpWallAsync(s, leap.Landing);
    }
}
