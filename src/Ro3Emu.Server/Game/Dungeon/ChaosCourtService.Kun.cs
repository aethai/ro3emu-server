using Ro3Emu.Server.Maps;
using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Chaos Court's moves with Almagia (Kun), the jellyfish, the harp's shockwaves, the music box and the bagpipe. The
/// boss's "Boss Action" rows (6205101-6205301, its summoning show) set Kun to a state, and Kun plays its own row in it;
/// ChatConfig 6200007/6200008 name the blackhole in the centre and the push to the edge.
/// </summary>
public sealed partial class ChaosCourtService
{
    /// <summary>Kun Sucks In Players (6205201 → 6202801, 18.1 s): "Watch out for the Blackhole in the center" (6200007).
    /// (inferred) Everyone is pulled ("Blackhole Pull" 6205201) and Kun's hit takes who stands in the centre every pulse.</summary>
    private Task<int> KunSuckAsync(Attempt a, ChaosRun run) => KunPulsesAsync(a, run, KunSuckAction, KunAdsorb, ChatBlackhole,
        BlackholePull, (centre, x, z) => Distance(x, z, centre.X, centre.Z) <= BlackholeRadius);

    /// <summary>Kun Spits Out Players (6205101 → 6202701, 15.4 s): "Don't get pushed to the edge of the area!" (6200008).
    /// (inferred) Everyone is pushed ("Power of Tide" 6205301) and the tide takes who is at the edge every pulse.</summary>
    private Task<int> KunSpitAsync(Attempt a, ChaosRun run) => KunPulsesAsync(a, run, KunSpitAction, KunExhale, ChatTide,
        PowerOfTide, (centre, x, z) => Distance(x, z, centre.X, centre.Z) >= CourtEdge);

    private async Task<int> KunPulsesAsync(Attempt a, ChaosRun run, int action, int skill, int chat, int buff,
        Func<Romsg.Vec3, float, float, bool> caught)
    {
        if (run.Almagia is not { } kun) return 0;
        await ShowAsync(run.Boss, action);
        await ShowAsync(kun, skill);
        await SayAsync(a, chat);
        int ms = SkillMs(skill);
        foreach (var s in Fighters(a)) await buffs.AddAsync(s, buff, (int)PacedMs(ms), kun.Uid);
        var centre = Centre(a);
        for (int at = PulseMs; at <= ms; at += PulseMs)
            Step(a, run, at, () => HitAsync(a, kun, skill, (_, p) => caught(centre, p.X, p.Z)));
        return Math.Max(SkillMs(action), ms);
    }

    /// <summary>Kun Dives (6205301 → 6202601, 8.3 s): (inferred) a 5 m circle (6202603) under three players, then the dive.</summary>
    private async Task<int> KunDiveAsync(Attempt a, ChaosRun run)
    {
        if (run.Almagia is not { } kun) return 0;
        await ShowAsync(run.Boss, KunDiveAction);
        await ShowAsync(kun, KunDive);
        float radius = Effect(KunDiveWarning)?.WarningRadius ?? 5;
        int warn = WarningMs(KunDiveWarning);
        foreach (var s in Shuffled(Fighters(a), 3))
        {
            var at = s.Position.Clone();
            await WarnAsync(kun, KunDiveWarning, KunDive, at);
            Step(a, run, warn, () => HitAsync(a, kun, KunDive, (_, p) => Distance(p.X, p.Z, at.X, at.Z) <= radius));
        }
        return Math.Max(SkillMs(KunDiveAction), SkillMs(KunDive));
    }

    /// <summary>Kun Water Vortex (6203001, 28.5 s): (inferred) the ring 20-45 m round the centre (6203007) strikes in pulses.</summary>
    private async Task<int> KunVortexAsync(Attempt a, ChaosRun run)
    {
        if (run.Almagia is not { } kun) return 0;
        await ShowAsync(kun, KunVortex);
        var centre = Centre(a);
        int warn = WarningMs(VortexWarning);
        for (int i = 0; i < VortexPulses; i++)
        {
            int at = i * VortexPulseMs;
            Step(a, run, at, () => WarnAsync(kun, VortexWarning, KunVortex, centre));
            Step(a, run, at + warn, () => HitRingAsync(a, kun, KunVortex, centre, Effect(VortexWarning)));
        }
        return SkillMs(KunVortex);
    }

