using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Tests;

/// <summary>
/// #956, #962: a kill by a role with a full bag weighed the whole bag twice in the writer's admission (every unchanged row
/// was captured before and after), so a burst of such kills filled the 4 MB queue and the next kills were refused.
/// </summary>
public sealed class ItemDeltaWeightTests
{
    private static List<InvItem> Bag(int rows) => [.. Enumerable.Range(1, rows).Select(i => new InvItem
    {
        Guid = i, Entry = 100000 + i, Stack = 1, Pack = 1, Sort = i,
        Attrs = new() { [1] = i, [2] = 3 }, StringAttrs = new() { [7] = "maker" + i },
    })];

    [Fact]
    public void AKillByAFullBagWeighsTheRowsItChangedNotTheBag()
    {
        var before = Bag(1500);
        var after = before.Select(i => i.Clone()).ToList();
        after[10].Stack = 5;
        after.Add(new InvItem { Entry = 900001, Stack = 1, Pack = 1, Sort = 1501 });
        var plan = new ItemDeltaWritePlan(42, before, after);
        Assert.Equal(1501, plan.ExpectedReceiptCount);
        Assert.True(plan.Bytes < 1500 * 8 + 4096, $"weighed {plan.Bytes} bytes");
        Assert.True(new ItemDeltaWritePlan(42, before, before).Bytes < 1500 * 8 + 1024);
    }
}
