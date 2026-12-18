using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Ilmata (DailyActivity 125), LC_DAL_Whale / LC_WhaleHelper and MG_Guild 83300-83302.
/// Guild state is durable; scene/combat lifetime belongs to DungeonService/InstanceService. Stage grants
/// and auction publication recover from a committed clear journal, never from a client success claim.
/// </summary>
public sealed partial class GuildChallengeService : IGameTicker
{
    public const uint Notify = 83300, Info = 83301, Open = 83302, CallMembers = 32266, CallMembersNotify = 32267;
    /// <summary>PublicParamConfig GVESummonButtonCd: the Muster button's client cooldown, kept per guild here too (inferred).</summary>
    private const long CallCooldownSeconds = 10;
    private readonly Dictionary<long, long> _nextCall = [];
    public const int Activity = 125;
    /// <summary>DungeonVariableConfig CCurPlayerCount / CMaxPlayerCount.</summary>
    private const int CurPlayerCountVar = 127, MaxPlayerCountVar = 128;
    /// <summary>LC_DunGeon_GVE_FuncMappingClientBase.CReduceDifficultyPopTips: LC_WhaleHelper.ReduceDifficultyPopTips
    /// (UIWords 44720/44721, "Go to Guild Management") and the guild chat notice 44725.</summary>
    private const string ReduceDifficultyTip = "CReduceDifficultyPopTips";
    private readonly GameData _data;
    private readonly GuildStore _guilds;
    private readonly GuildChallengeStore _store;
    private readonly RoleStore _roles;
    private readonly CharacterService _character;
    private readonly FunctionService _functions;
    private readonly SeasonService _seasons;
    private readonly TimedTodoSchedule _schedule;
    private readonly DailyActivityService _daily;
    private readonly DungeonCatalog _catalog;
    private readonly DungeonService _dungeons;
    private readonly InstanceService _instances;
    private readonly RewardService _rewards;
    private readonly AuctionService _auctions;
    private readonly AuctionStore _auctionStore;
    private readonly SessionRegistry _sessions;
    private readonly TimeProvider _clock;
    private readonly GameLoop _loop;
    private readonly ILogger<GuildChallengeService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private ReservationKey[] Keys(long guild, long role)
    {
        string id = guild.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return [ReservationKey.Entity("guild", id), ReservationKey.Entity("guild_challenge", id),
            .. (_guilds.Get(guild)?.Members.Keys ?? Enumerable.Empty<long>()).Append(role)
                .Where(value => value > 0).Distinct().Select(value => ReservationKey.Role(value))];
    }

    /// <summary>The login's cycle rollover writes only its guild's challenge state: the role select reserves the guild
    /// rows and the role, not every member (a member's login reached into their map loops, stage E1.5).</summary>
    internal ReservationKey[] LoginKeys(long roleId)
    {
        if (_guilds.ForRole(roleId) is not { } g) return [];
        string id = g.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return [ReservationKey.Entity("guild", id), ReservationKey.Entity("guild_challenge", id), ReservationKey.Role(roleId)];
    }

    private async Task<LegacyOwnerScope> EnterWithGateAsync(string origin, long guild, long role)
    {
        var owners = _loop.Owners ?? throw new InvalidOperationException("Challenge owner registry is unavailable.");
        while (true)
        {
            var keys = Keys(guild, role);
            var scope = await owners.EnterWithGateAsync(origin, _gate, keys);
            if (keys.ToHashSet().SetEquals(Keys(guild, role))) return scope;
            _gate.Release();
            scope.Dispose();
        }
    }
    private readonly Dictionary<long, DungeonService.Attempt> _runs = [];
    private long _lastSweep;
    private long? _testCycle;
    private bool _sweeping;
    private long Now => _clock.GetUtcNow().ToUnixTimeSeconds();

    public GuildChallengeService(GameData data, GuildStore guilds, GuildChallengeStore store, RoleStore roles,
        CharacterService character, FunctionService functions, SeasonService seasons, TimedTodoSchedule schedule,
        DailyActivityService daily, DungeonCatalog catalog, DungeonService dungeons, InstanceService instances,
        RewardService rewards, AuctionService auctions, AuctionStore auctionStore, SessionRegistry sessions,
        TimeProvider clock, GameLoop loop, CombatService combat, ILogger<GuildChallengeService> log)
    {
        this._data = data; this._guilds = guilds; this._store = store; this._roles = roles; this._character = character;
        this._functions = functions; this._seasons = seasons; this._schedule = schedule; this._daily = daily;
        this._catalog = catalog; this._dungeons = dungeons; this._instances = instances; this._rewards = rewards;
        this._auctions = auctions; this._auctionStore = auctionStore; this._sessions = sessions;
        this._clock = clock; this._loop = loop; this._log = log;
        dungeons.GuildChallengeEnter = TryEnterAsync;
        combat.PlayerDied.Subscribe(WipedAsync);
    }

    public sealed class GuildState
    {
        public int Season { get; set; }
        public long Cycle { get; set; }
        public bool Activated { get; set; }
        public int Unlocked { get; set; } = 1;
        public int LastUnlocked { get; set; } = 1;
        public int PassedDifficulty { get; set; }
        public int Difficulty { get; set; }
        public int Stage { get; set; }
        public bool Selected { get; set; }
        public bool Complete { get; set; }
        public Dictionary<int, int> Progress { get; set; } = [];
        public Dictionary<int, int> BestTimeMs { get; set; } = [];
        public List<int> AuctionEntries { get; set; } = [];
    }

    public sealed class PersonalState
    {
        // (inferred) Once per ordinal stage across difficulties, matching Whale's merged GotStageRewardInfo.
        // Keys include the season and schedule occurrence, not guild membership; switching guild cannot reset a claim.
        public Dictionary<string, int> Granted { get; set; } = [];
    }

    public sealed record Good(int Entry, int Count, int Bind);
    public sealed class Clear
    {
        public string Id { get; set; } = "";
        public long Guild { get; set; }
        public long Cycle { get; set; }
        public int Season { get; set; }
        public int PlayBook { get; set; }
        public int OpenDay { get; set; }
        public int Challenge { get; set; }
        public int Difficulty { get; set; }
        public int Stage { get; set; }
        public int StageTimeMs { get; set; }
        public int PassTimeMs { get; set; }
        public bool NewRecord { get; set; }
        public Dictionary<long, List<Good>> Personal { get; set; } = [];
        public HashSet<long> Delivered { get; set; } = [];
        public bool AuctionPublished { get; set; }
        public List<int> AuctionEntries { get; set; } = [];
    }

