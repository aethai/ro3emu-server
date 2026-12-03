using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>An owned skill NPC/trigger. NPCConfig identity and MG_Entity.owner survive AOI re-entry.</summary>
public sealed class SkillObject : WorldUnit
{
    public required GameSession OwnerSession { get; init; }
    public required long OwnerId { get; init; }
    public required int NpcId { get; init; }
    public required int EntityType { get; init; }
    public required ActiveSkillCast Cast { get; init; }
    public required long ExpiresMs { get; init; }
    public long NextTickMs { get; set; }
    public int IntervalMs { get; init; }
    public float Radius { get; init; }
    public bool Trap { get; init; }
    public bool Busy { get; set; }
    public bool Removing { get; set; }
    public int Charges { get; set; }
    /// <summary>Strikes left where the row counts them (Meteor Storm "strikes in ${6} waves"), -1 otherwise. It stays shown to its expiry.</summary>
    public int WavesLeft { get; set; } = -1;
    /// <summary>Hits left before it goes (Fire Wall "disappear early after being touched by enemies ${7} times"), -1 otherwise.</summary>
    public int TouchesLeft { get; set; } = -1;
    public int ProtectionDistanceType { get; init; }
    public HashSet<int> Skills { get; } = [];

    public override EntityBase Entity() => new()
    {
        Uuid = (ulong)Uid, EntityTemplateID = (ulong)NpcId, EntityType = EntityType, Owner = OwnerId,
        AiMasterEntityId = (ulong)OwnerId, EntityCamp = 1, State = EntityState.Alive, BornTimeMs = Cast.StartMs,
        Face = Face, MovementInfo = new MovementInfo { Pos = Pos, Face = Face, ServerTime = NowMs },
        NotifyType = EntityBase.Types.NotifyType.All,
    };
}

public sealed partial class CombatEffectsService
{
    private long _skillObjectIds = 0x600000000000L;

    /// <summary>SkillConfig._kScriptLogic of a flying mount's take-off/landing (both pairs share these two scripts).</summary>
    private const string FlightTakeOffScript = "normal_leisuremount_upper", FlightLandingScript = "normal_leisuremount_below";

    internal async Task ResolveCastAsync(GameSession s, ActiveSkillCast action)
    {
        var row = action.Row;
        if (!CurrentCastMap(s, action)) return;
        foreach (var handler in CastLanded.Handlers)
        {
            await handler(s, row);
            if (!CurrentCastMap(s, action)) return;
        }
        if (TryAdmitOwnSkill(s, action.Request.SkillId) is { Rule: var ownRule })
        {
            await ownRule.LandOwnSkillAsync(s, row);
            return;
        }
        // A flying mount's take-off/landing only moves its rider; their enemy-selector templates hit nobody.
        if (Script(row) is FlightTakeOffScript or FlightLandingScript) { await MountFlightSwitchAsync(s, action); return; }
        if (IsResurrection(row))
        {
            var target = FindPlayer(s, action.Request.TargetId, dead: true);
            if (target == null || target.SceneLoading || _buffs.HasForbidden(target, ForbiddenState.Revive)
                || s.WorldState.ResurrectionCastId != action.Id
                || Distance(s.Position, target.Position) > Range(row) + 1.5f) return;
            s.WorldState.ResurrectionCastId = 0;
            if (action.Request.SkillId == (Data.Config.PublicParams.Of(_data).WorldTreeSkillId ?? 0))
            {
                if (ReviveItemSkill != null && await ReviveItemSkill(s, target, row))
                    await _buffs.NotifyWorldTreeReviveAsync(s, target.Role!.Name);
            }
            else if (ReviveOffer != null) await ReviveOffer(s, target, row);
            return;
        }
        if (EndureWhileCasting(Script(row))) await _buffs.AddAsync(s, EndureBuff, Math.Max(1, action.ActionMs), s.Role!.Id);
        if (await CreateSkillObjectAsync(s, action))
        {
            // A field resolves its effects later; "After using [Meteor Storm] ..." talent procs centre on its target point.
            if (!action.Request.IsExtraSkill)
                foreach (var handler in CastResolved.Handlers)
                {
                    if (!CurrentCastMap(s, action)) break;
                    await handler(s, action, [], new SkillHitInfo());
                }
            return;
        }
        if (!CurrentCastMap(s, action)) return;
        // SkillConfig._bMovement is enum_SkillLockMoveType (may the caster walk while casting), not a displacement.
        await EndReadingAsync(s, action);
        if (ReturnsToShadow(s, row)) { await ReturnToShadowAsync(s, action); return; }
        if (Script(row) is "RetreatingShadows" or "RetreatingShadowsS1") LeaveShadow(s, action);
        await MoveCasterAsync(s, action);
        if (!CurrentCastMap(s, action)) return;
        if (await StartChannelAsync(s, action)) return;
        if (Script(row) == "VenomSplasher") { await PlantDynamiteAsync(s, action); return; }
        if (Script(row) == "BombSuicide1") { await EnergyReleaseAsync(s, action); return; }
        // High-Energy Impact and its Melody forms (Soul Echo): the take-off rows, each landing ten rows up.
        if (Script(row) is "AxeLeapAttack" or "AxeLeapAttackS1BD1" or "AxeLeapAttackS1BD2") { await HighEnergyTakeOffAsync(s, action); return; }
        if (Script(row) is "huixuanshizizhan" or "huixuanshizizhanS1") // its Graffiti Mastery form (Soul Echo) spends the blades too
        {
            await ApplyEffectsAsync(s, WithRow(action, await CrossRipperRowAsync(s, row)), action.Request.TargetPos ?? action.Origin);
            return;
        }
        await ApplyEffectsAsync(s, action, action.Request.TargetPos ?? action.Origin);
    }

    /// <summary>
    /// The take-off/landing (<see cref="MountFlightSwitch"/>) starts its _kLogicData[1] ms after the cast's action began
    /// (0 for the balloon's pair, 1133 ms for the dragon's take-off, which climbs only after its Takeoff animation has
    /// begun), and only while that cast still runs.
    /// </summary>
    private async Task MountFlightSwitchAsync(GameSession s, ActiveSkillCast action)
    {
        if (MountFlightSwitch is not { } flight) return;
        long delay = new SkillConfig(action.Row).LogicData is [_, var after, ..] ? Math.Max(0, after) : 0;
        long wait = action.StartMs + action.ChantMs + delay - Now;
        var (skill, aimed) = (action.Request.SkillId, action.Request.TargetPos?.Clone());
        if (wait <= 0) { await flight(s, skill, aimed); return; }
        ScheduleRuntime(action.WorldScene, TimeSpan.FromMilliseconds(wait), () => Live(s, action) ? flight(s, skill, aimed) : Task.CompletedTask);
    }

    /// <summary>Chain Lightning: "the designated ST enemy ... and up to ${3} Other enemies within ${2} meters of the target". Its _kRange is [0].</summary>
    private static float? ChainRadius(JsonElement row) => Script(row) == "ChainLightning"
        && new SkillConfig(row).DescData is [_, var metres, ..]
        && float.TryParse(metres, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float radius) ? radius : null;

    /// <summary>
    /// A locked row (_iRelease 1) with _iRangeType 2 and _kRange [0] names no area: Shield Boomerang's "the selected ST enemy",
    /// Rain of Spears' "toward the locked target" (122 playable rows of 11 groups). Read as an area it was a 0.1 m circle where
    /// the target stood at the cast, so one that had walked was missed. (inferred) It hits the locked target where it stands;
    /// a text's splash or area beside that target (Rain of Spears' 5m*10m, Spear Throw's "2 Other enemies") is not in the row.
    /// </summary>
    internal static bool LocksItsTarget(JsonElement row)
    {
        var skill = new SkillConfig(row);
        return skill.RangeType == SkillRelease.Area && skill.Release == SkillRelease.Lock && skill.Range is [0];
    }

    internal List<MonsterUnit> SelectEnemies(GameSession s, ActiveSkillCast action, Vec3 center, float? radiusOverride = null)
    {
        var row = action.Row;
        if (radiusOverride == null && EnemiesByText(s, action, center) is { } byText) return byText;
        var skill = new SkillConfig(row);
        int max = Script(row) is "LandMine" or "ClaymoreTrap" or "FreezingTrap" or "BlastMine" ? TrapTargets(row)
            : Script(row) == "BombSuicide1" ? int.Parse(skill.DescData[2], System.Globalization.CultureInfo.InvariantCulture) // Energy Release: "up to ${3} enemies"; its row holds 1
            : FieldTargets(row) is > 0 and var fieldTargets ? fieldTargets : (int)Math.Max(1, GameData.Int(row, "_iTargetMax"));
        if ((GameData.Int(row, "_iRangeType") != 2 && !AreaDespiteRangeType(skill) || LocksItsTarget(row) && action.Request.TargetId != 0) && radiusOverride == null)
        {
            var target = FindMonster(s.WorldScene, action.Request.TargetId);
            return target != null && target.Hp > 0 && CanHitMonster(s, target) && Relation(row, false, race: target.Template.Race) ? [target] : [];
        }
        if (radiusOverride == null && GameData.Int(row, "_iRelease") is not (SkillRelease.Lock or SkillRelease.DragRect
            or SkillRelease.DragCircle)) center = action.Origin;
        float height = GameData.Int(row, "_iAreaHeightRange") / 100f;
        // Read once for every candidate below, not by name from the row per candidate.
        DashStrip? dash = radiusOverride == null && Script(row) is "yingliu" or "yingliuS1" ? DashStrip.Of(row) : null; // read once
        var area = PetCombatService.SkillArea.Of(row);
        // A radius override is a plain circle around the given center; otherwise the row's own area.
        bool InShape(MonsterUnit m) => radiusOverride is { } radius
            ? (height <= 0 || MathF.Abs(m.Y - center.Y) <= height) && Distance(center, m.Pos) <= radius + 0.1f
            : dash is { } strip ? strip.Contains(action.Origin, action.Request.Face, m.Pos)
            : area.Contains(action.Origin, center, action.Request.Face, m.Pos);
        var map = _world.Map(s.WorldScene);
        // Only the units near the area are tested (a field map holds ~1500 and every area hit tested them all); the
        // bound holds every shape InShape accepts, so the result is the same set in the same order.
        IEnumerable<WorldUnit> candidates = dash is { } bounded
            ? map.Near(action.Origin.X, action.Origin.Z, bounded.Bound + MapInstance.CellSize)
            : map.Near(center.X, center.Z, (radiusOverride ?? AreaBound(row)) + MapInstance.CellSize);
        // The row's selectors decide by race alone here, so each race is read once per cast, not once per candidate.
        ulong known = 0, hostile = 0;
        bool HostileRace(int race)
        {
            if (race is < 0 or > 63) return Relation(row, false, race: race);
            ulong bit = 1UL << race;
            if ((known & bit) == 0) { known |= bit; if (Relation(row, false, race: race)) hostile |= bit; }
            return (hostile & bit) != 0;
        }
        var hits = new List<(float Distance, long Uid, MonsterUnit Unit)>();
        foreach (var unit in candidates)
            if (unit is MonsterUnit m && m.Hp > 0 && CanHitMonster(s, m) && HostileRace(m.Template.Race) && InShape(m))
                hits.Add((Distance(center, m.Pos), m.Uid, m));
        // Nearest first, then by uid: the order OrderBy(distance).ThenBy(uid) gave.
        hits.Sort(static (a, b) => a.Distance.CompareTo(b.Distance) is var c and not 0 ? c : a.Uid.CompareTo(b.Uid));
        var result = new List<MonsterUnit>(Math.Min(max, hits.Count));
        for (int i = 0; i < hits.Count && i < max; i++) result.Add(hits[i].Unit);
        return result;
    }

