using System.Globalization;
using Romsg;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

/// <summary>
/// What a group request reserves instead of the realm. A group's aggregate is one entity ("adventure_group", the key
/// <see cref="Accounts.Persistence.AdventureGroupSavePlan"/> writes); a request reserves the sender, the roles its
/// operation changes, the groups those roles belong to and the group it names. An operation that may admit a role also
/// reserves every group that role applied to (the admission withdraws those applications); a creation reserves the
/// creation key, so the AdventureGroupMaxCreateLimit count holds. The keys are read before the wait and again after it:
/// when a group changed hands meanwhile the request waits again with the new keys, and after
/// <see cref="ScopeAttempts"/> tries it takes the realm. A named role in a handover is waited for first, so the
/// request sees it offline. The creation ritual (party, room, the other members' quests) keeps the realm: 34006 and
/// 34014 stay on the default admission, and 34015 / 34016 / 34021 take the realm while the group's ritual runs.
/// </summary>
public sealed partial class AdventureGroupService
{
    private const string GroupEntity = "adventure_group";
    private const int ScopeAttempts = 8;

    private static readonly ReservationKey CreateKey = ReservationKey.Entity("adventure_group_create", "1");

    private static ReservationKey GroupKey(long id) =>
        ReservationKey.Entity(GroupEntity, id.ToString(CultureInfo.InvariantCulture));

    private ReservationKey[] GroupKeys(GameSession s, IEnumerable<long> roles, IEnumerable<long> groups, bool admits = false)
    {
        long[] ids = [.. roles.Prepend(s.Role?.Id ?? 0).Where(id => id > 0).Distinct()];
        var groupIds = groups.Concat(ids.Select(_store.GroupIdOf));
        if (admits) groupIds = groupIds.Concat(ids.SelectMany(_store.AppliedGroupIds));
        return [.. ids.Select(id => ReservationKey.Role(id)), .. groupIds.Where(id => id > 0).Distinct().Order().Select(GroupKey)];
    }

    /// <summary>34009 by operation: only what the operation reads and changes, so a field it ignores reserves nothing.</summary>
    private ReservationKey[] NormalOpeKeys(GameSession s, NormalAdventureGroupOpeReq req)
    {
        var data = req.Opedata ?? new NormalOpeData();
        return req.Tp switch
        {
            OpeType.OpeApply when data.InviteToken != 0 => GroupKeys(s, [], [InviteGroup(data.InviteToken)], admits: true),
            OpeType.OpeApply => GroupKeys(s, [], [data.AdventureId], admits: true),
            OpeType.OpeCancelApply => GroupKeys(s, [], [data.AdventureId]),
            OpeType.OpeAgreeApply => GroupKeys(s, [data.InvitedPlayerId], [], admits: true),
            OpeType.OpeKick or OpeType.OpeChangeOwner => GroupKeys(s, [data.InvitedPlayerId], []),
            _ => GroupKeys(s, [], []),
        };
    }

    /// <summary>34005 by operation.</summary>
    private ReservationKey[] HelperOpeKeys(GameSession s, HelperAdventureGroupApplyerOpeReq req) => req.Op switch
    {
        OpeType.OpeHelperApply => GroupKeys(s, [], [req.AdventureGroupId], admits: true),
        OpeType.OpeHelperCancel => GroupKeys(s, [], [req.AdventureGroupId]),
        OpeType.OpeAgree => GroupKeys(s, [req.TargetPlayerid], [], admits: true),
        OpeType.OpeKick => GroupKeys(s, [req.TargetPlayerid], []),
        _ => GroupKeys(s, [], []),
    };

    /// <summary>The ritual steps: the realm while the sender's group holds an unfinished ritual, else the group keys.</summary>
    private ReservationKey[] RitualKeys(GameSession s) =>
        Own(s) is { } g && RitualOf(g.Id) is { Step: < 3 } ? [ReservationKey.Realm] : GroupKeys(s, [], []);

    /// <summary>Item action 118: the item-use admission reserves these with the role and re-checks them after the wait.</summary>
    private ReservationKey[] ItemKeys(GameSession s) => GroupKeys(s, [], []);

    private long InviteGroup(long token) => _invites.TryGetValue(token, out var invite) ? invite.Group : 0;

