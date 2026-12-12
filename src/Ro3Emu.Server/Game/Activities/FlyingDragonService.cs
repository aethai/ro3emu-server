using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Starshatter Dragon summoning ritual (client FlyingDragon, function 3220): 82968-82974, one ritual per server
/// (DBFlyingDragonProduceInfo is DBActivityParam oneof 5, beside Siege and Territory Wars), in server_state.
/// <list type="bullet">
/// <item>Start (82968, NPC 107 "Starshatter Dragon Ritual Administrator" in Prontera, dialogue 10701): the owner pays the
/// Starshatter Dragon's _kMaterial (Lord's Mane x1, WardRobeConfig 60060010) and, for extraRewardIndex 1-3, a red packet
/// of DragonTaskResortRank[i] x DragonTaskHelpTimes of DragonTaskResortItem (Zeny), as the investment panel shows
/// (UI_Sys_Shop_InvestmentWidgetCtrl). Refused while a ritual runs (1517), away from the NPC (1518), short (1520),
/// within DragonTaskWaitTime of the role's last start (1526) or for an owner of the dragon.</item>
/// <item>Progress (0-10000) grows by DragonTaskPerSec each second, as UI_Sys_Shop_UnblockingPanelCtrl predicts it, plus
/// DragonTaskHelpProg per assist; it ends at ProcessEndTimeStamp (start + DragonTaskLimited).</item>
/// <item>Assist (82969): one per role, never the owner (1521/1519), at most DragonTaskHelpTimes; pays award
/// DragonTaskHelpReward (1 Minted Coin) and, with a red packet, its share in DragonTaskReturnItem (text 200049).</item>
/// <item>Self accelerate (82971, owner): (10000 - progress) x DragonTaskSpUPEffi of DragonTaskSpUPItem finishes it.</item>
/// <item>Complete (82972, owner at 10000, dialogue "Begin the ritual"): the Ceremony; marquee 8002; thumbs-up (82973)
/// within DragonCeremonyLimited seconds near the virtual NPC 108, once per role, never the owner.</item>
/// </list>
/// Inferred (the client does not say): progress follows the client's own prediction (so a ritual fills in
/// 10000 / DragonTaskPerSec seconds and the time limit only matters for an owner who never begins the ceremony: then mail
/// 1114 returns the Lord's Mane and the unpaid red packet); the dragon comes by mail as item 1501004 when the ceremony
/// ends; the red packet's unclaimed part returns by mail 1116; a thumbs-up pays nothing (DragonLikeReward and
/// DragonLikeTrigger have no reader); the start distance is 15 m and the thumbs-up one DragonCeremonyAround.
/// </summary>
public sealed partial class FlyingDragonService : IGameTicker, IStartupInitializer
{
    public const uint Start = 82968, Assist = 82969, Query = 82970, Accelerate = 82971, Complete = 82972, ThumbsUp = 82973,
        Notify = 82974;
    private const string StateKey = "flying_dragon";
    private const int MountId = 60060010, MountItem = 1501004, ProgressFull = 10000, StartReach = 15;
    private const uint SystemBroadcast = 1022;
    private static readonly Ownership.ReservationKey RitualKey = Ownership.ReservationKey.Entity("server_state", StateKey); // the row the ritual saves

    private readonly GameData _data;
    private readonly CharacterService _character;
    private readonly MailService _mail;
    private readonly AccountStore _accounts;
    private readonly SessionRegistry _sessions;
    private readonly GameLoop _loop;
    private readonly Maps.WorldData _world;
    private readonly RoleStore _roles;
    private DBFlyingDragonProduceInfo? _state;
    private TimeSpan _lastCheck;
    private long _fullPushed; // the ProcessUniqueId whose full progress every client was last told (in memory only)

    public FlyingDragonService(GameData data, CharacterService character, MailService mail, AccountStore accounts,
        SessionRegistry sessions, GameLoop loop, Maps.WorldData world, MvpService mvps, GmCommands gm,
        Microsoft.Extensions.Options.IOptions<ServerOptions> options, RoleStore roles)
    {
        this._data = data; this._character = character; this._mail = mail; this._accounts = accounts;
        this._sessions = sessions; this._loop = loop; this._world = world; this._roles = roles;
        mvps.LordsManePercent = Math.Clamp(options.Value.LordsManePercent, 0, 100);
        loop.Add(this);
        gm.Register("dragon", "info | start [packet 0-3] | progress <0-10000> | complete | end | timeout (Starshatter ritual test aid)", GmAsync);
    }

