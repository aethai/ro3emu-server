using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class SkillCombatTests
{
    private async Task<long> SonicProbeAsync(SkillInterruptReq? interrupt)
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 5200, 15102, 1510201);
        long before = dummy.Hp;
        await CastAtAsync(bot, 1510201, dummy);
        Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        if (interrupt != null)
        {
            await bot.SendGameAsync(CombatService.SkillInterrupt, interrupt);
            await Next(bot, CombatService.SkillInterrupt, SkillInterruptResp.Parser);
        }
        await Task.Delay(1500);
        return before - dummy.Hp;
    }

    [ClientDataFact]
    public async Task SonicBlowLandsWithoutInterrupt() => Assert.True(await SonicProbeAsync(null) > 0);

    [ClientDataFact] // CheckClearCacheSkill: a move while the press waits on its reply
    public async Task SonicBlowLandsWhenTheStopDropsTheWaitingPress() => Assert.True(await SonicProbeAsync(new SkillInterruptReq { InterruptSkillId = 0 }) > 0, "cut by 31124(0)");

    [ClientDataFact] // CancelInputSkill: the key let go before the reply
    public async Task SonicBlowLandsWhenTheKeyIsLetGoBeforeTheReply() => Assert.True(await SonicProbeAsync(new SkillInterruptReq { InterruptSkillId = 1510201 }) > 0, "cut by 31124(own id)");
}
