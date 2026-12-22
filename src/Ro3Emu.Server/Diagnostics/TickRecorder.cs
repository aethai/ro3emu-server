using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace Ro3Emu.Server.Diagnostics;

/// <summary>Optional local recorder. The game loop never waits for disk or for space in the writer queue.</summary>
internal sealed partial class TickRecorder(IOptions<ServerOptions> options, ILogger<TickRecorder> log) : IHostedService
{
    internal const int FilesPerLane = 6;
    private readonly Channel<(int Lane, TickSample[] Samples)> _queue =
        Channel.CreateBounded<(int, TickSample[])>(new BoundedChannelOptions(8) { SingleReader = true });
    private readonly Dictionary<int, int> _slots = [];
    private readonly string _directory = Path.Combine(options.Value.DataDir, "tick-recorder");
    private Task? _writer;
    private int _dropped;
    private bool _warned;

    internal int Threshold { get; } = options.Value.TickRecorderMs;
    internal int Dropped => Volatile.Read(ref _dropped);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        LogEnabled(log, Threshold, _directory);
        // The channel is completed in StopAsync. A cancelled startup token must not strand accepted reports.
        _writer = Task.Run(WriteAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    internal void Submit(int lane, TickSample[] samples)
    {
        if (!_queue.Writer.TryWrite((lane, samples))) Interlocked.Increment(ref _dropped);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        if (_writer != null) await _writer.WaitAsync(cancellationToken);
    }

    private async Task WriteAsync()
    {
        await foreach (var (lane, samples) in _queue.Reader.ReadAllAsync())
        {
            try
            {
                Save(lane, samples);
                _warned = false;
            }
            catch (Exception e)
            {
                Interlocked.Increment(ref _dropped);
                if (!_warned) LogFailed(log, e);
                _warned = true;
            }
        }
    }

    private void Save(int lane, TickSample[] samples)
    {
        Directory.CreateDirectory(_directory);
        int slot = _slots.GetValueOrDefault(lane);
        string file = Path.Combine(_directory, $"lane-{lane:D2}-{slot}.json");
        var report = new
        {
            Schema = 1,
            Lane = lane,
            ThresholdMs = Threshold,
            DroppedReports = Dropped,
            OS = Environment.OSVersion.Platform.ToString(),
            Processors = Environment.ProcessorCount,
            Trigger = samples[^1],
            Samples = samples
        };
        using (var stream = File.Create(file + ".tmp")) JsonSerializer.Serialize(stream, report);
        File.Move(file + ".tmp", file, overwrite: true);
        _slots[lane] = (slot + 1) % FilesPerLane;
        LogSaved(log, lane, samples[^1].BusyMs, samples[^1].StartDelayMs, file, Dropped);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Tick recorder enabled at {Ms} ms in {Directory}")]
    private static partial void LogEnabled(ILogger log, int ms, string directory);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Tick recorder lane {Lane}: busy {Busy} ms, delay {Delay} ms in {File}, dropped {Dropped}")]
    private static partial void LogSaved(ILogger log, int lane, double busy, double delay, string file, int dropped);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tick recorder could not save a report; the loop continues")]
    private static partial void LogFailed(ILogger log, Exception exception);
}
