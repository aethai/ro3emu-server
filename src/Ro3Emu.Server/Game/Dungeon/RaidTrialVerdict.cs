using Ro3Emu.Server.Maps;
using Rule = Ro3Emu.Server.Game.ReconstructedDungeons.TrialRule;

using static Ro3Emu.Server.Game.RaidTrialGeometry;

namespace Ro3Emu.Server.Game;

/// <summary>The raid trials' verdict when a window closes (RaidTrialsService.EndTrialAsync): who passed and who failed
/// each rule. A pure function of the run and the players' places.</summary>
internal static class RaidTrialVerdict
{
    /// <summary>The verdict: the players who passed, those who failed, and whether the party as a whole failed.</summary>
    internal static (List<GameSession> Passed, List<GameSession> Failing, bool PartyFailed) Judge(ReconstructedDungeons.RaidTrial trial,
        TrialRun run, MonsterUnit boss, IReadOnlyList<GameSession> fighters)
    {
        var objects = run.Objects.Where(o => !o.Gone && !o.Pickup).ToArray();
        static (float X, float Z) At(GameSession p) => RaidTrialsService.Where(p);
        bool Inside(GameSession p, TrialUnit o) => InTrialArea(o, trial.Radius, At(p).X, At(p).Z);
        bool Matches(GameSession p, TrialUnit o) => !o.Spec.Match || o.Color < 0 || RaidTrialsService.ColorOf(p, trial) == o.Color;
        bool Carrier(GameSession p) => trial.Carry.Buff > 0 && p.Buffs.Any(b => b.ConfigId == trial.Carry.Buff && b.ExpireMs > p.NowMs);
        bool IsMarked(GameSession p) => run.Marked.Contains(p.Role!.Id);
        var failing = new List<GameSession>();
        bool party = false;
        switch (trial.Rule)
        {
            case Rule.Stand:
                failing.AddRange(fighters.Where(p => !objects.Any(o => Inside(p, o) && Matches(p, o))));
                break;
            case Rule.Avoid:
                // A sweeping, hunting, or spinning object has judged as it went: those it caught fail, wherever they stand now.
                failing.AddRange(fighters.Where(p => run.Swept.Contains(p) || objects.Any(o => !o.Spec.Sweep && o.Spec.Chase == null && o.Spec.Spin == null && Inside(p, o))));
                break;
            case Rule.Shelter:
                failing.AddRange(fighters.Where(p => !objects.Any(o => Sheltered(boss.X, boss.Z, o.Unit.X, o.Unit.Z, At(p).X, At(p).Z,
                    trial.Width, trial.Depth))));
                break;
            case Rule.Guard:
                failing.AddRange(fighters.Where(p => IsMarked(p) && !fighters.Any(g => Carrier(g)
                    && MonsterService.Distance(At(g).X, At(g).Z, At(p).X, At(p).Z) <= trial.Radius)));
                break;
            case Rule.Spread:
                foreach (var p in fighters.Where(IsMarked))
                {
                    var near = fighters.Where(o => !ReferenceEquals(o, p)
                        && MonsterService.Distance(At(o).X, At(o).Z, At(p).X, At(p).Z) <= trial.Radius).ToArray();
                    if (near.Length == 0) continue;
                    failing.AddRange(near.Prepend(p).Where(x => !failing.Contains(x)));
                }
                break;
            case Rule.Occupy:
                party = objects.Any(o => !fighters.Any(p => Inside(p, o) && Matches(p, o)));
                break;
            case Rule.Collect:
            case Rule.Compose:
                party = objects.Length > 0;
                break;
            case Rule.Kill:
                party = !RaidTrialsService.KillSolved(run);
                break;
            case Rule.Carry:
                party = !run.Objects.All(o => o.Gone) || run.Objects.Count == 0;
                break;
            case Rule.Charge:
                // Each charge judged its lane as it ran (RaidTrialsService.Charge): those it caught are in run.Swept.
                failing.AddRange(fighters.Where(run.Swept.Contains));
                break;
            case Rule.Lure:
                party = objects.Length > 0 && !objects.Any(o => InTrialArea(o, trial.Radius, boss.X, boss.Z));
                break;
        }
        return ([.. fighters.Where(p => !failing.Contains(p))], failing, party);
    }
}
