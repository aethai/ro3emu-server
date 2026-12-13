using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// Farming bots: a bot on one of Ro3Emu:SoloWorld:Fields fights the map's monsters as a player on the client's auto battle
/// in place (lua/Logic/Actor/AutoAttack, Patrol mode), through the client's own requests: 31054 auto battle on, 31029 lock
/// and 31102 cast for the normal attack (the server keeps swinging: _iIfAutoAtk 2), 31013 revive. Requests go through
/// GameMessageHandler from a plain loop post: an economic route cannot run inside the bot's own role scope.
/// </summary>
internal sealed partial class BotBrain
{
    /// <summary>The client's auto battle search radius (LC_AutoAttack_Config MaxAutoAttackRange: 30 m).</summary>
    private const float FarmRadius = 30f;
    /// <summary>How far from the anchor a target may be chased (LC_AutoAttackAutoState._isTargetInChaseArea: radius + 5).</summary>
    private const float ChaseArea = FarmRadius + 5f;
    /// <summary>A fight whose target's HP has not dropped this long ends in a new search (inferred: a monster it cannot hurt
    /// or reach). A strong monster fought down slowly is kept.</summary>
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(20);
    /// <summary>How long a cast waits for its reply before the next one (LC_AutoAttack_Config CastSkillRspWaitTime 0.5 s).</summary>
    private static readonly TimeSpan CastReply = TimeSpan.FromMilliseconds(500);
    /// <summary>Fighting bots decide about every 0.3 s (6 ticks), between the client's 0.1 s request spacing and its 0.5 s
    /// reply wait (inferred); every other bot keeps its 0.85 s turn.</summary>
    private const int FightPhases = 6;
    private BotSkills? _skillsCache;
    private BotSkills Skills => _skillsCache ??= new BotSkills(services.Data, services.Casting);
    /// <summary>Kept inside the server's own reach check (SkillCastingService: range + body + 0.5 m).</summary>
    private const float ReachMargin = 0.3f;

    private void Farm(GameSession bot, BotMind mind, TimeSpan now)
    {
        if (bot.Dead) { Fallen(bot, mind, now); return; }
        if (mind.State == BotMind.Phase.Reviving)
        {
            // Up again: back to auto battle (it was off if the bot woke up dead).
            mind.State = BotMind.Phase.Waiting;
            mind.Until = now;
            if (!bot.Combat.AutoBattle) Send(bot, WildAfkService.SetAutoBattle, new SetAutoBattleReq { IsAutoBattle = true });
        }
        TakeNewAnchor(bot, mind);
        switch (mind.State)
        {
            case BotMind.Phase.Walking when mind.Target is { } gone && !Alive(bot, gone):
                // Another farmer took it on the way: stop here and look again.
                mind.Generation++;
                Halt(bot);
                Wait(mind, now, 0, 1);
                break;
            case BotMind.Phase.Walking when mind.Target is { } target && InReach(bot, mind.Cursor.X, mind.Cursor.Z, target):
                StopAndAttack(bot, mind, now, target);
                break;
            case BotMind.Phase.Walking: Step(bot, mind, now); break;
            case BotMind.Phase.Fighting: Fight(bot, mind, now); break;
            case BotMind.Phase.Waiting when now >= mind.Until: Seek(bot, mind, now); break;
            case BotMind.Phase.Planning when now >= mind.Until: mind.Generation++; Wait(mind, now, 1, 3); break;
        }
    }

    /// <summary>A farmer's map woke: auto battle on, and the fight starts in this wake, before the player's client loads.</summary>
    private void RouseFarmer(GameSession bot, BotMind mind, TimeSpan now)
    {
        EndEmote(bot);
        mind.NextBreak = now + TimeSpan.FromMinutes(10 + Random.Shared.NextDouble() * 15);
        if (bot.Dead) { Fallen(bot, mind, now); return; }
        mind.State = BotMind.Phase.Waiting; // awake before the requests below run (Send drops those of a sleeping bot)
        Send(bot, WildAfkService.SetAutoBattle, new SetAutoBattleReq { IsAutoBattle = true });
        TakeNewAnchor(bot, mind);
        Seek(bot, mind, now);
    }

