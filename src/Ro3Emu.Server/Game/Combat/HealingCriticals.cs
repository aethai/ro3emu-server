using Romsg;

namespace Ro3Emu.Server.Game;

internal static class HealingCriticals
{
    /// <summary>LC_PlayerInfoHelper._doFormulaHealsCriticalHits: CRI * FormulaParamHealCriA 0.5 / (CRI * 0.5 * FormulaParamHealCriB 0 + ParCri 10000),
    /// the row's _iSkillCri as on a hit. (inferred) Crit chance % adds to it as Formula_CureCriticalProbability, with no resistance: the target is a friend.</summary>
    internal static double Rate(long cri, long critChance, long skillCri) =>
        Math.Max(0, cri * 0.5 + critChance) / 10000.0 * skillCri / 10000.0;

    /// <summary>LC_PlayerInfoHelper._doFormulaHealsCriticalDmg: FormulaParamCriDmg 1.5 + Crit Damage * FormulaParamHealCriC 0.5.</summary>
    internal static double Multiplier(long critDamage) => 1.5 + critDamage / 10000.0 * 0.5;

    // Periodic buffs have no SkillCri field. (inferred) Use the healer's unscaled chance.
    // A skill with an explicit zero, on the other hand, cannot crit.
    internal static (long Amount, DamageHitResult Result) Roll(StatSheet source, long amount, CombatRolls rolls, long skillCri = 10000)
    {
        if (skillCri <= 0 || rolls.Crit() >= Rate(source[AttributeId.Cri], source[DamageAttributes.CritChance], skillCri))
            return (amount, DamageHitResult.Normal);
        return ((long)Math.Round(amount * Multiplier(source[DamageAttributes.CritDamage])), DamageHitResult.Critical);
    }
}
