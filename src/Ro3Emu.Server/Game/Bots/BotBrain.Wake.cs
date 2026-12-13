using Romsg;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// A map waking for a player. Its sleeping bots are not started where they fell asleep: nobody has seen the map for a
/// while, so each gets the state and place it could have reached in the meantime (some walking between places, some at
/// a Kafra or NPC, some sitting; farmers in a fight, on their way to a monster or resting), set before the player's client
/// is told to load the map. The player's first view is a town or field in motion (inferred: time passed off-screen).
/// </summary>
internal sealed partial class BotBrain
{
    /// <summary>
    /// A real player starts entering <paramref name="worldScene"/> (SceneService.PlayerEntering, before his client loads it):
    /// every sleeping bot of the map takes a new state and place now, then the map stays awake.
    /// </summary>
    internal async Task WakeAsync(long worldScene)
    {
        var pass = OfMap(worldScene);
        if (director.Stopping || !pass.Waking.Add(worldScene)) return; // bots on their way out; a wake of this map running
        try
        {
            // Each bot's new state is planned on a scratch mind: its own stays asleep (and untouched by ticks) until it
            // is in its new place, and the map counts as awake only then.
            var plans = new List<(Restage Move, BotMind Plan)>();
            var claimed = new HashSet<MonsterUnit>();
            foreach (var bot in director.Online.ToArray())
            {
                if (!OnMap(bot, worldScene) || bot.GetSlot(Mind) is not { State: BotMind.Phase.Asleep } mind) continue;
                mind.Anchor ??= bot.Position.Clone();
                var plan = new BotMind { Anchor = mind.Anchor, NextBreak = mind.NextBreak };
                if (!bot.Dead && Stage(bot, plan, claimed) is { } move) plans.Add((move, plan));
            }
            var placed = await services.Aoi.RestageUnobservedAsync(worldScene, [.. plans.Select(p => p.Move)]);
            if (director.Stopping) return;
            pass.AwakeUntil[worldScene] = TickNow + WakeHold;
            pass.AwakeThisTick.Remove(worldScene);
            var settled = Settle(worldScene, plans, placed);
            foreach (var bot in settled) await SettleAsync(bot);
        }
        finally { pass.Waking.Remove(worldScene); }
    }

    private static bool OnMap(GameSession bot, long worldScene) => bot.Role != null && !bot.SceneLoading && bot.WorldScene == worldScene;

    /// <summary>On the loop, without an await: placed bots take their planned state, every other sleeping bot wakes as usual.</summary>
    private List<GameSession> Settle(long worldScene, List<(Restage Move, BotMind Plan)> plans, HashSet<GameSession> placed)
    {
        var byBot = plans.ToDictionary(p => p.Move.Session, p => p.Plan);
        var settled = new List<GameSession>();
        foreach (var bot in director.Online.ToArray())
        {
            if (!OnMap(bot, worldScene) || bot.GetSlot(Mind) is not { State: BotMind.Phase.Asleep } mind) continue;
            if (placed.Contains(bot) && byBot.TryGetValue(bot, out var plan))
            {
                mind.Adopt(plan);
                if (bot.Role is { } role) accounts.MarkBotAwake(role.Id);
                settled.Add(bot);
            }
            else Rouse(bot, mind, TickNow);
        }
        return settled;
    }

    /// <summary>
    /// A bot placed by the wake: its emote matching its state, a farmer on auto battle. Runs inside the entering player's
    /// scope: the emote calls take no owner reservation and write nothing for a bot (EmojiService.QuestAsync skips bots);
    /// anything here that would take one must go through <see cref="Send"/> instead.
    /// </summary>
    private async Task SettleAsync(GameSession bot)
    {
        if (bot.GetSlot(Mind) is not { } mind || !bot.IsBot || bot.Role == null) return;
        bool meditating = bot.Social.Emote?.EmojiId == Meditate;
        if (bot.Social.Emote != null && !meditating) await services.Emoji.EndAsync(bot);
        if (mind.Sit && !meditating)
        {
            var request = new EmojiStartPlayReq { EmojiId = Meditate };
            await services.Emoji.StartAsync(bot, request); // prepare, then play: in the player's first view already
            await services.Emoji.StartAsync(bot, request);
        }
        else if (!mind.Sit && meditating) await services.Emoji.EndAsync(bot);
        if (Farms(bot) && !bot.Combat.AutoBattle) Send(bot, WildAfkService.SetAutoBattle, new SetAutoBattleReq { IsAutoBattle = true });
    }

