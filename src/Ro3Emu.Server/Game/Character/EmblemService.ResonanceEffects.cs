using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// What a held Soul Echo resonance row (SkillInUse, op 6) does in combat. The rows carry only a description
/// (SkillConfig._iDescription with _kDescData); the client ships the skill forms they describe as mode rows of the
/// skills they name and the hidden BuffConfig rows that switch to them (_kSkillAttributeList type 15). Which switch
/// belongs to which resonance row is not linked in config: each pair below is matched by the mode row carrying the
/// description's numbers (inferred). The behaviours that are not a mode or a skill tuple are in ResonancePassives.
/// </summary>
public sealed partial class EmblemService
{
    // SkillConfig._iID of the resonance rows, named by SkillConfig._iName.
    internal const int PixelThrust = 11130501, ElectroRock = 11130701, GuardiansMight = 11164501,
        ElementalEnsemble = 11230501, MixedAccompaniment = 11230701, CoordinatedHunt = 11336401, RhythmicWarg = 11336601,
        Organum = 11431001, Baptism = 11431401, Encore = 11533001, FreestyleRap = 11533101, MelodyCannon = 11631201,
        MelodyVulcan = 11631401, AbsoluteDefense = 11164701, Consonance = 11430101, Rhythm = 11430401, Psalm = 11430601,
        Chorus = 11430801, Murmur = 11431201, SacredMusicIncarnate = 11431601, DragonsDescent = 11130101, HalfDragonForm = 11130201,
        SweepAttack = 11130301, DemonKing = 11130401, BeatBounce = 11130601, DoubleVolume = 11130801, MoonlitEcho = 11164101,
        RadiantBloom = 11164201, GoldenMoonRing = 11164301, BrilliantNova = 11164401, UnyieldingWill = 11164601, AccentedAssault = 11164801,
        VoiceOfTheSoul = 11230101, ResonanceFocus = 11230201, NeonSpotlight = 11230301, FinaleImpact = 11230401, PrismaticMeteor = 11230601,
        DiscoAccent = 11230801, RhythmicArrow = 11336001, InfiniteRhapsody = 11336101, GaleBeat = 11336201, CelestialSymphony = 11336301,
        WolfPackDisco = 11336501, DanceMove = 11336701, RockStep = 11531601, DJReverb = 11532001, ThomasFlare = 11531901,
        GraffitiMastery = 11531801, TripleRhyme = 11532801, HipHop = 11532901, MelodyImpact = 11631601, MelodyVortex = 11631701,
        MelodyHurricane = 11631801, MelodyTidalWave = 11631901, MelodyBombardment = 11631301, MelodyBurst = 11631501;

