using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Activity119: 5069, 84061–84067 and LC_DAL_Piling's start/reset/acknowledgement events on30106.
/// DungeonConfig2100009/10/11, authored spawn points16/25, NPC3500000/1, CTrainFinishTime3500000 and
/// TrainingChallengeTimeLimit60 provide the encounter. DPS = authoritative total / full challenge duration
/// (inferred), never client damage reports. A normal dummy uses the requested race/element/size; challenge
/// stats stay fixed, so changing practice settings cannot qualify rewards.
/// </summary>
public sealed partial class TrainingService : IShardTicker
{
    public const uint Sync = 5069, ChallengeMode = 84061, AimAward = 84062, ExitChallengeMode = 84063, UpdateWoodNpc = 84064,
        Reconnect = 84065, ChallengeReconnect = 84066, ChallengeReset = 84067;
    /// <summary>DungeonVariableConfig 3500000 CTrainFinishTime: the challenge's end (Unix ms). LC_System_Piling starts the
    /// client's DPS count at that time / 1000 - 60 (_onChallengeFinishTimeChanged, Update), so the count opens at
    /// <see cref="Attempt.Begin"/> and lasts TrainingChallengeTimeLimit.</summary>
    private const int TrainFinishTimeVar = 3500000;
    /// <summary>The "3, 2, 1" before the count, in UI_Sys_GVE_BattleBeginsPanel (dungeon vars 301/302). No client table
    /// holds its length for the training ground: three seconds is (inferred).</summary>
    private const int CountdownMs = 3000;
    /// <summary>UIWords 50074 "Battle Begins", UIWordsDefine.StartWarStr (Lua_UIWordDefine.lua:3436-3437), the word
    /// LC_DunGeon_Chicken's own start countdown shows (LC_DunGeon_Chicken.lua:2035). Using it here is (inferred).</summary>
    private const long StartWarWord = 50074;
    private readonly GameData _data;
    private readonly RoleStore _roles;
    private readonly CharacterService _character;
    private readonly FunctionService _functions;
    private readonly ActivityClock _clock;
    private readonly InstanceService _instances;
    private readonly MonsterService _monsters;
    private readonly AwardService _awards;
    private readonly GameLoop _loop;
    private readonly Dictionary<long, MapPoint> _points = [];
    private static readonly SessionSlot<Attempt> AttemptSlot = new();
    private readonly SessionMap<Attempt> _attempts = new(AttemptSlot);
    private sealed class Attempt
    {
        public required InstanceService.Room Room;
        public MonsterUnit? Dummy;
        public int Race = 2, Element = 1, Size = 2;
        public bool Challenge;
        public bool Running;
        public long Begin;
        public long End;
        public long Damage;
        public bool Settling;
    }
    /// <summary>After a challenge's result is committed (quest target 210006, TaskService.OnDummyChallengeSettled).</summary>
    public SyncHook<GameSession> ChallengeSettled { get; } = new("TrainingService.ChallengeSettled");
    private long Now => _clock.UtcNow.ToUnixTimeMilliseconds();
    private int Duration => checked((int)(Data.Config.PublicParams.Of(_data).TrainingChallengeTimeLimit ?? 60));

