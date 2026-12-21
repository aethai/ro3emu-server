using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// A boss special skill (MonsterService.BossSkills picks it) carried out on the same wire as every other cast: 31100 (or
/// 31106 for an _iSkillEffectLevel row) with the row's chant and action, so the client plays the show with its warning
/// indicators; the boss panel's 31125 for an _iImportantSkill boss; then a 31101 at each attack point of the show, the
/// damage from the shared formula (MonsterSkillHitAsync) and the row's _kBuff2 on the players hit. Where it lands follows
/// BossSkill.Area, resolved at the hit, so a player who leaves the marked area in time is not hit; a ground area stays
/// where it was marked. An area also hits the tower pets and the allied companions inside it (inferred), each through
/// its own damage path. _kBuff1 goes on the boss, a summon spawns its minions, a charge moves the boss to its target
/// first (31112). Hit timing and charge distance are (inferred).
/// </summary>
public sealed partial class CombatEffectsService
{
    private const float ChargeStopShort = 1.5f; // a charge ends this far in front of its target (inferred)

    private void WireBossSkills()
    {
        _monsters.CastBossSkill = CastBossSkillAsync;
        _monsters.BossSkillsEnded = EndBossSkillsAsync;
        // (inferred) The same configured chant inputs govern monster casts; keep action/show offsets unchanged.
        _monsters.EffectiveChant = (monster, skill) => ChantMilliseconds(_data, skill.Row, MonsterStats(monster));
    }

    internal bool BossCastCurrent(MonsterUnit boss, long serial) =>
        !boss.Dead && boss.Hp > 0 && _world.Holds(boss) && !_buffs.UnitForbidden(boss, ForbiddenState.CastSkill)
            && boss.BossSkills is { } rt && rt.CastSerial == serial;

    /// <summary>
    /// A boss's ground warnings that only the server starts (BossSkill.GroundWarnings): an effect message of type
    /// WarningRange (6), which LC_PerformEffect_Mgr.PlayWarningRange draws by the row's m_eTargetType: on the boss, on the
    /// target (<paramref name="targetId"/>), or at <paramref name="at"/> turned to <c>angle</c>; a server-started warning
    /// drops its m_kOffset and always takes its direction from the message (LC_Skill_Function.ExecuteSkillWarningHelper).
    /// A warning starts its duration before the moment it marks, shifted with the cast's chant as the hits are.
    /// </summary>
    private void BossGroundWarnings(MonsterUnit boss, BossSkill skill, long serial, Vec3 at, long targetId, float face, int chant)
    {
        foreach (var (effect, startMs, yaw) in skill.GroundWarnings)
        {
            var point = at.Clone();
            float angle = ((face + yaw) % 360 + 360) % 360; // Maya 43410 turns some eruptions by -120 and -60
            ScheduleRuntime(boss.WorldScene, TimeSpan.FromMilliseconds(Math.Max(0, startMs + chant - skill.ChantMs)), () => !BossCastCurrent(boss, serial) ? Task.CompletedTask
                : _world.ToUnitViewersAsync(boss, SkillEffect, new SkillEffectDisplayNotify
                {
                    SourceId = boss.Uid, MasterId = boss.Uid, TargetId = targetId, EffectId = effect, EffectType = DisplayWarningRange,
                    TargetPos = point, Angle = angle, SkillId = skill.Id,
                }));
        }
    }

