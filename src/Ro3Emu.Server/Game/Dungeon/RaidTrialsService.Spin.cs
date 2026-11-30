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
        o.SpinCheckedMs = now;
        o.SpinEndMs = run.EndsAtMs;
        o.SpinSpeed = angleSpeed;
        o.SpinCheckedAngle = 0f;
        o.SpinActive = true;
        o.SpinSeen.Clear();
        // Everyone in the scene saw it fire, the fallen too (revived mid-turn they can still be swept); a player who loads
        // in later never did. Damage still reaches only the living fighters.
        o.SpinResume.Clear();
        foreach (var p in Present(a).Where(m => a.Loaded.Contains(m) && !m.SceneLoading))
        {
            o.SpinSeen[p] = (p.Position.X, p.Position.Z);
            if (p.Dead) o.SpinResume.Add(p); // judged from when they are seen up again
        }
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
    /// player who saw it fire and whom one of its arms swept since the previous check, at most once per trial. The turn
    /// and the player's walk are judged together in steps of at most <see cref="SpinStepDegrees"/>, so a player who keeps
    /// just behind a beam is not caught by the arc it already cleared.</summary>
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
            float curDelta = SpinDelta(o, now);
            o.Unit.Face = NormalizeAngle(o.SpinStartFace + curDelta);
            // A player down now is not judged; once up again, only from then on (not for the turn while it was down).
            foreach (var down in o.SpinSeen.Keys.Where(p => !fighters.Contains(p)).ToArray())
            {
                o.SpinSeen[down] = (down.Position.X, down.Position.Z);
                o.SpinResume.Add(down);
            }
            bool over = now >= o.SpinEndMs;
            // Of the walks since the last check, only the part before the beam ended counts (a late verdict included).
            float walkShare = over && now > o.SpinCheckedMs ? Math.Clamp((o.SpinEndMs - o.SpinCheckedMs) / (float)(now - o.SpinCheckedMs), 0, 1) : 1;
            foreach (var p in fighters)
                if (!run.Swept.Contains(p) && !caught.Contains(p) && SweptAlongTheWay(o, p, o.SpinCheckedAngle, curDelta, over, walkShare))
                    caught.Add(p);
            (o.SpinCheckedAngle, o.SpinCheckedMs) = (curDelta, now);
            if (over) o.SpinActive = false; // its last stretch is judged: never again
        }
        if (caught.Count == 0 || !TrialLive(a, run)) return;
        run.Swept.UnionWith(caught);
        await TrialOutcomeAsync(a, run, run.Trial.Fail with { Who = Who.Failing }, caught, fighters, 1);
    }

    /// <summary>How far a spinning object has turned at <paramref name="now"/>.</summary>
    private static float SpinDelta(TrialUnit o, long now) =>
        o.SpinSpeed * Math.Clamp(now - o.SpinStartMs, 0, Math.Max(0, o.SpinEndMs - o.SpinStartMs)) / 1000f;

    /// <summary>A player who falls during a turning beam (CombatService.PlayerDied) is judged, once up again, only from
    /// that moment on: whenever and however fast they come back, never for the turn while they were down.</summary>
    private Task SpinFellAsync(GameSession p)
    {
        if (Active(p)?.Raid?.Active is not { Over: false } run) return Task.CompletedTask;
        foreach (var o in run.Objects.Where(o => o.SpinActive && o.SpinSeen.ContainsKey(p))) o.SpinResume.Add(p);
        return Task.CompletedTask;
    }

    /// <summary>The turn between two looks at the beam and the player together (inferred): at 1 degree the beam's end moves
    /// 0.6 m at 35 m and a running player about 0.3 m, well under its 3 m width, so nothing slips between two looks.</summary>
    private const float SpinStepDegrees = 1;

    /// <summary>Whether a player who saw the beam fire was in it at some moment between two checks: the beam's turn and
    /// the player's walk from where it stood at the last check, both taken at the same moments.</summary>
    internal static bool SweptAlongTheWay(TrialUnit o, GameSession p, float prevDelta, float curDelta, bool over = false,
        float walkShare = 1)
    {
        if (!o.SpinSeen.TryGetValue(p, out var from)) return false;
        var spin = o.Spec.Spin!;
        o.SpinSeen[p] = (p.Position.X, p.Position.Z);
        // Where the walk had got to when the beam ended (all of it while the beam still turns).
        float x = from.X + (p.Position.X - from.X) * walkShare, z = from.Z + (p.Position.Z - from.Z) * walkShare;
        if (o.SpinResume.Contains(p))
        {
            if (over) return false; // back up only once the beam was gone: it stays flagged for any later look too
            o.SpinResume.Remove(p);
            (prevDelta, from) = (curDelta, (x, z)); // back up: from now on, never for the turn behind them
        }
        int steps = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(curDelta - prevDelta) / SpinStepDegrees));
        for (int i = 0; i <= steps; i++) // from the moment of the last check (the firing itself, the first time)
        {
            float t = (float)i / steps, angle = prevDelta + (curDelta - prevDelta) * t;
            float px = from.X + (x - from.X) * t, pz = from.Z + (z - from.Z) * t;
            if (SpinBeamHit(o.Unit.X, o.Unit.Z, o.SpinStartFace, angle, angle, spin.Beams, spin.Length, spin.Width, px, pz))
                return true;
        }
        return false;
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