    /// <summary>A radius around the area's center that holds every shape <see cref="SkillAreaContains"/> accepts: the
    /// range, twice the largest of its width and offsets, and the default 3 m width. A filter only, never a rule.</summary>
    private static float AreaBound(JsonElement row)
    {
        var range = new SkillConfig(row).Range;
        double radius = (range.Length > 0 ? range[0] : 300) / 100.0;
        double extra = Math.Max(range.ElementAtOrDefault(1), Math.Max(range.ElementAtOrDefault(3), range.ElementAtOrDefault(4))) / 100.0;
        return (float)(radius + 2 * extra + 3);
    }

    /// <summary>The monsters a cast's own row covers now, nearest its point first.</summary>
    internal List<MonsterUnit> MonstersInCastArea(GameSession s, ActiveSkillCast action) =>
        SelectEnemies(s, action, action.Request.TargetPos ?? action.Origin);

    private sealed class EffectContext
    {
        public required GameSession Caster;
        public required ActiveSkillCast Action;
        public required Vec3 Center;
        public required SkillObject? Field;
        public required Accounts.Role CastingRole;
        public required JsonElement Row;
        public required string Script;
        public required Func<bool> CurrentCaster;
        public required Func<bool> CanApplyMoreEffects;
        public required Func<bool> CurrentKillRecipient;
        /// <summary>The damage each monster took from this cast, which it hates the caster for.</summary>
        public Dictionary<MonsterUnit, long> Dealt { get; } = [];
    }

    internal async Task ApplyEffectsAsync(GameSession s, ActiveSkillCast action, Vec3 center, SkillObject? field = null,
        IReadOnlyList<MonsterUnit>? chosenTargets = null, IReadOnlyList<GameSession>? chosenAllies = null)
    {
        _character.ReuseStatsInThisWork(s);
        if (s.Dead || s.Role?.Id != action.OwnerId || s.WorldScene != action.WorldScene || s.SceneLoading
            || s.SceneGeneration != action.SceneGeneration || field?.Removing == true
            || !ReferenceEquals(s.Attachment, action.Attachment) || action.Attachment?.Cancelled == true
            || action.SourceEligible?.Invoke() == false) return;
        var castingRole = s.Role;
        bool CurrentCaster() => ReferenceEquals(s.Role, castingRole) && !s.SceneLoading
            && s.SceneGeneration == action.SceneGeneration && (field != null ? !field.Removing : !action.Cancelled)
            && s.WorldScene == action.WorldScene && _sessions.Contains(s) && (action.SourceEligible?.Invoke() ?? true);
        bool CanApplyMoreEffects() => CurrentCaster() && ReferenceEquals(s.Attachment, action.Attachment)
            && action.Attachment?.Cancelled != true;
        // A published death still owes its callbacks after the cast/field is cancelled.
        // A cancelled but unchanged lease can finish committed consequences under its admitted owner.
        bool CurrentKillRecipient() => ReferenceEquals(s.Role, castingRole) && !s.SceneLoading
            && s.SceneGeneration == action.SceneGeneration && s.WorldScene == action.WorldScene
            && ReferenceEquals(s.Attachment, action.Attachment)
            && _sessions.Contains(s);
        var ctx = new EffectContext
        {
            Caster = s, Action = action, Center = center, Field = field, CastingRole = castingRole,
            Row = action.Row, Script = Script(action.Row),
            CurrentCaster = CurrentCaster, CanApplyMoreEffects = CanApplyMoreEffects, CurrentKillRecipient = CurrentKillRecipient,
        };
        var targets = SelectEffectMonsterTargets(ctx, chosenTargets);
        var alreadySlowed = await ApplyEffectPlayerTargetsAsync(ctx, targets);
        if (!CanApplyMoreEffects()) return; // player publication can yield before any monster hit is committed
        bool friendly = chosenAllies != null || Relation(ctx.Row, true, true) || Relation(ctx.Row, true);
        var allies = friendly ? SelectFriendlyRecipients(ctx, chosenAllies) : [];
        var stats = _character.Stats(s);
        int attackElement = AttackElement(s, ctx.Row);
        var attacker = new CombatService.Fighter(stats[AttributeId.Atk], stats[AttributeId.Matk], stats[AttributeId.Hit], stats[AttributeId.Cri], s.Progress!.Level, attackElement)
        { FixedDamage = (s.GmCombat & GmCombatSwitches.FixedDamage) != 0, Attributes = PlayerAttributes(s, stats), Race = PlayerRace, Size = PlayerSize };
        var hit = new SkillHitInfo
        {
            SrcID = field?.Uid ?? action.SourceId, SkillId = action.Request.SkillId, SessionId = action.Id,
            RootCtxGuid = action.Id, ComboIndex = action.Request.ComboIndex, ShowPoint = HitShowPoint(ctx.Row),
            Split = HitSplit(ctx.Row), SrcElement = attackElement,
        };
        var killed = new List<MonsterUnit>();
        var processed = new List<MonsterUnit>();
        if (TargetCountRow != null && targets.Count > 0) ctx.Row = TargetCountRow(s, ctx.Row, targets.Count);
        bool damage = Numbers(ctx.Row, "_kDamageParam1").Any(v => v > 0) || Numbers(ctx.Row, "_kDamageParam2").Any(v => v > 0);
        try
        {
            await ApplyMonsterTargetsAsync(ctx, targets, attacker, alreadySlowed, damage, hit, processed, killed);
            var buffed = await ApplyFriendlyRecipientsAsync(ctx, friendly ? allies : [s], stats, targets.Count, friendly, damage, hit);
            await PublishEffectHitAsync(ctx, hit, processed, buffed, friendly, damage);
            await FinalizeKilledMonstersAsync(ctx, killed, includeInterrupts: true);
        }
        finally { await FinalizeKilledMonstersAsync(ctx, killed, includeInterrupts: false); }
        // A player's own cast: not a field, not an extra cast such as a talent proc, so procs never chain.
        if (field == null && !action.Request.IsExtraSkill)
            foreach (var handler in CastResolved.Handlers)
            {
                if (!CanApplyMoreEffects()) break;
                await handler(s, action, processed, hit);
            }
    }

    private List<MonsterUnit> SelectEffectMonsterTargets(EffectContext ctx, IReadOnlyList<MonsterUnit>? chosenTargets)
    {
        var targets = chosenTargets?.Where(m => m.Hp > 0 && CanHitMonster(ctx.Caster, m)).ToList()
            ?? (ChainRadius(ctx.Row) is { } chain
                ? SelectEnemies(ctx.Caster, ctx.Action, FindMonster(ctx.Caster.WorldScene, ctx.Action.Request.TargetId)?.Pos ?? ctx.Center, chain)
                : SelectEnemies(ctx.Caster, ctx.Action, ctx.Center, ctx.Field?.Trap == true ? ctx.Field.Radius : null));
        // "Undead-property and Demon Race monsters within the area take ranged Holy magic damage": its selector names no race.
        if (ctx.Script == "Sanctuary") targets.RemoveAll(m => m.Template.Race != DemonRace && m.Template.Element != UndeadElement);
        return targets;
    }

    private async Task<HashSet<long>> ApplyEffectPlayerTargetsAsync(EffectContext ctx, List<MonsterUnit> targets)
    {
        var playerTargets = EffectPlayerTargets(ctx.Caster, ctx.Action, ctx.Center);
        var alreadySlowed = GuardianPreviouslySlowed(ctx.Row, targets, playerTargets);
        if (playerTargets.Length == 0) return alreadySlowed;
        // A text area counts its own targets around its locked one, which comes first; any other area, the row's nearest the caster.
        var aim = AimTextArea(ctx.Caster, ctx.Action, ctx.Center);
        int maxTargets = aim?.Area.Count ?? checked((int)Math.Max(1, GameData.Int(ctx.Row, "_iTargetMax")));
        var from = aim?.Around ?? ctx.Caster.Position;
        long locked = ctx.Action.Request.TargetId;
        var selected = targets.Select(m => (Id: m.Uid, Distance: m.Uid == locked && aim != null ? -1f : Distance(from, m.Pos)))
            .Concat(playerTargets.Select(p => p.Role is { } r
                ? (Id: r.Id, Distance: r.Id == locked && aim != null ? -1f : Distance(from, p.Position)) : (Id: 0L, Distance: float.MaxValue)))
            .OrderBy(p => p.Distance).ThenBy(p => p.Id).Take(Math.Max(1, maxTargets)).Select(p => p.Id).ToHashSet();
        targets.RemoveAll(m => !selected.Contains(m.Uid));
        ctx.Action.PlayersStruck = [.. playerTargets.Where(p => selected.Contains(p.Role!.Id))];
        await HitEventPlayersAsync(ctx.Caster, ctx.Action.PlayersStruck,
            ctx.Row, ctx.Action.Request.SkillId, HitShowPoint(ctx.Row), ctx.Action.Id, ctx.CanApplyMoreEffects,
            ctx.Action.GuardianDamage == null ? null : (id, amount) => PetCombatService.RecordGuardianDamage(ctx.Action, id, amount), ctx.Center);
        if (PetCombatService.IsGuardianEffect(ctx.Row))
            await GuardianPlayerDebuffsAsync(ctx.Caster, ctx.Row, playerTargets.Where(p => selected.Contains(p.Role!.Id)),
                alreadySlowed, ctx.CastingRole.Id, ctx.CanApplyMoreEffects);
        return alreadySlowed;
    }

