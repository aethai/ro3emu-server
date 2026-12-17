using System.Text.Json;
using System.Security.Cryptography;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// MG_Mount / 5012. Ownership, selected slots and the visible rider are distinct.
/// LC_MountServer omits tp on 32743; zero therefore selects the system slot, not an invalid enum.
/// Mount attributes use the normal StatCalculator pipeline, including per_speed 1131.
/// </summary>
public sealed partial class MountService : IShardTicker
{
    public const uint Sync = 5012, SetConfig = 32743, ScoreAward = 32744, Ride = 32745, Unlock = 32747;
    public const uint EtchantRefresh = 32748, EtchantSave = 32749, EtchantPlan = 32750;
    public const int Function = 27; // FunctionConfig: Mount
    private readonly GameData _data;
    private readonly CharacterService _character;
    private readonly RoleStore _roles;
    private readonly FunctionService _functions;
    private readonly World _world;
    private readonly GameLoop _loop;
    private readonly SessionRegistry _sessions;
    private readonly Deadlines _deadlines;
    private readonly TimeProvider _clock;
    private readonly WardrobeService _wardrobe;
    private const string ExpiryKey = "mount-expiry";
    private const int SystemSlot = 1, BattleSlot = 2;
    private readonly ServerOptions _options;
    private const int FastUseAuto = 3; // enum_FastUseType.AutoUse (Lua_GameDefine.lua)

    /// <summary>
    /// How long a cast waits after its rider got off (inferred): the client has no duration for the dismount, which is a
    /// Unity animation and the RideMountFxPath effect (LC_MountComponent.GetDown), not a config row.
    /// </summary>
    public const int DismountMs = 500;

    /// <summary>5012 plus durable claim/preview/quest state not carried by that dataset (inferred storage layout).</summary>
    public sealed class SavedState
    {
        public byte[] Info { get; set; } = [];
        public HashSet<long> Claimed { get; set; } = [];
        public Dictionary<string, int> Previews { get; set; } = [];
        public int QuestMount { get; set; }
    }

    public MountService(GameData data, CharacterService character, RoleStore roles, FunctionService functions,
        World world, GameLoop loop, SessionRegistry sessions, SceneService scenes, Deadlines deadlines, TimeProvider clock,
        WardrobeService wardrobe, CombatService combat, Microsoft.Extensions.Options.IOptions<ServerOptions> options)
    {
        this._wardrobe = wardrobe;
        combat.BeforeCast.Subscribe(DismountForCastAsync);
        this._options = options.Value;
        combat.PlayerRevived.Subscribe(RemountAfterReviveAsync);
        combat.GrantedSkill.Subscribe((s, id) => FlySkills(data, s) is { } fly && id == (s.WorldState.Flying ? fly.Down : fly.Up));
        this._data = data; this._character = character; this._roles = roles; this._functions = functions;
        this._world = world; this._loop = loop; this._sessions = sessions; this._deadlines = deadlines; this._clock = clock;
        character.ExtraAttributes.Subscribe(Attributes);
        character.SpecialItemUse.Subscribe(TryUseItemAsync);
        character.ItemsAwarded.Subscribe((s, items) => { if (items.Any(i => IsAutoUsedVoucher(i.Entry))) UseHeldVouchers(s); });
        wardrobe.MountGrant = PlanShopGrant;
        character.JobChanged.Subscribe(ReconcileAsync);
        scenes.BeforeSelf.Subscribe(ReconcileAsync);
        scenes.Loaded.Subscribe(RemountOnArrivalAsync);
    }

    public void Load(GameSession s)
    {
        s.Profile.MountState = _roles.LoadMounts(s.Role!.Id) is { } bytes ? JsonSerializer.Deserialize<SavedState>(bytes) ?? new() : new();
        s.Mounts = s.Profile.MountState.Info.Length > 0 ? DBMountsInfo.Parser.ParseFrom(s.Profile.MountState.Info) : new();
        Normalize(s);
        AdoptBoughtLooks(s);
        Save(s);
        ArmExpiry(s);
    }

    /// <summary>
    /// Repair for a role that bought a Fashion-shop mount look before the purchase granted the mount: a permanently lit,
    /// listed type-6 look whose system mount is not owned permanently gets it, as PlanShopGrant does now. No other
    /// path lights a mount look without its mount (WardrobeService.Mounts.cs), so this only completes those purchases.
    /// </summary>
    private void AdoptBoughtLooks(GameSession s)
    {
        if (_roles.LoadWardrobe(s.Role!.Id) is not { Length: > 0 } saved) return;
        foreach (var lit in DBWardRobeInfo.Parser.ParseFrom(saved).AllLightUpAppearances.Values)
        {
            int id = lit.OverdueTimeMs == 0 ? _wardrobe.SystemMount(lit.AppearanceId) : 0;
            if (id != 0 && Config(id) != null) Grant(s.Mounts!, id);
        }
    }

