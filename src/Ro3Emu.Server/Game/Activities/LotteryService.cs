using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

/// <summary>
/// 83410/5011 appearance lottery: DrawConfig, DrawPoolConfig and LC_DAL_AppearanceLottery.
/// Ticket-only settlement is one award transaction with the lottery counters and pet roster.
/// </summary>
public sealed partial class LotteryService
{
    public const uint DrawRequest = 83410, LotterySync = 5011;
    private readonly GameData _data;
    private readonly CharacterService _character;
    private readonly PetService _pets;
    private readonly RoleStore _roles;
    private readonly FunctionService _functions;
    private readonly SeasonService _seasons;
    private readonly ActivityClock _activityClock;
    private readonly TimeProvider _clock;
    private readonly Deadlines _deadlines;
    private readonly GameLoop _loop;
    private readonly HashSet<(GameSession Session, long Generation)> _queued = [];

    public LotteryService(GameData data, CharacterService character, PetService pets, RoleStore roles,
        FunctionService functions, SeasonService seasons, ActivityClock activityClock, TimeProvider clock,
        SessionRegistry sessions, GameLoop loop, Deadlines deadlines, NewActivityService activities)
    {
        this._data = data; this._character = character; this._pets = pets; this._roles = roles;
        this._functions = functions; this._seasons = seasons; this._activityClock = activityClock; this._clock = clock;
        this._deadlines = deadlines; this._loop = loop;
        character.StateChanged.Subscribe(QueueRefresh);
        activities.ProjectionChanged.Subscribe(QueueRefresh);
    }

    private sealed class LotterySave
    {
        public byte[] Data { get; set; } = [];
        public long Day { get; set; }
    }

    private static long[] Flat(JsonElement row, string key) => row.TryGetField(key, out var values)
        && values.ValueKind == JsonValueKind.Array
        ? [.. values.EnumerateArray().Select(v => (long)(GameData.Number(v) ?? 0))] : [];

    private bool Open(GameSession session, JsonElement draw)
    {
        long function = GameData.Int(draw, "_iFunctionID");
        if (function > 0 && !_functions.IsOpen(session, function)) return false;
        long activityId = GameData.Int(draw, "_iNewAct");
        if (activityId == 0) return true;
        if (session.Activities.NewActivities?.ActivityInfo.ContainsKey(activityId) != true
            || _data.Row("NewActivityConfig", activityId) is not { } activity) return false;
        if (activity.TryGetField("_kMultiverseArray", out var books) && books.ValueKind == JsonValueKind.Array)
        {
            bool applies = false;
            foreach (var book in books.EnumerateArray())
            {
                var value = GameData.Number(book);
                if (value is 0 || value == (session.SeasonState?.PlayBookId ?? _seasons.PlayBook)) { applies = true; break; }
            }
            if (!applies) return false;
        }
        long now = _clock.GetUtcNow().ToUnixTimeSeconds();
        return _functions.ConditionMet(session, GameData.Int(activity, "_kOpenCondition"))
            && _activityClock.ResolveActivity(activity, now, session.Role!.CreateTime, _seasons.PlayBook).Contains(now);
    }

    private static bool MaxDrawOpen(JsonElement row) =>
        row.TryGetField("_kMaxRoll", out var rolls) && rolls.ValueKind == JsonValueKind.Array
        && rolls.GetArrayLength() == 2 && (long)(GameData.Number(rolls[0]) ?? 0) > 0 && (long)(GameData.Number(rolls[1]) ?? 0) > 0;

    private DBLotteryData Project(GameSession session, DBLotteryData source, bool resetDay) =>
        ProjectCore(session, source, resetDay, reconcile: false);

