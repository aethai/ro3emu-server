using Ro3Emu.Server.Data;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>What a boss's summoned minions take from their boss (CombatEffectsService.BossSkills).</summary>
internal static class BossMinions
{
    /// <summary>
    /// The field MVPs' minions (no _iAttribute, the MVP type's row at their level) inherit their summoner's attributes
    /// (_iAttriInheritID; how much is server-only). Under a weaker boss running the MVP's script, a Pet Tower floor or a
    /// Boss Challenge, their own row is the field MVP's: floor 80's Drake has 2 591 200 HP, his Water Tornado 100 439 360.
    /// There each attribute is capped at the boss's; on the minion's own row (the field MVP) nothing changes (inferred).
    /// </summary>
    internal static MonsterTemplate NoStrongerThan(GameData data, MonsterUnit boss, MonsterTemplate minion)
    {
        if (data.Row("NPCConfig", minion.NpcId) is not { } own || data.Row("NPCConfig", boss.Template.NpcId) is not { } summoner
            || GameData.Int(own, "_iAttriInheritID") == 0 || GameData.Int(own, "_iAttribute") != 0
            || GameData.Int(summoner, "_iAttribute") == 0 && minion.Level == boss.Template.Level
                && GameData.Int(own, "_iAttributeVariated") == GameData.Int(summoner, "_iAttributeVariated")) return minion;
        var b = boss.Template;
        return minion with
        {
            MaxHp = Math.Min(minion.MaxHp, b.MaxHp), Atk = Math.Min(minion.Atk, b.Atk), Matk = Math.Min(minion.Matk, b.Matk),
            Def = Math.Min(minion.Def, b.Def), Mdef = Math.Min(minion.Mdef, b.Mdef),
        };
    }
}
