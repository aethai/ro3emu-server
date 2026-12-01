using Romsg;
using Ro3Emu.Server.Maps;
using Rule = Ro3Emu.Server.Game.ReconstructedDungeons.TrialRule;
using Who = Ro3Emu.Server.Game.ReconstructedDungeons.TrialWho;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

using static Ro3Emu.Server.Game.RaidTrialGeometry;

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
    /// player of the room shows it however far it goes (inferred: it crosses the whole field). A burst's flyer walks from
    /// <paramref name="startMs"/> to <paramref name="endMs"/> instead of over the window.</summary>
    private async Task StartSweepAsync(TrialRun run, WorldUnit unit, float length, long startMs = 0, long endMs = 0)
    {
        if (startMs <= 0) (startMs, endMs) = (run.StartedAtMs, run.EndsAtMs);
        long window = Math.Max(1, endMs - startMs);
        var move = new MovementInfo
        {
            Pos = new Vec3 { X = unit.X, Y = unit.Y, Z = unit.Z }, ServerTime = startMs,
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

    /// <summary>Updates <see cref="TrialUnit.Travelled"/> for every active sweeping object at the current server time so
    /// both trial ticks and player-movement touch checks see live lane positions.</summary>
    private void AdvanceSweeps(TrialRun run)
    {
        if (run.Over) return;
        long now = _loop.NowMs;
        foreach (var o in run.Objects)
            if (o.Spec.Sweep && !o.Gone && o.Spec.Lane is { } lane)
            {
                var (start, end) = o.SweepStartMs > 0 ? (o.SweepStartMs, o.SweepEndMs) : (run.StartedAtMs, run.EndsAtMs);
                o.Travelled = lane.Length * Math.Clamp((float)(now - start) / Math.Max(1, end - start), 0, 1);
            }
    }

    /// <summary>After touches have been processed at live positions, Avoid trials punish players a sweeping object passed
    /// over since the last check (and push them on with its knock) and colliding lane objects that crossed between <see cref="TrialUnit.CheckedTravelled"/> and
    /// <see cref="TrialUnit.Travelled"/> explode (different colours) or cancel (same colour).</summary>
    private async Task TrialSweepOutcomesAsync(Attempt a, TrialRun run, bool advance = false)
    {
        if (run.Over) return;
        if (advance) AdvanceSweeps(run);
        var sweeping = run.Objects.Where(o => o.Spec.Sweep && !o.Gone).ToArray();
        if (sweeping.Length == 0) return;
        if (run.Trial.Rule == Rule.Avoid)
        {
            var fighters = Fighters(a);
            var reached = new List<(GameSession P, TrialUnit By)>();
            // One that has run its lane and was judged at its end catches nobody more (a charge waiting to be cleared).
            var moving = sweeping.Where(o => o.Spec.Lane is not { } lane || o.Travelled < lane.Length || o.JudgedTravelled < lane.Length).ToArray();
            foreach (var p in fighters)
            {
                var (x, z) = Where(p);
                // A knocking object first: its push is not lost to another that passed over the player too.
                if (moving.Where(o => InSweptPath(o, p, x, z)).OrderBy(o => o.Spec.Knock == null).FirstOrDefault() is { } by) reached.Add((p, by));
            }
            foreach (var o in moving) o.JudgedTravelled = o.Travelled;
            GameSession[] caught = [.. reached.Where(t => !run.Swept.Contains(t.P)).Select(t => t.P)];
            if (caught.Length > 0)
            {
                run.Swept.UnionWith(caught);
                await TrialOutcomeAsync(a, run, run.Trial.Fail with { Who = Who.Failing }, caught, fighters, 1);
            }
            foreach (var (p, by) in reached)
                if (by.Spec.Knock is { } knock && !run.Over) await KnockAlongAsync(run, by, p, knock);
        }
        await CheckTrialCollisionsAsync(a, run, sweeping);
    }

    /// <summary>A sweeping object pushes a player it reaches ahead of it, along its facing, on its knock's displacement
    /// (31112, MoveType 2); again only once the last push is over and the knock's pause has passed (inferred: the row keeps
    /// pushing whoever stays in front of it).</summary>
    private async Task KnockAlongAsync(TrialRun run, TrialUnit by, GameSession p, ReconstructedDungeons.TrialKnock knock)
    {
        long now = _loop.NowMs;
        if (p.Dead || run.KnockedUntilMs.TryGetValue(p, out long until) && now < until) return;
        var (_, ms) = CombatService.MovementEffectById(_data, knock.Effect);
        run.KnockedUntilMs[p] = now + ms + PacedMs(knock.AgainMs);
        // Along the row's facing from where the player was judged (a running player is past their last report).
        float radians = by.Unit.Face * MathF.PI / 180, ux = MathF.Sin(radians), uz = MathF.Cos(radians);
        var at = WherePoint(p);
        await _combat.Effects.KnockPlayerAsync(p, at.X - ux, at.Z - uz, knock.Metres, (int)run.Trial.Fail.Skill, knock.Effect, ms, at);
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
}
