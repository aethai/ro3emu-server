using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>5010/5018 and 335xx over real free-port gates, with persisted inventory/profession/To-Do verification.</summary>
public sealed class LifeJobTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _clock = TestServer.CreateFakeClock();
    private TestServer _server = null!;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(12);

    public async Task InitializeAsync() => _server = await TestServer.StartClientAsync(clock: _clock);
    public Task DisposeAsync() => _server.DisposeAsync().AsTask();
    private Task<BotClient> InWorld(string name, bool create = true) => _server.InWorldAsync(name, create);

    /// <summary>RestrictConfig 1004's ordinary vigor cap (1000; 7000 in the Genesis client's weekly data).</summary>
    private long OrdinaryVigor => RestrictConfig.Get(_server.Service<GameData>(), LifeJobService.VigorId)!.Value.MaxRestrictNum;

    /// <summary>The most vigor before title skills: VitalityExtraLimit, never below the ordinary cap (LifeJobService.VigorCap).</summary>
    private long VigorCap => Math.Max(PublicParams.Of(_server.Service<GameData>()).VitalityExtraLimit ?? 5000, OrdinaryVigor);
    private static Task<T> Next<T>(BotClient b, uint id, MessageParser<T> parser, Func<T, bool>? match = null) where T : IMessage<T> =>
        TestServer.NextAsync(b, id, parser, match, Wait);
    private Task Gm(string account, string line) => _server.GmAsync(account, line);
    private Task<T> OnLoop<T>(string account, Func<GameSession, T> fn) => _server.OnLoopAsync(() =>
        Task.FromResult(fn(_server.Session(account))));
    private static async Task<int> Switch(BotClient b, int job, int slot)
    {
        await b.SendGameAsync(LifeJobService.SwitchLife, new SwitchLifeJobReq { NewLifejobId = (LifeJobType)job, OpJobType = slot });
        return (await Next(b, LifeJobService.SwitchLife, SwitchLifeJobResp.Parser)).Result;
    }
    /// <summary>Every learn consumes the workshop certificate (LifeJobConfig._iChangeConsume 1291000 x1).</summary>
    private async Task<int> Learn(BotClient b, string account, int job, int slot)
    {
        await Gm(account, "!item 1291000 1");
        return await Switch(b, job, slot);
    }
    private async Task Cooker(BotClient b, string account, int batches = 1)
    {
        await Gm(account, "!lvl 34"); Assert.Equal(0, await Learn(b, account, 2, 2));
        await Gm(account, "!item 2 10000");
        await b.SendGameAsync(LifeJobService.StudyRecipe, new StudyRecipeReq { FormulaID = 20001 });
        Assert.Equal(0, (await Next(b, LifeJobService.StudyRecipe, StudyRecipeResp.Parser)).Result);
        foreach (int id in new[] { 1293022, 1293050, 1294010 }) await Gm(account, $"!item {id} {batches * 8}");
    }
    private async Task<StartForgeResp> Craft(BotClient b, int count)
    {
        await b.SendGameAsync(LifeJobService.ForgeTime, new GetForgeCostTimeReq { ForgeID = 20001 });
        var time = await Next(b, LifeJobService.ForgeTime, GetForgeCostTimeResp.Parser);
        Assert.Equal(0, time.Result); Assert.True(time.CostTime > 0);
        await _server.AdvanceAsync(TimeSpan.FromMilliseconds(time.CostTime + 100));
        await b.SendGameAsync(LifeJobService.StartForge, new StartForgeReq { ItemUniqueId = 20001, ItemNum = count });
        return await Next(b, LifeJobService.StartForge, StartForgeResp.Parser);
    }

    [ClientDataFact]
    public async Task LifeRequestsAtRoleScreenCannotMutatePreviousCharacter()
    {
        await using var b = _server.NewBot();
        await b.LoginAsync("alice", "pw"); await b.EnterGateAsync();
        await StageGate.AssertUnansweredAsync(b, LifeJobService.SwitchLife, new SwitchLifeJobReq { NewLifejobId = (LifeJobType)1, OpJobType = 1 });
        await StageGate.AssertUnansweredAsync(b, LifeJobService.HealthAll, new GetHealthCostAllReq(), LifeJobService.HealthNotify);
        long id = (await b.CreateRoleAsync("Alice")).RoleBaseInfo.Id;
        await b.EnterWorldAsync(id);
        Assert.NotEqual(0, await Switch(b, 1, 1)); // no certificate
        Assert.Equal(0, await Learn(b, "alice", 1, 1));
        await Gm("alice", "!lvl 34");
        await Gm("alice", "!item 1291002 1");
        await Gm("alice", "!item 1001801 1");
        var consumables = await OnLoop("alice", s => s.Items.Where(i => i.Entry is 1291002 or 1001801).Select(i => i.Guid).ToArray());
        var roles = _server.Service<RoleStore>();
        byte[] before = roles.LoadLifeJob(id)!;
        await b.SwitchRoleAsync();
        await StageGate.AssertUnansweredAsync(b, LifeJobService.SwitchLife, new SwitchLifeJobReq { NewLifejobId = (LifeJobType)5, OpJobType = 2 });
        await StageGate.AssertUnansweredAsync(b, LifeJobService.StudyRecipe, new StudyRecipeReq { FormulaID = 20001 });
        foreach (long guid in consumables)
            await StageGate.AssertUnansweredAsync(b, CharacterService.ItemUse, new ItemUseReq { ItemGuid = guid, ItemCount = 1 });
        var savedItems = _server.Service<ItemStore>().Load(id).Where(i => consumables.Contains(i.Guid)).ToArray();
        Assert.Equal(2, savedItems.Length); Assert.All(savedItems, i => Assert.Equal(1, i.Stack));
        Assert.Equal(before, roles.LoadLifeJob(id));
        await b.EnterWorldAsync(id);
        Assert.Equal(1, await OnLoop("alice", s => s.Season.LifeJob!.ActiveLifejob[1]));
        Assert.Single(await OnLoop("alice", s => s.Season.LifeJob!.ActiveLifejob));
    }

    [ClientDataFact]
    public async Task LoginHasRealVigorAndSafeEmptyUnchosenProfessionState()
    {
        await using var b = await InWorld("Alice");
        var life = await Next(b, LifeJobService.LifeSync, DBLifeJobInfoIncrement.Parser);
        Assert.True(life.SyncAllMark); Assert.Equal(1, life.Version);
        Assert.All(life.ActiveLifejob.Values, v => Assert.True(v.Del));
        // Every profession has a level-0 row with its title info: the Learn tip reads LifeJobTitleInfo[jobId] unguarded.
        Assert.Equal(_server.Service<GameData>().Table("LifeJobConfig").Count, life.LifeJobInfoMap.Count);
        Assert.All(life.LifeJobInfoMap.Values, v => { Assert.Equal(0, v.All.JobLevel); Assert.NotNull(v.All.TitleInfo); });
        var energy = await Next(b, LifeJobService.RestrictSync, DBRestrictInfoIncrement.Parser);
        Assert.Equal(500, energy.RestrictCount[1004].All.Count); Assert.Equal(VigorCap, energy.RestrictCount[1004].All.LimitCount);
        var health = await Next(b, LifeJobService.HealthNotify, GetHealthCostNtf.Parser);
        Assert.Equal(20, health.CollectHealthCost[100100]); Assert.Equal(20, health.ForgeHealthCost[20001]);
        await b.SendGameAsync(LifeJobService.HealthOne, new GetHealthCostReq { Id = 20001, Type = 0 });
        var one = await Next(b, LifeJobService.HealthNotify, GetHealthCostNtf.Parser);
        Assert.NotEmpty(one.CollectHealthCost); Assert.NotEmpty(one.ForgeHealthCost);
        Assert.Equal(500, await OnLoop("alice", s => s.Season.Restrictions!.RestrictCount[1004].Count));
        Assert.Empty(await OnLoop("alice", s => s.Season.LifeJob!.ActiveLifejob));
        Assert.Equal(0, await OnLoop("alice", s => s.Progress!.Currency.GetValueOrDefault(5)));
        await b.SendGameAsync(LifeJobService.CheckCollect, new GetHealthCostAllReq()); // msgtable request has no fields
        Assert.Equal(ErrorCodes.Parameter, (await Next(b, LifeJobService.CheckCollect, CheckCanCollectNtf.Parser)).Result);
    }

    [ClientDataFact]
    public async Task LearningCraftingAndReconnectPreserveExactPaidState()
    {
        long role;
        await using (var b = await InWorld("Alice"))
        {
            role = (long)b.Self!.Uuid; await Cooker(b, "alice", 2);
            var reply = await Craft(b, 1);
            Assert.Equal(0, reply.Result); Assert.Equal(1, reply.ForgeNum);
            Assert.True(reply.OutputItemMap[1].Items.Where(i => i.ItemEntry is 1001101 or 1001201).Sum(i => i.Stack) >= 2);
            Assert.All(reply.OutputItemMap[1].Items, i => { Assert.NotEqual(112001, i.ItemEntry); Assert.True(i.ItemGuid > 0); });
            var state = await OnLoop("alice", s => (s.Season.LifeJob!.Clone(), s.Season.Restrictions!.Clone(), s.Items.Where(i => i.Entry == 1293022).Sum(i => i.Stack)));
            Assert.Equal(1, state.Item1.LifeJobInfoMap[2].JobLevel); Assert.Equal(150, state.Item1.LifeJobInfoMap[2].JobExp);
            Assert.Equal(480, state.Item2.RestrictCount[1004].Count); Assert.Equal(8, state.Item3);
            await b.SendGameAsync(LifeJobService.StartForge, new StartForgeReq { ItemUniqueId = 20001, ItemNum = 1 });
            Assert.NotEqual(0, (await Next(b, LifeJobService.StartForge, StartForgeResp.Parser)).Result);
            Assert.Equal(480, await OnLoop("alice", s => s.Season.Restrictions!.RestrictCount[1004].Count));
        }
        await using var again = await InWorld("Alice", false);
        var life = await Next(again, LifeJobService.LifeSync, DBLifeJobInfoIncrement.Parser);
        Assert.True(life.SyncAllMark); Assert.Equal(2, life.ActiveLifejob[2].All);
        var job = life.LifeJobInfoMap[2].All;
        Assert.True(job.BuildInfo.RecipeList[20001]); Assert.NotNull(job.TitleInfo); Assert.NotNull(job.GatherInfo);
        Assert.Equal(150, job.JobExp);
        var persisted = DBRestrictInfo.Parser.ParseFrom(_server.Service<RoleStore>().LoadLifeRestrict(role)!);
        Assert.Equal(480, persisted.RestrictCount[1004].Count);
    }

    [ClientDataFact]
    public async Task RefusalsDoNotConsumeIngredientsVigorOrUnlockCosts()
    {
        await using var b = await InWorld("Alice");
        await b.SendGameAsync(LifeJobService.StudyRecipe, new StudyRecipeReq { FormulaID = 20001 });
        Assert.Equal(ErrorCodes.LifeWrongJob, (await Next(b, LifeJobService.StudyRecipe, StudyRecipeResp.Parser)).Result);
        Assert.Equal(ErrorCodes.LifeInvalidJob, await Switch(b, 999, 1));
        await Cooker(b, "alice");
        long money = await OnLoop("alice", s => s.Progress!.Currency.GetValueOrDefault(2));
        await b.SendGameAsync(LifeJobService.StudyRecipe, new StudyRecipeReq { FormulaID = 20001 });
        Assert.Equal(ErrorCodes.LifeAlreadyLearned, (await Next(b, LifeJobService.StudyRecipe, StudyRecipeResp.Parser)).Result);
        Assert.Equal(money, await OnLoop("alice", s => s.Progress!.Currency.GetValueOrDefault(2)));
        await b.SendGameAsync(LifeJobService.StartForge, new StartForgeReq { ItemUniqueId = 20001, ItemNum = -1 });
        Assert.Equal(ErrorCodes.Parameter, (await Next(b, LifeJobService.StartForge, StartForgeResp.Parser)).Result);
        // Without a quoted presentation there is nothing to settle.
        await b.SendGameAsync(LifeJobService.StartForge, new StartForgeReq { ItemUniqueId = 20001, ItemNum = 1 });
        Assert.Equal(ErrorCodes.Parameter, (await Next(b, LifeJobService.StartForge, StartForgeResp.Parser)).Result);
        var failed = await Craft(b, 2); Assert.NotEqual(0, failed.Result);
        Assert.Equal(500, await OnLoop("alice", s => s.Season.Restrictions!.RestrictCount[1004].Count));
        Assert.Equal(8, await OnLoop("alice", s => s.Items.Where(i => i.Entry == 1293022).Sum(i => i.Stack)));
    }

    [ClientDataFact]
    public async Task ForgeRightAfterTheQuoteIsServed()
    {
        // The real client sends 33504 when its cooking animation ends or the player taps it away, without waiting for the
        // quoted time; refusing it showed "Client Parameter error" to players who skipped the animation.
        await using var b = await InWorld("Alice"); await Cooker(b, "alice");
        await b.SendGameAsync(LifeJobService.ForgeTime, new GetForgeCostTimeReq { ForgeID = 20001 });
        var time = await Next(b, LifeJobService.ForgeTime, GetForgeCostTimeResp.Parser);
        Assert.Equal(0, time.Result); Assert.True(time.CostTime > 0);
        await b.SendGameAsync(LifeJobService.StartForge, new StartForgeReq { ItemUniqueId = 20001, ItemNum = 1 });
        var made = await Next(b, LifeJobService.StartForge, StartForgeResp.Parser);
        Assert.Equal(0, made.Result); Assert.Equal(1, made.ForgeNum);
        Assert.Equal(0, await OnLoop("alice", s => s.Items.Where(i => i.Entry == 1293022).Sum(i => i.Stack)));
        // The presentation is single-use: another settlement needs a new quote.
        await b.SendGameAsync(LifeJobService.StartForge, new StartForgeReq { ItemUniqueId = 20001, ItemNum = 1 });
        Assert.Equal(ErrorCodes.Parameter, (await Next(b, LifeJobService.StartForge, StartForgeResp.Parser)).Result);
    }

    [ClientDataFact]
    public async Task SpendingOneHundredVigorCompletesTheLifeSkillsTodoOnce()
    {
        await using var b = await InWorld("Alice"); await Cooker(b, "alice", 6);
        await Gm("alice", "!quest done 10105090"); // Function 25's actual To-Do prerequisite, as in DailyTests.
        Assert.True(await OnLoop("alice", s => s.Tasks!.Infos.ContainsKey(500070)));
        Assert.Equal(0, (await Craft(b, 5)).Result);
        var done = await Next(b, DailyActivityService.ActivitySync, DBDailyActivityInfoIncrement.Parser,
            m => m.ActivityData.TryGetValue(107, out var row) && (row.Inc?.TaskCompleteTimes == 1 || row.All?.TaskCompleteTimes == 1));
        Assert.NotNull(done);
        Assert.Equal(100, await OnLoop("alice", s => LifeJobService.DailyEnergyUsed(s, 1004)));
        Assert.Equal(20, await OnLoop("alice", s => s.Progress!.Currency.GetValueOrDefault(5)));
        Assert.Equal(0, (await Craft(b, 1)).Result);
        Assert.Equal(1, await OnLoop("alice", s => s.Activities.DailyRows!.ActivityData[107].TaskCompleteTimes));
        Assert.Equal(20, await OnLoop("alice", s => s.Progress!.Currency.GetValueOrDefault(5)));
    }

    [ClientDataFact]
    public async Task VigorCanBeExhaustedAndNeverRefillsOnReconnect()
    {
        await using (var b = await InWorld("Alice"))
        {
            await Cooker(b, "alice", 26); Assert.Equal(0, (await Craft(b, 25)).Result);
            await b.SendGameAsync(LifeJobService.ForgeTime, new GetForgeCostTimeReq { ForgeID = 20001 });
            Assert.Equal(ErrorCodes.LifeVigor, (await Next(b, LifeJobService.ForgeTime, GetForgeCostTimeResp.Parser)).Result);
        }
        await using var again = await InWorld("Alice", false);
        var energy = await Next(again, LifeJobService.RestrictSync, DBRestrictInfoIncrement.Parser);
        Assert.Equal(0, energy.RestrictCount[1004].All.Count); Assert.Equal(500, energy.RestrictCount[1004].All.HistoryUseCount);
    }

    [ClientDataFact]
    public async Task VigorPotionUsesRestrictionAndExtraCapAndPersistsConsumption()
    {
        await using (var b = await InWorld("Alice"))
        {
            // 500 initial vigor; each potion restores 1000. The first count that passes the cap is refused whole.
            int over = (int)((VigorCap - 500) / 1000) + 1;
            await Gm("alice", $"!item 1291002 {over + 1}");
            long guid = await OnLoop("alice", s => s.Items.Single(i => i.Entry == 1291002).Guid);
            await b.SendGameAsync(CharacterService.ItemUse, new ItemUseReq { ItemGuid = guid, ItemCount = 1 });
            Assert.Equal(ErrorCodes.LifeRequirements, (await Next(b, CharacterService.ItemUse, ItemUseResp.Parser)).Result);
            await Gm("alice", "!lvl 34");
            await b.SendGameAsync(CharacterService.ItemUse, new ItemUseReq { ItemGuid = guid, ItemCount = over });
            Assert.Equal(ErrorCodes.LifeVigorOverflow, (await Next(b, CharacterService.ItemUse, ItemUseResp.Parser)).Result);
            Assert.Equal(over + 1, await OnLoop("alice", s => s.Items.Single(i => i.Entry == 1291002).Stack));
            await b.SendGameAsync(CharacterService.ItemUse, new ItemUseReq { ItemGuid = guid, ItemCount = over - 1 });
            Assert.Equal(0, (await Next(b, CharacterService.ItemUse, ItemUseResp.Parser)).Result);
            Assert.Equal(500 + (over - 1) * 1000, await OnLoop("alice", s => s.Season.Restrictions!.RestrictCount[1004].Count));
            Assert.Equal(5, await OnLoop("alice", s => s.Season.Restrictions!.RestrictCount[1005].Count));
            Assert.Equal(2, await OnLoop("alice", s => s.Items.Single(i => i.Entry == 1291002).Stack));
        }
        await using var again = await InWorld("Alice", false);
        var energy = await Next(again, LifeJobService.RestrictSync, DBRestrictInfoIncrement.Parser);
        Assert.Equal(VigorCap - 500, energy.RestrictCount[1004].All.Count);
        Assert.Equal(5, energy.RestrictCount[1005].All.Count);
        Assert.Equal(0, await OnLoop("alice", s => LifeJobService.DailyEnergyUsed(s, 1004)));
        Assert.Equal(2, await OnLoop("alice", s => s.Items.Single(i => i.Entry == 1291002).Stack));
    }

    [ClientDataFact]
    public async Task MagicFoodIncreasesStatsPersistsAndRejectsOverLimitWithoutEating()
    {
        long attack;
        await using (var b = await InWorld("Alice"))
        {
            await Gm("alice", "!lvl 34"); await Gm("alice", "!item 1001801 51");
            long guid = await OnLoop("alice", s => s.Items.Single(i => i.Entry == 1001801).Guid);
            attack = await OnLoop("alice", s => s.EntityProperties.Single(p => p.Id == 103).Value);
            await b.SendGameAsync(CharacterService.ItemUse, new ItemUseReq { ItemGuid = guid, ItemCount = 50 });
            Assert.Equal(0, (await Next(b, CharacterService.ItemUse, ItemUseResp.Parser)).Result);
            Assert.Equal(50, await OnLoop("alice", s => s.Season.LifeJob!.MagicFoodTimes[1001801]));
            Assert.Equal(attack + 200, await OnLoop("alice", s => s.EntityProperties.Single(p => p.Id == 103).Value));
            await _server.AdvanceAsync(TimeSpan.FromMilliseconds(3100));
            await b.SendGameAsync(CharacterService.ItemUse, new ItemUseReq { ItemGuid = guid, ItemCount = 1 });
            Assert.Equal(ErrorCodes.AttemptsExhausted, (await Next(b, CharacterService.ItemUse, ItemUseResp.Parser)).Result);
            Assert.Equal(1, await OnLoop("alice", s => s.Items.Single(i => i.Entry == 1001801).Stack));
        }
        await using var again = await InWorld("Alice", false);
        Assert.Equal(attack + 200, again.Self!.Property.Single(p => p.Idx == 103).Data);
        Assert.Equal(50, (await Next(again, LifeJobService.LifeSync, DBLifeJobInfoIncrement.Parser)).MagicFoodTimes[1001801].All);
    }

    [ClientDataFact]
    public async Task ProfessionSwitchKeepsProgressAndChecksActiveLifeCondition()
    {
        await using var b = await InWorld("Alice"); Assert.Equal(0, await Learn(b, "alice", 1, 1));
        await Next(b, LifeJobService.LifeSync, DBLifeJobInfoIncrement.Parser, m => m.LifeJobInfoMap.ContainsKey(1));
        Assert.Equal(1, await OnLoop("alice", s => s.Season.LifeJob!.LifeJobInfoMap[1].JobLevel));
        Assert.True(await OnLoop("alice", s => s.Season.LifeJob!.LifeJobInfoMap[1].GatherInfo.ItemDetails.ContainsKey(100100)));
        Assert.Empty(await OnLoop("alice", s => s.Season.LifeJob!.LifeJobInfoMap[1].BuildInfo.RecipeList));
        Assert.True(await OnLoop("alice", s => _server.Service<FunctionService>().ConditionMet(s, 7000079)));
        Assert.NotEqual(0, await Switch(b, 5, 1));
        await Gm("alice", "!item 1291000 1"); Assert.Equal(0, await Switch(b, 5, 1));
        Assert.False(await OnLoop("alice", s => _server.Service<FunctionService>().ConditionMet(s, 7000079)));
        Assert.Equal(1, await OnLoop("alice", s => s.Season.LifeJob!.LifeJobInfoMap[1].JobLevel));
    }

    /// <summary>
    /// #bug-reports "Level 3 mining does not grant access to level 2 resources": the client's Unlock button only walks to
    /// the gathering area, so Lv. 2 ore (100200, condition 43000000: Mining 3) unlocks with the level, at the next gather.
    /// </summary>
    [ClientDataFact]
    public async Task LevelTwoOreUnlocksWithMiningLevelThree()
    {
        await using var b = await InWorld("Alice"); Assert.Equal(0, await Learn(b, "alice", 1, 1));
        var life = _server.Service<LifeJobService>();
        Assert.Equal(ErrorCodes.LifeRequirements, await OnLoop("alice", s => life.CheckGather(s, 100200))); // Mining 1
        await _server.Service<GameLoop>().InvokeAsync(async () =>
        {
            var s = _server.Service<SessionRegistry>().All().Single(s => s.Account == "alice");
            using var gate = await CharacterService.Lock(s);
            s.Season.LifeJob!.LifeJobInfoMap[1].JobLevel = 3;
            Assert.Equal(0, await life.CompleteGatherAsync(s, 100100, sceneEntry: 10522, pointId: 312));
        });
        Assert.Equal(0, await OnLoop("alice", s => life.CheckGather(s, 100200)));
        Assert.Equal(ErrorCodes.LifeRequirements, await OnLoop("alice", s => life.CheckGather(s, 100300))); // Mining 5
        var saved = DBLifeJobInfo.Parser.ParseFrom(_server.Service<RoleStore>().LoadLifeJob((long)b.Self!.Uuid)!);
        Assert.True(saved.LifeJobInfoMap[1].GatherInfo.ItemDetails.ContainsKey(100200));
    }

    /// <summary>
    /// #bug-reports "Any Life Skill level 2 and above didn't get any item reward except EXP". From Lv. 2 up every
    /// LifeDropConfig row of a resource has a level condition and no cost, so the client shows no unlock button
    /// (UI_Sys_Life_ProductItemWidgetCtrl m_kGetIsShowButton): the server unlocks them with the level.
    /// </summary>
    [ClientDataTheory]
    [InlineData(100100, 1, 1)]
    [InlineData(100200, 1, 3)]
    [InlineData(100300, 1, 5)]
    [InlineData(100400, 1, 7)]
    [InlineData(300100, 5, 1)]
    [InlineData(300200, 5, 3)]
    [InlineData(300300, 5, 5)]
    [InlineData(300400, 5, 7)]
    public async Task EveryGatheringTierYieldsItsMainDropAtItsLevel(int collection, int job, int level)
    {
        await using var b = await InWorld("Alice"); Assert.Equal(0, await Learn(b, "alice", job, 1));
        var life = _server.Service<LifeJobService>();
        var data = _server.Service<GameData>();
        var mainItems = new LifeCollectionConfig(data.Row("LifeCollectionConfig", collection)!.Value).DropId
            .Select(id => new LifeDropConfig(data.Row("LifeDropConfig", id)!.Value)).Where(d => d.IsMain == 1)
            .SelectMany(d => d.ItemId).ToHashSet();
        await _server.Service<GameLoop>().InvokeAsync(async () =>
        {
            var s = _server.Service<SessionRegistry>().All().Single(s => s.Account == "alice");
            using var gate = await CharacterService.Lock(s);
            s.Season.LifeJob!.LifeJobInfoMap[job].JobLevel = level;
            // The first gather of the first tier is what brings the level's unlocks in.
            Assert.Equal(0, await life.CompleteGatherAsync(s, job == 1 ? 100100 : 300100));
            long before = s.Items.Where(i => mainItems.Contains(i.Entry)).Sum(i => (long)i.Stack);
            Assert.Equal(0, await life.CompleteGatherAsync(s, collection));
            Assert.True(s.Items.Where(i => mainItems.Contains(i.Entry)).Sum(i => (long)i.Stack) > before,
                $"Collection {collection} at level {level} paid no main drop");
        });
    }

    /// <summary>
    /// A level row holds what it takes to reach that level: the client asks row level + 1 for its bar
    /// (LC_LifeJobHelper.GetLevelNextNeedEXP) and for the gate (CheckJobLevelUpCondition). Miner: Lv. 2 takes 5000 EXP and
    /// base level 40, Lv. 3 takes 15000 and base level 50.
    /// </summary>
    [ClientDataFact]
    public async Task LifeLevelRowsHoldWhatItTakesToReachThem()
    {
        await using var b = await InWorld("Alice");
        await Gm("alice", "!lvl 39");
        Assert.Equal(0, await Learn(b, "alice", 1, 1));
        var life = _server.Service<LifeJobService>();
        async Task<(long Level, long Exp)> Gather(long exp) => await _server.Service<GameLoop>().InvokeAsync(async () =>
        {
            var s = _server.Service<SessionRegistry>().All().Single(s => s.Account == "alice");
            using var gate = await CharacterService.Lock(s);
            s.Season.LifeJob!.LifeJobInfoMap[1].JobExp = exp;
            Assert.Equal(0, await life.CompleteGatherAsync(s, 100100));
            return (s.Season.LifeJob.LifeJobInfoMap[1].JobLevel, s.Season.LifeJob.LifeJobInfoMap[1].JobExp);
        });

        Assert.Equal((1L, 220L), await Gather(0));
        Assert.Equal(1L, (await Gather(5000)).Level); // below base level 40
        await Gm("alice", "!lvl 40");
        Assert.Equal(2L, (await Gather(4000)).Level); // the raised base level let the kept EXP through
        Assert.Equal(2L, (await Gather(14000)).Level);
        await Gm("alice", "!lvl 50");
        Assert.Equal((3L, 219L), await Gather(14999));
    }

    /// <summary>A character that earned the resource before the fix has it in ItemDetails and none of its drops.</summary>
    [ClientDataFact]
    public async Task EarlierCharacterGetsItsEarnedDropsAtLogin()
    {
        long role;
        await using (var b = await InWorld("Alice"))
        {
            role = (long)b.Self!.Uuid; Assert.Equal(0, await Learn(b, "alice", 1, 1));
            await OnLoop("alice", s =>
            {
                s.Season.LifeJob!.LifeJobInfoMap[1].JobLevel = 3;
                s.Season.LifeJob.LifeJobInfoMap[1].GatherInfo.ItemDetails[100200] = 1;
                var store = _server.Service<RoleStore>();
                store.SaveLifeJob(role, s.Season.LifeJob.ToByteArray(), s.Season.Restrictions!.ToByteArray(),
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(s.Season.LifeRuntime));
                return 0;
            });
        }
        await using var again = await InWorld("Alice", false);
        var sync = await Next(again, LifeJobService.LifeSync, DBLifeJobInfoIncrement.Parser);
        foreach (long drop in new long[] { 122, 123, 124, 121, 116 }) Assert.True(sync.LifeJobUnLockDrop.ContainsKey(drop), $"drop {drop}");
        Assert.False(sync.LifeJobUnLockDrop.ContainsKey(132)); // Mining 5
        var saved = DBLifeJobInfo.Parser.ParseFrom(_server.Service<RoleStore>().LoadLifeJob(role)!);
        Assert.True(saved.LifeJobUnLockDrop.ContainsKey(122));
    }

    /// <summary>What a gathered drop and a crafted recipe pay comes from AwardConfig groups: none may resolve to nothing.</summary>
    [ClientDataFact]
    public async Task EveryLifeDropAndRecipeOutputResolvesToAnAward()
    {
        await using var b = await InWorld("Alice");
        var data = _server.Service<GameData>();
        var awards = _server.Service<AwardService>();
        var seasons = _server.Service<SeasonService>();
        var groups = data.Table("LifeDropConfig").Values.Select(r => new LifeDropConfig(r).MultiGroupIdId)
            .Concat(data.Table("LifeFormulaConfig").Values.SelectMany(r => r.GetProperty("_iSuccessOutput").EnumerateArray()
                .Select(o => o[2].GetInt64()))).Distinct().ToArray();
        await OnLoop("alice", s =>
        {
            foreach (long group in groups) Assert.True(awards.Resolve(s, group, seasons.PlayBook).Grants.Count > 0, $"group {group}");
            return 0;
        });
    }

    [ClientDataTheory]
    [InlineData(1001801)]
    [InlineData(1291002)]
    public async Task SpecializedShortcutConsumesLastItemOnceAndKeepsReplyAndCooldownContract(int entry)
    {
        long role;
        long itemCd = 0;
        await using (var b = await InWorld("Alice"))
        {
            await Gm("alice", "!lvl 34"); await Gm("alice", $"!item {entry} 1");
            role = (long)b.Self!.Uuid;
            long guid = await OnLoop("alice", s => s.Items.Single(i => i.Entry == entry).Guid);
            await b.SendGameAsync(CharacterService.ShortcutBarSave, new ShortcutBarSaveReq { SlotIndex = 0, ItemGuid = guid });
            Assert.Equal(0, (await Next(b, CharacterService.ShortcutBarSave, ShortcutBarSaveRes.Parser)).Result);
            await b.SendGameAsync(CharacterService.QuickUseSave, new QuickUseSaveReq { LieQuickUse = 0, EntryItem = entry });
            Assert.Equal(0, (await Next(b, CharacterService.QuickUseSave, QuickUseSaveRes.Parser)).Result);
            int start = b.Inbox.Snapshot().Count;
            await b.SendGameAsync(CharacterService.ShortcutBarUse, new ShortcutBarUseReq { SlotIndex = 0 });
            Assert.Equal(0, (await Next(b, CharacterService.ShortcutBarUse, ShortcutBarUseRes.Parser)).Result);
            Assert.DoesNotContain(b.Inbox.Snapshot().Skip(start), e => e.IsGame(CharacterService.ItemUse));
            Assert.DoesNotContain(await OnLoop("alice", s => s.Items.Select(i => i.Guid).ToArray()), id => id == guid);
            Assert.DoesNotContain(_server.Service<ItemStore>().Load(role), i => i.Guid == guid);
            if (entry == 1001801)
            {
                var cd = Assert.Single((await Next(b, CharacterService.ItemsCdNotify, ItemsCDNotify.Parser)).Items);
                Assert.Equal(entry, cd.ItemId); Assert.True(cd.ItemCd > 0); itemCd = cd.ItemCd;
                Assert.Equal(1, await OnLoop("alice", s => s.Season.LifeJob!.MagicFoodTimes[entry]));
                var saved = DBItemsInfo.Parser.ParseFrom(_server.Service<RoleStore>().LoadBagState(role)!);
                Assert.Equal(itemCd, saved.ItemCds.Data[entry]);
            }
            else
            {
                Assert.Equal(1500, await OnLoop("alice", s => s.Season.Restrictions!.RestrictCount[1004].Count));
                Assert.Equal(5, await OnLoop("alice", s => s.Season.Restrictions!.RestrictCount[1005].Count));
            }
            await b.SendGameAsync(CharacterService.ShortcutBarUse, new ShortcutBarUseReq { SlotIndex = 0 });
            Assert.Equal(ErrorCodes.ItemMissing, (await Next(b, CharacterService.ShortcutBarUse, ShortcutBarUseRes.Parser)).Result);
            Assert.DoesNotContain(b.Inbox.Snapshot().Skip(start), e => e.IsGame(CharacterService.ItemUse));
        }
        await using var again = await InWorld("Alice", false);
        Assert.DoesNotContain(await OnLoop("alice", s => s.Items.Select(i => i.Entry).ToArray()), id => id == entry);
        if (entry == 1001801)
        {
            Assert.Equal(1, await OnLoop("alice", s => s.Season.LifeJob!.MagicFoodTimes[entry]));
            Assert.Equal(itemCd, DBItemsInfo.Parser.ParseFrom(_server.Service<RoleStore>().LoadBagState(role)!).ItemCds.Data[entry]);
        }
        else Assert.Equal(1500, await OnLoop("alice", s => s.Season.Restrictions!.RestrictCount[1004].Count));
    }

    [ClientDataFact]
    public async Task VigorCurrencyCountsUpToTheLimitAndTheRestWaits()
    {
        await using var b = await InWorld("Alice");
        await Gm("alice", "!lvl 34");
        Assert.Equal(0, await Learn(b, "alice", 1, 1));
        long cap = VigorCap, ordinary = OrdinaryVigor;
        await Gm("alice", $"!item {LifeJobService.VigorCurrencyId} {cap + 1000}");
        var life = _server.Service<LifeJobService>();
        await _server.Service<GameLoop>().InvokeAsync(async () =>
        {
            var s = _server.Service<SessionRegistry>().All().Single(s => s.Account == "alice");
            using var gate = await CharacterService.Lock(s);
            s.Season.Restrictions!.RestrictCount[LifeJobService.VigorId].Count = 0;
            await life.SyncRestrictionsAsync(s);
            Assert.Equal(cap, ((DBRestrictInfo)s.Synced[LifeJobService.RestrictSync]).RestrictCount[LifeJobService.VigorId].Count);
            s.Season.Restrictions.RestrictCount[LifeJobService.VigorId].LimitCount = ordinary + 30; // title skills' Max Vigor +30
            await life.SyncRestrictionsAsync(s);
            var raised = ((DBRestrictInfo)s.Synced[LifeJobService.RestrictSync]).RestrictCount[LifeJobService.VigorId];
            Assert.Equal((cap + 30, cap + 30), (raised.Count, raised.LimitCount));
            Assert.Equal(0, await life.CompleteGatherAsync(s, 100100, sceneEntry: 10522, pointId: 312));
        });

        var spent = await OnLoop("alice", s => (
            Currency: s.Progress!.Currency.GetValueOrDefault(LifeJobService.VigorCurrencyId),
            Vigor: s.Season.Restrictions!.RestrictCount[LifeJobService.VigorId].Count,
            Shown: ((DBRestrictInfo)s.Synced[LifeJobService.RestrictSync]).RestrictCount[LifeJobService.VigorId].Count));
        Assert.Equal(cap + 980, spent.Currency);
        Assert.Equal(0, spent.Vigor);
        Assert.Equal(cap, spent.Shown);
    }

    // The tooltip counts the potion's _kUseTimes [week, 10]; five uses used to end at restriction 1005, which the client never reads.
    [ClientDataFact]
    public async Task VivifyPotionStopsAtTheWeeklyUsesItsTooltipCounts()
    {
        await using var b = await InWorld("Alice");
        await Gm("alice", "!lvl 34");
        await Gm("alice", "!item 1291002 11");
        long guid = await OnLoop("alice", s => s.Items.Single(i => i.Entry == 1291002).Guid);
        var loop = _server.Service<GameLoop>();
        var session = _server.Service<SessionRegistry>().All().Single(s => s.Account == "alice");
        for (int use = 1; use <= 11; use++)
        {
            await loop.InvokeAsync(() => { session.Season.Restrictions!.RestrictCount[LifeJobService.VigorId].Count = 0; return Task.CompletedTask; });
            await b.SendGameAsync(CharacterService.ItemUse, new ItemUseReq { ItemGuid = guid, ItemCount = 1 });
            Assert.Equal(use <= 10 ? 0 : CharacterService.ErrUseTimes, (await Next(b, CharacterService.ItemUse, ItemUseResp.Parser)).Result);
        }
        Assert.Equal(1, await OnLoop("alice", s => s.Items.Single(i => i.Entry == 1291002).Stack));
    }

    [ClientDataFact]
    public async Task GatheringShowsTheItemsItGave()
    {
        await using var b = await InWorld("Alice");
        await Gm("alice", "!lvl 34");
        Assert.Equal(0, await Learn(b, "alice", 1, 1));
        var life = _server.Service<LifeJobService>();
        await _server.Service<GameLoop>().InvokeAsync(async () =>
        {
            var s = _server.Service<SessionRegistry>().All().Single(s => s.Account == "alice");
            using var gate = await CharacterService.Lock(s);
            Assert.Equal(0, await life.CompleteGatherAsync(s, 100100, sceneEntry: 10522, pointId: 312));
        });
        Assert.NotEmpty((await Next(b, CharacterService.GetRewardNotify, GetRewardNotify.Parser)).Rewards);
    }

    [ClientDataFact]
    public async Task VigorCurrencyFromRewardsCanBeSpentGathering()
    {
        await using var b = await InWorld("Alice");
        await Gm("alice", "!lvl 34");
        Assert.Equal(0, await Learn(b, "alice", 1, 1));
        await Gm("alice", $"!item {LifeJobService.VigorCurrencyId} 20");
        var life = _server.Service<LifeJobService>();
        await _server.Service<GameLoop>().InvokeAsync(async () =>
        {
            var s = _server.Service<SessionRegistry>().All().Single(s => s.Account == "alice");
            using var gate = await CharacterService.Lock(s);
            s.Season.Restrictions!.RestrictCount[LifeJobService.VigorId].Count = 0;
            Assert.Equal(0, await life.CompleteGatherAsync(s, 100100, sceneEntry: 10522, pointId: 312));
        });

        var spent = await OnLoop("alice", s => (
            Currency: s.Progress!.Currency.GetValueOrDefault(LifeJobService.VigorCurrencyId),
            Vigor: s.Season.Restrictions!.RestrictCount[LifeJobService.VigorId].Count,
            Used: s.Season.Restrictions.RestrictCount[LifeJobService.VigorId].HistoryUseCount,
            Daily: LifeJobService.DailyEnergyUsed(s, LifeJobService.VigorId)));
        Assert.Equal(0, spent.Currency);
        Assert.Equal(0, spent.Vigor);
        Assert.Equal(20, spent.Used);
        Assert.Equal(20, spent.Daily);
    }
    [ClientDataTheory]
    [InlineData(1001801)]
    [InlineData(1291002)]
    public async Task SpecializedItemCooldownSaveFailureRollsBackConsumptionAndLifeState(int entry)
    {
        await using var b = await InWorld("Alice");
        await Gm("alice", "!lvl 34"); await Gm("alice", $"!item {entry} 1");
        long role = (long)b.Self!.Uuid;
        var roles = _server.Service<RoleStore>();
        long guid = await OnLoop("alice", s => s.Items.Single(i => i.Entry == entry).Guid);
        var before = await OnLoop("alice", s => (Life: s.Season.LifeJob!.ToByteArray(), Restrict: s.Season.Restrictions!.ToByteArray(), Bag: s.Profile.BagState.Info.ToByteArray()));
        var savedBag = roles.LoadBagState(role);
        FixtureSql.Execute(_server.Service<AccountStore>(),
            "CREATE TRIGGER reject_item_cooldown BEFORE UPDATE OF bag_state ON role BEGIN SELECT RAISE(ABORT,'cooldown rollback test'); END");
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => _server.Service<GameLoop>().InvokeAsync(async () =>
        {
            var s = _server.Service<SessionRegistry>().All().Single(s => s.Account == "alice");
            await _server.Service<CharacterService>().UseItemAsync(s, new ItemUseReq { ItemGuid = guid, ItemCount = 1 });
        }));
        var after = await OnLoop("alice", s => (Life: s.Season.LifeJob!.ToByteArray(), Restrict: s.Season.Restrictions!.ToByteArray(), Bag: s.Profile.BagState.Info.ToByteArray()));
        Assert.Equal(before.Life, after.Life); Assert.Equal(before.Restrict, after.Restrict); Assert.Equal(before.Bag, after.Bag);
        Assert.Equal(1, await OnLoop("alice", s => s.Items.Single(i => i.Guid == guid).Stack));
        Assert.Equal(0, await OnLoop("alice", s => s.Combat.ItemCds.GetValueOrDefault(entry)));
        Assert.Equal(1, _server.Service<ItemStore>().Load(role).Single(i => i.Guid == guid).Stack);
        Assert.Equal(before.Life, roles.LoadLifeJob(role)); Assert.Equal(before.Restrict, roles.LoadLifeRestrict(role));
        Assert.Equal(savedBag, roles.LoadBagState(role));
        FixtureSql.Execute(_server.Service<AccountStore>(), "DROP TRIGGER reject_item_cooldown");
        await b.SendGameAsync(CharacterService.ItemUse, new ItemUseReq { ItemGuid = guid, ItemCount = 1 });
        Assert.Equal(0, (await Next(b, CharacterService.ItemUse, ItemUseResp.Parser)).Result);
        Assert.DoesNotContain(_server.Service<ItemStore>().Load(role), i => i.Guid == guid);
    }

    [ClientDataTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SpecializedCooldownIsPublishedBeforePostCommitHookCanFail(int failOnCall)
    {
        await using var b = await InWorld("Alice");
        await Gm("alice", "!lvl 34"); await Gm("alice", "!item 1001801 2");
        long role = (long)b.Self!.Uuid;
        long guid = await OnLoop("alice", s => s.Items.Single(i => i.Entry == 1001801).Guid);
        var character = _server.Service<CharacterService>();
        var loop = _server.Service<GameLoop>();
        var alice = _server.Service<SessionRegistry>().All().Single(s => s.Account == "alice");
        // On the loop of the session's map, as the client's request is: the hooks run there in place (stage E1).
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => loop.InvokeAsync(() => loop.OnSessionAsync(alice, async s =>
        {
            var itemUseWork = loop.CurrentWork ?? throw new InvalidOperationException("Item-use test operation was not admitted.");
            int calls = 0;
            void FailAfterCommit(GameSession changed)
            {
                // Exchange's hook is first; LifeJob's post-commit ItemsChanged hook is second.
                if (ReferenceEquals(changed, s) && loop.IsCurrentWork(itemUseWork)
                    && ++calls == failOnCall) throw new InvalidOperationException("post-commit hook test");
            }
            using (character.StateChanged.Subscribe(FailAfterCommit))
                await character.UseItemAsync(s, new ItemUseReq { ItemGuid = guid, ItemCount = 1 });
        })));
        Assert.Equal("post-commit hook test", failure.Message);
        var state = await OnLoop("alice", s => (Cd: s.Combat.ItemCds.GetValueOrDefault(1001801), BagCd: s.Profile.BagState.Info.ItemCds?.Data.GetValueOrDefault(1001801) ?? 0,
            Stack: s.Items.Single(i => i.Guid == guid).Stack, Food: s.Season.LifeJob!.MagicFoodTimes[1001801]));
        Assert.True(state.Cd > 0); Assert.Equal(state.Cd, state.BagCd);
        Assert.Equal(1, state.Stack); Assert.Equal(1, state.Food);
        var roles = _server.Service<RoleStore>();
        Assert.Equal(state.Cd, DBItemsInfo.Parser.ParseFrom(roles.LoadBagState(role)!).ItemCds.Data[1001801]);
        Assert.Equal(state.Food, DBLifeJobInfo.Parser.ParseFrom(roles.LoadLifeJob(role)!).MagicFoodTimes[1001801]);
        Assert.Equal(state.Stack, _server.Service<ItemStore>().Load(role).Single(i => i.Guid == guid).Stack);
    }

    [ClientDataFact]
    public async Task FailedLifeCommitRollsBackItemsVigorExperienceAndPointCounter()
    {
        await using var b = await InWorld("Alice"); Assert.Equal(0, await Learn(b, "alice", 1, 1));
        var roles = _server.Service<RoleStore>();
        FixtureSql.Execute(_server.Service<AccountStore>(),
            "CREATE TRIGGER reject_life BEFORE UPDATE OF lifejob ON role BEGIN SELECT RAISE(ABORT,'life rollback test'); END");
        var before = await OnLoop("alice", s => (s.Season.LifeJob!.ToByteArray(), s.Items.Select(i => (i.Guid, i.Entry, i.Stack)).ToArray()));
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => _server.Service<GameLoop>().InvokeAsync(async () =>
        {
            var s = _server.Service<SessionRegistry>().All().Single(s => s.Account == "alice");
            using var gate = await CharacterService.Lock(s);
            await _server.Service<LifeJobService>().CompleteGatherAsync(s, 100100, sceneEntry: 10522, pointId: 312);
        }));
        var after = await OnLoop("alice", s => (s.Season.LifeJob!.ToByteArray(), s.Items.Select(i => (i.Guid, i.Entry, i.Stack)).ToArray(), s.Season.Restrictions!.RestrictCount[1004].Count));
        Assert.Equal(before.Item1, after.Item1); Assert.Equal(before.Item2, after.Item2); Assert.Equal(500, after.Item3);
        long role = (long)b.Self!.Uuid;
        Assert.Equal(before.Item1, roles.LoadLifeJob(role));
        Assert.Equal(500, DBRestrictInfo.Parser.ParseFrom(roles.LoadLifeRestrict(role)!).RestrictCount[1004].Count);
    }
}