    internal sealed class Run : IDungeonMode
    {
        public required GuildChallengeService Owner { get; init; }
        public required long Guild { get; init; }
        public required long Cycle { get; init; }
        public required int Challenge { get; init; }
        public required int Difficulty { get; init; }
        public required int Stage { get; init; }
        public required long End { get; init; }
        /// <summary>The difficulty prompt went out for this attempt (<see cref="WipedAsync"/>).</summary>
        public bool DifficultyTipSent { get; set; }
        /// <summary>The stage is played over several scenes (ScriptedDungeonService.Whale).</summary>
        public WhaleRun? Whale { get; init; }
        WhaleRun? IDungeonMode.Whale => Whale;
        void IDungeonMode.OnMoved(DungeonService.Attempt to) => Owner._runs[Guild] = to;
        /// <summary>901/902/903 and the people counter; a stage over several scenes adds 142 CDungeonCurStage, its phase.
        /// 125 CDungeonDifficulty is not sent: the stage widget looks the phases up under it, and the stages' lists are
        /// keyed -1, its default (UI_Sys_GVE_StageWidgetCtrl, DungeonConfig _kDungeonStageOrder [-1,1..7]).</summary>
        public IEnumerable<DungeonVar> Vars(DungeonService.Attempt attempt) => [new() { VarId = 901, Vi64 = { Challenge } },
            new() { VarId = 902, Vi64 = { Stage } }, new() { VarId = 903, Vi64 = { End } }, .. Counts(attempt),
            .. Whale is { } whale ? [new DungeonVar { VarId = ScriptedDungeonService.WhaleStageVar, Vi64 = { whale.Phase } }] : Array.Empty<DungeonVar>()];

        /// <summary>DungeonVariableConfig 127 CCurPlayerCount and 128 CMaxPlayerCount: the people counter of the challenge's
        /// command panel (UI_Sys_GVEGameManagePanelCtrl binds both). A leaver still listed in the room (a disconnect,
        /// which DungeonService reports before the room lets go of them) is not counted.</summary>
        public static IEnumerable<DungeonVar> Counts(DungeonService.Attempt attempt, GameSession? leaver = null) =>
        [
            new() { VarId = CurPlayerCountVar, Vi64 = { attempt.Room.ActiveMembers.Count(m => !ReferenceEquals(m.Session, leaver)) } },
            new() { VarId = MaxPlayerCountVar, Vi64 = { attempt.Plan.MaxPlayers } },
        ];

        bool IDungeonMode.SuppressesStandardKillObligation => true;
        bool IDungeonMode.WaitsForManualStart => true;
        bool IDungeonMode.SuppressesDungeonReturn => true;
        int IDungeonMode.TrackerStep(DungeonService.Attempt attempt) => attempt.Settled ? TaskService.RunOver
            : Whale is { } whale ? (attempt.Plan.SceneEntry == whale.Head ? whale.Passed : 0) : TaskService.FinalStep;
        void IDungeonMode.PopulateSnapshot(DungeonService.Attempt attempt, DungeonBaseInfoNotify snapshot)
        {
            snapshot.Vars.Add(Vars(attempt));
            snapshot.Level = Difficulty;
            // Lua_GameDefine.enum_WhaleDungeonBigStage: Prepare=0, Fight=1, End=2.
            snapshot.Stage = snapshot.StageModuleData.Stage = attempt.Settled ? 2 : attempt.Started ? 1 : 0;
            snapshot.StageModuleData.MapStateEndTime = End * 1000;
        }
        void IDungeonMode.PopulateWaveEvent(DungeonService.Attempt attempt, DungeonEventNotify change) => change.Vars.Add(Vars(attempt));
        Task IDungeonMode.OnPlayerLeftAsync(DungeonService.Attempt attempt, GameSession session) => Owner.CountsChangedAsync(attempt, session);
        async Task<bool> IDungeonMode.TryHandleClientEventAsync(GameSession session, ClientDungeonEvent req)
        {
            await Owner.ClientEventAsync(session, req);
            return true;
        }
        Task IDungeonMode.SettleAsync(DungeonService.Attempt attempt, bool won) => Owner.SettleOnWorldAsync(attempt, won);
    }

    private static Run? RunOf(DungeonService.Attempt? attempt) => attempt?.Mode as Run;

