using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;

using static Ro3Emu.Server.Game.TerritoryWarsService;

namespace Ro3Emu.Server.Game;

public sealed partial class FactionWorldService
{
    private const int SupplyCurrency = 133;
    private readonly SemaphoreSlim _worldGate = new(1, 1);
    private readonly HashSet<long> _worldMapsLoaded = [];
    private readonly Dictionary<long, WorldPickupUnit> _worldPickups = [];
    private readonly Dictionary<int, MonsterUnit> _worldActivities = [];
    private readonly Dictionary<int, long> _worldActivityOrdinals = [];
    /// <summary>The respawn time each waiting land activity's timer is armed for.</summary>
    private readonly Dictionary<int, long> _worldActivityArmed = [];
    internal IReadOnlyDictionary<int, long> ArmedWorldActivities => _worldActivityArmed;
    /// <summary>Respawn timers armed for land activities (tests: one per respawn time).</summary>
    internal long WorldActivityArms { get; private set; }
    private long _nextWorldPickupUid;
    private long _worldGeneration;

    private sealed class WorldPickupUnit : WorldUnit
    {
        public required int NpcId { get; init; }
        public required int Amount { get; init; }
        public required int InteractionId { get; init; }
        public long DropId { get; init; }
        public string Slot { get; init; } = "";
        public long Ordinal { get; init; }
        public int RespawnSeconds { get; init; }
        public bool Taken { get; set; }

        public override EntityBase Entity() => new()
        {
            Uuid = (ulong)Uid, EntityTemplateID = (ulong)NpcId, EntityType = 2,
            State = EntityState.Alive, NotifyType = EntityBase.Types.NotifyType.All,
            MovementInfo = new MovementInfo
            {
                Pos = Pos, Face = Face, ServerTime = NowMs,
                MoveType = MovementType.MoveTypeNone
            },
        };
    }

    private bool IsWorldTerritory(long sceneId) => _data.Row("MapConfig", sceneId) is { } map
        && GameData.Int(map, "_iSceneType") == 8 && Zones.Any(z => GameData.Int(z, "_iMapID") == sceneId);

    /// <summary>
    /// Public-world camp combat is confined to configured territory PvP maps. The attacker chooses Free or Guild;
    /// Peace cannot initiate, and guildmates cannot damage each other (inferred allegiance rule).
    /// </summary>
    public bool WorldHostile(GameSession a, GameSession b)
    {
        if (a.Role == null || b.Role == null || a.Role.Id == b.Role.Id || a.SceneLoading || b.SceneLoading
            || a.InstanceId != 0 || b.InstanceId != 0 || a.LineNumber != 1 || b.LineNumber != 1
            || a.WorldScene != b.WorldScene || !IsWorldTerritory(a.SceneEntry)
            || _data.Row("MapConfig", a.SceneEntry) is not { } map || !map.TryGetProperty("_kPVPMod", out var modes)
            || modes.ValueKind != JsonValueKind.Array || modes.GetArrayLength() == 0) return false;
        long ag = Own(a)?.Id ?? 0, bg = Own(b)?.Id ?? 0;
        if (ag != 0 && ag == bg) return false;
        int camp = a.Instances.TerritoryWars?.Camp ?? LoadRole(a.Role.Id).Camp;
        return camp == (int)EPvpRoleCampNum.Free || camp == (int)EPvpRoleCampNum.Guild && ag != 0;
    }

    /// <summary>The role's territory camp (EPvpRoleCampNum), Peace before its territory state is loaded.</summary>
    public int WorldCampOf(GameSession s) => s.Instances.TerritoryWars?.Camp ?? (int)EPvpRoleCampNum.Peace;

    /// <summary>The killer defeated a player of another guild in the territory world (the Faction Quest's 101023
    /// "Defeat players from other guilds"): a WorldHostile pair, both in a guild (inferred).</summary>
    public bool WorldRivals(GameSession killer, GameSession victim) => WorldHostile(killer, victim)
        && OwnId(killer) is var own and > 0 && OwnId(victim) is var other and > 0 && own != other;

    /// <summary>Scene-editor supply groups use NPCType 2, so MonsterService's NPCType 1 spawner cannot represent them.</summary>
    // Persisted territory pickups/drops have only a config scene; the shared event runs on public line 1.
    private bool WorldScene(GameSession s) => s.Role != null && !s.SceneLoading && s.InstanceId == 0 && s.LineNumber == 1
        && IsWorldTerritory(s.SceneEntry);

    /// <summary>The territory gate's keys, for a scene load whose hooks write territory state: the loaded instance of
    /// the role's territory or siege battle (participant loaded flag). A world map's load runs on the world's loop and
    /// takes no keys here (E1.5, Q165).</summary>
    internal Ownership.ReservationKey[] SceneKeys(GameSession s) =>
        s.Instances.TerritoryBattle is { } battle && s.InstanceId == battle.Room.Id
            || s.Instances.SiegeBattle is { } siege && s.InstanceId == siege.Room.Id ? MutationKeys(s) : [];

    /// <summary>Whether a load of this world map has anything to do: the map's first spawn, or a land activity that is
    /// neither alive nor armed for its current respawn time. Read without the gate; a load that admitted without the
    /// keys and then finds work queues it under them.</summary>
    private bool NeedsWorldLoad(long sceneId) => !_worldMapsLoaded.Contains(sceneId)
        || WorldLandRows(sceneId).Any(row =>
        {
            int id = (int)Id(row);
            if (_worldActivities.ContainsKey(id)) return false;
            long due = state.WorldActivityRespawns.GetValueOrDefault(id);
            return due <= _clock.Now || _worldActivityArmed.GetValueOrDefault(id) != due;
        });

