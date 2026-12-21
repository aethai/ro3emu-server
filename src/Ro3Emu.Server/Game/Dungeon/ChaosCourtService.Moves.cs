using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;
using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Chaos Court's moves. Each plays its rows' shows and ground warnings from the data and returns how long it keeps
/// the boss busy; how it resolves (who is hit, where, when) is (inferred) from the warnings' shapes and durations, the
/// rows' names and the banners. Rows the rotation does not use: "Make Statue Fire Laser" 6202501 (the tiered Statue
/// Laser rows hold the same show), Linear Laser 6203601 and Trigger Linear Laser 6203701 (no skill file and no effects
/// in the client).
/// </summary>
public sealed partial class ChaosCourtService
{
    // NPCConfig: Almagia (Kun), the notes, the jellyfish, the Field of Light, the music box's rings and pointer.
    private const int AlmagiaNpc = 6020005, NoteANpc = 6020013, NoteBNpc = 6020014, JellyfishNpc = 6020023, FieldNpc = 6020016;
    private static readonly int[] MusicBoxNpcs = [6020017, 6020018, 6020021];

    // SkillConfig S01_gve01_Stat3_*: transitions, hits, Kun's own skills.
    private const int FlyAway = 6208101, ReviveKun = 6207601, Bagpipe = 6200001, Piccolo = 6200401, StatueRectangle = 6200201;
    private const int SummonNotes = 6203301, NoteAExplosion = 6203401, NoteBExplosion = 6203501, Bubbles = 6202201, JellyfishAoe = 6207101;
    private const int MusicBox = 6204101, WaterPillar = 6204201, KunDive = 6202601, KunExhale = 6202701, KunAdsorb = 6202801, KunVortex = 6203001;
    private const int KunSpitAction = 6205101, KunSuckAction = 6205201, KunDiveAction = 6205301;

    /// <summary>Laser 6200101 is the beam's hit: its row has no _iScriptShow, so the client plays nothing for it. The show
    /// is the Statue Laser row's (_iScriptShow 62001, _iActionTime 3800: skill_62001's Skill3_1, the beam's start 6200106
    /// and its sound), and the beam is that show's entry 6200101, a line from the striking unit's DRoot to the struck
    /// player's DHandR.</summary>
    private const int Laser = 6200101, LaserBeam = 6200101;

    /// <summary>(inferred) A statue's beam: across the court (the statue rectangle's 98 m) and 8 m wide, fixed where its
    /// player stood as the show began, striking as it ends. The show's range 6200101-6200107 holds no ground warning, so
    /// none is sent.</summary>
    private const float LaserLength = 98f, LaserWidth = 8f;

    // EffectData warnings (m_kWarningRange): Piccolo's 5 m circle on its target, the statue's rectangle, the drum's disc and
    // rings, Kun's dive circle and vortex ring, the music box's water pillar.
    private const int PiccoloWarning = 6200402, StatueWarning = 6200202, KunDiveWarning = 6202603, VortexWarning = 6203007, PillarWarning = 6204116;
    private static readonly (int Warning, int Hit)[] DrumRings = [(6200604, 6200601), (6200605, 6200701), (6200607, 6200801)];

    // BuffConfig: the notes worn (6000102 "Transform into a Red Note", 6000303 "... Blue Note"), Kun's pull and push.
    private const int RedNoteBuff = 6000102, BlueNoteBuff = 6000303, BlackholePull = 6205201, PowerOfTide = 6205301;

    // ChatConfig.
    private const int ChatMemoryDone = 6200002, ChatJellyfish = 6200003, ChatBlackhole = 6200007, ChatTide = 6200008;
    private const int ChatRedNote = 4200003, ChatBlueNote = 4200004;
    /// <summary>"Ilmata has begun composing a movement ... @{1} more to go!": 4, 3, 2, 1 to go.</summary>
    private static readonly int[] ChatMemoryToGo = [6200006, 6200005, 6200004, 6200001];

    /// <summary>6208101's show hits (m_kAtkPoints 4.5 s, 7.32 s).</summary>
    private static readonly int[] FlyAwayHits = [4500, 7320];

