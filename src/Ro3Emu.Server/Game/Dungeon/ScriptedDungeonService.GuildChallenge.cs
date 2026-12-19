using Ro3Emu.Server.Maps;
using Romsg;
using Ro3Emu.Server.Data.Config;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;
using State = Ro3Emu.Server.Game.DungeonService.State;
using Record = Ro3Emu.Server.Game.DungeonService.Record;
using JourneyVictory = Ro3Emu.Server.Game.DungeonService.JourneyVictory;

namespace Ro3Emu.Server.Game;

public sealed partial class ScriptedDungeonService
{
    /// <summary>Whale's 30400 enters a guild-owned preparation room, using the ordinary scene/AOI pipeline.</summary>
    internal async Task<Attempt?> EnterGuildChallengeAsync(GameSession s, DungeonCatalog.Plan plan,
        IDungeonMode mode, Attempt? existing)
    {
        var a = existing;
        if (a == null)
        {
            var room = _instances.Create(plan.SceneEntry, [s]);
            a = new Attempt
            {
                Room = room, Plan = plan, Leader = s.Role!.Id, TeamId = 0,
                PlayBook = _seasons.PlayBook, SeasonId = _seasons.SeasonId, Mode = mode
            };
        }
        else if (!_instances.AddParticipant(a.Room, s, continuation: s.DungeonAttempt is { Settled: true })) return null;
        a.Stats[s.Role!.Id] = new RoleStatisticsInfo
        {
            BaseInfo = new StatisticsRoleBaseInfo
            {
                Id = s.Role.Id, Name = s.Role.Name, Job = s.Progress!.Career, Area = 1,
                RewardData = new StatisticsAwardCheckData { PlayerLevel = s.Progress.Level, Job = s.Progress.Career }
            }
        };
        a.StartingItems[s] = Inventory(s);
        await SendQuietAsync(s, CreateResult, new CreateDungeonResultNotify());
        if (!await _instances.EnterAsync(a.Room, s, 3)) return null;
        s.DungeonAttempt = a;
        a.Entering = false;
        await SendQuietAsync(s, EnterSceneResult, new ToSceneEnterDungeonResult
        { SceneId = plan.SceneEntry, DungeonId = a.Room.Id });
        var entering = a;
        _loop.ScheduleLegacy(TimeSpan.FromSeconds(60), async () =>
        {
            if (ReferenceEquals(s.DungeonAttempt, entering) && !entering.Loaded.Contains(s))
                await _instances.LeaveAsync(s);
        });
        return a;
    }

    internal Task StartGuildChallengeAsync(Attempt a) => StartAsync(a);
    internal Task TeleportInRoomAsync(GameSession s, MapPoint at) => _scenes.TeleportInMapAsync(s, at);

    /// <summary>NpcLevelPointRespawnConfig level -1 of a Whale stage: the script-placed units, not a wave.</summary>
    private const long ScriptPlacedLevel = -1;

    /// <summary>
    /// A won Whale stage shows its NpcLevelPointRespawnConfig level -1 function NPCs (NPCType 2): the Kafra 4115001,
    /// whose interaction 411500101 runs ActionConfig 50 EnterNextWhaleDungeun (LC_WhaleHelper: the client enters the
    /// next scene of GuildChallengeConfig _kDungeonId, nothing on the last). (inferred) When: the KunBenBoss_GVE script
    /// that placed it is not in the client; after the win is when the client's action has a stage to go to.
    /// </summary>
    internal async Task ShowGuildChallengeNpcsAsync(Attempt a)
    {
        foreach (var row in NpcLevelPointRespawnConfig.All(_data)
            .Where(r => r.Mapid == a.Plan.SceneEntry && r.Level == ScriptPlacedLevel).OrderBy(r => r.Respawnpointid))
        {
            var spec = new ReconstructedDungeons.SceneActor((int)row.Npcid, row.Respawnpointid, []);
            if (a.Room.Closed) return;
            if (NPCConfig.Get(_data, spec.NpcId) is not { NPCType: 2 }
                || a.SceneActors.Any(u => u.NpcId == spec.NpcId && u.Point == spec.Point)) continue;
            if (NewSceneActor(a, spec) is { } unit && await _instances.AddPropAsync(a.Room, unit)) a.SceneActors.Add(unit);
        }
    }
    internal Task StopGuildChallengeAsync(Attempt a)
    {
        // A run between two scenes stops where it arrives (ScriptedDungeonService.WhaleEscapes.ArrivedAsync).
        if (Whale(a) is { Moving: true } whale)
        {
            whale.StopPending = true;
            return Task.CompletedTask;
        }
        return SettleAsync(a, false);
    }

