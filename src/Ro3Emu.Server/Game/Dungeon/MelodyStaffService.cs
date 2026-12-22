using System.Collections.Concurrent;
using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Opening Movement, the Temple of Melody's 30 % phase. The rules are the client's own (TenChallengeHandbookIDConfig
/// 1000104): "Ilmata plays a harmonious score, transforming players into red or blue musical notes. Within the allotted
/// time, they must touch the large note of the same color on the field to remove it. Touching a large note of a different
/// color knocks them away. If a note remains when the countdown ends, it explodes and deals heavy damage."
/// <list type="bullet">
/// <item>The stage: Lua_Config_EffectData 6009001-6009004 and 6009007 (staff, world rings, world tree, book; 52 s each),
/// bound to the boss, who stands at the arena's middle; dungeon var 10 CChangeMainCamLayerMask 2 hides the scenery;
/// LC_DunGeon_Actions.SetMainCameraConfigId takes CameraConfig 57 (200 m out) and PlayBGM the movement's music.</item>
/// <item>The players: BuffConfig 6000102 / 6000303 "Transform into a Red / Blue Note" with TransformConfig 10 / 11, and
/// 6000601 / 6000701 underfoot.</item>
/// <item>The notes: NPCConfig 6000016 (red) and 6000017 (blue) on the scene's 15 giant note points 43-57, called by
/// ChatConfig 4200003 / 4200004, which stay up 15 s.</item>
/// </list>
/// (inferred) Three rounds of 15 s (the prompts' time, in the 52 s of the stage), how many notes a round has, the touch
/// distance, the knockback and the damage: the script that ran them (KunBenBoss_GVE) is server-only. The French server
/// FRO found in game that the stage is centred on its carrier, that only the boss carries it (any other showed a white
/// screen) and that its clients kept her in her show's lifted pose until she was built anew.
/// </summary>
internal sealed class MelodyStaffService(DungeonService dungeons, World world, BuffService buffs, CombatService combat, MonsterService monsters,
    Func<GameSession, int> lopeForm, Func<long> nextActorUid)
{
    private readonly GameLoop _loop = dungeons.Loop;

    /// <summary>The fight a staff is played in: the boss, whether the try it began in is still on, and how the boss is held.</summary>
    internal sealed record Fight(Attempt Attempt, MonsterUnit Boss, Func<bool> Live, Action<long> HoldUntil);

    private const string MovementStem = "S01_gve01_skill09_1";
    private const int StageMs = 52_000, StageAfterCastMs = 900; // m_fGfxTime; once her blink (0.47-0.63 s of show 60090) is over
    private const int FirstNotesMs = 5_633; // EffectData 6009023/6009024 m_fGfxTime: the opening swirl is over
    private const int NoteRoundMs = 15_000, NoteRounds = 3; // ChatConfig 4200003/4200004 _iTime
    private const int BlinkMs = 467, StaffTickMs = 300, RebuildGapMs = 1500, StageCamera = 57, StageCameraFadeMs = 1000;
    private const int CamLayerMaskVar = 10, ShowsEverything = 0, HidesScenery = 2;
    private const int MovementMusic = 301111701; // BgmEventConfig BGM_S1GVE_P1_Movement
    private const long ArenaMiddlePoint = 20, FirstNotePoint = 43, LastNotePoint = 57;
    private const int StageWon = 6009017, StageLost = 6009018; // fx_ylmartadivinely_victory_end / failure_end
    private static readonly int[] StageEffects = [6009001, 6009002, 6009003, 6009004, 6009007];

    private const float NoteTouchMeters = 4, NoteKnockMeters = 4; // (inferred)
    private const int NoteKnockEffect = 4339915; // the displacement of the raid trials' sweeps: 31112 moves nobody without one
    private const int NoteKnockAgainMs = 1000, NoteFadeMs = 500, PlayersPerExtraNote = 10; // (inferred)
    private const int NoteBlastBp = 3000; // (inferred) "heavy damage": 30 % of each player's maximum HP, once a round

    /// <summary>One colour of the movement: its two buffs, its form, its giant note, that note's ends and its prompt.</summary>
    private sealed record NoteColour(int Buff, int RingBuff, int Form, int Npc, int Taken, int Blast, int Prompt);

    private static readonly NoteColour RedNote = new(6000102, 6000601, 10, 6000016, 6009013, 6009015, 4200003);
    private static readonly NoteColour BlueNote = new(6000303, 6000701, 11, 6000017, 6009014, 6009016, 4200004);
    private static readonly NoteColour[] NoteColours = [RedNote, BlueNote];

    private sealed record GiantNote(SceneActorUnit Unit, NoteColour Colour);

    private sealed class StaffRun(Fight fight, int skill, long endMs)
    {
        public Fight Fight { get; } = fight;
        public Attempt Attempt => Fight.Attempt;
        public MonsterUnit Boss => Fight.Boss;
        public long EndMs { get; } = endMs;
        public int Skill { get; } = skill;
        public Dictionary<long, NoteColour> Colours { get; } = [];
        public List<GiantNote> Notes { get; } = [];
        public Dictionary<long, long> KnockedUntil { get; } = [];
        /// <summary>The scene entry (SceneGeneration) of each player who has the stage on screen.</summary>
        public ConcurrentDictionary<GameSession, long> Staged { get; } = [];
        public bool Raised { get; set; }
        public bool Lost { get; set; }
        public bool Over { get; set; }
    }

    /// <summary>Read from the players' own loops too (<see cref="FormOf"/>).</summary>
    private readonly ConcurrentDictionary<Attempt, StaffRun> _staffs = [];

    private static bool Live(StaffRun staff) => !staff.Over && staff.Fight.Live();

    /// <summary>The form (TransformConfig id) of the note the player is, 0 for none.</summary>
    internal int FormOf(GameSession s) => NoteOf(s)?.Form ?? 0;

    /// <summary>The note a player is in the staff that plays, by the buff it wears.</summary>
    private NoteColour? NoteOf(GameSession s) => s.Dead || DungeonService.Active(s) is not { } a || !_staffs.ContainsKey(a) ? null
        : NoteColours.FirstOrDefault(c => s.Buffs.Any(b => b.ConfigId == c.Buff));

    /// <summary>The movement's later work, on the loop of its room: it touches only the room's units and players, so no other
    /// map waits for it. A closed room has no loop any more, and its staff ends with it.</summary>
    private void Later(Attempt a, TimeSpan delay, Func<Task> work, string name)
    {
        if (a.Room.Closed) _staffs.TryRemove(a, out _);
        else _loop.ScheduleRuntime(a.Room.WorldScene, delay, work, name);
    }

    /// <summary>Still in the fight: one who left while the others were served belongs to another map's loop.</summary>
    private static bool Here(Attempt a, GameSession p) => p.Role != null && DungeonService.Active(p) == a;

    /// <summary>As soon as the boss is done with the row she plays, she starts her movement.</summary>
    internal void PlayWhenFree(Fight fight, int delayMs = 0) =>
        Later(fight.Attempt, TimeSpan.FromMilliseconds(delayMs), () =>
        {
            if (!fight.Live()) return Task.CompletedTask;
            if (fight.Boss.BusyUntilMs <= _loop.NowMs) return PlayAsync(fight);
            PlayWhenFree(fight, StaffTickMs);
            return Task.CompletedTask;
        }, "ilmata staff");

    /// <summary>Her show (60090) alone, without the row's own hit: (inferred) its damage is the notes' that explode. She is
    /// held, still and in her fight, as long as the stage lasts.</summary>
    private async Task PlayAsync(Fight fight)
    {
        var boss = fight.Boss;
        int skill = boss.Template.Skills?.Skills.FirstOrDefault(k => k.Logic.StartsWith(MovementStem, StringComparison.OrdinalIgnoreCase))?.Id ?? 0;
        if (SkillConfig.Get(dungeons.GameData, skill) is not { } row) return;
        long end = _loop.NowMs + (long)Paced(StageAfterCastMs + StageMs).TotalMilliseconds;
        var staff = new StaffRun(fight, skill, end);
        _staffs[fight.Attempt] = staff;
        long back = end + RebuildGapMs; // she does nothing while her viewers have no copy of her (RebuildBossAsync)
        fight.HoldUntil(back);
        boss.Invulnerable = true;
        boss.BusyUntilMs = Math.Max(boss.BusyUntilMs, back);
        boss.NextSwingMs = Math.Max(boss.NextSwingMs, back);
        StaffStep(staff, BlinkMs, () => ToMiddleAsync(staff));
        StaffStep(staff, StageAfterCastMs, () => RaiseStageAsync(staff));
        for (int round = 0; round < NoteRounds; round++) StaffStep(staff, FirstNotesMs + round * NoteRoundMs, () => NotesAsync(staff));
        StaffStep(staff, FirstNotesMs + NoteRounds * NoteRoundMs, () => BlastNotesAsync(staff));
        StaffStep(staff, StageAfterCastMs + StageMs, () => EndStaffAsync(staff));
        ScheduleStaffTick(staff);
        await combat.PlayBossShowAsync(boss, skill, (int)row.ActionTime);
    }

    private void StaffStep(StaffRun staff, int atMs, Func<Task> step) =>
        Later(staff.Attempt, Paced(atMs), () => Live(staff) ? step() : Task.CompletedTask, "ilmata staff");

    private void ScheduleStaffTick(StaffRun staff) =>
        Later(staff.Attempt, TimeSpan.FromMilliseconds(StaffTickMs), () => StaffTickAsync(staff), "ilmata staff");

    /// <summary>The stage is centred on her: she blinks to the arena's middle (Almagia's point 20) while her show hides her.</summary>
    private async Task ToMiddleAsync(StaffRun staff)
    {
        var a = staff.Attempt;
        if (dungeons.Catalog.ScenePoint(a.Plan.SceneEntry, ArenaMiddlePoint) is not { } middle) return;
        var boss = staff.Boss;
        boss.Moving = false;
        (boss.X, boss.Y, boss.Z, boss.Face) = (middle.X, middle.Y, middle.Z, middle.Face);
        await world.MoveUnitAsync(boss, new MovementChangeNtf
        {
            Uid = boss.Uid, TransType = MovementTransitionType.MoveTransForceTeleport, MovementInfo = boss.CurrentMovement(_loop.NowMs),
        });
    }

    private async Task RaiseStageAsync(StaffRun staff)
    {
        await world.ShowFromAfarAsync(staff.Boss); // every member sees her, so every member gets the stage
        staff.Raised = true;
        await KeepStagedAsync(staff);
    }

    /// <summary>Every living member has the stage and is a note: all at first, later one who came late, revived, or whose
    /// client built the scene again (<see cref="ResyncAsync"/>).</summary>
    private async Task KeepStagedAsync(StaffRun staff)
    {
        await ColourAsync(staff);
        foreach (var p in Fighters(staff.Attempt))
        {
            if (staff.Over || !Here(staff.Attempt, p) || staff.Staged.TryGetValue(p, out long entry) && entry == p.SceneGeneration) continue;
            staff.Staged[p] = p.SceneGeneration;
            await StageForAsync(staff, p);
        }
    }

    private async Task StageForAsync(StaffRun staff, GameSession p)
    {
        long scene = staff.Attempt.Plan.SceneEntry;
        await p.SendGameAsync(DungeonService.Event, Scenery(staff.Attempt, HidesScenery));
        foreach (int effect in StageEffects) await p.SendGameAsync(CombatService.SkillEffect, Effect(staff.Boss, effect));
        await p.SendGameAsync(DungeonService.Event, Invoke(scene, "SetMainCameraConfigId", StageCamera,
            (int)Math.Max(1, staff.EndMs - _loop.NowMs), StageCameraFadeMs));
        await p.SendGameAsync(DungeonService.Event, Invoke(scene, "PlayBGM", MovementMusic));
        // The others' forms: their appearance on this client does not carry them.
        foreach (var other in Fighters(staff.Attempt))
            if (other != p && other.Role is { } role && FormOf(other) is > 0 and var form)
                await p.SendGameAsync(CombatService.AoiAttrChange, FormChange(role.Id, form));
    }

    /// <summary>The form (TransformConfig id) each player's client was last told it wears.</summary>
    private readonly ConcurrentDictionary<GameSession, int> _forms = [];

    /// <summary>The form, a note's or the Lope's, comes and goes with its buff (BuffService.Changed: added, removed, expired,
    /// scene-cleared).</summary>
    internal async Task FormAsync(GameSession s)
    {
        int form = FormOf(s) is var note and > 0 ? note : lopeForm(s);
        if (s.Role is not { } role || form == _forms.GetValueOrDefault(s)) return;
        if (form > 0) _forms[s] = form;
        else _forms.TryRemove(s, out _);
        await combat.ToPlayerAndViewersAsync(s, CombatService.AoiAttrChange, FormChange(role.Id, form));
    }

    /// <summary>Players no longer in a dungeon (gone, or another role selected) are not kept.</summary>
    internal void ForgetGoneForms()
    {
        foreach (var s in _forms.Keys.Where(s => DungeonService.Active(s) == null).ToArray()) _forms.TryRemove(s, out _);
    }

    private static AOIAttrChange FormChange(long role, int form) => new()
    {
        EntityUuid = (ulong)role, Property = { new AoIProperty { Idx = AttributeId.TransformMark, Data = form } },
    };

    /// <summary>A reconnected client kept the level but lost its units, forms and effects (SceneService.Resync): it gets the stage
    /// again, or, once the movement is over, the scenery and music it may have missed.</summary>
    internal async Task ResyncAsync(Attempt a, GameSession s)
    {
        _forms.TryRemove(s, out _);
        await FormAsync(s);
        if (_staffs.TryGetValue(a, out var staff) && Live(staff))
        {
            staff.Staged.TryRemove(s, out _);
            return;
        }
        await s.SendGameAsync(DungeonService.Event, Scenery(a, ShowsEverything));
        await s.SendGameAsync(DungeonService.Event, Invoke(a.Plan.SceneEntry, "ResetBGM"));
    }

    private TimeSpan Paced(int ms) => dungeons.Raids.Paced(ms);

    private static GameSession[] Fighters(Attempt a) => [.. DungeonService.Present(a).Where(p => !p.Dead && !p.SceneLoading && p.Role != null)];

    /// <summary>(inferred) Everyone becomes a note, half of them each colour, at random; one who comes later takes the rarer.</summary>
    private async Task ColourAsync(StaffRun staff)
    {
        var a = staff.Attempt;
        long left = staff.EndMs - _loop.NowMs;
        var fighters = Fighters(a);
        Random.Shared.Shuffle(fighters);
        foreach (var p in fighters)
        {
            if (staff.Over || !Here(a, p) || p.Role is not { } role || left <= 0) continue;
            if (NoteOf(p) is { } worn) staff.Colours[role.Id] = worn;
            if (!staff.Colours.TryGetValue(role.Id, out var colour))
            {
                int red = staff.Colours.Values.Count(c => c == RedNote), blue = staff.Colours.Count - red;
                staff.Colours[role.Id] = colour = red == blue ? NoteColours[Random.Shared.Next(2)] : red < blue ? RedNote : BlueNote;
            }
            foreach (int buff in new[] { colour.Buff, colour.RingBuff })
                if (!staff.Over && Here(a, p) && !p.Buffs.Any(b => b.ConfigId == buff)) await buffs.AddAsync(p, buff, (int)left, role.Id);
            await FormAsync(p);
        }
    }

    /// <summary>A round: what the last one left explodes, then a giant note of each colour somebody wears (one more for
    /// every ten of that colour, inferred) lands on the scene's points, and each player is told of its own.</summary>
    private async Task NotesAsync(StaffRun staff)
    {
        var a = staff.Attempt;
        await BlastNotesAsync(staff);
        var points = Enumerable.Range((int)FirstNotePoint, (int)(LastNotePoint - FirstNotePoint) + 1)
            .Select(id => dungeons.Catalog.ScenePoint(a.Plan.SceneEntry, id)).OfType<MapPoint>().ToArray();
        Random.Shared.Shuffle(points);
        var free = new Queue<MapPoint>(points);
        foreach (var worn in Fighters(a).Select(NoteOf).OfType<NoteColour>().GroupBy(c => c).ToArray())
            for (int left = 1 + worn.Count() / PlayersPerExtraNote; left > 0 && free.TryDequeue(out var at); left--)
                await DropNoteAsync(staff, worn.Key, at);
        foreach (var p in Fighters(a))
            if (NoteOf(p) is { } mine)
                await p.SendGameAsync(ScriptedDungeonService.SystemBroadcast, new SystemBoardCastMsgNtf { Source = MsgSource.System, ChatId = mine.Prompt });
    }

    private async Task DropNoteAsync(StaffRun staff, NoteColour colour, MapPoint at)
    {
        var a = staff.Attempt;
        if (NPCConfig.Get(dungeons.GameData, colour.Npc) is not { } row || !Live(staff)) return;
        var unit = new SceneActorUnit
        {
            Uid = nextActorUid(), SceneEntry = a.Plan.SceneEntry, InstanceId = a.Room.Id, X = at.X, Y = at.Y, Z = at.Z, Face = at.Face,
            NpcId = colour.Npc, Point = 0, EntityType = (int)row.NPCType, Camp = row.Camp, Name = "", BornMs = _loop.NowMs,
        };
        if (!await dungeons.Instances.AddPropAsync(a.Room, unit)) return;
        if (staff.Over) // the movement ended while the note was placed
        {
            if (!a.Room.Closed) await dungeons.Instances.RemovePropAsync(a.Room, unit);
            return;
        }
        staff.Notes.Add(new GiantNote(unit, colour));
        await world.ShowFromAfarAsync(unit);
    }

    /// <summary>The countdown of the notes still on the field ended: they explode, and everyone takes the blow once. It shows a
    /// plain hit: the one picked from her show's range is 6009001, the 52 s stage itself, which every blow then left on the
    /// arena's floor (LC_DamageHelper plays the m_kActionDamge of the hit's showPoint).</summary>
    private async Task BlastNotesAsync(StaffRun staff)
    {
        var a = staff.Attempt;
        if (staff.Notes.Count == 0) return;
        staff.Lost = true;
        foreach (var note in staff.Notes.ToArray()) await RemoveNoteAsync(staff, note, note.Colour.Blast);
        if (SkillConfig.Get(dungeons.GameData, staff.Skill) is { } row)
            foreach (var p in Fighters(a))
                if (Live(staff) && Here(a, p)) // not after a fight that ended while an earlier one took the blow
                    await combat.MonsterSkillHitAsync(staff.Boss, row.Row, [p], staff.Boss.Uid, maxHpBasisPoints: NoteBlastBp,
                        showPoint: CombatService.DefaultHitEffect);
    }

    /// <summary>The note goes with its burst (EffectData 6009013-6009016, bound to it).</summary>
    private async Task RemoveNoteAsync(StaffRun staff, GiantNote note, int effect)
    {
        var a = staff.Attempt;
        if (!staff.Notes.Remove(note) || a.Room.Closed) return;
        await PlayAtAsync(note.Unit, effect);
        Later(a, TimeSpan.FromMilliseconds(NoteFadeMs),
            () => a.Room.Closed ? Task.CompletedTask : dungeons.Instances.RemovePropAsync(a.Room, note.Unit), "ilmata note");
    }

    private async Task StaffTickAsync(StaffRun staff)
    {
        if (staff.Over) return;
        try
        {
            if (Live(staff)) await StaffBeatAsync(staff);
            else await EndStaffAsync(staff); // a wipe or the fight's end
        }
        finally
        {
            if (!staff.Over) ScheduleStaffTick(staff);
        }
    }

    /// <summary>No blow falls for as long as the stage lasts: nobody leaves combat meanwhile, and she forgets nobody
    /// (MonsterService.UpdateHatred drops who has not hit her for 10 s), so her target's death does not end the fight.</summary>
    private async Task StaffBeatAsync(StaffRun staff)
    {
        if (staff.Raised) await KeepStagedAsync(staff);
        await combat.FightingAsync(staff.Boss);
        foreach (var p in Fighters(staff.Attempt))
        {
            if (!Here(staff.Attempt, p)) continue; // left while the others were served
            monsters.Engage(staff.Boss, p);
            await combat.FightingAsync(p);
            if (NoteOf(p) is { } colour) await TouchNotesAsync(staff, p, colour);
        }
    }

    /// <summary>A note of the player's colour is removed; one of the other colour knocks the player away.</summary>
    private async Task TouchNotesAsync(StaffRun staff, GameSession p, NoteColour colour)
    {
        if (p.Role is not { } role) return;
        var at = RaidTrialsService.WherePoint(p); // where it runs now, not its last report
        foreach (var note in staff.Notes.ToArray())
        {
            if (MonsterService.Distance(note.Unit.X, note.Unit.Z, at.X, at.Z) > NoteTouchMeters) continue;
            if (note.Colour == colour) await RemoveNoteAsync(staff, note, colour.Taken);
            else if (staff.KnockedUntil.GetValueOrDefault(role.Id) <= _loop.NowMs)
            {
                var (_, ms) = CombatService.MovementEffectById(dungeons.GameData, NoteKnockEffect);
                staff.KnockedUntil[role.Id] = _loop.NowMs + ms + NoteKnockAgainMs;
                await combat.Effects.KnockPlayerAsync(p, note.Unit.X, note.Unit.Z, NoteKnockMeters, staff.Skill, NoteKnockEffect, ms, at);
            }
        }
    }

    /// <summary>The stage comes down, at its end or with the fight: its result, the notes, the forms, the scenery, the
    /// camera and the music.</summary>
    private async Task EndStaffAsync(StaffRun staff)
    {
        var a = staff.Attempt;
        if (staff.Over) return;
        bool played = Live(staff);
        staff.Over = true;
        if (_staffs.TryGetValue(staff.Attempt, out var current) && current == staff) _staffs.TryRemove(staff.Attempt, out _);
        if (!played) staff.Boss.BusyUntilMs = staff.Boss.NextSwingMs = _loop.NowMs + RebuildGapMs; // cut short: the next try does not wait for it
        if (a.Room.Closed) return;
        foreach (var note in staff.Notes.ToArray()) await RemoveNoteAsync(staff, note, note.Colour.Taken);
        foreach (var p in DungeonService.Present(a))
        {
            if (!DungeonService.Present(a).Contains(p)) continue; // left while the others were served
            foreach (var buff in p.Buffs.Where(b => NoteColours.Any(c => b.ConfigId == c.Buff || b.ConfigId == c.RingBuff)).ToArray())
                if (DungeonService.Present(a).Contains(p)) await buffs.RemoveAsync(p, buff);
            if (DungeonService.Present(a).Contains(p)) await FormAsync(p);
        }
        await dungeons.BroadcastAsync(a, DungeonService.Event, Scenery(a, ShowsEverything));
        await dungeons.BroadcastAsync(a, DungeonService.Event, Invoke(a.Plan.SceneEntry, "ResetMainCameraConfigId"));
        await dungeons.BroadcastAsync(a, DungeonService.Event, Invoke(a.Plan.SceneEntry, "ResetBGM"));
        await RebuildBossAsync(staff, played);
    }

    /// <summary>Her viewers' clients build her anew: the stage bound to her goes at once, and so does the lifted pose of her
    /// show. The two halves are apart, since a removal and an addition together left her in it (FRO).</summary>
    private async Task RebuildBossAsync(StaffRun staff, bool played)
    {
        var a = staff.Attempt;
        var boss = staff.Boss;
        if (boss.Dead || !a.Room.Monsters.Contains(boss)) return;
        var viewers = await world.HideFromViewersAsync(boss);
        Later(a, TimeSpan.FromMilliseconds(RebuildGapMs), async () =>
        {
            if (a.Room.Closed) return;
            await world.ShowAgainAsync(boss, viewers);
            if (played) await PlayAtAsync(boss, staff.Lost ? StageLost : StageWon);
        }, "ilmata staff");
    }

    /// <summary>A Gfx effect (31119) bound to <paramref name="unit"/>, for all who see it.</summary>
    private Task PlayAtAsync(WorldUnit unit, int effect) => world.ToUnitViewersAsync(unit, CombatService.SkillEffect, Effect(unit, effect));

    private static SkillEffectDisplayNotify Effect(WorldUnit unit, int effect) => new()
    {
        SourceId = unit.Uid, MasterId = unit.Uid, TargetId = unit.Uid, EffectId = effect, EffectType = CombatService.DisplayGfx,
        TargetPos = new Vec3 { X = unit.X, Y = unit.Y, Z = unit.Z },
    };

    /// <summary>LC_DunGeon_Whale.OnDungeonVarChanged: var 10 picks what the main camera leaves out.</summary>
    private static DungeonEventNotify Scenery(Attempt a, long mask) => new()
    {
        DungeonEntry = a.Plan.SceneEntry, EventType = DungeonEventType.DungeonEventDungeonVarChange, StageNum = a.Wave + 1, LevelNum = 1,
        Vars = { new DungeonVar { VarId = CamLayerMaskVar, Vi64 = { mask } } },
    };

    private static DungeonEventNotify Invoke(long scene, string function, params int[] args) =>
        DungeonService.InvokeClientFunc(scene, function, [.. args.Select(v => new EventParams { IntParams = { v } })]);
}
