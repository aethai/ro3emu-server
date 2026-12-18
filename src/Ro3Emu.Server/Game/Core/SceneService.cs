using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Map changes and what a map holds: 70010 sends the client to a map, which then reports 30005; the
/// arrival position goes in the ENTITYSELF that follows, together with every NPC, portal and Kafra of the map (the client
/// destroys all units on a map change). Also NPC interaction (32700: portals, Kafras, dialogs), 30012 / 30131 jumps and
/// the walk check against the client's nav grid.
/// </summary>
public sealed partial class SceneService(
    IOptions<ServerOptions> options, World world, WorldData worldData, MonsterService monsters, BuffService buffs,
    Data.GameData data, ILogger<SceneService> log, PublicLineManager lines, TimeProvider clock, CheatMonitor cheats,
    GameLoop loop)
    : Messaging.INpcInteractionHandler
{
    int Messaging.INpcInteractionHandler.Order => 1000;
    async Task<bool> Messaging.INpcInteractionHandler.TryInteractAsync(GameSession session, NpcInteractionReq request)
    {
        await InteractAsync(session, request);
        return true;
    }
    public const uint NpcInteraction = 32700;
    public const uint SceneTeleport = 30012;
    public const uint CustomJumpMap = 30131;
    public const uint ClientNpcInteract = 31208;
    public const uint DialogueActionTrigger = 31207;
    public const uint ClientEnterArea = 31209;

    /// <summary>NPCInteractConfig ids: 8 = walk into a portal (EnterTeleport), 9 = Kafra teleport (PublicParamConfig.CapraTeleportMap).</summary>
    private const int InteractPortal = 8;
    private const int InteractKafraTeleport = 9;

    /// <summary>How far the player may stand from an NPC it talks to (NPCConfig._iInteractDistance is 2-4; client positions lag).</summary>
    private const float InteractSlack = 8f;

    public const int LeaveOrderCombat = -200;
    public const int LeaveOrderTowerPets = -100;
    public const int LeaveOrderInteraction = -75;
    public const int LeaveOrderInstance = -50;

    /// <summary>Dungeon owners clean up on every exit and start combat only after the loaded-scene handshake.</summary>
    public AsyncHook<GameSession> Leaving { get; } = new("Scene.Leaving");
    /// <summary>Reconcile destination-dependent appearance before ENTITYSELF and the first AOI snapshot.</summary>
    public AsyncHook<GameSession> BeforeSelf { get; } = new("Scene.BeforeSelf");
    public AsyncHook<GameSession> Loaded { get; } = new("Scene.Loaded");
    /// <summary>Replays require the entity bases installed by JoinAsync.</summary>
    public AsyncHook<GameSession> AfterLoaded { get; } = new("Scene.AfterLoaded");
    private readonly HashSet<Func<GameSession, Task>> _ownedAfterLoaded = [];
    /// <summary>Shared keys a loaded hook writes for this session (a hook that writes beyond the role declares them
    /// here when it registers).</summary>
    public OrderedHook<Func<GameSession, Ownership.ReservationKey[]>> LoadedKeys { get; } = new("Scene.LoadedKeys");

    /// <summary>The loaded hooks reserve the role's own keys plus what the hooks declare, not Realm. The scope audits
    /// (LoginScopeAuditTests, OwnerRegistry's no-expansion check) guard that nothing else is needed.</summary>
    private Ownership.ReservationKey[] HookKeys(GameSession s) =>
        [.. RoleKeys(s), .. LoadedKeys.Handlers.SelectMany(keys => keys(s))];

    /// <summary>The unowned after-loaded hooks (effect replay, revive info) touch only the role: they do not take the
    /// loaded hooks' declared world keys again (stage E1.5, Q165).</summary>
    private static Ownership.ReservationKey[] RoleKeys(GameSession s) =>
        s.Role is { } role ? [Ownership.ReservationKey.Role(role.Id), Ownership.ReservationKey.Lifecycle(role.Id)] : [];

    /// <summary>Declared keys follow session and shared state (escort membership, guild, season), which may change
    /// while the hooks wait: re-admit until the admitted reservation still covers them.</summary>
    private static async Task<Ownership.LegacyOwnerScope> EnterHooksAsync(Ownership.OwnerRegistry owners, string origin,
        GameSession s, Func<GameSession, Ownership.ReservationKey[]> keys)
    {
        while (true)
        {
            var scope = await owners.EnterAsync(origin, keys(s));
            if (owners.Reservations.Covers(scope.Context.Operation, keys(s))) return scope;
            scope.Dispose();
        }
    }
    /// <summary>Keep the original hook order while an opted-in hook admits its own participants.</summary>
    internal void AddOwnedAfterLoaded(Func<GameSession, Task> handler)
    { AfterLoaded.Subscribe(handler); _ownedAfterLoaded.Add(handler); }
    public Func<GameSession, WorldNpc, NpcInteractionReq, int>? ValidateInteraction { get; set; }
    public Func<GameSession, WorldNpc, NpcInteractionReq, Task>? ApplyInteraction { get; set; }
    /// <summary>Optional source-bound work begins only when capacity is granted for the actual handoff. <c>Arrived</c> runs
    /// once the transfer is current at the destination, on its loop (stage E1.5), before the client can report it loaded.</summary>
    public sealed record TransferStart(Func<GameSession, bool> Begin, Action<GameSession> Cancel,
        Func<GameSession, bool>? Valid = null, Action<GameSession>? Arrived = null);
    public Func<GameSession, long, MapPoint?, int, TransferStart?, Task<bool>>? QueuePublicAdmission { get; set; }
    public Func<GameSession, long, int>? PreferredLine { get; set; }
    public SyncHook<RuntimeMapKey> PublicLineOpened { get; } = new("Scene.PublicLineOpened");
    /// <summary>A real player starts entering a public map: its line and monsters are ready, its client has not been told
    /// to load it yet. In-process bots of that map wake here, so the player never sees them start moving; their new places
    /// are set before this returns, so the player's first view of the map already has them.</summary>
    public AsyncHook<RuntimeMapKey> PlayerEntering { get; } = new("Scene.PlayerEntering");

    /// <summary>
    /// Sends the player to <paramref name="scene"/> at <paramref name="at"/> (default: the map's born point). Walks are
    /// dropped until the client reports the map loaded.
    /// </summary>
    public async Task<bool> EnterSceneAsync(GameSession s, long scene, MapPoint? at = null, int reason = 0,
        long instanceId = 0, TransferStart? transfer = null, int lineNumber = 0,
        SwitchSceneSourceType source = SwitchSceneSourceType.SwitchSceneSourceNone, bool createLine = false)
    {
        var role = s.Role;
        var lease = s.Attachment;
        long generation = s.SceneGeneration, sourceScene = s.SceneEntry, sourceInstance = s.InstanceId;
        await s.SceneTransitionGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(s.Role, role) || !ReferenceEquals(s.Attachment, lease) || lease?.Cancelled == true
                || s.SceneGeneration != generation || s.SceneEntry != sourceScene || s.InstanceId != sourceInstance)
                return false;
            return await EnterSceneCoreAsync(s, scene, at, reason, instanceId, transfer, lineNumber, source, createLine);
        }
        finally { s.SceneTransitionGate.Release(); }
    }

    private async Task<bool> EnterSceneCoreAsync(GameSession s, long scene, MapPoint? at, int reason, long instanceId,
        TransferStart? transfer, int lineNumber, SwitchSceneSourceType source, bool createLine)
    {
        var role = s.Role;
        var lease = s.Attachment;
        var map = worldData.Map(scene);
        // Unknown scene: refuse, unless no client data was exported at all (then nothing is known and anything goes).
        if (map == null && data.Table("MapConfig").Count > 0) return false;
        // Dungeon admission belongs to 30400 / 32801; a generic teleport must not create a public dungeon.
        if (data.Row("DungeonConfig", scene) != null && instanceId == 0) return false;
        // (inferred) A scene the client lacks a Unity scene or its scene-editor module for never loads.
        if (map != null && !worldData.ClientCanEnter(scene)) return false;
        if (s.WorldState.SceneRecoveryRequired || s.Handoff is { Completing: false }) return false;
        if (s.Handoff is { Completing: true } completing && completing.Destination.SceneEntry == scene)
        {
            // A private return recovery may be superseded after its ACK, but cannot turn into a different
            // runtime of the same config while publication is suspended (30005 has no line/instance nonce).
            if (createLine || instanceId != s.InstanceId || lineNumber > 0 && lineNumber != s.LineNumber) return false;
            if (instanceId == 0) lineNumber = s.LineNumber;
        }
        // A server-forced transition may supersede an acknowledged load still running private return hooks.
        // Client switches cannot do this; every continuation checks its generation below.
        if (s.Handoff?.Reservation is { } prior) lines.Release(s, prior);
        PublicLineManager.Reservation? reservation = null;
        if (instanceId == 0)
        {
            reservation = lines.TryReserve(s, scene, lineNumber, PreferredLine?.Invoke(s, scene) ?? 0, createLine);
            if (reservation == null)
                return lineNumber == 0 && !createLine && QueuePublicAdmission != null
                    && await QueuePublicAdmission(s, scene, at, reason, transfer);
        }
        var arrival = at ?? map?.Born ?? new MapPoint(s.Position.X, s.Position.Y, s.Position.Z, s.Face);
        if (map != null) arrival = map.Grounded(arrival);
        try
        {
            if (transfer != null && !transfer.Begin(s))
            {
                if (reservation != null) lines.Release(s, reservation);
                return false;
            }
        }
        catch
        {
            if (reservation != null) lines.Release(s, reservation);
            transfer?.Cancel(s);
            throw;
        }
        var destination = reservation?.Map ?? RuntimeMapKey.Private(scene, instanceId);
        var handoff = new SceneHandoff(++s.SceneGeneration, destination, clock.GetUtcNow().AddSeconds(LoadTimeoutSeconds), reservation)
        { AdmissionValid = transfer?.Valid, SourceScene = s.SceneEntry };
        s.Handoff = handoff;
        bool CurrentTransfer() => s.Handoff == handoff && !s.WorldState.SceneRecoveryRequired
            && ReferenceEquals(s.Role, role) && ReferenceEquals(s.Attachment, lease)
            && lease?.Cancelled != true && handoff.AdmissionValid?.Invoke(s) != false;
        try
        {
            await Leaving.InvokeAsync(s);
            await world.LeaveAsync(s, () => s.Handoff == handoff && ReferenceEquals(s.Role, role)
                && ReferenceEquals(s.Attachment, lease) && lease?.Cancelled != true);
            if (!CurrentTransfer())
            {
                if (reservation != null) lines.Release(s, reservation);
                if (s.Handoff == handoff && !s.WorldState.SceneRecoveryRequired) RequireReconnect(s, handoff);
                return false;
            }
            // From here the session belongs to its destination: the rest prepares it there, on the destination map's
            // loop (stage E1.4; a login's first scene included).
            return await world.ArriveAsync(s, destination.WorldScene, async () =>
            {
                s.Attack = null;
                s.Combat.LockTarget = 0;
                s.SceneEntry = scene;
                s.InstanceId = instanceId;
                s.RuntimeKind = destination.Kind;
                s.LineNumber = destination.LineNumber;
                s.Position = new Vec3 { X = arrival.X, Y = arrival.Y, Z = arrival.Z };
                s.ClearCarry();
                s.WorldState.PreviousPosition = s.Position;
                s.Face = arrival.Face;
                s.WorldState.LastWalkUtc = clock.GetUtcNow().UtcDateTime; // the walk before the switch is over (GameSession.WalkReportLag)
                s.WorldState.Walking = false;
                s.SceneLoading = true;
                if (instanceId == 0)
                {
                    PublicLineOpened.Invoke(destination);
                    // A solo-world bot (Game/Bots) spawns nothing: a map's monsters come with its first real player, before its
                    // bots wake beside them (PlayerEntering below), so a field nobody visits holds no live units.
                    if (!s.IsBot) await monsters.EnsureSpawnedAsync(destination);
                    if (!CurrentTransfer())
                    {
                        if (s.Handoff == handoff && !s.WorldState.SceneRecoveryRequired) RequireReconnect(s, handoff);
                        return false;
                    }
                    if (!s.IsBot)
                    {
                        await PlayerEntering.InvokeAsync(destination);
                        if (!CurrentTransfer())
                        {
                            if (s.Handoff == handoff && !s.WorldState.SceneRecoveryRequired) RequireReconnect(s, handoff);
                            return false;
                        }
                    }
                }
                log.LogInformation("{Name} -> scene {Scene} {Map} at {X:F1} {Y:F1} {Z:F1}", s.Role?.Name, scene, data.MapName(scene), arrival.X, arrival.Y, arrival.Z);
                var change = new SwitchSceneLineResp
                {
                    Result = 0,
                    SceneEntry = scene,
                    SceneID = destination.WorldScene,
                    Linenum = destination.LineNumber,
                    Reason = (SwitchSceneReasonType)reason,
                    ESource = source,
                };
                // Kept for a reconnect: a transport lost during the awaits above takes this 70010 nowhere (#812). A reconnect
                // that already gave the client this map as its sceneId has it switching by itself, so it is not sent twice.
                handoff.Switch = change;
                handoff.Prepared.TrySetResult();
                if (handoff.AnnouncedScene != scene || scene == handoff.SourceScene)
                    await s.SendGameAsync(MsgId.SwitchSceneLine, change);
                if (!CurrentTransfer())
                {
                    RequireReconnect(s, handoff);
                    return false;
                }
                transfer?.Arrived?.Invoke(s);
                return true;
            });
        }
        catch
        {
            try { transfer?.Cancel(s); }
            finally { RequireReconnect(s, handoff); }
            throw;
        }
        finally { handoff.Prepared.TrySetResult(); }
    }

    /// <summary>
    /// Why a plain map change (warp, login) cannot place a player on <paramref name="scene"/>, or null when it can:
    /// the same rules <see cref="EnterSceneAsync"/> applies before it sends 70010.
    /// </summary>
    public string? Unplaceable(long scene)
    {
        if (worldData.Map(scene) == null) return data.Table("MapConfig").Count > 0 ? "there is no such scene" : null;
        if (data.Row("DungeonConfig", scene) != null) return "it is a dungeon scene, entered only through its dungeon";
        return worldData.WhyClientCannotEnter(scene);
    }

    /// <summary>A server-chosen position for a login: the saved one when it is walkable, else the map's born point.</summary>
    /// <summary>The map's scene-editor born point (m_kBornPoints), where a new character starts.</summary>
    public MapPoint? BornPoint(long scene) => worldData.Map(scene) is { Born: { } born } map ? map.Grounded(born) : null;

    public MapPoint LoginPoint(long scene, Vec3 saved, float face)
    {
        var map = worldData.Map(scene);
        var point = new MapPoint(saved.X, saved.Y, saved.Z, face);
        if (map == null) return point;
        var grounded = map.Grounded(point);
        return map.IsWalkable(grounded.X, grounded.Y, grounded.Z) ? grounded : map.Born is { } born ? map.Grounded(born) : grounded;
    }

    /// <summary>30005: reply, then the player at its arrival point, then everything that lives on the map. False when the
    /// request belonged to a connection that is gone: its route publishes nothing for it.</summary>
    public async Task<bool> SceneLoadedAsync(GameSession s, SceneLoadedReq req)
    {
        log.LogInformation("{Account} loaded scene {Scene}", s.Account, req.SceneId);
        if (RepeatedLoad(s, req)) return await RepeatLoadAsync(s, req);
        // A reconnect's 1011 named the destination while it is still being prepared (its monsters, PlayerEntering), and
        // the client loaded it at once: the acknowledgment waits for the handoff to be ready (#812).
        if (s.Handoff is { Completing: false } early && !early.Prepared.Task.IsCompleted
            && await AwaitPreparedAsync(s, early, req) is var waited and not Waited.Ready)
            return waited != Waited.Dropped;
        var role = s.Role;
        var lease = s.Attachment;
        var handoff = s.Handoff;
        bool CurrentScene() => ReferenceEquals(s.Role, role) && ReferenceEquals(s.Attachment, lease)
            && lease?.Cancelled != true && s.Handoff == handoff
            && handoff != null && s.SceneGeneration == handoff.Generation && s.RuntimeMap == handoff.Destination
            && !s.WorldState.SceneRecoveryRequired && handoff.AdmissionValid?.Invoke(s) != false;
        bool valid = s.Role != null && s.SceneLoading && handoff is { Completing: false }
            && req.SceneId == s.SceneEntry && CurrentScene();
        // Claim before the first yield: two acknowledgments cannot run the publication twice.
        if (valid) handoff!.Completing = true;
        // The client's player cap for the AOI join below (0 / absent keeps the current one).
        if (valid && req.ViewMaxCount > 0) s.ViewLimit = (int)Math.Min(req.ViewMaxCount, (ulong)World.MaxViewLimit);
        await s.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedResp
        {
            Result = valid ? 0 : ErrorCodes.SceneMissing,
            SceneId = req.SceneId,
            ViewMaxCount = req.ViewMaxCount,
            NameBoardMaxCount = req.NameBoardMaxCount,
            LodHighCount = req.LodHighCount,
        });
        // A wrong-config ACK is a refusal, not evidence that the current load failed. Keep its exact claim
        // for the correct ACK or deadline; preserve the private-room wrong/repeated-packet negative path.
        if (!valid) return true;
        if (!CurrentScene() || !s.SceneLoading) return true;
        try
        {
            s.SceneLoading = false;
            foreach (var handler in BeforeSelf.Handlers)
            {
                await handler(s);
                // An opted-in private-room return can wait for death publication. A newer handoff owns its own 30005/ENTITYSELF.
                if (!CurrentScene() || s.SceneLoading) return true;
            }
            // Revive/death completion above must remain free to resolve or be superseded. Loaded hooks below include
            // persistent world/activity updates: they run under the role's keys plus the keys the hooks declare (HookKeys).
            // Loaded hooks that write a world family's state (the territories', LoadedKeys) admit that family's keys on the
            // world's loop; the hooks themselves stay the session's (stage E1.5).
            if (!await loop.InScopeAsync(s, s.Owners != null && LoadedKeys.Handlers.Any(keys => keys(s).Length > 0),
                    async () => s.Owners is { } owners ? await EnterHooksAsync(owners, "scene loaded hooks", s, HookKeys) : null,
                    LoadedHooksAsync))
                return true;
            foreach (var handler in AfterLoaded.Handlers)
            {
                using var hookScope = !_ownedAfterLoaded.Contains(handler) && s.Owners is { } hookOwners
                    ? await EnterHooksAsync(hookOwners, "scene after-loaded hook", s, RoleKeys) : null;
                if (!CurrentScene() || s.SceneLoading) return true;
                await handler(s);
                if (!CurrentScene() || s.SceneLoading) return true;
            }
            s.Handoff = null;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Scene {Scene} loaded hooks failed for {Role}; the client must reconnect", s.SceneEntry, s.Role?.Id);
            RequireReconnect(s, handoff!);
            throw;
        }
        return true;

        // The player's arrival and the loaded hooks: false when the load was superseded on the way.
        async Task<bool> LoadedHooksAsync()
        {
            if (!CurrentScene() || s.SceneLoading) return false;
            // Must follow the client's 30005: the ShowBattleUI listener lives in the freshly loaded scene logic. It leaves
            // past a world request's batch: the player's own updates are held only while SelfPending (GameSession.HoldsOwn).
            await loop.SendNowOnSessionAsync(s, () =>
                s.SendGameAsync(MsgId.EntitySelf, new EntitySelf { Base = RoleSessionService.PlayerEntity(s) }));
            s.WorldState.SelfPending = false;
            if (!CurrentScene() || s.SceneLoading) return false;
            await loop.SendNowOnSessionAsync(s, () => s.SendGameAsync(MsgId.SelfInfoEndFrameNotify, new SelfInfoEndFrameNotify()));
            if (!CurrentScene() || s.SceneLoading) return false;
            if (s.Buffs.Count > 0) await buffs.ResendAsync(s);
            if (!CurrentScene() || s.SceneLoading) return false;
            bool reconnectAoi = s.ReconnectAoiPending;
            s.ReconnectAoiPending = false;
            if (s.ReceivesMessages && worldData.Map(s.SceneEntry) is { Npcs.Count: > 0 } map)
            {
                var view = new AoIViewChangeData();
                foreach (var npc in map.Npcs) view.Bases.Add(NpcEntity(npc));
                await s.SendGameAsync(GameAoiSink.SyncAoiView, view);
                if (!CurrentScene() || s.SceneLoading) return false;
            }
            else if (reconnectAoi)
            {
                // The reconnect resync of the client completes only on a 31037/31044.
                await s.SendGameAsync(GameAoiSink.SyncAoiView, new AoIViewChangeData());
                if (!CurrentScene() || s.SceneLoading) return false;
            }
            foreach (var handler in Loaded.Handlers)
            {
                await handler(s);
                if (!CurrentScene() || s.SceneLoading) return false;
            }
            await world.JoinAsync(s, () => CurrentScene() && !s.SceneLoading);
            if (!CurrentScene() || s.SceneLoading) return false;
            if (handoff!.Reservation is { } loadedReservation) lines.Release(s, loadedReservation);
            return true;
        }
    }

    /// <summary>Presentation-only replays after a silent reconnect (map-scoped views a service pushes in
    /// <see cref="Loaded"/>). Unlike Loaded/AfterLoaded they must not persist anything.</summary>
    public AsyncHook<GameSession> Resync { get; } = new("Scene.Resync");

    private enum Waited { Ready, Refused, Dropped }

    /// <summary>Waits for an early 30005's handoff to be ready (#812). It answers only the connection that sent it
    /// (Dropped otherwise), and only for the handoff it waited on once that is ready (Refused otherwise).</summary>
    private async Task<Waited> AwaitPreparedAsync(GameSession s, SceneHandoff early, SceneLoadedReq req)
    {
        var (waitRole, waitLease, waitChannel) = (s.Role, s.Attachment, s.Channel);
        bool timedOut = false;
        try { await early.Prepared.Task.WaitAsync(TimeSpan.FromSeconds(LoadTimeoutSeconds), clock); }
        catch (TimeoutException) { timedOut = true; }
        if (!ReferenceEquals(s.Channel, waitChannel)) return Waited.Dropped;
        timedOut &= s.Handoff == early && !s.WorldState.SceneRecoveryRequired;
        if (!timedOut && s.Handoff == early && ReferenceEquals(s.Role, waitRole) && ReferenceEquals(s.Attachment, waitLease))
            return Waited.Ready;
        await s.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedResp { Result = ErrorCodes.SceneMissing, SceneId = req.SceneId });
        // A handoff that outlived its deadline ends as the load timeout ends it (ExpireLineLoad).
        if (timedOut && s.Handoff == early)
        {
            LogLoadTimedOut(log, s.Role?.Id ?? 0, early.Destination.SceneEntry, LoadTimeoutSeconds);
            RequireReconnect(s, early);
        }
        return Waited.Refused;
    }

    /// <summary>A second 30005 for a load a reconnect announced again (WorldSessionState.ReloadGeneration, #812): the
    /// client loaded the scene twice and waits for it as for the first.</summary>
    private static bool RepeatedLoad(GameSession s, SceneLoadedReq req) => s.Role != null && s.Handoff == null && !s.SceneLoading
        && !s.WorldState.SceneRecoveryRequired && req.SceneId == s.SceneEntry
        && s.WorldState.ReloadGeneration != 0 && s.WorldState.ReloadGeneration == s.SceneGeneration;

    /// <summary>Answers a repeated 30005 once, then sends the scene again as a reconnect does, under the same role and
    /// lifecycle reservations (inferred).</summary>
    private async Task<bool> RepeatLoadAsync(GameSession s, SceneLoadedReq req)
    {
        s.WorldState.ReloadGeneration = 0;
        if (s.Role is not { } role) return true;
        var lease = s.Attachment;
        var channel = s.Channel;
        long generation = s.SceneGeneration;
        bool Current() => ReferenceEquals(s.Role, role) && ReferenceEquals(s.Attachment, lease) && lease?.Cancelled != true
            && ReferenceEquals(s.Channel, channel)
            && s.SceneGeneration == generation && s.Handoff == null && !s.SceneLoading && !s.WorldState.SceneRecoveryRequired;
        await s.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedResp
        {
            Result = 0,
            SceneId = req.SceneId,
            ViewMaxCount = req.ViewMaxCount,
            NameBoardMaxCount = req.NameBoardMaxCount,
            LodHighCount = req.LodHighCount,
        });
        if (!Current()) return ReferenceEquals(s.Channel, channel);
        using var scope = s.Owners is { } owners
            ? await owners.EnterAsync("scene reload", Ownership.ReservationKey.Role(role.Id), Ownership.ReservationKey.Lifecycle(role.Id))
            : null;
        if (Current()) await ResyncAsync(s, Current);
        return ReferenceEquals(s.Channel, channel); // a request of a connection that is gone publishes nothing
    }

    /// <summary>
    /// The scene part of the silent-reconnect resync, after 1011: the own actor, its buffs,
    /// the map's NPCs (an empty 31037 when there are none: the client's resync waits for one), then what the player
    /// already sees, replayed to this client only. The caller holds the role's keys.
    /// </summary>
    public async Task ResyncAsync(GameSession s, Func<bool> current)
    {
        await s.SendGameAsync(MsgId.EntitySelf, new EntitySelf { Base = RoleSessionService.PlayerEntity(s) });
        s.WorldState.SelfPending = false;
        if (!current()) return;
        await s.SendGameAsync(MsgId.SelfInfoEndFrameNotify, new SelfInfoEndFrameNotify());
        if (!current()) return;
        if (s.Buffs.Count > 0) await buffs.ResendAsync(s);
        if (!current()) return;
        var view = new AoIViewChangeData();
        if (worldData.Map(s.SceneEntry) is { Npcs.Count: > 0 } map)
            foreach (var npc in map.Npcs) view.Bases.Add(NpcEntity(npc));
        await s.SendGameAsync(GameAoiSink.SyncAoiView, view);
        if (!current()) return;
        await world.ReplayViewAsync(s, current);
        foreach (var handler in Resync.Handlers)
        {
            if (!current()) return;
            await handler(s);
        }
    }

    /// <summary>EntityBase of a server NPC: entity type 2, NPCConfig id as template, scene-editor position.</summary>
    public static EntityBase NpcEntity(WorldNpc npc, long? nowMs = null) => new()
    {
        Uuid = (ulong)npc.Uid,
        EntityTemplateID = (ulong)npc.NpcId,
        EntityType = 2, // UT_Npc
        Name = npc.Name,
        EntityCamp = npc.Camp,
        Face = npc.Face,
        MovementInfo = new MovementInfo
        {
            Pos = new Vec3 { X = npc.X, Y = npc.Y, Z = npc.Z },
            Face = npc.Face,
            ServerTime = nowMs ?? TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds(),
        },
        NotifyType = EntityBase.Types.NotifyType.All,
    };

    /// <summary>32700: always echo the request (the client indexes req.*), then act for portals and Kafra teleports.</summary>
    public async Task InteractAsync(GameSession s, NpcInteractionReq req)
    {
        if (await TryTreasureInteractAsync(s, req)) return;
        var npc = worldData.Npc(req.NpcUid);
        // (inferred from the codes' texts).
        int code = npc == null || npc.SceneEntry != s.SceneEntry ? ErrorCodes.NpcMissing
            : s.SceneLoading ? ErrorCodes.SwitchingScenes
            : s.Dead && req.InteractionId is InteractPortal or InteractKafraTeleport ? ErrorCodes.TeleportDead
            : req.SceneConfigId != 0 && req.SceneConfigId != s.SceneEntry ? ErrorCodes.NpcParameter
            : req.Pos != null && !WorldCoreService.Finite(req.Pos) ? ErrorCodes.NpcParameter
            : !Near(s, npc) ? ErrorCodes.NpcTooFar
            : data.Row("NPCConfig", npc.NpcId) is not { } npcRow
                || !HasInteraction(npcRow, req.InteractionId, npc.Kind) ? ErrorCodes.NpcParameter
            : req.InteractionId == InteractKafraTeleport && !worldData.IsKafraDestination(req.TargetSceneEntry) ? ErrorCodes.NpcParameter : 0;
        if (code == 0 && req.InteractionId is not (InteractPortal or InteractKafraTeleport))
            code = ValidateInteraction?.Invoke(s, npc!, req) ?? 0;
        bool ok = code == 0;
        log.LogInformation("{Name} interacts {Interaction} with {Npc} {NpcName} -> {Target}: {Ok}", s.Role?.Name, req.InteractionId,
            npc?.NpcId, npc?.Name, req.TargetSceneEntry, ok ? "ok" : "refused");
        await s.SendGameAsync(NpcInteraction, new NpcInteractionRsp { Result = code, Req = req });
        if (!ok) return;
        if (req.InteractionId is not (InteractPortal or InteractKafraTeleport) && ApplyInteraction != null)
            await ApplyInteraction(s, npc!, req);

        if (req.InteractionId == InteractPortal && npc!.Target is { } target)
        {
            var arrival = PortalLanding(target.Map, target.TravelPoint);
            if (target.Map == s.SceneEntry && arrival is { } here) await TeleportInMapAsync(s, here);
            else await EnterSceneAsync(s, target.Map, arrival);
        }
        else if (req.InteractionId == InteractKafraTeleport)
        {
            var arrival = worldData.Map(req.TargetSceneEntry)?.KafraArrival;
            if (req.TargetSceneEntry == s.SceneEntry && arrival is { } here) await TeleportInMapAsync(s, here);
            else await EnterSceneAsync(s, req.TargetSceneEntry, arrival);
        }
    }

    /// <summary>Keep the scene editor's portal plus foothold when it grounds on walkable terrain. Some linked portals
    /// place that foothold in a blocked cell (10641 point 46 to 10640 point 81); use the nearby walkable layer only then
    /// (inferred, the same NavGrid fallback as Kafra arrivals).</summary>
    private MapPoint? PortalLanding(long scene, int travelPoint)
    {
        var map = worldData.Map(scene);
        if (map?.Portal(travelPoint)?.Arrival is not { } authored) return null;
        var grounded = map.Grounded(authored);
        return map.IsWalkable(grounded.X, grounded.Y, grounded.Z) ? grounded : map.Standable(authored);
    }

    private static bool Near(GameSession s, WorldNpc npc)
    {
        float dx = s.Position.X - npc.X, dz = s.Position.Z - npc.Z;
        return MathF.Sqrt(dx * dx + dz * dz) <= 4f + InteractSlack;
    }

    private static bool HasInteraction(System.Text.Json.JsonElement row, int id, WorldNpcKind kind) =>
        id == InteractKafraTeleport && kind == WorldNpcKind.Kafra
        || row.TryGetProperty("_iInteractID", out var ids) && ids.ValueKind == System.Text.Json.JsonValueKind.Array
            && ids.EnumerateArray().Any(x => Data.GameData.Number(x) == id);

    /// <summary>
    /// 30012: travel to a map's born point, for the requests the client really sends one (SceneService.Travel.cs). (inferred)
    /// A dead role gets the client's own "Cannot teleport while dead", except to its map or the town a failed load falls back to.
    /// </summary>
    public async Task SceneTeleportAsync(GameSession s, SceneTeleportReq req)
    {
        if (s.Handoff is { Completing: false } pending)
        {
            await s.SendGameAsync(SceneTeleport, new SceneTeleportRsp { Result = ErrorCodes.SwitchingScenes });
            RequireReconnect(s, pending); // failed load has no nonce: do not arm an ambiguous same-map retry
            return;
        }
        bool known = data.Row("MapConfig", req.TargetMapId) != null && worldData.Map(req.TargetMapId) != null
            && worldData.ClientCanEnter(req.TargetMapId);
        int result = !known ? ErrorCodes.SceneMissing : s.Dead && !RescueTarget(s, req.TargetMapId) ? ErrorCodes.TeleportDead : 0;
        if (result == 0 && !TravelPasses(s, TravelAllowed(s, req.TargetMapId),
            $"30012 scene {s.SceneEntry} -> {req.TargetMapId}, reason {req.TeleportReason?.EType}"))
            result = ErrorCodes.Parameter;
        await s.SendGameAsync(SceneTeleport, new SceneTeleportRsp { Result = result });
        if (result == 0) await EnterSceneAsync(s, req.TargetMapId);
    }

    /// <summary>The role's own map or the main city.</summary>
    private bool RescueTarget(GameSession s, long target) => target == s.SceneEntry || IsMainCity(target);

    /// <summary>30131: an authored jump to a numbered point of a map (e.g. the palace guard), AuthoredJumps. A dialog needs a
    /// living role in a loaded scene.</summary>
    public async Task CustomJumpAsync(GameSession s, ClientCustomJumpMapReq req)
    {
        if (s.Dead || s.SceneLoading)
        {
            await s.SendGameAsync(CustomJumpMap, new ClientCustomJumpMapResp { Result = s.Dead ? ErrorCodes.TeleportDead : ErrorCodes.SwitchingScenes });
            return;
        }
        var map = data.Row("MapConfig", req.SceneId) != null ? worldData.Map(req.SceneId) : null;
        var point = map?.Points.GetValueOrDefault(req.PointId);
        if (point != null && !TravelPasses(s, AuthoredJumps().Contains((req.SceneId, req.PointId)),
            $"30131 scene {s.SceneEntry} -> {req.SceneId} point {req.PointId}"))
            point = null;
        await s.SendGameAsync(CustomJumpMap, new ClientCustomJumpMapResp { Result = point != null ? 0 : map == null ? ErrorCodes.SceneMissing : ErrorCodes.Parameter });
        if (point is { } p) await EnterSceneAsync(s, req.SceneId, p);
    }

    /// <summary>30016: destination resolved and authorized by the active task, without a 30131 acknowledgement.</summary>
    public async Task<bool> TaskTrackTeleportAsync(GameSession s, long sceneEntry, long pointId)
    {
        if (s.SceneLoading || s.Dead || data.Row("MapConfig", sceneEntry) == null) return false;
        var point = worldData.Map(sceneEntry)?.Points.GetValueOrDefault(pointId);
        if (point == null) return false;
        if (sceneEntry != s.SceneEntry) return await EnterSceneAsync(s, sceneEntry, point);
        await TeleportInMapAsync(s, point.Value);
        return true;
    }

    /// <summary>
    /// Whether the client moves every unit of this scene on surfaces: the novice "reverse" dungeon
    /// (PublicParamConfig.NoviceDungeonReverseDungeonID, 1000301 Ant Queen's Nest, walked on its ceiling). (proven)
    /// LC_Scene_Sync.lua:1142-1145 sets m_bReverseDungeon for that scene id, LC_UnitBase.lua:765-776 copies it to every
    /// unit's m_bReverseMode and LC_Movement_Base.lua:237-240 turns it into m_bMoveOnSurface, the local player's
    /// movement included (LC_Movement_AStarAgentNew -> LC_Movement_Smooth_Local -> LC_Movement_Smooth -> LC_Movement_Base).
    /// </summary>
    public bool MovesOnSurface(long sceneEntry) =>
        sceneEntry != 0 && Data.Config.PublicParams.Of(data).NoviceDungeonReverseDungeonID == sceneEntry;

    internal Func<GameSession, Task>? AfterTeleport { get; set; }

    /// <summary>
    /// Same-map teleport of the local player (MOVEMENT_CHANGE), then the watchers are told. (proven) The client applies
    /// transType 2 ForceTeleport to its controlled unit only when that unit does not move on surfaces
    /// (LC_Scene_Sync.lua:3569-3603, _syncUnitMoveState); in a surface scene it ignores it and the player stays where
    /// it was, so there the teleport goes as transType 1 ResetPos, which it applies to its controlled unit in every
    /// scene (LC_Scene_Sync.lua:3613-3688 -> LC_Unit_Player.ResetPos, LC_Unit_Player.lua:1808-1830). Watchers apply
    /// either type to other units (LC_Scene_Sync.lua:3707-3724).
    /// </summary>
    public async Task TeleportInMapAsync(GameSession s, MapPoint at)
    {
        if (worldData.Map(s.SceneEntry) is { } map) at = map.Grounded(at);
        await PlaceAsync(s, at, MovesOnSurface(s.SceneEntry) ? MovementTransitionType.MoveTransResetPos : MovementTransitionType.MoveTransForceTeleport,
            toViewers: false);
    }

    /// <summary>
    /// A leap onto or off a wall to <paramref name="at"/>, already grounded by the caller (MoveTransJumpWall).
    /// LC_Scene_Sync._onMovementChange reads only uid, transType, movementInfo.pos and .face; _syncUnitMoveState plays
    /// the leap from them with PublicParamConfig JumpUpWallData when pos.y is above the unit, else JumpDownWallData
    /// (initVelocity [1]/100, gravity -[2], effects [3..5], audio [6]/[7]). Viewers get the same leap.
    /// </summary>
    public Task JumpWallAsync(GameSession s, MapPoint at) =>
        PlaceAsync(s, at, MovementTransitionType.MoveTransJumpWall, toViewers: true);

    private async Task PlaceAsync(GameSession s, MapPoint at, MovementTransitionType transition, bool toViewers)
    {
        var pos = new Vec3 { X = at.X, Y = at.Y, Z = at.Z };
        var notify = new MovementChangeNtf
        {
            Uid = s.Role!.Id, TransType = transition,
            MovementInfo = new MovementInfo { Pos = pos, Face = at.Face, ServerTime = clock.GetUtcNow().ToUnixTimeMilliseconds() },
        };
        await s.SendGameAsync(GameAoiSink.MovementChange, notify);
        s.ClearCarryIfSuperseded(pos, StandStill);
        s.WorldState.PreviousPosition = s.Position;
        s.Position = pos;
        s.Face = at.Face;
        s.WorldState.LastWalkUtc = clock.GetUtcNow().UtcDateTime;
        s.WorldState.Walking = false;
        await world.MoveAsync(s, new WalkReq { Pos = pos, Face = at.Face, BStop = true, SpeedRate = 1 }, forceTeleport: true,
            movement: toViewers ? notify : null);
        if (AfterTeleport != null) await AfterTeleport(s);
    }

    /// <summary>Set by TerritoryWarsService: whether a walk from a point to another crosses an air wall its dungeon has
    /// switched on (dungeon var 133); the nav grid does not hold them.</summary>
    public Func<GameSession, Vec3, Vec3, bool>? WalkBlocked { get; set; }

    /// <summary>Set by CasualBattleService: whether a walk crosses a standing preparation wall of the Mock Battle.</summary>
    internal Func<GameSession, Vec3, Vec3, bool>? CampWalkBlocked { get; set; }

    /// <summary>Set by TerritoryWarsService: whether a walk crosses something the nav grid does not hold that carries it
    /// over blocked cells (a siege ladder against the city wall); such a walk is not held to the grid.</summary>
    public Func<GameSession, Vec3, Vec3, bool>? WalkBridged { get; set; }

    /// <summary>
    /// The player sits on a scripted ride: the client reports the carrier's walk as its own, up the walls of a surface scene and at
    /// the carrier's speed, neither of which is the player's (LC_Movement_Controller_NavMesh._getAreaMask). The route is the server's.
    /// </summary>
    public Func<GameSession, bool>? WalkOnRide { get; set; }
}
