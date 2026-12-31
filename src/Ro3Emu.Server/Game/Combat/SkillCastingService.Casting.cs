using System.Runtime.CompilerServices;
using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;
using Ro3Emu.Server.Game.Ownership;

namespace Ro3Emu.Server.Game;

/// <summary>A single accepted cast, bound to its role, scene and generation (LC_Scene_Sync._skillEndNotify).</summary>
public sealed class ActiveSkillCast
{
    public required long Id { get; init; }
    public required long OwnerId { get; init; }
    public required long WorldScene { get; init; }
    /// <summary>Targets a staged cast has given a status so far, shared by its hits: Tetra Vortex's guarantee.</summary>
    public HashSet<long>? StatusLanded { get; set; }
    public long SceneGeneration { get; init; }
    public Ro3Emu.Server.Game.Ownership.AttachmentLease? Attachment { get; init; }
    public required CastSkillReq Request { get; init; }
    public required JsonElement Row { get; init; }
    public required Vec3 Origin { get; set; }
    /// <summary>Accepted while the caster still walked (WalkSlack): its stop right after is where it cast from.</summary>
    public bool StartedWalking { get; set; }
    /// <summary>The caster's last walk message when the cast was accepted: the walk its stop can have covered starts there.</summary>
    public DateTime WalkFromUtc { get; init; }
    public required long StartMs { get; init; }
    public required int ChantMs { get; init; }
    public required int ActionMs { get; init; }
    public bool Cancelled { get; set; }
    public bool Resolved { get; set; }
    /// <summary>The skills of the requests refused while this cast ran: the client waits on each until its reply.</summary>
    internal HashSet<int> RefusedRequests { get; } = [];
    public SkillObject? Operator { get; init; }
    /// <summary>The unit the cast's timeline showed on (a driven Madogear, CombatService.CastShownOn): its end goes there too,
    /// even if the caster got off or on meanwhile.</summary>
    internal MonsterUnit? ShownOn { get; set; }
    /// <summary>Extra effects remain bound to their equipped source after asynchronous publication.</summary>
    internal Func<bool>? SourceEligible { get; init; }
    internal Dictionary<long, long>? GuardianDamage { get; init; }
    internal SemaphoreSlim? GuardianGate { get; init; }
    internal HashSet<int>? GuardianOnce { get; init; }
    /// <summary>The players this cast struck, for what follows it (CardEffects).</summary>
    internal GameSession[] PlayersStruck { get; set; } = [];
    public long SourceId => Operator?.Uid ?? OwnerId;
}

file static class SkillTiming
{
    internal static long SwingDuration(GameData data, StatSheet stats, JsonElement row) =>
        (long)ActionMs(stats, row) + CombatService.ChantMilliseconds(data, row, stats);

    internal static int ActionMs(StatSheet stats, JsonElement row)
    {
        double aspd = Math.Clamp(stats[AttributeId.BaseAspd] / 100.0, 0.1, 5);
        double influence = GameData.Int(row, "_iActionTimeInfluence") / 100.0;
        return (int)Math.Round(Math.Max(1, GameData.Int(row, "_iActionTime")) / Math.Max(0.1, 1 + (aspd - 1) * influence));
    }
}

public sealed partial class SkillCastingService
{
    public const uint SkillMove = 31112, TrapDamage = 31128;

    /// <summary>
    /// 31102: row identity, ownership, selector, mode, all costs and cooldowns are checked before the cast commits.
    /// Target/position come from CastSkillReq; m_kSelectInfo uses relation masks, never _iDmgType as a selector.
    /// Evidence: LC_Skill_Function.SendSkill, SkillConfig.GetCost*, MG_Skill.proto.
    /// </summary>
    public Task CastAsync(GameSession s, CastSkillReq request) => CastAsync(s, request, lineup: false);

    /// <param name="lineup">One skill of the Skill Bar's Lineup, cast by the server for the player: a skill that cannot
    /// be cast now is skipped without a refusal, and the client gets no cast reply it did not ask for.</param>
    private async Task CastAsync(GameSession s, CastSkillReq request, bool lineup)
    {
        LegacyOwnerScope? admission = null;
        OwnerNotices? notices = null;
        // One instant for both: whether the running cast's shown hit lands and whether it yields. Read apart, a press at
        // the edge of the slack found the hit still ahead, then the cast yielding a millisecond later, and lost the hit.
        long arrivedMs = Now;
        var trace = lineup ? null : Diagnostics.SkillReplyTrace.Current;
        await LandShownHitBeforeAdmissionAsync(s, arrivedMs);
        trace?.Mark(Diagnostics.SkillStep.PriorHit);
        if (s.Owners is { } owners && s.Role is { } role)
            admission = await owners.EnterWithGateAsync("combat/cast", s.SkillCastGate, [ReservationKey.Role(role.Id)]);
        else await s.SkillCastGate.WaitAsync();
        try
        {
            trace?.Mark(Diagnostics.SkillStep.CastGate);
            await LandShownHitAsync(s, arrivedMs); // under a wider admission (GM !skill under Realm) it lands here
            trace?.Mark(Diagnostics.SkillStep.ShownHit);
            using var state = await CharacterService.LockAsync(s, flush: false); // runtime combat state; an item cost writes the field journal first (exchange)
            trace?.Mark(Diagnostics.SkillStep.StateLock);
            // Complete the runtime admission before any socket send can suspend. Frozen packets
            // retain the original order; an obsolete attachment cannot start a committed cast.
            if (s.Owners?.Current is { Notices: null } context) notices = new OwnerNotices(context);
            if (IsGuardianRequest(request)) await PetCombat.CastGuardianAsync(s, request.Clone());
            else await CastCoreAsync(s, request, arrivedMs, lineup);
        }
        finally { notices?.Dispose(); s.SkillCastGate.Release(); admission?.Dispose(); }
        trace?.Mark(Diagnostics.SkillStep.Cast);
        if (notices != null) await notices.FlushAsync();
    }

    /// <summary>A pet wrapper or its child effect: the guardian path validates and runs it (31102).</summary>
    private bool IsGuardianRequest(CastSkillReq request) => _data.Row("SkillConfig", request.SkillId) is { } row
        && GameData.Int(row, "_iSystemType") is GuardianPetRules.WrapperType or GuardianPetRules.EffectType;

