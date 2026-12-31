using Romsg;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Maps;

/// <summary>What players see of each other; implemented with the client's AOI messages.</summary>
public interface IAoiSink
{
    /// <summary><paramref name="subject"/> became visible to <paramref name="viewer"/>.</summary>
    Task EnterAsync(GameSession viewer, GameSession subject);

    /// <summary><paramref name="subject"/>, already visible to <paramref name="viewer"/>, moved (or stopped).</summary>
    Task MoveAsync(GameSession viewer, GameSession subject, WalkReq walk);

    /// <summary><paramref name="subject"/>, visible to <paramref name="viewer"/>, turned in place.</summary>
    Task TurnAsync(GameSession viewer, GameSession subject, float face);

    /// <summary><paramref name="subject"/> is no longer visible to <paramref name="viewer"/>.</summary>
    Task LeaveAsync(GameSession viewer, GameSession subject);

    /// <summary>Server units that appeared for / disappeared from <paramref name="viewer"/>, in one message.</summary>
    Task UnitsChangedAsync(GameSession viewer, IReadOnlyList<WorldUnit> entered, IReadOnlyList<long> left);

    /// <summary>A unit visible to <paramref name="viewer"/> moved.</summary>
    Task UnitMoveAsync(GameSession viewer, MovementChangeNtf movement);

    /// <summary>A unit moved and every viewer in the list shows it (one move, many viewers).</summary>
    async Task UnitMoveManyAsync(IReadOnlyList<GameSession> viewers, MovementChangeNtf movement)
    {
        foreach (var viewer in viewers) await UnitMoveAsync(viewer, movement);
    }

    /// <summary><paramref name="subject"/> moved and every viewer in the list shows it (one move, many viewers).</summary>
    async Task MoveManyAsync(IReadOnlyList<GameSession> viewers, GameSession subject, WalkReq walk, MovementChangeNtf? movement)
    {
        foreach (var viewer in viewers)
            await (movement != null ? UnitMoveAsync(viewer, movement) : MoveAsync(viewer, subject, walk));
    }

    /// <summary>Owner-bound pet AOI operations. Default no-ops preserve existing unit-only sinks.</summary>
    Task PetEnterAsync(GameSession viewer, PetFollowerActor pet) => Task.CompletedTask;
    Task PetLeaveAsync(GameSession viewer, PetFollowerActor pet) => Task.CompletedTask;
    Task PetMoveAsync(GameSession viewer, GameSession owner, PetFollowerActor pet, WalkReq walk) => Task.CompletedTask;
    Task PetTurnAsync(GameSession viewer, PetFollowerActor pet, float face) => Task.CompletedTask;
}

/// <summary>
/// Players per scene (map) and who sees whom. Movement is client-authoritative: positions come from WALK.
/// Visibility is a radius check with a little hysteresis so walkers at the edge don't flicker, found through a
/// per-scene grid (a move looks at 3x3 cells, not at every player of the map), and directed: each viewer shows at
/// most its own <see cref="GameSession.ViewLimit"/> players, nearest first when several qualify at once; a viewer
/// that loses one refills from its neighbourhood. <see cref="GameSession.Visible"/> is what a client shows,
/// <see cref="GameSession.Observers"/> who shows it.
/// </summary>
public sealed partial class World(IAoiSink sink, GameLoop loop, ILogger<World> log)
{
    internal TimeProvider Clock => loop.Time;
    /// <summary>Stage E1 accounting, handed to each unit added to a map (WorldUnit.Shards).</summary>
    internal LoopShards? Shards => loop.Shards;
    internal long NowMs => loop.NowMs;
    internal void TrackDetached(string name, Func<Task> work) => loop.TrackRuntimeDetached(name, work);
    /// <summary>Awaited work on the loop of a map (GameLoop.OnMapAsync).</summary>
    internal Task OnMapAsync(long worldScene, Func<Task> work) => loop.OnMapAsync(worldScene, work);

    /// <summary>A player arriving on a map: <paramref name="work"/> runs on the map's loop with the session pinned to it
    /// (<see cref="GameSession.ArrivalShard"/>), the first attach of a login included (stage E1.4).</summary>
    internal async Task<bool> ArriveAsync(GameSession session, long worldScene, Func<Task<bool>> work)
    {
        if (loop.Shards is not { Enabled: true } shards || worldScene == 0) return await work();
        int shard = shards.ShardOf(worldScene);
        session.ArrivalShard = shard;
        try { return await shards.RunAsync(shard, work); }
        finally { session.ArrivalShard = null; }
    }
    /// <summary>Map units are the client's world coordinates (spawn 156,192 on a ~300-unit field).</summary>
    public const float ViewRadius = 60f;
    private const float LeaveRadius = ViewRadius + 8f;
    /// <summary>QS_LodLevelCtrl's highest player cap (PC Extreme); lower tiers are 39/49/79/99.</summary>
    public const int MaxViewLimit = 149;
    /// <summary>Grid cell edge: at least the leave radius, so a 3x3 block holds everything a move can affect.</summary>
    private const float CellSize = LeaveRadius;

    /// <summary>Each map's AOI (World.Dispatch.cs), under _sync. A session's own place in it is on the session
    /// (GameSession.AoiMember, AoiIndexed, AoiCell), so a move or a leave touches only its map.</summary>
    private readonly Dictionary<long, SceneAoi> _aoi = [];
    /// <summary>The runtime maps, created and dropped by the loops that own them (stage E2: on their own threads).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, MapInstance> _maps = [];
    private readonly Lock _mapsSync = new();
    private readonly object _sync = new();

    /// <summary>Persistent per-unit presentation follows its 31037 base for each newly entering viewer.</summary>
    public List<Func<GameSession, WorldUnit, Task>> UnitEntered { get; } = [];
    /// <summary>Player presentation follows its AOI base for each new viewer.</summary>
    public List<Func<GameSession, GameSession, Task>> PlayerEntered { get; } = [];
    /// <summary>Presentation owners release per-unit state after any removal path, including instance cleanup.</summary>
    public List<Func<WorldUnit, Task>> UnitRemoved { get; } = [];
    /// <summary>A runtime map left the world (a closed instance, a retired line), before its loop placement is dropped:
    /// state a service keeps per map on the map's loop goes now, without placing the map again.</summary>
    public SyncHook<long> MapRemoved { get; } = new("World.MapRemoved");

