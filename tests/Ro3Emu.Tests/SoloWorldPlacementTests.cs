using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>Stage 2b of the solo world: the hunting maps bots farm and where each bot is by its level.</summary>
public sealed class SoloWorldPlacementTests
{
    [Fact]
    public void AFieldsShareCountsItsMonstersInTheBand()
    {
        var field = new BotFields.Field(1, 10, [3, 5, 5, 8, 20, 40], []);
        Assert.Equal(4 / 6.0, field.Share(1, 10), 6);
        Assert.True(BotPopulation.Fits(field, 38)); // its level-40 monster
        Assert.False(BotPopulation.Fits(field, 38, maxMonster: 35)); // above the farming levels
        Assert.Equal(35, BotPopulation.TopLevel(33, 35));
        Assert.Equal(2 / 6.0, field.Share(5, 5), 6);
        Assert.Equal(0, field.Share(41, 99));
        Assert.True(BotPopulation.Fits(field, 6)); // 4 of 6 from level -4 to 11
        Assert.False(BotPopulation.Fits(field, 60));
    }

    [ClientDataFact]
    public async Task TheCatalogueHoldsTheHuntingFieldsAndCavesTheClientEnters()
    {
        await using var server = await TestServer.StartClientAsync();
        var fields = Catalogue(server).All().ToDictionary(f => f.Scene);
        // Fields (MapConfig _iSceneType 1), caves (6) and Pharos (0, OnHookMonsterRecommendConfig).
        Assert.Contains(10111L, fields.Keys);
        Assert.Contains(10141L, fields.Keys);
        Assert.Contains(10537L, fields.Keys);
        Assert.DoesNotContain(10529L, fields.Keys); // Western Morroc: gathering only
        Assert.DoesNotContain(10100L, fields.Keys); // Prontera
        var world = server.Service<WorldData>();
        Assert.All(fields.Values, f =>
        {
            Assert.True(world.ClientCanEnter(f.Scene), $"{f.Scene} cannot be entered");
            Assert.InRange(f.Room, 1, server.Service<PublicLineManager>().Limits(f.Scene).Soft / 2);
            Assert.NotEmpty(f.Spots);
        });
        // Every level from 1 to 99 has a field that suits it.
        Assert.All(Enumerable.Range(1, 99), level => Assert.Contains(fields.Values, f => BotPopulation.Fits(f, level)));
    }

    [ClientDataFact]
    public async Task BotsHuntWhereTheirLevelFitsAndNoMapGoesOverItsRoom()
    {
        await using var server = await TestServer.StartClientAsync();
        var data = server.Service<GameData>();
        var lines = server.Service<PublicLineManager>();
        var fields = Catalogue(server).All();
        var profiles = Enumerable.Range(0, 2000).Select(i => BotProfiles.For(data, i)).Select(p => (p.Level, Line: p.Career / BotPopulation.LineDivisor)).ToArray();
        var population = new BotPopulation(server.Service<WorldData>(), lines);
        var homes = population.Homes(profiles, Ro3Emu.Server.SoloWorldOptions.DefaultTowns, fields, anyLevel: false, 0.65, 35);
        var byScene = fields.ToDictionary(f => f.Scene);
        for (int i = 0; i < homes.Length; i++)
        {
            if (!byScene.TryGetValue(homes[i], out var field)) continue;
            Assert.True(profiles[i].Level <= 35, $"bot {i} level {profiles[i].Level} hunts above the farming levels");
            Assert.True(BotPopulation.Fits(field, profiles[i].Level, 35), $"bot {i} level {profiles[i].Level} on {field.Scene}");
        }
        // Newcomers (below the first job change) stand only in Prontera and Izlude.
        Assert.All(Enumerable.Range(0, homes.Length).Where(i => profiles[i].Level < 10 && homes[i] != BotPopulation.Offline && !byScene.ContainsKey(homes[i])),
            i => Assert.Contains(homes[i], (long[])[10100, 10101]));
        foreach (var group in homes.Where(h => h != BotPopulation.Offline).GroupBy(h => h))
        {
            int room = byScene.TryGetValue(group.Key, out var field) ? field.Room : lines.Limits(group.Key).Soft / 2;
            Assert.True(group.Count() <= room, $"{group.Key} holds {group.Count()} of {room}");
        }
        Assert.Equal(homes.Count(h => h == 10100), homes.Where(h => h != BotPopulation.Offline && !byScene.ContainsKey(h))
            .GroupBy(h => h).Max(g => g.Count())); // Prontera is the busiest town
        Assert.Contains(homes, h => h == BotPopulation.Offline); // 2000 bots do not all fit while only low levels hunt
        Assert.True(homes.Count(byScene.ContainsKey) > 100, "few hunters");
        Assert.Equal(homes, population.Homes(profiles, Ro3Emu.Server.SoloWorldOptions.DefaultTowns, fields, false, 0.65, 35)); // stable
    }

    [ClientDataFact]
    public async Task ChosenFieldsTakeTheirShareOfBotsWhateverTheirLevel()
    {
        await using var server = await TestServer.StartClientAsync();
        var field = Assert.Single(Catalogue(server).Of([10111, 10111])); // a repeated scene counts once
        var population = new BotPopulation(server.Service<WorldData>(), server.Service<PublicLineManager>());
        var homes = population.Homes([.. Enumerable.Repeat((70, 1), 10)], [10100], [field], anyLevel: true, 0.4, 35);
        Assert.Equal((int[])[2, 4, 7, 9], homes.Select((home, index) => (home, index)).Where(h => h.home == 10111).Select(h => h.index));
        Assert.All(homes.Where(home => home != 10111), home => Assert.Equal(10100, home));
        var full = population.Homes([.. Enumerable.Repeat((5, 1), 1000)], [10100], [field], anyLevel: true, 1, 35);
        Assert.Equal(field.Room, full.Count(home => home == 10111));
    }

    private static BotFields Catalogue(TestServer server) =>
        new(server.Service<WorldData>(), server.Service<PublicLineManager>(), server.Service<GameData>());
}
