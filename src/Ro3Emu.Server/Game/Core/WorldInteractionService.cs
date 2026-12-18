using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// NPC-owned gameplay states. NPCInteractConfig selects GameplayStatusConfig; VehicleConfig selects the
/// VehicleSeatConfig rows. LC_GamePlayStatusMgr.lua:876-931 consumes 32702, and LC_VehicleServer.lua:143-167 sends 32708.
/// </summary>
public sealed partial class WorldInteractionService
{
    public const uint Change = 32702, Action = 32703, Change3C = 32704,
        SeatChange = 32708, VehicleSync = 31074;
    /// <summary>GameplayStatusConfig _iStatusType 10: enum_InteractState.CommonCannon, InteractInfo.EState.UpperCannon.</summary>
    private const int CannonStatusType = 10;

    /// <summary>The unit a role's gameplay state is on: a world NPC, or a scripted dungeon's scene actor (<see cref="Active.Scripted"/>).</summary>
    private readonly record struct Anchor(long Uid, long SceneEntry, int NpcId)
    {
        public static Anchor Of(WorldNpc npc) => new(npc.Uid, npc.SceneEntry, npc.NpcId);
    }

    /// <param name="WorldScene">The map the seat is on: its seat is freed there even after the player moved on.</param>
    private sealed record Active(Anchor Npc, int InteractionId, int StatusId, int StatusType, int SeatIndex, bool Scripted = false, long Token = 0,
        long WorldScene = 0);
    private long _seatToken;
    private static readonly SessionSlot<Active> ActiveSlot = new(clearOnRoleReset: false);
    private readonly SessionMap<Active> _active = new(ActiveSlot);
    /// <summary>Who sits where, by the loop of the seat's map (stage E1.3).</summary>
    private readonly ShardLocal<Dictionary<(long Scene, long Npc, int Seat), GameSession>> _seats;
    private readonly GameData _data;
    private readonly World _world;
    private readonly WorldData _worldData;

    public WorldInteractionService(GameData data, World world, WorldData worldData, SceneService scene, GameLoop loop)
    {
        _seats = new(loop, () => []);
        this._data = data;
        this._world = world;
        this._worldData = worldData;
        scene.ValidateInteraction = ValidateInteraction;
        scene.ApplyInteraction = ApplyInteractionAsync;
        // Before the room is abandoned: the last member's leave can close (and unplace) its map, and the seat is freed on
        // the map's loop.
        scene.Leaving.Subscribe(LeaveAsync, order: SceneService.LeaveOrderInteraction);
        // MiniMap_ServerCellWidget refuses line changes while interacting (client lines 350-377).
        scene.LineSwitchChecks.Subscribe(s => _active.ContainsKey(s) ? ErrorCodes.NpcParameter : 0);
        world.PlayerEntered.Add(PlayerEnteredAsync);
    }

    private static int Id(JsonElement row, string key) => (int)GameData.Int(row, key);
    private static int[] Numbers(JsonElement row, string key) => row.TryGetProperty(key, out var values)
        && values.ValueKind == JsonValueKind.Array
        ? [.. values.EnumerateArray().Select(v => (int)(GameData.Number(v) ?? 0))] : [];
    private static bool InWorld(GameSession s) => s.Role != null && !s.SceneLoading;
    private static bool Near(GameSession s, WorldNpc npc)
    {
        var dx = s.Position.X - npc.X; var dz = s.Position.Z - npc.Z;
        return dx * dx + dz * dz <= 36;
    }
    // A scripted ride's actor lives as long as the dungeon room: leaving the scene ends the state (SceneService.Leaving).
    private bool StillHere(GameSession s, Active a) => InWorld(s) && a.Npc.SceneEntry == s.SceneEntry && a.WorldScene == s.WorldScene
        && (a.Scripted || _worldData.Npc(a.Npc.Uid) is { } npc && npc.NpcId == a.Npc.NpcId);
    private bool SeatFree(GameSession s, long worldScene, long npcUid, int seat) =>
        !SeatsOf(worldScene).TryGetValue((worldScene, npcUid, seat), out var owner) || owner == s;

    private Dictionary<(long Scene, long Npc, int Seat), GameSession> SeatsOf(long worldScene) => _seats.ForMap(worldScene);

    private void Sit(GameSession s, Active state) => SeatsOf(state.WorldScene)[(state.WorldScene, state.Npc.Uid, state.SeatIndex)] = s;

