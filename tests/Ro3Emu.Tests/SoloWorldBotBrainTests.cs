using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;
using Ro3Emu.Server.Maps;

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
            o.SoloWorld.Fields = []; // a town bot, not a farmer of 10111 (SoloWorldOptions.DefaultFields)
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
            o.SoloWorld.Fields = []; // a town bot, not a farmer of 10111 (SoloWorldOptions.DefaultFields)
        });
        await server.Service<BotDirector>().Started.WaitAsync(TimeSpan.FromSeconds(30));
        await RunLoopAsync(server, TimeSpan.FromSeconds(2));
        Task<int> Asleep() => server.OnLoopAsync(() => Task.FromResult(server.Service<BotDirector>().Online.Count(BotBrain.IsAsleep)));
        Assert.Equal(4, await Asleep()); // nobody to see them
        await using var player = await server.InWorldAsync("Visitor"); // enters the bots' town
        await server.UntilAsync(() => server.Service<BotDirector>().Online.All(b => !BotBrain.IsAsleep(b)), "bots awake");
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
    }

    /// <summary>With each loop on its own thread a map wakes on its own loop: the wake writes that loop's awake state
    /// while the loop may be stepping it (E2.3).</summary>
    [Fact]
    public async Task WithThreadsTheMapWakesOnItsOwnLoop()
    {
        await using var server = await TestServer.StartSyntheticAsync(o =>
        {
            o.Loops.MapLoops = 2;
            o.Loops.Threads = true;
            o.SoloWorld.Bots = 4;
            o.SoloWorld.Towns = [SyntheticData.Town];
            o.SoloWorld.Fields = []; // a town bot, not a farmer of 10111 (SoloWorldOptions.DefaultFields)
        });
        await server.Service<BotDirector>().Started.WaitAsync(TimeSpan.FromSeconds(30));
        var shards = server.Service<LoopShards>();
        await RunLoopAsync(server, TimeSpan.FromSeconds(2));
        var director = server.Service<BotDirector>();
        Assert.True(await server.OnLoopAsync(() => Task.FromResult(director.Online.All(BotBrain.IsAsleep))));
        await server.OnLoopAsync(() => { shards.Reset(); return Task.CompletedTask; });
        // An entry announced from another loop (the world's): the wake still runs on the map's own loop.
        long town = await server.OnLoopAsync(() => Task.FromResult(director.Online[0].WorldScene));
        await server.Loop.InvokeSharedAsync(() => server.Service<SceneService>().PlayerEntering.InvokeAsync(RuntimeMapKey.Public(town)));
        // The hook awaits the wake: what it touched is counted now (the checks below read from the world's loop).
        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(shards.Snapshot());
        Assert.True(snapshot.GetProperty("violations").GetInt64() == 0, snapshot.ToString());
        await server.UntilAsync(() => director.Online.All(b => !BotBrain.IsAsleep(b)), "bots awake");
    }

    /// <summary>A bot logs in as a client does: its messages and the waits for its scene go to its session's loop
    /// without stopping the other loops; only its entry into the roster every loop reads parks them, once per bot.</summary>
    [Fact]
    public async Task WithThreadsABotsLoginParksTheMapLoopsOnce()
    {
        await using var server = await TestServer.StartSyntheticAsync(o =>
        {
            o.Loops.MapLoops = 2;
            o.Loops.Threads = true;
            o.SoloWorld.Bots = 4;
            o.SoloWorld.Towns = [SyntheticData.Town];
            o.SoloWorld.Fields = []; // a town bot, not a farmer of 10111 (SoloWorldOptions.DefaultFields)
        });
        await server.Service<BotDirector>().Started.WaitAsync(TimeSpan.FromSeconds(30));
        var stats = System.Text.Json.JsonSerializer.SerializeToElement(server.Loop.ParkStats);
        long parks = stats.GetProperty("parks").GetInt64(), realm = stats.GetProperty("realmParks").GetInt64();
        Assert.Equal(4, await server.OnLoopAsync(() => Task.FromResult(server.Service<BotDirector>().Online.Count)));
        // One exclusive step per bot (its roster entry) besides Realm admissions; each 50 ms wait parked them before.
        Assert.True(parks - realm <= 4 + 2, $"parks {parks}, of them Realm {realm}");
    }

    /// <summary>The client asks for the profile of every player it sees: that stops no map loop, and no player is
    /// missing from the answer while their progress is being saved.</summary>
    [Fact]
    public async Task WithThreadsAProfileLookupParksNoMapLoop()
    {
        await using var server = await TestServer.StartSyntheticAsync(o =>
        {
            o.Loops.MapLoops = 2;
            o.Loops.Threads = true;
            o.SoloWorld.Bots = 0;
        });
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        long[] roles = [.. server.Service<SessionRegistry>().All().Where(s => s.Role != null).Select(s => s.Role!.Id)];
        Assert.Equal(2, roles.Length);
        long Parks() => System.Text.Json.JsonSerializer.SerializeToElement(server.Loop.ParkStats).GetProperty("parks").GetInt64();
        await alice.GetRoleFieldsAsync(roles, "Base", "Personal"); // whatever the logins still had to do is done by now
        long before = Parks();
        for (int i = 0; i < 20; i++)
        {
            var bobs = server.Service<SessionRegistry>().All().Single(s => s.Role?.Id == roles[1]);
            var saved = server.Loop.InvokeSharedAsync(() => server.Loop.OnSessionAsync(bobs, () => server.Service<CharacterService>().AddExpAsync(bobs, 1, 1)));
            var answer = await alice.GetRoleFieldsAsync(roles, "Base", "Personal", "Team", "PopularityStar");
            Assert.Equal(2, Assert.IsType<object[]>(answer["Results"]).Length);
            await saved;
        }
        long parked = Parks() - before;
        Assert.True(parked <= 2, $"{parked} parks in 20 lookups"); // two per lookup before; a login's background step may still park
    }

    /// <summary>Friend lists, friend requests, the mailbox and a letter's delivery stop no map loop.</summary>
    [Fact]
    public async Task WithThreadsFriendsAndMailParkNoMapLoop()
    {
        await using var server = await TestServer.StartSyntheticAsync(o =>
        {
            o.Loops.MapLoops = 2;
            o.Loops.Threads = true;
            o.SoloWorld.Bots = 0;
        });
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        long RoleOf(string name) => server.Service<SessionRegistry>().All().Single(s => s.Role?.Name == name).Role!.Id;
        long a = RoleOf("Alice"), b = RoleOf("Bob");
        async Task Friend(Ro3Emu.Bot.BotClient bot, string method, Dictionary<string, object?> args) =>
            Assert.True(Assert.IsType<object[]>((await bot.MicroAsync("FriendService", method, args))["Ret"])[0] is true, method);
        long Parks() => System.Text.Json.JsonSerializer.SerializeToElement(server.Loop.ParkStats).GetProperty("parks").GetInt64();
        await Friend(alice, "fetchFriendsInfo", new() { ["Uid"] = a.ToString() }); // whatever the logins still had to do is done by now
        long before = Parks();
        for (int i = 0; i < 5; i++)
        {
            await Friend(alice, "apply", new() { ["Uid"] = a.ToString(), ["Target"] = b.ToString() });
            await Friend(bob, "accept", new() { ["Uid"] = b.ToString(), ["Applicant"] = a.ToString() });
            await Friend(alice, "fetchFriendsInfo", new() { ["Uid"] = a.ToString() });
            await Friend(alice, "remove", new() { ["Uid"] = a.ToString(), ["Target"] = b.ToString() });
            await server.Service<MailService>().SendRawAsync(a, "Title", "Text");
            var list = await alice.MicroAsync("MailService", "getUserMailList", new()
            { ["Uid"] = a.ToString(), ["Start"] = 0, ["Limit"] = 150, ["MailType"] = 1 });
            Assert.True(Assert.IsType<object[]>(list["Ret"])[0] is true);
        }
        long parked = Parks() - before;
        Assert.True(parked <= 2, $"{parked} parks in 30 calls"); // a login's background step may still park
    }

    [Fact]
    public async Task WithTheLoopSplitTheBotsLiveOnTheLoopOfTheirMap()
    {
        await using var server = await TestServer.StartSyntheticAsync(o =>
        {
            o.Loops.MapLoops = 2;
            o.SoloWorld.Bots = 4;
            o.SoloWorld.Towns = [SyntheticData.Town];
            o.SoloWorld.Fields = []; // a town bot, not a farmer of 10111 (SoloWorldOptions.DefaultFields)
        });
        await server.Service<BotDirector>().Started.WaitAsync(TimeSpan.FromSeconds(30));
        await using var player = await server.InWorldAsync("Visitor"); // wakes the map on its own loop
        await server.UntilAsync(() => server.Service<BotDirector>().Online.All(b => !BotBrain.IsAsleep(b)), "bots awake");
        var shards = server.Service<LoopShards>();
        await server.OnLoopAsync(() => { shards.Reset(); return Task.CompletedTask; });
        await RunLoopAsync(server, TimeSpan.FromSeconds(2));
        // Each loop's pass decides for the bots it owns: no bot's state is read from another loop's turn.
        var origins = System.Text.Json.JsonSerializer.SerializeToElement(shards.Snapshot()).GetProperty("byOrigin");
        Assert.DoesNotContain(origins.EnumerateObject(), o => o.Name.Contains(nameof(BotBrain), StringComparison.Ordinal));
        Assert.All(server.Service<BotDirector>().Online, b => Assert.False(BotBrain.IsAsleep(b)));
    }

    [Fact]
    public async Task OnlyAWriteOfASleepingBotTripsTheCounter()
    {
        await using var server = await TestServer.StartSyntheticAsync();
        var accounts = server.Service<AccountStore>();
        const long Role = 424242;
        var write = new RoleBlobWritePlan(Role, "tasks", [1]);
        accounts.ObserveBotWrite(write);
        Assert.Equal(0, accounts.BotWrites); // not a bot
        accounts.MarkBotSteady(Role);
        accounts.ObserveBotWrite(write);
        Assert.Equal(1, accounts.BotWrites); // logged in and asleep: it did nothing that could write
        accounts.MarkBotAwake(Role);
        accounts.ObserveBotWrite(write);
        Assert.Equal(1, accounts.BotWrites); // awake: it persists like a player
        accounts.MarkBotAsleep(Role);
        accounts.ObserveBotWrite(write);
        Assert.Equal(1, accounts.BotWrites); // just asleep: the tail of an action started while awake
        accounts.BotSleepGrace = TimeSpan.Zero;
        accounts.ObserveBotWrite(write);
        Assert.Equal(2, accounts.BotWrites);
        accounts.ForgetBot(Role);
        accounts.ObserveBotWrite(write);
        Assert.Equal(2, accounts.BotWrites); // logged out
    }

    [Fact]
    public async Task AMonsterDoesNotEngageASleepingBot()
    {
        await using var server = await TestServer.StartSyntheticAsync(o =>
        {
            o.SoloWorld.Bots = 1;
            o.SoloWorld.Towns = [SyntheticData.Town];
            o.SoloWorld.Fields = []; // a town bot, not a farmer of 10111 (SoloWorldOptions.DefaultFields)
        });
        var director = server.Service<BotDirector>();
        await director.Started.WaitAsync(TimeSpan.FromSeconds(30));
        var monsters = server.Service<MonsterService>();
        var bot = await server.OnLoopAsync(() => Task.FromResult(director.Online.Single()));
        var template = monsters.Template(16320001) ?? throw new InvalidOperationException("Missing synthetic monster.");
        var monster = await server.OnLoopAsync(async () => await monsters.SpawnSingleAsync(bot.SceneEntry, 16320001,
            new MapPoint(bot.Position.X, bot.Position.Y, bot.Position.Z, 0), bot.InstanceId,
            customTemplate: template with { SpeedCm = 0, RoamDistance = 0, AttackRange = 3f })) ?? throw new InvalidOperationException("No monster.");

        var asleep = await server.OnLoopAsync(() => { monsters.Engage(monster, bot); return Task.FromResult(monster.Target); });
        Assert.Null(asleep); // nobody sees the map: the bot takes no part in a fight

        var awake = await server.OnLoopAsync(async () =>
        {
            await director.Brain!.WakeAsync(bot.WorldScene);
            monsters.Engage(monster, bot);
            return monster.Target;
        });
        Assert.Same(bot, awake);
    }

    [ClientDataFact]
    public async Task BotsWalkAroundAClientTownAndSaveNothing()
    {
        await using var server = await TestServer.StartClientAsync(o =>
        {
            o.SoloWorld.Bots = 40;
            o.SoloWorld.Towns = [10100]; // Prontera
            o.SoloWorld.Fields = []; // all of them in town
        });
        var director = server.Service<BotDirector>();
        await director.Started.WaitAsync(TimeSpan.FromSeconds(90));
        // As when a player starts entering Prontera (SceneService.PlayerEntering): every bot takes a state at once, a share
        // of them already walking between the town's places, none waiting for a path search (that froze bots for seconds).
        await server.OnLoopAsync(() => director.Brain!.WakeAsync(10100));
        var phases = await server.OnLoopAsync(() => Task.FromResult(director.Online.Select(BotBrain.PhaseOf).ToArray()));
        Assert.DoesNotContain(BotMind.Phase.Asleep, phases);
        Assert.DoesNotContain(BotMind.Phase.Planning, phases);
        int walking = phases.Count(p => p == BotMind.Phase.Walking);
        Assert.True(walking >= 6, $"only {walking} of 40 bots were walking when the player arrived");
        var nav = server.Service<Ro3Emu.Server.Maps.WorldData>().Map(10100)!.Nav!;
        var standing = await server.OnLoopAsync(() => Task.FromResult(director.Online.Select(b => b.Position.Clone()).ToArray()));
        Assert.All(standing, at => Assert.True(nav.IsWalkable(at.X, at.Y, at.Z), $"a bot was placed off the ground at {at}"));
        var starts = await server.OnLoopAsync(() => Task.FromResult(director.Online.ToDictionary(b => b, b => b.Position.Clone())));
        await RunLoopAsync(server, TimeSpan.FromSeconds(20));
        int moved = await server.OnLoopAsync(() => Task.FromResult(starts.Count(p =>
            MathF.Abs(p.Key.Position.X - p.Value.X) + MathF.Abs(p.Key.Position.Z - p.Value.Z) > 1)));
        Assert.True(moved >= 8, $"only {moved} of 40 bots walked");
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
    }
}
