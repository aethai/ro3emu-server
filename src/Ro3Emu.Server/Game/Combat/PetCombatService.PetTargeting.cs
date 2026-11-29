using System.Text.Json;
using System.Text.Json.Nodes;
using Romsg;
using Ro3Emu.Server.Data;

namespace Ro3Emu.Server.Game;

public sealed partial class PetCombatService
{
    internal static bool IsGuardianEffect(JsonElement row) => GameData.Int(row, "_iSystemType") == GuardianPetRules.EffectType
        || row.TryGetProperty("_ro3GuardianProc", out _);

    /// <summary>Whether a point is inside a skill row's area: monster selection for every skill, and a guardian's player
    /// targets. Guardian rows alone may carry the forward rectangle, inferred for Eve's final throw from its "ahead"
    /// description.
    /// (inferred) A missing _kRange is 3 m, a missing rectangle width 3 m (as BossSkillSets) and a fan without an angle 90
    /// degrees.
    /// A rectangle's _kRange is [length along the facing, width, ?, x offset, z offset] (Lua_CFG_SkillConfig.GetIndicatorOffset,
    /// GetIndicatorRange; Myriad Stars [1800,600] "18-meter by 4-meter", Stone Glyph Slash [2300,700] in BossSkillSets; the
    /// third value has no client reader). Rect360 runs from the caster along the aim (LC_SelectorManager centres it at caster
    /// + dir * length / 2) and an Arrow likewise (inferred); FixRect is centred on the caster's z offset, DragRect on the
    /// aimed point. The 0.5 m behind the caster and the 0.1 m edges are InBossArea's slack (inferred).</summary>
    internal static bool SkillAreaContains(JsonElement row, Vec3 origin, Vec3 requested, float face, Vec3 point) =>
        SkillArea.Of(row).Contains(origin, requested, face, point);

    /// <summary>
    /// A row's area fields (_iRelease, _iAreaHeightRange, _kRange, _ro3GuardianForwardRectangle), read once: a hit tests
    /// every nearby candidate, and reading them by name from the JSON row for each one was a tenth of the loop's JSON
    /// time at 200 players. Taken from the row itself, not cached by id: guardian and pet procs build rows that keep
    /// their _iID and change these fields.
    /// </summary>
    internal readonly record struct SkillArea(int Release, float Height, double[] Range, bool ForwardRectangle)
    {
        internal static SkillArea Of(JsonElement row) => new((int)GameData.Int(row, "_iRelease"), GameData.Int(row, "_iAreaHeightRange") / 100f,
            Numbers(row, "_kRange"), row.TryGetProperty("_ro3GuardianForwardRectangle", out _));

        internal bool Contains(Vec3 origin, Vec3 requested, float face, Vec3 point) =>
            AreaContains(Release, Height, Range, ForwardRectangle, origin, requested, face, point);
    }

    private static bool AreaContains(int release, float height, double[] range, bool forwardRectangle, Vec3 origin, Vec3 requested,
        float face, Vec3 point)
    {
        Vec3 center = release is SkillRelease.Lock or SkillRelease.DragRect or SkillRelease.DragCircle ? requested : origin;
        if (height > 0 && MathF.Abs(point.Y - center.Y) > height) return false;
        double radius = range.FirstOrDefault(300) / 100;
        var (forward, side) = FacingOffset(point.X - center.X, point.Z - center.Z, face);
        if (forwardRectangle)
            return Math.Abs(side) <= radius / 2 && forward >= 0 && forward <= range.ElementAtOrDefault(1) / 100;
        if (release is SkillRelease.FixRect or SkillRelease.Arrow or SkillRelease.Rect360 or SkillRelease.DragRect)
        {
            double width = range.Length > 1 && range[1] > 0 ? range[1] / 100 : 3;
            if (Math.Abs(side) > width / 2 + .1) return false;
            return release is SkillRelease.Arrow or SkillRelease.Rect360
                ? forward >= -.5 && forward <= radius + .1
                : Math.Abs(forward - range.ElementAtOrDefault(4) / 100) <= radius / 2 + .1;
        }
        // Shadow Break: "within a ${2}-meter radius centered ${1} meters in front of You", _kRange[3].
        if (release == SkillRelease.FixCircle && range.ElementAtOrDefault(3) > 0)
            return Math.Sqrt(Math.Pow(forward - range[3] / 100, 2) + side * side) <= radius + .1;
        return Distance(center, point) <= radius + .1 && (release != SkillRelease.Fan
            || Math.Atan2(Math.Abs(side), forward) <= (range.Length > 1 ? range[1] : 90) * Math.PI / 360);
    }

    internal GameSession[] GuardianPlayerTargets(GameSession source, ActiveSkillCast cast, Vec3 center)
    {
        var area = SkillArea.Of(cast.Row);
        return [.. _sessions.All().Where(p => CanPlayerHit(source, p) && area.Contains(cast.Origin, center, cast.Request.Face, p.Position))];
    }

    private long GuardianOwlTarget(GameSession source, GuardianPetRules.Skill pet, ActiveSkillCast cast)
    {
        var desc = Numbers(pet.Active, "_kDescData");
        if (desc.Length < 4) return 0;
        Vec3 center = FindMonster(source.WorldScene, cast.Request.TargetId)?.Pos
            ?? EventTarget(source, cast.Request.TargetId)?.Position ?? cast.Request.TargetPos ?? cast.Origin;
        return GuardianRandomEnemy(source, pet, cast, center, desc[3]);
    }

    private long GuardianRandomEnemy(GameSession source, GuardianPetRules.Skill pet, ActiveSkillCast cast, Vec3 center, double radius)
    {
        var node = GuardianPetRules.CopyObject(pet.Effect);
        node["_iRangeType"] = SkillRelease.Area; node["_iRelease"] = SkillRelease.DragCircle; node["_iTargetMax"] = int.MaxValue;
        node["_kRange"] = new JsonArray(radius * 100);
        var area = GuardianProcAction(source, pet, cast, JsonSerializer.SerializeToElement(node));
        var targets = SelectEnemies(source, area, center).Select(m => m.Uid)
            .Concat(GuardianPlayerTargets(source, area, center).Select(p => p.Role!.Id)).Order().ToArray();
        return targets.Length > 0 ? targets[Rolls.Proc(targets.Length)] : 0;
    }
}
