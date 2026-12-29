using Google.Protobuf;
using Phonest.Proto;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Game-gate sessions by account. One live session per account: a new login closes the old connection with a
/// DisconnectClientInfo (the client shows "logged in elsewhere" style kick), like the original server's replace kick.
/// </summary>
public sealed class SessionRegistry(ILogger<SessionRegistry> log, Ownership.OwnerRegistry? owners = null,
    Ownership.RoleHandover? handover = null, LoopShards? shards = null)
{
    /// <summary>Phonest DisconnectClientReason BE_KICKED; the client then calls onKick and shows its dialog.</summary>
    internal const int ReasonKicked = 21;

    private readonly object _sync = new();
    private readonly Dictionary<string, GameSession> _byAccount = new(StringComparer.Ordinal);
    private readonly Dictionary<long, GameSession> _byRole = [];
    private readonly Dictionary<string, long> _generations = new(StringComparer.Ordinal);
    /// <summary>Copy-on-write snapshot for <see cref="All"/>: tickers enumerate it many times a second; it changes
    /// only on (un)registration.</summary>
    private volatile GameSession[] _snapshot = [], _players = [];
    private volatile HashSet<GameSession> _members = new(ReferenceEqualityComparer.Instance);
    internal Action<GameSession>? UnregisteredForTest { get; set; }

    /// <summary>
    /// The one account transition of a game connection; nothing else sets <see cref="GameSession.Account"/>. The first
    /// sign-in binds the account (and registers the session for a new connection). Another account on the same
    /// connection first drops the old account's key, so no key of it keeps pointing here, and is refused (false) while a
    /// role of the old account is selected: that role's world state belongs to the old account.
    /// </summary>
    public async Task<bool> SignInAsync(GameSession session, string account, bool register)
    {
        if (session.Account != null && !string.Equals(session.Account, account, StringComparison.Ordinal))
        {
            if (session.Role != null) return false;
            Unregister(session);
        }
        session.Account = account;
        if (register) await RegisterAsync(session);
        return true;
    }

    public async Task RegisterAsync(GameSession session)
    {
        owners?.AssertLoop();
        session.Owners = owners;
        session.Shards = shards is { Enabled: true } ? shards : null;
        if (session.Shards != null) shards!.Sessions ??= ByRole;
        GameSession? previous;
        lock (_sync)
        {
            _byAccount.TryGetValue(session.Account!, out previous);
            if (previous != null && previous != session)
            {
                if (previous.Role is { } previousRole && _byRole.TryGetValue(previousRole.Id, out var holder)
                    && ReferenceEquals(holder, previous))
                    _byRole.Remove(previousRole.Id);
                if (ReferenceEquals(previous.Registry, this)) previous.Registry = null;
            }
            _generations.TryGetValue(session.Account!, out long generation);
            session.AccountGeneration = checked(generation + 1);
            _generations[session.Account!] = session.AccountGeneration;
            _byAccount[session.Account!] = session;
            session.Registry = this;
            if (session.Role is { } role) _byRole[role.Id] = session;
            Publish();
        }
        if (previous == null || previous == session) return;
        // Claim the newest account generation before any kick send or old cleanup can suspend.
        Task oldHandover = handover?.Begin(previous) ?? Task.CompletedTask;
        if ((!oldHandover.IsCompleted || !previous.PredecessorFence.IsCompleted) && owners != null)
            owners.CountHandoverConflict();
        session.PredecessorFence = Task.WhenAll(previous.PredecessorFence, oldHandover);
        log.LogInformation("{Account} logged in again; closing the older connection {Remote}", session.Account, previous.Channel?.Remote);
        if (previous.Channel == null) return;
        if (previous.ReceivesMessages)
        {
            try
            {
                await previous.Channel.SendAsync(GameGateServer.DisconnectClient, new DisconnectClientInfo { Reason = ReasonKicked });
            }
            catch (Exception e) { log.LogWarning(e, "Optional replacement kick notice failed for {Account}", session.Account); }
        }
        try { await previous.Channel.DisposeAsync(); }
        catch (Exception e) { log.LogWarning(e, "Old connection close failed for {Account}; handover remains active", session.Account); }
    }

    public bool IsWinner(GameSession session)
    {
        owners?.AssertLoop();
        lock (_sync)
            return session.Account != null && _byAccount.TryGetValue(session.Account, out var current) &&
                ReferenceEquals(current, session) && _generations[session.Account] == session.AccountGeneration;
    }

    public void Unregister(GameSession session)
    {
        lock (_sync)
        {
            if (session.Role is { } role && _byRole.TryGetValue(role.Id, out var byRole) && ReferenceEquals(byRole, session))
                _byRole.Remove(role.Id);
            if (ReferenceEquals(session.Registry, this)) session.Registry = null;
            if (session.Account != null && _byAccount.TryGetValue(session.Account, out var current) && current == session)
            {
                _byAccount.Remove(session.Account);
                Publish();
                UnregisteredForTest?.Invoke(session);
            }
        }
    }

    internal void RoleBound(GameSession session, long oldRoleId, long newRoleId)
    {
        lock (_sync)
        {
            if (oldRoleId != 0 && _byRole.TryGetValue(oldRoleId, out var prev) && ReferenceEquals(prev, session))
                _byRole.Remove(oldRoleId);
            if (newRoleId != 0 && ReferenceEquals(session.Registry, this))
                _byRole[newRoleId] = session;
        }
    }

    /// <summary>O(1) lookup of an online session by its currently selected role id.</summary>
    public GameSession? ByRole(long roleId)
    {
        if (roleId == 0) return null;
        lock (_sync)
            return _byRole.TryGetValue(roleId, out var s) && s.Role?.Id == roleId ? s : null;
    }

    /// <summary>Extend a caller-owned observer list with online members from the same runtime scene.
    /// Look up the entire roster under one registry lock, without sending anything under the lock.</summary>
    internal void AppendSceneMembers(List<GameSession> viewers, IReadOnlyList<long> members, long self, long scene)
    {
        lock (_sync)
        {
            for (int i = 0; i < members.Count; i++)
            {
                long id = members[i];
                if (id == self || !_byRole.TryGetValue(id, out var mate) || mate.Role?.Id != id
                    || mate.WorldScene != scene || mate.SceneLoading || viewers.Contains(mate)) continue;
                viewers.Add(mate);
            }
        }
    }

    /// <summary>O(1) lookup of an online session by its signed-in account name.</summary>
    public GameSession? ByAccount(string? account)
    {
        if (string.IsNullOrEmpty(account)) return null;
        lock (_sync)
            return _byAccount.TryGetValue(account, out var s) && string.Equals(s.Account, account, StringComparison.Ordinal) ? s : null;
    }

    /// <summary>Serializes a message once and sends it to every registered session matching <paramref name="predicate"/>.</summary>
    public async Task BroadcastAsync(uint msgId, IMessage body, Func<GameSession, bool>? predicate = null)
    {
        var prepared = new PreparedMessage(msgId, body);
        foreach (var session in _snapshot)
        {
            if (predicate != null && !predicate(session)) continue;
            try { await session.SendPreparedAsync(prepared); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    /// <summary>The registered sessions; an immutable snapshot (callers must not cast and mutate it).</summary>
    public IReadOnlyList<GameSession> All() => _snapshot;

    /// <summary>The registered sessions of real players, without in-process bots: the realm's per-player persistence and
    /// bookkeeping tickers walk these, so bots never write or recompute saved state. Same snapshot rules as <see cref="All"/>.</summary>
    public IReadOnlyList<GameSession> Players() => _players;

    /// <summary>Whether the session is registered, without walking <see cref="All"/>: combat checks this on every hit.</summary>
    public bool Contains(GameSession session) => _members.Contains(session);

    /// <summary>The registered sessions whose auto-attack targets the monster, as a copy (ending a loop changes the set). A
    /// session that left with its loop still set is dropped from the monster's set here.</summary>
    public GameSession[] AttackersOf(Maps.MonsterUnit monster)
    {
        if (monster.Attackers.Count == 0) return [];
        monster.Attackers.RemoveWhere(o => !ReferenceEquals(o.Attack?.Target, monster) || !Contains(o));
        return [.. monster.Attackers];
    }

    /// <summary>Under _sync: replaces both immutable views together.</summary>
    private void Publish()
    {
        GameSession[] all = [.. _byAccount.Values];
        _members = new HashSet<GameSession>(all, ReferenceEqualityComparer.Instance);
        _snapshot = all;
        _players = Array.FindAll(all, session => !session.IsBot);
    }
}
