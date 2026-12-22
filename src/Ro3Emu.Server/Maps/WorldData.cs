using System.Text.Json;
using Microsoft.Extensions.Options;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Maps;

/// <summary>A server-chosen spot on a map: position and facing in degrees.</summary>
public readonly record struct MapPoint(float X, float Y, float Z, float Face);

/// <summary>A scene editor group (m_kGroups): its name and the ids of its member points (itemIdList).</summary>
public sealed record SceneGroup(int Id, string Name, IReadOnlyList<long> Points);

/// <summary>NpcTag of the scene-editor kNpcList (enum_NpcTagType): what a world NPC entry is.</summary>
public enum WorldNpcKind { Npc = 2, Portal = 26, Kafra = 28 }

/// <summary>
/// A unit the server spawns on a map: town NPC, portal or Kafra, at the scene-editor
/// position verbatim (the client finds a portal's trigger by hashing that position).
/// </summary>
public sealed record WorldNpc(long Uid, long SceneEntry, WorldNpcKind Kind, int NpcId, string Name, int Camp, float X, float Y, float Z, float Face, JsonElement Entry)
{
    /// <summary>Portal: target map and travel point (TravelTargetInfoArray[0]).</summary>
    public (long Map, int TravelPoint)? Target =>
        Kind == WorldNpcKind.Portal && Entry.TryGetProperty("TravelTargetInfoArray", out var targets) && targets.ValueKind == JsonValueKind.Array && targets.GetArrayLength() > 0
            ? (GameData.Int(targets[0], "MapID"), (int)GameData.Int(targets[0], "TravelPointID"))
            : null;

    /// <summary>Where a player lands when this portal / Kafra point is the destination: position + FootholdPos, face FootholdPosRot.</summary>
    public MapPoint Arrival => new(
        X + Float(Entry, "FootholdPos_x"), Y + Float(Entry, "FootholdPos_y"), Z + Float(Entry, "FootholdPos_z"), Float(Entry, "FootholdPosRot"));

    internal static float Float(JsonElement e, string field) =>
        e.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : 0f;
}

/// <summary>A monster spawn point (scene-editor m_kWorldMonsterSpawnPoints).</summary>
public sealed record SpawnPoint(int Id, float X, float Y, float Z, float Face, int ConfigId);

/// <summary>
/// A monster spawn group (m_kWorldMonsterSpawnGroups): a mixed pool (Limits per NPCConfig id,
/// Total alive) or fixed points (each point's own config id, Total alive at once), respawning RespawnSeconds after a
/// corpse is removed.
/// </summary>
public sealed record SpawnGroup(int Id, bool Pool, int Total, int RespawnSeconds, IReadOnlyList<(int NpcId, int Min, int Max)> Limits, IReadOnlyList<SpawnPoint> Points);

/// <summary>
/// A scene-editor trigger region (m_kRegins): centre, footprint and its action string ("op|arg|..."). The client reports
/// entering it with 31209 only when its first action is not client-hosted (LC_System_Task.lua:2257-2321).
/// </summary>
public sealed record MapRegion(long Id, float X, float Y, float Z, float Width, float Length, string Actions,
    int Shape = 2, float Direction = 0)
{
    /// <summary>
    /// LC_AreaHelper.CheckInArea's footprint (the y test is not applied): shapeType 1 is a circle of radius length,
    /// 2 a rectangle, length along x and width along z once the offset is turned by Quaternion.Euler(0, -direction, 0).
    /// The decompiled rectangle test shows only the length half; the width half is (inferred).
    /// </summary>
    public bool Contains(float x, float z)
    {
        float dx = x - X, dz = z - Z;
        if (Shape == 1) return dx * dx + dz * dz < Length * Length;
        double turn = -Direction * Math.PI / 180;
        double lx = dx * Math.Cos(turn) + dz * Math.Sin(turn), lz = -dx * Math.Sin(turn) + dz * Math.Cos(turn);
        return Math.Abs(lx) < Length / 2 && Math.Abs(lz) < Width / 2;
    }
}

/// <summary>A scene-editor point linked to a RefreshInfo-backed life collection group.</summary>
public sealed record GatheringSpawnPoint(int Id, int GroupId, int RefreshId, MapPoint Position,
    IReadOnlyList<(int NpcId, int Weight)> Candidates, int MinimumPopulation, int TargetPopulation, int RefreshParameter);

