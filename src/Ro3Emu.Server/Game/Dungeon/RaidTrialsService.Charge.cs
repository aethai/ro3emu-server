using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;
using Who = Ro3Emu.Server.Game.ReconstructedDungeons.TrialWho;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Two raid trial mechanics of Baphomet's (raid-trials.json "charge" and "approachMs"), both inferred in their numbers.
/// A charge: the boss runs a marked player down a lane (tip 4314473 "Baphomet will Charge toward a player! Quickly, hide
/// behind a Stone Pillar!"). Its skill Baphomet_Rush1 (4391901) has no attack area: its show's EffectData 4391921 is a
/// WarningRange of shape 7 (enum_SkillWarningRange.KeepFacingTarget: a 100 x 6 m rectangle on the caster that keeps
/// facing its target, 3.5 s) and 4391920 its displacement (m_bMovement, 150 ms), neither on the show's own timeline
/// (skill_43919 m_kShows), so the server sends both. A trial object on the lane stops the run short of it; whoever is in
/// the lane up to there is caught. Walking objects: destructible monsters that make for the boss and never fight (tip
/// 4314474 "Stop the illusions from approaching Baphomet!", guide 1050903), each joined to the boss by a line: the
/// boss's custom data 64 Battle_TwoTargetLine (DirtyDataConfig "(LineGuid, ObjectGuid, LineEffect, ...)"), which
/// LC_CustomDataHandler_Dungeon.TwoTargetLine reads four values at a time (line key, target, effect, source) and
/// LC_PerformEffect_Agent.ProcessLineData draws, dropping the lines no longer listed. A SelfLinkTarget gfx such as
/// 4399902 is refused from a 31119 (LC_PerformEffect_Mgr.LinkTargetGfx), so this is its only way.
/// </summary>
public sealed partial class RaidTrialsService
{
    /// <summary>A charge down an open lane ends this far short of the marked player, and one a trial object blocks ends
    /// this far in front of it (inferred: the boss's body).</summary>
    private const float ChargeStopShort = 1.5f;
    /// <summary>How far off the lane's line a trial object still stops the charge (inferred: the stone pillars' bodies).</summary>
    private const float ChargeBlockerRadius = 1.5f;
    /// <summary>The warning rectangle's length (EffectData 4391921 m_fLength 100): the farthest a charge goes.</summary>
    private const float ChargeMaxLength = 100;
    /// <summary>Slack at the lane's far end, so the marked player at its end is in it whatever the rounding.</summary>
    private const float ChargeReachSlack = 0.25f;
    /// <summary>Custom data Battle_TwoTargetLine (Lua_CustomDataDefine): the lines a unit draws to others.</summary>
    internal const long TwoTargetLine = 64;

    /// <summary>The charges' order: the marked players as dealt.</summary>
    private static GameSession[] ChargeTargets(Attempt a, TrialRun run) =>
        [.. Fighters(a).Where(p => p.Role is { } role && run.Marked.Contains(role.Id))];

    /// <summary>Whether a scheduled step of the trial still applies: the trial runs and its boss fights.</summary>
    private static bool TrialLive(Attempt a, TrialRun run) => ReferenceEquals(a.Raid?.Active, run) && !run.Over
        && !run.Boss.Dead && run.Boss.Hp > 0 && run.Boss.Target != null;

