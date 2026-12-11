using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

/// <summary>
/// What a scene load of a role without a guild publishes (its scene guild id) needs only the role's own key: every join
/// reserves it too, so the guild catalog's key (the world's) protects nothing more.
/// </summary>
internal static class GuildPublication
{
    /// <summary>A member's scene load published to its guild (online state, scene guild id) from the world's loop once
    /// the load's map loop released the role (E-design §12); nothing once the load is stale (<paramref name="current"/>).
    /// A requester whose record changed while it waited (a job change) is admitted again.</summary>
    internal static async Task SceneLoadedAsync(GuildService guilds, GameSession s, Func<bool> current)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await guilds.RunGuildAsync(s, [], [], async () =>
                {
                    if (!current()) return;
                    await guilds.OnlineChangedCoreAsync(s, true);
                    await guilds.SceneGuildIdCoreAsync(s);
                });
                return;
            }
            catch (OperationCanceledException) when (!current() || attempt < 3) { if (!current()) return; }
        }
    }

    /// <summary>A leaving member's offline state, published from the world's loop once its handover ended (E-design §12):
    /// the role's map loop never takes the guild's keys in its cleanup. A login of the role meanwhile publishes its own.</summary>
    internal static void Offline(GuildService guilds, GameSession s)
    {
        if (s.Role is not { } role || guilds.Own(s) is not { } guild) return;
        var (handover, level, career) = (s.Owner?.Detaching, s.Progress?.Level, s.Progress?.Career);
        guilds.Loop.PostRuntimeOnWorld(async () =>
        {
            if (handover != null) try { await handover; } catch (Exception) { return; } // recovery keeps the role
            await guilds.RunGuildAsync(null, [guild.Id], [], () => guilds.RosterOnlineAsync(role.Id, level, career, false));
        }, "guild offline");
    }

    /// <summary>A role without a guild whose own key the running operation holds: it has nothing to publish to a guild
    /// and no join can change that, so the publication takes no guild scope.</summary>
    internal static bool Skips(GuildService guilds, GameSession s) =>
        s.Role is { } role && guilds.Own(s) == null && s.Owners is { Current: { RuntimeOnly: false } running } owners
        && owners.Reservations.Covers(running.Operation, [ReservationKey.Role(role.Id)]);
}
