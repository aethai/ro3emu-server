using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Cards. A card is an ItemConfig type 4 / subtype 400 item; in the bag it lives in pack 3, inserted
/// it moves into a socket of an equipment grid (5009 storagePack, an InvItem with a negative Grid, see
/// CharacterService.CardGrid). Persisted selections are 5026 DBStorageHoleInfo, the card collection
/// ("library") 5057 DBLibraryInfo.cards. Messages: 31406-31408 sockets, 31411-31412 plans, 31461-31463 progression,
/// the collection unlock (CollectOwnedAsync, 82404); the Codex monsters (5057 monsters, 82407) are CardService.Monsters.cs.
/// Sockets open by EquipGridConfig._kSocketOpen1..4 conditions (base level); main/off hand need a worn item there.
/// </summary>
public sealed partial class CardService
{
    public const uint StorageHoleSync = 5026, LibrarySync = 5057;
    public const uint SlotInsert = 31406, SlotRemove = 31407, SlotTransfer = 31408, LibraryCardUnlock = 82404,
        LibrarySwitchTheme = 82405;
    public const uint SwitchPlan = 31411, ChangePlanName = 31412, LevelUp = 31461, StarUp = 31462, Revert = 31463, Treasured = 31469;

    private const int PlanCount = 5; // (inferred) PublicParamConfig.SchemeNum; card plans have no separate count field.
    private const int NameMax = 8; // (inferred) PublicParamConfig.SchemeNameNumMax shared with scheme UI.
    public AsyncHook<GameSession> CollectionChanged { get; } = new("CardService.CollectionChanged");
    /// <summary>Required quest continuation, installed by TaskService. Unlike optional observers it
    /// retains durable debt until the task pass has committed.</summary>
    internal Func<GameSession, OwnerContext, Task<bool>>? RequiredCollectionRefresh { get; set; }

    /// <summary>ItemConfig._iCardPart (enum_CardPosType) → equipment grids, LC_CardHelper.lua:54-104: 1..6 the
    /// equipment grids (accessory both 6 and 7), 7/8/9 HeadAccessory/FaceAccessory/MouthAccessory the costume grids
    /// 8/9/10 (head "Card: Willow", face/mouth the MVP "Sketch Card"/"Portrait Card").</summary>
    private static int[] GridsFor(long part) => part switch
    {
        1 => [1],
        2 => [2],
        3 => [3],
        4 => [4],
        5 => [5],
        6 => [6, 7],
        7 => [8],
        8 => [9],
        9 => [10],
        _ => [],
    };

    private readonly GameData _data;
    private readonly CharacterService _character;
    private readonly FunctionService _functions;
    private readonly RoleStore _roles;
    private readonly SeasonService _season;
    private readonly TimeProvider _clock;
    private readonly ILogger<CardService> _log;
    private readonly GameLoop _loop;
    private HashSet<int>? _collectionCards;

    public CardService(GameData data, CharacterService character, FunctionService functions, ItemStore items, RoleStore roles,
        SeasonService season, TimeProvider clock, ILogger<CardService> log, GameLoop loop)
    {
        this._data = data;
        this._character = character;
        this._functions = functions;
        this._roles = roles;
        this._season = season;
        this._clock = clock;
        this._log = log;
        this._loop = loop;
        character.ItemGained.Subscribe(OnItemGained);
        character.StageFirstCardSight = StageFirstCardSight;
        character.RegisterItemAction(GainLibraryPageAction, UseLibraryPageItemAsync);
    }

    // ---- login ----

    /// <summary>After 5009: persisted socket plans and their names, then the collection when it has entries.</summary>
    public async Task LoginAsync(GameSession session)
    {
        var saved = _roles.LoadLibrary(session.Role!.Id);
        var library = saved != null ? DBLibraryInfo.Parser.ParseFrom(saved) : new DBLibraryInfo();
        // An older/direct item grant may have committed before its legacy ItemGained callback.
        // First sight, the reached star and Flash ownership are derived from the durable bag and sockets on reconnect,
        // before publishing 5057.
        bool repaired = false;
        foreach (var item in session.Items) repaired |= Observe(library, item);
        if (repaired) _roles.SaveLibrary(session.Role.Id, library.ToByteArray());
        session.Profile.Library = library;
        session.CardLibraryReadyAttachment = session.Attachment;
        var plans = _roles.LoadCardPlans(session.Role.Id);
        session.Profile.CardPlans = plans != null ? DBStorageHoleInfo.Parser.ParseFrom(plans) : NewPlans(session);
        if (!session.Profile.CardPlans.StoragePlans.ContainsKey(session.Profile.CardPlans.CurrentPlan)) session.Profile.CardPlans.CurrentPlan = 1;
        await SyncPlans(session);
        if (session.Profile.Library.Cards.Count > 0 || session.Profile.Library.Monsters.Count > 0 || session.Profile.Library.Pages.Count > 0)
            await CharacterService.SyncAsync(session, LibrarySync, session.Profile.Library);
        QueueCollection(session); // entries a crash, or an older server, left locked
    }

    private static DBStorageHoleInfo NewPlans(GameSession session)
    {
        var info = new DBStorageHoleInfo { CurrentPlan = 1, Inited = true };
        for (int index = 1; index <= PlanCount; index++)
        {
            var plan = new DBStoragePlanInfo { PlanName = $"Plan {index}" };
            // (inferred) Inactive plans need a nested zero-ItemId slot for the Lua reader; active 5009 is authoritative.
            if (index != info.CurrentPlan)
            {
                plan.CardInfo[1] = new DBInsertCardInfo();
                plan.CardInfo[1].CardSlotInfo[1] = new DBSlotItemInfo();
            }
            info.StoragePlans[index] = plan;
        }
        if (session.Items.Any(i => i.Grid < 0)) CaptureActive(session, info);
        return info;
    }

    private static DBSlotItemInfo Selection(InvItem card) => new()
    {
        ItemId = card.Entry, StarLevel = card.Attrs?.GetValueOrDefault(502) ?? 0,
        Treasured = card.Attrs?.GetValueOrDefault(530) ?? 0,
        ItemBindInfo = new ItemBindInfo { ItemBindType = (ItemBindType)card.BindType, ExpireTimeStamp = card.BindExpire },
    };

    private static void CaptureActive(GameSession session, DBStorageHoleInfo info)
    {
        var plan = info.StoragePlans[info.CurrentPlan];
        plan.CardInfo.Clear();
        foreach (var card in session.Items.Where(i => i.Grid < 0))
        {
            var (grid, socket) = CharacterService.CardSocket(card);
            if (!plan.CardInfo.TryGetValue(grid, out var slots)) plan.CardInfo[grid] = slots = new DBInsertCardInfo();
            slots.CardSlotInfo[socket] = Selection(card);
        }
        if (plan.CardInfo.Count == 0)
        {
            plan.CardInfo[1] = new DBInsertCardInfo();
            plan.CardInfo[1].CardSlotInfo[1] = new DBSlotItemInfo();
        }
    }

    private async Task SyncPlans(GameSession session)
    {
        var plans = session.Profile.CardPlans!;
        _roles.SaveCardPlans(session.Role!.Id, plans.ToByteArray());
        await CharacterService.SyncAsync(session, StorageHoleSync, plans.Clone());
    }

