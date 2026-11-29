using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data.Config;
using Operation = Romsg.KafraWarehouseReq.Types.Operation;

namespace Ro3Emu.Server.Game;

public sealed partial class CharacterService
{
    // Private interoperability extension. 31410-31412 remain equipment socket operations.
    internal const uint KafraWarehouse = 190001;

    internal async Task WarehouseAsync(GameSession session, KafraWarehouseReq req, SceneService scene)
    {
        if (session.Role == null || session.Progress == null)
        {
            await session.SendGameAsync(KafraWarehouse, new KafraWarehouseResp { Result = ErrorCodes.NpcMissing });
            return;
        }
        using var gate = await LockAsync(session);
        int access = scene.WarehouseAccess(session, req.NpcUid);
        var reply = new KafraWarehouseResp { NpcUid = req.NpcUid, Result = access };
        if (access != 0)
        {
            await session.SendGameAsync(KafraWarehouse, reply);
            return;
        }

        long role = session.Role.Id;
        var record = roles.LoadWarehouse(role) is { Length: > 0 } bytes
            ? KafraWarehouseRecord.Parser.ParseFrom(bytes) : new KafraWarehouseRecord();
        var stored = itemStore.LoadWarehouse(role);
        var tabs = WarehouseConfig.All(data).OrderBy(t => t.Id).Select(row =>
        {
            var price = row.UnlockPrice();
            return new KafraWarehouseTab
            {
                Id = checked((int)row.Id), Capacity = checked((int)row.Capacity),
                PriceAsset = price.Asset, PriceAmount = price.Amount, Unlocked = price.Amount == 0 || record.PurchasedTabs.Contains((int)row.Id)
            };
        }).ToList();

        if (req.Operation != Operation.Open)
        {
            var tab = tabs.Find(t => t.Id == req.Tab);
            int result = req.Revision != record.Revision || tab == null ? ErrorCodes.Parameter : 0;
            var nextBag = session.Items.Select(i => i.Clone()).ToList();
            var nextStored = stored.Select(i => i.Clone()).ToList();
            RoleProgress? progress = null;
            List<(int Entry, long Count)> costs = [];
            if (result == 0 && req.Operation == Operation.Unlock)
            {
                if (tab!.Unlocked || tabs.FirstOrDefault(t => !t.Unlocked) != tab) result = ErrorCodes.Parameter;
                else if (session.Progress.Currency.GetValueOrDefault(tab.PriceAsset) < tab.PriceAmount) result = ErrorCodes.CurrencyShort;
                else
                {
                    progress = CloneProgress(session.Progress);
                    progress.Currency[tab.PriceAsset] -= tab.PriceAmount;
                    costs.Add((tab.PriceAsset, tab.PriceAmount));
                    record.PurchasedTabs.Add(tab.Id);
                    tab.Unlocked = true;
                }
            }
            else if (result == 0)
            {
                if (!tab!.Unlocked) result = ErrorCodes.FunctionLocked;
                else if (req.Operation is not (Operation.Deposit or Operation.Withdraw)) result = ErrorCodes.Parameter;
                else result = StageWarehouseTransfer(session, req, tab, nextBag, nextStored);
            }

            if (result == 0)
            {
                record.Revision = checked(record.Revision + 1);
                string action = req.Operation.ToString().ToLowerInvariant();
                RequireOwnedRole(session).BindPresentation(session);
                var tx = roles.NewTransaction();
                List<InvItem> after = [.. nextBag, .. nextStored];
                int receipt = tx.ItemDelta(role, [.. session.Items, .. stored], after);
                tx.RoleBlob(role, "warehouse", record.ToByteArray());
                if (progress != null) tx.Progress(role, progress);
                var plans = PrunedEquipmentPlans(session, nextBag);
                if (plans != null) tx.RoleBlob(role, "equip_plans", plans.ToByteArray());
                tx.WithEconomy(FamilyEconomy(session, "cd13a/character-warehouse-" + action, costs, [],
                    new { req.Tab, req.ItemGuid, req.Quantity, record.Revision, Action = action }));
                await roles.CommitAsync(tx, "character/warehouse-" + action, receipts =>
                {
                    var ids = (long[])receipts[receipt]!;
                    ItemSnapshotWritePlan.ApplyGuids(after, ids);
                    ApplyStagedItems(session, nextBag, ids[..nextBag.Count]);
                    if (progress != null) CopyProgress(session.Progress, progress);
                    if (plans != null) session.EquipmentPlans = plans;
                });
                stored = nextStored;
                await SyncItemsAsync(session); // 5009 also carries the wallet debit on unlock.
                if (plans != null) await SyncEquipmentAsync(session);
            }
            reply.Result = result;
        }
        reply.Revision = record.Revision;
        reply.Tabs.Add(tabs);
        foreach (var item in stored.OrderBy(i => i.Grid).ThenBy(i => i.Sort))
            reply.Slots.Add(new KafraWarehouseSlot { Tab = item.Grid, Slot = checked((int)item.Sort), Item = ItemInfo(item) });
        await session.SendGameAsync(KafraWarehouse, reply);
    }

