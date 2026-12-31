using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>Durable visited maps; transient subscriptions and movement state belong to the selected session.</summary>
public sealed class WorldRoleState
{
    public HashSet<long> VisitedMaps { get; set; } = [];
}

public sealed class WorldSessionState
{
    /// <summary>From the start of a scene load (GameSession.SceneLoading) until its EntitySelf is sent: the client has no
    /// unit for the player yet, so its own attribute changes wait (GameSession.HoldsOwn).</summary>
    public bool SelfPending { get; set; }

    /// <summary>The scene generation whose 30005 may come once more: a reconnect during its handoff can leave the client
    /// loading it twice (ReconnectService, SceneService.SceneLoadedAsync, #812). 0 when none.</summary>
    public long ReloadGeneration { get; set; }

    public WorldRoleState Saved { get; set; } = new();
    public bool MiniMap { get; set; }
    public ulong NameBoardLimit { get; set; }
    public string NameBoardSnapshot { get; set; } = "";
    public string TeamTargetSnapshot { get; set; } = "";
    public bool Flying { get; set; }
    /// <summary>The flight buff a flying mount's take-off granted (its landing id), 0 for any other flight.</summary>
    public int MountFlightBuff { get; set; }
    public long LastFlyMs { get; set; }
    public bool Watching { get; set; }
    public EFightStatus? FightStatus { get; set; }
    public HashSet<long> Hatred { get; } = [];
    public HashSet<long> Monitored { get; } = [];
    public Dictionary<long, CustomData> CustomData { get; } = [];
    public long QueueScene { get; set; }
    public long LastEscapeMs { get; set; }
    public long LastHelpMs { get; set; }
    public long ReviveSource { get; set; }
    public long ReviveExpiresMs { get; set; }
    public long ResurrectionCastId { get; set; }
    public long ReviveHpRate { get; set; } = 10000;
    public long ReviveSpRate { get; set; } = 10000;
    public long TemporaryLeaveUntilMs { get; set; }
    public long TypingWindowStartMs { get; set; }
    public int TypingInWindow { get; set; }
    public DateTime PositionSavedUtc { get; set; }
    /// <summary>Time of the last accepted walk (speed check).</summary>
    public DateTime LastWalkUtc { get; set; }
    /// <summary>WalkReq.dir of the last accepted walk: degrees, 0 = +z, clockwise toward +x.</summary>
    public float WalkDir { get; set; }
    /// <summary>The last accepted walk was a move, not a stop: the client is somewhere along it now.</summary>
    public bool Walking { get; set; }
    /// <summary>Where the last accepted walk report put the player and how fast it said they went (m/s: the speed
    /// attribute times its speed rate, as GameAoiSink sends it on): a walk is carried on from there only
    /// (RaidTrialsService.Where).</summary>
    public float WalkFromX { get; set; }
    public float WalkFromZ { get; set; }
    public float WalkSpeedMps { get; set; }
    /// <summary>EntityBase.teamId on this player's unit: its party (TeamService.SyncUnitTeamAsync), 0 when solo.</summary>
    public long UnitTeamId { get; set; }
    /// <summary>Position before the latest WALK, to tell walks from jumps.</summary>
    public Romsg.Vec3 PreviousPosition { get; set; } = new();
    public bool SceneRecoveryRequired { get; set; }
}

/// <summary>
/// Everyday scene/player contracts (MG_Scene/Entity/Player).
/// Client subscriptions are scoped to WorldScene, including private instances; a reconnect replays
/// authoritative AUTO_SYNC snapshots rather than acknowledging a request without its requested data.
/// </summary>
public sealed partial class WorldCoreService : IGameTicker
{
    public const uint VisitedMaps = 1016;
    public const uint PlayerDetail = 30013, SceneQueue = 30014, QueueCancel = 30015, ServerInfo = 30130;
    public const uint ReliveAccept = 31009, ReliveAccepted = 31010, ReliveHelp = 31011, ReliveInvitation = 31012, ReliveItem = 31019;
    public const uint LifeStatus = 31024, AoiInfo = 31036, AoiUnview = 31038, MiniMap = 31042, NameBoards = 31045, QueryNpc = 31047;
    public const uint FightStatus = 31050, Hatred = 31051, MonsterLocked = 31052, WatchState = 31055;
    public const uint CustomChange = 31018, CustomAll = 31071, MonitorCustom = 31072, MonitorSync = 31073;
    public const uint TempLeave = 31077, ForceLeave = 31078, RecoverLeave = 31080, FlySwitch = 31083, FlyMove = 31084;
    public const uint FreeFall = 31087, FixLand = 31088, TeleportObject = 31089, PerformanceWatch = 31090, StuckEscape = 31136;
    public const uint TeamTargets = 30111;

