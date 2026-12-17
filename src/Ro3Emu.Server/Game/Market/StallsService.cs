using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Player and system stalls (LC_DAL_Stall and LC_StallHelper). 5058 is metadata;
/// 33408/33411 and 33409/33413 own the seller/buyer stock views. MarketStore commits escrow and mail together.
/// Uncaptured backend policies are marked (inferred) at their implementation sites.
/// </summary>
public sealed partial class StallsService
{
    public const uint Sync = 5058, Start = 33401, Put = 33403, Remove = 33404, Update = 33405, Buy = 33406,
        End = 33407, Info = 33408, View = 33409, Rename = 33410, Change = 33411, BuyerChange = 33413,
        Leave = 33414, Prices = 33415, Settlement = 33416, Top = 33417, Share = 33418;
    internal const string Kind = "stall";
    private readonly MarketStore _market;
    private readonly GameData _data;
    private readonly CharacterService _character;
    private readonly TradeService _trade;
    private readonly RoleStore _roles;
    private readonly SessionRegistry _sessions;
    private readonly FunctionService _functions;
    private readonly SeasonService _seasons;
    private readonly World _world;
    private readonly PublicLineManager _lines;
    private readonly TimeProvider _clock;
    private readonly GameLoop _loop;
    private readonly int _nameMaxLength;
    private readonly Dictionary<(string Key, int Line), StallActor> _actors = [];
    private long _nextProjectionId = StallActor.ProjectionIdBase;
    /// <summary>The open public lines. Each map's loop opens and retires its own (SceneService.PublicLineOpened), several at
    /// once with threaded loops (a HashSet here broke when two lines opened together in a soak, 17.12).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<RuntimeMapKey, bool> _activeLines = new();
    private readonly Dictionary<RuntimeMapKey, int> _pendingProjections = [];
    private readonly Dictionary<RuntimeMapKey, int> _openingClaims = [];
    private readonly Dictionary<RuntimeMapKey, HashSet<string>> _pinnedPlayerStalls = [];
    private readonly Dictionary<long, long> _lastShare = [];
    // Visited public scenes whose system stalls the one-second maintenance populates, replaces and restocks (
    // logins and scene loads add their scene). Before, one scene (the last loaded) was kept.
    /// <summary>Scenes the maintenance keeps: map loops read it on a scene load, the world's loop adds to it.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _maintenanceScenes = new();
    private readonly StallTaxChecks _taxChecks = new();
    internal Func<Task>? OpeningCommittedForTests { get; set; }

    public StallsService(MarketStore market, GameData data, CharacterService character, TradeService trade,
        RoleStore roles, SessionRegistry sessions, FunctionService functions, SeasonService seasons,
        World world, SceneService scenes, PublicLineManager lines, TimeProvider clock, GameLoop loop,
        Microsoft.Extensions.Options.IOptions<ServerOptions> options)
    {
        this._market = market; this._data = data; this._character = character; this._trade = trade; this._roles = roles;
        this._sessions = sessions; this._functions = functions; this._seasons = seasons; this._world = world;
        this._lines = lines; this._clock = clock; this._loop = loop; _nameMaxLength = options.Value.StallNameMaxLength;
        // The realm-wide stall maintenance (stall collection, owner roles, AOI actors) no longer runs inside the
        // scene's hook scope, nor delays the scene handoff. A scene's first visit starts its system stall population
        // as its own operation; later loads of a visited scene leave it to the one-second maintenance.
        scenes.Loaded.Subscribe(s => { PopulateFirstVisit(s); return Task.CompletedTask; });
        scenes.Leaving.Subscribe(s => { s.Social.ViewedStall = s.Social.ViewedSystemStall = 0; return Task.CompletedTask; });
        scenes.PublicLineOpened.Subscribe(ActivateLine);
        lines.HasPendingWork.Subscribe(HasPendingWork);
        lines.Retiring.Subscribe(RetireLineAsync, order: PublicLineManager.RetireOrderStalls);
        loop.ScheduleRuntimeOnWorld(TimeSpan.FromSeconds(1), MaintainAsync);
    }

