using System.Runtime.CompilerServices;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Spirit Tower: 5065 progress, 32805 info, 32801 private floor entry,
/// 32802 authoritative settlement, 32807 server first passes and 32808 milestone claims. World/Combat own actors
/// and damage; CharacterService owns the real 5009 rewards. No sweep payout or seasonal progress reset is invented.
/// </summary>
public sealed partial class TowerService
{
    public const uint TowerSync = 5065, Start = 32801, End = 32802, SetPets = 32803, Sweep = 32804, Info = 32805;
    public const uint PetDeadState = 32809;
    public const uint FirstPassRange = 32807, ClaimFirstPass = 32808, DungeonInfo = 30401, LeaveDungeon = 30402;
    public const int Function = 89, HallFunction = 5001; // FunctionConfig: Spirit Tower
    /// <summary>LC_DunGeon_Actions.SetCountDown, the floor timer's only writer (<see cref="CountDownAsync"/>).</summary>
    public const string SetCountDown = "SetCountDown";

    private readonly GameData _data;
    private long _nextPetUid = TowerPetUnit.UidBase;
    private readonly RoleStore _roles;
    private readonly AccountStore _accounts;
    private readonly CharacterService _character;
    private readonly FunctionService _functions;
    private readonly SeasonService _seasons;
    private readonly SceneService _scene;
    private readonly WorldData _worldData;
    private readonly World _world;
    private readonly InstanceService _instances;
    private readonly MonsterService _monsters;
    private readonly CombatService _combat;
    private readonly BuffService _buffs;
    private readonly GameLoop _loop;
    private readonly TimeProvider _clock;
    private readonly ILogger<TowerService> _log;
    public TowerService(GameData data, RoleStore roles, AccountStore accounts, CharacterService character, FunctionService functions,
        SeasonService seasons, SceneService scene, WorldData worldData, World world, InstanceService instances, MonsterService monsters,
        CombatService combat, BuffService buffs, GameLoop loop, PetFollowerService followers, TimeProvider clock, ILogger<TowerService> log)
    {
        this._buffs = buffs;
        this._data = data;
        this._roles = roles;
        this._accounts = accounts;
        this._character = character;
        this._functions = functions;
        this._seasons = seasons;
        this._scene = scene;
        this._worldData = worldData;
        this._world = world;
        this._instances = instances;
        this._monsters = monsters;
        this._combat = combat;
        this._loop = loop;
        this._clock = clock;
        this._log = log;
        // Owner-bound pets must leave before InstanceService removes their owner (LC_Unit_Pet.Destroy).
        scene.Leaving.Subscribe(AbandonAsync, order: SceneService.LeaveOrderTowerPets);
        scene.Loaded.Subscribe(followers.RefreshAsync); // suppress the passive projection in tower; restore it on return
        scene.Loaded.Subscribe(LoadedAsync);
        RegisterSuppression();
        combat.Killed.Subscribe(KilledAsync);
        combat.BeforeKilled.Subscribe(BeforeTerminalKillAsync, order: CombatService.BeforeKilledOrderTower);
        combat.PlayerDied.Subscribe(PlayerDiedAsync);
        combat.TowerPetDied.Subscribe(PetDiedAsync);
    }

    public sealed record Spawn(int NpcId, MapPoint Point, int DelayMs);

    /// <summary>Session-only attempt; reconnect abandons it and returns to the saved world position (inferred).</summary>
    public sealed class Attempt
    {
        public required InstanceService.Room Room { get; init; }
        public long InstanceId => Room.Id;
        public required JsonElement Floor { get; init; }
        public required int PlayBook { get; init; }
        public required int SeasonId { get; init; }
        public required IReadOnlyList<Spawn> Spawns { get; init; }
        public int HpRatio { get; init; } = 10000;
        public int DamageRatio { get; init; } = 10000;
        /// <summary>The PowerSuppressConfig buff put on every floor monster and its damage changes (TowerService.PowerSuppress).</summary>
        internal Suppression Suppressed { get; init; }
        public IReadOnlyList<MonsterUnit> Monsters => Room.Monsters;
        public List<TowerPetUnit> Pets { get; } = [];
        public HashSet<int> DeadPetIds { get; } = [];
        public HashSet<long> Killed { get; } = [];
        public bool Loaded { get; set; }
        public bool Settled { get; set; }
        public bool ClearCommitted { get; set; }
        public bool ClearRecord { get; set; }
        public int ClearGoodsCount { get; set; }
        public long ClearNow { get; set; }
        public int ClearDuration { get; set; }
        public GetRewardNotify? ClearReward { get; set; }
        public RewardSettlement? ClearSettlement { get; set; }
        public MonsterUnit? TerminalMonster { get; set; }
        public TimeSpan StartedAt { get; set; }
        public long StartTimeMs { get; set; }
    }

    private bool Open(GameSession s) => s.Role != null && s.Instances.Tower != null && s.Progress != null
        && s.SeasonState is { } state && state.SeasonId == _seasons.SeasonId && state.PlayBookId == _seasons.PlayBook
        && _functions.IsOpen(s, Function) && _functions.IsOpen(s, HallFunction);

    /// <summary>PetFloorConfig is an array. Lookup and sorting use its explicit _iID / _iFloor domains. Built once per
    /// playbook (and per loaded table): achievements read a role's cleared floor on every probe, and filtering and sorting
    /// the table there each time took most of their tick at 500 players (LoadTest S3).</summary>
    private (int PlayBook, object Table, IReadOnlyList<PetFloorConfig> Rows, Dictionary<long, PetFloorConfig> ById)? _floors;

    private IReadOnlyList<PetFloorConfig> Floors() => FloorTable().Rows;

