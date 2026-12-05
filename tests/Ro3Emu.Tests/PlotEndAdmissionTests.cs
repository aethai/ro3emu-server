using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>
/// 84011 and 84012 outside a scripted scene step hold only the sender's role. Inside a step they take the realm
/// (DungeonTests.Scripted, LouiesGamePlaysItsStoriesAndOnlyKatiesBellWins, on client data).
/// </summary>
public sealed class PlotEndAdmissionTests
{
    [Fact]
    public async Task AStorysEndInTheWorldHoldsOnlyTheSendersRole()
    {
        await using var server = await TestServer.StartSyntheticAsync();
        await using var alice = await server.InWorldAsync("Alice");
        await alice.SendGameAsync(TaskService.PlotActingEnd, new PlotActingEndReq { PlotId = 18 });
        await alice.SendGameAsync(DungeonService.PlotSceneEvent, new PlotActingTriggerReq { PlotId = 18 });

        var routes = server.Service<GameMessageHandler>().Routes;
        var route = (uint id) => routes.Exact.Single(r => r.From == id);
        // A route counts a call when its handler starts; a realm scope is counted when it is admitted, before it runs.
        Assert.True(await Task.Run(() => SpinWait.SpinUntil(
            () => route(TaskService.PlotActingEnd).Calls == 1 && route(DungeonService.PlotSceneEvent).Calls == 1, TimeSpan.FromSeconds(10))));
        Assert.Equal((1L, 0L), (route(TaskService.PlotActingEnd).Calls, route(TaskService.PlotActingEnd).Failures));
        Assert.Equal((1L, 0L), (route(DungeonService.PlotSceneEvent).Calls, route(DungeonService.PlotSceneEvent).Failures));

        var loop = server.Loop;
        await loop.InvokeAsync(() => Task.CompletedTask); // after the handlers' own loop items
        var report = JsonSerializer.SerializeToNode(await loop.InvokeAsync(() => Task.FromResult(loop.Owners!.Snapshot())))!;
        Assert.DoesNotContain(report["realmByOrigin"]!.AsObject(),
            o => o.Key.Contains("dispatcher/84011") || o.Key.Contains("dispatcher/84012"));
    }
}