    /// <summary>Permanent ownership as TryUseItemAsync builds it; false when the mount is already owned permanently.</summary>
    private bool Grant(DBMountsInfo info, int id)
    {
        if (info.Mounts.TryGetValue(id, out var owned) && owned.OverdueTimeMs == 0) return false;
        var mount = owned?.Clone() ?? new DBMount { MountId = id, UniqueId = id, Type = Slot(id) };
        mount.OverdueTimeMs = 0;
        InitializeEtchants(mount);
        info.Mounts[id] = mount;
        return true;
    }

    /// <summary>
    /// WardrobeService.BuyFromShopLockedAsync (caller holds StateLock): a bought type-6 look also owns its system mount,
    /// permanently, in the shop's own transaction. A held timed entry becomes permanent and keeps its etchants.
    /// </summary>
    private (int Error, WardrobeService.LinkedMountGrant? Grant) PlanShopGrant(GameSession s, IReadOnlyList<int> ids)
    {
        if (s.Mounts == null) return (ErrorCodes.FeatureUnavailable, null);
        if (ids.Any(id => Config(id) == null)) return (ErrorCodes.MountConfig, null);
        var next = s.Mounts.Clone();
        var granted = new List<int>();
        foreach (int id in ids.Distinct())
            if (Grant(next, id)) granted.Add(id);
        if (granted.Count == 0) return (0, null);
        byte[] saved = Encode(s, next);
        return (0, new WardrobeService.LinkedMountGrant(granted, Convert.ToHexString(SHA256.HashData(saved)),
            tx => tx.RoleBlob(s.Role!.Id, "mounts", saved),
            () => { s.Mounts = next; ArmExpiry(s); },
            () => PublishOwnedAsync(s)));
    }

    public Task LoginAsync(GameSession s) => CharacterService.SyncAsync(s, Sync, s.Mounts!.Clone());

    private byte[] Encode(GameSession s, DBMountsInfo? info = null, SavedState? state = null)
    {
        state ??= s.Profile.MountState;
        // A copy prevents a failed payment from publishing a paid preview or ownership change.
        return JsonSerializer.SerializeToUtf8Bytes(new SavedState
        {
            Info = (info ?? s.Mounts!).ToByteArray(),
            Claimed = state.Claimed, Previews = state.Previews, QuestMount = state.QuestMount
        });
    }

    private void Save(GameSession s) => _roles.SaveMounts(s.Role!.Id, Encode(s));

    /// <summary>The "mounts" blob for <paramref name="next"/>: a Special Class Item lease selects the battle slot 2.</summary>
    internal byte[] EncodeBlob(GameSession s, DBMountsInfo next) => Encode(s, next);

    /// <summary>Publishes a committed 5012 change: the dataset, stats and the rider to self and viewers.</summary>
    internal Task PublishAsync(GameSession s) => ChangedAsync(s);

    /// <summary>After a committed 5012 change, the rider's stats sent (RidingEffects: the ridden mount's buffs).</summary>
    internal AsyncHook<GameSession> RideChanged { get; } = new("MountService.RideChanged");

    /// <summary>The ridden mount's _kBindBuff rows (CartRemouldTable or MountsConfig), and its CartRemouldTable
    /// _iSubType (2 Peco Peco, 4 wolf, 5 Madogear, 6 dragon, 7 gryphon; 0 for any other mount or none).</summary>
    internal (long[] BindBuffs, long SubType) Ridden(GameSession s)
    {
        long id = Rider(s);
        if (CartRemouldTable.Get(_data, id) is { } battle) return (battle.BindBuff, battle.SubType);
        return (MountsConfig.Get(_data, id) is { } mount ? mount.BindBuff : [], 0);
    }

    /// <summary>WorldCoreService's landing of a flying rider, before a ride the server ends by itself (an expiry).</summary>
    internal Func<GameSession, Task>? LandFlyingRider { get; set; }

    public static long Rider(GameSession s) => s.Profile.MountState.QuestMount != 0 ? s.Profile.MountState.QuestMount
        : s.Mounts?.MountIds.OrderBy(p => p.Key).FirstOrDefault(p => p.Value.IsRiding).Value?.MountId ?? 0;

    /// <summary>
    /// The flying mount ridden in the System slot (1): its MountsConfig._kFlySwitchSkills [take-off, landing].
    /// LC_MountComponent.Ride marks the rider m_bRideFlyMount and aims these two skills on the HUD's skill wheel
    /// (SkillWheelMount1 slot, JoyStickSkillNormalMixin). A quest ride has no System-slot entry, so it never flies.
    /// </summary>
    public static (int Up, int Down)? FlySkills(GameData data, GameSession s)
    {
        if (s.Profile.MountState.QuestMount != 0 || s.Mounts == null || !s.Mounts.MountIds.TryGetValue(SystemSlot, out var system)
            || !system.IsRiding || MountsConfig.Get(data, system.MountId) is not { } mount) return null;
        var skills = mount.FlySwitchSkills;
        return skills is [> 0 and var up, > 0 and var down, ..] ? ((int)up, (int)down) : null;
    }

    private IEnumerable<(long Id, double Value)> Attributes(GameSession s) =>
        Config((int)Rider(s)) is { } row ? GameData.Pairs(row, "_kAttr") : [];

