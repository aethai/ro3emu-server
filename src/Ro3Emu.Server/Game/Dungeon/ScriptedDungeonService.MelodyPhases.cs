using System.Collections.Concurrent;
using Ro3Emu.Server.Maps;

using Attempt = Ro3Emu.Server.Game.DungeonService.Attempt;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Temple of Melody's script, led by the boss's health. (inferred) Every threshold, what happens at it and how long
/// the boss holds there come from a recording of an Easy run (the bar's own numbers, 189,077,328 HP); the rows it plays
/// are the stage's own (BossSkillSets.IlmataScriptStems), each in the stage's version where it has one.
/// <list type="bullet">
/// <item>90 %: the boss holds 35 s. ChatConfig 4200001 "Use Lope to avoid damage from the ripples on the ground.", the
/// Lope window, and Harp Performance (S01_gve01_skill08_1, 30.3 s of rings).</item>
/// <item>70 %: 4200005 "Watch out for the spirits' attacks.", the Shadows, and Almagia's Kun Water Wall
/// (S01_gve01kun_skill03_1) from the throne across the arena, with the Lope button while it comes (its handbook text; the
/// recording was not checked for the button).</item>
/// <item>48.3 %: the boss holds 55 s while Almagia plays Kun Water Vortex (S01_gve01kun_skill04_1, its rows one after
/// the other, 28.5 s each).</item>
/// <item>37 %, 20 % and 4 %: 4200002 "Ilmatar's Shadow will appear at the edge. Defeat it quickly!" and the Shadows.</item>
/// <item>30 %: the boss holds 55 s and plays Opening Movement once (S01_gve01_skill09_1): the musical staff
/// (<see cref="MelodyStaffService"/>).</item>
/// <item>15 %: the boss holds 33 s: the Lope window and Harp Performance's second row (S01_gve01_skill08_2), without
/// the prompt (none shows at 15 % in the recording).</item>
/// </list>
/// A hold is the boss's guard (<see cref="MonsterUnit.GuardHp"/>): no hit takes it past the threshold, and it takes no
/// damage until the hold ends. A threshold without a hold passes with the hit that crosses it.
/// </summary>
public sealed partial class ScriptedDungeonService
{
    private enum MelodyStep { Harp, WaterWall, Vortex, Shadows, Movement, LastHarp }

    /// <summary>(inferred, the recording) Each threshold in basis points of max HP, its step and the boss's hold.</summary>
    private static readonly (int HpBp, MelodyStep Step, int HoldMs)[] MelodyThresholds =
    [
        (9000, MelodyStep.Harp, 35_000), (7000, MelodyStep.WaterWall, 0), (4830, MelodyStep.Vortex, 55_000),
        (3700, MelodyStep.Shadows, 0), (3000, MelodyStep.Movement, 55_000), (2000, MelodyStep.Shadows, 0),
        (1500, MelodyStep.LastHarp, 33_000), (400, MelodyStep.Shadows, 0),
    ];

    private const string HarpStem = "S01_gve01_skill08_1", LastHarpStem = "S01_gve01_skill08_2";
    private const string WaterWallStem = MelodyBulletsService.WaterWallStem, VortexStem = MelodyBulletsService.VortexStem;

    /// <summary>(inferred) How long before the water walls leave the throne the Lope button comes.</summary>
    private const int WallLopeLeadMs = 2000;

    /// <summary>How often the script looks at the boss, and retries a cast the boss or Almagia is too busy for.</summary>
    private const int MelodyTickMs = 500;

    /// <summary>(inferred, the recording) From the pull to the berserk bar: see SyncMelodyBarAsync.</summary>
    private const int MelodyBerserkMs = 15 * 60_000;

    /// <summary>One Temple of Melody fight: the next threshold and the hold in progress.</summary>
    private sealed class MelodyRun(int fight, MonsterUnit boss)
    {
        public int Fight { get; } = fight;
        public MonsterUnit Boss { get; } = boss;
        public int Next { get; set; }
        public long HoldUntilMs { get; set; }
        /// <summary>When the hold in progress began.</summary>
        public long HoldFromMs { get; set; }
        /// <summary>Bumped when the boss goes home whole: casts and holds of the earlier try do nothing.</summary>
        public int Serial { get; set; }
        /// <summary>The bar's lock while the boss holds, and its berserk countdown from the pull.</summary>
        public BossBarMarks Bar { get; } = new(boss);
    }

