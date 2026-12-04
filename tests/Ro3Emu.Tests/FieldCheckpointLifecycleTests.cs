using Romsg;
using Ro3Emu.Server;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Economy;
using static Ro3Emu.Tests.FieldCheckpointCrashTests;

namespace Ro3Emu.Tests;

/// <summary>
/// Stage C (chaos): a server update and a quick relog with deferred field kills in memory. Stopping the server (the
/// update's shutdown) writes them before it ends; logging out writes them before the role is let go, and logging straight
/// back in finds them in SQL and in memory, deferring again.
/// </summary>
public sealed class FieldCheckpointLifecycleTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task StoppingTheServerWritesDeferredKillsBeforeItEnds()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ro3emu-c4-drain-" + Guid.NewGuid().ToString("N"));
        TestServer? server = null;
        try
        {
            server = await StartAsync(dir);
            await server.Service<FieldGainsService>().PrimedForTest;
            var s = server.Session(await server.InWorldAsync("Drain"));
            long role = s.Role!.Id;
            await BarrierAsync(server, s);
            int baseline = DurableStack(server, role);
            for (int i = 0; i < Kills; i++) await KillAsync(server, s);
            Assert.Equal(baseline, DurableStack(server, role));

            await server.DisposeAsync(); // the host's graceful stop, as for an update
            server = await StartAsync(dir);
            Assert.Equal(baseline + Kills * PerKill, DurableStack(server, role));
            Assert.Equal(1, Receipts(server, EconomyMutation.FieldCheckpoint));
        }
        finally
        {
            if (server != null) await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task LoggingOutAndStraightBackInKeepsTheDeferredKills()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ro3emu-c4-relog-" + Guid.NewGuid().ToString("N"));
        var server = await StartAsync(dir);
        try
        {
            await server.Service<FieldGainsService>().PrimedForTest;
            await using var bot = await server.InWorldAsync("Relog");
            var s = server.Session(bot);
            long role = s.Role!.Id;
            await BarrierAsync(server, s);
            int baseline = DurableStack(server, role);
            for (int i = 0; i < Kills; i++) await KillAsync(server, s);

            await bot.SendGameAsync(MsgId.Logout, new LogoutReq());
            await bot.Inbox.WaitAsync(e => e.IsGame(MsgId.Logout), Wait);
            var again = server.Session(await server.InWorldAsync("Relog", create: false));
            Assert.Equal(baseline + Kills * PerKill, DurableStack(server, role));
            Assert.Equal(baseline + Kills * PerKill, await server.OnLoopAsync(() => Task.FromResult(Stack(again))));
            Assert.Equal(1, Receipts(server, EconomyMutation.FieldCheckpoint));

            await KillAsync(server, again);
            Assert.True(await server.OnLoopAsync(() => Task.FromResult(again.FieldGains is { Dirty: true, Kills: 1 })));
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
