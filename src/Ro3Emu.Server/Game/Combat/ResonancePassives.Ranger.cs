using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Ranger's resonance rows that add or change hits: Infinite Rhapsody's area shot, Gale Beat's enhanced Focused Arrow Strike,
/// Wolf Pack Disco's damage, resets and extensions, and Dance Move: Wolf Pack. Their skill forms (and Rhythmic Arrow's, Celestial
/// Symphony's) are EmblemService.ResonanceModeBuffs.
/// </summary>
public sealed partial class ResonancePassives
{
    private const int FocusedArrowStrike = 13305, WargCharge = 13312, WargBite = 13325;
    // BuffConfig _iBuffID of Unlimited Shooting's forms: 1330201 (mode 0), 11331001 (mode 1), 11331101 (mode 2).
    private static readonly int[] UnlimitedShootingGroups = [13302, 113310, 113311];
    // BuffConfig _iBuffID of King of the Pack's forms: 1332601 (mode 0), its Rhythmic form 11332501 (mode 1).
    private static readonly int[] PackKingGroups = [13326, 113325];
    private const int GaleBeatCasts = 11330401; // BuffConfig "Focused Arrow Strike", "Number of skill casts", _iMaxStack 4
    private const int EnhancedFocusedArrowStrike = 11330201; // SkillConfig "Enhanced Focused Arrow Strike" (113302), 7500
    private const int DanceMoveReady = 11332801; // BuffConfig, _iSync 1: Warg Bite has readied Dance Move: Wolf Pack
    private const int DanceMoveWolfPack = 11331101; // SkillConfig "Dance Move: Wolf Pack" (WolvesShadowBD1), 10000
    private const long PhysicalDamage = 1; // SkillConfig._iDmgType

    private sealed class Ranger
    {
        public long ExtendedKing = -1;
        public int Extensions;
    }

    private static readonly SessionSlot<Ranger> RangersSlot = new(clearOnRoleReset: false);

    private readonly SessionMap<Ranger> _rangers = new(RangersSlot);

    private bool Holding(GameSession s, int[] groups) => LiveBuff(s, b => Array.IndexOf(groups, b.ConfigId / 100) >= 0) != null;

    /// <summary>The Ranger's resonance rows on a resolved cast.</summary>
    private async Task RangerAsync(GameSession s, SkillConfig cast, ActiveSkillCast action, IReadOnlyList<MonsterUnit> processed)
    {
        switch ((int)cast.SkillId)
        {
            case FocusedArrowStrike:
                if (Holds(s, EmblemService.InfiniteRhapsody) && Holding(s, UnlimitedShootingGroups)) await RhapsodyAsync(s, cast, action, processed);
                if (Holds(s, EmblemService.GaleBeat)) await CountGaleBeatAsync(s);
                break;
            case WargBite when Holds(s, EmblemService.DanceMove) && s.Role is { } role:
                await _buffs.AddUntilSpentAsync(s, DanceMoveReady, role.Id);
                break;
            case WargHuntMelee or WargHuntRanged when LiveBuff(s, b => b.ConfigId == DanceMoveReady) is { } ready:
                await _buffs.RemoveAsync(s, ready);
                if (Holds(s, EmblemService.DanceMove)) await DanceMoveAsync(s, action, processed);
                break;
        }
    }

    /// <summary>
    /// Infinite Rhapsody: "While [Unlimited Shooting] is active, [Aimed Shot] deals ${4} hits of ${5}% Neutral Physical damage to up
    /// to ${3} enemies within a ${1}*${2}-meter area." "Aimed Shot" is Focused Arrow Strike (its link skill/1330505). The area
    /// runs from the caster toward the shot's target, as the shot's own line does (inferred).
    /// </summary>
    private async Task RhapsodyAsync(GameSession s, SkillConfig cast, ActiveSkillCast action, IReadOnlyList<MonsterUnit> processed)
    {
        var aim = (processed.FirstOrDefault(m => m.Uid == action.Request.TargetId)?.Pos ?? action.Request.TargetPos)?.Clone();
        if (aim == null) return;
        float length = (float)Desc(EmblemService.InfiniteRhapsody, 0), width = (float)Desc(EmblemService.InfiniteRhapsody, 1);
        int most = (int)Math.Max(1, Desc(EmblemService.InfiniteRhapsody, 2));
        var row = cast.AsDescribedHit((long)(Desc(EmblemService.InfiniteRhapsody, 4) * 100), 0, Neutral, most);
        for (int i = 0; i < Math.Max(1, (int)Desc(EmblemService.InfiniteRhapsody, 3)); i++)
        {
            var targets = InRectangle(s, s.Position, aim, length, width).Take(most).ToList();
            if (targets.Count == 0) break;
            await _combat.CastExtraAsync(s, row, targets);
        }
    }

    /// <summary>The living monsters in a rectangle from <paramref name="from"/> toward <paramref name="toward"/>, nearest first.</summary>
    private IEnumerable<MonsterUnit> InRectangle(GameSession s, Vec3 from, Vec3 toward, float length, float width)
    {
        float dx = toward.X - from.X, dz = toward.Z - from.Z, norm = MathF.Sqrt(dx * dx + dz * dz);
        if (norm < 0.01f) (dx, dz, norm) = (0, 1, 1);
        (dx, dz) = (dx / norm, dz / norm);
        return _combat.MonstersNear(s, from, length + width).Where(m =>
        {
            float px = m.Pos.X - from.X, pz = m.Pos.Z - from.Z, forward = px * dx + pz * dz, side = MathF.Abs(px * dz - pz * dx);
            return m.Hp > 0 && forward >= -0.5f && forward <= length && side <= width / 2;
        }).OrderBy(m => WorldCoreService.Distance(m.Pos, from));
    }