    // Pass progress requests a refresh after every kill. Reconcile still checks every opening condition,
    // but only needs a private tree for a real change. Draws always get an independent, writable copy.
    private DBLotteryData ProjectCore(GameSession session, DBLotteryData source, bool resetDay, bool reconcile)
    {
        var next = reconcile && !resetDay ? source : source.Clone();
        if (resetDay)
        {
            foreach (var (poolId, state) in next.LotteryPool)
            {
                if (_data.Row("DrawConfig", poolId) is { } draw && Flat(draw, "_kMaxCnt") is [1, ..])
                    state.DailyCount = 0;
            }
            next.DailyRecord.Clear();
        }
        foreach (var row in _data.Table("DrawConfig").Values)
        {
            int id = checked((int)GameData.Int(row, "_iID"));
            if (id <= 0) continue;
            bool open = Open(session, row), maxDraw = MaxDrawOpen(row);
            var draw = new DrawConfig(row);
            if (ReferenceEquals(source, next))
            {
                if (source.LotteryPool.TryGetValue(id, out var stored) && stored.PoolId == id &&
                    stored.IsOpen == open && stored.MaxDrawTypeOpen == maxDraw &&
                    (draw.GuaranteedCnt <= 0 || !NeedsPityMigration(draw, source))) continue;
                next = source.Clone();
            }
            if (!next.LotteryPool.TryGetValue(id, out var pool)) next.LotteryPool[id] = pool = new LotteryPoolData { PoolId = id };
            pool.PoolId = id;
            pool.IsOpen = open;
            pool.MaxDrawTypeOpen = maxDraw;
            // A pity record kept under the row's type before (#730) moves to its id here too, so the panel shows it at login
            // (only a type no other row shares: 200 and 201; the pet pools' 103-120 share theirs).
            if (draw.GuaranteedCnt > 0) PityKey(row, next);
        }
        return next;
    }

    internal static byte[] Pack(DBLotteryData data, long day) =>
        JsonSerializer.SerializeToUtf8Bytes(new LotterySave { Data = data.ToByteArray(), Day = day });

    public async Task LoginAsync(GameSession session)
    {
        byte[]? saved = _roles.LoadLottery(session.Role!.Id);
        var envelope = saved == null ? null : JsonSerializer.Deserialize<LotterySave>(saved);
        var loaded = envelope?.Data.Length > 0 ? DBLotteryData.Parser.ParseFrom(envelope.Data) : new DBLotteryData();
        long day = _activityClock.Day(_clock.GetUtcNow().ToUnixTimeSeconds());
        var projected = Project(session, loaded, envelope?.Day != day);
        var packed = Pack(projected, day);
        if (!_roles.BlobUnchanged(session.Role.Id, "lottery", packed))
        {
            var initial = _roles.NewTransaction();
            initial.RoleBlob(session.Role.Id, "lottery", packed);
            await _roles.CommitAsync(initial, "lottery/login-reconcile");
        }
        session.Activities.Lottery = projected;
        session.Activities.LotteryDay = day;
        await CharacterService.SyncAsync(session, LotterySync, session.Activities.Lottery.Clone());
        Schedule(session);
    }

    /// <summary>Recompute banner availability on task/function, season and clock changes before the next draw.</summary>
    public Task ReconcileAsync(GameSession session) => _loop.IsOnLoop
        ? ReconcileAsync(session, _deadlines.Capture(session))
        : _loop.InvokeAsync(() => ReconcileAsync(session, _deadlines.Capture(session)));

