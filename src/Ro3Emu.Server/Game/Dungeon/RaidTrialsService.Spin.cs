using Romsg;
using Ro3Emu.Server.Maps;
using Who = Ro3Emu.Server.Game.ReconstructedDungeons.TrialWho;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Rotating beam trial objects (raid-trials.json "spin"; Pharaoh's Eye of the Pyramid Death Ray, guide 1050701).
/// The emitter shows a ground warning rectangle along its line (EffectData 4375109, 70 x 3 m, 2.5 s), then fires its
/// radial laser VFX (EffectData 4375102, two fx_pharaoh_skill_laser.prefab beams at 0 and 180 deg, 7 s, bound to DRoot
/// with default FollowPosAndRot) and smoothly rotates via 31085 ContinueTurningChangeNtf (LC_Movement_PathListAgent.OnTurning).
/// Each tick checks the continuous swept arc between the previous and current angle so fast sweeps never tunnel past a player.
/// </summary>
public sealed partial class RaidTrialsService
{
    /// <summary>Starts a spinning beam object: shows its ground warnings now, then fires its beams and begins turning.</summary>
    private async Task StartSpinAsync(Attempt a, TrialRun run, TrialUnit o)
    {
        if (o.Spec.Spin is not { } spin) return;
        o.SpinStartFace = NormalizeAngle(o.Unit.Face);
        o.Unit.Face = o.SpinStartFace;
        await _world.ShowFromAfarAsync(o.Unit);
        foreach (int warnEffect in spin.WarnEffects)
            if (warnEffect > 0)
                await ObjectWarningRangeAsync(run, o, warnEffect);
        int sign = Random.Shared.Next(2) == 0 ? 1 : -1;
        if (spin.WarnMs <= 0) await BeginSpinBeamAsync(a, run, o, sign);
        else TrialLater(a, spin.WarnMs, () => BeginSpinBeamAsync(a, run, o, sign));
    }

    /// <summary>Fires the beam VFX on the emitter and broadcasts its continuous rotation for the rest of the window.</summary>
    private async Task BeginSpinBeamAsync(Attempt a, TrialRun run, TrialUnit o, int sign)
    {
        if (!TrialLive(a, run) || o.Gone || o.Spec.Spin is not { } spin) return;
        long now = _loop.NowMs;
        long durationMs = run.EndsAtMs - now;
        if (durationMs <= 0) return;
        float angleSpeed = sign * spin.Degrees * 1000f / durationMs;
        o.SpinStartMs = now;
        o.SpinEndMs = run.EndsAtMs;
        o.SpinSpeed = angleSpeed;
        o.SpinCheckedAngle = 0f;
        o.SpinActive = true;
        var turning = new ContinueTurningInfo
        {
            Face = o.SpinStartFace,
            ServerTime = now,
            AngleSpeed = angleSpeed,
            TurnDuration = (int)Math.Min(int.MaxValue, durationMs),
        };
        if (o.Unit is SceneActorUnit actor) actor.ActiveTurning = turning;
        if (spin.BeamEffect > 0) await ObjectGfxAsync(run, o, spin.BeamEffect);
        await _world.ToUnitViewersAsync(o.Unit, WorldEffectsService.Turning, new ContinueTurningChangeNtf
        {
            Uid = o.Unit.Uid,
            TurningInfo = turning,
        });
    }

    /// <summary>Each tick (and once as the window closes): advances every active spinning beam's facing and punishes any
    /// fighter swept by one of its arms since the previous check, at most once per trial.</summary>
    private async Task TrialSpinsAsync(Attempt a, TrialRun run)
    {
        if (run.Over) return;
        var spinners = run.Objects.Where(o => !o.Gone && o.SpinActive && o.Spec.Spin != null).ToArray();
        if (spinners.Length == 0) return;
        long now = _loop.NowMs;
        var fighters = Fighters(a);
        var caught = new List<GameSession>();
        foreach (var o in spinners)
        {
            var spin = o.Spec.Spin!;
            float elapsedSec = Math.Clamp(now - o.SpinStartMs, 0, Math.Max(0, o.SpinEndMs - o.SpinStartMs)) / 1000f;
            float curDelta = o.SpinSpeed * elapsedSec;
            float prevDelta = o.SpinCheckedAngle;
            o.Unit.Face = NormalizeAngle(o.SpinStartFace + curDelta);
            foreach (var p in fighters)
                if (!run.Swept.Contains(p) && !caught.Contains(p) && SpinBeamHit(o.Unit.X, o.Unit.Z, o.SpinStartFace,
                    prevDelta, curDelta, spin.Beams, spin.Length, spin.Width, p.Position.X, p.Position.Z))
                    caught.Add(p);
            o.SpinCheckedAngle = curDelta;
        }
        if (caught.Count == 0 || !TrialLive(a, run)) return;
        run.Swept.UnionWith(caught);
        await TrialOutcomeAsync(a, run, run.Trial.Fail with { Who = Who.Failing }, caught, fighters, 1);
    }

    /// <summary>Sends a WarningRange effect (31119) centered on a trial object at its current facing.</summary>
    private Task ObjectWarningRangeAsync(TrialRun run, TrialUnit o, int effectId) =>
        _world.ToUnitViewersAsync(o.Unit, CombatService.SkillEffect, new SkillEffectDisplayNotify
        {
            SourceId = o.Unit.Uid,
            MasterId = o.Unit.Uid,
            TargetId = 0,
            EffectId = effectId,
            EffectType = SkillCastingService.DisplayWarningRange,
            TargetPos = new Vec3 { X = o.Unit.X, Y = o.Unit.Y, Z = o.Unit.Z },
            Angle = NormalizeAngle(o.Unit.Face),
            SkillId = run.Trial.Fail.Skill,
        });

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

    private static float NormalizeAngle(float deg) => ((deg % 360f) + 360f) % 360f;

    private static float Wrap180(float deg)
    {
        float n = NormalizeAngle(deg);
        return n > 180f ? n - 360f : n;
    }
}
