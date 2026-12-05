using Phonest.Proto;
using Ro3Emu.Bot;
using Ro3Emu.LoadTest;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using static Ro3Emu.Tests.FieldCheckpointCrashTests;

namespace Ro3Emu.Tests;

/// <summary>
/// Stage C (chaos): deferred field kills across lost connections. A silent reconnect within the grace keeps the same
/// session and its journal; an expired grace writes the journal with the role's cleanup; many clients dropping and
/// entering again at once lose nothing and leave the ledger exact.
/// </summary>
public sealed class FieldCheckpointReconnectTests
{
    private static Task<TestServer> StartAsync(string dir, int graceSeconds) => TestServer.StartSyntheticAsync(o =>
    {
        o.FieldKillCheckpoint.Enabled = true;
        // Nothing is written by the ticker: only the barriers and the role's cleanup write the journal.
        o.FieldKillCheckpoint.IntervalMs = 600_000;
        o.FieldKillCheckpoint.OverdueMs = 600_000;
        o.ReconnectGraceSeconds = graceSeconds;
    }, dataDir: dir);

    private static async Task<BotClient> WithGateAuthAsync(TestServer server, string name)
    {
        var bot = await server.InWorldAsync(name);
        Assert.True(await bot.CompleteGateAuthAsync());
        return bot;
    }

    [Fact]
    public async Task ASilentReconnectWithinTheGraceKeepsTheJournal()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ro3emu-c4-grace-" + Guid.NewGuid().ToString("N"));
        var server = await StartAsync(dir, graceSeconds: 60);
        try
        {
            await server.Service<FieldGainsService>().PrimedForTest;
            var catalog = EconomyCatalog.Load(SyntheticData.Dir);
            await using var bot = await WithGateAuthAsync(server, "Grace");
            var s = server.Session(bot);
            long role = s.Role!.Id;
            await BarrierAsync(server, s);
            int baseline = DurableStack(server, role);
            var opening = S3EconomyReader.Read(dir, catalog);
            for (int i = 0; i < Kills; i++) await KillAsync(server, s);

            await bot.DropGameAsync(BotDrop.Graceful);
            // UntilAsync reads on the loop, where the reconnect service keeps its tickets.
            var reconnect = server.Service<ReconnectService>();
            await server.UntilAsync(() => reconnect.TicketOf(s)?.GraceUntil != null && s.TransportLost, "reconnect grace");
            // The role stays in the world: nothing is written while the client may come back.
            Assert.Equal(baseline, DurableStack(server, role));
            Assert.True(await server.OnLoopAsync(() => Task.FromResult(s.FieldGains is { Dirty: true, Kills: Kills })));

            var result = await bot.ReconnectGameAsync();
            Assert.Equal(ConnectServerResp.Types.RespType.Reconnected, result.Result);
            Assert.Same(s, server.Session(bot));
            Assert.Equal(baseline + Kills * PerKill, await server.OnLoopAsync(() => Task.FromResult(Stack(s))));

            await KillAsync(server, s);
            await BarrierAsync(server, s);
            Assert.Equal(baseline + (Kills + 1) * PerKill, DurableStack(server, role));
            Assert.Equal(1, Receipts(server, EconomyMutation.FieldCheckpoint));
            AssertExact(opening, S3EconomyReader.Read(dir, catalog), dir, catalog);
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AnExpiredGraceWritesTheJournal()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ro3emu-c4-expiry-" + Guid.NewGuid().ToString("N"));
        var server = await StartAsync(dir, graceSeconds: 1);
        try
        {
            await server.Service<FieldGainsService>().PrimedForTest;
            var catalog = EconomyCatalog.Load(SyntheticData.Dir);
            await using var bot = await WithGateAuthAsync(server, "Expiry");
            var s = server.Session(bot);
            long role = s.Role!.Id;
            await BarrierAsync(server, s);
            int baseline = DurableStack(server, role);
            var opening = S3EconomyReader.Read(dir, catalog);
            for (int i = 0; i < Kills; i++) await KillAsync(server, s);
            Assert.Equal(baseline, DurableStack(server, role));

            await bot.DropGameAsync(BotDrop.Graceful);
            await server.UntilAsync(() => s.Role == null, "grace expiry cleanup");
            Assert.Equal(1, server.Service<ReconnectService>().GracesExpired);
            Assert.Equal(baseline + Kills * PerKill, DurableStack(server, role));
            Assert.Equal(1, Receipts(server, EconomyMutation.FieldCheckpoint));
            AssertExact(opening, S3EconomyReader.Read(dir, catalog), dir, catalog);

            await using var relog = await server.InWorldAsync("Expiry", create: false);
            var again = server.Session(relog);
            Assert.Equal(baseline + Kills * PerKill, await server.OnLoopAsync(() => Task.FromResult(Stack(again))));
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ManyClientsDroppingAndEnteringAtOnceLoseNoDeferredKill()
    {
        const int Clients = 12, Rounds = 2, PerRound = 3;
        string dir = Path.Combine(Path.GetTempPath(), "ro3emu-c4-storm-" + Guid.NewGuid().ToString("N"));
        var server = await StartAsync(dir, graceSeconds: 60); // the bots answer no gate auth: a drop is a logout at once
        var bots = new BotClient[Clients];
        try
        {
            await server.Service<FieldGainsService>().PrimedForTest;
            var catalog = EconomyCatalog.Load(SyntheticData.Dir);
            string[] names = [.. Enumerable.Range(0, Clients).Select(n => "Storm" + n)];
            for (int n = 0; n < Clients; n++) bots[n] = await server.InWorldAsync(names[n]);
            // The synthetic starter gear has no EquipConfig row, so the first relog writes its appraisal flag
            // (MigrateEquipmentInstances) outside the ledger; the ledger is checked from after that.
            await Task.WhenAll(bots.Select(b => b.DisposeAsync().AsTask()));
            for (int n = 0; n < Clients; n++) bots[n] = await server.InWorldAsync(names[n], create: false);
            long[] roles = [.. bots.Select(b => server.Session(b).Role!.Id)];
            foreach (var b in bots) await BarrierAsync(server, server.Session(b));
            int[] baseline = [.. roles.Select(r => DurableStack(server, r))];
            var opening = S3EconomyReader.Read(dir, catalog);

            for (int round = 1; round <= Rounds; round++)
            {
                foreach (var b in bots)
                    for (int i = 0; i < PerRound; i++) await KillAsync(server, server.Session(b));
                for (int n = 0; n < Clients; n++)
                    Assert.Equal(baseline[n] + (round - 1) * PerRound * PerKill, DurableStack(server, roles[n]));

                await Task.WhenAll(bots.Select(b => b.DisposeAsync().AsTask())); // every socket closes at once
                bots = await Task.WhenAll(names.Select(name => server.InWorldAsync(name, create: false)));
                for (int n = 0; n < Clients; n++)
                {
                    int expected = baseline[n] + round * PerRound * PerKill;
                    Assert.Equal(expected, DurableStack(server, roles[n]));
                    var s = server.Session(bots[n]);
                    Assert.Equal(expected, await server.OnLoopAsync(() => Task.FromResult(Stack(s))));
                }
            }
            Assert.Equal(Clients * Rounds, Receipts(server, EconomyMutation.FieldCheckpoint));
            AssertExact(opening, S3EconomyReader.Read(dir, catalog), dir, catalog);
        }
        finally
        {
            foreach (var b in bots) if (b != null) await b.DisposeAsync();
            await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
