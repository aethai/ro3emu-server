using System.Diagnostics;
using Romsg;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// The idle life of the in-process players (Ro3Emu:SoloWorld): they walk around their town, stand, turn, meditate and
/// play an emote. Not the original game's: every rate and duration here is ours (inferred). A step goes through
/// RoleSessionService.WalkAsync under the bot's own role, so the walk check and the AOI treat it as a client's walk.
/// </summary>
internal sealed partial class BotBrain(BotDirector director, RoleSessionService roleSessions, EmojiService emoji, World world,
    WorldData worldData, GameLoop loop) : IGameTicker
{
    /// <summary>A bot decides about every 0.85 s: under the client's 1 s walk keep-alive, so viewers see a smooth walk.</summary>
    private const int Phases = 17;
    private const double TickBudgetMs = 2;
    private const float Roam = 25f, MaxStepSeconds = 1f;
    private const int MaxPathNodes = 4000, MaxPathsInFlight = 16;
    private const int Meditate = 10001;
    private static readonly int[] NoviceEmotes = [50001, 50002];

    private static readonly SessionSlot<BotMind> Mind = new(clearOnRoleReset: true);
    private readonly Random _random = new();
    private int _phase, _pathsInFlight;
    /// <summary>The latest tick's time: what a path or walk answer posted back to the loop measures against.</summary>
    private TimeSpan _now;

    public void Tick(GameTime time)
    {
        _now = time.Now;
        if (director.Stopping) return;
        var bots = director.Online;
        int phase = _phase++ % Phases;
        long started = Stopwatch.GetTimestamp();
        for (int i = phase; i < bots.Count; i += Phases)
        {
            Decide(bots[i], time.Now);
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > TickBudgetMs) break; // the rest waits a round
        }
    }

    private void Decide(GameSession bot, TimeSpan now)
    {
        if (bot.Role == null || bot.SceneLoading) return;
        var mind = bot.GetOrCreateSlot(Mind);
        mind.Anchor ??= bot.Position.Clone();
        switch (mind.State)
        {
            case BotMind.Phase.Walking: Step(bot, mind, now); break;
            case BotMind.Phase.Waiting when now >= mind.Until: Choose(bot, mind, now); break;
        }
    }

    private void Choose(GameSession bot, BotMind mind, TimeSpan now)
    {
        double roll = _random.NextDouble();
        if (roll < 0.55) { StartPath(bot, mind, now); return; }
        if (roll < 0.85) { Turn(bot); Wait(mind, now, 3, 15); return; }
        if (roll < 0.95) { Emote(bot, Meditate); Wait(mind, now, 20, 60); return; }
        Emote(bot, NoviceEmotes[_random.Next(NoviceEmotes.Length)]);
        Wait(mind, now, 4, 10);
    }

    private void Wait(BotMind mind, TimeSpan now, int minSeconds, int maxSeconds)
    {
        mind.State = BotMind.Phase.Waiting;
        mind.Until = now + TimeSpan.FromSeconds(minSeconds + _random.NextDouble() * (maxSeconds - minSeconds));
    }

    /// <summary>A path to a point near the town anchor, found off the loop on the map's immutable nav grid.</summary>
    private void StartPath(GameSession bot, BotMind mind, TimeSpan now)
    {
        var anchor = mind.Anchor!;
        if (worldData.Map(bot.SceneEntry)?.Nav is not { } nav || _pathsInFlight >= MaxPathsInFlight) { Wait(mind, now, 2, 6); return; }
        float tx = anchor.X + (float)(_random.NextDouble() * 2 - 1) * Roam, tz = anchor.Z + (float)(_random.NextDouble() * 2 - 1) * Roam;
        var from = bot.Position.Clone();
        long scene = bot.SceneEntry, generation = ++mind.Generation;
        mind.State = BotMind.Phase.Planning;
        _pathsInFlight++;
        _ = Task.Run(() => nav.FindPath(from.X, from.Y, from.Z, tx, tz, maxNodes: MaxPathNodes)).ContinueWith(found =>
        {
            try
            {
                loop.Post(() =>
                {
                    _pathsInFlight--;
                    if (mind.Generation != generation || mind.State != BotMind.Phase.Planning) return Task.CompletedTask;
                    var path = found.IsCompletedSuccessfully ? found.Result : null;
                    if (path is not { Count: > 1 } || director.Stopping || bot.SceneEntry != scene) Wait(mind, _now, 2, 6);
                    else { mind.Path = path; mind.Next = 1; mind.LastStep = _now; mind.State = BotMind.Phase.Walking; }
                    return Task.CompletedTask;
                });
            }
            catch (InvalidOperationException) { } // the loop no longer takes work: a stop
        }, TaskScheduler.Default);
    }

    /// <summary>Moves the bot along its path by what its speed covers since the last step, as one walk request.</summary>
    private void Step(GameSession bot, BotMind mind, TimeSpan now)
    {
        var path = mind.Path!;
        double seconds = Math.Min(MaxStepSeconds, (now - mind.LastStep).TotalSeconds);
        mind.LastStep = now;
        float budget = (float)(SceneService.WalkSpeed(bot) * seconds);
        var at = bot.Position;
        float x = at.X, y = at.Y, z = at.Z;
        while (budget > 0 && mind.Next < path.Count)
        {
            var (px, py, pz) = path[mind.Next];
            float dx = px - x, dz = pz - z, leg = MathF.Sqrt(dx * dx + dz * dz);
            if (leg <= budget) { x = px; y = py; z = pz; budget -= leg; mind.Next++; continue; }
            x += dx / leg * budget; z += dz / leg * budget; budget = 0;
        }
        bool done = mind.Next >= path.Count;
        float face = MathF.Atan2(x - at.X, z - at.Z) * 180f / MathF.PI;
        var ground = worldData.Map(bot.SceneEntry)?.Grounded(new MapPoint(x, y, z, face)) ?? new MapPoint(x, y, z, face);
        var walk = new WalkReq
        {
            Pos = new Vec3 { X = ground.X, Y = ground.Y, Z = ground.Z },
            Dir = face, Face = face, BStop = done, SpeedRate = done ? 0 : 1,
        };
        if (done) Wait(mind, now, 3, 15);
        long generation = mind.Generation;
        loop.PostOwned(bot, async () =>
        {
            await roleSessions.WalkAsync(bot, walk);
            // Refused (the walk check kept the old position): give up this path.
            if (mind.Generation == generation && mind.State == BotMind.Phase.Walking && !Same(bot.Position, walk.Pos))
                Wait(mind, _now, 2, 6);
        }, "bot walk");
    }

    private void Turn(GameSession bot)
    {
        float face = (float)(_random.NextDouble() * 360 - 180);
        loop.PostOwned(bot, () => { bot.Face = face; return world.TurnAsync(bot, face); }, "bot turn");
    }

    /// <summary>A solo emote's two-step start (prepare, then play), under the bot's own role: no Realm reservation.</summary>
    private void Emote(GameSession bot, int emojiId) => loop.PostOwned(bot, async () =>
    {
        var request = new EmojiStartPlayReq { EmojiId = emojiId };
        await emoji.StartAsync(bot, request);
        await emoji.StartAsync(bot, request);
    }, "bot emote");

    private static bool Same(Vec3 a, Vec3 b) => MathF.Abs(a.X - b.X) < 0.01f && MathF.Abs(a.Z - b.Z) < 0.01f;
}

/// <summary>One bot's idle state (loop-owned).</summary>
internal sealed class BotMind
{
    internal enum Phase { Waiting, Planning, Walking }

    internal Phase State { get; set; }
    internal TimeSpan Until { get; set; }
    internal Vec3? Anchor { get; set; }
    internal List<(float X, float Y, float Z)>? Path { get; set; }
    internal int Next { get; set; }
    internal TimeSpan LastStep { get; set; }
    /// <summary>Bumped by each new path: a late path result or walk answer of an older plan is ignored.</summary>
    internal long Generation { get; set; }
}