    private Restage? Stage(GameSession bot, BotMind mind, HashSet<MonsterUnit> claimed)
    {
        mind.Sit = false;
        if (Farms(bot)) return StageFarmer(bot, mind, claimed);
        return Town(bot) is { Places.Count: > 1 } town ? StageTown(bot, mind, town) : null;
    }

    private Restage? StageTown(GameSession bot, BotMind mind, BotTown town)
    {
        var persona = Persona(bot);
        int place = WeightedPlace(town);
        if (persona == Habit.Afk || Random.Shared.NextDouble() >= 0.35) return StageAtPlace(bot, mind, town, place, persona);
        mind.Place = place;
        int next = PickNext(town, mind);
        if (town.Path(place, next) is not { Count: > 0 } cached) return StageAtPlace(bot, mind, town, place, persona);
        var from = town.Places[place];
        var path = Laned(bot, cached, town.Places[next], (from.X, from.Z));
        // Somewhere along the walk: a waypoint and a point on the leg before it.
        int i = Random.Shared.Next(path.Count);
        var (ax, ay, az) = i == 0 ? (from.X, from.Y, from.Z) : path[i - 1];
        var (bx, by, bz) = path[i];
        float t = (float)Random.Shared.NextDouble();
        var ground = worldData.Map(bot.SceneEntry)?.Grounded(new MapPoint(ax + (bx - ax) * t, ay + (by - ay) * t, az + (bz - az) * t, 0));
        if (ground is not { } point || worldData.Map(bot.SceneEntry)?.Nav is not { } nav || !nav.IsWalkable(point.X, point.Y, point.Z))
            return StageAtPlace(bot, mind, town, place, persona);
        float x = point.X, y = point.Y, z = point.Z;
        float face = Heading(x, z, bx, bz, bot.Face);
        mind.Generation++;
        mind.Previous = place;
        mind.Place = next;
        mind.Path = path;
        mind.Next = i;
        mind.Cursor = (x, y, z);
        mind.LastStep = TickNow;
        mind.State = BotMind.Phase.Walking;
        return new Restage(bot, new MapPoint(x, y, z, face), face);
    }

    private Restage StageAtPlace(GameSession bot, BotMind mind, BotTown town, int place, Habit persona)
    {
        var spot = town.Places[place];
        var (x, y, z) = Arrival(bot, spot);
        float face = spot.Kind == BotTown.Kind.Portal ? bot.Face : Heading(x, z, spot.FaceX, spot.FaceZ, bot.Face);
        mind.Generation++;
        mind.Place = place;
        mind.Previous = -1;
        mind.Cursor = (x, y, z);
        mind.Sit = spot.Kind == BotTown.Kind.Hub && Random.Shared.NextDouble() < (persona == Habit.Sitter ? 0.5 : 0.08);
        // Part-way through its stay: the waits still to run, not all from their start (inferred).
        if (persona == Habit.Afk) Wait(mind, TickNow, 60, 2400);
        else if (mind.Sit) Wait(mind, TickNow, 20, 300);
        else Wait(mind, TickNow, 0, spot.Kind == BotTown.Kind.Hub ? 120 : 30);
        return new Restage(bot, new MapPoint(x, y, z, face), null);
    }

    /// <summary>Farmers: about half in a fight with their own monster, a third on the way to one, the rest resting (inferred).</summary>
    private Restage? StageFarmer(GameSession bot, BotMind mind, HashSet<MonsterUnit> claimed)
    {
        mind.NextBreak = TickNow + TimeSpan.FromMinutes(10 + Random.Shared.NextDouble() * 15);
        double roll = Random.Shared.NextDouble();
        if (roll >= 0.9) return StageResting(bot, mind);
        if (FreeMonster(bot, mind, claimed) is not { } monster) return null;
        bool fighting = roll < 0.55;
        float distance = fighting ? (AttackRange(bot) + monster.Template.DamageRadius) * 0.8f : 5f + (float)Random.Shared.NextDouble() * 4f;
        if (Beside(bot, monster, distance) is not { } spot) return null;
        var (x, y, z) = spot;
        claimed.Add(monster);
        float face = Heading(x, z, monster.X, monster.Z, bot.Face);
        mind.Generation++;
        mind.Target = monster;
        mind.FightSince = TickNow;
        if (fighting)
        {
            mind.State = BotMind.Phase.Fighting;
            mind.CastAt = TickNow + TimeSpan.FromMilliseconds(Random.Shared.Next(1500)); // swings out of step with each other
            return new Restage(bot, new MapPoint(x, y, z, face), null);
        }
        mind.Path = [(monster.X, monster.Y, monster.Z)];
        mind.Next = 0;
        mind.Cursor = (x, y, z);
        mind.LastStep = TickNow;
        mind.State = BotMind.Phase.Walking;
        return new Restage(bot, new MapPoint(x, y, z, face), face);
    }

