using System.Text.Json;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

/// <summary>A monster no player shows skips its tick only while nothing is in progress for it (MonsterService.Dormant).</summary>
public sealed class MonsterDormancyTests
{
    [Fact]
    public async Task CheckingAnUnseenMonsterForRestDoesNotTouchSharedShardCounters()
    {
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.Loops.MapLoops = 2;
            o.Loops.Threads = false;
        });
        await using var bot = await host.InWorldAsync("Alice");
        await host.Service<GameLoop>().InvokeAsync(async () =>
        {
            var (monster, _) = await UnseenAsync(host, bot, t => t with { RoamDistance = 0 });
            var shards = host.Service<LoopShards>();
            Assert.True(shards.Enabled);
            Assert.Same(shards, monster.Shards);
            long Touches() => JsonSerializer.SerializeToElement(shards.Snapshot()).GetProperty("touches").GetInt64();
            long before = Touches();
            for (int i = 0; i < MapInstance.RestingTickEvery; i++)
                Assert.True(monster.Resting);
            Assert.Equal(before, Touches());
        });
    }

    [Fact]
    public async Task ReenteringAnEmptyMapWakesTheReturningMonsterOnTheFirstTick()
    {
        await using var host = await SyntheticHost.StartAsync();
        await using var bot = await host.InWorldAsync("Alice");
        await host.Service<GameLoop>().InvokeAsync(async () =>
        {
            var session = host.Service<SessionRegistry>().All().Single(s => s.Role?.Id == (long)bot.Self!.Uuid);
            var (monster, map) = await UnseenAsync(host, bot, t => t with { RoamDistance = 0, HealsOnReturn = true });
            var step = new GameTime(TimeSpan.Zero, TimeSpan.FromMilliseconds(50));
            await map.World.LeaveAsync(session);
            Assert.False(map.World.HasPlayers(monster.WorldScene));
            map.Tick(step);
            monster.Returning = true;
            monster.Hp = monster.Template.MaxHp / 2;
            map.Tick(step);
            Assert.True(monster.Returning);
            await map.World.JoinAsync(session);
            Assert.Contains(session, monster.Viewers);
            map.Tick(step);
            Assert.False(monster.Returning);
            Assert.Equal(monster.Template.MaxHp, monster.Hp);
        });
    }

    [Fact]
    public async Task CompanionWakesAnUnseenMonsterBetweenRoamPassesAndIsDroppedWhenGone()
    {
        await using var host = await SyntheticHost.StartAsync();
        await using var bot = await host.InWorldAsync("Alice");
        await host.Service<GameLoop>().InvokeAsync(async () =>
        {
            var (monster, map) = await UnseenAsync(host, bot, t => t with { SpeedCm = 0, RoamDistance = 0 });
            var ai = host.Service<MonsterService>();
            var step = new GameTime(TimeSpan.Zero, TimeSpan.FromMilliseconds(50));
            Assert.True(monster.Resting);
            map.Tick(step);
            var kit = new CompanionUnit.Kit(1, monster.Template, [], 0, 100, 100, 10, 10);
            CompanionUnit Ally() => new(kit, map.World, host.Service<CombatService>())
            {
                RuntimeMap = monster.RuntimeMap, Point = 1, X = monster.X, Z = monster.Z,
                HomeX = monster.X, HomeZ = monster.Z, Credit = () => null, Fell = _ => Task.CompletedTask,
            };
            var first = Ally();
            var next = Ally();
            ai.Engage(monster, first);
            ai.Engage(monster, next);
            Assert.Same(first, monster.CompanionTarget);
            Assert.False(monster.Resting);
            first.Removed = true;
            map.Tick(step);
            Assert.Null(monster.CompanionTarget);
            Assert.True(monster.Returning);
            map.Tick(step);
            Assert.True(monster.Resting);
            ai.Engage(monster, next);
            Assert.Same(next, monster.CompanionTarget);
            await map.World.RemoveUnitAsync(monster);
            Assert.Null(monster.CompanionTarget);
        });
    }

    [Fact]
    public async Task AnIdleMonsterNobodySeesOnlyMovesItsRoamClock()
    {
        await using var host = await SyntheticHost.StartAsync();
        await using var bot = await host.InWorldAsync("Alice");
        await host.Service<GameLoop>().InvokeAsync(async () =>
        {
            var (monster, map) = await UnseenAsync(host, bot, template => template with { RoamDistance = 5 });
            monster.NextRoamMs = 0;
            host.Service<MonsterService>().Tick(monster, map);
            Assert.True(monster.NextRoamMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Assert.False(monster.Moving);
        });
    }

    [Fact]
    public async Task AMonsterNobodySeesStillFinishesWhatItWasDoing()
    {
        await using var host = await SyntheticHost.StartAsync();
        await using var bot = await host.InWorldAsync("Alice");
        await host.Service<GameLoop>().InvokeAsync(async () =>
        {
            var (monster, map) = await UnseenAsync(host, bot, template => template with { RoamDistance = 0, HealsOnReturn = true });
            monster.Hp = monster.Template.MaxHp / 2;
            monster.Returning = true;
            host.Service<MonsterService>().Tick(monster, map);
            Assert.False(monster.Returning);
            Assert.Equal(monster.Template.MaxHp, monster.Hp);
        });
    }

    [Fact]
    public async Task AMapNobodyIsOnRestsUntilAUnitIsAdded()
    {
        await using var host = await SyntheticHost.StartAsync();
        await using var bot = await host.InWorldAsync("Alice");
        await host.Service<GameLoop>().InvokeAsync(async () =>
        {
            var session = host.Service<SessionRegistry>().All().Single(s => s.Role?.Id == (long)bot.Self!.Uuid);
            var monsters = host.Service<MonsterService>();
            var room = RuntimeMapKey.Private(session.SceneEntry, (1L << 40) + 7); // a room no player is in
            var origin = session.Position;
            var template = monsters.Template(16320001)! with { RoamDistance = 0, HealsOnReturn = true };
            var at = new MapPoint(origin.X, origin.Y, origin.Z, 0);
            var resting = await monsters.SpawnSingleAsync(room, 16320001, at, customTemplate: template);
            var map = host.Service<World>().Map(resting!.WorldScene);
            var time = new GameTime(TimeSpan.Zero, TimeSpan.FromMilliseconds(50));
            map.Tick(time); // the pass that finds every unit at rest
            resting.Hp = template.MaxHp / 2;
            resting.Returning = true;
            map.Tick(time);
            Assert.True(resting.Returning); // skipped: the map waits for its next pass
            Assert.NotNull(await monsters.SpawnSingleAsync(room, 16320001, at, customTemplate: template));
            map.Tick(time);
            Assert.False(resting.Returning);
            Assert.Equal(template.MaxHp, resting.Hp);
        });
    }

    private static async Task<(MonsterUnit Monster, MapInstance Map)> UnseenAsync(SyntheticHost host, Ro3Emu.Bot.BotClient bot,
        Func<MonsterTemplate, MonsterTemplate> shape)
    {
        var session = host.Service<SessionRegistry>().All().Single(s => s.Role?.Id == (long)bot.Self!.Uuid);
        var monsters = host.Service<MonsterService>();
        var origin = session.Position;
        var monster = await monsters.SpawnSingleAsync(session.SceneEntry, 16320001,
            new MapPoint(origin.X, origin.Y, origin.Z, 0), session.InstanceId, customTemplate: shape(monsters.Template(16320001)!));
        Assert.NotNull(monster);
        foreach (var viewer in monster.Viewers) viewer.VisibleUnits.Remove(monster);
        monster.Viewers.Clear();
        return (monster, host.Service<World>().Map(monster.WorldScene));
    }
}
