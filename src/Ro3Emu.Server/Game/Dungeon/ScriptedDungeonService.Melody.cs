using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Ilmata's Temple of Melody (Guild Challenge stage 1: 3011130, 3011120, 3011107). Beside God of Nature - Ilmata
/// (camp 3) the stage's NpcLevelPointRespawnConfig rows of its difficulty place camp-2 units (campRelationshipConfig 1:
/// hostile to the players, allied to the boss): Almagia (6000005/6000043/6000044, not selectable, "Kun_GVE"), the
/// whale circling the arena whose waves Lope jumps, and the Shadows of Irmata (6000021/6000040, AI 25000009, their own
/// laser 6003300/6003301) at the arena's edge points. The script that ran them is server-only. What a recording of
/// an Easy run shows (inferred, the whole schedule): the members have the Lope button (BuffConfig 6000001), and from
/// the boss's appearance the prompts come in a cycle of about 375 s: ChatConfig 4200002 "Use Lope to avoid damage
/// from the ripples on the ground." at 15 s, 4200005 "Watch out for the spirits' attacks." at 130 s and 4200001
/// "Ilmatar's Shadow will appear at the edge. Defeat it quickly!" at 260 s and 376 s. The Shadows come with the last
/// three; Almagia's waves (its own skills) hurt no one in the air of a Lope (skill 4122201, its 667 ms action).
/// </summary>
public sealed partial class ScriptedDungeonService
{
    private const int ChatLopeRipples = 4200002, ChatSpirits = 4200005, ChatShadow = 4200001;

    /// <summary>(inferred) The prompts' cycle and the moments in it, from the recording.</summary>
    private const int MelodyCycleMs = 375_000;
    private static readonly (int AtMs, int Chat, bool Shadows)[] MelodyBeats =
    [
        (15_000, ChatLopeRipples, false), (130_000, ChatSpirits, true), (260_000, ChatShadow, true), (376_000, ChatShadow, true),
    ];

    /// <summary>(inferred) How long after its start a Lope keeps its jumper above the waves: its action time and a margin.</summary>
    private const int LopeAirMs = 900;

    /// <summary>When each player's last Lope lands; only Almagia's waves look at it.</summary>
    private readonly Dictionary<GameSession, long> _lopeUntil = [];

    /// <summary>The stage's camp-2 units of the scene's difficulty: Almagia (hidden) and the Shadows.</summary>
    private (int Npc, long Point, bool Hidden)[] MelodyUnits(Attempt a)
    {
        long scene = a.Plan.SceneEntry;
        if (Whale(a) != null || DungeonConfig.Get(_data, scene) is not { GamePlayType: GuildChallengeGamePlay }) return [];
        long level = GuildChallengeConfig.All(_data).Where(r => r.DungeonId.Contains(scene)).Select(r => r.Level).FirstOrDefault(-1);
        var units = _catalog.LevelPoints(scene, level)
            .Select(u => (u.NpcId, u.Point, Npc: NPCConfig.Get(_data, u.NpcId)))
            .Where(u => u.Npc is { NPCType: 1, Camp: 2 }).Select(u => (u.NpcId, u.Point, u.Npc is { NoSelected: 1 })).ToArray();
        return units.Any(u => u.Item3) ? units : [];
    }

    private const int GuildChallengeGamePlay = 19; // DungeonConfig _iGamePlayType, enum_DungeonGameplayType.Whale

    /// <summary>The boss is out: Almagia comes, everyone gets Lope, and the stage's beats are set.</summary>
    internal async Task BeginMelodyAsync(Attempt a)
    {
        var units = MelodyUnits(a);
        if (units.Length == 0 || a.Settled || a.Room.Closed) return;
        foreach (var (npc, point, hidden) in units)
            if (hidden && await SpawnMelodyUnitAsync(a, npc, point) is { } almagia) almagia.Invulnerable = true;
        await GiveLopeAsync(a);
        ScheduleBeat(a, a.FightGeneration, 0, 0);
    }

    private void ScheduleBeat(Attempt a, int fight, int cycle, int beat)
    {
        long at = a.StartMs + (long)cycle * MelodyCycleMs + MelodyBeats[beat].AtMs;
        _loop.ScheduleLegacy(TimeSpan.FromMilliseconds(Math.Max(0, at - _loop.NowMs)), () => BeatAsync(a, fight, cycle, beat), "ilmata melody");
    }

    private async Task BeatAsync(Attempt a, int fight, int cycle, int beat)
    {
        if (a.FightGeneration != fight || a.Settled || a.Room.Closed) return;
        var (_, chat, shadows) = MelodyBeats[beat];
        await GiveLopeAsync(a);
        await SayAsync(a, chat);
        if (shadows)
            foreach (var (npc, point, hidden) in MelodyUnits(a))
                if (!hidden && !Standing(a, npc, point)) await SpawnMelodyUnitAsync(a, npc, point);
        int next = (beat + 1) % MelodyBeats.Length;
        ScheduleBeat(a, fight, next == 0 ? cycle + 1 : cycle, next);
    }

    private async Task<MonsterUnit?> SpawnMelodyUnitAsync(Attempt a, int npc, long point)
    {
        if (_monsters.Template(npc) == null || _catalog.ScenePoint(a.Plan.SceneEntry, point) is not { } at
            || await _instances.SpawnAsync(a.Room, npc, at) is not { } unit) return null;
        a.ScriptSpawned.Add(unit.Uid);
        var alive = Present(a).Where(s => !s.Dead && !s.SceneLoading && s.Role != null).ToArray();
        if (alive.Length > 0) _monsters.Engage(unit, alive.MinBy(s => MonsterService.Distance(s.Position.X, s.Position.Z, unit.X, unit.Z))!);
        return unit;
    }

    /// <summary>A Shadow from an earlier beat still stands at its point: it is not doubled.</summary>
    private bool Standing(Attempt a, int npc, long point) => _catalog.ScenePoint(a.Plan.SceneEntry, point) is { } at
        && a.Room.Monsters.Any(m => !m.Dead && m.Template.NpcId == npc && MonsterService.Distance(m.Home.X, m.Home.Z, at.X, at.Z) < 1f);

    /// <summary>BuffConfig 6000001 "Adds a Lope button", for the fight (a scene change clears it: _iSceneClear).</summary>
    private async Task GiveLopeAsync(Attempt a)
    {
        foreach (var s in Present(a))
            if (s.Role is { } role && !s.SceneLoading && !s.Buffs.Any(b => b.ConfigId == LopeButtonBuff))
                await _buffs.AddAsync(s, LopeButtonBuff, ChuteBuffMs, role.Id);
    }

    /// <summary>A Lope just cast (CastLanded) keeps its jumper in the air for a moment.</summary>
    private void Jumped(GameSession s) => _lopeUntil[s] = _loop.NowMs + LopeAirMs;

    /// <summary>Almagia's waves pass under a player in the air of a Lope.</summary>
    private bool EvadesMelodyWave(MonsterUnit caster, GameSession p) =>
        _lopeUntil.TryGetValue(p, out long until) && _loop.NowMs <= until && caster.Invulnerable
        && Active(p) is { } a && a.ScriptSpawned.Contains(caster.Uid);
}
