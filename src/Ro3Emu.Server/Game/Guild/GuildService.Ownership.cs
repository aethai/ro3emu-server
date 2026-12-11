using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Economy;
using static Ro3Emu.Server.Game.GuildViews;

namespace Ro3Emu.Server.Game;

public sealed partial class GuildService
{
    // Membership/name admission is serial within this family; guild resources still overlap the
    // exact guild key used by the already-converted market. Unrelated role work remains independent.
    internal Task RunGuildAsync(GameSession? actor, IEnumerable<long> guildIds,
        IEnumerable<long> roleIds, Func<Task> command, bool maintenance = false, bool disband = false, bool characterGate = false)
    {
        Task Run() => RunGuildCoreAsync(actor, guildIds, roleIds, command, maintenance, disband, characterGate);
        // A guild is the world's (stage E1.5, Q167): its operations run on the world's loop. Under an inherited scope
        // (a role select's login, a handover's offline publication) it still runs in place, borrowing that scope.
        if (ownerRegistry.Current is { RuntimeOnly: false } || loop.Shards is not { } shards) return Run();
        return loop.OnWorldAsync(() => shards.RunWorldFamilyAsync(Run));
    }

    private async Task RunGuildCoreAsync(GameSession? actor, IEnumerable<long> guildIds,
        IEnumerable<long> roleIds, Func<Task> command, bool maintenance, bool disband, bool characterGate)
    {
        var owners = ownerRegistry;
        long[] requestedGuilds = [.. guildIds.Where(id => id > 0).Distinct()];
        long[] requestedRoles = [.. roleIds.Where(id => id > 0).Distinct()];
        var lease = actor?.Attachment;
        var role = actor?.Role;
        while (true)
        {
            ReservationKey[] Keys() => GuildKeys(actor, role?.Id, requestedGuilds, requestedRoles, maintenance, disband);
            var keys = Keys();
            // A rename waiting at the character gate must not reserve a guild that a leave or
            // disband can still change. Admit both together, then restage all participants.
            if (characterGate) await actor!.StateLock.WaitAsync();
            if (owners.Current is not { RuntimeOnly: false })
            {
                // A disconnected applicant can still be completing handover. Let its cleanup
                // finish without holding keys, then capture the durable offline membership view.
                var handovers = keys.Where(key => key.Kind == ReservationKind.RolePart)
                    .Select(key => long.TryParse(key.Id, out long id) ? owners.Cached(id) : null)
                    .Where(owner => owner?.State == RoleOwnerState.Quiescing)
                    .Select(owner => owner!.Detaching).OfType<Task>().Distinct().ToArray();
                if (handovers.Length != 0)
                {
                    if (characterGate) actor!.StateLock.Release();
                    await Task.WhenAll(handovers);
                    continue;
                }
            }
            LegacyOwnerScope? scope;
            try { scope = owners.TryEnter("guild/ordinary", keys); }
            catch { if (characterGate) actor!.StateLock.Release(); throw; }
            if (scope == null)
            {
                var changed = owners.Reservations.Changed;
                if (characterGate) actor!.StateLock.Release();
                await changed;
                continue;
            }
            OwnerNotices? notices = null;
            try
            {
                if (!owners.Reservations.Covers(scope.Context.Operation, Keys()) &&
                    !owners.AuditUncovered($"guild/ordinary under {scope.Context.Origin} needs {string.Join(",", keys)}")) continue;
                if (actor != null && (!ReferenceEquals(actor.Role, role) || !ReferenceEquals(actor.Attachment, lease)))
                    throw new OperationCanceledException("Guild requester changed attachment.");
                if (actor?.Owner is { } actorOwner) scope.Context.Pin(actorOwner);
                if (scope.Context.Notices == null) notices = new OwnerNotices(scope.Context);
                await command();
            }
            finally { notices?.Dispose(); scope.Dispose(); if (characterGate) actor!.StateLock.Release(); }
            if (notices != null) await notices.FlushAsync();
            return;
        }
    }

    private ReservationKey[] GuildKeys(GameSession? actor, long? roleId, long[] requestedGuilds, long[] requestedRoles,
        bool maintenance, bool disband)
    {
        var guilds = maintenance ? store.List() : [.. requestedGuilds
            .Append(actor?.Role is { } r ? store.ForRole(r.Id)?.Id ?? 0 : 0)
            .Where(id => id > 0).Distinct().Select(store.Get).OfType<GuildStore.State>()];
        return
        [
            .. guilds.Select(g => ReservationKey.Entity("guild", g.Id.ToString()))
,
            ReservationKey.Entity("guild-catalog", "ordinary"),
            .. maintenance || disband ? new[] { ReservationKey.Entity("guild_market", "1") } : [],
            .. guilds.SelectMany(g => g.Members.Keys).Concat(requestedRoles)
                    .Concat(roleId is { } id ? new[] { id } : []).Distinct().Select(id => ReservationKey.Role(id)),
        ];
    }

