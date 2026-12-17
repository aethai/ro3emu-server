using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class GroupContentTests
{
    /// <summary>The client enables the Mock Battle match button only while the 5004 row carries state "Matching" inside
    /// its window; the state follows the phases without a login, and the sign-up it allows is accepted.</summary>
    [ClientDataFact]
    public async Task TheMockBattleRowCarriesItsPhaseSoTheMatchButtonOpens()
    {
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!lvl 99");
        var schedule = Service<TimedTodoSchedule>();
        var clock = Service<ActivityClock>();
        long now = _clock.GetUtcNow().ToUnixTimeSeconds();
        var matching = clock.Segments(CasualBattleService.TimeLimit, now).Where(w => w.State == "Matching" && w.Start > now).ToArray();
        Assert.NotEmpty(matching);
        Assert.All(matching, w => Assert.True(schedule.CurrentOrNext(CasualBattleService.ActivityId, w.Start + 1)!.Contains(w.Start + 1)));

        DBDailyActivityData Row() => ((DBDailyActivityInfo)Session(alice).Synced[DailyActivityService.ActivitySync]).ActivityData[CasualBattleService.ActivityId];
        async Task Phase(string state)
        {
            await OnLoop(() =>
            {
                schedule.TestWindows[CasualBattleService.ActivityId] = new(now, now + 900);
                clock.TestWindows[CasualBattleService.TimeLimit] = new ActivityClock.Window(state, now, now + 900);
                return Task.CompletedTask;
            });
            _clock.Advance(TimeSpan.FromSeconds(1));
            await Tick();
            Assert.True(SpinWait.SpinUntil(() => Row().ActivityInfo?.State == state, Wait));
        }
        await Phase("Matching");
        Assert.True(Row().StartTime <= now && now < Row().EndTime);
        Assert.Equal(0, (await SignUp(alice)).Result);
        await Phase("Battling");
        await OnLoop(() => { clock.TestWindows.Clear(); return Task.CompletedTask; });
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Tick();
        Assert.True(SpinWait.SpinUntil(() => Row().ActivityInfo?.State == "_close", Wait));
    }

    /// <summary>A sign-up starts the client's HUD search (shared match messages, entry 3304); its cancel button takes the
    /// role out of the queue; the search ends when the match starts.</summary>
    [ClientDataFact]
    public async Task TheMockBattleSignUpShowsTheSearchAndCanBeCancelled()
    {
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        foreach (var bot in new[] { alice, bob }) await Gm(bot, "!lvl 99");
        await Gm(alice, "!casual open");
        Assert.Equal(0, (await SignUp(alice)).Result);
        var search = await Next(alice, DungeonMatchService.StartMatch, StartMatchResp.Parser);
        Assert.Equal((0, CasualBattleService.ActivityId), (search.Result, search.MatchEntryId));
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeSeconds(), search.MatchStartTime);

        await alice.SendGameAsync(DungeonMatchService.CancelMatch, new CancelMatchReq { MatchEntryId = CasualBattleService.ActivityId });
        Assert.Equal(0, (await Next(alice, DungeonMatchService.CancelMatch, CancelMatchResp.Parser)).Result);
        Assert.Equal(0, (await SignUp(alice)).Result); // free again: no longer "already in an instance"
        Assert.Equal(0, (await SignUp(bob)).Result);
        await Gm(alice, "!casual start");
        foreach (var bot in new[] { alice, bob })
            Assert.False((await Next(bot, DungeonMatchService.CancelNotify, CancelMatchNotify.Parser)).ManualCancel);
        await Load(alice, CasualBattleService.Scene);
    }
}