    /// <summary>At the trial's start every marked player's lane is drawn at once (the footage's three lanes). Charge i
    /// comes <c>gapMs</c> after the one before: from the second on, its show and lane are played again from where the boss
    /// stands; its aim is taken when its lane's warning ends (<c>aimMs</c>), and the boss runs it at <c>atMs</c>.</summary>
    private async Task StartChargesAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialCharge charge)
    {
        var targets = ChargeTargets(a, run);
        if (targets.Length == 0) return; // the marked player is gone already: the window just runs out
        foreach (var target in targets) await WarnChargeAsync(run, charge, target);
        var aims = new (float X, float Z)?[targets.Length];
        var warned = new bool[targets.Length];
        warned[0] = true;
        for (int i = 0; i < targets.Length; i++)
        {
            var (target, index, start) = (targets[i], i, i * charge.GapMs);
            if (i > 0) TrialLater(a, start, async () => warned[index] = await RewarnChargeAsync(a, run, charge, target));
            TrialLater(a, start + charge.AimMs, () =>
            {
                // A charge whose lane was not played (its player was down then) is not run.
                if (warned[index] && Aimable(run, target)) aims[index] = (target.Position.X, target.Position.Z);
                return Task.CompletedTask;
            });
            TrialLater(a, start + charge.AtMs, () => ChargeAsync(a, run, charge, aims[index]));
        }
    }

    private static bool Aimable(TrialRun run, GameSession target) => !target.Dead && target.WorldScene == run.Boss.WorldScene;

    private Task WarnChargeAsync(TrialRun run, ReconstructedDungeons.TrialCharge charge, GameSession target)
    {
        var boss = run.Boss;
        boss.Advance(_loop.NowMs);
        float face = MonsterService.Angle(boss.X, boss.Z, target.Position.X, target.Position.Z);
        return charge.WarnEffect > 0
            ? _combat.Effects.PlayWarningRangeAsync(boss, boss.Pos, face, charge.WarnEffect, (int)charge.Skill, target.Role?.Id ?? 0)
            : Task.CompletedTask;
    }

    private async Task<bool> RewarnChargeAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialCharge charge, GameSession target)
    {
        if (!TrialLive(a, run) || !Aimable(run, target)) return false;
        var boss = run.Boss;
        float face = MonsterService.Angle(boss.X, boss.Z, target.Position.X, target.Position.Z);
        if (run.Trial.Show > 0)
        {
            await _combat.InterruptBossShowAsync(boss, run.ShowSession);
            run.ShowSession = await _combat.PlayBossShowAsync(boss, (int)run.Trial.Show, (int)PacedMs(charge.AtMs + 1000),
                target.Position.Clone(), face);
        }
        await WarnChargeAsync(run, charge, target);
        return true;
    }

    /// <summary>One charge: down the lane toward where its target stood when the warning ended, as far as the first trial
    /// object across it and the ground let the boss go; the players in the lane up to there take the trial's fail
    /// outcome (each charge on its own: one caught by an earlier charge is caught again).</summary>
    private async Task ChargeAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialCharge charge, (float X, float Z)? aim)
    {
        var boss = run.Boss;
        if (!TrialLive(a, run) || aim is not var (x, z)) return;
        boss.Advance(_loop.NowMs);
        if (ChargeLane(run.Objects, boss.X, boss.Z, x, z) is not (var ux, var uz, var stop)) return;
        var start = boss.Pos;
        var end = _combat.WalkableEnd(boss.SceneEntry, start, ux * stop, uz * stop);
        float ran = MathF.Sqrt((end.X - start.X) * (end.X - start.X) + (end.Z - start.Z) * (end.Z - start.Z));
        var fighters = Fighters(a);
        GameSession[] caught = [.. fighters.Where(p => InChargeLane(start.X, start.Z, ux, uz, ran + ChargeStopShort + ChargeReachSlack,
            run.Trial.Width, p.Position.X, p.Position.Z))];
        var (effect, ms, _) = SkillConfig.Get(_data, charge.Skill) is { } row
            ? CombatService.FindMovementEffect(_data, row.ScriptShow) : (0, 0, "");
        if (ran >= 0.5f)
            await _combat.Effects.DashBossAsync(boss, (int)charge.Skill, effect, ms > 0 ? ms : 300, end.X - start.X, end.Z - start.Z);
        LogTrialCharge(_log, a.Raid?.Script.Key ?? "", run.Trial.Name, caught.Length);
        if (caught.Length == 0 || !TrialLive(a, run)) return;
        run.Swept.UnionWith(caught); // judged here, not again at the verdict
        await TrialOutcomeAsync(a, run, run.Trial.Fail with { Who = Who.Failing }, caught, fighters, 1);
    }

    /// <summary>The lane from the boss toward (x, z): its direction and how far the boss runs, short of the player or of
    /// the first trial object on the lane's line. Null when the player stands on the boss.</summary>
    internal static (float Ux, float Uz, float Stop)? ChargeLane(IEnumerable<TrialUnit> objects, float bossX, float bossZ,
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
            if (along > 0 && along - ChargeBlockerRadius < stop + ChargeStopShort && across <= ChargeBlockerRadius)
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

    /// <summary>Each tick: a living walking object within the trial's radius of the boss is gone and costs the players its
    /// share (all the arrivals of the trial together at most the outcome's cap); one that got to where the boss was,
    /// after the boss moved, makes for it again. The trial ends once none is left.</summary>
    private async Task TrialApproachesAsync(Attempt a, TrialRun run)
    {
        if (run.Over) return;
        var boss = run.Boss;
        long now = _loop.NowMs;
        boss.Advance(now);
        float radius = Math.Max(1, run.Trial.Radius);
        var arrived = new List<TrialUnit>();
        foreach (var o in run.Objects.Where(o => !o.Gone && o.Spec.ApproachMs > 0).ToArray())
        {
            if (o.Unit is not MonsterUnit { Dead: false, Hp: > 0 } walker) continue; // a lethal hit is being settled
            walker.Advance(now);
            if (MonsterService.Distance(walker.X, walker.Z, boss.X, boss.Z) <= radius) { arrived.Add(o); continue; }
            if (walker.March is not { } march || march.Arrived || march.Failures >= MonsterService.MarchGiveUp
                || MonsterService.Distance(march.GoalX, march.GoalZ, boss.X, boss.Z) > radius)
                SendToBoss(walker, boss, radius);
        }
        foreach (var o in arrived) o.Gone = true;
        await SyncTethersAsync(run);
        if (arrived.Count == 0) return;
        int shares = ArrivalShares(run, arrived.Count);
        foreach (var o in arrived)
        {
            _trialMonsters.TryRemove(o.Unit.Uid, out _);
            await _instances.RemovePropAsync(a.Room, o.Unit);
        }
        if (shares > 0 && TrialLive(a, run))
        {
            var fighters = Fighters(a);
            await TrialOutcomeAsync(a, run, run.Trial.Fail with { PerObject = true }, fighters, fighters, shares);
        }
        if (!run.Over && run.Objects.Where(o => !o.Pickup).All(o => o.Gone)) await EndTrialAsync(a, run, judge: true);
    }

    /// <summary>How many of these arrivals still cost a share, the trial's arrivals together kept within the outcome's
    /// cap (15% each, at most 45%: three).</summary>
    private static int ArrivalShares(TrialRun run, int count)
    {
        var fail = run.Trial.Fail;
        int most = fail.HpPercent > 0 ? fail.CapPercent / fail.HpPercent : count;
        int shares = Math.Clamp(most - run.Arrived, 0, count);
        run.Arrived += count;
        return shares;
    }

    /// <summary>The boss's lines to its living walking objects (their <c>tether</c> effect), sent when they change; an
    /// empty list (the trial over) takes them all away.</summary>
    internal async Task SyncTethersAsync(TrialRun run, bool clear = false)
    {
        var boss = run.Boss;
        var lines = new List<long>();
        if (!clear)
            foreach (var o in run.Objects.Where(o => !o.Gone && o.Spec.Tether > 0 && o.Unit is MonsterUnit { Dead: false, Hp: > 0 }))
                lines.AddRange([o.Unit.Uid, o.Unit.Uid, o.Spec.Tether, boss.Uid]);
        var held = boss.CustomData.FirstOrDefault(c => c.Id == TwoTargetLine);
        if (held == null && lines.Count == 0 || held != null && held.CustomParam.ListLongParam.SequenceEqual(lines)) return;
        var value = new CustomData
        {
            Id = TwoTargetLine, CustomParam = new CustomParam { Tp = CustomParam.Types.ParamType.ListLong, ListLongParam = { lines } },
        };
        boss.CustomData.RemoveAll(c => c.Id == TwoTargetLine);
        if (lines.Count > 0) boss.CustomData.Add(value);
        await _world.ToUnitViewersAsync(boss, WorldCoreService.CustomChange, new CustomDataChange { EntityId = boss.Uid, CustomDatas = { value } });
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Raid {Raid} trial '{Trial}': the charge catches {Caught}")]
    private static partial void LogTrialCharge(ILogger logger, string raid, string trial, int caught);
}
