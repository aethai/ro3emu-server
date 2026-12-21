using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// What the Temple of Melody sends across its floor, for the rows that have no area of their own: the blow is the bullet's.
/// Circling Fins (TenChallengeHandbookIDConfig 1000101: many fins swim outward around the
/// field and deal minor damage on touch): what Ilmata's four Bagpipe Sound Blades (S01_gve01_skill02_1 to _4) send out.
/// <list type="bullet">
/// <item>A fin is NPCConfig 6000003 ("fish fin bullet"), UnitConfig 91003: 7 m/s. Its lane is the family's warning,
/// Lua_Config_EffectData 6002001 (70 x 3 m, 1.5 s) for the first two rows and 6002201 (60 x 3 m, 2 s) for the last two.</item>
/// <item>It leaves on the show's blow, the second bagpipe animation: 3.53 s into show 60020, 2.53 s into 60022.</item>
/// <item>Triangular follows the sides of the triangle that the scene editor's "fin points" 78 and 79 are two corners of: 120
/// degrees apart and 36 m from the arena's middle, so a side is 62 m, the length of its warning.</item>
/// <item>Square Formation starts on the scene's points 71-74 ("2-4 square sound blade" left, upper middle, right and lower
/// start).</item>
/// </list>
/// Incoming Wave (1000103: "sending waves forth from the temple throne ... Lope to evade the waves"): Almagia's Kun Water
/// Wall (S01_gve01kun_skill03_1), NPCConfig 6000007 ("water wall bullet"), UnitConfig 91007, 7 m/s, from the scene's five
/// "water wall" points 21-25 at the show's blow, 7.67 s in.
/// Tidal Resonance (1000105: "Almakia circles the field and gathers waves ... within the space inside the waves"): her Kun
/// Water Vortex (S01_gve01kun_skill04_1), the ring of EffectData 6024003, 20 to 45 m around her, warned 2.5 s.
/// (inferred) A wall is as wide as its points are apart, so the row leaves no gap, and it crosses the arena; the vortex
/// strikes its ring every 5 s, as the Chaos Court's does.
/// (inferred) How many fins a row sends, the first two shapes (a ring; three rings, each turned), the third corner of the
/// triangle, the 10 m between the square's lanes (the spacing of the scene's water columns, points 26-42), which pair of
/// sides starts first, that Easy's row sends the first pair only, and a second warning on a lane longer than one (the
/// scene's points 80-82 set the outermost lanes' warnings further in; every lane is warned whole here): the script
/// (KunBenBoss_GVE) is server-only. A touch deals the row's own damage, once per player for the fins that start together.
/// </summary>
internal sealed class MelodyBulletsService(DungeonService dungeons, World world, CombatService combat, MonsterService monsters, Func<long> nextActorUid)
{
    private readonly GameLoop _loop = dungeons.Loop;

    private const string Family = "S01_gve01_skill02_", SquareStem = Family + "4", SquareEasyLogic = SquareStem + "_2";
    internal const string WaterWallStem = "S01_gve01kun_skill03_1", VortexStem = "S01_gve01kun_skill04_1";
    private const int FinNpc = 6000003, LongWarning = 6002001, ShortWarning = 6002201;
    private const int LongWarningMs = 1500, ShortWarningMs = 2000, FirstShowBlowMs = 3533, SecondShowBlowMs = 2533;
    private const float LongLane = 70, ShortLane = 60, FinHalfWidth = 1.5f, BulletSpeed = 7;
    private const int WallNpc = 6000007, VortexWarning = 6024003, VortexWarningMs = 2500;
    private const float VortexInner = 20, VortexOuter = 45;

    /// <summary>When the water walls leave the throne, on the row's show (60230), and how long they swim.</summary>
    internal const int WallBlowMs = 7667, WallSwimMs = 13_800;
    private const long ArenaMiddlePoint = 20;

    // (inferred)
    private const int RingFins = 12, SpinFins = 8, SpinRings = 3, SpinEveryMs = 1000, FileFins = 3, SecondPairMs = 2000, TickMs = 200, VortexPulses = 5, VortexPulseMs = 5000;
    private const float SquareSpacing = 10, SquareReach = 41, FileSpacing = 5, WallHalfWidth = 11.5f, StrikeDepth = 1.5f;

    /// <summary>A lane: where its bullet starts, how far it swims and how wide it is to each side.</summary>
    internal sealed record Lane(float X, float Z, float Face, float Length, float HalfWidth = FinHalfWidth)
    {
        internal Vec3 At(float along, float y)
        {
            var (dx, dz) = Ahead(Face);
            return new Vec3 { X = X + dx * along, Y = y, Z = Z + dz * along };
        }

