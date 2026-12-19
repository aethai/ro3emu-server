using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Maps;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Economy;
using Microsoft.Extensions.Options;

namespace Ro3Emu.Server.Game;

/// <summary>
/// 82681/82636/82637 Kafra Survivor and Dragon Coffin matchmaking. MatchConfig 2 and 6 select the
/// exported EatChickenMatchConfig/DragonIslandMatchConfig scenes and specialized population/team sizes.
/// CombatService calls CanFight/PlayerKilledAsync for actual opposing-player combat.
/// </summary>
public sealed partial class TimedBattleService : IGameTicker, ICombatRule, Messaging.INpcInteractionHandler
{
    int Messaging.INpcInteractionHandler.Order => 400;
    Task<bool> Messaging.INpcInteractionHandler.TryInteractAsync(GameSession session, NpcInteractionReq request) =>
        TryInteractAsync(session, request);
    bool ICombatRule.CanEventFight(GameSession attacker, GameSession defender) => CanFight(attacker, defender);
    Task ICombatRule.OnEventPlayerKilledAsync(GameSession killer, GameSession victim) => PlayerKilledAsync(killer, victim);
    bool? ICombatRule.AllowMatchSkill(GameSession session, int skillId) => MatchSkillRule(session, skillId);
    public const uint StartMatch = 82681, CancelMatch = 82682, Ready = 82637, ReadyNotify = 82636,
        MatchStartNotify = 82638, CancelMatchNotify = 82639, ChickenResult = 82633, DragonClaim = 84071, DragonSettle = 84074,
        OnePieceInfo = 83351, OnePieceMap = 83350;
    internal const int ChickenEntry = 2;
    private const int DragonEntry = 6;

    internal bool IsOwnerRequest(uint message, ReadOnlyMemory<byte> body)
    {
        if (message is DragonClaim or OnePieceInfo) return true;
        if (message == StartMatch)
        {
            var request = StartMatchReq.Parser.ParseFrom(body.Span);
            return request.MatchEntryId is ChickenEntry or DragonEntry && request.MatchData?.MultiDungeon == null;
        }
        if (message == CancelMatch)
        {
            var request = CancelMatchReq.Parser.ParseFrom(body.Span);
            return request.MatchEntryId is ChickenEntry or DragonEntry && request.MatchData?.MultiDungeon == null
                && request.NextMatchData?.MultiDungeon == null;
        }
        if (message == Ready)
            return MatchReadyReq.Parser.ParseFrom(body.Span).MatchEntryId is ChickenEntry or DragonEntry;
        if (message == DungeonService.Enter)
            return _data.Row("OnePieceRewardConfig", EnterDungeonReq.Parser.ParseFrom(body.Span).SceneEntry) != null;
        if (message == SceneService.NpcInteraction)
        {
            long uid = NpcInteractionReq.Parser.ParseFrom(body.Span).NpcUid;
            return IsRiftUid(uid) || IsMatchNpc(uid, dice: true);
        }
        // The Survivor shops answer and sell under the match's own reservation (TimedBattleService.ChickenShop).
        if (message == DungeonShop) return IsMatchNpc(GetDungeonShopReq.Parser.ParseFrom(body.Span).NpcGuid, dice: false);
        if (message == ShopService.BuyCommodity) return IsMatchNpc(BuyCommodityReq.Parser.ParseFrom(body.Span).NpcId, dice: false);
        return false;
    }
    private readonly GameData _data;
    private readonly TimedTodoSchedule _schedule;
    private readonly RoleStore _roles;
    private readonly AccountStore _accounts;
    private readonly CharacterService _character;
    private readonly FunctionService _functions;
    private readonly AwardService _awards;
    private readonly TaskService _tasks;
    private readonly InstanceService _instances;
    private readonly SceneService _scene;
    private readonly WorldData _worldData;
    private readonly CombatService _combat;
    private readonly BuffService _buffs;
    private readonly ServerOptions _options;
    private readonly SessionRegistry _sessions;
    private readonly TeamService _teams;
    private readonly GameLoop _loop;
    private readonly PraiseService _praise;
    private readonly ILogger<TimedBattleService> _log;
    private TimeProvider _time => _loop.Time;

    internal GameData GameData => _data;
    internal TimedTodoSchedule Schedule => _schedule;
    internal TimeProvider Time => _time;
    internal RoleStore Roles => _roles;
    internal AccountStore AccountStore => _accounts;
    internal CharacterService Character => _character;
    internal FunctionService Functions => _functions;
    internal AwardService Awards => _awards;
    internal TaskService Tasks => _tasks;
    internal InstanceService Instances => _instances;
    internal SceneService Scene => _scene;
    internal WorldData WorldData => _worldData;
    internal CombatService Combat => _combat;
    internal BuffService Buffs => _buffs;
    internal SessionRegistry Sessions => _sessions;
    internal TeamService Teams => _teams;
    internal GameLoop Loop => _loop;
    internal ILogger<TimedBattleService> Log => _log;
    internal HashSet<long> PendingDeliveryRoles => _pendingDeliveryRoles;
    internal SessionMap<Match> ActiveMatches => _active;
    internal Dictionary<long, Match> MatchesByRoom => _matches;

    internal ChickenBattleService Chicken { get; private set; } = null!;
    internal ChickenEncounterService ChickenEncounters { get; private set; } = null!;
    internal RiftBattleService Rift { get; private set; } = null!;

    internal void BindChicken(ChickenBattleService chicken) => Chicken = chicken;
    internal void BindChickenEncounters(ChickenEncounterService encounters) => ChickenEncounters = encounters;
    internal void BindRift(RiftBattleService rift)
    {
        Rift = rift;
        _combat.Killed.Subscribe(DragonBossKilledAsync);
    }

    // ---- Survivor Battle ("Chicken") facades (owned by ChickenBattleService / ChickenEncounterService) ----

    public const uint RoundSync = ChickenBattleService.RoundSync, SelectCareer = ChickenBattleService.SelectCareer,
        SelectPosition = ChickenBattleService.SelectPosition, PositionNotify = ChickenBattleService.PositionNotify,
        TeamPositionNotify = ChickenBattleService.TeamPositionNotify, InsertItem = ChickenBattleService.InsertItem,
        UseItem = ChickenBattleService.UseItem, DiscardItem = ChickenBattleService.DiscardItem,
        PickupItem = ChickenBattleService.PickupItem, PickupAll = ChickenBattleService.PickupAll,
        PickupNotify = ChickenBattleService.PickupNotify, ItemUpgrade = ChickenBattleService.ItemUpgrade,
        ItemUpgradeAll = ChickenBattleService.ItemUpgradeAll, ForceDead = ChickenBattleService.ForceDead,
        StartRevive = ChickenBattleService.StartRevive, Relife = ChickenBattleService.Relife,
        RelifeOther = ChickenBattleService.RelifeOther, RelifeNotify = ChickenBattleService.RelifeNotify,
        RevivingNotify = ChickenBattleService.RevivingNotify, SelectFollow = ChickenBattleService.SelectFollow,
        FollowNotify = ChickenBattleService.FollowNotify, InviteFollowNotify = ChickenBattleService.InviteFollowNotify,
        ChangeWatch = ChickenBattleService.ChangeWatch, WatchNotify = ChickenBattleService.WatchNotify,
        EmojiPlay = ChickenBattleService.EmojiPlay, OpenPanel = ChickenBattleService.OpenPanel,
        DungeonShop = ChickenEncounterService.DungeonShop, AdventureSelect = ChickenEncounterService.AdventureSelect,
        AdventureRefresh = ChickenEncounterService.AdventureRefresh, AdventureSync = ChickenEncounterService.AdventureSync;
    internal const int CustomCareer = ChickenBattleService.CustomCareer,
        CustomClothQuality = ChickenBattleService.CustomClothQuality,
        CustomShopSign = ChickenBattleService.CustomShopSign,
        CustomAdventureSign = ChickenBattleService.CustomAdventureSign,
        CustomAmbulanceSign = ChickenBattleService.CustomAmbulanceSign,
        CustomEmoji = ChickenBattleService.CustomEmoji,
        CustomCamera = ChickenBattleService.CustomCamera;