    public Task WorldLoadedAsync(GameSession s)
    {
        if (!WorldScene(s) || !NeedsWorldLoad(s.SceneEntry)) return Task.CompletedTask;
        // Under a scene load's scope the map's load runs on the world's loop: the territories are the world's family.
        if (_loop.Owners is { Current: { RuntimeOnly: false } })
        {
            QueueWorldMapLoad(s.SceneEntry);
            return Task.CompletedTask;
        }
        return LoadWorldMapAsync(s.SceneEntry, s);
    }

    /// <summary>A world map's spawns and armed activities, loaded on the world's loop: it needs no session, so a
    /// player who leaves before it runs does not drop it.</summary>
    private void QueueWorldMapLoad(long sceneId) =>
        _loop.PostRuntimeOnWorld(() => NeedsWorldLoad(sceneId) ? LoadWorldMapAsync(sceneId, null) : Task.CompletedTask,
            "territory/world loaded");

    private async Task LoadWorldMapAsync(long sceneId, GameSession? actor)
    {
        using var reservation = await EnterGateAsync("territory/world loaded", actor);
        using var stagedTerritoryState = StageState();
        try
        {
            await _worldGate.WaitAsync();
            try
            {
                if (_worldMapsLoaded.Add(sceneId))
                {
                    if (_maps.Map(sceneId) is { } map)
                        foreach (var group in map.SpawnGroups.Where(g => g.Pool && g.Limits.Any(l => SupplyAmount(l.NpcId) > 0)))
                        {
                            // The group minima are its configured finite initial population (inferred selection).
                            var points = group.Points.OrderBy(_ => Random.Shared.Next()).ToArray();
                            int cursor = 0;
                            for (int limitIndex = 0; limitIndex < group.Limits.Count; limitIndex++)
                            {
                                var (npcId, min, _) = group.Limits[limitIndex];
                                if (SupplyAmount(npcId) <= 0) continue;
                                for (int i = 0; i < min && cursor < points.Length && cursor < group.Total; i++)
                                {
                                    var point = points[cursor++];
                                    var at = map.Grounded(new MapPoint(point.X, point.Y, point.Z, point.Face));
                                    string slot = $"{sceneId}:{group.Id}:{limitIndex}:{i}";
                                    var occurrence = state.WorldPickupOccurrences.GetValueOrDefault(slot);
                                    var unit = new WorldPickupUnit
                                    {
                                        Uid = WorldPickupUidBase | ++_nextWorldPickupUid, SceneEntry = sceneId,
                                        X = at.X, Y = at.Y, Z = at.Z, Face = at.Face,
                                        NpcId = npcId, Amount = SupplyAmount(npcId), InteractionId = 7000004,
                                        Slot = slot, Ordinal = occurrence?.Ordinal ?? 0,
                                        RespawnSeconds = Math.Max(1, group.RespawnSeconds),
                                    };
                                    if (occurrence?.NextEligible > _clock.Now)
                                    {
                                        long generation = _worldGeneration;
                                        _loop.ScheduleRuntimeOnWorld(TimeSpan.FromSeconds(occurrence.NextEligible - _clock.Now),
                                            () => RespawnWorldPickupAsync(unit, generation));
                                    }
                                    else await AddWorldPickupAsync(unit);
                                }
                            }
                        }
                    foreach (var drop in state.WorldDrops.Values.Where(d => d.Scene == sceneId))
                        await AddWorldDropActorAsync(drop);
                }
                foreach (var row in WorldLandRows(sceneId)) await SpawnWorldActivityAsync(row);
            }
            finally { _worldGate.Release(); }
        }
        finally { stagedTerritoryState.Dispose(); _gate.Release(); reservation?.Dispose(); }
    }

    /// <summary>Called by season reconciliation while the territory gate is held, before replacing the epoch state.</summary>
    internal async Task ResetWorldAsync()
    {
        await _worldGate.WaitAsync();
        try
        {
            _worldGeneration++;
            foreach (var unit in _worldPickups.Values.ToArray()) await _loop.OnMapAsync(unit.WorldScene, () => _world.RemoveUnitAsync(unit));
            foreach (var actor in _worldActivities.Values.ToArray()) await _loop.OnMapAsync(actor.WorldScene, () => _world.RemoveUnitAsync(actor));
            _worldPickups.Clear(); _worldActivities.Clear(); _worldActivityOrdinals.Clear(); _worldMapsLoaded.Clear();
            _worldActivityArmed.Clear();
        }
        finally { _worldGate.Release(); }
        // Recreate the active maps against the new epoch after ReconcileSeasonAsync releases its gate.
        foreach (long scene in _sessions.All().Where(s => !s.SceneLoading && s.InstanceId == 0 && s.LineNumber == 1
            && IsWorldTerritory(s.SceneEntry)).Select(s => s.SceneEntry).Distinct().ToArray())
            QueueWorldMapLoad(scene);
    }

    private IEnumerable<JsonElement> WorldLandRows(long sceneId) => _data.Table("GVGLandActivityConfig").Values
        .Where(r => GameData.Int(r, "_iGamePlayType") == 1 && GameData.Int(r, "_iMapResourceID") == sceneId);