    private async Task CastBossSkillAsync(MonsterUnit boss, GameSession? player, TowerPetUnit? pet, BossSkill skill, long serial)
    {
        if (!BossCastCurrent(boss, serial)) return;
        var rt = boss.BossSkills!;
        var options = _monsters.BossOptions;
        long now = Now;
        long session = NextSessionId();
        int chant = _monsters.BossChant(boss, skill);
        rt.ActiveSession = session;
        var role = player?.Role;
        bool hasTarget = player != null ? role != null && !player.Dead && player.WorldScene == boss.WorldScene
            : pet != null && !pet.Dead && pet.WorldScene == boss.WorldScene;
        var targetPos = player != null ? player.Position.Clone() : pet?.Pos ?? boss.Pos;
        if (skill.ChargeEffect > 0 && hasTarget)
        {
            await ChargeAsync(boss, skill, targetPos);
            if (!BossCastCurrent(boss, serial)) return;
        }
        float face = hasTarget ? MonsterService.Angle(boss.X, boss.Z, targetPos.X, targetPos.Z) : boss.Face;
        boss.Face = face;
        var origin = boss.Pos;
        var center = skill.Area == BossSkillArea.AroundTarget && hasTarget ? targetPos : origin;
        long targetId = !hasTarget || skill.Area is not (BossSkillArea.Target or BossSkillArea.AroundTarget) ? 0
            : role?.Id ?? pet!.Uid;
        await SendMonsterTimelineAsync(boss, new UseInSkillInfo
        {
            SrcID = boss.Uid, SkillID = skill.Id, TargetId = targetId, TargetPos = hasTarget ? targetPos : origin, Face = face,
            SessionId = session, ChantMs = chant, SkillMs = skill.ActionMs, StartTime = now,
        }, highLevel: skill.HighLevel);
        if (!skill.Once && skill.CdMs > 0) await BossCooldownStartedAsync(boss, skill.Id, now + skill.CdMs);
        await FightingAsync(boss);
        if (_combat.ScriptedBlow?.Invoke(boss, skill) == true) return; // the script warns of it too
        // A position warning lies on the target for an area there, else on the boss; a target warning needs the target.
        BossGroundWarnings(boss, skill, serial, skill.Area is BossSkillArea.Target or BossSkillArea.AroundTarget && hasTarget ? targetPos : origin,
            hasTarget ? role?.Id ?? pet!.Uid : 0, face, chant);
        int show = HitEffect(GameData.Int(skill.Row, "_iScriptShow"));
        for (int i = 0; i < skill.HitMs.Length; i++)
        {
            var hit = new BossSkillHit(boss, player, role, pet, skill, serial, session, origin, center, face, show, i, options);
            ScheduleRuntime(boss.WorldScene, TimeSpan.FromMilliseconds(Math.Max(0, skill.HitMs[i] + chant - skill.ChantMs)), () =>
                BossSkillHitAsync(hit));
        }
        _log.LogDebug("Boss {Npc} casts {Skill} (phase {Phase})", boss.Template.NpcId, skill.Id, rt.Phase);
    }

    private readonly record struct BossSkillHit(MonsterUnit Boss, GameSession? Player, Role? Role, TowerPetUnit? Pet,
        BossSkill Skill, long Serial, long Session, Vec3 Origin, Vec3 Center, float Face, int Show, int Index,
        BossSkillOptions Options);