    private readonly World _world;
    private readonly WorldData _worldData;
    private readonly GameData _data;
    private readonly RoleStore _roles;
    private readonly SessionRegistry _sessions;
    private readonly SceneService _scene;
    private readonly CharacterService _character;
    private readonly CombatService _combat;
    private readonly BuffService _buffs;
    private readonly TeamService _teams;
    private readonly DungeonService _dungeons;
    private readonly DailyActivityService _daily;
    private readonly SeasonRefineService _seasonRefine;
    private readonly FirstHeartService _firstHeart;
    private readonly PersonalService _personal;
    private readonly TimeProvider _clock;
    private readonly GameLoop _loop;
    private readonly PublicLineManager _lines;
    private bool _ticking;
    private long _nextSnapshotMs;
    private readonly ulong _serverOpenSeconds;

    public WorldCoreService(World world, WorldData worldData, GameData data, RoleStore roles, SessionRegistry sessions,
        SceneService scene, CharacterService character, CombatService combat, BuffService buffs, TeamService teams,
        GameLoop loop, TimeProvider clock, DungeonService dungeons, SeasonService seasons,
        DailyActivityService daily, SeasonRefineService seasonRefine, FirstHeartService firstHeart, PersonalService personal, PublicLineManager lines)
    {
        this._world = world; this._worldData = worldData; this._data = data; this._roles = roles; this._sessions = sessions;
        this._scene = scene; this._character = character; this._combat = combat; this._buffs = buffs; this._teams = teams; this._clock = clock;
        this._loop = loop;
        _sceneVariables = new(loop, () => []);
        this._lines = lines;
        this._dungeons = dungeons;
        this._daily = daily;
        this._seasonRefine = seasonRefine;
        this._firstHeart = firstHeart;
        this._personal = personal;
        _serverOpenSeconds = (ulong)seasons.StartTime;
        scene.AddOwnedAfterLoaded(LoadedAsync);
        scene.Leaving.Subscribe(LeavingAsync);
        combat.ReviveOffer = OfferReviveAsync;
        combat.ReviveCheck = dungeons.ExternalReviveError;
        dungeons.SetCustomData = SetCustomAsync;
        combat.ReviveItemSkill = ReviveItemSkillAsync;
        combat.MountFlightSwitch = MountFlightSwitchAsync;
        character.WingJump = WingJumpAsync;
        character.RegisterItemAction(TaskJumpMapAction, UseQuestWingAsync);
        scene.QueuePublicAdmission = QueueAdmissionAsync;
        scene.PreferredLine = PreferredLine;
    }

    internal void WireWorldHooks(MonsterService monsters, ChatService chat, MountService mounts)
    {
        monsters.TargetChanged.Subscribe(TargetChangedAsync);
        mounts.LandFlyingRider = ForceLandAsync;
        _lines.HasPendingWork.Subscribe(monsters.HasPendingWork);
        _lines.HasPendingWork.Subscribe(_combat.HasPendingMapWork);
        _lines.Retiring.Subscribe(monsters.RetireRuntimeAsync);
        // A map's chat and scene variables go when the map closes (a retired line, a closed private room), never earlier:
        // a lookup by the map after it closed would place it on a loop again, and a room another member is still
        // loading into keeps its variables.
        _world.MapRemoved.Subscribe(chat.ForgetMap);
        _world.MapRemoved.Subscribe(scene => { foreach (var scenes in _sceneVariables.All) scenes.Remove(scene); });
    }

    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();
    private GameSession? Player(long uid) => _sessions.ByRole(uid);
    private int PreferredLine(GameSession s, long map)
    {
        if (s.Role == null) return 0;
        long leader = _teams.TeamOf(s.Role.Id).Leader;
        var target = leader != 0 && leader != s.Role.Id ? Player(leader) : null;
        return target is { InstanceId: 0, SceneLoading: false } && target.SceneEntry == map ? target.LineNumber : 0;
    }
    private static bool Ready(GameSession s) => s.Role != null && s.Progress != null && !s.SceneLoading;

