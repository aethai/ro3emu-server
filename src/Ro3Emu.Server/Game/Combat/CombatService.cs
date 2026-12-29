using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>A player's running auto-attack: the server repeats the normal attack.</summary>
public sealed class AttackLoop
{
    public long OutOfReachSinceMs { get; set; }
    public required MonsterUnit Target { get; init; }
    public required int SkillId { get; set; }
    public long NextSwingMs { get; set; }
    public float StartX { get; set; }
    public float StartZ { get; set; }
    /// <summary>Started while the player still walked: the stop that follows at once is where the loop really starts.</summary>
    public bool StartedWalking { get; set; }
    public long StartMs { get; init; }
    /// <summary>The walk speed (m/s) and the last walk message when the loop started (CombatService.PlayerMoved).</summary>
    public float ArrivalSpeed { get; init; }
    public DateTime WalkFromUtc { get; init; }
}

/// <summary>
/// Combat: lock (31029), casts (31102) with the server-driven auto-attack loop, swings (31100) and
/// hits at the template's hit moment (31101), HP through 31048 / 31008, the fight stance bit, monster attacks on players,
/// player death (31049 state) and revive (31013), regeneration. The damage formula is reconstructed from the operand
/// names and constants the client carries (§3.6): everything there is marked inferred.
/// </summary>
public sealed partial class CombatService : IShardTicker
{
    public const uint LockEnemy = 31029;
    public const uint UseSkill = 31102;
    public const uint UseInSkill = 31100;
    public const uint SkillHit = 31101;
    public const uint SkillEnd = 31103;
    public const uint SkillInterrupt = 31124;
    public const uint AoiAttrChange = 31048;
    public const uint EntityBaseChange = 31049;
    public const uint Relive = 31013;
    public const uint ReviveInfo = 30112;

    private const int AttrStatus = 2701;
    internal const long FightBit = 1L << 15;           // eObjectStateBattling (16)
    private const long CutSceneProtectionMs = 120_000;
    private const long AttackOutOfReachMs = 3000; // (inferred) a loop on a target it cannot reach ends instead of waiting for ever
    private const long OutOfCombatMs = 10000;          // PublicParamConfig.OutOfCombatTime
    internal const long RegenIntervalMs = 5000;         // PublicParamConfig.AutoRecoverInterval
    public const uint SkillCdUpdate = 31113;

    private readonly World _world;
    private readonly MonsterService _monsters;
    private readonly CharacterService _character;
    private readonly SkillService _skills;
    private readonly SceneService _scene;
    private readonly BuffService _buffs;
    private readonly WorldData _worldData;
    private readonly SessionRegistry _sessions;
    private readonly GameData _data;
    private readonly GameLoop _loop;
    private readonly ILogger<CombatService> _log;
    private readonly ServerOptions _options;
    /// <summary>The combat dice (hit, damage float, crit, effect procs). Tests whose subject is not chance swap in
    /// fixed rolls, so a prepared lethal basic attack cannot randomly miss (the "first swing missed" flaky class).</summary>
    internal CombatRolls Rolls { get; set; } = new();
    private long _sessionIds;
    /// <summary>Monsters whose fight bit is set, by the loop of their map: each loop's out-of-combat check walks its own
    /// instead of every unit of every map each tick. Entries leave on the clear, or at that loop's next tick once the unit
    /// is off its map (its map may be closed and unplaced by then, so the loop is not looked up again).</summary>
    private readonly ShardLocal<HashSet<MonsterUnit>> _fightingMonsters;

    public const int BeforeKilledOrderTower = -200;
    public const int BeforeKilledOrderDungeon = -100;
    internal const int GuardianHookOrder = -100;
    /// <summary>EffectData 1000002, the hit effect a monster's normal swing shows on players and tower pets too.</summary>
    internal const int DefaultHitEffect = 1000002;

    internal long NextSessionId() => Interlocked.Increment(ref _sessionIds); // every map's loop draws from it
    internal PetCombatService PetCombat { get; private set; } = null!;
    internal void BindPets(PetCombatService pets) => PetCombat = pets;
    internal CombatEffectsService Effects { get; private set; } = null!;
    internal void BindEffects(CombatEffectsService effects) => Effects = effects;
    internal SkillCastingService Casting { get; private set; } = null!;
    internal void BindCasting(SkillCastingService casting) => Casting = casting;

    // ---- casting, protocol, channel, and stage facades (owned by SkillCastingService) ----

    public const uint SkillMove = SkillCastingService.SkillMove, TrapDamage = SkillCastingService.TrapDamage;
    public const uint SkillSlotModify = SkillCastingService.SkillSlotModify;
    public const uint UseInSkillHigh = SkillCastingService.UseInSkillHigh, ExtraUseInSkillHigh = SkillCastingService.ExtraUseInSkillHigh;
    public const uint SkillBulletHigh = SkillCastingService.SkillBulletHigh, SkillEffectHigh = SkillCastingService.SkillEffectHigh;
    public const uint SkillAffectedLegacy = SkillCastingService.SkillAffectedLegacy, SkillEffect = SkillCastingService.SkillEffect, SkillBullet = SkillCastingService.SkillBullet;
    public const uint ExtraUseInSkill = SkillCastingService.ExtraUseInSkill, SkillSelectionChange = SkillCastingService.SkillSelectionChange;
    public const uint BossSkillCd = SkillCastingService.BossSkillCd, BossClearSkillCds = SkillCastingService.BossClearSkillCds, BossAllSkillCds = SkillCastingService.BossAllSkillCds;
    public const uint DamageStatistics = SkillCastingService.DamageStatistics, SkillAffectedEx = SkillCastingService.SkillAffectedEx, TrainingOperation = SkillCastingService.TrainingOperation;
    internal const int DisplayGfx = SkillCastingService.DisplayGfx;
    internal const int SwingJitterMs = SkillCastingService.SwingJitterMs;
    internal const double MaxWalkSlackSeconds = SkillCastingService.MaxWalkSlackSeconds;
    internal const float LegJitter = SkillCastingService.LegJitter;
    internal const int ReadingBuff = SkillCastingService.ReadingBuff, BookPages = SkillCastingService.BookPages;

    /// <summary>Per-session protocol state for temporary skill slots, parameter sync signatures, modes and selection.</summary>
    public sealed class ProtocolState
    {
        public Dictionary<int, int> TemporarySlotRows { get; } = [];
        public string ParameterSignature { get; set; } = "";
        internal IReadOnlyList<SkillParameterRules.Modifier>? RefreshedModifiers { get; set; } // what the last 31132 refresh was built from
        /// <summary>Current mode per skill group (0 = default, 1+ = alternate mode).</summary>
        public Dictionary<int, int> GroupModes { get; } = [];
        public bool TrainingPaused { get; set; }
        public Dictionary<(long Target, bool White, int Tag), bool> SkillSelection { get; } = [];
    }

