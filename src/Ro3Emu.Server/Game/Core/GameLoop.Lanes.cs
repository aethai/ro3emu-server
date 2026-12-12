using System.Collections.Concurrent;

namespace Ro3Emu.Server.Game;

public sealed partial class GameLoop
{
    /// <summary>
    /// One thread of the loop with its own queue, timers, tickers and tick phase. Today the loop has one lane, which runs
    /// every logical loop (<see cref="LoopShards"/>); stage E2.3 (re/arch-review-2026-12-01/E2.3-threads.md) gives each
    /// logical loop a lane of its own behind Loops:Threads. Admission, drain and permits stay the loop's.
    /// </summary>
    private sealed class Lane(int index, Thread thread)
    {
        /// <summary>The logical loop the lane runs (<see cref="LoopShards.World"/> for lane 0).</summary>
        public int Index { get; } = index;
        public Thread Thread { get; } = thread;
        public BlockingCollection<(SendOrPostCallback Callback, object? State, long EnqueuedAt, WorkPermit Permit)> Queue { get; } = [];
        public AutoResetEvent WorkAvailable { get; } = new(false);
        public List<IGameTicker> Tickers { get; } = [];
        public IGameTicker[] TickersSnapshot { get; set; } = [];
        // Ordered by deadline, then by the order they were scheduled in (Seq).
        public PriorityQueue<Func<Task>, (TimeSpan Due, long Seq)> Timers { get; } = new();
        public long TimerSeq;
        public TimeSpan LastTick;
        /// <summary>The last tick's time: a timer due by then that the tick did not start is a leftover (Run).</summary>
        public TimeSpan LeftoverDueBy = TimeSpan.MinValue;
        public long LeftoverSeq;
        public bool LeftoversRefused;
        public TimeSpan NextTick = TickInterval;
    }
}