    private readonly ConcurrentDictionary<Attempt, MelodyRun> _melodyRuns = [];

    /// <summary>The boss is out: the script watches its health.</summary>
    internal Task BeginMelodyAsync(Attempt a)
    {
        int fight = a.FightGeneration;
        if (MelodyUnits(a).Length == 0 || !MelodyLive(a, fight) || a.StartMs == 0 || Boss(a) is not { } boss) return Task.CompletedTask;
        var run = new MelodyRun(fight, boss);
        _melodyRuns[a] = run;
        boss.GuardHp = NextHold(run);
        ScheduleMelodyTick(a, run);
        return Task.CompletedTask;
    }

    private void ScheduleMelodyTick(Attempt a, MelodyRun run) =>
        InRoomLater(a, TimeSpan.FromMilliseconds(MelodyTickMs), () => MelodyTickAsync(a, run), "ilmata melody");

    private async Task MelodyTickAsync(Attempt a, MelodyRun run)
    {
        if (!MelodyRunLive(a, run))
        {
            _melodyRuns.TryRemove(new(a, run));
            return;
        }
        try
        {
            await MelodyBeatAsync(a, run);
            if (MelodyRunLive(a, run)) await SyncMelodyBarAsync(run);
        }
        finally
        {
            if (MelodyRunLive(a, run)) ScheduleMelodyTick(a, run);
            else _melodyRuns.TryRemove(new(a, run)); // ended during the beat
        }
    }

    private bool MelodyRunLive(Attempt a, MelodyRun run) =>
        _melodyRuns.TryGetValue(a, out var current) && current == run && MelodyLive(a, run.Fight) && !run.Boss.Dead;

    /// <summary>A hold that ran out lets the boss go; every threshold its health reached plays, in order, up to a hold.</summary>
    private async Task MelodyBeatAsync(Attempt a, MelodyRun run)
    {
        var boss = run.Boss;
        if (boss.Target == null && boss.Hp >= boss.Template.MaxHp && (run.Next > 0 || run.HoldUntilMs > 0))
        {
            RestartMelody(run);
            await CloseLopeWindowAsync(a);
            run.Bar.StopCountdown(); // the next pull starts its own
            return;
        }
        if (run.HoldUntilMs > 0)
        {
            if (_loop.NowMs < run.HoldUntilMs) return;
            run.HoldUntilMs = 0;
            boss.Invulnerable = false;
            boss.GuardHp = NextHold(run);
        }
        while (run.Next < MelodyThresholds.Length && run.HoldUntilMs == 0 && boss.Hp <= HpAt(boss, MelodyThresholds[run.Next].HpBp))
        {
            var (bp, step, hold) = MelodyThresholds[run.Next++];
            if (hold > 0 && boss.Invulnerable) Hold(run, HpAt(boss, bp), hold);
            else boss.GuardHp = NextHold(run); // a threshold passed without a hold: the guard moves on to the next
            await PlayMelodyStepAsync(a, run, step, hold);
        }
    }

    /// <summary>(inferred) The guard stopped the boss: it holds at the threshold itself (the recording's bar stays at
    /// exactly 90.0 %), whatever the hit that crossed it took. Health set below a hold some other way (a GM) is not held.</summary>
    private void Hold(MelodyRun run, long hp, int ms)
    {
        var boss = run.Boss;
        if (boss.Hp < hp)
        {
            boss.Hp = hp;
            _monsters.SendHealth(boss);
        }
        run.HoldFromMs = _loop.NowMs;
        run.HoldUntilMs = _loop.NowMs + (long)Paced(ms).TotalMilliseconds;
    }

    /// <summary>(inferred) A wipe sends the boss home whole (MonsterService heals it): the script starts over.</summary>
    private static void RestartMelody(MelodyRun run)
    {
        run.Serial++;
        run.Next = 0;
        run.HoldUntilMs = 0;
        run.Boss.Invulnerable = false;
        run.Boss.GuardHp = NextHold(run);
    }

    /// <summary>The health of the next threshold with a hold, or 0 when none is left.</summary>
    private static long NextHold(MelodyRun run)
    {
        for (int i = run.Next; i < MelodyThresholds.Length; i++)
            if (MelodyThresholds[i].HoldMs > 0) return HpAt(run.Boss, MelodyThresholds[i].HpBp);
        return 0;
    }

