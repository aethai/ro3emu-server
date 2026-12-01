using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

using static Ro3Emu.Server.Game.RaidTrialGeometry;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Pulls and links (Maya). Quicksand Storm (guide 1050502 "Maya first pulls players back to the center"; skills 4342601
/// and 4343401 "creates Stone Pillars, then pulls players toward the center"): the players are drawn toward her on the
/// displacement of her older quicksand show 43408 (EffectData 4340810, m_bMovement, 300 ms, height 2), the only one in her
/// set with a time. Silk Spit (guide 1050501 "On HIT, they link players together. If linked players exceed a certain
/// Distance from one another, they are pulled back together"; skill 4340601, buff 4340201 Player Link 20 s): the pairs are
/// joined by the silk line 4349903 (fx_boss_maya_skill_silk, a line gfx: m_kLineTargetBindName, so only custom data 64
/// draws it) and, drawn together, shown for a moment by the red one 4349904 (0.33 s; skills 4349001-4349401 "Link Red
/// Status Check"). Inferred: how close the pull stops, the link's distance and where the pair is drawn to.
/// </summary>
public sealed partial class RaidTrialsService
{
    private static long RoleOf(GameSession p) => p.Role?.Id ?? 0;

    /// <summary>A pair still tied: both up and in the boss's room (a player who left or is loading is not).</summary>
    private static bool Linked(TrialRun run, TrialPair pair) => Here(run, pair.A) && Here(run, pair.B);

    /// <summary>Tied and both still in the attempt's fight now (a player who left is out of it before the room is cleared).</summary>
    private static bool Tied(Attempt a, TrialRun run, TrialPair pair)
    {
        var fighters = Fighters(a);
        return Linked(run, pair) && fighters.Contains(pair.A) && fighters.Contains(pair.B);
    }

    private static bool Here(TrialRun run, GameSession p) => !p.Dead && p.Role != null && !p.SceneLoading && p.DungeonAttempt != null
        && p.WorldScene == run.Boss.WorldScene && p.InstanceId == run.Boss.InstanceId;

    private async Task PullInAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialPull pull)
    {
        if (!TrialLive(a, run)) return;
        var (_, ms) = CombatService.MovementEffectById(_data, pull.Effect);
        foreach (var p in Fighters(a))
            if (TrialLive(a, run) && Fighters(a).Contains(p) && MonsterService.Distance(p.Position.X, p.Position.Z, run.Boss.X, run.Boss.Z) > pull.StopMetres)
                await _combat.Effects.KnockPlayerAsync(p, run.Boss.X, run.Boss.Z, -pull.StopMetres, (int)run.Trial.Fail.Skill, pull.Effect, ms);
    }

    /// <summary>Each tick: a pair farther apart than the link allows is drawn together and its line turns red for a moment;
    /// the lines follow who is still tied.</summary>
    private async Task TrialLinksAsync(Attempt a, TrialRun run)
    {
        if (run.Over || run.Trial.Link is not { } link || run.Pairs.Count == 0) return;
        long now = _loop.NowMs;
        var (_, ms) = CombatService.MovementEffectById(_data, link.Effect);
        var fighters = Fighters(a);
        foreach (var pair in run.Pairs.Where(p => fighters.Contains(p.A) && fighters.Contains(p.B) && Linked(run, p) && now >= p.AgainMs
            && Stretched(p, link.Metres)).ToArray())
        {
            if (!TrialLive(a, run)) return; // ended meanwhile: its lines are cleared, draw none again
            if (!Tied(a, run, pair) || !Stretched(pair, link.Metres)) continue; // changed during an earlier pair's pull
            pair.AgainMs = now + ms + PacedMs(link.AgainMs);
            pair.RedMs = now + PacedMs(link.StretchedMs);
            // Toward the midpoint of where the server has them, each stopping the gap short of it.
            float mx = (pair.A.Position.X + pair.B.Position.X) / 2, mz = (pair.A.Position.Z + pair.B.Position.Z) / 2;
            await _combat.Effects.KnockPlayerAsync(pair.A, mx, mz, -link.Gap, (int)run.Trial.Fail.Skill, link.Effect, ms);
            if (!TrialLive(a, run)) return;
            if (!Tied(a, run, pair)) continue; // one fell or left meanwhile
            await _combat.Effects.KnockPlayerAsync(pair.B, mx, mz, -link.Gap, (int)run.Trial.Fail.Skill, link.Effect, ms);
            if (link.StretchedMs > 0) TrialLater(a, link.StretchedMs, () => TrialLive(a, run) ? SyncTethersAsync(run) : Task.CompletedTask);
        }
        if (TrialLive(a, run)) await SyncTethersAsync(run);
    }
}
