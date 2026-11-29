using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>Farming bots (Ro3Emu:SoloWorld:Fields): on an awake field they fight its monsters through the client's requests.</summary>
public sealed class SoloWorldFarmingTests
{
    [ClientDataFact]
    public async Task FarmersSpreadEvenlyAndFillAFieldToHalfItsSoftLimit()
    {
        await using var server = await TestServer.StartClientAsync();
        var roster = new BotRoster(server.Service<AccountStore>(), server.Service<RoleStore>(), server.Service<WorldData>(),
            server.Service<PublicLineManager>(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var homes = roster.Homes(10, [10100], [10111], 0.4);
        Assert.Equal((int[])[2, 4, 7, 9], homes.Select((home, index) => (home, index)).Where(h => h.home == 10111).Select(h => h.index));
        Assert.All(homes.Where(home => home != 10111), home => Assert.Equal(10100, home));
        int half = server.Service<PublicLineManager>().Limits(10111).Soft / 2;
        Assert.Equal(half, roster.Homes(1000, [10100], [10111], 1).Count(home => home == 10111)); // MapConfig _iRoleAlert 110: 55
    }

    [ClientDataFact]
    public async Task FarmersOnSouthGateKillItsMonsters()
    {
        await using var server = await TestServer.StartClientAsync(o =>
        {
            o.SoloWorld.Bots = 10;
            o.SoloWorld.Towns = [10100];
            o.SoloWorld.Fields = [10111];
            o.SoloWorld.FieldShare = 0.5;
        });
        var director = server.Service<BotDirector>();
        await director.Started.WaitAsync(TimeSpan.FromSeconds(90));
        var farmers = await server.OnLoopAsync(() => Task.FromResult(director.Online.Where(b => b.SceneEntry == 10111).ToArray()));
        Assert.Equal(5, farmers.Length);
        var level = await server.OnLoopAsync(() => Task.FromResult(farmers.ToDictionary(b => b, b => (b.Progress!.Level, b.Progress.Exp))));
        var character = server.Service<CharacterService>();
        character.DynamicProperties.Subscribe(_ => [(101, 1_000_000L), (2000, 1_000_000L)]); // no deaths: this test counts kills
        await server.OnLoopAsync(async () => { foreach (var b in farmers) await character.RefreshStatsAsync(b); });

        await using var player = await server.InWorldAsync("Watcher"); // a new role starts on 10111: the field wakes
        await server.UntilAsync(() => farmers.Count(b => (b.Progress!.Level, b.Progress.Exp) != level[b]) >= 3,
            "three farmers gained exp", TimeSpan.FromSeconds(90));
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
    }
}