    private List<GameSession> SelectFriendlyRecipients(EffectContext ctx, IReadOnlyList<GameSession>? chosenAllies)
    {
        var s = ctx.Caster;
        var allies = new List<GameSession>();
        if (chosenAllies != null)
        {
            allies.AddRange(chosenAllies.Where(p => !p.Dead && p.WorldScene == s.WorldScene));
            return allies;
        }
        if (GameData.Int(ctx.Row, "_iRelease") == 1)
        {
            var ally = ctx.Action.Request.TargetId == ctx.CastingRole.Id ? s : FindPlayer(s, ctx.Action.Request.TargetId);
            if (ally != null && Relation(ctx.Row, true, ally == s)) allies.Add(ally);
            if (ally != null && ally != s && ReachesCasterToo(ctx.Script)) allies.Add(s);
            return allies;
        }
        float radius = ctx.Field?.Radius ?? (float)(Numbers(ctx.Row, "_kRange").FirstOrDefault(0) / 100);
        // As SelectEnemies: an area released around the caster (_iRelease 0, 2-6) is centred on it, not on the point
        // the client sent, which nothing checks for those releases.
        var around = ctx.Field != null || new SkillConfig(ctx.Row).Release is SkillRelease.DragRect or SkillRelease.DragCircle
            ? ctx.Center : ctx.Action.Origin;
        bool rectangle = ctx.Field != null && new SkillConfig(ctx.Row).Range.Length > 1;
        var area = PetCombatService.SkillArea.Of(ctx.Row);
        allies.AddRange(AlliesAround(s, ctx.Row, ctx.Script, around, p => rectangle
            ? area.Contains(ctx.Action.Origin, ctx.Center, ctx.Action.Request.Face, p.Position)
            : p == s || radius > 0 && Distance(p.Position, around) <= radius));
        if (allies.Count == 0 && Relation(ctx.Row, true, true)) allies.Add(s);
        return allies;
    }

    /// <summary>The players an area row's friendly effects reach around a point: the ones its relation and script allow,
    /// the party first where it counts, nearest first, up to its field's or the row's target count.</summary>
    private IEnumerable<GameSession> AlliesAround(GameSession s, JsonElement row, string script, Vec3 around, Func<GameSession, bool> inArea) =>
        _world.PlayersIn(s.WorldScene).Where(p => !p.Dead && (Relation(row, true, p == s) || ReachesAlliesDespiteSelector(script))
                && (!PartyOnly(script) || p == s || IsSameParty(s, p)) && inArea(p))
            .OrderBy(p => OutsideThePartyAsLast(s, p, script)).ThenBy(p => Distance(p.Position, around))
            .Take(FieldTargets(row) is > 0 and var fieldTargets ? fieldTargets : (int)Math.Max(1, new SkillConfig(row).TargetMax));

    /// <summary>
    /// The players a buff row cast by <paramref name="s"/> on itself would reach, its party members among them only
    /// (#643): the caster for a single-target row, else the ones <see cref="AlliesAround"/> picks around the caster.
    /// </summary>
    internal IEnumerable<GameSession> PartyRecipientsOfSelfCast(GameSession s, JsonElement row)
    {
        var skill = new SkillConfig(row);
        if (skill.Release == SkillRelease.Lock) return [s];
        float radius = (skill.Range.FirstOrDefault() is > 0 and var cm ? cm : 0) / 100f;
        return AlliesAround(s, row, Script(row), s.Position, p => p == s || radius > 0 && Distance(p.Position, s.Position) <= radius)
            .Where(p => p == s || IsSameParty(s, p)).Append(s).Distinct();
    }

    private async Task ApplyMonsterTargetsAsync(EffectContext ctx, List<MonsterUnit> targets, CombatService.Fighter attacker,
        HashSet<long> alreadySlowed, bool damage, SkillHitInfo hit, List<MonsterUnit> processed, List<MonsterUnit> killed)
    {
        var s = ctx.Caster;
        foreach (var target in targets)
        {
            if (!ctx.CanApplyMoreEffects()) break; // a previous target's awaited callback may have invalidated the caster
            if (target.Dead || target.Hp <= 0) continue; // another awaited cast may already own this death source
            processed.Add(target);
            if (damage) await ApplyMonsterHitDamageAsync(ctx, target, attacker, hit, killed);
            if (ctx.CanApplyMoreEffects())
                foreach (var tuple in HostileBuffs(ctx.Row))
                    // Signum Crucis on Holy Light: "reduces the Physical DEF of Undead-property targets and Demon Race targets"
                    if (ctx.CanApplyMoreEffects() && (ctx.Script != "HolyLight2" || target.Template.Race == DemonRace || target.Template.Element == UndeadElement)
                        && (ctx.Script != "LexDivina" || !target.Template.IsBoss) // "inflicts Silence on normal monsters or players"
                        && PetCombatService.GuardianAllowsHostileBuff(ctx.Row, tuple, alreadySlowed.Contains(target.Uid))
                        && RollHostileBuff(tuple, s, null, null, target, out int id, out int duration))
                    {
                        await _buffs.AddSupportAsync(target, id, duration, ctx.CastingRole.Id,
                            attributeMultiplier: GuardianPetRules.BuffMultiplier(ctx.Row), guardianOwned: PetCombatService.IsGuardianEffect(ctx.Row));
                        ctx.Action.StatusLanded?.Add(target.Uid);
                    }
            if (ctx.CanApplyMoreEffects() && ctx.Row.TryGetProperty(SkillConfig.GuaranteedStatusField, out var guarantee)
                && ctx.Action.StatusLanded?.Contains(target.Uid) == false
                && RollHostileBuff(guarantee, s, null, null, target, out int sureId, out int sureDuration))
                await _buffs.AddSupportAsync(target, sureId, sureDuration, ctx.CastingRole.Id);
            if (ctx.CanApplyMoreEffects() && ctx.Script is ("Provoke" or "Taunt")) _monsters.Provoke(target, s);
            if (ctx.CanApplyMoreEffects() && !target.Dead && target.Hp > 0) await DisplaceTargetAsync(s, ctx.Action, target, ctx.Center);
        }
    }

    private async Task ApplyMonsterHitDamageAsync(EffectContext ctx, MonsterUnit target, CombatService.Fighter attacker,
        SkillHitInfo hit, List<MonsterUnit> killed)
    {
        var s = ctx.Caster;
        var (amount, result) = MonsterHitDamage(s, attacker, target, ctx.Row, ctx.Script);
        long beforeShield = amount;
        if (!target.Invulnerable) amount = await _buffs.AbsorbAsync(target, amount); // a protected unit keeps its shield too
        long shieldDamage = beforeShield - amount;
        long beforeHp = target.Hp;
        amount = target.Wound(amount);
        long effective = beforeHp - target.Hp;
        PetCombatService.RecordGuardianDamage(ctx.Action, target.Uid, amount);
        ctx.Dealt[target] = amount;
        if (target.Hp == 0) killed.Add(target); // reserve before awaited damage callbacks
        if (effective > 0 && target.Hp > 0) await _buffs.BreakHitControlsAsync(target);
        await SettleMonsterHitAsync(s, target, beforeHp, amount);
        if (ctx.CanApplyMoreEffects())
            foreach (var handler in DealtAsync.Handlers)
            {
                if (!ctx.CanApplyMoreEffects()) break;
                await handler(s, target, ctx.Row, amount);
            }
        // The hit is already committed; an unchanged (even cancelled) lease
        // still owns its damage callback, while a replacement lease does not.
        if (effective > 0 && ctx.CurrentKillRecipient())
            foreach (var handler in MonsterDamageApplied.Handlers)
            {
                if (!ctx.CurrentKillRecipient()) break;
                try { await handler(s, target, effective); }
                catch (Exception ex) { _log.LogError(ex, "Monster damage callback failed for {Uid}", target.Uid); }
            }
        if (ctx.Field is { TouchesLeft: > 0 } && result != DamageHitResult.Miss) ctx.Field.TouchesLeft--;
        hit.Dsts.Add(new DamageInfo
        { DstID = target.Uid, Damage = amount, SheildDamage = shieldDamage, HitResult = result, DstElement = target.Template.Element, IsDead = target.Hp == 0 });
    }

    private async Task<List<GameSession>> ApplyFriendlyRecipientsAsync(EffectContext ctx, List<GameSession> recipients,
        StatSheet stats, int enemiesHit, bool friendly, bool damage, SkillHitInfo hit)
    {
        var s = ctx.Caster;
        // Buff1 is self for hostile selectors, but actual friend recipients for ally selectors (Detoxify, Blessing).
        var buffed = new List<GameSession>(); // who a friendly buff-only cast reached: ShowBuffHitAsync plays its hit effect on them
        foreach (var recipient in recipients)
        {
            if (!ctx.CanApplyMoreEffects()) break;
            if (ctx.Field == null)
                foreach (var tuple in Tuples(ctx.Row, "_kBuff1"))
                    if (ctx.CanApplyMoreEffects() && RollBuff(tuple, out int id, out int duration)
                        && SkillBuffAllowed?.Invoke(s, recipient, id) != false && JobAllowsBuff(ctx.Script, id, recipient) && !ComesFromALoop(ctx.Script, id)
                        && ResonanceBuffAllowed?.Invoke(s, recipient, id, ctx.Action.Id) != false && (recipient == s || !BuffsTheCasterOnly(ctx.Script)))
                    {
                        if (!buffed.Contains(recipient)) buffed.Add(recipient);
                        // "For each enemy hit, You gain a Shield": a stacking shield (Rift Impact, _iMaxStack 3) lands once per enemy, up to its stack.
                        for (int pile = PilesFor(id, enemiesHit); pile > 0 && ctx.CanApplyMoreEffects(); pile--)
                            await ApplySkillBuffAsync(stats, recipient, id, duration, ctx.CastingRole.Id);
                    }
            if (friendly && damage)
            {
                double multiplier = HealRatio(s, recipient, ctx.Row, ctx.Script), flat = Numbers(ctx.Row, "_kDamageParam2").FirstOrDefault();
                // Heal's friendly branch is P1[0]/P2[0]; its enemy branch is [1] (description + select race mask).
                double formula = DamageFormula.HealFactor(new SkillConfig(ctx.Row), id => stats[id], s.Progress!.Level);
                long amount = (long)Math.Max(0, Math.Round(stats[AttributeId.Matk] * multiplier * formula / 10000 + flat));
                foreach (var modifier in ExtraHeal.Handlers) amount = modifier(s, amount);
                var healResult = DamageHitResult.Normal;
                if (Rolls.Crit() < HealCritRate(stats[AttributeId.Cri], stats[DamageAttributes.CritChance], new SkillConfig(ctx.Row).SkillCri))
                {
                    amount = (long)Math.Round(amount * HealCritMultiplier(stats[DamageAttributes.CritDamage]));
                    healResult = DamageHitResult.Critical;
                }
                var before = _character.Stats(recipient);
                amount = ModifiedHealing(HealerAttributes(s), before, amount);
                long actual = Math.Min(amount, Math.Max(0, before[101] - before[2000]));
                await _character.SetHpSpAsync(recipient, before[2000] + amount, null);
                hit.Dsts.Add(new DamageInfo { DstID = recipient.Role!.Id, Damage = actual, DamageType = DamageType.Heal, HitResult = healResult, DstElement = 1 });
                Healed.Invoke(s, actual);
                HealedRecipient.Invoke(s, recipient, actual);
                _monsters.AddHealHatred(s, recipient, actual);
                await HealedAsync.InvokeAsync(s, actual);
            }
            if (recipient == s || !BuffsTheCasterOnly(ctx.Script)) await CleanseByTextAsync(recipient, ctx.Row, ctx.Script);
            if (CleanseKinds(ctx.Row) is { Length: > 0 } kinds)
                foreach (var buff in recipient.Buffs.Where(b => BuffConfig.Get(_data, b.ConfigId) is { } config && Cleanses(kinds, config)).ToArray())
                    await _buffs.RemoveAsync(recipient, buff);
        }
        return buffed;
    }

