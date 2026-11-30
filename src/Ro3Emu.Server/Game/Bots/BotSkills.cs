using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// A farmer's skills on the client's auto battle (LC_AutoAttack_AttackSubState._runSkillCircle): the wheel's slots 1-6 and
/// the Lineup (slot 7) in turn, from the one after the last cast, each skill that auto battle may cast (SkillConfig
/// _iAutoUse 1 and an _kAutoAttackAI tree) fired when its tree would fire it. The tree decides when; how the request is
/// built (a locked target, a ground point or the caster's own place) comes from the row's _iRelease, as
/// LC_AutoAttack_AttackSubState._performCastSkillCall builds it.
/// </summary>
internal sealed class BotSkills(GameData data, SkillCastingService casting)
{
    /// <summary>What a skill's tree waits for (BehaviorTree/trees/*.lua).</summary>
    internal enum Kind { Skip, Enemy, EnemyInRange, SelfNow, SelfBuff, Heal, Lineup }

    /// <summary>The trees that cast on the attackable target (xindantiji: nearest enemy, then CastSkill FilterOutput).</summary>
    private static readonly HashSet<string> EnemyTrees = ["xindantiji", "normalpet", "judex", "huoshenpao", "huoshenpaos1"];
    /// <summary>xinyuandishifang: IsTargetInRange, then CastSkill on the nearest attackable.</summary>
    private static readonly HashSet<string> InRangeTrees = ["xinyuandishifang"];
    /// <summary>A bare CastSkill(NoTarget): cast whenever it is ready.</summary>
    private static readonly HashSet<string> NowTrees = ["yuandizengyi", "praefatio", "fengzhibu", "guanglie"];
    /// <summary>Heals, by the HP share (permyriad) under which they heal the caster (the trees' IsHpPassCheck on Self).</summary>
    private static readonly Dictionary<string, int> HealTrees = new()
    {
        ["newheal"] = 7000, ["highheal"] = 7000, ["groupheal"] = 7000, ["sanctuary"] = 7000, ["jisuhuifu"] = 5000, ["jinjizhiliao"] = 9500,
    };
    /// <summary>Trees a lone bot never satisfies: reborn picks a dead teammate.</summary>
    private static readonly HashSet<string> SoloSkipTrees = ["reborn"];
    /// <summary>The wheel slots auto battle turns over (LC_AutoAttackSkillHelper.GetDefaultAutoBattleSlotList; the pet's slot
    /// stays out: bots keep no pet yet).</summary>
    private static readonly int[] Slots =
    [
        (int)SkillWheelSlotType.SkillWheelNormal1, (int)SkillWheelSlotType.SkillWheelNormal2, (int)SkillWheelSlotType.SkillWheelNormal3,
        (int)SkillWheelSlotType.SkillWheelNormal4, (int)SkillWheelSlotType.SkillWheelNormal5, (int)SkillWheelSlotType.SkillWheelNormal6,
        (int)SkillWheelSlotType.SkillWheelSkillQueue,
    ];
    /// <summary>The Skill Bar row (SkillConfig _iSystemType 6, SkillService.QueueSystemType).</summary>
    private const long LineupSystemType = 6;
    /// <summary>_iRelease 1 locks a target; 7 and 8 aim at a ground point; the rest centre on the caster.</summary>
    private const long LockRelease = 1, GroundRelease = 7, DragRelease = 8;

    private readonly Dictionary<int, (Kind Kind, int HealBelow)> _kinds = [];

    /// <summary>The next skill this bot's auto battle casts at <paramref name="target"/>, or null (the normal attack goes
    /// on). <paramref name="slot"/> is where the turn resumes, moved past the slot that casts.</summary>
    internal CastSkillReq? Next(GameSession bot, MonsterUnit target, ref int slot)
    {
        if (bot.Combat.SkillPlans?.SkillWheel?.WhellSkills is not { Count: > 0 } wheel || bot.Role == null) return null;
        for (int tried = 0; tried < Slots.Length; tried++)
        {
            int index = (slot + tried) % Slots.Length;
            if (!wheel.TryGetValue(Slots[index], out var entry) || entry is not { Enable: true, SkillConfigId: > 0 }) continue;
            if (Request(bot, entry.SkillConfigId, target) is not { } request) continue;
            slot = index + 1;
            return request;
        }
        return null;
    }

