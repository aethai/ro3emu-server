using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Tests;

public sealed class GuildCampfireTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ro3emu-campfire-" + Guid.NewGuid().ToString("N"));
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(8);
    private readonly TestClock _clock = new();
    private WebApplication _app = null!;
    private string _http = "";
    private int _mapLoops;

    private sealed class TestClock : TimeProvider
    {
        private long _seconds = new DateTimeOffset(2026, 10, 8, 19, 59, 50, TimeSpan.Zero).ToUnixTimeSeconds();
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Interlocked.Read(ref _seconds));
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(int count) => Interlocked.Add(ref _seconds, count);
    }

    public async Task InitializeAsync()
    {
        var (web, micro, game) = TestPorts.FreePorts();
        _app = ServerHost.Create([], o =>
        {
            o.DataDir = _dir; o.GameDataDir = Path.Combine(ClientData.RepoRoot, "data");
            o.HttpPort = web; o.MicroGatePort = micro; o.GameGatePort = game;
            o.SeasonStart = "2026-10-05"; o.PlayBook = 101;
            o.Loops.MapLoops = _mapLoops;
        }, _clock);
        SureHitRolls.Install(_app); // lethal hits are prepared; a FLEE miss would only be noise
        await _app.StartAsync();
        _http = $"http://127.0.0.1:{web}";
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync(); await _app.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private async Task<BotClient> InWorld(string name, bool create = true)
    {
        var bot = new BotClient(_http, File.ReadAllText(Path.Combine(_dir, "gate_rsa_public.pem")));
        await bot.LoginAsync(name.ToLowerInvariant(), "pw"); await bot.EnterGateAsync();
        long role = create ? (await bot.CreateRoleAsync(name)).RoleBaseInfo.Id : bot.Roles.Single().Id;
        await bot.EnterWorldAsync(role);
        return bot;
    }

    private static async Task<T> Next<T>(BotClient bot, uint id, MessageParser<T> parser, Func<T, bool>? match = null)
        where T : IMessage<T>
    {
        var packet = await bot.Inbox.WaitAsync(e => e.IsGame(id) && (match == null || match(parser.ParseFrom(e.Body))), Wait);
        return parser.ParseFrom(packet.Body);
    }

    private async Task Gm(BotClient bot, string command)
    {
        using var client = new HttpClient();
        (await client.PostAsync($"{_http}/ro3emu/gm?account={bot.Account}", Operator.Command(command))).EnsureSuccessStatusCode();
    }

    private GameSession Session(BotClient bot) => _app.Services.GetRequiredService<SessionRegistry>()
        .All().Single(s => s.Account == bot.Account && s.Role != null);

    private (int Receipts, long Cost, int Reason) FuelLedger(long role)
    {
        using var db = _app.Services.GetRequiredService<Ro3Emu.Server.Accounts.AccountStore>().Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM operation_receipt WHERE command_kind='guild-campfire-fuel' AND actor_role=$role";
        cmd.Parameters.AddWithValue("$role", role);
        int receipts = Convert.ToInt32(cmd.ExecuteScalar());
        cmd.CommandText = "SELECT COALESCE(SUM(e.delta),0),COALESCE(MAX(e.reason_code),0) FROM economy_entry e " +
            "JOIN operation_receipt r ON r.operation_id=e.operation_id " +
            "WHERE r.command_kind='guild-campfire-fuel' AND r.actor_role=$role AND e.asset_id=1201031";
        using var row = cmd.ExecuteReader();
        Assert.True(row.Read());
        return (receipts, row.GetInt64(0), row.GetInt32(1));
    }

    private Task Move(BotClient bot, Vec3 position) => _app.Services.GetRequiredService<GameLoop>().InvokeAsync(() =>
    {
        Session(bot).Position = position.Clone();
        return Task.CompletedTask;
    });

    /// <summary>
    /// The campfire is its guild home room's (stage E1.5): seeds, fuel, coal and the fruit and boss kills reserve its
    /// row on the room's map, never a world key from the room's map loop.
    /// </summary>
    [ClientDataFact]
    public async Task TheCampfireRunsOnItsRoomsLoop()
    {
        await _app.StopAsync(); await _app.DisposeAsync();
        _mapLoops = 2;
        await InitializeAsync();
        var shards = _app.Services.GetRequiredService<LoopShards>();
        await _app.Services.GetRequiredService<GameLoop>().InvokeAsync(() => { shards.Reset(); return Task.CompletedTask; });
        await GuildRoomSeedAndOwnedFuelAreScopedPersistedAndTimeGated();
        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(shards.Snapshot(400));
        Assert.Equal(2, snapshot.GetProperty("mapLoops").GetInt32());
        Assert.True(snapshot.GetProperty("touches").GetInt64() > 0);
        // The campfire's own work (its runtime labels, its fuel request) crosses no loop.
        Assert.DoesNotContain(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"),
            o => o.Contains("campfire", StringComparison.Ordinal) || o.Contains("economic request", StringComparison.Ordinal)
                || o.Contains("reserve-world M->W runtime/ScheduleRuntime", StringComparison.Ordinal));
    }

    /// <summary>
    /// A guild's first visit during stage 2 initializes its room as the stage timer would (draw, fruit): not inside the
    /// visitor's scene-loaded hook, whose role scope does not hold the room's campfire.
    /// </summary>
    [ClientDataFact]
    public async Task AFirstVisitDuringTheSecondStageInitializesTheRoom()
    {
        var alice = await InWorld("Alice");
        await Gm(alice, "!lvl 40");
        await alice.SendGameAsync(GuildService.Create, new GuildCreateReq
        {
            Name = "Campers", Icon = new GuildHeadIcon { BackgroundType = 100101, IconType = 200101 },
        });
        Assert.Equal(0, (await Next(alice, GuildService.Create, GuildCreateResp.Parser)).Result);
        _clock.Advance(315); // 20:05:05, stage 2, before the home room exists
        await Task.Delay(1200); // the event's one-second tick sees no room
        await alice.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = GuildCampfireService.Dungeon });
        Assert.Equal(0, (await Next(alice, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        await Next(alice, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, r => r.SceneEntry == GuildCampfireService.Dungeon);
        await alice.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = GuildCampfireService.Dungeon });
        Assert.Equal(0, (await Next(alice, MsgId.SceneLoaded, SceneLoadedResp.Parser)).Result);
        Assert.Equal(2, (await Next(alice, GuildCampfireService.Stage, GuildCampFireStageInfo.Parser)).NowStage);
        await Next(alice, GuildCampfireService.PlayerInfo, CampFirePlayerInfo.Parser);
    }

    [ClientDataFact]
    public async Task GuildRoomSeedAndOwnedFuelAreScopedPersistedAndTimeGated()
    {
        var alice = await InWorld("Alice");
        await Gm(alice, "!lvl 40");
        await alice.SendGameAsync(GuildService.Create, new GuildCreateReq
        {
            Name = "Campers", Icon = new GuildHeadIcon { BackgroundType = 100101, IconType = 200101 },
        });
        Assert.Equal(0, (await Next(alice, GuildService.Create, GuildCreateResp.Parser)).Result);
        await QuestProbe.AcceptAsync(_app, _http, "alice", 1602000); // [106018,1] "Guild Event - Campfire Quest"
        // The guild home itself is always open (GuildHomeService); before 20:00 it shows no event content.
        await alice.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = GuildCampfireService.Dungeon });
        Assert.Equal(0, (await Next(alice, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        var change = await Next(alice, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser,
            r => r.SceneEntry == GuildCampfireService.Dungeon);
        Assert.NotEqual(0, change.SceneID);
        await alice.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = GuildCampfireService.Dungeon });
        Assert.Equal(0, (await Next(alice, MsgId.SceneLoaded, SceneLoadedResp.Parser)).Result);
        await Next(alice, MsgId.EntitySelf, EntitySelf.Parser);
        await Task.Delay(100);
        Assert.DoesNotContain(alice.Inbox.Snapshot(), e => e.IsGame(GuildCampfireService.Stage)
            || e.IsGame(GameAoiSink.SyncAoiView) && AoIViewChangeData.Parser.ParseFrom(e.Body).Bases.Any(b => b.EntityTemplateID == 7020004));

        Assert.Equal(0, (await QuestProbe.ReadAsync(_app, "alice", 1602000))!.CompleteNum[0]); // no event yet
        // 20:00: the member already inside gets the fire, the seeds and stage 1.
        _clock.Advance(20);
        var ao = await Next(alice, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser,
            r => r.Bases.Any(b => b.EntityTemplateID == GuildCampfireService.FireNpc));
        var fire = ao.Bases.Single(b => b.EntityTemplateID == GuildCampfireService.FireNpc);
        var bowl = ao.Bases.Single(b => b.EntityTemplateID == GuildCampfireService.FireBowlNpc);
        var host = ao.Bases.Single(b => b.EntityTemplateID == GuildCampfireService.HostNpc);
        Assert.NotEqual(fire.Uuid, bowl.Uuid);
        Assert.NotEqual(fire.Uuid, host.Uuid);
        Assert.Equal(fire.MovementInfo.Pos.X, bowl.MovementInfo.Pos.X);
        Assert.Equal(fire.MovementInfo.Pos.Z, bowl.MovementInfo.Pos.Z);
        Assert.True(_app.Services.GetRequiredService<WorldData>().Map(GuildCampfireService.Dungeon)!.Nav!
            .IsWalkable(host.MovementInfo.Pos.X, host.MovementInfo.Pos.Y, host.MovementInfo.Pos.Z));
        var seed = ao.Bases.First(b => b.EntityTemplateID == 7020001);
        Assert.Equal(1, (await Next(alice, GuildCampfireService.Stage, GuildCampFireStageInfo.Parser)).NowStage);
        // Present at the bonfire as the event starts: quest target 106018 is met.
        await QuestProbe.DoneAsync(_app, "alice", 1602000); // delivery waits on its action 115

        // Party Host (7020006) rejects out-of-range and wrong interaction IDs, and opens dialogue 702000601 via 70200061.
        await Move(alice, seed.MovementInfo.Pos);
        await alice.SendGameAsync(SceneService.NpcInteraction,
            new NpcInteractionReq { NpcUid = (long)host.Uuid, InteractionId = GuildCampfireService.HostInteraction });
        Assert.Equal(ErrorCodes.NpcTooFar, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
        await Move(alice, host.MovementInfo.Pos);
        await alice.SendGameAsync(SceneService.NpcInteraction,
            new NpcInteractionReq { NpcUid = (long)host.Uuid, InteractionId = GuildCampfireService.FireInteraction });
        Assert.Equal(ErrorCodes.NpcParameter, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
        await alice.SendGameAsync(SceneService.NpcInteraction,
            new NpcInteractionReq { NpcUid = (long)host.Uuid, InteractionId = GuildCampfireService.HostInteraction });
        Assert.Equal(0, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);

        await alice.SendGameAsync(GuildCampfireService.Info, new GetGuildCampFireReq());
        var info = await Next(alice, GuildCampfireService.Info, GetGuildCampFireRsp.Parser);
        Assert.Equal(1, info.NowStageInfo.NowStage);
        Assert.NotEmpty(info.ShowList);

        await Move(alice, seed.MovementInfo.Pos);
        await alice.SendGameAsync(GuildCampfireService.Accelerant, new GuildCampFireAddAccelerantReq
        { CampFireId = (long)fire.Uuid, AcceleantCfgId = 1 });
        Assert.Equal(ErrorCodes.NpcTooFar,
            (await Next(alice, GuildCampfireService.Accelerant, GuildCampFireAddAccelerantRsp.Parser)).Result);

        var collect = new NpcInteractionReq { NpcUid = (long)seed.Uuid, InteractionId = 41002104 };
        await alice.SendGameAsync(SceneService.NpcInteraction, collect);
        Assert.Equal(0, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
        var seedRemoved = await Next(alice, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser,
            v => v.LeaveAoi.Contains(seed.Uuid));
        Assert.Contains(seed.Uuid, seedRemoved.LeaveAoi);
        await alice.SendGameAsync(SceneService.NpcInteraction, collect);
        Assert.Equal(ErrorCodes.RewardClaimed,
            (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
        // The seed is a Live Coal in hand (CampFireSeed._iBuffid 7020001, buff group 70200), not EXP yet (#785).
        Assert.Contains(Session(alice).Buffs, b => b.ConfigId == 7020001);
        // One coal in hand at a time: another seed waits until this one is at the fire.
        var other = ao.Bases.First(b => b.EntityTemplateID == 7020001 && b.Uuid != seed.Uuid);
        await Move(alice, other.MovementInfo.Pos);
        await alice.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq { NpcUid = (long)other.Uuid, InteractionId = 41002104 });
        Assert.Equal(ErrorCodes.RewardClaimed, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
        Assert.Single(Session(alice).Buffs, b => b.ConfigId == 7020001);

        await Move(alice, fire.MovementInfo.Pos);
        var deliver = new NpcInteractionReq { NpcUid = (long)fire.Uuid, InteractionId = GuildCampfireService.FireInteraction };
        await alice.SendGameAsync(SceneService.NpcInteraction, deliver);
        Assert.Equal(0, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
        Assert.Equal(1, (await Next(alice, GuildCampfireService.PlayerInfo, CampFirePlayerInfo.Parser,
            p => p.AddSeedCount == 1)).AddSeedCount);
        Assert.DoesNotContain(Session(alice).Buffs, b => b.ConfigId == 7020001);
        // Empty-handed, the fire takes nothing.
        await alice.SendGameAsync(SceneService.NpcInteraction, deliver);
        Assert.Equal(ErrorCodes.NpcParameter, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);

        var fuel = new GuildCampFireAddAccelerantReq { CampFireId = (long)fire.Uuid, AcceleantCfgId = 1 };
        await alice.SendGameAsync(GuildCampfireService.Accelerant, fuel);
        Assert.Equal(ErrorCodes.ItemsShort,
            (await Next(alice, GuildCampfireService.Accelerant, GuildCampFireAddAccelerantRsp.Parser)).Result);
        Assert.Equal(0, FuelLedger((long)alice.Self!.Uuid).Receipts);
        await Gm(alice, "!item 1201031 1");
        await alice.SendGameAsync(GuildCampfireService.Accelerant, fuel);
        Assert.Equal(0, (await Next(alice, GuildCampfireService.Accelerant, GuildCampFireAddAccelerantRsp.Parser)).Result);
        // CampFireFuel 1 _iInteractPerformId 3: InteractPerformance status 8 "add accelerant" (type 7) at the fire.
        var perform = await Next(alice, WorldInteractionService.Change, InteractChangeNtf.Parser, n => n.DataInfo.StateId == 8);
        Assert.Equal(((long)alice.Self!.Uuid, (long)fire.Uuid, 7), (perform.Uid, perform.DataInfo.ActiveObjId, (int)perform.DataInfo.EType));
        Assert.Equal((1, -1L, (int)EconomyReason.GuildActivityCost), FuelLedger((long)alice.Self!.Uuid));
        await alice.SendGameAsync(GuildCampfireService.Accelerant, fuel);
        Assert.Equal(ErrorCodes.ItemsShort,
            (await Next(alice, GuildCampfireService.Accelerant, GuildCampFireAddAccelerantRsp.Parser)).Result);
        Assert.Equal((1, -1L, (int)EconomyReason.GuildActivityCost), FuelLedger((long)alice.Self!.Uuid));

        // 20:05: CampFireAffixNewConfig's StageStart rows put stage 2 five minutes in. The Party Blessing (action 7,
        // every 30 s from 20:00:30) paid its due tick on the way: Reward Count 1 of CampfireBubbleRewardLimit 20.
        _clock.Advance(290);
        Assert.Equal(2, (await Next(alice, GuildCampfireService.Stage, GuildCampFireStageInfo.Parser,
            r => r.NowStage == 2)).NowStage);
        Assert.Equal(1, (await Next(alice, GuildCampfireService.PlayerInfo, CampFirePlayerInfo.Parser,
            p => p.BubblesRewardCount > 0)).BubblesRewardCount);

        MonsterUnit? fruit = null;
        for (int i = 0; i < 100 && fruit == null; i++)
        {
            await _app.Services.GetRequiredService<GameLoop>().InvokeAsync(() =>
            {
                fruit = _app.Services.GetRequiredService<World>().AllUnits().OfType<MonsterUnit>()
                    .FirstOrDefault(m => m.InstanceId == change.SceneID && m.Template.NpcId == 7020018 && !m.Dead);
                return Task.CompletedTask;
            });
            if (fruit == null) await Task.Delay(20);
        }
        Assert.NotNull(fruit);
        await _app.Services.GetRequiredService<GameLoop>().InvokeAsync(() =>
        {
            fruit!.Hp = 1;
            return Task.CompletedTask;
        });
        var character = _app.Services.GetRequiredService<CharacterService>();
        long contribution = character.CountOf(Session(alice), 102);
        await alice.SendGameAsync(MsgId.Walk, new WalkReq { Pos = fruit!.Pos, BStop = true, SpeedRate = 1 });
        await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = fruit.Uid });
        Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser,
            hit => hit.Dsts.Any(d => d.DstID == fruit.Uid && d.IsDead));
        var nextFruit = await Next(alice, GuildCampfireService.Fruit, GuildCampFireCreateMonsterFruitNotify.Parser);
        Assert.All(nextFruit.Infos, i => Assert.True(i.NpcGuid > 0));
        // The final blow: CampFireAffixNewConfig action 6 [[170006],[-1],[0]], 200 Personal Guild Contribution (102).
        Assert.True(character.CountOf(Session(alice), 102) >= contribution + 200);
        // The kill drops one or two Transformation Manuals (NPC 7020027) beside the next fruit monster.
        var manuals = await Next(alice, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser,
            r => r.Bases.Any(b => b.EntityTemplateID == GuildCampfireService.ManualNpc));
        var manual = manuals.Bases.First(b => b.EntityTemplateID == GuildCampfireService.ManualNpc);
        Assert.Contains(nextFruit.Infos, i => i.NpcGuid == (long)manual.Uuid);
        await Move(alice, manual.MovementInfo.Pos);
        var transform = new NpcInteractionReq { NpcUid = (long)manual.Uuid, InteractionId = GuildCampfireService.ManualInteraction };
        await alice.SendGameAsync(SceneService.NpcInteraction, transform);
        Assert.Equal(0, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
        Assert.Contains(Session(alice).Buffs, b => b.ConfigId is 7020101 or 7020201 or 7020301 or 7020401 or 7020501);
        await alice.SendGameAsync(SceneService.NpcInteraction, transform);
        Assert.Equal(ErrorCodes.NpcMissing, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);

        // A kill brings no successor at once; the next 30 s wave of action 25 tops the cohort up again (#785).
        var known = await AliveFruit(change.SceneID);
        _clock.Advance(30);
        for (var end = DateTime.UtcNow + TimeSpan.FromSeconds(10);
             (await AliveFruit(change.SceneID)).Count <= known.Count; await Task.Yield())
            Assert.True(DateTime.UtcNow < end, "no fruit wave 30 s after the kill");
        Assert.Equal(known.Count + 1, (await AliveFruit(change.SceneID)).Count);

        // 20:09, 240 s into stage 2: the Third Prize draw (action 5). One member is below the 10-player band: no winner.
        _clock.Advance(210);
        var lucky = await Next(alice, GuildCampfireService.Lucky, GuildCampFireLuckyPlayerNotify.Parser);
        Assert.Equal(3, lucky.AwardLevel);
        Assert.Empty(lucky.PlayerList);

        _clock.Advance(360); // 20:15, configured client boss stage 4
        var bowlRemoved = await Next(alice, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser,
            v => v.LeaveAoi.Contains(bowl.Uuid));
        Assert.Contains(bowl.Uuid, bowlRemoved.LeaveAoi);
        Assert.Equal(4, (await Next(alice, GuildCampfireService.Stage, GuildCampFireStageInfo.Parser,
            r => r.NowStage == 4)).NowStage);
        MonsterUnit? boss = null;
        for (int i = 0; i < 100 && boss == null; i++)
        {
            await _app.Services.GetRequiredService<GameLoop>().InvokeAsync(() =>
            {
                boss = _app.Services.GetRequiredService<World>().AllUnits().OfType<MonsterUnit>()
                    .FirstOrDefault(m => m.InstanceId == change.SceneID && m.Template.NpcId == 7020012 && !m.Dead);
                return Task.CompletedTask;
            });
            if (boss == null) await Task.Delay(20);
        }
        Assert.NotNull(boss);
        await _app.Services.GetRequiredService<GameLoop>().InvokeAsync(() =>
        {
            boss!.Hp = 1;
            return Task.CompletedTask;
        });
        await alice.SendGameAsync(MsgId.Walk, new WalkReq { Pos = boss!.Pos, BStop = true, SpeedRate = 1 });
        await alice.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = boss.Uid });
        Assert.Equal(0, (await Next(alice, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        await Next(alice, CombatService.SkillHit, SkillHitInfo.Parser,
            hit => hit.Dsts.Any(d => d.DstID == boss.Uid && d.IsDead));
        await Next(alice, GuildCampfireService.BossDead, GuildCampFireBossDeadNotify.Parser);
        await alice.SendGameAsync(GuildCampfireService.Info, new GetGuildCampFireReq());
        Assert.True((await Next(alice, GuildCampfireService.Info, GetGuildCampFireRsp.Parser)).NowStageInfo.BossDead);

        await alice.DisposeAsync();
        await using var again = await InWorld("Alice", create: false);
        await again.SendGameAsync(GuildCampfireService.PlayerInfo, new NullArg());
        Assert.Equal(1, (await Next(again, GuildCampfireService.PlayerInfo, CampFirePlayerInfo.Parser)).AddSeedCount);
        _clock.Advance(600);
        // 20:25, after the event: the home is still enterable, and a room that never saw the event gets no Finish.
        await again.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = GuildCampfireService.Dungeon });
        Assert.Equal(0, (await Next(again, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        await Next(again, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, r => r.SceneEntry == GuildCampfireService.Dungeon);
        await again.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = GuildCampfireService.Dungeon });
        Assert.Equal(0, (await Next(again, MsgId.SceneLoaded, SceneLoadedResp.Parser)).Result);
        _clock.Advance(2);
        await Task.Delay(200);
        Assert.DoesNotContain(again.Inbox.Snapshot(), e => e.IsGame(GuildCampfireService.Finish));
    }

    private async Task<HashSet<long>> AliveFruit(long room)
    {
        HashSet<long> alive = [];
        await _app.Services.GetRequiredService<GameLoop>().InvokeAsync(() =>
        {
            alive = [.. _app.Services.GetRequiredService<World>().AllUnits().OfType<MonsterUnit>()
                .Where(m => m.InstanceId == room && m.Template.NpcId == 7020018 && !m.Dead).Select(m => m.Uid)];
            return Task.CompletedTask;
        });
        return alive;
    }

    [ClientDataFact]
    public async Task HeldFuelCommitDefersSameRoleGmItemWhileUnrelatedRoleMailProgresses()
    {
        await using var alice = await InWorld("Alice");
        await using var bob = await InWorld("Bob");
        await Gm(alice, "!lvl 40");
        await alice.SendGameAsync(GuildService.Create, new GuildCreateReq
        { Name = "Campers", Icon = new GuildHeadIcon { BackgroundType = 100101, IconType = 200101 } });
        Assert.Equal(0, (await Next(alice, GuildService.Create, GuildCreateResp.Parser)).Result);
        _clock.Advance(20);
        await alice.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = GuildCampfireService.Dungeon });
        Assert.Equal(0, (await Next(alice, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        _ = await Next(alice, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser,
            response => response.SceneEntry == GuildCampfireService.Dungeon);
        await alice.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = GuildCampfireService.Dungeon });
        Assert.Equal(0, (await Next(alice, MsgId.SceneLoaded, SceneLoadedResp.Parser)).Result);
        var view = await Next(alice, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser,
            response => response.Bases.Any(unit => unit.EntityTemplateID == 7020004));
        var fire = view.Bases.Single(unit => unit.EntityTemplateID == 7020004);
        await Move(alice, fire.MovementInfo.Pos);
        await Gm(alice, "!item 1201031 1");
        long role = (long)alice.Self!.Uuid;
        Assert.Equal(1, _app.Services.GetRequiredService<CharacterService>().CountOf(Session(alice), 1201031));

        var accounts = _app.Services.GetRequiredService<AccountStore>();
        var owners = _app.Services.GetRequiredService<OwnerRegistry>();
        var loop = _app.Services.GetRequiredService<GameLoop>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gmDeferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? fuelTask = null, gmTask = null;
        int held = 0;
        try
        {
            accounts.BeforeOwnedCommitForTest = label =>
            {
                if (label != "economy/guild-campfire-fuel" || Interlocked.Exchange(ref held, 1) != 0)
                    return Task.CompletedTask;
                entered.TrySetResult();
                return release.Task;
            };
            owners.DeferredForTest = origin => { if (origin == "GM") gmDeferred.TrySetResult(); };
            var fuel = new GuildCampFireAddAccelerantReq
            { CampFireId = (long)fire.Uuid, AcceleantCfgId = 1 };
            fuelTask = loop.InvokeAsync(() => _app.Services.GetRequiredService<GuildCampfireService>()
                .AccelerantAsync(Session(alice), fuel));
            await entered.Task.WaitAsync(Wait);
            Assert.Equal(0, FuelLedger(role).Receipts);
            Assert.Equal(1, _app.Services.GetRequiredService<CharacterService>().CountOf(Session(alice), 1201031));
            // Bob's independent role-owned write can commit while Alice's fuel is parked.
            string letter = await _app.Services.GetRequiredService<MailService>()
                .SendRawAsync((long)bob.Self!.Uuid, "Unrelated", "While fuel is held").WaitAsync(Wait);
            Assert.NotEmpty(letter);
            gmTask = Gm(alice, "!item 1201031 1");
            await gmDeferred.Task.WaitAsync(Wait);
            Assert.False(gmTask.IsCompleted);
            Assert.Equal(0, FuelLedger(role).Receipts);
            release.TrySetResult();
            await fuelTask.WaitAsync(Wait);
            Assert.Equal(0, (await Next(alice, GuildCampfireService.Accelerant,
                GuildCampFireAddAccelerantRsp.Parser)).Result);
            await gmTask.WaitAsync(Wait);
            Assert.Equal((1, -1L, (int)EconomyReason.GuildActivityCost), FuelLedger(role));
            Assert.Equal(1, _app.Services.GetRequiredService<CharacterService>().CountOf(Session(alice), 1201031));
        }
        finally
        {
            release.TrySetResult();
            accounts.BeforeOwnedCommitForTest = null;
            owners.DeferredForTest = null;
            if (fuelTask != null) await fuelTask.WaitAsync(Wait);
            if (gmTask != null) await gmTask.WaitAsync(Wait);
        }
    }

    [ClientDataFact]
    public async Task CollectedKindlingLeavesOnlyCollectorAndStaysGoneOnReentryAndActorsLeaveAtFinish()
    {
        await using var alice = await InWorld("CinderA");
        await using var bob = await InWorld("CinderB");
        await Gm(alice, "!lvl 40");
        await Gm(bob, "!lvl 40");
        await alice.SendGameAsync(GuildService.Create, new GuildCreateReq
        { Name = "Embers", Icon = new GuildHeadIcon { BackgroundType = 100101, IconType = 200101 } });
        Assert.Equal(0, (await Next(alice, GuildService.Create, GuildCreateResp.Parser)).Result);
        long guildId = (await Next(alice, GuildService.Full, GuildFullInfoNtf.Parser)).Guid;
        await alice.SendGameAsync(GuildService.Edit, new GuildEditReq { Tp = (GuildEditReq.Types.EditType)6, AutoAcceptApply = true });
        Assert.Equal(0, (await Next(alice, GuildService.Edit, GuildEditResp.Parser)).Result);
        await bob.SendGameAsync(GuildService.Apply, new GuildEnterApplyReq { GuildIds = { guildId } });
        Assert.Equal(0, Assert.Single((await Next(bob, GuildService.Apply, GuildEnterApplyResp.Parser)).ApplyResult).Result);
        await Next(bob, GuildService.Full, GuildFullInfoNtf.Parser, x => x.Guid == guildId);

        _clock.Advance(20); // 20:00:10, stage 1 active
        async Task<AoIViewChangeData> EnterHomeAsync(BotClient bot)
        {
            await bot.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = GuildCampfireService.Dungeon });
            Assert.Equal(0, (await Next(bot, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
            await Next(bot, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, r => r.SceneEntry == GuildCampfireService.Dungeon);
            await bot.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = GuildCampfireService.Dungeon });
            Assert.Equal(0, (await Next(bot, MsgId.SceneLoaded, SceneLoadedResp.Parser)).Result);
            return await Next(bot, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser,
                v => v.Bases.Any(b => b.EntityTemplateID == GuildCampfireService.FireNpc));
        }

        var aliceView = await EnterHomeAsync(alice);
        var bobView = await EnterHomeAsync(bob);
        var fire = aliceView.Bases.Single(b => b.EntityTemplateID == GuildCampfireService.FireNpc);
        var bowl = aliceView.Bases.Single(b => b.EntityTemplateID == GuildCampfireService.FireBowlNpc);
        var host = aliceView.Bases.Single(b => b.EntityTemplateID == GuildCampfireService.HostNpc);
        var seed = aliceView.Bases.First(b => b.EntityTemplateID == 7020001);
        Assert.Contains(bobView.Bases, b => b.Uuid == seed.Uuid);

        await Move(alice, seed.MovementInfo.Pos);
        await alice.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq { NpcUid = (long)seed.Uuid, InteractionId = 41002104 });
        Assert.Equal(0, (await Next(alice, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
        await Next(alice, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser, v => v.LeaveAoi.Contains(seed.Uuid));

        // Bob did not receive LeaveAoi for Alice's personal pick and can still collect the same seed point.
        Assert.DoesNotContain(bob.Inbox.Snapshot(), e => e.IsGame(GameAoiSink.SyncAoiView)
            && AoIViewChangeData.Parser.ParseFrom(e.Body).LeaveAoi.Contains(seed.Uuid));
        await Move(bob, seed.MovementInfo.Pos);
        await bob.SendGameAsync(SceneService.NpcInteraction, new NpcInteractionReq { NpcUid = (long)seed.Uuid, InteractionId = 41002104 });
        Assert.Equal(0, (await Next(bob, SceneService.NpcInteraction, NpcInteractionRsp.Parser)).Result);
        await Next(bob, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser, v => v.LeaveAoi.Contains(seed.Uuid));

        // Re-entering during stage 1 omits the already-collected seed while keeping the fire, bowl and host.
        long aliceRoleId = (long)alice.Self!.Uuid;
        await alice.SwitchRoleAsync();
        await alice.EnterWorldAsync(aliceRoleId);
        var reentry = await EnterHomeAsync(alice);
        Assert.DoesNotContain(reentry.Bases, b => b.Uuid == seed.Uuid);
        Assert.Equal(19, reentry.Bases.Count(b => b.EntityTemplateID is 7020001 or 7020002 or 7020003));
        Assert.Contains(reentry.Bases, b => b.EntityTemplateID == GuildCampfireService.FireBowlNpc);
        Assert.Contains(reentry.Bases, b => b.EntityTemplateID == GuildCampfireService.HostNpc);

        // Jumping directly from stage 1 to stage 2 removes remaining seeds even without an intervening Tick in stage 1.
        _clock.Advance(295); // 20:05:05, stage 2
        var stage2Leave = await Next(bob, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser,
            v => v.LeaveAoi.Contains(seed.Uuid));
        Assert.Equal(20, stage2Leave.LeaveAoi.Count);
        await Next(bob, GuildCampfireService.Stage, GuildCampFireStageInfo.Parser, s => s.NowStage == 2);

        // Entering directly during stage 4 omits FireBowlNpc (replaced by Angeling 7020012) while keeping fire and host.
        _clock.Advance(600); // 20:15:05, stage 4 (BossStage)
        var stage4Leave = await Next(bob, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser,
            v => v.LeaveAoi.Contains(bowl.Uuid));
        Assert.Contains(bowl.Uuid, stage4Leave.LeaveAoi);
        await alice.SwitchRoleAsync();
        await alice.EnterWorldAsync(aliceRoleId);
        var stage4Entry = await EnterHomeAsync(alice);
        Assert.Contains(stage4Entry.Bases, b => b.EntityTemplateID == GuildCampfireService.FireNpc);
        Assert.Contains(stage4Entry.Bases, b => b.EntityTemplateID == GuildCampfireService.HostNpc);
        Assert.DoesNotContain(stage4Entry.Bases, b => b.EntityTemplateID == GuildCampfireService.FireBowlNpc);

        // At Finish (20:25+), fire base, firebowl and host are all removed from the room's AOI.
        _clock.Advance(610);
        var finishView = await Next(bob, GameAoiSink.SyncAoiView, AoIViewChangeData.Parser,
            v => v.LeaveAoi.Contains(fire.Uuid));
        Assert.Contains(bowl.Uuid, finishView.LeaveAoi);
        Assert.Contains(host.Uuid, finishView.LeaveAoi);
        await Next(bob, GuildCampfireService.Finish, GuildCampFireFinishNotify.Parser);
    }
}
