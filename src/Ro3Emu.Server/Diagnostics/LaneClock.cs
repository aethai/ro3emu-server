using System.Buffers.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ro3Emu.Server.Diagnostics;

/// <summary>Called only by the measured lane. Missing kernel counters must never stop the loop.</summary>
internal sealed partial class LaneClock : IDisposable
{
    private SafeFileHandle? _sched;
    private bool _failed;

    internal LaneClock()
    {
        if (!OperatingSystem.IsLinux()) return;
        try { _sched = File.OpenHandle("/proc/thread-self/schedstat", FileMode.Open, FileAccess.Read, FileShare.ReadWrite); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    internal (long CpuNs, long QueueNs) Read()
    {
        if (!_failed)
        {
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    long delay = RunQueue();
                    // CLOCK_THREAD_CPUTIME_ID on Linux x64 and arm64.
                    if (ThreadTime(3, out var ts) == 0) return (ts.Seconds * 1_000_000_000L + ts.Nanoseconds, delay);
                }
                else if (OperatingSystem.IsWindows() && GetThreadTimes(-2, out _, out _, out long kernel, out long user) != 0)
                    return ((kernel + user) * 100, -1);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
            _failed = true;
        }
        return (-1, -1);
    }

    private long RunQueue()
    {
        if (_sched == null) return -1;
        Span<byte> bytes = stackalloc byte[128];
        try
        {
            int length = RandomAccess.Read(_sched, bytes, 0);
            if (ParseDelay(bytes[..length]) is long delay) return delay;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
        Dispose();
        return -1;
    }

    internal static long? ParseDelay(ReadOnlySpan<byte> row)
    {
        var rest = row.TrimStart((byte)' ');
        if (!Utf8Parser.TryParse(rest, out long cpu, out int n) || cpu < 0 || rest.Length <= n || rest[n] != ' ') return null;
        rest = rest[n..].TrimStart((byte)' ');
        if (!Utf8Parser.TryParse(rest, out long delay, out n) || delay < 0 || rest.Length <= n || rest[n] != ' ') return null;
        return Utf8Parser.TryParse(rest[n..].TrimStart((byte)' '), out long slices, out _) && slices >= 0 ? delay : null;
    }

    public void Dispose()
    {
        _sched?.Dispose();
        _sched = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public nint Seconds;
        public nint Nanoseconds;
    }

    [LibraryImport("libc", EntryPoint = "clock_gettime")]
    private static partial int ThreadTime(int id, out Timespec time);

    [LibraryImport("kernel32.dll")]
    private static partial int GetThreadTimes(nint thread, out long created, out long exited, out long kernel, out long user);
}
