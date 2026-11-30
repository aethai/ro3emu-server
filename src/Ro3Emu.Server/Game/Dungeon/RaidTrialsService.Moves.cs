using Romsg;
using Ro3Emu.Server.Maps;
using Who = Ro3Emu.Server.Game.ReconstructedDungeons.TrialWho;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Moonlight Flower's trial mechanics (raid-trials.json "chase", "shuffle", "fuse"), inferred in their numbers; nothing
/// here knows a boss.
/// A hunting object (her Spotlight Projectile 4380006, a bullet unit, NPCConfig _iNPCType 10, which the client moves by
/// the movement sync, LC_Movement_BulletPathAgent) walks again and again toward its player (tip 5006 "Moonlight Flower is
/// preparing to select a target. Stay out of the moonlight!").
/// A shuffle trades two objects' places in view on the skill's displacement (Bell Charge Shuffle 4380601: show 43806's
/// EffectData 4380616, m_bMovement, 500 ms; guide 1050801 "destroy the Bell that was initially charged").
/// A fuse sets some objects off early (Four-Corner Bell 4380801: show 43808 has the warning circle
/// fx_moonlight_skill4_yujingquan twice, 4380878 for 6 s and 4380877 for 12 s; tip 5008 "Prioritize avoiding the
/// charged Bells! They'll explode sooner").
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
    private async Task StartHuntsAsync(TrialRun run, GameSession[] fighters)
    {
        int next = 0;
        foreach (var o in run.Objects.Where(o => o.Spec.Chase != null))
        {
            o.Hunted = fighters.Length > 0 ? fighters[next++ % fighters.Length] : null;
            (o.FromX, o.FromZ, o.StartMs, o.EndMs) = (o.Unit.X, o.Unit.Z, _loop.NowMs, _loop.NowMs);
            await HuntAsync(o);
        }
    }

    /// <summary>A walk from where the object is toward where its player stands now (at most until its next turn).</summary>
    private async Task HuntAsync(TrialUnit o)
    {
        long now = _loop.NowMs;
        var (x, z) = HuntPosition(o, now);
        (o.Unit.X, o.Unit.Z) = (x, z);
        if (o.Hunted is not { Dead: false } player || o.Spec.Chase is not { Speed: > 0 } chase) return;
        float dx = player.Position.X - x, dz = player.Position.Z - z, length = MathF.Sqrt(dx * dx + dz * dz);
        float speed = chase.Speed * 1000 / Math.Max(1, PacedMs(1000));
        long ms = Math.Min(PacedMs(chase.EveryMs), (long)(length / Math.Max(0.1f, speed) * 1000));
        (o.FromX, o.FromZ, o.StartMs, o.EndMs) = (x, z, now, now + ms);
        (o.DirX, o.DirZ) = length < 0.01f ? (0f, 0f) : (dx / length * speed, dz / length * speed);
        float face = MonsterService.Angle(x, z, player.Position.X, player.Position.Z);
        o.Unit.Face = face;
        var move = new MovementInfo
        {
            Pos = new Vec3 { X = x, Y = o.Unit.Y, Z = z }, ServerTime = now, MoveDuration = (int)Math.Max(1, ms), Face = face,
            MoveType = MovementType.MoveTypeWalk,
            MovementWalk = new MovementWalk { Dir = face, Speed = ms > 0 ? speed : 0, Acc = 0, EndHeight = o.Unit.Y },
        };
        if (o.Unit is SceneActorUnit actor) actor.ActiveMove = move;
        await _world.MoveUnitAsync(o.Unit, new MovementChangeNtf { Uid = o.Unit.Uid, TransType = MovementTransitionType.MoveTransNormal, MovementInfo = move });
    }

    /// <summary>Each tick: the hunting objects move on (a new walk when their turn comes), and a player one of them reaches
    /// takes the trial's fail outcome at once, once a trial.</summary>
    private async Task TrialHuntsAsync(Attempt a, TrialRun run)
    {
        if (run.Over) return;
        var hunters = run.Objects.Where(o => !o.Gone && o.Spec.Chase != null).ToArray();
        if (hunters.Length == 0) return;
        long now = _loop.NowMs;
        foreach (var o in hunters)
        {
            if (now >= o.StartMs + PacedMs(o.Spec.Chase!.EveryMs)) await HuntAsync(o);
            else (o.Unit.X, o.Unit.Z) = HuntPosition(o, now);
        }
        float radius = Math.Max(1, run.Trial.Radius);
        var fighters = Fighters(a);
        GameSession[] caught = [.. fighters.Where(p => !run.Swept.Contains(p) && hunters.Any(o =>
            MonsterService.Distance(o.Unit.X, o.Unit.Z, p.Position.X, p.Position.Z) <= radius))];
        if (caught.Length == 0) return;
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

    private async Task SwapAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialObject spec, ReconstructedDungeons.TrialShuffle shuffle)
    {
        if (!ReferenceEquals(a.Raid?.Active, run) || run.Over) return;
        var standing = run.Objects.Where(o => ReferenceEquals(o.Spec, spec) && !o.Gone && o.Unit is MonsterUnit { Dead: false, Hp: > 0 })
            .OrderBy(_ => Random.Shared.Next()).Take(2).Select(o => (MonsterUnit)o.Unit).ToArray();
        if (standing is not [var first, var second]) return;
        var (fx, fz, sx, sz) = (first.X, first.Z, second.X, second.Z);
        int ms = (int)PacedMs(shuffle.MoveMs);
        await _combat.Effects.DashBossAsync(first, (int)shuffle.Skill, shuffle.Effect, ms, sx - fx, sz - fz);
        await _combat.Effects.DashBossAsync(second, (int)shuffle.Skill, shuffle.Effect, ms, fx - sx, fz - sz);
    }

    // ---- early blasts ----

    /// <summary>Picks a spec's early objects, marks them (their buff and the short circle, the others the long one) and
    /// schedules their blast.</summary>
    private async Task StartFuseAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialObject spec, ReconstructedDungeons.TrialFuse fuse)
    {
        var mine = run.Objects.Where(o => ReferenceEquals(o.Spec, spec) && !o.Gone).ToArray();
        foreach (var o in mine.OrderBy(_ => Random.Shared.Next()).Take(Math.Min(fuse.Count, Math.Max(0, mine.Length - 1))))
            o.Early = true;
        foreach (var o in mine)
        {
            if (o.Early && fuse.Buff > 0 && o.Unit is SceneActorUnit actor)
                await SetActorBuffsAsync(actor, [.. actor.Buffs.Select(b => b.ConfigId), fuse.Buff]);
            int gfx = o.Early ? fuse.EarlyGfx : fuse.LateGfx;
            if (gfx > 0) await FuseGfxAsync(run, o, gfx);
        }
        TrialLater(a, fuse.AtMs, () => BlowEarlyAsync(a, run, spec));
    }

    private Task FuseGfxAsync(TrialRun run, TrialUnit o, int gfx) => _world.ToUnitViewersAsync(o.Unit, CombatService.SkillEffect,
        new SkillEffectDisplayNotify
        {
            SourceId = o.Unit.Uid, MasterId = run.Boss.Uid, TargetId = o.Unit.Uid, EffectId = gfx, EffectType = CombatService.DisplayGfx,
            TargetPos = new Vec3 { X = o.Unit.X, Y = o.Unit.Y, Z = o.Unit.Z }, SkillId = run.Trial.Fail.Skill,
        });

    /// <summary>The early objects go off: whoever stands within the trial's radius of one takes the fail outcome (again at
    /// the window's end if a late one reaches them too); they are gone.</summary>
    private async Task BlowEarlyAsync(Attempt a, TrialRun run, ReconstructedDungeons.TrialObject spec)
    {
        if (!ReferenceEquals(a.Raid?.Active, run) || run.Over) return;
        var early = run.Objects.Where(o => ReferenceEquals(o.Spec, spec) && o.Early && !o.Gone).ToArray();
        if (early.Length == 0) return;
        var fighters = Fighters(a);
        float radius = run.Trial.Radius;
        GameSession[] caught = [.. fighters.Where(p => early.Any(o => InTrialArea(o, radius, p.Position.X, p.Position.Z)))];
        foreach (var o in early)
        {
            o.Gone = true;
            await _instances.RemovePropAsync(a.Room, o.Unit);
        }
        if (caught.Length > 0) await TrialOutcomeAsync(a, run, run.Trial.Fail with { Who = Who.Failing }, caught, fighters, 1);
    }
}