/// <summary>Everything the server knows about one map: points, spawned units and the walkability grid.</summary>
public sealed class MapWorld
{
    public required long SceneEntry { get; init; }
    public MapPoint? Born { get; init; }
    public MapPoint? Revive { get; init; }
    public IReadOnlyList<WorldNpc> Npcs { get; init; } = [];
    public IReadOnlyDictionary<long, MapPoint> Points { get; init; } = new Dictionary<long, MapPoint>();
    /// <summary>Editor point IDs explicitly marked isOnGround=false. Missing flags default to ground placement.</summary>
    internal HashSet<long> OffGroundPoints { get; init; } = [];
    public NavGrid? Nav { get; init; }
    public IReadOnlyList<SpawnGroup> SpawnGroups { get; init; } = [];
    public IReadOnlyList<GatheringSpawnPoint> GatheringPoints { get; init; } = [];
    public IReadOnlyDictionary<long, MapRegion> Regions { get; init; } = new Dictionary<long, MapRegion>();
    /// <summary>The scene editor's air walls (SceneEditorAirWalls), off until a dungeon switches them on (var 133).</summary>
    public IReadOnlyDictionary<long, SceneAirWall> AirWalls { get; init; } = new Dictionary<long, SceneAirWall>();
    /// <summary>The scene editor's guide routes (SceneEditorGuides), drawn when a scene sets dungeon var 10021.</summary>
    public IReadOnlyList<long> GuideRoutes { get; init; } = [];
    /// <summary>The points of each guide route, id -> (x, y, z) list (a scripted ride walks one).</summary>
    public IReadOnlyDictionary<long, IReadOnlyList<(float X, float Y, float Z)>> GuidePaths { get; init; } =
        new Dictionary<long, IReadOnlyList<(float X, float Y, float Z)>>();
    /// <summary>The points of each patrol of kPatrolList, id -> (x, y, z) list (what a scripted scene's unit flies).</summary>
    public IReadOnlyDictionary<long, IReadOnlyList<(float X, float Y, float Z)>> PatrolPaths { get; init; } =
        new Dictionary<long, IReadOnlyList<(float X, float Y, float Z)>>();

    /// <summary>Every m_kGroups entry by name and member ids (the members' positions are in <see cref="Points"/>).</summary>
    public IReadOnlyList<SceneGroup> SceneGroups { get; init; } = [];

    /// <summary>Dungeon m_kGroups joined to m_kMonsterSpawnPoints; templates/timing belong to PetFloorConfig.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<SpawnPoint>> DungeonGroups { get; init; } = new Dictionary<int, IReadOnlyList<SpawnPoint>>();

    public WorldNpc? Portal(int travelPointId) =>
        Npcs.FirstOrDefault(n => n.Kind == WorldNpcKind.Portal && GameData.Int(n.Entry, "TravelPointID") == travelPointId);

    /// <summary>Kafra teleport arrival: the map's Kafra point flagged IsKaPuLaPos (+ foothold), moved onto walkable ground.</summary>
    public MapPoint? KafraArrival =>
        Npcs.FirstOrDefault(n => n.Kind == WorldNpcKind.Kafra && n.Entry.TryGetProperty("IsKaPuLaPos", out var k) && k.ValueKind == JsonValueKind.True)?.Arrival
            is { } arrival ? Standable(arrival) : null;

    /// <summary>The point with y moved onto the walkable layer nearest to it (the client takes y as sent).</summary>
    public MapPoint Grounded(MapPoint p) =>
        Nav?.WalkHeight(p.X, p.Z, p.Y) is { } h ? p with { Y = h } : p;

    /// <summary>Raise a ground-marked NPC sunk below its nearest walkable layer; preserve authored offsets above it.</summary>
    internal float RaisedGroundNpcHeight(long pointId, float x, float y, float z) =>
        !OffGroundPoints.Contains(pointId) && Nav?.WalkHeight(x, z, y) is { } floor && floor - y > SunkTolerance ? floor : y;

    private const float SunkTolerance = 0.3f;

    public bool IsWalkable(float x, float y, float z) => Nav?.IsWalkable(x, y, z) ?? true;