    private (int PlayBook, object Table, IReadOnlyList<PetFloorConfig> Rows, Dictionary<long, PetFloorConfig> ById) FloorTable()
    {
        int playBook = _seasons.PlayBook;
        var table = _data.Table("PetFloorConfig");
        if (_floors is { } cached && cached.PlayBook == playBook && ReferenceEquals(cached.Table, table)) return cached;
        List<PetFloorConfig> rows = [.. PetFloorConfig.All(_data).Where(r => FitsPlayBook(r.MultiverseArray, playBook)).OrderBy(r => r.Floor)];
        var byId = new Dictionary<long, PetFloorConfig>();
        foreach (var row in rows) byId.TryAdd(row.Id, row);
        _floors = (playBook, table, rows, byId);
        return _floors.Value;
    }

    internal static bool FitsPlayBook(long[] books, int playBook) =>
        books.Length == 0 || books is [0] || (books.Length > 1 && books[1] == -1 ? playBook >= books[0] : books.Contains(playBook));

    /// <summary>LC_SeasonHelper.GetMultiverseFitSeason: empty/[0], explicit membership, or [minimum,-1].</summary>
    internal static bool FitsPlayBook(JsonElement row, int playBook)
    {
        if (!row.TryGetProperty("_kMultiverseArray", out var books) || books.ValueKind != JsonValueKind.Array
            || books.GetArrayLength() == 0 || books.GetArrayLength() == 1 && GameData.Number(books[0]) == 0) return true;
        if (books.GetArrayLength() > 1 && GameData.Number(books[1]) == -1) return playBook >= GameData.Number(books[0]);
        return books.EnumerateArray().Any(b => GameData.Number(b) == playBook);
    }

    private PetFloorConfig? Floor(long id) => FloorTable().ById.TryGetValue(id, out var row) ? row : null;
    private int Cleared(GameSession s) => Floor(s.Instances.Tower!.LayerConfID) is { } f ? (int)f.Floor : 0;

    /// <summary>The highest Spirit Tower floor this role has cleared (PetFloorConfig._iFloor of its record), 0 without one.</summary>
    public int HighestClearedFloor(GameSession s) => s.Instances.Tower == null ? 0 : Cleared(s);

    /// <summary>After a committed floor clear is applied to the session (achievement 101014); listeners post their work.</summary>
    public SyncHook<GameSession> FloorCleared { get; } = new("TowerService.FloorCleared");
    /// <summary>After a floor attempt's 32802 result, won or lost (quest targets 101007 / 101010); listeners post.</summary>
    public SyncHook<GameSession, bool> Settled { get; } = new("TowerService.Settled");
    private Task SyncAsync(GameSession s) => CharacterService.SyncAsync(s, TowerSync, s.Instances.Tower!.Clone());
    private async Task SaveAsync(GameSession s, DBClimTower next)
    {
        var bytes = next.ToByteArray();
        if (_roles.BlobUnchanged(s.Role!.Id, "tower", bytes)) { s.Instances.Tower = next; return; } // a login's normalization
        var transaction = _roles.NewTransaction();
        transaction.RoleBlob(s.Role.Id, "tower", bytes);
        await _roles.CommitAsync(transaction, "tower/state", _ => s.Instances.Tower = next);
    }

    /// <summary>
    /// The client compares floor numbers after shifting Unix seconds by its fixed UTC+8 offset and the
    /// PetFloorRefreshTime (05:00) boundary. PetFloorConfig applies the daily reduction to attribute
    /// 1011/per_maxhp and 215/per_dmg. Applying those rates to server actors is (inferred).
    /// </summary>
    internal static int DifficultyRatio(JsonElement floor, int attribute, long challengeMs, DateTimeOffset now)
    {
        if (challengeMs <= 0) return 10000;
        foreach (var tuple in new PetFloorConfig(floor).DynamicDifficulty)
        {
            if (tuple.Length < 3 || tuple[0] != attribute) continue;
            long step = Math.Max(0, tuple[1]);
            long cap = Math.Clamp(tuple[2], 0, 9999);
            // Lua_TimeHelper.GetPassDay floors (seconds + 28800)/86400; caller first subtracts 5 hours.
            long dayNow = (long)Math.Floor((now.ToUnixTimeSeconds() + 3 * 3600) / 86400d);
            long dayThen = (long)Math.Floor((challengeMs / 1000 + 3 * 3600) / 86400d);
            long days = Math.Clamp(dayNow - dayThen, 0, 9999); // future saved timestamps do not strengthen a monster
            return (int)(10000 - Math.Min(days * step, cap));
        }
        return 10000;
    }

    /// <summary>Four numeric party positions are mandatory even with no owned pets (tower DAL §1.1).</summary>
    public async Task LoginAsync(GameSession s)
    {
        using var held = await CharacterService.Lock(s);
        var next = _roles.LoadTower(s.Role!.Id) is { } saved ? DBClimTower.Parser.ParseFrom(saved) : new DBClimTower
        {
            IsNewbeeInit = true, ChallengeTime = _clock.GetUtcNow().ToUnixTimeMilliseconds(), // initialization instant (inferred)
        };
        while (next.PetIds.Count < 4) next.PetIds.Add(0);
        while (next.PetIds.Count > 4) next.PetIds.RemoveAt(4);
        next.IsCanSweep = false; // All exported _iDailyReward values are zero; entitlement is unproven.
        await SaveAsync(s, next);
        await SyncAsync(s);
    }

    public Task InfoAsync(GameSession s)
    {
        var info = new ClimTowerInfoRsp { Result = Open(s) ? 0 : ErrorCodes.FeatureUnavailable };
        if (s.Instances.Tower is { } t)
        {
            info.Layer = Cleared(s);
            info.PetIds.Add(t.PetIds);
            info.CurDay = t.CurDay;
            info.PassedMaxLayerConfID = t.LayerConfID;
            info.LastLayerConfID = t.LastLayerConfID;
            info.DurationTime = Floor(t.LayerConfID) is { } f ? Math.Max(0, (int)f.TimeLimit - t.RemainDuration) : 0;
        }
        return s.SendGameAsync(Info, info);
    }

