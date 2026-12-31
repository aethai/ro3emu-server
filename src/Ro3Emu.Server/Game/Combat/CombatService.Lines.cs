using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class CombatService
{
    /// <summary>Scheduled hit/end work in flight per map, kept by the loop of the map (stage E1.3).</summary>
    private readonly ShardLocal<Dictionary<long, int>> _pendingSceneWork;

    /// <summary>Scheduled hit/end work and suspended hit settlement pin their original public line.</summary>
    public bool HasPendingMapWork(RuntimeMapKey map) => _pendingSceneWork.ForMap(map.WorldScene).GetValueOrDefault(map.WorldScene) != 0;

    internal void ScheduleRuntime(long map, TimeSpan delay, Func<Task> callback, string? operation = null)
    {
        // Keep the original table. Looking it up after a private map closed would place that map again.
        var pending = _pendingSceneWork.ForMap(map);
        pending[map] = pending.GetValueOrDefault(map) + 1;
        _loop.ScheduleRuntime(map, delay, async () =>
        {
            try
            {
                _loop.IdentifyCombatTimer(map, callback, operation);
                await callback();
            }
            finally { if (--pending[map] == 0) pending.Remove(map); }
        });
    }

    internal static bool CurrentCastMap(GameSession session, ActiveSkillCast cast) => !cast.Cancelled
        && !session.SceneLoading && !session.WorldState.SceneRecoveryRequired && !session.Dead
        && session.Role?.Id == cast.OwnerId && session.WorldScene == cast.WorldScene
        && ReferenceEquals(session.Attachment, cast.Attachment) && cast.Attachment?.Cancelled != true
        && session.SceneGeneration == cast.SceneGeneration && (cast.SourceEligible?.Invoke() ?? true);
}
