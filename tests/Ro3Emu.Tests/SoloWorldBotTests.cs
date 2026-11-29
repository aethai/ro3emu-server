using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Diagnostics;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Bots;
using Ro3Emu.Server.Game.Persistence;

namespace Ro3Emu.Tests;

/// <summary>In-process players (Ro3Emu:SoloWorld:Bots): real logins without a client, shown to players, never persisted.</summary>
public sealed class SoloWorldBotTests : IAsyncLifetime
{
    private const int Bots = 3;
    private TestServer _server = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartSyntheticAsync(o =>
        {
            o.SoloWorld.Bots = Bots;
            o.SoloWorld.Towns = [SyntheticData.Town];
            o.SoloWorld.Fields = []; // a town bot, not a farmer of 10111 (SoloWorldOptions.DefaultFields)
        });
        await BotsReadyAsync();
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private Task BotsReadyAsync() => _server.Service<BotDirector>().Started.WaitAsync(TimeSpan.FromSeconds(30));

    private Task<T> OnLoop<T>(Func<T> read) => _server.OnLoopAsync(() => Task.FromResult(read()));

    private Task<GameSession[]> OnlineBots() => OnLoop(() => _server.Service<BotDirector>().Online.ToArray());

    [Fact]
    public async Task BotsLogInThroughTheClientHandlersAndStandInTheWorld()
    {
        var bots = await OnlineBots();
        Assert.Equal(Bots, bots.Length);
        foreach (var bot in bots)
        {
            Assert.True(bot.IsBot);
            Assert.NotNull(bot.Role);
            Assert.False(bot.SceneLoading);
            Assert.Equal(SyntheticData.Town, bot.SceneEntry);
            Assert.Equal(0, bot.ViewLimit);
            Assert.StartsWith(AccountStore.BotAccountPrefix, bot.Account);
        }
        var census = await OnLoop(() => SessionCensus.Take(_server.Service<SessionRegistry>()));
        Assert.Equal(Bots, census.Roles.Count(r => r.Bot));
        Assert.Empty(_server.Service<SessionRegistry>().Players());
    }

    [Fact]
    public async Task APlayerSeesTheBotsAndTheyDoNotSeeThePlayer()
    {
        await using var player = await _server.InWorldAsync("Player");
        await _server.UntilAsync(() => _server.Session(player).Visible.Count(s => s.IsBot) == Bots, "player sees the bots");
        int botViews = await OnLoop(() => _server.Service<BotDirector>().Online.Sum(b => b.Visible.Count));
        Assert.Equal(0, botViews);
    }

    [Fact]
    public async Task ABotWritesNothingOnceItIsInTheWorld()
    {
        var positions = _server.Service<PositionPersistence>();
        await OnLoop(() =>
        {
            foreach (var bot in _server.Service<BotDirector>().Online)
            {
                bot.Position = new Romsg.Vec3 { X = bot.Position.X + 1, Y = bot.Position.Y, Z = bot.Position.Z };
                positions.MarkDirty(bot, urgent: true);
            }
            return true;
        });
        // Two seconds of loop time: lazy writes (urgent: the next tick) and the tickers' rounds.
        var elapsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnLoop(() =>
        {
            _server.Loop.Schedule(TimeSpan.FromSeconds(2), () => { elapsed.SetResult(); return Task.CompletedTask; });
            return true;
        });
        await elapsed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, _server.Service<AccountStore>().BotWrites);
    }

    [Fact]
    public async Task ARestartLogsTheSameBotsInAgain()
    {
        var names = (await OnlineBots()).Select(b => b.Role!.Name).Order().ToArray();
        await _server.RestartAsync();
        await BotsReadyAsync();
        var again = (await OnlineBots()).Select(b => b.Role!.Name).Order().ToArray();
        Assert.Equal(names, again);
        Assert.Single(await _server.Service<RoleStore>().ForAccountAsync(BotRoster.Account(0))); // reused, not created again
    }

    [Fact]
    public async Task TheSdkLoginRefusesBotAccounts()
    {
        using var http = new HttpClient();
        var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["identity"] = "bot-0001", ["credential"] = "anything" });
        var response = await http.PostAsync(_server.Http + "/sdk/login", form);
        Assert.Contains("401", await response.Content.ReadAsStringAsync());
    }
}