    // ---- sockets ----

    /// <summary>31406: a bag card into (grid, socket); a card already there goes back to the bag.</summary>
    public async Task InsertAsync(GameSession session, EquipmentCardInsertReq req)
    {
        using var _ = await CharacterService.Lock(session);
        int grid = (int)req.EquipPos, socket = req.SlotIndex;
        var card = session.Items.FirstOrDefault(i => i.Guid == req.CardGuid && i.Grid == 0);
        int error = card == null ? ErrorCodes.ItemMissing
            : !_character.IsCard(card.Entry) ? ErrorCodes.Parameter // (inferred) no card-specific type error.
            : AddressError(grid, socket) is var address and not 0 ? address
            : !CardFitsGrid(session, card.Entry, grid) ? ErrorCodes.EquipSlot // (inferred) grid incompatibility.
            : SocketError(session, grid, socket) is var sealedSocket and not 0 ? sealedSocket
            : InsertRuleError(card.Entry, SocketedExcept(session.Items, (grid, socket)));
        _log.LogInformation("{Name} inserts card {Card} into {Grid}/{Socket}: {Result}", session.Role!.Name, card?.Entry, grid, socket, error);
        if (error != 0)
        {
            await session.SendGameAsync(SlotInsert, new EquipmentCardInsertResp { Result = error, EquipPos = req.EquipPos, CardGuid = req.CardGuid, SlotIndex = socket });
            return;
        }
        var staged = session.Items.Select(i => i.Clone()).ToList();
        var plans = session.Profile.CardPlans!.Clone();
        if (staged.FirstOrDefault(i => i.Grid == CharacterService.CardGrid(grid, socket)) is { } old)
            StageToBag(staged, old);
        var inserted = StageTakeOne(staged, staged.Single(i => i.Guid == card!.Guid));
        inserted.Grid = CharacterService.CardGrid(grid, socket);
        var original = session.Items;
        session.Items = staged;
        try { CaptureActive(session, plans); }
        finally { session.Items = original; }
        await CommitCardStateAsync(session, staged, plans, "cd13a/card-insert",
            new { Card = card!.Entry, grid, socket });
        await _character.ItemsChangedAsync(session, stats: true);
        await CharacterService.SyncAsync(session, StorageHoleSync, plans.Clone());
        var committed = session.Items.Single(i => i.Guid == inserted.Guid);
        await session.SendGameAsync(SlotInsert, new EquipmentCardInsertResp
        {
            Result = 0, EquipPos = req.EquipPos, CardGuid = committed.Guid, SlotIndex = socket, CardInfo = _character.ItemInfoOf(committed),
        });
        await NotifySocketsChangedAsync(session);
    }

    /// <summary>31407: the card of (grid, socket) back to the bag.</summary>
    public async Task RemoveAsync(GameSession session, EquipmentCardRemoveReq req)
    {
        using var _ = await CharacterService.Lock(session);
        int grid = (int)req.EquipPos, socket = req.SlotIndex;
        var card = ValidSocket(grid, socket) ? Socketed(session, grid, socket) : null;
        if (card == null)
        {
            int error = AddressError(grid, socket);
            await session.SendGameAsync(SlotRemove, new EquipmentCardRemoveResp { Result = error == 0 ? ErrorCodes.SlotEmpty : error, EquipPos = req.EquipPos, SlotIndex = socket });
            return;
        }
        long guid = card.Guid;
        var staged = session.Items.Select(i => i.Clone()).ToList();
        var plans = session.Profile.CardPlans!.Clone();
        var back = StageToBag(staged, staged.Single(i => i.Guid == card.Guid));
        var original = session.Items;
        session.Items = staged;
        try { CaptureActive(session, plans); }
        finally { session.Items = original; }
        await CommitCardStateAsync(session, staged, plans, "cd13a/card-remove",
            new { Card = card.Entry, grid, socket });
        await _character.ItemsChangedAsync(session, stats: true);
        await CharacterService.SyncAsync(session, StorageHoleSync, plans.Clone());
        await session.SendGameAsync(SlotRemove, new EquipmentCardRemoveResp { Result = 0, EquipPos = req.EquipPos, SlotIndex = socket, CardGuid = back.Guid });
        _log.LogInformation("{Name} removes card {Card} from {Grid}/{Socket}", session.Role!.Name, guid, grid, socket);
        await NotifySocketsChangedAsync(session);
    }

    /// <summary>31408: move a socketed card to another socket (swapping with the card there).</summary>
    public async Task TransferAsync(GameSession session, EquipmentCardTransferReq req)
    {
        using var _ = await CharacterService.Lock(session);
        int srcGrid = (int)req.SrcEquipPos, dstGrid = (int)req.DestEquipPos;
        var src = ValidSocket(srcGrid, req.SrcEquipSlot) ? Socketed(session, srcGrid, req.SrcEquipSlot) : null;
        var dst = ValidSocket(dstGrid, req.DestEquipSlot) ? Socketed(session, dstGrid, req.DestEquipSlot) : null;
        int error = src == null ? AddressError(srcGrid, req.SrcEquipSlot) is var e and not 0 ? e : ErrorCodes.SlotEmpty
            : !CardFitsGrid(session, src.Entry, dstGrid) ? ErrorCodes.EquipSlot // (inferred)
            : SocketError(session, dstGrid, req.DestEquipSlot) is var d and not 0 ? d
            : dst != null && !CardFitsGrid(session, dst.Entry, srcGrid) ? ErrorCodes.EquipSlot // (inferred)
                                                                                               // The client sends 31408 without CheckCardInsert: a move or swap keeps the socketed set. (inferred) The
                                                                                               // server still holds each moved card to the insert rules against the cards it stays beside.
            : InsertRuleError(src.Entry, SocketedExcept(session.Items, (srcGrid, req.SrcEquipSlot), (dstGrid, req.DestEquipSlot))
                .Concat(dst == null ? [] : [dst.Entry])) is var srcRule and not 0 ? srcRule
            : dst != null ? InsertRuleError(dst.Entry, SocketedExcept(session.Items, (srcGrid, req.SrcEquipSlot), (dstGrid, req.DestEquipSlot))
                .Append(src.Entry))
            : 0;
        var resp = new EquipmentCardTransferResp
        {
            Result = error, SrcEquipPos = req.SrcEquipPos, SrcEquipSlot = req.SrcEquipSlot,
            DestEquipPos = req.DestEquipPos, DestEquipSlot = req.DestEquipSlot,
        };
        if (error == 0)
        {
            var staged = session.Items.Select(i => i.Clone()).ToList();
            var stagedSrc = staged.Single(i => i.Guid == src!.Guid);
            var stagedDst = dst == null ? null : staged.Single(i => i.Guid == dst.Guid);
            stagedSrc.Grid = CharacterService.CardGrid(dstGrid, req.DestEquipSlot);
            if (stagedDst != null)
            {
                stagedDst.Grid = CharacterService.CardGrid(srcGrid, req.SrcEquipSlot);
            }
            var plans = session.Profile.CardPlans!.Clone();
            var original = session.Items;
            session.Items = staged;
            try { CaptureActive(session, plans); }
            finally { session.Items = original; }
            await CommitCardStateAsync(session, staged, plans, "cd13a/card-transfer",
                new { Source = src!.Entry, Destination = dst?.Entry, srcGrid, req.SrcEquipSlot, dstGrid, req.DestEquipSlot });
            if (stagedDst != null) resp.SrcCardInfo = _character.ItemInfoOf(session.Items.Single(i => i.Guid == stagedDst.Guid));
            resp.DestCardInfo = _character.ItemInfoOf(session.Items.Single(i => i.Guid == stagedSrc.Guid));
            await _character.ItemsChangedAsync(session, stats: true);
            await CharacterService.SyncAsync(session, StorageHoleSync, plans.Clone());
        }
        await session.SendGameAsync(SlotTransfer, resp);
        if (error == 0) await NotifySocketsChangedAsync(session);
    }