    /// <summary>
    /// A point a player can stand on: the point itself when walkable at its height, else its cell's walkable layer, else
    /// the nearest walkable cell centre within <paramref name="radius"/> m (ring by ring, the layer nearest to y). Scene
    /// editor arrivals can sit inside scenery (#bug-reports: the Kafra warp to Southern Payon lands in a rock). Without
    /// a nav grid, or with no walkable cell near, the point is returned unchanged (inferred).
    /// </summary>
    public MapPoint Standable(MapPoint p, int radius = 8)
    {
        if (Nav is not { } nav || nav.IsWalkable(p.X, p.Y, p.Z)) return p;
        if (nav.WalkHeight(p.X, p.Z, p.Y) is { } h && MathF.Abs(h - p.Y) <= NavGrid.WalkHeightTolerance) return p with { Y = h };
        int cx = (int)MathF.Floor(p.X), cz = (int)MathF.Floor(p.Z);
        for (int r = 1; r <= radius; r++)
        {
            MapPoint? best = null;
            float bestDistance = float.MaxValue;
            for (int dx = -r; dx <= r; dx++)
                for (int dz = -r; dz <= r; dz++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != r) continue;
                    float x = cx + dx + 0.5f, z = cz + dz + 0.5f;
                    if (nav.WalkHeight(x, z, p.Y) is not { } y) continue;
                    float distance = (x - p.X) * (x - p.X) + (z - p.Z) * (z - p.Z) + (y - p.Y) * (y - p.Y);
                    if (distance < bestDistance) { bestDistance = distance; best = p with { X = x, Y = y, Z = z }; }
                }
            if (best is { } found) return found;
        }
        return p;
    }

    private IReadOnlyList<MapPoint>? _walkableSpots;
    private volatile IReadOnlyList<MapPoint>? _randomSpots;
    private Task<IReadOnlyList<MapPoint>>? _warming;
    private readonly object _warmSync = new();

    /// <summary>
    /// The spots a Fly Wing picks from (inferred): the map's authored points and monster spawn points on walkable ground
    /// that can be walked to from where players arrive (born, revive, Kafra and portal arrivals). Field maps carry
    /// points on walkable strips cut off from the play area, such as Payon Forest's (10220) northern edge at z 398-399;
    /// landing there strands the player. Without a nav grid, or with no arrival on walkable ground, every spot counts.
    /// The reachability flood fill takes up to about 400 ms on a field map, so it runs off the game loop, once, for the
    /// first wing used on the map (<see cref="WarmRandomSpots"/>); until it finishes every walkable spot counts.
    /// </summary>
    public IReadOnlyList<MapPoint> RandomSpots => _randomSpots ?? WalkableSpots;

    /// <summary>The map's authored and spawn points grounded on walkable ground, before the reachability filter.</summary>
    private IReadOnlyList<MapPoint> WalkableSpots => _walkableSpots ??=
        [.. Points.Values.Concat(SpawnGroups.SelectMany(g => g.Points).Select(p => new MapPoint(p.X, p.Y, p.Z, p.Face)))
            .Select(Grounded).Where(p => IsWalkable(p.X, p.Y, p.Z))];

    /// <summary>
    /// Starts the reachability filter of <see cref="RandomSpots"/> on the thread pool, once. The finished list replaces
    /// the walkable fallback with one reference assignment, so a reader never sees a half-built list.
    /// </summary>
    public Task<IReadOnlyList<MapPoint>> WarmRandomSpots()
    {
        lock (_warmSync)
            return _warming ??= Task.Run(() => (IReadOnlyList<MapPoint>)(_randomSpots = FindRandomSpots()));
    }

    private IReadOnlyList<MapPoint> FindRandomSpots()
    {
        var spots = WalkableSpots;
        if (Nav is not { } nav) return spots;
        var arrivals = new[] { Born, Revive }.OfType<MapPoint>()
            .Concat(Npcs.Where(n => n.Kind is WorldNpcKind.Kafra or WorldNpcKind.Portal).Select(n => n.Arrival))
            .Select(Grounded);
        var reach = nav.Reachable(arrivals.Select(p => (p.X, p.Y, p.Z)));
        return reach.IsEmpty ? spots : [.. spots.Where(p => reach.Contains(p.X, p.Y, p.Z))];
    }
}