    private async Task CastCoreAsync(GameSession s, CastSkillReq request, long arrivedMs, bool lineup = false)
    {
        _character.ReuseStatsInThisWork(s);
        var req = request.Clone();
        var row = EffectiveSkillRow(s, req.SkillId);
        var owned = req.OpUnitId == 0 || req.OpUnitId == s.Role?.Id ? null
            : s.Combat.SkillObjects.FirstOrDefault(u => u.Uid == req.OpUnitId && u.WorldScene == s.WorldScene && u.ExpiresMs > Now);
        int error = s.Role == null || s.Progress == null || s.Dead || s.SceneLoading || Bots.BotBrain.Sleeps(s) ? ErrorCodes.SkillBadState
            : row == null ? ErrorCodes.SkillUnknown
            : req.OpUnitId != 0 && req.OpUnitId != s.Role.Id && owned == null ? ErrorCodes.SkillRequirements
            : !float.IsFinite(req.Face) || req.TargetPos is { } pos && !Finite(pos) ? ErrorCodes.Parameter : 0;
        (ICombatRule Rule, int Result)? own = null;
        if (error == 0)
        {
            req.SkillId = (int)GameData.Int(row!.Value, "_iID");
            own = owned == null ? TryAdmitOwnSkill(s, req.SkillId) : null;
            if (own is { Result: var ownError } && ownError != 0) error = ownError;
            else if (own == null && (owned != null ? !owned.Skills.Contains(req.SkillId)
                : !Learned(s, row!.Value) && s.GmCastSkill != request.SkillId && !GrantedSkill.Handlers.Any(granted => granted(s, req.SkillId))))
                error = ErrorCodes.SkillNotLearned;
            else if (!SkillModeAllowed(s, row!.Value)) error = ErrorCodes.SkillRequirements;
            else if (own == null && owned == null && s.GmCastSkill != request.SkillId && !SkillConditionMet(s, row.Value)) error = ErrorCodes.SkillRequirements;
            else if (GameData.Int(row!.Value, "_iBasicType") != 1) error = ErrorCodes.SkillPassive;
            else if (_buffs.HasForbidden(s, new SkillConfig(row.Value).IsNormalAttack(_data)
                ? ForbiddenState.NormalAttack : ForbiddenState.CastSkill)) error = ErrorCodes.SkillBadState;
            else if (req.SkillId == (Data.Config.PublicParams.Of(_data).WorldTreeSkillId ?? 0) && _buffs.HasForbidden(s, ForbiddenState.UseItem)) error = ErrorCodes.ItemUseForbidden;
            else if (req.SkillId == (Data.Config.PublicParams.Of(_data).WorldTreeSkillId ?? 0)
            && !ItemAllowedInMap(s, (int)(Data.Config.PublicParams.Of(_data).WorldTreeItemId ?? 0)))
                error = ErrorCodes.ItemUseAreaForbidden;
            else if (req.IsExtraSkill && owned == null && GameData.Int(row.Value, "_iExtraType") == 0) error = ErrorCodes.SkillRequirements;
        }
        var origin = owned?.Pos ?? s.Position;
        bool counter = false;
        if (error == 0)
        {
            int group = (int)GameData.Int(row!.Value, "_iSkillID"), mode = (int)GameData.Int(row.Value, "_iMode");
            counter = own == null && _combat.CountersBlock(s, row.Value);
            if (own == null && CastReadyAt(s, row.Value) > Now && !counter) error = ErrorCodes.SkillCooldown;
            else if (own == null && Now < s.SwingLockUntilMs - SwingJitterMs && new SkillConfig(row.Value).IsNormalAttack(_data)) error = ErrorCodes.SkillBusy;
            else if (s.SkillCast is { Cancelled: false } active && Now < active.StartMs + active.ChantMs + active.ActionMs
                && !CastYields(active, row.Value, req, arrivedMs) && !counter) error = ErrorCodes.SkillBusy;
            else error = ValidateTarget(s, row.Value, req, origin, owned == null ? WalkSlack(s) : 0,
                _data.Row("SkillConfig", request.SkillId) is { } askedRow ? Range(askedRow) : 0);
        }
        // GmUnlimit's "no consumption" (inferred): no HP, SP, item, buff pile or energy cost.
        bool unlimited = (s.GmCombat & GmCombatSwitches.Unlimited) != 0;
        // A refused cast pays nothing, so its costs are never resolved: they read the character's stats, and on auto
        // battle most requests are refused (cooldown, busy). S9 at 50 players: a third of the loop's work.
        if (error != 0)
        {
            if (!lineup) await RefuseCastAsync(s, req, error, 0);
            return;
        }
        StatSheet? costStats = null;
        var costs = unlimited ? new CastCosts() : ResolveCosts(s, row!.Value, out costStats);
        (error, long errorParam) = ValidateCosts(s, costs, costStats);
        if (error == 0 && !unlimited && !_buffs.CanSpendEnergy(s, row!.Value)) error = ErrorCodes.SkillEnergyShort;
        if (error != 0)
        {
            if (!lineup) await RefuseCastAsync(s, req, error, errorParam);
            return;
        }
        // A tapped Shield Block counter ends the block as it starts: no counter of its own when the block runs out.
        if (counter) await _combat.EndBlockAsync(s);

        long id = NextSessionId();
        var lease = s.Attachment;
        long scene = s.SceneGeneration, worldScene = s.WorldScene;
        // The progression receipt is the paid action's admission. Repeating a protocol request
        // is a new intent and pays again; a lost writer ACK resolves this exact source.
        if (!await AdmitCastCostAsync(s, row!.Value, req, costs, id))
        {
            if (!lineup) await RefuseCastAsync(s, req, ErrorCodes.SkillCostShort, costs.Items[0].Entry);
            return;
        }
        if (lease?.Cancelled == true || !ReferenceEquals(s.Attachment, lease) ||
            s.SceneGeneration != scene || s.WorldScene != worldScene || s.SceneLoading) return;
        int turn = owned == null ? SwingLeft(s.SkillCast, row!.Value) : 0;
        // A refused journal write refuses the cast here, before anything is cancelled or paid.
        if (owned == null && BeforeCastWrites?.Invoke(s, req.SkillId) == true) await FieldGainsService.FlushNowAsync(s);
        await CancelCastAsync(s, SkillInterruptedInfo.Types.SkillInterruptType.Skill);
        EventAttacks.Remove(s);
        await PayCostsAsync(s, costs);
        if (!unlimited) await _buffs.SpendEnergyAsync(s, row!.Value);
        int lead = turn;
        if (owned == null) foreach (var before in BeforeCast.Handlers) lead += await before(s, req.SkillId);
        if (!lineup) await s.SendGameAsync(UseSkill, new CastSkillRsp { SessionId = id, IsAutoCast = req.IsAutoCast });
        var target = FindMonster(s.WorldScene, req.TargetId);
        var playerTarget = EventTarget(s, req.TargetId);
        // _iIfAutoAtk 2 (enum_AutoNormalAttackType.AutoNormalAttack) follows the cast with the current normal attack
        // (LC_AutoAttackAppendState: GetNormalSkill). Repeating the cast skill itself bypassed its cooldown: Blade
        // Smash and Sonic Slash fired every swing.
        int loopSkill = new SkillConfig(row!.Value).IsNormalAttack(_data) ? req.SkillId : _skills.CurrentAttack(s);
        if (GameData.Int(row!.Value, "_iIfAutoAtk") == 2 && owned == null && target != null && CanHitMonster(s, target))
        {
            s.Attack = new AttackLoop
            {
                Target = target, SkillId = loopSkill,
                NextSwingMs = Now + lead + SkillTiming.SwingDuration(_data, _character.Stats(s), row.Value),
                StartX = s.Position.X, StartZ = s.Position.Z, StartedWalking = s.WorldState.Walking, StartMs = Now,
                ArrivalSpeed = s.Speed / 100f, WalkFromUtc = s.WorldState.LastWalkUtc
            };
        }
        // _iIfAutoAtk 1 (NotInterrupt, LC_Skill_RunTimeContext): the running attack goes on after this cast.
        else if (new SkillConfig(row.Value).IfAutoAtk != 1) s.Attack = null;
        if (GameData.Int(row.Value, "_iIfAutoAtk") == 2 && owned == null && playerTarget != null)
            EventAttacks[s] = new CombatService.EventAttack(playerTarget, loopSkill,
                Now + lead + SkillTiming.SwingDuration(_data, _character.Stats(s), row.Value) + 1,
                s.Position.X, s.Position.Z);
        if (own is { Rule: var ownRule }) await ownRule.CastOwnSkillAsync(s, req.SkillId);
        else await StartCooldownAsync(s, row.Value, SkillConfig.Get(_data, request.SkillId) is { } asked ? (int)asked.Mode : null);
        // A follow-up's cast spends the status that offered it (SkillService.FollowUps).
        if (own == null && owned == null && _skills.FollowUpStatus(s, new SkillConfig(row.Value)) is { } offered) await _buffs.RemoveAsync(s, offered);
        await StartCastAsync(s, WargHuntRow(s, row.Value, req), req, id, owned, lead);
        if (owned == null && !lineup && new SkillConfig(row.Value).SystemType == SkillService.QueueSystemType)
            StartLineup(s, s.SkillCast);
    }

    private const string WargHuntScript = "WolvesShadow";
    private const int WargHuntDashDesc = 4;

    /// <summary>
    /// Warg Hunt (_kScriptLogic WolvesShadow) is an entry row: its show only plays an animation. The wolves are in the shows
    /// of its _kLogicData rows [near, far], Warg Hunt (Melee) and (Ranged): fx_skill_wughunt_01 and _02 on the target (three
    /// of them at mode 0), the far row's dash effect and their own _kShowDmg. "If you are more than ${5}m from the target,
    /// you also dash in front of it" chooses between them. The entry row has been checked and paid and runs the cooldown
    /// the bar shows; the cast itself runs as the chosen row. The client only plays the row a 31100 names and no client code
    /// reads this _kLogicData, so sending the chosen row in place of the entry row's timeline is (inferred).
    /// Buffs select those groups' own modes (Warg King's 1332601: mode 1 of 13323, 13329 and 13330), so the row is looked up
    /// from its mode 0.
    /// </summary>
    private JsonElement WargHuntRow(GameSession s, JsonElement row, CastSkillReq req)
    {
        var hunt = new SkillConfig(row);
        if (hunt.ScriptLogic != WargHuntScript || hunt.LogicData is not [var near, var far] || req.TargetPos is not { } target
            || hunt.DescData.Length <= WargHuntDashDesc
            || !float.TryParse(hunt.DescData[WargHuntDashDesc], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float dash)
            || SkillConfig.Get(_data, Distance(s.Position, target) >= dash ? far : near) is not { } chosen) return row;
        var effective = EffectiveSkillRow(s, _skills.RealId((int)chosen.SkillId, (int)chosen.Level)) ?? chosen.Row;
        req.SkillId = (int)new SkillConfig(effective).Id;
        return effective;
    }

    /// <summary>
    /// The Skill Bar (SkillConfig._iSystemType 6, _kScriptLogic jinengduilie*): "Activating the Skill Bar casts each skill
    /// in the Skill Bar that currently meets its activation requirements once" (client text). The client only lists,
    /// checks and shows the Lineup: its button sends a plain 31102 for the Skill Bar row (UI_Sys_Main_JoyStickSkillQueueItem
    /// WidgetCtrl, usable while any member is off cooldown) and on its success lights the members' dots in slot order,
    /// skipping those on cooldown (_startShowSkillQueueFX); it never sends the members. The casting is this script (inferred
    /// timing): each member is cast on the player in slot order, one after the previous one's action (a new cast ends the
    /// running one, and an ended cast never lands), and one that cannot be cast now (cooldown, SP, state) is skipped.
    /// </summary>
    private void StartLineup(GameSession s, ActiveSkillCast? bar)
    {
        if (bar == null || s.Combat.SkillPlans is not { } plans || s.Progress == null) return;
        var members = plans.SkillAssignPlans[plans.CurrentPlanIndex].SkillQueue.OrderBy(kv => kv.Key)
            .Select(kv => kv.Value).Where(m => m.SkillId > 0).Select(m => (m.SkillId, m.SkillLevel)).ToList();
        if (members.Count == 0) return;
        var run = new object();
        s.LineupRun = run; // a second press replaces a Lineup still running (inferred)
        var step = new LineupStep(s, run, members, s.SceneGeneration, s.WorldScene);
        ScheduleRuntime(step.WorldScene, TimeSpan.FromMilliseconds(Math.Max(0, bar.StartMs - Now) + bar.ChantMs + bar.ActionMs + 1),
            () => LineupStepAsync(step, 0, waited: false));
    }

    private sealed record LineupStep(GameSession Session, object Run, List<(int Group, int Level)> Members, long Generation, long WorldScene);

    private async Task LineupStepAsync(LineupStep step, int index, bool waited)
    {
        var s = step.Session;
        for (; index < step.Members.Count; index++, waited = false)
        {
            if (!ReferenceEquals(s.LineupRun, step.Run) || s.Dead || s.SceneLoading || s.Role == null || s.Progress == null
                || s.SceneGeneration != step.Generation || s.WorldScene != step.WorldScene || Bots.BotBrain.Sleeps(s))
                return;
            // Another cast still in its action (the player's own, pressed meanwhile) would refuse the member as busy:
            // the member waits for it once, then is skipped if a cast is still running (inferred).
            if (!waited && s.SkillCast is { Cancelled: false } running && Now < running.StartMs + running.ChantMs + running.ActionMs)
            {
                int resume = index;
                ScheduleRuntime(step.WorldScene, TimeSpan.FromMilliseconds(running.StartMs + running.ChantMs + running.ActionMs + 1 - Now),
                    () => LineupStepAsync(step, resume, waited: true));
                return;
            }
            var (group, level) = step.Members[index];
            int learned = _skills.Level(s.Progress, group);
            int id = learned > 0 ? _skills.RealId(group, Math.Min(level, learned)) : 0;
            if (id <= 0 || BuffStillHeld(s, id)) continue;
            await CastAsync(s, new CastSkillReq { SkillId = id, TargetId = s.Role.Id, TargetPos = s.Position.Clone(), Face = s.Face }, lineup: true);
            if (s.SkillCast is not { Cancelled: false } cast || cast.Request.SkillId != id) continue; // skipped
            int next = index + 1;
            if (next < step.Members.Count)
                ScheduleRuntime(step.WorldScene, TimeSpan.FromMilliseconds(Math.Max(0, cast.StartMs - Now) + cast.ChantMs + cast.ActionMs + 1),
                    () => LineupStepAsync(step, next, waited: false));
            else if (ReferenceEquals(s.LineupRun, step.Run)) s.LineupRun = null;
            return;
        }
        if (ReferenceEquals(s.LineupRun, step.Run)) s.LineupRun = null;
    }

