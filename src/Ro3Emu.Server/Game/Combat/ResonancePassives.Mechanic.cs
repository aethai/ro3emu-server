using System.Text.Json;
using Romsg;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>
/// The Mechanic's resonance rows past their skill forms (EmblemService.ResonanceModeBuffs): Melody Impact's Blade Marks and
/// Melody Burst's Crit Chance. Melody Vortex's, Melody Hurricane's and Melody Tidal Wave's radii and pulls are their mode rows
/// as the client has them (their _kRange and the pull the server gives those scripts), not the larger numbers of the texts.
/// </summary>
public sealed partial class ResonancePassives
{
    private const int AxeTornado = 16304;
    // BuffConfig "Season Axe Tornado Speed and ATK Boost Listener" 11630401, its _kLogicData the two Blade Marks: ATK Up 11630501
    // (1031 +200) and Accelerate 11630601 (1131 +400), each _iMaxStack 5, stack type 7.
    private const int BladeMarkListener = 11630401;
    private const int FirepowerLoaded = 1631501; // BuffConfig "Firepower Loaded", the Melody one (Vulcan Arm's and Flame Launcher's)
    private const string MelodyCannonEnhance = "ArmCannonProS1BD2"; // 16312 mode 4
    private const int TornadoEnhanceGroup = 16336; // BuffConfig 1633601: the landing's enhance of the next Axe Tornado

    private sealed class Mechanic
    {
        public long VulcanLoaded = -1; // the Firepower Loaded (its Guid) that Melody Vulcan triggered
        public long BoostedCast = -1; // the Melody Cannon - Enhance cast that had the Crit Chance at its first hit
    }

    private static readonly SessionSlot<Mechanic> MechanicsSlot = new(clearOnRoleReset: false);

    private readonly SessionMap<Mechanic> _mechanics = new(MechanicsSlot);

    /// <summary>The Mechanic's resonance rows on a resolved cast.</summary>
    private async Task MechanicAsync(GameSession s, SkillConfig cast, IReadOnlyList<MonsterUnit> processed, SkillHitInfo hit)
    {
        if (s.Role is not { } role) return;
        if (cast.SkillId is VulcanArm or FlameLauncher && LiveBuff(s, b => b.ConfigId == FirepowerLoaded) is { } loaded)
            _mechanics.GetOrCreateValue(s).VulcanLoaded = cast.SkillId == VulcanArm ? loaded.Guid : -1; // ClassLoops gave it before us
        if (!Holds(s, EmblemService.MelodyImpact)) return;
        // Armed while the landing's enhance of the next Axe Tornado lasts (a landing that hit nobody gives none).
        if (cast.SkillId == HighEnergyImpact && cast.ScriptLogic.StartsWith("AxeLeapAttack2", StringComparison.Ordinal)
            && LiveBuff(s, b => b.ConfigId / 100 == TornadoEnhanceGroup) is { } enhance)
            await _buffs.AddAsync(s, BladeMarkListener, (int)Math.Max(1, enhance.ExpireMs - _loop.NowMs), role.Id);
        else if (cast.SkillId == AxeTornado && cast.ScriptLogic.StartsWith("AxeTornadoPro", StringComparison.Ordinal)
            && LiveBuff(s, b => b.ConfigId == BladeMarkListener) is { } listener)
        {
            await _buffs.RemoveAsync(s, listener);
            await BladeMarksAsync(s, Struck(processed, hit).Count, role.Id);
        }
    }

    private const int FlameLauncher = 16315;

    private const int HighEnergyImpact = 16307;

    /// <summary>
    /// Melody Impact: "After casting [High-Energy Impact], the next [Axe Tornado-Enhance] increases your ATK by @{2}% and Movement
    /// Speed by @{3}% for every @{1} enemies hit. Stacks up to @{4} times and lasts @{5} sec." The landing arms the listener; the
    /// enhanced tornado's first hit counts its targets (its later ticks see the same ones) and gives a pile of each mark per @{1}.
    /// </summary>
    private async Task BladeMarksAsync(GameSession s, int struck, long sourceId)
    {
        if (BuffConfig.Get(_data, BladeMarkListener)?.LogicData is not { Length: > 0 } marks) return;
        int per = (int)Math.Max(1, Arg(EmblemService.MelodyImpact, 0)), most = (int)Math.Max(1, Arg(EmblemService.MelodyImpact, 3));
        int ms = (int)(Arg(EmblemService.MelodyImpact, 4) * 1000);
        for (int pile = 0; pile < Math.Min(most, struck / per); pile++)
            foreach (long mark in marks) await _buffs.AddAsync(s, (int)mark, ms, sourceId);
    }

    /// <summary>Melody Burst: "When [Melody Vulcan] triggers [Firepower Reload], [Melody Cannon - Enhance] Crit Chance increases by
    /// @{1}%." No row carries it as a tuple: while the Firepower Loaded that Melody Vulcan gave lasts (not Flame Launcher's), the
    /// enhanced Melody Cannon gets it, through all hits of the cast that spends the last pile (inferred; monsters only).</summary>
    private double MelodyBurstCrit(GameSession s, JsonElement row)
    {
        if (s.ResonanceSkills.Length == 0 || !Holds(s, EmblemService.MelodyBurst) || new SkillConfig(row).ScriptLogic != MelodyCannonEnhance
            || !_mechanics.TryGetValue(s, out var mechanic)) return 0;
        long cast = s.SkillCast?.Id ?? -1;
        if (LiveBuff(s, b => b.ConfigId == FirepowerLoaded && b.Guid == mechanic.VulcanLoaded) != null) mechanic.BoostedCast = cast;
        else if (cast < 0 || cast != mechanic.BoostedCast) return 0;
        return Arg(EmblemService.MelodyBurst, 0) / 100;
    }
}