    /// <summary>After a revive the bot farms round where it stood up (the field's resurrection point).</summary>
    private static void TakeNewAnchor(GameSession bot, BotMind mind)
    {
        if (!mind.Reanchor || bot.Dead) return;
        mind.Anchor = bot.Position.Clone();
        mind.Reanchor = false;
    }

    /// <summary>Looks for a target as the client's PickBestTarget does; none in sight: a patrol walk round the anchor.</summary>
    private void Seek(GameSession bot, BotMind mind, TimeSpan now)
    {
        mind.Target = null;
        EndEmote(bot); // a break's meditation ends with it
        var target = PickTarget(bot, mind);
        if (now >= mind.NextBreak && target == null && (bot.StatusBits & CombatService.FightBit) == 0)
        {
            // A player on auto battle also stops now and then (inferred, our own rhythm): a sit of one to three minutes.
            mind.NextBreak = now + TimeSpan.FromMinutes(10 + Random.Shared.NextDouble() * 15);
            Emote(bot, Meditate);
            Wait(mind, now, 60, 180);
            return;
        }
        if (target == null)
        {
            // LC_AutoAttack_SeekSubState._tryPatrolRoamMove: a point on the radius round the anchor.
            float angle = (float)(Random.Shared.NextDouble() * Math.Tau);
            StartPathTo(bot, mind, now, mind.Anchor!.X + MathF.Sin(angle) * FarmRadius, mind.Anchor.Z + MathF.Cos(angle) * FarmRadius);
            return;
        }
        mind.Target = target;
        mind.TargetHp = 0;
        mind.FightSince = now;
        if (InReach(bot, bot.Position.X, bot.Position.Z, target)) Attack(bot, mind, target);
        else StartPathTo(bot, mind, now, target.X, target.Z);
    }

    /// <summary>
    /// LC_AutoAttackHelper.PickBestTarget: the nearest monster fighting this bot, else the nearest at full HP, else the
    /// nearest damaged one, within the search radius and the chase area round the anchor; one below the bot's hunting band
    /// counts as farther (<see cref="Remoteness"/>).
    /// </summary>
    private MonsterUnit? PickTarget(GameSession bot, BotMind mind)
    {
        Here.Near.Clear();
        services.Aoi.TryMap(bot.WorldScene)?.CollectNear(bot.Position.X, bot.Position.Z, FarmRadius, Here.Near);
        MonsterUnit? hunting = null, fresh = null, damaged = null;
        float hunt = float.MaxValue, full = float.MaxValue, hurt = float.MaxValue;
        foreach (var unit in Here.Near)
        {
            if (unit is not MonsterUnit m || !Huntable(bot, m) || !Alive(bot, m) || !InChaseArea(mind, m) || !services.Combat.CanHitMonster(bot, m)) continue;
            float d = Distance(m.X, m.Z, bot.Position.X, bot.Position.Z) + Remoteness(bot, m);
            if (m.Target == bot) { if (d < hunt) (hunting, hunt) = (m, d); }
            else if (m.Hp >= m.Template.MaxHp) { if (d < full) (fresh, full) = (m, d); }
            else if (d < hurt) (damaged, hurt) = (m, d);
        }
        Here.Near.Clear();
        return hunting ?? fresh ?? damaged;
    }

    /// <summary>
    /// A monster a farmer picks: an ordinary one (never a field boss or MVP, MonsterTemplate.IsBoss) at most
    /// <see cref="BotPopulation.HuntAbove"/> levels above its own and within the farming levels (<see cref="BotPopulation.TopLevel"/>),
    /// as a player sets the auto battle's targets on a map of mixed levels (inferred). One already fighting it is fought back.
    /// </summary>
    private bool Huntable(GameSession bot, MonsterUnit m) => m.Target == bot
        || !m.Template.IsBoss && bot.Progress is { } p && m.Template.Level <= BotPopulation.TopLevel(p.Level, director.FarmMaxLevel);

    /// <summary>A monster more than <see cref="BotPopulation.HuntBelow"/> levels below the bot weighs as one this much farther
    /// (beyond the chase area and a wake's jitter), so it hunts its own band first and the weaker ones only when none is near
    /// (inferred).</summary>
    private static float Remoteness(GameSession bot, MonsterUnit m) =>
        bot.Progress is { } p && m.Template.Level < p.Level - BotPopulation.HuntBelow ? UnderBand : 0;
    private const float UnderBand = ChaseArea + 15f;