    /// <summary>
    /// A won stage played over several scenes ends in its group's flats (DungeonCatalog.WhaleLobby): the members who
    /// earned it go there, and LC_DunGeon_Whale shows the result it kept at that scene's EnterSceneDone. The flats' room
    /// is settled (no fight; the Kafra's 30400 continues from it) and its Kafra stands at its editor point. Null when
    /// nobody arrived.
    /// </summary>
    internal async Task<Attempt?> MoveGuildChallengeToLobbyAsync(Attempt from, long lobby, IReadOnlyList<GameSession> members)
    {
        if (_catalog.WhaleScene(lobby, from.Plan.MaxPlayers) is not { } plan) return null;
        var at = SuccessAreas.TryGetValue(from.Plan.SceneEntry, out var area) && area.Scene == lobby ? _catalog.ScenePoint(lobby, area.Point) : null;
        return await MoveRunAsync(from, plan, members, settled: true, async to =>
        {
            foreach (var (npc, point) in _catalog.StaticFunctionNpcs(lobby))
                if (!to.Room.Closed && NewSceneActor(to, new ReconstructedDungeons.SceneActor(npc, point, [])) is { } unit
                    && await _instances.AddPropAsync(to.Room, unit)) to.SceneActors.Add(unit);
        }, at);
    }