    private async Task BossSkillHitAsync(BossSkillHit hit)
    {
        var (boss, player, role, pet, skill, serial, session, origin, center, face, show, index, options) = hit;
        bool first = index == 0;
        if (!BossCastCurrent(boss, serial)) return;
        var rt = boss.BossSkills!;
        if (first)
        {
            foreach (var (buff, chance, ms) in skill.SelfBuffs)
                if (ms > 0 && Rolls.Proc(10000) < chance) await _buffs.AddSupportAsync(boss, buff, ms, boss.Uid);
        }
        if (first && skill.GroundNpc > 0)
        {
            // On the target it struck, else where the area lies (the boss for an area around it).
            bool onTarget = skill.Area is BossSkillArea.Target or BossSkillArea.AroundTarget && player != null && ReferenceEquals(player.Role, role)
                && !player.Dead && player.WorldScene == boss.WorldScene;
            await PlaceGroundAsync(boss, rt, skill, onTarget ? player!.Position : center);
        }
        if (skill.SummonNpc > 0)
        {
            // A summon only spawns: its row's damage belongs to the minions' own attacks (inferred).
            if (first) await SummonAsync(boss, rt, skill, player);
            return;
        }
        if (!skill.HitsPlayers) return;
        var victims = new List<GameSession>();
        var pets = new List<TowerPetUnit>();
        var companions = new List<CompanionUnit>();
        if (skill.Area == BossSkillArea.Target)
        {
            // The locked target, unless it left the skill's reach or the scene meanwhile.
            if (player != null && role != null && ReferenceEquals(player.Role, role) && !player.Dead && !player.SceneLoading && !_combat.EvadesHit(boss, player)
                && player.WorldScene == boss.WorldScene && MonsterService.Distance(boss, player) <= skill.Reach + 2f) victims.Add(player);
            else if (pet != null && !pet.Dead && pet.Hp > 0 && pet.WorldScene == boss.WorldScene
                && MonsterService.Distance(boss.X, boss.Z, pet.X, pet.Z) <= skill.Reach + 2f) pets.Add(pet);
        }
        else
        {
            float reach = skill.HitReach(index);
            var near = new List<GameSession>();
            _world.CollectPlayers(boss.WorldScene, center.X, center.Z, reach + 0.5f, near);
            foreach (var p in near)
                if (p.Role != null && !p.Dead && !p.SceneLoading && p.WorldScene == boss.WorldScene && !_combat.EvadesHit(boss, p)
                    && InBossArea(skill, origin, center, face, p.Position.X, p.Position.Z, index)) victims.Add(p);
            if (boss.InstanceId != 0)
                foreach (var unit in _world.UnitsNear(boss.WorldScene, center.X, center.Z, reach + 0.5f))
                    if (unit is TowerPetUnit tp && !tp.Dead && tp.Hp > 0 && InBossArea(skill, origin, center, face, tp.X, tp.Z, index)) pets.Add(tp);
                    else if (unit is CompanionUnit c && !c.Dead && c.Hp > 0 && InBossArea(skill, origin, center, face, c.X, c.Z, index)) companions.Add(c);
            victims.Sort((a, b) => MonsterService.Distance(center.X, center.Z, a.Position.X, a.Position.Z)
                .CompareTo(MonsterService.Distance(center.X, center.Z, b.Position.X, b.Position.Z)));
            if (victims.Count > skill.MaxTargets) victims.RemoveRange(skill.MaxTargets, victims.Count - skill.MaxTargets);
            int room = Math.Max(0, skill.MaxTargets - victims.Count);
            if (pets.Count > room) pets.RemoveRange(room, pets.Count - room);
            room -= pets.Count;
            if (companions.Count > room) companions.RemoveRange(room, companions.Count - room);
        }
        if (skill.Area != BossSkillArea.Target)
            await BossAreaLanded.InvokeAsync(boss, skill, origin, center, face);
        if (victims.Count > 0)
            await MonsterSkillHitAsync(boss, skill.Row, victims, boss.Uid, session, skill.Damages ? options.DamagePercent : 0, bossDebuffsOnly: true);
        if (skill.PushEffect > 0)
            foreach (var victim in victims)
            {
                if (!BossCastCurrent(boss, serial)) break;
                await PushPlayerAsync(boss, skill, victim);
            }
        foreach (var tp in pets)
        {
            if (!BossCastCurrent(boss, serial)) break;
            if (!tp.Dead && tp.Hp > 0 && skill.Damages) await DamageTowerPetAsync(boss, tp, skill.Row, skill.Id, session, show, options.DamagePercent);
        }
        // (inferred) An area that hits tower pets hits the companions in it too, through the companion damage path.
        foreach (var companion in companions)
        {
            if (!BossCastCurrent(boss, serial)) break;
            if (!companion.Dead && companion.Hp > 0 && !companion.Removed && skill.Damages)
                await DamageCompanionAsync(boss, companion, skill.Row, skill.Id, session, show, options.DamagePercent);
        }
    }

    /// <summary>Whether (x, z) is inside the skill's area: a circle around the boss or its marked point (for a ringed area,
    /// hit <paramref name="hit"/>'s ring, BossSkill.HitRings), a fan or a rectangle ahead of the boss in the direction it
    /// faced when the cast began.</summary>
    internal static bool InBossArea(BossSkill skill, Vec3 origin, Vec3 center, float face, float x, float z, int hit = -1)
    {
        switch (skill.Area)
        {
            case BossSkillArea.AroundSelf:
            case BossSkillArea.AroundTarget:
                {
                    float d = MonsterService.Distance(center.X, center.Z, x, z);
                    return skill.HitRings is { } rings && hit >= 0 && hit < rings.Length
                        ? d >= rings[hit].Inner - 0.1f && d <= rings[hit].Outer + 0.1f
                        : d <= skill.Radius + 0.1f;
                }
            case BossSkillArea.Fan:
                {
                    float dx = x - origin.X, dz = z - origin.Z;
                    if (MathF.Sqrt(dx * dx + dz * dz) > skill.Radius + 0.1f) return false;
                    if (dx * dx + dz * dz < 0.25f) return true; // standing on the boss
                    var (forward, side) = FacingOffset(dx, dz, face);
                    return Math.Atan2(Math.Abs(side), forward) <= skill.AngleDeg * Math.PI / 360;
                }
            case BossSkillArea.Rect:
                {
                    float dx = x - origin.X, dz = z - origin.Z;
                    var (forward, side) = FacingOffset(dx, dz, face);
                    return forward >= -0.5 && forward <= skill.Radius + 0.1f && Math.Abs(side) <= skill.Width / 2 + 0.1f;
                }
            default:
                return false;
        }
    }

