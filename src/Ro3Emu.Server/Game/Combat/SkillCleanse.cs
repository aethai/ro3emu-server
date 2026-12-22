using System.Text.Json;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>Which debuffs a cleansing skill removes.</summary>
internal static class SkillCleanse
{
    private const int PoisonedKind = 1;

    /// <summary>The status kinds (the first value of BuffConfig._kBuffCategory) a skill removes from its recipient. Healing
    /// Skills name theirs in _kLogicData: Cleanse [6, 5] Silence and Blind, Cleanse2 also [13, 9, 10] Stun, Frozen and
    /// Petrify. Antidote (jieduji, "Removes the Poisoned status from yourself") has no data. Detoxify (PoisonBoom,
    /// _kLogicData [9030], the Poisoned group) reads "immunity to Poisoned damage"; (inferred) that ends a running poison.</summary>
    internal static int[] Kinds(JsonElement row) => CombatService.Script(row) switch
    {
        "Cleanse" or "Cleanse2" => [.. CombatService.Numbers(row, "_kLogicData").Select(kind => (int)kind)],
        "PoisonBoom" or "jieduji" => [PoisonedKind],
        _ => [],
    };

    /// <summary>A hostile buff (_iType 2) of one of the kinds or of their copies, which keep the status's name at kind + 50
    /// and + 79 (Silence: 9023 kind 6, 9065 kind 56, 9084 kind 85). (inferred) A cleanse removes the copies too. A buff with
    /// _iDisperse 0 stays, as for a dispel (BuffService.DispelControlsAsync): a boss's Frozen 4115501 is one.</summary>
    internal static bool Cleanses(int[] kinds, BuffConfig buff) =>
        buff.Type == 2 && buff.Disperse != 0 && OfKind(kinds, buff);

    private static bool OfKind(int[] kinds, BuffConfig buff) =>
        buff.BuffCategory is [var kind, ..] && kinds.Any(k => kind == k || kind == k + 50 || kind == k + 79);

    /// <summary>A Poisoned debuff or one of its copies (903001 kind 1, 907201 kind 51, 909101 kind 80), whether or not it can be dispelled.</summary>
    internal static bool Poisons(BuffConfig buff) => buff.Type == 2 && OfKind([PoisonedKind], buff);
}