    /// <summary>JSON escrow records contain complete instance clones, including enchantments and string itemInfos.</summary>
    public sealed class StallRow
    {
        public string Key { get; set; } = "";
        public long Owner { get; set; }
        public long SystemId { get; set; }
        public long Scene { get; set; }
        public int LineNumber { get; set; } = 1; // Player stall's opening line; system stock is shared across lines.
        public string Title { get; set; } = "";
        public string OwnerName { get; set; } = "";
        public int Career { get; set; }
        public int Sex { get; set; }
        public int Level { get; set; }
        public int Area { get; set; } = 1;
        public Dictionary<int, int> Appearance { get; set; } = [];
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        /// <summary>The owner's facing when the stall opened (EntityBase.face): the stall stands as its owner did
        /// (inferred: the client draws the stall from EntityBase.face like any unit; no capture shows the original's value).</summary>
        public float Face { get; set; }
        public long OpenTime { get; set; }
        public long Timeout { get; set; }
        public long RestockTime { get; set; }
        public int MaxGrid { get; set; }
        public long NextItemId { get; set; } = 1;
        public bool Ended { get; set; }
        public int EndMailId { get; set; }
        public List<StallItem> Stock { get; set; } = [];
        public List<byte[]> Records { get; set; } = [];
        public Dictionary<int, long> Gains { get; set; } = [];
        public long TaxRate { get; set; }
    }

    public sealed class StallItem
    {
        public long Id { get; set; }
        public InvItem Item { get; set; } = new();
        public int Price { get; set; }
        public int Currency { get; set; }
        public int SystemConfig { get; set; }
        public Dictionary<long, int> Bought { get; set; } = [];
    }

    public async Task LoginAsync(GameSession s)
    {
        s.Social.ViewedStall = s.Social.ViewedSystemStall = 0;
        s.Social.Stalls = _roles.LoadStalls(s.Role!.Id) is { } saved ? DBStallsInfo.Parser.ParseFrom(saved) : NewMetadata();
        await CharacterService.SyncAsync(s, Sync, s.Social.Stalls.Clone());
        // The login no longer runs the realm stall maintenance (it reserved the stall collection and its
        // participants, and published AOI actors under Realm). The one-second maintenance restores and settles the
        // stalls; the login's scene load populates a first-visited scene's system stalls.
    }

    public async Task<bool> HandleAsync(GameSession s, uint id, ReadOnlyMemory<byte> body)
    {
        if (id is < Start or > Share) return false;
        await RefreshWorldAsync(s);
        switch (id)
        {
            case Start: await StartAsync(s, PlayerStartStallsReq.Parser.ParseFrom(body.Span)); break;
            case Put: await PutAsync(s, PlayerStallsPutItemReq.Parser.ParseFrom(body.Span)); break;
            case Remove: await RemoveAsync(s, PlayerStallsRemoveItemReq.Parser.ParseFrom(body.Span)); break;
            case Update: await UpdateAsync(s, PlayerStallsUpdateItemPriceReq.Parser.ParseFrom(body.Span)); break;
            case Buy: await BuyAsync(s, PlayerStallsBuyItemReq.Parser.ParseFrom(body.Span)); break;
            case End: await EndAsync(s); break;
            case Info: await InfoAsync(s); break;
            case View: await ViewAsync(s, PlayerStallsSyncBuyerStallsInfoReq.Parser.ParseFrom(body.Span)); break;
            case Rename: await RenameAsync(s, PlayerUpdateStallsNameReq.Parser.ParseFrom(body.Span)); break;
            case Leave: s.Social.ViewedStall = s.Social.ViewedSystemStall = 0; break; // DAL sends this empty; no bound response.
            case Prices: await PricesAsync(s, PlayerStallsQueryItemPriceReq.Parser.ParseFrom(body.Span)); break;
            case Top: await TopAsync(s, PlayerStallsTopItemReq.Parser.ParseFrom(body.Span)); break;
            case Share: await ShareAsync(s, PlayerStallsShareCheckReq.Parser.ParseFrom(body.Span)); break;
            default: return false; // 33402's types are absent; 33411/13/16 are server-only.
        }
        return true;
    }

