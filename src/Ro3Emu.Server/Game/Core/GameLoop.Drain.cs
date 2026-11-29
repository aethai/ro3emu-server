using System.Diagnostics;

namespace Ro3Emu.Server.Game;

public sealed partial class GameLoop
{
    /// <summary>How often a waiting stop reports what is still running.</summary>
    internal static readonly TimeSpan DrainProgressInterval = TimeSpan.FromSeconds(5);

    private long _drainStartedAt;

    /// <summary>
    /// The whole stop's budget (Ro3Emu:ShutdownDrainSeconds): the game gate's logouts and the loop's own drain share it,
    /// counted from <see cref="Quiesce"/>, so a stop takes at most this long however its steps divide it. Real time, not
    /// the game clock: it bounds waiting on disk writes.
    /// </summary>
    public TimeSpan DrainBudget { get; set; } = TimeSpan.FromSeconds(5);

    internal GameLoop WithDrainBudget(TimeSpan budget)
    {
        DrainBudget = budget;
        return this;
    }

    /// <summary>Time left of <see cref="DrainBudget"/>; the count starts at the first call if nothing quiesced the loop.</summary>
    public TimeSpan DrainRemaining()
    {
        long started = Interlocked.CompareExchange(ref _drainStartedAt, Stopwatch.GetTimestamp(), 0);
        if (started == 0) started = Interlocked.Read(ref _drainStartedAt);
        var left = DrainBudget - Stopwatch.GetElapsedTime(started);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    private void StartDrainClock() => Interlocked.CompareExchange(ref _drainStartedAt, Stopwatch.GetTimestamp(), 0);

    /// <summary>
    /// The loop's own last stretch: the final logouts' continuations still run after the gates used up the budget, as the
    /// fixed 5 seconds did before the budget existed. Stays inside the host's 30 seconds after the budget.
    /// </summary>
    internal static readonly TimeSpan FinalDrainWindow = TimeSpan.FromSeconds(5);

    /// <summary>Waits for the loop thread to finish its drain within the budget, logging progress meanwhile.</summary>
    private async Task WaitForDrainAsync(CancellationToken cancellationToken)
    {
        long finalStart = Stopwatch.GetTimestamp();
        TimeSpan Left()
        {
            var final = FinalDrainWindow - Stopwatch.GetElapsedTime(finalStart);
            var left = DrainRemaining();
            return left > final ? left : final > TimeSpan.Zero ? final : TimeSpan.Zero;
        }
        while (true)
        {
            if (_workerExited.Task.IsCompleted) return;
            var left = Left();
            if (left == TimeSpan.Zero) throw new TimeoutException();
            try
            {
                await _workerExited.Task.WaitAsync(left < DrainProgressInterval ? left : DrainProgressInterval, cancellationToken);
                return;
            }
            catch (TimeoutException) when (Left() > TimeSpan.Zero)
            {
                if (!_log.IsEnabled(LogLevel.Information)) continue;
                var debt = DrainStatus;
                double seconds = Left().TotalSeconds;
                LogDrainProgress(_log, debt.Outstanding, debt.Queued, seconds);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Shutdown: the game loop still finishes {Outstanding} operations ({Queued} queued), {Seconds:F0} s left")]
    private static partial void LogDrainProgress(ILogger logger, int outstanding, int queued, double seconds);
}
