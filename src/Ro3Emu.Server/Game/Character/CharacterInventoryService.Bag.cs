using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;

using LifeItemExchangeScope = Ro3Emu.Server.Game.CharacterService.LifeItemExchangeScope;

namespace Ro3Emu.Server.Game;

public sealed partial class CharacterInventoryService
{
    // ---- bag: clear, use, sort and pack ----

    public async Task<string> ClearBagAsync(GameSession session)
    {
        using var _ = await LockAsync(session);
        var removed = session.Items.Where(i => i.Grid == 0 && !EmblemService.IsReserved(session, i) && !TotemService.IsReserved(session, i)).ToList();
        var next = session.Items.Except(removed).Select(i => i.Clone()).ToList();
        await CommitCharacterAsync(session, "gm-clear", nextItems: next,
            costs: [.. removed.Select(i => (i.Entry, (long)i.Stack))]);
        await SyncItemsAsync(session);
        if (removed.Count > 0) character.PublishStateChanged(session);
        return $"Removed {removed.Count} item(s).";
    }

    private void TakeFromStack(GameSession session, InvItem item, int take, List<InvItem> changed, List<InvItem> removed,
        bool persist = true)
    {
        item.Stack -= take;
        if (item.Stack > 0)
        {
            if (persist) itemStore.Update(item);
            changed.Add(item);
        }
        else
        {
            if (persist) itemStore.Delete(item.Guid);
            session.Items.Remove(item);
            removed.Add(item);
        }
    }

    /// <summary>31323: uses one item from a stack (the client plays the item's own effect list).</summary>
    public Task UseItemAsync(GameSession session, ItemUseReq req) => UseItemCoreAsync(session, req, reply: true);

    /// <summary>The server uses one unit itself: the same validated path, without a 31323 reply nobody asked for.</summary>
    internal Task<int> AutoUseItemAsync(GameSession session, long guid) =>
        UseItemCoreAsync(session, new ItemUseReq { ItemGuid = guid, ItemCount = 1 }, reply: false);

    internal async Task<int> UseItemCoreAsync(GameSession session, ItemUseReq req, bool reply)
    {
        if (session.Role == null)
        {
            if (reply) await session.SendGameAsync(ItemUse, new ItemUseResp { Result = ErrorCodes.FeatureUnavailable, ItemGuid = req.ItemGuid });
            return ErrorCodes.FeatureUnavailable;
        }
        // An action reserving a world family's keys (a group's, a guild's) is its request (E1.5): the bag is read here.
        var keys = ItemUseKeys(session, req.ItemGuid);
        return await character.Loop.InScopeAsync(session, keys != null, () => EnterItemUseAsync(session, keys), async () =>
        {
            var (result, move) = await UseItemLockedAsync(session, req, reply);
            if (move != null) await move();
            return result;
        });
    }

