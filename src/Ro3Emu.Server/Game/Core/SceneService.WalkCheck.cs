using Romsg;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class SceneService
{
    /// <summary>The anti-cheat counter the walk and flight checks report to.</summary>
    internal CheatMonitor Cheats => cheats;

    /// <summary>A walk this short is a stop or a turn where the server has the player: never checked.</summary>
    private const float StandStill = 0.05f;

    /// <summary>(inferred) Max cell radius to search for walkable ground when rescuing a stuck standstill walk (matches MapWorld.Standable).</summary>
    private const int StandStillRescueRadius = 8;

    /// <summary>Cells A* may expand looking for a way around a corner the straight leg grazes (inferred bound).</summary>
    private const int DetourNodes = 4000;

    /// <summary>
    /// Checks a client walk (31082) against what the server knows: a position that is a number, the distance the speed
    /// attribute allows since the last walk (<see cref="WalkAllowance"/>), the client's nav grid and the air walls.
    /// ServerOptions.WalkCheck "enforce" snaps a refused walk back to the last good position, "log" lets it through; both
    /// count it (CheatMonitor.Walk). The client sends a walk when its direction changes (in-game 22.10: legs of about
    /// 0.9 s), so the leg from the last walk is a straight line the grid can check.
    /// </summary>
    public async Task<bool> AcceptWalkAsync(GameSession s, WalkReq walk)
    {
        var mode = options.Value.WalkCheck;
        if (mode == "off") return true;
        var now = s.UtcNow;
        var from = s.Position;
        if (mode == "enforce" && Finite(walk.Pos) && StandStillRescue(s, from, walk.Pos) is { } rescue)
        {
            await TeleportInMapAsync(s, rescue);
            return false;
        }
        string? problem = WalkProblem(s, from, walk.Pos, now, out float spend);
        double speed = WalkSpeed(s);
        if (problem == null)
        {
            s.WalkAllowance.Drain(now, speed, spend);
            s.WorldState.LastWalkUtc = now;
            return true;
        }
        cheats.Refused(s, CheatMonitor.Walk, $"scene {s.SceneEntry} {from.X:F1},{from.Z:F1} -> {walk.Pos.X:F1},{walk.Pos.Y:F1},{walk.Pos.Z:F1}: {problem}");
        if (mode != "enforce" && Finite(walk.Pos))
        {
            s.WalkAllowance.Drain(now, speed, spend);
            s.WorldState.LastWalkUtc = now;
            return true;
        }
        await TeleportInMapAsync(s, new MapPoint(from.X, from.Y, from.Z, s.Face));
        return false;
    }

    /// <summary>The player cannot walk until <paramref name="until"/> (a root, a stun, a cast that holds it in place).</summary>
    public static void HoldWalk(GameSession s, DateTime until, bool walking) =>
        s.WalkAllowance.Hold(s.UtcNow, until, WalkSpeed(s), walking ? (s.UtcNow - s.WorldState.LastWalkUtc).TotalSeconds : 0);

    /// <summary>Metres a second the walk budget grows by: the speed attribute, at least 1 m/s (a slowed player still walks).</summary>
    internal static double WalkSpeed(GameSession s) => Math.Max(1, s.Speed / 100.0);

    /// <summary>
    /// (inferred) Rescues a player whose server position itself sits off-ground or inside a blocked pocket when the
    /// client's 1 s auto-fix probe (LC_Movement_Smooth_Local._detectAndSyncWalk) reports that same standstill position:
    /// does not record a cheat refusal and leaves surface scenes (ceiling movement), rides, siege ladders, air walls,
    /// wall edges (1-cell margin) and uncovered areas untouched. The 8-cell search radius (matching MapWorld.Standable)
    /// is inferred server policy.
    /// </summary>
    private MapPoint? StandStillRescue(GameSession s, Vec3 from, Vec3 to)
    {
        float dx = to.X - from.X, dz = to.Z - from.Z;
        if (dx * dx + dz * dz > StandStill * StandStill) return null;
        if (MovesOnSurface(s.SceneEntry) || WalkOnRide?.Invoke(s) == true || WalkBridged?.Invoke(s, from, to) == true) return null;
        if (worldData.Map(s.SceneEntry) is not { Nav: { } nav } map) return null;
        if (WalkableNear(nav, from) != null) return null;
        var point = new MapPoint(from.X, from.Y, from.Z, s.Face);
        if (nav.WalkHeight(from.X, from.Z, from.Y) is { } y) return point with { Y = y };
        if (!InBlockedPocket(nav, from.X, from.Z, from.Y, StandStillRescueRadius)) return null;
        var rescue = map.Standable(point, StandStillRescueRadius);
        var rescuePos = new Vec3 { X = rescue.X, Y = rescue.Y, Z = rescue.Z };
        return WalkBlocked?.Invoke(s, from, rescuePos) == true || CampWalkBlocked?.Invoke(s, from, rescuePos) == true ? null : rescue;
    }

    /// <summary>
    /// (inferred) Whether an unwalkable cell sits inside a covered blocked pocket (walkable ground on opposite sides along
    /// X or Z within <paramref name="radius"/> cells inside the grid bounds) rather than in an uncovered area outside a
    /// partially mapped scene's nav patch.
    /// </summary>
    private static bool InBlockedPocket(NavGrid nav, float x, float z, float yHint, int radius)
    {
        int cx = (int)MathF.Floor(x), cz = (int)MathF.Floor(z);
        if (cx < 0 || cz < 0 || cx >= nav.Width || cz >= nav.Height) return false;
        bool negX = false, posX = false, negZ = false, posZ = false;
        for (int d = 1; d <= radius; d++)
        {
            if (!negX && nav.WalkHeight(cx - d + 0.5f, cz + 0.5f, yHint) != null) negX = true;
            if (!posX && nav.WalkHeight(cx + d + 0.5f, cz + 0.5f, yHint) != null) posX = true;
            if (!negZ && nav.WalkHeight(cx + 0.5f, cz - d + 0.5f, yHint) != null) negZ = true;
            if (!posZ && nav.WalkHeight(cx + 0.5f, cz + d + 0.5f, yHint) != null) posZ = true;
            if (negX && posX || negZ && posZ) return true;
        }
        return false;
    }

    /// <summary>Why the walk cannot be real, or null; <paramref name="spend"/> is the distance it costs.</summary>
    private string? WalkProblem(GameSession s, Vec3 from, Vec3 to, DateTime now, out float spend)
    {
        spend = 0;
        if (!Finite(to)) return "position is not a number";
        bool surface = MovesOnSurface(s.SceneEntry);
        float dx = to.X - from.X, dz = to.Z - from.Z, dist = MathF.Sqrt(dx * dx + dz * dz);
        if (dist <= StandStill)
        {
            if (surface || WalkOnRide?.Invoke(s) == true || WalkBridged?.Invoke(s, from, to) == true) return null;
            return worldData.Map(s.SceneEntry)?.Nav is { } standNav ? StandStillNavProblem(standNav, from, to) : null;
        }
        spend = dist;
        if (WalkOnRide?.Invoke(s) == true) return null;
        double speed = WalkSpeed(s), available = s.WalkAllowance.Available(now, speed);
        bool bridged = WalkBridged?.Invoke(s, from, to) == true;
        if (!bridged && worldData.Map(s.SceneEntry)?.Nav is { } nav && NavProblem(nav, from, to, available, surface, ref spend) is { } blocked)
            return blocked;
        if (WalkBlocked?.Invoke(s, from, to) == true || CampWalkBlocked?.Invoke(s, from, to) == true) return "path crosses an air wall";
        return spend > available + 1e-3 ? $"too fast ({spend:F1} m, {available:F1} m allowed at {speed:F1} m/s)" : null;
    }

    /// <summary>A standstill walk that stays at the server's valid XZ while jumping past <see cref="NavGrid.WalkHeightTolerance"/>
    /// or onto a disconnected height layer.</summary>
    private static string? StandStillNavProblem(NavGrid nav, Vec3 from, Vec3 to)
    {
        if (WalkableNear(nav, from) is not { } start) return null;
        if (WalkableNear(nav, to) is not { } near)
            return nav.WalkHeight(to.X, to.Z, to.Y) is { } ground
                ? $"off the ground ({to.Y:F1} m, ground {ground:F1} m)"
                : $"off the ground ({to.Y:F1} m, ground {start.Y:F1} m)";
        return MathF.Abs(near.Y - start.Y) > NavGrid.WalkHeightTolerance
            ? $"off the ground ({to.Y:F1} m, floor {start.Y:F1} m)"
            : null;
    }

    /// <summary>
    /// The point on its own walkable layer within <see cref="NavGrid.WalkHeightTolerance"/>, else the nearest walkable
    /// cell centre within 1 cell whose walkable layer is within that height tolerance, else null. Checking height per
    /// neighbour avoids preferring a closer upper-level cell over a height-compatible lower-level neighbour at a wall edge.
    /// </summary>
    private static (float X, float Y, float Z)? WalkableNear(NavGrid nav, Vec3 p)
    {
        if (nav.WalkHeight(p.X, p.Z, p.Y) is { } own && MathF.Abs(own - p.Y) <= NavGrid.WalkHeightTolerance)
            return (p.X, own, p.Z);
        int cx = (int)MathF.Floor(p.X), cz = (int)MathF.Floor(p.Z);
        (float X, float Y, float Z)? best = null;
        float bestDistance = float.MaxValue;
        for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                float px = cx + dx + 0.5f, pz = cz + dz + 0.5f;
                float d = (px - p.X) * (px - p.X) + (pz - p.Z) * (pz - p.Z);
                if (d < bestDistance && nav.WalkHeight(px, pz, p.Y) is { } h && MathF.Abs(h - p.Y) <= NavGrid.WalkHeightTolerance)
                {
                    best = (px, h, pz);
                    bestDistance = d;
                }
            }
        return best;
    }

    /// <summary>
    /// The grid's verdict: the destination must be on or next to a walkable cell within <see cref="NavGrid.WalkHeightTolerance"/>,
    /// and the leg must cross only walkable cells, or A* must find a way round within the allowance (a leg that grazes a corner).
    /// A player who stands off the grid (an arrival in scenery) is not held to it until it is back on.
    /// </summary>
    private static string? NavProblem(NavGrid nav, Vec3 from, Vec3 to, double available, bool surface, ref float spend)
    {
        // Off the grid first: a scene whose nav covers only part of what the client walks (the Ant Queen's Nest 1000301
        // starts the player and Bobo outside its 303 cells) must not snap every step of a player who is still out there.
        if ((surface ? nav.NearestWalkable(from.X, from.Z, from.Y) : WalkableNear(nav, from) ?? nav.NearestWalkable(from.X, from.Z, from.Y)) is not { } start)
            return null;
        if (nav.NearestWalkable(to.X, to.Z, to.Y) is not { } near) return "unwalkable cell";
        (float X, float Y, float Z) end;
        if (surface)
        {
            end = near;
            if (nav.CanWalk(from.X, start.Y, from.Z, to.X, to.Z) || nav.CanWalk(start.X, start.Y, start.Z, end.X, end.Z)) return null;
            var surfaceRoute = nav.FindPath(start.X, start.Y, start.Z, end.X, end.Z, maxNodes: DetourNodes);
            if (surfaceRoute == null) return "path crosses unwalkable cells";
            spend = Math.Max(spend, NavGrid.RouteLength(start.X, start.Z, surfaceRoute));
            return spend > available + 1e-3 ? "path crosses unwalkable cells (no way round within the allowance)" : null;
        }
        if (WalkableNear(nav, to) is not { } levelled)
            return $"off the ground ({to.Y:F1} m, ground {near.Y:F1} m)";
        end = levelled;
        if (nav.CanWalk(from.X, start.Y, from.Z, to.X, to.Z, out float reachedY) && MathF.Abs(reachedY - end.Y) <= NavGrid.WalkHeightTolerance
            || nav.CanWalk(start.X, start.Y, start.Z, end.X, end.Z, out reachedY) && MathF.Abs(reachedY - end.Y) <= NavGrid.WalkHeightTolerance)
            return null;
        var route = nav.FindPath(start.X, start.Y, start.Z, end.X, end.Z, maxNodes: DetourNodes);
        if (route == null || MathF.Abs(route[^1].Y - end.Y) > NavGrid.WalkHeightTolerance) return "path crosses unwalkable cells";
        spend = Math.Max(spend, NavGrid.RouteLength(start.X, start.Z, route));
        return spend > available + 1e-3 ? "path crosses unwalkable cells (no way round within the allowance)" : null;
    }

    private static bool Finite(Vec3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);
}
