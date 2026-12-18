using System.Text.Json;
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
/// an Easy run shows (inferred, the whole schedule): from the boss's appearance the prompts come in a cycle of 376 s,
/// ChatConfig 4200001 "Use Lope to avoid damage from the ripples on the ground." at 15 s, 4200005 "Watch out for the
/// spirits' attacks." at 130 s and 4200002 "Ilmatar's Shadow will appear at the edge. Defeat it quickly!" at 260 s and
/// 388 s, the Shadows with the last three. The Lope prompt opens a window of about 32 s in which the skill bar's first
/// slot answers the jump key and the others are dark: the Lope form (TransformConfig 12), from BuffConfig 6000001 "Adds
/// a Lope button". Almagia flies over the arena for that window; its waves (its own skills) hurt no one in the air of
/// a Lope (skill 4122201, its 667 ms action).
/// </summary>
public sealed partial class ScriptedDungeonService
{
    private const int ChatLopeRipples = 4200001, ChatSpirits = 4200005, ChatShadow = 4200002;

    /// <summary>(inferred) The prompts' cycle and the moments in it, from the recording.</summary>
    private const int MelodyCycleMs = 376_000, LopeWindowMs = 32_000;
    private static readonly (int AtMs, int Chat, bool Shadows)[] MelodyBeats =
    [
        (15_000, ChatLopeRipples, false), (130_000, ChatSpirits, true), (260_000, ChatShadow, true), (388_000, ChatShadow, true),
    ];

    /// <summary>(inferred) How long after its start a Lope keeps its jumper above the waves: its action time and a margin.</summary>
    private const int LopeAirMs = 900;

    /// <summary>When each player's last Lope lands; only Almagia's waves look at it.</summary>
    private readonly Dictionary<GameSession, long> _lopeUntil = [];

    // NPCConfig _iNPCType 1 (a monster), _iCamp 2 (the boss's side, campRelationshipConfig 1), _iNoSelected 1.
    private const int MonsterNpcType = 1, BossSideCamp = 2, NotSelectable = 1;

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

    /// <summary>The boss is out: the stage's beats are set.</summary>
    internal Task BeginMelodyAsync(Attempt a)
    {
        int fight = a.FightGeneration;
        if (MelodyUnits(a).Length > 0 && MelodyLive(a, fight) && a.StartMs > 0) ScheduleBeat(a, fight, 0, 0);
        return Task.CompletedTask;
    }

    private void ScheduleBeat(Attempt a, int fight, int cycle, int beat)
    {
        if (!MelodyLive(a, fight) || a.StartMs == 0) return;
        long at = a.StartMs + (long)Paced(MelodyCycleMs).TotalMilliseconds * cycle + (long)Paced(MelodyBeats[beat].AtMs).TotalMilliseconds;
        _loop.ScheduleLegacy(TimeSpan.FromMilliseconds(Math.Max(0, at - _loop.NowMs)), () => BeatAsync(a, fight, cycle, beat), "ilmata melody");
    }

