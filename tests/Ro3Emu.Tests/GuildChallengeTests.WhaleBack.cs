using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

public sealed partial class GuildChallengeTests
{
    [ClientDataFact]
    public async Task IlmatasBackFightBringsTheRapidGunsTheSkyAndTheBosssMoves()
    {
        await using var alice = await InWorld("Alice");
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10;
        Service<IOptions<ServerOptions>>().Value.BossSkills.DamagePercent = 0;
        long guild = await Guild(alice);
        var store = Service<GuildChallengeStore>();
        var state = store.Load(guild);
        state.Season = Service<SeasonService>().SeasonId; state.PassedDifficulty = 2;
        store.Save(guild, state);
        await Gm(alice, "!guildchallenge open");
        Assert.Equal(0, await Open(alice, 3));
        Assert.Equal(0, await Enter(alice, 3011107)); await Load(alice, 3011107);
        await Command(alice, "DungeonStart"); await Kill(alice); await Watched(alice, 3006);
        Assert.Equal(0, await Enter(alice, 3011108)); await Load(alice, 3011108);
        var whale = Session(alice).DungeonAttempt!.Mode!.Whale!;
        await Command(alice, "DungeonStart");
        var a = Session(alice).DungeonAttempt!;
        await OnLoop(() => { Session(alice).GmCombat |= GmCombatSwitches.Unlimited; return Task.CompletedTask; }); // test aid: the boss swings
        Assert.DoesNotContain(a.SceneActors, u => u.NpcId == WhaleBackService.RapidGunNpc); // not in the cannon phase
        await Cannons([alice], whale, phase: 1);

        // On the back: the Rapid-Fire Cannons behind the HeavyGuns, gate open, and the sky's 19 jellyfish.
        var guns = a.SceneActors.Where(u => u.NpcId == WhaleBackService.RapidGunNpc).ToArray();
        Assert.Equal(5, guns.Length);
        Assert.All(guns, gun => Assert.Contains(gun.Buffs, b => b.ConfigId == WhaleBackService.RapidGunGate));
        await Next(alice, ScriptedDungeonService.SystemBroadcast, SystemBoardCastMsgNtf.Parser, c => c.ChatId == 6100004);
        var jellies = a.Room.Monsters.Where(m => m.Template.NpcId == 6090001).ToArray();
        Assert.Equal(19, jellies.Length);
        Assert.All(jellies, j => Assert.True(a.ScriptSpawned.Contains(j.Uid) && j.StaysOutOfBattle));
        var mouths = a.Room.Monsters.Where(m => m.Template.NpcId == 6100034).ToArray(); // Almagia's mouths at the back's corners
        Assert.Equal(4, mouths.Length);
        Assert.All(mouths, m => Assert.True(m.Invulnerable && m.StaysOutOfBattle && a.ScriptSpawned.Contains(m.Uid)));
        var boss = WhaleBoss(a);
        Assert.Equal(6101100, new BossNormalAttacks(Service<GameData>()).For(boss.Template.NpcId));

        // A gunner on a Rapid-Fire Cannon shoots a jellyfish down.
        var jelly = jellies[0];
        Assert.Equal(0, await Interact(alice, guns[0], WhaleBackService.RapidGunInteraction));
        long before = jelly.Hp;
        var s = Session(alice);
        await OnLoop(() => { s.Combat.SkillCds.Clear(); s.Combat.SkillModeCds.Clear(); s.SkillCast = null; return Task.CompletedTask; });
        await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq
        {
            SkillId = WhaleBackService.RapidGunFire, OpUnitId = s.Role!.Id, TargetId = jelly.Uid, TargetPos = jelly.Pos.Clone(),
        });
        Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        await Until(() => jelly.Hp < before);
        await OnLoop(() => Service<WorldInteractionService>().PutDownFromSceneActorAsync(s, a.Riders[s]));