    /// <summary>Every decision while fighting: a new search once the target is gone or out of the chase area, a chase when it
    /// moved off.</summary>
    private void Fight(GameSession bot, BotMind mind, TimeSpan now)
    {
        if (mind.Target is { } seen && (mind.TargetHp == 0 || seen.Hp < mind.TargetHp))
        {
            if (mind.TargetHp != 0) mind.FightSince = now; // the target lost HP: the fight goes on
            mind.TargetHp = seen.Hp;
        }
        if (mind.Target is not { } target || !Alive(bot, target) || !InChaseArea(mind, target) || now - mind.FightSince > GiveUp)
        {
            Seek(bot, mind, now);
            return;
        }
        if (!InReach(bot, bot.Position.X, bot.Position.Z, target)) { StartPathTo(bot, mind, now, target.X, target.Z); return; }
        Engage(bot, mind, target, now);
    }

    /// <summary>The fighting bots' own faster turn: each one in reach of its target casts again (<see cref="Engage"/>).</summary>
    private void FightPass(Pass pass, int shard, TimeSpan now)
    {
        var fighters = pass.FightList;
        fighters.Clear();
        fighters.AddRange(pass.Fighters);
        foreach (var bot in fighters)
        {
            // A bot that moved to another loop's map fights on there: its next Engage enrolls it with that loop.
            if (bot.Role == null || (loop.Shards?.ShardOf(bot) ?? LoopShards.World) != shard || bot.Dead
                || bot.GetSlot(Mind) is not { State: BotMind.Phase.Fighting, Target: { } target } mind
                || !Alive(bot, target) || !Awake(bot.WorldScene))
            {
                pass.Fighters.Remove(bot);
                continue;
            }
            if (InReach(bot, bot.Position.X, bot.Position.Z, target)) Engage(bot, mind, target, now);
        }
        fighters.Clear();
    }

    /// <summary>
    /// The auto battle's next cast at <paramref name="target"/>: a wheel skill whose tree fires (<see cref="BotSkills"/>),
    /// else the career's normal attack when the server's attack loop is not already on this target (a skill with
    /// SkillConfig _iIfAutoAtk 0 ends the loop). One request per reply wait.
    /// </summary>
    private void Engage(GameSession bot, BotMind mind, MonsterUnit target, TimeSpan now)
    {
        _passes.For(bot).Fighters.Add(bot);
        if (now < mind.CastAt) return;
        // 31029 on a new target, also for a fight staged at a wake.
        if (mind.Locked != target.Uid)
        {
            mind.Locked = target.Uid;
            Send(bot, CombatService.LockEnemy, new LockEnemyReq { EnemyId = target.Uid });
        }
        int slot = mind.SkillSlot;
        if (Skills.Next(bot, target, ref slot) is { } cast)
        {
            mind.SkillSlot = slot;
            Send(bot, CombatService.UseSkill, cast);
            mind.CastAt = now + CastReply;
            return;
        }
        if (bot.SkillCast != null || bot.Attack?.Target == target) return;
        int skill = services.Skills.CurrentAttack(bot);
        if (skill <= 0) { Wait(mind, now, 5, 10); return; }
        Send(bot, CombatService.UseSkill, new CastSkillReq { SkillId = skill, TargetId = target.Uid, Face = FaceTo(bot.Position.X, bot.Position.Z, target) });
        mind.CastAt = now + CastReply;
    }

    /// <summary>The chase ends in reach: the walk stops where it is (bStop), then the attack, in that order.</summary>
    private void StopAndAttack(GameSession bot, BotMind mind, TimeSpan now, MonsterUnit target)
    {
        var (x, y, z) = mind.Cursor;
        float face = FaceTo(x, z, target);
        var stop = new WalkReq { Pos = new Vec3 { X = x, Y = y, Z = z }, Dir = face, Face = face, BStop = true, SpeedRate = 0 };
        long generation = ++mind.Generation;
        mind.State = BotMind.Phase.Fighting;
        mind.FightSince = now;
        bool Current() => mind.Generation == generation && mind.State == BotMind.Phase.Fighting && mind.Target == target && !bot.Dead;
        loop.PostOwned(bot, async () =>
        {
            if (!Current()) return; // asleep, dead or on to another plan meanwhile
            await roleSessions.WalkAsync(bot, stop);
            // A refused stop (the walk check kept the old position) or a target gone: the next decision looks again.
            if (Current() && Alive(bot, target) && InReach(bot, bot.Position.X, bot.Position.Z, target)) Attack(bot, mind, target);
        }, "bot stop to attack");
    }

