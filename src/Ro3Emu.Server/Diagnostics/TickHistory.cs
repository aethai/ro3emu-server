using System.Diagnostics;

namespace Ro3Emu.Server.Diagnostics;

/// <summary>One interval between successive tick completions. BusyMs is the same measure as the panel.
/// Other columns overlap: in particular a process GC pause or scheduler delay may fall inside a lock or idle wait.</summary>
internal readonly record struct TickSample(
    DateTime EndUtc, double WindowMs, double BusyMs, double StartDelayMs, double? ThreadCpuMs, double? RunQueueMs,
    double ProcessGcMs, int Gen2, double IdleWaitMs, double ParkMs, int LifecycleWaits, double LifecycleMs,
    double LongestLockMs, string? LockSite, double TimerMs, double TickerMs, double QueuedWorkMs,
    int Items, int QueueDepth, string? LongestWork, double LongestWorkMs);

/// <summary>Single writer per lane. Only a detached snapshot crosses to the file writer.</summary>
internal sealed class TickHistory : IDisposable
{
    internal const int Capacity = 600;
    // Keep a full report of history behind a peak while the next 30 seconds arrive at 20 Hz.
    private readonly TickSample[] _ring = new TickSample[2 * Capacity];
    private readonly LaneClock _clock = new();
    private readonly TickRecorder _recorder;
    private readonly int _lane;
    private (long CpuNs, long QueueNs) _previous;
    private TimeSpan _paused;
    private long _end, _locks, _longestLock, _park, _idle, _timers, _longestWork;
    private long _next, _lastReport = -1, _pending = -1;
    private int _gen2, _waits;
    private double _peak;
    private string? _site, _work;

    internal TickHistory(TickRecorder recorder, int lane)
    {
        _lane = lane;
        _recorder = recorder;
        _previous = _clock.Read();
        _paused = GC.GetTotalPauseDuration();
        _gen2 = GC.CollectionCount(2);
        _end = Stopwatch.GetTimestamp();
    }

    internal void LockWait(long ticks, string site)
    {
        _waits++;
        _locks += ticks;
        if (ticks <= _longestLock) return;
        _longestLock = ticks;
        _site = site;
    }

    internal void Park(long start) => _park += Stopwatch.GetTimestamp() - start;
    internal void Idle(long start) => _idle += Stopwatch.GetTimestamp() - start;
    internal void Timer(long ticks, string name)
    {
        _timers += ticks;
        Work(ticks, name);
    }

    internal void Work(long ticks, string name)
    {
        if (ticks <= _longestWork) return;
        _longestWork = ticks;
        _work = name;
    }

    private static double Ms(long ticks) => Math.Round(ticks * 1000d / Stopwatch.Frequency, 3);
    internal static double? Delta(long prior, long current) =>
        prior < 0 || current < prior ? null : Math.Round((current - prior) / 1e6, 3);

    internal void Finish(long end, long start, long tickerStart, long itemTicks, long queuedTicks,
        double delay, int items, int depth)
    {
        var current = _clock.Read();
        var paused = GC.GetTotalPauseDuration();
        int gen2 = GC.CollectionCount(2);
        var sample = new TickSample(DateTime.UtcNow, Ms(end - _end), Ms(itemTicks + end - start), Math.Round(delay, 3),
            Delta(_previous.CpuNs, current.CpuNs), Delta(_previous.QueueNs, current.QueueNs),
            Math.Round((paused - _paused).TotalMilliseconds, 3), gen2 - _gen2, Ms(_idle), Ms(_park), _waits,
            Ms(_locks), Ms(_longestLock), _site, Ms(_timers), Ms(end - tickerStart), Ms(queuedTicks),
            items, depth, _work, Ms(_longestWork));
        _previous = current;
        _paused = paused;
        _gen2 = gen2;
        _end = end;
        _waits = 0;
        _idle = _park = _locks = _longestLock = _timers = _longestWork = 0;
        _site = _work = null;
        Append(sample, end);
    }

    internal void Append(TickSample sample, long end)
    {
        long index = _next++;
        _ring[index % _ring.Length] = sample;
        double severity = Math.Max(sample.BusyMs, sample.StartDelayMs);
        if (severity >= _recorder.Threshold)
        {
            if (_lastReport < 0 || severity >= _peak * 2)
            {
                Capture(index, end);
                return;
            }
            if (_pending < 0 || severity >= Severity(_pending)) _pending = index;
        }
        // Even a quiet tick must release a pending peak. Flush before the ring overwrites its history.
        if (_pending >= 0 && (index - _pending >= Capacity || Stopwatch.GetElapsedTime(_lastReport, end) >= TimeSpan.FromSeconds(30)))
            Capture(_pending, end);
    }

    private double Severity(long index)
    {
        ref readonly var sample = ref _ring[index % _ring.Length];
        return Math.Max(sample.BusyMs, sample.StartDelayMs);
    }

    private void Capture(long index, long end)
    {
        _lastReport = end;
        _peak = Severity(index);
        _pending = -1;
        int count = (int)Math.Min(Capacity, index + 1);
        var copy = new TickSample[count];
        int first = (int)((index + 1 - count) % _ring.Length);
        int n = Math.Min(count, _ring.Length - first);
        Array.Copy(_ring, first, copy, 0, n);
        Array.Copy(_ring, 0, copy, n, count - n);
        _recorder.Submit(_lane, copy);
    }

    public void Dispose()
    {
        _clock.Dispose();
        if (_pending >= 0) Capture(_pending, Stopwatch.GetTimestamp());
    }
}