    public Task CastAsync(GameSession s, CastSkillReq request)
    {
        if (FormSkill?.Invoke(s, request) is int form and > 0) request.SkillId = form;
        return Casting.CastAsync(s, request);
    }
    public Task InterruptAsync(GameSession s, SkillInterruptReq? req = null) => Casting.InterruptAsync(s, req);
    internal Task RefuseCastAsync(GameSession s, CastSkillReq req, int error, long parameter) => Casting.RefuseCastAsync(s, req, error, parameter);
    internal static bool CastYields(long interruptedType, bool sameSkill, long elapsedMs, int? interruptOffsetMs) =>
        SkillCastingService.CastYields(interruptedType, sameSkill, elapsedMs, interruptOffsetMs);
    internal static bool HitPrecedesYield(long interruptedType, int impactMs, int? interruptMs, long elapsedMs) =>
        SkillCastingService.HitPrecedesYield(interruptedType, impactMs, interruptMs, elapsedMs);
    internal MonsterUnit? FindMonster(long sceneId, long uid) => Casting.FindMonster(sceneId, uid);
    internal GameSession? FindPlayer(GameSession s, long uid, bool dead = false) => Casting.FindPlayer(s, uid, dead);
    internal static bool Finite(Vec3 p) => SkillCastingService.Finite(p);
    internal static float Distance(Vec3 a, Vec3 b) => SkillCastingService.Distance(a, b);
    internal static float Range(JsonElement row) => SkillCastingService.Range(row);
    internal static string Script(JsonElement row) => SkillCastingService.Script(row);
    internal static bool IsResurrection(JsonElement row) => SkillCastingService.IsResurrection(row);
    internal static double[] Numbers(JsonElement row, string key) => SkillCastingService.Numbers(row, key);
    internal static IEnumerable<JsonElement> Tuples(JsonElement row, string key) => SkillCastingService.Tuples(row, key);
    internal bool Relation(JsonElement row, bool friendly, bool self = false, int race = 0, bool dead = false) =>
        Casting.Relation(row, friendly, self, race, dead);
    internal int ValidateTarget(GameSession s, JsonElement row, CastSkillReq req, Vec3 origin, float slack = 0, float askedRange = 0) =>
        Casting.ValidateTarget(s, row, req, origin, slack, askedRange);
    internal static Task ResetCooldownAsync(GameSession s, int group) => SkillCastingService.ResetCooldownAsync(s, group);
    internal static Task CutCooldownAsync(GameSession s, int group, long ms) => SkillCastingService.CutCooldownAsync(s, group, ms);
    internal Task StartCooldownAsync(GameSession s, JsonElement row, int? askedMode = null) => Casting.StartCooldownAsync(s, row, askedMode);
    internal static long ReducedCooldown(long ms, long percent) => SkillCastingService.ReducedCooldown(ms, percent);
    internal static long NextSwing(long planned, long now, int skillMs) => SkillCastingService.NextSwing(planned, now, skillMs);
    internal static int ImpactOffset(JsonElement? template, double point, int chantMs, int actionMs) =>
        SkillCastingService.ImpactOffset(template, point, chantMs, actionMs);
    internal static bool Live(GameSession s, ActiveSkillCast action) => SkillCastingService.Live(s, action);
    internal Task BreakForbiddenCastAsync(GameSession s) => Casting.BreakForbiddenCastAsync(s);
    internal Task CancelCastAsync(GameSession s, SkillInterruptedInfo.Types.SkillInterruptType cause) => Casting.CancelCastAsync(s, cause);
    internal void CastOnNextWalk(GameSession s, int row) => Casting.CastOnNextWalk(s, row);
    internal void PlayerWalked(GameSession s, WalkReq walk) => Casting.PlayerWalked(s, walk);
    public void PlayerMoved(GameSession s) => Casting.PlayerMoved(s);
    public JsonElement? EffectiveSkillRow(GameSession session, int requestedRowId) => Casting.EffectiveSkillRow(session, requestedRowId);
    internal JsonElement? ModeRow(GameSession session, int group, int level) => Casting.ModeRow(session, group, level);
    internal JsonElement? RowInMode(int group, int level, int mode) => Casting.RowInMode(group, level, mode);
    internal Task CastForPlayerAsync(GameSession s, JsonElement row, IReadOnlyList<MonsterUnit> targets) => Casting.CastForPlayerAsync(s, row, targets);
    public bool SkillModeAllowed(GameSession session, JsonElement row) => Casting.SkillModeAllowed(session, row);
    public bool CanQueueSkill(GameSession session, int group) => Casting.CanQueueSkill(session, group);
    public Task RefreshSkillParametersAsync(GameSession session) => Casting.RefreshSkillParametersAsync(session);
    internal static long CooldownEnd(GameSession session, int group, int mode) => SkillCastingService.CooldownEnd(session, group, mode);
    public Task SendCastTimelineAsync(GameSession caster, UseInSkillInfo info, bool highLevel = false, bool extra = false) =>
        Casting.SendCastTimelineAsync(caster, info, highLevel, extra);
    public Task PlaySkillAnimationAsync(GameSession s, int skillId) => Casting.PlaySkillAnimationAsync(s, skillId);
    public Task SendMonsterTimelineAsync(MonsterUnit monster, UseInSkillInfo info, bool highLevel = false, bool extra = false) =>
        Casting.SendMonsterTimelineAsync(monster, info, highLevel, extra);
    public Task SendSkillEffectAsync(GameSession source, SkillEffectDisplayNotify effect, bool highLevel = false) =>
        Casting.SendSkillEffectAsync(source, effect, highLevel);
    internal Task SendGfxAtAsync(GameSession owner, MonsterUnit at, long effect, long skill) => Casting.SendGfxAtAsync(owner, at, effect, skill);
    public Task SendSkillBulletAsync(GameSession source, SkillFixTimeBulletNotify bullet, bool highLevel = false) =>
        Casting.SendSkillBulletAsync(source, bullet, highLevel);
    internal Task SendHitBulletsAsync(IEnumerable<GameSession> viewers, JsonElement row, SkillHitInfo hit, long masterId) =>
        Casting.SendHitBulletsAsync(viewers, row, hit, masterId);
    internal static bool FalconHigh(JsonElement row) => SkillCastingService.FalconHigh(row);
    internal Task CastAutoFalconAsync(GameSession s, JsonElement row, IReadOnlyList<MonsterUnit> targets) =>
        Casting.CastAutoFalconAsync(s, row, targets);
    internal static bool WargStrikeHigh(JsonElement row) => SkillCastingService.WargStrikeHigh(row);
    internal int HitShowPoint(JsonElement row) => Casting.HitShowPoint(row);
    internal static bool IsArrowStorm(JsonElement row) => SkillCastingService.IsArrowStorm(row);
    internal Task CastAutoWolfAsync(GameSession s, JsonElement row, IReadOnlyList<MonsterUnit> targets) =>
        Casting.CastAutoWolfAsync(s, row, targets);
    public Task SetSkillTargetSelectionAsync(GameSession viewer, WorldUnit target, int skillTag, bool white, bool enabled) =>
        Casting.SetSkillTargetSelectionAsync(viewer, target, skillTag, white, enabled);
    public Task BossCooldownStartedAsync(MonsterUnit boss, int skillId, long endMs) => Casting.BossCooldownStartedAsync(boss, skillId, endMs);
    public Task BossCooldownSnapshotAsync(GameSession viewer, BossAllSkillShowCdReq request) => Casting.BossCooldownSnapshotAsync(viewer, request);
    public Task ClearSceneSkillProtocolAsync(GameSession viewer) => Casting.ClearSceneSkillProtocolAsync(viewer);
    public Task RecordDamageStatisticAsync(GameSession source, DamageStatistics entry) => Casting.RecordDamageStatisticAsync(source, entry);
    public Task TrainingOperationAsync(GameSession session, BattleTrainingGroundOpReq request) => Casting.TrainingOperationAsync(session, request);
    internal static (double Point, JsonElement Row)[] ChannelHits(JsonElement row, JsonElement? show) => SkillCastingService.ChannelHits(row, show);
    internal Task<bool> StartChannelAsync(GameSession s, ActiveSkillCast action) => Casting.StartChannelAsync(s, action);
    internal static int ReadingCost(JsonElement row) => SkillCastingService.ReadingCost(row);
    internal Task EndReadingAsync(GameSession s, ActiveSkillCast action) => Casting.EndReadingAsync(s, action);
    internal static bool ComesFromALoop(string script, int buff) => SkillCastingService.ComesFromALoop(script, buff);
    internal Task<JsonElement> CrossRipperRowAsync(GameSession s, JsonElement row) => Casting.CrossRipperRowAsync(s, row);
    internal static ActiveSkillCast WithRow(ActiveSkillCast action, JsonElement row) => SkillCastingService.WithRow(action, row);
    internal Task EnergyReleaseAsync(GameSession s, ActiveSkillCast action) => Casting.EnergyReleaseAsync(s, action);
    internal Task HighEnergyTakeOffAsync(GameSession s, ActiveSkillCast action) => Casting.HighEnergyTakeOffAsync(s, action);
    internal bool ReturnsToShadow(GameSession s, JsonElement row) => Casting.ReturnsToShadow(s, row);
    internal Vec3? ShadowAt(GameSession s) => Casting.ShadowAt(s);
    internal void LeaveShadow(GameSession s, ActiveSkillCast action) => Casting.LeaveShadow(s, action);
    internal Task ReturnToShadowAsync(GameSession s, ActiveSkillCast action) => Casting.ReturnToShadowAsync(s, action);
    internal int SkillMs(GameSession s, JsonElement row) => Casting.SkillMs(s, row);
    internal bool SwingPlayedOut(ActiveSkillCast? active, long nowMs) => Casting.SwingPlayedOut(active, nowMs);
    internal Task<bool> AdmitAutomaticCostAsync(GameSession s, JsonElement row, CastSkillReq req, long sessionId) =>
        Casting.AdmitAutomaticCostAsync(s, row, req, sessionId);
    internal bool Learned(GameSession s, JsonElement row) => Casting.Learned(s, row);
    internal Task StartCastAsync(GameSession s, JsonElement row, CastSkillReq req, long id, SkillObject? actor = null, int leadMs = 0) =>
        Casting.StartCastAsync(s, row, req, id, actor, leadMs);
    internal Task SwingAsync(GameSession s, MonsterUnit target, int skillId, long castId) => Casting.SwingAsync(s, target, skillId, castId);
    internal static bool SkillAreaContains(JsonElement row, Vec3 origin, Vec3 requested, float face, Vec3 point) =>
        PetCombatService.SkillAreaContains(row, origin, requested, face, point);
    internal static bool RaisesDamage(long attribute, int element) => PetCombatService.RaisesDamage(attribute, element);
    internal void ClearEventAttack(GameSession s) => _eventAttacks.Remove(s);

    // ---- effect, boss, buff-rule, and stealth facades (owned by CombatEffectsService) ----

    internal const int StealthCategory = CombatEffectsService.StealthCategory;
    internal const int DetectionCategory = CombatEffectsService.DetectionCategory;
    internal static bool StealthBuff(BuffConfig row) => CombatEffectsService.StealthBuff(row);
    internal bool Stealthed(GameSession player) => Effects.Stealthed(player);
    internal int DetectionRadiusCm(GameSession player) => Effects.DetectionRadiusCm(player);
    internal bool CanSee(GameSession viewer, GameSession subject) => Effects.CanSee(viewer, subject);
    internal bool Hostile(GameSession source, GameSession target) => Effects.Hostile(source, target);
    internal static bool LocksItsTarget(JsonElement row) => CombatEffectsService.LocksItsTarget(row);
    internal List<MonsterUnit> SelectEnemies(GameSession s, ActiveSkillCast action, Vec3 center, float? radiusOverride = null) =>
        Effects.SelectEnemies(s, action, center, radiusOverride);
    internal List<MonsterUnit> MonstersInCastArea(GameSession s, ActiveSkillCast action) => Effects.MonstersInCastArea(s, action);
    internal Task ApplyEffectsAsync(GameSession s, ActiveSkillCast action, Vec3 center, SkillObject? field = null,
        IReadOnlyList<MonsterUnit>? chosenTargets = null, IReadOnlyList<GameSession>? chosenAllies = null) =>
        Effects.ApplyEffectsAsync(s, action, center, field, chosenTargets, chosenAllies);
    internal Task ResolveCastAsync(GameSession s, ActiveSkillCast action) => Effects.ResolveCastAsync(s, action);
    internal static int[] CleanseKinds(JsonElement row) => SkillCleanse.Kinds(row);
    internal static bool Cleanses(int[] kinds, BuffConfig buff) => SkillCleanse.Cleanses(kinds, buff);
    internal Task CastExtraAsync(GameSession s, JsonElement row, IReadOnlyList<MonsterUnit> targets, bool parametersApplied = false,
        long sessionId = 0) =>
        Effects.CastExtraAsync(s, row, targets, parametersApplied, sessionId);
    internal Task CastExtraOnAlliesAsync(GameSession s, JsonElement row, IReadOnlyList<GameSession> allies) =>
        Effects.CastExtraOnAlliesAsync(s, row, allies);
    internal Task CastExtraOnPlayerAsync(GameSession source, SkillConfig row, GameSession target) =>
        Effects.CastExtraOnPlayerAsync(source, row, target);
    internal Task CreateZoneAsync(GameSession s, JsonElement row, int npc, Vec3 center, int intervalMs, int durationMs) =>
        Effects.CreateZoneAsync(s, row, npc, center, intervalMs, durationMs);
    internal JsonElement ExtraRow(GameSession s, JsonElement row) => Effects.ExtraRow(s, row);
    internal List<GameSession> AlliesNear(GameSession s, Vec3 center, float radius) => Effects.AlliesNear(s, center, radius);
    internal List<MonsterUnit> MonstersNear(GameSession s, Vec3 center, float radius) => Effects.MonstersNear(s, center, radius);
    internal bool RollBuff(JsonElement tuple, out int id, out int duration) => Effects.RollBuff(tuple, out id, out duration);
    internal bool RollHostileBuff(JsonElement tuple, GameSession? sourcePlayer, WorldUnit? sourceUnit,
        GameSession? targetPlayer, MonsterUnit? targetMonster, out int id, out int duration) =>
        Effects.RollHostileBuff(tuple, sourcePlayer, sourceUnit, targetPlayer, targetMonster, out id, out duration);
    internal static IReadOnlyDictionary<string, (CombatEffectsService.DisplaceKind Kind, int DescIndex, float Metres)> Displacements =>
        CombatEffectsService.Displacements;
    internal static IReadOnlyDictionary<string, int> MovementEffectOverrides => CombatEffectsService.MovementEffectOverrides;
    internal static (int Id, int Ms) MovementEffectById(GameData data, int id) => CombatEffectsService.MovementEffectById(data, id);
    internal (int Id, int Ms) MovementEffect(long scriptShow) => Effects.MovementEffect(scriptShow);
    internal static (int Id, int Ms, string Curve) FindMovementEffect(GameData data, long show) => CombatEffectsService.FindMovementEffect(data, show);
    internal Vec3 WalkableEnd(long sceneId, Vec3 start, float dx, float dz) => Effects.WalkableEnd(sceneId, start, dx, dz);
    public Task ClearSkillsAsync(GameSession s) => Effects.ClearSkillsAsync(s);
    internal Task<bool> GroundProtectsAsync(GameSession target, JsonElement? skill) => Effects.GroundProtectsAsync(target, skill);
    internal static bool InBossArea(BossSkill skill, Vec3 origin, Vec3 center, float face, float x, float z) =>
        CombatEffectsService.InBossArea(skill, origin, center, face, x, z);
    internal static (double Forward, double Side) FacingOffset(double dx, double dz, float face) =>
        CombatEffectsService.FacingOffset(dx, dz, face);
    internal Task<long> PlayBossShowAsync(MonsterUnit boss, int skillId, int ms, Vec3? at = null, float? face = null) =>
        Effects.PlayBossShowAsync(boss, skillId, ms, at, face);
    internal Task InterruptBossShowAsync(MonsterUnit boss, long session) => Effects.InterruptBossShowAsync(boss, session);
    internal int ArmorElement(GameSession p) => Effects.ArmorElement(p);
    internal Task<int> MonsterSkillHitAsync(MonsterUnit caster, JsonElement row, IEnumerable<GameSession> targets, long sourceId,
        long session = 0, int damagePercent = 100, bool bossDebuffsOnly = false, int maxHpBasisPoints = 0, int showPoint = 0) =>
        Effects.MonsterSkillHitAsync(caster, row, targets, sourceId, session, damagePercent, bossDebuffsOnly, maxHpBasisPoints, showPoint);
    internal Task<bool> MonsterStrikeAsync(MonsterUnit source, MonsterUnit target, float reach, Func<long, long> adjust) =>
        Effects.MonsterStrikeAsync(source, target, reach, adjust);
    internal (CombatEffectsService.DisplaceKind Kind, float Distance, int EffectId, int Ms)? AlsoMovesCaster(JsonElement row) =>
        Effects.AlsoMovesCaster(row);
    internal Task MoveCasterAsync(GameSession s, ActiveSkillCast action, (CombatEffectsService.DisplaceKind Kind, float Distance, int EffectId, int Ms) move) =>
        Effects.MoveCasterAsync(s, action, move);
    internal static int ElementFromBuff(GameSession s) => CombatEffectsService.ElementFromBuff(s);
    internal static DamageAttributes.Kind KindOf(MonsterTemplate t) => CombatEffectsService.KindOf(t);
    internal Task TickSkillObjectAsync(SkillObject unit) => Effects.TickSkillObjectAsync(unit);
    internal Task DisplacePlayerAsync(GameSession s, GameSession target, JsonElement row, int skillId, Vec3? center) =>
        Effects.DisplacePlayerAsync(s, target, row, skillId, center);
    internal Task HolyLightBreaksKyrieAsync(GameSession target, JsonElement row) => Effects.HolyLightBreaksKyrieAsync(target, row);

