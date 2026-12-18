namespace Ro3Emu.Tests;

/// <summary>
/// The game data exported from your own client (data/config and the rest, see README). It is not in git, so tests that
/// need it are skipped when it is missing instead of failing. RO3EMU_NO_CLIENT_DATA=1 treats it as missing even when it
/// is there, to check which tests a public checkout (CI) runs. Tests whose rules do not depend on the real content use
/// the synthetic fixture instead (<see cref="SyntheticData"/>) and always run.
/// </summary>
public static class ClientData
{
    public static string RepoRoot { get; } = FindRepoRoot();

    public static bool Available { get; } = Environment.GetEnvironmentVariable("RO3EMU_NO_CLIENT_DATA") is not ("1" or "true")
        && Directory.Exists(Path.Combine(RepoRoot, "data", "config"));

    public const string SkipReason = "Needs the game data exported from your own client (data/config, see README).";

    /// <summary>
    /// The exported data counts Activity points by the week (DailyActivityService.WeeklyData: every row with
    /// _iPerTaskPoint resets on 105), as the Genesis client's does since 2026-12, rather than by the day.
    /// </summary>
    public static bool WeeklyData { get; } = Available && ReadWeekly();

    private static bool ReadWeekly()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(RepoRoot, "data", "config", "DailyActivityConfig.json")));
        var paying = doc.RootElement.EnumerateObject().Select(p => p.Value)
            .Where(r => r.TryGetProperty("_iPerTaskPoint", out var points) && points.GetDouble() > 0).ToArray();
        return paying.Length > 0 && paying.All(r => r.TryGetProperty("_iResetTimeType", out var reset) && reset.GetDouble() == 105);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Ro3Emu.slnx"))) return dir.FullName;
        return AppContext.BaseDirectory;
    }
}

/// <summary>A fact that needs the exported game data; skipped without it.</summary>
public sealed class ClientDataFactAttribute : FactAttribute
{
    public ClientDataFactAttribute()
    {
        if (!ClientData.Available) Skip = ClientData.SkipReason;
    }
}

/// <summary>A theory that needs the exported game data; skipped without it.</summary>
public sealed class ClientDataTheoryAttribute : TheoryAttribute
{
    public ClientDataTheoryAttribute()
    {
        if (!ClientData.Available) Skip = ClientData.SkipReason;
    }
}

/// <summary>A fact about the daily Activity model of the original data; skipped on weekly data (<see cref="ClientData.WeeklyData"/>).</summary>
public sealed class DailyDataFactAttribute : FactAttribute
{
    public DailyDataFactAttribute()
    {
        if (!ClientData.Available) Skip = ClientData.SkipReason;
        else if (ClientData.WeeklyData) Skip = "The exported data counts Activity points by the week.";
    }
}

/// <summary>A fact about the weekly Activity model (the Genesis client's data); skipped on daily data.</summary>
public sealed class WeeklyDataFactAttribute : FactAttribute
{
    public WeeklyDataFactAttribute()
    {
        if (!ClientData.Available) Skip = ClientData.SkipReason;
        else if (!ClientData.WeeklyData) Skip = "The exported data counts Activity points by the day.";
    }
}
