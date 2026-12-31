using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>The last-sent AUTO_SYNC datasets: the large ones kept serialized, the rest as objects.</summary>
public sealed class SyncedViewsTests
{
    [Fact]
    public void PackedSkillUpdatesMatchFullDiffAcrossResizesPlanChangesAndStaleHints()
    {
        const uint id = SkillService.SkillDataSync;
        var views = new SyncedViews();
        var live = new DBSkillData { MaxPlanCount = 3, SkillList = { 11, 12 } };
        live.SkillAssignPlans.Add(new SkillPlan { SkillAssigns = { [11] = new SkillData { SkillId = 11, SkillLevel = 1 } } });
        var before = live.Clone();
        views[id] = live;
        long version = 0;
        void Check(DBSkillData? hint = null)
        {
            var expected = AutoSync.Changes(before, live, ++version);
            var delta = views.Advance(id, live, version, hint);
            Assert.Equal(expected?.ToByteArray(), delta?.ToByteArray());
            Assert.True(views.Same(id, live));
            before = live.Clone();
        }
        Check();
        live.SkillWheel = new SkillWheel { WhellSkills = { [1] = new SkillWheelSlot { SkillConfigId = 1101 } } };
        Check();
        live.SkillCdData = ByteString.CopyFrom(new byte[8192]);
        Check();
        var stale = before;
        live.SkillCdData = ByteString.CopyFromUtf8("small");
        Check();
        live.SkillWheel = null;
        Check(stale);
        live.SkillAssignPlans.Add(new SkillPlan());
        Check(); // the previous prefix is still identical, but a second plan follows
        live.SkillAssignPlans[0].SkillAssigns[11].SkillLevel++;
        Check();
        live.SkillAssignPlans.RemoveAt(1);
        Check();
        live.SkillCdData = ByteString.Empty;
        Check();
        Assert.Equal(before, views[id]);
        live.SkillList.Clear();
        live.SkillAssignPlans.Clear();
        live.MaxPlanCount = 0;
        Check();
        Assert.Equal(before, views[id]);
        Assert.Equal(8192, stale.SkillCdData.Length);
    }

    [Fact]
    public void ParagonExpOnlyMatchesFullTreeDiffAndRebuildsAfterEditsOrInvalidation()
    {
        const uint id = ParagonService.Sync;
        var fast = new SyncedViews();
        var reference = new SyncedViews();
        var stored = new DBParagonLevel();
        stored.Runegroup[1] = new ParagonLevelRune { Points = 1 };
        int builds = 0;
        long version = 0;
        void Check(int level, long exp, int expectedBuilds, int day = 1)
        {
            var view = stored.Clone();
            view.Lv = level;
            view.Exp = exp;
            view.ExtraAdd = day == 1 ? 0 : 2000;
            view.ActiveGroup[1] = 1;
            view.Runegroup[2] = new ParagonLevelRune { Rune = new ItemBaseInfo() };
            var expected = reference.Advance(id, view, ++version);
            var actual = fast.AdvanceParagon(stored, level, day, exp, version, () => { builds++; return view.Clone(); });
            Assert.Equal(expectedBuilds, builds);
            Assert.Equal(expected?.ToByteArray(), actual?.ToByteArray());
            Assert.True(fast.Same(id, view));
            Assert.Equal(view, fast[id]);
        }
        Check(1, 0, 1);
        Check(1, 50, 1);
        Check(1, 50, 1);
        Check(1, 0, 1);
        Check(1, 10, 1);
        Check(2, 0, 2);
        stored.Runegroup[1].Points = 2; // an in-place edit must not reuse the old view
        Check(2, 30, 3);
        Check(2, 40, 3);
        fast.Remove(id);
        reference.Remove(id);
        Check(2, 40, 4);
        fast.Clear();
        reference.Clear();
        Check(2, 50, 5);
        fast[id] = reference[id] = new DBParagonLevel();
        Check(2, 50, 6);
        Check(2, 50, 7, day: 2);
        Check(2, 60, 7, day: 2);
    }

    [Fact]
    public void APackedDatasetIsKeptAsBytesAndReadBackEqual()
    {
        var views = new SyncedViews();
        var sent = new DBParagonLevel { Lv = 3, Exp = 40 };
        sent.ActiveGroup[1] = 2;
        views[ParagonService.Sync] = sent;
        sent.Lv = 9; // a later change of the sent object is not what the client got
        var read = Assert.IsType<DBParagonLevel>(views.GetValueOrDefault(ParagonService.Sync));
        Assert.Equal(3, read.Lv);
        Assert.Equal(2, read.ActiveGroup[1]);
        Assert.Same(read, views[ParagonService.Sync]); // parsed once for the reads of one sync
        Assert.True(views.Same(ParagonService.Sync, read));
        Assert.False(views.Same(ParagonService.Sync, sent));
    }

    [Fact]
    public void ANewTalentSyncKeepsNoReferenceToLivePlanNodes()
    {
        var views = new SyncedViews();
        var live = new DBSeasonTalent();
        live.Plan[0] = new SeasonTalentPlan();
        var node = new DBSeasonTalentNode { TalentId = 42, CurrentLevel = 1 };
        live.Plan[0].TalentNodes[42] = node;
        const uint id = SeasonTalentService.TalentSync;
        Assert.NotNull(views.Advance(id, live, 1));
        node.CurrentLevel = 2;
        Assert.False(views.Same(id, live));
        Assert.Equal(1, Assert.IsType<DBSeasonTalent>(views[id]).Plan[0].TalentNodes[42].CurrentLevel);
        Assert.NotNull(views.Advance(id, live, 2));
        node.CurrentLevel = 3;
        Assert.Equal(2, Assert.IsType<DBSeasonTalent>(views[id]).Plan[0].TalentNodes[42].CurrentLevel);
    }

    [Fact]
    public void WritingOrRemovingADatasetDropsItsParsedCopy()
    {
        var views = new SyncedViews();
        views[ParagonService.Sync] = new DBParagonLevel { Lv = 1 };
        var first = views[ParagonService.Sync];
        views[ParagonService.Sync] = new DBParagonLevel { Lv = 2 };
        Assert.Equal(2, ((DBParagonLevel)views[ParagonService.Sync]).Lv);
        Assert.NotSame(first, views[ParagonService.Sync]);
        Assert.True(views.Remove(ParagonService.Sync));
        Assert.False(views.ContainsKey(ParagonService.Sync));
        Assert.Null(views.GetValueOrDefault(ParagonService.Sync));
        Assert.False(views.Remove(ParagonService.Sync));
    }

    [Fact]
    public void AnOrdinaryDatasetIsKeptAsTheObjectSent()
    {
        var views = new SyncedViews();
        var info = new FunctionOpenInfo();
        views[FunctionService.FunctionOpenSync] = info;
        Assert.Same(info, views[FunctionService.FunctionOpenSync]);
        Assert.True(views.TryGetValue(FunctionService.FunctionOpenSync, out var read) && read == info);
        views.Clear();
        Assert.False(views.ContainsKey(FunctionService.FunctionOpenSync));
    }
}
