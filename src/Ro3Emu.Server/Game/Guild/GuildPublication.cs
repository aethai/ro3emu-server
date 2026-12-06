using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The guild keys of what every scene load and exit of a role publishes (its online state and scene guild id). A role
/// without a guild needs only its own key: every join reserves it too, so the guild catalog's key (the world's, taken
/// from a map's loop at every login and logout, stage E1) protects nothing more. The callers admit again when the
/// membership changed while they waited.
/// </summary>
internal static class GuildPublication
{
    /// <summary>No role (it left while the publication waited): nothing to publish, no key.</summary>
    internal static ReservationKey[] Keys(GuildService guilds, GameSession s) =>
        s.Role is not { } role ? [] : guilds.Own(s) == null ? [ReservationKey.Role(role.Id)] : guilds.OwnGuildKeys(s);

    /// <summary>A role without a guild whose own key the running operation holds: it has nothing to publish to a guild
    /// and no join can change that, so the publication takes no guild scope.</summary>
    internal static bool Skips(GuildService guilds, GameSession s) =>
        s.Role is { } role && guilds.Own(s) == null && s.Owners is { Current: { RuntimeOnly: false } running } owners
        && owners.Reservations.Covers(running.Operation, [ReservationKey.Role(role.Id)]);
}
