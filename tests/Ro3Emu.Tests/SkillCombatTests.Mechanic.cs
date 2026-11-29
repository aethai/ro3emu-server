using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>The Mechanic's Soul Echo resonance rows: Melody Impact, Melody Vortex, Melody Hurricane, Melody Tidal Wave, Melody
/// Bombardment and Melody Burst.</summary>
public sealed partial class SkillCombatTests
{
    private const int BladeMarkListener = 11630401, BladeMarkAtk = 11630501, BladeMarkSpeed = 11630601, MelodyFirepower = 1631501;

    [ClientDataFact] // The standing forms: High-Energy Impact, Axe Tornado and Vulcan Arm
    public async Task MechanicResonanceSwitchesItsSkills()
    {
        await using var alice = await InWorld("Alice");
        var (_, a, _) = await ReadyAsync(alice, 6400, 16307, 1630701);
        foreach (int group in new[] { 16304, 16313 }) await Teach("alice", group);
        await HoldResonanceAsync(a, GreenMark);
        Assert.Equal(1630741, EffectiveId(a, 1630701)); // Melody Impact and Melody Vortex: AxeLeapAttackS1BD2
        await HoldResonanceAsync(a, BlueMark);
        Assert.Equal(1630441, EffectiveId(a, 1630401)); // Melody Hurricane and Melody Tidal Wave: AxeTornadoS1BD2
        await HoldResonanceAsync(a, MarkOfStage2Rows);
        Assert.Equal(1631311, EffectiveId(a, 1631301)); // Melody Bombardment: Vulcan Arm one up
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        Assert.Equal(1631331, EffectiveId(a, 1631301)); // Melody Burst: VulcanArmS1BD3
    }

    [ClientDataFact] // Melody Impact: the Melody High-Energy Impact flies and lands, and the next enhanced Axe Tornado gives Blade Marks
    public async Task MelodyImpactLandsAndMarksTheNextTornado()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 6400, 16307, 1630701);
        await Teach("alice", 16304);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, GreenMark);
        await CastAgainAsync(bot, a, 1630701, dummy); // the take-off (GmCastSkill: no Mado Gear needed here); it lands by itself
        Assert.True(SpinWait.SpinUntil(() => Has(a, BladeMarkListener), TimeSpan.FromSeconds(10)));
        await CastAgainAsync(bot, a, 1630401, dummy); // Axe Tornado, enhanced by the landing
        Assert.True(SpinWait.SpinUntil(() => Has(a, BladeMarkAtk) && Has(a, BladeMarkSpeed) && !Has(a, BladeMarkListener), Wait));
    }

    [ClientDataFact] // Melody Burst: Melody Cannon - Enhance gets +50% Crit Chance while the Firepower Loaded Melody Vulcan gave lasts
    public async Task MelodyBurstCritsTheEnhancedCannon()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 6400, 16313, 1631301);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        var combat = _app.Services.GetRequiredService<CombatService>();
        var cannon = _app.Services.GetRequiredService<GameData>().Row("SkillConfig", 1631241)!.Value; // ArmCannonProS1BD2
        await AddBuffAsync(a, MelodyFirepower, 10_000); // as Flame Launcher would give it
        Assert.Equal(0, combat.ResonanceCritChance!(a, cannon));
        await RemoveBuffsAsync(a, MelodyFirepower);
        for (int i = 0; i < 15 && !Has(a, MelodyFirepower); i++) await CastAgainAsync(bot, a, 1631301, dummy); // "Every 15 casts"
        Assert.True(SpinWait.SpinUntil(() => Has(a, MelodyFirepower), Wait));
        Assert.True(SpinWait.SpinUntil(() => combat.ResonanceCritChance!(a, cannon) == 0.5, Wait));
    }
}