    /// <summary>Send Stage Message: Bubble (6202201): "Ilmata has summoned Nebula Jellyfish! Hurry into the Safe Zone!"
    /// (6200003). (inferred) Three jellyfish (6020023) and three Fields of Light (6020016) come at the bubble points; when
    /// the banner's 8 s are over each jellyfish still there sings its requiem (6207101) at whoever is not in a field
    /// ("Sonic Barrier Field": "will not take damage from Jellyfish Requiem"), and the court is cleared (6208001).</summary>
    private async Task<int> JellyfishAsync(Attempt a, ChaosRun run)
    {
        await ShowAsync(run.Boss, Bubbles);
        await SayAsync(a, ChatJellyfish);
        var points = BubblePoints(a);
        var jellyfish = new List<MonsterUnit>();
        var fields = new List<MonsterUnit>();
        for (int i = 0; i < points.Length && i < 6; i++)
            if (await SpawnAsync(a, run, i % 2 == 0 ? JellyfishNpc : FieldNpc, points[i], fights: i % 2 == 0) is { } unit)
            {
                (i % 2 == 0 ? jellyfish : fields).Add(unit);
                run.Summoned.Add(unit);
            }
        Step(a, run, JellyfishMs, async () =>
        {
            foreach (var jelly in jellyfish.Where(j => !j.Dead))
            {
                await ShowAsync(jelly, JellyfishAoe);
                await HitAsync(a, jelly, JellyfishAoe, (_, p) => !fields.Any(f => Distance(p.X, p.Z, f.X, f.Z) <= FieldRadius));
            }
            foreach (var unit in jellyfish.Concat(fields).Where(u => !a.Room.Closed && a.Room.Monsters.Contains(u)))
            {
                await _instances.RemoveMonsterAsync(a.Room, unit);
                run.Summoned.Remove(unit);
            }
        });
        return Math.Max(SkillMs(Bubbles), JellyfishMs + SkillMs(JellyfishAoe));
    }

    /// <summary>The harp's shockwaves (Four Sequential 6203801, Eight Consecutive 6207301: (count, interval ms) in their
    /// _kLogicData): (inferred) waves over the whole court that Lope jumps, as Almagia's are in the Temple of Melody (the
    /// guild's chat in a recording: "can double jump"); the Lope button is out for them.</summary>
    private async Task<int> ShockwavesAsync(Attempt a, ChaosRun run, int skill, int count, int intervalMs)
    {
        int ms = WaveLeadMs + count * intervalMs + 1000;
        await _scripted.OpenLopeWindowAsync(a, (int)PacedMs(ms));
        await ShowAsync(run.Boss, skill);
        for (int i = 0; i < count; i++)
            Step(a, run, WaveLeadMs + i * intervalMs, () => HitAsync(a, run.Boss, skill, (s, _) => !_scripted.InLopeAir(s)));
        return Math.Max(SkillMs(skill), ms);
    }

    /// <summary>Music Box (6204101, 46.5 s): the roulette's rings and pointer (6020017/6020018/6020021) turn over the
    /// centre; (inferred) meanwhile water pillars (6204201) rise under three players a round, each warned by a 7 m circle
    /// (6204116).</summary>
    private async Task<int> MusicBoxAsync(Attempt a, ChaosRun run)
    {
        await ShowAsync(run.Boss, MusicBox);
        if (Point(a, CentrePoint) is { } centre)
            foreach (int npc in MusicBoxNpcs)
                if (await SpawnAsync(a, run, npc, centre, fights: false) is { } unit) run.Summoned.Add(unit);
        float radius = Effect(PillarWarning)?.WarningRadius ?? 7;
        int warn = WarningMs(PillarWarning);
        for (int round = 0; round < PillarRounds; round++)
            Step(a, run, round * PillarRoundMs, async () =>
            {
                foreach (var s in Shuffled(Fighters(a), 3))
                {
                    var at = s.Position.Clone();
                    await WarnAsync(run.Boss, PillarWarning, MusicBox, at);
                    Step(a, run, warn, () => HitAsync(a, run.Boss, WaterPillar, (_, p) => Distance(p.X, p.Z, at.X, at.Z) <= radius));
                }
            });
        int ms = SkillMs(MusicBox);
        Step(a, run, ms, async () =>
        {
            foreach (var unit in run.Summoned.Where(u => MusicBoxNpcs.Contains(u.Template.NpcId)).ToArray())
            {
                if (!a.Room.Closed && a.Room.Monsters.Contains(unit)) await _instances.RemoveMonsterAsync(a.Room, unit);
                run.Summoned.Remove(unit);
            }
        });
        return ms;
    }

    /// <summary>Bagpipe Sound Blade (6200001, its show's hit at 2.83 s, _iTargetMax 10): (inferred) the ten nearest within
    /// <see cref="BagpipeReach"/> of the boss.</summary>
    private async Task<int> BagpipeAsync(Attempt a, ChaosRun run)
    {
        await ShowAsync(run.Boss, Bagpipe);
        var boss = run.Boss;
        Step(a, run, BagpipeHitMs, () =>
        {
            var near = Fighters(a).Select(s => (s, d: Distance(s.Position.X, s.Position.Z, boss.X, boss.Z)))
                .Where(t => t.d <= BagpipeReach).OrderBy(t => t.d).Take(BagpipeTargets).Select(t => t.s).ToHashSet();
            return HitAsync(a, boss, Bagpipe, (s, _) => near.Contains(s));
        });
        return SkillMs(Bagpipe);
    }

    private const int BagpipeHitMs = 2833, BagpipeTargets = 10;
    private const float BagpipeReach = 30f;
}
