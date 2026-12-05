using Microsoft.Extensions.Logging.Abstractions;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Micro;

namespace Ro3Emu.Tests;

/// <summary>
/// The account transition of a connection lives in its registry (SessionRegistry.SignInAsync, MicroSessions.SignIn):
/// a sign-in binds and indexes the account; another account on the same connection leaves no key of the first one,
/// and a game connection with a role in the world keeps its account. No client data needed.
/// </summary>
public sealed class SessionIdentityTests
{
    private static SessionRegistry Registry() => new(NullLogger<SessionRegistry>.Instance);
    private static GameSession Game() => new(null!, null!);
    private static Role RoleOf(string account) => new(100001, account, 1, "Hero", 1, 1000, 1, 0, 0, 0, 10111, 0, 0, 0, 0);

    [Fact]
    public async Task AFirstSignInBindsAndRegistersTheAccount()
    {
        var registry = Registry();
        var session = Game();
        Assert.True(await registry.SignInAsync(session, "alice", register: true));
        Assert.Equal("alice", session.Account);
        Assert.Same(session, Assert.Single(registry.All()));
        Assert.True(registry.IsWinner(session));
    }

    [Fact]
    public async Task AnotherAccountOnTheSameConnectionLeavesNoKeyOfTheFirst()
    {
        var registry = Registry();
        var session = Game();
        await registry.SignInAsync(session, "alice", register: true);
        Assert.True(await registry.SignInAsync(session, "bob", register: true));
        Assert.Equal("bob", session.Account);
        Assert.Same(session, Assert.Single(registry.All())); // one entry, under bob
        registry.Unregister(session);
        Assert.Empty(registry.All()); // nothing left under alice either

        // alice signs in again elsewhere: a fresh session, not a stale key pointing at bob's.
        var again = Game();
        await registry.SignInAsync(again, "alice", register: true);
        Assert.Same(again, Assert.Single(registry.All()));
        Assert.True(registry.IsWinner(again));
    }

    [Fact]
    public async Task AConnectionWithARoleInTheWorldKeepsItsAccount()
    {
        var registry = Registry();
        var session = Game();
        await registry.SignInAsync(session, "alice", register: true);
        session.Role = RoleOf("alice");
        Assert.False(await registry.SignInAsync(session, "bob", register: true));
        Assert.Equal("alice", session.Account);
        Assert.Same(session, Assert.Single(registry.All()));
        Assert.True(registry.IsWinner(session));
    }

    [Fact]
    public async Task TheSameAccountAgainKeepsItsRegistration()
    {
        var registry = Registry();
        var session = Game();
        await registry.SignInAsync(session, "alice", register: true);
        session.Role = RoleOf("alice");
        Assert.True(await registry.SignInAsync(session, "alice", register: false)); // SwitchToAccount: back to the role screen
        Assert.Same(session, Assert.Single(registry.All()));
    }

    [Fact]
    public async Task ByRoleAndByAccountTrackLiveSessionsInConstantTime()
    {
        var registry = Registry();
        var session = Game();
        var role = RoleOf("alice");
        await registry.SignInAsync(session, "alice", register: true);
        Assert.Same(session, registry.ByAccount("alice"));
        Assert.Null(registry.ByAccount("bob"));
        Assert.Null(registry.ByRole(role.Id));

        session.Role = role;
        Assert.Same(session, registry.ByRole(role.Id));

        session.Role = null;
        Assert.Null(registry.ByRole(role.Id));

        session.Role = role;
        registry.Unregister(session);
        Assert.Null(registry.ByRole(role.Id));
        Assert.Null(registry.ByAccount("alice"));
    }

