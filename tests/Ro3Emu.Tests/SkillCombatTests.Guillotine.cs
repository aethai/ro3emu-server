using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>The Guillotine Cross's Soul Echo resonance rows: Rock Step, DJ Reverb, Thomas Flare, Graffiti Mastery, Triple Rhyme and
/// Hip-Hop Impersonation.</summary>
public sealed partial class SkillCombatTests
{
    private const int RockStepBuff = 11531701, Accelerate = 11532501, MultiRhymeBuff = 11533101, BladeMeter = 540002;

    [ClientDataFact] // The standing forms: Dark Illusion, Rolling Cutter, Cross Ripper Slasher and Move back Shadow Echo
    public async Task GuillotineResonanceSwitchesItsSkills()
    {
        await using var alice = await InWorld("Alice");
        var (_, a, _) = await ReadyAsync(alice, 5400, 15301, 1530101);
        foreach (int group in new[] { 15302, 15303, 15329 }) await Teach("alice", group);
        await HoldResonanceAsync(a, GreenMark);
        Assert.Equal(11530111, EffectiveId(a, 1530101)); // Rock Step: the Silence
        await HoldResonanceAsync(a, BlueMark);
        Assert.Equal(11530311, EffectiveId(a, 1530301)); // Thomas Flare: +10%, 6 m
        Assert.Equal(11530211, EffectiveId(a, 1530201)); // Graffiti Mastery: +10%
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        Assert.Equal(1532911, EffectiveId(a, 1532901)); // Hip-Hop Impersonation
    }

