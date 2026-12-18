using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Xunit.Abstractions;

namespace Ro3Emu.Tests;

/// <summary>Each boss's special skills as BossSkillSets resolves them from the exported client data.</summary>
public sealed class BossSkillSetsTests(ITestOutputHelper output)
{
    private static readonly Lazy<GameData> Exported = new(() => new GameData(
        Options.Create(new ServerOptions { GameDataDir = Path.Combine(ClientData.RepoRoot, "data") }), NullLogger<GameData>.Instance));

    private static GameData Data => Exported.Value;
    private static readonly Lazy<BossSkillSets> Sets = new(() => new BossSkillSets(Data, new BossSkillOptions()));

    private static BossSkillBook? Book(int npc) => Sets.Value.For(npc, (int)new BossNormalAttacks(Data).For(npc));

    private static int[] Ids(int npc) => [.. Book(npc)!.Skills.Select(k => k.Id)];

    [ClientDataFact]
    public void AFieldMvpCastsTheRowsNamedAfterIt()
    {
        var book = Book(5020004)!; // Orc Hero
        Assert.Equal([5203001, 5203101, 5203301, 5203401, 5203501], Ids(5020004));
        Assert.Equal([40000, 80000, 35000, 40000, 35000], [.. book.Skills.Select(k => k.CdMs)]);
        Assert.Equal(1, book.Phases);
        var roar = book.Skills[0]; // Terrifying Roar: FixCircle, _kRange 800 cm
        Assert.Equal((BossSkillArea.AroundSelf, 8f, 3733, 30), (roar.Area, roar.Radius, roar.ActionMs, roar.MaxTargets));
        var strike = book.Skills[4]; // Rock-Shattering Strike: Fan [1500, 60]
        Assert.Equal((BossSkillArea.Fan, 15f, 60f), (strike.Area, strike.Radius, strike.AngleDeg));
        Assert.Equal(2, strike.HitMs.Length); // the show's two attack points
        // Maya's Stone Glyph Slash: Rect360 [2300, 700] = 23 m ahead, 7 m wide.
        var slash = Book(5020005)!.Skills.Single(k => k.Id == 5203601);
        Assert.Equal((BossSkillArea.Rect, 23f, 7f), (slash.Area, slash.Radius, slash.Width));
    }

    // The field MVPs' summon and prop skills name no NPC (no _kLogicData); BossSkillSets.ReconstructedSummons binds them to
    // the 50010xx NPCs made for those MVPs. A summoned unit's own skill (its _kRespawnSkill) leaves the boss's rotation.
    [ClientDataFact]
    public void FieldMvpSummonsAndGroundObjectsComeFromTheirReconstructedNpcs()
    {
        var pharaoh = Book(5020016)!;
        Assert.Equal(5001035, pharaoh.Skills.Single(k => k.Id == 5209701).SummonNpc); // Summon Coffin: Pharaoh's Coffin
        Assert.Equal(5210101, pharaoh.Skills.Single(k => k.Id == 5209701).SummonBlast); // it erupts (Coffin Eruption)
        Assert.Equal(5001036, pharaoh.Skills.Single(k => k.Id == 5209901).SummonNpc); // Summon Pyramid
        Assert.DoesNotContain(5210101, Ids(5020016)); // the coffin's skill, not Pharaoh's
        Assert.DoesNotContain(5210001, Ids(5020016)); // the pyramid's Spinning Pyramid
        Assert.Equal(5001037, Book(5020008)!.Skills.Single(k => k.Id == 5213101).SummonNpc); // Drake's Water Tornado
        var tombstone = Book(5020015)!.Skills.Single(k => k.Id == 5210601); // Dracula's Gift of the Underworld
        Assert.Equal((5001042, 5214901), (tombstone.GroundNpc, tombstone.GroundBlast));
        Assert.Equal(5001031, Book(5020011)!.Skills.Single(k => k.Id == 5207101).GroundNpc); // Osiris's Horong
    }