    /// <summary>The offset (dx, dz) as distances ahead of and beside a caster facing <paramref name="face"/> degrees.</summary>
    internal static (double Forward, double Side) FacingOffset(double dx, double dz, float face)
    {
        double radians = face * Math.PI / 180;
        return (dx * Math.Sin(radians) + dz * Math.Cos(radians), dx * Math.Cos(radians) - dz * Math.Sin(radians));
    }

    /// <summary>A knockback or a pull of a player the skill hit, along the line from the boss, on the show's displacement
    /// effect (31112, MoveType 2, as a player skill moves its target).</summary>
    private Task PushPlayerAsync(MonsterUnit boss, BossSkill skill, GameSession p) => p.WorldScene == boss.WorldScene
        ? KnockPlayerAsync(p, boss.X, boss.Z, skill.PushDistance, skill.Id, skill.PushEffect, skill.PushMs)
        : Task.CompletedTask;

    /// <summary>A charge or leap: the boss moves to just short of its target (within the skill's reach) on the show's
    /// displacement effect, as a player skill's caster move (31112, MoveType 1).</summary>
    private async Task ChargeAsync(MonsterUnit boss, BossSkill skill, Vec3 to)
    {
        float dx = to.X - boss.X, dz = to.Z - boss.Z, length = MathF.Sqrt(dx * dx + dz * dz);
        float go = Math.Min(skill.Reach, length - ChargeStopShort);
        if (go < 0.5f) return;
        await DashBossAsync(boss, skill.Id, skill.ChargeEffect, skill.ChargeMs, dx / length * go, dz / length * go);
    }

    /// <summary>The boss moves by (dx, dz) as far as the ground lets it, on a skill's displacement effect (31112, MoveType 1).</summary>
    internal async Task DashBossAsync(MonsterUnit boss, int skillId, int effectId, int ms, float dx, float dz)
    {
        var (start, end) = (boss.Pos, WalkableEnd(boss.SceneEntry, boss.Pos, dx, dz));
        boss.Moving = false;
        (boss.X, boss.Y, boss.Z, boss.Face) = (end.X, end.Y, end.Z, MonsterService.Angle(start.X, start.Z, end.X, end.Z));
        await _world.ToUnitViewersAsync(boss, SkillMove, new SkillStartMoveNotify
        {
            EntityID = (ulong)boss.Uid, StartPos = start, EndPos = end, SkillConfigId = skillId, EffectId = effectId,
            MoveType = 1, StartTimestampMs = Now, Face = boss.Face, MoveTimeMs = ms,
        });
        await _world.MoveUnitAsync(boss, new MovementChangeNtf { Uid = boss.Uid, MovementInfo = boss.CurrentMovement(Now) });
    }

    /// <summary>
    /// The summon's minions around the boss (3 m), fighting its target. A minion whose NPC has a _kRespawnSkill blast
    /// (Self-Destruct Poring's Poring Explosion) stands, starts it at once and blasts the players around it when its life
    /// ends, as MvpService's field-MVP summons; at most three summons' worth live at once (inferred cap).
    /// </summary>
    private async Task SummonAsync(MonsterUnit boss, BossSkillRuntime rt, BossSkill skill, GameSession? target)
    {
        rt.Summons.RemoveAll(m => m.Removed);
        if (rt.Summons.Count(m => !m.Dead) >= skill.SummonCount * 3 || _monsters.Template(skill.SummonNpc) is not { } template) return;
        template = BossMinions.NoStrongerThan(_data, boss, template);
        var blast = skill.SummonBlast > 0 ? _data.Row("SkillConfig", skill.SummonBlast) : null;
        if (blast != null) template = template with { SpeedCm = 0, AttackRange = 0, RoamDistance = 0 };
        for (int i = 0; i < skill.SummonCount; i++)
        {
            double angle = Random.Shared.NextDouble() * Math.PI * 2;
            var at = new MapPoint(boss.X + (float)Math.Cos(angle) * 3, boss.Y, boss.Z + (float)Math.Sin(angle) * 3, boss.Face);
            if (await _monsters.SpawnSingleAsync(boss.RuntimeMap, skill.SummonNpc, at, damageRatio: boss.DamageRatio, customTemplate: template) is not { } minion) continue;
            if (boss.Dead || !ReferenceEquals(boss.BossSkills, rt))
            {
                minion.Dead = true;
                await _world.RemoveUnitAsync(minion);
                return;
            }
            rt.Summons.Add(minion);
            if (blast is { } row)
                await SendMonsterTimelineAsync(minion, new UseInSkillInfo
                {
                    SrcID = minion.Uid, SkillID = skill.SummonBlast, TargetPos = minion.Pos, Face = minion.Face,
                    SessionId = NextSessionId(), SkillMs = (int)GameData.Int(row, "_iActionTime"), StartTime = Now,
                });
            else if (target != null && !target.Dead) _monsters.Engage(minion, target);
            ScheduleRuntime(boss.WorldScene, TimeSpan.FromMilliseconds(skill.SummonLifeMs), () => SummonLifeEndsAsync(rt, minion, skill));
        }
        _log.LogInformation("Boss {Npc} summons {Count} x {Minion}", boss.Template.NpcId, skill.SummonCount, skill.SummonNpc);
    }

