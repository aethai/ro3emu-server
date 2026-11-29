using System.Text.Json;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Hits a skill row or a buff names in its _kLogicData, as [chance in basis points, row] or just [row], and cooldowns a skill's text resets.
/// The rows themselves are plain hits (Poisoned's ZhongDu, Meteorite's FireStar); nothing else casts them.
/// </summary>
public sealed partial class TalentProcs
{
    private const int EnchantPoisonGroup = 15120, FearBreezeGroup = 13301, MeltDownGroup = 16203, ChargeUpGroup = 11604, WargAutoGroup = 13317;
    private const long MeteoriteRow = 1235001, FearBreezeRows = 13304, WargStrike = 13312, WargBite = 13325;
    // King of the Wargs' buff 1332601 and its Wolf Pack Disco form 11332501 (113325), whose _kLogicData holds the same two rows.
    private const int WargKingGroup = 13326, RhythmicWargKingGroup = 113325, WargFollowers = 4, SwiftWarg = 13326;

    /// <summary>Warg Hunt (13323) casts as one of its _kLogicData rows [1332901, 1333001] (CombatService.WargHuntRow), so a
    /// resolved Warg Hunt is a cast of Warg Hunt (Melee) 13329 or (Ranged) 13330, at any of their modes.</summary>
    private const long WargHuntMelee = 13329, WargHuntRanged = 13330;
    private const long FireElement = 4, UndeadElement = 10, BowWeapon = 11, WeaponCondition = 2001, CrescentWheel = 16308, AxeTornado = 16304;
    private const long WargAutoKey = -13317, ArrowBarrageKey = -13004;
    private const int WargAutoEveryMs = 2500;

    /// <summary>"Casting X resets this skill's Cooldown", by the cast's group: Warg Bite "resetting the Cooldown of Warg Hunt"; Swift Warg by Warg Charge or
    /// Warg Hunt (cast as its Melee or Ranged row); Flowing Shadow by Shadow Guard, Thousand Shadows or Looping Shadow; Piercing Shadow "Immediately
    /// refreshes Shadow Guard".</summary>
    private static readonly Dictionary<long, int[]> CastResets = new()
    {
        [13325] = [13323],
        [WargStrike] = [SwiftWarg],
        [WargHuntMelee] = [SwiftWarg],
        [WargHuntRanged] = [SwiftWarg],
        [15322] = [15321],
        [15323] = [15321],
        [15320] = [15321], // Looping Shadow, "chuanying"
        [15326] = [15323],
    };

    private static ActiveBuff? Holding(GameSession s, int group)
    {
        long now = s.NowMs;
        foreach (var buff in s.Buffs) if (buff.ExpireMs > now && buff.ConfigId / 100 == group) return buff;
        return null;
    }

    private async Task CastNamedRowAsync(GameSession s, long row, IReadOnlyList<MonsterUnit> targets)
    {
        if (SkillConfig.Get(_data, row) is { } hit && targets.Count > 0) await _combat.CastExtraAsync(s, hit.Row, targets);
    }

    /// <summary>A named row in the mode the session's tuples select for its group (Rhythmic Warg's followers).</summary>
    private async Task CastModeRowAsync(GameSession s, long row, IReadOnlyList<MonsterUnit> targets)
    {
        if (SkillConfig.Get(_data, row) is not { } plain || targets.Count == 0) return;
        var hit = _combat.ModeRow(s, (int)plain.SkillId, (int)plain.Level) ?? plain.Row;
        await _combat.CastExtraAsync(s, hit, targets);
    }

    /// <summary>Rhythmic Warg (Soul Echo resonance): "the Wolf Minion Summon count for the [King of the Wargs] effect
    /// increases by @{1}".</summary>
    private int RhythmicFollowers(GameSession s) =>
        s.ResonanceSkills.Length > 0 && Array.IndexOf(s.ResonanceSkills, EmblemService.RhythmicWarg) >= 0
        && SkillConfig.Get(_data, EmblemService.RhythmicWarg)?.DescriptionArgs() is [var extra, ..] ? (int)extra : 0;

    /// <summary>A "targeted bow skill": one locked on its target, under the weapon condition its row holds (LC_ConditionList [2001, 11]).</summary>
    private bool TargetedBowSkill(SkillConfig cast) => cast.Release == SkillRelease.Lock && !cast.IsNormalAttack(_data)
        && _data.Row("LC_ConditionList", cast.SkillCondition) is { } condition && new LCConditionList(condition).HasSubCondition(WeaponCondition, BowWeapon);

