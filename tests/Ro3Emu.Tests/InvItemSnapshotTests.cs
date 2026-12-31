using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;

namespace Ro3Emu.Tests;

public sealed class InvItemSnapshotTests
{
    [Fact]
    public void EmptyAndUninitializedEnchantmentsHaveTheSamePersistedValue()
    {
        var plain = new InvItem { Guid = 1, Stack = 4 };
        var copy = plain.Clone();
        copy.Enchantments.Add(7, new ItemEnchantment { GetTime = 12 });
        Assert.False(InvItem.SamePersistedValue(plain, copy));
        Assert.False(InvItem.SamePersistedValue(copy, plain));
        Assert.NotNull(ItemValue.Capture(copy).Enchantments);
        copy.Enchantments.Clear();
        Assert.True(InvItem.SamePersistedValue(plain, copy));
        Assert.Equal(InvItem.PersistedFingerprint(plain), InvItem.PersistedFingerprint(copy));
        Assert.Null(ItemValue.Capture(plain).Enchantments);
        Assert.Null(ItemValue.Capture(copy).Enchantments);
        Assert.NotSame(plain.Enchantments, copy.Enchantments);
    }

    [Fact]
    public void SnapshotOwnsItsRollsAndCopyFromStillSharesTheCommittedDictionary()
    {
        var item = new InvItem { Guid = 1 };
        item.Enchantments[7] = new ItemEnchantment { GetTime = 12, Attr = { [8] = 9 } };
        var snapshot = item.Clone();
        Assert.True(InvItem.SamePersistedValue(item, snapshot));
        Assert.Equal(ItemValue.Capture(item), ItemValue.Capture(snapshot));
        item.Enchantments[7].Attr[8] = 10;
        Assert.Equal(9, snapshot.Enchantments[7].Attr[8]);
        Assert.False(InvItem.SamePersistedValue(item, snapshot));
        var target = new InvItem { Guid = 2 };
        target.CopyFrom(item);
        Assert.Same(item.Enchantments, target.Enchantments);
        target.CopyFrom(new InvItem());
        Assert.Empty(target.Enchantments);
    }
}