    private IEnumerable<JsonElement> Configs => _data.Table("GuildChallengeConfig").Values
        .Where(r => TowerService.FitsPlayBook(r, _seasons.PlayBook)).OrderBy(r => GameData.Int(r, "_iLevel"));
    private JsonElement? Config(int difficulty) => Configs.Where(r => GameData.Int(r, "_iLevel") == difficulty)
        .Select(r => (JsonElement?)r).FirstOrDefault();
    private static int[] Values(JsonElement row, string field) => row.TryGetProperty(field, out var a) && a.ValueKind == JsonValueKind.Array
        ? [.. a.EnumerateArray().Select(n => (int)(GameData.Number(n) ?? 0))] : [];
    private static string Claim(int season, long cycle, int stage) => $"{season}:{cycle}:{stage}";
    private static string CompletionKey(Clear clear) => $"{clear.Guild}:{clear.Season}:{clear.Cycle}:{clear.Difficulty}:{clear.Stage}";
    private EconomyAsset Asset(int entry)
    {
        var row = _data.Row("ItemConfig", entry) ?? throw new InvalidOperationException($"Missing challenge reward item {entry}.");
        return new(GameData.Int(row, "_iType") == 1 ? EconomyAssetKind.Currency : EconomyAssetKind.Item, entry);
    }
    private static EconomyOwner RoleOwner(long role) => new(EconomyOwnerKind.Role,
        role.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private static EconomyCompartment Held(EconomyAsset asset) => asset.Kind == EconomyAssetKind.Currency
        ? EconomyCompartment.Currency : EconomyCompartment.Inventory;
    private EconomyEnvelope Envelope(long actorRole, string kind, string source, IReadOnlyList<EconomyEffect> effects)
    {
        var actor = _roles.Get(actorRole) ?? throw new InvalidOperationException("Guild challenge actor is missing.");
        return new EconomyEnvelope(Guid.NewGuid().ToString("N"), actor.Account, actorRole, kind,
            source, source, _clock.GetUtcNow().ToUnixTimeMilliseconds(), effects, []);
    }
    private List<EconomyEffect> ClearEffects(Clear clear)
    {
        var effects = new List<EconomyEffect>();
        foreach (var (role, goods) in clear.Personal)
            foreach (var group in goods.Where(g => g.Entry is not (100 or 101)).GroupBy(g => g.Entry))
                effects.Add(new(Asset(group.Key), RoleOwner(role), EconomyCompartment.Pending,
                    group.Sum(g => (long)g.Count), EconomyLegKind.Source, EconomyReason.ActivityReward));
        return effects;
    }
    private List<EconomyEffect> DeliveryEffects(long role, IReadOnlyList<Good> goods, bool claimed)
    {
        var effects = new List<EconomyEffect>();
        int edge = 0;
        foreach (var group in goods.Where(g => g.Entry is not (100 or 101)).GroupBy(g => g.Entry))
        {
            var asset = Asset(group.Key);
            long count = group.Sum(g => (long)g.Count);
            if (claimed)
                effects.Add(new(asset, RoleOwner(role), EconomyCompartment.Pending,
                    -count, EconomyLegKind.Sink, EconomyReason.ExplicitDestruction));
            else
            {
                effects.Add(new(asset, RoleOwner(role), EconomyCompartment.Pending,
                    -count, EconomyLegKind.Transfer, EconomyReason.ChallengePendingDelivery, ++edge));
                effects.Add(new(asset, RoleOwner(role), Held(asset),
                    count, EconomyLegKind.Transfer, EconomyReason.ChallengePendingDelivery, edge));
            }
        }
        return effects;
    }
    private GuildStore.State? Guild(GameSession s) => s.Role == null ? null : _guilds.ForRole(s.Role.Id);
    private bool IsManager(GameSession s, GuildStore.State g) => g.Members.TryGetValue(s.Role!.Id, out var m)
        && Data.Config.PublicParams.Of(_data).GuildChallengeSet is { } ranks && ranks.Contains(m.Official);
    private bool Available(GameSession s) => s.Progress != null && s.Activities.ActivitiesReady
        && s.SeasonState?.SeasonId == _seasons.SeasonId && s.SeasonState.PlayBookId == _seasons.PlayBook
        && _data.Row("DailyActivityConfig", Activity) is { } row && s.Progress.Level >= GameData.Int(row, "_iiLv")
        && _functions.IsOpen(s, GameData.Int(row, "_iFunction")) && Configs.Any();
    private DungeonService.Attempt? Live(long guild) => _runs.GetValueOrDefault(guild) is { Settled: false, Room.Closed: false } a ? a : null;

    private int Unlocked(GuildState state)
    {
        int result = 0;
        long days = _seasons.OpenContent.ServerDayFree ? long.MaxValue : (long)Math.Floor((Now - _seasons.StartTime) / 86400d) + 1;
        foreach (var config in Configs)
        {
            if (_data.Row("LC_ConditionList", GameData.Int(config, "_kCondition")) is not { } condition) continue;
            bool ok = true;
            foreach (var sub in condition.GetProperty("m_kSubConditionList").EnumerateArray())
            {
                var tuple = sub.GetProperty("m_kData");
                long type = (long)(GameData.Number(tuple[0]) ?? 0), value = (long)(GameData.Number(tuple[1]) ?? 0);
                // LC_InteractCondition.CheckServerDay / CheckGuildChallengeLevel. A prior full clear unlocks
                // the next occurrence (inferred from DBGuildChallengeInfo.nextTimeMaxDiffiulty).
                ok &= type == 3031 ? days >= value : type == 6510 && _data.Row("GuildChallengeConfig", value) is { } previous
                    && state.PassedDifficulty >= GameData.Int(previous, "_iLevel");
            }
            if (ok) result = Math.Max(result, (int)GameData.Int(config, "_iLevel"));
        }
        return result;
    }

    private GuildState State(long guild, out bool changed)
    {
        changed = false;
        var state = _store.Load(guild);
        if (state.Season != _seasons.SeasonId)
        { state = new GuildState { Season = _seasons.SeasonId }; changed = true; }
        var window = _schedule.CurrentOrNext(Activity);
        long cycle = _testCycle ?? window?.Start ?? 0;
        if (state.Cycle == 0 || cycle != state.Cycle && (window?.Contains(Now) == true || state.Cycle < 0 && cycle > 0))
        {
            state.Cycle = cycle; state.Activated = window?.Contains(Now) == true;
            state.LastUnlocked = state.Unlocked; state.Unlocked = Unlocked(state);
            state.Difficulty = 0; state.Stage = 0; state.Selected = state.Complete = false;
            state.Progress.Clear(); state.AuctionEntries.Clear();
            changed = true;
        }
        else if (!state.Activated && window?.Contains(Now) == true)
        {
            state.Activated = true; state.Unlocked = Unlocked(state);
            changed = true;
        }
        return state;
    }
    private GuildState State(long guild) => State(guild, out _);
    private async Task SaveStateAsync(long guild, GuildState state, long actor, string kind)
    {
        var tx = _roles.NewTransaction();
        _store.EnlistState(guild, state, tx);
        string operation = Guid.NewGuid().ToString("N");
        tx.WithEconomy(Envelope(actor, kind, $"guild-challenge:state:{guild}:{operation}", []));
        await _roles.CommitAsync(tx, "guild-challenge/state");
    }
    private async Task<GuildState> EnsureStateAsync(long guild, long actor)
    {
        var state = State(guild, out bool changed);
        if (changed) await SaveStateAsync(guild, state, actor, "guild-challenge-cycle");
        return state;
    }

    private PersonalState Personal(GameSession s) => s.Instances.GuildChallenge ??= _roles.LoadGuildChallenge(s.Role!.Id) is { } bytes
        ? JsonSerializer.Deserialize<PersonalState>(bytes)! : new();

    internal GuildDungeonChallengeSync Snapshot(GameSession s)
    {
        var info = new GuildDungeonChallengeSync { DataInfo = new GuildChallenge(), RecommendDifficulty = 1 };
        if (Guild(s) is not { } g) return info;
        var state = State(g.Id);
        var personal = Personal(s);
        info.DataInfo.CurTimeMaxDiffiulty = state.Unlocked;
        info.DataInfo.LastTimeMaxDiffiulty = state.LastUnlocked;
        info.DataInfo.AuctionRewards.Add(state.AuctionEntries);
        foreach (var c in Configs)
        {
            int difficulty = (int)GameData.Int(c, "_iLevel");
            var item = new ChallengeDifficultyInfo { Difficulty = difficulty };
            foreach (int stage in Values(c, "_kStageId"))
                // InstancesNewWidgetCtrl displays remaining reward count from IsStageGotReward.
                // The manager's skip-rewarded-stage prompt also reads these personal flags.
                item.StageReward[stage] = personal.Granted.GetValueOrDefault(Claim(state.Season, state.Cycle, stage)) == difficulty;
            info.DataInfo.DifficultyInfo[difficulty] = item;
        }
        info.CurDifficulty = state.Difficulty;
        info.CurStage = state.Stage;
        info.RecommendDifficulty = Math.Max(1, state.Unlocked);
        info.LockState = state.Complete || Live(g.Id)?.Started == true;
        info.DungeonNtf = CallNotice(state, Live(g.Id)?.Room.Id ?? 0);
        return info;
    }

    /// <summary>The selected stage as a call to arms (DungeonCallMemberNtf), or null with no stage selected in the open
    /// activity. uId is the caller on 32267 (LC_DAL_GVESystem.SetGVERally skips its own call) and the run's room in the sync.</summary>
    private DungeonCallMemberNtf? CallNotice(GuildState state, long uid)
    {
        if (!state.Selected || !_schedule.IsOpen(Activity) || Config(state.Difficulty) is not { } cfg) return null;
        var scenes = Values(cfg, "_kDungeonId");
        if (state.Stage <= 0 || state.Stage > scenes.Length) return null;
        return new DungeonCallMemberNtf
        {
            Difficulty = state.Difficulty, SceneEntryID = scenes[state.Stage - 1],
            Endtime = _schedule.CurrentOrNext(Activity)!.End, UId = uid,
            CallData = new SceneCallData
            {
                GuildChallengeData = new GuildChallengeCallData
                { ConfigId = (int)GameData.Int(cfg, "_iGuildChallengeId") }
            }
        };
    }

    public async Task LoginAsync(GameSession s)
    {
        s.Instances.GuildChallenge = null;
        Personal(s);
        // Recovery of committed-but-undelivered clears (Realm, other members' bags) is realm maintenance.
        // The login requests it as its own operation, which runs right after the login releases its scope.
        RequestRecovery();
        if (Guild(s) is { } guild) await EnsureStateAsync(guild.Id, s.Role!.Id);
        await s.SendGameAsync(Notify, Snapshot(s));
    }

    // A guild's challenge is the world's (stage E1.5): each command is the challenge's request on the world's loop, its
    // replies and the muster's calls leaving from the request's batch on each member's loop.
    public Task InfoAsync(GameSession s) => _loop.OnWorldRequestAsync(() => InfoOnWorldAsync(s));

    private async Task InfoOnWorldAsync(GameSession s)
    {
        var guild = Guild(s)?.Id ?? 0;
        var role = s.Role;
        var attachment = s.Attachment;
        using var scope = await EnterWithGateAsync("guild-challenge/info", guild, s.Role?.Id ?? 0);
        try
        {
            // A membership transfer can complete while admission waits. Never persist or project
            // a different guild under the captured guild's reservation.
            if (!ReferenceEquals(s.Role, role) || !ReferenceEquals(s.Attachment, attachment)
                || Guild(s)?.Id != guild)
            {
                await s.SendGameAsync(Info, new GuildDungeonChallengeResp { Result = ErrorCodes.GuildMissing });
                return;
            }
            if (Guild(s) is { } current) await EnsureStateAsync(current.Id, s.Role!.Id);
            await s.SendGameAsync(Info, new GuildDungeonChallengeResp
            { Result = Guild(s) == null ? ErrorCodes.GuildMissing : 0, Data = Snapshot(s) });
        }
        finally { _gate.Release(); }
    }

    public Task OpenAsync(GameSession s, GuildDungeonChallengeOpenReq req) => _loop.OnWorldRequestAsync(() => OpenOnWorldAsync(s, req));

    private async Task OpenOnWorldAsync(GameSession s, GuildDungeonChallengeOpenReq req)
    {
        var guild = Guild(s)?.Id ?? 0;
        var role = s.Role;
        var attachment = s.Attachment;
        using var scope = await EnterWithGateAsync("guild-challenge/open", guild, s.Role?.Id ?? 0);
        try
        {
            if (!ReferenceEquals(s.Role, role) || !ReferenceEquals(s.Attachment, attachment)
                || Guild(s)?.Id != guild)
            {
                await s.SendGameAsync(Open, new GuildDungeonChallengeOpenResp
                { Result = ErrorCodes.GuildMissing, Difficulty = req.Difficulty, Stage = req.Stage });
                return;
            }
            var g = Guild(s); var c = Config(req.Difficulty); var state = g == null ? null : await EnsureStateAsync(g.Id, s.Role!.Id);
            int code = g == null ? ErrorCodes.GuildMissing : !Available(s) ? ErrorCodes.FeatureUnavailable
                : !IsManager(s, g) ? ErrorCodes.GuildPermission : !_schedule.IsOpen(Activity) ? ErrorCodes.ActivityPeriod
                : c == null || !Values(c.Value, "_kStageId").Contains(req.Stage) ? ErrorCodes.Parameter
                : req.Difficulty > state!.Unlocked ? ErrorCodes.FeatureUnavailable
                : !Openable(s, state, c.Value, req) ? ErrorCodes.Parameter
                : state.Complete || Live(g.Id) != null ? ErrorCodes.DungeonBusy : 0;
            if (code == 0)
            {
                state!.Difficulty = req.Difficulty; state.Stage = req.Stage; state.Selected = true;
                await SaveStateAsync(g!.Id, state, s.Role!.Id, "guild-challenge-open");
                await BroadcastAsync(g!.Id);
            }
            await s.SendGameAsync(Open, new GuildDungeonChallengeOpenResp { Result = code, Difficulty = req.Difficulty, Stage = req.Stage });
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 32266: the Muster button of the challenge's command panel (UI_Sys_GVEGameManagePanelCtrl._onCallButtonClick, shown to
    /// GuildChallengeSet ranks by LC_WhaleHelper.IsGuildManager) calls the guild to the selected stage. Every online member
    /// gets 32267, which the client shows as ChatConfig 5311 "Answer the summons?" and answers with 30400 into that scene
    /// (LC_DAL_GVESystem.SetGVERally); the caller is skipped by uId. The client never reads the answer.
    /// (inferred) A call needs the open activity, a selected unfinished stage matching dungeonID, and waits
    /// GVESummonButtonCd seconds per guild.
    /// </summary>
    public Task CallMembersAsync(GameSession s, DungeonCallMemberReq req) =>
        _loop.OnWorldRequestAsync(() => CallMembersOnWorldAsync(s, req));

    private async Task CallMembersOnWorldAsync(GameSession s, DungeonCallMemberReq req)
    {
        var guild = Guild(s)?.Id ?? 0;
        var role = s.Role;
        var attachment = s.Attachment;
        DungeonCallMemberNtf? call = null;
        int code;
        using (var scope = await EnterWithGateAsync("guild-challenge/call", guild, s.Role?.Id ?? 0))
            try
            {
                var g = ReferenceEquals(s.Role, role) && ReferenceEquals(s.Attachment, attachment) && Guild(s)?.Id == guild
                    ? Guild(s) : null;
                var state = g == null ? null : await EnsureStateAsync(g.Id, s.Role!.Id);
                call = state == null || state.Complete ? null : CallNotice(state, s.Role!.Id);
                code = g == null ? ErrorCodes.GuildMissing : !Available(s) ? ErrorCodes.FeatureUnavailable
                    : !IsManager(s, g) ? ErrorCodes.GuildPermission : !_schedule.IsOpen(Activity) ? ErrorCodes.ActivityPeriod
                    : call == null || req.DungeonID != 0 && req.DungeonID != call.SceneEntryID ? ErrorCodes.Parameter
                    : Now < _nextCall.GetValueOrDefault(g.Id) ? ErrorCodes.Cooldown : 0;
                if (code == 0) _nextCall[g!.Id] = Now + CallCooldownSeconds;
            }
            finally { _gate.Release(); }
        await s.SendGameAsync(CallMembers, new DungeonCallMemberRsp { DungeonID = req.DungeonID, Result = code });
        if (code != 0) return;
        foreach (var peer in _sessions.All().Where(p => p.Role != null && Guild(p)?.Id == guild))
            try { await peer.SendGameAsync(CallMembersNotify, call!); }
            catch (Exception e) when (e is not OperationCanceledException)
            { LogCallFailed(_log, e, peer.Role?.Id); }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Guild Challenge move to the flats failed for guild {Guild}")]
    private static partial void LogLobbyMoveFailed(ILogger logger, Exception e, long guild);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Guild Challenge call failed for {Role}")]
    private static partial void LogCallFailed(ILogger logger, Exception error, long? role);

    /// <summary>
    /// The stages the panel opens (UI_Sys_GVE_InstancesNewPanelCtrl.CheckHasGotStageReward): the first ("Start
    /// immediately"), the one after the guild's progress, or "Skip stage", LC_WhaleHelper.GetFitStage: the first stage
    /// the manager has no stage reward for (the flags of the 83301 info), else the last. The last may lie past the
    /// guild's progress.
    /// </summary>
    private bool Openable(GameSession s, GuildState state, JsonElement config, GuildDungeonChallengeOpenReq req)
    {
        int[] stages = [.. new GuildChallengeConfig(config).StageId.Select(n => (int)n).Order()];
        var personal = Personal(s);
        int fit = stages.Where(stage => personal.Granted.GetValueOrDefault(Claim(state.Season, state.Cycle, stage)) != req.Difficulty)
            .DefaultIfEmpty(stages[^1]).First();
        return req.Stage == stages[0] || req.Stage <= state.Progress.GetValueOrDefault(req.Difficulty) + 1 || req.Stage == fit;
    }

    internal async Task<bool> TryEnterAsync(GameSession s, EnterDungeonReq req)
    {
        if (!_data.Table("GuildChallengeConfig").Values.Any(c => Values(c, "_kDungeonId").Contains((int)req.SceneEntry))) return false;
        long guild = Guild(s)?.Id ?? 0;
        var role = s.Role;
        var attachment = s.Attachment;
        using var scope = await EnterWithGateAsync("guild-challenge/enter", guild, role?.Id ?? 0);
        try
        {
            if (!ReferenceEquals(s.Role, role) || !ReferenceEquals(s.Attachment, attachment)
                || Guild(s)?.Id != guild)
            {
                await s.SendGameAsync(DungeonService.Enter, new EnterDungeonRsp { Result = ErrorCodes.GuildMissing });
                return true;
            }
            var g = Guild(s); var state = g == null ? null : await EnsureStateAsync(g.Id, s.Role!.Id); var c = state == null ? null : Config(state.Difficulty);
            var live = g == null ? null : Live(g.Id);
            // (inferred) Shared preparation accepts members; a running encounter does not accept late entries.
            bool continuation = s.DungeonAttempt is { Settled: true, Mode: Run previousRun } && previousRun.Guild == g?.Id;
            int code = g == null ? ErrorCodes.GuildMissing : !Available(s) ? ErrorCodes.FeatureUnavailable
                : !_schedule.IsOpen(Activity) ? ErrorCodes.ActivityPeriod
                : req.InitData?.CalculateSize() > 0 || req.Param?.CalculateSize() > 0 ? ErrorCodes.Parameter
                : s.SceneLoading ? ErrorCodes.SwitchingScenes : s.Dead ? ErrorCodes.FeatureUnavailable
                : s.InstanceId != 0 && !continuation ? ErrorCodes.DungeonBusy
                : c == null || !state!.Selected || state.Complete ? ErrorCodes.FeatureUnavailable
                : live?.Started == true ? ErrorCodes.DungeonBusy
                : live?.Room.ActiveMembers.Count >= GameData.Int(c.Value, "_iLimitNum") ? ErrorCodes.DungeonTeamSize : 0;
            if (code == 0 && Values(c!.Value, "_kDungeonId")[state!.Stage - 1] != req.SceneEntry) code = ErrorCodes.Parameter;
            var plan = code == 0 ? _catalog.GuildChallenge(req.SceneEntry, (int)GameData.Int(c!.Value, "_iLimitNum")) : null;
            if (code == 0 && plan == null) code = ErrorCodes.DungeonDataMissing;
            await s.SendGameAsync(DungeonService.Enter, new EnterDungeonRsp { Result = code });
            if (code != 0) return true;
            var escapes = _catalog.WhaleEscapes(req.SceneEntry);
            var run = RunOf(live) ?? new Run
            {
                Owner = this, Guild = g!.Id, Cycle = state!.Cycle,
                Whale = escapes.Boneyard != 0 ? new WhaleRun(req.SceneEntry, escapes.Boneyard, escapes.Chute) : null,
                Challenge = (int)GameData.Int(c!.Value, "_iGuildChallengeId"), Difficulty = state.Difficulty, Stage = state.Stage,
                End = _schedule.CurrentOrNext(Activity)!.End
            };
            var attempt = await _dungeons.EnterGuildChallengeAsync(s, plan!, run, live);
            if (attempt != null) { _runs[g!.Id] = attempt; await CountsChangedAsync(attempt); }
            await BroadcastAsync(g!.Id);
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>A member entered or left: the room's command panel counts them again (30404 var change, event type 4).</summary>
    internal async Task CountsChangedAsync(DungeonService.Attempt a, GameSession? leaver = null)
    {
        if (a.Room.Closed) return;
        await _dungeons.SendToRoomAsync(a, DungeonService.Event, new DungeonEventNotify
        {
            DungeonEntry = a.Plan.SceneEntry, EventType = (DungeonEventType)4, // DungeonEventDungeonVarChange
            StageNum = 1, LevelNum = 1, Vars = { Run.Counts(a, leaver) },
        });
    }

    /// <summary>
    /// The difficulty prompt: once per attempt, when everyone in a running stage is down, each manager present gets
    /// CReduceDifficultyPopTips (its text says a stage that is too hard can be given up from the command panel and a
    /// lower difficulty chosen). (inferred) The trigger: the KunBenBoss_GVE level script that called it is not in the
    /// client; a wiped room is the case its text describes. The stage is NoRevive (DungeonConfig _iReviveTrigger 2), so
    /// DungeonService has already settled the wipe as a loss when this runs.
    /// </summary>
    private async Task WipedAsync(GameSession dead)
    {
        if (dead.DungeonAttempt is not { Mode: Run run } a || !a.Started || a.Room.Closed
            || run.DifficultyTipSent || DungeonService.Present(a) is not { Length: > 0 } present
            || present.Any(s => !s.Dead) || _guilds.Get(run.Guild) is not { } guild) return;
        run.DifficultyTipSent = true;
        foreach (var manager in present.Where(s => IsManager(s, guild)))
            await manager.SendGameAsync(DungeonService.Event,
                DungeonService.InvokeClientFunc(a.Plan.SceneEntry, ReduceDifficultyTip));
    }

    internal async Task ClientEventAsync(GameSession s, ClientDungeonEvent req)
    {
        if (s.DungeonAttempt is not { Mode: Run run } a || s.InstanceId != a.Room.Id || s.SceneLoading
            || a.Room.Closed || a.Settled || Guild(s) is not { } guild || guild.Id != run.Guild || !IsManager(s, guild)) return;
        // Only original manager controls. Params/functions/rewards supplied by the client never settle a win.
        if (req.StrCmd == "DungeonGiveUp") await _dungeons.StopGuildChallengeAsync(a);
        // The Reset button shows only in the Fight stage (UI_Sys_GVEGameManagePanelCtrl._refreshDungeonState).
        else if (req.StrCmd == "DungeonReset")
        {
            if (await _dungeons.ResetGuildChallengeAsync(a))
            {
                run.DifficultyTipSent = false;
                await BroadcastAsync(guild.Id);
            }
        }
        // (inferred) Every currently admitted member must finish loading before the manager starts combat.
        else if (req.StrCmd == "DungeonStart" && !a.Started && !a.Resetting && _schedule.IsOpen(Activity) && Now < run.End
            && a.Room.ActiveMembers.All(m => !m.Session.SceneLoading && a.Loaded.Contains(m.Session)))
        {
            await _dungeons.StartGuildChallengeAsync(a);
            await BroadcastAsync(guild.Id);
        }
    }

    /// <summary>A settled stage attempt, won or lost, for each guild member present (quest target 103014); listeners post.</summary>
    public SyncHook<GameSession> Participated { get; } = new("GuildChallengeService.Participated");

    /// <summary>
    /// The settlement holds the realm, which is the world's (stage E1.5): from the room's loop it runs on the world's,
    /// where the realm covers the room, its members and the guild's auction. Under a held durable scope it runs in place
    /// (a timer or request already admitted under Realm on the world's loop).
    /// </summary>
    private Task SettleOnWorldAsync(DungeonService.Attempt a, bool won) => _loop.Owners?.Current is { RuntimeOnly: false }
        ? SettleAsync(a, won) : _loop.OnWorldAsync(() => SettleAsync(a, won));

    internal async Task SettleAsync(DungeonService.Attempt a, bool won)
    {
        using var ownerScope = _loop.Owners is { } owners
            ? await owners.EnterAsync("guild challenge settlement", Ownership.ReservationKey.Realm) : null;
        await _gate.WaitAsync();
        try
        {
            var run = RunOf(a)!;
            // (inferred) Present, loaded guild members earn the clear; no contribution threshold was recovered.
            var present = a.Room.ActiveMembers.Select(m => m.Session).Where(s => a.Loaded.Contains(s)
                && s.InstanceId == a.Room.Id && s.Role != null && Guild(s)?.Id == run.Guild).ToArray();
            var state = await EnsureStateAsync(run.Guild, a.Leader);
            bool success = won && present.Length > 0 && state.Cycle == run.Cycle && Now < run.End
                && _schedule.IsOpen(Activity) && a.PlayBook == _seasons.PlayBook && a.SeasonId == _seasons.SeasonId;
            Clear? clear = null;
            if (success)
            {
                try
                {
                    // A replay can include members who missed an earlier clear. Personal captures belong
                    // to this room; auction publication below is deduplicated across rooms of the same stage.
                    string id = $"{run.Guild}:{a.SeasonId}:{run.Cycle}:{run.Difficulty}:{run.Stage}:{a.Room.Id}";
                    clear = _store.LoadClear(id);
                    if (clear == null)
                    {
                        int elapsed = Math.Max(1, (int)(_loop.Now - a.StartedAt).TotalMilliseconds);
                        // UI_Sys_GVE_VictoryNewPanelCtrl divides passDifficultTime by 1000. Summing stages is
                        // (inferred) from DBGuildChallengeInfo's stageTime plus passTime fields. Use each
                        // prior stage's best time (inferred) so reward replays do not add duplicate time.
                        int total = elapsed + _store.Clears(run.Guild, a.SeasonId, run.Cycle, run.Difficulty)
                            .Where(c => c.Stage < run.Stage).GroupBy(c => c.Stage).Sum(g => g.Min(c => c.StageTimeMs));
                        clear = new Clear
                        {
                            Id = id, Guild = run.Guild, Cycle = run.Cycle, Season = a.SeasonId,
                            PlayBook = a.PlayBook, Challenge = run.Challenge, Difficulty = run.Difficulty, Stage = run.Stage,
                            OpenDay = Math.Max(1, (_clock.GetLocalNow().Date - _seasons.Start.Date).Days + 1),
                            StageTimeMs = elapsed, PassTimeMs = total
                        };
                        var stage = _data.Table("GuildChallengeRewardConfig").Values.Single(r =>
                            GameData.Int(r, "_iGuildChallengeId") == run.Challenge && GameData.Int(r, "_iStage") == run.Stage);
                        var prior = _store.Clears()
                            .Where(c => c.Season == a.SeasonId && c.Cycle == run.Cycle && c.Stage == run.Stage).ToArray();
                        foreach (var s in present)
                        {
                            long role = s.Role!.Id;
                            bool alreadyEarned = Personal(s).Granted.ContainsKey(Claim(a.SeasonId, run.Cycle, run.Stage))
                                || prior.Any(c => c.Personal.TryGetValue(role, out var priorGoods) && priorGoods.Count > 0);
                            clear.Personal[role] = alreadyEarned ? []
                                : [.. Roll(GameData.Int(stage, "_kRewardStagePersonal"), s).Select(g => new Good(g.Entry, g.Count, g.Bind))];
                        }
                        state.Progress[run.Difficulty] = Math.Max(state.Progress.GetValueOrDefault(run.Difficulty), run.Stage);
                        int final = Values(Config(run.Difficulty)!.Value, "_kStageId").Max();
                        if (run.Stage == final)
                        {
                            state.Complete = true; state.PassedDifficulty = Math.Max(state.PassedDifficulty, run.Difficulty);
                            // (inferred) A run that skipped a stage ("Skip stage" can open the last one) has no time
                            // for it, so its sum is no record.
                            var cleared = _store.Clears(run.Guild, a.SeasonId, run.Cycle, run.Difficulty).Select(c => c.Stage).ToHashSet();
                            bool whole = new GuildChallengeConfig(Config(run.Difficulty)!.Value).StageId.All(st => st >= run.Stage || cleared.Contains((int)st));
                            clear.NewRecord = whole && (!state.BestTimeMs.TryGetValue(run.Difficulty, out int old) || total < old);
                            if (clear.NewRecord) state.BestTimeMs[run.Difficulty] = total;
                        }
                        else state.Stage = run.Stage + 1;
                        var transaction = _roles.NewTransaction();
                        _store.EnlistState(run.Guild, state, transaction);
                        _store.EnlistClear(clear, transaction);
                        transaction.WithEconomy(Envelope(present[0].Role!.Id, "guild-challenge-clear",
                            "guild-challenge:clear:" + clear.Id, ClearEffects(clear)));
                        await _roles.CommitAsync(transaction, "guild-challenge/clear");
                    }
                    try { await DeliverAsync(clear); }
                    catch (Exception e) { _log.LogError(e, "Committed Guild Challenge clear {Clear} delivery deferred", clear.Id); }
                }
                catch (Exception e)
                {
                    // A failed clear commit cannot qualify progress or rewards. The party can reopen and retry.
                    success = false; clear = null;
                    _log.LogError(e, "Guild Challenge clear commit failed for guild {Guild}, room {Room}", run.Guild, a.Room.Id);
                }
            }
            long lobby = success ? _catalog.WhaleLobby(DungeonConfig.Get(_data, a.Plan.SceneEntry)?.GamePlayGroup ?? 0) : 0;
            if (success && lobby == 0) await _dungeons.ShowGuildChallengeNpcsAsync(a);
            foreach (var s in present)
            {
                s.Attack = null;
                var result = new DungeonResNotify
                {
                    DungeonEntry = a.Plan.SceneEntry, Res = (DungeonRes)(success ? 1 : 2),
                    Data = new DungeonResData
                    {
                        GuildChallengeData = new GuildChallengeResData
                        { PassDifficultTime = clear?.PassTimeMs ?? 0, IsNew = clear?.NewRecord ?? false }
                    }
                };
                if (clear != null)
                {
                    if (clear.Delivered.Contains(s.Role!.Id))
                        foreach (var g in clear.Personal.GetValueOrDefault(s.Role.Id, []).GroupBy(g => g.Entry)) result.Rewards[g.Key] = g.Sum(g => (long)g.Count);
                    result.AuctionRewards.Add(clear.AuctionEntries);
                }
                try { await s.SendGameAsync(DungeonService.Result, result); }
                catch (Exception e) { _log.LogWarning(e, "Guild Challenge result delivery failed for {Role}", s.Role?.Id); }
                foreach (var handler in Participated.Handlers)
                    try { handler(s); }
                    catch (Exception e) { _log.LogError(e, "Guild Challenge participation hook failed for {Role}", s.Role?.Id); }
            }
            // A stage played over several scenes: its result is shown in the group's flats, after it (WhaleLobby). Whoever
            // could not go (loading, gone) keeps the won room's Kafra.
            if (lobby != 0)
            {
                try { await _dungeons.MoveGuildChallengeToLobbyAsync(a, lobby, present); }
                catch (Exception e) { LogLobbyMoveFailed(_log, e, run.Guild); }
                if (!a.Room.Closed && DungeonService.Present(a).Any(s => ReferenceEquals(s.DungeonAttempt, a)))
                    await _dungeons.ShowGuildChallengeNpcsAsync(a);
            }
            await BroadcastAsync(run.Guild);
        }
        finally { _gate.Release(); }
    }

    private List<(int Entry, int Count, int Bind)> Roll(long group, GameSession s)
    {
        var mg = _data.Row("MultiverseGroupConfig", group) ?? throw new InvalidOperationException($"Missing challenge reward group {group}");
        long award = GameData.Int(mg, $"_iValue_{_seasons.PlayBook}");
        if (award == 0) award = GameData.Int(mg, "_iValue_default");
        return _rewards.RollAuctionAwardBound(award, s.Progress!, Math.Max(1, (_clock.GetLocalNow().Date - _seasons.Start.Date).Days + 1));
    }

    private async Task DeliverAsync(Clear clear)
    {
        foreach (var (role, goods) in clear.Personal.Where(p => !clear.Delivered.Contains(p.Key)).ToArray())
        {
            var s = _sessions.ByRole(role) is { Instances.GuildChallenge: not null } found ? found : null;
            if (s == null) continue; // durable earned entitlement is delivered on next login, even after leaving the guild
            using (await CharacterService.Lock(s))
            {
                if (s.Role?.Id != role) continue;
                var next = new PersonalState { Granted = new(Personal(s).Granted) };
                string key = Claim(clear.Season, clear.Cycle, clear.Stage);
                bool claimed = next.Granted.ContainsKey(key);
                if (!claimed) next.Granted[key] = clear.Difficulty;
                var paid = clear.Delivered.ToHashSet(); paid.Add(role);
                var persisted = JsonSerializer.Deserialize<Clear>(JsonSerializer.SerializeToUtf8Bytes(clear))!;
                persisted.Delivered = paid;
                if (claimed) persisted.Personal[role] = []; // recovery/replay result reports only actual grants
                var granted = await _character.ExchangeLockedAsync(s, new ExchangeRequest
                {
                    Popup = false,
                    Sync = false,
                    BoundGoods = claimed ? [] : goods.Select(g => (g.Entry, g.Count, g.Bind)).ToList(),
                    Persist = tx =>
                    {
                        tx.RoleBlob(role, "guild_challenge", JsonSerializer.SerializeToUtf8Bytes(next));
                        tx.Add(new Ro3Emu.Server.Accounts.Persistence.GuildChallengeClearPlan(persisted));
                        tx.WithEconomy(Envelope(role, "guild-challenge-delivery",
                            $"guild-challenge:deliver:{clear.Id}:{role}", DeliveryEffects(role, goods, claimed)));
                    },
                    Committed = () => { s.Instances.GuildChallenge = next; clear.Delivered = paid; clear.Personal = persisted.Personal; },
                    AsyncCommit = true,
                });
                if (granted == null) throw new InvalidOperationException("Guild Challenge personal award refused");
            }
            await _character.ItemsChangedAsync(s, stats: false);
        }
        if (!clear.AuctionPublished)
        {
            string completion = CompletionKey(clear);
            int result = await _auctions.PublishGuildChallengeAsync(completion, clear.Guild, clear.Challenge, clear.Stage,
                [.. clear.Personal.Keys], committedParticipants: true, rewardPlayBook: clear.PlayBook, rewardOpenDay: clear.OpenDay);
            if (result != 0) { _log.LogWarning("Guild Challenge auction {Clear} deferred: {Result}", clear.Id, result); return; }
            string prefix = $"guild:challenge:{clear.Guild}:{clear.Challenge}:{clear.Stage}:{completion}:";
            clear.AuctionEntries = [.. _auctionStore.Items().Where(i => i.SourceKey.StartsWith(prefix, StringComparison.Ordinal)).Select(i => i.Entry)];
            clear.AuctionPublished = true;
            // One source per stage, preserving repeated entry IDs representing distinct auction lots.
            var occurrenceEntries = _store.Clears(clear.Guild, clear.Season, clear.Cycle)
                .Where(c => c.Id != clear.Id).Append(clear).Where(c => c.AuctionPublished).GroupBy(CompletionKey)
                .SelectMany(g => g.First().AuctionEntries).ToList();
            var transaction = _roles.NewTransaction();
            _store.EnlistClear(clear, transaction);
            var state = _store.Load(clear.Guild);
            if (state.Cycle == clear.Cycle && state.Season == clear.Season)
            {
                state.AuctionEntries = occurrenceEntries;
                _store.EnlistState(clear.Guild, state, transaction);
            }
            long actor = clear.Personal.Keys.FirstOrDefault();
            transaction.WithEconomy(Envelope(actor, "guild-challenge-auction-published",
                "guild-challenge:auction:" + clear.Id, []));
            await _roles.CommitAsync(transaction, "guild-challenge/auction-published");
        }
    }

    private async Task BroadcastAsync(long guild)
    {
        foreach (var s in _sessions.All().Where(s => s.Role != null && Guild(s)?.Id == guild))
            try { await s.SendGameAsync(Notify, Snapshot(s)); }
            catch (Exception e) { _log.LogWarning(e, "Guild Challenge sync failed for {Role}", s.Role?.Id); }
    }

    private bool _recoveryRequested;
    /// <summary>Queue one recovery after the current operation; repeated requests before it runs coalesce.</summary>
    private void RequestRecovery()
    {
        if (_recoveryRequested) return;
        _recoveryRequested = true;
        _loop.PostRuntime(async () => { _recoveryRequested = false; await RecoverAsync(); }, "guild challenge recovery request");
    }

    internal async Task RecoverAsync()
    {
        // Realm only while a committed clear is still undelivered (rare); the check reads off the loop. Every
        // login requested this recovery, and as Realm it waited behind owned work for up to 16 s (S3).
        if ((await _store.PendingAsync()).Count == 0) return;
        // Realm covers the clear journal, offline recipients and the still-shared auction publisher.
        using var ownerScope = _loop.Owners is { } owners
            ? await owners.EnterAsync("guild challenge recovery", ReservationKey.Realm) : null;
        await _gate.WaitAsync();
        try
        {
            foreach (var clear in _store.Pending())
                try { await DeliverAsync(clear); }
                catch (Exception e) { _log.LogError(e, "Guild Challenge clear {Clear} remains pending", clear.Id); }
        }
        finally { _gate.Release(); }
    }

    /// <summary>Explicit GM test aid. Overrides only activity 125, in memory; never unlocks difficulty or grants rewards.</summary>
    public async Task TestWindowAsync(bool open)
    {
        if (open)
        {
            if (_testCycle == null && _schedule.IsOpen(Activity)) return; // the real occurrence is already open; never replace it
            // A disjoint persisted identity prevents a Friday test clear from consuming next Sunday's event.
            _testCycle ??= -_roles.AllocateInstanceId();
            _schedule.TestWindows[Activity] = new(Now, Now + 90 * 60);
        }
        else
        {
            // Close the test occurrence first (including when the real event happens to be open now).
            _schedule.TestWindows[Activity] = new(Now - 2, Now - 1);
            foreach (var a in _runs.Values.Where(a => !a.Settled && !a.Room.Closed && RunOf(a)!.Cycle < 0).ToArray())
                await _dungeons.StopGuildChallengeAsync(a);
            _testCycle = null;
            _schedule.TestWindows.Remove(Activity);
        }
        // Not bots: the daily reconcile would roll a sleeping bot's day over outside DailyActivityService.Tick's paced reset.
        await RoleFanout.EachAsync(_sessions.Players().Where(s => s.Role != null && s.Activities.DailyReady), async s =>
        {
            await _daily.SyncEventsAsync(s);
            if (Guild(s) is { } guild) await EnsureStateAsync(guild.Id, s.Role!.Id);
            await s.SendGameAsync(Notify, Snapshot(s));
        });
    }

    private bool TestWindowExpired => _testCycle != null && _schedule.TestWindows.TryGetValue(Activity, out var test) && Now >= test.End;
    private DungeonService.Attempt[] RunsToStop() => [.. _runs.Values.Where(a => !a.Settled && !a.Room.Closed
        && (Now >= RunOf(a)!.End || !_schedule.IsOpen(Activity)
            || a.SeasonId != _seasons.SeasonId || a.PlayBook != _seasons.PlayBook))];

    public void Tick(GameTime time)
    {
        if (_sweeping || Now == _lastSweep) return;
        _lastSweep = Now;
        // A Realm operation only when a run must stop or the test window closed; the five-second recovery
        // takes Realm only with a pending clear. As one Realm operation every second it waited up to 16 s (S3).
        bool stop = TestWindowExpired || RunsToStop().Length != 0, recover = Now % 5 == 0;
        if (!stop && !recover) return;
        _sweeping = true;
        _loop.PostRuntime(async () =>
        {
            try
            {
                if (stop)
                {
                    using var scope = _loop.Owners is { } owners
                        ? await owners.EnterAsync("guild challenge sweep", ReservationKey.Realm) : null;
                    if (TestWindowExpired) await TestWindowAsync(false);
                    foreach (var a in RunsToStop()) await _dungeons.StopGuildChallengeAsync(a);
                }
                if (recover) await RecoverAsync();
            }
            finally { _sweeping = false; }
        }, "guild challenge sweep");
    }
}
