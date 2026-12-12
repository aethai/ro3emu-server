using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Open-world life collection: RefreshInfo population, 32700/32702 cast and 33516 selected-game settlement.
/// Placement, refresh-time units, and terminal Idle ordering are inferred from the client;
/// the concrete source/config/client contracts are cited there. All mutable state runs on GameLoop.
/// </summary>
public sealed partial class GatheringService : IShardTicker, Messaging.INpcInteractionHandler
{
    int Messaging.INpcInteractionHandler.Order => 300;
    Task<bool> Messaging.INpcInteractionHandler.TryInteractAsync(GameSession session, NpcInteractionReq request) =>
        TryInteractAsync(session, request);
    public const uint Interaction = 32700;
    public const uint StateChange = 32702;
    public const uint EntityBaseChange = 31049;
    public const uint MiniGame = 33516;
    private const long UidBase = 1L << 42;
    private const float InteractionSlack = 1.5f;
    // A player's gather in progress lives on the session (stage E1.2); a line's nodes, groups and deadlines on its
    // GatherRuntime, kept by the loop of the line's map (stage E1.3).
    private static readonly SessionSlot<PendingGather> PendingSlot = new();
    private readonly SessionMap<PendingGather> _pending = new(PendingSlot);
    private readonly ShardLocal<Dictionary<RuntimeMapKey, GatherRuntime>> _runtimes;
    private readonly Random _random = Random.Shared; // thread-safe: map loops roll on their own threads (E2)
    private readonly World _world;
    private readonly WorldData _worldData;
    private readonly GameData _data;
    private readonly GameLoop _loop;
    private readonly LifeJobService _lifeJobs;
    private readonly CharacterService _character;
    private readonly FunctionService _functions;
    private readonly ILogger<GatheringService> _log;
    private long _serial;

    public GatheringService(SceneService scene, World world, WorldData worldData, GameData data, GameLoop loop,
        LifeJobService lifeJobs, CharacterService character, FunctionService functions, PublicLineManager lines,
        ILogger<GatheringService> log)
    {
        this._world = world;
        this._worldData = worldData;
        this._data = data;
        this._loop = loop;
        this._lifeJobs = lifeJobs;
        this._character = character;
        this._functions = functions;
        this._log = log;
        _runtimes = new(loop, () => []);
        // A solo-world bot (Game/Bots) spawns no gathering nodes; the map's first real player does.
        scene.Loaded.Subscribe(s => s.InstanceId == 0 && !s.IsBot ? EnsureSpawnedAsync(s.RuntimeMap) : Task.CompletedTask);
        scene.Leaving.Subscribe(s => InterruptAsync(s));
        lines.HasPendingWork.Subscribe(HasPendingWork);
        lines.Retiring.Subscribe(RetireRuntimeAsync, order: PublicLineManager.RetireOrderGathering);
    }

    private sealed class GatherRuntime(RuntimeMapKey key)
    {
        public RuntimeMapKey Key { get; } = key;
        public readonly Dictionary<long, GatheringUnit> Nodes = [];
        /// <summary>Nodes whose settlement is in flight (reserved before any yield).</summary>
        public readonly HashSet<long> SettlingNodes = [];
        public readonly Dictionary<(int Group, int Refresh), GatherGroup> Groups = [];
        public bool Retired;
        public int Pending;
        public readonly List<(TimeSpan Due, Func<Task> Work, GameSession? Session)> Deadlines = [];
        public readonly TaskCompletionSource Quiesced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GatherGroup(RuntimeMapKey runtime, GatherRuntime owner, IReadOnlyList<GatheringSpawnPoint> points)
    {
        public RuntimeMapKey Runtime { get; } = runtime;
        public GatherRuntime Owner { get; } = owner;
        public IReadOnlyList<GatheringSpawnPoint> Points { get; } = points;
        public HashSet<int> Occupied { get; } = [];
        public int Target => Math.Min(Points.Count, Math.Max(0, Points[0].TargetPopulation));
        public int Minimum => Math.Min(Target, Math.Max(0, Points[0].MinimumPopulation));
        public int RefreshSeconds => Math.Max(1, Points[0].RefreshParameter); // inferred unit; spec §5.3
    }