    private CastSkillReq? Request(GameSession bot, int id, MonsterUnit target)
    {
        if (SkillConfig.Get(data, id) is not { } row) return null;
        var (kind, healBelow) = KindOf(id, row);
        bool fires = kind switch
        {
            Kind.Enemy => true,
            Kind.EnemyInRange => Reaches(bot, row, target),
            Kind.SelfNow => true,
            Kind.SelfBuff => !casting.BotBuffHeld(bot, id),
            Kind.Heal => casting.BotHpPermyriad(bot) < healBelow,
            Kind.Lineup => casting.BotLineupReady(bot),
            _ => false,
        };
        if (!fires) return null;
        bool self = kind is Kind.SelfNow or Kind.SelfBuff or Kind.Heal or Kind.Lineup;
        var request = Build(bot, bot.Role?.Id ?? 0, row, self ? null : target);
        // Around the caster, the client casts only with the target within the skill's reach (_evalTryCastSkill).
        if (!self && row.Release is not (LockRelease or GroundRelease or DragRelease) && !Reaches(bot, row, target)) return null;
        return casting.BotMayCast(bot, request) ? request : null;
    }

    /// <summary>The request by the row's release: a lock names the target (or the caster), a ground skill aims at the
    /// target's place drawn back to the skill's range, the rest stand on the caster's place (and name a single target).</summary>
    private static CastSkillReq Build(GameSession bot, long self, SkillConfig row, MonsterUnit? target)
    {
        var at = bot.Position;
        float face = target == null ? bot.Face : MathF.Atan2(target.X - at.X, target.Z - at.Z) * 180 / MathF.PI;
        var request = new CastSkillReq { SkillId = (int)row.Id, Face = face };
        switch (row.Release)
        {
            case LockRelease: request.TargetId = target?.Uid ?? self; break;
            case GroundRelease or DragRelease: request.TargetPos = target == null ? at.Clone() : Toward(at, target, row.DistanceMax / 100f); break;
            default:
                request.TargetPos = at.Clone();
                if (target != null && row.RangeType == SkillRelease.SingleTarget) request.TargetId = target.Uid;
                break;
        }
        return request;
    }

    /// <summary>The target's place, or the point the skill's range reaches toward it.</summary>
    private static Vec3 Toward(Vec3 from, MonsterUnit target, float range)
    {
        float dx = target.X - from.X, dz = target.Z - from.Z, d = MathF.Sqrt(dx * dx + dz * dz);
        if (range <= 0 || d <= range) return new Vec3 { X = target.X, Y = target.Y, Z = target.Z };
        return new Vec3 { X = from.X + dx / d * range, Y = target.Y, Z = from.Z + dz / d * range };
    }

    /// <summary>Whether the target stands within the skill's reach: its _iDistanceMax, or its area (_kRange) for a skill
    /// released on the caster without one, plus the monster's body (m_fModelDamageRadius), as ValidateTarget measures.</summary>
    private static bool Reaches(GameSession bot, SkillConfig row, MonsterUnit target)
    {
        float reach = Math.Max(row.DistanceMax, row.Range.FirstOrDefault(0)) / 100f + target.Template.DamageRadius;
        float dx = target.X - bot.Position.X, dz = target.Z - bot.Position.Z;
        return dx * dx + dz * dz <= reach * reach;
    }

    private (Kind Kind, int HealBelow) KindOf(int id, SkillConfig row)
    {
        if (_kinds.TryGetValue(id, out var known)) return known;
        string tree = row.AutoAttackAI ?? "";
        // The career's normal attack in a wheel slot is no turn of its own: the brain swings it between skills.
        (Kind, int) kind = row.AutoUse != 1 || tree.Length == 0 || row.BasicType != 1 || SoloSkipTrees.Contains(tree)
            || row.IsNormalAttack(data) ? (Kind.Skip, 0)
            : row.SystemType == LineupSystemType ? (Kind.Lineup, 0)
            : EnemyTrees.Contains(tree) ? (Kind.Enemy, 0)
            : InRangeTrees.Contains(tree) ? (Kind.EnemyInRange, 0)
            : NowTrees.Contains(tree) ? (Kind.SelfNow, 0)
            : HealTrees.TryGetValue(tree, out int below) ? (Kind.Heal, below)
            // Every other tree is an IsHasBuff(Self, ..., UnExist) check before its cast; one without a buff attacks (inferred).
            : row.Buff1 is { Length: > 0 } ? (Kind.SelfBuff, 0)
            : (Kind.Enemy, 0);
        _kinds[id] = kind;
        return kind;
    }
}
