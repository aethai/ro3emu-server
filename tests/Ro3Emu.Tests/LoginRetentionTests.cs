using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed class LoginRetentionTests
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference InstallInventory(RoleSnapshots snapshots, long id, bool committed)
    {
        var role = new Role(id, "acct", 1, "Old", 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0);
        var item = new InvItem { Guid = 17, Stack = 1 };
        snapshots.Install(new RoleSnapshot
        {
            RoleId = id, Identity = role, Items = [item], Blobs = { ["daily"] = [5] },
        }, snapshots.Sequence);
        if (committed) snapshots.Committed([new RoleRevisionKey(id, RevisionStore.Inventory)]);
        else
        {
            Assert.True(snapshots.TryItems(id, out var served));
            Assert.Same(item, Assert.Single(served!));
        }
        Assert.False(snapshots.TryItems(id, out _));
        return new WeakReference(item);
    }

    [Fact]
    public void LoadedBagAttributesStaySharedUntilEditAndTheLastSentViewStaysDetached()
    {
        var item = new InvItem { Guid = 7, Stack = 1 };
        item.LoadAttributes("""{"8":0,"3":1,"35":-100,"4":9223372036854775807}""");
        var copy = item.Clone();
        var sent = new ItemInfoCache.Entry(item, 5, static (old, _) => new ItemBaseInfo
        {
            ItemGuid = old.Guid, ItemInfos = { [3] = new ItemAttrValue { LongVal = old.AttributeOrZero(3) } },
        });
        Assert.True(sent.Matches(item, 5));
        Assert.False(sent.Matches(item, 6));
        Assert.True(item.TryAttribute(8, out long zero));
        Assert.Equal(0, zero);
        Assert.False(item.TryAttribute(9, out _));
        Assert.True(InvItem.SamePersistedValue(item, copy));
        ulong fingerprint = InvItem.PersistedFingerprint(item);
        Assert.False(item.StoredAttributes.IsDefault);
        Assert.True(item.StoredAttributes == copy.StoredAttributes);

        var mutable = item.Attrs!;
        Assert.Same(mutable, item.Attrs);
        Assert.Equal([8, 3, 35, 4], mutable.Keys);
        Assert.Equal(long.MaxValue, mutable[4]);
        Assert.Equal(fingerprint, InvItem.PersistedFingerprint(item));
        Assert.True(InvItem.SamePersistedValue(item, copy));
        Assert.True(sent.Matches(item, 5));
        mutable[3] = 2;
        Assert.False(InvItem.SamePersistedValue(item, copy));
        Assert.False(sent.Matches(item, 5));
        Assert.Equal(1, sent.Read(item.Guid).ItemInfos[3].LongVal);
        Assert.Equal(1, copy.AttributeOrZero(3));
        Assert.NotSame(mutable, copy.Attrs);
        Assert.True(sent.Matches(copy, 5));
        item.Attrs = null;
        Assert.Equal(0, item.AttributeCount);
        Assert.False(sent.Matches(item, 5));
    }

    [Fact]
    public void LoadedAttributesPreserveJsonAndNeverReplaceAnExposedDictionary()
    {
        var item = new InvItem();
        item.LoadAttributes("""{"3":1,"4":2,"3":9}""");
        Assert.Equal(9, item.AttributeOrZero(3));
        Assert.Equal(2, item.AttributeCount);
        var replacement = new Dictionary<int, long> { [4] = -9 };
        item.Attrs = replacement;
        var clone = item.Clone();
        replacement[4] = 0;
        Assert.Same(replacement, item.Attrs);
        Assert.Equal(-9, clone.AttributeOrZero(4));
        Assert.Equal(0, item.AttributeOrZero(4));

        var equipped = new InvItem { Grid = 1 };
        equipped.LoadAttributes("""{"4":1}""");
        Assert.True(equipped.StoredAttributes.IsDefault);
        Assert.Equal(1, equipped.Attrs![4]);
        var empty = new InvItem();
        empty.LoadAttributes("{}");
        Assert.Empty(empty.Attrs!);
        Assert.True(InvItem.SamePersistedValue(empty, new InvItem()));
    }

    [Fact]
    public void LiveColumnCacheReleasesConsumedAndInvalidatedInventories()
    {
        var snapshots = new RoleSnapshots();
        var consumed = InstallInventory(snapshots, 1, false);
        var invalidated = InstallInventory(snapshots, 2, true);
        GC.Collect();
        Assert.False(consumed.IsAlive);
        Assert.False(invalidated.IsAlive);
        Assert.True(snapshots.Unchanged(1, "daily", [5]));
        Assert.True(snapshots.Unchanged(2, "daily", [5]));
    }

    private static DBSeasonTalent Plans()
    {
        var state = new DBSeasonTalent { CurPlanId = 2 };
        state.UnlockedTrees[17] = false;
        state.UnlockedNode[42] = false;
        state.TalentNodes[42] = new DBSeasonTalentNode { TalentId = 42 };
        for (int i = 0; i < 5; i++)
        {
            var plan = new SeasonTalentPlan { PlanName = $"Preset {i}" };
            plan.TalentNodes[42] = new DBSeasonTalentNode { TalentId = 42 };
            state.Plan[i] = plan;
        }
        return state;
    }

    [Fact]
    public void DormantTalentsKeepEveryPlanAndExpandOnceWithoutAliasingOtherRoles()
    {
        var saved = Plans();
        var a = new SessionSeasonState { SeasonTalent = saved };
        var b = new SessionSeasonState { SeasonTalent = saved.Clone() };
        var expected = saved.ToByteArray();
        a.CompactUnusedTalents();
        b.CompactUnusedTalents();
        Assert.True(a.UnspentSnapshot);
        Assert.NotSame(saved, a.TalentIdentity);
        saved.Plan[2].TalentNodes[42].CurrentLevel = 9;
        var active = Assert.IsType<DBSeasonTalent>(a.SeasonTalent);
        Assert.Equal(expected, active.ToByteArray());
        Assert.False(a.UnspentSnapshot);
        active.Plan[2].TalentNodes[42].CurrentLevel = 1;
        Assert.Same(active, a.SeasonTalent);
        Assert.Equal(0, Assert.IsType<DBSeasonTalent>(b.SeasonTalent).Plan[2].TalentNodes[42].CurrentLevel);
    }

    [Fact]
    public void RoleSwitchAndReplacementDiscardEvenAnUnreadSnapshot()
    {
        var season = new SessionSeasonState { SeasonTalent = Plans() };
        season.CompactUnusedTalents();
        Assert.True(season.UnspentSnapshot);
        season.SeasonTalent = null;
        Assert.Null(season.SeasonTalent);
        Assert.Null(season.TalentIdentity);
        season.SeasonTalent = Plans();
        season.CompactUnusedTalents();
        var replacement = new DBSeasonTalent { BattleOathLevel = 5 };
        season.SeasonTalent = replacement;
        Assert.Same(replacement, season.SeasonTalent);
    }

    [Fact]
    public void ActiveOrPurchasedTalentsStayLiveWithoutAMatchingPublishedSnapshot()
    {
        var season = new SessionSeasonState();
        var saved = Plans();
        season.SeasonTalent = saved;
        void Check()
        {
            season.CompactUnusedTalents();
            Assert.Same(saved, season.TalentIdentity);
        }
        season.TalentEffectsEnabled = true;
        Check();
        season.TalentEffectsEnabled = false;
        saved.BattleOathLevel = 1;
        Check();
        saved.BattleOathLevel = 0;
        saved.Plan[4].TalentNodes[42].CurrentLevel = 2;
        Check();
        saved.Plan[4].TalentNodes[42].CurrentLevel = 0;
        saved.TalentNodes[42].CurrentLevel = 1;
        Check();
    }

    [Fact]
    public void LockedPurchasesReportActiveLevelsAndAllBranchesUntilFirstEdit()
    {
        var saved = Plans();
        var sent = new SyncedViews { [SeasonTalentService.TalentSync] = saved };
        var season = new SessionSeasonState { SeasonTalent = saved, TalentEffectsEnabled = false };
        saved.TalentNodes[42].CurrentLevel = 3;
        saved.Plan[2].TalentNodes[42].CurrentLevel = 3;
        saved.Plan[2].TalentNodes[7] = new() { TalentId = 7, CurrentLevel = 1 };
        saved.Plan[4].TalentNodes[80] = new() { TalentId = 80, CurrentLevel = 2 };
        saved.Plan[4].TalentNodes[42].CurrentLevel = 1;
        season.CompactUnusedTalents(sent);
        Assert.Same(saved, season.TalentIdentity);
        sent[SeasonTalentService.TalentSync] = saved;
        var expected = saved.ToByteArray();
        season.CompactUnusedTalents(sent);
        saved.Plan.Clear();
        var locked = Assert.IsType<SessionSeasonState.LockedPlans>(season.TalentIdentity);
        Assert.Equal(4, locked.TaskLevels);
        Assert.Equal(3, locked.AchievementLevels(7));
        Assert.Equal([7L, 42L, 80L], locked.Purchased.Order());
        Assert.Same(locked, season.Locked);
        Assert.False(season.UnspentSnapshot);
        season.TalentEffectsEnabled = true;
        var editable = Assert.IsType<DBSeasonTalent>(season.SeasonTalent);
        Assert.Equal(expected, editable.ToByteArray());
        Assert.Null(season.Locked);
        editable.Plan.Clear();
        Assert.Same(editable, season.SeasonTalent);
        Assert.Equal(expected, sent[SeasonTalentService.TalentSync]!.ToByteArray());
    }

    // Compare each increment with a full object snapshot, including edits in place and deletion markers.
    private static void Compare<T>(uint id, T state, params Action<T>[] edits) where T : class, IMessage<T>
    {
        Assert.Contains(id, SyncedViews.Packed.AsEnumerable());
        var views = new SyncedViews();
        long version = 1;
        Assert.Equal(AutoSync.Full(state, version).ToByteArray(), views.Advance(id, state, version)?.ToByteArray());
        foreach (var edit in edits)
        {
            var before = state.Clone();
            edit(state);
            var expected = AutoSync.Changes(before, state, ++version);
            Assert.Equal(expected?.ToByteArray(), views.Advance(id, state, version)?.ToByteArray());
            Assert.Equal(state, views[id]);
            Assert.NotSame(state, views[id]);
            Assert.Null(views.Advance(id, state, ++version));
        }
        Assert.True(views.Remove(id));
        Assert.False(views.ContainsKey(id));
        Assert.Equal(AutoSync.Full(state, ++version).ToByteArray(), views.Advance(id, state, version)?.ToByteArray());
    }

    [Fact]
    public void LoginViewsKeepIndependentSnapshotsAndHandleResets()
    {
        Compare(FunctionService.FunctionOpenSync, new FunctionOpenInfo { FunctionOpenInfos = { [8] = true } },
            x => x.FunctionOpenInfos[9] = true, x => x.FunctionOpenInfos[8] = false, x => x.FunctionOpenInfos.Clear());
        Compare(CardService.StorageHoleSync, new DBStorageHoleInfo { CurrentPlan = 1, Inited = true },
            x => x.CurrentPlan++, x => x.Inited = false);
        Compare(SocialOutfitService.Sync, new DBSocialOutfit(),
            x => x.SocialOutfitEquip[1] = new DBSocialOutfitEquip { CfgId = 3 }, x => x.SocialOutfitEquip.Clear());
    }

    [Fact]
    public void FunctionKeysFollowTheLastSendIncludingReplacementAndRemoval()
    {
        const uint id = FunctionService.FunctionOpenSync;
        var views = new SyncedViews();
        Assert.False(views.TryOpenFunctions(out _));
        var state = new FunctionOpenInfo { FunctionOpenInfos = { [42] = true, [3] = true } };
        views[id] = state;
        state.FunctionOpenInfos[3] = false;
        Assert.True(views.TryOpenFunctions(out var keys));
        Assert.True(keys.SequenceEqual([42L, 3L]));
        views.Advance(id, state, 1);
        Assert.False(views.TryOpenFunctions(out _));
        state.FunctionOpenInfos.Clear();
        views.Advance(id, state, 2);
        Assert.True(views.TryOpenFunctions(out keys));
        Assert.True(keys.IsEmpty);
        views.Remove(id);
        Assert.False(views.TryOpenFunctions(out _));
        views[id] = state;
        views.Clear();
        Assert.False(views.TryOpenFunctions(out _));
    }

    [Fact]
    public void PassUpdatesMatchFullDiffEvenWhenAnotherActivityChangedSinceTheLastSend()
    {
        const uint id = NewActivityService.ActivitySync;
        var saved = new DBNewActivityInfo { Ro3DefineSyncVersion = 11 };
        saved.ActivityInfo[200] = new() { ActivityParam = new() { BattlePass = new() { Level = 3, Exp = 77 } } };
        saved.ActivityInfo[90] = new() { ActivityKey = "event", StateTimeStamps = { ["start"] = 4 } };
        saved.ActivityTypeState[5] = new() { ActivityState = { [8] = new() { EnterTime = 31 } } };
        var views = new SyncedViews { [id] = saved };
        var expected = saved.Clone();
        for (int version = 2; version <= 5; version++)
        {
            var next = NewActivityService.CopyCalendarIndex(saved);
            Assert.Equal(saved.ToByteArray(), next.ToByteArray());
            next.ActivityInfo[200] = saved.ActivityInfo[200].Clone();
            next.ActivityInfo[200].ActivityParam.BattlePass.Exp = version == 3 ? 0 : version;
            Assert.NotEqual(saved.ActivityInfo[200].ActivityParam.BattlePass.Exp, next.ActivityInfo[200].ActivityParam.BattlePass.Exp);
            if (version == 3) next.ActivityInfo.Remove(90);
            if (version == 4) next.ActivityTypeState[5].ActivityState[8].EnterTime++;
            var hint = NewActivityService.CopyCalendarIndex(next);
            hint.ActivityInfo[200] = saved.ActivityInfo[200];
            var inc = views.Advance(id, next, version, hint);
            Assert.Equal(AutoSync.Changes(expected, next, version)?.ToByteArray(), inc?.ToByteArray());
            expected = next.Clone();
            saved = next;
        }
        saved.ActivityInfo.Clear();
        Assert.Equal(expected, views[id]);
    }

    [Fact]
    public void ActivityAndQuestSnapshotsPreserveNestedChangesAndResets()
    {
        var calendar = new DBNewActivityInfo();
        calendar.ActivityInfo[7] = new PlayerActivityInfo { ActivityKey = "sample", ActivityParam = new() };
        calendar.ActivityTypeState[3] = new PlayerActivityTypeState();
        calendar.ActivityTypeState[3].ActivityState[7] = new PlayerActivityState { EnterTime = 31 };
        Compare(NewActivityService.ActivitySync, calendar,
            a => a.ActivityInfo[7].StateTimeStamps["entry"] = 20,
            a => a.ActivityTypeState[3].ActivityState[7].EnterTime = 0,
            a => a.ActivityInfo.Remove(7));
        var tasks = new DBTaskInfo();
        tasks.Infos[1] = new TaskInfo { TaskId = 1, CompleteNum = { 10 } };
        Compare(TaskService.TaskInfoSync, tasks,
            t => t.Infos[1].CompleteNum[0] = 4,
            t => t.CompleteTaskNum[1] = 1,
            t => t.Infos.Clear());
    }

    [Fact]
    public void OtherLoginSnapshotsPreserveIncrementsAndDeletion()
    {
        Compare(DailyActivityService.ActivitySync, new DBDailyActivityInfo { WeekActivity = 8 },
            d => d.WeekActivity = 0, d => d.ActivityData[3] = new(), d => d.ActivityData.Clear());
        Compare(LotteryService.LotterySync, new DBLotteryData(),
            d => d.LotteryPool[3] = new LotteryPoolData { FreeCount = 1 },
            d => d.LotteryPool[3].FreeCount = 0, d => d.LotteryPool.Clear());
        Compare(SeasonRefineService.SeasonRefineSync, new DBSeasonRefine(),
            d => d.EquipParts[3] = new(), d => d.EquipParts[3].RefineSlots[1] = new(), d => d.EquipParts.Clear());
    }
}
