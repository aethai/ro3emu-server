using Ro3Emu.ClientPatching;
using Ro3Emu.DataExport;

namespace Ro3Emu.Setup.Tests;

public class DataExportTests
{
    // Reference values from tools/WorldData/vfsget.js (lowerHash), covering every tail length class.
    [Theory]
    [InlineData("", 0UL)]
    [InlineData("a", 9607679276477937801UL)]
    [InlineData("abcdefgh", 14738604482492337154UL)]
    [InlineData("abcdefghi", 380484692874131812UL)]
    [InlineData("ABCDEFGHIJKLMNO", 9997468155419308027UL)]
    [InlineData("abcdefghijklmnop", 14180213048082216739UL)]
    [InlineData("abcdefghijklmnopq", 8459014091212432983UL)]
    [InlineData("sc_prt_fild08_001_dynamicmapdata.bytes", 7007743005348290919UL)]
    [InlineData("Sc_Prontera_001data.bytes", 4666445406827049485UL)]
    public void VfsHashMatchesTheJavaScriptExport(string name, ulong expected) => Assert.Equal(expected, Vfs.LowerHash(name));

    [Theory]
    [InlineData("sc_prt_fild08_001data.bytes", "sc_prt_fild08_001_dynamicmapdata.bytes")]
    [InlineData("sc_x_dynamicmapdata.bytes", "sc_x_dynamicmapdata.bytes")]
    [InlineData("a data.bytes data.bytes", "a _dynamicmapdata.bytes data.bytes")]
    public void NavFileNameReplacesTheFirstSuffix(string navName, string file) => Assert.Equal(file, NavExporter.FileName(navName));

