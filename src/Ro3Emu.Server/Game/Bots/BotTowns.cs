using System.Collections.Concurrent;
using System.Text.Json;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// The places of a town players go to, and the walks between them: the born point, the Kafras, the NPCs a player is
/// meant to find, the portals. Built once per town off the loop (paths on the map's immutable nav grid) and read on the
/// loop afterwards. Our own model of where players stand (inferred); the NPCs and their stand points are the client's.
/// </summary>
internal sealed class BotTowns(WorldData world, GameData data)
{
    /// <summary>How the client marks an NPC players look for (NPCConfig _kShow: 2 on the map, 3 on the minimap).</summary>
    private const long ShownOnMap = 2, ShownOnMinimap = 3;
    /// <summary>The Adventurer's Guild trees stand ten in a row (NPCConfig _iNPCSubType 23): one or two are enough.</summary>
    private const long TreeSubType = 23;
    private const int MaxTrees = 2, Neighbours = 5, MinLandmarks = 6, MaxPathNodes = 6000;
    /// <summary>Landmarks of one kind this close are one place (inferred).</summary>
    private const float SamePlace = 6f, FrontOfNpc = 2f, SparseSpacing = 15f;

    private readonly ConcurrentDictionary<long, Lazy<BotTown?>> _towns = new();

    /// <summary>The town of <paramref name="scene"/>, built now if it was not (off the loop only: it searches paths).</summary>
    internal BotTown? Build(long scene) => _towns.GetOrAdd(scene, s => new Lazy<BotTown?>(() => Create(s))).Value;

    /// <summary>The town if it is built (on the loop: never builds).</summary>
    internal BotTown? Built(long scene) =>
        _towns.TryGetValue(scene, out var town) && town.IsValueCreated ? town.Value : null;

    private BotTown? Create(long scene)
    {
        if (world.Map(scene) is not { Nav: { } nav, Born: { } born } map) return null;
        var reach = nav.Reachable([(born.X, born.Y, born.Z)]);
        var places = new List<BotTown.Landmark> { new(born.X, born.Y, born.Z, born.X, born.Z + 1, BotTown.Kind.Hub) };
        int trees = 0;
        foreach (var npc in map.Npcs)
        {
            if (Landmark(map, npc, ref trees) is not { } place || !reach.Contains(place.X, place.Y, place.Z)) continue;
            if (places.Any(p => p.Kind == place.Kind && Distance(p.X, p.Z, place.X, place.Z) < SamePlace)) continue;
            places.Add(place);
        }
        if (places.Count < MinLandmarks) AddSparse(map, reach, places);
        return Connect(nav, places);
    }

    private BotTown.Landmark? Landmark(MapWorld map, WorldNpc npc, ref int trees)
    {
        switch (npc.Kind)
        {
            case WorldNpcKind.Kafra or WorldNpcKind.Portal:
                var arrival = map.Standable(npc.Arrival);
                return new(arrival.X, arrival.Y, arrival.Z, npc.X, npc.Z, npc.Kind == WorldNpcKind.Kafra ? BotTown.Kind.Hub : BotTown.Kind.Portal);
            case WorldNpcKind.Npc when NPCConfig.Get(data, npc.NpcId) is { } row && npc.Name.Length > 0 && row.NoSelected == 0 && row.UnitId != 2:
                if (row.NPCSubType == TreeSubType && ++trees > MaxTrees) return null;
                var talk = TalkPosition(npc);
                bool hub = talk != null || HasTitle(row) || row.Show.Any(s => s is ShownOnMap or ShownOnMinimap);
                var front = talk ?? InFront(npc);
                var stand = map.Standable(new MapPoint(front.X, front.Y, front.Z, 0));
                return new(stand.X, stand.Y, stand.Z, npc.X, npc.Z, hub ? BotTown.Kind.Hub : BotTown.Kind.Street);
            default: return null;
        }
    }

    /// <summary>A title under the NPC's name (_kTitle holds a text id; untitled NPCs hold [0]).</summary>
    private static bool HasTitle(NPCConfig row) =>
        row.Title is { ValueKind: JsonValueKind.Array } title && title.GetArrayLength() > 0 && title[0].TryGetInt64(out long id) && id > 0;

    /// <summary>Where the client walks a player to talk to the NPC (scene editor TalkPositions; LC_InteractActions).</summary>
    private static (float X, float Y, float Z)? TalkPosition(WorldNpc npc) =>
        npc.Entry.TryGetProperty("TalkPositions", out var talk) && talk.ValueKind == JsonValueKind.Array && talk.GetArrayLength() > 0
            ? (talk[0].GetProperty("x").GetSingle(), talk[0].GetProperty("y").GetSingle(), talk[0].GetProperty("z").GetSingle())
            : null;

    private static (float X, float Y, float Z) InFront(WorldNpc npc)
    {
        float rad = npc.Face * MathF.PI / 180f;
        return (npc.X + MathF.Sin(rad) * FrontOfNpc, npc.Y, npc.Z + MathF.Cos(rad) * FrontOfNpc);
    }

