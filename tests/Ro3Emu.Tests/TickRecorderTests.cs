using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Diagnostics;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class TickRecorderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ro3-tick-recorder-");
    private string Reports => Path.Combine(_root.FullName, "tick-recorder");

    private TickRecorder Create(int threshold = 80) =>
        new(Options.Create(new ServerOptions { DataDir = _root.FullName, TickRecorderMs = threshold }), NullLogger<TickRecorder>.Instance);

    [Theory]
    [InlineData(-1)]
    [InlineData(60001)]
    public void RejectsInvalidThresholds(int ms) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerHost.ResolveOptions([$"--Ro3Emu:TickRecorderMs={ms}"]));

    [Fact]
    public void DefaultsOffAndHandlesMissingCounters()
    {
        Assert.Equal(0, new ServerOptions().TickRecorderMs);
        Assert.Null(TickHistory.Delta(-1, 100));
        Assert.Null(TickHistory.Delta(4, 3));
        Assert.Equal(1.25, TickHistory.Delta(1250, 1251250));
        Assert.Equal(0, LaneClock.ParseDelay("999 0 42\n"u8));
        Assert.Equal(12345678901L, LaneClock.ParseDelay("  23456  12345678901 33\n"u8));
        Assert.Null(LaneClock.ParseDelay("0 2"u8));
        Assert.Null(LaneClock.ParseDelay("not available"u8));
    }

    [Fact]
    public async Task HistoryWrapsInOrderAndLateStartsCanTriggerWithoutBusyWork()
    {
        var recorder = Create();
        await recorder.StartAsync(default);
        using var lane = new TickHistory(recorder, 2);
        for (int i = 0; i <= 700; i++)
            lane.Append(new TickSample { Items = i, StartDelayMs = i == 700 ? 80 : 79 }, i + 1);
        lane.Append(new TickSample { Items = 701, BusyMs = 81 }, 702);
        lane.Append(new TickSample { Items = 702, BusyMs = 250 }, 703);
        await recorder.StopAsync(default);
        Assert.Equal(2, Directory.GetFiles(Reports).Length);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Reports, "lane-02-0.json")));
        var samples = doc.RootElement.GetProperty("Samples");
        Assert.Equal(600, samples.GetArrayLength());
        Assert.Equal(101, samples[0].GetProperty("Items").GetInt32());
        Assert.Equal(700, samples[599].GetProperty("Items").GetInt32());
        Assert.Equal(80, doc.RootElement.GetProperty("Trigger").GetProperty("StartDelayMs").GetDouble());
        Assert.Equal(0, recorder.Dropped);
    }

    [Fact]
    public async Task AStartupSpikeCannotHideTheWorstLaterTickWhenTheLaneGoesQuiet()
    {
        var recorder = Create();
        await recorder.StartAsync(default);
        using (var lane = new TickHistory(recorder, 0))
        {
            long second = System.Diagnostics.Stopwatch.Frequency;
            lane.Append(new TickSample { BusyMs = 425 }, 0);
            lane.Append(new TickSample { BusyMs = 103 }, second);
            lane.Append(new TickSample { StartDelayMs = 143.674 }, 15 * second);
            lane.Append(new TickSample { BusyMs = 99 }, 29 * second);
            lane.Append(default, 30 * second);
            lane.Append(new TickSample { BusyMs = 81 }, 31 * second);
        }
        await recorder.StopAsync(default);
        Assert.Equal(3, Directory.GetFiles(Reports).Length);
        using var delayed = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Reports, "lane-00-1.json")));
        var samples = delayed.RootElement.GetProperty("Samples");
        Assert.Equal(3, samples.GetArrayLength());
        Assert.Equal(143.674, samples[2].GetProperty("StartDelayMs").GetDouble());
        Assert.Equal(samples[2].GetRawText(), delayed.RootElement.GetProperty("Trigger").GetRawText());
        using var shutdown = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Reports, "lane-00-2.json")));
        Assert.Equal(81, shutdown.RootElement.GetProperty("Trigger").GetProperty("BusyMs").GetDouble());
        Assert.Equal(0, recorder.Dropped);
    }

    [Fact]
    public async Task DeferredPeakKeepsAllItsHistoryAcrossBufferWrap()
    {
        var recorder = Create();
        await recorder.StartAsync(default);
        using (var lane = new TickHistory(recorder, 1))
        {
            for (int i = 0; i <= 1900; i++)
                lane.Append(new TickSample { Items = i, BusyMs = i switch { 1299 => 300, 1300 => 90, _ => 0 } }, i);
            lane.Append(default, 1901);
        }
        await recorder.StopAsync(default);
        Assert.Equal(2, Directory.GetFiles(Reports).Length);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Reports, "lane-01-1.json")));
        var samples = doc.RootElement.GetProperty("Samples");
        Assert.Equal(600, samples.GetArrayLength());
        for (int i = 0; i < samples.GetArrayLength(); i++)
            Assert.Equal(701 + i, samples[i].GetProperty("Items").GetInt32());
    }

    [Fact]
    public async Task DiskFailuresAndAFullQueueDoNotBlockTheLoop()
    {
        File.WriteAllText(Reports, "cannot create a directory here");
        var recorder = Create();
        for (int i = 0; i < 10; i++) recorder.Submit(0, [new TickSample { BusyMs = 100 }]);
        Assert.Equal(2, recorder.Dropped);
        await recorder.StartAsync(default);
        await recorder.StopAsync(default);
        Assert.Equal(10, recorder.Dropped);
    }

    [Fact]
    public async Task ReportFilesRotateSeparatelyForEachLane()
    {
        var recorder = Create();
        for (int i = 0; i <= TickRecorder.FilesPerLane; i++) recorder.Submit(1, [new TickSample { Items = i }]);
        recorder.Submit(2, [new TickSample { Items = 99 }]);
        await recorder.StartAsync(default);
        await recorder.StopAsync(default);
        Assert.Equal(TickRecorder.FilesPerLane + 1, Directory.GetFiles(Reports).Length);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Reports, "lane-01-0.json")));
        Assert.Equal(TickRecorder.FilesPerLane, doc.RootElement.GetProperty("Trigger").GetProperty("Items").GetInt32());
        Assert.Equal(0, recorder.Dropped);
    }

    [Fact]
    public async Task ARealSlowCallbackIsCapturedAndShutdownDrainsTheWriter()
    {
        var recorder = Create(40);
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance).WithRecorder(recorder);
        await recorder.StartAsync(default);
        await loop.StartAsync(default);
        await loop.InvokeSharedAsync(() =>
        {
            Thread.Sleep(125);
            return Task.CompletedTask;
        });
        await loop.InvokeSharedAsync(() => Task.CompletedTask);
        await loop.StopAsync(default);
        await recorder.StopAsync(default);
        Assert.True(loop.DrainStatus.Clean);
        Assert.Contains(Directory.GetFiles(Reports, "*.json"), file =>
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            var trigger = doc.RootElement.GetProperty("Trigger");
            return trigger.GetProperty("QueuedWorkMs").GetDouble() >= 100 &&
                trigger.GetProperty("BusyMs").GetDouble() >= 100;
        });
    }

    public void Dispose() => _root.Delete(recursive: true);
}