    /// <summary>
    /// (inferred, the recording) The berserk countdown starts with the pull and runs 15 minutes: the second pull starts at
    /// 08:25 and the bar turns red at 23:27. What the berserk does to the boss besides its bar is in neither the client nor
    /// the recording (the boss died 20 s later), so the boss itself does not change.
    /// </summary>
    private Task SyncMelodyBarAsync(MelodyRun run)
    {
        var boss = run.Boss;
        if (run.Bar.BerserkAtMs == 0 && (boss.Target != null || boss.Hp < boss.Template.MaxHp))
            run.Bar.StartCountdown(_loop.NowMs, _clock.GetUtcNow(), Paced(MelodyBerserkMs));
        return run.Bar.SyncAsync(_world, _loop.NowMs, locked: run.HoldUntilMs > 0);
    }

    private static long HpAt(MonsterUnit boss, int bp) => Math.Max(1, boss.Template.MaxHp * bp / 10000);

    private async Task PlayMelodyStepAsync(Attempt a, MelodyRun run, MelodyStep step, int hold)
    {
        int fight = run.Fight;
        switch (step)
        {
            case MelodyStep.Harp or MelodyStep.LastHarp:
                if (step == MelodyStep.Harp) await SayAsync(a, ChatLopeRipples);
                await LopeWindowAsync(a, fight, Paced(hold));
                CastInTurn(a, run, run.Boss, step == MelodyStep.Harp ? HarpStem : LastHarpStem, onCast: () => HarpStartedAsync(a, run));
                break;
            case MelodyStep.WaterWall:
                await SayAsync(a, ChatSpirits);
                await ShadowsAsync(a, fight);
                foreach (var almagia in await AlmagiaAsync(a, fight, stay: null)) CastInTurn(a, run, almagia, WaterWallStem, gone: true, onCast: () => LopeForWallsAsync(a, run, almagia));
                break;
            case MelodyStep.Vortex:
                foreach (var almagia in await AlmagiaAsync(a, fight, stay: null)) CastInTurn(a, run, almagia, VortexStem, gone: true);
                break;
            case MelodyStep.Movement:
                PlayStaff(a, run);
                break;
            case MelodyStep.Shadows:
                await SayAsync(a, ChatShadow);
                await ShadowsAsync(a, fight);
                break;
        }
    }

    private void PlayStaff(Attempt a, MelodyRun run)
    {
        int serial = run.Serial;
        _staff.PlayWhenFree(new MelodyStaffService.Fight(a, run.Boss, () => serial == run.Serial && MelodyRunLive(a, run),
            until => run.HoldUntilMs = Math.Max(run.HoldUntilMs, until)));
    }

    private MelodyBulletsService _bullets = null!;

    /// <summary>"While the melody is playing, players' skill wheels are replaced with a single Lope button" (handbook
    /// 12110100002): (inferred) from shortly before the walls leave until they are across.</summary>
    private Task LopeForWallsAsync(Attempt a, MelodyRun run, MonsterUnit almagia)
    {
        int serial = run.Serial;
        long cast = almagia.BossSkills?.CastSerial ?? 0;
        InRoomLater(a, Paced(MelodyBulletsService.WallBlowMs - WallLopeLeadMs), () =>
            serial == run.Serial && MelodyRunLive(a, run) && _combat.Effects.BossCastCurrent(almagia, cast)
                ? OpenLopeWindowAsync(a, (int)Paced(WallLopeLeadMs + MelodyBulletsService.WallSwimMs).TotalMilliseconds)
                : Task.CompletedTask, "ilmata lope window");
        return Task.CompletedTask;
    }

    /// <summary>The boss or the Almagia of a Temple of Melody fight casts a row whose blow is what it sends out.</summary>
    private bool SendsBullets(MonsterUnit boss, BossSkill skill)
    {
        if (_melodyRuns.FirstOrDefault(r => r.Value.Boss == boss
            || r.Key.Room.WorldScene == boss.WorldScene && r.Key.ScriptSpawned.Contains(boss.Uid)) is not { Key: { } a, Value: { } run }) return false;
        int serial = run.Serial;
        return _bullets.Play(a, boss, run.Boss, skill, () => serial == run.Serial && MelodyRunLive(a, run));
    }