    /// <summary>
    /// A Skill Bar member whose buff everyone it would reach still holds is skipped (#643), as its own auto-battle tree
    /// (SkillConfig _kAutoAttackAI, e.g. BattleChant: IsHasBuff 11505 UnExist, then CastSkill) casts only when the buff
    /// of its first _kBuff1 entry is missing on the caster or, for a party buff, a teammate in range. The trees check no
    /// margin (buffLeftTime 0); the effective row (talent variants) gives the buff. Skipping it on a manual press too is
    /// inferred.
    /// </summary>
    private bool BuffStillHeld(GameSession s, int id)
    {
        if (EffectiveSkillRow(s, id) is not { } row || new SkillConfig(row).Buff1 is not [[var first, ..], ..]) return false;
        long group = BuffConfig.Get(_data, first)?.BuffId ?? 0;
        return group > 0 && Effects.PartyRecipientsOfSelfCast(s, row).All(p => _buffs.HoldsBuffGroup(p, group));
    }

    /// <summary>Cast item cost and frozen intent share one owner receipt; HP/SP/buffs remain runtime resources.
    /// The admission uses the same scheduled cast and lethal pipeline as every ordinary skill.</summary>
    private async Task<bool> AdmitCastCostAsync(GameSession s, JsonElement row, CastSkillReq request, CastCosts costs, long id)
    {
        if (costs.Items.Count == 0) return true;
        var mutation = _character.ProgressionEconomy(s, "cd13c/cast-admit", costs.Items, [],
            new
            {
                SessionId = id, Skill = row.GetRawText(), Request = Convert.ToBase64String(Google.Protobuf.MessageExtensions.ToByteArray(request)),
                Plan = s.Combat.SkillPlans?.CurrentPlanIndex, Attachment = s.Attachment?.Generation,
                s.WorldScene, s.SceneGeneration, AttributeCosts = costs.Attrs, BuffCosts = costs.Buffs,
                EnergyCosts = costs.Energy, Outcome = "admitted"
            });
        return await _character.ExchangeLockedAsync(s, new ExchangeRequest
        {
            Cost = costs.Items,
            Popup = false,
            Persist = tx => tx.WithEconomy(mutation),
            AsyncCommit = true,
        }) != null;
    }

    internal Task RefuseCastAsync(GameSession s, CastSkillReq req, int error, long parameter) => RefuseCoreAsync(s, req, error, parameter);

    // Refusal must not interrupt a different accepted cast: the client does not compare 31103.sessionId.
    private async Task RefuseCoreAsync(GameSession s, CastSkillReq req, int error, long parameter)
    {
        var reply = new CastSkillRsp { Result = error, IsAutoCast = req.IsAutoCast };
        if (parameter != 0) reply.Params.Add(parameter);
        if (s.SkillCast is { Cancelled: false } running) running.RefusedRequests.Add(req.SkillId);
        await s.SendGameAsync(UseSkill, reply);
        if (s.SkillCast is not { Cancelled: false })
        {
            var end = new SkillEndNotify { SrcID = s.Role?.Id ?? 0, Type = SkillEndNotify.Types.SkillEndType.Interrupted, Result = error };
            if (parameter != 0) end.Params.Add(parameter);
            await s.SendGameAsync(SkillEnd, end);
        }
    }

    /// <summary>
    /// May this cast cut the running one short? The running skill decides, as in LC_Skill_RunTimeContext.SkillCanInterrupted;
    /// the client reads _bCancelCast only for its cancel button. A normal attack during a normal attack keeps its own pacing.
    /// </summary>
    private bool CastYields(ActiveSkillCast active, JsonElement row, CastSkillReq req, long nowMs)
    {
        var next = new SkillConfig(row);
        var running = new SkillConfig(active.Row);
        if (next.IsNormalAttack(_data) && running.IsNormalAttack(_data)) return next.CancelCast && !SwingInFlight(active, row, req);
        return CastYields(running.InterruptedType, running.Id == next.Id, nowMs - active.StartMs,
            SkillShow.InterruptOffset(_data.SkillTemplate(running.ScriptShow), active.ChantMs, active.ActionMs));
    }

    /// <summary>
    /// _iInterruptedType 1 yields to any other skill at once but not to itself; 2 yields to anything from the show's interrupt
    /// time, which the client also takes from its own send: <see cref="SwingJitterMs"/> of slack (inferred). Others hold to the end.
    /// </summary>
    internal static bool CastYields(long interruptedType, bool sameSkill, long elapsedMs, int? interruptOffsetMs) => interruptedType switch
    {
        1 => !sameSkill,
        2 => interruptOffsetMs is { } offset && elapsedMs >= offset - SwingJitterMs,
        _ => false,
    };

    /// <summary>
    /// A normal attack may not restart the swing before it at the same target:
    /// otherwise a burst of clicks restarts the swing each time and hits at click speed (issue #121). The client paces swings
    /// at the same ASPD-scaled action time (the normal attack shows' m_fInterruptTime is their whole length) from its own
    /// send, so network jitter can bring a legitimate next swing a little early: <see cref="SwingJitterMs"/> of slack (inferred).
    /// </summary>
    private bool SwingInFlight(ActiveSkillCast active, JsonElement row, CastSkillReq req) =>
        req.TargetId != 0 && req.TargetId == active.Request.TargetId && SwingTurnLeft(active, row) > 0;

    /// <summary>
    /// Turning to another target during a swing is the client's own business (it plays the swing out), so the turn is taken,
    /// but the new swing starts when the one in flight would have ended: the milliseconds left, 0 when it is no such turn.
    /// Starting it at once let clicks alternating between two targets swing at click speed (inferred from the same pacing).
    /// </summary>
    private int SwingTurnLeft(ActiveSkillCast? active, JsonElement row) => Math.Max(0, SwingLeft(active, row) - SwingJitterMs);

    /// <summary>
    /// The milliseconds until the swing in flight ends, where a new normal attack starts. The slack only lets its request in:
    /// the key held down sends one every 200 ms, so starting it at once cut 150 ms off every swing (346 ms a swing became 200).
    /// </summary>
    private int SwingLeft(ActiveSkillCast? active, JsonElement row)
    {
        if (active is not { Cancelled: false } || !new SkillConfig(row).IsNormalAttack(_data) || !new SkillConfig(active.Row).IsNormalAttack(_data))
            return 0;
        long left = active.StartMs + active.ChantMs + active.ActionMs - Now;
        return left > 0 ? (int)Math.Min(left, int.MaxValue) : 0;
    }

    internal const int SwingJitterMs = 150;

    /// <summary>
    /// A skill that yields from its show's m_fInterruptTime (_iInterruptedType 2) and whose hit (m_kAtkPoints) comes before
    /// that time has shown its hit on the client by the time the client sends the next skill: a held key
    /// (enum_SkillReleaseType.HoldContinue, _iPcReleasingSkill, UI_Sys_Main_JoyStickSkillWidgetBaseCtrl.OnInputKey) sends
    /// one every 0.2 s. <see cref="SwingJitterMs"/> lets the next one in that much early, where the hit could still be ahead
    /// on the server: Turn Undead hits at 2.283 s of its show and yields from 2.367 s, so a held Turn Undead lost a third of
    /// its hits. Such a hit lands as the skill yields.
    /// </summary>
    private bool HitShownBeforeYield(ActiveSkillCast action, long nowMs)
    {
        var skill = new SkillConfig(action.Row);
        if (action.Cancelled || action.Resolved || skill.IsNormalAttack(_data) || nowMs < action.StartMs) return false;
        var template = _data.SkillTemplate(skill.ScriptShow);
        var points = SkillShow.AttackPoints(template);
        return HitPrecedesYield(skill.InterruptedType, ImpactOffset(template, points.FirstOrDefault(0.2), action.ChantMs, action.ActionMs),
            SkillShow.InterruptOffset(template, action.ChantMs, action.ActionMs), nowMs - action.StartMs);
    }

    /// <summary>
    /// The next skill cuts a cast whose hit the client has already shown (<see cref="HitShownBeforeYield"/>): that hit lands
    /// first. Called before the character lock is taken: a killing hit's reward takes that lock
    /// (RewardService.CommitKillAsync), and the lock is not reentrant, so landing it under the lock stalled the role (#433).
    /// </summary>
    /// <summary>
    /// <see cref="LandShownHitAsync"/> before the request takes its role admission, as a runtime operation like the hit's
    /// own scheduled landing: a killing hit's reward (RewardService.CommitKillAsync) reserves the killer's role together
    /// with every contributor's, and an admission already holding the killer's role cannot widen to theirs (it dropped the
    /// killer's connection). Under a wider durable admission the hit lands inside it instead. Landing outside the cast gate,
    /// it is the session's one pending landing: every next cast or interrupt of the session waits for it first, so none cancels
    /// the cast while its hit is being settled.
    /// </summary>
    private async Task LandShownHitBeforeAdmissionAsync(GameSession s, long nowMs, bool land = true)
    {
        // Inside a durable admission (GM !skill under Realm) nothing waits: the pending landing's reward may need that admission.
        if (s.Owners is null or { Current: { RuntimeOnly: false } }) return;
        // A finished landing whose own caller has not removed it yet is not waited for: WhenAny on it would not yield.
        while (_landingShownHit.TryGetValue(s, out var pending) && !pending.IsCompleted)
            await Task.WhenAny(pending); // its own caller sees a fault
        if (!land || s.SkillCast is not { } action || !HitShownBeforeYield(action, nowMs)) return;
        var landing = s.Owners.Current == null
            ? s.Owners.RunRuntimeAsync("combat/shown hit", () => LandShownHitAsync(s, nowMs))
            : LandShownHitAsync(s, nowMs);
        _landingShownHit[s] = landing;
        // The landing is the previous cast's work: like its scheduled landing, a failure is logged and this request goes on
        // (its own admission checks the attachment again) instead of failing the request and dropping the connection.
        try { await landing; }
        catch (Exception e) { LogShownHitFailed(_log, e, s.Role?.Id ?? 0); }
        finally { if (_landingShownHit.TryGetValue(s, out var current) && ReferenceEquals(current, landing)) _landingShownHit.Remove(s); }
    }

