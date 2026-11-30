using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.LoadTest;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>
/// Issue #763: AwardConfig 100100087 puts the unusable preview placeholder 1255010 ("Blue Cards") in _kAward.
/// AwardService rolls unbound Blue Cards from DropGroupConfig 203000 instead, and login migrates legacy bag copies.
/// </summary>
public sealed class BlueCardPlaceholderTests : IDisposable
{
    private const int CardAlpha = 990001;
    private const int CardBeta = 990002;
    private const int ExcludedCard = 990003;

    private readonly string _gameDataDir = CreateSyntheticBlueCardData();

    public void Dispose()
    {
        try { Directory.Delete(_gameDataDir, true); } catch (IOException) { }
    }

    [Fact]
    public void PlaceholderAwardRollsPositiveWeightUnboundCardsFromGroup203000()
    {
        var data = new GameData(Options.Create(new ServerOptions { GameDataDir = _gameDataDir }), NullLogger<GameData>.Instance);
        var awards = new AwardService(data);
        var progress = new RoleProgress { Level = 20, Career = 1000 };

        for (int i = 0; i < 30; i++)
        {
            var plan = awards.ResolveForProgress(progress, 100087);
            Assert.Equal(AwardService.BlueCardPlaceholderAwardId, plan.AwardId);
            var grant = Assert.Single(plan.Grants);
            Assert.Contains(grant.Entry, new[] { CardAlpha, CardBeta });
            Assert.NotEqual(AwardService.BlueCardPlaceholderItemId, grant.Entry);
            Assert.NotEqual(ExcludedCard, grant.Entry);
            Assert.Equal(1, grant.Count);
            Assert.Equal(0, grant.BindType);
        }
    }

    [Fact]
    public async Task LoginReplacesLegacyPlaceholderStacksWithRolledBlueCardsAndExactEconomyReceipt()
    {
        await using var server = await TestServer.StartSyntheticAsync(o => o.GameDataDir = _gameDataDir);
        await using var bot = server.NewBot();
        await bot.LoginAsync("migrator", "pw");
        await bot.EnterGateAsync();
        long role = (await bot.CreateRoleAsync("Migrator")).RoleBaseInfo.Id;

        var roles = server.Service<RoleStore>();
        var items = server.Service<ItemStore>();
        var progress = roles.LoadProgress(role);
        progress.StarterKit = true;
        roles.SaveProgress(role, progress);
        items.Insert(role, new InvItem { Entry = AwardService.BlueCardPlaceholderItemId, Stack = 2, Pack = 1, Sort = 1 });

        var catalog = EconomyCatalog.Load(_gameDataDir);
        var opening = S3EconomyReader.Read(server.DataDir, catalog);

        await bot.EnterWorldAsync(role);
        await WorldSettle.StallsAsync(server.App.Services);

        var migrated = items.Load(role);
        Assert.DoesNotContain(migrated, i => i.Entry == AwardService.BlueCardPlaceholderItemId);
        var cards = migrated.Where(i => i.Entry is CardAlpha or CardBeta).ToList();
        Assert.Equal(2, cards.Sum(i => i.Stack));
        Assert.All(cards, c =>
        {
            Assert.Equal(3, c.Pack);
            Assert.Equal(0, c.BindType);
            Assert.True(c.Guid > 0);
        });

        var closing = S3EconomyReader.Read(server.DataDir, catalog);
        var ledger = S3EconomyReader.ReadLedger(server.DataDir, catalog, opening, closing)!;
        Assert.Contains(ledger.Receipts, r => r.CommandKind == CharacterService.BlueCardMigrationEconomyKind);
        var check = EconomyExactnessChecker.Check(opening, closing, ledger);
        Assert.DoesNotContain(check.Issues, issue => issue.Kind == EconomyIssueKind.Corruption);
        Assert.All(check.Assets, asset => { Assert.Equal("0", asset.Residual); Assert.Equal("0", asset.LegResidual); });

        // A second login leaves the migrated cards untouched and writes no second receipt.
        int receiptsBeforeRelog = ledger.Receipts.Count(r => r.CommandKind == CharacterService.BlueCardMigrationEconomyKind);
        await bot.SwitchRoleAsync();
        await bot.EnterWorldAsync(role);
        await WorldSettle.StallsAsync(server.App.Services);
        var afterRelog = S3EconomyReader.Read(server.DataDir, catalog);
        var secondLedger = S3EconomyReader.ReadLedger(server.DataDir, catalog, opening, afterRelog)!;
        Assert.Equal(receiptsBeforeRelog, secondLedger.Receipts.Count(r => r.CommandKind == CharacterService.BlueCardMigrationEconomyKind));
        Assert.Equal(2, items.Load(role).Where(i => i.Entry is CardAlpha or CardBeta).Sum(i => i.Stack));
    }