        /// <summary>Where warnings of <paramref name="length"/> m begin so that they cover the lane.</summary>
        internal IEnumerable<float> Warnings(float length) => Length > length ? [0, Length - length] : [0];
    }

    /// <summary>Lanes that start together, <paramref name="AtMs"/> after the row's first blow.</summary>
    internal sealed record Volley(int AtMs, Lane[] Lanes);

    private sealed record Fin(SceneActorUnit Unit, Lane Lane, HashSet<long> Struck);

    /// <summary>A cast: the row, its caster, who strikes (the boss: Almagia leaves before her walls are across), the cast's
    /// serial, its bullet's NPC and whether the try it began in is still on.</summary>
    private sealed record Cast(Attempt Attempt, MonsterUnit Caster, MonsterUnit Boss, BossSkill Skill, long Serial, int Npc, Func<bool> Live, float Height);

    /// <summary>The row is one of these: its bullets are on their way, and it has no blow of its own.</summary>
    internal bool Play(Attempt a, MonsterUnit caster, MonsterUnit boss, BossSkill skill, Func<bool> live)
    {
        bool Is(string stem) => skill.Logic.StartsWith(stem, StringComparison.OrdinalIgnoreCase);
        if (dungeons.Catalog.ScenePoint(a.Plan.SceneEntry, ArenaMiddlePoint) is not { } middle) return false;
        var cast = new Cast(a, caster, boss, skill, caster.BossSkills?.CastSerial ?? 0, Is(WaterWallStem) ? WallNpc : FinNpc, live, middle.Y);
        if (Is(Family) && caster == boss) SendFins(cast);
        else if (Is(WaterWallStem)) Later(cast, WallBlowMs, () => LaunchAsync(cast, new Volley(0, Walls(id => dungeons.Catalog.ScenePoint(a.Plan.SceneEntry, id)))));
        else if (Is(VortexStem)) Vortex(cast);
        else return false;
        return true;
    }

    private void SendFins(Cast cast)
    {
        var (a, boss, skill) = (cast.Attempt, cast.Caster, cast.Skill);
        bool first = skill.Logic.Length > Family.Length && skill.Logic[Family.Length] is '1' or '2';
        int blow = first ? FirstShowBlowMs : SecondShowBlowMs, warned = first ? LongWarningMs : ShortWarningMs;
        foreach (var volley in Volleys(skill.Logic, boss.X, boss.Z, boss.Face, id => dungeons.Catalog.ScenePoint(a.Plan.SceneEntry, id)))
        {
            Later(cast, blow + volley.AtMs - warned, () => WarnAsync(cast, volley, first ? LongWarning : ShortWarning, first ? LongLane : ShortLane));
            Later(cast, blow + volley.AtMs, () => LaunchAsync(cast, volley));
        }
    }

    /// <summary>The water walls, side by side from the throne to the lower end of the arena.</summary>
    internal static Lane[] Walls(Func<long, MapPoint?> point) => point(74) is not { } lower ? []
        : [.. Enumerable.Range(21, 5).Select(id => point(id)).OfType<MapPoint>().Select(p => new Lane(p.X, p.Z, p.Face, lower.Z - p.Z, WallHalfWidth))];

    /// <summary>The ring around Almagia, warned and struck in pulses.</summary>
    private void Vortex(Cast cast)
    {
        var at = cast.Caster.Pos;
        for (int i = 0; i < VortexPulses; i++)
        {
            Later(cast, i * VortexPulseMs, () => combat.Effects.PlayWarningRangeAsync(cast.Caster, at, 0, VortexWarning, cast.Skill.Id));
            Later(cast, i * VortexPulseMs + VortexWarningMs, () => StrikeAsync(cast, [], p => InVortex(p.X - at.X, p.Z - at.Z)));
        }
    }

    internal static bool InVortex(float dx, float dz) => MathF.Sqrt(dx * dx + dz * dz) is >= VortexInner and <= VortexOuter;

