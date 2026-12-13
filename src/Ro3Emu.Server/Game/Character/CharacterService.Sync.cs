using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class CharacterService
{
    // ---- AUTO_SYNC datasets: build the DB object the client mirrors, send what changed (AutoSync) ----

    /// <summary>
    /// Like <see cref="SyncAsync(GameSession, uint, IMessage, Action{IMessage}?)"/> for a live object: when it still
    /// equals what the client was last sent there is nothing to diff, so no snapshot is taken (talents cloned 5 plans x
    /// 232 nodes on every sync of a login). The version advances exactly as the empty-change path does.
    /// </summary>
    internal static Task SyncAsync(GameSession session, uint msgId, IMessage live, Func<IMessage> snapshot, Action<IMessage>? prepare = null)
    {
        if (Packed.Contains(msgId)
            ? session.SyncedPacked.TryGetValue(msgId, out var bytes) && live.ToByteString().Span.SequenceEqual(bytes)
            : session.Synced.TryGetValue(msgId, out var before) && before.Equals(live))
        {
            NextVersion(session, msgId);
            return Task.CompletedTask;
        }
        return SyncAsync(session, msgId, snapshot(), prepare);
    }

    /// <summary>
    /// Datasets whose last-sent copy is kept serialized rather than as objects. The talents are 5 plans and a global
    /// view of every node (~1,400 node objects, each in a protobuf map entry), a third of a player's heap, and the copy
    /// doubled it; serialized they are a few KB, parsed back only when the next sync needs the difference. Nothing else
    /// reads these from <see cref="GameSession.Synced"/>.
    /// </summary>
    private static readonly System.Collections.Frozen.FrozenSet<uint> Packed =
        System.Collections.Frozen.FrozenSet.ToFrozenSet([SeasonTalentService.TalentSync]);

    /// <summary>What the client was last sent for the dataset, or null before its first (full) send.</summary>
    private static IMessage? LastSent(GameSession session, uint msgId, IMessage now) =>
        Packed.Contains(msgId)
            ? session.SyncedPacked.TryGetValue(msgId, out var bytes) ? now.Descriptor.Parser.ParseFrom(bytes) : null
            : session.Synced.GetValueOrDefault(msgId);

    /// <summary>Sends the dataset's change since the last send (the full object, with syncAllMark, the first time).</summary>
    internal static async Task SyncAsync(GameSession session, uint msgId, IMessage now, Action<IMessage>? prepare = null)
    {
        session.Shards?.Touch(session, "sync"); // the sent views and versions are the session's loop's
        session.PlanPowers?.Invoke(msgId, now);
        var inc = LastSent(session, msgId, now) is { } before
            ? AutoSync.Changes(before, now, NextVersion(session, msgId))
            : AutoSync.Full(now, NextVersion(session, msgId));
        if (Packed.Contains(msgId)) session.SyncedPacked[msgId] = now.ToByteArray();
        else session.Synced[msgId] = now;
        if (inc != null)
        {
            // Optional wire-only initialization for Lua datasets whose full handlers require empty maps.
            prepare?.Invoke(inc);
            await session.SendGameAsync(msgId, inc);
        }
    }

    /// <summary>
    /// 5009 after a bag change. The client keeps socketed cards in the CardStoragePackInfo dataset, which only the full
    /// handler creates (LC_DAL_Item._processStoragePack); the change handler returns while it does not exist. So when
    /// the first card goes into a socket and the client was sent no storagePack, 5009 goes out whole again.
    /// </summary>
    internal async Task SyncItemsAsync(GameSession session, Func<bool>? stillOwner = null)
    {
        var now = BuildItems(session);
        // Rebuild after dropping the old snapshot: retained empty packs have no sortedIndex in a full
        // protobuf decode, but LC_DAL_Knapsack.InitPackData iterates that map for every supplied pack.
        if (ResendItemsWholeIfNeeded(session, now)) now = BuildItems(session);
        KillBags?.Sent(session); // a held kill sync is in this one
        await SyncAsync(session, ItemsSync, now);
        if (stillOwner?.Invoke() == false) return;
        if (PruneEquipmentPlans(session))
        {
            roles.SaveEquipPlans(session.Role!.Id, session.Profile.EquipmentPlans.ToByteArray());
            await SyncEquipmentAsync(session);
        }
    }

    /// <summary>
    /// 5009 goes out whole again when it carries a part the client only builds from a full sync: storagePack (see
    /// <see cref="SyncItemsAsync"/>) or a bag pack the client was never sent. LC_DAL_Knapsack.InitPackData -> InitGridInfo
    /// builds each pack's grid from the full sync only, so gear sent into a pack missing at login (a new character's
    /// first unequipped gear: the starter weapon and shirt are worn, so pack 2 is absent) is stored but never shown.
    /// </summary>
    internal static bool ResendItemsWholeIfNeeded(GameSession session, DBItemsInfo now)
    {
        if (session.Synced.GetValueOrDefault(ItemsSync) is DBItemsInfo sent
            && (now.StoragePack != null && sent.StoragePack == null || now.PackInfo.Keys.Any(k => !sent.PackInfo.ContainsKey(k))))
        {
            session.Synced.Remove(ItemsSync);
            return true;
        }
        return false;
    }

    /// <summary>5066: PlayerBasicInfo (id and career are mandatory); exp is the progress inside the level.</summary>
    internal static RoleBaseInfo BuildBaseInfo(GameSession session)
    {
        var p = session.Progress!;
        var role = session.Role!;
        return new RoleBaseInfo
        {
            Id = role.Id, Name = role.Name, Sex = role.Sex, Career = p.Career, Level = p.Level, JobLevel = p.JobLevel,
            Exp = p.Exp, JobExp = p.JobExp, CreateTime = role.CreateTime,
            CurPower = PowerService.Current(session), HistoryMaxPower = PowerService.History(session),
        };
    }

    /// <summary>5067: all persisted stat-point plans, with the active plan sourced from RoleProgress.</summary>
    private BaseAttrInfo BuildAttr(GameSession session)
    {
        var p = session.Progress!;
        var info = session.Profile.StatPlans.Info.Clone();
        info.AllAttrPoints = TotalPoints(p);
        RefreshPlanBudgets(info, p);
        info.AllPlanBaseProperty.TryGetValue(info.CurPlanIndex, out var saved);
        var active = CurrentPlan(p, saved);
        info.AllPlanBaseProperty[info.CurPlanIndex] = active;
        return info;
    }

    /// <summary>
    /// 5009: bag packs and currencies. A pack the client has stays present (empty) when its last item goes: a full
    /// pack without items decodes to nil and the bag code crashes on it.
    /// </summary>
    internal DBItemsInfo BuildItems(GameSession session)
    {
        var p = session.Progress!;
        var info = new DBItemsInfo { AutoDecomposeSetting = session.Profile.AutoDecompose.Clone() };
        var preferences = session.Profile.BagState.Info;
        info.QuickUseInfos.Add(preferences.QuickUseInfos);
        info.ShortcutBarInfos.Add(FullShortcutBar(preferences.ShortcutBarInfos));
        info.MedicinesAutoUse = WithMedicineDefaults(preferences.MedicinesAutoUse);
        info.CurrentArrowID = preferences.CurrentArrowID;
        info.ItemCds = preferences.ItemCds?.Clone();
        info.ShareCds = preferences.ShareCds?.Clone();
        foreach (var (entry, used) in CurrentUseTimes(preferences)) info.UseTimes[entry] = used;
        var bag = session.Items.Where(i => i.Grid == 0).ToList();
        var packs = bag.Select(i => i.Pack).ToHashSet();
        if (session.Synced.GetValueOrDefault(ItemsSync) is DBItemsInfo sent) packs.UnionWith(sent.PackInfo.Keys);
        foreach (var pack in packs.Order())
        {
            var packInfo = FullPack(bag.Where(i => i.Pack == pack), session);
            packInfo.PackCapacity = pack == 100 ? CareerPackCapacity(session) : PackCapacity(pack);
            info.PackInfo[pack] = packInfo;
        }
        // Keep the core currencies plus liveness (5) even at zero, and project earned reward currencies such as 407.
        foreach (var id in new[] { ZenyId, 2, 3, 5 }.Concat(p.Currency.Keys).Distinct().Order())
            info.Currency[id] = p.Currency.GetValueOrDefault(id);
        // Cards in equipment sockets: storagePack.cardInfo[grid].cardSlotInfo[socket]. Absent until the
        // first card is inserted; afterwards kept (possibly empty) so a removal travels as map deletions, not a reset.
        var socketed = session.Items.Where(i => i.Grid < 0).ToList();
        if (socketed.Count > 0 || session.Synced.GetValueOrDefault(ItemsSync) is DBItemsInfo { StoragePack: not null })
        {
            info.StoragePack = new DBStoragePack();
            foreach (var card in socketed)
            {
                var (grid, socket) = CardSocket(card);
                if (!info.StoragePack.CardInfo.TryGetValue(grid, out var slots)) info.StoragePack.CardInfo[grid] = slots = new DBStoragePackCardInfo();
                slots.CardSlotInfo[socket] = ItemInfo(card);
            }
        }
        ItemInfoCache.Prune(session, bag);
        session.Profile.NewItems.IntersectWith(bag.Select(i => i.Guid));
        foreach (var guid in session.Profile.NewItems) info.GuidToNew[guid] = true;
        return info;
    }

    /// <summary>5007: equipped instances, the plan grid, refine levels of grids 1..7.</summary>
    internal DBEquipInfo BuildEquip(GameSession session)
    {
        var info = session.Profile.EquipmentPlans.Clone();
        var levels = session.Profile.EquipLevels;
        for (int grid = 1; grid <= EquipInfoSlots; grid++)
        {
            info.ItemsRefine[grid] = levels.Refine.GetValueOrDefault(grid);
            info.ItemsStrength[grid] = levels.Strength.GetValueOrDefault(grid);
            if (levels.Luck.GetValueOrDefault(grid) is var luck and > 0) info.RefineLuckyAdd[grid] = luck;
        }
        info.RefineEffectLv = Resonance(session, "RefiningEffectTable");
        foreach (var item in Equipped(session)) info.Items[item.Guid] = ItemInfo(item);
        return info;
    }

    internal static long NextVersion(GameSession session, uint msgId)
    {
        lock (session.Profile.SyncVersions)
        {
            long v = session.Profile.SyncVersions.GetValueOrDefault(msgId) + 1;
            session.Profile.SyncVersions[msgId] = v;
            return v;
        }
    }

    private static async Task<IDisposable?> LockIntentAsync(GameSession session, Func<bool>? stillOwner, bool flush = true)
    {
        var cancellation = stillOwner == null ? CancellationToken.None : session.PendingCharacterIntent;
        try { return await LockAsync(session, flush: flush, cancellation: cancellation); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || stillOwner?.Invoke() == false) { return null; }
    }

    /// <summary>
    /// The character gate. Unless <paramref name="flush"/> is false, a role with deferred field kills writes them first
    /// (stage C3 barrier): the caller then captures and writes state SQL already holds. Only presentation, held bag syncs,
    /// regen and the kill reward itself (it decides per kill) pass false.
    /// </summary>
    internal static async Task<IDisposable> LockAsync(GameSession session, IReadOnlyList<Ownership.ReservationKey>? additionalKeys = null,
        bool flush = true, CancellationToken cancellation = default)
    {
        if (session.Progress == null) throw new InvalidOperationException("not in game");
        Ownership.LegacyOwnerScope? scope = null;
        // A role that left (a logout racing a kill reward) cancels the work as a role change does below.
        long? roleId = session.Role?.Id ?? throw new Ownership.RoleNotAdmittingException("Role left before the character gate was acquired.");
        var attachment = session.Attachment;
        bool acquired = false;
        try
        {
            // Following work (GameLoop.TrackRuntimeDetachedFollowing) is refused once its session moved loop meanwhile.
            Func<bool>? moved = session.Shards is { } shards && GameLoop.Follows(session) && shards.Current is var from
                ? () => shards.ShardOf(session) != from : null;
            if (session.Owners is { } owners)
                scope = await owners.EnterWithGateAsync("Character.StateLock", session.StateLock,
                    [Ownership.ReservationKey.Role(roleId!.Value), .. additionalKeys ?? []], moved, cancellation);
            else await session.StateLock.WaitAsync(cancellation);
            acquired = true;
            if (session.Role?.Id != roleId || !ReferenceEquals(session.Attachment, attachment))
                throw new Ownership.RoleNotAdmittingException("Role changed before the character gate was acquired.");
            if (scope != null)
            {
                scope.Context.AssertRole(roleId!.Value);
                if (session.Owner is { } owner) scope.Context.Pin(owner);
            }
        }
        catch { if (acquired) session.StateLock.Release(); scope?.Dispose(); throw; }
        session.StateLockOperation = scope?.Context.Operation ?? -1;
        session.Shards?.Touch(session, "lock");
        var releaser = new Releaser(session.StateLock, scope, session);
        if (flush && session.FieldGains is { Dirty: true } gains)
        {
            // A failed write refuses the caller: it would otherwise capture gains SQL does not hold.
            try { await gains.FlushLockedAsync(); }
            catch { releaser.Dispose(); throw; }
        }
        return releaser;
    }

    internal sealed class Releaser(SemaphoreSlim gate, IDisposable? scope = null, GameSession? holder = null) : IDisposable
    {
        public void Dispose()
        {
            if (holder != null) holder.StateLockOperation = 0;
            gate.Release();
            scope?.Dispose();
        }
    }

    /// <summary>Whether the current flow is the one holding <paramref name="session"/>'s character gate (LockAsync).</summary>
    internal static bool HoldsStateLock(GameSession session) => session.StateLock.CurrentCount == 0 &&
        session.StateLockOperation != 0 && session.Owners?.Current is { } context && context.Operation == session.StateLockOperation;
}