    /// <summary>32803 is a full four-position replacement, independent of the ordinary 5017 pet plan.
    /// Tower slots use PetFightFieldNum, PublicParam levels and PetSetLimitConfig._iCondition as the battle UI does.
    /// Refusal returns the saved formation, never an uncommitted client echo (inferred policy).</summary>
    public async Task SetPetsAsync(GameSession s, SetClimTowerPetsReq req)
    {
        using var held = await CharacterService.Lock(s);
        // Mid-fight edits would otherwise despawn/recreate an injured actor at full HP. The UI permits
        // formation requests, but a combat-time swap contract is unproven; reject until settlement (inferred).
        int code = s.Instances.TowerAttempt is { Settled: false } ? ErrorCodes.PetOperation
            : FormationCode(s, [.. req.Pets]);
        if (code == 0)
        {
            var next = s.Instances.Tower!.Clone();
            next.PetIds.Clear();
            next.PetIds.Add(req.Pets);
            await SaveAsync(s, next);
        }
        var reply = new SetClimTowerPetsRes { Result = code };
        if (s.Instances.Tower != null) reply.Pets.Add(s.Instances.Tower.PetIds);
        await s.SendGameAsync(SetPets, reply);
        if (code == 0)
        {
            await SyncAsync(s);
        }
    }

    private int FormationCode(GameSession s, IReadOnlyList<int> ids)
    {
        if (!Open(s) || s.Pets == null) return ErrorCodes.FeatureUnavailable;
        if (ids.Count != 4) return ErrorCodes.Parameter;
        if (ids.Where(id => id != 0).Distinct().Count() != ids.Count(id => id != 0))
            return ErrorCodes.PetAlreadyAssigned;
        for (int slot = 0; slot < ids.Count; slot++)
        {
            int id = ids[slot];
            if (id == 0) continue;
            if (PetBaseConfig.Get(_data, id) is not { } pet || NPCConfig.Get(_data, pet.Monster) is not { NPCType: 7 }) return ErrorCodes.PetNoConfig;
            if (!s.Pets.ListPet.ContainsKey(id)) return ErrorCodes.PetNotOwned;
            if (!TowerPetUnit.CanSpawn(_data, s.Pets, id)) return ErrorCodes.PetNoConfig;
            if (!TowerSlotOpen(s, slot + 1)) return ErrorCodes.PetSetupSlot;
        }
        return 0;
    }

    private bool TowerSlotOpen(GameSession s, int slot)
    {
        int[] levels = [33, 33, 45, 50]; // PublicParamConfig.PetFightFieldUnlockLv.
        return slot >= 1 && slot <= levels.Length && s.Progress!.Level >= levels[slot - 1]
            && PetSetLimitConfig.Get(_data, slot) is { } row
            && _functions.ConditionMet(s, row.Condition);
    }

    /// <summary>First two living chosen IDs fight; later positions replace a dead combatant in order (inferred).
    /// The DAL's four saved positions remain unchanged when a substitute enters.</summary>
    private async Task ReconcilePetsAsync(GameSession s, Attempt a)
    {
        if (!Active(s, a) || s.Pets == null || s.Instances.Tower == null) return;
        int capacity = Math.Clamp((int)new PetFloorConfig(a.Floor).PetOnBattle, 0, 4);
        var desired = s.Instances.Tower.PetIds.Where(id => id != 0 && !a.DeadPetIds.Contains(id)
            && s.Pets.ListPet.ContainsKey(id)).Take(capacity).ToArray();
        foreach (var pet in a.Pets.Where(p => !desired.Contains(p.PetId)).ToArray())
        {
            await _world.RemoveUnitAsync(pet);
            a.Pets.Remove(pet);
        }
        foreach (int id in desired)
        {
            if (a.Pets.Any(p => p.PetId == id)) continue;
            int position = Array.IndexOf(desired, id);
            var actor = TowerPetUnit.Create(_data, s.Pets, s, _world, _monsters, _combat,
                Interlocked.Increment(ref _nextPetUid), id, a.InstanceId,
                s.Position.X + (position == 0 ? -2f : 2f), s.Position.Y, s.Position.Z + 1f);
            if (actor == null) continue; // Saved roster may predate the current pet table; validation is at 32803.
            a.Pets.Add(actor);
            await _world.AddUnitAsync(actor);
        }
    }

    private async Task PetDiedAsync(TowerPetUnit pet)
    {
        var s = pet.Owner;
        if (s.Instances.TowerAttempt is not { } a || !Active(s, a) || !a.Pets.Contains(pet)) return;
        a.DeadPetIds.Add(pet.PetId);
        await s.SendGameAsync(PetDeadState, new ClimbTowerSyncPetDeadStateRes
        {
            PetDeadState = { [pet.PetId] = 1 },
        });
        await _world.RemoveUnitAsync(pet);
        a.Pets.Remove(pet);
        await ReconcilePetsAsync(s, a);
    }