    private long Now => _loop.NowSec;

    public void Initialize() => _ = State;

    private DBFlyingDragonProduceInfo State => _state ??=
        _accounts.ReadSync<string?>(new SeasonStateReadPlan(StateKey)) is { Length: > 0 } saved
            ? DBFlyingDragonProduceInfo.Parser.ParseFrom(Convert.FromBase64String(saved)) : new DBFlyingDragonProduceInfo();

    private static SeasonStateWritePlan Plan(DBFlyingDragonProduceInfo state) =>
        new(StateKey, Convert.ToBase64String(state.ToByteArray()));

    /// <summary>Saves the next state, then makes it current: a failed write leaves the ritual as it was.</summary>
    private async Task SaveAsync(DBFlyingDragonProduceInfo next)
    {
        var tx = _accounts.NewTransaction();
        tx.Add(Plan(next));
        await tx.CommitAsync(_accounts, "flying-dragon/state", _ => _state = next);
    }

    /// <summary>
    /// The bar's deadline has passed: the timeout owns the ritual from then on, so no assist, acceleration or ceremony
    /// can change what it refunds. (inferred: the client only counts down to ProcessEndTimeStamp)
    /// </summary>
    private bool Expired(DBProductInfo p) => Now >= p.ProcessEndTimeStamp;

    /// <summary>
    /// The ritual is one per server: a request reserves it and the sender (plus <paramref name="other"/>, a role it mails)
    /// instead of the whole realm. The timers stay on the realm, which covers both. The ritual is the world's (stage
    /// E1.5): a request runs on the world's loop, its replies and pushes leaving from the request's batch on each
    /// player's loop, the sender's payment on the sender's (<see cref="OnPayerAsync"/>).
    /// </summary>
    private Task RitualAsync(GameSession s, string origin, Func<Task> work, long other = 0)
    {
        if (s.Role is not { } role) return Task.CompletedTask;
        if (_loop.Owners is not { } owners) return work();
        Ownership.ReservationKey[] keys = other > 0 && other != role.Id
            ? [RitualKey, Ownership.ReservationKey.Role(role.Id), Ownership.ReservationKey.Role(other)]
            : [RitualKey, Ownership.ReservationKey.Role(role.Id)];
        return _loop.OnWorldRequestAsync(() => owners.RunSessionAsync("flying dragon " + origin, keys, s, work));
    }

    /// <summary>
    /// The payer's part under its state lock, on its own loop: its position, mounts and bag are that loop's, and its
    /// items notice leaves there at once, before anything that loop syncs next (GameLoop.SendNowOnSessionAsync). The
    /// ritual's own commit goes to the world's loop (AccountStore), the reply and pushes with the request's batch.
    /// </summary>
    private async Task<int> OnPayerAsync(GameSession s, Func<Task<int>> locked)
    {
        int result = 0;
        await _loop.SendNowOnSessionAsync(s, async () => { using (await CharacterService.Lock(s)) result = await locked(); });
        return result;
    }

    private FlyingDragonProductStatus Status => State.ProductInfo != null ? FlyingDragonProductStatus.Product
        : State.CeremonyInfo != null ? FlyingDragonProductStatus.Ceremony : FlyingDragonProductStatus.Idle;

    private long StartTime => State.ProductInfo is { } p ? p.ProcessEndTimeStamp - (Data.Config.PublicParams.Of(_data).DragonTaskLimited ?? 3600) : 0;

    /// <summary>The ritual's progress now: DragonTaskPerSec per second since the start plus the assists (or full).</summary>
    private int Progress()
    {
        if (State.ProductInfo is not { } p) return 0;
        if (p.HasSelfAccelerate) return ProgressFull;
        var pp = Data.Config.PublicParams.Of(_data);
        long value = Math.Max(0, Now - StartTime) * (pp.DragonTaskPerSec ?? 50)
            + p.AssistantRoles.Count * (pp.DragonTaskHelpProg ?? 500);
        return (int)Math.Min(ProgressFull, value);
    }

