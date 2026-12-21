using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The escapes of an Ilmata stage played over several scenes (<see cref="ScriptedDungeonService"/>.Whale): the run leaves the
/// head scene for the Giantbone Wastes (phase III) or the Whaleback Chute (phase V) and comes back when someone reaches the
/// end. Each scene's own units are its NpcLevelPointRespawnConfig level -1 rows, which the original's scripts placed
/// (the Wastes' guardian 6090005 "Vessel Protector (Cannot Be Attacked)", the mountains to break through, the jar mouths
/// and ripples; the Chute's invisible shooters 6000027-6000038, ChatConfig 4200001 "Use Lope to avoid ripples"). (inferred)
/// They are ordinary monsters set on the nearest player; what they cast is their own.
/// </summary>
public sealed partial class ScriptedDungeonService
{
    /// <summary>Phase II or IV ends: the run goes to the Wastes or the Chute, at the scene's born group.</summary>
    private async Task EscapeAsync(Attempt a, WhaleRun whale, long scene)
    {
        whale.Moving = true;
        try
        {
            if (_catalog.WhaleScene(scene, a.Plan.MaxPlayers) is not { } plan)
            {
                await _dungeons.SettleAsync(a, false); // (inferred) a scene the data lacks ends the stage
                return;
            }
            // The boss stays guarded until the move (FightBossAsync); it leaves at no less than the phase's floor.
            if (Boss(a) is { } boss) whale.BossHp = Math.Max(boss.Hp, EscapeFloor(boss, whale));
            int phase = whale.Phase + 1;
            await LeaveGunsAsync(a);
            var to = await MoveRunAsync(a, plan, [.. Present(a).Where(a.Loaded.Contains)], settled: false, room =>
            {
                Prepare(a, whale, room, phase);
                return PlaceEscapeUnitsAsync(room, scene);
            }, _catalog.BornGroupPoint(scene));
            await ArrivedAsync(a, whale, to);
        }
        finally { whale.Moving = false; }
    }

    /// <summary>The new room is the run's from now on (the guild's run follows it before anyone arrives, so a member's
    /// 30400 meanwhile finds it) and its phase is the one the members load into (var 142 of its snapshot).</summary>
    private static void Prepare(Attempt from, WhaleRun whale, Attempt to, int phase)
    {
        from.Mode?.OnMoved(to);
        whale.Phase = phase;
    }

    /// <summary>The end of an escape: back to the whale's back (phase IV, the fight goes on) or to the airship (phase VI,
    /// the cannons again).</summary>
    private async Task BackToHeadAsync(Attempt a, WhaleRun whale)
    {
        whale.Moving = true;
        Attempt? rally = null;
        try
        {
            if (_catalog.GuildChallenge(whale.Head, a.Plan.MaxPlayers) is not { } plan)
            {
                await _dungeons.SettleAsync(a, false); // (inferred) as EscapeAsync
                return;
            }
            int phase = whale.Phase + 1;
            bool back = phase == WhalePhase.Rally;
            foreach (var member in Present(a)) await StopWhaleSlideAsync(member);
            whale.Passed = back ? WhaleStep.AfterWastes : WhaleStep.AfterChute;
            var to = await MoveRunAsync(a, plan, [.. Present(a).Where(a.Loaded.Contains)], settled: false, room =>
            {
                Prepare(a, whale, room, phase);
                return back ? Task.CompletedTask : BeginCannonsAsync(room, whale, phase);
            }, back ? _catalog.ScenePoint(whale.Head, WhaleBackPoint) : null);
            await ArrivedAsync(a, whale, to);
            if (to != null && back && !to.Settled) rally = to;
        }
        finally { whale.Moving = false; }
        if (rally != null) await FightBossAsync(rally, whale); // arrived: the back's script runs only once the move is over
    }