    // (inferred) Pacing the data does not give.
    private const int MemoryStepMs = 1500, ReplayStepMs = 2000, NoteLifeMs = 15_000, JellyfishMs = 8000, FieldRadius = 7;
    private const int PulseMs = 3000, VortexPulses = 5, VortexPulseMs = 5000, PillarRounds = 8, PillarRoundMs = 5000, WaveLeadMs = 2000;
    private const float CourtEdge = 45f, BlackholeRadius = 11f, MemoryCircle = 15f, MemoryRingOuter = 50f;

    private delegate Task<int> Move(ChaosCourtService court, Attempt a, ChaosRun run);

    /// <summary>(inferred) Each phase's rotation, the rows' tiers as its versions.</summary>
    private static readonly Move[][] Rotations =
    [
        [
            (c, a, r) => c.PiccoloAsync(a, r, 6200401, 1), (c, a, r) => c.LaserAsync(a, r, 6205801), (c, a, r) => c.StatuesAsync(a, r, 6205501, 2),
            (c, a, r) => c.MemoryAsync(a, r, 6206501, 6206601, 2), (c, a, r) => c.RingDrumAsync(a, r, 6206101, 3, sweep: true),
            (c, a, r) => c.NotesAsync(a, r), (c, a, r) => c.KunSuckAsync(a, r), (c, a, r) => c.ShockwavesAsync(a, r, 6204001, together: true),
            (c, a, r) => c.BagpipeAsync(a, r),
        ],
        [
            (c, a, r) => c.PiccoloAsync(a, r, 6207701, 2), (c, a, r) => c.LaserAsync(a, r, 6205901), (c, a, r) => c.StatuesAsync(a, r, 6205601, 4),
            (c, a, r) => c.MemoryAsync(a, r, 6206701, 6206801, 3), (c, a, r) => c.RingDrumAsync(a, r, 6206201, 4, sweep: false),
            (c, a, r) => c.NotesAsync(a, r), (c, a, r) => c.JellyfishAsync(a, r), (c, a, r) => c.KunSpitAsync(a, r),
            (c, a, r) => c.BlinkAsync(a, r, 6207001), (c, a, r) => c.SpotlightAsync(a, r, 6204401, SpotlightLights),
            (c, a, r) => c.BlinkAsync(a, r, 6207201), (c, a, r) => c.ShockwavesAsync(a, r, 6203801, together: false),
            (c, a, r) => c.ShockwavesAsync(a, r, 6203901, together: true), (c, a, r) => c.BagpipeAsync(a, r),
        ],
        [
            (c, a, r) => c.PiccoloAsync(a, r, 6207801, 3), (c, a, r) => c.LaserAsync(a, r, 6206001), (c, a, r) => c.StatuesAsync(a, r, 6205701, 6),
            (c, a, r) => c.MemoryAsync(a, r, 6202301, 6202401, 4), (c, a, r) => c.RingDrumAsync(a, r, 6206301, 6, sweep: false),
            (c, a, r) => c.NotesAsync(a, r), (c, a, r) => c.BlinkAsync(a, r, 6207001), (c, a, r) => c.MusicBoxAsync(a, r),
            (c, a, r) => c.SpotlightAsync(a, r, 6206401, SpotlightLightsFew), (c, a, r) => c.BlinkAsync(a, r, 6207201),
            (c, a, r) => c.KunDiveAsync(a, r), (c, a, r) => c.ShockwavesAsync(a, r, 6207301, together: false),
            (c, a, r) => c.ShockwavesAsync(a, r, 6207401, together: true), (c, a, r) => c.KunVortexAsync(a, r), (c, a, r) => c.BagpipeAsync(a, r),
        ],
    ];

    private SkillEffectData? Effect(int id) => SkillEffectData.Find(_data.SkillTemplateTable("Lua_Config_EffectData"), id);
    private int WarningMs(int effect) => (int)((Effect(effect)?.WarningDuration ?? 2) * 1000);

    private static GameSession[] Shuffled(IEnumerable<GameSession> players, int count) =>
        [.. players.OrderBy(_ => Random.Shared.Next()).Take(count)];

