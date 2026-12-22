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
    public void DeadlinesAndReplyLatencyUseOnlyTheReportedInterval()
    {
        using var metrics = new ServerMetrics(observeRuntime: false);
        var options = Options.Create(new ServerOptions { GameDataDir = SyntheticData.Dir });
        var census = new SessionCensus(new SessionRegistry(NullLogger<SessionRegistry>.Instance));
        var profile = new LoopProfileLog(metrics, census, new MsgCatalog(options, NullLogger<MsgCatalog>.Instance), options,
            NullLogger<LoopProfileLog>.Instance);
        metrics.RecordSkippedTicks(40);
        metrics.RecordTickStart(500);
        metrics.RecordTick(1, 50, 0, 0, 0, 0, 0);
        metrics.Current.Lane(1, 1000);
        var skill = metrics.Current.Message(CombatService.UseSkill).WireReplyMs;
        skill.Record(500);
        var before = profile.Capture();

        for (int i = 0; i < 3; i++)
        {
            metrics.RecordTickStart(4, i);
            metrics.RecordTick(1, 50, 0, 0, 0, 0, 0, lane: i);
        }
        metrics.RecordSkippedTicks(1, 2);
        metrics.Current.Lane(2, 100);
        skill.Record(50);
        skill.Record(51);
        metrics.Current.Message(AuctionService.Self).WireReplyMs.Record(7);
        var after = profile.Capture();
        var report = profile.Report(before, after);
        Assert.NotNull(report);
        Assert.Contains("deadlines (lanes incl. world=3): 3 ticks, 1 skipped (25.000%), start delay p99 <=5 ms", report, StringComparison.Ordinal);
        Assert.Contains("busiest map lane 2 busy", report, StringComparison.Ordinal);
        Assert.Contains("lane 0: 1 ticks, 0 skipped, tick p50 <=1 ms p99 <=1 ms, 0 over 50 ms, start delay p99 <=5 ms", report, StringComparison.Ordinal);
        Assert.Contains("lane 2: 1 ticks, 1 skipped, tick p50 <=1 ms p99 <=1 ms, 0 over 50 ms, start delay p99 <=5 ms", report, StringComparison.Ordinal);
        Assert.Contains("n=2, p99 <=60 ms, 1 over 50 ms", report, StringComparison.Ordinal);
        Assert.Contains("n=1, p99 <=8 ms, 0 over 50 ms", report, StringComparison.Ordinal);

        var quiet = profile.Report(after, profile.Capture());
        Assert.NotNull(quiet);
        Assert.DoesNotContain("wire reply", quiet, StringComparison.Ordinal);
        Assert.DoesNotContain("deadlines", quiet, StringComparison.Ordinal);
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
