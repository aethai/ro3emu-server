using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// MG_TerritoryWars/MG_TerritoryAuction: guild qualification, scheduled war instances and durable ownership.
/// client Logic/TerritoryWars, LC_ActivityParser_TerritoryWar and the auction DAL.
/// Reconstructed server choices are marked (inferred) and collected in docs/systems/territory-wars.md.
/// </summary>
public sealed partial class TerritoryWarsService : IGameTicker, ICombatRule, IStartupInitializer
{
    bool ICombatRule.IsPlayerHostile(GameSession attacker, GameSession defender) =>
        Hostile(attacker, defender) || WorldHostile(attacker, defender);
    bool ICombatRule.CanHitMonster(GameSession attacker, MonsterUnit target) => CanHitObjective(attacker, target);
    bool ICombatRule.IsSkillLineBlocked(GameSession caster, MonsterUnit? target, Vec3 origin, Vec3 destination) =>
        SiegeSkillLineBlocked(caster, target, origin, destination);
    int? ICombatRule.AdmitOwnSkill(GameSession session, int skillId) => CommandSkillAdmit(session, skillId);
    Task ICombatRule.CastOwnSkillAsync(GameSession session, int skillId) => CommandSkillCastAsync(session, skillId);
    Task ICombatRule.LandOwnSkillAsync(GameSession session, JsonElement row) => CommandSkillLandedAsync(session, row);
    public const int Function = 72, SiegeFunction = 67;
    public const uint MapQuery = 83001, MapNotify = 83002, GuildNotify = 83003, Camp = 83007, GuildQuery = 83008,
        LegacyBid = 83010, LegacyQuery = 83011, StageQuery = 83012, StageNotify = 83013, History = 83014,
        ResultNotify = 83015, AuctionTimeNotify = 83016, MarkerNotify = 83017, Minimap = 83018,
        FatigueNotify = 83019, QueueNotify = 83020, QueueEnter = 83021, QueueCancel = 83022, QueueArea = 83023,
        SubmitDrop = 83024, Bid = 84031, AuctionQuery = 84032, AutoSet = 84033, AutoCancel = 84034,
        AutoQuery = 84035, AutoNotify = 84036, RankNotify = 84037, WarHall = 84081, ActivitySync = 5013;

    internal GameData GameData => _data;
    internal AccountStore AccountStore => _accounts;
    internal RoleStore Roles => _roles;
    internal GuildStore GuildStore => _guildStore;
    internal GuildService Guilds => _guilds;
    internal CharacterService Character => _character;
    internal FunctionService Functions => _functions;
    internal TerritoryWarsClock Clock => _clock;
    internal SessionRegistry Sessions => _sessions;
    internal InstanceService Instances => _instances;
    internal SceneService Scene => _scene;
    internal WorldData Maps => _maps;
    internal BuffService Buffs => _buffs;
    internal CombatService Combat => _combat;
    internal RewardService Rewards => _rewards;
    internal NewActivityService Activities => _activities;
    internal GameLoop Loop => _loop;
    internal SemaphoreSlim Gate => _gate;
    internal WorldState CurrentState { get => state; set => state = value; }
    internal Dictionary<int, Battle> Battles => _battles;
    internal Dictionary<string, SiegeRun> SiegeBattles => _siegeBattles;
    internal SiegeService Siege { get; private set; } = null!;
    internal void BindSiege(SiegeService siege) => Siege = siege;
    internal WarMachineService Machines { get; private set; } = null!;
    internal void BindMachines(WarMachineService machines) => Machines = machines;
    internal FactionWorldService FactionWorld { get; private set; } = null!;
    internal void BindFactionWorld(FactionWorldService factionWorld) => FactionWorld = factionWorld;

    // ---- faction world, glory, auctions, scene points, panel facades (owned by FactionWorldService) ----

    public bool WorldHostile(GameSession a, GameSession b) => FactionWorld.WorldHostile(a, b);
    public int WorldCampOf(GameSession s) => FactionWorld.WorldCampOf(s);
    public bool WorldRivals(GameSession killer, GameSession victim) => FactionWorld.WorldRivals(killer, victim);
    public Task WorldLoadedAsync(GameSession s) => FactionWorld.WorldLoadedAsync(s);
    public Task WorldDiedAsync(GameSession s) => FactionWorld.WorldDiedAsync(s);
    public Task<bool> WorldSharedAsync(GameSession s, uint id, ReadOnlyMemory<byte> body) => FactionWorld.WorldSharedAsync(s, id, body);
    public Task<string> ScenePointGmAsync(GameSession s, string[] args) =>
        _loop.OnWorldRequestAsync(() => FactionWorld.ScenePointGmAsync(s, args));
    public long GuildWarPoints(GameSession s) => FactionWorld.GuildWarPoints(s);
    public long SiegeTrackerValue(GameSession s, int target) => FactionWorld.SiegeTrackerValue(s, target);
    public long GloryPoints(GameSession s) => FactionWorld.GloryPoints(s);
    public static long GloryPointsOf(byte[] territoryWars, string epoch) => FactionWorldService.GloryPointsOf(territoryWars, epoch);
    internal static void SiegeHit(SiegeRun battle, long attacker, long victim, long now) => FactionWorldService.SiegeHit(battle, attacker, victim, now);
    internal static long[] SiegeAssists(SiegeRun battle, long killer, long victim, long now) => FactionWorldService.SiegeAssists(battle, killer, victim, now);
    internal void SiegeTrack(SiegeRun battle, IEnumerable<long> roles) => FactionWorld.SiegeTrack(battle, roles);
    internal long[] QualifiedFor(int territory, int? roundId = null) => FactionWorld.QualifiedFor(territory, roundId);
    internal long NextScenePointUid() => FactionWorld.NextScenePointUid();
    internal static IReadOnlyDictionary<int, ScenePoint> ScenePointsOf(BattleState r) => FactionWorldService.ScenePointsOf(r);
    internal static IEnumerable<GameSession> LoadedMembers(Battle b) => FactionWorldService.LoadedMembers(b);
    internal static Dictionary<int, ScenePoint> DefaultScenePoints(long scene) => FactionWorldService.DefaultScenePoints(scene);
    internal Task SetScenePointAsync(Battle b, int pointId, EnumGlobalScenePoint status, long readyTime, long owner) =>
        FactionWorld.SetScenePointAsync(b, pointId, status, readyTime, owner);
    private Task SendScenePointsAsync(GameSession s, Battle b) => FactionWorld.SendScenePointsAsync(s, b);
    private Task SpawnScenePointsAsync(Battle b) => FactionWorld.SpawnScenePointsAsync(b);
    internal PanelView PanelSnapshot() => FactionWorld.PanelSnapshot();
    internal Task QueueGlorySeasonAsync(string epoch) => FactionWorld.QueueGlorySeasonAsync(epoch);
    internal Task SettleGlorySeasonsAsync() => FactionWorld.SettleGlorySeasonsAsync();
    internal Task<IReadOnlyList<(int Place, long Role, long Points)>> GloryStandingsAsync(string epoch) =>
        FactionWorld.GloryStandingsAsync(epoch);
    private Ownership.ReservationKey[] SceneKeys(GameSession s) => FactionWorld.SceneKeys(s);
    private Task ResetWorldAsync() => FactionWorld.ResetWorldAsync();
    private Task ReconcileWorldActorsLockedAsync() => FactionWorld.ReconcileWorldActorsLockedAsync();
    private Task ApplyBattleResultRulesAsync() => FactionWorld.ApplyBattleResultRulesAsync();
    private Task SyncGloryAsync(GameSession s) => FactionWorld.SyncGloryAsync(s);
    private Task GloryRewardAsync(GameSession s, BattleGloryRankRewardReq req) => FactionWorld.GloryRewardAsync(s, req);
    private AuctionRound? Round() => FactionWorld.Round();
    private Task BidAsync(GameSession s, TerritoryAuctionBidReq req) => FactionWorld.BidAsync(s, req);
    private Task SendRanksAsync(GameSession s) => FactionWorld.SendRanksAsync(s);
    private Task LegacyBidAsync(GameSession s, TerritoryWarsAuctionReq req) => FactionWorld.LegacyBidAsync(s, req);
    private Task LegacyQueryAsync(GameSession s, GetTerritoryWarsAuctionInfoReq req) => FactionWorld.LegacyQueryAsync(s, req);
    private Task AutoSetAsync(GameSession s, TerritoryAutoBidSetReq req) => FactionWorld.AutoSetAsync(s, req);
    private Task AutoCancelAsync(GameSession s, TerritoryAutoBidCancelReq req) => FactionWorld.AutoCancelAsync(s, req);
    private Task SendAutoAsync(GameSession s) => FactionWorld.SendAutoAsync(s);
    private Task AuctionClockAsync() => FactionWorld.AuctionClockAsync();
    private Task SubmitDropAsync(GameSession s) => FactionWorld.SubmitDropAsync(s);
    private Task WarHallAsync(GameSession s) => FactionWorld.WarHallAsync(s);
    internal EventEconomyMutation? SiegeMailSource(IReadOnlyDictionary<long, List<MailService.Attachment>> awards, string sourceKey) =>
        TerritoryWarsEconomy.SiegeMailSource(_data, _loop.NowMs, awards, sourceKey);

