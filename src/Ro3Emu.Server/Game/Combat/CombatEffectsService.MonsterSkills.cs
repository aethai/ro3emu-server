using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class CombatEffectsService
{
    /// <summary>
    /// A monster skill landing on players (MVP minion blasts, boss ground fields): the row's damage from the caster's
    /// stats (the same inferred formula as a monster swing), the protected HP transition, one 31101 per player from
    /// <paramref name="sourceId"/> (the caster or its ground object) and the row's _kBuff2 on each surviving player.
    /// Returns the number of players hit. A boss special passes its cast's <paramref name="session"/>, its damage percent
    /// (BossSkillOptions.DamagePercent) and <paramref name="bossDebuffsOnly"/>: a _kBuff2 without a positive time is an
    /// encounter script's marker (Maya's 4340101, -1 ms) that the script also removed, and one of BuffConfig _iType 1
    /// (a buff) is the boss's own (inferred); neither goes on the players. A raid trial's mechanic hit passes
    /// <paramref name="maxHpBasisPoints"/>: that share of each player's maximum HP instead of the formula (inferred: a
    /// failed mechanic punishes the same at any gear). <paramref name="showPoint"/>: the hit effect of a row without a show (Laser 6200101).
    /// </summary>
    internal async Task<int> MonsterSkillHitAsync(MonsterUnit caster, JsonElement row, IEnumerable<GameSession> targets, long sourceId,
        long session = 0, int damagePercent = 100, bool bossDebuffsOnly = false, int maxHpBasisPoints = 0, int showPoint = 0)
    {
        if (caster.Dead || caster.Hp <= 0 || _buffs.UnitForbidden(caster, ForbiddenState.CastSkill)) return 0;
        int skillId = (int)GameData.Int(row, "_iID");
        if (session <= 0) session = NextSessionId();
        int show = showPoint > 0 ? showPoint : HitEffect(GameData.Int(row, "_iScriptShow"));
        int element = (int)GameData.Int(row, "_iEleType") is var e and > 1 ? e : caster.Template.Element;
        var attacker = MonsterFighter(caster);
        int hits = 0;
        foreach (var p in targets.ToArray())
        {
            var targetRole = p.Role;
            if (targetRole == null || p.Dead || p.SceneLoading || p.Progress == null || p.WorldScene != caster.WorldScene || Airborne(p)) continue;
            long scene = p.WorldScene, generation = p.SceneGeneration;
            var lease = p.Attachment;
            bool Current() => ReferenceEquals(p.Role, targetRole) && p.WorldScene == scene && p.SceneGeneration == generation
                && ReferenceEquals(p.Attachment, lease) && lease?.Cancelled != true;
            _character.ReuseStatsInThisWork(p); // the hit reads the target's sheet repeatedly, like a monster swing
            var stats = _character.Stats(p);
            var defender = new CombatService.Fighter(0, 0, 0, 0, p.Progress.Level, ArmorElement(p))
            {
                Def = stats[AttributeId.Def], Mdef = stats[AttributeId.Mdef], Flee = stats[AttributeId.Flee],
                ResCri = stats[AttributeId.ResCri], FixedDamage = (p.GmCombat & GmCombatSwitches.FixedDamage) != 0,
                Attributes = PlayerAttributes(p, stats), Race = PlayerRace, Size = PlayerSize,
            };
            var (damage, result) = maxHpBasisPoints > 0 ? (Math.Max(1, stats[AttributeId.MaxHp] * maxHpBasisPoints / 10000), DamageHitResult.Normal)
                : Damage(attacker, defender, row);
            if (maxHpBasisPoints <= 0)
            {
                damage = ScaleMonsterDamage(damage, caster.DamageRatio);
                damage = MonsterBuffDamage(caster, row, damage);
                if (damagePercent != 100) damage = damagePercent <= 0 ? 0 : ScaleMonsterDamage(damage, damagePercent * 100);
                foreach (var adjust in MonsterDamageAdjusters.Handlers) damage = adjust(caster, damage, true);
            }
            if (damage > 0) foreach (var modifier in IncomingDamageAdjusters.Handlers) damage = Math.Max(0, await modifier(caster, p, result, damage));
            var committed = await CommitUnlessLeavingAsync(p, damage, row, Current, element, directHit: maxHpBasisPoints <= 0);
            if (committed == null) continue;
            (damage, long hp, _, long shieldDamage) = committed.Value;
            hits++;
            try
            {
                Taken.Invoke(caster, p, damage, hp == 0);
                var hit = new SkillHitInfo
                {
                    SrcID = sourceId, SkillId = skillId, ShowPoint = show, SessionId = session, SrcElement = element,
                    Dsts = { new DamageInfo { DstID = targetRole.Id, Damage = damage, SheildDamage = shieldDamage, HitResult = result,
                        DstElement = ArmorElement(p), IsDead = hp == 0 } },
                };
                var hitViewers = _world.Viewers(p).Append(p).Distinct().ToArray();
                await SendHitBulletsAsync(hitViewers, row, hit, caster.Uid);
                foreach (var viewer in hitViewers) await viewer.SendGameAsync(SkillHit, hit);
                await _character.SetHpSpAsync(p, null, null);
                if (Current())
                    await RecordDamageStatisticAsync(p,
                        DamageStatisticsRules.TakenDamage(sourceId, targetRole.Id, damage, shieldDamage, result, skillId));
                await TakenAsync.InvokeAsync(caster, p, damage);
                await FightingAsync(p);
                if (hp == 0)
                {
                    await PlayerDiesAsync(p);
                    continue;
                }
                foreach (var tuple in Tuples(row, "_kBuff2"))
                    if (Current() && (!bossDebuffsOnly || BossDebuff(tuple)) && RollHostileBuff(tuple, null, caster, p, null, out int buff, out int ms)) await _buffs.AddAsync(p, buff, ms, caster.Uid);
            }
            finally { if (hp == 0) ReleaseDeathPublication(p); }
        }
        return hits;
    }

    /// <summary>A player whose role is logging out takes no blow (null), and the skill's other targets still take theirs.</summary>
    private async Task<(long Damage, long Hp, long Effective, long ShieldDamage)?> CommitUnlessLeavingAsync(GameSession p, long damage,
        JsonElement row, Func<bool> current, int element, bool directHit)
    {
        try { return await CommitPlayerDamageAsync(p, damage, row, current, sourceElement: element, directHit: directHit); }
        catch (RoleNotAdmittingException) { return null; }
    }

    private bool BossDebuff(JsonElement tuple) => tuple.GetArrayLength() >= 3 && GameData.Number(tuple[2]) > 0
        && GameData.Number(tuple[0]) is double id && !(_data.Row("BuffConfig", (long)id) is { } buff && GameData.Int(buff, "_iType") == 1);
}