    private async Task SpawnWorldActivityAsync(JsonElement row)
    {
        int id = (int)Id(row);
        if (_worldActivities.ContainsKey(id)) return;
        long due = state.WorldActivityRespawns.GetValueOrDefault(id);
        if (due > _clock.Now)
        {
            ArmWorldActivity(id, due);
            return;
        }
        long sceneId = GameData.Int(row, "_iMapResourceID"), pointId = GameData.Int(row, "_iPointID");
        if (_maps.Map(sceneId) is not { } map) return;
        if (!map.Points.TryGetValue(pointId, out var point))
        {
            // (inferred) GVGLandActivityConfig requests 100001 on both maps; the exported editors
            // name the equivalent second monster point 1000001 (11: trap) and 10001 (36: spawn),
            // beside their black-hole point 100000/10000. Prefer an exact binding if data is corrected.
            long alias = (sceneId, pointId) switch { (30311, 100001) => 1000001, (30336, 100001) => 10001, _ => 0 };
            if (alias == 0 || !map.Points.TryGetValue(alias, out point)) return;
        }
        MonsterUnit? actor = null;
        await _loop.OnMapAsync(Maps.RuntimeMapKey.Public(sceneId).WorldScene,
            async () => actor = await _monsters.SpawnSingleAsync(sceneId, (int)GameData.Int(row, "_iNPCid"), point));
        if (actor != null)
        {
            _worldActivityArmed.Remove(id);
            _worldActivities[id] = actor;
            _worldActivityOrdinals[id] = state.WorldActivityOccurrences.GetValueOrDefault(id);
        }
    }

    /// <summary>
    /// Arms a land activity's respawn for <paramref name="due"/> (the persisted WorldActivityRespawns value) on the world's
    /// loop, which owns the territory gate the respawn takes (E1.5); the spawn itself runs on the map's loop. Armed once
    /// per respawn time: every load of the map during the wait armed another timer before.
    /// </summary>
    private void ArmWorldActivity(int id, long due)
    {
        if (_worldActivityArmed.TryGetValue(id, out long armed) && armed == due) return;
        _worldActivityArmed[id] = due;
        WorldActivityArms++;
        long generation = _worldGeneration;
        _loop.ScheduleRuntimeOnWorld(TimeSpan.FromSeconds(Math.Max(0, due - _clock.Now)), () => RespawnWorldActivityAsync(id, generation, due));
    }

    private async Task RespawnWorldActivityAsync(int id, long generation, long due)
    {
        using var reservation = await EnterGateAsync("territory/world activity respawn");
        using var stagedTerritoryState = StageState();
        try
        {
            await _worldGate.WaitAsync();
            try
            {
                if (generation != _worldGeneration) return;
                // The timer is spent: a fire before the wall clock reaches due (monotonic vs wall time) arms again.
                if (_worldActivityArmed.GetValueOrDefault(id) == due) _worldActivityArmed.Remove(id);
                if (_data.Row("GVGLandActivityConfig", id) is { } row
                    && _worldMapsLoaded.Contains(GameData.Int(row, "_iMapResourceID")))
                    await SpawnWorldActivityAsync(row);
            }
            finally { _worldGate.Release(); }
        }
        finally { stagedTerritoryState.Dispose(); _gate.Release(); reservation?.Dispose(); }
    }

    /// <summary>
    /// If the attacker leaves during an awaited damage hook, combat still kills the actor but cannot safely
    /// attribute its reward. Reconcile its configured respawn after the corpse has left the map (inferred).
    /// Caller holds the territory gate; waiting for corpse removal lets the ordinary Killed callback claim first.
    /// </summary>
    internal async Task ReconcileWorldActorsLockedAsync()
    {
        await _worldGate.WaitAsync();
        try
        {
            foreach (var (id, actor) in _worldActivities.ToArray())
            {
                if (!actor.Dead || _world.Holds(actor)
                    || _data.Row("GVGLandActivityConfig", id) is not { } row) continue;
                long respawn = Math.Max(1, GameData.Int(row, "_iRespawnCD") / 1000);
                long ordinal = _worldActivityOrdinals.GetValueOrDefault(id);
                if (state.WorldActivityOccurrences.GetValueOrDefault(id) != ordinal)
                {
                    _worldActivities.Remove(id); _worldActivityOrdinals.Remove(id);
                    ArmWorldActivity(id, state.WorldActivityRespawns.GetValueOrDefault(id));
                    continue;
                }
                var next = Copy(state);
                next.WorldActivityRespawns[id] = _clock.Now + respawn;
                next.WorldActivityOccurrences[id] = checked(ordinal + 1);
                await SaveAsync(next);
                PublishCommitted(next);
                _worldActivities.Remove(id); _worldActivityOrdinals.Remove(id);
                ArmWorldActivity(id, next.WorldActivityRespawns[id]);
            }
        }
        finally { _worldGate.Release(); }
    }

    private int SupplyAmount(int npcId)
    {
        if (npcId is not (4910101 or 4910102 or 4910103) || _data.Row("NPCConfig", npcId) is not { } npc) return 0;
        long group = GameData.Int(npc, "_iCAward");
        if (_data.Row("MultiverseGroupConfig", group) is not { } mv) return 0;
        long awardId = GameData.Int(mv, $"_iValue_{_clock.PlayBook}");
        if (awardId == 0) awardId = GameData.Int(mv, "_iValue_default");
        if (_data.Row("AwardConfig", awardId) is not { } raw) return 0;
        var award = raw.ValueKind == JsonValueKind.Array ? raw[0] : raw;
        if (!award.TryGetProperty("_kAward", out var goods) || goods.ValueKind != JsonValueKind.Array) return 0;
        return goods.EnumerateArray().Where(g => g.ValueKind == JsonValueKind.Array && g.GetArrayLength() >= 2
            && GameData.Number(g[0]) == SupplyCurrency).Sum(g => (int)(GameData.Number(g[1]) ?? 0));
    }