    private async Task ReconcileAsync(GameSession session, DeadlineLease attachment)
    {
        if (!session.Activities.ActivitiesReady || session.Activities.Lottery == null || session.Role == null) return;
        bool succeeded = false;
        var role = session.Role;
        if (role == null) return;
        var roleAttachment = session.Attachment;
        var owners = _loop.Owners ?? throw new InvalidOperationException("Lottery needs an owner registry.");
        using var scope = await owners.EnterWithGateAsync("lottery/reconcile", session.ActivityGate,
            [ReservationKey.Role(role.Id)]);
        try
        {
            if (!session.Activities.ActivitiesReady || session.Activities.Lottery == null || session.Role == null
                || !ReferenceEquals(session.Attachment, roleAttachment) || !_deadlines.IsCurrent(session, attachment)) return;
            long day = _activityClock.Day(_clock.GetUtcNow().ToUnixTimeSeconds());
            var projected = ProjectCore(session, session.Activities.Lottery, session.Activities.LotteryDay != day, reconcile: true);
            if (session.Activities.LotteryDay == day && session.Activities.Lottery.Equals(projected)) { succeeded = true; return; }
            var builder = _roles.NewTransaction();
            builder.RoleBlob(role.Id, "lottery", Pack(projected, day));
            await _roles.CommitAsync(builder, "lottery/reconcile");
            session.Activities.Lottery = projected;
            session.Activities.LotteryDay = day;
            await CharacterService.SyncAsync(session, LotterySync, projected.Clone());
            succeeded = true;
        }
        finally
        {
            session.ActivityGate.Release();
            if (_deadlines.IsCurrent(session, attachment))
            {
                if (succeeded) Schedule(session);
                else _deadlines.Set(session, nameof(LotteryService), _clock.GetUtcNow().AddSeconds(1), OnDeadlineAsync);
            }
        }
    }

    private void QueueRefresh(GameSession session)
    {
        if (!session.Activities.ActivitiesReady || session.Activities.Lottery == null) return;
        // The deadline slot is the session's: a change on another loop (a world service's commit) refreshes on its loop.
        if (_loop.OffOwnerLoop(session))
        {
            long? role = session.Role?.Id;
            int serial = session.AccountEntitySerial;
            _loop.PostOwned(session, () =>
            {
                if (session.Role?.Id == role && session.AccountEntitySerial == serial) QueueRefresh(session);
                return Task.CompletedTask;
            });
            return;
        }
        var attachment = _deadlines.Capture(session);
        if (attachment.AttachmentGeneration == 0) return;
        var key = (session, attachment.AttachmentGeneration);
        lock (_queued) if (!_queued.Add(key)) return; // the session's loop: under E2 several map loops at once
        _loop.PostOwned(session, async () =>
        {
            try { if (_deadlines.IsCurrent(session, attachment)) await ReconcileAsync(session); }
            finally { lock (_queued) _queued.Remove(key); }
        }, "lottery projection", discarded: () => { lock (_queued) _queued.Remove(key); });
    }

    /// <summary>Daily counters change at civil midnight; banners at their configured window boundaries.</summary>
    private void Schedule(GameSession session)
    {
        if (session.Role == null || session.Activities.Lottery == null) return;
        long now = _clock.GetUtcNow().ToUnixTimeSeconds();
        var tomorrow = _clock.GetLocalNow().Date.AddDays(1);
        long next = new DateTimeOffset(tomorrow, _clock.LocalTimeZone.GetUtcOffset(tomorrow)).ToUnixTimeSeconds();
        foreach (var draw in _data.Table("DrawConfig").Values)
        {
            if (_data.Row("NewActivityConfig", GameData.Int(draw, "_iNewAct")) is not { } activity) continue;
            var window = _activityClock.ResolveActivity(activity, now, session.Role.CreateTime, _seasons.PlayBook);
            if (window.Start > now) next = Math.Min(next, window.Start);
            if (window.End > now) next = Math.Min(next, window.End);
        }
        _deadlines.Set(session, nameof(LotteryService), DateTimeOffset.FromUnixTimeSeconds(next), OnDeadlineAsync);
    }

    private Task OnDeadlineAsync(GameSession session, DateTimeOffset due, DeadlineLease lease, CancellationToken cancellation)
        => ReconcileAsync(session, lease);

    private sealed record Outcome(int Kind, int Id, int Count, int Group);

