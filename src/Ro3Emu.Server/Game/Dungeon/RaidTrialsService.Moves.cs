using Romsg;
using Ro3Emu.Server.Maps;
using Who = Ro3Emu.Server.Game.ReconstructedDungeons.TrialWho;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

using static Ro3Emu.Server.Game.RaidTrialGeometry;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Moonlight Flower's trial mechanics (raid-trials.json "chase", "shuffle", "fuse"), inferred in their numbers; nothing
/// here knows a boss.
/// A hunting object (her Spotlight Projectile 4380006, a bullet unit, NPCConfig _iNPCType 10 and _iSpeed 400, which the
/// client moves by the movement sync, LC_Movement_BulletPathAgent) walks again and again toward a random spot near its
/// player (tip 5006 "Moonlight Flower is preparing to select a target. Stay out of the moonlight!"; guide 1050802: the
/// spotlights move at random).
/// A shuffle trades two objects' places in view on the skill's displacement (Bell Charge Shuffle 4380601: show 43806's
/// EffectData 4380616, m_bMovement, 500 ms; guide 1050801 "destroy the Bell that was initially charged").
/// A fuse sets some objects off early (Four-Corner Bell 4380801: show 43808 has the warning circle
/// fx_moonlight_skill4_yujingquan twice, 4380878 for 6 s and 4380877 for 12 s, and the start glow 4380876 for 6 s; tip
/// 5008 "Prioritize avoiding the charged Bells! They'll explode sooner"; guide 1050803: two random bells are charged).
/// </summary>
public sealed partial class RaidTrialsService
{
    // ---- hunting objects ----

    /// <summary>A hunting object's place now, on its walk under way (its velocity in metres per second of the server's
    /// clock).</summary>
    internal static (float X, float Z) HuntPosition(TrialUnit o, long now)
    {
        float ms = Math.Clamp(now, o.StartMs, o.EndMs) - o.StartMs;
        return (o.FromX + o.DirX * ms / 1000, o.FromZ + o.DirZ * ms / 1000);
    }

    /// <summary>Deals the hunting objects their players in turn and starts their first walk.</summary>
    private async Task StartHuntsAsync(Attempt a, TrialRun run, GameSession[] fighters)
    {
        int next = 0;
        foreach (var o in run.Objects.Where(o => o.Spec.Chase != null))
        {
            o.Hunted = fighters.Length > 0 ? fighters[next++ % fighters.Length] : null;
            (o.FromX, o.FromZ, o.StartMs, o.EndMs) = (o.Unit.X, o.Unit.Z, _loop.NowMs, _loop.NowMs);
            await HuntAsync(a, run, o);
        }
    }

    /// <summary>Whether a hunted player can still be hunted: up, in the trial's scene, not loading.</summary>
    private static bool Huntable(TrialRun run, GameSession? p) =>
        p is { Dead: false, SceneLoading: false } && p.WorldScene == run.Boss.WorldScene;

    /// <summary>A walk from where the object is toward a random spot near its player (another player when its own is down
    /// or gone), at most until its next turn.</summary>
    private async Task HuntAsync(Attempt a, TrialRun run, TrialUnit o)
    {
        long now = _loop.NowMs;
        var (x, z) = HuntPosition(o, now);
        (o.Unit.X, o.Unit.Z) = (x, z);
        // A player who is down, gone or disconnected (no longer among the fighters) hands the spotlight to another.
        var fighters = Fighters(a);
        if ((!Huntable(run, o.Hunted) || !fighters.Contains(o.Hunted)) && fighters.Length > 0)
            o.Hunted = fighters[Random.Shared.Next(fighters.Length)];
        (o.FromX, o.FromZ, o.StartMs, o.EndMs) = (x, z, now, now); // stands until a walk starts
        if (!Huntable(run, o.Hunted) || !fighters.Contains(o.Hunted) || o.Spec.Chase is not { Speed: > 0 } chase)
        {
            HuntMove(o, now); // viewers see it standing
            return;
        }
        double angle = Random.Shared.NextDouble() * Math.PI * 2, off = Random.Shared.NextDouble() * chase.Wander;
        var (hx, hz) = Where(o.Hunted!);
        float tx = hx + (float)(Math.Sin(angle) * off), tz = hz + (float)(Math.Cos(angle) * off);
        float dx = tx - x, dz = tz - z, length = MathF.Sqrt(dx * dx + dz * dz);
        float speed = chase.Speed * 1000 / Math.Max(1, PacedMs(1000));
        long ms = Math.Min(PacedMs(chase.EveryMs), (long)(length / Math.Max(0.1f, speed) * 1000));
        o.EndMs = now + ms;
        (o.DirX, o.DirZ) = length < 0.01f ? (0f, 0f) : (dx / length * speed, dz / length * speed);
        o.Unit.Face = MonsterService.Angle(x, z, tx, tz);
        var move = HuntMove(o, now);
        await _world.MoveUnitAsync(o.Unit, new MovementChangeNtf { Uid = o.Unit.Uid, TransType = MovementTransitionType.MoveTransNormal, MovementInfo = move });
    }

