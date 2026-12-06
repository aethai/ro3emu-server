using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Maps;

/// <summary>
/// A server-controlled unit on a map (monster, later summons or moving objects): seen by the players around it
/// through the same AOI messages as other players (31037 bases / leave_aoi, 31081 movement). Lives on the game loop.
/// </summary>
public abstract class WorldUnit
{
    private object?[] _slots = [];

    public long Uid { get; init; }
    public long SceneEntry { get; set; }
    public long InstanceId { get; init; }
    public int LineNumber { get; init; } = 1;
    public RuntimeMapKind RuntimeKind { get; init; }
    private RuntimeMapKey? _runtimeMap;
    public RuntimeMapKey RuntimeMap
    {
        get => _runtimeMap ?? (InstanceId == 0 ? RuntimeMapKey.Public(SceneEntry, LineNumber)
            : RuntimeKind == RuntimeMapKind.Event ? RuntimeMapKey.Event(SceneEntry, InstanceId)
            : RuntimeMapKey.Private(SceneEntry, InstanceId));
        init => _runtimeMap = value;
    }
    public long WorldScene => RuntimeMap.WorldScene;
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float Face { get; set; }

    /// <summary>The realm's clock, assigned when the unit is added to a map.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    protected long NowMs => Clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>The grid cell the unit is filed under (MapInstance).</summary>
    internal (int X, int Z) Cell { get; set; }

    /// <summary>Stage E1 accounting (<see cref="LoopShards"/>), assigned when the unit is added to a map and kept after
    /// its removal (a kill's state is read after the corpse leaves); null before that or with the split off.</summary>
    internal LoopShards? Shards { get; set; }

    /// <summary>The service-owned state on this unit for <paramref name="slot"/>, or null. A slot holds state of the loop
    /// that owns the unit's map (stage E1 counts each access).</summary>
    public T? GetSlot<T>(UnitSlot<T> slot) where T : class
    {
        Shards?.TouchMap(WorldScene, "unit-slot");
        var slots = _slots;
        return (uint)slot.Index < (uint)slots.Length ? (T?)slots[slot.Index] : null;
    }

    /// <summary>Attaches or clears service-owned state on this unit for <paramref name="slot"/>.</summary>
    public void SetSlot<T>(UnitSlot<T> slot, T? value) where T : class
    {
        Shards?.TouchMap(WorldScene, "unit-slot");
        int index = slot.Index;
        if (index >= _slots.Length)
        {
            if (value == null) return;
            Array.Resize(ref _slots, Math.Max(index + 1, _slots.Length == 0 ? 4 : _slots.Length * 2));
        }
        _slots[index] = value;
    }

    /// <summary>Players that currently show this unit (managed by World).</summary>
    public HashSet<GameSession> Viewers { get; } = [];
    // An in-flight AOI enter must finish before removal publishes its leave.
    internal SemaphoreSlim PresentationGate { get; } = new(1, 1);
    internal bool Removed { get; set; }
    /// <summary>Every player of its map shows it, however far (<see cref="World.ShowFromAfarAsync"/>).</summary>
    internal bool SeenFromAfar { get; set; }

    /// <summary>The entity a client creates for it (31037 base).</summary>
    public abstract EntityBase Entity();

    /// <summary>Called by the map's tick (AI, regeneration...).</summary>
    public virtual void Tick(MapInstance map, GameTime time) { }

    /// <summary>Its tick has nothing to do while no player is on its map (<see cref="MapInstance.Tick"/>). A unit without a
    /// tick of its own (a gathering node, a stall, a chest) always rests: one that did not kept its whole map, every monster
    /// on it included, ticking 20 times a second after the last player left, so each map visited added loop work for the
    /// life of the process (#667). A unit with a tick of its own says when it rests.</summary>
    internal virtual bool Resting => true;

    public Vec3 Pos => new() { X = X, Y = Y, Z = Z };
}

/// <summary>
/// The simulation of one map: its server units, advanced on the game loop's tick. Created on first use per scene
/// entry (World.Map).
/// </summary>
public sealed class MapInstance(long sceneEntry, World world) : IGameTicker
{
    /// <summary>Grid cell size in m: a 60 m view radius touches at most 5 x 5 cells.</summary>
    public const int CellSize = 32;

    private readonly List<WorldUnit> _units = [];
    // Membership for Contains: every walk's unit refresh asks it per candidate, and a field map holds ~1500 units
    // (as a list scan it was 13% of the loop's work at 500 players).
    private readonly HashSet<WorldUnit> _members = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(int, int), List<WorldUnit>> _cells = [];
    private readonly List<WorldUnit> _far = [];
    // The units with one uid, in Units order: a cast found its target by walking every unit of the map, several times per
    // cast (a tenth of the delayed-hit work at 200 players). A uid is set at creation (init).
    private readonly Dictionary<long, List<WorldUnit>> _byUid = [];

    /// <summary>The units every player of this map shows, however far (<see cref="WorldUnit.SeenFromAfar"/>).</summary>
    internal IReadOnlyList<WorldUnit> Far => _far;
    internal void AddFar(WorldUnit unit) => _far.Add(unit);

