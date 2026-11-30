using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;

namespace Ro3Emu.Tests;

/// <summary>A world that has been running for a while: bots at every level, in every job line, with the history to match.</summary>
public sealed class SoloWorldSeedingTests
{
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
    public async Task SeededBotsAreThePlayersTheirProfilesSay()
    {
        await using var server = await TestServer.StartClientAsync(o =>
        {
            o.SoloWorld.Bots = 24;
            o.SoloWorld.Towns = [10100];
            o.SoloWorld.Fields = [];
        });
        var director = server.Service<BotDirector>();
        await director.Started.WaitAsync(TimeSpan.FromSeconds(180));
        var data = server.Service<GameData>();
        var functions = server.Service<FunctionService>();
        var bots = await server.OnLoopAsync(() => Task.FromResult(director.Online.Select(b => (
            b.Account!, b.Progress!.Level, b.Progress.Career, b.Progress.JobLevel,
            Skills: functions.IsOpen(b, 10), Worn: b.Items.Count(i => i.Grid > 0))).ToArray()));
        Assert.Equal(24, bots.Length);
        var index = Enumerable.Range(0, 24).ToDictionary(BotRoster.Account);
        foreach (var (account, level, career, jobLevel, skills, worn) in bots)
        {
            var profile = BotProfiles.For(data, index[account]);
            Assert.Equal((profile.Level, profile.Career), (level, career));
            // Quests as far as the level reaches: the skill window (quest 10101170) open once past the first job change.
            if (JobConfig.Get(data, career)!.Value.JobRank >= 2) Assert.True(skills, $"{account} level {level} has no skill window");
            if (level >= 10) Assert.True(worn >= 3, $"{account} level {level} wears {worn} pieces");
        }
        Assert.Equal(0, server.Service<AccountStore>().BotWrites);
    }
}