    [Fact]
    public async Task DisplacedSessionClearsByRoleAndLateUnregisterNeverDropsNewerSession()
    {
        var registry = Registry();
        var older = Game();
        var newer = Game();
        var roleA = RoleOf("alice");
        var roleB = new Role(100002, "alice", 1, "Alt", 1, 1000, 1, 0, 0, 0, 10111, 0, 0, 0, 0);

        await registry.SignInAsync(older, "alice", register: true);
        older.Role = roleA;
        Assert.Same(older, registry.ByRole(roleA.Id));

        // Relogin displaces the older session: its stale role must vanish from ByRole immediately even if older.Role stays set.
        await registry.SignInAsync(newer, "alice", register: true);
        Assert.Same(newer, registry.ByAccount("alice"));
        Assert.Null(registry.ByRole(roleA.Id));
        Assert.Null(older.Registry);

        // Selecting a different role on the newer session must not resurrect roleA; older's late Unregister must not drop newer.
        newer.Role = roleB;
        Assert.Same(newer, registry.ByRole(roleB.Id));
        Assert.Null(registry.ByRole(roleA.Id));

        registry.Unregister(older);
        Assert.Same(newer, registry.ByAccount("alice"));
        Assert.Same(newer, registry.ByRole(roleB.Id));
        Assert.Null(registry.ByRole(roleA.Id));

        // If the newer session takes over the same role, older's late Unregister still keeps newer bound.
        newer.Role = roleA;
        Assert.Same(newer, registry.ByRole(roleA.Id));
        registry.Unregister(older);
        Assert.Same(newer, registry.ByRole(roleA.Id));
    }

    [Fact]
    public async Task BroadcastSkipsNonMatchingSessions()
    {
        var registry = Registry();
        var session = Game();
        await registry.SignInAsync(session, "alice", register: true);

        // No matching sessions: returns cleanly without touching Channel.
        await registry.BroadcastAsync(30001, new Phonest.Proto.DisconnectClientInfo(), _ => false);
    }

    [Fact]
    public void SessionSlotStoresAndClearsRoleScopedState()
    {
        var roleSlot = new SessionSlot<List<int>>(clearOnRoleReset: true);
        var connSlot = new SessionSlot<List<string>>(clearOnRoleReset: false);
        var session = Game();

        Assert.Null(session.GetSlot(roleSlot));
        session.GetOrCreateSlot(roleSlot).Add(42);
        session.GetOrCreateSlot(connSlot).Add("keep");
        Assert.Equal([42], session.GetSlot(roleSlot));
        Assert.Equal(["keep"], session.GetSlot(connSlot));

        session.ClearRoleLoadState();
        Assert.Null(session.GetSlot(roleSlot));
        Assert.Equal(["keep"], session.GetSlot(connSlot));
    }

    [Fact]
    public void SessionSetAddsOnceRemovesOnceAndFollowsItsSlotOnRoleReset()
    {
        var roleSet = new SessionSet(new SessionSlot<object>());
        var connSet = new SessionSet(new SessionSlot<object>(clearOnRoleReset: false));
        var session = Game();

        Assert.False(roleSet.Contains(session));
        Assert.True(roleSet.Add(session));
        Assert.False(roleSet.Add(session));
        Assert.True(roleSet.Contains(session));
        Assert.True(roleSet.Remove(session));
        Assert.False(roleSet.Remove(session));
        Assert.False(roleSet.Contains(session));

        roleSet.Add(session);
        connSet.Add(session);
        session.ClearRoleLoadState();
        Assert.False(roleSet.Contains(session));
        Assert.True(connSet.Contains(session));
    }

    [Fact]
    public void AMicroConnectionThatChangesAccountStopsReceivingTheFirstOnesPushes()
    {
        var micro = new MicroSessions(NullLogger<MicroSessions>.Instance);
        var session = new MicroSession(null!, 1);
        micro.SignIn(session, "alice");
        Assert.Same(session, micro.For("alice"));
        micro.SignIn(session, "bob");
        Assert.Equal("bob", session.Account);
        Assert.Same(session, micro.For("bob"));
        Assert.Null(micro.For("alice"));
    }

    [Fact]
    public void ANewerMicroConnectionOfTheAccountTakesItsPushesAndTheOlderOneCannotDropIt()
    {
        var micro = new MicroSessions(NullLogger<MicroSessions>.Instance);
        var older = new MicroSession(null!, 1);
        var newer = new MicroSession(null!, 2);
        micro.SignIn(older, "alice");
        micro.SignIn(newer, "alice");
        Assert.Same(newer, micro.For("alice"));
        micro.SignIn(older, "bob"); // the older connection moves on: alice's key is the newer one's, it stays
        Assert.Same(newer, micro.For("alice"));
        micro.Remove(older);
        Assert.Same(newer, micro.For("alice"));
    }
}