    /// <summary>
    /// Synchronous monster damage modifiers (TowerService.PowerSuppress): a pet's hit on a monster (false), a monster's hit
    /// on a pet or a player (true), after the monster's DamageRatio. A player's hit on a monster uses DamageAdjusters.
    /// </summary>
    internal OrderedHook<Func<MonsterUnit, long, bool, long>> MonsterDamageAdjusters { get; } = new("Combat.MonsterDamageAdjusters");

    /// <summary>A monster died by this player: rewards (RewardService), quest kill targets (TaskService).</summary>
    public AsyncHook<GameSession, MonsterUnit> Killed { get; } = new("Combat.Killed");
    /// <summary>Freeze and commit the lethal reward source/entitlement before publishing a lethal hit or corpse.</summary>
    public AsyncHook<GameSession, MonsterUnit> BeforeKilled { get; } = new("Combat.BeforeKilled");
    private sealed class InstanceDeathGate
    {
        internal readonly SemaphoreSlim Semaphore = new(1, 1);
        internal int Users;
    }
    /// <summary>A room's lethal admissions in order, per loop of the room's map (stage E1.3).</summary>
    private readonly ShardLocal<Dictionary<long, InstanceDeathGate>> _instanceDeathGates;

    internal async Task FinalizeLethalPublicationAsync(MonsterUnit monster)
    {
        if (!monster.Dead) return;
        if (Interlocked.Exchange(ref monster.LethalPublicationStarted, 1) != 0) return;
        await AfterLethalPublication.InvokeAsync(monster);
    }

    private async Task CommitMonsterDeathAsync(GameSession player, MonsterUnit monster, long previousHp, long damage,
        Role? recipient, Ownership.AttachmentLease? attachment, long sceneGeneration, long worldScene)
    {
        bool OriginalRecipient() => recipient != null && ReferenceEquals(player.Role, recipient)
            && ReferenceEquals(player.Attachment, attachment) && attachment?.Cancelled != true
            && !player.SceneLoading && player.SceneGeneration == sceneGeneration
            && player.WorldScene == worldScene && player.WorldScene == monster.WorldScene
            && _sessions.Contains(player);
        InstanceDeathGate? gate = null;
        // Taken once (as the pending scene work): the gate is released on this table even if the room closed meanwhile.
        var gates = monster.InstanceId != 0 ? _instanceDeathGates.ForMap(monster.WorldScene) : null;
        if (gates != null)
        {
            if (!gates.TryGetValue(monster.InstanceId, out gate))
                gates[monster.InstanceId] = gate = new();
            gate.Users++;
            await gate.Semaphore.WaitAsync();
        }
        monster.StagedLethalDamage = damage; // final damage is part of frozen dungeon history before Dealt runs
        try
        {
            if (!OriginalRecipient()) throw new OperationCanceledException("Kill recipient changed before reward admission.");
            // Reward presentation is bound to its recipient lease. Keep that binding on an awaited
            // child permit so cancellation cannot suppress an already committed cast's hit/corpse.
            await _loop.TrackAsync("durable kill reward", async () =>
            {
                foreach (var handler in BeforeKilled.Handlers)
                {
                    if (!OriginalRecipient()) throw new OperationCanceledException("Kill recipient changed during reward admission.");
                    await handler(player, monster);
                }
            });
            monster.DeathDurable = true;
            // Keep a room's concurrent lethal admissions ordered through the damage-stat update.
            // The next final-actor prehook sees all earlier durable actors and their report counters.
            if (OriginalRecipient())
                Dealt.Invoke(player, monster, damage);
        }
        catch
        {
            if (monster.RewardSettlement?.Committed == true || monster.DeathDurable)
            {
                monster.DeathDurable = true;
                monster.Hp = 0; // a retained retry may have entered at the restored 1 HP
                await _monsters.KillAsync(monster);
            }
            else if (monster.RewardSettlement?.OutcomeUnknown != true)
            {
                monster.Hp = previousHp;
                monster.RewardCommit = null;
                monster.RewardSettlement = null;
                monster.RewardRecipient = 0;
            }
            throw;
        }
        finally
        {
            if (gate != null)
            {
                gate.Semaphore.Release();
                if (--gate.Users == 0) { gates!.Remove(monster.InstanceId); gate.Semaphore.Dispose(); }
            }
        }
    }

    internal async Task SettleMonsterHitAsync(GameSession player, MonsterUnit monster, long previousHp, long damage)
    {
        var role = player.Role;
        var attachment = player.Attachment;
        long sceneGeneration = player.SceneGeneration, worldScene = player.WorldScene;
        bool OriginalRecipient() => role != null && ReferenceEquals(player.Role, role)
            && ReferenceEquals(player.Attachment, attachment) && attachment?.Cancelled != true
            && !player.SceneLoading && player.SceneGeneration == sceneGeneration
            && player.WorldScene == worldScene && player.WorldScene == monster.WorldScene
            && _sessions.Contains(player);
        try
        {
            if (monster.Hp == 0) monster.StagedLethalDamage = damage;
            // MVP's final-hit score and event damage precede the event's frozen result.
            // A training dummy can restore its HP here, so recheck lethality afterward.
            await EventDamageRecorded.InvokeAsync(player, monster, damage);
            if (!OriginalRecipient())
                throw new OperationCanceledException("Monster hit lost its original recipient during damage bookkeeping.");
            if (monster.Hp > 0)
            {
                Dealt.Invoke(player, monster, damage);
                return;
            }
            await BeforeLethalPublication.InvokeAsync(player, monster, previousHp);
            // Event settlement may await a writer. It cannot transfer the separate reward
            // source to a later role or attachment that did not land this hit.
            if (!OriginalRecipient())
                throw new OperationCanceledException("Kill recipient changed before the ordinary reward barrier.");
            await CommitMonsterDeathAsync(player, monster, previousHp, damage,
                role, attachment, sceneGeneration, worldScene);
        }
        catch (EventSettlementOutcomeUnknownException) { throw; } // retain the frozen event source and unpublished actor
        catch
        {
            // A proven reward refusal restores HP inside CommitMonsterDeathAsync. An already
            // committed event source remains frozen and is retried without another event hit.
            if (monster.Hp == 0 && !monster.DeathDurable && monster.RewardSettlement?.OutcomeUnknown != true)
                RestoreUnpublishedLethalHit(monster, previousHp);
            throw;
        }
    }

    internal async Task PublishDurableKillAsync(GameSession player, MonsterUnit monster, Func<bool> current)
    {
        // Cancellation stops further effects; the original healthy owner still observes paid kills.
        bool CanPublish() => current() && player.Owner?.State != Ownership.RoleOwnerState.RecoveryRequired;
        if (!monster.DeathDurable || monster.KillObserversStarted || !CanPublish()) return;
        monster.KillObserversStarted = true; // reserve the one callback pass across awaited observers
        foreach (var handler in Killed.Handlers) // snapshot: a service built lazily during a handler adds its own
        {
            if (!CanPublish()) break;
            try { await handler(player, monster); }
            catch (Exception e) { _log.LogError(e, "Postcommit kill observer failed for {Source}", monster.RewardSource?.Key); }
        }
    }

    /// <summary>Dungeon owners settle a loss after authoritative player death (inferred).</summary>
    public AsyncHook<GameSession> PlayerDied { get; } = new("Combat.PlayerDied");
    /// <summary>A death some owner publishes its own 30112 for (a dungeon run's revive rule, a territory battle's
    /// countdown): the generic 30-second notice is not sent then. Two notices with different times reached the
    /// client before (seen in the traffic of a dungeon death).</summary>
    public OrderedHook<Func<GameSession, bool>> ReviveInfoOwners { get; } = new("Combat.ReviveInfoOwners");

    /// <summary>A tower-owned type-7 actor died; TowerService sends 32809 and replaces it from the saved party.</summary>
    public AsyncHook<TowerPetUnit> TowerPetDied { get; } = new("Combat.TowerPetDied");

    /// <summary>A player damaged a monster (MVP statistics).</summary>
    public SyncHook<GameSession, MonsterUnit, long> Dealt { get; } = new("Combat.Dealt");

    /// <summary>Territory objective/cart owner observes committed monster HP before kill settlement.</summary>
    public AsyncHook<GameSession, MonsterUnit, long> MonsterDamageApplied { get; } = new("Combat.MonsterDamageApplied");