    /// <summary>
    /// A configured floor up to highest-clear + 1 may be entered/replayed (inferred accessibility policy). The first
    /// entry follows the shared 70010/30005 pipeline (inferred ordering). A continuation (isInClimTower, after a settled
    /// floor) resets the floor in place with 30124 instead, see <see cref="ResetFloorAsync"/>.
    /// </summary>
    public async Task StartAsync(GameSession s, ClimTowerStartReq req)
    {
        var floor = Floor(req.Layer);
        // The Failed panel's Try Again is a continuation from the lost floor, where the challenger may lie dead.
        bool deadRetry = s.Dead && s.Instances.TowerAttempt is { Settled: true } lost && s.InstanceId == lost.InstanceId;
        int error = !Open(s) ? ErrorCodes.FeatureUnavailable
            : s.SceneLoading ? ErrorCodes.SwitchingScenes
            : s.Dead && !deadRetry || s.InstanceId != 0 && s.Instances.TowerAttempt == null ? ErrorCodes.FeatureUnavailable
            : floor == null ? ErrorCodes.Parameter
            : s.Progress!.Level < floor.Value.LevelLimit ? ErrorCodes.FeatureUnavailable
            : floor.Value.Floor > Cleared(s) + 1 ? ErrorCodes.Parameter
            : req.IsInClimTower != (s.Instances.TowerAttempt != null) || s.Instances.TowerAttempt is { Settled: false } ? ErrorCodes.Parameter : 0;
        // A saved formation can outlive ownership/level changes; entry must apply the same slot rules as 32803.
        if (error == 0) error = FormationCode(s, [.. s.Instances.Tower!.PetIds]);
        long mapId = floor is { } f ? f.MapId : 0;
        var map = error == 0 ? _worldData.Map(mapId) : null;
        var spawns = error == 0 && map != null ? Expand(floor!.Value.Row, map) : null;
        if (error == 0 && (map?.Born == null || spawns == null || spawns.Count == 0)) error = ErrorCodes.SceneMissing;
        // Validate the real payout before permitting a clear; previews are never a fallback grant.
        if (error == 0 && Award(floor!.Value.FirstReward) == null) error = ErrorCodes.FeatureUnavailable;
        // Revive at full HP/SP in place, as the 30402 exit's return recovery would, before the next floor (inferred).
        if (error == 0 && deadRetry)
        {
            if (!_combat.TryClaimRevive(s)) error = ErrorCodes.FeatureUnavailable;
            else
                try { if (_combat.CommitReviveClaim(s)) await _combat.PublishReviveAsync(s, null); }
                finally { _combat.ReleaseReviveClaim(s); }
        }
        await s.SendGameAsync(Start, new ClimTowerStartRes { Result = error });
        if (error != 0) return;

        var room = InPlace(s, mapId) is { } kept ? kept : _instances.Create(mapId, [s]);
        bool nextFloor = floor!.Value.Floor == Cleared(s) + 1;
        long challengeMs = nextFloor ? s.Instances.Tower!.ChallengeTime : 0;
        var now = _clock.GetUtcNow();
        int hpRatio = DifficultyRatio(floor.Value.Row, 1011, challengeMs, now);
        var attempt = new Attempt
        {
            Room = room, Floor = floor.Value.Row, Spawns = spawns!, PlayBook = _seasons.PlayBook, SeasonId = _seasons.SeasonId,
            HpRatio = hpRatio,
            DamageRatio = DifficultyRatio(floor.Value.Row, 215, challengeMs, now),
            Suppressed = Suppress(s, floor.Value.Row, hpRatio),
        };
        if (ReferenceEquals(room, s.Instances.TowerAttempt?.Room)) await ResetFloorAsync(s, attempt, map!.Born!.Value);
        else
        {
            if (!await _instances.EnterAsync(room, s, reason: 4)) return;
            s.Instances.TowerAttempt = attempt;
        }
        _log.LogInformation("{Name} starts tower config {Floor} instance {Instance}", s.Role!.Name, req.Layer, attempt.InstanceId);
    }

    /// <summary>The settled floor's room when the next attempt is on the same map, which it then reuses.</summary>
    private InstanceService.Room? InPlace(GameSession s, long mapId) =>
        s.Instances.TowerAttempt is { Settled: true } previous && s.InstanceId == previous.InstanceId && previous.Room.SceneEntry == mapId
        && s.SceneEntry == mapId && !previous.Room.Closed && ReferenceEquals(_instances.Find(previous.InstanceId), previous.Room)
            ? previous.Room : null;

    /// <summary>
    /// The next floor, a replay or Try Again from inside the tower: 30124 DungeonResetNtf on the same scene, then the
    /// floor starts as at a 30005. The client keeps its scene for it: LC_ClimbTowerHelper sends 32801 with
    /// isInClimTower and marks the current scene (SetPlayCameraFxOnInit, read by LC_DunGeon_ClimbTower at the next
    /// 30401), and LC_Scene_Sync._dungeonResetNtf reloads the scene and raises Scene.ResetDungeon. A 70010 switch would
    /// end auto battle: GameLogic's Unit.SwitchScene handler turns isAutoBattle off.
    /// <para>The reset alone leaves auto battle paused: LC_Actor_AutoAttack._resetScene, for
    /// DungeonConfig._kResetChangeAutoBattle [1, point] (2100001: [1, 27], the 起始点 start point of
    /// sc_pm_pata_001_dg01_sceneeditor), caches that point and calls PauseAutoAttack. Only _refreshAutoPathCache walks
    /// there and resumes it on arrival (m_fFindPathBack = ResumeAutoAttack, bResetAnchor), and it runs on
    /// Unit.LocalPlayerGridChange alone, which a walk across a grid (LC_Movement_AStarAgentNew) or a server move of the
    /// controlled unit (LC_Scene_Sync._syncUnitMoveState, MOVEMENT_CHANGE) raises. So the player is put back on the
    /// born point he entered on, with a same-map teleport after the 30124. The born point as the target is
    /// (inferred); that the client needs a server move here is not.</para>
    /// </summary>
    private async Task ResetFloorAsync(GameSession s, Attempt attempt, MapPoint born)
    {
        s.Instances.TowerAttempt = attempt; // the settled floor's pending spawns and deadline lapse (Active)
        await s.SendGameAsync(DungeonService.Reset, new DungeonResetNtf());
        await _scene.TeleportInMapAsync(s, born);
        await LoadedAsync(s);
    }

