using System.Diagnostics;

namespace Ro3Emu.Server.Diagnostics;

// Each stamp ends an interval. Keep the order identical to the path through the gate, map and socket.
internal enum SkillStep
{
    Decode, WorldQueue, Dispatch, MapHop, Route, RoleWait, Interactions, PriorHit, CastGate,
    ShownHit, StateLock, Cast, Enqueue, WriterQueue, Batch, Socket
}

/// <summary>One 31102 reply. No request body, connection, character or task is retained by the transport.</summary>
internal sealed class SkillReplyTrace(long receivedAt, SkillReplyMetrics profile, int thresholdMs)
{
    private readonly long[] _ends = new long[(int)SkillStep.Socket + 1];
    internal static SkillReplyTrace? Current => ServerMetrics.Request.Value is { Active: true } request ? request.Skill : null;

    internal void Mark(SkillStep step, long at = 0)
    {
        // A nested cast, or work inherited by a callback, cannot move an already recorded boundary.
        if (Volatile.Read(ref _ends[(int)SkillStep.Enqueue]) != 0) return;
        Interlocked.CompareExchange(ref _ends[(int)step], at == 0 ? Stopwatch.GetTimestamp() : at, 0);
    }

    internal void Sent(long batchStart, long sendStart, long end)
    {
        // A frame may join a batch already in progress. Never charge time before it entered the queue.
        _ends[(int)SkillStep.WriterQueue] = batchStart;
        _ends[(int)SkillStep.Batch] = sendStart;
        _ends[(int)SkillStep.Socket] = end;
        profile.Record(receivedAt, _ends, thresholdMs);
    }
}

/// <summary>Per metrics epoch. Histograms cover every measured reply. Keep only the last 128 slow paths.</summary>
internal sealed class SkillReplyMetrics
{
    private static readonly string[] Names = Enum.GetNames<SkillStep>();
    private readonly FixedHistogram[] _stages = [.. Names.Select(_ => new FixedHistogram())];
    private readonly Sample?[] _recent = new Sample?[128];
    private long _slow, _count;
    private sealed record Sample(long Sequence, DateTimeOffset EndUtc, double TotalMs, string Longest, double[] Ms);

    internal void Record(long received, long[] ends, int thresholdMs)
    {
        double total = Stopwatch.GetElapsedTime(received, ends[^1]).TotalMilliseconds;
        double[]? durations = total >= thresholdMs ? new double[Names.Length] : null;
        long previous = received;
        var elapsed = TimeSpan.Zero;
        int longest = 0;
        for (int i = 0; i < ends.Length; i++)
        {
            long at = ends[i];
            if (at == 0) continue; // e.g. a refusal before Cast. Attribute elapsed time to the next observed boundary.
            at = Math.Clamp(at, previous, ends[^1]);
            // Convert each boundary from the same origin. Rounding each interval separately
            // loses a fraction of a TimeSpan tick per step on high-frequency clocks.
            var next = Stopwatch.GetElapsedTime(received, at);
            double ms = (next - elapsed).TotalMilliseconds;
            elapsed = next;
            _stages[i].Record(ms);
            if (durations != null)
            {
                durations[i] = ms;
                if (ms > durations[longest]) longest = i;
            }
            previous = at;
        }
        Interlocked.Increment(ref _count);
        if (durations == null) return;
        long seq = Interlocked.Increment(ref _slow);
        var endUtc = TimeProvider.System.GetUtcNow() - Stopwatch.GetElapsedTime(ends[^1]);
        Volatile.Write(ref _recent[(seq - 1) % _recent.Length], new Sample(seq, endUtc, total, Names[longest], durations));
    }

    internal object Snapshot(int thresholdMs) => new
    {
        thresholdMs, count = Volatile.Read(ref _count), slow = Volatile.Read(ref _slow),
        order = Names, stages = Names.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => _stages[x.i].Snapshot()),
        recent = _recent.Where(x => x != null).OrderBy(x => x!.Sequence).ToArray(),
    };
}