    /// <summary>Territory and escort owners observe effective hostile-player damage and its lethal transition.</summary>
    public SyncHook<GameSession, GameSession, long, bool> PvpDealt { get; } = new("Combat.PvpDealt");
    public AsyncHook<GameSession, GameSession> PlayerKilled { get; } = new("Combat.PlayerKilled");

    /// <summary>A monster damaged a player; the flag says the hit was lethal (MVP statistics).</summary>
    public SyncHook<MonsterUnit, GameSession, long, bool> Taken { get; } = new("Combat.Taken");

    /// <summary>A boss special's area landed (each hit moment): the boss, the skill, the cast's origin, the area's centre and
    /// the facing it was marked with. A raid trial's breakers use it (DungeonService.RaidTrials: Drake's barrels).</summary>
    internal AsyncHook<MonsterUnit, BossSkill, Vec3, Vec3, float> BossAreaLanded { get; } = new("Combat.BossAreaLanded");

    /// <summary>Effective self-skill healing for authoritative dungeon statistics (MG_Common.RoleStatisticsInfo).</summary>
    public SyncHook<GameSession, long> Healed { get; } = new("Combat.Healed");
    /// <summary>The same effective healing with the player healed: healer, recipient, amount (MvpService: Healing Volume).</summary>
    internal SyncHook<GameSession, GameSession, long> HealedRecipient { get; } = new("Combat.HealedRecipient");

    // Totem passives need the row and final target before the existing post-hit event loses that context.
    public AsyncHook<GameSession, JsonElement> CastLanded { get; } = new("Combat.CastLanded");
    /// <summary>The unit a player's casts show on (the Madogear it drives, its own body being hidden), else null.</summary>
    internal Func<GameSession, MonsterUnit?>? CastShownOn { get; set; }
    /// <summary>After a player's own cast applied its effects, with the monsters it processed and its published hit (each
    /// target's result, the allies it healed) (TalentProcs).</summary>
    internal AsyncHook<GameSession, ActiveSkillCast, IReadOnlyList<MonsterUnit>, SkillHitInfo> CastResolved { get; } = new("Combat.CastResolved");
    /// <summary>The row a cast deals its damage with once its monster targets are chosen ("For every enemy hit by [Hammer
    /// Fall], ... increases"), by their count (TalentProcs).</summary>
    internal Func<GameSession, JsonElement, int, JsonElement>? TargetCountRow { get; set; }
    /// <summary>May the caster's skill put this _kBuff1 buff on the recipient (TalentProcs: talent-gated buffs).</summary>
    internal Func<GameSession, GameSession, int, bool>? SkillBuffAllowed { get; set; }
    /// <summary>A held resonance row's gate on a skill's buff (ResonancePassives: Psalm's shield cooldown).</summary>
    internal Func<GameSession, GameSession, int, long, bool>? ResonanceBuffAllowed { get; set; } // caster, recipient, buff, cast id
    /// <summary>A held resonance row's Crit Chance on a skill row, no tuple carrying it (ResonancePassives: Melody Burst).</summary>
    internal Func<GameSession, JsonElement, double>? ResonanceCritChance { get; set; }
    public OrderedHook<Func<GameSession, MonsterUnit, JsonElement, DamageHitResult, long, long>> DamageAdjusters { get; } = new("Combat.DamageAdjusters");
    public OrderedHook<Func<GameSession, MonsterUnit, JsonElement, long, long>> ExtraHitDamage { get; } = new("Combat.ExtraHitDamage");
    public AsyncHook<GameSession, MonsterUnit, JsonElement, long> DealtAsync { get; } = new("Combat.DealtAsync");
    public OrderedHook<Func<GameSession, long, long>> ExtraHeal { get; } = new("Combat.ExtraHeal");
    public OrderedHook<Func<MonsterUnit, GameSession, DamageHitResult, long, Task<long>>> IncomingDamageAdjusters { get; } = new("Combat.IncomingDamageAdjusters");
    public AsyncHook<MonsterUnit, GameSession, long> TakenAsync { get; } = new("Combat.TakenAsync");
    /// <summary>The amount about to fall on a player, before any share, shield or lethal rule: the player, the row (a tick's buff row,
    /// null without one), whether it is a skill's or a swing's hit rather than a tick, an environment or a fixed amount, the damage.</summary>
    internal OrderedHook<Func<GameSession, JsonElement?, bool, long, long>> PlayerDamageAdjusters { get; } = new("Combat.PlayerDamageAdjusters");
    public AsyncHook<GameSession> PlayerRevived { get; } = new("Combat.PlayerRevived");

    /// <summary>
    /// Run in order once a player's own cast is accepted, before its timeline starts; each returns the milliseconds that
    /// cast must additionally wait. MountService gets a system-mount rider off first (the client holds a skill until the
    /// unit is off one, LC_State_Unit_Skill.InitSkillState), so the dismount plays and the hit follows; it
    /// lets either flight switch keep the ride. The cast is never refused here.
    /// </summary>
    public OrderedHook<Func<GameSession, int, Task<int>>> BeforeCast { get; } = new("Combat.BeforeCast");

    /// <summary>
    /// A flying mount's take-off or landing (_kScriptLogic normal_leisuremount_upper/_below) as it lands: the skill id and
    /// the point the client aimed it at (LC_MountComponent._injectSkillPos). WorldCoreService starts or ends the flight
    /// and moves the rider there; the cast hits nobody.
    /// </summary>
    public Func<GameSession, int, Vec3?, Task>? MountFlightSwitch { get; set; }

    /// <summary>
    /// Skills a player may cast without learning them, resolved like any other (a war vehicle seat's skills,
    /// VehicleSeatConfig _kMainSkills / _kSkills); their cooldowns are the ordinary SkillConfig ones.
    /// </summary>
    public OrderedHook<Func<GameSession, int, bool>> GrantedSkill { get; } = new("Combat.GrantedSkill");
    /// <summary>The player fires this skill from a seat with a crosshair (DungeonService.Cannon): the client names what it aims at.</summary>
    public Func<GameSession, int, bool>? AimsFromSeat { get; set; }
    /// <summary>World-core owns the dead player's explicit accept/decline invitation.</summary>
    public Func<GameSession, GameSession, JsonElement, Task>? ReviveOffer { get; set; }
    public Func<GameSession, int>? ReviveCheck { get; set; }
    /// <summary>World-core applies a paid World Tree skill through the same claim and dungeon quota owner.</summary>
    public Func<GameSession, GameSession, JsonElement, Task<bool>>? ReviveItemSkill { get; set; }

    public CombatService(World world, MonsterService monsters, CharacterService character, SkillService skills, SceneService scene, BuffService buffs,
        WorldData worldData, SessionRegistry sessions, GameData data, GameLoop loop, ILogger<CombatService> log,
        IOptions<ServerOptions> options)
    {
        this._options = options.Value;
        this._world = world;
        this._monsters = monsters;
        this._character = character;
        this._skills = skills;
        this._scene = scene;
        this._buffs = buffs;
        this._worldData = worldData;
        this._sessions = sessions;
        this._data = data;
        this._loop = loop;
        _instanceDeathGates = new(loop, () => []);
        _pendingSceneWork = new(loop, () => []);
        _fightingMonsters = new(loop, () => []);
        this._log = log;
        AfterLethalPublication = new("Combat.AfterLethalPublication", log, isolateErrors: true, isolateCancellation: true);
        _buffs.UnitChanged.Subscribe(PublishMonsterAttributesAsync);
        _monsters.Forbidden = _buffs.UnitForbidden;
        _monsters.TargetVisible = (m, p) => !Stealthed(p) && !Airborne(p) && _buffs.CanSeePosition(m, p.Position);
        _monsters.TargetHidden = Stealthed;
        monsters.Attack = MonsterAttackAsync;
        buffs.ImmuneDeathDeclined = PlayerDiesAsync;
        scene.Leaving.Subscribe(ClearSkillsAsync, order: SceneService.LeaveOrderCombat);
        scene.Leaving.Subscribe(buffs.ClearOnSceneAsync, order: SceneService.LeaveOrderCombat);
        character.ExtraAttributes.Subscribe(PassiveAttributes);
        character.ExtraAttributes.Subscribe(ResonanceAttributes); // Job Resonance stats (CombatService.Restraint)
        skills.Learned.Subscribe(character.RefreshStatsAsync);
        buffs.Changed.Subscribe(skills.RefreshFollowUpsAsync);
        GrantedSkill.Subscribe((s, id) => SkillConfig.Get(_data, id) is { } row && skills.FollowUpStatus(s, row) != null);
        character.ProgressHandlers.Subscribe(buffs.ReconcileEnergyAsync);
        CastResolved.Subscribe(AutoCounterOnCastAsync, order: GuardianHookOrder);
        CastResolved.Subscribe(ShieldBlockOnCastAsync, order: GuardianHookOrder);
        CastResolved.Subscribe(KingsGraceOnCastAsync, order: GuardianHookOrder);
        TakenAsync.Subscribe((_, p, damage) => damage > 0 ? ShieldBlockStruckAsync(p) : Task.CompletedTask); // monster skills too
    }

    private long Now => _loop.NowMs;

    // ---- requests ----

    public void Lock(GameSession s, LockEnemyReq req)
    {
        s.Combat.LockTarget = req.EnemyId;
        _log.LogDebug("{Name} locks {Target}", s.Role?.Name, req.EnemyId);
    }

    /// <summary>A heal's show point (player, guardian and tower pet heals): <see cref="SkillEffectData.HealPoint"/> over HitEffect's pick.</summary>
    internal int HealEffect(long scriptShow) =>
        (int)SkillEffectData.HealPoint(_data.SkillTemplateTable("Lua_Config_EffectData"), scriptShow, HitEffect(scriptShow));

    /// <summary>
    /// The template's hit EffectData (hit fx, flinch, hit sound) for SkillHitInfo.showPoint: the first in
    /// [show*100, show*100+99] whose m_kDamage has m_kActionDamge, else the first with any m_kDamage.
    /// LC_DamageHelper.CalcDamageHitPoint reads only m_kActionDamge from the show point, so a bullet entry there (Fire
    /// Bolt 1200411, Lightning Bolt 1200503, Double Strafe 1300304) showed no hit; the bullet goes in 31120 instead
    /// (<see cref="BulletEffect"/>).
    /// </summary>
    internal int HitEffect(long scriptShow)
    {
        var effects = _data.SkillTemplateTable("Lua_Config_EffectData");
        int first = 0;
        for (long id = scriptShow * 100; id < scriptShow * 100 + 100; id++)
        {
            if (SkillEffectData.Find(effects, id) is not { HasDamage: true } effect) continue;
            if (effect.HasHitReaction) return (int)id;
            if (first == 0) first = (int)id;
        }
        return first != 0 ? first : 1000002;
    }

    /// <summary>The hit effect a buff-only cast shows on the units it buffed: HitEffect's pick when it is an entry of the show's own
    /// range that draws a prefab or a flash, else 0. HitEffect's fallback 1000002 is a struck unit's hit (fx_common_hit_1, ReceivingDamage,
    /// the hit sound): a buff showing it would make every ally flinch as if struck (Sacred Lily's range 430400-430499 has no hit entry).</summary>
    internal int BuffHitEffect(long scriptShow)
    {
        int id = HitEffect(scriptShow);
        return id >= scriptShow * 100 && id < scriptShow * 100 + 100
            && SkillEffectData.Find(_data.SkillTemplateTable("Lua_Config_EffectData"), id) is { HasHitVisual: true } ? id : 0;
    }

