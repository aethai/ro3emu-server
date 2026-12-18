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
        if (_catalog.WhaleScene(scene, a.Plan.MaxPlayers) is not { } plan) return;
        whale.Moving = true;
        try
        {
            whale.BossHp = Boss(a)?.Hp ?? whale.BossHp;
            await SetPhaseAsync(a, whale, whale.Phase + 1);
            await LeaveGunsAsync(a);
            var to = await MoveRunAsync(a, plan, [.. Present(a).Where(a.Loaded.Contains)], settled: false,
                room => PlaceEscapeUnitsAsync(room, scene), _catalog.BornGroupPoint(scene));
            await ArrivedAsync(a, whale, to);
        }
        finally { whale.Moving = false; }
    }

    /// <summary>The end of an escape: back to the whale's back (phase IV, the fight goes on) or to the airship (phase VI,
    /// the cannons again).</summary>
    private async Task BackToHeadAsync(Attempt a, WhaleRun whale)
    {
        if (_catalog.GuildChallenge(whale.Head, a.Plan.MaxPlayers) is not { } plan) return;
        whale.Moving = true;
        try
        {
            int phase = whale.Phase + 1;
            foreach (var member in Present(a)) await StopWhaleSlideAsync(member);
            whale.Passed = phase == 4 ? 3 : 4; // 9000015 Defeat Ilmata, or 9000016 the cannon again
            var to = await MoveRunAsync(a, plan, [.. Present(a).Where(a.Loaded.Contains)], settled: false,
                room => phase == 6 ? BeginCannonsAsync(room, whale, phase) : SetPhaseAsync(room, whale, phase),
                phase == 4 ? _catalog.ScenePoint(whale.Head, WhaleBackPoint) : null);
            if (to != null && phase == 4) await FightBossAsync(to, whale);
            await ArrivedAsync(a, whale, to);
        }
        finally { whale.Moving = false; }
    }

    /// <summary>The run is in its new room: the old one's watch stops, the guild's run follows it. Nobody arrived: the
    /// stage is lost where it was.</summary>
    private async Task ArrivedAsync(Attempt from, WhaleRun whale, Attempt? to)
    {
        whale.Generation++;
        whale.Ready.Clear();
        if (to == null)
        {
            if (!from.Settled && !from.Room.Closed) await _dungeons.SettleAsync(from, false);
            return;
        }
        from.Mode?.OnMoved(to);
        int generation = whale.Generation;
        _loop.ScheduleLegacy(TimeSpan.FromMilliseconds(WhaleWatchMs), () => WatchAsync(to, whale, generation), "ilmata escape watch");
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
        if (whale.Generation != generation || a.Settled || a.Room.Closed) return;
        bool chute = a.Plan.SceneEntry == whale.Chute, boneyard = a.Plan.SceneEntry == whale.Boneyard;
        var loaded = Present(a).Where(s => a.Loaded.Contains(s) && !s.SceneLoading && s.Role != null).ToArray();
        foreach (var s in loaded.Where(s => whale.Ready.Add(s)))
            if (chute) await StartWhaleSlideAsync(a, s);
        if (chute || boneyard) EngageEscapeUnits(a, loaded);
        if (!whale.Moving && whale.Generation == generation && loaded.Any(s => !s.Dead && AtTheEnd(a, whale, s)))
        {
            await BackToHeadAsync(a, whale);
            return;
        }
        if (whale.Generation == generation)
            _loop.ScheduleLegacy(TimeSpan.FromMilliseconds(WhaleWatchMs), () => WatchAsync(a, whale, generation), "ilmata escape watch");
    }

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
        foreach (var unit in a.Room.Monsters.Where(m => !m.Dead && m.Target == null && a.ScriptSpawned.Contains(m.Uid)))
            _monsters.Engage(unit, alive.MinBy(s => MonsterService.Distance(s.Position.X, s.Position.Z, unit.X, unit.Z))!);
    }

    /// <summary>The Chute: the client's slide (30404 SyncWhaleBackState 1, Change3C 16 GVG_Whale_Slide) and Lope.</summary>
    private async Task StartWhaleSlideAsync(Attempt a, GameSession s)
    {
        await SendQuietAsync(s, DungeonService.Event, DungeonService.InvokeClientFunc(a.Plan.SceneEntry, WhaleBackState,
            new EventParams { IntParams = { WhaleBackSliding } }));
        if (s.Role is not { } role) return;
        await _buffs.AddAsync(s, SlideLookBuff, ChuteBuffMs, role.Id);
        await _buffs.AddAsync(s, LopeButtonBuff, ChuteBuffMs, role.Id);
    }

    /// <summary>The slide ends: also when the player leaves the Chute any other way (SceneService.Leaving).</summary>
    private async Task StopWhaleSlideAsync(GameSession s)
    {
        if (s.Role == null || !s.Buffs.Any(b => b.ConfigId is SlideLookBuff or LopeButtonBuff)) return;
        if (!s.SceneLoading)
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
        await SetPhaseAsync(a, whale, 0);
        return true;
    }
}