    private long Now => _clock.GetUtcNow().ToUnixTimeSeconds();
    private static long[] Numbers(JsonElement x) => x.ValueKind == JsonValueKind.Array ? [.. x.EnumerateArray().Select(v => (long)(GameData.Number(v) ?? 0))] : [];
    private static long[] Field(JsonElement row, string name) => row.TryGetProperty(name, out var x) ? Numbers(x) : [];
    private static string PlayerKey(long id) => "p:" + id.ToString(CultureInfo.InvariantCulture);
    private static string SystemKey(long id) => "s:" + id.ToString(CultureInfo.InvariantCulture);
    private static bool Active(StallRow? row) => row is { Ended: false };
    private StallRow? Own(MarketTransaction tx, GameSession s) => tx.Get<StallRow>(Kind, PlayerKey(s.Role!.Id));

    private bool InSeason(JsonElement row)
    {
        var books = Field(row, "_kMultiverseArray");
        return books.Length == 0 || books.Contains(0) || books.Contains(_seasons.PlayBook);
    }

    /// <summary>CheckCanStall in Lua_CFG_TradeConfig accepts _iTrade == Stall (2), not TradeAndStall (3).</summary>
    private JsonElement? SaleConfig(int entry) => _data.Row("TradeConfig", entry) is { } row
        && GameData.Int(row, "_iTrade") == 2 && InSeason(row) ? row : null;

    /// <summary>
    /// DAL 2064–2221: Top uses 10/10; ordinary steps are floor(base*percent/10+0.5).
    /// Choosing the configured stable range without hidden server supply dynamics is (inferred).
    /// </summary>
    private static (int Min, int Max) Range(JsonElement row)
    {
        var range = Field(row, "_kStableRange");
        if (GameData.Int(row, "_iTradeType") == 1 || range.Length < 2) return (10, 10);
        return ((int)Math.Clamp(range[0], 1, 1000), (int)Math.Clamp(range[1], range[0], 1000));
    }

    private bool ValidPrice(JsonElement row, int price, int currency)
    {
        if (price <= 0 || price > (Data.Config.PublicParams.Of(_data).TradeLimitPrice ?? 999999999) || currency != GameData.Int(row, "_iMoney")) return false;
        var (min, max) = Range(row);
        long basis = GameData.Int(row, "_iBasePrice");
        return Enumerable.Range(min, max - min + 1).Any(step => (basis * step + 5) / 10 == price);
    }

    private async Task PricesAsync(GameSession s, PlayerStallsQueryItemPriceReq req)
    {
        var reply = new PlayerStallsQueryItemPriceResp();
        foreach (long id in req.ItemID.Distinct())
        {
            if (id is <= 0 or > int.MaxValue || SaleConfig((int)id) is not { } row) { reply.Result = ErrorCodes.NotForSale; break; }
            var (min, max) = Range(row);
            reply.ItemPrice[id] = new StallItemPrice { MinPercent = min, MaxPercent = max };
        }
        if (req.ItemID.Count == 0) reply.Result = ErrorCodes.Parameter;
        await s.SendGameAsync(Prices, reply);
    }

    private StallsBaseInfo Base(StallRow row, int line = 0) => new()
    {
        StallsID = row.Owner, SystemStallID = row.SystemId, StallsTitle = row.Title,
        SceneID = 1, SceneEntryID = row.Scene, SceneLineNum = line > 0 ? line : row.LineNumber, OpenTs = row.OpenTime,
    };

    private StallsItemInfo ItemView(StallItem item) => new()
    {
        StallsItemID = item.Id, Itembase = _character.ItemInfoOf(item.Item), Price = item.Price,
        Pricetype = item.Currency, SystemStallCfgID = item.SystemConfig,
    };

    private StallsInfo SellerView(StallRow row)
    {
        var info = new StallsInfo
        {
            Baseinfo = Base(row), Timeout = row.Timeout, Pos = new Vec3 { X = row.X, Y = row.Y, Z = row.Z },
            Maxgrid = row.MaxGrid, BEnd = row.Ended, EndMailid = row.EndMailId,
            CurTax = new LongLongPair { Key = row.TaxRate },
        };
        info.Itembase.Add(row.Stock.Select(ItemView));
        info.Allgainmoney.Add(row.Gains);
        info.Record.Add(row.Records.Select(StallsRecord.Parser.ParseFrom));
        return info;
    }

