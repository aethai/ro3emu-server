using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>King's Grace: its allies' damage reaches the Royal Guard, who heals a share of what it takes; Unyielding Will's
/// form shares more and heals again when it ends.</summary>
public sealed partial class SkillCombatTests
{
    private const int KingsGraceShare = 1161501, KingsGraceShareResonance = 11161501;

    private async Task<(GameSession Guard, GameSession Ally)> GraceAsync(Ro3Emu.Bot.BotClient alice, long? mark, int share)
    {
        await Gm("alice", "!lvl 99"); await Gm("alice", "!job 1410"); await Teach("alice", 11612); await Gm("bob", "!lvl 60 40");
        var (a, b) = (Session("alice"), Session("bob"));
        if (mark is { } held) await HoldResonanceAsync(a, held);
        await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1161201, Face = a.Face });
        Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        Assert.True(SpinWait.SpinUntil(() => Has(b, share), Wait)); // the orbit reached the ally
        Assert.DoesNotContain(b.Buffs, x => x.ConfigId / 100 is 11614 or 111614); // the orbit itself is the guard's only
        return (a, b);
    }

    private async Task<(long Guard, long Ally)> HitAllyAsync(GameSession a, GameSession b, long damage)
    {
        var character = _app.Services.GetRequiredService<CharacterService>();
        long Guard() => character.Stats(a)[AttributeId.Hp] + a.Buffs.Sum(x => x.ShieldRemaining); // a shield takes it first
        long guard = 0, ally = 0;
        await Loop.InvokeAsync(async () =>
        {
            (guard, ally) = (Guard(), character.Stats(b)[AttributeId.Hp]);
            await _app.Services.GetRequiredService<CombatService>().EnvironmentDamageAsync(b, damage);
        });
        // The guard's share and its heal land as their own work.
        Assert.True(SpinWait.SpinUntil(() => Guard() != guard, Wait));
        await Loop.InvokeAsync(() => Task.CompletedTask);
        return (guard - Guard(), ally - character.Stats(b)[AttributeId.Hp]);
    }

    [ClientDataFact] // "redirecting 50% of the DMG taken by ... allies ... to you"; "taking DMG restores HP equal to 20% of the DMG taken"
    public async Task KingsGraceTakesItsAlliesShare()
    {
        await using var alice = await InWorld("Alice"); await using var bob = await InWorld("Bob");
        var (a, b) = await GraceAsync(alice, null, KingsGraceShare);
        var character = _app.Services.GetRequiredService<CharacterService>();
        long before = character.Stats(a)[AttributeId.Hp];
        var (_, ally) = await HitAllyAsync(a, b, 1000);
        Assert.Equal(500, ally);
        // The 500 it took, then its heal as its own work.
        Assert.True(SpinWait.SpinUntil(() => before - character.Stats(a)[AttributeId.Hp] is > 0 and < 500, Wait));
    }

    [ClientDataFact] // Unyielding Will: 70% reaches the guard, and when King's Grace ends it heals 5% of what it took
    public async Task UnyieldingWillSharesMoreAndHealsAtTheEnd()
    {
        await using var alice = await InWorld("Alice"); await using var bob = await InWorld("Bob");
        var (a, b) = await GraceAsync(alice, MarkOfStage2Rows, KingsGraceShareResonance);
        var character = _app.Services.GetRequiredService<CharacterService>();
        await Loop.InvokeAsync(() => character.SetHpSpAsync(a, character.Stats(a)[AttributeId.MaxHp] / 2, null)); // room for the heal
        var (_, ally) = await HitAllyAsync(a, b, 1000);
        Assert.Equal(300, ally);
        long before = character.Stats(a)[AttributeId.Hp];
        Assert.True(SpinWait.SpinUntil(() => character.Stats(a)[AttributeId.Hp] > before, TimeSpan.FromSeconds(10))); // after 5.2 s
    }
    [ClientDataFact] // "you and the selected allies gain Debuff Immunity" (inferred: while the orbit and the share last)
    public async Task KingsGraceKeepsDebuffsOff()
    {
        await using var alice = await InWorld("Alice"); await using var bob = await InWorld("Bob");
        var (a, b) = await GraceAsync(alice, null, KingsGraceShare);
        var buffs = _app.Services.GetRequiredService<BuffService>();
        await Loop.InvokeAsync(async () =>
        {
            foreach (var s in new[] { a, b }) await buffs.AddAsync(s, 902601, 5000, 1); // a Slow
            Assert.DoesNotContain(a.Buffs, x => x.ConfigId == 902601);
            Assert.DoesNotContain(b.Buffs, x => x.ConfigId == 902601);
        });
        Assert.True(buffs.ResistsDisplacement(a) && buffs.ResistsDisplacement(b)); // no knockback either
    }
}