    // A show whose displacement EffectData has a knockback curve (击退/震退) pushes the players hit 3 m away; a pull (勾/吸/拉,
    // "Pulls enemies inward toward yourself") brings them to 1 m in front of the boss (both distances inferred).
    [ClientDataFact]
    public void BossKnockbacksAndPullsMoveThePlayersHit()
    {
        var moves = Data.Table("NPCConfig").Values
            .Where(n => GameData.Int(n, "_iNPCType") == 1 && GameData.Int(n, "_iNPCSubType") is 3 or 4 or 6)
            .Select(n => Book((int)GameData.Int(n, "_iID"))).Where(b => b != null)
            .SelectMany(b => b!.Skills).Where(k => k.PushEffect > 0)
            .GroupBy(k => k.Id).ToDictionary(g => g.Key, g => g.First().PushDistance);
        foreach (var (id, distance) in moves) output.WriteLine($"{id} {Data.TextOf(Data.Row("SkillConfig", id)!.Value, "_iName")} {distance}");
        Assert.Equal(-1f, moves[5205501]); // Powerful Drain: a pull
        Assert.Contains(moves.Values, d => d == 3f);
    }

    [ClientDataFact]
    public void MvpServiceKeepsItsOwnPlansAndOtherAngelingsGetThemGenerically()
    {
        // MvpService casts the field Angeling's summon and Realm of Light itself (MvpService.Skills.cs).
        Assert.Equal([5201301, 5201401], Ids(5020001));
        Assert.Equal([5201901, 5202001], Ids(5020002));
        // Boss Challenge Angeling runs the same script without MvpService: the summon is generic there.
        var summon = Book(81000001)!.Skills.Single(k => k.Id == 5202101);
        Assert.Equal((5000036, 3, 15_000, 5201501), (summon.SummonNpc, summon.SummonCount, summon.SummonLifeMs, summon.SummonBlast));
        // Frenzy's _kBuff2 5002201 is a buff (BuffConfig _iType 1): it goes on the boss and the skill hits nobody.
        var frenzy = Book(24000028)!.Skills.Single(k => k.Id == 5202301); // the Pet Tower's Golden Thief Bug
        Assert.Equal((false, false), (frenzy.Damages, frenzy.HitsPlayers));
        Assert.Equal([(5002201, 10000, 15000)], frenzy.SelfBuffs);
        Assert.True(Book(5020004)!.Skills.All(k => k.HitsPlayers));
        // The Pet Tower's Orc Hero ("orkhero") is the field MVP family.
        Assert.Equal(Ids(5020004), Ids(24000071));
        Assert.Equal(Ids(5020014), Ids(24010198)); // "MoonlightPT"
    }

    [ClientDataFact]
    public void PhantomRealmBossesUseTheirBlockWithPhaseAndDifficultyVariants()
    {
        var orc = Book(43100000)!;
        Assert.Equal(2, orc.Phases);
        Assert.Equal([5000], orc.PhaseHpBp);
        var ssj = orc.Skills.Single(k => k.Id == 4310701);
        var ssj2 = orc.Skills.Single(k => k.Id == 4314601);
        Assert.Equal((0, 0), (ssj.FromPhase, ssj.ToPhase));
        Assert.Equal((1, int.MaxValue), (ssj2.FromPhase, ssj2.ToPhase));
        Assert.True(ssj.ChargeEffect > 0); // its show's EffectData moves the caster (a leap)
        Assert.DoesNotContain(orc.Skills, k => k.Id == 4310101 || k.CdMs < 3000); // not the swing, not sub-steps
        // Drake: the easy boss swaps "ylc" for "ylc_eazy"; the normal one never casts an easy row.
        int[] easy = [4323201, 4323301];
        Assert.DoesNotContain(Ids(43200000), id => easy.Contains(id));
        Assert.Contains(4320501, Ids(43200000));
        Assert.All(easy, id => Assert.Contains(id, Ids(43200006)));
        Assert.DoesNotContain(4320501, Ids(43200006));
        // Maya's rows are flagged _iIsNormalAtk; they are still her skills (her swing is the named 4340001).
        Assert.Contains(4340101, Ids(4340000));
    }

    [ClientDataFact]
    public void ValhallaPairsAreThePhasesOfOneSkill()
    {
        var maya = Book(5900021)!;
        Assert.Equal((0, 0), (maya.Skills.Single(k => k.Id == 5920201).FromPhase, maya.Skills.Single(k => k.Id == 5920201).ToPhase));
        Assert.Equal(1, maya.Skills.Single(k => k.Id == 5920301).FromPhase);
        Assert.Equal(Ids(5900021), Ids(5900026)); // tiers _1.._6 share the set
    }

