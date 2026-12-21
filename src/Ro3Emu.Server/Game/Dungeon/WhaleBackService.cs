using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;
using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Ilmata stage 2's fights on the whale's back (phases II, IV and VII: DungeonPhaseConfig "ĺŹŚçşżć”»é˛", a fight on two
/// fronts; UITips 62006/62007: once the battle starts monsters fill the sky, and some players stay on the airship at the
/// Rapid-Fire Cannons). The boss's script (NPCConfig 6100000 "kunBenSecStat", 6100024 "kunBenSecStatEasy") is
/// server-only; the data holds its pieces:
/// <list type="bullet">
/// <item>The Rapid-Fire Cannon (NPCConfig 6100013, interaction 6000016, GameplayStatusConfig 16, fire 6109301; its gate
/// LC_ConditionList 7100034 is buff 6101501 on the gun) and the Hollow Jellyfish over the back (6090001, 6090006 in
/// 3011121: NpcLevelPointRespawnConfig level -1; attack 6090101; UITips 62009 "continuously deal area damage"; ChatConfig
/// 6100004).</item>
/// <item>Summon Airship Monsters (6104500; the Easy boss's 6106400 "-Normal"): the Melody Wisps and Resonant Clam Clusters
/// of the airship's level -1 rows (6090002, 6090003; editor groups 98, 109, 110); ChatConfig 6100007.</item>
/// <item>Cloud Explosion (6100700) and Cloud Tracking (6103300), (inferred) Hard only: the Easy boss's rows skill46-61 have
/// no cloud. A Thundercloud (bullet NPCs 6100008, 6100018-6100020 by size, "fx_ylmatarlively_flycloud") over a player on
/// the back; ChatConfig 6100006 "will explode in ${1} seconds".</item>
/// <item>Four Elites (6103400; the Easy boss's 6105500): the four giants of its _kLogicData.</item>
/// </list>
/// Each move comes back on its row's _iCD while the boss fights. What the data does not hold is (inferred): where the guns
/// stand (the editor's five points of group 71 behind the HeavyGuns), when a cleared sky fills again
/// (<see cref="JellyRefillMs"/>), one airship group per summon up to <see cref="MinionCap"/> standing, how a cloud grows
/// (one size per <see cref="CloudStepMs"/>, a tracking cloud following its player) and how far it reaches
/// (<see cref="CloudRadius"/> times the size's _iModelRatio), and that the two cloud moves alternate.
/// </summary>
public sealed class WhaleBackService(DungeonService dungeons, MonsterService monsters, CombatService combat)
{
    // NPCConfig 6100013 "GVEç‚®ĺŹ°3": interaction 6000016 (status 16 "é˛˛ćś¬ä¸Šç‚®3"), GamePlayStatusExtraConfig 16 button 37.
    internal const int RapidGunNpc = 6100013, RapidGunFire = 6109301, RapidGunGate = 6101501;
    internal const long RapidGunInteraction = 6000016;
    private const int RapidGunGroup = 71;

    // NpcLevelPointRespawnConfig level -1: placed by the script. Only 3011108 has the airship monsters' rows; (inferred) the
    // Easy stage 3011121, on the same editor file, uses them too.
    private const long ScriptPlacedLevel = -1, MinionScene = 3011108;
    private const int WispNpc = 6090002, ClamNpc = 6090003;
    private static readonly int[] MinionGroups = [98, 109, 110];
    private static readonly int[] JellyNpcs = [6090001, 6090006];
    private const int JellyAttack = 6090101;

    /// <summary>The editor's region 54 "ĺŚşĺźźĺ†…çŽ©ĺ®¶buff" (players in the area), a 50 m circle: the whale's back.</summary>
    private const long BackRegion = 54;

    private const int ChatJellyfish = 6100004, ChatClouds = 6100006, ChatMinions = 6100007;
    private const int CloudExplosion = 6100700, CloudTracking = 6103300;
    private static readonly int[] CloudSizes = [6100008, 6100018, 6100019, 6100020];

    /// <summary>The back's mark the clouds are placed from (ScriptedDungeonService's landing point).</summary>
    private const long CloudAnchorPoint = 39;

    // The boss's moves by its script: Summon Airship Monsters, Four Elites (Hard / Easy).
    private const string EasyAi = "kunBenSecStatEasy";
    private const int SummonHard = 6104500, SummonEasy = 6106400, ElitesHard = 6103400, ElitesEasy = 6105500;
    private const int ChaseHard = 6100900, ChaseEasy = 6106100, SlideHard = 6100800, SlideEasy = 6106000;

    /// <summary>Almagia's mouths: the unseen units (unit 99998, _iNoSelected) of the back's four corner points, 6100034 in
    /// 3011108 and 6100035 in 3011121, whose one skill is "Jellyfish Mouth Bullet" (6106200 / 6106300, S01_gve01kun_29,
    /// _iDistanceMax 999 m, _iCD 5 s).</summary>
    private static readonly int[] MouthNpcs = [6100034, 6100035];

    /// <summary>(inferred) The pause before a cleared sky fills again, the airship monsters that may stand, one cloud
    /// size's time, a cloud's reach at size 1, how far an elite lands from the boss, and the script's beat.</summary>
    private const int JellyRefillMs = 30_000, MinionCap = 10, CloudStepMs = 2500, TickMs = 1000;
    private const float CloudRadius = 3, EliteSpread = 4;
    private const int MsPerSecond = 1000, CmPerMetre = 100;

    private GameData _data => dungeons.GameData;
    private DungeonCatalog _catalog => dungeons.Catalog;
    private InstanceService _instances => dungeons.Instances;
    private GameLoop _loop => dungeons.Loop;

    /// <summary>The fight on the back each attempt is in.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Attempt, BackRun> _runs = [];

    private sealed class BackRun(InstanceService.Room room, int fight, MonsterUnit boss, bool easy)
    {
        public InstanceService.Room Room { get; } = room;
        public int Fight { get; } = fight;
        public MonsterUnit Boss { get; } = boss;
        public bool Easy { get; } = easy;
        public long NextMinionsMs { get; set; }
        public long NextCloudMs { get; set; }
        public long NextElitesMs { get; set; }
        /// <summary>The boss has fought someone since the run began or last started over.</summary>
        public bool Pulled { get; set; }
        /// <summary>When the cleared sky fills again; 0 while jellyfish stand.</summary>
        public long RefillMs { get; set; }
        public int MinionWave { get; set; }
        public int Clouds { get; set; }
        /// <summary>Each jellyfish's next sting.</summary>
        public Dictionary<MonsterUnit, long> Jellies { get; } = [];
        /// <summary>The members already told of the current jellyfish.</summary>
        public HashSet<GameSession> ToldOfJellies { get; } = [];
        /// <summary>Each of Almagia's mouths' next bullet.</summary>
        public Dictionary<MonsterUnit, long> Mouths { get; } = [];
        public List<MonsterUnit> Minions { get; } = [];
        public List<MonsterUnit> Elites { get; } = [];
        public List<SceneActorUnit> Props { get; } = [];
    }

    /// <summary>A fight on the back begins (ScriptedDungeonService.FightBossAsync): the guns, the sky's first jellyfish,
    /// and the boss's moves on their cooldowns.</summary>
    internal async Task BeginAsync(Attempt a, MonsterUnit boss)
    {
        foreach (var gone in _runs.Keys.Where(k => k.Settled || k.Room.Closed).ToArray()) _runs.TryRemove(gone, out _);
        var run = new BackRun(a.Room, a.FightGeneration, boss, IsEasy(boss));
        _runs[a] = run;
        Rewind(run);
        await PlaceGunsAsync(a, run);
        await JellyWaveAsync(a, run);
        await MouthsAsync(a, run);
        Later(a, run, TickMs, () => TickAsync(a, run));
    }

    /// <summary>Each move's first time comes one cooldown from now.</summary>
    private void Rewind(BackRun run)
    {
        long now = _loop.NowMs;
        run.NextMinionsMs = now + PacedMs(CdMs(run.Easy ? SummonEasy : SummonHard));
        run.NextCloudMs = now + PacedMs(CdMs(CloudExplosion));
        run.NextElitesMs = now + PacedMs(CdMs(run.Easy ? ElitesEasy : ElitesHard));
    }

    /// <summary>The run's phase is a fight on the whale's back.</summary>
    internal static bool FightsOnBack(WhaleRun whale) => whale.Phase is WhalePhase.Fight or WhalePhase.Rally or WhalePhase.Final;

    /// <summary>The fight is still on in the room it began in.</summary>
    private bool Live(Attempt a, BackRun run) => _runs.TryGetValue(a, out var current) && ReferenceEquals(current, run)
        && ReferenceEquals(a.Room, run.Room) && !a.Room.Closed && !a.Settled && a.FightGeneration == run.Fight && !run.Boss.Dead
        && a.Mode?.Whale is { Moving: false } whale && FightsOnBack(whale);

    /// <summary>The script's work, on the loop of its room: it touches only the room's units and players, so no other map
    /// waits for it.</summary>
    private void Later(Attempt a, BackRun run, int ms, Func<Task> work)
    {
        if (run.Room.Closed) _runs.TryRemove(new(a, run)); // its loop is gone with it
        else _loop.ScheduleRuntime(run.Room.WorldScene, dungeons.Raids.Paced(Math.Max(0, ms)),
            () => Live(a, run) ? work() : EndAsync(a, run), "ilmata whale back");
    }

    /// <summary>The fight is over (won, left for another scene, or the room gone): its units and guns go.</summary>
    private async Task EndAsync(Attempt a, BackRun run)
    {
        if (!_runs.TryRemove(new(a, run))) return;
        var units = run.Jellies.Keys.Concat(run.Mouths.Keys).Concat(run.Minions).Concat(run.Elites).ToArray();
        run.Jellies.Clear(); run.Mouths.Clear(); run.Minions.Clear(); run.Elites.Clear();
        foreach (var unit in units.Where(u => !run.Room.Closed && run.Room.Monsters.Contains(u)))
            await _instances.RemoveMonsterAsync(run.Room, unit);
        foreach (var prop in run.Props.ToArray()) await RemoveActorAsync(a, prop);
        run.Props.Clear();
    }

    private async Task TickAsync(Attempt a, BackRun run)
    {
        try { await BeatAsync(a, run); }
        finally { Later(a, run, TickMs, () => TickAsync(a, run)); } // a failed move does not end the script
    }

    /// <summary>The sky's jellyfish sting on their cooldown; the boss's moves come while it fights someone.</summary>
    private async Task BeatAsync(Attempt a, BackRun run)
    {
        long now = _loop.NowMs;
        await TellOfJelliesAsync(a, run);
        await JelliesAsync(a, run, now);
        await BulletsAsync(a, run, now);
        if (!Live(a, run)) return; // over while a sting or a bullet landed
        if (run.Boss.Target == null)
        {
            if (run.Pulled && run.Boss.Hp >= run.Boss.Template.MaxHp) await StartOverAsync(a, run);
            return;
        }
        run.Pulled = true;
        if (now >= run.NextMinionsMs)
        {
            run.NextMinionsMs = now + PacedMs(CdMs(run.Easy ? SummonEasy : SummonHard));
            await MinionsAsync(a, run);
        }
        if (!run.Easy && Live(a, run) && now >= run.NextCloudMs)
        {
            bool tracking = run.Clouds++ % 2 == 1;
            run.NextCloudMs = now + PacedMs(CdMs(tracking ? CloudTracking : CloudExplosion));
            await CloudAsync(a, run, tracking);
        }
        if (Live(a, run) && now >= run.NextElitesMs)
        {
            run.NextElitesMs = now + PacedMs(CdMs(run.Easy ? ElitesEasy : ElitesHard));
            await ElitesAsync(a, run);
        }
    }

    /// <summary>(inferred) The boss went home whole (MonsterService heals a returning boss), as the Temple of Melody's and
    /// the Chaos Court's scripts start over: its moves wait a cooldown again, and the monsters it brought go.</summary>
    private async Task StartOverAsync(Attempt a, BackRun run)
    {
        run.Pulled = false;
        Rewind(run);
        var brought = run.Minions.Concat(run.Elites).Where(m => a.Room.Monsters.Contains(m)).ToArray();
        run.Minions.Clear();
        run.Elites.Clear();
        foreach (var unit in brought) await _instances.RemoveMonsterAsync(a.Room, unit);
    }

    /// <summary>The Rapid-Fire Cannons at group 71, their gate open; a gun the room already has is not doubled.</summary>
    private async Task PlaceGunsAsync(Attempt a, BackRun run)
    {
        foreach (long point in GroupPoints(a.Plan.SceneEntry, RapidGunGroup))
            if (!a.SceneActors.Any(u => u.NpcId == RapidGunNpc && u.Point == point)
                && await dungeons.Scripted.PlaceActorAsync(a, new ReconstructedDungeons.SceneActor(RapidGunNpc, point, [RapidGunGate])) is { } gun)
                run.Props.Add(gun);
    }

    /// <summary>The scene's jellyfish at their points over the back, each stinging at its own moment of the cooldown.</summary>
    private async Task JellyWaveAsync(Attempt a, BackRun run)
    {
        int cd = CdMs(JellyAttack);
        foreach (var (npc, point) in _catalog.LevelPoints(a.Plan.SceneEntry, ScriptPlacedLevel))
            if (JellyNpcs.Contains(npc) && await SpawnAsync(a, run, npc, point) is { } jelly)
            {
                jelly.StaysOutOfBattle = true; // it hangs in the sky: its stings are the script's
                run.Jellies[jelly] = _loop.NowMs + PacedMs(Random.Shared.Next(Math.Max(1, cd)));
            }
        run.ToldOfJellies.Clear();
        await TellOfJelliesAsync(a, run);
    }

    /// <summary>ChatConfig 6100004 to each member once it has loaded the room: a run arriving on the back starts its
    /// script while the members still load, and a broadcast then reaches nobody.</summary>
    private async Task TellOfJelliesAsync(Attempt a, BackRun run)
    {
        if (run.Jellies.Count == 0) return;
        var ntf = new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = ChatJellyfish };
        foreach (var s in a.Loaded.Where(run.ToldOfJellies.Add).ToArray())
            await dungeons.SendQuietAsync(s, ScriptedDungeonService.SystemBroadcast, ntf);
    }

    /// <summary>Almagia's mouths at their points: out of the fight and untouchable (they cannot be picked), their bullets the script's.</summary>
    private async Task MouthsAsync(Attempt a, BackRun run)
    {
        foreach (var (npc, point) in _catalog.LevelPoints(a.Plan.SceneEntry, ScriptPlacedLevel))
            if (MouthNpcs.Contains(npc) && await SpawnAsync(a, run, npc, point) is { } mouth)
            {
                (mouth.Invulnerable, mouth.StaysOutOfBattle) = (true, true);
                run.Mouths[mouth] = _loop.NowMs + PacedMs(Random.Shared.Next(Math.Max(1, CdMs(Bullet(mouth)))));
            }
    }

    private int Bullet(MonsterUnit mouth) => (int)(NPCConfig.Get(_data, mouth.Template.NpcId)?.Skills.FirstOrDefault() ?? 0);

    /// <summary>(inferred) Each mouth's bullet on its cooldown at a player on the airship (the other front: the back's
    /// players face the boss and the jellyfish); none while nobody holds the airship.</summary>
    private async Task BulletsAsync(Attempt a, BackRun run, long now)
    {
        foreach (var (mouth, at) in run.Mouths.ToArray())
        {
            if (now < at) continue;
            int bullet = Bullet(mouth);
            run.Mouths[mouth] = now + PacedMs(Math.Max(TickMs, CdMs(bullet)));
            if (Fighters(a).Where(s => !OnBack(a, s)).OrderBy(_ => Random.Shared.Next()).FirstOrDefault() is { } target)
                await HitAsync(a, mouth, bullet, s => s == target);
        }
    }

    /// <summary>The standing jellyfish sting; once all are down, the sky fills again after <see cref="JellyRefillMs"/>.</summary>
    private async Task JelliesAsync(Attempt a, BackRun run, long now)
    {
        foreach (var gone in run.Jellies.Keys.Where(j => j.Dead || !a.Room.Monsters.Contains(j)).ToArray()) run.Jellies.Remove(gone);
        if (run.Jellies.Count == 0)
        {
            if (run.RefillMs == 0) run.RefillMs = now + PacedMs(JellyRefillMs);
            else if (now >= run.RefillMs) { run.RefillMs = 0; await JellyWaveAsync(a, run); }
            return;
        }
        foreach (var (jelly, at) in run.Jellies.ToArray())
            if (now >= at)
            {
                run.Jellies[jelly] = now + PacedMs(CdMs(JellyAttack));
                await StingAsync(a, jelly);
            }
    }

    /// <summary>6090101 "JellyfishAtk1": a magic area on the players on the back within its _iDistanceMax.</summary>
    private async Task StingAsync(Attempt a, MonsterUnit jelly)
    {
        float reach = (SkillConfig.Get(_data, JellyAttack)?.DistanceMax ?? 0) / (float)CmPerMetre;
        await ShowAsync(jelly, JellyAttack);
        await HitAsync(a, jelly, JellyAttack, s => OnBack(a, s) && Distance(s.Position.X, s.Position.Z, jelly.X, jelly.Z) <= reach);
    }

    /// <summary>Summon Airship Monsters: the next airship group's wisps or clams, set on the gunners.</summary>
    private async Task MinionsAsync(Attempt a, BackRun run)
    {
        run.Minions.RemoveAll(m => m.Dead || !a.Room.Monsters.Contains(m));
        if (run.Minions.Count >= MinionCap) return;
        var points = GroupPoints(a.Plan.SceneEntry, MinionGroups[run.MinionWave++ % MinionGroups.Length]).ToHashSet();
        await SayAsync(a, ChatMinions);
        foreach (var (npc, point) in _catalog.LevelPoints(MinionScene, ScriptPlacedLevel))
            if (npc is WispNpc or ClamNpc && points.Contains(point) && await SpawnAsync(a, run, npc, point) is { } minion)
            {
                run.Minions.Add(minion);
                Engage(a, minion, onBack: false);
            }
    }

    /// <summary>Four Elites: its _kLogicData giants around the boss, set on the players on the back; not again while one stands.</summary>
    private async Task ElitesAsync(Attempt a, BackRun run)
    {
        run.Elites.RemoveAll(m => m.Dead || !a.Room.Monsters.Contains(m));
        if (run.Elites.Count > 0 || SkillConfig.Get(_data, run.Easy ? ElitesEasy : ElitesHard) is not { } skill) return;
        var giants = skill.LogicData;
        for (int i = 0; i < giants.Length; i++)
        {
            float angle = MathF.Tau * i / giants.Length;
            var at = new MapPoint(run.Boss.X + EliteSpread * MathF.Cos(angle), run.Boss.Pos.Y, run.Boss.Z + EliteSpread * MathF.Sin(angle), 0);
            if (await SpawnAtAsync(a, run, (int)giants[i], at) is { } elite)
            {
                run.Elites.Add(elite);
                Engage(a, elite, onBack: true);
            }
        }
    }

    /// <summary>Cloud Explosion or Cloud Tracking: a cloud over a player on the back grows one size per step, a tracking one
    /// following its player, and bursts on the players under it when it has grown through every size.</summary>
    private async Task CloudAsync(Attempt a, BackRun run, bool tracking)
    {
        if (Fighters(a).Where(s => OnBack(a, s)).OrderBy(_ => Random.Shared.Next()).FirstOrDefault() is not { } marked) return;
        int skill = tracking ? CloudTracking : CloudExplosion;
        await ShowAsync(run.Boss, skill);
        await SayAsync(a, ChatClouds, (CloudSizes.Length * CloudStepMs / MsPerSecond).ToString(System.Globalization.CultureInfo.InvariantCulture));
        var cloud = new CloudState(marked, marked.Position.X, marked.Position.Z);
        for (int step = 0; step <= CloudSizes.Length; step++)
        {
            int size = step;
            Later(a, run, step * CloudStepMs, () => CloudStepAsync(a, run, cloud, size, skill, tracking));
        }
    }

    private sealed class CloudState(GameSession marked, float x, float z)
    {
        public GameSession Marked { get; } = marked;
        public float X { get; set; } = x;
        public float Z { get; set; } = z;
        public SceneActorUnit? Shown { get; set; }
    }

    private async Task CloudStepAsync(Attempt a, BackRun run, CloudState cloud, int size, int skill, bool tracking)
    {
        if (tracking && !cloud.Marked.Dead && DungeonService.Present(a).Contains(cloud.Marked))
            (cloud.X, cloud.Z) = (cloud.Marked.Position.X, cloud.Marked.Position.Z);
        if (cloud.Shown is { } old)
        {
            run.Props.Remove(old);
            await RemoveActorAsync(a, old);
            cloud.Shown = null;
        }
        if (size < CloudSizes.Length)
        {
            cloud.Shown = await PlaceCloudAsync(a, run, CloudSizes[size], cloud.X, cloud.Z);
            return;
        }
        float reach = CloudRadius * (float)(NPCConfig.Get(_data, CloudSizes[^1])?.ModelRatio ?? 1);
        await HitAsync(a, run.Boss, skill, s => Distance(s.Position.X, s.Position.Z, cloud.X, cloud.Z) <= reach);
    }

    /// <summary>A scene actor taken out of the room (its uid stays retired, as a scripted step's removed actors do).</summary>
    private async Task RemoveActorAsync(Attempt a, SceneActorUnit unit)
    {
        if (!a.SceneActors.Remove(unit)) return;
        a.RetiredActors.Add(unit.Uid);
        if (!a.Room.Closed) await _instances.RemovePropAsync(a.Room, unit);
    }

    private async Task<SceneActorUnit?> PlaceCloudAsync(Attempt a, BackRun run, int npc, float x, float z)
    {
        if (_catalog.ScenePoint(a.Plan.SceneEntry, CloudAnchorPoint) is not { } anchor) return null;
        var spec = new ReconstructedDungeons.SceneActor(npc, CloudAnchorPoint, [], x - anchor.X, z - anchor.Z);
        if (await dungeons.Scripted.PlaceActorAsync(a, spec) is not { } shown) return null;
        if (!Live(a, run))
        {
            await RemoveActorAsync(a, shown); // the fight ended while it was placed
            return null;
        }
        run.Props.Add(shown);
        return shown;
    }

    private async Task<MonsterUnit?> SpawnAsync(Attempt a, BackRun run, int npc, long point) =>
        _catalog.ScenePoint(a.Plan.SceneEntry, point) is { } at ? await SpawnAtAsync(a, run, npc, at) : null;

    /// <summary>A unit of the script: out of the stage's own count (ScriptSpawned), gone again if the fight ended meanwhile.</summary>
    private async Task<MonsterUnit?> SpawnAtAsync(Attempt a, BackRun run, int npc, MapPoint at)
    {
        if (monsters.Template(npc) == null || await _instances.SpawnAsync(a.Room, npc, at) is not { } unit) return null;
        if (!Live(a, run))
        {
            if (!a.Room.Closed) await _instances.RemoveMonsterAsync(a.Room, unit);
            return null;
        }
        a.ScriptSpawned.Add(unit.Uid);
        return unit;
    }

    /// <summary>The nearest fighter on the back (<paramref name="onBack"/>) or on the airship; the nearest of all when that
    /// side has none.</summary>
    private void Engage(Attempt a, MonsterUnit unit, bool onBack)
    {
        var fighters = Fighters(a);
        var side = fighters.Where(s => OnBack(a, s) == onBack).ToArray();
        var pool = side.Length > 0 ? side : fighters;
        if (pool.Length > 0) monsters.Engage(unit, pool.MinBy(s => Distance(s.Position.X, s.Position.Z, unit.X, unit.Z))!);
    }

    private bool OnBack(Attempt a, GameSession s) =>
        _catalog.Map(a.Plan.SceneEntry)?.Regions.GetValueOrDefault(BackRegion) is { } back && back.Contains(s.Position.X, s.Position.Z);

    private bool IsEasy(MonsterUnit boss) =>
        string.Equals(NPCConfig.Get(_data, boss.Template.NpcId)?.AISpecial, EasyAi, StringComparison.OrdinalIgnoreCase);

    /// <summary>(inferred) Before the run leaves the back for the Wastes (phase II's end) or the Chute (phase IV's) the
    /// boss plays its Battle Royale Preparation (6100900; the Easy boss's 6106100) or Slide Preparation (6100800; 6106000),
    /// and the move waits for its action time.</summary>
    internal async Task<TimeSpan> PrepareEscapeAsync(MonsterUnit boss, bool toWastes)
    {
        bool easy = IsEasy(boss);
        int skill = toWastes ? (easy ? ChaseEasy : ChaseHard) : (easy ? SlideEasy : SlideHard);
        await ShowAsync(boss, skill);
        return dungeons.Raids.Paced((int)Math.Max(0, SkillConfig.Get(_data, skill)?.ActionTime ?? 0));
    }

    private IEnumerable<long> GroupPoints(long scene, int group) =>
        _catalog.Map(scene)?.SceneGroups.FirstOrDefault(g => g.Id == group)?.Points ?? [];

    /// <summary>The members fighting in the room now: loaded, alive.</summary>
    private static GameSession[] Fighters(Attempt a) =>
        [.. DungeonService.Present(a).Where(s => a.Loaded.Contains(s) && !s.SceneLoading && !s.Dead && s.Role != null)];

    /// <summary>The row's show on the unit for its action time; the unit holds still meanwhile, as a boss skill holds it.</summary>
    private Task<long> ShowAsync(MonsterUnit unit, int skill)
    {
        long paced = PacedMs((int)Math.Max(0, SkillConfig.Get(_data, skill)?.ActionTime ?? 0));
        unit.BusyUntilMs = Math.Max(unit.BusyUntilMs, _loop.NowMs + paced);
        return combat.PlayBossShowAsync(unit, skill, (int)paced);
    }

    /// <summary>The row's hit (its damage, buffs and show) on the fighters standing where <paramref name="caught"/> says.</summary>
    private async Task HitAsync(Attempt a, MonsterUnit caster, int skill, Func<GameSession, bool> caught)
    {
        if (_data.Row("SkillConfig", skill) is not { } row) return;
        var victims = Fighters(a).Where(caught).ToArray();
        if (victims.Length > 0)
            await combat.MonsterSkillHitAsync(caster, row, victims, caster.Uid, damagePercent: monsters.BossOptions.DamagePercent, bossDebuffsOnly: true);
    }

    private Task SayAsync(Attempt a, int chat, string? param = null)
    {
        var ntf = new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = chat };
        if (param != null) ntf.ParamList[1] = new ChatParameter { Params = { param }, Type = ChatParamType.ChatParamString };
        return dungeons.BroadcastAsync(a, ScriptedDungeonService.SystemBroadcast, ntf);
    }

    private int CdMs(int skill) => (int)Math.Max(0, SkillConfig.Get(_data, skill)?.Cd ?? 0);

    private long PacedMs(int ms) => (long)dungeons.Raids.Paced(ms).TotalMilliseconds;

    private static float Distance(float x, float z, float x2, float z2) => MonsterService.Distance(x, z, x2, z2);
}