    [Fact]
    public void ADefaultRowReachesPlainRowsAndTheInnerRowsOfAGroup()
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-config-");
        try
        {
            var source = """
                local defaults = { weight = 320, item = 7 }
                local mt = { __index = defaults }
                local t = { m_kValues = {
                  [601] = { { weight = 5 }, { count = 2 } },
                  [700] = setmetatable({ count = 3 }, mt),
                  [800] = { list = { 1, 2 }, name = "plain" },
                } }
                for _, row in ipairs(t.m_kValues[601]) do setmetatable(row, mt) end
                return t
                """;
            DumpChunk(source, Path.Combine(dir.FullName, "Sample.luac"));
            using (var exporter = new LuaConfigExporter(dir.FullName))
                Assert.Equal((1, 0), exporter.ExportDirs(Path.Combine(dir.FullName, "out"), ["Sample.luac"]));
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.FullName, "out", "Sample.json")));
            var group = json.RootElement.GetProperty("601");
            Assert.Equal(5, group[0].GetProperty("weight").GetInt32()); // a field of the row wins
            Assert.Equal(7, group[0].GetProperty("item").GetInt32());
            Assert.Equal(320, group[1].GetProperty("weight").GetInt32());
            Assert.Equal(2, group[1].GetProperty("count").GetInt32());
            Assert.Equal(320, json.RootElement.GetProperty("700").GetProperty("weight").GetInt32());
            var plain = json.RootElement.GetProperty("800");
            Assert.Equal("plain", plain.GetProperty("name").GetString());
            Assert.Equal(2, plain.GetProperty("list").GetArrayLength());
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("return { x = os.execute('echo hi') }")]
    [InlineData("return { x = io.open('nope', 'r') }")]
    [InlineData("return { x = io.popen('echo hi') }")]
    [InlineData("return { x = dofile('nope.lua') }")]
    [InlineData("return { x = loadfile('nope.lua') }")]
    [InlineData("return { x = package.loadlib('kernel32.dll', 'Beep') }")]
    [InlineData("return { x = debug.getinfo(1) }")]
    [InlineData("return { x = require('os').execute('echo hi') }")]
    [InlineData("return { x = require('io').popen('echo hi') }")]
    [InlineData("return { x = package.loaded.os.execute('echo hi') }")]
    [InlineData("return { x = package.loaded.io.open('nope', 'r') }")]
    [InlineData("return { x = package.loaded.debug.getinfo(1) }")]
    [InlineData("return { x = load('return 1')() }")]
    [InlineData("return { x = string.dump(print) }")]
    [InlineData("return { x = package.searchpath('a', 'C:/?.lua') }")]
    [InlineData("return { x = collectgarbage('count') }")]
    [InlineData("return { x = coroutine.create(print) }")]
    [InlineData("return { x = MODULES.evil }")]
    [InlineData("return { x = export('nope.luac') }")]
    public void LuaSandboxBlocksDangerousGlobalsDuringConfigExport(string maliciousLua)
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-sandbox-");
        try
        {
            string chunkPath = Path.Combine(dir.FullName, "Evil.luac");
            DumpChunk(maliciousLua, chunkPath);

            using var exporter = new LuaConfigExporter(dir.FullName);
            bool ok = exporter.TryExport(chunkPath, out _, out string error);
            Assert.False(ok, "Malicious Lua chunk should have been blocked by the sandbox.");
            Assert.NotEmpty(error);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("os.execute('echo hi')")]
    [InlineData("io.open(MARKER, 'w')")]
    [InlineData("io.popen('echo hi')")]
    [InlineData("loadfile('nope.lua')")]
    [InlineData("dofile('nope.lua')")]
    [InlineData("package.loadlib('kernel32.dll', 'Beep')")]
    [InlineData("debug.getinfo(1)")]
    [InlineData("require('os').execute('echo hi')")]
    [InlineData("package.loaded.io.open(MARKER, 'w')")]
    [InlineData("load('return 1')()")]
    [InlineData("string.dump(print)")]
    [InlineData("package.searchpath('a', 'C:/?.lua')")]
    [InlineData("run('nope.luac')")]
    [InlineData("_G.run('nope.luac')")]
    [InlineData("rows()")]
    public void LuaSandboxBlocksDangerousGlobalsDuringMessageTableExport(string maliciousLua)
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-sandbox-msg-");
        try
        {
            string marker = Path.Combine(dir.FullName, "written.txt").Replace('\\', '/');
            string network = Directory.CreateDirectory(Path.Combine(dir.FullName, "Network")).FullName;
            DumpChunk($"local MARKER = '{marker}'\n{maliciousLua}",
                Path.Combine(network, MsgTableExporter.Modules[0] + ".luac"));

            Assert.Throws<InvalidDataException>(() => MsgTableExporter.Read(dir.FullName));
            Assert.False(File.Exists(marker));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AModuleFileNameIsNeverRunAsLua()
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-sandbox-name-");
        string marker = Path.Combine(Environment.CurrentDirectory, "ro3emu-name-injection.txt");
        try
        {
            File.Delete(marker);
            // Legal on Windows and Linux; spliced into Lua source it would close the path string and open a file.
            File.WriteAllBytes(Path.Combine(dir.FullName, "x]==],[1]=io.open('ro3emu-name-injection.txt','w'),[2]=[==[.luac"), []);
            string chunkPath = Path.Combine(dir.FullName, "Plain.luac");
            DumpChunk("return { [1] = { name = 'plain' } }", chunkPath);

            using var exporter = new LuaConfigExporter(dir.FullName);
            Assert.True(exporter.TryExport(chunkPath, out _, out string error), error);
            Assert.False(File.Exists(marker));
        }
        finally
        {
            File.Delete(marker);
            dir.Delete(true);
        }
    }

    [Fact]
    public void ConfigExportReadsTheChunkAndItsDependenciesInAUnicodeFolder()
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-export-");
        try
        {
            string root = dir.CreateSubdirectory("下载 Łódź").FullName;
            string config = Directory.CreateDirectory(Path.Combine(root, "Config", "DataConfig")).FullName;
            DumpChunk("return { id = 42 }", Path.Combine(root, "Helper.luac"));
            string path = Path.Combine(config, "MapResource.luac");
            DumpChunk("return { map = require('helper').id }", path);

            using var exporter = new LuaConfigExporter(root);
            Assert.True(exporter.TryExport(path, out var json, out var error), error);
            Assert.Equal("""{"map":42}""", json);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AFailedReadOrSourceChunkDoesNotBreakTheNextBinaryExport()
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-binary-");
        try
        {
            string path = Path.Combine(dir.FullName, "Main.luac");
            string helper = Path.Combine(dir.FullName, "Helper.luac");
            DumpChunk("return require('helper')", path);
            File.WriteAllText(helper, "return { value = 1 }");
            using var exporter = new LuaConfigExporter(dir.FullName);
            Assert.False(exporter.TryExport(helper, out _, out _));
            Assert.False(exporter.TryExport(path, out _, out _));

            File.Delete(helper);
            Assert.False(exporter.TryExport(path, out _, out var missing));
            Assert.Contains("Helper.luac", missing);
            DumpChunk("return { value = 2 }", helper);
            Assert.True(exporter.TryExport(path, out var json, out var error), error);
            Assert.Equal("""{"value":2}""", json);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void MessageTableExportRejectsSourceText()
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-msgtext-");
        try
        {
            var network = dir.CreateSubdirectory("Network");
            File.WriteAllText(Path.Combine(network.FullName, MsgTableExporter.Modules[0] + ".luac"), "return {}");
            Assert.Throws<InvalidDataException>(() => MsgTableExporter.Read(dir.FullName));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void MessageTableExportStillReadsTheDefines()
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-msgtable-下载-");
        try
        {
            string network = Directory.CreateDirectory(Path.Combine(dir.FullName, "Network")).FullName;
            DumpChunk("""
                NW_Helper.ProtobufMap = NW_Helper.ProtobufMap or {}
                NW_Helper.ProtobufMap[31102] = { msg_name = "UseSkill", msg_id = 31102, req_name = "UseSkillReq", res_name = "UseSkillRes" }
                """, Path.Combine(network, MsgTableExporter.Modules[0] + ".luac"));

            var row = Assert.Single(MsgTableExporter.Read(dir.FullName));
            Assert.Equal(new MsgTableExporter.Row(31102, "UseSkill", "UseSkillReq", "UseSkillRes"), row);
        }
        finally { dir.Delete(true); }
    }

    /// <summary>Compiles <paramref name="source"/> to Lua 5.4 bytecode at <paramref name="path"/>, as the client ships it.</summary>
    private static void DumpChunk(string source, string path)
    {
        using var lua = new KeraLua.Lua();
        lua.OpenLibs();
        lua.PushString(source);
        lua.SetGlobal("SOURCE");
        Assert.False(lua.DoString("return string.dump(assert(load(SOURCE)))"));
        File.WriteAllBytes(path, lua.ToBuffer(-1));
    }

    [Fact]
    public void NavNamesAreDistinctInTableOrder()
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-nav-");
        try
        {
            var json = Path.Combine(dir.FullName, "MapResource.json");
            File.WriteAllText(json, """{"1":{"_kNavDataName":"b data.bytes"},"2":{"_kNavDataName":"a data.bytes"},"3":{"_kNavDataName":"b data.bytes"},"4":{"_kNavDataName":""},"5":{}}""");
            Assert.Equal(["b data.bytes", "a data.bytes"], NavExporter.NavNames(json));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ClientScenesListsTheMapsWhoseUnitySceneTheVfsLacks()
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-scenes-");
        try
        {
            // An asset index with one bundle entry (27 bytes: asset hash, load type, dyn id, file hash, VFS hash) and no bytes entries.
            var meta = new byte[4 + 27 + 4];
            BitConverter.TryWriteBytes(meta.AsSpan(0), 1u);
            BitConverter.TryWriteBytes(meta.AsSpan(4), Vfs.LowerHash("SC_Town.unity"));
            File.WriteAllBytes(Path.Combine(dir.FullName, "assetmeta.data"), meta);
            var json = Path.Combine(dir.FullName, "MapResource.json");
            File.WriteAllText(json, """{"1":{"_kResource":"sc_town"},"2":{"_kResource":"sc_field"},"3":{"_kResource":"sc_field"},"4":{"_kResource":""},"5":{}}""");
            using var vfs = new Vfs(dir.FullName);
            var file = Path.Combine(dir.FullName, ClientScenes.FileName);

            Assert.Equal(["sc_field"], ClientScenes.Write(json, vfs, file));
            using var written = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            Assert.Equal(["sc_field"], written.RootElement.GetProperty("Missing").EnumerateArray().Select(e => e.GetString()));
        }
        finally { dir.Delete(true); }
    }

    /// <summary>The installed client against the exported MapResource table: Glast Heim and the five eastern towns have
    /// walk maps but no Unity scene (issue: a GM warp to Glast Heim left the character on "Failed to load the area").</summary>
    [ClientWithDataFact]
    public void TheInstalledClientHasNoSceneForGlastHeim()
    {
        using var vfs = new Vfs(GameDataExport.VfsDir(RealClientExportTests.Client));

        var missing = ClientScenes.Missing(ClientWithDataFactAttribute.MapResource!, vfs);

        Assert.Contains("sc_glast_01_001", missing); // MapConfig 10700 Glast Heim the Ancient City
        Assert.Contains("sc_gl_prison_001", missing); // 10791, one of its nine floors
        Assert.Contains("sc_amatsu_001", missing); // 10601
        Assert.DoesNotContain("sc_prontera_001", missing);
        Assert.DoesNotContain("sc_gef_dun02_001", missing); // Geffen Tower 3, a floor that loads
        Assert.True(vfs.Has("sc_glast_01_001_dynamicmapdata.bytes")); // its walk map is there, so the server ran the map
    }

    [Fact]
    public void LocMapTakesTheClientsMostFrequentEnglishThenOurTranslations()
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-loc-");
        try
        {
            var zh = Path.Combine(dir.FullName, "zh.json");
            var en = Path.Combine(dir.FullName, "en.json");
            // Keys out of numeric order: the first-seen tie break follows Object.entries (numeric keys ascending).
            File.WriteAllText(zh, """{"10":{"_kDes":"确定"},"2":{"_kDes":"确定"},"3":{"_kDes":"确定"},"4":{"_kDes":"取消"},"5":{"_kDes":"英文"},"6":{"_kDes":"无"}}""");
            File.WriteAllText(en, """{"10":{"_kDes":"OK"},"2":{"_kDes":"Confirm"},"3":{"_kDes":"OK"},"4":{"_kDes":"Cancel"},"5":{"_kDes":"中文"},"6":{"_kDes":"None"}}""");
            var map = new LocMapBuilder();
            map.AddClientTables(zh, en);
            map.AddTranslations(["# comment\n取消\tBack\n新\\t行\tNew\\nline\n坏\t坏\n"]);
            var outFile = Path.Combine(dir.FullName, "loc_en.tsv");
            map.Write(outFile);
            var lines = File.ReadAllLines(outFile);
            Assert.StartsWith(ClientPatcher.GeneratedLocHeader, lines[0]);
            Assert.Equal(["确定\tOK", "取消\tBack", "新\\t行\tNew\\nline"], lines[1..]);
            Assert.Equal((2, 2), (map.FromTables, map.Ours));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void TraditionalChineseMapPairsTheClientsTaiwanTextsAndRecordsItsLanguage()
    {
        var dir = Directory.CreateTempSubdirectory("ro3emu-loc-tw-");
        try
        {
            var zh = Path.Combine(dir.FullName, "zh.json");
            var tw = Path.Combine(dir.FullName, "tw.json");
            // 确定 has a Taiwan text, 取消 has none (empty), 英文 is only English in the Taiwan table, 无 is the same text.
            File.WriteAllText(zh, """{"1":{"_kDes":"确定"},"2":{"_kDes":"取消"},"3":{"_kDes":"英文"},"4":{"_kDes":"无"}}""");
            File.WriteAllText(tw, """{"1":{"_kDes":"確定"},"2":{"_kDes":" "},"3":{"_kDes":"English"},"4":{"_kDes":"无"}}""");
            var map = new LocMapBuilder(LocMapBuilder.TraditionalChinese);
            map.AddClientTables(zh, tw);
            // A translation into Chinese is kept in this language (the English map drops it), one without the source's Chinese is not.
            map.AddTranslations(["取消\t取消操作\nabc\t甲乙\n"]);
            var outFile = Path.Combine(dir.FullName, "loc_en.tsv");
            map.Write(outFile);
            var lines = File.ReadAllLines(outFile);
            Assert.StartsWith(ClientPatcher.GeneratedLocHeader, lines[0]);
            // 无 maps to itself: without the line Ro3Loc would take the English of its embedded map.
            Assert.Equal(["确定\t確定", "无\t无", "取消\t取消操作"], lines[1..]);
            Assert.Equal(LocMapBuilder.TraditionalChinese, LocMapBuilder.LanguageOf(outFile));

            var english = Path.Combine(dir.FullName, "english.tsv");
            new LocMapBuilder().Write(english);
            Assert.Equal(LocMapBuilder.English, LocMapBuilder.LanguageOf(english));
            Assert.Equal(LocMapBuilder.English, LocMapBuilder.LanguageOf(Path.Combine(dir.FullName, "absent.tsv")));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("en", "en")]
    [InlineData("EN", "en")]
    [InlineData("zh-tw", "zh-TW")]
    [InlineData("zh-TW", "zh-TW")]
    [InlineData("fr", null)]
    [InlineData(null, null)]
    public void OnlyEnglishAndTraditionalChineseAreSupportedLanguages(string? given, string? expected) =>
        Assert.Equal(expected, LocMapBuilder.Supported(given));

    [Fact]
    public void EmbeddedTraditionalChineseTranslationsAreWellFormed()
    {
        var files = Flows.Translations(LocMapBuilder.TraditionalChinese);
        Assert.NotEmpty(files);
        var map = new LocMapBuilder(LocMapBuilder.TraditionalChinese);
        map.AddTranslations(files);
        Assert.True(map.Ours > 1500);
        foreach (var line in files.SelectMany(f => f.Split('\n')).Where(l => l.Length > 0))
        {
            var columns = line.Split('\t');
            Assert.True(columns.Length == 2 && columns[1].Length > 0, "two columns: " + line);
            Assert.True(LocMapBuilder.HasCjk(columns[0]) && LocMapBuilder.HasCjk(columns[1]), "Chinese on both sides: " + line);
        }
    }

    [Fact]
    public void ReferenceCheckFindsWhatAnAssemblyNeedsAndLacks()
    {
        var own = typeof(Vfs).Assembly.Location;
        var alone = Directory.CreateTempSubdirectory("ro3emu-refs-");
        try
        {
            // Without KeraLua.dll next to it (or in the folder searched), every KeraLua type and member it uses is reported.
            var copy = Path.Combine(alone.FullName, Path.GetFileName(own));
            File.Copy(own, copy);
            var missing = ClientPatcher.UnresolvedReferences(copy, alone.FullName);
            Assert.Contains(missing, r => r.Contains("KeraLua.Lua") && r.Contains("assembly KeraLua"));
            Assert.Empty(ClientPatcher.UnresolvedReferences(own, Path.GetDirectoryName(typeof(object).Assembly.Location)!));
        }
        finally { alone.Delete(true); }
    }
}

/// <summary>Runs where the RO3 client is installed and this checkout has data/config exported from it.</summary>
public sealed class ClientWithDataFactAttribute : FactAttribute
{
    public static string? MapResource { get; } = FindMapResource();

    public ClientWithDataFactAttribute()
    {
        if (GameDataExport.Missing(RealClientExportTests.Client).Count > 0) Skip = "the RO3 client is not installed (set RO3_CLIENT_DIR)";
        else if (MapResource == null) Skip = "needs data/config/MapResource.json exported from the client";
    }

    private static string? FindMapResource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Ro3Emu.slnx")))
                return File.Exists(Path.Combine(dir.FullName, "data", "config", "MapResource.json"))
                    ? Path.Combine(dir.FullName, "data", "config", "MapResource.json") : null;
        return null;
    }
}
