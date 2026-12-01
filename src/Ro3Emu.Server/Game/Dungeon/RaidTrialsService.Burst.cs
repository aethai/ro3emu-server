using Romsg;
using Ro3Emu.Server.Maps;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

using static Ro3Emu.Server.Game.RaidTrialGeometry;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Bursting trial objects (raid-trials.json "burst"; Mistress's Hornet Charge, guide 1050403 "After Mistress targets random
/// players, several warning zones appear. When the warnings end, she summons Hornets that deal damage in eight
/// directions"). The zone's lanes are drawn as warning rectangles (EffectData 4339952, 35 x 4 m, 2 s), then the zone is
/// gone and a Charge Projectile (NPCConfig 4330005, unit 33125 'charge effect', whose model is the 35 m charge
/// fx_boss_mistress_skill_juxing1_35) stands on each lane, judged as a sweep of it. The warnings and the flyers are sent to
/// the boss's viewers (the zone may be a point nobody sees). Inferred: the lanes are evenly spaced from the zone's facing,
/// and the charge's time.
/// </summary>
public sealed partial class RaidTrialsService
{
    /// <summary>The objects burst one after another, <c>gapMs</c> apart, in the order they were placed (a recording of the
    /// live game shows the two targeted players' stars about 6 s apart).</summary>
    private void StartBurst(Attempt a, TrialRun run, ReconstructedDungeons.TrialObject spec, ReconstructedDungeons.TrialBurst burst)
    {
        var mine = run.Objects.Where(o => ReferenceEquals(o.Spec, spec)).ToArray();
        for (int i = 0; i < mine.Length; i++)
        {
            var o = mine[i];
            int at = burst.AtMs + i * burst.GapMs;
            // A later zone shows the trial's ring again when its own countdown starts (the first one's was drawn at the start).
            if (i > 0 && run.Trial.WarnEffect > 0) TrialLater(a, i * burst.GapMs, () => WarnZoneAsync(a, run, o));
            if (burst.WarnEffect > 0) TrialLater(a, at - burst.WarnMs, () => WarnBurstAsync(a, run, o, burst));
            long due = run.StartedAtMs + PacedMs(at);
            TrialLater(a, at, () => BurstAsync(a, run, o, burst, due));
        }
    }

    private Task WarnZoneAsync(Attempt a, TrialRun run, TrialUnit o) => !TrialLive(a, run) || o.Gone ? Task.CompletedTask
        : _combat.Effects.PlayWarningRangeAsync(run.Boss, new Vec3 { X = o.Unit.X, Y = o.Unit.Y, Z = o.Unit.Z }, run.Boss.Face,
            run.Trial.WarnEffect, (int)run.Trial.Fail.Skill);

    private async Task WarnBurstAsync(Attempt a, TrialRun run, TrialUnit o, ReconstructedDungeons.TrialBurst burst)
    {
        if (!TrialLive(a, run) || o.Gone) return;
        foreach (float angle in BurstAngles(o.Unit.Face, burst.Lanes))
            await _world.ToUnitViewersAsync(run.Boss, CombatService.SkillEffect, new SkillEffectDisplayNotify
            {
                SourceId = run.Boss.Uid, MasterId = run.Boss.Uid, EffectId = burst.WarnEffect, EffectType = SkillCastingService.DisplayWarningRange,
                TargetPos = new Vec3 { X = o.Unit.X, Y = o.Unit.Y, Z = o.Unit.Z }, Angle = angle, SkillId = run.Trial.Fail.Skill,
            });
    }

    /// <summary>The object is gone and its flyers charge out of it, one down each lane.</summary>
    private async Task BurstAsync(Attempt a, TrialRun run, TrialUnit o, ReconstructedDungeons.TrialBurst burst, long start)
    {
        if (!TrialLive(a, run) || o.Gone) return;
        long end = start + Math.Max(1, PacedMs(burst.Ms)); // from when it was due: a late one still runs its lanes in time
        var flyers = new List<TrialUnit>();
        TrialLater(a, burst.Ms, () => ClearWaveAsync(a, run, [.. flyers])); // across: gone, not a hazard at the lanes' ends
        {
            o.Gone = true;
            if (!IsPoint(o)) await _instances.RemovePropAsync(a.Room, o.Unit);
            foreach (float angle in BurstAngles(o.Unit.Face, burst.Lanes))
            {
                if (!TrialLive(a, run)) return; // ended meanwhile: its objects are cleared, add none after
                var unit = await AddTrialPropAsync(a, burst.Npc, new MapPoint(o.Unit.X, o.Unit.Y, o.Unit.Z, angle), []);
                if (unit == null) continue;
                if (!TrialLive(a, run))
                {
                    await _instances.RemovePropAsync(a.Room, unit);
                    return;
                }
                var flyer = new TrialUnit { Unit = unit, Spec = burst.Flyer, SweepStartMs = start, SweepEndMs = end };
                run.Objects.Add(flyer);
                flyers.Add(flyer);
                await _world.ShowFromAfarAsync(unit);
            }
        }
    }
}