    /// <summary>
    /// SkillHitInfo.split: how many damage words the client shows for one hit. SkillConfig._kShowDmg holds one count
    /// per show attack point and only the server reads it. LC_DamageHelper.ProcessDamageWord divides the damage into
    /// that many words and, for the caster, adds a running total (Dmg_Accumulate) for skills with _iAccumDmgType, so
    /// with split 1 the total repeats the hit. A cast resolves at its first attack point, so the first count applies
    /// (inferred for skills with several points).
    /// </summary>
    internal static int HitSplit(JsonElement row) => (int)Math.Max(1, new SkillConfig(row).ShowDmg.FirstOrDefault(1));

    // ---- pet & companion facades (owned by PetCombatService) ----

    public Task TowerPetAttackAsync(GameSession owner, TowerPetUnit pet, MonsterUnit target, int skillId) =>
        PetCombat.TowerPetAttackAsync(owner, pet, target, skillId);
    public Task TowerPetSupportAsync(GameSession owner, TowerPetUnit pet, int skillId) =>
        PetCombat.TowerPetSupportAsync(owner, pet, skillId);
    internal StatSheet TowerPetStats(TowerPetUnit pet) => PetCombat.TowerPetStats(pet);
    internal void PopulateTowerPetBuffs(TowerPetUnit pet, EntityBase entity) => PetCombat.PopulateTowerPetBuffs(pet, entity);
    internal Task CompanionAttackAsync(CompanionUnit companion, MonsterUnit target, CompanionUnit.Skill skill) =>
        PetCombat.CompanionAttackAsync(companion, target, skill);
    internal double CompanionDps(CompanionUnit.Kit kit, MonsterTemplate target) => PetCombat.CompanionDps(kit, target);
    private Task DamageTowerPetAsync(MonsterUnit monster, TowerPetUnit pet, JsonElement? row, int skillId, long castId,
        int showPoint, int damagePercent = 100) =>
        PetCombat.DamageTowerPetAsync(monster, pet, row, skillId, castId, showPoint, damagePercent);
    private Task DamageCompanionAsync(MonsterUnit monster, CompanionUnit companion, JsonElement? row, int skillId,
        long castId, int showPoint, int damagePercent = 100) =>
        PetCombat.DamageCompanionAsync(monster, companion, row, skillId, castId, showPoint, damagePercent);

    /// <summary>
    /// A rider in mount flight (WorldState.Flying, eObjectStateFly) is out of every monster's reach: monsters do not take
    /// it as a target, drop it when it takes off, and their swings, skills and boss areas pass it by (inferred: the
    /// client gives monsters no rule for flyers, but stops its own player's auto attack the moment it flies,
    /// LC_Actor_AutoAttack._unitFlyStateChange, and a monster's reach is measured on the ground, so a flyer far above it
    /// was hit as if it stood beside it).
    /// </summary>
    internal static bool Airborne(GameSession p) => p.WorldState.Flying;

    /// <summary>A boss's area or targeted hit passes this player by (Ilmata's Almagia under a Lope, ScriptedDungeonService.Melody).</summary>
    internal Func<MonsterUnit, GameSession, bool>? EvadesBossHit { get; set; }

    /// <summary>A script lands this cast of a boss itself (Ilmata's fins, MelodyBulletsService): the row has no blow of its own.</summary>
    internal Func<MonsterUnit, BossSkill, bool>? ScriptedBlow { get; set; }

    /// <summary>The skill a player's form casts for the one asked (TransformConfig _kTransformBaseSkill), 0 to keep it.</summary>
    internal Func<GameSession, CastSkillReq, int>? FormSkill { get; set; }

    /// <summary>A boss's hit misses this player: in the air (a flight) or passed by (<see cref="EvadesBossHit"/>).</summary>
    internal bool EvadesHit(MonsterUnit boss, GameSession p) => Airborne(p) || EvadesBossHit?.Invoke(boss, p) == true;

    private async Task MonsterAttackAsync(MonsterUnit m, GameSession p)
    {
        if (m.Dead || m.Hp <= 0 || _buffs.UnitForbidden(m, ForbiddenState.NormalAttack) || Stealthed(p) || Airborne(p)
            || !_buffs.CanSeePosition(m, p.Position)) return;
        var targetRole = p.Role;
        if (targetRole == null) return;
        long targetScene = p.WorldScene;
        long targetGeneration = p.SceneGeneration;
        var targetLease = p.Attachment;
        long session = ++_sessionIds;
        var use = new UseInSkillInfo
        {
            SrcID = m.Uid, SkillID = m.Template.NormalSkill, TargetId = p.Role!.Id, TargetPos = p.Position.Clone(), Face = m.Face,
            SessionId = session, ChantMs = 0, SkillMs = m.Template.SkillMs, StartTime = Now,
        };
        // Like a player's cast: a row with an _iSkillEffectLevel takes the HIGH_LEVEL route (the Phantom Realm and
        // Valhalla Maya swings 4340001/5920101 have level 1). A normal attack never starts a boss-panel cooldown
        // (31125 is for the boss's skills).
        await SendMonsterTimelineAsync(m, use, highLevel: _data.Row("SkillConfig", m.Template.NormalSkill) is { } swingRow
            && GameData.Int(swingRow, "_iSkillEffectLevel") > 0);
        ScheduleRuntime(m.WorldScene, TimeSpan.FromSeconds(m.Template.HitPointSeconds), async () =>
        {
            if (m.Dead || m.Hp <= 0 || _buffs.UnitForbidden(m, ForbiddenState.NormalAttack) || Stealthed(p) || p.Dead || p.Role == null || p.SceneLoading || p.WorldScene != m.WorldScene) return;
            if (!ReferenceEquals(p.Role, targetRole) || p.WorldScene != targetScene
                || p.SceneGeneration != targetGeneration || !ReferenceEquals(p.Attachment, targetLease)
                || targetLease?.Cancelled == true) return;
            if (MonsterService.Distance(m, p) > m.Template.AttackRange + 2f || !_buffs.CanSeePosition(m, p.Position)) return; // stepped away
            // The hit reads the target's sheet several times (defence, damage commit, totems, cards, pets); like a cast it
            // may reuse it while nothing it depends on changes (#484: every read was a full rebuild).
            _character.ReuseStatsInThisWork(p);
            var stats = _character.Stats(p);
            var attacker = MonsterFighter(m);
            var defender = new Fighter(0, 0, 0, 0, p.Progress!.Level, ArmorElement(p))
            {
                Def = stats[AttributeId.Def], Mdef = stats[AttributeId.Mdef], Flee = stats[AttributeId.Flee],
                ResCri = stats[AttributeId.ResCri], FixedDamage = (p.GmCombat & GmCombatSwitches.FixedDamage) != 0,
                Attributes = PlayerAttributes(p, stats), Race = PlayerRace, Size = PlayerSize,
            };
            var row = _data.Row("SkillConfig", m.Template.NormalSkill);
            var (damage, result) = row is { } r ? Damage(attacker, defender, r) : (Math.Max(1, m.Template.Atk), DamageHitResult.Normal);
            damage = ScaleMonsterDamage(damage, m.DamageRatio);
            damage = MonsterBuffDamage(m, row, damage);
            foreach (var adjust in MonsterDamageAdjusters.Handlers) damage = adjust(m, damage, true);
            if (damage > 0) foreach (var modifier in IncomingDamageAdjusters.Handlers) damage = Math.Max(0, await modifier(m, p, result, damage));
            var committed = await CommitPlayerDamageAsync(p, damage, row,
                () => !m.Dead && m.Hp > 0 && ReferenceEquals(p.Role, targetRole)
                    && p.WorldScene == targetScene && m.WorldScene == targetScene
                    && p.SceneGeneration == targetGeneration && ReferenceEquals(p.Attachment, targetLease)
                    && targetLease?.Cancelled != true,
                sourceElement: m.Template.Element, directHit: true);
            if (committed == null) return;
            (damage, long hp, _, long shieldDamage) = committed.Value;
            try
            {
                Taken.Invoke(m, p, damage, hp == 0);
                await ReactToHitAsync(p, m, null, row, damage);
                var hit = new SkillHitInfo
                {
                    SrcID = m.Uid, SkillId = m.Template.NormalSkill, ShowPoint = 1000002, SessionId = session, SrcElement = m.Template.Element,
                    Dsts = { new DamageInfo { DstID = targetRole.Id, Damage = damage, SheildDamage = shieldDamage, HitResult = result, DstElement = ArmorElement(p), IsDead = hp == 0 } },
                };
                await _world.ToUnitViewersAsync(m, SkillHit, hit);
                if (!m.Viewers.Contains(p)) await p.SendGameAsync(SkillHit, hit);
                await _character.SetHpSpAsync(p, null, null); // publish the reserved/current HP; never undo a later hit
                if (ReferenceEquals(p.Role, targetRole) && p.WorldScene == targetScene && p.SceneGeneration == targetGeneration)
                    await RecordDamageStatisticAsync(p,
                        DamageStatisticsRules.TakenDamage(m.Uid, targetRole.Id, damage, shieldDamage, result, m.Template.NormalSkill));
                await TakenAsync.InvokeAsync(m, p, damage);
                await FightingAsync(p);
                await FightingAsync(m);
                if (hp == 0) await PlayerDiesAsync(p);
            }
            finally { if (hp == 0) ReleaseDeathPublication(p); }
        });
    }

    /// <summary>PetFloorConfig attribute 215/per_dmg applies after the ordinary damage formula (inferred application).</summary>
    internal static long ScaleMonsterDamage(long damage, int ratio) => damage <= 0 ? damage
        : Math.Max(1, (long)Math.Round((decimal)damage * ratio / 10000m, MidpointRounding.AwayFromZero));