    private async Task AddWorldPickupAsync(WorldPickupUnit unit)
    {
        _worldPickups[unit.Uid] = unit;
        await _loop.OnMapAsync(unit.WorldScene, () => _world.AddUnitAsync(unit));
    }

    private Task AddWorldDropActorAsync(WorldDrop drop) => AddWorldPickupAsync(new WorldPickupUnit
    {
        Uid = WorldPickupUidBase | ++_nextWorldPickupUid, SceneEntry = drop.Scene,
        X = drop.X, Y = drop.Y, Z = drop.Z,
        NpcId = (int)(Data.Config.PublicParams.Of(_data).TerritoryWorldDeathDropItem ?? 4910104), Amount = drop.Amount,
        InteractionId = 491000301, DropId = drop.Id,
    });

    /// <summary>32700 pickup claim: validates server actor, distance and carrying limit, then commits one currency grant.</summary>
    public async Task<bool> WorldSharedAsync(GameSession s, uint id, ReadOnlyMemory<byte> body)
    {
        if (id != SceneService.NpcInteraction) return false;
        var req = NpcInteractionReq.Parser.ParseFrom(body.Span);
        if (req.NpcUid < WorldPickupUidBase || req.NpcUid >= WorldPickupUidEnd) return false;
        // The territories' state is the world's (stage E1.5): the claim is their request, on the world's loop.
        int code = await _loop.OnWorldRequestAsync(() => CollectWorldPickupAsync(s, req));
        await Send(s, id, new NpcInteractionRsp { Result = code, Req = req });
        return true;
    }

    private async Task<int> CollectWorldPickupAsync(GameSession s, NpcInteractionReq req)
    {
        using var reservation = await EnterGateAsync("territory/world pickup", s);
        using var stagedTerritoryState = StageState();
        try
        {
            // The claimant's lock and wallet are its session's: on its loop, under the territories' keys.
            int code = 0;
            await _loop.SendNowOnSessionAsync(s, async () => code = await CollectWorldPickupOnSessionAsync(s, req));
            return code;
        }
        finally { stagedTerritoryState.Dispose(); _gate.Release(); reservation?.Dispose(); }
    }