    private async Task SummonLifeEndsAsync(BossSkillRuntime rt, MonsterUnit minion, BossSkill skill)
    {
        if (minion.Dead) return;
        if (skill.SummonBlast > 0 && _data.Row("SkillConfig", skill.SummonBlast) is { } row)
        {
            float radius = BossSkillRadius(row);
            int max = (int)Math.Max(1, GameData.Int(row, "_iTargetMax"));
            var near = new List<GameSession>();
            _world.CollectPlayers(minion.WorldScene, minion.X, minion.Z, radius + 0.5f, near);
            near.RemoveAll(p => p.Role == null || p.Dead || p.SceneLoading);
            near.Sort((a, b) => MonsterService.Distance(minion, a).CompareTo(MonsterService.Distance(minion, b)));
            if (near.Count > max) near.RemoveRange(max, near.Count - max);
            await MonsterSkillHitAsync(minion, row, near, minion.Uid, damagePercent: _monsters.BossOptions.DamagePercent);
        }
        // The corpse stays in Summons until it is removed: the boss's end removes any that are still there.
        if (!minion.Dead) await _monsters.KillAsync(minion);
    }

    /// <summary>A blast row's radius: _kRange in cm when real, else the default.</summary>
    private float BossSkillRadius(JsonElement row) => Numbers(row, "_kRange") is { Length: > 0 } range && range[0] >= 100
        ? (float)range[0] / 100 : _monsters.BossOptions.DefaultRadius;

    /// <summary>
    /// A raid trial's boss performance (DungeonService.RaidTrials): the row's show for <paramref name="ms"/> on the cast
    /// wire, without hits (Orc Hero raising his shield, Ilmo beating the drum), at the boss or aimed at
    /// <paramref name="at"/> facing <paramref name="face"/> (Osiris's Dark Pulse). Returns its session for an interrupt.
    /// </summary>
    internal async Task<long> PlayBossShowAsync(MonsterUnit boss, int skillId, int ms, Vec3? at = null, float? face = null)
    {
        long session = NextSessionId();
        await SendMonsterTimelineAsync(boss, new UseInSkillInfo
        {
            SrcID = boss.Uid, SkillID = skillId, TargetPos = at ?? boss.Pos, Face = face ?? boss.Face, SessionId = session, SkillMs = ms,
            StartTime = Now,
        });
        return session;
    }

    /// <summary>Sends a WarningRange effect (31119) at <paramref name="at"/> turned to <paramref name="angle"/> (Mirko's
    /// replay decals 14780108-14780608 and Isti's per-player 5 m red circle 14722402).</summary>
    internal Task PlayWarningRangeAsync(MonsterUnit boss, Vec3 at, float angle, int effectId, int skillId, long targetId = 0) =>
        _world.ToUnitViewersAsync(boss, SkillEffect, new SkillEffectDisplayNotify
        {
            SourceId = boss.Uid, MasterId = boss.Uid, TargetId = targetId, EffectId = effectId,
            EffectType = DisplayWarningRange, TargetPos = at.Clone(), Angle = ((angle % 360) + 360) % 360, SkillId = skillId,
        });