    private async Task AfterUnitEnteredAsync(GameSession viewer, WorldUnit unit)
    {
        long generation = viewer.SceneGeneration;
        foreach (var handler in UnitEntered)
        {
            if (viewer.SceneGeneration != generation || unit.Removed || !viewer.VisibleUnits.Contains(unit)) return;
            await Safe(viewer, () => handler(viewer, unit));
        }
    }

    // ---- server units (monsters...) ----

    /// <summary>The simulation of a map, created and put on the game loop's tick on first use.</summary>
    public MapInstance Map(long sceneEntry)
    {
        if (_maps.TryGetValue(sceneEntry, out var map)) return map;
        lock (_mapsSync)
        {
            if (_maps.TryGetValue(sceneEntry, out map)) return map;
            _maps[sceneEntry] = map = new MapInstance(sceneEntry, this);
            loop.Add(map);
        }
        return map;
    }

    /// <summary>The simulation of a map if it exists: a read that must not create (and put on the tick) a map that
    /// closed or never opened.</summary>
    public MapInstance? TryMap(long worldScene) => _maps.GetValueOrDefault(worldScene);

    /// <summary>Every server unit on every map.</summary>
    public IEnumerable<WorldUnit> AllUnits() => _maps.Values.SelectMany(m => m.Units);

    /// <summary>The server units of one runtime map (empty when it has none); never creates the map.</summary>
    public IReadOnlyList<WorldUnit> UnitsIn(long worldScene) => _maps.TryGetValue(worldScene, out var map) ? map.Units : [];

    /// <summary>The server units near a point of a runtime map (MapInstance.Near); never creates the map.</summary>
    public IEnumerable<WorldUnit> UnitsNear(long worldScene, float x, float z, float radius) =>
        _maps.TryGetValue(worldScene, out var map) ? map.Near(x, z, radius) : [];

    /// <summary>The unit is still on its map; never creates the map (a removed unit's map may be closed).</summary>
    public bool Holds(WorldUnit unit) => _maps.TryGetValue(unit.WorldScene, out var map) && map.Contains(unit);

    public async Task AddUnitAsync(WorldUnit unit)
    {
        loop.Shards?.TouchMap(unit.WorldScene, "world");
        var entered = new List<GameSession>();
        await unit.PresentationGate.WaitAsync();
        try
        {
            // Escort carts deliberately remove and re-add the same object in another scene.
            unit.Removed = false;
            Map(unit.WorldScene).Add(unit);
            List<GameSession> near;
            lock (_sync) near = [.. NearLocked(unit.WorldScene, unit.X, unit.Z)];
            // A session without a client is no viewer: it would wake and draw monsters nobody sees (World.Observable).
            foreach (var player in near.Where(p => p.ReceivesMessages && InRange(p, unit, ViewRadius)))
            {
                unit.Viewers.Add(player);
                player.VisibleUnits.Add(unit);
                await Safe(player, () => sink.UnitsChangedAsync(player, [unit], []));
                entered.Add(player);
            }
        }
        finally { unit.PresentationGate.Release(); }
        foreach (var player in entered)
            if (!unit.Removed && player.VisibleUnits.Contains(unit)) await AfterUnitEnteredAsync(player, unit);
    }

    /// <summary>
    /// Shows a unit to every player of its map from now on, past <see cref="ViewRadius"/>: what stands far off in a scene
    /// yet is part of what its players look at and aim at (the airship's enemy ships, 70 to 130 m off the deck; inferred:
    /// the client's AOI rule is the server's, and its cannon can only aim at a unit it shows).
    /// </summary>
    public async Task ShowFromAfarAsync(WorldUnit unit)
    {
        loop.Shards?.TouchMap(unit.WorldScene, "world");
        var entered = new List<GameSession>();
        await unit.PresentationGate.WaitAsync();
        try
        {
            if (unit.Removed || unit.SeenFromAfar) return;
            unit.SeenFromAfar = true;
            Map(unit.WorldScene).AddFar(unit);
            List<GameSession> everyone;
            lock (_sync) everyone = _aoi.TryGetValue(unit.WorldScene, out var aoi) ? [.. aoi.Grid.Values.SelectMany(list => list)] : [];
            foreach (var player in everyone)
            {
                if (!player.ReceivesMessages || !unit.Viewers.Add(player)) continue;
                player.VisibleUnits.Add(unit);
                await Safe(player, () => sink.UnitsChangedAsync(player, [unit], []));
                entered.Add(player);
            }
        }
        finally { unit.PresentationGate.Release(); }
        foreach (var player in entered)
            if (!unit.Removed && player.VisibleUnits.Contains(unit)) await AfterUnitEnteredAsync(player, unit);
    }

    public async Task RemoveUnitAsync(WorldUnit unit)
    {
        loop.Shards?.TouchMap(unit.WorldScene, "world");
        await unit.PresentationGate.WaitAsync();
        try
        {
            if (unit.Removed) return;
            unit.Removed = true;
            // A delayed corpse removal must not recreate a dungeon already disposed on exit.
            if (_maps.TryGetValue(unit.WorldScene, out var map)) map.Remove(unit);
            foreach (var player in unit.Viewers.ToList())
            {
                player.VisibleUnits.Remove(unit);
                await Safe(player, () => sink.UnitsChangedAsync(player, [], [unit.Uid]));
            }
            unit.Viewers.Clear();
        }
        finally { unit.PresentationGate.Release(); }
        foreach (var handler in UnitRemoved) await handler(unit);
    }