    private void Stand(Active state) => SeatsOf(state.WorldScene).Remove((state.WorldScene, state.Npc.Uid, state.SeatIndex));

    /// <summary>Called before 32700 success is echoed. Unknown predicates are closed, not assumed true.</summary>
    public int ValidateInteraction(GameSession s, WorldNpc npc, NpcInteractionReq req)
    {
        if (!InWorld(s) || s.SceneEntry != npc.SceneEntry || !Near(s, npc)) return ErrorCodes.NpcTooFar;
        if (_data.Row("NPCInteractConfig", req.InteractionId) is not { } interaction) return 0; // dialogue-only NPC action
        int statusId = Id(interaction, "_iStatusID");
        if (statusId == 0)
            return _active.TryGetValue(s, out var current) && current.Npc.Uid == npc.Uid
                && req.InteractionId == 4900025 ? 0 : 0; // ordinary authored action remains with SceneService
        if (_active.ContainsKey(s)) return ErrorCodes.NpcParameter;
        if (_data.Row("GameplayStatusConfig", statusId) is not { } status) return ErrorCodes.NpcParameter;
        int type = Id(status, "_iStatusType");
        if (type is not (3 or 4)) return ErrorCodes.FeatureUnavailable; // cannon/collection require separate simulation
        if (!ConditionMet(s, npc, Id(interaction, "_iCondition"), -1)
            || !ConditionMet(s, npc, Id(interaction, "_iNPCCondition"), -1)
            || !ConditionMet(s, npc, Id(status, "_iCondition"), -1)) return ErrorCodes.NpcParameter;
        if (type == 4) return 0;
        if (_data.Row("NPCConfig", npc.NpcId) is not { } npcRow || Id(npcRow, "_iNPCSubType") != 103
            || _data.Row("VehicleConfig", Id(npcRow, "_iSubTypeValue")) is not { } vehicle) return ErrorCodes.NpcParameter;
        int seat = Id(interaction, "_iStatusLocation") - 1;
        int[] configuredSeats = Numbers(vehicle, "_kSeats");
        return seat >= 0 && seat < configuredSeats.Length && _data.Row("VehicleSeatConfig", configuredSeats[seat]) != null
            && SeatFree(s, s.WorldScene, npc.Uid, seat) ? 0 : ErrorCodes.NpcParameter;
    }

    // (inferred) Only the directly evidenced status/seat predicates are evaluated here. GVG permission,
    // camp ownership and scripted gates require their owners and therefore reject until available.
    private bool ConditionMet(GameSession s, WorldNpc npc, int conditionId, int seat)
    {
        if (conditionId == 0) return true;
        if (_data.Row("LC_ConditionList", conditionId) is not { } row) return false;
        if (row.TryGetProperty("m_kSubConditionList", out var list) && list.ValueKind == JsonValueKind.Array)
            return list.EnumerateArray().All(sub => SubCondition(s, npc, sub, seat));
        return SubCondition(s, npc, row, seat);
    }
    private bool SubCondition(GameSession s, WorldNpc npc, JsonElement row, int seat)
    {
        if (!row.TryGetProperty("m_kData", out var values) || values.ValueKind != JsonValueKind.Array
            || values.GetArrayLength() < 2) return false;
        int type = (int)(GameData.Number(values[0]) ?? 0), arg = (int)(GameData.Number(values[1]) ?? 0);
        bool yes = type switch
        {
            12001 => _active.TryGetValue(s, out var state) && state.StatusType == arg,
            12002 or 12003 => SeatFree(s, s.WorldScene, npc.Uid, seat >= 0 ? seat : arg),
            _ => false,
        };
        bool inverse = row.TryGetProperty("m_bInverse", out var inv) && inv.ValueKind == JsonValueKind.True;
        return inverse ? !yes && (type is 12001 or 12002 or 12003) : yes;
    }

