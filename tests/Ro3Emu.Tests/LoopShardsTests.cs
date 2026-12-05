using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>Stage E1 accounting (LoopShards): placement, the running shard, and what counts as touching another loop.</summary>
public sealed class LoopShardsTests
{
    private static LoopShards Shards(GameLoop loop, int mapLoops) =>
        new(loop, Options.Create(new ServerOptions { Loops = { MapLoops = mapLoops } }));

    private static JsonElement Snapshot(LoopShards shards) => JsonSerializer.SerializeToElement(shards.Snapshot());

    [Fact]
    public void OffByDefaultAndThenEveryMapIsTheWorlds()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 0);
        Assert.False(shards.Enabled);
        Assert.Null(loop.Shards);
        Assert.Equal(LoopShards.World, shards.ShardOf(10));
        shards.TouchMap(10, "t");
        Assert.Equal(0, Snapshot(shards).GetProperty("touches").GetInt64());
    }

    [Fact]
    public async Task MapsGoToTheEmptiestLoopAndForeignTouchesAreCounted()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        Assert.Same(shards, loop.Shards);
        int[] placed = [shards.ShardOf(10), shards.ShardOf(20), shards.ShardOf(30), shards.ShardOf(10)];
        Assert.Equal([1, 2, 1, 1], placed);

        await shards.RunAsync(1, async () =>
        {
            await Task.Yield();
            shards.TouchMap(10, "t"); // its own map
            shards.TouchMap(20, "t"); // the other loop's
        });
        shards.TouchMap(30, "t"); // from the world loop
        using (shards.Enter(2)) shards.TouchMap(20, "t");
        Assert.Equal(LoopShards.World, shards.Current);

        var snapshot = Snapshot(shards);
        Assert.Equal(4, snapshot.GetProperty("touches").GetInt64());
        Assert.Equal(2, snapshot.GetProperty("violations").GetInt64());
        Assert.Equal([2, 1], snapshot.GetProperty("mapsPerShard").EnumerateArray().Select(x => x.GetInt32()));
        shards.Reset();
        Assert.Equal(0, Snapshot(shards).GetProperty("violations").GetInt64());
    }

    [Fact]
    public async Task QueuedWorkKeepsTheShardThatQueuedIt()
    {
        using var loop = new GameLoop(NullLogger<GameLoop>.Instance);
        var shards = Shards(loop, 2);
        int seen = -1;
        Func<Task>? bound = null;
        await shards.RunAsync(2, () =>
        {
            bound = shards.Bind(() => { seen = shards.Current; return Task.CompletedTask; });
            return Task.CompletedTask;
        });
        Assert.NotNull(bound);
        await bound(); // run later, from the world loop
        Assert.Equal(2, seen);
        // Unbound work (a ticker's post) stays as it is.
        var plain = () => Task.CompletedTask;
        Assert.Same(plain, shards.Bind(plain));
    }

    [Fact]
    public async Task ARunningServerCountsWithoutChangingWhatPlayersSee()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.Loops.MapLoops = 2);
        await using var alice = await server.InWorldAsync("Alice");
        await using var bob = await server.InWorldAsync("Bob");
        Assert.NotNull(server.Session(alice).Shards);

        using var http = Operator.Client(server.Http);
        var snapshot = await http.GetFromJsonAsync<JsonElement>("/ro3emu/metrics/shards");
        Assert.True(snapshot.GetProperty("enabled").GetBoolean());
        Assert.True(snapshot.GetProperty("touches").GetInt64() > 0);
        (await http.PostAsync("/ro3emu/metrics/reset", null)).EnsureSuccessStatusCode();
        Assert.Equal(0, (await http.GetFromJsonAsync<JsonElement>("/ro3emu/metrics/shards")).GetProperty("touches").GetInt64());
    }
}
