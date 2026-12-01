using Ro3Emu.Server.Maps;
namespace Ro3Emu.Server.Game;

/// <summary>The raid trials' geometry: where an object's area, a lane, a shadow, a beam or a replay shape lies, in the
/// client's yaw (0 = +Z, 90 = +X). Pure functions of positions, shared by the trial engine (RaidTrialsService) and its tests.</summary>
internal static class RaidTrialGeometry
{
    /// <summary>Whether (x, z) lies in a charge's lane: ahead of the boss up to <paramref name="reach"/>, within half the
    /// lane's width of its line.</summary>
    internal static bool InChargeLane(float bossX, float bossZ, float ux, float uz, float reach, float width, float x, float z)
    {
        float wx = x - bossX, wz = z - bossZ, along = wx * ux + wz * uz;
        return along >= 0 && along <= reach && MathF.Abs(wx * uz - wz * ux) <= width / 2;
    }

    /// <summary>Whether (x, z) lies inside a recorded replay step's area around the boss ("rect", "circle", or "ring").</summary>
    internal static bool InReplayShape(float bossX, float bossZ, float bossFace, ReconstructedDungeons.TrialReplayStep step, float x, float z)
    {
        float dx = x - bossX, dz = z - bossZ;
        if (step.Shape.Equals("rect", StringComparison.OrdinalIgnoreCase))
        {
            var (forward, side) = CombatService.FacingOffset(dx, dz, bossFace + step.YawDeg);
            return forward >= 0 && forward <= step.Radius && Math.Abs(side) <= step.Width / 2;
        }
        float d2 = dx * dx + dz * dz;
        if (step.Shape.Equals("ring", StringComparison.OrdinalIgnoreCase))
            return d2 >= step.InnerRadius * step.InnerRadius && d2 <= step.Radius * step.Radius;
        return d2 <= step.Radius * step.Radius;
    }

    /// <summary>Behind the cover as seen from the boss: past it along the boss-cover line, within the shadow's width
    /// and depth.</summary>
    internal static bool Sheltered(float bossX, float bossZ, float coverX, float coverZ, float x, float z,
        ReconstructedDungeons.Shelter shelter) => Sheltered(bossX, bossZ, coverX, coverZ, x, z, shelter.Width, shelter.Depth);

    /// <summary>The shadow test with its width and depth (metres): also a raid trial's Shelter rule.</summary>
    internal static bool Sheltered(float bossX, float bossZ, float coverX, float coverZ, float x, float z, float width, float depth)
    {
        float vx = coverX - bossX, vz = coverZ - bossZ, d = MathF.Sqrt(vx * vx + vz * vz);
        if (d < 0.5f) return false; // the boss stands on the cover: no shadow
        float ux = vx / d, uz = vz / d, wx = x - bossX, wz = z - bossZ;
        float along = wx * ux + wz * uz, across = MathF.Abs(wx * uz - wz * ux);
        return along >= d && along <= d + depth && across <= width;
    }

    /// <summary>Whether target <c>(px, pz)</c> was touched by any of <paramref name="beams"/> evenly spaced radial rays
    /// of <paramref name="length"/> x <paramref name="width"/> metres sweeping from <c>startFace + prevDelta</c> to
    /// <c>startFace + curDelta</c> (degrees, client yaw convention: 0 = +Z, 90 = +X).</summary>
    internal static bool SpinBeamHit(float ox, float oz, float startFace, float prevDelta, float curDelta,
        int beams, float length, float width, float px, float pz)
    {
        if (beams <= 0 || length <= 0 || width <= 0) return false;
        float dx = px - ox, dz = pz - oz;
        float distSq = dx * dx + dz * dz;
        if (distSq > length * length) return false;
        float halfWidth = width * 0.5f;
        if (distSq <= halfWidth * halfWidth) return true;
        float r = MathF.Sqrt(distSq);
        float targetAngle = MathF.Atan2(dx, dz) * (180f / MathF.PI);
        float halfAngularWidth = MathF.Asin(Math.Clamp(halfWidth / r, 0f, 1f)) * (180f / MathF.PI);
        float step = 360f / beams;
        float sweep = curDelta - prevDelta;
        float lo = Math.Min(0f, sweep) - halfAngularWidth;
        float hi = Math.Max(0f, sweep) + halfAngularWidth;
        for (int k = 0; k < beams; k++)
        {
            float armStart = startFace + k * step + prevDelta;
            float rel = Wrap180(targetAngle - armStart);
            if (rel >= lo && rel <= hi || rel + 360f >= lo && rel + 360f <= hi || rel - 360f >= lo && rel - 360f <= hi)
                return true;
        }
        return false;
    }

    internal static float NormalizeAngle(float deg) => ((deg % 360f) + 360f) % 360f;

    internal static float Wrap180(float deg)
    {
        float n = NormalizeAngle(deg);
        return n > 180f ? n - 360f : n;
    }

