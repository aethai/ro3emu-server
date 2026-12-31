using Microsoft.Extensions.Time.Testing;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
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
    public void MissingGearIsPrunedFromBothHandsAndEveryPlanWithoutChangingTheOriginal()
    {
        var original = new Romsg.DBEquipInfo();
        original.EquipPlans[0] = new() { ItemsEquipGrid = { [1] = 9, [2] = 9, [3] = 8 } };
        original.EquipPlans[1] = new() { ItemsEquipGrid = { [1] = 9, [3] = 8 } };
        var staged = original.Clone();
        InvItem[] items = [new() { Guid = 8 }];
        Assert.True(StagedBag.PruneEquipmentPlans(staged, items));
        Assert.False(StagedBag.PruneEquipmentPlans(staged, items));
        Assert.All(staged.EquipPlans.Values, plan => Assert.Equal(8, Assert.Single(plan.ItemsEquipGrid).Value));
        Assert.Equal(9, original.EquipPlans[0].ItemsEquipGrid[2]);
        Assert.Equal(9, original.EquipPlans[1].ItemsEquipGrid[1]);
    }

    [Fact]
    public void NestedBagIndexesDoNotShareEntriesAndDuplicateIdsStillFail()
    {
        var data = _server.Service<GameData>();
        var item = new InvItem { Guid = 9, Stack = 4 };
        using var outer = StagedBag.ByGuid(data, [item]);
        Assert.Throws<ArgumentException>(() =>
        {
            using var duplicate = StagedBag.ByGuid(data, [item, item]);
        });
        using var inner = StagedBag.ByGuid(data, []);
        Assert.Empty(inner.Rows);
        Assert.Same(item, outer.Rows[9]);
        using var stacks = StagedBag.Stacks(data, [item]);
        item.Stack++;
        Assert.Equal(4, stacks.Rows[9]);
    }

    [Fact]
    public void PublishingMapsRepeatedGrantsToTheSurvivingStackAndKeepsTheUndoValue()
    {
        var original = new InvItem { Guid = 1, Stack = 4 };
        var merged = original.Clone();
        merged.Stack = 9;
        var fresh = new InvItem { Guid = 3, Stack = 1 };
        List<InvItem> items = [original, new() { Guid = 2 }];
        List<InvItem> grants = [merged, fresh, merged];
        List<(InvItem Live, InvItem Previous)> changes = [];
        StagedBag.Publish(items, [fresh, merged], grants, changes, _server.Service<GameData>());
        Assert.Equal([fresh, original], items);
        Assert.Equal([original, fresh, original], grants);
        Assert.Equal(9, original.Stack);
        var undo = Assert.Single(changes);
        Assert.Same(original, undo.Live);
        Assert.Equal(4, undo.Previous.Stack);
    }

    [Fact]
    public void PublishingRejectsAnUnstagedReferenceEvenWhenTheGuidIsPresent()
    {
        var item = new InvItem { Guid = 1, Stack = 4 };
        Assert.Throws<KeyNotFoundException>(() => StagedBag.Publish([item], [item], [item.Clone()], [], _server.Service<GameData>()));
    }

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

    /// <summary>An exchange stages on copies of only the stacks it may change (StagedBag): a granted good's stack and an
    /// auto-decompose return's stack are copied before they grow, so the live bag is unchanged until the commit (or after a
    /// refused one), while every other item is staged as the live object itself.</summary>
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
        (int Consumable, int Material, bool OtherShared)? whileStaged = null;
        ExchangeRequest Kill(string source, bool refuse) => new()
        {
            Goods = [(Consumable, 3), (Equipment, 1)], Popup = false, Sync = false,
            RewardSettlement = new RewardSettlement(source, "monster-kill", autoDecompose: true),
            Persist = _ =>
            {
                // Staged, not yet committed: session.Items is the staged bag here.
                whileStaged = (consumable.Stack, material.Stack, s.Items.Single(i => i.Entry == Other) == other);
                if (refuse) throw new InvalidOperationException("refused for the test");
            },
        };
        // On the loop of the session's map, as a kill's award runs.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _server.OnLoopAsync(() => _server.Loop.OnSessionAsync(s, async _ =>
            await character.ExchangeAsync(s, Kill("kill/test/refused", refuse: true)))));
        Assert.Equal((1, 5, true), whileStaged);
        Assert.Equal((1, 5), (consumable.Stack, material.Stack)); // a refused staging left the live bag as it was
        await _server.OnLoopAsync(() => _server.Loop.OnSessionAsync(s, async _ =>
            Assert.NotNull(await character.ExchangeAsync(s, Kill("kill/test/staging", refuse: false)))));
        Assert.Equal((1, 5, true), whileStaged);
        var held = await _server.OnLoopAsync(() => Task.FromResult(s.Items.ToList()));
        Assert.Same(consumable, Assert.Single(held, i => i.Entry == Consumable));
        Assert.Same(material, Assert.Single(held, i => i.Entry == Material));
        Assert.Same(other, Assert.Single(held, i => i.Entry == Other));
        Assert.Equal((4, 7, 7), (consumable.Stack, material.Stack, other.Stack)); // the equipment came as two materials
    }
}