    public Task SelectCareerAsync(GameSession session, SelectRoleCareerReq req) => Chicken.SelectCareerAsync(session, req);
    public Task SelectPositionAsync(GameSession session, SelectRolePositionReq req) => Chicken.SelectPositionAsync(session, req);
    public Task InsertAsync(GameSession session, InsertChickenItemReq req) => Chicken.InsertAsync(session, req);
    public Task UseAsync(GameSession session, UseChickenItemReq req) => Chicken.UseAsync(session, req);
    public Task DiscardAsync(GameSession session, DiscardChickenItemReq req) => Chicken.DiscardAsync(session, req);
    public Task PickupAsync(GameSession session, PickUpChickenItemReq req) => Chicken.PickupAsync(session, req);
    public Task PickupAllAsync(GameSession session, PickUpAllChickenItemReq req) => Chicken.PickupAllAsync(session, req);
    public Task UpgradeAsync(GameSession session, ChickenItemUpgradeReq req) => Chicken.UpgradeAsync(session, req);
    public Task UpgradeAllAsync(GameSession session) => Chicken.UpgradeAllAsync(session);
    public Task ForceDeadAsync(GameSession session) => Chicken.ForceDeadAsync(session);
    public Task StartReviveAsync(GameSession session) => Chicken.StartReviveAsync(session);
    public Task RelifeAsync(GameSession session, ChickenRelifeReq req) => Chicken.RelifeAsync(session, req);
    public Task RelifeOtherAsync(GameSession session, ChickenRelifeOtherReq req) => Chicken.RelifeOtherAsync(session, req);
    public Task<bool> TryRefuseReliveAsync(GameSession session) => Chicken.TryRefuseReliveAsync(session);
    public Task SelectFollowAsync(GameSession session, SelectFollowReq req) => Chicken.SelectFollowAsync(session, req);
    public Task ChangeWatchAsync(GameSession session, ChickenChangeWatchPlayerReq req) => Chicken.ChangeWatchAsync(session, req);
    public Task PlayEmojiAsync(GameSession session, int emojiId, Func<int, bool> onWheel) => Chicken.PlayEmojiAsync(session, emojiId, onWheel);
    public Task OpenPanelAsync(GameSession session, ChickenOpenPanelReq req) => Chicken.OpenPanelAsync(session, req);
    public Task GetDungeonShopAsync(GameSession session, GetDungeonShopReq req) => ChickenEncounters.GetDungeonShopAsync(session, req);
    public Task<bool> TryBuyAsync(GameSession session, BuyCommodityReq req) => ChickenEncounters.TryBuyAsync(session, req);
    public Task RefreshAdventureAsync(GameSession session, AdventureRefreshReq req) => ChickenEncounters.RefreshAdventureAsync(session, req);
    public Task SelectAdventureAsync(GameSession session, AdventureEventSelectReq req) => ChickenEncounters.SelectAdventureAsync(session, req);

    internal Task<string> SkipStageAsync(GameSession session) => Chicken.SkipStageAsync(session);
    internal Task<string> SetChickenRankAsync(GameSession session, int rank) => Chicken.SetChickenRankAsync(session, rank);
    internal IReadOnlyList<ChickenChestUnit> ChestsForTest(GameSession session) => Chicken.ChestsForTest(session);
    internal Task<long> PlaceChestForTestAsync(GameSession near, int npcId, params (int Entry, int Amount)[] items) =>
        Chicken.PlaceChestForTestAsync(near, npcId, items);
    internal IReadOnlyList<(long Uid, int NpcId, float X, float Z, long[] Goods)> ShopsForTest(GameSession session) =>
        ChickenEncounters.ShopsForTest(session);
    internal IReadOnlyList<(long Uid, float X, float Z)> DiceForTest(GameSession session) =>
        ChickenEncounters.DiceForTest(session);

    private bool? MatchSkillRule(GameSession session, int skillId) => Chicken.MatchSkillRule(session, skillId);
    private Func<long[], long>? ChickenWeekly(Match match, GameSession player) => Chicken.ChickenWeekly(match, player);
    private ChickenRun NewRun(Match match) => Chicken.NewRun(match);
    private Task ChickenKillAsync(Match match, GameSession killer, GameSession victim) => Chicken.ChickenKillAsync(match, killer, victim);
    private Task CountersAsync(Match match, IEnumerable<GameSession> players) => Chicken.CountersAsync(match, players);
    private Dictionary<int, int> ChickenRanks(Match match) => Chicken.ChickenRanks(match);
    private Task ChickenLoadedAsync(Match match, GameSession session) => Chicken.ChickenLoadedAsync(match, session);
    private static void RecordEliminations(Match match, ChickenRun run) => ChickenBattleService.RecordEliminations(match, run);
    private Task ChickenDetachAsync(Match match, GameSession player) => Chicken.ChickenDetachAsync(match, player);
    private Task DropFollowAsync(Match match, ChickenRun run, GameSession player) => Chicken.DropFollowAsync(match, run, player);
    private Task SyncTeamAsync(Match match, int faction) => Chicken.SyncTeamAsync(match, faction);
    private Task BroadcastHudAsync(Match match) => Chicken.BroadcastHudAsync(match);
    private static void ClearChickenCustom(GameSession player) => ChickenBattleService.ClearChickenCustom(player);
    private Task ChickenTickAsync(Match match) => Chicken.ChickenTickAsync(match);
    private Task<bool> TryChestInteractAsync(GameSession session, NpcInteractionReq req) => Chicken.TryChestInteractAsync(session, req);
    private bool IsMatchNpc(long uid, bool dice) => ChickenEncounters.IsMatchNpc(uid, dice);
    private Task<bool> TryShopInteractAsync(GameSession session, NpcInteractionReq req) => ChickenEncounters.TryShopInteractAsync(session, req);
    private Task<bool> TryDieInteractAsync(GameSession session, NpcInteractionReq req) => ChickenEncounters.TryDieInteractAsync(session, req);

    // ---- Rift Crisis / OnePiece facades (owned by RiftBattleService) ----

    public const int RiftFunction = RiftBattleService.RiftFunction;
    internal IReadOnlyCollection<RiftBattleService.RiftStone> RiftStones => Rift.RiftStones;
    internal void KeepRiftStonesForTest(Func<RiftBattleService.RiftStone, bool> keep) => Rift.KeepRiftStonesForTest(keep);
    internal static bool IsRiftUid(long uid) => RiftBattleService.IsRiftUid(uid);
    internal int? RiftTestMinParty { get => Rift.RiftTestMinParty; set => Rift.RiftTestMinParty = value; }
    public Task OnePieceInfoAsync(GameSession session, HiddenTreasureRoundInfoReq req) => Rift.OnePieceInfoAsync(session, req);
    public Task<bool> TryEnterOnePieceAsync(GameSession session, EnterDungeonReq req) => Rift.TryEnterOnePieceAsync(session, req);
    public Task<bool> TryConfirmRiftAsync(GameSession session, ConfirmTeamDungeonReq req) => Rift.TryConfirmRiftAsync(session, req);
    public Task<bool> TryRemindRiftAsync(GameSession session, TeamConfirmRemindersReq req) => Rift.TryRemindRiftAsync(session, req);
    private Task SyncRiftRestrictAsync(GameSession session) => Rift.SyncRiftRestrictAsync(session);
    private Task SendOnePieceMapAsync(GameSession session) => Rift.SendOnePieceMapAsync(session);
    private Task OnePieceLoadedAsync(GameSession session) => Rift.OnePieceLoadedAsync(session);
    private Task OnePieceLeavingAsync(GameSession session) => Rift.OnePieceLeavingAsync(session);
    private long TreasureDay() => Rift.TreasureDay();
    private void TickOnePiece(long now) => Rift.TickOnePiece(now);

    public async Task<bool> TryInteractAsync(GameSession session, NpcInteractionReq req)
    {
        if (await TryChestInteractAsync(session, req) || await TryShopInteractAsync(session, req)
            || await TryDieInteractAsync(session, req)) return true;
        return await Rift.TryRiftInteractAsync(session, req);
    }
    private readonly Dictionary<int, List<GameSession>> _queue = [];
    /// <summary>A queued party's members, the same array for each (a solo entrant has none): the party queues, leaves
    /// the queue and is placed in a match together.</summary>
    private readonly Dictionary<GameSession, GameSession[]> _queueGroup = [];
    private readonly Dictionary<GameSession, Match> _preparing = [];
    /// <summary>The match of each player in one (on the session: every PvP hit reads both sides').</summary>
    private static readonly SessionSlot<Match> ActiveSlot = new(clearOnRoleReset: false);
    private readonly SessionMap<Match> _active = new(ActiveSlot);
    private readonly Dictionary<long, Match> _matches = [];
    private readonly HashSet<long> _pendingDeliveryRoles = [];
    private long _lastSecond = -1;

    public sealed class State
    {
        /// <summary>RestrictConfig 1020 (daily): the extra awards taken on <see cref="OnePieceExtraDay"/>.</summary>
        public long OnePieceExtraDay { get; set; }
        public int OnePieceExtraUsed { get; set; }
        /// <summary>The week's extra-award items (AwardRestricConfig caps are weekly) for <see cref="OnePieceWeek"/>.</summary>
        public long OnePieceWeek { get; set; }
        public Dictionary<int, int> OnePieceWeekItems { get; set; } = [];
        /// <summary>Legacy per-day clear and item counters (before the 1020 / weekly limits): read, dropped on the next Rift pay.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<long, int>? OnePieceGains { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<long, Dictionary<int, int>>? OnePieceItemGains { get; set; }
        public HashSet<long> ChickenSettled { get; set; } = [];
        public int ChickenRank { get; set; } = 1;
        public long ChickenScore { get; set; }
        public int ChickenMatches { get; set; }
        public HashSet<long> DragonSettled { get; set; } = [];
        public HashSet<int> DragonRankClaimed { get; set; } = [];
        public int DragonRank { get; set; } = 1;
        public long DragonScore { get; set; }
        public long DragonRankScore { get; set; }
        public long DragonCurrencyDay { get; set; }
        public int DragonCurrencyEarned { get; set; }
        public Dictionary<long, long> OnePieceBestMilliseconds { get; set; } = [];
        /// <summary>Mock Battle (Leisure Forty, CasualBattleService): rating (0 = not yet rated), recent results, the
        /// best and lifetime numbers (5070 DBCasualBattleInfo) and the settled matches (by room).</summary>
        public int CasualMmr { get; set; }
        public List<CasualRecord> CasualRecords { get; set; } = [];
        public CasualStats CasualBest { get; set; } = new();
        public CasualStats CasualTotal { get; set; } = new();
        public HashSet<long> CasualSettled { get; set; } = [];
    }

