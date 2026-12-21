using System.Globalization;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>Raid boss trials (Reconstructed/raid-trials.json, DungeonService.RaidTrials), inferred as a whole: each raid is
/// entered alone (the !dungeonsolo test aid), its battle started and a trial started with the !raidtrial test aid, on the
/// real exported data with all content open (as the realm runs) and the boss specials on.</summary>
public sealed class RaidTrialTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "ro3emu-raid-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private string _http = "";
    private bool _threads;

    private T Service<T>() where T : notnull => _app.Services.GetRequiredService<T>();
    private Task OnLoop(Func<Task> work) => Service<GameLoop>().InvokeAsync(work);

    public async Task InitializeAsync()
    {
        var (httpPort, microPort, gamePort) = TestPorts.FreePorts();
        _app = ServerHost.Create([], o =>
        {
            o.DataDir = _dataDir;
            o.GameDataDir = Path.Combine(ClientData.RepoRoot, "data");
            o.SeasonStart = "2026-10-08";
            o.OpenContent.Enabled = true;
            o.ScriptedScenePacePercent = 10;
            o.HttpPort = httpPort;
            o.MicroGatePort = microPort;
            o.GameGatePort = gamePort;
            o.Loops.Threads = _threads;
            o.Loops.MapLoops = _threads ? 4 : 0;
        }, TimeProvider.System);
        SureHitRolls.Install(_app);
        await _app.StartAsync();
        _http = $"http://127.0.0.1:{httpPort}";
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        try { Directory.Delete(_dataDir, true); } catch (IOException) { }
    }

    private async Task<BotClient> InWorld(string name)
    {
        var bot = new BotClient(_http, File.ReadAllText(Path.Combine(_dataDir, "gate_rsa_public.pem")));
        await bot.LoginAsync(name.ToLowerInvariant(), "pw");
        await bot.EnterGateAsync();
        long id = (await bot.CreateRoleAsync(name)).RoleBaseInfo.Id;
        await bot.EnterWorldAsync(id);
        return bot;
    }

    private static async Task<T> Next<T>(BotClient bot, uint id, MessageParser<T> parser, Func<T, bool>? match = null)
        where T : IMessage<T>
    {
        var e = await bot.Inbox.WaitAsync(e => e.IsGame(id) && (match == null || match(parser.ParseFrom(e.Body))), Wait);
        return parser.ParseFrom(e.Body);
    }

    private async Task Gm(BotClient bot, string command)
    {
        using var client = new HttpClient();
        (await client.PostAsync($"{_http}/ro3emu/gm?account={bot.Account}", Operator.Command(command))).EnsureSuccessStatusCode();
    }

    private GameSession Session(BotClient bot) => Service<SessionRegistry>().All()
        .Single(s => s.Account == bot.Account && s.Role != null);

    private static EnterDungeonReq Request(int multi, int mark, long scene) => new()
    {
        SceneEntry = scene,
        InitData = new DungeonInitData { MultiDungeonInitData = new MultiDungeonInitData { MultiDungeonId = multi, MarkId = mark } },
    };

    private static async Task<long> Load(BotClient bot, long scene)
    {
        var sw = await Next(bot, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, m => m.SceneEntry == scene);
        await bot.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = scene });
        Assert.Equal(0, (await Next(bot, MsgId.SceneLoaded, SceneLoadedResp.Parser, m => m.SceneId == scene)).Result);
        await Next(bot, DungeonService.BaseInfo, DungeonBaseInfoNotify.Parser, m => m.DungeonId == sw.SceneID);
        return sw.SceneID;
    }

    private async Task<MonsterUnit> BossIn(long instance, int npc)
    {
        for (int i = 0; i < 150; i++)
        {
            var actor = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Service<World>().AllUnits()
                .OfType<MonsterUnit>().FirstOrDefault(m => m.InstanceId == instance && m.Template.NpcId == npc && !m.Dead)));
            if (actor != null) return actor;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Boss {npc} did not spawn");
    }

    // Every reference of every trial resolves in the client data: the bosses are raid bosses, their scene has the points
    // and regions, the tips, colours, buffs, NPCs and skills exist, a destructible object can be a monster, an
    // interaction belongs to its NPC, and a breaker or a forced cast is in the boss's own set.
    [ClientDataFact]
    public void EveryRaidTrialResolvesInTheClientData()
    {
        var data = Service<GameData>();
        var raids = Service<ReconstructedDungeons>().AllRaids;
        Assert.NotEmpty(raids);
        foreach (var raid in raids)
            foreach (int boss in raid.Bosses)
            {
                var rows = data.Table("TenGameplayBossConfig").Values.Where(r => GameData.Int(r, "_iBoss") == boss).ToArray();
                Assert.True(rows.Length > 0, $"{raid.Key}: {boss} is no raid boss");
                var book = Service<MonsterService>().Template(boss)?.Skills;
                foreach (long scene in rows.Select(r => GameData.Int(r, "_iDungeon")).Distinct())
                {
                    var map = Service<WorldData>().Map(scene)!;
                    foreach (var trial in raid.Trials)
                    {
                        string where = $"{raid.Key} '{trial.Name}' ({boss} in {scene})";
                        Assert.All(trial.Tips.Concat(trial.TipByCount.Values), tip => Assert.True(data.Row("ChatConfig", tip) != null, $"{where}: tip {tip}"));
                        Assert.All(trial.Colors.Append(trial.MarkBuff).Append(trial.Carry.Buff).Where(b => b != 0),
                            b => Assert.True(data.Row("BuffConfig", b) != null, $"{where}: buff {b}"));
                        foreach (var outcome in new[] { trial.Fail, trial.Success, trial.Collide }.OfType<ReconstructedDungeons.TrialOutcome>())
                        {
                            Assert.True(outcome.Skill == 0 || data.Row("SkillConfig", outcome.Skill) != null, $"{where}: skill {outcome.Skill}");
                            Assert.True(outcome.Stagger == 0 || data.Row("SkillConfig", outcome.Stagger) != null, $"{where}: stagger {outcome.Stagger}");
                            Assert.True(outcome.Buff == 0 || data.Row("BuffConfig", outcome.Buff) != null, $"{where}: buff {outcome.Buff}");
                            Assert.True(outcome.Say == 0 || data.Row("ChatConfig", outcome.Say) != null, $"{where}: say {outcome.Say}");
                        }
                        Assert.True(trial.Show == 0 || data.Row("SkillConfig", trial.Show) != null, $"{where}: show {trial.Show}");
                        Assert.True(trial.WarnEffect == 0 || data.SkillTemplateTable("Lua_Config_EffectData").ContainsKey(trial.WarnEffect.ToString(CultureInfo.InvariantCulture)),
                            $"{where}: warnEffect {trial.WarnEffect}");
                        if (trial.Replay is { } replay)
                        {
                            Assert.True(replay.Tip == 0 || data.Row("ChatConfig", replay.Tip) != null, $"{where}: replay tip {replay.Tip}");
                            Assert.True(replay.StepTip == 0 || data.Row("ChatConfig", replay.StepTip) != null, $"{where}: replay stepTip {replay.StepTip}");
                            Assert.True(replay.Show == 0 || data.Row("SkillConfig", replay.Show) != null, $"{where}: replay show {replay.Show}");
                            Assert.NotEmpty(replay.Pool);
                            foreach (var step in replay.Pool)
                            {
                                Assert.True(data.Row("SkillConfig", step.Skill) != null, $"{where}: replay skill {step.Skill}");
                                Assert.True(step.WarnEffect == 0 || data.SkillTemplateTable("Lua_Config_EffectData").ContainsKey(step.WarnEffect.ToString(CultureInfo.InvariantCulture)),
                                    $"{where}: replay warnEffect {step.WarnEffect}");
                                Assert.True(step.Buff == 0 || data.Row("BuffConfig", step.Buff) != null, $"{where}: replay buff {step.Buff}");
                            }
                        }
                        foreach (long skill in trial.Breakers.Concat(trial.Casts.Select(c => c.Skill)))
                            Assert.True(book?.Skills.Any(k => k.Id == skill) == true, $"{where}: {skill} is not in the boss's set");
                        if (trial.Pull is { } pull) // a displacement, or the client moves nobody (LC_PerformEffect_Agent.SkillStartMove)
                            Assert.True(CombatService.MovementEffectById(data, pull.Effect).Id == pull.Effect, $"{where}: pull effect {pull.Effect}");
                        if (trial.Link is { } link)
                        {
                            Assert.True(CombatService.MovementEffectById(data, link.Effect).Id == link.Effect, $"{where}: link effect {link.Effect}");
                            var lineEffects = data.SkillTemplateTable("Lua_Config_EffectData");
                            Assert.All(new[] { link.Line, link.Stretched }.Where(e => e > 0),
                                e => Assert.True(lineEffects.ContainsKey(e.ToString(CultureInfo.InvariantCulture)), $"{where}: link line {e}"));
                        }
                        foreach (var o in trial.Objects)
                        {
                            Assert.True(o.Npcs.Count == 1 || o.Npcs.Count == trial.Colors.Count, $"{where}: one NPC per colour");
                            foreach (int npc in o.Npcs.Where(n => n != 0)) // 0: a point
                            {
                                Assert.True(data.Row("NPCConfig", npc) != null, $"{where}: NPC {npc}");
                                if (o.Monster) Assert.True(Service<MonsterService>().Template(npc) != null, $"{where}: {npc} cannot be a monster");
                                if (o.Use != ReconstructedDungeons.TrialUse.None || o.Linked)
                                    Assert.NotEmpty(Service<DungeonCatalog>().Interactions(npc));
                            }
                            Assert.All(o.Buffs.Append(o.MarkBuff).Where(b => b != 0), b => Assert.True(data.Row("BuffConfig", b) != null, $"{where}: buff {b}"));
                            if (o.Show > 0) Assert.True(data.Row("SkillConfig", o.Show) != null, $"{where}: object show {o.Show}");
                            if (o.Spin is { } spin)
                            {
                                var effects = data.SkillTemplateTable("Lua_Config_EffectData");
                                Assert.All(spin.WarnEffects.Where(e => e > 0), e => Assert.True(effects.ContainsKey(e.ToString(CultureInfo.InvariantCulture)), $"{where}: spin warnEffect {e}"));
                                Assert.True(spin.BeamEffect == 0 || effects.ContainsKey(spin.BeamEffect.ToString(CultureInfo.InvariantCulture)), $"{where}: spin beamEffect {spin.BeamEffect}");
                            }
                            if (o.Burst is { } burst)
                            {
                                Assert.True(data.Row("NPCConfig", burst.Npc) != null, $"{where}: burst NPC {burst.Npc}");
                                Assert.True(burst.WarnEffect == 0 || data.SkillTemplateTable("Lua_Config_EffectData").ContainsKey(
                                    burst.WarnEffect.ToString(CultureInfo.InvariantCulture)), $"{where}: burst warnEffect {burst.WarnEffect}");
                            }
                            if (o.Knock is { } knock) // a displacement, or the client moves nobody (LC_PerformEffect_Agent.SkillStartMove)
                                Assert.True(CombatService.MovementEffectById(data, knock.Effect).Id == knock.Effect, $"{where}: knock effect {knock.Effect}");
                            Assert.All(o.Place.Points, p => Assert.True(map.Points.ContainsKey(p), $"{where}: point {p}"));
                            Assert.All(o.Place.Regions, r => Assert.True(map.Regions.ContainsKey(r), $"{where}: region {r}"));
                            Assert.True(o.Place.Group == 0 || map.DungeonGroups.ContainsKey(o.Place.Group), $"{where}: group {o.Place.Group}");
                        }
                    }
                }
            }
    }

    [Fact]
    public void ATrialLaneLiesAheadOfItsObject()
    {
        var unit = new SceneActorUnit
        {
            Uid = 1, SceneEntry = 1, X = 0, Z = 0, Face = 0, NpcId = 1, Point = 0, EntityType = 4, Camp = 0, Name = "",
        };
        var spec = new ReconstructedDungeons.TrialObject([1], new ReconstructedDungeons.TrialPlace([], [], 0, false, false, false, 0, 0, 0, 0, 0),
            [], false, 0, false, ReconstructedDungeons.TrialUse.None, false, 0, 0, (40, 6));
        var lane = new TrialUnit { Unit = unit, Spec = spec };
        Assert.True(DungeonService.InTrialArea(lane, 3, 0, 20)); // ahead along its facing (0 degrees: +z)
        Assert.True(DungeonService.InTrialArea(lane, 3, 2.9f, 39));
        Assert.False(DungeonService.InTrialArea(lane, 3, 3.5f, 20)); // beside the lane
        Assert.False(DungeonService.InTrialArea(lane, 3, 0, -10)); // behind it
        // A sweeping lane covers only the square of its width where it has got to.
        var storm = new TrialUnit { Unit = unit, Spec = spec with { Sweep = true }, Travelled = 20 };
        Assert.True(DungeonService.InTrialArea(storm, 3, 0, 20));
        Assert.True(DungeonService.InTrialArea(storm, 3, 2.9f, 17.1f));
        Assert.False(DungeonService.InTrialArea(storm, 3, 0, 10)); // already swept past
        Assert.False(DungeonService.InTrialArea(storm, 3, 0, 30)); // not reached yet
        Assert.False(DungeonService.InTrialArea(storm, 3, 3.5f, 20));
        var circle = new TrialUnit { Unit = unit, Spec = spec with { Lane = null } };
        Assert.True(DungeonService.InTrialArea(circle, 3, 2, 2));
        Assert.False(DungeonService.InTrialArea(circle, 3, 3, 3));
    }

    // A burst's lanes are evenly spaced, the first along the object's facing; a flyer sweeps its lane on its own clock.
    [Fact]
    public void ABurstsLanesAreEvenlySpacedFromItsFacing()
    {
        Assert.Equal([350f, 35f, 80f, 125f, 170f, 215f, 260f, 305f], RaidTrialGeometry.BurstAngles(350, 8).Select(a => MathF.Round(a)));
        Assert.Equal([90f, 270f], RaidTrialGeometry.BurstAngles(-270, 2).Select(a => MathF.Round(a)));
        var place = new ReconstructedDungeons.TrialPlace([], [], 0, false, false, false, 0, 0, 0, 0, 0);
        var flyer = new ReconstructedDungeons.TrialObject(SyntheticNpc, place, [], false, 0, false, ReconstructedDungeons.TrialUse.None,
            false, 0, 0, (35, 4))
        { Sweep = true };
        var unit = new SceneActorUnit { Uid = 1, SceneEntry = 1, X = 0, Z = 0, Face = 90, NpcId = 1, Point = 0, EntityType = 4, Camp = 0, Name = "" };
        var o = new TrialUnit { Unit = unit, Spec = flyer, SweepStartMs = 1000, SweepEndMs = 2000, Travelled = 17.5f };
        Assert.True(DungeonService.InTrialArea(o, 6, 17.5f, 1.9f)); // half way down its lane (90 degrees: +x)
        Assert.False(DungeonService.InTrialArea(o, 6, 17.5f, 2.1f));
    }

    // Silk Spit ties the marked players in pairs as drawn (an odd one free); a pair is stretched past the link's distance.
    [Fact]
    public void MarkedPlayersAreTiedInPairsAndAPairStretchesPastItsDistance()
    {
        GameSession At(float x, float z)
        {
            var p = new GameSession(null!, null!);
            (p.Position.X, p.Position.Z) = (x, z);
            return p;
        }
        GameSession[] five = [At(0, 0), At(3, 4), At(0, 0), At(0, 9), At(1, 1)];
        var pairs = RaidTrialGeometry.PairUp(five);
        Assert.Equal(2, pairs.Count); // the fifth stays free
        Assert.Same(five[0], pairs[0].A);
        Assert.Same(five[1], pairs[0].B);
        Assert.Same(five[3], pairs[1].B);
        Assert.Empty(RaidTrialGeometry.PairUp([five[0]]));
        Assert.False(RaidTrialGeometry.Stretched(pairs[0], 5)); // 5 m apart: at the limit
        Assert.True(RaidTrialGeometry.Stretched(pairs[0], 4.9f));
        Assert.True(RaidTrialGeometry.Stretched(pairs[1], 8));
    }

    // A sweep catches a player its body passed over, not one who keeps behind it and steps onto ground it cleared.
    [Fact]
    public void ASweepCatchesWhomItPassesOverNotWhoFollowsIt()
    {
        var place = new ReconstructedDungeons.TrialPlace([], [], 0, false, false, false, 0, 0, 0, 0, 0);
        var row = new ReconstructedDungeons.TrialObject(SyntheticNpc, place, [], false, 0, false, ReconstructedDungeons.TrialUse.None,
            false, 0, 0, (60, 10))
        { Sweep = true };
        var unit = new SceneActorUnit { Uid = 1, SceneEntry = 1, X = 0, Z = 0, Face = 0, NpcId = 1, Point = 0, EntityType = 4, Camp = 0, Name = "" };
        var o = new TrialUnit { Unit = unit, Spec = row };
        var ahead = new GameSession(null!, null!);
        var follower = new GameSession(null!, null!);
        Assert.False(RaidTrialGeometry.InSweptPath(o, ahead, 0, 30)); // 30 m ahead of the body at 0
        Assert.False(RaidTrialGeometry.InSweptPath(o, follower, 0, -8)); // behind it
        (o.JudgedTravelled, o.Travelled) = (0, 40); // a long step: the body went past the one ahead
        Assert.True(RaidTrialGeometry.InSweptPath(o, ahead, 0, 30));
        Assert.False(RaidTrialGeometry.InSweptPath(o, follower, 0, 20)); // walked onto ground already cleared
        Assert.False(RaidTrialGeometry.InSweptPath(o, ahead, 6, 30)); // beside the lane
        // Beside the lane while it passes, then a diagonal step in behind it: the two never met.
        var dodger = new GameSession(null!, null!);
        (o.JudgedTravelled, o.Travelled) = (40, 40);
        Assert.False(RaidTrialGeometry.InSweptPath(o, dodger, 9, 45));
        (o.JudgedTravelled, o.Travelled) = (40, 55);
        Assert.False(RaidTrialGeometry.InSweptPath(o, dodger, 3, 43));
        Assert.True(RaidTrialGeometry.SegmentHitsSquare((10, 0), (-10, 0), 5));
        Assert.False(RaidTrialGeometry.SegmentHitsSquare((8, 7), (-8, 6), 5));
    }

    private static readonly int[] SyntheticNpc = [1];

    // Between two walk reports a running player is carried on along the last one (31082 dir: 0 = +Z, 90 = +X) at the walk
    // speed, for at most 1.5 s; a player standing stays where the report put them.
    [Fact]
    public void APlayersPlaceIsCarriedOnAlongTheirLastWalk()
    {
        var p = new GameSession(null!, null!);
        (p.Position.X, p.Position.Z) = (10, 20);
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var w = p.WorldState;
        (w.Walking, w.WalkDir, w.LastWalkUtc, w.WalkFromX, w.WalkFromZ, w.WalkSpeedMps) = (true, 90, at, 10, 20, 7); // 7 m/s
        var (x, z) = RaidTrialsService.Where(p, at.AddMilliseconds(500));
        Assert.Equal(13.5f, x, 3);
        Assert.Equal(20f, z, 3);
        Assert.Equal(10f + 7 * 1.5f, RaidTrialsService.Where(p, at.AddSeconds(1.5)).X, 3);
        Assert.Equal((10f, 20f), RaidTrialsService.Where(p, at.AddSeconds(5))); // a stale report: the last known place
        w.WalkDir = 180;
        Assert.Equal(20f - 3.5f, RaidTrialsService.Where(p, at.AddMilliseconds(500)).Z, 3);
        var half = at.AddMilliseconds(500);
        w.WalkDir = float.NaN;
        Assert.Equal((10f, 20f), RaidTrialsService.Where(p, half)); // no real heading
        w.WalkDir = 90;
        p.Combat.ForbiddenOrdinals.Add(ForbiddenState.Walk);
        Assert.Equal((10f, 20f), RaidTrialsService.Where(p, half)); // rooted, frozen or stunned
        p.Combat.ForbiddenOrdinals.Clear();
        p.Position.X = 30; // moved since the report (a teleport, a shadow step)
        Assert.Equal((30f, 20f), RaidTrialsService.Where(p, half));
        p.Position.X = 10;
        w.WalkSpeedMps = 0;
        Assert.Equal((10f, 20f), RaidTrialsService.Where(p, half));
        w.WalkSpeedMps = 7;
        p.Dead = true;
        Assert.Equal((10f, 20f), RaidTrialsService.Where(p, half));
        p.Dead = false;
        w.Walking = false;
        Assert.Equal((10f, 20f), RaidTrialsService.Where(p, half));
    }

    // A charge runs the lane toward its target and stops short of it, or in front of the first object on the lane's line.
    [Fact]
    public void AChargeStopsInFrontOfTheFirstObjectOnItsLane()
    {
        var spec = new ReconstructedDungeons.TrialObject(SyntheticNpc, new ReconstructedDungeons.TrialPlace([], [], 0, false, false, false, 0, 0, 0, 0, 0),
            [], false, 0, false, ReconstructedDungeons.TrialUse.None, false, 0, 0, null);
        TrialUnit Pillar(float x, float z) => new()
        {
            Unit = new SceneActorUnit { Uid = 1, SceneEntry = 1, X = x, Z = z, Face = 0, NpcId = 1, Point = 0, EntityType = 4, Camp = 0, Name = "" },
            Spec = spec,
        };
        // Open lane: 20 m to the player, the boss stops 1.5 m short.
        var (ux, uz, stop) = RaidTrialGeometry.ChargeLane([Pillar(10, 30)], 0, 0, 0, 20)!.Value;
        Assert.Equal((0f, 1f), (ux, uz));
        Assert.Equal(18.5f, stop, 3);
        Assert.True(RaidTrialGeometry.InChargeLane(0, 0, ux, uz, stop + 1.5f, 6, 2.9f, 20)); // the player, and beside her
        Assert.False(RaidTrialGeometry.InChargeLane(0, 0, ux, uz, stop + 1.5f, 6, 3.1f, 20));
        Assert.False(RaidTrialGeometry.InChargeLane(0, 0, ux, uz, stop + 1.5f, 6, 0, -1)); // behind the boss
        // A pillar 12 m out on the lane's line (its body within 1.5 m of it): he stops 3 m in front of its centre.
        Assert.Equal(9f, RaidTrialGeometry.ChargeLane([Pillar(0, 12)], 0, 0, 0, 20)!.Value.Stop, 3);
        Assert.Equal(9f, RaidTrialGeometry.ChargeLane([Pillar(1.4f, 12), Pillar(-1, 16)], 0, 0, 0, 20)!.Value.Stop, 3);
        // Beyond the player, behind the boss, or beside the line (even inside the red lane's 6 m): no cover.
        Assert.Equal(18.5f, RaidTrialGeometry.ChargeLane([Pillar(0, 25), Pillar(0, -5), Pillar(2, 10), Pillar(4.4f, 12)], 0, 0, 0, 20)!.Value.Stop, 3);
        // A player hiding 3 m behind the pillar is past where he stops.
        var (_, _, blocked) = RaidTrialGeometry.ChargeLane([Pillar(0, 12)], 0, 0, 0, 15)!.Value;
        Assert.False(RaidTrialGeometry.InChargeLane(0, 0, 0, 1, blocked + 1.5f + 0.25f, 6, 0, 15));
        Assert.Null(RaidTrialGeometry.ChargeLane([], 0, 0, 0.1f, 0.1f));
        // A diagonal lane still takes in the player standing at its end (the reach's rounding slack).
        var (dx, dz, diagonal) = RaidTrialGeometry.ChargeLane([], 0, 0, 3, 3)!.Value;
        Assert.True(RaidTrialGeometry.InChargeLane(0, 0, dx, dz, diagonal + 1.5f + 0.25f, 6, 3, 3));
    }

    // Every damage path takes HP through MonsterUnit.Wound: none while invulnerable, and the hit that crosses the guard
    // lands but leaves the unit alive and invulnerable (a raid boss's protected phase about to start).
    [Fact]
    public void AGuardedMonsterTurnsInvulnerableInsteadOfDying()
    {
        var boss = new MonsterUnit
        {
            Uid = 1,
            Template = new MonsterTemplate(10001, 1, 10, 0, 1, 1, 0, 0, 1, 0, 0, 100, 1, 1, 1, 1,
                false, 0, 1000, 5, 10, 0, 1000, 0.1f, 1000, 1, 500),
            Group = new SpawnGroup(-1, false, 1, 0, [], []),
            Home = new SpawnPoint(-1, 0, 0, 0, 0, 10001),
            Hp = 1000, GuardHp = 200,
        };
        Assert.Equal(300, boss.Wound(300)); // above the guard: an ordinary hit
        Assert.Equal((700L, false), (boss.Hp, boss.Invulnerable));
        Assert.Equal(699, boss.Wound(5000)); // crosses the guard, would kill: lands down to 1 HP, nothing more lands
        Assert.Equal((1L, true), (boss.Hp, boss.Invulnerable));
        Assert.Equal(0, boss.Wound(50));
        Assert.Equal(1, boss.Hp);
        (boss.Invulnerable, boss.GuardHp) = (false, 0);
        Assert.Equal(5000, boss.Wound(5000)); // no guard: an overkill shows its whole damage
        Assert.Equal(0, boss.Hp);
    }

    [Fact]
    public void SweepingObjectPositionAndComposeReplayShapesMatchBossGeometry()
    {
        var spec = new ReconstructedDungeons.TrialObject(SyntheticNpc, new ReconstructedDungeons.TrialPlace([], [], 0, false, false, false, 0, 0, 0, 0, 0),
            [], false, 0, false, ReconstructedDungeons.TrialUse.None, false, 0, 0, (40, 4))
        { Sweep = true, Collide = true };
        var north = new TrialUnit
        {
            Unit = new SceneActorUnit { Uid = 1, SceneEntry = 1, X = 100, Z = 72, Face = 0, NpcId = 1, Point = 0, EntityType = 1, Camp = 0, Name = "" },
            Spec = spec, Travelled = 28,
        };
        var (nx, nz) = RaidTrialGeometry.ObjectPosition(north);
        Assert.InRange(nx, 99.9f, 100.1f);
        Assert.InRange(nz, 99.9f, 100.1f);
        var west = new TrialUnit
        {
            Unit = new SceneActorUnit { Uid = 2, SceneEntry = 1, X = 72, Z = 100, Face = 90, NpcId = 1, Point = 0, EntityType = 1, Camp = 0, Name = "" },
            Spec = spec, Travelled = 28,
        };
        var (wx, wz) = RaidTrialGeometry.ObjectPosition(west);
        Assert.InRange(wx, 99.9f, 100.1f);
        Assert.InRange(wz, 99.9f, 100.1f);

        // Continuous segment closest approach catches crossing bubbles in chronological order even across a large tick jump.
        var (crossDist2, earlyTime) = RaidTrialGeometry.ClosestApproach((104.5f, 72f), (104.5f, 128f), (128f, 95.5f), (72f, 95.5f));
        Assert.InRange(crossDist2, 0f, 0.01f); // 152 and 163 cross at (104.5, 95.5) at t = 23.5/56
        var (lateDist2, lateTime) = RaidTrialGeometry.ClosestApproach((104.5f, 72f), (104.5f, 128f), (72f, 104.5f), (128f, 104.5f));
        Assert.InRange(lateDist2, 0f, 0.01f); // 152 and 62 cross later at (104.5, 104.5) at t = 32.5/56
        Assert.True(earlyTime < lateTime);
        var (missDist2, _) = RaidTrialGeometry.ClosestApproach((104.5f, 72f), (104.5f, 90f), (128f, 95.5f), (110f, 95.5f));
        Assert.True(missDist2 > 4f); // stopped before reaching the crossing

        var frontRect = new ReconstructedDungeons.TrialReplayStep(14780101, 14780108, 600, "rect", 30, 60, 0, 0, 40, 0, 0);
        Assert.True(RaidTrialGeometry.InReplayShape(100, 100, 0, frontRect, 120, 115)); // 15 m ahead, 20 m right (within 60 m width)
        Assert.False(RaidTrialGeometry.InReplayShape(100, 100, 0, frontRect, 100, 90)); // behind boss
        var rearRect = frontRect with { Skill = 14780201, WarnEffect = 14780208, YawDeg = 180 };
        Assert.True(RaidTrialGeometry.InReplayShape(100, 100, 0, rearRect, 100, 80));
        Assert.False(RaidTrialGeometry.InReplayShape(100, 100, 0, rearRect, 100, 115));
        var innerCircle = new ReconstructedDungeons.TrialReplayStep(14780501, 14780508, 600, "circle", 20, 0, 0, 0, 40, 0, 0);
        Assert.True(RaidTrialGeometry.InReplayShape(100, 100, 0, innerCircle, 100, 115));
        Assert.False(RaidTrialGeometry.InReplayShape(100, 100, 0, innerCircle, 100, 125));
        var outerRing = new ReconstructedDungeons.TrialReplayStep(14780601, 14780608, 600, "ring", 35, 0, 15, 0, 40, 0, 0);
        Assert.False(RaidTrialGeometry.InReplayShape(100, 100, 0, outerRing, 100, 110)); // inside inner 15 m
        Assert.True(RaidTrialGeometry.InReplayShape(100, 100, 0, outerRing, 100, 125));  // between 15 and 35 m
        Assert.False(RaidTrialGeometry.InReplayShape(100, 100, 0, outerRing, 100, 140)); // outside 35 m

        // Rotating Death Ray beams: static hit/miss, swept arc without tunneling, CCW sweep, +-180 wrap, 4-beam symmetry, range, core.
        Assert.True(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 0, 0, 4, 35, 3, 50, 70));       // straight ahead (+Z, 0 deg)
        Assert.True(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 0, 0, 4, 35, 3, 70, 50));       // right arm (+X, 90 deg)
        Assert.False(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 0, 0, 4, 35, 3, 60, 60));      // 45 deg between arms
        Assert.False(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 0, 0, 4, 35, 3, 50, 90));      // outside 35 m length
        Assert.True(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 0, 0, 4, 35, 3, 50.5f, 50.5f)); // inside emitter core (r <= width/2)
        Assert.True(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 20, 60, 4, 35, 3, 60, 60));     // CW sweep crosses 45 deg between ticks
        Assert.True(RaidTrialGeometry.SpinBeamHit(50, 50, 0, -20, -60, 4, 35, 3, 40, 60));   // CCW sweep crosses -45 deg
        Assert.True(RaidTrialGeometry.SpinBeamHit(50, 50, 170, 0, 25, 1, 35, 3, 48, 30));    // single beam crosses +-180 wrap
        Assert.False(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 0, 15, 4, 35, 3, 60, 60));     // sweep stopped before 45 deg
        // Pharaoh's two-armed line (0 and 180 deg): both arms hit, the side stays safe until the line turns across it.
        Assert.True(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 0, 0, 2, 35, 3, 50, 70));
        Assert.True(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 0, 0, 2, 35, 3, 50, 30));
        Assert.False(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 0, 0, 2, 35, 3, 70, 50));
        Assert.True(RaidTrialGeometry.SpinBeamHit(50, 50, 0, 60, 100, 2, 35, 3, 70, 50));

        // A player who keeps 10 degrees behind a turning beam (10 m out, 3 m wide: 8.6 degrees of half width) is never in
        // it: the turn and the walk are judged together, not the whole arc against where the walk ended.
        var spin = new ReconstructedDungeons.TrialObject(SyntheticNpc, new ReconstructedDungeons.TrialPlace([], [], 0, false, false, false, 0, 0, 0, 0, 0),
            [], false, 0, false, ReconstructedDungeons.TrialUse.None, false, 0, 0, null)
        { Spin = new(0, [], 0, 1, 180, 35, 3) };
        var eye = new TrialUnit
        {
            Unit = new SceneActorUnit { Uid = 1, SceneEntry = 1, X = 0, Z = 0, Face = 0, NpcId = 1, Point = 0, EntityType = 4, Camp = 0, Name = "" },
            Spec = spin,
        };
        var runner = new GameSession(null!, null!);
        (float X, float Z) At(float deg) => (10 * MathF.Sin(deg * MathF.PI / 180), 10 * MathF.Cos(deg * MathF.PI / 180));
        eye.SpinSeen[runner] = At(-10);
        runner.Position.X = At(2.9f).X;
        runner.Position.Z = At(2.9f).Z;
        Assert.False(RaidTrialsService.SweptAlongTheWay(eye, runner, 0, 12.9f));
        Assert.True(RaidTrialGeometry.SpinBeamHit(0, 0, 0, 0, 12.9f, 1, 35, 3, At(2.9f).X, At(2.9f).Z)); // the old whole-arc check would
        eye.SpinSeen[runner] = At(-9.2f); // closer behind, still at least 1.58 m from its line all the way
        runner.Position.X = At(3.7f).X;
        runner.Position.Z = At(3.7f).Z;
        Assert.False(RaidTrialsService.SweptAlongTheWay(eye, runner, 0, 12.9f));
        eye.SpinSeen[runner] = At(20); // standing ahead of the beam as it turns onto her
        runner.Position.X = At(20).X;
        runner.Position.Z = At(20).Z;
        Assert.True(RaidTrialsService.SweptAlongTheWay(eye, runner, 12.9f, 25.8f));
        Assert.False(RaidTrialsService.SweptAlongTheWay(eye, new GameSession(null!, null!), 0, 180)); // never saw it fire
        var still = new GameSession(null!, null!); // standing 34 m out, 2 degrees off the line when it fires: hit at once
        eye.SpinSeen[still] = (34 * MathF.Sin(-2 * MathF.PI / 180), 34 * MathF.Cos(-2 * MathF.PI / 180));
        (still.Position.X, still.Position.Z) = eye.SpinSeen[still];
        Assert.True(RaidTrialsService.SweptAlongTheWay(eye, still, 0, 12.9f));
        var revived = new GameSession(null!, null!); // down while the beam crossed +6 degrees, up after: not hit for it
        eye.SpinSeen[revived] = (34 * MathF.Sin(6 * MathF.PI / 180), 34 * MathF.Cos(6 * MathF.PI / 180));
        (revived.Position.X, revived.Position.Z) = eye.SpinSeen[revived];
        eye.SpinResume.Add(revived); // fell (CombatService.PlayerDied) and is up again by this check: not for the +6 contact
        Assert.False(RaidTrialsService.SweptAlongTheWay(eye, revived, 0, 12.9f));
        eye.SpinSeen[revived] = (34 * MathF.Sin(20 * MathF.PI / 180), 34 * MathF.Cos(20 * MathF.PI / 180));
        (revived.Position.X, revived.Position.Z) = eye.SpinSeen[revived];
        Assert.True(RaidTrialsService.SweptAlongTheWay(eye, revived, 12.9f, 25.8f)); // judged again from then on: hit at 20
        eye.SpinResume.Add(revived); // up again only after the beam ended, standing on its last line: not hit
        (revived.Position.X, revived.Position.Z) = (0, -10); // on the line the beam ends on (180 degrees: -Z)
        Assert.False(RaidTrialsService.SweptAlongTheWay(eye, revived, 180, 180, over: true));
        Assert.False(RaidTrialsService.SweptAlongTheWay(eye, revived, 180, 180, over: true)); // nor at the verdict's last look
        var late = new GameSession(null!, null!); // alive all along, steps onto the last line only after the beam ended
        eye.SpinSeen[late] = (10, 0);
        (late.Position.X, late.Position.Z) = (0, -10);
        Assert.False(RaidTrialsService.SweptAlongTheWay(eye, late, 180, 180, over: true, walkShare: 0));
        eye.SpinSeen[late] = (0, -10); // already on it when the beam ended: hit
        Assert.True(RaidTrialsService.SweptAlongTheWay(eye, late, 180, 180, over: true, walkShare: 0));
    }

    /// <summary>A raid entered alone (test aid), its battle started and its boss fighting the player beside it.</summary>
    private async Task<(long Instance, MonsterUnit Boss)> RaidFight(BotClient bot, int multi, int mark, long scene, int boss)
    {
        await Gm(bot, "!lvl 99");
        await Gm(bot, "!dungeonsolo on");
        await bot.SendGameAsync(DungeonService.Enter, Request(multi, mark, scene));
        Assert.Equal(0, (await Next(bot, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        long instance = await Load(bot, scene);
        if (DungeonService.StartBattleScenes.Contains(scene))
        {
            await bot.SendGameAsync(DungeonService.ModuleButton, new DungeonModuleButtonReq { ButtonId = 1 });
            Assert.Equal(0, (await Next(bot, DungeonService.ModuleButton, DungeonModuleButtonResp.Parser)).Result);
        }
        var actor = await BossIn(instance, boss);
        await OnLoop(async () =>
        {
            // The boss's own blows are not under test: they barely scratch, so the trials' hits are what the player feels.
            actor.Template = actor.Template with { Atk = 1, Matk = 1 };
            await Service<SceneService>().TeleportInMapAsync(Session(bot), new MapPoint(actor.X + 3, actor.Y, actor.Z, actor.Face));
            Service<MonsterService>().Engage(actor, Session(bot));
        });
        return (instance, actor);
    }

    private Task<T[]> InRoom<T>(long instance, Func<T, bool>? match = null) where T : WorldUnit =>
        Service<GameLoop>().InvokeAsync(() => Task.FromResult(Service<World>().AllUnits().OfType<T>()
            .Where(u => u.InstanceId == instance && (match == null || match(u))).ToArray()));

    private async Task<T[]> UntilInRoom<T>(long instance, Func<T, bool> match, int atLeast = 1) where T : WorldUnit =>
        await PollRoom(instance, match, found => found.Length >= atLeast) ?? throw new TimeoutException("The trial's objects did not appear");

    /// <summary>Objects an outcome clears go after its hit reaches the players: wait for them to leave the room.</summary>
    private async Task UntilGoneFromRoom<T>(long instance, Func<T, bool> match) where T : WorldUnit =>
        Assert.Empty(await PollRoom(instance, match, found => found.Length == 0) ?? await InRoom(instance, match));

    /// <summary>The room's matching units once <paramref name="done"/> holds for them, or null after 3 s.</summary>
    private async Task<T[]?> PollRoom<T>(long instance, Func<T, bool> match, Func<T[], bool> done) where T : WorldUnit
    {
        for (int i = 0; i < 150; i++)
        {
            var found = await InRoom(instance, match);
            if (done(found)) return found;
            await Task.Delay(20);
        }
        return null;
    }

    private Task<int> BuffOf(BotClient bot, IReadOnlyList<int> among) => Service<GameLoop>().InvokeAsync(() =>
        Task.FromResult(Session(bot).Buffs.Select(b => b.ConfigId).FirstOrDefault(among.Contains)));

    private static Task<SystemBoardCastMsgNtf> Tip(BotClient bot, int chat) =>
        Next(bot, 1022, SystemBoardCastMsgNtf.Parser, m => m.ChatId == chat);

    private static Task<SkillHitInfo> MechanicHit(BotClient bot, long skill) => Next(bot, CombatService.SkillHit, SkillHitInfo.Parser,
        h => h.SkillId == skill && h.Dsts.Any(d => d.DstID == (long)bot.Self!.Uuid));

    // Names the punishment that landed when a solved trial still hit.
    private static void NoHitOf(BotClient bot, params long[] skills)
    {
        long[] landed = [.. bot.Inbox.Snapshot().Where(e => e.IsGame(CombatService.SkillHit))
            .Select(e => (long)SkillHitInfo.Parser.ParseFrom(e.Body).SkillId).Where(skills.Contains)];
        Assert.True(landed.Length == 0, $"punished by {string.Join(",", landed)}");
    }

    private long MaxHp(BotClient bot) => Service<CharacterService>().Stats(Session(bot))[101];

    // Isti's Ocean Concerto: a note for the player, bubbles sweep inward along their lanes; taking one of your note gives
    // Bubble Movement, each one left at the end reaches the orb for 10% of maximum HP and Suffocation.
    [ClientDataFact]
    public async Task IstisConcertoRewardsTheMatchingBubbleAndPunishesTheOnesLeft()
    {
        int[] notes = [14720201, 14720501, 14720601, 14720701];
        int[] bubbles = [9000004, 9000005, 9000007, 9000006];
        await using var alice = await InWorld("Alice");
        var (instance, _) = await RaidFight(alice, 100101, 1, 3020101, 14720026);
        Pace(25); // 6.25 s concerto window: bubbles visibly move inward along their lanes
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 4110011);
        int note = await BuffOf(alice, notes);
        Assert.NotEqual(0, note);
        int mine = bubbles[Array.IndexOf(notes, note)];
        var shown = await UntilInRoom<SceneActorUnit>(instance, u => bubbles.Contains(u.NpcId), 4);
        Assert.Equal(4, shown.Length); // two per player, at least four
        Assert.All(shown, b => { Assert.Equal(mine, b.NpcId); Assert.Equal(10, b.EntityType); }); // UT_Bullet matching her note
        var first = shown[0];
        // The bubble walks inward along its lane (31081) and keeps the walk on its entity snapshot for late joiners.
        await Next(alice, 31081, MovementChangeNtf.Parser, m => m.Uid == first.Uid && m.MovementInfo?.MovementWalk?.Speed > 0);
        Assert.Equal(MovementType.MoveTypeWalk, first.Entity().MovementInfo?.MoveType);
        // Step ahead along the bubble's inward lane so it meets Alice on its path.
        await WalkAhead(alice, first, 10);
        await UntilBuff(alice, 14720301); // Bubble Movement
        Assert.Equal(3, (await InRoom<SceneActorUnit>(instance, u => bubbles.Contains(u.NpcId))).Length);
        long max = MaxHp(alice);
        var hit = await MechanicHit(alice, 14721101); // three bubbles reach the orb: 30%
        Assert.Equal(max * 30 / 100, hit.Dsts.Single().Damage);
        await UntilBuff(alice, 14721601); // Suffocation
        await UntilGoneFromRoom<SceneActorUnit>(instance, u => bubbles.Contains(u.NpcId));
        Assert.Equal(0, await BuffOf(alice, notes)); // the note ends with the concerto
    }

    /// <summary>A raid's script runs on the loop of its room: while it fights, the other maps' loops run on.</summary>
    [ClientDataFact]
    public async Task WithThreadsARaidsScriptParksNoMapLoop()
    {
        await DisposeAsync();
        _threads = true;
        await InitializeAsync();
        await using var alice = await InWorld("Alice");
        await RaidFight(alice, 100101, 1, 3020101, 14720026);
        Pace(25); // a window of 6.25 s
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 4110011);
        long Parks() => System.Text.Json.JsonSerializer.SerializeToElement(Service<GameLoop>().ParkStats).GetProperty("parks").GetInt64();
        long before = Parks();
        await MechanicHit(alice, 14721101); // the window's ticks, its bubbles moving, its verdict; nothing here enters the loop
        long parked = Parks() - before;
        Assert.True(parked <= 2, $"{parked} parks in a raid's trial");
    }

    private static readonly string[] RaidNames = ["Alice", "Bob", "Cara", "Dan", "Eve", "Fay"];

    // Isti (#772): crossing bubble lanes explode with Suffocation when different colours collide; Underwater Fireworks
    // draws a 5 m red warning circle (14722402) on every player and splashes + knocks up players who stay stacked.
    [ClientDataFact]
    public async Task IstisBubbleLanesExplodeOnCollisionAndFireworksKnocksUpStackedPlayers()
    {
        int[] notes = [14720201, 14720501, 14720601, 14720701];
        var bots = new List<BotClient>(RaidNames.Length);
        try
        {
            foreach (string name in RaidNames)
            {
                var bot = await InWorld(name);
                await Gm(bot, "!lvl 99");
                bots.Add(bot);
            }
            var alice = bots[0];
            var bob = bots[1];
            await alice.SendGameAsync(TeamService.TeamCreate, new TeamCreateReq { TeamType = TeamType.Forty });
            Assert.Equal(0, (await Next(alice, TeamService.TeamCreate, TeamCreateResp.Parser)).Result);
            foreach (var member in bots.Skip(1))
            {
                await alice.SendGameAsync(TeamService.TeamInvite, new InviteIntoTeamReq { Guid = (long)member.Self!.Uuid });
                Assert.Equal(0, (await Next(alice, TeamService.TeamInvite, InviteIntoTeamResp.Parser)).Result);
                var invite = await Next(member, TeamService.TeamNotifyInvitee, NotifyInvitee.Parser);
                await member.SendGameAsync(TeamService.TeamInviteeResp, new InviteeResp
                { TeamId = invite.TeamTotalSimpleInfo.Info.TeamId, IsAgree = true, InviteGuid = (long)alice.Self!.Uuid });
                Assert.Equal(0, (await Next(member, TeamService.TeamInviteeResp, InviteeRespResp.Parser)).Result);
            }

            await alice.SendGameAsync(DungeonService.Enter, Request(100101, 1, 3020101));
            Assert.Equal(0, (await Next(alice, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
            foreach (var member in bots.Skip(1))
            {
                await member.SendGameAsync(DungeonService.Confirm, new ConfirmTeamDungeonReq { IsAgree = true });
                Assert.Equal(0, (await Next(member, DungeonService.Confirm, ConfirmTeamDungeonRsp.Parser)).Result);
            }
            long instance = await Load(alice, 3020101);
            foreach (var member in bots.Skip(1)) await Load(member, 3020101);
            await alice.SendGameAsync(DungeonService.ModuleButton, new DungeonModuleButtonReq { ButtonId = 1 });
            Assert.Equal(0, (await Next(alice, DungeonService.ModuleButton, DungeonModuleButtonResp.Parser)).Result);
            var isti = await BossIn(instance, 14720026);
            await OnLoop(async () =>
            {
                isti.Template = isti.Template with { Atk = 1, Matk = 1 };
                foreach (var bot in bots)
                    await Service<SceneService>().TeleportInMapAsync(Session(bot), new MapPoint(isti.X + 20, isti.Y, isti.Z + 20, 0));
                Service<MonsterService>().Engage(isti, Session(alice));
            });

            // Trial 2: Bubble Burst crossing lanes. Party stays out of the way -> both pairs (152/163 and 62/53) collide -> 2 x 25% = 50%.
            int[] unstableBubbles = [9000010, 9000011, 9000013, 9000012];
            Pace(35);
            await Gm(alice, "!raidtrial 2");
            await Tip(alice, 4609);
            var burst = await UntilInRoom<SceneActorUnit>(instance, u => unstableBubbles.Contains(u.NpcId), 4);
            Assert.All(burst, b => Assert.Equal(10, b.EntityType)); // UT_Bullet unstable bubble prefabs
            int aliceNote = await BuffOf(alice, notes);
            int bobNote = await BuffOf(bob, notes);
            Assert.NotEqual(0, aliceNote);
            Assert.NotEqual(0, bobNote);
            long max = MaxHp(alice);
            var boom = await MechanicHit(alice, 14721101);
            Assert.Equal(max * 50 / 100, boom.Dsts.Single().Damage);
            await UntilBuff(alice, 14721601); // Suffocation (forbids walk and skills)
            Assert.True(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Service<BuffService>().HasForbidden(Session(alice), ForbiddenState.Walk))));
            await UntilBuffGone(alice, aliceNote);

            foreach (var bot in bots) await Gm(bot, "!hp 999999999");
            Pace(30);
            await Gm(alice, "!raidtrial 3");
            // Every player receives the 5 m red circle warning (EffectData 14722402), refreshed halfway through the 4 s window.
            await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser,
                e => e.EffectId == 14722402 && e.TargetId == (long)alice.Self!.Uuid);
            await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser,
                e => e.EffectId == 14722402 && e.TargetId == (long)bob.Self!.Uuid);
            // Stacked together within 5 m -> Wave Splash (35% HP) + Knock-Up (901801).
            var splash = await MechanicHit(alice, 14721201);
            Assert.Equal(max * 35 / 100, splash.Dsts.Single().Damage);
            await UntilBuff(alice, 901801); // Knock-Up
            Assert.True(alice.Inbox.Snapshot().Count(e => e.IsGame(CombatService.SkillEffect)
                && SkillEffectDisplayNotify.Parser.ParseFrom(e.Body) is var w
                && w.EffectId == 14722402 && w.TargetId == (long)alice.Self!.Uuid) >= 2);
        }
        finally
        {
            foreach (var bot in bots) await bot.DisposeAsync();
        }
    }

    private Task WalkTo(BotClient bot, WorldUnit at) => Gm(bot, FormattableString.Invariant($"!actors walk {at.X} {at.Z}"));

    // Nasha's dance test: a dancer in a circle when the 15 s run out keeps up (Perfect State and her praise).
    [ClientDataFact]
    public async Task NashasDancerInTheCircleKeepsUp()
    {
        await using var alice = await InWorld("Alice");
        var (instance, _) = await RaidFight(alice, 100101, 2, 3020102, 14740100);
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 4618);
        Assert.Equal("2", (await Tip(alice, 4611)).ParamList[1].Params[0]); // 15 s at the test pace: the window's seconds
        var circle = Assert.Single(await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 14740002));
        Assert.Equal(4, circle.EntityType); // a trigger, as NPCConfig types it
        await WalkTo(alice, circle);
        await Tip(alice, 4616); // "someone who can keep up with my steps"
        await UntilBuff(alice, 14742501); // Perfect State
        Assert.Empty(await InRoom<SceneActorUnit>(instance, u => u.NpcId == 14740002));
    }

    // Ilmo's Beat Prison: the notes are picked up from their NPCs; every circle lit by its note raises the barrier.
    [ClientDataFact]
    public async Task IlmosBeatPrisonIsSolvedByLightingEveryCircleWithItsNote()
    {
        int[] pickups = [14760001, 14760002, 14760003, 14760004], circles = [14760005, 14760006, 14760007, 14760008];
        int[] notes = [14760001, 14760101, 14760201, 14760301];
        await using var alice = await InWorld("Alice");
        var (instance, _) = await RaidFight(alice, 100101, 3, 3020103, 14761100);
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 4603);
        var shown = await UntilInRoom<SceneActorUnit>(instance, u => circles.Contains(u.NpcId), 2);
        var notesShown = await UntilInRoom<SceneActorUnit>(instance, u => pickups.Contains(u.NpcId), 4);
        // Walking into a circle without its note lights nothing.
        await WalkTo(alice, shown[0]);
        Assert.Equal(2, (await InRoom<SceneActorUnit>(instance, u => circles.Contains(u.NpcId))).Length);
        foreach (var circle in shown)
        {
            int color = Array.IndexOf(circles, circle.NpcId);
            var pickup = notesShown.Single(n => n.NpcId == pickups[color]);
            await WalkTo(alice, pickup);
            long interaction = Service<DungeonCatalog>().Interactions(pickup.NpcId).Single();
            await alice.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq
            { NpcUid = pickup.Uid, InteractionId = (int)interaction, SceneConfigId = 3020103 });
            Assert.Equal(0, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser, r => r.Req.NpcUid == pickup.Uid)).Result);
            for (int i = 0; i < 100 && await BuffOf(alice, notes) != notes[color]; i++) await Task.Delay(20);
            Assert.Equal(notes[color], await BuffOf(alice, notes));
            await WalkTo(alice, circle);
        }
        for (int i = 0; i < 100 && await BuffOf(alice, [14761401]) == 0; i++) await Task.Delay(20);
        Assert.Equal(14761401, await BuffOf(alice, [14761401])); // Green Energy Barrier
        Assert.Empty(await InRoom<SceneActorUnit>(instance, u => circles.Contains(u.NpcId) || pickups.Contains(u.NpcId)));
        NoHitOf(alice, 14769000);
    }

    // Mirko: a lone tester gets one safe zone (the two-zone line); leaving it empty lets the beat explode. Then the
    // instruments of her colour stand at the edge; left alive, each plays its full-field AOE.
    [ClientDataFact]
    public async Task MirkosEmptySafeZoneAndLiveInstrumentsCostHp()
    {
        await using var alice = await InWorld("Alice");
        var (instance, _) = await RaidFight(alice, 100101, 4, 3020108, 14780007);
        long max = MaxHp(alice);
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 4622);
        Assert.Single(await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 14780006));
        Assert.Equal(max * 50 / 100, (await MechanicHit(alice, 14782101)).Dsts.Single().Damage);

        await Gm(alice, "!raidtrial 2");
        await Tip(alice, 4607);
        int note = await BuffOf(alice, [14788001, 14788101]);
        int horn = note == 14788001 ? 14780014 : 14780015;
        var instruments = await UntilInRoom<MonsterUnit>(instance, m => m.Template.NpcId is 14780014 or 14780015, 2);
        Assert.All(instruments, m => Assert.Equal(horn, m.Template.NpcId)); // alone: both of her colour
        Assert.All(instruments, m => Assert.Equal(0, m.Template.SpeedCm)); // they stand
        var aoe = await MechanicHit(alice, 14783501);
        Assert.Equal(max * 40 / 100, aoe.Dsts.Single().Damage); // two left: 2 x 20%
        await UntilGoneFromRoom<MonsterUnit>(instance, m => m.Template.NpcId is 14780014 or 14780015 && !m.Dead);
    }

    private static readonly long[] MirkoReverseReplay = [14780601, 14780501, 14780201, 14780101];
    private static readonly int[] MirkoReverseWarnings = [14780608, 14780508, 14780208, 14780108];

    // Mirko (#771): Compose Movement opens the four corner circles (tip 4606); entering them in any chosen order records
    // their skills and Perform Movement (tip 4608, 14783701) replays them in that exact order with ground warnings,
    // hitting anyone inside. A second Compose rotates to the remaining skills in the pool (Left/Right rects).
    [ClientDataFact]
    public async Task MirkosComposeMovementRecordsCircleOrderAndReplaysSkillsInOrder()
    {
        await using var alice = await InWorld("Alice");
        var (instance, mirko) = await RaidFight(alice, 100102, 4, 3020104, 14780005);
        long max = MaxHp(alice);
        Pace(25); // 7.5 s compose window, 625 ms replay steps
        await Gm(alice, "!raidtrial 3");
        await Tip(alice, 4606);
        var circles = (await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 14780006, 4))
            .OrderBy(u => u.Uid).ToArray();
        Assert.Equal(4, circles.Length);
        // Step into the circles in reverse order (3, 2, 1, 0): Outer Ring, Inner Circle, Rear Rect, Front Rect.
        for (int i = circles.Length - 1; i >= 0; i--)
        {
            await WalkTo(alice, circles[i]);
            await Tip(alice, 4601); // "You collected this note"
        }
        await Tip(alice, 4608); // "The Boss will use the recorded skills"
        // Stand beside Mirko (within 20 m Inner Circle 14780501) so the replay hits.
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(Session(alice), new MapPoint(mirko.X + 3, mirko.Y, mirko.Z, 0)));
        var replayed = new List<long>();
        foreach (long expected in MirkoReverseReplay)
        {
            var cast = await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser,
                u => u.SrcID == mirko.Uid && u.SkillID is >= 14780101 and <= 14780601);
            replayed.Add(cast.SkillID);
            Assert.Equal(expected, cast.SkillID);
        }
        Assert.Equal(MirkoReverseReplay, replayed);
        await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser,
            w => w.SourceId == mirko.Uid && w.EffectId == 14780108);
        int[] warnings = [.. alice.Inbox.Snapshot().Where(e => e.IsGame(CombatService.SkillEffect))
            .Select(e => SkillEffectDisplayNotify.Parser.ParseFrom(e.Body))
            .Where(w => w.SourceId == mirko.Uid && MirkoReverseWarnings.Contains(w.EffectId))
            .Select(w => w.EffectId)];
        Assert.Equal(MirkoReverseWarnings, warnings);
        var hit = await MechanicHit(alice, 14780501);
        Assert.Equal(max * 40 / 100, hit.Dsts.Single().Damage);
        NoHitOf(alice, 14782101); // all four circles activated: no unfinished-melody explosion

        // Second Compose rotates into the remaining pool entries (Left/Right rects 14780301/14780401); !raidtrial stop aborts cleanly.
        await Gm(alice, "!raidtrial 3");
        await Tip(alice, 4606);
        var nextCircles = (await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 14780006, 4))
            .OrderBy(u => u.Uid).ToArray();
        await WalkTo(alice, nextCircles[0]);
        await Tip(alice, 4601);
        await Gm(alice, "!raidtrial stop");
        Assert.Empty(await InRoom<SceneActorUnit>(instance, u => u.NpcId == 14780006));
    }

    private async Task Strike(BotClient bot, MonsterUnit target)
    {
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(Session(bot), new MapPoint(target.X + 1, target.Y, target.Z, target.Face)));
        await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = target.Uid });
        Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
    }

    // At the tests' 10% pace a trial's buff can come and go between two looks, so its notice is what is waited for.
    private static Task<BuffUpdateNotify> UntilBuff(BotClient bot, int buff) =>
        Next(bot, BuffService.BuffUpdate, BuffUpdateNotify.Parser, n => n.Buffs.Any(b => b.ConfigId == buff));

    private async Task UntilBuffGone(BotClient bot, int buff)
    {
        for (int i = 0; i < 200 && await BuffOf(bot, [buff]) != 0; i++) await Task.Delay(20);
        Assert.Equal(0, await BuffOf(bot, [buff]));
    }

    // Orc Hero: the blade picked up and brought to him breaks his raised shield (no full-screen AOE); the dropped shield
    // covers its carrier from the kunai.
    [ClientDataFact]
    public async Task OrcHerosBladeBreaksHisShieldAndTheShieldBlocksTheKunai()
    {
        await using var alice = await InWorld("Alice");
        var (instance, orc) = await RaidFight(alice, 50101, 2, 3120101, 43100003);
        await Gm(alice, "!raidtrial 1");
        Assert.Equal("2", (await Tip(alice, 4311)).ParamList[1].Params[0]);
        var blade = Assert.Single(await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 43100002));
        await WalkTo(alice, blade);
        await Tip(alice, 4314404); // "Use the skill granted by the giant blade while facing Orc Hero!"
        await UntilBuff(alice, 4310401);
        await Strike(alice, orc);
        await Tip(alice, 4314405); // the shield broke and dropped
        await UntilBuffGone(alice, 4310401);
        Assert.True(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(orc.BusyUntilMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))); // staggered

        await Gm(alice, "!raidtrial 2");
        await Tip(alice, 4314406);
        await UntilBuff(alice, 4311601); // alone, she is the marked one
        var shield = Assert.Single(await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 43100004));
        await WalkTo(alice, shield);
        await UntilBuff(alice, 4310601);
        await UntilBuffGone(alice, 4311601); // the trial is over

        await Gm(alice, "!raidtrial 3"); // Blade Deflection: alone, nobody for the kunai to ricochet to
        for (int i = 0; i < 100 && await BuffOf(alice, [4311601]) == 0; i++) await Task.Delay(20);
        Assert.Equal(4311601, await BuffOf(alice, [4311601]));
        await UntilBuffGone(alice, 4311601);
        NoHitOf(alice, 4311801, 4312501, 4310901);
    }

    // Drake: a barrel landing on a ghost ship sinks it; the ship left charges its lane and hits whoever stands in it.
    // Then the puppets left at the end strike everyone.
    [ClientDataFact]
    public async Task DrakesBarrelsSinkAShipAndTheOtherChargesItsLane()
    {
        await using var alice = await InWorld("Alice");
        var (instance, drake) = await RaidFight(alice, 50101, 3, 3120201, 43200006);
        long max = MaxHp(alice);
        await Gm(alice, "!raidtrial 1");
        Assert.Equal("2", (await Tip(alice, 5002)).ParamList[1].Params[0]);
        var ships = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 43200007, 2);
        Assert.Equal(2, ships.Length);
        Assert.All(ships, s => Assert.Equal(10, s.EntityType)); // a bullet unit, as NPCConfig types it
        var barrels = drake.Template.Skills!.Skills.Single(k => k.Id == 4323101);
        await OnLoop(async () =>
        {
            await Service<CombatService>().BossAreaLanded.InvokeAsync(drake, barrels, ships[1].Pos, ships[1].Pos, 0);
        });
        Assert.Single(await InRoom<SceneActorUnit>(instance, u => u.NpcId == 43200007));
        // 20 m ahead of the other ship, in its lane.
        double turn = ships[0].Face * Math.PI / 180;
        await Gm(alice, FormattableString.Invariant($"!actors walk {ships[0].X + 20 * (float)Math.Sin(turn)} {ships[0].Z + 20 * (float)Math.Cos(turn)}"));
        Assert.Equal(max * 60 / 100, (await MechanicHit(alice, 4323201)).Dsts.Single().Damage);

        await Gm(alice, "!hp 999999999");
        await Gm(alice, "!raidtrial 2");
        await Tip(alice, 5001);
        var puppets = await UntilInRoom<MonsterUnit>(instance, m => m.Template.NpcId == 43200001 && !m.Dead, 2);
        Assert.Equal(2, puppets.Length); // at least two
        Assert.Equal(max * 30 / 100, (await MechanicHit(alice, 4321501)).Dsts.Single().Damage);
    }

    /// <summary>Breaks a trial's destructible object with one hit (its HP brought down first).</summary>
    private async Task Break(BotClient bot, MonsterUnit target)
    {
        await OnLoop(() => { target.Hp = 1; return Task.CompletedTask; });
        await Strike(bot, target);
        await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.Dsts.Any(d => d.DstID == target.Uid && d.IsDead));
    }

    // Moonlight Flower: the bell cage on the marked player is broken in time; the charged bell (shown for a moment, then
    // shuffled in view) is the one to break; her spotlights hunt the players; the charged bells go off before the others.
    [ClientDataFact]
    public async Task MoonlightFlowersBellsShuffleHerSpotlightsHuntAndChargedBellsBlowFirst()
    {
        await using var alice = await InWorld("Alice");
        var (instance, _) = await RaidFight(alice, 50103, 2, 3120801, 4380000);
        long max = MaxHp(alice);
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 5005);
        await UntilBuff(alice, 4382301);
        var cage = Assert.Single(await UntilInRoom<MonsterUnit>(instance, m => m.Template.NpcId == 4380002 && !m.Dead));
        await Break(alice, cage);
        await UntilBuffGone(alice, 4382301); // set free

        await Gm(alice, "!raidtrial 2");
        await Tip(alice, 5007);
        var bells = await UntilInRoom<MonsterUnit>(instance, m => m.Template.NpcId == 4380004 && !m.Dead, 3);
        var charged = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(
            (MonsterUnit)Session(alice).DungeonAttempt!.Raid!.Active!.Objects.Single(o => o.Chosen).Unit));
        // The charged bell glows so it can be followed (4380649); then two bells trade places in view on 4380616.
        await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser, n => n.EffectId == 4380649 && n.SourceId == charged.Uid);
        var swap = await Next(alice, CombatService.SkillMove, SkillStartMoveNotify.Parser, m => m.SkillConfigId == 4380601 && m.EffectId == 4380616);
        var back = await Next(alice, CombatService.SkillMove, SkillStartMoveNotify.Parser, m => m.SkillConfigId == 4380601 && m.EntityID != swap.EntityID);
        Assert.All([swap, back], m => Assert.Contains(bells, b => (long)m.EntityID == b.Uid));
        Assert.Equal(swap.StartPos.X, back.EndPos.X, 0.01f); // they trade places
        Assert.Equal(swap.EndPos.X, back.StartPos.X, 0.01f);
        await Break(alice, charged);
        await UntilNoTrial(alice);
        Assert.Empty(await InRoom<MonsterUnit>(instance, m => m.Template.NpcId == 4380004 && !m.Dead));

        await Gm(alice, "!raidtrial 3");
        await Tip(alice, 5006);
        var spotlights = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4380006, 6);
        Assert.Equal(6, spotlights.Length); // two sets of two per player, at least three each
        // They come for her: a walk toward where she stands.
        await Next(alice, GameAoiSink.MovementChange, MovementChangeNtf.Parser, m => spotlights.Any(u => u.Uid == m.Uid)
            && m.MovementInfo.MoveType == MovementType.MoveTypeWalk && m.MovementInfo.MovementWalk.Speed > 0);
        Assert.Equal(max * 35 / 100, (await MechanicHit(alice, 4380701)).Dsts.Single().Damage);
        await UntilBuff(alice, 4381901); // Blind
        NoHitOf(alice, 4380501, 4380601);
        await UntilNoTrial(alice);
        Assert.Single(alice.Inbox.Snapshot(), e => e.IsGame(CombatService.SkillHit) && SkillHitInfo.Parser.ParseFrom(e.Body) is var h
            && h.SkillId == 4380701 && h.Dsts.Any(d => d.DstID == (long)alice.Self!.Uuid)); // caught once a trial

        // The charged bells (two of four) go off first; the others when the window closes. Beside one of each: hit twice.
        await Gm(alice, "!hp 999999999");
        await Gm(alice, "!raidtrial 4");
        await Tip(alice, 5008);
        await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4380008, 4);
        var (early, late) = await Service<GameLoop>().InvokeAsync(() =>
        {
            var objects = Session(alice).DungeonAttempt!.Raid!.Active!.Objects;
            return Task.FromResult((objects.Where(o => o.Early).Select(o => o.Unit).ToArray(), objects.Where(o => !o.Early).Select(o => o.Unit).ToArray()));
        });
        Assert.Equal((2, 2), (early.Length, late.Length));
        // The charged ones glow (4380876) under the short circle (4380878), the others under the long one (4380877).
        foreach (var (unit, effect) in early.SelectMany(u => new[] { (u, 4380876), (u, 4380878) }).Concat(late.Select(u => (u, 4380877))))
            await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser, n => n.SourceId == unit.Uid && n.EffectId == effect);
        await WalkTo(alice, early[0]);
        Assert.Equal(max * 40 / 100, (await MechanicHit(alice, 4380801)).Dsts.Single().Damage);
        Assert.Empty(await InRoom<SceneActorUnit>(instance, u => early.Any(e => e.Uid == u.Uid))); // gone off
        await WalkTo(alice, late[0]);
        Assert.Equal(max * 40 / 100, (await MechanicHit(alice, 4380801)).Dsts.Single().Damage);
    }

    // A hunting object walks from where it set out along its velocity, and stops at the end of its walk.
    [Fact]
    public void AHuntingObjectWalksItsLegAndStops()
    {
        var spec = new ReconstructedDungeons.TrialObject(SyntheticNpc, new ReconstructedDungeons.TrialPlace([], [], 0, false, false, false, 0, 0, 0, 0, 0),
            [], false, 0, false, ReconstructedDungeons.TrialUse.None, false, 0, 0, null)
        { Chase = new(2000, 4, 0) };
        var spotlight = new TrialUnit
        {
            Unit = new SceneActorUnit { Uid = 1, SceneEntry = 1, X = 0, Z = 0, Face = 0, NpcId = 1, Point = 0, EntityType = 10, Camp = 0, Name = "" },
            Spec = spec, FromX = 10, FromZ = 20, DirX = 0, DirZ = 4, StartMs = 1000, EndMs = 3000,
        };
        Assert.Equal((10f, 20f), RaidTrialGeometry.HuntPosition(spotlight, 500)); // not set out yet
        Assert.Equal((10f, 24f), RaidTrialGeometry.HuntPosition(spotlight, 2000));
        Assert.Equal((10f, 28f), RaidTrialGeometry.HuntPosition(spotlight, 9000)); // the walk is over: it waits there
    }

    // Golden Thief Bug: a wormhole takes the player to the next one; a storm sweeps its lane and hits whom it reaches on the
    // way. A burrow takes the player out of the other one; lured onto a burrow when the count ends, he burrows there
    // instead of sweeping the field.
    [ClientDataFact]
    public async Task GoldenThiefBugsWormholesCarryAndHisBurrowIsLured()
    {
        await using var alice = await InWorld("Alice");
        var (instance, bug) = await RaidFight(alice, 50101, 1, 3120401, 4300001);
        long max = MaxHp(alice);
        Pace(50); // the wormhole needs a little time
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 4802);
        var storms = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4300004, 2);
        var walk = await Next(alice, GameAoiSink.MovementChange, MovementChangeNtf.Parser, m => m.Uid == storms[0].Uid);
        Assert.Equal(MovementType.MoveTypeWalk, walk.MovementInfo.MoveType); // it sweeps its 60 m lane in the window
        Assert.True(walk.MovementInfo.MovementWalk.Speed > 0);
        Assert.Equal(storms[0].Face, walk.MovementInfo.MovementWalk.Dir);
        Assert.Equal(60, walk.MovementInfo.MovementWalk.Speed * walk.MovementInfo.MoveDuration / 1000, 1);
        var holes = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4300007, 4);
        Assert.Equal(4, holes.Length);
        await WalkTo(alice, holes[0]);
        long interaction = Service<DungeonCatalog>().Interactions(4300007)[0];
        await alice.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq
        { NpcUid = holes[0].Uid, InteractionId = (int)interaction, SceneConfigId = 3120401 });
        Assert.Equal(0, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser, r => r.Req.NpcUid == holes[0].Uid)).Result);
        for (int i = 0; i < 100 && MonsterService.Distance(Session(alice).Position.X, Session(alice).Position.Z, holes[0].X, holes[0].Z) < 10; i++)
            await Task.Delay(20);
        Assert.True(MonsterService.Distance(Session(alice).Position.X, Session(alice).Position.Z, holes[0].X, holes[0].Z) >= 10); // came out of another

        // 20 m into a fresh storm's lane, ahead of its body: it reaches her while the window is still open.
        var earlier = alice.Inbox.Snapshot().ToHashSet(ReferenceEqualityComparer.Instance);
        await Gm(alice, "!raidtrial 1");
        var fresh = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4300004 && !storms.Contains(u), 2);
        double turn = fresh[0].Face * Math.PI / 180;
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(Session(alice), new MapPoint(
            fresh[0].X + 20 * (float)Math.Sin(turn), fresh[0].Y, fresh[0].Z + 20 * (float)Math.Cos(turn), 0)));
        var swept = SkillHitInfo.Parser.ParseFrom((await alice.Inbox.WaitAsync(e => !earlier.Contains(e) && e.IsGame(CombatService.SkillHit)
            && SkillHitInfo.Parser.ParseFrom(e.Body).SkillId == 4305201, Wait)).Body);
        Assert.Equal(max * 40 / 100, swept.Dsts.Single(d => d.DstID == (long)alice.Self!.Uuid).Damage);
        Assert.True(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Session(alice).DungeonAttempt!.Raid!.Active is { } run
            && run.Swept.Contains(Session(alice)))));

        await Gm(alice, "!hp 999999999");
        await Gm(alice, "!raidtrial 2");
        await Tip(alice, 4803);
        Assert.Equal("8", (await Tip(alice, 4809)).ParamList[1].Params[0]); // 15 s at half pace
        var burrows = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4300002, 2);
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(Session(alice), new MapPoint(burrows[0].X, burrows[0].Y, burrows[0].Z, 0)));
        long enter = Service<DungeonCatalog>().Interactions(4300002)[0];
        await alice.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq
        { NpcUid = burrows[0].Uid, InteractionId = (int)enter, SceneConfigId = 3120401 });
        Assert.Equal(0, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser, r => r.Req.NpcUid == burrows[0].Uid)).Result);
        await Next(alice, GameAoiSink.MovementChange, MovementChangeNtf.Parser, m => m.Uid == (long)alice.Self!.Uuid
            && MonsterService.Distance(m.MovementInfo.Pos.X, m.MovementInfo.Pos.Z, burrows[1].X, burrows[1].Z) < 2); // out of the other

        Pace(10);
        await Gm(alice, "!raidtrial 2");
        await Tip(alice, 4803);
        Assert.Equal("2", (await Tip(alice, 4809)).ParamList[1].Params[0]);
        var burrow = (await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4300002 && !burrows.Contains(u), 2))[0];
        await OnLoop(async () =>
        {
            await Service<SceneService>().TeleportInMapAsync(Session(alice), new MapPoint(burrow.X, burrow.Y, burrow.Z, 0));
            // The tank brings him onto it (pinned there: the test does not drive his chase).
            bug.Moving = false;
            bug.X = burrow.X + 1;
            bug.Z = burrow.Z;
            bug.BusyUntilMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000;
        });
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == bug.Uid && u.SkillID == 4305901); // he burrows
        await UntilGone(instance, 4300002);
        NoHitOf(alice, 4305301);
    }

    /// <summary>The scripted pace (percent of the real timing) for what follows.</summary>
    private void Pace(int percent) => Service<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value.ScriptedScenePacePercent = percent;

    /// <summary>Walks a player <paramref name="metres"/> ahead of an object along its facing (into its lane).</summary>
    private Task WalkAhead(BotClient bot, WorldUnit from, float metres)
    {
        double turn = from.Face * Math.PI / 180;
        return Gm(bot, FormattableString.Invariant($"!actors walk {from.X + metres * (float)Math.Sin(turn)} {from.Z + metres * (float)Math.Cos(turn)}"));
    }

    // Mistress: her hornets charge across their lanes, the advancing rows knock back whoever they reach, and the targeted
    // zone bursts into eight hornet lanes; at half HP she grows angry.
    [ClientDataFact]
    public async Task MistresssHornetsChargeTheirLanesKnockBackAndBurstInEightDirections()
    {
        await using var alice = await InWorld("Alice");
        var (instance, mistress) = await RaidFight(alice, 50102, 1, 3120301, 4330001);
        long max = MaxHp(alice);
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 4314409);
        var hornets = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4330006, 8);
        Assert.Equal(8, hornets.Length); // four from the north, four from the west
        var charge = await Next(alice, GameAoiSink.MovementChange, MovementChangeNtf.Parser, m => m.Uid == hornets[0].Uid);
        Assert.Equal(60, charge.MovementInfo.MovementWalk.Speed * charge.MovementInfo.MoveDuration / 1000, 1); // across the field
        await WalkAhead(alice, hornets[0], 30);
        Assert.Equal(max * 40 / 100, (await MechanicHit(alice, 4331301)).Dsts.Single().Damage);
        // A second wave of rows follows 6 s after the first, and the first is gone once across.
        var second = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4330006 && !hornets.Contains(u), 8);
        Assert.Equal(8, second.Length);
        await UntilGone(instance, u => u is SceneActorUnit row && hornets.Contains(row));

        // The advancing row reaches her: a hit, and a push ahead of it along its facing on the knockback 4339915.
        await Gm(alice, "!hp 999999999");
        var before = alice.Inbox.Snapshot().ToHashSet(ReferenceEqualityComparer.Instance);
        await Gm(alice, "!raidtrial 2");
        await Tip(alice, 4314409);
        var rows = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4330006 && !hornets.Contains(u) && !second.Contains(u), 5);
        Assert.Equal(5, rows.Length); // one gap
        await WalkAhead(alice, rows[0], 30);
        var pushed = await Next(alice, CombatService.SkillMove, SkillStartMoveNotify.Parser, m => m.EntityID == (ulong)alice.Self!.Uuid);
        Assert.Equal(4339915, pushed.EffectId);
        double along = rows[0].Face * Math.PI / 180;
        float dx = pushed.EndPos.X - pushed.StartPos.X, dz = pushed.EndPos.Z - pushed.StartPos.Z;
        Assert.True(dx * Math.Sin(along) + dz * Math.Cos(along) > 1); // ahead of the row
        Assert.Contains(alice.Inbox.Snapshot(), e => !before.Contains(e) && e.IsGame(CombatService.SkillHit)
            && SkillHitInfo.Parser.ParseFrom(e.Body).SkillId == 4331601);

        // A ring where she stands, eight lanes 45 degrees apart out of it, then a charge down each.
        await Gm(alice, "!hp 999999999");
        await Gm(alice, "!raidtrial 3");
        await Tip(alice, 4314410);
        var ring = await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser, w => w.EffectId == 4339951);
        var lanes = new List<SkillEffectDisplayNotify>();
        for (int i = 0; i < 8; i++)
            lanes.Add(await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser,
                w => w.EffectId == 4339952 && lanes.All(l => l.Angle != w.Angle)));
        Assert.All(lanes, l => Assert.True(MonsterService.Distance(l.TargetPos.X, l.TargetPos.Z, ring.TargetPos.X, ring.TargetPos.Z) < 0.01));
        float first = lanes.Min(l => l.Angle);
        Assert.Equal(Enumerable.Range(0, 8).Select(i => MathF.Round(first + i * 45)), lanes.Select(l => MathF.Round(l.Angle)).Order());
        var flyers = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4330005, 8);
        Assert.Equal(8, flyers.Length);
        Assert.Equal(max * 45 / 100, (await MechanicHit(alice, 4331501)).Dsts.Single().Damage);
        await UntilGone(instance, 4330005); // across: no hazard left at the lanes' ends

        await Gm(alice, "!hp 999999999");
        await OnLoop(() => { mistress.Hp = mistress.Template.MaxHp * 49 / 100; return Task.CompletedTask; });
        await Tip(alice, 4314411); // angry at half HP
        await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4330006, 4);
    }

    // Maya's Silk Spit with five players: four are tied in two pairs by the silk line; a pair pulled apart is drawn together
    // on 4340810 and its line turns red; the trial's end takes the lines away.
    [ClientDataFact]
    public async Task MayasSilkSpitTiesPairsAndDrawsAStretchedPairTogether()
    {
        var bots = new List<BotClient>(5);
        try
        {
            foreach (string name in RaidNames.Take(5))
            {
                var bot = await InWorld(name);
                await Gm(bot, "!lvl 99");
                bots.Add(bot);
            }
            var alice = bots[0];
            await alice.SendGameAsync(TeamService.TeamCreate, new TeamCreateReq { TeamType = TeamType.Five });
            Assert.Equal(0, (await Next(alice, TeamService.TeamCreate, TeamCreateResp.Parser)).Result);
            foreach (var member in bots.Skip(1))
            {
                await alice.SendGameAsync(TeamService.TeamInvite, new InviteIntoTeamReq { Guid = (long)member.Self!.Uuid });
                Assert.Equal(0, (await Next(alice, TeamService.TeamInvite, InviteIntoTeamResp.Parser)).Result);
                var invite = await Next(member, TeamService.TeamNotifyInvitee, NotifyInvitee.Parser);
                await member.SendGameAsync(TeamService.TeamInviteeResp, new InviteeResp
                { TeamId = invite.TeamTotalSimpleInfo.Info.TeamId, IsAgree = true, InviteGuid = (long)alice.Self!.Uuid });
                Assert.Equal(0, (await Next(member, TeamService.TeamInviteeResp, InviteeRespResp.Parser)).Result);
            }
            await alice.SendGameAsync(DungeonService.Enter, Request(50102, 2, 3120501));
            Assert.Equal(0, (await Next(alice, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
            foreach (var member in bots.Skip(1))
            {
                await member.SendGameAsync(DungeonService.Confirm, new ConfirmTeamDungeonReq { IsAgree = true });
                Assert.Equal(0, (await Next(member, DungeonService.Confirm, ConfirmTeamDungeonRsp.Parser)).Result);
            }
            long instance = await Load(alice, 3120501);
            foreach (var member in bots.Skip(1)) await Load(member, 3120501);
            var maya = await BossIn(instance, 4340005);
            await OnLoop(async () =>
            {
                maya.Template = maya.Template with { Atk = 1, Matk = 1 };
                foreach (var bot in bots)
                    await Service<SceneService>().TeleportInMapAsync(Session(bot), new MapPoint(maya.X + 3, maya.Y, maya.Z, maya.Face));
                Service<MonsterService>().Engage(maya, Session(alice));
            });

            await Gm(alice, "!raidtrial 2");
            var tied = await Next(alice, WorldCoreService.CustomChange, CustomDataChange.Parser,
                c => c.EntityId == maya.Uid && c.CustomDatas.Any(d => d.Id == 64 && d.CustomParam.ListLongParam.Count == 8));
            var lines = tied.CustomDatas.Single(d => d.Id == 64).CustomParam.ListLongParam;
            Assert.Equal([4349903L, 4349903L], [lines[2], lines[6]]); // two pairs, each a silk line
            var pairs = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Session(alice).DungeonAttempt!.Raid!.Active!.Pairs
                .Select(p => (p.A, p.B)).ToArray()));
            Assert.Equal(2, pairs.Length);

            // One of the first pair walks 15 m off: both are drawn together, their line red for a moment.
            var (a, b) = pairs[0];
            float mx = b.Position.X + 7.5f, mz = b.Position.Z; // where they are drawn to: half way
            await OnLoop(() => Service<SceneService>().TeleportInMapAsync(a, new MapPoint(mx + 7.5f, b.Position.Y, mz, 0)));
            foreach (var who in new[] { a, b }) // both are drawn, each to 1 m from their midpoint
            {
                var drawn = await Next(alice, CombatService.SkillMove, SkillStartMoveNotify.Parser,
                    m => m.EffectId == 4340810 && (long)m.EntityID == who.Role!.Id);
                Assert.Equal(1, MonsterService.Distance(drawn.EndPos.X, drawn.EndPos.Z, mx, mz), 0.3);
            }
            await Next(alice, WorldCoreService.CustomChange, CustomDataChange.Parser,
                c => c.EntityId == maya.Uid && c.CustomDatas.Any(d => d.Id == 64 && d.CustomParam.ListLongParam.Contains(4349904)));

            await Gm(alice, "!raidtrial stop");
            await Next(alice, WorldCoreService.CustomChange, CustomDataChange.Parser,
                c => c.EntityId == maya.Uid && c.CustomDatas.Any(d => d.Id == 64 && d.CustomParam.ListLongParam.Count == 0));
        }
        finally
        {
            foreach (var bot in bots) await bot.DisposeAsync();
        }
    }

    /// <summary>Walks a player into an object's shadow: <paramref name="metres"/> past it as seen from the boss.</summary>
    private Task WalkBehind(BotClient bot, WorldUnit cover, MonsterUnit boss, float metres)
    {
        float dx = cover.X - boss.X, dz = cover.Z - boss.Z, d = MathF.Sqrt(dx * dx + dz * dz);
        return Gm(bot, FormattableString.Invariant($"!actors walk {cover.X + dx / d * metres} {cover.Z + dz / d * metres}"));
    }

    // Maya: the stone pillar's shadow keeps the quicksand off; the mist petrifies whoever stands in it; at 40% the meteors.
    [ClientDataFact]
    public async Task MayasPillarsShelterFromTheQuicksandAndHerMistPetrifies()
    {
        await using var alice = await InWorld("Alice");
        var (instance, maya) = await RaidFight(alice, 50102, 2, 3120501, 4340005);
        long max = MaxHp(alice);
        // 15 m out, she is drawn back to 5 m from Maya first (4340810).
        await OnLoop(() => Service<SceneService>().TeleportInMapAsync(Session(alice), new MapPoint(maya.X + 15, maya.Y, maya.Z, 0)));
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 5201);
        var pulled = await Next(alice, CombatService.SkillMove, SkillStartMoveNotify.Parser, m => m.EntityID == (ulong)alice.Self!.Uuid);
        Assert.Equal(4340810, pulled.EffectId);
        Assert.Equal(5, MonsterService.Distance(pulled.EndPos.X, pulled.EndPos.Z, maya.X, maya.Z), 0.5);
        var pillars = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4340006, 2);
        Assert.Equal(2, pillars.Length); // at least two
        await WalkBehind(alice, pillars[0], maya, 3);
        await UntilGone(instance, 4340006);
        NoHitOf(alice, 4342601);

        // Silk Spit alone: skipped (skill 4340601 "When only 1 remains, this mechanic is skipped"), no trial starts.
        await Gm(alice, "!raidtrial 2");
        Assert.Null(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Session(alice).DungeonAttempt!.Raid!.Active)));
        Assert.Equal(0, await BuffOf(alice, [4340201]));

        await Gm(alice, "!raidtrial 3");
        Assert.Single(await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4340015)); // under her
        Assert.Equal(max * 30 / 100, (await MechanicHit(alice, 4342301)).Dsts.Single().Damage);
        await UntilBuff(alice, 4340301); // Petrify

        await Gm(alice, "!hp 999999999");
        await OnLoop(() => { maya.Hp = maya.Template.MaxHp * 39 / 100; return Task.CompletedTask; });
        await Tip(alice, 5202);
        Assert.Equal("1", (await Tip(alice, 5203)).ParamList[1].Params[0]); // 8 s at the test pace
        await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4340006, 2);
        Assert.Equal(max * 50 / 100, (await MechanicHit(alice, 4343401)).Dsts.Single().Damage); // left in the open
    }

    // Osiris: his Dark Pulse, aimed at a player standing behind a Horong, detonates it; every Horong gone, no split. The
    // star-shift circle punishes a player who stands still.
    [ClientDataFact]
    public async Task OsirissDarkPulseDetonatesTheHorongsAndHisStarShiftTheStill()
    {
        await using var alice = await InWorld("Alice");
        var (instance, osiris) = await RaidFight(alice, 50102, 3, 3120601, 4360004);
        long max = MaxHp(alice);
        Pace(50); // a pulse every 2 s
        await OnLoop(() => { osiris.Moving = false; osiris.BusyUntilMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000; return Task.CompletedTask; });
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 5003);
        var horongs = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4360006, 2);
        Assert.Equal(2, horongs.Length); // at least two
        foreach (var horong in horongs)
        {
            await OnLoop(() =>
            {
                float dx = horong.X - osiris.X, dz = horong.Z - osiris.Z, d = MathF.Sqrt(dx * dx + dz * dz);
                return Service<SceneService>().TeleportInMapAsync(Session(alice), new MapPoint(horong.X + dx / d * 3, horong.Y, horong.Z + dz / d * 3, 0));
            });
            await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == osiris.Uid && u.SkillID == 4361301);
            for (int i = 0; i < 100 && (await InRoom<SceneActorUnit>(instance, u => u.Uid == horong.Uid)).Length > 0; i++)
                await Task.Delay(20);
            Assert.Empty(await InRoom<SceneActorUnit>(instance, u => u.Uid == horong.Uid)); // detonated
        }
        for (int i = 0; i < 100 && await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Session(alice).DungeonAttempt!.Raid!.Active != null)); i++)
            await Task.Delay(20);
        NoHitOf(alice, 4361401);

        Pace(10);
        await Gm(alice, "!raidtrial 2");
        Assert.Equal("1", (await Tip(alice, 5004)).ParamList[1].Params[0]);
        Assert.Single(await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4360008));
        Assert.Equal(max * 35 / 100, (await MechanicHit(alice, 4361701)).Dsts.Single().Damage);
    }

    // Pharaoh: the coffin around the trapped player plays its sinking show (4377501 -> show 43722) and holds her in
    // Shroud until broken; the pyramid's shadow keeps the Divine Light off; a lone marked player has nobody to hurt;
    // the centre Eye of the Pyramid warns along its line (4375109), fires its two-armed laser (4375102), spins (31085), and burns.
    [ClientDataFact]
    public async Task PharaohsCoffinIsBrokenHisLightShelteredAndHisRayBurnsItsLane()
    {
        await using var alice = await InWorld("Alice");
        var (instance, pharaoh) = await RaidFight(alice, 50103, 1, 3120701, 4370000);
        long max = MaxHp(alice);
        Pace(50); // a 5 s window: time for four real hits
        await Gm(alice, "!raidtrial 1");
        Assert.Equal("Alice", (await Tip(alice, 4370001)).ParamList[1].Params[0]); // "Your teammate Alice is trapped"
        await UntilBuff(alice, 4370501); // the Shroud (immobilized)
        Assert.True(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Session(alice).Buffs.Any(b => b.ConfigId == 4370501 && b.StateOrdinal == 21))));
        var coffin = Assert.Single(await UntilInRoom<MonsterUnit>(instance, m => m.Template.NpcId == 4370002 && !m.Dead));
        // Four hits per player break it, whatever the damage: four real hits from full health, a quarter each.
        for (int hit = 1; hit <= 4; hit++)
        {
            await OnLoop(() => { var me = Session(alice); (me.SwingLockUntilMs, me.SkillCast, me.Attack) = (0, null, null); return Task.CompletedTask; }); // the swing has passed
            await Strike(alice, coffin);
            var landed = (await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser, h => h.Dsts.Any(d => d.DstID == coffin.Uid)))
                .Dsts.Single(d => d.DstID == coffin.Uid);
            Assert.Equal((coffin.Template.MaxHp + 3) / 4, landed.Damage);
            Assert.Equal(hit == 4, landed.IsDead);
        }
        await Next(alice, CombatService.UseInSkill, UseInSkillInfo.Parser, u => u.SrcID == coffin.Uid && u.SkillID == 4377501); // coffin sinks (show 43722)
        await UntilBuffGone(alice, 4370501);

        Pace(10);
        await Gm(alice, "!raidtrial 2");
        await Tip(alice, 4370002);
        var pyramids = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4370003, 4);
        Assert.Equal(4, pyramids.Length);
        await WalkBehind(alice, pyramids[0], pharaoh, 3);
        await UntilGone(instance, 4370003);

        await Gm(alice, "!raidtrial 3");
        await Tip(alice, 4370005);
        await UntilBuff(alice, 4374901);
        await UntilBuffGone(alice, 4374901); // alone: nobody beside her

        await Gm(alice, "!raidtrial 4");
        var eye = Assert.Single(await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4370004));
        Assert.Contains(eye.Buffs, b => b.ConfigId == 4375201); // visible pyramid glow
        await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser,
            n => n.SourceId == eye.Uid && n.MasterId == eye.Uid && n.EffectId == 4375109 && n.EffectType == SkillCastingService.DisplayWarningRange);
        // Off the line at first (45 degrees from it): only the turning line can reach her, whichever way it turns.
        double side = (eye.Face + 45) * Math.PI / 180;
        await Gm(alice, FormattableString.Invariant($"!actors walk {eye.X + 10 * (float)Math.Sin(side)} {eye.Z + 10 * (float)Math.Cos(side)}"));
        await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser,
            n => n.SourceId == eye.Uid && n.EffectId == 4375102 && n.EffectType == CombatService.DisplayGfx);
        var turn = await Next(alice, WorldEffectsService.Turning, ContinueTurningChangeNtf.Parser, t => t.Uid == eye.Uid);
        Assert.NotEqual(0f, turn.TurningInfo.AngleSpeed);
        Assert.True(turn.TurningInfo.TurnDuration > 0);
        Assert.NotNull(eye.Entity().ContinueTurningInfo);
        Assert.Equal(max * 50 / 100, (await MechanicHit(alice, 4375101)).Dsts.Single().Damage);
        NoHitOf(alice, 4372101, 4371101, 4370401);
    }

    // Baphomet: a stone pillar's shadow keeps his full-screen attack off, then the pillar blasts those beside it; his
    // charge stops at the pillar she hides behind and runs her down in the open; at 60% his scythes punish whoever
    // stands still.
    [ClientDataFact]
    public async Task BaphometsPillarsShelterThenBlastAndHisChargeStopsAtAPillar()
    {
        await using var alice = await InWorld("Alice");
        var (instance, baphomet) = await RaidFight(alice, 50103, 3, 3120901, 4390000);
        long max = MaxHp(alice);
        await Gm(alice, "!raidtrial 1");
        await Tip(alice, 4314472);
        var pillars = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4390004, 6);
        Assert.Equal(6, pillars.Length);
        await WalkBehind(alice, pillars[0], baphomet, 3);
        await UntilGone(instance, 4390004);
        NoHitOf(alice, 4393301); // the timed trials go on later in this fight: the shelter is judged here

        await Gm(alice, "!raidtrial 2");
        await Tip(alice, 4314475);
        var again = await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4390004, 6);
        await WalkTo(alice, again[0]);
        Assert.Equal(max * 30 / 100, (await MechanicHit(alice, 4392501)).Dsts.Single().Damage);

        await Gm(alice, "!hp 999999999");
        await UntilNoTrial(alice);
        await Gm(alice, "!raidtrial 3");
        await Tip(alice, 4314473);
        var cover = (await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4390004, 6))[0];
        await WalkBehind(alice, cover, baphomet, 3);
        var lane = await Next(alice, CombatService.SkillEffect, SkillEffectDisplayNotify.Parser, n => n.EffectId == 4391921);
        Assert.Equal(((long)alice.Self!.Uuid, 4391901L), (lane.TargetId, lane.SkillId)); // her lane, facing her
        var stopped = await ChargeOf(alice);
        Assert.InRange(MathF.Sqrt(Square(stopped.EndPos.X - cover.X) + Square(stopped.EndPos.Z - cover.Z)), 2.5f, 3.5f); // in front of it
        await UntilNoTrial(alice);
        NoHitOf(alice, 4391901);

        await Gm(alice, "!raidtrial 3");
        await Tip(alice, 4314473);
        await Gm(alice, FormattableString.Invariant($"!actors walk {baphomet.Home.X} {baphomet.Home.Z}")); // the open centre
        var run = await ChargeOf(alice);
        Assert.Equal(max * 60 / 100, (await MechanicHit(alice, 4391901)).Dsts.Single().Damage);
        Assert.InRange(MathF.Sqrt(Square(run.EndPos.X - baphomet.Home.X) + Square(run.EndPos.Z - baphomet.Home.Z)), 0f, 2.5f);
        await UntilNoTrial(alice);

        await Gm(alice, "!hp 999999999");
        await OnLoop(() => { baphomet.Hp = baphomet.Template.MaxHp * 59 / 100; return Task.CompletedTask; });
        await Tip(alice, 4314476);
        Assert.Single(await UntilInRoom<SceneActorUnit>(instance, u => u.NpcId == 4390002)); // under her
        Assert.Equal(max * 35 / 100, (await MechanicHit(alice, 4391601)).Dsts.Single().Damage);
        Assert.DoesNotContain(alice.Inbox.Snapshot(), e => e.IsGame(CombatService.SkillHit)
            && SkillHitInfo.Parser.ParseFrom(e.Body) is var hit
            && hit.SkillId is 4392801);
    }

    // Baphomet at 20% HP: the hit that takes him there lands, then nothing hurts him while his illusions walk to him; one
    // that gets there costs everyone 15%, and once none is left he can be hurt again.
    [ClientDataFact]
    public async Task BaphometsIllusionsWalkToHimWhileHeCannotBeHurt()
    {
        await using var alice = await InWorld("Alice");
        var (instance, baphomet) = await RaidFight(alice, 50103, 3, 3120901, 4390000);
        long max = MaxHp(alice);
        await Gm(alice, "!hp 999999999");
        await OnLoop(() => { baphomet.Hp = baphomet.Template.MaxHp * 20 / 100 + 1; return Task.CompletedTask; });
        await Strike(alice, baphomet); // crosses 20%: he turns invulnerable and the phase goes first
        await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser, h => h.Dsts.Any(d => d.DstID == baphomet.Uid));
        await Tip(alice, 4314474);
        var illusions = await UntilInRoom<MonsterUnit>(instance, m => m.Template.NpcId == 4390003 && !m.Dead, 2);
        Assert.Equal(2, illusions.Length); // at least two
        Assert.All(illusions, m => Assert.True(m.Template.SpeedCm > 0 && m.March != null && m.StaysOutOfBattle)); // they walk to him
        // Joined to him: his custom data 64 Battle_TwoTargetLine lists a 4399902 line (key, target, effect, source) to each.
        var lines = await Next(alice, WorldCoreService.CustomChange, CustomDataChange.Parser, c => c.EntityId == baphomet.Uid
            && c.CustomDatas.Any(d => d.Id == RaidTrialsService.TwoTargetLine && d.CustomParam.ListLongParam.Count >= 8));
        var line = lines.CustomDatas.Single(d => d.Id == RaidTrialsService.TwoTargetLine).CustomParam.ListLongParam;
        Assert.Equal([illusions[0].Uid, illusions[0].Uid, 4399902, baphomet.Uid], line.Where((_, i) => i / 4 == line.IndexOf(illusions[0].Uid) / 4));
        float Gap(MonsterUnit m) => MathF.Sqrt(Square(m.X - baphomet.X) + Square(m.Z - baphomet.Z));
        float before = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Gap(illusions[1])));
        await UntilInRoom<MonsterUnit>(instance, m => m.Uid == illusions[1].Uid && Gap(m) < before - 1); // walking in
        // The hit that crossed 20% landed and left him alive; nothing lands now (MonsterUnit.Wound, every damage path).
        long hp = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(baphomet.Hp));
        Assert.InRange(hp, 1, baphomet.Template.MaxHp * 20 / 100);
        Assert.True(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(baphomet.Invulnerable)));

        // One reaches him; the other is cut down.
        await OnLoop(() =>
        {
            illusions[0].Moving = false;
            illusions[0].X = baphomet.X + 1;
            illusions[0].Z = baphomet.Z;
            return Task.CompletedTask;
        });
        Assert.Equal(max * 15 / 100, (await MechanicHit(alice, 4392801)).Dsts.Single().Damage);
        await Break(alice, illusions[1]);
        await UntilNoTrial(alice);
        await Strike(alice, baphomet);
        await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser, h => h.Dsts.Any(d => d.DstID == baphomet.Uid && d.Damage > 0));
        Assert.True(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(baphomet.Hp)) < hp);
    }

    private static float Square(float v) => v * v;

    private static Task<SkillStartMoveNotify> ChargeOf(BotClient bot) =>
        Next(bot, CombatService.SkillMove, SkillStartMoveNotify.Parser, m => m.SkillConfigId == 4391901);

    private async Task UntilNoTrial(BotClient bot)
    {
        Task<bool> Running() => Service<GameLoop>().InvokeAsync(() => Task.FromResult(Session(bot).DungeonAttempt!.Raid!.Active != null));
        for (int i = 0; i < 300 && await Running(); i++) await Task.Delay(20);
        Assert.False(await Running(), "the trial did not end");
    }

    private Task UntilGone(long instance, int npc) => UntilGone(instance, u => u is SceneActorUnit a && a.NpcId == npc
        || u is MonsterUnit m && m.Template.NpcId == npc && !m.Dead);

    private async Task UntilGone(long instance, Func<WorldUnit, bool> match)
    {
        for (int i = 0; i < 200 && (await InRoom(instance, match)).Length > 0; i++)
            await Task.Delay(20);
        Assert.Empty(await InRoom(instance, match));
    }
}
