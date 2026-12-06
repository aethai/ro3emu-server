using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class CombatService
{
    /// <summary>Scheduled hit/end work in flight per map, kept by the loop of the map (stage E1.3).</summary>
    private readonly ShardLocal<Dictionary<long, int>> _pendingSceneWork;

    /// <summary>Scheduled hit/end work and suspended hit settlement pin their original public line.</summary>
    public bool HasPendingMapWork(RuntimeMapKey map) => _pendingSceneWork.ForMap(map.WorldScene).GetValueOrDefault(map.WorldScene) != 0;

    internal void ScheduleRuntime(long map, TimeSpan delay, Func<Task> callback)
    {
        // The table is taken once: the count drops on the map's own table even after a private map closed and was
        // unplaced (a second lookup would place it again).
        var pending = _pendingSceneWork.ForMap(map);
        pending[map] = pending.GetValueOrDefault(map) + 1;
        _loop.ScheduleRuntime(map, delay, async () =>
        {
            try { await callback(); }
            finally
            {
                if (--pending[map] == 0) pending.Remove(map);
            }
        });
    }

    internal static bool CurrentCastMap(GameSession session, ActiveSkillCast cast) => !cast.Cancelled
        && !session.SceneLoading && !session.WorldState.SceneRecoveryRequired && !session.Dead
        && session.Role?.Id == cast.OwnerId && session.WorldScene == cast.WorldScene
        && ReferenceEquals(session.Attachment, cast.Attachment) && cast.Attachment?.Cancelled != true
        && session.SceneGeneration == cast.SceneGeneration && (cast.SourceEligible?.Invoke() ?? true);
}
