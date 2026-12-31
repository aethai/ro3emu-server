using System.Text.Json;
using System.Security.Cryptography;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Divine Totem, MG_Totem 82362..82370 and 5032 (LC_DAL_Totem, LC_TotemHelper).
/// Totems remain bag instances in pack 4; itemInfos 10001/10002/10003 identify the active deployment.
/// Client ranges/weights govern generation; uniform draws inside attribute ranges are (inferred).
/// </summary>
public sealed partial class TotemService
{
    public const uint Sync = 5032;
    public const uint Setup = 82362, Refine = 82363, Learn = 82364, Upgrade = 82365, Combine = 82366,
        SwitchPlan = 82367, Rename = 82368, Swap = 82369, Appraise = 82370;
    public const int Function = 29; // FunctionConfig: Divine Totem
    private readonly GameData _data;
    private readonly CharacterService _character;
    private readonly RoleStore _roles;
    private readonly ItemStore _items;
    private readonly FunctionService _functions;
    private readonly TotemEffects _effects;
    private readonly SeasonService _seasons;
    private readonly TimeProvider _clock;

    public TotemService(GameData data, CharacterService character, RoleStore roles, ItemStore items, FunctionService functions, TotemEffects effects, SeasonService seasons, TimeProvider clock)
    {
        this._data = data; this._character = character; this._roles = roles; this._items = items; this._functions = functions; this._effects = effects; this._seasons = seasons; this._clock = clock;
        character.TotemAttrFactory = CreateAttributes;
        character.SubscribeVolatileAttributes(Attributes); // op 10 reads HP, ops 2/12 count buff piles
    }

