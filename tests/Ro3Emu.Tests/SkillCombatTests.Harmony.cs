using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>The Arch Bishop's Soul Echo resonance rows: Battle Chant Harmony (marks 1001/1002) and the stage-3 Songs of
/// Suffering (marks 1003/1004).</summary>
public sealed partial class SkillCombatTests
{
    private const long GreenMark = 1001, BlueMark = 1002;

    private async Task<(Ro3Emu.Bot.BotClient Bot, GameSession Caster, GameSession Ally)> HealerAsync(Ro3Emu.Bot.BotClient alice,
        Ro3Emu.Bot.BotClient bob, long mark)
    {
        await Gm("alice", "!lvl 99"); await Gm("alice", "!job 4400"); await Teach("alice", 14301); await Gm("bob", "!lvl 60 40");
        _app.Services.GetRequiredService<CombatService>().Rolls = new SureProcs();
        var a = Session("alice");
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, mark);
        return (alice, a, Session("bob"));
    }

    private async Task<CastSkillRsp> HealAsync(Ro3Emu.Bot.BotClient alice, GameSession ally, int skill = 1430101)
    {
        var a = Session("alice");
        Assert.True(SpinWait.SpinUntil(() => a.SkillCast is not { } c || Loop.NowMs >= c.StartMs + c.ChantMs + c.ActionMs, Wait)); // the last one played out
        await Loop.InvokeAsync(() => { a.Combat.SkillCds.Clear(); a.Combat.SkillModeCds.Clear(); return Task.CompletedTask; });
        await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = skill, TargetId = ally.Role!.Id });
        var accepted = await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser);
        Assert.Equal(0, accepted.Result);
        return accepted;
    }

    [ClientDataFact] // Psalm, Chorus and Sacred Music Incarnate switch Highness Heal, Radiant Holy Light and Holy Spirit Surge
    public async Task ArchBishopResonanceSwitchesItsSkills()
    {
        await using var alice = await InWorld("Alice");
        var (_, a, _) = await ReadyAsync(alice, 4400, 14301, 1430101);
        await Teach("alice", 14303); await Teach("alice", 14312);
        await HoldResonanceAsync(a, BlueMark);
        Assert.Contains(EmblemService.Psalm, a.ResonanceSkills);
        Assert.Contains(EmblemService.Chorus, a.ResonanceSkills);
        Assert.Equal(1430111, EffectiveId(a, 1430101)); // S1_Poem, show 114307
        Assert.Equal(1430311, EffectiveId(a, 1430301)); // Choral, show 114309
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        Assert.Contains(EmblemService.SacredMusicIncarnate, a.ResonanceSkills);
        Assert.Equal(1431211, EffectiveId(a, 1431201)); // Godheadstatus, show 114315
        Assert.Equal(1430101, EffectiveId(a, 1430101));
    }

    [ClientDataFact] // Consonance: a Highness Heal that heals an ally casts Sound Stream (Melodic Flow) on the allies around
    public async Task HighnessHealCastsSoundStream()
    {
        await using var alice = await InWorld("Alice"); await using var bob = await InWorld("Bob");
        var (bot, _, ally) = await HealerAsync(alice, bob, GreenMark);
        await HealAsync(bot, ally);
        Assert.NotNull(await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser,
            h => h.SkillId == 11430301 && h.Dsts.Any(d => d.DamageType == DamageType.Heal)));
    }

    [ClientDataFact] // Rhythm: each Highness Heal hit adds a Rhythm; five cast Resonance and clear them
    public async Task FiveRhythmsCastResonance()
    {
        await using var alice = await InWorld("Alice"); await using var bob = await InWorld("Bob");
        var (bot, a, ally) = await HealerAsync(alice, bob, GreenMark);
        for (int cast = 0; cast < 3; cast++) // two hits a cast: the caster and the ally
        {
            var accepted = await HealAsync(bot, ally);
            await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SessionId == accepted.SessionId);
        }
        Assert.NotNull(await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 11430501));
        Assert.True(SpinWait.SpinUntil(() => !a.Buffs.Any(b => b.ConfigId == 11430501 && b.ExpireMs > Loop.NowMs && b.PileCount >= 5), Wait));
    }

    [ClientDataFact] // Psalm: one cast shields both, and the next shield waits for its cooldown, at any level (11430703 at 3)
    public async Task PsalmShieldWaitsForItsCooldown()
    {
        await using var alice = await InWorld("Alice"); await using var bob = await InWorld("Bob");
        var (bot, a, ally) = await HealerAsync(alice, bob, BlueMark);
        await Loop.InvokeAsync(() => { a.Progress!.Skills[14301] = 3; return Task.CompletedTask; });
        bool Shielded(GameSession s) => s.Buffs.Any(b => b.ConfigId == ResonancePassives.PsalmShield + 2 && b.ExpireMs > Loop.NowMs);
        var first = await HealAsync(bot, ally, 1430103);
        await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SessionId == first.SessionId);
        Assert.True(SpinWait.SpinUntil(() => Shielded(a) && Shielded(ally), Wait));
        var buffs = _app.Services.GetRequiredService<BuffService>();
        await Loop.InvokeAsync(async () =>
        {
            foreach (var s in new[] { a, ally })
                foreach (var shield in s.Buffs.Where(b => b.ConfigId / 100 == ResonancePassives.PsalmShieldGroup).ToArray())
                    await buffs.RemoveAsync(s, shield);
        });
        var second = await HealAsync(bot, ally, 1430103);
        await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SessionId == second.SessionId);
        Assert.False(Shielded(a) || Shielded(ally));
    }

    [ClientDataFact] // Murmur: Judex adds a Low Hum; at twenty they clear and Organum strikes the Judex target
    public async Task TwentyLowHumsTriggerOrganum()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 4400, 14309, 1430901);
        await HoldResonanceAsync(a, MarkOfStage2Rows);
        Assert.Contains(EmblemService.Murmur, a.ResonanceSkills);
        var buffs = _app.Services.GetRequiredService<BuffService>();
        await Loop.InvokeAsync(async () => { for (int i = 0; i < 19; i++) await buffs.AddAsync(a, 11431301, 60_000, a.Role!.Id); });
        await CastAtAsync(bot, 1430901, dummy);
        Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        Assert.NotNull(await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 11431301)); // Low Hum
        Assert.NotNull(await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 11431101)); // Organum
        Assert.DoesNotContain(a.Buffs, b => b.ConfigId == 11431301 && b.ExpireMs > Loop.NowMs);
    }

    [ClientDataFact] // Sacred Music Incarnate: the true form fills Voice Part to its most
    public async Task TrueFormFillsVoicePart()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, _) = await ReadyAsync(alice, 4400, 14312, 1431201);
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1431201, Face = a.Face });
        Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        Assert.True(SpinWait.SpinUntil(() => a.Buffs.Where(b => b.ConfigId == 11431701 && b.ExpireMs > Loop.NowMs).Sum(b => b.PileCount) == 3, Wait));
        Assert.Contains(a.Buffs, b => b.ConfigId == 11431501); // Sacred Music True Form
    }
}
