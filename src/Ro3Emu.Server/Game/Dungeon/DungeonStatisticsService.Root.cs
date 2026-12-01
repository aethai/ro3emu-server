namespace Ro3Emu.Server.Game;

/// <summary>
/// Dungeon statistics: the live run's counters, the stored history and the result panels (30110-30132). Split from
/// <see cref="RaidTrialsService"/>; <see cref="DungeonService"/> fronts it.
/// </summary>
public sealed partial class DungeonStatisticsService(DungeonService dungeons)
{
    private const uint BaseInfo = DungeonService.BaseInfo;

    private GameLoop _loop => dungeons.Loop;
    private Task SaveAsync(GameSession s, DungeonService.State state) => dungeons.SaveAsync(s, state);
    private DungeonService.State CurrentState(DungeonService.State previous) => dungeons.CurrentState(previous);
}