    /// <summary>The row's lanes, from the caster at (<paramref name="x"/>, <paramref name="z"/>) or from the scene's points.</summary>
    internal static Volley[] Volleys(string logic, float x, float z, float face, Func<long, MapPoint?> point)
    {
        if (logic.StartsWith(SquareStem, StringComparison.OrdinalIgnoreCase))
            return Square(point, bothPairs: !logic.StartsWith(SquareEasyLogic, StringComparison.OrdinalIgnoreCase));
        return logic[Family.Length] switch
        {
            '1' => [new Volley(0, Ring(x, z, face, RingFins))],
            '2' => [.. Enumerable.Range(0, SpinRings).Select(i => new Volley(i * SpinEveryMs, Ring(x, z, face + i * 360f / SpinFins / SpinRings, SpinFins)))],
            _ => Triangle(point),
        };
    }

    private static Lane[] Ring(float x, float z, float face, int fins) =>
        [.. Enumerable.Range(0, fins).Select(i => new Lane(x, z, Turn(face + i * 360f / fins), LongLane))];

    private static IEnumerable<Lane> File(float x, float z, float face, float length)
    {
        var (dx, dz) = Ahead(face);
        for (int i = 0; i < FileFins; i++)
        {
            float side = (i - (FileFins - 1) / 2f) * FileSpacing, sx = x + dz * side, sz = z - dx * side;
            yield return new Lane(sx, sz, Turn(face), length);
        }
    }

    /// <summary>A file of fins along each side, corner to corner.</summary>
    private static Volley[] Triangle(Func<long, MapPoint?> point)
    {
        if (point(78) is not { } right || point(79) is not { } lower) return [];
        (float X, float Z)[] corners = [(right.X, right.Z), (lower.X, lower.Z), (2 * lower.X - right.X, right.Z)];
        return [new Volley(0, [.. corners.SelectMany((from, i) =>
        {
            var to = corners[(i + 1) % corners.Length];
            return File(from.X, from.Z, MonsterService.Angle(from.X, from.Z, to.X, to.Z), MathF.Sqrt((to.X - from.X) * (to.X - from.X) + (to.Z - from.Z) * (to.Z - from.Z)));
        })])];
    }

    private static Volley[] Square(Func<long, MapPoint?> point, bool bothPairs)
    {
        if (point(ArenaMiddlePoint) is not { } middle || point(71) is not { } left || point(73) is not { } right
            || point(72) is not { } upper || point(74) is not { } lower) return [];
        float across = right.X - left.X, along = lower.Z - upper.Z;
        Volley sides = new(0, [.. Side(left, across, middle), .. Side(right, across, middle)]);
        return bothPairs ? [sides, new(SecondPairMs, [.. Side(upper, along, middle), .. Side(lower, along, middle)])] : [sides];
    }

    /// <summary>Parallel lanes through and beside a start point, as far as the arena goes.</summary>
    private static IEnumerable<Lane> Side(MapPoint start, float length, MapPoint middle)
    {
        var (dx, dz) = Ahead(start.Face);
        int most = (int)(2 * SquareReach / SquareSpacing);
        for (int k = -most; k <= most; k++)
        {
            float x = start.X + dz * k * SquareSpacing, z = start.Z - dx * k * SquareSpacing;
            if (Math.Abs((x - middle.X) * dz - (z - middle.Z) * dx) <= SquareReach) yield return new Lane(x, z, start.Face, length);
        }
    }

    private static float Turn(float face) => (face % 360 + 360) % 360;

    private static (float X, float Z) Ahead(float face) => (MathF.Sin(face * MathF.PI / 180), MathF.Cos(face * MathF.PI / 180));

    /// <summary>On the loop of the room, unless the cast was cut short or the fight it belongs to is over.</summary>
    private void Later(Cast cast, int atMs, Func<Task> work)
    {
        if (!cast.Attempt.Room.Closed)
            _loop.ScheduleRuntime(cast.Attempt.Room.WorldScene, dungeons.Raids.Paced(atMs), () =>
                Live(cast) && combat.Effects.BossCastCurrent(cast.Caster, cast.Serial) ? work() : Task.CompletedTask, "ilmata fins");
    }

    private static bool Live(Cast cast) => cast.Live() && !cast.Boss.Dead && !cast.Attempt.Room.Closed;

    private async Task WarnAsync(Cast cast, Volley volley, int warning, float length)
    {
        foreach (var lane in volley.Lanes)
            foreach (float along in lane.Warnings(length))
                await combat.Effects.PlayWarningRangeAsync(cast.Caster, lane.At(along, cast.Height), lane.Face, warning, cast.Skill.Id);
    }