    /// <summary>Piccolo (6200401, 6207701/6207801 for 2/3 players): a 5 m circle follows each marked player (6200402) and
    /// strikes where they stand when it ends.</summary>
    private async Task<int> PiccoloAsync(Attempt a, ChaosRun run, int skill, int count)
    {
        await ShowAsync(run.Boss, skill);
        var marked = Shuffled(Fighters(a), count);
        foreach (var s in marked) await WarnAsync(run.Boss, PiccoloWarning, skill, s.Position, 0, s.Role?.Id ?? 0);
        int warn = WarningMs(PiccoloWarning);
        float radius = Effect(PiccoloWarning)?.WarningRadius ?? 5;
        Step(a, run, warn, async () =>
        {
            foreach (var s in marked.Where(s => !s.Dead))
            {
                var (x, z) = RaidTrialsService.Where(s);
                await HitAsync(a, run.Boss, Piccolo, (_, at) => Distance(at.X, at.Z, x, z) <= radius);
            }
        });
        return Math.Max(SkillMs(skill), warn);
    }

    /// <summary>Statue Rectangle @{1} (6205501/6205601/6205701: 2/4/6 statues): each chosen statue marks the court before it
    /// (6200202, 98 x 15 m towards the centre) and the sonic blast (6200201) sweeps it.</summary>
    private async Task<int> StatuesAsync(Attempt a, ChaosRun run, int skill, int count)
    {
        await ShowAsync(run.Boss, skill);
        var centre = Centre(a);
        var chosen = run.Statues.Where(u => !u.Dead).OrderBy(_ => Random.Shared.Next()).Take(count).ToArray();
        var effect = Effect(StatueWarning);
        float length = Size(effect?.WarningLength, 98), width = Size(effect?.WarningWidth, 15);
        foreach (var statue in chosen)
            await WarnAsync(statue, StatueWarning, skill, statue.Pos, AngleTo(statue.X, statue.Z, centre.X, centre.Z), statue.Uid);
        int warn = WarningMs(StatueWarning);
        Step(a, run, warn, async () =>
        {
            foreach (var statue in chosen)
            {
                float face = AngleTo(statue.X, statue.Z, centre.X, centre.Z);
                await HitAsync(a, statue, StatueRectangle, (_, at) => InRect(statue.X, statue.Z, face, length, width, at.X, at.Z));
            }
        });
        return Math.Max(SkillMs(skill), warn);
    }

    /// <summary>Statue Laser @{1} (6205801/6205901/6206001, _kLogicData [2/4/6, 122]: as many statues, like Statue
    /// Rectangle's [2/4/6, 123]): the boss's show, and each chosen statue fires across the court at a fighter (inferred:
    /// a random one each, where they stood; the 122 is not read).</summary>
    private async Task<int> LaserAsync(Attempt a, ChaosRun run, int skill)
    {
        var fighters = Fighters(a);
        if (fighters.Length == 0) return 0;
        int count = (int)(SkillConfig.Get(_data, skill)?.LogicData.FirstOrDefault(1L) ?? 1);
        await ShowAsync(run.Boss, skill);
        var beams = run.Statues.Where(u => !u.Dead).OrderBy(_ => Random.Shared.Next()).Take(count)
            .Select(statue => (Statue: statue, Face: Aim(statue, fighters[Random.Shared.Next(fighters.Length)]))).ToArray();
        int ms = SkillMs(skill);
        Step(a, run, ms, async () =>
        {
            foreach (var (statue, face) in beams)
                await HitAsync(a, statue, Laser, (_, at) => InRect(statue.X, statue.Z, face, LaserLength, LaserWidth, at.X, at.Z), LaserBeam);
        });
        return ms;
    }

    private static float Aim(MonsterUnit from, GameSession at)
    {
        var (x, z) = RaidTrialsService.Where(at);
        return AngleTo(from.X, from.Z, x, z);
    }

    /// <summary>A size of the warning, or the one its description gives when the row has none.</summary>
    private static float Size(double? value, float fallback) => value is > 0 ? (float)value.Value : fallback;

    private static bool InRect(float x, float z, float face, float length, float width, float px, float pz)
    {
        var (forward, side) = CombatEffectsService.FacingOffset(px - x, pz - z, face);
        return forward >= -0.5 && forward <= length && Math.Abs(side) <= width / 2;
    }

    /// <summary>The ring drum around the boss: the disc 0-15 m and the rings 15-30 and 30-50 m (6200604/6200605/6200607,
    /// hits 6200601/6200701/6200801). Continuous Ring Drum (6206101) sweeps them outwards; Strike Ring Drum 4/6 Times
    /// (6206201/6206301) strikes one at a time at random.</summary>
    private async Task<int> RingDrumAsync(Attempt a, ChaosRun run, int skill, int strikes, bool sweep)
    {
        await ShowAsync(run.Boss, skill);
        int step = 0;
        for (int i = 0; i < strikes; i++)
        {
            var (warning, hit) = DrumRings[sweep ? i % DrumRings.Length : Random.Shared.Next(DrumRings.Length)];
            var at = run.Boss.Pos;
            Step(a, run, step, () => WarnAsync(run.Boss, warning, skill, at));
            int warn = WarningMs(warning);
            Step(a, run, step + warn, () => HitRingAsync(a, run.Boss, hit, at, Effect(warning)));
            step += warn;
        }
        return Math.Max(SkillMs(skill), step);
    }