    /// <summary>The viewer's 82970/82974 view.</summary>
    private FlyingDragonProduceInfo View(GameSession viewer)
    {
        long me = viewer.Role?.Id ?? 0;
        var info = new FlyingDragonProduceInfo { Status = Status, ProcessUniqueId = State.ProcessUniqueId, OwnerRoleId = State.OwnerRoleId };
        if (State.ProductInfo is { } p)
            info.ProductInfo = new ProductInfo
            {
                ReleaseProgress = Progress(), ProcessEndTimeStamp = p.ProcessEndTimeStamp,
                HasAssisted = p.AssistantRoles.ContainsKey(me), ExtraRewardIndex = p.ExtraRewardIndex,
            };
        else if (State.CeremonyInfo is { } c)
            info.CeremonyInfo = new CeremonyInfo
            {
                CanThumbsUp = me != State.OwnerRoleId && !c.ThumbsUpRoles.ContainsKey(me) && Now < c.ThumbsUpEndTimeStamp,
                ThumbsUpEndTimeStamp = c.ThumbsUpEndTimeStamp, IsAlreadyThumbsUp = c.ThumbsUpRoles.ContainsKey(me),
                CeremonyStartTime = c.CeremonyStartTime,
            };
        return info;
    }

    /// <summary>Every online player sees the ritual's top button (MainMenuWidgetBaseNewCtrl), so every change reaches all.</summary>
    private Task PushAllAsync()
    {
        if (Full) _fullPushed = State.ProcessUniqueId;
        return RoleFanout.EachAsync(_sessions.All().Where(p => p.Role != null),
            p => p.SendGameAsync(Notify, new FlyingDragonProductNotify { Info = View(p) }));
    }

    private bool Full => State.ProductInfo != null && Progress() >= ProgressFull;

    public Task LoginAsync(GameSession s) => Status == FlyingDragonProductStatus.Idle ? Task.CompletedTask
        : s.SendGameAsync(Notify, new FlyingDragonProductNotify { Info = View(s) });

    public Task QueryAsync(GameSession s) => s.SendGameAsync(Query, new FlyingDragonQueryProduceRes { Info = View(s) });

