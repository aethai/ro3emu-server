using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Romsg;
using Ro3Emu.Server;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>The pet faction (camp) bonus on invented tables (PetCampRules); the real-content check needs the export.</summary>
public sealed class PetCampTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ro3emu-petcamp-" + Guid.NewGuid().ToString("N"));
    private const int Red1 = 801, Red2 = 802, Red3 = 803, Blue1 = 811, Blue2 = 812;
    private const int RedCamp = 2, BlueCamp = 3, CampPower = 77;
    private const int PetMonster = 16399002, PetVariation = 9102; // every test pet: Atk 10, max HP 40 at level 1
    private static readonly int[] AtkChange = [AttributeId.Atk, 10];
    private static readonly int[] HpChange = [AttributeId.MaxHp, 40];
    private static readonly int[] PercentAtkBonus = [1039, 2000]; // +20% on the pet's own Atk (1039's _iPreAttri)
    private const int HpPercent = 1011; // an AttributeConfig row on max HP, for ServerOptions.PetCampAttributes (#685)
    private static readonly int[] UnlockCondition = [1002, 33];
    private static readonly int[][] FightScaleOfQualityFive = [[5, 12000]], AssistScaleOfQualityFive = [[5, 10000]];
    private static readonly int[] MaxHpOnly = [AttributeId.MaxHp];
    private static readonly int[] AllPets = [Red1, Red2, Red3, Blue1, Blue2];
    private static readonly int[] TwoAndTwo = [Red1, Red2, Blue1, Blue2];
    private static readonly int[] ThreeRed = [Red1, Red2, Red3, Blue1];
    private static readonly int[] TwoRedAndUnknown = [Red1, Red2, 0, 999];

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static GameData Data(string root) =>
        new(Options.Create(new ServerOptions { GameDataDir = root }), NullLogger<GameData>.Instance);

    private string Copy()
    {
        foreach (string file in Directory.EnumerateFiles(SyntheticData.Dir, "*", SearchOption.AllDirectories))
        {
            string dest = Path.Combine(_root, Path.GetRelativePath(SyntheticData.Dir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
        }
        var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(Config("PublicParamConfig")))!;
        parameters["PetCampLimitNum"] = JsonSerializer.SerializeToElement(3);
        parameters["PetCampFightingCapacity"] = JsonSerializer.SerializeToElement(CampPower);
        parameters["PetCampDestinyAttribute"] = JsonSerializer.SerializeToElement(new[] { PercentAtkBonus });
        File.WriteAllText(Config("PublicParamConfig"), JsonSerializer.Serialize(parameters));
        Write("AttributeConfig", new Dictionary<string, object>
        {
            ["1039"] = new { _iID = 1039, _iPreAttri = AttributeId.Atk }, ["1011"] = new { _iID = HpPercent, _iPreAttri = AttributeId.MaxHp },
        });
        Write("PetBaseConfig", AllPets.ToDictionary(id => id.ToString(CultureInfo.InvariantCulture), id => (object)new
        {
            _iID = id, _iCamp = id is Red1 or Red2 or Red3 ? RedCamp : BlueCamp, _iMonster = PetMonster,
        }));
        AddRows("NPCConfig", PetMonster, new { _iID = PetMonster, _iAttributeVariated = PetVariation });
        AddRows("AttriMonsterConfig", PetVariation * 1000 + 1, new { _iID = PetVariation * 1000 + 1, _kAttri = new[] { AtkChange, HpChange } });
        Write("PetStarConfig", AllPets.Select(id => new
        {
            _iPetID = id, _iStar = 1, _iStage = 0, _iBaseAttr = 10000,
        }).ToArray());
        Write("PetSetLimitConfig", Enumerable.Range(1, 5).ToDictionary(slot => slot.ToString(CultureInfo.InvariantCulture), slot => (object)new
        {
            _iID = slot, _iCondition1 = 1, _iCondition2 = 1, _iFightAttrAddition = 10000, _iAssistAttrAddition = 10000,
        }));
        Write("LC_ConditionList", new Dictionary<string, object>
        {
            ["1"] = new { m_kSubConditionList = new[] { new { m_kData = UnlockCondition } } },
        });
        return _root;
    }

    private string Config(string table) => Path.Combine(_root, "config", table + ".json");

    private void Write(string table, object rows) => File.WriteAllText(Config(table), JsonSerializer.Serialize(rows));

    private void AddRows(string table, int id, object row)
    {
        var rows = JsonNode.Parse(File.ReadAllText(Config(table)))!.AsObject();
        rows[id.ToString(CultureInfo.InvariantCulture)] = JsonSerializer.SerializeToNode(row);
        File.WriteAllText(Config(table), rows.ToJsonString());
    }

    [Fact]
    public void ACampActivatesAtTheLimitAndScalesOnlyThePreAttributeOfItsBonus()
    {
        var data = Data(Copy());
        Assert.Equal(0, PetCampRules.ActiveCamp(data, TwoAndTwo));
        Assert.Equal(RedCamp, PetCampRules.ActiveCamp(data, ThreeRed));
        Assert.Equal(0, PetCampRules.ActiveCamp(data, TwoRedAndUnknown));
        Assert.Equal(1.2, PetCampRules.Scale(data, AttributeId.Atk), 6);
        Assert.Equal(1.0, PetCampRules.Scale(data, AttributeId.MaxHp), 6);
    }

    [Fact]
    public async Task ThreeDeployedPetsOfOneCampRaiseTheirOwnContributionOnly()
    {
        await using var host = await SyntheticHost.StartAsync(o => o.GameDataDir = Copy());
        await using var bot = await host.InWorldAsync("Camper");
        var loop = host.Service<GameLoop>();
        var character = host.Service<CharacterService>();
        var session = host.Service<SessionRegistry>().All().Single(s => s.Role != null);
        async Task<long> AtkWith(DBPetSetUpPlan plan, int unowned = 0) => await loop.InvokeAsync(async () =>
        {
            session.Progress!.Level = 40;
            var pets = new DBPetInfo { CurrentPlan = 0 };
            foreach (int id in AllPets.Where(id => id != unowned)) pets.ListPet[id] = new PetData { PetId = id, Star = 1 };
            pets.SetupPlans[0] = plan;
            session.Pets = pets;
            await character.RefreshStatsAsync(session);
            return character.Stats(session)[AttributeId.Atk];
        });

        long none = await AtkWith(new DBPetSetUpPlan());
        long mixed = await AtkWith(new DBPetSetUpPlan { SetUpPets = { [1] = Red1, [2] = Red2, [3] = Blue1, [4] = Blue2 } });
        long red = await AtkWith(new DBPetSetUpPlan { SetUpPets = { [1] = Red1, [2] = Red2, [3] = Red3, [4] = Blue1 }, SupportPets = { [1] = Red3 } });
        Assert.Equal(none + 40, mixed);
        // Three red pets at 10 * 1.2 each, the blue one at 10, the support copy unscaled at 10.
        Assert.Equal(none + 36 + 10 + 10, red);

        // A red pet that is not owned, sits in a closed slot (5 > PetFightFieldNum 4) or repeats does not complete the camp.
        long notOwned = await AtkWith(new DBPetSetUpPlan { SetUpPets = { [1] = Red1, [2] = Red2, [3] = Red3, [4] = Blue1 } }, unowned: Red3);
        long closed = await AtkWith(new DBPetSetUpPlan { SetUpPets = { [1] = Red1, [2] = Red2, [4] = Blue1, [5] = Red3 } });
        long repeated = await AtkWith(new DBPetSetUpPlan { SetUpPets = { [1] = Red1, [2] = Red2, [3] = Red1, [4] = Blue1 } });
        Assert.Equal(none + 30, notOwned);
        Assert.Equal(none + 30, closed);
        Assert.Equal(none + 40, repeated);
    }

    [Fact]
    public async Task AnActiveCampAddsPetCampFightingCapacityToItsPlansPower()
    {
        await using var host = await SyntheticHost.StartAsync(o => o.GameDataDir = Copy());
        await using var bot = await host.InWorldAsync("Camper");
        var session = host.Service<SessionRegistry>().All().Single(s => s.Role != null);
        var pets = host.Service<PetService>();
        var state = new DBPetInfo { CurrentPlan = 0 };
        foreach (int id in AllPets) state.ListPet[id] = new PetData { PetId = id, Star = 1 };
        state.SetupPlans[0] = new DBPetSetUpPlan { SetUpPets = { [1] = Red1, [2] = Red2, [3] = Red3 } };
        state.SetupPlans[1] = new DBPetSetUpPlan { SetUpPets = { [1] = Red1, [2] = Red2, [3] = Blue1 } };
        int result = await host.Service<GameLoop>().InvokeAsync(() =>
        {
            session.Progress!.Level = 40;
            return Task.FromResult(pets.ValidateGenrePlan(session, state, 0));
        });
        Assert.Equal(0, result);
        // The synthetic pets have no level rows, so their own strength is 0 and only the camp term remains.
        Assert.Equal(CampPower, state.SetupPlans[0].Power.NormalPower);
        Assert.Equal(0, state.SetupPlans[1].Power.NormalPower);
    }

    private string? _copied;

    /// <summary>Atk and max HP for each plan, the pets all owned at star 1, on a host the options configure.</summary>
    private async Task<(long Atk, long Hp)[]> StatsWith(Action<ServerOptions> configure, params DBPetSetUpPlan[] plans)
    {
        string root = _copied ??= Copy();
        await using var host = await SyntheticHost.StartAsync(o => { o.GameDataDir = root; configure(o); });
        await using var bot = await host.InWorldAsync("Camper");
        var character = host.Service<CharacterService>();
        var session = host.Service<SessionRegistry>().All().Single(s => s.Role != null);
        var stats = new List<(long, long)>();
        foreach (var plan in plans)
            stats.Add(await host.Service<GameLoop>().InvokeAsync(async () =>
            {
                session.Progress!.Level = 40;
                var pets = new DBPetInfo { CurrentPlan = 0 };
                foreach (int id in AllPets) pets.ListPet[id] = new PetData { PetId = id, Star = 1 };
                pets.SetupPlans[0] = plan;
                session.Pets = pets;
                await character.RefreshStatsAsync(session);
                return (character.Stats(session)[AttributeId.Atk], character.Stats(session)[AttributeId.MaxHp]);
            }));
        return [.. stats];
    }

    private static DBPetSetUpPlan NoPets() => new();

    private static DBPetSetUpPlan RedLineup() =>
        new() { SetUpPets = { [1] = Red1, [2] = Red2, [3] = Red3, [4] = Blue1 }, SupportPets = { [1] = Red3 } };

    /// <summary>#685 off: no PetCampAttributes is the client's rule, and an entry for another camp leaves the active one on
    /// the Destiny row.</summary>
    [Fact]
    public async Task WithoutTheOptionEveryCampKeepsTheClientsBonus()
    {
        Assert.Empty(new ServerOptions().PetCampAttributes);
        Assert.Empty(ServerHost.ResolveOptions([]).PetCampAttributes);
        var off = await StatsWith(_ => { }, NoPets(), RedLineup());
        // Three red pets at 10 Atk * 1.2 (the Destiny row), the blue one and the support copy at 10; HP 40 each (the
        // support copy too: an Assist slot passes on the same base attributes), unscaled.
        Assert.Equal(off[0].Atk + 36 + 10 + 10, off[1].Atk);
        Assert.Equal(off[0].Hp + 40 * 5, off[1].Hp);
        var otherCamp = await StatsWith(o => o.PetCampAttributes[BlueCamp] = new() { [HpPercent] = 5000 }, NoPets(), RedLineup());
        Assert.Equal(off, otherCamp);
    }

    /// <summary>#685 on: the active camp's own entries replace the Destiny row, on the pets of that camp only.</summary>
    [Fact]
    public async Task AnOperatorsCampBonusReplacesTheDestinyRowForThatCamp()
    {
        var on = await StatsWith(o => o.PetCampAttributes[RedCamp] = new() { [HpPercent] = 2500 }, NoPets(), RedLineup());
        Assert.Equal(on[0].Atk + 10 * 5, on[1].Atk); // no Atk bonus for red any more
        Assert.Equal(on[0].Hp + 50 * 3 + 40 + 40, on[1].Hp); // the three red pets at 40 HP * 1.25, the blue one and the support copy at 40
    }

    [Fact]
    public void AnUnknownCampOrAttributeStopsTheStart()
    {
        var data = Data(_copied ??= Copy());
        PetCampRules.Validate(data, new Dictionary<int, Dictionary<int, int>>());
        PetCampRules.Validate(data, new Dictionary<int, Dictionary<int, int>> { [RedCamp] = new() { [HpPercent] = 1500 } });
        Assert.Contains("99", Assert.Throws<InvalidOperationException>(() =>
            PetCampRules.Validate(data, new Dictionary<int, Dictionary<int, int>> { [99] = new() { [HpPercent] = 1500 } })).Message,
            StringComparison.Ordinal);
        Assert.Contains("4242", Assert.Throws<InvalidOperationException>(() =>
            PetCampRules.Validate(data, new Dictionary<int, Dictionary<int, int>> { [RedCamp] = new() { [4242] = 1500 } })).Message,
            StringComparison.Ordinal);
    }

    private static bool IsCampLine(Ro3Emu.Bot.BotEvent e) =>
        e.IsGame(GmCommands.ClientDiagnosticsMsg) && System.Text.Encoding.UTF8.GetString(e.Body).StartsWith("petcamp", StringComparison.Ordinal);

    /// <summary>#685: the login gives the client hook the operator's lists, so the pet panels show what the server applies.</summary>
    [Fact]
    public async Task LoginSendsTheClientHookTheOperatorsCampBonus()
    {
        string root = _copied ??= Copy();
        await using var host = await SyntheticHost.StartAsync(o =>
        {
            o.GameDataDir = root;
            o.PetCampAttributes[RedCamp] = new() { [HpPercent] = 2500, [1039] = 500 };
            o.PetCampAttributes[BlueCamp] = new() { [HpPercent] = 1500 };
        });
        await using var bot = await host.InWorldAsync("CampLine");
        var line = await bot.Inbox.WaitAsync(IsCampLine, TimeSpan.FromSeconds(10));
        Assert.Equal("petcamp 2=1011:2500,1039:500;3=1011:1500", System.Text.Encoding.UTF8.GetString(line.Body));
    }

    /// <summary>#685 off: no line, so the client keeps its own Destiny row in every panel.</summary>
    [Fact]
    public async Task WithoutTheOptionTheClientHookGetsNoCampBonus()
    {
        string root = _copied ??= Copy();
        await using var host = await SyntheticHost.StartAsync(o => o.GameDataDir = root);
        await using var bot = await host.InWorldAsync("CampNoLine");
        Assert.DoesNotContain(bot.Inbox.Snapshot(), IsCampLine);
        Assert.Null(PetCampRules.ClientCommand(new Dictionary<int, Dictionary<int, int>>()));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10001)]
    public void ACampBonusOutsideItsRangeIsRefused(int value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ServerHost.ResolveOptions([$"--Ro3Emu:PetCampAttributes:2:1011={value}"]));

    [ClientDataFact]
    public void TheClientsFactionBonusScalesDeployedLifeAtThreePetsOfOneCamp()
    {
        var data = Data(Path.Combine(ClientData.RepoRoot, "data"));
        var byCamp = data.Table("PetBaseConfig").Values.GroupBy(r => GameData.Int(r, "_iCamp"))
            .ToDictionary(g => g.Key, g => g.Select(r => (int)GameData.Int(r, "_iID")).ToArray());
        int[] first = byCamp[1], second = byCamp[2];
        Assert.Equal(1, PetCampRules.ActiveCamp(data, [first[0], first[1], first[2], second[0]]));
        Assert.Equal(0, PetCampRules.ActiveCamp(data, [first[0], first[1], second[0], second[1]]));
        Assert.True(PetCampRules.Scale(data, AttributeId.MaxHp) > 1);
        Assert.Equal(1.0, PetCampRules.Scale(data, AttributeId.Atk), 6);
    }
    /// <summary>
    /// A lineup pet passes on its own base attributes the way the client's lineup overview shows them
    /// (UI_Sys_Pet_GrowthPreviewPanelCtrl._processPetAttributes): level base x star/stage _iBaseAttr x quality scale x
    /// slot addition, rounded up, minus the slot kind's NotAddition attributes; PetNotImproveBaseAttr skips the star part.
    /// </summary>
    [Fact]
    public async Task ALineupPetGivesItsLevelBaseScaledByStarQualityAndSlot()
    {
        string root = Copy();
        var parameters = JsonNode.Parse(File.ReadAllText(Config("PublicParamConfig")))!.AsObject();
        parameters["PetFightAttrAdditionScale"] = JsonSerializer.SerializeToNode(FightScaleOfQualityFive);
        parameters["PetAssistAttrAdditionScale"] = JsonSerializer.SerializeToNode(AssistScaleOfQualityFive);
        parameters["PetAssistAttrNotAddition"] = JsonSerializer.SerializeToNode(MaxHpOnly);
        parameters["PetNotImproveBaseAttr"] = JsonSerializer.SerializeToNode(MaxHpOnly);
        File.WriteAllText(Config("PublicParamConfig"), parameters.ToJsonString());
        AddRows("PetBaseConfig", Red1, new { _iID = Red1, _iCamp = RedCamp, _iMonster = PetMonster, _iQuality = 5 });
        Write("PetStarConfig", new[]
        {
            new { _iPetID = Red1, _iStar = 2, _iStage = 1, _iBaseAttr = 15000 }, new { _iPetID = Red1, _iStar = 3, _iStage = 0, _iBaseAttr = 11200 },
        });
        AddRows("AttriMonsterConfig", PetVariation * 1000 + 30,
            new { _iID = PetVariation * 1000 + 30, _kAttri = new int[][] { [AttributeId.Atk, 21], [AttributeId.MaxHp, 333] } });
        AddRows("AttriMonsterConfig", PetVariation * 1000 + 32, new { _iID = PetVariation * 1000 + 32, _kAttri = new int[][] { [AttributeId.Atk, 100] } });
        await using var host = await SyntheticHost.StartAsync(o => o.GameDataDir = root);
        var pets = host.Service<PetService>();
        Dictionary<long, double> Of(PetData pet, bool deployed, long addition) =>
            pets.LineupAttributes(pet, deployed, addition).ToDictionary(a => a.Id, a => a.Value);

        var levelled = new PetData { PetId = Red1, Level = 30, Star = 2, StarProgress = 1 };
        // Deployed, full share: Atk ceil(21 * 1.5 * 1.2) = 38; max HP skips the star part: ceil(333 * 1.2) = 400.
        var deployed = Of(levelled, true, 10000);
        Assert.Equal(38, deployed[AttributeId.Atk]);
        Assert.Equal(400, deployed[AttributeId.MaxHp]);
        // Assist, 30% share: Atk ceil(21 * 1.5 * 1.0 * 0.3) = ceil(9.45) = 10; max HP is not given by Assist.
        var assist = Of(levelled, false, 3000);
        Assert.Equal(10, assist[AttributeId.Atk]);
        Assert.False(assist.ContainsKey(AttributeId.MaxHp));
        // Level 0 reads as level 1 (Atk 10); a star/stage with no row counts as 100%: ceil(10 * 1.2) = 12.
        Assert.Equal(12, Of(new PetData { PetId = Red1, Level = 0, Star = 1 }, true, 10000)[AttributeId.Atk]);
        // The client's floating-point order: 100 * (11200 / 10000) is just above 112, so it shows 113 (an exact product: 112).
        Assert.Equal(113, Of(new PetData { PetId = Red1, Level = 32, Star = 3 }, false, 10000)[AttributeId.Atk]);
        // A pet whose level has no AttriMonsterConfig row gives nothing.
        Assert.Empty(Of(new PetData { PetId = Red1, Level = 31, Star = 2, StarProgress = 1 }, true, 10000));
    }
}
