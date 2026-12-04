using Microsoft.Extensions.Options;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Holds back the bag sync (5009 DBITEMSINFO) of kills while the player keeps killing (inferred; server tuning). The
/// client runs its bag-change listeners on every 5009 (red dots, function unlock checks, item lookups: about 100 ms in
/// one frame), so one 5009 per kill froze the game once per kill while farming (#708).
/// <list type="bullet">
/// <item>A kill reward that only adds to currencies and existing stacks, and the Pass EXP that comes with the kill
/// (ActivityPassService), send no 5009 at once: one 5009 with everything goes out when the player has not killed for
/// <see cref="ServerOptions.KillBagSyncMs"/>, and at the latest <see cref="ServerOptions.KillBagSyncMaxMs"/> after the
/// first held kill.</item>
/// <item>A kill that creates a new item instance (a gear drop: the quick-equip offer needs it in the bag) and every other
/// bag change still sync at once, and carry what was held (<see cref="Sent"/>).</item>
/// <item>The reward pop-ups (31322) and EXP (5066) are not held. KillBagSyncMs 0 turns this off: one 5009 per kill.</item>
/// </list>
/// </summary>
public sealed class KillBagSync(IOptions<ServerOptions> options, CharacterService character, GameLoop loop, TimeProvider clock)
    : IGameTicker
{
    private sealed class Held
    {
        public required long RoleId;
        public long FirstKill, LastKill;
    }

    private readonly Dictionary<GameSession, Held> _held = [];
    private readonly List<(GameSession Session, long RoleId)> _due = [];

    private long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>True when this kill's 5009 is held for later: the caller sends none now. On the game loop.</summary>
    public bool Defer(GameSession session)
    {
        if (options.Value.KillBagSyncMs <= 0 || session.Role is not { } role) return false;
        long now = Now;
        lock (_held)
        {
            // By id: a career change replaces the session's Role record but keeps the character.
            if (!_held.TryGetValue(session, out var held) || held.RoleId != role.Id)
                _held[session] = held = new Held { RoleId = role.Id, FirstKill = now };
            held.LastKill = now;
        }
        return true;
    }

    /// <summary>Any 5009 sends the whole current bag (CharacterService.SyncItemsAsync): what was held is in it.</summary>
    public void Sent(GameSession session)
    {
        lock (_held) _held.Remove(session);
    }

    public void Tick(GameTime time)
    {
        long now = Now, quiet = options.Value.KillBagSyncMs, max = Math.Max(options.Value.KillBagSyncMaxMs, quiet);
        lock (_held)
        {
            if (_held.Count == 0) return;
            foreach (var (session, held) in _held)
            {
                bool left = session.Role?.Id != held.RoleId;
                // In reconnect grace an increment would go out on the lost transport yet count as sent (Synced): keep
                // holding until the client is back.
                if (!left && (session.TransportLost || !session.ReceivesMessages)) continue;
                if (left || now >= Math.Min(held.LastKill + quiet, held.FirstKill + max)) _due.Add((session, held.RoleId));
            }
            foreach (var (session, _) in _due) _held.Remove(session);
        }
        // The role left or switched: its next login sends the whole bag.
        foreach (var (session, roleId) in _due)
            if (session.Role?.Id == roleId) loop.PostOwned(session, () => FlushAsync(session, roleId), "kill bag sync");
        _due.Clear();
    }

    /// <summary>The sessions holding a kill's bag sync (tests).</summary>
    internal int HeldCount
    {
        get { lock (_held) return _held.Count; }
    }

    private async Task FlushAsync(GameSession session, long roleId)
    {
        using var held = await CharacterService.LockAsync(session, flush: false); // a 5009 of what memory holds
        lock (_held)
        {
            if (_held.ContainsKey(session)) return; // a new hold flushes later and carries this one
        }
        if (session.Role?.Id != roleId || session.Progress == null) return;
        await character.SyncItemsAsync(session);
    }
}
