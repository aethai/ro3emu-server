using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Server;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;
using Ro3Emu.Bot;

namespace Ro3Emu.Tests;

/// <summary>
/// Scripted story scenes (Reconstructed/scripted-scenes.json, DungeonService.Scripted): each scene is
/// entered, played through the events its client sends (32700 on the scene actors, walks into server regions, 84011
/// at a story's end), settles as a clear, and the clear counts for its story step so the next one is offered.
/// </summary>
public sealed partial class DungeonTests
{
    public static TheoryData<long> ScriptedScenes() => [.. new ReconstructedDungeons(
        Options.Create(new ServerOptions())).AllScripted.Select(s => s.Scene).Order()];

    [ClientDataTheory]
    [MemberData(nameof(ScriptedScenes))]
    public void AScriptedSceneResolvesToOneStepPerConfiguredStageAgainstTheClientData(long scene)
    {
        var scripted = Service<ReconstructedDungeons>().Scripted(scene)!;
        var plan = Service<DungeonCatalog>().Resolve(new EnterDungeonReq { SceneEntry = scene });
        Assert.NotNull(plan); // every actor, point, region, buff, plot, interaction and message resolved
        Assert.Equal(scripted.Steps.Count, plan.Waves.Count);
        // A step's fight spawns client-known monsters at its points; a step without one spawns nothing.
        Assert.Equal(scripted.Steps.Select(s => s.Fight.Select(f => f.NpcId)), plan.Waves.Select(w => w.Spawns.Select(s => s.NpcId)));
        Assert.Equal(scripted.Steps, plan.Waves.Select(w => w.Step!));
        // The tracker walks the scene's configured DungeonQuestConfig quests in order, each of them but the unplayed.
        var quests = Service<GameData>().Table("DungeonQuestConfig").Values
            .Where(q => GameData.Int(q, "_iDungeonID") == scene).Select(q => (int)GameData.Int(q, "_iQuestID"))
            .Where(q => !scripted.Unplayed.Contains(q)).Order();
        Assert.Equal(quests, plan.Waves.Select(w => w.Quest).Distinct());
        Assert.Equal(plan.Waves.Select(w => w.Quest).Order(), plan.Waves.Select(w => w.Quest));
    }

    // The chitchat's bubble is still being read when it completes the step: the crew stays for the step's hold (13 s,
    // 1.3 s at the tests' pace) instead of leaving with the same tick.
    [ClientDataFact]
    public async Task TheAirshipCrewStaysWhileTheLastChitchatBubbleIsRead()
    {
        const long scene = 1000501;
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10;
        await using var alice = await InWorld("Alice");
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        var started = System.Diagnostics.Stopwatch.StartNew();
        await Gm(alice, "!actors use"); // a bubble completes the step
        Assert.Equal(1, Session(alice).DungeonAttempt!.Wave + 1);
        await Stage(alice, 2, quest: 2);
        Assert.True(started.ElapsedMilliseconds >= 1000, $"the next step came after {started.ElapsedMilliseconds} ms");
    }