    private Outcome? Roll(IReadOnlySet<long> groups)
    {
        var rows = _data.Table("DrawPoolConfig").Values.Where(row => groups.Contains(GameData.Int(row, "_iGroupID"))
            && GameData.Int(row, "_iWeight") > 0 && Candidates(row).Count > 0).ToArray();
        long total = rows.Sum(row => GameData.Int(row, "_iWeight"));
        if (total <= 0) return null;
        long roll = Random.Shared.NextInt64(total);
        foreach (var row in rows)
        {
            roll -= GameData.Int(row, "_iWeight");
            if (roll >= 0) continue;
            var choices = Candidates(row);
            var selected = choices[Random.Shared.Next(choices.Count)];
            return selected with { Group = checked((int)GameData.Int(row, "_iGroupID")) };
        }
        return null;
    }

    private List<Outcome> Candidates(JsonElement row)
    {
        var results = new List<Outcome>();
        if (!row.TryGetField("_kItem", out var value) || value.ValueKind != JsonValueKind.Array) return results;
        foreach (var tuple in value.EnumerateArray())
        {
            if (tuple.ValueKind != JsonValueKind.Array || tuple.GetArrayLength() != 3) continue;
            int kind = checked((int)(GameData.Number(tuple[0]) ?? 0));
            int id = checked((int)(GameData.Number(tuple[1]) ?? 0));
            int count = checked((int)(GameData.Number(tuple[2]) ?? 0));
            if (count > 0 && (kind == 1 && count == 1 && _data.Row("PetBaseConfig", id) != null
                    || kind == 2 && _data.Row("ItemConfig", id) != null)) results.Add(new(kind, id, count, 0));
        }
        return results;
    }

    /// <summary>LC_LotteryServer.SendLotteryReq and LC_DAL_AppearanceLottery response parser.</summary>
    public async Task DrawAsync(GameSession session, LotteryReq request)
    {
        var role = session.Role;
        if (role == null)
        {
            await session.SendGameAsync(DrawRequest, new LotteryResp
            {
                Result = ErrorCodes.FeatureUnavailable,
                Type = request.Type, PoolData = new LotteryPoolData { PoolId = request.PoolId }
            });
            return;
        }
        var attachment = session.Attachment;
        var owners = _loop.Owners ?? throw new InvalidOperationException("Lottery needs an owner registry.");
        using var scope = await owners.EnterWithGateAsync("lottery/draw", session.ActivityGate,
            [ReservationKey.Role(role.Id)]); // the whole role: a per-role entity key added nothing
        try
        {
            if (!session.Activities.ActivitiesReady || !ReferenceEquals(session.Attachment, attachment)
                || session.Role?.Id != role.Id || session.Activities.Lottery == null || session.Pets == null)
            {
                await session.SendGameAsync(DrawRequest, new LotteryResp
                {
                    Result = ErrorCodes.FeatureUnavailable, Type = request.Type,
                    PoolData = new LotteryPoolData { PoolId = request.PoolId },
                });
                return;
            }
            var row = _data.Row("DrawConfig", request.PoolId);
            long day = _activityClock.Day(_clock.GetUtcNow().ToUnixTimeSeconds());
            var next = Project(session, session.Activities.Lottery ?? new DBLotteryData(), session.Activities.LotteryDay != day);
            var response = new LotteryResp
            {
                Type = request.Type,
                PoolData = next.LotteryPool.GetValueOrDefault(request.PoolId)?.Clone() ?? new LotteryPoolData { PoolId = request.PoolId }
            };
            int code = ValidateDraw(session, request, row, response.PoolData, out int ticket, out int count);
            if (code == 0)
            {
                var petState = session.Pets!.Clone();
                var goods = new List<AwardGrant>();
                code = RollDrawOutcomes(row!.Value, request, count, next, petState, goods, response, out int pityKey, out var pity);
                if (code == 0)
                    code = await CommitDrawAsync(new DrawCommit(session, role, request, row.Value, day, next, petState,
                        goods, ticket, count, pityKey, pity, response));
            }
            if (code != 0) response.ItemList.Clear();
            response.Result = code;
            await session.SendGameAsync(DrawRequest, response);
        }
        finally { session.ActivityGate.Release(); }
    }