    /// <summary>The worn item of a grid left: its cards stay in the grid's sockets (they belong to the grid, spec §2.3),
    /// inactive until gear returns (EquipmentStunts.ActiveCards).</summary>
    private InvItem? Socketed(GameSession session, int grid, int socket) =>
        session.Items.FirstOrDefault(i => i.Grid == CharacterService.CardGrid(grid, socket));

    /// <summary>The EquipGridConfig row of a grid. The client keys the table by _iID, which is the EquipGridType enum
    /// (Lua_CFG_EquipGridConfig.lua:87-89 m_kEquipGridList[_iID], LC_DAL_Equipment._canInsertCardSlotPos GetEntryPtr(grid));
    /// _iEquipGridType repeats per category (costume Head 8 has _iEquipGridType 1), so it must not be the lookup key.
    /// Category 1 = equipment, 3 = costume; 2 (CareerSpecial) has no sockets.</summary>
    private JsonElement? GridRow(int grid) =>
        _data.Row("EquipGridConfig", grid) is { } row && GameData.Int(row, "_iGridCategory") is 1 or 3 ? row : null;

    private bool ValidSocket(int grid, int socket) => socket is >= 1 and <= 4 && GridRow(grid) != null;

    private int AddressError(int grid, int socket) => socket is < 1 or > 4 ? ErrorCodes.SlotIndex
        : ValidSocket(grid, socket) ? 0 : ErrorCodes.EquipSlot; // (inferred) invalid grid.

    /// <summary>EquipGridConfig[grid]._kSocketOpenN condition (0 = never); the weapon grids also need a worn item.</summary>
    private int SocketError(GameSession session, int grid, int socket)
    {
        if (AddressError(grid, socket) is var address and not 0) return address;
        if (GridRow(grid) is not { } row) return ErrorCodes.EquipSlot; // (inferred) bad grid.
        if (!row.TryGetProperty($"_kSocketOpen{socket}", out var cond) || GameData.Number(cond) is not { } id || id <= 0) return ErrorCodes.SlotSealed;
        if (grid is 1 or 2 && session.Items.All(i => i.Grid != grid)) return ErrorCodes.EquipSlot; // (inferred) no worn weapon.
        return _functions.ConditionMet(session, (long)id) ? 0 : ErrorCodes.SlotSealed;
    }

    private long Part(int entry) => _data.Row("ItemConfig", entry) is { } row ? GameData.Int(row, "_iCardPart") : 0;

    private bool CardFitsGrid(GameSession session, int entry, int grid) =>
        GridsFor(Part(entry)).Contains(grid) || Part(entry) == 1 && _character.IsDualWieldOffHand(session, grid);

    private static InvItem CloneOne(InvItem stack)
    {
        var one = stack.Clone();
        one.Guid = 0;
        one.Grid = 0;
        one.Stack = 1;
        return one;
    }

    private static bool SameState(InvItem a, InvItem b) => a.BindType == b.BindType && a.BindExpire == b.BindExpire
        && SameMap(a.Attrs, b.Attrs) && SameMap(a.StringAttrs, b.StringAttrs);

    private static bool SameMap<T>(Dictionary<int, T>? a, Dictionary<int, T>? b) => (a?.Count ?? 0) == (b?.Count ?? 0)
        && (a == null || a.All(p => b != null && b.TryGetValue(p.Key, out var value) && EqualityComparer<T>.Default.Equals(p.Value, value)));

    // ---- saved socket plans ----

    /// <summary>Stage one 5026 selection with owned card instances; Genre commits these moves with the other plans.</summary>
    internal int StageGenrePlan(GameSession session, DBStorageHoleInfo plans, List<InvItem> stagedItems, int index, bool replaceCurrent = false)
    {
        if (!plans.StoragePlans.TryGetValue(index, out var target)) return ErrorCodes.Parameter;
        if (index == plans.CurrentPlan && !replaceCurrent) return 0;
        var original = session.Items;
        session.Items = stagedItems;
        try
        {
            var desired = target.CardInfo.SelectMany(g => g.Value.CardSlotInfo.Select(s => (Grid: g.Key, Socket: s.Key, Choice: s.Value)))
                .Where(x => x.Choice.ItemId > 0).OrderBy(x => x.Grid).ThenBy(x => x.Socket).ToList();
            foreach (var (grid, socket, choice) in desired)
            {
                if (SocketError(session, grid, socket) != 0 || !CardFitsGrid(session, (int)choice.ItemId, grid))
                    return ErrorCodes.EquipSlot;
            }
            if (!replaceCurrent || index != plans.CurrentPlan) CaptureActive(session, plans);
            long nextSort = stagedItems.Where(i => i.Pack == 3).Select(i => i.Sort).DefaultIfEmpty().Max();
            foreach (var card in stagedItems.Where(i => i.Grid < 0).ToArray())
            {
                card.Grid = 0;
                card.Sort = ++nextSort;
            }
            foreach (var (grid, socket, choice) in desired)
            {
                var match = stagedItems.Where(i => i.Grid == 0 && i.Stack > 0).OrderBy(i => i.Guid)
                    .FirstOrDefault(i => Matches(i, choice));
                if (match == null) continue; // Same saved-plan policy as 31411: missing copies leave empty sockets.
                if (InsertRuleError(match.Entry, SocketedExcept(stagedItems)) != 0) continue; // and insert-rule clashes.
                if (match.Stack > 1)
                {
                    match.Stack--;
                    var one = CloneOne(match);
                    stagedItems.Add(one);
                    match = one;
                }
                match.Grid = CharacterService.CardGrid(grid, socket);
            }
            plans.CurrentPlan = index;
            CaptureActive(session, plans);
            return 0;
        }
        finally { session.Items = original; }
    }

    internal async Task SyncGenrePlanAsync(GameSession session)
    {
        await CharacterService.SyncAsync(session, StorageHoleSync, session.Profile.CardPlans!.Clone());
        await NotifySocketsChangedAsync(session);
    }

