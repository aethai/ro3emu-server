using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>
/// An item's bag pack is the BackpackConfig tab whose _iTabContent lists its _iType (CharacterInventoryService.ConfigPack),
/// not ItemConfig._iBagTab. Synthetic rows: 3990011 a material naming tab 4, 3990012 a totem and 3990013 a Soul Echo
/// naming tab 1, 3990014 a material naming the card tab.
/// </summary>
public sealed class BagPackRuleTests
{
    private static readonly GameData Data = new(Options.Create(new ServerOptions { GameDataDir = SyntheticData.Dir }),
        NullLogger<GameData>.Instance);

    [Fact]
    public void TotemLoginSkipsOnlyBagsWithNoNormalizationOrMarkerWork()
    {
        var state = new Romsg.DBTotemInfo { CurrentPlan = 2 };
        state.TotemPlans[2] = new Romsg.TotemPlan();
        state.TotemPlans[2].SetUpTotem[1] = 0;
        var item = new InvItem { Guid = 17, Entry = 3990011, Pack = 4 };
        Assert.False(TotemService.NeedsLoginMarkers(Data, [item], state));
        Assert.True(TotemService.NeedsLoginMarkers(Data, [new InvItem { Entry = 3990012, Pack = 100 }], state));
        item.Attrs = new() { [10001] = 1 };
        Assert.True(TotemService.NeedsLoginMarkers(Data, [item], state));
        TotemService.ApplyMarkers([item], state, 10);
        Assert.Equal(0, item.Attrs[10001]);
        Assert.False(TotemService.NeedsLoginMarkers(Data, [item], state));
        state.TotemPlans[2].SetUpTotem[1] = item.Guid;
        Assert.True(TotemService.NeedsLoginMarkers(Data, [item], state));
    }

    [Theory]
    [InlineData(3990011, 1)] // a material in the Divine Totem tab was the reported bug
    [InlineData(3990014, 1)] // a non-card in the card pack breaks the client's card sort
    [InlineData(3990012, 4)] // totems live in PackType_Totem whatever _iBagTab says
    [InlineData(3990013, 5)] // Soul Echoes in PackType_Emblem
    [InlineData(1000000, 1)] // a consumable
    [InlineData(3990004, 1)]
    public void ThePackFollowsTheItemTypeTab(int entry, int pack) =>
        Assert.Equal(pack, CharacterService.ConfigPack(Data, Data.Row("ItemConfig", entry)!.Value));

    [Fact]
    public void EquipmentGoesToTheEquipmentPack()
    {
        var equip = Data.Table("ItemConfig").Values.First(r => GameData.Int(r, "_iType") == 5);
        Assert.Equal(2, CharacterService.ConfigPack(Data, equip));
    }
}