    [ClientDataFact]
    public void StoryMiniAndRiftBossesGetTheirOwnRows()
    {
        Assert.Equal([5101201], Ids(5100000));     // Rocker: "Rocker Skills"
        Assert.Equal([5109201], Ids(5100008));     // Gryphon: not the Rift copy 16003201
        Assert.Equal([16001601, 16001701, 16002201, 16002401, 16002501], Ids(16000030)); // Rift Pharaoh
        Assert.Equal([16000201], Ids(16000003));   // Rift Cat o' Nine-Tail, 3 stars
        // "Skill1..3" number different skills: no phases for the story Golden Thief Bug.
        var bug = Book(5300002)!;
        Assert.Equal([5310101, 5310201, 5310301], [.. bug.Skills.Select(k => k.Id)]);
        Assert.Equal(1, bug.Phases);
        // The airship Evil Warrior's 9999999 ms row is cast once, when the second phase begins.
        var warrior = Book(5300042)!;
        var once = Assert.Single(warrior.Skills, k => k.Once);
        Assert.Equal((5350301, 1), (once.Id, once.FromPhase));
        Assert.Equal(2, warrior.Phases);
        // Story Baphomet's rows carry 2 s placeholder cooldowns: the configured pace instead.
        Assert.All(Book(5300003)!.Skills, k => Assert.Equal(new BossSkillOptions().PlaceholderCooldownMs, k.CdMs));
    }

    [ClientDataFact]
    public void BossesWithoutSkillRowsHaveNoBook()
    {
        Assert.Null(Book(5020018));  // Kraken: no AI script, no skills
        Assert.Null(Book(43200003)); // Drake-Hard Dummy
        Assert.Null(Book(5001027));  // Timid Poring (mini boss subtype, plain monster data)
    }

    [ClientDataFact]
    public void EveryBossCategoryWithDataIsCovered()
    {
        var bosses = Data.Table("NPCConfig").Values
            .Where(n => GameData.Int(n, "_iNPCType") == 1 && GameData.Int(n, "_iNPCSubType") is 3 or 4 or 6)
            .Select(n => (int)GameData.Int(n, "_iID")).ToArray();
        var families = bosses.Select(Book).Where(b => b != null).GroupBy(b => b!.Family.Split(' ')[0]).ToDictionary(g => g.Key, g => g.Count());
        Assert.True(families["field"] >= 17, "field MVPs");
        Assert.True(families["Phantom"] >= 18, "Phantom Realm");
        Assert.True(families["Valhalla"] >= 36, "Valhalla");
        Assert.True(families["Realm"] >= 12, "Realm of the Gods");
        Assert.True(families["Rift"] >= 30, "Rift Crisis");
        Assert.True(families["tower"] >= 26, "Pet Tower");
        Assert.True(families["mini"] >= 12, "mini bosses");
        Assert.True(families["story"] >= 10, "story");
        // Every resolved skill is castable by the client: a timeline and a show.
        foreach (var book in bosses.Select(Book).Where(b => b != null))
            Assert.All(book!.Skills, k => Assert.True(k.BusyMs > 0 && GameData.Int(k.Row, "_iScriptShow") > 0 && k.HitMs.Length > 0, $"{k.Id}"));
    }

    /// <summary>Every boss's resolved set and the totals per family, for review (dotnet test --logger "console;verbosity=detailed").</summary>
    [ClientDataFact]
    public void Census()
    {
        var bosses = Data.Table("NPCConfig").Values
            .Where(n => GameData.Int(n, "_iNPCType") == 1 && GameData.Int(n, "_iNPCSubType") is 3 or 4 or 6)
            .Select(n => (int)GameData.Int(n, "_iID")).Order().ToArray();
        var families = new SortedDictionary<string, (int Bosses, int Skills)>();
        foreach (int npc in bosses)
        {
            var book = Book(npc);
            if (book == null) continue;
            string family = book.Family.Split(' ')[0] switch { "field" => "field MVP", "Phantom" => "Phantom Realm", "Realm" => "Realm of the Gods", "Rift" => "Rift Crisis", "mini" => "mini boss", var f => f };
            var (b, s) = families.GetValueOrDefault(family);
            families[family] = (b + 1, s + book.Skills.Length);
            output.WriteLine($"{npc} {Data.TextOf(Data.Row("NPCConfig", npc)!.Value, "_kName")} [{book.Family}] phases {book.Phases}: "
                + string.Join(" ", book.Skills.Select(k => $"{k.Id}:{k.Logic}:{k.CdMs}:{k.Area}:{k.Radius:0.#}:p{k.FromPhase}{(k.ToPhase == int.MaxValue ? "+" : "-" + k.ToPhase)}{(k.Once ? ":once" : "")}{(k.SummonNpc > 0 ? ":summon" : "")}{(k.ChargeEffect > 0 ? ":charge" : "")}")));
        }
        foreach (var (family, (b, s)) in families) output.WriteLine($"== {family}: {b} bosses, {s} skills");
    }