    /// <summary>Resonance row -> the BuffConfig rows whose skill tuples apply while it is held.</summary>
    private static readonly Dictionary<int, int[]> ResonanceModeBuffs = new()
    {
        // "[Phantom Thrust]'s percentage damage multiplier increases by ${1}% ... within ${2} seconds of being HIT":
        // 1133501 sets 11308 to mode 1, whose rows add +15000 to _kDamageParam1 and put Target Mark 1133601 for 10000 ms.
        [PixelThrust] = [1133501],
        // "When casting [Rift Impact], Transfigure into an electronic dragon, increasing the percentage damage multiplier by
        // ${1}% and inflicting [Stun] ... for ${2} seconds": Dragon Knight: Fire Mark 1132601 sets 11301 to mode 1, whose rows
        // add 5000 to _kDamageParam1 and a 1500 ms Stun.
        [DragonsDescent] = [1132601],
        // "[Wind-Pressure Blade] becomes [Dragon Claw Slam] ... gains an Extra ${1}%": Dragon Knight: Fire Mark 1132701 sets
        // 11303 to mode 1, whose _kBuff1 1132801-1132805 give +40%..+60% where mode 0's 1130301-1130305 give +15%..+35%.
        [HalfDragonForm] = [1132701],
        // "[Shield Block]'s DEF and MDEF bonuses increase by ${1}%": Shield Casting Passive 11164101 sets 11638 to mode 3, whose
        // block grants DMG Reduction 11165801 (+100% DEF/MDEF where 1164501 gives +50%) and Parry 11165501 (CombatService.ShieldBlock).
        [AbsoluteDefense] = [11164101],
        // The Royal Guard's standing forms are the switch buffs the client never clears (_iDeadClear and _iSceneClear 0).
        // "[Spear Formation - Crescent Moon] causes 1 Extra pull, increases each hit's percentage damage multiplier by ${2}%,
        // and changes the duration of the applied [Over Brand] to ${1} sec.": Switch Moon Slasher 11164501 sets 11628 to mode 1
        // (+1000 on each hit, a fourth attack point in show 111627, _kBuff1 Over Brand 6000 ms where mode 0 has 3000).
        [MoonlitEcho] = [11164501],
        // "[Twilight Light] damage multiplier increases by ${1}% and applies [Over Brand] for an Extra ${2} sec.": Switch
        // Twilight Light 11163601 sets 11607 to mode 1 (+6000, _kBuff1 Over Brand 4000 ms).
        [RadiantBloom] = [11163601],
        // "[Spear Formation - Blood Cross]'s percentage damage multiplier increases by ${1}%": Switch (Enhance) Blood Cross
        // 11163701 sets 11604 to mode 2 (+400); its Over Brand form is ResonancePassives.GoldenMoonRingAsync.
        [GoldenMoonRing] = [11163701],
        // Brilliant Nova's Fearless Charge: Switch Earth Drive 11164901 sets 11624 to mode 1 (show 111624, no _iPubCD), the form
        // the second stage follows (inferred); Earthshaker itself is ResonancePassives.RoyalGuardAsync.
        [BrilliantNova] = [11164901],
        // "[King's Grace] increases the percentage of damage shared with allies by ${1}% and grants you a Shield equal to Max HP
        // * ${3}%": Switch King's Grace 11163901 sets 11612 to mode 1 (its ${1} 70 where mode 0 has 50, _kBuff1 Shield 11163401).
        [UnyieldingWill] = [11163901],
        // "[Reflect Damage] range increases to ${1} meters, ... coefficient increases by ${4}%, and HIT applies Slow":
        // Switch Thorn 11163201 sets 11618 to mode 1 (_kRange 700, 1.5x _kDamageParam1, _kBuff2 slow 11163101).
        [GuardiansMight] = [11163201],
        // "Increases the skill multiplier of each hit of [Tetra Vortex] by ${1}%": Switch Vortex 1234201 sets 12316 and its
        // Reading copy 12326 to mode 1 (+5000 on each of the four hits).
        [MixedAccompaniment] = [1234201],
        // The Warlock's: "Replaces [Soul Expansion] with [Voice of the Soul], increasing each Musical Note's skill multiplier by
        // ${1}%": Switch Soul Burst 1234901 sets 12302 and its Reading copy 12328 to mode 1 (+500 on each note); the ricochet is
        // ResonancePassives.RicochetAsync.
        [VoiceOfTheSoul] = [1234901],
        // "Replaces [White Imprison] with [Resonance Focus], increasing the duration of [Immobilize] by ${1}%": Switch White
        // Imprison 1234701 sets 12303 to mode 1 (Immobilize 3000 ms where mode 0 has 2000, its mark 1235501); the burst is
        // ResonancePassives.ResonanceFocusAsync.
        [ResonanceFocus] = [1234701],
        // "[Psychic Astral Body] is replaced with [Neon Spotlight], acquisition efficiency increases by ${1}%, and ST damage becomes
        // circular AoE damage within a ${2}-meter radius": Switch Psychic Orb 1235201 sets 12343 to mode 1 (a body every 1.1 s where
        // mode 0 takes 1.5) and 12345 to mode 1 (Singularity1, _kRange [300, 1], _iTargetMax 5; PassiveSkills.BodyTargets).
        [NeonSpotlight] = [1235201],
        // "Replaces [Gravitational Impact] with [Finale Impact], increasing the skill multiplier of the first @{1} hits by ${1}% and
        // the Finishing Blow multiplier by ${2}%. Reduces MSPD. of damaged enemies by ${4}% for ${3} seconds": Switch Gravity Impact
        // 1235301 sets 12342 and 12347 to mode 1 (+6000 and +12000, _kBuff2 Slow 1236710 for 5000 ms).
        [FinaleImpact] = [1235301],
        // "Increases the skill multiplier of [Comet] by ${1}%": Switch Comet 1234101 sets 12315 and 12325 to mode 1 (+20000).
        [DiscoAccent] = [1234101],
        // The Ranger's: "[Focused Arrow Strike]'s damage multiplier increases by ${1}%": Shooting: BD1 11330101 adds 2 to 13305's mode
        // and 1 to Unlimited Shooting 13307's, and +300 on tag 3105 (Focused Arrow Strike).
        [RhythmicArrow] = [11330101],
        // Infinite Rhapsody: Shooting: BD2 11330201 adds 1 to 13307's mode (its rows' buffs then give 13305 the BD2 form); the area
        // hit is ResonancePassives.RhapsodyAsync.
        [InfiniteRhapsody] = [11330201],
        // "[Myriad Stars Chase the Moon] skill duration increases by ${2} seconds. When the skill ends, it deals one instance of
        // ${3}% Neutral Physical damage": Shooting: BD4 11330701 adds 1 to 13320's mode (_iActionTime 3300 where mode 0 has 2370,
        // its last point the _kDamageParam1[1] 15000; SkillCastingService.ChannelHits).
        [CelestialSymphony] = [11330701],
        // "[King of the Pack] becomes [Rhythmic King of the Pack]": Wolf Hunt: BD2 11332201 adds 1 to 13322's mode (its _kBuff1
        // 11332501); the damage, resets and extensions are ResonancePassives.PackDiscoDamage and PackDiscoKillAsync.
        [WolfPackDisco] = [11332201],
        // The Guillotine Cross's: "After casting [Dark Illusion] ... Also Silences the target for ${4} sec": 11531601 sets 15301 to
        // mode 1 (hesehuanyingS1, _kBuff2 Silence 902301 for 500 ms); its speed buff is ResonancePassives.GuillotineAsync.
        [RockStep] = [11531601],
        // DJ Reverb: 11532001 adds 10000000 to 15304's _kBuff1 ids, so Enhance Cloaking gives 115304xx, whose _kLogicData[3]
        // 11532701 is the ring of discs StealthEffects casts when it breaks (at the 450% its _kDescData and text give, not its
        // _kDamageParam1 3750: StealthEffects.RevealRow).
        [DJReverb] = [11532001],
        // Thomas Flare: 11531901 sets 15303 to mode 1 (huixuandaorenS1: +1000, _kRange 600 where mode 0 has 500).
        [ThomasFlare] = [11531901],
        // Graffiti Mastery: 11531801 sets 15302 to mode 1 (huixuanshizizhanS1: +1000 on both values).
        [GraffitiMastery] = [11531801],
        // Hip-Hop Impersonation: 11532901 sets 15329 to mode 1 (RetreatingShadowsS1, whose status 11533401 offers the return
        // 11533201); the mimic is ResonancePassives.ShadowMimicAsync.
        [HipHop] = [11532901],
        // The Mechanic's (each switch adds to the mode, so held together they reach the later forms): Melody Impact 11631601 and
        // Melody Vortex 11631701 each add 2 to High-Energy Impact 16307 (AxeLeapAttackS1BD1 at 2, S1BD2 at 4; the flight adds 1
        // for the landing, +400% in S1BD2); Melody Impact's Blade Marks are ResonancePassives.BladeMarksAsync.
        [MelodyImpact] = [11631601],
        [MelodyVortex] = [11631701],
        // Melody Hurricane 11631801 adds 2 to Axe Tornado 16304 (+10%, its enhanced form AxeTornadoProS1BD1 pulls) and 1 to
        // High-Energy Pulse 16350; Melody Tidal Wave 11631901 adds 2 more (AxeTornadoProS1BD2, +500%).
        [MelodyHurricane] = [11631801],
        [MelodyTidalWave] = [11631901],
        // Melody Bombardment 11631301 adds 1 to Vulcan Arm 16313 and gives Flame Launcher 16315 the Melody Firepower Loaded 1631501,
        // whose enhance (1631901, +2) with Melody Cannon's +2 makes Arm Cannon 16312 Melody Cannon - Enhance (mode 4, +30%, 4 hits).
        [MelodyBombardment] = [11631301],
        // Melody Burst 11631501 sets 16313 to mode 3 (VulcanArmS1BD3); its Crit Chance is ResonancePassives.MelodyBurstCrit.
        [MelodyBurst] = [11631501],
        // "... effect radius of [Shadow Guard], [Thousand Shadows], and [Circling Shadow] by ${1} m ...": Freestyle Rap
        // 11532701 adds one to the modes of 15320/15322/15323 (_kRange 700, +1500).
        [FreestyleRap] = [11532701],
        // "[Shadow Pierce] also grants you a stack of [Delusion]": Encore 11533001 adds one to 15326's mode.
        [Encore] = [11533001],
        // "Enhance [Cannon] into [Melody Cannon]": Season Cannon Switch BD 11631201 adds 2 to 16312's mode (ArmCannonS1BD1, and
        // with Firepower Loaded's +2 ArmCannonProS1BD2).
        [MelodyCannon] = [11631201],
        // "[Melody Vulcan] Damage Increase ${1}%": Season Vulcan Cannon Switch BD 11631401 sets 16313 to mode 2
        // (1.05x _kDamageParam1).
        [MelodyVulcan] = [11631401],
        // "[Highness Heal] restores HP to you and the targeted ST ally, while granting both ... a damage-absorbing Shield":
        // Psalm 11430601 sets 14301 to mode 1 (S1_Poem, show 114307, _kBuff1 the Psalm shield; its cooldown: ResonancePassives).
        [Psalm] = [11430601],
        // "[Radiant Holy Light]'s ATK coefficient for percentage-based HP recovery increases by ${1}%": Chorus 11430801 sets
        // 14303 to mode 1 (Choral, show 114309, _kDamageParam1 115000 where mode 0 has 55000).
        [Chorus] = [11430801],
        // "Extends the duration of your [Holy Spirit Surge] to ${1} seconds": Divinity True Form 11431601 sets 14312 to mode 1
        // (Godheadstatus, show 114315, _kBuff1 Sacred Music True Form 11431501 for 13000 ms).
        [SacredMusicIncarnate] = [11431601],
    };

