using Romsg;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// Town life: a bot goes from place to place of its town (<see cref="BotTowns"/>), stays a while at the Kafra or an NPC
/// facing it, passes portals by, sits in a group now and then; some stand AFK for a long time. Every share and duration
/// here is ours (inferred).
/// </summary>
internal sealed partial class BotBrain
{
    /// <summary>Lanes either side of a path's centre line, so bots on the same walk do not tread one line (inferred).</summary>
    private const float MaxLane = 1.5f;
    /// <summary>How far round a hub's stand point bots stop and sit (inferred).</summary>
    private const float ArcNear = 1.5f, ArcFar = 4f;
    /// <summary>A bot farther than this from its place takes a searched path, not the town's cached one.</summary>
    private const float OffPlace = 5f;

    private BotTown? Town(GameSession bot) => fields.Contains(bot.SceneEntry) ? null : towns.Built(bot.SceneEntry);

    /// <summary>The next thing a town bot does once its wait at a place ran out.</summary>
    private void TownChoose(GameSession bot, BotMind mind, BotTown town, TimeSpan now)
    {
        EndEmote(bot);
        if (mind.Place < 0 || Far(bot, town.Places[mind.Place]))
        {
            mind.Place = Nearest(town, bot.Position.X, bot.Position.Z);
            if (Far(bot, town.Places[mind.Place])) { WalkToPlace(bot, mind, town, mind.Place, now); return; }
        }
        // Now and then it stays where it is a little longer, turning to the NPC again (inferred).
        if (_random.NextDouble() < 0.2) { StayAt(bot, mind, town, now); return; }
        int next = PickNext(town, mind);
        if (town.Path(mind.Place, next) is not { } path) { WalkToPlace(bot, mind, town, next, now); return; }
        mind.Previous = mind.Place;
        mind.Place = next;
        var from = town.Places[mind.Previous];
        Follow(bot, mind, Laned(bot, path, town.Places[next], (from.X, from.Z)), now);
    }

    /// <summary>A neighbour by its kind: hubs far more often than streets, portals now and then, not straight back.</summary>
    private int PickNext(BotTown town, BotMind mind)
    {
        var next = town.Next(mind.Place);
        if (next.Count == 0) return mind.Place;
        double total = 0;
        foreach (int place in next) total += Weight(town.Places[place].Kind, place == mind.Previous);
        double roll = _random.NextDouble() * total;
        foreach (int place in next)
        {
            roll -= Weight(town.Places[place].Kind, place == mind.Previous);
            if (roll <= 0) return place;
        }
        return next[^1];
    }

    private static double Weight(BotTown.Kind kind, bool back) => (kind switch
    {
        BotTown.Kind.Hub => 7.0,
        BotTown.Kind.Street => 2.2,
        _ => 0.8,
    }) * (back ? 0.25 : 1);

    /// <summary>A walk ended: a farmer looks again at once, a town bot stays at its place, any other bot waits.</summary>
    private void Arrived(GameSession bot, BotMind mind, TimeSpan now)
    {
        if (Farms(bot)) Wait(mind, now, 0, 1);
        else if (Town(bot) is { } town && mind.Place >= 0 && mind.Place < town.Places.Count) StayAt(bot, mind, town, now);
        else Wait(mind, now, 3, 15);
    }

    /// <summary>Arrived at its place: it faces the NPC and stays as long as the place and its habits say.</summary>
    private void StayAt(GameSession bot, BotMind mind, BotTown town, TimeSpan now)
    {
        var place = town.Places[mind.Place];
        var persona = Persona(bot);
        if (place.Kind != BotTown.Kind.Portal && persona != Habit.Afk) FaceToward(bot, mind, place.FaceX, place.FaceZ, 15f);
        if (persona == Habit.Afk && place.Kind != BotTown.Kind.Portal) { Wait(mind, now, 600, 2400); return; }
        if (persona == Habit.Sitter && place.Kind == BotTown.Kind.Hub && _random.NextDouble() < 0.5)
        {
            Emote(bot, Meditate);
            Wait(mind, now, 60, 300);
            return;
        }
        switch (place.Kind)
        {
            case BotTown.Kind.Hub: Wait(mind, now, 20, 180); break;
            case BotTown.Kind.Street: Wait(mind, now, 8, 45); break;
            default: Wait(mind, now, 1, 4); break;
        }
    }

    /// <summary>A walk along a cached path from the bot's place (no search on the loop or off it).</summary>
    private void Follow(GameSession bot, BotMind mind, List<(float X, float Y, float Z)> path, TimeSpan now)
    {
        mind.Generation++;
        mind.Path = path;
        mind.Next = 0;
        mind.Cursor = (bot.Position.X, bot.Position.Y, bot.Position.Z);
        mind.LastStep = now;
        mind.State = BotMind.Phase.Walking;
    }

