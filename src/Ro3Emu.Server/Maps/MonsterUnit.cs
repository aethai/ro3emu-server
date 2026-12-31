using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Maps;

/// <summary>
/// What a monster kind is: NPCConfig + AttriMonsterConfig × _kAttriScale + its normal-attack
/// skill + AIConfig, resolved once per NPCConfig id.
/// </summary>
public sealed record MonsterTemplate(
    int NpcId, int Level, long MaxHp, long MaxSp, long Atk, long Matk, long Def, long Mdef, long Hit, long Flee, long Cri,
    int SpeedCm, int Element, int Race, int Size, int Camp,
    bool Aggressive, float RoamDistance, int RoamTimeMs, float ViewRange, float LeashDistance,
    int NormalSkill, int SkillMs, float HitPointSeconds, int SwingIntervalMs, float AttackRange, int BodyRemainMs)
{
    /// <summary>The boss's special skills (BossSkillSets); null: only the normal attack.</summary>
    public BossSkillBook? Skills { get; init; }
    /// <summary>AttriMonsterConfig cast speed (116), retained for live chant modifiers.</summary>
    public long CastSpeed { get; init; }
    /// <summary>AIConfig _iIsSurround 1: metres between the attackers' slots around a player (_iSurroundDistance cm);
    /// 0: a straight approach (MonsterService.Surround).</summary>
    public float SurroundDistance { get; init; }
    /// <summary>AIConfig _iBattleCallType 1: how far (m) it calls its kind into the fight it enters; 0 calls no one.</summary>
    public float BattleCallRange { get; init; }
    /// <summary>AIConfig _iBattleCallResponse 1: it answers such a call.</summary>
    public bool AnswersBattleCall { get; init; }
    /// <summary>Metres a skill reaches past its centre (<see cref="Data.Config.UnitConfig.DamageRadius"/>).</summary>
    public float DamageRadius { get; init; }
    /// <summary>NPCConfig _iNPCSubType 3 MT_MINI, 4 MT_MVP, 6 MT_BOSS, as the boss skills and Paragon count them.</summary>
    public bool IsBoss { get; init; }
    /// <summary>Its HP is restored when it is back from a lost fight: AIConfig _iUnFightBUFF holds the full-heal buff
    /// (MonsterService.ResetHealBuff), or the NPC has no AI row (inferred).</summary>
    public bool HealsOnReturn { get; init; } = true;
    /// <summary>AIConfig _iHatredDeclineSpeed: the share (per 10000) of a hatred entry it loses at each decline step
    /// (inferred, see MonsterService.Hatred).</summary>
    public int HatredDeclineSpeed { get; init; }
    /// <summary>AIConfig _iHatredDeclineTime: milliseconds between two decline steps; -1 or 0 never declines (inferred).</summary>
    public int HatredDeclineTimeMs { get; init; }
    /// <summary>AIConfig _iMinHatredDecline: the least a decline step takes from an entry (inferred).</summary>
    public int MinHatredDecline { get; init; }
    /// <summary>NPCConfig _kTopHatredBuff: the buff its current target carries (CombatEffectsService.MoveTopHatredBuffAsync).</summary>
    public int TopHatredBuffId { get; init; }
    /// <summary>AttriMonsterConfig attribute 236 ele_reduce, "Reduces damage taken when your defensive element is at a
    /// disadvantage" (<see cref="Game.DamageAttributes.CounteredElement"/>): 10000 on every Phantom Realm and Realm of the
    /// Gods boss row (211xxx, 212xxx), as their born buff 910801 "Element Counter Immunity" says.</summary>
    public long ElementCounterResistance { get; init; }
}

/// <summary>A live monster on a map (entityType 1): HP, home point, current walk segment and AI state. The siege war
/// machines derive from it (TerritoryWarsService.CannonUnit, VehicleUnit): they take damage and die as monsters do.</summary>
public class MonsterUnit : WorldUnit
{
    // Most spawned monsters stay out of combat. Publish each mutable collection once, on first use.
    private Dictionary<Game.GameSession, ThreatRecord>? _threatTable;
    private HashSet<Game.GameSession>? _attackers;
    private Dictionary<int, long>? _bossSkillCds;
    private List<CustomData>? _customData;

