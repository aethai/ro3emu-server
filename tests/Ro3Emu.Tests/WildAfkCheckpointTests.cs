using Ro3Emu.Bot;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>
/// Every Bonus Time test again with field kills deferred to the role's checkpoint (stage C3), plus what only that mode
/// has: a deferred kill's clock and count reach SQL with the checkpoint, and with the role's leaving.
/// </summary>
public sealed class WildAfkCheckpointTests : WildAfkTests
{
    protected override bool Checkpoint => true;

    [ClientDataFact]
    public async Task ADeferredKillsClockAndCountReachSqlWithTheCheckpoint()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Barrier(bot);
        long role = (long)bot.Self!.Uuid;
        long kills = StoredAfk(role).Info.TodayKillCount;

        await KillRecorded(bot);
        // A kill with a drop that is not plain writes on its own; an ordinary one waits for the checkpoint.
        if (await State(bot, s => s.FieldGains?.Parts.ContainsKey("wild_afk") == true))
            Assert.Equal(kills, StoredAfk(role).Info.TodayKillCount);
        await Barrier(bot);
        Assert.Equal(kills + 1, StoredAfk(role).Info.TodayKillCount);
        Assert.False(await State(bot, s => s.FieldGains?.Dirty == true));
    }

    [ClientDataFact]
    public async Task LeavingWritesADeferredKillsClock()
    {
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Barrier(bot);
        long role = (long)bot.Self!.Uuid;
        long kills = StoredAfk(role).Info.TodayKillCount;

        await KillRecorded(bot);
        var session = Session(bot);
        // The role's cleanup (as on a disconnect): its field-checkpoint step writes the journal before WildAfkService.Leave.
        await OnLoop(() => Service<RoleSessionService>().OnDisconnectedAsync(session));
        Assert.Equal(kills + 1, StoredAfk(role).Info.TodayKillCount);
    }

    /// <summary>The character gate's barrier writes a dirty journal.</summary>
    private Task Barrier(BotClient bot)
    {
        var session = Session(bot);
        return OnLoop(async () => { using var held = await CharacterService.LockAsync(session); });
    }
}