    /// <summary>31411: move distinct matching instances into the target plan's sockets.</summary>
    public async Task SwitchPlanAsync(GameSession session, CardSwitchPlanReq req)
    {
        using var _ = await CharacterService.Lock(session);
        var plans = session.Profile.CardPlans!.Clone();
        int error = !plans.StoragePlans.ContainsKey(req.TargetIndex) ? ErrorCodes.Parameter : 0; // (inferred) bad index.
        if (error == 0 && req.TargetIndex != plans.CurrentPlan)
        {
            var target = plans.StoragePlans[req.TargetIndex];
            var desired = target.CardInfo.SelectMany(g => g.Value.CardSlotInfo.Select(s => (Grid: g.Key, Socket: s.Key, Choice: s.Value)))
                .Where(x => x.Choice.ItemId > 0).OrderBy(x => x.Grid).ThenBy(x => x.Socket).ToList();
            // Validate all selected sockets before moving any card. Missing copies simply leave that slot empty (inferred).
            if (desired.Any(x => SocketError(session, x.Grid, x.Socket) != 0 || !CardFitsGrid(session, (int)x.Choice.ItemId, x.Grid))) error = ErrorCodes.EquipSlot;
            if (error == 0)
            {
                var staged = session.Items.Select(i => i.Clone()).ToList();
                var original = session.Items;
                session.Items = staged;
                try
                {
                    CaptureActive(session, plans);
                    foreach (var old in staged.Where(i => i.Grid < 0).ToList()) StageToBag(staged, old);
                    foreach (var (grid, socket, choice) in desired)
                    {
                        var match = staged.Where(i => i.Grid == 0 && i.Stack > 0).OrderBy(i => i.Guid)
                            .FirstOrDefault(i => Matches(i, choice));
                        if (match == null) continue;
                        // (inferred) A saved selection that breaks the insert rules against the cards already placed
                        // leaves its socket empty, like a missing copy.
                        if (InsertRuleError(match.Entry, SocketedExcept(staged)) != 0) continue;
                        var one = StageTakeOne(staged, match);
                        one.Grid = CharacterService.CardGrid(grid, socket);
                    }
                    plans.CurrentPlan = req.TargetIndex;
                    CaptureActive(session, plans);
                }
                finally { session.Items = original; }
                await CommitCardStateAsync(session, staged, plans, "cd13a/card-switch-plan",
                    new { CurrentPlan = req.TargetIndex });
                await _character.ItemsChangedAsync(session, stats: true);
                await CharacterService.SyncAsync(session, StorageHoleSync, plans.Clone());
            }
        }
        await session.SendGameAsync(SwitchPlan, new CardSwitchPlanResp { Result = error, CurrentPlan = session.Profile.CardPlans!.CurrentPlan });
        if (error == 0) await NotifySocketsChangedAsync(session);
    }

    private static bool Matches(InvItem item, DBSlotItemInfo choice) => item.Entry == choice.ItemId
        && (item.Attrs?.GetValueOrDefault(502) ?? 0) == choice.StarLevel
        && (item.Attrs?.GetValueOrDefault(530) ?? 0) == choice.Treasured
        && item.BindType == (int)(choice.ItemBindInfo?.ItemBindType ?? 0)
        && item.BindExpire == (choice.ItemBindInfo?.ExpireTimeStamp ?? 0);

    /// <summary>31412: rename an existing plan; the client updates the display from 5026.</summary>
    public async Task ChangeNameAsync(GameSession session, StorageholeChangeNameReq req)
    {
        using var _ = await CharacterService.Lock(session);
        int error = !session.Profile.CardPlans!.StoragePlans.TryGetValue(req.TargetIndex, out var plan) || string.IsNullOrWhiteSpace(req.Name)
            || req.Name.EnumerateRunes().Count() > NameMax ? ErrorCodes.Parameter : 0; // (inferred) name/index refusal.
        if (error == 0)
        {
            var plans = session.Profile.CardPlans!.Clone();
            plans.StoragePlans[req.TargetIndex].PlanName = req.Name;
            await CommitCardStateAsync(session, [.. session.Items.Select(i => i.Clone())], plans,
                "cd13a/card-rename", new { req.TargetIndex, req.Name });
            await CharacterService.SyncAsync(session, StorageHoleSync, plans.Clone());
        }
        await session.SendGameAsync(ChangePlanName, new StorageholeChangeNameResp { Result = error });
    }

    // ---- card progression ----

    private JsonElement? CardRow(int entry, long tier) => _data.Table("CardConfig").Values
        .FirstOrDefault(r => GameData.Int(r, "_iCardID") == entry && GameData.Int(r, "_iTier") == tier) is var row
        && row.ValueKind == JsonValueKind.Object ? row : null;

    private JsonElement? UpgradeRow(InvItem card, long level)
    {
        if (_data.Row("ItemConfig", card.Entry) is not { } item) return null;
        var row = _data.Table("CardUpgradeConfig").Values.FirstOrDefault(r => GameData.Int(r, "_iLevel") == level
            && GameData.Int(r, "_iParts") == GameData.Int(item, "_iCardPart") && GameData.Int(r, "_iQuality") == GameData.Int(item, "_iQuality"));
        return row.ValueKind == JsonValueKind.Object ? row : null;
    }

    private InvItem? ProgressTarget(GameSession session, int sourceType, long guid, int grid, int socket)
    {
        if (sourceType == 1) return session.Items.FirstOrDefault(i => i.Guid == guid && i.Grid == 0 && _character.IsCard(i.Entry));
        if (sourceType != 4) return null; // Legacy bonds / spare-equipment carriers have no live model here.
        var card = ValidSocket(grid, socket) ? Socketed(session, grid, socket) : null;
        return card != null && _character.IsCard(card.Entry) && (card.Guid == guid || session.Items.Any(i => i.Guid == guid && i.Grid == grid)) ? card : null;
    }

    private static int MissingTarget(int sourceType) => sourceType is 2 or 3 ? ErrorCodes.FeatureUnavailable
        : sourceType is 1 or 4 ? ErrorCodes.ItemMissing : ErrorCodes.Parameter; // (inferred) legacy carrier refusal.

    private static List<(int Entry, long Count)> Cost(JsonElement row, string name) => [.. GameData.Pairs(row, name)
        .Select(p => ((int)p.Item1, (long)p.Item2)).Where(p => p.Item1 > 0 && p.Item2 > 0)
        .GroupBy(p => p.Item1).Select(g => (Entry: g.Key, Count: g.Sum(p => p.Item2)))];

    private readonly record struct PaidCost(int Entry, long Count, int BindType, long BindExpire, int CardType);