    private sealed class PendingGather(GatheringUnit node, Vec3 startPosition, long startedMs, long endMs,
        int gameId, string sourceKey)
    {
        public GatheringUnit Node { get; } = node;
        public Vec3 StartPosition { get; } = startPosition;
        public long StartedMs { get; } = startedMs;
        public long EndMs { get; } = endMs;
        public int GameId { get; } = gameId;
        public string SourceKey { get; } = sourceKey;
        public LifeJobService.GatherResolution? Resolution { get; set; }
        public RewardSettlement? Settlement { get; set; }
        public int? ExtraAwards { get; set; }
        public int Failures { get; set; }
        public bool Committed { get; set; }
    }

    private Dictionary<RuntimeMapKey, GatherRuntime> RuntimesOf(RuntimeMapKey runtime) => _runtimes.ForMap(runtime.WorldScene);

    private GatherRuntime? RuntimeOf(RuntimeMapKey runtime) => RuntimesOf(runtime).GetValueOrDefault(runtime);

    /// <summary>Whether <paramref name="uid"/> is in this service's range of node uids.</summary>
    private static bool IsNodeUid(long uid) => uid >= UidBase && uid < 2 * UidBase;

    /// <summary>Spawn RefreshInfo target population at nav-valid authored points; never turn these into MonsterUnits.</summary>
    public Task EnsureSpawnedAsync(long scene) => EnsureSpawnedAsync(RuntimeMapKey.Public(scene));

    public async Task EnsureSpawnedAsync(RuntimeMapKey runtime)
    {
        if (runtime.Kind != RuntimeMapKind.PublicLine || _worldData.Map(runtime.SceneEntry) is not { } map) return;
        var runtimes = RuntimesOf(runtime);
        if (runtimes.ContainsKey(runtime)) return;
        var owner = new GatherRuntime(runtime);
        runtimes[runtime] = owner;
        owner.Pending++;
        try
        {
            foreach (var sourceGroup in map.GatheringPoints.GroupBy(p => (p.GroupId, p.RefreshId)))
            {
                if (owner.Retired) break;
                var points = sourceGroup.OrderBy(p => p.Id).Where(p => ValidPoint(map, p)).ToArray();
                if (points.Length == 0) continue;
                var group = new GatherGroup(runtime, owner, points);
                owner.Groups[(sourceGroup.Key.GroupId, sourceGroup.Key.RefreshId)] = group;
                await FillAsync(group, group.Target);
            }
        }
        finally { EndPending(owner); }
    }

    private static void EndPending(GatherRuntime owner)
    {
        if (--owner.Pending == 0 && owner.Retired) owner.Quiesced.TrySetResult();
    }

    public bool HasPendingWork(RuntimeMapKey runtime) => RuntimeOf(runtime) is { } owner
        && (owner.Pending > 0 || owner.Deadlines.Count > 0);

    private void Schedule(GatherRuntime owner, TimeSpan delay, Func<Task> work, GameSession? session = null)
    {
        if (!owner.Retired) owner.Deadlines.Add((_loop.Now + delay, work, session));
    }

    public TimeSpan Interval => TimeSpan.Zero;

    public void Tick(GameTime time) => _loop.TickShards(this, time);

    /// <summary>Each loop runs the due deadlines of its own lines, on the line's map.</summary>
    public void Tick(GameTime time, ShardView shard)
    {
        // Copied only when a deadline is due: a deadline's work may open or retire a line.
        List<GatherRuntime>? ready = null;
        foreach (var owner in _runtimes[shard.Shard].Values)
            if (!owner.Retired && owner.Deadlines.Count > 0 && owner.Deadlines.Exists(d => d.Due <= time.Now)) (ready ??= []).Add(owner);
        if (ready == null) return;
        foreach (var owner in ready)
        {
            if (owner.Retired) continue;
            var due = owner.Deadlines.Where(d => d.Due <= time.Now).ToArray();
            owner.Deadlines.RemoveAll(d => d.Due <= time.Now);
            foreach (var deadline in due)
            {
                owner.Pending++;
                _loop.TrackRuntimeDetached(owner.Key.WorldScene, "gathering deadline", () => RunDeadlineAsync(owner, deadline.Work));
            }
        }
    }