    /// <summary>One protected HP transition for monster and event hits; reserve lethal state before publication.</summary>
    internal async Task<(long Damage, long Hp, long Effective, long ShieldDamage)?> CommitPlayerDamageAsync(GameSession target, long damage, JsonElement? row,
        Func<bool>? valid = null, int sourceElement = 1, bool directHit = false, bool shared = false)
    {
        var targetRole = target.Role;
        using var held = await CharacterService.LockAsync(target, flush: false); // HP only: no field checkpoint
        if (target.Dead || targetRole == null || !ReferenceEquals(target.Role, targetRole) || target.SceneLoading
            || valid?.Invoke() == false) return null;
        // Owner's decision 2.11, deliberately past 1:1 (the client has no such rule): no damage during a cutscene, at most 120 s.
        if (damage > 0 && target.Activities.InCutScene && target.Activities.CutSceneSinceMs > 0 && Now - target.Activities.CutSceneSinceMs <= CutSceneProtectionMs) damage = 0;
        if (damage > 0) foreach (var adjust in PlayerDamageAdjusters.Handlers) damage = adjust(target, row, directHit, damage);
        if (!shared) damage = ShareDevotedDamage(target, damage); // a share a guardian takes is not passed on again
        // A missed/fully absorbed hit must not spend a finite Safety Wall charge.
        // GmUnlimit's invincibility (inferred): the hit lands as 0, like a Safety Wall.
        if (damage > 0 && ((target.GmCombat & GmCombatSwitches.Unlimited) != 0 || _buffs.HasForbidden(target, ForbiddenState.Damage)
            || await GroundProtectsAsync(target, row))) damage = 0;
        if (row is { } incomingSkill) damage = PetCombat.GuardianNormalAttackResistance(target, incomingSkill, damage);
        // (inferred) Support damage reductions precede the finite shield and lethal-hit handling.
        damage = PetCombatService.ApplyPetSupportResistance(damage, target.Buffs.Where(b => b.ExpireMs > Now
                && (b.SourceId is >= TowerPetUnit.UidBase and < TowerPetUnit.UidLimit || b.IsGuardianOwned))
            .SelectMany(b => b.Changes).Select(c => (c.Attr, c.Value)), row, sourceElement);
        long beforeShield = damage;
        damage = await _buffs.AbsorbAsync(target, damage, SkillShieldRules.IsMagic(row));
        long shieldDamage = beforeShield - damage;
        if (!ReferenceEquals(target.Role, targetRole) || target.SceneLoading || valid?.Invoke() == false) return null;
        long before = _character.Stats(target)[2000];
        long floor = PetCombat.GuardianHpFloor(target, before);
        if (floor > 0) damage = Math.Min(damage, Math.Max(0, before - floor));
        long hp = Math.Max(0, before - damage);
        bool prevented = hp == 0 && await _buffs.TryPreventLethalAsync(target);
        if (prevented) hp = _character.Stats(target)[2000];
        if (!ReferenceEquals(target.Role, targetRole) || target.SceneLoading || valid?.Invoke() == false) return null;
        target.CurrentHp = hp;
        if (hp == 0) PlayerRevival.Of(target).Die(target, RewardSourceId.ProcessRun);
        if (hp > 0 && !prevented) KingsGraceTook(target, Math.Max(0, before - hp));
        return (damage, hp, Math.Max(0, before - hp), shieldDamage);
    }

    // ---- damage formula (inferred) ----

    internal sealed record Fighter(long Atk, long Matk, long Hit, long Cri, int Level, int Element)
    {
        public long Def { get; init; }
        public long Mdef { get; init; }
        public long Flee { get; init; }
        public long ResCri { get; init; }
        /// <summary>A GM with GmDamageFix on: hits it deals or takes skip the DamageFloat roll.</summary>
        public bool FixedDamage { get; init; }
        /// <summary>A player's attribute sheet for <see cref="DamageAttributes"/>; a monster's buffs go through its own stats.</summary>
        public Func<int, long>? Attributes { get; init; }
        public int Race { get; init; }
        public int Size { get; init; }
        public DamageAttributes.Kind Kind { get; init; }
        /// <summary>A monster's ele_reduce (<see cref="MonsterTemplate.ElementCounterResistance"/>); a player's is on its sheet.</summary>
        public long ElementCounterResistance { get; init; }
    }

    /// <summary>Every JobConfig row has _iRace 2 (Demi-Human) and _iSize 2 (Medium).</summary>
    internal const int PlayerRace = 2, PlayerSize = 2;

    /// <summary>A fighter's element for the element attributes (321-340): a monster's always, a player's never.</summary>
    private static int UnitElement(Fighter f) => f.Kind != DamageAttributes.Kind.Player || f.Attributes == null ? f.Element : 0;

    /// <summary>What a hit reads on a player: the sheet without the buffs that have their own path and would count twice.</summary>
    internal Func<int, long> PlayerAttributes(GameSession p, StatSheet stats)
    {
        if (!p.Buffs.Any(BuffService.HasOwnDamagePath)) return id => stats[id];
        var own = _buffs.OwnDamagePathAttributes(p);
        return id => stats[id] - own[id];
    }

    internal (long Damage, DamageHitResult Result) Damage(Fighter a, Fighter b, JsonElement skill, int branch = 0,
        double bonusCrit = 0, bool forceCrit = false)
    {
        if (!NeverMisses(skill) && Rolls.Hit() >= HitRate(a, b, skill)) return (0, DamageHitResult.Miss);
        double dmg = BaseDamage(a, b, skill, branch, out _);
        if (!a.FixedDamage && !b.FixedDamage) dmg *= 0.97 + Rolls.DamageFloat() * 0.06; // DamageFloat [9700, 10300]
        var result = DamageHitResult.Normal;
        // A magic hit crits as well (owner's decision 2.11): its row's _iSkillCri decides, 1166 of them carry 10000.
        if (forceCrit || Rolls.Crit() < CritRate(a, b, skill) + bonusCrit)
        {
            dmg *= CritMultiplier(a, b);
            result = Rolls.CriticalResult(a.Attributes?.Invoke(DamageAttributes.DoubleCritChance) ?? 0);
        }
        return (Math.Max(1, (long)Math.Round(dmg)), result);
    }

    // Hit: dodge = FLEE/(FLEE + ParHit 600), attacker HIT adds back; HitRateRange [0.3, 1]; _iSkillHit 10000 never misses.
    private static double HitRate(Fighter a, Fighter b, JsonElement skill) => NeverMisses(skill) ? 1
        : Math.Clamp(1 - b.Flee / (double)(b.Flee + 600) + a.Hit / (double)(a.Hit + 600) * 0.5, 0.3, 1.0);

    /// <summary>
    /// _iSkillHit 10000 never misses (inferred). The data sets it per row: nearly every damaging skill, physical and
    /// magic, and 444 monster normal attacks carry 10000; the players' normal attacks and 55 monster ones (MVP swings,
    /// GvG and Pet Tower monsters) carry 0 and roll against FLEE. So FLEE dodges players and those monsters, not the
    /// rest, as the data was set up (#bug-reports "163 FLEE, every attack hits" is that rule, not a bug).
    /// </summary>
    internal static bool NeverMisses(JsonElement skill) => new Data.Config.SkillConfig(skill).SkillHit >= 10000;

    private static double CritRate(Fighter a, Fighter b, JsonElement skill) =>
        Math.Max(0, Math.Max(0, a.Cri - b.ResCri) + (a.Attributes?.Invoke(DamageAttributes.CritChance) ?? 0) - (b.Attributes?.Invoke(DamageAttributes.CritChanceTaken) ?? 0))
            / 10000.0 * GameData.Int(skill, "_iSkillCri") / 10000.0;

    private static double CritMultiplier(Fighter a, Fighter b) => DamageAttributes.CritMultiplier(
        a.Attributes?.Invoke(DamageAttributes.CritDamage) ?? 0, b.Attributes?.Invoke(DamageAttributes.CritDamageTaken) ?? 0);

    /// <summary>SkillConfig._iAffectByArrow selects the equipped arrow ItemConfig._kParam1 element.</summary>
    internal int AttackElement(GameSession source, JsonElement row)
    {
        var skill = new Data.Config.SkillConfig(row);
        if (skill.AffectByArrow != 0 && source.Profile.BagState.Info.CurrentArrowID is var arrowId and > 0
            && Data.Config.ItemConfig.Get(_data, arrowId) is { } arrow && int.TryParse(arrow.Param1, out int element)
            && element is >= 1 and <= 10) return element;
        if (skill.IsNormalAttack(_data) && ElementFromBuff(source) is var buffed and > 0) return buffed;
        return (int)Math.Max(1, skill.EleType);
    }

    /// <summary>The roll-free part of a hit: skill ratio and flat, defense and element.</summary>
    internal double BaseDamage(Fighter a, Fighter b, JsonElement skill, int branch, out bool magic, bool attack = true)
    {
        magic = GameData.Int(skill, "_iDmgType") == 2;
        var ratios = Numbers(skill, "_kDamageParam1");
        var flats = Numbers(skill, "_kDamageParam2");
        double p1 = ratios.Length > branch ? ratios[branch] : 10000, p2 = flats.Length > branch ? flats[branch] : 0;
        // A player's _kDamageFormulaExtra raises the percentage, not the flat part.
        double percent = a.Attributes is { } sheet ? p1 * DamageFormula.Factor(new Data.Config.SkillConfig(skill), branch, sheet) : p1;
        double dmg = DamageSource(skill, a.Atk, a.Matk, magic) * percent / 10000 + p2 + DamageFormula.Flat(new Data.Config.SkillConfig(skill), branch);
        long Penetration(int id) => a.Attributes?.Invoke(id) ?? 0;
        dmg *= DefenseFactor(a.Level, magic
            ? DamageAttributes.DefenseAfterPenetration(b.Mdef, Penetration(DamageAttributes.IgnoreMdef), Penetration(DamageAttributes.IgnoreMdefPercent))
            : DamageAttributes.DefenseAfterPenetration(b.Def, Penetration(DamageAttributes.IgnoreDef), Penetration(DamageAttributes.IgnoreDefPercent)));
        if (attack) dmg = Math.Max(0, dmg + DamageAttributes.FlatBonus(a.Attributes, b.Attributes, magic));
        // Element: EleConfig row = defender element, column = attacker element (/10000), clamped [0.1, 10].
        // The defender's ele_reduce (236) takes off the attacker's advantage: a player's from its sheet, a monster's template.
        int element = (int)GameData.Int(skill, "_iEleType") is var se and > 1 ? se : a.Element;
        long counterResistance = b.Attributes?.Invoke(AttributeId.EleReduce) ?? b.ElementCounterResistance;
        long counterIgnore = a.Attributes?.Invoke(AttributeId.EleDmg) ?? 0;
        dmg *= Math.Clamp(1 + DamageAttributes.CounteredElement(ElementFactor(element, b.Element), counterResistance, counterIgnore) / 10000.0, 0.1, 10);
        if (a.Attributes == null && b.Attributes == null) return dmg;
        var row = new Data.Config.SkillConfig(skill);
        // A player's Element here is the hit's, and the element monster attributes (321-340) only name monsters: a monster's
        // element counts with or without its debuffed attributes, a player's (attributes, Kind Player) never.
        return dmg * DamageAttributes.Factor(a.Attributes, b.Attributes, new DamageAttributes.Hit(magic, row.DistanceType == 2, !row.IsNormalAttack(_data), element,
            a.Race, a.Size, UnitElement(a), b.Race, b.Size, UnitElement(b), a.Kind, b.Kind));
    }

    /// <summary>
    /// What a hit's ratio multiplies. _iDmgType says it for nearly every row and always says which defense counts, but the text
    /// names another source on two physical skills: Magic Crasher and Magic Cannon, "Physical damage equal to MATK * 60%+10", and
    /// both Soul Destroyers, "Physical ATK*41%+Magic ATK*41%+42" (the row's one ratio, its text gives both the same).
    /// </summary>
    internal static double DamageSource(JsonElement skill, double atk, double matk, bool magic) => new Data.Config.SkillConfig(skill).SkillId switch
    {
        12201 or 14316 => matk, // 14316: Double Holy Light's "Neutral ranged Physical damage equal to your Magic ATK"
        15210 or 15240 => atk + matk,
        _ => magic ? matk : atk,
    };

