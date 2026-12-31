using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Maps;

/// <summary>
/// One map's AOI (stage E1.3): its players, their grid and its dispatch, found with one lookup. Membership is chosen
/// under World's lock while the writes await sockets, so a map serializes its player and pet transitions across both
/// phases: a lineup refresh cannot send a pet before a simultaneous owner's 31037 enter. Maps share no AOI edges (each
/// view is built from its own grid), so a slow send on one map does not hold the moves of every other map.
/// </summary>
internal sealed class SceneAoi(long worldScene)
{
    public readonly long WorldScene = worldScene;
    /// <summary>The players who joined the map, in join order (World.PlayersIn).</summary>
    public readonly List<GameSession> Members = [];
    /// <summary>The players indexed on the map by grid cell (World.CellSize).</summary>
    public readonly Dictionary<(int X, int Z), List<GameSession>> Grid = [];
    public readonly SemaphoreSlim Gate = new(1, 1);
    // MoveCoreAsync runs only under its map's gate (not reentrant), so its per-walk lists are reused (they were 238 MB a
    // minute of garbage at 500 players).
    public readonly List<(GameSession Viewer, GameSession Subject, World.Change Kind)> MoveWork = [];
    public readonly List<GameSession> MoveEdges = [], MoveMovers = [];

    // Both Join and Move hold this scene's Gate until the grouped unit notification completes.
    // Only the private work buffers can be reused. The sink and enter callbacks own their lists.
    private readonly HashSet<WorldUnit> _seen = [];
    public readonly List<(WorldUnit Unit, int Order)> Candidates = [];

    public void CollectCandidates(MapInstance map, GameSession player, float radius)
    {
        foreach (var unit in map.Near(player.Position.X, player.Position.Z, radius)) Include(unit);
        foreach (var unit in player.VisibleUnits) Include(unit);
        foreach (var unit in map.Far) Include(unit);
        // Preserve the stable OrderBy(Uid) gate order even for two different objects with the same uid.
        Candidates.Sort(static (a, b) =>
        {
            int byUid = a.Unit.Uid.CompareTo(b.Unit.Uid);
            return byUid != 0 ? byUid : a.Order.CompareTo(b.Order);
        });
    }

    private void Include(WorldUnit unit)
    {
        if (_seen.Add(unit)) Candidates.Add((unit, Candidates.Count));
    }

    public void ForgetCandidates()
    {
        _seen.Clear();
        Candidates.Clear();
    }

    /// <summary>After a walk: the lists keep their capacity but no session (a quiet map would hold its last walkers).</summary>
    public void ForgetMoveWork()
    {
        MoveWork.Clear();
        MoveEdges.Clear();
        MoveMovers.Clear();
    }
}

public sealed partial class World
{
    /// <summary>The gates one operation holds: its map's, and on a join also the map it was indexed on before.</summary>
    private readonly struct DispatchHold(SceneAoi dispatch, SceneAoi? other)
    {
        public SceneAoi Dispatch => dispatch;

        public void Release()
        {
            other?.Gate.Release();
            dispatch.Gate.Release();
        }
    }

    private SceneAoi AoiLocked(long scene)
    {
        if (!_aoi.TryGetValue(scene, out var aoi)) _aoi[scene] = aoi = new SceneAoi(scene);
        return aoi;
    }

    /// <summary>The map a session's AOI lives on: the one it is indexed on, else the one it is in or heading to.</summary>
    private static long SceneOfLocked(GameSession session) => session.AoiIndexed?.WorldScene ?? session.WorldScene;

    /// <summary>
    /// Wait for the session's map. A join also takes the map it was indexed on, since it removes the old edges there;
    /// two gates are always taken in scene order. When the session moved, or the map's AOI was dropped while waiting,
    /// the gates are given back and taken again.
    /// </summary>
    private async Task<DispatchHold> HoldAsync(GameSession session, bool joining = false)
    {
        while (true)
        {
            long here, there;
            SceneAoi own;
            SceneAoi? old;
            lock (_sync)
            {
                here = SceneOfLocked(session);
                there = joining ? session.WorldScene : here;
                own = AoiLocked(there);
                old = here == there ? null : AoiLocked(here);
            }
            var (first, second) = old == null || there < here ? (own, old) : (old, own);
            await first.Gate.WaitAsync();
            if (second != null) await second.Gate.WaitAsync();
            var hold = new DispatchHold(own, old);
            bool same;
            lock (_sync)
                same = SceneOfLocked(session) == here && (!joining || session.WorldScene == there)
                    && _aoi.GetValueOrDefault(there) == own && (old == null || _aoi.GetValueOrDefault(here) == old);
            if (same) return hold;
            hold.Release();
        }
    }

    /// <summary>Wait for one map's dispatch (the rebalancing pass).</summary>
    private async Task<DispatchHold> HoldSceneAsync(long scene)
    {
        while (true)
        {
            SceneAoi aoi;
            lock (_sync) aoi = AoiLocked(scene);
            await aoi.Gate.WaitAsync();
            bool same;
            lock (_sync) same = _aoi.GetValueOrDefault(scene) == aoi;
            if (same) return new DispatchHold(aoi, null);
            aoi.Gate.Release();
        }
    }

    /// <summary>A removed instance drops its AOI unless an operation holds its gate (it is then kept; harmless: the
    /// instance id is never reused). Its players are gone already (TryRemoveInstance).</summary>
    private void ForgetAoiLocked(long scene)
    {
        if (_aoi.TryGetValue(scene, out var aoi) && aoi.Members.Count == 0 && aoi.Gate.CurrentCount == 1) _aoi.Remove(scene);
    }
}