    /// <summary>1016/30130: visits are durable; LC_DAL_ServerInfo divides the two Unix-second clocks by 86400.</summary>
    public async Task LoginAsync(GameSession s)
    {
        s.WorldState = new WorldSessionState
        {
            SelfPending = s.SceneLoading, // the login's scene load started before this state
            Saved = _roles.LoadWorldState(s.Role!.Id) is { } saved
                ? JsonSerializer.Deserialize<WorldRoleState>(saved) ?? new() : new(),
        };
        await s.SendGameAsync(ServerInfo, new ServerBasicInfo
        {
            ServerOpenTime = _serverOpenSeconds, ServerLogicTime = (ulong)(Now / 1000),
        });
        if (s.WorldState.Saved.VisitedMaps.Count > 0) await VisitsAsync(s);
        // Datasets this server has no content for, sent in their empty form so each asset category is materialized
        // (inferred): 5060 DBWizardInfo forbiddenItems is an operator item freeze (LC_DAL_Knapsack reads it nil-safe), 5052
        // DBQuestionnaireData holds operator surveys (no client table). 5043 DBBarRoomInfo follows from TavernService.
        await CharacterService.SyncAsync(s, WizardSync, new DBWizardInfo());
        await CharacterService.SyncAsync(s, QuestionnaireSync, new DBQuestionnaireData());
    }

    private const uint QuestionnaireSync = 5052, WizardSync = 5060;

    private Task VisitsAsync(GameSession s) => s.SendGameAsync(VisitedMaps,
        new SyncRoleVisitMapInfoNtf { Mapid = { s.WorldState.Saved.VisitedMaps.Order() } });

    // PBEnumDefine.PBAsset_Type and LC_AssetInit.AssetTypeToDAL use category ids, not AUTO_SYNC message ids.
    private static readonly Dictionary<long, uint[]> AssetDatasets = new()
    {
        [0] = [5021], [1] = [5066], [3] = [5056], [4] = [5012], [5] = [5025], [6] = [5009], [7] = [5026], [8] = [5007], [9] = [5047],
        [10] = [5031], [11] = [5035], [12] = [5059], [14] = [5061], [15] = [5019], [17] = [5065], [18] = [5004],
        [19] = [5009, 5026, 5057], [20] = [5040], [21] = [5017], [22] = [5011], [23] = [5027], [26] = [5034], [27] = [5058],
        [30] = [5060], [31] = [5067], [35] = [5024], [36] = [5032], [37] = [5057], [38] = [5005], [39] = [5062],
        [40] = [5016], [41] = [5043], [43] = [5006, 5041], [44] = [5003], [46] = [5008], [47] = [5022], [48] = [5013],
        [51] = [5015], [52] = [5033], [54] = [5023], [55] = [5018], [56] = [5020], [57] = [5064], [58] = [5063],
        [59] = [5010], [60] = [5001], [63] = [5002], [64] = [5038], [65] = [5039], [66] = [5042], [68] = [5044],
        [69] = [5045], [71] = [5046], [72] = [5049], [73] = [5050], [75] = [5052], [76] = [5053], [78] = [5055],
        [79] = [5068], [81] = [5069], [82] = [5070], [84] = [5071],
    };

    /// <summary>1023: an empty category list means reconnect/all; replay materialized datasets before marking assets ready.</summary>
    public async Task AssetsAsync(GameSession s, PlayerAssetReq req)
    {
        var response = new PlayerAssetResp();
        var requested = req.AssetType.Count == 0 ? AssetDatasets.Keys.ToArray() : [.. req.AssetType.Distinct()];
        var emitted = new HashSet<uint>();
        foreach (long type in requested)
        {
            if (!AssetDatasets.TryGetValue(type, out var ids)) continue;
            bool present = false;
            foreach (uint id in ids)
            {
                if (!s.Synced.TryGetValue(id, out var snapshot)) continue;
                present = true;
                if (!emitted.Add(id)) continue;
                if (id == DailyActivityService.StageSync) { await _daily.ReplayClaimsAsync(s); continue; }
                if (id == SeasonRefineService.SeasonRefineSync) { await _seasonRefine.ReplayAsync(s); continue; }
                if (id == FirstHeartService.Sync) { await _firstHeart.ReplayAsync(s); continue; }
                if (id == PersonalService.Sync) { await _personal.ReplayAsync(s); continue; }
                s.Synced.Remove(id); // Force the existing AUTO_SYNC encoder's full-state path.
                await CharacterService.SyncAsync(s, id, snapshot);
            }
            if (present) response.AssetType.Add(type);
        }
        await s.SendGameAsync(MsgId.PlayerAsset, response);
    }