    private Task MarqueeAsync(int chatId, params string[] args)
    {
        var ntf = new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = chatId };
        for (int i = 0; i < args.Length; i++) ntf.ParamList[i + 1] = new ChatParameter { Params = { args[i] }, Type = ChatParamType.ChatParamString };
        return RoleFanout.EachOnSessionAsync(_sessions.All().Where(p => p.Role != null), p => p.SendGameAsync(SystemBroadcast, ntf));
    }

    private bool Near(GameSession s, long[] npc, long reach)
    {
        if (npc.Length < 2 || s.SceneEntry != npc[0]) return false;
        var map = _world.Map(npc[0]);
        var at = map?.Npcs.FirstOrDefault(n => n.NpcId == npc[1]);
        return at != null && MonsterService.Distance(s.Position.X, s.Position.Z, at.X, at.Z) <= reach;
    }

    private static bool OwnsDragon(GameSession s) =>
        s.Mounts?.MountIds.ContainsKey(MountId) == true || s.Profile.Wardrobe?.AllLightUpAppearances.ContainsKey(MountId) == true;

    /// <summary>The dragon's unseal material (WardRobeConfig 60060010 _kMaterial: Lord's Mane x1).</summary>
    private List<(int Entry, long Count)> Material() =>
        _data.Row("WardRobeConfig", MountId) is { } row && new WardRobeConfig(row).Material is { } pairs
            ? [.. pairs.Where(p => p.Length >= 2).Select(p => ((int)p[0], p[1]))] : [];

    /// <summary>The red packet of extraRewardIndex 1-3: DragonTaskResortRank[i - 1] per helper, times the helpers.</summary>
    private long PacketPrice(int index) => index >= 1 && (Data.Config.PublicParams.Of(_data).DragonTaskResortRank ?? []) is { } ranks && index <= ranks.Length ? ranks[index - 1] : 0;

    // --- requests ---------------------------------------------------------------------------------------------------

    public Task StartAsync(GameSession s, FlyingDragonStartProduceReq req) => RitualAsync(s, "start", () => StartCoreAsync(s, req));

    private async Task StartCoreAsync(GameSession s, FlyingDragonStartProduceReq req)
    {
        int result;
        result = await OnPayerAsync(s, () => StartLockedAsync(s, req.ExtraRewardIndex, anywhere: false));
        await s.SendGameAsync(Start, new FlyingDragonStartProduceRes { Result = result });
        if (result == 0)
        {
            await MarqueeAsync((int)(Data.Config.PublicParams.Of(_data).DragonChatTask ?? 8001), s.Role!.Name);
            await PushAllAsync();
        }
    }

    private async Task<int> StartLockedAsync(GameSession s, int index, bool anywhere)
    {
        long role = s.Role!.Id, wait = (Data.Config.PublicParams.Of(_data).DragonTaskWaitTime ?? 86400);
        if (index < 0 || index > (Data.Config.PublicParams.Of(_data).DragonTaskResortRank ?? []).Length) return ErrorCodes.DragonConfig;
        if (Status != FlyingDragonProductStatus.Idle) return ErrorCodes.DragonBusy;
        if (State.StartRoles.TryGetValue(role, out long last) && Now - last < wait) return ErrorCodes.DragonCooldown;
        if (OwnsDragon(s)) return ErrorCodes.DragonDone;
        if (!anywhere && !Near(s, (Data.Config.PublicParams.Of(_data).DragonTaskNPC ?? []), StartReach)) return ErrorCodes.DragonPlace;
        var cost = Material();
        long packet = PacketPrice(index) * (Data.Config.PublicParams.Of(_data).DragonTaskHelpTimes ?? 10);
        if (packet > 0) cost.Add(((int)(Data.Config.PublicParams.Of(_data).DragonTaskResortItem ?? 1), packet));
        if (cost.Count == 0) return ErrorCodes.DragonConfig;
        var next = State.Clone();
        next.ProductInfo = new DBProductInfo
        {
            ProcessEndTimeStamp = Now + (Data.Config.PublicParams.Of(_data).DragonTaskLimited ?? 3600), ExtraRewardIndex = index,
            OriItems = { cost.ToDictionary(c => c.Entry, c => (int)c.Count) },
        };
        next.CeremonyInfo = null;
        next.ProcessUniqueId = Math.Max(State.ProcessUniqueId + 1, Now);
        next.OwnerRoleId = role;
        next.StartRoles[role] = Now;
        // The payment and the ritual commit together; memory follows the commit.
        var paid = await _character.ExchangeLockedAsync(s, new ExchangeRequest
        {
            Cost = cost,
            Popup = false,
            Persist = tx =>
            {
                tx.WithEventEconomy(EventEconomy.ForRole(_data, s, "flying-dragon-start", Source("start", next.ProcessUniqueId, role),
                    cost, [], new { Index = index, Packet = packet }));
                tx.Add(Plan(next));
            },
            Committed = () => _state = next,
        });
        return paid == null ? ErrorCodes.DragonItems : 0;
    }

    public Task AssistAsync(GameSession s) => RitualAsync(s, "assist", () => AssistCoreAsync(s));

    private async Task AssistCoreAsync(GameSession s)
    {
        int result;
        result = await OnPayerAsync(s, () => AssistLockedAsync(s));
        await s.SendGameAsync(Assist, new FlyingDragonAssistProduceRes { Result = result });
        if (result == 0) await PushAllAsync();
    }

    private async Task<int> AssistLockedAsync(GameSession s)
    {
        long role = s.Role!.Id;
        if (State.ProductInfo is not { } p || Expired(p)) return ErrorCodes.DragonDone;
        if (role == State.OwnerRoleId) return ErrorCodes.DragonSelf;
        if (p.AssistantRoles.ContainsKey(role)) return ErrorCodes.DragonAssisted;
        if (Progress() >= ProgressFull || p.AssistantRoles.Count >= (Data.Config.PublicParams.Of(_data).DragonTaskHelpTimes ?? 10)) return ErrorCodes.DragonDone;
        var goods = HelpReward();
        long share = PacketPrice(p.ExtraRewardIndex);
        if (share > 0) goods.Add(((int)(Data.Config.PublicParams.Of(_data).DragonTaskReturnItem ?? 2), (int)share));
        var next = State.Clone();
        next.ProductInfo.AssistantRoles[role] = true;
        // The reward and the recorded assist commit together, so a restart cannot pay the same role twice.
        var paid = await _character.ExchangeLockedAsync(s, new ExchangeRequest
        {
            Goods = goods,
            Persist = tx =>
            {
                tx.WithEventEconomy(EventEconomy.ForRole(_data, s, "flying-dragon-assist", Source("assist", State.ProcessUniqueId, role),
                    [], goods.Select(g => new AwardGrant(g.Entry, g.Count)), new { Ritual = State.ProcessUniqueId }));
                tx.Add(Plan(next));
            },
            Committed = () => _state = next,
        });
        return paid == null ? ErrorCodes.BagFull : 0;
    }

    /// <summary>DragonTaskHelpReward: AwardConfig _kAward [entry, count, bind] triples (1001: one Minted Coin).</summary>
    private List<(int Entry, int Count)> HelpReward() =>
        _data.Row("AwardConfig", (Data.Config.PublicParams.Of(_data).DragonTaskHelpReward ?? 1001)) is { ValueKind: JsonValueKind.Array } rows && rows.GetArrayLength() > 0
            && new AwardConfig(rows[0]).Award is { } award
            ? [.. award.Where(a => a.Length >= 2).Select(a => ((int)a[0], (int)a[1]))] : [];

    public Task AccelerateAsync(GameSession s) => RitualAsync(s, "accelerate", () => AccelerateCoreAsync(s));

    private async Task AccelerateCoreAsync(GameSession s)
    {
        int result;
        result = await OnPayerAsync(s, () => AccelerateLockedAsync(s));
        await s.SendGameAsync(Accelerate, new FlyingDragonSelfAccelerateRes { Result = result });
        if (result == 0) await PushAllAsync();
        // A panel left open past the full bar still offers Ritual Acceleration (its countdown stops at 10000 without a
        // refresh, UnblockingPanelCtrl._updateCountdown); the full view turns its button into "Go" and opens NPC 107's
        // "Begin the ritual" (condition 12000007 reads the cached ReleaseProgress). (inferred)
        else if (result == ErrorCodes.DragonDone && Full) await s.SendGameAsync(Notify, new FlyingDragonProductNotify { Info = View(s) });
    }

    private async Task<int> AccelerateLockedAsync(GameSession s)
    {
        if (State.ProductInfo is not { } p || p.HasSelfAccelerate || Expired(p)) return ErrorCodes.DragonDone;
        if (s.Role!.Id != State.OwnerRoleId) return ErrorCodes.DragonSelf;
        int left = ProgressFull - Progress();
        if (left <= 0) return ErrorCodes.DragonDone;
        var cost = new List<(int Entry, long Count)> { ((int)(Data.Config.PublicParams.Of(_data).DragonTaskSpUPItem ?? 2), left * (Data.Config.PublicParams.Of(_data).DragonTaskSpUPEffi ?? 10)) };
        var next = State.Clone();
        next.ProductInfo.HasSelfAccelerate = true;
        var paid = await _character.ExchangeLockedAsync(s, new ExchangeRequest
        {
            Cost = cost,
            Popup = false,
            Persist = tx =>
            {
                tx.WithEventEconomy(EventEconomy.ForRole(_data, s, "flying-dragon-accelerate",
                    Source("accelerate", State.ProcessUniqueId, State.OwnerRoleId), cost, [], new { Ritual = State.ProcessUniqueId, Left = left }));
                tx.Add(Plan(next));
            },
            Committed = () => _state = next,
        });
        return paid == null ? ErrorCodes.DragonItems : 0;
    }

    public Task CompleteAsync(GameSession s) => RitualAsync(s, "complete", () => CompleteCoreAsync(s));

    private async Task CompleteCoreAsync(GameSession s)
    {
        int result = State.ProductInfo is not { } p || Expired(p) ? ErrorCodes.DragonDone
            : s.Role!.Id != State.OwnerRoleId ? ErrorCodes.DragonSelf
            : Progress() < ProgressFull ? ErrorCodes.DragonDone : 0;
        if (result == 0)
        {
            long limit = (Data.Config.PublicParams.Of(_data).DragonCeremonyLimited ?? 30);
            var next = State.Clone();
            next.ProductInfo = null;
            next.CeremonyInfo = new DBCeremonyInfo { CeremonyStartTime = Now, ThumbsUpEndTimeStamp = Now + limit, CanThumbsUp = true };
            // The packet's unclaimed shares go back to the owner (DragonTaskPacketMail 1116 "the unclaimed portions"),
            // once per ritual: a retry after a failed save does not mail them again.
            await RefundPacketAsync(s.Role!.Id, State);
            await SaveAsync(next);
        }
        await s.SendGameAsync(Complete, new FlyingDragonCompleteProduceRes { Result = result });
        if (result == 0)
        {
            var pp = Data.Config.PublicParams.Of(_data);
            await MarqueeAsync((int)(pp.DragonChatCeremony ?? 8002), s.Role!.Name,
                (pp.DragonCeremonyLimited ?? 30).ToString(CultureInfo.InvariantCulture));
            await PushAllAsync();
        }
    }

    public Task ThumbsUpAsync(GameSession s) => RitualAsync(s, "thumbs up", () => ThumbsUpCoreAsync(s));

    private async Task ThumbsUpCoreAsync(GameSession s)
    {
        long role = s.Role!.Id;
        int result = State.CeremonyInfo is not { } c ? ErrorCodes.DragonNoLike
            : role == State.OwnerRoleId ? ErrorCodes.DragonSelf
            : c.ThumbsUpRoles.ContainsKey(role) ? ErrorCodes.DragonLiked
            : Now >= c.ThumbsUpEndTimeStamp ? ErrorCodes.DragonNoLike
            : !await _loop.OnSessionAsync(s, () => Task.FromResult(Near(s, (Data.Config.PublicParams.Of(_data).DragonTaskVirtualNPC ?? []),
                (Data.Config.PublicParams.Of(_data).DragonCeremonyAround ?? 40)))) ? ErrorCodes.DragonPlace : 0;
        if (result == 0)
        {
            var next = State.Clone();
            next.CeremonyInfo.ThumbsUpRoles[role] = true;
            await SaveAsync(next);
        }
        await s.SendGameAsync(ThumbsUp, new FlyingDragonCeremonyThumbsUpRes { Result = result });
        if (result == 0) await s.SendGameAsync(Notify, new FlyingDragonProductNotify { Info = View(s) });
    }

    // --- time -------------------------------------------------------------------------------------------------------

    public void Tick(GameTime time)
    {
        if (time.Now - _lastCheck < TimeSpan.FromSeconds(1)) return;
        _lastCheck = time.Now;
        if (State.CeremonyInfo is { } c && Now >= c.ThumbsUpEndTimeStamp) _loop.PostLegacy(() => FinishCeremonyAsync(), "flying dragon ceremony");
        else if (State.ProductInfo is { } p && Now >= p.ProcessEndTimeStamp) _loop.PostLegacy(() => TimeOutAsync(), "flying dragon timeout");
        else if (Full && _fullPushed != State.ProcessUniqueId)
        {
            _fullPushed = State.ProcessUniqueId;
            _loop.PostLegacy(FullAsync, "flying dragon full");
        }
    }

    /// <summary>
    /// The bar fills by time alone: every client is told once. The panel's countdown stops at 10000 without asking
    /// (UnblockingPanelCtrl._updateCountdown), the top button's progress never moves by itself
    /// (MainMenuWidgetBaseNewCtrl._refreshTopLuxuryMenu only counts down the time left), and
    /// only 82974/82970 update the cached FlyingDragonProduceInfo that NPC 107's "Begin the ritual" reads. (inferred)
    /// </summary>
    private Task FullAsync() => Full ? PushAllAsync() : Task.CompletedTask;

    /// <summary>The ceremony ends: the owner's dragon (item 1501004, use effect 201 permanent) comes by mail; back to Idle.</summary>
    private async Task FinishCeremonyAsync(bool force = false)
    {
        if (State.CeremonyInfo is not { } c || (!force && Now < c.ThumbsUpEndTimeStamp)) return;
        long owner = State.OwnerRoleId;
        var next = State.Clone();
        next.CeremonyInfo = null;
        next.OwnerRoleId = 0;
        // The dragon's mail goes once per ritual, then the ceremony ends: a failed save retries on the next second
        // without a second dragon.
        // A deleted owner gets nothing: the ritual still ends, or it would hold the server's only ritual forever.
        if (await Recipient(owner))
            await _mail.SendRawOnceAsync(owner, ItemName(MountItem), ItemName(MountItem), [new MailService.Attachment(MountItem, 1)],
                DeliveryKey("mount"), _ => { }, _loop.Owners?.Current);
        await SaveAsync(next);
        await PushAllAsync();
    }

    /// <summary>The time ran out before the ceremony: mail 1114 returns the materials and the unpaid packet.</summary>
    private async Task TimeOutAsync(bool force = false)
    {
        if (State.ProductInfo is not { } p || (!force && !Expired(p))) return;
        long owner = State.OwnerRoleId;
        var next = State.Clone();
        next.ProductInfo = null;
        next.OwnerRoleId = 0;
        // Both letters go once per ritual, then the ritual ends: a failed save retries the timeout on the next second
        // without mailing anything twice.
        if (await Recipient(owner))
        {
            await RefundPacketAsync(owner, State);
            var material = Material().Select(m => new MailService.Attachment(m.Entry, (int)m.Count)).ToList();
            await _mail.SendTemplateOnceAsync(owner, (int)(Data.Config.PublicParams.Of(_data).DragonTaskMail ?? 1114), material,
                DeliveryKey("material"), _ => { }, _loop.Owners?.Current);
        }
        await SaveAsync(next);
        await PushAllAsync();
    }

    private async Task RefundPacketAsync(long owner, DBFlyingDragonProduceInfo ritual)
    {
        if (ritual.ProductInfo is not { } p) return;
        long share = PacketPrice(p.ExtraRewardIndex), helpers = (Data.Config.PublicParams.Of(_data).DragonTaskHelpTimes ?? 10);
        long left = (helpers - p.AssistantRoles.Count) * share;
        if (left <= 0) return;
        await _mail.SendTemplateOnceAsync(owner, (int)(Data.Config.PublicParams.Of(_data).DragonTaskPacketMail ?? 1116),
            [new MailService.Attachment((int)(Data.Config.PublicParams.Of(_data).DragonTaskResortItem ?? 1), (int)left)],
            DeliveryKey("packet", ritual.ProcessUniqueId), _ => { }, _loop.Owners?.Current);
    }

    private async Task<bool> Recipient(long role) => role > 0 && await _roles.GetAsync(role) != null;

    /// <summary>An economy record's source: one start, assist or acceleration per role and ritual.</summary>
    private static string Source(string what, long ritual, long role) =>
        string.Create(CultureInfo.InvariantCulture, $"{StateKey}/{what}/{ritual}/{role}");

    /// <summary>A ritual's once-only mail (its ProcessUniqueId is unique per ritual).</summary>
    private string DeliveryKey(string what, long? ritual = null) =>
        string.Create(CultureInfo.InvariantCulture, $"{StateKey}:{ritual ?? State.ProcessUniqueId}:{what}");

    private string ItemName(int entry) => _data.Row("ItemConfig", entry) is { } row && new ItemConfig(row).Name is [var text, ..]
        ? _data.Text(text) : entry.ToString(CultureInfo.InvariantCulture);

    // --- test aid ---------------------------------------------------------------------------------------------------

    private Task GmAsync(GameSession s, string[] a) => RitualAsync(s, "gm", () => GmCoreAsync(s, a), State.OwnerRoleId);

    private async Task GmCoreAsync(GameSession s, string[] a)
    {
        if (a.Length >= 1 && a[0] == "start")
        {
            // The NPC talk without walking there: everything else is checked as 82968 does.
            int index = a.Length >= 2 && int.TryParse(a[1], out int i) ? i : 0, result;
            result = await OnPayerAsync(s, () => StartLockedAsync(s, index, anywhere: true));
            if (result == 0)
            {
                await MarqueeAsync((int)(Data.Config.PublicParams.Of(_data).DragonChatTask ?? 8001), s.Role!.Name);
                await PushAllAsync();
            }
            await GmCommands.ReplyAsync(s, "start " + result);
            return;
        }
        if (a.Length >= 1 && a[0] == "complete")
        {
            await CompleteCoreAsync(s); // the NPC's "Begin the ritual" without walking there
            return;
        }
        if (a.Length >= 2 && a[0] == "progress" && int.TryParse(a[1], out int value) && State.ProductInfo != null)
        {
            var next = State.Clone();
            // Move the start back so the per-second growth alone gives the asked progress.
            long perSec = Math.Max(1, (Data.Config.PublicParams.Of(_data).DragonTaskPerSec ?? 50));
            next.ProductInfo.ProcessEndTimeStamp = Now - value / perSec + (Data.Config.PublicParams.Of(_data).DragonTaskLimited ?? 3600);
            await SaveAsync(next);
            await PushAllAsync();
        }
        else if (a.Length >= 1 && a[0] == "end" && State.CeremonyInfo != null) await FinishCeremonyAsync(force: true);
        else if (a.Length >= 1 && a[0] == "timeout" && State.ProductInfo != null) await TimeOutAsync(force: true);
        await GmCommands.ReplyAsync(s, $"Ritual {Status}: owner {State.OwnerRoleId}, progress {Progress()}, "
            + $"assists {State.ProductInfo?.AssistantRoles.Count ?? 0}, likes {State.CeremonyInfo?.ThumbsUpRoles.Count ?? 0}");
    }
}