    /// <summary>Tuple delay is milliseconds from scene readiness; each occurrence expands all group points (inferred).</summary>
    internal IReadOnlyList<Spawn>? Expand(JsonElement floor, MapWorld map)
    {
        var result = new List<Spawn>();
        var groups = new PetFloorConfig(floor).MonsterGroup;
        if (groups.Length == 0) return null;
        foreach (var tuple in groups)
        {
            if (tuple.Length < 3) return null;
            int group = (int)tuple[0], npc = (int)tuple[1], delay = (int)tuple[2];
            if (delay < 0 || _monsters.Template(npc) == null || !map.DungeonGroups.TryGetValue(group, out var points) || points.Count == 0) return null;
            result.AddRange(points.Select(p => new Spawn(npc, new MapPoint(p.X, p.Y, p.Z, p.Face), delay)));
        }
        return result;
    }

    private bool Active(GameSession s, Attempt a) => ReferenceEquals(s.Instances.TowerAttempt, a) && !a.Settled && !a.Room.Closed
        && a.Loaded && !s.SceneLoading && s.InstanceId == a.InstanceId && s.Role != null;

    private async Task LoadedAsync(GameSession s)
    {
        if (s.Instances.TowerAttempt is not { Loaded: false, Settled: false } a || s.InstanceId != a.InstanceId) return;
        a.Loaded = true;
        a.StartedAt = _loop.Now;
        a.StartTimeMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var floorCfg = new PetFloorConfig(a.Floor);
        int seconds = (int)floorCfg.TimeLimit;
        long endMs = a.StartTimeMs + seconds * 1000L;
        // Start stage 1 / Running at the accepted 30005 (inferred: region22 has no recovered server start action).
        await s.SendGameAsync(DungeonInfo, new DungeonBaseInfoNotify
        {
            DungeonEntry = s.SceneEntry, DungeonId = a.InstanceId, Stage = 1, Level = 1,
            InitData = new DungeonInitData { ClimbTowerInit = new ClimbTowerInit { LayerConfID = floorCfg.Id } },
            ChangeType = (DungeonBaseInfoNotify.Types.eChangeType)2,
            // Actual participant snapshot, not a dummy: LC_DunGeon_VarDefine.lua:236-240 defines 145 as
            // CDungeonPlayerUidList, consumed by LC_DunGeon_Base. Including it at tower startup is (inferred).
            Vars = { new DungeonVar { VarId = 145, Vi64 = { s.Role!.Id } } },
            StageModuleData = new DungeonStageModuleData
            {
                MapState = 1, Stage = 1, MapStateStartTime = a.StartTimeMs, MapStateEndTime = endMs,
                StageStartTime = a.StartTimeMs, StageEndTime = endMs,
                NextStageStartTime = 0, NextStageEndTime = 0,
            },
        });
        await CountDownAsync(s, endMs / 1000); // the stage's end, PetFloorConfig._iTimeLimit after the start
        // 32809 empty map clears the previous floor's client death flags; this does not revive an actor.
        await s.SendGameAsync(PetDeadState, new ClimbTowerSyncPetDeadStateRes());
        await ReconcilePetsAsync(s, a);
        foreach (var spawn in a.Spawns)
        {
            if (spawn.DelayMs == 0) await SpawnAsync(s, a, spawn);
            else _loop.ScheduleLegacy(TimeSpan.FromMilliseconds(spawn.DelayMs), () => SpawnAsync(s, a, spawn));
        }
        _loop.ScheduleLegacy(TimeSpan.FromSeconds(seconds), () => Active(s, a) ? SettleAsync(s, a, false) : Task.CompletedTask);
    }

    /// <summary>
    /// The floor timer: UI_Sys_Dungeon_TopInfo_TimeWidget (created by UI_Sys_ClimbTower_HpWidget) counts down the
    /// asset DungeonCountDownTimeStamp, which only LC_DunGeon_Actions.SetCountDown(seconds) writes (seconds * 1000,
    /// LC_DunGeon_Actions.lua:2060-2072); nothing in the tower's 30401 handling sets it. 0 hides the widget
    /// (_updateCountdown). Sent through 30404 <see cref="DungeonService.InvokeClientFunc"/>.
    /// </summary>
    private Task CountDownAsync(GameSession s, long endSeconds) => s.SendGameAsync(DungeonService.Event,
        DungeonService.InvokeClientFunc(s.SceneEntry, SetCountDown, new EventParams { IntParams = { endSeconds } }));

    private async Task SpawnAsync(GameSession s, Attempt a, Spawn spawn)
    {
        if (!Active(s, a)) return;
        var monster = await _instances.SpawnAsync(a.Room, spawn.NpcId, spawn.Point, a.HpRatio, a.DamageRatio);
        if (monster == null) { await SettleAsync(s, a, false); return; }
        if (!Active(s, a)) return; // A close may finish while the actor's AOI publication awaits a viewer.
        if (a.Suppressed.Buff > 0)
        {
            _suppressed.AddOrUpdate(monster, new StrongBox<Suppression>(a.Suppressed));
            await _buffs.AddPermanentAsync(monster, a.Suppressed.Buff, monster.Uid);
            if (!Active(s, a)) return;
        }
        // Tower opponents engage the challenger at their scheduled spawn (inferred); shared AI/skills execute combat.
        _monsters.Engage(monster, s);
    }

    private Task KilledAsync(GameSession s, MonsterUnit monster)
    {
        if (s.Instances.TowerAttempt is not { } a || !Active(s, a) || monster.InstanceId != a.InstanceId
            || !a.Monsters.Contains(monster) || !a.Killed.Add(monster.Uid)) return Task.CompletedTask;
        if (_loop.Now - a.StartedAt >= TimeSpan.FromSeconds(new PetFloorConfig(a.Floor).TimeLimit)) return SettleAsync(s, a, false);
        return a.Killed.Count == a.Spawns.Count ? SettleAsync(s, a, true) : Task.CompletedTask;
    }