    /// <summary>
    /// Resonance rows whose description is a skill tuple no BuffConfig row carries, written as one the way the talents'
    /// "percentage damage multiplier increases by ${n}%" are ([group, 29, add, n * 100], TalentProcs.Charges) (inferred).
    /// </summary>
    private static SkillParameterRules.Modifier[] DescribedModifiers(int row, string[] description) => row switch
    {
        // "The percentage damage multiplier of all forms of [Rain of Spears] is increased by ${1}%." Lance Knight: Fire
        // Mark 1134001 writes its own +25% on 11310 the same way ([11310, 29, 1, 2500]).
        ElectroRock => [new(RainOfSpears, 29, 1, (long)(DescribedValue(description, 0) * 100), -1)],
        // "Wolf Minions become Rhythmic Wargs": 13327/13328 mode 1 rows are named "Rhythmic Warg Minion".
        RhythmicWarg => [new(WargCharge, 15, 1, 1, 0), new(WargBite, 15, 1, 1, 0)],
        _ => [],
    };

    private const int RainOfSpears = 11310, WargCharge = 13327, WargBite = 13328;

    /// <summary>After the held resonance rows or their skill tuples change: SkillCastingService republishes 31132/31027.</summary>
    public AsyncHook<GameSession> EffectsChanged { get; } = new("EmblemService.EffectsChanged");

