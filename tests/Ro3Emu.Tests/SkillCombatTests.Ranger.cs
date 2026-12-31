using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>The Ranger's Soul Echo resonance rows: Rhythmic Arrow, Infinite Rhapsody, Gale Beat, Celestial Symphony, Wolf Pack
/// Disco and Dance Move: Wolf Pack.</summary>
public sealed partial class SkillCombatTests
{
    private const int BattleWolf = 1500400, UnlimitedShooting = 1330201, GaleBeatCount = 11330401, RhythmicPackKing = 11332501, DanceMoveReady = 11332801;

    [ClientDataFact] // The standing forms: Focused Arrow Strike, Unlimited Shooting, Myriad Stars and King of the Pack
    public async Task RangerResonanceSwitchesItsSkills()
    {
        await using var alice = await InWorld("Alice");
        var (_, a, _) = await ReadyAsync(alice, 3400, 13305, 1330501);
        foreach (int group in new[] { 13307, 13320, 13322 }) await Teach("alice", group);
        await HoldResonanceAsync(a, GreenMark);
        Assert.Equal(1330521, EffectiveId(a, 1330501)); // Rhythmic Arrow: BD1, +3%
        Assert.Equal(1330721, EffectiveId(a, 1330701)); // with Infinite Rhapsody: Unlimited Shooting mode 2
        await HoldResonanceAsync(a, BlueMark);
        Assert.Equal(1332011, EffectiveId(a, 1332001)); // Celestial Symphony: longer, the end hit
        await HoldResonanceAsync(a, MarkOfStage2Rows);
        Assert.Equal(11332211, EffectiveId(a, 1332201)); // Wolf Pack Disco: Rhythmic King of the Pack
    }

    [ClientDataFact] // Infinite Rhapsody: under Unlimited Shooting, Focused Arrow Strike also strikes the area beside its line
    public async Task RhapsodyStrikesTheAreaUnderUnlimitedShooting()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 3400, 13305, 1330501);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, GreenMark);
        var beside = await DummyAtAsync(a, 5);
        await Loop.InvokeAsync(() => { beside.Z = a.Position.Z + 2.5f; return Task.CompletedTask; }); // in the 6 m area, off the 1.5 m line
        await CastAgainAsync(bot, a, 1330501, dummy);
        await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.Dsts.Any(d => d.DstID == dummy.Uid));
        Assert.Equal(1000000, beside.Hp); // not without Unlimited Shooting
        await AddBuffAsync(a, UnlimitedShooting, 10_000);
        await CastAgainAsync(bot, a, 1330501, dummy);
        Assert.True(SpinWait.SpinUntil(() => beside.Hp < 1000000, Wait));
    }

    [ClientDataFact] // Gale Beat: four Focused Arrow Strikes make the fifth deal 75%, and it spends the count
    public async Task FourShotsEnhanceTheFifth()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 3400, 13305, 1330501);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, BlueMark);
        // Damage is visible before CastResolved runs the resonance passive. Read both on the
        // owning loop after that handler, never while it is editing the buff list.
        var combat = _app.Services.GetRequiredService<CombatService>();
        async Task<(long Damage, int? Stacks)> ShotAsync()
        {
            long before = dummy.Hp;
            var resolved = new TaskCompletionSource<(long Hp, int? Stacks)>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var observer = combat.CastResolved.Subscribe((caster, cast, targets, _) =>
            {
                if (caster == a && cast.Request.SkillId == 1330501 && targets.Contains(dummy))
                {
                    var buffs = a.Buffs.Where(b => b.ConfigId == GaleBeatCount).ToArray();
                    resolved.TrySetResult((dummy.Hp, buffs.Length == 0 ? null : buffs.Sum(b => b.PileCount)));
                }
                return Task.CompletedTask;
            }, order: int.MaxValue);
            await CastAgainAsync(bot, a, 1330501, dummy);
            var (hp, stacks) = await resolved.Task.WaitAsync(Wait);
            Assert.True(hp < before);
            return (before - hp, stacks);
        }
        for (int i = 0; i < 3; i++) await ShotAsync();
        var (plain, count) = await ShotAsync();
        Assert.Equal(4, count);
        var (enhanced, remaining) = await ShotAsync();
        Assert.InRange(enhanced, plain * 12 / 10, plain * 15 / 10); // 7500 against the shot's 5600
        Assert.Null(remaining);
    }

    [ClientDataFact] // Wolf Pack Disco: a player kill resets Warg Charge and Warg Bite and extends King of the Pack, three times at most
    public async Task PlayerKillsExtendTheRhythmicPackKing()
    {
        await using var alice = await InWorld("Alice"); await using var bob = await InWorld("Bob");
        var (bot, a, _) = await ReadyAsync(alice, 3400, 13322, 1332201);
        await HoldResonanceAsync(a, MarkOfStage2Rows);
        await CastAgainAsync(bot, a, 1332201, null);
        Assert.True(SpinWait.SpinUntil(() => Has(a, RhythmicPackKing), Wait));
        var combat = _app.Services.GetRequiredService<CombatService>();
        long Ends() => a.Buffs.Where(b => b.ConfigId == RhythmicPackKing).Max(b => b.ExpireMs);
        var ends = new List<long> { Ends() };
        for (int kill = 0; kill < 4; kill++)
        {
            await Loop.InvokeAsync(async () =>
            {
                a.Combat.SkillCds[13312] = Loop.NowMs + 60_000;
                await combat.PlayerKilled.InvokeAsync(a, Session("bob"));
            });
            Assert.False(a.Combat.SkillCds.TryGetValue(13312, out long cd) && cd > Loop.NowMs); // Warg Charge reset
            ends.Add(Ends());
        }
        Assert.All(Enumerable.Range(1, 3), i => Assert.True(ends[i] - ends[i - 1] >= 2900)); // +3 s each
        Assert.True(ends[4] - ends[3] < 100); // the fourth does not extend it
    }

    [ClientDataFact] // Dance Move: Wolf Pack: after Warg Bite, the next Warg Hunt also casts the Rhythmic Wargs on its target
    public async Task WargBiteReadiesTheDanceMove()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 3400, 13325, 1332501);
        foreach (int group in new[] { 13323, 13310, 13311 }) await Teach("alice", group);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        // Warg Hunt asks for the battle wolf (CareerSpecialTests.RideAsync).
        await alice.SendGameAsync(CareerSpecialService.Lease, new LeaseCareerSpecialItemReq { CartRemouldCfgId = BattleWolf });
        Assert.Equal(0, (await Next(alice, CareerSpecialService.Lease, LeaseCareerSpecialItemRsp.Parser)).ErrCode);
        await alice.SendGameAsync(MountService.Ride, new PlayerRiderMountReq { Tp = (eRiderType)3 });
        Assert.Equal(0, (await Next(alice, MountService.Ride, PlayerRiderMountResp.Parser)).Result);
        await CastAgainAsync(bot, a, 1332501, dummy);
        Assert.True(SpinWait.SpinUntil(() => Has(a, DanceMoveReady), Wait));
        await CastAgainAsync(bot, a, 1332301, dummy);
        Assert.NotNull(await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 11331101));
        Assert.True(SpinWait.SpinUntil(() => !Has(a, DanceMoveReady), Wait));
    }
}