/// <summary>
/// The client's world data: scene-editor tables (data/sceneeditor, MapConfig._kResSceneEditorName)
/// and nav grids (data/nav, MapResource._kNavDataName -> *_dynamicmapdata.bytes), loaded per map on first use.
/// </summary>
public sealed partial class WorldData(IOptions<ServerOptions> options, GameData data, ILogger<WorldData> log)
{
    /// <summary>NPC uids: 1&lt;&lt;40 | sceneEntry&lt;&lt;16 | index, far above role ids.</summary>
    private const long NpcUidBase = 1L << 40;

    /// <summary>NPCConfig._iNPCSubType of the "flying trigger" air portals, skipped until flying exists.</summary>
    private const int SubTypeAirTeleport = 300;

    /// <summary>Written by the data export next to config/ (Ro3Emu.DataExport.ClientScenes.FileName).</summary>
    public const string ClientSceneList = "client-scenes.json";

    private readonly Dictionary<long, MapWorld?> _maps = [];
    private readonly object _sync = new();
    private HashSet<long>? _kafraDestinations;

    private string Dir(string sub) => Path.Combine(options.Value.GameDataDir ?? options.Value.DataDir, sub);

    /// <summary>The default born point of a scene editor file (m_kBornPoints, the isDefault one, else the first).</summary>
    private static MapPoint? DefaultBorn(JsonElement se)
    {
        if (!se.TryGetProperty("m_kBornPoints", out var borns) || borns.ValueKind != JsonValueKind.Array) return null;
        var list = borns.EnumerateArray().ToList();
        var chosen = list.FirstOrDefault(b => b.TryGetProperty("isDefault", out var d) && d.ValueKind == JsonValueKind.True);
        if (chosen.ValueKind == JsonValueKind.Undefined && list.Count > 0) chosen = list[0];
        return chosen.ValueKind != JsonValueKind.Undefined && chosen.TryGetProperty("position", out var pos)
            ? new MapPoint(WorldNpc.Float(pos, "x"), WorldNpc.Float(pos, "y"), WorldNpc.Float(pos, "z"), WorldNpc.Float(chosen, "direction"))
            : null;
    }

    /// <summary>The default born point of a MapResource scene no map or dungeon row loads (its _kResource's
    /// "_sceneeditor" file), or null without one.</summary>
    public MapPoint? ResourceBorn(long mapResourceId)
    {
        if (MapResource.Get(data, mapResourceId)?.Resource is not { Length: > 0 } scene
            || DataFiles.Find(Dir("sceneeditor"), scene + "_sceneeditor.json") is not { } path) return null;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        return DefaultBorn(doc.RootElement);
    }

    /// <summary>The map, or null for an unknown scene entry.</summary>
    public MapWorld? Map(long sceneEntry)
    {
        lock (_sync)
        {
            if (!_maps.TryGetValue(sceneEntry, out var map)) _maps[sceneEntry] = map = Load(sceneEntry);
            return map;
        }
    }

    /// <summary>The spots a Fly Wing picks from on this map; the search ran or runs once, and a failed one leaves every walkable spot.</summary>
    public async Task<IReadOnlyList<MapPoint>> RandomSpotsAsync(MapWorld map, long sceneEntry)
    {
        try { return await map.WarmRandomSpots(); }
        catch (Exception e)
        {
            FlyWingSpotsFailed(log, sceneEntry, e);
            return map.RandomSpots;
        }
    }

    private readonly Dictionary<long, (int NpcId, int Point)[]> _pointNpcs = [];

    /// <summary>
    /// Server NPCs a service places on scene-editor monster spawn points whose npcId is 0 (AdventureGroupService: the
    /// creation instance's saplings and mentor). They join the map's NPC list like scene-editor server NPCs.
    /// </summary>
    public void PlacePointNpcs(long sceneEntry, IReadOnlyList<(int NpcId, int Point)> npcs)
    {
        lock (_sync)
        {
            _pointNpcs[sceneEntry] = [.. npcs];
            _maps.Remove(sceneEntry);
        }
    }

    /// <summary>The NPC behind a uid (the uid encodes its map).</summary>
    public WorldNpc? Npc(long uid)
    {
        if (uid < NpcUidBase) return null;
        long scene = (uid - NpcUidBase) >> 16;
        int index = (int)(uid & 0xFFFF);
        return Map(scene)?.Npcs is { } npcs && index < npcs.Count ? npcs[index] : null;
    }