    private Task HitRingAsync(Attempt a, MonsterUnit caster, int skill, Vec3 at, SkillEffectData? shape)
    {
        float inner = shape is { WarningShape: 5 } ring ? ring.WarningInnerRadius : 0;
        float outer = shape is { WarningShape: 5 } r ? r.WarningOuterRadius : shape?.WarningRadius ?? 0;
        return HitAsync(a, caster, skill, (_, p) => Distance(p.X, p.Z, at.X, at.Z) is var d && d >= inner && d <= outer);
    }

    /// <summary>The memory game: one floor mark (6200701 a half of the court, 6200703 the centre, 6200702 the ring) a step
    /// with its countdown banner, "The movement is complete!" (6200002), then the same marks strike in the order shown
    /// (Memory Game Damage1 6201501-6201801 with their halves' angles 0/180/90/270, Damage2 6201901, Damage3 6202001, the
    /// floor's damage effects 6200704-6200706). Sequence length: 2, 3, 4 (6206501, 6206701, 6202301).</summary>
    private async Task<int> MemoryAsync(Attempt a, ChaosRun run, int skill, int strike, int steps)
    {
        await ShowAsync(run.Boss, skill);
        var centre = Centre(a);
        var marks = MemoryMarks.OrderBy(_ => Random.Shared.Next()).Take(steps).ToArray();
        for (int i = 0; i < marks.Length; i++)
        {
            var mark = marks[i];
            int toGo = marks.Length - i;
            Step(a, run, i * MemoryStepMs, async () =>
            {
                if (toGo <= ChatMemoryToGo.Length) await SayAsync(a, ChatMemoryToGo[toGo - 1]);
                await GfxAsync(run.Boss, mark.Mark, skill, centre, mark.Angle);
            });
        }
        int replay = Math.Max(SkillMs(skill), marks.Length * MemoryStepMs);
        Step(a, run, replay, async () =>
        {
            await SayAsync(a, ChatMemoryDone);
            if (SkillConfig.Get(_data, strike) != null) await ShowAsync(run.Boss, strike);
        });
        for (int i = 0; i < marks.Length; i++)
        {
            var mark = marks[i];
            Step(a, run, replay + (i + 1) * ReplayStepMs, async () =>
            {
                await GfxAsync(run.Boss, mark.Fall, skill, centre, mark.Angle);
                await HitAsync(a, run.Boss, mark.Hit, (_, p) => InMemoryMark(mark, centre, p.X, p.Z));
            });
        }
        return replay + (marks.Length + 1) * ReplayStepMs;
    }

    private enum MarkShape { Half, Circle, Ring }

    private readonly record struct MemoryMark(MarkShape Shape, float Angle, int Mark, int Fall, int Hit);

    private static readonly MemoryMark[] MemoryMarks =
    [
        new(MarkShape.Half, 0, 6200701, 6200704, 6201501), new(MarkShape.Half, 180, 6200701, 6200704, 6201601),
        new(MarkShape.Half, 90, 6200701, 6200704, 6201701), new(MarkShape.Half, 270, 6200701, 6200704, 6201801),
        new(MarkShape.Circle, 0, 6200703, 6200705, 6201901), new(MarkShape.Ring, 0, 6200702, 6200706, 6202001),
    ];

    private static bool InMemoryMark(MemoryMark mark, Vec3 centre, float x, float z) => mark.Shape switch
    {
        MarkShape.Half => CombatEffectsService.FacingOffset(x - centre.X, z - centre.Z, mark.Angle).Forward >= 0,
        MarkShape.Circle => Distance(x, z, centre.X, centre.Z) <= MemoryCircle,
        _ => Distance(x, z, centre.X, centre.Z) is var d && d >= MemoryCircle && d <= MemoryRingOuter,
    };