    private JsonElement? Config(long id) => _data.Row("MountsConfig", id) ?? _data.Row("CartRemouldTable", id);
    private int Slot(long id) => _data.Row("MountsConfig", id) != null ? 1 : _data.Row("CartRemouldTable", id) != null ? 2 : 0;
    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private void ArmExpiry(GameSession s)
    {
        long next = s.Mounts?.Mounts.Values.Where(m => m.OverdueTimeMs > 0)
            .Select(m => m.OverdueTimeMs).DefaultIfEmpty().Min() ?? 0;
        if (next == 0) _deadlines.Cancel(s, ExpiryKey);
        else _deadlines.Set(s, ExpiryKey, DateTimeOffset.FromUnixTimeMilliseconds(next),
            (session, due, lease, ct) => ExpireAsync(session, lease));
    }

    private async Task ExpireAsync(GameSession session, DeadlineLease lease)
    {
        try { await ReconcileCoreAsync(session, lease); }
        catch
        {
            // The old polling path retried after a failed DB reconcile. Only the still-current
            // deadline may re-arm; detached or superseded work must not resurrect itself.
            if (_deadlines.IsCurrent(session, lease))
                _deadlines.Set(session, ExpiryKey, _clock.GetUtcNow().AddSeconds(1),
                    (current, due, next, ct) => ExpireAsync(current, next));
            throw;
        }
    }

    private int OwnedError(GameSession s, long id)
    {
        if (Config(id) is not { } row) return ErrorCodes.MountConfig;
        // A leased Special Class Item mount (5002 mountsSlot) is entitled by its lease: CartRemouldTable._kProfessionID,
        // level and skill, checked by CareerSpecialService. The client never reads _kJob (Grand Peco lists the Knight line).
        if (CareerSpecialService.IsLeasedMount(s, id)) return 0;
        if (s.Mounts == null || !s.Mounts.Mounts.TryGetValue(id, out var mount)) return ErrorCodes.MountNotOwned;
        if (mount.OverdueTimeMs > 0 && mount.OverdueTimeMs <= Now) return ErrorCodes.MountExpired;
        if (row.TryGetProperty("_kJob", out var jobs) && jobs.ValueKind == JsonValueKind.Array && jobs.GetArrayLength() > 0
            && !jobs.EnumerateArray().Any(v => GameData.Number(v) is 0 || GameData.Number(v) == s.Progress!.Career)) return ErrorCodes.MountJob;
        return 0;
    }

    /// <summary>MapConfigBase.CanRideBattle/System/FlyMount reads _kRiderForbidden[1/2/3].</summary>
    private int RidingError(GameSession s, long id, int slot)
    {
        if (s.Dead) return ErrorCodes.MountStateInvalid;
        if (s.SceneLoading) return ErrorCodes.SwitchingScenes;
        if (slot == 1 && (s.StatusBits & (1L << 15)) != 0) return ErrorCodes.MountCombat;
        if (_data.Row("MapConfig", s.SceneEntry) is { } map && map.TryGetProperty("_kRiderForbidden", out var flags)
            && flags.ValueKind == JsonValueKind.Array)
        {
            int index = slot == 2 ? 0 : 1;
            if (flags.GetArrayLength() > index && GameData.Number(flags[index]) != 0) return ErrorCodes.MountArea;
        }
        return 0;
    }

    public async Task SetAsync(GameSession s, PlayerMountsSetCfgReq req)
    {
        using var gate = await CharacterService.Lock(s);
        int slot = (int)req.Tp == 0 ? 1 : (int)req.Tp;
        int error = !_functions.IsOpen(s, Function) ? ErrorCodes.FunctionLocked : slot is < 1 or > 2 ? ErrorCodes.Parameter
            : s.WorldState.Flying ? ErrorCodes.MountFlying
            : req.MountId != 0 && Slot(req.MountId) != slot ? ErrorCodes.MountConfig
            : req.MountId != 0 ? OwnedError(s, req.MountId) : 0;
        bool riding = s.Mounts!.MountIds.TryGetValue(slot, out var old) && old.IsRiding;
        if (error == 0 && riding && req.MountId != 0) error = RidingError(s, req.MountId, slot);
        if (error == 0)
        {
            var next = s.Mounts.Clone();
            next.MountIds[slot] = new MountInfo { MountId = req.MountId, IsRiding = riding && req.MountId != 0 };
            var state = CopyState(s); state.QuestMount = 0;
            await CommitAsync(s, next, state);
        }
        await s.SendGameAsync(SetConfig, new PlayerMountsSetCfgResp { Result = error, ChangeTp = slot, MountId = req.MountId });
    }

