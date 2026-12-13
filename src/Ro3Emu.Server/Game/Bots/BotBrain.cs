using System.Diagnostics;
using Romsg;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// The idle life of the in-process players (Ro3Emu:SoloWorld): they walk around their town, stand, turn, meditate and
/// play an emote. Not the original game's: every rate and duration here is ours (inferred). A step goes through
/// RoleSessionService.WalkAsync under the bot's own role, so the walk check and the AOI treat it as a client's walk.
/// </summary>
internal sealed partial class BotBrain(BotDirector director, RoleSessionService roleSessions, WorldData worldData, GameLoop loop,
    Accounts.AccountStore accounts, GameMessageHandler messages, BotServices services, IReadOnlySet<long> fields, BotTowns towns)
    : IShardTicker
{
    /// <summary>A bot decides about every 0.85 s: under the client's 1 s walk keep-alive, so viewers see a smooth walk.</summary>
    private const int Phases = 17;
    private const double TickBudgetMs = 2;
    private const float Roam = 25f, MaxStepSeconds = 1f;
    private const int MaxPathNodes = 4000, MaxPathsInFlight = 16;
    private const int Meditate = 10001;
    private static readonly int[] NoviceEmotes = [50001, 50002];
    /// <summary>How long a path search may take before the bot gives up on it (a lost answer must not hold it).</summary>
    private static readonly TimeSpan PlanningLimit = TimeSpan.FromSeconds(5);

    private static readonly SessionSlot<BotMind> Mind = new(clearOnRoleReset: true);
    private int _pathsInFlight;
    /// <summary>The running loop's latest tick time: what a path or walk answer posted back measures against.</summary>
    private TimeSpan TickNow => Here.Now;
    /// <summary>Each loop's own state for the bots it owns and the maps it runs (<see cref="Pass"/>).</summary>
    private readonly ShardLocal<Pass> _passes = new(loop, () => new());

    /// <summary>A map stays awake this long after its last real player left or after a player started entering it, so a
    /// quick way back (a portal, a line switch) finds its bots busy, never asleep (inferred, our own rule).</summary>
    private static readonly TimeSpan WakeHold = TimeSpan.FromSeconds(30);
    /// <summary>Ticks between two sweeps of the expired awake holds: a retired line or a closed room is never asked
    /// again, so its entry would stay for good.</summary>
    private const int PrunePhases = 1024;

    /// <summary>A bot on a farming field (Ro3Emu:SoloWorld:Fields) fights there instead of idling.</summary>
    private bool Farms(GameSession bot) => fields.Contains(bot.SceneEntry) && bot.InstanceId == 0;

    /// <summary>Whether the bot is asleep (its map has no real player); tests read it on the loop.</summary>
    internal static bool IsAsleep(GameSession bot) => bot.GetSlot(Mind) is not { } mind || mind.State == BotMind.Phase.Asleep;

    /// <summary>What the bot is doing (tests read it on the loop).</summary>
    internal static BotMind.Phase PhaseOf(GameSession bot) => bot.GetSlot(Mind)?.State ?? BotMind.Phase.Asleep;

    /// <summary>A bot that is asleep; false for any client's session (read on the loop, e.g. by monsters choosing a target).</summary>
    internal static bool Sleeps(GameSession session) => session.IsBot && IsAsleep(session);

    /// <summary>The pass of the loop running now.</summary>
    private Pass Here => _passes[loop.Shards?.Current ?? LoopShards.World];

    /// <summary>The pass of the loop that runs <paramref name="worldScene"/>: where the map's awake state lives.</summary>
    private Pass OfMap(long worldScene) => _passes[loop.Shards?.ShardOf(worldScene) ?? LoopShards.World];

    /// <summary>Whether bots on the map live for real: a real player is there, or was there a moment ago, or is arriving.</summary>
    private bool Awake(long worldScene)
    {
        var pass = OfMap(worldScene);
        if (pass.AwakeThisTick.TryGetValue(worldScene, out bool awake)) return awake;
        if (services.Aoi.HasPlayers(worldScene)) pass.AwakeUntil[worldScene] = TickNow + WakeHold;
        awake = pass.AwakeUntil.TryGetValue(worldScene, out var until) && TickNow < until;
        pass.AwakeThisTick[worldScene] = awake;
        return awake;
    }

    public TimeSpan Interval => TimeSpan.Zero;

    public void Tick(GameTime time) => loop.TickShards(this, time);

    /// <summary>
    /// One loop's turn over the bots it owns. Each bot decides in its own phase of <see cref="Phases"/> ticks, kept on its
    /// mind (<see cref="SessionPhases"/>), so a bot moving to another loop neither skips nor doubles a turn. A pass over
    /// the loop's budget stops where it got to; the next tick starts there, so the bots it did not reach are still due
    /// and go first (under a lasting overload no bot is left out for good).
    /// </summary>
    public void Tick(GameTime time, ShardView shard)
    {
        // Each loop keeps its own tick time and count (Loops:Threads steps the loops at once).
        var pass = _passes[shard.Shard];
        pass.Now = time.Now;
        long turn = ++pass.Turn;
        pass.AwakeThisTick.Clear();
        if (turn % PrunePhases == 0) PruneAwake(pass);
        if (director.Stopping) return;
        if (turn % FightPhases == 0) FightPass(pass, shard.Shard, time.Now);
        long slot = SessionPhases.SlotOf(time.Now), started = Stopwatch.GetTimestamp();
        var sessions = shard.Sessions;
        int count = sessions.Count, start = count == 0 ? 0 : pass.Resume % count;
        for (int step = 0; step < count; step++)
        {
            // A bot without a mind is still logging in (Joined gives it one).
            int i = (start + step) % count;
            var bot = sessions[i];
            if (!bot.IsBot || bot.Role is not { } role || bot.SceneLoading || bot.GetSlot(Mind) is not { } mind) continue;
            if (!SessionPhases.Due(role.Id, Phases, slot, ref mind.DecidedSlot)) continue;
            Decide(bot, mind, time.Now);
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds <= TickBudgetMs) continue;
            pass.Resume = i + 1;
            break;
        }
    }

    private static void PruneAwake(Pass pass)
    {
        foreach (var (scene, until) in pass.AwakeUntil)
            if (until <= pass.Now) pass.AwakeUntil.Remove(scene);
    }

    private void Decide(GameSession bot, BotMind mind, TimeSpan now)
    {
        mind.Anchor ??= bot.Position.Clone();
        if (!Awake(bot.WorldScene))
        {
            // Nobody to see it: it stops where it is (a walk ends at its last step; a meditation goes on).
            if (mind.State == BotMind.Phase.Asleep) return;
            if (mind.State == BotMind.Phase.Walking) Halt(bot); // a player arriving later must not see it walk in place
            Disarm(bot, mind);
            mind.Generation++;
            mind.State = BotMind.Phase.Asleep;
            if (bot.Role != null) accounts.MarkBotAsleep(bot.Role.Id);
            return;
        }
        if (mind.State != BotMind.Phase.Asleep && Farms(bot)) { Farm(bot, mind, now); return; }
        switch (mind.State)
        {
            case BotMind.Phase.Asleep: Rouse(bot, mind, now); break;
            case BotMind.Phase.Walking: Step(bot, mind, now); break;
            case BotMind.Phase.Waiting when now >= mind.Until: Choose(bot, mind, now); break;
            case BotMind.Phase.Planning when now >= mind.Until: mind.Generation++; Wait(mind, now, 1, 3); break;
        }
    }

    /// <summary>A woken bot takes up a varied activity at once, never all bots of a map in the same way and second.</summary>
    private void Rouse(GameSession bot, BotMind mind, TimeSpan now)
    {
        if (bot.Role != null) accounts.MarkBotAwake(bot.Role.Id);
        if (Farms(bot)) { RouseFarmer(bot, mind, now); return; }
        // A meditation kept while asleep ends first: a one-step walk would not end it (only a walk in progress does).
        if (bot.Social.Emote != null) loop.PostOwned(bot, () => services.Emoji.EndAsync(bot), "bot emote end");
        if (Town(bot) != null) { Wait(mind, now, 0, 6); return; } // then on to a place of its town
        double roll = Random.Shared.NextDouble();
        if (roll < 0.45) { StartPath(bot, mind, now); return; }
        if (roll < 0.6) { Emote(bot, Meditate); Wait(mind, now, 10, 40); return; }
        Wait(mind, now, 0, 6);
    }

    private void Choose(GameSession bot, BotMind mind, TimeSpan now)
    {
        if (Town(bot) is { Places.Count: > 1 } town) { TownChoose(bot, mind, town, now); return; }
        // A looping emote (meditate, 50002) ends only when asked; walking stops it only mid-walk.
        if (bot.Social.Emote != null) loop.PostOwned(bot, () => services.Emoji.EndAsync(bot), "bot emote end");
        double roll = Random.Shared.NextDouble();
        if (roll < 0.55) { StartPath(bot, mind, now); return; }
        if (roll < 0.85) { Turn(bot); Wait(mind, now, 3, 15); return; }
        if (roll < 0.95) { Emote(bot, Meditate); Wait(mind, now, 20, 60); return; }
        Emote(bot, NoviceEmotes[Random.Shared.Next(NoviceEmotes.Length)]);
        Wait(mind, now, 4, 10);
    }

    private static void Wait(BotMind mind, TimeSpan now, int minSeconds, int maxSeconds)
    {
        mind.State = BotMind.Phase.Waiting;
        mind.Until = now + TimeSpan.FromSeconds(minSeconds + Random.Shared.NextDouble() * (maxSeconds - minSeconds));
    }

    /// <summary>A path to a random point near the town anchor.</summary>
    private void StartPath(GameSession bot, BotMind mind, TimeSpan now)
    {
        var anchor = mind.Anchor!;
        StartPathTo(bot, mind, now, anchor.X + (float)(Random.Shared.NextDouble() * 2 - 1) * Roam, anchor.Z + (float)(Random.Shared.NextDouble() * 2 - 1) * Roam);
    }

    /// <summary>A path to (tx, tz), found off the loop on the map's immutable nav grid.</summary>
    private void StartPathTo(GameSession bot, BotMind mind, TimeSpan now, float tx, float tz)
    {
        if (worldData.Map(bot.SceneEntry)?.Nav is not { } nav || Volatile.Read(ref _pathsInFlight) >= MaxPathsInFlight)
        {
            Wait(mind, now, 2, 6);
            return;
        }
        var from = bot.Position.Clone();
        long scene = bot.SceneEntry, generation = ++mind.Generation;
        mind.State = BotMind.Phase.Planning;
        mind.Until = now + PlanningLimit;
        Interlocked.Increment(ref _pathsInFlight);
        _ = Task.Run(() => nav.FindPath(from.X, from.Y, from.Z, tx, tz, maxNodes: MaxPathNodes)).ContinueWith(found =>
        {
            Interlocked.Decrement(ref _pathsInFlight); // freed here, whatever becomes of the answer
            if (director.Stopping) return;
            var path = found.IsCompletedSuccessfully ? found.Result : null;
            try { loop.PostOn(bot, () => { Adopt(bot, mind, generation, scene, from, path); return Task.CompletedTask; }); }
            catch (InvalidOperationException) { } // the loop took no more work; the planning limit frees the bot
        }, TaskScheduler.Default);
    }

    /// <summary>On the loop: start walking a found path unless the bot moved on (a newer plan, another map).</summary>
    private void Adopt(GameSession bot, BotMind mind, long generation, long scene, Vec3 from, List<(float X, float Y, float Z)>? path)
    {
        if (mind.Generation != generation || mind.State != BotMind.Phase.Planning) return;
        // FindPath gives the waypoints after the start: one for a straight line, more around obstacles.
        if (path is not { Count: > 0 } || director.Stopping || bot.SceneEntry != scene) { Wait(mind, TickNow, 2, 6); return; }
        mind.Path = path;
        mind.Next = 0;
        mind.Cursor = (from.X, from.Y, from.Z);
        mind.LastStep = TickNow;
        mind.State = BotMind.Phase.Walking;
    }

    /// <summary>
    /// Moves the bot along its path by what its speed covers since the last step, never past a waypoint (a step that
    /// cut a corner would leave the walkable leg), as one walk request from where the previous step ended.
    /// </summary>
    private void Step(GameSession bot, BotMind mind, TimeSpan now)
    {
        var path = mind.Path!;
        double seconds = Math.Min(MaxStepSeconds, (now - mind.LastStep).TotalSeconds);
        mind.LastStep = now;
        float budget = (float)(SceneService.WalkSpeed(bot) * seconds);
        var (x0, y0, z0) = mind.Cursor;
        var (px, py, pz) = path[mind.Next];
        float dx = px - x0, dz = pz - z0, leg = MathF.Sqrt(dx * dx + dz * dz);
        float x = px, y = py, z = pz;
        if (leg > budget && leg > 0)
        {
            float t = budget / leg;
            x = x0 + dx * t; y = y0 + (py - y0) * t; z = z0 + dz * t;
        }
        else mind.Next++;
        bool done = mind.Next >= path.Count;
        // At a corner the walk goes on along the next leg: the client extrapolates a walk in its direction for a second,
        // so the finished leg's heading would carry the bot past the corner into the wall.
        if (!done && leg <= budget) (dx, dz) = (path[mind.Next].X - x, path[mind.Next].Z - z);
        float face = dx == 0 && dz == 0 ? bot.Face : MathF.Atan2(dx, dz) * 180f / MathF.PI;
        var ground = worldData.Map(bot.SceneEntry)?.Grounded(new MapPoint(x, y, z, face)) ?? new MapPoint(x, y, z, face);
        mind.Cursor = (ground.X, ground.Y, ground.Z);
        var walk = new WalkReq
        {
            Pos = new Vec3 { X = ground.X, Y = ground.Y, Z = ground.Z },
            Dir = face, Face = face, BStop = done, SpeedRate = done ? 0 : 1,
        };
        long generation = mind.Generation;
        loop.PostOwned(bot, async () =>
        {
            await roleSessions.WalkAsync(bot, walk);
            // Refused (the walk check kept the old position): give up this path.
            if (mind.Generation == generation && mind.State == BotMind.Phase.Walking && !Same(bot.Position, walk.Pos))
            {
                mind.Generation++;
                Wait(mind, TickNow, 2, 6);
            }
        }, "bot walk");
        if (done) Arrived(bot, mind, now); // after its last step is queued: a turn to the NPC comes after it
    }

    /// <summary>Ends a walk where the bot stands (bStop), as a client does when it stops.</summary>
    private void Halt(GameSession bot)
    {
        var at = bot.Position.Clone();
        var stop = new WalkReq { Pos = at, Dir = bot.Face, Face = bot.Face, BStop = true, SpeedRate = 0 };
        loop.PostOwned(bot, () => roleSessions.WalkAsync(bot, stop), "bot halt");
    }

    private void Turn(GameSession bot)
    {
        float face = (float)(Random.Shared.NextDouble() * 360 - 180);
        loop.PostOwned(bot, () => { bot.Face = face; return services.Aoi.TurnAsync(bot, face); }, "bot turn");
    }

    /// <summary>A solo emote's two-step start (prepare, then play), under the bot's own role: no Realm reservation.</summary>
    private void Emote(GameSession bot, int emojiId) => loop.PostOwned(bot, async () =>
    {
        var request = new EmojiStartPlayReq { EmojiId = emojiId };
        await services.Emoji.StartAsync(bot, request);
        await services.Emoji.StartAsync(bot, request);
    }, "bot emote");

    private static bool Same(Vec3 a, Vec3 b) => MathF.Abs(a.X - b.X) < 0.01f && MathF.Abs(a.Z - b.Z) < 0.01f;

    /// <summary>
    /// What one loop keeps for its bots: where a budget cut stopped, its fighters, scratch lists, and the awake state of the
    /// maps it runs. Loop-owned.
    /// </summary>
    private sealed class Pass
    {
        /// <summary>Where the next tick's walk over the loop's sessions starts: after the last bot a budget cut reached.</summary>
        internal int Resume;
        /// <summary>The loop's latest tick time and count of its turns (when the fight pass and the prune run).</summary>
        internal TimeSpan Now;
        internal long Turn;
        internal readonly HashSet<GameSession> Fighters = [];
        internal readonly List<GameSession> FightList = [];
        internal readonly List<WorldUnit> Near = [];
        /// <summary>Per map: until when it stays awake without a real player on it.</summary>
        internal readonly Dictionary<long, TimeSpan> AwakeUntil = [];
        internal readonly Dictionary<long, bool> AwakeThisTick = [];
        /// <summary>Maps being woken now.</summary>
        internal readonly HashSet<long> Waking = [];
    }
}