    public async Task ApplyInteractionAsync(GameSession s, WorldNpc npc, NpcInteractionReq req)
    {
        if (_active.TryGetValue(s, out var old))
        {
            if (old.Npc.Uid == npc.Uid && req.InteractionId == 4900025 && !Held(s, old)) await ExitAsync(s, false);
            return;
        }
        if (ValidateInteraction(s, npc, req) != 0 || _data.Row("NPCInteractConfig", req.InteractionId) is not { } interaction) return;
        int statusId = Id(interaction, "_iStatusID");
        if (statusId == 0 || _data.Row("GameplayStatusConfig", statusId) is not { } status) return;
        int type = Id(status, "_iStatusType"), seat = type == 3 ? Id(interaction, "_iStatusLocation") - 1 : -1;
        var active = new Active(Anchor.Of(npc), req.InteractionId, statusId, type, seat, WorldScene: s.WorldScene);
        _active[s] = active;
        if (seat >= 0) Sit(s, active);
        await NotifyAsync(s, active, false);
        // A leave during the notice ended the state: no seat to show.
        if (seat >= 0 && _active.TryGetValue(s, out var now) && ReferenceEquals(now, active)) await Send3CAsync(s, active);
    }

    private static InteractInfo Info(Active state) => new()
    {
        EType = (InteractInfo.Types.EState)state.StatusType, StateId = state.StatusId,
        InteractConfigId = state.InteractionId, ActiveObjId = state.Npc.Uid,
        // LC_GamePlayStatusMgr.CommonCannon reads the cannon from it, for every player who shows the gunner.
        UpperCannonInfo = state.StatusType == CannonStatusType ? new UpperCannonState { CannonGuId = state.Npc.Uid } : null,
    };

    private async Task NotifyAsync(GameSession s, Active state, bool interrupt)
    {
        var message = new InteractChangeNtf { Uid = s.Role!.Id, DataInfo = Info(state), Interrupt = interrupt };
        await s.SendGameAsync(Change, message);
        foreach (var viewer in _world.Viewers(s)) await viewer.SendGameAsync(Change, message);
    }

    private async Task ExitAsync(GameSession s, bool interrupt)
    {
        if (!_active.Remove(s, out var state)) return;
        if (state.SeatIndex >= 0) Stand(state);
        if (s.Role == null || s.SceneLoading) return;
        var message = new InteractChangeNtf
        {
            Uid = s.Role.Id,
            DataInfo = new InteractInfo { EType = InteractInfo.Types.EState.Idle }, Interrupt = interrupt
        };
        await s.SendGameAsync(Change, message);
        foreach (var viewer in _world.Viewers(s)) await viewer.SendGameAsync(Change, message);
        if (state.Scripted && state.SeatIndex >= 0) await SceneActorCarryAsync(s, state, seated: false);
    }

    private Task LeaveAsync(GameSession s) => ExitAsync(s, true);
    /// <summary>Disconnect and account-mode cleanup when SceneService.Leaving is not invoked.</summary>
    public Task DisconnectAsync(GameSession s)
    {
        if (_active.Remove(s, out var state) && state.SeatIndex >= 0) Stand(state);
        return Task.CompletedTask;
    }
    private async Task PlayerEnteredAsync(GameSession viewer, GameSession subject)
    {
        if (_active.TryGetValue(subject, out var state) && StillHere(subject, state))
            await viewer.SendGameAsync(Change, new InteractChangeNtf
            {
                Uid = subject.Role!.Id, DataInfo = Info(state),
            });
    }

    /// <summary>32703: only a configured QuitStatus action is accepted; skill grants stay with combat.</summary>
    public async Task UseActionAsync(GameSession s, UseInteractActionReq req)
    {
        int code = ErrorCodes.NpcParameter;
        if (_active.TryGetValue(s, out var state) && StillHere(s, state) && !Held(s, state)
            && _data.Row("GameplayStatusButtonConfig", req.ButtonId) is { } button
            && Id(button, "_iButtonFuncType") == 0
            && button.TryGetProperty("_kAction", out var actions)
            && actions.ToString().Contains("5004", StringComparison.Ordinal)
            && _data.Row("ActionConfig", 5004) is { } action && action.GetProperty("_iFunctionName").GetString() == "QuitStatus"
            && (state.StatusType == 4 && req.ButtonId == 42
                || state.StatusType == CannonStatusType
                || state.StatusType == 3 && VehicleSeats(state) is { Length: > 0 } configured
                    && state.SeatIndex >= 0 && state.SeatIndex < configured.Length
                    && _data.Row("VehicleSeatConfig", configured[state.SeatIndex]) is { } seatRow
                    && Numbers(seatRow, "_kGameplayBtnId").Contains((int)req.ButtonId)))
        {
            await ExitAsync(s, false); code = 0;
        }
        await s.SendGameAsync(Action, new UseInteractActionRes { Result = code });
    }