    /// <summary>A town with few NPCs (Archer Village, Alberta) gets some of its scene points as street places.</summary>
    private static void AddSparse(MapWorld map, NavReach reach, List<BotTown.Landmark> places)
    {
        foreach (var point in map.Points.OrderBy(p => p.Key).Select(p => p.Value))
        {
            if (places.Count >= MinLandmarks * 2) break;
            var at = map.Standable(point);
            if (!reach.Contains(at.X, at.Y, at.Z) || places.Any(p => Distance(p.X, p.Z, at.X, at.Z) < SparseSpacing)) continue;
            places.Add(new(at.X, at.Y, at.Z, at.X, at.Z + 1, BotTown.Kind.Street));
        }
    }

    /// <summary>Each place with paths to its nearest few: the walks bots take, searched once.</summary>
    private static BotTown Connect(NavGrid nav, List<BotTown.Landmark> places)
    {
        var paths = new Dictionary<(int From, int To), List<(float X, float Y, float Z)>>();
        var next = new List<int>[places.Count];
        for (int a = 0; a < places.Count; a++)
        {
            next[a] = [];
            var from = places[a];
            foreach (int b in Enumerable.Range(0, places.Count).Where(b => b != a)
                .OrderBy(b => Distance(from.X, from.Z, places[b].X, places[b].Z)).Take(Neighbours))
            {
                if (!paths.ContainsKey((a, b)))
                {
                    var to = places[b];
                    if (nav.FindPath(from.X, from.Y, from.Z, to.X, to.Z, maxNodes: MaxPathNodes) is not { Count: > 0 } path) continue;
                    paths[(a, b)] = path;
                    paths[(b, a)] = Reverse(path, from);
                }
                next[a].Add(b);
            }
        }
        foreach (var ((a, b), _) in paths) if (!next[a].Contains(b)) next[a].Add(b);
        Bridge(nav, places, next, paths);
        return new BotTown(places, [.. next.Select(list => (IReadOnlyList<int>)list)], paths);
    }

    /// <summary>
    /// Joins parts of the town the nearest-neighbour walks left apart (Prontera splits in two) by the shortest walk between
    /// them, so no bot is shut in a corner of its town.
    /// </summary>
    private static void Bridge(NavGrid nav, List<BotTown.Landmark> places, List<int>[] next,
        Dictionary<(int From, int To), List<(float X, float Y, float Z)>> paths)
    {
        for (int guard = 0; guard < places.Count; guard++)
        {
            var main = Component(next, 0);
            if (main.Count == places.Count) return;
            var link = Enumerable.Range(0, places.Count).Where(main.Contains)
                .SelectMany(a => Enumerable.Range(0, places.Count).Where(b => !main.Contains(b)).Select(b => (a, b)))
                .OrderBy(p => Distance(places[p.a].X, places[p.a].Z, places[p.b].X, places[p.b].Z))
                .Take(8).Select(p => (p.a, p.b, Path: nav.FindPath(places[p.a].X, places[p.a].Y, places[p.a].Z, places[p.b].X, places[p.b].Z, maxNodes: MaxPathNodes)))
                .FirstOrDefault(p => p.Path is { Count: > 0 });
            if (link.Path is not { } path) return;
            paths[(link.a, link.b)] = path;
            paths[(link.b, link.a)] = Reverse(path, places[link.a]);
            next[link.a].Add(link.b);
            next[link.b].Add(link.a);
        }
    }

    private static HashSet<int> Component(List<int>[] next, int start)
    {
        var seen = new HashSet<int> { start };
        var open = new Queue<int>([start]);
        while (open.TryDequeue(out int at))
            foreach (int n in next[at]) if (seen.Add(n)) open.Enqueue(n);
        return seen;
    }

    /// <summary>The way back: the waypoints in reverse, ending at the start place.</summary>
    private static List<(float X, float Y, float Z)> Reverse(List<(float X, float Y, float Z)> path, BotTown.Landmark start)
    {
        var back = new List<(float X, float Y, float Z)>(path.Count);
        for (int i = path.Count - 2; i >= 0; i--) back.Add(path[i]);
        back.Add((start.X, start.Y, start.Z));
        return back;
    }

    internal static float Distance(float x0, float z0, float x1, float z1) => MathF.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0));
}

/// <summary>One town's places and the walks between them (immutable once built).</summary>
internal sealed class BotTown(IReadOnlyList<BotTown.Landmark> places, IReadOnlyList<int>[] next,
    IReadOnlyDictionary<(int From, int To), List<(float X, float Y, float Z)>> paths)
{
    /// <summary>Hubs draw most visits, streets some, portals are passed through (inferred shares).</summary>
    internal enum Kind { Hub, Street, Portal }

    /// <summary>A place: where a bot stands, and what it faces there (the NPC or Kafra).</summary>
    internal sealed record Landmark(float X, float Y, float Z, float FaceX, float FaceZ, Kind Kind);

    internal IReadOnlyList<Landmark> Places => places;

    internal IReadOnlyList<int> Next(int place) => next[place];

    internal List<(float X, float Y, float Z)>? Path(int from, int to) => paths.GetValueOrDefault((from, to));
}
