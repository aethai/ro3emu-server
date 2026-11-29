using Microsoft.Extensions.Logging.Abstractions;
using Romsg;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>A map no player is on rests (a pass once a second) unless a unit on it still has work to do (#667).</summary>
public sealed class MapRestingTests
{
    private sealed class Sink : IAoiSink
    {
        public Task EnterAsync(GameSession viewer, GameSession subject) => Task.CompletedTask;
        public Task MoveAsync(GameSession viewer, GameSession subject, WalkReq walk) => Task.CompletedTask;
        public Task TurnAsync(GameSession viewer, GameSession subject, float face) => Task.CompletedTask;
        public Task LeaveAsync(GameSession viewer, GameSession subject) => Task.CompletedTask;
        public Task UnitsChangedAsync(GameSession viewer, IReadOnlyList<WorldUnit> entered, IReadOnlyList<long> left) => Task.CompletedTask;
        public Task UnitMoveAsync(GameSession viewer, MovementChangeNtf movement) => Task.CompletedTask;
    }

    /// <summary>A node, a stall or a chest: no tick of its own.</summary>
    private sealed class IdleUnit : WorldUnit
    {
        public override EntityBase Entity() => new();
    }

    /// <summary>Stands in for a dormant monster: rests, counts the passes it gets.</summary>
    private sealed class CountingUnit(bool resting) : WorldUnit
    {
        public int Ticks { get; private set; }
        public override EntityBase Entity() => new();
        public override void Tick(MapInstance map, GameTime time) => Ticks++;
        internal override bool Resting => resting;
    }

    private static int PassesOver(int ticks, params WorldUnit[] others)
    {
        var world = new World(new Sink(), new GameLoop(NullLogger<GameLoop>.Instance), NullLogger<World>.Instance);
        var map = world.Map(10111);
        var counted = new CountingUnit(resting: true);
        map.Add(counted);
        foreach (var unit in others) map.Add(unit);
        for (int i = 0; i < ticks; i++) map.Tick(new GameTime(TimeSpan.FromMilliseconds(50 * i), TimeSpan.FromMilliseconds(50)));
        return counted.Ticks;
    }

    [Fact]
    public void AnEmptyMapWithOnlyIdleUnitsBesidesItsMonstersRests()
    {
        // 60 ticks (3 s): the first pass, then one a second.
        Assert.InRange(PassesOver(60, new IdleUnit(), new IdleUnit()), 3, 4);
    }

    [Fact]
    public void AUnitThatStillWorksKeepsItsMapTicking()
    {
        Assert.Equal(60, PassesOver(60, new CountingUnit(resting: false)));
    }
}
