using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Field Bonus Time: 5035 and the OnHook panel's 434xx requests (LC_DAL_OnHook).
/// PublicParamConfig supplies the daily 60 minutes, 180 minute cap, 05:00 reset and ten-second kill monitor;
/// Localization_en 10960000077 proves suspension, dungeon exclusion and MVP aggro exclusion.
/// Bonus Time follows field kills, not the client's auto battle switch (10960000077: "After Enable Bonus Time, Killing Monsters in the Field");
/// only ordinary field kills with granted drops renew the monitor.
/// NPCConfig._iDrop uses environment 0 for reduced rewards and 1 for qualified Bonus Time (inferred);
/// _iNormalDrop remains additive under its own configured conditions.
/// No offline reward formula is present in the current schema; 43405 refuses without granting phantom loot.
/// </summary>
public sealed partial class WildAfkService : IShardTicker
{
    public const uint Sync = 5035, Info = 43401, Notify = 43402, SaveCharge = 43403, Collection = 43404,
        OfflineReward = 43405, Magnification = 43406, DungeonStart = 43408, Start = 43409, Pause = 43410,
        Snapshot = 43411, SuspendReason = 43412;
    public const int Function = 18; // FunctionConfig: Bonus Time / OnHook

    private readonly GameData _data;
    private readonly RoleStore _roles;
    private readonly FunctionService _functions;
    private readonly TaskService _tasks;
    private readonly DailyActivityService _daily;
    private readonly ServerOptions _options;
    private readonly World _world;
    private readonly GameLoop _loop;
    private readonly Persistence.WildAfkPersistence _lazySave;

    /// <summary>Durable dataset and reset/accounting metadata; clock anchors and the UI power-saving flag are session-only.</summary>
    public sealed class State
    {
        public byte[] Data { get => Info.ToByteArray(); set => Info = DBWildAFKInfo.Parser.ParseFrom(value); }
        public long DailyEpoch { get; set; }
        public long ConsumedTodaySeconds { get; set; }
        public long RemainderMs { get; set; }
        public long LastToggleMs { get; set; }
        public Dictionary<int, long> TotalDrops { get; set; } = [];
        [JsonIgnore] public DBWildAFKInfo Info { get; set; } = new();
        [JsonIgnore] public long AccountedAtMs { get; set; }
        [JsonIgnore] public long LastKillAtMs { get; set; }
        [JsonIgnore] public bool PowerSaving { get; set; }
        [JsonIgnore] public string LastReason { get; set; } = "";
        /// <summary>The tick slot this state's once-a-second reconcile was last served in (SessionPhases); MinValue
        /// until a loop first sees it.</summary>
        [JsonIgnore] public long SecondSlot { get; set; } = long.MinValue;
        /// <summary>A ticker reconcile is posted and has not finished; the next second skips this state.</summary>
        [JsonIgnore] internal bool ReconcilePending { get; set; }
        /// <summary>The bytes last written to the role row; an identical state is not written again.</summary>
        [JsonIgnore] public byte[]? Persisted { get; set; }
        /// <summary>The bytes last handed to the lazy save (WildAfkPersistence), not necessarily on disk yet.</summary>
        [JsonIgnore] public byte[]? LazyMarked { get; set; }
        /// <summary>Field kill records staged into parent rewards that have neither committed nor been reset, and when the
        /// last one was staged (loop ms). Lazy clock writes wait for them (WildAfkPersistence).</summary>
        [JsonIgnore] public int KillsStaged { get; set; }
        [JsonIgnore] public long KillStagedAtMs { get; set; }
        /// <summary>A kill is waiting for an in-flight lazy write before it stages: no new lazy write starts until then.</summary>
        [JsonIgnore] public long KillSettlingUntilMs { get; set; }
        /// <summary>A daily reset will write the whole state: no lazy write starts until it commits or rolls back.</summary>
        [JsonIgnore] public long ResetHoldUntilMs { get; set; }
        /// <summary>A durable checkpoint is committing: no lazy write starts until it ends (it would race its revision).</summary>
        [JsonIgnore] public bool CheckpointInFlight { get; set; }
        /// <summary>The 5035 body this session last synced; an identical one is not diffed again.</summary>
        [JsonIgnore] public byte[]? SyncedInfo { get; set; }
        [JsonIgnore] public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    public WildAfkService(GameData data, RoleStore roles, FunctionService functions, TaskService tasks, DailyActivityService daily,
        World world, GameLoop loop, SceneService scene, CombatService combat, RewardService rewards,
        Persistence.WildAfkPersistence lazySave, Microsoft.Extensions.Options.IOptions<ServerOptions> options)
    {
        _options = options.Value;
        this._lazySave = lazySave;
        this._data = data;
        this._roles = roles;
        this._functions = functions;
        this._tasks = tasks;
        this._daily = daily;
        this._world = world;
        this._loop = loop;
        _mvpTargets = new(loop, () => new());
        scene.Leaving.Subscribe(s => SuspendAsync(s));
        scene.Loaded.Subscribe(s => ReconcileAsync(s));
        combat.PlayerDied.Subscribe(s => SuspendAsync(s));
        rewards.QualifiesForBonus = BeforeKillAsync;
        rewards.IsFieldAutoBattle = IsFieldAutoBattle;
        rewards.StageAfkKill = StageAfkKill;
        rewards.BeforeAfkKill = SettleLazyClockAsync;
        rewards.KillDropsGranted.Subscribe(DropsGrantedAsync);
        rewards.PartyShareGranted.Subscribe(PartyShareGrantedAsync);
        daily.BeforeReset = BeforeDailyResetAsync;
        daily.PlanAfkRollover = PlanDailyRollover;
    }
    private long DailySeconds => (Data.Config.PublicParams.Of(_data).OnHookDailyFightTime ?? 60) * 60;
    /// <summary>OnHookFightTimeLimit; with Ro3Emu:WeeklyActivity (not original) <see cref="WeeklyCapDays"/> daily allowances
    /// (inferred: the weekly client shows 420 minutes a week, 7 x 60, and a cap of 840).</summary>
    private long CapSeconds => _daily.WeeklyActivity ? WeeklyCapDays * DailySeconds
        : (Data.Config.PublicParams.Of(_data).OnHookFightTimeLimit ?? 180) * 60;
    private const int WeeklyCapDays = 2 * DailyActivityService.DaysPerWeek;
    private long MonitorMs => (Data.Config.PublicParams.Of(_data).OnHookConditionMonito ?? 10) * 1000;
    private long Now => _loop.NowMs;
    // A queued operation may acquire the old role's gate after logout or a role switch replaced this state.
    private static bool Owns(GameSession s, State state) => s.Role != null && ReferenceEquals(s.Activities.WildAfk, state);
    private async Task<LegacyOwnerScope?> EnterStateScopeAsync(GameSession s, State state, string origin)
    {
        long? role = s.Role?.Id;
        if (role is null || !Owns(s, state)) return null;
        if (_loop.Owners is not { } owners) return null;
        var scope = await owners.EnterAsync("wild-afk/" + origin, [ReservationKey.Role(role.Value)]);
        if (s.Role?.Id != role || !Owns(s, state)) { scope.Dispose(); return null; }
        try { if (s.Owner is { } owner) scope.Context.Pin(owner); }
        catch { scope.Dispose(); throw; }
        return scope;
    }
    private bool Unlocked(GameSession s) => s.Progress != null && _functions.IsOpen(s, Function);
    /// <summary>
    /// The maps the OnHook panel recommends monsters on (OnHookMonsterRecommendConfig._iMapID). Pharos Lighthouse (10537) has _iSceneType 0 like the towns, yet the
    /// panel recommends six of its monsters, so it is a hunting field for Bonus Time (inferred). Every other listed map is a field (1) or a cave (6).
    /// </summary>
    private HashSet<long> RecommendedMaps => _recommendedMaps ??= [.. Data.Config.OnHookMonsterRecommendConfig.All(_data).SelectMany(r => r.MapId)];
    private HashSet<long>? _recommendedMaps;

