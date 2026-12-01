using Ro3Emu.Server.Maps;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

using static Ro3Emu.Server.Game.RaidTrialGeometry;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Sweeping objects that come in waves (raid-trials.json "waves"; Mistress's marching hornet rows, which a recording of
/// the live game shows on the field for about 20 s in several waves). The first wave is the trial's own draw; every
/// <c>everyMs</c> after it the object's places are drawn again and the new rows sweep across, each wave gone once it is
/// across. Inferred: the number of waves, their pace and crossing time.
/// </summary>
public sealed partial class RaidTrialsService
{
    /// <summary>When a placed sweeping object walks: over its wave's crossing, or (0, 0) for the whole window.</summary>
    private (long Start, long End) SweepTimes(ReconstructedDungeons.TrialObject spec) => spec.Waves is { } waves
        ? (_loop.NowMs, _loop.NowMs + Math.Max(1, PacedMs(waves.CrossMs))) : (0, 0);

    private void StartWaves(Attempt a, TrialRun run, ReconstructedDungeons.TrialObject spec, ReconstructedDungeons.TrialWaves waves)
    {
        var first = run.Objects.Where(o => ReferenceEquals(o.Spec, spec)).ToArray();
        TrialLater(a, waves.CrossMs, () => ClearWaveAsync(a, run, first));
        for (int wave = 1; wave < waves.Count; wave++)
        {
            // Its clock runs from when it is due, not from when the callback got to it: a late one still crosses in time.
            long start = run.StartedAtMs + PacedMs(wave * waves.EveryMs);
            TrialLater(a, wave * waves.EveryMs, () => NextWaveAsync(a, run, spec, waves, start));
        }
    }

    /// <summary>A wave across: its last stretch is judged, then its rows are gone.</summary>
    private async Task ClearWaveAsync(Attempt a, TrialRun run, TrialUnit[] wave)
    {
        if (!TrialLive(a, run)) return;
        AdvanceSweeps(run);
        await TrialSweepOutcomesAsync(a, run);
        if (!TrialLive(a, run)) return;
        foreach (var o in wave.Where(o => !o.Gone))
        {
            o.Gone = true;
            await _instances.RemovePropAsync(a.Room, o.Unit);
        }
    }

    /// <summary>A fresh draw of the object's places sweeps across.</summary>
    private async Task NextWaveAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialObject spec, ReconstructedDungeons.TrialWaves waves,
        long start)
    {
        long end = start + Math.Max(1, PacedMs(waves.CrossMs));
        if (!TrialLive(a, run) || _catalog.Map(a.Plan.SceneEntry) is not { } map || spec.Lane is not { } lane) return;
        var fighters = Fighters(a);
        var places = TrialPlaces(map, spec.Place, run.Boss, fighters, run.Marked);
        int wanted = Math.Min(places.Count, WantedPlaces(spec.Place, fighters.Length, places.Count));
        var wave = new List<TrialUnit>();
        foreach (var place in places.OrderBy(_ => Random.Shared.Next()).Take(wanted))
        {
            if (!TrialLive(a, run)) break;
            var unit = await AddTrialPropAsync(a, spec.Npcs[0], map.Grounded(place), spec.Buffs);
            if (unit == null) continue;
            if (!TrialLive(a, run))
            {
                await _instances.RemovePropAsync(a.Room, unit);
                break;
            }
            var o = new TrialUnit { Unit = unit, Spec = spec, SweepStartMs = start, SweepEndMs = end };
            run.Objects.Add(o);
            wave.Add(o);
            await StartSweepAsync(run, unit, lane.Length, start, end);
        }
        TrialLater(a, (int)Math.Max(0, (end - _loop.NowMs) * waves.CrossMs / Math.Max(1, end - start)), () => ClearWaveAsync(a, run, [.. wave]));
    }
}