    /// <summary>
    /// The run is in its new room. The old one is done with: settled without a result (its timers, kills and commands
    /// count for nothing), and whoever was still loading there leaves it (inferred). Nobody arrived: the stage is lost
    /// where it was. A stop asked for during the move ends the run where it arrived.
    /// </summary>
    private async Task ArrivedAsync(Attempt from, WhaleRun whale, Attempt? to)
    {
        whale.Generation++;
        whale.Ready.Clear();
        if (to == null)
        {
            from.Mode?.OnMoved(from);
            if (!from.Settled && !from.Room.Closed) await _dungeons.SettleAsync(from, false);
            return;
        }
        from.Settled = true;
        foreach (var straggler in Present(from).ToArray()) await _instances.LeaveAsync(straggler);
        if (whale.StopPending)
        {
            whale.StopPending = false;
            await _dungeons.SettleAsync(to, false);
            return;
        }
        if (to.Plan.SceneEntry == whale.Head) return; // the head's fight watches itself (FightBossAsync)
        int generation = whale.Generation;
        WatchLater(to, whale, generation);
    }

    /// <summary>Gunners get off before the run moves on.</summary>
    private async Task LeaveGunsAsync(Attempt a)
    {
        foreach (var (s, token) in a.Riders.ToArray()) await _vehicles.PutDownFromSceneActorAsync(s, token);
        a.Riders.Clear();
    }

    /// <summary>An escape scene's level -1 units, placed before anyone arrives; their deaths count for nothing.</summary>
    private async Task PlaceEscapeUnitsAsync(Attempt a, long scene)
    {
        foreach (var (npc, point) in _catalog.LevelPoints(scene, ScriptPlacedPoints))
        {
            if (a.Room.Closed) return;
            if (NPCConfig.Get(_data, npc) is not { NPCType: 1 } || _monsters.Template(npc) == null
                || _catalog.ScenePoint(scene, point) is not { } at) continue;
            if (await _instances.SpawnAsync(a.Room, npc, at) is { } unit) a.ScriptSpawned.Add(unit.Uid);
        }
    }

    /// <summary>
    /// The watch of a room of the run: each member who has loaded is set up once (the slide starts on the Chute), the
    /// escape's units go for the nearest player, and someone at the escape's end takes the run back to the head scene.
    /// </summary>
    private async Task WatchAsync(Attempt a, WhaleRun whale, int generation)
    {
        if (!Watched(a, whale, generation)) return;
        if (a.Plan.SceneEntry == whale.Head)
        {
            if (!EscapeHpBp.ContainsKey(whale.Phase) || whale.Moving) return;
            if (Boss(a) is { } boss) TryEscape(a, whale, boss); // a hit no hook saw (damage over time, a companion)
            if (!whale.Moving) WatchLater(a, whale, generation);
            return;
        }
        if (_loop.NowMs >= a.StartMs + a.Plan.DurationMs)
        {
            // The stage's time limit runs on in the escapes. The run ends, and changes rooms below, in a scope of its own.
            _loop.PostLegacy(() => Watched(a, whale, generation) && !whale.Moving ? _dungeons.SettleAsync(a, false) : Task.CompletedTask, "ilmata time limit");
            return;
        }
        bool chute = a.Plan.SceneEntry == whale.Chute, boneyard = a.Plan.SceneEntry == whale.Boneyard;
        var loaded = Present(a).Where(s => a.Loaded.Contains(s) && !s.SceneLoading && s.Role != null).ToArray();
        foreach (var s in loaded.Where(whale.Ready.Add).ToArray())
            if (chute && Rides(a, s)) await StartWhaleSlideAsync(a, s);
        if (!Watched(a, whale, generation)) return; // the run moved on or ended meanwhile
        if (chute || boneyard) EngageEscapeUnits(a, loaded);
        if (!whale.Moving && loaded.Any(s => !s.Dead && Rides(a, s) && AtTheEnd(a, whale, s)))
        {
            whale.Moving = true;
            // A stop asked for before the move began ends the run here (Unmove).
            _loop.PostLegacy(() => Watched(a, whale, generation) && !whale.StopPending ? BackToHeadAsync(a, whale) : Unmove(a, whale), "ilmata escape end");
            return;
        }
        if (whale.Generation == generation) WatchLater(a, whale, generation);
    }

    /// <summary>The run is still in the room, and the try, the watch belongs to.</summary>
    private static bool Watched(Attempt a, WhaleRun whale, int generation) =>
        whale.Generation == generation && !a.Settled && !a.Room.Closed;