    /// <summary>
    /// Recompute the session's held resonance rows and their skill tuples after a Soul Echo, plan, Build or job change.
    /// The scene load publishes 31132 itself.
    /// </summary>
    internal async Task RefreshEffectsAsync(GameSession session)
    {
        int[] held = [.. ResonanceSkills(session).Order()];
        if (held.AsSpan().SequenceEqual(session.ResonanceSkills)) return;
        session.ResonanceSkills = held;
        session.ResonanceSkillModifiers = [.. held.SelectMany(ResonanceModifiers)];
        if (session.SceneLoading || session.Role == null) return;
        await EffectsChanged.InvokeAsync(session);
    }

    private IEnumerable<SkillParameterRules.Modifier> ResonanceModifiers(int row)
    {
        if (ResonanceModeBuffs.TryGetValue(row, out var buffs))
            foreach (int buff in buffs)
                foreach (var modifier in SkillParameterRules.BuffModifiers(_data, buff)) yield return modifier;
        foreach (var modifier in DescribedModifiers(row, SkillConfig.Get(_data, row)?.DescData ?? [])) yield return modifier;
    }

    /// <summary>The row's _kDescData value, read as a number (0 when absent).</summary>
    internal static double DescribedValue(string[] description, int index) =>
        index < description.Length && double.TryParse(description[index], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : 0;
}
