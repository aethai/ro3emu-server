using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

public sealed partial class NewActivityTests
{
    private sealed class FestivalErrors : ILoggerProvider, ILogger
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Messages = new();
        public ILogger CreateLogger(string _) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Error;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format)
        {
            if (level >= LogLevel.Error) Messages.Enqueue(format(state, error) + " " + error);
        }
        public void Dispose() { }
    }

    private Task OnLoop(Func<Task> work) => Service<GameLoop>().InvokeAsync(work);

    [ClientDataFact]
    public async Task SharedEventRejoinKeepsOneParticipantAndCurrentReturnPoint()
    {
        await using var alice = await InWorld("RoomAlice");
        await using var bob = await InWorld("RoomBob");
        await OnLoop(async () =>
        {
            var instances = Service<InstanceService>();
            var a = Session(alice); var b = Session(bob);
            var room = instances.Create(GuildCampfireService.Dungeon, [a, b]);
            await instances.AbandonAsync(room, a);
            Assert.False(room.Closed);
            Assert.Equal(b, Assert.Single(room.ActiveMembers).Session);
            a.Position = new Vec3 { X = a.Position.X + 2, Y = a.Position.Y, Z = a.Position.Z + 3 };
            Assert.True(instances.AddParticipant(room, a));
            Assert.Equal(2, room.ActiveMembers.Count);
            var joined = Assert.Single(room.ActiveMembers, member => member.Session == a);
            Assert.Equal(a.Position.X, joined.ReturnPoint.X);
            Assert.Equal(a.Position.Z, joined.ReturnPoint.Z);
            Assert.True(instances.AddParticipant(room, a));
            Assert.Equal(2, room.ActiveMembers.Count);
            await instances.AbandonAsync(room, a);
            await instances.AbandonAsync(room, b);
            Assert.True(room.Closed);
            Assert.Null(instances.Find(room.Id));
        });
    }

    private async Task<long> LoadPrivate(BotClient bot, long map)
    {
        var sw = await Next(bot, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser, r => r.SceneEntry == map);
        await bot.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = map });
        Assert.Equal(0, (await Next(bot, MsgId.SceneLoaded, SceneLoadedResp.Parser, r => r.SceneId == map)).Result);
        await Next(bot, DungeonService.BaseInfo, DungeonBaseInfoNotify.Parser, r => r.DungeonId == sw.SceneID);
        return sw.SceneID;
    }

    private const long DummyChallengeQuest = 10200120;

    // A dummy never dies, and every hit on it still reports 31129. The client's Statistics panel ignores them only by its
    // own pause (LC_DunGeon_Pile.InitBattleInfo, until the challenge starts), which a server pause must not outlive.
    [ClientDataFact]
    public async Task EveryHitOnADummyReportsAndAPauseEndsWithItsScene()
    {
        var bot = await InWorld("DummyStats");
        await Next(bot, TrainingService.Sync, DBTrainingGroundInfoIncrement.Parser);
        await Gm(bot, "!lvl 99"); await Gm(bot, "!job 1100");
        long role = (long)bot.Self!.Uuid;
        async Task HitAndExpectReport(long instance)
        {
            var dummy = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Service<World>().AllUnits()
                .OfType<MonsterUnit>().Single(m => m.InstanceId == instance)));
            await OnLoop(() => { Session(bot).Combat.SkillCds.Clear(); _clock.AdvanceSeconds(2); return Task.CompletedTask; });
            await bot.SendGameAsync(MsgId.Walk, new WalkReq { Pos = dummy.Pos, BStop = true, SpeedRate = 1 });
            await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1001001, TargetId = dummy.Uid });
            Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            var hit = await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.Dsts.Any(d => d.DstID == dummy.Uid && d.Damage > 0));
            var report = await Next(bot, CombatService.DamageStatistics, DamageStatisticsNotify.Parser, n => n.Damages.Any(d => d.DamageTargetId == dummy.Uid && d.DamageValue > 0)); // a missed swing reports its 0 first
            var entry = Assert.Single(report.Damages);
            Assert.Equal(role, entry.DamageSourceId);
            Assert.Equal(hit.Dsts.Single(d => d.DstID == dummy.Uid).Damage, entry.DamageValue);
            Assert.False(dummy.Dead);
            // A lethal hit is restored just after its report goes out.
            for (var until = DateTime.UtcNow.AddSeconds(5); dummy.Hp != dummy.Template.MaxHp && DateTime.UtcNow < until;) await Task.Delay(10);
            Assert.Equal(dummy.Template.MaxHp, dummy.Hp);
            await bot.SendGameAsync(CombatService.SkillInterrupt, new NullArg());
        }
        await bot.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = 2100009 });
        Assert.Equal(0, (await Next(bot, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        await HitAndExpectReport(await LoadPrivate(bot, 2100009));

        await bot.SendGameAsync(CombatService.TrainingOperation, new BattleTrainingGroundOpReq { OpType = (BattleTrainingGroundOpType)1 });
        Assert.Equal(0, (await Next(bot, CombatService.TrainingOperation, BattleTrainingGroundOpResp.Parser)).Result);
        await bot.SendGameAsync(84061, new NullArg());
        Assert.Equal(0, (await Next(bot, 84061, TrainingChallengeModeResp.Parser)).Result);
        await HitAndExpectReport(await LoadPrivate(bot, 2100011));
    }

    [ClientDataFact]
    public async Task TrainingMeasuresRealHitsAndRewardClaimsAreAtomicAndDurable()
    {
        var bot = await InWorld("Training");
        await Next(bot, TrainingService.Sync, DBTrainingGroundInfoIncrement.Parser);
        await bot.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = 2100009 });
        Assert.Equal(ErrorCodes.FunctionLocked, (await Next(bot, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        await Gm(bot, "!lvl 99"); await Gm(bot, "!job 1100");
        var claim = new TrainingAimAwardReq { AimAwardIds = { 1 } };
        await bot.SendGameAsync(84062, claim);
        Assert.Equal(ErrorCodes.TaskRequirements, (await Next(bot, 84062, TrainingAimAwardResp.Parser)).Result);
        await bot.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = 2100009 });
        Assert.Equal(0, (await Next(bot, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        long practice = await LoadPrivate(bot, 2100009);
        await bot.SendGameAsync(84064, new TrainingUpdateWoodNpcAttrReq { Race = 3, Element = 4, BodyType = 1 });
        Assert.Equal(0, (await Next(bot, 84064, TrainingUpdateWoodNpcAttrResp.Parser)).Result);
        await OnLoop(() =>
        {
            var dummy = Service<World>().AllUnits().OfType<MonsterUnit>().Single(m => m.InstanceId == practice);
            Assert.Equal(3, dummy.Template.Race); Assert.Equal(4, dummy.Template.Element); Assert.Equal(1, dummy.Template.Size);
            return Task.CompletedTask;
        });
        await bot.SendGameAsync(84064, new TrainingUpdateWoodNpcAttrReq { Race = -1, Element = 4, BodyType = 1 });
        Assert.Equal(ErrorCodes.Parameter, (await Next(bot, 84064, TrainingUpdateWoodNpcAttrResp.Parser)).Result);
        // Side quest 10200120 "Complete a Training Ground Dummy Challenge" [210006, 1]: practice does not count.
        await QuestProbe.AcceptAsync(_app, _http, "training", DummyChallengeQuest);
        Assert.Equal(0, (await QuestProbe.ReadAsync(_app, "training", DummyChallengeQuest))!.CompleteNum[0]);
        await bot.SendGameAsync(84061, new NullArg());
        Assert.Equal(0, (await Next(bot, 84061, TrainingChallengeModeResp.Parser)).Result);
        long challenge = await LoadPrivate(bot, 2100011);
        await bot.SendGameAsync(DungeonService.ClientEvent, new ClientDungeonEvent { StrCmd = "OnPileChallengeStart" });
        var started = await Next(bot, DungeonService.BaseInfo, DungeonBaseInfoNotify.Parser,
            r => r.DungeonId == challenge && r.Vars.Any(v => v.VarId == 3500000 && v.Vi64.Any(t => t > 0)));
        // UI_Sys_GVE_BattleBeginsPanel's "3, 2, 1, Battle Begins" (vars 302 {ms, UIWord}, 301 the instant it ends), then
        // the 60 s count: LC_System_Piling opens the client's DPS count at CTrainFinishTime - 60 s.
        Assert.Equal(new long[] { 3000, 50074 }, started.Vars.Single(v => v.VarId == DungeonService.CountdownEffectParamsVar).Vi64);
        long begin = started.Vars.Single(v => v.VarId == DungeonService.CountdownEffectTimestampVar).Vi64.Single();
        Assert.Equal(begin + 60000, started.Vars.Single(v => v.VarId == 3500000).Vi64.Single());
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeMilliseconds() + 3000, begin);
        await bot.SendGameAsync(DungeonService.ClientEvent, new ClientDungeonEvent { StrCmd = "OnPileChallengeEnterOrExit" });
        _clock.AdvanceSeconds(3); // hits during the countdown are not measured
        var actor = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Service<World>().AllUnits()
            .OfType<MonsterUnit>().Single(m => m.InstanceId == challenge)));
        Assert.Equal(2, actor.Template.Race); Assert.Equal(1, actor.Template.Element);
        await bot.SendGameAsync(84064, new TrainingUpdateWoodNpcAttrReq { Race = 3, Element = 4, BodyType = 1 });
        Assert.NotEqual(0, (await Next(bot, 84064, TrainingUpdateWoodNpcAttrResp.Parser)).Result);
        await bot.SendGameAsync(MsgId.Walk, new WalkReq { Pos = actor.Pos, BStop = true, SpeedRate = 1 });
        await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1001001, TargetId = actor.Uid });
        Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, h => h.Dsts.Any(d => d.DstID == actor.Uid && d.Damage > 0));
        await bot.SendGameAsync(CombatService.SkillInterrupt, new NullArg());
        await bot.SendGameAsync(84066, new NullArg());
        var measured = await Next(bot, 84066, TrainingChallengeReconnectRes.Parser);
        Assert.True(measured.TotalDamage > 0);
        _clock.AdvanceSeconds(61);
        var result = await Next(bot, DungeonService.Result, DungeonResNotify.Parser, r => r.Data?.TrainingGroundData != null);
        Assert.True(result.Data.TrainingGroundData.SumDamage > 0);
        Assert.Equal(result.Data.TrainingGroundData.SumDamage / 60, result.Data.TrainingGroundData.MaxDps);
        Assert.False(actor.Dead);
        Assert.Equal(1, (await QuestProbe.DoneAsync(_app, "training", DummyChallengeQuest)).CompleteNum[0]);
        // Seed the qualification threshold independently of hit strength; the RPC still validates and settles the claim.
        await OnLoop(() => { Session(bot).Activities.Training!.MaxDps = Math.Max(100, Session(bot).Activities.Training!.MaxDps); return Task.CompletedTask; });
        long moneyBefore = Session(bot).Progress!.Currency.GetValueOrDefault(1);
        long Receipts()
        {
            using var db = new SqliteConnection($"Data Source={Path.Combine(_dataDir, "ro3emu.db")}");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT count(*) FROM operation_receipt WHERE command_kind='event/training-claim'";
            return (long)command.ExecuteScalar()!;
        }
        long receiptsBefore = Receipts();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Service<AccountStore>().BeforeOwnedCommitForTest = label =>
        {
            if (label != "economy/event/training-claim") return Task.CompletedTask;
            entered.TrySetResult();
            return release.Task;
        };
        try
        {
            await bot.SendGameAsync(84062, claim);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain(1L, Session(bot).Activities.Training!.ClaimedAwardIds);
            Assert.Equal(moneyBefore, Session(bot).Progress!.Currency.GetValueOrDefault(1));
            Assert.Equal(receiptsBefore, Receipts());
        }
        finally { release.TrySetResult(); Service<AccountStore>().BeforeOwnedCommitForTest = null; }
        Assert.Equal(0, (await Next(bot, 84062, TrainingAimAwardResp.Parser)).Result);
        Assert.Equal(moneyBefore + 1000, Session(bot).Progress!.Currency.GetValueOrDefault(1));
        Assert.Equal(receiptsBefore + 1, Receipts());
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_dataDir, "ro3emu.db")}"))
        {
            db.Open();
            using var source = db.CreateCommand();
            source.CommandText = "SELECT source_key,leg_count FROM operation_receipt WHERE command_kind='event/training-claim' ORDER BY commit_seq DESC LIMIT 1";
            using var row = source.ExecuteReader();
            Assert.True(row.Read());
            Assert.Equal($"training/claim/{Session(bot).Role!.Id}/1", row.GetString(0));
            Assert.True(row.GetInt64(1) > 0);
        }
        await bot.SendGameAsync(84062, claim);
        Assert.Equal(ErrorCodes.RewardClaimed, (await Next(bot, 84062, TrainingAimAwardResp.Parser)).Result);
        Assert.Equal(receiptsBefore + 1, Receipts());
        await bot.DisposeAsync();
        await WaitOffline("training");
        await using var again = await InWorld("Training", false);
        Assert.Contains(1L, Session(again).Activities.Training!.ClaimedAwardIds);
        Assert.True(Session(again).Activities.Training!.MaxDps >= 100);
        Assert.Equal(0, Session(again).InstanceId);
    }

    /// <summary>84067 restarts a running challenge and 84063 returns to practice; both refuse outside their scene.</summary>
    [ClientDataFact]
    public async Task TrainingChallengeResetAndExitAnswerTheirReplies()
    {
        await using var bot = await InWorld("TrainingExit");
        await Next(bot, TrainingService.Sync, DBTrainingGroundInfoIncrement.Parser);
        await bot.SendGameAsync(TrainingService.ExitChallengeMode, new NullArg());
        Assert.NotEqual(0, (await Next(bot, TrainingService.ExitChallengeMode, TrainingExitChallengeModeResp.Parser)).Result);
        await Gm(bot, "!lvl 99"); await Gm(bot, "!job 1100");
        await bot.SendGameAsync(TrainingService.ExitChallengeMode, new NullArg());
        Assert.Equal(ErrorCodes.SceneMissing, (await Next(bot, TrainingService.ExitChallengeMode, TrainingExitChallengeModeResp.Parser)).Result);
        await bot.SendGameAsync(TrainingService.ChallengeReset, new NullArg());
        Assert.Equal(ErrorCodes.SceneMissing, (await Next(bot, TrainingService.ChallengeReset, TrainingChallengeResetRes.Parser)).Result);

        await bot.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = 2100009 });
        Assert.Equal(0, (await Next(bot, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        await LoadPrivate(bot, 2100009);
        // Practice has no challenge to reset.
        await bot.SendGameAsync(TrainingService.ChallengeReset, new NullArg());
        Assert.Equal(ErrorCodes.SceneMissing, (await Next(bot, TrainingService.ChallengeReset, TrainingChallengeResetRes.Parser)).Result);
        await bot.SendGameAsync(TrainingService.ChallengeMode, new NullArg());
        Assert.Equal(0, (await Next(bot, TrainingService.ChallengeMode, TrainingChallengeModeResp.Parser)).Result);
        long challenge = await LoadPrivate(bot, 2100011);
        await bot.SendGameAsync(DungeonService.ClientEvent, new ClientDungeonEvent { StrCmd = "OnPileChallengeStart" });
        await Next(bot, DungeonService.BaseInfo, DungeonBaseInfoNotify.Parser,
            r => r.DungeonId == challenge && r.Vars.Any(v => v.VarId == 3500000 && v.Vi64.Any(t => t > 0)));
        await bot.SendGameAsync(TrainingService.ChallengeReconnect, new NullArg());
        Assert.True((await Next(bot, TrainingService.ChallengeReconnect, TrainingChallengeReconnectRes.Parser)).EndTime > 0);

        await bot.SendGameAsync(TrainingService.ChallengeReset, new NullArg());
        Assert.Equal(0, (await Next(bot, TrainingService.ChallengeReset, TrainingChallengeResetRes.Parser)).Result);
        await bot.SendGameAsync(TrainingService.ChallengeReconnect, new NullArg());
        var stopped = await Next(bot, TrainingService.ChallengeReconnect, TrainingChallengeReconnectRes.Parser);
        Assert.Equal(0, stopped.EndTime);
        Assert.Equal(0, stopped.TotalDamage);

        await bot.SendGameAsync(TrainingService.ExitChallengeMode, new NullArg());
        Assert.Equal(0, (await Next(bot, TrainingService.ExitChallengeMode, TrainingExitChallengeModeResp.Parser)).Result);
        long practice = await LoadPrivate(bot, 2100009);
        Assert.Equal(practice, Session(bot).InstanceId);
    }

    [ClientDataFact]
    public void FestivalBetPayoutFollowsTheKoiBetTierOfTheWinnerCount()
    {
        var festival = Service<FestivalService>();
        var tiers = Ro3Emu.Server.Data.Config.KoiBetRewardConfig.All(Service<GameData>()).OrderBy(t => t.WinnerMin).ToList();
        Assert.Equal(0, festival.BetAward(0));
        foreach (var tier in tiers)
        {
            Assert.Equal(tier.AwardId, festival.BetAward((int)tier.WinnerMin));
            if (tier.WinnerMax > 0) Assert.Equal(tier.AwardId, festival.BetAward((int)tier.WinnerMax));
        }
        Assert.Equal(tiers[^1].AwardId, festival.BetAward(1_000_000)); // the last tier has no upper bound
        // The fewer the winners, the more each right bet pays.
        long Zeny(long award) => Service<AwardService>().ResolveForProgress(new RoleProgress(), award, 101).Grants.Sum(g => (long)g.Count);
        Assert.True(Zeny(festival.BetAward(1)) > Zeny(festival.BetAward(1_000_000)));
    }

    /// <summary>
    /// A training attempt is the session's: entering a training room, or switching its mode, writes it as the session
    /// arrives, on the room's loop (stage E1.5).
    /// </summary>
    [ClientDataFact]
    public async Task ATrainingAttemptIsWrittenOnItsSessionsLoop()
    {
        _mapLoops = 2;
        await _app.StopAsync(); await _app.DisposeAsync(); await InitializeAsync();
        var bot = await InWorld("TrainLoop");
        await Gm(bot, "!lvl 99");
        await Next(bot, TrainingService.Sync, DBTrainingGroundInfoIncrement.Parser);
        var shards = Service<LoopShards>();
        await OnLoop(() => { shards.Reset(); return Task.CompletedTask; });
        await bot.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = 2100009 });
        Assert.Equal(0, (await Next(bot, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        await LoadPrivate(bot, 2100009);
        var shardOfFirst = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(shards.ShardOf(Session(bot))));
        await bot.SendGameAsync(84061, new NullArg());
        Assert.Equal(0, (await Next(bot, 84061, TrainingChallengeModeResp.Parser)).Result);
        await LoadPrivate(bot, 2100011);
        // Both moves change loops (field -> room, room -> room), or the test would not see the writes it guards.
        var shardOfSecond = await Service<GameLoop>().InvokeAsync(() => Task.FromResult(shards.ShardOf(Session(bot))));
        Assert.NotEqual(shardOfFirst, shardOfSecond);

        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(shards.Snapshot(400))));
        Assert.Equal(2, snapshot.GetProperty("mapLoops").GetInt32());
        var origins = snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}").ToList();
        // No hop of the attempt's own; the room's entry (its spawns on the room's loop under the role's key) counts its
        // held hops for E2 (GameLoop.OnMapAsync).
        Assert.DoesNotContain(origins, o => o.Contains("training/", StringComparison.Ordinal));
    }

    /// <summary>A schedule change (a new playbook) re-arms every player's activity deadline on the player's loop (stage E1.5).</summary>
    [ClientDataFact]
    public async Task AScheduleChangeArmsEachPlayersDeadlineOnTheirLoop()
    {
        _mapLoops = 2;
        await _app.StopAsync(); await _app.DisposeAsync(); await InitializeAsync();
        var bot = await InWorld("SchedLoop");
        var shards = Service<LoopShards>();
        await Eventually(() => Session(bot).Activities.ActivitiesReady);
        await OnLoop(() =>
        {
            Assert.NotEqual(LoopShards.World, shards.ShardOf(Session(bot)));
            shards.Reset();
            return Task.CompletedTask;
        });
        var loop = Service<GameLoop>();
        async Task<T> OnPlayersLoop<T>(Func<T> read)
        {
            T value = default!;
            await loop.InvokeSharedAsync(() => loop.OnSessionAsync(Session(bot), _ => { value = read(); return Task.CompletedTask; }));
            return value;
        }
        var armed = await OnPlayersLoop(() => Service<Deadlines>().ScheduledLease(Session(bot), "new-activity"));
        // The direct (non-GM) switch, from off the loop: the schedules are re-armed by a posted pass.
        Assert.StartsWith("Playbook", Service<SeasonService>().SetPlayBook(101));
        // The pass goes through the world's queue to the player's loop (its own thread with Loops:Threads): work queued
        // the same way after it runs after it.
        await OnPlayersLoop(() => true);
        await OnPlayersLoop(() => true);
        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(shards.Snapshot(400))));
        Assert.DoesNotContain(snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => $"{o.Name}={o.Value}"),
            o => o.Contains("InvalidateAllSchedules", StringComparison.Ordinal));
        // The posted pass armed the deadline again (due now: the deadline's own tick may have fired it since, which arms
        // it once more, so the lease is what tells).
        var lease = await OnPlayersLoop(() => Service<Deadlines>().ScheduledLease(Session(bot), "new-activity"));
        Assert.NotNull(lease);
        Assert.NotEqual(armed, lease);
    }

    /// <summary>
    /// The festival's round is realm state (stage E1.5): a bet and an entry from a map's loop take its keys on the
    /// world's loop, and the entry's scene change stays on the member's loop.
    /// </summary>
    [ClientDataFact]
    public async Task AFestivalBetAndEntryFromAMapLoopAreTheWorldsRequests()
    {
        _mapLoops = 2;
        await _app.StopAsync(); await _app.DisposeAsync(); await InitializeAsync();
        var bot = await InWorld("FestLoop");
        await Gm(bot, "!lvl 99");
        _clock.SetLocal(2026, 10, 9, 18, 30, 10);
        await OnLoop(() => Service<Ro3Emu.Server.Game.Ownership.OwnerRegistry>()
            .RunRuntimeAsync("test/daily reconcile", () => Service<DailyActivityService>().ReconcileAsync(Session(bot))));
        await OnLoop(() => Service<Ro3Emu.Server.Game.Ownership.OwnerRegistry>()
            .RunRuntimeAsync("test/festival reconcile", () => Service<FestivalService>().ReconcileAsync()));
        _clock.SetLocal(2026, 10, 9, 18, 32);
        var shards = Service<LoopShards>();
        await OnLoop(() => { shards.Reset(); return Task.CompletedTask; });

        await bot.SendGameAsync(DailyActivityService.RingAccept, new CommonDailyActivityReq
        {
            ActivityId = FestivalService.ActivityId, RequestId = 751,
            RainbowKoiBet = new RainbowKoiBetReq { TargetPlayerId = (long)bot.Self!.Uuid },
        });
        Assert.Equal(0, (await Next(bot, DailyActivityService.RingAccept, CommonDailyActivityRes.Parser, r => r.RequestId == 751)).Result);
        await bot.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = FestivalService.Dungeon });
        Assert.Equal(0, (await Next(bot, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
        await LoadPrivate(bot, FestivalService.Dungeon);

        var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(shards.Snapshot(400));
        Assert.Equal(2, snapshot.GetProperty("mapLoops").GetInt32());
        var origins = snapshot.GetProperty("byOrigin").EnumerateObject().Select(o => o.Name).ToList();
        Assert.DoesNotContain(origins, o => o.StartsWith("reserve-world M->W", StringComparison.Ordinal));
    }

    [ClientDataFact]
    public async Task FestivalUsesAuthoredAnswerZonesAndPaysEachEntitlementOnce()
    {
        var bot = await InWorld("Festival");
        var failures = new FestivalErrors();
        Service<ILoggerFactory>().AddProvider(failures);
        Task ReconcileFestival() => OnLoop(() => Service<Ro3Emu.Server.Game.Ownership.OwnerRegistry>()
            .RunRuntimeAsync("test/festival reconcile", () => Service<FestivalService>().ReconcileAsync()));
        try
        {
            await Gm(bot, "!lvl 99");
            await bot.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = FestivalService.Dungeon });
            Assert.Equal(ErrorCodes.ActivityPeriod, (await Next(bot, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
            _clock.SetLocal(2026, 10, 9, 18, 30, 10);
            // The jump crosses the daily boundary: a heartbeat's daily reset clears DailyReady while it commits, and the
            // one candidate pass below would skip the role (a live server re-selects on the next second's tick). Settle
            // the reset first; it serialises with any heartbeat reset already running.
            await OnLoop(() => Service<Ro3Emu.Server.Game.Ownership.OwnerRegistry>()
                .RunRuntimeAsync("test/daily reconcile", () => Service<DailyActivityService>().ReconcileAsync(Session(bot))));
            await ReconcileFestival();
            _clock.SetLocal(2026, 10, 9, 18, 32);
            var bet = new CommonDailyActivityReq
            {
                ActivityId = FestivalService.ActivityId, RequestId = 701,
                RainbowKoiBet = new RainbowKoiBetReq { TargetPlayerId = (long)bot.Self!.Uuid + 900 }
            };
            await bot.SendGameAsync(DailyActivityService.RingAccept, bet);
            Assert.Equal(ErrorCodes.Parameter, (await Next(bot, DailyActivityService.RingAccept, CommonDailyActivityRes.Parser, r => r.RequestId == 701)).Result);
            bet.RequestId++; bet.RainbowKoiBet.TargetPlayerId = (long)bot.Self.Uuid;
            await bot.SendGameAsync(DailyActivityService.RingAccept, bet);
            Assert.Equal(0, (await Next(bot, DailyActivityService.RingAccept, CommonDailyActivityRes.Parser, r => r.RequestId == 702)).Result);
            bet.RequestId++;
            await bot.SendGameAsync(DailyActivityService.RingAccept, bet);
            Assert.Equal(ErrorCodes.RewardClaimed, (await Next(bot, DailyActivityService.RingAccept, CommonDailyActivityRes.Parser, r => r.RequestId == 703)).Result);
            await bot.SendGameAsync(DungeonService.Enter, new EnterDungeonReq { SceneEntry = FestivalService.Dungeon });
            Assert.Equal(0, (await Next(bot, DungeonService.Enter, EnterDungeonRsp.Parser)).Result);
            await LoadPrivate(bot, FestivalService.Dungeon);
            FestivalService.Round SavedRound()
            {
                using var db = Service<AccountStore>().Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT state FROM festival_round ORDER BY cycle DESC LIMIT 1";
                return System.Text.Json.JsonSerializer.Deserialize<FestivalService.Round>((byte[])cmd.ExecuteScalar()!)!;
            }
            // The questions are drawn at random per occurrence (LuckyMaxQuestionNum of them).
            var round = SavedRound();
            Assert.Equal(15, round.Questions.Length);
            Assert.Equal(15, round.Questions.Distinct().Count());
            int answer = (int)GameData.Int(Service<GameData>().Row("RainbowKoiQuestionConfig", round.Questions[0])!.Value, "_iQuestionAnswer");
            using var editor = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(ClientData.RepoRoot, "data", "sceneeditor", "sc_prontera_001_dg01_sceneeditor.json")));
            var center = editor.RootElement.GetProperty("m_kRegins").GetProperty(answer == 1 ? "27" : "28").GetProperty("center");
            var answerPosition = new Vec3
            { X = center.GetProperty("x").GetSingle(), Y = center.GetProperty("y").GetSingle(), Z = center.GetProperty("z").GetSingle() + 4 };
            // 4 m off the centre: inside the shapeType 1 circle (radius length 5.8), outside a 5.8 square.
            await bot.SendGameAsync(MsgId.Walk, new WalkReq { BStop = true, SpeedRate = 1, Pos = answerPosition });
            // Sending a frame only queues it. The direct ReconcileAsync call below can otherwise
            // overtake WalkAsync on the game loop and judge the old position at the answer deadline.
            bool arrived = false;
            for (int i = 0; i < 400 && !arrived; i++)
            {
                await OnLoop(() =>
                {
                    var position = Session(bot).Position;
                    arrived = Math.Abs(position.X - answerPosition.X) < 0.01f
                        && Math.Abs(position.Z - answerPosition.Z) < 0.01f;
                    return Task.CompletedTask;
                });
                if (!arrived) await Task.Delay(20);
            }
            Assert.True(arrived, "The authoritative player position did not reach the authored answer zone.");
            var plan = Service<AwardService>().Resolve(Session(bot), 85001, 101);
            var item = plan.Grants[0];
            // The right bet pays the KoiBetRewardConfig tier of one winner, in the same currency.
            var betItem = Service<AwardService>().Resolve(Session(bot), Service<FestivalService>().BetAward(1), 101).Grants[0];
            Assert.Equal(item.Entry, betItem.Entry);
            long before = Service<CharacterService>().CountOf(Session(bot), item.Entry);
            _clock.SetLocal(2026, 10, 9, 18, 35, 1);
            await ReconcileFestival();
            var store = Service<AccountStore>();
            long roleId = (long)bot.Self.Uuid;
            long CountRows(string sql, string? source = null)
            {
                using var db = store.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = sql;
                if (sql.Contains("$role", StringComparison.Ordinal)) cmd.Parameters.AddWithValue("$role", roleId);
                if (sql.Contains("$source", StringComparison.Ordinal)) cmd.Parameters.AddWithValue("$source", source ?? "");
                return (long)cmd.ExecuteScalar()!;
            }
            long cycle;
            using (var db = store.Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT cycle FROM festival_round ORDER BY cycle DESC LIMIT 1";
                cycle = (long)cmd.ExecuteScalar()!;
            }
            string completionSource = $"festival/{cycle}/complete";
            const string rewardCount = "SELECT count(*) FROM festival_reward WHERE role_id=$role";
            const string completionCount = "SELECT count(*) FROM operation_receipt WHERE command_kind='event/festival-complete' AND source_key=$source";
            Assert.Equal(0, CountRows(rewardCount));
            Assert.Equal(0, CountRows(completionCount, completionSource));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.BeforeOwnedCommitForTest = label =>
            {
                if (label != "economy/event/festival-complete") return Task.CompletedTask;
                entered.TrySetResult();
                return release.Task;
            };
            Task completion;
            Task retry;
            try
            {
                // A candidate alone answers every question: the right first answer keeps the quiz going, and the
                // occurrence settles at its end with the candidate first.
                _clock.AdvanceSeconds(30);
                await ReconcileFestival();
                var judged = SavedRound();
                Assert.False(judged.Complete);
                Assert.Equal([(long)answer], judged.Answers);
                Assert.Contains(Ro3Emu.Server.Game.Ownership.ReservationKey.Role(roleId), Service<FestivalService>().RoundKeys());
                // Bobo's verdict (ChatConfig 5409) reaches the candidate once the verdict is saved.
                Assert.True(SpinWait.SpinUntil(() => Broadcasts(bot).Any(b => b.ChatId == 5409), TimeSpan.FromSeconds(5)));
                _clock.AdvanceSeconds(checked((int)(judged.End - _clock.GetUtcNow().ToUnixTimeSeconds())));
                completion = ReconcileFestival();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(before, Service<CharacterService>().CountOf(Session(bot), item.Entry));
                Assert.Equal(0, CountRows(rewardCount));
                Assert.Equal(0, CountRows(completionCount, completionSource));
                retry = ReconcileFestival();
                await Task.Delay(30);
                Assert.False(retry.IsCompleted);
                Assert.Equal(0, CountRows(completionCount, completionSource));
            }
            finally { release.TrySetResult(); store.BeforeOwnedCommitForTest = null; }
            await Task.WhenAll(completion, retry).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(before + item.Count + betItem.Count, Service<CharacterService>().CountOf(Session(bot), item.Entry));
            Assert.Equal(2, CountRows(rewardCount));
            Assert.Equal(1, CountRows(completionCount, completionSource));
            await ReconcileFestival();
            Assert.Equal(before + item.Count + betItem.Count, Service<CharacterService>().CountOf(Session(bot), item.Entry));
            Assert.Equal(1, CountRows(completionCount, completionSource));
            // The settled round stays loaded for days: its reconcile no longer reserves the players.
            Assert.True(SavedRound().Complete);
            Assert.DoesNotContain(Ro3Emu.Server.Game.Ownership.ReservationKey.Role(roleId), Service<FestivalService>().RoundKeys());
            // 5412 names the winner to everyone online.
            Assert.True(SpinWait.SpinUntil(() => Broadcasts(bot).Any(b => b.ChatId == 5412
                && b.ParamList[1].Params.Single() == Session(bot).Role!.Name), TimeSpan.FromSeconds(5)));
            using (var db = Service<AccountStore>().Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT grants FROM festival_reward WHERE role_id=$r AND claimed=1 ORDER BY source";
                cmd.Parameters.AddWithValue("$r", (long)bot.Self.Uuid);
                using var frozen = cmd.ExecuteReader();
                int rows = 0;
                while (frozen.Read())
                {
                    var grants = System.Text.Json.JsonSerializer.Deserialize<AwardGrant[]>((byte[])frozen.GetValue(0));
                    Assert.NotNull(grants);
                    Assert.Contains(grants, grant => grant.Entry == item.Entry && (grant.Count == item.Count || grant.Count == betItem.Count));
                    rows++;
                }
                Assert.Equal(2, rows);
            }
            await bot.DisposeAsync(); await WaitOffline("festival");
            await using var again = await InWorld("Festival", false);
            Assert.Equal(before + item.Count + betItem.Count, Service<CharacterService>().CountOf(Session(again), item.Entry));
        }
        catch (Exception error)
        {
            throw new InvalidOperationException("Festival error logs: " + string.Join(" | ", failures.Messages)
                + "; recent bot messages: " + string.Join(",", bot.Inbox.Snapshot().TakeLast(12)
                    .Select(message => $"{message.Kind}:{message.MsgId}:{message.Name}")), error);
        }
    }

    [Fact]
    public async Task UnknownCashOrdersAndForgedPaymentReportsAreRefused()
    {
        // The shop is free (Ro3Emu:Shop:FreeProducts, PaidProductsTests), but only for the client's own products and orders.
        await using var bot = await InWorld("CashRefused");
        await bot.SendGameAsync(2001, new CreateOrderReq { ChargeType = 2, ChargeId = 199, Amount = 1 });
        Assert.Equal(ErrorCodes.TopUpOption, (await Next(bot, 2001, CreateOrderResp.Parser)).Result);
        await bot.SendGameAsync(2002, new PayResultReq { OrderId = "client-forged" });
        var reply = await Next(bot, 2002, PayResultResp.Parser);
        Assert.Equal(ErrorCodes.ShopGiftOrderMissing, reply.Result); Assert.Equal("client-forged", reply.OrderId);
    }

    private static IEnumerable<SystemBoardCastMsgNtf> Broadcasts(BotClient bot) =>
        bot.Inbox.Snapshot().Where(e => e.IsGame(1022)).Select(e => SystemBoardCastMsgNtf.Parser.ParseFrom(e.Body));

    private async Task WaitOffline(string account)
    {
        for (int i = 0; i < 100 && Service<SessionRegistry>().All().Any(s => s.Account == account); i++) await Task.Delay(20);
    }
}
