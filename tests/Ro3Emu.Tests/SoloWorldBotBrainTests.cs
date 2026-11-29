using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;

namespace Ro3Emu.Tests;

/// <summary>The bots' idle life: they walk, turn, meditate and emote through the client's own rules and save nothing.</summary>
public sealed class SoloWorldBotBrainTests
{
    private static async Task RunLoopAsync(TestServer server, TimeSpan time)
    {
        var elapsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await server.OnLoopAsync(() => server.Loop.Schedule(time, () => { elapsed.SetResult(); return Task.CompletedTask; }));
        await elapsed.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task TheBrainRunsWithoutWritingAnything()
    {
        await using var server = await TestServer.StartSyntheticAsync(o =>
        {
            o.SoloWorld.Bots = 4;
            o.SoloWorld.Towns = [SyntheticData.Town];
        });
        await server.Service<BotDirector>().Started.WaitAsync(TimeSpan.FromSeconds(30));
        await RunLoopAsync(server, TimeSpan.FromSeconds(3));
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
        int online = await server.OnLoopAsync(() => Task.FromResult(server.Service<BotDirector>().Online.Count));
        Assert.Equal(4, online);
    }

    [Fact]
    public async Task BotsSleepWithoutAPlayerAndWakeWhenOneStartsEntering()
    {
        await using var server = await TestServer.StartSyntheticAsync(o =>
        {
            o.SoloWorld.Bots = 4;
            o.SoloWorld.Towns = [SyntheticData.Town];
        });
        await server.Service<BotDirector>().Started.WaitAsync(TimeSpan.FromSeconds(30));
        await RunLoopAsync(server, TimeSpan.FromSeconds(2));
        Task<int> Asleep() => server.OnLoopAsync(() => Task.FromResult(server.Service<BotDirector>().Online.Count(BotBrain.IsAsleep)));
        Assert.Equal(4, await Asleep()); // nobody to see them
        await using var player = await server.InWorldAsync("Visitor"); // enters the bots' town
        await server.UntilAsync(() => server.Service<BotDirector>().Online.All(b => !BotBrain.IsAsleep(b)), "bots awake");
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
    }

    [ClientDataFact]
    public async Task BotsWalkAroundAClientTownAndSaveNothing()
    {
        await using var server = await TestServer.StartClientAsync(o =>
        {
            o.SoloWorld.Bots = 6;
            o.SoloWorld.Towns = [10100]; // Prontera
        });
        await server.Service<BotDirector>().Started.WaitAsync(TimeSpan.FromSeconds(60));
        // As when a player starts entering Prontera (SceneService.PlayerEntering).
        await server.OnLoopAsync(() => server.Service<BotDirector>().Brain!.Wake(10100));
        var starts = await server.OnLoopAsync(() => Task.FromResult(
            server.Service<BotDirector>().Online.ToDictionary(b => b, b => b.Position.Clone())));
        await RunLoopAsync(server, TimeSpan.FromSeconds(20)); // long enough that unlucky rolls (meditating, turning) still leave 3 walking
        int moved = await server.OnLoopAsync(() => Task.FromResult(starts.Count(p =>
            MathF.Abs(p.Key.Position.X - p.Value.X) + MathF.Abs(p.Key.Position.Z - p.Value.Z) > 1)));
        // Most bots walk: straight paths too (one waypoint), not only those around an obstacle.
        Assert.True(moved >= 3, $"only {moved} of 6 bots walked");
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
    }
}