    public sealed class CasualRecord
    {
        public string ResultId { get; set; } = "";
        public long BattleTime { get; set; }
        public int Outcome { get; set; }
    }

    public sealed class CasualStats
    {
        public long PersonalScore { get; set; }
        public long Damage { get; set; }
        public long Kills { get; set; }
        public long Assists { get; set; }
        public long DamageTaken { get; set; }
        public long Healing { get; set; }
    }

    /// <summary>5070 DBCasualBattleInfo of the role's Mock Battle state (LC_DAL_DailyActivity._processCasualBattleInfo).</summary>
    internal static DBCasualBattleInfo CasualInfo(State state, int startMmr)
    {
        static CasualBattleStats Wire(CasualStats s) => new()
        {
            PersonalScore = s.PersonalScore, Damage = s.Damage, Kills = s.Kills,
            Assists = s.Assists, DamageTaken = s.DamageTaken, Healing = s.Healing
        };
        var info = new DBCasualBattleInfo
        {
            Mmr = state.CasualMmr == 0 ? startMmr : state.CasualMmr,
            BestRecord = Wire(state.CasualBest), LifetimeTotal = Wire(state.CasualTotal)
        };
        info.RecentRecords.Add(state.CasualRecords.Select(r => new CasualBattleHistoryRecord
        { ResultId = r.ResultId, BattleTime = r.BattleTime, Outcome = r.Outcome }));
        return info;
    }

    internal sealed class Match
    {
        public required int Entry;
        public required int TeamSize;
        public int TeamCount => Players.Length / TeamSize;
        public required GameSession[] Players;
        public required long Open;
        public required long Deadline;
        public InstanceService.Room? Room;
        public HashSet<GameSession> Ready { get; } = [];
        public HashSet<GameSession> Loaded { get; } = [];
        public Dictionary<GameSession, int> Faction { get; } = [];
        public Dictionary<GameSession, Participant> Participants { get; } = [];
        public Dictionary<GameSession, int> Kills { get; } = [];
        public HashSet<GameSession> Fallen { get; } = [];
        public HashSet<GameSession> Absent { get; } = [];
        public bool Settled;
        /// <summary>Survivor Battle's in-scene state (entry 2), from the room's creation.</summary>
        public ChickenRun? Chicken;
        /// <summary>Dragon Coffin Island's score battle (entry 6), from the room's creation (TimedBattleService.DragonIsland).</summary>
        public DragonRun? Dragon;
    }

    internal sealed record Participant(Role Role, string Name, int Career, RoleOwner? Owner,
        AttachmentLease? Lease, long? Epoch)
    {
        public long Id => Role.Id;
    }

    internal static (long Id, string Name, int Career) Presentation(Match match, GameSession player)
    {
        var original = match.Participants[player];
        return ReferenceEquals(player.Role, original.Role) && ReferenceEquals(player.Owner, original.Owner)
            && ReferenceEquals(player.Attachment, original.Lease)
            && player.Progress is { } progress
            ? (original.Id, player.Role!.Name, progress.Career)
            : (original.Id, original.Name, original.Career);
    }

    /// <summary>TEST AID set by GM "!chicken shape" (not original behaviour): a Survivor Battle lobby size and team size
    /// instead of EatChickenMatchConfig; overrides ServerOptions.ChickenTestPlayers/TeamSize. In memory only.</summary>
    internal (int Players, int TeamSize)? ChickenTestShape { get; set; }
    internal Func<Task>? AfterSettlementAdmissionForTest { get; set; }
    internal Action? SettlementCompletedForTest { get; set; }
    internal int ActiveMatchCountForTest => _matches.Count;

    public TimedBattleService(GameData data, TimedTodoSchedule schedule, RoleStore roles, AccountStore accounts,
        CharacterService character, FunctionService functions, AwardService awards, TaskService tasks, InstanceService instances, SceneService scene, WorldData worldData,
        CombatService combat, SessionRegistry sessions, TeamService teams, GameLoop loop,
        BuffService buffs, IOptions<ServerOptions> options, ILogger<TimedBattleService> log,
        PraiseService praise)
    {
        this._praise = praise;
        this._teams = teams;
        this._data = data; this._schedule = schedule; this._roles = roles; this._accounts = accounts;
        this._character = character;
        this._functions = functions; this._awards = awards; this._tasks = tasks; this._instances = instances; this._scene = scene; this._worldData = worldData;
        this._sessions = sessions; this._loop = loop; this._log = log;
        this._combat = combat; this._buffs = buffs; this._options = options.Value;
        scene.Loaded.Subscribe(LoadedAsync);
        scene.Leaving.Subscribe(LeavingAsync);
        combat.Dealt.Subscribe(DragonDealt);
    }

    public async Task LoginAsync(GameSession session)
    {
        if (session.Role == null) return;
        session.Instances.TimedBattle = _roles.LoadTimedBattle(session.Role.Id) is { } bytes
            ? JsonSerializer.Deserialize<State>(bytes) ?? new State() : new State();
        await DeliverPendingAsync(session);
        await SyncBattleStateAsync(session, login: true);
        await SendOnePieceMapAsync(session);
    }

    internal async Task SaveAsync(GameSession session, State next)
    {
        if (session.Role == null) return;
        var tx = _roles.NewTransaction();
        tx.RoleBlob(session.Role.Id, "timed_battle", JsonSerializer.SerializeToUtf8Bytes(next));
        await _roles.CommitAsync(tx, "timed-battle/state", _ => session.Instances.TimedBattle = next);
    }

    internal async Task SyncBattleStateAsync(GameSession session, bool login = false)
    {
        if (session.Instances.TimedBattle is not { } state) return;
        var chicken = new DBChickenInfo { RankId = state.ChickenRank, ChickenTimes = state.ChickenMatches };
        var dragon = new DBDragonIslandInfo { RankId = state.DragonRank };
        foreach (int id in state.DragonRankClaimed) dragon.RankAwardClaimed[id] = true;
        var onePiece = new DBOnePieceInfo();
        foreach (var (entry, elapsed) in state.OnePieceBestMilliseconds) onePiece.DungeonMinPassTime[entry] = elapsed;
        if (login)
        {
            // The decompiled Lua full handlers pass these maps to the asset layer. An absent protobuf map
            // decodes as nil; a wire-only key seeds it, and the next increment deletes the key.
            var firstChicken = chicken.Clone();
            if (firstChicken.SkillLibrary.Count == 0) firstChicken.SkillLibrary[0] = 0;
            if (firstChicken.CareerLibrary.Count == 0) firstChicken.CareerLibrary[0] = 0;
            if (firstChicken.StatisticsTime.Count == 0) firstChicken.StatisticsTime[0] = 0;
            if (firstChicken.UpdateData.Count == 0) firstChicken.UpdateData[0] = new ChickenUpdateData();
            if (firstChicken.CareerRecords.Count == 0) firstChicken.CareerRecords[0] = new DBChickenCareerRecord();
            if (firstChicken.SeasonStatistic.Count == 0) firstChicken.SeasonStatistic[0] = new ChickenSeasonStatistic();
            if (firstChicken.SoloStatisticsTime.Count == 0) firstChicken.SoloStatisticsTime[0] = 0;
            await CharacterService.SyncAsync(session, 5003, firstChicken);
            await CharacterService.SyncAsync(session, 5003, chicken);
            var firstDragon = dragon.Clone();
            if (firstDragon.RankAwardClaimed.Count == 0) firstDragon.RankAwardClaimed[0] = false;
            if (firstDragon.RecentRecords.Count == 0) firstDragon.RecentRecords[0] = new DragonIslandHistoryRecord();
            if (firstDragon.SeasonStatistic.Count == 0) firstDragon.SeasonStatistic[0] = new DragonIslandSeasonStatistic();
            await CharacterService.SyncAsync(session, 5071, firstDragon);
            await CharacterService.SyncAsync(session, 5071, dragon);
            var firstOnePiece = onePiece.Clone();
            if (firstOnePiece.DungeonMinPassTime.Count == 0) firstOnePiece.DungeonMinPassTime[0] = 0;
            if (firstOnePiece.NpcPunishTime.Count == 0) firstOnePiece.NpcPunishTime[0] = 0;
            await CharacterService.SyncAsync(session, 5038, firstOnePiece);
            await CharacterService.SyncAsync(session, 5038, onePiece);
        }
        else
        {
            await CharacterService.SyncAsync(session, 5003, chicken);
            await CharacterService.SyncAsync(session, 5071, dragon);
            await CharacterService.SyncAsync(session, 5038, onePiece);
        }
        // 5070 Mock Battle profile (CasualBattleService); RelaxGVGStartMMR is the unrated rating.
        await CharacterService.SyncAsync(session, CasualBattleService.Sync, CasualInfo(state, (int)(Data.Config.PublicParams.Of(_data).RelaxGVGStartMMR ?? 0)));
        await SyncRiftRestrictAsync(session);
    }