    /// <summary>The use under the treasure gate and the state lock. A wing's scene change is returned to run after them:
    /// leaving a field settles Bonus Time, whose quest rewards take the state lock.</summary>
    private async Task<(int Result, Func<Task>? Move)> UseItemLockedAsync(GameSession session, ItemUseReq req, bool reply)
    {
        using var activityGate = await LockTreasureUseAsync(session, req);
        using var _ = await LockAsync(session);
        var item = session.Items.FirstOrDefault(i => i.Guid == req.ItemGuid && i.Grid == 0);
        int count = req.ItemCount;
        var row = item != null ? data.Row("ItemConfig", item.Entry) : null;
        long now = session.NowMs;
        int group = row is { } r0 && r0.TryGetField("_kCDGroup", out var g) && g.ValueKind == JsonValueKind.Array && g.GetArrayLength() > 0
            ? (int)(GameData.Number(g[0]) ?? 0) : 0;
        int result = count is <= 0 or > 999 ? ErrorCodes.Parameter
            : item == null || EmblemService.IsEmblem(data, item.Entry) || EmblemService.IsReserved(session, item) || TotemService.IsReserved(session, item) ? ErrorCodes.ItemMissing
            : item.Stack < count ? ErrorCodes.ItemsShort : row == null ? ErrorCodes.ItemNoConfig
            : count > 1 && GameData.Int(row.Value, "_iGroupUse") == 0
                && !(LifeItemUse != null && HandlesLifeItem(row.Value)) && !IsChoiceBox(row.Value) ? ErrorCodes.Parameter
            : req.ItemParam.Count > 0 && WingDestination(row.Value, req) == null && !CarriesPetChoice(row.Value, req)
                && !CarriesBoxParam(row.Value, req)
                && !AcceptsItemActionParam(row.Value, req) ? ErrorCodes.FeatureUnavailable
            : item.BindExpire > 0 && item.BindExpire <= UseClock.GetUtcNow().ToUnixTimeSeconds() ? ErrorCodes.ItemMissing
            : session.Dead ? ErrorCodes.UseWhileDead
            : IsItemUseForbidden?.Invoke(session) == true ? ErrorCodes.ItemUseForbidden
            : session.Combat.ItemCds.GetValueOrDefault(item.Entry) > now || group > 0 && session.Combat.ItemGroupCds.GetValueOrDefault(group) > now ? ErrItemInCd
            : 0;
        if (result == 0) result = ItemRuleError(session, row!.Value, item!.Entry, count);
        if (result != 0)
        {
            if (reply) await session.SendGameAsync(ItemUse, new ItemUseResp { Result = result, ItemGuid = req.ItemGuid });
            return (result, null);
        }
        int entry = item!.Entry;
        // Cooldowns: ItemConfig._iCD for the item, _kCDGroup [group, shareMs] for its group; absolute end times.
        long itemCd = GameData.Int(row!.Value, "_iCD") is var cd and > 0 ? now + cd : 0;
        long shareCd = group > 0 && row.Value.TryGetField("_kCDGroup", out var g2) && g2.GetArrayLength() > 1 && GameData.Number(g2[1]) is { } share and > 0
            ? now + (long)share : 0;
        var stored = session.Profile.BagState.Info.Clone();
        int useTimes = StageUseTimes(stored, row.Value, entry, count);
        if (itemCd > 0 || shareCd > 0)
        {
            stored.ItemCds ??= new CdData();
            stored.ShareCds ??= new CdData();
            if (itemCd > 0) stored.ItemCds.Data[entry] = itemCd;
            if (shareCd > 0) stored.ShareCds.Data[group] = shareCd;
        }
        // The specialized owner consumes the item itself. Include cooldowns in that same transaction too.
        byte[] cooldownBytes = stored.ToByteArray();
        void PersistCooldown(RoleItemPlanBuilder builder) => builder.RoleBlob(session.Role!.Id, "bag_state", cooldownBytes);
        void PublishCooldown()
        {
            session.Profile.BagState.Info = stored;
            if (itemCd > 0) session.Combat.ItemCds[entry] = itemCd;
            if (shareCd > 0) session.Combat.ItemGroupCds[group] = shareCd;
        }
        int? specialized = null;
        if (SpecialItemUse.Count > 0 || LifeItemUse != null)
        {
            var lifeUse = new LifeItemExchangeScope(session, PersistCooldown, PublishCooldown);
            var previous = LifeItemExchange.Value;
            LifeItemExchange.Value = lifeUse;
            try
            {
                foreach (var handler in SpecialItemUse.Handlers)
                {
                    specialized = await handler(session, req, item, row.Value, count);
                    if (specialized != null) break;
                }
                if (specialized == null && LifeItemUse != null)
                    specialized = await LifeItemUse(session, item, row.Value, count);
            }
            finally { lifeUse.Active = false; LifeItemExchange.Value = previous; }
        }
        if (specialized == null && IsTreasureMapUse(row.Value))
            specialized = StartTreasureMap == null ? ErrorCodes.FeatureUnavailable
                : await StartTreasureMap(session, req, PersistCooldown, PublishCooldown);
        result = specialized ?? (CanApplyUseEffects(row.Value) ? WingError(session, row.Value, req) : ErrorCodes.FeatureUnavailable);
        if (result != 0)
        {
            if (reply) await session.SendGameAsync(ItemUse, new ItemUseResp { Result = result, ItemGuid = req.ItemGuid });
            return (result, null);
        }
        if (specialized == null)
        {
            var stagedItems = session.Items.Select(i => i.Clone()).ToList();
            var stagedItem = stagedItems.Single(i => i.Guid == item.Guid);
            stagedItem.Stack -= count;
            if (stagedItem.Stack == 0) stagedItems.Remove(stagedItem);
            // A consumed unit and its cooldown are one durable transition. Publish only after commit.
            await CommitCharacterAsync(session, "use", nextItems: stagedItems,
                blobs: new Dictionary<string, byte[]> { ["bag_state"] = cooldownBytes },
                apply: PublishCooldown, costs: [(entry, count)]);
        }
        if (reply)
            await session.SendGameAsync(ItemUse, new ItemUseResp
            { Result = 0, ItemGuid = item.Guid, ItemCount = count, ItemId = entry, ItemCd = itemCd, ShareCd = shareCd, ItemTimes = useTimes });
        await SyncItemsAsync(session);
        if (itemCd > 0 || shareCd > 0)
        {
            var notify = new ItemsCDNotify();
            notify.Items.Add(new ItemCDInfo { ItemId = entry, ItemCd = itemCd, ShareCd = shareCd });
            await session.SendGameAsync(ItemsCdNotify, notify);
        }
        var move = specialized == null ? await ApplyUseEffectsAsync(session, row.Value, count, req) : TakeItemActionFollowUp(session);
        foreach (var handler in ItemUsed.Handlers) handler(session, entry, count);
        character.PublishStateChanged(session);
        return (0, move);
    }