    public TrainingService(GameData data, RoleStore roles, CharacterService character, FunctionService functions,
        ActivityClock clock, InstanceService instances, SceneService scene, MonsterService monsters,
        CombatService combat, AwardService awards, GameLoop loop, IOptions<ServerOptions> options)
    {
        this._data = data; this._roles = roles; this._character = character; this._functions = functions;
        this._clock = clock; this._instances = instances; this._monsters = monsters; this._awards = awards; this._loop = loop;
        foreach (long map in new long[] { 2100009, 2100010, 2100011 })
            if (data.Row("DungeonConfig", map) is { } config && config.TryGetProperty("_kResSceneEditorName", out var editor))
            {
                if (DataFiles.Find(Path.Combine(options.Value.GameDataDir ?? options.Value.DataDir, "sceneeditor"), editor.GetString() + ".json") is not { } path)
                    continue;
                using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
                if (!doc.RootElement.TryGetProperty("m_kMonsterSpawnPoints", out var spawns)) continue;
                foreach (var point in spawns.EnumerateObject())
                {
                    var position = point.Value.GetProperty("position");
                    _points[map] = new(position.GetProperty("x").GetSingle(), position.GetProperty("y").GetSingle(),
                        position.GetProperty("z").GetSingle(), point.Value.GetProperty("direction").GetSingle());
                    break;
                }
            }
        scene.Loaded.Subscribe(LoadedAsync);
        scene.Leaving.Subscribe(s => { _attempts.Remove(s); return Task.CompletedTask; });
        combat.EventDamageRecorded.Subscribe((s, m, amount) =>
        {
            // The dummy's map first: a caster who changed scenes mid-cast is another loop's, and so is the attempt.
            if (s.WorldScene != m.WorldScene || s.SceneLoading || !_attempts.TryGetValue(s, out var a) || a.Dummy != m
                || s.InstanceId != a.Room.Id)
                return Task.CompletedTask;
            // Hits during the countdown do not count; the client's own DPS count opens at Begin too (LC_System_Piling).
            if (a.Running && Now >= a.Begin && Now < a.End && amount > 0) a.Damage = checked(a.Damage + amount);
            // NPCConfig's auto-recovery buffs describe an enduring target. Keep it alive after measured hits (inferred).
            m.Hp = m.Template.MaxHp; m.Target = null;
            return Task.CompletedTask;
        });
    }

    public async Task LoginAsync(GameSession s)
    {
        s.Activities.Training = _roles.LoadTraining(s.Role!.Id) is { } saved ? DBTrainingGroundInfo.Parser.ParseFrom(saved) : new();
        await CharacterService.SyncAsync(s, Sync, s.Activities.Training.Clone());
    }

    public Task LeaveRoleAsync(GameSession s)
    {
        _attempts.Remove(s);
        return Task.CompletedTask;
    }

    private int Gate(GameSession s)
    {
        if (!s.Activities.ActivitiesReady || s.Role == null || s.Activities.Training == null || _data.Row("NewActivityConfig", 119) is not { } row) return ErrorCodes.ActivityClosed;
        if (!_functions.ConditionMet(s, GameData.Int(row, "_kOpenCondition"))) return ErrorCodes.FunctionLocked;
        return _clock.ResolveActivity(row, Now / 1000, s.Role.CreateTime, 101).Contains(Now / 1000) ? 0 : ErrorCodes.ActivityPeriod;
    }

    /// <summary>Only training's branches of the shared dungeon routes use economic/runtime admission.</summary>
    internal bool IsOwnerRequest(GameSession session, uint message, ReadOnlyMemory<byte> body)
    {
        if (session.Role == null) return false;
        if (message == DungeonService.Enter)
            return EnterDungeonReq.Parser.ParseFrom(body.Span).SceneEntry is 2100009 or 2100010 or 2100011;
        if (message == DungeonService.ClientEvent)
            return ClientDungeonEvent.Parser.ParseFrom(body.Span).StrCmd is
                "OnPileChallengeStart" or "OnPileChallengeReset" or "OnPileChallengeEnterOrExit";
        return false;
    }

    public async Task<bool> TryEnterAsync(GameSession s, EnterDungeonReq req)
    {
        if (req.SceneEntry is not (2100009 or 2100010 or 2100011)) return false;
        using var scope = s.Role != null && _loop.Owners is { } owners
            ? await owners.EnterAsync("training/enter", ReservationKey.Role(s.Role.Id)) : null;
        int result = Gate(s);
        if (result == 0 && (s.SceneLoading || s.Dead)) result = ErrorCodes.SwitchingScenes;
        if (result == 0 && s.InstanceId != 0 && !_attempts.ContainsKey(s)) result = ErrorCodes.DungeonBusy;
        if (result == 0 && !_points.ContainsKey(req.SceneEntry)) result = ErrorCodes.SceneMissing;
        await s.SendGameAsync(DungeonService.Enter, new EnterDungeonRsp { Result = result });
        if (result == 0) await EnterAsync(s, req.SceneEntry);
        return true;
    }