    public async Task RideAsync(GameSession s, PlayerRiderMountReq req)
    {
        using var gate = await CharacterService.Lock(s);
        int tp = (int)req.Tp, slot = tp < 2 ? 1 : 2;
        bool on = tp is 1 or 3;
        var selected = s.Mounts!.MountIds.GetValueOrDefault(slot);
        int error = tp is < 0 or > 3 ? ErrorCodes.Parameter : s.WorldState.Flying ? ErrorCodes.MountFlying
            : on && !_functions.IsOpen(s, Function) ? ErrorCodes.FunctionLocked
            : on ? OwnedError(s, selected?.MountId ?? 0) : 0;
        if (error == 0 && on) error = RidingError(s, selected!.MountId, slot);
        if (error == 0)
        {
            var next = s.Mounts.Clone(); var state = CopyState(s); state.QuestMount = 0;
            // Both rides can be on at once: the client shows the system mount over the battle mount
            // (LC_MountHelper.GetRidingMountId), and its battle mount button takes a rider on both off the system mount,
            // back onto the battle mount (UI_Sys_Main_MountJobWidgetCtrl._onClickMount). So getting on the system mount
            // (auto-pathing does it by itself, LC_Actor_ControlMove._tryRideSystemMount) keeps the battle ride, and the
            // dismount before a cast lands the rider on it again; getting on the battle mount ends a system ride (inferred).
            foreach (var (key, value) in next.MountIds)
                if (key == slot) value.IsRiding = on;
                else if (on && slot == 2) value.IsRiding = false;
            await CommitAsync(s, next, state);
        }
        await s.SendGameAsync(Ride, new PlayerRiderMountResp { Result = error, Tp = tp });
    }

    /// <summary>
    /// CombatService.BeforeCast: a rider casts or attacks, so it gets off a system mount first, without refusing the cast.
    /// The client never sends the dismount itself (only an interaction skill does, UI_Sys_MainRoleSkillWidgetCtrl.lua:481-488)
    /// and holds a skill while its unit rides a system mount until the ride ends (LC_State_Unit_Skill.lua:51-71), so the
    /// ride ends here, before the cast's timeline and hit. A battle mount is ridden into the fight, a flying rider keeps
    /// its mount (inferred), and so does either flight switch (<see cref="FlySkills"/>, WorldCoreService.
    /// MountFlightSwitchAsync). The caller holds the character lock.
    /// </summary>
    /// <returns>The milliseconds the cast waits for the dismount to play, zero when nobody got off.</returns>
    internal bool DismountsForCast(GameSession s, int skillId)
    {
        long id = s.Mounts == null ? 0 : Rider(s);
        return id != 0 && Slot(id) == SystemSlot && !s.WorldState.Flying
            && !(FlySkills(_data, s) is { } fly && (skillId == fly.Up || skillId == fly.Down));
    }

    private async Task<int> DismountForCastAsync(GameSession s, int skillId)
    {
        if (!DismountsForCast(s, skillId)) return 0;
        var next = s.Mounts!.Clone();
        if (next.MountIds.TryGetValue(SystemSlot, out var choice)) choice.IsRiding = false;
        var state = CopyState(s); state.QuestMount = 0;
        // The cast holds the character gate without the field barrier (stage C3): the dismount writes the bag state, so the
        // role's field kills are written first.
        await FieldGainsService.FlushNowAsync(s);
        await CommitAsync(s, next, state);
        return DismountMs;
    }

    /// <summary>Gets a grounded rider off every mount (boarding a vehicle). False when nobody rode.</summary>
    internal async Task<bool> DismountAsync(GameSession s)
    {
        using var gate = await CharacterService.Lock(s);
        if (s.Mounts == null || Rider(s) == 0 || s.WorldState.Flying) return false;
        var next = s.Mounts.Clone();
        foreach (var choice in next.MountIds.Values) choice.IsRiding = false;
        var state = CopyState(s); state.QuestMount = 0;
        await FieldGainsService.FlushNowAsync(s); // as DismountForCastAsync: the write carries the bag state
        await CommitAsync(s, next, state);
        return true;
    }

    private SavedState CopyState(GameSession s) => JsonSerializer.Deserialize<SavedState>(Encode(s))!;

    /// <param name="look">The linked wardrobe change (WardrobeService.Mounts.cs) committed in the same transaction.</param>
    private async Task CommitAsync(GameSession s, DBMountsInfo next, SavedState? state = null, DBWardRobeInfo? look = null)
    {
        state ??= s.Profile.MountState;
        var before = s.Profile.Wardrobe;
        var tx = _roles.NewTransaction();
        tx.ItemDelta(s.Role!.Id, s.Items, s.Items);
        tx.RoleBlob(s.Role.Id, "mounts", Encode(s, next, state));
        if (look != null) tx.RoleBlob(s.Role.Id, "wardrobe", look.ToByteArray());
        tx.WithEconomy(_character.FamilyEconomy(s, "cd13b/mount-state", [], [],
            new { StateHash = Convert.ToHexString(SHA256.HashData(Encode(s, next, state))) }));
        await _roles.CommitAsync(tx, "mount/state", _ =>
        {
            s.Mounts = next; s.Profile.MountState = state;
            if (look != null) _wardrobe.AdoptCommitted(s, look);
        });
        await ChangedAsync(s);
        if (look != null) await _wardrobe.PublishCommittedAsync(s, before!);
    }