    /// <summary>A bot away from the town's places walks to one by a searched path.</summary>
    private void WalkToPlace(GameSession bot, BotMind mind, BotTown town, int place, TimeSpan now)
    {
        mind.Previous = mind.Place;
        mind.Place = place;
        var at = Arrival(bot, town.Places[place]);
        StartPathTo(bot, mind, now, at.X, at.Z);
    }

    /// <summary>The path moved sideways by the bot's own lane where the ground allows, ending at its own spot round the place.</summary>
    private List<(float X, float Y, float Z)> Laned(GameSession bot, List<(float X, float Y, float Z)> path, BotTown.Landmark place,
        (float X, float Z) start)
    {
        var nav = worldData.Map(bot.SceneEntry)?.Nav;
        float lane = Lane(bot);
        var laned = new List<(float X, float Y, float Z)>(path.Count);
        var (px, pz) = start;
        for (int i = 0; i < path.Count - 1; i++)
        {
            var (x, y, z) = path[i];
            float dx = x - px, dz = z - pz, len = MathF.Sqrt(dx * dx + dz * dz);
            (px, pz) = (x, z);
            if (len < 0.01f || nav == null) { laned.Add(path[i]); continue; }
            float ox = x - dz / len * lane, oz = z + dx / len * lane;
            laned.Add(nav.IsWalkable(ox, y, oz) ? (ox, y, oz) : path[i]);
        }
        laned.Add(Arrival(bot, place));
        return laned;
    }

    /// <summary>Where on the arc round a hub (or at a street place or portal) this bot stops.</summary>
    private (float X, float Y, float Z) Arrival(GameSession bot, BotTown.Landmark place)
    {
        if (place.Kind == BotTown.Kind.Portal) return (place.X, place.Y, place.Z);
        float angle = (float)(_random.NextDouble() * Math.Tau);
        float radius = ArcNear + (float)_random.NextDouble() * (place.Kind == BotTown.Kind.Hub ? ArcFar - ArcNear : 1f);
        var map = worldData.Map(bot.SceneEntry);
        var spot = new MapPoint(place.X + MathF.Sin(angle) * radius, place.Y, place.Z + MathF.Cos(angle) * radius, 0);
        var at = map?.Standable(spot) ?? spot;
        return map?.Nav is { } nav && nav.IsWalkable(at.X, at.Y, at.Z) ? (at.X, at.Y, at.Z) : (place.X, place.Y, place.Z);
    }

    /// <summary>Turns to (x, z) from where its walk ends (its queued last step), give or take <paramref name="jitter"/> degrees.</summary>
    private void FaceToward(GameSession bot, BotMind mind, float x, float z, float jitter)
    {
        float dx = x - mind.Cursor.X, dz = z - mind.Cursor.Z;
        if (dx * dx + dz * dz < 0.01f) return;
        float face = MathF.Atan2(dx, dz) * 180f / MathF.PI + (float)(_random.NextDouble() * 2 - 1) * jitter;
        loop.PostOwned(bot, () => { bot.Face = face; return services.Aoi.TurnAsync(bot, face); }, "bot face");
    }

    private static bool Far(GameSession bot, BotTown.Landmark place) =>
        BotTowns.Distance(bot.Position.X, bot.Position.Z, place.X, place.Z) > OffPlace;

    private static int Nearest(BotTown town, float x, float z)
    {
        int best = 0;
        float least = float.MaxValue;
        for (int i = 0; i < town.Places.Count; i++)
        {
            float d = BotTowns.Distance(x, z, town.Places[i].X, town.Places[i].Z);
            if (d < least) (best, least) = (i, d);
        }
        return best;
    }

    /// <summary>A bot's lasting habits: most come and go, some sit in groups, some stand AFK for long (inferred shares).</summary>
    internal enum Habit { Wanderer, Sitter, Afk }

    private static Habit Persona(GameSession bot) => Mix(bot, 0x68E31DA4) switch
    {
        < 12 => Habit.Afk,
        < 27 => Habit.Sitter,
        _ => Habit.Wanderer,
    };

    private static float Lane(GameSession bot) => (Mix(bot, 0x1B56C4E9) / 100f * 2 - 1) * MaxLane;

    /// <summary>A fixed number 0-99 per bot and purpose (its role id mixed; System.HashCode differs between processes).</summary>
    private static int Mix(GameSession bot, int salt) =>
        (int)(unchecked((ulong)(bot.Role?.Id ?? 0) * 0x9E3779B97F4A7C15UL ^ (ulong)salt) % 100);
}
