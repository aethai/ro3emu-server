using System.Text.Json;
using System.Globalization;
using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Festival Invitation: DailyActivity 3301 / TimeLimit 1083, 43504.rainbowKoiBet and dungeon 1010002.
/// LC_RainbowKoiHelper, LC_DunGeon_RainbowKoi and DungeonVariableConfig define the wire contract;
/// sc_prontera_001_dg01_sceneeditor regions 27/28 are the true/false answer zones. Candidate selection,
/// question ordering, a 30-second answer / 5-second reveal cadence, tied ranks and automatic reward delivery
/// are (inferred). Position at the deadline is authoritative; a client event cannot answer or award the quiz.
/// </summary>
public sealed partial class FestivalService : IGameTicker, IStartupInitializer
{
    public const int ActivityId = 3301;
    public const int Function = 5901; // FunctionConfig: Festival Invitation
    public const long Dungeon = 1010002;
    private readonly GameData _data;
    private readonly AccountStore _accounts;
    private readonly RoleStore _roles;
    private readonly CharacterService _character;
    private readonly FunctionService _functions;
    private readonly AwardService _awards;
    private readonly ActivityClock _clock;
    private readonly TimedTodoSchedule _schedule;
    private readonly DailyActivityService _daily;
    private readonly InstanceService _instances;
    private readonly SessionRegistry _sessions;
    private readonly GameLoop _loop;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, Zone> _zones = [];
    private bool _loaded;
    private Round? _currentState;
    private Round? _current
    {
        get { EnsureLoaded(); return _currentState; }
        set { _loaded = true; _currentState = value; }
    }
    private InstanceService.Room? _room;
    private TimeSpan _lastTick;
    private bool _queued;
    private bool _reconciledOnce;
    /// <summary>Rewards were written for some roles since the last online delivery (login delivers the rest).</summary>
    private bool _deliverOnline;
    /// <summary>The shared part of <see cref="Project"/> last sent to every session; unchanged = nothing to sync.</summary>
    private string? _lastProjection;
    private long Now => _clock.UtcNow.ToUnixTimeSeconds();

    public sealed class Candidate
    {
        public bool Entered { get; set; }
        public bool Eliminated { get; set; }
        public bool GiveUp { get; set; }
        public int Rank { get; set; }
    }

    public sealed class Round
    {
        public long Cycle { get; set; }
        public long AnswerStart { get; set; }
        public long End { get; set; }
        public int Phase { get; set; }
        public int Question { get; set; }
        public long Deadline { get; set; }
        public long[] Questions { get; set; } = [];
        public List<long> Answers { get; set; } = [];
        public Dictionary<long, Candidate> Candidates { get; set; } = [];
        public Dictionary<long, long> Bets { get; set; } = [];
        public bool Complete { get; set; }
    }

    /// <summary>
    /// An answer zone tested with LC_AreaHelper.CheckInArea's footprint (<see cref="Ro3Emu.Server.Maps.MapRegion"/>):
    /// regions 27/28 are shapeType 1, a circle of radius length (5.8), not a 5.8 square. Judging them as a square
    /// eliminated every candidate standing on the drawn answer circle.
    /// </summary>
    private sealed record Zone(Ro3Emu.Server.Maps.MapRegion Region)
    {
        public bool Contains(Vec3 p) => Region.Contains(p.X, p.Z);
    }

