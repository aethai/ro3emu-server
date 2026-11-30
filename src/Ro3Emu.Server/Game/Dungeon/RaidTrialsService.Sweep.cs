using Romsg;
using Ro3Emu.Server.Maps;
using Rule = Ro3Emu.Server.Game.ReconstructedDungeons.TrialRule;
using Who = Ro3Emu.Server.Game.ReconstructedDungeons.TrialWho;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// A trial's sweeping lane objects (raid-trials.json "sweep"; Golden Thief Bug's sandstorm 4300004, guide 1050102 "a
/// sandstorm that sweeps across the entire field, damaging players in its path"). The storm is a bullet unit (NPCConfig
/// _iNPCType 10, UnitConfig 33110 "Sandstorm 40M", _fSpeed 0), which the client moves only by the server's movement sync:
/// LC_UnitManager.CreateMoveData gives a UT_Bullet the MovementBullet component (LC_Movement_BulletPathAgent), whose
/// LateUpdate runs _tickMovementSync on the MovementInfo it is sent. Inferred: it walks its lane's length in the window at
/// an even speed, and its body is a square of the lane's width.
/// </summary>
public sealed partial class RaidTrialsService
{
    /// <summary>Starts a sweeping object's walk: from the lane's start along its facing, the lane's length over the
    /// window, sent as a ride's carrier walks (ScriptedDungeonService.WalkLegAsync). Its unit keeps the lane's start, so
    /// the lane itself stays where the trial put it; how far it has got is <see cref="TrialUnit.Travelled"/>. Every
    /// player of the room shows it however far it goes (inferred: it crosses the whole field).</summary>
    private async Task StartSweepAsync(TrialRun run, WorldUnit unit, float length)
    {
        long window = Math.Max(1, run.EndsAtMs - run.StartedAtMs);
        var move = new MovementInfo
        {
            Pos = new Vec3 { X = unit.X, Y = unit.Y, Z = unit.Z }, ServerTime = run.StartedAtMs,
            MoveDuration = (int)window, Face = unit.Face, MoveType = MovementType.MoveTypeWalk,
            MovementWalk = new MovementWalk { Dir = unit.Face, Speed = length * 1000 / window, Acc = 0, EndHeight = unit.Y },
        };
        if (unit is SceneActorUnit actor) actor.ActiveMove = move;
        await _world.ShowFromAfarAsync(unit);
        await _world.MoveUnitAsync(unit, new MovementChangeNtf
        {
            Uid = unit.Uid, TransType = MovementTransitionType.MoveTransNormal, MovementInfo = move,
        });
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

    /// <summary>Updates <see cref="TrialUnit.Travelled"/> for every active sweeping object at the current server time so
    /// both trial ticks and player-movement touch checks see live lane positions.</summary>
    private void AdvanceSweeps(TrialRun run)
    {
        if (run.Over) return;
        float share = Math.Clamp((float)(_loop.NowMs - run.StartedAtMs) / Math.Max(1, run.EndsAtMs - run.StartedAtMs), 0, 1);
        foreach (var o in run.Objects)
            if (o.Spec.Sweep && !o.Gone && o.Spec.Lane is { } lane) o.Travelled = lane.Length * share;
    }

    /// <summary>After touches have been processed at live positions, Avoid trials punish players reached by a sweeping
    /// object and colliding lane objects that crossed between <see cref="TrialUnit.CheckedTravelled"/> and
    /// <see cref="TrialUnit.Travelled"/> explode (different colours) or cancel (same colour).</summary>
    private async Task TrialSweepOutcomesAsync(Attempt a, TrialRun run)
    {
        if (run.Over) return;
        var sweeping = run.Objects.Where(o => o.Spec.Sweep && !o.Gone).ToArray();
        if (sweeping.Length == 0) return;
        if (run.Trial.Rule == Rule.Avoid)
        {
            var fighters = Fighters(a);
            GameSession[] caught = [.. fighters.Where(p => !run.Swept.Contains(p)
                && Where(p) is var (x, z) && sweeping.Any(o => InTrialArea(o, run.Trial.Radius, x, z)))];
            if (caught.Length > 0)
            {
                run.Swept.UnionWith(caught);
                await TrialOutcomeAsync(a, run, run.Trial.Fail with { Who = Who.Failing }, caught, fighters, 1);
            }
        }
        await CheckTrialCollisionsAsync(a, run, sweeping);
    }

    private async Task CheckTrialCollisionsAsync(Attempt a, TrialRun run, TrialUnit[] sweeping)
    {
        var movers = sweeping.Where(o => o.Spec.Collide && !o.Gone && !o.Pickup).ToArray();
        if (movers.Length < 2)
        {
            foreach (var o in movers) o.CheckedTravelled = o.Travelled;
            return;
        }
        float hitRadius = Math.Max(1.5f, run.Trial.Radius);
        float hitRadius2 = hitRadius * hitRadius;
        var contacts = new List<(int I, int J, float Time, bool Different)>();
        for (int i = 0; i < movers.Length; i++)
        {
            var a0 = ObjectPosition(movers[i], movers[i].CheckedTravelled);
            var a1 = ObjectPosition(movers[i], movers[i].Travelled);
            for (int j = i + 1; j < movers.Length; j++)
            {
                bool different = movers[i].Color >= 0 && movers[j].Color >= 0 && movers[i].Color != movers[j].Color;
                if (!different && !movers[i].Spec.CancelSameColor && !movers[j].Spec.CancelSameColor) continue;
                var b0 = ObjectPosition(movers[j], movers[j].CheckedTravelled);
                var b1 = ObjectPosition(movers[j], movers[j].Travelled);
                var (distSq, time) = ClosestApproach(a0, a1, b0, b1);
                if (distSq <= hitRadius2) contacts.Add((i, j, time, different));
            }
        }
        contacts.Sort((x, y) => x.Time.CompareTo(y.Time));
        int explosions = 0;
        foreach (var (i, j, _, different) in contacts)
        {
            if (movers[i].Gone || movers[j].Gone) continue;
            movers[i].Gone = true;
            movers[j].Gone = true;
            await _instances.RemovePropAsync(a.Room, movers[i].Unit);
            await _instances.RemovePropAsync(a.Room, movers[j].Unit);
            if (different) explosions++;
        }
        foreach (var o in movers) o.CheckedTravelled = o.Travelled;
        if (explosions > 0 && run.Trial.Collide is { } collide)
        {
            run.Collided = true;
            var fighters = Fighters(a);
            await TrialOutcomeAsync(a, run, collide, fighters, fighters, explosions);
        }
        if (!run.Over && run.Trial.Rule == Rule.Collect && run.Objects.All(x => x.Gone || x.Pickup))
            await EndTrialAsync(a, run, judge: true);
    }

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
}