    private static readonly SessionSlot<Task> LandingShownHitSlot = new(clearOnRoleReset: false);

    private readonly SessionMap<Task> _landingShownHit = new(LandingShownHitSlot);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A shown hit landed before role {Role}'s next cast failed")]
    private static partial void LogShownHitFailed(ILogger logger, Exception exception, long role);

    private async Task LandShownHitAsync(GameSession s, long nowMs)
    {
        if (s.SkillCast is not { } action || !HitShownBeforeYield(action, nowMs)) return;
        action.Resolved = true;
        await ResolveCastAsync(s, action);
    }

    internal static bool HitPrecedesYield(long interruptedType, int impactMs, int? interruptMs, long elapsedMs) =>
        interruptedType == 2 && interruptMs is { } yield && impactMs <= yield && elapsedMs >= yield - SwingJitterMs;

    internal bool Learned(GameSession s, JsonElement row)
    {
        if (GameData.Int(row, "_iID") == (Data.Config.PublicParams.Of(_data).WorldTreeSkillId ?? 0)) return true; // paid item skill, LC_ReviveHelper.
        // A Survivor Battle career owns the match skill set (TimedBattleService.Chicken), not the job tree.
        if (EvaluateMatchSkillRule(s, (int)GameData.Int(row, "_iID")) is { } granted) return granted;
        if (new SkillConfig(row) is var skill && skill.IsNormalAttack(_data)) return _skills.MayCastAttack(s, skill);
        return _skills.Level(s.Progress!, (int)GameData.Int(row, "_iSkillID")) >= GameData.Int(row, "_iLevel");
    }

    internal MonsterUnit? FindMonster(long sceneId, long uid) => _world.TryMap(sceneId)?.WithUid(uid).OfType<MonsterUnit>().FirstOrDefault(m => !m.Dead);
    internal GameSession? FindPlayer(GameSession s, long uid, bool dead = false) => _world.PlayersIn(s.WorldScene).FirstOrDefault(p => p.Role?.Id == uid && p.Dead == dead);
    internal static bool Finite(Vec3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);
    internal static float Distance(Vec3 a, Vec3 b) => MonsterService.Distance(a.X, a.Z, b.X, b.Z);
    internal static float Range(JsonElement row) => Math.Max(0, GameData.Int(row, "_iDistanceMax") / 100f);
    internal static string Script(JsonElement row) => row.TryGetField("_kScriptLogic", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    // AcolyteBD4 is Resurrection's mode row under Revive [Buff Effect] (SkillConfig 1411211-1411214), with the same text.
    internal static bool IsResurrection(JsonElement row) => Script(row) is "Resurrection" or "AcolyteBD4";
    internal static double[] Numbers(JsonElement row, string key) => row.TryGetField(key, out var list) && list.ValueKind == JsonValueKind.Array
        ? [.. list.EnumerateArray().Select(v => GameData.Number(v) ?? 0)] : [];
    internal static IEnumerable<JsonElement> Tuples(JsonElement row, string key) => row.TryGetField(key, out var list) && list.ValueKind == JsonValueKind.Array
        ? list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Array) : [];

    internal bool Relation(JsonElement row, bool friendly, bool self = false, int race = 0, bool dead = false)
    {
        var template = _data.SkillTemplate(GameData.Int(row, "_iScriptShow"));
        if (template is not { } t || !t.TryGetField("m_kSelectInfo", out var selectors) || selectors.ValueKind != JsonValueKind.Array)
            return friendly == (GameData.Int(row, "_iDmgType") == 3); // (inferred) typed recovery fallback for rows without a visual selector.
        foreach (var select in selectors.EnumerateArray())
        {
            int relation = (int)GameData.Int(select, "m_kSelectType"), subtype = (int)GameData.Int(select, "m_kSelectSubType");
            if ((relation & (dead ? friendly ? 32 : 16 : friendly ? 2 : 1)) == 0 && (relation & (dead ? 64 : 4)) == 0) continue;
            if (subtype == 2 && !self || subtype == 16 && self) continue;
            long raceMask = GameData.Int(select, "m_kSelectRaceType");
            if (!friendly && raceMask > 0 && (race <= 0 || (raceMask & (1L << (race - 1))) == 0)) continue;
            return true;
        }
        return false;
    }

    // The client casts on reaching range while it still walks; its stop arrives just after the cast (in-game 11.10:
    // 13 ms later, refused 3024 "invalid skill distance" on most approaches). The cast carries no caster position, so
    // a walking caster's range allows the distance it can have covered since its last walk. The client sends a walk
    // only when its direction changes (in-game 22.10: straight legs of 0.86 s and 0.9 s), so the time is not capped
    // below the 5 s SceneService.AcceptWalkAsync allows.
    internal const double MaxWalkSlackSeconds = 5;
    private static double WalkedSeconds(DateTime since, DateTime now) => Math.Clamp((now - since).TotalSeconds, 0, MaxWalkSlackSeconds);
    private static float WalkSlack(GameSession s) => !s.WorldState.Walking ? 0 : (float)(s.Speed / 100.0 * WalkedSeconds(s.WorldState.LastWalkUtc, s.UtcNow));

    /// <summary>
    /// Where along the walk in progress the caster can be nearest to the target: the walk goes straight from the last walk's
    /// position in its direction (WalkReq.dir, or the facing), <paramref name="travelled"/> metres at most. The slack is no
    /// circle: a forged "walking" report does not reach behind or beside the caster. <see cref="LegJitter"/> metres of
    /// sideways tolerance (inferred) cover a direction the client rounds.
    /// </summary>
    private static Vec3 WalkPoint(GameSession s, Vec3 origin, Vec3 target, float travelled)
    {
        var best = origin;
        float bestDistance = Distance(origin, target);
        foreach (float degrees in new[] { s.WorldState.WalkDir, s.Face })
        {
            double angle = degrees * Math.PI / 180;
            float ux = (float)Math.Sin(angle), uz = (float)Math.Cos(angle);
            float along = Math.Clamp((target.X - origin.X) * ux + (target.Z - origin.Z) * uz, 0, travelled);
            var point = new Vec3 { X = origin.X + ux * along, Y = origin.Y, Z = origin.Z + uz * along };
            if (Distance(point, target) < bestDistance) (best, bestDistance) = (point, Distance(point, target));
        }
        return best;
    }

    internal const float LegJitter = 1f;

    /// <param name="askedRange">The range of the row the client asked for: it walks into that range, not into the
    /// range of a mode row a talent or a mount selects (Arrow Smash 18 m, its wolf row 5 m; issue #62).</param>
    internal int ValidateTarget(GameSession s, JsonElement row, CastSkillReq req, Vec3 origin, float slack = 0, float askedRange = 0)
    {
        int release = (int)GameData.Int(row, "_iRelease");
        if (AimsFromSeat?.Invoke(s, (int)new SkillConfig(row).Id) == true)
        {
            // The crosshair's ray (LC_TPSComponent._raycast) names its unit in targetsId; a shot past everything hits nothing.
            // The row's 3 m height range is not asked: the deck stands up to 20 m above the patrols it fires at.
            if (req.TargetId == 0 && req.TargetsId.Count > 0) req.TargetId = req.TargetsId[0];
            if (FindMonster(s.WorldScene, req.TargetId) is not { } aimed || !CanHitMonster(s, aimed)) req.TargetId = 0;
            req.TargetPos ??= origin.Clone();
            return 0;
        }
        var monster = FindMonster(s.WorldScene, req.TargetId);
        bool revive = IsResurrection(row);
        var player = req.TargetId == s.Role!.Id ? s : FindPlayer(s, req.TargetId, revive);
        var enemyPlayer = EventTarget(s, req.TargetId);
        Vec3 targetPosition;
        if (release == 1)
        {
            if (monster != null && CanHitMonster(s, monster) && Relation(row, false, race: monster.Template.Race)) targetPosition = monster.Pos;
            else if (!revive && enemyPlayer != null) targetPosition = enemyPlayer.Position;
            else if (player != null && player.Dead == revive && Relation(row, true, player == s, dead: revive)
                && (!revive || !_buffs.HasForbidden(player, ForbiddenState.Revive))) targetPosition = player.Position;
            else if (req.TargetId == 0 && Relation(row, true, true)) { req.TargetId = s.Role.Id; targetPosition = s.Position; }
            else return ErrorCodes.SkillTargetInvalid;
            req.TargetPos = targetPosition.Clone();
            if (revive)
            {
                if (player == s) return ErrorCodes.SkillTargetInvalid;
                if (req.SkillId == (Data.Config.PublicParams.Of(_data).WorldTreeSkillId ?? 0) ? ReviveItemSkill == null : ReviveOffer == null)
                    return ErrorCodes.SkillReviveNotAllowed;
                if (ReviveCheck?.Invoke(player!) is { } reviveError && reviveError != 0) return reviveError;
            }
        }
        else if (release is 7 or 8)
        {
            if (req.TargetPos == null) return ErrorCodes.SkillTargetInvalid;
            targetPosition = req.TargetPos;
        }
        else
        {
            // Released around the caster (0, 2-6): the client's point is only shown, but procs read it as the centre; one
            // beyond the skill's reach and area is not a point it could aim at (inferred), so the caster's is used.
            float aim = Math.Max(Math.Max(Range(row), askedRange), new SkillConfig(row).Range.FirstOrDefault(0) / 100f) + 1 + slack;
            if (req.TargetPos == null || Distance(origin, req.TargetPos) > aim) req.TargetPos = origin.Clone();
            // A single-target row released this way hits the id the client names (SelectEnemies), and only a lock checks
            // that id's distance. (inferred) One out of reach is not hit, and the cast stands: such a row can be pressed
            // with a far target still selected. A row without a reach in its data says nothing to compare.
            if (new SkillConfig(row).RangeType == SkillRelease.SingleTarget && aim > 1 + slack
                && (monster?.Pos ?? enemyPlayer?.Position) is { } named && Distance(origin, named) > aim + (monster?.Template.DamageRadius ?? 0)) req.TargetId = 0;
            return 0;
        }
        if (!_buffs.CanSeePosition(s, targetPosition)) return ErrorCodes.SkillTargetInvalid;
        float d = Distance(origin, targetPosition);
        float reach = slack > 0 ? Distance(WalkPoint(s, origin, targetPosition, slack), targetPosition) - LegJitter : d;
        // The client adds the target's m_fModelDamageRadius to the casting range: a melee hit on Eddga reaches 5.4 m from its centre, not 3.
        float body = monster?.Template.DamageRadius ?? 0;
        if (d < new SkillConfig(row).DistanceMin / 100f - slack || reach > Math.Max(Range(row), askedRange) + body + 0.5f)
            return ErrorCodes.SkillDistance;
        float height = GameData.Int(row, "_iHeightRange") / 100f;
        if (height > 0 && MathF.Abs(origin.Y - targetPosition.Y) > height) return ErrorCodes.SkillHeight;
        // The client's skill ray (RoSpace -> SceneSpaceDynamic.CheckInDirectPassFromTo with _iPassBlock as pass level) is
        // stopped only by an active air wall whose gridLevel exceeds that level: static cells never stop it, because
        // RoSpace builds the scene space without grid levels (RoSpace.LoadSpace -> SceneSpaceStatic.AddHeight, so
        // SceneSpaceStatic.IsBlocked compares level 0). Air walls are switched on by dungeon variable 133 CAirWallList,
        // which this server sets nowhere, so on an open map a tree or a wall corner between caster and target refuses
        // nothing (auto-combat kept re-casting at a target the client saw as free). A siege keeps its (inferred) walls
        // through SkillLineBlocked.
        if (new SkillConfig(row).PassBlock == 2
            && IsSkillLineBlocked(s, release == 1 ? monster : null, origin, targetPosition))
            return ErrorCodes.SkillBlocked;
        return 0;
    }

