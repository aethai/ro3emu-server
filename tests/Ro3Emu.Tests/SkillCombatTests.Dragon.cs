using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>The Rune Knight's Soul Echo resonance rows: Dragon's Descent, Half-Dragon Form, Sweep Attack, Return of the Demon
/// King, Beat Bounce and Double Volume.</summary>
public sealed partial class SkillCombatTests
{
    private const int DragonTransformation = 1133001, NoteMark = 1133901, UltimateSpearsMode = 1134503, DoubleVolumeBuff = 1134401;

    /// <summary>The previous cast played out and every cooldown is clear, so the next request is not refused as busy.</summary>
    private async Task CastAgainAsync(Ro3Emu.Bot.BotClient bot, GameSession a, int skill, MonsterUnit? target, int waitingGroup = 0,
        bool keepCooldowns = false)
    {
        Assert.True(SpinWait.SpinUntil(() => a.SkillCast is not { } c || Loop.NowMs >= c.StartMs + c.ChantMs + c.ActionMs, Wait));
        await Loop.InvokeAsync(() =>
        {
            if (!keepCooldowns) { a.Combat.SkillCds.Clear(); a.Combat.SkillModeCds.Clear(); }
            if (waitingGroup != 0) a.Combat.SkillCds[waitingGroup] = Loop.NowMs + 60_000; // a cooldown for the cast to reset
            return Task.CompletedTask;
        });
        if (target != null) await CastAtAsync(bot, skill, target);
        else await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = skill, Face = a.Face });
        Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
    }

    private bool Has(GameSession s, int buff) => s.Buffs.Any(b => b.ConfigId == buff && b.ExpireMs > Loop.NowMs);

    [ClientDataFact] // Dragon's Descent and Half-Dragon Form switch Rift Impact and Wind-Pressure Blade to their dragon forms
    public async Task RuneKnightResonanceSwitchesItsSkills()
    {
        await using var alice = await InWorld("Alice");
        var (_, a, _) = await ReadyAsync(alice, 1400, 11301, 1130101);
        await Teach("alice", 11303);
        await HoldResonanceAsync(a, GreenMark);
        Assert.Contains(EmblemService.DragonsDescent, a.ResonanceSkills);
        Assert.Equal(1130111, EffectiveId(a, 1130101)); // +50%, Stun 1.5 s
        Assert.Equal(1130311, EffectiveId(a, 1130301)); // Dragon Claw Slam, +40%
    }

    [ClientDataFact] // Sweep Attack enters Dragon Transformation; Return of the Demon King's Cleaving Slash then resets Rift Impact once
    public async Task DragonFormResetsRiftImpactOnce()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 1400, 11303, 1130301);
        await Teach("alice", 11302); await Teach("alice", 11301);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, BlueMark);
        Assert.Contains(EmblemService.DemonKing, a.ResonanceSkills);
        await CastAgainAsync(bot, a, 1130301, null);
        Assert.True(SpinWait.SpinUntil(() => Has(a, DragonTransformation), Wait));
        Assert.Equal(1130211, EffectiveId(a, 1130201)); // Dragon Tail Sweep
        bool Waiting() => a.Combat.SkillCds.TryGetValue(11301, out long end) && end > Loop.NowMs;
        await CastAgainAsync(bot, a, 1130201, dummy, waitingGroup: 11301); // sure procs: the first Cleaving Slash resets it
        Assert.True(SpinWait.SpinUntil(() => !Waiting() && Has(a, 1133401), Wait));
        await CastAgainAsync(bot, a, 1130201, dummy, waitingGroup: 11301); // once per form: the second does not
        await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 1130211);
        Assert.True(Waiting());
    }

    [ClientDataFact] // Return of the Demon King: floors show and carry over to the next Dragon Form; no roll while Rift Impact is ready
    public async Task DemonKingFloorsCarryOverAndWaitForRiftImpactCooldown()
    {
        const int Floors = 1133301;
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 1400, 11303, 1130301);
        await Teach("alice", 11302); await Teach("alice", 11301);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, BlueMark);
        int Piles() => a.Buffs.FirstOrDefault(b => b.ConfigId == Floors && b.ExpireMs > Loop.NowMs)?.PileCount ?? 0;
        await CastAgainAsync(bot, a, 1130301, null);
        Assert.True(SpinWait.SpinUntil(() => Has(a, DragonTransformation), Wait));
        await CastAgainAsync(bot, a, 1130201, dummy); // Rift Impact is ready: a floor, but the form keeps its reset
        Assert.True(SpinWait.SpinUntil(() => Piles() == 1, Wait));
        Assert.False(Has(a, 1133401));
        // A new Dragon Form keeps the floor.
        await Loop.InvokeAsync(async () =>
        {
            foreach (var form in a.Buffs.Where(b => b.ConfigId == DragonTransformation).ToArray()) await _app.Services.GetRequiredService<BuffService>().RemoveAsync(a, form);
        });
        await CastAgainAsync(bot, a, 1130301, null);
        Assert.True(SpinWait.SpinUntil(() => Has(a, DragonTransformation), Wait));
        Assert.Equal(1, Piles());
        await CastAgainAsync(bot, a, 1130201, dummy, waitingGroup: 11301); // sure procs: the reset spends the floors
        Assert.True(SpinWait.SpinUntil(() => Has(a, 1133401) && Piles() == 0, Wait));
    }

    [ClientDataFact] // Beat Bounce: Sonic Burst gives a Note Mark, Enhance hits stack it to five and the next Enhance is Ultimate
    public async Task NoteMarksTurnTheNextEnhanceUltimate()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 1400, 11316, 1131601);
        await Teach("alice", 11310);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, MarkOfStage2Rows);
        Assert.Contains(EmblemService.BeatBounce, a.ResonanceSkills);
        await CastAgainAsync(bot, a, 1131601, dummy);
        Assert.True(SpinWait.SpinUntil(() => Has(a, NoteMark) && Has(a, BuffService.FuriousStorm), Wait));
        for (int hit = 2; hit <= 5; hit++)
        {
            await CastAgainAsync(bot, a, 1131001, dummy);
            int level = hit;
            Assert.True(SpinWait.SpinUntil(() => Has(a, NoteMark + level - 1), Wait), "note " + level);
        }
        Assert.True(Has(a, UltimateSpearsMode));
        Assert.Equal(1131041, EffectiveId(a, 1131001)); // Ultimate Hundred Spear, +850%
        await CastAgainAsync(bot, a, 1131001, dummy);
        Assert.True(SpinWait.SpinUntil(() => !Has(a, UltimateSpearsMode) && !a.Buffs.Any(b => b.ConfigId / 100 == NoteMark / 100), Wait));
    }

    [ClientDataFact] // Double Volume: Furious Storm brings +110% on Hundred Spear, and it ends with the storm
    public async Task DoubleVolumeLastsAsLongAsFuriousStorm()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 1400, 11316, 1131601);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        Assert.Contains(EmblemService.DoubleVolume, a.ResonanceSkills);
        await CastAgainAsync(bot, a, 1131601, dummy);
        Assert.True(SpinWait.SpinUntil(() => Has(a, DoubleVolumeBuff), Wait));
        var buffs = _app.Services.GetRequiredService<BuffService>();
        await Loop.InvokeAsync(async () =>
        {
            foreach (var storm in a.Buffs.Where(b => b.ConfigId == BuffService.FuriousStorm).ToArray()) await buffs.RemoveAsync(a, storm);
        });
        Assert.False(Has(a, DoubleVolumeBuff));
    }
}
