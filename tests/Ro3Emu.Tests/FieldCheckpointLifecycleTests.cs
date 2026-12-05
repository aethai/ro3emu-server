using Romsg;
using Ro3Emu.LoadTest;
using Ro3Emu.Server;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Economy;
using static Ro3Emu.Tests.FieldCheckpointCrashTests;

namespace Ro3Emu.Tests;

/// <summary>
/// Stage C (chaos): a server update and a quick relog with deferred field kills in memory. Stopping the server (the
/// update's shutdown) writes them before it ends; logging out writes them before the role is let go, and logging straight
/// back in finds them in SQL and in memory, deferring again. A market operation that takes the deferred drops writes them
/// first, and a client that drops its connection again and again loses none of them.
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

    [Fact]
    public async Task AMarketOperationThatTakesDeferredDropsWritesThemFirst()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ro3emu-c4-market-" + Guid.NewGuid().ToString("N"));
        var server = await StartAsync(dir);
        try
        {
            await server.Service<FieldGainsService>().PrimedForTest;
            var catalog = EconomyCatalog.Load(SyntheticData.Dir);
            var s = server.Session(await server.InWorldAsync("Market"));
            long role = s.Role!.Id;
            await BarrierAsync(server, s);
            int baseline = DurableStack(server, role);
            var opening = S3EconomyReader.Read(dir, catalog);
            for (int i = 0; i < Kills; i++) await KillAsync(server, s);
            int taken = baseline + 1; // more than SQL holds until the kills are written

            var store = server.Service<MarketStore>();
            Assert.Equal(0, await server.OnLoopAsync(() => store.RunAsync(s, tx =>
            {
                MarketFixtureEconomy.Edit(tx, tx.Role(role), p => p.Items.Single(i => i.Entry == Consumable).Stack -= taken);
                return 0;
            })));

            Assert.Equal(1, Receipts(server, EconomyMutation.FieldCheckpoint));
            Assert.Equal(baseline + Kills * PerKill - taken, DurableStack(server, role));
            Assert.Equal(baseline + Kills * PerKill - taken, await server.OnLoopAsync(() => Task.FromResult(Stack(s))));
            Assert.False(await server.OnLoopAsync(() => Task.FromResult(s.FieldGains is { Dirty: true })));
            AssertBalancesExact(opening, S3EconomyReader.Read(dir, catalog), dir, catalog);
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task DroppingTheConnectionAgainAndAgainLosesNoDeferredKill()
    {
        const int Drops = 4;
        string dir = Path.Combine(Path.GetTempPath(), "ro3emu-c4-storm-" + Guid.NewGuid().ToString("N"));
        var server = await StartAsync(dir);
        try
        {
            await server.Service<FieldGainsService>().PrimedForTest;
            var catalog = EconomyCatalog.Load(SyntheticData.Dir);
            var bot = await server.InWorldAsync("Storm");
            // The synthetic starter gear has no EquipConfig row, so the first relog writes its appraisal flag
            // (MigrateEquipmentInstances) outside the ledger; the ledger is checked from after that.
            await bot.DisposeAsync();
            bot = await server.InWorldAsync("Storm", create: false);
            var s = server.Session(bot);
            long role = s.Role!.Id;
            await BarrierAsync(server, s);
            int baseline = DurableStack(server, role);
            var opening = S3EconomyReader.Read(dir, catalog);
            for (int drop = 1; drop <= Drops; drop++)
            {
                for (int i = 0; i < Kills; i++) await KillAsync(server, s);
                await bot.DisposeAsync(); // the socket closes without a logout
                bot = await server.InWorldAsync("Storm", create: false);
                s = server.Session(bot);
                Assert.Equal(baseline + drop * Kills * PerKill, DurableStack(server, role));
                Assert.Equal(baseline + drop * Kills * PerKill, await server.OnLoopAsync(() => Task.FromResult(Stack(s))));
            }
            await bot.DisposeAsync();
            Assert.Equal(Drops, Receipts(server, EconomyMutation.FieldCheckpoint));
            AssertExact(opening, S3EconomyReader.Read(dir, catalog), dir, catalog);
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Every asset balances to the unit and nothing is corrupt. The checker follows a role's EXP only across reward
    /// receipts: a market receipt also writes the role's progress (its currencies), so the EXP chain after it is
    /// reported as not covered, as it is for a shop purchase after a kill.
    /// </summary>
    private static void AssertBalancesExact(EconomySnapshot opening, EconomySnapshot closing, string dir, EconomyCatalog catalog)
    {
        var ledger = S3EconomyReader.ReadLedger(dir, catalog, opening, closing)!;
        Assert.True(ledger.CompleteHistory, string.Join("; ", ledger.Issues.Select(x => x.Detail)));
        var check = EconomyExactnessChecker.Check(opening, closing, ledger);
        var unexpected = check.Issues.Where(x => x.Kind != EconomyIssueKind.Coverage || !x.Key.StartsWith("progress/", StringComparison.Ordinal));
        Assert.True(!unexpected.Any(), string.Join("; ", unexpected.Select(x => x.Kind + " " + x.Key + " " + x.Detail)));
        Assert.All(check.Assets, x => { Assert.Equal("0", x.Residual); Assert.Equal("0", x.LegResidual); });
    }
}