    private int StageWarehouseTransfer(GameSession session, KafraWarehouseReq req, KafraWarehouseTab tab,
        List<InvItem> bag, List<InvItem> stored)
    {
        bool deposit = req.Operation == Operation.Deposit;
        var source = deposit ? bag : stored;
        var destination = deposit ? stored : bag;
        var item = source.Find(i => i.Guid == req.ItemGuid && i.Grid == (deposit ? 0 : tab.Id));
        if (item == null) return ErrorCodes.ItemMissing;
        if (req.Quantity <= 0) return ErrorCodes.Parameter;
        if (req.Quantity > item.Stack) return ErrorCodes.ItemsShort;
        if (item.IsLocked || EmblemService.IsReserved(session, item) || TotemService.IsReserved(session, item)) return ErrorCodes.ItemLocked;
        if (item.BindType != 0 || item.BindExpire != 0) return ErrorCodes.TradeBound;
        if (ItemConfig.Get(data, item.Entry) is not { } row) return ErrorCodes.ItemNoConfig;
        int pack = TotemService.IsTotem(data, item.Entry) ? 4 : EmblemService.IsEmblem(data, item.Entry) ? 5 : ConfigPack(row.Row);
        if (deposit && item.Pack != pack) return ErrorCodes.ItemMissing;
        int destinationPack = deposit ? ItemStore.WarehousePack : pack;
        int destinationGrid = deposit ? tab.Id : 0;
        var contents = destination.Where(i => i.Pack == destinationPack && i.Grid == destinationGrid).OrderBy(i => i.Sort).ToList();
        int capacity = deposit ? tab.Capacity : PackCapacity(pack);
        bool plain = !IsEquipment(item.Entry) && PlainStack(item);
        if (!plain && req.Quantity != item.Stack) return ErrorCodes.Parameter;
        int remaining = req.Quantity;
        if (plain && row.StackLimit > 1)
        {
            foreach (var target in contents.Where(i => i.Entry == item.Entry && PlainStack(i) && i.Stack < row.StackLimit))
            {
                int moved = (int)Math.Min(remaining, row.StackLimit - target.Stack);
                target.Stack += moved;
                remaining -= moved;
                if (remaining == 0) break;
            }
        }
        if (remaining > 0)
        {
            if (contents.Count >= capacity) return ErrorCodes.BagFull;
            var moved = item.Clone();
            if (req.Quantity != item.Stack) moved.Guid = 0;
            moved.Stack = remaining;
            moved.Pack = destinationPack;
            moved.Grid = destinationGrid;
            moved.Sort = deposit ? Enumerable.Range(1, capacity).First(slot => contents.All(i => i.Sort != slot))
                : contents.Select(i => i.Sort).DefaultIfEmpty(0).Max() + 1;
            destination.Add(moved);
        }
        item.Stack -= req.Quantity;
        if (item.Stack == 0) source.Remove(item);
        return 0;
    }

    private static bool PlainStack(InvItem item) =>
        !item.IsLocked && item.BindType == 0 && item.BindExpire == 0 &&
        item.Attrs is not { Count: > 0 } && item.StringAttrs is not { Count: > 0 } && item.Enchantments.Count == 0;
}
