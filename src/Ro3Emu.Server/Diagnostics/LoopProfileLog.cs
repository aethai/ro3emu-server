using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Diagnostics;

/// <summary>
/// Writes where the game loop spent its time to the server log every <see cref="ServerOptions.LoopProfileLogMinutes"/>
/// (10; 0 off): busy share, tick percentiles, the tickers and work items that took the most loop time, timers, queue
/// bursts, the database (loop waits and writer time by label), messages, GC, CPU and memory, all over that interval. A
/// host's ordinary log then shows what got slower with uptime or players, without an operator token or a metrics capture
/// (#667, #692: realms reported a tick that climbed with uptime, and only the totals reached us).
/// </summary>
public sealed partial class LoopProfileLog(ServerMetrics metrics, SessionCensus census, MsgCatalog catalog,
    IOptions<ServerOptions> options, ILogger<LoopProfileLog> log) : BackgroundService
{
    private const int Top = 6;
    private const string BurstPrefix = "queue burst: ";
    private JsonElement? _previous;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int minutes = options.Value.LoopProfileLogMinutes;
        if (minutes <= 0) return;
        // A diagnostic must never stop the host (BackgroundServiceExceptionBehavior.StopHost).
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(minutes));
            _previous = TryCapture();
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                // A failed capture keeps the previous one: the next report then covers both intervals (its header says so).
                if (TryCapture() is not { } current) continue;
                try
                {
                    if (_previous is { } previous && Report(previous, current) is { } report) LogProfile(log, report);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested) { LogFailed(log, e); }
                _previous = current;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception e) when (!stoppingToken.IsCancellationRequested) { LogFailed(log, e); }
    }

    private JsonElement? TryCapture()
    {
        try { return Capture(); }
        catch (Exception e) { LogFailed(log, e); return null; }
    }

    // The same names as /ro3emu/metrics (camelCase).
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The metrics snapshot plus every database label's totals (the snapshot lists only the lifetime top ones).</summary>
    internal JsonElement Capture()
    {
        var labels = metrics.DbAccess?.LabelTotals();
        return JsonSerializer.SerializeToElement(new
        {
            metrics = metrics.Snapshot(census.Current),
            loopWaits = labels?.LoopWaits.ToDictionary(x => x.Key, x => new { count = x.Value.Count, ms = x.Value.Ms }),
            writer = labels?.Writer.ToDictionary(x => x.Key, x => new { count = x.Value.Count, ms = x.Value.Ms }),
        }, Json);
    }

    /// <summary>The interval's profile; null when the counters were reset in between (another epoch).</summary>
    internal string? Report(JsonElement beforeCapture, JsonElement afterCapture)
    {
        var before = beforeCapture.GetProperty("metrics");
        var after = afterCapture.GetProperty("metrics");
        if (before.GetProperty("epoch").GetString() != after.GetProperty("epoch").GetString()) return null;
        double seconds = after.GetProperty("elapsedSeconds").GetDouble() - before.GetProperty("elapsedSeconds").GetDouble();
        if (seconds <= 0) return null;
        var loopA = before.GetProperty("loop");
        var loopB = after.GetProperty("loop");
        var text = new StringBuilder();
        text.Append(seconds < 90
            ? string.Create(CultureInfo.InvariantCulture, $"last {seconds:F0} s: ")
            : string.Create(CultureInfo.InvariantCulture, $"last {seconds / 60:F0} min: "));
        AppendHeader(text, loopA, loopB, seconds);
        AppendRuntime(text, before.GetProperty("runtime"), after.GetProperty("runtime"), seconds);
        AppendDeadlines(text, loopA, loopB, seconds);
        AppendReplies(text, before, after, CombatService.UseSkill);
        AppendSkillStages(text, Child(loopA, "skillReplies"), Child(loopB, "skillReplies"));
        AppendReplies(text, before, after, AuctionService.Self);
        AppendTop(text, "tickers (loop time)", SumDiffs(loopA.GetProperty("tickers"), loopB.GetProperty("tickers"), x => x));
        var mapsA = Child(loopA, "mapWork");
        var mapsB = Child(loopB, "mapWork");
        AppendTop(text, "map ticks (lane/scene, included in tickers)", SumDiffs(mapsA, mapsB, x => x, "tick"));
        AppendTop(text, "combat timers (lane/scene, included in work items)", SumDiffs(mapsA, mapsB, x => x, "combat"));
        // Queued items and timers by the method they run; a message's loop time is under the method that dispatches it.
        AppendTop(text, "work items (loop time)", SumDiffs(loopA.GetProperty("itemWork"), loopB.GetProperty("itemWork"), x => x));
        AppendTop(text, "map loops stopped (by the work that stopped them)", SumDiffs(Child(loopA, "parks"), Child(loopB, "parks"), x => x));
        text.Append(CultureInfo.InvariantCulture,
            $"\n  timers (included in work items): {Sum(loopA, loopB, "timerDurationMs") / 1000:F1} s ({Count(loopA, loopB, "timerDurationMs"):F0}x)");
        var slowA = loopA.GetProperty("slowItems");
        var slowB = loopB.GetProperty("slowItems");
        AppendTop(text, "slow items (over 10 ms)", SumDiffs(slowA, slowB, x => x, keep: n => !n.StartsWith(BurstPrefix, StringComparison.Ordinal)));
        AppendBursts(text, SumDiffs(slowA, slowB, x => x[BurstPrefix.Length..], keep: n => n.StartsWith(BurstPrefix, StringComparison.Ordinal)));
        AppendDatabase(text, before.GetProperty("database"), after.GetProperty("database"), beforeCapture, afterCapture);
        // handlingMs runs from a message's dispatch until its handler returns, waits included: not loop time.
        AppendTop(text, "messages (dispatch to handler end, waits included)",
            SumDiffs(before.GetProperty("inbound"), after.GetProperty("inbound"), Message, "handlingMs"));
        return text.ToString();
    }

    private void AppendHeader(StringBuilder text, JsonElement loopA, JsonElement loopB, double seconds)
    {
        var roles = census.Current.Roles;
        int bots = roles.Count(r => r.Bot);
        var (p50, p99, _, _) = Percentiles(loopA.GetProperty("tickDurationMs"), loopB.GetProperty("tickDurationMs"));
        text.Append(CultureInfo.InvariantCulture, $"{roles.Count - bots} online");
        if (bots > 0) text.Append(CultureInfo.InvariantCulture, $" (+{bots} bots)");
        text.Append(CultureInfo.InvariantCulture, $", loop busy {Diff(loopA, loopB, "busyMs") / (seconds * 10):F1}%, ");
        text.Append(CultureInfo.InvariantCulture, $"tick p50 <={p50} ms p99 <={p99} ms, overruns {Diff(loopA, loopB, "overruns"):F0}");
    }

    private string Message(string id) => uint.TryParse(id, out uint msg) ? $"{id} {catalog.Name(msg)}" : id;

    // Both counters cover all lanes. Compare missed deadlines against the planned total, including the ones skipped.
    private static void AppendDeadlines(StringBuilder text, JsonElement a, JsonElement b, double seconds)
    {
        double ticks = Diff(a, b, "ticks"), skipped = Diff(a, b, "skippedTicks");
        if (ticks + skipped <= 0) return;
        var lanes = b.GetProperty("lanes");
        var delay = Percentiles(a.GetProperty("tickStartDelayMs"), b.GetProperty("tickStartDelayMs"));
        text.Append(CultureInfo.InvariantCulture,
            $"\n  deadlines (lanes incl. world={lanes.EnumerateObject().Count()}): {ticks:F0} ticks, {skipped:F0} skipped ({100 * skipped / (ticks + skipped):F3}%)");
        if (delay.Count > 0) text.Append(CultureInfo.InvariantCulture, $", start delay p99 <={delay.P99} ms");
        if (!lanes.TryGetProperty("1", out _)) return;
        var prior = a.GetProperty("lanes");
        double Busy(JsonProperty lane) => Diff(Child(prior, lane.Name), lane.Value, "busyMs") / (seconds * 10);
        var busiest = lanes.EnumerateObject().Where(l => l.Name != "0").MaxBy(Busy);
        double world = Diff(Child(prior, "0"), lanes.GetProperty("0"), "busyMs") / (seconds * 10);
        text.Append(CultureInfo.InvariantCulture, $", world busy {world:F1}%, busiest map lane {busiest.Name} busy {Busy(busiest):F1}%");
        foreach (var lane in lanes.EnumerateObject())
            AppendLane(text, lane.Name, Child(prior, lane.Name), lane.Value);
    }

    private static void AppendLane(StringBuilder text, string name, JsonElement before, JsonElement after)
    {
        var work = Percentiles(Child(before, "tickDurationMs"), after.GetProperty("tickDurationMs"));
        var delay = Percentiles(Child(before, "tickStartDelayMs"), after.GetProperty("tickStartDelayMs"));
        double skipped = Diff(before, after, "skippedTicks");
        if (work.Count + delay.Count + skipped <= 0) return;
        text.Append(CultureInfo.InvariantCulture,
            $"\n  lane {name}: {work.Count:F0} ticks, {skipped:F0} skipped, tick p50 <={work.P50} ms p99 <={work.P99} ms, {work.Above50:F0} over 50 ms");
        if (delay.Count > 0) text.Append(CultureInfo.InvariantCulture, $", start delay p99 <={delay.P99} ms");
    }

    // Server-side time through the first same-id socket reply. This excludes the trip back to the client.
    private void AppendReplies(StringBuilder text, JsonElement before, JsonElement after, uint message)
    {
        string id = message.ToString(CultureInfo.InvariantCulture);
        var a = Child(Child(before.GetProperty("inbound"), id), "wireReplyMs");
        var b = Child(Child(after.GetProperty("inbound"), id), "wireReplyMs");
        if (b.ValueKind != JsonValueKind.Object) return;
        var replies = Percentiles(a, b);
        if (replies.Count <= 0) return;
        text.Append(CultureInfo.InvariantCulture,
            $"\n  wire reply (receive to send) {Message(id)}: n={replies.Count:F0}, p99 <={replies.P99} ms, {replies.Above50:F0} over 50 ms");
    }

    internal static void AppendSkillStages(StringBuilder text, JsonElement before, JsonElement after)
    {
        var stages = Child(after, "stages");
        if (stages.ValueKind != JsonValueKind.Object || Diff(before, after, "count") <= 0) return;
        var previous = Child(before, "stages");
        text.Append(CultureInfo.InvariantCulture,
            $"\n  skill replies {CombatService.UseSkill}: {Diff(before, after, "slow"):F0} >= {Number(after, "thresholdMs"):F0} ms, stage p99 upper bounds (ms):");
        foreach (var stage in stages.EnumerateObject())
        {
            var delta = Percentiles(Child(previous, stage.Name), stage.Value);
            if (delta.Count > 0) text.Append(CultureInfo.InvariantCulture, $" {stage.Name}={delta.P99}");
        }
    }

    private static double Diff(JsonElement a, JsonElement b, string name) => Number(b, name) - Number(a, name);

    private static double Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static double Sum(JsonElement a, JsonElement b, string histogram) => Diff(Child(a, histogram), Child(b, histogram), "sum");

    private static double Count(JsonElement a, JsonElement b, string histogram) => Diff(Child(a, histogram), Child(b, histogram), "count");

    private static JsonElement Child(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    /// <summary>The interval's tick percentiles from the two cumulative histograms (bucket upper bounds, ms).</summary>
    private static (string P50, string P99, double Count, double Above50) Percentiles(JsonElement a, JsonElement b)
    {
        var bounds = b.GetProperty("bounds").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        var after = b.GetProperty("buckets").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        // A message first seen within this interval has no previous histogram.
        double[] before = a.ValueKind == JsonValueKind.Object
            ? [.. a.GetProperty("buckets").EnumerateArray().Select(x => x.GetDouble())] : [];
        var counts = after.Select((c, i) => c - (i < before.Length ? before[i] : 0)).ToArray();
        double total = counts.Sum();
        string At(double share)
        {
            double seen = 0;
            for (int i = 0; i < counts.Length; i++)
                if ((seen += counts[i]) >= total * share) return bounds[i] > 1e9 ? "inf" : bounds[i].ToString(CultureInfo.InvariantCulture);
            return "?";
        }
        return total <= 0 ? ("?", "?", 0, 0) : (At(0.5), At(0.99), total, counts.Where((_, i) => bounds[i] > 50).Sum());
    }

    /// <summary>Time per entry over the interval (the histograms' sums, ms), largest first.</summary>
    private static List<(string Name, double Ms, double Count)> SumDiffs(JsonElement a, JsonElement b, Func<string, string> name,
        string? histogram = null, Func<string, bool>? keep = null)
    {
        var rows = new List<(string, double, double)>();
        if (b.ValueKind != JsonValueKind.Object) return rows;
        foreach (var entry in b.EnumerateObject())
        {
            if (keep != null && !keep(entry.Name)) continue;
            var now = histogram == null ? entry.Value : Child(entry.Value, histogram);
            double ms = Number(now, "sum"), count = Number(now, "count");
            if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty(entry.Name, out var old))
            {
                var then = histogram == null ? old : Child(old, histogram);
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

    // A queue burst records how many queued items ran each kind of work, not milliseconds.
    private static void AppendBursts(StringBuilder text, List<(string Name, double Items, double Bursts)> rows)
    {
        if (rows.Count == 0) return;
        text.Append("\n  queue bursts (queued items): ");
        text.AppendJoin(", ", rows.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Name} {r.Items:F0} in {r.Bursts:F0} bursts")));
    }

    private static void AppendRuntime(StringBuilder text, JsonElement a, JsonElement b, double seconds)
    {
        text.Append(CultureInfo.InvariantCulture,
            $", CPU {Diff(a, b, "processCpuSeconds") / seconds:F2} cores, gen2 GC {Diff(a, b, "gen2"):F0}");
        text.Append(CultureInfo.InvariantCulture,
            $" (all GC pauses {Diff(a, b, "pauseMs") / 1000:F1} s), memory {Number(b, "workingSetBytes") / (1024 * 1024):F0} MB");
        AppendGc(text, Child(a, "gc"), Child(b, "gc"));
    }

    private static void AppendGc(StringBuilder text, JsonElement a, JsonElement b)
    {
        if (b.ValueKind != JsonValueKind.Object) return;
        const double MiB = 1024 * 1024;
        text.Append(CultureInfo.InvariantCulture,
            $"\n  last GC (MiB): heap {Number(b, "heapSizeBytes") / MiB:F0}, fragmented {Number(b, "fragmentedBytes") / MiB:F0}, committed {Number(b, "totalCommittedBytes") / MiB:F0}");
        text.Append(CultureInfo.InvariantCulture,
            $", LOH {Number(b, "largeObjectHeapBytes") / MiB:F0}, load {Number(b, "memoryLoadBytes") / MiB:F0}/{Number(b, "highMemoryLoadThresholdBytes") / MiB:F0}");
        var before = Child(a, "reasons");
        var after = Child(b, "reasons");
        if (after.ValueKind != JsonValueKind.Object) return;
        text.Append(CultureInfo.InvariantCulture, $", gen2 starts (blocking {Diff(a, b, "blocking"):F0})");
        foreach (var reason in after.EnumerateObject())
        {
            double count = Diff(before, after, reason.Name);
            if (count > 0) text.Append(CultureInfo.InvariantCulture, $" {reason.Name}={count:F0}");
        }
    }

    private static void AppendDatabase(StringBuilder text, JsonElement a, JsonElement b, JsonElement labelsA, JsonElement labelsB)
    {
        var before = Child(a, "routedAccess");
        var access = Child(b, "routedAccess");
        if (access.ValueKind != JsonValueKind.Object) return; // no database metrics on this host
        double blocked = Diff(before, access, "legacyLoopBlockedMs");
        double writer = Diff(before, access, "writerExecutionMs");
        text.Append(CultureInfo.InvariantCulture, $"\n  database: loop waited {blocked / 1000:F1} s, writer busy {writer / 1000:F1} s");
        AppendLabels(text, "loop waits", Child(labelsA, "loopWaits"), Child(labelsB, "loopWaits"));
        AppendLabels(text, "writer", Child(labelsA, "writer"), Child(labelsB, "writer"));
    }

    /// <summary>The interval's top labels from two full cumulative label maps ({label: {count, ms}}).</summary>
    private static void AppendLabels(StringBuilder text, string title, JsonElement a, JsonElement b)
    {
        if (b.ValueKind != JsonValueKind.Object) return;
        var rows = new List<(string Label, double Ms, double Count)>();
        foreach (var x in b.EnumerateObject())
        {
            var then = Child(a, x.Name);
            double ms = Number(x.Value, "ms") - Number(then, "ms");
            if (ms > 0) rows.Add((x.Name, ms, Number(x.Value, "count") - Number(then, "count")));
        }
        if (rows.Count == 0) return;
        text.Append(CultureInfo.InvariantCulture, $"; {title}: ");
        text.AppendJoin(", ", rows.OrderByDescending(r => r.Ms).Take(3)
            .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Label} {r.Ms / 1000:F1} s ({r.Count:F0}x)")));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Loop profile could not be written")]
    private static partial void LogFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Loop profile, {Report}")]
    private static partial void LogProfile(ILogger logger, string report);
}