    private const int ErrItemInCd = 161;

    /// <summary>Shortcut/quick-use eligibility recognizes each effect owner; actual use rechecks their runtime limits.</summary>
    internal bool CanUseItemEffects(JsonElement row) => CanApplyUseEffects(row)
        || SpecialItemUse.Count > 0 && HandlesCollectionItem(row)
        || HandlesItemAction(row)
        || LifeItemUse != null && HandlesLifeItem(row)
        || StartTreasureMap != null && IsTreasureMapUse(row)
        || SpecialItemUse.Count > 0 && IsAwardBox(row);

    private static bool HandlesCollectionItem(JsonElement row)
    {
        if (!row.TryGetField("_iUseEffect", out var effects) || effects.ValueKind != JsonValueKind.Array
            || effects.GetArrayLength() != 1 || effects[0].ValueKind != JsonValueKind.Array
            || effects[0].GetArrayLength() == 0) return false;
        return GameData.Number(effects[0][0]) is 200 or 201;
    }

    private static bool HandlesLifeItem(JsonElement row)
    {
        if (!row.TryGetField("_iUseEffect", out var effects) || effects.ValueKind != JsonValueKind.Array
            || effects.GetArrayLength() != 1 || effects[0].ValueKind != JsonValueKind.Array) return false;
        var effect = effects[0];
        long Arg(int n) => effect.GetArrayLength() > n ? (long)(GameData.Number(effect[n]) ?? 0) : 0;
        return Arg(0) == 607 || Arg(0) == 315 && Arg(1) == LifeJobService.VigorId;
    }

    private bool CanApplyUseEffects(JsonElement row)
    {
        if (GameData.Int(row, "_iIsUse") == 0 || !row.TryGetField("_iUseEffect", out var effects)
            || effects.ValueKind != JsonValueKind.Array || effects.GetArrayLength() == 0) return false;
        bool wing = IsWing(row);
        foreach (var effect in effects.EnumerateArray())
        {
            if (effect.ValueKind != JsonValueKind.Array || effect.GetArrayLength() == 0 || GameData.Number(effect[0]) is not { } number) return false;
            // A wing's other effects (8 CloseUI, 104 RebuildAutoMovePath, 106 UseWingEnd) are client-hosted
            // (ActionConfig _iEXECHost 0): the client plays them after the 31323 reply.
            if (wing && ClientHosted((int)number)) continue;
            if (number != 100 && (number != 203 || GiveBuff == null) && (number is not (JumpSameMap or JumpOtherMap) || WingJump == null)) return false;
        }
        return true;
    }

    private const int JumpSameMap = 101, JumpOtherMap = 102;

    /// <summary>A 204 SelfChoosePet box sends its pick as selfChoosePet; PetService.TryUseSelfChooseAsync owns the use.</summary>
    private static bool CarriesPetChoice(JsonElement row, ItemUseReq req) => UseActions(row).Contains(PetService.SelfChoosePetAction)
        && req.ItemParam.Count == 1 && req.ItemParam[0].VarCase == ItemUseParamInfo.VarOneofCase.SelfChoosePet;

    private bool ClientHosted(int action) => data.Row("ActionConfig", action) is { } a && GameData.Int(a, "_iEXECHost") == 0;