    /// <summary>One player's hatred on this monster (MonsterService.Hatred).</summary>
    public sealed class ThreatRecord
    {
        public long Value { get; set; }
        /// <summary>When his damage, heal or Provoke last added to it; HateClearTime counts from here.</summary>
        public long LastHitMs { get; set; }
        /// <summary>When its last decline step was due; the next one is AIConfig _iHatredDeclineTime later.</summary>
        public long DeclinedAtMs { get; set; }
    }
    /// <summary>The players who have engaged it since it last left combat, with their hatred: the one source of truth
    /// for whom it fights next when it loses its target (MonsterService.Hatred).</summary>
    public Dictionary<Game.GameSession, ThreatRecord> ThreatTable => LazyInitializer.EnsureInitialized(ref _threatTable, static () => []);
    /// <summary>The sessions whose auto-attack (GameSession.Attack) targets it, kept by that property's setter.</summary>
    internal HashSet<Game.GameSession> Attackers => LazyInitializer.EnsureInitialized(ref _attackers, static () => []);
    /// <summary>The loop whose surround table holds its slot (MonsterService.Surround), -1 for none: the release goes to
    /// that table without looking the map up (a closed room's map must not be placed again).</summary>
    internal int SurroundShard { get; set; } = -1;
    /// <summary>Its kind's stats; GmSetEntityAttr swaps in a changed copy for this one unit.</summary>
    public required MonsterTemplate Template { get; set; }
    /// <summary>Instance-specific final outgoing damage rate; 10000 leaves field and dungeon monsters unchanged.</summary>
    public int DamageRatio { get; init; } = 10000;
    public required SpawnGroup Group { get; init; }
    public required SpawnPoint Home { get; init; }
    public long Hp { get; set; }
    public bool Dead { get; set; }
    /// <summary>Scene script presentation camp; null uses the NPCConfig template camp.</summary>
    public int? CampOverride { get; set; }
    public long BornTimeMs { get; init; }
    internal string SpawnGeneration { get; } = Guid.NewGuid().ToString("N");
    public RewardSourceId? RewardSource { get; internal set; }
    internal RewardSettlement? RewardSettlement { get; set; }
    internal Task? RewardCommit { get; set; }
    internal long RewardRecipient { get; set; }
    internal bool DeathDurable { get; set; }
    internal long StagedLethalDamage { get; set; }
    internal bool KillObserversStarted { get; set; }
    /// <summary>1 once the observers after the lethal hit's publication started (CombatService.FinalizeLethalPublicationAsync).</summary>
    internal int LethalPublicationStarted;
    /// <summary>The roles whose hits count for its kill's quest credit (TaskObjectives), until the kill takes them.</summary>
    internal HashSet<long>? TaskParticipants { get; set; }

    /// <summary>Temporary strongest movement slow (basis points), with an absolute server-millisecond expiry.</summary>
    public int SlowMovementBp { get; set; }
    public long SlowMovementExpireMs { get; set; }
    public int? BuffSpeedCm { get; set; }
    /// <summary>The swing interval its counted debuffs' attack speed gives (CombatService.PublishMonsterAttributesAsync); null: the template's.</summary>
    public int? BuffSwingIntervalMs { get; set; }
    public int SwingIntervalMs => BuffSwingIntervalMs ?? Template.SwingIntervalMs;
    public int SpeedCm(long nowMs) => Math.Min(BuffSpeedCm ?? Template.SpeedCm, SlowMovementExpireMs > nowMs
        ? (int)Math.Max(1, Template.SpeedCm * (10000L - SlowMovementBp) / 10000L) : int.MaxValue);

    // Walk segment in progress: from (FromX, FromZ) to (ToX, ToZ) over [StartMs, EndMs].
    public bool Moving { get; set; }
    public float FromX, FromY, FromZ, ToX, ToY, ToZ;
    public long StartMs, EndMs;
    public float SegmentSpeed;

