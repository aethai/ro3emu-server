namespace Ro3Emu.Server.Accounts;

/// <summary>
/// Remembers that the realm's database was closed cleanly: <see cref="AccountStore"/> writes <c>ro3emu.db.clean</c> once its
/// writer and readers stopped without a terminal fault, holding the file's length and write time. The next start takes the
/// marker away at once and skips the startup quick_check when the file is still exactly the one that was closed, with no
/// write-ahead log left, so a large database on a slow disk does not spend minutes reading itself after every restart
/// (issue #667; inferred, server tuning). A crash, a restore or any other change to the file leaves no matching marker,
/// and the check runs.
/// </summary>
internal static class CleanShutdown
{
    private const string Suffix = ".clean";

    /// <summary>Whether the last close was clean and the file is unchanged since; the marker is gone afterwards either way.</summary>
    internal static bool Consume(string databasePath)
    {
        string marker = databasePath + Suffix;
        if (!File.Exists(marker)) return false;
        string? recorded = null;
        try { recorded = File.ReadAllText(marker); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try { File.Delete(marker); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } // a marker left behind must not vouch twice
        var wal = new FileInfo(databasePath + "-wal");
        try { return recorded != null && File.Exists(databasePath) && !(wal.Exists && wal.Length > 0) && recorded == Fingerprint(databasePath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Records a clean close; a failure only means the next start checks the file.</summary>
    internal static void Write(string databasePath)
    {
        try { if (File.Exists(databasePath)) File.WriteAllText(databasePath + Suffix, Fingerprint(databasePath)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Bytes hashed from each end of the file: the header page and the newest pages, so a change within the file
    /// clock's resolution (a few ms on some file systems) that keeps the length still shows.</summary>
    private const int EdgeBytes = 64 * 1024;

    private static string Fingerprint(string databasePath)
    {
        var file = new FileInfo(databasePath);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        using (var stream = new FileStream(databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var buffer = new byte[EdgeBytes];
            hash.AppendData(buffer, 0, stream.ReadAtLeast(buffer, EdgeBytes, throwOnEndOfStream: false));
            if (stream.Length > EdgeBytes)
            {
                stream.Seek(-Math.Min(EdgeBytes, stream.Length - EdgeBytes), SeekOrigin.End);
                hash.AppendData(buffer, 0, stream.ReadAtLeast(buffer, EdgeBytes, throwOnEndOfStream: false));
            }
        }
        return file.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " "
            + file.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + " "
            + Convert.ToHexString(hash.GetHashAndReset());
    }
}
