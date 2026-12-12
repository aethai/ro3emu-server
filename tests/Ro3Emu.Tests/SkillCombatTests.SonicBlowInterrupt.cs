using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class SkillCombatTests
{
    private async Task<long> SonicProbeAsync(SkillInterruptReq? interrupt)
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 5200, 15102, 1510201);
        await CastAtAsync(bot, 1510201, dummy);
        var accepted = await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser);
        Assert.Equal(0, accepted.Result);
        if (interrupt != null)
        {
            await bot.SendGameAsync(CombatService.SkillInterrupt, interrupt);
            await Next(bot, CombatService.SkillInterrupt, SkillInterruptResp.Parser);
        }
        // The hit at 0.333 s; a cut cast never sends it, and the wait times out.
        var hit = await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser,
            h => h.SessionId == accepted.SessionId && h.Dsts.Any(d => d.DstID == dummy.Uid));
        return hit.Dsts.Where(d => d.DstID == dummy.Uid).Sum(d => (long)d.Damage);
    }

    [ClientDataFact]
    public async Task SonicBlowLandsWithoutInterrupt() => Assert.True(await SonicProbeAsync(null) > 0);

    [ClientDataFact] // CheckClearCacheSkill: a move while the press waits on its reply
    public async Task SonicBlowLandsWhenTheStopDropsTheWaitingPress() => Assert.True(await SonicProbeAsync(new SkillInterruptReq { InterruptSkillId = 0 }) > 0, "cut by 31124(0)");

    [ClientDataFact] // CancelInputSkill: the key let go before the reply
    public async Task SonicBlowLandsWhenTheKeyIsLetGoBeforeTheReply() => Assert.True(await SonicProbeAsync(new SkillInterruptReq { InterruptSkillId = 1510201 }) > 0, "cut by 31124(own id)");
}
