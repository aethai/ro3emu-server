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
    private static readonly string[] LogPrefixes = ["info:", "warn:", "fail:", "dbug:", "trce:", "crit:"];

    internal static (string Message, string Fix) Describe(string tail, string serverExe, string dataDir)
    {
        var lines = tail.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        string? headline = Headline(lines);
        // Under the exception line, its last stack frames; without one, the last lines as they came.
        var trace = headline is null ? lines.TakeLast(6) : lines.Where(l => l.StartsWith("at ", StringComparison.Ordinal)).TakeLast(3);
        var shown = (headline is null ? trace : trace.Prepend(headline)).Select(l => "    " + l);
        string message = "The server stopped while starting:\n" + string.Join('\n', shown);
        if (Corrupt.Any(c => tail.Contains(c, StringComparison.OrdinalIgnoreCase)))
        {
            string backups = Path.Combine(dataDir, "backups", "<file>");
            return (message, $"The server's database file ({Path.Combine(dataDir, "ro3emu.db")}) is damaged; exporting the game " +
                "data again will not help. With the server closed, restore the newest backup that is not named *.corrupt: " +
                $"\"{serverExe}\" --restore-backup \"{backups}\" --Ro3Emu:DataDir=\"{dataDir}\" (the restore checks the backup " +
                $"first and keeps the old files). Keep the data folder on {SafeDrive}, and stop the server with Q before " +
                "unplugging a drive.");
        }
        return (message, "Run RO3Emu.exe again. If it fails the same way, run RO3Emu.exe start --reexport to export the game data again.");
    }

    private static string SafeDrive => OperatingSystem.IsWindows() ? "an internal NTFS drive" : "an internal drive (ext4, btrfs, xfs)";

    /// <summary>The root cause: the innermost wrapped exception ("---> X: message"), else the unhandled one, else the first
    /// exception line that is neither a stack frame nor a log entry.</summary>
    private static string? Headline(string[] lines)
    {
        static bool IsException(string l) => l.Contains("Exception", StringComparison.Ordinal) && l.Contains(": ", StringComparison.Ordinal);
        return lines.LastOrDefault(l => l.StartsWith("--->", StringComparison.Ordinal) && IsException(l))
            ?? lines.FirstOrDefault(l => l.StartsWith("Unhandled exception.", StringComparison.Ordinal))
            ?? lines.FirstOrDefault(l => IsException(l) && !l.StartsWith("at ", StringComparison.Ordinal) &&
                !l.StartsWith("---", StringComparison.Ordinal) && !LogPrefixes.Any(p => l.StartsWith(p, StringComparison.Ordinal)));
    }

    /// <summary>A warning when the data folder is on a drive where an SQLite database is easily damaged: a removable drive,
    /// or a FAT/exFAT file system (no journal). Null when the drive is fine or cannot be read.</summary>
    internal static string? DriveWarning(string dataDir)
    {
        try
        {
            var drive = InstallFlow.VolumeOf(dataDir);
            if (!drive.IsReady) return null;
            string format = drive.DriveFormat;
            bool fat = format.Contains("FAT", StringComparison.OrdinalIgnoreCase) || format.Equals("msdos", StringComparison.OrdinalIgnoreCase);
            if (!fat && drive.DriveType != DriveType.Removable) return null;
            return $"The data folder is on {drive.Name} ({format}{(drive.DriveType == DriveType.Removable ? ", removable" : "")}). " +
                "The server's database is easily damaged there if the drive is unplugged or loses power while the server runs. " +
                $"{char.ToUpperInvariant(SafeDrive[0])}{SafeDrive[1..]} is safer; otherwise always stop the server with Q and eject the drive before unplugging it.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or InvalidOperationException or PlatformNotSupportedException)
        { return null; }
    }
}
