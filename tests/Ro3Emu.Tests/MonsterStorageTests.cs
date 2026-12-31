using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

public sealed class MonsterStorageTests
{
    private static MonsterUnit Spawn(long uid)
    {
        var point = new SpawnPoint(-1, 0, 0, 0, 0, 10001);
        return new MonsterUnit
        {
            Uid = uid, Home = point, Group = new SpawnGroup(-1, false, 1, 0, [], [point]),
            Template = new MonsterTemplate(10001, 1, 10, 0, 1, 1, 0, 0, 1, 0, 0, 100, 1, 1, 1, 1,
                false, 0, 1000, 5, 10, 0, 1000, 0.1f, 1000, 1, 500),
        };
    }

    [Fact]
    public void FirstReadersShareCollectionsOnlyWithinTheSameMonster()
    {
        var first = Spawn(1);
        var second = Spawn(2);
        var reads = Enumerable.Range(0, 16).AsParallel().Select(_ =>
            (first.Attackers, first.ThreatTable, first.BossSkillCds, first.CustomData)).ToArray();
        foreach (var read in reads)
        {
            Assert.Same(first.Attackers, read.Attackers);
            Assert.Same(first.ThreatTable, read.ThreatTable);
            Assert.Same(first.BossSkillCds, read.BossSkillCds);
            Assert.Same(first.CustomData, read.CustomData);
        }
        Assert.NotSame(first.Attackers, second.Attackers);
        Assert.NotSame(first.ThreatTable, second.ThreatTable);
        Assert.NotSame(first.BossSkillCds, second.BossSkillCds);
        Assert.NotSame(first.CustomData, second.CustomData);
    }

    [Fact]
    public void SnapshotsSeeLaterAdditionsAndOwnTheirCustomData()
    {
        var monster = Spawn(1);
        Assert.Empty(monster.Entity().CustomDatas);
        monster.CustomData.Add(new Romsg.CustomData { Id = 7 });
        var snapshot = monster.Entity();
        monster.CustomData[0].Id = 8;
        monster.CustomData.Clear();
        Assert.Equal(7, Assert.Single(snapshot.CustomDatas).Id);
        Assert.Empty(monster.Entity().CustomDatas);
    }
}
