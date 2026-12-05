using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Rune Knight's resonance rows that are not a skill mode: Sweep Attack's Dragon Transformation, Return of the Demon
/// King's Rift Impact reset, Beat Bounce's Note Mark and Double Volume's Furious Storm bonus. The zh_CN texts name one
/// state: "Dragon Form", "Dragon Transformation" (BuffConfig 1133001) are both 龙化, and "Sky-Rending Impact" is Rift
/// Impact (裂空冲击).
/// </summary>
public sealed partial class ResonancePassives
{
    private const int RiftImpact = 11301, CleavingSlash = 11302, WindPressureBlade = 11303, HundredSpears = 11310, SonicBurst = 11316;
    private const int DragonTransformation = 1133001; // BuffConfig "Dragon Transformation": sets 11302 to mode 1
    // BuffConfig "Reset Rift Impact CD": _iSync 1, its _kStartEffect fx_buff_dragonreturn2_s1 and start audio; no _iTime.
    private const int ResetRiftImpactCd = 1133401, ResetShownMs = 1000;
    // BuffConfig "Slashing Strike Floors" 1133301: _iMaxStack 5, _iStackType 6, no _iTime, so it lasts until spent.
    private const int SlashingStrikeFloorsBuff = 1133301, SlashingStrikeFloors = 5, FloorsShownMs = 86_400_000;
    private const int NoteMark = 1133901, NoteMarkGroup = 11339; // BuffConfig "Note Mark@{1}": _iLevel 1-5, one row a stack
    private const int UltimateSpearsMode = 1134503; // BuffConfig "Hundred Spear Mode@{1}": sets 11310 to mode 4 (UltimateSpears)
    private const int UltimateMode = 4;
    private const int DoubleVolumeBuff = 1134401; // BuffConfig: [11310, 29, 1, 11000], _kDescData 5 like Furious Storm's

    /// <summary>One Dragon Form's Return of the Demon King: whether it reset Rift Impact.</summary>
    private sealed class DragonForm
    {
        public bool Reset;
    }

    private static readonly SessionSlot<DragonForm> DragonFormsSlot = new(clearOnRoleReset: false);

    private readonly SessionMap<DragonForm> _dragonForms = new(DragonFormsSlot);

    /// <summary>The Rune Knight's resonance rows on a resolved cast.</summary>
    private async Task RuneKnightAsync(GameSession s, SkillConfig cast, IReadOnlyList<MonsterUnit> processed, SkillHitInfo hit)
    {
        switch ((int)cast.SkillId)
        {
            case WindPressureBlade when Holds(s, EmblemService.SweepAttack):
                await DragonFormAsync(s);
                break;
            case CleavingSlash when Holds(s, EmblemService.DemonKing) && Live(s, DragonTransformation):
                await DemonKingAsync(s, Struck(processed, hit).Count);
                break;
            case SonicBurst when Holds(s, EmblemService.BeatBounce):
                await NotesFromSonicBurstAsync(s);
                break;
            case HundredSpears when Holds(s, EmblemService.BeatBounce):
                await NotesFromSpearsAsync(s, cast, Struck(processed, hit).Count > 0);
                break;
        }
        if (cast.Buff1.Any(t => t is [BuffService.FuriousStorm, ..]) && Holds(s, EmblemService.DoubleVolume)) await DoubleVolumeAsync(s);
    }

    private bool Live(GameSession s, int buff) => s.Buffs.Any(b => b.ConfigId == buff && b.ExpireMs > _loop.NowMs);

    /// <summary>
    /// Sweep Attack: "For ${1} seconds after casting [Wind-Pressure Blade] or [Dragon Claw Strike], Enter the [Dragon
    /// Transformation] state: [Cleaving Slash] transforms into [Dragon Tail Sweep]". Both forms are 11303. A cast while
    /// in the state refreshes it and keeps its Return of the Demon King count (inferred).
    /// </summary>
    private async Task DragonFormAsync(GameSession s)
    {
        if (s.Role is not { } role) return;
        bool entering = !Live(s, DragonTransformation);
        await _buffs.AddAsync(s, DragonTransformation, (int)(Desc(EmblemService.SweepAttack, 0) * 1000), role.Id);
        if (entering) _dragonForms.AddOrUpdate(s, new DragonForm());
    }

    /// <summary>
    /// Return of the Demon King: "While in the [Dragon Form] state, each HIT on an enemy with [Cleaving Slash] has a Chance
    /// to reset [Sky-Rending Impact]'s cooldown. The Chance increases with each skill cast. This can only trigger once per
    /// [Dragon Form]." No row has the chance. Each Cleaving Slash in the form adds a Slashing Strike floor (BuffConfig
    /// 1133301, shown to the player) and each hit rolls a fifth per floor (inferred). The floors buff has no _iTime, so the
    /// floors carry over to the next Dragon Form and are spent by the reset (inferred). A hit rolls only while Rift Impact
    /// is cooling down, so the one reset of a form is never spent on a skill that is already ready (inferred).
    /// </summary>
    private async Task DemonKingAsync(GameSession s, int struck)
    {
        if (s.Role is not { } role || !_dragonForms.TryGetValue(s, out var form) || form.Reset) return;
        int floors = Math.Min(SlashingStrikeFloors, Floors(s) + 1);
        await _buffs.SetPileCountAsync(s, SlashingStrikeFloorsBuff, FloorsShownMs, role.Id, floors);
        if (!CoolingDown(s, RiftImpact)) return;
        long chance = 10000L * floors / SlashingStrikeFloors;
        for (int i = 0; i < struck && !form.Reset; i++) form.Reset = _combat.Rolls.Proc(10000) < chance;
        if (!form.Reset) return;
        foreach (var spent in s.Buffs.Where(b => b.ConfigId == SlashingStrikeFloorsBuff).ToArray()) await _buffs.RemoveAsync(s, spent);
        await CombatService.ResetCooldownAsync(s, RiftImpact);
        await _buffs.AddAsync(s, ResetRiftImpactCd, ResetShownMs, role.Id);
    }