    private async Task RunDeadlineAsync(GatherRuntime owner, Func<Task> work)
    {
        try { if (!owner.Retired) await work(); }
        catch (Exception e) { _log.LogError(e, "Gathering deadline failed"); }
        finally { EndPending(owner); }
    }

    public async Task RetireRuntimeAsync(RuntimeMapKey runtime)
    {
        if (!RuntimesOf(runtime).Remove(runtime, out var owner)) return;
        owner.Retired = true;
        owner.Deadlines.Clear();
        if (owner.Pending > 0) await owner.Quiesced.Task;
        // A gather left pending on the retired line (its player gone without a leave) is dropped by its session's
        // next request (DropStalePending); a line retires empty, so none normally remains.
        foreach (var node in owner.Nodes.Values.ToArray())
        {
            owner.Nodes.Remove(node.Uid);
            owner.SettlingNodes.Remove(node.Uid);
            await _world.RemoveUnitAsync(node);
        }
        owner.Groups.Clear();
    }

    private static bool ValidPoint(MapWorld map, GatheringSpawnPoint p)
    {
        var grounded = map.Grounded(p.Position);
        return map.Nav == null || map.IsWalkable(grounded.X, grounded.Y, grounded.Z);
    }

    private async Task FillAsync(GatherGroup group, int target)
    {
        if (group.Owner.Retired) return;
        var map = _worldData.Map(group.Runtime.SceneEntry);
        if (map == null) return;
        foreach (var point in group.Points)
        {
            if (group.Owner.Retired || group.Occupied.Count >= target) break;
            if (group.Occupied.Contains(point.Id)) continue;
            var npcId = WeightedTemplate(point.Candidates);
            if (npcId == 0 || _data.Row("NPCConfig", npcId) is not { } npc) continue;
            long collectionId = GameData.Int(npc, "_iSubTypeValue");
            if (_data.Row("LifeCollectionConfig", collectionId) == null) continue;
            int interactionId = FirstInt(npc, "_iInteractID");
            if (interactionId <= 0 || _data.Row("NPCInteractConfig", interactionId) is not { } interaction
                || GameData.Int(interaction, "_iStatusID") != 5) continue;
            var pos = map.Grounded(point.Position);
            var node = new GatheringUnit
            {
                Uid = UidBase | ++_serial, SceneEntry = group.Runtime.SceneEntry, RuntimeMap = group.Runtime,
                X = pos.X, Y = pos.Y, Z = pos.Z, Face = point.Position.Face,
                Source = point, NpcId = npcId, CollectionId = collectionId, InteractionId = interactionId,
                GenerationId = Guid.NewGuid().ToString("N"),
                Name = _data.TextOf(npc, "_kName"), Camp = (int)GameData.Int(npc, "_iCamp"),
                InteractDistance = Math.Max(1, GameData.Int(npc, "_iInteractDistance")),
                SharedLimit = NthInt(npc, "_iCTimes", 0), PersonalLimit = NthInt(npc, "_iCTimes", 1),
                CooldownSeconds = Math.Max(0, (int)GameData.Int(npc, "_iInterval")),
                BornTimeMs = _loop.NowMs,
            };
            group.Occupied.Add(point.Id);
            group.Owner.Nodes[node.Uid] = node;
            await _world.AddUnitAsync(node);
            if (group.Owner.Retired && group.Owner.Nodes.Remove(node.Uid)) await _world.RemoveUnitAsync(node);
        }
        _log.LogInformation("Gathering group {Group}/{Refresh} on {Scene}: {Count}/{Target} authored points live",
            group.Points[0].GroupId, group.Points[0].RefreshId, group.Runtime, group.Occupied.Count, group.Target);
    }