    /// <summary>The keys of the actor's own ordinary guild operation (own guild, its members, the catalog and the
    /// actor's role): what <see cref="OnlineChangedAsync"/> and <see cref="SceneGuildIdAsync"/> admit.</summary>
    internal ReservationKey[] OwnGuildKeys(GameSession s) => GuildKeys(s, s.Role?.Id, [], [], false, false);

    public Task CreateAsync(GameSession s, GuildCreateReq req) => FieldGainsService.WithHoldAsync(s, () => RunGuildAsync(s, [], [], () => CreateCoreAsync(s, req), characterGate: true));
    /// <summary>The operator's guild: free and Normal at once whatever the host's GuildFounding.</summary>
    internal Task CreateInstantAsync(GameSession s, GuildCreateReq req) => RunGuildAsync(s, [], [], () => CreateCoreAsync(s, req, instant: true), characterGate: true);
    public Task ApplyAsync(GameSession s, GuildEnterApplyReq req) => RunGuildAsync(s, req.GuildIds, [], () => ApplyCoreAsync(s, req), true);
    public Task ApplyOpeAsync(GameSession s, GuildEnterApplyOpeReq req) => RunGuildAsync(s, [], req.PlayerIds, () => ApplyOpeCoreAsync(s, req), true);
    public Task InviteAsync(GameSession s, GuildInviteReq req) => RunGuildAsync(s, [], req.TarPlayerID, () => InviteCoreAsync(s, req));
    public Task InviteAckAsync(GameSession s, GuildInviteAckReq req) => RunGuildAsync(s, [req.GuildID], [], () => InviteAckCoreAsync(s, req));
    public Task ChangeOfficialAsync(GameSession s, GuildChangeOfficialReq req) => RunGuildAsync(s, [], [req.TarPlayerID], () => ChangeOfficialCoreAsync(s, req));
    public Task LeaveAsync(GameSession s) => RunGuildAsync(s, [], [], () => LeaveCoreAsync(s), disband: true);
    public Task KickAsync(GameSession s, GuildMemberKickReq req) => RunGuildAsync(s, [], req.TarPlayerIDs, () => KickCoreAsync(s, req));
    public Task EditAsync(GameSession s, GuildEditReq req) => RunGuildAsync(s, [], [], () => EditCoreAsync(s, req),
        characterGate: (int)req.Tp == 2 && !req.IsCheck);
    public Task BuildUpgradeAsync(GameSession s, GuildBuildLevelUpReq req) => RunGuildAsync(s, [], [], () => BuildUpgradeCoreAsync(s, req), true);
    public Task RecruitAsync(GameSession s, GuildRecruitReq req) => RunGuildAsync(s, [], [], () => RecruitCoreAsync(s, req));
    public Task CancelCreateAsync(GameSession s) => RunGuildAsync(s, [], [], () => CancelCreateCoreAsync(s), disband: true);
    public Task HelperOpeAsync(GameSession s, GuildCreateHelperOpeReq req) => RunGuildAsync(s, req.GuildIds, [], () => HelperOpeCoreAsync(s, req));
    public Task HelperLeaveAsync(GameSession s, GuildCreateHelperLeaveReq req) => RunGuildAsync(s, [], [], () => HelperLeaveCoreAsync(s, req));
    // Realm-wide guild maintenance runs detached on the heartbeat (at most every 5 seconds), not in the login. Inside
    // the role select the login only reads guild state and writes the role's own guild blob, which the select's role
    // reservation covers; elsewhere it admits its own guild scope.
    public Task LoginAsync(GameSession s) => ownerRegistry.Current is { RuntimeOnly: false }
        ? LoginCoreAsync(s) : RunGuildAsync(s, [], [], () => LoginCoreAsync(s));
    public Task OnlineChangedAsync(GameSession s, bool online) => GuildPublication.Skips(this, s) ? Task.CompletedTask : RunGuildAsync(s, [], [], () => OnlineChangedCoreAsync(s, online));
    public Task ReconcileAsync() => RunGuildAsync(null, [], [], ReconcileCoreAsync, true);
    public Task RecommendAsync(GameSession s, GuildRecommendListReq req) => RunGuildAsync(s, [], [], () => RecommendCoreAsync(s, req));
    public Task HelperListAsync(GameSession s, GuildCreateHelperListReq req) => RunGuildAsync(s, [], [], () => HelperListCoreAsync(s, req));
    public Task DetailAsync(GameSession s, GuildDetailInfoReq req) => RunGuildAsync(s, [req.GuildId], [], () => DetailCoreAsync(s, req));
    /// <summary>A member's scene load published to its guild (online state, scene guild id) from the world's loop once
    /// the load's map loop released the role (E-design §12); nothing once the load is stale (<paramref name="current"/>).
    /// A requester whose record changed while it waited (a job change) is admitted again.</summary>
    internal async Task PublishSceneLoadedAsync(GameSession s, Func<bool> current)
    {
        for (int attempt = 1; ; attempt++)
            try { await RunGuildAsync(s, [], [], async () => { if (current()) { await OnlineChangedCoreAsync(s, true); await SceneGuildIdCoreAsync(s); } }); return; }
            catch (OperationCanceledException) when (!current() || attempt < 3) { if (!current()) return; }
    }
    public Task SceneGuildIdAsync(GameSession s) => GuildPublication.Skips(this, s) ? SceneGuildIdCoreAsync(s) : RunGuildAsync(s, [], [], () => SceneGuildIdCoreAsync(s));
    public Task SyncOnceAsync(GameSession s, SyncGuildDataOnceReq req) => RunGuildAsync(s, [], [], () => SyncOnceCoreAsync(s, req));
    public Task MemberIdsAsync(GameSession s, GuildMemberIDListReq req) => RunGuildAsync(s, [], [], () => MemberIdsCoreAsync(s, req));
    public Task LeagueMgrDataAsync(GameSession s, uint id) => RunGuildAsync(s, [], [], () => LeagueMgrDataCoreAsync(s, id));
    public Task LeagueInfoAsync(GameSession s, uint id) => RunGuildAsync(s, [], [], () => LeagueInfoCoreAsync(s, id));
    public Task LeagueGroupInfoAsync(GameSession s, uint id) => RunGuildAsync(s, [], [], () => LeagueGroupInfoCoreAsync(s, id));

