using Microsoft.Data.Sqlite;

namespace Ro3Emu.Server.Accounts;

/// <summary>
/// Offline shrink of the realm database: <c>Ro3Emu.Server --vacuum</c> with the server stopped (issue #667). Retention frees
/// pages inside the file, which SQLite reuses but never gives back to the disk.
/// - <c>VACUUM INTO</c> writes a compact copy beside the live file from one consistent snapshot (its WAL included), with
///   <c>auto_vacuum=INCREMENTAL</c>, so from then on <see cref="ReceiptRetention"/> returns freed pages to the disk as it goes.
/// - The copy is then swapped in by <see cref="DatabaseRestore"/>: checked, journalled, and the old database with its WAL
///   moved to <c>restore-saved/</c>, never deleted. The realm lock is held from the copy through the swap, so no server can
///   start and write in between; a copy that fails leaves the realm as it was.
/// - Disk: the copy needs about twice the used part of the file free (the copy, then the restore's prepared copy).
/// </summary>
public static class DatabaseVacuum
{
    private const string Suffix = ".vacuumed";

    /// <summary>Room kept free beyond the copies (inferred; server tuning).</summary>
    private const long ReserveBytes = 256L * 1024 * 1024;

    public static int RunCli(ServerOptions options, TextWriter output)
    {
        try
        {
            var (before, after, saved) = Vacuum(options.DataDir);
            output.WriteLine($"Vacuumed {Path.Combine(options.DataDir, "ro3emu.db")}: {before / 1048576.0:F0} MB -> {after / 1048576.0:F0} MB");
            if (saved != null) output.WriteLine($"The previous database is kept in {saved}; delete it once the server runs fine.");
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or SqliteException or UnauthorizedAccessException)
        {
            output.WriteLine("Vacuum refused: " + e.Message);
            return 1;
        }
    }

    /// <summary>Shrinks the live database; returns its size before and after and the folder holding the old file.</summary>
    internal static (long Before, long After, string? Saved) Vacuum(string dataDir, Func<string, long>? freeBytes = null)
    {
        DatabaseRestore.ThrowIfUnfinished(dataDir);
        string live = Path.Combine(dataDir, "ro3emu.db"), copy = live + Suffix;
        if (!File.Exists(live)) throw new IOException($"No database at {live}");
        long before = new FileInfo(live).Length;
        using var held = RealmLock.Acquire(dataDir); // a running server holds it; kept until the copy is swapped in
        TryDelete(copy); // a copy left by an interrupted run
        { // the live connection closes before the swap moves the file
            using var db = new SqliteConnection($"Data Source={live};Pooling=False");
            db.Open();
            long used = (Pragma(db, "page_count") - Pragma(db, "freelist_count")) * Pragma(db, "page_size");
            long free = (freeBytes ?? FreeBytes)(dataDir);
            if (free < 2 * used + ReserveBytes)
                throw new IOException($"Not enough free disk space to vacuum: {free / 1048576} MB free, about {(2 * used + ReserveBytes) / 1048576} MB needed");
            using var command = db.CreateCommand();
            // The pending mode applies to the copy VACUUM INTO writes (the live file keeps its own until it is replaced).
            command.CommandText = "PRAGMA auto_vacuum=INCREMENTAL; VACUUM INTO $copy;";
            command.Parameters.AddWithValue("$copy", copy);
            try { command.ExecuteNonQuery(); }
            catch { TryDelete(copy); throw; }
        }
        try
        {
            string? saved = DatabaseRestore.Restore(dataDir, copy, null, lockHeld: true);
            TryDelete(copy);
            return (before, new FileInfo(live).Length, saved);
        }
        catch
        {
            // A swap cut half way leaves the restore marker, whose recovery help names this copy: it stays for that.
            if (!File.Exists(DatabaseRestore.MarkerPath(dataDir))) TryDelete(copy);
            throw;
        }
    }

    private static long FreeBytes(string dir)
    {
        try { return new DriveInfo(Path.GetFullPath(dir)).AvailableFreeSpace; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return long.MaxValue; }
    }

    private static long Pragma(SqliteConnection db, string name)
    {
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA " + name;
        return command.ExecuteScalar() is long value ? value : 0;
    }

    private static void TryDelete(string path)
    {
        foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