    /// <summary>After a committed 5012 change (ownership, riding): BuffService adds or drops mount energy meters.</summary>
    public AsyncHook<GameSession> Changed { get; } = new("MountService.Changed");

    /// <summary>5012 after a committed change, then the <see cref="Changed"/> listeners.</summary>
    private async Task PublishOwnedAsync(GameSession s)
    {
        await LoginAsync(s);
        foreach (var handler in Changed.Handlers) await handler(s);
    }

    private async Task ChangedAsync(GameSession s)
    {
        ArmExpiry(s);
        await PublishOwnedAsync(s);
        await _character.RefreshStatsAsync(s);
        foreach (var handler in RideChanged.Handlers) await handler(s);
        var entity = RoleSessionService.PlayerEntity(s);
        entity.NotifyType = EntityBase.Types.NotifyType.Rider;
        await s.SendGameAsync(CharacterService.EntityBaseChange, entity);
        if (!s.Owners!.AllowsPresentation(s)) return;
        foreach (var viewer in _world.Viewers(s))
        {
            if (!s.Owners!.AllowsPresentation(s)) break;
            await viewer.SendGameAsync(CharacterService.EntityBaseChange, entity);
        }
    }

    /// <summary>
    /// <see cref="ServerOptions.RemountBattleMountOnRevive"/> (operator feature, not original): a battle mount rider who
    /// dies gets back on it when revived. <see cref="Tick"/> takes a dead rider off (<see cref="RidingError"/>), so the
    /// client draws the revived unit on foot and a battle-mount class had to call its mount again after every death.
    /// <see cref="Normalize"/> marks a battle ride ended by death; the revive (or, for a revive back in town, the arrival
    /// on the map) puts the rider back on it through the same commit as the HUD button, when it may still ride.
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameSession, object> _fellOff = []; // the role

    private Task RemountAfterReviveAsync(GameSession s)
    {
        if (_options.RemountBattleMountOnRevive && !s.SceneLoading && FellOff(s))
            _loop.PostOwned(s, () => RemountCoreAsync(s));
        return Task.CompletedTask;
    }

    private Task RemountOnArrivalAsync(GameSession s)
    {
        if (_options.RemountBattleMountOnRevive && !s.Dead && FellOff(s)) _loop.PostOwned(s, () => RemountCoreAsync(s));
        return Task.CompletedTask;
    }

    /// <summary>A battle ride this session's current role lost to its death (a role switch since then does not count).</summary>
    private bool FellOff(GameSession s) => _fellOff.TryGetValue(s, out var role) && ReferenceEquals(role, s.Role);

    private async Task RemountCoreAsync(GameSession s)
    {
        if (s.Mounts == null || s.Dead || s.SceneLoading) return;
        using var gate = await CharacterService.Lock(s);
        if (s.Mounts == null || s.Dead || s.SceneLoading || !FellOff(s)) return;
        _fellOff.Remove(s);
        if (!s.Mounts.MountIds.TryGetValue(BattleSlot, out var ride) || ride.IsRiding || ride.MountId == 0
            || s.WorldState.Flying || !_functions.IsOpen(s, Function) || OwnedError(s, ride.MountId) != 0
            || RidingError(s, ride.MountId, BattleSlot) != 0) return;
        var next = s.Mounts.Clone(); var state = CopyState(s); state.QuestMount = 0;
        foreach (var (key, value) in next.MountIds) value.IsRiding = key == BattleSlot;
        await CommitAsync(s, next, state);
    }

    private bool Normalize(GameSession s, DBMountsInfo? target = null)
    {
        var info = target ?? s.Mounts!;
        bool changed = false;
        foreach (var (id, mount) in info.Mounts.ToArray())
            if (mount.OverdueTimeMs > 0 && mount.OverdueTimeMs <= Now) { info.Mounts.Remove(id); changed = true; }
        foreach (var (slot, choice) in info.MountIds)
        {
            if (choice.MountId == 0) continue;
            if (OwnedError(s, choice.MountId) != 0) { choice.MountId = 0; choice.IsRiding = false; changed = true; }
            // Scene-loading itself does not cancel a saved mount; the destination's actual restrictions do.
            else if (choice.IsRiding && !s.SceneLoading && RidingError(s, choice.MountId, slot) != 0)
            {
                if (_options.RemountBattleMountOnRevive && slot == BattleSlot && s.Dead && s.Role is { } role) _fellOff.AddOrUpdate(s, role);
                choice.IsRiding = false; changed = true;
            }
        }
        return changed;
    }

    public Task ReconcileAsync(GameSession s) => _loop.IsOnLoop
        ? ReconcileCoreAsync(s, _deadlines.Capture(s))
        : _loop.InvokeAsync(() => ReconcileCoreAsync(s, _deadlines.Capture(s)));