    private async Task LoadedAsync(GameSession s)
    {
        var handoff = s.Handoff;
        long generation = s.SceneGeneration;
        bool CurrentScene() => s.Handoff == handoff && s.SceneGeneration == generation && !s.SceneLoading;
        using var held = await CharacterService.Lock(s);
        if (!CurrentScene()) return;
        if (!s.WorldState.Saved.VisitedMaps.Contains(s.SceneEntry))
        {
            var next = new WorldRoleState { VisitedMaps = [.. s.WorldState.Saved.VisitedMaps] };
            next.VisitedMaps.Add(s.SceneEntry);
            var transaction = _roles.NewTransaction();
            transaction.RoleBlob(s.Role!.Id, "world_state", JsonSerializer.SerializeToUtf8Bytes(next));
            await _roles.CommitAsync(transaction, "world/visited-map", _ => s.WorldState.Saved = next);
            if (!CurrentScene()) return;
            await VisitsAsync(s);
        }
        if (!CurrentScene()) return;
        // A session without a client (an in-process bot) gets no snapshot built.
        if (s.ReceivesMessages) await SendAoiTotalAsync(s);
        if (!CurrentScene()) return;
        await SyncFightAsync(s, true);
        if (!CurrentScene()) return;
        await BoardsAsync(s);
        if (!CurrentScene()) return;
        await SceneVariablesAsync(s);
        if (!CurrentScene()) return;
        if (s.WorldState.CustomData.Count > 0) await s.SendGameAsync(CustomAll, new CustomDataChange
        { EntityId = s.Role!.Id, CustomDatas = { s.WorldState.CustomData.Values } });
    }

    private async Task SendAoiTotalAsync(GameSession s)
    {
        // LC_Scene_Sync._syncAOIInfos indexes #aoi_data; keep at least self in a full snapshot.
        var info = new AoIInfoTotal { AoITickMs = 50, TickNowMs = (ulong)Now };
        info.AoiData.Add(new AoIInfoSingle { EntityUuid = (ulong)s.Role!.Id });
        info.EntityTypes[(ulong)s.Role.Id] = 3;
        foreach (var other in _world.Viewers(s))
        {
            info.AoiData.Add(new AoIInfoSingle { EntityUuid = (ulong)other.Role!.Id });
            info.EntityTypes[(ulong)other.Role.Id] = 3;
        }
        foreach (var unit in s.VisibleUnits)
        {
            info.AoiData.Add(new AoIInfoSingle { EntityUuid = (ulong)unit.Uid });
            info.EntityTypes[(ulong)unit.Uid] = unit.Entity().EntityType;
        }
        await s.SendGameAsync(AoiInfo, info);
    }

    public async Task LeavingAsync(GameSession s)
    {
        _admissions.Remove(s);
        var state = s.WorldState;
        state.ResurrectionCastId = 0;
        if (state.Hatred.Count > 0)
        {
            await s.SendGameAsync(Hatred, new PlayerBeHatredNotify { RemoveEnemyList = { state.Hatred } });
            foreach (var id in state.Hatred) await s.SendGameAsync(MonsterLocked, new PlayerBeMonsterLockedNotify { RemoveEnemy = id });
        }
        state.Hatred.Clear(); state.Monitored.Clear(); state.MiniMap = false; state.Flying = false;
        await EndMountFlightAsync(s);
        state.Watching = false; state.ReviveSource = 0; state.ReviveExpiresMs = 0;
        state.NameBoardSnapshot = ""; state.QueueScene = 0; state.TemporaryLeaveUntilMs = 0;
        state.FightStatus = null;
    }

    /// <summary>30013: return only characters in this exact public/private scene; the requested flags are echoed.</summary>
    public async Task DetailAsync(GameSession s, GetPlayerInSceneDetailReq req)
    {
        var response = new GetPlayerInSceneDetailResp
        {
            BGetGuildOfficals = req.BGetGuildOfficals, BGetName = req.BGetName, BGetGuildFull = req.BGetGuildFull,
        };
        foreach (var id in req.Ids.Distinct().Take(256))
            if (Player((long)id) is { Role: { } role } p && p.WorldScene == s.WorldScene && !p.SceneLoading)
                response.Data.Add(new PlayerDetailInScene
                {
                    Uid = role.Id, Name = req.BGetName ? role.Name : "", GuildId = p.Guild?.GuildId ?? 0,
                    Official = req.BGetGuildOfficals || req.BGetGuildFull ? p.Guild?.Official ?? 0 : 0,
                    HonorOfficial = req.BGetGuildOfficals || req.BGetGuildFull ? p.Guild?.HonorOfficial ?? 0 : 0,
                    GuildName = req.BGetGuildFull ? p.Guild?.GuildName ?? "" : "",
                    Icon = req.BGetGuildFull ? p.Guild?.GuildIcon?.Clone() : null,
                });
        await s.SendGameAsync(PlayerDetail, response);
    }

    /// <summary>31043/31042: LC_DAL_MapLine subscribes only while the map is open.</summary>
    public async Task MiniMapAsync(GameSession s, MiniMapStatus req)
    {
        s.WorldState.MiniMap = req.IsOpen;
        if (req.IsOpen && Ready(s)) await MiniMapSnapshotAsync(s);
    }

