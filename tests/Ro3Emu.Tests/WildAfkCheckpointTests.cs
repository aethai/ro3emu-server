using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Game.Persistence;

namespace Ro3Emu.Tests;

/// <summary>
/// Every Bonus Time test again with field kills deferred to the role's checkpoint (stage C3), plus what only that mode
/// has: a deferred kill's record (its count and the running clock) reaches SQL with the checkpoint, and with logging out.
/// </summary>
public sealed class WildAfkCheckpointTests : WildAfkTests
{
    protected override bool Checkpoint => true;

    [ClientDataFact]
    public async Task ADeferredKillsClockAndCountReachSqlWithTheCheckpoint()
    {
        await using var bot = await InWorld();
        var (lazy, role, kills, seconds) = await DeferredKill(bot);

        await Barrier(bot);
        var stored = StoredAfk(role).Info;
        Assert.Equal(kills + 1, stored.TodayKillCount);
        Assert.True(stored.HighMultiplierTimeSeconds < seconds, "the checkpoint did not write the running clock");
        Assert.False(await State(bot, s => s.FieldGains?.Dirty == true || lazy.IsDirty(s)));
    }

    [ClientDataFact]
    public async Task LoggingOutWritesADeferredKillsClock()
    {
        await using var bot = await InWorld();
        var (_, role, kills, seconds) = await DeferredKill(bot);

        // The role's cleanup writes the journal (its field-checkpoint step) before WildAfkService.Leave.
        await bot.SendGameAsync(MsgId.Logout, new LogoutReq());
        await Next(bot, MsgId.Logout, LogoutResp.Parser);
        var stored = StoredAfk(role).Info;
        Assert.Equal(kills + 1, stored.TodayKillCount);
        Assert.True(stored.HighMultiplierTimeSeconds < seconds, "leaving did not write the running clock");
    }

    /// <summary>A running, lazily dirty clock and one ordinary kill (Zeny only, no Exploration Note) that is deferred:
    /// SQL still holds the count and the clock from before it.</summary>
    private async Task<(WildAfkPersistence Lazy, long Role, long Kills, long Seconds)> DeferredKill(BotClient bot)
    {
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Barrier(bot);
        var lazy = Service<WildAfkPersistence>();
        lazy.Interval = TimeSpan.FromHours(1);
        long role = (long)bot.Self!.Uuid;
        await RunningClock(bot);
        await LazilyDirtyClock(bot, lazy);
        var before = StoredAfk(role).Info;

        var rewards = Service<RewardService>();
        var (resolve, notes) = (rewards.ResolveKillForTest, rewards.ExplorationNotes);
        rewards.ResolveKillForTest = (_, _) => ([(500, 5)], 10, 0); // plain: no new bag row, no level up
        rewards.ExplorationNotes = null; // a note is written on its own
        try { await KillRecorded(bot); }
        finally { (rewards.ResolveKillForTest, rewards.ExplorationNotes) = (resolve, notes); }

        Assert.True(await State(bot, s => s.FieldGains is { Dirty: true } journal && journal.Parts.ContainsKey("wild_afk")));
        var unwritten = StoredAfk(role).Info;
        Assert.Equal(before.TodayKillCount, unwritten.TodayKillCount);
        Assert.Equal(before.HighMultiplierTimeSeconds, unwritten.HighMultiplierTimeSeconds);
        return (lazy, role, before.TodayKillCount, before.HighMultiplierTimeSeconds);
    }
}
