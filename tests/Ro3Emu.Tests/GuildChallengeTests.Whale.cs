using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

public sealed partial class GuildChallengeTests
{
    [ClientDataFact]
    public async Task IlmatasSevenPhasesPlayOverTheAirshipTheWastesAndTheChute()
    {
        await using var alice = await InWorld("Alice");
        long guild = await Guild(alice);
        var store = Service<GuildChallengeStore>();
        var state = store.Load(guild);
        state.Season = Service<SeasonService>().SeasonId; state.PassedDifficulty = 2;
        store.Save(guild, state);
        await Gm(alice, "!guildchallenge open");
        Assert.Equal(0, await Open(alice, 3));
        Assert.Equal(0, await Enter(alice, 3011107)); await Load(alice, 3011107);
        await Command(alice, "DungeonStart"); await Kill(alice); await Watched(alice, 3006);
        Assert.Equal(DungeonRes.Success, (await Next(alice, DungeonService.Result, DungeonResNotify.Parser)).Res);
        Assert.Equal(0, await Enter(alice, 3011108)); await Load(alice, 3011108);
        var whale = Session(alice).DungeonAttempt!.Mode!.Whale!;
        Assert.Equal((3011112, 3011111), (whale.Boneyard, whale.Chute));
        await Command(alice, "DungeonStart");
        await PlayWhale(whale, alice);
        await Watched(alice, 3007); // the airship sails up to the court at stage 2's win (inferred)
        Assert.Equal(DungeonRes.Success, (await Next(alice, DungeonService.Result, DungeonResNotify.Parser)).Res);

        // The result is shown in the flats, whose Kafra (editor point 19) leads on to 3011110 and, won, its own flats.
        long flats = await Load(alice, 3011109, stage: 2);
        var lobby = Session(alice).DungeonAttempt!;
        Assert.Equal(flats, lobby.Room.Id);
        Assert.True(lobby.Settled);
        var guide = Assert.Single(lobby.SceneActors, u => u.NpcId == 4115001);
        Assert.Equal(19, guide.Point);
        Assert.Equal(0, await Interact(alice, guide, 411500101));
        Assert.Equal(0, await Enter(alice, 3011110)); await Load(alice, 3011110);
        Assert.Null(Session(alice).DungeonAttempt!.Mode!.Whale); // one scene and its flats: the Chaos Court's own script
        await Command(alice, "DungeonStart");
        await OnLoop(() => // test aid: the phases are ChaosCourt's own tests; here the boss falls at once
        {
            Session(alice).DungeonAttempt!.Room.Monsters.Single(m => m.Template.NpcId == 6020004).GuardHp = 0;
            return Task.CompletedTask;
        });
        await Kill(alice);
        Assert.Equal(DungeonRes.Success, (await Next(alice, DungeonService.Result, DungeonResNotify.Parser)).Res);
        await Load(alice, 3011114, stage: 2); // the last stage's flats; the victory panel opens there
    }

    [ClientDataFact]
    public async Task IlmatasTempleOfMelodyBringsAlmagiaAndLope()
    {
        await using var alice = await InWorld("Alice");
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10; // the 90 % hold lasts 3.5 s
        var a = await MelodyAsync(alice);
        Assert.DoesNotContain(a.Room.Monsters, m => m.Template.NpcId == 6000043); // Almagia comes with the Lope prompt
        var boss = a.Room.Monsters.Single(m => !a.ScriptSpawned.Contains(m.Uid));
        Assert.Equal(boss.Template.MaxHp * 9000 / 10000, boss.GuardHp); // the first hold
        await OnLoop(() => { boss.Wound(boss.Template.MaxHp); return Task.CompletedTask; }); // test aid: one hit through 90 %
        await Until(() => boss.Hp == boss.Template.MaxHp * 9000 / 10000); // held at the threshold itself
        await Next(alice, ScriptedDungeonService.SystemBroadcast, SystemBoardCastMsgNtf.Parser, c => c.ChatId == 4200001);
        await Until(() => a.Room.Monsters.Any(m => m.Template.NpcId == 6000043 && m.Invulnerable));
        var almagia = a.Room.Monsters.Single(m => m.Template.NpcId == 6000043); // Kun_GVE_Easy
        Assert.True(almagia.Invulnerable);
        Assert.Contains(almagia.Uid, a.ScriptSpawned);
        Assert.DoesNotContain(a.Room.Monsters, m => m.Template.NpcId == 6000040); // the Shadows come with the beats
        await Next(alice, CombatService.AoiAttrChange, AOIAttrChange.Parser, // the button: TransformMark 2706, form 12
            c => c.EntityUuid == (ulong)Session(alice).Role!.Id && c.Property.Any(p => p.Idx == 2706 && p.Data == 12));
        await Until(() => Session(alice).Buffs.Any(b => b.ConfigId == 6000001));

        var combat = Service<CombatService>();
        Assert.Equal(4122201, combat.FormSkill?.Invoke(Session(alice), new CastSkillReq { SkillId = 1001101, ComboIndex = 1 })); // a normal attack
        bool before = true;
        await OnLoop(() => { before = combat.EvadesBossHit?.Invoke(almagia, Session(alice)) == true; return Task.CompletedTask; });
        Assert.False(before);
        long held = boss.Hp;
        await OnLoop(() => { Session(alice).Position = boss.Pos.Clone(); return Task.CompletedTask; }); // test aid: jump at the boss
        await Fire(alice, 1001101); // a normal attack: in the form, the Lope
        await Until(() => combat.EvadesBossHit?.Invoke(almagia, Session(alice)) == true);
        Assert.Equal(held, boss.Hp); // a dodge, not a 2000 % blow
        await Until(() => Session(alice).Buffs.Any(b => b.ConfigId == 6000501)); // the double jump buff
        await Fire(alice, 1001101); // the second press: mode 1, Player_GVE_S0_Jump1
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == Session(alice).Role!.Id && u.SkillID == 4122202);
        Assert.Equal(held, boss.Hp);