    /// <summary>The role's timed-battle state after a Mock Battle settlement (CasualBattleService), and its syncs.</summary>
    internal Task CasualSettledAsync(GameSession session) => SyncBattleStateAsync(session);

    private (int Players, int TeamSize) MatchShape(int entry)
    {
        var row = _data.Row(entry == ChickenEntry ? "EatChickenMatchConfig" : "DragonIslandMatchConfig", entry);
        int players = row is { } configured ? (int)GameData.Int(configured, "_kStartQuantity") : 0;
        int teamSize = row is { } team ? (int)GameData.Int(team, "_kTeamQuantity") : 0;
        // TEST AID (not original behaviour): ServerOptions.ChickenTestPlayers/ChickenTestTeamSize or GM "!chicken shape"
        // start a Survivor Battle with a small lobby (the config asks for 100 entrants in teams of 5).
        if (entry == ChickenEntry && (ChickenTestShape ?? (_options.ChickenTestPlayers, _options.ChickenTestTeamSize)) is ( > 0 and var testPlayers, > 0 and var testTeam))
            (players, teamSize) = (testPlayers, testTeam);
        return players > teamSize && players <= 1000 && teamSize > 0 && players % teamSize == 0
            ? (players, teamSize) : (0, 0);
    }

    private bool IsQueued(GameSession session) => _queue.Values.Any(waiting => waiting.Contains(session));

    private ReservationKey[] CommandKeys(GameSession session, int entry)
    {
        var keys = new List<ReservationKey>
        { ReservationKey.Entity("timed_match_queue", entry.ToString(System.Globalization.CultureInfo.InvariantCulture)) };
        if (session.Role != null)
        {
            keys.Add(ReservationKey.Role(session.Role.Id)); keys.Add(ReservationKey.Lifecycle(session.Role.Id));
            // A party leader queues the whole party.
            keys.AddRange(_teams.MembersOf(session.Role.Id).Select(role => ReservationKey.Role(role)));
        }
        if (_queue.TryGetValue(entry, out var waiting))
            keys.AddRange(waiting.Where(player => player.Role != null).Select(player => ReservationKey.Role(player.Role!.Id)));
        if (_preparing.TryGetValue(session, out var match))
        {
            keys.Add(MatchReservation(match));
            keys.AddRange(match.Participants.Values.Select(participant => ReservationKey.Role(participant.Id)));
        }
        return [.. keys.Distinct().OrderBy(key => key.Kind).ThenBy(key => key.Id, StringComparer.Ordinal).ThenBy(key => key.Part, StringComparer.Ordinal)];
    }

    /// <summary>A match in a room is the room's map's (Q167 item 6); one still preparing is the world's.</summary>
    internal static ReservationKey MatchReservation(Match match) => SceneOf(match) is not 0 and long scene
        ? ReservationKey.MapEntity("timed_match", MatchKey(match), scene)
        : ReservationKey.Entity("timed_match", MatchKey(match));

    /// <summary>The open room's runtime map; 0 (the world's) before the room exists and once it closed, so a closed
    /// room's scene is never placed on a loop again.</summary>
    internal static long SceneOf(Match match) => match.Room is { Closed: false } room ? room.WorldScene : 0;

    private static string MatchKey(Match match) => match.Room?.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
        ?? $"prepare/{match.Entry}/{match.Open}/{string.Join(',', match.Participants.Values.Select(p => p.Id).Order())}";

    private async Task<LegacyOwnerScope?> EnterCommandAsync(GameSession session, int entry, string origin)
    {
        if (_loop.Owners is not { } owners) return null;
        while (true)
        {
            var keys = CommandKeys(session, entry);
            var scope = await owners.EnterAsync(origin, keys);
            if (keys.SequenceEqual(CommandKeys(session, entry)))
            {
                if (session.Owner != null) scope.Context.Pin(session.Owner);
                return scope;
            }
            scope.Dispose();
        }
    }

    /// <summary>A session cannot simultaneously reserve this activity and a multi-dungeon match (inferred).</summary>
    public bool IsMatching(GameSession session) => IsQueued(session) || _preparing.ContainsKey(session) || _active.ContainsKey(session);
    public Func<GameSession, bool>? OtherMatchBusy { get; set; }

    /// <summary>
    /// A player's admission to the queue: its own state (and its running match, a slot of its session) is read on its loop,
    /// the queue's on the caller's, the world's (stage E1.5).
    /// </summary>
    private async Task<int> AdmissionAsync(GameSession session, int entry, bool alreadyQueued = false)
    {
        int error = 0;
        await _loop.OnSessionAsync(session, () => { error = SessionAdmission(session, entry); return Task.CompletedTask; });
        return error != 0 ? error
            : session.Role is { } role && _pendingDeliveryRoles.Contains(role.Id) || _preparing.ContainsKey(session)
            || !alreadyQueued && IsQueued(session) || OtherMatchBusy?.Invoke(session) == true ? ErrorCodes.DungeonBusy : 0;
    }

    /// <summary>The queue's stale entrants: each one's admission, in queue order.</summary>
    private async Task<HashSet<GameSession>> UnadmittedAsync(int entry)
    {
        var stale = new HashSet<GameSession>();
        foreach (var player in _queue.GetValueOrDefault(entry)?.ToArray() ?? [])
            if (await AdmissionAsync(player, entry, alreadyQueued: true) != 0) stale.Add(player);
        return stale;
    }

    private int SessionAdmission(GameSession session, int entry)
    {
        if (session.Role == null || session.Progress == null || session.Instances.TimedBattle == null) return ErrorCodes.Parameter;
        if (!session.Activities.ActivitiesReady) return ErrorCodes.FeatureUnavailable;
        if (entry is not (ChickenEntry or DragonEntry) || _data.Row("MatchConfig", entry) == null
            || MatchShape(entry).Players == 0) return ErrorCodes.Parameter;
        int todo = entry == ChickenEntry ? 114 : 126;
        if (session.Progress.Level < 49 || !_schedule.IsOpen(todo)
            || !_functions.IsOpen(session, entry == ChickenEntry ? 65 : 6401)) return ErrorCodes.FeatureUnavailable;
        return session.SceneLoading || session.InstanceId != 0 || session.Dead || _active.ContainsKey(session)
            ? ErrorCodes.DungeonBusy : 0;
    }

    // The queue is the world's (stage E1.5): a matchmaking command is its request on the world's loop; the replies, the
    // ready checks and the room entry leave on each player's loop as they happen (SendNowAsync), in the order they had.
    public Task StartMatchAsync(GameSession session, StartMatchReq req) =>
        _loop.OnWorldRequestAsync(() => StartMatchOnWorldAsync(session, req));

    private async Task StartMatchOnWorldAsync(GameSession session, StartMatchReq req)
    {
        using var scope = await EnterCommandAsync(session, req.MatchEntryId, "timed battle start matchmaking");
        // Party mode (UI_Sys_ChickenContentWidgetBaseCtrl._startMatch, UI_Sys_DragonIslandWidgetCtrl): only a five-person
        // party's leader starts, every member online ("Only the Party Leader can start matchmaking", UIWords 63512/63514),
        // and the whole party queues as one team of the match.
        var group = _teams.MatchGroup(session);
        var shape = MatchShape(req.MatchEntryId);
        int result = req.OperateId != 0 || req.MatchData?.MultiDungeon != null ? ErrorCodes.Parameter
            : group.Error != 0 ? group.Error
            : group.Members.Length > 1 && group.Members.Length > shape.TeamSize ? ErrorCodes.PartyFull : 0;
        foreach (var member in group.Members)
            if (result == 0) result = await AdmissionAsync(member, req.MatchEntryId);
        long startTime = _time.GetUtcNow().ToUnixTimeSeconds();
        await SendNowAsync(session, StartMatch, new StartMatchResp
        {
            Result = result, MatchEntryId = req.MatchEntryId, MatchData = req.MatchData?.Clone(),
            // Same LC_DAL_Match.ResetMatchTimer consumer as dungeon matching: Unix seconds.
            MatchStartTime = result == 0 ? startTime : 0
        });
        if (result != 0) return;
        int entry = req.MatchEntryId;
        // The other members' searches start with the leader's (LC_DAL_Match._startMatchRespHandler), as in
        // DungeonMatchService.StartMatchAsync.
        foreach (var member in group.Members.Where(member => member != session))
            await SendNowAsync(member, StartMatch, new StartMatchResp
            { MatchEntryId = entry, MatchData = req.MatchData?.Clone(), MatchStartTime = startTime });
        if (!_queue.TryGetValue(entry, out var waiting)) _queue[entry] = waiting = [];
        var stale = await UnadmittedAsync(entry);
        await DropQueuedAsync(entry, stale.Contains, manual: false);
        if (!_queue.TryGetValue(entry, out waiting)) _queue[entry] = waiting = [];
        waiting.AddRange(group.Members);
        if (group.Members.Length > 1)
            foreach (var member in group.Members) _queueGroup[member] = group.Members;
        if (Pack(waiting, shape) is not { } players) { await SendQueueCountAsync(entry); return; }
        foreach (var player in players) { waiting.Remove(player); _queueGroup.Remove(player); }
        if (waiting.Count == 0) _queue.Remove(entry);
        else await SendQueueCountAsync(entry);
        long now = _time.GetUtcNow().ToUnixTimeSeconds();
        var match = new Match
        {
            Entry = entry, Players = players, TeamSize = shape.TeamSize, Open = now,
            // Survivor Battle's end is set when its battle stage starts (TimedBattleService.Chicken).
            Deadline = entry == ChickenEntry ? long.MaxValue : now + 300
        };
        for (int i = 0; i < players.Length; i++)
        {
            var player = players[i];
            match.Faction[player] = entry == DragonEntry ? DragonCamp(i, shape.TeamSize) : i / shape.TeamSize + 1;
            match.Participants[player] = new Participant(player.Role!, player.Role!.Name,
                player.Progress!.Career, player.Owner, player.Attachment, player.Owner?.LifecycleEpoch);
        }
        foreach (var player in players) _preparing[player] = match;
        await BroadcastReadyAsync(match);
    }