    private async Task ReconcileCoreAsync(GameSession s, DeadlineLease lease)
    {
        if (s.Mounts == null) return;
        using var gate = await CharacterService.Lock(s);
        if (!_deadlines.IsCurrent(s, lease) || s.Mounts == null) return;
        var next = s.Mounts.Clone();
        if (!Normalize(s, next)) return;
        // A flying rider whose mount expires is put down first: the client leaves a flight only through a landing it gets
        // while it still rides; LC_MountComponent.GetDown exits the mount's 3C, not the flight (inferred).
        if (s.WorldState.Flying && LandFlyingRider is { } land) await land(s);
        // A timed mount and its appearance share one deadline; drop both in the expiry commit.
        await CommitAsync(s, next, look: _wardrobe.WithoutExpired(s));
    }

    public TimeSpan Interval { get; } = TimeSpan.FromSeconds(1);

    public void Tick(GameTime time) => _loop.TickShards(this, time);

    public void Tick(GameTime time, ShardView shard)
    {
        // Combat/death can invalidate riding without a MountService event. Preserve that small gate for
        // riders only; expiry itself is handled by the removable deadline above. Each loop checks its own riders.
        foreach (var s in shard.Sessions.Where(s => s.Role != null && s.Mounts != null && Rider(s) != 0 && !Bots.BotBrain.Sleeps(s)))
        {
            var lease = _deadlines.Capture(s);
            _loop.PostOwned(s, () => ReconcileCoreAsync(s, lease));
        }
    }

    /// <summary>Action 201: duration is seconds (inferred from 60/600 trial items), permanent zero. One owned entry per config ID, as LC_MountHelper indexes it.</summary>
    private async Task<int?> TryUseItemAsync(GameSession s, ItemUseReq req, InvItem item, JsonElement row, int count)
    {
        if (!row.TryGetProperty("_iUseEffect", out var effects) || effects.ValueKind != JsonValueKind.Array || effects.GetArrayLength() != 1
            || effects[0].ValueKind != JsonValueKind.Array || effects[0].GetArrayLength() != 3 || GameData.Number(effects[0][0]) != 201) return null;
        int id = (int)(GameData.Number(effects[0][2]) ?? 0), duration = (int)(GameData.Number(effects[0][1]) ?? -1);
        int error = count != 1 || duration < 0 ? ErrorCodes.Parameter : Config(id) == null ? ErrorCodes.MountConfig
            : s.Progress!.Level < GameData.Int(row, "_iLevelNeed") ? ErrorCodes.FunctionLocked
            : s.Mounts!.Mounts.TryGetValue(id, out var owned) && owned.OverdueTimeMs == 0 ? ErrorCodes.MountAlreadyOwned : 0;
        if (error == 0)
        {
            var next = s.Mounts!.Clone();
            long expiry = duration == 0 ? 0 : Math.Max(Now, next.Mounts.GetValueOrDefault(id)?.OverdueTimeMs ?? 0) + duration * 1000L;
            var mount = next.Mounts.GetValueOrDefault(id)?.Clone() ?? new DBMount { MountId = id, UniqueId = id, Type = Slot(id) };
            mount.OverdueTimeMs = expiry;
            InitializeEtchants(mount);
            next.Mounts[id] = mount;
            // The wardrobe Mount tab lights only from 5034, so the appearance commits with the ownership.
            var look = _wardrobe.WithMount(s, mount);
            if (await _character.ExchangeLockedAsync(s, new ExchangeRequest
            {
                Instances = new Dictionary<long, int> { [item.Guid] = 1 },
                Popup = false,
                Persist = tx =>
                {
                    tx.RoleBlob(s.Role!.Id, "mounts", Encode(s, next));
                    if (look != null) tx.RoleBlob(s.Role!.Id, "wardrobe", look.ToByteArray());
                    tx.WithEconomy(_character.FamilyEconomy(s, "cd13b/mount-unlock", [(item.Entry, 1L)], [],
                        new
                        {
                            Item = item.Entry, Mount = id,
                            StateHash = Convert.ToHexString(SHA256.HashData(Encode(s, next)))
                        }));
                },
                Committed = () =>
                {
                    s.Mounts = next; ArmExpiry(s);
                    if (look != null) _wardrobe.AdoptCommitted(s, look);
                },
                AsyncCommit = true,
            }) == null) error = ErrorCodes.ItemsShort;
            else
            {
                await PublishOwnedAsync(s);
                // 5034 only: 32747 already pops the unlock tip; 31189 would show a second reward tip (LC_DAL_Fashion:253-265).
                if (look != null) await CharacterService.SyncAsync(s, WardrobeService.WardrobeSync, s.Profile.Wardrobe!.Clone());
                await s.SendGameAsync(Unlock, new PlayerMountUnLockNtf { RiderId = id, EndTime = expiry });
            }
        }
        return error;
    }

