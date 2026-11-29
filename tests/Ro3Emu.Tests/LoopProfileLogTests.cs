using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Diagnostics;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class LoopProfileLogTests
{
    private static Task ProfiledWork() => Task.CompletedTask;

    [Fact]
    public async Task TheProfileNamesTheWorkTheLoopRanOverTheInterval()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance, metrics);
        await loop.StartAsync(default);
        var options = Options.Create(new ServerOptions { GameDataDir = SyntheticData.Dir });
        var census = new SessionCensus(new SessionRegistry(NullLogger<SessionRegistry>.Instance));
        var catalog = new MsgCatalog(options, NullLogger<MsgCatalog>.Instance);
        var profile = new LoopProfileLog(metrics, census, catalog, options, NullLogger<LoopProfileLog>.Instance);

        var before = profile.Capture();
        for (int i = 0; i < 5; i++) loop.Post(ProfiledWork);
        var timed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(() => { loop.Schedule(TimeSpan.Zero, () => { timed.SetResult(); return Task.CompletedTask; }); return Task.CompletedTask; });
        await timed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await loop.InvokeAsync(() => Task.CompletedTask);
        var report = profile.Report(before, profile.Capture());

        Assert.NotNull(report);
        Assert.Contains("loop busy", report, StringComparison.Ordinal);
        Assert.Contains("work items (loop time", report, StringComparison.Ordinal);
        Assert.Contains($"{nameof(ProfiledWork)} 0.0 s (5x)", report, StringComparison.Ordinal);
        Assert.DoesNotContain("database:", report, StringComparison.Ordinal); // no database metrics on this host
        Assert.Contains("timers (included in work items): 0.0 s (1x)", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AResetBetweenCapturesGivesNoProfile()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        var options = Options.Create(new ServerOptions { GameDataDir = SyntheticData.Dir });
        var census = new SessionCensus(new SessionRegistry(NullLogger<SessionRegistry>.Instance));
        var profile = new LoopProfileLog(metrics, census, new MsgCatalog(options, NullLogger<MsgCatalog>.Instance), options,
            NullLogger<LoopProfileLog>.Instance);
        var before = profile.Capture();
        metrics.Reset();
        Assert.Null(profile.Report(before, profile.Capture()));
    }
}