    private sealed record DrawCommit(GameSession Session, Role Role, LotteryReq Request, JsonElement Row, long Day,
        DBLotteryData Next, DBPetInfo PetState, List<AwardGrant> Goods, int Ticket, int Count, int PityKey,
        LotteryPityRecord Pity, LotteryResp Response);

    private int ValidateDraw(GameSession session, LotteryReq request, JsonElement? row, LotteryPoolData pool,
        out int ticket, out int count)
    {
        ticket = count = 0;
        if (row == null || request.PoolId <= 0) return ErrorCodes.Parameter;
        if (!pool.IsOpen) return ErrorCodes.ActivityClosed;
        string field = request.Type switch
        {
            ELotteryPoolType.GachaCountMin => "_kMinRoll",
            ELotteryPoolType.GachaCountMid => "_kMidRoll",
            ELotteryPoolType.GachaCountMax => "_kMaxRoll",
            _ => "",
        };
        long[] mode = field.Length > 0 ? Flat(row.Value, field) : [];
        if (mode.Length != 2 || mode[0] <= 0 || mode[1] <= 0 || mode[1] > 50) return ErrorCodes.Parameter;
        count = (int)mode[1];
        ticket = checked((int)mode[0]);
        long[] limit = Flat(row.Value, "_kMaxCnt");
        if (limit.Length != 2 || limit[0] is not (1 or 2) || limit[1] <= 0 || (long)pool.DailyCount + count > limit[1])
            return ErrorCodes.AttemptsExhausted;
        if (_character.CountOf(session, ticket) < count) return ErrorCodes.ItemsShort;
        return session.Pets == null ? ErrorCodes.FeatureUnavailable : 0;
    }

    /// <summary>
    /// The draw's own DrawConfig._iID (issue #730): UI_Sys_LotteryWidgetCtrl and UI_Sys_LotteryGetWidgetCtrl show "Draw ${1} more
    /// times" as _iGuaranteedCnt minus AppearanceLotteryPoolPityInfo[_iID].m_iPityCount, and LC_DAL_AppearanceLottery copies
    /// pityRecords' keys as they come. A record kept under the row's _iType before is carried over when no other row shares that
    /// type, so draws already made still count.
    /// </summary>
    private int PityKey(JsonElement row, DBLotteryData next)
    {
        var draw = new DrawConfig(row);
        int id = checked((int)draw.Id), type = checked((int)draw.Type);
        if (NeedsPityMigration(draw, next))
        {
            next.PityRecords[id] = next.PityRecords[type];
            next.PityRecords.Remove(type);
        }
        return id;
    }

    private bool NeedsPityMigration(DrawConfig draw, DBLotteryData state)
    {
        int id = checked((int)draw.Id), type = checked((int)draw.Type);
        if (id == type || state.PityRecords.ContainsKey(id) || !state.PityRecords.ContainsKey(type)) return false;
        int count = 0;
        foreach (var row in _data.Table("DrawConfig").Values)
            if (new DrawConfig(row).Type == type && ++count > 1) return false;
        return count == 1;
    }