    private async Task<int> CollectWorldPickupOnSessionAsync(GameSession s, NpcInteractionReq req)
    {
        using var held = await CharacterService.Lock(s);
        await _worldGate.WaitAsync();
        try
        {
            if (!_worldPickups.TryGetValue(req.NpcUid, out var unit) || unit.Taken) return ErrorCodes.NpcMissing;
            if (s.Role == null || s.Progress == null || s.Dead || s.SceneLoading || s.InstanceId != 0
                || s.LineNumber != 1 || s.WorldScene != unit.WorldScene
                || !IsWorldTerritory(s.SceneEntry)) return ErrorCodes.FeatureUnavailable;
            if (req.InteractionId != unit.InteractionId) return ErrorCodes.NpcParameter;
            if (MonsterService.Distance(s.Position.X, s.Position.Z, unit.X, unit.Z) > 5) return ErrorCodes.NpcTooFar;
            long limit = WorldCarryLimit();
            long carried = s.Progress.Currency.GetValueOrDefault(SupplyCurrency);
            if (unit.Amount <= 0 || carried < 0 || carried > limit - unit.Amount) return ErrorCodes.BagFull;
            WorldState? next = null;
            if (unit.DropId != 0)
            {
                if (!state.WorldDrops.TryGetValue(unit.DropId, out var drop) || drop.Amount != unit.Amount) return ErrorCodes.NpcMissing;
                next = Copy(state); next.WorldDrops.Remove(unit.DropId);
            }
            else
            {
                var occurrence = state.WorldPickupOccurrences.GetValueOrDefault(unit.Slot);
                if ((occurrence?.Ordinal ?? 0) != unit.Ordinal || occurrence?.NextEligible > _clock.Now)
                    return ErrorCodes.NpcMissing;
                next = Copy(state);
                next.WorldPickupOccurrences[unit.Slot] = new WorldPickupOccurrence
                {
                    Ordinal = checked(unit.Ordinal + 1),
                    NextEligible = checked(_clock.Now + unit.RespawnSeconds),
                };
            }
            unit.Taken = true;
            try
            {
                var asset = new EconomyAsset(EconomyAssetKind.Currency, SupplyCurrency);
                var beneficiary = new EconomyOwner(EconomyOwnerKind.Role,
                    s.Role.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                var escrow = new EconomyOwner(EconomyOwnerKind.Escrow, "territory-drop:" + state.Epoch);
                string source = unit.DropId != 0
                    ? $"territory-drop:{state.Epoch}:{unit.DropId}:claim"
                    : $"territory-world-pickup:{state.Epoch}:{unit.Slot}:{unit.Ordinal}";
                var movement = new EventEconomyMutation(EventEconomy.Catalog(_data), Guid.NewGuid().ToString("N"),
                    s.Account!, s.Role.Id, "event/territory-world-pickup", source,
                    _loop.NowMs, [],
                    unit.DropId == 0 ? [new EconomyQuantity(asset, unit.Amount)] : [],
                    unit.DropId == 0 ? [new EventEconomyOwnerDelta(beneficiary, asset, unit.Amount)] :
                        [new(escrow, asset, -unit.Amount), new(beneficiary, asset, unit.Amount)],
                    JsonSerializer.SerializeToUtf8Bytes(new { unit.Uid, unit.DropId, unit.Amount, Role = s.Role.Id }));
                if (await _character.ExchangeLockedAsync(s, new ExchangeRequest
                {
                    Goods = [(SupplyCurrency, unit.Amount)],
                    Sync = false,
                    Popup = false,
                    Persist = tx =>
                    {
                        tx.Add(new Ro3Emu.Server.Accounts.Persistence.RealmStatePlan(
                            Ro3Emu.Server.Accounts.Persistence.RealmStateKind.TerritoryWars,
                            JsonSerializer.SerializeToUtf8Bytes(next)));
                        tx.WithEventEconomy(movement);
                    },
                    AsyncCommit = true,
                    AppliedBeforeNotify = () =>
                    {
                        BeforeWorldPickupApplyForTest?.Invoke();
                        PublishCommitted(next);
                    },
                }) == null)
                { unit.Taken = false; return ErrorCodes.BagFull; }
            }
            catch
            {
                // A post-commit publication fault must not reopen a consumed live actor. Read the
                // durable occurrence while still holding the realm gate, then retire/schedule it.
                var bytes = await _accounts.ReadAsync<byte[]?>(new Ro3Emu.Server.Accounts.Persistence.TerritoryRealmReadPlan(
                    Ro3Emu.Server.Accounts.Persistence.RealmStateKind.TerritoryWars));
                var durable = bytes == null ? null : JsonSerializer.Deserialize<WorldState>(bytes);
                var committed = unit.Slot.Length > 0
                    ? durable?.WorldPickupOccurrences.GetValueOrDefault(unit.Slot) : null;
                bool staticClaimCommitted = committed != null && committed.Ordinal > unit.Ordinal;
                bool droppedClaimCommitted = unit.DropId > 0 && durable != null
                    && !durable.WorldDrops.ContainsKey(unit.DropId);
                if (durable != null && (staticClaimCommitted || droppedClaimCommitted))
                {
                    PublishCommitted(durable);
                    _worldPickups.Remove(unit.Uid);
                    await _world.RemoveUnitAsync(unit);
                    if (staticClaimCommitted)
                    {
                        long generation = _worldGeneration;
                        _loop.ScheduleRuntimeOnWorld(TimeSpan.FromSeconds(Math.Max(0, committed!.NextEligible - _clock.Now)),
                            () => RespawnWorldPickupAsync(unit, generation));
                    }
                }
                else unit.Taken = false;
                throw;
            }
            _worldPickups.Remove(unit.Uid);
            await _world.RemoveUnitAsync(unit);
            if (unit.Slot.Length > 0 && unit.RespawnSeconds > 0)
            {
                long generation = _worldGeneration;
                _loop.ScheduleRuntimeOnWorld(TimeSpan.FromSeconds(unit.RespawnSeconds), () => RespawnWorldPickupAsync(unit, generation));
            }
            await _character.ItemsChangedAsync(s, false);
            if (unit.DropId == 0) foreach (var handler in CrystalCollected.Handlers) handler(s);
            return 0;
        }
        finally { _worldGate.Release(); }
    }

    private async Task RespawnWorldPickupAsync(WorldPickupUnit old, long generation)
    {
        using var reservation = await EnterGateAsync("territory/world pickup respawn");
        using var stagedTerritoryState = StageState();
        try
        {
            await _worldGate.WaitAsync();
            try
            {
                if (generation != _worldGeneration || !_worldMapsLoaded.Contains(old.SceneEntry)) return;
                if (old.Slot.Length == 0) return;
                var occurrence = state.WorldPickupOccurrences.GetValueOrDefault(old.Slot);
                if (occurrence?.NextEligible > _clock.Now)
                {
                    _loop.ScheduleRuntimeOnWorld(TimeSpan.FromSeconds(occurrence.NextEligible - _clock.Now),
                        () => RespawnWorldPickupAsync(old, generation));
                    return;
                }
                long ordinal = occurrence?.Ordinal ?? 0;
                if (_worldPickups.Values.Any(unit => unit.Slot == old.Slot && unit.Ordinal == ordinal)) return;
                await AddWorldPickupAsync(new WorldPickupUnit
                {
                    Uid = WorldPickupUidBase | ++_nextWorldPickupUid, SceneEntry = old.SceneEntry,
                    X = old.X, Y = old.Y, Z = old.Z, Face = old.Face,
                    NpcId = old.NpcId, Amount = old.Amount, InteractionId = old.InteractionId,
                    Slot = old.Slot, Ordinal = ordinal,
                    RespawnSeconds = old.RespawnSeconds,
                });
            }
            finally { _worldGate.Release(); }
        }
        finally { stagedTerritoryState.Dispose(); _gate.Release(); reservation?.Dispose(); }
    }

    private long WorldCarryLimit()
    {
        if (Data.Config.PublicParams.Of(_data).TerritoryWorldDropItemCarryLimit is { ValueKind: JsonValueKind.Object } limits
            && limits.TryGetProperty("133", out var amount))
            return (long)(GameData.Number(amount) ?? 5000);
        return 5000;
    }

    /// <summary>Configured camp-indexed loss [Peace, Free, Guild]; index and rounded loss are inferred.</summary>
    // A combat hook of the territories (stage E1.5): it settles on the world's loop, which holds their keys.
    public Task WorldDiedAsync(GameSession victim)
    {
        if (victim.Role == null || victim.Progress == null || victim.InstanceId != 0 || victim.LineNumber != 1
            || !IsWorldTerritory(victim.SceneEntry)) return Task.CompletedTask;
        return _loop.OnWorldRequestAsync(() => WorldDiedCoreAsync(victim));
    }

    private async Task WorldDiedCoreAsync(GameSession victim)
    {
        if (victim.Role == null || victim.Progress == null || victim.InstanceId != 0 || victim.LineNumber != 1
            || !IsWorldTerritory(victim.SceneEntry)) return;
        var role = victim.Role;
        var attachment = victim.Attachment;
        using var reservation = await EnterGateAsync("territory/world death", victim);
        using var stagedTerritoryState = StageState();
        try
        {
            // The victim's lock and wallet are its session's: on its loop, under the territories' keys.
            await _loop.SendNowOnSessionAsync(victim, () => DropOnDeathOnSessionAsync(victim, role, attachment));
        }
        finally { stagedTerritoryState.Dispose(); _gate.Release(); reservation?.Dispose(); }
    }

    private async Task DropOnDeathOnSessionAsync(GameSession victim, object role, object? attachment)
    {
        if (!ReferenceEquals(victim.Role, role) || !ReferenceEquals(victim.Attachment, attachment)
            || victim.Role == null || victim.Progress == null) return;
        WorldDrop? committedDrop = null;
        using (var held = await CharacterService.Lock(victim))
        {
            await _worldGate.WaitAsync();
            try
            {
                if (!victim.Dead || victim.SceneLoading || victim.InstanceId != 0 || victim.LineNumber != 1
                    || !IsWorldTerritory(victim.SceneEntry)) return;
                int camp = victim.Instances.TerritoryWars?.Camp ?? LoadRole(victim.Role.Id).Camp;
                if (Data.Config.PublicParams.Of(_data).TerritoryWorldDeathDropRate is not { } rates
                    || camp < 1 || camp > rates.Length) return;
                double rate = rates[camp - 1];
                long carried = victim.Progress.Currency.GetValueOrDefault(SupplyCurrency);
                int lost = (int)Math.Min(int.MaxValue, Math.Ceiling(carried * Math.Clamp(rate, 0, 1)));
                if (lost <= 0) return;
                var next = Copy(state);
                var drop = new WorldDrop
                {
                    Id = next.NextWorldDropId++, Scene = victim.SceneEntry,
                    X = victim.Position.X, Y = victim.Position.Y, Z = victim.Position.Z, Amount = lost
                };
                next.WorldDrops.Add(drop.Id, drop);
                var asset = new EconomyAsset(EconomyAssetKind.Currency, SupplyCurrency);
                var movement = new EventEconomyMutation(EventEconomy.Catalog(_data), Guid.NewGuid().ToString("N"),
                    victim.Account!, victim.Role.Id, "event/territory-world-death",
                    $"territory-drop:{state.Epoch}:{drop.Id}:create",
                    _loop.NowMs, [], [],
                    [new(new(EconomyOwnerKind.Role, victim.Role.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)), asset, -lost),
                     new(new(EconomyOwnerKind.Escrow, "territory-drop:" + state.Epoch), asset, lost)],
                    JsonSerializer.SerializeToUtf8Bytes(new { drop.Id, drop.Amount, Role = victim.Role.Id }));
                try
                {
                    if (await _character.ExchangeLockedAsync(victim, new ExchangeRequest
                    {
                        Cost = [(SupplyCurrency, (long)lost)], Sync = false, Popup = false, AsyncCommit = true,
                        Persist = tx =>
                        {
                            tx.Add(new Ro3Emu.Server.Accounts.Persistence.RealmStatePlan(
                                Ro3Emu.Server.Accounts.Persistence.RealmStateKind.TerritoryWars,
                                JsonSerializer.SerializeToUtf8Bytes(next)));
                            tx.WithEventEconomy(movement);
                        },
                        AppliedBeforeNotify = () => { BeforeWorldDeathApplyForTest?.Invoke(); PublishCommitted(next); },
                    }) == null) return;
                }
                catch
                {
                    var bytes = await _accounts.ReadAsync<byte[]?>(new Ro3Emu.Server.Accounts.Persistence.TerritoryRealmReadPlan(
                        Ro3Emu.Server.Accounts.Persistence.RealmStateKind.TerritoryWars));
                    var durable = bytes == null ? null : JsonSerializer.Deserialize<WorldState>(bytes);
                    if (durable?.WorldDrops.TryGetValue(drop.Id, out var recovered) == true
                        && recovered.Amount == drop.Amount && recovered.Scene == drop.Scene)
                    {
                        PublishCommitted(durable);
                        if (_worldMapsLoaded.Contains(recovered.Scene)
                            && !_worldPickups.Values.Any(actor => actor.DropId == recovered.Id))
                            await AddWorldDropActorAsync(recovered);
                    }
                    throw;
                }
                committedDrop = drop;
            }
            finally { _worldGate.Release(); }
        }
        if (committedDrop != null && _worldMapsLoaded.Contains(committedDrop.Scene)) await AddWorldDropActorAsync(committedDrop);
        if (committedDrop != null) await _character.ItemsChangedAsync(victim, false);
    }