    private static BossSkill Skill(int npc, int id) => Book(npc)!.Skills.Single(k => k.Id == id);

    /// <summary>#652: Ring of Light (52001) and Ring of Darkness (52015) warn each wave on its own circle or ring around
    /// the boss, each ending at one hit: the hits take 0-8, 8-16 and 16-24 m. A plain area keeps one circle.</summary>
    [ClientDataFact]
    public void RingedAreasHitOneRingPerWave()
    {
        (float, float)[] waves = [(0f, 8f), (8f, 16f), (16f, 24f)];
        foreach (var (npc, id) in new[] { (5020001, 5201301), (5020003, 5202401) })
        {
            var ring = Skill(npc, id);
            Assert.Equal(BossSkillArea.AroundSelf, ring.Area);
            Assert.Equal(3, ring.HitMs.Length);
            Assert.Equal(waves, ring.HitRings);
            Assert.Equal(24f, ring.HitReach(2));
        }
        Assert.Null(Skill(5020004, 5203001).HitRings); // Terrifying Roar: one circle
    }

    /// <summary>#651: Rock-Shattering Strike's eruptions turn (52035: 0, 120, 240, 60, 180, 300); its four warnings, none in
    /// m_kShows, are sent one per eruption, reused in id order, each turned as its eruption and ending at it. The Phantom
    /// Realm variant (43146) pairs its three warnings with its three eruptions. Drake's Wavebreaker Strike turns its one
    /// prefab one way only, so its warnings stay unturned.</summary>
    [ClientDataFact]
    public void TurningEruptionsGetOneTurnedWarningEach()
    {
        var strike = Skill(5020004, 5203501);
        Assert.Equal([0f, 120f, 240f, 60f, 180f, 300f], [.. strike.GroundWarnings.Select(w => w.YawDeg)]);
        Assert.Equal([5203506, 5203507, 5203508, 5203517, 5203506, 5203507], [.. strike.GroundWarnings.Select(w => w.Effect)]);
        Assert.True(strike.GroundWarnings.Zip(strike.GroundWarnings.Skip(1)).Take(2).All(p => p.First.StartMs < p.Second.StartMs));
        var phantom = Skill(43100000, 4314601);
        Assert.Equal([0f, 120f, 240f], [.. phantom.GroundWarnings.Select(w => w.YawDeg)]);
        Assert.Equal([4314671, 4314672, 4314673], [.. phantom.GroundWarnings.Select(w => w.Effect)]);
        Assert.All(Skill(5020008, 5215101).GroundWarnings, w => Assert.Equal(0f, w.YawDeg));
        output.WriteLine(string.Join(" ", strike.GroundWarnings.Select(w => $"{w.Effect}@{w.StartMs}/{w.YawDeg}")));
    }

    private static readonly int[] MirkoBosses = [14780005, 14780007, 14780008];
    private static readonly int[] MirkoWipes = [14782101, 14783601, 14784001];
    private static readonly int[] MirkoMelodyOwned = [14783101, 14783701];
    private static readonly int[] IstiBosses = [14720026, 14720010, 14720027];
    private static readonly int[] IstiTrialOwned = [14724101, 14721101, 14721201];
    private static readonly long[] DrakeKept = [4320101, 4321701, 4322501, 4323101];
    private static readonly long[] OverlapBreakers = [102];