    private int RollDrawOutcomes(JsonElement row, LotteryReq request, int count, DBLotteryData next, DBPetInfo petState,
        List<AwardGrant> goods, LotteryResp response, out int pityKey, out LotteryPityRecord pity)
    {
        var groups = Flat(row, "_kSubBanner").ToHashSet();
        var guaranteed = Flat(row, "_kGuaranteedBanner").ToHashSet();
        pityKey = PityKey(row, next);
        if (!next.PityRecords.TryGetValue(pityKey, out pity!)) next.PityRecords[pityKey] = pity = new LotteryPityRecord();
        int guarantee = checked((int)GameData.Int(row, "_iGuaranteedCnt"));
        for (int index = 0; index < count; index++)
        {
            bool forced = guarantee > 0 && pity.PityCount + 1 >= guarantee;
            var outcome = Roll(forced ? guaranteed : groups);
            if (outcome == null) return ErrorCodes.ItemNoConfig;
            bool hit = guaranteed.Contains(outcome.Group);
            pity.TotalCount++;
            pity.PityCount = hit ? 0 : pity.PityCount + 1;
            pity.MustCount = guarantee;
            if (forced) pity.HitPityCount++;
            var result = new LotteryItemData
            {
                ItemId = outcome.Id, ItemCount = outcome.Count,
                IsPet = outcome.Kind == 1, PoolId = request.PoolId
            };
            if (outcome.Kind == 1)
            {
                if (!_pets.TryStageLotteryPet(petState, outcome.Id, out var broken)) return ErrorCodes.PetNoConfig;
                if (broken is { } material)
                {
                    result.IsBroken = true;
                    goods.Add(new AwardGrant(material.Entry, material.Count));
                }
            }
            else goods.Add(new AwardGrant(outcome.Id, outcome.Count));
            response.ItemList.Add(result);
        }
        return 0;
    }

    private async Task<int> CommitDrawAsync(DrawCommit draw)
    {
        var (session, role, request, row, day, next, petState, goods, ticket, count, pityKey, pity, response) = draw;
        long[] bonus = Flat(row, "_kRollNum");
        if (bonus is [> 0, > 0] && _data.Row("ItemConfig", bonus[0]) != null)
            goods.Add(new AwardGrant(checked((int)bonus[0]), checked((int)(bonus[1] * count))));
        next.LotteryPool[request.PoolId].DailyCount += count;
        next.DailyRecord[request.PoolId] = new LotteryModuleDailyCount { Count = next.LotteryPool[request.PoolId].DailyCount };
        _pets.FinalizeLotteryPets(petState);
        byte[] saved = Pack(next, day), petBytes = petState.ToByteArray();
        // A draw with a pet result uses the pet family envelope (pet legs and refunds); any other draw uses the
        // 13f event envelope. One builder carries one envelope.
        bool petDraw = response.ItemList.Any(result => result.IsPet);
        var familyEconomy = petDraw
            ? _pets.LotteryEconomy(session, request.PoolId, ticket, count, petState, saved,
                [.. goods.Select(grant => (grant.Entry, grant.Count))], response.ItemList)
            : null;
        // The client sends no request ID. The source is the server-admitted draw sequence;
        // a later request starts a new sequence only after this commit publishes pity state.
        string sourceKey = $"lottery/draw/{role.Id}/{pityKey}/{pity.TotalCount}";
        var resolved = response.ItemList.Select(item => new
        {
            item.ItemId, item.ItemCount, item.IsPet, item.IsBroken, item.PoolId
        }).ToArray();
        var economy = petDraw ? null : EventEconomy.ForRole(_data, session, "lottery-draw", sourceKey,
            [(ticket, (long)count)], goods,
            new
            {
                request.PoolId, Type = (int)request.Type, Day = day, Results = resolved,
                Lottery = Convert.ToBase64String(saved), Pets = Convert.ToBase64String(petBytes)
            });
        if (!await _character.ApplyAwardAsync(session, new AwardPlan(0, 0, goods),
                costs: [(ticket, count)], persist: transaction =>
                {
                    transaction.RoleBlob(role.Id, "lottery", saved);
                    transaction.RoleBlob(role.Id, "pets", petBytes);
                    if (economy != null) transaction.WithEventEconomy(economy);
                }, stateLockHeld: true, committed: () =>
                {
                    session.Activities.Lottery = next;
                    session.Activities.LotteryDay = day;
                    session.Pets = petState;
                }, familyEconomy: familyEconomy)) return ErrorCodes.ItemsShort;
        await CharacterService.SyncAsync(session, LotterySync, next.Clone());
        await _pets.SyncLotteryPetsAsync(session);
        response.PoolData = next.LotteryPool[request.PoolId].Clone();
        foreach (var (key, value) in next.PityRecords) response.PityRecords[key] = value.Clone();
        return 0;
    }
}