    private int WeightedTemplate(IReadOnlyList<(int NpcId, int Weight)> candidates)
    {
        int total = candidates.Sum(c => c.Weight);
        if (total <= 0) return 0;
        int roll = _random.Next(total);
        foreach (var (id, weight) in candidates)
        {
            roll -= weight;
            if (roll < 0) return id;
        }
        return candidates[^1].NpcId;
    }

    private static int FirstInt(JsonElement row, string field) => NthInt(row, field, 0);
    private static int NthInt(JsonElement row, string field, int index) =>
        row.TryGetProperty(field, out var values) && values.ValueKind == JsonValueKind.Array && values.GetArrayLength() > index
            ? (int)(GameData.Number(values[index]) ?? 0) : 0;

    /// <summary>5010 map/point count wins for the client; read it for server refusal across AOI/reconnect too (§2.2).</summary>
    private static int PersonalCount(GameSession session, GatheringUnit node)
    {
        int live = node.PersonalCounts.GetValueOrDefault(session.Role!.Id);
        int saved = session.Season.LifeJob?.GeneralCollectionTimesByMap.GetValueOrDefault(node.SceneEntry)?
            .Times.GetValueOrDefault(node.Source.Id) ?? 0;
        return Math.Max(live, saved);
    }

    private int InteractionCondition(GameSession session, GatheringUnit node)
    {
        if (_data.Row("NPCInteractConfig", node.InteractionId) is not { } interaction
            || _data.Row("NPCConfig", node.NpcId) is not { } npc) return ErrorCodes.NpcParameter;
        if (GameData.Int(interaction, "_iNPCCondition") != 0) return ErrorCodes.NpcParameter;
        return !_functions.ConditionMet(session, GameData.Int(npc, "_kNpcShowCondition"))
            || !_functions.ConditionMet(session, GameData.Int(interaction, "_iCondition"))
            || !_functions.ConditionMet(session, GameData.Int(interaction, "_iButtenCond"))
            ? ErrorCodes.LifeRequirements : 0;
    }

    /// <summary>32700 must echo req; player position/time/target fields never authorize an actor (spec §3.1).</summary>
    public async Task<bool> TryInteractAsync(GameSession session, NpcInteractionReq req)
    {
        // A node of the player's own line: one elsewhere is answered as a node that is gone (the map's own loop keeps it).
        if (!IsNodeUid(req.NpcUid) || RuntimeOf(session.RuntimeMap) is not { } here || !here.Nodes.TryGetValue(req.NpcUid, out var node)) return false;
        DropStalePending(session);
        long now = _loop.NowMs;
        int interactionError = session.Role == null ? ErrorCodes.NpcMissing : InteractionCondition(session, node);
        int code = session.Role == null ? ErrorCodes.NpcMissing
            : session.SceneLoading || session.SceneEntry != node.SceneEntry || session.WorldScene != node.WorldScene
              || here.Retired || node.RuntimeMap != here.Key
              || req.SceneConfigId != session.SceneEntry ? ErrorCodes.SwitchingScenes
            : session.Dead || req.InteractionId != node.InteractionId ? ErrorCodes.NpcParameter
            : !session.VisibleUnits.Contains(node) || !Near(session, node) ? ErrorCodes.NpcTooFar
            : node.Depleted || here.SettlingNodes.Contains(node.Uid) ? ErrorCodes.Cooldown
            : _pending.ContainsKey(session) ? ErrorCodes.Cooldown
            : node.PersonalLimit > 0 && PersonalCount(session, node) >= node.PersonalLimit ? ErrorCodes.Cooldown
            : node.Cooldowns.GetValueOrDefault(session.Role.Id) >= now / 1000 ? ErrorCodes.Cooldown
            : interactionError != 0 ? interactionError
            : _lifeJobs.CheckGather(session, node.CollectionId);
        await session.SendGameAsync(Interaction, new NpcInteractionRsp { Result = code, Req = req });
        if (code != 0) return true;

        var collection = _data.Row("LifeCollectionConfig", node.CollectionId)!.Value;
        int duration = Math.Max(1, _lifeJobs.GatheringDuration(session, node.CollectionId));
        int playId = FirstInt(collection, "_iPlayParam");
        int gameId = SelectedGame(collection);
        if (gameId > 0 && _data.Row("LifeGameConfig", gameId) is { } game)
        {
            // The client starts the game after PublicParamConfig's countdown, then runs
            // LifeGameConfig._iDuration before posting 33516 (inferred from UI/config).
            int countdown = Math.Max(0, (int)(Data.Config.PublicParams.Of(_data).LifeJobGameCountdown ?? 0)) * 1000;
            duration = countdown + Math.Max(1, (int)GameData.Int(game, "_iDuration"));
        }
        else gameId = 0;

        long end = now + duration;
        var state = new CollectionState { PlayInfo = new InteractPlayInfo { PlayConfigId = playId, PlayEndTimeStamp = end } };
        if (gameId > 0)
            state.MinigameInfo = new CollectMinigameInfo
            {
                MiniGameId = gameId, Round = 1, NpcId = node.Uid, JobId = (int)GameData.Int(collection, "_iJobId")
            };
        // (inferred) The wire has no retry token. This server-admitted cast owns one source;
        // a refreshed actor, even on the same authored point, is a new generation.
        string source = $"gather/{RewardSourceId.ProcessRun}/{node.GenerationId}/{Guid.NewGuid():N}";
        _pending.AddOrUpdate(session, new PendingGather(node, session.Position.Clone(), now, end, gameId, source));
        await session.SendGameAsync(StateChange, new InteractChangeNtf
        {
            Uid = session.Role!.Id,
            DataInfo = new InteractInfo
            {
                EType = InteractInfo.Types.EState.Collection, StateId = 5,
                ActiveObjId = node.Uid, InteractConfigId = node.InteractionId, CollectionInfo = state
            },
        });
        if (gameId == 0)
            Schedule(here, TimeSpan.FromMilliseconds(duration), () => CompleteAsync(session, node.Uid), session);
        else
            Schedule(here, TimeSpan.FromMilliseconds(duration + 5000), () => ExpireMiniGameAsync(session, node.Uid), session);
        return true;
    }