    private async Task EnterAsync(GameSession s, long map)
    {
        var room = _instances.Create(map, [s]);
        var old = _attempts.GetValueOrDefault(s);
        // The attempt is the session's: written as it arrives, on the room's loop (stage E1.5). Not before the entry:
        // leaving the old scene clears it.
        await _instances.EnterAsync(room, s, 3, arrived: entered => _attempts[entered] = new Attempt
        {
            Room = room, Challenge = map == 2100011,
            Race = old?.Race ?? 2, Element = old?.Element ?? 1, Size = old?.Size ?? 2
        });
    }

    private async Task LoadedAsync(GameSession s)
    {
        if (!_attempts.TryGetValue(s, out var a) || s.InstanceId != a.Room.Id) return;
        await SpawnAsync(s, a);
        await SnapshotAsync(s, a);
    }

    private async Task SpawnAsync(GameSession s, Attempt a)
    {
        await _instances.ClearMonstersAsync(a.Room);
        int npc = a.Challenge ? 3500001 : 3500000;
        var template = _monsters.Template(npc);
        if (template == null) return;
        // These NPCs have speed 0 and training AI3500000/1; they remain stationary and never retaliate (inferred).
        template = template with { SpeedCm = 0, AttackRange = 0, Aggressive = false, RoamDistance = 0 };
        if (!a.Challenge) template = template with { Race = a.Race, Element = a.Element, Size = a.Size };
        a.Dummy = await _instances.SpawnAsync(a.Room, npc, _points[a.Room.SceneEntry], customTemplate: template);
    }

    private Task SnapshotAsync(GameSession s, Attempt a)
    {
        var snapshot = new DungeonBaseInfoNotify
        {
            DungeonEntry = a.Room.SceneEntry, DungeonId = a.Room.Id,
            Level = 1, Stage = a.Running ? 105 : 104, ChangeType = (DungeonBaseInfoNotify.Types.eChangeType)2
        };
        snapshot.Vars.Add(new DungeonVar { VarId = TrainFinishTimeVar, Vi64 = { a.Running ? a.End : 0 } });
        // LC_DunGeon_Actions.UpdateCountdownEffectParam opens the panel at once when its timestamp is less than
        // duration + 1 s away (LC_DunGeon_Actions.lua:2095-2224); UI_Sys_GVE_BattleBeginsPanel then counts down to it.
        if (a.Running && a.Begin > Now)
        {
            snapshot.Vars.Add(new DungeonVar { VarId = DungeonService.CountdownEffectParamsVar, Vi64 = { CountdownMs, StartWarWord } });
            snapshot.Vars.Add(new DungeonVar { VarId = DungeonService.CountdownEffectTimestampVar, Vi64 = { a.Begin } });
        }
        return s.SendGameAsync(DungeonService.BaseInfo, snapshot);
    }

    public async Task<bool> TryEventAsync(GameSession s, ClientDungeonEvent req)
    {
        if (req.StrCmd is not ("OnPileChallengeStart" or "OnPileChallengeReset" or "OnPileChallengeEnterOrExit")) return false;
        using var held = await CharacterService.Lock(s);
        if (Gate(s) == 0 && _attempts.TryGetValue(s, out var a) && a.Challenge && !s.SceneLoading && !s.Dead)
        {
            if (req.StrCmd == "OnPileChallengeStart" && !a.Running)
            {
                a.Damage = 0; a.Begin = Now + CountdownMs; a.End = a.Begin + Duration * 1000L; a.Running = true;
                await SnapshotAsync(s, a);
            }
            else if (req.StrCmd == "OnPileChallengeReset") await ResetAttemptAsync(s, a);
            // LC_DunGeon_Pile sends EnterOrExit on timer/result changes. It is an acknowledgement,
            // not a map transfer or a second start; accepting it must never restart the timer (inferred).
        }
        await s.SendGameAsync(DungeonService.ClientEvent, new NullArg());
        return true;
    }

