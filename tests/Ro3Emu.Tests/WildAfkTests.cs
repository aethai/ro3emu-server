using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>OnHook requests and 5035/5027/5004 through the real game gate; clock/HP fixtures shorten long fights/days.</summary>
public partial class WildAfkTests : IAsyncLifetime
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "ro3emu-afk-" + Guid.NewGuid().ToString("N"));
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private WebApplication _app = null!;
    private string _http = "";
    private protected T Service<T>() where T : notnull => _app.Services.GetRequiredService<T>();

    /// <summary>Stage C3: field kills deferred to the role's checkpoint (WildAfkCheckpointTests runs every test so).</summary>
    protected virtual bool Checkpoint => false;

    public async Task InitializeAsync()
    {
        var (hp, mp, gp) = TestPorts.FreePorts();
        _app = ServerHost.Create([], o =>
        {
            o.DataDir = _dataDir; o.GameDataDir = Path.Combine(ClientData.RepoRoot, "data");
            o.HttpPort = hp; o.MicroGatePort = mp; o.GameGatePort = gp;
            o.FieldKillCheckpoint.Enabled = Checkpoint;
        });
        Service<SeasonService>().SetPlayBook(101);
        SureHitRolls.Install(_app); // lethal hits are prepared; a FLEE miss would only be noise
        await _app.StartAsync();
        _http = $"http://127.0.0.1:{hp}";
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        try { Directory.Delete(_dataDir, true); } catch (IOException) { }
    }

    private protected async Task<BotClient> InWorld(string name = "Alice", bool create = true)
    {
        var bot = new BotClient(_http, File.ReadAllText(Path.Combine(_dataDir, "gate_rsa_public.pem")));
        await bot.LoginAsync(name.ToLowerInvariant(), "pw");
        await bot.EnterGateAsync();
        long id = create ? (await bot.CreateRoleAsync(name)).RoleBaseInfo.Id : bot.Roles.Single().Id;
        await bot.EnterWorldAsync(id);
        return bot;
    }

    private protected static async Task<T> Next<T>(BotClient bot, uint id, MessageParser<T> parser, Func<T, bool>? match = null) where T : IMessage<T>
    {
        var e = await bot.Inbox.WaitAsync(e => e.IsGame(id) && (match == null || match(parser.ParseFrom(e.Body))), Wait);
        return parser.ParseFrom(e.Body);
    }

    private async Task Gm(BotClient bot, string command)
    {
        using var client = new HttpClient();
        (await client.PostAsync($"{_http}/ro3emu/gm?account={bot.Account}", Operator.Command(command))).EnsureSuccessStatusCode();
    }

    private protected GameSession Session(BotClient bot) => Service<SessionRegistry>().All().Single(s => s.Account == bot.Account && s.Role != null);
    private protected Task OnLoop(Func<Task> work) => Service<GameLoop>().InvokeAsync(work);
    /// <summary>The character gate's barrier writes a dirty field journal.</summary>
    private protected Task Barrier(BotClient bot)
    {
        var session = Session(bot);
        return OnLoop(async () => { using var held = await CharacterService.LockAsync(session); });
    }
    private Task OnOwnedLoop(BotClient bot, string origin, Func<GameSession, Task> work)
    {
        var session = Session(bot);
        return OnLoop(() => Service<OwnerRegistry>().RunSessionAsync(origin,
            [ReservationKey.Role(session.Role!.Id)], session, () => work(session)));
    }
    private protected Task<T> State<T>(BotClient bot, Func<GameSession, T> read) => Service<GameLoop>().InvokeAsync(() => Task.FromResult(read(Session(bot))));

    private protected async Task Eligible(BotClient bot)
    {
        await Gm(bot, "!lvl 37");
        await Gm(bot, "!quest done 10105090");
    }

    /// <summary>An MVP or boss that targets the player suspends Bonus Time (MvpHate). The targets are collected once per map
    /// per loop tick, so a target taken or dropped counts from the next tick.</summary>
    [ClientDataFact]
    public async Task AnMvpTargetingThePlayerCountsFromTheNextTick()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        var data = Service<Ro3Emu.Server.Data.GameData>();
        var boss = Service<MonsterService>().Template((int)Ro3Emu.Server.Data.Config.NPCConfig.All(data).First(n => n.NPCSubType is 3 or 4
            && Service<MonsterService>().Template((int)n.Id) != null).Id)!;
        var afk = Service<WildAfkService>();
        var loop = Service<GameLoop>();
        MonsterUnit? mvp = null;
        await OnLoop(async () =>
        {
            var player = Session(bot);
            mvp = new MonsterUnit
            {
                Uid = 990001, SceneEntry = player.SceneEntry, InstanceId = player.InstanceId, X = player.Position.X,
                Y = player.Position.Y, Z = player.Position.Z, Hp = 1000, Template = boss, Target = player,
                Group = new SpawnGroup(-1, false, 1, 0, [], []), Home = new SpawnPoint(-1, 0, 0, 0, 0, (int)boss.NpcId),
            };
            await Service<World>().AddUnitAsync(mvp);
        });
        // Both TickSerial and the aggro cache belong to the player's map. A world-loop read returns false on split maps.
        Task<T> ReadMap<T>(Func<GameSession, T> read) => loop.InvokeSharedAsync(() =>
        {
            var player = Session(bot);
            return loop.OnSessionAsync(player, () => Task.FromResult(read(player)));
        });
        Task<long> MapTick() => ReadMap(_ => loop.TickSerial);
        long tick = await MapTick();
        Assert.True(SpinWait.SpinUntil(() => MapTick().Result > tick, Wait));
        Assert.True(await ReadMap(afk.MvpAggro));
        await loop.InvokeAsync(() => { mvp!.Target = null; return Task.CompletedTask; });
        tick = await MapTick();
        Assert.True(SpinWait.SpinUntil(() => MapTick().Result > tick, Wait));
        Assert.False(await ReadMap(afk.MvpAggro));
    }

    /// <summary>A player who stopped Bonus Time can turn it back on in town: the switch already stays on when they walk from a
    /// field into town. It waits there suspended and consumes nothing.</summary>
    [ClientDataFact]
    public async Task BonusTimeStoppedOnAFieldCanBeTurnedBackOnInTown()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await bot.SendGameAsync(WildAfkService.Pause, new PauseHighMultiplierTimeReq());
        Assert.Equal(0, (await Next(bot, WildAfkService.Pause, PauseHighMultiplierTimeRsp.Parser)).Result);
        await Warp(bot, 10100); // MapConfig._iSceneType=0, Prontera
        await OnOwnedLoop(bot, "AFK toggle cooldown fixture", s =>
        {
            s.Activities.WildAfk!.LastToggleMs = 0;
            return Task.CompletedTask;
        });
        await bot.SendGameAsync(WildAfkService.Start, new StartHighMultiplierTimeReq());
        Assert.Equal(0, (await Next(bot, WildAfkService.Start, StartHighMultiplierTimeRsp.Parser)).Result);
        Assert.True(await State(bot, s => s.Activities.WildAfk!.Info.IsHighMagnification && s.Activities.WildAfk.Info.IsSuspended));
    }

    private protected async Task Warp(BotClient bot, int scene)
    {
        await Gm(bot, $"!warp {scene}");
        var sw = await Next(bot, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser);
        Assert.Equal(scene, sw.SceneEntry);
        await bot.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = sw.SceneEntry });
        Assert.Equal(0, (await Next(bot, MsgId.SceneLoaded, SceneLoadedResp.Parser)).Result);
    }

    private static async Task<long> Query(BotClient bot)
    {
        await bot.SendGameAsync(WildAfkService.Info, new WildAFKInfoReq());
        return (await Next(bot, WildAfkService.Info, WildAFKInfoRsp.Parser)).CurAfkTime;
    }

    private protected async Task Auto(BotClient bot, bool enabled)
    {
        await bot.SendGameAsync(31054, new SetAutoBattleReq { IsAutoBattle = enabled });
        await Query(bot); // request/response barrier for NullArg 31054
    }

    [ClientDataFact]
    public async Task DirectRoleSelectionPersistsOldAfkAllowanceAndFraction()
    {
        await using var bot = await InWorld();
        var oldSession = Session(bot);
        long alice = oldSession.Role!.Id;
        var oldState = oldSession.Activities.WildAfk!;
        var bob = (await bot.CreateRoleAsync("Bob")).RoleBaseInfo.Id;

        await OnOwnedLoop(bot, "AFK role-switch fixture", _ =>
        {
            // Leave this state pending until role selection; the periodic ticker must not save it first.
            Service<GameLoop>().Remove(Service<WildAfkService>());
            oldState.Info.HighMultiplierTimeSeconds = 1234;
            oldState.RemainderMs = 427;
            oldState.ConsumedTodaySeconds = 17;
            return Task.CompletedTask;
        });
        await bot.EnterWorldAsync(bob); // direct LoginRoleSelect while Alice still owns the session

        var saved = JsonSerializer.Deserialize<WildAfkService.State>(Service<RoleStore>().LoadWildAfk(alice)!)!;
        Assert.Equal(1234, saved.Info.HighMultiplierTimeSeconds);
        Assert.Equal(427, saved.RemainderMs);
        Assert.Equal(17, saved.ConsumedTodaySeconds);
        Assert.NotSame(oldState, oldSession.Activities.WildAfk);
        Assert.Equal(bob, oldSession.Role!.Id);
        Assert.Equal(3600, oldSession.Activities.WildAfk!.Info.HighMultiplierTimeSeconds);
        Assert.Equal(0, oldSession.Activities.WildAfk.RemainderMs);
        Assert.False(oldSession.Combat.AutoBattle);
    }

    private protected async Task<int> Kill(BotClient bot)
    {
        var (npc, resumed) = await KillRecorded(bot);
        // LC_DAL_OnHook applies optional increment scalars: resuming must explicitly carry false.
        Assert.True(resumed.HasIsSuspended);
        Assert.False(resumed.IsSuspended);
        return npc;
    }

    private protected async Task<(int Npc, DBWildAFKInfoIncrement Sync)> KillRecorded(BotClient bot)
    {
        long uid = 0;
        int npc = 0;
        Vec3 position = null!;
        await OnLoop(() =>
        {
            var s = Session(bot);
            var m = Service<World>().Map(s.WorldScene).Units.OfType<MonsterUnit>()
                .First(m => !m.Dead && m.Template.NpcId == 5000001);
            m.Hp = 1; m.Moving = false; m.NextRoamMs = long.MaxValue;
            uid = m.Uid; npc = m.Template.NpcId; position = m.Pos;
            return Task.CompletedTask;
        });
        await bot.SendGameAsync(MsgId.Walk, new WalkReq { Pos = position, BStop = true, SpeedRate = 1 });
        await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
        Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
        await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, x => x.Dsts.Any(d => d.DstID == uid && d.IsDead));
        return (npc, await Next(bot, WildAfkService.Sync, DBWildAFKInfoIncrement.Parser,
            x => x.HasTodayKillCount && x.TodayKillCount > 0));
    }

    [ClientDataFact]
    public async Task LoginInitializes5035AndLockedOrDungeonRequestsAreRefused()
    {
        await using var bot = await InWorld();
        var info = await Next(bot, WildAfkService.Sync, DBWildAFKInfoIncrement.Parser);
        Assert.True(info.SyncAllMark);
        Assert.True(info.IsInit);
        Assert.Equal(3600, info.HighMultiplierTimeSeconds);
        Assert.True(info.IsSuspended);
        await bot.SendGameAsync(WildAfkService.Start, new StartHighMultiplierTimeReq());
        Assert.Equal(ErrorCodes.FeatureUnavailable, (await Next(bot, WildAfkService.Start, StartHighMultiplierTimeRsp.Parser)).Result);
        await bot.SendGameAsync(WildAfkService.Collection, new SetMonsterCollectionReq { MonsterId = 5000001, IsAdd = true });
        Assert.Equal(ErrorCodes.FeatureUnavailable, (await Next(bot, WildAfkService.Collection, SetMonsterCollectionRsp.Parser)).Result);
        await Eligible(bot);
        await Warp(bot, 10141); // MapConfig._iSceneType=6, a cave: Bonus Time runs there too
        await bot.SendGameAsync(WildAfkService.Start, new StartHighMultiplierTimeReq());
        Assert.NotEqual(ErrorCodes.AfkDungeon, (await Next(bot, WildAfkService.Start, StartHighMultiplierTimeRsp.Parser)).Result);
        await bot.SendGameAsync(WildAfkService.OfflineReward, new ReceiveOfflineRewardReq());
        Assert.Equal(ErrorCodes.AfkNoSummary, (await Next(bot, WildAfkService.OfflineReward, ReceiveOfflineRewardRsp.Parser)).Result);
        Assert.Equal(3600, await Query(bot));
    }

    /// <summary>LC_DAL_OnHook arms the "Bonus Time used up" tip (StartHighHook) only from a 5035 change carrying
    /// isHighMagnification true, never from the full 5035 a login or a start sends: such a change follows them.</summary>
    [ClientDataFact]
    public async Task LoginAndStartArmTheEndOfBonusTimeNotice()
    {
        static bool Arms(DBWildAFKInfoIncrement x) => !x.SyncAllMark && x.HasIsHighMagnification && x.IsHighMagnification;
        await using var bot = await InWorld();
        var full = await Next(bot, WildAfkService.Sync, DBWildAFKInfoIncrement.Parser);
        Assert.True(full.SyncAllMark && full.IsHighMagnification);
        var armed = await Next(bot, WildAfkService.Sync, DBWildAFKInfoIncrement.Parser, x => !x.SyncAllMark);
        Assert.True(Arms(armed));
        Assert.False(armed.HasHighMultiplierTimeSeconds); // the change carries the flag alone
        await Eligible(bot);
        await Warp(bot, 10141);
        await bot.SendGameAsync(WildAfkService.Pause, new PauseHighMultiplierTimeReq());
        Assert.Equal(0, (await Next(bot, WildAfkService.Pause, PauseHighMultiplierTimeRsp.Parser)).Result);
        await OnOwnedLoop(bot, "AFK toggle cooldown fixture", s => // past OnHookPauseButtonCD
        {
            s.Activities.WildAfk!.LastToggleMs = 0;
            return Task.CompletedTask;
        });
        await bot.SendGameAsync(WildAfkService.Start, new StartHighMultiplierTimeReq());
        Assert.Equal(0, (await Next(bot, WildAfkService.Start, StartHighMultiplierTimeRsp.Parser)).Result);
        await Next(bot, WildAfkService.Sync, DBWildAFKInfoIncrement.Parser, x => x.SyncAllMark && x.IsHighMagnification);
        await Next(bot, WildAfkService.Sync, DBWildAFKInfoIncrement.Parser, Arms);
    }

    [ClientDataFact]
    public async Task FavoritesValidateCapDuplicatesRemovalAndSurviveReconnect()
    {
        long role;
        await using (var bot = await InWorld())
        {
            await Eligible(bot);
            role = (long)bot.Self!.Uuid;
            async Task<int> Collect(int id, bool add)
            {
                await bot.SendGameAsync(WildAfkService.Collection, new SetMonsterCollectionReq { MonsterId = id, IsAdd = add });
                return (await Next(bot, WildAfkService.Collection, SetMonsterCollectionRsp.Parser)).Result;
            }
            Assert.Equal(ErrorCodes.AfkCollectionInvalid, await Collect(-9, true));
            Assert.Equal(0, await Collect(5000001, true));
            Assert.Equal(ErrorCodes.AfkCollectionExists, await Collect(5000001, true));
            Assert.Equal(ErrorCodes.AfkCollectionMissing, await Collect(5000002, false));
            for (int i = 2; i <= 7; i++) Assert.Equal(0, await Collect(5000000 + i, true));
            Assert.Equal(ErrorCodes.AfkCollectionFull, await Collect(5000008, true));
            Assert.Equal(0, await Collect(5000001, false));
            Assert.Equal(0, await Collect(5000008, true));
        }
        await using var again = await InWorld(create: false);
        var info = await Next(again, WildAfkService.Sync, DBWildAFKInfoIncrement.Parser);
        Assert.Equal(Enumerable.Range(5000002, 7), info.MonsterCollection.All.Value);
        var saved = JsonSerializer.Deserialize<WildAfkService.State>(Service<RoleStore>().LoadWildAfk(role)!)!;
        Assert.Equal(info.MonsterCollection.All.Value, saved.Info.MonsterCollection);
        Assert.Equal(3600, info.HighMultiplierTimeSeconds);
    }

    [ClientDataFact]
    public async Task RealFieldKillResumesTimerAndProducesPersistentDropsAndSnapshots()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        Assert.True(await State(bot, s => s.Activities.WildAfk!.Info.IsSuspended));
        int npc = await Kill(bot);
        Assert.False(await State(bot, s => s.Activities.WildAfk!.Info.IsSuspended));
        await Task.Delay(1200);
        Assert.InRange(await Query(bot), 3597, 3599);

        await OnOwnedLoop(bot, "AFK snapshot fixture", _ =>
        {
            Session(bot).Activities.WildAfk!.Info.CurrentSnapshot.Timestamp -= 6;
            return Task.CompletedTask;
        });
        await bot.SendGameAsync(WildAfkService.Snapshot, new GenerateAFKDropSnapshotReq());
        Assert.Equal(0, (await Next(bot, WildAfkService.Snapshot, GenerateAFKDropSnapshotRsp.Parser)).Result);
        await bot.SendGameAsync(WildAfkService.Pause, new PauseHighMultiplierTimeReq());
        var paused = await Next(bot, WildAfkService.Pause, PauseHighMultiplierTimeRsp.Parser);
        Assert.Equal(0, paused.Result);
        Assert.True(paused.ConsumedTimeSeconds >= 1);
        var info = await Next(bot, WildAfkService.Sync, DBWildAFKInfoIncrement.Parser,
            x => x.SyncAllMark && !x.IsHighMagnification && x.CurrentSnapshot != null);
        var record = Assert.Single(info.DailyDropRecords).Value.All;
        Assert.Equal(1, record.MonsterKillCount[npc]);
        Assert.True(record.ItemDropCount[100] > 0);
        Assert.Equal(record.ItemDropCount[100], info.CurrentSnapshot.All.ItemDropCount[100]);
        Assert.Empty(info.PreviousSnapshot.All.ItemDropCount);
        Assert.Equal(paused.RemainingTimeSeconds, await Query(bot));
        await bot.SendGameAsync(WildAfkService.Snapshot, new GenerateAFKDropSnapshotReq());
        Assert.Equal(ErrorCodes.Cooldown, (await Next(bot, WildAfkService.Snapshot, GenerateAFKDropSnapshotRsp.Parser)).Result);
        var saved = JsonSerializer.Deserialize<WildAfkService.State>(Service<RoleStore>().LoadWildAfk((long)bot.Self!.Uuid)!)!;
        Assert.Equal(info.CurrentSnapshot.All, saved.Info.CurrentSnapshot);
    }

    [ClientDataTheory]
    [InlineData(0, true, 207)]
    [InlineData(10, true, 235)] // 207 + floor(207 * 14%)
    [InlineData(11, false, 24)] // 21 + floor(21 * 16%)
    public async Task FieldKillAppliesTheStatueOnlyInAutoBattle(int statueLevel, bool bonusTime, int expectedAutoExp)
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10113); // Yoyo is level 30; player level 37 gives a 70% correction for both tables.

        async Task<int> KillYoyoAndReadExp(int killCount)
        {
            long uid = 0;
            Vec3 position = null!;
            await OnLoop(() =>
            {
                var s = Session(bot);
                var monster = Service<World>().Map(s.WorldScene).Units.OfType<MonsterUnit>()
                    .First(m => !m.Dead && m.Template.NpcId == 5000021);
                monster.Hp = 1; monster.Moving = false; monster.NextRoamMs = long.MaxValue;
                uid = monster.Uid; position = monster.Pos;
                return Task.CompletedTask;
            });
            await bot.SendGameAsync(MsgId.Walk, new WalkReq { Pos = position, BStop = true, SpeedRate = 1 });
            await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
            Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            await Next(bot, CombatService.SkillHit, SkillHitInfo.Parser, x => x.Dsts.Any(d => d.DstID == uid && d.IsDead));
            var reward = await Next(bot, CharacterService.GetRewardNotify, GetRewardNotify.Parser,
                x => x.RewardType.Contains(1) && x.Rewards.Any(i => i.ItemEntry == 100 && i.Stack < 1000));
            await Next(bot, WildAfkService.Sync, DBWildAFKInfoIncrement.Parser,
                x => x.HasTodayKillCount && x.TodayKillCount == killCount);
            return reward.Rewards.Single(i => i.ItemEntry == 100).Stack;
        }

        Assert.Equal(37, await State(bot, s => s.Progress!.Level));
        await OnLoop(() =>
        {
            Session(bot).Instances.OdinStatue!.CurLv = statueLevel;
            return Task.CompletedTask;
        });
        int manual = await KillYoyoAndReadExp(1);
        Assert.Equal(207, manual); // Bonus Time without Auto Battle: NPCDropConfig env 1, corrected by 70%, no statue.
        if (!bonusTime)
        {
            await bot.SendGameAsync(WildAfkService.Pause, new PauseHighMultiplierTimeReq());
            Assert.Equal(0, (await Next(bot, WildAfkService.Pause, PauseHighMultiplierTimeRsp.Parser)).Result);
        }
        await Auto(bot, true);
        Assert.Equal(expectedAutoExp, await KillYoyoAndReadExp(2));
    }

    [ClientDataFact]
    public async Task FieldKillsRunBonusTimeWithoutTheClientAutoBattle()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        Assert.False(await State(bot, s => s.Combat.AutoBattle));
        await Kill(bot);
        Assert.False(await State(bot, s => s.Activities.WildAfk!.Info.IsSuspended));
        Assert.True(await State(bot, s => s.Activities.WildAfk!.LastKillAtMs > 0));
        await OnOwnedLoop(bot, "AFK manual clock fixture", _ =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var s = Session(bot).Activities.WildAfk!;
            s.Info.HighMultiplierTimeSeconds = 3600;
            s.AccountedAtMs = now - 5000;
            s.LastKillAtMs = now;
            s.RemainderMs = 0;
            return Task.CompletedTask;
        });
        Assert.Equal(3595, await Query(bot));
        Assert.False(await State(bot, s => s.Activities.WildAfk!.Info.IsSuspended));
    }

    private protected Task RunningClock(BotClient bot) => OnOwnedLoop(bot, "AFK running fixture", _ =>
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var s = Session(bot).Activities.WildAfk!;
        s.Info.HighMultiplierTimeSeconds = 3600; s.Info.IsHighMagnification = true; s.Info.IsSuspended = false;
        s.AccountedAtMs = now; s.LastKillAtMs = now; s.RemainderMs = 0;
        return Task.CompletedTask;
    });

    private protected WildAfkService.State StoredAfk(long role) => JsonSerializer.Deserialize<WildAfkService.State>(Service<RoleStore>().LoadWildAfk(role)!)!;

    [ClientDataFact]
    public async Task RunningClockIsSavedLazilyWithoutALoopWriteEachSecond()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        if (Checkpoint) await Barrier(bot); // a deferred kill holds lazy clock writes until its checkpoint
        await Query(bot); // the kill's own durable reconcile is done before the observer starts
        Service<Ro3Emu.Server.Game.Persistence.WildAfkPersistence>().Interval = TimeSpan.FromMilliseconds(500);
        long role = (long)bot.Self!.Uuid;
        var accounts = Service<AccountStore>();
        int loopWrites = 0;
        accounts.WriteSyncPlanObserved = (plan, onLoop) =>
        { if (onLoop && plan is Ro3Emu.Server.Accounts.Persistence.RoleBlobWritePlan { Column: "wild_afk" }) Interlocked.Increment(ref loopWrites); };
        try
        {
            await RunningClock(bot);
            var until = DateTime.UtcNow + Wait;
            while (StoredAfk(role).Info.HighMultiplierTimeSeconds is not (< 3600 and > 3590))
            {
                if (DateTime.UtcNow > until) throw new TimeoutException("the running clock never reached the database");
                await Task.Delay(50);
            }
            Assert.False(await State(bot, s => s.Activities.WildAfk!.Info.IsSuspended));
            Assert.Equal(0, loopWrites);
        }
        finally { accounts.WriteSyncPlanObserved = null; }
    }

    private protected async Task LazilyDirtyClock(BotClient bot, Ro3Emu.Server.Game.Persistence.WildAfkPersistence lazy)
    {
        var until = DateTime.UtcNow + Wait;
        while (!await State(bot, s => lazy.IsDirty(s) && s.Activities.WildAfk!.Info.HighMultiplierTimeSeconds < 3600))
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("the clock never became lazily dirty");
            await Task.Delay(50);
        }
    }

    [ClientDataFact]
    public async Task AKillAndLeavingWriteAClockTheLazySaveHasNotReached()
    {
        if (Checkpoint) return; // each kill writes its own clock: the contract without field checkpoints
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Query(bot);
        var lazy = Service<Ro3Emu.Server.Game.Persistence.WildAfkPersistence>();
        lazy.Interval = TimeSpan.FromHours(1);
        long role = (long)bot.Self!.Uuid;

        // The kill's parent reward compares the stored state with memory, and a tick can leave the clock unsaved after the
        // kill's own reconcile: that must not refuse the reward.
        await RunningClock(bot);
        long kills = StoredAfk(role).Info.TodayKillCount;
        var rewards = Service<RewardService>();
        var qualifies = rewards.QualifiesForBonus!;
        bool unsavedAtStage = false;
        rewards.QualifiesForBonus = async (s, monster) =>
        {
            bool bonus = await qualifies(s, monster);
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!lazy.IsDirty(s) && DateTime.UtcNow < until) await Task.Delay(50);
            unsavedAtStage = lazy.IsDirty(s);
            return bonus;
        };
        await KillRecorded(bot);
        rewards.QualifiesForBonus = qualifies;
        await Query(bot);
        Assert.True(unsavedAtStage);
        Assert.Equal(kills + 1, StoredAfk(role).Info.TodayKillCount);

        await RunningClock(bot);
        await LazilyDirtyClock(bot, lazy);
        var session = Session(bot);
        await OnLoop(() => Service<WildAfkService>().LeaveAsync(session));
        Assert.InRange(StoredAfk(role).Info.HighMultiplierTimeSeconds, 3500, 3599);
        Assert.False(await Service<GameLoop>().InvokeAsync(() => Task.FromResult(lazy.IsDirty(session))));
    }

    [ClientDataFact]
    public async Task AFieldKillWritesTheUnsavedClockWithItsRewardWithoutALoopWrite()
    {
        if (Checkpoint) return; // each kill writes its own clock: the contract without field checkpoints
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Query(bot);
        var lazy = Service<Ro3Emu.Server.Game.Persistence.WildAfkPersistence>();
        lazy.Interval = TimeSpan.FromHours(1);
        long role = (long)bot.Self!.Uuid;
        await RunningClock(bot);
        await LazilyDirtyClock(bot, lazy);
        long kills = StoredAfk(role).Info.TodayKillCount;
        var accounts = Service<AccountStore>();
        int loopWrites = 0;
        accounts.WriteSyncPlanObserved = (plan, onLoop) =>
        { if (onLoop && plan is Ro3Emu.Server.Accounts.Persistence.RoleBlobWritePlan { Column: "wild_afk" }) Interlocked.Increment(ref loopWrites); };
        try { await KillRecorded(bot); }
        finally { accounts.WriteSyncPlanObserved = null; }
        await Query(bot);

        // #484: the kill no longer waits on a durable clock write of its own; the reward's transaction carries the clock.
        Assert.Equal(0, loopWrites);
        var stored = StoredAfk(role).Info;
        Assert.Equal(kills + 1, stored.TodayKillCount);
        Assert.InRange(stored.HighMultiplierTimeSeconds, 1, 3599);
    }

    [ClientDataFact]
    public async Task AFieldKillWaitsForAnInFlightLazyClockWriteInsteadOfOvertakingIt()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Query(bot);
        if (Checkpoint) await Barrier(bot); // a deferred warm-up kill holds lazy clock writes until its checkpoint
        var lazy = Service<Ro3Emu.Server.Game.Persistence.WildAfkPersistence>();
        long role = (long)bot.Self!.Uuid;
        var accounts = Service<AccountStore>();
        var rewards = Service<RewardService>();
        var settle = rewards.BeforeAfkKill!;
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int loopWrites = 0;
        accounts.BeforeLazyWriteForTest = async label =>
        {
            if (label != "role/write-blob" || !captured.TrySetResult()) return;
            await release.Task;
        };
        rewards.BeforeAfkKill = (s, monster) => { if (lazy.InFlight(s)) waiting.TrySetResult(); return settle(s, monster); };
        accounts.WriteSyncPlanObserved = (plan, onLoop) =>
        { if (onLoop && plan is Ro3Emu.Server.Accounts.Persistence.RoleBlobWritePlan { Column: "wild_afk" }) Interlocked.Increment(ref loopWrites); };
        try
        {
            lazy.Interval = TimeSpan.FromMilliseconds(200);
            await RunningClock(bot);
            await captured.Task.WaitAsync(Wait); // a lazy clock write is in flight and held
            lazy.Interval = TimeSpan.FromHours(1);
            long kills = StoredAfk(role).Info.TodayKillCount;
            var kill = KillRecorded(bot);
            await waiting.Task.WaitAsync(Wait); // the kill reached its stage with the write still in flight
            release.TrySetResult();
            await kill;
            await Query(bot);
            // The kill awaited the lazy write on the loop instead of overtaking it with a synchronous durable write.
            Assert.Equal(0, loopWrites);
            if (Checkpoint) await Barrier(bot);
            Assert.Equal(kills + 1, StoredAfk(role).Info.TodayKillCount);
        }
        finally
        {
            release.TrySetResult();
            accounts.BeforeLazyWriteForTest = null;
            accounts.WriteSyncPlanObserved = null;
            rewards.BeforeAfkKill = settle;
        }
    }

    [ClientDataFact]
    public async Task AFieldKillLeavesTheClockItWroteClean()
    {
        if (Checkpoint) return; // each kill writes its own clock: the contract without field checkpoints
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Query(bot);
        var lazy = Service<Ro3Emu.Server.Game.Persistence.WildAfkPersistence>();
        lazy.Interval = TimeSpan.FromHours(1);
        await RunningClock(bot);
        await LazilyDirtyClock(bot, lazy);
        var rewards = Service<RewardService>();
        var stage = rewards.StageAfkKill!;
        long stagedVersion = -1, appliedVersion = -2;
        bool dirtyAfterApply = true;
        rewards.StageAfkKill = (s, monster, settlement, items, baseExp, jobExp) =>
        {
            stage(s, monster, settlement, items, baseExp, jobExp);
            stagedVersion = lazy.Version(s);
            var applied = settlement.Applied;
            settlement.Applied = () => { applied?.Invoke(); appliedVersion = lazy.Version(s); dirtyAfterApply = lazy.IsDirty(s); };
        };
        try
        {
            // A clock tick between staging and the commit is a newer change that stays dirty; retry until none came between.
            for (int attempt = 0; attempt < 5 && stagedVersion != appliedVersion; attempt++)
            {
                await LazilyDirtyClock(bot, lazy);
                await KillRecorded(bot);
                await Query(bot);
            }
        }
        finally { rewards.StageAfkKill = stage; }
        Assert.Equal(stagedVersion, appliedVersion);
        // The reward's transaction wrote the whole clock: no lazy write of it is pending (one was due 30 s later).
        Assert.False(dirtyAfterApply);
    }

    [ClientDataFact]
    public async Task NoLazyClockWriteStartsWhileAKillWaitsForTheOneInFlight()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Query(bot);
        if (Checkpoint) await Barrier(bot); // a deferred warm-up kill holds lazy clock writes until its checkpoint
        var lazy = Service<Ro3Emu.Server.Game.Persistence.WildAfkPersistence>();
        long role = (long)bot.Self!.Uuid;
        var accounts = Service<AccountStore>();
        var rewards = Service<RewardService>();
        var loop = Service<GameLoop>();
        var settle = rewards.BeforeAfkKill!;
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int loopWrites = 0;
        bool? startedBeforeStage = null;
        accounts.BeforeLazyWriteForTest = async label =>
        {
            if (label == "role/write-blob" && captured.TrySetResult()) await release.Task;
        };
        // The gap the hold covers: the settled write's continuation waits on the loop while ticks run. A tick is run in
        // it here, after the wait and before staging, with a newer change due at once.
        rewards.BeforeAfkKill = async (s, monster) =>
        {
            bool inFlight = lazy.InFlight(s);
            var settling = settle(s, monster);
            if (inFlight) waiting.TrySetResult();
            await settling;
            if (!inFlight) return;
            lazy.Tick(new GameTime(loop.Now, TimeSpan.FromMilliseconds(50)));
            startedBeforeStage = lazy.InFlight(s);
        };
        accounts.WriteSyncPlanObserved = (plan, onLoop) =>
        { if (onLoop && plan is Ro3Emu.Server.Accounts.Persistence.RoleBlobWritePlan { Column: "wild_afk" }) Interlocked.Increment(ref loopWrites); };
        try
        {
            lazy.Interval = TimeSpan.FromMilliseconds(200);
            await RunningClock(bot);
            await captured.Task.WaitAsync(Wait); // a lazy clock write is in flight and held
            lazy.Interval = TimeSpan.Zero;
            await OnLoop(() => { lazy.MarkDirty(Session(bot), urgent: false); return Task.CompletedTask; }); // newer than the capture
            long kills = StoredAfk(role).Info.TodayKillCount;
            var kill = KillRecorded(bot);
            await waiting.Task.WaitAsync(Wait); // the kill waits for that write
            release.TrySetResult();
            await kill;
            await Query(bot);
            Assert.False(startedBeforeStage);
            Assert.Equal(0, loopWrites);
            if (Checkpoint) await Barrier(bot);
            Assert.Equal(kills + 1, StoredAfk(role).Info.TodayKillCount);
        }
        finally
        {
            release.TrySetResult();
            lazy.Interval = TimeSpan.FromSeconds(30);
            accounts.BeforeLazyWriteForTest = null;
            accounts.WriteSyncPlanObserved = null;
            rewards.BeforeAfkKill = settle;
        }
    }

    [ClientDataFact]
    public async Task AFieldKillWhoseRewardIsNotCommittedUndoesItsAfkStage()
    {
        if (Checkpoint) return; // each kill writes its own clock: the contract without field checkpoints
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Query(bot);
        await RunningClock(bot);
        var accounts = Service<AccountStore>();
        int refused = 0;
        accounts.BeforeOwnedCommitForTest = label =>
            label == "economy/monster-kill" && Interlocked.Exchange(ref refused, 1) == 0
                ? throw new Ro3Emu.Server.Accounts.Persistence.DbQueueFullException("Test-only full writer.")
                : Task.CompletedTask;
        try
        {
            long uid = 0;
            Vec3 position = null!;
            await OnLoop(() =>
            {
                var m = Service<World>().Map(Session(bot).WorldScene).Units.OfType<MonsterUnit>().First(m => !m.Dead && m.Template.NpcId == 5000001);
                m.Hp = 1; m.Moving = false; m.NextRoamMs = long.MaxValue;
                uid = m.Uid; position = m.Pos;
                return Task.CompletedTask;
            });
            await bot.SendGameAsync(MsgId.Walk, new WalkReq { Pos = position, BStop = true, SpeedRate = 1 });
            await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
            Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            // The refused reward leaves no staged kill behind: it would hold the lazy clock writes for the session.
            var until = DateTime.UtcNow + Wait;
            while (Volatile.Read(ref refused) == 0 || !await State(bot, s => s.Activities.WildAfk!.KillsStaged == 0))
                if (DateTime.UtcNow > until) throw new TimeoutException("the refused kill's AFK stage was not undone");
        }
        finally { accounts.BeforeOwnedCommitForTest = null; }
    }

    [ClientDataFact]
    public async Task FieldKillsThatOnlyAddCurrencyShareOneBagSyncAfterThePause()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Query(bot);
        var options = Service<Microsoft.Extensions.Options.IOptions<Ro3Emu.Server.ServerOptions>>().Value;
        var rewards = Service<RewardService>();
        var resolve = rewards.ResolveKillForTest;
        options.KillBagSyncMs = 1500;
        rewards.ResolveKillForTest = (_, _) => ([(500, 5)], 10, 0); // Zeny only: no new bag instance
        try
        {
            using var bagSync = bot.Inbox.Expect(e => e.IsGame(CharacterService.ItemsSync));
            var first = bagSync.WaitAsync(Wait);
            await KillRecorded(bot);
            await KillRecorded(bot);
            // #708: the kills' 5009 is held while they keep coming...
            Assert.False(first.IsCompleted);
            var lastKill = DateTime.UtcNow;
            await first;
            // ...and goes out once, after the pause.
            Assert.True(DateTime.UtcNow - lastKill >= TimeSpan.FromMilliseconds(1000), "the bag sync did not wait for the pause");
            Assert.Equal(0, await Service<GameLoop>().InvokeAsync(() => Task.FromResult(Service<KillBagSync>().HeldCount)));
        }
        finally
        {
            rewards.ResolveKillForTest = resolve;
            options.KillBagSyncMs = 2000;
        }
    }

    [ClientDataFact]
    public async Task MonitorCapsIdleChargeAndAutoOffPauseAndSceneExitStopConsumption()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await OnOwnedLoop(bot, "AFK idle fixture", _ =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var s = Session(bot).Activities.WildAfk!;
            s.Info.HighMultiplierTimeSeconds = 3600; s.Info.IsSuspended = false;
            s.AccountedAtMs = now - 60_000; s.LastKillAtMs = now - 60_000; s.RemainderMs = 0;
            return Task.CompletedTask;
        });
        Assert.Equal(3590, await Query(bot)); // exactly the ten-second grace, never a full idle minute
        Assert.True(await State(bot, s => s.Activities.WildAfk!.Info.IsSuspended));
        Assert.Equal("NoKillTimeout", (await Next(bot, WildAfkService.SuspendReason, SuspendReasonRes.Parser)).Reason);
        Assert.Equal(3590, await Query(bot));
        await Auto(bot, false);
        Assert.Equal(3590, await Query(bot));
        await Warp(bot, 10100);
        Assert.Equal(3590, await Query(bot));
        await bot.SendGameAsync(WildAfkService.Pause, new PauseHighMultiplierTimeReq());
        Assert.Equal(0, (await Next(bot, WildAfkService.Pause, PauseHighMultiplierTimeRsp.Parser)).Result);
        await bot.SendGameAsync(WildAfkService.Pause, new PauseHighMultiplierTimeReq());
        Assert.Equal(ErrorCodes.AfkNotActive, (await Next(bot, WildAfkService.Pause, PauseHighMultiplierTimeRsp.Parser)).Result);
    }

    [ClientDataFact]
    public async Task ConsumedHourCompletesDailyRowAndAwardsLivenessExactlyOnce()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await OnOwnedLoop(bot, "AFK final-second fixture", _ =>
        {
            var s = Session(bot).Activities.WildAfk!;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            s.ConsumedTodaySeconds = 3599;
            s.Info.HighMultiplierTimeSeconds = 1; s.Info.IsSuspended = false;
            s.LastKillAtMs = now; s.AccountedAtMs = now - 1500; s.RemainderMs = 0;
            return Task.CompletedTask;
        });
        Assert.Equal(0, await Query(bot));
        await Next(bot, DailyActivityService.ActivitySync, DBDailyActivityInfoIncrement.Parser,
            x => x.ActivityData.TryGetValue(106, out var row) && row.Inc?.TaskCompleteTimes == 1);
        Assert.Equal(40, await State(bot, s => s.Progress!.Currency.GetValueOrDefault(5)));
        Assert.Equal(1, await State(bot, s => s.Tasks!.CompleteTaskNum[500130]));
        Assert.False(await State(bot, s => s.Activities.WildAfk!.Info.IsHighMagnification));
        await bot.SendGameAsync(WildAfkService.Start, new StartHighMultiplierTimeReq());
        Assert.Equal(ErrorCodes.AfkTimeEmpty, (await Next(bot, WildAfkService.Start, StartHighMultiplierTimeRsp.Parser)).Result);
        await Query(bot);
        await OnLoop(() => Service<TaskService>().RefreshAsync(Session(bot)));
        Assert.Equal(40, await State(bot, s => s.Progress!.Currency.GetValueOrDefault(5)));
    }

    [ClientDataFact]
    public async Task BonusTimeMinutesUpdateTheDailyQuestWithoutWritingIt()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        long role = (long)bot.Self!.Uuid;
        byte[] Stored() => Service<RoleStore>().LoadTasks(role)!;
        void Running(long consumedToday, long elapsedMs)
        {
            var s = Session(bot).Activities.WildAfk!;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            s.ConsumedTodaySeconds = consumedToday;
            s.Info.HighMultiplierTimeSeconds = 3000; s.Info.IsSuspended = false;
            s.LastKillAtMs = now; s.AccountedAtMs = now - elapsedMs; s.RemainderMs = 0;
        }
        byte[] stored = Stored();
        await OnOwnedLoop(bot, "AFK minute fixture", _ =>
        {
            Running(120, 0);
            return Service<TaskService>().RefreshAsync(Session(bot));
        });
        long shown = await State(bot, s => s.Tasks!.Infos[500130].CompleteNum[0]);
        Assert.InRange(shown, 120, 121);
        // The count is read from the AFK state at every login: the minute is not written to the quests (#484).
        Assert.Equal(stored, Stored());

        await OnOwnedLoop(bot, "AFK seconds fixture", _ => { Running(shown, 5000); return Task.CompletedTask; });
        await Query(bot);
        Assert.True(await State(bot, s => s.Activities.WildAfk!.ConsumedTodaySeconds) >= shown + 5);
        Assert.Equal(shown, await State(bot, s => s.Tasks!.Infos[500130].CompleteNum[0]));
        await KillRecorded(bot);
        Assert.Equal(shown, await State(bot, s => s.Tasks!.Infos[500130].CompleteNum[0]));

        await OnOwnedLoop(bot, "AFK next minute fixture", _ => { Running(179, 2000); return Task.CompletedTask; });
        await Query(bot);
        await Next(bot, TaskService.TaskInfoSync, DBTaskInfoIncrement.Parser,
            x => x.Infos.TryGetValue(500130, out var q) && q.Inc?.CompleteNum?.All?.Value.Any(n => n >= 180) == true);
        var written = DBTaskInfo.Parser.ParseFrom(Stored());
        Assert.True(written.Infos[500130].CompleteNum[0] < 180);
    }

    // #804, Ro3Emu:BonusTimeKeepsSwitchOff (not original): a switch turned off with time left stays off at 05:00; one off
    // because the time ran out is turned on.
    [ClientDataFact]
    public async Task ASwitchTurnedOffWithTimeLeftStaysOffAcrossTheResetIfTheOperatorAsks()
    {
        Service<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value.BonusTimeKeepsSwitchOff = true;
        await using var bot = await InWorld();
        await Eligible(bot);
        async Task<bool> OnAfterResetAsync(long seconds)
        {
            await OnOwnedLoop(bot, "AFK keep-off fixture", _ =>
            {
                var state = Session(bot).Activities.WildAfk!;
                state.Info.HighMultiplierTimeSeconds = seconds;
                state.Info.IsHighMagnification = false;
                state.DailyEpoch = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(state.DailyEpoch).LocalDateTime.AddDays(-1)).ToUnixTimeSeconds();
                return Task.CompletedTask;
            });
            Assert.Equal(seconds + 3600, await Query(bot));
            return await State(bot, s => s.Activities.WildAfk!.Info.IsHighMagnification);
        }
        Assert.False(await OnAfterResetAsync(1200)); // switched off by the player
        Assert.True(await OnAfterResetAsync(0));     // off because it ran out
    }

    [DailyDataFact]
    public async Task DailyRestoreAddsSixtyMinutesCapsBankAndDoesNotReplayOnRelog()
    {
        long remaining;
        await using (var bot = await InWorld())
        {
            await Eligible(bot);
            await OnOwnedLoop(bot, "AFK daily restore fixture", _ =>
            {
                var state = Session(bot).Activities.WildAfk!;
                state.Info.HighMultiplierTimeSeconds = 1200;
                state.Info.IsHighMagnification = false;
                state.Info.TodayKillCount = 7;
                state.ConsumedTodaySeconds = 2400;
                state.DailyEpoch = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(state.DailyEpoch).LocalDateTime.AddDays(-1)).ToUnixTimeSeconds();
                return Task.CompletedTask;
            });
            Assert.Equal(4800, await Query(bot));
            Assert.Equal(0, await State(bot, s => s.Activities.WildAfk!.Info.TodayKillCount));
            Assert.Equal(0, await State(bot, s => s.Activities.WildAfk!.ConsumedTodaySeconds));
            Assert.True(await State(bot, s => s.Activities.WildAfk!.Info.IsHighMagnification));
            await OnOwnedLoop(bot, "AFK bank cap fixture", _ =>
            {
                var state = Session(bot).Activities.WildAfk!;
                state.DailyEpoch = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(state.DailyEpoch).LocalDateTime.AddDays(-7)).ToUnixTimeSeconds();
                return Task.CompletedTask;
            });
            remaining = await Query(bot);
            Assert.Equal(10800, remaining);
        }
        await using var again = await InWorld(create: false);
        var info = await Next(again, WildAfkService.Sync, DBWildAFKInfoIncrement.Parser);
        Assert.Equal(remaining, info.HighMultiplierTimeSeconds);
        Assert.True(info.IsSuspended);
        Assert.False(await State(again, s => s.Combat.AutoBattle));
        Assert.Equal(remaining, await Query(again));
    }

    [DailyDataFact]
    public async Task FinalSecondBeforeDailyBoundarySettlesBeforeQuestReset()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        var s = Session(bot);
        // Match the daily reconciler's ownership while observing the old-day transition;
        // the next ordinary AFK tick may legitimately restore this same object for the new day.
        await OnLoop(() => Service<Ro3Emu.Server.Game.Ownership.OwnerRegistry>().RunSessionAsync("AFK boundary test",
            [Ro3Emu.Server.Game.Ownership.ReservationKey.Role(s.Role!.Id)], s, async () =>
        {
            long boundary = s.Activities.Daily!.DailyEpoch;
            long old = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(boundary).LocalDateTime.AddDays(-1)).ToUnixTimeSeconds();
            s.Activities.Daily.DailyEpoch = old;
            Service<RoleStore>().SaveDaily(s.Role!.Id, JsonSerializer.SerializeToUtf8Bytes(s.Activities.Daily));
            var afk = s.Activities.WildAfk!;
            afk.DailyEpoch = old;
            afk.ConsumedTodaySeconds = 3599;
            afk.Info.HighMultiplierTimeSeconds = 1;
            afk.Info.IsHighMagnification = true;
            afk.Info.IsSuspended = false;
            afk.RemainderMs = 800;
            afk.AccountedAtMs = boundary * 1000 - 500;
            afk.LastKillAtMs = boundary * 1000 - 1000;
            int loopWrites = 0;
            var accounts = Service<AccountStore>();
            accounts.WriteSyncPlanObserved = (plan, onLoop) =>
            { if (onLoop && plan is Ro3Emu.Server.Accounts.Persistence.RoleBlobWritePlan { Column: "wild_afk" }) loopWrites++; };
            try { await Service<DailyActivityService>().ReconcileAsync(s); }
            finally { accounts.WriteSyncPlanObserved = null; }
            // The old day's last second is not written on its own: the reset's transaction carries it (every online
            // player resets at once, and a durable write each stalled the loop).
            Assert.Equal(0, loopWrites);
            // The final second reached the 3600 s threshold before the old epoch was removed (its 40 liveness is
            // paid below), and the same reset command restored the new day's allowance and persisted it with the
            // daily rows in one transaction (C/D 09), instead of a later separate AFK restore.
            Assert.Equal(boundary, afk.DailyEpoch);
            Assert.Equal(0, afk.ConsumedTodaySeconds);
            Assert.Equal(3600, afk.Info.HighMultiplierTimeSeconds);
            var stored = JsonSerializer.Deserialize<WildAfkService.State>(Service<RoleStore>().LoadWildAfk(s.Role!.Id)!)!;
            Assert.Equal(boundary, stored.DailyEpoch);
            Assert.Equal(3600, stored.Info.HighMultiplierTimeSeconds);
            Assert.Equal(0, afk.RemainderMs); // the 300ms beyond the exhausted old bank cannot debit tomorrow
            Assert.Equal(0, s.Activities.DailyRows!.ActivityData[106].TaskCompleteTimes);
        }));
        var paid = await Next(bot, CharacterService.GetRewardNotify, GetRewardNotify.Parser,
            x => x.Rewards.Any(i => i.ItemEntry == 5 && i.Stack == 40));
        Assert.Single(paid.Rewards, i => i.ItemEntry == 5);
        await Query(bot);
        Assert.InRange(await State(bot, s => s.Activities.WildAfk!.ConsumedTodaySeconds), 0, 10);
        Assert.Equal(0, await State(bot, s => s.Activities.DailyRows!.ActivityData[106].TaskCompleteTimes));
    }

    /// <summary>Puts the role's daily and AFK periods one day back (session and stored rows), AFK paused with a
    /// 1200 s bank and 2400 s used, and the given liveness. Returns (old epoch, current boundary).</summary>
    private async Task<(long Old, long Boundary)> YesterdayPeriod(BotClient bot, long liveness, Action? sameReservation = null)
    {
        // Under the role's reservation like any game operation: an in-flight award from Eligible's quest
        // completion must not stage a copy of the old progress and overwrite this fixture's values after it.
        var session = Session(bot);
        return await Service<GameLoop>().InvokeAsync(() => Service<Ro3Emu.Server.Game.Ownership.OwnerRegistry>().RunAsync(
            "afk test period", [Ro3Emu.Server.Game.Ownership.ReservationKey.Role(session.Role!.Id)], () =>
            Task.FromResult(SetYesterdayPeriod(session, liveness))));
    }

    private (long Old, long Boundary) SetYesterdayPeriod(GameSession s, long liveness)
    {
        long boundary = s.Activities.Daily!.DailyEpoch;
        long old = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(boundary).LocalDateTime.AddDays(-1)).ToUnixTimeSeconds();
        s.Activities.Daily.DailyEpoch = old;
        var afk = s.Activities.WildAfk!;
        afk.DailyEpoch = old;
        afk.Info.HighMultiplierTimeSeconds = 1200;
        afk.Info.IsHighMagnification = false;
        afk.ConsumedTodaySeconds = 2400;
        s.Progress!.Currency[5] = liveness;
        Service<RoleStore>().SaveDaily(s.Role!.Id, JsonSerializer.SerializeToUtf8Bytes(s.Activities.Daily));
        Service<RoleStore>().SaveWildAfk(s.Role.Id, JsonSerializer.SerializeToUtf8Bytes(afk));
        Service<RoleStore>().SaveProgress(s.Role.Id, s.Progress);
        return (old, boundary);
    }

    private Task<T> Stored<T>(BotClient bot, Func<long, RoleStore, T> read) =>
        State(bot, s => read(s.Role!.Id, Service<RoleStore>()));

    [DailyDataFact]
    public async Task FailedDailyResetCommitKeepsTheWholeOldPeriodAndRetriesAsOneTransaction()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        var s = Session(bot);
        long boundary = 0;
        await OnLoop(() => Service<Ro3Emu.Server.Game.Ownership.OwnerRegistry>().RunSessionAsync("daily reset fault test",
            [Ro3Emu.Server.Game.Ownership.ReservationKey.Role(s.Role!.Id)], s, async () =>
        {
            // Keep setup, fault admission and retry under one owner so periodic resets cannot win the gaps.
            var period = SetYesterdayPeriod(s, liveness: 25);
            long old = period.Old;
            boundary = period.Boundary;
            FixtureSql.Execute(Service<AccountStore>(),
                "CREATE TRIGGER fail_daily_reset BEFORE UPDATE OF daily ON role BEGIN SELECT RAISE(ABORT, 'daily reset fixture'); END");
            await Assert.ThrowsAnyAsync<Exception>(() => Service<DailyActivityService>().ReconcileAsync(s));
            // Nothing of the new period is visible: not the daily epoch, not the AFK allowance, not the currency.
            Assert.Equal(old, s.Activities.Daily!.DailyEpoch);
            Assert.Equal(old, s.Activities.WildAfk!.DailyEpoch);
            Assert.Equal(1200, s.Activities.WildAfk.Info.HighMultiplierTimeSeconds);
            Assert.Equal(2400, s.Activities.WildAfk.ConsumedTodaySeconds);
            Assert.Equal(25, s.Progress!.Currency.GetValueOrDefault(5));
            Assert.Equal(old, JsonSerializer.Deserialize<WildAfkService.State>(Service<RoleStore>().LoadWildAfk(s.Role!.Id)!)!.DailyEpoch);
            Assert.Equal(old, JsonSerializer.Deserialize<DailyActivityService.DailyState>(Service<RoleStore>().LoadDaily(s.Role.Id)!)!.DailyEpoch);
            FixtureSql.Execute(Service<AccountStore>(), "DROP TRIGGER fail_daily_reset");
            await Service<DailyActivityService>().ReconcileAsync(s);
        }));
        Assert.Equal(boundary, await State(bot, x => x.Activities.Daily!.DailyEpoch));
        Assert.Equal(boundary, await State(bot, x => x.Activities.WildAfk!.DailyEpoch));
        Assert.Equal(4800, await State(bot, x => x.Activities.WildAfk!.Info.HighMultiplierTimeSeconds));
        Assert.Equal(0, await State(bot, x => x.Progress!.Currency.GetValueOrDefault(5)));
        var afkRow = await Stored(bot, (id, r) => JsonSerializer.Deserialize<WildAfkService.State>(r.LoadWildAfk(id)!)!);
        Assert.Equal(boundary, afkRow.DailyEpoch);
        Assert.Equal(4800, afkRow.Info.HighMultiplierTimeSeconds);
        Assert.Equal(0, afkRow.ConsumedTodaySeconds);
        Assert.Equal(4800, await Query(bot)); // no second restore after the committed one
    }

    [DailyDataFact]
    public async Task DailyTickAfkTickAndClaimAtTheBoundaryResetThePeriodExactlyOnce()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        var (_, boundary) = await YesterdayPeriod(bot, liveness: 1000);
        var s = Session(bot);
        var accounts = Service<AccountStore>();
        int resets = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.BeforeOwnedCommitForTest = label =>
        {
            if (label != "economy/cd13e/daily-reset") return Task.CompletedTask;
            if (Interlocked.Increment(ref resets) != 1) return Task.CompletedTask;
            entered.TrySetResult();
            return release.Task;
        };
        try
        {
            // The daily ticker's reset holds its commit; the AFK timer query, a stage claim and a second daily
            // reconcile arrive while it is held and must all observe the new period, not reset it again.
            var first = OnLoop(() => Service<DailyActivityService>().ReconcileAsync(s));
            await entered.Task.WaitAsync(Wait);
            await bot.SendGameAsync(WildAfkService.Info, new WildAFKInfoReq());
            await bot.SendGameAsync(DailyActivityService.StageGain, new StageRewardGainReq { StageId = 7001 });
            var second = OnLoop(() => Service<DailyActivityService>().ReconcileAsync(s));
            Assert.False(first.IsCompleted);
            release.TrySetResult();
            await first;
            await second;
            Assert.Equal(4800, (await Next(bot, WildAfkService.Info, WildAFKInfoRsp.Parser)).CurAfkTime);
            var claim = await Next(bot, DailyActivityService.StageGain, StageRewardGainResp.Parser);
            Assert.NotEqual(0, claim.Result); // yesterday's 1000 liveness was reset before the claim was decided
            Assert.Equal(1, Volatile.Read(ref resets));
            Assert.Equal(boundary, await State(bot, x => x.Activities.Daily!.DailyEpoch));
            Assert.Equal(0, await State(bot, x => x.Progress!.Currency.GetValueOrDefault(5)));
            Assert.Equal(4800, await Query(bot));
        }
        finally { release.TrySetResult(); accounts.BeforeOwnedCommitForTest = null; }
    }

    [ClientDataFact]
    public async Task NoLazyClockWriteStartsWhileADailyResetIsUncommitted()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        var s = Session(bot);
        long role = (long)bot.Self!.Uuid;
        var lazy = Service<Ro3Emu.Server.Game.Persistence.WildAfkPersistence>();
        var accounts = Service<AccountStore>();
        var loop = Service<GameLoop>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Installed before the period moves back: whichever reconcile resets it first (a periodic one may) is held.
        accounts.BeforeOwnedCommitForTest = label =>
        {
            if (label != "economy/cd13e/daily-reset") return Task.CompletedTask;
            entered.TrySetResult();
            return release.Task;
        };
        try
        {
            var (old, boundary) = await YesterdayPeriod(bot, liveness: 0);
            var reset = OnLoop(() => Service<DailyActivityService>().ReconcileAsync(s));
            await entered.Task.WaitAsync(Wait);
            // A due, dirty clock while the reset's commit is held: the ticker must not capture and write it now.
            lazy.Interval = TimeSpan.Zero;
            bool started = await loop.InvokeAsync(() =>
            {
                lazy.MarkDirty(s, urgent: true);
                lazy.Tick(new GameTime(loop.Now, TimeSpan.FromMilliseconds(50)));
                return Task.FromResult(lazy.InFlight(s));
            });
            Assert.False(started);
            Assert.Equal(old, StoredAfk(role).DailyEpoch);
            Assert.Equal(old, await State(bot, x => x.Activities.WildAfk!.DailyEpoch)); // the new day only after the commit
            release.TrySetResult();
            await reset;
            Assert.Equal(boundary, StoredAfk(role).DailyEpoch);
            Assert.Equal(boundary, await State(bot, x => x.Activities.WildAfk!.DailyEpoch));
        }
        finally
        {
            release.TrySetResult();
            accounts.BeforeOwnedCommitForTest = null;
            lazy.Interval = TimeSpan.FromSeconds(30);
        }
    }

    [ClientDataFact]
    public async Task TheAfkClockResettingThePeriodWritesNothingOnTheLoopAndKeepsAnActiveClockRunning()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Query(bot);
        if (Checkpoint) await Barrier(bot); // a deferred warm-up kill holds lazy clock writes until its checkpoint
        var accounts = Service<AccountStore>();
        var loopWrites = new List<string>();
        long boundary = 0;
        bool running = false;
        List<long>? liveWhileCommitting = null;
        List<long> accepted = [];
        // The AFK clock's own reconcile crosses 05:00 (it runs the daily reset first), under one reservation so no ticker
        // resets the period in between, and observed only after the fixture's own writes.
        await OnOwnedLoop(bot, "AFK reconcile across the boundary", async s =>
        {
            (_, boundary) = SetYesterdayPeriod(s, liveness: 0);
            var afk = s.Activities.WildAfk!;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            afk.Info.IsHighMagnification = true;
            afk.Info.IsSuspended = false;
            afk.AccountedAtMs = now;
            afk.LastKillAtMs = now;
            accounts.WriteSyncPlanObserved = (plan, onLoop) =>
            {
                if (onLoop && plan is Ro3Emu.Server.Accounts.Persistence.RoleBlobWritePlan { Column: "wild_afk" or "achievement_runtime" or "tasks" or "task_runtime" } blob)
                    lock (loopWrites) loopWrites.Add(blob.Column);
            };
            // Commit before state: while the new day's quest book commits, the session still has the old one.
            accounts.BeforeOwnedCommitForTest = label =>
            {
                if (label == "task/book") liveWhileCommitting = [.. s.Tasks!.Infos.Values
                    .Where(info => info.Status == TaskState.Running).Select(info => info.TaskId)];
                return Task.CompletedTask;
            };
            try { await Service<WildAfkService>().ReconcileAsync(s); }
            finally { accounts.WriteSyncPlanObserved = null; accounts.BeforeOwnedCommitForTest = null; }
            running = s.Activities.WildAfk!.Info is { IsHighMagnification: true, IsSuspended: false };
            accepted = [.. Service<DailyActivityService>().TrackingTasks(s)
                .Where(id => s.Tasks!.Infos.TryGetValue(id, out var info) && info.Status == TaskState.Running)];
        });
        Assert.Empty(loopWrites);
        Assert.True(running); // still farming: the new day's clock runs
        // The new day's tracking quests were accepted, in the session and in what is stored.
        Assert.NotEmpty(accepted);
        Assert.NotNull(liveWhileCommitting); // the quest book was committed on its own
        Assert.NotEmpty(accepted.Except(liveWhileCommitting)); // and the new day's quests were not the session's before it
        var storedTasks = DBTaskInfo.Parser.ParseFrom(Service<RoleStore>().LoadTasks((long)bot.Self!.Uuid));
        Assert.All(accepted, id => Assert.Equal(TaskState.Running, storedTasks.Infos[id].Status));
        var stored = StoredAfk((long)bot.Self!.Uuid);
        Assert.Equal(boundary, stored.DailyEpoch);
        Assert.True(stored.Info.IsHighMagnification);
        Assert.False(stored.Info.IsSuspended);
    }

    [DailyDataFact]
    public async Task DailyQuestResetCannotReplayYesterdayBeforeAfkTickerRestores()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await OnOwnedLoop(bot, "AFK daily quest reset fixture", async s =>
        {
            long old = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(s.Activities.Daily!.DailyEpoch).LocalDateTime.AddDays(-1)).ToUnixTimeSeconds();
            s.Activities.Daily.DailyEpoch = old;
            s.Activities.WildAfk!.DailyEpoch = old;
            s.Activities.WildAfk.ConsumedTodaySeconds = 3600;
            s.Progress!.Currency[5] = 40;
            s.Activities.DailyRows!.ActivityData[106].TaskCompleteTimes = 1;
            s.Activities.Daily.Rows = s.Activities.DailyRows.ToByteArray();
            s.Tasks!.CompleteTaskNum[500130] = 1;
            Service<RoleStore>().SaveDaily(s.Role!.Id, JsonSerializer.SerializeToUtf8Bytes(s.Activities.Daily));
            Service<RoleStore>().SaveTasks(s.Role.Id, s.Tasks.ToByteArray());
            Service<RoleStore>().SaveProgress(s.Role.Id, s.Progress);
            // Daily's ticker is registered first; exercise that exact ordering before the AFK owner's tick.
            await Service<DailyActivityService>().ReconcileAsync(s);
            await Service<TaskService>().RefreshAsync(s);
            Assert.Equal(0, s.Activities.DailyRows!.ActivityData[106].TaskCompleteTimes);
            Assert.Equal(0, s.Progress.Currency.GetValueOrDefault(5));
            Assert.Equal(0, s.Tasks!.Infos[500130].CompleteNum[0]);
        });
        Assert.Equal(7200, await Query(bot));
        Assert.Equal(0, await State(bot, s => s.Progress!.Currency.GetValueOrDefault(5)));
    }

    [DailyDataFact]
    public async Task PendingOldDayAwardSurvivesLogoutAndSettlesOnLoginExactlyOnce()
    {
        long role, old = 0;
        await using (var bot = await InWorld())
        {
            await Eligible(bot);
            role = (long)bot.Self!.Uuid;
            await OnOwnedLoop(bot, "AFK pending old-day fixture", s =>
            {
                long epoch = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(s.Activities.Daily!.DailyEpoch).LocalDateTime.AddDays(-1)).ToUnixTimeSeconds();
                old = epoch;
                s.Activities.Daily.DailyEpoch = epoch;
                s.Activities.WildAfk!.DailyEpoch = epoch;
                s.Activities.WildAfk.ConsumedTodaySeconds = 3600;
                s.Activities.WildAfk.Info.HighMultiplierTimeSeconds = 0;
                s.Activities.WildAfk.Info.IsHighMagnification = false;
                Service<RoleStore>().SaveDaily(role, JsonSerializer.SerializeToUtf8Bytes(s.Activities.Daily));
                Service<RoleStore>().SaveWildAfk(role, JsonSerializer.SerializeToUtf8Bytes(s.Activities.WildAfk));
                FixtureSql.Execute(Service<AccountStore>(),
                    "CREATE TRIGGER fail_afk_award BEFORE UPDATE OF currency ON role BEGIN SELECT RAISE(ABORT, 'afk award fixture'); END");
                return Task.CompletedTask;
            });
            await bot.SendGameAsync(MsgId.Logout, new LogoutReq());
            await Next(bot, MsgId.Logout, LogoutResp.Parser);
            var saved = JsonSerializer.Deserialize<WildAfkService.State>(Service<RoleStore>().LoadWildAfk(role)!)!;
            Assert.Equal(old, saved.DailyEpoch);
            Assert.Equal(3600, saved.ConsumedTodaySeconds);
            var dailySaved = JsonSerializer.Deserialize<DailyActivityService.DailyState>(Service<RoleStore>().LoadDaily(role)!)!;
            Assert.Equal(old, dailySaved.DailyEpoch);
            FixtureSql.Execute(Service<AccountStore>(), "DROP TRIGGER fail_afk_award");
        }
        await using (var again = await InWorld(create: false))
        {
            await Next(again, CharacterService.GetRewardNotify, GetRewardNotify.Parser,
                x => x.Rewards.Any(i => i.ItemEntry == 5 && i.Stack == 40));
            Assert.Equal(3600, await Query(again));
            Assert.Equal(0, await State(again, s => s.Activities.WildAfk!.ConsumedTodaySeconds));
            Assert.Equal(0, await State(again, s => s.Activities.DailyRows!.ActivityData[106].TaskCompleteTimes));
            Assert.Equal(0, await State(again, s => s.Progress!.Currency.GetValueOrDefault(5)));
            await again.SendGameAsync(MsgId.Logout, new LogoutReq());
            await Next(again, MsgId.Logout, LogoutResp.Parser);
        }
        await using var third = await InWorld(create: false);
        Assert.Equal(3600, await Query(third));
        Assert.Equal(0, await State(third, s => s.Progress!.Currency.GetValueOrDefault(5)));

    }

    /// <summary>On weekly data row 106 keeps the week's earlier days: a held award later in the week is kept as well.</summary>
    [ClientDataFact]
    public async Task FailedDailyAwardRetriesWhileIdleAndBeforePeriodReset()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        int earlier = ClientData.WeeklyData ? 2 : 0;
        await OnOwnedLoop(bot, "AFK failed award fixture", s =>
        {
            s.Activities.DailyRows!.ActivityData[106].TaskCompleteTimes = earlier; // the week's earlier days
            s.Activities.Daily!.Rows = s.Activities.DailyRows.ToByteArray();
            Service<RoleStore>().SaveDaily(s.Role!.Id, JsonSerializer.SerializeToUtf8Bytes(s.Activities.Daily));
            s.Activities.WildAfk!.ConsumedTodaySeconds = 3600;
            s.Activities.WildAfk.Info.HighMultiplierTimeSeconds = 0;
            s.Activities.WildAfk.Info.IsHighMagnification = false;
            FixtureSql.Execute(Service<AccountStore>(),
                "CREATE TRIGGER fail_afk_award BEFORE UPDATE OF currency ON role BEGIN SELECT RAISE(ABORT, 'afk award fixture'); END");
            return Task.CompletedTask;
        });
        Assert.Equal(0, await Query(bot));
        Assert.Equal(0, await State(bot, s => s.Tasks!.CompleteTaskNum.GetValueOrDefault(500130)));
        await OnOwnedLoop(bot, "AFK failed award reset fixture", async s =>
        {
            long old = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(s.Activities.Daily!.DailyEpoch).LocalDateTime.AddDays(-1)).ToUnixTimeSeconds();
            s.Activities.Daily.DailyEpoch = old;
            s.Activities.WildAfk!.DailyEpoch = old;
            Service<RoleStore>().SaveDaily(s.Role!.Id, JsonSerializer.SerializeToUtf8Bytes(s.Activities.Daily));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Service<DailyActivityService>().ReconcileAsync(s));
            Assert.Equal(old, s.Activities.Daily.DailyEpoch); // reset is held, so the earned old-day award remains retryable
            FixtureSql.Execute(Service<AccountStore>(), "DROP TRIGGER fail_afk_award");
        });
        Assert.Equal(3600, await Query(bot)); // recovery settles once, then restores the new day
        await Next(bot, CharacterService.GetRewardNotify, GetRewardNotify.Parser, x => x.Rewards.Any(i => i.ItemEntry == 5 && i.Stack == 40));
        Assert.Equal(ClientData.WeeklyData ? earlier + 1 : 0, await State(bot, s => s.Activities.DailyRows!.ActivityData[106].TaskCompleteTimes));
        Assert.Equal(0, await State(bot, s => s.Activities.WildAfk!.ConsumedTodaySeconds));
    }

    [ClientDataFact]
    public async Task SettingsCanClearFalseAndPowerSavingDoesNotPauseServerState()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        foreach (bool disabled in new[] { true, false })
        {
            // Lua encodes the changed scalar even when false. A generated proto3 object drops zero-valued fields.
            byte flag = disabled ? (byte)1 : (byte)0;
            await bot.SendGameBytesAsync(MsgId.SaveSetting, [0x0a, 1, 5, 0x12, 6, 0x2a, 4, 8, flag, 16, flag]);
            Assert.Equal(0, (await Next(bot, MsgId.SaveSetting, SaveSettingResp.Parser)).Result);
            var stored = DBSettingInfo.Parser.ParseFrom(Service<RoleStore>().LoadSettings((long)bot.Self!.Uuid)!);
            Assert.Equal(disabled, stored.WildAFKInfo.DisAbleConsumeAFKTime);
            Assert.Equal(disabled, stored.WildAFKInfo.AutoBack);
        }
        await bot.SendGameBytesAsync(MsgId.SaveSetting, [0x0a, 1, 5, 0x12, 4, 0x2a, 2, 16, 1]); // autoBack=true only
        await Next(bot, MsgId.SaveSetting, SaveSettingResp.Parser);
        await bot.SendGameBytesAsync(MsgId.SaveSetting, [0x0a, 1, 5, 0x12, 4, 0x2a, 2, 8, 0]); // disable=false only
        await Next(bot, MsgId.SaveSetting, SaveSettingResp.Parser);
        var merged = DBSettingInfo.Parser.ParseFrom(Service<RoleStore>().LoadSettings((long)bot.Self!.Uuid)!);
        Assert.True(merged.WildAFKInfo.AutoBack);
        Assert.False(merged.WildAFKInfo.DisAbleConsumeAFKTime);
        await Warp(bot, 10111);
        await bot.SendGameAsync(WildAfkService.Start, new StartHighMultiplierTimeReq());
        Assert.Equal(0, (await Next(bot, WildAfkService.Start, StartHighMultiplierTimeRsp.Parser)).Result);
        await bot.SendGameAsync(WildAfkService.SaveCharge, new WildAfkSaveChargeReq { IsSaveCharge = true });
        await Query(bot);
        Assert.True(await State(bot, s => s.Activities.WildAfk!.PowerSaving));
        Assert.True(await State(bot, s => s.Activities.WildAfk!.Info.IsHighMagnification));
    }

    [ClientDataFact]
    public async Task QueuedReconcileAfterLogoutDoesNotReadOrRestoreOldRoleState()
    {
        await using var bot = await InWorld();
        var session = Session(bot);
        var state = session.Activities.WildAfk!;
        var afk = Service<WildAfkService>();
        await state.Gate.WaitAsync();
        Task leaving, queued;
        try
        {
            leaving = OnLoop(() => afk.LeaveAsync(session));
            queued = OnLoop(() => afk.ReconcileAsync(session)); // waits behind LeaveAsync on the old role's gate
            await OnLoop(() => Task.CompletedTask);
        }
        finally { state.Gate.Release(); }
        await Task.WhenAll(leaving, queued);
        Assert.Null(session.Activities.WildAfk);
        Assert.False(session.Combat.AutoBattle);
        Assert.NotNull(Service<RoleStore>().LoadWildAfk(session.Role!.Id));
    }

    [ClientDataFact]
    public async Task KillWaitingOnOldAfkGateCannotRewardNextRole()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        var session = Session(bot);
        var oldRole = session.Role!;
        var oldProgress = session.Progress!;
        var oldAfk = session.Activities.WildAfk!;
        var afk = Service<WildAfkService>();
        var rewards = Service<RewardService>();
        var combat = Service<CombatService>();
        var originalEligibility = rewards.QualifiesForBonus!;
        var eligibilityReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rewardSettled = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var trailingCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rewardWrap = combat.BeforeKilled.WrapForTest(
            h => h.Target is RewardService,
            original => async (owner, monster) =>
            {
                try { await original(owner, monster); rewardSettled.TrySetResult(null); }
                catch (Exception error) { rewardSettled.TrySetResult(error); throw; }
            });
        Func<GameSession, MonsterUnit, Task> afterKill = (_, _) => { trailingCalled.TrySetResult(); return Task.CompletedTask; };
        rewards.QualifiesForBonus = (owner, monster) =>
        {
            var decision = originalEligibility(owner, monster); // queues behind the held old-state gate
            eligibilityReached.TrySetResult();
            return decision;
        };
        using var afterKillSub = combat.Killed.Subscribe(afterKill);

        var killCaptured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enterOldGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldGateWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        afk.BeforeKillGateForTest = () => { killCaptured.TrySetResult(); return enterOldGate.Task; };
        afk.KillGateWaitingForTest = () => oldGateWaiting.TrySetResult();
        await oldAfk.Gate.WaitAsync();
        bool initialGateHeld = true, blockerAcquired = false, blockerReleased = false;
        try
        {
            var leaving = OnLoop(() => afk.LeaveAsync(session)); // first waiter; clears the old AFK state
            await OnLoop(() => Task.CompletedTask);
            long uid = 0;
            MonsterUnit target = null!;
            Vec3 position = null!;
            await OnLoop(() =>
            {
                var monster = Service<World>().Map(session.WorldScene).Units.OfType<MonsterUnit>()
                    .First(m => !m.Dead && m.Template.NpcId == 5000001);
                monster.Hp = 1; monster.Moving = false; monster.NextRoamMs = long.MaxValue;
                uid = monster.Uid; position = monster.Pos;
                target = monster;
                return Task.CompletedTask;
            });
            await bot.SendGameAsync(MsgId.Walk, new WalkReq { Pos = position, BStop = true, SpeedRate = 1 });
            await bot.SendGameAsync(CombatService.UseSkill, new CastSkillReq { SkillId = 1000001, TargetId = uid });
            Assert.Equal(0, (await Next(bot, CombatService.UseSkill, CastSkillRsp.Parser)).Result);
            // E04 waits for eligibility before admitting the durable kill: no lethal packet can precede this gate.
            await eligibilityReached.Task.WaitAsync(Wait);
            await killCaptured.Task.WaitAsync(Wait);
            string source = target.RewardSource!.Key;
            void AssertNoLethalPresentation()
            {
                Assert.DoesNotContain(bot.Inbox.Snapshot(), p => p.IsGame(CombatService.SkillHit)
                    && SkillHitInfo.Parser.ParseFrom(p.Body).Dsts.Any(d => d.DstID == uid && d.IsDead));
                Assert.DoesNotContain(bot.Inbox.Snapshot(), p => p.IsGame(CombatService.EntityBaseChange)
                    && EntityBase.Parser.ParseFrom(p.Body) is { State: EntityState.Dead } dead && dead.Uuid == (ulong)uid);
            }
            AssertNoLethalPresentation();
            Assert.False(await Service<CharacterService>().RewardSourceCommittedAsync(source));

            oldAfk.Gate.Release(); initialGateHeld = false;
            await leaving.WaitAsync(Wait);
            Assert.Null(session.Activities.WildAfk);
            // Scope admission may release/retry a semaphore on an owner conflict. Explicit phases
            // avoid relying on FIFO across that release while retaining the real stale-gate wait.
            await oldAfk.Gate.WaitAsync(); blockerAcquired = true;
            enterOldGate.TrySetResult();
            await oldGateWaiting.Task.WaitAsync(Wait);
            Assert.False(rewardSettled.Task.IsCompleted);
            await bot.SwitchRoleAsync();
            long bob = (await bot.CreateRoleAsync("Bob")).RoleBaseInfo.Id;
            await bot.EnterWorldAsync(bob);
            Assert.NotEqual(oldRole.Id, session.Role!.Id);
            Assert.NotSame(oldProgress, session.Progress);
            Assert.NotSame(oldAfk, session.Activities.WildAfk);
            long baseExp = session.Progress!.Exp, jobExp = session.Progress.JobExp;
            var currency = session.Progress.Currency.OrderBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value)).ToArray();
            var items = session.Items.Select(i => (i.Entry, i.Stack)).Order().ToArray();

            oldAfk.Gate.Release(); blockerReleased = true;
            // A detached recipient is rejected before admission, while the original negative role-switch oracle remains.
            Assert.IsType<OperationCanceledException>(await rewardSettled.Task.WaitAsync(Wait));
            // The child reward permit completes before the parent combat catch restores the staged HP.
            using (var restored = new CancellationTokenSource(Wait))
                while (!await Service<GameLoop>().InvokeAsync(() => Task.FromResult(target.Hp > 0)))
                    await Task.Delay(10, restored.Token);
            await OnLoop(() => Task.CompletedTask); // let CombatService finish the remaining kill-handler dispatch
            Assert.False(await Service<CharacterService>().RewardSourceCommittedAsync(source));
            Assert.False(target.Dead);
            Assert.False(target.DeathDurable);
            Assert.True(target.Hp > 0);
            AssertNoLethalPresentation();
            Assert.False(trailingCalled.Task.IsCompleted); // Bob must not receive old kill quest progress
            Assert.Equal(baseExp, session.Progress.Exp);
            Assert.Equal(jobExp, session.Progress.JobExp);
            Assert.Equal(currency, session.Progress.Currency.OrderBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value)).ToArray());
            Assert.Equal(items, session.Items.Select(i => (i.Entry, i.Stack)).Order().ToArray());
        }
        finally
        {
            afk.BeforeKillGateForTest = null;
            afk.KillGateWaitingForTest = null;
            enterOldGate.TrySetResult();
            if (initialGateHeld) oldAfk.Gate.Release();
            if (blockerAcquired && !blockerReleased) oldAfk.Gate.Release();
            rewards.QualifiesForBonus = originalEligibility;
        }
    }

    [ClientDataFact]
    public async Task KillGrantsQueuedOnStateLockAbortAfterWireRoleSwitch()
    {
        await using var bot = await InWorld();
        // EntitySelf precedes SceneLoaded's remaining handlers; drain StallsService's market lock first.
        await Query(bot);
        var session = Session(bot);
        var oldRole = session.Role!;
        var oldAfk = session.Activities.WildAfk!;
        var oldProgress = session.Progress!;
        var oldExp = oldProgress.Exp;
        var oldJobExp = oldProgress.JobExp;
        var oldCurrency = oldProgress.Currency.GetValueOrDefault(5);
        bool SameRole() => ReferenceEquals(session.Role, oldRole) && ReferenceEquals(session.Activities.WildAfk, oldAfk)
            && session.Progress != null;

        await session.StateLock.WaitAsync();
        bool lockHeld = true;
        Task? grant = null;
        Task<string>? exp = null;
        try
        {
            // Both methods pass their entry check, then queue behind StateLock before role ownership changes.
            grant = Service<GameLoop>().InvokeAsync(() => Service<CharacterService>().GrantAsync(session, [(5, 40)], SameRole));
            exp = Service<GameLoop>().InvokeAsync(() => Service<CharacterService>().AddExpAsync(session, 100, 100, SameRole));
            await OnLoop(() => Task.CompletedTask);
            Assert.False(grant.IsCompleted);
            Assert.False(exp.IsCompleted);
            await bot.SwitchRoleAsync();
            Assert.Null(session.Activities.WildAfk);

            session.StateLock.Release(); lockHeld = false;
            await Task.WhenAll(grant, exp).WaitAsync(Wait);
            long bob = (await bot.CreateRoleAsync("Bob")).RoleBaseInfo.Id;
            await bot.EnterWorldAsync(bob);
            Assert.NotEqual(oldRole.Id, session.Role!.Id);
            Assert.Equal(oldExp, oldProgress.Exp);
            Assert.Equal(oldJobExp, oldProgress.JobExp);
            Assert.Equal(oldCurrency, oldProgress.Currency.GetValueOrDefault(5));
            Assert.Equal(0, session.Progress!.Exp);
            Assert.Equal(0, session.Progress.JobExp);
            Assert.Equal(0, session.Progress.Currency.GetValueOrDefault(5));
        }
        finally
        {
            if (lockHeld) session.StateLock.Release();
            if (grant != null) await grant.WaitAsync(Wait);
            if (exp != null) await exp.WaitAsync(Wait);
        }
    }
}
