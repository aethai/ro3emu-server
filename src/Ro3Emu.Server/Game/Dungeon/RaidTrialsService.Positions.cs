namespace Ro3Emu.Server.Game;

/// <summary>
/// Where a player stands now, for the raid trials' moving hazards. The client reports its walk only every so often
/// (31082 WALK: a running player sends one about every 0.9 s, each with its place, direction and speed rate), so between
/// two reports the server carries the last one on along its direction at the speed it reported, for at most
/// <see cref="WalkAheadSeconds"/>. It does so only while that report still describes the player: alive, free to walk
/// (no ForbiddenState.Walk), still where the report put them (no teleport, shadow step or other move since), with a
/// real direction and speed. Otherwise, and once the report is older than that, the reported place counts. Inferred:
/// the client's own movement between reports is not sent.
/// </summary>
public sealed partial class RaidTrialsService
{
    /// <summary>How long a reported walk is carried on; an older one is not (a report that should have come and did not
    /// means it stopped or turned: better the last known place than a guess far beyond it).</summary>
    internal const double WalkAheadSeconds = 1.5;

    /// <summary>A trial's tick while a moving hazard (a sweep, a hunter, a turning beam, a walker, a charge) is out.</summary>
    private const int MovingTrialTickMs = 100;

    /// <summary>The player's place now: the last report, carried on along its walk if it is walking.</summary>
    internal static (float X, float Z) Where(GameSession p) => Where(p, p.WorldState.Walking ? p.UtcNow : default);

    /// <summary>The player's place at <paramref name="utcNow"/> (see <see cref="Where(GameSession)"/>).</summary>
    internal static (float X, float Z) Where(GameSession p, DateTime utcNow)
    {
        var at = p.Position;
        var walk = p.WorldState;
        double seconds = (utcNow - walk.LastWalkUtc).TotalSeconds;
        bool carried = walk.Walking && !p.Dead && !p.Combat.ForbiddenOrdinals.Contains(ForbiddenState.Walk)
            && float.IsFinite(walk.WalkDir) && walk.WalkSpeedMps > 0 && seconds > 0 && seconds <= WalkAheadSeconds
            && at.X == walk.WalkFromX && at.Z == walk.WalkFromZ;
        if (!carried) return (at.X, at.Z);
        double metres = walk.WalkSpeedMps * seconds, turn = walk.WalkDir * Math.PI / 180;
        return ((float)(at.X + Math.Sin(turn) * metres), (float)(at.Z + Math.Cos(turn) * metres));
    }

    /// <summary>The player's estimated place as a point at their reported height.</summary>
    internal static Romsg.Vec3 WherePoint(GameSession p)
    {
        var (x, z) = Where(p);
        return new Romsg.Vec3 { X = x, Y = p.Position.Y, Z = z };
    }

    /// <summary>Whether the trial in play has a hazard that moves through the players and is judged each tick (a sweep,
    /// a hunter, a turning beam), so it is looked at more often. A charge runs on its own schedule.</summary>
    private static bool MovingHazards(TrialRun? run) => run is { Over: false } r
        && r.Objects.Any(o => !o.Gone && (o.Spec.Sweep || o.Spec.Chase != null || o.SpinActive));
}
