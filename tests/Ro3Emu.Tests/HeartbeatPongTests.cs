using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Tests;

/// <summary>Heartbeat pongs must not wait behind role reservations or realm-wide guild maintenance (#792).</summary>
public sealed class HeartbeatPongTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("ro3pt:42")]
    [InlineData("")]
    public async Task PongEchoesThePingTagAndIncludesTheSceneClock(string tag)
    {
        await using var host = await SyntheticHost.StartAsync();
        await using var alice = await host.InWorldAsync("Alice");
        using var reply = alice.Inbox.Expect(e => e.IsGame(MsgId.Heartbeat));
        await alice.SendGameAsync(MsgId.Heartbeat, new Ping { StrDebugTag = tag });
        var pong = Pong.Parser.ParseFrom((await reply.WaitAsync(Wait)).Body);
        Assert.Equal(tag, pong.StrDebugTag);
        Assert.True(pong.ServerTimeMs > 0);
        Assert.Equal(pong.ServerTimeMs, pong.SceneServerTimeMs);
    }

    [Fact]
    public async Task PongAnswersWhileOwnRoleIsReserved()
    {
        await using var host = await SyntheticHost.StartAsync();
        await using var alice = await host.InWorldAsync("Alice");
        var loop = host.Service<GameLoop>();
        var owners = host.Service<OwnerRegistry>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = loop.InvokeAsync(() => owners.RunAsync("busy role",
            [ReservationKey.Role((long)alice.Self!.Uuid)], async () => { entered.SetResult(); await release.Task; }));
        try
        {
            await entered.Task.WaitAsync(Wait);
            await alice.HeartbeatAsync().WaitAsync(Wait);
            Assert.False(held.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await held.WaitAsync(Wait);
        }
    }

    [Fact]
    public async Task PongAnswersWhileGuildMaintenanceWaitsForBusyMember()
    {
        await using var host = await SyntheticHost.StartAsync();
        await using var alice = await host.InWorldAsync("Alice");
        await using var bob = await host.InWorldAsync("Bob");
        var loop = host.Service<GameLoop>();
        var owners = host.Service<OwnerRegistry>();
        var store = host.Service<GuildStore>();
        long bobId = (long)bob.Self!.Uuid;
        long guildId = 0;
        await loop.InvokeAsync(() =>
        {
            var guild = new GuildStore.State { Name = "BusyGuild", Status = (int)GuildStatus.Normal };
            guild.Members[bobId] = new GuildStore.Member { RoleId = bobId, Name = "Bob", Official = 1 };
            guild.Buildings[1] = 1;
            guild.BuildingEndTimes[1] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1;
            Assert.True(store.Save(guild));
            guildId = guild.Id;
            return Task.CompletedTask;
        });

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = loop.InvokeAsync(() => owners.RunAsync("busy member",
            [ReservationKey.Role(bobId)], async () => { entered.SetResult(); await release.Task; }));
        try
        {
            await entered.Task.WaitAsync(Wait);
            using var buildingDone = bob.Inbox.Expect(e => e.IsGame(GuildService.BaseChange)
                && GuildBaseInfoChangeNtf.Parser.ParseFrom(e.Body) is { Build.BuildingID: 1, Build.Level: 2 });
            await alice.HeartbeatAsync().WaitAsync(Wait);
            Assert.False(held.IsCompleted);
            Assert.Equal(1, store.Get(guildId)!.Buildings[1]);
            release.TrySetResult();
            await held.WaitAsync(Wait);
            await buildingDone.WaitAsync(Wait);
            Assert.Equal(2, store.Get(guildId)!.Buildings[1]);
            Assert.Equal(2, store.Get(guildId)!.Level);
        }
        finally
        {
            release.TrySetResult();
            await held.WaitAsync(Wait);
        }
    }
}
