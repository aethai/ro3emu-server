using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>Farming bots (Ro3Emu:SoloWorld:Fields): on an awake field they fight its monsters through the client's requests.</summary>
public sealed class SoloWorldFarmingTests
{
    private const int Monster = 16320001;

    private static Task<TestServer> FarmingAsync() => TestServer.StartSyntheticAsync(o =>
    {
        o.SoloWorld.Bots = 1;
        o.SoloWorld.Towns = [SyntheticData.Town];
        o.SoloWorld.Fields = [SyntheticData.Town];
        o.SoloWorld.FieldShare = 1;
    });

    private static async Task<GameSession> FarmerAsync(TestServer server)
    {
        var director = server.Service<BotDirector>();
        await director.Started.WaitAsync(TimeSpan.FromSeconds(30));
        return await server.OnLoopAsync(() => Task.FromResult(director.Online.Single()));
    }

    [Fact]
    public async Task AFarmerTurnsAutoBattleOnAndLocksTheMonsterBesideItWhenItsFieldWakes()
    {
        await using var server = await FarmingAsync();
        var bot = await FarmerAsync(server);
        var monsters = server.Service<MonsterService>();
        var template = monsters.Template(Monster) ?? throw new InvalidOperationException("Missing synthetic monster.");
        var monster = await server.OnLoopAsync(async () => await monsters.SpawnSingleAsync(bot.SceneEntry, Monster,
            new MapPoint(bot.Position.X + 0.5f, bot.Position.Y, bot.Position.Z, 0), bot.InstanceId,
            // At the bot's own level: a farmer hunts monsters up to 5 levels above it (BotBrain.Huntable).
            customTemplate: template with { SpeedCm = 0, RoamDistance = 0, Level = bot.Progress!.Level })) ?? throw new InvalidOperationException("No monster.");
        Assert.Equal(0, await server.OnLoopAsync(() => Task.FromResult(bot.Combat.LockTarget))); // asleep: nobody sees the field

        await using var player = await server.InWorldAsync("Watcher"); // the field wakes
        await server.UntilAsync(() => bot.Combat.LockTarget == monster.Uid, "the farmer locked the monster (31029)");
        Assert.True(await server.OnLoopAsync(() => Task.FromResult(bot.Combat.AutoBattle)), "31054 turned auto battle on");
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
    }

    [Fact]
    public async Task WithTheLoopSplitAFarmerFightsFromTheLoopOfItsField()
    {
        await using var server = await TestServer.StartSyntheticAsync(o =>
        {
            o.Loops.MapLoops = 2;
            o.SoloWorld.Bots = 1;
            o.SoloWorld.Towns = [SyntheticData.Town];
            o.SoloWorld.Fields = [SyntheticData.Town];
            o.SoloWorld.FieldShare = 1;
        });
        var bot = await FarmerAsync(server);
        var monsters = server.Service<MonsterService>();
        var template = monsters.Template(Monster) ?? throw new InvalidOperationException("Missing synthetic monster.");
        var monster = await server.OnLoopAsync(async () => await monsters.SpawnSingleAsync(bot.SceneEntry, Monster,
            new MapPoint(bot.Position.X + 0.5f, bot.Position.Y, bot.Position.Z, 0), bot.InstanceId,
            customTemplate: template with { SpeedCm = 0, RoamDistance = 0, Level = bot.Progress!.Level })) ?? throw new InvalidOperationException("No monster.");
        var shards = server.Service<LoopShards>();
        await server.OnLoopAsync(() => { shards.Reset(); return Task.CompletedTask; });

        await using var player = await server.InWorldAsync("Watcher"); // the field wakes
        await server.UntilAsync(() => bot.Combat.LockTarget == monster.Uid, "the farmer locked the monster (31029)");
        // The farmer's turns, fight passes and requests run on its field's loop: none reads it from another loop.
        var origins = System.Text.Json.JsonSerializer.SerializeToElement(shards.Snapshot()).GetProperty("byOrigin");
        Assert.DoesNotContain(origins.EnumerateObject(), o => o.Name.Contains(nameof(BotBrain), StringComparison.Ordinal));
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
    }