    /// <summary>
    /// The unit moved (its position is already updated): players still around get the movement, players it reached
    /// get it as a new unit, players it left lose it. <paramref name="except"/> moves it itself (a vehicle's driver).
    /// </summary>
    public async Task MoveUnitAsync(WorldUnit unit, MovementChangeNtf movement, GameSession? except = null)
    {
        loop.Shards?.TouchMap(unit.WorldScene, "world");
        List<GameSession>? entered = null;
        // The spatial index follows the new position at once: area hits look units up by cell (MapInstance.Near) and must
        // not miss one whose presentation is still waiting for the gate below.
        if (!unit.Removed && _maps.TryGetValue(unit.WorldScene, out var current)) current.Moved(unit); // never creates a map
        await unit.PresentationGate.WaitAsync();
        try
        {
            if (unit.Removed) return;
            Map(unit.WorldScene).Moved(unit);
            var candidates = UnitMoveCandidates(unit);
            List<GameSession>? movers = null;
            foreach (var player in candidates)
            {
                bool visible = unit.Viewers.Contains(player);
                if (!visible && player.ReceivesMessages && InRange(player, unit, ViewRadius))
                {
                    unit.Viewers.Add(player);
                    player.VisibleUnits.Add(unit);
                    await Safe(player, (sink, unit), static (p, state) => state.sink.UnitsChangedAsync(p, [state.unit], []));
                    (entered ??= []).Add(player);
                }
                else if (visible && !InRange(player, unit, LeaveRadius))
                {
                    unit.Viewers.Remove(player);
                    player.VisibleUnits.Remove(unit);
                    await Safe(player, (sink, unit.Uid), static (p, state) => state.sink.UnitsChangedAsync(p, [], [state.Uid]));
                }
                else if (visible && player != except) (movers ??= []).Add(player);
            }
            if (movers != null)
                await Safe(movers[0], (sink, movers, movement), static (_, batch) => batch.sink.UnitMoveManyAsync(batch.movers, batch.movement));
        }
        finally { unit.PresentationGate.Release(); }
        if (entered == null) return;
        foreach (var player in entered)
            if (!unit.Removed && player.VisibleUnits.Contains(unit)) await AfterUnitEnteredAsync(player, unit);
    }

    // Index puts each session in exactly one cell. Snapshot those cells in NearLocked order, then
    // append previous viewers outside them (including unindexed sessions) for their leave messages.
    private List<GameSession> UnitMoveCandidates(WorldUnit unit)
    {
        lock (_sync)
        {
            if (!_aoi.TryGetValue(unit.WorldScene, out var aoi)) return [.. unit.Viewers];
            var result = new List<GameSession>(unit.Viewers.Count);
            var (cx, cz) = Cell(unit.X, unit.Z);
            for (int dx = -1; dx <= 1; dx++)
                for (int dz = -1; dz <= 1; dz++)
                    if (aoi.Grid.TryGetValue((cx + dx, cz + dz), out var list)) result.AddRange(list);
            foreach (var p in unit.Viewers)
            {
                var (x, z) = p.AoiCell;
                if (p.AoiIndexed != aoi || Math.Abs((long)x - cx) > 1 || Math.Abs((long)z - cz) > 1)
                    result.Add(p);
            }
            return result;
        }
    }

    /// <summary>Sends a message about the unit to every player that shows it (HP change, attack...).</summary>
    public async Task ToUnitViewersAsync(WorldUnit unit, uint msgId, Google.Protobuf.IMessage body)
    {
        if (unit.Viewers.Count == 0) return;
        var viewers = unit.Viewers.ToArray();
        var prepared = new PreparedMessage(msgId, body); // serialized once for every viewer
        // A crowd shares the frame. Pass it as state instead of allocating a closure and delegate per viewer.
        foreach (var player in viewers) await Safe(player, prepared, static (viewer, frame) => viewer.SendPreparedAsync(frame));
    }

    /// <summary>Units the player should see from where it stands now, compared with what it shows.</summary>
    private async Task RefreshUnitsAsync(SceneAoi dispatch, GameSession player, List<WorldUnit> entered)
    {
        if (!player.ReceivesMessages || !_maps.TryGetValue(player.WorldScene, out var map)) return; // no viewer without a client
        List<long>? left = null;
        var candidates = dispatch.Candidates;
        int held = 0;
        try
        {
            dispatch.CollectCandidates(map, player, LeaveRadius);
            // Join/Move already hold their map's dispatch. Unit removal only takes PresentationGate, so
            // every base in this grouped 31037 reaches the client before its eventual leave.
            foreach (var (unit, _) in candidates)
            {
                await unit.PresentationGate.WaitAsync();
                held++;
            }
            foreach (var (unit, _) in candidates)
            {
                if (unit.Removed) continue;
                bool visible = player.VisibleUnits.Contains(unit);
                // A unit can be removed and re-added on another map while this refresh waits
                // for an earlier candidate's publication. The snapshot no longer admits it here.
                if (unit.WorldScene != player.WorldScene || player.WorldScene != map.SceneEntry || !map.Contains(unit))
                {
                    if (visible)
                    {
                        player.VisibleUnits.Remove(unit);
                        unit.Viewers.Remove(player);
                        (left ??= []).Add(unit.Uid);
                    }
                    continue;
                }
                if (!visible && InRange(player, unit, ViewRadius))
                {
                    player.VisibleUnits.Add(unit);
                    unit.Viewers.Add(player);
                    entered.Add(unit);
                }
                else if (visible && !InRange(player, unit, LeaveRadius))
                {
                    player.VisibleUnits.Remove(unit);
                    unit.Viewers.Remove(player);
                    (left ??= []).Add(unit.Uid);
                }
            }
            if (entered.Count > 0 || left != null)
                await Safe(player, (sink, entered, left), static (viewer, batch) => batch.sink.UnitsChangedAsync(viewer, batch.entered, batch.left ?? []));
        }
        finally
        {
            for (int i = held - 1; i >= 0; i--) candidates[i].Unit.PresentationGate.Release();
            dispatch.ForgetCandidates();
        }
    }

    /// <summary>Unit bases stay ordered under the AOI gates, but extension callbacks must not retain
    /// the player gate needed by room closure/Leave (C/D design L6). A preceding callback may unlink
    /// this viewer or remove another unit, so recheck visibility before each remaining notification.</summary>
    private async Task AfterUnitsEnteredAsync(GameSession player, List<WorldUnit> entered)
    {
        long generation = player.SceneGeneration;
        foreach (var unit in entered)
        {
            if (player.SceneGeneration != generation) return;
            if (!unit.Removed && player.VisibleUnits.Contains(unit)) await AfterUnitEnteredAsync(player, unit);
        }
    }

    private static bool InRange(GameSession player, WorldUnit unit, float radius)
    {
        if (unit.SeenFromAfar) return true;
        float dx = player.Position.X - unit.X, dz = player.Position.Z - unit.Z;
        return dx * dx + dz * dz <= radius * radius;
    }

    /// <summary>The session's player is now in its scene (after ENTITYSELF).</summary>
    public async Task JoinAsync(GameSession session, Func<bool>? current = null)
    {
        TouchMap(session);
        var entered = new List<WorldUnit>();
        var hold = await HoldAsync(session, joining: true);
        try { if (current?.Invoke() != false) await JoinCoreAsync(hold.Dispatch, session, entered); }
        finally { hold.Release(); }
        await AfterUnitsEnteredAsync(session, entered);
    }