    public async Task ModeAsync(GameSession s, bool challenge)
    {
        using var scope = s.Role != null && _loop.Owners is { } owners
            ? await owners.EnterAsync("training/mode", ReservationKey.Role(s.Role.Id)) : null;
        int result = Gate(s);
        if (result == 0 && (!_attempts.ContainsKey(s) || s.SceneLoading || s.Dead)) result = ErrorCodes.SceneMissing;
        if (challenge) await s.SendGameAsync(ChallengeMode, new TrainingChallengeModeResp { Result = result });
        else await s.SendGameAsync(ExitChallengeMode, new TrainingExitChallengeModeResp { Result = result });
        if (result == 0) await EnterAsync(s, challenge ? 2100011 : 2100009);
    }

    public async Task UpdateAsync(GameSession s, TrainingUpdateWoodNpcAttrReq req)
    {
        using var scope = s.Role != null && _loop.Owners is { } owners
            ? await owners.EnterAsync("training/update", ReservationKey.Role(s.Role.Id)) : null;
        int result = Gate(s);
        if (result == 0 && (!_attempts.TryGetValue(s, out var a) || a.Challenge || s.SceneLoading)) result = ErrorCodes.SceneMissing;
        if (result == 0 && (req.Race is < 1 or > 12 || req.Element is < 1 or > 10 || req.BodyType is < 1 or > 3)) result = ErrorCodes.Parameter;
        if (result == 0)
        {
            var attempt = _attempts[s]; attempt.Race = req.Race; attempt.Element = req.Element; attempt.Size = req.BodyType;
            await SpawnAsync(s, attempt);
        }
        await s.SendGameAsync(UpdateWoodNpc, new TrainingUpdateWoodNpcAttrResp { Result = result });
    }

    public async Task ReconnectAsync(GameSession s, bool challenge)
    {
        var a = _attempts.GetValueOrDefault(s);
        if (challenge) await s.SendGameAsync(ChallengeReconnect, new TrainingChallengeReconnectRes
        { EndTime = a is { Running: true } ? a.End : 0, TotalDamage = a?.Damage ?? 0 });
        else await s.SendGameAsync(Reconnect, new TrainingReconnectRes
        { Race = a?.Race ?? 2, Ele = a?.Element ?? 1, Body = a?.Size ?? 2, IsChallenge = a is { Challenge: true } ? 1 : 0 });
    }

    public async Task ResetAsync(GameSession s)
    {
        using var held = await CharacterService.Lock(s);
        int result = Gate(s);
        if (result == 0 && (!_attempts.TryGetValue(s, out var a) || !a.Challenge || s.SceneLoading)) result = ErrorCodes.SceneMissing;
        if (result == 0)
            await ResetAttemptAsync(s, _attempts[s]);
        await s.SendGameAsync(ChallengeReset, new TrainingChallengeResetRes { Result = result });
    }

    private async Task ResetAttemptAsync(GameSession s, Attempt a)
    {
        a.Running = false; a.Damage = 0; a.Begin = 0; a.End = 0; a.Settling = false;
        await SpawnAsync(s, a); await SnapshotAsync(s, a);
    }

