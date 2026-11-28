using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>A player's own 31048 waits from the start of a scene load until its EntitySelf: the client has no unit for it
/// before then (GameSession.HoldsOwn).</summary>
public sealed class OwnAttributeHoldTests
{
    [Fact]
    public void OwnAttributeChangesWaitForTheNewEntitySelf()
    {
        var s = new GameSession(null!, null!);
        Assert.False(s.HoldsOwn(CharacterService.AoiAttrChange));
        s.SceneLoading = true;
        Assert.True(s.HoldsOwn(CharacterService.AoiAttrChange));
        Assert.False(s.HoldsOwn(BuffService.BuffUpdate)); // other messages are not held
        s.SceneLoading = false; // the client's 30005: still no unit until EntitySelf
        Assert.True(s.HoldsOwn(CharacterService.AoiAttrChange));
        s.WorldState.SelfPending = false; // SceneService sent EntitySelf
        Assert.False(s.HoldsOwn(CharacterService.AoiAttrChange));
    }
}
