using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Tests;

/// <summary>Background WAL checkpoints (DbWriter.Checkpoint): commits no longer copy the WAL into the database file, the
/// checkpoint thread does, it may do nothing else that writes, the writer still starts the WAL over under steady commits,
/// and a failed checkpoint thread hands checkpoints back to the writer.</summary>
public sealed class DbWriterCheckpointTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ro3-checkpoint-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_dir, "realm.db");

    public DbWriterCheckpointTests()
    {
        Directory.CreateDirectory(_dir);
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var wal = db.CreateCommand();
        wal.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS filler(data BLOB NOT NULL);";
        wal.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>About 1500 pages of 4 KB: past SQLite's 1000-page autocheckpoint.</summary>
    private sealed class Filler(int index) : DbPlan
    {
        internal override int Bytes => 64;
        internal override string Label => "test/filler";
        internal override object Execute(SqliteConnection db, SqliteTransaction tx)
        {
            using var command = DbSql.Command(db, tx, "INSERT INTO filler(data) VALUES (zeroblob(60000) || $i)");
            command.Parameters.AddWithValue("$i", index);
            command.ExecuteNonQuery();
            return 1;
        }
    }

    private static async Task FillAsync(DbWriter writer)
    {
        for (int i = 0; i < 100; i++) await writer.ExecuteAsync<int>(new Filler(i));
    }

    private long DatabaseBytes => new FileInfo(Database).Length;

    [Fact]
    public async Task OnlyTheWritersOwnModeCopiesTheWalInsideCommits()
    {
        long before = DatabaseBytes;
        using (var background = new DbWriter($"Data Source={Database}", new DbAccessMetrics(),
            startup: new() { BackgroundCheckpoint = true, CheckpointInterval = TimeSpan.FromHours(1) }))
        {
            await FillAsync(background);
            Assert.Equal(before, DatabaseBytes); // the commits only appended to the WAL
        }
        long afterBackground = DatabaseBytes; // the writer's close copied it
        Assert.True(afterBackground > before);
        using var writer = new DbWriter($"Data Source={Database}", new DbAccessMetrics());
        await FillAsync(writer);
        Assert.True(DatabaseBytes > afterBackground); // SQLite's autocheckpoint ran inside a commit
    }

    [Fact]
    public async Task TheCheckpointThreadCopiesTheWalAndRecordsIt()
    {
        using var metrics = new Ro3Emu.Server.Diagnostics.ServerMetrics(observeRuntime: false);
        long before = DatabaseBytes;
        using var writer = new DbWriter($"Data Source={Database}", new DbAccessMetrics(), metrics,
            startup: new() { BackgroundCheckpoint = true, CheckpointInterval = TimeSpan.FromMilliseconds(20) });
        await FillAsync(writer);
        Assert.True(SpinWait.SpinUntil(() => DatabaseBytes > before, TimeSpan.FromSeconds(10)));
        Assert.False(writer.CheckpointsOnWriter);
    }

    [Fact]
    public async Task AFailedCheckpointThreadHandsCheckpointsBackToTheWriter()
    {
        long before = DatabaseBytes;
        using var writer = new DbWriter($"Data Source={Database}", new DbAccessMetrics(), startup: new()
        {
            BackgroundCheckpoint = true, CheckpointInterval = TimeSpan.FromMilliseconds(20),
            BeforeCheckpointForTest = () => throw new IOException("Test-only checkpoint failure."),
        });
        await writer.ExecuteAsync<int>(new Filler(-1)); // a commit wakes the checkpoint thread, which fails
        Assert.True(SpinWait.SpinUntil(() => writer.CheckpointsOnWriter, TimeSpan.FromSeconds(10)));
        await FillAsync(writer);
        Assert.True(DatabaseBytes > before); // autocheckpoint is back inside the commits
    }

    /// <summary>Commits that never stop: a checkpoint on another connection never copies the last frames, so the writer
    /// copies them and its next commit starts the WAL over, cut back to its limit, instead of growing it forever.</summary>
    [Fact]
    public async Task SteadyCommitsStillStartTheWalOver()
    {
        using var metrics = new Ro3Emu.Server.Diagnostics.ServerMetrics(observeRuntime: false);
        using var writer = new DbWriter($"Data Source={Database}", new DbAccessMetrics(), metrics,
            startup: new() { BackgroundCheckpoint = true, CheckpointInterval = TimeSpan.FromMilliseconds(5), WalRewindBytes = 1024 * 1024 });
        for (int round = 0; round < 5; round++) await FillAsync(writer); // ~30 MB through the WAL
        long rewinds = System.Text.Json.JsonSerializer.SerializeToElement(metrics.Snapshot())
            .GetProperty("database").GetProperty("checkpoint").GetProperty("writerRewinds").GetInt64();
        Assert.True(rewinds > 0);
        Assert.True(new FileInfo(Database + "-wal").Length < 30L * 1024 * 1024);
    }

    [Fact]
    public void TheCheckpointConnectionMayRunOnlyACheckpoint()
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        var metrics = new DbAccessMetrics();
        DbWriteGuard.AttachCheckpoint(db, metrics);
        foreach (string sql in new[] { "INSERT INTO filler(data) VALUES (x'00')", "CREATE TABLE bypass(id INTEGER)", "PRAGMA incremental_vacuum",
            "PRAGMA wal_checkpoint(TRUNCATE)", "PRAGMA wal_checkpoint(RESTART)", "PRAGMA synchronous=OFF" })
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            Assert.Equal(23, Assert.Throws<SqliteException>(() => command.ExecuteNonQuery()).SqliteErrorCode);
        }
        using var checkpoint = db.CreateCommand();
        checkpoint.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
        checkpoint.ExecuteNonQuery();
    }
}
