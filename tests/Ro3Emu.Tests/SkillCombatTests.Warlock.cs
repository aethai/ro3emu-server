using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>The Warlock's Soul Echo resonance rows: Voice of the Soul, Resonance Focus, Neon Spotlight, Finale Impact, Prismatic
/// Meteor and Disco Accent.</summary>
public sealed partial class SkillCombatTests
{
    private const int IntenseTelekinesis = 1236201, ElementalAttunementBuff = 1234001;

    /// <summary>Another stationary dummy next to the caster.</summary>
    private async Task<MonsterUnit> DummyAtAsync(GameSession a, float dx)
    {
        var dummy = await Target("alice", stationary: true, npcId: 5000002);
        await Loop.InvokeAsync(() =>
        {
            dummy.StaysOutOfBattle = true; dummy.Hp = 1000000;
            dummy.X = a.Position.X + dx; dummy.Y = a.Position.Y; dummy.Z = a.Position.Z;
            return Task.CompletedTask;
        });
        return dummy;
    }

    [ClientDataFact] // The standing forms: Soul Expansion, White Imprison, Gravitational Impact, Psychokinetic Astral Body and Comet
    public async Task WarlockResonanceSwitchesItsSkills()
    {
        await using var alice = await InWorld("Alice");
        var (_, a, _) = await ReadyAsync(alice, 2400, 12302, 1230201);
        foreach (int group in new[] { 12303, 12342, 12343, 12315 }) await Teach("alice", group);
        await HoldResonanceAsync(a, GreenMark);
        Assert.Equal(1230211, EffectiveId(a, 1230201)); // Voice of the Soul: +5% a note
        Assert.Equal(1230311, EffectiveId(a, 1230301)); // Resonance Focus: Immobilize 3 s and its mark
        await HoldResonanceAsync(a, BlueMark);
        Assert.Equal(1234211, EffectiveId(a, 1234201)); // Finale Impact: +60% / +120%, the slow
        Assert.Equal(1234511, EffectiveId(a, 1234501)); // Neon Spotlight: the body hits around its target
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        Assert.Equal(1231511, EffectiveId(a, 1231501)); // Disco Accent: +200%
    }

    [ClientDataFact] // Voice of the Soul: during Intense Telekinesis each note ricochets to the targets around
    public async Task SoulNotesRicochetDuringIntenseTelekinesis()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 2400, 12302, 1230201);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, GreenMark);
        var others = new[] { await DummyAtAsync(a, 3), await DummyAtAsync(a, 5) };
        await AddBuffAsync(a, IntenseTelekinesis, 15_000);
        await CastAgainAsync(bot, a, 1230201, dummy);
        Assert.True(SpinWait.SpinUntil(() => others.All(m => m.Hp < 1000000), Wait)); // both bounced to
    }

    [ClientDataFact] // Resonance Focus: Soul Expansion on the imprisoned target bursts around it
    public async Task SoulExpansionBurstsOnTheImprisonedTarget()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 2400, 12302, 1230201);
        await Teach("alice", 12303);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, GreenMark);
        await CastAgainAsync(bot, a, 1230301, dummy); // White Imprison, its Resonance Focus form
        var buffs = _app.Services.GetRequiredService<BuffService>();
        Assert.True(SpinWait.SpinUntil(() => buffs.UnitBuffRemainingMs(dummy, 1235501, a.Role!.Id) > 0, Wait));
        await CastAgainAsync(bot, a, 1230201, dummy);
        Assert.NotNull(await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 1235201));
    }

    [ClientDataFact] // Prismatic Meteor: an attuned Comet adds four elemental meteors and spends the stack
    public async Task AttunedCometAddsFourMeteors()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 2400, 12315, 1231501);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, MarkOfStage2Rows);
        Assert.Contains(EmblemService.PrismaticMeteor, a.ResonanceSkills);
        await AddBuffAsync(a, ElementalAttunementBuff, 30_000);
        await CastAgainAsync(bot, a, 1231501, dummy);
        for (int i = 0; i < 4; i++) Assert.NotNull(await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 1233401));
        Assert.True(SpinWait.SpinUntil(() => !Has(a, ElementalAttunementBuff), Wait));
    }
}
