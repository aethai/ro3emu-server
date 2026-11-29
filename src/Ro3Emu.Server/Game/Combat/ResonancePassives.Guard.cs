using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Royal Guard's resonance rows that a moment switches on: Golden Moon Ring's Blood Cross under Over Brand, Brilliant
/// Nova's Earthshaker and Accented Assault's Enhanced Shield Press. Their switch buffs are the ones the client clears on
/// death and scene change (_iDeadClear, _iSceneClear 1); the rows' standing forms are in EmblemService.ResonanceModeBuffs.
/// </summary>
public sealed partial class ResonancePassives
{
    private const int FearlessCharge = 11624, ShieldPressGroup = 11608;
    private const int OverBrandGroup = 11601; // BuffConfig "Over Brand" 1160101-1160105: sets 11604 to mode 4
    private const int SwitchEnhanceBloodCross = 11163801; // sets 11604 to mode 5 (OverBrand2s1, _kBuff2 Slow 11165201)
    // Switch Earth Drive 11164701 sets 11624 to mode 2 (PinpointAttack3, "Earthshaker"); 11164801 to mode 3, the same with
    // _bMovement 1: "(While mounted on a Gryphon, you can Move while casting this skill.)"
    private const int SwitchEarthDrive = 11164701, SwitchEarthDriveMounted = 11164801;
    private const int SwitchShieldPress = 11164301; // sets 11608 to mode 1 (ShieldPresss1, "Enhanced Shield Press")
    private const int EarthshakerMode = 2, MountedEarthshakerMode = 3;
    private const int KingsGrace = 11612, KingsGraceOrbitResonance = 11161401; // its mode-1 _kBuff1 orbit

    private ActiveBuff? LiveBuff(GameSession s, Func<ActiveBuff, bool> match)
    {
        long now = _loop.NowMs;
        return s.Buffs.FirstOrDefault(b => b.ExpireMs > now && match(b));
    }

    /// <summary>The Royal Guard's resonance rows on a resolved cast.</summary>
    private async Task RoyalGuardAsync(GameSession s, SkillConfig cast)
    {
        if (s.Role is not { } role) return;
        if (cast.SkillId == KingsGrace && Holds(s, EmblemService.UnyieldingWill)) GraceEndHeal(s);
        else if (cast.SkillId == FearlessCharge && cast.Mode is EarthshakerMode or MountedEarthshakerMode)
        {
            foreach (var spent in s.Buffs.Where(b => b.ConfigId is SwitchEarthDrive or SwitchEarthDriveMounted).ToArray())
                await _buffs.RemoveAsync(s, spent);
        }
        // Brilliant Nova: "After using [Fearless Charge], if you are under [Over Brand], Activate the second-stage skill
        // [Earthshaker]." It stays ready while that Over Brand lasts (inferred).
        else if (cast.SkillId == FearlessCharge && Holds(s, EmblemService.BrilliantNova)
            && LiveBuff(s, b => b.ConfigId / 100 == OverBrandGroup) is { } overBrand)
            await _buffs.AddAsync(s, CareerSpecialService.RidesBattleMount(s) ? SwitchEarthDriveMounted : SwitchEarthDrive,
                (int)Math.Max(1, overBrand.ExpireMs - _loop.NowMs), role.Id);
        // Accented Assault: the enhanced Shield Press is one cast (inferred).
        else if (cast.SkillId == ShieldPressGroup && cast.Mode != 0)
            foreach (var spent in s.Buffs.Where(b => b.ConfigId == SwitchShieldPress).ToArray()) await _buffs.RemoveAsync(s, spent);
    }

    /// <summary>Unyielding Will: "When [King's Grace] ends, restores HP equal to damage taken during its duration * ${2}%." It
    /// ends with its orbit: the heal comes in the orbit's last moment, only while that same orbit is still on (not dispelled,
    /// not ended by death, not refreshed by a new cast).</summary>
    private void GraceEndHeal(GameSession s)
    {
        if (s.Role is not { } role || LiveBuff(s, b => b.ConfigId == KingsGraceOrbitResonance && b.SourceId == role.Id) is not { } orbit) return;
        double percent = Desc(EmblemService.UnyieldingWill, 1);
        long guid = orbit.Guid, ends = orbit.ExpireMs;
        Later(s, TimeSpan.FromMilliseconds(Math.Max(0, ends - _loop.NowMs - GraceEndLeadMs)), async () =>
        {
            if (!s.Buffs.Any(b => b.Guid == guid && b.ExpireMs == ends && b.ExpireMs > _loop.NowMs)) return;
            long amount = (long)(_combat.KingsGraceTaken(s) * percent / 100);
            if (amount > 0) await _combat.HealPlayerAsync(s, role, amount);
        }, "unyielding will");
    }

    private const int GraceEndLeadMs = 50;

    /// <summary>Accented Assault: "When [Powerful Shield Bash]'s [Shield Stance] reaches ${1} stacks, [Shield Press] becomes
    /// [Enhanced Shield Press]." The full meter turns into Ultra Shield Bash (BuffService.ShieldStanceFull); the Shield Press
    /// switch waits until it is cast, with no countdown on its slot (inferred).</summary>
    private async Task ShieldStanceFullAsync(GameSession s)
    {
        if (Holds(s, EmblemService.AccentedAssault) && s.Role is { } role) await _buffs.AddUntilSpentAsync(s, SwitchShieldPress, role.Id);
    }

    /// <summary>After any buff change: a switch whose resonance row is no longer held goes, and Golden Moon Ring's Blood
    /// Cross follows Over Brand.</summary>
    private async Task RoyalGuardBuffsChangedAsync(GameSession s)
    {
        if (!Holds(s, EmblemService.BrilliantNova) || !Holds(s, EmblemService.AccentedAssault))
            foreach (var orphan in s.Buffs.Where(b => (b.ConfigId is SwitchEarthDrive or SwitchEarthDriveMounted && !Holds(s, EmblemService.BrilliantNova))
                || (b.ConfigId == SwitchShieldPress && !Holds(s, EmblemService.AccentedAssault))).ToArray())
                await _buffs.RemoveAsync(s, orphan);
        await GoldenMoonRingAsync(s);
    }

    /// <summary>
    /// Golden Moon Ring: "While [Over Brand] is active, [Spear Formation - Blood Cross] inflicts Slow ... Cannot stack."
    /// Over Brand sets Blood Cross to mode 4; the row's form of it is mode 5 (+6%, its _kBuff2 the Slow 11165201). Switch
    /// Enhance Blood Cross is kept after Over Brand among the buffs, so its mode is the one that applies (the last set wins,
    /// SkillParameterRules.Mode), and goes with it.
    /// </summary>
    private async Task GoldenMoonRingAsync(GameSession s)
    {
        var enhanced = s.Buffs.FirstOrDefault(b => b.ConfigId == SwitchEnhanceBloodCross);
        var overBrand = Holds(s, EmblemService.GoldenMoonRing) ? LiveBuff(s, b => b.ConfigId / 100 == OverBrandGroup) : null;
        if (overBrand == null)
        {
            if (enhanced != null) await _buffs.RemoveAsync(s, enhanced);
            return;
        }
        if (enhanced != null && s.Buffs.IndexOf(enhanced) > s.Buffs.IndexOf(overBrand) && enhanced.ExpireMs >= overBrand.ExpireMs) return;
        if (s.Role is { } role) await _buffs.AddAsync(s, SwitchEnhanceBloodCross, (int)Math.Max(1, overBrand.ExpireMs - _loop.NowMs), role.Id);
    }
}
