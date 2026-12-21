using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Maps;

public sealed partial class World
{
    /// <summary>Directed gameplay visibility, in addition to distance/cap. A null policy preserves ordinary AOI.</summary>
    internal Func<GameSession, GameSession, bool>? CanObserve { get; set; }
    /// <summary>A session with no client (GameSession.ReceivesMessages false) is seen by players but never sees them: it
    /// would only hold AOI edges and swaps that nobody renders.</summary>
    private bool Observable(GameSession viewer, GameSession subject) =>
        viewer.ReceivesMessages && CanObserve?.Invoke(viewer, subject) != false;

    internal async Task RefreshVisibilityAsync(GameSession changed)
    {
        TouchIndexed(changed);
        var hold = await HoldAsync(changed);
        try
        {
            var leaves = new List<(GameSession Viewer, GameSession Subject)>();
            var enters = new List<(GameSession Viewer, GameSession Subject)>();
            lock (_sync)
            {
                if (changed.AoiIndexed == null) return;
                var viewers = NearLocked(changed.WorldScene, changed.Position.X, changed.Position.Z)
                    .Concat(changed.Observers).Append(changed).Distinct().ToArray();
                foreach (var viewer in viewers)
                {
                    foreach (var subject in viewer.Visible.Where(p => !Observable(viewer, p)).ToArray())
                    { Unsee(viewer, subject); leaves.Add((viewer, subject)); }
                    foreach (var subject in RefillLocked(viewer)) enters.Add((viewer, subject));
                }
            }
            foreach (var (viewer, subject) in leaves) await LeavePlayerAsync(viewer, subject);
            foreach (var (viewer, subject) in enters) await EnterPlayerAsync(viewer, subject);
        }
        finally { hold.Release(); }
    }

    /// <summary>Re-announces <paramref name="subject"/> to its current viewers (leave then enter) so their client
    /// reloads fields that only travel in <see cref="Romsg.EntityBase"/> (such as <c>guildId</c>).</summary>
    internal async Task ReshowPlayerAsync(GameSession subject)
    {
        TouchIndexed(subject);
        var hold = await HoldAsync(subject);
        try
        {
            GameSession[] viewers;
            lock (_sync)
            {
                if (subject.AoiIndexed == null || subject.Observers.Count == 0) return;
                viewers = [.. subject.Observers];
            }
            foreach (var viewer in viewers)
            {
                await LeavePlayerAsync(viewer, subject);
                await EnterPlayerAsync(viewer, subject);
            }
        }
        finally { hold.Release(); }
    }
}

/// <summary>One session's new place on its map, and the walk it is in the middle of (null: standing).</summary>
public readonly record struct Restage(GameSession Session, MapPoint At, float? WalkDir);

public sealed partial class World
{
    /// <summary>
    /// Puts sessions that nobody sees in new places on their map (the solo world's bots, as a map wakes before a player
    /// arrives): their positions and walking state change and the AOI grid follows. Nothing is sent and nothing is written.
    /// A session somebody can see, or a map with a player on it, is left as it is. Returns the sessions placed.
    /// </summary>
    public async Task<HashSet<GameSession>> RestageUnobservedAsync(long worldScene, IReadOnlyList<Restage> moves)
    {
        var placed = new HashSet<GameSession>();
        if (moves.Count == 0) return placed;
        loop.Shards?.TouchMap(worldScene, "world");
        var hold = await HoldSceneAsync(worldScene);
        try
        {
            lock (_sync)
            {
                if (_aoi.TryGetValue(worldScene, out var aoi) && aoi.Members.Exists(member => member.ReceivesMessages)) return placed;
                foreach (var (session, at, dir) in moves)
                {
                    if (session.WorldScene != worldScene || session.Observers.Count != 0 || session.AoiIndexed?.WorldScene != worldScene) continue;
                    session.Position = new Vec3 { X = at.X, Y = at.Y, Z = at.Z };
                    session.Face = at.Face;
                    var state = session.WorldState;
                    state.PreviousPosition = session.Position.Clone(); // the next walk starts here, not from a jump
                    state.Walking = dir != null;
                    state.LastWalkUtc = session.UtcNow; // as SceneService.TeleportInMapAsync does
                    if (dir is { } heading) state.WalkDir = heading;
                    Index(session);
                    placed.Add(session);
                }
            }
            return placed;
        }
        finally { hold.Release(); }
    }

    /// <summary>
    /// The first half of building a unit anew on its viewers' screens: each client drops its copy, with the effects bound to
    /// it, while the server keeps the unit in view. <see cref="ShowAgainAsync"/> gives it back.
    /// </summary>
    internal async Task<IReadOnlyList<GameSession>> HideFromViewersAsync(WorldUnit unit)
    {
        loop.Shards?.TouchMap(unit.WorldScene, "world");
        await unit.PresentationGate.WaitAsync();
        try
        {
            if (unit.Removed) return [];
            GameSession[] viewers = [.. unit.Viewers];
            foreach (var player in viewers) await Safe(player, () => sink.UnitsChangedAsync(player, [], [unit.Uid]));
            return viewers;
        }
        finally { unit.PresentationGate.Release(); }
    }

    /// <summary>The second half: the unit comes back, as it stands now, to those of <paramref name="players"/> still viewing it.</summary>
    internal async Task ShowAgainAsync(WorldUnit unit, IReadOnlyList<GameSession> players)
    {
        loop.Shards?.TouchMap(unit.WorldScene, "world");
        var shown = new List<GameSession>();
        await unit.PresentationGate.WaitAsync();
        try
        {
            if (unit.Removed) return;
            foreach (var player in players.Where(unit.Viewers.Contains))
            {
                await Safe(player, () => sink.UnitsChangedAsync(player, [unit], []));
                shown.Add(player);
            }
        }
        finally { unit.PresentationGate.Release(); }
        foreach (var player in shown)
            if (!unit.Removed && player.VisibleUnits.Contains(unit)) await AfterUnitEnteredAsync(player, unit);
    }
}