    private StallsSyncToBuyerInfo BuyerView(StallRow row, int line = 0)
    {
        var info = new StallsSyncToBuyerInfo
        {
            Baseinfo = Base(row, line), Timeout = row.Timeout, Pos = new Vec3 { X = row.X, Y = row.Y, Z = row.Z },
            SceneEntryID = row.Scene, SceneLineNum = line > 0 ? line : row.LineNumber, BEnd = row.Ended,
            Avatarinfo = new PlayerAvatarInfo { Sendid = row.Owner, Sendername = row.OwnerName, Area = row.Area, Level = row.Level, Job = row.Career },
        };
        info.Itembase.Add(row.Stock.Select(ItemView));
        return info;
    }

    private long WeekStart()
    {
        // Monday 00:00 UTC is the (inferred) weekly reset boundary; no original timezone was recovered.
        var day = _clock.GetUtcNow().Date;
        return new DateTimeOffset(day.AddDays(-(((int)day.DayOfWeek + 6) % 7)), TimeSpan.Zero).ToUnixTimeSeconds();
    }

    private long TaxRate(long gross) => _data.Table("TradeConfigTax").Values.OrderBy(r => GameData.Int(r, "_iAmountBooth"))
        .Where(r => gross >= GameData.Int(r, "_iAmountBooth")).Select(r => GameData.Int(r, "_iTaxBooth")).LastOrDefault();

    private DBStallsInfo NewMetadata() => new()
    {
        WeekMoney = new LongLongPair { Key = WeekStart() }, CurTax = new LongLongPair { Key = TaxRate(0) },
    };

    private DBStallsInfo Metadata(MarketTransaction tx, long owner, long? week = null)
    {
        long current = week ?? WeekStart();
        var info = tx.LoadBlob(owner, "stalls_info") is { } blob ? DBStallsInfo.Parser.ParseFrom(blob) : NewMetadata();
        if (info.WeekMoney == null || info.WeekMoney.Key != current) info.WeekMoney = new LongLongPair { Key = current };
        info.CurTax = new LongLongPair { Key = TaxRate(info.WeekMoney.Value) };
        return info;
    }

    private void Save(MarketTransaction tx, StallRow row, DBStallsInfo? meta = null)
    {
        tx.Put(Kind, row.Key, row);
        if (row.Owner == 0) return;
        meta ??= Metadata(tx, row.Owner);
        meta.StallsSceneID = row.Ended ? 0 : 1;
        meta.StallEndTs = row.Ended ? 0 : row.Timeout;
        meta.CurTax = new LongLongPair { Key = row.TaxRate };
        tx.SaveBlob(row.Owner, "stalls_info", meta.ToByteArray());
    }

    public void ActivateLine(RuntimeMapKey runtime)
    {
        if (runtime.Kind == RuntimeMapKind.PublicLine) _activeLines.TryAdd(runtime, true);
    }

    public bool HasPendingWork(RuntimeMapKey runtime) => _pendingProjections.GetValueOrDefault(runtime) > 0
        || _openingClaims.GetValueOrDefault(runtime) > 0
        || _pinnedPlayerStalls.TryGetValue(runtime, out var pinned) && pinned.Count > 0;

    private void OpeningStart(RuntimeMapKey runtime) => _openingClaims[runtime] = _openingClaims.GetValueOrDefault(runtime) + 1;

    private void OpeningEnd(RuntimeMapKey runtime)
    {
        if (_openingClaims.GetValueOrDefault(runtime) <= 1) _openingClaims.Remove(runtime);
        else _openingClaims[runtime]--;
    }

    private void Pin(StallRow row)
    {
        if (row.Owner == 0) return;
        var runtime = RuntimeMapKey.Public(row.Scene, row.LineNumber);
        if (row.Ended)
        {
            if (_pinnedPlayerStalls.TryGetValue(runtime, out var pinned) && pinned.Remove(row.Key) && pinned.Count == 0)
                _pinnedPlayerStalls.Remove(runtime);
        }
        else
        {
            if (!_pinnedPlayerStalls.TryGetValue(runtime, out var pinned)) _pinnedPlayerStalls[runtime] = pinned = [];
            pinned.Add(row.Key);
        }
    }