    /// <summary>Only our spawned land actor can trigger the configured normal/owner extra awards.</summary>
    // A combat hook of the territories (stage E1.5): it settles on the world's loop, which holds their keys.
    public Task WorldKilledAsync(GameSession killer, MonsterUnit monster)
    {
        if (!monster.Dead || monster.Hp > 0 || monster.InstanceId != 0 || monster.LineNumber != 1
            || !IsWorldTerritory(monster.SceneEntry)) return Task.CompletedTask;
        return _loop.OnWorldRequestAsync(() => WorldKilledCoreAsync(killer, monster));
    }

    private async Task WorldKilledCoreAsync(GameSession killer, MonsterUnit monster)
    {
        if (!monster.Dead || monster.Hp > 0 || monster.InstanceId != 0 || monster.LineNumber != 1
            || !IsWorldTerritory(monster.SceneEntry)) return;
        var killerRole = killer.Role;
        var killerAttachment = killer.Attachment;
        long deliverRole = 0;
        using var reservation = await EnterGateAsync("territory/world actor kill", killer);
        using var stagedTerritoryState = StageState();
        try
        {
            await _worldGate.WaitAsync();
            try
            {
                var pair = _worldActivities.FirstOrDefault(x => ReferenceEquals(x.Value, monster));
                if (pair.Value == null || _data.Row("GVGLandActivityConfig", pair.Key) is not { } row) return;
                long occurrence = _worldActivityOrdinals.GetValueOrDefault(pair.Key);
                if (state.WorldActivityOccurrences.GetValueOrDefault(pair.Key) != occurrence) return;
                var next = Copy(state);
                long respawn = Math.Max(1, GameData.Int(row, "_iRespawnCD") / 1000);
                next.WorldActivityRespawns[pair.Key] = _clock.Now + respawn;
                next.WorldActivityOccurrences[pair.Key] = checked(occurrence + 1);
                var role = ReferenceEquals(killer.Role, killerRole) && ReferenceEquals(killer.Attachment, killerAttachment)
                    && killerRole != null ? LoadRole(killerRole.Id) : null;
                // RestrictConfig._iRecoverType=2 and the client's WeekLastChallengeCount: UTC week (inferred boundary).
                var utc = DateTimeOffset.FromUnixTimeSeconds(_clock.Now).UtcDateTime;
                long week = new DateTimeOffset(utc.Date.AddDays(-((int)utc.DayOfWeek + 6) % 7), TimeSpan.Zero).ToUnixTimeSeconds();
                string claimKey = $"{Epoch}:{week}:{pair.Key}";
                int max = (int)(_data.Row("RestrictConfig", GameData.Int(row, "_iRestrictId")) is { } restrict
                    ? GameData.Int(restrict, "_iMaxRestrictNum") : 0);
                if (role != null && killer.Role != null && killer.InstanceId == 0 && killer.LineNumber == 1 && !killer.SceneLoading
                    && killer.WorldScene == monster.WorldScene && max > 0
                        && role.WorldLandClaims.GetValueOrDefault(claimKey) < max)
                {
                    var grants = new List<Grant>();
                    AddAward(grants, GameData.Int(row, "_iAward"), killer);
                    int zone = Zones.Where(z => GameData.Int(z, "_iMapID") == monster.SceneEntry)
                        .Select(z => (int)Id(z)).FirstOrDefault();
                    long owner = OwnerOf(zone), guild = Own(killer)?.Id ?? 0;
                    double range = GameData.Int(row, "_iOwnerRange") / 100.0;
                    if (owner != 0 && guild == owner && range > 0
                        && MonsterService.Distance(killer.Position.X, killer.Position.Z, monster.X, monster.Z) <= range)
                        AddAward(grants, GameData.Int(row, "_iExtraAward"), killer);
                    role.WorldLandClaims[claimKey] = role.WorldLandClaims.GetValueOrDefault(claimKey) + 1;
                    role.Pending[$"world-land:{claimKey}:{role.WorldLandClaims[claimKey]}"] = grants;
                    var transaction = _roles.NewTransaction();
                    Save(next, transaction);
                    SaveRole(killer.Role.Id, role, transaction);
                    if (PendingSource(new Dictionary<long, List<Grant>> { [killer.Role.Id] = grants },
                        "world-land", $"territory-world-land:{Epoch}:{pair.Key}:{occurrence}") is { } reward)
                        transaction.WithEventEconomy(reward);
                    try { await _roles.CommitAsync(transaction, "territory/world-kill"); }
                    catch
                    {
                        await RecoverWorldActivityAfterFaultAsync(pair.Key, occurrence);
                        throw;
                    }
                    killer.Instances.TerritoryWars = role;
                    deliverRole = killer.Role.Id;
                }
                else await SaveAsync(next);
                PublishCommitted(next);
                _worldActivities.Remove(pair.Key); _worldActivityOrdinals.Remove(pair.Key);
                ArmWorldActivity(pair.Key, next.WorldActivityRespawns[pair.Key]);
            }
            finally { _worldGate.Release(); }
        }
        finally { stagedTerritoryState.Dispose(); _gate.Release(); reservation?.Dispose(); }
        if (deliverRole != 0 && killer.Role?.Id == deliverRole) await _loop.SendNowOnSessionAsync(killer, () => DeliverAsync(killer));
    }