    /// <summary>The Slashing Strike floors the player holds: the live floors buff's stacks.</summary>
    private int Floors(GameSession s) =>
        s.Buffs.FirstOrDefault(b => b.ConfigId == SlashingStrikeFloorsBuff && b.ExpireMs > _loop.NowMs)?.PileCount ?? 0;

    /// <summary>Whether a skill group has a running cooldown, in any of its modes (what ResetCooldownAsync clears).</summary>
    private static bool CoolingDown(GameSession s, int group)
    {
        long now = s.NowMs;
        return (s.Combat.SkillCds.TryGetValue(group, out long end) && end > now)
            || s.Combat.SkillModeCds.Any(c => c.Key.Group == group && c.Value > now);
    }

    /// <summary>Beat Bounce: "After using [Sonic Burst], you gain Musical Note for ${1} seconds." A new Note Mark starts at
    /// one stack, and a waiting Ultimate Hundred Spear is gone with the old one (inferred).</summary>
    private async Task NotesFromSonicBurstAsync(GameSession s)
    {
        if (s.Role is not { } role) return;
        foreach (var mode in s.Buffs.Where(b => b.ConfigId == UltimateSpearsMode).ToArray()) await _buffs.RemoveAsync(s, mode);
        await _buffs.AddAsync(s, NoteMark, (int)(Desc(EmblemService.BeatBounce, 0) * 1000), role.Id);
    }

    /// <summary>
    /// Beat Bounce: "When [Hundred Spear - Enhance] hits, it adds ${2} stacks of Musical Note and refreshes the duration.
    /// Upon reaching ${3} stacks, your next [Hundred Spear - Enhance] becomes [Ultimate Hundred Spear] ... its percentage
    /// damage multiplier increases by ${4}%." Enhance is 11310 modes 1 and 3; a stack is the Note Mark row of that level;
    /// at the last, Hundred Spear Mode 1134503 sets mode 4, whose rows carry the +850%. Casting it spends both.
    /// </summary>
    private async Task NotesFromSpearsAsync(GameSession s, SkillConfig cast, bool struck)
    {
        if (s.Role is not { } role) return;
        if (cast.Mode == UltimateMode)
        {
            foreach (var spent in s.Buffs.Where(b => b.ConfigId == UltimateSpearsMode || b.ConfigId / 100 == NoteMarkGroup).ToArray())
                await _buffs.RemoveAsync(s, spent);
            return;
        }
        long now = _loop.NowMs;
        if (cast.Mode is not (1 or 3) || !struck || s.Buffs.FirstOrDefault(b => b.ConfigId / 100 == NoteMarkGroup && b.ExpireMs > now) is not { } note) return;
        int most = (int)Math.Max(1, Desc(EmblemService.BeatBounce, 2));
        int level = Math.Min(most, note.ConfigId - NoteMark + 1 + (int)Math.Max(1, Desc(EmblemService.BeatBounce, 1)));
        int ms = (int)(Desc(EmblemService.BeatBounce, 0) * 1000);
        if (BuffConfig.Get(_data, NoteMark + level - 1) is null) return;
        await _buffs.AddAsync(s, NoteMark + level - 1, ms, role.Id);
        // The last charge may have ended the storm at cast start: no Ultimate it could not pay for.
        if (level >= most && Live(s, BuffService.FuriousStorm)) await _buffs.AddAsync(s, UltimateSpearsMode, ms, role.Id);
    }

    /// <summary>Double Volume: "After triggering [Furious Storm], the percentage damage multiplier of [Hundred Spear -
    /// Enhance] increases by ${1}%." BuffConfig 1134401 is that bonus on 11310; it lasts as long as the storm.</summary>
    private async Task DoubleVolumeAsync(GameSession s)
    {
        if (s.Role is not { } role || s.Buffs.FirstOrDefault(b => b.ConfigId == BuffService.FuriousStorm && b.ExpireMs > _loop.NowMs) is not { } storm) return;
        await _buffs.AddAsync(s, DoubleVolumeBuff, (int)Math.Max(1, storm.ExpireMs - _loop.NowMs), role.Id);
    }

    /// <summary>After any buff change: Double Volume and a waiting Ultimate Hundred Spear end with the Furious Storm that
    /// pays for them (its charges, scene change or time) or with their resonance row, and the Ultimate with its Note Mark.
    /// It runs before the skills are republished, so they never show a form that has ended.</summary>
    private async Task RuneKnightBuffsChangedAsync(GameSession s)
    {
        if (!s.Buffs.Any(b => b.ConfigId is DoubleVolumeBuff or UltimateSpearsMode)) return;
        long now = _loop.NowMs;
        bool storm = Live(s, BuffService.FuriousStorm), notes = s.Buffs.Any(b => b.ConfigId / 100 == NoteMarkGroup && b.ExpireMs > now);
        bool volume = storm && Holds(s, EmblemService.DoubleVolume), ultimate = storm && notes && Holds(s, EmblemService.BeatBounce);
        var gone = s.Buffs.Where(b => (b.ConfigId == DoubleVolumeBuff && !volume) || (b.ConfigId == UltimateSpearsMode && !ultimate)).ToArray();
        foreach (var buff in gone) await _buffs.RemoveAsync(s, buff);
    }
}