    /// <summary>
    /// A mount voucher is used by the server as soon as it is held. All 31 action-201 items have ItemConfig._QuickUse [3, 0]:
    /// enum_FastUseType.AutoUse with GetAutoUseSec 0, for which LC_FastUseManager.AddFastUse shows no use widget and sends no
    /// use (it only auto-equips gear), so the client never consumes one by itself. The first mount's guide (GuideConfig 1811-1821,
    /// on 10101251, right after 10101250 grants the career's voucher through AwardConfig 10031125) therefore starts at the
    /// wardrobe cell, with no bag step: its "use the voucher" steps (460-462) stayed only in the closed guides 42-47. No packet
    /// capture shows this; that the server does it is inferred from the client doing nothing. A refusal (level, already owned)
    /// leaves the voucher in the bag, usable by hand. Login repeats it, which repairs a role that passed the quest before
    /// this and also covers a voucher gained outside an award (a shop, a box).
    /// </summary>
    internal void UseHeldVouchers(GameSession s)
    {
        if (s.Items.Any(i => i.Grid == 0 && IsAutoUsedVoucher(i.Entry))) _loop.PostOwned(s, () => UseHeldVouchersAsync(s));
    }

    private async Task UseHeldVouchersAsync(GameSession s)
    {
        foreach (long guid in s.Items.Where(i => i.Grid == 0 && IsAutoUsedVoucher(i.Entry)).Select(i => i.Guid).ToArray())
            await _character.AutoUseItemAsync(s, guid);
    }

    private bool IsAutoUsedVoucher(int entry) => ItemConfig.Get(_data, entry) is { QuickUse: [FastUseAuto, 0] } row
        && row.UseEffect is { ValueKind: JsonValueKind.Array } effects && effects.GetArrayLength() == 1
        && effects[0].ValueKind == JsonValueKind.Array && effects[0].GetArrayLength() == 3 && GameData.Number(effects[0][0]) == 201;

    private IEnumerable<JsonElement> Etchants(long mount, int part) => _data.Table("AppearanceEtchConfig").Values
        .Where(r => GameData.Int(r, "_iAppearanceID") == mount && (part == 0 || GameData.Int(r, "_iPart") == part));

    private void InitializeEtchants(DBMount mount)
    {
        var defaults = Etchants(mount.MountId, 0).Where(r => GameData.Int(r, "_iDefault") == 1).ToArray();
        if (defaults.Length == 0) return;
        for (int plan = 0; plan < (int)(Data.Config.PublicParams.Of(_data).EtchantPlanMax ?? 4); plan++)
        {
            if (mount.EtChantInfo.ContainsKey(plan)) continue;
            var selection = new MountEtchant();
            foreach (var row in defaults) selection.EtChantData[(int)GameData.Int(row, "_iPart")] = (int)GameData.Int(row, "_iID");
            mount.EtChantInfo[plan] = selection;
        }
    }

    private int EtchantError(GameSession s, int mount, int plan, int part = 0) => OwnedError(s, mount) is var owned and not 0 ? owned
        : plan < 0 || plan >= (int)(Data.Config.PublicParams.Of(_data).EtchantPlanMax ?? 4) || !Etchants(mount, part).Any() ? ErrorCodes.Parameter : 0;

    private static string PreviewKey(int mount, int plan, int part) => $"{mount}:{plan}:{part}";

    public async Task RefreshEtchantAsync(GameSession s, MountEtchantRefreshReq req)
    {
        using var gate = await CharacterService.Lock(s);
        int error = req.PlanId == 0 || req.Part <= 0 ? ErrorCodes.Parameter : EtchantError(s, req.MountId, req.PlanId, req.Part), selected = 0;
        var cost = new[] { (Entry: (int)(Data.Config.PublicParams.Of(_data).EtchantRefreshItemId ?? 2), Count: (long)(int)(Data.Config.PublicParams.Of(_data).EtchantRefreshItemCount ?? 1000)) };
        if (error == 0)
        {
            var candidates = Etchants(req.MountId, req.Part).Where(r => GameData.Int(r, "_iWeight") > 0).ToArray();
            // (inferred) Weighted independent draw over this appearance/part; default plan 0 stays immutable.
            long roll = Random.Shared.NextInt64(candidates.Sum(r => GameData.Int(r, "_iWeight")));
            foreach (var row in candidates) if ((roll -= GameData.Int(row, "_iWeight")) < 0) { selected = (int)GameData.Int(row, "_iID"); break; }
            var state = JsonSerializer.Deserialize<SavedState>(Encode(s))!;
            state.Previews[PreviewKey(req.MountId, req.PlanId, req.Part)] = selected;
            if (await _character.ExchangeLockedAsync(s, new ExchangeRequest
            {
                Cost = cost,
                Popup = false,
                Persist = tx =>
                {
                    tx.RoleBlob(s.Role!.Id, "mounts", Encode(s, state: state));
                    tx.WithEconomy(_character.FamilyEconomy(s, "cd13b/mount-etchant-refresh", cost, [],
                        new
                        {
                            Mount = req.MountId, Part = req.Part, Selected = selected,
                            StateHash = Convert.ToHexString(SHA256.HashData(Encode(s, state: state)))
                        }));
                },
                Committed = () => s.Profile.MountState = state,
                AsyncCommit = true,
            }) == null)
                error = _character.ShortageOf(s, cost);
        }
        await s.SendGameAsync(EtchantRefresh, new MountEtchantRefreshResp { Result = error, CfgId = error == 0 ? selected : 0, Req = req });
    }

