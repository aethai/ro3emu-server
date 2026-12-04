namespace Ro3Emu.LoadTest;

public sealed record RunnerOptions(string Scenario, int Bots, int TargetBots, int DurationSeconds,
    bool ServerLocal, string? ServerUrl, string? PemPath, string OutputPrefix, string RepositoryRoot)
{
    public string WalkPhase { get; init; } = "realistic";

    /// <summary>--operator-token-file: the remote server's DataDir/operator.token (a copy), for its metrics and GM tool.</summary>
    public string? OperatorTokenPath { get; init; }

    /// <summary>--snapshot-minutes: also save the server's cumulative metrics every N minutes of the run (0 = off).</summary>
    public int SnapshotMinutes { get; init; }
    /// <summary>--cast-interval-ms: S9/S10, the time between one farmer's casts (0 = 205 ms for S9, the capture's 690 ms for S10).</summary>
    public int CastIntervalMs { get; init; }
    /// <summary>--disk-delay-ms: with --server-local, every database commit waits this long (a slow VPS disk; 0 = off).</summary>
    public int DiskDelayMs { get; init; }
    /// <summary>--prefix: the bot account prefix (default: a fresh random one). The same prefix logs the same roles in again.</summary>
    public string? Prefix { get; init; }
    /// <summary>--age-items: S10, every farmer receives this many distinct items in setup (an aged account's bag), one GM
    /// commit each: seed a few dozen roles once, then log them in again with --prefix.</summary>
    public int AgeItems { get; init; }
    /// <summary>--pass: with --server-local, the battle pass earns EXP from play (Pass:Play, Pass:FreePremium), so every kill
    /// pays the pass path an open pass costs on a real realm.</summary>
    public bool Pass { get; init; }
    /// <summary>--dense-map: S9/S10, every farmer goes to this one map (a crowd in one AOI) instead of spreading out.</summary>
    public long? DenseMap { get; init; }
    /// <summary>--all-farmers: S10, every bot farms (no town walkers), for a crowd of fighters on one line.</summary>
    public bool AllFarmers { get; init; }
    /// <summary>--party-size: S10, the farmers form parties of this size (2-5, the client's TeamType.Five) after setup.</summary>
    public int PartySize { get; init; }
    /// <summary>--kits: S9/S10, only these level 99 GM presets (GMCombinationConfig ids), e.g. the fast ranged 3402,5401,5402
    /// for a high cast rate; all presets when absent.</summary>
    public int[]? Kits { get; init; }
    /// <summary>--http-timeout-seconds: the limit of one HTTP call to the server (account setup, GM tool, metrics). Setup
    /// on a loaded server can queue a GM call for over 10 s, which used to fail the whole run.</summary>
    public int HttpTimeoutSeconds { get; init; } = 60;
    public static RunnerOptions Parse(string[] args)
    {
        if (args.Contains("--help") || args.Length == 0)
            throw new ArgumentException("Usage: --scenario S1|S2|S3|S4|S5|S6|S7|S8|S9|S10 (--server-local | --server URL) [--pem PATH] [--operator-token-file PATH] [--bots N] [--duration-seconds N] [--walk-phase realistic|sync] [--snapshot-minutes N] [--cast-interval-ms N] [--disk-delay-ms N] [--prefix NAME] [--age-items N] [--pass] [--dense-map ID] [--all-farmers] [--party-size N] [--kits ID,ID] [--http-timeout-seconds N] [--output PREFIX]");
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool local = false, pass = false, allFarmers = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--server-local") { local = true; continue; }
            if (args[i] == "--pass") { pass = true; continue; }
            if (args[i] == "--all-farmers") { allFarmers = true; continue; }
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length) throw new ArgumentException($"Invalid argument {args[i]}");
            values[args[i]] = args[++i];
        }
        if (values.TryGetValue("--party-size", out var ps) && ps is not ("2" or "3" or "4" or "5"))
            throw new ArgumentException("--party-size is 2-5 (TeamType.Five)");
        if (values.ContainsKey("--party-size") && (!allFarmers || !values.ContainsKey("--dense-map")))
            throw new ArgumentException("--party-size needs --all-farmers and --dense-map (a party farms one map together)");
        if (pass && !local) throw new ArgumentException("--pass needs --server-local (a remote server sets Pass:Play itself)");
        if (values.ContainsKey("--age-items") && values.ContainsKey("--prefix"))
            throw new ArgumentException("--age-items seeds fresh roles once; a reused --prefix already has its items");
        string scenario = values.GetValueOrDefault("--scenario")?.ToUpperInvariant() ?? throw new ArgumentException("--scenario required");
        if (scenario is not ("S1" or "S2" or "S3" or "S4" or "S5" or "S6" or "S7" or "S8" or "S9" or "S10")) throw new ArgumentException("Unknown scenario");
        int target = scenario switch { "S1" or "S3" => 500, "S2" => 300, "S4" => 200, "S5" => 160, "S6" or "S7" or "S8" or "S9" => 100, "S10" => 11, _ => 0 };
        int duration = scenario switch { "S1" or "S4" => 60, "S2" or "S5" => 600, "S6" or "S7" or "S8" or "S9" => 300, "S10" => 3600, _ => 1800 };
        if (values.TryGetValue("--bots", out var b)) target = int.Parse(b);
        int requested = target;
        int qualifiedTarget = scenario switch { "S1" or "S3" => 500, "S4" => 200, "S5" => 160, "S6" or "S7" or "S8" or "S9" => 100, "S10" => 11, _ => 300 };
        if (values.TryGetValue("--duration-seconds", out var d)) duration = int.Parse(d);
        if (requested < 1 || duration < 1) throw new ArgumentException("Bot count and duration must be positive");
        string? url = values.GetValueOrDefault("--server");
        if (local == (url != null)) throw new ArgumentException("Specify exactly one of --server-local and --server URL");
        var repo = FindRepoRoot();
        string phase = values.GetValueOrDefault("--walk-phase", "realistic").ToLowerInvariant();
        if (phase is not ("realistic" or "sync")) throw new ArgumentException("--walk-phase must be realistic or sync");
        var prefix = values.GetValueOrDefault("--output") ?? Path.Combine(repo, ".loadtest", "runs", $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{scenario}-{requested}");
        return new(scenario, requested, qualifiedTarget, duration, local, url,
            values.GetValueOrDefault("--pem"), Path.GetFullPath(prefix), repo)
        {
            WalkPhase = phase, OperatorTokenPath = values.GetValueOrDefault("--operator-token-file"),
            SnapshotMinutes = values.TryGetValue("--snapshot-minutes", out var m) ? int.Parse(m, System.Globalization.CultureInfo.InvariantCulture) : scenario == "S10" ? 10 : 0,
            CastIntervalMs = values.TryGetValue("--cast-interval-ms", out var c) ? int.Parse(c, System.Globalization.CultureInfo.InvariantCulture) : 0,
            DiskDelayMs = values.TryGetValue("--disk-delay-ms", out var disk) ? int.Parse(disk, System.Globalization.CultureInfo.InvariantCulture) : 0,
            Prefix = values.GetValueOrDefault("--prefix"),
            Pass = pass,
            AllFarmers = allFarmers,
            Kits = values.TryGetValue("--kits", out var kitList)
                ? [.. kitList.Split(',').Select(k => int.Parse(k, System.Globalization.CultureInfo.InvariantCulture))] : null,
            PartySize = values.TryGetValue("--party-size", out var size) ? int.Parse(size, System.Globalization.CultureInfo.InvariantCulture) : 0,
            DenseMap = values.TryGetValue("--dense-map", out var dense) ? long.Parse(dense, System.Globalization.CultureInfo.InvariantCulture) : null,
            AgeItems = values.TryGetValue("--age-items", out var age) ? int.Parse(age, System.Globalization.CultureInfo.InvariantCulture) : 0,
            HttpTimeoutSeconds = values.TryGetValue("--http-timeout-seconds", out var timeout)
                ? int.Parse(timeout, System.Globalization.CultureInfo.InvariantCulture) : 60,
        };
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(Environment.CurrentDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Ro3Emu.slnx"))) return dir.FullName;
        throw new DirectoryNotFoundException("Run from the repository root");
    }
}