    private async Task MiniMapSnapshotAsync(GameSession s)
    {
        var response = new MiniMapMsg();
        foreach (var p in _world.PlayersIn(s.WorldScene).Where(Ready))
            response.MiniInfo.Add(new MiniMapInfo { Uid = (ulong)p.Role!.Id, Pos = p.Position.Clone(), Camp = 1, Hp = (ulong)Math.Max(0, _character.Stats(p)[2000]) });
        foreach (var m in s.VisibleUnits.OfType<MonsterUnit>().Where(m => !m.Dead))
            response.MiniInfo.Add(new MiniMapInfo
            { Uid = (ulong)m.Uid, Pos = m.Pos, Camp = (ulong)(m.CampOverride ?? m.Template.Camp), NpcConfigId = (ulong)m.Template.NpcId, Hp = (ulong)Math.Max(0, m.Hp) });
        await s.SendGameAsync(MiniMap, response);
    }

    public async Task ViewAsync(GameSession s, ulong nameBoardLimit)
    {
        s.WorldState.NameBoardLimit = Math.Min(nameBoardLimit, 1000);
        s.WorldState.NameBoardSnapshot = "";
        if (Ready(s)) await BoardsAsync(s);
    }

    /// <param name="boards">One entry per player for this snapshot, shared by every viewer: a row needs the subject's
    /// stat sheet, and building it per viewer made the 1 s snapshot O(viewers x players) stat sheets per map.</param>
    private async Task BoardsAsync(GameSession s, Dictionary<GameSession, EntityNameBoard>? boards = null)
    {
        EntityNameBoard Board(GameSession p)
        {
            if (boards == null) return NameBoard(p);
            if (!boards.TryGetValue(p, out var board)) boards[p] = board = NameBoard(p);
            return board;
        }
        var response = new NameBoardListNotify();
        foreach (var p in _world.PlayersIn(s.WorldScene).Where(p => p != s && Ready(p) && !s.Visible.Contains(p))
                     .OrderBy(p => Distance(s.Position, p.Position)).Take((int)s.WorldState.NameBoardLimit))
            response.Datas.Add(Board(p));
        // (inferred compatibility) pb.no_decode_default_array makes an empty datas field nil, but the
        // consumer does #datas. After ENTITYSELF, a real self row is skipped by HasUnitOrCached and
        // RemoveOldUnits({self}) removes every old simple unit (LC_SimpleUnit_Manager:55-112,509-570,735-771).
        if (response.Datas.Count == 0) response.Datas.Add(Board(s));
        string signature = Convert.ToBase64String(response.ToByteArray());
        if (signature == s.WorldState.NameBoardSnapshot) return;
        await s.SendGameAsync(NameBoards, response);
        s.WorldState.NameBoardSnapshot = signature;
    }

    private EntityNameBoard NameBoard(GameSession p)
    {
        // Max HP from the property list CharacterService.Refresh/SetHpSpAsync keep current, current HP from the
        // authoritative session value (unset = full), as the stat sheet does; a full sheet per board was 0.75 ms
        // per player per second (113 ms per snapshot at 150 players in one map).
        long maxHp = 0;
        foreach (var (id, value, _) in p.EntityProperties) if (id == 101) { maxHp = value; break; }
        if (maxHp <= 0) maxHp = _character.Stats(p)[101]; // properties not built yet
        long hp = Math.Clamp(p.CurrentHp ?? maxHp, 0, maxHp);
        return new EntityNameBoard
        {
            Uid = (ulong)p.Role!.Id, CampId = 1, Lv = (ulong)p.Progress!.Level,
            GuildId = (ulong)(p.Guild?.GuildId ?? 0), HpMax = (ulong)Math.Max(0, maxHp), CurHp = (ulong)Math.Max(0, hp),
            // (inferred) Lua uses integer world cells (+0.5 for X/Z), not centimetres; preserve signed integer bits.
            PosX = unchecked((ulong)(long)MathF.Floor(p.Position.X)), PosY = unchecked((ulong)(long)MathF.Floor(p.Position.Y)),
            PosZ = unchecked((ulong)(long)MathF.Floor(p.Position.Z)),
        };
    }

    /// <summary>31047: intersect candidate scene-editor point ids with live NPCs, never echo nonexistent spawns.</summary>
    public Task QueryNpcAsync(GameSession s, QueryCurrentNpcReq req)
    {
        var response = new QueryCurrentNpcResp();
        var map = _worldData.Map(s.SceneEntry);
        foreach (var point in req.PointIDs.Distinct().Take(256))
            if (map?.Npcs.Any(n => n.NpcId == req.NpcConfigID && (GameData.Int(n.Entry, "Id") == point || GameData.Int(n.Entry, "AreaID") == point)) == true
                || _world.AllUnits().OfType<MonsterUnit>().Any(m => m.WorldScene == s.WorldScene && !m.Dead && m.Home.Id == point && m.Template.NpcId == req.NpcConfigID))
                response.PointIDs.Add(point);
        return s.SendGameAsync(QueryNpc, response);
    }