    /// <summary>Where a won stage's members arrive in its flats: the stage's Config/Dungeon/DungeonLua_&lt;scene&gt;.lua
    /// successAreaid {scene, point} (not exported, values here): 3011108 → 3011109 point 19, 3011121 → 3011122 point 16,
    /// 3011110 → 3011114 point 26 "三阶段出生点" (the stage-3 born point).</summary>
    private static readonly Dictionary<long, (long Scene, long Point)> SuccessAreas = new()
    {
        [3011108] = (3011109, 19), [3011121] = (3011122, 16), [3011110] = (3011114, 26),
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Moving the run to {Scene} failed for {Role}, instance {Instance}")]
    private static partial void LogRunMoveFailed(ILogger logger, Exception e, long scene, long? role, long instance);

    /// <summary>
    /// The run goes on in a new room of another scene of its play group: the ordinary dungeon scene change, which the
    /// client loads without a loading screen inside one group (LC_SceneManagerNew.GetTransitionType) and which keeps the
    /// damage statistics (LC_System_DamageStatistics). The members still in <paramref name="from"/> are taken together,
    /// as a dungeon's entry takes its party (DungeonService.BeginAsync); <paramref name="prepare"/> fills the room before
    /// they arrive. They arrive at <paramref name="at"/>, else the scene's born point. Null when nobody arrived.
    /// </summary>
    internal async Task<Attempt?> MoveRunAsync(Attempt from, DungeonCatalog.Plan plan, IReadOnlyList<GameSession> members, bool settled,
        Func<Attempt, Task>? prepare = null, MapPoint? at = null)
    {
        var moving = members.Where(s => ReferenceEquals(s.DungeonAttempt, from) && s.InstanceId == from.Room.Id
            && !s.SceneLoading && s.Role != null && s.Progress != null).Distinct().ToArray();
        if (moving.Length == 0 || from.Room.Closed) return null;
        from.Moved = true;
        var to = new Attempt
        {
            Room = _instances.Create(plan.SceneEntry, moving), Plan = plan, Leader = from.Leader, TeamId = 0,
            PlayBook = from.PlayBook, SeasonId = from.SeasonId, Mode = from.Mode, Started = true, Settled = settled,
            StartedAt = from.StartedAt, StartMs = from.StartMs,
        };
        foreach (var s in moving)
        {
            long role = s.Role?.Id ?? 0;
            to.Stats[role] = from.Stats.TryGetValue(role, out var stats) ? stats : new RoleStatisticsInfo();
            to.StartingItems[s] = from.StartingItems.TryGetValue(s, out var items) ? items : Inventory(s);
        }
        if (prepare != null) await prepare(to);
        foreach (var s in moving)
        {
            try
            {
                await SendQuietAsync(s, CreateResult, new CreateDungeonResultNotify());
                if (await _instances.EnterAsync(to.Room, s, 3, at: at))
                {
                    s.DungeonAttempt = to;
                    await SendQuietAsync(s, EnterSceneResult, new ToSceneEnterDungeonResult { SceneId = plan.SceneEntry, DungeonId = to.Room.Id });
                }
                else await _instances.AbandonAsync(to.Room, s);
            }
            catch (Exception e)
            {
                LogRunMoveFailed(_log, e, plan.SceneEntry, s.Role?.Id, to.Room.Id);
                await _instances.AbandonAsync(to.Room, s);
            }
        }
        to.Entering = false;
        // A client that never acknowledges the scene cannot keep the room (inferred timeout, as a dungeon's entry).
        _loop.ScheduleLegacy(TimeSpan.FromSeconds(60), async () =>
        {
            foreach (var member in Present(to).Where(m => !to.Loaded.Contains(m))) await _instances.LeaveAsync(member);
        });
        return Present(to).Length > 0 && !to.Room.Closed ? to : null;
    }

    /// <summary>
    /// The command panel's Reset (UI_Sys_GVEGameManagePanelCtrl._onResetButtonClick, ClientDungeonEvent DungeonReset, shown
    /// in the Fight stage): UIWords 44128 "Resetting the stage will return it to its Initial state, fully restore the
    /// monsters' HP, and restart the challenge." The boss goes, the stage is back in Prepare (enum_WhaleDungeonBigStage 0)
    /// and waits for the manager's Go again. Each member gets 30124 DungeonResetNtf (LC_Scene_Sync._dungeonResetNtf
    /// reloads the scene) and is put back on the born point, as the tower's same-scene reset does. (inferred) The fallen
    /// come back with full HP and SP, and the attempt's revivals and kills start over; the reset settles nothing.
    /// </summary>
    internal async Task<bool> ResetGuildChallengeAsync(Attempt a)
    {
        if (!a.Started || a.Settled || a.Room.Closed || a.Spawning || a.Advancing || a.Resetting || a.Precounted.Count > 0
            || Whale(a) is { } whale && (a.Plan.SceneEntry != whale.Head || whale.Moving))
            return false;
        a.Resetting = true;
        try
        {
            if (!await ResetWhaleAsync(a)) return false;
            a.FightGeneration++;
            a.Started = false;
            a.Wave = a.Spawned = a.WaveBase = 0;
            a.StartMs = 0;
            a.Killed.Clear();
            a.RevivesUsed.Clear();
            a.AutoReviveAt.Clear();
            foreach (var stats in a.Stats.Values) stats.KillNpcData.Clear();
            await _instances.ClearMonstersAsync(a.Room);
            var born = _scenes.BornPoint(a.Plan.SceneEntry);
            foreach (var member in DungeonService.Present(a))
            {
                if (!InRoom(a, member)) continue; // left or loading while an earlier member was being reset
                await StandUpAsync(member);
                if (!InRoom(a, member)) continue;
                await member.SendGameAsync(DungeonService.Reset, new DungeonResetNtf());
                if (born is { } point && InRoom(a, member)) await _scenes.TeleportInMapAsync(member, point);
            }
            // One who fell after their turn (a damage over time from the boss) stands up too.
            foreach (var member in DungeonService.Present(a).Where(m => m.Dead && InRoom(a, m))) await StandUpAsync(member);
            if (!a.Settled && !a.Room.Closed) await _dungeons.BroadcastAsync(a, DungeonService.BaseInfo, _dungeons.Snapshot(a));
            return !a.Settled && !a.Room.Closed;
        }
        finally { a.Resetting = false; }
    }

    private static bool InRoom(Attempt a, GameSession s) => !a.Settled && !a.Room.Closed && s.Role != null
        && ReferenceEquals(s.DungeonAttempt, a) && s.InstanceId == a.Room.Id && !s.SceneLoading;

    /// <summary>(inferred) A reset stage starts with everyone up: the fallen come back with full HP and SP.</summary>
    private async Task StandUpAsync(GameSession member)
    {
        if (!member.Dead || !_combat.TryClaimRevive(member)) return;
        try { if (_combat.CommitReviveClaim(member)) await _combat.PublishReviveAsync(member, null); }
        finally { _combat.ReleaseReviveClaim(member); }
    }
}