    /// <summary>A matchmaking notice on the player's loop as it happens, past a world request's batch.</summary>
    private Task SendNowAsync(GameSession player, uint message, Google.Protobuf.IMessage notice) =>
        _loop.SendNowOnSessionAsync(player, () => player.SendGameAsync(message, notice));

    private GameSession[] QueueGroup(GameSession session) => _queueGroup.TryGetValue(session, out var group) ? group : [session];

    /// <summary>
    /// The entrants of the next match in team order (team n holds n*TeamSize .. n*TeamSize+TeamSize-1, the order the
    /// factions and Dragon camps are drawn from), or null while the queue cannot fill it. A party stays in one team; the
    /// larger groups are placed first, each in the first team with room (inferred packing).
    /// </summary>
    private GameSession[]? Pack(List<GameSession> waiting, (int Players, int TeamSize) shape)
    {
        if (shape.Players == 0 || waiting.Count < shape.Players) return null;
        var teams = Enumerable.Range(0, shape.Players / shape.TeamSize).Select(_ => new List<GameSession>()).ToArray();
        foreach (var group in waiting.Select(QueueGroup).Distinct().OrderByDescending(group => group.Length))
        {
            if (teams.FirstOrDefault(team => team.Count + group.Length <= shape.TeamSize) is { } team) team.AddRange(group);
            if (teams.All(team => team.Count == shape.TeamSize)) return [.. teams.SelectMany(team => team)];
        }
        return null;
    }

    /// <summary>
    /// Takes every queued entrant <paramref name="drop"/> names out of the entry's queue with its whole party; the party's
    /// other members get 82639 (their search ends with it). Returns whether the queue changed.
    /// </summary>
    private async Task<bool> DropQueuedAsync(int entry, Func<GameSession, bool> drop, bool manual, GameSession? departed = null)
    {
        if (!_queue.TryGetValue(entry, out var waiting)) return false;
        var dropped = waiting.Where(drop).ToArray();
        if (dropped.Length == 0) return false;
        var partners = dropped.SelectMany(QueueGroup).Except(dropped).Where(waiting.Contains).ToArray();
        foreach (var player in dropped.Concat(partners)) { waiting.Remove(player); _queueGroup.Remove(player); }
        if (waiting.Count == 0) _queue.Remove(entry);
        await RoleFanout.EachAsync(partners.Where(player => player != departed), player =>
            SendNowAsync(player, CancelMatchNotify, new CancelMatchNotify { MatchEntryId = entry, ManualCancel = manual }));
        return true;
    }

    public const uint MatchPlayerNum = 82677;

    /// <summary>82677 to everyone waiting for Survivor Battle: how many are queued of how many a match takes
    /// (LC_DAL_Chicken._processMatchPlayerNumNtf -> asset ChickenMatchNum; this client build stores it without showing it).</summary>
    private Task SendQueueCountAsync(int entry)
    {
        if (entry != ChickenEntry || !_queue.TryGetValue(entry, out var waiting) || waiting.Count == 0) return Task.CompletedTask;
        var notify = new ChickenMatchPlayerNumNotify { PlayerNum = waiting.Count, MaxNum = MatchShape(entry).Players };
        return RoleFanout.EachAsync([.. waiting], p => SendNowAsync(p, MatchPlayerNum, notify));
    }

    public Task<bool> CancelMatchAsync(GameSession session, CancelMatchReq req) =>
        _loop.OnWorldRequestAsync(() => CancelMatchOnWorldAsync(session, req));

    private async Task<bool> CancelMatchOnWorldAsync(GameSession session, CancelMatchReq req)
    {
        using var scope = await EnterCommandAsync(session, req.MatchEntryId, "timed battle cancel matchmaking");
        int result = !session.Activities.ActivitiesReady ? ErrorCodes.FeatureUnavailable
            : _queue.GetValueOrDefault(req.MatchEntryId)?.Contains(session) == true
            || _preparing.TryGetValue(session, out var awaiting) && awaiting.Entry == req.MatchEntryId
            ? 0 : ErrorCodes.Parameter;
        await SendNowAsync(session, CancelMatch, new CancelMatchResp { Result = result, MatchEntryId = req.MatchEntryId });
        if (result != 0) return false;
        // A party leaves the queue together (inferred: any member's cancel ends the party's search, as in DungeonMatchService).
        if (await DropQueuedAsync(req.MatchEntryId, p => p == session, manual: true, departed: session))
            await SendQueueCountAsync(req.MatchEntryId);
        if (_preparing.TryGetValue(session, out var match))
            await CancelReadyAsync(match, true);
        return true;
    }

    private async Task CancelReadyAsync(Match match, bool manual, GameSession? disconnected = null)
    {
        if (!match.Players.Any(_preparing.ContainsKey)) return;
        foreach (var player in match.Players) _preparing.Remove(player);
        await RoleFanout.EachAsync(match.Players.Where(player => player != disconnected), player =>
            SendNowAsync(player, CancelMatchNotify,
                new CancelMatchNotify { MatchEntryId = match.Entry, ManualCancel = manual }));
    }

    /// <summary>
    /// 82643, as DungeonMatchService.FailReadyAsync: the refusing or late player is the penalty member. (inferred) No lockout
    /// (unlock time 0): PublicParamConfig PenaltyTimeChicken [5,10,30,60] and DragonIslandPenaltyTime 90 name no unit and
    /// MatchRefuseConfig no durations, so the Survivor and Dragon panels show no countdown.
    /// </summary>
    private async Task FailReadyAsync(Match match, GameSession failed)
    {
        if (!match.Players.Any(_preparing.ContainsKey)) return;
        foreach (var player in match.Players) _preparing.Remove(player);
        long failedId = match.Participants[failed].Id;
        var notify = new FailMatchNtf
        {
            Result = ErrorCodes.DungeonDeclined, MatchEntryId = match.Entry,
            PenaltyMemberGuid = failedId, FailPlayer = failedId, MatchStartTime = match.Open
        };
        await RoleFanout.EachAsync(match.Players, player => SendNowAsync(player, DungeonMatchService.FailNotify, notify));
    }

    private async Task BroadcastReadyAsync(Match match)
    {
        var notify = new MatchReadyNotify { MatchEntryId = match.Entry };
        foreach (var player in match.Players)
            notify.ReadyInfos.Add(new MatchRoleReadyInfo
            {
                PlayerId = match.Participants[player].Id,
                Status = match.Ready.Contains(player) ? MatchReadyStatus.Ready : MatchReadyStatus.None
            });
        // Seconds: UI_Sys_Dungeon_PreparePanelCtrl subtracts TimerManager.GetSystemTime (seconds) from it, as for
        // DungeonMatchService's ready check (milliseconds showed a countdown of about 1.8 trillion).
        notify.EndTime = match.Open + 30;
        if (match.Entry == DragonEntry) notify.DragonIslandReadyProgress = new DragonIslandReadyProgress
        { ReadyCount = match.Ready.Count, ExpectedCount = match.Players.Length };
        await RoleFanout.EachAsync(match.Players, player => SendNowAsync(player, ReadyNotify, notify));
    }

    public async Task ReadyAsync(GameSession session, MatchReadyReq req)
    {
        // A match a player could not enter settles after the request, on its room's loop as the Tick's settlement does.
        var settle = await _loop.OnWorldRequestAsync(() => ReadyOnWorldAsync(session, req));
        if (settle != null) await _loop.OnMapAsync(SceneOf(settle), () => SettleMatchAsync(settle));
    }