    /// <summary>Where Bonus Time runs: fields, caves beside them (enum_SceneType 6: the level 34-45 hunting maps), and Pharos. Private and dungeon maps never qualify.</summary>
    private bool Field(GameSession s) => s.InstanceId == 0 && _data.Row("MapConfig", s.SceneEntry) is { } map
        && GameData.Int(map, "_iSceneType") switch
        {
            1 or 6 => true,
            0 => RecommendedMaps.Contains(s.SceneEntry),
            _ => false,
        };

    /// <summary>Where 43409 may turn it back on: those and the towns (scene type 0). Localization_en 10960000077 refuses only "Dungeons and similar Locations", and the
    /// switch already stays on, suspended, when a player walks from a field into town, so refusing a town left a stopped switch off (inferred). It runs only on a <see cref="Field"/>.</summary>
    private bool Startable(GameSession s) => Field(s) || s.InstanceId == 0 && _data.Row("MapConfig", s.SceneEntry) is { } map && GameData.Int(map, "_iSceneType") == 0;
    // Shared by exploration note drops and the Valhalla statue. Bonus Time selects the loot table independently.
    internal bool IsFieldAutoBattle(GameSession s, MonsterUnit monster) =>
        s.Activities.WildAfk != null && s.Combat.AutoBattle && !s.Dead && !s.SceneLoading && s.WorldScene == monster.WorldScene
        && Unlocked(s) && Field(s) && Ordinary(monster);

    private bool Ordinary(MonsterUnit monster) => _data.Row("NPCConfig", monster.Template.NpcId) is { } npc
        && GameData.Int(npc, "_iWildMonsters") == 1 && GameData.Int(npc, "_iNPCSubType") is 1 or 2;
    // Only the player's own map: this runs every second per auto-battling player and several times per kill, and each call
    // walked every unit of the map (about a quarter of the loop's working time at 200 players). The players an MVP or boss targets are
    // collected once per map per tick instead: a target taken within the same 50 ms tick counts from the next one.
    // A reconcile posted on the player's loop can run after the player left for a map of another loop: that map's targets
    // are its own loop's (read from here they raced its ticks, a soak 17.12), and the next second's reconcile runs there.
    internal bool MvpAggro(GameSession s) => (_loop.Shards is not { Enabled: true } shards || shards.Current == shards.ShardOf(s.WorldScene))
        && MvpTargets(s.WorldScene).Contains(s);

    // Cleared when the tick moves on, so a set never keeps a session (or a map nobody visits) past its tick. Kept by the
    // loop of each map (stage E1.3): a loop walks only its own maps' units.
    private sealed class MvpTargetCache
    {
        public readonly Dictionary<long, IReadOnlySet<GameSession>> Scenes = [];
        public long Tick = -1;
    }

    private readonly ShardLocal<MvpTargetCache> _mvpTargets;
    private static readonly IReadOnlySet<GameSession> NoMvpTargets = System.Collections.Frozen.FrozenSet<GameSession>.Empty;

    private IReadOnlySet<GameSession> MvpTargets(long scene)
    {
        var cache = _mvpTargets.ForMap(scene);
        long tick = _loop.TickSerial;
        if (tick != cache.Tick) { cache.Scenes.Clear(); cache.Tick = tick; }
        if (cache.Scenes.TryGetValue(scene, out var known)) return known;
        HashSet<GameSession>? targets = null;
        foreach (var unit in _world.UnitsIn(scene))
            if (unit is MonsterUnit { Dead: false, Returning: false, Target: GameSession target } m && m.WorldScene == scene
                && IsMvp(m.Template.NpcId))
                (targets ??= []).Add(target);
        return cache.Scenes[scene] = targets ?? NoMvpTargets;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> _mvpNpcs = new();

    private bool IsMvp(int npcId) => _mvpNpcs.TryGetValue(npcId, out bool mvp) ? mvp
        : _mvpNpcs.GetOrAdd(npcId, Data.Config.NPCConfig.Get(_data, npcId) is { NPCSubType: 3 or 4 });

    /// <summary>The game's own zone (the loop clock's), as the daily reset (DailyActivityService) reads it.</summary>
    private TimeZoneInfo Zone => _loop.Time.LocalTimeZone;
    private DateTime LocalDate(long unixSeconds) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(unixSeconds), Zone).Date;

    private long Epoch(long nowMs)
    {
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(nowMs), Zone).DateTime;
        var day = local.AddHours(-(Data.Config.PublicParams.Of(_data).OnHookDailyRefreshTime ?? 5)).Date.AddHours((Data.Config.PublicParams.Of(_data).OnHookDailyRefreshTime ?? 5));
        return GameCalendar.ToUnixSeconds(day, Zone);
    }

    /// <summary>Before quest login: persisted seconds, rollover and a safe full 5035 even for a locked new role.</summary>
    public void Load(GameSession s)
    {
        var saved = _roles.LoadWildAfk(s.Role!.Id);
        var state = saved == null ? new State() : JsonSerializer.Deserialize<State>(saved) ?? new State();
        s.Activities.WildAfk = state;
        s.Combat.AutoBattle = false;
        long now = Now;
        if (!state.Info.IsInit)
        {
            state.Info.IsInit = true;
            state.Info.HighMultiplierTimeSeconds = DailySeconds;
            state.Info.IsHighMagnification = true; // daily auto-enable: UIWords 37014 (initial default inferred).
            state.DailyEpoch = Epoch(now);
        }
        var dailyBytes = _roles.LoadDaily(s.Role.Id);
        var oldDaily = dailyBytes == null ? null : JsonSerializer.Deserialize<DailyActivityService.DailyState>(dailyBytes);
        var oldRows = oldDaily == null ? null : DBDailyActivityInfo.Parser.ParseFrom(oldDaily.Rows);
        var questBytes = _roles.LoadTasks(s.Role.Id);
        var oldQuests = questBytes == null ? null : DBTaskInfo.Parser.ParseFrom(questBytes);
        if (!PendingDailyAward(state, oldDaily, oldQuests, oldRows)) Restore(state, now);
        state.Info.IsSuspended = state.Info.IsHighMagnification;
        state.AccountedAtMs = now;
        state.LastKillAtMs = 0; // Never charge disconnected time or reuse a previous role's activity.
        Save(s);
    }

