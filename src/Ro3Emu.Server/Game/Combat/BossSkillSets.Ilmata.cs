using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

public sealed partial class BossSkillSets
{
    /// <summary>
    /// Ilmata's Temple of Melody (Guild Challenge stage 1: 3011130 Easy, 3011120 Normal, 3011107 Hard). God of Nature -
    /// Ilmata runs "KunBenBoss_GVE" and Almagia, the whale circling the arena, "Kun_GVE" (NPCConfig _iAISpecial, with
    /// "_Easy"/"_Normal" for the lower stages). Their rows are the S01_gve01_skill* and S01_gve01kun_* blocks (inferred
    /// by the script logic; the scripts are server-only). Almagia's "Battle Royale" rows 6026000-6027000 belong to the
    /// Battle Royale whale, not to the stage.
    /// </summary>
    private const string IlmataFamily = "Ilmata ";

    /// <summary>Each script's id block; with a logic prefix, only its rows whose _kScriptLogic starts with it.</summary>
    private static readonly (string Ai, long From, long To, string Logic)[] IlmataFamilies =
    [
        ("KunBenBoss_GVE", 6001000, 6009999, ""),
        ("Kun_GVE", 6021000, 6025999, ""),
        // Stage 2's Ilmata on the whale's back: the S01_gve01_Stat2_skill* block repeats its rows under new ids instead of
        // "_2"/"_3" versions. (inferred) skill46-61 (6104600-6106100: Fin Formation ... Battle Royale Preparation, with Four
        // Elites 6105500) are the Easy boss's own set (3011121), skill01-39 the Hard one's (3011108); 6104400
        // "SeaMonsterATk6", the logic-less rows (6102700 "Player Anti-Air Cannon Fire", 6103500/6104200 "Hunter Spawn"/"Hunter
        // Death") and the cannons (6109xxx) belong to neither. The Easy stem goes first: the Hard one is its prefix.
        ("kunBenSecStatEasy", 6104600, 6106199, WhaleBackLogic),
        ("kunBenSecStat", 6100000, 6104399, WhaleBackLogic),
    ];

    /// <summary>
    /// A lower stage's version of a row is the base row's script logic + "_2" (Easy: "Harp Performance-Easy" 6008001
    /// S01_gve01_skill08_1_2) or "_3" (Normal: 6008002 S01_gve01_skill08_1_3); a stage casts its own version where there
    /// is one and the base row elsewhere, and the Hard stage (no suffix) only the base rows.
    /// </summary>
    private List<long>? IlmataRows(string ai, out string family)
    {
        family = "";
        foreach (var (stem, from, to, prefix) in IlmataFamilies)
        {
            if (!ai.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
            string variant = ai[stem.Length..].TrimStart('_').ToLowerInvariant();
            if (variant is not ("" or "easy" or "normal")) continue;
            family = IlmataFamily + ai;
            var logic = new Dictionary<long, string>();
            foreach (var (key, _) in data.Table("SkillConfig"))
                if (long.TryParse(key, out long id) && id >= from && id <= to && SkillConfig.Get(data, id) is { } skill
                    && skill.ScriptLogic.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    logic[id] = skill.ScriptLogic;
            // Shadow of Irmata's own rows (NPCConfig _kSkills of 6000021/6000040: 6003300/6003301) are not the boss's.
            foreach (var npc in NPCConfig.All(data)) foreach (long listed in npc.Skills) logic.Remove(listed);
            var bases = logic.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            string own = variant switch { "easy" => "_2", "normal" => "_3", _ => "" };
            var replaced = logic.Values.Where(l => own.Length > 0 && l.EndsWith(own, StringComparison.Ordinal) && bases.Contains(l[..^2]))
                .Select(l => l[..^2]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return [.. logic.Where(r => IlmataVariant(r.Value, bases) is var v && (v.Length == 0 ? !replaced.Contains(r.Value) : v == own))
                .Select(r => r.Key).Order()];
        }
        return null;
    }

    /// <summary>A phase no boss reaches: the row stays in the set for a script's forced cast and out of the rotation.</summary>
    internal const int ScriptOnly = int.MaxValue;

    /// <summary>(inferred) The rows the Temple of Melody's script casts at its HP thresholds (ScriptedDungeonService.Melody):
    /// Harp Performance (S01_gve01_skill08), Opening Movement (skill09), Kun Water Wall (kun_skill03) and Kun Water Vortex
    /// (kun_skill04). A recording of an Easy run shows each only at its threshold, never in the rotation.</summary>
    internal static readonly string[] IlmataScriptStems =
        ["S01_gve01_skill08_", "S01_gve01_skill09_", "S01_gve01kun_skill03_", "S01_gve01kun_skill04_"];

    /// <summary>(inferred) Stage 2's rows that are no move of the rotation: the clouds, the airship monsters and the four
    /// elites (WhaleBackService casts them), the slide's and the chase's preparations (skill09/10, 60/61: the scene changes
    /// of ScriptedDungeonService.WhaleEscapes), Aggro Control (skill25, no show or action) and the normal attacks (skill12,
    /// BossNormalAttacks).</summary>
    private const string WhaleBackLogic = "S01_gve01_Stat2_";

    internal static readonly string[] WhaleBackScriptStems =
    [
        "S01_gve01_Stat2_skill08_", "S01_gve01_Stat2_skill31_", "S01_gve01_Stat2_skill45_", "S01_gve01_Stat2_skill32_",
        "S01_gve01_Stat2_skill55_", "S01_gve01_Stat2_skill09_", "S01_gve01_Stat2_skill10_", "S01_gve01_Stat2_skill60_",
        "S01_gve01_Stat2_skill61_", "S01_gve01_Stat2_skill25_", "S01_gve01_Stat2_skill12_",
    ];

    private static bool IlmataScriptOwned(string family, string logic) => family.StartsWith(IlmataFamily, StringComparison.Ordinal)
        && IlmataScriptStems.Concat(WhaleBackScriptStems).Any(s => logic.StartsWith(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>"_2"/"_3" when the logic is a lower stage's version of another row, else "".</summary>
    private static string IlmataVariant(string logic, HashSet<string> bases) =>
        logic.Length > 2 && logic[^2] == '_' && logic[^1] is '2' or '3' && bases.Contains(logic[..^2]) ? logic[^2..] : "";
}
