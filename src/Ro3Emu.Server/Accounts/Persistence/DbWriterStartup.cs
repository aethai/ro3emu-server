namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>
/// What the writer thread may read before any plan arrives: as it opens its connection, or when that fails. The
/// constructor starts that thread, so these come with it rather than through an object initializer, which runs after
/// the constructor and could lose the race.
/// </summary>
public sealed record DbWriterStartup
{
    /// <summary>The writer connection's SQLite page cache (ServerOptions.WriterCacheMegabytes).</summary>
    internal int CacheMegabytes { get; init; } = 32;
    /// <summary>Invoked when the writer enters terminal failure so the host can initiate clean shutdown.</summary>
    internal Action<Exception>? TerminalFault { get; init; }
}