    /// <summary>The Shadows at the arena's edge points; one still standing from an earlier threshold is not doubled.</summary>
    private async Task ShadowsAsync(Attempt a, int fight)
    {
        foreach (var (npc, point, hidden) in MelodyUnits(a))
            if (MelodyLive(a, fight) && !hidden && !Standing(a, npc, point)) await SpawnMelodyUnitAsync(a, fight, npc, point);
    }

    /// <summary>The unit casts its rows of <paramref name="stem"/> one after the other, each as soon as it is free; a
    /// unit that is <paramref name="gone"/> leaves once the last one is played (or the fight ends).</summary>
    private void CastInTurn(Attempt a, MelodyRun run, MonsterUnit unit, string stem, bool gone = false, Func<Task>? onCast = null)
    {
        var rows = unit.Template.Skills?.Skills.Where(k => k.Logic.StartsWith(stem, StringComparison.OrdinalIgnoreCase)).Select(k => k.Id).ToArray() ?? [];
        var casts = new MelodyCasts(a, run, run.Serial, unit, rows, gone, onCast);
        if (gone) _almagiaOwner[unit] = casts; // the latest threshold to bring this Almagia sends it away
        CastNext(casts, 0, 0);
    }

    /// <summary>Which turn of casts sends each script Almagia away: one an earlier threshold brought stays for a later one.</summary>
    private readonly ConcurrentDictionary<MonsterUnit, MelodyCasts> _almagiaOwner = [];

    private sealed record MelodyCasts(Attempt A, MelodyRun Run, int Serial, MonsterUnit Unit, int[] Rows, bool Gone, Func<Task>? OnCast);

    /// <summary>One look every tick: the next row as soon as the unit is free (a busy unit refuses it), and a unit that
    /// goes leaves when its last row is over, or at once when the try it belongs to is over.</summary>
    private void CastNext(MelodyCasts c, int index, int delayMs)
    {
        if (c.A.Room.Closed) _almagiaOwner.TryRemove(new(c.Unit, c));
        InRoomLater(c.A, TimeSpan.FromMilliseconds(delayMs), async () =>
        {
            var (a, run, unit) = (c.A, c.Run, c.Unit);
            bool here = !a.Room.Closed && a.Room.Monsters.Contains(unit), live = run.Serial == c.Serial && MelodyRunLive(a, run) && !unit.Dead;
            if (!here || !live || index >= c.Rows.Length && unit.BusyUntilMs <= _loop.NowMs)
            {
                bool owner = c.Gone && _almagiaOwner.TryRemove(new(unit, c));
                if (owner && here) await _instances.RemoveMonsterAsync(a.Room, unit);
                return;
            }
            bool cast = index < c.Rows.Length && Present(a).Where(s => !s.Dead && !s.SceneLoading && s.Role != null)
                .MinBy(s => MonsterService.Distance(s.Position.X, s.Position.Z, unit.X, unit.Z)) is { } target
                && _monsters.CastBossSkillNow(unit, target, c.Rows[index]);
            if (cast && c.OnCast != null) await c.OnCast();
            CastNext(c, cast ? index + 1 : index, MelodyTickMs);
        }, "ilmata melody cast");
    }

    /// <summary>(inferred) Harp Performance started late (the boss was busy with another row at the threshold): the hold
    /// and the Lope window last that much longer, so its rings still fall inside them and can be jumped.</summary>
    private async Task HarpStartedAsync(Attempt a, MelodyRun run)
    {
        long late = _loop.NowMs - run.HoldFromMs;
        if (run.HoldUntilMs == 0 || late <= MelodyTickMs) return;
        run.HoldUntilMs += late;
        run.HoldFromMs = _loop.NowMs; // once
        await OpenLopeWindowAsync(a, (int)(run.HoldUntilMs - _loop.NowMs));
    }

    /// <summary>The boss of a Temple of Melody fight is playing Harp Performance (either row): its rings are jumped.</summary>
    private bool HarpPlaying(Attempt a, MonsterUnit caster) =>
        _melodyRuns.TryGetValue(a, out var run) && run.Boss == caster && caster.BossSkills is { ActiveSkill: var skill } rt
        && rt.ActiveEndMs > _loop.NowMs && rt.Book.Skills.Any(k => k.Id == skill && k.Logic.StartsWith("S01_gve01_skill08_", StringComparison.OrdinalIgnoreCase));
}