    private string RefineEpoch => $"{_seasons.PlayBook}:{_seasons.Start.Ticks}";
    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();
    private static long[][] Rows(JsonElement? v) => v is { ValueKind: JsonValueKind.Array } arr
        ? [.. arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Array)
            .Select(x => x.EnumerateArray().Select(y => (long)(GameData.Number(y) ?? 0)).ToArray())] : [];
    private static long Value(InvItem item, int key) => item.Attrs?.GetValueOrDefault(key) ?? 0;
    public static bool IsTotem(GameData data, int entry) => ItemConfig.Get(data, entry) is { Type: 7 };

    /// <summary>A committed combine: the session and the made totem's entry (quest target 315004).</summary>
    public SyncHook<GameSession, int> Combined { get; } = new("TotemService.Combined");

    /// <summary>The active plan's deployed totem instances.</summary>
    internal static IEnumerable<InvItem> Deployed(GameSession s, GameData data)
    {
        if (s.Profile.Totems?.TotemPlans.TryGetValue(s.Profile.Totems.CurrentPlan, out var plan) != true) yield break;
        foreach (long guid in plan.SetUpTotem.Values.Where(g => g != 0).Distinct())
            if (s.Items.FirstOrDefault(i => i.Guid == guid && i.Grid == 0 && i.Pack == 4 && IsTotem(data, i.Entry)) is { } item)
                yield return item;
    }

    /// <summary>
    /// Attribute lines at their bar's end: value &gt;= the upper bound 260+i, else PublicParam TotemAttrLimits
    /// (LC_ItemProtoParse.lua:700-770 iMaxValue; UI_Sys_Totem_Refine_ListWidgetCtrl.lua:235-250 shows full at iValue &gt;= iMaxValue).
    /// </summary>
    internal static int MaxedAttributes(GameData data, InvItem item)
    {
        var limits = Data.Config.PublicParams.Of(data).TotemAttrLimits ?? [];
        int maxed = 0;
        for (int i = 0; i < 10 && Value(item, 220 + i) is var attr and not 0; i++)
        {
            long upper = item.Attrs!.TryGetValue(260 + i, out long bound) ? bound
                : limits.FirstOrDefault(r => r.Length >= 3 && r[0] == attr)?[2] ?? long.MaxValue;
            if (Value(item, 230 + i) >= upper) maxed++;
        }
        return maxed;
    }

    /// <summary>Every saved plan reserves its GUIDs against unrelated consumption (LC_SchemeHelper.IsInSchemeByItemInfo).</summary>
    public static bool IsReserved(GameSession s, InvItem item) => s.Profile.Totems?.TotemPlans.Values.Any(p => p.SetUpTotem.Values.Contains(item.Guid)) == true;

    public void Load(GameSession s)
    {
        string priorEpoch = System.Text.Encoding.UTF8.GetString(_roles.LoadTotemRefineEpoch(s.Role!.Id) ?? []);
        bool resetRefinements = priorEpoch.Length > 0 && priorEpoch != RefineEpoch;
        var saved = _roles.LoadTotems(s.Role!.Id);
        s.Profile.Totems = saved is { } bytes ? DBTotemInfo.Parser.ParseFrom(bytes) : new DBTotemInfo { Inited = true };
        // (inferred) Five ready, zero-based slots match the shared scheme UI, with explicit empty deployment slots.
        for (int n = 0; n < (Data.Config.PublicParams.Of(_data).SchemeNum ?? 5); n++)
        {
            if (!s.Profile.Totems.TotemPlans.ContainsKey(n)) s.Profile.Totems.TotemPlans[n] = new TotemPlan { PlanName = $"Plan {n + 1}" };
            var plan = s.Profile.Totems.TotemPlans[n];
            for (int slot = 1; slot <= 3; slot++) if (!plan.SetUpTotem.ContainsKey(slot)) plan.SetUpTotem[slot] = 0;
            foreach (var (slot, guid) in plan.SetUpTotem.ToArray()) if (guid != 0 && !s.Items.Any(i => i.Guid == guid && i.Pack != 100 && IsTotem(_data, i.Entry))) plan.SetUpTotem[slot] = 0;
        }
        if (!s.Profile.Totems.TotemPlans.ContainsKey(s.Profile.Totems.CurrentPlan)) s.Profile.Totems.CurrentPlan = 0;
        s.Profile.TotemSwitchUtc = default;
        var copies = s.Items;
        List<InvItem> changed = [];
        if (NeedsLoginMarkers(_data, s.Items, s.Profile.Totems))
        {
            copies = [.. s.Items.Select(i => i.Clone())];
            foreach (var item in copies.Where(i => IsTotem(_data, i.Entry)))
            {
                if (item.Pack != 100) item.Pack = 4; // Merchant cart storage belongs to CharacterService.
                if (item.Attrs == null || !item.Attrs.ContainsKey(220)) item.Attrs = CreateAttributes(item.Entry);
                if (resetRefinements && item.Attrs != null) item.Attrs[270] = 0;
            }
            ApplyMarkers(copies, s.Profile.Totems, Now);
            // Only persist rows changed by normalization.
            changed = [.. copies.Where((item, i) => IsTotem(_data, item.Entry) && !SameTotemState(s.Items[i], item))];
        }
        var totems = s.Profile.Totems.ToByteArray();
        bool totemsChanged = saved == null || !saved.AsSpan().SequenceEqual(totems), epochChanged = priorEpoch != RefineEpoch;
        if (changed.Count == 0 && _roles.IsLoginStaging(s.Role.Id))
        {
            // No item changed (a first login, a new epoch): the blobs join the selection's staged commit.
            if (totemsChanged) _roles.SaveTotems(s.Role.Id, totems);
            if (epochChanged) _roles.SaveTotemRefineEpoch(s.Role.Id, System.Text.Encoding.UTF8.GetBytes(RefineEpoch));
        }
        else if (changed.Count > 0 || totemsChanged || epochChanged)
            _roles.WithTransaction(tx =>
            {
                foreach (var item in changed) _items.Update(item, tx);
                if (totemsChanged) _roles.SaveTotems(s.Role.Id, totems, tx);
                if (epochChanged) _roles.SaveTotemRefineEpoch(s.Role.Id, System.Text.Encoding.UTF8.GetBytes(RefineEpoch), tx);
            });
        s.Items = copies; s.Profile.TotemRefineEpoch = RefineEpoch;
    }

    public Task RefreshEffectsAsync(GameSession s) => _effects.RefreshAsync(s);

    public async Task SyncAsync(GameSession s)
    {
        if (s.Profile.Totems == null) return;
        await RefreshEffectsAsync(s);
        // Power is a view of current item attributes. Keep the committed 5032 state immutable after Apply.
        var wire = s.Profile.Totems.Clone();
        foreach (var p in wire.TotemPlans.Values) p.Power = new PowerUnit { NormalPower = Power(s, p) };
        await CharacterService.SyncAsync(s, Sync, wire);
    }

    internal PowerUnit CurrentPlanPower(GameSession s, DBTotemInfo state) =>
        state.TotemPlans.TryGetValue(state.CurrentPlan, out var plan)
            ? new PowerUnit { NormalPower = Power(s, plan) } : new PowerUnit();

    /// <summary>Shared with atomic Genre application; these markers are the LC_ItemProtoParse deployment source.</summary>
    // A login with no totems needs no inventory copy. ApplyMarkers can also touch a selected
    // GUID or clear an obsolete marker on an ordinary item, so keep those on the staged path.
    internal static bool NeedsLoginMarkers(GameData data, List<InvItem> items, DBTotemInfo state)
    {
        if (state.TotemPlans.GetValueOrDefault(state.CurrentPlan)?.SetUpTotem.Values.Any(id => id != 0) == true) return true;
        foreach (var item in items)
            if (Value(item, 10001) == 1 || IsTotem(data, item.Entry)) return true;
        return false;
    }

    private static bool SameTotemState(InvItem before, InvItem after) => before.Pack == after.Pack
        && (before.Attrs?.Count ?? 0) == (after.Attrs?.Count ?? 0)
        && (before.Attrs == null || before.Attrs.All(kv => after.Attrs!.TryGetValue(kv.Key, out long v) && v == kv.Value));

    public static void ApplyMarkers(IEnumerable<InvItem> inventory, DBTotemInfo state, long now)
    {
        var selected = state.TotemPlans.GetValueOrDefault(state.CurrentPlan)?.SetUpTotem;
        foreach (var item in inventory)
        {
            int slot = selected?.FirstOrDefault(p => p.Value != 0 && p.Value == item.Guid).Key ?? 0;
            if (slot > 0)
            {
                item.Attrs ??= [];
                if (item.Attrs.GetValueOrDefault(10001) != 1 || item.Attrs.GetValueOrDefault(10002) != slot) item.Attrs[10003] = now;
                item.Attrs[10001] = 1; item.Attrs[10002] = slot;
            }
            else if (Value(item, 10001) == 1)
            { item.Attrs![10001] = 0; item.Attrs[10002] = 0; item.Attrs[10003] = 0; }
        }
    }

    public int ValidateSelection(GameSession s, TotemPlan plan)
    {
        if (plan.SetUpTotem.Values.Where(id => id != 0).Distinct().Count() != plan.SetUpTotem.Values.Count(id => id != 0)) return ErrorCodes.TotemMismatch;
        foreach (var (slot, guid) in plan.SetUpTotem)
        {
            if (slot is < 1 or > 3) return ErrorCodes.SlotIndex;
            if (guid == 0) continue;
            if (SlotError(s, slot) is var err and not 0) return err;
            if (ItemError(s, guid) is var itemErr and not 0) return itemErr;
        }
        return 0;
    }

    public int ValidatePlan(GameSession s, int index) => s.Profile.Totems?.TotemPlans.TryGetValue(index, out var p) == true ? ValidateSelection(s, p) : ErrorCodes.TotemPlan;

    private int SlotError(GameSession s, int slot)
    {
        var levels = Data.Config.PublicParams.Of(_data).TotemHoleUnlockLv ?? [];
        return slot is < 1 or > 3 ? ErrorCodes.SlotIndex
            : slot <= levels.Length && s.Progress!.Level < levels[slot - 1] ? ErrorCodes.SlotSealed : 0;
    }

    private InvItem? Find(GameSession s, long guid) => s.Items.FirstOrDefault(i => i.Guid == guid && i.Grid == 0 && i.Pack == 4 && IsTotem(_data, i.Entry));

    private int ItemError(GameSession s, long guid, bool consume = false)
    {
        var item = Find(s, guid);
        if (item == null || TotemConfig.Get(_data, item.Entry) is not { } row) return ErrorCodes.TotemInvalid;
        if (Value(item, 3) != 1) return ErrorCodes.EquipNotAppraised;
        if (consume && (item.IsLocked || IsReserved(s, item))) return item.IsLocked ? ErrorCodes.ItemLocked : ErrorCodes.CannotDismantleEquipped;
        long rank = JobConfig.Get(_data, s.Progress!.Career)?.JobRank ?? 1;
        // CFG_JobConfig.GetChangeJobRank returns the exported rank directly.
        if (row.JobRank > rank) return ErrorCodes.TotemJob;
        return 0;
    }

    private async Task CommitAsync(GameSession s, DBTotemInfo next, IReadOnlyList<InvItem>? updates = null)
    {
        var copies = s.Items.Select(i => updates?.FirstOrDefault(u => u.Guid == i.Guid) ?? i.Clone()).ToList();
        ApplyMarkers(copies, next, Now);
        var tx = _roles.NewTransaction();
        int itemReceipt = tx.ItemDelta(s.Role!.Id, s.Items, copies);
        tx.RoleBlob(s.Role.Id, "totems", next.ToByteArray());
        tx.WithEconomy(_character.FamilyEconomy(s, "cd13b/totem-state", [], [],
            new
            {
                StateHash = Convert.ToHexString(SHA256.HashData(next.ToByteArray())),
                Markers = copies.Where(i => IsTotem(_data, i.Entry)).Select(i =>
                    new { i.Guid, Active = Value(i, 10001), Slot = Value(i, 10002), Stamp = Value(i, 10003) }).ToArray()
            }));
        await _roles.CommitAsync(tx, "totem/state", receipts =>
        {
            ItemSnapshotWritePlan.ApplyGuids(copies, (long[])receipts[itemReceipt]!);
            s.Items = copies; s.Profile.Totems = next;
        });
        await _character.ItemsChangedAsync(s, stats: true);
        await SyncAsync(s);
    }

    internal async Task RunOwnedAsync(GameSession s, Func<Task> command)
    {
        using var gate = await CharacterService.Lock(s);
        if (s.Profile.TotemRefineEpoch != RefineEpoch) await ReconcileEpochAsync(s);
        await command();
    }

    private async Task ReconcileEpochAsync(GameSession s)
    {
        string epoch = RefineEpoch;
        var copies = s.Items.Select(i => i.Clone()).ToList();
        foreach (var item in copies.Where(i => IsTotem(_data, i.Entry)))
            if (item.Attrs != null) item.Attrs[270] = 0;
        ApplyMarkers(copies, s.Profile.Totems!, Now);
        var tx = _roles.NewTransaction();
        int itemReceipt = tx.ItemDelta(s.Role!.Id, s.Items, copies);
        tx.RoleBlob(s.Role.Id, "totem_refine_epoch", System.Text.Encoding.UTF8.GetBytes(epoch));
        tx.WithEconomy(_character.FamilyEconomy(s, "cd13b/totem-epoch", [], [], new
        {
            Epoch = epoch,
            Refined = copies.Where(i => IsTotem(_data, i.Entry)).Select(i => new { i.Guid, Count = Value(i, 270) }).ToArray()
        }));
        await _roles.CommitAsync(tx, "totem/epoch", receipts =>
        {
            ItemSnapshotWritePlan.ApplyGuids(copies, (long[])receipts[itemReceipt]!);
            s.Items = copies;
            s.Profile.TotemRefineEpoch = epoch;
        });
        await _character.ItemsChangedAsync(s, stats: false);
        await SyncAsync(s);
    }

    private int Gate(GameSession s) => _functions.IsOpen(s, Function) ? 0 : ErrorCodes.FunctionLocked;

    internal async Task SetupAsync(GameSession s, SetUpTotemReq req)
    {
        int error = Gate(s);
        if (error == 0) error = SlotError(s, req.TotemPos);
        if (error == 0 && req.TotemGuid != 0) error = ItemError(s, req.TotemGuid);
        long old = 0;
        if (error == 0)
        {
            var next = s.Profile.Totems!.Clone();
            var plan = next.TotemPlans[next.CurrentPlan];
            old = plan.SetUpTotem.GetValueOrDefault(req.TotemPos);
            foreach (var (slot, guid) in plan.SetUpTotem.ToArray()) if (guid == req.TotemGuid && guid != 0) plan.SetUpTotem[slot] = 0;
            plan.SetUpTotem[req.TotemPos] = req.TotemGuid;
            await CommitAsync(s, next);
        }
        await s.SendGameAsync(Setup, new SetUpTotemResp { Result = error, TotemPos = req.TotemPos, TotemGuid = req.TotemGuid, OldTotemGuid = old });
    }

    private int TargetError(GameSession s, int pos, long guid)
    {
        int error = Gate(s);
        if (error != 0) return error;
        if ((error = ItemError(s, guid)) != 0) return error;
        int actual = s.Profile.Totems!.TotemPlans[s.Profile.Totems.CurrentPlan].SetUpTotem.FirstOrDefault(p => p.Value == guid).Key;
        return pos != actual ? ErrorCodes.TotemMismatch : 0;
    }

    internal async Task RefineAsync(GameSession s, RefineTotemAttrReq req)
    {
        int error = TargetError(s, req.TotemPos, req.TotemGuid);
        var item = Find(s, req.TotemGuid);
        int material = 0, count = 0;
        var pp = Data.Config.PublicParams.Of(_data);
        if (req.AttrId == 0 && pp.TotemRefineAttrItem is { Length: >= 2 } all)
        { material = (int)all[0]; count = (int)all[1]; }
        else
        {
            var specific = (pp.TotemReAttrItem ?? []).FirstOrDefault(r => r.Length >= 3 && r[2] == req.AttrId);
            if (specific != null) { material = (int)specific[0]; count = (int)specific[1]; }
        }
        if (error == 0 && (material == 0 || req.AttrId != 0 && !Enumerable.Range(220, 10).Any(k => Value(item!, k) == req.AttrId))) error = ErrorCodes.TotemAttribute;
        if (error == 0 && Value(item!, 270) >= (pp.TotemRefineNumPerMultiverse ?? 10)) error = ErrorCodes.AttemptsExhausted;
        if (error == 0)
        {
            var next = item!.Clone();
            var effect = ItemConfig.Get(_data, material) is { } mat ? Rows(mat.UseEffect).FirstOrDefault(r => r.Length >= 3 && r[0] == 205) : null;
            if (effect == null) error = ErrorCodes.ItemNoConfig;
            else
            {
                for (int i = 0; i < 10 && Value(next, 220 + i) != 0; i++)
                {
                    if (req.AttrId != 0 && Value(next, 220 + i) != req.AttrId) continue;
                    long v = Value(next, 230 + i), lower = Value(next, 250 + i), upper = Value(next, 260 + i);
                    next.Attrs![230 + i] = Math.Clamp((long)Math.Floor(v * Random.Shared.NextInt64(effect[1], effect[2] + 1) / 10000d), lower, upper);
                }
                next.Attrs![270] = Value(next, 270) + 1;
                error = await PayForUpdate(s, next, [(material, (long)count)]);
            }
        }
        await s.SendGameAsync(Refine, new RefineTotemAttrResp { Result = error, TotemPos = req.TotemPos, TotemGuid = req.TotemGuid, AttrId = req.AttrId });
    }

    private async Task<int> PayForUpdate(GameSession s, InvItem next, IReadOnlyList<(int Entry, long Count)> cost, IReadOnlyDictionary<long, int>? instances = null)
    {
        // Exchange's itemUpdate path stages attributes with item material payment; the target can be deployed.
        var original = s.Items.Single(i => i.Guid == next.Guid);
        var semanticCost = cost.Concat((instances ?? new Dictionary<long, int>()).Select(p =>
            (s.Items.Single(i => i.Guid == p.Key).Entry, (long)p.Value))).ToList();
        if (await _character.ExchangeLockedAsync(s, new ExchangeRequest
        {
            Cost = cost,
            Instances = instances,
            Popup = false,
            Sync = false,
            ItemUpdate = (original, next.Attrs!),
            Persist = tx =>
                tx.WithEconomy(_character.FamilyEconomy(s, "cd13b/totem-item-update", semanticCost, [],
                    new { Target = next.Entry, Guid = next.Guid, Attrs = next.Attrs })),
            AsyncCommit = true,
        }) == null)
            return cost.Count > 0 ? _character.ShortageOf(s, cost) : ErrorCodes.ItemsShort;
        await _character.ItemsChangedAsync(s, stats: true);
        await SyncAsync(s);
        return 0;
    }

    internal async Task LearnAsync(GameSession s, RefineTotemSkillReq req)
    {
        int error = TargetError(s, req.TotemPos, req.TotemGuid);
        var item = Find(s, req.TotemGuid);
        var book = s.Items.FirstOrDefault(i => i.Guid == req.SkillBookGuid && i.Grid == 0 && !i.IsLocked);
        int skill = book != null && ItemConfig.Get(_data, book.Entry) is { } row
            ? (int)(Rows(row.UseEffect).FirstOrDefault(r => r.Length >= 2 && r[0] == 206)?[1] ?? 0) : 0;
        var list = item == null ? [] : Skills(item).ToList();
        long quality = item != null ? ItemConfig.Get(_data, item.Entry)?.Quality ?? 0 : 0;
        int limit = (int)((Data.Config.PublicParams.Of(_data).TotemSkillInitMax ?? []).FirstOrDefault(r => r.Length >= 2 && r[0] == quality)?[1] ?? 0);
        // Localization 10960000087 and StudyWidget's TotemSkillInitMax lookup: blue cannot learn.
        if (error == 0 && limit == 0) error = ErrorCodes.TotemInvalid;
        if (error == 0 && (skill == 0 || TotemSkillConfig.Get(_data, skill) == null)) error = ErrorCodes.ItemMissing;
        if (error == 0 && (list.Contains(skill) || list.Any(id => Superior(skill).Contains(id)))) error = ErrorCodes.TotemSkillExists;
        if (error == 0)
        {
            var next = item!.Clone();
            var born = TotemConfig.Get(_data, item.Entry)!.Value.BornSkill.Select(r => (int)r[0]).ToHashSet();
            var chances = TotemNewGridPerConfig.All(_data).Where(r => r.SkillNum == list.Count).Cast<TotemNewGridPerConfig?>().FirstOrDefault();
            if (chances is { } c) limit = Math.Min(limit, (int)c.SkillMaxNum);
            long chance = chances?.NewGridPer ?? 0;
            int inferior = list.FindIndex(id => Superior(id).Contains(skill));
            if (inferior >= 0 && !born.Contains(list[inferior])) list[inferior] = skill;
            else if (list.Count < limit && Random.Shared.Next(10000) < chance) list.Add(skill);
            else
            {
                var replaceable = list.Select((id, i) => (id, i)).Where(x => !born.Contains(x.id)).ToArray();
                if (replaceable.Length == 0) error = ErrorCodes.TotemSkillExists;
                else list[replaceable[Random.Shared.Next(replaceable.Length)].i] = skill;
            }
            if (error == 0)
            {
                WriteSkills(next.Attrs!, list);
                error = await PayForUpdate(s, next, [], new Dictionary<long, int> { [book!.Guid] = 1 });
            }
        }
        await s.SendGameAsync(Learn, new RefineTotemSkillResp { Result = error, TotemPos = req.TotemPos, TotemGuid = req.TotemGuid, SkillBookGuid = req.SkillBookGuid });
    }

    internal async Task UpgradeAsync(GameSession s, UpgradeTotemSystemReq req)
    {
        int error = Gate(s);
        if (error == 0 && (req.TotemGuids.Count == 0 && req.ConsumeItems.Count == 0 || req.TotemGuids.Distinct().Count() != req.TotemGuids.Count)) error = ErrorCodes.Parameter;
        long exp = 0;
        foreach (var guid in req.TotemGuids)
        {
            if (error != 0) break;
            error = ItemError(s, guid, consume: true);
            if (error == 0)
            {
                long quality = ItemConfig.Get(_data, Find(s, guid)!.Entry)!.Value.Quality;
                exp += (Data.Config.PublicParams.Of(_data).TotemQualityExp ?? []).FirstOrDefault(r => r.Length >= 2 && r[0] == quality)?[1] ?? 0;
            }
        }
        foreach (var (entry, count) in req.ConsumeItems)
        {
            var value = (Data.Config.PublicParams.Of(_data).TotemCurrencyExp ?? []).FirstOrDefault(r => r.Length >= 2 && r[0] == entry);
            if (count <= 0 || value == null) error = ErrorCodes.Parameter;
            else exp += value[1] * count;
        }
        long cap = TotemLvConfig.All(_data).Sum(r => r.Exp);
        var refund = new List<(int Entry, int Count)>();
        long overflow = Math.Max(0, exp - (cap - s.Profile.Totems!.TotemTotalExp));
        // The upgrade panel consumes gainItems; preserve excess EXP in configured denominations (inferred).
        foreach (var denomination in (Data.Config.PublicParams.Of(_data).TotemCurrencyExp ?? []).OrderByDescending(r => r[1]))
        {
            long count = overflow / denomination[1];
            if (count > int.MaxValue) { error = ErrorCodes.Parameter; break; }
            if (count > 0) refund.Add(((int)denomination[0], (int)count));
            overflow %= denomination[1];
        }
        if (error == 0 && s.Profile.Totems.TotemTotalExp >= cap) error = 1401; // ErrorCodeConfig: already at maximum level.
        if (error == 0)
        {
            var next = s.Profile.Totems!.Clone(); next.TotemTotalExp = Math.Min(cap, next.TotemTotalExp + exp);
            var cost = req.ConsumeItems.Select(p => (p.Key, (long)p.Value)).ToList();
            var semanticCost = cost.Concat(req.TotemGuids.Select(g => (Find(s, g)!.Entry, 1L))).ToList();
            if (await _character.ExchangeLockedAsync(s, new ExchangeRequest
            {
                Cost = cost,
                Goods = refund,
                Instances = req.TotemGuids.ToDictionary(g => g, _ => 1),
                Popup = false,
                Persist = tx =>
                {
                    tx.RoleBlob(s.Role!.Id, "totems", next.ToByteArray());
                    tx.WithEconomy(_character.FamilyEconomy(s, "cd13b/totem-upgrade", semanticCost, refund,
                        new
                        {
                            Experience = next.TotemTotalExp,
                            StateHash = Convert.ToHexString(SHA256.HashData(next.ToByteArray()))
                        }));
                },
                Committed = () => s.Profile.Totems = next,
                AsyncCommit = true,
            }) == null) error = _character.ShortageOf(s, cost);
            else { await SyncAsync(s); await _character.RefreshStatsAsync(s); }
        }
        var response = new UpgradeTotemSystemResp { Result = error };
        if (error == 0) foreach (var (entry, count) in refund) response.GainItems[entry] = count;
        await s.SendGameAsync(Upgrade, response);
    }

    internal int PlanSwitchCooldownError(GameSession s) => s.Profile.TotemSwitchUtc != default
        && _clock.GetUtcNow().UtcDateTime - s.Profile.TotemSwitchUtc < TimeSpan.FromSeconds(Data.Config.PublicParams.Of(_data).SchemeCD ?? 3) ? ErrorCodes.GenreCooldown : 0;

    internal async Task SwitchAsync(GameSession s, TotemSwitchPlanReq req)
    {
        int error = Gate(s);
        if (error == 0) error = ValidatePlan(s, req.TargetIndex);
        if (error == 0) error = PlanSwitchCooldownError(s);
        if (error == 0)
        {
            var next = s.Profile.Totems!.Clone(); next.CurrentPlan = req.TargetIndex;
            await CommitAsync(s, next); s.Profile.TotemSwitchUtc = _clock.GetUtcNow().UtcDateTime;
        }
        await s.SendGameAsync(SwitchPlan, new TotemSwitchPlanResp { Result = error, CurrentPlan = s.Profile.Totems!.CurrentPlan });
    }

    internal async Task RenameAsync(GameSession s, TotemChangeTotemNameReq req)
    {
        int error = Gate(s);
        if (error == 0 && !s.Profile.Totems!.TotemPlans.ContainsKey(req.TargetIndex)) error = ErrorCodes.TotemPlan;
        if (error == 0 && (string.IsNullOrWhiteSpace(req.Name)
            || req.Name.EnumerateRunes().Count() > (Data.Config.PublicParams.Of(_data).SchemeNameNumMax ?? 8)
            || req.Name.Any(char.IsControl))) error = ErrorCodes.NameLengthInvalid;
        if (error == 0) { var next = s.Profile.Totems!.Clone(); next.TotemPlans[req.TargetIndex].PlanName = req.Name; await CommitAsync(s, next); }
        await s.SendGameAsync(Rename, new TotemChangeTotemNameResp { Result = error });
    }

    internal async Task SwapAsync(GameSession s, TotemSwapReq req)
    {
        int error = Gate(s);
        var next = s.Profile.Totems!.Clone(); var p = next.TotemPlans[next.CurrentPlan];
        int from = p.SetUpTotem.FirstOrDefault(x => x.Value == req.SwapFromGuid && x.Value != 0).Key;
        int to = p.SetUpTotem.FirstOrDefault(x => x.Value == req.SwapToGuid && x.Value != 0).Key;
        if (error == 0 && (from == 0 || req.SwapFromGuid == req.SwapToGuid)) error = ErrorCodes.TotemSlotEmpty;
        if (error == 0) error = ItemError(s, req.SwapToGuid);
        if (error == 0)
        {
            p.SetUpTotem[from] = req.SwapToGuid;
            if (to != 0) p.SetUpTotem[to] = req.SwapFromGuid;
            await CommitAsync(s, next);
        }
        await s.SendGameAsync(Swap, new TotemSwapResp { Result = error });
    }

    internal async Task AppraiseAsync(GameSession s, TotemAppraiseReq req)
    {
        int error = Gate(s);
        var updates = new List<InvItem>();
        if (error == 0 && (req.ItemGuids.Count == 0 || req.ItemGuids.Distinct().Count() != req.ItemGuids.Count)) error = ErrorCodes.Parameter;
        foreach (var guid in req.ItemGuids)
        {
            if (error != 0) break;
            var item = Find(s, guid);
            if (item == null || TotemConfig.Get(_data, item.Entry) is not { } row) { error = ErrorCodes.TotemInvalid; break; }
            if (Value(item, 3) == 1 || row.IfAppraise != 1) { error = ErrorCodes.AppraiseParameter; break; }
            var next = item.Clone(); next.Attrs = Roll(row, appraised: true); updates.Add(next);
        }
        var resp = new TotemAppraiseResp { Result = error };
        if (error == 0)
        {
            await CommitAsync(s, s.Profile.Totems!.Clone(), updates);
            foreach (var item in updates) resp.AppraiseResult.Add(_character.ItemInfoOf(item));
        }
        await s.SendGameAsync(Appraise, resp);
    }

    internal async Task CombineAsync(GameSession s, CombineTotemReq req)
    {
        int error = Gate(s);
        var left = Find(s, req.LeftTotemGuid); var right = Find(s, req.RightTotemGuid);
        if (error == 0) error = ItemError(s, req.LeftTotemGuid, true);
        if (error == 0) error = ItemError(s, req.RightTotemGuid, true);
        if (error == 0 && req.LeftTotemGuid == req.RightTotemGuid) error = ErrorCodes.TotemCombine;
        if (error == 0 && (TotemConfig.Get(_data, left!.Entry)!.Value.IfCompose != 0
            || TotemConfig.Get(_data, right!.Entry)!.Value.IfCompose != 0)) error = ErrorCodes.TotemCombine;
        long quality = left == null ? 0 : ItemConfig.Get(_data, left.Entry)!.Value.Quality;
        if (error == 0 && (quality != ItemConfig.Get(_data, right!.Entry)!.Value.Quality
            || TotemConfig.Get(_data, left!.Entry)!.Value.JobRank != TotemConfig.Get(_data, right.Entry)!.Value.JobRank)) error = ErrorCodes.TotemMismatch;
        long newGuid = 0;
        if (error == 0)
        {
            if (left == null || right == null) throw new InvalidOperationException("Validated totem inputs disappeared.");
            var next = left!.Clone(); next.Guid = 0; next.IsLocked = false; next.Attrs = new(left.Attrs!);
            // Permanent bind dominates temporary bind; temporary binds retain the later expiry (inferred).
            next.BindType = left.BindType == 1 || right!.BindType == 1 ? 1 : Math.Max(left.BindType, right.BindType);
            next.BindExpire = next.BindType == 2 ? Math.Max(left.BindExpire, right.BindExpire) : 0;
            var pp = Data.Config.PublicParams.Of(_data);
            var limits = pp.TotemAttrLimits ?? [];
            var spread = pp.TotemComposeAttrRange;
            double spreadLow = spread is { Length: >= 2 } ? spread[0] : 0;
            double spreadHigh = spread is { Length: >= 2 } ? spread[1] : 0;
            for (int i = 0; i < 10 && Value(left, 220 + i) != 0; i++)
            {
                long attr = Value(left, 220 + i), a = Value(left, 230 + i);
                int ri = Enumerable.Range(0, 10).FirstOrDefault(n => Value(right, 220 + n) == attr, -1);
                long center = ri < 0 ? a : (a + Value(right, 230 + ri)) / 2;
                var cap = limits.FirstOrDefault(r => r[0] == attr);
                long low = Math.Max(cap?[1] ?? 0, (long)Math.Floor(center * (1 - spreadLow / 10000)));
                long high = Math.Min(cap?[2] ?? long.MaxValue, (long)Math.Floor(center * (1 + spreadHigh / 10000)));
                next.Attrs[230 + i] = Random.Shared.NextInt64(low, Math.Max(low, high) + 1);
            }
            var pool = Skills(left).Concat(Skills(right)).Distinct().ToList();
            var cfg = TotemConfig.Get(_data, left.Entry)!.Value;
            var countRows = TotemSkillNumRandom.All(_data)
                .Where(r => r.JobRank == cfg.JobRank && r.Quality == quality && r.TotalSkills == pool.Count).ToArray();
            int count = countRows.Length == 0 ? pool.Count : (int)Weighted(countRows).SkillNum;
            var born = cfg.BornSkill.Select(r => (int)r[0]).ToList();
            var chosen = new List<int>(born);
            foreach (int skill in pool.OrderBy(_ => Random.Shared.Next()).Where(x => !chosen.Contains(x))) { if (chosen.Count >= count) break; chosen.Add(skill); }
            WriteSkills(next.Attrs, chosen.Take(10)); next.Attrs[270] = Math.Max(Value(left, 270), Value(right, 270));
            // (inferred) Left supplies the output template; both GUIDs and output commit together. No rerolled grant hook.
            var copies = s.Items.Where(i => i.Guid != left.Guid && i.Guid != right.Guid)
                .Select(i => i.Clone()).Append(next).ToList();
            var tx = _roles.NewTransaction();
            int itemReceipt = tx.ItemDelta(s.Role!.Id, s.Items, copies);
            tx.WithEconomy(_character.FamilyEconomy(s, "cd13b/totem-combine",
                [(left.Entry, 1L), (right.Entry, 1L)], [(next.Entry, 1)],
                new
                {
                    Left = left.Entry, Right = right.Entry, Output = next.Entry,
                    next.BindType, next.BindExpire, next.Attrs
                }));
            await _roles.CommitAsync(tx, "totem/combine", receipts =>
            {
                ItemSnapshotWritePlan.ApplyGuids(copies, (long[])receipts[itemReceipt]!);
                s.Items = copies;
                newGuid = next.Guid;
            });
            await _character.ItemsChangedAsync(s, stats: true); await SyncAsync(s);
            foreach (var handler in Combined.Handlers) handler(s, next.Entry);
        }
        await s.SendGameAsync(Combine, new CombineTotemResp { Result = error, NewTotemGuid = newGuid });
    }

    public Dictionary<int, long>? CreateAttributes(int entry) => TotemConfig.Get(_data, entry) is { } row ? Roll(row, row.IfAppraise == 0) : null;

    private Dictionary<int, long> Roll(TotemConfig row, bool appraised)
    {
        var result = new Dictionary<int, long> { [3] = appraised ? 1 : 0, [270] = 0 };
        int i = 0;
        foreach (var r in row.BasicAttribute.Where(r => r.Length >= 3).Take(10))
        {
            var limit = (Data.Config.PublicParams.Of(_data).TotemAttrLimits ?? []).FirstOrDefault(x => x[0] == r[0]);
            result[220 + i] = r[0]; result[230 + i] = Random.Shared.NextInt64(r[1], r[2] + 1);
            result[250 + i] = limit?[1] ?? r[1]; result[260 + i] = limit?[2] ?? r[2]; i++;
        }
        if (!appraised) return result;
        var skills = row.BornSkill.Where(r => r.Length >= 2 && Random.Shared.Next(10000) < r[1]).Select(r => (int)r[0]).ToList();
        var countRows = row.SkillNumInit;
        int count = (int)WeightedPair(countRows);
        var pool = row.SkillGroup.Where(r => r.Length >= 2).ToList();
        while (count-- > 0 && pool.Count > 0)
        {
            int selected = (int)WeightedPair([.. pool]);
            if (!skills.Contains(selected)) skills.Add(selected);
            pool.RemoveAll(r => r[0] == selected);
        }
        WriteSkills(result, skills.Take(10)); return result;
    }

    private static long WeightedPair(long[][] rows)
    {
        long weight = rows.Where(r => r.Length >= 2).Sum(r => Math.Max(0, r[1]));
        if (weight == 0) return 0;
        long roll = Random.Shared.NextInt64(weight);
        foreach (var row in rows) if (row.Length >= 2 && (roll -= Math.Max(0, row[1])) < 0) return row[0];
        return 0;
    }
    private static TotemSkillNumRandom Weighted(TotemSkillNumRandom[] rows)
    {
        long roll = Random.Shared.NextInt64(rows.Sum(r => r.Weight));
        foreach (var row in rows) if ((roll -= row.Weight) < 0) return row;
        return rows[0];
    }
    internal static IEnumerable<int> Skills(InvItem item) => Enumerable.Range(240, 10).Select(k => (int)Value(item, k)).TakeWhile(x => x > 0);
    private static void WriteSkills(Dictionary<int, long> attrs, IEnumerable<int> skills)
    { for (int n = 240; n < 250; n++) attrs.Remove(n); int key = 240; foreach (int id in skills) attrs[key++] = id; }
    private HashSet<int> Superior(int skill)
    {
        var result = new HashSet<int>();
        while (TotemSkillConfig.Get(_data, skill) is { SuperiorSkillId: > 0 and var id } && result.Add((int)id)) skill = (int)id;
        return result;
    }
    // TotemLvConfig sorted by level once per data set: every stat build ran the table through OrderBy and a scan.
    private sealed record LevelTable(TotemLvConfig[] Sorted, Dictionary<long, TotemLvConfig> ByLevel);
    private LevelTable Levels => _data.Derived("TotemLevels", static data =>
    {
        var byLevel = new Dictionary<long, TotemLvConfig>();
        foreach (var row in TotemLvConfig.All(data)) byLevel.TryAdd(row.Lv, row); // the first row of a level, as FirstOrDefault read it
        return new LevelTable([.. TotemLvConfig.All(data).OrderBy(r => r.Lv)], byLevel);
    });
    public int Level(long exp)
    {
        int level = 0; long total = 0;
        foreach (var row in Levels.Sorted)
        { total += row.Exp; if (total > exp) break; level = (int)row.Lv; }
        return level;
    }
    public IEnumerable<(long Id, double Value)> Attributes(GameSession s)
    {
        if (s.Profile.Totems?.TotemPlans.TryGetValue(s.Profile.Totems.CurrentPlan, out var plan) != true) yield break;
        int level = Level(s.Profile.Totems.TotemTotalExp);
        double multiplier = 1 + (Levels.ByLevel.TryGetValue(level, out var l) ? l.AttributeEnhance / 10000d : 0);
        var equipped = plan.SetUpTotem.Values.Where(x => x != 0).Select(id => Find(s, id)).OfType<InvItem>().ToArray();
        var allSkills = equipped.SelectMany(Skills).ToHashSet(); var used = new HashSet<int>();
        foreach (var item in equipped)
        {
            for (int i = 0; i < 10 && Value(item, 220 + i) != 0; i++) yield return (Value(item, 220 + i), Value(item, 230 + i) * multiplier);
            foreach (int skill in Skills(item))
            {
                if (TotemSkillConfig.Get(_data, skill) is not { } row || Superior(skill).Overlaps(allSkills)) continue;
                if (row.IsCoexist == 0 && !used.Add(skill)) continue;
                foreach (var attr in _effects.Attributes(s, item, skill)) yield return attr;
            }
        }
    }

    /// <summary>The sum of the deployed totems' LC_TotemHelper.GetTotemScore, each rounded up on its own (:1198-1248).</summary>
    private long Power(GameSession s, TotemPlan plan)
    {
        long total = 0;
        foreach (var id in plan.SetUpTotem.Values.Where(g => g != 0))
        {
            var item = Find(s, id); if (item == null) continue;
            double power = 0;
            for (int n = 0; n < 10 && Value(item, 220 + n) != 0; n++)
                if (AttributeConfig.Get(_data, Value(item, 220 + n)) is { } attr) power += Value(item, 230 + n) * attr.Power;
            foreach (var skill in Skills(item)) if (TotemSkillConfig.Get(_data, skill) is { } row) power += row.Power;
            total += (long)Math.Ceiling(power);
        }
        return total;
    }
}
