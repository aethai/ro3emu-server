using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Ro3Emu.LoadTest;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>
/// Stage C (chaos): the process dies (kill -9) with deferred field kills in memory, while their checkpoint is executing
/// and before it commits, and after it committed but before the loop heard of it. After a restart the database is whole,
/// holds the gains exactly when the checkpoint committed, the role logs in with what SQL holds, and later checkpoints
/// pass the exactness check.
/// </summary>
public sealed class FieldCheckpointCrashTests
{
    internal const int Consumable = 1000000, Kills = 5, PerKill = 2;
    private const string DirEnv = "RO3_C4_CRASH_DIR", BarrierEnv = "RO3_C4_CRASH_BARRIER", PhaseEnv = "RO3_C4_CRASH_PHASE";
    private const string Label = "economy/" + EconomyMutation.FieldCheckpoint;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private static long _uid = 50_000;

    [Fact]
    public async Task CrashChildWithFieldKills()
    {
        string? dir = Environment.GetEnvironmentVariable(DirEnv), barrier = Environment.GetEnvironmentVariable(BarrierEnv);
        string? phase = Environment.GetEnvironmentVariable(PhaseEnv);
        if (dir == null || barrier == null || phase == null) return; // only the parent test launches the crash child
        var server = await StartAsync(dir);
        await server.Service<FieldGainsService>().PrimedForTest;
        var s = server.Session(await server.InWorldAsync("Crash"));
        long role = s.Role!.Id;
        await BarrierAsync(server, s);
        int baseline = DurableStack(server, role);
        var accounts = server.Service<AccountStore>();
        // The committed state before the kills, for the parent's exactness check of what the crash left.
        Directory.CreateDirectory(Path.Combine(dir, "opening"));
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(dir, "ro3emu.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        using (var copy = db.CreateCommand())
        {
            db.Open();
            copy.CommandText = "VACUUM INTO $path";
            copy.Parameters.AddWithValue("$path", Path.Combine(dir, "opening", "ro3emu.db"));
            copy.ExecuteNonQuery();
        }
        for (int i = 0; i < Kills; i++) await KillAsync(server, s);
        // Every kill was deferred: in memory, nothing of them in SQL.
        Assert.True(await server.OnLoopAsync(() => Task.FromResult(s.FieldGains is { Dirty: true, Kills: Kills })));
        Assert.Equal(baseline + Kills * PerKill, await server.OnLoopAsync(() => Task.FromResult(Stack(s))));
        Assert.Equal(baseline, DurableStack(server, role));
        Assert.Equal(0, Receipts(server, "monster-kill") + Receipts(server, EconomyMutation.FieldCheckpoint));
        string mark = $"{role}:{baseline}:{Environment.ProcessId}";
        if (phase == "deferred")
        {
            Publish(barrier, mark);
            await Forever();
        }
        // The writer thread stops inside the checkpoint's transaction, or after its commit before the loop is told.
        Action<string> stop = label =>
        {
            if (label != Label) return;
            Publish(barrier, mark);
            Thread.Sleep(Timeout.Infinite);
        };
        if (phase == "before-commit") accounts.BeforeCommitForTest = stop;
        else if (phase == "after-commit") accounts.AfterWriterCommitForTest = stop;
        else throw new ArgumentException($"Unknown crash phase {phase}.");
        // The writer stops for good inside this write; the parent kills this process tree (disposal is bypassed).
        await BarrierAsync(server, s);
        throw new InvalidOperationException($"The checkpoint was written without stopping at {phase}.");
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData("deferred", false)]
    [InlineData("before-commit", false)]
    [InlineData("after-commit", true)]
    public async Task AProcessKilledAroundACheckpointLeavesAWholeExactDatabase(string phase, bool committed)
    {
        string root = Path.Combine(Path.GetTempPath(), "ro3emu-c4-crash");
        string dir = Path.Combine(root, phase + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string barrier = Path.Combine(dir, "crash.barrier");
        TestServer? server = null;
        try
        {
            string[] mark = await RunChildUntilBarrierAsync(dir, barrier, phase);
            long role = long.Parse(mark[0], System.Globalization.CultureInfo.InvariantCulture);
            int baseline = int.Parse(mark[1], System.Globalization.CultureInfo.InvariantCulture);
            var catalog = EconomyCatalog.Load(SyntheticData.Dir);
            AssertIntegrity(dir);
            var afterCrash = S3EconomyReader.Read(dir, catalog);
            Assert.Empty(afterCrash.Issues);
            AssertExact(S3EconomyReader.Read(Path.Combine(dir, "opening"), catalog), afterCrash, dir, catalog);

            server = await StartAsync(dir);
            await server.Service<FieldGainsService>().PrimedForTest;
            int durable = DurableStack(server, role);
            Assert.Equal(baseline + (committed ? Kills * PerKill : 0), durable);
            Assert.Equal(committed ? 1 : 0, Receipts(server, EconomyMutation.FieldCheckpoint));
            var s = server.Session(await server.InWorldAsync("Crash", create: false));
            Assert.Equal(durable, await server.OnLoopAsync(() => Task.FromResult(Stack(s))));

            // The realm goes on exactly: kills after the restart are checkpointed and pass the exactness check.
            var opening = S3EconomyReader.Read(dir, catalog);
            for (int i = 0; i < Kills; i++) await KillAsync(server, s);
            Assert.True(await server.OnLoopAsync(() => Task.FromResult(s.FieldGains is { Dirty: true, Kills: Kills })));
            await BarrierAsync(server, s);
            Assert.Equal(durable + Kills * PerKill, DurableStack(server, role));
            Assert.Equal(committed ? 2 : 1, Receipts(server, EconomyMutation.FieldCheckpoint));
            AssertExact(opening, S3EconomyReader.Read(dir, catalog), dir, catalog);
        }
        finally
        {
            if (server != null) await server.DisposeAsync();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    internal static void AssertExact(EconomySnapshot opening, EconomySnapshot closing, string dir, EconomyCatalog catalog)
    {
        var ledger = S3EconomyReader.ReadLedger(dir, catalog, opening, closing)!;
        Assert.True(ledger.CompleteHistory, string.Join("; ", ledger.Issues.Select(x => x.Detail)));
        var check = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.True(check.Issues.Count == 0, string.Join("; ", check.Issues.Select(x => x.Kind + " " + x.Key + " " + x.Detail)));
        Assert.All(check.Assets, x => { Assert.Equal("0", x.Residual); Assert.Equal("0", x.LegResidual); });
    }

    internal static Task<TestServer> StartAsync(string dir) => TestServer.StartSyntheticAsync(o =>
    {
        o.FieldKillCheckpoint.Enabled = true;
        // Nothing is written by the ticker: the test decides when the journal is written.
        o.FieldKillCheckpoint.IntervalMs = 600_000;
        o.FieldKillCheckpoint.OverdueMs = 600_000;
    }, dataDir: dir);

    private static async Task<string[]> RunChildUntilBarrierAsync(string dir, string barrier, string phase)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string argument in new[] { "vstest", typeof(FieldCheckpointCrashTests).Assembly.Location,
            "--TestCaseFilter:FullyQualifiedName~CrashChildWithFieldKills" })
            start.ArgumentList.Add(argument);
        start.Environment[DirEnv] = dir;
        start.Environment[BarrierEnv] = barrier;
        start.Environment[PhaseEnv] = phase;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the crash child.");
        Task<string> output = child.StandardOutput.ReadToEndAsync(), errors = child.StandardError.ReadToEndAsync();
        try
        {
            var deadline = DateTime.UtcNow + Wait;
            while (!File.Exists(barrier) && DateTime.UtcNow < deadline && !child.HasExited) Thread.Sleep(50);
            if (!File.Exists(barrier))
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
                throw new Xunit.Sdk.XunitException($"The crash child did not reach its barrier. stdout={await output} stderr={await errors}");
            }
            string[] mark = File.ReadAllText(barrier).Split(':');
            using (var testhost = Process.GetProcessById(int.Parse(mark[2], System.Globalization.CultureInfo.InvariantCulture)))
            {
                testhost.Kill(entireProcessTree: true);
                await testhost.WaitForExitAsync();
            }
            return mark;
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
    }

    private static Task Forever() => new TaskCompletionSource().Task;

    private static void Publish(string path, string mark)
    {
        File.WriteAllText(path + ".writing", mark);
        File.Move(path + ".writing", path); // the parent sees a complete mark only
    }

    /// <summary>
    /// Opening the database right after the killed child exited failed once with SQLITE_IOERR (10) during a full local
    /// suite (inferred: the child's file handles were still being released); only that error is retried, briefly.
    /// </summary>
    private static void AssertIntegrity(string dir)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir, "ro3emu.db"), Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "PRAGMA integrity_check";
                Assert.Equal("ok", command.ExecuteScalar());
                return;
            }
            catch (SqliteException e) when (e.SqliteErrorCode == 10 && attempt < 10)
            {
                Thread.Sleep(200);
            }
        }
    }

    internal static Task KillAsync(TestServer server, GameSession s) => server.OnLoopAsync(async () =>
    {
        var rewards = server.Service<RewardService>();
        rewards.QualifiesForBonus = null;
        rewards.ResolveKillForTest = (_, _) => ([(Consumable, PerKill)], 0, 0);
        var monster = new MonsterUnit
        {
            Uid = Interlocked.Increment(ref _uid), SceneEntry = s.SceneEntry, RuntimeMap = s.RuntimeMap,
            Template = new MonsterTemplate(10001, 1, 10, 0, 1, 1, 0, 0, 1, 0, 0, 100, 1, 1, 1, 1,
                false, 0, 1000, 5, 10, 0, 1000, .1f, 1000, 1, 500),
            Group = new SpawnGroup(1, false, 1, 0, [], []), Home = new SpawnPoint(1, 0, 0, 0, 0, 10001), Hp = 0,
        };
        await rewards.PrepareKilledAsync(s, monster);
        await server.Service<CombatService>().Killed.Handlers.Single(h => h.Target == rewards)(s, monster);
    });

    internal static Task BarrierAsync(TestServer server, GameSession s) =>
        server.OnLoopAsync(async () => { using var held = await CharacterService.LockAsync(s); });

    internal static int Stack(GameSession s) => s.Items.Where(i => i.Entry == Consumable).Sum(i => i.Stack);

    internal static int DurableStack(TestServer server, long role) => server.Service<AccountStore>()
        .ReadSync<List<InvItem>>(new ItemReadPlan(role)).Where(i => i.Entry == Consumable).Sum(i => i.Stack);

    internal static long Receipts(TestServer server, string kind)
    {
        using var db = server.Service<AccountStore>().Open();
        using var c = db.CreateCommand();
        c.CommandText = "SELECT count(*) FROM operation_receipt WHERE command_kind=$k";
        c.Parameters.AddWithValue("$k", kind);
        return (long)c.ExecuteScalar()!;
    }
}
