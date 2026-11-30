using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>
/// The hunting maps a bot can farm and how many bots each holds. A map belongs when the client recommends hunting on it
/// (OnHookMonsterRecommendConfig _iMapID) or it is a field or a cave (MapConfig _iSceneType 1 or 6, as WildAfkService's
/// Bonus Time reads them), the client can enter it, it has a born point and a nav grid, and its spawn groups hold ordinary
/// monsters (NPCConfig _iNPCType 1, _iNPCSubType 1 or 2, _iLevel above 0: not the gathering, quest or boss rows).
/// </summary>
internal sealed class BotFields(WorldData world, PublicLineManager lines, GameData data)
{
    /// <summary>MapConfig _iSceneType: OutSide 1 and the hunting caves 6 (Lua_GameDefine enum_SceneType).</summary>
    private const long OutSide = 1, Cave = 6;
    /// <summary>NPCConfig _iNPCType 1 (a monster) and its ordinary _iNPCSubType rows (1 normal, 2 elite).</summary>
    private const long MonsterType = 1, Normal = 1, Elite = 2;
    /// <summary>
    /// A field holds one bot per this many of its monsters, at least <see cref="MinRoom"/> and at most half its line's soft
    /// limit (MapConfig _iRoleAlert), so a small cave is not crowded (inferred).
    /// </summary>
    private const int MonstersPerBot = 15, MinRoom = 4;

    /// <summary>One hunting map: how many bots it holds, its monsters' levels (one per monster alive at once, sorted) and
    /// the spawn points a farmer can walk to from the born point.</summary>
    internal sealed record Field(long Scene, int Room, int[] Levels, IReadOnlyList<MapPoint> Spots)
    {
        /// <summary>The share of the map's monsters from level <paramref name="low"/> to <paramref name="high"/>.</summary>
        internal double Share(int low, int high)
        {
            if (Levels.Length == 0 || high < low) return 0;
            int from = LowerBound(Levels, low), to = LowerBound(Levels, high + 1);
            return (double)(to - from) / Levels.Length;
        }
    }

    /// <summary>Every hunting map of the realm's client data, in scene order.</summary>
    internal IReadOnlyList<Field> All() =>
        _all ??= [.. Candidates().Order().Select(Build).OfType<Field>().Where(f => f.Levels.Length > 0 && f.Spots.Count > 0)];
    private IReadOnlyList<Field>? _all;

    /// <summary><paramref name="scenes"/> as farming fields whatever their monsters (Ro3Emu:SoloWorld:Fields).</summary>
    internal IReadOnlyList<Field> Of(IEnumerable<long> scenes) => [.. scenes.Distinct().Select(Build).OfType<Field>()];

    private IEnumerable<long> Candidates()
    {
        var scenes = new HashSet<long>(OnHookMonsterRecommendConfig.All(data).SelectMany(r => r.MapId));
        foreach (var map in MapConfig.All(data))
            if (map.SceneType is OutSide or Cave) scenes.Add(map.Id);
        return scenes.Where(world.ClientCanEnter);
    }

    private Field? Build(long scene)
    {
        if (world.Map(scene) is not { Born: { } born } map) return null;
        var levels = new List<int>();
        foreach (var group in map.SpawnGroups) Monsters(group, levels);
        levels.Sort();
        int half = Math.Max(1, lines.Limits(scene).Soft / 2);
        // A chosen field without authored monsters (Ro3Emu:SoloWorld:Fields) takes its line's half.
        int room = levels.Count == 0 ? half : Math.Min(half, Math.Max(MinRoom, levels.Count / MonstersPerBot));
        return new Field(scene, room, [.. levels], Spots(map, born));
    }

    /// <summary>The ordinary monsters a group keeps alive: a pool's mean count per monster (its m_kMonsterRefreshLimitDatas
    /// min and max), a fixed group's Total of its points (MonsterService.EnsureSpawnedAsync), each at its NPCConfig level.</summary>
    private void Monsters(SpawnGroup group, List<int> levels)
    {
        if (group.Points.Count == 0) return;
        if (group.Pool)
        {
            foreach (var (npc, min, max) in group.Limits)
                if (Ordinary(npc) is { } level) levels.AddRange(Enumerable.Repeat(level, (min + max + 1) / 2));
            return;
        }
        int alive = Math.Min(Math.Max(1, group.Total), group.Points.Count);
        foreach (var point in group.Points.Take(alive))
            if (Ordinary(point.ConfigId) is { } level) levels.Add(level);
    }

    private int? Ordinary(int npc) => NPCConfig.Get(data, npc) is { NPCType: MonsterType, NPCSubType: Normal or Elite, Level: > 0 } row
        ? (int)row.Level : null;

    /// <summary>The ordinary monsters' spawn points a bot reaches from the born point (some points sit on a cut-off strip,
    /// WorldData.SpawnablePoints).</summary>
    private List<MapPoint> Spots(MapWorld map, MapPoint born)
    {
        if (map.Nav is not { } nav) return [];
        var start = map.Standable(map.Grounded(born));
        var reach = nav.Reachable([(start.X, start.Y, start.Z)]);
        var spots = new List<MapPoint>();
        foreach (var group in map.SpawnGroups)
            foreach (var point in group.Points)
            {
                bool ordinary = group.Pool ? group.Limits.Any(l => Ordinary(l.NpcId) != null) : Ordinary(point.ConfigId) != null;
                if (!ordinary) continue;
                // Where the monster stands: on the ground, out of a blocked cell (MonsterService.SpawnAsync).
                var at = map.Standable(map.Grounded(new MapPoint(point.X, point.Y, point.Z, point.Face)));
                if (reach.Contains(at.X, at.Y, at.Z)) spots.Add(at);
            }
        return spots;
    }

    private static int LowerBound(int[] sorted, int value)
    {
        int index = Array.BinarySearch(sorted, value);
        if (index < 0) return ~index;
        while (index > 0 && sorted[index - 1] == value) index--;
        return index;
    }
}