    /// <summary>Owners of the reserved roles still in a handover: the request waits for them, then sees them offline.</summary>
    private static Task[] Handovers(OwnerRegistry owners, ReservationKey[] keys) =>
    [
        .. keys.Where(key => key.Kind == ReservationKind.RolePart)
            .Select(key => long.TryParse(key.Id, CultureInfo.InvariantCulture, out long id) ? owners.Cached(id) : null)
            .Where(owner => owner?.State == RoleOwnerState.Quiescing)
            .Select(owner => owner!.Detaching).OfType<Task>().Distinct(),
    ];

    private async Task RunGroupAsync(GameSession s, string origin, Func<ReservationKey[]> keys, Func<Task> work)
    {
        var owners = _loop.Owners;
        if (owners == null) { await work(); return; }
        if (owners.Current is { RuntimeOnly: false } parent)
        {
            // GM and realm timers: the caller's scope must already hold the keys.
            if (!owners.Reservations.Covers(parent.Operation, keys()))
                throw new InvalidOperationException($"Adventure group {origin} runs under {parent.Origin} without its keys.");
            await work();
            return;
        }
        // The group is a world family (stage E1.5): its request runs on the world's loop.
        await _loop.OnWorldRequestAsync(() => RunGroupScopeAsync(owners, s, origin, keys, work));
    }

    private static async Task RunGroupScopeAsync(OwnerRegistry owners, GameSession s, string origin, Func<ReservationKey[]> keys,
        Func<Task> work)
    {
        for (int attempt = 0; ;)
        {
            bool narrow = attempt < ScopeAttempts;
            var wanted = narrow ? keys() : [ReservationKey.Realm];
            if (narrow && Handovers(owners, wanted) is { Length: > 0 } pending) { await Task.WhenAll(pending); continue; }
            Task[] waiting = [];
            bool stale = false;
            await owners.RunSessionAsync("advguild/" + origin, wanted, s, async () =>
            {
                if (narrow && !owners.Reservations.Covers(owners.Current!.Operation, keys())) { stale = true; return; }
                waiting = Handovers(owners, wanted);
                if (waiting.Length == 0) await work();
            });
            if (waiting.Length > 0) { await Task.WhenAll(waiting); continue; }
            if (!stale) return;
            attempt++;
        }
    }

    public Task CreateAsync(GameSession s, CreateAdventureGroupReq req) =>
        RunGroupAsync(s, "create", () => [CreateKey, .. GroupKeys(s, [], [], admits: true)], () => CreateCoreAsync(s, req));

    public Task DeleteAsync(GameSession s) => RunGroupAsync(s, "delete", () => GroupKeys(s, [], []), () => DeleteCoreAsync(s));

    public Task HelperOpeAsync(GameSession s, HelperAdventureGroupApplyerOpeReq req) =>
        RunGroupAsync(s, "helper", () => HelperOpeKeys(s, req), () => HelperOpeCoreAsync(s, req));

    public Task NormalOpeAsync(GameSession s, NormalAdventureGroupOpeReq req) =>
        RunGroupAsync(s, "member", () => NormalOpeKeys(s, req), () => NormalOpeCoreAsync(s, req));

    public Task EditAsync(GameSession s, AdventureGroupEditReq req) =>
        RunGroupAsync(s, "edit", () => GroupKeys(s, [], []), () => EditCoreAsync(s, req));

    public Task ConveneAsync(GameSession s) => RunGroupAsync(s, "convene", () => GroupKeys(s, [], []), () => ConveneCoreAsync(s));

    public Task SelectSaplingAsync(GameSession s, SelectSaplingReq req) =>
        RunGroupAsync(s, "sapling", () => RitualKeys(s), () => SelectSaplingCoreAsync(s, req));

    public Task WaterAsync(GameSession s, WateringSaplingReq req) =>
        RunGroupAsync(s, "water", () => RitualKeys(s), () => WaterCoreAsync(s, req));

    public Task DeclareAsync(GameSession s, AdventureGroupDeclarationReq req) =>
        RunGroupAsync(s, "declare", () => RitualKeys(s), () => DeclareCoreAsync(s, req));
}
