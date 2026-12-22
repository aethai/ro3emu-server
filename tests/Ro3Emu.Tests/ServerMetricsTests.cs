using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Ro3Emu.Server.Diagnostics;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class ServerMetricsTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ConcurrentRuntimeMetricOwnersDoNotReconfigureOrDeadlockEventPipe()
    {
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 32; i++)
            {
                using var metrics = new ServerMetrics();
                metrics.Reset();
                if (i % 8 == 0) GC.Collect(0, GCCollectionMode.Optimized, blocking: false);
            }
        }))).WaitAsync(TimeSpan.FromSeconds(30));
    }
    private static Task FirstPostedWork() => Task.CompletedTask;
    private static Task SecondPostedWork() => Task.CompletedTask;

    private static async Task ResumedWork()
    {
        await Task.Yield();
    }

    private static readonly double[] LaneBusyMs = [500, 0, 1250];

    [Fact]
    public void PerLaneHistogramsKeepTheWorldSeparateAndResetWithTheirEpoch()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        for (int i = 0; i < 200; i++)
        {
            metrics.RecordTickStart(0);
            metrics.RecordTick(1, 50, 0, 0, 0, 0, 0);
        }
        metrics.RecordTickStart(21, 4);
        metrics.RecordTick(76, 50, 0, 0, 0, 0, 0, 4);
        metrics.RecordSkippedTicks(2, 4);
        var loop = Snapshot(metrics).GetProperty("loop");
        var lanes = loop.GetProperty("lanes");
        Assert.Equal(1, loop.GetProperty("tickDurationMs").GetProperty("p99").GetDouble());
        Assert.Equal(76, lanes.GetProperty("4").GetProperty("tickDurationMs").GetProperty("p99").GetDouble());
        Assert.Equal(21, lanes.GetProperty("4").GetProperty("tickStartDelayMs").GetProperty("max").GetDouble());
        Assert.Equal(2, lanes.GetProperty("4").GetProperty("skippedTicks").GetInt64());
        Assert.Equal(0, lanes.GetProperty("0").GetProperty("skippedTicks").GetInt64());
        Assert.Equal(0, lanes.GetProperty("1").GetProperty("tickDurationMs").GetProperty("count").GetInt64());
        metrics.Reset();
        metrics.RecordTick(2, 50, 0, 0, 0, 0, 0, 4);
        var reset = Snapshot(metrics).GetProperty("loop").GetProperty("lanes").GetProperty("4");
        Assert.Equal(2, reset.GetProperty("tickDurationMs").GetProperty("max").GetDouble());
        Assert.Equal(0, reset.GetProperty("skippedTicks").GetInt64());
        Assert.Equal(0, reset.GetProperty("tickStartDelayMs").GetProperty("count").GetInt64());
    }

    /// <summary>With Loops:Threads each lane's busy time is its own (the loop's busyRatio sums them), and the current queue
    /// length counts every lane's items.</summary>
    [Fact]
    public void EachLaneOfTheLoopHasItsOwnBusyTime()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        long second = Stopwatch.Frequency;
        metrics.RecordTick(10, 50, 1, second / 2, 0, queueLength: 1, queuedTotal: 3, lane: 0);
        metrics.RecordTick(10, 50, 1, second, 0, queueLength: 2, queuedTotal: 3, lane: 2);
        metrics.RecordQueueItem(0, 0, second / 4, lane: 2);
        var loop = Snapshot(metrics).GetProperty("loop");
        var lanes = loop.GetProperty("lanes").EnumerateObject().Select(l => l.Value.GetProperty("busyMs").GetDouble()).ToArray();
        Assert.Equal(LaneBusyMs, lanes.Select(ms => Math.Round(ms)).ToArray());
        Assert.Equal(1750, Math.Round(loop.GetProperty("busyMs").GetDouble()));
        Assert.Equal(3, loop.GetProperty("queueLengthCurrent").GetInt32());
    }

    [Fact]
    public async Task LoopItemWorkIsTimedByWhatEachItemRan()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, metrics);
        await loop.StartAsync(default);
        // Posts share one closure type: the name must come from the work it carries, not from the first post seen.
        for (int i = 0; i < 3; i++) loop.Post(FirstPostedWork);
        loop.Post(SecondPostedWork);
        await loop.InvokeAsync(ResumedWork);
        int captured = 0; // a capturing lambda runs from a closure class nested in this test class
        await loop.InvokeAsync(() => { captured++; return Task.CompletedTask; });
        Assert.Equal(1, captured);
        await loop.InvokeAsync(() => Task.CompletedTask); // the item before it is recorded once this one runs
        var work = Snapshot(metrics).GetProperty("loop").GetProperty("itemWork");
        var names = work.EnumerateObject().Select(x => x.Name).ToList();
        Assert.Contains("ServerMetricsTests." + nameof(FirstPostedWork), names);
        Assert.Contains("ServerMetricsTests." + nameof(SecondPostedWork), names);
        // Through InvokeAsync's own wrappers to the caller's method, and the await continuation to the method it resumes.
        Assert.Contains("ServerMetricsTests." + nameof(ResumedWork), names);
        Assert.Contains("ServerMetricsTests." + nameof(LoopItemWorkIsTimedByWhatEachItemRan), names);
        Assert.DoesNotContain(names, n => n.StartsWith("GameLoop", StringComparison.Ordinal) || n.Contains('<', StringComparison.Ordinal));
        Assert.Equal(3, work.GetProperty("ServerMetricsTests." + nameof(FirstPostedWork)).GetProperty("count").GetInt64());
    }

    /// <summary>Every permit carries a new delegate, and Delegate.Method built a reflection stub for each: the largest single
    /// allocation site with 300 players (17.12). Named by its code pointers, a known method allocates nothing.</summary>
    [Fact]
    public void NamingANewDelegateOfAKnownMethodDoesNotAllocate()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, metrics);
        int seen = 0;
        Func<Task> Make() { int local = seen++; return () => Task.FromResult(local); }
        string Name(Func<Task> work) => loop.PermitWork(new GameLoop.WorkPermit(loop, 1, "test", false, 0) { Work = work });
        Assert.Equal(Name(Make()), Name(Make()));
        Assert.NotEqual(Name(Make()), Name(FirstPostedWork));
        var works = Enumerable.Range(0, 100).Select(_ => new GameLoop.WorkPermit(loop, 1, "test", false, 0) { Work = Make() }).ToArray();
        long before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var permit in works) loop.PermitWork(permit);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private readonly TaskCompletionSource<bool> _offLoop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<bool> CompletesOffTheLoop() => _offLoop.Task;

    [Fact]
    public async Task AContinuationInsideTheLoopsOwnWrapperIsChargedToTheCallersWork()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, metrics);
        await loop.StartAsync(default);
        // InvokeAsync<T> resumes in its own Complete state machine once the work it awaits completes.
        var invoked = loop.InvokeAsync(CompletesOffTheLoop);
        // Completed by a later loop item, so the first has already awaited it (completing it first leaves no continuation).
        loop.Post(() => { _offLoop.SetResult(true); return Task.CompletedTask; });
        Assert.True(await invoked);
        await loop.InvokeAsync(() => Task.CompletedTask);
        var work = Snapshot(metrics).GetProperty("loop").GetProperty("itemWork");
        Assert.Equal(2, work.GetProperty("ServerMetricsTests." + nameof(CompletesOffTheLoop)).GetProperty("count").GetInt64());
        Assert.DoesNotContain(work.EnumerateObject(), x => x.Name.StartsWith("GameLoop", StringComparison.Ordinal));
    }

    private sealed class Generic<T>
    {
        public sealed class Leaf;
    }

    private sealed class Outer
    {
        public sealed class Inner<T>
        {
            public static async Task RunAsync() => await Task.Yield();
        }
    }

    [Fact]
    public void WorkNamesReadThroughCompilerTypes()
    {
        var machine = typeof(Outer.Inner<>).GetNestedTypes(System.Reflection.BindingFlags.NonPublic)
            .Single(t => t.Name.Contains("RunAsync", StringComparison.Ordinal));
        Assert.Equal("ServerMetricsTests.Outer.Inner[Int32].RunAsync", GameLoop.Friendly(typeof(Outer.Inner<int>), "<RunAsync>d__0"));
        Assert.Equal("ServerMetricsTests.Outer.Inner[T].RunAsync", GameLoop.Friendly(machine, ""));
        // At run time the state machine is closed and its DeclaringType open: the arguments come from the leaf.
        Assert.Equal("ServerMetricsTests.Outer.Inner[Int32].RunAsync", GameLoop.Friendly(machine.MakeGenericType(typeof(int)), ""));
        Assert.Equal("ServerMetricsTests.Generic[Int32].Leaf.Run", GameLoop.Friendly(typeof(Generic<int>.Leaf), "Run"));
        Assert.Equal("ServerMetricsTests.Tick", GameLoop.Friendly(typeof(ServerMetricsTests), "<<Tick>b__0>d"));
        Assert.Equal("ServerMetricsTests.Tick", GameLoop.Friendly(typeof(ServerMetricsTests), "<Tick>g__Local|4_0"));
    }

    private static JsonElement Snapshot(ServerMetrics metrics) => JsonSerializer.SerializeToElement(metrics.Snapshot(), WebJson);

    [Fact]
    public void ResetStartsTheLoopWaitTableOverAndNamesTheBlobColumn()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        var access = new Ro3Emu.Server.Accounts.Persistence.DbAccessMetrics();
        metrics.DbAccess = access;
        var plan = new Ro3Emu.Server.Accounts.Persistence.RoleBlobWritePlan(1, "tasks", [1]);
        access.LegacyWait(Stopwatch.GetTimestamp(), onLoop: true, writer: true, label: plan.WaitLabel);
        Assert.Equal(1, access.LoopWaitCounts()["W role/write-blob:tasks"]);
        metrics.Reset();
        Assert.Empty(access.LoopWaitCounts());
    }

    [Fact]
    public void HistogramKeepsExactCountsAndConservativeQuantilesUnderContention()
    {
        var histogram = new FixedHistogram([1, 5, 10, 100]);
        Parallel.For(0, 10000, i => histogram.Record(i % 10 + 1));
        var snapshot = histogram.Snapshot();
        Assert.Equal(10000, snapshot.Count);
        Assert.Equal(55000, snapshot.Sum);
        Assert.Equal(1, snapshot.Min);
        Assert.Equal(10, snapshot.Max);
        Assert.Equal(5, snapshot.P50);
        Assert.Equal(10, snapshot.P99);
        Assert.Equal([1000L, 4000L, 5000L, 0L], snapshot.Buckets);
        Assert.Throws<ArgumentOutOfRangeException>(() => histogram.Record(double.NaN));
        Assert.Throws<ArgumentException>(() => new FixedHistogram([2, 1]));
    }

    [Fact]
    public void ResetExchangesCountersWithoutMakingOutstandingEgressNegative()
    {
        using var metrics = new ServerMetrics();
        var connection = metrics.Connect();
        connection.Enqueued(120);
        connection.Outgoing(55, 100);
        var before = Snapshot(metrics);
        metrics.Reset();
        var reset = Snapshot(metrics);
        Assert.NotEqual(before.GetProperty("epoch").GetString(), reset.GetProperty("epoch").GetString());
        Assert.Equal(120, reset.GetProperty("wire").GetProperty("currentEgressQueueBytes").GetInt64());
        Assert.Empty(reset.GetProperty("outbound").EnumerateObject());
        connection.Sending(); connection.Sent(120, 120);
        connection.Closed(); connection.Closed(); connection.Enqueued(10);
        Assert.Equal(0, Snapshot(metrics).GetProperty("wire").GetProperty("currentEgressQueueBytes").GetInt64());
    }

    [Fact]
    public async Task ReplyLatencyIncludesQueueingUntilSocketCompletionAndExcludesOtherRecipients()
    {
        using var metrics = new ServerMetrics();
        var requester = metrics.Connect();
        var viewer = metrics.Connect();
        long received = Stopwatch.GetTimestamp();
        await Task.Delay(15);
        using (var request = metrics.BeginRequest(requester, 42, received))
        {
            viewer.Outgoing(42, 10); viewer.Enqueued(16);
            requester.Outgoing(41, 10); requester.Enqueued(16);
            requester.Outgoing(42, 10); requester.Enqueued(16);
            request.Complete();
        }
        Assert.Equal(0, Snapshot(metrics).GetProperty("inbound").GetProperty("42").GetProperty("wireReplies").GetInt64());
        await Task.Delay(15);
        viewer.Sending(); viewer.Sent(16, 16);
        requester.Sending(); requester.Sent(16, 16);
        requester.Sending(); requester.Sent(16, 16);
        var inbound = Snapshot(metrics).GetProperty("inbound").GetProperty("42");
        Assert.Equal(1, inbound.GetProperty("wireReplies").GetInt64());
        Assert.True(inbound.GetProperty("wireReplyMs").GetProperty("max").GetDouble() >= 20);
        Assert.Equal(1, inbound.GetProperty("completed").GetInt64());
        requester.Closed(); viewer.Closed();
    }

    [Fact]
    public void APartialSocketSendIsCountedButNeverCompletesWireLatency()
    {
        using var metrics = new ServerMetrics();
        var connection = metrics.Connect();
        using (var request = metrics.BeginRequest(connection, 42, Stopwatch.GetTimestamp()))
        {
            connection.Outgoing(42, 20); connection.Enqueued(26); request.Complete();
        }
        connection.Sending(); connection.Sent(3, 26);
        var snapshot = Snapshot(metrics);
        Assert.Equal(1, snapshot.GetProperty("wire").GetProperty("partialSends").GetInt64());
        Assert.Equal(3, snapshot.GetProperty("wire").GetProperty("bytesOut").GetInt64());
        Assert.Equal(0, snapshot.GetProperty("inbound").GetProperty("42").GetProperty("wireReplies").GetInt64());
        connection.Closed();
    }

    [Fact]
    public async Task OptionalBotBarrierWaitsForWireProgressAndFailsOnAStall()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        var connection = metrics.Connect();
        connection.Enqueued(16);
        var drain = connection.WaitForDrainAsync(TimeSpan.FromSeconds(2));
        Assert.False(drain.IsCompleted);
        connection.Sending(); connection.Sent(16, 16);
        await drain;
        connection.Enqueued(8);
        await Assert.ThrowsAsync<TimeoutException>(() => connection.WaitForDrainAsync(TimeSpan.FromMilliseconds(30)));
        var closing = connection.WaitForDrainAsync(TimeSpan.FromSeconds(2));
        connection.Closed();
        await Assert.ThrowsAsync<IOException>(() => closing);
        connection.Enqueued(8); // legacy transport ignores a TryWrite after close; the barrier must still refuse it
        await Assert.ThrowsAsync<IOException>(() => connection.WaitForDrainAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task OptionalBotBarrierRejectsPartialSends()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        var connection = metrics.Connect();
        connection.Enqueued(16);
        var drain = connection.WaitForDrainAsync(TimeSpan.FromSeconds(2));
        connection.Sending(); connection.Sent(5, 16);
        await Assert.ThrowsAsync<IOException>(() => drain);
        connection.Closed();
    }

    [Fact]
    public async Task SqliteTraceCoversBatchesCommitsAndTheActualCallingThread()
    {
        using var metrics = new ServerMetrics();
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        SqliteMetrics.Attach(connection, metrics);
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE test_metrics (n INTEGER);";
        command.ExecuteNonQuery();
        metrics.Reset();
        using (var tx = connection.BeginTransaction())
        {
            command.Transaction = tx;
            command.CommandText = "INSERT INTO test_metrics VALUES (1); INSERT INTO test_metrics VALUES (2);";
            command.ExecuteNonQuery();
            command.CommandText = "SELECT n FROM test_metrics;";
            using (var reader = command.ExecuteReader()) while (reader.Read()) { }
            tx.Commit();
        }
        var database = Snapshot(metrics).GetProperty("database");
        Assert.Equal(5, database.GetProperty("statements").GetInt64());
        Assert.Equal(1, database.GetProperty("commits").GetInt64());
        Assert.Equal(0, database.GetProperty("loopStatements").GetInt64());
        Assert.Equal(2, database.GetProperty("operations").GetProperty("test_metrics/INSERT").GetProperty("count").GetInt64());
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, metrics);
        await loop.StartAsync(default);
        await loop.InvokeAsync(() =>
        {
            command.Transaction = null;
            command.CommandText = "SELECT count(*) FROM test_metrics";
            Assert.Equal(2L, command.ExecuteScalar());
            return Task.CompletedTask;
        });
        await loop.StopAsync(default);
        database = Snapshot(metrics).GetProperty("database");
        Assert.Equal(1, database.GetProperty("loopStatements").GetInt64());
        Assert.Equal(0, database.GetProperty("profileErrors").GetInt64());
        Assert.Equal(2, database.GetProperty("operations").GetProperty("test_metrics/SELECT").GetProperty("threads").EnumerateObject().Count());
        var select = database.GetProperty("operations").GetProperty("test_metrics/SELECT");
        Assert.Equal(1, select.GetProperty("loopDurationMs").GetProperty("count").GetInt64());
        Assert.Equal(1, select.GetProperty("otherDurationMs").GetProperty("count").GetInt64());
        Assert.Equal(1, database.GetProperty("operations").GetProperty("transaction/COMMIT").GetProperty("commits").GetInt64());
    }

    [Fact]
    public void PooledSqliteConnectionIsReattributedToItsNewHost()
    {
        using var first = new ServerMetrics();
        using var second = new ServerMetrics();
        string connectionString = $"Data Source=metrics-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=True";
        void Query(ServerMetrics owner)
        {
            using var db = new SqliteConnection(connectionString);
            db.Open(); SqliteMetrics.Attach(db, owner);
            using var command = db.CreateCommand(); command.CommandText = "SELECT 1"; command.ExecuteScalar();
        }
        Query(first); Query(second);
        Assert.Equal(1, Snapshot(first).GetProperty("database").GetProperty("statements").GetInt64());
        Assert.Equal(1, Snapshot(second).GetProperty("database").GetProperty("statements").GetInt64());
        using var pool = new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(pool);
    }

    [Fact]
    public void SqliteCountsReadOnlyCommitButNotRollbackAsACommit()
    {
        using var metrics = new ServerMetrics();
        using var db = new SqliteConnection("Data Source=:memory:;Pooling=False");
        db.Open(); SqliteMetrics.Attach(db, metrics);
        using var command = db.CreateCommand();
        command.CommandText = "BEGIN; SELECT 1; COMMIT; BEGIN; SELECT 2; ROLLBACK;";
        command.ExecuteNonQuery();
        var database = Snapshot(metrics).GetProperty("database");
        Assert.Equal(6, database.GetProperty("statements").GetInt64());
        Assert.Equal(1, database.GetProperty("commits").GetInt64());
    }

    [Fact]
    public async Task DueTimerFloodCannotStarveQueueAndItsLatenessIsPreserved()
    {
        using var metrics = new ServerMetrics();
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, metrics);
        int fired = 0;
        // Enqueue from a due timer itself: the queue must progress before all 256 deadlines have drained.
        var observed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Schedule(TimeSpan.FromMilliseconds(-1), () => { loop.Post(() => { observed.TrySetResult(fired); return Task.CompletedTask; }); return Task.CompletedTask; });
        for (int i = 0; i < 256; i++) loop.Schedule(TimeSpan.Zero, () => { fired++; return Task.CompletedTask; });
        await loop.StartAsync(default);
        int atQueuedTurn = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(atQueuedTurn < 256);
        for (int i = 0; i < 100 && Volatile.Read(ref fired) < 256; i++) await Task.Delay(20);
        Assert.Equal(256, fired);
        await loop.StopAsync(default);
        var loopMetrics = Snapshot(metrics).GetProperty("loop");
        // Every deadline's lateness is recorded; the ones the first tick could not start ran before the tick after it
        // (GameLoop.Run's leftovers), not 64 per tick over four more ticks.
        var lateness = loopMetrics.GetProperty("timerLatenessMs");
        Assert.Equal(257, lateness.GetProperty("count").GetInt64());
        Assert.True(lateness.GetProperty("max").GetDouble() < GameLoop.TickInterval.TotalMilliseconds * 3);
    }
}