    public FestivalService(GameData data, AccountStore accounts, RoleStore roles, CharacterService character, FunctionService functions,
        AwardService awards, ActivityClock clock, TimedTodoSchedule schedule, DailyActivityService daily,
        InstanceService instances, SceneService scene, SessionRegistry sessions, GameLoop loop, IOptions<ServerOptions> options)
    {
        this._data = data; this._accounts = accounts; this._roles = roles; this._character = character; this._functions = functions;
        this._awards = awards; this._clock = clock; this._schedule = schedule; this._daily = daily;
        this._instances = instances; this._sessions = sessions; this._loop = loop;
        if (data.Row("DungeonConfig", Dungeon) is { } config
            && config.TryGetProperty("_kResSceneEditorName", out var editor))
        {
            if (DataFiles.Find(Path.Combine(options.Value.GameDataDir ?? options.Value.DataDir, "sceneeditor"), editor.GetString() + ".json") is { } path)
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
                if (doc.RootElement.TryGetProperty("m_kRegins", out var regions))
                    foreach (int id in new[] { CountTrue, CountFalse, 27, 28 })
                        if (regions.TryGetProperty(id.ToString(), out var region))
                        {
                            var center = region.GetProperty("center");
                            _zones[id] = new(new Ro3Emu.Server.Maps.MapRegion(id, center.GetProperty("x").GetSingle(), 0,
                                center.GetProperty("z").GetSingle(), region.GetProperty("width").GetSingle(),
                                region.GetProperty("length").GetSingle(), "",
                                region.TryGetProperty("shapeType", out var shape) ? shape.GetInt32() : 2,
                                region.GetProperty("direction").GetSingle()));
                        }
                if (doc.RootElement.TryGetProperty("m_kBornPoints", out var born) && born.ValueKind == JsonValueKind.Array
                    && born.GetArrayLength() > 0)
                    _floorY = born[0].GetProperty("position").GetProperty("y").GetSingle();
            }
        }
        daily.EventProjections.Subscribe(Project);
        scene.Loaded.Subscribe(LoadedAsync);
        scene.Leaving.Subscribe(LeavingAsync);
    }

    public void Initialize() => EnsureLoaded();

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        if (_accounts.ReadSync<byte[]?>(new FestivalReadPlan(FestivalReadKind.LatestRound)) is { } bytes)
            _currentState = JsonSerializer.Deserialize<Round>(bytes);
    }

    private ActivityClock.Window? Segment => _clock.Segments(1083, Now).FirstOrDefault(w => w.Contains(Now));

    /// <summary>Economic admission: every 43504 Rainbow Koi bet (BetAsync refuses a wrong activity id inside its own
    /// round scope) and the festival dungeon's entry reserve for themselves.</summary>
    internal bool IsOwnerRequest(uint message, ReadOnlyMemory<byte> body)
    {
        try
        {
            if (message == DailyActivityService.RingAccept)
                return CommonDailyActivityReq.Parser.ParseFrom(body.Span).RainbowKoiBet != null;
            if (message == DungeonService.Enter)
                return EnterDungeonReq.Parser.ParseFrom(body.Span).SceneEntry == Dungeon;
        }
        catch (Google.Protobuf.InvalidProtocolBufferException) { }
        return false;
    }

    internal ReservationKey[] RoundKeys(params long[] additionalRoles)
    {
        var keys = new List<ReservationKey> { ReservationKey.Entity("festival_runtime", ActivityId.ToString(CultureInfo.InvariantCulture)) };
        var cycles = new HashSet<long>();
        if (_current is { } existing) cycles.Add(existing.Cycle);
        var windows = _clock.Segments(1083, Now);
        var active = windows.FirstOrDefault(window => window.Contains(Now));
        if (active != null && windows.FirstOrDefault(window => window.Cycle == active.Cycle
                && window.State == "Candidate") is { } candidate)
            cycles.Add(candidate.Start);
        foreach (long cycle in cycles.Order())
            keys.Add(ReservationKey.Entity("festival_round", cycle.ToString(CultureInfo.InvariantCulture)));
        // A settled round stays loaded until the next occurrence and writes nothing more for its players, so the 1 s
        // reconcile stops reserving them (from the world loop each one parks that role's map loop) once the last has left.
        var live = _current is { Complete: false } || _room is { ActiveMembers.Count: > 0 } ? _current : null;
        var participants = (live?.Candidates.Keys ?? Enumerable.Empty<long>())
            .Concat(live?.Bets.Keys ?? Enumerable.Empty<long>()).Concat(additionalRoles).Where(id => id > 0).Distinct();
        foreach (long id in participants)
        {
            keys.Add(ReservationKey.Role(id));
            if (_current is { } round)
                foreach (int source in new[] { 0, 1 })
                    keys.Add(ReservationKey.Entity("festival_reward", $"{round.Cycle}/{id}/{source}"));
        }
        return [.. keys];
    }

    private async Task<LegacyOwnerScope?> EnterRoundWithGateAsync(string origin, params long[] additionalRoles)
    {
        if (_loop.Owners is not { } owners)
        {
            await _gate.WaitAsync();
            return null;
        }
        while (true)
        {
            var keys = RoundKeys(additionalRoles);
            var scope = await owners.EnterWithGateAsync(origin, _gate, keys);
            if (keys.SequenceEqual(RoundKeys(additionalRoles))) return scope;
            _gate.Release();
            scope.Dispose();
        }
    }

    private async Task EnsureRoundAsync()
    {
        // Settle the preceding occurrence before selecting a later one after a clock jump or restart (inferred).
        if (_current is { Complete: false } old && Now >= old.End) await CompleteAsync(Clone(old));
        var windows = _clock.Segments(1083, Now);
        var active = windows.FirstOrDefault(w => w.Contains(Now));
        if (active == null) return;
        var cycle = windows.FirstOrDefault(w => w.Cycle == active.Cycle && w.State == "Candidate");
        var answer = windows.FirstOrDefault(w => w.Cycle == active.Cycle && w.State == "Answer");
        if (cycle == null || answer == null) return;
        bool changed = false, newCycle = _current?.Cycle != cycle.Start;
        Round? next = newCycle ? null : _current == null ? null : Clone(_current);
        if (newCycle)
        {
            changed = true;
            next = await _accounts.ReadAsync<byte[]?>(new FestivalReadPlan(FestivalReadKind.Round, cycle.Start))
                is { } saved ? JsonSerializer.Deserialize<Round>(saved) : null;
            next ??= new Round
            {
                Cycle = cycle.Start, AnswerStart = answer.Start, End = answer.End,
                Deadline = answer.Start, Questions = DrawQuestions()
            };
        }
        // (inferred) Select eligible online roles during the candidate minute, stable by role id, capped by the map.
        if (active.State == "Candidate" && !next!.Complete)
        {
            int maximum = checked((int)RoomCap());
            // Bots (Ro3Emu:SoloWorld) do not take part in the festival yet: a sleeping one must not be written.
            foreach (var s in _sessions.Players().Where(s => s.Role != null && s.Activities.ActivitiesReady && s.Activities.DailyReady && _functions.IsOpen(s, Function)).OrderBy(s => s.Role!.Id))
            {
                if (next.Candidates.Count >= maximum) break;
                changed |= next.Candidates.TryAdd(s.Role!.Id, new());
            }
        }
        if (changed) await SaveAsync(next!);
        if (newCycle) { _room = null; _circles = null; }
    }

    public async Task LoginAsync(GameSession session)
    {
        // The round is realm state; the one-second Tick ensures and settles it from startup, so the login no
        // longer reserves the festival runtime. It only delivers this role's own committed entitlements.
        if (session.Role != null) await RoleFanout.EachAsync([session], DeliverAsync);
        await _daily.SyncEventsAsync(session);
    }

    private void Project(GameSession session, DBDailyActivityInfo info)
    {
        if (!info.ActivityData.TryGetValue(ActivityId, out var row)) return;
        var segment = Segment;
        var state = new PlayerActivityInfo
        {
            ActivityKey = ActivityId.ToString(), Playbook = 101,
            State = segment?.State ?? "_close", ActivityInstance = _current?.Cycle ?? 0,
            CurStartTime = segment?.Start ?? 0, CurEndTime = segment?.End ?? 0,
            CycleStartTime = _current?.Cycle ?? 0, CycleEndTime = _current?.End ?? 0,
            IsEnterComplete = segment != null, IsExitComplete = _current?.Complete ?? false,
            ActivityParam = new()
            {
                RainbowKoi = new()
                {
                    BetTargetId = _current?.Bets.GetValueOrDefault(session.Role!.Id) ?? 0,
                    Progress = new() { IsGameOver = _current?.Complete ?? false }
                }
            }
        };
        if (_current != null)
            foreach (var (id, c) in _current.Candidates)
                state.ActivityParam.RainbowKoi.Progress.CandidateMap[id] = new RainbowKoiCandidateInfo
                { IsEliminated = c.Eliminated, IsGiveUp = c.GiveUp, Rank = c.Rank, IsSettle = _current.Complete || c.Eliminated };
        row.ActivityInfo = state;
    }

    public async Task BetAsync(GameSession session, CommonDailyActivityReq req)
    {
        int result = 0;
        // The round is realm state (stage E1.5): a bet is its request, on the world's loop.
        await _loop.OnWorldRequestAsync(async () =>
        {
            var scope = await EnterRoundWithGateAsync("festival/bet", session.Role?.Id ?? 0,
                req.RainbowKoiBet?.TargetPlayerId ?? 0);
            try
            {
                await EnsureRoundAsync();
                result = req.ActivityId != ActivityId || req.RainbowKoiBet == null || session.Role == null ? ErrorCodes.Parameter
                    : !session.Activities.ActivitiesReady ? ErrorCodes.FeatureUnavailable
                    : !_functions.IsOpen(session, Function) ? ErrorCodes.FunctionLocked
                    : !_schedule.IsOpen(ActivityId) || Segment?.State != "Ready" || _current == null || _current.Complete ? ErrorCodes.ActivityPeriod
                    : !_current.Candidates.TryGetValue(req.RainbowKoiBet.TargetPlayerId, out var target) || target.GiveUp ? ErrorCodes.Parameter
                    : _current.Bets.ContainsKey(session.Role.Id) ? ErrorCodes.RewardClaimed : 0;
                if (result == 0)
                {
                    var next = Clone(_current!);
                    next.Bets[session.Role!.Id] = req.RainbowKoiBet!.TargetPlayerId;
                    await SaveAsync(next);
                }
            }
            finally { _gate.Release(); scope?.Dispose(); }
        });
        if (session.Role is { } role && _loop.Owners is { } dailyOwners)
            await dailyOwners.RunSessionAsync("festival/bet daily projection",
                [ReservationKey.Role(role.Id), ReservationKey.Lifecycle(role.Id)], session,
                () => _daily.SyncEventsAsync(session));
        else await _daily.SyncEventsAsync(session);
        await session.SendGameAsync(DailyActivityService.RingAccept, new CommonDailyActivityRes
        {
            ActivityId = req.ActivityId, RequestId = req.RequestId, Result = result,
            RainbowKoiBet = new() { TargetPlayerId = req.RainbowKoiBet?.TargetPlayerId ?? 0 }
        });
    }

    public async Task<bool> TryEnterAsync(GameSession session, EnterDungeonReq req)
    {
        if (req.SceneEntry != Dungeon) return false;
        // The round is realm state (stage E1.5): its keys are the world's request; the entry is the member's scene
        // change, on its loop and sent as it happens.
        await _loop.OnWorldRequestAsync(async () =>
        {
            var scope = await EnterRoundWithGateAsync("festival/enter", session.Role?.Id ?? 0);
            try
            {
                await EnsureRoundAsync();
                await _loop.SendNowOnSessionAsync(session, () => EnterRoundAsync(session, req));
            }
            finally { _gate.Release(); scope?.Dispose(); }
        });
        return true;
    }

    private async Task EnterRoundAsync(GameSession session, EnterDungeonReq req)
    {
        int error = !session.Activities.ActivitiesReady ? ErrorCodes.FeatureUnavailable
            : session.Role == null || !_functions.IsOpen(session, Function) ? ErrorCodes.FunctionLocked
            : session.SceneLoading ? ErrorCodes.SwitchingScenes
            : session.InstanceId != 0 ? ErrorCodes.DungeonBusy
            : session.Dead || !_schedule.IsOpen(ActivityId) || Segment?.State is not ("Candidate" or "Ready")
                || _current == null || _current.Complete ? ErrorCodes.ActivityPeriod
            : !_current.Candidates.TryGetValue(session.Role.Id, out var c) || c.GiveUp ? ErrorCodes.NoPermission
            : !_zones.ContainsKey(27) || !_zones.ContainsKey(28) || req.InitData?.RainbowKoiInitData != null ? ErrorCodes.Parameter : 0;
        if (error == 0)
        {
            if (_room == null || _room.Closed) { _room = _instances.Create(Dungeon, [session]); _circles = null; }
            else if (!_instances.AddParticipant(_room, session)) error = ErrorCodes.DungeonBusy;
        }
        await session.SendGameAsync(DungeonService.Enter, new EnterDungeonRsp { Result = error });
        if (error == 0 && _circles == null) await ShowCirclesAsync(_room!);
        if (error == 0 && await _instances.EnterAsync(_room!, session, 3))
        {
            var next = Clone(_current!);
            next.Candidates[session.Role!.Id].Entered = true;
            await SaveAsync(next);
        }
    }

    private Task LoadedAsync(GameSession session) => _room != null && session.InstanceId == _room.Id
        ? session.SendGameAsync(DungeonService.BaseInfo, Snapshot()) : Task.CompletedTask;

    private async Task LeavingAsync(GameSession session)
    {
        long? leavingRole = session.Role?.Id;
        if (leavingRole is null || _room == null || session.InstanceId != _room.Id || _current is not { Complete: false }
            || !_current.Candidates.TryGetValue(leavingRole.Value, out var candidate) || candidate.Eliminated)
            return;
        using var scope = _loop.Owners is { } owners
            ? await owners.EnterAsync("festival/leave", RoundKeys(leavingRole.Value)) : null;
        if (session.Role?.Id != leavingRole || _room == null || session.InstanceId != _room.Id
            || _current is not { Complete: false } || !_current.Candidates.TryGetValue(leavingRole.Value, out candidate)
            || candidate.Eliminated)
            return;
        var next = Clone(_current);
        next.Candidates[leavingRole.Value].GiveUp = true;
        await SaveAsync(next);
    }

    public Task LeaveRoleAsync(GameSession session) => LeavingAsync(session);

    private DungeonBaseInfoNotify Snapshot()
    {
        var r = _current!;
        var result = new DungeonBaseInfoNotify
        {
            DungeonEntry = Dungeon, DungeonId = _room!.Id, Level = 1,
            Stage = r.Question + 1, ChangeType = (DungeonBaseInfoNotify.Types.eChangeType)2,
            InitData = new() { RainbowKoiInitData = new() { ActivityKey = ActivityId.ToString(), ActivityInstance = r.Cycle } }
        };
        result.InitData.RainbowKoiInitData.CandidatePlayerIds.Add(r.Candidates.Keys);
        result.InitData.RainbowKoiInitData.QuestionIds.Add(r.Questions.Select(id => checked((int)id)));
        result.Vars.Add(Var(1102, r.Deadline * 1000));
        result.Vars.Add(Var(1103, r.Phase));
        // The question text follows 1104 (StageTopWidgetCtrl._onQuestionNumChanged; 1107 also refreshes it) and is blank below 1
        // (_refreshQuestionTxt): before the answering starts it is 0, so the first question's number arrives as a change.
        result.Vars.Add(Var(1104, r.Phase == 0 ? 0 : r.Question + 1));
        result.Vars.Add(Var(1105, [.. r.Candidates.Where(c => c.Value.Entered && !c.Value.Eliminated && !c.Value.GiveUp).Select(c => c.Key)]));
        result.Vars.Add(Var(1106, [.. r.Candidates.Where(c => c.Value.Eliminated || c.Value.GiveUp).Select(c => c.Key)]));
        result.Vars.Add(Var(1107, r.Questions));
        result.Vars.Add(Var(1108, [.. r.Answers]));
        result.Vars.Add(Var(1110, r.Candidates.Count(c => c.Value.Entered && !c.Value.Eliminated && !c.Value.GiveUp)));
        result.Vars.Add(Var(1111, r.Complete ? 2 : r.Phase == 2 ? 1 : 0));
        AddCircleCounts(result, r);
        return result;
    }

    private static DungeonVar Var(int id, params long[] values)
    { var variable = new DungeonVar { VarId = id }; variable.Vi64.Add(values); return variable; }

    public async Task ReconcileAsync()
    {
        var scope = await EnterRoundWithGateAsync("festival/reconcile");
        bool deliver = false;
        try
        {
            await EnsureRoundAsync();
            var before = _current;
            if (_current is { Complete: false } currentRound && Now >= currentRound.AnswerStart)
            {
                var r = Clone(currentRound);
                bool changed = false;
                if (r.Phase == 0)
                {
                    foreach (var c in r.Candidates.Values.Where(c => !c.Entered)) c.GiveUp = true;
                    r.Phase = 1; r.Deadline = r.AnswerStart + 30;
                    changed = true;
                }
                if (Now >= r.End || r.Questions.Length == 0) await CompleteAsync(r);
                else if (Now >= r.Deadline)
                {
                    if (r.Phase == 1) await EvaluateAsync(r);
                    else { r.Question++; r.Phase = 1; r.Deadline = Now + 30; await SaveAsync(r); }
                }
                else if (changed) await SaveAsync(r);
            }
            if (_deliverOnline)
            {
                _deliverOnline = false;
                deliver = true;
            }
            if (_room is { Closed: false } && _current != null)
            {
                if (before != null) await QuestionOpenedAsync(before, _current);
                var snapshot = Snapshot();
                await RoleFanout.EachAsync(_room.ActiveMembers
                    .Where(member => member.Session.InstanceId == _room.Id && !member.Session.SceneLoading)
                    .Select(member => member.Session),
                    session => session.SendGameAsync(DungeonService.BaseInfo, snapshot));
                if (Now >= _current.End)
                    await RoleFanout.EachAsync(_room.ActiveMembers.Select(member => member.Session), async session =>
                    {
                        if (session.InstanceId == _room.Id) await _instances.LeaveAsync(session);
                        else await _instances.AbandonAsync(_room, session);
                    });
            }
        }
        finally { _gate.Release(); scope?.Dispose(); }
        if (deliver)
            await RoleFanout.EachAsync(_sessions.Players().Where(s => s.Role != null && s.Activities.ActivitiesReady && s.Activities.DailyReady), DeliverAsync);
        // The 5004 diff is empty unless the projected festival state moved (phase/segment boundary, candidates,
        // settlement); the per-session bet is synced by BetAsync and a login sends its own full projection.
        string projection = ProjectionKey();
        if (projection == _lastProjection) return;
        _lastProjection = projection;
        // Each session's projection is its own role-owned work: a role that is logging out (not admitting new
        // mutations) is skipped instead of aborting this realm pass for every later session.
        // Bots get no projection: its daily reconcile would roll their day over (DailyActivityService.SyncEventsAsync)
        // outside the paced reset of DailyActivityService.Tick, and a sleeping bot persists nothing.
        foreach (var session in _sessions.Players().Where(s => s.Role != null && s.Activities.ActivitiesReady && s.Activities.DailyReady))
            _loop.PostOwned(session, () => _daily.SyncEventsAsync(session), "festival projection");
    }

    /// <summary>Everything <see cref="Project"/> reads that is shared by all sessions.</summary>
    private string ProjectionKey()
    {
        var segment = Segment;
        var key = new System.Text.StringBuilder()
            .Append(segment?.State).Append('|').Append(segment?.Start).Append('|').Append(segment?.End).Append('|')
            .Append(_current?.Cycle).Append('|').Append(_current?.End).Append('|').Append(_current?.Complete);
        if (_current != null)
            foreach (var (id, c) in _current.Candidates)
                key.Append('|').Append(id).Append(c.Eliminated ? 'e' : '-').Append(c.GiveUp ? 'g' : '-').Append(c.Rank);
        return key.ToString();
    }

    private async Task EvaluateAsync(Round r)
    {
        if (r.Question >= r.Questions.Length) { await CompleteAsync(r); return; }
        int answer = _data.Row("RainbowKoiQuestionConfig", r.Questions[r.Question]) is { } question
            ? checked((int)GameData.Int(question, "_iQuestionAnswer")) : -1;
        var online = _sessions.All().Where(s => s.Role != null && s.Activities.ActivitiesReady).ToDictionary(s => s.Role!.Id);
        var wrong = new List<Candidate>();
        foreach (var (id, c) in r.Candidates.Where(c => c.Value.Entered && !c.Value.Eliminated && !c.Value.GiveUp))
        {
            if (!online.TryGetValue(id, out var s) || _room == null || s.InstanceId != _room.Id || s.SceneLoading)
            { c.GiveUp = true; continue; }
            if (s.Dead || !_zones.TryGetValue(answer == 1 ? 27 : 28, out var zone) || !zone.Contains(s.Position)) wrong.Add(c);
        }
        foreach (var c in wrong) c.Eliminated = true;
        int survivors = r.Candidates.Count(c => c.Value.Entered && !c.Value.Eliminated && !c.Value.GiveUp);
        foreach (var c in wrong) c.Rank = Math.Max(2, survivors + 1);
        r.Answers.Add(answer); r.Phase = 2; r.Deadline = Now + 5;
        // (inferred) The quiz runs to its last question; it ends early when no one is left, or when one candidate is
        // left of several who entered (the winner is decided). A candidate who entered alone plays every question.
        bool alone = r.Candidates.Count(c => c.Value.Entered) <= 1;
        if (survivors == 0 || survivors == 1 && !alone || r.Question + 1 >= r.Questions.Length) await CompleteAsync(r);
        else await SaveAsync(r);
        // Told once the verdict is saved.
        await AnswerFeedbackAsync(r, online, wrong);
    }

    private async Task CompleteAsync(Round r)
    {
        if (r.Complete) return;
        var present = _room?.ActiveMembers.Where(m => m.Session.Role != null && m.Session.InstanceId == _room.Id
            && !m.Session.SceneLoading).Select(m => m.Session.Role!.Id).ToHashSet() ?? [];
        foreach (var (id, c) in r.Candidates.Where(c => !c.Value.Eliminated && !c.Value.GiveUp))
            if (!c.Entered || !present.Contains(id)) c.GiveUp = true;
        foreach (var c in r.Candidates.Values.Where(c => c.Entered && !c.Eliminated && !c.GiveUp)) c.Rank = 1;
        r.Complete = true; r.Phase = 2; r.Deadline = Math.Min(r.End, Now + 20);
        var transaction = _accounts.NewTransaction();
        var frozen = new List<(long Role, int Source, long Award, AwardGrant[] Grants)>();
        foreach (var (id, c) in r.Candidates.Where(c => c.Value.Rank > 0 && !c.Value.GiveUp))
        {
            var reward = _data.Table("RainbowKoiRewardConfig").Values.Where(x => GameData.Int(x, "_iRank") <= c.Rank)
                .OrderByDescending(x => GameData.Int(x, "_iRank")).FirstOrDefault();
            if (reward.ValueKind == JsonValueKind.Object)
                frozen.Add((id, 0, GameData.Int(reward, "_iAward"),
                    _awards.ResolveForProgress(_roles.LoadProgress(id), GameData.Int(reward, "_iAward"), 101).Grants.ToArray()));
        }
        var winners = r.Bets.Where(b => r.Candidates.TryGetValue(b.Value, out var c) && c.Rank == 1 && !c.GiveUp)
            .Select(b => b.Key).ToList();
        long betAward = BetAward(winners.Count);
        foreach (long id in winners)
            if (betAward > 0)
                frozen.Add((id, 1, betAward,
                    _awards.ResolveForProgress(_roles.LoadProgress(id), betAward, 101).Grants.ToArray()));
        foreach (var row in frozen)
            transaction.Add(new FestivalRewardInsertPlan(r.Cycle, row.Role, row.Source, row.Award,
                JsonSerializer.SerializeToUtf8Bytes(row.Grants)));
        transaction.Add(new FestivalRoundWritePlan(r.Cycle, JsonSerializer.SerializeToUtf8Bytes(r)));
        var catalog = EventEconomy.Catalog(_data);
        EconomyAsset Asset(int entry) => catalog.TryAsset(entry, out var asset) ? asset
            : throw new InvalidDataException($"Festival reward item {entry} is not catalogued.");
        var goods = frozen.SelectMany(row => row.Grants.Where(grant => grant.Entry is not (100 or 101))
            .Select(grant => (row.Role, Grant: grant)))
            .Select(value => new EconomyQuantity(Asset(value.Grant.Entry), value.Grant.Count)).ToArray();
        if (goods.Length > 0)
        {
            var deltas = frozen.SelectMany(row => row.Grants.Where(grant => grant.Entry is not (100 or 101))
                .Select(grant => new EventEconomyOwnerDelta(
                    new EconomyOwner(EconomyOwnerKind.Role, row.Role.ToString(CultureInfo.InvariantCulture)),
                    Asset(grant.Entry), grant.Count))).ToArray();
            transaction.WithEventEconomy(new EventEconomyMutation(catalog, Guid.NewGuid().ToString("N"),
                "realm", 0, "event/festival-complete", $"festival/{r.Cycle}/complete",
                _loop.NowMs, [], goods, deltas,
                JsonSerializer.SerializeToUtf8Bytes(new { r.Cycle, Rows = frozen.Count })));
        }
        await transaction.CommitAsync(_accounts, "festival/complete", _ => _current = r);
        _deliverOnline = true;
        await AnnounceWinnerAsync(r);
    }

    /// <summary>
    /// What each right bet pays: the KoiBetRewardConfig tier holding the number of players who bet right, the fewer the
    /// richer (the bet panel lists "${1}~ ${2} players placed the correct bet" per tier, a max of -1 unbounded). The
    /// winner count is every bet on a candidate who won (inferred: the panel names players, not candidates). Without a
    /// tier the face-photo panel's single preview, PublicParamConfig LuckyAwardPreview, is paid (inferred).
    /// </summary>
    internal long BetAward(int winners)
    {
        if (winners <= 0) return 0;
        if (KoiBetRewardConfig.All(_data).FirstOrDefault(t => t.WinnerMin <= winners && (t.WinnerMax < 0 || winners <= t.WinnerMax))
            is { AwardId: > 0 } tier) return tier.AwardId;
        return Data.Config.PublicParams.Of(_data).LuckyAwardPreview ?? 0;
    }

    private async Task DeliverAsync(GameSession session)
    {
        if (session.Role == null) return;
        var pending = await _accounts.ReadAsync<List<FestivalPendingReward>>(
            new FestivalReadPlan(FestivalReadKind.PendingRewards, session.Role.Id));
        if (pending.Count == 0) return;
        long roleId = session.Role.Id;
        var keys = new[] { ReservationKey.Role(roleId), ReservationKey.Lifecycle(roleId) }
            .Concat(pending.Select(p => ReservationKey.Entity("festival_reward", $"{p.Cycle}/{roleId}/{p.Source}"))).ToArray();
        if (_loop.Owners is { } owners)
            await owners.RunSessionAsync("festival/deliver", keys, session, () => DeliverPendingRowsAsync(session, pending));
        else await DeliverPendingRowsAsync(session, pending);
    }

    private async Task DeliverPendingRowsAsync(GameSession session, List<FestivalPendingReward> pending)
    {
        foreach (var p in pending)
        {
            var grants = JsonSerializer.Deserialize<AwardGrant[]>(p.Grants)
                ?? throw new InvalidDataException("Festival reward has an invalid frozen result.");
            var plan = new AwardPlan(p.Award, 0, grants);
            await _character.ApplyAwardAsync(session, plan, persist: tx =>
            {
                tx.Add(new Ro3Emu.Server.Accounts.Persistence.FestivalClaimPlan(p.Cycle, session.Role!.Id, p.Source));
                if (grants.Any(grant => grant.Entry is not (100 or 101)))
                    tx.WithEventEconomy(EventEconomy.ForRole(_data, session, "festival-deliver",
                        $"festival/{p.Cycle}/{session.Role.Id}/{p.Source}/deliver", [], [],
                        new { p.Cycle, p.Source, p.Award, Grants = grants }));
            });
        }
    }

    private async Task SaveAsync(Round next)
    {
        var tx = _accounts.NewTransaction();
        tx.Add(new FestivalRoundWritePlan(next.Cycle, JsonSerializer.SerializeToUtf8Bytes(next)));
        await tx.CommitAsync(_accounts, "festival/round", _ => _current = next);
    }

    private static Round Clone(Round source) => JsonSerializer.Deserialize<Round>(JsonSerializer.SerializeToUtf8Bytes(source))!;

    public void Tick(GameTime time)
    {
        if (_queued || _reconciledOnce && time.Now - _lastTick < TimeSpan.FromSeconds(1)) return;
        _reconciledOnce = true; // the first reconciliation runs on the loop's first tick (startup), not 1 s later
        _lastTick = time.Now; _queued = true;
        _loop.PostRuntime(async () => { try { await ReconcileAsync(); } finally { _queued = false; } });
    }
}
