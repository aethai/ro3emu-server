using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Ro3Emu.Server.Diagnostics;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// Background WAL checkpoints (<see cref="ServerOptions.WalCheckpoint"/> = Background; inferred, server tuning). SQLite's
/// autocheckpoint runs inside the commit that crosses 1000 WAL pages, on the writer thread every other save waits behind:
/// on the fatesend S10 run about one commit in 35 took 20-74 ms instead of 5-15 ms. Here the writer turns it off and a
/// thread with its own connection runs PASSIVE checkpoints: PASSIVE copies the frames no reader still needs into the
/// database file and never waits for the writer or a reader, so commits only append to the WAL.
/// - Only the writer rewinds the WAL, and only when every frame is copied. Under steady commits a checkpoint on another
///   connection never catches the last ones, so when the file is past <see cref="WalRewindBytes"/> and only a little is
///   left, the writer copies that rest itself between two groups (no commit can land meanwhile) and its next commit starts
///   the WAL over, cut back to <see cref="WalSizeLimitBytes"/>.
/// - If the checkpoint thread fails, the writer turns autocheckpoint back on: the old behaviour. A WAL left uncopied (a
///   reader holding old frames, such as a backup copy, or a disk slower than the writes) is only logged: a checkpoint on
///   the writer could not copy past the reader either, and would only stall the saves on a slow disk.
/// The checkpoint thread stops before the writer's connection closes, and the store closes its readers first, so the
/// writer's close is the last one: SQLite then copies the rest and removes the WAL (<see cref="CleanShutdown"/>).
/// </summary>
public sealed partial class DbWriter
{

    /// <summary>The WAL file is cut back to this size when the writer starts it over (SQLite's journal_size_limit).</summary>
    private const long WalSizeLimitBytes = 64L * 1024 * 1024;
    /// <summary>SQLite's own autocheckpoint size in pages: the fallback, and the most the writer copies to rewind.</summary>
    private const int AutocheckpointPages = 1000;

    private readonly ManualResetEventSlim _checkpointStop = new();
    private Thread? _checkpointThread;
    private string _walPath = "";
    private long _groupCommits;
    private volatile bool _checkpointFallback;
    /// <summary>The group-commit count at which the checkpoint thread saw only a little of a large WAL left to copy; -1 none.</summary>
    private long _rewindAtCommits = -1;
    private bool _autocheckpointRestored;

    /// <summary>Whether checkpoints went back to the writer's commits (the fallback).</summary>
    internal bool CheckpointsOnWriter => _checkpointFallback;

    /// <summary>Writer thread, once the connection is open: autocheckpoint off and the checkpoint thread started.</summary>
    private void StartCheckpoints(SqliteConnection db)
    {
        if (!_startup.BackgroundCheckpoint) return;
        using (var off = db.CreateCommand())
        {
            off.CommandText = $"PRAGMA wal_autocheckpoint=0; PRAGMA journal_size_limit={WalSizeLimitBytes};";
            off.ExecuteNonQuery();
        }
        _walPath = db.DataSource + "-wal";
        _checkpointThread = new Thread(CheckpointLoop) { IsBackground = true, Name = "ro3-db-checkpoint" };
        _checkpointThread.Start();
    }

    /// <summary>Writer thread, after a group's commit.</summary>
    private void CountGroupCommit() => Interlocked.Increment(ref _groupCommits);

    /// <summary>Writer thread, between groups (before it takes the next job, so a failure here leaves no job taken): the
    /// fallback turns SQLite's autocheckpoint back on, and a due rewind copies the WAL's last frames so the next commit
    /// starts it over. The rewind runs only if at most one group committed since the checkpoint thread looked, which
    /// bounds the copy to about <see cref="AutocheckpointPages"/> frames and one group's.</summary>
    private void WriterCheckpointWork(SqliteConnection db)
    {
        if (_checkpointFallback && !_autocheckpointRestored)
        {
            _autocheckpointRestored = true;
            using var on = db.CreateCommand();
            on.CommandText = $"PRAGMA wal_autocheckpoint={AutocheckpointPages}";
            on.ExecuteNonQuery();
        }
        long seenAt = Interlocked.Exchange(ref _rewindAtCommits, -1);
        if (seenAt < 0 || Interlocked.Read(ref _groupCommits) - seenAt > 1) return;
        using var rest = db.CreateCommand();
        rest.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
        rest.ExecuteNonQuery();
        _serverMetrics?.RecordWriterRewind();
    }