    public async Task LoginAsync(GameSession s)
    {
        await SyncAsync(s);
        await ArmEndNoticeAsync(s);
    }

    /// <summary>
    /// Lets the client show "Bonus Time used up" (UIWords 37116, enum_OnHookTipsID.End) when running Bonus Time runs
    /// out. UI_Sys_Main_MainMenuHintWidgetCtrl.OnRefreshOnHookTime shows it as the clock reaches 0 only while the asset
    /// StartHighHook holds End, and only LC_DAL_OnHook.OnWildAFKInfoUpdate sets it, from a 5035 change carrying
    /// isHighMagnification true: the full 5035 (_onProcessWildAFKInfo) and the 43409 reply (OnProcessStartHighMagnification)
    /// do not, and this server sends 5035 whole at login and after a toggle. LC_PbHelper applies a present scalar of a
    /// change without comparing it, so a change carrying the value the client already has arms it. (inferred) Sent after
    /// each of those full syncs while Bonus Time is on; it also arms the 30-minute tip (37115, Total) the same flag holds.
    /// </summary>
    private static async Task ArmEndNoticeAsync(GameSession s)
    {
        var info = s.Activities.WildAfk!.Info;
        if (!info.IsHighMagnification || s.Synced.GetValueOrDefault(Sync) is not DBWildAFKInfo sent) return;
        var unarmed = sent.Clone();
        unarmed.IsHighMagnification = false;
        s.Synced[Sync] = unarmed; // the change then carries isHighMagnification alone
        await CharacterService.SyncAsync(s, Sync, info.Clone());
    }
    /// <summary>
    /// Writes the persisted part of the AFK state when it changed. The per-second reconcile of an idle role produced
    /// the same bytes every time (AccountedAtMs is not persisted) and still committed them: one durable UPDATE per
    /// eligible role per second.
    /// </summary>
    /// <param name="lazy">Only the running clock moved (the tick's reconcile): mark the lazy part instead of a durable write.
    /// Anything else is written at once and is a barrier for the lazy part.</param>
    private void Save(GameSession s, bool lazy = false)
    {
        // A failed field checkpoint abandoned this role's state: it reloads from SQL, nothing of it is saved now.
        if (s.FieldGains is { Abandoned: true }) return;
        var state = s.Activities.WildAfk!;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state);
        if (lazy)
        {
            if ((state.LazyMarked ?? state.Persisted) is { } seen && seen.AsSpan().SequenceEqual(bytes)) return;
            state.LazyMarked = bytes;
            _lazySave.MarkDirty(s, urgent: false);
            return;
        }
        // Compared with the last durable write only: a lazily marked value may not be on disk yet.
        if (state.Persisted is { } last && last.AsSpan().SequenceEqual(bytes) && !_lazySave.IsDirty(s)) return;
        _roles.SaveWildAfk(s.Role!.Id, bytes);
        state.Persisted = bytes;
        state.LazyMarked = null;
        _lazySave.Persisted(s);
    }

    private async Task SyncAsync(GameSession s)
    {
        var state = s.Activities.WildAfk!;
        var bytes = state.Info.ToByteArray();
        if (state.SyncedInfo is { } last && last.AsSpan().SequenceEqual(bytes)) return; // the diff would be empty
        await CharacterService.SyncAsync(s, Sync, state.Info.Clone());
        state.SyncedInfo = bytes;
    }

    /// <summary>Calendar-day catch-up (not 86400-second division, so local DST cannot skip a reset).</summary>
    private bool Restore(State state, long now)
    {
        long epoch = Epoch(now);
        if (epoch <= state.DailyEpoch) return false;
        var previous = LocalDate(state.DailyEpoch);
        var current = LocalDate(epoch);
        long days = Math.Max(1, (current - previous).Days);
        // Ro3Emu:BonusTimeKeepsSwitchOff (not original): a switch the player turned off with time left stays off; one
        // that is off because the time ran out is turned on as UIWords 37014 says.
        bool stayOff = _options.BonusTimeKeepsSwitchOff && !state.Info.IsHighMagnification && state.Info.HighMultiplierTimeSeconds > 0;
        state.Info.HighMultiplierTimeSeconds = Math.Min(CapSeconds, state.Info.HighMultiplierTimeSeconds + days * DailySeconds);
        state.Info.TodayKillCount = 0;
        state.ConsumedTodaySeconds = 0;
        state.Info.IsHighMagnification = !stayOff;
        state.Info.IsSuspended = !stayOff;
        state.DailyEpoch = epoch;
        // Cumulative snapshots must not go backwards when old dated records are pruned (IncomeWidget subtracts them).
        int keep = (int)Math.Max(1, (Data.Config.PublicParams.Of(_data).OnHookRecordLimit ?? 8));
        foreach (long key in state.Info.DailyDropRecords.Keys.OrderDescending().Skip(keep).ToArray()) state.Info.DailyDropRecords.Remove(key);
        return true;
    }

    private string InactiveReason(GameSession s, long now)
    {
        if (!Unlocked(s) || !Field(s) || s.SceneLoading || s.Dead) return "";
        if (MvpAggro(s)) return "MvpHate"; // enum_OnHookSuspendReason, localized by LC_DAL_OnHook.
        if (s.Activities.WildAfk!.LastKillAtMs == 0 || now >= s.Activities.WildAfk.LastKillAtMs + MonitorMs) return "NoKillTimeout";
        return "active";
    }

    /// <summary>
    /// Settle elapsed eligible milliseconds once, capped at the kill-monitor deadline. Fractional seconds survive
    /// pause/relogin; requests cannot create free time by toggling. A backwards wall-clock correction costs zero.
    /// (inferred) sumHighMultiplierTime is lifetime consumed seconds; daily tracking uses its own reset counter.
    /// </summary>
    private async Task ReconcileCoreAsync(GameSession s, long now, bool forceSuspended = false, bool publish = true)
    {
        var state = s.Activities.WildAfk!;
        var info = state.Info;
        long consumed = 0;
        bool running = info.IsHighMagnification && !info.IsSuspended;
        // Settle the old day's eligible interval before adding the new allowance, even if the loop crossed 05:00.
        bool reset = Epoch(now) > state.DailyEpoch;
        if (reset && publish && s.Activities.DailyReady) await _daily.ReconcileAsync(s);
        info = state.Info; // a committed daily reset installed the new day's info (PlanDailyRollover); running stays as it was
        if (reset && running) ConsumeUntil(state, Math.Min(now, Epoch(now) * 1000));
        if (reset && !publish && PendingDailyAward(state, s.Activities.Daily, s.Tasks, s.Activities.DailyRows))
        {
            info.IsSuspended = info.IsHighMagnification;
            Save(s); // disconnected: preserve the ending period until login can settle its held award
            return;
        }
        // Stage C3: the ending day's deferred kill records are written before the new day replaces them.
        if (reset && publish && s.FieldGains?.Parts.ContainsKey("wild_afk") == true) await FieldGainsService.FlushNowAsync(s);
        if (reset)
        {
            Restore(state, now);
            state.AccountedAtMs = Math.Max(state.AccountedAtMs, state.DailyEpoch * 1000);
        }
        long minute = state.ConsumedTodaySeconds / 60;
        if (running) consumed = ConsumeUntil(state, now);
        state.AccountedAtMs = Math.Max(state.AccountedAtMs, now);
        if (info.HighMultiplierTimeSeconds <= 0)
        {
            info.HighMultiplierTimeSeconds = 0;
            info.IsHighMagnification = false;
            state.RemainderMs = 0;
        }
        string reason = forceSuspended ? "" : InactiveReason(s, now);
        bool wasSuspended = info.IsSuspended;
        info.IsSuspended = info.IsHighMagnification && reason != "active";
        if (info.IsSuspended && !wasSuspended) info.HighMultiplierPausedAt = now / 1000;
        // A reconcile is lazy, whoever asks for it (the tick, a kill, a query), also when it pauses or resumes the clock
        // (no kill for 10 s, auto battle off, death, leaving the map): durable writes there made field kills and each farming
        // player's pauses wait on SQLite on the loop (#484). A crash loses at most the part's interval, as for the running
        // clock. Durable: the daily reset, the end of Bonus Time, and leaving the world (publish false); toggles and snapshots
        // save on their own.
        bool exhausted = running && !info.IsHighMagnification;
        // The daily reset and the end of Bonus Time are durable before they are shown, but the loop does not wait on
        // SQLite for them: every online player crosses 05:00 at once. Leaving the world stays a synchronous barrier.
        if (publish && (reset || exhausted)) await CheckpointAsync(s, state);
        else Save(s, lazy: publish);
        if (!publish) return; // Disconnected sockets must not interrupt durable accounting or world cleanup.
        if (consumed > 0) await _tasks.OnBonusTimeConsumedAsync(s, consumed); // Connect target 106014
        // (inferred) The [106901] quests (500130 [106901,3600], 386060 [106901,300]) need and show whole minutes. Settling
        // every consumed second wrote the quest blob and sent 5027 once a second for each player with Bonus Time running.
        if ((reset || state.ConsumedTodaySeconds / 60 != minute || PendingDailyAward(state, s.Activities.Daily, s.Tasks, s.Activities.DailyRows))
            && s.Tasks != null && s.Activities.DailyReady) await _tasks.RefreshAsync(s);
        await SyncAsync(s);
        if (info.IsSuspended && reason.Length > 0 && reason != state.LastReason)
            await s.SendGameAsync(SuspendReason, new SuspendReasonRes { Reason = reason });
        state.LastReason = reason;
    }

    /// <summary>
    /// Called with TaskLock before the old quest is discarded. Mutate the clock synchronously on GameLoop;
    /// taking the AFK gate here would invert AFK->Task lock order. The award still uses the normal quest transaction.
    /// </summary>
    private async Task<bool> BeforeDailyResetAsync(GameSession s, long boundary)
    {
        if (s.Activities.WildAfk is not { } state || !Owns(s, state) || state.DailyEpoch != s.Activities.Daily?.DailyEpoch) return true;
        // No lazy write starts until the reset commits or rolls back (or the bound passes), and one already submitted
        // settles first, so neither the checkpoint below nor the reset has to overtake it with a synchronous write.
        state.ResetHoldUntilMs = Now + ResetHoldMs;
        try
        {
            for (int round = 0; round < 3 && _lazySave.InFlight(s); round++)
                try { await _lazySave.WhenSettled(s).WaitAsync(SettleLimit); }
                catch (TimeoutException) { break; }
            if (!Owns(s, state)) return true;
            if (state.Info.IsHighMagnification && !state.Info.IsSuspended && state.AccountedAtMs < boundary * 1000)
                ConsumeUntil(state, boundary * 1000);
            // The old period's durable checkpoint, before the award that may depend on it (3600 s used): written without the
            // loop waiting on it. Every online player resets at once, and a synchronous write each stalled the loop.
            await CheckpointAsync(s, state);
            if (PendingDailyAward(state, s.Activities.Daily, s.Tasks, s.Activities.DailyRows)) await _tasks.SettleOwnerProgressCoreAsync(s);
            if (!Owns(s, state)) return true;
            if (!PendingDailyAward(state, s.Activities.Daily, s.Tasks, s.Activities.DailyRows)) return true;
        }
        catch
        {
            state.ResetHoldUntilMs = 0; // no reset follows a failed settlement: the lazy part may write again
            throw;
        }
        state.ResetHoldUntilMs = 0;
        return false;
    }

    /// <summary>A durable write of the state through an owned transaction (the loop does not wait on SQLite); the state
    /// is marked saved once it committed. A write still in flight is overtaken synchronously, as Save does.</summary>
    private async Task CheckpointAsync(GameSession s, State state)
    {
        // Stage C3: deferred kills' records are in the state; the role's field checkpoint writes it with them, now (it is
        // the only write of the part admitted until then).
        if (s.FieldGains?.Parts.ContainsKey("wild_afk") == true) { await FieldGainsService.FlushNowAsync(s); return; }
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state);
        if (state.Persisted is { } last && last.AsSpan().SequenceEqual(bytes) && !_lazySave.IsDirty(s)) return;
        if (_lazySave.InFlight(s) || s.Role is not { } role) { Save(s); return; }
        long version = _lazySave.Version(s), capturedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var save = _roles.NewTransaction();
        save.RoleBlob(role.Id, "wild_afk", bytes);
        state.CheckpointInFlight = true;
        try
        {
            await _roles.CommitAsync(save, "role/wild-afk", _ =>
            {
                if (!Owns(s, state)) return;
                state.Persisted = bytes;
                state.LazyMarked = null;
                _lazySave.PersistedUpTo(s, version, capturedAt);
            });
        }
        finally { state.CheckpointInFlight = false; }
    }

    /// <summary>(inferred; server tuning) How long a daily reset may hold the lazy clock writes if it never ends.</summary>
    private const long ResetHoldMs = 60_000;

    /// <summary>
    /// The daily reset command (DailyActivityService, TaskLock held under the role's scope; the AFK gate is not
    /// taken: AFK operations take AFK gate -> TaskLock, so the reverse order may only touch state, never the gate).
    /// The old interval was settled by <see cref="BeforeDailyResetAsync"/>; this restores the new day's allowance
    /// in memory and returns the bytes the reset transaction persists, with the undo for a failed commit.
    /// </summary>
    internal (byte[] Bytes, Action Committed, Action Rollback)? PlanDailyRollover(GameSession s)
    {
        if (s.Activities.WildAfk is not { } state || !Owns(s, state)) return null;
        // A lazy capture must not write the planned state before the reset commits, nor hide an unsaved clock from it.
        // BeforeDailyResetAsync checkpointed the clock and holds the lazy writes, so this rarely writes.
        if (_lazySave.IsDirty(s)) Save(s);
        // The new day is built on a copy and becomes the session's state only once the reset committed: a lazy capture
        // can never see an uncommitted new day, and a failed reset leaves the old period as it was.
        var next = JsonSerializer.Deserialize<State>(JsonSerializer.SerializeToUtf8Bytes(state))!;
        next.AccountedAtMs = state.AccountedAtMs;
        if (Restore(next, Now)) next.AccountedAtMs = Math.Max(next.AccountedAtMs, next.DailyEpoch * 1000);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        void Install()
        {
            state.Info = next.Info;
            state.DailyEpoch = next.DailyEpoch;
            state.ConsumedTodaySeconds = next.ConsumedTodaySeconds;
            state.RemainderMs = next.RemainderMs;
            state.LastToggleMs = next.LastToggleMs;
            state.TotalDrops = next.TotalDrops;
            state.AccountedAtMs = next.AccountedAtMs;
            state.ResetHoldUntilMs = 0;
        }
        if (state.Persisted is { } last && last.AsSpan().SequenceEqual(bytes)) { Install(); return null; }
        state.ResetHoldUntilMs = Now + ResetHoldMs; // until the commit or the rollback below
        return (bytes, () =>
        {
            Install();
            state.Persisted = bytes;
            state.LazyMarked = null;
        }, () => state.ResetHoldUntilMs = 0);
    }

    /// <summary>Daily row 106 is one 500130 delivery for [106901,3600]; held awards must not expire.</summary>
    internal static bool PendingDailyAward(State? afk, DailyActivityService.DailyState? daily,
        DBTaskInfo? quests, DBDailyActivityInfo? rows) => afk != null && daily?.DailyEpoch == afk.DailyEpoch
        && afk.ConsumedTodaySeconds >= 3600 && quests?.Infos.ContainsKey(500130) == true
        && quests.CompleteTaskNum.GetValueOrDefault(500130) == 0
        && rows?.ActivityData.TryGetValue(106, out var row) == true && row.TaskCompleteTimes == 0;

    private long ConsumeUntil(State state, long end)
    {
        long until = Math.Min(end, state.LastKillAtMs + MonitorMs);
        state.RemainderMs += Math.Max(0, until - state.AccountedAtMs);
        long consumed = Math.Min(state.Info.HighMultiplierTimeSeconds, state.RemainderMs / 1000);
        state.Info.HighMultiplierTimeSeconds -= consumed;
        // Nothing beyond an exhausted allowance may carry into the next day's freshly restored bank.
        state.RemainderMs = state.Info.HighMultiplierTimeSeconds > 0 ? state.RemainderMs % 1000 : 0;
        state.Info.SumHighMultiplierTime += consumed;
        state.ConsumedTodaySeconds += consumed;
        state.AccountedAtMs = Math.Max(state.AccountedAtMs, end);
        return consumed;
    }

    public Task ReconcileAsync(GameSession s) => ReconcileAsync(s, null);

    private async Task ReconcileAsync(GameSession s, Func<bool>? currentTick)
    {
        if (s.Role == null || s.Activities.WildAfk is not { } state) return;
        if (currentTick != null && !currentTick()) return;
        var role = s.Role;
        using var scope = s.Owners is { } owners
            ? await owners.EnterWithGateAsync("wild-afk/reconcile", state.Gate, [ReservationKey.Role(role.Id)]) : null;
        if (scope == null) await state.Gate.WaitAsync();
        try
        {
            if (Owns(s, state) && ReferenceEquals(s.Role, role) && (currentTick == null || currentTick()))
            {
                if (s.Owner is { } owner) scope?.Context.Pin(owner);
                await ReconcileCoreAsync(s, Now);
            }
        }
        finally { state.Gate.Release(); }
    }

    private async Task SuspendAsync(GameSession s)
    {
        if (s.Activities.WildAfk is not { } state || s.Role == null) return;
        using var scope = await EnterStateScopeAsync(s, state, "suspend");
        if (_loop.Owners != null && scope == null) return;
        await state.Gate.WaitAsync();
        try
        {
            if (!Owns(s, state)) return;
            await ReconcileCoreAsync(s, Now, forceSuspended: true);
            state.LastKillAtMs = 0;
        }
        finally { state.Gate.Release(); }
    }

    /// <summary>Disconnect/role-switch: persist the final fraction, with no offline clock or resumed AI.</summary>
    public async Task LeaveAsync(GameSession s)
    {
        if (s.Activities.WildAfk is not { } state) return;
        var role = s.Role;
        using var scope = s.Owners is { } owners && role != null
            ? await owners.EnterWithGateAsync("wild-afk/leave", state.Gate, [ReservationKey.Role(role.Id)]) : null;
        if (scope == null) await state.Gate.WaitAsync();
        bool refused = false;
        try
        {
            if (Owns(s, state) && ReferenceEquals(s.Role, role))
            {
                if (s.Owner is { } owner) scope?.Context.Pin(owner);
                await ReconcileCoreAsync(s, Now, forceSuspended: true, publish: false);
            }
        }
        // A full queue wrote nothing: the state stays for the handover's retry, which would otherwise find nothing to save.
        catch (Exception e) when (Accounts.Persistence.QueueFullPatience.Refused(e)) { refused = true; throw; }
        finally
        {
            if (!refused && ReferenceEquals(s.Activities.WildAfk, state))
            {
                s.Combat.AutoBattle = false;
                s.Activities.WildAfk = null;
            }
            state.Gate.Release();
        }
    }

    /// <summary>31054 SetAutoBattleReq: the client's auto battle switched on or off (ActivitiesMessages, the solo world's bots).</summary>
    public const uint SetAutoBattle = 31054;

    /// <summary>31054 is client AI, no reply. Starting it alone does not manufacture kills or extend the monitor.</summary>
    public async Task SetAutoBattleAsync(GameSession s, bool enabled)
    {
        if (s.Activities.WildAfk is not { } state) return;
        using var scope = await EnterStateScopeAsync(s, state, "auto-battle");
        if (_loop.Owners != null && scope == null) return;
        await state.Gate.WaitAsync();
        try
        {
            if (!Owns(s, state)) return;
            await ReconcileCoreAsync(s, Now);
            s.Combat.AutoBattle = enabled;
            await ReconcileCoreAsync(s, Now);
        }
        finally { state.Gate.Release(); }
    }

    /// <summary>39000 type 5: apply the merged preference after settling the old interval.</summary>
    public async Task SettingsChangedAsync(GameSession s, SettingWildAFKInfo setting)
    {
        if (s.Activities.WildAfk is not { } state) return;
        using var fieldHold = await FieldGainsService.HoldAsync(s); // stage C3: written at once below
        using var scope = await EnterStateScopeAsync(s, state, "settings");
        if (_loop.Owners != null && scope == null) return;
        await state.Gate.WaitAsync();
        try
        {
            if (!Owns(s, state)) return;
            await ReconcileCoreAsync(s, Now);
            if (setting.DisAbleConsumeAFKTime)
            {
                state.Info.IsHighMagnification = false;
                state.Info.IsSuspended = false;
                state.Info.HighMultiplierPausedAt = Now / 1000;
                Save(s);
                await SyncAsync(s);
            }
        }
        finally { state.Gate.Release(); }
    }

    public async Task InfoAsync(GameSession s)
    {
        if (s.Activities.WildAfk is not { } state) return;
        using var scope = await EnterStateScopeAsync(s, state, "info");
        if (_loop.Owners != null && scope == null) return;
        await state.Gate.WaitAsync();
        try
        {
            if (!Owns(s, state)) return;
            await ReconcileCoreAsync(s, Now);
            await s.SendGameAsync(Info, new WildAFKInfoRsp { CurAfkTime = state.Info.HighMultiplierTimeSeconds });
        }
        finally { state.Gate.Release(); }
    }

    /// <summary>43409/43410 (and legacy 43406): ack first, then authoritative 5035 corrects Lua's truthy-result handler.</summary>
    public async Task ToggleAsync(GameSession s, bool enabled, bool legacy = false)
    {
        if (s.Activities.WildAfk is not { } state) return;
        using var fieldHold = await FieldGainsService.HoldAsync(s); // stage C3: written at once below
        using var scope = await EnterStateScopeAsync(s, state, "toggle");
        if (_loop.Owners != null && scope == null) return;
        await state.Gate.WaitAsync();
        try
        {
            if (!Owns(s, state)) return;
            long now = Now;
            await ReconcileCoreAsync(s, now);
            var info = state.Info;
            int error = !Unlocked(s) ? ErrorCodes.FeatureUnavailable
                : enabled && !Startable(s) ? ErrorCodes.AfkDungeon
                : enabled && info.HighMultiplierTimeSeconds <= 0 ? ErrorCodes.AfkTimeEmpty
                : enabled == info.IsHighMagnification ? (enabled ? ErrorCodes.AfkAlreadyActive : ErrorCodes.AfkNotActive)
                : now - state.LastToggleMs < (Data.Config.PublicParams.Of(_data).OnHookPauseButtonCD ?? 1) * 1000 ? ErrorCodes.AfkToggleCooldown : 0;
            if (error == 0)
            {
                state.LastToggleMs = now;
                info.IsHighMagnification = enabled;
                info.IsSuspended = enabled && InactiveReason(s, now) != "active";
                if (!enabled) info.HighMultiplierPausedAt = now / 1000;
                Save(s);
            }
            if (legacy) await s.SendGameAsync(Magnification, new SetHighMagnificationRsp { Result = error, Status = info.IsHighMagnification });
            else if (enabled) await s.SendGameAsync(Start, new StartHighMultiplierTimeRsp { Result = error, RemainingTimeSeconds = info.HighMultiplierTimeSeconds });
            // (inferred) The pause summary reports this day's consumed seconds, not time since the last toggle.
            else await s.SendGameAsync(Pause, new PauseHighMultiplierTimeRsp
            {
                Result = error,
                RemainingTimeSeconds = info.HighMultiplierTimeSeconds, ConsumedTimeSeconds = state.ConsumedTodaySeconds
            });
            // The recovered handlers test `if result` (Lua's 0 is truthy), even on refusals: always correct the asset.
            s.Synced.Remove(Sync);
            await SyncAsync(s);
            if (error == 0 && enabled) await ArmEndNoticeAsync(s);
        }
        finally { state.Gate.Release(); }
    }

    /// <summary>43404 favorites: OnHookMonsterNum slots, real recommended monster ids, exact duplicate/removal errors.</summary>
    public async Task CollectAsync(GameSession s, SetMonsterCollectionReq req)
    {
        if (s.Activities.WildAfk is not { } state) return;
        using var fieldHold = await FieldGainsService.HoldAsync(s); // stage C3: written at once below
        using var scope = await EnterStateScopeAsync(s, state, "collect");
        if (_loop.Owners != null && scope == null) return;
        await state.Gate.WaitAsync();
        try
        {
            if (!Owns(s, state)) return;
            var list = state.Info.MonsterCollection;
            bool exists = list.Contains(req.MonsterId);
            int error = !Unlocked(s) ? ErrorCodes.FeatureUnavailable
                : _data.Row("NPCConfig", req.MonsterId) is not { } npc || GameData.Int(npc, "_iWildMonsters") != 1 ? ErrorCodes.AfkCollectionInvalid
                : req.IsAdd && exists ? ErrorCodes.AfkCollectionExists
                : !req.IsAdd && !exists ? ErrorCodes.AfkCollectionMissing
                : req.IsAdd && list.Count >= (Data.Config.PublicParams.Of(_data).OnHookMonsterNum ?? 7) ? ErrorCodes.AfkCollectionFull : 0;
            if (error == 0)
            {
                if (req.IsAdd) list.Add(req.MonsterId); else list.Remove(req.MonsterId);
                Save(s);
            }
            await s.SendGameAsync(Collection, new SetMonsterCollectionRsp { Result = error, MonsterId = req.MonsterId, IsAdd = req.IsAdd });
            // Same Lua truthiness issue as the timer responses, including rejection of a duplicate/full collection.
            s.Synced.Remove(Sync);
            await SyncAsync(s);
        }
        finally { state.Gate.Release(); }
    }

    /// <summary>43411 rolls cumulative drop totals to the previous snapshot; it never grants items a second time.</summary>
    public async Task SnapshotAsync(GameSession s)
    {
        if (s.Activities.WildAfk is not { } state) return;
        using var fieldHold = await FieldGainsService.HoldAsync(s); // stage C3: written at once below
        using var scope = await EnterStateScopeAsync(s, state, "snapshot");
        if (_loop.Owners != null && scope == null) return;
        await state.Gate.WaitAsync();
        try
        {
            if (!Owns(s, state)) return;
            await ReconcileCoreAsync(s, Now);
            var info = state.Info;
            long now = Now / 1000;
            int error = !Unlocked(s) ? ErrorCodes.FeatureUnavailable
                : info.CurrentSnapshot is { Timestamp: > 0 } snap && now - snap.Timestamp < (Data.Config.PublicParams.Of(_data).OnHookAwardSnapshotCD ?? 5)
                    ? ErrorCodes.Cooldown : 0;
            if (error == 0)
            {
                info.PreviousSnapshot = info.CurrentSnapshot?.Clone() ?? new AFKDropSnapshot();
                info.CurrentSnapshot = new AFKDropSnapshot { Timestamp = now };
                foreach (var (entry, count) in state.TotalDrops) info.CurrentSnapshot.ItemDropCount[entry] = count;
                Save(s);
            }
            await s.SendGameAsync(Snapshot, new GenerateAFKDropSnapshotRsp { Result = error });
            await SyncAsync(s);
        }
        finally { state.Gate.Release(); }
    }

    /// <summary>Called before RewardService rolls: only an active unlocked field kill selects the
    /// configured Bonus Time environment (localization 10960000077; environment mapping inferred).</summary>
    private async Task<bool> BeforeKillAsync(GameSession s, MonsterUnit monster)
    {
        if (!Unlocked(s) || !Field(s) || !Ordinary(monster) || s.Activities.WildAfk is not { } state) return false;
        if (BeforeKillGateForTest is { } beforeGate) await beforeGate();
        // A kill waiting behind an old state's gate must not reserve that role and block
        // its wire role-switch. This first wait only observes readiness; ReconcileAsync
        // acquires the role reservation before its separate mutating gate section.
        var gateWait = state.Gate.WaitAsync();
        KillGateWaitingForTest?.Invoke();
        await gateWait;
        state.Gate.Release();
        if (!Owns(s, state)) return false;
        await ReconcileAsync(s);
        if (!Owns(s, state)) return false; // The old role's kill is obsolete; RewardService also aborts its grant.
        return !s.Dead && !s.SceneLoading && !MvpAggro(s)
            && state.Info.IsHighMagnification && state.Info.HighMultiplierTimeSeconds > 0;
    }

    internal Func<Task>? BeforeKillGateForTest { get; set; }
    internal Action? KillGateWaitingForTest { get; set; }

    /// <summary>Freeze the granted field-kill record under the killer's role reservation and write it
    /// with the parent reward settlement. The already reconciled clock state stays intact, including fractions.</summary>
    /// <summary>Before a kill is staged: let a lazy clock write already submitted finish, on the loop, so the kill does not
    /// have to overtake it with a synchronous durable write (a loop wait on the writer). Once a kill is staged no new lazy
    /// write starts (<see cref="Persistence.WildAfkPersistence"/> holds the part), and staging follows this in the same
    /// continuation, so no tick submits another in between.</summary>
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(5); // (inferred; server tuning)

    private async Task SettleLazyClockAsync(GameSession s, MonsterUnit monster)
    {
        if (s.Activities.WildAfk is not { } state || !Unlocked(s) || !Field(s) || !Ordinary(monster)) return; // StageAfkKill stages nothing
        // No new lazy write starts while the kill waits: the settled write's continuation is queued behind the loop's
        // ticks, and one submitted meanwhile was overtaken by a synchronous durable write in StageAfkKill. With none
        // starting, one round settles or times out, so the hold ends at staging or, for a kill that never stages, by itself.
        if (_lazySave.InFlight(s)) state.KillSettlingUntilMs = Now + (long)SettleLimit.TotalMilliseconds + 1000;
        // Bounded: a write that never settles (a stopping loop) leaves the synchronous overtake in StageAfkKill.
        for (int round = 0; round < 3 && _lazySave.InFlight(s); round++)
            try { await _lazySave.WhenSettled(s).WaitAsync(SettleLimit); }
            catch (TimeoutException) { return; }
    }

    /// <summary>Stage C3: a deferred kill's record stays in memory; the role's field checkpoint writes the state as it then
    /// stands and marks exactly that capture persisted (lazy clock writes are held meanwhile, WildAfkPersistence.Held).</summary>
    private void JournalPart(GameSession s, State state, FieldGainsJournal journal) => journal.Touch(new("wild_afk", () =>
    {
        long version = _lazySave.Version(s), capturedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state);
        return (bytes, () =>
        {
            if (!Owns(s, state)) return;
            state.Persisted = bytes;
            state.LazyMarked = null;
            _lazySave.PersistedUpTo(s, version, capturedAt);
        }
        );
    }));

    private readonly record struct AfkKill(long Day, bool Today, int Npc, int Keep, long At, (int Entry, long Count)[] Drops);

    /// <summary>A field kill's change to an AFK state: applied in place to the live state when the kill joins the field journal
    /// (no copy), or to a copy whose bytes the reward writes (a durable kill). A whole copy per kill, kept as the new live
    /// state, was among the largest gen0 survivors of a 300-player soak.</summary>
    private static void ApplyKill(State target, AfkKill k)
    {
        if (k.Today) target.Info.TodayKillCount++;
        if (!target.Info.DailyDropRecords.TryGetValue(k.Day, out var record))
            target.Info.DailyDropRecords[k.Day] = record = new DailyAFKDropRecord();
        foreach (long key in target.Info.DailyDropRecords.Keys.OrderDescending().Skip(k.Keep).ToArray())
            target.Info.DailyDropRecords.Remove(key);
        record.MonsterKillCount[k.Npc] = record.MonsterKillCount.GetValueOrDefault(k.Npc) + 1;
        target.Info.CurrentSnapshot ??= new AFKDropSnapshot { Timestamp = k.At / 1000 };
        target.Info.PreviousSnapshot ??= new AFKDropSnapshot { Timestamp = k.At / 1000 };
        foreach (var (entry, count) in k.Drops)
        {
            record.ItemDropCount[entry] = checked(record.ItemDropCount.GetValueOrDefault(entry) + count);
            target.TotalDrops[entry] = checked(target.TotalDrops.GetValueOrDefault(entry) + count);
        }
    }

    private void StageAfkKill(GameSession s, MonsterUnit monster, RewardSettlement settlement,
        IReadOnlyList<(int Entry, int Count)> items, long baseExp, long jobExp)
    {
        settlement.ResetAfkStage?.Invoke();
        if (s.Activities.WildAfk is { } settling) settling.KillSettlingUntilMs = 0; // a staged kill holds from here on
        if (s.Activities.WildAfk is not { } state || !Unlocked(s) || !Field(s) || !Ordinary(monster)) return;
        var context = s.Owners?.Current ?? throw new InvalidOperationException("AFK kill record requires its role owner.");
        context.AssertRole(s.Role!.Id);
        context.Pin(s.Owner!);
        // The parent reward guards the stored bytes it reads below. Only a lazy clock write already submitted could change
        // them before the reward commits; that one is overtaken by a durable write now. An unsaved clock that is merely
        // dirty needs no write of its own: it is part of the record written with the reward. (A durable write here on
        // every field kill while Bonus Time runs made each kill wait on SQLite, #484.) The reward awaits an in-flight write
        // first (SettleLazyClockAsync), so this only remains for a write that started meanwhile.
        // Not while the field journal holds the part: the write in flight was overtaken before the journal took it.
        if (_lazySave.InFlight(s) && s.FieldGains?.Parts.ContainsKey("wild_afk") != true) Save(s);
        long at = Now;
        // The record below captures the whole current state: once it commits, every change made so far is durable.
        long version = _lazySave.Version(s), capturedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        long day = Math.Min(state.DailyEpoch, Epoch(at));
        if (day <= 0) throw new InvalidOperationException("AFK kill has no reconciled day.");
        bool today = day == state.DailyEpoch;
        int npc = monster.Template.NpcId, keep = (int)Math.Max(1, Data.Config.PublicParams.Of(_data).OnHookRecordLimit ?? 8);
        var drops = items.Select(x => (x.Entry, Count: (long)x.Count))
            .Concat(baseExp > 0 ? [(100, baseExp)] : [])
            .Concat(jobExp > 0 ? [(101, jobExp)] : []).Where(x => x.Count > 0).ToArray();
        var kill = new AfkKill(day, today, npc, keep, at, drops);
        void Apply(State target) => ApplyKill(target, kill);
        State? next = null;
        byte[]? after = null;
        // Built when the reward writes it: the state as it is then (a superset of what it was at staging) plus this kill.
        byte[] After()
        {
            if (after != null) return after;
            next = JsonSerializer.Deserialize<State>(JsonSerializer.SerializeToUtf8Bytes(state))!;
            Apply(next);
            return after = JsonSerializer.SerializeToUtf8Bytes(next);
        }
        bool renewMonitor = drops.Length > 0 && !MvpAggro(s);
        var priorEnlist = settlement.Enlist;
        var priorApplied = settlement.Applied;
        settlement.Enlist = builder =>
        {
            priorEnlist?.Invoke(builder);
            // The read guards the stored bytes until the commit. They may be older than the session's state (an unsaved
            // clock): every write of the part comes from that state, so `after` contains whatever is stored.
            if (_roles.ReadWildAfk(builder, s.Role.Id) == null)
                throw new InvalidOperationException("AFK kill record has no stored state.");
            builder.RoleBlob(s.Role.Id, "wild_afk", After());
        };
        settlement.Applied = () =>
        {
            priorApplied?.Invoke();
            state.KillsStaged = Math.Max(0, state.KillsStaged - 1);
            if (!Owns(s, state)) return;
            if (next != null) (state.Info, state.TotalDrops) = (next.Info, next.TotalDrops);
            else Apply(state);
            if (renewMonitor) state.LastKillAtMs = at;
            if (settlement.Deferred && s.FieldGains is { } journal) { JournalPart(s, state, journal); return; }
            if (after == null) return; // nothing of this kill was written: the part stays dirty for its lazy save
            state.Persisted = after;
            state.LazyMarked = null;
            // Without this the part stayed dirty since before the kill and its 30 s deadline wrote the clock again.
            _lazySave.PersistedUpTo(s, version, capturedAt);
        };
        settlement.AfkRecordStaged = true;
        state.KillsStaged++;
        state.KillStagedAtMs = at;
        settlement.ResetAfkStage = () =>
        {
            state.KillsStaged = Math.Max(0, state.KillsStaged - 1);
            settlement.Enlist = priorEnlist;
            settlement.Applied = priorApplied;
            settlement.AfkRecordStaged = false;
            settlement.ResetAfkStage = null;
        };
    }

    /// <summary>
    /// A party member's share of a kill (RewardService PartyExpShare) keeps its Bonus Time running like its own kill would: a
    /// healer fighting beside the killer is not idle (NoKillTimeout), as long as it is alive on the map and the kill would
    /// count as its own. Its AFK records still count only its own kills. (inferred)
    /// </summary>
    private async Task PartyShareGrantedAsync(GameSession s, MonsterUnit monster)
    {
        if (s.Activities.WildAfk is not { } state || !Unlocked(s) || !Field(s) || !Ordinary(monster)) return;
        if (!Owns(s, state)) return;
        using var scope = await EnterStateScopeAsync(s, state, "party-share");
        if (_loop.Owners != null && scope == null) return;
        await state.Gate.WaitAsync();
        try
        {
            if (!Owns(s, state) || s.Dead || s.SceneLoading || MvpAggro(s)) return;
            long now = Now;
            await ReconcileCoreAsync(s, now); // the time before counts as it was (a lapsed monitor stays lapsed)
            state.LastKillAtMs = now;
            await ReconcileCoreAsync(s, now);
        }
        finally { state.Gate.Release(); }
    }

    /// <summary>Record only RewardService's actual granted self drops (including corrected EXP), never inventory grants/quest awards.</summary>
    private async Task DropsGrantedAsync(GameSession s, MonsterUnit monster, IReadOnlyList<(int Entry, long Count)> drops)
    {
        if (monster.RewardSettlement?.AfkRecordStaged == true)
        {
            if (s.Activities.WildAfk != null && Owns(s, s.Activities.WildAfk)) await ReconcileAsync(s);
            return;
        }
        if (s.Activities.WildAfk is not { } state || !Unlocked(s) || !Field(s) || !Ordinary(monster)) return;
        await state.Gate.WaitAsync();
        state.Gate.Release();
        if (!Owns(s, state)) return;
        using var scope = await EnterStateScopeAsync(s, state, "kill-drops");
        if (_loop.Owners != null && scope == null) return;
        await state.Gate.WaitAsync();
        try
        {
            if (!Owns(s, state)) return;
            long now = Now;
            await ReconcileCoreAsync(s, now);
            var info = state.Info;
            info.TodayKillCount++;
            long day = state.DailyEpoch;
            if (!info.DailyDropRecords.TryGetValue(day, out var record)) info.DailyDropRecords[day] = record = new DailyAFKDropRecord();
            foreach (long key in info.DailyDropRecords.Keys.OrderDescending().Skip((int)Math.Max(1, (Data.Config.PublicParams.Of(_data).OnHookRecordLimit ?? 8))).ToArray())
                info.DailyDropRecords.Remove(key);
            record.MonsterKillCount[monster.Template.NpcId] = record.MonsterKillCount.GetValueOrDefault(monster.Template.NpcId) + 1;
            // Snapshot baseline is created before the first drop. Current totals grow; 43411 captures the next baseline.
            info.CurrentSnapshot ??= new AFKDropSnapshot { Timestamp = now / 1000 };
            info.PreviousSnapshot ??= new AFKDropSnapshot { Timestamp = now / 1000 };
            foreach (var (entry, count) in drops.Where(d => d.Count > 0))
            {
                record.ItemDropCount[entry] = record.ItemDropCount.GetValueOrDefault(entry) + count;
                state.TotalDrops[entry] = state.TotalDrops.GetValueOrDefault(entry) + count;
            }
            if (drops.Any(d => d.Count > 0) && !MvpAggro(s)) state.LastKillAtMs = now;
            await ReconcileCoreAsync(s, now);
        }
        finally { state.Gate.Release(); }
    }

    internal Action<GameSession>? TickAttemptCompletedForTest { get; set; }
    public TimeSpan Interval => TimeSpan.Zero;
    public void Tick(GameTime time) => _loop.TickShards(this, time);

    public void Tick(GameTime time, ShardView shard)
    {
        // Still every player once a second (accrual and suspension follow the clock), each in its own tick by role id.
        long slot = SessionPhases.SlotOf(time.Now);
        foreach (var s in shard.Players)
        {
            if (s.Role is not { } role || s.Activities.WildAfk is not { } state || !SecondDue(role.Id, state, slot)) continue;
            if (state.ReconcilePending) continue;
            state.ReconcilePending = true;
            var attachment = s.Attachment;
            var owner = s.Owner;
            bool CurrentTick() => ReferenceEquals(s.Role, role) && ReferenceEquals(s.Activities.WildAfk, state) &&
                ReferenceEquals(s.Attachment, attachment) &&
                (_loop.Owners?.IsCurrentAttachedTimer(s, owner, attachment) ?? true);
            _loop.PostRuntimeOn(s, async () =>
            {
                try
                {
                    if (CurrentTick()) await ReconcileAsync(s, CurrentTick);
                }
                finally { state.ReconcilePending = false; TickAttemptCompletedForTest?.Invoke(s); }
            });
        }
    }

    /// <summary>Whether the state's second came round; a state first seen is served at once (a new AFK session does not
    /// wait up to a second for its phase).</summary>
    private static bool SecondDue(long roleId, State state, long slot)
    {
        long served = state.SecondSlot == long.MinValue ? slot - SessionPhases.Second : state.SecondSlot;
        bool due = SessionPhases.Due(roleId, SessionPhases.Second, slot, ref served);
        state.SecondSlot = served;
        return due;
    }
}
