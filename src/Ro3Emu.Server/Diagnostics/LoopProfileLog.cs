using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Diagnostics;

/// <summary>
/// Writes where the game loop spent its time to the server log every <see cref="ServerOptions.LoopProfileLogMinutes"/>
/// (10; 0 off): busy share, tick percentiles, the tickers, messages and slow work items that took the most loop time,
/// loop waits on the database, GC, CPU and memory, all over that interval. A host's ordinary log then shows what got
/// slower with uptime or players, without an operator token or a metrics capture (#667, #692: realms reported a tick
/// that climbed with uptime, and only the totals reached us).
/// </summary>
public sealed partial class LoopProfileLog(ServerMetrics metrics, SessionCensus census, MsgCatalog catalog,
    IOptions<ServerOptions> options, ILogger<LoopProfileLog> log) : BackgroundService
{
    private const int Top = 6;
    private JsonElement? _previous;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int minutes = options.Value.LoopProfileLogMinutes;
        if (minutes <= 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(minutes));
        try { _previous = Capture(); } catch (Exception e) when (e is not OperationCanceledException) { LogFailed(log, e); }
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                // A diagnostic must never stop the host (BackgroundServiceExceptionBehavior.StopHost).
                try
                {
                    var current = Capture();
                    if (_previous is { } previous && Report(previous, current) is { } report) LogProfile(log, minutes, report);
                    _previous = current;
                }
                catch (Exception e) when (e is not OperationCanceledException) { LogFailed(log, e); }
            }
        }
        catch (OperationCanceledException) { }
    }

    // The same names as /ro3emu/metrics (camelCase).
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal JsonElement Capture() => JsonSerializer.SerializeToElement(metrics.Snapshot(census.Current), Json);

    /// <summary>The interval's profile; null when the counters were reset in between (another epoch).</summary>
    internal string? Report(JsonElement before, JsonElement after)
    {
        if (before.GetProperty("epoch").GetString() != after.GetProperty("epoch").GetString()) return null;
        double seconds = after.GetProperty("elapsedSeconds").GetDouble() - before.GetProperty("elapsedSeconds").GetDouble();
        if (seconds <= 0) return null;
        var loopA = before.GetProperty("loop");
        var loopB = after.GetProperty("loop");
        var text = new StringBuilder();
        var (p50, p99) = Percentiles(loopA.GetProperty("tickDurationMs"), loopB.GetProperty("tickDurationMs"));
        text.Append(CultureInfo.InvariantCulture, $"{Online()} online, loop busy {Diff(loopA, loopB, "busyMs") / (seconds * 10):F1}%, ");
        text.Append(CultureInfo.InvariantCulture, $"tick p50 <={p50} ms p99 <={p99} ms, overruns {Diff(loopA, loopB, "overruns"):F0}");
        AppendRuntime(text, before.GetProperty("runtime"), after.GetProperty("runtime"), seconds);
        AppendTop(text, "tickers", SumDiffs(loopA.GetProperty("tickers"), loopB.GetProperty("tickers"), x => x));
        AppendTop(text, "messages", SumDiffs(before.GetProperty("inbound"), after.GetProperty("inbound"), Message, "handlingMs"));
        AppendTop(text, "work items", SumDiffs(loopA.GetProperty("itemWork"), loopB.GetProperty("itemWork"), x => x));
        AppendTop(text, "slow items (over 10 ms)", SumDiffs(loopA.GetProperty("slowItems"), loopB.GetProperty("slowItems"), x => x));
        AppendDatabase(text, before.GetProperty("database"), after.GetProperty("database"));
        return text.ToString();
    }

    private int Online() => census.Current.Roles.Count(r => !r.Bot);

    private string Message(string id) => uint.TryParse(id, out uint msg) ? $"{id} {catalog.Name(msg)}" : id;

    private static double Diff(JsonElement a, JsonElement b, string name) => Number(b, name) - Number(a, name);

    private static double Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    /// <summary>The interval's tick percentiles from the two cumulative histograms (bucket upper bounds, ms).</summary>
    private static (string P50, string P99) Percentiles(JsonElement a, JsonElement b)
    {
        var bounds = b.GetProperty("bounds").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        var after = b.GetProperty("buckets").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        var before = a.GetProperty("buckets").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        var counts = after.Select((c, i) => c - (i < before.Length ? before[i] : 0)).ToArray();
        double total = counts.Sum();
        string At(double share)
        {
            double seen = 0;
            for (int i = 0; i < counts.Length; i++)
                if ((seen += counts[i]) >= total * share) return bounds[i] > 1e9 ? "inf" : bounds[i].ToString(CultureInfo.InvariantCulture);
            return "?";
        }
        return total <= 0 ? ("?", "?") : (At(0.5), At(0.99));
    }

    /// <summary>Loop time per entry over the interval (the histograms' sums, ms), largest first.</summary>
    private static List<(string Name, double Ms, double Count)> SumDiffs(JsonElement a, JsonElement b, Func<string, string> name,
        string? histogram = null)
    {
        var rows = new List<(string, double, double)>();
        foreach (var entry in b.EnumerateObject())
        {
            var now = histogram == null ? entry.Value : entry.Value.GetProperty(histogram);
            double ms = Number(now, "sum"), count = Number(now, "count");
            if (a.TryGetProperty(entry.Name, out var old))
            {
                var then = histogram == null ? old : old.GetProperty(histogram);
                ms -= Number(then, "sum");
                count -= Number(then, "count");
            }
            if (ms > 0) rows.Add((name(entry.Name), ms, count));
        }
        return [.. rows.OrderByDescending(r => r.Item2).Take(Top)];
    }

    private static void AppendTop(StringBuilder text, string title, List<(string Name, double Ms, double Count)> rows)
    {
        if (rows.Count == 0) return;
        text.Append(CultureInfo.InvariantCulture, $"\n  {title}: ");
        text.AppendJoin(", ", rows.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Name} {r.Ms / 1000:F1} s ({r.Count:F0}x)")));
    }

    private static void AppendRuntime(StringBuilder text, JsonElement a, JsonElement b, double seconds)
    {
        text.Append(CultureInfo.InvariantCulture,
            $", CPU {Diff(a, b, "processCpuSeconds") / seconds:F2} cores, gen2 GC {Diff(a, b, "gen2"):F0}");
        text.Append(CultureInfo.InvariantCulture,
            $" (pauses {Diff(a, b, "pauseMs") / 1000:F1} s), memory {Number(b, "workingSetBytes") / (1024 * 1024):F0} MB");
    }

    private static void AppendDatabase(StringBuilder text, JsonElement a, JsonElement b)
    {
        var access = b.GetProperty("routedAccess");
        if (access.ValueKind != JsonValueKind.Object) return; // no database metrics on this host
        double blocked = Diff(a.GetProperty("routedAccess"), access, "legacyLoopBlockedMs");
        double writer = Diff(a.GetProperty("routedAccess"), access, "writerExecutionMs");
        text.Append(CultureInfo.InvariantCulture, $"\n  database: loop waited {blocked / 1000:F1} s, writer busy {writer / 1000:F1} s");
        if (access.TryGetProperty("loopWaits", out var waits) && waits.ValueKind == JsonValueKind.Array && waits.GetArrayLength() > 0)
        {
            text.Append("; loop waits since start: ");
            text.AppendJoin(", ", waits.EnumerateArray().Take(3).Select(w => string.Create(CultureInfo.InvariantCulture,
                $"{w.GetProperty("label").GetString()} {Number(w, "ms") / 1000:F1} s (max {Number(w, "maxMs"):F0} ms)")));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Loop profile could not be written")]
    private static partial void LogFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Loop profile, last {Minutes} min: {Report}")]
    private static partial void LogProfile(ILogger logger, int minutes, string report);
}
