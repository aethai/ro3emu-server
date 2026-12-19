using Ro3Emu.ClientPatching;
using Ro3Emu.DataExport;
using Ro3Emu.Loc;

namespace Ro3Emu.Setup.Tests;

/// <summary>
/// "RO3Emu.exe join" runs no export, so it had no data/loc_en.tsv to copy next to the game and the client drew its
/// Chinese strings (skill names, "利刃重击 is on cooldown.") untranslated. The map alone is now built from the client.
/// </summary>
public sealed class LocMapTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ro3-locmap-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void AClientWithoutTheLocalizationChunksIsReportedNotMapped()
    {
        Directory.CreateDirectory(GameDataExport.LuaPayloadDir(_dir));
        var e = Assert.Throws<ExportException>(() => GameDataExport.WriteLocMap(_dir, Path.Combine(_dir, "data", "loc_en.tsv")));
        Assert.Contains("Localization_zh_CN.lua.bytes", e.Message);
        Assert.False(File.Exists(Path.Combine(_dir, "data", "loc_en.tsv")));
    }

    [Fact]
    public void CjkPredicateExcludesBracketsAndPunctuationAndMatchesTheTextSink()
    {
        Assert.False(LocMapBuilder.HasCjk("【Boss】Example"));
        Assert.False(LocMapBuilder.HasCjk("、"));
        Assert.False(LocMapBuilder.HasCjk("；"));
        Assert.False(LocMapBuilder.HasCjk("World： World"));
        Assert.True(LocMapBuilder.HasCjk("【首领】Example"));
        foreach (var sample in new[] { "【Boss】Example", "、", "；", "【首领】Example", "中文", "かな", "한글" })
            Assert.Equal(Ro3Loc.HasCjk(sample), LocMapBuilder.HasCjk(sample));
    }

    [Fact]
    public void EnglishMapKeepsBracketedTranslationsAndDropsRealChineseTargets()
    {
        Directory.CreateDirectory(_dir);
        var zh = Path.Combine(_dir, "zh.json");
        var en = Path.Combine(_dir, "en.json");
        File.WriteAllText(zh, """{"1":{"_kDes":"【首领】示例"},"2":{"_kDes":"普通示例"},"3":{"_kDes":"、"},"4":{"_kDes":"真中文"},"5":{"_kDes":"未知示例"}}""");
        File.WriteAllText(en, """{"1":{"_kDes":"【Boss】Example"},"2":{"_kDes":"Normal Example"},"3":{"_kDes":"、"},"4":{"_kDes":"真中文"},"5":{"_kDes":"中文"}}""");
        var map = new LocMapBuilder();
        map.AddClientTables(zh, en);
        map.AddTranslations(["新示例\t【New】Example\n坏示例\t坏目标\n"]);
        var file = Path.Combine(_dir, "loc_en.tsv");
        map.Write(file);
        var lines = File.ReadAllLines(file);
        Assert.Contains("【首领】示例\t【Boss】Example", lines);
        Assert.Contains("普通示例\tNormal Example", lines);
        Assert.Contains("新示例\t【New】Example", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("、\t", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.StartsWith("真中文\t", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.StartsWith("未知示例\t", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.StartsWith("坏示例\t", StringComparison.Ordinal));
    }

    [Fact]
    public void ColorMarkedClientTextsAlsoMapWithoutTheirColorMarkers()
    {
        Directory.CreateDirectory(_dir);
        var zh = Path.Combine(_dir, "zh.json");
        var en = Path.Combine(_dir, "en.json");
        File.WriteAllText(zh, """{"1":{"_kDes":"^{1}[主线]^{2}"},"2":{"_kDes":"^{1}[示例]^{2} 后续"},"3":{"_kDes":"^{1}[无英文]^{2}"},"4":{"_kDes":"^{1}[中文目标]^{2}"}}""");
        File.WriteAllText(en, """{"1":{"_kDes":"^{1}[Main Quest]^{2}"},"2":{"_kDes":"^{1}[Sample]^{2} tail"},"3":{"_kDes":"None"},"4":{"_kDes":"^{1}[中文目标]^{2}"}}""");
        var map = new LocMapBuilder();
        map.AddClientTables(zh, en);
        var file = Path.Combine(_dir, "loc_en.tsv");
        map.Write(file);
        var lines = File.ReadAllLines(file);
        Assert.Contains("^{1}[主线]^{2}\t^{1}[Main Quest]^{2}", lines);
        Assert.Contains("[主线]\t[Main Quest]", lines);
        Assert.Contains("[示例] 后续\t[Sample] tail", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("[无英文]\t", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.StartsWith("[中文目标]\t", StringComparison.Ordinal));
        Assert.Equal("[主线]", LocMapBuilder.StripColorMarkers("^{1}[主线]^{2}"));
        Assert.Equal("[Sample] tail", LocMapBuilder.StripColorMarkers("^{1}[Sample]^{2} tail"));
        Assert.Equal("^{x}[Keep]", LocMapBuilder.StripColorMarkers("^{x}[Keep]^{2}"));
    }

    [Fact]
    public void TraditionalChineseMapKeepsBracketedTargets()
    {
        Directory.CreateDirectory(_dir);
        var zh = Path.Combine(_dir, "zh.json");
        var tw = Path.Combine(_dir, "tw.json");
        File.WriteAllText(zh, """{"1":{"_kDes":"【首领】示例"},"2":{"_kDes":"确定"},"3":{"_kDes":"、"}}""");
        File.WriteAllText(tw, """{"1":{"_kDes":"【首領】示例"},"2":{"_kDes":"確定"},"3":{"_kDes":"、"}}""");
        var map = new LocMapBuilder(LocMapBuilder.TraditionalChinese);
        map.AddClientTables(zh, tw);
        var file = Path.Combine(_dir, "tw.tsv");
        map.Write(file);
        var lines = File.ReadAllLines(file);
        Assert.Contains("【首领】示例\t【首領】示例", lines);
        Assert.Contains("确定\t確定", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("、\t", StringComparison.Ordinal));
        Assert.Equal(LocMapBuilder.TraditionalChinese, LocMapBuilder.LanguageOf(file));
    }

    [Fact]
    public void GeneratedMapRecordsLanguageAndVersionAndAnOldHeaderIsNotCurrent()
    {
        Directory.CreateDirectory(_dir);
        foreach (var language in new[] { LocMapBuilder.English, LocMapBuilder.TraditionalChinese, LocMapBuilder.Thai })
        {
            var file = Path.Combine(_dir, language + ".tsv");
            new LocMapBuilder(language).Write(file);
            var first = File.ReadLines(file).First();
            Assert.StartsWith(ClientPatcher.GeneratedLocHeader, first);
            Assert.Equal(language, LocMapBuilder.LanguageOf(file));
            Assert.Equal(LocMapBuilder.MapVersion, LocMapBuilder.MapVersionOf(file));
            Assert.True(LocMapBuilder.IsCurrent(file, language));
            Assert.False(LocMapBuilder.IsCurrent(file, language == LocMapBuilder.English ? LocMapBuilder.Thai : LocMapBuilder.English));
        }
        var old = Path.Combine(_dir, "old.tsv");
        File.WriteAllText(old, "# zh\ten - generated by tools/Loc/build_locmap.js, do not edit\n确定\tConfirm\n");
        Assert.Equal(LocMapBuilder.English, LocMapBuilder.LanguageOf(old));
        Assert.Equal(1, LocMapBuilder.MapVersionOf(old));
        Assert.False(LocMapBuilder.IsCurrent(old, LocMapBuilder.English));
        var oldTw = Path.Combine(_dir, "old-tw.tsv");
        File.WriteAllText(oldTw, "# zh\ten - generated by RO3Emu (language zh-TW), do not edit\n确定\t確定\n");
        Assert.Equal(LocMapBuilder.TraditionalChinese, LocMapBuilder.LanguageOf(oldTw));
        Assert.Equal(1, LocMapBuilder.MapVersionOf(oldTw));
        Assert.False(LocMapBuilder.IsCurrent(oldTw, LocMapBuilder.TraditionalChinese));
    }

    [Fact]
    public void ThaiLanguageUsesTheClientEnglishTableAsItsFallbackAndTheSameTranslations()
    {
        Assert.Equal(LocMapBuilder.Thai, LocMapBuilder.Supported("th"));
        Assert.True(LocMapBuilder.IsSupported(LocMapBuilder.Thai));
        var sources = GameDataExport.LocSourceFiles(_dir, LocMapBuilder.Thai);
        Assert.Equal(["Localization_zh_CN.lua.bytes", "Localization_en.lua.bytes"], [.. sources.Select(s => Path.GetFileName(s)!)]);
        Assert.Equal(Flows.Translations(LocMapBuilder.English), Flows.Translations(LocMapBuilder.Thai));
        Assert.Equal(LocMapBuilder.Thai, Options.Parse(["--lang", "th"]).Language);
        Assert.Equal(LocMapBuilder.Thai, Options.Parse(["--lang", "TH"]).Language);
        Assert.Throws<SetupException>(() => Options.Parse(["--lang", "fr"]));
    }

    [Fact]
    public void GeneratedMapOwnershipPreservesHandMadeOverridesAndRestoreRemovesOnlyGeneratedMaps()
    {
        var client = Path.Combine(_dir, "client");
        var map = Path.Combine(client, "ro3emu", "loc_en.tsv");
        Directory.CreateDirectory(Path.GetDirectoryName(map)!);
        Directory.CreateDirectory(Path.Combine(client, "ro3_Data", "Managed"));
        File.WriteAllBytes(Path.Combine(client, "ro3.exe"), []);
        File.WriteAllText(map, ClientPatcher.GeneratedLocHeader + " RO3Emu (language en) (map v2)\n确定\tConfirm\n");
        Assert.True(ClientPatcher.IsGeneratedLocMap(map));
        ClientPatcher.Restore(client);
        Assert.False(File.Exists(map));

        Directory.CreateDirectory(Path.GetDirectoryName(map)!);
        File.WriteAllText(map, "# my own override\n确定\tOK\n");
        Assert.False(ClientPatcher.IsGeneratedLocMap(map));
        ClientPatcher.Restore(client);
        Assert.True(File.Exists(map));
        Assert.Equal("# my own override\n确定\tOK\n", File.ReadAllText(map));
    }

    [GenesisClientFact]
    public void TheEnglishMapAloneComesFromTheClientsOwnTextTables()
    {
        var client = Environment.GetEnvironmentVariable("RO3_GENESIS_CLIENT")!;
        var map = Path.Combine(_dir, "data", "loc_en.tsv");

        int entries = GameDataExport.WriteLocMap(client, map, new GameDataExport.Options { Translations = Flows.Translations() });

        Assert.True(entries > 10000, $"{entries} entries");
        var lines = File.ReadAllLines(map);
        Assert.StartsWith(ClientPatcher.GeneratedLocHeader, lines[0]); // PatchClient replaces only a map it generated
        Assert.Contains("利刃重击\tBlade Smash", lines); // SkillConfig 1509901 _iName 10110201064
        Assert.Contains("【首领】贪婪黄金虫\t【Boss】Greedy Golden Thief Bug", lines);
        Assert.False(Directory.Exists(Path.Combine(_dir, "data", ".locmap")));
    }

    [GenesisClientFact]
    public void TheThaiFallbackMapContainsAllCompositeBossNamesAndIsVersioned()
    {
        var client = Environment.GetEnvironmentVariable("RO3_GENESIS_CLIENT")!;
        var map = Path.Combine(_dir, "th.tsv");

        int entries = GameDataExport.WriteLocMap(client, map,
            new GameDataExport.Options { Language = LocMapBuilder.Thai, Translations = Flows.Translations(LocMapBuilder.Thai) });

        Assert.True(entries > 10000, $"{entries} entries");
        var lines = File.ReadAllLines(map);
        Assert.Equal(LocMapBuilder.Thai, LocMapBuilder.LanguageOf(map));
        Assert.Equal(LocMapBuilder.MapVersion, LocMapBuilder.MapVersionOf(map));
        Assert.Contains("【首领】贪婪黄金虫\t【Boss】Greedy Golden Thief Bug", lines);
        Assert.Contains("【贪婪巨龙】法夫纳\t【Greedy Dragon】Fafnir", lines);
        Assert.Contains("【首领】贪婪皮里恩\t【Boss】Greedy Phreeoni", lines);
    }

    [GenesisClientFact]
    public void TheGeneratedMapsCoverEveryQuestCategoryPrefixWithoutColorMarkers()
    {
        var client = Environment.GetEnvironmentVariable("RO3_GENESIS_CLIENT")!;
        foreach (var language in new[] { LocMapBuilder.English, LocMapBuilder.Thai })
        {
            var map = Path.Combine(_dir, language + ".tsv");
            GameDataExport.WriteLocMap(client, map, new GameDataExport.Options { Language = language, Translations = Flows.Translations(language) });
            var lines = File.ReadAllLines(map);
            Assert.Contains("^{1}[主线]^{2}\t^{1}[Main Quest]^{2}", lines);
            foreach (var (zh, en) in new[]
            {
                ("[主线]", "[Main Quest]"), ("[支线]", "[Side Quest]"), ("[转职]", "[Job Advance]"),
                ("[征服]", "[Conquest]"), ("[隐藏]", "[Hidden]"), ("[引导]", "[Guide]"),
                ("[活动]", "[Event]"), ("[势力]", "[Faction]"), ("[副本]", "[Instance]"),
                ("[委托]", "[Commission]"), ("[冒险团]", "[Adventure Group]"), ("[攻城战]", "[War of Emperium]"),
                ("[赛马]（无需翻译）", "[Horse Racing]"),
            })
                Assert.Contains($"{zh}\t{en}", lines);
        }
    }

    [GenesisClientFact]
    public void EnsureLocMapRebuildsAnOldGeneratedMap()
    {
        var client = Environment.GetEnvironmentVariable("RO3_GENESIS_CLIENT")!;
        var home = Path.Combine(_dir, "home");
        Directory.CreateDirectory(Path.Combine(home, "data"));
        var map = Path.Combine(home, "data", "loc_en.tsv");
        File.WriteAllText(map, "# zh\ten - generated by tools/Loc/build_locmap.js, do not edit\n确定\tConfirm\n");
        File.WriteAllText(Path.Combine(home, "RO3Emu.settings.json"), """{ "Language": "en" }""");
        var previous = SetupHome.Root;
        SetupHome.Root = home;
        try
        {
            Flows.EnsureLocMap(client);
            Assert.Equal(LocMapBuilder.MapVersion, LocMapBuilder.MapVersionOf(map));
            Assert.True(File.ReadAllLines(map).Length > 1000);
        }
        finally { SetupHome.Root = previous; }
    }
}

/// <summary>Runs only where a real client is given (RO3_GENESIS_CLIENT, the folder with ro3.exe).</summary>
public sealed class GenesisClientFactAttribute : FactAttribute
{
    public GenesisClientFactAttribute()
    {
        var client = Environment.GetEnvironmentVariable("RO3_GENESIS_CLIENT");
        if (client == null || !File.Exists(Path.Combine(client, "ro3.exe"))) Skip = "Set RO3_GENESIS_CLIENT (the folder with ro3.exe).";
    }
}
