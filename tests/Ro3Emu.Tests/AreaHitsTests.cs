using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

public sealed class AreaHitsTests
{
    private static readonly SpawnPoint Point = new(-1, 0, 0, 0, 0, 10001);

    private static MonsterUnit Unit(long uid) => new()
    {
        Uid = uid,
        Group = new SpawnGroup(-1, false, 1, 0, [], [Point]), Home = Point,
        Template = new MonsterTemplate(10001, 1, 10, 0, 1, 1, 0, 0, 1, 0, 0, 100, 1, 1, 1, 1,
            false, 0, 1000, 5, 10, 0, 1000, 0.1f, 1000, 1, 500),
    };

    [Fact]
    public void NearestKeepsTheStableDistanceThenUidOrder()
    {
        var hits = new AreaHits(_ => true);
        MonsterUnit far = Unit(1), tiedLow = Unit(2), tiedHigh = Unit(3), first = Unit(4), second = Unit(4);
        hits.Add(5, far);
        hits.Add(2, tiedHigh);
        hits.Add(2, tiedLow);
        hits.Add(1, first);
        hits.Add(1, second); // same distance and uid: the order found
        Assert.Equal([first, second, tiedLow, tiedHigh], hits.Nearest(4));
        Assert.Empty(hits.Nearest(0));
        Assert.Empty(hits.Nearest(-1));
    }

    [Fact]
    public void EachRaceIsReadOnce()
    {
        var asked = new List<int>();
        var hits = new AreaHits(race => { asked.Add(race); return race % 2 == 0; });
        foreach (int race in new[] { 2, 3, 2, 3, 0, 64, 64, -1 }) Assert.Equal(race % 2 == 0, hits.Hostile(race));
        Assert.Equal([2, 3, 0, 64, 64, -1], asked); // races 0..63 once per cast, any other each time
    }
}
