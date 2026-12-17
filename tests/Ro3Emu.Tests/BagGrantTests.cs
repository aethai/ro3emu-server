using Microsoft.Extensions.Time.Testing;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>A granted item stacks only in the bag pack it goes to (CharacterService.CanStackGrant): a stack of the same
/// entry in the merchant cart (pack 100) is cargo, not bag space. Synthetic item 1000000 is a stackable consumable.</summary>
public sealed class BagGrantTests : IAsyncLifetime
{
    private const int Consumable = 1000000, Cart = 100;
    private readonly FakeTimeProvider _clock = TestServer.CreateFakeClock();
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartSyntheticAsync(clock: _clock);

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    [Fact]
    public async Task AGrantDoesNotStackIntoTheMerchantCart()
    {
        var bot = await _server.InWorldAsync("Cargo");
        var s = _server.Session(bot);
        var character = _server.Service<CharacterService>();
        var cargo = new InvItem { Guid = 9_200_001, Entry = Consumable, Stack = 1, Pack = Cart, Sort = 1 };
        await _server.OnLoopAsync(async () =>
        {
            s.Items.RemoveAll(i => i.Entry == Consumable);
            s.Items.Add(cargo);
            Assert.NotNull(await character.ExchangeAsync(s, new ExchangeRequest { Goods = [(Consumable, 3)], Popup = false, Sync = false }));
        });
        var held = await _server.OnLoopAsync(() => Task.FromResult(s.Items.Where(i => i.Entry == Consumable).Select(i => (i.Pack, i.Stack)).ToList()));
        Assert.Contains((Cart, 1), held);
        Assert.Contains((1, 3), held);
    }

    /// <summary>An exchange stages on copies of only the stacks it may change (StagedCopy): a granted good's stack and an
    /// auto-decompose return's stack are copied before they grow, so the live bag is unchanged until the commit, and every
    /// other item stays the very object it was.</summary>
    [Fact]
    public async Task AGrantChangesTheLiveBagOnlyAfterItsCommit()
    {
        const int Material = 1004000, Other = 1200000, Equipment = 2010121;
        var bot = await _server.InWorldAsync("Staging");
        var s = _server.Session(bot);
        var character = _server.Service<CharacterService>();
        character.AutoDecomposeReturns = (_, item) => item.Entry == Equipment ? [(Material, 2L)] : [];
        await _server.OnLoopAsync(async () =>
        {
            s.Items.RemoveAll(i => i.Entry is Consumable or Material or Other);
            Assert.NotNull(await character.ExchangeAsync(s, new ExchangeRequest
            {
                Goods = [(Consumable, 1), (Material, 5), (Other, 7)], Popup = false, Sync = false,
            }));
        });
        var (consumable, material, other) = await _server.OnLoopAsync(() => Task.FromResult((
            s.Items.Single(i => i.Entry == Consumable), s.Items.Single(i => i.Entry == Material), s.Items.Single(i => i.Entry == Other))));
        (int Consumable, int Material)? whileStaged = null;
        // On the loop of the session's map, as a kill's award runs.
        await _server.OnLoopAsync(() => _server.Loop.OnSessionAsync(s, async _ =>
            Assert.NotNull(await character.ExchangeAsync(s, new ExchangeRequest
            {
                Goods = [(Consumable, 3), (Equipment, 1)], Popup = false, Sync = false,
                RewardSettlement = new RewardSettlement("kill/test/staging", "monster-kill", autoDecompose: true),
                Persist = _ => whileStaged = (consumable.Stack, material.Stack), // staged, not yet committed
            }))));
        Assert.Equal((1, 5), whileStaged);
        var held = await _server.OnLoopAsync(() => Task.FromResult(s.Items.ToList()));
        Assert.Same(consumable, Assert.Single(held, i => i.Entry == Consumable));
        Assert.Same(material, Assert.Single(held, i => i.Entry == Material));
        Assert.Same(other, Assert.Single(held, i => i.Entry == Other));
        Assert.Equal((4, 7, 7), (consumable.Stack, material.Stack, other.Stack)); // the equipment came as two materials
    }
}