    private Task PlayerDiedAsync(GameSession s) => s.Instances.TowerAttempt is { } a && Active(s, a) ? SettleAsync(s, a, false) : Task.CompletedTask;

    /// <summary>The final floor outcome shares its source receipt with goods, tower state and first-pass record
    /// before the monster's death can be published. Presentation waits for the ordinary killed callback.</summary>
    private Task BeforeTerminalKillAsync(GameSession s, MonsterUnit monster)
    {
        if (s.Instances.TowerAttempt is not { } a || !Active(s, a) || a.ClearCommitted
            || monster.InstanceId != a.InstanceId || !a.Monsters.Contains(monster)
            || a.Killed.Contains(monster.Uid)
            || a.Killed.Count + a.Monsters.Count(m => !a.Killed.Contains(m.Uid)
                && (ReferenceEquals(m, monster) || m.DeathDurable)) != a.Spawns.Count) return Task.CompletedTask;
        var floorCfg = new PetFloorConfig(a.Floor);
        if (_loop.Now - a.StartedAt >= TimeSpan.FromSeconds(floorCfg.TimeLimit)) return Task.CompletedTask;
        if (a.PlayBook != _seasons.PlayBook || a.SeasonId != _seasons.SeasonId) return Task.CompletedTask;
        if (monster.RewardCommit != null) return Task.CompletedTask;
        int floor = (int)floorCfg.Floor, limit = (int)floorCfg.TimeLimit;
        long config = floorCfg.Id, now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        int duration = Math.Clamp((int)(_loop.Now - a.StartedAt).TotalSeconds, 0, limit);
        var previous = s.Instances.Tower!;
        bool record = floor > Cleared(s);
        var goods = !previous.RewardRecord.TryGetValue(config, out bool paid) || !paid
            ? Award(floorCfg.FirstReward)! : [];
        var next = previous.Clone();
        next.RewardRecord[config] = true;
        if (record)
        {
            next.LastLayerConfID = previous.LayerConfID;
            next.LayerConfID = config;
            next.RemainDuration = limit - duration;
            next.CompleteTime = now;
            next.ChallengeTime = now;
        }
        var first = new ClimbTowerFirstPassData
        {
            Layer = floor, HasFirstPass = true,
            PlayerId = s.Role!.Id, PlayerName = s.Role.Name, PassTime = now,
            Job = s.Progress!.Career, Gender = s.Role.Sex
        };
        monster.RewardSource ??= new RewardSourceId(_character.RewardRealmId,
            RewardSourceId.ProcessRun, monster.SpawnGeneration);
        var capturedTower = _accounts.ReadSync<RoleBlobSnapshot>(new RoleBlobSnapshotRead(s.Role.Id, "tower"));
        if (capturedTower.Value == null || !capturedTower.Value.AsSpan().SequenceEqual(previous.ToByteArray()))
            throw new OwnerRevisionConflictException();
        var settlement = monster.RewardSettlement = new RewardSettlement(
            monster.RewardSource.Key, "monster-kill", autoDecompose: true)
        { DeferPresentation = true };
        (long Guid, InvItem Item, int Stack)[] before = [];
        // Capture after ordinary loot is staged under the same owner lock. A new ordinary stack
        // still has GUID 0 here, so its object identity is retained until ApplyGuids publishes it.
        settlement.BeforeAdditionalGoods = () => before = [.. s.Items.Select(item => (item.Guid, item, item.Stack))];
        settlement.AdditionalGoods.AddRange(goods);
        settlement.Enlist = tx =>
        {
            tx.Guard(new RoleBlobGuardPlan(s.Role.Id, "tower", capturedTower));
            tx.RoleBlob(s.Role.Id, "tower", next.ToByteArray());
            tx.Add(new Ro3Emu.Server.Accounts.Persistence.TowerFirstPassWritePlan(floor, first.ToByteArray()));
        };
        settlement.Applied = () =>
        {
            s.Instances.Tower = next;
            foreach (var handler in FloorCleared.Handlers)
                try { handler(s); }
                catch (Exception e) { _log.LogError(e, "Tower clear hook failed for {Role}", s.Role.Id); }
            var reward = new GetRewardNotify { TargetUid = s.Role.Id };
            var byGuid = before.Where(item => item.Guid > 0).ToDictionary(item => item.Guid, item => item.Stack);
            var byReference = new Dictionary<InvItem, int>(ReferenceEqualityComparer.Instance);
            foreach (var item in before) byReference[item.Item] = item.Stack;
            int PreviousStack(InvItem item) => byGuid.TryGetValue(item.Guid, out int old)
                ? old : byReference.GetValueOrDefault(item);
            foreach (var group in goods.GroupBy(g => g.Entry))
            {
                int remaining = group.Sum(g => g.Count);
                foreach (var item in s.Items.Where(item => item.Entry == group.Key &&
                    item.Stack > PreviousStack(item)))
                {
                    if (remaining == 0) break;
                    int count = Math.Min(remaining, item.Stack - PreviousStack(item));
                    var shown = _character.ItemInfoOf(item);
                    shown.Stack = count;
                    reward.Rewards.Add(shown);
                    remaining -= count;
                }
                if (remaining > 0 && ItemConfig.Get(_data, group.Key) is { Type: 1 })
                    reward.Rewards.Add(_character.ItemInfoOf(new InvItem { Entry = group.Key, Stack = remaining }));
            }
            a.ClearCommitted = true;
            a.ClearRecord = record;
            a.ClearGoodsCount = goods.Count;
            a.ClearNow = now;
            a.ClearDuration = duration;
            a.ClearReward = reward;
        };
        a.ClearSettlement = settlement;
        a.TerminalMonster = monster;
        return Task.CompletedTask;
    }

