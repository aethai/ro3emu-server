using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>Kill bag syncs wait for a pause in the fight (KillBagSync, ServerOptions.KillBagSyncMs / KillBagSyncMaxMs, #708).</summary>
public sealed class KillBagSyncTests
{
    private static Role Farmer() => new(1, "acc", 1, "Farmer", 1, 1000, 1, 0, 0, 0, 10111, 0, 0, 0, 0);

    private static KillBagSync Sync(Microsoft.Extensions.Time.Testing.FakeTimeProvider clock, int quietMs = 2000, int maxMs = 15000) =>
        new(Options.Create(new ServerOptions { KillBagSyncMs = quietMs, KillBagSyncMaxMs = maxMs }), null!,
            new GameLoop(Microsoft.Extensions.Logging.Abstractions.NullLogger<GameLoop>.Instance), clock);

    [Fact]
    public void KillsAreHeldUntilAPauseAndAnyOtherSyncReleasesThem()
    {
        var clock = TestServer.CreateFakeClock();
        var sync = Sync(clock);
        var player = new GameSession(null!, null!) { Role = Farmer() };
        Assert.True(sync.Defer(player)); // even the first kill waits: no stall at the start of a fight
        clock.Advance(TimeSpan.FromMilliseconds(800));
        Assert.True(sync.Defer(player));
        sync.Tick(default); // 800 ms after the last kill: still held
        Assert.Equal(1, sync.HeldCount);
        sync.Sent(player); // another bag change (use, buy, gear drop) sent everything
        Assert.Equal(0, sync.HeldCount);
        Assert.True(sync.Defer(player)); // a new hold starts
    }

    [Fact]
    public void ARoleThatLeftIsDroppedWithoutASync()
    {
        var clock = TestServer.CreateFakeClock();
        var sync = Sync(clock);
        var player = new GameSession(null!, null!) { Role = Farmer() };
        Assert.True(sync.Defer(player));
        player.Role = null; // logged out: the next login sends the whole bag
        clock.Advance(TimeSpan.FromSeconds(3));
        sync.Tick(default);
        Assert.Equal(0, sync.HeldCount);
    }

    [Fact]
    public void ConcurrentTransfersToOneOwnerPreserveHoldsUntilThatOwnerDropsThem()
    {
        using var loop = new GameLoop(Microsoft.Extensions.Logging.Abstractions.NullLogger<GameLoop>.Instance);
        _ = new LoopShards(loop, Options.Create(new ServerOptions { Loops = { MapLoops = 4, Threads = true } }));
        var sync = new KillBagSync(Options.Create(new ServerOptions { KillBagSyncMs = 2000 }), null!, loop, TestServer.CreateFakeClock());
        var players = Enumerable.Range(0, 512).Select(i => new GameSession(null!, null!)
        {
            Role = Farmer(), ArrivalShard = 1 + i % 4
        }).ToArray();
        foreach (var player in players) Assert.True(sync.Defer(player));
        for (int id = 1; id <= 4; id++) sync.Tick(default, new ShardView(id));
        foreach (var player in players) player.ArrivalShard = 4;
        Parallel.For(1, 5, id => sync.Tick(default, new ShardView(id)));
        Assert.Equal(players.Length, sync.HeldCount);
        sync.Tick(default, new ShardView(4));
        Assert.Equal(players.Length, sync.HeldCount);
        foreach (var player in players) player.Role = null;
        sync.Tick(default, new ShardView(4));
        Assert.Equal(0, sync.HeldCount);
    }

    [Fact]
    public void ZeroTurnsHoldingOff()
    {
        var sync = Sync(TestServer.CreateFakeClock(), quietMs: 0);
        var player = new GameSession(null!, null!) { Role = Farmer() };
        Assert.False(sync.Defer(player));
        Assert.Equal(0, sync.HeldCount);
    }
}