    private async Task JoinCoreAsync(SceneAoi dispatch, GameSession session, List<WorldUnit> entered)
    {
        List<(GameSession Viewer, GameSession Subject)> enters = [];
        if (!_rebalancing) { _rebalancing = true; loop.Add(AoiRebalancer); }
        lock (_sync)
        {
            RemoveLocked(session, out _);
            session.Profile.PetActor?.AtOwner(session);
            session.Profile.PetActor?.Viewers.Clear();
            var aoi = AoiLocked(session.WorldScene);
            foreach (var other in ByDistance(session, NearLocked(session.WorldScene, session.Position.X, session.Position.Z)))
            {
                if (!InRange(session, other, ViewRadius)) continue;
                if (session.Visible.Count < session.ViewLimit && Observable(session, other)) { See(session, other); enters.Add((session, other)); }
                if (other.Visible.Count < other.ViewLimit && Observable(other, session)) { See(other, session); enters.Add((other, session)); }
            }
            aoi.Members.Add(session);
            session.AoiMember = aoi;
            Index(session);
        }
        log.LogInformation("{Name} joins scene {Scene}; sees {Count}", session.Role?.Name, session.SceneEntry, session.Visible.Count);
        foreach (var (viewer, subject) in enters) await EnterPlayerAsync(viewer, subject);
        if (session.Profile.PetActor is { } pet) await EnterPetAsync(session, pet);
        await RefreshUnitsAsync(dispatch, session, entered);
    }

    /// <summary>
    /// After a silent reconnect the client destroyed every server unit (LC_UnitManager.DestroyAllServerUnit): re-send
    /// the enter of each player, pet and unit this session already shows, to this viewer only. Membership is server
    /// truth and stays as it is, so nobody else sees a leave or a second enter.
    /// </summary>
    public async Task ReplayViewAsync(GameSession session, Func<bool>? current = null)
    {
        TouchMap(session);
        var units = new List<WorldUnit>();
        var hold = await HoldAsync(session);
        try { if (current?.Invoke() != false) await ReplayViewCoreAsync(session, units); }
        finally { hold.Release(); }
        await AfterUnitsEnteredAsync(session, units);
    }

    private async Task ReplayViewCoreAsync(GameSession session, List<WorldUnit> units)
    {
        List<GameSession> players;
        PetFollowerActor? ownPet;
        lock (_sync)
        {
            if (!Joined(session)) return;
            players = [.. ByDistance(session, session.Visible)];
            ownPet = session.Profile.PetActor is { } pet && pet.Viewers.Contains(session) ? pet : null;
        }
        foreach (var other in players)
        {
            bool shown;
            lock (_sync) shown = session.Visible.Contains(other);
            if (shown) await EnterPlayerAsync(session, other);
        }
        if (ownPet != null) await Safe(session, () => sink.PetEnterAsync(session, ownPet));
        var candidates = session.VisibleUnits.OrderBy(unit => unit.Uid).ToArray();
        var held = new List<WorldUnit>(candidates.Length);
        try
        {
            foreach (var unit in candidates)
            {
                await unit.PresentationGate.WaitAsync();
                held.Add(unit);
            }
            foreach (var unit in candidates)
                if (!unit.Removed && session.VisibleUnits.Contains(unit) && unit.WorldScene == session.WorldScene)
                    units.Add(unit);
            if (units.Count > 0) await Safe(session, () => sink.UnitsChangedAsync(session, units, []));
        }
        finally
        {
            for (int i = held.Count - 1; i >= 0; i--) held[i].PresentationGate.Release();
        }
    }

    /// <summary>Replace the deployed actor without spawning before the owner enters the world.</summary>
    public async Task SetPetAsync(GameSession owner, PetFollowerActor? next)
    {
        // A login's pet: the role has never joined a map, so nothing on one shows it yet (the join does).
        lock (_sync)
            if (owner.Owner?.State == Game.Ownership.RoleOwnerState.Loading && owner.AoiMember == null && owner.Profile.PetActor == null)
            {
                owner.Profile.PetActor = next;
                return;
            }
        TouchMap(owner);
        var hold = await HoldAsync(owner);
        try { await SetPetCoreAsync(owner, next); }
        finally { hold.Release(); }
    }

    private async Task SetPetCoreAsync(GameSession owner, PetFollowerActor? next)
    {
        PetFollowerActor? previous;
        List<GameSession> oldViewers, newViewers;
        lock (_sync)
        {
            previous = owner.Profile.PetActor;
            if (ReferenceEquals(previous, next)) return;
            oldViewers = previous?.Viewers.ToList() ?? [];
            previous?.Viewers.Clear();
            owner.Profile.PetActor = next;
            bool joined = Joined(owner);
            if (joined && next != null)
            {
                next.AtOwner(owner);
                newViewers = [owner, .. owner.Observers];
                foreach (var viewer in newViewers) next.Viewers.Add(viewer);
            }
            else newViewers = [];
        }
        // remove a bound pet before replacing it; create only with owner visible.
        if (previous != null)
            foreach (var viewer in oldViewers) await Safe(viewer, () => sink.PetLeaveAsync(viewer, previous));
        if (next != null)
            foreach (var viewer in newViewers) await Safe(viewer, () => sink.PetEnterAsync(viewer, next));
    }

    private async Task EnterPlayerAsync(GameSession viewer, GameSession subject)
    {
        await Safe(viewer, (sink, subject), static (p, state) => state.sink.EnterAsync(p, state.subject));
        foreach (var handler in PlayerEntered)
            await Safe(viewer, (handler, subject), static (p, state) => state.handler(p, state.subject));
        if (subject.Profile.PetActor is { } pet) await EnterPetAsync(viewer, pet);
    }

    private async Task EnterPetAsync(GameSession viewer, PetFollowerActor pet)
    {
        lock (_sync) pet.Viewers.Add(viewer);
        await Safe(viewer, (sink, pet), static (p, state) => state.sink.PetEnterAsync(p, state.pet));
    }

    private async Task LeavePlayerAsync(GameSession viewer, GameSession subject)
    {
        if (subject.Profile.PetActor is { } pet)
        {
            lock (_sync) pet.Viewers.Remove(viewer);
            await Safe(viewer, (sink, pet), static (p, state) => state.sink.PetLeaveAsync(p, state.pet));
        }
        await Safe(viewer, (sink, subject), static (p, state) => state.sink.LeaveAsync(p, state.subject));
    }