/// <summary>One bot's idle state (loop-owned).</summary>
internal sealed class BotMind
{
    /// <summary>Asleep: its map has no real player; it does nothing until the map wakes.</summary>
    internal enum Phase { Asleep, Waiting, Planning, Walking, Fighting, Reviving }

    internal Phase State { get; set; }
    /// <summary>A town bot's place (<see cref="BotTown"/>) and the one it came from; -1: none yet.</summary>
    internal int Place { get; set; } = -1;
    internal int Previous { get; set; } = -1;
    /// <summary>Staged sitting at a wake; a staged farmer's first cast waits for this time.</summary>
    internal bool Sit { get; set; }
    internal TimeSpan CastAt { get; set; }
    /// <summary>The wheel slot the auto battle's turn resumes at (BotSkills.Next).</summary>
    internal int SkillSlot { get; set; }
    /// <summary>The target's HP when the fight last made progress (<see cref="FightSince"/>); 0: not read yet.</summary>
    internal long TargetHp { get; set; }

    /// <summary>Takes a plan made on a scratch mind (a wake's staging): everything but its own generation, which moves on.</summary>
    internal void Adopt(BotMind plan)
    {
        Generation++;
        (State, Until, Anchor, Path, Next, Cursor, LastStep) = (plan.State, plan.Until, plan.Anchor, plan.Path, plan.Next, plan.Cursor, plan.LastStep);
        (Target, Locked, FightSince, NextBreak, Reanchor) = (plan.Target, plan.Locked, plan.FightSince, plan.NextBreak, plan.Reanchor);
        TargetHp = plan.TargetHp;
        (Place, Previous, Sit, CastAt) = (plan.Place, plan.Previous, plan.Sit, plan.CastAt);
    }
    internal TimeSpan Until { get; set; }
    internal Vec3? Anchor { get; set; }
    internal List<(float X, float Y, float Z)>? Path { get; set; }
    internal int Next { get; set; }
    /// <summary>Where the previous step ended: the next one starts there even if that walk is still queued.</summary>
    internal (float X, float Y, float Z) Cursor { get; set; }
    internal TimeSpan LastStep { get; set; }
    /// <summary>Bumped by each new path or giving up: a late path result or walk answer of an older plan is ignored.</summary>
    internal long Generation { get; set; }
    /// <summary>The last tick slot of the bot's turn (<see cref="SessionPhases.Due"/>); kept across a wake's adoption.</summary>
    internal long DecidedSlot = long.MinValue;
    /// <summary>A farmer's monster (BotBrain.Farming), the uid it last locked, and since when it fights it.</summary>
    internal MonsterUnit? Target { get; set; }
    internal long Locked { get; set; }
    internal TimeSpan FightSince { get; set; }
    /// <summary>When a farmer next takes a break; whether it takes its anchor anew (after a revive moved it).</summary>
    internal TimeSpan NextBreak { get; set; }
    internal bool Reanchor { get; set; }
}
