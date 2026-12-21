namespace Ro3Emu.Server.Game;

/// <summary>The geometry of a scripted ride's route: its points in order, distances in metres on the ground.</summary>
internal static class RideRoute
{
    /// <summary>The horizontal length of a route in metres, as the monsters' walks count distance.</summary>
    internal static float Length(IReadOnlyList<(float X, float Y, float Z)> path)
    {
        float length = 0;
        for (int i = 1; i < path.Count; i++) length += MonsterService.Distance(path[i - 1].X, path[i - 1].Z, path[i].X, path[i].Z);
        return length;
    }

    /// <summary>The position and heading after <paramref name="metres"/> along a route (clamped to its ends).</summary>
    internal static (float X, float Y, float Z, float Face) At(IReadOnlyList<(float X, float Y, float Z)> path, float metres)
    {
        float left = Math.Max(0, metres);
        for (int i = 1; i < path.Count; i++)
        {
            var (a, b) = (path[i - 1], path[i]);
            float segment = MonsterService.Distance(a.X, a.Z, b.X, b.Z);
            float face = MonsterService.Angle(a.X, a.Z, b.X, b.Z);
            if (left <= segment || i == path.Count - 1)
            {
                float t = segment <= 0 ? 1 : Math.Min(1, left / segment);
                return (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, face);
            }
            left -= segment;
        }
        return (path[0].X, path[0].Y, path[0].Z, 0);
    }

    /// <summary>The route leg at <paramref name="metres"/>: its index and its two points.</summary>
    internal static (int Leg, (float X, float Y, float Z) From, (float X, float Y, float Z) To) Leg(
        IReadOnlyList<(float X, float Y, float Z)> path, float metres)
    {
        float left = Math.Max(0, metres);
        for (int i = 1; i < path.Count; i++)
        {
            float segment = MonsterService.Distance(path[i - 1].X, path[i - 1].Z, path[i].X, path[i].Z);
            if (left < segment || i == path.Count - 1) return (i - 1, path[i - 1], path[i]);
            left -= segment;
        }
        return (0, path[0], path[0]);
    }

    /// <summary>The route's points past <paramref name="from"/> and before <paramref name="to"/> metres, in route order.</summary>
    internal static IEnumerable<(float X, float Y, float Z, float Face)> Corners(IReadOnlyList<(float X, float Y, float Z)> path,
        float from, float to)
    {
        float reached = 0;
        for (int i = 0; i < path.Count; i++)
        {
            if (i > 0) reached += MonsterService.Distance(path[i - 1].X, path[i - 1].Z, path[i].X, path[i].Z);
            if (reached > from && reached < to) yield return At(path, reached);
        }
    }
}