    /// <summary>
    /// ATK * k / (k + DEF), k = ParDef * the attacker's level. PBDubugDamageFormulaEnum names it Formula_AParDef beside
    /// Formula_BPhysicsDef, A attacking and B hit, and LC_PlayerInfoHelper._doFormulaPhysicalDamageDec has that shape, though the
    /// panel can only use the player's own level. BaseLvConfig holds ParDef and ParMDef at 20 for all 100 levels. (owner's decision
    /// 2.11, inferred where the client does not compute it.)
    /// </summary>
    internal static double DefenseFactor(long attackerLevel, double defense)
    {
        double k = 20.0 * Math.Max(1, attackerLevel);
        return k / (k + Math.Max(0, defense));
    }

    /// <summary>The expected damage of one hit (hit rate, mean float, crit share) from the same formula.</summary>
    internal double ExpectedDamage(Fighter a, Fighter b, JsonElement skill)
    {
        double dmg = Math.Max(1, BaseDamage(a, b, skill, 0, out _));
        return HitRate(a, b, skill) * dmg * (1 + (CritMultiplier(a, b) - 1) * Math.Min(1, CritRate(a, b, skill)));
    }

    /// <summary>
    /// A player's and a monster's expected damage per second against each other with their normal attacks, the
    /// same fighters and formula as a real exchange (no buffs, skills, potions or movement). The reconstructed story
    /// bosses are tuned with it (Reconstructed/dungeon-monsters.json soloTuning, DungeonTests.StoryBossTuning).
    /// </summary>
    internal (double PlayerDps, double MonsterDps, long PlayerHp) Duel(GameSession p, MonsterTemplate m)
    {
        var stats = _character.Stats(p);
        var playerSkill = _data.Row("SkillConfig", _skills.CurrentAttack(p))!.Value;
        var attributes = PlayerAttributes(p, stats);
        var player = new Fighter(stats[AttributeId.Atk], stats[AttributeId.Matk], stats[AttributeId.Hit], stats[AttributeId.Cri], p.Progress!.Level, AttackElement(p, playerSkill))
        { Attributes = attributes, Race = PlayerRace, Size = PlayerSize };
        var asTarget = new Fighter(0, 0, m.Flee, 0, m.Level, m.Element)
        {
            Def = m.Def, Mdef = m.Mdef, Flee = m.Flee, Race = m.Race, Size = m.Size, Kind = KindOf(m),
            ElementCounterResistance = m.ElementCounterResistance,
        };
        double playerDps = ExpectedDamage(player, asTarget, playerSkill) * 1000.0 / Math.Max(1, SkillMs(p, playerSkill));
        var monster = new Fighter(m.Atk, m.Matk, m.Hit, m.Cri, m.Level, m.Element) { Race = m.Race, Size = m.Size, Kind = KindOf(m) };
        var defender = new Fighter(0, 0, 0, 0, p.Progress.Level, ArmorElement(p))
        {
            Def = stats[AttributeId.Def], Mdef = stats[AttributeId.Mdef], Flee = stats[AttributeId.Flee],
            ResCri = stats[AttributeId.ResCri], Attributes = attributes, Race = PlayerRace, Size = PlayerSize
        };
        double monsterHit = _data.Row("SkillConfig", m.NormalSkill) is { } row ? ExpectedDamage(monster, defender, row) : Math.Max(1, m.Atk);
        return (playerDps, monsterHit * 1000.0 / Math.Max(1, m.SwingIntervalMs), stats[AttributeId.MaxHp]);
    }

