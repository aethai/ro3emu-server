using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

/// <summary>
/// A request that can move its sender to another scene (30012, 30016, 30131). Leaving an ordinary map changes only the
/// sender, so it takes the role's admission. Leaving an instance, a territory battle or a dungeon attempt runs that
/// content's own leave through SceneService.Leaving, which reserves its room and every participant (timed battles,
/// festival rounds, a dungeon's defeat), so it keeps the realm. The test runs again under the role admission, because a
/// queued request can enter an instance meanwhile, and a role admission cannot grow into the realm.
/// </summary>
internal static class SceneLeaveAdmission
{
    internal static async Task RunAsync(GameSession session, string origin, Func<Task> work)
    {
        if (session.Owners is not { } owners) { await work(); return; }
        if (session.Role is not { } role) return;
        bool done = false;
        if (FieldLeave(session))
            await owners.RunSessionAsync(origin, [ReservationKey.Role(role.Id)], session, async () =>
            {
                if (!FieldLeave(session)) return;
                done = true;
                await work();
            });
        if (!done) await owners.RunSessionAsync(origin, [ReservationKey.Realm], session, work);
    }

    /// <summary>No leave hook reserves beyond the sender: not in an instance, a territory battle or a dungeon attempt.</summary>
    internal static bool FieldLeave(GameSession session) =>
        session.InstanceId == 0 && session.Instances.TerritoryBattle == null && session.DungeonAttempt == null;
}
