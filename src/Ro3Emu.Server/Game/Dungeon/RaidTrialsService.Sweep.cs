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
        await _world.ShowFromAfarAsync(unit);
        await _world.MoveUnitAsync(unit, new MovementChangeNtf
        {
            Uid = unit.Uid, TransType = MovementTransitionType.MoveTransNormal,
            MovementInfo = new MovementInfo
            {
                Pos = new Vec3 { X = unit.X, Y = unit.Y, Z = unit.Z }, ServerTime = run.StartedAtMs,
                MoveDuration = (int)window, Face = unit.Face, MoveType = MovementType.MoveTypeWalk,
                MovementWalk = new MovementWalk { Dir = unit.Face, Speed = length * 1000 / window, Acc = 0, EndHeight = unit.Y },
            },
        });
    }

    /// <summary>Live world position of a trial object (moved <see cref="TrialUnit.Travelled"/> metres along its facing when sweeping).</summary>
    internal static (float X, float Z) ObjectPosition(TrialUnit o)
    {
        if (!o.Spec.Sweep || o.Spec.Lane == null || o.Travelled <= 0) return (o.Unit.X, o.Unit.Z);
        float radians = o.Unit.Face * MathF.PI / 180;
        return (o.Unit.X + MathF.Sin(radians) * o.Travelled, o.Unit.Z + MathF.Cos(radians) * o.Travelled);
    }

    /// <summary>On each trial tick sweeping objects advance along their lanes. Avoid trials punish players they reach;
    /// colliding objects that meet along their lanes explode when of different colours or cancel when of the same colour
    /// (Isti's bubbles, guide 1100102/1100105).</summary>
    private async Task TrialSweepsAsync(Attempt a, TrialRun run)
    {
        if (run.Over) return;
        var sweeping = run.Objects.Where(o => o.Spec.Sweep && !o.Gone).ToArray();
        if (sweeping.Length == 0) return;
        float share = Math.Clamp((float)(_loop.NowMs - run.StartedAtMs) / Math.Max(1, run.EndsAtMs - run.StartedAtMs), 0, 1);
        foreach (var o in sweeping) o.Travelled = o.Spec.Lane is { } lane ? lane.Length * share : 0;
        if (run.Trial.Rule == Rule.Avoid)
        {
            var fighters = Fighters(a);
            GameSession[] caught = [.. fighters.Where(p => !run.Swept.Contains(p)
                && sweeping.Any(o => InTrialArea(o, run.Trial.Radius, p.Position.X, p.Position.Z)))];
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
        if (movers.Length < 2) return;
        float hitRadius = Math.Max(1.5f, run.Trial.Radius);
        float hitRadius2 = hitRadius * hitRadius;
        bool exploded = false;
        for (int i = 0; i < movers.Length; i++)
        {
            if (movers[i].Gone) continue;
            var (ax, az) = ObjectPosition(movers[i]);
            for (int j = i + 1; j < movers.Length; j++)
            {
                if (movers[j].Gone) continue;
                var (bx, bz) = ObjectPosition(movers[j]);
                float dx = ax - bx, dz = az - bz;
                if (dx * dx + dz * dz > hitRadius2) continue;
                bool different = movers[i].Color >= 0 && movers[j].Color >= 0 && movers[i].Color != movers[j].Color;
                if (!different && !movers[i].Spec.CancelSameColor && !movers[j].Spec.CancelSameColor) continue;
                movers[i].Gone = true;
                movers[j].Gone = true;
                await _instances.RemovePropAsync(a.Room, movers[i].Unit);
                await _instances.RemovePropAsync(a.Room, movers[j].Unit);
                if (different) exploded = true;
                break;
            }
        }
        if (exploded && run.Trial.Collide is { } collide)
        {
            run.Collided = true;
            var fighters = Fighters(a);
            await TrialOutcomeAsync(a, run, collide, fighters, fighters, 1);
        }
        if (!run.Over && run.Trial.Rule == Rule.Collect && run.Objects.All(x => x.Gone || x.Pickup))
            await EndTrialAsync(a, run, judge: true);
    }
}