        // The boss fights Alice on the back: its moves come on their cooldowns.
        await OnLoop(() =>
        {
            s.Position = new Vec3 { X = boss.X, Y = boss.Pos.Y, Z = boss.Z + 2 };
            Service<MonsterService>().Engage(boss, s);
            return Task.CompletedTask;
        });
        await Next(alice, ScriptedDungeonService.SystemBroadcast, SystemBoardCastMsgNtf.Parser, c => c.ChatId == 6100007);
        await Until(() => a.Room.Monsters.Any(m => m.Template.NpcId is 6090002 or 6090003 && a.ScriptSpawned.Contains(m.Uid)));
        var clouds = await Next(alice, ScriptedDungeonService.SystemBroadcast, SystemBoardCastMsgNtf.Parser, c => c.ChatId == 6100006);
        Assert.Equal("10", clouds.ParamList[1].Params[0]); // four sizes of 2.5 s
        await Until(() => a.SceneActors.Any(u => u.NpcId is 6100008 or 6100018 or 6100019 or 6100020));
        await Until(() => a.Room.Monsters.Count(m => m.Template.NpcId is 6090010 or 6100028 or 6100029 or 6100030) == 4);
        Assert.DoesNotContain(a.Room.Monsters, m => m.Template.NpcId is 6090025 or 6100031); // the Easy boss's elites

        // A cleared sky fills again.
        await OnLoop(async () =>
        {
            foreach (var j in a.Room.Monsters.Where(m => m.Template.NpcId == 6090001).ToArray())
                await Service<InstanceService>().RemoveMonsterAsync(a.Room, j);
        });
        await Until(() => a.Room.Monsters.Count(m => m.Template.NpcId == 6090001) == 19);

        // The escape to the Wastes ends the fight: its guns, sky and monsters go with it.
        await HitDown(alice, whale);
        await Load(alice, whale.Boneyard, stage: 1);
        await Until(() => !a.SceneActors.Any(u => u.NpcId is WhaleBackService.RapidGunNpc or 6100008 or 6100018 or 6100019 or 6100020)
            && !a.Room.Monsters.Any(m => a.ScriptSpawned.Contains(m.Uid)));

        // Back on the whale (phase IV) the sky fills at once and the guns stand again.
        await At(alice, whale.Boneyard, 28);
        await Load(alice, whale.Head, stage: 1);
        var rally = Session(alice).DungeonAttempt!;
        Assert.Equal(WhalePhase.Rally, whale.Phase);
        await Next(alice, ScriptedDungeonService.SystemBroadcast, SystemBoardCastMsgNtf.Parser, c => c.ChatId == 6100004);
        Assert.Equal(19, rally.Room.Monsters.Count(m => m.Template.NpcId == 6090001));
        Assert.Equal(5, rally.SceneActors.Count(u => u.NpcId == WhaleBackService.RapidGunNpc));
    }

    [ClientDataFact]
    public void IlmatasBackBossCastsItsDifficultysRotationButNotTheScriptsMoves()
    {
        var sets = new BossSkillSets(Service<GameData>(), new BossSkillOptions());
        string[] Rotation(int npc) => [.. sets.For(npc, 6101100)!.Skills.Where(k => k.FromPhase != BossSkillSets.ScriptOnly).Select(k => k.Logic)];
        // "S01_gve01_Stat2_skill46_1"; one row is spelled "skil57_1"
        static int Number(string logic) => int.Parse(System.Text.RegularExpressions.Regex.Match(logic, @"_skil+(\d+)_").Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture);
        var hard = Rotation(6100000);
        var easy = Rotation(6100024);
        Assert.Contains(hard, l => l.StartsWith("S01_gve01_Stat2_skill01_", StringComparison.Ordinal)); // Musical Instrument Performance
        Assert.All(hard, l => Assert.InRange(Number(l), 1, 39)); // not SeaMonsterATk6, not the Easy set
        Assert.NotEmpty(easy);
        Assert.All(easy, l => Assert.InRange(Number(l), 46, 61));
        foreach (var l in hard.Concat(easy))
            Assert.DoesNotContain(BossSkillSets.WhaleBackScriptStems, stem => l.StartsWith(stem, StringComparison.Ordinal));
    }
}
