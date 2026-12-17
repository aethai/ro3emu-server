using Microsoft.Extensions.DependencyInjection;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class SkillCombatTests
{
    // One Firepower Loaded at a time, so Arm Cannon always has its enhanced form while the buff shows (Vulcan Arm's auto battle tree waits for it)
    [ClientDataTheory]
    [InlineData(1631241, 11631201, 11631401)] // Melody Cannon and Melody Vulcan: Flame Launcher refreshes the Melody one (was mode 5, no row)
    [InlineData(1631211, 11631401)] // Melody Vulcan alone: the plain one (was mode 2, 7 s of cooldown)
    public async Task FirepowerKeepsTheCannonEnhanced(int enhanced, params int[] forms)
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 6400, 16313, 1631301);
        foreach (int group in new[] { 16312, 16315 }) await Teach("alice", group);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        var buffs = _app.Services.GetRequiredService<BuffService>();
        await Loop.InvokeAsync(async () => { foreach (int form in forms) await buffs.AddUntilSpentAsync(a, form, a.Role!.Id); });
        bool Loaded() => Has(a, 1631701) || Has(a, MelodyFirepower);
        for (int i = 0; i < 15 && !Loaded(); i++) await CastAgainAsync(bot, a, 1631301, dummy); // "Every 15 casts"
        Assert.True(SpinWait.SpinUntil(() => Loaded() && EffectiveId(a, 1631201) == enhanced, Wait));
        a.GmCastSkill = 1631501;
        await CastAgainAsync(bot, a, 1631501, dummy); // Flame Launcher gives it again
        Assert.True(SpinWait.SpinUntil(() => a.SkillCast is not { Cancelled: false } cast || Loop.NowMs > cast.StartMs + cast.ChantMs + cast.ActionMs + 100, Wait));
        Assert.Equal(enhanced, EffectiveId(a, 1631201));
        Assert.False(Has(a, 1631701) && Has(a, MelodyFirepower));
    }
}
