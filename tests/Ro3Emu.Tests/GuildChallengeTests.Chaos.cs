using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

public sealed partial class GuildChallengeTests
{
    /// <summary>Nightmare's third stage, the guild's progress at its second.</summary>
    private async Task<DungeonService.Attempt> ChaosCourt(BotClient alice)
    {
        // The script at 1% of its pace and its blows without damage: the boss's own swings (a 120-player boss) do not
        // fell Alice before a transition is over.
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 1;
        Service<IOptions<ServerOptions>>().Value.BossSkills.DamagePercent = 0;
        long guild = await Guild(alice);
        var store = Service<GuildChallengeStore>();
        var state = store.Load(guild);
        state.Season = Service<SeasonService>().SeasonId; state.PassedDifficulty = 2;
        store.Save(guild, state);
        await Gm(alice, "!lvl 99");
        await Gm(alice, "!guildchallenge open"); // a new cycle: the progress starts over
        state = store.Load(guild);
        state.Progress[3] = 2;
        store.Save(guild, state);
        Assert.Equal(0, await Open(alice, 3, 3));
        Assert.Equal(0, await Enter(alice, 3011110)); await Load(alice, 3011110);
        await Command(alice, "DungeonStart");
        return Session(alice).DungeonAttempt!;
    }

    private static MonsterUnit ChaosBoss(DungeonService.Attempt a) => a.Room.Monsters.Single(m => m.Template.NpcId == 6020004);

    /// <summary>Alice beside the boss, which fights her (from the born point it is out of reach and walks home).</summary>
    private async Task Fight(BotClient alice, MonsterUnit boss)
    {
        await alice.SendGameAsync(MsgId.Walk, new WalkReq { Pos = boss.Pos.Clone(), BStop = true, SpeedRate = 1 });
        await Until(() => Distance(Session(alice).Position, boss.Pos) < 1);
        await OnLoop(() => { Service<MonsterService>().Engage(boss, Session(alice)); return Task.CompletedTask; });
    }

    private static float Distance(Vec3 a, Vec3 b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

    [ClientDataFact]
    public async Task ChaosCourtPlacesItsInstrumentsAndGuardsThePhases()
    {
        await using var alice = await InWorld("Alice");
        var a = await ChaosCourt(alice);
        var boss = ChaosBoss(a);
        Assert.Equal(boss.Template.MaxHp * 7000 / 10000, boss.GuardHp); // phase 2 starts at 70%
        var almagia = Assert.Single(a.Room.Monsters, m => m.Template.NpcId == 6020005); // at the centre point 20
        Assert.True(almagia.Invulnerable && almagia.StaysOutOfBattle);
        Assert.Contains(almagia.Uid, a.ScriptSpawned);
        var statues = a.Room.Monsters.Where(m => m.Template.NpcId is 6020011 or 6020012).ToArray();
        Assert.Equal(8, statues.Length); // group 35
        Assert.All(statues, s => Assert.True(s.Invulnerable && a.ScriptSpawned.Contains(s.Uid)));
        Assert.Equal(6204501, new BossNormalAttacks(Service<GameData>()).For(boss.Template.NpcId));

        // A hit past 70% stops the boss there; its transition (Fly Away) moves it on to phase 2, guarded at 40%.
        await Fight(alice, boss);
        await OnLoop(() => { boss.Wound(boss.Hp - boss.GuardHp + 1); return Task.CompletedTask; });
        Assert.True(boss.Invulnerable);
        await Until(() => !boss.Invulnerable && boss.GuardHp == boss.Template.MaxHp * 4000 / 10000);
    }

    [ClientDataFact]
    public async Task ChaosCourtSkipsAPhaseOneHitPassesAndPlaysItsMoves()
    {
        await using var alice = await InWorld("Alice");
        var a = await ChaosCourt(alice);
        var boss = ChaosBoss(a);
        await Fight(alice, boss);
        await OnLoop(() => { boss.Wound(boss.Hp - 10); return Task.CompletedTask; }); // past 70% and 40% at once
        await Until(() => !boss.Invulnerable && boss.GuardHp == 0); // the last phase: nothing left to guard
        // The rotation's first move in the last phase, Piccolo for three: its circle on the fighter.
        await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser, n => n.EffectId == 6200402);
        // Next the last phase's Laser2 (6206001, the show of skill_62001) turns the boss to her, and the beam (6200101) strikes her.
        var laser = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SkillID == 6206001);
        // Through the laser's show the boss neither swings (6204501) nor chases: its animation runs whole.
        Assert.True(laser.SkillMs > 0 && boss.BusyUntilMs > Service<GameLoop>().NowMs);
        var beam = await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 6200101 && h.ShowPoint == 6200101 && h.Dsts.Any(d => d.DstID == Session(alice).Role?.Id));
        Assert.Contains(beam.SrcID, ChaosStatues(a)); // a statue fires it

        await OnLoop(() => { Session(alice).GmCombat |= GmCombatSwitches.Unlimited; return Task.CompletedTask; }); // test aid: outlast the notes
        // Later the boss blinks to the centre (point 20), its bell blasting where it left (beside Alice) ...
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SkillID == 6207001);
        await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 6207001 && h.Dsts.Any(d => d.DstID == Session(alice).Role?.Id));
        Assert.True(Distance(boss.Pos, new Vec3 { X = 70, Z = 90 }) < 2);
        // ... puts up its stage lights (Spotlight @{1}), blinks back (point 57) and rings out its simultaneous shockwaves.
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SkillID == 6206401);
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SkillID == 6207201);
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SkillID == 6207401);
    }

    private static long[] ChaosStatues(DungeonService.Attempt a) =>
        [.. a.Room.Monsters.Where(m => m.Template.NpcId is 6020011 or 6020012).Select(m => m.Uid)];
}