    // ---- war machines & command facades (owned by WarMachineService) ----

    internal System.Collections.Concurrent.ConcurrentDictionary<long, (VehicleUnit Unit, InstanceService.Room Room)> Vehicles => Machines.Vehicles;
    public Task<bool> CannonSharedAsync(GameSession s, uint id, ReadOnlyMemory<byte> body) => Machines.CannonSharedAsync(s, id, body);
    public Task<bool> VehicleSharedAsync(GameSession s, uint id, ReadOnlyMemory<byte> body) => Machines.VehicleSharedAsync(s, id, body);
    public Task VehicleMovedAsync(GameSession s, WalkReq walk) => Machines.VehicleMovedAsync(s, walk);
    public Task PlatformMovedAsync(GameSession s) => Machines.PlatformMovedAsync(s);
    internal Task SendCommandBoardAsync(GameSession s) => Machines.SendCommandBoardAsync(s);
    internal bool MachineHittable(GameSession s, SiegeRun battle, long camp) => Machines.MachineHittable(s, battle, camp);
    internal VehicleUnit? NewVehicle(int npcId, InstanceService.Room room, MapPoint spot, long owner, long camp, long guild) =>
        Machines.NewVehicle(npcId, room, spot, owner, camp, guild);
    private int? CommandSkillAdmit(GameSession s, int skill) => Machines.CommandSkillAdmit(s, skill);
    private Task CommandSkillCastAsync(GameSession s, int skill) => Machines.CommandSkillCastAsync(s, skill);
    private Task CommandSkillLandedAsync(GameSession s, JsonElement row) => Machines.CommandSkillLandedAsync(s, row);
    private Task SetMarkAsync(GameSession s, DungeonSetMarkPosReq req) => Machines.SetMarkAsync(s, req);
    private Task GatherAsync(GameSession s, DungeonGatherMarkPosReq req) => Machines.GatherAsync(s, req);
    private Task CommandMarkAsync(GameSession s, GvgWarUpdateCommandMarkReq req) => Machines.CommandMarkAsync(s, req);
    private Task TeleportResponseAsync(GameSession s, DungeonTeleportResponseReq req) => Machines.TeleportResponseAsync(s, req);
    private Task PlatformClockAsync(Battle b, long elapsed) => Machines.PlatformClockAsync(b, elapsed);
    private Task EndPlatformsAsync(Battle b) => Machines.EndPlatformsAsync(b);
    private Task EndWarMachinesAsync(InstanceService.Room room) => Machines.EndWarMachinesAsync(room);

    // ---- siege facades (owned by SiegeService) ----

    internal const long SiegeScene = SiegeService.SiegeScene;
    internal const int SiegeGateStage = SiegeService.SiegeGateStage;
    // The siege's operator commands and entry take the territories' keys: on the world's loop (OnWorldRequestAsync).
    public Task<string> SiegeGmAsync(string[] args) => _loop.OnWorldRequestAsync(() => Siege.SiegeGmAsync(args));
    public Task<bool> SiegeEnterAsync(GameSession s, EnterDungeonReq req) =>
        req.SceneEntry != SiegeScene ? Task.FromResult(false) : _loop.OnWorldRequestAsync(() => Siege.SiegeEnterAsync(s, req));
    public Task<bool> SiegeSharedAsync(GameSession s, uint id, ReadOnlyMemory<byte> body) => Siege.SiegeSharedAsync(s, id, body);
    public Task<bool> SiegeBagSharedAsync(GameSession s, uint id, ReadOnlyMemory<byte> body) => Siege.SiegeBagSharedAsync(s, id, body);
    internal Task SettleSiegeForTestAsync(string key, long winner) => Siege.SettleSiegeForTestAsync(key, winner);
    internal bool SiegeSkillLineBlocked(GameSession caster, MonsterUnit? target, Vec3 origin, Vec3 destination) =>
        Siege.SiegeSkillLineBlocked(caster, target, origin, destination);
    private bool SiegeCanHit(GameSession s, MonsterUnit m, SiegeRun battle) => Siege.SiegeCanHit(s, m, battle);
    private bool SiegeHostile(GameSession a, GameSession b) => Siege.SiegeHostile(a, b);
    private Task SiegeLeavingAsync(GameSession s) => Siege.SiegeLeavingAsync(s);
    private bool SiegeMember(GameSession s, SiegeRun battle) => Siege.SiegeMember(s, battle);
    private bool SiegeActive(SiegeRun battle) => Siege.SiegeActive(battle);
    private Task PublishSiegeIfChangedAsync() => Siege.PublishSiegeIfChangedAsync();
    private SiegeBaseInfoNtf SiegeBase(GameSession? viewer = null) => Siege.SiegeBase(viewer);
    private Task SiegeBaseAsync(GameSession s, GetSiegeBaseInfoReq req) => Siege.SiegeBaseAsync(s, req);
    private Task SiegeClockAsync() => Siege.SiegeClockAsync();
    private Task SiegeHistoryAsync(GameSession s, SiegeCityHistoryInfoReq req) => Siege.SiegeHistoryAsync(s, req);
    private (long Attack, long Defense) SiegeGuilds(int city) => Siege.SiegeGuilds(city);
    private static string SiegeKey(int city, long start) => SiegeService.SiegeKey(city, start);
    private TimedTodoSchedule.Occurrence? SiegeWindow() => Siege.SiegeWindow();
    private int SiegeZone(int city) => Siege.SiegeZone(city);

