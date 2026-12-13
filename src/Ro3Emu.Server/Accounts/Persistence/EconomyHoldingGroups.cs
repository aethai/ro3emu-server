using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>A role's holdings grouped by asset, each group in location-key order (the legs' order).</summary>
internal static class EconomyHoldingGroups
{
    internal static Dictionary<EconomyAsset, EconomyHolding[]> ByAsset(
        Dictionary<(EconomyAsset Asset, EconomyLocation Location), EconomyHolding> holdings)
    {
        var lists = new Dictionary<EconomyAsset, List<EconomyHolding>>();
        foreach (var holding in holdings.Values)
        {
            if (!lists.TryGetValue(holding.Asset, out var list)) lists[holding.Asset] = list = [];
            list.Add(holding);
        }
        var groups = new Dictionary<EconomyAsset, EconomyHolding[]>(lists.Count);
        foreach (var (asset, list) in lists)
            groups[asset] = [.. list.OrderBy(x => x.Location.Key, StringComparer.Ordinal)];
        return groups;
    }
}
