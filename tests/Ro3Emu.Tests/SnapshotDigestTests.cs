using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Tests;

/// <summary>The snapshots that replaced whole copies on hot paths (S10 soak survivors): an item's persisted digest and
/// the owner's immutable revision cache.</summary>
public sealed class SnapshotDigestTests
{
    private static InvItem Gear() => new()
    {
        Guid = 42, Entry = 40001, Stack = 1, Pack = 1, Sort = 3,
        Attrs = new() { [1] = 10, [2] = 20 }, StringAttrs = new() { [5] = "x" },
        Enchantments = new() { [1] = new ItemEnchantment { Attr = new() { [7] = 3, [8] = 4 }, GetTime = 99 } },
    };

    [Fact]
    public void AnItemDigestIgnoresTheStackAndDictionaryOrderButNoPersistedField()
    {
        var a = Gear();
        var b = Gear();
        b.Stack = 5;
        b.Attrs = new() { [2] = 20, [1] = 10 };
        Assert.Equal(InvItem.PersistedFingerprint(a), InvItem.PersistedFingerprint(b));
        var none = Gear(); none.Attrs = null; var empty = Gear(); empty.Attrs = [];
        Assert.True(InvItem.SamePersistedValue(none, empty, ignoreStack: true)); // as the old guard: null equals empty
        Assert.Equal(InvItem.PersistedFingerprint(none), InvItem.PersistedFingerprint(empty));
        Action<InvItem>[] changes =
        [
            i => i.Sort = 4, i => i.Pack = 2, i => i.Grid = 1, i => i.IsLocked = true, i => i.BindType = 1, i => i.BindExpire = 1,
            i => i.Attrs![1] = 11, i => i.Attrs!.Remove(2), i => i.StringAttrs![5] = "y", i => i.Enchantments[1].GetTime = 100,
            i => i.Enchantments[1].Attr[7] = 4, i => i.Enchantments[1].Attr = new() { [7] = 4, [8] = 3 }, i => i.Enchantments.Clear(),
        ];
        foreach (var change in changes)
        {
            var c = Gear();
            change(c);
            Assert.False(InvItem.SamePersistedValue(a, c, ignoreStack: true));
            Assert.NotEqual(InvItem.PersistedFingerprint(a), InvItem.PersistedFingerprint(c));
        }
    }

    [Fact]
    public void RaisedRevisionsOnlyGrowAndLeaveTheHeldSnapshotAlone()
    {
        var owner = new RoleOwner(1, 1) { Revisions = new Dictionary<string, long> { ["inventory"] = 5, ["progress"] = 3 } };
        var held = owner.Revisions;
        owner.Revisions = owner.RaisedRevisions([("inventory", 4), ("progress", 7), ("library", 1)]);
        Assert.Equal(5, owner.Revisions["inventory"]);
        Assert.Equal(7, owner.Revisions["progress"]);
        Assert.Equal(1, owner.Revisions["library"]);
        Assert.Equal(3, held["progress"]);
        Assert.False(held.ContainsKey("library"));
    }
}