    private async Task<Match?> ReadyOnWorldAsync(GameSession session, MatchReadyReq req)
    {
        Match? settle = null;
        using (var scope = await EnterCommandAsync(session, req.MatchEntryId, "timed battle ready"))
        {
            var match = _preparing.GetValueOrDefault(session);
            int result = !session.Activities.ActivitiesReady ? ErrorCodes.FeatureUnavailable
                : match == null || match.Entry != req.MatchEntryId || session.Role?.Id != req.PlayerId
                ? ErrorCodes.Parameter : !req.IsReady ? ErrorCodes.DungeonDeclined : 0;
            await SendNowAsync(session, Ready, new MatchReadyResp
            { Result = result, MatchEntryId = req.MatchEntryId, PlayerId = session.Role?.Id ?? 0, IsReady = req.IsReady });
            if (match == null || result == ErrorCodes.Parameter) return null;
            if (result != 0)
            {
                await FailReadyAsync(match, session);
                return null;
            }
            match.Ready.Add(session);
            await BroadcastReadyAsync(match);
            if (match.Ready.Count != match.Players.Length) return null;
            // A participant that left its role since it readied (its handover cancelled the attachment; leaving the
            // ready check is the queue's request still to come) ends the check instead of entering a room.
            if (match.Players.FirstOrDefault(p => match.Participants[p] is var them
                && (!ReferenceEquals(p.Attachment, them.Lease) || them.Lease?.Cancelled == true)) is { } gone)
            {
                await CancelReadyAsync(match, false, gone);
                return null;
            }
            int sceneEntry = match.Entry == ChickenEntry ? 2240101 : 3010303;
            try { match.Room = _instances.Create(sceneEntry, match.Players); }
            catch (Exception e) { _log.LogWarning(e, "Timed battle room create failed"); await CancelReadyAsync(match, false); return null; }
            foreach (var player in match.Players) _preparing.Remove(player);
            _matches[match.Room.Id] = match;
            _praise.Remember(match.Room.Id, sceneEntry, match.Participants.Values.Select(p => p.Id)); // the result screens' likes
            if (match.Entry == ChickenEntry) match.Chicken = NewRun(match);
            else if (match.Entry == DragonEntry) { match.Open = _time.GetUtcNow().ToUnixTimeSeconds(); match.Deadline = match.Open + 300; match.Dragon = NewDragonRun(match); }
            // Each player's slot and faction on its own loop: the players may stand on other maps than the one that
            // readied last, and one that entered is the room's (stage E1.4). The step also enters the room and fills a
            // list of the caller's: fine while E1 runs each step inline, one at a time; E2 hands the room entry over.
            var started = new List<GameSession>();
            await RoleFanout.EachAsync(match.Players, player => _loop.SendNowOnSessionAsync(player, async () =>
            {
                _active[player] = match;
                player.Instances.EventFaction = match.Faction[player];
                bool entered = false;
                try { entered = await _instances.EnterAsync(match.Room, player, 5); }
                finally
                {
                    if (!entered) { _active.Remove(player); player.Instances.EventFaction = 0; }
                }
                started.Add(player);
            }));
            bool missing = started.Count != match.Players.Length;
            await RoleFanout.EachAsync(started, player => _loop.SendNowOnSessionAsync(player, () =>
            {
                if (_active.ContainsKey(player))
                    return player.SendGameAsync(MatchStartNotify, new StartMatchNotify { MatchEntryId = match.Entry });
                missing = true;
                return Task.CompletedTask;
            }));
            if (missing) settle = match;
        }
        return settle;
    }

    /// <summary>Called by the PvP combat extension before applying player-target damage.</summary>
    public bool CanFight(GameSession attacker, GameSession target) => CanParticipate(attacker, target, requireAlive: true);

    private bool CanParticipate(GameSession attacker, GameSession target, bool requireAlive) => _active.TryGetValue(attacker, out var a)
        && _active.GetValueOrDefault(target) == a && !a.Settled && a.Room is { Closed: false } room
        && attacker.InstanceId == room.Id && target.InstanceId == room.Id
        && a.Loaded.Contains(attacker) && a.Loaded.Contains(target)
        && a.Faction[attacker] != a.Faction[target] && !a.Fallen.Contains(attacker) && !a.Fallen.Contains(target)
        && !a.Absent.Contains(attacker) && !a.Absent.Contains(target)
        && attacker.Activities.ActivitiesReady && target.Activities.ActivitiesReady
        && !attacker.Dead && (!requireAlive || !target.Dead)
        && (a.Chicken is not { } run || run.Stage == ChickenRules.StageStartGame)
        && (a.Dragon is not { } dragon || dragon.Stage == 1)
        && _time.GetUtcNow().ToUnixTimeSeconds() < a.Deadline;

    /// <summary>Actual CombatService-confirmed PvP death; no client request can set a winner.</summary>
    public async Task PlayerKilledAsync(GameSession killer, GameSession victim)
    {
        // Survivor Battle: the death itself (and whether the victim is out) is ChickenDiedAsync's; this is the credit.
        if (_active.TryGetValue(killer, out var chicken) && chicken.Chicken != null && _active.GetValueOrDefault(victim) == chicken)
        { await ChickenKillAsync(chicken, killer, victim); return; }
        if (!CanParticipate(killer, victim, requireAlive: false)) return;
        var match = _active[killer];
        // Dragon Coffin Island is a score battle: a death costs nothing but the kill's points (no elimination).
        if (match.Dragon != null) { await DragonKillAsync(match, killer, victim); return; }
        match.Kills[killer] = match.Kills.GetValueOrDefault(killer) + 1;
        match.Fallen.Add(victim);
        if (RemainingFactions(match).Count <= 1)
            await SettleMatchAsync(match);
    }

    internal static HashSet<int> RemainingFactions(Match match) => [.. match.Players
        .Where(p => !match.Absent.Contains(p) && !match.Fallen.Contains(p))
        .Select(p => match.Faction[p])];

    internal Task SettleMatchAsync(Match match) => SettleMatchCoreAsync(match);


    /// <summary>The recipient's own rank-score change in its 82633 (UI_Sys_Chicken_RankPanl_FlashAniCom.lua:76-120).</summary>
    internal sealed record ChickenScoreChange(long Added, long Previous, int PreviousRank, int CurrentRank);

    /// <summary>
    /// 82633: LC_SceneCom_ChickenSettlement.lua:198-353 reads the extraData maps (keys enum_ChickenSettlementAttrDefine,
    /// Lua_GameDefine.lua:14610-14693). battleStartTime goes to GetRoundStartTimeStr without a
    /// /1000 (LC_ChickenHelper.lua:3806-3826): seconds. The rescue/revive keys' exact meaning is (inferred).
    /// </summary>
    internal ChickenResultNotify ChickenSnapshot(Match match, GameSession recipient, bool actualVictory,
        ChickenScoreChange? score = null)
    {
        var run = match.Chicken;
        var ranks = ChickenRanks(match);
        long start = run is { BattleStartMs: > 0 } ? run.BattleStartMs / 1000 : match.Open;
        long end = Math.Min(_time.GetUtcNow().ToUnixTimeMilliseconds(), run is { BattleEndMs: > 0 } ? run.BattleEndMs : long.MaxValue);
        int faction = match.Faction[recipient];
        int first = ranks.MinBy(r => r.Value).Key;
        var mvp = match.Players.Where(p => match.Faction[p] == first)
            .OrderByDescending(p => match.Kills.GetValueOrDefault(p)).ThenByDescending(p => run?.Players[p].Damage ?? 0)
            .ThenBy(p => match.Participants[p].Id).FirstOrDefault();
        long mvpId = actualVictory && mvp != null ? match.Participants[mvp].Id : 0;
        var result = new ChickenResultNotify
        {
            HasAborted = !actualVictory, BattleStartTime = start,
            TeamStatistics = new TeamStatisticsInfo { TeamId = faction }
        };
        result.TeamStatistics.MemberIds.AddRange(match.Players
            .Where(p => match.Faction[p] == faction).Select(p => match.Participants[p].Id));
        result.TeamStatistics.ExtraData[1012001] = new ExtraValueData { LongValue = ranks.GetValueOrDefault(faction) };
        result.TeamStatistics.ExtraData[1012002] = new ExtraValueData { LongValue = mvpId };
        result.SceneStatistics[1015001] = new ExtraValueData { LongValue = match.Players.Length };
        result.SceneStatistics[1015002] = new ExtraValueData { LongValue = match.TeamCount };
        foreach (var player in match.Players)
        {
            var (id, name, career) = Presentation(match, player);
            var role = new RoleStatisticsInfo
            {
                BaseInfo = new StatisticsRoleBaseInfo
                {
                    Id = id, Name = name,
                    Job = career, CampId = match.Faction[player], TeamId = match.Faction[player]
                },
                Totalscore = match.Kills.GetValueOrDefault(player)
            };
            if (run?.Players.GetValueOrDefault(player) is { } me)
            {
                role.TotalDamage = me.Damage; role.TotalBeDamage = me.Injury; role.TotalCure = me.Cure;
                long survived = run.BattleStartMs == 0 ? 0
                    : Math.Max(0, (me.EliminatedMs > 0 && match.Fallen.Contains(player) ? me.EliminatedMs : end) - run.BattleStartMs) / 1000;
                foreach (var (key, value) in new (int, long)[]
                {
                    (1001001, me.Damage), (1001002, me.Injury), (1001003, me.Cure), (1001004, match.Kills.GetValueOrDefault(player)),
                    (1001005, me.Assists), (1001006, me.Deaths), (1001007, 0), (1001008, 0), (1001009, me.Rescued),
                    (1001010, me.Help), (1001011, me.Resurrections), (1001012, me.Revived),
                    (1011001, survived), (1011003, ranks.GetValueOrDefault(match.Faction[player])),
                    (1011004, id == mvpId && mvpId != 0 ? 1 : 0), (1011005, me.Career),
                })
                    role.ExtraData[key] = new ExtraValueData { LongValue = value };
            }
            if (player == recipient && score != null)
                foreach (var (key, value) in new (int, long)[]
                {
                    (1011006, score.Added), (1011007, 0), (1011008, score.Previous), (1011009, 0),
                    (1011010, score.PreviousRank), (1011011, score.CurrentRank),
                })
                    role.ExtraData[key] = new ExtraValueData { LongValue = value };
            result.RoleStatistics[id] = role;
        }
        return result;
    }