    private async Task PublishEffectHitAsync(EffectContext ctx, SkillHitInfo hit, List<MonsterUnit> processed,
        List<GameSession> buffed, bool friendly, bool damage)
    {
        var s = ctx.Caster;
        if (hit.Dsts.Count > 0)
        {
            foreach (var result in hit.Dsts)
            {
                if (!ctx.CurrentCaster()) break;
                // LC_DamageStatistics._processDamage credits a registered unit only, and a player's ground unit is
                // none, so the caster is the source even when the hit shows the unit (inferred).
                await RecordDamageStatisticAsync(s, new DamageStatistics
                {
                    DamageSourceId = ctx.CastingRole.Id, DamageTargetId = result.DstID, DamageValue = result.Damage,
                    DamageBeShield = result.SheildDamage, DamageType = result.DamageType, HitResult = result.HitResult, SkillId = hit.SkillId,
                });
            }
            if (hit.Dsts.All(d => d.DamageType == DamageType.Heal)) hit.ShowPoint = HealEffect(new SkillConfig(ctx.Row).ScriptShow);
            if (ctx.CurrentCaster() && hit.Dsts.Any(d => d.HitResult != DamageHitResult.Miss)) await _buffs.RecoverEnergyOnHitAsync(s, ctx.Row);
            var sourceViewers = ctx.CurrentCaster() ? _world.Viewers(s).Append(s) : [];
            var hitViewers = processed.SelectMany(t => t.Viewers).Concat(sourceViewers).Distinct().ToArray();
            await SendHitBulletsAsync(hitViewers, ctx.Row, hit, ctx.CastingRole.Id);
            if (hitViewers.Length > 0)
            {
                var preparedHit = new PreparedMessage(SkillHit, hit);
                foreach (var viewer in hitViewers) await viewer.SendPreparedAsync(preparedHit);
            }
            if (ctx.CurrentCaster() && ctx.Field?.Trap == true)
                await ToPlayerAndViewersAsync(s, TrapDamage, new TrapDamageNtf { SkillConfigId = ctx.Action.Request.SkillId, DamageValue = hit.Dsts.Sum(d => d.Damage), Pos = ctx.Center.Clone() });
        }
        else if (friendly && ctx.Field == null && buffed.Count > 0 && ShowsBuffHit(ctx.Script) && ctx.CurrentCaster())
            await ShowBuffHitAsync(s, ctx.Action, ctx.Row, hit, buffed, ctx.Script);
        foreach (var target in processed)
        {
            if (!damage) continue;
            if (target.Hp == 0 && !target.DeathDurable) continue; // another cast is still committing that death
            if (target.Hp > 0) await _world.ToUnitViewersAsync(target, AoiAttrChange, MonsterService.Hp(target)); // HP 0: KillAsync
            await FightingAsync(target);
            if (target.Hp > 0 && ctx.CurrentCaster()) _monsters.AddHatred(target, s, ctx.Dealt.GetValueOrDefault(target));
        }
        if (processed.Count > 0 && ctx.CurrentCaster()) await FightingAsync(s);
    }

    private async Task FinalizeKilledMonstersAsync(EffectContext ctx, List<MonsterUnit> killed, bool includeInterrupts)
    {
        foreach (var target in killed.Where(target => target.Hp == 0 && target.DeathDurable))
        {
            if (includeInterrupts)
            {
                if (_log.IsEnabled(LogLevel.Debug)) _log.LogDebug("{Name} killed {Monster} ({Npc})", ctx.CastingRole.Name, target.Uid, target.Template.NpcId);
                await _monsters.KillAsync(target);
                foreach (var other in _sessions.AttackersOf(target))
                {
                    if (!ReferenceEquals(other.Attack?.Target, target)) continue; // retargeted while an earlier send waited
                    other.Attack = null;
                    await other.SendGameAsync(SkillEnd, new SkillEndNotify
                    {
                        SrcID = other.Role!.Id, SessionId = ctx.Action.Id, Type = SkillEndNotify.Types.SkillEndType.Interrupted,
                        InterruptedInfo = new SkillInterruptedInfo { Type = SkillInterruptedInfo.Types.SkillInterruptType.LockerInvalid },
                    });
                }
            }
            else if (!target.Dead)
            {
                try { await _monsters.KillAsync(target); }
                catch (Exception ex) { _log.LogError(ex, "Could not finalize reserved monster death for {Uid}", target.Uid); }
            }
            // A later target/effect can fail after this source committed. Its room observers must still run.
            await PublishDurableKillAsync(ctx.Caster, target, ctx.CurrentKillRecipient);
            await FinalizeLethalPublicationAsync(target);
        }
    }

    private const int PoisonedKind = 1;