    private async Task LaunchAsync(Cast cast, Volley volley)
    {
        var a = cast.Attempt;
        if (NPCConfig.Get(dungeons.GameData, cast.Npc) is not { } row) return;
        long now = _loop.NowMs;
        var fins = new List<Fin>();
        var struck = new HashSet<long>(); // one blow for fins that start together, however close they start
        foreach (var lane in volley.Lanes)
        {
            int swim = SwimMs(lane);
            var unit = new SceneActorUnit
            {
                Uid = nextActorUid(), SceneEntry = a.Plan.SceneEntry, InstanceId = a.Room.Id, X = lane.X, Y = cast.Height, Z = lane.Z,
                Face = lane.Face, NpcId = cast.Npc, Point = 0, EntityType = (int)row.NPCType, Camp = row.Camp, Name = "", BornMs = now,
                ActiveMove = new MovementInfo
                {
                    Pos = new Vec3 { X = lane.X, Y = cast.Height, Z = lane.Z }, ServerTime = now, MoveDuration = swim, Face = lane.Face,
                    MoveType = MovementType.MoveTypeWalk,
                    MovementWalk = new MovementWalk { Dir = lane.Face, Speed = lane.Length * 1000 / swim, Acc = 0, EndHeight = cast.Height },
                },
            };
            if (!await dungeons.Instances.AddPropAsync(a.Room, unit)) break;
            fins.Add(new Fin(unit, lane, struck));
            await world.ShowFromAfarAsync(unit);
            await world.MoveUnitAsync(unit, new MovementChangeNtf
            { Uid = unit.Uid, TransType = MovementTransitionType.MoveTransNormal, MovementInfo = unit.ActiveMove!.Clone() });
        }
        ScheduleTick(cast, fins, now, now);
    }

    private int SwimMs(Lane lane) => Math.Max(1, (int)dungeons.Raids.Paced((int)(lane.Length / BulletSpeed * 1000)).TotalMilliseconds);

    private void ScheduleTick(Cast cast, List<Fin> fins, long from, long last)
    {
        if (fins.Count > 0 && !cast.Attempt.Room.Closed) // a closed room took its props with it
            _loop.ScheduleRuntime(cast.Attempt.Room.WorldScene, TimeSpan.FromMilliseconds(TickMs), () => TickAsync(cast, fins, from, last), "ilmata fins");
    }

    /// <summary>Each fin strikes whom it swam past since the last look, and goes at its lane's end or with the fight.</summary>
    private async Task TickAsync(Cast cast, List<Fin> fins, long from, long last)
    {
        long now = _loop.NowMs;
        try
        {
            foreach (var fin in fins.ToArray())
            {
                int swim = SwimMs(fin.Lane);
                if (Live(cast))
                {
                    float after = Swum(fin, last - from, swim), upTo = Swum(fin, now - from, swim);
                    await StrikeAsync(cast, fin.Struck, p => Touches(fin.Lane, after, upTo, p.X, p.Z));
                }
                if (Live(cast) && now - from < swim) continue;
                fins.Remove(fin);
                if (!cast.Attempt.Room.Closed) await dungeons.Instances.RemovePropAsync(cast.Attempt.Room, fin.Unit);
            }
        }
        finally { ScheduleTick(cast, fins, from, now); }
    }

    private static float Swum(Fin fin, long ms, int swim) => fin.Lane.Length * Math.Clamp(ms, 0, swim) / swim;

    private async Task StrikeAsync(Cast cast, HashSet<long> struck, Func<Vec3, bool> reaches)
    {
        var hit = DungeonService.Present(cast.Attempt).Where(p => p.Role is { } role && !p.Dead && !p.SceneLoading
            && !struck.Contains(role.Id) && !combat.EvadesHit(cast.Caster, p) && reaches(p.Position)).ToArray();
        struck.UnionWith(hit.Select(p => p.Role?.Id ?? 0));
        if (hit.Length > 0)
            await combat.MonsterSkillHitAsync(cast.Boss, cast.Skill.Row, hit, cast.Boss.Uid,
                damagePercent: monsters.BossOptions.DamagePercent, bossDebuffsOnly: true);
    }

    /// <summary>In the lane, on the stretch the bullet swam or right before or behind it.</summary>
    internal static bool Touches(Lane lane, float after, float upTo, float x, float z)
    {
        var (dx, dz) = Ahead(lane.Face);
        float px = x - lane.X, pz = z - lane.Z, along = px * dx + pz * dz;
        return along >= after - StrikeDepth && along <= upTo + StrikeDepth && Math.Abs(px * dz - pz * dx) <= lane.HalfWidth;
    }
}