    /// <summary>The rest of a hunting object's walk from where it is now (also what a viewer arriving now is sent).</summary>
    private static MovementInfo HuntMove(TrialUnit o, long now)
    {
        var (x, z) = HuntPosition(o, now);
        long left = Math.Max(0, o.EndMs - now);
        float speed = MathF.Sqrt(o.DirX * o.DirX + o.DirZ * o.DirZ);
        var move = new MovementInfo { Pos = new Vec3 { X = x, Y = o.Unit.Y, Z = z }, ServerTime = now, Face = o.Unit.Face };
        if (left > 0 && speed > 0)
        {
            move.MoveType = MovementType.MoveTypeWalk;
            move.MoveDuration = (int)left;
            move.MovementWalk = new MovementWalk { Dir = o.Unit.Face, Speed = speed, Acc = 0, EndHeight = o.Unit.Y };
        }
        if (o.Unit is SceneActorUnit actor) actor.ActiveMove = move;
        return move;
    }

    /// <summary>Each tick: the hunting objects move on (a new walk when their turn comes, unless the window is closing),
    /// and a player one of them reaches takes the trial's fail outcome at once, once a trial.</summary>
    private async Task TrialHuntsAsync(Attempt a, TrialRun run, bool newWalks = true)
    {
        if (run.Over) return;
        var hunters = run.Objects.Where(o => !o.Gone && o.Spec.Chase != null).ToArray();
        if (hunters.Length == 0) return;
        long now = _loop.NowMs;
        foreach (var o in hunters)
        {
            if (newWalks && now >= o.StartMs + PacedMs(o.Spec.Chase!.EveryMs)) await HuntAsync(a, run, o);
            else
            {
                (o.Unit.X, o.Unit.Z) = HuntPosition(o, now);
                HuntMove(o, now);
            }
        }
        float radius = Math.Max(1, run.Trial.Radius);
        var fighters = Fighters(a);
        GameSession[] caught = [.. fighters.Where(p => !run.Swept.Contains(p) && Where(p) is var (x, z) && hunters.Any(o =>
            MonsterService.Distance(o.Unit.X, o.Unit.Z, x, z) <= radius))];
        if (caught.Length == 0 || !TrialLive(a, run)) return;
        run.Swept.UnionWith(caught);
        await TrialOutcomeAsync(a, run, run.Trial.Fail with { Who = Who.Failing }, caught, fighters, 1);
    }

    // ---- shuffles ----

    /// <summary>Schedules a spec's swaps: two of its standing objects trade places, each on the displacement effect.</summary>
    private void StartShuffle(Attempt a, TrialRun run, ReconstructedDungeons.TrialObject spec, ReconstructedDungeons.TrialShuffle shuffle)
    {
        for (int i = 0; i < shuffle.Swaps; i++)
            TrialLater(a, shuffle.StartMs + i * shuffle.EveryMs, () => SwapAsync(a, run, spec, shuffle));
    }

