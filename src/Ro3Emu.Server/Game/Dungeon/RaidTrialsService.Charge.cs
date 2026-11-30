using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;
using Who = Ro3Emu.Server.Game.ReconstructedDungeons.TrialWho;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Two raid trial mechanics of Baphomet's (raid-trials.json "charge" and "approachMs"), both inferred in their numbers.
/// A charge: the boss runs a marked player down a lane (tip 4314473 "Baphomet will Charge toward a player! Quickly, hide
/// behind a Stone Pillar!"). Its skill Baphomet_Rush1 (4391901) has no attack area: its show's EffectData 4391921 is a
/// 100 x 6 m WarningRange rectangle (m_eShapeType 7, 3.5 s) and 4391920 its displacement (m_bMovement, 150 ms), neither
/// on the show's own timeline (skill_43919 m_kShows), so the server sends both. A trial object on the lane stops the run
/// short of it; whoever is in the lane up to there is caught. Walking objects: destructible monsters that make for the
/// boss and never fight (tip 4314474 "Stop the illusions from approaching Baphomet!", guide 1050903).
/// </summary>
public sealed partial class RaidTrialsService
{
    /// <summary>A charge down an open lane ends this far short of the marked player, and one a trial object blocks ends
    /// this far in front of it (inferred: the boss's body).</summary>
    private const float ChargeStopShort = 1.5f;
    /// <summary>Half the width of a trial object that stops a charge (inferred: the stone pillars' air walls).</summary>
    private const float ChargeBlockerRadius = 1.5f;
    /// <summary>The warning rectangle's length (EffectData 4391921 m_fLength 100): the farthest a charge goes.</summary>
    private const float ChargeMaxLength = 100;

    /// <summary>The charges' order: the marked players as dealt, each warned in turn.</summary>
    private static GameSession[] ChargeTargets(Attempt a, TrialRun run) =>
        [.. Fighters(a).Where(p => p.Role is { } role && run.Marked.Contains(role.Id))];