    // AI
    public long NextRoamMs { get; set; }
    public GameSession? Target { get; set; }
    /// <summary>Tower pet currently drawing this monster's attacks; owner remains the fallback target (inferred).</summary>
    public TowerPetUnit? PetTarget { get; set; }
    /// <summary>The allied companion this monster answers when no player or tower pet holds it.
    /// Keep it with the other targets: the map checks this even for every unseen, idle monster.</summary>
    internal CompanionUnit? CompanionTarget { get; set; }
    public long NextSwingMs { get; set; }
    public long NextChaseMs { get; set; }
    /// <summary>When its target hid (MonsterService.HoldForHidden), 0 while it is seen.</summary>
    public long HiddenSinceMs { get; set; }
    /// <summary>When this monster may search a way around an obstacle again: a straight walk failed, and the search is not free.</summary>
    public long NextPathMs { get; set; }
    /// <summary>The walk under way is a leg round an obstacle (MonsterService.WalkAround): the chase lets it end before it
    /// tries the straight line again.</summary>
    public bool Detouring { get; set; }
    /// <summary>The legs of the way round still to walk after the current one, and where the target stood when it was found.</summary>
    public Queue<(float X, float Z)>? Detour { get; set; }
    public (float X, float Z) DetourGoal { get; set; }
    public bool Returning { get; set; }
    /// <summary>A treasure dig spawned it (SceneService.SpawnTreasureMonsterAsync): only its death looks for a waiting owner.</summary>
    public bool TreasureDig => TreasureOwner != 0;
    /// <summary>The role whose dig spawned it; 0: no dig did. Uids restart with the process, so a saved pending uid can belong
    /// to another player's dug monster: the fight is the owner's, not whoever has the uid.</summary>
    public long TreasureOwner { get; init; }
    /// <summary>Back home it keeps its damage instead of healing to full (the siege castle, TerritoryWarsService.SiegeObjects).</summary>
    public bool KeepsDamage { get; set; }
    /// <summary>It never takes a target, so it neither locks nor chases anybody (the siege castle's AIConfig _iCanInBattle 0).</summary>
    public bool StaysOutOfBattle { get; set; }
    /// <summary>It takes no damage from any source (a raid boss during a protected phase, RaidTrialsService).</summary>
    public bool Invulnerable { get; set; }
    /// <summary>HP at or below which a hit leaves it at once <see cref="Invulnerable"/> and alive (a raid boss's protected
    /// phase about to start, so no burst or damage over time kills it first); 0: none.</summary>
    public long GuardHp { get; set; }

    /// <summary>Takes <paramref name="damage"/> from its HP, as every damage path does: none while invulnerable, and a hit
    /// that crosses <see cref="GuardHp"/> lands but leaves it alive and invulnerable. Returns the damage to show.</summary>
    public long Wound(long damage)
    {
        if (Invulnerable || damage <= 0) return 0;
        long after = Math.Max(0, Hp - damage);
        if (GuardHp > 0 && Hp > GuardHp && after <= GuardHp) // from above it: HP set below it (a GM) is not guarded
        {
            Invulnerable = true;
            after = Math.Max(1, after);
            damage = Hp - after;
        }
        Hp = after;
        return damage;
    }
    public long LastCombatMs { get; set; }
    /// <summary>Boss special-skill scheduler state, created when the boss first engages (MonsterService.BossSkills).</summary>
    public BossSkillRuntime? BossSkills { get; set; }
    /// <summary>A special skill's cast and action run until then: the boss neither walks nor swings.</summary>
    public long BusyUntilMs { get; set; }
    /// <summary>No other special before then (the gap after the previous one); shared with MvpService's own plans.</summary>
    public long NextSpecialMs { get; set; }
    /// <summary>MvpService paces this boss's specials from its own tick (its plans first, then the generic ones).</summary>
    public bool SpecialsOwnedByMvp { get; set; }
    /// <summary>Live boss skill cooldowns for 31125/31127, keyed by actual cast row.</summary>
    public Dictionary<int, long> BossSkillCds => LazyInitializer.EnsureInitialized(ref _bossSkillCds, static () => []);

    /// <summary>A destination it walks to between fights instead of roaming at home (MonsterService.March); null: none.</summary>
    public MonsterMarch? March { get; set; }

    /// <summary>Players this unit does not pick as a target on sight (MonsterService.NearestTarget); null: none. A hit
    /// from them still makes them its target.</summary>
    public Func<GameSession, bool>? Ignores { get; set; }

    /// <summary>Status bits (property 2701); bit 15 = fighting.</summary>
    public long StatusBits { get; set; }

    public IMonsterBrain? Brain { get; init; }

    /// <summary>Unit custom data a gameplay attaches (31018 on change; carried in the AOI entity), e.g. Guild League IsFlag.</summary>
    public List<CustomData> CustomData => LazyInitializer.EnsureInitialized(ref _customData, static () => []);

    /// <summary>Extra snapshot state an owner adds to the 31037 base (MVP bosses and minions: their live buffs).</summary>
    public Action<EntityBase>? EntityExtras { get; set; }