    [ClientDataFact] // Rock Step after Dark Illusion, Thomas Flare after Rolling Cutter
    public async Task DarkIllusionAndRollingCutterGiveTheirSpeed()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 5400, 15301, 1530101);
        await Teach("alice", 15303);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, GreenMark);
        await CastAgainAsync(bot, a, 1530101, dummy);
        Assert.True(SpinWait.SpinUntil(() => Has(a, RockStepBuff), Wait));
        await HoldResonanceAsync(a, BlueMark);
        await CastAgainAsync(bot, a, 1530301, dummy);
        Assert.True(SpinWait.SpinUntil(() => Has(a, Accelerate), Wait));
    }

    [ClientDataFact] // Graffiti Mastery: the disc form of Cross Ripper Slasher spends the blades as the plain one does
    public async Task GraffitiCrossRipperSpendsTheBlades()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 5400, 15302, 1530201);
        await HoldResonanceAsync(a, BlueMark);
        await Loop.InvokeAsync(() => { if (a.Combat.Energy.TryGetValue(BladeMeter, out var meter)) meter.Value = 3; return Task.CompletedTask; });
        Assert.True(a.Combat.Energy.ContainsKey(BladeMeter));
        await CastAgainAsync(bot, a, 1530201, dummy);
        Assert.True(SpinWait.SpinUntil(() => a.Combat.Energy[BladeMeter].Value == 0, Wait));
    }

    [ClientDataFact] // Triple Rhyme: Shadow Guard grants a pile of Shadow Chain
    public async Task ShadowGuardGrantsTheShadowChain()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 5400, 15323, 1532301);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, MarkOfStage2Rows);
        Assert.Contains(EmblemService.TripleRhyme, a.ResonanceSkills);
        await CastAgainAsync(bot, a, 1532301, dummy);
        Assert.True(SpinWait.SpinUntil(() => Has(a, MultiRhymeBuff), Wait));
    }

    [ClientDataFact] // Hip-Hop Impersonation: the wheel offers the shadow's return, and the shadow mimics Piercing Shadow
    public async Task TheShadowMimicsPiercingShadow()
    {
        await using var alice = await InWorld("Alice");
        var (bot, a, dummy) = await ReadyAsync(alice, 5400, 15329, 1532901);
        await Teach("alice", 15326);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        await CastAgainAsync(bot, a, 1532901, null); // leave the shadow
        Assert.True(SpinWait.SpinUntil(() => _app.Services.GetRequiredService<CombatService>().ShadowAt(a) != null, Wait));
        var skills = _app.Services.GetRequiredService<SkillService>();
        Assert.True(SpinWait.SpinUntil(() => skills.FollowUpOf(a, 1532901) == 11533201, Wait)); // its Hip-Hop return, once its status is on
        await CastAgainAsync(bot, a, 1532601, dummy);
        Assert.True(SpinWait.SpinUntil(() => bot.Inbox.Snapshot().Count(e => e.IsGame(CombatService.SkillHit)
            && SkillHitInfo.Parser.ParseFrom(e.Body).SkillId / 100 == 15326) >= 3, Wait)); // its own two and the shadow's
    }
    [ClientDataFact] // Hip-Hop Impersonation where Alice may hit Bob: the shadow's Piercing Shadow strikes him, out of her own reach
    public async Task TheShadowsPiercingShadowHitsAHostilePlayer()
    {
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        var (a, b) = await HidingDuelAsync(alice, bob, "5400", 15329);
        await Teach("alice", 15326);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        var combat = _app.Services.GetRequiredService<CombatService>();
        await CastAgainAsync(alice, a, 1532901, null); // leave the shadow
        Assert.True(SpinWait.SpinUntil(() => combat.ShadowAt(a) != null, Wait));
        var shadow = Assert.IsType<Vec3>(combat.ShadowAt(a));
        await Loop.InvokeAsync(async () =>
        {
            var scenes = _app.Services.GetRequiredService<SceneService>();
            await scenes.TeleportInMapAsync(b, new MapPoint(shadow.X + 1, shadow.Y, shadow.Z, b.Face));
            await scenes.TeleportInMapAsync(a, new MapPoint(shadow.X + 20, shadow.Y, shadow.Z, a.Face)); // past Piercing Shadow's 9 m
        });
        Assert.True(SpinWait.SpinUntil(() => combat.ShadowAt(a) != null, Wait));
        await CastAgainAsync(alice, a, 1532601, null);
        await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser,
            h => h.SkillId / 100 == 15326 && h.Dsts.Any(d => d.DstID == b.Role?.Id && d.Damage > 0));
    }

    [ClientDataFact] // Hip-Hop with a monster beside the shadow and Alice within her own reach of Bob: one mimic hit a point, not two
    public async Task TheShadowStrikesAHostilePlayerOnceAPointBesideAMonster()
    {
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        var (a, b) = await HidingDuelAsync(alice, bob, "5400", 15329);
        await Teach("alice", 15326);
        a.GmCombat |= GmCombatSwitches.Unlimited;
        await HoldResonanceAsync(a, MarkOfStage3Rows);
        var combat = _app.Services.GetRequiredService<CombatService>();
        var dummy = await Target("alice", stationary: true, npcId: 5000002);
        await CastAgainAsync(alice, a, 1532901, null); // leave the shadow
        Assert.True(SpinWait.SpinUntil(() => combat.ShadowAt(a) != null, Wait));
        var shadow = Assert.IsType<Vec3>(combat.ShadowAt(a));
        await Loop.InvokeAsync(async () =>
        {
            dummy.StaysOutOfBattle = true; dummy.Hp = 1000000;
            dummy.X = shadow.X - 1; dummy.Y = shadow.Y; dummy.Z = shadow.Z;
            var scenes = _app.Services.GetRequiredService<SceneService>();
            await scenes.TeleportInMapAsync(b, new MapPoint(shadow.X + 1, shadow.Y, shadow.Z, b.Face));
            await scenes.TeleportInMapAsync(a, new MapPoint(shadow.X + 6, shadow.Y, shadow.Z, a.Face)); // Bob within her 9 m too
        });
        var data = _app.Services.GetRequiredService<Ro3Emu.Server.Data.GameData>();
        var own = SkillConfig.Get(data, 1532601)!.Value;
        int points = Math.Max(1, CombatService.ChannelHits(own.Row, data.SkillTemplate(own.ScriptShow)).Length);
        int OnBob() => alice.Inbox.Snapshot().Count(e => e.IsGame(CombatService.SkillHit)
            && SkillHitInfo.Parser.ParseFrom(e.Body) is { } h && h.SkillId / 100 == 15326 && h.Dsts.Any(d => d.DstID == b.Role?.Id));
        await CastAgainAsync(alice, a, 1532601, null);
        Assert.True(SpinWait.SpinUntil(() => OnBob() >= 2 * points, Wait)); // her own hits and the shadow's
        Assert.False(SpinWait.SpinUntil(() => OnBob() > 2 * points, TimeSpan.FromSeconds(2)));
    }

    [ClientDataFact] // DJ Reverb: the ring of discs deals the 450% its row's _kDescData and the text give, not its 3750
    public void DiscRingDealsItsDescribedRatio()
    {
        var ring = SkillConfig.Get(_app.Services.GetRequiredService<Ro3Emu.Server.Data.GameData>(), 11532701)!.Value;
        Assert.Equal([3750L], ring.DamageParam1);
        Assert.Equal([45000L], new SkillConfig(StealthEffects.RevealRow(ring)).DamageParam1);
        var plain = SkillConfig.Get(_app.Services.GetRequiredService<Ro3Emu.Server.Data.GameData>(), 1530301)!.Value; // any other row stays
        Assert.Equal(plain.DamageParam1, new SkillConfig(StealthEffects.RevealRow(plain)).DamageParam1);
    }
}