    /// <summary>Select exact bag instances before mutation, reserving one target copy. Normal star copies only (inferred).</summary>
    private (int Error, List<(int Entry, long Count)> Currency, Dictionary<long, int> Instances, List<PaidCost> Ledger)
        PickCosts(GameSession session, InvItem target, IReadOnlyList<(int Entry, long Count)> cost, bool normalCards)
    {
        var currency = new List<(int Entry, long Count)>();
        var instances = new Dictionary<long, int>();
        var ledger = new List<PaidCost>();
        foreach (var (entry, count) in cost)
        {
            if (_data.Row("ItemConfig", entry) is not { } row) return (ErrorCodes.ItemNoConfig, currency, instances, ledger);
            if (GameData.Int(row, "_iType") == 1)
            {
                currency.Add((entry, count));
                ledger.Add(new PaidCost(entry, count, 0, 0, 0));
                continue;
            }
            long remaining = count;
            foreach (var item in session.Items.Where(i => i.Grid == 0 && i.Entry == entry && (!normalCards || Pristine(i)))
                .OrderBy(i => i.Guid == target.Guid).ThenBy(i => i.Guid))
            {
                int available = item.Stack - (item.Guid == target.Guid ? 1 : 0) - instances.GetValueOrDefault(item.Guid);
                int take = (int)Math.Min(remaining, available);
                if (take <= 0) continue;
                instances[item.Guid] = instances.GetValueOrDefault(item.Guid) + take;
                ledger.Add(new PaidCost(entry, take, item.BindType, item.BindExpire, (int)(item.Attrs?.GetValueOrDefault(530) ?? 0)));
                remaining -= take;
                if (remaining == 0) break;
            }
            if (remaining > 0) return (ErrorCodes.ItemsShort, currency, instances, ledger);
        }
        int shortCurrency = _character.ShortageOf(session, currency);
        if (currency.Any(c => _character.CountOf(session, c.Entry) < c.Count)) return (shortCurrency, currency, instances, ledger);
        return (0, currency, instances, ledger);
    }

    private static int RecordCost(InvItem target, IEnumerable<PaidCost> cost, int start, int end)
    {
        var ledger = target.StringAttrs ??= [];
        foreach (var (entry, count, bind, expire, type) in cost)
        {
            int slot = 0;
            for (int k = start; k <= end; k++)
            {
                if (!ledger.TryGetValue(k, out var old)) { if (slot == 0) slot = k; continue; }
                var parts = old.Split('|');
                if (parts.Length >= 5 && parts[0] == entry.ToString() && parts[2] == bind.ToString() && parts[3] == expire.ToString() && parts[4] == type.ToString())
                { slot = k; break; }
            }
            if (slot == 0) return ErrorCodes.Parameter; // (inferred) ledger capacity exhausted; no mutation.
            long prior = 0;
            if (ledger.TryGetValue(slot, out var text) && !long.TryParse(text.Split('|').ElementAtOrDefault(1), out prior)) return ErrorCodes.Parameter;
            if (count > long.MaxValue - prior) return ErrorCodes.Parameter;
            ledger[slot] = $"{entry}|{prior + count}|{bind}|{expire}|{type}";
        }
        return 0;
    }

    private static bool LedgerFits(InvItem card, IEnumerable<PaidCost> cost, int start, int end)
    {
        var copy = CloneOne(card);
        try { ReadLedger(copy); return RecordCost(copy, cost, start, end) == 0; }
        catch (InvalidDataException) { return false; }
    }

    /// <summary>31461: current-level CardUpgradeConfig cost, next-level attributes, and remembered paid material.</summary>
    public async Task LevelUpAsync(GameSession session, CardLevelUpReq req)
    {
        using var _ = await CharacterService.Lock(session);
        var card = ProgressTarget(session, (int)req.SourceType, req.Guid, (int)req.GridType, req.SlotIndex);
        int level = (int)(card?.Attrs?.GetValueOrDefault(501) ?? 0), tier = (int)(card?.Attrs?.GetValueOrDefault(502) ?? 0);
        var tierRow = card == null ? null : CardRow(card.Entry, tier);
        var row = card == null ? null : UpgradeRow(card, level);
        var next = card == null ? null : UpgradeRow(card, level + 1);
        int cap = tierRow is { } tr ? (int)GameData.Int(tr, "_iLevel") : 0;
        int error = card == null ? MissingTarget((int)req.SourceType) : tierRow == null || row == null ? ErrorCodes.Parameter
            : cap > 0 && level >= cap ? ErrorCodes.CardRankFirst : next == null ? ErrorCodes.CardMaxLevel : 0;
        var cost = row is { } r ? Cost(r, "_iCost") : [];
        var payment = card == null ? default : PickCosts(session, card, cost, normalCards: false);
        if (error == 0 && cost.Count == 0) error = ErrorCodes.Parameter;
        if (error == 0 && payment.Error != 0) error = payment.Error;
        if (error == 0 && !LedgerFits(card!, payment.Ledger, 510, 513)) error = ErrorCodes.Parameter;
        List<(int Entry, long Count)> economyCosts = error == 0 ? CardPaymentCosts(session, payment.Currency, payment.Instances) : [];
        if (error == 0 && await _character.ExchangeLockedAsync(session, new ExchangeRequest
        {
            Cost = payment.Currency,
            Instances = payment.Instances,
            Popup = false,
            Sync = false,
            ReservedGuid = card!.Guid,
            Persist = builder => builder.WithEconomy(_character.FamilyEconomy(session, "cd13a/card-level",
                economyCosts, [],
                new { Card = card!.Entry, Guid = card!.Guid, NewLevel = level + 1 })),
            StageItems = staged =>
            {
                var target = staged.Single(i => i.Guid == card!.Guid);
                StageSingleTarget(staged, target);
                target.Attrs ??= [];
                target.Attrs[501] = level + 1;
                if (RecordCost(target, payment.Ledger, 510, 513) != 0)
                    throw new InvalidOperationException("Validated card level ledger changed during staging.");
            },
            AsyncCommit = true,
        }) == null) error = ErrorCodes.ItemsShort;
        if (error == 0 && card != null)
        {
            level++;
            await _character.ItemsChangedAsync(session, stats: card.Grid < 0);
        }
        await session.SendGameAsync(LevelUp, new CardLevelUpResp
        { Result = error, SourceType = req.SourceType, Guid = req.Guid, SlotIndex = req.SlotIndex, GridType = req.GridType, NewLevel = level });
    }

    private static bool Pristine(InvItem item) => (item.Attrs?.GetValueOrDefault(501) ?? 0) == 0
        && (item.Attrs?.GetValueOrDefault(502) ?? 0) == 0 && (item.Attrs?.GetValueOrDefault(530) ?? 0) == 0
        && (item.StringAttrs?.Count ?? 0) == 0;

