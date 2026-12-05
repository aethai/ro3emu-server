using Romsg;
using Ro3Emu.LoadTest;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Economy;
using static Ro3Emu.Tests.FieldCheckpointCrashTests;

namespace Ro3Emu.Tests;

/// <summary>
/// Stage C (chaos): a server update and a quick relog with deferred field kills in memory. Stopping the server (the
/// update's shutdown) writes them before it ends; logging out writes them before the role is let go, and logging straight
/// back in finds them in SQL and in memory, deferring again. A market operation that takes the deferred drops writes them
/// first, for both players, and a client that drops its connection again and again loses none of them.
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
    public async Task AMarketHandoffOfDeferredDropsWritesBothJournalsFirst()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ro3emu-c4-market-" + Guid.NewGuid().ToString("N"));
        var server = await StartAsync(dir);
        try
        {
            await server.Service<FieldGainsService>().PrimedForTest;
            var catalog = EconomyCatalog.Load(SyntheticData.Dir);
            var seller = server.Session(await server.InWorldAsync("Seller"));
            var buyer = server.Session(await server.InWorldAsync("Buyer"));
            long sellerId = seller.Role!.Id, buyerId = buyer.Role!.Id;
            await BarrierAsync(server, seller);
            await BarrierAsync(server, buyer);
            int sellerBase = DurableStack(server, sellerId), buyerBase = DurableStack(server, buyerId);
            var opening = S3EconomyReader.Read(dir, catalog);
            for (int i = 0; i < Kills; i++) await KillAsync(server, seller);
            await KillAsync(server, buyer);
            Assert.Equal(sellerBase, DurableStack(server, sellerId));
            Assert.Equal(buyerBase, DurableStack(server, buyerId));
            Assert.True(await server.OnLoopAsync(() => Task.FromResult(
                seller.FieldGains is { Dirty: true, Kills: Kills } && buyer.FieldGains is { Dirty: true, Kills: 1 })));
            int handed = sellerBase + 1; // more than SQL holds until the seller's kills are written

            var store = server.Service<MarketStore>();
            Assert.Equal(0, await server.OnLoopAsync(() => store.RunAsync(seller, tx =>
            {
                tx.Role(sellerId).Items.Single(i => i.Entry == Consumable).Stack -= handed;
                var bag = tx.Role(buyerId).Items;
                bag.Add(new InvItem { Entry = Consumable, Stack = handed, Pack = 1, Sort = bag.Max(i => i.Sort) + 1 });
                return 0;
            })));

            Assert.Equal(2, Receipts(server, EconomyMutation.FieldCheckpoint));
            Assert.Equal(sellerBase + Kills * PerKill - handed, DurableStack(server, sellerId));
            Assert.Equal(buyerBase + PerKill + handed, DurableStack(server, buyerId));
            Assert.Equal(sellerBase + Kills * PerKill - handed, await server.OnLoopAsync(() => Task.FromResult(Stack(seller))));
            Assert.Equal(buyerBase + PerKill + handed, await server.OnLoopAsync(() => Task.FromResult(Stack(buyer))));
            Assert.False(await server.OnLoopAsync(() => Task.FromResult(seller.FieldGains is { Dirty: true } || buyer.FieldGains is { Dirty: true })));
            AssertBalancesExact(opening, S3EconomyReader.Read(dir, catalog), dir, catalog, [sellerId, buyerId]);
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
                Assert.Equal(baseline + (drop - 1) * Kills * PerKill, DurableStack(server, role));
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
    /// receipts: a market receipt also writes the role's progress (its currencies), so after it the chain is reported as
    /// not covered, as it is for a shop purchase after a kill. Only those reports are allowed: one for the market receipt
    /// and one for each role whose chain it broke; none for a checkpoint receipt.
    /// </summary>
    private static void AssertBalancesExact(EconomySnapshot opening, EconomySnapshot closing, string dir, EconomyCatalog catalog,
        long[] roles)
    {
        var ledger = S3EconomyReader.ReadLedger(dir, catalog, opening, closing)!;
        Assert.True(ledger.CompleteHistory, string.Join("; ", ledger.Issues.Select(x => x.Detail)));
        var check = EconomyExactnessChecker.Check(opening, closing, ledger);
        var market = ledger.Receipts.Where(x => x.CommandKind.StartsWith("market/", StringComparison.Ordinal)).Select(x => "progress/" + x.OperationId).ToHashSet();
        Assert.Single(market);
        var allowed = market.Concat(roles.Select(r => "progress/" + r)).ToHashSet();
        var unexpected = check.Issues.Where(x => x.Kind != EconomyIssueKind.Coverage || !allowed.Contains(x.Key)).ToArray();
        Assert.True(unexpected.Length == 0, string.Join("; ", unexpected.Select(x => x.Kind + " " + x.Key + " " + x.Detail)));
        Assert.All(check.Assets, x => { Assert.Equal("0", x.Residual); Assert.Equal("0", x.LegResidual); });
    }
}
