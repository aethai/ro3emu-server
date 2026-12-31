using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Field monsters: templates from NPCConfig / AttriMonsterConfig / AIConfig / the normal-attack
/// skill, spawning the scene-editor groups when a map is first entered, the AI (roam, chase, attack, leash) on the map
/// tick, death, corpse removal and respawn. Combat math and hits go through CombatService.
/// </summary>
public sealed partial class MonsterService : IMonsterBrain, IShardTicker
{
    private readonly World _world;
    private readonly WorldData _worldData;
    private readonly GameData _data;
    private readonly GameLoop _loop;
    private readonly ILogger<MonsterService> _log;
    private readonly ReconstructedDungeons? _reconstructed;
    private readonly BossSkillOptions _bossOptions;
    private readonly Dictionary<(long Scene, int Npc), int> _spawnLimits;

    public MonsterService(World world, WorldData worldData, GameData data, GameLoop loop, ILogger<MonsterService> log,
        ReconstructedDungeons? reconstructed = null, Microsoft.Extensions.Options.IOptions<ServerOptions>? options = null)
    {
        this._reconstructed = reconstructed;
        _bossOptions = options?.Value.BossSkills ?? new BossSkillOptions();
        _ro1Aggressive = Ro1Aggressive(options?.Value); // MonsterService.Ro1Aggression
        _ro1MaxLevelGap = options?.Value.Ro1AggressiveMaxLevelGap ?? 0;
        _spawnLimits = (options?.Value.SpawnLimits ?? []).Where(r => r.Npc > 0 && r.Max >= 0)
            .GroupBy(r => (r.Scene, r.Npc)).ToDictionary(g => g.Key, g => g.Last().Max);
        _ro1Hp = Ro1Hp(options?.Value); // MonsterService.Ro1Hp
        this._world = world;
        this._worldData = worldData;
        this._data = data;
        this._loop = loop;
        this._log = log;
        _tickNow = new(loop, () => new(loop.NowMs));
        _spawns = new(loop, () => []);
        _surround = new(loop, () => new());
        world.UnitRemoved.Add(unit =>
        {
            // Only a public line's monsters have a spawn state: a private map's removal (its room perhaps closed and
            // unplaced) must not look up, or place, its map.
            if (unit is MonsterUnit { RuntimeMap.Kind: RuntimeMapKind.PublicLine } monster
                && SpawnsOf(monster.RuntimeMap).TryGetValue(monster.RuntimeMap, out var owner))
                owner.Units.Remove(monster);
            return unit is MonsterUnit { BossSkills: not null } boss ? EndBossSkillsTask(boss, interrupt: false) ?? Task.CompletedTask : Task.CompletedTask;
        });
        world.UnitRemoved.Add(ForgetCompanionTargets);
        world.UnitRemoved.Add(ForgetSurroundSlot);
    }

    private const long UidBase = 1L << 41;
    /// <summary>
    /// (inferred) The only AI whose monsters attack on sight (Familiar, Thief Bug Male, Poison Spore). The client does not
    /// establish it: AIConfig 20000004 and 20000001 (the passive field monsters) are identical in all their fields.
    /// </summary>
    private const int AggressiveAi = 20000004;

    /// <summary>A walk segment is capped so a monster seen mid-way is re-synchronized soon.</summary>
    private const float MaxSegment = 12f;

    /// <summary>A chasing monster re-paths toward its target this often, or when its segment ended.</summary>
    private const int ChaseRepathMs = 400;

    /// <summary>A chase step shorter than this is not walked.</summary>
    internal const float MinChaseStep = 0.2f;

    /// <summary>The chase stops this share of the attack range away from the target.</summary>
    private const float ApproachShare = 0.8f;

    // Data caches every map loop reads (stage E2: from its own thread); one template per NPC.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, MonsterTemplate?> _templates = [];
    private sealed class SpawnState
    {
        public bool InitialSpawned;
        public bool Retired;
        public int Pending;
        public readonly Dictionary<int, HashSet<int>> UsedPoints = [];
        public readonly HashSet<MonsterUnit> Units = [];
        public readonly List<(TimeSpan Due, Func<Task> Work)> Deadlines = [];
        public readonly TaskCompletionSource Quiesced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The spawn state of each public line, kept by the loop of the line's map (stage E1.3): the loop steps its
    /// own lines' deadlines, and an access from another loop is counted.</summary>
    private readonly ShardLocal<Dictionary<RuntimeMapKey, SpawnState>> _spawns;

    private Dictionary<RuntimeMapKey, SpawnState> SpawnsOf(RuntimeMapKey runtime) => _spawns.ForMap(runtime.WorldScene);
    private readonly Random _random = Random.Shared; // thread-safe: map loops roll on their own threads (E2)
    private long _serial; // the map loops spawn from their own threads (E2)

    /// <summary>Set by CombatService: a monster's attack on its target (the brain decides when).</summary>
    public Func<MonsterUnit, GameSession, Task>? Attack { get; set; }
    public Func<MonsterUnit, TowerPetUnit, Task>? AttackPet { get; set; }

    private long NowMs => _loop.NowMs;

