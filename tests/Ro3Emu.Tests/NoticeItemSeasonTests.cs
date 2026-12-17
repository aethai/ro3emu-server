using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>#1051: an entry-and-count notice item carries the season a seasonal item needs (LC_ItemHelper.GetIsSeasonItemValid).</summary>
public sealed class NoticeItemSeasonTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartClientAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [ClientDataFact]
    public void ASeasonalNoticeItemCarriesTheCurrentSeason()
    {
        var character = _server.Service<CharacterService>();
        int season = _server.Service<SeasonService>().SeasonId;
        Assert.NotEqual(0, season);
        Assert.Equal(season, character.NoticeItem(1201033, 2).Season); // Advanced Ignition Agent, _iSeasonResetType 1
        Assert.Equal(2, character.NoticeItem(1201033, 2).Stack);
        Assert.Equal(0, character.NoticeItem(1291002, 1).Season);      // Vivify Potion, not seasonal
    }
}
