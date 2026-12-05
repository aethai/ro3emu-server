using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public partial class WildAfkTests
{
    /// <summary>
    /// 30016 out of a field with Bonus Time running: leaving the field settles the clock, and a whole minute crossed
    /// there refreshes the quests (the [106901] daily rows). The teleport must not still hold the quest gate it used to
    /// find the destination, or that refresh waits on it forever and the role never moves.
    /// </summary>
    [ClientDataFact]
    public async Task ATaskTrackTeleportOutOfAFieldWithBonusTimeRunningArrives()
    {
        const int City = 10100, CityTrackQuest = 3001; // TaskConfig 3001 _kTrack: 142 to 10100 point 905
        await using var bot = await InWorld();
        await Eligible(bot);
        await Warp(bot, 10111);
        await Auto(bot, true);
        await Kill(bot);
        await Gm(bot, $"!quest accept {CityTrackQuest}");
        await OnOwnedLoop(bot, "AFK minute fixture", _ =>
        {
            var s = Session(bot).Activities.WildAfk!;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            s.ConsumedTodaySeconds = 59;
            s.Info.HighMultiplierTimeSeconds = 3000; s.Info.IsSuspended = false;
            s.LastKillAtMs = now; s.AccountedAtMs = now - 2000; s.RemainderMs = 0;
            return Task.CompletedTask;
        });

        await bot.SendGameAsync(TaskService.TaskTrackTeleport, new TaskTrackTeleportReq { TaskId = CityTrackQuest });
        Assert.Equal(City, (await Next(bot, MsgId.SwitchSceneLine, SwitchSceneLineResp.Parser)).SceneEntry);
        await bot.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = City });
        Assert.Equal(0, (await Next(bot, MsgId.SceneLoaded, SceneLoadedResp.Parser)).Result);
        Assert.True(await State(bot, s => s.Activities.WildAfk!.ConsumedTodaySeconds) >= 60);
    }
}
