using System.Collections.Concurrent;
using System.Text.Json;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Echo Resonance effects of the active Soul Echo plan. Lua_CFG_EmblemMarkConfig.GetAttrWithMarkAndNum (:66-111) collects
/// every stage of a mark whose _iMarkNum the lit count meets, so stages are cumulative: 10 marks hold stages 1, 2 and 3.
/// Each stage's _kBasicAttribute pairs and _kSpecialAttribute SpecialEffectConfig rows apply. In this export the
/// stage-1 rows are Attr1CountAddAttr2ForJob (15) and stages 2-3 are SkillInUse (6); this file interprets only those
/// (and plain Attr, 1), separately from the equipment-owned operations in EquipmentStunts.
/// </summary>
public sealed partial class EmblemService
{
    private const int OpAttr = 1, OpSkillInUse = 6, OpAttrForJob = 15;

    /// <summary>An EmblemMarkConfig stage row as the resonance reads it: its mark and the lit count it needs, its season
    /// power, its _kBasicAttribute pairs and the operations of its _kSpecialAttribute SpecialEffectConfig rows.</summary>
    private sealed record MarkStage(long Mark, long Needed, long Power, (long Id, double Value)[] Basic, long[][] Ops);

    /// <summary>Every stage row in table order, parsed once: the stat sheet reads the resonance several times per build,
    /// and walking and parsing the whole table each time was a fifth of building it.</summary>
    private static MarkStage[] Stages(GameData data) => data.Derived("EmblemMarkStages", static data =>
    {
        var stages = new List<MarkStage>();
        foreach (var row in EmblemMarkConfig.All(data))
        {
            if (row.MarkStage <= 0 || row.EmblemMarkId is not (> 0 and var mark)) continue;
            var ops = new List<long[]>();
            foreach (long id in row.SpecialAttribute)
                if (SpecialEffectConfig.Get(data, id) is { } effect)
                    ops.AddRange(effect.SpecialEffect);
            var basic = row.BasicAttribute is { ValueKind: JsonValueKind.Array } list
                ? list.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2)
                    .Select(p => ((long)(GameData.Number(p[0]) ?? 0), GameData.Number(p[1]) ?? 0)).ToArray()
                : [];
            stages.Add(new MarkStage(mark, row.MarkNum, row.SeasonPower, basic, [.. ops]));
        }
        return stages.ToArray();
    });

    /// <summary>The stages reached by the given echoes, every stage up to the highest (cumulative).</summary>
    private static IEnumerable<MarkStage> ReachedStages(IEnumerable<InvItem> worn, GameData data)
    {
        var marks = MarkCounts(worn, data);
        if (marks.Count == 0) yield break;
        foreach (var stage in Stages(data))
            if (marks.TryGetValue(stage.Mark, out int lit) && lit >= stage.Needed) yield return stage;
    }

    /// <summary>
    /// Reached stages' EmblemMarkConfig._iSeasonPower, added to the plan's season power. No client code reads it: the
    /// config loader keeps it as kMarkStage.iPower (Lua_CFG_EmblemMarkConfig.lua:57-61) and nothing consumes that, while
    /// the item score (LC_EmblemHelper.GetEmblemScore) has no stage term. A power column only the server reads is taken
    /// as the plan's stage bonus (inferred).
    /// </summary>
    private static long StagePower(IEnumerable<InvItem> worn, GameData data) =>
        ReachedStages(worn, data).Sum(stage => stage.Power);

    private static IEnumerable<long[]> ResonanceOps(GameSession session, GameData data) =>
        ReachedStages(Worn(session), data).SelectMany(stage => stage.Ops);

    /// <summary>
    /// SkillInUse (6) of the reached stages: the SkillConfig rows whose _iJob is 0 or in the role's job line, the filter
    /// LC_SpecialEffectHelper (:50-88) applies before naming one. These are season profession-skill variants (e.g.
    /// 11130101 "Dragon's Descent") whose described behaviour has no config operation of its own: the skill forms they
    /// switch to are EmblemService.ResonanceEffects', the cast and kill rules ResonancePassives'. A held passive row's
    /// _kAttri applies too, like CombatService.PassiveAttributes (empty in every current row).
    /// Holding the row exactly while the stage is reached is inferred timing.
    /// </summary>
    internal IEnumerable<int> ResonanceSkills(GameSession session) => ResonanceSkills(session, ResonanceOps(session, _data));

    private IEnumerable<int> ResonanceSkills(GameSession session, IEnumerable<long[]> ops)
    {
        if (session.Progress == null) yield break;
        long[][] held = [.. ops.Where(op => op.Length >= 2 && op[0] == OpSkillInUse).DistinctBy(op => op[1])];
        if (held.Length == 0) yield break;
        var line = JobLine(session.Progress.Career, _data);
        foreach (var op in held)
            if (HeldSkills(_data).TryGetValue(op[1], out var skill) && (skill.Job == 0 || line.Contains(skill.Job)))
                yield return (int)op[1];
    }

    /// <summary>A SkillInUse row as the resonance reads it: its _iJob and, for a passive (_iBasicType 0), its _kAttri pairs.</summary>
    private sealed record HeldSkill(long Job, (long Id, double Value)[] Attri);

    private static Dictionary<long, HeldSkill> HeldSkills(GameData data) => data.Derived("EmblemResonanceSkills", static data =>
        Stages(data).SelectMany(stage => stage.Ops).Where(op => op.Length >= 2 && op[0] == OpSkillInUse).Select(op => op[1]).Distinct()
            .Where(id => SkillConfig.Get(data, id) != null).ToDictionary(id => id, id =>
            {
                var row = SkillConfig.Get(data, id)!.Value;
                return new HeldSkill(row.Job, row.BasicType == 0
                    ? [.. row.Attri.Where(attr => attr.Length >= 2).Select(attr => (attr[0], (double)attr[1]))] : []);
            }));

    /// <summary>The career and its parents (JobConfig._iParentId), kept per career: every sheet build asks.</summary>
    private static HashSet<long> JobLine(int career, GameData data) =>
        data.Derived("EmblemJobLines", static _ => new ConcurrentDictionary<int, HashSet<long>>()).GetOrAdd(career, static (start, data) =>
        {
            var line = new HashSet<long>();
            for (long c = start; c > 0 && line.Count < 8 && line.Add(c);) c = JobConfig.Get(data, c)?.ParentId ?? 0;
            return line;
        }, data);

    /// <summary>Raw contributions of the resonance: stage _kBasicAttribute, Attr (1) and held SkillInUse rows' _kAttri.</summary>
    private IEnumerable<(long Id, double Value)> ResonanceAttributes(GameSession session)
    {
        MarkStage[] reached = [.. ReachedStages(Worn(session), _data)]; // one walk over the worn echoes: this runs on every sheet build
        if (reached.Length == 0) yield break;
        foreach (var stage in reached)
            foreach (var attr in stage.Basic) yield return attr;
        foreach (var op in reached.SelectMany(stage => stage.Ops))
            if (op.Length == 3 && op[0] == OpAttr) yield return (op[1], op[2]);
        foreach (int skill in ResonanceSkills(session, reached.SelectMany(stage => stage.Ops)))
            if (HeldSkills(_data).TryGetValue(skill, out var held))
                foreach (var attr in held.Attri) yield return attr;
    }

    /// <summary>
    /// Attr1CountAddAttr2ForJob (15) [15, career, attr1, step, attr2, perStep, cap]: only for the exact career, then
    /// min(floor(attr1 / step) * perStep, cap) of attr2, as LC_SpecialEffectHelper._generateAttr1CountAddAttr2ForJobDesc
    /// (:2674-2744) previews it from TryGetAttrValue(attr1, true, true), the final value. (inferred) It reads the sheet
    /// after the equipment conversions, once, and enters the raw contributions like EquipmentStunts' type 8.
    /// </summary>
    internal static StatSheet ApplyResonanceConversions(GameSession session, Dictionary<int, double> raw, StatSheet sheet, GameData data)
    {
        if (session.Progress == null) return sheet;
        bool changed = false;
        foreach (var op in ResonanceOps(session, data))
        {
            if (op.Length != 7 || op[0] != OpAttrForJob || op[1] != session.Progress.Career) continue;
            long step = op[3];
            double value = step <= 0 ? 0 : Math.Min(Math.Floor((double)sheet[(int)op[2]] / step) * op[5], op[6]);
            if (value == 0) continue;
            raw[(int)op[4]] = raw.GetValueOrDefault((int)op[4]) + value;
            changed = true;
        }
        return changed ? StatCalculator.Compute(raw, data) : sheet;
    }
}