    /// <summary>The status kinds (the first value of BuffConfig._kBuffCategory) a skill removes from its recipient. Healing
    /// Skills name theirs in _kLogicData: Cleanse [6, 5] Silence and Blind, Cleanse2 also [13, 9, 10] Stun, Frozen and
    /// Petrify. Antidote (jieduji, "Removes the Poisoned status from yourself") has no data. Detoxify (PoisonBoom,
    /// _kLogicData [9030], the Poisoned group) reads "immunity to Poisoned damage"; (inferred) that ends a running poison.</summary>
    internal static int[] CleanseKinds(JsonElement row) => Script(row) switch
    {
        "Cleanse" or "Cleanse2" => [.. Numbers(row, "_kLogicData").Select(kind => (int)kind)],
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

    /// <summary>
    /// An extra cast of a SkillConfig row on monsters the caller chose, through the ordinary effect path (damage, kills,
    /// statistics, 31101). It is an extra skill: it pays nothing, starts no cooldown and triggers no CastResolved. A caller
    /// that already told its timeline passes that timeline's <paramref name="sessionId"/>, so the hit belongs to it.
    /// </summary>
    internal Task CastExtraAsync(GameSession s, JsonElement row, IReadOnlyList<MonsterUnit> targets, bool parametersApplied = false,
        long sessionId = 0)
    {
        if (s.Role == null || targets.Count == 0) return Task.CompletedTask;
        var target = targets[0];
        var action = new ActiveSkillCast
        {
            Id = sessionId > 0 ? sessionId : NextSessionId(), OwnerId = s.Role.Id, WorldScene = s.WorldScene, SceneGeneration = s.SceneGeneration,
            Attachment = s.Attachment, Row = parametersApplied ? row : ExtraRow(s, row),
            Request = new CastSkillReq
            {
                SkillId = (int)new SkillConfig(row).Id, TargetId = target.Uid, TargetPos = target.Pos.Clone(), Face = s.Face,
                IsExtraSkill = true,
            },
            Origin = s.Position.Clone(), StartMs = Now, ChantMs = 0, ActionMs = 1,
        };
        return ApplyEffectsAsync(s, action, target.Pos.Clone(), chosenTargets: targets);
    }

    /// <summary>An extra cast of a friendly SkillConfig row (a heal) on the allies the caller chose; like
    /// <see cref="CastExtraAsync"/> it pays nothing and triggers no CastResolved.</summary>
    internal Task CastExtraOnAlliesAsync(GameSession s, JsonElement row, IReadOnlyList<GameSession> allies)
    {
        if (s.Role == null || allies.Count == 0) return Task.CompletedTask;
        var action = new ActiveSkillCast
        {
            Id = NextSessionId(), OwnerId = s.Role.Id, WorldScene = s.WorldScene, SceneGeneration = s.SceneGeneration,
            Attachment = s.Attachment, Row = ExtraRow(s, row),
            Request = new CastSkillReq
            {
                SkillId = (int)new SkillConfig(row).Id, TargetId = allies[0].Role!.Id, TargetPos = allies[0].Position.Clone(),
                Face = s.Face, IsExtraSkill = true,
            },
            Origin = s.Position.Clone(), StartMs = Now, ChantMs = 0, ActionMs = 1,
        };
        return ApplyEffectsAsync(s, action, allies[0].Position.Clone(), chosenTargets: [], chosenAllies: allies);
    }

    /// <summary>A ground zone of an NPC that applies <paramref name="row"/> every interval within the row's area at
    /// <paramref name="center"/> (TalentProcs: Ember Zone). Like an extra cast it triggers no CastResolved.</summary>
    internal async Task CreateZoneAsync(GameSession s, JsonElement row, int npc, Vec3 center, int intervalMs, int durationMs)
    {
        if (s.Role == null || _data.Row("NPCConfig", npc) is not { } npcRow) return;
        var action = new ActiveSkillCast
        {
            Id = NextSessionId(), OwnerId = s.Role.Id, WorldScene = s.WorldScene, SceneGeneration = s.SceneGeneration,
            Attachment = s.Attachment, Row = ExtraRow(s, row),
            Request = new CastSkillReq { SkillId = (int)new SkillConfig(row).Id, TargetPos = center.Clone(), Face = s.Face, IsExtraSkill = true },
            Origin = s.Position.Clone(), StartMs = Now, ChantMs = 0, ActionMs = 1,
        };
        var unit = new SkillObject
        {
            Uid = ++_skillObjectIds, SceneEntry = s.SceneEntry, InstanceId = s.InstanceId, RuntimeMap = s.RuntimeMap,
            OwnerSession = s, OwnerId = s.Role.Id, NpcId = npc, EntityType = (int)new NPCConfig(npcRow).NPCType, Cast = action,
            X = center.X, Y = center.Y, Z = center.Z, Face = s.Face, ExpiresMs = Now + durationMs,
            IntervalMs = Math.Max(50, intervalMs), NextTickMs = Now + intervalMs,
            Radius = (new SkillConfig(row).Range is [var range, ..] ? range : 150) / 100f,
        };
        s.Combat.SkillObjects.Add(unit);
        await _world.AddUnitAsync(unit);
    }

    /// <summary>
    /// An extra cast's row with the session's live modifiers. Not the per-id cached SkillParameterRules.Effective: a
    /// described hit (SkillConfig.AsDescribedHit) keeps its trigger's id, and that cache would return the trigger's row.
    /// </summary>
    internal JsonElement ExtraRow(GameSession s, JsonElement row) => SkillParameterRules.Effective(row,
        SkillParameterRules.Active(s, _data), [.. new SkillConfig(row).SkillCategory.Select(tag => (int)tag)]);

    /// <summary>Living players of this caster's scene within a radius of a point, nearest first (talent heals; every player
    /// counts as an ally, as a friendly area cast's selection does outside events).</summary>
    internal List<GameSession> AlliesNear(GameSession s, Vec3 center, float radius) =>
    [
        .. _world.PlayersIn(s.WorldScene).Where(p => !p.Dead && p.Role != null && Distance(p.Position, center) <= radius + 0.1f)
            .OrderBy(p => Distance(p.Position, center)).ThenBy(p => p.Role!.Id),
    ];

    /// <summary>Living monsters this caster may hit within a radius of a point, nearest first.</summary>
    internal List<MonsterUnit> MonstersNear(GameSession s, Vec3 center, float radius) =>
    [
        .. _world.Map(s.WorldScene).Units.OfType<MonsterUnit>()
            .Where(m => m.Hp > 0 && CanHitMonster(s, m) && Distance(center, m.Pos) <= radius + 0.1f)
            .OrderBy(m => Distance(center, m.Pos)).ThenBy(m => m.Uid),
    ];

    /// <summary>"Gain [Endure] while casting this skill" with no row in _kBuff1 (Flowing Shadow, Shadow Guard): its text links buff 903101.</summary>
    private const int EndureBuff = 903101;
    // "Gain [Endure] while casting this skill": Flowing Shadow, Thousand Shadows, Shadow Loop and Shadow Guard, and the S1
    // forms Freestyle Rap switches them to, which keep the text.
    private static bool EndureWhileCasting(string script) => script is "yingliu" or "yingliuS1" or "qianying" or "qianyingS1"
        or "chuanying" or "chuanyingS1" or "yuyingjie" or "yuyingjieS1";

    private int PilesFor(int buffId, int enemiesHit) => BuffConfig.Get(_data, buffId) is { MaxStack: > 1 } buff && SkillShieldRules.IsShield(buff)
        ? (int)Math.Clamp(enemiesHit, 1, buff.MaxStack) : 1;

    internal bool RollBuff(JsonElement tuple, out int id, out int duration)
    {
        id = duration = 0;
        if (tuple.GetArrayLength() < 3) return false;
        id = (int)(GameData.Number(tuple[0]) ?? 0);
        duration = (int)(GameData.Number(tuple[2]) ?? 0);
        return id > 0 && Rolls.Proc(10000) < (GameData.Number(tuple[1]) ?? 0);
    }

    /// <summary>Who a displacement moves: the caster along its facing or at its target, a target away from / toward the
    /// caster, or a target away from / toward the centre of the skill's area (its target point, or a field's position).</summary>
    internal enum DisplaceKind { CasterForward, CasterBack, CasterToTarget, CasterToPoint, TargetPush, TargetPull, CenterPush, CenterPull }

    /// <summary>
    /// Skills whose description says they move the caster or knock back / pull what they hit. The distance is the
    /// _kDescData index the description names, or, at -1, <c>Metres</c>: a pull stops that far from the caster or the
    /// centre, and a knockback whose description names no distance goes that far. Who moves and which way comes from
    /// the description and the effect's curve name (击退 knockback, 拉人 pull); the server choice of skills, the distances
    /// at -1 (1 m for a pull "in front of you" or "toward the centre", 3 m for an unnamed knockback, as the bosses' and
    /// Arrow Repel's) and a periodic pull applying once per hit are (inferred). A charge at the target stops <c>Metres</c>
    /// in front of it: the 1 m is (inferred) from Charge_Attack's "a point @{2} m in front of the designated ST enemy" and
    /// its _kDescData 1. Warg Strike's 1331203 and Warg Hunt (Ranged)'s 1333014 are in no m_kShows entry, so the move is the
    /// server's; each row's first attack point meets its charge gfx (fx_skill_wugstrike_02 at 0, fx_skill_wugdash_01 at 0.133).
    /// Not here: knock-ups (Sonic Burst, Energy Release) move nobody.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, (DisplaceKind Kind, int DescIndex, float Metres)> Displacements =
        new Dictionary<string, (DisplaceKind, int, float)>
        {
            ["BackSlide"] = (DisplaceKind.CasterBack, 0, 0),
            ["yingliu"] = (DisplaceKind.CasterForward, 0, 0),             // Flowing Shadow: "dash ${1} meters as a phantom"
            ["yingliuS1"] = (DisplaceKind.CasterForward, 0, 0),
            ["hesehuanying"] = (DisplaceKind.CasterToTarget, 4, 0),       // Shadow Step: "a point ${5} meters in front of the target"
            ["hesehuanyingS1"] = (DisplaceKind.CasterToTarget, 4, 0),
            ["DarkIllusion"] = (DisplaceKind.CasterForward, 1, 0),        // "quickly dash ${2} meters toward the target"
            ["RetreatingShadows"] = (DisplaceKind.CasterBack, 0, 0),
            ["RetreatingShadowsS1"] = (DisplaceKind.CasterBack, 0, 0),
            ["WolvesDash"] = (DisplaceKind.CasterForward, 0, 0),
            ["Charge_Attack"] = (DisplaceKind.CasterToTarget, 3, 0),      // "Charge at a designated ST enemy", _kDescData 1 m in front of it
            ["PowerSwing"] = (DisplaceKind.CasterToTarget, -1, 1),        // Heavy Axe Smash: "Move rapidly in front of the target"
            ["PowerSwing2"] = (DisplaceKind.CasterToTarget, -1, 1),
            ["PowerSwing3"] = (DisplaceKind.CasterToTarget, -1, 1),
            ["WolfAttack"] = (DisplaceKind.CasterToTarget, -1, 1),        // Warg Strike: see FarChargeOnly
            ["WolfAttackPlus"] = (DisplaceKind.CasterToTarget, -1, 1),
            ["IgnitionBreak"] = (DisplaceKind.CasterToPoint, 0, 0),       // Rift Impact: "Dives toward a designated location within ${1} meters"
            ["HesperusLit"] = (DisplaceKind.CasterToPoint, 1, 0),         // Twilight: "Leap to a selected area within ${2} meters"
            ["HesperusLits1"] = (DisplaceKind.CasterToPoint, 1, 0),
            ["ShieldsProtection"] = (DisplaceKind.TargetPush, 4, 0),      // Shield Defense: "Every ${7} seconds, inflict a ${5}-meter Knockback"
            ["WugStrike"] = (DisplaceKind.CasterToTarget, -1, 1),         // Warg Strike on the wolf: "Charge the designated ST target"
            ["WolvesShadowFar"] = (DisplaceKind.CasterToTarget, -1, 1),   // Warg Hunt: "you also dash in front of it"
            ["WolvesShadowFarBD"] = (DisplaceKind.CasterToTarget, -1, 1),
            ["HighspeedSlide"] = (DisplaceKind.CasterForward, 0, 0),
            ["HighspeedSlideMecha"] = (DisplaceKind.CasterForward, 0, 0),
            ["PinpointAttack"] = (DisplaceKind.CasterForward, 3, 0),
            ["ArrowRepel"] = (DisplaceKind.TargetPush, 3, 0),
            ["PileBunker"] = (DisplaceKind.TargetPush, 5, 0),
            ["Spear_Stab"] = (DisplaceKind.TargetPush, 3, 0),
            ["Sightrasher"] = (DisplaceKind.TargetPush, 4, 0),
            ["Jupitel_Thunder"] = (DisplaceKind.TargetPush, 3, 0),
            ["PinpointAttack2"] = (DisplaceKind.TargetPush, -1, 3),       // Fearless Charge: "inflicts Knockback"
            ["PinpointAttack3"] = (DisplaceKind.TargetPush, -1, 3),       // Earthshaker: "the final hit inflicts Knockback"
            ["Fire_Wall"] = (DisplaceKind.CenterPush, 4, 0),              // "knocks the enemy back ${5} meters" off the wall
            ["bianhualuanwu"] = (DisplaceKind.TargetPush, 7, 0),          // Whirling Whip: "${8} meters of Knockback"
            ["lianhuanbaopo"] = (DisplaceKind.TargetPush, -1, 3),         // Ninja Art: Chain Blast: "knocking them back"
            ["PetSkill_2_2_BuChongJin"] = (DisplaceKind.TargetPush, 3, 0),
            ["PhantomThrust"] = (DisplaceKind.TargetPull, -1, 1),
            ["MoonSlasher2"] = (DisplaceKind.TargetPull, -1, 1),          // Spear Formation - Crescent Moon: "pulls the targets closer"
            ["MoonSlasher2s1"] = (DisplaceKind.TargetPull, -1, 1),
            ["AxeTornadoProS1BD1"] = (DisplaceKind.TargetPull, -1, 1),    // "pulling them toward the tornado's center" (around you)
            ["AxeTornadoProS1BD2"] = (DisplaceKind.TargetPull, -1, 1),    // Melody Tidal Wave's, with Melody Hurricane's pull
            ["AxeLeapAttackS1BD2"] = (DisplaceKind.TargetPull, -1, 1),    // "pulling them toward the center of the attack" (below you)
            ["AxeLeapAttack2S1BD2"] = (DisplaceKind.TargetPull, -1, 1),
            ["QunTiShouShu"] = (DisplaceKind.TargetPull, -1, 1),          // AoE Surgery: "Aliot pulls in up to ${2} enemies"
            ["Pet_AncientTree_23452"] = (DisplaceKind.TargetPull, -1, 1),
            ["TetraVortex"] = (DisplaceKind.CenterPull, -1, 1),           // "applying 【Pull】" around the target point
            ["TetraVortex2"] = (DisplaceKind.CenterPull, -1, 1),
            ["TetraVortexcopy"] = (DisplaceKind.CenterPull, -1, 1),
            ["TetraVortex2copy"] = (DisplaceKind.CenterPull, -1, 1),
            ["VectorShock"] = (DisplaceKind.CenterPull, -1, 1),           // Gravitational Impact: "continuously pulling them in"
            ["VectorShock1"] = (DisplaceKind.CenterPull, -1, 1),
            ["VectorShock_Copy"] = (DisplaceKind.CenterPull, -1, 1),
            ["VectorShock1_Copy"] = (DisplaceKind.CenterPull, -1, 1),
        };

    /// <summary>
    /// The displacement EffectData a rule sends instead of its show's first one. The client moves a unit only on a 31112
    /// that names an effect and looks it up by id alone (LC_PerformEffect_Agent.SkillStartMove), so a skill whose show
    /// (and hit effects) carry none borrows a like one: knockbacks take Pile Bunker's flat 200 ms push 1631405, pulls
    /// Gravitational Impact's 200 ms 1234212 (Ancient Tree's rows on show 23454 the 2345207 of its own 23452). Fearless
    /// Charge and Melodic High-Energy Impact name their own: their show's first movement effect moves the caster
    /// (1162411 the charge, 16307509 the slam with a height curve), 1162412 is Fearless Charge's knockback. Which curve
    /// the original sent for the borrowed ones is (inferred).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, int> MovementEffectOverrides = new Dictionary<string, int>
    {
        ["yingliuS1"] = 1542101, // its mode row's show has no movement of its own; Flowing Shadow's 15421 (inferred)
        ["hesehuanyingS1"] = 1540104, // likewise, Shadow Step's 15401 (inferred)
        ["HesperusLits1"] = 1160707, // likewise, Twilight's 11607 (inferred)
        ["Spear_Stab"] = 1631405,
        ["Sightrasher"] = 1631405,
        ["PinpointAttack2"] = 1162412,
        ["PinpointAttack3"] = 1631405,
        ["bianhualuanwu"] = 1631405,
        ["lianhuanbaopo"] = 1631405,
        ["MoonSlasher2"] = 1234212,
        ["MoonSlasher2s1"] = 1234212,
        ["AxeTornadoProS1BD1"] = 1234212,
        ["AxeTornadoProS1BD2"] = 1234212,
        ["AxeLeapAttackS1BD2"] = 1234212,
        ["AxeLeapAttack2S1BD2"] = 1234212,
        ["QunTiShouShu"] = 1234212,
        ["Pet_AncientTree_23452"] = 2345207,
        ["VectorShock1"] = 1234212,
        ["VectorShock1_Copy"] = 1234212,
    };

    /// <summary>A displacement EffectData by id (see <see cref="MovementEffectOverrides"/>): its id and time, or (0, 0).</summary>
    internal static (int Id, int Ms) MovementEffectById(GameData data, int id) =>
        data.SkillTemplateTable("Lua_Config_EffectData").TryGetValue(id.ToString(System.Globalization.CultureInfo.InvariantCulture), out var e)
            && Movement(e) is var (ms, _) ? (id, ms) : (0, 0);

    /// <summary>An EffectData's displacement (m_kPoint.m_bMovement): its time and move curve's name, or null.</summary>
    private static (int Ms, string Curve)? Movement(JsonElement e) =>
        e.TryGetProperty("m_kPoint", out var point) && point.TryGetProperty("m_bMovement", out var moves) && moves.ValueKind == JsonValueKind.True
            ? (point.TryGetProperty("m_iMovementTime", out var ms) && ms.TryGetInt32(out int t) ? t : 0,
                point.TryGetProperty("m_kMoveCurveName", out var curve) && curve.ValueKind == JsonValueKind.String ? curve.GetString() ?? "" : "")
            : null;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (int Id, int Ms)> _movementEffects = new();

    /// <summary>
    /// The show's displacement EffectData: the lowest id in [scriptShow*100, scriptShow*100+99] with m_kPoint.m_bMovement
    /// (BackSlide 15104 -> 1510403, PileBunker 16314 -> 1631405 knockback). The client's SkillStartMove ignores a 31112
    /// without it (LC_PerformEffect_Agent.lua SkillStartMove returns on effectId nil/0).
    /// </summary>
    internal (int Id, int Ms) MovementEffect(long scriptShow) => _movementEffects.GetOrAdd(scriptShow, show =>
    {
        var (id, ms, _) = FindMovementEffect(_data, show);
        return (id, ms);
    });

    /// <summary>The show's displacement EffectData (see <see cref="MovementEffect"/>), with its move curve's name.</summary>
    internal static (int Id, int Ms, string Curve) FindMovementEffect(GameData data, long show)
    {
        var effects = data.SkillTemplateTable("Lua_Config_EffectData");
        for (long id = show * 100; id < show * 100 + 100; id++)
            if (effects.TryGetValue(id.ToString(), out var e) && Movement(e) is var (ms, curve))
                return ((int)id, ms, curve);
        return (0, 0, "");
    }

    /// <summary>Fearless Charge: "Move ${12} meters in that direction" after a knockback of its own, so the row has two rules. Its ${12} is empty;
    /// _kDescData[0] and _iDistanceMax both say 12 (inferred). 1162411 is its show's first movement, in the rows on show 111624 too.</summary>
    internal (DisplaceKind Kind, float Distance, int EffectId, int Ms)? AlsoMovesCaster(JsonElement row)
    {
        if (Script(row) != "PinpointAttack2") return null;
        var (effect, ms) = MovementEffectById(_data, 1162411);
        float distance = new SkillConfig(row).DescData is [var metres, ..]
            && float.TryParse(metres, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float read) ? read : 0;
        return effect != 0 && distance > 0 ? (DisplaceKind.CasterForward, distance, effect, ms) : null;
    }

    /// <summary>Warg Strike: "If you are more than ${6} meters from the target, you also Charge directly in front of it". The wolf's own
    /// WolfAttack rows have no such number and stay where they are.</summary>
    private bool FarChargeHolds(GameSession s, ActiveSkillCast action)
    {
        if (Script(action.Row) is not ("WolfAttack" or "WolfAttackPlus")) return true;
        var desc = new SkillConfig(action.Row).DescData;
        if (desc.Length < 6 || !float.TryParse(desc[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float beyond)) return false;
        var to = FindMonster(s.WorldScene, action.Request.TargetId)?.Pos ?? EventTarget(s, action.Request.TargetId)?.Position;
        return to != null && Distance(s.Position, to) > beyond;
    }

    private (DisplaceKind Kind, float Distance, int EffectId, int Ms)? Displacement(JsonElement row)
    {
        if (row.TryGetProperty(SkillConfig.StillHitField, out _)) return null;
        string script = Script(row);
        if (!Displacements.TryGetValue(script, out var rule)) return null;
        var (effect, ms) = MovementEffectOverrides.TryGetValue(script, out int named) ? MovementEffectById(_data, named)
            : MovementEffect(GameData.Int(row, "_iScriptShow"));
        if (effect == 0) return null;
        float distance = rule.DescIndex < 0 ? rule.Metres : (float)Numbers(row, "_kDescData").ElementAtOrDefault(rule.DescIndex);
        return distance > 0 ? (rule.Kind, distance, effect, ms) : null;
    }

    private async Task MoveCasterAsync(GameSession s, ActiveSkillCast action)
    {
        if (Displacement(action.Row) is { Kind: DisplaceKind.CasterForward or DisplaceKind.CasterBack or DisplaceKind.CasterToTarget or DisplaceKind.CasterToPoint } move
            && FarChargeHolds(s, action)) await MoveCasterAsync(s, action, move);
    }

    internal async Task MoveCasterAsync(GameSession s, ActiveSkillCast action, (DisplaceKind Kind, float Distance, int EffectId, int Ms) move)
    {
        float face = action.Request.Face + (move.Kind == DisplaceKind.CasterBack ? 180 : 0);
        double angle = face * Math.PI / 180;
        var end = move.Kind == DisplaceKind.CasterToTarget ? ChargeEnd(s, action, move.Distance)
            : move.Kind == DisplaceKind.CasterToPoint ? PointEnd(s, action, move.Distance)
            : WalkableEnd(s.SceneEntry, s.Position, (float)Math.Sin(angle) * move.Distance, (float)Math.Cos(angle) * move.Distance);
        if (end == null) return;
        // The rest of the show plays where the charge ended: a stop reported there is no walk that interrupts the cast.
        if (move.Kind is DisplaceKind.CasterToTarget or DisplaceKind.CasterToPoint) action.Origin = end.Clone();
        var start = s.Position.Clone();
        int ms = move.Ms > 0 ? move.Ms : action.ActionMs;
        await ToPlayerAndViewersAsync(s, SkillMove, new SkillStartMoveNotify
        {
            EntityID = (ulong)s.Role!.Id, StartPos = start, EndPos = end, SkillConfigId = action.Request.SkillId,
            EffectId = move.EffectId, StartTimestampMs = Now, MoveType = 1, Face = action.Request.Face, MoveTimeMs = ms,
        });
        // MoveAsync updates persistent position and AOI membership from the same authoritative destination.
        s.CarryBySkill(start, end, Now, ms);
        s.WorldState.LastWalkUtc = s.UtcNow; // the dash ends the walk it interrupted (GameSession.WalkReportLag)
        s.WorldState.Walking = false;
        await _world.MoveAsync(s, new WalkReq { Pos = end, Dir = s.Face, Face = s.Face, BStop = true }, forceTeleport: true);
    }

    /// <summary>Where a charge at the cast's target ends: that far in front of where the target stands now, clipped to
    /// navigation; null when the caster is about there already (the bosses' <see cref="ChargeAsync"/> rule).</summary>
    private Vec3? ChargeEnd(GameSession s, ActiveSkillCast action, float stopShort)
    {
        var to = FindMonster(s.WorldScene, action.Request.TargetId)?.Pos ?? EventTarget(s, action.Request.TargetId)?.Position
            ?? action.Request.TargetPos ?? s.Position;
        float dx = to.X - s.Position.X, dz = to.Z - s.Position.Z, length = MathF.Sqrt(dx * dx + dz * dz), go = length - stopShort;
        return go < 0.5f ? null : WalkableEnd(s.SceneEntry, s.Position, dx / length * go, dz / length * go);
    }

    /// <summary>Where a dive at the cast's point ends: on it, within the row's reach and navigation; null when the caster is about there already.</summary>
    private Vec3? PointEnd(GameSession s, ActiveSkillCast action, float reach)
    {
        var to = action.Request.TargetPos ?? s.Position;
        float dx = to.X - s.Position.X, dz = to.Z - s.Position.Z, length = MathF.Sqrt(dx * dx + dz * dz), go = MathF.Min(length, reach);
        return go < 0.5f ? null : WalkableEnd(s.SceneEntry, s.Position, dx / length * go, dz / length * go);
    }

    /// <summary>Where a target displacement starts from (the caster, or the area's centre) and whether it pushes; null for
    /// a caster move or no rule.</summary>
    private static (Vec3 From, bool Push)? TargetMove(DisplaceKind kind, GameSession s, Vec3 center) => kind switch
    {
        DisplaceKind.TargetPush => (s.Position, true),
        DisplaceKind.TargetPull => (s.Position, false),
        DisplaceKind.CenterPush => (center, true),
        DisplaceKind.CenterPull => (center, false),
        _ => null,
    };

    private async Task DisplaceTargetAsync(GameSession s, ActiveSkillCast action, MonsterUnit target, Vec3 center)
    {
        if (Displacement(action.Row) is not { } move || TargetMove(move.Kind, s, center) is not var (from, push) || _buffs.ResistsDisplacement(target)) return;
        float dx = target.X - from.X, dz = target.Z - from.Z;
        float length = MathF.Sqrt(dx * dx + dz * dz);
        if (length < 0.001f) return;
        // A push goes away from the caster or the centre; a pull stops the given distance in front of it.
        float distance = push ? move.Distance : -(length - move.Distance);
        if (!push && length <= move.Distance) return;
        var start = target.Pos;
        var end = WalkableEnd(s.SceneEntry, start, dx / length * distance, dz / length * distance);
        target.Moving = false;
        target.X = end.X; target.Y = end.Y; target.Z = end.Z;
        await _world.ToUnitViewersAsync(target, SkillMove, new SkillStartMoveNotify
        {
            EntityID = (ulong)target.Uid, StartPos = start, EndPos = end, SkillConfigId = action.Request.SkillId,
            EffectId = move.EffectId, MoveType = 2, StartTimestampMs = Now, Face = target.Face,
            MoveTimeMs = move.Ms > 0 ? move.Ms : 300,
        });
        await _world.MoveUnitAsync(target, new MovementChangeNtf { Uid = target.Uid, MovementInfo = target.CurrentMovement(Now) });
    }

    /// <summary>A PvP hit's knockback or pull of the player it struck, as the same skill moves a monster.</summary>
    internal Task DisplacePlayerAsync(GameSession s, GameSession target, JsonElement row, int skillId, Vec3? center) =>
        target.WorldScene == s.WorldScene && Displacement(row) is { } move && TargetMove(move.Kind, s, center ?? s.Position) is var (from, push)
            ? KnockPlayerAsync(target, from.X, from.Z, push ? move.Distance : -move.Distance, skillId, move.EffectId, move.Ms > 0 ? move.Ms : 300)
            : Task.CompletedTask;

    /// <summary>
    /// A knockback or pull of a player along the line from (<paramref name="fromX"/>, <paramref name="fromZ"/>): a push of
    /// <paramref name="go"/> m away, or with a negative value a pull that stops that far in front of the source (31112,
    /// MoveType 2, on the effect's curve), from the player's place or <paramref name="from"/>. Shared by boss skills and PvP hits.
    /// </summary>
    internal async Task KnockPlayerAsync(GameSession p, float fromX, float fromZ, float go, int skillId, int effectId, int ms, Vec3? from = null)
    {
        if (p.Dead || p.SceneLoading || p.Role is not { } role || _buffs.ResistsDisplacement(p)) return;
        var start = (from ?? p.Position).Clone();
        float dx = start.X - fromX, dz = start.Z - fromZ, length = MathF.Sqrt(dx * dx + dz * dz);
        if (length < 0.001f || go < 0 && length <= -go) return;
        float distance = go >= 0 ? go : -(length + go);
        var end = WalkableEnd(p.SceneEntry, start, dx / length * distance, dz / length * distance);
        await ToPlayerAndViewersAsync(p, SkillMove, new SkillStartMoveNotify
        {
            EntityID = (ulong)role.Id, StartPos = start, EndPos = end, SkillConfigId = skillId, EffectId = effectId,
            MoveType = 2, StartTimestampMs = Now, Face = p.Face, MoveTimeMs = Math.Max(1, ms),
        });
        p.CarryBySkill(start, end, Now, ms);
        p.WorldState.Walking = false;
        await _world.MoveAsync(p, new WalkReq { Pos = end, Dir = p.Face, Face = p.Face, BStop = true }, forceTeleport: true);
    }

    internal Vec3 WalkableEnd(long sceneId, Vec3 start, float dx, float dz)
    {
        var nav = _worldData.Map(sceneId)?.Nav;
        var end = start.Clone();
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(dx * dx + dz * dz) / 0.25));
        for (int i = 1; i <= steps; i++)
        {
            float x = start.X + dx * i / steps, z = start.Z + dz * i / steps;
            if (nav != null && !nav.CanWalk(end.X, end.Y, end.Z, x, z)) break;
            end = new Vec3 { X = x, Y = nav?.WalkHeight(x, z, end.Y) ?? end.Y, Z = z };
        }
        return end;
    }