    /// <summary>The scene's item limit (<see cref="ItemMapLimit"/>), in a dungeon through its DungeonConfig row.</summary>
    private bool ItemAllowedInMap(GameSession s, int entry) =>
        _data.Row("ItemConfig", entry) is { } item && ItemMapLimit.Allows(_data, s.SceneEntry, item);

    private sealed class CastCosts
    {
        public Dictionary<int, long> Attrs { get; } = [];
        public List<(int Entry, long Count)> Items { get; } = [];
        public Dictionary<int, long> Buffs { get; } = [];
        public Dictionary<int, long> Energy { get; } = [];
        public bool Invalid { get; set; }
    }

    // Resolve and validate together before any await. Payment reads live HP/SP again after admission.
    private CastCosts ResolveCosts(GameSession s, JsonElement row, out StatSheet? stats)
    {
        var result = new CastCosts();
        stats = null;
        foreach (var tuple in Tuples(row, "_kCost"))
        {
            int length = tuple.GetArrayLength();
            long Value(int index) => (long)(GameData.Number(tuple[index]) ?? 0);
            long type = length > 0 ? Value(0) : 0;
            // (inferred) retained opaque type-4 markers follow the live client checker, which skips them.
            // Lua_GameDefine.enum_SkillCostType / LC_Skill_Function.CheckSkillCost only consume 1/2/3/6/7/8.
            if (length == 2 && type == 4) continue;
            if (length < 3) { result.Invalid = true; continue; }
            int key = (int)Value(1);
            long basis = Value(2), amount = length > 3 ? Value(3) : basis;
            switch (type)
            {
                case 1 when length >= 4 && key is 2000 or 2001:
                    stats ??= _character.Stats(s);
                    amount += stats[key == 2000 ? 101 : 102] * basis / 10000;
                    result.Attrs[key] = result.Attrs.GetValueOrDefault(key) + Math.Max(0, amount);
                    break;
                case 7 when length >= 4 && key is 2000 or 2001:
                    stats ??= _character.Stats(s);
                    // AttrConvert [7, resource, basis-property, ratio], LC_Skill_Function cost checker.
                    result.Attrs[key] = result.Attrs.GetValueOrDefault(key) + Math.Max(0, stats[(int)basis] * amount / 10000);
                    break;
                case 2: result.Items.Add((key, Math.Max(0, basis))); break;
                case 3: result.Buffs[key] = result.Buffs.GetValueOrDefault(key) + Math.Max(0, basis); break;
                case 8: result.Energy[key] = result.Energy.GetValueOrDefault(key) + Math.Max(0, amount); break;
                default: result.Invalid = true; break; // reject an unsupported cost rather than grant a free cast.
            }
        }
        if (stats != null && result.Attrs.TryGetValue(AttributeId.Sp, out long sp)) result.Attrs[AttributeId.Sp] = ModifiedSpCost(stats, sp);
        return result;
    }

    private (int Error, long Parameter) ValidateCosts(GameSession s, CastCosts costs, StatSheet? stats)
    {
        if (costs.Invalid) return (ErrorCodes.SkillRequirements, 0);
        foreach (var (attr, cost) in costs.Attrs)
            if (stats == null || cost > stats[attr] || attr == 2000 && cost >= stats[attr]) return (ErrorCodes.SkillCostShort, attr);
        foreach (var (group, count) in costs.Buffs)
            if (!_buffs.HasBuffPiles(s, group, (int)count))
                return (ErrorCodes.SkillBuffCostShort, group);
        return (0, 0);
    }

    private async Task PayCostsAsync(GameSession s, CastCosts costs)
    {
        if (costs.Attrs.Count > 0)
        {
            var stats = _character.Stats(s);
            await _character.SetHpSpAsync(s,
            stats[AttributeId.Hp] - costs.Attrs.GetValueOrDefault(AttributeId.Hp),
            stats[AttributeId.Sp] - costs.Attrs.GetValueOrDefault(AttributeId.Sp));
        }
        foreach (var (group, count) in costs.Buffs)
            await _buffs.ConsumeBuffPilesAsync(s, group, (int)count);
    }

    /// <summary>Ends a skill group's running cooldowns now, each under the mode it was shown (a talent's reset).</summary>
    internal static async Task ResetCooldownAsync(GameSession s, int group)
    {
        long now = s.NowMs;
        var notice = new SkillCdNotify { Uuid = s.Role!.Id };
        foreach (var (key, end) in s.Combat.SkillModeCds.Where(c => c.Key.Group == group && c.Value > now).ToArray())
        {
            s.Combat.SkillModeCds.Remove(key);
            notice.Infos.Add(new SkillCdInfo { SkillId = group, SkillMode = key.Mode, CdStartTimestampMs = now, CdEndTimestampMs = now });
        }
        if (s.Combat.SkillCds.Remove(group) && notice.Infos.Count == 0)
            notice.Infos.Add(new SkillCdInfo { SkillId = group, CdStartTimestampMs = now, CdEndTimestampMs = now });
        if (notice.Infos.Count > 0) await s.SendGameAsync(SkillCdUpdate, notice);
    }

    /// <summary>Takes this long off a skill group's running cooldowns (Crescent Wheel on Axe Tornado), each under the mode it was shown; past its end it ends.</summary>
    internal static async Task CutCooldownAsync(GameSession s, int group, long ms)
    {
        long now = s.NowMs;
        var notice = new SkillCdNotify { Uuid = s.Role!.Id };
        foreach (var (key, end) in s.Combat.SkillModeCds.Where(c => c.Key.Group == group && c.Value > now).ToArray())
        {
            long left = Math.Max(now, end - ms);
            if (left > now) s.Combat.SkillModeCds[key] = left; else s.Combat.SkillModeCds.Remove(key);
            notice.Infos.Add(new SkillCdInfo { SkillId = group, SkillMode = key.Mode, CdStartTimestampMs = now, CdEndTimestampMs = left });
        }
        if (s.Combat.SkillCds.TryGetValue(group, out long plain) && plain > now)
        {
            long left = Math.Max(now, plain - ms);
            if (left > now) s.Combat.SkillCds[group] = left; else s.Combat.SkillCds.Remove(group);
            if (notice.Infos.Count == 0) notice.Infos.Add(new SkillCdInfo { SkillId = group, CdStartTimestampMs = now, CdEndTimestampMs = left });
        }
        if (notice.Infos.Count > 0) await s.SendGameAsync(SkillCdUpdate, notice);
    }

    internal async Task StartCooldownAsync(GameSession s, JsonElement row, int? askedMode = null)
    {
        if (ShadowEchoWaits(s, row)) return;
        if ((s.GmCombat & GmCombatSwitches.NoCooldown) != 0) return; // GmNoCD / GmUnlimit 1: no skill cooldown starts
        int group = (int)GameData.Int(row, "_iSkillID"), mode = (int)GameData.Int(row, "_iMode");
        var stats = _character.Stats(s);
        long now = Now, cd = ReducedCooldown(GameData.Int(row, "_iCD"), stats[AttributeId.PerCd]);
        var notice = new SkillCdNotify { Uuid = s.Role!.Id };
        void Set(int g, int m, long duration, bool shared, int shownMode)
        {
            if (duration <= 0) return;
            // The client overwrites by key (LC_Scene_Sync): a shorter public cooldown must not replace the skill's own, so the longest is told.
            long end = Math.Max(now + duration, s.Combat.SkillModeCds.GetValueOrDefault((g, m)));
            s.Combat.SkillModeCds[(g, m)] = end;
            if (shared) s.Combat.SkillCds[g] = Math.Max(end, s.Combat.SkillCds.GetValueOrDefault(g));
            if (notice.Infos.FirstOrDefault(i => i.SkillId == g && i.SkillMode == shownMode) is { } told) told.CdEndTimestampMs = Math.Max(told.CdEndTimestampMs, end);
            else notice.Infos.Add(new SkillCdInfo { SkillId = g, SkillMode = shownMode, CdStartTimestampMs = now, CdEndTimestampMs = end });
        }
        // The client files a 31113 under group * 10000 + its mode (LC_Skill_Function.GetSkillCDInfoKey) and its bar reads
        // the key of the row it keeps, the row it asks to cast. A mode a talent or a mount selects (type 15: Joint Beat,
        // Spear Throw, Arrow Smash on the wolf) casts another row, and a cooldown sent under that row's mode never showed
        // (issue #62): it goes under the asked row's mode. Without one, a mode row's _iCdModeGroup (0: mode 0's) decides.
        int cdModeGroup = (int)new SkillConfig(row).CdModeGroup;
        int shown = askedMode ?? (cdModeGroup >= 0 ? cdModeGroup : mode);
        Set(group, mode, cd, cdModeGroup < 0, shown);
        // The modes of a group that name the same _iCdModeGroup share the time (Arrow Storm 1332005 mode 0 and 1332015
        // mode 1, both 1). Told under mode 0 only, the Ranger's auto battle asked for Arrow Storm again 4.5 s into its
        // 20 s and was refused ten times in a row, standing idle meanwhile: every sharing mode is told (inferred: which key its AI reads is not known).
        if (cdModeGroup >= 0 && cd > 0)
            foreach (int other in SharedCdModes(group, cdModeGroup))
                if (other != shown && notice.Infos.FirstOrDefault(i => i.SkillId == group && i.SkillMode == shown) is { } told)
                    notice.Infos.Add(new SkillCdInfo { SkillId = group, SkillMode = other, CdStartTimestampMs = told.CdStartTimestampMs, CdEndTimestampMs = told.CdEndTimestampMs });
        var shared = Numbers(row, "_iPubCD");
        var groups = Numbers(row, "_iPubCDGroup");
        // Parallel arrays, e.g. BackSlide [15104,15330,15329] / [1000,15000,0] (inferred server application).
        for (int i = 0; i < Math.Min(shared.Length, groups.Length); i++)
        {
            long ms = ReducedCooldown((long)shared[i], stats[AttributeId.PerPubCd]);
            if (ms <= 0) continue;
            foreach (int member in PubCdMembers((int)groups[i])) Set(member, 0, ms, true, 0);
        }
        if (notice.Infos.Count > 0) await s.SendGameAsync(SkillCdUpdate, notice);
    }