    public long SceneEntry => sceneEntry;
    public World World => world;
    public IReadOnlyList<WorldUnit> Units => _units;
    public bool Contains(WorldUnit unit) => _members.Contains(unit);

    /// <summary>The units of this map with <paramref name="uid"/>, in <see cref="Units"/> order (usually one).</summary>
    public IReadOnlyList<WorldUnit> WithUid(long uid) => _byUid.TryGetValue(uid, out var units) ? units : [];

    private static (int, int) CellOf(float x, float z) => ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(z / CellSize));

    internal void Add(WorldUnit unit)
    {
        unit.Clock = world.Clock;
        unit.Shards = world.Shards;
        _resting = false;
        _units.Add(unit);
        _members.Add(unit);
        if (!_byUid.TryGetValue(unit.Uid, out var same)) _byUid[unit.Uid] = same = [];
        same.Add(unit);
        unit.Cell = CellOf(unit.X, unit.Z);
        if (!_cells.TryGetValue(unit.Cell, out var list)) _cells[unit.Cell] = list = [];
        list.Add(unit);
    }

    internal void Remove(WorldUnit unit)
    {
        _units.Remove(unit);
        _members.Remove(unit);
        if (_byUid.TryGetValue(unit.Uid, out var same) && same.Remove(unit) && same.Count == 0) _byUid.Remove(unit.Uid);
        if (unit.SeenFromAfar) _far.Remove(unit);
        if (_cells.TryGetValue(unit.Cell, out var list)) list.Remove(unit);
    }

    /// <summary>Re-files a unit that moved; a unit not (or no longer) on this map is left alone.</summary>
    public void Moved(WorldUnit unit)
    {
        if (!_members.Contains(unit)) return; // still waiting to be added, or already removed: filing it would leave a ghost
        var cell = CellOf(unit.X, unit.Z);
        if (cell == unit.Cell) return;
        if (_cells.TryGetValue(unit.Cell, out var old)) old.Remove(unit);
        unit.Cell = cell;
        if (!_cells.TryGetValue(cell, out var list)) _cells[cell] = list = [];
        list.Add(unit);
    }

    /// <summary>Units in the cells overlapping a square of radius r around (x, z).</summary>
    public IEnumerable<WorldUnit> Near(float x, float z, float r)
    {
        var (x0, z0) = CellOf(x - r, z - r);
        var (x1, z1) = CellOf(x + r, z + r);
        for (int cx = x0; cx <= x1; cx++)
            for (int cz = z0; cz <= z1; cz++)
                if (_cells.TryGetValue((cx, cz), out var list))
                    foreach (var u in list) yield return u;
    }

    /// <summary>Appends the units within <paramref name="r"/> of (x, z) to <paramref name="into"/> without allocating.</summary>
    public void CollectNear(float x, float z, float r, List<WorldUnit> into)
    {
        float r2 = r * r;
        var (x0, z0) = CellOf(x - r, z - r);
        var (x1, z1) = CellOf(x + r, z + r);
        for (int cx = x0; cx <= x1; cx++)
            for (int cz = z0; cz <= z1; cz++)
                if (_cells.TryGetValue((cx, cz), out var list))
                    foreach (var u in list)
                    {
                        float dx = u.X - x, dz = u.Z - z;
                        if (dx * dx + dz * dz <= r2) into.Add(u);
                    }
    }

    // The tick's snapshot (a unit's tick may spawn or remove units), reused so a tick allocates nothing.
    private readonly List<WorldUnit> _ticking = [];

    /// <summary>Ticks of a map nobody is on between two passes over its resting units: once a second at 20 Hz.</summary>
    internal const int RestingTickEvery = 20;
    private bool _resting;
    private int _skipped;
    private int _dormantPhase;

    /// <summary>
    /// A field map keeps its monsters after its players leave, so a server ends up ticking every map anyone visited.
    /// While no player is on the map and every unit rested after the last pass, the map wakes once a second; that
    /// pass only moves the monsters' roam clocks (MonsterService.Dormant). Even when players are on the map, unseen
    /// resting monsters (no viewers, not walking/fighting/returning/marching) only advance their roam clock once a
    /// second instead of 20 times a second. A unit added or a player arriving wakes it straight away.
    /// </summary>
    public void Tick(GameTime time)
    {
        bool unseen = !world.HasPlayers(sceneEntry);
        if (unseen && _resting && ++_skipped < RestingTickEvery) return;
        _skipped = 0;
        bool tickDormant = unseen || _dormantPhase == 0;
        _dormantPhase = (_dormantPhase + 1) % RestingTickEvery;
        bool resting = unseen;
        _ticking.AddRange(_units);
        try
        {
            foreach (var unit in _ticking)
            {
                if (!tickDormant && unit.Resting) continue;
                unit.Tick(this, time);
                if (resting) resting = unit.Resting;
            }
        }
        finally { _ticking.Clear(); }
        _resting = resting;
    }
}
