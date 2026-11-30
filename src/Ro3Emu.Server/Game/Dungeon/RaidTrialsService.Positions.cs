namespace Ro3Emu.Server.Game;

/// <summary>
/// Where a player stands now, for the raid trials' moving hazards. The client reports its walk only every so often
/// (31082 WALK: a running player sends one about every 0.9 s, each with its place, direction and speed rate), so between
/// two reports the server carries the last one on along its direction at the walk speed (SceneService.WalkSpeed), for
/// at most <see cref="WalkAheadSeconds"/>. Inferred: the client's own movement between reports is not sent.
/// </summary>
public sealed partial class RaidTrialsService
{
    /// <summary>The longest a reported walk is carried on (a report that should have come and did not means it stopped
    /// or turned: better the last known place than a guess far beyond it).</summary>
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
        if (!walk.Walking) return (at.X, at.Z);
        double seconds = Math.Clamp((utcNow - walk.LastWalkUtc).TotalSeconds, 0, WalkAheadSeconds);
        double metres = SceneService.WalkSpeed(p) * seconds, turn = walk.WalkDir * Math.PI / 180;
        return ((float)(at.X + Math.Sin(turn) * metres), (float)(at.Z + Math.Cos(turn) * metres));
    }

    /// <summary>Whether the trial in play has a hazard that moves, so it is looked at more often.</summary>
    private static bool MovingHazards(TrialRun? run) => run is { Over: false } r && (r.Trial.Charge != null
        || r.Objects.Any(o => !o.Gone && (o.Spec.Sweep || o.Spec.Chase != null || o.Spec.Spin != null || o.Spec.ApproachMs > 0)));
}