    /// <summary>All scheduled actors dead before the deadline wins; death/timeout loses (inferred clear predicate).</summary>
    private async Task SettleAsync(GameSession s, Attempt a, bool won)
    {
        if (!Active(s, a)) return;
        if (!won && a.TerminalMonster is { } terminal && !a.Killed.Contains(terminal.Uid)
            && terminal.RewardCommit?.IsCompleted == false)
        {
            // The deadline can fire while the final lethal source is being committed. Let that
            // resolution finish before deciding whether the floor timed out.
            _loop.ScheduleLegacy(TimeSpan.FromMilliseconds(50), () => Active(s, a)
                ? SettleAsync(s, a, false) : Task.CompletedTask);
            return;
        }
        if (!won && a.TerminalMonster is { } committedTerminal && a.ClearCommitted
            && !a.Killed.Contains(committedTerminal.Uid))
        {
            // A failed postcommit Apply retires its attachment; never send a timeout loss for
            // an already durable clear if the ordinary killed callback could not run.
            await AbandonAsync(s);
            return;
        }
        won &= a.PlayBook == _seasons.PlayBook && a.SeasonId == _seasons.SeasonId;
        a.Settled = true; // Reserve settlement before any await: duplicate kills/timeouts cannot grant twice.
        s.Attack = null;
        var floorCfg = new PetFloorConfig(a.Floor);
        int floor = (int)floorCfg.Floor, limit = (int)floorCfg.TimeLimit;
        // curTime/completeTime use Unix milliseconds (inferred); challengeTime's millisecond units are client-proven.
        long now = a.ClearCommitted ? a.ClearNow : _clock.GetUtcNow().ToUnixTimeMilliseconds();
        int duration = a.ClearCommitted ? a.ClearDuration : Math.Clamp((int)(_loop.Now - a.StartedAt).TotalSeconds, 0, limit);
        var t = s.Instances.Tower!;
        bool record = won && (a.ClearCommitted ? a.ClearRecord : floor > Cleared(s));
        var reward = a.ClearCommitted ? a.ClearReward! : new GetRewardNotify { TargetUid = s.Role!.Id };
        int result = 0;
        if (won && a.ClearCommitted)
        {
            // The shared kill source owns reward presentation; this handler emits the tower-specific
            // 32802 and 5065 packets after the committed source.
            if (a.ClearGoodsCount > 0)
                try { await _character.ItemsChangedAsync(s, stats: false); }
                catch (Exception e) { _log.LogWarning(e, "Tower item sync failed after commit for {Role}", s.Role!.Id); }
        }
        else if (won)
        {
            // A direct or stale killed callback cannot bypass the pre-death source receipt.
            _log.LogError("Tower final kill lacked a committed floor outcome for role {Role}", s.Role!.Id);
            won = record = false;
            result = ErrorCodes.Unknown;
        }
        await _instances.ClearMonstersAsync(a.Room);
        await RemovePetsAsync(a);
        // The floor's timer stops at its result (inferred). It must not outlive the floor: at the next floor's 30124,
        // LC_Actor_AutoAttack._refreshAutoPathCache (LC_Actor_AutoAttack.lua:1584-1648) drops the walk back to the
        // start point, and auto battle stays paused, while a ClimbTower DungeonCountDownTimeStamp lies in the future;
        // nothing in the client clears it.
        await CountDownAsync(s, 0);
        // Result before 5065 preserves the DAL comparison with the previous floor (inferred order).
        await s.SendGameAsync(End, new ClimTowerEndNotify
        {
            Result = result, Layer = floor, CurTime = now, Duration = duration, RewardNotify = reward,
            ClimTowerResult = won, IsNewRecord = record, PassedMaxLayerConfID = t.LayerConfID,
        });
        if (won)
        {
            await SyncAsync(s);
            // A new cleared floor: quest targets read it (growth-manual 101014 CheckClimbTowerLayer).
            foreach (var handler in _character.StateChanged.Handlers) handler(s);
        }
        _log.LogInformation("{Name} tower floor {Floor}: {Won}, {Duration}s", s.Role!.Name, floor, won, duration);
        if (result == 0)
            foreach (var handler in Settled.Handlers)
                try { handler(s, won); }
                catch (Exception e) { _log.LogError(e, "Tower settlement hook failed for {Role}", s.Role.Id); }
    }

    /// <summary>
    /// Inclusive bounded range of actual catalog floor numbers, including genuine uncleared records. Answered whether or
    /// not the tower is open to the role: the client asks on every scene entry (LC_ClimbTowerRedDotComponent._onEnterScene,
    /// for every player) and pops any non-zero result as a tip (LC_BaseDAL.DecodeError), so a refusal showed "This feature
    /// is unavailable" on map changes before the tower unlocks. The records are the realm's, not the role's (inferred).
    /// </summary>
    public async Task FirstPassRangeAsync(GameSession s, QueryClimbTowerFirstPassRangeReq req)
    {
        var floors = Floors();
        int error = floors.Count == 0 || req.MinLayer < 1 || req.MaxLayer < req.MinLayer || req.MaxLayer > floors[^1].Floor
            ? ErrorCodes.Parameter : 0;
        var response = new QueryClimbTowerFirstPassRangeResp { Result = error };
        if (error == 0)
        {
            var records = await _roles.LoadTowerFirstPassesAsync(req.MinLayer, req.MaxLayer);
            foreach (var f in floors)
            {
                long n = f.Floor;
                if (n < req.MinLayer || n > req.MaxLayer) continue;
                response.Results.Add(records.TryGetValue(n, out var bytes) ? ClimbTowerFirstPassData.Parser.ParseFrom(bytes)
                    : new ClimbTowerFirstPassData { Layer = n, HasFirstPass = false });
            }
            if (response.Results.Count == 0) response.Result = ErrorCodes.Parameter;
        }
        await s.SendGameAsync(FirstPassRange, response);
    }