    private async Task RecoverWorldActivityAfterFaultAsync(int id, long occurrence)
    {
        var bytes = await _accounts.ReadAsync<byte[]?>(new Ro3Emu.Server.Accounts.Persistence.TerritoryRealmReadPlan(
            Ro3Emu.Server.Accounts.Persistence.RealmStateKind.TerritoryWars));
        var durable = bytes == null ? null : JsonSerializer.Deserialize<WorldState>(bytes);
        if (durable == null || durable.WorldActivityOccurrences.GetValueOrDefault(id) <= occurrence) return;
        PublishCommitted(durable);
        _worldActivities.Remove(id); _worldActivityOrdinals.Remove(id);
        ArmWorldActivity(id, durable.WorldActivityRespawns.GetValueOrDefault(id));
    }

    /// <summary>TerritoryWorldDropItemCarryLimit/MaterialNPC and supply dialogue select currency 133 and the donor NPC.</summary>
    internal async Task SubmitDropAsync(GameSession s)
    {
        var guild = Own(s);
        var npc = _maps.Map(s.SceneEntry)?.Npcs.FirstOrDefault(n => n.NpcId == (Data.Config.PublicParams.Of(_data).TerritoryWorldMaterialNPC ?? 200052)
            && MonsterService.Distance(n.X, n.Z, s.Position.X, s.Position.Z) <= 5);
        if (guild == null) { await Error(s, SubmitDrop, ErrorCodes.TerritoryGuild); return; }
        if (s.Dead || s.SceneLoading || npc == null) { await Error(s, SubmitDrop, ErrorCodes.TerritoryInvalidPoint); return; }
        using var held = await CharacterService.Lock(s);
        guild = Own(s);
        if (guild == null) { await Error(s, SubmitDrop, ErrorCodes.TerritoryGuild); return; }
        long count = s.Progress!.Currency.GetValueOrDefault(133);
        if (count <= 0) { await Error(s, SubmitDrop, ErrorCodes.Parameter); return; }
        var role = LoadRole(s.Role!.Id); var next = Copy(state);
        role.Donated = checked(role.Donated + count); role.Donations[_clock.Now] = checked(role.Donations.GetValueOrDefault(_clock.Now) + count);
        next.Donations[s.Role.Id] = role.Donated;
        guild.Materials = checked(guild.Materials + count); // carried supply -> guild material 126, one-to-one (inferred).
        if (await _character.ExchangeLockedAsync(s, new ExchangeRequest
        {
            Cost = [(133, count)],
            Sync = false,
            Popup = false,
            Persist = tx =>
            {
                _guildStore.EnlistSave(guild, tx); SaveRole(s.Role.Id, role, tx); Save(next, tx);
                tx.WithEventEconomy(new EventEconomyMutation(EventEconomy.Catalog(_data), Guid.NewGuid().ToString("N"),
                    s.Account!, s.Role.Id, "event/territory-submit-drop",
                    $"territory-submit-drop:{next.Epoch}:{s.Role.Id}:{role.Donated}",
                    _loop.NowMs,
                    [new(new(EconomyAssetKind.Currency, 133), count)],
                    [new(new(EconomyAssetKind.GuildResource, 3), count)],
                    [new(new(EconomyOwnerKind.Role, s.Role.Id.ToString()), new(EconomyAssetKind.Currency, 133), -count),
                     new(new(EconomyOwnerKind.Guild, guild.Id.ToString()), new(EconomyAssetKind.GuildResource, 3), count)],
                    JsonSerializer.SerializeToUtf8Bytes(new { Kind = "submit-drop", Role = s.Role.Id, Guild = guild.Id, Count = count })));
            },
            AsyncCommit = true,
        }) == null) { await Error(s, SubmitDrop, ErrorCodes.Parameter); return; }
        PublishCommitted(next); s.Instances.TerritoryWars = role;
        await _character.ItemsChangedAsync(s, false);
        await _guilds.RefreshResourceAsync(guild.Id);
        await Send(s, SubmitDrop, new NullArg());
    }