    public async Task ClaimAsync(GameSession s, TrainingAimAwardReq req)
    {
        // The claims row is the role's own: counted on its loop (stage E1.5), not as a world entity.
        using var held = await CharacterService.Lock(s,
            [ReservationKey.Entity("training-claims", s.Role!.Id.ToString()) with { OwnerRole = s.Role.Id }]);
        int result = Gate(s);
        if (result == 0 && (req.AimAwardIds.Count == 0 || req.AimAwardIds.Distinct().Count() != req.AimAwardIds.Count)) result = ErrorCodes.Parameter;
        long rootJob = RootJob(_data, s.Progress?.Career ?? 0);
        var grants = new List<AwardGrant>(); var next = s.Activities.Training?.Clone() ?? new DBTrainingGroundInfo();
        if (result == 0)
            foreach (long id in req.AimAwardIds)
            {
                if (_data.Row("TrainingAimAwardConfig", id) is not { } row) { result = ErrorCodes.ActivityReward; break; }
                if (next.ClaimedAwardIds.Contains(id)) { result = ErrorCodes.RewardClaimed; break; }
                if (GameData.Int(row, "_iRootJob") != rootJob || next.MaxDps < GameData.Int(row, "_iDps"))
                { result = ErrorCodes.TaskRequirements; break; }
                long award = GameData.Int(row, "_iAward");
                grants.AddRange((_data.Row("MultiverseGroupConfig", award) != null ? _awards.Resolve(s, award, 101) : _awards.ResolveDirect(s, award)).Grants);
                next.ClaimedAwardIds.Add(id);
            }
        if (result == 0)
        {
            byte[] claimed = next.ToByteArray();
            string source = $"training/claim/{s.Role!.Id}/{string.Join('-', req.AimAwardIds.Order())}";
            var economy = EventEconomy.ForRole(_data, s, "training-claim", source,
                [], grants,
                new
                {
                    Claimed = req.AimAwardIds.Order().ToArray(), MaxDps = next.MaxDps,
                    Grants = grants.Select(g => new { g.Entry, g.Count, g.BindType, g.ExpireTimeStamp }).ToArray()
                });
            if (!await _character.ApplyAwardAsync(s, new AwardPlan(0, 0, grants), persist: tx =>
                {
                    tx.RoleBlob(s.Role.Id, "training", claimed);
                    tx.WithEventEconomy(economy);
                }, stateLockHeld: true, committed: () => s.Activities.Training = next))
                result = ErrorCodes.BagFull;
            else await CharacterService.SyncAsync(s, Sync, next.Clone());
        }
        await s.SendGameAsync(AimAward, new TrainingAimAwardResp { Result = result });
    }

    internal static long RootJob(GameData data, long job)
    {
        // Lua_CFG_JobConfig.GetRootJob stops at the direct child of novice1000, at most ten ancestors.
        for (int depth = 0; depth < 10; depth++)
        {
            if (job == 1000) return job;
            if (data.Row("JobConfig", job) is not { } row) return 0;
            long parent = GameData.Int(row, "_iParentId");
            if (parent == 1000) return job;
            job = parent;
        }
        return 0;
    }

    private async Task FinishAsync(GameSession s, Attempt a)
    {
        try
        {
            if (!a.Running || Now < a.End || !_attempts.TryGetValue(s, out var active) || active != a || s.InstanceId != a.Room.Id) return;
            long dps = a.Damage / Math.Max(1, Duration);
            using var held = await CharacterService.Lock(s);
            if (!a.Running || Now < a.End || !_attempts.TryGetValue(s, out var current)
                || current != a || s.InstanceId != a.Room.Id) return;
            var next = s.Activities.Training!.Clone(); next.MaxDps = Math.Max(next.MaxDps, dps);
            var builder = _roles.NewTransaction();
            builder.RoleBlob(s.Role!.Id, "training", next.ToByteArray());
            await _roles.CommitAsync(builder, "training/result", _ =>
            { s.Activities.Training = next; a.Running = false; });
            await s.SendGameAsync(DungeonService.Result, new DungeonResNotify
            {
                DungeonEntry = a.Room.SceneEntry,
                Res = (DungeonRes)1, Data = new() { TrainingGroundData = new() { MaxDps = dps, SumDamage = a.Damage } }
            });
            await CharacterService.SyncAsync(s, Sync, next.Clone()); await SnapshotAsync(s, a);
            if (a.Challenge)
                foreach (var handler in ChallengeSettled.Handlers) handler(s);
        }
        finally { a.Settling = false; }
    }

    public TimeSpan Interval => TimeSpan.Zero;
    public void Tick(GameTime time) => _loop.TickShards(this, time);

    /// <summary>Each loop settles its own sessions' timed-out challenges.</summary>
    public void Tick(GameTime time, ShardView shard)
    {
        foreach (var s in shard.Sessions)
            if (_attempts.TryGetValue(s, out var a) && a.Running && !a.Settling && Now >= a.End)
            {
                a.Settling = true; _loop.PostOwned(s, () => FinishAsync(s, a), "training finish",
                discarded: () => a.Settling = false);
            }
    }
}
