namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// What the writer thread reads once, as it opens its connection. The constructor starts that thread, so these come with
/// it rather than through an object initializer, which runs after the constructor and could lose the race.
/// </summary>
public sealed record DbWriterStartup
{
    /// <summary>The writer connection's SQLite page cache (ServerOptions.WriterCacheMegabytes).</summary>
    internal int CacheMegabytes { get; init; } = 32;
    /// <summary>Checkpoints run on their own thread instead of inside the writer's commits (DbWriter.Checkpoint).</summary>
    internal bool BackgroundCheckpoint { get; init; }
    /// <summary>How often the checkpoint thread copies the new WAL frames into the database file.</summary>
    internal TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>A WAL file past this size is rewound by the writer once only a little of it is left to copy.</summary>
    internal long WalRewindBytes { get; init; } = 16L * 1024 * 1024;
    /// <summary>WAL frames not yet copied, in bytes, above which the log warns (once until the WAL catches up).</summary>
    internal long CheckpointWarnBytes { get; init; } = 256L * 1024 * 1024;
    /// <summary>Tests only: runs before every checkpoint on the checkpoint thread (a throw stands for a failed checkpoint).</summary>
    internal Action? BeforeCheckpointForTest { get; init; }
}
