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
        if (director.Stopping) return; // bots on their way out are not woken
        _awakeUntil[worldScene] = _now + WakeHold;
        _awakeThisTick.Remove(worldScene);
        var moves = new List<Restage>();
        var claimed = new HashSet<MonsterUnit>();
        foreach (var bot in director.Online.ToArray())
        {
            if (bot.Role == null || bot.SceneLoading || bot.WorldScene != worldScene) continue;
            var mind = bot.GetOrCreateSlot(Mind);
            mind.Anchor ??= bot.Position.Clone();
            if (mind.State != BotMind.Phase.Asleep) continue;
            if (!bot.Dead && Stage(bot, mind, claimed) is { } move) moves.Add(move);
            else Rouse(bot, mind, _now);
        }
        var placed = await services.Aoi.RestageUnobservedAsync(worldScene, moves);
        foreach (var move in moves)
        {
            var bot = move.Session;
            if (bot.GetSlot(Mind) is not { } mind) continue;
            if (placed.Contains(bot)) await SettleAsync(bot, mind);
            else { mind.Generation++; mind.State = BotMind.Phase.Asleep; Rouse(bot, mind, _now); }
        }
    }

    /// <summary>A bot placed by the wake: awake, its emote matching its state, a farmer on auto battle.</summary>
    private async Task SettleAsync(GameSession bot, BotMind mind)
    {
        if (bot.Role is { } role) accounts.MarkBotAwake(role.Id);
        bool meditating = bot.Social.Emote != null;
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
        if (persona == Habit.Afk || _random.NextDouble() >= 0.35) return StageAtPlace(bot, mind, town, place, persona);
        mind.Place = place;
        int next = PickNext(town, mind);
        if (town.Path(place, next) is not { Count: > 0 } cached) return StageAtPlace(bot, mind, town, place, persona);
        var from = town.Places[place];
        var path = Laned(bot, cached, town.Places[next], (from.X, from.Z));
        // Somewhere along the walk: a waypoint and a point on the leg before it.
        int i = _random.Next(path.Count);
        var (ax, ay, az) = i == 0 ? (from.X, from.Y, from.Z) : path[i - 1];
        var (bx, by, bz) = path[i];
        float t = (float)_random.NextDouble();
        float x = ax + (bx - ax) * t, y = ay + (by - ay) * t, z = az + (bz - az) * t;
        float face = Heading(x, z, bx, bz, bot.Face);
        mind.Generation++;
        mind.Previous = place;
        mind.Place = next;
        mind.Path = path;
        mind.Next = i;
        mind.Cursor = (x, y, z);
        mind.LastStep = _now;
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
        mind.Sit = spot.Kind == BotTown.Kind.Hub && _random.NextDouble() < (persona == Habit.Sitter ? 0.5 : 0.08);
        // Part-way through its stay: the waits still to run, not all from their start (inferred).
        if (persona == Habit.Afk) Wait(mind, _now, 60, 2400);
        else if (mind.Sit) Wait(mind, _now, 20, 300);
        else Wait(mind, _now, 0, spot.Kind == BotTown.Kind.Hub ? 120 : 30);
        return new Restage(bot, new MapPoint(x, y, z, face), null);
    }

    /// <summary>Farmers: about half in a fight with their own monster, a third on the way to one, the rest resting (inferred).</summary>
    private Restage? StageFarmer(GameSession bot, BotMind mind, HashSet<MonsterUnit> claimed)
    {
        mind.NextBreak = _now + TimeSpan.FromMinutes(10 + _random.NextDouble() * 15);
        double roll = _random.NextDouble();
        if (roll >= 0.9) return StageResting(bot, mind);
        if (FreeMonster(bot, mind, claimed) is not { } monster) return null;
        var nav = worldData.Map(bot.SceneEntry)?.Nav;
        float angle = (float)(_random.NextDouble() * Math.Tau);
        bool fighting = roll < 0.55;
        float distance = fighting ? (AttackRange(bot) + monster.Template.DamageRadius) * 0.8f : 5f + (float)_random.NextDouble() * 4f;
        float x = monster.X + MathF.Sin(angle) * distance, z = monster.Z + MathF.Cos(angle) * distance;
        if (nav?.WalkHeight(x, z, monster.Y) is not { } y || !nav.CanWalk(x, y, z, monster.X, monster.Z)) return null;
        claimed.Add(monster);
        float face = Heading(x, z, monster.X, monster.Z, bot.Face);
        mind.Generation++;
        mind.Target = monster;
        mind.FightSince = _now;
        if (fighting)
        {
            mind.State = BotMind.Phase.Fighting;
            mind.CastAt = _now + TimeSpan.FromMilliseconds(_random.Next(1500)); // swings out of step with each other
            return new Restage(bot, new MapPoint(x, y, z, face), null);
        }
        mind.Path = [(monster.X, monster.Y, monster.Z)];
        mind.Next = 0;
        mind.Cursor = (x, y, z);
        mind.LastStep = _now;
        mind.State = BotMind.Phase.Walking;
        return new Restage(bot, new MapPoint(x, y, z, face), face);
    }

    private Restage? StageResting(GameSession bot, BotMind mind)
    {
        var map = worldData.Map(bot.SceneEntry);
        float angle = (float)(_random.NextDouble() * Math.Tau), r = (float)_random.NextDouble() * 6f;
        var spot = new MapPoint(mind.Anchor!.X + MathF.Sin(angle) * r, mind.Anchor.Y, mind.Anchor.Z + MathF.Cos(angle) * r, bot.Face);
        var at = map?.Standable(spot) ?? spot;
        if (map?.Nav is not { } nav || !nav.IsWalkable(at.X, at.Y, at.Z)) return null;
        mind.Generation++;
        mind.Sit = true;
        Wait(mind, _now, 20, 90);
        return new Restage(bot, at, null);
    }

    /// <summary>A live monster round the farmer's anchor that no other farmer of this wake took.</summary>
    private MonsterUnit? FreeMonster(GameSession bot, BotMind mind, HashSet<MonsterUnit> claimed)
    {
        _near.Clear();
        services.Aoi.Map(bot.WorldScene).CollectNear(mind.Anchor!.X, mind.Anchor.Z, ChaseArea, _near);
        MonsterUnit? best = null;
        float least = float.MaxValue;
        foreach (var unit in _near)
        {
            if (unit is not MonsterUnit m || claimed.Contains(m) || !Alive(bot, m) || !services.Combat.CanHitMonster(bot, m)) continue;
            float d = Distance(m.X, m.Z, mind.Anchor.X, mind.Anchor.Z) + (float)_random.NextDouble() * 10f;
            if (d < least) (best, least) = (m, d);
        }
        _near.Clear();
        return best;
    }

    /// <summary>A place drawn by kind over the whole town: most bots at its hubs.</summary>
    private int WeightedPlace(BotTown town)
    {
        double total = 0;
        foreach (var place in town.Places) total += Weight(place.Kind, back: false);
        double roll = _random.NextDouble() * total;
        for (int i = 0; i < town.Places.Count; i++)
        {
            roll -= Weight(town.Places[i].Kind, back: false);
            if (roll <= 0) return i;
        }
        return town.Places.Count - 1;
    }

    private static float Heading(float x, float z, float tx, float tz, float otherwise) =>
        MathF.Abs(tx - x) + MathF.Abs(tz - z) < 0.01f ? otherwise : MathF.Atan2(tx - x, tz - z) * 180f / MathF.PI;

    /// <summary>A bot that logs in on a map a player is on starts at once, where it is (the player sees it arrive).</summary>
    internal void Joined(GameSession bot)
    {
        if (bot.Role == null || !Awake(bot.WorldScene)) return;
        var mind = bot.GetOrCreateSlot(Mind);
        mind.Anchor ??= bot.Position.Clone();
        if (mind.State == BotMind.Phase.Asleep) Rouse(bot, mind, _now);
    }
}