    /// <summary>31038 is an unview request, not authorization to remove another player's authoritative entity.</summary>
    public Task UnviewAsync(GameSession s, SyncAoIUnviewReq req)
    {
        var response = new AoIViewChangeData();
        var visible = s.Visible.Where(p => p.Role != null).Select(p => p.Role!.Id).Concat(s.VisibleUnits.Select(u => u.Uid)).ToHashSet();
        foreach (long id in req.Uuids.Distinct().Take(256))
            if (id != s.Role!.Id && !visible.Contains(id)) response.LeaveAoi.Add((ulong)id);
        return s.SendGameAsync(AoiUnview, response);
    }

    private async Task TargetChangedAsync(MonsterUnit monster, GameSession? before, GameSession? after)
    {
        if (before?.Role != null && before.WorldState.Hatred.Remove(monster.Uid))
        {
            await before.SendGameAsync(Hatred, new PlayerBeHatredNotify { RemoveEnemyList = { monster.Uid } });
            await before.SendGameAsync(MonsterLocked, new PlayerBeMonsterLockedNotify { RemoveEnemy = monster.Uid });
        }
        if (after?.Role != null && after.WorldScene == monster.WorldScene && after.WorldState.Hatred.Add(monster.Uid))
        {
            await after.SendGameAsync(Hatred, new PlayerBeHatredNotify { AddEnemyList = { monster.Uid } });
            await after.SendGameAsync(MonsterLocked, new PlayerBeMonsterLockedNotify { AddEnemy = monster.Uid });
        }
    }

    /// <summary>The tick's fight sync on the session's loop: the world's loop picked it, and with Loops:Threads the
    /// session can log out or start a scene change before its loop takes the hop, so it is checked again there.</summary>
    internal Task SyncFightIfReadyAsync(GameSession s) => Ready(s) ? SyncFightAsync(s) : Task.CompletedTask;

    private static EFightStatus CurrentFightStatus(GameSession s) =>
        s.Dead ? EFightStatus.Dead : (s.StatusBits & (1L << 15)) != 0 ? EFightStatus.Fight : EFightStatus.Idle;

    private async Task SyncFightAsync(GameSession s, bool initial = false)
    {
        var status = CurrentFightStatus(s);
        if (!initial && s.WorldState.FightStatus == status) return;
        var previous = s.WorldState.FightStatus;
        await ToSelfAndViewersAsync(s, FightStatus, new PlayerFightStatusNotify { PlayerId = s.Role!.Id, Status = status });
        if (initial || (previous == EFightStatus.Dead) != s.Dead)
            await ToSelfAndViewersAsync(s, LifeStatus, new PlayerLifeStatusNotify { EntityId = s.Role.Id, PlayerLifeStatus = (EPlayerLifeStatus)(s.Dead ? 1 : 0) });
        s.WorldState.FightStatus = status;
    }

    public async Task WatchAsync(GameSession s, ScenePerformaceWatchReq req)
    {
        if (!Ready(s) || s.Dead) { await ErrorAsync(s, PerformanceWatch, ErrorCodes.SwitchingScenes); return; }
        s.WorldState.Watching = req.StartWatch;
        await ToSelfAndViewersAsync(s, WatchState, new EntityWatchStateNotify { Uuid = (ulong)s.Role!.Id, WatchState = (WatchState)(req.StartWatch ? 1 : 0) });
    }

    public async Task MonitorAsync(GameSession s, MonitorCustomDataReq req)
    {
        // Every snapshot is taken before the first send: an entity may leave the scene while a send is awaited.
        var snapshots = req.EntityIds.Count <= 256 ? MonitorSnapshots(s, req.EntityIds) : null;
        if (snapshots != null)
        {
            s.WorldState.Monitored.Clear(); s.WorldState.Monitored.UnionWith(req.EntityIds);
            foreach (var snapshot in snapshots) await s.SendGameAsync(MonitorSync, snapshot);
        }
        await s.SendGameAsync(MonitorCustom, new MonitorCustomDataResp { Result = snapshots != null ? 0 : ErrorCodes.Parameter });
    }