    /// <summary>The fight's first cast at once (<see cref="Engage"/>, which locks a new target with 31029).</summary>
    private void Attack(GameSession bot, BotMind mind, MonsterUnit target)
    {
        mind.State = BotMind.Phase.Fighting;
        if (mind.Locked != target.Uid) mind.TargetHp = 0;
        mind.CastAt = TickNow;
        Engage(bot, mind, target, TickNow);
    }

    /// <summary>Dead: a few seconds on the ground (inferred), then the field revive (31013), anchored where it stands up.</summary>
    private void Fallen(GameSession bot, BotMind mind, TimeSpan now)
    {
        if (mind.State != BotMind.Phase.Reviving)
        {
            mind.Generation++;
            mind.Target = null;
            mind.Locked = 0;
            mind.State = BotMind.Phase.Reviving;
            mind.Until = now + TimeSpan.FromSeconds(3 + Random.Shared.NextDouble() * 5);
            return;
        }
        if (now < mind.Until) return;
        Send(bot, CombatService.Relive, new EntityReliveReq());
        mind.Reanchor = true;
        mind.Until = now + TimeSpan.FromSeconds(5); // asked again if the revive did not take
    }

    /// <summary>A farmer whose map fell asleep: its attack loop and cast end so nothing fights on for a bot nobody sees.
    /// The combat side also refuses a sleeping bot's casts and swings (CombatService.Tick, SkillCastingService).</summary>
    private void Disarm(GameSession bot, BotMind mind)
    {
        mind.Target = null;
        mind.Locked = 0;
        mind.TargetHp = 0;
        _passes.For(bot).Fighters.Remove(bot);
        bot.LineupRun = null; // a Lineup step scheduled before the sleep must not cast after a quick wake
        if (bot.Attack == null && bot.SkillCast == null) return;
        try { loop.PostOn(bot, () => services.Combat.InterruptAsync(bot)); }
        catch (InvalidOperationException) { } // the loop took no more work: a stop
    }

    /// <summary>
    /// A client request through the same handler as a socket's, from a post on the bot's loop outside any role scope. A
    /// request that reaches the loop after its bot fell asleep is dropped: a sleeping bot does nothing.
    /// </summary>
    private void Send(GameSession bot, uint id, IMessage request)
    {
        byte[] body = request.ToByteArray();
        try { loop.PostOn(bot, () => bot.Role == null || IsAsleep(bot) ? Task.CompletedTask : messages.HandleAsync(bot, id, body)); }
        catch (InvalidOperationException) { } // the loop took no more work: a stop
    }

    private void EndEmote(GameSession bot)
    {
        if (bot.Social.Emote != null) loop.PostOwned(bot, () => services.Emoji.EndAsync(bot), "bot emote end");
    }

    private static bool Alive(GameSession bot, MonsterUnit m) => !m.Dead && m.Hp > 0 && m.WorldScene == bot.WorldScene;

    private static bool InChaseArea(BotMind mind, MonsterUnit m) => Distance(m.X, m.Z, mind.Anchor!.X, mind.Anchor.Z) <= ChaseArea;

    private bool InReach(GameSession bot, float x, float z, MonsterUnit target) =>
        Distance(x, z, target.X, target.Z) <= AttackRange(bot) + target.Template.DamageRadius + ReachMargin;

    private float AttackRange(GameSession bot) =>
        SkillConfig.Get(services.Data, services.Skills.CurrentAttack(bot)) is { } row ? Math.Max(0, row.DistanceMax / 100f) : 1f;

    private static float FaceTo(float x, float z, WorldUnit target) => MathF.Atan2(target.X - x, target.Z - z) * 180f / MathF.PI;

    private static float Distance(float x0, float z0, float x1, float z1) => MathF.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0));
}