    /// <summary>#770: raid trial skills (show, outcome hit/stagger, minus casts/breakers) and 9,999,999-damage wipes leave
    /// a boss's random rotation whether ReconstructedDungeons is on or off, without disturbing difficulty replacement,
    /// placeholder cooldown detection, or phase tiering.</summary>
    [Fact]
    public void WipeDamageAndTrialSkillsAreExcludedFromSyntheticBossRotation()
    {
        var on = new ReconstructedDungeons(Options.Create(new ServerOptions { ReconstructedDungeons = true }));
        var off = new ReconstructedDungeons(Options.Create(new ServerOptions { ReconstructedDungeons = false }));
        ReconstructedDungeons[] switches = [on, off];
        foreach (var reconstructed in switches)
        {
            Assert.Empty(reconstructed.TrialSkills(9999999));
            Assert.Contains(14783601, reconstructed.TrialSkills(14780005));
            Assert.Contains(14782101, reconstructed.TrialSkills(14780008));
            Assert.Contains(14724101, reconstructed.TrialSkills(14720010));
            Assert.Contains(14721101, reconstructed.TrialSkills(14720026));
            Assert.Contains(4311701, reconstructed.TrialSkills(43100000)); // Orc Hero success stagger
            var drake = reconstructed.TrialSkills(43200000);
            Assert.Contains(4320501, drake);
            Assert.Contains(4321501, drake);
            foreach (long kept in DrakeKept) Assert.DoesNotContain(kept, drake);
        }

        // Overlap precedence: a skill in Casts or Breakers stays out of TrialSkills even if another trial uses it as Show/Outcome.
        var emptyOutcome = new ReconstructedDungeons.TrialOutcome(ReconstructedDungeons.TrialWho.All, 0, false, 100, 0, 0, 0, 0, 0, 0);
        IReadOnlySet<long> overlapped = ReconstructedDungeons.CollectTrialSkills([
            new ReconstructedDungeons.RaidTrial("A", 10000, 0, [], [], new Dictionary<int, int>(), "", 10000, true, 101, [], false, 0, 0, (0, 0, 0),
                ReconstructedDungeons.TrialRule.Avoid, 2, 0, 0, [], emptyOutcome with { Skill = 102, Stagger = 103 },
                emptyOutcome with { Skill = 104, Stagger = 105 }, [], []),
            new ReconstructedDungeons.RaidTrial("B", 20000, 0, [], [], new Dictionary<int, int>(), "", 10000, false, 0, [], false, 0, 0, (0, 0, 0),
                ReconstructedDungeons.TrialRule.Kill, 2, 0, 0, [], emptyOutcome, null, OverlapBreakers, [new ReconstructedDungeons.TrialCast(104, 5000, 0, 0)]),
        ]);
        Assert.Contains(101, overlapped);
        Assert.Contains(103, overlapped);
        Assert.Contains(105, overlapped);
        Assert.DoesNotContain(102, overlapped); // kept by Breakers
        Assert.DoesNotContain(104, overlapped); // kept by Casts

        string tempDir = Path.Combine(Path.GetTempPath(), "ro3emu-boss-skills-" + Guid.NewGuid().ToString("N"));
        try
        {
            string configDir = Path.Combine(tempDir, "config");
            Directory.CreateDirectory(configDir);
            File.WriteAllText(Path.Combine(configDir, "NPCConfig.json"), """
                {
                  "14720010": { "_iID": 14720010, "_iNPCType": 1, "_iNPCSubType": 6, "_kSkills": [9000001, 9000002, 9000003, 9000004, 14724101, 14721101] },
                  "43200006": { "_iID": 43200006, "_iNPCType": 1, "_iNPCSubType": 6, "_iAISpecial": "RaidFive_Boss02_Eazy" },
                  "4330000": { "_iID": 4330000, "_iNPCType": 1, "_iNPCSubType": 6, "_kSkills": [4331301, 4331401] },
                  "9990001": { "_iID": 9990001, "_iNPCType": 1, "_iNPCSubType": 6, "_kSkills": [9000002, 9000005] }
                }
                """);
            File.WriteAllText(Path.Combine(configDir, "SkillConfig.json"), """
                {
                  "9000001": { "_iID": 9000001, "_iCD": 10000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [100000], "_kDamageParam2": [] },
                  "9000002": { "_iID": 9000002, "_iCD": 10000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [9999999], "_kDamageParam2": [] },
                  "9000003": { "_iID": 9000003, "_iCD": 10000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [1000], "_kDamageParam2": [9999999] },
                  "9000004": { "_iID": 9000004, "_iCD": 10000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [9999998], "_kDamageParam2": [] },
                  "9000005": { "_iID": 9000005, "_iCD": 1000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [50000], "_kDamageParam2": [] },
                  "14724101": { "_iID": 14724101, "_iCD": 10000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [100000], "_kDamageParam2": [] },
                  "14721101": { "_iID": 14721101, "_iCD": 10000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [100000], "_kDamageParam2": [] },
                  "4320101": { "_iID": 4320101, "_kScriptLogic": "Test_Breaker", "_iCD": 10000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [50000], "_kDamageParam2": [] },
                  "4322201": { "_iID": 4322201, "_kScriptLogic": "Test_Wave", "_iCD": 5000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [50000], "_kDamageParam2": [] },
                  "4323201": { "_iID": 4323201, "_kScriptLogic": "Test_Wave_eazy", "_iCD": 5000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [50000], "_kDamageParam2": [] },
                  "4331301": { "_iID": 4331301, "_kScriptLogic": "Test_Aoe1", "_iCD": 10000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [50000], "_kDamageParam2": [] },
                  "4331401": { "_iID": 4331401, "_kScriptLogic": "Test_Aoe2", "_iCD": 10000, "_iActionTime": 2000, "_iScriptShow": 1, "_kDamageParam1": [50000], "_kDamageParam2": [] }
                }
                """);
            var synthetic = new GameData(Options.Create(new ServerOptions { GameDataDir = tempDir }), NullLogger<GameData>.Instance);
            var withoutTrials = new BossSkillSets(synthetic, new BossSkillOptions()).For(14720010, 0)!;
            int[] withoutIds = [.. withoutTrials.Skills.Select(k => k.Id)];
            Assert.DoesNotContain(9000002, withoutIds);
            Assert.DoesNotContain(9000003, withoutIds);
            Assert.Contains(9000001, withoutIds);
            Assert.Contains(9000004, withoutIds);
            Assert.Contains(14724101, withoutIds);
            Assert.Contains(14721101, withoutIds);
            // Removing a >= 3 s wipe must not flip placeholder cooldowns and promote a < 3 s sub-step into the rotation.
            Assert.Null(new BossSkillSets(synthetic, new BossSkillOptions()).For(9990001, 0));

            foreach (var reconstructed in switches)
            {
                var sets = new BossSkillSets(synthetic, new BossSkillOptions(), reconstructed);
                var book = sets.For(14720010, 0)!;
                int[] ids = [.. book.Skills.Select(k => k.Id)];
                Assert.Contains(9000001, ids);
                Assert.Contains(9000004, ids);
                Assert.DoesNotContain(9000002, ids);
                Assert.DoesNotContain(9000003, ids);
                Assert.DoesNotContain(14724101, ids);
                Assert.DoesNotContain(14721101, ids);
                // Easy trial skill 4323201 still suppresses its untagged counterpart 4322201, while Cast/Breaker 4320101 stays.
                var easyDrake = sets.For(43200006, 0)!;
                Assert.Equal(4320101, Assert.Single(easyDrake.Skills).Id);
                // Removing tier 0 trial skill 4331301 keeps tier 1 skill 4331401 at phase 1 instead of pulling it into phase 0.
                var mistress = sets.For(4330000, 0)!;
                Assert.Equal(2, mistress.Phases);
                var aoe2 = Assert.Single(mistress.Skills);
                Assert.Equal((4331401, 1, int.MaxValue), (aoe2.Id, aoe2.FromPhase, aoe2.ToPhase));
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>#770: Mirko leaves out his 9,999,999-damage wipes, Isti leaves out her Ocean Concerto show and fail hit,
    /// and every raid boss keeps its trial casts, breakers, difficulty replacements, and phase bounds.</summary>
    [ClientDataFact]
    public void RaidBossesLeaveOutWipesAndTrialOwnedSkills()
    {
        var attacks = new BossNormalAttacks(Data);
        // Even without ReconstructedDungeons, Mirko's 9,999,999-damage wipes are excluded.
        foreach (int mirko in MirkoBosses)
            foreach (int wipe in MirkoWipes) Assert.DoesNotContain(wipe, Ids(mirko));

        ReconstructedDungeons[] switches =
        [
            new ReconstructedDungeons(Options.Create(new ServerOptions { ReconstructedDungeons = true })),
            new ReconstructedDungeons(Options.Create(new ServerOptions { ReconstructedDungeons = false })),
        ];
        foreach (var reconstructed in switches)
        {
            var sets = new BossSkillSets(Data, new BossSkillOptions(), reconstructed);
            foreach (int mirko in MirkoBosses)
            {
                var book = sets.For(mirko, (int)attacks.For(mirko));
                Assert.NotNull(book);
                int[] ids = [.. book.Skills.Select(k => k.Id)];
                Assert.NotEmpty(ids);
                foreach (int wipe in MirkoWipes) Assert.DoesNotContain(wipe, ids);
                foreach (int melody in MirkoMelodyOwned) Assert.DoesNotContain(melody, ids);
            }
            foreach (int isti in IstiBosses)
            {
                var book = sets.For(isti, (int)attacks.For(isti));
                Assert.NotNull(book);
                int[] ids = [.. book.Skills.Select(k => k.Id)];
                Assert.NotEmpty(ids);
                foreach (int trialSkill in IstiTrialOwned) Assert.DoesNotContain(trialSkill, ids);
            }
            // Easy Drake: excluded easy trial skill 4323201 must still suppress normal 4322201.
            var easyDrake = sets.For(43200006, (int)attacks.For(43200006))!;
            int[] easyDrakeIds = [.. easyDrake.Skills.Select(k => k.Id)];
            Assert.DoesNotContain(4323201, easyDrakeIds);
            Assert.DoesNotContain(4322201, easyDrakeIds);
            // Mistress and Moonlight Flower keep their phase-1 variants at phase 1 when tier 0 is owned by a trial.
            Assert.Equal(1, sets.For(4330000, (int)attacks.For(4330000))!.Skills.Single(k => k.Id == 4331401).FromPhase);
            Assert.Equal(1, sets.For(4380001, (int)attacks.For(4380001))!.Skills.Single(k => k.Id == 4382101).FromPhase);

            foreach (var raid in reconstructed.AllRaids)
                foreach (int boss in raid.Bosses)
                {
                    var book = sets.For(boss, (int)attacks.For(boss));
                    Assert.NotNull(book);
                    int[] ids = [.. book.Skills.Select(k => k.Id)];
                    Assert.NotEmpty(ids);
                    var scripted = reconstructed.TrialSkills(boss);
                    Assert.All(ids, id => Assert.DoesNotContain((long)id, scripted));
                    foreach (var trial in raid.Trials)
                        foreach (long kept in trial.Casts.Select(c => c.Skill).Concat(trial.Breakers))
                            Assert.Contains((int)kept, ids);
                    Assert.All(book.Skills, k =>
                    {
                        var cfg = new SkillConfig(k.Row);
                        Assert.DoesNotContain(cfg.DamageParam1, v => v >= 9_999_999);
                        Assert.DoesNotContain(cfg.DamageParam2, v => v >= 9_999_999);
                    });
                }
        }
    }
    /// <summary>Ilmata's Temple of Melody: the boss and Almagia cast their stage's version of a row ("_2" Easy, "_3"
    /// Normal) and the base row elsewhere; the Hard stage casts only the base rows.</summary>
    [ClientDataFact]
    public void IlmatasTempleOfMelodyCastsItsStagesVersions()
    {
        foreach (int npc in new[] { 6000041, 6000042, 6000004, 6000043, 6000044, 6000005 })
        {
            var book = Book(npc);
            output.WriteLine($"{npc} {book?.Family} swing {new BossNormalAttacks(Data).For(npc)} phases {book?.Phases}: "
                + string.Join(", ", book?.Skills.Select(k => $"{k.Id}:{k.Area}/{k.Radius}/{k.CdMs}") ?? []));
        }
        Assert.Equal(6000000, new BossNormalAttacks(Data).For(6000042));
        Assert.Contains(6008001, Ids(6000041)); // Harp Performance-Easy
        Assert.DoesNotContain(6008000, Ids(6000041));
        Assert.Contains(6008002, Ids(6000042)); // Harp Performance-Normal
        Assert.Contains(6008000, Ids(6000004));
        Assert.DoesNotContain(6008001, Ids(6000004));
        Assert.Contains(6024001, Ids(6000043)); // Kun Water Vortex - Easy
        Assert.Contains(6023000, Ids(6000005)); // Kun Water Wall
    }
}