    private async Task RowProcsAsync(GameSession s, ActiveSkillCast action, SkillConfig cast, IReadOnlyList<MonsterUnit> processed)
    {
        if (CastResets.TryGetValue(cast.SkillId, out var resets))
            foreach (var group in resets) await CombatService.ResetCooldownAsync(s, group);
        ArmSwiftWarg(s, cast);
        // Crescent Wheel: "For every @{1} enemies hit, reduce Axe Tornado's Cooldown by ${4} seconds".
        if (cast.SkillId == CrescentWheel && processed.Count > 0) await CombatService.CutCooldownAsync(s, (int)AxeTornado, (long)(Value(cast.DescData, 3) * 1000) * processed.Count);
        if ((processed.FirstOrDefault(m => m.Uid == action.Request.TargetId) ?? (processed.Count > 0 ? processed[0] : null)) is not { Hp: > 0 } target) return;
        // King of the Wargs: "casting [Warg Charge] causes ${2} wolf followers to charge alongside you, dealing ${2} Extra hits", "Casting [Warg Bite] causes ${4} wolf followers to bite":
        // its buff holds the two rows, the second already three words.
        if ((Holding(s, WargKingGroup) ?? Holding(s, RhythmicWargKingGroup)) is { } king
            && BuffConfig.Get(_data, king.ConfigId)?.LogicData is [var chargeRow, var biteRow, ..])
        {
            if (cast.SkillId == WargStrike)
                for (int follower = 0; follower < WargFollowers + RhythmicFollowers(s) && target.Hp > 0; follower++)
                    await CastModeRowAsync(s, chargeRow, [target]);
            else if (cast.SkillId == WargBite && target.Hp > 0) await CastModeRowAsync(s, biteRow, [target]);
        }
        var logic = cast.LogicData;
        switch (cast.ScriptLogic)
        {
            case "Envenom" or "VenomDust" when logic is [var poison, ..]: // "applies Poisoned damage", "inflicts Poisoned damage on the target"
                await CastNamedRowAsync(s, poison, [target]);
                break;
            // "If the target is a Normal Undead Monster, there is a ${4}% Chance to kill it instantly", [1101, chance].
            case "TurnUndead" when logic is [_, var chance, ..] && !target.Template.IsBoss && target.Template.Element == UndeadElement && _combat.Rolls.Proc(10000) < chance:
                await _combat.CastExtraAsync(s, cast.AsFixedHit(target.Hp), [target]);
                break;
            // Arrow Barrage on Arrow Shower: "40% chance to cast 2 times, cooldown ${5} seconds", [group, chance]; its row's _iCD is the same 5 s.
            case "ArrowShowerBD" when logic is [_, var chance, ..] && _combat.Rolls.Proc(10000) < chance && Ready(s, ArrowBarrageKey, cast.Cd):
                await _combat.CastExtraAsync(s, cast.Row, [.. processed.Where(m => m.Hp > 0)], parametersApplied: true);
                break;
        }
        if (target.Hp <= 0) return;
        // Enchant Poison: "When your Basic Attack deals damage, there is a ${2}% Chance to inflict Poisoned", [chance, row].
        if (cast.IsNormalAttack(_data) && Holding(s, EnchantPoisonGroup) is { } enchant && BuffConfig.Get(_data, enchant.ConfigId)?.LogicData is [var odds, var poisoned, ..]
            && _combat.Rolls.Proc(10000) < odds) await CastNamedRowAsync(s, poisoned, [target]);
        // Fear Breeze: "when a targeted bow skill hits, the target has a ${1}% Chance to be struck by piercing arrows": [chance] and its level's row of 13304.
        if (Holding(s, FearBreezeGroup) is { } breeze && TargetedBowSkill(cast) && BuffConfig.Get(_data, breeze.ConfigId)?.LogicData is [var chanceOfArrows, ..]
            && _combat.Rolls.Proc(10000) < chanceOfArrows) await CastNamedRowAsync(s, FearBreezeRows * 100 + breeze.ConfigId % 100, [target]);
        // Warg Strike: "every ${7} seconds, using Focused Arrow Strike casts this skill on the target": 13317's [10000, row] at the level learned.
        if (cast.ScriptLogic.StartsWith("AimedBolt", StringComparison.Ordinal) && _skills.Level(s.Progress!, (int)WargStrike) is > 0 and var level
            && BuffConfig.Get(_data, WargAutoGroup * 100 + level)?.LogicData is [_, var strike, ..] && Ready(s, WargAutoKey, WargAutoEveryMs)
            && SkillConfig.Get(_data, strike) is { } wolf) await _combat.CastAutoWolfAsync(s, wolf.Row, [target]);
    }

