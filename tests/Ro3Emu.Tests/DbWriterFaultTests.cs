using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Tests;

/// <summary>C/D 19 writer fault paths: lazy-lane fairness under sustained durable load, post-commit failures.</summary>
public sealed class DbWriterFaultTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ro3-writer-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _executed = new();

    public DbWriterFaultTests() => Directory.CreateDirectory(_dir);
    private string Database => Path.Combine(_dir, "writer.db");

    private sealed class Plan(string name, ConcurrentQueue<string> executed, Action? during = null, bool failAfterCommit = false) : DbPlan
    {
        internal override int Bytes => 64;
        internal override string Label => "test/" + name;
        internal override object Execute(SqliteConnection db, SqliteTransaction tx)
        {
            during?.Invoke();
            using var command = DbSql.Command(db, tx, "CREATE TABLE IF NOT EXISTS done(name TEXT NOT NULL); INSERT INTO done(name) VALUES ($n)");
            command.Parameters.AddWithValue("$n", name);
            command.ExecuteNonQuery();
            executed.Enqueue(name);
            return 1;
        }
        internal override void AfterCommit()
        {
            if (failAfterCommit) throw new IOException("Test-only failure after commit.");
        }
    }

    [Fact]
    public async Task AnOverdueLazyJobRunsBetweenDurableJobsInsteadOfAfterTheWholeBacklog()
    {
        var metrics = new DbAccessMetrics();
        using var writer = new DbWriter($"Data Source={Database}", metrics) { LazyMaxWait = TimeSpan.FromMilliseconds(30) };
        using var hold = new ManualResetEventSlim();
        using var blocking = new ManualResetEventSlim();
        var blocker = writer.ExecuteAsync<int>(new Plan("block", _executed, () =>
        {
            blocking.Set();
            hold.Wait(TimeSpan.FromSeconds(10));
        }));
        // The writer opens its database before its loop, which can take longer than LazyMaxWait on a cold start. A lazy
        // job queued by then is overdue and rightly runs first, so queue the rest once the blocker holds the writer.
        Assert.True(blocking.Wait(TimeSpan.FromSeconds(10)));
        var durable = Enumerable.Range(0, 100).Select(i => writer.ExecuteAsync<int>(new Plan("d" + i, _executed, () => Thread.Sleep(1)))).ToList();
        var lazy = new[] { writer.ExecuteAsync<int>(new Plan("lazy0", _executed), lazy: true), writer.ExecuteAsync<int>(new Plan("lazy1", _executed), lazy: true) };
        await Task.Delay(80); // both lazy jobs are now older than LazyMaxWait
        hold.Set();
        await Task.WhenAll(durable.Append(blocker).Concat(lazy));

        var order = _executed.ToList();
        Assert.Equal(103, order.Count);
        int first = order.IndexOf("lazy0"), second = order.IndexOf("lazy1");
        Assert.InRange(first, 1, 2);            // right after the job that held the writer
        Assert.Equal(first + 2, second);         // alternated with one durable job, not two lazy in a row
        Assert.Equal(Enumerable.Range(0, 100).Select(i => "d" + i), order.Where(n => n.StartsWith('d'))); // durable order kept
        Assert.Equal(2, JsonSerializer.SerializeToElement(metrics.Snapshot()).GetProperty("lazyPromoted").GetInt64());
    }

    [Fact]
    public async Task AFreshLazyJobStillYieldsToDurableWork()
    {
        var metrics = new DbAccessMetrics();
        using var writer = new DbWriter($"Data Source={Database}", metrics) { LazyMaxWait = TimeSpan.FromSeconds(30) };
        using var hold = new ManualResetEventSlim();
        using var blocking = new ManualResetEventSlim();
        var blocker = writer.ExecuteAsync<int>(new Plan("block", _executed, () =>
        {
            blocking.Set();
            hold.Wait(TimeSpan.FromSeconds(10));
        }));
        Assert.True(blocking.Wait(TimeSpan.FromSeconds(10)));
        var lazy = writer.ExecuteAsync<int>(new Plan("lazy", _executed), lazy: true);
        var durable = Enumerable.Range(0, 5).Select(i => writer.ExecuteAsync<int>(new Plan("d" + i, _executed))).ToList();
        hold.Set();
        await Task.WhenAll(durable.Append(blocker).Append(lazy));
        Assert.Equal("lazy", _executed.Last());
    }

    [Fact]
    public async Task BackgroundUpkeepWaitsForEveryQueuedGameWriteAndReportsItsHold()
    {
        var metrics = new DbAccessMetrics();
        using var writer = new DbWriter($"Data Source={Database}", metrics) { LazyMaxWait = TimeSpan.FromSeconds(30) };
        using var hold = new ManualResetEventSlim();
        using var blocking = new ManualResetEventSlim();
        var blocker = writer.ExecuteAsync<int>(new Plan("block", _executed, () =>
        {
            blocking.Set();
            hold.Wait(TimeSpan.FromSeconds(10));
        }));
        Assert.True(blocking.Wait(TimeSpan.FromSeconds(10)));
        TimeSpan held = TimeSpan.Zero;
        var background = writer.ExecuteInBackgroundAsync<int>(new Plan("upkeep", _executed, () => Thread.Sleep(30)), ran => held = ran);
        var durable = Enumerable.Range(0, 5).Select(i => writer.ExecuteAsync<int>(new Plan("d" + i, _executed))).ToList();
        var lazy = writer.ExecuteAsync<int>(new Plan("lazy", _executed), lazy: true);
        hold.Set();
        await Task.WhenAll(durable.Append(blocker).Append(lazy).Append(background));
        Assert.Equal("upkeep", _executed.Last()); // after the lazy job too: only an idle writer takes it
        Assert.True(held >= TimeSpan.FromMilliseconds(25), $"held {held}");
    }

    [Theory]
    [InlineData(false)] // each group one job: the overdue upkeep is the next group's first job, ahead of the backlog
    [InlineData(true)]  // one long group: the game writes join it, the upkeep never does
    public async Task OverdueBackgroundUpkeepGoesAheadOfTheBacklogButJoinsNoGameGroup(bool longGroup)
    {
        var metrics = new DbAccessMetrics();
        using var writer = new DbWriter($"Data Source={Database}", metrics)
        {
            BackgroundMaxWait = TimeSpan.Zero,
            MaxGroupExecution = longGroup ? TimeSpan.FromSeconds(30) : TimeSpan.Zero,
        };
        using var hold = new ManualResetEventSlim();
        using var blocking = new ManualResetEventSlim();
        var blocker = writer.ExecuteAsync<int>(new Plan("block", _executed, () =>
        {
            blocking.Set();
            hold.Wait(TimeSpan.FromSeconds(10));
        }));
        Assert.True(blocking.Wait(TimeSpan.FromSeconds(10)));
        var background = writer.ExecuteInBackgroundAsync<int>(new Plan("upkeep", _executed));
        var durable = Enumerable.Range(0, 5).Select(i => writer.ExecuteAsync<int>(new Plan("d" + i, _executed))).ToList();
        hold.Set();
        await Task.WhenAll(durable.Append(blocker).Append(background));
        var order = _executed.ToList();
        Assert.Equal(longGroup ? 6 : 1, order.IndexOf("upkeep"));
        Assert.Equal(Enumerable.Range(0, 5).Select(i => "d" + i), order.Where(n => n.StartsWith('d')));
    }

    [Fact]
    public async Task AGameWriteQueuedDuringUpkeepCommitsInItsOwnGroupAndAFailingHoldCallbackIsNoWriterFault()
    {
        var metrics = new DbAccessMetrics();
        using var writer = new DbWriter($"Data Source={Database}", metrics);
        using var hold = new ManualResetEventSlim();
        using var running = new ManualResetEventSlim();
        var upkeep = writer.ExecuteInBackgroundAsync<int>(new Plan("upkeep", _executed, () =>
        {
            running.Set();
            hold.Wait(TimeSpan.FromSeconds(10));
        }), _ => _executed.Enqueue("reported"));
        Assert.True(running.Wait(TimeSpan.FromSeconds(10)));
        var game = writer.ExecuteAsync<int>(new Plan("game", _executed));
        hold.Set();
        await Task.WhenAll(upkeep, game);
        // ReportHold follows the group's commit. The next game plan must start after that report, even
        // when disk latency or a descheduled test thread makes the upkeep itself take hundreds of ms.
        Assert.Equal<string>(["upkeep", "reported", "game"], _executed);

        await writer.ExecuteInBackgroundAsync<int>(new Plan("upkeep2", _executed), _ => throw new InvalidOperationException("Test-only callback failure."));
        Assert.Equal(1, await writer.ExecuteAsync<int>(new Plan("after", _executed)));
        Assert.False(writer.IsTerminalFailed);
    }

    private sealed class RolePlan(long role, RoleRevisionVector vector, ConcurrentQueue<string> executed) : DbPlan
    {
        private readonly Plan _inner = new("role-write", executed);
        internal override int Bytes => 64;
        internal override string Label => "test/role-write";
        internal override IReadOnlyList<RoleRevisionKey> RoleWrites => [RevisionStore.Role(role, RevisionStore.Identity)];
        internal override object Execute(SqliteConnection db, SqliteTransaction tx) => _inner.Execute(db, tx);
        internal RolePlan Captured() { Expect([vector]); return this; }
    }

    [Fact]
    public async Task AFailedSnapshotInvalidationAfterCommitStillReportsTheCommitButAPlanStepKeepsItsFailure()
    {
        long role;
        RoleRevisionVector vector;
        using (var accounts = new Ro3Emu.Server.Accounts.AccountStore(Microsoft.Extensions.Options.Options.Create(new Ro3Emu.Server.ServerOptions { DataDir = _dir })))
        {
            var roles = new Ro3Emu.Server.Accounts.RoleStore(accounts);
            role = roles.Create("commit", 1, "Commit", 1, 1000, 1)!.Id;
            vector = roles.ReadRevisionVector(role);
        }
        SqliteConnection.ClearAllPools();
        var metrics = new DbAccessMetrics();
        using var writer = new DbWriter($"Data Source={Path.Combine(_dir, "ro3emu.db")}", metrics) { RoleWritesCommitted = _ => throw new InvalidOperationException("Test-only invalidation failure.") };
        // The writer's own post-commit step: the write is durable, so it completes as committed (no retry invited).
        Assert.Equal(1, await writer.ExecuteAsync<int>(new RolePlan(role, vector, _executed).Captured()));
        // A plan-defined step keeps its meaning: receipt-backed plans signal a lost acknowledgement this way.
        await Assert.ThrowsAsync<IOException>(() => writer.ExecuteAsync<int>(new Plan("plan-step", _executed, failAfterCommit: true)));
        Assert.Equal(1, await writer.ExecuteAsync<int>(new Plan("next", _executed))); // the writer keeps working
        Assert.Equal(["role-write", "plan-step", "next"], _executed);
        var snapshot = JsonSerializer.SerializeToElement(metrics.Snapshot());
        Assert.Equal(1, snapshot.GetProperty("postCommitFailures").GetInt64());
        Assert.False(snapshot.GetProperty("writerTerminal").GetBoolean());
    }

    [Fact]
    public async Task AcceptedWorkFinishesWhenTheWriterStopsAndLaterWorkIsRefused()
    {
        var metrics = new DbAccessMetrics();
        var writer = new DbWriter($"Data Source={Database}", metrics);
        using var hold = new ManualResetEventSlim();
        var accepted = new List<Task<int>> { writer.ExecuteAsync<int>(new Plan("block", _executed, () => hold.Wait(TimeSpan.FromSeconds(10)))) };
        accepted.AddRange(Enumerable.Range(0, 20).Select(i => writer.ExecuteAsync<int>(new Plan("q" + i, _executed))));
        accepted.Add(writer.ExecuteAsync<int>(new Plan("lazy", _executed), lazy: true));
        var stopping = Task.Run(writer.Dispose); // shutdown begins while 21 accepted jobs wait behind the blocker
        try
        {
            // Scheduling Dispose on the pool does not mean it has run yet. Wait until admission actually closes;
            // a fixed delay could enqueue "late" as accepted work on a busy runner.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!writer.StopRequested)
            {
                Assert.True(DateTime.UtcNow < deadline, "The writer did not begin stopping.");
                await Task.Delay(10);
            }
            await Assert.ThrowsAsync<ObjectDisposedException>(() => writer.ExecuteAsync<int>(new Plan("late", _executed)));
        }
        finally
        {
            hold.Set(); // release accepted work even if the refusal assertion fails
            await stopping;
        }
        Assert.All(await Task.WhenAll(accepted), result => Assert.Equal(1, result));

        SqliteConnection.ClearAllPools();
        using var db = new SqliteConnection($"Data Source={Database}");
        db.Open();
        using var count = db.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM done";
        Assert.Equal(22L, (long)count.ExecuteScalar()!); // every accepted job is durable, the refused one is not
        Assert.DoesNotContain("late", _executed);
    }

    [Fact]
    public async Task AFailureJustBeforeCommitRollsBackTheWholeJobAndTheWriterContinues()
    {
        var metrics = new DbAccessMetrics();
        using var writer = new DbWriter($"Data Source={Database}", metrics)
        {
            // Stands for a disk-full or I/O error at COMMIT: the job's statements already ran in its transaction.
            BeforeCommitForTest = label => { if (label == "test/doomed") throw new IOException("Test-only failure at commit."); },
        };
        Assert.Equal(1, await writer.ExecuteAsync<int>(new Plan("first", _executed)));
        await Assert.ThrowsAsync<IOException>(() => writer.ExecuteAsync<int>(new Plan("doomed", _executed)));
        Assert.Equal(1, await writer.ExecuteAsync<int>(new Plan("after", _executed)));
        Assert.Equal(["first", "doomed", "after"], _executed); // the doomed plan executed, then rolled back

        SqliteConnection.ClearAllPools();
        using var db = new SqliteConnection($"Data Source={Database}");
        db.Open();
        using var rows = db.CreateCommand();
        rows.CommandText = "SELECT group_concat(name, ',') FROM (SELECT name FROM done ORDER BY rowid)";
        Assert.Equal("first,after", (string)rows.ExecuteScalar()!);
        Assert.False(JsonSerializer.SerializeToElement(metrics.Snapshot()).GetProperty("writerTerminal").GetBoolean());
    }

    /// <summary>Writes its row, then fails: its own partial write must be rolled back, nobody else's.</summary>
    private sealed class PartialPlan(string name, ConcurrentQueue<string> executed) : DbPlan
    {
        private readonly Plan _inner = new(name, executed);
        internal override int Bytes => 64;
        internal override string Label => "test/" + name;
        internal override object Execute(SqliteConnection db, SqliteTransaction tx)
        {
            _inner.Execute(db, tx);
            throw new InvalidOperationException("Test-only failure after a partial write.");
        }
    }

    private string Rows()
    {
        SqliteConnection.ClearAllPools();
        using var db = new SqliteConnection($"Data Source={Database}");
        db.Open();
        using var rows = db.CreateCommand();
        rows.CommandText = "SELECT group_concat(name, ',') FROM (SELECT name FROM done ORDER BY rowid)";
        return (string)rows.ExecuteScalar()!;
    }

    [Fact]
    public async Task AQueuedBacklogCommitsInGroupsAndAFailedJobRollsBackOnlyItself()
    {
        // Stage G group commit: jobs queued behind a busy writer share one durable commit, each in its own savepoint.
        var metrics = new DbAccessMetrics();
        // A group budget the blocker always overruns and the backlog never does, however fast the machine.
        var budget = TimeSpan.FromMilliseconds(300);
        using var writer = new DbWriter($"Data Source={Database}", metrics)
        {
            MaxGroupExecution = budget,
            BeforeCommitForTest = label => { if (label == "test/doomed") throw new IOException("Test-only failure at commit."); },
        };
        Assert.Equal(1, await writer.ExecuteAsync<int>(new Plan("setup", _executed))); // the table exists
        using var hold = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var blocker = writer.ExecuteAsync<int>(new Plan("block", _executed, () =>
        {
            entered.Set();
            hold.Wait(TimeSpan.FromSeconds(10));
            Thread.Sleep(budget + TimeSpan.FromMilliseconds(50));
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10))); // the blocker's group is open; the rest queue behind it
        var before = Enumerable.Range(0, 10).Select(i => writer.ExecuteAsync<int>(new Plan("a" + i, _executed))).ToList();
        var partial = writer.ExecuteAsync<int>(new PartialPlan("partial", _executed));
        var doomed = writer.ExecuteAsync<int>(new Plan("doomed", _executed));
        var after = Enumerable.Range(0, 10).Select(i => writer.ExecuteAsync<int>(new Plan("b" + i, _executed))).ToList();
        hold.Set();
        Assert.All(await Task.WhenAll(before.Concat(after).Append(blocker)), result => Assert.Equal(1, result));
        await Assert.ThrowsAsync<InvalidOperationException>(() => partial);
        await Assert.ThrowsAsync<IOException>(() => doomed);

        Assert.Equal("setup,block," + string.Join(",", Enumerable.Range(0, 10).Select(i => "a" + i)) + "," +
            string.Join(",", Enumerable.Range(0, 10).Select(i => "b" + i)), Rows());
        var snapshot = JsonSerializer.SerializeToElement(metrics.Snapshot());
        long commits = snapshot.GetProperty("writerCommits").GetInt64();
        Assert.Equal(22, snapshot.GetProperty("writerCommittedJobs").GetInt64()); // setup, block, a0-9, b0-9
        Assert.InRange(commits, 3, 4); // setup, the slow blocker alone (time cap), then the backlog in one or two groups
    }

    [Fact]
    public async Task ACompletionIsReleasedOnlyAfterItsGroupCommitted()
    {
        var metrics = new DbAccessMetrics();
        using var hold = new ManualResetEventSlim();
        using var reached = new ManualResetEventSlim();
        using var writer = new DbWriter($"Data Source={Database}", metrics)
        {
            // A budget the group never reaches: its size must not depend on how fast this machine runs the jobs.
            MaxGroupExecution = TimeSpan.FromMinutes(5),
            // The last job of the group holds the group's commit: an earlier job must not complete before it.
            BeforeCommitForTest = label =>
            {
                if (label != "test/last") return;
                reached.Set();
                hold.Wait(TimeSpan.FromSeconds(10));
            },
        };
        Assert.Equal(1, await writer.ExecuteAsync<int>(new Plan("setup", _executed)));
        using var entered = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        var opener = writer.ExecuteAsync<int>(new Plan("opener", _executed, () =>
        {
            entered.Set();
            gate.Wait(TimeSpan.FromSeconds(10));
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var early = writer.ExecuteAsync<int>(new Plan("early", _executed));
        var last = writer.ExecuteAsync<int>(new Plan("last", _executed));
        gate.Set();
        Assert.True(reached.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(early.IsCompleted); // executed, not yet durable: its group waits on "last"
        hold.Set();
        Assert.Equal(1, await early);
        Assert.Equal(1, await last);
        Assert.Equal(1, await opener);
    }

    [Fact]
    public async Task TerminalDiskFullAtCommitStopsApplicationAndRejectsSubsequentWrites()
    {
        using var lifetime = new FakeApplicationLifetime();
        var logger = new CaptureLogger();
        using var accounts = new Ro3Emu.Server.Accounts.AccountStore(
            Microsoft.Extensions.Options.Options.Create(new Ro3Emu.Server.ServerOptions { DataDir = _dir }),
            log: logger,
            lifetime: lifetime);
        accounts.WriterCommitRetryDelaysForTest = [TimeSpan.Zero, TimeSpan.Zero];
        int attempts = 0;
        accounts.BeforeGroupCommitForTest = () =>
        {
            Interlocked.Increment(ref attempts);
            throw new SqliteException("database or disk is full", 13);
        };

        var error = await Assert.ThrowsAsync<SqliteException>(() => accounts.WriteAsync<int>(new Plan("full-disk", _executed)));
        Assert.Equal(13, error.SqliteErrorCode);
        Assert.Equal(1, Volatile.Read(ref attempts)); // SQLITE_FULL is terminal and must not retry
        Assert.True(lifetime.Stopped.Wait(TimeSpan.FromSeconds(5)));

        var snapshot = JsonSerializer.SerializeToElement(accounts.AccessMetrics.Snapshot());
        Assert.True(snapshot.GetProperty("writerTerminal").GetBoolean());
        Assert.True(accounts.IsWriterFailed);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.WriteAsync<int>(new Plan("after-full", _executed)));
        Assert.IsType<SqliteException>(refused.InnerException);
        await accounts.PersistenceWorkersExited.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(logger.Messages, m => m.Level == Microsoft.Extensions.Logging.LogLevel.Critical
            && m.Text.Contains("test/full-disk", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(5)] // SQLITE_BUSY
    [InlineData(6)] // SQLITE_LOCKED
    public async Task TransientRollbackErrorAtCommitRetriesAndCommitsOnceWithoutStopping(int sqliteErrorCode)
    {
        using var lifetime = new FakeApplicationLifetime();
        using var accounts = new Ro3Emu.Server.Accounts.AccountStore(
            Microsoft.Extensions.Options.Options.Create(new Ro3Emu.Server.ServerOptions { DataDir = _dir }),
            lifetime: lifetime);
        accounts.WriterCommitRetryDelaysForTest = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero];
        int attempts = 0;
        accounts.BeforeGroupCommitForTest = () =>
        {
            if (Interlocked.Increment(ref attempts) <= 2)
                throw new SqliteException("database is locked", sqliteErrorCode);
        };

        Assert.Equal(1, await accounts.WriteAsync<int>(new Plan("transient-busy", _executed)));
        Assert.Equal(3, Volatile.Read(ref attempts));
        Assert.False(lifetime.Stopped.IsSet);
        Assert.False(accounts.IsWriterFailed);
        Assert.Equal(1, await accounts.WriteAsync<int>(new Plan("after-busy", _executed)));

        using var db = accounts.Open();
        using var count = db.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM done WHERE name='transient-busy'";
        Assert.Equal(1L, (long)count.ExecuteScalar()!);
    }

    [Fact]
    public async Task ExhaustedBusyRetriesAtCommitEntersTerminalFailure()
    {
        using var lifetime = new FakeApplicationLifetime();
        using var accounts = new Ro3Emu.Server.Accounts.AccountStore(
            Microsoft.Extensions.Options.Options.Create(new Ro3Emu.Server.ServerOptions { DataDir = _dir }),
            lifetime: lifetime);
        accounts.WriterCommitRetryDelaysForTest = [TimeSpan.Zero, TimeSpan.Zero];
        int attempts = 0;
        accounts.BeforeGroupCommitForTest = () =>
        {
            Interlocked.Increment(ref attempts);
            throw new SqliteException("database is busy", 5);
        };

        var error = await Assert.ThrowsAsync<SqliteException>(() => accounts.WriteAsync<int>(new Plan("busy-forever", _executed)));
        Assert.Equal(5, error.SqliteErrorCode);
        Assert.Equal(3, Volatile.Read(ref attempts)); // 1 initial attempt + 2 retries
        Assert.True(lifetime.Stopped.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(accounts.IsWriterFailed);
        await accounts.PersistenceWorkersExited.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AmbiguousIoErrorAtCommitDoesNotRetryAndEntersTerminalFailure()
    {
        using var lifetime = new FakeApplicationLifetime();
        using var accounts = new Ro3Emu.Server.Accounts.AccountStore(
            Microsoft.Extensions.Options.Options.Create(new Ro3Emu.Server.ServerOptions { DataDir = _dir }),
            lifetime: lifetime);
        accounts.WriterCommitRetryDelaysForTest = [TimeSpan.Zero, TimeSpan.Zero];
        int attempts = 0;
        accounts.BeforeGroupCommitForTest = () =>
        {
            Interlocked.Increment(ref attempts);
            throw new IOException("ambiguous I/O failure at commit");
        };

        await Assert.ThrowsAsync<IOException>(() => accounts.WriteAsync<int>(new Plan("io-err", _executed)));
        Assert.Equal(1, Volatile.Read(ref attempts)); // must not retry ambiguous I/O
        Assert.True(lifetime.Stopped.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(accounts.IsWriterFailed);
        await accounts.PersistenceWorkersExited.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class CaptureLogger : Microsoft.Extensions.Logging.ILogger<Ro3Emu.Server.Accounts.AccountStore>
    {
        public ConcurrentQueue<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed class FakeApplicationLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        public ManualResetEventSlim Stopped { get; } = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { Stopped.Set(); _stopping.Cancel(); }
        public void Dispose() { Stopped.Dispose(); _stopping.Dispose(); }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