    private static bool Standing(MonsterUnit m) => !m.Dead && m.Hp > 0 && !m.Removed;

    private async Task SwapAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialObject spec, ReconstructedDungeons.TrialShuffle shuffle)
    {
        if (!TrialLive(a, run)) return;
        var standing = run.Objects.Where(o => ReferenceEquals(o.Spec, spec) && !o.Gone && o.Unit is MonsterUnit m && Standing(m))
            .OrderBy(_ => Random.Shared.Next()).Take(2).Select(o => (MonsterUnit)o.Unit).ToArray();
        if (standing is not [var first, var second]) return;
        var (fx, fz, sx, sz) = (first.X, first.Z, second.X, second.Z);
        int ms = (int)PacedMs(shuffle.MoveMs);
        await _combat.Effects.DashBossAsync(first, (int)shuffle.Skill, shuffle.Effect, ms, sx - fx, sz - fz);
        if (TrialLive(a, run) && Standing(second))
            await _combat.Effects.DashBossAsync(second, (int)shuffle.Skill, shuffle.Effect, ms, fx - sx, fz - sz);
    }

    // ---- early blasts ----

    /// <summary>Picks a spec's early objects, marks them (their buff, the start glow and the short circle; the others the
    /// long circle) and schedules their blast.</summary>
    private async Task StartFuseAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialObject spec, ReconstructedDungeons.TrialFuse fuse)
    {
        var mine = run.Objects.Where(o => ReferenceEquals(o.Spec, spec) && !o.Gone).ToArray();
        foreach (var o in mine.OrderBy(_ => Random.Shared.Next()).Take(Math.Min(fuse.Count, Math.Max(0, mine.Length - 1))))
            o.Early = true;
        foreach (var o in mine)
        {
            if (o.Early && fuse.Buff > 0 && o.Unit is SceneActorUnit actor)
                await SetActorBuffsAsync(actor, [.. actor.Buffs.Select(b => b.ConfigId), fuse.Buff]);
            if (o.Early && fuse.Glow > 0) await ObjectGfxAsync(run, o, fuse.Glow);
            int gfx = o.Early ? fuse.EarlyGfx : fuse.LateGfx;
            if (gfx > 0) await ObjectGfxAsync(run, o, gfx);
        }
        TrialLater(a, fuse.AtMs, () => BlowEarlyAsync(a, run, spec));
    }

    /// <summary>A gfx on a trial object (LC_PerformEffect_Mgr.NormalGfx on the unit the source names).</summary>
    private Task ObjectGfxAsync(TrialRun run, TrialUnit o, int gfx) => _world.ToUnitViewersAsync(o.Unit, CombatService.SkillEffect,
        new SkillEffectDisplayNotify
        {
            SourceId = o.Unit.Uid, MasterId = run.Boss.Uid, TargetId = o.Unit.Uid, EffectId = gfx, EffectType = CombatService.DisplayGfx,
            TargetPos = new Vec3 { X = o.Unit.X, Y = o.Unit.Y, Z = o.Unit.Z }, SkillId = run.Trial.Fail.Skill,
        });

    /// <summary>The early objects go off: whoever stands within the trial's radius of one takes the fail outcome (again at
    /// the window's end if a late one reaches them too); they are gone.</summary>
    private async Task BlowEarlyAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialObject spec)
    {
        if (!TrialLive(a, run)) return;
        var early = run.Objects.Where(o => ReferenceEquals(o.Spec, spec) && o.Early && !o.Gone).ToArray();
        if (early.Length == 0) return;
        var fighters = Fighters(a);
        float radius = run.Trial.Radius;
        GameSession[] caught = [.. fighters.Where(p => Where(p) is var (x, z) && early.Any(o => InTrialArea(o, radius, x, z)))];
        foreach (var o in early) o.Gone = true;
        foreach (var o in early) await _instances.RemovePropAsync(a.Room, o.Unit);
        if (caught.Length > 0 && TrialLive(a, run)) await TrialOutcomeAsync(a, run, run.Trial.Fail with { Who = Who.Failing }, caught, fighters, 1);
    }
}