    private Dictionary<int, int[]>? _pubCdMembers;
    /// <summary>The catch-all groups of monster and pet rows: 0 (60 members), 1 (996), 2 (204) and 3 (35).</summary>
    private const int LastCatchAllPubCdGroup = 3;

    /// <summary>
    /// The skills a public cooldown group holds. A _iPubCDGroup entry is a group, not a skill: each skill marks the group
    /// it belongs to with _iASPDPubCD 10000 in the same place. Rolling Cutter (15303) lists [15000, 15303] / [0, 2000] /
    /// [10000, 0]: it belongs to 15000 and holds group 15303, which the Assassin's Normal Attack (15000) marks as its
    /// own, for 2 s; read as skill ids, 15303 gave Rolling Cutter a 2 s cooldown of its own. The Knight's Basic Attack
    /// holds 14002 (Cleaving Slash's group), not the skill 14002 Signum Crucis. A group no skill marks keeps the old
    /// reading: its number is a skill (or a SkillConfig row) id, as the mount skills' shared 31101 needs. (inferred: the
    /// client reads only _iPubCD's length, LC_AutoAttackHelper; the grouping is the data's symmetric pairs. _iASPDPubCD's
    /// name suggests the member's share scales with attack speed; that scaling is not applied.) The catch-all groups of
    /// monster and pet rows (<see cref="LastCatchAllPubCdGroup"/>) are left out: no player cast should fan out to them.
    /// </summary>
    internal IReadOnlyList<int> PubCdMembers(int group)
    {
        if (_pubCdMembers == null)
        {
            var members = new Dictionary<int, HashSet<int>>();
            foreach (var row in _data.Table("SkillConfig").Values)
            {
                var config = new SkillConfig(row);
                var (marks, listed) = (config.AspdPubCD, config.PubCDGroup);
                int skill = (int)config.SkillId;
                for (int i = 0; i < Math.Min(marks.Length, listed.Length); i++)
                    if (marks[i] > 0 && skill > 0)
                    {
                        if (!members.TryGetValue((int)listed[i], out var set)) members[(int)listed[i]] = set = [];
                        set.Add(skill);
                    }
            }
            _pubCdMembers = members.ToDictionary(m => m.Key, m => m.Value.Order().ToArray());
        }
        if (group <= LastCatchAllPubCdGroup) return [];
        if (_pubCdMembers.TryGetValue(group, out var held)) return held;
        int sibling = group;
        if (_data.Row("SkillConfig", sibling) is { } siblingRow) sibling = (int)GameData.Int(siblingRow, "_iSkillID");
        return sibling > 0 ? [sibling] : [];
    }

    private Dictionary<(int Group, int CdModeGroup), int[]>? _sharedCdModes;

    /// <summary>The modes (_iMode) of a skill group whose rows name this _iCdModeGroup.</summary>
    private int[] SharedCdModes(int group, int cdModeGroup)
    {
        _sharedCdModes ??= _data.Table("SkillConfig").Values.Select(r => new SkillConfig(r)).Where(r => r.CdModeGroup >= 0)
            .GroupBy(r => ((int)r.SkillId, (int)r.CdModeGroup))
            .ToDictionary(g => g.Key, g => g.Select(r => (int)r.Mode).Distinct().Order().ToArray());
        return _sharedCdModes.GetValueOrDefault((group, cdModeGroup), []);
    }

    /// <summary>AttributeConfig 205 "Skill Cooldown" and 206 "Global CD": the text says they reduce it, and 15998100 is a blessing with 205 +3000.
    /// The client takes the times from 31113. (inferred) A plain share; their _kRange lets a debuff lengthen it by up to 99%.</summary>
    internal static long ReducedCooldown(long ms, long percent) => (long)Math.Round(ms * Math.Max(0, 1 - percent / 10000.0));

    /// <summary>Legacy auto-attack entry point, using the same cancellation-safe cast owner as manual skills.</summary>
    /// <summary>
    /// May the automatic attack start its next swing? The client plays a swing for the skillMs it is told, and a cast ends just
    /// after its time, so waiting for that added a whole tick to every swing (500 ms became 550). A normal attack within a tick
    /// of its end has played out; anything else holds to its end.
    /// </summary>
    internal bool SwingPlayedOut(ActiveSkillCast? cast, long now) => cast is not { Cancelled: false }
        || new SkillConfig(cast.Row).IsNormalAttack(_data)
            && now + GameLoop.TickInterval.Milliseconds > cast.StartMs + cast.ChantMs + cast.ActionMs;

    /// <summary>From the planned time, not the tick that served it, so ticks do not add up: 333 ms swings land 350, 300 and 350
    /// apart and average 333. A swing held up for longer (a skill in between) does not catch up afterwards.</summary>
    internal static long NextSwing(long planned, long now, int skillMs) =>
        Math.Max(planned + skillMs, now + skillMs - GameLoop.TickInterval.Milliseconds);

    internal async Task SwingAsync(GameSession s, MonsterUnit? target, int skillId, long id)
    {
        if (s.Role == null || s.Progress == null) return;
        using var held = await CharacterService.LockAsync(s, flush: false); // a swing changes runtime state only
        // The loop ended while this swing waited for the lock (an interrupt, a sleeping bot's map): no swing after it.
        if (s.Attack == null || Bots.BotBrain.Sleeps(s)) return;
        _character.ReuseStatsInThisWork(s);
        if (target != null && !CanHitMonster(s, target)) return;
        if (EffectiveSkillRow(s, skillId) is not { } row || !Learned(s, row) || !SkillModeAllowed(s, row)
            || _buffs.HasForbidden(s, ForbiddenState.NormalAttack) || !SwingPlayedOut(s.SkillCast, Now)) return;
        var request = new CastSkillReq
        {
            SkillId = (int)GameData.Int(row, "_iID"), TargetId = target?.Uid ?? 0,
            TargetPos = target?.Pos ?? s.Position.Clone(), Face = s.Face
        };
        if (!await AdmitAutomaticCostAsync(s, row, request, id)) { s.Attack = null; return; }
        await StartCastAsync(s, row, request, id);
    }

    internal async Task<bool> AdmitAutomaticCostAsync(GameSession s, JsonElement row, CastSkillReq request, long id)
    {
        var costs = ResolveCosts(s, row, out var stats);
        // Sacrifice's normal attack rows (modes 1-10 of 10011, 10012, 11400) cost [1, 2000, 0, 30]: "Each Normal Attack
        // consumes 30 HP" holds for the loop's own swings too, not only for the ones the client sends.
        if (costs is { Items.Count: 0, Attrs.Count: 0, Buffs.Count: 0, Energy.Count: 0, Invalid: false }) return true;
        if (ValidateCosts(s, costs, stats).Error != 0 || !_buffs.CanSpendEnergy(s, row)) return false;
        var lease = s.Attachment;
        long scene = s.SceneGeneration, worldScene = s.WorldScene;
        bool Current() => lease?.Cancelled != true && ReferenceEquals(s.Attachment, lease) &&
            s.SceneGeneration == scene && s.WorldScene == worldScene && !s.SceneLoading && !s.Dead;
        if (!await AdmitCastCostAsync(s, row, request, costs, id) || !Current()) return false;
        await PayCostsAsync(s, costs);
        await _buffs.SpendEnergyAsync(s, row);
        return Current();
    }

