using System.Collections.Concurrent;
using System.Diagnostics;

namespace Ro3Emu.Server.Diagnostics;

/// <summary>Two slices of lane time already measured by GameLoop. Not additional busy time, CPU time, or latency.
/// The key is the physical lane and WorldScene at execution. Never resolve a map from diagnostics: that could
/// place a retired instance again. Bound the number of short-lived scenes retained until the next reset.</summary>
internal sealed class MapWorkMetrics
{
    internal const int Limit = 512;
    private readonly ConcurrentDictionary<(int Lane, long Scene), Totals> _maps = new();
    private readonly Totals _other = new();
    private volatile bool _full;

    internal void Record(int lane, long scene, long ticks, bool combat)
    {
        if (!_maps.TryGetValue((lane, scene), out var totals)) totals = Add(lane, scene);
        if (combat) totals.Combat.Add(ticks);
        else totals.Tick.Add(ticks);
    }

    private Totals Add(int lane, long scene)
    {
        if (_full) return _maps.GetValueOrDefault((lane, scene)) ?? _other;
        lock (_maps)
        {
            if (_maps.TryGetValue((lane, scene), out var known)) return known;
            if (_maps.Count < Limit) return _maps[(lane, scene)] = new();
            _full = true;
            return _other;
        }
    }

    internal Dictionary<string, object> Snapshot()
    {
        var result = _maps.ToDictionary(pair => FormattableString.Invariant($"{pair.Key.Lane}/{pair.Key.Scene}"),
            pair => pair.Value.Snapshot());
        if (_full) result["(other)"] = _other.Snapshot();
        return result;
    }

    private sealed class Totals
    {
        public readonly Counter Tick = new(), Combat = new();
        public object Snapshot() => new { tick = Tick.Snapshot(), combat = Combat.Snapshot() };
    }

    private sealed class Counter
    {
        private long _count, _ticks;

        public void Add(long ticks)
        {
            Interlocked.Add(ref _ticks, ticks);
            Interlocked.Increment(ref _count);
        }

        public object Snapshot() => new
        {
            count = Volatile.Read(ref _count),
            sum = Volatile.Read(ref _ticks) * 1000d / Stopwatch.Frequency,
        };
    }
}
