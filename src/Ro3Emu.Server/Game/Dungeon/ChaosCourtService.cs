using System.Collections.Concurrent;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;
using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Ilmata's Chaos Court, the third stage of the Nightmare Guild Challenge (GuildChallengeConfig 1003: 3011107, 3011108,
/// 3011110; DungeonConfig 3011110, scene editor sc_pm_monsterwhale_04_dg01). Its boss, Primordial Chaos - Ilmata
/// (NPCConfig 6020004, _iAISpecial "S01_gve01_Stat3_Boss"), runs a server-only script whose rows are the SkillConfig
/// S01_gve01_Stat3_* block: every one has _iCD 0, so nothing but the script paces them, and the client carries no stage
/// script (LC_DunGeon_Whale has no branch for it). The pieces the data holds are taken as they are: each row's show and
/// action time, its ground warning (EffectData m_kWarningRange: the statue's 98 x 15 m rectangle 6200202, Piccolo's 5 m
/// circle 6200402, the drum's disc and rings 6200604/6200605/6200607, the vortex ring 6203007, the pillar 6204116), the
/// units of the scene (NpcLevelPointRespawnConfig level -1: Almagia 6020005 at the centre point 20, the eight statues
/// 6020011/6020012 of group 35), the notes 6020013/6020014, the jellyfish 6020023, the Field of Light 6020016, and the
/// banners (ChatConfig 6200001-6200009, 4200003/4200004).
/// What the data does not hold is (inferred), as one plausible script: three phases split at <see cref="PhaseHpBp"/> by
/// two transitions (6208101 "Fly Away During Transition", 6207901 "Phase Transition Cleanup", 6207601 "Revive Kun"), the
/// rows' tiers ("@{1}": 1/2/3 Piccolo targets, 2/4/6 statues, 2/3/4 memory steps, 4/6 drum strikes) as the phases'
/// versions, each phase's rotation (<see cref="Rotations"/>) with <see cref="MoveGapMs"/> between moves, and how each
/// move resolves (ChaosCourtService.Moves).
/// </summary>
public sealed partial class ChaosCourtService(DungeonService dungeons, MonsterService monsters, CombatService combat,
    BuffService buffs, World world)
{
    /// <summary>NPCConfig 6020004's _iAISpecial: the boss this stage is run for.</summary>
    internal const string BossAi = "S01_gve01_Stat3_Boss";

    /// <summary>(inferred) The health at which phases 2 and 3 begin (basis points of max HP): the stage-2 escapes' 70/40.</summary>
    internal static readonly int[] PhaseHpBp = [7000, 4000];

    /// <summary>(inferred) The pause between two moves of the rotation, and the tick that looks for the next one.</summary>
    private const int MoveGapMs = 3000, TickMs = 1000;

    // The scene editor's points and groups (sc_pm_monsterwhale_04_dg01): 20 "场景中心点" the centre, group 25 "泡泡刷新点"
    // the bubble points (the statues' group 35 comes with their NpcLevelPointRespawnConfig rows).
    private const long CentrePoint = 20;
    private const int BubbleGroup = 25;

    // NPCConfig _iNPCType 1: a monster; NpcLevelPointRespawnConfig level -1: placed by the script.
    private const int MonsterNpcType = 1;
    private const long ScriptPlacedLevel = -1;

    private GameData _data => dungeons.GameData;
    private DungeonCatalog _catalog => dungeons.Catalog;
    private InstanceService _instances => dungeons.Instances;
    private GameLoop _loop => dungeons.Loop;
    private ScriptedDungeonService _scripted => dungeons.Scripted;

    /// <summary>The run of each Chaos Court fight.</summary>
    private readonly ConcurrentDictionary<Attempt, ChaosRun> _runs = [];

    internal sealed class ChaosRun(int fight, MonsterUnit boss)
    {
        public int Fight { get; } = fight;
        public MonsterUnit Boss { get; } = boss;
        /// <summary>0, 1, 2: the phase being fought.</summary>
        public int Phase { get; set; }
        /// <summary>The next move of the phase's rotation.</summary>
        public int Next { get; set; }
        /// <summary>No new move before then.</summary>
        public long BusyUntilMs { get; set; }
        /// <summary>A transition plays: no move, the boss untouchable.</summary>
        public bool Transition { get; set; }
        public MonsterUnit? Almagia { get; set; }
        public List<MonsterUnit> Statues { get; } = [];
        /// <summary>The units a move brought (notes, jellyfish, fields, the music box): the cleanup takes them.</summary>
        public List<MonsterUnit> Summoned { get; } = [];
        /// <summary>Who wears the red and the blue note now (BuffConfig 6000102 / 6000303).</summary>
        public HashSet<GameSession> Red { get; } = [];
        public HashSet<GameSession> Blue { get; } = [];
        /// <summary>Bumped by each move; a delayed step of an older move does nothing.</summary>
        public int Serial { get; set; }
    }

    internal void Wire() => combat.DamageAdjusters.Subscribe(NoteDamage);

    private static GameSession[] Present(Attempt a) => DungeonService.Present(a);

    /// <summary>The members fighting in the room now: loaded, alive.</summary>
    private static GameSession[] Fighters(Attempt a) => [.. Present(a).Where(s => a.Loaded.Contains(s) && !s.SceneLoading && !s.Dead && s.Role != null)];

    private TimeSpan Paced(int ms) => dungeons.Raids.Paced(ms);
    private long PacedMs(int ms) => (long)Paced(ms).TotalMilliseconds;

    /// <summary>The run, while its fight is on and its boss stands.</summary>
    private bool Live(Attempt a, ChaosRun run) => _runs.TryGetValue(a, out var current) && ReferenceEquals(current, run)
        && a.FightGeneration == run.Fight && a.Started && !a.Settled && !a.Room.Closed && !run.Boss.Dead && run.Boss.Hp > 0;

    /// <summary>The script's work, on the loop of its room: it touches only the room's units and players, so no other map
    /// waits for it.</summary>
    private void Later(Attempt a, ChaosRun run, int ms, Func<Task> work, string name = "chaos court")
    {
        if (a.Room.Closed) _runs.TryRemove(new(a, run)); // its loop is gone with it
        else _loop.ScheduleRuntime(a.Room.WorldScene, Paced(Math.Max(0, ms)), () => Live(a, run) ? work() : Forget(a, run), name);
    }

    /// <summary>A run whose fight is over is let go (its units and players with it).</summary>
    private async Task Forget(Attempt a, ChaosRun run)
    {
        _runs.TryRemove(new(a, run));
        run.Red.Clear();
        run.Blue.Clear();
        // A won fight's lights, rings and fields go at once rather than with the room.
        await ClearAsync(a, run, [.. run.Summoned]);
    }

    /// <summary>A step of a move: only while that move is the run's latest (a transition starts a new serial).</summary>
    private void Step(Attempt a, ChaosRun run, int ms, Func<Task> work)
    {
        int serial = run.Serial;
        Later(a, run, ms, () => run.Serial == serial ? work() : Task.CompletedTask);
    }

    /// <summary>The boss is out (DungeonService.StartAsync): the stage's units take their places and the script starts.</summary>
    internal async Task BeginAsync(Attempt a)
    {
        if (a.Room.Monsters.FirstOrDefault(m => !m.Dead && NPCConfig.Get(_data, m.Template.NpcId)?.AISpecial == BossAi) is not { } boss) return;
        foreach (var gone in _runs.Keys.Where(k => k.Settled || k.Room.Closed).ToArray()) _runs.TryRemove(gone, out _);
        var run = new ChaosRun(a.FightGeneration, boss);
        _runs[a] = run;
        boss.GuardHp = Floor(boss, 0);
        foreach (var (npc, point) in _catalog.LevelPoints(a.Plan.SceneEntry, ScriptPlacedLevel))
            if (NPCConfig.Get(_data, npc) is { NPCType: MonsterNpcType } && await PlaceAsync(a, run, npc, point) is { } unit)
            {
                if (unit.Template.NpcId == AlmagiaNpc) run.Almagia = unit;
                else run.Statues.Add(unit);
            }
        Later(a, run, TickMs, () => TickAsync(a, run), "chaos court tick");
    }

    /// <summary>The health that ends phase <paramref name="phase"/> (the boss stops there until its transition); 0 in the last.</summary>
    private static long Floor(MonsterUnit boss, int phase) =>
        phase < PhaseHpBp.Length ? Math.Max(1, boss.Template.MaxHp * PhaseHpBp[phase] / 10000) : 0;

    /// <summary>A unit of the script: untouchable and out of the fight (the statues and Almagia are its instruments).
    /// The court's Almagia (NPCConfig 6020005) has no _iNoSelected and the boss's camp 3, so the client lets a player pick
    /// it, unlike the temple's 6000005 (_iNoSelected 1); (inferred) no data gives it a part in the fight, so its hits do
    /// nothing.</summary>
    private async Task<MonsterUnit?> PlaceAsync(Attempt a, ChaosRun run, int npc, long point, bool fights = false)
    {
        if (monsters.Template(npc) == null || _catalog.ScenePoint(a.Plan.SceneEntry, point) is not { } at) return null;
        return await SpawnAsync(a, run, npc, at, fights);
    }

    private async Task<MonsterUnit?> SpawnAsync(Attempt a, ChaosRun run, int npc, MapPoint at, bool fights)
    {
        if (await _instances.SpawnAsync(a.Room, npc, at) is not { } unit) return null;
        if (!Live(a, run))
        {
            if (!a.Room.Closed) await _instances.RemoveMonsterAsync(a.Room, unit);
            return null;
        }
        a.ScriptSpawned.Add(unit.Uid);
        if (!fights) (unit.Invulnerable, unit.StaysOutOfBattle) = (true, true);
        return unit;
    }

    /// <summary>The script's beat: a phase's floor reached starts its transition; else, once the last move is done and the
    /// boss fights someone, the rotation's next move.</summary>
    private async Task TickAsync(Attempt a, ChaosRun run)
    {
        try { await BeatAsync(a, run); }
        finally { Later(a, run, TickMs, () => TickAsync(a, run), "chaos court tick"); } // a failed move does not end the script
    }

    private async Task BeatAsync(Attempt a, ChaosRun run)
    {
        var boss = run.Boss;
        if (boss.Target == null && boss.Hp >= boss.Template.MaxHp && (run.Phase > 0 || run.Transition)) await ResetAsync(a, run);
        if (!run.Transition && boss.Invulnerable && boss.GuardHp > 0 && boss.Hp > boss.GuardHp)
            boss.Invulnerable = false; // healed back over its floor (out of the fight): the phase goes on
        if (!run.Transition && boss.Invulnerable && boss.GuardHp > 0 && boss.Hp <= boss.GuardHp) await TransitionAsync(a, run);
        else if (!run.Transition && boss.Target != null && _loop.NowMs >= run.BusyUntilMs)
        {
            var rotation = Rotations[Math.Min(run.Phase, Rotations.Length - 1)];
            var move = rotation[run.Next % rotation.Length];
            run.Next++;
            run.Serial++;
            int busy = await move(this, a, run);
            run.BusyUntilMs = _loop.NowMs + PacedMs(busy + MoveGapMs);
        }
    }

    /// <summary>(inferred) The guild fell and the boss went home whole (MonsterService heals a returning boss): the court
    /// starts over from its first phase.</summary>
    private async Task ResetAsync(Attempt a, ChaosRun run)
    {
        (run.Phase, run.Next, run.Transition, run.BusyUntilMs) = (0, 0, false, 0);
        run.Serial++;
        run.Boss.GuardHp = Floor(run.Boss, 0);
        run.Boss.Invulnerable = false;
        await ClearAsync(a, run);
    }

    /// <summary>(inferred) Between phases: the boss flies up and strikes the whole court (6208101, its show's hits at 4.5 s
    /// and 7.32 s), the court is cleared (6207901), and before the last phase Almagia rises again (6207601 at point 37).</summary>
    private async Task TransitionAsync(Attempt a, ChaosRun run)
    {
        run.Transition = true;
        run.Serial++;
        foreach (int ms in FlyAwayHits) Step(a, run, ms, () => HitAllAsync(a, run, run.Boss, FlyAway));
        int busy = SkillMs(FlyAway), next = NextPhase(run);
        if (next == PhaseHpBp.Length)
        {
            Step(a, run, busy, () => ShowAsync(run.Boss, ReviveKun));
            busy += SkillMs(ReviveKun);
        }
        Step(a, run, busy, () => // scheduled first: the phase moves on even if the cleanup below fails
        {
            run.Phase = next;
            run.Next = 0;
            run.Transition = false;
            run.Boss.GuardHp = Floor(run.Boss, run.Phase);
            run.Boss.Invulnerable = false;
            run.BusyUntilMs = _loop.NowMs + PacedMs(MoveGapMs);
            return Task.CompletedTask;
        });
        await ClearAsync(a, run);
        await ShowAsync(run.Boss, FlyAway);
    }

    /// <summary>The phase the boss's health is in now: one hit can take it past two floors, and the phase between is skipped.</summary>
    private static int NextPhase(ChaosRun run)
    {
        int next = run.Phase + 1;
        while (next < PhaseHpBp.Length && run.Boss.Hp <= Floor(run.Boss, next)) next++;
        return next;
    }

    /// <summary>6207901 "Phase Transition Cleanup" / 6208001 "Jellyfish Death Cleanup": the move units go, the notes and
    /// Kun's pull and push fade.</summary>
    private async Task ClearAsync(Attempt a, ChaosRun run)
    {
        MonsterUnit[] summoned = [.. run.Summoned];
        run.Summoned.Clear();
        foreach (var unit in summoned)
            if (!a.Room.Closed && a.Room.Monsters.Contains(unit)) await _instances.RemoveMonsterAsync(a.Room, unit);
        await UndressNotesAsync(a, run);
        foreach (var s in Present(a))
        {
            await TakeBuffAsync(a, s, BlackholePull);
            await TakeBuffAsync(a, s, PowerOfTide);
        }
    }

    /// <summary>The row's show on the unit for its action time, on the cast wire (the hits are the move's own).</summary>
    private Task<long> ShowAsync(MonsterUnit unit, int skill, Vec3? at = null, float? face = null) =>
        PerformAsync(unit, skill, SkillMs(skill), at, face);

    /// <summary>A show of <paramref name="ms"/>: the unit neither swings nor chases until it ends, as a boss skill's action
    /// time holds it in MonsterService (BusyUntilMs), so its normal attack does not cut the show's animation.</summary>
    private Task<long> PerformAsync(MonsterUnit unit, int skill, int ms, Vec3? at = null, float? face = null)
    {
        long paced = PacedMs(ms);
        unit.BusyUntilMs = Math.Max(unit.BusyUntilMs, _loop.NowMs + paced);
        return combat.PlayBossShowAsync(unit, skill, (int)paced, at, face);
    }

    private int SkillMs(int skill) => (int)Math.Max(0, SkillConfig.Get(_data, skill)?.ActionTime ?? 0);

    /// <summary>The row's hit (its damage, buffs and show, or <paramref name="showPoint"/>) on the fighters <paramref name="caught"/> picks.</summary>
    private async Task HitAsync(Attempt a, MonsterUnit caster, int skill, Func<GameSession, (float X, float Z), bool> caught, int showPoint = 0)
    {
        if (_data.Row("SkillConfig", skill) is not { } row) return;
        var victims = Fighters(a).Where(s => caught(s, RaidTrialsService.Where(s))).ToArray();
        if (victims.Length > 0)
            await combat.MonsterSkillHitAsync(caster, row, victims, caster.Uid, damagePercent: monsters.BossOptions.DamagePercent,
                bossDebuffsOnly: true, showPoint: showPoint);
    }

    private Task HitAllAsync(Attempt a, ChaosRun run, MonsterUnit caster, int skill) => HitAsync(a, caster, skill, (_, _) => true);

    /// <summary>A ground warning of EffectData <paramref name="effect"/> at a place (m_eTargetType 2) or on a unit (1).</summary>
    private Task WarnAsync(MonsterUnit source, int effect, int skill, Vec3 at, float angle = 0, long target = 0) =>
        combat.Effects.PlayWarningRangeAsync(source, at, angle, effect, skill, target);

    /// <summary>An EffectData effect played at a place (enum_DisplayEffectType.Gfx): the memory game's floor marks.</summary>
    private Task GfxAsync(MonsterUnit source, int effect, int skill, Vec3 at, float angle) =>
        world.ToUnitViewersAsync(source, CombatService.SkillEffect, new SkillEffectDisplayNotify
        {
            SourceId = source.Uid, MasterId = source.Uid, EffectId = effect, EffectType = CombatService.DisplayGfx,
            TargetPos = at.Clone(), Angle = ((angle % 360) + 360) % 360, SkillId = skill,
        });

    private Task SayAsync(Attempt a, int chat) => dungeons.BroadcastAsync(a, ScriptedDungeonService.SystemBroadcast,
        new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = chat });

    private MapPoint? Point(Attempt a, long point) => _catalog.ScenePoint(a.Plan.SceneEntry, point);

    private Vec3 Centre(Attempt a) => Point(a, CentrePoint) is { } c ? new Vec3 { X = c.X, Y = c.Y, Z = c.Z } : new Vec3();

    /// <summary>The bubble points (group 25), in random order.</summary>
    private MapPoint[] BubblePoints(Attempt a) =>
        [.. (_catalog.Map(a.Plan.SceneEntry)?.SceneGroups.FirstOrDefault(g => g.Id == BubbleGroup)?.Points ?? [])
            .Select(p => Point(a, p)).OfType<MapPoint>().OrderBy(_ => Random.Shared.Next())];

    private static float Distance(float x, float z, float x2, float z2) => MonsterService.Distance(x, z, x2, z2);

    private static float AngleTo(float x, float z, float x2, float z2) => MonsterService.Angle(x, z, x2, z2);
}