    /// <param name="leadMs">How long the cast waits before it starts (<see cref="BeforeCast"/>): its timeline is sent and its
    /// impact lands that much later, and an interrupt in between cancels it like any cast.</param>
    internal async Task StartCastAsync(GameSession s, JsonElement row, CastSkillReq req, long id, SkillObject? actor = null, int leadMs = 0)
    {
        var origin = actor?.Pos ?? s.Position.Clone();
        var target = FindMonster(s.WorldScene, req.TargetId);
        float face = target != null ? MonsterService.Angle(origin.X, origin.Z, target.X, target.Z) : req.Face;
        long start = Now + leadMs;
        var stats = _character.Stats(s);
        var action = new ActiveSkillCast
        {
            Id = id, OwnerId = s.Role!.Id, WorldScene = s.WorldScene, SceneGeneration = s.SceneGeneration,
            Attachment = s.Attachment, Request = req, Row = row, Origin = origin, StartedWalking = actor == null && s.WorldState.Walking, WalkFromUtc = s.WorldState.LastWalkUtc,
            StartMs = start, ChantMs = CombatService.ChantMilliseconds(_data, row, stats), ActionMs = SkillTiming.ActionMs(stats, row), Operator = actor,
        };
        s.SkillCast = action;
        // A caster the client holds in place (the Walk bit of 2702 below, WalkHoldMs) saves up no walking distance until the
        // hold ends: a client that walks on without reporting it cannot claim the distance afterwards
        // (SceneService.AcceptWalkAsync). One pressed in mid-walk is the exception: the client walks on (PlayerMoved).
        // A cast the client is not held in holds nothing: a normal attack or a chant it may walk out of. A client on auto
        // battle walks off a swing to the next target (the swing's move interrupt, or its target dying) and reports that leg
        // whole; holding the budget for the whole swing refused that leg and put the player back, swing after swing, until it
        // relogged (most often mounted: a mounted swing first waits MountService.DismountMs, so it held longer).
        int? walkHold = actor == null ? WalkHoldMs(row, action) : null;
        if (walkHold is { } locked && !s.WorldState.Walking)
            SceneService.HoldWalk(s, s.UtcNow.AddMilliseconds(leadMs + locked), walking: false);
        // A cast that replaced a held one keeps the hold until here (CancelCastAsync), so the bit does not flicker.
        if (walkHold is { } hold) await _buffs.HoldWalkForCastAsync(s, action.StartMs + hold);
        else if (actor == null && s.Combat.CastWalkLockUntilMs != 0) await _buffs.HoldWalkForCastAsync(s, 0);
        s.WorldState.ResurrectionCastId = IsResurrection(row) ? id : 0;
        s.Face = face;
        req.Face = face;
        async Task Timeline()
        {
            if (actor == null && !req.IsExtraSkill) action.ShownOn = _combat.CastShownOn?.Invoke(s);
            await SendCastTimelineAsync(s, new UseInSkillInfo
            {
                SrcID = action.SourceId, SkillID = req.SkillId, TargetId = req.TargetId, TargetPos = req.TargetPos ?? origin,
                Face = face, SessionId = id, ChantMs = action.ChantMs, SkillMs = action.ActionMs, StartTime = action.StartMs, PlayAct = true,
            }, highLevel: GameData.Int(row, "_iSkillEffectLevel") > 0 || FalconHigh(row) || WargStrikeHigh(row), extra: actor != null || req.IsExtraSkill);
            if (FalconHigh(row)) await SendFalconAsync(s, row, req.SkillId, req.TargetId);
            else if (IsArrowStorm(row)) await SendArrowStormAsync(s, req.SkillId, req.TargetId, req.TargetPos ?? origin);
            else if (WargStrikeHigh(row))
                ScheduleRuntime(action.WorldScene, TimeSpan.FromMilliseconds(WolfDelayMs),
                    () => Live(s, action) ? SendWolfAsync(s, req.SkillId, req.TargetId) : Task.CompletedTask);
        }
        if (leadMs <= 0) await Timeline();
        else ScheduleRuntime(action.WorldScene, TimeSpan.FromMilliseconds(leadMs), () => Live(s, action) ? Timeline() : Task.CompletedTask,
            "SkillCastingService.Timeline");
        var template = _data.SkillTemplate(GameData.Int(row, "_iScriptShow"));
        var points = template is { } t ? Numbers(t, "m_kAtkPoints") : [];
        double point = points.FirstOrDefault(0.2);
        int at = IsResurrection(row) ? action.ChantMs : ImpactOffset(template, point, action.ChantMs, action.ActionMs);
        ScheduleRuntime(action.WorldScene, TimeSpan.FromMilliseconds(leadMs + at), async () =>
        {
            // A shown hit a next press landed early is settled already (LandShownHitAsync), maybe still awaiting its reward.
            if (action.Resolved || !Live(s, action)) return;
            action.Resolved = true;
            await ResolveCastAsync(s, action);
        }, "SkillCastingService.ResolveCastAsync");
        ScheduleRuntime(action.WorldScene, TimeSpan.FromMilliseconds(leadMs + Math.Max(at, action.ChantMs + action.ActionMs) + 1), () =>
        {
            if (ReferenceEquals(s.SkillCast, action)) s.SkillCast = null;
            return Task.CompletedTask;
        }, "SkillCastingService.EndCast");
    }

    /// <summary>Piecewise template time mapping; same scale as LC_Skill_RunTimeContext (inferred for attack points).</summary>
    internal static int ImpactOffset(JsonElement? template, double point, int chantMs, int actionMs)
    {
        double chant = 0, end = 1;
        if (template is { } t && t.TryGetField("m_kState", out var state))
        {
            var times = Numbers(state, "Time");
            if (times.Length >= 3) { chant = times[1]; end = times[2]; }
        }
        double ms = point < chant && chant > 0 ? point / chant * chantMs : chantMs + Math.Clamp((point - chant) / Math.Max(0.001, end - chant), 0, 1) * actionMs;
        return (int)Math.Max(0, Math.Round(ms));
    }

    internal static bool Live(GameSession s, ActiveSkillCast action) => !action.Cancelled && ReferenceEquals(s.SkillCast, action)
        && !s.Dead && !s.SceneLoading && s.Role?.Id == action.OwnerId && s.WorldScene == action.WorldScene
        && (action.Operator == null || !action.Operator.Removing && action.Operator.ExpiresMs > s.NowMs);

    /// <summary>
    /// How long a Lock skill (_bMovement 0, enum_SkillLockMoveType.Lock) holds its caster in place from the cast's start:
    /// to the show's m_fStartMoveTime, after which LC_State_Unit_Skill lets a held key walk the skill off, or the whole
    /// cast when the show has none (LC_Skill_RunTimeContext then never hands the caster back to walking; inferred). A
    /// chant whose _iChantMoveEffect is not Lock may be walked through, so such casts are not held. Normal attacks keep
    /// their own pacing (SwingLockUntilMs). Null when nothing is held.
    /// </summary>
    private int? WalkHoldMs(JsonElement row, ActiveSkillCast action)
    {
        var skill = new SkillConfig(row);
        if (!HoldsCaster(skill, _data, action.ChantMs)) return null;
        int hold = SkillShow.StartMoveOffset(_data.SkillTemplate(skill.ScriptShow), action.ChantMs, action.ActionMs)
            ?? action.ChantMs + action.ActionMs;
        return hold > 0 ? hold : null;
    }

    /// <summary>SkillTagConfig 100 "Normal Attack": the type the skill panel shows.</summary>
    internal const long NormalAttackTag = 100;

    /// <summary>
    /// Whether <see cref="WalkHoldMs"/> holds a cast at all. A skill the panel types "Normal Attack" (_kSkilltag 100) is
    /// paced like a swing and not held, though it is no career attack: Focused Arrow Strike (1330525/1330545) replaces the
    /// Ranger's basic attack, and holding it stopped the archer at every arrow and cut the shot when the key was held
    /// (refused steps "casting 1330525" led every skill in a live log). That the client walks it like a swing is
    /// (inferred) from that tag and those refusals.
    /// </summary>
    internal static bool HoldsCaster(SkillConfig skill, Ro3Emu.Server.Data.GameData data, int chantMs) =>
        skill.Movement == 0 && !skill.IsNormalAttack(data) && !skill.Skilltag.Contains(NormalAttackTag)
        && !(chantMs > 0 && skill.ChantMoveEffect != 0);

    internal int SkillMs(GameSession s, JsonElement row) => SkillTiming.ActionMs(_character.Stats(s), row);

    public async Task InterruptAsync(GameSession s, SkillInterruptReq? req = null)
    {
        CastSkillReq? nextCast = null;
        LegacyOwnerScope? admission = null;
        OwnerNotices? notices = null;
        long arrivedMs = Now; // one instant for the landing before the admission and the one inside it
        await LandShownHitBeforeAdmissionAsync(s, arrivedMs, land: req?.NxtSkill != null
            && (req.InterruptSkillId == 0 || req.InterruptSkillId == s.SkillCast?.Request.SkillId));
        if (s.Owners is { } owners && s.Role is { } role)
            admission = await owners.EnterWithGateAsync("combat/interrupt", s.SkillCastGate, [ReservationKey.Role(role.Id)]);
        else await s.SkillCastGate.WaitAsync();
        try
        {
            if (s.Owners?.Current is { Notices: null } context) notices = new OwnerNotices(context);
            // 31124 with a normal attack as nxtSkill during a swing: at the same target it is the click burst the cast rule refuses
            // (SwingInFlight), at another the turn CastCoreAsync paces (SwingTurnLeft), which needs the swing still in flight.
            if (req?.NxtSkill is { } nextSwing && s.SkillCast is { Cancelled: false } swinging
                && EffectiveSkillRow(s, nextSwing.SkillId) is { } nextRow && SwingTurnLeft(swinging, nextRow) > 0)
            {
                bool same = SwingInFlight(swinging, nextRow, nextSwing);
                await s.SendGameAsync(SkillInterrupt, new SkillInterruptResp { IsInterruptSucc = !same });
                if (same) await RefuseCastAsync(s, nextSwing, ErrorCodes.SkillBusy, 0);
                else nextCast = nextSwing;
            }
            else if (DropsWaitingRequest(s, req))
            {
                await s.SendGameAsync(SkillInterrupt, new SkillInterruptResp { IsInterruptSucc = false });
            }
            else
            {
                bool valid = req == null || req.InterruptSkillId == 0 || req.InterruptSkillId == s.SkillCast?.Request.SkillId
                    || req.InterruptSkillId == s.Attack?.SkillId || EventAttacks.TryGetValue(s, out var eventAttack) && req.InterruptSkillId == eventAttack.SkillId;
                bool interrupted = valid && (s.SkillCast != null || s.Attack != null || EventAttacks.ContainsKey(s));
                if (interrupted)
                {
                    s.Attack = null;
                    EventAttacks.Remove(s);
                    if (req?.NxtSkill != null) await LandShownHitAsync(s, arrivedMs);
                    await CancelCastAsync(s, req?.NxtSkill != null ? SkillInterruptedInfo.Types.SkillInterruptType.Skill : SkillInterruptedInfo.Types.SkillInterruptType.Move);
                }
                await s.SendGameAsync(SkillInterrupt, new SkillInterruptResp { IsInterruptSucc = interrupted });
                if (interrupted && req?.NxtSkill is { } next) nextCast = next;
            }
        }
        finally { notices?.Dispose(); s.SkillCastGate.Release(); admission?.Dispose(); }
        if (notices != null) await notices.FlushAsync();
        if (nextCast != null) await CastAsync(s, nextCast);
    }