    private bool AtTheEnd(Attempt a, WhaleRun whale, GameSession s)
    {
        if (_catalog.Map(a.Plan.SceneEntry) is not { } map) return false;
        long[] ends = a.Plan.SceneEntry == whale.Boneyard ? [BoneyardFinishRegion]
            : a.Plan.SceneEntry == whale.Chute ? ChuteBottomRegions : [];
        foreach (long id in ends)
            if (map.Regions.TryGetValue(id, out var region) && Reached(s, region.Contains, testLeg: true)) return true;
        return false;
    }

    private void EngageEscapeUnits(Attempt a, IReadOnlyList<GameSession> loaded)
    {
        var alive = loaded.Where(s => !s.Dead).ToArray();
        if (alive.Length == 0) return;
        // Only a player it would keep: one past its leash is dropped on its next tick and taken again every watch.
        foreach (var unit in a.Room.Monsters.Where(m => !m.Dead && m.Target == null && a.ScriptSpawned.Contains(m.Uid)))
            if (alive.Where(s => _monsters.WouldKeep(unit, s)).MinBy(s => MonsterService.Distance(s.Position.X, s.Position.Z, unit.X, unit.Z)) is { } nearest)
                _monsters.Engage(unit, nearest);
    }

    /// <summary>(inferred) The Chute's slide, cm/s: ClientConfig SlideCamera.Presets.Free (speed 12, sideSpeed 8, camera 0).</summary>
    private const long ChuteSideCm = 800, ChuteDownCm = 1200;

    /// <summary>The Chute: SyncWhaleBackState 1 swaps the controls (Change3C 16), the slide custom data moves the player.</summary>
    private async Task StartWhaleSlideAsync(Attempt a, GameSession s)
    {
        await SendQuietAsync(s, DungeonService.Event, DungeonService.InvokeClientFunc(a.Plan.SceneEntry, WhaleBackState,
            new EventParams { IntParams = { WhaleBackSliding } }));
        // One who left meanwhile belongs to another map's loop.
        if (!Rides(a, s) || s.Role is not { } role) return;
        if (SetCustomData is { } set) await StartSlideForAsync(set, s, ChuteSideCm, ChuteDownCm, camera: 0);
        if (Rides(a, s)) await _buffs.AddAsync(s, SlideLookBuff, ChuteBuffMs, role.Id);
        if (Rides(a, s)) await _buffs.AddAsync(s, LopeButtonBuff, ChuteBuffMs, role.Id);
    }

    /// <summary>The slide ends: also when the player leaves the Chute any other way (SceneService.Leaving).</summary>
    private async Task StopWhaleSlideAsync(GameSession s)
    {
        // The scene change may have cleared the buffs first (BuffConfig _iSceneClear): the Chute itself still counts.
        _lopeUntil.TryRemove(s, out _);
        await StopSlideAsync(s);
        bool chute = s.Buffs.Any(b => b.ConfigId == SlideLookBuff) || Whale(s.DungeonAttempt)?.Chute == s.SceneEntry;
        if (s.Role == null || !chute && !s.Buffs.Any(b => b.ConfigId == LopeButtonBuff)) return;
        if (chute && !s.SceneLoading)
            await SendQuietAsync(s, DungeonService.Event, DungeonService.InvokeClientFunc(s.SceneEntry, WhaleBackState,
                new EventParams { IntParams = { WhaleBackStanding } }));
        foreach (var buff in s.Buffs.Where(b => b.ConfigId is SlideLookBuff or LopeButtonBuff).ToArray()) await _buffs.RemoveAsync(s, buff);
    }

    /// <summary>A reset of the head scene puts the stage's state back to its preparation and takes its guns and line away.</summary>
    internal async Task<bool> ResetWhaleAsync(Attempt a)
    {
        if (Whale(a) is not { } whale) return true;
        if (a.Plan.SceneEntry != whale.Head || whale.Moving) return false;
        whale.Generation++;
        whale.Weak = whale.Passed = 0;
        whale.BossHp = 0;
        whale.Hooked = whale.Boarded = false;
        whale.Ready.Clear();
        await LeaveGunsAsync(a);
        foreach (var unit in a.SceneActors.ToArray()) await _instances.RemovePropAsync(a.Room, unit);
        a.SceneActors.Clear();
        await SetPhaseAsync(a, whale, WhalePhase.Preparation);
        return true;
    }
}