    internal long ChickenRankFloor(int rank)
    {
        long floor = 0;
        for (int previous = 1; previous < rank; previous++)
            if (_data.Row("EatChickenLevelConfig", previous) is { } row && GameData.Int(row, "_iUpgradesClear") == 1)
                floor = checked(floor + GameData.Int(row, "_iPointLimit"));
        return floor;
    }

    private static DungeonResultInfo DragonSnapshot(Match match, GameSession? winner, bool actualVictory, long settledAt)
    {
        var result = new DungeonResultInfo
        {
            Result = actualVictory ? 1 : 0,
            WinEntityId = actualVictory ? match.Participants[winner!].Id : 0,
            WinCamp = actualVictory ? match.Faction[winner!] : 0,
            DungeonId = (int)(match.Room?.SceneEntry ?? 0),
            StatisticsTime = settledAt, DungeonStartTimestamp = match.Open * 1000
        };
        if (match.Room is { } room)
        {
            var scene = new SceneStatisticsInfo { SceneId = room.Id, DungeonId = (int)room.SceneEntry };
            foreach (var player in match.Players)
            {
                var (id, name, career) = Presentation(match, player);
                long score = match.Dragon?.Score.GetValueOrDefault(player) ?? match.Kills.GetValueOrDefault(player);
                var role = new RoleStatisticsInfo
                {
                    BaseInfo = new StatisticsRoleBaseInfo
                    {
                        Id = id, Name = name,
                        Job = career, CampId = match.Faction[player], TeamId = match.Faction[player]
                    },
                    Totalscore = score
                };
                // LC_DAL_DragonIsland sorts by extraData TotalScore 1021005, then KillPlayer 1001004.
                role.ExtraData[1021005] = new ExtraValueData { LongValue = score };
                role.ExtraData[1001004] = new ExtraValueData { LongValue = match.Kills.GetValueOrDefault(player) };
                scene.RoleStatistics[id] = role;
            }
            if (match.Dragon is { } run)
                foreach (var (camp, campScore) in run.CampScore)
                    scene.CampStatistics[camp] = new CampStatisticsInfo
                    {
                        CampId = camp,
                        ExtraData = { [1041003] = new ExtraValueData { LongValue = campScore } }
                    }; // CampScore
            if (actualVictory) result.MetaData["mvpPlayerId"] = match.Participants[winner!].Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            result.SceneStatistics[room.Id] = scene;
        }
        return result;
    }

    public async Task ClaimDragonAsync(GameSession session, DragonIslandClaimRankRewardReq _)
    {
        long roleId = session.Role?.Id ?? 0;
        int selectedRank = session.Instances.TimedBattle?.DragonRank ?? 0;
        using var scope = roleId > 0 && _loop.Owners is { } owners
            // The whole role already excludes any other claim of it (a per-role entity key added nothing).
            ? await owners.EnterAsync("timed battle dragon rank claim", [ReservationKey.Role(roleId),
                ReservationKey.Lifecycle(roleId)]) : null;
        if (session.Role?.Id != roleId || session.Instances.TimedBattle?.DragonRank != selectedRank)
            throw new OperationCanceledException("Dragon rank changed before claim admission.");
        if (session.Owner != null) scope?.Context.Pin(session.Owner);
        int result = !session.Activities.ActivitiesReady || session.Role == null || session.Instances.TimedBattle == null || session.Instances.TimedBattle.DragonSettled.Count == 0
            ? ErrorCodes.FeatureUnavailable : 0;
        int rank = session.Instances.TimedBattle?.DragonRank ?? 0;
        if (result == 0 && session.Instances.TimedBattle!.DragonRankClaimed.Contains(rank)) result = ErrorCodes.TaskRequirements;
        var row = _data.Row("DragonIslandLevelConfig", rank);
        long award = row is { } r ? GameData.Int(r, "_iAward") : 0;
        if (result == 0 && award <= 0) result = ErrorCodes.ActivityReward;
        AwardPlan? plan = null;
        if (result == 0) try { plan = _awards.ResolveDirect(session, award); }
            catch (AwardResolutionException e) { _log.LogWarning(e, "Dragon rank award {Award} rejected", award); result = ErrorCodes.RewardMissing; }
        if (result == 0 && plan?.Grants.Count == 0) result = ErrorCodes.ActivityReward;
        if (result == 0)
        {
            var next = JsonSerializer.Deserialize<State>(JsonSerializer.SerializeToUtf8Bytes(session.Instances.TimedBattle))!;
            next.DragonRankClaimed.Add(rank);
            if (!await _character.ApplyAwardAsync(session, plan!, persist: tx =>
                {
                    tx.RoleBlob(session.Role!.Id, "timed_battle", JsonSerializer.SerializeToUtf8Bytes(next));
                    if (plan!.Grants.Any(grant => grant.Entry is not (100 or 101)))
                        tx.WithEventEconomy(EventEconomy.ForRole(_data, session, "timed-battle/dragon-rank",
                            $"timed-battle/dragon-rank/{session.Role.Id}/{rank}", [], plan.Grants,
                            new { Rank = rank, Award = award }));
                }, committed: () => session.Instances.TimedBattle = next))
                result = ErrorCodes.Unknown;
        }
        if (result == 0) await SyncBattleStateAsync(session);
        await session.SendGameAsync(DragonClaim, new DragonIslandClaimRankRewardRes { ErrorCode = result });
    }

    private async Task LoadedAsync(GameSession session)
    {
        if (_active.TryGetValue(session, out var chickenMatch) && chickenMatch.Chicken != null && !chickenMatch.Settled
            && chickenMatch.Room?.Id == session.InstanceId)
        {
            // Every load of the match scene, a reload too: the whole round state and the current stage.
            chickenMatch.Loaded.Add(session);
            await ChickenLoadedAsync(chickenMatch, session);
        }
        else if (_active.TryGetValue(session, out var match) && match.Room?.Id == session.InstanceId && match.Loaded.Add(session)
            && match.Dragon != null)
            await DragonLoadedAsync(match, session);
        await OnePieceLoadedAsync(session);
    }

    private async Task LeavingAsync(GameSession session)
    {
        if (_active.TryGetValue(session, out var match) && match.Room?.Id == session.InstanceId && !match.Settled)
            await LeaveRoleAsync(session);
        else await OnePieceLeavingAsync(session);
    }

    /// <summary>What the handover cleanup's leave writes - the leave keys and, when the leaver can end its
    /// match, the match settlement keys.</summary>
    internal ReservationKey[] CleanupKeys(GameSession session) =>
        [.. LeaveKeys(session), .. _active.TryGetValue(session, out var match) && match is { Settled: false, Room: { } room }
            ? SettlementKeys(match, room.Id) : []];

