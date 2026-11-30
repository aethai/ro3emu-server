using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;

namespace Ro3Emu.Tests;

/// <summary>A world that has been running for a while: bots at every level, in every job line, with the history to match.</summary>
public sealed class SoloWorldSeedingTests
{
    [Fact]
    public async Task WithoutTheJobTablesEveryProfileIsANewNovice()
    {
        await using var server = await TestServer.StartSyntheticAsync();
        var data = server.Service<GameData>();
        Assert.All(Enumerable.Range(0, 200).Select(i => BotProfiles.For(data, i)), p => Assert.Equal(new BotProfiles.Profile(1, 1000, 1, 0), p));
    }

    [Fact]
    public void OnlyANoviceStillShortOfItsProfileIsSeeded()
    {
        var knight = new BotProfiles.Profile(60, 1400, 30, 131);
        Assert.True(BotSeeder.Needs(knight, 1, 1000)); // a new Novice
        Assert.True(BotSeeder.Needs(knight, 1, 1400)); // a seed cut short after its job: done again
        Assert.True(BotSeeder.Needs(knight, 60, 1000)); // an older seed that set the level first
        Assert.False(BotSeeder.Needs(knight, 60, 1400)); // seeded
        Assert.False(BotSeeder.Needs(new BotProfiles.Profile(1, 1000, 1, 0), 1, 1000)); // a newcomer
        Assert.False(BotSeeder.Needs(new BotProfiles.Profile(6, 1000, 6, 0), 6, 1000)); // a Novice that levelled itself
    }

    [ClientDataFact]
    public async Task ProfilesFollowThePopulationAndTheClientsJobLadder()
    {
        await using var server = await TestServer.StartClientAsync();
        var data = server.Service<GameData>();
        var profiles = Enumerable.Range(0, 4000).Select(i => BotProfiles.For(data, i)).ToArray();
        Assert.Equal(profiles, Enumerable.Range(0, 4000).Select(i => BotProfiles.For(data, i))); // the same at every start
        double Share(int low, int high) => profiles.Count(p => p.Level >= low && p.Level <= high) / 4000.0;
        Assert.InRange(Share(1, 9), 0.02, 0.06);
        Assert.InRange(Share(50, 69), 0.24, 0.32);
        Assert.InRange(Share(90, 99), 0.09, 0.15);
        foreach (var p in profiles)
        {
            var job = JobConfig.Get(data, p.Career)!.Value;
            int rank = p.Level < 10 ? 1 : p.Level < 30 ? 2 : p.Level < 40 ? 3 : p.Level < 50 ? 4 : 5;
            Assert.Equal(rank, (int)job.JobRank);
            Assert.InRange(p.JobLevel, 1, rank == 1 ? 10 : 40);
            if (rank > 1) Assert.Contains(p.School, job.ProfessionId);
        }
        Assert.Equal(7, profiles.Where(p => p.Level >= 50).Select(p => p.Career).Distinct().Count()); // every playable line
    }

    [ClientDataFact]
    public async Task SeededBotsAreThePlayersTheirProfilesSayAndStaySoAfterARestart()
    {
        string db = Path.Combine(Path.GetTempPath(), "ro3emu-seed-" + Guid.NewGuid().ToString("N"));
        try
        {
            (string, int, int)[] before;
            await using (var server = await StartAsync(db))
            {
                before = await CheckAsync(server);
                Assert.Equal(0, server.Service<AccountStore>().BotWrites);
            }
            await using var again = await StartAsync(db);
            Assert.Equal(before, await CheckAsync(again)); // not seeded twice
            Assert.Equal(0, again.Service<AccountStore>().BotWrites);
        }
        finally { try { Directory.Delete(db, recursive: true); } catch (IOException) { } }
    }

    private static Task<TestServer> StartAsync(string db) => TestServer.StartClientAsync(o =>
    {
        o.SoloWorld.Bots = 30;
        o.SoloWorld.Towns = [10100];
        o.SoloWorld.Fields = [];
    }, dataDir: db);

    /// <summary>Each bot as its profile says: level and job, the skill window open past the first job, its profession's
    /// recommended stats, a weapon in hand and a filled skill bar from level 10, armour on.</summary>
    private static async Task<(string, int, int)[]> CheckAsync(TestServer server)
    {
        var director = server.Service<BotDirector>();
        await director.Started.WaitAsync(TimeSpan.FromSeconds(180));
        var data = server.Service<GameData>();
        var functions = server.Service<FunctionService>();
        var bots = await server.OnLoopAsync(() => Task.FromResult(director.Online.Select(b => (
            Account: b.Account!, b.Progress!.Level, b.Progress.Career, Skills: functions.IsOpen(b, 10),
            Weapon: b.Items.Any(i => i.Grid == 1), Worn: b.Items.Count(i => i.Grid > 0), Bar: b.Progress.SkillBar.Count(s => s.Value > 0), Stats: b.Progress.Stats.Sum())).ToArray()));
        Assert.Equal(30, bots.Length);
        var index = Enumerable.Range(0, 30).ToDictionary(BotRoster.Account);
        foreach (var bot in bots)
        {
            var profile = BotProfiles.For(data, index[bot.Account]);
            Assert.Equal((profile.Level, profile.Career), (bot.Level, bot.Career));
            if (JobConfig.Get(data, bot.Career)!.Value.JobRank < 2) continue;
            Assert.True(bot.Skills, $"{bot.Account} level {bot.Level} has no skill window");
            Assert.True(bot.Stats > 6, $"{bot.Account} level {bot.Level} job {bot.Career} kept its stats at 1");
            Assert.True(bot.Weapon, $"{bot.Account} level {bot.Level} job {bot.Career} holds no weapon");
            Assert.True(bot.Worn >= 4, $"{bot.Account} level {bot.Level} wears {bot.Worn} pieces");
            Assert.True(bot.Bar > 0, $"{bot.Account} level {bot.Level} job {bot.Career} has an empty skill bar");
        }
        return [.. bots.Select(b => (b.Account, b.Level, b.Career)).OrderBy(b => b.Account)];
    }
}
