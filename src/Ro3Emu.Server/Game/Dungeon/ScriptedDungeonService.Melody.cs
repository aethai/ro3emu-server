using System.Collections.Concurrent;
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
/// laser 6003300/6003301) at the arena's edge points. The script that ran them is server-only; the boss's health leads
/// it (ScriptedDungeonService.MelodyPhases). The Lope prompt opens a window in which the skill bar's first slot answers
/// the jump key and the others are dark: the Lope form (TransformConfig 12), from BuffConfig 6000001 "Adds a Lope
/// button". Almagia flies over the arena for that window; the waves of the window hurt no one in the air of a Lope
/// (skill 4122201, its 667 ms action).
/// </summary>
public sealed partial class ScriptedDungeonService
{
    private const int ChatLopeRipples = 4200001, ChatSpirits = 4200005, ChatShadow = 4200002;

    /// <summary>(inferred) How long after its start a Lope keeps its jumper above the waves: its action time and a margin.</summary>
    private const int LopeAirMs = 900;

    /// <summary>When each player's last Lope lands; only Almagia's waves look at it.</summary>
    private readonly ConcurrentDictionary<GameSession, long> _lopeUntil = [];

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
    private async Task LopeWindowAsync(Attempt a, int fight, TimeSpan window)
    {
        await AlmagiaAsync(a, fight, window);
        if (MelodyLive(a, fight)) await OpenLopeWindowAsync(a, (int)window.TotalMilliseconds);
    }

    /// <summary>Almagia (the stage's hidden, invulnerable unit) over the arena for <paramref name="stay"/>, then gone; with
    /// no stay, its caller sends it away.</summary>
    private async Task<MonsterUnit[]> AlmagiaAsync(Attempt a, int fight, TimeSpan? stay)
    {
        var almagias = new List<MonsterUnit>();
        foreach (var (npc, point, hidden) in MelodyUnits(a))
            if (hidden && a.Room.Monsters.FirstOrDefault(m => !m.Dead && m.Template.NpcId == npc && a.ScriptSpawned.Contains(m.Uid)) is { } over)
                almagias.Add(over); // still over the arena from an earlier threshold: not doubled
            else if (hidden && MelodyLive(a, fight) && await SpawnMelodyUnitAsync(a, fight, npc, point) is { } almagia)
            {
                almagia.Invulnerable = true;
                almagias.Add(almagia);
            }
        // Nobody can hit her, so she would know only the nearest player, and that one's death would cut her row short.
        foreach (var almagia in almagias)
            foreach (var s in Present(a).Where(s => !s.Dead && !s.SceneLoading && s.Role != null)) _monsters.Engage(almagia, s);
        if (stay is not { } time) return [.. almagias];
        InRoomLater(a, time, async () =>
        {
            foreach (var almagia in almagias.Where(u => !a.Room.Closed && a.Room.Monsters.Contains(u)))
                await _instances.RemoveMonsterAsync(a.Room, almagia);
        }, "ilmata almagia");
        return [.. almagias];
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
        if (a.Room.Closed) _lopeWindows.TryRemove(a, out _);
        InRoomLater(a, TimeSpan.FromMilliseconds(ms), () =>
        {
            if (_lopeWindows.TryGetValue(a, out var now) && (now.Fight != a.FightGeneration || now.EndMs <= _loop.NowMs)) _lopeWindows.TryRemove(a, out _);
            ForgetGoneJumpers();
            return Task.CompletedTask;
        }, "ilmata lope window");
    }

    /// <summary>The try ended with a wipe: its Lope window closes and the button goes, or its members would come back to a bar
    /// with nothing but the jump.</summary>
    private async Task CloseLopeWindowAsync(Attempt a)
    {
        if (!_lopeWindows.TryRemove(a, out _)) return;
        foreach (var s in Present(a))
            if (s.Buffs.FirstOrDefault(b => b.ConfigId == LopeButtonBuff) is { } button) await _buffs.RemoveAsync(s, button);
    }

    /// <summary>Test aid: the player is in the air of a Lope for <paramref name="ms"/> from now.</summary>
    internal void StayInLopeAir(GameSession s, int ms) => _lopeUntil[s] = _loop.NowMs + ms;

    /// <summary>The player is in the air of a Lope now.</summary>
    internal bool InLopeAir(GameSession s) => _lopeUntil.TryGetValue(s, out long until) && _loop.NowMs <= until;

    /// <summary>The open Lope window of each Melody attempt: its fight and when it ends.</summary>
    private readonly ConcurrentDictionary<Attempt, (int Fight, long EndMs)> _lopeWindows = [];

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
        foreach (var s in _lopeForm.Keys.Where(s => Active(s) == null).ToArray()) _lopeForm.TryRemove(s, out _);
        foreach (var s in _lopeUntil.Keys.Where(s => Active(s) == null).ToArray()) _lopeUntil.TryRemove(s, out _);
    }

    // AttributeId.TransformMark: LC_UnitBase takes it as a TransformConfig id.
    // (inferred) BuffConfig 6000001 "Adds a Lope button" shows the button through TransformConfig 12, the one form whose
    // _kTransformBaseSkill is the Lope (4122201): no table links the two, and the buff alone adds nothing to the bar.
    private const int LopeTransform = 12, NormalAttackSlot = 1;

    /// <summary>The players whose client was last told they wear the Lope form.</summary>
    private readonly ConcurrentDictionary<GameSession, bool> _lopeForm = [];

    /// <summary>In the form: the button's buff in an open window of a Melody fight (not the Whale's Chute, which has the
    /// buff for its slide), alive (a ghost's client does not leave a form: LC_UnitBase skips IsGhostState).</summary>
    private bool InLopeForm(GameSession s) => !s.Dead && s.Buffs.Any(b => b.ConfigId == LopeButtonBuff) && LopeWindowEnd(s) > 0;

    /// <summary>The form comes and goes with the button's buff (BuffService.Changed: added, removed, expired, scene-cleared).</summary>
    private async Task LopeFormAsync(GameSession s)
    {
        bool on = InLopeForm(s);
        if (s.Role is not { } role || on == _lopeForm.ContainsKey(s)) return;
        if (on) _lopeForm.TryAdd(s, true);
        else _lopeForm.TryRemove(s, out _);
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

    /// <summary>Almagia's waves and the boss's Harp Performance pass under a player in the air of a Lope.</summary>
    private bool EvadesMelodyWave(MonsterUnit caster, GameSession p) =>
        _lopeUntil.TryGetValue(p, out long until) && _loop.NowMs <= until && Active(p) is { } a
        && (caster.Invulnerable && a.ScriptSpawned.Contains(caster.Uid) || HarpPlaying(a, caster));
}