    /// <summary>Choose an _iGameplay weighted entry; only an explicit configured game id enters 33516 (inferred).</summary>
    private int SelectedGame(JsonElement collection)
    {
        if (!collection.TryGetProperty("_iGameplay", out var options) || options.ValueKind != JsonValueKind.Array) return 0;
        var choices = new List<(int Weight, int GameId)>();
        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Array || option.GetArrayLength() < 2) continue;
            int weight = (int)(GameData.Number(option[0]) ?? 0);
            int gameId = (int)(GameData.Number(option[1]) ?? 0);
            if (weight > 0) choices.Add((weight, gameId));
        }
        int total = choices.Sum(c => c.Weight);
        if (total <= 0) return 0;
        int roll = _random.Next(total);
        foreach (var (weight, gameId) in choices)
        {
            roll -= weight;
            if (roll < 0) return gameId > 0 && _data.Row("LifeGameConfig", gameId) != null ? gameId : 0;
        }
        return 0;
    }

    private static bool Near(GameSession session, GatheringUnit node)
    {
        float dx = session.Position.X - node.X, dz = session.Position.Z - node.Z;
        float reach = node.InteractDistance + InteractionSlack;
        float dy = session.Position.Y - node.Y;
        return dx * dx + dy * dy + dz * dz <= reach * reach;
    }

    private async Task CompleteAsync(GameSession session, long nodeUid)
    {
        if (!_pending.TryGetValue(session, out var pending) || pending.Node.Uid != nodeUid || pending.GameId != 0) return;
        if (_loop.NowMs < pending.EndMs)
        {
            if (RuntimeOf(pending.Node.RuntimeMap) is { } owner)
                Schedule(owner, TimeSpan.FromMilliseconds(pending.EndMs - _loop.NowMs),
                    () => CompleteAsync(session, nodeUid), session);
            return;
        }
        await SettleAsync(session, pending, 0);
    }

    /// <summary>33516 accepts only a selected, still-pending node/game; replay cannot grant twice (spec §3.3).</summary>
    public async Task FinishMiniGameAsync(GameSession session, FinishLifeJobGameReq req)
    {
        int code = !_pending.TryGetValue(session, out var pending) || pending.GameId == 0
            || pending.GameId != req.GameId || pending.Node.Uid != req.NpcGuid
            || req.Rating is < 1 or > 5 || _data.Row("LifeGamePlayAward", req.Rating) is null
            ? ErrorCodes.NpcParameter : 0;
        if (code == 0)
        {
            long now = _loop.NowMs;
            if (now < pending!.EndMs || now > pending.EndMs + 5000) code = ErrorCodes.Cooldown;
            else
            {
                // The exact rating is client-reported; the server bounds it to the selected pending
                // game, configured rating rows and completed game window. Scoring is not observable here.
                int extra = Math.Max(0, (int)GameData.Int(_data.Row("LifeGamePlayAward", req.Rating)!.Value, "_iExtraAwardNum"));
                code = await SettleAsync(session, pending, extra);
            }
        }
        await session.SendGameAsync(MiniGame, new FinishLifeJobGameResp { Result = code });
    }

    private async Task ExpireMiniGameAsync(GameSession session, long nodeUid)
    {
        if (_pending.TryGetValue(session, out var pending) && pending.Node.Uid == nodeUid && pending.GameId > 0)
            await InterruptAsync(session);
    }

    private async Task<int> SettleAsync(GameSession session, PendingGather pending, int extraAwards)
    {
        if (!_pending.TryGetValue(session, out var current) || !ReferenceEquals(current, pending))
            return ErrorCodes.Cooldown;
        var node = pending.Node;
        if (RuntimeOf(node.RuntimeMap) is not { Retired: false } owner) return ErrorCodes.NpcMissing;
        if (pending.ExtraAwards is { } fixedExtra && fixedExtra != extraAwards) return ErrorCodes.NpcParameter;
        owner.Deadlines.RemoveAll(d => d.Session == session);
        // Reward sends can yield on CharacterService.Lock. Reserve the node before any yield so two
        // characters cannot both consume a shared-limit-one actor in the same game-loop turn.
        if (!owner.SettlingNodes.Add(node.Uid))
        {
            await SendIdleAsync(session, interrupted: true);
            return ErrorCodes.Cooldown;
        }
        owner.Pending++;
        bool retainReservation = false;
        try
        {
            int code = 0;
            if (!pending.Committed)
            {
                if (pending.Failures > 0)
                {
                    bool claimed;
                    try { claimed = await _character.RewardSourceCommittedAsync(pending.SourceKey); }
                    catch { retainReservation = true; throw; }
                    if (claimed)
                    {
                        retainReservation = true;
                        throw new InvalidOperationException("Committed gathering source requires role reload");
                    }
                }
                code = ValidatePending(session, pending);
                if (code == 0)
                {
                    using var held = await CharacterService.Lock(session,
                        [Ownership.ReservationKey.MapEntity("gathering", node.GenerationId, node.WorldScene)]);
                    code = ValidatePending(session, pending);
                    if (code == 0 && pending.Resolution == null)
                    {
                        var resolved = _lifeJobs.ResolveGather(session, node.CollectionId, extraAwards,
                            node.SceneEntry, node.Source.Id);
                        code = resolved.Error;
                        pending.Resolution = resolved.Resolution;
                        if (code == 0)
                        {
                            pending.ExtraAwards = extraAwards;
                            pending.Settlement = new RewardSettlement(pending.SourceKey, "gather-yield");
                        }
                    }
                    if (code == 0)
                    {
                        try
                        {
                            code = await _lifeJobs.CompleteGatherAsync(session, pending.Resolution!,
                                pending.Settlement!, () =>
                                {
                                    // The callback runs after the writer commit and before any economic notice.
                                    node.TotalCollectCount++;
                                    node.PersonalCounts[session.Role!.Id] = PersonalCount(session, node);
                                    if (node.CooldownSeconds > 0)
                                        node.Cooldowns[session.Role.Id] = _loop.NowSec + node.CooldownSeconds;
                                    pending.Committed = true;
                                });
                        }
                        catch (Exception e)
                        {
                            if (pending.Committed && pending.Settlement!.Committed)
                            {
                                _log.LogWarning(e, "Committed gathering {Source} failed to publish a later notice", pending.SourceKey);
                                code = 0;
                            }
                            else
                            {
                                bool committed;
                                try { committed = await _character.RewardSourceCommittedAsync(pending.SourceKey); }
                                catch
                                {
                                    retainReservation = true;
                                    throw;
                                }
                                if (committed)
                                {
                                    retainReservation = true;
                                    throw new InvalidOperationException("Committed gathering source requires role reload", e);
                                }
                                _log.LogError(e, "Gathering {Source} failed before commit", pending.SourceKey);
                                if (++pending.Failures == 1 && !owner.Retired)
                                {
                                    Schedule(owner, TimeSpan.FromSeconds(1), async () =>
                                    {
                                        await SettleAsync(session, pending, pending.ExtraAwards!.Value);
                                    });
                                    return ErrorCodes.Cooldown;
                                }
                                code = ErrorCodes.Cooldown;
                            }
                        }
                    }
                }
            }
            _pending.Remove(session); // settlement is terminal before any fallible AOI presentation
            if (code == 0)
            {
                try { await _world.ToUnitViewersAsync(node, EntityBaseChange, node.CollectionChange()); }
                finally { if (node.Depleted) await DepleteAsync(node); }
            }
            await SendIdleAsync(session, interrupted: code != 0);
            return code;
        }
        finally
        {
            try
            {
                if (!retainReservation) owner.SettlingNodes.Remove(node.Uid);
                else
                {
                    if (session.Owner is { } roleOwner) roleOwner.State = Ownership.RoleOwnerState.RecoveryRequired;
                    session.CancelPendingCharacterIntents();
                    session.AbortForRecovery();
                    // This deadline belongs to the resource, so disconnect cannot cancel reconciliation.
                    ScheduleSourceRecovery(session, pending, owner);
                }
            }
            finally { EndPending(owner); }
        }
    }

    private void ScheduleSourceRecovery(GameSession session, PendingGather pending, GatherRuntime owner)
    {
        if (owner.Retired) return;
        var delay = TimeSpan.FromSeconds(5);
        // Only the runtime callback claims this sentinel; the ordinary ticker cannot steal recovery work.
        var deadline = (TimeSpan.MaxValue, (Func<Task>)(() => ReconcileSourceAsync(session, pending, owner)), (GameSession?)null);
        owner.Deadlines.Add(deadline);
        // An Apply fault quarantines the role and therefore blocks the legacy Realm ticker.
        // Source reconciliation needs only a read and this resource's runtime; it must still run.
        try
        {
            _loop.ScheduleRuntime(owner.Key.WorldScene, delay, async () =>
        {
            if (owner.Retired || !owner.Deadlines.Remove(deadline)) return;
            owner.Pending++;
            await RunDeadlineAsync(owner, deadline.Item2);
        });
        }
        catch { owner.Deadlines.Remove(deadline); throw; }
    }

    private async Task ReconcileSourceAsync(GameSession session, PendingGather pending, GatherRuntime owner)
    {
        if (owner.Retired) return;
        bool paid;
        try { paid = await _character.RewardSourceCommittedAsync(pending.SourceKey); }
        catch
        {
            ScheduleSourceRecovery(session, pending, owner);
            return;
        }
        var node = pending.Node;
        if (paid && !pending.Committed)
        {
            pending.Committed = true;
            node.TotalCollectCount++;
            if (pending.Resolution is { } resolved)
            {
                if (resolved.Life.GeneralCollectionTimesByMap.TryGetValue(node.SceneEntry, out var counts))
                    node.PersonalCounts[resolved.RoleId] = counts.Times.GetValueOrDefault(node.Source.Id);
                if (node.CooldownSeconds > 0)
                    node.Cooldowns[resolved.RoleId] = _loop.NowSec + node.CooldownSeconds;
            }
        }
        if (_pending.TryGetValue(session, out var current) && ReferenceEquals(current, pending)) _pending.Remove(session);
        owner.SettlingNodes.Remove(node.Uid);
        if (node.Depleted) await DepleteAsync(node);
    }

    private int ValidatePending(GameSession session, PendingGather pending)
    {
        var node = pending.Node;
        if (session.Role == null || session.SceneLoading || session.Dead || session.SceneEntry != node.SceneEntry
            || session.WorldScene != node.WorldScene || session.Combat.LastCombatMs >= pending.StartedMs
            || RuntimeOf(node.RuntimeMap) is not { Retired: false } owner
            || !owner.Nodes.ContainsKey(node.Uid) || node.Depleted || !Near(session, node)
            || Moved(session.Position, pending.StartPosition)) return ErrorCodes.NpcMissing;
        if (node.PersonalLimit > 0 && PersonalCount(session, node) >= node.PersonalLimit
            || node.Cooldowns.GetValueOrDefault(session.Role.Id) >= _loop.NowSec)
            return ErrorCodes.Cooldown;
        int interactionError = InteractionCondition(session, node);
        return interactionError != 0 ? interactionError : _lifeJobs.CheckGather(session, node.CollectionId);
    }

    private async Task DepleteAsync(GatheringUnit node)
    {
        if (RuntimeOf(node.RuntimeMap) is not { } owner || !owner.Nodes.Remove(node.Uid)) return;
        if (!owner.Groups.TryGetValue((node.Source.GroupId, node.Source.RefreshId), out var group)) { await _world.RemoveUnitAsync(node); return; }
        group.Occupied.Remove(node.Source.Id);
        Schedule(group.Owner, TimeSpan.FromSeconds(group.RefreshSeconds), async () =>
        {
            if (group.Owner.Retired) return;
            // One timer per consumed node restores every depletion. Under the configured minimum,
            // refill to target at once (inferred RefreshInfo population policy).
            await FillAsync(group, group.Occupied.Count < group.Minimum
                ? group.Target : Math.Min(group.Target, group.Occupied.Count + 1));
        });
        await _world.RemoveUnitAsync(node);
    }

    /// <summary>An accepted WALK interrupts only once the authoritative position actually moved (spec §4).</summary>
    public Task PlayerMovedAsync(GameSession session)
    {
        if (!_pending.TryGetValue(session, out var pending)) return Task.CompletedTask;
        return Moved(session.Position, pending.StartPosition) ? InterruptAsync(session) : Task.CompletedTask;
    }

    private static bool Moved(Vec3 current, Vec3 start)
    {
        float dx = current.X - start.X, dy = current.Y - start.Y, dz = current.Z - start.Z;
        return dx * dx + dy * dy + dz * dz > 0.01f;
    }

    /// <summary>Scene leave/disconnect/movement cancels any pending reward. Disconnect may set notify=false.</summary>
    public async Task InterruptAsync(GameSession session, bool notify = true)
    {
        if (!_pending.Remove(session, out var pending)) return;
        // A removed node's line may be retired and unplaced: its deadline finds no pending and ends.
        if (!pending.Node.Removed) RuntimeOf(pending.Node.RuntimeMap)?.Deadlines.RemoveAll(d => d.Session == session);
        if (notify && session.Role != null) await SendIdleAsync(session, interrupted: true);
    }

    /// <summary>A gather whose node or line went away under it (no leave seen) holds nothing: dropped before a new interaction.</summary>
    private void DropStalePending(GameSession session)
    {
        // A gather on another map is stale too (the session cannot finish it there), and its line is not looked up.
        if (_pending.TryGetValue(session, out var pending) && (pending.Node.Removed || pending.Node.RuntimeMap != session.RuntimeMap
            || RuntimeOf(pending.Node.RuntimeMap) is null or { Retired: true }))
            _pending.Remove(session);
    }

    private static Task SendIdleAsync(GameSession session, bool interrupted) => session.Role == null ? Task.CompletedTask
        : session.SendGameAsync(StateChange, new InteractChangeNtf
        {
            Uid = session.Role.Id, DataInfo = new InteractInfo { EType = InteractInfo.Types.EState.Idle }, Interrupt = interrupted,
        });
}
