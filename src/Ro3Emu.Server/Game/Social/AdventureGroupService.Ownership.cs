using System.Globalization;
using Romsg;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

/// <summary>
/// What a group request reserves instead of the realm. A group's aggregate is one entity ("adventure_group", the key
/// <see cref="Accounts.Persistence.AdventureGroupSavePlan"/> writes); a request reserves the sender, the roles it names,
/// the groups those roles belong to and the groups it names. A request that may admit a role also reserves every group
/// one of those roles applied to (the admission withdraws those applications). The keys are read before the wait and
/// again after it: when a group changed hands meanwhile the request waits again with the new keys, and after
/// <see cref="ScopeAttempts"/> tries it takes the realm. The creation ritual (party, room, the other members' quests)
/// keeps the realm: 34006 and 34014 stay on the default admission, and 34015 / 34016 / 34021 take the realm while the
/// group's ritual runs.
/// </summary>
public sealed partial class AdventureGroupService
{
    private const string GroupEntity = "adventure_group";
    private const int ScopeAttempts = 8;

    private static ReservationKey GroupKey(long id) =>
        ReservationKey.Entity(GroupEntity, id.ToString(CultureInfo.InvariantCulture));

    private ReservationKey[] GroupKeys(GameSession s, IEnumerable<long> roles, IEnumerable<long> groups, bool applications = false)
    {
        long[] ids = [.. roles.Prepend(s.Role?.Id ?? 0).Where(id => id > 0).Distinct()];
        var groupIds = groups.Concat(ids.Select(id => _store.ForRole(id)?.Id ?? 0));
        if (applications)
            groupIds = groupIds.Concat(_store.List().Where(g => ids.Any(g.Applications.ContainsKey)).Select(g => g.Id));
        return [.. ids.Select(id => ReservationKey.Role(id)), .. groupIds.Where(id => id > 0).Distinct().Order().Select(GroupKey)];
    }

    /// <summary>The ritual steps: the realm while the sender's group holds a ritual room, else the group request keys.</summary>
    private ReservationKey[] RitualKeys(GameSession s) =>
        Own(s) is { } g && RitualOf(g.Id) != null ? [ReservationKey.Realm] : GroupKeys(s, [], []);

    private long InviteGroup(long token) => _invites.TryGetValue(token, out var invite) ? invite.Group : 0;

    private async Task RunGroupAsync(GameSession s, string origin, Func<ReservationKey[]> keys, Func<Task> work)
    {
        var owners = _loop.Owners;
        if (owners == null || owners.Current is { RuntimeOnly: false }) { await work(); return; }
        for (int attempt = 0; ; attempt++)
        {
            bool narrow = attempt < ScopeAttempts, stale = false;
            await owners.RunSessionAsync("advguild/" + origin, narrow ? keys() : [ReservationKey.Realm], s, async () =>
            {
                if (narrow && !owners.Reservations.Covers(owners.Current!.Operation, keys())) { stale = true; return; }
                await work();
            });
            if (!stale) return;
        }
    }

    public Task CreateAsync(GameSession s, CreateAdventureGroupReq req) =>
        RunGroupAsync(s, "create", () => GroupKeys(s, [], [], applications: true), () => CreateCoreAsync(s, req));

    public Task DeleteAsync(GameSession s) => RunGroupAsync(s, "delete", () => GroupKeys(s, [], []), () => DeleteCoreAsync(s));

    public Task HelperOpeAsync(GameSession s, HelperAdventureGroupApplyerOpeReq req) =>
        RunGroupAsync(s, "helper", () => GroupKeys(s, [req.TargetPlayerid], [req.AdventureGroupId], applications: true),
            () => HelperOpeCoreAsync(s, req));

    public Task NormalOpeAsync(GameSession s, NormalAdventureGroupOpeReq req)
    {
        var data = req.Opedata ?? new NormalOpeData();
        return RunGroupAsync(s, "member",
            () => GroupKeys(s, [data.InvitedPlayerId], [data.AdventureId, InviteGroup(data.InviteToken)], applications: true),
            () => NormalOpeCoreAsync(s, req));
    }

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