    /// <summary>31462: CardConfig tier cost in pristine normal card copies (inferred selection) and paid-card ledger.</summary>
    public async Task StarUpAsync(GameSession session, CardStarUpReq req)
    {
        using var _ = await CharacterService.Lock(session);
        var card = ProgressTarget(session, (int)req.SourceType, req.Guid, (int)req.GridType, req.SlotIndex);
        int tier = (int)(card?.Attrs?.GetValueOrDefault(502) ?? 0);
        var row = card == null ? null : CardRow(card.Entry, tier);
        int error = card == null ? MissingTarget((int)req.SourceType) : row == null ? ErrorCodes.Parameter : CardRow(card.Entry, tier + 1) == null ? ErrorCodes.CardMaxStar : 0;
        var cost = row is { } r ? Cost(r, "_kCost") : [];
        var payment = card == null ? default : PickCosts(session, card, cost, normalCards: true);
        if (error == 0 && cost.Count == 0) error = ErrorCodes.Parameter;
        if (error == 0 && payment.Error != 0) error = payment.Error;
        if (error == 0 && !LedgerFits(card!, payment.Ledger, 520, 529)) error = ErrorCodes.Parameter;
        List<(int Entry, long Count)> economyCosts = error == 0 ? CardPaymentCosts(session, payment.Currency, payment.Instances) : [];
        DBStorageHoleInfo? nextPlans = null;
        // The collection's reached star rises with the copy in the same commit (Observe); an unlocked entry's newly
        // lit tier rows pay their Collection Points with it (inferred; 0 for every tier above 0 in this client).
        DBLibraryInfo? nextLibrary = null;
        List<(int Entry, int Count)> tierGains = [];
        if (error == 0 && session.Profile.Library != null)
        {
            var starred = card!.Clone();
            starred.Attrs ??= [];
            starred.Attrs[502] = tier + 1;
            var library = session.Profile.Library.Clone();
            var before = library.Cards.GetValueOrDefault(card.Entry);
            int reached = before?.CardStar ?? 0;
            bool unlocked = before?.Unlock == true;
            if (Observe(library, starred)) nextLibrary = library;
            int points = unlocked ? TierPoints(card.Entry, reached, library.Cards[card.Entry].CardStar) : 0;
            if (points > 0 && (int)(Data.Config.PublicParams.Of(_data).LibraryOverviewPointID ?? 0) is var pointItem and > 0) tierGains.Add((pointItem, points));
        }
        if (error == 0 && await _character.ExchangeLockedAsync(session, new ExchangeRequest
        {
            Cost = payment.Currency, Goods = tierGains, Instances = payment.Instances,
            Popup = false, Sync = false, AsyncCommit = true, ReservedGuid = card!.Guid,
            Persist = builder =>
            {
                if (nextPlans != null) builder.RoleBlob(session.Role!.Id, "card_plans", nextPlans.ToByteArray());
                if (nextLibrary != null) builder.RoleBlob(session.Role!.Id, "library", nextLibrary.ToByteArray());
                builder.WithEconomy(_character.FamilyEconomy(session, "cd13a/card-star",
                    economyCosts, [.. tierGains],
                    new { Card = card!.Entry, Guid = card!.Guid, NewStar = tier + 1 }));
            },
            StageItems = staged =>
            {
                var target = staged.Single(i => i.Guid == card!.Guid);
                StageSingleTarget(staged, target);
                target.Attrs ??= [];
                target.Attrs[502] = tier + 1;
                if (RecordCost(target, payment.Ledger, 520, 529) != 0)
                    throw new InvalidOperationException("Validated card star ledger changed during staging.");
                if (target.Grid < 0)
                {
                    nextPlans = session.Profile.CardPlans!.Clone();
                    CaptureActive(session, nextPlans);
                }
            },
            Committed = () => { if (nextPlans != null) session.Profile.CardPlans = nextPlans; if (nextLibrary != null) session.Profile.Library = nextLibrary; },
        }) == null) error = ErrorCodes.ItemsShort;
        var response = new CardStarUpResp
        {
            Result = error, SourceType = req.SourceType, Guid = req.Guid,
            SlotIndex = req.SlotIndex, GridType = req.GridType, NewStarNum = error == 0 ? tier + 1 : tier
        };
        // A socketed card's star-up animation plays on the 5009 change, so it needs the success reply first; a bag card reads its new data at the reply, so it syncs first.
        bool replyBeforeSync = error == 0 && req.SourceType == CardLevelSourceType.Equip && card?.Grid < 0;
        if (replyBeforeSync) await session.SendGameAsync(StarUp, response);
        if (error == 0 && card != null)
        {
            tier++;
            await _character.ItemsChangedAsync(session, stats: card.Grid < 0);
            if (nextPlans != null) await CharacterService.SyncAsync(session, StorageHoleSync, nextPlans.Clone());
            if (nextLibrary != null) await CharacterService.SyncAsync(session, LibrarySync, session.Profile.Library!);
            if (card.Grid < 0) await NotifySocketsChangedAsync(session);
        }
        if (!replyBeforeSync) await session.SendGameAsync(StarUp, response);
    }

    private static List<PaidCost> ReadLedger(InvItem card)
    {
        var result = new List<PaidCost>();
        foreach (var (key, text) in card.StringAttrs ?? [])
        {
            if (key is < 510 or > 529 || key is > 513 and < 520) continue;
            var parts = text.Split('|');
            if (parts.Length < 5 || !int.TryParse(parts[0], out int entry) || !long.TryParse(parts[1], out long count)
                || !int.TryParse(parts[2], out int bind) || !long.TryParse(parts[3], out long expire)
                || !int.TryParse(parts[4], out int type) || entry <= 0 || count <= 0 || bind is < 0 or > 2 || expire < 0 || type is < 0 or > 2)
                throw new InvalidDataException("invalid card cost history");
            result.Add(new PaidCost(entry, count, bind, expire, type));
        }
        return result;
    }