    public MonsterTemplate? Template(int npcId)
    {
        return _templates.TryGetValue(npcId, out var t) ? t : _templates.GetOrAdd(npcId, Build(npcId, machine: false));
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, MonsterTemplate?> _machineTemplates = [];

    /// <summary>
    /// A siege war machine's stats: the cannons and vehicles are NPCConfig _iNPCType 2 rows (sub types 102 and 103), whose
    /// _iAttributeVariated and _iLevel select an AttriMonsterConfig row as a monster's do (222059: 69 170 HP). The client
    /// shows its HP bar from properties 101 and 2000 like a monster's.
    /// </summary>
    public MonsterTemplate? MachineTemplate(int npcId)
    {
        return _machineTemplates.TryGetValue(npcId, out var t) ? t : _machineTemplates.GetOrAdd(npcId, Build(npcId, machine: true));
    }

    /// <summary>
    /// A monster's attributes by AttributeConfig id (101 HP, 103 PATK, ...): its AttriMonsterConfig row (_iAttribute,
    /// else _iAttributeVariated * 1000 + level), each value scaled by the NPC's _kAttriScale per 10000. The web panel's
    /// monster database shows the same numbers.
    /// </summary>
    internal static Dictionary<long, double> TemplateAttributes(GameData data, JsonElement npc, int level)
    {
        long attrId = GameData.Int(npc, "_iAttribute");
        if (attrId == 0) attrId = GameData.Int(npc, "_iAttributeVariated") * 1000 + level;
        var attr = new Dictionary<long, double>();
        if (data.Row("AttriMonsterConfig", attrId) is { } am)
            foreach (var (id, v) in GameData.Pairs(am, "_kAttri")) attr[id] = v;
        foreach (var (id, scale) in GameData.Pairs(npc, "_kAttriScale"))
            if (attr.TryGetValue(id, out var value)) attr[id] = value * scale / 10000;
        return attr;
    }

    private MonsterTemplate? Build(int npcId, bool machine)
    {
        if (_data.Row("NPCConfig", npcId) is not { } npc || !machine && GameData.Int(npc, "_iNPCType") != 1) return null;
        int level = (int)GameData.Int(npc, "_iLevel");
        var attr = TemplateAttributes(_data, npc, level);
        long A(long id) => (long)Math.Round(attr.GetValueOrDefault(id));

        int ai = (int)GameData.Int(npc, "_iAI");
        var aiRow = _data.Row("AIConfig", ai);
        float Cm(string field, float fallback) => aiRow is { } r && GameData.Int(r, field) is var v and > 0 ? v / 100f : fallback;

        int skill = 0, skillMs = 1000, swing = 2000;
        float hitPoint = 0.2f, range = 2f;
        long normal = NormalAttack(npcId, npc);
        // A template without a normal attack of its own: a reconstruction may name whose it borrows.
        if (normal == 0 && _reconstructed?.AttackSource(npcId) is int from && _data.Row("NPCConfig", from) is { } source)
            normal = NormalAttack(from, source);
        if (normal != 0 && _data.Row("SkillConfig", normal) is { } row)
        {
            skill = (int)normal;
            skillMs = (int)Math.Max(300, GameData.Int(row, "_iActionTime"));
            swing = (int)Math.Max(skillMs, GameData.Int(row, "_iCD"));
            range = Math.Max(1f, GameData.Int(row, "_iDistanceMax") / 100f);
            if (_data.SkillTemplate(GameData.Int(row, "_iScriptShow")) is { } tpl && tpl.TryGetProperty("m_kAtkPoints", out var pts)
                && pts.ValueKind == JsonValueKind.Array && pts.GetArrayLength() > 0 && GameData.Number(pts[0]) is { } hp)
                hitPoint = (float)hp;
        }
        int speed = (int)(attr.ContainsKey(113) ? A(113) : GameData.Int(npc, "_iSpeed"));
        // A reconstructed story boss fought solo instead of beside its original NPC companions (inferred scaling).
        if (_reconstructed?.SoloTuning(npcId) is { } solo)
        {
            foreach (long id in new long[] { 101, 103, 104 }.Where(attr.ContainsKey))
                attr[id] = attr[id] * (id == 101 ? solo.Hp : solo.Attack) / 10000;
        }
        return new MonsterTemplate(
            npcId, level, _ro1Hp.TryGetValue(npcId, out int ro1Hp) ? ro1Hp : Math.Max(1, A(101)), A(102), A(103), A(104), A(105), A(106),
            Hit: attr.ContainsKey(109) ? A(109) : level + 1, Flee: attr.ContainsKey(110) ? A(110) : level, Cri: A(111),
            speed, (int)GameData.Int(npc, "_iElement"), (int)GameData.Int(npc, "_iRace"), (int)GameData.Int(npc, "_iSize"),
            Math.Max(1, (int)GameData.Int(npc, "_iCamp")),
            Aggressive: ai == AggressiveAi || _ro1Aggressive.Contains(npcId), // the RO1 reference (inferred), when switched on
            RoamDistance: speed > 0 ? Cm("_iRoamDis", 0) : 0, RoamTimeMs: aiRow is { } r2 ? (int)Math.Max(2000, GameData.Int(r2, "_iRoamTime")) : 8000,
            ViewRange: Cm("_iViewRange", 5), LeashDistance: aiRow is { } r3 && r3.TryGetProperty("_iUnFightParam", out var uf) && uf.ValueKind == JsonValueKind.Array
                && uf.GetArrayLength() > 0 && GameData.Number(uf[0]) is { } leash ? (float)leash / 100 : Cm("_iChaseDistance", 18),
            skill, skillMs, hitPoint, swing, range, (int)Math.Max(500, GameData.Int(npc, "_iBodyRemainTime")))
        {
            Skills = BossBook(npcId, npc, skill),
            CastSpeed = A(AttributeId.CastSpeed),
            SurroundDistance = SurroundSpacing(_data, ai),
            BattleCallRange = aiRow is { } call && new Data.Config.AIConfig(call).BattleCallType == 1 ? new Data.Config.AIConfig(call).BattleCallDistance / 100f : 0,
            DamageRadius = DamageRadiusOf(npc),
            IsBoss = new Data.Config.NPCConfig(npc).NPCSubType is 3 or 4 or 6,
            AnswersBattleCall = aiRow is { } answer && new Data.Config.AIConfig(answer).BattleCallResponse == 1,
            HealsOnReturn = aiRow is not { } heal || new Data.Config.AIConfig(heal).UnFightBUFF.Contains(ResetHealBuff),
            HatredDeclineSpeed = aiRow is { } hds ? (int)new Data.Config.AIConfig(hds).HatredDeclineSpeed : 0,
            HatredDeclineTimeMs = aiRow is { } hdt ? (int)new Data.Config.AIConfig(hdt).HatredDeclineTime : 0,
            MinHatredDecline = aiRow is { } mhd ? (int)new Data.Config.AIConfig(mhd).MinHatredDecline : 0,
            TopHatredBuffId = new Data.Config.NPCConfig(npc).TopHatredBuff is { Length: > 0 } thb ? (int)thb[0] : 0,
            ElementCounterResistance = A(AttributeId.EleReduce),
        };
    }

    /// <summary>
    /// BuffConfig 900101: T_AXadd0_etc [[2,10000,101,3]], 100 % of the recipient's attribute 101 (max HP), the only
    /// buff of the AIConfig _iUnFightBUFF lists that restores HP. 1 420 monsters' AI lists it; 542 others' do not (AI
    /// 20000001 of most field monsters: [900001, 901501], the reset marker and +100 % move speed). A monster back from
    /// a lost fight is healed only when its AI lists it (inferred: the server applies the list when the fight ends).
    /// </summary>
    internal const long ResetHealBuff = 900101;

    private float DamageRadiusOf(JsonElement npc)
    {
        var config = new Data.Config.NPCConfig(npc);
        long min = Data.Config.PublicParams.Of(_data).MinCollisionCircleRadius ?? 110;
        return Data.Config.UnitConfig.Get(_data, config.UnitId)?.DamageRadius(config, min) ?? 0;
    }

    private BossNormalAttacks? _bossAttacks;
    private BossNormalAttacks BossAttacks => _bossAttacks ??= new BossNormalAttacks(_data);

    /// <summary>
    /// A monster's normal attack (0: none). A boss's own row (<see cref="BossNormalAttacks"/>) comes first, also ahead of a
    /// generic row its NPCConfig lists (the mini bosses list Poporing's 5003301); then the first listed _kSkills row flagged
    /// _iIsNormalAtk; then the listed row named as a swing with the shortest cooldown: the airship crew list their own
    /// MainStory_EvilKnightNormalAttack / EvilHunterNormalAttack unflagged, and 5300088 also lists a 15 s special that
    /// reuses its swing's script (inferred by name).
    /// </summary>
    private long NormalAttack(int npcId, JsonElement npc)
    {
        if (BossAttacks.For(npcId) is var boss and > 0) return boss;
        var listed = new List<(long Id, JsonElement Row)>();
        if (npc.TryGetProperty("_kSkills", out var skills) && skills.ValueKind == JsonValueKind.Array)
            foreach (var s in skills.EnumerateArray())
                if (GameData.Number(s) is { } sid && _data.Row("SkillConfig", (long)sid) is { } row) listed.Add(((long)sid, row));
        foreach (var (id, row) in listed) if (GameData.Int(row, "_iIsNormalAtk") == 1) return id;
        return listed.Where(s => BossNormalAttacks.IsNamedSwing(s.Row)).OrderBy(s => GameData.Int(s.Row, "_iCD"))
            .Select(s => s.Id).FirstOrDefault();
    }

    // ---- spawning ----

    /// <summary>A pool group's rolled count under a <see cref="ServerOptions.SpawnLimits"/> rule (a negative limit: none).</summary>
    internal static int LimitedCount(int count, int limit) => limit < 0 ? count : Math.Min(count, limit);

    /// <summary>Compatibility entry point for the original public map, line 1.</summary>
    public Task EnsureSpawnedAsync(long scene) => EnsureSpawnedAsync(RuntimeMapKey.Public(scene));

    /// <summary>Spawn each public line independently from the same authored groups (inferred line policy).</summary>
    public async Task EnsureSpawnedAsync(RuntimeMapKey runtime)
    {
        if (runtime.Kind != RuntimeMapKind.PublicLine || _worldData.Map(runtime.SceneEntry) is not { } map) return;
        var spawns = SpawnsOf(runtime);
        if (!spawns.TryGetValue(runtime, out var state)) spawns[runtime] = state = new SpawnState();
        if (state.InitialSpawned || state.Retired) return;
        state.InitialSpawned = true;
        state.Pending++;
        int count = 0;
        try
        {
            foreach (var group in map.SpawnGroups)
            {
                if (state.Retired) break;
                if (group.Points.Count == 0) continue;
                if (group.Pool)
                {
                    foreach (var (npcId, min, max) in group.Limits)
                    {
                        if (state.Retired) break;
                        if (Template(npcId) == null) continue;
                        int n = LimitedCount(_random.Next(min, max + 1), _spawnLimits.GetValueOrDefault((runtime.SceneEntry, npcId), -1));
                        for (int i = 0; i < n && !state.Retired; i++) count += await SpawnAsync(runtime, state, map, group, npcId) ? 1 : 0;
                    }
                }
                else
                {
                    int alive = Math.Min(Math.Max(1, group.Total), group.Points.Count);
                    foreach (var point in group.Points.OrderBy(_ => _random.Next()).Take(alive))
                        if (!state.Retired && Template(point.ConfigId) != null)
                            count += await SpawnAsync(runtime, state, map, group, point.ConfigId, point) ? 1 : 0;
                }
            }
        }
        finally { EndPending(state); }
        _log.LogInformation("Spawned {Count} monsters on {Runtime} {Name}", count, runtime, _data.MapName(runtime.SceneEntry));
    }

    private async Task<bool> SpawnAsync(RuntimeMapKey runtime, SpawnState state, MapWorld map, SpawnGroup group, int npcId, SpawnPoint? at = null)
    {
        if (state.Retired) return false;
        if (!state.UsedPoints.TryGetValue(group.Id, out var used)) state.UsedPoints[group.Id] = used = [];
        var point = at ?? group.Points.Where(p => !used.Contains(p.Id)).OrderBy(_ => _random.Next()).FirstOrDefault();
        if (point == null || Template(npcId) is not { } template) return false;
        used.Add(point.Id);
        // Some of a map's spawn points sit in a blocked cell, where the monster could neither walk nor be walked to.
        var pos = map.Standable(map.Grounded(new MapPoint(point.X, point.Y, point.Z, point.Face)));
        var monster = new MonsterUnit
        {
            Uid = UidBase | Interlocked.Increment(ref _serial),
            SceneEntry = runtime.SceneEntry, RuntimeMap = runtime,
            X = pos.X, Y = pos.Y, Z = pos.Z, Face = point.Face,
            Template = template,
            Group = group,
            Home = point,
            Hp = template.MaxHp,
            BornTimeMs = NowMs,
            NextRoamMs = NowMs + _random.Next(template.RoamTimeMs),
            Brain = this,
        };
        state.Units.Add(monster);
        await _world.AddUnitAsync(monster);
        if (!state.Retired)
        {
            foreach (var handler in Born.Handlers) await handler(monster);
            return true;
        }
        if (state.Units.Remove(monster)) await _world.RemoveUnitAsync(monster);
        return false;
    }

    private void EndPending(SpawnState state)
    {
        if (--state.Pending == 0 && state.Retired) state.Quiesced.TrySetResult();
    }

    /// <summary>In-flight work and owned corpse/respawn deadlines delay empty-line retirement.</summary>
    public bool HasPendingWork(RuntimeMapKey runtime) => SpawnsOf(runtime).TryGetValue(runtime, out var state)
        && (state.Pending > 0 || state.Deadlines.Count > 0);

    private void Schedule(SpawnState state, TimeSpan delay, Func<Task> work) =>
        state.Deadlines.Add((_loop.Now + delay, work));

    /// <summary>Owned deadlines can be dropped immediately when a runtime retires.</summary>
    // Each loop's step stamps its own once per tick for the dormant path of its map ticks (Loops:Threads steps the loops
    // at once).
    private readonly ShardLocal<System.Runtime.CompilerServices.StrongBox<long>> _tickNow;
    private long TickNowMs => _tickNow[_loop.Shards?.Current ?? LoopShards.World].Value;

    public TimeSpan Interval => TimeSpan.Zero;

    public void Tick(GameTime time) => _loop.TickShards(this, time);

    /// <summary>Each loop runs the due deadlines of its own lines.</summary>
    public void Tick(GameTime time, ShardView shard)
    {
        _tickNow[shard.Shard].Value = NowMs;
        // The capture of each state lives in RunDue: a lambda over the loop variable here allocated a closure for
        // every spawn state on every tick, due or not.
        List<(RuntimeMapKey, SpawnState)>? ready = null;
        foreach (var (map, state) in _spawns[shard.Shard])
            if (!state.Retired && state.Deadlines.Count > 0 && state.Deadlines.Exists(d => d.Due <= time.Now)) (ready ??= []).Add((map, state));
        if (ready != null) foreach (var (map, state) in ready) RunDue(map, state, time.Now);
    }

    // Monster timers (deadlines, swings, target changes, speed and health broadcasts) run in runtime scopes.
    // As Realm (1484 target changes, 2009 swings in 5 min of S3 at 500 players) each waited for every reservation to
    // drain and then stopped all owned work, players' walks included. Durable consequences admit their own keys.
    private void RunDue(RuntimeMapKey map, SpawnState state, TimeSpan now)
    {
        var due = state.Deadlines.Where(d => d.Due <= now).ToArray();
        state.Deadlines.RemoveAll(d => d.Due <= now);
        foreach (var deadline in due)
        {
            state.Pending++;
            _loop.TrackRuntimeDetached(map.WorldScene, "monster deadline", () => RunDeadlineAsync(state, deadline.Work));
        }
    }

    private async Task RunDeadlineAsync(SpawnState state, Func<Task> work)
    {
        try { if (!state.Retired) await work(); }
        catch (Exception e) { _log.LogError(e, "Monster deadline failed"); }
        finally { EndPending(state); }
    }

    /// <summary>Retire all owned actors and invalidate corpse/respawn callbacks before releasing the runtime.</summary>
    public async Task RetireRuntimeAsync(RuntimeMapKey runtime)
    {
        if (!SpawnsOf(runtime).Remove(runtime, out var state)) return;
        state.Retired = true;
        state.Deadlines.Clear();
        foreach (var unit in state.Units.ToArray())
            if (state.Units.Remove(unit)) await _world.RemoveUnitAsync(unit);
        if (state.Pending > 0) await state.Quiesced.Task;
        state.UsedPoints.Clear();
    }

    /// <summary>After a monster joined its map, from a spawn group or alone (MvpService: NPCConfig _kBornEventBuff).</summary>
    public AsyncHook<MonsterUnit> Born { get; } = new("MonsterService.Born");

    /// <summary>
    /// A monster outside the map's spawn groups (field MVPs): no group respawn, the caller decides when it comes back.
    /// </summary>
    public async Task<MonsterUnit?> SpawnSingleAsync(long scene, int npcId, MapPoint at, long instanceId = 0,
        int hpRatio = 10000, int damageRatio = 10000, MonsterTemplate? customTemplate = null, bool grounded = true,
        IEnumerable<CustomData>? customData = null, long treasureOwner = 0)
        => await SpawnSingleAsync(instanceId == 0 ? RuntimeMapKey.Public(scene) : RuntimeMapKey.Private(scene, instanceId),
            npcId, at, hpRatio, damageRatio, customTemplate, grounded, customData, treasureOwner);

    /// <summary>Spawn an independent actor on an explicit public line/private room/event runtime; <paramref name="grounded"/>
    /// false keeps the given height (NpcLevelPointRespawnConfig _iNotGroundBorn).</summary>
    public async Task<MonsterUnit?> SpawnSingleAsync(RuntimeMapKey runtime, int npcId, MapPoint at,
        int hpRatio = 10000, int damageRatio = 10000, MonsterTemplate? customTemplate = null, bool grounded = true,
        IEnumerable<CustomData>? customData = null, long treasureOwner = 0)
    {
        if ((customTemplate ?? Template(npcId)) is not { } template || template.NpcId != npcId
            || _worldData.Map(runtime.SceneEntry) is not { } map
            || hpRatio is < 1 or > 10000 || damageRatio is < 1 or > 10000) return null;
        SpawnState? state = null;
        if (runtime.Kind == RuntimeMapKind.PublicLine)
        {
            var spawns = SpawnsOf(runtime);
            if (!spawns.TryGetValue(runtime, out state)) spawns[runtime] = state = new SpawnState();
            if (state.Retired) return null;
            state.Pending++;
        }
        try
        {
            // PetFloorConfig's 1011/per_maxhp modifies this room's actor, never the cached NPC template.
            long hp = Math.Max(1, template.MaxHp / 10000 * hpRatio
                + (template.MaxHp % 10000 * hpRatio + 5000) / 10000);
            template = template with { MaxHp = hp };
            var point = new SpawnPoint(-1, at.X, at.Y, at.Z, at.Face, npcId);
            var pos = grounded ? map.Grounded(at) : at;
            var monster = new MonsterUnit
            {
                Uid = UidBase | Interlocked.Increment(ref _serial), SceneEntry = runtime.SceneEntry, RuntimeMap = runtime,
                InstanceId = runtime.Kind == RuntimeMapKind.PublicLine ? 0 : runtime.Id,
                X = pos.X, Y = pos.Y, Z = pos.Z, Face = at.Face, Template = template,
                Group = new SpawnGroup(-1, false, 1, 0, [], [point]), Home = point, Hp = template.MaxHp, BornTimeMs = NowMs,
                DamageRatio = damageRatio, TreasureOwner = treasureOwner,
                NextRoamMs = NowMs + _random.Next(template.RoamTimeMs), Brain = this,
            };
            if (customData != null) monster.CustomData.AddRange(customData); // in its first AOI entity
            state?.Units.Add(monster);
            await _world.AddUnitAsync(monster);
            if (state is not { Retired: true })
            {
                foreach (var handler in Born.Handlers) await handler(monster);
                return monster;
            }
            if (state.Units.Remove(monster)) await _world.RemoveUnitAsync(monster);
            return null;
        }
        finally { if (state != null) EndPending(state); }
    }

    // ---- AI ----

    // Lambdas live in these helpers, not in Tick: a lambda over Tick's monster made the compiler allocate its closure
    // on every tick of every monster, whether or not it ran (~250 MB per two minutes with a populated world).
    private void SendStop(MonsterUnit m, long now) => _loop.TrackRuntimeDetached("monster stop", () => _world.MoveUnitAsync(m, Stop(m, now)));
    private void SendSpeed(MonsterUnit m, long now) =>
        _loop.TrackRuntimeDetached("monster speed", () => _world.ToUnitViewersAsync(m, CombatService.AoiAttrChange, SpeedChange(m, now)));
    internal void SendHealth(MonsterUnit m) => _loop.TrackRuntimeDetached("monster health", () => _world.ToUnitViewersAsync(m, CombatService.AoiAttrChange, Hp(m)));

    private GameSession? NearestTarget(MonsterUnit m)
    {
        GameSession? near = null;
        float best = float.MaxValue;
        foreach (var p in m.Viewers)
        {
            if (p.Role == null || p.Dead || TargetVisible?.Invoke(m, p) == false || Spares?.Invoke(m, p) == true
                || m.Ignores?.Invoke(p) == true) continue;
            float d = Distance(m, p);
            if (d <= m.Template.ViewRange && d < best) { best = d; near = p; }
        }
        return near;
    }

    internal Func<MonsterUnit, GameSession, bool>? TargetVisible { get; set; }

    /// <summary>The player is hidden (CombatService.Stealthed): a target that hides is held, not lost (<see cref="HoldForHidden"/>).</summary>
    internal Func<GameSession, bool>? TargetHidden { get; set; }

    /// <summary>Set by a gameplay: a player the monster never takes as its target (the siege castle spares its own
    /// camp, TerritoryWarsService.SiegeUnits).</summary>
    internal Func<MonsterUnit, GameSession, bool>? Spares { get; set; }

    internal Func<WorldUnit, int, bool>? Forbidden { get; set; }

    /// <summary>A guardian control that forbids walking stops a moving monster where it is.</summary>
    private void StopWhenRooted(MonsterUnit m, long now)
    {
        if (!m.Moving || Forbidden?.Invoke(m, ForbiddenState.Walk) != true) return;
        m.Advance(now);
        m.Moving = false;
        SendStop(m, now);
    }

    public void Tick(MonsterUnit monster, MapInstance map)
    {
        if (monster.Viewers.Count == 0 && Dormant(monster))
        {
            // Nothing below acts for it: only the roam clock runs, as it would (see the end of this method). It reads
            // the loop tick's time: a clock read per monster was half the cost of a map nobody is on.
            if (TickNowMs >= monster.NextRoamMs && !monster.Dead && monster.Hp > 0 && monster.Template.RoamDistance > 0) ScheduleRoam(monster, TickNowMs);
            return;
        }
        if (monster.RuntimeMap.Kind == RuntimeMapKind.PublicLine
            && (!SpawnsOf(monster.RuntimeMap).TryGetValue(monster.RuntimeMap, out var state) || state.Retired)) return;
        if (monster.Dead || monster.Hp <= 0) return; // lethal HP is authoritative before the awaited death broadcast finishes
        long now = NowMs;
        StopWhenRooted(monster, now);
        if (monster.SlowMovementExpireMs > 0 && now >= monster.SlowMovementExpireMs)
        {
            monster.SlowMovementBp = 0;
            monster.SlowMovementExpireMs = 0;
            if (monster.Moving)
            {
                monster.Advance(now);
                monster.Moving = false;
                SendStop(monster, now);
            }
            monster.NextChaseMs = 0;
            SendSpeed(monster, now);
            if (monster.Returning && monster.Target == null) WalkTo(monster, map, monster.Home.X, monster.Home.Z, 2f);
        }
        if (monster.Moving)
        {
            monster.Advance(now);
            map.Moved(monster);
            if (now >= monster.EndMs)
            {
                monster.Moving = false;
                // A marching monster's next leg starts below in this tick: no stop in between.
                if (monster.Target == null && monster.March is not { Arrived: false }) SendStop(monster, now);
            }
        }
        if (monster.PetTarget != null)
        {
            FightPet(monster, map, now);
            return;
        }
        if (monster.Target != null)
        {
            Fight(monster, map, now);
            return;
        }
        if (FightsCompanion(monster, map, now)) return; // MonsterService.Companions
        if (monster.Viewers.Count > 0 && !monster.Returning && LooksAround(monster) && AttacksOnSight(monster))
        {
            var near = NearestTarget(monster);
            if (near != null)
            {
                Engage(monster, near);
                return;
            }
        }
        if (monster.March is { } march)
        {
            March(monster, map, march, now); // MonsterService.March
            return;
        }
        if (monster.Returning && !monster.Moving)
        {
            monster.Returning = false;
            if (monster.Hp < monster.Template.MaxHp && !monster.KeepsDamage && monster.Template.HealsOnReturn)
            {
                monster.Hp = monster.Template.MaxHp;
                SendHealth(monster);
            }
        }
        // Roam only where somebody can see it.
        if (!monster.Moving && monster.Template.RoamDistance > 0 && ScheduleRoam(monster, now) && monster.Viewers.Count > 0) Roam(monster, map);
    }

    /// <summary>A monster no player shows that has nothing in progress: no walk, fight, march, return, timed slow or
    /// companion. Its tick changes nothing but the roam clock, so the map skips the rest (a field map holds ~1500
    /// monsters and keeps ticking after its players leave).</summary>
    public bool Dormant(MonsterUnit monster) => monster.Dead || monster.Hp <= 0
        || !monster.Moving && monster.Target == null && monster.PetTarget == null && monster.March == null
            && !monster.Returning && monster.SlowMovementExpireMs == 0
            && monster.CompanionTarget == null;

    /// <summary>Ticks between two looks of an aggressive monster for a player in sight (inferred: the client gives no AI
    /// think rate). The look reads every player that shows the monster, so on a crowded line it was the map tick's main
    /// cost; staggered by uid, a quarter of the monsters look on each tick and a player is noticed within 200 ms.</summary>
    private const int LookEveryTicks = 4;

    private bool LooksAround(MonsterUnit m) => (TickNowMs / 50 + m.Uid) % LookEveryTicks == 0;

    /// <summary>Moves the roam clock on when it is due; true when the monster may roam now.</summary>
    private bool ScheduleRoam(MonsterUnit m, long now)
    {
        if (now < m.NextRoamMs) return false;
        m.NextRoamMs = now + m.Template.RoamTimeMs + _random.Next(-m.Template.RoamTimeMs / 4, m.Template.RoamTimeMs / 4);
        return true;
    }

    /// <summary>Totem Icebound Protection: apply a timed movement reduction to one attacking monster.</summary>
    public async Task ApplySlowAsync(MonsterUnit m, int reductionBp, int durationMs)
    {
        if (m.Dead || m.Template.SpeedCm <= 0 || reductionBp <= 0 || durationMs <= 0) return;
        long now = NowMs;
        m.SlowMovementBp = Math.Max(m.SlowMovementExpireMs > now ? m.SlowMovementBp : 0, Math.Clamp(reductionBp, 0, 9000));
        m.SlowMovementExpireMs = Math.Max(m.SlowMovementExpireMs, now + durationMs);
        if (m.Moving)
        {
            m.Advance(now);
            m.Moving = false;
            await _world.MoveUnitAsync(m, Stop(m, now));
        }
        m.NextChaseMs = 0;
        await _world.ToUnitViewersAsync(m, CombatService.AoiAttrChange, SpeedChange(m, now));
        // After the sends: a monster removed meanwhile (its room perhaps closed) walks nowhere.
        if (!m.Dead && !m.Removed && m.Returning && m.Target == null && _world.TryMap(m.WorldScene) is { } map)
            WalkTo(m, map, m.Home.X, m.Home.Z, 2f);
    }

    private static AOIAttrChange SpeedChange(MonsterUnit m, long now) => new()
    {
        EntityUuid = (ulong)m.Uid,
        Property = { new AoIProperty { Idx = 113, Data = m.SpeedCm(now), BaseData = m.Template.SpeedCm } },
    };

    /// <summary>A guardian's speed change, or null to return to the template. A unit that moves keeps at least 1 cm/s:
    /// a walk divides by its speed.</summary>
    internal async Task SetBuffSpeedAsync(MonsterUnit monster, int? speed)
    {
        int? effective = speed is { } value ? Math.Max(monster.Template.SpeedCm > 0 ? 1 : 0, value) : null;
        bool changed = (effective ?? monster.Template.SpeedCm) != (monster.BuffSpeedCm ?? monster.Template.SpeedCm);
        monster.BuffSpeedCm = effective;
        if (!changed) return;
        long now = NowMs;
        if (monster.Moving)
        {
            monster.Advance(now);
            monster.Moving = false;
            await _world.MoveUnitAsync(monster, Stop(monster, now));
        }
        monster.NextChaseMs = 0;
        await _world.ToUnitViewersAsync(monster, CombatService.AoiAttrChange, SpeedChange(monster, now));
    }

    /// <summary>A player hit it (or came into view of an aggressive one): chase and attack. A monster that enters the
    /// fight calls its own into it (<see cref="CallIntoBattle"/>).</summary>
    public void Engage(MonsterUnit m, GameSession target) => Engage(m, target, called: false);

    private void Engage(MonsterUnit m, GameSession target, bool called)
    {
        if (!MayEngage(m, target)) return;
        bool entering = m.Target == null;
        if (entering) m.NextSwingMs = NowMs + 300;
        Hate(m, target); // MonsterService.Hatred
        // Engaged already, it keeps its target: only hatred turns it (AddHatred).
        if (entering) SetTarget(m, target);
        m.Returning = false;
        if (entering && !called && m.Template.BattleCallRange > 0) CallIntoBattle(m, target);
    }

    /// <summary>It may take <paramref name="target"/> and would not drop it on its next tick for the leash (Fight's lost test).</summary>
    internal bool WouldKeep(MonsterUnit m, GameSession target) => MayEngage(m, target) && !OutOfLeash(m, target.Position.X, target.Position.Z);

    private bool MayEngage(MonsterUnit m, GameSession target) =>
        !m.Dead && !m.StaysOutOfBattle && m.WorldScene == target.WorldScene && !Bots.BotBrain.Sleeps(target) && TargetVisible?.Invoke(m, target) != false
        && Spares?.Invoke(m, target) != true && (m.Template.SpeedCm != 0 || m.Template.AttackRange > 0);

    /// <summary>
    /// AIConfig battle call (server-only fields; the client never reads them): a monster whose AI has _iBattleCallType
    /// 1 calls, as it enters a fight, the monsters within _iBattleCallDistance whose AI has _iBattleCallResponse 1.
    /// Inferred: those of its camp in its instance, alive and not fighting yet, take on the same player; a called
    /// monster does not call in turn (one call per fight, not a chain across the map).
    /// </summary>
    private void CallIntoBattle(MonsterUnit caller, GameSession target)
    {
        int camp = caller.CampOverride ?? caller.Template.Camp;
        foreach (var unit in _world.UnitsNear(caller.WorldScene, caller.X, caller.Z, caller.Template.BattleCallRange).ToArray())
            if (unit is MonsterUnit ally && !ReferenceEquals(ally, caller) && !ally.Dead && ally.Hp > 0 && ally.Target == null
                && ally.Template.AnswersBattleCall && ally.InstanceId == caller.InstanceId
                && (ally.CampOverride ?? ally.Template.Camp) == camp
                && Distance(ally.X, ally.Z, caller.X, caller.Z) <= caller.Template.BattleCallRange)
                Engage(ally, target, called: true);
    }

    /// <summary>Authoritative target transitions, consumed by hatred/lock notifications and facing effects.</summary>
    public AsyncHook<MonsterUnit, GameSession?, GameSession?> TargetChanged { get; } = new("MonsterService.TargetChanged");

    private void SetTarget(MonsterUnit monster, GameSession? target)
    {
        var previous = monster.Target;
        if (ReferenceEquals(previous, target)) return;
        monster.Target = target;
        monster.HiddenSinceMs = 0; // a new target (or none) starts no hiding clock
        EndDetour(monster); // a way round was found to the old target
        if (previous == null && target != null) LeaveRoute(monster); // MonsterService.March
        ReleaseSurroundSlot(monster);
        // The monster's facing and its viewers are its map's: the handlers run on that map's loop (stage E1.3, Q167).
        foreach (var handler in TargetChanged.Handlers)
            _loop.TrackRuntimeDetached(monster.WorldScene, "monster target change", () => handler(monster, previous, target));
    }

    /// <summary>A tower pet's attack can draw aggro without losing the player fallback (inferred).</summary>
    public void Engage(MonsterUnit m, TowerPetUnit target)
    {
        if (m.Dead || m.Hp <= 0 || target.Dead || target.Hp <= 0 || m.InstanceId == 0 || m.WorldScene != target.WorldScene) return;
        if (m.PetTarget == null)
        {
            m.NextSwingMs = NowMs + 300;
            if (m.Target == null) LeaveRoute(m); // MonsterService.March
        }
        if (m.PetTarget != target) EndDetour(m);
        m.PetTarget = target;
        m.Returning = false;
    }

    private void FightPet(MonsterUnit m, MapInstance map, long now)
    {
        var target = m.PetTarget!;
        if (target.Dead || target.Hp <= 0 || target.Owner.SceneLoading || target.WorldScene != m.WorldScene
            || OutOfLeash(m, target.X, target.Z))
        {
            m.PetTarget = null;
            EndDetour(m);
            if (m.Target == null) Disengage(m, map);
            return;
        }
        if (m.BusyUntilMs > now)
        {
            if (m.Moving)
            {
                m.Moving = false;
                SendStop(m, now);
            }
            return;
        }
        float dist = Distance(m.X, m.Z, target.X, target.Z);
        // A tower boss uses its specials on the pets it fights (inferred: the Pet Tower bosses run the MVP scripts).
        if (m.Template.Skills != null && !m.SpecialsOwnedByMvp && TryBossSkill(m, null, target, dist, now)) return;
        if (dist <= m.Template.AttackRange + 0.5f && LineOfFire(m, target.X, target.Z))
        {
            EndDetour(m);
            if (m.Moving)
            {
                m.Moving = false;
                SendStop(m, now);
            }
            if (now >= m.NextSwingMs && AttackPet != null)
            {
                m.NextSwingMs = now + m.SwingIntervalMs;
                m.Face = Angle(m.X, m.Z, target.X, target.Z);
                _loop.TrackRuntimeDetached("monster pet attack", () => AttackPet(m, target));
            }
            return;
        }
        if (m.Template.SpeedCm <= 0) return;
        if (!m.Moving || now >= m.NextChaseMs && !m.Detouring)
        {
            if (NextDetourLeg(m, map, target.X, target.Z)) return;
            m.NextChaseMs = now + 400;
            float dx = target.X - m.X, dz = target.Z - m.Z;
            float go = Math.Min(MaxSegment, dist - m.Template.AttackRange * 0.8f);
            if (go > 0.2f ? !WalkTo(m, map, m.X + dx / dist * go, m.Z + dz / dist * go, 1f) : dist <= m.Template.AttackRange + ReachSlack)
                WalkAround(m, map, target.X, target.Z, now);
        }
    }

    private void Fight(MonsterUnit m, MapInstance map, long now)
    {
        var target = m.Target!;
        UpdateHatred(m, now); // MonsterService.Hatred: decline, and entries gone stale or far dropped
        bool hidden = TargetHidden?.Invoke(target) == true;
        // A sleeping bot (its map has no real player) takes no part in a fight: it neither acts nor is written.
        bool lost = target.Role == null || target.Dead || target.SceneLoading || Bots.BotBrain.Sleeps(target) || !hidden && TargetVisible?.Invoke(m, target) == false
                    || target.WorldScene != m.WorldScene || OutOfLeash(m, target.Position.X, target.Position.Z) || !m.ThreatTable.ContainsKey(target);
        if (lost)
        {
            // Attackers still near: it fights on, instead of resetting while it is being hit (inferred: the one with the
            // most hatred, the nearest among equals).
            if (NextHated(m, target) is { } next) SetTarget(m, next);
            else Disengage(m, map);
            return;
        }
        if (hidden)
        {
            HoldForHidden(m, map, target, now);
            return;
        }
        m.HiddenSinceMs = 0;
        if (m.BusyUntilMs > now)
        {
            // A special skill is being cast: the boss holds its ground and does not swing.
            if (m.Moving)
            {
                m.Moving = false;
                SendStop(m, now);
            }
            return;
        }
        float dist = Distance(m, target);
        if (m.Template.Skills != null && !m.SpecialsOwnedByMvp && TryBossSkill(m, target, null, dist, now)) return;
        bool inReach = dist <= m.Template.AttackRange + 0.5f && LineOfFire(m, target.Position.X, target.Position.Z);
        // AIConfig _iIsSurround: walk to a slot around the target instead, between swings (MonsterService.Surround).
        // A way round a wall runs before the surround ring: a step toward the slot would turn it back into the wall.
        // A slot with no line to the target (behind a wall) is not taken: the monster would leave its shot to stand there.
        if (!(inReach && SwingHolds(m, now)) && (inReach || !OnDetour(m)) && SurroundSlot(m, target) is { } slot
            && SlotInLine(m, slot, target) && WalksToSlot(m, map, slot, inReach, dist, now)) return;
        if (inReach)
        {
            EndDetour(m);
            Swing(m, target, now);
            return;
        }
        if (m.Template.SpeedCm <= 0) return;
        // Chase: re-path toward the target every 400 ms or when the segment ended; a leg round an obstacle runs to its end,
        // else the straight walk pulled the monster back into the wall it was going round.
        if (!m.Moving || now >= m.NextChaseMs && !m.Detouring)
        {
            if (NextDetourLeg(m, map, target.Position.X, target.Position.Z)) return;
            m.NextChaseMs = now + ChaseRepathMs;
            float dx = target.Position.X - m.X, dz = target.Position.Z - m.Z;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            float go = Math.Min(MaxSegment, len - m.Template.AttackRange * ApproachShare);
            // An obstacle on the straight line is walked around, as FightPet does (#398); so is a wall between a monster
            // already in range and its target.
            if (go > MinChaseStep ? !WalkTo(m, map, m.X + dx / len * go, m.Z + dz / len * go, 1f) : len <= m.Template.AttackRange + ReachSlack)
                WalkAround(m, map, target.Position.X, target.Position.Z, now);
        }
    }

    /// <summary>
    /// (inferred) A monster swings or shoots only along a line the nav grid lets it walk: an Archer Skeleton shot through
    /// the wall of the Pyramid at a player in range on the other side. The client data has no line
    /// of sight for server-driven attacks (its normal attacks carry _iPassBlock 0); a wall is the cells the nav grid does
    /// not let anyone stand on. A monster that cannot walk (SpeedCm 0: Mandragora, Greatest General) cannot go round a
    /// wall either, so it hits as before rather than stand helpless behind a pillar (inferred).
    /// </summary>
    private bool LineOfFire(MonsterUnit m, float x, float z) =>
        m.Template.SpeedCm <= 0 || LineOfFire(_worldData.Map(m.SceneEntry)?.Nav, m.X, m.Y, m.Z, x, z);

    internal static bool LineOfFire(NavGrid? nav, float fromX, float fromY, float fromZ, float x, float z)
    {
        if (nav == null) return true;
        // A player at the edge of a wall may stand in a cell the grid marks blocked (NavGrid.NearestWalkable, as the walk
        // check allows): the line runs to the walkable cell beside it.
        if (nav.NearestWalkable(x, z, fromY) is { } end) (x, z) = (end.X, end.Z);
        // The line stops short of the target, whose own cell may be one the grid does not count as walkable (an edge).
        float dx = x - fromX, dz = z - fromZ, len = MathF.Sqrt(dx * dx + dz * dz);
        if (len <= TargetCellSlack) return true;
        float t = (len - TargetCellSlack) / len;
        return nav.CanWalk(fromX, fromY, fromZ, fromX + dx * t, fromZ + dz * t);
    }

    private const float TargetCellSlack = 0.5f;

    /// <summary>The swing reach a target in range is given (Fight's and FightPet's in-reach test).</summary>
    private const float ReachSlack = 0.5f;

    /// <summary>
    /// The fight is lost at this point: a target the monster could not hit without leaving its leash circle
    /// (AIConfig _iUnFightType 1, _iUnFightParam cm, equal to _iChaseDistance in 50 of the 67 rows that have it).
    /// (inferred) The circle bounds where the monster may chase, not where its attacker stands: a player who hits it
    /// from range beyond the circle is still fought, from its edge, while the monster reaches him. One that cannot walk
    /// reaches only from where it stands.
    /// </summary>
    private static bool OutOfLeash(MonsterUnit m, float x, float z) =>
        Distance(LeashX(m), LeashZ(m), x, z) > m.Template.LeashDistance + (m.Template.SpeedCm > 0 ? m.Template.AttackRange + ReachSlack : 0);

    /// <summary>In reach of its player: stand and swing when the swing interval allows.</summary>
    private void Swing(MonsterUnit m, GameSession target, long now)
    {
        if (m.Moving)
        {
            m.Moving = false;
            SendStop(m, now);
        }
        if (now >= m.NextSwingMs && Attack != null)
        {
            m.NextSwingMs = now + m.SwingIntervalMs;
            m.Face = Angle(m.X, m.Z, target.Position.X, target.Position.Z);
            _loop.TrackRuntimeDetached("monster attack", () => Attack(m, target));
        }
    }

    /// <summary>
    /// The target hid (Hiding, Cloaking, Camouflage: "invisible and untargetable"), which the client gives no monster rule
    /// for (#648, inferred): the monster turns to another player it hates and can see, else to a tower pet of its room;
    /// with neither it stands and keeps the hidden player, unhealed, until HateClearTime passes, as an entry that stops
    /// growing is dropped (MonsterService.Hatred), and then gives up. It takes the player again once seen.
    /// </summary>
    private void HoldForHidden(MonsterUnit m, MapInstance map, GameSession hidden, long now)
    {
        if (VisibleHated(m, hidden) is { } other)
        {
            SetTarget(m, other);
            return;
        }
        if (NearestTowerPet(m, map) is { } pet)
        {
            m.HiddenSinceMs = 0; // the pet fight is no time spent waiting for the hidden player
            Engage(m, pet);
            return;
        }
        if (m.HiddenSinceMs == 0) m.HiddenSinceMs = now;
        else if (HatredParams.ClearTimeMs > 0 && now - m.HiddenSinceMs >= HatredParams.ClearTimeMs)
        {
            Disengage(m, map);
            return;
        }
        if (m.Moving)
        {
            m.Moving = false;
            SendStop(m, now);
        }
    }

    /// <summary>The player it hates most among the ones it can still fight and see, the hidden one aside; none removed.</summary>
    private GameSession? VisibleHated(MonsterUnit m, GameSession hidden) => m.ThreatTable
        .Where(e => e.Key != hidden && e.Key.Role != null && !e.Key.Dead && !e.Key.SceneLoading && e.Key.WorldScene == m.WorldScene
            && TargetVisible?.Invoke(m, e.Key) != false && !OutOfLeash(m, e.Key.Position.X, e.Key.Position.Z))
        .OrderByDescending(e => e.Value.Value).ThenBy(e => Distance(m.X, m.Z, e.Key.Position.X, e.Key.Position.Z))
        .Select(e => e.Key).FirstOrDefault();

    /// <summary>The nearest live tower pet of the monster's room within its leash.</summary>
    private static TowerPetUnit? NearestTowerPet(MonsterUnit m, MapInstance map) => m.InstanceId == 0 ? null : map.Units
        .OfType<TowerPetUnit>().Where(p => !p.Dead && p.Hp > 0 && p.WorldScene == m.WorldScene && !OutOfLeash(m, p.X, p.Z))
        .OrderBy(p => Distance(m.X, m.Z, p.X, p.Z)).FirstOrDefault();

    private GameSession? NextHated(MonsterUnit m, GameSession lost)
    {
        m.ThreatTable.Remove(lost);
        // Dictionary allows Remove while it is enumerated.
        foreach (var p in m.ThreatTable.Keys)
            if (p.Role == null || p.Dead || p.SceneLoading || p.WorldScene != m.WorldScene || TargetVisible?.Invoke(m, p) == false
                || OutOfLeash(m, p.Position.X, p.Position.Z))
                m.ThreatTable.Remove(p);
        if (m.ThreatTable.Count == 0) return null;
        return m.ThreatTable.OrderByDescending(e => e.Value.Value)
            .ThenBy(e => Distance(m.X, m.Z, e.Key.Position.X, e.Key.Position.Z)).First().Key;
    }

    /// <summary>A straight walk failed: the first leg of a route around the obstacle, at most once in <see cref="PathBackoffMs"/>, as the search runs inside the monster tick.</summary>
    private bool WalkAround(MonsterUnit m, MapInstance map, float x, float z, long now)
    {
        if (now < m.NextPathMs || _worldData.Map(m.SceneEntry)?.Nav is not { } nav) return false;
        m.NextPathMs = now + PathBackoffMs;
        var goal = (x, z); // the target as it stands: NextDetourLeg measures its drift from here
        // A target in a blocked edge cell is reached at the walkable cell beside it; FindPath refuses a blocked goal.
        if (nav.NearestWalkable(x, z, m.Y) is { } end) (x, z) = (end.X, end.Z);
        var route = nav.FindPath(m.X, m.Y, m.Z, x, z, MaxSegment, DetourNodes);
        if (route == null) return false;
        var legs = new Queue<(float X, float Z)>(route.Where(p => Distance(m.X, m.Z, p.X, p.Z) > 0.2f).Select(p => (p.X, p.Z)));
        if (legs.Count == 0 || !WalkTo(m, map, legs.Peek().X, legs.Peek().Z, 1f)) return false;
        legs.Dequeue();
        (m.Detour, m.DetourGoal, m.Detouring) = (legs, goal, true);
        return true;
    }

    /// <summary>A leg of the way round ended: the next one, while the target stays within <see cref="DetourDrift"/> of
    /// where the route was found (inferred). Without it the straight chase walked the monster back into the wall the first
    /// leg led it away from.</summary>
    private bool NextDetourLeg(MonsterUnit m, MapInstance map, float targetX, float targetZ)
    {
        if (m.Moving || m.Detour is not { Count: > 0 } legs
            || Distance(m.DetourGoal.X, m.DetourGoal.Z, targetX, targetZ) > DetourDrift)
        {
            if (!m.Moving) EndDetour(m);
            return false;
        }
        var (toX, toZ) = legs.Peek();
        var goal = m.DetourGoal;
        if (!WalkTo(m, map, toX, toZ, 1f))
        {
            EndDetour(m);
            return false;
        }
        legs.Dequeue();
        (m.Detour, m.DetourGoal, m.Detouring) = (legs, goal, true);
        return true;
    }

    private bool SlotInLine(MonsterUnit m, (float X, float Z) slot, GameSession target) => m.Template.SpeedCm <= 0
        || LineOfFire(_worldData.Map(m.SceneEntry)?.Nav, slot.X, m.Y, slot.Z, target.Position.X, target.Position.Z);

    /// <summary>A way round under way: walking one of its legs, or between them.</summary>
    private static bool OnDetour(MonsterUnit m) => m.Detouring && m.Moving || m.Detour is { Count: > 0 };

    private static void EndDetour(MonsterUnit m)
    {
        m.Detouring = false;
        m.Detour = null;
    }

    /// <summary>How far the target may move from where a way round was found before it is searched again (inferred).</summary>
    private const float DetourDrift = 2f;

    private const int PathBackoffMs = 1000;

    /// <summary>The cells one search round an obstacle may expand, inside the monster tick: a target on a walkable island the
    /// monster cannot reach would otherwise cost the full FindPath budget every <see cref="PathBackoffMs"/> (the same budget
    /// as the player walk check, SceneService.DetourNodes; inferred).</summary>
    private const int DetourNodes = 4000;

    private void Disengage(MonsterUnit m, MapInstance map)
    {
        m.ThreatTable.Clear();
        EndBossSkills(m, interrupt: true);
        SetTarget(m, null);
        m.PetTarget = null;
        EndDetour(m);
        if (m.March is { } march)
        {
            // Back on its way from where the fight ended, not home, and to the goal again if the fight drew it off.
            march.Route.Clear();
            march.Arrived = false;
            march.Failures = 0;
            return;
        }
        m.Returning = true;
        if (m.Template.SpeedCm > 0) WalkTo(m, map, m.Home.X, m.Home.Z, 2f); // buff 901501: +100 % MSPD on the way back
    }

    private void Roam(MonsterUnit m, MapInstance map)
    {
        double angle = _random.NextDouble() * Math.PI * 2;
        float r = (float)(_random.NextDouble() * m.Template.RoamDistance);
        WalkTo(m, map, m.Home.X + (float)Math.Cos(angle) * r, m.Home.Z + (float)Math.Sin(angle) * r, 1f);
    }

    /// <summary>One straight Walk segment when the nav grid allows it; false when none started.</summary>
    private bool WalkTo(MonsterUnit m, MapInstance map, float x, float z, float speedFactor)
    {
        if (m.Dead || Forbidden?.Invoke(m, ForbiddenState.Walk) == true) return false;
        var nav = _worldData.Map(m.SceneEntry)?.Nav;
        float? y = nav?.WalkHeight(x, z, m.Y) ?? m.Y;
        if (y == null || nav != null && !nav.CanWalk(m.X, m.Y, m.Z, x, z)) return false;
        float dx = x - m.X, dz = z - m.Z, len = MathF.Sqrt(dx * dx + dz * dz);
        if (len < 0.1f) return false;
        long now = NowMs;
        float speed = m.SpeedCm(now) / 100f * speedFactor;
        m.FromX = m.X; m.FromY = m.Y; m.FromZ = m.Z;
        m.ToX = x; m.ToY = y.Value; m.ToZ = z;
        m.StartMs = now;
        m.EndMs = now + (long)Math.Max(1, len / speed * 1000);
        m.SegmentSpeed = speed;
        m.Moving = true;
        EndDetour(m); // any other walk ends a way round; WalkAround and NextDetourLeg set it again
        m.Face = Angle(m.X, m.Z, x, z);
        _loop.TrackRuntimeDetached("monster move", () => _world.MoveUnitAsync(m, new MovementChangeNtf
        {
            Uid = m.Uid,
            TransType = MovementTransitionType.MoveTransNormal,
            MovementInfo = new MovementInfo
            {
                Pos = new Vec3 { X = m.X, Y = m.Y, Z = m.Z },
                ServerTime = now,
                MoveDuration = (int)(m.EndMs - now),
                Face = m.Face,
                MoveType = MovementType.MoveTypeWalk,
                MovementWalk = new MovementWalk { Dir = m.Face, Speed = speed, Acc = 0, EndHeight = y.Value },
            },
        }));
        return true;
    }

    private static MovementChangeNtf Stop(MonsterUnit m, long now) => new()
    {
        Uid = m.Uid,
        TransType = MovementTransitionType.MoveTransNormal,
        MovementInfo = new MovementInfo { Pos = m.Pos, ServerTime = now, Face = m.Face, MoveType = MovementType.MoveTypeNone },
    };

    public static AOIAttrChange Hp(MonsterUnit m) => new()
    {
        EntityUuid = (ulong)m.Uid,
        Property = { new AoIProperty { Idx = 2000, Data = m.Dead ? 0 : m.Hp } },
    };

    // ---- death and respawn ----

    /// <summary>
    /// HP reached 0: HP 0, the Dead state to every viewer, the corpse removed after
    /// _iBodyRemainTime, a replacement after the group's respawn time.
    /// </summary>
    public async Task KillAsync(MonsterUnit m)
    {
        if (m.Dead) return;
        // A corpse must not slide on: stop it where it is, and tell the viewers before they see it die.
        if (m.Moving)
        {
            long stoppedAt = NowMs;
            m.Advance(stoppedAt);
            m.Moving = false;
            await _world.MoveUnitAsync(m, new MovementChangeNtf { Uid = m.Uid, MovementInfo = m.CurrentMovement(stoppedAt) });
        }
        m.Dead = true;
        m.Moving = false;
        m.ThreatTable.Clear();
        EndBossSkills(m, interrupt: true);
        SetTarget(m, null);
        m.PetTarget = null;
        await _world.ToUnitViewersAsync(m, CombatService.AoiAttrChange, Hp(m));
        await _world.ToUnitViewersAsync(m, CombatService.EntityBaseChange, m.StateChange());
        if (m.RuntimeMap.Kind != RuntimeMapKind.PublicLine)
        {
            // Private/event room ownership stays with InstanceService; its one-shot corpse timer does not
            // retain a public-line spawn state after room teardown.
            // The corpse is its map's unit only: it leaves on that map's loop, without the realm (stage E1.5, Q167).
            // A corpse the room's teardown already retired is left alone (its map may be gone).
            _loop.ScheduleRuntime(m.WorldScene, TimeSpan.FromMilliseconds(m.Template.BodyRemainMs + 200),
                () => m.Removed ? Task.CompletedTask : _world.RemoveUnitAsync(m), "room corpse removal");
            return;
        }
        if (!SpawnsOf(m.RuntimeMap).TryGetValue(m.RuntimeMap, out var state) || state.Retired) return;
        Schedule(state, TimeSpan.FromMilliseconds(m.Template.BodyRemainMs + 200), async () =>
        {
            if (state.Retired) return;
            if (!state.Units.Remove(m)) return;
            await _world.RemoveUnitAsync(m);
            if (state.Retired) return;
            if (m.Group.Id < 0) return; // single spawn: no group respawn
            if (state.UsedPoints.TryGetValue(m.Group.Id, out var used)) used.Remove(m.Home.Id);
            ScheduleRespawn(state, m.RuntimeMap, m.Group, m.Home, m.Template.NpcId);
        });
    }

    // Keep only spawn data for the cooldown. Capturing the removed unit here also kept its
    // combat, skill and reward graphs alive long after the corpse left the map.
    private void ScheduleRespawn(SpawnState state, RuntimeMapKey runtime, SpawnGroup group, SpawnPoint home, int npcId)
    {
        Schedule(state, TimeSpan.FromSeconds(Math.Max(1, group.RespawnSeconds)), async () =>
        {
            if (state.Retired || _worldData.Map(runtime.SceneEntry) is not { } map) return;
            await SpawnAsync(runtime, state, map, group, npcId, HomeIfFree(state, group, home));
        });
    }

    /// <summary>
    /// A replacement comes back at the dead monster's own spawn point (inferred). A pool group spreads its Total over
    /// more points than it fills (Shipwreck Labyrinth: 123 of 165), so a replacement at any free point of the map left
    /// the rooms a player hunts in emptier with every kill. Another replacement may have taken the point meanwhile:
    /// then any free one.
    /// </summary>
    private static SpawnPoint? HomeIfFree(SpawnState state, SpawnGroup group, SpawnPoint home) =>
        state.UsedPoints.TryGetValue(group.Id, out var used) && used.Contains(home.Id) ? null : home;

    public static float Distance(WorldUnit u, GameSession p) => Distance(u.X, u.Z, p.Position.X, p.Position.Z);

    public static float Distance(float ax, float az, float bx, float bz)
    {
        float dx = ax - bx, dz = az - bz;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Facing in degrees as WalkReq.dir (0 = +z, clockwise toward +x).</summary>
    public static float Angle(float fromX, float fromZ, float toX, float toZ)
    {
        float deg = MathF.Atan2(toX - fromX, toZ - fromZ) * 180f / MathF.PI;
        return deg < 0 ? deg + 360 : deg;
    }
}
