using Microsoft.Extensions.Time.Testing;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>
/// A monster kill's reward raises CharacterService.StateChanged only when it touched what a listener reads
/// (CharacterInventoryService.QuietKillReward): a level change, a card, or an entry a listener watches. Any other
/// exchange raises it as before. Synthetic item 1000000 is an ordinary consumable.
/// </summary>
public sealed class KillRewardStateTests : IAsyncLifetime
{
    private const int Consumable = 1000000;
    private readonly FakeTimeProvider _clock = TestServer.CreateFakeClock();
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartSyntheticAsync(clock: _clock);

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private static ExchangeRequest Loot(bool kill) => new()
    {
        Goods = [(Consumable, 1)], Popup = false, Sync = false,
        RewardSettlement = kill ? new RewardSettlement("kill/test/" + Guid.NewGuid().ToString("N"), "monster-kill") : null,
    };

    // The award runs on the loop of the session's map, as a kill's does: its hooks run there in place (stage E1).
    private Task OnSession(GameSession s, Func<Task> work) => _server.OnLoopAsync(() => _server.Loop.OnSessionAsync(s, _ => work()));

    [Fact]
    public async Task OrdinaryKillLootRaisesNothingAndAWatchedEntryOrAnotherExchangeDoes()
    {
        var bot = await _server.InWorldAsync("Loot");
        var s = _server.Session(bot);
        var character = _server.Service<CharacterService>();
        int raised = 0;
        using var counting = character.StateChanged.Subscribe(session => { if (session == s) raised++; });

        await OnSession(s, async () => Assert.NotNull(await character.ExchangeAsync(s, Loot(kill: true))));
        Assert.Equal(0, raised);

        await OnSession(s, async () => Assert.NotNull(await character.ExchangeAsync(s, Loot(kill: false))));
        Assert.Equal(1, raised);

        character.WatchStateEntries(() => [Consumable]);
        await OnSession(s, async () => Assert.NotNull(await character.ExchangeAsync(s, Loot(kill: true))));
        Assert.Equal(2, raised);
    }

    /// <summary>A watch that names its listener wakes only that listener on an otherwise quiet kill (NewActivityService's
    /// pass EXP); a second watch of the same entry without a listener wakes everyone again.</summary>
    [Fact]
    public async Task AWatchWithItsListenerWakesOnlyThatListener()
    {
        var bot = await _server.InWorldAsync("Pass");
        var s = _server.Session(bot);
        var character = _server.Service<CharacterService>();
        int owner = 0, other = 0;
        Action<GameSession> watcher = session => { if (session == s) owner++; };
        using var watching = character.StateChanged.Subscribe(watcher);
        using var bystander = character.StateChanged.Subscribe(session => { if (session == s) other++; });
        character.WatchStateEntries(() => [Consumable], watcher);

        await OnSession(s, async () => Assert.NotNull(await character.ExchangeAsync(s, Loot(kill: true))));
        Assert.Equal((1, 0), (owner, other));

        character.WatchStateEntries(() => [Consumable]);
        await OnSession(s, async () => Assert.NotNull(await character.ExchangeAsync(s, Loot(kill: true))));
        Assert.Equal((2, 1), (owner, other));
    }

    /// <summary>An award a kill earned that joins its held bag sync (the pass EXP of ActivityPassService) is as quiet as the
    /// kill: a watched entry with a named listener wakes that listener only; any other award still wakes everyone.</summary>
    [Fact]
    public async Task APassKillAwardWakesOnlyTheListenersOfItsWatchedEntry()
    {
        var bot = await _server.InWorldAsync("Award");
        var s = _server.Session(bot);
        var character = _server.Service<CharacterService>();
        await OnSession(s, async () => Assert.NotNull(await character.ExchangeAsync(s, Loot(kill: false)))); // a stack to add to
        int owner = 0, other = 0;
        Action<GameSession> watcher = session => { if (session == s) owner++; };
        using var watching = character.StateChanged.Subscribe(watcher);
        using var bystander = character.StateChanged.Subscribe(session => { if (session == s) other++; });
        character.WatchStateEntries(() => [Consumable], watcher);
        var plan = new AwardPlan(0, 0, [new AwardGrant(Consumable, 1)]);

        await OnSession(s, async () => Assert.True(await character.ApplyAwardAsync(s, plan, holdKillBagSync: true)));
        Assert.Equal((1, 0), (owner, other));
        await OnSession(s, async () => Assert.True(await character.ApplyAwardAsync(s, plan)));
        Assert.Equal((2, 1), (owner, other));
    }

    /// <summary>A currency (the pass EXP is one) never enters the award's gained items; it is looked up from the grants:
    /// its named listener hears of it, and once it is also watched without a listener everyone does.</summary>
    [Fact]
    public async Task APassKillAwardOfACurrencyWakesItsListenerAndAnUnnamedWatchWakesAll()
    {
        const int Coin = 2; // synthetic currency (ItemConfig _iType 1)
        var bot = await _server.InWorldAsync("Coin");
        var s = _server.Session(bot);
        var character = _server.Service<CharacterService>();
        int owner = 0, other = 0;
        Action<GameSession> watcher = session => { if (session == s) owner++; };
        using var watching = character.StateChanged.Subscribe(watcher);
        using var bystander = character.StateChanged.Subscribe(session => { if (session == s) other++; });
        character.WatchStateEntries(() => [Coin], watcher);
        var plan = new AwardPlan(0, 0, [new AwardGrant(Coin, 3)]);

        await OnSession(s, async () => Assert.True(await character.ApplyAwardAsync(s, plan, holdKillBagSync: true)));
        Assert.Equal((1, 0), (owner, other));
        character.WatchStateEntries(() => [Coin]);
        await OnSession(s, async () => Assert.True(await character.ApplyAwardAsync(s, plan, holdKillBagSync: true)));
        Assert.Equal((2, 1), (owner, other));
    }
}
