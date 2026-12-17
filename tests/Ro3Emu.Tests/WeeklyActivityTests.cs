using System.Text.Json;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Tests;

/// <summary>Ro3Emu:WeeklyActivity (operator feature, not original): the To-Do's Activity, its boxes and Bonus Time by the week.</summary>
public sealed class WeeklyActivityTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartClientAsync(o => o.WeeklyActivity = true);

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private GameSession Session() => _server.Service<SessionRegistry>().All().Single(s => s.Role != null);

    private Task<T> State<T>(Func<GameSession, T> read) => _server.OnLoopAsync(() => Task.FromResult(read(Session())));

    private Task Owned(string origin, Func<GameSession, Task> work)
    {
        var session = Session();
        return _server.OnLoopAsync(() => _server.Service<OwnerRegistry>().RunSessionAsync(origin,
            [ReservationKey.Role(session.Role!.Id)], session, () => work(session)));
    }

    private static async Task<int> Claim(BotClient bot, int stage)
    {
        await bot.SendGameAsync(DailyActivityService.StageGain, new StageRewardGainReq { StageId = stage });
        return (await TestServer.NextAsync(bot, DailyActivityService.StageGain, StageRewardGainResp.Parser)).Result;
    }

    /// <summary>A box needs 7 x _iScore; a day's reset keeps the Activity and the claims, the week's clears them and
    /// mails the reached, unclaimed boxes (DailyActivityService.Compensation) once.</summary>
    [ClientDataFact]
    public async Task ActivityAndBoxesBuildUpOverTheWeek()
    {
        await using var bot = await _server.InWorldAsync("Alice");
        await _server.GmAsync("alice", "!quest done 10105090"); // function 25, the To-Do
        await _server.GmAsync("alice", "!lvl 34"); // pool 80002's level-34 EXP row, as DailyTests reads it
        await _server.GmAsync("alice", "!item 5 120");
        Assert.Equal(120, await State(s => s.Progress!.Currency.GetValueOrDefault(5)));
        Assert.Equal(ErrorCodes.CurrencyShort, await Claim(bot, 7001)); // 7001's _iScore 20: 140 a week
        await _server.GmAsync("alice", "!item 5 20");
        Assert.Equal(0, await Claim(bot, 7001));
        Assert.Equal(ErrorCodes.CurrencyShort, await Claim(bot, 7002)); // 280
        var roles = _server.Service<RoleStore>();
        long role = await State(s => s.Role!.Id);
        List<MailService.Letter> Letters() => [.. (roles.LoadMailbox(role) is { Length: > 0 } blob
            ? JsonSerializer.Deserialize<MailService.Mailbox>(blob) ?? new() : new()).Letters.Where(l => l.TemplateId == 1058)];
        // Each reset starts from other past epochs: a reset's ledger source is its epoch pair.
        Task ResetAsync(int days, int weeks) => Owned("weekly reset fixture", async s =>
        {
            s.Activities.Daily!.DailyEpoch -= 86400 * days;
            s.Activities.Daily.WeeklyEpoch -= 7 * 86400 * weeks;
            roles.SaveDaily(s.Role!.Id, JsonSerializer.SerializeToUtf8Bytes(s.Activities.Daily));
            await _server.Service<DailyActivityService>().ReconcileAsync(s);
        });

        await ResetAsync(days: 1, weeks: 0);
        Assert.Equal(140, await State(s => s.Progress!.Currency.GetValueOrDefault(5)));
        Assert.Contains(7001, await State(s => s.Activities.Daily!.Claims));
        Assert.Equal(ErrorCodes.RewardClaimed, await Claim(bot, 7001));
        Assert.Empty(Letters());

        await _server.GmAsync("alice", "!item 5 140"); // 280: box 7002 reached, left unclaimed
        await ResetAsync(days: 2, weeks: 1);
        Assert.Equal(0, await State(s => s.Progress!.Currency.GetValueOrDefault(5)));
        Assert.DoesNotContain(7001, await State(s => s.Activities.Daily!.Claims));
        Assert.Equal(0, roles.LoadProgress(role).Currency.GetValueOrDefault(5));
        // Box 7002 only, as its claim pays (DailyTests.ResetMailsTheReachedUnclaimedToDoBoxesOnce): 7001 was claimed.
        var letter = Assert.Single(Letters());
        Assert.Contains(letter.Attachments, a => a.Entry == 407 && a.Count == 200);
        Assert.Contains(letter.Attachments, a => a.Entry == 1200701 && a.Count == 1);
        Assert.Empty(await State(s => s.Activities.Daily!.Compensation));
    }

    /// <summary>The bank holds two weeks of the daily 60 minutes (840) instead of OnHookFightTimeLimit's 180.</summary>
    [ClientDataFact]
    public async Task BonusTimeBankHoldsTwoWeeksOfTheDailyAllowance()
    {
        await using var bot = await _server.InWorldAsync("Alice");
        await _server.GmAsync("alice", "!lvl 37");
        await _server.GmAsync("alice", "!quest done 10105090");
        await Owned("AFK bank cap fixture", s =>
        {
            var state = s.Activities.WildAfk!;
            state.Info.HighMultiplierTimeSeconds = 1200;
            state.DailyEpoch = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(state.DailyEpoch).LocalDateTime.AddDays(-30)).ToUnixTimeSeconds();
            return Task.CompletedTask;
        });
        await bot.SendGameAsync(WildAfkService.Info, new WildAFKInfoReq());
        Assert.Equal(840 * 60, (await TestServer.NextAsync(bot, WildAfkService.Info, WildAFKInfoRsp.Parser)).CurAfkTime);
    }
}
