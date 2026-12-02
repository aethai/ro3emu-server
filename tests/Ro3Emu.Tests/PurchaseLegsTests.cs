using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Tests;

/// <summary>
/// The ledger legs of a purchase-shaped command (a kill's monster-kill among them) are stored with their order and
/// numbers, so the faster grouping must produce the same legs, or refuse with the same error, as the implementation the
/// stored ledger came from. The legacy leg builder below is that implementation, kept verbatim but for its inputs.
/// </summary>
public sealed class PurchaseLegsTests
{
    private static readonly EconomyOwner Role = new(EconomyOwnerKind.Role, "7");
    private static readonly string[] Kinds = ["monster-kill", "gather-yield", "cd13e/quest-award", "world-revive", "npc-shop"];

    [Fact]
    public void FasterLegsMatchTheStoredLedgerOnRandomBags()
    {
        var random = new Random(20261202);
        int compared = 0, refused = 0;
        for (int round = 0; round < 4000; round++)
        {
            var (before, after, costs, goods) = Scenario(random, consistent: round % 5 != 0);
            string kind = Kinds[round % Kinds.Length];
            var (expected, expectedError) = Run(() => LegacyLegs(before, after, costs, goods, kind, "op", "src"));
            var (actual, actualError) = Run(() => EconomyTransactionPlan.PurchaseLegs(before, after, costs, goods, kind, "op", "src"));
            Assert.Equal(expectedError, actualError);
            if (expected == null) { refused++; continue; }
            Assert.Equal(expected, actual!);
            compared++;
        }
        Assert.True(compared > 2000 && refused > 200, $"compared {compared}, refused {refused}");
    }

    private static (List<EconomyLeg>? Legs, string? Error) Run(Func<List<EconomyLeg>> build)
    {
        try { return (build(), null); }
        catch (InvalidOperationException e) { return (null, e.Message); }
    }

    private static (Dictionary<(EconomyAsset, EconomyLocation), EconomyHolding> Before,
        Dictionary<(EconomyAsset, EconomyLocation), EconomyHolding> After, Dictionary<EconomyAsset, long> Costs,
        Dictionary<EconomyAsset, long> Goods) Scenario(Random random, bool consistent)
    {
        var before = new Dictionary<(EconomyAsset, EconomyLocation), EconomyHolding>();
        int rows = random.Next(0, 40);
        for (int i = 0; i < rows; i++)
        {
            var asset = Asset(random);
            var location = Location(asset, random.Next(1, 60));
            before.TryAdd((asset, location), new(asset, location, random.Next(1, 50), asset.Kind == EconomyAssetKind.Item ? "fp" + random.Next(3) : ""));
        }
        var after = new Dictionary<(EconomyAsset, EconomyLocation), EconomyHolding>(before);
        var costs = new Dictionary<EconomyAsset, long>();
        var goods = new Dictionary<EconomyAsset, long>();
        int edits = random.Next(0, 4);
        for (int e = 0; e < edits; e++)
        {
            int choice = random.Next(4);
            if (choice < 2 && after.Count > 0)
            {
                var key = after.Keys.ElementAt(random.Next(after.Count));
                var holding = after[key];
                long use = random.Next(1, (int)holding.Quantity + 1);
                if (use == holding.Quantity) after.Remove(key); else after[key] = holding with { Quantity = holding.Quantity - use };
                costs[key.Item1] = costs.GetValueOrDefault(key.Item1) + use;
            }
            else
            {
                var asset = Asset(random);
                var location = Location(asset, random.Next(1, 60));
                long add = random.Next(1, 20);
                var key = (asset, location);
                after[key] = after.TryGetValue(key, out var was) ? was with { Quantity = was.Quantity + add }
                    : new(asset, location, add, asset.Kind == EconomyAssetKind.Item ? "fp" + random.Next(3) : "");
                goods[asset] = goods.GetValueOrDefault(asset) + add;
            }
        }
        // Same-asset overlap: a cost paid from a stack the command also refills.
        if (random.Next(3) == 0 && before.Count > 0)
        {
            var key = before.Keys.ElementAt(random.Next(before.Count));
            costs[key.Item1] = costs.GetValueOrDefault(key.Item1) + 1;
            goods[key.Item1] = goods.GetValueOrDefault(key.Item1) + 1;
        }
        if (!consistent)
        {
            switch (random.Next(3))
            {
                case 0 when after.Count > 0:
                    var key = after.Keys.ElementAt(random.Next(after.Count));
                    after[key] = after[key] with { Fingerprint = after[key].Fingerprint + "x" };
                    break;
                case 1: costs[Asset(random)] = random.Next(1, 5); break;
                default:
                    if (after.Count > 0) { var k = after.Keys.First(); after[k] = after[k] with { Quantity = after[k].Quantity + 1 }; }
                    break;
            }
        }
        return (before, after, costs, goods);
    }

    private static EconomyAsset Asset(Random random) => random.Next(4) == 0
        ? new(EconomyAssetKind.Currency, random.Next(1, 4))
        : new(EconomyAssetKind.Item, random.Next(100, 112), random.Next(8) == 0 ? "s1" : "");