    /// <summary>
    /// Swift Warg: "When this skill reaches Lv. @{1}, after casting 【Warg Charge】 or 【Warg Hunt】, your next movement instead
    /// casts this skill in the movement direction" (its Lv. 1 row's text, @{1} the last parameter of its _iDescription, 2).
    /// The Genesis server dashes on the first step after the cast (Genesis capture, Discord report "Swift Warg / Warg Strike /
    /// Warg Hunt not behaving properly"). The client has no rule for it (no _iMoveCacheSkill row, no Lua), so the server casts
    /// the learned row on that walk (inferred), as it casts the Skill Bar's members.
    /// </summary>
    private void ArmSwiftWarg(GameSession s, SkillConfig cast)
    {
        if (cast.SkillId is not (WargStrike or WargHuntMelee or WargHuntRanged)) return;
        int level = _skills.Level(s.Progress!, SwiftWarg);
        if (level <= 0 || level < SwiftWargMoveLevel()) return;
        int row = _skills.RealId(SwiftWarg, level);
        if (row > 0) _combat.CastOnNextWalk(s, row);
    }

    /// <summary>The @{1} of Swift Warg's Lv. 1 text: its _iDescription's last value that is no colour or link markup.</summary>
    private int SwiftWargMoveLevel()
    {
        if (SkillConfig.Get(_data, _skills.RealId(SwiftWarg, 1))?.Description is not { ValueKind: JsonValueKind.Array } text) return int.MaxValue;
        string? last = null;
        foreach (var value in text.EnumerateArray().Skip(1))
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { } word && !word.StartsWith('<')) last = word;
        return int.TryParse(last, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int at) ? at : int.MaxValue;
    }

    private async Task RowProcsOnDealtAsync(GameSession s, MonsterUnit target, JsonElement row, long amount)
    {
        if (amount <= 0) return;
        // Charge Up: "The next time you Deals DMG, removes Charge Up and triggers Charge Up Strike against the primary target": [11604, 11622, the level's id].
        if (Holding(s, ChargeUpGroup) is { } charge && BuffConfig.Get(_data, charge.ConfigId)?.LogicData is [_, var strikes, var levelled, ..])
        {
            await _buffs.RemoveAsync(s, charge);
            if (target.Hp > 0) await CastNamedRowAsync(s, strikes * 100 + levelled % 100, [target]);
        }
        var skill = new SkillConfig(row);
        // Crimson Rock: "a ${5}% Chance to trigger Meteorite"; Tetra Vortex the same on its Fire hit, each [chance], and the text links skill/1235001.
        // Its Elemental Attunement form keeps [6000] while the buff's text raises the chance "to ${2}%" (ResonancePassives).
        if (skill.LogicData is [var meteorite, ..] && target.Hp > 0 && (skill.ScriptLogic.StartsWith("CrimsonRock", StringComparison.Ordinal)
                || skill.ScriptLogic.StartsWith("TetraVortex", StringComparison.Ordinal) && skill.EleType == FireElement)
            && _combat.Rolls.Proc(10000) < (ResonancePassives.IsAttuned(_data, skill) ? ResonancePassives.AttunedChance(_data) : meteorite))
            await CastNamedRowAsync(s, MeteoriteRow, [target]);
        // Melt Down: "there is a ${4}% Chance to reduce its PATK and DEF": [PvP chance, its time, the debuff, the debuff's time].
        if (Holding(s, MeltDownGroup) is { } melt && BuffConfig.Get(_data, melt.ConfigId) is { LogicData: [_, _, var debuff, var ms, ..] } meltRow
            && target.Hp > 0 && _combat.Rolls.Proc(100) < Value(meltRow.DescData, 3)) await _buffs.AddSupportAsync(target, (int)debuff, (int)ms, s.Role!.Id);
    }
}