    /// <summary>World position of a sweeping trial object at <paramref name="travelled"/> metres along its facing.</summary>
    internal static (float X, float Z) ObjectPosition(TrialUnit o, float travelled)
    {
        if (!o.Spec.Sweep || o.Spec.Lane == null || travelled <= 0) return (o.Unit.X, o.Unit.Z);
        float radians = o.Unit.Face * MathF.PI / 180;
        return (o.Unit.X + MathF.Sin(radians) * travelled, o.Unit.Z + MathF.Cos(radians) * travelled);
    }

    /// <summary>Live world position of a trial object (moved <see cref="TrialUnit.Travelled"/> metres along its facing when sweeping).</summary>
    internal static (float X, float Z) ObjectPosition(TrialUnit o) => ObjectPosition(o, o.Travelled);

    /// <summary>Squared minimum distance and normalised time [0, 1] between two points moving linearly from a0->a1 and b0->b1.</summary>
    internal static (float DistSq, float Time) ClosestApproach((float X, float Z) a0, (float X, float Z) a1, (float X, float Z) b0, (float X, float Z) b1)
    {
        float px = a0.X - b0.X, pz = a0.Z - b0.Z;
        float vx = (a1.X - a0.X) - (b1.X - b0.X), vz = (a1.Z - a0.Z) - (b1.Z - b0.Z);
        float vv = vx * vx + vz * vz;
        float t = vv > 1e-6f ? Math.Clamp(-(px * vx + pz * vz) / vv, 0f, 1f) : 0f;
        float dx = px + vx * t, dz = pz + vz * t;
        return (dx * dx + dz * dz, t);
    }

    /// <summary>The angle of each of a burst's lanes out of an object facing <paramref name="face"/>.</summary>
    internal static IEnumerable<float> BurstAngles(float face, int lanes) =>
        Enumerable.Range(0, lanes).Select(i => NormalizeAngle(face + i * 360f / lanes));

    /// <summary>Whether a sweeping object's body passed over a player (now at x, z) since the last check: in the body's
    /// frame the player moved from where they were then (or, first seen, from where they are now against where the body
    /// was) to where they are now, and that segment crosses the body's square (the lane's width each way). A player who
    /// keeps behind it, or beside it until it has passed, is not caught.</summary>
    internal static bool InSweptPath(TrialUnit o, GameSession p, float x, float z)
    {
        if (o.Spec.Lane is not { } lane) return false;
        var (forward, side) = CombatService.FacingOffset(x - o.Unit.X, z - o.Unit.Z, o.Unit.Face);
        var now = ((float)(forward - o.Travelled), (float)side);
        var before = o.SweepSeen.TryGetValue(p, out var seen) ? seen : ((float)(forward - o.JudgedTravelled), (float)side);
        o.SweepSeen[p] = now;
        return SegmentHitsSquare(before, now, lane.Width / 2);
    }

    /// <summary>Whether the segment from a to b meets the square of half-side h around the origin (Liang-Barsky).</summary>
    internal static bool SegmentHitsSquare((float X, float Y) a, (float X, float Y) b, float h)
    {
        float t0 = 0, t1 = 1, dx = b.X - a.X, dy = b.Y - a.Y;
        foreach (var (p, q) in new[] { (-dx, a.X + h), (dx, h - a.X), (-dy, a.Y + h), (dy, h - a.Y) })
        {
            if (p == 0) { if (q < 0) return false; continue; }
            float r = q / p;
            if (p < 0) t0 = Math.Max(t0, r); else t1 = Math.Min(t1, r);
            if (t0 > t1) return false;
        }
        return true;
    }

    /// <summary>Whether (x, z) lies in an object's area: its lane (for a sweeping object, the square of the lane's width
    /// where it has got to, inferred), else the trial's radius around it.</summary>
    internal static bool InTrialArea(TrialUnit o, float radius, float x, float z)
    {
        float dx = x - o.Unit.X, dz = z - o.Unit.Z;
        if (o.Spec.Lane is not { } lane) return dx * dx + dz * dz <= radius * radius;
        var (forward, side) = CombatService.FacingOffset(dx, dz, o.Unit.Face);
        if (Math.Abs(side) > lane.Width / 2) return false;
        return o.Spec.Sweep ? Math.Abs(forward - o.Travelled) <= lane.Width / 2 : forward >= -lane.Width / 2 && forward <= lane.Length;
    }

    /// <summary>How many of the drawn places an object spec takes: its count, or per present player within its bounds, or all.</summary>
    /// <summary>The places an object spec stands on: every one for players, marks or the boss, else its share drawn at random.</summary>
    internal static List<MapPoint> DrawPlaces(ReconstructedDungeons.TrialPlace place, List<MapPoint> places, int players)
    {
        int wanted = WantedPlaces(place, players, places.Count);
        bool everyPlace = place.OnMarked || place.OnPlayers || place.AtBoss;
        return everyPlace || wanted >= places.Count ? places : [.. places.OrderBy(_ => Random.Shared.Next()).Take(wanted)];
    }

    internal static int WantedPlaces(ReconstructedDungeons.TrialPlace place, int players, int places) => place.Count > 0 ? place.Count
        : place.PerPlayer > 0 ? Math.Clamp(place.PerPlayer * players, place.Min, place.Max) : places;
}
