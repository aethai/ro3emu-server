using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

public sealed partial class SkillCastingService
{
    /// <summary>
    /// Whether a solo-world bot (Game/Bots) may send <paramref name="request"/> now: the gates <see cref="CastCoreAsync"/>
    /// refuses a cast at (state, row, learned, mode, condition, passive, forbidden state, cooldown, a running cast, target
    /// and reach, costs, energy), checked without casting, so a bot on auto battle sends only casts that start, as the
    /// client checks them before it sends (LC_AutoAttackHelper.IsSingleSkillValid). A bot pays no item cost (it carries no
    /// zeny for one, inferred) and keeps half its HP: a skill whose HP cost would take it lower waits.
    /// </summary>
    internal bool BotMayCast(GameSession s, CastSkillReq request)
    {
        if (s.Role == null || s.Progress == null || s.Dead || s.SceneLoading || Bots.BotBrain.Sleeps(s)) return false;
        if (EffectiveSkillRow(s, request.SkillId) is not { } row) return false;
        var skill = new SkillConfig(row);
        if (!Learned(s, row) || !SkillModeAllowed(s, row) || !SkillConditionMet(s, row) || skill.BasicType != 1) return false;
        if (_buffs.HasForbidden(s, skill.IsNormalAttack(_data) ? ForbiddenState.NormalAttack : ForbiddenState.CastSkill)) return false;
        if (CooldownEnd(s, (int)GameData.Int(row, "_iSkillID"), (int)GameData.Int(row, "_iMode")) > Now) return false;
        var probe = request.Clone();
        probe.SkillId = (int)skill.Id;
        // A running cast that yields to this one (a normal attack, _iInterruptedType 1) does not hold it back.
        if (s.SkillCast is { Cancelled: false } active && Now < active.StartMs + active.ChantMs + active.ActionMs
            && !CastYields(active, row, probe, Now)) return false;
        if (skill.IsNormalAttack(_data) && Now < s.SwingLockUntilMs - SwingJitterMs) return false;
        float asked = _data.Row("SkillConfig", request.SkillId) is { } askedRow ? Range(askedRow) : 0;
        if (ValidateTarget(s, row, probe, s.Position, askedRange: asked) != 0) return false;
        _character.ReuseStatsInThisWork(s);
        var costs = ResolveCosts(s, row);
        if (costs.Items.Count > 0 || ValidateCosts(s, costs).Error != 0 || !_buffs.CanSpendEnergy(s, row)) return false;
        var stats = _character.Stats(s);
        // An HP cost of half the max or more (Energy Release) is never paid; a smaller one only while half the HP stays.
        return !costs.Attrs.TryGetValue(AttributeId.Hp, out long hp)
            || hp * 2 < stats[AttributeId.MaxHp] && stats[AttributeId.Hp] - hp >= stats[AttributeId.MaxHp] / 2;
    }

    /// <summary>
    /// Whether the Skill Bar's Lineup has a member worth casting for a bot: none running, and a learned member whose buff
    /// the bot lacks (<see cref="BuffStillHeld"/>) and which it may cast on itself now, as the client lights the Lineup only
    /// when a member's own tree would cast (LC_AutoAttack_AttackSubState._trySkillQueueTree).
    /// </summary>
    internal bool BotLineupReady(GameSession s)
    {
        if (s.LineupRun != null || s.Combat.SkillPlans is not { } plans || s.Progress == null || s.Role == null) return false;
        foreach (var member in plans.SkillAssignPlans[plans.CurrentPlanIndex].SkillQueue.OrderBy(kv => kv.Key).Select(kv => kv.Value))
        {
            int learned = member.SkillId > 0 ? _skills.Level(s.Progress, member.SkillId) : 0;
            int id = learned > 0 ? _skills.RealId(member.SkillId, Math.Min(member.SkillLevel, learned)) : 0;
            if (id > 0 && !BuffStillHeld(s, id)
                && BotMayCast(s, new CastSkillReq { SkillId = id, TargetId = s.Role.Id, TargetPos = s.Position.Clone(), Face = s.Face }))
                return true;
        }
        return false;
    }

    /// <summary>A bot's HP as a share of its max HP, in permyriad (the trees' IsHpPassCheck reads the percentage).</summary>
    internal int BotHpPermyriad(GameSession s)
    {
        _character.ReuseStatsInThisWork(s);
        var stats = _character.Stats(s);
        long max = Math.Max(1, stats[AttributeId.MaxHp]);
        return (int)Math.Clamp(stats[AttributeId.Hp] * 10000 / max, 0, 10000);
    }

    /// <summary>Whether everyone a bot's buff skill <paramref name="id"/> would reach still holds its buff.</summary>
    internal bool BotBuffHeld(GameSession s, int id) => BuffStillHeld(s, id);
}
