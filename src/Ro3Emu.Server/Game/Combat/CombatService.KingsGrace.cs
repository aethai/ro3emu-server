using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// King's Grace 11612: "redirecting ${1}% of the DMG taken by up to ${2} allies within a ${7}-meter radius to you for ${8}
/// seconds. During this time, taking DMG restores HP equal to ${4}% of the DMG taken". The caster's King's Grace Orbit
/// (BuffConfig 1161401, its Unyielding Will form 11161401) is the aura that puts King's Grace (1161501 / 11161501, "The
/// Crusader takes @{1}% of the damage you receive", the share in _kLogicData) on the allies (BuffService.Halo); the share
/// reaches the caster as Devotion's does (ShareDevotedDamage), and the heal follows each hit the caster takes while the
/// orbit lasts.
/// </summary>
public sealed partial class CombatService
{
    private const int KingsGraceSkill = 11612;
    private const int KingsGraceOrbitGroup = 11614, KingsGraceOrbitResonanceGroup = 111614; // the caster's aura
    private const int KingsGraceGroup = 11615, KingsGraceResonanceGroup = 111615; // the allies' share
    private const int KingsGraceHealIndex = 3; // _kDescData ${4}

    /// <summary>One King's Grace of a caster: its heal percent and the damage taken while it lasts.</summary>
    private sealed class Grace
    {
        public long HealPercent;
        public long Taken;
    }

    private static readonly SessionSlot<Grace> GracesSlot = new(clearOnRoleReset: false);

    private readonly SessionMap<Grace> _graces = new(GracesSlot);

    private static bool SharesWithKingsGrace(ActiveBuff buff) => buff.ConfigId / 100 is KingsGraceGroup or KingsGraceResonanceGroup;

    private Task KingsGraceOnCastAsync(GameSession s, ActiveSkillCast action, IReadOnlyList<MonsterUnit> processed, SkillHitInfo hit)
    {
        var cast = new SkillConfig(action.Row);
        if (cast.SkillId == KingsGraceSkill)
            _graces.AddOrUpdate(s, new Grace { HealPercent = KingsGraceHealIndex < cast.DescData.Length ? (long)ParseDesc(cast.DescData[KingsGraceHealIndex]) : 0 });
        return Task.CompletedTask;
    }

    /// <summary>The damage the caster took during its latest King's Grace (ResonancePassives: Unyielding Will).</summary>
    internal long KingsGraceTaken(GameSession s) => _graces.TryGetValue(s, out var grace) ? grace.Taken : 0;

    /// <summary>After a committed hit on a player: while its own orbit lasts, count the damage and heal its share.</summary>
    private void KingsGraceTook(GameSession target, long effective)
    {
        if (effective <= 0 || target.Role is not { } role || !_graces.TryGetValue(target, out var grace)
            || !target.Buffs.Any(b => b.ExpireMs > Now && b.SourceId == role.Id && b.ConfigId / 100 is KingsGraceOrbitGroup or KingsGraceOrbitResonanceGroup))
            return;
        grace.Taken += effective;
        long amount = effective * grace.HealPercent / 100;
        if (amount > 0) _loop.TrackRuntimeDetached("king's grace heal", () => HealPlayerAsync(target, role, amount));
    }

    /// <summary>A heal a player gives itself outside a cast: the healing modifiers, up to Max HP, and the heal number.</summary>
    internal async Task HealPlayerAsync(GameSession p, Role role, long amount)
    {
        if (!ReferenceEquals(p.Role, role) || p.Progress == null) return;
        using var held = await CharacterService.LockAsync(p, flush: false); // HP only: no field checkpoint
        if (!ReferenceEquals(p.Role, role) || p.Dead || p.SceneLoading) return;
        var stats = _character.Stats(p);
        long actual = Math.Min(ModifiedHealing(HealerAttributes(p), stats, amount), Math.Max(0, stats[AttributeId.MaxHp] - stats[AttributeId.Hp]));
        if (actual <= 0) return;
        await _character.SetHpSpAsync(p, stats[AttributeId.Hp] + actual, null);
        await ToPlayerAndViewersAsync(p, SkillHit, new SkillHitInfo
        {
            SrcID = role.Id, SessionId = NextSessionId(),
            Dsts = { new DamageInfo { DstID = role.Id, Damage = actual, DamageType = DamageType.Heal, DstElement = 1 } },
        });
    }
}