    /// <summary>Ends a performance early (31103 Interrupted, its warnings cleared): the trial was solved.</summary>
    internal Task InterruptBossShowAsync(MonsterUnit boss, long session) => session <= 0 || boss.Dead ? Task.CompletedTask
        : _world.ToUnitViewersAsync(boss, SkillEnd, new SkillEndNotify
        {
            SrcID = boss.Uid, SessionId = session, Type = SkillEndNotify.Types.SkillEndType.Interrupted, ClearEffect = true,
            InterruptedInfo = new SkillInterruptedInfo { Type = SkillInterruptedInfo.Types.SkillInterruptType.State },
        });

    /// <summary>The boss's specials ended: interrupt the cast in flight (31103, its warnings cleared) and despawn its summons.</summary>
    private async Task EndBossSkillsAsync(MonsterUnit boss, BossSkillRuntime rt, bool interrupt)
    {
        if (interrupt && rt.ActiveSession != 0)
            await _world.ToUnitViewersAsync(boss, SkillEnd, new SkillEndNotify
            {
                SrcID = boss.Uid, SessionId = rt.ActiveSession, Type = SkillEndNotify.Types.SkillEndType.Interrupted, ClearEffect = true,
                InterruptedInfo = new SkillInterruptedInfo { Type = SkillInterruptedInfo.Types.SkillInterruptType.State },
            });
        // Removed at once, corpses included: a dungeon room releases its scene right after its boss leaves it.
        foreach (var minion in rt.Summons.ToArray())
        {
            minion.Dead = true;
            await _world.RemoveUnitAsync(minion);
        }
        rt.Summons.Clear();
        foreach (var ground in rt.Grounds.ToArray()) await RemoveGroundAsync(rt, ground);
    }

    private const long GroundUidBase = (1L << 52) | (1L << 47); // below 2^53, see DungeonService.SceneActorUidBase
    private long _groundSerial;

    /// <summary>A skill's ground object (BossSkill.GroundNpc): the field MVPs' coffin-less props such as Osiris's Horong,
    /// Moonlight Flower's bell or Dracula's tombstone, shown where the skill lands for its life (inferred).</summary>
    private async Task PlaceGroundAsync(MonsterUnit boss, BossSkillRuntime rt, BossSkill skill, Vec3 at)
    {
        long now = Now;
        var ground = new MvpFieldUnit
        {
            Uid = GroundUidBase | ++_groundSerial, SceneEntry = boss.SceneEntry, InstanceId = boss.InstanceId, RuntimeMap = boss.RuntimeMap,
            NpcId = skill.GroundNpc, EntityType = 4, Boss = boss, BornMs = now, EndMs = now + skill.GroundLifeMs,
            X = at.X, Y = at.Y, Z = at.Z, Face = boss.Face,
        };
        rt.Grounds.Add(ground);
        await _world.AddUnitAsync(ground);
        ScheduleRuntime(boss.WorldScene, TimeSpan.FromMilliseconds(skill.GroundLifeMs), () => GroundEndsAsync(boss, rt, ground, skill));
    }

    /// <summary>The object goes; one with a _kRespawnSkill (the tombstone's Gravestone Blast) first blasts the players around it.</summary>
    private async Task GroundEndsAsync(MonsterUnit boss, BossSkillRuntime rt, MvpFieldUnit ground, BossSkill skill)
    {
        if (ground.Gone) return;
        if (skill.GroundBlast > 0 && !boss.Dead && ReferenceEquals(boss.BossSkills, rt) && _data.Row("SkillConfig", skill.GroundBlast) is { } row)
        {
            float radius = BossSkillRadius(row);
            var near = new List<GameSession>();
            _world.CollectPlayers(ground.WorldScene, ground.X, ground.Z, radius + 0.5f, near);
            near.RemoveAll(p => p.Role == null || p.Dead || p.SceneLoading);
            if (near.Count > 0) await MonsterSkillHitAsync(boss, row, near, ground.Uid, damagePercent: _monsters.BossOptions.DamagePercent);
        }
        await RemoveGroundAsync(rt, ground);
    }

    private async Task RemoveGroundAsync(BossSkillRuntime rt, MvpFieldUnit ground)
    {
        if (ground.Gone) return;
        ground.Gone = true;
        rt.Grounds.Remove(ground);
        await _world.RemoveUnitAsync(ground);
    }
}