    /// <summary>Stage roster and role projections together, including generated guild identities.
    /// The membership index stays authoritative; Apply publishes every live view
    /// before queued notices can run.</summary>
    private void EnlistViews(GuildStore.State guild, RoleItemPlanBuilder transaction, IEnumerable<long>? removed = null,
        bool deferUnavailable = false)
    {
        foreach (long id in guild.Members.Keys.Concat(removed ?? []).Distinct())
        {
            // Resource refresh follows the committed caravan payment in a fresh scope. A
            // member may have started handover since that payment was admitted. Its durable
            // guild member remains authoritative; cleanup/login rebuilds this derived view.
            // Ordinary membership commands must still admit every changed projection.
            if (deferUnavailable && ownerRegistry.Current is { } context
                && !context.CanPin(ownerRegistry.Get(id))) continue;
            var online = Online(id);
            var prior = online?.Guild ?? Personal(id);
            var view = guild.Members.TryGetValue(id, out var member)
                ? RoleInfo(guild, member, prior) : WithoutGuild(prior);
            if (member == null) view.LastGuildId = guild.Id;
            bool generated = guild.Id == 0 && member != null;
            byte[] bytes = view.ToByteArray();
            // Roster metadata such as online timestamps does not rewrite every member's identical
            // projection. In particular another member may already be in handover cleanup.
            if (!generated && roles.LoadGuildInfo(id) is { } saved && saved.AsSpan().SequenceEqual(bytes)
                && (online == null || Equals(online.Guild, view))) continue;
            transaction.Add(new GuildRoleViewWritePlan(id, view, generated), _ =>
            {
                if (generated) view.GuildId = guild.Id;
                if (online != null)
                {
                    long previous = online.Guild?.GuildId ?? 0, previousOfficial = online.Guild?.Official ?? 0;
                    online.Guild = view;
                    // What follows from it (chat channels, guild tech, quests, achievements) is the member's own state:
                    // it runs on the member's loop after the commit (E-design §3 phase 3).
                    _ = OnMemberAsync(online, () =>
                    {
                        if (previous != view.GuildId)
                        {
                            chat.GuildMembershipChanged(online, previous);
                            foreach (var handler in GuildIdChanged.Handlers) handler(online);
                        }
                        if (previous != view.GuildId || previousOfficial != view.Official)
                            foreach (var handler in MembershipChanged.Handlers) handler(online);
                        return Task.CompletedTask;
                    });
                }
            });
        }
    }

    /// <summary>Work on a member's own state from the guild's operation: on the member's loop, delivered with the
    /// operation's notices when the operation runs on another loop (the world's), in place otherwise.</summary>
    internal Task OnMemberAsync(GameSession member, Func<Task> work)
    {
        if (loop.Shards is { } shards && shards.Current != shards.ShardOf(member) && ownerRegistry.Current?.Notices is { } notices)
        {
            notices.Add(member, work);
            return Task.CompletedTask;
        }
        return work();
    }