    private readonly GameData _data;
    private readonly AccountStore _accounts;
    private readonly RoleStore _roles;
    private readonly GuildStore _guildStore;
    private readonly GuildService _guilds;
    private readonly CharacterService _character;
    private readonly FunctionService _functions;
    private readonly TerritoryWarsClock _clock;
    private readonly SessionRegistry _sessions;
    private readonly InstanceService _instances;
    private readonly SceneService _scene;
    private readonly WorldData _maps;
    private readonly BuffService _buffs;
    private readonly CombatService _combat;
    private readonly RewardService _rewards;
    private readonly NewActivityService _activities;
    private readonly GameLoop _loop;
    private readonly ILogger<TerritoryWarsService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WorldState _committedState = new();
    private bool _loaded;

    public void Initialize() => EnsureLoaded();

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        _committedState = _accounts.ReadSync<byte[]?>(new TerritoryRealmReadPlan(RealmStateKind.TerritoryWars)) is { } saved
            ? JsonSerializer.Deserialize<WorldState>(saved)! : new();
    }

    private sealed class StateStage(WorldState value, GameLoop.WorkPermit? permit)
    {
        public WorldState Value = value;
        public readonly GameLoop.WorkPermit? Permit = permit;
        public bool Active = true;
    }
    private readonly AsyncLocal<StateStage?> _stagedState = new();
    private bool RoleRequiresRecovery(long roleId) =>
        _loop.Owners?.Cached(roleId)?.State == Ownership.RoleOwnerState.RecoveryRequired;
    private WorldState state
    {
        get
        {
            EnsureLoaded();
            return _stagedState.Value is { Active: true } stage
                ? ReferenceEquals(stage.Permit, _loop.CurrentWork) ? stage.Value : Copy(_committedState)
                : _committedState;
        }
        set
        {
            if (_stagedState.Value is { Active: true } stage)
            {
                if (!ReferenceEquals(stage.Permit, _loop.CurrentWork))
                    throw new InvalidOperationException("Territory stage escaped its game-loop work permit.");
                stage.Value = value;
            }
            else
            {
                _loaded = true;
                _committedState = value;
            }
        }
    }
    internal IDisposable StageState()
    {
        var prior = _stagedState.Value;
        var stage = new StateStage(Copy(state), _loop.CurrentWork);
        _stagedState.Value = stage;
        // AsyncLocal assignments made by an awaited child do not flow back to its caller.
        // Establish the mutable fanout batch here, before any child publishes to recipients.
        if (_pendingActivity.Value is not { Active: true } batch || !ReferenceEquals(batch.Permit, _loop.CurrentWork))
            _pendingActivity.Value = new ActivityBatch(_loop.CurrentWork);
        return new StageLease(() => { stage.Active = false; _stagedState.Value = prior; });
    }
    private sealed class StageLease(Action release) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) release();
        }
    }
    internal Ownership.ReservationKey[] MutationKeys(GameSession? actor, IReadOnlyCollection<long>? additionalGuilds = null,
        bool includeParticipants = false)
    {
        var keys = new HashSet<Ownership.ReservationKey>
        {
            Ownership.ReservationKey.Entity("realm", nameof(RealmStateKind.TerritoryWars)),
        };
        if (state.Epoch.Length > 0) keys.Add(Ownership.ReservationKey.Entity("territory_season", state.Epoch));
        if (Epoch.Length > 0) keys.Add(Ownership.ReservationKey.Entity("territory_season", Epoch));
        if (_seasonCleanupState is { Epoch.Length: > 0 } retiring)
            keys.Add(Ownership.ReservationKey.Entity("territory_season", retiring.Epoch));
        if (actor?.Role is { } role) keys.Add(Ownership.ReservationKey.Role(role.Id));
        if (includeParticipants)
        {
            foreach (var session in _sessions.All().Where(s => s.Role != null && !RoleRequiresRecovery(s.Role.Id) && s.Instances.TerritoryWars != null &&
                (state.Epoch != Epoch || s.Instances.TerritoryBattle == null && s.Instances.TerritoryWars.Fatigue > 0
                 || _seasonCleanupState != null && (s.Instances.TerritoryBattle?.Epoch == _seasonCleanupState.Epoch
                     || s.Instances.SiegeBattle?.Epoch == _seasonCleanupState.Epoch))))
                keys.Add(Ownership.ReservationKey.Role(session.Role!.Id));
            foreach (var player in state.Battles.Values.SelectMany(b => b.Players.Keys)
                .Concat(state.SiegeRuns.Values.SelectMany(b => b.Players.Keys))
                .Concat(_seasonCleanupState?.Battles.Values.SelectMany(b => b.Players.Keys) ?? [])
                .Concat(_seasonCleanupState?.SiegeRuns.Values.SelectMany(b => b.Players.Keys) ?? [])
                .Concat(_seasonRoleProjectionPending.Where(id => !RoleRequiresRecovery(id))))
                keys.Add(Ownership.ReservationKey.Role(player));
        }
        foreach (var guild in state.Rounds.Values.SelectMany(r => r.Zones.Values)
            .SelectMany(z => z.Entries).Select(e => e.GuildId)
            .Concat(state.Rounds.Values.SelectMany(r => r.Auto.Keys))
            .Concat(actor == null ? [] : [Own(actor)?.Id ?? 0])
            .Concat(additionalGuilds ?? []).Where(id => id > 0))
            keys.Add(Ownership.ReservationKey.Entity("guild", guild.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return [.. keys];
    }
    internal async Task<Ownership.LegacyOwnerScope?> EnterGateAsync(string origin, GameSession? actor = null,
        IReadOnlyCollection<long>? additionalGuilds = null, bool includeParticipants = false)
    {
        if (_loop.Owners is not { } owners) { await _gate.WaitAsync(); return null; }
        if (owners.Current is { RuntimeOnly: false })
            return await owners.EnterWithGateAsync(origin, _gate, MutationKeys(actor, additionalGuilds, includeParticipants));
        // One operation across the retries: blocked only by logins' shared season holds, it marks the season so new
        // logins queue behind it instead of starving it.
        using var retry = owners.Retries();
        while (true)
        {
            await _gate.WaitAsync();
            try
            {
                // A preceding pass may finish a season or quarantine one projection while this
                // caller waits. Select participants under the gate, never retain that old key set.
                if (owners.TryEnter(origin, MutationKeys(actor, additionalGuilds, includeParticipants), retry) is { } scope)
                    return scope;
            }
            catch { _gate.Release(); throw; }
            var changed = owners.Reservations.Changed;
            _gate.Release();
            await changed;
        }
    }
    private readonly Dictionary<int, Battle> _battles = [];
    private readonly Dictionary<string, SiegeRun> _siegeBattles = [];
    private readonly Dictionary<GameSession, QueueEntry> _queue = [];
    private TimeSpan _lastTick;
    private bool _ticking, _reconciledOnce; // the first reconciliation runs on the loop's first tick (startup), not 1 s later
    private sealed class ActivityBatch(GameLoop.WorkPermit? permit)
    {
        public readonly GameLoop.WorkPermit? Permit = permit;
        public readonly Dictionary<GameSession, (long RoleId, Ownership.AttachmentLease? Attachment)> Peers = [];
        public bool Active = true;
    }
    private readonly AsyncLocal<ActivityBatch?> _pendingActivity = new();

    public TerritoryWarsService(GameData data, AccountStore accounts, RoleStore roles, GuildStore guildStore,
        GuildService guilds, CharacterService character, FunctionService functions, TerritoryWarsClock clock,
        SessionRegistry sessions, InstanceService instances, SceneService scene, WorldData maps,
        CombatService combat, BuffService buffs, RewardService rewards, NewActivityService activities,
        GameLoop loop, ILogger<TerritoryWarsService> log)
    {
        this._data = data; this._accounts = accounts; this._roles = roles; this._guildStore = guildStore;
        this._guilds = guilds; this._character = character; this._functions = functions; this._clock = clock;
        this._sessions = sessions; this._instances = instances; this._scene = scene; this._maps = maps;
        this._buffs = buffs; this._combat = combat; this._rewards = rewards; this._activities = activities;
        this._loop = loop; this._log = log; activities.TerritoryWarState = BuildActivityState;
        scene.Loaded.Subscribe(LoadedAsync);
        scene.LoadedKeys.Subscribe(SceneKeys);
        scene.Leaving.Subscribe(LeavingAsync);
        combat.Killed.Subscribe((s, m) => InBattle(s, () => KilledAsync(s, m)), name: Hook + nameof(KilledAsync));
        combat.PlayerDied.Subscribe(DiedAsync);
        // DiedAsync publishes the battle's own countdown for a recorded participant.
        combat.ReviveInfoOwners.Subscribe(s => s.Instances.TerritoryBattle is { } battle && s.Role is { } role && battle.State.Players.ContainsKey(role.Id));
        combat.EventDamageRecorded.Subscribe((s, m, n) => InBattle(s, () => DamageRecordedAsync(s, m, n)),
            name: Hook + nameof(DamageRecordedAsync));
        combat.PvpDealtAsync.Subscribe((s, victim, n, lethal) => InBattle(s, () => PvpRecordedAsync(s, victim, n, lethal)),
            name: Hook + nameof(PvpRecordedAsync));
        combat.HealedAsync.Subscribe((s, n) => InBattle(s, () => BattleHealRecordedAsync(s, n)), name: Hook + nameof(BattleHealRecordedAsync));
    }
    private const string Hook = nameof(TerritoryWarsService) + "."; // a battle's hooks settle on the world's loop (E1.5)
    private Task InBattle(GameSession s, Func<Task> f) => s.Instances.TerritoryBattle is null ? Task.CompletedTask : _loop.OnWorldRequestAsync(f);

    public sealed class RoleState
    {
        public string Epoch { get; set; } = "";
        public Dictionary<string, RoleSeason> Seasons { get; set; } = [];
        public int Camp { get; set; } = 1;
        public long LastCampChange { get; set; }
        public long Honor { get; set; }
        public long Valor { get; set; }
        public int Fatigue { get; set; }
        public int FatigueKills { get; set; }
        public long LastFatigue { get; set; }
        public long Donated { get; set; }
        public Dictionary<long, long> Donations { get; set; } = [];
        public Dictionary<string, int> WorldLandClaims { get; set; } = [];
        public Dictionary<string, List<Grant>> Pending { get; set; } = [];
        public HashSet<string> Paid { get; set; } = [];
        public GloryState Glory { get; set; } = new();
        public Dictionary<string, GloryState> GlorySeasons { get; set; } = [];
    }
    public sealed record Grant(int Entry, int Count, int Bind = 0);
    public sealed record RoleSeason(long Honor, long Valor, long Donated, Dictionary<long, long> Donations);
    public sealed class WorldState
    {
        public string Epoch { get; set; } = "";
        public int LastStage { get; set; }
        public Dictionary<int, long> Owners { get; set; } = [];
        public Dictionary<int, AuctionRound> Rounds { get; set; } = [];
        public Dictionary<int, BattleState> Battles { get; set; } = [];
        public Dictionary<int, List<byte[]>> Results { get; set; } = [];
        public Dictionary<int, List<byte[]>> SiegeHistory { get; set; } = [];
        public Dictionary<string, SiegeRunState> SiegeRuns { get; set; } = [];
        public Dictionary<long, long> Donations { get; set; } = [];
        public Dictionary<int, List<long>> RuleResults { get; set; } = [];
        public Dictionary<long, WorldDrop> WorldDrops { get; set; } = [];
        public long NextWorldDropId { get; set; } = 1;
        public Dictionary<int, long> WorldActivityRespawns { get; set; } = [];
        public Dictionary<int, long> WorldActivityOccurrences { get; set; } = [];
        public Dictionary<string, WorldPickupOccurrence> WorldPickupOccurrences { get; set; } = [];
        /// <summary>Past seasons whose Battle Merit standings are still to be mailed (TerritoryWarsService.BattleGlorySeason).</summary>
        public List<string> GlorySettle { get; set; } = [];
    }
    internal static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    internal async Task SaveAsync(WorldState value, string kind = "state", GameSession? actor = null,
        string? sourceKey = null)
    {
        var transaction = _roles.NewTransaction();
        Save(value, transaction);
        if (TerritoryWarsEconomy.WarsEconomy(_data, _loop.NowMs,
            new(_committedState, value, [], [], kind, sourceKey ?? "state-only", actor)) is { } economy)
        {
            if (sourceKey == null) throw new InvalidOperationException("Territory economic state save needs a natural source key.");
            if (actor?.Role is { } role) transaction.PinRole(role.Id);
            transaction.WithEventEconomy(economy);
        }
        await _roles.CommitAsync(transaction, "territory/save");
        _committedState = Copy(value);
    }
    internal async Task CommitAsync(WorldState next, IEnumerable<GuildStore.State>? changed = null,
        string kind = "transition", GameSession? actor = null, string? sourceKey = null)
    {
        var transaction = _roles.NewTransaction();
        var changedGuilds = (changed ?? []).DistinctBy(g => g.Id).ToArray();
        var oldGuilds = changedGuilds.Select(g => _guildStore.Get(g.Id))
            .Where(g => g != null).Cast<GuildStore.State>().ToArray();
        foreach (var g in changedGuilds) _guildStore.EnlistSave(g, transaction, "Guild changed during territory transaction");
        Save(next, transaction);
        if (TerritoryWarsEconomy.WarsEconomy(_data, _loop.NowMs,
            new(_committedState, next, oldGuilds, changedGuilds, kind, sourceKey ?? "state-only", actor)) is { } economy)
        {
            if (sourceKey == null) throw new InvalidOperationException("Territory economic transition needs a natural source key.");
            if (actor?.Role is { } role) transaction.PinRole(role.Id);
            transaction.WithEventEconomy(economy);
        }
        await _roles.CommitAsync(transaction, "territory/commit");
        PublishCommitted(next);
    }
    internal void PublishCommitted(WorldState value)
    {
        _committedState = Copy(value);
        state = value;
    }
    internal string Epoch => _clock.Epoch;
    internal RoleState LoadRole(long id)
    {
        var value = _roles.LoadTerritoryWars(id) is { } bytes ? JsonSerializer.Deserialize<RoleState>(bytes)! : new();
        if (value.Epoch == Epoch) return value;
        if (value.Epoch.Length > 0) value.Seasons[value.Epoch] = new(value.Honor, value.Valor, value.Donated, value.Donations);
        var season = value.Seasons.GetValueOrDefault(Epoch);
        value.Epoch = Epoch;
        value.Honor = season?.Honor ?? 0; value.Valor = season?.Valor ?? 0; value.Donated = season?.Donated ?? 0;
        value.Donations = season?.Donations ?? [];
        value.Fatigue = 0; value.FatigueKills = 0; value.LastFatigue = _clock.Now;
        return value;
    }
    private async Task SaveRoleAsync(long id, RoleState value)
    {
        var transaction = _roles.NewTransaction();
        SaveRole(id, value, transaction);
        await _roles.CommitAsync(transaction, "territory/role");
    }
    internal async Task<long> AllocateStatisticsIdAsync()
    {
        var transaction = _accounts.NewTransaction();
        int index = transaction.Add(new RoleIdentityWritePlan(RoleIdentityWriteKind.AllocateInstance));
        var receipts = await transaction.CommitAsync(_accounts, "territory/statistics-id");
        return (long)receipts[index]!;
    }
    internal static void SaveRole(long id, RoleState value, RoleItemPlanBuilder tx) =>
        tx.RoleBlob(id, "territory_wars", JsonSerializer.SerializeToUtf8Bytes(value));
    internal static void Save(WorldState value, RoleItemPlanBuilder tx) =>
        tx.Add(new RealmStatePlan(RealmStateKind.TerritoryWars, JsonSerializer.SerializeToUtf8Bytes(value)));
    internal GuildStore.State? Own(GameSession s) => s.Role == null ? null : _guildStore.ForRole(s.Role.Id);
    /// <summary>
    /// The role's guild id for per-hit checks. GuildService keeps <see cref="GameSession.Guild"/> current on login,
    /// join, leave and kick; <see cref="Own"/> joins and deserializes the whole guild row, which combat called
    /// ~90 times per player per second in a siege.
    /// </summary>
    internal long OwnId(GameSession s) => s.Role == null ? 0 : s.Guild is { } g ? g.GuildId : Own(s)?.Id ?? 0;
    internal static bool Right(GuildStore.State g, long role, int right) => g.Members.TryGetValue(role, out var m)
        && (m.Official == 1 || g.Rights.GetValueOrDefault(right)?.Contains(m.Official) == true);
    internal IEnumerable<JsonElement> Zones => _data.Table("GVGWarZoneConfig").Values;
    private JsonElement? Zone(int id) => _data.Row("GVGWarZoneConfig", id);
    internal int Parent(int id) => Zone(id) is { } row ? (int)GameData.Int(row, "_iBelongID") : 0;
    internal int ZoneType(int id) => Zone(id) is { } row ? (int)GameData.Int(row, "_iType") : 0;
    public long OwnerOf(int id) => state.Owners.GetValueOrDefault(id);
    internal void AssignTerritoryOwner(WorldState next, int zone, long winner)
    {
        if (zone <= 0 || winner <= 0) return;
        next.Owners[zone] = winner;
        // Connecting lands inherit their capital; independent strongholds retain their own owners.
        if (ZoneType(zone) == 2)
            foreach (var z in Zones.Where(z => GameData.Int(z, "_iType") == 4 && Parent((int)Id(z)) == zone))
                next.Owners[(int)Id(z)] = winner;
    }
    public int GuildPoint(long id) => state.Owners.Where(x => x.Value == id && ZoneType(x.Key) == 3).Select(x => x.Key).Order().FirstOrDefault();
    public Func<long, int, long> GuildEscortScore { get; set; } = (_, _) => 0;
    internal int RootOf(int id) { while (Parent(id) != 0) id = Parent(id); return id; }
    internal static long Id(JsonElement row) => GameData.Int(row, "_iID");
    /// <summary>A notice to one role, sent on the loop that owns its session (the world's passes reach every map's).</summary>
    internal async Task Send(GameSession s, uint id, IMessage msg)
    {
        try { await _loop.OnSessionAsync(s, () => s.SendGameAsync(id, msg)); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
        { _log.LogDebug(e, "Territory notification {Id} to closed role {Role}", id, s.Role?.Id); }
    }
    internal Task Error(GameSession s, uint request, int error) => s.SendGameAsync(MsgId.CommonError,
        new CommonErrorNtf { ErrorCode = error });

    /// <summary>Exact territory owner request set shared with dispatcher admission.</summary>
    internal static bool IsOwnerRequest(uint id) => id is
        MapQuery or MapNotify or GuildNotify or Camp or GuildQuery or LegacyBid or LegacyQuery or StageQuery
            or StageNotify or History or ResultNotify or AuctionTimeNotify or MarkerNotify or Minimap or FatigueNotify
            or QueueNotify or QueueEnter or QueueCancel or QueueArea or SubmitDrop or Bid or AuctionQuery or AutoSet
            or AutoCancel or AutoQuery or AutoNotify or RankNotify or WarHall or SiegeBaseQuery or SiegeHistoryQuery or SiegeResultNotify
            or SiegeToolAdd
            or SetMark or GatherMark or CommandMark or TeleportResponse or GloryRankReward;

    /// <summary>Route only shared packets that this territory family can actually consume.</summary>
    internal bool IsSharedOwnerRequest(GameSession session, uint id, ReadOnlyMemory<byte> body)
    {
        if (id == SceneService.NpcInteraction)
        {
            long uid = NpcInteractionReq.Parser.ParseFrom(body.Span).NpcUid;
            return uid >= WorldPickupUidBase && uid < WorldPickupUidEnd;
        }
        if (id == 30400)
        {
            var request = EnterDungeonReq.Parser.ParseFrom(body.Span);
            return request.SceneEntry == SiegeScene || request.Param?.Territory != null ||
                Zones.Any(zone => GameData.Int(zone, "_iDungeonID") == request.SceneEntry);
        }
        if (id == 30114)
        {
            var ids = DungeonStatisticsInfoWithDungeonReq.Parser.ParseFrom(body.Span).StaisticsIds;
            return ids.Any(stat => state.Battles.Values.Any(b => b.StatisticsId == stat)
                || state.SiegeRuns.Values.Any(b => b.StatisticsId == stat));
        }
        return (id is 30106 or 30110 or 30116 or 30117) &&
            (session.Instances.TerritoryBattle != null || session.Instances.SiegeBattle != null);
    }

    /// <summary>A member's territory request is the territories' (stage E1.5, Q167): it runs on the world's loop, which
    /// holds the season, its guilds and their rows (<see cref="GameLoop.OnWorldRequestAsync"/>).</summary>
    public Task<bool> HandleOnWorldAsync(GameSession s, uint id, ReadOnlyMemory<byte> body) =>
        IsOwnerRequest(id) ? _loop.OnWorldRequestAsync(() => HandleAsync(s, id, body)) : Task.FromResult(false);

    /// <summary>Only declared requests mutate state; inbound notification IDs cannot author results or ownership.</summary>
    public async Task<bool> HandleAsync(GameSession s, uint id, ReadOnlyMemory<byte> body)
    {
        if (!IsOwnerRequest(id)) return false;
        if (s.Role == null) return true;
        using var reservation = await EnterGateAsync("territory/request", s);
        using var stagedTerritoryState = StageState();
        try
        {
            if (_seasonCleanupState != null)
                throw new InvalidOperationException("Territory season runtime cleanup is pending.");
            switch (id)
            {
                case MapQuery: await Send(s, id, new TerritoryWarsGetMapDataResp { Data = MapData(TerritoryWarsGetMapDataReq.Parser.ParseFrom(body.Span)) }); break;
                case GuildQuery: await Send(s, id, new TerritoryWarsGetGuildDataResp { GuildData = GuildData(Own(s)?.Id ?? 0) }); break;
                case StageQuery: await Send(s, id, StageData()); break;
                // A member's own camp, its teleport in the battle room and its glory claims are its loop's; the
                // territories' keys stay held by the world's scope meanwhile.
                case Camp: await _loop.OnSessionAsync(s, () => SetCampAsync(s, PvpSetRoleCampReq.Parser.ParseFrom(body.Span))); break;
                case LegacyBid: await LegacyBidAsync(s, TerritoryWarsAuctionReq.Parser.ParseFrom(body.Span)); break;
                case LegacyQuery: await LegacyQueryAsync(s, GetTerritoryWarsAuctionInfoReq.Parser.ParseFrom(body.Span)); break;
                case Bid: await BidAsync(s, TerritoryAuctionBidReq.Parser.ParseFrom(body.Span)); break;
                case AuctionQuery: await SendRanksAsync(s); break;
                case AutoSet: await AutoSetAsync(s, TerritoryAutoBidSetReq.Parser.ParseFrom(body.Span)); break;
                case AutoCancel: await AutoCancelAsync(s, TerritoryAutoBidCancelReq.Parser.ParseFrom(body.Span)); break;
                case AutoQuery: await SendAutoAsync(s); break;
                case History: await HistoryAsync(s, GetTerritoryWarsHistoryStatisticsReq.Parser.ParseFrom(body.Span)); break;
                case Minimap:
                    await _loop.OnSessionAsync(s, async () =>
                    {
                        s.Instances.TerritoryMinimapOpen = TerritoryWarsMapOpenMinimapStatus.Parser.ParseFrom(body.Span).IsOpen;
                        if (s.Instances.TerritoryMinimapOpen) await SendMarkersAsync(s);
                    });
                    break;
                case QueueCancel: await CancelQueueAsync(s, TerritoryWarQueueExitReason.Cancel); await Send(s, id, new TerritoryWarQueueCancelRes()); break;
                case SubmitDrop: await _loop.OnSessionAsync(s, () => SubmitDropAsync(s)); break;
                case WarHall: await WarHallAsync(s); break;
                case SiegeBaseQuery: await SiegeBaseAsync(s, GetSiegeBaseInfoReq.Parser.ParseFrom(body.Span)); break;
                case SiegeHistoryQuery: await SiegeHistoryAsync(s, SiegeCityHistoryInfoReq.Parser.ParseFrom(body.Span)); break;
                case SiegeToolAdd: await Send(s, id, new GuildWartimeStoreItemAddResp { Result = ErrorCodes.FeatureUnavailable }); break;
                // The marks are the battle room's board: its map's loop, the member's own while it is in the room.
                case SetMark: await _loop.OnSessionAsync(s, () => SetMarkAsync(s, DungeonSetMarkPosReq.Parser.ParseFrom(body.Span))); break;
                case GatherMark: await _loop.OnSessionAsync(s, () => GatherAsync(s, DungeonGatherMarkPosReq.Parser.ParseFrom(body.Span))); break;
                case CommandMark: await _loop.OnSessionAsync(s, () => CommandMarkAsync(s, GvgWarUpdateCommandMarkReq.Parser.ParseFrom(body.Span))); break;
                case TeleportResponse: await _loop.OnSessionAsync(s, () => TeleportResponseAsync(s, DungeonTeleportResponseReq.Parser.ParseFrom(body.Span))); break;
                case GloryRankReward: await _loop.OnSessionAsync(s, () => GloryRewardAsync(s, BattleGloryRankRewardReq.Parser.ParseFrom(body.Span))); break;
            }
        }
        finally { stagedTerritoryState.Dispose(); _gate.Release(); reservation?.Dispose(); }
        await FlushActivityAsync();
        return true;
    }

    /// <summary>The current season entity the login's own projection alignment needs, reserved up front by
    /// the role select.</summary>
    internal Ownership.ReservationKey[] LoginKeys() =>
        Epoch.Length > 0 ? [Ownership.ReservationKey.SharedEntity("territory_season", Epoch)] : [];

    public async Task LoginAsync(GameSession s)
    {
        s.Instances.TerritoryBattle = null;
        s.Instances.SiegeBattle = null;
        s.Instances.TerritoryMinimapOpen = false;
        // No realm reconciliation inside the login (it reserved Realm-wide territory state and every
        // participant). The one-second Tick runs it from startup; a stage change it publishes reaches this session
        // once its TerritoryWars projection is set below.
        if (s.Role is not { } role) return;
        long roleId = role.Id;
        var attachment = s.Attachment;
        using (var scope = _loop.Owners is { } owners
            ? await owners.EnterAsync("territory/login season role", Ownership.ReservationKey.Role(roleId),
                // Shared: logins only align their own projection; a season change holds the season exclusively.
                Ownership.ReservationKey.SharedEntity("territory_season", Epoch)) : null)
        {
            if (s.Role?.Id != roleId || !ReferenceEquals(s.Attachment, attachment)) return;
            var saved = _roles.LoadTerritoryWars(roleId);
            var aligned = LoadRole(roleId);
            var savedEpoch = saved is { Length: > 0 } ? JsonSerializer.Deserialize<RoleState>(saved)?.Epoch : null;
            if (savedEpoch != aligned.Epoch) await SaveRoleAsync(roleId, aligned);
            if (s.Role?.Id != roleId || !ReferenceEquals(s.Attachment, attachment)) return;
            s.Instances.TerritoryWars = aligned;
            _seasonRoleProjectionPending.Remove(roleId);
        }
        foreach (var handler in CampChanged.Handlers) handler(s); // the quests settled at login before this state was loaded
        // Epoch alignment just committed this role projection. An empty outbox needs no reload
        // after that write invalidates the login snapshot; nonempty delivery still checks its source.
        if (s.Instances.TerritoryWars!.Pending.Count != 0) await DeliverAsync(s);
        await Send(s, StageNotify, StageData());
        await SyncGloryAsync(s);
        await Send(s, MapNotify, new TerritoryWarsMapDataNotify { Data = MapData() });
        await Send(s, GuildNotify, new TerritoryWarsNotifySiegeCampChange { GuildData = GuildData(Own(s)?.Id ?? 0) });
        await SyncActivityAsync(s);
        await SyncSiegeAsync(s, committedRole: s.Instances.TerritoryWars);
        await Send(s, SiegeBaseQuery, new GetSiegeBaseInfoRsp { SiegeBaseInfo = SiegeBase(s) });
    }

    private GetTerritoryWarsStageResp StageData()
    {
        var stage = _clock.Current;
        var value = stage.Type switch
        {
            4 or 8 or 12 => TerritoryWarsBattleState.OnAuction,
            16 or 17 or 18 => TerritoryWarsBattleState.OnLastAuction,
            5 or 9 or 13 => TerritoryWarsBattleState.AuctionEnd,
            6 or 10 or 14 => TerritoryWarsBattleState.Fighting,
            15 or 99 => TerritoryWarsBattleState.End,
            _ => TerritoryWarsBattleState.NotOpen,
        };
        // Seconds: the legacy auction UI subtracts GetSystemTime directly, as activity 5013 does (BuildActivityState).
        return new() { State = value, StartTime = stage.StartTime, EndTime = stage.EndTime };
    }

    /// <summary>83001 selective hierarchy. Owners are guild identities; the neutral owner remains zero.</summary>
    public TerritoryWarsMapData MapData(TerritoryWarsGetMapDataReq? req = null)
    {
        bool all = req == null || req.ZoneIds.Count + req.StateIds.Count + req.PointIds.Count == 0;
        var result = new TerritoryWarsMapData();
        foreach (var row in Zones)
        {
            int id = (int)Id(row), type = (int)GameData.Int(row, "_iType"), parent = Parent(id), root = RootOf(id);
            long owner = OwnerOf(id);
            var snap = owner > 0 && _guildStore.Get(owner) is { } g ? _guilds.Snapshot(g) : null;
            if (type == 1 && (all || req!.ZoneIds.Contains(id)))
            {
                var z = new TerritoryWarsZoneMapData { ZoneId = id, StrategyGuildId = owner, StrategyGuildInfo = snap };
                z.StateIds.AddRange(Zones.Where(x => GameData.Int(x, "_iType") == 2 && Parent((int)Id(x)) == id).Select(Id));
                z.PointIds.AddRange(Zones.Where(x => GameData.Int(x, "_iType") >= 3 && RootOf((int)Id(x)) == id).Select(Id));
                result.ZoneDatas[id] = z;
            }
            if (type == 2 && (all || req!.StateIds.Contains(id) || req.ZoneIds.Contains(root)))
            {
                var z = new TerritoryWarsStateMapData { StateId = id, ZoneId = root, StrategyGuildId = owner, StrategyGuildInfo = snap };
                z.PointIds.AddRange(Zones.Where(x => Parent((int)Id(x)) == id).Select(Id));
                result.StateDatas[id] = z;
            }
            if (type >= 3 && (all || req!.PointIds.Contains(id) || req.StateIds.Contains(parent) || req.ZoneIds.Contains(root)))
                result.PointDatas[id] = new TerritoryWarsPointMapData { PointId = id, ZoneId = root, StateId = parent, StrategyGuildId = owner, StrategyGuildInfo = snap };
        }
        return result;
    }

    private TerritoryWarsGuildData GuildData(long guildId)
    {
        var g = new TerritoryWarsGuildData();
        foreach (var (id, owner) in state.Owners.Where(x => x.Value == guildId && guildId > 0)) g.OccupyWarzone[id] = true;
        var round = Round();
        if (round != null)
        {
            var z = round.Zones.Values.FirstOrDefault(z => z.Entries.Any(e => e.GuildId == guildId));
            if (z != null) { g.ZoneId = RootOf(z.Id); g.AuctionStateId = z.Id; g.AuctionFinishTime = round.FinalEnd * 1000; }
            var score = state.Battles.Values.Where(b => b.Round == round.Round).Sum(b => b.Scores.GetValueOrDefault(guildId));
            g.GuildScore = score;
        }
        return g;
    }

    /// <summary>5013 activity 2000 is the current UI's source of stageType and qualified/owned GVG zones.</summary>
    private Task SyncActivityAsync(GameSession s) => _activities.ReconcileAsync(s);
    internal void QueueActivity(GameSession s)
    {
        var batch = _pendingActivity.Value;
        if (batch is not { Active: true } || !ReferenceEquals(batch.Permit, _loop.CurrentWork))
            throw new InvalidOperationException("Territory activity fanout lacks its command batch.");
        if (s.Role is { } role) batch.Peers[s] = (role.Id, s.Attachment);
    }
    internal async Task FlushActivityAsync()
    {
        var batch = _pendingActivity.Value;
        if (batch is not { Active: true } || !ReferenceEquals(batch.Permit, _loop.CurrentWork)) return;
        _pendingActivity.Value = null;
        batch.Active = false;
        bool Current(GameSession peer)
        {
            var recipient = batch.Peers[peer];
            return peer.Role?.Id == recipient.RoleId && ReferenceEquals(peer.Attachment, recipient.Attachment)
                && peer.Instances.TerritoryWars != null && !RoleRequiresRecovery(recipient.RoleId);
        }
        await RoleFanout.EachAsync(batch.Peers.Keys.Where(Current), async peer =>
        {
            if (!Current(peer)) return;
            try { await _loop.OnSessionAsync(peer, () => SyncActivityAsync(peer)); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
            { _log.LogDebug(e, "Territory activity delivery deferred for disconnected role {Role}", peer.Role?.Id); }
        });
    }

    /// <summary>
    /// territoryWarStage times are epoch seconds: LC_ActivityParser_TerritoryWar.lua:316-337 stores them raw as
    /// lStartTime/lEndTime, and every reader compares them with TimerManager:GetSystemTime(), which is seconds
    /// (Lua_TimerManager.lua:710-732 stores the server's ms * 0.001): LC_TerritoryWarActivityHelper.lua:300-322
    /// (remaining time), UI_Sys_TerritoryWars_BasicsMapInformationWidgetCtrl.lua:207-226 (start &lt;= now &lt; end),
    /// UI_Sys_TerritoryWars_StrongholdAuctionPanelCtrl.lua:1220-1235; LC_TerritoryWarActivityHelper_Test.lua formats
    /// them with os.date and defaults the end to start + 3600. territoryWarData.stage has no client reader and
    /// follows the same unit (inferred).
    /// </summary>
    private PlayerActivityTerritoryWar BuildActivityState(GameSession s)
    {
        var stage = _clock.Current;
        var war = new DBTerritoryWarData
        {
            ZoneData = new(), BattleZoneData = new(),
            Stage = new TerritoryStage { StageType = stage.Type, StartTime = stage.StartTime, EndTime = stage.EndTime }
        };
        foreach (var z in Zones)
        {
            int id = (int)Id(z);
            var owned = new TerritoryZoneInfo();
            if (OwnerOf(id) > 0) owned.GuildId.Add(OwnerOf(id));
            war.ZoneData.ZoneInfo[id] = owned;
            var qualified = new TerritoryZoneInfo();
            qualified.GuildId.AddRange(QualifiedFor(id));
            war.BattleZoneData.ZoneInfo[id] = qualified;
        }
        return new PlayerActivityTerritoryWar
        {
            TerritoryWarData = war, TerritoryWarStage = new TerritoryWarStage
            {
                StageType = (TerritoryWarStageType)stage.Type,
                StartTime = stage.StartTime, EndTime = stage.EndTime
            },
        };
    }

    internal async Task PublishAsync()
    {
        var map = new TerritoryWarsMapDataNotify { Data = MapData() };
        await RoleFanout.EachAsync(_sessions.All().Where(s => s.Role != null && s.Instances.TerritoryWars != null), async s =>
        {
            try
            {
                await Send(s, MapNotify, map);
                await Send(s, GuildNotify, new TerritoryWarsNotifySiegeCampChange { GuildData = GuildData(Own(s)?.Id ?? 0) });
                QueueActivity(s);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
            { _log.LogDebug(e, "Territory map delivery deferred for disconnected role {Role}", s.Role?.Id); }
        });
    }

    private async Task SetCampAsync(GameSession s, PvpSetRoleCampReq req)
    {
        var role = LoadRole(s.Role!.Id);
        long remain = Math.Max(0, (Data.Config.PublicParams.Of(_data).TerritoryAttackClearCD ?? 120) - (_clock.Now - s.Combat.LastCombatMs / 1000));
        int error = (int)req.Type is < 1 or > 3 ? ErrorCodes.Parameter : s.Instances.TerritoryBattle != null ? ErrorCodes.TerritoryCampFixed
            : req.Type == EPvpRoleCampNum.Guild && Own(s) == null ? ErrorCodes.TerritoryCampGuild
            : _clock.Now < role.LastCampChange + (Data.Config.PublicParams.Of(_data).TerritoryChangeCampCD ?? 10) ? ErrorCodes.TerritoryCampCooldown
            : remain > 0 ? ErrorCodes.TerritoryCampCombat : 0;
        if (error == 0) { role.Camp = (int)req.Type; role.LastCampChange = _clock.Now; await SaveRoleAsync(s.Role!.Id, role); s.Instances.TerritoryWars = role; }
        await Send(s, Camp, new PvpSetRoleCampResp { Result = error, Type = (EPvpRoleCampNum)role.Camp, PeaceTimeInterval = remain });
        if (error == 0) foreach (var handler in CampChanged.Handlers) handler(s);
    }

    private Task HistoryAsync(GameSession s, GetTerritoryWarsHistoryStatisticsReq req)
    {
        var history = new TerritoryWarsHistoryStatistics();
        foreach (var (zone, entries) in state.Results.Where(x => req.StateId.Count == 0 || req.StateId.Contains(x.Key)))
        {
            var group = new TerritoryWarsGroupStatistics();
            foreach (var bytes in entries) { var r = DungeonResultInfo.Parser.ParseFrom(bytes); group.StatisticIds[r.StatisticsId] = r.StatisticsTime; }
            history.GroupStatistic[zone] = group;
        }
        return Send(s, History, new GetTerritoryWarsHistoryStatisticsResp { History = history });
    }

    /// <summary>Pending rewards and the paid key commit with inventory, so reconnect cannot duplicate a grant.</summary>
    internal async Task DeliverAsync(GameSession s)
    {
        using var ownerScope = s.Owners is { } owners
            ? await owners.EnterAsync("territory pending delivery", Ownership.ReservationKey.Role(s.Role!.Id)) : null;
        using var held = await CharacterService.Lock(s);
        var current = LoadRole(s.Role!.Id);
        foreach (var key in current.Pending.Keys.ToArray())
        {
            // Exchange sends notifications after committing and can yield to scene cleanup. Reload the
            // durable role before every write so a camp/fatigue update cannot resurrect a paid outbox entry.
            current = LoadRole(s.Role.Id);
            if (!current.Pending.TryGetValue(key, out var goods) || current.Paid.Contains(key)) continue;
            var next = Copy(current);
            next.Pending.Remove(key);
            next.Paid.Add(key);
            if (await _character.ExchangeLockedAsync(s, new ExchangeRequest
            {
                Persist = tx =>
                {
                    tx.RoleBlob(s.Role.Id, "territory_wars", JsonSerializer.SerializeToUtf8Bytes(next));
                    if (goods.Any(g => g.Count > 0 && g.Entry is not (100 or 101)))
                        tx.WithEventEconomy(new EventEconomyMutation(EventEconomy.Catalog(_data),
                            Guid.NewGuid().ToString("N"), s.Account!, s.Role.Id, "event/territory-pending-deliver",
                            $"territory-pending-deliver:{s.Role.Id}:{key}", _loop.NowMs,
                            [], [], [], JsonSerializer.SerializeToUtf8Bytes(new { Role = s.Role.Id, Key = key })));
                },
                BoundGoods = [.. goods.Select(g => (g.Entry, g.Count, g.Bind))],
                AsyncCommit = true,
            }) == null) continue;
            current = next;
        }
        s.Instances.TerritoryWars = LoadRole(s.Role.Id);
    }

    public async Task ReconcileAsync()
    {
        if (_loop.IsWorkerActive && !_loop.IsOnLoop)
        {
            await _loop.InvokeAsync(ReconcileAsync);
            return;
        }
        // The world's pass (stage E1.5): it reserves participants on their loops as a world family and changes their
        // sessions on those loops (ClearFatigueAsync).
        // Under an inherited scope (Realm: GM, maintenance) it borrows that scope, as the guild and team families do.
        if (_loop.Shards is { Current: LoopShards.World } shards && _loop.Owners?.Current is not { RuntimeOnly: false })
        { await shards.RunWorldFamilyAsync(ReconcileCoreAsync); return; }
        await ReconcileCoreAsync();
    }
    private async Task ReconcileCoreAsync()
    {
        using var reservation = await EnterGateAsync("territory/reconciliation", includeParticipants: true);
        using var stagedTerritoryState = StageState();
        try { await ReconcileLockedAsync(); }
        finally { stagedTerritoryState.Dispose(); _gate.Release(); reservation?.Dispose(); }
        await FlushActivityAsync();
        await SettleGlorySeasonsAsync();
    }
    internal async Task ReconcileLockedAsync()
    {
        await ReconcileSeasonAsync();
        if (_seasonCleanupState != null) return;
        await AuctionClockAsync();
        await BattleClockAsync();
        await ReconcileWorldActorsLockedAsync();
        await ApplyBattleResultRulesAsync();
        await QueueClockAsync();
        await ClearFatigueAsync();
        await SiegeClockAsync();
        await PublishSiegeIfChangedAsync();
        if (state.LastStage != _clock.Current.Id)
        {
            state.LastStage = _clock.Current.Id;
            await SaveAsync(state);
            await RoleFanout.EachAsync(_sessions.All().Where(s => s.Role != null && s.Instances.TerritoryWars != null), async s =>
            { await Send(s, StageNotify, StageData()); QueueActivity(s); });
        }
    }
    public void Tick(GameTime time)
    {
        if (_ticking || _reconciledOnce && time.Now - _lastTick < TimeSpan.FromSeconds(1)) return;
        _reconciledOnce = true;
        _lastTick = time.Now; _ticking = true;
        _loop.PostRuntime(async () => { try { await ReconcileAsync(); } finally { _ticking = false; } });
    }
}