    private async Task BeatAsync(Attempt a, int fight, int cycle, int beat)
    {
        if (!MelodyLive(a, fight)) return;
        var (_, chat, shadows) = MelodyBeats[beat];
        await SayAsync(a, chat);
        if (chat == ChatLopeRipples) await LopeWindowAsync(a, fight);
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

    /// <summary>The Lope prompt: Almagia comes over the arena and everyone in it has the Lope button (BuffConfig 6000001;
    /// a scene change clears it, _iSceneClear) for the window; then Almagia goes.</summary>
    private async Task LopeWindowAsync(Attempt a, int fight)
    {
        var window = Paced(LopeWindowMs);
        _lopeWindows[a] = (fight, _loop.NowMs + (long)window.TotalMilliseconds);
        ForgetGoneJumpers();
        var almagias = new List<MonsterUnit>();
        foreach (var (npc, point, hidden) in MelodyUnits(a))
            if (hidden && MelodyLive(a, fight) && await SpawnMelodyUnitAsync(a, fight, npc, point) is { } almagia)
            {
                almagia.Invulnerable = true;
                almagias.Add(almagia);
            }
        foreach (var s in Present(a)) await GiveLopeAsync(s);
        _loop.ScheduleLegacy(window, async () =>
        {
            if (_lopeWindows.TryGetValue(a, out var open) && open.Fight == fight) _lopeWindows.Remove(a);
            ForgetGoneJumpers();
            foreach (var almagia in almagias.Where(u => !a.Room.Closed && a.Room.Monsters.Contains(u)))
                await _instances.RemoveMonsterAsync(a.Room, almagia);
        }, "ilmata almagia");
    }

    /// <summary>(inferred) A Lope window another stage of Ilmata opens for its waves (ChaosCourtService: the harp's
    /// shockwaves): the button for <paramref name="ms"/>, as the Temple of Melody's prompt gives it.</summary>
    internal async Task OpenLopeWindowAsync(Attempt a, int ms)
    {
        int fight = a.FightGeneration;
        long end = _loop.NowMs + ms;
        if (_lopeWindows.TryGetValue(a, out var open) && open.Fight == fight && open.EndMs > end) return;
        _lopeWindows[a] = (fight, end);
        ForgetGoneJumpers();
        foreach (var s in Present(a)) await GiveLopeAsync(s);
        _loop.ScheduleLegacy(TimeSpan.FromMilliseconds(ms), () =>
        {
            if (_lopeWindows.TryGetValue(a, out var now) && (now.Fight != a.FightGeneration || now.EndMs <= _loop.NowMs)) _lopeWindows.Remove(a);
            ForgetGoneJumpers();
            return Task.CompletedTask;
        }, "ilmata lope window");
    }

    /// <summary>The player is in the air of a Lope now.</summary>
    internal bool InLopeAir(GameSession s) => _lopeUntil.TryGetValue(s, out long until) && _loop.NowMs <= until;

    /// <summary>The open Lope window of each Melody attempt: its fight and when it ends.</summary>
    private readonly Dictionary<Attempt, (int Fight, long EndMs)> _lopeWindows = [];

    /// <summary>The window of the player's attempt, while its fight is on.</summary>
    private long LopeWindowEnd(GameSession s) => Active(s) is { } a && _lopeWindows.TryGetValue(a, out var open)
        && MelodyLive(a, open.Fight) && open.EndMs > _loop.NowMs ? open.EndMs : 0;

    /// <summary>The Lope button for the rest of the window, to a living member in the scene; one still loading gets it
    /// when the scene is loaded (SceneService.Loaded).</summary>
    private async Task GiveLopeAsync(GameSession s)
    {
        long end = LopeWindowEnd(s);
        if (end > 0 && s.Role is { } role && !s.Dead && !s.SceneLoading && !s.Buffs.Any(b => b.ConfigId == LopeButtonBuff))
            await _buffs.AddAsync(s, LopeButtonBuff, (int)(end - _loop.NowMs), role.Id);
    }

    /// <summary>Players no longer in a dungeon (gone, or another role selected) are not kept.</summary>
    private void ForgetGoneJumpers()
    {
        foreach (var s in _lopeForm.Where(s => Active(s) == null).ToArray()) _lopeForm.Remove(s);
        foreach (var s in _lopeUntil.Keys.Where(s => Active(s) == null).ToArray()) _lopeUntil.Remove(s);
    }

    // AttributeId.TransformMark: LC_UnitBase takes it as a TransformConfig id.
    // (inferred) BuffConfig 6000001 "Adds a Lope button" shows the button through TransformConfig 12, the one form whose
    // _kTransformBaseSkill is the Lope (4122201): no table links the two, and the buff alone adds nothing to the bar.
    private const int LopeTransform = 12, NormalAttackSlot = 1;

    /// <summary>The players whose client was last told they wear the Lope form.</summary>
    private readonly HashSet<GameSession> _lopeForm = [];

    /// <summary>In the form: the button's buff in an open window of a Melody fight (not the Whale's Chute, which has the
    /// buff for its slide), alive (a ghost's client does not leave a form: LC_UnitBase skips IsGhostState).</summary>
    private bool InLopeForm(GameSession s) => !s.Dead && s.Buffs.Any(b => b.ConfigId == LopeButtonBuff) && LopeWindowEnd(s) > 0;

    /// <summary>The form comes and goes with the button's buff (BuffService.Changed: added, removed, expired, scene-cleared).</summary>
    private async Task LopeFormAsync(GameSession s)
    {
        bool on = InLopeForm(s);
        if (s.Role is not { } role || on == _lopeForm.Contains(s)) return;
        if (on) _lopeForm.Add(s);
        else _lopeForm.Remove(s);
        await _combat.ToPlayerAndViewersAsync(s, CombatService.AoiAttrChange, new AOIAttrChange
        {
            EntityUuid = (ulong)role.Id, Property = { new AoIProperty { Idx = AttributeId.TransformMark, Data = on ? LopeTransform : 0 } },
        });
    }

    /// <summary>(inferred) In the Lope form the jump key casts the bar's first slot, the career's normal attack, and the
    /// client keeps that slot's icon (as the recording shows): TransformConfig 12 _kTransformBaseSkill [[1, 4122201]]
    /// makes the normal attack (slot 1) the Lope.</summary>
    private int LopeFormSkill(GameSession s, CastSkillReq req) =>
        InLopeForm(s) && SkillConfig.Get(_data, req.SkillId) is { IsNormalAtk: 1 }
        && TransformConfig.Get(_data, LopeTransform)?.TransformBaseSkill.FirstOrDefault(b => b is [NormalAttackSlot, _]) is [_, var skill]
            ? (int)skill : 0;

    // BuffConfig 6000501 "Double Jump Buff During Lope": _kSkillAttributeList [0, 41222, 15, 1, 1] switches the Lope's
    // group to mode 1, SkillConfig 4122202 Player_GVE_S0_Jump1 (the casting's type 15 mode turns the next Lope into it).
    private const int DoubleJumpBuff = 6000501;

    /// <summary>Lope in either of its modes (SkillConfig _iSkillID 41222: 4122201 and the second jump 4122202).</summary>
    private bool IsLope(JsonElement row) => new SkillConfig(row).SkillId == SkillConfig.Get(_data, LopeSkill)?.SkillId;

    /// <summary>A Lope just cast (CastLanded) keeps its jumper in the air for a moment. (inferred) The first jump gives the
    /// second for the double jump buff's _iTime, as the players of the recordings ask for it ("double jump", "space"), in the
    /// Temple of Melody and in the Whale's Chute alike (the Chute lends Lope the same way). The second jump gives no new buff:
    /// its own _iCD (1000 ms) and the buff running out end the pair.</summary>
    private async Task JumpedAsync(GameSession s, int skill)
    {
        _lopeUntil[s] = _loop.NowMs + LopeAirMs;
        if (skill == LopeSkill && s.Role is { } role && BuffConfig.Get(_data, DoubleJumpBuff)?.Time is > 0 and var time)
            await _buffs.AddAsync(s, DoubleJumpBuff, (int)time, role.Id);
    }

    /// <summary>Almagia's waves pass under a player in the air of a Lope.</summary>
    private bool EvadesMelodyWave(MonsterUnit caster, GameSession p) =>
        _lopeUntil.TryGetValue(p, out long until) && _loop.NowMs <= until && caster.Invulnerable
        && Active(p) is { } a && a.ScriptSpawned.Contains(caster.Uid);
}
