using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;
using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Chaos Court's stage lights, the boss's blink and the harp's shockwaves. The guide's "Stage lights focus on
/// designated areas. Enemies outside the spotlights take damage." is Spotlight; the lights are Night Light 6020022
/// (UnitConfig 70065 "铃铛黑暗区域", the bell's circle fx_ylmatardestroy_smallbellbegin_quan_loop, the show's own bell).
/// The shockwaves' ring is 6020015 "Ring-Shaped Shockwave" (UnitConfig 70075, fx_ylmatardestroy_harpringbol).
/// </summary>
public sealed partial class ChaosCourtService
{
    private const int NightLightNpc = 6020022, ShockwaveRingNpc = 6020015;

    /// <summary>skill_62070: the boss is hidden from 0.167 s (6207002 m_kHideInfo m_fStart) and strikes at its attack points
    /// 0.333 s (where it left) and 0.783 s (where it lands).</summary>
    private const int BlinkVanishMs = 167, BlinkLeaveHitMs = 333, BlinkLandHitMs = 783;

    /// <summary>(inferred) How many lights a Spotlight row puts up (Spotlight 6204401, "Spotlight @{1}" 6206401 with fewer),
    /// the bell blast's reach (smallbellboom at 0.66 scale), how long a ring stays and how far the blinking boss travels
    /// in its hidden 0.67 s.</summary>
    private const int SpotlightLights = 3, SpotlightLightsFew = 2, RingLifeMs = 3000, BlinkMoveMs = 600;
    private const float BlinkRadius = 5f;

    /// <summary>Spotlight (6204401 / 6206401, 5.85 s: the bells 6204402/6204403): (inferred) Night Lights stand at the
    /// bubble points, and when the show ends whoever is outside every light takes the row's hit.</summary>
    private async Task<int> SpotlightAsync(Attempt a, ChaosRun run, int skill, int count)
    {
        await ShowAsync(run.Boss, skill);
        var lights = new List<MonsterUnit>();
        foreach (var point in BubblePoints(a).Take(count))
            if (await SpawnAsync(a, run, NightLightNpc, point, fights: false) is { } light)
            {
                lights.Add(light);
                run.Summoned.Add(light);
            }
        int ms = SkillMs(skill);
        Step(a, run, ms, async () =>
        {
            await HitAsync(a, run.Boss, skill, (_, p) => !lights.Any(l => Distance(p.X, p.Z, l.X, l.Z) <= FieldRadius));
            await ClearAsync(a, run, lights);
        });
        return ms;
    }

    /// <summary>Blink (6207001 to scene point 20, the court's centre; 6207201 to 57, before the boss's own place 19: the
    /// point is the row's _kLogicData[0]). The boss vanishes, moves while hidden and appears there; (inferred) each of the
    /// show's two attack points is the bell's blast (6207005) around the boss.</summary>
    private async Task<int> BlinkAsync(Attempt a, ChaosRun run, int skill)
    {
        var boss = run.Boss;
        if (SkillConfig.Get(_data, skill)?.LogicData is not [var point, ..] || Point(a, point) is not { } to) return 0;
        float fromX = boss.X, fromZ = boss.Z, face = AngleTo(fromX, fromZ, to.X, to.Z);
        await ShowAsync(boss, skill, new Romsg.Vec3 { X = to.X, Y = to.Y, Z = to.Z }, face);
        Step(a, run, BlinkVanishMs, () => combat.Effects.DashBossAsync(boss, skill, 0, BlinkMoveMs, to.X - boss.X, to.Z - boss.Z));
        Step(a, run, BlinkLeaveHitMs, () => BlastAsync(a, boss, skill, fromX, fromZ));
        Step(a, run, BlinkLandHitMs, () => BlastAsync(a, boss, skill, boss.X, boss.Z));
        return SkillMs(skill);
    }

    private Task BlastAsync(Attempt a, MonsterUnit boss, int skill, float x, float z) =>
        HitAsync(a, boss, skill, (_, p) => Distance(p.X, p.Z, x, z) <= BlinkRadius);

    /// <summary>The harp's shockwaves: Four Sequential 6203801 and Eight Consecutive 6207301 ([count, interval ms]) ring out
    /// of the boss one after another; Four Simultaneous 6203901 ([4, 0]), "@{1} Simultaneous" 6207401 ([10, 4000]) and
    /// One Random 6204001 (no data: one) ring out of as many court points at once, (inferred) striking after the second
    /// value when it is set. (inferred) A wave sweeps the whole court and Lope jumps it, as Almagia's do in the Temple of
    /// Melody (the guild's chat in a recording: "can double jump"); the Lope button is out for them.</summary>
    private async Task<int> ShockwavesAsync(Attempt a, ChaosRun run, int skill, bool together)
    {
        long[] data = SkillConfig.Get(_data, skill)?.LogicData ?? [];
        int count = data is [> 0 and var c, ..] ? (int)c : 1, second = data is [_, var s, ..] ? (int)s : 0;
        int waves = together ? 1 : count, interval = together ? 0 : second, lead = together && second > 0 ? second : WaveLeadMs;
        int ms = lead + waves * interval + 1000;
        await _scripted.OpenLopeWindowAsync(a, (int)PacedMs(ms));
        await ShowAsync(run.Boss, skill);
        MapPoint[] points = together ? [.. BubblePoints(a).Take(count)] : [];
        if (together) await RingsAsync(a, run, points);
        for (int i = 0; i < waves; i++)
        {
            if (!together) Step(a, run, i * interval, () => RingsAsync(a, run, [Here(run.Boss)]));
            Step(a, run, lead + i * interval, () => HitAsync(a, run.Boss, skill, (s, _) => !_scripted.InLopeAir(s)));
        }
        return Math.Max(SkillMs(skill), ms);
    }

    private static MapPoint Here(MonsterUnit unit) => new(unit.X, unit.Y, unit.Z, unit.Face);

    /// <summary>A ring at each point, gone after its wave.</summary>
    private async Task RingsAsync(Attempt a, ChaosRun run, MapPoint[] points)
    {
        var rings = new List<MonsterUnit>();
        foreach (var point in points)
            if (await SpawnAsync(a, run, ShockwaveRingNpc, point, fights: false) is { } ring)
            {
                rings.Add(ring);
                run.Summoned.Add(ring);
            }
        Step(a, run, RingLifeMs, () => ClearAsync(a, run, rings));
    }

    /// <summary>Takes a move's units out of the room.</summary>
    private async Task ClearAsync(Attempt a, ChaosRun run, List<MonsterUnit> units)
    {
        foreach (var unit in units.Where(u => !a.Room.Closed && a.Room.Monsters.Contains(u)))
        {
            await _instances.RemoveMonsterAsync(a.Room, unit);
            run.Summoned.Remove(unit);
        }
    }
}