    /// <summary>Summon Notes (6203301): a red note and a blue note (6020013/6020014) at two bubble points, and half the
    /// guild wears each colour (6000102 / 6000303). "Quickly head to the red note with your allies and destroy it!!!" /
    /// "Hurry to the blue note ... dispel it!!!" (4200003/4200004): only its colour hurts a note, and a note still standing
    /// after the banner's 15 s bursts over the whole court (Note A/B Explosion 6203401/6203501).</summary>
    private async Task<int> NotesAsync(Attempt a, ChaosRun run)
    {
        await ShowAsync(run.Boss, SummonNotes);
        var points = BubblePoints(a);
        if (points.Length < 2) return SkillMs(SummonNotes);
        var red = await SpawnAsync(a, run, NoteANpc, points[0], fights: true);
        var blue = await SpawnAsync(a, run, NoteBNpc, points[1], fights: true);
        foreach (var note in new[] { red, blue }.OfType<MonsterUnit>())
        {
            note.StaysOutOfBattle = true;
            run.Summoned.Add(note);
        }
        await DressNotesAsync(a, run);
        await SayAsync(a, ChatRedNote);
        await SayAsync(a, ChatBlueNote);
        Step(a, run, NoteLifeMs, async () =>
        {
            if (red is { Dead: false }) await BurstAsync(a, run, red, NoteAExplosion);
            if (blue is { Dead: false }) await BurstAsync(a, run, blue, NoteBExplosion);
            await UndressNotesAsync(a, run);
        });
        return SkillMs(SummonNotes) + NoteLifeMs;
    }

    private async Task DressNotesAsync(Attempt a, ChaosRun run)
    {
        var all = Shuffled(Fighters(a), int.MaxValue);
        for (int i = 0; i < all.Length; i++)
        {
            if (!Live(a, run)) return; // the fight ended while the others were dressed
            var s = all[i];
            (i % 2 == 0 ? run.Red : run.Blue).Add(s);
            await GiveBuffAsync(a, s, i % 2 == 0 ? RedNoteBuff : BlueNoteBuff, (int)PacedMs(NoteLifeMs), run.Boss.Uid);
        }
    }

    private async Task UndressNotesAsync(Attempt a, ChaosRun run)
    {
        GameSession[] red = [.. run.Red], blue = [.. run.Blue];
        run.Red.Clear();
        run.Blue.Clear();
        foreach (var s in red) await TakeBuffAsync(a, s, RedNoteBuff);
        foreach (var s in blue) await TakeBuffAsync(a, s, BlueNoteBuff);
    }

    /// <summary>A buff for a player still in the room: one who left while the script waited belongs to another map's loop.</summary>
    private Task GiveBuffAsync(Attempt a, GameSession s, int config, int ms, long source) =>
        Present(a).Contains(s) ? buffs.AddAsync(s, config, ms, source) : Task.CompletedTask;

    /// <summary>Takes the buff off, on the loop of the map a player who left is on now.</summary>
    private Task TakeBuffAsync(Attempt a, GameSession s, int config)
    {
        if (Present(a).Contains(s)) return RemoveAsync();
        _loop.PostRuntimeOn(s, RemoveAsync, "chaos court buff");
        return Task.CompletedTask;

        async Task RemoveAsync()
        {
            foreach (var buff in s.Buffs.Where(b => b.ConfigId == config).ToArray()) await buffs.RemoveAsync(s, buff);
        }
    }

    private async Task BurstAsync(Attempt a, ChaosRun run, MonsterUnit note, int skill)
    {
        await ShowAsync(note, skill);
        await HitAllAsync(a, run, note, skill);
        if (!a.Room.Closed && a.Room.Monsters.Contains(note)) await _instances.RemoveMonsterAsync(a.Room, note);
        run.Summoned.Remove(note);
    }

    /// <summary>A note takes damage only from its colour's wearers. (inferred) Like the raid trials' damage rules this sees
    /// the players' own casts (CombatService.DamageAdjusters); damage over time and pets are not held back.</summary>
    private long NoteDamage(GameSession s, MonsterUnit m, JsonElement row, DamageHitResult hit, long damage)
    {
        if (m.Template.NpcId is not (NoteANpc or NoteBNpc) || DungeonService.Active(s) is not { } a || !_runs.TryGetValue(a, out var run)) return damage;
        return (m.Template.NpcId == NoteANpc ? run.Red : run.Blue).Contains(s) ? damage : 0;
    }
}