    private ReservationKey[] LeaveKeys(GameSession session)
    {
        var keys = new List<ReservationKey>();
        if (session.Role != null)
        { keys.Add(ReservationKey.Role(session.Role.Id)); keys.Add(ReservationKey.Lifecycle(session.Role.Id)); }
        bool onWorld = LeavesMatchmakingOnWorld(session);
        if (!onWorld)
            foreach (int entry in _queue.Keys.Where(entry => _queue[entry].Contains(session)))
                keys.AddRange(CommandKeys(session, entry));
        if (!onWorld && _preparing.TryGetValue(session, out var preparingMatch))
        {
            keys.Add(MatchReservation(preparingMatch));
            keys.AddRange(preparingMatch.Participants.Values.Select(p => ReservationKey.Role(p.Id)));
        }
        if (_active.TryGetValue(session, out var activeMatch))
        {
            keys.Add(MatchReservation(activeMatch));
            keys.AddRange(activeMatch.Participants.Values.Select(p => ReservationKey.Role(p.Id)));
        }
        Rift.AddLeaveKeys(session, keys);
        return [.. keys.Distinct().OrderBy(key => key.Kind).ThenBy(key => key.Id, StringComparer.Ordinal).ThenBy(key => key.Part, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The queue and its ready checks are the world's (stage E1.5): a role leaving on a map's loop leaves them by the
    /// queue's request on the world's loop, which reserves the queue and its other players there. Until it runs the
    /// queue's admission and its clock pass the departing entrant over, and a ready check it was in cannot open a room.
    /// The request leaves only what the departed attachment held: a role selected again on the same connection keeps
    /// its own search.
    /// </summary>
    private bool LeavesMatchmakingOnWorld(GameSession session) =>
        _loop.Shards is { } shards && shards.ShardOf(session) != LoopShards.World;

    private Task LeaveMatchmakingAsync(GameSession session, AttachmentLease? lease) => _loop.OnWorldRequestAsync(async () =>
    {
        if (session.Attachment != null && !ReferenceEquals(session.Attachment, lease)) return;
        foreach (int entry in _queue.Keys.ToArray())
        {
            if (_queue.GetValueOrDefault(entry)?.Contains(session) != true) continue;
            using var scope = await EnterQueueAsync(entry, "timed battle leave matchmaking");
            if (await DropQueuedAsync(entry, p => p == session, manual: false, departed: session))
                await SendQueueCountAsync(entry);
        }
        if (_preparing.TryGetValue(session, out var waiting) && waiting.Room == null
            && ReferenceEquals(waiting.Participants[session].Lease, lease))
            await RunMatchTransitionAsync(waiting, "timed battle leave matchmaking",
                () => _preparing.GetValueOrDefault(session) == waiting ? CancelReadyAsync(waiting, false, session) : Task.CompletedTask);
    });

    private async Task<LegacyOwnerScope?> EnterLeaveAsync(GameSession session)
    {
        if (_loop.Owners is not { } owners) return null;
        while (true)
        {
            var keys = LeaveKeys(session);
            var scope = await owners.EnterAsync("timed battle leave", keys);
            if (keys.SequenceEqual(LeaveKeys(session)))
            {
                if (session.Owner != null) scope.Context.Pin(session.Owner);
                return scope;
            }
            scope.Dispose();
        }
    }

    /// <summary>Called before role logout/connection cleanup; a departed role cannot retain matchmaking or a reward.</summary>
    public async Task LeaveRoleAsync(GameSession session)
    {
        Match? settle = null;
        using (var scope = await EnterLeaveAsync(session))
        {
            if (LeavesMatchmakingOnWorld(session))
            {
                // The queue's state is not read here: the request looks for the entrant on the world's loop.
                var lease = session.Attachment;
                _loop.PostRuntimeOnWorld(() => LeaveMatchmakingAsync(session, lease), "timed battle leave matchmaking");
            }
            else
            {
                foreach (int entry in _queue.Keys.ToArray())
                    if (await DropQueuedAsync(entry, p => p == session, manual: false, departed: session))
                        await SendQueueCountAsync(entry);
                if (_preparing.TryGetValue(session, out var waiting)) await CancelReadyAsync(waiting, false, session);
            }
            if (_active.TryGetValue(session, out var match) && !match.Settled)
            {
                // Handover clears live role state after cleanup. Retain the final presentation of this
                // participant, never a later role selected on the same connection.
                var original = match.Participants[session];
                if (ReferenceEquals(session.Role, original.Role) && ReferenceEquals(session.Attachment, original.Lease))
                    match.Participants[session] = original with
                    { Name = session.Role!.Name, Career = session.Progress?.Career ?? original.Career };
                match.Absent.Add(session);
                match.Fallen.Add(session);
                session.Instances.EventFaction = 0;
                if (match.Chicken is { } chicken)
                {
                    // Survivor Battle: a departure is that player's forfeit; the others play on (inferred). Before the
                    // battle stage a lobby left with one team is cancelled rather than won.
                    chicken.Players[session].State = RoundRoleStatus.Leave;
                    RecordEliminations(match, chicken);
                    _active.Remove(session);
                    await ChickenDetachAsync(match, session);
                    await DropFollowAsync(match, chicken, session);
                    if (chicken.Stage < ChickenRules.StageStartGame)
                    {
                        if (match.Players.Where(p => !match.Absent.Contains(p)).Select(p => match.Faction[p]).Distinct().Count() < 2)
                            await AbortMatchAsync(match, session);
                    }
                    else if (RemainingFactions(match).Count <= 1) settle = match;
                    else
                    {
                        await SyncTeamAsync(match, match.Faction[session]);
                        await BroadcastHudAsync(match);
                    }
                }
                // A fully loaded live match treats departure as a forfeit; before both entered, cancel without prizes.
                // Both are inferred small-realm policies; the departed role never receives settlement rewards.
                else if (match.Loaded.Count == match.Players.Length)
                {
                    _active.Remove(session);
                    if (RemainingFactions(match).Count <= 1) settle = match;
                }
                else await AbortMatchAsync(match, session);
            }
            await Rift.OnePieceLeavingAsync(session, roleCleanup: true);
        }
        // A retry of this leave no longer finds the match, so a refused settlement waits for room now. It marks the match
        // settled only after its commit, so it can run again.
        if (settle != null) await Accounts.Persistence.QueueFullPatience.RunAsync(() => SettleMatchAsync(settle));
    }

    internal async Task AbortMatchAsync(Match match, GameSession? departed)
    {
        if (match.Settled) return;
        match.Settled = true;
        foreach (var player in match.Players) { _active.Remove(player); player.Instances.EventFaction = 0; }
        await RoleFanout.EachAsync(match.Players.Where(player => player != departed), async player =>
        {
            if (match.Entry == ChickenEntry)
            {
                await player.SendGameAsync(ChickenResult, ChickenSnapshot(match, player, false));
                ClearChickenCustom(player);
                await ChickenDetachAsync(match, player);
            }
            else await player.SendGameAsync(DragonSettle, new DragonIslandSettleNtf { ResultType = 0 });
            if (match.Room != null && (player.InstanceId != match.Room.Id || !await _instances.LeaveAsync(player, recoverDeadOnReturn: match.Chicken != null)))
                await _instances.AbandonAsync(match.Room, player);
        });
        if (match.Room != null) _matches.Remove(match.Room.Id);
    }

    internal async Task RunMatchTransitionAsync(Match match, string origin, Func<Task> work)
    {
        var keys = new[] { MatchReservation(match) }
            .Concat(match.Participants.Values.Select(participant => ReservationKey.Role(participant.Id)))
            .Distinct().ToArray();
        using var scope = _loop.Owners is { } owners ? await owners.EnterAsync(origin, keys) : null;
        await work();
    }

    /// <summary>A lapsed ready check, as the queue's request; one that ended (or became a room) meanwhile is left alone,
    /// so the world never reserves a room's key.</summary>
    private Task ReadyTimeoutAsync(Match match, Func<Task> work) => _loop.OnWorldRequestAsync(() =>
        match.Room != null || !match.Players.Any(_preparing.ContainsKey) ? Task.CompletedTask
            : RunMatchTransitionAsync(match, "timed match ready timeout", work));

    /// <summary>The queue's key and its entrants' roles; re-admitted until the entrants did not change meanwhile.</summary>
    private async Task<LegacyOwnerScope?> EnterQueueAsync(int entry, string origin)
    {
        if (_loop.Owners is not { } owners) return null;
        ReservationKey[] Keys() => [.. new[] { ReservationKey.Entity("timed_match_queue", entry.ToString(System.Globalization.CultureInfo.InvariantCulture)) }
            .Concat(_queue.GetValueOrDefault(entry)?.Where(p => p.Role != null)
                .Select(p => ReservationKey.Role(p.Role!.Id)) ?? []).Distinct()];
        while (true)
        {
            var keys = Keys();
            var scope = await owners.EnterAsync(origin, keys);
            if (keys.SequenceEqual(Keys())) return scope;
            scope.Dispose();
        }
    }

    public void Tick(GameTime time)
    {
        long now = _time.GetUtcNow().ToUnixTimeSeconds();
        if (now == _lastSecond) return;
        _lastSecond = now;
        // The queue and the ready checks are the world's (stage E1.5): their clock's work is the queue's request on the
        // world's loop, as a matchmaking command is, reserving its players from there.
        foreach (var match in _preparing.Values.Distinct().ToArray())
            if (!_schedule.IsOpen(match.Entry == ChickenEntry ? 114 : 126) || match.Players.Any(p => p.Role == null))
                _loop.PostRuntime(() => ReadyTimeoutAsync(match, () => CancelReadyAsync(match, false)));
            else if (now >= match.Open + 30)
                _loop.PostRuntime(() => ReadyTimeoutAsync(match,
                    () => match.Players.FirstOrDefault(p => !match.Ready.Contains(p)) is { } late
                        ? FailReadyAsync(match, late) : CancelReadyAsync(match, false)));
        foreach (int entry in _queue.Keys.ToArray())
            _loop.PostRuntime(() => _loop.OnWorldRequestAsync(async () =>
            {
                using var scope = await EnterQueueAsync(entry, "timed match queue expiry");
                if (!_queue.ContainsKey(entry)) return;
                var stale = await UnadmittedAsync(entry);
                if (await DropQueuedAsync(entry, stale.Contains, manual: false))
                    await SendQueueCountAsync(entry);
            }));
        // A match's work runs on its room's map loop (stage E1.3, Q167), where its key (MatchReservation) is counted.
        foreach (var match in _matches.Values.Distinct().ToArray())
            if (!match.Settled && match.Chicken != null && now < match.Deadline)
                // Its own loading rule: AdvanceStageAsync. Every participant is in the room.
                _loop.PostRuntime(SceneOf(match), () => ChickenTickAsync(match), nameof(ChickenTickAsync));
            else if (!match.Settled && match.Chicken == null && match.Loaded.Count < match.Players.Length && now >= match.Open + 60)
                _loop.PostRuntime(SceneOf(match), () => RunMatchTransitionAsync(match, "timed match entry timeout",
                    () => AbortMatchAsync(match, null)), "timed match entry timeout");
            else if (!match.Settled && now >= match.Deadline)
                _loop.PostRuntime(SceneOf(match), () => SettleMatchAsync(match), nameof(SettleMatchAsync));
            else if (!match.Settled && match.Dragon != null)
                _loop.PostRuntime(SceneOf(match), () => RunMatchTransitionAsync(match, "dragon island timeline",
                    () => DragonTickAsync(match)), "dragon island timeline");
        TickOnePiece(now);
    }
}