    public async Task SaveEtchantAsync(GameSession s, MountEtchantSaveReq req)
    {
        using var gate = await CharacterService.Lock(s);
        int error = req.PlanId == 0 || req.Part <= 0 ? ErrorCodes.Parameter : EtchantError(s, req.MountId, req.PlanId, req.Part);
        var key = PreviewKey(req.MountId, req.PlanId, req.Part);
        if (error == 0 && (!s.Profile.MountState.Previews.TryGetValue(key, out int id) || id != req.CfgId)) error = ErrorCodes.Parameter;
        if (error == 0)
        {
            var next = s.Mounts!.Clone(); var state = CopyState(s);
            var mount = next.Mounts[req.MountId];
            InitializeEtchants(mount);
            mount.EtChantInfo[req.PlanId].EtChantData[req.Part] = req.CfgId;
            state.Previews.Remove(key);
            await CommitAsync(s, next, state);
        }
        await s.SendGameAsync(EtchantSave, new MountEtchantSaveResp { Result = error });
    }

    public async Task SetEtchantPlanAsync(GameSession s, MountSetEtchantPlanReq req)
    {
        using var gate = await CharacterService.Lock(s);
        int error = EtchantError(s, req.MountId, req.PlanId);
        if (error == 0)
        {
            var next = s.Mounts!.Clone(); next.Mounts[req.MountId].EtChantId = req.PlanId;
            await CommitAsync(s, next);
        }
        await s.SendGameAsync(EtchantPlan, new MountSetEtchantPlanResp { Result = error });
    }

    /// <summary>32744: configured score thresholds, once per role. Score from permanent mount appearance FashionScore (inferred legacy score source).</summary>
    public async Task ClaimScoreAsync(GameSession s, PlayerGetMountScoreAwardReq req)
    {
        using var gate = await CharacterService.Lock(s);
        var resp = new PlayerGetMountScoreAwardResp();
        long score = s.Mounts!.Mounts.Values.Where(m => m.OverdueTimeMs == 0).Sum(m => _data.Row("WardRobeConfig", m.MountId) is { } r ? GameData.Int(r, "_iFashionScore") : 0);
        var goods = new List<(int Entry, int Count)>();
        foreach (long index in req.Index)
        {
            var row = _data.Table("MountsSpecialConfig").Values.FirstOrDefault(r => GameData.Int(r, "_iSLev") == index);
            if (row.ValueKind != JsonValueKind.Object) { resp.Result = ErrorCodes.RewardMissing; break; }
            if (s.Profile.MountState.Claimed.Contains(index)) { resp.Result = ErrorCodes.RewardClaimed; break; }
            if (GameData.Int(row, "_iSValue") > score) { resp.Result = ErrorCodes.PurchaseRequirements; break; }
            goods.AddRange(GameData.Pairs(row, "_kAward").Select(p => ((int)p.Id, (int)p.Value)));
        }
        if (req.Index.Count == 0 || req.Index.Distinct().Count() != req.Index.Count) resp.Result = ErrorCodes.Parameter;
        if (resp.Result == 0)
        {
            var state = JsonSerializer.Deserialize<SavedState>(Encode(s))!;
            state.Claimed.UnionWith(req.Index);
            if (await _character.ExchangeLockedAsync(s, new ExchangeRequest
            {
                Goods = goods,
                Persist = tx =>
                {
                    tx.RoleBlob(s.Role!.Id, "mounts", Encode(s, state: state));
                    tx.WithEconomy(_character.FamilyEconomy(s, "cd13b/mount-score", [], goods,
                        new
                        {
                            Indices = req.Index.ToArray(),
                            StateHash = Convert.ToHexString(SHA256.HashData(Encode(s, state: state)))
                        }));
                },
                Committed = () => s.Profile.MountState = state,
                AsyncCommit = true,
            }) == null)
                resp.Result = ErrorCodes.ItemNoConfig;
            else resp.Index.Add(req.Index);
        }
        await s.SendGameAsync(ScoreAward, resp);
    }

    /// <summary>Quest actions 412/54 use temporary ride state, committed inside the quest award transaction.</summary>
    public bool IsConfigured(int mount) => Config(mount) != null;

    public void PersistQuestRide(GameSession s, int mount, Ro3Emu.Server.Accounts.Persistence.RoleItemPlanBuilder builder)
    {
        if (mount != 0 && !IsConfigured(mount)) throw new ArgumentException("Invalid configured quest mount", nameof(mount));
        var state = JsonSerializer.Deserialize<SavedState>(Encode(s))!;
        state.QuestMount = mount;
        builder.RoleBlob(s.Role!.Id, "mounts", Encode(s, state: state));
    }

    public async Task PublishQuestRideAsync(GameSession s, int mount)
    {
        using var gate = await CharacterService.Lock(s);
        await ChangedAsync(s);
    }

    /// <summary>The quest award's owned Apply publishes its committed mount before any packet or hook.</summary>
    internal void ApplyQuestRideCore(GameSession s, Ownership.OwnerContext context, int mount)
    {
        context.AssertRole(s.Role!.Id);
        s.Profile.MountState.QuestMount = mount;
    }
}