    /// <summary>Maps a Kafra can send players to (MapLinkData.Capra).</summary>
    public bool IsKafraDestination(long sceneEntry)
    {
        lock (_sync)
        {
            if (_kafraDestinations == null)
            {
                _kafraDestinations = [];
                if (DataFiles.Find(Dir("sceneeditor"), "MapLinkData.json") is { } path)
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
                    if (doc.RootElement.TryGetProperty("Capra", out var capra) && capra.ValueKind == JsonValueKind.Object)
                        foreach (var p in capra.EnumerateObject())
                            if (long.TryParse(p.Name, out var id)) _kafraDestinations.Add(id);
                }
                else log.LogWarning("No scene editor MapLinkData.json in {Dir}: every Kafra teleport is refused; run tools/ConfigExport with Config\\SceneEditor",
                    Dir("sceneeditor"));
            }
            return _kafraDestinations.Contains(sceneEntry);
        }
    }

    /// <summary>The export's client-scenes.json: its Unity scenes and scene-editor modules the client lacks.</summary>
    private sealed record ClientGaps(HashSet<string> Scenes, HashSet<string> Modules);

    private ClientGaps? _clientGaps;

    /// <summary>Whether the game client can finish loading this scene (<see cref="WhyClientCannotEnter"/>).</summary>
    public bool ClientCanEnter(long sceneEntry) => WhyClientCannotEnter(sceneEntry) == null;

    /// <summary>
    /// Why the game client cannot finish loading this scene, or null when it can. The export's client-scenes.json
    /// (Ro3Emu.DataExport.ClientScenes) lists the MapResource scenes (_kResource) the client has no Unity scene for
    /// (Glast Heim and five eastern towns in the October 2026 client: "Failed to load the area" forever, the screen creeping
    /// to 80%) and the scene-editor modules (_kResSceneEditorName) its Lua loader refuses (Gonryun: stuck at 85%). Data
    /// exported before a list has nothing to refuse by it; <see cref="LoadClientGaps"/> warns.
    /// </summary>
    public string? WhyClientCannotEnter(long sceneEntry)
    {
        var gaps = LoadClientGaps();
        var map = MapConfig.Get(data, sceneEntry);
        var dungeon = map == null ? DungeonConfig.Get(data, sceneEntry) : null;
        long resource = map?.MapResourceId ?? dungeon?.MapResourceId ?? 0;
        if (MapResource.Get(data, resource)?.Resource is { Length: > 0 } scene && gaps.Scenes.Contains(scene))
            return "the game client has no scene for it (its map files are not in this client), so the client would never finish loading";
        string module = map?.ResSceneEditorName ?? dungeon?.ResSceneEditorName ?? "";
        return gaps.Modules.Contains(module)
            ? $"the game client cannot load its map script {module}, so the client would never finish loading"
            : null;
    }

    /// <summary>Tests on the real data: the lists an export would have written.</summary>
    internal void UseClientSceneListForTest(IEnumerable<string> missing, IEnumerable<string>? modules = null)
    {
        lock (_sync)
            _clientGaps = new(new(missing, StringComparer.OrdinalIgnoreCase), new(modules ?? [], StringComparer.OrdinalIgnoreCase));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{File} in the game data has no {List}: a warp to a map the game client cannot show is not refused; export the game data again")]
    private static partial void LogNoClientSceneList(ILogger logger, string file, string list);

    private ClientGaps LoadClientGaps()
    {
        lock (_sync)
        {
            if (_clientGaps != null) return _clientGaps;
            _clientGaps = new(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
            if (DataFiles.Find(options.Value.GameDataDir ?? options.Value.DataDir, ClientSceneList) is not { } path)
            {
                LogNoClientSceneList(log, ClientSceneList, "lists");
                return _clientGaps;
            }
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            ReadClientGapList(doc.RootElement, "Missing", _clientGaps.Scenes);
            ReadClientGapList(doc.RootElement, "UnloadableModules", _clientGaps.Modules);
            return _clientGaps;
        }
    }

    private void ReadClientGapList(JsonElement root, string key, HashSet<string> into)
    {
        if (!root.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            LogNoClientSceneList(log, ClientSceneList, key);
            return;
        }
        foreach (var name in list.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String))
            into.Add(name.GetString()!);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Fly Wing spots of map {Scene} failed; every walkable spot stays in use")]
    private static partial void FlyWingSpotsFailed(ILogger logger, long scene, Exception? error);

    private MapWorld? Load(long sceneEntry)
    {
        if ((data.Row("MapConfig", sceneEntry) ?? data.Row("DungeonConfig", sceneEntry)) is not { } row) return null;
        var map = new MapWorld { SceneEntry = sceneEntry, Nav = LoadNav(row) };
        if (!row.TryGetProperty("_kResSceneEditorName", out var seName) || seName.GetString() is not { Length: > 0 } name) return map;
        if (DataFiles.Find(Dir("sceneeditor"), name + ".json") is not { } path)
        {
            log.LogWarning("No scene editor {Path} for map {Scene}; run tools/ConfigExport with Config\\SceneEditor",
                Path.Combine(Dir("sceneeditor"), name + ".json"), sceneEntry);
            return map;
        }
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        // Only NPC entries survive as JsonElements. Clone those leaves below so a cached map
        // does not retain a second copy of the complete scene editor file and its metadata.
        var se = doc.RootElement;

        MapPoint? Point(JsonElement p, string faceField) =>
            p.TryGetProperty("position", out var pos)
                ? new MapPoint(WorldNpc.Float(pos, "x"), WorldNpc.Float(pos, "y"), WorldNpc.Float(pos, "z"), WorldNpc.Float(p, faceField))
                : null;

        MapPoint? born = DefaultBorn(se), revive = null;
        if (se.TryGetProperty("m_kResurrectionPointList", out var revives) && revives.ValueKind == JsonValueKind.Array && revives.GetArrayLength() > 0)
            revive = Point(revives[0], "direction");

        var points = new Dictionary<long, MapPoint>();
        if (se.TryGetProperty("m_kAllPoints", out var all) && all.ValueKind == JsonValueKind.Object)
            foreach (var p in all.EnumerateObject())
            {
                if (!long.TryParse(p.Name, out var id)) continue;
                if (Point(p.Value, "direction") is { } point) points[id] = point;
                if (p.Value.TryGetProperty("isOnGround", out var flag) && flag.ValueKind == JsonValueKind.False)
                    map.OffGroundPoints.Add(id);
            }

        var npcs = new List<WorldNpc>();
        if (se.TryGetProperty("kNpcList", out var list2) && list2.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in list2.EnumerateObject())
            {
                var e = p.Value;
                var kind = (WorldNpcKind)GameData.Int(e, "NpcTag");
                bool server = kind switch
                {
                    WorldNpcKind.Npc => e.TryGetProperty("IsServerNpc", out var s) && s.ValueKind == JsonValueKind.True,
                    WorldNpcKind.Portal or WorldNpcKind.Kafra => true,
                    _ => false,
                };
                int npcId = (int)GameData.Int(e, "NpcId");
                if (!server || data.Row("NPCConfig", npcId) is not { } npcRow) continue;
                if (kind == WorldNpcKind.Portal && GameData.Int(npcRow, "_iNPCSubType") == SubTypeAirTeleport) continue;
                float face = kind == WorldNpcKind.Npc ? WorldNpc.Float(e, "FaceDirection") : WorldNpc.Float(e, "eulerAnglesY");
                float x = WorldNpc.Float(e, "x"), y = WorldNpc.Float(e, "y"), z = WorldNpc.Float(e, "z");
                // Kafras (tag 28) often carry a placeholder height (e.g. 10514: y -4.958 on ground -8.5). The client sets the
                // NPC at the y we send and gates interaction with a 3D distance (LC_InteractManager._calAllUnitInDistance,
                // NPCConfig _iInteractDistance 2), so an off-ground Kafra can never be used and cross-map auto-navigation dead-
                // ends at it. Ground Kafras on the nav mesh. Portals keep their editor y: the client keys teleport triggers
                // by floor(y*10) (LC_InteractManager.lua:612-644).
                if (kind == WorldNpcKind.Kafra && map.Nav?.WalkHeight(x, z, y) is { } ground) y = ground;
                // #bug-reports "Payon - NPC in the ground": an ordinary NPC the editor marks isOnGround can sit below the
                // only walkable layer (Payon's Monster Ecology Research Scholar 100181: y 14.70 on ground 21.69), drawn
                // inside the hill and out of its 3D talk range. Raise a sunk one onto that floor; NPCs above it stay.
                else if (kind == WorldNpcKind.Npc)
                    y = map.RaisedGroundNpcHeight(GameData.Int(e, "Id"), x, y, z);
                npcs.Add(new WorldNpc(NpcUidBase | sceneEntry << 16 | (long)npcs.Count, sceneEntry, kind, npcId,
                    data.TextOf(npcRow, "_kName"), (int)GameData.Int(npcRow, "_iCamp"), x, y, z, face, e.Clone()));
            }
        }
        if (_pointNpcs.TryGetValue(sceneEntry, out var placed)
            && se.TryGetProperty("m_kMonsterSpawnPoints", out var spawnPoints) && spawnPoints.ValueKind == JsonValueKind.Object)
            foreach (var (npcId, pointId) in placed)
            {
                if (!spawnPoints.TryGetProperty(pointId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var p)
                    || !p.TryGetProperty("position", out var pos) || data.Row("NPCConfig", npcId) is not { } npcRow) continue;
                npcs.Add(new WorldNpc(NpcUidBase | sceneEntry << 16 | (long)npcs.Count, sceneEntry, WorldNpcKind.Npc, npcId,
                    data.TextOf(npcRow, "_kName"), (int)GameData.Int(npcRow, "_iCamp"), WorldNpc.Float(pos, "x"),
                    WorldNpc.Float(pos, "y"), WorldNpc.Float(pos, "z"), WorldNpc.Float(p, "direction"), p.Clone()));
            }
        var spawnGroups = LoadSpawnGroups(se);
        log.LogInformation("Map {Scene} {Name}: {Npcs} NPC/portal/Kafra, {Groups} spawn groups, born {Born}, nav {W}x{H}",
            sceneEntry, data.MapName(sceneEntry), npcs.Count, spawnGroups.Count, born, map.Nav?.Width, map.Nav?.Height);
        return new MapWorld
        {
            SceneEntry = sceneEntry, Born = born, Revive = revive, Npcs = npcs, Points = points, OffGroundPoints = map.OffGroundPoints,
            Nav = map.Nav, SpawnGroups = spawnGroups,
            GatheringPoints = LoadGatheringPoints(se, sceneEntry), DungeonGroups = LoadDungeonGroups(se), SceneGroups = LoadSceneGroups(se),
            Regions = LoadRegions(se),
            GuideRoutes = SceneEditorGuides.RouteIds(se), GuidePaths = SceneEditorGuides.Paths(se), PatrolPaths = SceneEditorGuides.Patrols(se),
            AirWalls = SceneEditorAirWalls.Read(se)
        };
    }

    private static Dictionary<long, MapRegion> LoadRegions(JsonElement se)
    {
        var regions = new Dictionary<long, MapRegion>();
        if (!se.TryGetProperty("m_kRegins", out var rs) || rs.ValueKind != JsonValueKind.Object) return regions;
        foreach (var r in rs.EnumerateObject())
        {
            var e = r.Value;
            if (!long.TryParse(r.Name, out long id) || !e.TryGetProperty("center", out var c)) continue;
            regions[id] = new MapRegion(id, WorldNpc.Float(c, "x"), WorldNpc.Float(c, "y"), WorldNpc.Float(c, "z"),
                WorldNpc.Float(e, "width"), WorldNpc.Float(e, "length"),
                e.TryGetProperty("actions", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "",
                (int)GameData.Int(e, "shapeType"), WorldNpc.Float(e, "direction"));
        }
        return regions;
    }

    /// <summary>The scene editor's groups (m_kGroups), read by <see cref="LoadSceneGroups"/> and <see cref="LoadDungeonGroups"/>.</summary>
    private const string GroupsField = "m_kGroups";

    private static List<SceneGroup> LoadSceneGroups(JsonElement se)
    {
        var groups = new List<SceneGroup>();
        if (!se.TryGetProperty(GroupsField, out var gs) || gs.ValueKind != JsonValueKind.Object) return groups;
        foreach (var g in gs.EnumerateObject())
        {
            if (!g.Value.TryGetProperty("itemIdList", out var ids) || ids.ValueKind != JsonValueKind.Array) continue;
            string name = g.Value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
            groups.Add(new SceneGroup((int)GameData.Int(g.Value, "Id"), name,
                [.. ids.EnumerateArray().Select(id => (long)(GameData.Number(id) ?? 0)).Where(id => id > 0)]));
        }
        return groups;
    }

    /// <summary>use DungeonConfig's dg01 editor, retaining every member point.</summary>
    private static Dictionary<int, IReadOnlyList<SpawnPoint>> LoadDungeonGroups(JsonElement se)
    {
        var groups = new Dictionary<int, IReadOnlyList<SpawnPoint>>();
        if (!se.TryGetProperty(GroupsField, out var gs) || gs.ValueKind != JsonValueKind.Object
            || !se.TryGetProperty("m_kMonsterSpawnPoints", out var ps) || ps.ValueKind != JsonValueKind.Object) return groups;
        foreach (var g in gs.EnumerateObject())
        {
            if (!g.Value.TryGetProperty("itemIdList", out var ids) || ids.ValueKind != JsonValueKind.Array) continue;
            var points = new List<SpawnPoint>();
            foreach (var id in ids.EnumerateArray())
            {
                if (!ps.TryGetProperty(id.ToString(), out var p) || !p.TryGetProperty("position", out var pos)) continue;
                points.Add(new SpawnPoint((int)GameData.Int(p, "Id"), WorldNpc.Float(pos, "x"), WorldNpc.Float(pos, "y"),
                    WorldNpc.Float(pos, "z"), WorldNpc.Float(p, "direction"), (int)GameData.Int(p, "npcId")));
            }
            groups[(int)GameData.Int(g.Value, "Id")] = points;
        }
        return groups;
    }

    internal static List<SpawnGroup> LoadSpawnGroups(JsonElement se)
    {
        var points = new Dictionary<int, List<SpawnPoint>>();
        if (se.TryGetProperty("m_kWorldMonsterSpawnPoints", out var ps) && ps.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in ps.EnumerateObject())
            {
                var e = p.Value;
                int group = (int)GameData.Int(e, "monsterGroupId");
                int config = 0;
                if (e.TryGetProperty("m_kConfigIds", out var ids) && ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() > 0 && GameData.Number(ids[0]) is { } c)
                    config = (int)c;
                if (!e.TryGetProperty("position", out var pos)) continue;
                if (!points.TryGetValue(group, out var list)) points[group] = list = [];
                list.Add(new SpawnPoint((int)GameData.Int(e, "Id"), WorldNpc.Float(pos, "x"), WorldNpc.Float(pos, "y"), WorldNpc.Float(pos, "z"),
                    WorldNpc.Float(e, "direction"), config));
            }
        }
        var groups = new List<SpawnGroup>();
        if (se.TryGetProperty("m_kWorldMonsterSpawnGroups", out var gs) && gs.ValueKind == JsonValueKind.Object)
        {
            foreach (var g in gs.EnumerateObject())
            {
                var e = g.Value;
                int id = (int)GameData.Int(e, "Id");
                bool pool = e.TryGetProperty("m_bUseMaxMinRefreshId", out var u) && u.ValueKind == JsonValueKind.True;
                int total = e.TryGetProperty("genNumberRandomRange", out var range) ? (int)WorldNpc.Float(range, "x") : 0;
                int respawn = e.TryGetProperty("reSpawnTime", out var rt) ? (int)WorldNpc.Float(rt, "x") : 5;
                var limits = new List<(int, int, int)>();
                if (e.TryGetProperty("m_kMonsterRefreshLimitDatas", out var ls) && ls.ValueKind == JsonValueKind.Array)
                    foreach (var l in ls.EnumerateArray())
                        limits.Add(((int)GameData.Int(l, "m_kConfigId"), (int)GameData.Int(l, "m_iLimitCount_min"), (int)GameData.Int(l, "m_iLimitCount_max")));
                groups.Add(new SpawnGroup(id, pool, total, respawn, limits, points.GetValueOrDefault(id) ?? []));
            }
        }
        return groups;
    }

    private NavGrid? LoadNav(JsonElement mapRow)
    {
        long resourceId = GameData.Int(mapRow, "_iMapResourceID");
        if (data.Row("MapResource", resourceId) is not { } res || !res.TryGetProperty("_kNavDataName", out var n) || n.GetString() is not { Length: > 0 } navName)
            return null;
        var file = navName.Contains("_dynamicmapdata.bytes") ? navName : navName.Replace("data.bytes", "_dynamicmapdata.bytes");
        if (DataFiles.Find(Dir("nav"), file) is not { } path) return null;
        try
        {
            return NavGrid.Load(path);
        }
        catch (Exception e) when (e is IOException or ArgumentException)
        {
            log.LogWarning(e, "Bad nav grid {Path}", path);
            return null;
        }
    }
}
