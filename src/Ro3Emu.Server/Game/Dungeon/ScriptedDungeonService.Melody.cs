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

    // NPCConfig _iNPCType 1 (a monster), _iCamp 2 (the boss's side, campRelationshipConfig 1), _iNoSelected 1.
    private const int MonsterNpcType = 1, BossSideCamp = 2, NotSelectable = 1;

    /// <summary>(inferred) How often the members are checked for the Lope button (late arrivals, an expired buff).</summary>
    private const int LopeCheckMs = 5_000;

    /// <summary>The stage's camp-2 units of the scene's difficulty (GuildChallengeConfig _iLevel of the scene's row):
    /// Almagia (hidden) and the Shadows. None for a scene no Guild Challenge row lists, or one played over several.</summary>
    private (int Npc, long Point, bool Hidden)[] MelodyUnits(Attempt a)
    {
        long scene = a.Plan.SceneEntry;
        if (Whale(a) != null || DungeonConfig.Get(_data, scene) is not { GamePlayType: DungeonCatalog.WhaleGamePlay }
            || GuildChallengeConfig.All(_data).Where(r => r.DungeonId.Contains(scene)).Select(r => (long?)r.Level).FirstOrDefault() is not { } level)
            return [];
        var units = _catalog.LevelPoints(scene, level)
            .Select(u => (u.NpcId, u.Point, Npc: NPCConfig.Get(_data, u.NpcId)))
            .Where(u => u.Npc is { NPCType: MonsterNpcType, Camp: BossSideCamp })
            .Select(u => (u.NpcId, u.Point, u.Npc is { NoSelected: NotSelectable })).ToArray();
        return units.Any(u => u.Item3) ? units : [];
    }

    /// <summary>The fight the beats belong to is still on.</summary>
    private static bool MelodyLive(Attempt a, int fight) => a.FightGeneration == fight && a.Started && !a.Settled && !a.Room.Closed;

    /// <summary>The boss is out: Almagia comes, everyone gets Lope, and the stage's beats are set.</summary>
    internal async Task BeginMelodyAsync(Attempt a)
    {
        int fight = a.FightGeneration;
        var units = MelodyUnits(a);
        if (units.Length == 0 || !MelodyLive(a, fight) || a.StartMs == 0) return;
        foreach (var (npc, point, hidden) in units)
            if (hidden && await SpawnMelodyUnitAsync(a, fight, npc, point) is { } almagia) almagia.Invulnerable = true;
        if (!MelodyLive(a, fight)) return;
        await LopeCheckAsync(a, fight);
        ScheduleBeat(a, fight, 0, 0);
    }

    private void ScheduleBeat(Attempt a, int fight, int cycle, int beat)
    {
        if (!MelodyLive(a, fight) || a.StartMs == 0) return;
        long at = a.StartMs + (long)cycle * MelodyCycleMs + MelodyBeats[beat].AtMs;
        _loop.ScheduleLegacy(TimeSpan.FromMilliseconds(Math.Max(0, at - _loop.NowMs)), () => BeatAsync(a, fight, cycle, beat), "ilmata melody");
    }

    private async Task BeatAsync(Attempt a, int fight, int cycle, int beat)
    {
        if (!MelodyLive(a, fight)) return;
        var (_, chat, shadows) = MelodyBeats[beat];
        await SayAsync(a, chat);
        if (shadows)
            foreach (var (npc, point, hidden) in MelodyUnits(a))
                if (MelodyLive(a, fight) && !hidden && !Standing(a, npc, point)) await SpawnMelodyUnitAsync(a, fight, npc, point);
        int next = (beat + 1) % MelodyBeats.Length;
        ScheduleBeat(a, fight, next == 0 ? cycle + 1 : cycle, next);
    }

    /// <summary>A unit of the stage, set on the nearest player; one that came up after its fight ended goes again.</summary>
    private async Task<MonsterUnit?> SpawnMelodyUnitAsync(Attempt a, int fight, int npc, long point)
    {
        if (_monsters.Template(npc) == null || _catalog.ScenePoint(a.Plan.SceneEntry, point) is not { } at
            || await _instances.SpawnAsync(a.Room, npc, at) is not { } unit) return null;
        if (!MelodyLive(a, fight))
        {
            if (!a.Room.Closed) await _instances.RemoveMonsterAsync(a.Room, unit);
            return null;
        }
        a.ScriptSpawned.Add(unit.Uid);
        var alive = Present(a).Where(s => !s.Dead && !s.SceneLoading && s.Role != null).ToArray();
        if (alive.Length > 0) _monsters.Engage(unit, alive.MinBy(s => MonsterService.Distance(s.Position.X, s.Position.Z, unit.X, unit.Z))!);
        return unit;
    }

    /// <summary>A Shadow from an earlier beat still stands at its point: it is not doubled.</summary>
    private bool Standing(Attempt a, int npc, long point) => _catalog.ScenePoint(a.Plan.SceneEntry, point) is { } at
        && a.Room.Monsters.Any(m => !m.Dead && m.Template.NpcId == npc && MonsterService.Distance(m.Home.X, m.Home.Z, at.X, at.Z) < 1f);

    /// <summary>BuffConfig 6000001 "Adds a Lope button" for whoever lacks it, until the stage's time runs out (a scene
    /// change clears it: _iSceneClear); checked again every few seconds while the fight lasts.</summary>
    private async Task LopeCheckAsync(Attempt a, int fight)
    {
        if (!MelodyLive(a, fight)) return;
        long left = Math.Max(LopeCheckMs, a.StartMs + a.Plan.DurationMs - _loop.NowMs);
        foreach (var s in Present(a))
            if (MelodyLive(a, fight) && s.Role is { } role && !s.SceneLoading && !s.Buffs.Any(b => b.ConfigId == LopeButtonBuff))
                await _buffs.AddAsync(s, LopeButtonBuff, (int)Math.Min(int.MaxValue, left), role.Id);
        if (MelodyLive(a, fight))
            _loop.ScheduleLegacy(TimeSpan.FromMilliseconds(LopeCheckMs), () => LopeCheckAsync(a, fight), "ilmata lope");
    }

    /// <summary>A Lope just cast (CastLanded) keeps its jumper in the air for a moment.</summary>
    private void Jumped(GameSession s) => _lopeUntil[s] = _loop.NowMs + LopeAirMs;

    /// <summary>Almagia's waves pass under a player in the air of a Lope.</summary>
    private bool EvadesMelodyWave(MonsterUnit caster, GameSession p) =>
        _lopeUntil.TryGetValue(p, out long until) && _loop.NowMs <= until && caster.Invulnerable
        && Active(p) is { } a && a.ScriptSpawned.Contains(caster.Uid);
}