    private int[] VehicleSeats(Active state)
    {
        if (_data.Row("NPCConfig", state.Npc.NpcId) is not { } npcRow
            || _data.Row("VehicleConfig", Id(npcRow, "_iSubTypeValue")) is not { } vehicle) return [];
        return Numbers(vehicle, "_kSeats");
    }
    private async Task Send3CAsync(GameSession s, Active state)
    {
        int[] configured = VehicleSeats(state);
        if (state.SeatIndex < 0 || state.SeatIndex >= configured.Length) return;
        if (_data.Row("VehicleSeatConfig", configured[state.SeatIndex]) is { } seat)
            await s.SendGameAsync(Change3C, new Change3CNtf { CfgId = Id(seat, "_iChange3C") });
    }

    /// <summary>32708: seatIdx is the zero-based VehicleConfig._kSeats index.</summary>
    public async Task ChangeSeatAsync(GameSession s, ChangeVehicleSeatReq req)
    {
        int code = ErrorCodes.NpcParameter;
        Active? moved = null;
        if (_active.TryGetValue(s, out var state) && state.StatusType == 3 && StillHere(s, state))
        {
            int[] configured = VehicleSeats(state);
            if (req.SeatIdx >= 0 && req.SeatIdx < configured.Length && req.SeatIdx != state.SeatIndex
                && _data.Row("VehicleSeatConfig", configured[req.SeatIdx]) != null
                && SeatFree(s, state.WorldScene, state.Npc.Uid, req.SeatIdx))
            {
                Stand(state);
                moved = state with { SeatIndex = req.SeatIdx };
                _active[s] = moved;
                Sit(s, moved);
                code = 0;
            }
        }
        await s.SendGameAsync(SeatChange, new ChangeVehicleSeatRes { SeatIdx = req.SeatIdx, Result = code });
        if (moved != null && _active.TryGetValue(s, out var now) && ReferenceEquals(now, moved)) await Send3CAsync(s, moved);
    }

    /// <summary>31074: vehicle facing is only accepted from the occupied driver seat.</summary>
    public async Task SyncVehicleAsync(GameSession s, SyncVehicleReq req)
    {
        if (!float.IsFinite(req.Face) || req.Face < 0 || req.Face > 360
            || !_active.TryGetValue(s, out var state) || state.StatusType != 3 || state.SeatIndex != 0
            || !StillHere(s, state)) return;
        await _world.TurnAsync(s, req.Face);
    }

    /// <summary>Whether the interaction puts its user in a vehicle seat: NPCInteractConfig._iStatusID names a GameplayStatusConfig of type 3.</summary>
    public bool IsRide(long interactionId) => NPCInteractConfig.Get(_data, interactionId) is { StatusId: > 0 } interaction
        && GameplayStatusConfig.Get(_data, interaction.StatusId) is { StatusType: 3 };

    /// <summary>
    /// Seats a player on a scripted dungeon's scene actor (a Deniro that carries riders), by the interaction's own
    /// status and seat (_iStatusLocation) and the actor's VehicleConfig. The caller has decided the interaction is open
    /// (the dungeon: the current step waits on it), so the predicates of <see cref="ValidateInteraction"/> are not asked
    /// again. Returns the seat's token, 0 when the player is in a state already, the NPC is no vehicle or the seat is taken.
    /// </summary>
    public async Task<long> SeatOnSceneActorAsync(GameSession s, long actorUid, int npcId, int interactionId)
    {
        if (!InWorld(s) || _active.ContainsKey(s) || !IsRide(interactionId)
            || NPCInteractConfig.Get(_data, interactionId) is not { } interaction) return 0;
        int statusId = (int)interaction.StatusId, seat = (int)interaction.StatusLocation - 1;
        var state = new Active(new Anchor(actorUid, s.SceneEntry, npcId), interactionId, statusId, 3, seat, Scripted: true, Token: ++_seatToken,
            WorldScene: s.WorldScene);
        int[] seats = VehicleSeats(state);
        if (seat < 0 || seat >= seats.Length || _data.Row("VehicleSeatConfig", seats[seat]) == null || !SeatFree(s, s.WorldScene, actorUid, seat)) return 0;
        _active[s] = state;
        Sit(s, state);
        // The carry first, so LC_GamePlayStatusMgr.EnterVehicle finds the passenger component (as VehicleSeats.BoardAsync).
        await SceneActorCarryAsync(s, state, seated: true);
        await NotifyAsync(s, state, false);
        await Send3CAsync(s, state);
        return state.Token;
    }