    /// <summary>
    /// Owned ground triggers use NPCConfig identities, not WidgetConfig. Fire_Wall/Safety_Wall/Pneuma tuples explicitly
    /// reference NPCs; Hunter trap NPCs match their localized skill names. Timing/limits below are inferred from the
    /// corresponding descriptions and _kLogicData, documented per family in docs/systems/skills-rest.md.
    /// </summary>
    /// <summary>The scripts <see cref="CreateSkillObjectAsync"/> turns into a field, trap or summon; any other creates
    /// nothing. Keep it in step with that switch.</summary>
    private static bool MayCreateObject(string script) => script is "Fire_Wall" or "Quagmire" or "Fire_Pillar" or "Meteor_Storm"
        or "Lord_of_Vermilion" or "Lord_of_Vermilion_BD" or "Storm_Gust" or "Magnus_Exorcismus" or "Magnus_ExorcismusBD" or "Sanctuary"
        or "ZhongLiYuanYe" or "Safety_Wall" or "Pneuma" or "LandMine" or "ClaymoreTrap" or "FreezingTrap" or "BlastMine"
        || script.Contains("Summon", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> CreateSkillObjectAsync(GameSession s, ActiveSkillCast action)
    {
        if (!CurrentCastMap(s, action)) return true;
        var row = action.Row;
        string script = Script(row);
        if (!MayCreateObject(script)) return false; // most casts: the reads below are for the scripts the switch names
        var logic = Numbers(row, "_kLogicData");
        int npc = 0, duration = 0, interval = 1000, protection = 0, charges = 0, waves = -1, touches = -1, atOnce = 0;
        var described = new SkillConfig(row).DescData;
        double Desc(int index) => index < described.Length
            && double.TryParse(described[index], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : 0;
        bool trap = false;
        float radius = (float)(Numbers(row, "_kRange").FirstOrDefault(150) / 100);
        switch (script)
        {
            // Lord_of_Vermilion_BD is Thunder Shockwave's mode row, with the same _kLogicData and text.
            case "Fire_Wall" or "Quagmire" or "Fire_Pillar" or "Meteor_Storm" or "Lord_of_Vermilion" or "Lord_of_Vermilion_BD" or "Storm_Gust" when logic.Length >= 3:
                npc = (int)logic[0]; interval = (int)logic[1]; duration = (int)logic[2];
                if (script == "Meteor_Storm" && logic.Length > 5) waves = (int)logic[5]; // "strikes in ${6} waves"
                if (script == "Fire_Wall") { touches = (int)Desc(6); atOnce = (int)Desc(7); } // "touched by enemies ${7} times", "Up to ${8} Fire Walls"
                break;
            // "For the next ${4} sec. ... every ${5} sec.": [npc, targets, strikes, ...]; 8 strikes in 4 s. Its talent's "target count +1" edits logic[1].
            case "Magnus_Exorcismus" or "Magnus_ExorcismusBD" when logic.Length >= 3 && logic[2] > 0 && Desc(3) > 0:
                npc = (int)logic[0]; duration = (int)(Desc(3) * 1000); interval = (int)(duration / logic[2]); break;
            // "For the next ${4} seconds, every ${5} seconds": its row names no entity, NPCConfig 22000003 carries its name (inferred).
            case "Sanctuary" when Desc(3) > 0 && Desc(4) > 0:
                npc = SanctuaryNpc; duration = (int)(Desc(3) * 1000); interval = (int)(Desc(4) * 1000); break;
            // [interval, duration, ...]: "lasts 4 seconds and strikes a total of 8 times". NPCConfig 1200013 carries its name (inferred).
            case "ZhongLiYuanYe" when logic.Length >= 2:
                npc = GravitationFieldNpc; interval = (int)logic[0]; duration = (int)logic[1]; break;
            case "Safety_Wall" or "Pneuma" when logic.Length >= 8:
                npc = (int)logic[5]; duration = (int)logic[2]; radius = (float)(logic[7] / 100);
                // [targets, ?, duration, hits blocked, buff, npc, at once, radius]: logic[3] runs with the text's "block up to ${5} hits".
                protection = script == "Safety_Wall" ? 1 : 2; charges = (int)logic[3]; atOnce = (int)logic[6]; break;
            case "LandMine": npc = 22000016; trap = true; break;
            case "ClaymoreTrap": npc = 22000017; trap = true; break;
            case "FreezingTrap": npc = 22000018; trap = true; break;
            case "BlastMine": npc = 22000019; trap = true; break;
            default:
                if (script.Contains("Summon", StringComparison.OrdinalIgnoreCase))
                {
                    npc = logic.Select(v => (int)v).FirstOrDefault(id => _data.Row("NPCConfig", id) != null);
                    duration = 30000; // (inferred) bounded lifecycle for a named summon without an explicit lifetime tuple.
                }
                break;
        }
        if (npc == 0 || _data.Row("NPCConfig", npc) is not { } npcRow) return false;
        if (trap)
        {
            var desc = row.TryGetProperty("_kDescData", out var d) && d.ValueKind == JsonValueKind.Array ? d.EnumerateArray().ToArray() : [];
            duration = desc.Length > 0 && double.TryParse(desc[^1].ToString(), System.Globalization.CultureInfo.InvariantCulture, out double seconds) ? (int)(seconds * 1000) : 20000;
            radius = 3; interval = 100;
        }
        var point = action.Request.TargetPos ?? action.Origin;
        var unit = new SkillObject
        {
            Uid = ++_skillObjectIds, SceneEntry = s.SceneEntry, InstanceId = s.InstanceId, RuntimeMap = s.RuntimeMap,
            OwnerSession = s, OwnerId = s.Role!.Id,
            NpcId = npc, EntityType = (int)GameData.Int(npcRow, "_iNPCType"), Cast = action,
            X = point.X, Y = point.Y, Z = point.Z, Face = action.Request.Face, ExpiresMs = Now + Math.Max(1, duration),
            IntervalMs = Math.Max(50, interval), NextTickMs = Now, Radius = radius, Trap = trap,
            ProtectionDistanceType = protection, Charges = charges, WavesLeft = waves, TouchesLeft = touches,
        };
        if (atOnce > 0)
            foreach (var old in s.Combat.SkillObjects.Where(o => !o.Removing && Script(o.Cast.Row) == script).OrderBy(o => o.Uid).SkipLast(atOnce - 1).ToArray())
                await RemoveSkillObjectAsync(old);
        foreach (int skill in Numbers(npcRow, "_kSkills").Select(v => (int)v)) unit.Skills.Add(skill);
        s.Combat.SkillObjects.Add(unit);
        await _world.AddUnitAsync(unit);
        if (!CurrentCastMap(s, action)) { await RemoveSkillObjectAsync(unit); return true; }
        foreach (var tuple in Tuples(row, "_kBuff1"))
            if (RollBuff(tuple, out int buffId, out int buffDuration))
                await ApplySkillBuffAsync(_character.Stats(s), s, buffId, buffDuration, s.Role.Id);
        return true;
    }

    internal async Task TickSkillObjectAsync(SkillObject unit)
    {
        if (unit.Busy || unit.Removing) return;
        unit.Busy = true;
        try
        {
            var owner = unit.OwnerSession;
            if (Now >= unit.ExpiresMs || owner.Role?.Id != unit.OwnerId || owner.SceneLoading || owner.Dead
                || owner.WorldScene != unit.WorldScene || owner.SceneGeneration != unit.Cast.SceneGeneration
                || !ReferenceEquals(owner.Attachment, unit.Cast.Attachment) || unit.Cast.Attachment?.Cancelled == true
                || Bots.BotBrain.Sleeps(owner)) // a sleeping solo-world bot's field or trap ends with its map's sleep
            {
                await RemoveSkillObjectAsync(unit);
                return;
            }
            if (Now < unit.NextTickMs) return;
            unit.NextTickMs = Now + unit.IntervalMs;
            if (unit.ProtectionDistanceType != 0 || unit.WavesLeft == 0) return;
            if (unit.Trap && !_world.Map(unit.WorldScene).Near(unit.X, unit.Z, 1.5f).OfType<MonsterUnit>().Any(m => !m.Dead && Distance(m.Pos, unit.Pos) <= 1.5f)) return;
            if (unit.WavesLeft > 0) unit.WavesLeft--;
            await ApplyEffectsAsync(owner, unit.Cast, unit.Pos, unit);
            if (unit.Trap || unit.TouchesLeft == 0) await RemoveSkillObjectAsync(unit);
        }
        finally { unit.Busy = false; }
    }

    private async Task RemoveSkillObjectAsync(SkillObject unit)
    {
        if (unit.Removing) return;
        unit.Removing = true;
        unit.OwnerSession.Combat.SkillObjects.Remove(unit);
        await _world.RemoveUnitAsync(unit);
    }

    /// <summary>Scene/role/disconnect teardown invalidates callbacks before despawning owned skill entities.</summary>
    public async Task ClearSkillsAsync(GameSession s)
    {
        ClearEventAttack(s);
        s.WorldState.ResurrectionCastId = 0;
        s.Attack = null;
        if (s.SkillCast is { } cast) cast.Cancelled = true;
        s.SkillCast = null;
        await _buffs.EndCastHoldAsync(s);
        foreach (var unit in s.Combat.SkillObjects.ToArray()) await RemoveSkillObjectAsync(unit);
    }

    /// <summary>Safety Wall: "protecting up to ${3} allies within the area from incoming melee Physical" hits, logic[0] allies; Pneuma likewise, ranged
    /// Physical, "a single ally". Which of those inside is (inferred): the nearest to its centre.</summary>
    internal async Task<bool> GroundProtectsAsync(GameSession target, JsonElement? skill)
    {
        int distanceType = skill is { } row ? (int)GameData.Int(row, "_iDistanceType") : 1;
        if (skill is { } incoming && new SkillConfig(incoming).DmgType == 2) return false;
        var field = _world.Map(target.WorldScene).Units.OfType<SkillObject>().FirstOrDefault(u => !u.Removing && u.ExpiresMs > Now
            && u.ProtectionDistanceType == distanceType && u.Charges > 0 && Distance(u.Pos, target.Position) <= u.Radius
            && _world.PlayersIn(target.WorldScene).Where(p => !p.Dead && Distance(u.Pos, p.Position) <= u.Radius).OrderBy(p => Distance(u.Pos, p.Position))
                .Take((int)Math.Max(1, new SkillConfig(u.Cast.Row).LogicData.FirstOrDefault(1))).Contains(target));
        if (field == null) return false;
        if (--field.Charges == 0) await RemoveSkillObjectAsync(field);
        return true;
    }

    /// <summary>The event players a cast can hit: a guardian's own area selection, its text area's (as for monsters), its area's, or
    /// its locked target.</summary>
    private GameSession[] EffectPlayerTargets(GameSession s, ActiveSkillCast action, Vec3 center)
    {
        bool area = GameData.Int(action.Row, "_iRangeType") == SkillRelease.Area;
        if (area && PetCombatService.IsGuardianEffect(action.Row)) return PetCombat.GuardianPlayerTargets(s, action, center);
        if (PlayersByText(s, action, center) is { } byText) return byText;
        if (area && !LocksItsTarget(action.Row)) return EventAreaTargets(s, action.Row);
        return EventTarget(s, action.Request.TargetId) is { } eventTarget && PlayerDistance(s, eventTarget) <= Range(action.Row) + 1.5f
            ? [eventTarget] : [];
    }

    /// <summary>One monster's damage from a player's cast: the hit, the guardian factors, the shared adjusters and a
    /// guardian's resistance changes. A guardian's fixed hit takes only its direct-damage factor.</summary>
    private (long Amount, DamageHitResult Result) MonsterHitDamage(GameSession s, CombatService.Fighter attacker, MonsterUnit target,
        JsonElement row, string script)
    {
        // Heal's enemy values are its second pair; AcolyteBD11 is its mode row under Holy Healing Light, with the same pairs and text.
        var (amount, result) = Damage(attacker, MonsterFighter(target), row, script is "Heal" or "AcolyteBD11" ? 1 : Math.Max(SonicBlowBranch(s, target, row), DamageBranch(s, target, row)),
            GuardianPetRules.CriticalChance(row) + SkillParameterRules.CritChance(s, _data, row) + (_combat.ResonanceCritChance?.Invoke(s, row) ?? 0),
            GuardianPetRules.CriticalAtHp(row, target.Hp, target.Template.MaxHp));
        if (row.TryGetProperty("_ro3GuardianFixedHit", out var fixedValue))
            return (GuardianPetRules.DirectDamage(row, fixedValue.GetInt64()), DamageHitResult.Normal);
        amount = GuardianPetRules.DirectDamage(row, amount);
        if (amount > 0)
        {
            foreach (var modifier in DamageAdjusters.Handlers) amount = Math.Max(0, modifier(s, target, row, result, amount));
            foreach (var extra in ExtraHitDamage.Handlers) amount += Math.Max(0, extra(s, target, row, amount));
        }
        // The target's debuffs (damage taken, element resistances) are in its fighter's attributes, which Damage read.
        return (amount, result);
    }

    /// <summary>Targets already slowed before this cast. Only Kuang Feng Xi Juan's second slow depends on that, so no
    /// other cast pays for the scan.</summary>
    private HashSet<long> GuardianPreviouslySlowed(JsonElement row, List<MonsterUnit> monsters, GameSession[] players)
    {
        if (GuardianPetRules.Script(row) != PetCombatService.KuangFengXiJuan) return [];
        var slowed = monsters.Where(m => m.SlowMovementExpireMs > Now
            || _buffs.UnitCombatAttributes(m).Any(c => c.Id == AttributeId.PerSpeed && c.Value < 0))
            .Select(m => m.Uid).ToHashSet();
        foreach (var player in players.Where(p => p.Buffs.Any(b => b.ExpireMs > Now
            && b.Changes.Any(c => c.Attr == AttributeId.PerSpeed && c.Value < 0)))) slowed.Add(player.Role!.Id);
        return slowed;
    }

    /// <summary>A guardian effect's hostile buffs on the players it hit.</summary>
    private async Task GuardianPlayerDebuffsAsync(GameSession s, JsonElement row, IEnumerable<GameSession> players,
        HashSet<long> alreadySlowed, long sourceRoleId, Func<bool> canApply)
    {
        foreach (var player in players.ToArray())
            foreach (var tuple in HostileBuffs(row))
                if (canApply() && CanPlayerHit(s, player)
                    && PetCombatService.GuardianAllowsHostileBuff(row, tuple, alreadySlowed.Contains(player.Role!.Id))
                    && RollHostileBuff(GuardianPetRules.PlayerBuffTuple(row, tuple), s, null, player, null, out int id, out int duration))
                    await _buffs.AddGuardianAsync(player, id, duration, sourceRoleId,
                        attributeMultiplier: GuardianPetRules.BuffMultiplier(row));
    }
}
