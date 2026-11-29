using Microsoft.Extensions.DependencyInjection;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>The Royal Guard's Soul Echo resonance rows: Moonlit Echo, Radiant Bloom, Golden Moon Ring, Brilliant Nova,
/// Unyielding Will and Accented Assault.</summary>
public sealed partial class SkillCombatTests
{
    private const int OverBrand = 1160101, SwitchEnhanceBloodCross = 11163801, SwitchEarthDrive = 11164701, SwitchShieldPress = 11164301;

    private Task AddBuffAsync(GameSession s, int buff, int ms) =>
        Loop.InvokeAsync(() => _app.Services.GetRequiredService<BuffService>().AddAsync(s, buff, ms, s.Role!.Id));

    private Task RemoveBuffsAsync(GameSession s, int buff) => Loop.InvokeAsync(async () =>
    {
        var buffs = _app.Services.GetRequiredService<BuffService>();
        foreach (var b in s.Buffs.Where(b => b.ConfigId == buff).ToArray()) await buffs.RemoveAsync(s, b);
    });

    [ClientDataFact] // The standing forms: Crescent Moon, Twilight Light, Blood Cross, Fearless Charge and King's Grace
    public async Task RoyalGuardResonanceSwitchesItsSkills()
    {
        await using var alice = await InWorld("Alice");
        var (_, a, _) = await ReadyAsync(alice, 1410, 11628, 1162801);
        foreach (int group in new[] { 11607, 11604, 11624, 11612 }) await Teach("alice", group);
        await HoldResonanceAsync(a, GreenMark);
        Assert.Equal(1162811, EffectiveId(a, 1162801)); // Moonlit Echo: +10% a hit, Over Brand 6 s
        Assert.Equal(1160711, EffectiveId(a, 1160701)); // Radiant Bloom: +60%, Over Brand 4 s
        await HoldResonanceAsync(a, BlueMark);
        Assert.Equal(1160421, EffectiveId(a, 1160401)); // Golden Moon Ring: +4%
        Assert.Equal(1162411, EffectiveId(a, 1162401)); // Brilliant Nova's Fearless Charge
        await HoldResonanceAsync(a, MarkOfStage2Rows);
        Assert.Equal(1161211, EffectiveId(a, 1161201)); // Unyielding Will: 70% shared, the Max HP shield
    }

    [ClientDataFact] // Golden Moon Ring: under Over Brand, Blood Cross takes its slowing form, also after Over Brand is refreshed
    public async Task GoldenMoonRingEnhancesBloodCrossUnderOverBrand()
    {
        await using var alice = await InWorld("Alice");
        var (_, a, _) = await ReadyAsync(alice, 1410, 11604, 1160401);
        await HoldResonanceAsync(a, BlueMark);
        await AddBuffAsync(a, OverBrand, 5000);
        Assert.Equal(1160451, EffectiveId(a, 1160401));
        await AddBuffAsync(a, OverBrand, 5000); // a refresh puts Over Brand last again
        Assert.Equal(1160451, EffectiveId(a, 1160401));
        await RemoveBuffsAsync(a, OverBrand);
        Assert.Equal(1160421, EffectiveId(a, 1160401));
        Assert.DoesNotContain(a.Buffs, b => b.ConfigId == SwitchEnhanceBloodCross);
    }

    [ClientDataFact] // Brilliant Nova: Fearless Charge under Over Brand opens Earthshaker, which is spent by its cast
    public async Task BrilliantNovaOpensEarthshaker()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 1410, 11624, 1162401);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, BlueMark);
        await CastAgainAsync(bot, a, 1162401, dummy);
        Assert.False(SpinWait.SpinUntil(() => Has(a, SwitchEarthDrive), TimeSpan.FromMilliseconds(500))); // not without Over Brand
        await AddBuffAsync(a, OverBrand, 20_000);
        await CastAgainAsync(bot, a, 1162401, dummy);
        Assert.True(SpinWait.SpinUntil(() => Has(a, SwitchEarthDrive), Wait));
        Assert.Equal(1162421, EffectiveId(a, 1162401)); // Earthshaker
        await CastAgainAsync(bot, a, 1162401, dummy, keepCooldowns: true); // Fearless Charge's cooldown does not hold it back
        Assert.True(SpinWait.SpinUntil(() => !Has(a, SwitchEarthDrive), Wait));
    }

    [ClientDataFact] // Accented Assault: a full Shield Stance makes the next Shield Press the enhanced one
    public async Task FullShieldStanceEnhancesShieldPress()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 1410, 11608, 1160801);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        var buffs = _app.Services.GetRequiredService<BuffService>();
        await Loop.InvokeAsync(async () => { for (int i = 0; i < 20; i++) await buffs.AddShieldStanceAsync(a); });
        Assert.True(Has(a, SwitchShieldPress));
        Assert.Equal(1160811, EffectiveId(a, 1160801)); // Enhanced Shield Press
        await CastAgainAsync(bot, a, 1160801, dummy);
        Assert.True(SpinWait.SpinUntil(() => !Has(a, SwitchShieldPress), Wait));
    }
}
