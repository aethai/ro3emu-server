namespace Ro3Emu.Server.Diagnostics;

/// <summary>GCStart_V2 starts observed during a metrics epoch. Event delivery may lag GC.CollectionCount.</summary>
internal sealed class Gen2Metrics
{
    // Reason and Type are the CLR GCStart payload codes. Keep unknown future reasons in one bounded bucket.
    private static readonly string[] Reasons =
    [
        "allocSmall", "induced", "lowMemory", "empty", "allocLarge", "outOfSpaceSOH", "outOfSpaceLOH",
        "inducedNotForced", "internal", "inducedLowMemory", "inducedCompacting", "lowMemoryHost", "pmFullGC",
        "lowMemoryHostBlocking", "other",
    ];

    private readonly long[] _starts = new long[Reasons.Length];
    private long _blocking;

    internal void Record(uint reason, uint type)
    {
        Interlocked.Increment(ref _starts[reason < Reasons.Length ? (int)reason : Reasons.Length - 1]);
        if (type == 0) Interlocked.Increment(ref _blocking);
    }

    internal object Snapshot()
    {
        var info = GC.GetGCMemoryInfo();
        var reasons = new Dictionary<string, long>();
        for (int i = 0; i < _starts.Length; i++)
        {
            long count = Volatile.Read(ref _starts[i]);
            if (count > 0) reasons.Add(Reasons[i], count);
        }
        return new
        {
            reasons, blocking = Volatile.Read(ref _blocking),
            // These are process gauges at the last GC of any generation, not epoch deltas or the current RSS.
            lastGcIndex = info.Index, lastGeneration = info.Generation,
            info.HeapSizeBytes, info.FragmentedBytes, info.TotalCommittedBytes,
            info.MemoryLoadBytes, info.HighMemoryLoadThresholdBytes,
            largeObjectHeapBytes = info.GenerationInfo[3].SizeAfterBytes,
        };
    }
}