    /// <summary>The current custom data of each requested entity, or null when one is not in view.</summary>
    private List<CustomDataChange>? MonitorSnapshots(GameSession s, IEnumerable<long> ids)
    {
        List<CustomDataChange> snapshots = [];
        foreach (long id in ids.Distinct())
        {
            if (Entity(s, id) is not { } entity) return null;
            var snapshot = new CustomDataChange { EntityId = id };
            snapshot.CustomDatas.Add(entity.CustomDatas);
            if (snapshot.CustomDatas.Count > 0) snapshots.Add(snapshot);
        }
        return snapshots;
    }

    private EntityBase? Entity(GameSession viewer, long id)
    {
        if (Player(id) is { } p && Ready(p) && p.WorldScene == viewer.WorldScene && (p == viewer || viewer.Visible.Contains(p))) return RoleSessionService.PlayerEntity(p);
        if (viewer.VisibleUnits.FirstOrDefault(u => u.Uid == id && u.WorldScene == viewer.WorldScene) is { } unit) return unit.Entity();
        return _worldData.Npc(id) is { } npc && npc.SceneEntry == viewer.SceneEntry ? SceneService.NpcEntity(npc) : null;
    }

    public async Task EscapeAsync(GameSession s, StuckEscapeReq req)
    {
        int error = !Ready(s) ? ErrorCodes.SwitchingScenes : s.Dead ? ErrorCodes.UseWhileDead
            : _data.Row("MapConfig", s.SceneEntry) is not { } row || GameData.Int(row, "_StuckEscape") == 0 ? ErrorCodes.Parameter
            : Now - s.WorldState.LastEscapeMs < 10_000 ? ErrorCodes.Cooldown : 0;
        var at = _worldData.Map(s.SceneEntry)?.Born;
        if (at == null) error = ErrorCodes.SceneMissing;
        if (error == 0) s.WorldState.LastEscapeMs = Now; // (inferred) 10-second repeat guard; MapConfig controls availability.
        long generation = s.SceneGeneration;
        await s.SendGameAsync(StuckEscape, new StuckEscapeRsp { Result = error });
        // The born point is the map's the request came from: a scene change while the reply was sent cancels the move.
        if (error != 0 || s.SceneGeneration != generation || !Ready(s) || s.Dead) return;
        await _scene.TeleportInMapAsync(s, at!.Value);
    }

    public async Task RecoverAsync(GameSession s)
    {
        if (s.WorldState.TemporaryLeaveUntilMs <= Now) { await ErrorAsync(s, RecoverLeave, ErrorCodes.Parameter); return; }
        s.WorldState.TemporaryLeaveUntilMs = 0;
        await s.SendGameAsync(TempLeave, new TempLeaveNtf { CountdownSeconds = 0 });
    }

    public void Tick(GameTime time)
    {
        if (_ticking) return;
        _ticking = true;
        // Queue admissions can await a scene callback while another player cancels/replaces an admission.
        // Durable leaving hooks acquire their own owner scopes before their existing gates.
        _loop.PostRuntime(async () => { try { await TickAsync(); } finally { _ticking = false; } });
    }

    private Func<GameSession, Task>? _syncFight;

    // Tick is single-flight. Inspect each lane in one message, in turn, so only that
    // lane reads its combat state. A moved session always goes through normal forwarding.
    private List<GameSession>[]? _fightByLane;
    private readonly HashSet<GameSession> _fightChanges = [];

    private Task FindFightChanges(LoopShards shards, List<GameSession> candidates)
    {
        int lane = shards.Current;
        foreach (var s in candidates)
            if (shards.ShardOf(s) != lane || Ready(s) && s.WorldState.FightStatus != CurrentFightStatus(s))
                _fightChanges.Add(s);
        return Task.CompletedTask;
    }

    private async Task SyncFightChangesAsync(LoopShards shards, Func<GameSession, Task> sync)
    {
        var sessions = _sessions.All();
        var groups = _fightByLane ??= [.. Enumerable.Range(0, shards.MapLoops + 1).Select(_ => new List<GameSession>())];
        try
        {
            foreach (var s in sessions)
                if (Ready(s)) groups[shards.ShardOf(s)].Add(s);
            for (int lane = 0; lane < groups.Length; lane++)
            {
                var candidates = groups[lane];
                if (candidates.Count != 0) await shards.RunAsync(lane, () => FindFightChanges(shards, candidates));
            }
            // Preserve session order and recheck readiness, ownership and status on the
            // owning lane at delivery. No candidate state is used to construct a packet.
            if (_fightChanges.Count != 0)
                foreach (var s in sessions)
                    if (_fightChanges.Contains(s)) await _loop.OnSessionAsync(s, sync);
        }
        finally
        {
            foreach (var group in groups) group.Clear();
            _fightChanges.Clear();
        }
    }

