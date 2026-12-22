using System.Diagnostics;
using System.Runtime.CompilerServices;
using Ro3Emu.Server.Diagnostics;

namespace Ro3Emu.Server.Game;

public sealed partial class GameLoop
{
    private TickRecorder? _recorder;

    internal GameLoop WithRecorder(TickRecorder? recorder)
    {
        _recorder = recorder;
        return this;
    }

    // Only lane threads have a history. A failed immediate acquisition is timed through takeover,
    // including any time this thread was descheduled. No shared counter on the uncontended path.
    private LifecycleScope EnterLifecycle([CallerMemberName] string site = "")
    {
        if (_recorder != null && CurrentLane?.History is { } history)
        {
            if (!Monitor.TryEnter(_lifecycle))
            {
                long start = Stopwatch.GetTimestamp();
                Monitor.Enter(_lifecycle);
                history.LockWait(Stopwatch.GetTimestamp() - start, site);
            }
        }
        else Monitor.Enter(_lifecycle);
        return new LifecycleScope(_lifecycle);
    }

    private readonly ref struct LifecycleScope(object gate)
    {
        public void Dispose() => Monitor.Exit(gate);
    }
}