    /// <summary>
    /// A 31124 without a next skill that only drops the request the client still waits on. The client keeps a pressed skill
    /// as its "cache" from the 31102 it sends until the reply (LC_Skill_Function.SendSkill sets SetLocalSkillCacheInfo,
    /// LC_Scene_Sync._useSkillReq clears it), and drops it with such a 31124: on letting go of the key
    /// (UI_Sys_Main_JoyStickSkillWidgetBaseCtrl.CancelInputSkill: interruptSkillId is that skill) or on a move during a skill
    /// that blocks moving (LC_UnitChecker.CheckClearCacheSkill: interruptSkillId 0). The running skill is no part of it: the
    /// client lets a skill be cut only as LC_Skill_RunTimeContext.GetSkillCanInterrupted allows, and a held Turn Undead
    /// (_iInterruptedType 2) cannot be cut before its m_fInterruptTime. So while the running cast cannot yield to the
    /// skill named and a request for it was refused during the cast, the cast goes on: cutting it lost every hit of a Turn
    /// Undead pressed again and again. This server queues no request, so there is nothing else to drop (inferred).
    /// A swing is left out: the attack loop stops on a 31124.
    /// The same holds before the hit of an instant skill that roots the caster, with no refused request yet: the client casts
    /// on arriving in range while still walking and its stop then sends a 31124 of 0 (or the key is let go before the reply),
    /// which cut the first Sonic Blow of a fight before its hit, so the animation played with no damage.
    /// </summary>
    private bool DropsWaitingRequest(GameSession s, SkillInterruptReq? req)
    {
        if (req is not { NxtSkill: null } || s.SkillCast is not { Cancelled: false } running) return false;
        var skill = new SkillConfig(running.Row);
        if (skill.IsNormalAttack(_data)) return false;
        bool waited = (req.InterruptSkillId == 0 ? running.RefusedRequests.Count > 0 : running.RefusedRequests.Contains(req.InterruptSkillId))
            || running.ChantMs == 0 && !running.Resolved && skill.Movement == 0
                && (req.InterruptSkillId == 0 || req.InterruptSkillId == running.Request.SkillId);
        return waited && !CastYields(skill.InterruptedType, req.InterruptSkillId == running.Request.SkillId, Now - running.StartMs,
            SkillShow.InterruptOffset(_data.SkillTemplate(skill.ScriptShow), running.ChantMs, running.ActionMs));
    }

    /// <summary>
    /// LC_State_Unit_Skill ends a skill in its action phase when StatusForbidden holds SkillCast. (inferred) SkillChant does the
    /// same for the chant, which is what the name says, though the client's own use of it was not found. So Sleep and Silence
    /// break a cast, and Stun or Freeze, whose _kForbidden has neither, do not. Card: Phen keeps a cast through them. OPEN: this only keeps the
    /// server's cast; the forbid bits still go out, and LC_State_Unit_Skill may end the skill on the client by them (needs a client test).
    /// </summary>
    internal Task BreakForbiddenCastAsync(GameSession s) =>
        s.SkillCast is { Cancelled: false } cast && !ControlCannotInterrupt(s)
        && _buffs.HasForbidden(s, Now - cast.StartMs < cast.ChantMs ? ForbiddenState.SkillChant : ForbiddenState.SkillCast)
            ? CancelCastAsync(s, SkillInterruptedInfo.Types.SkillInterruptType.State) : Task.CompletedTask;

    internal async Task CancelCastAsync(GameSession s, SkillInterruptedInfo.Types.SkillInterruptType cause)
    {
        s.WorldState.ResurrectionCastId = 0;
        if (s.SkillCast is not { } action) return;
        action.Cancelled = true;
        s.SkillCast = null;
        // One cast replaced by the next (Skill) lets the next cast decide the hold in StartCastAsync.
        if (s.Combat.CastWalkLockUntilMs != 0 && cause != SkillInterruptedInfo.Types.SkillInterruptType.Skill)
            await _buffs.HoldWalkForCastAsync(s, 0);
        // The client lets a move end a swing only from the show's m_fInterruptTime_move, well after its hit. Without this a
        // step or a 31124 right after the hit, and a new swing, hits faster than the attack speed allows. A swing that killed
        // its target gains nothing from this, and walking on to the next monster must not be refused.
        if (cause == SkillInterruptedInfo.Types.SkillInterruptType.Move && new SkillConfig(action.Row).IsNormalAttack(_data)
            && (FindMonster(s.WorldScene, action.Request.TargetId) is { Hp: > 0 } || EventTarget(s, action.Request.TargetId) is { Dead: false })
            && SkillShow.MoveInterruptOffset(_data.SkillTemplate(new SkillConfig(action.Row).ScriptShow), action.ChantMs, action.ActionMs) is { } moveMs)
            s.SwingLockUntilMs = action.StartMs + moveMs;
        s.WalkAllowance.Release(s.UtcNow);
        var end = new SkillEndNotify
        {
            SrcID = action.SourceId, SessionId = action.Id, Type = SkillEndNotify.Types.SkillEndType.Interrupted,
            ClearEffect = true, InterruptedInfo = new SkillInterruptedInfo { Type = cause },
        };
        if (action.Operator == null && action.ShownOn is { } shown)
        {
            end.SrcID = shown.Uid;
            await ToUnitAudienceAsync(s, shown, SkillEnd, end);
        }
        else await ToPlayerAndViewersAsync(s, SkillEnd, end);
    }

    /// <summary>A skill row the server casts for the player on its next walk (Swift Warg after Warg Strike or Warg Hunt, TalentProcs).</summary>
    private static readonly SessionSlot<StrongBox<int>> CastOnNextWalkSlot = new(clearOnRoleReset: false);
    private readonly SessionMap<StrongBox<int>> _castOnNextWalk = new(CastOnNextWalkSlot);

    internal void CastOnNextWalk(GameSession s, int row) => _castOnNextWalk.AddOrUpdate(s, new(row));

    /// <summary>
    /// A walk that sets off casts the row <see cref="CastOnNextWalk"/> holds, in the walk's direction (WalkReq.dir), once.
    /// (inferred) It runs as one of the Skill Bar's casts: after this walk on the loop, without a 31103 the client did not
    /// ask for, skipped when the row cannot be cast then. A step taken while the cast that armed it still holds the caster
    /// (the walk's first 300 ms do not end it, PlayerMoved) waits for that cast's action to end, as a Lineup member does.
    /// </summary>
    internal void PlayerWalked(GameSession s, WalkReq walk)
    {
        if (walk.BStop || walk.SpeedRate <= 0 || s.Role == null || !_castOnNextWalk.TryGetValue(s, out var row)) return;
        _castOnNextWalk.Remove(s);
        long wait = s.SkillCast is { Cancelled: false } running ? Math.Max(0, running.StartMs + running.ChantMs + running.ActionMs + 1 - Now) : 0;
        float face = s.WorldState.WalkDir;
        ScheduleRuntime(s.WorldScene, TimeSpan.FromMilliseconds(wait), () => s.Role == null ? Task.CompletedTask : CastAsync(s,
            new CastSkillReq { SkillId = row.Value, TargetId = s.Role.Id, TargetPos = s.Position.Clone(), Face = face }, lineup: true));
    }

    public void PlayerMoved(GameSession s)
    {
        if (EventAttacks.TryGetValue(s, out var eventAttack)
            && MonsterService.Distance(eventAttack.StartX, eventAttack.StartZ, s.Position.X, s.Position.Z) > 1.5f) EventAttacks.Remove(s);
        // A position correction of a few cm is no step away (inferred): a real walk, or past 1.5 m as event attacks use, ends the loop.
        if (s.Attack is { } a && MonsterService.Distance(a.StartX, a.StartZ, s.Position.X, s.Position.Z) > 0.1f
            && (s.WorldState.Walking || a.StartedWalking || MonsterService.Distance(a.StartX, a.StartZ, s.Position.X, s.Position.Z) > 1.5f))
        {
            // Clicking an enemy from afar: the client attacks on reaching range and stops a few ms later (in-game
            // 11.10), so that first stop is where the auto-attack starts, not a step away that ends it. The 300 ms grace is inferred.
            if (a.StartedWalking && !s.WorldState.Walking && Now - a.StartMs <= ArrivalGraceMs
                && MonsterService.Distance(a.StartX, a.StartZ, s.Position.X, s.Position.Z) <= a.ArrivalSpeed * WalkedSeconds(a.WalkFromUtc, s.UtcNow) + 0.5)
            {
                a.StartX = s.Position.X; a.StartZ = s.Position.Z;
                a.StartedWalking = false;
            }
            else s.Attack = null;
        }
        if (s.SkillCast is not { } cast || new SkillConfig(cast.Row).Movement != 0) return;
        // A gun fired from its seat (AimsFromSeat): the seated gunner cannot walk, and the client reports the seat it put the
        // gunner on as a stop right after the first shot (in-game 19.12: 2.8 m from where the HookGun was taken, 18 ms
        // after its 6109101), which is no step away.
        if (AimsFromSeat?.Invoke(s, (int)new SkillConfig(cast.Row).Id) == true)
        {
            cast.Origin = s.Position.Clone();
            return;
        }
        // A walk that sets off (not a stop) after the arrival grace ends a cast that holds the caster in place, even before it
        // has moved: the client interrupts such a cast to walk, and the walk budget is held until the cast ends.
        if (Distance(cast.Origin, s.Position) <= 0.1f && !(s.WorldState.Walking && Now - cast.StartMs > ArrivalGraceMs)) return;
        // A cast that began in mid-walk: the client plays it and walks on with the key held, reporting steps and sending no
        // 31124 (in-game 3.11); a Lock skill's hold (WalkHoldMs) stops it first and the walk goes on once the hold clears
        // (in-game 1.12). It also casts on reaching range and stops 1 ms later (in-game 11.10). Neither ends the cast;
        // the walk budget stays open for it, so the steps are still paced (inferred). A walk begun after a stop does end it,
        // and so does one that goes on past the arrival grace while a chant still runs (#645, inferred): the client keeps a
        // chanting cast from being interrupted and sends no 31124 for it (LC_Skill_RunTimeContext, Caster state), so the
        // walk is the only sign the chant was left.
        if (cast.StartedWalking && !WalkedOnFromChant(s, cast))
        {
            cast.Origin = s.Position.Clone();
            if (!s.WorldState.Walking) cast.StartedWalking = false;
            return;
        }
        _loop.TrackRuntimeDetached("cast movement cancellation", () => CancelCastAsync(s, SkillInterruptedInfo.Types.SkillInterruptType.Move));
    }

    /// <summary>The time after a cast or an attack starts in which a walk is still the arrival at range, not a step away
    /// (inferred, in-game 11.10: the client stops a few ms after it casts on reaching range).</summary>
    private const long ArrivalGraceMs = 300;

    /// <summary>A cast pressed in mid-walk whose chant still runs while the walk goes on past the arrival grace.</summary>
    private bool WalkedOnFromChant(GameSession s, ActiveSkillCast cast) =>
        cast.ChantMs > 0 && Now < cast.StartMs + cast.ChantMs && s.WorldState.Walking && Now - cast.StartMs > ArrivalGraceMs;
}