    [Fact]
    public async Task ADeadFarmerRevivesOnceItsFieldWakes()
    {
        await using var server = await FarmingAsync();
        var bot = await FarmerAsync(server);
        await server.OnLoopAsync(() => server.Service<CombatService>().PlayerDiesAsync(bot));
        Assert.True(await server.OnLoopAsync(() => Task.FromResult(bot.Dead)));

        await using var player = await server.InWorldAsync("Watcher");
        // A few seconds on the ground (3 to 8, inferred), then 31013 through the client's handler.
        await server.UntilAsync(() => !bot.Dead, "the farmer revived", TimeSpan.FromSeconds(30));
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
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
    [ClientDataFact]
    public async Task HuntersCastTheirWheelSkillsAsTheClientsAutoBattle()
    {
        await using var server = await TestServer.StartClientAsync(o =>
        {
            o.SoloWorld.Bots = 12;
            o.SoloWorld.Towns = [10100];
            o.SoloWorld.Fields = [10111];
            o.SoloWorld.FieldShare = 1;
        });
        var director = server.Service<BotDirector>();
        await director.Started.WaitAsync(TimeSpan.FromSeconds(120));
        var hunters = await server.OnLoopAsync(() => Task.FromResult(director.Online.Where(b => b.SceneEntry == 10111
            && b.Combat.SkillPlans?.SkillWheel?.WhellSkills.Any(w => w.Key is >= 1 and <= 6 && w.Value.SkillConfigId > 0) == true).ToArray()));
        Assert.NotEmpty(hunters);
        var data = server.Service<Ro3Emu.Server.Data.GameData>();
        var wheel = await server.OnLoopAsync(() => Task.FromResult(hunters.ToDictionary(b => b,
            b => b.Combat.SkillPlans!.SkillWheel.WhellSkills.Where(w => w.Key is >= 1 and <= 6).Select(w => w.Value.SkillConfigId)
                .Where(id => Ro3Emu.Server.Data.Config.SkillConfig.Get(data, id) is { } row && !row.IsNormalAttack(data)).ToHashSet())));
        var character = server.Service<CharacterService>();
        character.DynamicProperties.Subscribe(_ => [(101, 1_000_000L), (2000, 1_000_000L)]); // no deaths: this test watches casts
        await server.OnLoopAsync(async () => { foreach (var b in hunters) await character.RefreshStatsAsync(b); });
        // Beside each hunter a monster of its level that outlasts many casts (South Gate's own fall to one hit).
        var monsters = server.Service<MonsterService>();
        int npc = server.Service<WorldData>().Map(10111)!.SpawnGroups.SelectMany(g => g.Limits).Select(l => l.NpcId)
            .First(id => monsters.Template(id) != null);
        var template = monsters.Template(npc)!;
        await server.OnLoopAsync(async () =>
        {
            foreach (var b in hunters)
                await monsters.SpawnSingleAsync(10111, npc, new MapPoint(b.Position.X + 0.5f, b.Position.Y, b.Position.Z, 0), hpRatio: 1_000_000,
                    customTemplate: template with { SpeedCm = 0, RoamDistance = 0, Level = b.Progress!.Level });
        });
        var cast = new Dictionary<GameSession, HashSet<int>>();

        await using var player = await server.InWorldAsync("Watcher"); // the field wakes
        await server.UntilAsync(() =>
        {
            foreach (var b in hunters)
                if (b.SkillCast?.Request.SkillId is int id && wheel[b].Contains(id))
                    (cast.TryGetValue(b, out var ids) ? ids : cast[b] = []).Add(id);
            // The turn goes on through the fight: two of its skills, not only the one that opens it.
            return cast.Count(c => c.Value.Count >= 2) >= Math.Min(3, hunters.Length);
        }, "hunters cast two skills of their wheel", TimeSpan.FromSeconds(90));
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
    }
}
