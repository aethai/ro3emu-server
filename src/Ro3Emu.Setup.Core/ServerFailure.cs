namespace Ro3Emu.Setup;

/// <summary>
/// What a server that stopped while starting tells the player: the exception's own line (the type and message, which the
/// last lines of a stack trace leave out) and advice that fits it. A damaged realm database is not fixed by exporting the
/// game data again: it needs a backup restored.
/// </summary>
internal static class ServerFailure
{
    /// <summary>SQLite's own words for a damaged file (SQLITE_CORRUPT 11, SQLITE_NOTADB 26).</summary>
    private static readonly string[] Corrupt = ["database disk image is malformed", "SQLite Error 11:", "SQLite Error 26:", "file is not a database"];

    internal static (string Message, string Fix) Describe(string tail)
    {
        var lines = tail.Replace("\r", "").Split('\n');
        // The outermost exception line: "Unhandled exception. X.YException (0x...): message" or "X.YException: message".
        string? headline = lines.Select(l => l.Trim()).FirstOrDefault(l =>
            (l.StartsWith("Unhandled exception.", StringComparison.Ordinal) || l.Contains("Exception", StringComparison.Ordinal)) &&
            l.Contains(": ", StringComparison.Ordinal) && !l.StartsWith("at ", StringComparison.Ordinal) &&
            !l.StartsWith("---", StringComparison.Ordinal));
        var shown = (headline is null ? [] : new[] { headline }).Concat(lines.Where(l => l.Trim().Length > 0).TakeLast(headline is null ? 6 : 3));
        string message = "The server stopped while starting:\n" + string.Join('\n', shown.Select(l => "    " + l.Trim()));
        if (Corrupt.Any(c => tail.Contains(c, StringComparison.OrdinalIgnoreCase)))
            return (message, "The server's database file (data\\ro3emu.db) is damaged; exporting the game data again will not help. " +
                "With the server closed, restore the newest backup that is not named *.corrupt: " +
                "server\\Ro3Emu.Server.exe --restore-backup \"data\\backups\\<file>\" (the restore checks the backup first and keeps the " +
                "old files). Keep the data folder on an internal NTFS drive, and stop the server with Q before unplugging a drive.");
        return (message, "Run RO3Emu.exe again. If it fails the same way, run RO3Emu.exe start --reexport to export the game data again.");
    }

    /// <summary>A warning when the data folder is on a drive where an SQLite database is easily damaged: a removable drive,
    /// or a FAT/exFAT file system (no journal). Null when the drive is fine or cannot be read.</summary>
    internal static string? DriveWarning(string dataDir)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dataDir))!);
            bool fat = drive.DriveFormat.Contains("FAT", StringComparison.OrdinalIgnoreCase);
            if (!fat && drive.DriveType != DriveType.Removable) return null;
            return $"The data folder is on {drive.Name} ({drive.DriveFormat}{(drive.DriveType == DriveType.Removable ? ", removable" : "")}). " +
                "The server's database is easily damaged there if the drive is unplugged or loses power while the server runs. " +
                "An internal NTFS drive is safer; otherwise always stop the server with Q and eject the drive before unplugging it.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