    /// <summary>Remove only this line's AOI projections; persisted player escrow remains on its opening line.</summary>
    public async Task RetireLineAsync(RuntimeMapKey runtime)
    {
        if (HasPendingWork(runtime)) throw new InvalidOperationException($"Line {runtime} still owns a player stall or projection.");
        _activeLines.TryRemove(runtime, out _);
        foreach (var actor in _actors.Where(x => x.Key.Line == runtime.LineNumber && x.Value.Row.Scene == runtime.SceneEntry)
                     .Select(x => x.Value).ToArray())
        {
            _actors.Remove((actor.Row.Key, runtime.LineNumber));
            await _world.RemoveUnitAsync(actor);
        }
    }

    private void ProjectionStart(RuntimeMapKey runtime) => _pendingProjections[runtime] = _pendingProjections.GetValueOrDefault(runtime) + 1;
    private void ProjectionEnd(RuntimeMapKey runtime)
    {
        if (_pendingProjections.GetValueOrDefault(runtime) <= 1) _pendingProjections.Remove(runtime);
        else _pendingProjections[runtime]--;
    }

    /// <summary>
    /// Post-commit delivery; AOI actor and both UI views always reflect the same durable escrow. The projection's realm
    /// scope is the world's (stage E1.5): a seller's or buyer's request hops there, its views go out on each player's loop.
    /// Under a held durable scope (none today) it runs in place and borrows that scope.
    /// </summary>
    private Task PublishAsync(StallRow row, bool notify = true, Func<StallRow, Task>? beforeProjection = null) =>
        _loop.Owners?.Current is { RuntimeOnly: false }
            ? PublishOnWorldAsync(row, notify, beforeProjection)
            : _loop.OnWorldAsync(() => PublishOnWorldAsync(row, notify, beforeProjection));

    private async Task PublishOnWorldAsync(StallRow row, bool notify, Func<StallRow, Task>? beforeProjection)
    {
        // The world projection retains its conservative bridge until the world family is converted.
        // Reload after admission: an older response may have waited behind a newer committed stall.
        Ownership.OwnerNotices? notices = null;
        using (var scope = _loop.Owners is { } owners
            ? await owners.EnterAsync("stall projection", Ownership.ReservationKey.Realm) : null)
        {
            // Under a world request the scope already captures into the request's batch.
            using var capture = scope is not { Context.Notices: null } ? null : notices = new(scope.Context);
            row = await _market.ReadCurrentAsync<StallRow>(Kind, row.Key)
                ?? throw new InvalidOperationException("Committed stall is missing before actor publication.");
            Pin(row);
            if (beforeProjection != null) await beforeProjection(row);
            await PublishCoreAsync(row, notify);
        }
        if (notices != null) await notices.FlushAsync();
    }

    /// <summary>Work on the seller's own state from the projection: on another loop it goes out with the projection's
    /// notices on the seller's loop, after the projection's scope (no hop while it is held); in place otherwise.</summary>
    private Task OnSellerAsync(GameSession seller, Func<Task> work)
    {
        if (_loop.Shards is { } shards && shards.Current != shards.ShardOf(seller) && _loop.Owners?.Current?.Notices is { } notices)
        {
            notices.Add(seller, work);
            return Task.CompletedTask;
        }
        return work();
    }

    private async Task ProjectAsync(StallRow row, RuntimeMapKey runtime, bool notify)
    {
        ProjectionStart(runtime);
        try
        {
            var key = (row.Key, runtime.LineNumber);
            if (row.Ended || !_activeLines.ContainsKey(runtime))
            {
                if (_actors.Remove(key, out var old)) await _world.RemoveUnitAsync(old);
            }
            else if (!_actors.TryGetValue(key, out var actor))
            {
                actor = new StallActor(row, runtime, (Data.Config.PublicParams.Of(_data).StallsModelId ?? 25000002),
                    () => Interlocked.Increment(ref _nextProjectionId));
                _actors.Add(key, actor);
                await _world.AddUnitAsync(actor);
                if (!_activeLines.ContainsKey(runtime) && _actors.Remove(key)) await _world.RemoveUnitAsync(actor);
            }
            else
            {
                actor.Row = row;
                if (notify) await _world.ToUnitViewersAsync(actor, CharacterService.EntityBaseChange, actor.Entity());
            }
        }
        finally { ProjectionEnd(runtime); }
    }