    public override void Tick(MapInstance map, GameTime time) => Brain?.Tick(this, map);

    internal override bool Resting => Viewers.Count == 0 && Brain?.Dormant(this) != false;

    /// <summary>Position along the current segment at <paramref name="nowMs"/> (updates X/Y/Z).</summary>
    public void Advance(long nowMs)
    {
        if (!Moving) return;
        float t = EndMs <= StartMs ? 1f : Math.Clamp((nowMs - StartMs) / (float)(EndMs - StartMs), 0f, 1f);
        X = FromX + (ToX - FromX) * t;
        Y = FromY + (ToY - FromY) * t;
        Z = FromZ + (ToZ - FromZ) * t;
    }

    /// <summary>The 31081 Walk of the current segment from where the monster is now (for a viewer that just got it).</summary>
    public MovementInfo CurrentMovement(long nowMs)
    {
        var info = new MovementInfo { Pos = Pos, Face = Face, ServerTime = nowMs };
        if (Moving && EndMs > nowMs)
        {
            info.MoveType = MovementType.MoveTypeWalk;
            info.MoveDuration = (int)(EndMs - nowMs);
            info.MovementWalk = new MovementWalk { Dir = Face, Speed = SegmentSpeed, Acc = 0, EndHeight = ToY };
        }
        return info;
    }

    /// <summary>empty name (the client shows NPCConfig._kName), camp and element, HP for the bar.</summary>
    public override EntityBase Entity()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var entity = new EntityBase
        {
            Uuid = (ulong)Uid,
            EntityTemplateID = (ulong)Template.NpcId,
            EntityType = 1, // UT_Monster
            Name = "",
            EntityCamp = CampOverride ?? Template.Camp,
            ElementType = Template.Element,
            Face = Face,
            State = Dead ? EntityState.Dead : EntityState.Alive,
            BornTimeMs = BornTimeMs,
            MovementInfo = CurrentMovement(now),
            NotifyType = EntityBase.Types.NotifyType.All,
        };
        foreach (var (idx, value) in new (long, long)[]
                 {
                     (101, Template.MaxHp), (2000, Dead ? 0 : Hp), (2002, Template.Level), (113, SpeedCm(now)),
                     (102, Template.MaxSp), (2001, Template.MaxSp),
                 })
            entity.Property.Add(new AoIProperty { Idx = idx, Data = value, BaseData = value });
        if (Volatile.Read(ref _customData) is { Count: > 0 } customData)
            entity.CustomDatas.Add(customData.Select(c => c.Clone()));
        EntityExtras?.Invoke(entity);
        return entity;
    }

    /// <summary>31049 Base change: a full overwrite of state, template, camp and element.</summary>
    public EntityBase StateChange() => new()
    {
        Uuid = (ulong)Uid,
        NotifyType = EntityBase.Types.NotifyType.Base,
        State = Dead ? EntityState.Dead : EntityState.Alive,
        EntityTemplateID = (ulong)Template.NpcId,
        EntityCamp = CampOverride ?? Template.Camp,
        ElementType = Template.Element,
    };
}

/// <summary>
/// A scripted walk of one monster to a goal (the Battle for Prontera invaders): the route legs still ahead, whether it
/// arrived, and where it left the route for its current fight (the centre of its leash while it fights).
/// </summary>
public sealed class MonsterMarch(float goalX, float goalZ, float arriveRadius)
{
    public float GoalX { get; } = goalX;
    public float GoalZ { get; } = goalZ;
    public float ArriveRadius { get; } = arriveRadius;
    public bool Arrived { get; set; }
    /// <summary>Route points still to walk, nearest first; empty: planned again from where the monster stands.</summary>
    public List<(float X, float Y, float Z)> Route { get; } = [];
    public float LeashX { get; set; }
    public float LeashZ { get; set; }
    /// <summary>Plans in a row that found no way on; past a few the monster stays where it is.</summary>
    public int Failures { get; set; }
    /// <summary>Held where it stands until released (the siege's battering ram without an escort,
    /// TerritoryWarsService.SiegeUnits).</summary>
    public bool Halted { get; set; }
}

/// <summary>Runs a monster's AI each map tick (MonsterService).</summary>
public interface IMonsterBrain
{
    void Tick(MonsterUnit monster, MapInstance map);

    /// <summary>Nothing is in progress for it: its tick only moves the roam clock.</summary>
    bool Dormant(MonsterUnit monster);
}