    private async Task TickAsync()
    {
        _syncFight ??= SyncFightIfReadyAsync;
        if (_loop.Threaded && _loop.Shards is { } shards) await SyncFightChangesAsync(shards, _syncFight);
        else foreach (var s in _sessions.All().Where(Ready)) await _loop.OnSessionAsync(s, _syncFight);
        if (Now < _nextSnapshotMs) return;
        _nextSnapshotMs = Now + 1000;
        foreach (var s in _sessions.All()) _scene.ExpireLineLoad(s);
        await _lines.RetireEmptyAsync();
        var boards = new Dictionary<GameSession, EntityNameBoard>();
        var views = new List<TargetView>();
        foreach (var s in _sessions.All().Where(Ready))
            await _loop.OnSessionAsync(s, () =>
            {
                if (!Ready(s) || s.Role is not { } role) return Task.CompletedTask;
                views.Add(new TargetView(s, role.Id, _teams.TeamOf(role.Id).TeamId, s.WorldScene, [.. s.WorldState.Hatred],
                    s.Combat.LockTarget, s.WorldState.TeamTargetSnapshot));
                return SnapshotAsync(s, boards);
            });
        await AdmitQueuedAsync();
        await SendTeamTargetsAsync(views);
    }

    /// <summary>What the team-target step needs of a ready session, read on its own loop (with Loops:Threads the world's
    /// loop reads no session's role, hatred or lock target itself).</summary>
    private sealed record TargetView(GameSession Session, long Role, long Team, long Scene, long[] Hatred, long LockTarget, string Sent);

    /// <summary>Team targets and enemies: each party's union per scene (the leader's lock when in it), sent on change;
    /// a session that left its party gets the empty list once. The last sent one is written on the session's loop.</summary>
    private async Task SendTeamTargetsAsync(List<TargetView> views)
    {
        foreach (var v in views.Where(v => v.Team == 0 && v.Sent.Length > 0))
            await SendTargetsAsync(v.Session, new TeamTargetAndEnemy(), "");
        foreach (var group in views.Where(v => v.Team != 0).GroupBy(v => (v.Team, v.Scene)))
        {
            long leaderId = _teams.TeamOf(group.First().Role).Leader;
            var leader = group.FirstOrDefault(v => v.Role == leaderId);
            var packet = new TeamTargetAndEnemy { LeaderTargetId = leader?.LockTarget ?? 0 };
            packet.TeamEnemyList.Add(group.SelectMany(v => v.Hatred).Distinct().Order());
            string signature = Convert.ToBase64String(packet.ToByteArray());
            foreach (var v in group.Where(v => v.Sent != signature)) await SendTargetsAsync(v.Session, packet, signature);
        }
    }

    private Task SendTargetsAsync(GameSession s, TeamTargetAndEnemy packet, string signature) => _loop.OnSessionAsync(s, async () =>
    {
        await s.SendGameAsync(TeamTargets, packet);
        s.WorldState.TeamTargetSnapshot = signature;
    });

    /// <summary>A session's once-a-second step: name boards, the minimap, a forced landing or leave.</summary>
    private async Task SnapshotAsync(GameSession s, Dictionary<GameSession, EntityNameBoard> boards)
    {
        // Name boards are what a client draws; a session without one gets none built.
        if (s.ReceivesMessages) await BoardsAsync(s, boards);
        if (s.WorldState.MiniMap) await MiniMapSnapshotAsync(s);
        if (s.WorldState.Flying && (!CanFly(s) || MountFlightLost(s))) await ForceLandAsync(s);
        if (s.WorldState.TemporaryLeaveUntilMs > 0 && s.WorldState.TemporaryLeaveUntilMs <= Now) await ForceLeaveAsync(s);
    }

    public async Task ToSelfAndViewersAsync(GameSession s, uint id, IMessage body)
    {
        var prepared = new PreparedMessage(id, body);
        if (!s.HoldsOwn(id)) await s.SendPreparedAsync(prepared);
        foreach (var p in _world.Viewers(s)) await p.SendPreparedAsync(prepared);
    }

    /// <summary>Request-without-result errors use APIError, with a nonempty parameter list for the Lua decoder.</summary>
    public static Task ErrorAsync(GameSession s, uint origin, int code) => s.SendGameAsync(MsgId.ApiError, new APIErrorMsg
    { ErrorCode = code, OriginMsgId = origin, ErrorParams = { new ErrorParam { ParamType = ErrorParamType.ErrorParamString, ParamValue = { "" } } } });

    internal static bool Finite(Vec3? p) => p != null && float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);
    internal static float Distance(Vec3 a, Vec3 b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));
}