    /// <summary>31463: pay quality return fee, restore base card, return the paid ledger (return UI).</summary>
    public async Task RevertAsync(GameSession session, CardRevertReq req)
    {
        using var _ = await CharacterService.Lock(session);
        var card = session.Items.FirstOrDefault(i => i.Guid == req.CardGuid && i.Grid == 0 && _character.IsCard(i.Entry));
        int level = (int)(card?.Attrs?.GetValueOrDefault(501) ?? 0), tier = (int)(card?.Attrs?.GetValueOrDefault(502) ?? 0);
        int error = card == null ? ErrorCodes.ItemMissing : level == 0 && tier == 0 ? ErrorCodes.CardLevelReturn : 0;
        List<PaidCost> refund = [];
        if (error == 0)
        {
            try { refund = ReadLedger(card!); }
            catch (InvalidDataException) { error = ErrorCodes.Parameter; }
        }
        var itemRow = card == null ? null : _data.Row("ItemConfig", card.Entry);
        var feeRow = itemRow is { } ir ? _data.Table("CardReturnCostConfig").Values.FirstOrDefault(r => GameData.Int(r, "_iQuality") == GameData.Int(ir, "_iQuality")) : default;
        var fee = feeRow.ValueKind == JsonValueKind.Object ? Cost(feeRow, "_iCost") : [];
        if (error == 0 && fee.Count == 0) error = ErrorCodes.Parameter;
        List<((int Entry, int BindType, long BindExpire, int CardType) Key, long Count)> grouped = [];
        if (error == 0)
        {
            try
            {
                grouped = [.. refund.GroupBy(x => (x.Entry, x.BindType, x.BindExpire, x.CardType)).Select(g => (g.Key, Count: g.Sum(x => x.Count)))];
            }
            catch (OverflowException) { error = ErrorCodes.Parameter; }
        }
        if (error == 0 && grouped.Any(g => g.Count > int.MaxValue)) error = ErrorCodes.Parameter;
        var goods = error == 0 ? grouped.Select(g => new CharacterService.AttributedGood(g.Key.Entry, (int)g.Count,
            g.Key.BindType, g.Key.BindExpire, g.Key.CardType)).ToList() : [];
        if (error == 0 && goods.Any(g => _data.Row("ItemConfig", g.Entry) == null || g.CardType != 0 && !_character.IsCard(g.Entry)))
            error = ErrorCodes.Parameter;
        List<InvItem>? granted = null;
        if (error == 0 && (granted = await _character.ExchangeLockedAsync(session, new ExchangeRequest
        {
            Cost = fee, Popup = false, Sync = false, ReservedGuid = card!.Guid, AttributedGoods = goods,
            Persist = builder => builder.WithEconomy(_character.FamilyEconomy(session, "cd13a/card-revert",
                fee, [.. goods.Select(g => (g.Entry, g.Count))],
                new { Card = card!.Entry, Guid = card!.Guid, Refunded = goods.Select(g => new { g.Entry, g.Count, g.BindType, g.BindExpire, g.CardType }).ToArray() })),
            StageAfterGoods = staged =>
            {
                var target = staged.Single(i => i.Guid == card!.Guid);
                StageSingleTarget(staged, target);
                target.Attrs ??= [];
                target.Attrs[501] = 0;
                target.Attrs[502] = 0;
                if (target.StringAttrs != null)
                    foreach (var key in target.StringAttrs.Keys.Where(k => k is >= 510 and <= 513 or >= 520 and <= 529).ToList())
                        target.StringAttrs.Remove(key);
            },
            AsyncCommit = true,
        })) == null)
            error = _character.ShortageOf(session, fee);
        if (error == 0 && card != null)
        {
            await _character.ItemsChangedAsync(session, stats: false);
        }
        var resp = new CardRevertResp { Result = error, CardGuid = req.CardGuid, EntryId = card?.Entry ?? 0, Type = (int)(card?.Attrs?.GetValueOrDefault(530) ?? 0) };
        if (card != null)
        {
            resp.IsBind = card.BindType != 0;
            resp.BindInfo = new ItemBindInfo { ItemBindType = (ItemBindType)card.BindType, ExpireTimeStamp = card.BindExpire };
        }
        if (error == 0)
        {
            foreach (var good in goods)
            {
                if (_data.Row("ItemConfig", good.Entry) is { } row && GameData.Int(row, "_iType") == 1) continue;
                var item = granted!.First(i => i.Entry == good.Entry && i.BindType == good.BindType && i.BindExpire == good.BindExpire
                    && (i.Attrs?.GetValueOrDefault(530) ?? 0) == good.CardType);
                var delta = _character.ItemInfoOf(item);
                delta.Stack = good.Count; // The popup count is the refund, even when the bag item was an existing stack.
                resp.RevertCards.Add(delta);
            }
            // The return preview always lists the reset original once, even for level-only returns
            // (UI_Sys_CardReturnContentWidgetCtrl.lua:212-255). This is display data, not another inventory grant.
            resp.RevertCards.Add(_character.ItemInfoOf(card!));
        }
        await session.SendGameAsync(Revert, resp);
    }

    // ---- collection ----

    /// <summary>First sight of a card: a locked collection entry, collected right after the commit (QueueCollection); its
    /// star / Flash state from the committed copies (Observe).</summary>
    private void OnItemGained(GameSession session, int entry, int count)
    {
        if (session.Profile.Library == null || !_character.IsCard(entry)) return;
        var next = session.Profile.Library.Clone();
        bool changed = false;
        if (!next.Cards.ContainsKey(entry))
        {
            next.Cards[entry] = new LibraryCardInfo { CardId = entry };
            changed = true;
        }
        foreach (var item in session.Items.Where(i => i.Entry == entry)) changed |= Observe(next, item);
        if (changed)
        {
            _roles.SaveLibrary(session.Role!.Id, next.ToByteArray());
            session.Profile.Library = next;
            var attachment = session.Attachment;
            // The library is already committed. Publishing its snapshot needs no realm-wide reservation, and every card sight or
            // Codex kill would otherwise queue one realm waiter behind unrelated role work.
            _loop.TrackRuntimeDetached("card library sync", () =>
                attachment?.Cancelled == true || !ReferenceEquals(session.Attachment, attachment)
                    ? Task.CompletedTask : CharacterService.SyncAsync(session, LibrarySync, session.Profile.Library));
        }
        QueueCollection(session);
    }

    private CharacterService.FirstCardSightPlan? StageFirstCardSight(GameSession session, IReadOnlyList<int> entries, int monster)
    {
        if (session.Profile.Library == null) return null;
        var next = session.Profile.Library.Clone();
        bool changed = CountMonsterKill(next, monster);
        foreach (int entry in entries.Distinct())
            if (_character.IsCard(entry) && !next.Cards.ContainsKey(entry))
            {
                next.Cards[entry] = new LibraryCardInfo { CardId = entry };
                changed = true;
            }
        // Inside an exchange the session shows its staged items: a granted Flash or starred copy (a trade or a
        // synthesis output) raises its entry in the same commit.
        var gained = entries.ToHashSet();
        foreach (var item in session.Items.Where(i => gained.Contains(i.Entry))) changed |= Observe(next, item);
        if (!changed) return null;
        var attachment = session.Attachment;
        var newCards = next.Cards.Keys.Except(session.Profile.Library.Cards.Keys).Order().ToArray();
        long role = session.Role!.Id;
        long epoch = session.Owner?.LifecycleEpoch ?? 0;
        bool countOnly = newCards.Length == 0 && next.Cards.Equals(session.Profile.Library.Cards);
        return new(builder =>
            {
                if (newCards.Length == 0) { builder.RoleBlob(role, "library", next.ToByteArray()); return; } // a Codex kill only
                byte[]? old = _roles.ReadTaskFollowup(builder, role);
                var pending = old is { Length: > 0 }
                    ? JsonSerializer.Deserialize<HashSet<string>>(old) ?? [] : [];
                foreach (long card in newCards) pending.Add($"card-sight/{role}/{epoch}/{card}");
                builder.RoleBlob(role, "library", next.ToByteArray());
                builder.RoleBlob(role, "task_followup", JsonSerializer.SerializeToUtf8Bytes(pending));
            },
            () =>
            {
                session.Profile.Library = next;
                if (attachment?.Cancelled != true && ReferenceEquals(session.Attachment, attachment))
                    _loop.TrackRuntimeDetached("card library sync", () =>
                        attachment?.Cancelled == true || !ReferenceEquals(session.Attachment, attachment)
                            ? Task.CompletedTask : CharacterService.SyncAsync(session, LibrarySync, session.Profile.Library!));
            }, countOnly);
    }

    /// <summary>
    /// 82404: activate a collected card's entry (the request carries the card item id). The shipped client never sends it
    /// (see QueueCollection), so this only answers a client that does; a failed commit changes nothing and answers Unknown.
    /// </summary>
    public async Task UnlockAsync(GameSession session, LibraryCardUnlockReq req)
    {
        using var owner = await session.Owners!.EnterAsync("card/unlock", ReservationKey.Role(session.Role!.Id));
        var context = owner.Context;
        context.AssertRole(session.Role.Id);
        context.BindPresentation(session);
        var attachment = session.Attachment;
        bool ok, failed = false;
        int error;
        using (await CharacterService.Lock(session, context))
        {
            ok = session.Profile.Library != null && session.Profile.Library.Cards.TryGetValue(req.CardId, out var entry) && !(req.IsTreasure ? entry.TreasureUnlock : entry.Unlock);
            if (ok)
            {
                ok = await CommitUnlockAsync(session, req.CardId, req.IsTreasure, notice: true);
                failed = !ok;
            }
            error = session.Profile.Library == null || failed ? ErrorCodes.Unknown : !session.Profile.Library.Cards.ContainsKey(req.CardId) ? ErrorCodes.ItemMissing : ErrorCodes.AlreadyUnlocked;
        }
        if (ok) await PublishUnlockAsync(session, context, attachment);
        if (attachment?.Cancelled != true && ReferenceEquals(session.Attachment, attachment))
            await session.SendGameAsync(LibraryCardUnlock, new LibraryCardUnlockResp { Result = ok ? 0 : error, CardId = req.CardId });
    }