    /// <summary>
    /// Gale Beat: "Casting [Focused Arrow Strike] ${1} times will Enhance the next [Focused Arrow Strike], causing it to deal ${2}%
    /// Neutral Physical damage." The count is BuffConfig 11330401 ("Number of skill casts", _iMaxStack 4). The enhanced cast is
    /// Enhanced Focused Arrow Strike's 7500 in place of the shot's own (GaleBeatDamage); it spends the count. No status offers
    /// that row (its group has no _kLogicData link), so the shot keeps its slot; monsters only, as the other damage rules here (inferred).
    /// The count is the buff itself, so death, a scene change or a lost row (which clear or orphan it) end it too.
    /// </summary>
    private async Task CountGaleBeatAsync(GameSession s)
    {
        if (GaleBeatReady(s))
        {
            foreach (var count in s.Buffs.Where(b => b.ConfigId == GaleBeatCasts).ToArray()) await _buffs.RemoveAsync(s, count);
            return;
        }
        if (s.Role is { } role) await _buffs.AddUntilSpentAsync(s, GaleBeatCasts, role.Id);
    }

    private bool GaleBeatReady(GameSession s) => Holds(s, EmblemService.GaleBeat)
        && s.Buffs.Where(b => b.ConfigId == GaleBeatCasts && b.ExpireMs > _loop.NowMs).Sum(b => b.PileCount) >= (int)Math.Max(1, Desc(EmblemService.GaleBeat, 0));

    /// <summary>The enhanced Focused Arrow Strike's damage: the shot's own row (not an added hit) with 7500 in place of its config
    /// ratio, the bonuses added to that ratio (Rhythmic Arrow's +300) kept as they are.</summary>
    private long GaleBeatDamage(GameSession s, MonsterUnit target, JsonElement row, DamageHitResult result, long damage)
    {
        if (damage <= 0 || s.ResonanceSkills.Length == 0 || !GaleBeatReady(s)) return damage;
        var hit = new SkillConfig(row);
        if (hit.SkillId != FocusedArrowStrike || SkillConfig.Get(_data, hit.Id) is not { DamageParam1: [var own, ..] } || own <= 0
            || hit.DamageParam1 is not [var dealt, ..] || dealt < own
            || SkillConfig.Get(_data, EnhancedFocusedArrowStrike) is not { DamageParam1: [var enhanced, ..] }) return damage;
        return (long)Math.Round(damage * (double)(dealt - own + enhanced) / dealt);
    }

    /// <summary>Dance Move: Wolf Pack: "After casting [Warg Bite], the next [Warg Hunt] also casts [Dance Move: Wolf Pack] on the
    /// target, summoning @{1} Rhythmic Wargs to attack the target and deal @{2} hits ... totaling Physical ATK * ${1}%." Its row
    /// 11331101 is that total in one value; the show has the wargs.</summary>
    private async Task DanceMoveAsync(GameSession s, ActiveSkillCast action, IReadOnlyList<MonsterUnit> processed)
    {
        var target = processed.FirstOrDefault(m => m.Uid == action.Request.TargetId) ?? (processed.Count > 0 ? processed[0] : null);
        if (target is { Hp: > 0 } && SkillConfig.Get(_data, DanceMoveWolfPack) is { } dance) await _combat.CastExtraAsync(s, dance.Row, [target]);
    }

    /// <summary>Wolf Pack Disco: "While [King of the Pack] is active, Physical damage dealt to non-player enemies increases by ${1}%."</summary>
    private long PackDiscoDamage(GameSession s, MonsterUnit target, JsonElement row, DamageHitResult result, long damage)
    {
        if (damage <= 0 || s.ResonanceSkills.Length == 0 || !Holds(s, EmblemService.WolfPackDisco) || new SkillConfig(row).DmgType != PhysicalDamage
            || !Holding(s, PackKingGroups)) return damage;
        return (long)Math.Round(damage * (1 + Desc(EmblemService.WolfPackDisco, 0) / 100));
    }

    /// <summary>Wolf Pack Disco: "Killing a player resets the Cooldown of [Warg Charge] [Warg Bite] and extends the duration of [King
    /// of the Pack] by ${2} seconds. The duration of each [King of the Pack] can be extended up to ${3} times."</summary>
    private async Task PackDiscoKillAsync(GameSession killer)
    {
        if (!Holds(killer, EmblemService.WolfPackDisco) || killer.Role is not { } role) return;
        await CombatService.ResetCooldownAsync(killer, WargCharge); // the resets need no King of the Pack, the extension does
        await CombatService.ResetCooldownAsync(killer, WargBite);
        if (LiveBuff(killer, b => Array.IndexOf(PackKingGroups, b.ConfigId / 100) >= 0) is not { } king) return;
        var ranger = _rangers.GetOrCreateValue(killer);
        if (ranger.ExtendedKing != king.Guid) (ranger.ExtendedKing, ranger.Extensions) = (king.Guid, 0);
        if (ranger.Extensions >= (int)Desc(EmblemService.WolfPackDisco, 2)) return;
        ranger.Extensions++;
        long ms = king.ExpireMs - _loop.NowMs + (long)(Desc(EmblemService.WolfPackDisco, 1) * 1000);
        await _buffs.AddAsync(killer, king.ConfigId, (int)Math.Min(int.MaxValue, ms), king.SourceId == 0 ? role.Id : king.SourceId);
    }
}