    public async Task MoveAsync(GameSession session, WalkReq walk, bool forceTeleport = false, MovementChangeNtf? movement = null)
    {
        TouchMap(session);
        var entered = new List<WorldUnit>();
        var hold = await HoldAsync(session);
        try { await MoveCoreAsync(hold.Dispatch, session, walk, forceTeleport, movement, entered); }
        finally
        {
            hold.Dispatch.ForgetMoveWork();
            hold.Release();
        }
        await AfterUnitsEnteredAsync(session, entered);
    }

    internal enum Change { Enter, Move, Leave }

    private async Task MoveCoreAsync(SceneAoi dispatch, GameSession session, WalkReq walk, bool forceTeleport, MovementChangeNtf? movement,
        List<WorldUnit> entered)
    {
        // In order: for each nearby player, its view of the mover, then the mover's view of it (an enter both ways
        // keeps the old "they enter, then I enter" order; a leave likewise). Refills of viewers that lost an edge
        // follow the removals.
        var work = dispatch.MoveWork;
        work.Clear();
        lock (_sync)
        {
            if (!Joined(session)) return;
            session.Profile.PetActor?.Follow(session, walk, forceTeleport);
            Index(session);
            List<GameSession>? refill = null;
            const float leave2 = LeaveRadius * LeaveRadius, view2 = ViewRadius * ViewRadius;
            // 1. Existing edges: observers get the move or lose the mover; players the mover shows may leave.
            dispatch.MoveEdges.Clear();
            dispatch.MoveEdges.AddRange(session.Observers);
            foreach (var other in dispatch.MoveEdges)
            {
                if (Distance2(session, other) > leave2 || !Observable(other, session)) { Unsee(other, session); work.Add((other, session, Change.Leave)); (refill ??= []).Add(other); }
                else work.Add((other, session, Change.Move));
            }
            dispatch.MoveEdges.Clear();
            dispatch.MoveEdges.AddRange(session.Visible);
            foreach (var other in dispatch.MoveEdges)
                if (Distance2(session, other) > leave2 || !Observable(session, other)) { Unsee(session, other); work.Add((session, other, Change.Leave)); (refill ??= []).Add(session); }
            // 2. New edges, nearest first, only where a cap still has room: a saturated crowd sorts nothing.
            bool selfRoom = session.Visible.Count < session.ViewLimit;
            List<(GameSession Player, float D2)>? fresh = null;
            foreach (var other in NearLocked(session.WorldScene, session.Position.X, session.Position.Z))
            {
                if (other == session) continue;
                bool theyCan = other.Visible.Count < other.ViewLimit && !other.Visible.Contains(session) && Observable(other, session);
                bool iCan = selfRoom && !session.Visible.Contains(other) && Observable(session, other);
                if (!theyCan && !iCan) continue;
                float d2 = Distance2(session, other);
                if (d2 <= view2) (fresh ??= []).Add((other, d2));
            }
            if (fresh != null)
                foreach (var (other, _) in fresh.OrderBy(x => x.D2).ThenBy(x => Key(x.Player)))
                {
                    if (other.Visible.Count < other.ViewLimit && !other.Visible.Contains(session) && Observable(other, session))
                    { See(other, session); work.Add((other, session, Change.Enter)); }
                    if (session.Visible.Count < session.ViewLimit && !session.Visible.Contains(other) && Observable(session, other))
                    { See(session, other); work.Add((session, other, Change.Enter)); }
                }
            if (refill != null)
                foreach (var viewer in refill.Distinct())
                    foreach (var added in RefillLocked(viewer)) work.Add((viewer, added, Change.Enter));
        }
        await RefreshUnitsAsync(dispatch, session, entered);
        // Each viewer gets at most one of enter/move/leave about the mover, so the moves can go out as one batch
        // (serialized once) without reordering anything a single client sees.
        var movers = dispatch.MoveMovers;
        movers.Clear();
        foreach (var (viewer, subject, kind) in work)
        {
            switch (kind)
            {
                case Change.Enter: await EnterPlayerAsync(viewer, subject); break;
                case Change.Move: movers.Add(viewer); break;
                case Change.Leave: await LeavePlayerAsync(viewer, subject); break;
            }
        }
        if (movers.Count > 0)
        {
            try { await sink.MoveManyAsync(movers, session, walk, movement); }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                log.LogDebug("AOI move fan-out from {Name} failed: {Error}", session.Role?.Name, e.Message);
            }
            if (session.Profile.PetActor is { HasUpdate: true } movedPet)
                foreach (var viewer in movers)
                    await Safe(viewer, (sink, session, movedPet, walk), static (p, s) => s.sink.PetMoveAsync(p, s.session, s.movedPet, s.walk));
        }
        if (session.Profile.PetActor is { HasUpdate: true } selfPet)
            await Safe(session, (sink, selfPet, walk), static (p, s) => s.sink.PetMoveAsync(p, p, s.selfPet, s.walk));
    }

    public async Task TurnAsync(GameSession session, float face)
    {
        TouchMap(session);
        var hold = await HoldAsync(session);
        try { await TurnCoreAsync(session, face); }
        finally { hold.Release(); }
    }

    private async Task TurnCoreAsync(GameSession session, float face)
    {
        List<GameSession> watchers;
        PetFollowerActor? pet;
        bool petTurned;
        lock (_sync)
        {
            watchers = [.. session.Observers];
            pet = session.Profile.PetActor;
            petTurned = pet?.Turn(face) ?? false;
        }
        foreach (var viewer in watchers) await Safe(viewer, () => sink.TurnAsync(viewer, session, face));
        if (pet == null || !petTurned) return;
        foreach (var viewer in pet.Viewers.ToList())
            await Safe(viewer, () => sink.PetTurnAsync(viewer, pet, face));
    }

    /// <summary>The player left the scene (disconnect, logout, role switch, map change).</summary>
    public async Task LeaveAsync(GameSession session, Func<bool>? current = null)
    {
        // Nothing to leave on a map that is gone (a private room an earlier step closed): holding its gate would bring its
        // AOI back, and placing it on a loop again. Without an AOI no join to it is in flight either. A role still loading
        // (a login's first scene) has never joined its saved map, and its first join comes after this leave.
        lock (_sync)
            if (session.AoiMember == null && session.AoiIndexed == null
                && (!_aoi.ContainsKey(session.WorldScene) || session.Owner?.State == Game.Ownership.RoleOwnerState.Loading)) return;
        TouchMap(session);
        var hold = await HoldAsync(session);
        try { if (current?.Invoke() != false) await LeaveCoreAsync(session); }
        finally { hold.Release(); }
    }

    private async Task LeaveCoreAsync(GameSession session)
    {
        List<GameSession> watchers;
        List<GameSession> petViewers;
        PetFollowerActor? pet;
        List<(GameSession Viewer, GameSession Subject)> refills = [];
        lock (_sync)
        {
            if (!RemoveLocked(session, out watchers)) return;
            pet = session.Profile.PetActor;
            petViewers = pet?.Viewers.ToList() ?? [];
            pet?.Viewers.Clear();
            foreach (var viewer in watchers)
                foreach (var added in RefillLocked(viewer)) refills.Add((viewer, added));
        }
        log.LogInformation("{Name} leaves scene {Scene}", session.Role?.Name, session.SceneEntry);
        // LC_Unit_Pet.OnCreateOver binds a positive owner without a nil guard.
        if (pet != null)
            foreach (var viewer in petViewers) await Safe(viewer, () => sink.PetLeaveAsync(viewer, pet));
        foreach (var viewer in watchers) await Safe(viewer, () => sink.LeaveAsync(viewer, session));
        foreach (var (viewer, subject) in refills) await EnterPlayerAsync(viewer, subject);
    }

    /// <summary>
    /// 30005 / 30007: the client's player cap. A lower cap drops the farthest shown players; a higher one fills
    /// from the neighbourhood. Zero or absent keeps the current cap.
    /// </summary>
    public async Task SetViewLimitAsync(GameSession viewer, ulong requested)
    {
        if (requested == 0) return;
        TouchIndexed(viewer);
        var hold = await HoldAsync(viewer);
        try
        {
            List<GameSession> dropped = [], added = [];
            lock (_sync)
            {
                viewer.ViewLimit = (int)Math.Min(requested, (ulong)MaxViewLimit);
                if (viewer.AoiIndexed == null) return; // not in a scene yet: the join applies the cap
                foreach (var subject in viewer.Visible.OrderByDescending(p => Distance2(viewer, p)).ThenByDescending(Key)
                             .Take(Math.Max(0, viewer.Visible.Count - viewer.ViewLimit)).ToList())
                { Unsee(viewer, subject); dropped.Add(subject); }
                added.AddRange(RefillLocked(viewer));
            }
            foreach (var subject in dropped) await LeavePlayerAsync(viewer, subject);
            foreach (var subject in added) await EnterPlayerAsync(viewer, subject);
        }
        finally { hold.Release(); }
    }

    // ---- nearest-first rebalancing at the cap ----

    /// <summary>A closer player outside a full view replaces the farthest shown one only when it is this much
    /// nearer (map units), so two players circling at the edge of a crowd do not swap every second.</summary>
    internal const float RebalanceMargin = 5f;
    /// <summary>Swaps per viewer per pass: a crowd rushing in converges over a few seconds instead of one burst.</summary>
    internal const int RebalanceSwapsPerPass = 10;
    /// <summary>Each viewer is revisited once a second; the viewers are spread over the 20 ticks of that second.</summary>
    private const int RebalanceSlots = 20;
    private bool _rebalancing;
    private Rebalancer? _rebalancer;

    /// <summary>The rebalancing ticker (registered with the first join).</summary>
    internal IShardTicker AoiRebalancer => _rebalancer ??= new Rebalancer(this);

    /// <summary>One loop's rebalancing (stage E1.3): its slot in the second and the maps it is still sending for.</summary>
    private sealed class RebalancePass
    {
        public int Slot, Running;
    }

    private readonly ShardLocal<RebalancePass> _rebalance = new(loop, () => new());

    /// <summary>Each loop rebalances the players it owns, on their maps: a crowded map on one loop no longer holds the
    /// rebalancing of every other map.</summary>
    private sealed class Rebalancer(World world) : IShardTicker
    {
        public TimeSpan Interval => TimeSpan.Zero;
        public void Tick(GameTime time) => world.TickShards(this, time);
        public void Tick(GameTime time, ShardView shard) => world.RebalanceShard(shard);
    }

    private void TickShards(IShardTicker ticker, GameTime time) => loop.TickShards(ticker, time);

    private void RebalanceShard(ShardView shard)
    {
        var pass = _rebalance[shard.Shard];
        int slot = pass.Slot;
        pass.Slot = (slot + 1) % RebalanceSlots;
        if (Volatile.Read(ref pass.Running) != 0) return; // the previous slot is still sending; its viewers wait a second
        // With the split on, the world loop owns only players between maps (their views are rebuilt on the join).
        if (shard.IsWorld && loop.Shards?.Enabled == true) return;
        SortedDictionary<long, List<GameSession>>? candidates = null;
        lock (_sync)
            foreach (var viewer in shard.Players)
                if ((int)((ulong)Key(viewer) % RebalanceSlots) == slot && !viewer.SceneLoading
                    && viewer.AoiIndexed is { } aoi && aoi.WorldScene == viewer.WorldScene && Overfull(viewer, _ => true))
                {
                    candidates ??= [];
                    if (!candidates.TryGetValue(aoi.WorldScene, out var viewers)) candidates[aoi.WorldScene] = viewers = [];
                    viewers.Add(viewer);
                }
        if (candidates == null) return;
        // Counted inside the work: a pass the loop refuses (stopping) or that fails before it starts never holds the
        // count, so it cannot stop this loop's rebalancing for good.
        foreach (var (scene, viewers) in candidates)
            loop.TrackRuntimeDetached(scene, "aoi rebalance", async () =>
            {
                Interlocked.Increment(ref pass.Running);
                try { await RebalanceSceneAsync(scene, viewers, _ => true); }
                finally { Interlocked.Decrement(ref pass.Running); }
            });
    }

    /// <summary>
    /// Admission is nearest-first, but a view that filled up keeps whoever came first: a player who walks up to a
    /// saturated viewer (a siege, a crowded square) stayed a name board while someone at the edge kept the full
    /// model. Each pass swaps the farthest shown players for nearer ones beyond the margin.
    /// </summary>
    internal async Task<int> RebalanceAsync(Func<GameSession, bool> include)
    {
        // One pass over the players finds the viewers with a full view, by map; only those maps are held. Holding every
        // map and walking every player for each one cost maps x players per tick (13x the time for 5x the players).
        var candidates = new SortedDictionary<long, List<GameSession>>();
        lock (_sync)
            foreach (var aoi in _aoi.Values)
                foreach (var viewer in aoi.Members)
                    if (ReferenceEquals(viewer.AoiIndexed, aoi) && Overfull(viewer, include))
                    {
                        if (!candidates.TryGetValue(aoi.WorldScene, out var viewers)) candidates[aoi.WorldScene] = viewers = [];
                        viewers.Add(viewer);
                    }
        int total = 0;
        foreach (var (scene, viewers) in candidates) total += await RebalanceSceneAsync(scene, viewers, include);
        return total;
    }

    private static bool Overfull(GameSession viewer, Func<GameSession, bool> include) =>
        viewer.ReceivesMessages && viewer.Visible.Count >= viewer.ViewLimit && include(viewer);

    /// <summary>One map's pass, under that map's dispatch only.</summary>
    private async Task<int> RebalanceSceneAsync(long scene, List<GameSession> viewers, Func<GameSession, bool> include)
    {
        loop.Shards?.TouchMap(scene, "world");
        var hold = await HoldSceneAsync(scene);
        try
        {
            List<(GameSession Viewer, GameSession Out, GameSession In)> swaps = [];
            lock (_sync)
            {
                // Checked again under the hold: a viewer may have moved or seen others change while it was taken.
                foreach (var viewer in viewers)
                    if (viewer.AoiIndexed?.WorldScene == scene && Overfull(viewer, include))
                        RebalanceLocked(viewer, scene, swaps);
            }
            foreach (var (viewer, gone, came) in swaps)
            {
                await LeavePlayerAsync(viewer, gone);
                await EnterPlayerAsync(viewer, came);
            }
            return swaps.Count;
        }
        finally { hold.Release(); }
    }

    private void RebalanceLocked(GameSession viewer, long scene, List<(GameSession, GameSession, GameSession)> swaps)
    {
        const float view2 = ViewRadius * ViewRadius;
        List<(GameSession Player, float D)>? closer = null;
        float farthest = 0;
        foreach (var shown in viewer.Visible) farthest = MathF.Max(farthest, Distance2(viewer, shown));
        float bar = MathF.Sqrt(farthest) - RebalanceMargin;
        if (bar <= 0) return;
        foreach (var other in NearLocked(scene, viewer.Position.X, viewer.Position.Z))
        {
            if (other == viewer || viewer.Visible.Contains(other) || !Observable(viewer, other)) continue;
            float d2 = Distance2(viewer, other);
            if (d2 > view2 || d2 >= bar * bar) continue;
            (closer ??= []).Add((other, MathF.Sqrt(d2)));
        }
        if (closer == null) return;
        var incoming = closer.OrderBy(x => x.D).ThenBy(x => Key(x.Player)).Take(RebalanceSwapsPerPass).ToList();
        var outgoing = viewer.Visible.Select(p => (Player: p, D: MathF.Sqrt(Distance2(viewer, p))))
            .OrderByDescending(x => x.D).ThenByDescending(x => Key(x.Player)).Take(incoming.Count).ToList();
        for (int i = 0; i < incoming.Count && i < outgoing.Count; i++)
        {
            if (incoming[i].D + RebalanceMargin >= outgoing[i].D) break;
            Unsee(viewer, outgoing[i].Player);
            See(viewer, incoming[i].Player);
            swaps.Add((viewer, outgoing[i].Player, incoming[i].Player));
        }
    }

    /// <summary>Players whose clients currently show <paramref name="session"/> (its observers).</summary>
    public List<GameSession> Viewers(GameSession session)
    {
        lock (_sync) return [.. session.Observers];
    }

    // AoiMember is updated together with Members under _sync. Check both players in one snapshot
    // without copying the entire scene twice for each prospective PvP target.
    internal bool BothOnMap(long scene, GameSession first, GameSession second)
    {
        lock (_sync) return _aoi.TryGetValue(scene, out var aoi) && first.AoiMember == aoi && second.AoiMember == aoi;
    }

    /// <summary>Is any player with a client on the runtime map (without copying the list, for the map tick). Sessions without
    /// one (in-process bots) do not count: a map with only them rests like an empty one, as their units have no viewer.</summary>
    public bool HasPlayers(long worldScene)
    {
        lock (_sync) return _aoi.TryGetValue(worldScene, out var aoi) && aoi.Members.Exists(member => member.ReceivesMessages);
    }

    public IReadOnlyList<GameSession> PlayersIn(long sceneEntry)
    {
        lock (_sync) return _aoi.TryGetValue(sceneEntry, out var aoi) ? aoi.Members.ToList() : [];
    }

    /// <summary>Release an empty private instance and its ticker after its owner leaves.</summary>
    public void RemoveInstance(long instanceId)
    {
        TryRemoveInstance(instanceId);
    }

    /// <summary>Stage E1 accounting for work that changes nothing before the player is on a map: a loading player (on the
    /// world loop) is not a touch, and its map is not placed.</summary>
    private void TouchIndexed(GameSession session)
    {
        if (loop.Shards is { } shards && session.AoiIndexed is { } aoi) shards.TouchMap(aoi.WorldScene, "world");
    }

    /// <summary>Stage E1 accounting (LoopShards): work changed the map of this player.</summary>
    private void TouchMap(GameSession session)
    {
        if (loop.Shards is { } shards && session.SceneEntry != 0) shards.TouchMap(session.WorldScene, "world");
    }

    public bool TryRemoveInstance(long instanceId)
    {
        if (instanceId == 0) return false;
        lock (_sync)
            if (_aoi.TryGetValue(instanceId, out var aoi) && aoi.Members.Count != 0) return false;
        MapInstance? map;
        lock (_mapsSync) // the check and the removal at once: a map loop may be opening the same instance (E2)
        {
            if (_maps.TryGetValue(instanceId, out map) && map.Units.Count != 0) return false;
            if (map != null) _maps.TryRemove(instanceId, out _);
        }
        if (map != null) loop.Remove(map);
        try { MapRemoved.Invoke(instanceId); }
        finally
        {
            // A failing listener must not leave the map half removed (its ticker is gone already).
            loop.Shards?.Unplace(instanceId);
            lock (_sync) ForgetAoiLocked(instanceId);
        }
        return true;
    }

    /// <param name="watchers">The players that showed <paramref name="session"/> and must be told it left.</param>
    private static bool RemoveLocked(GameSession session, out List<GameSession> watchers)
    {
        watchers = [.. session.Observers];
        foreach (var other in watchers) other.Visible.Remove(session);
        session.Observers.Clear();
        foreach (var other in session.Visible)
        {
            other.Observers.Remove(session);
            other.Profile.PetActor?.Viewers.Remove(session);
        }
        session.Visible.Clear();
        Unindex(session);
        // The client drops its units on a map change itself; just forget what this player was shown.
        foreach (var unit in session.VisibleUnits) unit.Viewers.Remove(session);
        session.VisibleUnits.Clear();
        if (session.AoiMember is not { } aoi) return false;
        session.AoiMember = null;
        return aoi.Members.Remove(session);
    }

    private static void See(GameSession viewer, GameSession subject) { viewer.Visible.Add(subject); subject.Observers.Add(viewer); }
    private static void Unsee(GameSession viewer, GameSession subject) { viewer.Visible.Remove(subject); subject.Observers.Remove(viewer); }

    /// <summary>A viewer below its cap takes the nearest players in range it does not show yet.</summary>
    private List<GameSession> RefillLocked(GameSession viewer)
    {
        var added = new List<GameSession>();
        if (viewer.Visible.Count >= viewer.ViewLimit || viewer.AoiIndexed is not { } aoi) return added;
        // A departure can trigger a refill for every remaining observer. Most already show every
        // nearby player. Sort only missing, in-range candidates, keeping policy checks nearest-first.
        List<GameSession>? candidates = null;
        foreach (var other in NearLocked(aoi.WorldScene, viewer.Position.X, viewer.Position.Z))
            if (other != viewer && !viewer.Visible.Contains(other) && InRange(viewer, other, ViewRadius))
                (candidates ??= []).Add(other);
        if (candidates == null) return added;
        foreach (var other in ByDistance(viewer, candidates))
        {
            if (viewer.Visible.Count >= viewer.ViewLimit) break;
            if (!Observable(viewer, other)) continue;
            See(viewer, other);
            added.Add(other);
        }
        return added;
    }

    /// <summary>Nearest first; ties by role id, so admission at a cap is deterministic.</summary>
    private static IEnumerable<GameSession> ByDistance(GameSession from, IEnumerable<GameSession> players) =>
        players.OrderBy(p => Distance2(from, p)).ThenBy(Key);

    private static long Key(GameSession p) => p.Role?.Id ?? 0;

    private static (int X, int Z) Cell(float x, float z) => ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(z / CellSize));

    private void Index(GameSession session)
    {
        long scene = session.WorldScene;
        var cell = Cell(session.Position.X, session.Position.Z);
        if (session.AoiIndexed is { } old)
        {
            if (old.WorldScene == scene && session.AoiCell == cell) return;
            Unindex(session);
        }
        var aoi = AoiLocked(scene);
        if (!aoi.Grid.TryGetValue(cell, out var list)) aoi.Grid[cell] = list = [];
        list.Add(session);
        session.AoiIndexed = aoi;
        session.AoiCell = cell;
    }

    /// <summary>The map's AOI stays when its grid empties: an operation may hold its gate (World.Dispatch.cs), and
    /// only TryRemoveInstance drops it.</summary>
    private static void Unindex(GameSession session)
    {
        if (session.AoiIndexed is not { } aoi) return;
        session.AoiIndexed = null;
        if (aoi.Grid.TryGetValue(session.AoiCell, out var list))
        {
            list.Remove(session);
            if (list.Count == 0) aoi.Grid.Remove(session.AoiCell);
        }
    }

    /// <summary>The session joined the map it is on.</summary>
    private static bool Joined(GameSession session) => session.AoiMember?.WorldScene == session.WorldScene;

    /// <summary>Players of the scene in the 3x3 cells around a point (a superset of everyone within the leave radius).</summary>
    /// <summary>Appends the players of a world scene within <paramref name="radius"/> of (x, z) to <paramref name="into"/>,
    /// from the AOI grid and without allocating (aura ticks run several times a second).</summary>
    public void CollectPlayers(long scene, float x, float z, float radius, List<GameSession> into)
    {
        float r2 = radius * radius;
        lock (_sync)
        {
            if (!_aoi.TryGetValue(scene, out var aoi)) return;
            var grid = aoi.Grid;
            var (x0, z0) = Cell(x - radius, z - radius);
            var (x1, z1) = Cell(x + radius, z + radius);
            for (int cx = x0; cx <= x1; cx++)
                for (int cz = z0; cz <= z1; cz++)
                    if (grid.TryGetValue((cx, cz), out var list))
                        foreach (var p in list)
                        {
                            float dx = p.Position.X - x, dz = p.Position.Z - z;
                            if (dx * dx + dz * dz <= r2) into.Add(p);
                        }
        }
    }

    private IEnumerable<GameSession> NearLocked(long scene, float x, float z)
    {
        if (!_aoi.TryGetValue(scene, out var aoi)) yield break;
        var grid = aoi.Grid;
        var (cx, cz) = Cell(x, z);
        for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
                if (grid.TryGetValue((cx + dx, cz + dz), out var list))
                    foreach (var p in list) yield return p;
    }

    private static float Distance2(GameSession a, GameSession b)
    {
        float dx = a.Position.X - b.Position.X, dz = a.Position.Z - b.Position.Z;
        return dx * dx + dz * dz;
    }

    private static bool InRange(GameSession a, GameSession b, float radius)
    {
        float dx = a.Position.X - b.Position.X, dz = a.Position.Z - b.Position.Z;
        return dx * dx + dz * dz <= radius * radius;
    }

    /// <summary>A send to one viewer must not stop updates to the others (its socket may be closing).</summary>
    private Task Safe(GameSession viewer, Func<Task> send) => Safe(viewer, send, static (_, work) => work());

    private async Task Safe<T>(GameSession viewer, T state, Func<GameSession, T, Task> send)
    {
        try { await send(viewer, state); }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            log.LogDebug("AOI send to {Name} failed: {Error}", viewer.Role?.Name, e.Message);
        }
    }
}