    /// <summary>Writer thread: asks the checkpoint thread to end. On a clean stop the writer then waits for it
    /// (<see cref="JoinCheckpoints"/>) before its own connection closes; after a fault it waits only once the fault is
    /// handled, so a checkpoint stuck on the disk cannot hold back the host's shutdown.</summary>
    private void StopCheckpoints() => _checkpointStop.Set();

    private void JoinCheckpoints() => _checkpointThread?.Join();

    private void CheckpointLoop()
    {
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder(_connectionString) { Pooling = false }.ToString());
            db.Open();
            long pageBytes;
            using (var setup = db.CreateCommand())
            {
                // Set before the guard, which lets this connection run nothing but a PASSIVE checkpoint.
                setup.CommandText = "PRAGMA synchronous=FULL; PRAGMA page_size;";
                pageBytes = Convert.ToInt64(setup.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            }
            SqliteMetrics.Attach(db, _serverMetrics);
            DbWriteGuard.AttachCheckpoint(db, _metrics);
            using var checkpoint = db.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
            long copiedAtCommits = -1;
            bool warned = false;
            while (!_checkpointStop.Wait(_startup.CheckpointInterval))
            {
                long commits = Interlocked.Read(ref _groupCommits);
                if (commits == copiedAtCommits) continue; // nothing committed since the WAL was all copied
                _startup.BeforeCheckpointForTest?.Invoke();
                long behind = Checkpoint(checkpoint);
                if (behind < 0) continue; // another checkpoint (the writer's rewind) held the WAL: try again
                if (behind == 0) copiedAtCommits = commits;
                if (behind <= AutocheckpointPages && WalFileBytes() > _startup.WalRewindBytes)
                    Interlocked.Exchange(ref _rewindAtCommits, Interlocked.Read(ref _groupCommits));
                long behindBytes = behind * pageBytes;
                if (behindBytes < _startup.CheckpointWarnBytes) warned = false;
                else if (!warned && _log != null)
                {
                    warned = true;
                    LogCheckpointBehind(_log, behindBytes / (1024 * 1024));
                }
            }
        }
        catch (Exception error)
        {
            if (_log != null) LogCheckpointThreadFailed(_log, error);
        }
        finally
        {
            if (!_checkpointStop.IsSet) _checkpointFallback = true;
        }
    }

    /// <summary>One PASSIVE checkpoint: how many WAL frames are still uncopied (a reader holding them, or new commits); -1
    /// when it could not run (SQLite reports -1 frames while another checkpoint holds the WAL).</summary>
    private long Checkpoint(SqliteCommand checkpoint)
    {
        long started = Stopwatch.GetTimestamp(), frames = -1, copied = -1;
        using (var result = checkpoint.ExecuteReader())
            if (result.Read()) (frames, copied) = (result.GetInt64(1), result.GetInt64(2));
        if (frames < 0 || copied < 0) return -1;
        long behind = Math.Max(0, frames - copied);
        _serverMetrics?.RecordCheckpoint(behind, Stopwatch.GetElapsedTime(started));
        return behind;
    }

    private long WalFileBytes()
    {
        try { return new FileInfo(_walPath) is { Exists: true } wal ? wal.Length : 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{BehindMegabytes} MB of the WAL is not copied into the database yet (a long read, such as a backup copy, or a slow disk)")]
    private static partial void LogCheckpointBehind(ILogger logger, long behindMegabytes);

    [LoggerMessage(Level = LogLevel.Error, Message = "The background WAL checkpoint failed: checkpoints go back to the writer's commits")]
    private static partial void LogCheckpointThreadFailed(ILogger logger, Exception error);
}
