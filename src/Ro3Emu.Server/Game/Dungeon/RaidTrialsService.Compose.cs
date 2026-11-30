using Romsg;
using Ro3Emu.Server.Maps;
using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Compose-and-replay raid trials (raid-trials.json rule "compose"; Mirko's Compose Movement 14783101 and Perform
/// Movement 14783701, guide 1100401/1100402, DungeonLua_3020104 skills 14780101-14780601). Stepping into each circle
/// records its assigned skill in the order chosen; once every circle is activated or the window closes, the boss plays
/// each recorded skill back in that exact order, sending its ground warning and resolving the hit from its cast pose.
/// Generic: nothing here knows a boss.
/// </summary>
public sealed partial class RaidTrialsService
{
    private async Task ActivateComposeAsync(Attempt a, TrialRun run, TrialUnit o, GameSession p)
    {
        if (o.ReplayStep is { } step) run.Recorded.Add(step);
        if (run.Trial.Replay is { StepTip: > 0 } replay)
            await p.SendGameAsync(SystemBroadcast, new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = replay.StepTip });
        if (run.Objects.All(x => x.Gone || x.Pickup)) await EndTrialAsync(a, run, judge: true);
    }

    private async Task StartReplayAsync(Attempt a, RaidRun raid, MonsterUnit boss, ReconstructedDungeons.TrialReplay replay,
        ReconstructedDungeons.TrialReplayStep[] steps)
    {
        int generation = ++raid.ReplayGeneration;
        int totalMs = (steps.Length + 1) * replay.StepMs;
        long now = _loop.NowMs;
        long busyMs = PacedMs(totalMs);
        boss.BusyUntilMs = Math.Max(boss.BusyUntilMs, now + busyMs);
        raid.ReplayBusyUntilMs = Math.Max(raid.ReplayBusyUntilMs, now + busyMs);
        raid.QuietUntilMs = Math.Max(raid.QuietUntilMs, now + busyMs + PacedMs(TrialGapMs));
        if (replay.Tip > 0)
            await BroadcastAsync(a, SystemBroadcast, new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = replay.Tip });
        if (replay.Show > 0) await _combat.PlayBossShowAsync(boss, (int)replay.Show, (int)PacedMs(Math.Min(1500, replay.StepMs)));
        for (int i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            int startMs = (i + 1) * replay.StepMs;
            TrialLater(a, startMs, () => PlayReplayStepAsync(a, raid, boss, replay, step, generation));
        }
    }

    private async Task PlayReplayStepAsync(Attempt a, RaidRun raid, MonsterUnit boss, ReconstructedDungeons.TrialReplay replay,
        ReconstructedDungeons.TrialReplayStep step, int generation)
    {
        if (!ReplayCurrent(a, raid, boss, generation)) return;
        var origin = boss.Pos;
        float face = boss.Face;
        long session = await _combat.PlayBossShowAsync(boss, (int)step.Skill, (int)PacedMs(Math.Max(1000, replay.StepMs)), origin, face);
        if (step.WarnEffect > 0)
            await _combat.Effects.PlayWarningRangeAsync(boss, origin, face + step.YawDeg, step.WarnEffect, (int)step.Skill);
        int delay = step.DelayMs > 0 ? step.DelayMs : replay.StepMs / 2;
        TrialLater(a, delay, () => HitReplayStepAsync(a, raid, boss, step, origin.X, origin.Z, face, session, generation));
    }

    private async Task HitReplayStepAsync(Attempt a, RaidRun raid, MonsterUnit boss, ReconstructedDungeons.TrialReplayStep step,
        float originX, float originZ, float face, long session, int generation)
    {
        if (!ReplayCurrent(a, raid, boss, generation) || step.HpPercent <= 0) return;
        if (_data.Row("SkillConfig", step.Skill) is not { } row) return;
        GameSession[] caught = [.. Fighters(a).Where(p => InReplayShape(originX, originZ, face, step, p.Position.X, p.Position.Z))];
        if (caught.Length == 0) return;
        await _combat.MonsterSkillHitAsync(boss, row, caught, boss.Uid, session: session, bossDebuffsOnly: true, maxHpBasisPoints: step.HpPercent * 100);
        if (step.Buff > 0)
            foreach (var p in caught.Where(p => !p.Dead))
                await _buffs.AddAsync(p, step.Buff, (int)PacedMs(Math.Max(1000, step.BuffMs)), boss.Uid);
    }

    private static bool ReplayCurrent(Attempt a, RaidRun raid, MonsterUnit boss, int generation) =>
        !a.Settled && !a.Room.Closed && ReferenceEquals(a.Raid, raid) && raid.ReplayGeneration == generation
        && !boss.Dead && boss.Hp > 0 && boss.Target != null;

    /// <summary>Whether (x, z) lies inside a recorded replay step's area around the boss ("rect", "circle", or "ring").</summary>
    internal static bool InReplayShape(float bossX, float bossZ, float bossFace, ReconstructedDungeons.TrialReplayStep step, float x, float z)
    {
        float dx = x - bossX, dz = z - bossZ;
        if (step.Shape.Equals("rect", StringComparison.OrdinalIgnoreCase))
        {
            var (forward, side) = CombatService.FacingOffset(dx, dz, bossFace + step.YawDeg);
            return forward >= 0 && forward <= step.Radius && Math.Abs(side) <= step.Width / 2;
        }
        float d2 = dx * dx + dz * dz;
        if (step.Shape.Equals("ring", StringComparison.OrdinalIgnoreCase))
            return d2 >= step.InnerRadius * step.InnerRadius && d2 <= step.Radius * step.Radius;
        return d2 <= step.Radius * step.Radius;
    }
}