    internal async Task<bool> SaveGuildAsync(GuildStore.State guild, IEnumerable<long>? removed = null, EconomyEnvelope? economy = null)
    {
        var transaction = roles.NewTransaction();
        store.EnlistSave(guild, transaction);
        EnlistViews(guild, transaction, removed);
        if (economy != null) transaction.WithEconomy(economy);
        try { await roles.CommitAsync(transaction, "guild/ordinary-save"); return true; }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteExtendedErrorCode is 1555 or 2067) { return false; }
    }

    internal async Task SavePersonalAsync(GameSession session, DBRoleGuildInfo view)
    {
        var bytes = view.ToByteArray();
        if (roles.BlobUnchanged(session.Role!.Id, "guild_info", bytes)) { session.Guild = view; return; } // a login's normalization
        var transaction = roles.NewTransaction();
        transaction.RoleBlob(session.Role.Id, "guild_info", bytes);
        await roles.CommitAsync(transaction, "guild/personal", _ => session.Guild = view);
    }

    private async Task DeleteGuildAsync(GuildStore.State guild, IEnumerable<long>? removed = null)
    {
        var transaction = roles.NewTransaction();
        long[] prior = [.. guild.Members.Keys.Concat(removed ?? []).Distinct()];
        // The last leaver may already be removed from the staged roster; resolve the durable actor.
        transaction.WithEconomy(EnlistDisband(guild, transaction, prior, prior.First()));
        await roles.CommitAsync(transaction, "guild/disband-recovery");
    }

    /// <summary>
    /// A guild's end, staged: its market stalls and treasury go to recovery and the given roles' views lose the guild.
    /// Shared by disbanding and by a merge, where only the members who stay behind lose it (GuildService.Merge). Returns the
    /// economy envelope, which the caller attaches last (it freezes the transaction).
    /// </summary>
    private EconomyEnvelope EnlistDisband(GuildStore.State guild, RoleItemPlanBuilder transaction, IEnumerable<long> clearViews, long actorId,
        EconomyEffect? refund = null)
    {
        var market = store.LoadMarket();
        long escrow = market.Stalls.Where(stall => stall.GuildId == guild.Id).Sum(stall => stall.RemainCount);
        if (market.Stalls.RemoveAll(stall => stall.GuildId == guild.Id) > 0) store.EnlistMarket(market, transaction);
        store.EnlistRecoverDelete(guild, transaction, escrow);
        var empty = new GuildStore.State { Id = guild.Id };
        EnlistViews(empty, transaction, clearViews);
        var actor = roles.Get(actorId)!;
        var owner = new EconomyOwner(EconomyOwnerKind.Guild, guild.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var effects = new List<EconomyEffect>();
        if (escrow > 0)
        {
            effects.Add(new(new(EconomyAssetKind.GuildResource, 3), owner, EconomyCompartment.GuildMarket,
                -escrow, EconomyLegKind.Transfer, EconomyReason.GuildResourceTransfer, 6));
            effects.Add(new(new(EconomyAssetKind.GuildResource, 3), owner, EconomyCompartment.Recovery,
                escrow, EconomyLegKind.Transfer, EconomyReason.GuildResourceTransfer, 6));
        }
        var treasury = store.Get(guild.Id)!;
        foreach (var (asset, count) in new[] { (1L, treasury.Money), (2L, treasury.Contribute),
            (3L, treasury.Materials), (4L, treasury.Reputation), (5L, treasury.AuctionMaterials) })
        {
            if (count == 0) continue;
            effects.Add(new(new(EconomyAssetKind.GuildResource, asset), owner, EconomyCompartment.GuildTreasury,
                -count, EconomyLegKind.Transfer, EconomyReason.GuildResourceTransfer, (int)asset));
            effects.Add(new(new(EconomyAssetKind.GuildResource, asset), owner, EconomyCompartment.Recovery,
                count, EconomyLegKind.Transfer, EconomyReason.GuildResourceTransfer, (int)asset));
        }
        if (refund != null) effects.Add(refund);
        return new EconomyEnvelope(Guid.NewGuid().ToString("N"), actor.Account, actor.Id,
            "guild-disband", "guild:" + guild.Id, "guild-disband:" + guild.Id, NowMs(), effects, []);
    }

    private EconomyEnvelope GuildPayment(GameSession actor, string kind, int entry, long amount)
    {
        bool currency = data.Row("ItemConfig", entry) is { } row && Ro3Emu.Server.Data.GameData.Int(row, "_iType") == 1;
        var effect = new EconomyEffect(new(currency ? EconomyAssetKind.Currency : EconomyAssetKind.Item, entry),
            new(EconomyOwnerKind.Role, actor.Role!.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            currency ? EconomyCompartment.Currency : EconomyCompartment.Inventory, -amount,
            EconomyLegKind.Sink, EconomyReason.GuildServiceCost);
        string operation = Guid.NewGuid().ToString("N");
        return new(operation, actor.Account!, actor.Role.Id, kind, kind, kind + ":" + operation, NowMs(), [effect], []);
    }
}