    /// <summary>The entry and its quest follow-up in one commit, with the Collection Points of a normal unlock
    /// (CardUnlockPoints), an owned cd13e/library-award like the Codex monster unlock's. The character lock is held.
    /// False: the paid commit failed and nothing changed.</summary>
    private async Task<bool> CommitUnlockAsync(GameSession session, int card, bool treasure, bool notice)
    {
        var next = session.Profile.Library!.Clone();
        var e = next.Cards[card];
        if (treasure) e.TreasureUnlock = true;
        else e.Unlock = true;
        long role = session.Role!.Id, epoch = session.Owner!.LifecycleEpoch;
        byte[] bytes = next.ToByteArray();
        int points = treasure ? 0 : CardUnlockPoints(card, e.CardStar), item = (int)(Data.Config.PublicParams.Of(_data).LibraryOverviewPointID ?? 0);
        if (points <= 0 || item <= 0)
        {
            await _roles.CommitCardUnlockAsync(role, epoch, card, treasure, bytes, session.Items,
                _character.FamilyEconomy(session, "cd13a/card-unlock", [], [], new { CardId = card, IsTreasure = treasure }),
                () => session.Profile.Library = next);
            return true;
        }
        try
        {
            bool ok = await _character.ApplyAwardAsync(session, new AwardPlan(0, 0, [new AwardGrant(item, points)]),
                persist: tx => _roles.StageCardUnlock(tx, role, epoch, card, false, bytes),
                stateLockHeld: true, committed: () => session.Profile.Library = next, suppressRewardNotice: !notice,
                ownedAward: new CharacterService.OwnedAwardSource("cd13e/library-award",
                    $"library-card/{role}/{card}",
                    new { Version = 1, Card = card, Item = item, Points = points }));
            if (ok) _log.LogInformation("{Name} unlocks card {Card} (treasure {Treasure}): {Points} x {Item}",
                session.Role.Name, card, treasure, points, item);
            return ok;
        }
        catch (Exception fault) when (fault is not OperationCanceledException)
        {
            _log.LogError(fault, "Card {Card} unlock failed for {Role}", card, role);
            return false;
        }
    }

    /// <summary>After the character lock: the 5057 change, the mandatory quest refresh and the collection subscribers.</summary>
    private async Task PublishUnlockAsync(GameSession session, OwnerContext context, AttachmentLease? attachment)
    {
        if (attachment?.Cancelled != true && ReferenceEquals(session.Attachment, attachment))
            await CharacterService.SyncAsync(session, LibrarySync, session.Profile.Library!);
        if (RequiredCollectionRefresh is { } refresh)
            try { await refresh(session, context); }
            catch (Exception e) { _log.LogError(e, "Mandatory card quest refresh remains pending for role {Role}", session.Role!.Id); }
        // Quest collection subscribers may deliver rewards; run them after the character lock and before any reply.
        // The library was already committed, so a failed subscriber cannot turn a successful unlock into a lost reply.
        if (attachment?.Cancelled != true && ReferenceEquals(session.Attachment, attachment))
            foreach (var handler in CollectionChanged.Handlers)
                try { await handler(session); }
                catch (Exception e) { _log.LogError(e, "Card collection callback failed for role {Role}", session.Role!.Id); }
    }

    /// <summary>
    /// PublicParamConfig.LibraryCardUnlockReward[ItemConfig._iQuality].PointValue["0"]: the Collection Points a card's
    /// collection entry shows (UI_Sys_LibraryList_CardWidgetCtrl, m_kTTXT_Point; "0" is the card's base star level).
    /// The points are item LibraryOverviewPointID, as for monsters. (inferred) Only the normal unlock pays: the entry shows
    /// one value, and no client lookup reaches the 104..106 rows (no ItemConfig._iQuality above 6), so a treasure unlock
    /// pays nothing and keeps its plain commit. The tier rows the entry already reached (cardStar) are lit by the same
    /// unlock (GetCardRewardHas) and pay their own PointValue with it (inferred; tiers 1..3 hold 0 in this client).
    /// </summary>
    private int CardUnlockPoints(int card, int reachedStar) => TierPoints(card, -1, reachedStar);

    /// <summary>
    /// 82405: the Codex overview theme. LC_DAL_Library._processLibraryChangeUI (lua:372-402) sets the dataset's
    /// iSelectUI to the reply's themeId, so the reply echoes the theme (the generic empty reply set it to 0, which is
    /// no LibraryThemeConfig row). The theme must exist and its _iUnlockCondition (theme 2: 15000000, item 118 >= 1000)
    /// hold; it is kept in DBLibraryInfo.overviewTheme, which the login 5057 maps to iSelectUI (lua:597, 790).
    /// </summary>
    public async Task SwitchThemeAsync(GameSession session, LibrarySwitchThemeReq req)
    {
        int code;
        using (await CharacterService.Lock(session))
        {
            code = session.Profile.Library == null || session.Role == null ? ErrorCodes.FeatureUnavailable
                : _data.Row("LibraryThemeConfig", req.ThemeId) is not { } theme ? ErrorCodes.Parameter
                : !_functions.ConditionMet(session, GameData.Int(theme, "_iUnlockCondition")) ? ErrorCodes.UnlockRequirement
                : 0;
            if (code == 0 && session.Profile.Library!.OverviewTheme != req.ThemeId)
            {
                var next = session.Profile.Library.Clone();
                next.OverviewTheme = req.ThemeId;
                var transaction = _roles.NewTransaction();
                transaction.RoleBlob(session.Role!.Id, "library", next.ToByteArray());
                try
                {
                    await _roles.CommitAsync(transaction, "card/switch-theme", _ => session.Profile.Library = next);
                }
                catch (Exception e)
                {
                    LogThemeSwitchFailed(_log, e, req.ThemeId, session.Role.Id);
                    code = ErrorCodes.Unknown;
                }
                if (code == 0)
                    await CharacterService.SyncAsync(session, LibrarySync, session.Profile.Library);
            }
        }
        await session.SendGameAsync(LibrarySwitchTheme, new LibrarySwitchThemeResp { Result = code, ThemeId = code == 0 ? req.ThemeId : session.Profile.Library?.OverviewTheme ?? 0 });
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Card theme switch to {ThemeId} failed for role {Role}")]
    private static partial void LogThemeSwitchFailed(ILogger logger, Exception error, int themeId, long role);
}