    private async Task PublishCoreAsync(StallRow row, bool notify)
    {
        var lines = row.SystemId == 0 ? new[] { RuntimeMapKey.Public(row.Scene, row.LineNumber) }
            : [.. _activeLines.Keys.Where(x => x.SceneEntry == row.Scene)];
        foreach (var runtime in lines)
            // An actor belongs to its line's map (E1.3); the projection runs on the world's loop.
            await _loop.OnMapAsync(runtime.WorldScene, () => ProjectAsync(row, runtime, notify));
        if (!notify) return;
        foreach (var s in _sessions.All().Where(s => s.Role != null))
        {
            try
            {
                if (s.Role!.Id == row.Owner)
                {
                    // Market Apply already published every seller's committed metadata before any notice. The synced view
                    // is the seller's loop's: from the world's it is computed there with the captured notices, in order.
                    var metadata = (s.Social.Stalls ?? NewMetadata()).Clone();
                    await OnSellerAsync(s, () => CharacterService.SyncAsync(s, Sync, metadata));
                    var info = SellerView(row);
                    if (row.Ended)
                    {
                        await s.SendGameAsync(Settlement, new EndStallsInfoNtf { Info = info.Clone() });
                        info.Baseinfo.StallsID = 0;
                    }
                    await s.SendGameAsync(Change, new PlayerStallsChangeNtf { LastAliveTime = Now, Info = info });
                }
                if ((row.Owner != 0 && s.Social.ViewedStall == row.Owner) || (row.SystemId != 0 && s.Social.ViewedSystemStall == row.SystemId))
                {
                    await s.SendGameAsync(BuyerChange, new PlayerStallsSyncBuyerStallsInfoNtf
                    { Info = BuyerView(row, row.SystemId > 0 && s.SceneEntry == row.Scene ? s.LineNumber : 0) });
                    if (row.Ended) s.Social.ViewedStall = s.Social.ViewedSystemStall = 0;
                }
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException) { }
        }
    }

    private sealed class StallActor : WorldUnit
    {
        /// <summary>Below 2^53: the client keeps unit ids in a double array (see DungeonService.SceneActorUidBase).</summary>
        internal const long ProjectionIdBase = 1L << 49;
        public StallRow Row { get; set; }
        private readonly long _template;
        public StallActor(StallRow row, RuntimeMapKey runtime, long template, Func<long> nextProjectionId)
        {
            Row = row; this._template = template;
            // Stable separate AOI IDs and StallsID=owner are (inferred); DAL compares StallsID with its role UUID.
            Uid = row.SystemId != 0 && runtime.LineNumber > 1 ? nextProjectionId()
                : row.SystemId != 0 ? 7_100_000_000_000L + row.SystemId : 7_000_000_000_000L + row.Owner;
            SceneEntry = row.Scene; RuntimeMap = runtime; X = row.X; Y = row.Y; Z = row.Z; Face = row.Face;
        }
        public override EntityBase Entity()
        {
            var stall = new NpcStallsData { StallsID = Row.Owner, SystemStallID = Row.SystemId, Carrer = Row.Career, Sex = Row.Sex, Level = Row.Level };
            stall.CurUseAppearances.Add(Row.Appearance);
            return new EntityBase
            {
                Uuid = (ulong)Uid, EntityTemplateID = (ulong)_template, EntityType = 9, Name = Row.Title,
                State = EntityState.Alive, StallsInfo = stall, NotifyType = EntityBase.Types.NotifyType.All, Face = Face,
                MovementInfo = new MovementInfo { Pos = Pos, Face = Face, MoveType = MovementType.MoveTypeNone },
            };
        }
    }
}