    /// <summary>
    /// Claim all contiguous recorded boss milestones above the watermark, including other players' wins (inferred
    /// eligibility/batching from the DAL red dot). Stop at a gap so a later first clear is never skipped forever.
    /// </summary>
    public async Task ClaimFirstPassAsync(GameSession s)
    {
        using var held = await CharacterService.Lock(s);
        int error = Open(s) ? 0 : ErrorCodes.FeatureUnavailable;
        long watermark = s.Instances.Tower?.ServerFirstPassClaimedLayer ?? 0;
        long previousWatermark = watermark;
        var goods = new List<(int Entry, int Count)>();
        if (error == 0)
        {
            var records = _roles.LoadTowerFirstPasses(watermark + 1, long.MaxValue);
            foreach (var f in Floors().Where(f => f.Floor > watermark && f.ServerFirstReward > 0))
            {
                long floor = f.Floor;
                if (!records.ContainsKey(floor)) break;
                if (Award(f.ServerFirstReward) is not { } award) { error = ErrorCodes.FeatureUnavailable; break; }
                goods.AddRange(award);
                watermark = floor;
            }
            if (error == 0 && goods.Count == 0) error = ErrorCodes.Parameter;
        }
        if (error == 0)
        {
            var next = s.Instances.Tower!.Clone();
            next.ServerFirstPassClaimedLayer = watermark;
            try
            {
                var economy = _character.EconomyForOwnedExchange(s, "cd13e/tower-milestone",
                    $"tower-milestone/{s.Role!.Id}/{previousWatermark}/{watermark}", [], goods,
                    new { Previous = previousWatermark, Claimed = watermark, Goods = goods.Select(g => new { g.Entry, g.Count }).ToArray() });
                var granted = await _character.ExchangeLockedAsync(s, new ExchangeRequest
                {
                    Goods = goods,
                    Popup = false,
                    Sync = false,
                    Persist = tx => tx.RoleBlob(s.Role.Id, "tower", next.ToByteArray()),
                    Committed = () => s.Instances.Tower = next,
                    Economy = economy,
                });
                if (granted == null) error = ErrorCodes.ItemsShort;
                else
                {
                    await _character.ItemsChangedAsync(s, stats: false);
                    await SyncAsync(s);
                }
            }
            catch (SqliteException e)
            {
                _log.LogError(e, "Tower milestone claim could not be saved for role {Role}", s.Role!.Id);
                error = ErrorCodes.Unknown;
            }
        }
        await s.SendGameAsync(ClaimFirstPass, new ClimbTowerClaimFirstPassRewardRes
        {
            Result = error, ClaimedUpToLayer = s.Instances.Tower?.ServerFirstPassClaimedLayer ?? 0,
        });
    }

    /// <summary>Fixed _kAward only, resolved through the active playbook; no rewards from _kPreview.</summary>
    private List<(int Entry, int Count)>? Award(long group)
    {
        if (group == 0) return [];
        if (MultiverseGroupConfig.Get(_data, group) is not { } mg) return null;
        long id = GameData.Int(mg.Row, $"_iValue_{_seasons.PlayBook}");
        if (id == 0) id = mg.ValueDefault;
        var rows = AwardConfig.Get(_data, id);
        if (rows.Count == 0) return null;
        var result = new List<(int, int)>();
        foreach (var row in rows)
        {
            var entries = row.Award;
            if (entries.Length == 0 && !row.Row.TryGetProperty("_kAward", out _)) return null;
            foreach (var tuple in entries)
            {
                if (tuple.Length < 2) return null;
                int entry = (int)tuple[0], count = (int)tuple[1];
                if (count <= 0 || ItemConfig.Get(_data, entry) == null) return null;
                result.Add((entry, count));
            }
        }
        return result;
    }

    public async Task LeaveAsync(GameSession s)
    {
        var a = s.Instances.TowerAttempt;
        var member = a?.Room.MemberFor(s);
        var role = s.Role;
        bool valid = a != null && member != null && s.Role != null && !s.SceneLoading
            && s.InstanceId == a.InstanceId && s.SceneEntry == a.Room.SceneEntry
            && ReferenceEquals(_instances.Find(a.InstanceId), a.Room);
        await s.SendGameAsync(LeaveDungeon, new LeaveDungeonRsp { Result = valid ? 0 : ErrorCodes.SceneMissing });
        if (!valid || !ReferenceEquals(s.Instances.TowerAttempt, a) || !ReferenceEquals(s.Role, role)
            || s.InstanceId != a!.InstanceId || s.SceneEntry != a.Room.SceneEntry || s.SceneLoading
            || !ReferenceEquals(_instances.Find(a.InstanceId), a.Room) || a.Room.MemberFor(s) != member) return;
        // (inferred) Return recovery is armed before 70010 by the shared instance owner.
        await _instances.LeaveAsync(s, recoverDeadOnReturn: true);
    }

    /// <summary>Exit/disconnect/role switch cancels scheduled waves and clears the private map (inferred abandonment).</summary>
    public async Task AbandonAsync(GameSession s)
    {
        if (s.Instances.TowerAttempt is not { } a) return;
        a.Settled = true;
        s.Instances.TowerAttempt = null;
        s.Attack = null;
        await RemovePetsAsync(a);
        await _instances.AbandonAsync(a.Room, s);
    }

    private async Task RemovePetsAsync(Attempt a)
    {
        foreach (var pet in a.Pets.ToArray()) await _world.RemoveUnitAsync(pet);
        a.Pets.Clear();
    }
}