    internal Task WarHallAsync(GameSession s)
    {
        var guild = Own(s);
        if (guild == null) return Send(s, WarHall, new TerritoryWarsWarHallGetInfoResp { Result = ErrorCodes.TerritoryGuild });
        var utc = DateTimeOffset.FromUnixTimeSeconds(_clock.Now).UtcDateTime;
        long week = new DateTimeOffset(utc.Date.AddDays(-((int)utc.DayOfWeek + 6) % 7), TimeSpan.Zero).ToUnixTimeSeconds();
        long month = new DateTimeOffset(new DateTime(utc.Year, utc.Month, 1), TimeSpan.Zero).ToUnixTimeSeconds();
        TerritoryWarsWarHallDonateRankGroup Group(long start)
        {
            var g = new TerritoryWarsWarHallDonateRankGroup();
            foreach (var member in guild.Members.Values)
            {
                var r = LoadRole(member.RoleId);
                long count = r.Donations.Where(x => x.Key >= start).Sum(x => x.Value);
                if (count > 0) g.Entries.Add(new TerritoryWarsWarHallDonateRankEntry { PlayerId = member.RoleId, GuildPosition = member.Official, DonateCount = count });
            }
            var ordered = g.Entries.OrderByDescending(x => x.DonateCount).ThenBy(x => x.PlayerId).ToArray(); g.Entries.Clear(); g.Entries.AddRange(ordered); return g;
        }
        return Send(s, WarHall, new TerritoryWarsWarHallGetInfoResp { WeekRank = Group(week), MonthRank = Group(month), SeasonRank = Group(_clock.SeasonStart) });
    }
}