        var clock = Service<GameLoop>();
        await Until(() => Session(alice).SkillCast is not { Cancelled: false } jump || clock.NowMs >= jump.StartMs + jump.ChantMs + jump.ActionMs);
        await OnLoop(() => { Session(alice).GmCombat |= GmCombatSwitches.Unlimited; return Task.CompletedTask; }); // test aid: outlast the waves
        await Until(() => !Session(alice).Buffs.Any(b => b.ConfigId == 6000001)); // the window ends: the bar is back
        await Until(() => !a.Room.Monsters.Contains(almagia));
        Assert.Equal(0, combat.FormSkill?.Invoke(Session(alice), new CastSkillReq { SkillId = 1001101, ComboIndex = 1 }));
        await Until(() => !boss.Invulnerable && boss.GuardHp == boss.Template.MaxHp * 4830 / 10000); // the hold is over
        await OnLoop(() => { boss.GuardHp = 0; return Task.CompletedTask; }); // test aid: past the later holds
        await Kill(alice);
        await Watched(alice, 3006);
        Assert.Equal(DungeonRes.Success, (await Next(alice, DungeonService.Result, DungeonResNotify.Parser)).Res);
    }

    /// <summary>The Temple of Melody's thresholds: one hit through 70 % stops at the 48.3 % hold, after the Water Wall's
    /// prompt and the Shadows, and the hold brings Almagia's Kun Water Vortex.</summary>
    [ClientDataFact]
    public async Task IlmatasTempleOfMelodyFollowsTheBosssHealth()
    {
        await using var alice = await InWorld("Alice");
        // At 1 % of its pace, with Alice beside the boss (it does not walk home whole) and outlasting its blows.
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 1;
        var a = await MelodyAsync(alice);
        var boss = a.Room.Monsters.Single(m => !a.ScriptSpawned.Contains(m.Uid));
        await OnLoop(() => { Session(alice).GmCombat |= GmCombatSwitches.Unlimited; return Task.CompletedTask; }); // test aid
        await Fight(alice, boss);
        await OnLoop(() => { boss.Wound(boss.Template.MaxHp); return Task.CompletedTask; }); // to the 90 % hold
        await Until(() => Mark(boss, BossBarMarks.LockHpData) is { LongParam: 1 }); // the bar's lock
        Assert.Equal(BossBarMarks.BerserkCountdownMark, Mark(boss, BossBarMarks.BossWildData)!.ListLongParam[0]);
        await Until(() => !boss.Invulnerable && boss.GuardHp == boss.Template.MaxHp * 4830 / 10000);
        await Until(() => Mark(boss, BossBarMarks.LockHpData) == null);
        await OnLoop(() => { boss.Wound(boss.Template.MaxHp); return Task.CompletedTask; }); // one hit through 70 %
        Assert.True(boss.Invulnerable);
        await Next(alice, ScriptedDungeonService.SystemBroadcast, SystemBoardCastMsgNtf.Parser, c => c.ChatId == 4200005);
        await Until(() => a.Room.Monsters.Any(m => m.Template.NpcId == 6000040)); // the Shadows
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SkillID == 6023000); // Kun Water Wall, with its Lope button
        await Next(alice, CombatService.AoiAttrChange, AOIAttrChange.Parser, c => c.Property.Any(p => p.Idx == 2706 && p.Data == 12));
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SkillID == 6024001); // Kun Water Vortex - Easy
        await Until(() => !boss.Invulnerable && boss.GuardHp == boss.Template.MaxHp * 3000 / 10000);
        // 15 minutes from the pull, at 1 % of the pace: the berserk bar.
        await Until(() => Mark(boss, BossBarMarks.BossWildData)?.ListLongParam[0] == BossBarMarks.BerserkMark);
    }

    /// <summary>Opening Movement at 30 % by the client's handbook (1000104): the player is a note, its own colour's giant
    /// note goes at a touch, the other colour's knocks it away, and one left at the end of its round explodes.</summary>
    [ClientDataFact]
    public async Task IlmatasOpeningMovementIsPlayedOnTheMusicalStaff()
    {
        await using var alice = await InWorld("Alice");
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 20; // a round lasts 3 s
        var a = await MelodyAsync(alice);
        var boss = a.Room.Monsters.Single(m => !a.ScriptSpawned.Contains(m.Uid));
        await Fight(alice, boss);
        SceneActorUnit[] Notes() => [.. a.Room.Props.OfType<SceneActorUnit>().Where(n => n.NpcId is 6000016 or 6000017)];
        await ToTheMovement(alice, boss);
        await Next(alice, DungeonService.Event, DungeonEventNotify.Parser, e => e.CliFuncname == "SetMainCameraConfigId");
        Assert.True(boss.Invulnerable);
        var form = await Next(alice, CombatService.AoiAttrChange, AOIAttrChange.Parser,
            c => c.EntityUuid == (ulong)Session(alice).Role!.Id && c.Property.Any(p => p.Idx == 2706 && p.Data is 10 or 11));
        bool red = form.Property.Any(p => p.Data == 10);
        await Until(() => Notes().Length == 1); // alone: only the player's own colour comes
        var first = Notes()[0];
        Assert.Equal(red ? 6000016 : 6000017, first.NpcId);
        await Next(alice, ScriptedDungeonService.SystemBroadcast, SystemBoardCastMsgNtf.Parser, c => c.ChatId == (red ? 4200003 : 4200004));
        await OnLoop(() => { Session(alice).Position = first.Pos.Clone(); return Task.CompletedTask; }); // test aid: at the note
        await Until(() => !Notes().Contains(first));
        await Until(() => Notes().Length == 1); // the next round, left alone: it explodes
        // A reconnected client gets the stage and its form again; she remembers a player who has not hit her for long.
        await OnLoop(() => Service<SceneService>().Resync.InvokeAsync(Session(alice)));
        await Next(alice, CombatService.AoiAttrChange, AOIAttrChange.Parser, c => c.Property.Any(p => p.Idx == 2706 && p.Data is 10 or 11));
        await Next(alice, DungeonService.Event, DungeonEventNotify.Parser, e => e.Vars.Any(v => v.VarId == 10 && v.Vi64[0] == 2));
        await OnLoop(() => { boss.ThreatTable.Clear(); return Task.CompletedTask; });
        await Until(() => boss.ThreatTable.ContainsKey(Session(alice)));
        var wrong = Notes()[0];
        await OnLoop(async () => // test aid: the player wears the other colour, on the note
        {
            var s = Session(alice);
            s.GmCombat &= ~GmCombatSwitches.Unlimited;
            foreach (var buff in s.Buffs.Where(b => b.ConfigId is 6000102 or 6000303).ToArray()) await Service<BuffService>().RemoveAsync(s, buff);
            await Service<BuffService>().AddAsync(s, red ? 6000303 : 6000102, 60_000, s.Role!.Id);
            s.Position = new Vec3 { X = wrong.X + 1, Y = wrong.Y, Z = wrong.Z };
        });
        var pushed = await Next(alice, CombatService.SkillMove, SkillStartMoveNotify.Parser, m => m.EntityID == (ulong)Session(alice).Role!.Id);
        Assert.True(pushed.EndPos.X > pushed.StartPos.X); // away from the note, which stays
        Assert.Contains(wrong, Notes());
        var blast = await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser,
            h => h.SkillId == 6009001 && h.Dsts.Any(d => d.DstID == Session(alice).Role!.Id)); // it explodes
        Assert.Equal(CombatService.DefaultHitEffect, blast.ShowPoint); // not the show's own 6009001, the stage: it would lie there for 52 s
        await OnLoop(() => { Session(alice).GmCombat |= GmCombatSwitches.Unlimited; return Task.CompletedTask; });
        await Next(alice, DungeonService.Event, DungeonEventNotify.Parser, e => e.Vars.Any(v => v.VarId == 10 && v.Vi64[0] == 0));
        await Next(alice, DungeonService.Event, DungeonEventNotify.Parser, e => e.CliFuncname == "ResetMainCameraConfigId");
        await Next(alice, DungeonService.Event, DungeonEventNotify.Parser, e => e.CliFuncname == "ResetBGM");
        Assert.True(boss.Invulnerable && boss.BusyUntilMs > Service<GameLoop>().NowMs); // idle while her viewers have no copy of her
        await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser, e => e.EffectId == 6009018); // back, the movement lost
        await Until(() => Notes().Length == 0 && !Session(alice).Buffs.Any(b => b.ConfigId is 6000102 or 6000303 or 6000601 or 6000701));
        await Until(() => !boss.Invulnerable && boss.GuardHp == boss.Template.MaxHp * 1500 / 10000);
    }

    /// <summary>The boss is hit down to 30 % and the musical staff rises.</summary>
    private async Task ToTheMovement(BotClient alice, MonsterUnit boss)
    {
        await OnLoop(() => // test aids: outlast the blows, and pass the earlier thresholds without their holds
        {
            Session(alice).GmCombat |= GmCombatSwitches.Unlimited;
            boss.GuardHp = 0;
            boss.Hp = boss.Template.MaxHp * 3100 / 10000;
            return Task.CompletedTask;
        });
        await OnLoop(() => { boss.BusyUntilMs = 0; return Task.CompletedTask; });
        await Until(() => boss.GuardHp == boss.Template.MaxHp * 3000 / 10000);
        await Until(() => boss.BossSkills is { ActiveSkill: >= 6008000 and < 6009000 }); // the passed 90 % step's harp is out of the way
        await OnLoop(() => { boss.Wound(boss.Template.MaxHp); boss.BusyUntilMs = 0; return Task.CompletedTask; }); // to the 30 % hold
        await Next(alice, DungeonService.Event, DungeonEventNotify.Parser, e => e.Vars.Any(v => v.VarId == 10 && v.Vi64[0] == 2));
    }

    /// <summary>A player logging out as a boss's blow lands takes none, and the others still take theirs.</summary>
    [ClientDataFact]
    public async Task ABossBlowPassesOverAPlayerWhoIsLoggingOut()
    {
        await using var alice = await InWorld("Alice");
        var bob = await InWorld("Bob");
        await Guild(alice, bob);
        await Gm(alice, "!guildchallenge open");
        Assert.Equal(0, await Open(alice, 1));
        foreach (var b in new[] { alice, bob }) { Assert.Equal(0, await Enter(b, 3011130)); await Load(b, 3011130); }
        await Command(alice, "DungeonStart");
        var a = Session(alice).DungeonAttempt!;
        var boss = a.Room.Monsters.Single(m => !a.ScriptSpawned.Contains(m.Uid));
        var leaving = Session(bob);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handover = Service<RoleHandover>();
        handover.BeforeCleanupForTest = s =>
        {
            if (!ReferenceEquals(s, leaving)) return Task.CompletedTask;
            parked.TrySetResult();
            return release.Task;
        };
        try
        {
            await bob.DisposeAsync();
            await parked.Task.WaitAsync(Wait);
            Assert.Equal(RoleOwnerState.Quiescing, leaving.Owner!.State);
            int hits = -1;
            await OnLoop(async () => hits = await Service<CombatService>().MonsterSkillHitAsync(boss, SkillConfig.Get(Service<GameData>(), 6024001)!.Value.Row,
                [leaving, Session(alice)], boss.Uid, maxHpBasisPoints: 100));
            Assert.Equal(1, hits);
        }
        finally
        {
            release.TrySetResult();
            handover.BeforeCleanupForTest = null;
        }
    }

    /// <summary>The musical staff, too, runs on the loop of its room.</summary>
    [ClientDataFact]
    public async Task WithThreadsTheMusicalStaffParksNoMapLoop()
    {
        await RestartWithThreadsAsync();
        await using var alice = await InWorld("Alice");
        var a = await MelodyAsync(alice);
        var boss = a.Room.Monsters.Single(m => !a.ScriptSpawned.Contains(m.Uid));
        await Fight(alice, boss);
        await ToTheMovement(alice, boss);
        Assert.InRange(await ParksIn(QuietMs), 0, 2);
        await Until(() => a.Room.Props.OfType<SceneActorUnit>().Any(n => n.NpcId is 6000016 or 6000017)); // it plays on
    }

    /// <summary>Ilmata's bagpipe hurts through its fins: beside every lane nothing happens, in one it strikes, and the fins go.</summary>
    [ClientDataFact]
    public async Task IlmatasBagpipeSendsBulletsThatHurtOnTouch()
    {
        await using var alice = await InWorld("Alice");
        var a = await MelodyAsync(alice);
        var boss = a.Room.Monsters.Single(m => !a.ScriptSpawned.Contains(m.Uid));
        MapPoint? Point(long id) => Service<DungeonService>().Catalog.ScenePoint(a.Plan.SceneEntry, id);
        var row = boss.Template.Skills!.Skills.Single(k => k.Logic.StartsWith("S01_gve01_skill02_4", StringComparison.Ordinal));
        var volley = Assert.Single(MelodyBulletsService.Volleys(row.Logic, boss.X, boss.Z, boss.Face, Point)); // Easy: one pair of sides
        Assert.Equal(16, volley.Lanes.Length);
        Assert.Contains(volley.Lanes, l => l.Face == 90 && Math.Abs(l.Z - 56.8f) < 0.1f);
        Assert.Contains(volley.Lanes, l => l.Face == 270 && Math.Abs(l.Z - 51.8f) < 0.1f);

        SceneActorUnit[] Fins()
        {
            lock (a.Room.Gate) return [.. a.Room.Props.OfType<SceneActorUnit>().Where(p => p.NpcId == 6000003)];
        }
        Task CastAsync(float z) => OnLoop(() =>
        {
            var s = Session(alice);
            s.Position = new Vec3 { X = 60, Y = boss.Y, Z = z };
            s.CurrentHp = null; // full
            boss.BusyUntilMs = boss.NextSwingMs = 0;
            Assert.Contains("casts", Service<MonsterService>().GmCastBossSkill(boss, s, row.Id), StringComparison.Ordinal);
            boss.BusyUntilMs = boss.NextSwingMs = boss.NextSpecialMs = long.MaxValue / 2; // nothing but the fins
            return Task.CompletedTask;
        });
        // Between a lane from the left (z 76.8) and one from the right (81.8), then in the first.
        int struck = 0;
        Service<CombatService>().Taken.Subscribe((m, _, _, _) => { if (m == boss) Interlocked.Increment(ref struck); });
        async Task<bool> HurtAt(float z)
        {
            int before = Volatile.Read(ref struck);
            await CastAsync(z);
            await Until(() => Fins().Length == 16);
            await Until(() => Fins().Length == 0);
            return Volatile.Read(ref struck) > before;
        }
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 20;
        Assert.False(await HurtAt(79.3f));
        Assert.True(await HurtAt(76.8f));

        // A cast cut short sends none: they would be out 0.5 s in and swim for 2.7 s.
        await CastAsync(76.8f);
        var looked = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnLoop(() =>
        {
            boss.BossSkills!.CastSerial++;
            Service<GameLoop>().ScheduleRuntime(a.Room.WorldScene, TimeSpan.FromSeconds(1.5), () =>
            {
                looked.SetResult(Fins().Length);
                return Task.CompletedTask;
            }, "test look");
            return Task.CompletedTask;
        });
        Assert.Equal(0, await looked.Task);
    }

    /// <summary>Almagia's Water Wall crosses the arena without a gap and hurts whoever stands there, not who jumps it;
    /// inside her Vortex nobody is hurt.</summary>
    [ClientDataFact]
    public async Task AlmagiasWallsAreJumpedAndHerVortexIsSafeInside()
    {
        await using var alice = await InWorld("Alice");
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10;
        Service<MonsterService>().BossOptions.DamagePercent = 1; // she lives through a blow, and the fight goes on
        var a = await MelodyAsync(alice);
        var boss = a.Room.Monsters.Single(m => !a.ScriptSpawned.Contains(m.Uid));
        MapPoint Point(long id) => Service<DungeonService>().Catalog.ScenePoint(a.Plan.SceneEntry, id)!.Value;
        var walls = MelodyBulletsService.Walls(id => Point(id));
        for (float x = 26; x <= 118; x++) Assert.Contains(walls, w => MelodyBulletsService.Touches(w, 0, w.Length, x, 90));

        var scripted = Service<DungeonService>().Scripted;
        int struck = 0; // blows, landed or missed: her health may be whole again when looked at
        Service<CombatService>().Taken.Subscribe((m, _, _, _) => { if (m == boss) Interlocked.Increment(ref struck); });
        // Alice stands still at (x, z) with a full bar while a fresh Almagia casts; true when
        // she was struck. With walls, Almagia leaves as soon as they are out: they swim on without her.
        async Task<bool> HurtBy(string stem, float x, float z, bool jumps, int walled)
        {
            MonsterUnit? almagia = null;
            int before = Volatile.Read(ref struck);
            var over = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await OnLoop(async () =>
            {
                boss.BusyUntilMs = boss.NextSwingMs = boss.NextSpecialMs = long.MaxValue / 2;
                var s = Session(alice);
                s.Position = new Vec3 { X = x, Y = boss.Y, Z = z };
                s.CurrentHp = null; // full
                if (jumps) scripted.StayInLopeAir(s, 60_000);
                foreach (var old in a.Room.Monsters.Where(m => a.ScriptSpawned.Contains(m.Uid)).ToArray())
                    await Service<InstanceService>().RemoveMonsterAsync(a.Room, old);
                almagia = await Service<InstanceService>().SpawnAsync(a.Room, 6000043, Point(20));
                a.ScriptSpawned.Add(almagia!.Uid);
                almagia.Invulnerable = true;
                almagia.NextSwingMs = almagia.NextSpecialMs = long.MaxValue / 2;
                Assert.True(Service<MonsterService>().CastBossSkillNow(almagia, s,
                    almagia.Template.Skills!.Skills.First(k => k.Logic.StartsWith(stem, StringComparison.OrdinalIgnoreCase)).Id));
                Service<GameLoop>().ScheduleRuntime(a.Room.WorldScene, TimeSpan.FromSeconds(3.5), () =>
                {
                    over.SetResult(Volatile.Read(ref struck) > before);
                    return Task.CompletedTask;
                }, "test look");
            });
            if (walled > 0) await Until(() => { lock (a.Room.Gate) return a.Room.Props.OfType<SceneActorUnit>().Count(p => p.NpcId == 6000007) == walled; });
            if (walled > 0) await OnLoop(() => Service<InstanceService>().RemoveMonsterAsync(a.Room, almagia!));
            return await over.Task;
        }
        Assert.False(await HurtBy(MelodyBulletsService.VortexStem, 72, 90, jumps: false, 0)); // inside the waves
        Assert.True(await HurtBy(MelodyBulletsService.VortexStem, 72, 115, jumps: false, 0));
        Assert.False(await HurtBy(MelodyBulletsService.WaterWallStem, 72, 90, jumps: true, walls.Length));
        await OnLoop(() => { scripted.StayInLopeAir(Session(alice), 0); return Task.CompletedTask; });
        Assert.True(await HurtBy(MelodyBulletsService.WaterWallStem, 72, 90, jumps: false, walls.Length));
    }

    /// <summary>Every bagpipe lane is warned from end to end; the triangle's sides join its corners.</summary>
    [Fact]
    public void EveryFinSwimsWithinItsWarning()
    {
        static MapPoint? Point(long id) => id switch // an invented arena, 100 m across
        {
            20 => new MapPoint(50, 0, 50, 0),
            71 => new MapPoint(0, 0, 20, 90),
            72 => new MapPoint(50, 0, 0, 0),
            73 => new MapPoint(100, 0, 15, 270),
            74 => new MapPoint(50, 0, 100, 180),
            78 => new MapPoint(81, 0, 32, 0),
            79 => new MapPoint(50, 0, 86, 0),
            _ => null,
        };
        foreach (var (stem, volleys, length) in new[] { ("1", 1, 70f), ("2", 3, 70f), ("3", 1, 60f), ("4", 2, 60f), ("4_2", 1, 60f) })
        {
            var sent = MelodyBulletsService.Volleys("S01_gve01_skill02_" + stem, 50, 50, 0, Point);
            Assert.Equal(volleys, sent.Length);
            foreach (var lane in sent.SelectMany(v => v.Lanes))
                for (float at = 0; at <= lane.Length; at += 1)
                    Assert.Contains(lane.Warnings(length), w => at >= w && at <= w + length + 2.5f);
        }
        var side = MelodyBulletsService.Volleys("S01_gve01_skill02_3", 50, 50, 0, Point)[0].Lanes[1]; // the file's middle fin
        Assert.True(MelodyBulletsService.Touches(side, side.Length - 1, side.Length, 50, 86));
        Assert.False(MelodyBulletsService.Touches(side, 0, side.Length, 50, 50));
    }

    /// <summary>The Temple of Melody's script runs on the loop of its room: while it watches the boss, the other maps' loops run on.</summary>
    [ClientDataFact]
    public async Task WithThreadsTheTempleOfMelodyParksNoMapLoop()
    {
        await RestartWithThreadsAsync();
        await using var alice = await InWorld("Alice");
        await MelodyAsync(alice);
        Assert.InRange(await ParksIn(QuietMs), 0, 2);
    }

    /// <summary>So do the fight on the whale's back and the watch of an escape scene.</summary>
    [ClientDataFact]
    public async Task WithThreadsTheWhaleParksNoMapLoop()
    {
        await RestartWithThreadsAsync();
        await using var alice = await InWorld("Alice");
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10;
        Service<IOptions<ServerOptions>>().Value.BossSkills.DamagePercent = 0;
        long guild = await Guild(alice);
        var store = Service<GuildChallengeStore>();
        var state = store.Load(guild);
        state.Season = Service<SeasonService>().SeasonId; state.PassedDifficulty = 2;
        store.Save(guild, state);
        await Gm(alice, "!guildchallenge open");
        state = store.Load(guild);
        state.Progress[3] = 1;
        store.Save(guild, state);
        Assert.Equal(0, await Open(alice, 3, 2));
        Assert.Equal(0, await Enter(alice, 3011108)); await Load(alice, 3011108);
        var whale = Session(alice).DungeonAttempt!.Mode!.Whale!;
        await Command(alice, "DungeonStart");
        await OnLoop(() => { Session(alice).GmCombat |= GmCombatSwitches.Unlimited; return Task.CompletedTask; });
        await Cannons([alice], whale, phase: 1);
        Assert.InRange(await ParksIn(QuietMs), 0, 2); // on the back
        await HitDown(alice, whale);
        await Load(alice, whale.Boneyard, stage: 1);
        Assert.InRange(await ParksIn(QuietMs), 0, 2); // in the Wastes
        await At(alice, whale.Boneyard, 28);
        await Load(alice, whale.Head, stage: 1); // the watch still brings the run back
        Assert.Equal(WhalePhase.Rally, whale.Phase);
    }

    /// <summary>Several of a script's looks (every 500 ms).</summary>
    private const int QuietMs = 3000;

    private async Task RestartWithThreadsAsync()
    {
        await _app.StopAsync(); await _app.DisposeAsync();
        (_mapLoops, _threads) = (4, true);
        await InitializeAsync();
    }

    /// <summary>How often all map loops stopped in the next <paramref name="ms"/>, while the test itself stays off the loop.</summary>
    private async Task<long> ParksIn(int ms)
    {
        long before = Parks(), since = Service<GameLoop>().NowMs;
        await Until(() => Service<GameLoop>().NowMs >= since + ms);
        return Parks() - before;
    }

    private static CustomParam? Mark(Ro3Emu.Server.Maps.MonsterUnit boss, long id) => boss.CustomData.FirstOrDefault(c => c.Id == id)?.CustomParam;

    /// <summary>Alice's guild opens the Easy Temple of Melody and she starts it.</summary>
    private async Task<DungeonService.Attempt> MelodyAsync(BotClient alice)
    {
        await Guild(alice);
        await Gm(alice, "!guildchallenge open");
        Assert.Equal(0, await Open(alice, 1));
        Assert.Equal(0, await Enter(alice, 3011130)); await Load(alice, 3011130);
        await Command(alice, "DungeonStart");
        var a = Session(alice).DungeonAttempt!;
        await Until(() => a.Room.Monsters.Any(m => !a.ScriptSpawned.Contains(m.Uid) && m.GuardHp > 0)); // the script watches the boss
        return a;
    }

    /// <summary>
    /// The seven phases, played by the first bot while every bot follows the run's moves: I the cannons and the line,
    /// II the fight to 70 %, III the Wastes to their finish line, IV the fight to 40 %, V the Chute to its bottom, VI the
    /// cannons again, VII the fight, up to the boss's last hit (the result is the caller's to read).
    /// </summary>
    private async Task PlayWhale(WhaleRun whale, params BotClient[] bots)
    {
        var bot = bots[0];
        // The boss's moves and the sky's stings without damage: the run is what is tested here (WhaleBack's own tests).
        Service<IOptions<ServerOptions>>().Value.BossSkills.DamagePercent = 0;
        await OnLoop(() => { foreach (var b in bots) Session(b).GmCombat |= GmCombatSwitches.Unlimited; return Task.CompletedTask; }); // nor its swings
        await Cannons(bots, whale, phase: 1);
        Assert.Equal((2, 3), (whale.Phase, whale.Passed));

        await HitDown(bot, whale);
        foreach (var b in bots) await Load(b, whale.Boneyard, stage: 1);
        Assert.Equal(3, whale.Phase);
        var wastes = Session(bot).DungeonAttempt!;
        Assert.NotEmpty(wastes.ScriptSpawned);
        Assert.Contains(wastes.Room.Monsters, m => m.Template.NpcId is 6090005); // the guardian behind
        long kept = whale.BossHp;

        await At(bot, whale.Boneyard, 28);
        foreach (var b in bots) await Load(b, whale.Head, stage: 1);
        Assert.Equal((4, 3), (whale.Phase, whale.Passed));
        Assert.Equal(kept, WhaleBoss(Session(bot).DungeonAttempt!).Hp);

        await HitDown(bot, whale);
        foreach (var b in bots) await Load(b, whale.Chute, stage: 1);
        Assert.Equal(5, whale.Phase);
        var slide = await Next(bot, DungeonService.Event, DungeonEventNotify.Parser, e => e.CliFuncname == "SyncWhaleBackState");
        Assert.Equal(1, slide.Params[0].IntParams[0]);
        await Until(() => Session(bot).Buffs.Any(b => b.ConfigId == 6000001));
        // the slide itself is the slide custom data: SyncWhaleBackState alone leaves the player walking
        Assert.True(ScriptedDungeonService.Sliding(Session(bot)));
        // a shooter whose leash does not reach the player is not taken and dropped every watch
        long[] Dropped() => [.. bot.Inbox.Snapshot().Where(e => e.IsGame(WorldCoreService.Hatred))
            .SelectMany(e => PlayerBeHatredNotify.Parser.ParseFrom(e.Body).RemoveEnemyList)];
        int before = Dropped().Length;
        long since = Service<GameLoop>().NowMs;
        await Until(() => Service<GameLoop>().NowMs >= since + 1500); // three watches
        Assert.All(Dropped().Skip(before).CountBy(uid => uid), dropped => Assert.Equal(1, dropped.Value));
        // the Chute keeps its slide controls: the button's buff is no Lope form there
        Assert.Equal(0, Service<CombatService>().FormSkill?.Invoke(Session(bot), new CastSkillReq { SkillId = 1001101, ComboIndex = 1 }));

        await At(bot, whale.Chute, 19);
        foreach (var b in bots) await Load(b, whale.Head, stage: 1);
        Assert.DoesNotContain(Session(bot).Buffs, b => b.ConfigId is 6000001 or 6003001);
        Assert.False(ScriptedDungeonService.Sliding(Session(bot)));
        Assert.Equal((6, 4), (whale.Phase, whale.Passed));
        await Cannons(bots, whale, phase: 6);
        Assert.Equal((7, 7), (whale.Phase, whale.Passed));
        await Kill(bot);
    }

    /// <summary>A cannon phase: ten HeavyGun shots, one HookGun shot, then the line's marker.</summary>
    private async Task Cannons(BotClient[] bots, WhaleRun whale, int phase)
    {
        var bot = bots[0];
        Assert.Equal(phase, whale.Phase);
        var a = Session(bot).DungeonAttempt!;
        var heavy = a.SceneActors.Where(u => u.NpcId == 6100012).ToArray();
        Assert.Equal(5, heavy.Length);
        Assert.All(heavy, gun => Assert.Contains(gun.Buffs, b => b.ConfigId == 6101501));
        var hook = a.SceneActors.First(u => u.NpcId == 6100011);
        Assert.DoesNotContain(hook.Buffs, b => b.ConfigId == 6101301);
        Assert.Equal(ErrorCodes.NpcParameter, await Interact(bot, hook, 6000014)); // its gate is shut until Weak
        Assert.Equal(0, await Interact(bot, heavy[0], 6000015));
        for (int shot = 1; shot <= 10; shot++)
        {
            await Fire(bot, 6109201);
            await Until(() => whale.Weak == shot * 10);
        }
        await Until(() => hook.Buffs.Any(b => b.ConfigId == 6101301) && whale.Passed == (phase == 1 ? 1 : 5));
        await Next(bot, ScriptedDungeonService.SystemBroadcast, SystemBoardCastMsgNtf.Parser, c => c.ChatId == 6100002); // about to become Weak
        await Next(bot, ScriptedDungeonService.SystemBroadcast, SystemBoardCastMsgNtf.Parser, c => c.ChatId == 6100003); // Weak
        Assert.DoesNotContain(heavy[0].Buffs, b => b.ConfigId == 6101501);
        await OnLoop(() => Service<WorldInteractionService>().PutDownFromSceneActorAsync(Session(bot), a.Riders[Session(bot)]));
        Assert.Equal(0, await Interact(bot, hook, 6000014));
        await Fire(bot, 6109101, seatStop: 2.8f);
        await Until(() => whale.Hooked && a.SceneActors.Any(u => u.NpcId == 6100016));
        var marker = Assert.Single(a.SceneActors, u => u.NpcId == 6100016);
        await Next(bot, ScriptedDungeonService.SystemBroadcast, SystemBoardCastMsgNtf.Parser, c => c.ChatId == 6100005); // line secured
        await OnLoop(() => Service<WorldInteractionService>().PutDownFromSceneActorAsync(Session(bot), a.Riders[Session(bot)]));
        Assert.Equal(0, await Interact(bot, marker, 6000017));
        await Until(() => whale.Boarded && a.Room.Monsters.Any(m => !a.ScriptSpawned.Contains(m.Uid)));
        foreach (var other in bots.Skip(1)) Assert.Equal(0, await Interact(other, marker, 6000017)); // the line stays up for all
    }

    /// <summary>The stage's boss, not the units its script brings (the sky's jellyfish, the airship monsters, the elites).</summary>
    private static MonsterUnit WhaleBoss(DungeonService.Attempt a) => a.Room.Monsters.Single(m => !a.ScriptSpawned.Contains(m.Uid));

    private async Task<int> Interact(BotClient bot, SceneActorUnit actor, long interaction)
    {
        await OnLoop(() => { Session(bot).Position = new Vec3 { X = actor.X, Y = actor.Y, Z = actor.Z }; return Task.CompletedTask; });
        await bot.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq { NpcUid = actor.Uid, InteractionId = (int)interaction });
        return (await Next(bot, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result;
    }

    /// <param name="seatStop">The stop the client sends right behind the shot, this far from where the gun was taken: the
    /// seat it put the gunner on.</param>
    private async Task Fire(BotClient bot, int skill, float seatStop = 0)
    {
        var s = Session(bot);
        await OnLoop(() => { s.Combat.SkillCds.Clear(); s.Combat.SkillModeCds.Clear(); s.SkillCast = null; return Task.CompletedTask; });
        await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = skill, OpUnitId = s.Role!.Id, TargetPos = s.Position.Clone() });
        float seat = s.Position.X + seatStop;
        if (seatStop > 0)
            await bot.SendGameAsync(MsgId.Walk, new WalkReq { Pos = new Vec3 { X = seat, Y = s.Position.Y, Z = s.Position.Z }, BStop = true, SpeedRate = 1 });
        Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        // Landed before the test moves the player itself: a stop handled later would put it back at the gun.
        if (seatStop > 0) await Until(() => s.Position.X == seat);
    }

    /// <summary>Takes the boss one hit above the health that ends the phase, then swings until the run moves on.</summary>
    private async Task HitDown(BotClient bot, WhaleRun whale)
    {
        int phase = whale.Phase;
        var boss = WhaleBoss(Session(bot).DungeonAttempt!);
        Vec3 pos = null!;
        await OnLoop(() =>
        {
            Service<MonsterService>().Engage(boss, Session(bot));
            boss.Hp = boss.Template.MaxHp * (phase == 2 ? 7000 : 4000) / 10000 + 1; pos = boss.Pos;
            Session(bot).Position = pos.Clone(); // test aid: the boss may stand far from where the run arrived
            return Task.CompletedTask;
        });
        long floor = boss.Template.MaxHp * (phase == 2 ? 7000 : 4000) / 10000;
        for (int swing = 0; boss.Hp > floor; swing++)
        {
            Assert.True(swing < 20, "the basic attack never landed");
            await OnLoop(() => { Session(bot).Combat.SkillCds.Clear(); Session(bot).Combat.SkillModeCds.Clear(); Session(bot).SkillCast = null; return Task.CompletedTask; });
            await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = boss.Uid });
            int result = (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result;
            Assert.True(result == 0, $"swing {swing}: {result}, boss {boss.Hp}/{floor}, phase {whale.Phase}");
            await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.Dsts.Any(d => d.DstID == boss.Uid));
        }
        await Until(() => whale.Phase != phase);
        Assert.True(boss.Hp > 0);
    }

    /// <summary>Puts the player in a region of the scene, where the run's watch finds it.</summary>
    private async Task At(BotClient bot, long scene, long region)
    {
        var r = Service<DungeonCatalog>().Map(scene)!.Regions[region];
        await OnLoop(() => { Session(bot).Position = new Vec3 { X = r.X, Y = r.Y, Z = r.Z }; return Task.CompletedTask; });
    }

    private static Task Until(Func<bool> condition) => DeliveredAsync(condition, "the run did not get there");
}