    /// <summary>
    /// Seats a player on a scripted dungeon's cannon by the interaction's GameplayStatusConfig of type 10 (enum_InteractState
    /// CommonCannon). The caller has decided the interaction is open. Returns the state's token, as
    /// <see cref="SeatOnSceneActorAsync"/> does; 0 when the player is in a state already or the interaction is no cannon's.
    /// </summary>
    public async Task<long> SeatOnCannonAsync(GameSession s, long cannonUid, int npcId, int interactionId)
    {
        if (!InWorld(s) || _active.ContainsKey(s) || NPCInteractConfig.Get(_data, interactionId) is not { StatusId: > 0 } interaction
            || GameplayStatusConfig.Get(_data, interaction.StatusId) is not { StatusType: CannonStatusType }) return 0;
        var state = new Active(new Anchor(cannonUid, s.SceneEntry, npcId), interactionId, (int)interaction.StatusId, CannonStatusType, -1,
            Scripted: true, Token: ++_seatToken, WorldScene: s.WorldScene);
        _active[s] = state;
        await NotifyAsync(s, state, false);
        return state.Token;
    }

    /// <summary>The NPC of the scripted cannon the player sits on, 0 for none.</summary>
    internal int CannonNpc(GameSession s) => _active.TryGetValue(s, out var state) && state.StatusType == CannonStatusType ? state.Npc.NpcId : 0;

    /// <summary>Whether the player sits on a scripted dungeon's cannon.</summary>
    internal bool IsOnCannon(GameSession s) => _active.TryGetValue(s, out var state) && state.StatusType == CannonStatusType;

    private async Task SceneActorCarryAsync(GameSession s, Active state, bool seated)
    {
        long type = VehicleSeatConfig.Get(_data, VehicleSeats(state)[state.SeatIndex])?.Type ?? 0;
        var total = new AoIInfoTotal { AoITickMs = 50, TickNowMs = (ulong)_world.NowMs };
        var rider = new AoICarry { Id = (ulong)s.Role!.Id, CarrySlot = state.SeatIndex, CarryOffset = new Vec3(), CarryType = (int)type };
        total.AoiData.Add(new AoIInfoSingle
        {
            EntityUuid = (ulong)s.Role.Id,
            CarryInfo = new AoICarryInfo
            {
                BeCarried = new AoICarry { Id = seated ? (ulong)state.Npc.Uid : 0, CarrySlot = state.SeatIndex, CarryOffset = new Vec3(), CarryType = (int)type },
            },
        });
        total.AoiData.Add(new AoIInfoSingle
        {
            EntityUuid = (ulong)state.Npc.Uid,
            CarryInfo = seated ? new AoICarryInfo { AddCarries = { rider } } : new AoICarryInfo { RemoveCarries = { rider } },
        });
        await s.SendGameAsync(WorldCoreService.AoiInfo, total);
        foreach (var viewer in _world.Viewers(s)) await viewer.SendGameAsync(WorldCoreService.AoiInfo, total);
    }

    /// <summary>
    /// Puts a player down from the scripted ride <paramref name="token"/> (from <see cref="SeatOnSceneActorAsync"/>); a
    /// world vehicle's rider, a later ride of the same player or nobody is left alone.
    /// </summary>
    public Task PutDownFromSceneActorAsync(GameSession s, long token) =>
        _active.TryGetValue(s, out var state) && state.Scripted && state.Token == token ? ExitAsync(s, false) : Task.CompletedTask;

    /// <summary>Whether the player is seated on a scripted dungeon's scene actor.</summary>
    internal bool IsSeatedOnSceneActor(GameSession s) => _active.TryGetValue(s, out var state) && state.Scripted;

    /// <summary>
    /// Whether a scripted ride keeps its rider seated (DungeonService.RideHolds): the exit button is refused. (inferred) The
    /// original's script is not shipped, so holding the rider until the ride's end region is a guess (play-tested).
    /// </summary>
    internal Func<GameSession, bool>? ExitHeld { get; set; }

    private bool Held(GameSession s, Active state) => state.Scripted && ExitHeld?.Invoke(s) == true;
}
