using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class CardRulesTests
{
    // CardConfig 381 (1430600, Vitata) uses SpecialEffectConfig 11000000: Skill(3), Heal row 2004401.
    private const int Vitata = 1430600, VitataHeal = 20044, CardSkillSlot = 4, AccessoryGrid = 6;

    [ClientDataFact]
    public async Task VitataHealStaysInBothSlotsThroughRelogAndAccessorySwap()
    {
        await using (var alice = await InWorld("Alice"))
        {
            await Gm("alice", "!lvl 80");
            await Gm("alice", $"!item {Vitata} 1");
            var session = Session("Alice");
            await WearRing(alice, session);
            Assert.Equal(0, await Insert(alice, AccessoryGrid, 1, session.Items.Single(item => item.Entry == Vitata).Guid));
            await ExpectVitataGrant(alice);
            foreach (bool manual in new[] { true, false })
            {
                await alice.SendGameAsync(SkillService.SkillLoad, new SkillLoadReq
                {
                    OpType = SkillLoadOperation.SkillLoadOpLoad, IsManual = manual, SocketNum = CardSkillSlot,
                    Info = new SkillData { SkillId = VitataHeal, SkillLevel = 1 },
                });
                Assert.Equal(0, (await Next(alice, SkillService.SkillLoad, SkillLoadResp.Parser)).Result);
            }
            await AssertVitataSlotsAsync(session, granted: true);
        }

        await using var again = await InWorld("Alice", create: false);
        await ExpectVitataGrant(again);
        var player = Session("Alice");
        await AssertVitataSlotsAsync(player, granted: true);
        long accessory = await OnLoop(() => player.Items.Single(item => item.Entry == Ring && item.Grid == AccessoryGrid).Guid);
        await ChangeVitataAccessoryAsync(again, accessory, equip: false);
        await Eventually(() => player.Progress?.GrantedSkills.ContainsKey(VitataHeal) == false, "Vitata Heal revoked");
        await AssertVitataSlotsAsync(player, granted: false);
        await ChangeVitataAccessoryAsync(again, accessory, equip: true);
        await Eventually(() => player.Progress?.GrantedSkills.ContainsKey(VitataHeal) == true, "Vitata Heal restored");
        await ExpectVitataGrant(again);
        await AssertVitataSlotsAsync(player, granted: true);
    }

    private static Task<DBSkillDataIncrement> ExpectVitataGrant(BotClient bot) =>
        Next(bot, SkillService.SkillDataSync, DBSkillDataIncrement.Parser,
            data => data.SkillAssignPlans?.All?.Value.Any(plan => plan.SkillAssigns.ContainsKey(VitataHeal)) == true
                 || data.SkillAssignPlans?.Inc?.Value.Any(plan => plan.SkillAssigns.ContainsKey(VitataHeal)) == true);

    private async Task AssertVitataSlotsAsync(GameSession session, bool granted)
    {
        var data = await OnLoop(() => Service<SkillService>().Shown(session));
        var plan = data.SkillAssignPlans[data.CurrentPlanIndex];
        Assert.Equal(granted ? VitataHeal : 0, plan.ManualLoadSkill.ElementAtOrDefault(CardSkillSlot)?.SkillId ?? 0);
        Assert.Equal(granted ? VitataHeal : 0, plan.AutoLoadSkill.ElementAtOrDefault(CardSkillSlot)?.SkillId ?? 0);
    }

    private static async Task ChangeVitataAccessoryAsync(BotClient bot, long guid, bool equip)
    {
        await bot.SendGameAsync(CharacterService.EquipItemOpr, new EquipItemOprReq
        {
            Opr = equip ? 0 : (EquipItemOprType)1, Pos = (EquipGridType)AccessoryGrid, ItemGUID = guid,
        });
        Assert.Equal(0, (await Next(bot, CharacterService.EquipItemOpr, EquipItemOprResp.Parser)).Result);
    }
}