    /// <summary>At the trial's start: the first marked player's lane is drawn and the boss's show aimed at them; the
    /// charges follow on the trial's clock.</summary>
    private async Task StartChargesAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialCharge charge)
    {
        var targets = ChargeTargets(a, run);
        if (targets.Length == 0) return;
        await WarnChargeAsync(run, charge, targets[0]);
        for (int i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            int index = i;
            TrialLater(a, charge.AtMs + i * charge.GapMs, () => ChargeAsync(a, run, charge, target, index + 1 < targets.Length ? targets[index + 1] : null));
        }
    }

    private Task WarnChargeAsync(TrialRun run, ReconstructedDungeons.TrialCharge charge, GameSession target)
    {
        var boss = run.Boss;
        float face = MonsterService.Angle(boss.X, boss.Z, target.Position.X, target.Position.Z);
        boss.Face = face;
        return charge.WarnEffect > 0
            ? _combat.Effects.PlayWarningRangeAsync(boss, boss.Pos, face, charge.WarnEffect, (int)charge.Skill, target.Role?.Id ?? 0)
            : Task.CompletedTask;
    }

    /// <summary>One charge: down the lane toward where the marked player stands now, stopped by the first trial object
    /// on it; the players in the lane up to there take the trial's fail outcome. The next marked player's lane is drawn
    /// from where the boss ends.</summary>
    private async Task ChargeAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialCharge charge, GameSession target,
        GameSession? next)
    {
        var boss = run.Boss;
        if (run.Over || boss.Dead || target.Dead || target.WorldScene != boss.WorldScene) return;
        if (ChargeLane(run.Objects, run.Trial.Width, boss.X, boss.Z, target.Position.X, target.Position.Z) is not (var ux, var uz, var stop)) return;
        var fighters = Fighters(a);
        GameSession[] caught = [.. fighters.Where(p => !run.Swept.Contains(p)
            && InChargeLane(boss.X, boss.Z, ux, uz, stop + ChargeStopShort, run.Trial.Width, p.Position.X, p.Position.Z))];
        var (effect, ms, _) = SkillConfig.Get(_data, charge.Skill) is { } row
            ? CombatService.FindMovementEffect(_data, row.ScriptShow) : (0, 0, "");
        if (stop >= 0.5f) await _combat.Effects.DashBossAsync(boss, (int)charge.Skill, effect, ms > 0 ? ms : 300, ux * stop, uz * stop);
        LogTrialCharge(_log, a.Raid?.Script.Key ?? "", run.Trial.Name, caught.Length);
        if (caught.Length > 0)
        {
            run.Swept.UnionWith(caught);
            await TrialOutcomeAsync(a, run, run.Trial.Fail with { Who = Who.Failing }, caught, fighters, 1);
        }
        if (next != null && !run.Over) await WarnChargeAsync(run, charge, next);
    }

    /// <summary>The lane from the boss toward (x, z): its direction and how far the boss runs, short of the player or of
    /// the first trial object across it. Null when the player stands on the boss.</summary>
    internal static (float Ux, float Uz, float Stop)? ChargeLane(IEnumerable<TrialUnit> objects, float width, float bossX, float bossZ,
        float x, float z)
    {
        float dx = x - bossX, dz = z - bossZ, length = MathF.Sqrt(dx * dx + dz * dz);
        if (length < 0.5f) return null;
        float ux = dx / length, uz = dz / length;
        float stop = Math.Min(ChargeMaxLength, length) - ChargeStopShort;
        foreach (var o in objects.Where(o => !o.Gone && !o.Pickup))
        {
            float ox = o.Unit.X - bossX, oz = o.Unit.Z - bossZ;
            float along = ox * ux + oz * uz, across = MathF.Abs(ox * uz - oz * ux);
            if (along > 0 && along - ChargeBlockerRadius < stop + ChargeStopShort && across <= ChargeBlockerRadius + width / 2)
                stop = Math.Min(stop, along - ChargeBlockerRadius - ChargeStopShort);
        }
        return (ux, uz, Math.Max(0, stop));
    }

    /// <summary>Whether (x, z) lies in a charge's lane: ahead of the boss up to <paramref name="reach"/>, within half the
    /// lane's width of its line.</summary>
    internal static bool InChargeLane(float bossX, float bossZ, float ux, float uz, float reach, float width, float x, float z)
    {
        float wx = x - bossX, wz = z - bossZ, along = wx * ux + wz * uz;
        return along >= 0 && along <= reach && MathF.Abs(wx * uz - wz * ux) <= width / 2;
    }

    // ---- objects that walk to the boss ----

    /// <summary>A walking object's template and orders: it never fights, and it walks to the boss at the pace that gets
    /// it there in its time (<see cref="ReconstructedDungeons.TrialObject.ApproachMs"/>).</summary>
    private static MonsterTemplate ApproachTemplate(MonsterTemplate template, MapPoint at, MonsterUnit boss, int approachMs)
    {
        float distance = MonsterService.Distance(at.X, at.Z, boss.X, boss.Z);
        int speed = (int)Math.Max(50, distance * 100_000 / Math.Max(100, approachMs));
        return template with { SpeedCm = speed, RoamDistance = 0, AttackRange = 0, NormalSkill = 0, Aggressive = false };
    }

    private static void SendToBoss(MonsterUnit walker, MonsterUnit boss, float radius) =>
        walker.March = new MonsterMarch(boss.X, boss.Z, Math.Max(0.5f, radius / 2));

    /// <summary>Each tick: a walking object within the trial's radius of the boss is gone and costs the players its
    /// share; one that got to where the boss was, after the boss moved, makes for it again. The trial ends once none is
    /// left.</summary>
    private async Task TrialApproachesAsync(Attempt a, TrialRun run)
    {
        if (run.Over) return;
        var boss = run.Boss;
        long now = _loop.NowMs;
        float radius = Math.Max(1, run.Trial.Radius);
        int reached = 0;
        foreach (var o in run.Objects.Where(o => !o.Gone && o.Spec.ApproachMs > 0 && o.Unit is MonsterUnit).ToArray())
        {
            var walker = (MonsterUnit)o.Unit;
            walker.Advance(now);
            if (MonsterService.Distance(walker.X, walker.Z, boss.X, boss.Z) > radius)
            {
                if (walker.March is not { } march || march.Arrived || march.Failures >= MonsterService.MarchGiveUp
                    || MonsterService.Distance(march.GoalX, march.GoalZ, boss.X, boss.Z) > radius)
                    SendToBoss(walker, boss, radius);
                continue;
            }
            o.Gone = true;
            _trialMonsters.TryRemove(walker.Uid, out _);
            await _instances.RemovePropAsync(a.Room, walker);
            reached++;
        }
        if (reached == 0) return;
        var fighters = Fighters(a);
        for (int i = 0; i < reached; i++) await TrialOutcomeAsync(a, run, run.Trial.Fail with { PerObject = false }, fighters, fighters, 1);
        if (run.Objects.Where(o => !o.Pickup).All(o => o.Gone)) await EndTrialAsync(a, run, judge: true);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Raid {Raid} trial '{Trial}': the charge catches {Caught}")]
    private static partial void LogTrialCharge(ILogger logger, string raid, string trial, int caught);
}