    /// <summary>A walkable spot <paramref name="distance"/> from the monster with a straight walk to it: a few angles tried.</summary>
    private (float X, float Y, float Z)? Beside(GameSession bot, MonsterUnit monster, float distance)
    {
        if (worldData.Map(bot.SceneEntry)?.Nav is not { } nav) return null;
        float start = (float)(Random.Shared.NextDouble() * Math.Tau);
        for (int i = 0; i < 6; i++)
        {
            float angle = start + i * MathF.Tau / 6;
            float x = monster.X + MathF.Sin(angle) * distance, z = monster.Z + MathF.Cos(angle) * distance;
            if (nav.WalkHeight(x, z, monster.Y) is { } y && nav.CanWalk(x, y, z, monster.X, monster.Z)) return (x, y, z);
        }
        return null;
    }

    private Restage? StageResting(GameSession bot, BotMind mind)
    {
        if ((bot.StatusBits & CombatService.FightBit) != 0) return null; // the emote is refused in combat
        var map = worldData.Map(bot.SceneEntry);
        float angle = (float)(Random.Shared.NextDouble() * Math.Tau), r = (float)Random.Shared.NextDouble() * 6f;
        var spot = new MapPoint(mind.Anchor!.X + MathF.Sin(angle) * r, mind.Anchor.Y, mind.Anchor.Z + MathF.Cos(angle) * r, bot.Face);
        var at = map?.Standable(spot) ?? spot;
        if (map?.Nav is not { } nav || !nav.IsWalkable(at.X, at.Y, at.Z)) return null;
        mind.Sit = true;
        mind.Cursor = (at.X, at.Y, at.Z);
        Wait(mind, TickNow, 20, 90);
        return new Restage(bot, at, null);
    }

    /// <summary>A live monster round the farmer's anchor that no other farmer of this wake took.</summary>
    private MonsterUnit? FreeMonster(GameSession bot, BotMind mind, HashSet<MonsterUnit> claimed)
    {
        Here.Near.Clear();
        var anchor = mind.Anchor!;
        services.Aoi.TryMap(bot.WorldScene)?.CollectNear(anchor.X, anchor.Z, ChaseArea, Here.Near);
        MonsterUnit? best = null;
        float least = float.MaxValue;
        foreach (var unit in Here.Near)
        {
            if (unit is not MonsterUnit m || claimed.Contains(m) || !Huntable(bot, m) || !Alive(bot, m) || !InChaseArea(mind, m)
                || !services.Combat.CanHitMonster(bot, m)) continue;
            float d = Distance(m.X, m.Z, anchor.X, anchor.Z) + Remoteness(bot, m) + (float)Random.Shared.NextDouble() * 10f;
            if (d < least) (best, least) = (m, d);
        }
        Here.Near.Clear();
        return best;
    }

    /// <summary>A place drawn by kind over the whole town: most bots at its hubs.</summary>
    private static int WeightedPlace(BotTown town)
    {
        double total = 0;
        foreach (var place in town.Places) total += Weight(place.Kind, back: false);
        double roll = Random.Shared.NextDouble() * total;
        for (int i = 0; i < town.Places.Count; i++)
        {
            roll -= Weight(town.Places[i].Kind, back: false);
            if (roll <= 0) return i;
        }
        return town.Places.Count - 1;
    }

    private static float Heading(float x, float z, float tx, float tz, float otherwise) =>
        MathF.Abs(tx - x) + MathF.Abs(tz - z) < 0.01f ? otherwise : MathF.Atan2(tx - x, tz - z) * 180f / MathF.PI;

    /// <summary>
    /// A bot done logging in (BotDirector put it online) gets its mind: from now on the ticks decide for it. On a map a
    /// player is on it starts at once, where it is (the player sees it arrive).
    /// </summary>
    internal void Joined(GameSession bot)
    {
        if (bot.Role == null) return;
        var mind = bot.GetOrCreateSlot(Mind);
        if (!Awake(bot.WorldScene)) return;
        mind.Anchor ??= bot.Position.Clone();
        if (mind.State == BotMind.Phase.Asleep) Rouse(bot, mind, TickNow);
    }
}
