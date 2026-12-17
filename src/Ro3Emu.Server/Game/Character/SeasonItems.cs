using Romsg;

namespace Ro3Emu.Server.Game;

/// <summary>
/// A seasonal item (ItemConfig._iSeasonResetType) with no season reads "This item has expired"
/// (LC_ItemHelper.GetIsSeasonItemValid), in the bag and on a reward notice's entry-and-count item alike (#1051). Nothing
/// lapses here (all content stays open), so it belongs to the current season (inferred).
/// </summary>
internal static class SeasonItems
{
    internal static ItemBaseInfo Stamp(Data.Config.ItemConfig? config, int season, ItemBaseInfo info)
    {
        if (config is { SeasonResetType: not 0 }) info.Season = season;
        return info;
    }
}