    /// <summary>ItemConfig 1002001 Fly Wing [[101,0],[104],[106]] and 1002000 Butterfly Wing [[8,...],[102,0],[104]].</summary>
    private static bool IsWing(JsonElement row) => UseActions(row).Any(a => a is JumpSameMap or JumpOtherMap);

    private static IEnumerable<int> UseActions(JsonElement row) =>
        row.TryGetField("_iUseEffect", out var effects) && effects.ValueKind == JsonValueKind.Array
            ? effects.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0)
                .Select(e => (int)(GameData.Number(e[0]) ?? 0))
            : [];

    /// <summary>
    /// The Butterfly Wing's destination: the map the player picked on the map panel, sent as the single
    /// ItemUseParamInfo.butterflyWings.mapId (re/clientB/lua-src/Logic/Knapsack/LC_ItemHelper.lua:1236-1270). The panel
    /// only offers maps whose MapConfig._iFly is 1 (Config/CFG/Lua_CFG_MapConfigBase.lua:174-189 CanFly).
    /// </summary>
    private long? WingDestination(JsonElement row, ItemUseReq req)
    {
        if (!UseActions(row).Contains(JumpOtherMap) || req.ItemParam.Count != 1
            || req.ItemParam[0].VarCase != ItemUseParamInfo.VarOneofCase.ButterflyWings) return null;
        long map = req.ItemParam[0].ButterflyWings.MapId;
        return data.Row("MapConfig", map) is { } m && GameData.Int(m, "_iFly") == 1 ? map : null;
    }

    /// <summary>
    /// Refusals before the item is spent: a Fly Wing needs a current map with _iFly 1 (the client checks the same,
    /// LC_ItemHelper.lua:1330-1360) and no instance; a Butterfly Wing needs its picked destination.
    /// </summary>
    private int WingError(GameSession session, JsonElement row, ItemUseReq req)
    {
        var actions = UseActions(row).ToList();
        if (!actions.Any(a => a is JumpSameMap or JumpOtherMap)) return 0;
        // Neither wing leaves an instance or interrupts a scene load (a Butterfly Wing out of a dungeon would skip its
        // leave/settlement path).
        if (session.InstanceId != 0 || session.SceneLoading) return ErrorCodes.FeatureUnavailable;
        if (actions.Contains(JumpOtherMap) && WingDestination(row, req) == null) return ErrorCodes.Parameter;
        if (actions.Contains(JumpSameMap) && (data.Row("MapConfig", session.SceneEntry) is not { } map
            || GameData.Int(map, "_iFly") != 1)) return ErrorCodes.FeatureUnavailable;
        return 0;
    }

    /// <summary>
    /// ItemConfig._iUseEffect [[actionId, args...]] for server actions (ActionConfig _iEXECHost 1): 100 RecoverFixed
    /// [1 HP / 2 SP, flat, percent of max /10000], 203 GivePlayerBuff [buffId]. Others are logged. Returns a wing jump.</summary>
    private async Task<Func<Task>?> ApplyUseEffectsAsync(GameSession session, JsonElement row, int count, ItemUseReq? req = null)
    {
        Func<Task>? move = null;
        if (!row.TryGetField("_iUseEffect", out var effects) || effects.ValueKind != JsonValueKind.Array) return move;
        foreach (var e in effects.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() == 0 || GameData.Number(e[0]) is not { } action) continue;
            double Arg(int i) => e.GetArrayLength() > i ? GameData.Number(e[i]) ?? 0 : 0;
            switch ((int)action)
            {
                case 100:
                    var stats = Stats(session);
                    bool sp = Arg(1) == 2;
                    long max = sp ? stats[MaxSp] : stats[MaxHp];
                    long gain = EquipmentStunts.PotionRecovery(session, Arg(2) + max * Arg(3) / 10000, count, data);
                    if (sp) await SetHpSpAsync(session, null, stats[Sp] + gain);
                    else await SetHpSpAsync(session, stats[Hp] + gain, null);
                    break;
                case 203:
                    if (GiveBuff != null) await GiveBuff(session, (int)Arg(1), 0);
                    break;
                case JumpSameMap when WingJump is { } sameMap:
                    move = () => sameMap(session, session.SceneEntry);
                    break;
                case JumpOtherMap when WingJump is { } otherMap && req != null && WingDestination(row, req) is { } destination:
                    move = () => otherMap(session, destination);
                    break;
                case var client when ClientHosted(client):
                    break;
                default:
                    log.LogInformation("Item use action {Action} not implemented ({Effect})", (int)action, e.ToString());
                    break;
            }
        }
        return move;
    }

    /// <summary>31301 sort: items of the pack ordered by ItemConfig._iSort then id; the reply must echo the request.</summary>
    public async Task SortAsync(GameSession session, ArrangeItemReq req)
    {
        using var _ = await LockAsync(session);
        int pack = (int)req.PackType;
        var staged = session.Items.Select(i => i.Clone()).ToList();
        var items = staged.Where(i => i.Grid == 0 && i.Pack == pack)
            .OrderBy(i => data.Row("ItemConfig", i.Entry) is { } r ? GameData.Int(r, "_iSort") : 0).ThenBy(i => i.Entry).ThenByDescending(i => i.Stack).ToList();
        for (int n = 0; n < items.Count; n++)
        {
            items[n].Sort = n + 1;
        }
        await CommitCharacterAsync(session, "sort", nextItems: staged);
        await session.SendGameAsync(PackItems, new ArrangeItemRes { Result = 0, Req = req });
        await SyncItemsAsync(session);
    }

    internal ItemInfoCache ProjectBag(GameSession session) =>
        new(session.Synced.Bag, seasons.SeasonId, ProjectItem, session.Synced.Bag == null ? session.Items.Count : 0);

    internal DBPackInfo ProjectPack(int id, IEnumerable<InvItem> items, ItemInfoCache projection)
    {
        var pack = new DBPackInfo();
        bool reuse = projection.CheckLayout(id, items);
        InvItem? last = null;
        foreach (var item in items)
        {
            if (projection.NeedsInfo(item)) pack.Items[item.Guid] = ItemInfo(item);
            if (!reuse) pack.SortedIndex[item.Guid] = item.Sort;
            last = item;
        }
        if (last != null) pack.PackCapacity = PackCapacity(last.Pack);
        return pack;
    }

    internal int PackCapacity(int pack) => (int)(data.Row("BackpackConfig", pack) is { } row ? GameData.Int(row, "_iTabCapacity") : 0);

    private const int PackItem = 1;

    /// <summary>The bag packs, PackType_Item (1) to PackType_Emblem (5) (Lua_GameDefine PackType_*, the Backpack window's
    /// tabs); BackpackConfig row 6 is the pet DecomposeTab, not a pack.</summary>
    private const int LastBagPack = 5;

    /// <summary>
    /// The bag pack of an ItemConfig row: the first BackpackConfig tab whose _iTabContent lists the row's _iType (tab 1
    /// [2, 3, 9] consumables, packages and materials; 2 [5] equipment; 3 [4] cards; 4 [7] Divine Totems; 5 [8] Soul
    /// Echoes), else PackType_Item. The client never reads _iTabContent: the Backpack window shows each tab as the pack
    /// the server filled (LC_DAL_Knapsack.InitPackData keys PackItems by the 5009 packInfo key; UI_Sys_BagBaseCtrl lists
    /// PackItems[m_eCurrentType]), and the totem and Soul Echo panels read PackItems[PackType_Totem/Emblem].
    /// ItemConfig._iBagTab is not the pack: totems and Soul Echoes leave it at 1, while 117 materials (Tier N Blueprints,
    /// the Star Cores, the Ignition Agents, all _iType 9) carry 4 and showed in the Divine Totem tab; its only reader is
    /// the combine list (LC_CompositionHelper.BuildComposableItemsFromConfig). Pack 3 must also hold cards only: the 5009
    /// handler sorts it with LC_ItemHelper.SortFuncs[4], which compares kCardInfo.iCardStar, filled only for
    /// enum_ItemType.Card, so a card fragment (_iBagTab 3, type 9) beside a same-quality card made the sort throw and
    /// the client dropped the whole bag.</summary>
    internal static int ConfigPack(GameData data, JsonElement row)
    {
        // The first matching tab wins. TabContent decodes an array, so index it once per host.
        var tabs = data.Derived("CharacterInventory.PackByType", static source =>
        {
            var packs = new Dictionary<long, int>();
            for (int pack = PackItem; pack <= LastBagPack; pack++)
                if (BackpackConfig.Get(source, pack) is { } tab)
                    foreach (long type in tab.TabContent) packs.TryAdd(type, pack);
            return packs;
        });
        return tabs.GetValueOrDefault(GameData.Int(row, "_iType"), PackItem);
    }

    /// <summary>Moves saved bag items into the pack <see cref="ConfigPack"/> gives them: rows granted by _iBagTab alone
    /// (non-cards in the card pack, materials in the Divine Totem pack) or by a path that missed the totem and Soul Echo
    /// packs. The cart (100) and the storages (101..103) are not bag packs.</summary>
    internal void MigrateBagPacks(GameSession session)
    {
        var moved = session.Items.Where(i => i.Grid == 0 && i.Pack is >= PackItem and <= LastBagPack
            && data.Row("ItemConfig", i.Entry) is { } row && ConfigPack(data, row) != i.Pack).ToList();
        if (moved.Count == 0) return;
        var sorts = session.Items.Where(i => i.Grid == 0).GroupBy(i => i.Pack).ToDictionary(g => g.Key, g => g.Max(i => i.Sort));
        var replacements = new Dictionary<InvItem, InvItem>(ReferenceEqualityComparer.Instance);
        var builder = roles.NewTransaction();
        foreach (var old in moved.OrderBy(i => i.Sort).ThenBy(i => i.Guid))
        {
            var item = old.Clone();
            item.Pack = ConfigPack(data, data.Row("ItemConfig", item.Entry)!.Value);
            item.Sort = sorts[item.Pack] = sorts.GetValueOrDefault(item.Pack) + 1;
            builder.ItemUpdate(item);
            replacements[old] = item;
        }
        roles.Commit(builder, "character/bag-pack-migration");
        session.Items = [.. session.Items.Select(i => replacements.GetValueOrDefault(i, i))];
    }

    /// <summary>Mail-only preflight for combined plain, bound, exact-instance and long-currency grants under StateLock.</summary>
    internal int PlainGrantError(GameSession session, IReadOnlyList<(int Entry, int Count)> goods,
        IReadOnlyList<InvItem>? exactGoods = null, IReadOnlyDictionary<int, long>? currencyGoods = null,
        IReadOnlyList<(int Entry, int Count, int Bind)>? boundGoods = null)
    {
        var addedSlots = new Dictionary<int, long>();
        var currency = new Dictionary<int, long>();
        foreach (var group in goods.Select(g => (g.Entry, g.Count, Bind: 0)).Concat(boundGoods ?? []).GroupBy(g => g.Entry))
        {
            if (data.Row("ItemConfig", group.Key) is not { } row || group.Any(g => g.Count <= 0))
                return ErrorCodes.ItemNoConfig;
            long count = group.Sum(g => (long)g.Count);
            if (group.Key is BaseExpItem or JobExpItem)
            {
                long current = group.Key == BaseExpItem ? session.Progress!.Exp : session.Progress!.JobExp;
                if (count > long.MaxValue - current) return ErrorCodes.Parameter;
                continue;
            }
            if (GameData.Int(row, "_iType") == ItemTypeCurrency)
            {
                currency[group.Key] = count;
                continue;
            }
            int pack = ConfigPack(data, row);
            int limit = GameData.Int(row, "_iType") == ItemTypeEquip ? 1 : (int)Math.Max(1, GameData.Int(row, "_iStackLimit"));
            // Bound and unbound grants cannot share a stack (AddItemCore / CanStackGrant).
            foreach (var binding in group.GroupBy(g => g.Bind))
            {
                long free = session.Items.Where(i => CanStackGrant(i, pack, group.Key, limit, binding.Key)).Sum(i => (long)(limit - i.Stack));
                long needed = Math.Max(0, binding.Sum(g => (long)g.Count) - free);
                addedSlots[pack] = addedSlots.GetValueOrDefault(pack) + (needed + limit - 1) / limit;
            }
        }
        foreach (var item in exactGoods ?? [])
        {
            if (item.Stack <= 0 || item.Grid != 0 || data.Row("ItemConfig", item.Entry) is not { } row
                || GameData.Int(row, "_iType") == ItemTypeCurrency) return ErrorCodes.ItemNoConfig;
            int pack = ConfigPack(data, row);
            addedSlots[pack] = addedSlots.GetValueOrDefault(pack) + 1;
        }
        foreach (var (entry, amount) in currencyGoods ?? new Dictionary<int, long>())
        {
            if (amount <= 0 || data.Row("ItemConfig", entry) is not { } row
                || GameData.Int(row, "_iType") != ItemTypeCurrency) return ErrorCodes.ItemNoConfig;
            long other = currency.GetValueOrDefault(entry);
            if (amount > long.MaxValue - other) return ErrorCodes.Parameter;
            currency[entry] = other + amount;
        }
        foreach (var (entry, amount) in currency)
        {
            long current = session.Progress!.Currency.GetValueOrDefault(entry);
            if (current < 0 || amount > long.MaxValue - current) return ErrorCodes.Parameter;
        }
        foreach (var (pack, slots) in addedSlots)
            if (PackCapacity(pack) is var capacity
                && (capacity <= 0 || session.Items.Count(i => i.Grid == 0 && i.Pack == pack) + slots > capacity))
                return ErrorCodes.BagFull;
        return 0;
    }

    internal static long NextSort(GameSession session, int pack) =>
        session.Items.Where(i => i.Grid == 0 && i.Pack == pack).Select(i => i.Sort).DefaultIfEmpty(0).Max() + 1;

    /// <summary>Returns bag details for equipment or null for other loot. Quick equip needs the instance ID,
    /// appraisal and score in the loot notice from RewardService.KilledAsync.</summary>
    internal ItemBaseInfo? EquipmentInfo(InvItem item) => IsEquipment(item.Entry) ? ItemInfo(item) : null;

    internal ItemBaseInfo NoticeItem(int entry, int count) => SeasonItems.Stamp(Data.Config.ItemConfig.Get(data, entry), seasons.SeasonId, new() { ItemEntry = entry, Stack = count });

    /// <summary>ItemBaseInfo as the client parses it: itemInfos must not be empty; equipment must be appraised to be worn.</summary>
    internal ItemBaseInfo ItemInfo(InvItem item) => ProjectItem(item, seasons.SeasonId);

    // Also used for the previous value in a bag increment. Only read the frozen tables and the
    // supplied item and season here, never the session or the current season.
    private ItemBaseInfo ProjectItem(InvItem item, int season)
    {
        // itemBindInfo present (even empty): the bag's sort compares itemBindType of both items, nil < nil throws.
        var info = new ItemBaseInfo
        {
            ItemGuid = item.Guid, ItemEntry = item.Entry, Stack = item.Stack, IsLocked = item.IsLocked,
            ItemBindInfo = new ItemBindInfo { ItemBindType = (ItemBindType)item.BindType, ExpireTimeStamp = item.BindExpire },
        };
        var config = Data.Config.ItemConfig.Get(data, item.Entry);
        SeasonItems.Stamp(config, season, info);
        bool equipment = config is { Type: ItemTypeEquip };
        if (config is { TimeBoundEnum: AcquireTimeBound }) info.ExpireTm = item.BindExpire; // AcquireExpiry
        info.ItemInfos[AttrSetUpSource] = new ItemAttrValue { LongVal = 0 };
        if (equipment) info.ItemInfos[AttrAppraise] = new ItemAttrValue { LongVal = IsAppraised(item) ? 1 : 0 };
        if (item.StoredAttributes is { IsDefault: false } stored)
            foreach (var (key, value) in stored) info.ItemInfos[key] = new ItemAttrValue { LongVal = value };
        else if (item.Attrs is { } attributes)
            foreach (var (key, value) in attributes) info.ItemInfos[key] = new ItemAttrValue { LongVal = value };
        if (item.StringAttrs != null)
            foreach (var (key, value) in item.StringAttrs) info.ItemInfos[key] = new ItemAttrValue { StrVal = value };
        if (equipment) info.ItemInfos[EquipmentRating.ScoreKey] = new ItemAttrValue { LongVal = EquipmentRating.Calculate(item, data) };
        if (config is { Type: 4, SubType: 400 })
            foreach (var key in new[] { AttrCardLevel, AttrCardStar, AttrCardType })
                if (!info.ItemInfos.ContainsKey(key)) info.ItemInfos[key] = new ItemAttrValue { LongVal = 0 };
        if (item.EnchantmentCount == 0) return info;
        foreach (var (id, enchant) in item.Enchantments)
        {
            var value = new EnchantAttr { GetTime = enchant.GetTime };
            value.Attr.Add(enchant.Attr);
            info.Enchantment[id] = value;
        }
        return info;
    }
}