    private static string CreateSyntheticBlueCardData()
    {
        string root = Path.Combine(Path.GetTempPath(), "ro3emu-bluecard-synth-" + Guid.NewGuid().ToString("N"));
        CopyDir(SyntheticData.Dir, root);
        string configDir = Path.Combine(root, "config");

        MergeJson(Path.Combine(configDir, "ItemConfig.json"), obj =>
        {
            obj["1255010"] = JsonNode.Parse("""{"_iID":1255010,"_iType":9,"_iSubType":900,"_iQuality":3,"_iIsUse":0,"_iDiscard":0,"_iStackLimit":0,"_iTrade":0,"_iCanStorehouse":0,"_iBagTab":1,"_kSell":{},"_kDecompose":{}}""");
            obj["990001"] = JsonNode.Parse("""{"_iID":990001,"_iType":4,"_iSubType":400,"_iQuality":3,"_iIsUse":0,"_iStackLimit":999,"_iTrade":1,"_iBagTab":3}""");
            obj["990002"] = JsonNode.Parse("""{"_iID":990002,"_iType":4,"_iSubType":400,"_iQuality":3,"_iIsUse":0,"_iStackLimit":999,"_iTrade":1,"_iBagTab":3}""");
            obj["990003"] = JsonNode.Parse("""{"_iID":990003,"_iType":4,"_iSubType":400,"_iQuality":3,"_iIsUse":0,"_iStackLimit":999,"_iTrade":1,"_iBagTab":3}""");
        });
        MergeJson(Path.Combine(configDir, "DropGroupConfig.json"), obj =>
        {
            obj["203000"] = JsonNode.Parse("""
                [
                  {"_iID":203000,"_iSerial":1,"_kDropItem":990001,"_iWeights":1,"_iMinNumber":1,"_iMaxNumber":1,"_iMinLevelLimit":0,"_iMaxLevelLimit":999,"_iJobLimit":{},"_iQuestLimit":0,"_iActivityid":0,"_kCoefficient":0,"_iBind":0,"_kIsBindGive":{},"_kServerLevel":{}},
                  {"_iID":203000,"_iSerial":2,"_kDropItem":990002,"_iWeights":1,"_iMinNumber":1,"_iMaxNumber":1,"_iMinLevelLimit":0,"_iMaxLevelLimit":999,"_iJobLimit":{},"_iQuestLimit":0,"_iActivityid":0,"_kCoefficient":0,"_iBind":0,"_kIsBindGive":{},"_kServerLevel":{}},
                  {"_iID":203000,"_iSerial":3,"_kDropItem":990003,"_iWeights":0,"_iMinNumber":1,"_iMaxNumber":1,"_iMinLevelLimit":0,"_iMaxLevelLimit":999,"_iJobLimit":{},"_iQuestLimit":0,"_iActivityid":0,"_kCoefficient":0,"_iBind":0,"_kIsBindGive":{},"_kServerLevel":{}}
                ]
                """);
        });
        MergeJson(Path.Combine(configDir, "MultiverseGroupConfig.json"), obj =>
        {
            obj["100087"] = JsonNode.Parse("""{"_iID":100087,"_itype":0,"_iValue_default":100100087}""");
        });
        MergeJson(Path.Combine(configDir, "AwardConfig.json"), obj =>
        {
            obj["100100087"] = JsonNode.Parse("""[{"_iID":100100087,"_iSerial":1,"_iDropPool":0,"_kAward":[[1255010,1,0]],"_kPreview":[[1255010,1]],"_kCondition":{},"_kEXP":{},"_kServerOpenDay":{}}]""");
        });
        return root;
    }

    private static void MergeJson(string path, Action<JsonObject> update)
    {
        var obj = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        update(obj);
        File.WriteAllText(path, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
    }

    private static void CopyDir(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.GetDirectories(source))
            CopyDir(dir, Path.Combine(dest, Path.GetFileName(dir)));
    }
}