    private static double? FirstNumber(JsonElement row, string field) =>
        row.TryGetField(field, out var v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0 ? GameData.Number(v[0]) : null;

    private static readonly string[] ElementColumns = ["_iNone", "_iWind", "_iEarth", "_iFire", "_iWater", "_iPoison", "_iHoly", "_iShadow", "_iGhost", "_iUndead"];

    private double ElementFactor(int attacker, int defender)
    {
        if (attacker is < 1 or > 10 || _data.Row("EleConfig", defender) is not { } row) return 0;
        return GameData.Int(row, ElementColumns[attacker - 1]);
    }

    // ---- stance, death, revive, regen ----

    internal async Task FightingAsync(GameSession p)
    {
        p.Combat.LastCombatMs = Now;
        if ((p.StatusBits & FightBit) != 0) return;
        p.StatusBits |= FightBit;
        await ToPlayerAndViewersAsync(p, AoiAttrChange, Status(p.Role!.Id, p.StatusBits));
    }

    internal async Task FightingAsync(MonsterUnit m)
    {
        m.LastCombatMs = Now;
        if ((m.StatusBits & FightBit) != 0) return;
        m.StatusBits |= FightBit;
        _fightingMonsters.ForMap(m.WorldScene).Add(m);
        await _world.ToUnitViewersAsync(m, AoiAttrChange, Status(m.Uid, m.StatusBits));
    }

    /// <summary>31048 state_info: the whole status word in values[0] (one element, even 0).</summary>
    private static AOIAttrChange Status(long uid, long bits) => new()
    {
        EntityUuid = (ulong)uid,
        StateInfo = new AoiObjStateInfo { Data = new CommonBigMask { Values = { (ulong)bits } } },
    };

    /// <summary>the Dead state to the player and its viewers, the auto-revive countdown.</summary>
    internal async Task PlayerDiesAsync(GameSession p)
    {
        bool ownsPublication = PlayerRevival.Of(p).ClaimPublication();
        try
        {
            _eventAttacks.Remove(p);
            if (!p.Dead || p.ReviveDeathSource == null)
                p.ReviveDeathSource = RewardSourceId.ProcessRun + "/" + Guid.NewGuid().ToString("N");
            p.Dead = true;
            p.ClearCarry();
            await ClearSkillsAsync(p);
            await _buffs.ClearOnDeathAsync(p);
            _log.LogInformation("{Name} died", p.Role?.Name);
            await PublishLifeStateAsync(p);
            if (!ReviveInfoOwners.Handlers.Any(owns => owns(p)))
                await p.SendGameAsync(ReviveInfo, new SyncClientPlayerReviveInfoNtf
                {
                    BDead = true, ReviveTime = _loop.NowSec + 30, SceneEntry = p.SceneEntry,
                });
            await PlayerDied.InvokeAsync(p);
        }
        finally { if (ownsPublication) ReleaseDeathPublication(p); }
    }

    /// <summary>
    /// Damage without an attacker (the Survivor Battle poison zone, inferred): the same protected HP transition as a
    /// monster hit (shields, lethal prevention), the HP publication and, when lethal, the ordinary death. Returns the
    /// HP actually lost.
    /// </summary>
    public async Task<long> EnvironmentDamageAsync(GameSession p, long damage, Func<bool>? valid = null, bool shared = false)
    {
        if (damage <= 0 || p.Role == null) return 0;
        var committed = await CommitPlayerDamageAsync(p, damage, null, valid, shared: shared);
        if (committed == null) return 0;
        var (_, hp, effective, _) = committed.Value;
        try
        {
            await _character.SetHpSpAsync(p, null, null);
            if (hp == 0) await PlayerDiesAsync(p);
        }
        finally { if (hp == 0) ReleaseDeathPublication(p); }
        return effective;
    }

    /// <summary>
    /// GmKillEntity and a GmChangeHp that takes the last HP: HP 0 and the ordinary death, past shields, lethal
    /// prevention and GmUnlimit (inferred: a GM kill is meant to land).
    /// </summary>
    internal async Task KillPlayerAsync(GameSession p)
    {
        using (await CharacterService.Lock(p))
        {
            if (p.Dead || p.Role == null || p.SceneLoading) return;
            p.CurrentHp = 0;
            PlayerRevival.Of(p).Die(p, RewardSourceId.ProcessRun);
        }
        try
        {
            await _character.SetHpSpAsync(p, null, null);
            await PlayerDiesAsync(p);
        }
        finally { ReleaseDeathPublication(p); }
    }

    /// <summary>
    /// 31024 first, then 31049. LC_DAL_Team.ParseTeamMemberBattleInfo replaces a visible member's life status in every
    /// 42051 with the unit's head info, which only 31024 sets (LC_HeadInfoManager.SetUnitLifeStatusInfo); a party card
    /// update between the two would otherwise put the member back to Alive (or Dead after a revive) on the party frame.
    /// </summary>
    private async Task PublishLifeStateAsync(GameSession p)
    {
        await ToPlayerAndViewersAsync(p, WorldCoreService.LifeStatus, new PlayerLifeStatusNotify
        { EntityId = p.Role!.Id, PlayerLifeStatus = p.Dead ? EPlayerLifeStatus.Dead : EPlayerLifeStatus.Alive });
        await ToPlayerAndViewersAsync(p, EntityBaseChange, LifeState(p));
    }

    private static EntityBase LifeState(GameSession p) => new()
    {
        Uuid = (ulong)p.Role!.Id,
        EntityTemplateID = (ulong)p.Role.Career,
        EntityCamp = p.Instances.EventFaction > 0 ? p.Instances.EventFaction : 1,
        ElementType = 0,
        State = p.Dead ? EntityState.Dead : EntityState.Alive,
        // A same-group unit's status goes to the party frame (LC_Scene_Sync._syncEntityBaseViewChange); unset reads as Alive.
        PlayerLifeStatus = p.Dead ? EPlayerLifeStatus.Dead : EPlayerLifeStatus.Alive,
        NotifyType = EntityBase.Types.NotifyType.Base,
    };

    internal static void ReleaseDeathPublication(GameSession p) => PlayerRevival.Of(p).ReleasePublication();

    /// <summary>Let an independent scene-return request wait for reserved death publication and any existing revive
    /// claim before attempting recovery. Callers must recheck role/scene ownership and claim synchronously after
    /// awaiting; never wait while owning either reservation (including from a PlayerDied callback).</summary>
    public Task WaitForReviveAvailabilityAsync(GameSession p) => PlayerRevival.Of(p).WaitAvailableAsync();

    /// <summary>Reserve one dead player's resurrection before any payment or network await.</summary>
    public bool TryClaimRevive(GameSession p) => PlayerRevival.Of(p).TryClaim(p);

    public void ReleaseReviveClaim(GameSession p) => PlayerRevival.Of(p).ReleaseClaim();

    /// <summary>Single successful dead-to-alive transition with HP/SP and the cached AOI state set before any send.</summary>
    public bool CommitReviveClaim(GameSession p, long hpRate = 10000, long spRate = 10000) =>
        PlayerRevival.Of(p).Commit(p, () =>
        {
            var stats = _character.Stats(p);
            p.CurrentHp = Math.Max(1, stats[AttributeId.MaxHp] * Math.Clamp(hpRate, 0, 10000) / 10000);
            p.CurrentSp = stats[AttributeId.MaxSp] * Math.Clamp(spRate, 0, 10000) / 10000;
            p.Dead = false;
            p.WorldState.ReviveSource = 0;
            p.WorldState.ReviveExpiresMs = 0;
            _character.Refresh(p);
        });

    /// <summary>31013: back to life at the map's resurrection point with full HP/SP (ReviveHP/MP 10000).</summary>
    public async Task<bool> ReviveAsync(GameSession p, EntityReliveReq req)
    {
        if (!TryClaimRevive(p))
        {
            await p.SendGameAsync(Relive, new EntityReliveAck { Result = p.Dead ? ErrorCodes.FeatureUnavailable : ErrorCodes.TargetAlive, EntityID = (ulong)p.Role!.Id });
            return false;
        }
        return await ReviveClaimedAsync(p);
    }

    /// <summary>Use after TryClaimRevive, including the dungeon path that must validate its own quota first.</summary>
    public async Task<bool> ReviveClaimedAsync(GameSession p, Action? onCommitted = null)
    {
        try
        {
            bool committed = CommitReviveClaim(p);
            if (committed) onCommitted?.Invoke();
            await p.SendGameAsync(Relive, new EntityReliveAck { Result = committed ? 0 : ErrorCodes.TargetAlive, EntityID = (ulong)p.Role!.Id });
            if (!committed) return false;
            var map = _worldData.Map(p.SceneEntry);
            await PublishReviveAsync(p, map?.Revive ?? map?.Born);
            return true;
        }
        finally { ReleaseReviveClaim(p); }
    }

    /// <summary>Test seam: runs after the first revive packet so a role handover can detach the session mid-publication.</summary>
    internal Func<GameSession, Task>? ReviveBroadcastedForTest;

    /// <summary>Publish an already committed resurrection; never changes the dead/alive state. A role handover can
    /// detach the session (Role = null, RoleHandover.cs:100) at any await; the reconnect reloads the committed state,
    /// so each step first checks that the role is still attached.</summary>
    public async Task PublishReviveAsync(GameSession p, MapPoint? point)
    {
        if (p.Role == null) return;
        await PublishLifeStateAsync(p);
        if (ReviveBroadcastedForTest is { } seam) await seam(p);
        if (p.Role == null) return;
        if (point is { } at) await _scene.TeleportInMapAsync(p, at);
        if (p.Role == null) return;
        await _character.SetHpSpAsync(p, null, null); // send committed/current health; never overwrite later damage
        if (p.Role == null) return;
        await p.SendGameAsync(ReviveInfo, new SyncClientPlayerReviveInfoNtf { BDead = p.Dead, SceneEntry = p.SceneEntry });
        if (p.Role == null) return;
        await RefreshRevivedAsync(p);
    }

    /// <summary>Restore revive-dependent effects, including totem passives. Scene-return revival calls this before
    /// ENTITYSELF because the usual in-map revive publication requires an entity already installed by the client.</summary>
    internal async Task RefreshRevivedAsync(GameSession p)
    {
        await PlayerRevived.InvokeAsync(p);
    }

    public TimeSpan Interval => TimeSpan.Zero;

    public void Tick(GameTime time) => _loop.TickShards(this, time);

    /// <summary>Each loop steps its own sessions every tick: event attacks, auto-attack swings, the fight bit and the
    /// regeneration phases. The monsters' fight bit is map state, cleared on the world loop's step.</summary>
    public void Tick(GameTime time, ShardView shard)
    {
        long now = Now;
        TickEventPvP(now, shard.Sessions);
        foreach (var s in shard.Sessions)
        {
            if (s.Role == null || s.Progress == null) continue;
            if (s.Combat.SkillObjects.Count > 0)
                foreach (var unit in s.Combat.SkillObjects.ToArray()) _loop.TrackRuntimeDetached(s, "skill object tick", () => TickSkillObjectAsync(unit));
            if (s.Attack is { } a && !s.Dead && now >= a.NextSwingMs)
            {
                // One reach check for this tick. SwingAsync still revalidates the skill after taking the role lock.
                var skill = EffectiveSkillRow(s, a.SkillId);
                float distance = MonsterService.Distance(a.Target, s);
                float limit = skill is { } reach ? Range(reach) + a.Target.Template.DamageRadius + 1.5f : 0;
                bool gaveUp = false;
                if (skill != null && distance > limit)
                {
                    if (a.OutOfReachSinceMs == 0) a.OutOfReachSinceMs = now;
                    gaveUp = now - a.OutOfReachSinceMs > AttackOutOfReachMs;
                }
                else a.OutOfReachSinceMs = 0;
                // A sleeping bot (Game/Bots) fights on for nobody: its attack ends with its map.
                if (gaveUp || s.SceneLoading || !CanHitMonster(s, a.Target) || distance > 30 || Bots.BotBrain.Sleeps(s))
                {
                    s.Attack = null;
                    if (s.SkillCast?.Request.SkillId == a.SkillId)
                        _loop.TrackRuntimeDetached(s, "cast cancellation", () => CancelCastAsync(s, SkillInterruptedInfo.Types.SkillInterruptType.LockerInvalid));
                    else _loop.TrackRuntimeDetached(s, "skill end send", () => s.SendGameAsync(SkillEnd, new SkillEndNotify
                    {
                        SrcID = s.Role.Id, Type = SkillEndNotify.Types.SkillEndType.Interrupted,
                        InterruptedInfo = new SkillInterruptedInfo { Type = SkillInterruptedInfo.Types.SkillInterruptType.LockerInvalid },
                    }));
                }
                else if (SwingPlayedOut(s.SkillCast, now) && skill is { } row && distance <= limit)
                {
                    _character.ReuseStatsInThisWork(s);
                    a.NextSwingMs = NextSwing(a.NextSwingMs, now, SkillMs(s, row));
                    _loop.TrackRuntimeDetached(s, "combat swing", () => SwingAsync(s, a.Target, a.SkillId, ++_sessionIds));
                }
            }
            if ((s.StatusBits & FightBit) != 0 && now - s.Combat.LastCombatMs > OutOfCombatMs)
            {
                s.StatusBits &= ~FightBit;
                _loop.TrackRuntimeDetached(s, "combat status send", () => ToPlayerAndViewersAsync(s, AoiAttrChange, Status(s.Role.Id, s.StatusBits)));
            }
        }
        var fighting = _fightingMonsters[shard.Shard];
        if (fighting.Count > 0)
            foreach (var m in fighting.Where(m => m.Removed || (m.StatusBits & FightBit) == 0 || now - m.LastCombatMs > OutOfCombatMs).ToArray())
            {
                fighting.Remove(m);
                if (m.Removed || (m.StatusBits & FightBit) == 0) continue;
                m.StatusBits &= ~FightBit;
                _loop.TrackRuntimeDetached(m.WorldScene, "monster status send", () => _world.ToUnitViewersAsync(m, AoiAttrChange, Status(m.Uid, m.StatusBits)));
            }
        TickRegen(now, shard.Sessions);
    }

    /// <summary>
    /// Every role regenerates once per AutoRecoverInterval, but in its own phase (role id slot), so one tick does not
    /// compute every online stat sheet at once (150 roles = a 116 ms tick every 5 s). The last phase slot served is the
    /// role's own (<see cref="SessionCombatState.RegenSlot"/>): a late tick still serves a skipped phase, and a move to a
    /// loop whose clock is a slot ahead or behind neither skips nor doubles a cycle.
    /// </summary>
    private void TickRegen(long now, IReadOnlyList<GameSession> sessions)
    {
        long slot = now / GameLoop.TickInterval.Milliseconds;
        foreach (var s in sessions)
        {
            if (s.Role == null || Bots.BotBrain.Sleeps(s)) continue;
            long served = s.Combat.RegenSlot;
            bool due = RegenDue(s.Role.Id, slot, ref served);
            s.Combat.RegenSlot = served;
            if (due) _loop.TrackRuntimeDetachedFollowing(s, "combat regeneration", () => RegenAsync(s));
        }
    }

    /// <summary>Whether the role's phase came due since <paramref name="served"/> (MinValue: first seen now, due only
    /// if this is its phase slot); a due phase becomes the served one.</summary>
    internal static bool RegenDue(long roleId, long slot, ref long served)
        => SessionPhases.Due(roleId, RegenIntervalMs / GameLoop.TickInterval.Milliseconds, slot, ref served);

    /// <summary>
    /// HP/SP regeneration every 5 s, in combat too: FinalReHp = ReHP + MaxHP × per_rehp (117/118, inferred formula).
    /// AttributeConfig 117/118, the panel's HP/SP Recovery, read "Recovers ${1} MP every @{1} sec." with no condition; the
    /// out-of-combat recovery is its own pair, 120/121 rest_rehp/rest_resp, "... while out of combat", not implemented here.
    /// A player meditating out of combat recovers ServerOptions.MeditationRecoveryPercent of it (100, the original, by default).
    /// </summary>
    internal async Task RegenAsync(GameSession s)
    {
        if (s.Role == null || s.Progress == null) return;
        using var held = await CharacterService.LockAsync(s, flush: false); // runtime HP/SP only: no field checkpoint
        if (s.Role == null || s.Progress == null || s.Dead || Now < s.NoRegenUntilMs) return;
        if (s.CurrentHp == null && s.CurrentSp == null) return; // unset = full (CharacterService.Stats): nothing to restore
        _character.ReuseStatsInThisWork(s); // the sheet here and SetHpSpAsync's two reads before and after: one build
        var st = _character.Stats(s);
        if (st[2000] >= st[101] && st[2001] >= st[102]) return;
        long rehp = st[107] + st[101] * st.Data.GetValueOrDefault(1071) / 10000;
        // 243 temporary_per_magicrecover: Meditatio "MP Recovery Speed", as 1081 per_resp beside it.
        long resp = st[108] + st[102] * (st.Data.GetValueOrDefault(1081) + st.Data.GetValueOrDefault(243)) / 10000;
        int percent = MeditationPercent(s);
        await _character.SetHpSpAsync(s, st[2000] + Math.Max(1, rehp * percent / 100), st[2001] + Math.Max(1, resp * percent / 100));
    }

    /// <summary>
    /// The share of a tick a player recovers: ServerOptions.MeditationRecoveryPercent while it plays Meditate (PerformanceConfig
    /// 10001, "Meditate on the spot to recover.") out of combat, else 100. The client gives meditation no recovery of its
    /// own; a faster one is a server choice (#633), off by default. Meditate cannot start in combat and ends once its player
    /// fights (EmojiService.Validate, Tick), the FightBit check only covers the tick before that end.
    /// </summary>
    private int MeditationPercent(GameSession s) =>
        (s.StatusBits & FightBit) == 0
            && s.Social.Emote is { State: ObjectState.EObjectStateSmemojiPlay, EmojiId: EmojiService.Meditate }
            ? _options.MeditationRecoveryPercent : 100;

    internal async Task ToPlayerAndViewersAsync(GameSession p, uint msgId, IMessage body)
    {
        var viewers = _world.Viewers(p);
        bool own = !p.HoldsOwn(msgId);
        if (viewers.Count == 0) { if (own) await p.SendGameAsync(msgId, body); return; }
        var prepared = new PreparedMessage(msgId, body);
        if (own) await p.SendPreparedAsync(prepared);
        foreach (var viewer in viewers) await viewer.SendPreparedAsync(prepared);
    }
}
