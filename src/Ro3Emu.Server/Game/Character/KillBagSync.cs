using System.Collections.Concurrent;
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
    : IShardTicker
{
    private sealed class Held
    {
        public long RoleId;
        public long FirstKill, LastKill;
    }

    /// <summary>The held sync of a session (on the session: it follows it to another loop; a new role starts without).</summary>
    private static readonly SessionSlot<Held> HeldSlot = new();

    /// <summary>The sessions each loop checks for a held sync (a session that moved is handed to its new loop).</summary>
    private readonly ShardLocal<HashSet<GameSession>> _holding = new(loop, () => []);
    // Several lanes can hand sessions to the same owner while it is walking its set.
    // Only the owner's Tick may mutate that set, including for a newly deferred reward.
    private readonly ShardLocal<ConcurrentQueue<GameSession>> _incoming = new(loop, () => new());
    private readonly ShardLocal<List<(GameSession Session, long RoleId)>> _due = new(loop, () => []);

    private long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>True when this kill's 5009 is held for later: the caller sends none now. On the game loop.</summary>
    public bool Defer(GameSession session)
    {
        if (options.Value.KillBagSyncMs <= 0 || session.Role is not { } role) return false;
        long now = Now;
        // By id: a career change replaces the session's Role record but keeps the character.
        var held = session.GetSlot(HeldSlot);
        if (held == null || held.RoleId != role.Id)
        {
            session.SetSlot(HeldSlot, new Held { RoleId = role.Id, FirstKill = now, LastKill = now });
            loop.Shards?.Touch(session, "dirty");
            _incoming.For(session).Enqueue(session);
        }
        else held.LastKill = now;
        return true;
    }

    /// <summary>Any 5009 sends the whole current bag (CharacterService.SyncItemsAsync): what was held is in it. The loop
    /// that checks the session drops it at its next step.</summary>
    public void Sent(GameSession session) => session.SetSlot(HeldSlot, null);

    public TimeSpan Interval => TimeSpan.Zero;

    public void Tick(GameTime time) => loop.TickShards(this, time);

    public void Tick(GameTime time, ShardView shard)
    {
        var holding = _holding[shard.Shard];
        var incoming = _incoming[shard.Shard];
        while (incoming.TryDequeue(out var arrival)) holding.Add(arrival);
        if (holding.Count == 0) return;
        long now = Now, quiet = options.Value.KillBagSyncMs, max = Math.Max(options.Value.KillBagSyncMaxMs, quiet);
        var due = _due[shard.Shard];
        foreach (var session in holding)
        {
            int owner = loop.Shards?.ShardOf(session) ?? LoopShards.World;
            // Moved to another loop since the kill: that loop checks it (without this one reading it).
            if (owner != shard.Shard) { _incoming[owner].Enqueue(session); due.Add((session, -1)); continue; }
            if (session.GetSlot(HeldSlot) is not { } held) { due.Add((session, -1)); continue; }
            bool left = session.Role?.Id != held.RoleId;
            // In reconnect grace an increment would go out on the lost transport yet count as sent (Synced): keep
            // holding until the client is back.
            if (!left && (session.TransportLost || !session.ReceivesMessages)) continue;
            if (!left && now < Math.Min(held.LastKill + quiet, held.FirstKill + max)) continue;
            session.SetSlot(HeldSlot, null);
            // The role left or switched: its next login sends the whole bag.
            due.Add((session, left ? -1 : held.RoleId));
        }
        foreach (var (session, roleId) in due)
        {
            holding.Remove(session);
            if (roleId >= 0) loop.PostOwned(session, () => FlushAsync(session, roleId), "kill bag sync");
        }
        due.Clear();
    }

    /// <summary>The sessions holding a kill's bag sync (tests).</summary>
    internal int HeldCount => _holding.All.SelectMany(set => set).Concat(_incoming.All.SelectMany(queue => queue))
        .Distinct().Count(s => s.GetSlot(HeldSlot) != null);

    private async Task FlushAsync(GameSession session, long roleId)
    {
        using var held = await CharacterService.LockAsync(session, flush: false); // a 5009 of what memory holds
        if (session.GetSlot(HeldSlot) != null) return; // a new hold flushes later and carries this one
        if (session.Role?.Id != roleId || session.Progress == null) return;
        await character.SyncItemsAsync(session);
    }
}