    /// <summary>The stage 2 of the airship with the cannon the player stands by, and its ships.</summary>
    private async Task<(BotClient Alice, SceneActorUnit Cannon, IReadOnlyList<MonsterUnit> Ships)> AtTheCannons()
    {
        var alice = await InWorld("Alice");
        await Gm(alice, "!lvl 99");
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = 1000501 }));
        long instance = await Load(alice, 1000501);
        await Stage(alice, 1, quest: 1);
        await Gm(alice, "!actors use"); // the chitchat
        await Stage(alice, 2, quest: 2);
        var cannons = await ActorsIn(alice, 3, a => a.NpcId == 5300022);
        var ships = await WaveIn(instance, 3);
        await Gm(alice, "!actors 5300022");
        return (alice, cannons[0], ships);
    }

    // The enemy ships fly 70 to 130 m off the deck, past the server's 60 m view radius: the client must be told of them, or
    // its cannon has nothing to aim at and its player sees an empty sky (two reports on v1.0.28). They start on their
    // patrols (the first point of 97, 95 and 96) and stay out of the battle, so the player does not pull them to the deck.
    [ClientDataFact]
    public async Task TheAirshipsEnemyShipsAreShownFarOffOnTheirPatrols()
    {
        var (alice, _, ships) = await AtTheCannons();
        await using (alice)
        {
            Assert.Equal([5300015, 5300053, 5300053], ships.Select(m => m.Template.NpcId).Order());
            Assert.All(ships, ship =>
            {
                Assert.Contains(Session(alice), ship.Viewers);
                Assert.True(ship.StaysOutOfBattle);
                Assert.True(ship.Y < 228, $"a ship flies below the deck, this one at {ship.Y}");
            });
            var map = Service<WorldData>().Map(1000501)!;
            long[] patrols = [97, 95, 96];
            var ends = patrols.Select(p => map.PatrolPaths[p][^1]).ToArray();
            Assert.All(ships, ship => Assert.Contains(ends, end => MathF.Abs(end.X - ship.X) < 0.01f && MathF.Abs(end.Z - ship.Z) < 0.01f));
        }
    }

    // The client's own cannon (GameplayStatusConfig 12, GamePlayStatusExtraConfig[12]): 32702 with the cannon's uid seats the
    // player, its fire button casts 5353001 at what the crosshair names in targetsId, the ordinary damage sinks the ship, the
    // tracker counts the ships, the leave button (28) gets off, and the end of the stage puts down whoever still sits there.
    [ClientDataFact]
    public async Task TheAirshipCannonIsTheClientsOwnGameplay()
    {
        var (alice, cannon, ships) = await AtTheCannons();
        await using (alice)
        {
            Assert.Equal(0, await Interact(alice, cannon, 5300006));
            var seated = await Next(alice, WorldInteractionService.Change, InteractChangeNtf.Parser, n => n.Uid == Session(alice).Role!.Id);
            Assert.Equal(InteractInfo.Types.EState.UpperCannon, seated.DataInfo.EType);
            Assert.Equal(12, seated.DataInfo.StateId);
            Assert.Equal(5300006, seated.DataInfo.InteractConfigId);
            Assert.Equal(cannon.Uid, seated.DataInfo.UpperCannonInfo.CannonGuId);

            // The leave button, and on again.
            await alice.SendGameAsync(WorldInteractionService.Action, new UseInteractActionReq { ButtonId = 28 });
            Assert.Equal(0, (await Next(alice, WorldInteractionService.Action, UseInteractActionRes.Parser)).Result);
            Assert.Equal(InteractInfo.Types.EState.Idle,
                (await Next(alice, WorldInteractionService.Change, InteractChangeNtf.Parser)).DataInfo.EType);
            Assert.Equal(0, await Interact(alice, cannon, 5300006));
            await Next(alice, WorldInteractionService.Change, InteractChangeNtf.Parser, n => n.DataInfo.EType == InteractInfo.Types.EState.UpperCannon);

            // A shot past everything answers and hits nothing; the skill is the gunner's, not learned.
            long role = Session(alice).Role!.Id;
            await OnLoop(() => { Session(alice).Combat.SkillCds.Clear(); Session(alice).Combat.SkillModeCds.Clear(); return Task.CompletedTask; });
            await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 5353001, OpUnitId = role, TargetPos = new Vec3 { X = 300, Y = 240, Z = 450 } });
            Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            Assert.All(ships, ship => Assert.Equal(ship.Template.MaxHp, ship.Hp));

            // Every ship by its own name, as the crosshair sends it: the shot's ordinary damage, then the shot that sinks it (it
            // takes about a dozen at the row's flat 3000 + 500 a shot and 500 ms, too long to wait for here). The tracker counts the ships.
            async Task Fire(MonsterUnit ship)
            {
                await OnLoop(() => { Session(alice).Combat.SkillCds.Clear(); Session(alice).Combat.SkillModeCds.Clear(); Session(alice).SkillCast = null; return Task.CompletedTask; });
                await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 5353001, OpUnitId = role, TargetsId = { ship.Uid }, TargetPos = ship.Pos });
                Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            }
            for (int sunk = 0; sunk < ships.Count; sunk++)
            {
                var ship = ships[sunk];
                await Fire(ship);
                await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 5353001);
                for (int i = 0; i < 100 && ship.Hp == ship.Template.MaxHp; i++) await Task.Delay(20);
                Assert.True(ship.Hp < ship.Template.MaxHp && ship.Hp > 0, $"ship {ship.Template.NpcId}: {ship.Hp} of {ship.Template.MaxHp} after a shot");
                await OnLoop(() => { ship.Hp = 1; return Task.CompletedTask; });
                await Fire(ship);
                int done = sunk + 1;
                var goal = await Next(alice, DungeonService.BaseInfo, DungeonBaseInfoNotify.Parser,
                    n => n.Stage == 2 && n.Vars.Any(v => v.VarId == 10003 && v.Vi64.Count == 2 && v.Vi64[0] == done));
                Assert.Equal(ships.Count, goal.Vars.First(v => v.VarId == 10003).Vi64[1]);
            }
            await Stage(alice, 3, quest: 3); // the boarding
            await Next(alice, WorldInteractionService.Change, InteractChangeNtf.Parser, n => n.DataInfo.EType == InteractInfo.Types.EState.Idle);
        }
    }

    // Moonlight Flower's hide-and-seek (inferred): standing in the open is found and the game starts over; a darkness
    // point passes a round and is searched, so hiding there again is found; another side of the room wins the second round.
    [ClientDataFact]
    public async Task MoonlightFlowersHideAndSeekIsWonByHidingInTwoPlaces()
    {
        const long scene = 3120802;
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10;
        await using var alice = await InWorld("Alice");
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        var seeker = Assert.Single(await ActorsIn(alice, 1));
        Assert.Equal(400097, seeker.NpcId);
        var map = Service<WorldData>().Map(scene)!;
        Task Hide(long point) => Gm(alice, FormattableString.Invariant($"!actors walk {map.Points[point].X} {map.Points[point].Z}"));
        Task<SystemBoardCastMsgNtf> Says(int chat) => Next(alice, 1022, SystemBoardCastMsgNtf.Parser, m => m.ChatId == chat);

        // Her opening bubbles over her own head, then the first round in the open: found.
        Assert.Equal(seeker.Uid, (await Says(5310011)).PlayerId);
        await Says(5310005); // "I'm about to catch you!"
        await Says(5310010); // the countdown tip
        await Says(5310014); // "You're no good at hide-and-seek!"
        // In the south-west darkness: the round passes; staying there is found, the place having been searched.
        await Hide(67);
        await Says(5310006); // "Play with me a little longer!"
        await Says(5310014);
        // The game started over: the same place passes round one again, the south-east corner wins round two.
        await Says(5310006);
        await Hide(78);
        await Says(5310007); // "I had a great time~"
        Assert.Equal((DungeonRes)1, (await Next(alice, DungeonService.Result, DungeonResNotify.Parser)).Res);
    }

    // The story Pharaoh's Cleansing Light (inferred): the raid's tip, then his strongest skill on whoever stands outside the
    // Pyramid's shadow.
    [ClientDataFact]
    public async Task ThePharaohsCleansingLightHitsWhoeverIsNotBehindThePyramid()
    {
        const long scene = 3120702;
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10;
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!lvl 99");
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        long instance = await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        var pyramid = Assert.Single(await ActorsIn(alice, 1, a => a.NpcId == 5300011));
        var point = Service<WorldData>().Map(scene)!.Points[20];
        Assert.Equal((point.X + 6, point.Z + 7), (pyramid.X, pyramid.Z)); // beside Pharaoh's point, no point of its own
        var pharaoh = await BossIn(instance, 5300010);
        long me = Session(alice).Role!.Id;
        await Next(alice, 1022, SystemBoardCastMsgNtf.Parser, m => m.ChatId == 4370002); // "hide behind the Pyramid!"
        var hit = await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser, h => h.SkillId == 5340301 && h.Dsts.Any(d => d.DstID == me));
        Assert.Equal(pharaoh.Uid, hit.SrcID);
    }

    [Theory]
    [InlineData(0f, 7f, true)] // straight behind the cover
    [InlineData(1.4f, 8f, true)] // within the shadow's width
    [InlineData(2f, 8f, false)] // beside it
    [InlineData(0f, 3f, false)] // in front of it
    [InlineData(0f, 12f, false)] // past the shadow's depth
    public void ThePyramidsShadowLiesBehindItAsSeenFromTheBoss(float x, float z, bool sheltered)
    {
        var shelter = new ReconstructedDungeons.Shelter(0, 0, 0, 0, 20000, 4000, 1.5f, 6);
        Assert.Equal(sheltered, DungeonService.Sheltered(0, 0, 0, 5, x, z, shelter));
    }

    [ClientDataFact]
    public async Task TheVortexScenePlaysFromTheCorridorThroughTheJumpToTheEndOfThePassage()
    {
        const long scene = 1000201;
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!quest accept 10104290"); // Enter the Ant Queen's Nest: [101018, 1000201, 1]
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        long instance = await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        var bobo = Assert.Single(await ActorsIn(alice, 1));
        Assert.Equal((5300027, 1), (bobo.NpcId, bobo.EntityType)); // Bobo, a monster-type unit the client creates

        // Explore ahead: the corridor region 25 (where guide point 24 ends) is the server's to notice.
        var map = Service<WorldData>().Map(scene)!;
        await WalkInto(alice, map.Regions[25]);
        await Stage(alice, 2, quest: 2);
        var vortex = Assert.Single(await ActorsIn(alice, 1, a => a.NpcId == 5300030));
        Assert.DoesNotContain(await ActorsIn(alice, 1), a => a.NpcId == 5300027); // Bobo was sucked in

        // Jump into the vortex: the client's auto interaction 5300030 in range; then the passage below.
        Assert.Equal(ErrorCodes.NpcTooFar, await Interact(alice, vortex, 5300030)); // not from the corridor's far end
        await Beside(alice, vortex.X, vortex.Y, vortex.Z);
        Assert.Equal(0, await Interact(alice, vortex, 5300030));
        await Stage(alice, 3, quest: 3);
        var top = map.Points[21];
        Assert.True(MonsterService.Distance(Session(alice).Position.X, Session(alice).Position.Z, top.X, top.Z) < 1,
            "the jump lands at point 21, the top of the passage");
        await ActorsIn(alice, 0); // nothing is shown now

        // The passage is the client's own steerable slide (DungeonService.Slide): its speed, camera and state 1 in 31018,
        // and the step's buff (the speed lines).
        var slide = Service<ReconstructedDungeons>().Scripted(scene)!.Steps[2].Slide!;
        var on = await Next(alice, WorldCoreService.CustomChange, CustomDataChange.Parser, m => m.CustomDatas.Any(
            d => d.Id == DungeonService.SlideStateData && d.CustomParam.LongParam == 1));
        Assert.Equal(Session(alice).Role!.Id, on.EntityId);
        Assert.True(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(DungeonService.Sliding(Session(alice))
            && Session(alice).Buffs.Any(b => b.ConfigId == slide.Buff))));

        await WalkInto(alice, map.Regions[22]); // the bottom of the passage
        await Next(alice, WorldCoreService.CustomChange, CustomDataChange.Parser, m => m.CustomDatas.Any(
            d => d.Id == DungeonService.SlideStateData && d.CustomParam.LongParam == 0)); // the checkpoint ends the slide
        var result = await Next(alice, DungeonService.Result, DungeonResNotify.Parser);
        Assert.Equal((DungeonRes)1, result.Res);
        await StoryMovesOn(alice, 10104290, 10104300);
        Assert.DoesNotContain(Service<World>().AllUnits(), u => u.InstanceId == instance);

        // 1000301 continues 1000201 (_iSameDupLoadingType 2): the server moves the player on into the Deniro's scene,
        // instead of leaving them at the bottom of the dark passage with nothing happening.
        Assert.Equal(0, (await Next(alice, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        await Load(alice, 1000301);
        await Stage(alice, 1, quest: 1);
    }

    // Issue #181: a player inside the vortex's region 20 before the client's auto interaction came had step 2 done, the
    // vortex gone and the interaction refused (801), so the client never jumped. Only the interaction ends the step now.
    [ClientDataFact]
    public async Task OnlyTheVortexInteractionEndsTheJumpStepAndALateOneIsNotRefused()
    {
        const long scene = 1000201;
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!quest accept 10104290");
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        var map = Service<WorldData>().Map(scene)!;
        await WalkInto(alice, map.Regions[25]);
        await Stage(alice, 2, quest: 2);
        var vortex = Assert.Single(await ActorsIn(alice, 1, a => a.NpcId == 5300030));

        await WalkInto(alice, map.Regions[20]); // in the vortex: the step waits for its interaction
        Assert.Equal(1, await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Session(alice).DungeonAttempt!.Wave)));
        Assert.Equal(0, await Interact(alice, vortex, 5300030));
        await Stage(alice, 3, quest: 3);
        // A second (late) auto interaction on the vortex the step took away is answered, not refused with 801.
        Assert.Equal(0, await Interact(alice, vortex, 5300030));
    }

    private async Task SeatedOnTheDeniroAsync(BotClient alice, SceneActorUnit actor, int interaction, bool exitByButton)
    {
        long me = Session(alice).Role!.Id;
        Assert.Equal(0, await Interact(alice, actor, interaction));
        var seat = await Next(alice, WorldInteractionService.Change, InteractChangeNtf.Parser,
            m => m.Uid == me && m.DataInfo.EType != InteractInfo.Types.EState.Idle);
        Assert.Equal((InteractInfo.Types.EState.Vehicle, interaction, actor.Uid),
            (seat.DataInfo.EType, seat.DataInfo.InteractConfigId, (long)seat.DataInfo.ActiveObjId));
        Assert.Equal(9, (await Next(alice, WorldInteractionService.Change3C, Change3CNtf.Parser)).CfgId); // VehicleSeatConfig 5300005
        if (exitByButton)
        {
            // An old put-down (another ride's token) leaves the seat alone.
            await Service<GameLoop>().InvokeAsync(() => Service<WorldInteractionService>().PutDownFromSceneActorAsync(Session(alice), -1));
            Assert.True(Service<WorldInteractionService>().IsSeatedOnSceneActor(Session(alice)));
            // The ride holds its rider until the end region: the client's own exit button is refused.
            await alice.SendGameAsync(WorldInteractionService.Action, new UseInteractActionReq { ButtonId = 26 });
            Assert.Equal(ErrorCodes.NpcParameter, (await Next(alice, WorldInteractionService.Action, UseInteractActionRes.Parser)).Result);
            Assert.True(Service<WorldInteractionService>().IsSeatedOnSceneActor(Session(alice)));
        }
        // The Deniro stands where it parked, so its rider drives it at once: a walk report into the end region puts them down.
        await Until(() => Session(alice).DungeonAttempt?.Driving != null, "the drive to the end region");
        Assert.True(Service<WorldInteractionService>().IsSeatedOnSceneActor(Session(alice)));
        // One drive ends inside the region, the other crosses it between two reports: the leg is tested for a seated driver too.
        var end = Service<WorldData>().Map(1000301)!.Regions[31];
        if (exitByButton) await WalkAcross(alice, end);
        else await WalkInto(alice, end);
        var down = await Next(alice, WorldInteractionService.Change, InteractChangeNtf.Parser,
            m => m.Uid == me && m.DataInfo.EType == InteractInfo.Types.EState.Idle);
        Assert.False(down.Interrupt); // put down, not interrupted by leaving
    }

    // After the feeding the Deniro walks guide 35 to Bobo's place by itself and is shown again where it parked. The ride
    // (5300005, a vehicle gameplay status) then seats the player on it as its driver (inferred, play-tested) and holds them
    // until the end region, even when the client's own exit button asks (VehicleSeatConfig 5300005 _kGameplayBtnId 26).
    [ClientDataTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheDeniroSceneOpensOneInteractionPerStepUntilTheRideToTheDepths(bool exitByButton)
    {
        const long scene = 1000301;
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10; // the ride lasts about 28 s at full pace
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!quest accept 10104300"); // Explore the Ant Queen's Nest: [101018, 1000301, 1]
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        var actors = await ActorsWhen(alice, shown => shown.Count == 2 && shown.Any(a => a.Buffs.Count > 0));
        var bobo = actors.Single(a => a.NpcId == 5300041);
        var deniro = actors.Single(a => a.NpcId == 5300005);
        // Bobo carries buff group 53014, the NPC condition of 'Rescue Bobo'; the Deniro carries nothing yet.
        Assert.Equal([5301401], bobo.Buffs.Select(b => b.ConfigId));
        Assert.Empty(deniro.Buffs);
        // ActorsWhen reads the server's state; the view that shows it to the client is still on its way.
        IEnumerable<EntityBase> BoboSeen() => alice.Inbox.Snapshot().Where(e => e.IsGame(GameAoiSink.SyncAoiView))
            .SelectMany(e => AoIViewChangeData.Parser.ParseFrom(e.Body).Bases).Where(b => b.Uuid == (ulong)bobo.Uid);
        await Until(() => BoboSeen().Any(), "Bobo in the client's view");
        var seen = BoboSeen().Last();
        Assert.Equal((5300041UL, 1, 5301401), (seen.EntityTemplateID, seen.EntityType, seen.BuffData.AddBuffs.Single().ConfigId));

        await Beside(alice, deniro.X, deniro.Y, deniro.Z);
        Assert.Equal(0, await Interact(alice, deniro, 5300005)); // the Deniro's own ride, not this step's event
        Assert.False(Service<WorldInteractionService>().IsSeatedOnSceneActor(Session(alice))); // ...so it seats nobody
        Assert.Equal(1, Session(alice).DungeonAttempt!.Wave + 1);
        Assert.Equal(ErrorCodes.NpcParameter, await Interact(alice, deniro, 5300028)); // not one of the Deniro's

        (int Npc, int Interaction, int Buff, int Quest)[] chain =
        [
            (5300041, 5300028, 5301401, 1), // help Bobo up
            (5300055, 5300010, 5365201, 3), // collect the fluorescent substance
            (5300005, 5300009, 5365301, 4), // feed the Deniro: it then walks off by itself and parks
            (5300005, 5300005, 5365401, 5), // ride to the depths
        ];
        (float X, float Z)? parked = null; // where the Deniro parked (the unit itself drives off later)
        for (int step = 0; step < chain.Length; step++)
        {
            if (step > 0) await Stage(alice, step + 1, quest: chain[step].Quest); // the first one was awaited above
            var (npc, buff) = (chain[step].Npc, chain[step].Buff);
            // exactly one interaction is open: the actor of this step carries its buff, no other actor carries one
            var shown = await ActorsWhen(alice, all => all.Count == (step == 1 ? 3 : 2) && all.Count(a => a.Buffs.Count > 0) == 1
                && all.Any(a => a.NpcId == npc && a.Buffs.Select(b => b.ConfigId).SequenceEqual([buff])));
            var actor = shown.Single(a => a.NpcId == npc);
            Assert.All(shown.Where(a => a != actor), a => Assert.Empty(a.Buffs));
            if (step == 2)
                // The kept Deniro got its buff in place (31104), without leaving and re-entering the view.
                await Next(alice, BuffService.BuffUpdate, BuffUpdateNotify.Parser,
                    n => n.UnitId == actor.Uid && n.Buffs.Any(b => b.ConfigId == 5365301));
            if (step == 3)
            {
                // The Deniro walked off alone, offered nothing on its way, and is shown again where it parked (a new uid).
                Assert.NotEqual(deniro.Uid, actor.Uid);
                parked = (actor.X, actor.Z);
            }
            await Beside(alice, actor.X, actor.Y, actor.Z);
            // The reverse dungeon's client reports the NPC's place (31089) before each interaction (LC_DAL_Interact.SyncNpcPos).
            await alice.SendGameAsync(WorldCoreService.TeleportObject, new ClientTeleportObject
            { TargetUid = actor.Uid, TargetPos = new Vec3 { X = actor.X, Y = actor.Y, Z = actor.Z } });
            if (step != 3)
            {
                Assert.Equal(0, await Interact(alice, actor, chain[step].Interaction));
                // Only the ride has a vehicle status: the other interactions seat nobody.
                Assert.False(Service<WorldInteractionService>().IsSeatedOnSceneActor(Session(alice)));
                continue;
            }
            await SeatedOnTheDeniroAsync(alice, actor, chain[step].Interaction, exitByButton);
        }
        // ... and gets no error tip for it.
        Assert.DoesNotContain(alice.Inbox.Snapshot(), e => e.IsGame(99999)
            && APIErrorMsg.Parser.ParseFrom(e.Body).OriginMsgId == WorldCoreService.TeleportObject);
        var result = await Next(alice, DungeonService.Result, DungeonResNotify.Parser);
        Assert.Equal((DungeonRes)1, result.Res);
        // Each step shows only its own guide routes (guides.routes), in the 30404 var change as it begins: the Deniro's own
        // walk (35) is not drawn, and the riding route (36) only from where it parked.
        long[][] guides = [[26], [34], [], [36]];
        var shownRoutes = alice.Inbox.Snapshot().Where(e => e.IsGame(DungeonService.Event)).Select(e => DungeonEventNotify.Parser.ParseFrom(e.Body))
            .Where(n => n.Vars.Any(v => v.VarId == DungeonService.GuideWayVar)).ToList();
        for (int stage = 2; stage <= guides.Length; stage++)
            Assert.Contains(shownRoutes, n => n.StageNum == stage
                && n.Vars.Single(v => v.VarId == DungeonService.GuideWayVar).Vi64.SequenceEqual(guides[stage - 1]));
        // The walk (inferred): the server led the Deniro along guide 35 at 150% of its speed (attribute 113, which the client
        // moves it at), alone: nobody sits on it, so it is a normal walk.
        var route = Service<WorldData>().Map(scene)!.GuidePaths[35];
        Assert.Contains(alice.Inbox.Snapshot().Where(e => e.IsGame(CombatService.AoiAttrChange)).Select(e => AOIAttrChange.Parser.ParseFrom(e.Body)),
            c => c.EntityUuid == (ulong)deniro.Uid && c.Property.Any(p => p.Idx == 113 && p.Data == 788)); // 525 cm/s * 1.5
        var carrierMoves = alice.Inbox.Snapshot().Where(e => e.IsGame(GameAoiSink.MovementChange))
            .Select(e => MovementChangeNtf.Parser.ParseFrom(e.Body)).Where(m => m.Uid == deniro.Uid && m.MovementInfo?.Pos != null).ToList();
        Assert.NotEmpty(carrierMoves);
        Assert.All(carrierMoves, m => Assert.Equal(MovementTransitionType.MoveTransNormal, m.TransType));
        // It parked at the end of the route (Alice stays at the start, so only the first legs reach her view).
        Assert.NotNull(parked);
        Assert.True(MonsterService.Distance(parked.Value.X, parked.Value.Z, route[^1].X, route[^1].Z) < 1.5f);
        var end = Service<WorldData>().Map(scene)!.Points[31]; // the ride ends in the end region
        Assert.True(MonsterService.Distance(Session(alice).Position.X, Session(alice).Position.Z, end.X, end.Z) < 1);
        await StoryMovesOn(alice, 10104300, 10104310);

        // The next quest stays hidden in this scene (no _iDungeonID), so the server moves the player on into 1000401.
        Assert.Equal(0, (await Next(alice, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        await Load(alice, 1000401);
    }

    /// <summary>A ride's steps run on the loop of its scene: while the Deniro walks off, the other maps' loops run on.</summary>
    [ClientDataFact]
    public async Task WithThreadsARideParksNoMapLoop()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        (_mapLoops, _threads) = (4, true);
        await InitializeAsync();
        const long scene = 1000301;
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10;
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!quest accept 10104300");
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        foreach (var (npc, interaction) in new[] { (5300041, 5300028), (5300055, 5300010) })
        {
            var actor = await Offered(alice, npc);
            await Beside(alice, actor.X, actor.Y, actor.Z);
            Assert.Equal(0, await Interact(alice, actor, interaction));
        }
        var deniro = await Offered(alice, 5300005);
        await Beside(alice, deniro.X, deniro.Y, deniro.Z);
        long Parks() => System.Text.Json.JsonSerializer.SerializeToElement(Service<GameLoop>().ParkStats).GetProperty("parks").GetInt64();
        long before = Parks();
        Assert.Equal(0, await Interact(alice, deniro, 5300009)); // fed, it walks off by itself
        await Stage(alice, 4, quest: 5); // it parked; waiting on the packet, as asking the server would park the loops itself
        long parked = Parks() - before;
        Assert.True(parked <= 2, $"{parked} parks in a ride");
    }

    private async Task<SceneActorUnit> Offered(BotClient bot, int npc) =>
        (await ActorsWhen(bot, all => all.Any(a => a.NpcId == npc && a.Buffs.Count > 0))).Single(a => a.NpcId == npc);

    // After Maya's nest the story goes on on the field (10104320 tracks map 10540), and its quest stays hidden in the scene.
    [ClientDataFact]
    public async Task MayasNestReturnsThePlayerToTheFieldAfterItsClear()
    {
        const long scene = 1000401;
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!lvl 99");
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        long instance = await Load(alice, scene);
        using var left = alice.Inbox.Expect(e => e.IsGame(DungeonService.Leave));
        var plan = Session(alice).DungeonAttempt!.Plan;
        for (int wave = 0; wave < plan.Waves.Count; wave++)
        {
            var step = plan.Waves[wave].Step!;
            var begun = await Stage(alice, wave + 1, quest: step.Quest);
            Assert.Equal([0L, 1L], begun.Vars.Single(v => v.VarId == 10003).Vi64); // a new step starts at (0/1)
            await ActorsIn(alice, step.Actors.Count);
            if (plan.Waves[wave].Spawns.Count > 0)
                foreach (var monster in await WaveIn(instance, plan.Waves[wave].Spawns.Count)) await Kill(alice, monster);
            if (step.Complete.Count > 0)
            {
                await Gm(alice, "!actors use");
                // "Open the treasured chest" reads (1/1) once it is open, and so does each step before it.
                await Next(alice, DungeonService.BaseInfo, DungeonBaseInfoNotify.Parser,
                    n => n.Vars.SingleOrDefault(v => v.VarId == 10003)?.Vi64 is [var done, var total] && done == total);
            }
        }
        Assert.Equal((DungeonRes)1, (await Next(alice, DungeonService.Result, DungeonResNotify.Parser)).Res);
        // Each step shows only its own guide route (guides.routes): 25 leads to the egg of the Professor, 33 from there to the chest.
        long[][] guides = [[], [25], [25], [], [33]];
        var shownRoutes = alice.Inbox.Snapshot().Where(e => e.IsGame(DungeonService.Event)).Select(e => DungeonEventNotify.Parser.ParseFrom(e.Body))
            .Where(n => n.Vars.Any(v => v.VarId == DungeonService.GuideWayVar)).ToList();
        for (int stage = 1; stage <= guides.Length; stage++)
            Assert.Contains(shownRoutes, n => n.StageNum == stage
                && n.Vars.Single(v => v.VarId == DungeonService.GuideWayVar).Vi64.SequenceEqual(guides[stage - 1]));
        var leave = await left.WaitAsync(TimeSpan.FromSeconds(DungeonService.PlaneExitSeconds + 10));
        Assert.Equal(0, LeaveDungeonRsp.Parser.ParseFrom(leave.Body).Result);
    }

    /// <summary>
    /// A dungeon is its room's map loop's (stage E1.5): a story's end that finishes the room's step, a death and its
    /// revive take the sender's role there, never the realm from the map loop.
    /// </summary>
    [ClientDataFact]
    public async Task AStoryAndAReviveInADungeonStayOnTheRoomsLoop()
    {
        await _app.StopAsync(); await _app.DisposeAsync();
        _mapLoops = 2;
        await InitializeAsync();
        const long scene = 3120402;
        // The room revives at once on a click (as 33 ordinary scenes export it), so the 31013 revives.
        ChangeRow("DungeonConfig", scene.ToString(System.Globalization.CultureInfo.InvariantCulture), row =>
        {
            row["_iReviveTrigger"] = 0;
            row["_kTriggerParm"] = System.Text.Json.Nodes.JsonNode.Parse("[[0]]");
        });
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!quest accept 10106270");
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        await Story(alice, 140010);
        await ActorsIn(alice, 0);
        var shards = Service<LoopShards>();
        await OnLoop(() =>
        {
            Assert.NotEqual(LoopShards.World, shards.ShardOf(Session(alice)));
            shards.Reset();
            return Task.CompletedTask;
        });
        await PlotEnd(alice, 140010);
        await Stage(alice, 2, quest: 1);
        await OnLoop(async () =>
        {
            var dead = Session(alice);
            dead.Dead = true;
            await Service<CombatService>().PlayerDied.InvokeAsync(dead);
        });
        await Next(alice, DungeonService.ReviveInfo, SyncClientPlayerReviveInfoNtf.Parser, info => info.BDead);
        await alice.SendGameAsync(CombatService.Relive, new EntityReliveReq());
        Assert.Equal(0, (await Next(alice, CombatService.Relive, EntityReliveAck.Parser)).Result);
        Assert.False(Session(alice).Dead);
        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(shards.Snapshot(400));
        Assert.Equal(2, snapshot.GetProperty("mapLoops").GetInt32());
        Assert.DoesNotContain(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"),
            o => o.Contains("dispatcher/", StringComparison.Ordinal));
    }

    [ClientDataFact]
    public async Task LouiesGamePlaysItsStoriesAndOnlyKatiesBellWins()
    {
        const long scene = 3120402;
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!quest accept 10106270"); // The Mysterious Thief Gang: [101018, 3120402, 1]
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        // The intro story: dungeon var 100020016 [140010] in a var-change event, never in the 30401 snapshot.
        await Story(alice, 140010);
        await ActorsIn(alice, 0); // nothing is shown now
        await PlotEnd(alice, 140010);

        await Stage(alice, 2, quest: 1);
        // A step waiting for its story finishes for the whole room, still under the sender's role (stage E1.5).
        var loop = Service<GameLoop>();
        var owners = System.Text.Json.JsonSerializer.SerializeToNode(await loop.InvokeAsync(() => Task.FromResult(loop.Owners!.Snapshot())))!;
        Assert.False(owners["realmByOrigin"]!.AsObject().ContainsKey("dispatcher/84011"));
        var actors = await ActorsIn(alice, 6);
        Assert.Equal(3, actors.Count(a => a.NpcId == 400137)); // the bells
        var katie = actors.Single(a => a.NpcId == 400134);
        var wrong = actors.Single(a => a.NpcId == 400135);
        Assert.Equal(2, katie.EntityType); // TriggerNpcInteract looks the ring up as an NPC by its config id
        // Walking up opens the ring's dialogue (auto interaction 20003001, answered so the client runs action 53).
        await Beside(alice, wrong.X, wrong.Y, wrong.Z);
        Assert.Equal(0, await Interact(alice, wrong, 20004001));
        Assert.Equal(0, await Interact(alice, wrong, 5300041)); // 'Choose this one!': message 12, a wrong guess
        await Task.Delay(200);
        Assert.Equal(2, Session(alice).DungeonAttempt!.Wave + 1); // the game goes on
        await Beside(alice, katie.X, katie.Y, katie.Z);
        Assert.Equal(0, await Interact(alice, katie, 20003001));
        Assert.Equal(2, Session(alice).DungeonAttempt!.Wave + 1); // opening the dialogue is not choosing
        Assert.Equal(0, await Interact(alice, katie, 5300040)); // message 11: Katie found

        var reveal = await Stage(alice, 3, quest: 1);
        Assert.Equal([1L, 1L], reveal.Vars.Single(v => v.VarId == 10003).Vi64); // the game's goal shows (1/1)
        await Story(alice, 140020);
        await ActorsIn(alice, 0); // nothing is shown now
        await PlotEnd(alice, 140020);

        await Stage(alice, 4, quest: 2);
        var device = Assert.Single(await ActorsIn(alice, 1));
        Assert.Equal((400046, 37L), (device.NpcId, device.Point));
        var instrument = Service<WorldData>().Map(scene)!.Points[37];
        await WalkTo(alice, instrument.X + 6, instrument.Y, instrument.Z); // not yet within its 4 m
        await Task.Delay(200);
        Assert.False(Session(alice).DungeonAttempt!.Settled);
        await WalkTo(alice, instrument.X + 1, instrument.Y, instrument.Z);
        var result = await Next(alice, DungeonService.Result, DungeonResNotify.Parser);
        Assert.Equal((DungeonRes)1, result.Res);
        await StoryMovesOn(alice, 10106270, 10106280);
        Assert.DoesNotContain(alice.Inbox.Snapshot().Where(e => e.IsGame(DungeonService.BaseInfo))
            .SelectMany(e => DungeonBaseInfoNotify.Parser.ParseFrom(e.Body).Vars), v => v.VarId == DungeonService.StoryVar);
    }

    [ClientDataFact]
    public async Task MoonlightFlowersGameEndsWhenThePlayerHidesAwayFromTheOpenCentre()
    {
        const long scene = 3120802;
        await using var alice = await InWorld("Alice");
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10; // the hide-and-seek rounds, shortened
        await Gm(alice, "!quest accept 205110"); // Falling into a Trap: [101018, 3120802, 1]
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        var stage = await Stage(alice, 1, quest: 1);
        Assert.Equal([0L, 1L], stage.Vars.Single(v => v.VarId == 10003).Vi64); // 'Hide in the darkness' (0/1)
        var flower = Assert.Single(await ActorsIn(alice, 1));
        Assert.Equal((400097, 1, 26L), (flower.NpcId, flower.EntityType, flower.Point)); // turned away, counting

        // The open centre and Moonlight Flower's side are not hiding places: the game goes on (walking there never ends it).
        var map = Service<WorldData>().Map(scene)!;
        var born = map.Points[22];
        await WalkTo(alice, born.X, born.Y, born.Z);
        await WalkTo(alice, flower.X + 2, flower.Y, flower.Z);
        var hide = map.Points[107]; // group 27, west of the born point
        await WalkTo(alice, hide.X, hide.Y, hide.Z + 4); // not yet within its 3 m
        await Task.Delay(200);
        Assert.False(Session(alice).DungeonAttempt!.Settled);

        // Hidden in the west darkness for a round, then on the far side of the room for the second.
        await WalkTo(alice, hide.X, hide.Y, hide.Z + 1);
        await Next(alice, 1022, SystemBoardCastMsgNtf.Parser, m => m.ChatId == 5310006); // "Play with me a little longer!"
        await Gm(alice, FormattableString.Invariant($"!actors walk {map.Points[78].X} {map.Points[78].Z}"));
        var result = await Next(alice, DungeonService.Result, DungeonResNotify.Parser);
        Assert.Equal((DungeonRes)1, result.Res);
        await StoryMovesOn(alice, 205110, 205120);
    }

    [ClientDataFact]
    public async Task LouiesShellGameTakesTwoRightGuessesWhileWrongOnesChangeNothing()
    {
        const long scene = 3120703;
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10; // the shuffle's walks and pauses
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!quest accept 205170"); // A New Round: [101018, 3120703, 1]
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        var stage = await Stage(alice, 1, quest: 1);
        Assert.Equal([0L, 1L], stage.Vars.Single(v => v.VarId == 10003).Vi64); // 'Find Kitty-Katie' (0/1)
        var round1 = await ActorsIn(alice, 8);
        Assert.Equal([25L, 26L], round1.Where(a => a.NpcId is 400131 or 400132).Select(a => a.Point).Order()); // Louie, Martha
        Assert.Equal(3, round1.Count(a => a.NpcId == 400138)); // the Bells
        Assert.DoesNotContain(round1, a => a.NpcId == 400133); // Katie hides
        // #627: Katie walked under her Bell and went, and the Bells walked (31081) before the rings came.
        var moves = alice.Inbox.Snapshot().Where(e => e.IsGame(GameAoiSink.MovementChange))
            .Select(e => MovementChangeNtf.Parser.ParseFrom(e.Body)).ToList();
        var bells = round1.Where(a => a.NpcId == 400138).Select(a => a.Uid).ToHashSet();
        Assert.True(moves.Count(m => bells.Contains(m.Uid)) >= 6, $"{moves.Count(m => bells.Contains(m.Uid))} Bell moves");
        Assert.Contains(moves, m => !bells.Contains(m.Uid) && round1.All(a => a.Uid != m.Uid)); // Katie's walk

        // A wrong guess: the ring's dialogue opens, 'Choose this one!' sends message 12, and the round goes on.
        var wrong = round1.Single(a => a.NpcId == 400135);
        await Beside(alice, wrong.X, wrong.Y, wrong.Z);
        Assert.Equal(0, await Interact(alice, wrong, 20004001));
        Assert.Equal(0, await Interact(alice, wrong, 5300041));
        await Task.Delay(200);
        Assert.Equal(1, Session(alice).DungeonAttempt!.Wave + 1);
        var katie = round1.Single(a => a.NpcId == 400134);
        Assert.Equal(31L, katie.Point); // straight ahead of Katie's place
        await Beside(alice, katie.X, katie.Y, katie.Z);
        Assert.Equal(0, await Interact(alice, katie, 20003001));
        Assert.Equal(0, await Interact(alice, katie, 5300040)); // message 11: right

        // Round 2: the cat has moved; the Bells, Louie and Martha stay, the rings change places.
        await Stage(alice, 2, quest: 1);
        var round2 = await ActorsWhen(alice, shown => shown.Count == 8 && shown.Any(a => a.NpcId == 400134 && a.Point == 29));
        Assert.All(round1.Where(a => a.NpcId is 400131 or 400132 or 400138), kept => Assert.Contains(kept, round2));
        Assert.False(Session(alice).DungeonAttempt!.Settled);
        var stale = round2.Single(a => a.NpcId == 400135);
        await Beside(alice, stale.X, stale.Y, stale.Z);
        Assert.Equal(0, await Interact(alice, stale, 5300041)); // a wrong guess in round 2 changes nothing either
        await Task.Delay(200);
        Assert.Equal(2, Session(alice).DungeonAttempt!.Wave + 1);
        katie = round2.Single(a => a.NpcId == 400134);
        await Beside(alice, katie.X, katie.Y, katie.Z);
        Assert.Equal(0, await Interact(alice, katie, 5300040));
        var result = await Next(alice, DungeonService.Result, DungeonResNotify.Parser);
        Assert.Equal((DungeonRes)1, result.Res);
        await StoryMovesOn(alice, 205170, 205180);
    }

    // Louis's lines and the Bells' effects (inferred as to when): round 1 opens with 'Let's start the game!' and 'Guess which
    // Bell ...'; a wrong ring answers 'Sorry, wrong guess!' and shatters its Bell (5402201); Katie's ring answers
    // 'Congratulations ...' and lights hers (5402101); round 2 asks again and ends on 'Darn ... I give up.'.
    [ClientDataFact]
    public async Task LouisAnswersEveryGuessAndTheChosenBellShowsWhetherItWasRight()
    {
        const long scene = 3120703;
        Service<IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = 10;
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!quest accept 205170");
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        var round1 = await ActorsIn(alice, 8);
        Task<SystemBoardCastMsgNtf> Says(int chat) => Next(alice, 1022, SystemBoardCastMsgNtf.Parser, m => m.ChatId == chat);
        Task<BuffUpdateNotify> Shows(IEnumerable<SceneActorUnit> shown, long point, int buff) =>
            Next(alice, BuffService.BuffUpdate, BuffUpdateNotify.Parser, n => n.Buffs.Any(b => b.ConfigId == buff)
                && n.UnitId == shown.Single(a => a.NpcId == 400138 && a.Point == point).Uid);

        Assert.Equal(round1.Single(a => a.NpcId == 400131).Uid, (await Says(5310008)).PlayerId); // Louie's own uid
        await Says(5310002);
        var wrong = round1.Single(a => a.NpcId == 400135);
        await Beside(alice, wrong.X, wrong.Y, wrong.Z);
        Assert.Equal(0, await Interact(alice, wrong, 5300041));
        await Says(5310004); // 'Sorry, wrong guess!'
        await Shows(round1, wrong.Point, 5402201);
        var katie = round1.Single(a => a.NpcId == 400134);
        await Beside(alice, katie.X, katie.Y, katie.Z);
        Assert.Equal(0, await Interact(alice, katie, 5300040));
        await Says(5310003); // 'Congratulations ... Let's go again'
        await Shows(round1, katie.Point, 5402101);

        await Stage(alice, 2, quest: 1);
        await Says(5310002);
        var round2 = await ActorsWhen(alice, shown => shown.Count == 8 && shown.Any(a => a.NpcId == 400134 && a.Point == 29));
        katie = round2.Single(a => a.NpcId == 400134);
        await Beside(alice, katie.X, katie.Y, katie.Z);
        Assert.Equal(0, await Interact(alice, katie, 5300040));
        await Says(5310009); // 'Darn, you got it right again! I give up.'
        await Shows(round2, katie.Point, 5402101);
        Assert.Equal((DungeonRes)1, (await Next(alice, DungeonService.Result, DungeonResNotify.Parser)).Res);
    }

    [ClientDataFact]
    public async Task TheOpeningDanceEndsWithLunasGoodbyeEvenWhenTheClientLeavesAtOnce()
    {
        const long scene = 1010601;
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!quest accept 201040"); // Complete the Opening Dance: [101018, 1010601, 1]
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        var hall = await ActorsIn(alice, 23);
        var luna = hall.Single(a => a.NpcId == 400119);
        Assert.Equal((38L, 1), (luna.Point, luna.EntityType));
        Assert.DoesNotContain(hall, a => a.NpcId is 400122 or 400123); // no dialogue before the dance

        // Walking up on Luna's other side is not the partner's place; within 3 m of mark 49 (region 48) is.
        var map = Service<WorldData>().Map(scene)!;
        var partner = map.Points[49];
        await WalkTo(alice, luna.X - 2, luna.Y, luna.Z);
        await Task.Delay(200);
        Assert.Equal(1, Session(alice).DungeonAttempt!.Wave + 1);
        await WalkTo(alice, partner.X, partner.Y, partner.Z - 2.5f);

        await Stage(alice, 2, quest: 2);
        var shell = Assert.Single(await ActorsIn(alice, 1, a => a.NpcId == 400122));
        Assert.Equal((38L, 2), (shell.Point, shell.EntityType)); // on Luna, an NPC the client clicks
        Assert.DoesNotContain(await ActorsIn(alice, 24), a => a.NpcId == 400123); // the dance never fails here
        await Beside(alice, shell.X, shell.Y, shell.Z);
        Assert.Equal(0, await Interact(alice, shell, 40012201)); // the click opens her dialogue
        Assert.Equal(2, Session(alice).DungeonAttempt!.Wave + 1);
        // 'Goodbye': 211 TriggerNpcInteract 40012401 (message 66), then 35 ExitDungeon sends 30402 without waiting.
        await alice.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq
        {
            NpcUid = shell.Uid, InteractionId = 40012401, SceneConfigId = shell.SceneEntry,
        });
        await alice.SendGameAsync(TowerService.LeaveDungeon, new LeaveDungeonReq());
        var result = await Next(alice, DungeonService.Result, DungeonResNotify.Parser);
        Assert.Equal((DungeonRes)1, result.Res);
        await StoryMovesOn(alice, 201040, 201050);
    }

    [Fact]
    public void TheSwitchOffLeavesTheScriptedScenesUnreconstructed()
    {
        var off = new ReconstructedDungeons(Options.Create(new ServerOptions { ReconstructedDungeons = false }));
        Assert.Null(off.Scripted(1000201));
        Assert.NotEmpty(off.AllScripted);
    }

    // A step's reactions come from scripted-scenes.json (no client data needed): Louie's shell game, both rounds.
    [Fact]
    public void AStepsReactionsAreReadFromTheScriptedScenes()
    {
        var louie = new ReconstructedDungeons(Options.Create(new ServerOptions())).Scripted(3120703)!;
        Assert.All(louie.Steps, step => Assert.Equal(400131, step.React!.Speaker));
        Assert.Equal([5310008], louie.Steps[0].React!.Start); // 'Guess which Bell ...' comes once the Bells stop
        Assert.Empty(louie.Steps[1].React!.Start);
        Assert.Equal((31L, 31L), (louie.Steps[0].Shuffle!.Hidden, louie.Steps[0].Shuffle!.Ends));
        Assert.Equal((31L, 29L), (louie.Steps[1].Shuffle!.Hidden, louie.Steps[1].Shuffle!.Ends));
        Assert.Equal((400133, 0), (louie.Steps[0].Shuffle!.CatNpc, louie.Steps[1].Shuffle!.CatNpc));
        Assert.Equal(new ReconstructedDungeons.Response(5310004, 5402201, 400138), louie.Steps[0].React!.Ignored);
        Assert.Equal(new ReconstructedDungeons.Response(5310003, 5402101, 400138), louie.Steps[0].React!.Complete);
        Assert.Equal(new ReconstructedDungeons.Response(5310009, 5402101, 400138), louie.Steps[1].React!.Complete);
        Assert.All(new ReconstructedDungeons(Options.Create(new ServerOptions())).Scripted(3120802)!.Steps,
            step => Assert.Null(step.React)); // a scene without reactions keeps none
    }

    // The Ant Queen's Nest 1000301 starts the player and Bobo outside its server nav (303 cells, far to the east). With the
    // walk check enforced the destination was tested first, so every step there was snapped back and the player who
    // arrived could not move at all.
    [ClientDataFact]
    public async Task AWalkOffTheScenesNavIsNotSnappedBack()
    {
        const long scene = 1000301;
        var options = Service<IOptions<ServerOptions>>().Value;
        options.WalkCheck = "enforce";
        try
        {
            await using var alice = await InWorld("Alice");
            await Gm(alice, "!quest accept 10104300"); // Explore the Ant Queen's Nest: [101018, 1000301, 1]
            Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
            await Load(alice, scene);
            var from = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Session(alice).Position));
            Assert.Null(Service<WorldData>().Map(scene)!.Nav!.NearestWalkable(from.X, from.Z, from.Y));
            await Task.Delay(600); // the walk budget of the arrival
            float x = from.X + 1.5f, z = from.Z;
            await alice.SendGameAsync(MsgId.Walk, new WalkReq { Pos = new Vec3 { X = x, Y = from.Y, Z = z }, BStop = true, SpeedRate = 1 });
            for (int i = 0; i < 100; i++)
            {
                var at = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Session(alice).Position));
                if (Math.Abs(at.X - x) < 0.01f && Math.Abs(at.Z - z) < 0.01f) return;
                await Task.Delay(20);
            }
            Assert.Fail("the walk off the nav was snapped back");
        }
        finally { options.WalkCheck = "log"; }
    }

    [ClientDataFact]
    public void ServerRegionsUseTheClientsCircleAndRectangleFootprints()
    {
        var map = Service<WorldData>().Map(1000201)!;
        var vortex = map.Regions[20]; // circle, radius 5 (its length)
        Assert.Equal(1, vortex.Shape);
        Assert.True(vortex.Contains(vortex.X + 4.9f, vortex.Z));
        Assert.False(vortex.Contains(vortex.X + 3.6f, vortex.Z + 3.6f));
        var end = map.Regions[22]; // rectangle 30 x 5: length along x, width along z
        Assert.Equal(2, end.Shape);
        Assert.True(end.Contains(end.X + 14.5f, end.Z + 2.4f));
        Assert.False(end.Contains(end.X, end.Z + 2.6f));
        Assert.False(end.Contains(end.X + 15.1f, end.Z));
        var turned = end with { Direction = 90 };
        Assert.True(turned.Contains(turned.X, turned.Z + 14.5f));
        Assert.False(turned.Contains(turned.X + 14.5f, turned.Z));
    }

    // ---- helpers ----

    /// <summary>The step's 30401: its stage number and the quest the tracker shows last in var 10001.</summary>
    private static Task<DungeonBaseInfoNotify> Stage(BotClient bot, int stage, int quest) =>
        Next(bot, DungeonService.BaseInfo, DungeonBaseInfoNotify.Parser,
            info => info.Stage == stage && info.Vars.Any(v => v.VarId == 10001 && v.Vi64.LastOrDefault() == quest));

    private static async Task Story(BotClient bot, long plot)
    {
        var e = await Next(bot, DungeonService.Event, DungeonEventNotify.Parser, n => (int)n.EventType == 4);
        Assert.Equal([plot], e.Vars.Single(v => v.VarId == DungeonService.StoryVar).Vi64);
    }

    /// <summary>Prontera North Gate's 'Investigate the fork in the road' completes where the client's guide arrow ends
    /// (line 24, to (109.6, 87.0)), not at the born point or halfway along; then Baphomet comes at his point 20.</summary>
    [ClientDataFact]
    public async Task TheNorthGateForkIsWhereTheGuideArrowEnds()
    {
        const long scene = 1011301;
        await using var alice = await InWorld("Alice");
        await Gm(alice, "!lvl 99");
        Assert.Equal(0, await Enter(alice, new EnterDungeonReq { SceneEntry = scene }));
        long instance = await Load(alice, scene);
        await Stage(alice, 1, quest: 1);
        var map = Service<WorldData>().Map(scene)!;
        var born = map.Points[19];
        await WalkTo(alice, born.X, born.Y, born.Z);
        await WalkTo(alice, 112.7f, born.Y, 80f); // halfway along the arrow, 23.7 m from point 20
        await Task.Delay(200);
        Assert.Equal(0, Session(alice).DungeonAttempt!.Wave);

        await WalkTo(alice, 109.6f, born.Y, 87.0f);
        await Stage(alice, 2, quest: 2);
        var baphomet = await BossIn(instance, 5300003);
        Assert.Equal((map.Points[20].X, map.Points[20].Z), (baphomet.Home.X, baphomet.Home.Z));
    }

    /// <summary>What the client sends when the story ends: 32709 and the plot's end action 601 → 84011.</summary>
    private static async Task PlotEnd(BotClient bot, long plot)
    {
        await bot.SendGameAsync(TaskService.ExitCutSceneState, new ExitCutSceneStateReq());
        await bot.SendGameAsync(TaskService.PlotActingEnd, new PlotActingEndReq { PlotId = plot });
    }

    /// <summary>The scene actors shown, once exactly <paramref name="count"/> of them match.</summary>
    private Task<IReadOnlyList<SceneActorUnit>> ActorsIn(BotClient bot, int count,
        Func<SceneActorUnit, bool>? match = null) =>
        ActorsWhen(bot, shown => shown.Count(a => match == null || match(a)) == count, match);

    /// <summary>The scene actors shown (those matching), once the room's whole set satisfies <paramref name="ready"/>.</summary>
    private async Task<IReadOnlyList<SceneActorUnit>> ActorsWhen(BotClient bot,
        Func<IReadOnlyList<SceneActorUnit>, bool> ready, Func<SceneActorUnit, bool>? match = null)
    {
        SceneActorUnit[] shown = [];
        for (int i = 0; i < 150; i++)
        {
            shown = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(
                Session(bot).DungeonAttempt?.SceneActors.ToArray() ?? []));
            if (ready(shown)) return [.. shown.Where(a => match == null || match(a))];
            await Task.Delay(20);
        }
        throw new TimeoutException($"The scene actors did not reach the expected state; shown: {string.Join(", ", shown.Select(a => $"{a.NpcId}@{a.Point}[{string.Join('/', a.Buffs.Select(b => b.ConfigId))}]"))}");
    }

    private static async Task<int> Interact(BotClient bot, SceneActorUnit actor, int interaction)
    {
        await bot.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq
        {
            NpcUid = actor.Uid, InteractionId = interaction, SceneConfigId = actor.SceneEntry,
        });
        var reply = await Next(bot, SceneService.NpcInteraction, NpcInteractionRsp.Parser,
            r => r.Req.NpcUid == actor.Uid && r.Req.InteractionId == interaction);
        return reply.Result;
    }

    private Task Beside(BotClient bot, float x, float y, float z) =>
        OnLoop(() => Service<SceneService>().TeleportInMapAsync(Session(bot), new MapPoint(x + 1, y, z, 0)));

    /// <summary>The client's walk report ends at (x, z): a short real walk from beside it, like any step.</summary>
    private async Task WalkTo(BotClient bot, float x, float y, float z)
    {
        await Beside(bot, x - 1.5f, y, z);
        var to = new Vec3 { X = x, Y = y, Z = z };
        await bot.SendGameAsync(MsgId.Walk, new WalkReq { Pos = to, BStop = true, SpeedRate = 1 });
        for (int i = 0; i < 100; i++)
        {
            var at = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Session(bot).Position));
            if (Math.Abs(at.X - x) < 0.01f && Math.Abs(at.Z - z) < 0.01f) return;
            await Task.Delay(20);
        }
        throw new TimeoutException($"The walk to ({x}, {z}) was not accepted");
    }

    private Task WalkInto(BotClient bot, MapRegion region) => WalkTo(bot, region.X, region.Y, region.Z);

    /// <summary>One walk report from outside the region on one side to outside on the other: it never lands inside.</summary>
    private async Task WalkAcross(BotClient bot, MapRegion region)
    {
        double turn = -region.Direction * Math.PI / 180, cos = Math.Cos(turn), sin = Math.Sin(turn);
        float reach = region.Width / 2 + 8; // the footprint's local z is its width
        (float X, float Z) Local(float lz) => (region.X - (float)(lz * sin), region.Z + (float)(lz * cos));
        var (fromX, fromZ) = Local(-reach);
        var (toX, toZ) = Local(reach);
        Assert.False(region.Contains(fromX, fromZ) || region.Contains(toX, toZ));
        await Beside(bot, fromX, region.Y, fromZ);
        await bot.SendGameAsync(MsgId.Walk, new WalkReq { Pos = new Vec3 { X = toX, Y = region.Y, Z = toZ }, BStop = true, SpeedRate = 1 });
    }

    /// <summary>The clear counts for the story step (101018) and the chain offers the next one.</summary>
    private async Task StoryMovesOn(BotClient bot, long task, long next)
    {
        TaskState State(long id) => Session(bot).Tasks!.Infos.TryGetValue(id, out var info) ? info.Status : TaskState.None;
        for (int i = 0; i < 200 && !(TaskService.IsDelivered(Session(bot), task) && State(next) is TaskState.Running or TaskState.Finish); i++)
            await Task.Delay(20);
        Assert.True(TaskService.IsDelivered(Session(bot), task), $"task {task} is {State(task)}");
        Assert.True(State(next) is TaskState.Running or TaskState.Finish, $"next task {next} is {State(next)}");
    }
}