    private static EconomyLocation Location(EconomyAsset asset, int slot) => asset.Kind == EconomyAssetKind.Currency
        ? new(Role, EconomyCompartment.Currency, $"role/7/currency/{asset.Id}")
        : new(Role, EconomyCompartment.Inventory, $"item/{slot}/pack-1/grid-{slot % 7}/sort-0", slot.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static List<EconomyLeg> LegacyLegs(Dictionary<(EconomyAsset Asset, EconomyLocation Location), EconomyHolding> before,
        Dictionary<(EconomyAsset Asset, EconomyLocation Location), EconomyHolding> after,
        Dictionary<EconomyAsset, long> costs, Dictionary<EconomyAsset, long> goods, string commandKind, string operationId, string sourceKey)
    {
        var result = new List<EconomyLeg>();
        foreach (var asset in costs.Keys.Concat(goods.Keys).Concat(before.Keys.Select(x => x.Asset))
            .Concat(after.Keys.Select(x => x.Asset)).Distinct().OrderBy(x => (int)x.Kind).ThenBy(x => x.Id))
        {
            long cost = costs.GetValueOrDefault(asset), good = goods.GetValueOrDefault(asset);
            var keys = before.Keys.Concat(after.Keys).Where(x => x.Asset == asset).Distinct()
                .OrderBy(x => x.Location.Key, StringComparer.Ordinal).ThenBy(x => x.Location.Instance, StringComparer.Ordinal).ToArray();
            var changes = keys.Select(key => (Key: key, Before: before.GetValueOrDefault(key), After: after.GetValueOrDefault(key),
                Delta: checked((after.TryGetValue(key, out var a) ? a.Quantity : 0) -
                    (before.TryGetValue(key, out var b) ? b.Quantity : 0)))).ToArray();
            long negatives = 0, positives = 0;
            foreach (var change in changes)
            {
                if (change.Delta < 0) negatives = checked(negatives - change.Delta);
                if (change.Delta > 0) positives = checked(positives + change.Delta);
                if (change.Before is not null && change.After is not null &&
                    change.Before.Fingerprint != change.After.Fingerprint)
                    throw new InvalidOperationException("E01 purchase changed item metadata without a declared metadata leg.");
            }
            if (negatives > cost || positives > good || cost - negatives != good - positives)
                throw new InvalidOperationException($"Purchase asset delta disagrees with semantic cost/goods for {asset}.");
            long overlap = cost - negatives;
            if (overlap > 0)
            {
                foreach (var key in keys.Where(before.ContainsKey))
                {
                    if (overlap == 0) break;
                    long slice = Math.Min(overlap, before[key].Quantity);
                    string? start = Fingerprint(before[key]);
                    Add(key.Location, -slice, start, start);
                    Add(key.Location, slice, start, start);
                    overlap -= slice;
                }
                if (overlap != 0) throw new InvalidOperationException("Same-asset cost exceeds concrete opening holdings.");
            }
            foreach (var change in changes.Where(x => x.Delta != 0))
                Add(change.Key.Location, change.Delta, Fingerprint(change.Before), Fingerprint(change.After));
            void Add(EconomyLocation location, long delta, string? prior, string? next)
            {
                var kind = delta < 0 ? EconomyLegKind.Sink : EconomyLegKind.Source;
                var reason = delta < 0
                    ? commandKind switch
                    {
                        "gather-yield" => EconomyReason.LifeCost,
                        "world-revive" or "cd13e/tower-milestone" => EconomyReason.ItemUse,
                        "cd13e/quest-award" or "cd13e/achievement-award" or "cd13e/advguild-award" or "cd13e/monsterhunt-award"
                            or "cd13e/guild-award" or "cd13e/growthclass-award" or "cd13e/library-award" or "cd13e/firstheart-award"
                            or "cd13e/daily-stage" or
                            "cd13e/journey-victory" => EconomyReason.OwnedAwardCost,
                        "cd13e/daily-reset" => EconomyReason.DailyReset,
                        _ => EconomyReason.NpcShopPayment
                    }
                    : commandKind switch
                    {
                        "gather-yield" => EconomyReason.GatherYield,
                        "monster-kill" => EconomyReason.MonsterDrop,
                        "dungeon-reward" or "tower-reward" or "cd13e/tower-milestone" or
                            "cd13e/journey-victory" => EconomyReason.ActivityReward,
                        "cd13e/quest-award" => EconomyReason.QuestReward,
                        "cd13e/achievement-award" => EconomyReason.AchievementReward,
                        "cd13e/advguild-award" => EconomyReason.AdventureGroupReward,
                        "cd13e/monsterhunt-award" => EconomyReason.MonsterHuntReward,
                        "cd13e/guild-award" => EconomyReason.GuildReward,
                        "cd13e/growthclass-award" => EconomyReason.GrowthClassReward,
                        "cd13e/library-award" => EconomyReason.LibraryReward,
                        "cd13e/firstheart-award" => EconomyReason.FirstHeartReward,
                        "cd13e/daily-stage" => EconomyReason.DailyReward,
                        "cd13e/gm-grant" => EconomyReason.GmGrant,
                        "cd13e/grant" => EconomyReason.OwnedGrant,
                        _ => EconomyReason.NpcShopGoods
                    };
                result.Add(new EconomyLeg(0, operationId, result.Count, kind, reason, asset, location,
                    delta, BeforeFingerprint: prior, AfterFingerprint: next, SourceKey: sourceKey));
            }
            string? Fingerprint(EconomyHolding? holding) => asset.Kind == EconomyAssetKind.Item ? holding?.Fingerprint : null;
        }
        return result;
    }
}
