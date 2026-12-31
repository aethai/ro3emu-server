using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Ro3Emu.Server.Data;

/// <summary>
/// The client's own config tables, exported to data/config/*.json by tools/ConfigExport. <see cref="Preload"/> parses
/// every table and skill template before the gates open (a cold table cost seconds inside a player's request); after
/// that, lookups are lock-free reads of a frozen snapshot. Without a preload (tests, tools) tables load on first use.
/// A missing table is empty, except that a client export must carry every table and field the server declares
/// (Data/Config, checked by <see cref="Config.ConfigValidator"/> during the preload).
/// </summary>
public sealed partial class GameData(IOptions<ServerOptions> options, ILogger<GameData> log)
{
    private readonly Dictionary<string, Dictionary<string, JsonElement>> _tables = [];
    private readonly object _sync = new();
    // SkillTemplate by script show: a cast asks for its template on every hit moment and target (#484), and the lookup built
    // its table key and an enumerator each time. Templates never change once loaded.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, JsonElement?> _skillTemplates = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _derived = new();

    /// <summary>A value computed from the tables once per host (the tables never change after loading), for readers on
    /// hot paths that would otherwise parse the same rows on every call. A hit allocates nothing when <paramref name="build"/> is a
    /// static lambda: it gets the tables as its argument.</summary>
    internal T Derived<T>(string key, Func<GameData, T> build) where T : class =>
        (T)(_derived.TryGetValue(key, out var hit) ? hit : _derived.GetOrAdd(key, static (_, s) => s.build(s.self), (self: this, build)));
    private volatile Dictionary<long, string>? _texts;
    private volatile FrozenDictionary<string, Dictionary<string, JsonElement>>? _frozen;

    private string Root => options.Value.GameDataDir ?? options.Value.DataDir;

    /// <summary>Rows of a table keyed as in the client (usually the id as a string).</summary>
    public IReadOnlyDictionary<string, JsonElement> Table(string name)
    {
        if (_frozen is { } frozen && frozen.TryGetValue(name, out var hit)) return hit;
        lock (_sync)
        {
            if (_tables.TryGetValue(name, out var table)) return table;
            var path = Path.Combine(Root, "config", name + ".json");
            if (File.Exists(path)) table = LoadConfig(path);
            else
            {
                table = [];
                log.LogWarning("No {Path}; run tools/ConfigExport", path);
            }
            _tables[name] = table;
            return table;
        }
    }

    // The rows reference one document per table, which lives as long as the table (never disposed: its buffers are
    // ordinary GC memory then). Cloning every row made one document per row: ~2x the heap for the same data.
    private static Dictionary<string, JsonElement> LoadConfig(string path)
    {
        var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        JsonFields.Register(doc);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object) return ObjectRows(root);
        if (root.ValueKind != JsonValueKind.Array) return [];
        var table = new Dictionary<string, JsonElement>(root.GetArrayLength());
        int index = 0;
        foreach (var row in root.EnumerateArray())
        {
            index++;
            table[row.ValueKind == JsonValueKind.Object && row.TryGetProperty("_iID", out var rid) ? rid.ToString() : index.ToString()] = row;
        }
        return table;
    }

    private static Dictionary<string, JsonElement> LoadObject(string path)
    {
        var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        JsonFields.Register(doc);
        return ObjectRows(doc.RootElement);
    }

    // Avoid growing and discarding large entry arrays during the parallel preload. Last duplicate still wins.
    private static Dictionary<string, JsonElement> ObjectRows(JsonElement root)
    {
        var table = new Dictionary<string, JsonElement>(root.GetPropertyCount());
        foreach (var p in root.EnumerateObject()) table[p.Name] = p.Value;
        return table;
    }

    /// <summary>
    /// Parses every config table and skill template in parallel, builds the text index and freezes the snapshot that
    /// lookups then read without a lock. Run once at startup, before players are admitted.
    /// </summary>
    public void Preload()
    {
        var watch = Stopwatch.StartNew();
        var loaded = new ConcurrentDictionary<string, Dictionary<string, JsonElement>>();
        var config = Path.Combine(Root, "config");
        var skills = Path.Combine(Root, "skills");
        var files = (Directory.Exists(config) ? Directory.GetFiles(config, "*.json").Select(p => (Key: Path.GetFileNameWithoutExtension(p), Path: p, Config: true)) : [])
            .Concat(Directory.Exists(skills) ? Directory.GetFiles(skills, "*.json").Select(p => (Key: "skills/" + Path.GetFileNameWithoutExtension(p), Path: p, Config: false)) : [])
            .ToArray();
        Parallel.ForEach(files, f => loaded[f.Key] = f.Config ? LoadConfig(f.Path) : LoadObject(f.Path));
        lock (_sync)
        {
            foreach (var (key, table) in loaded) _tables.TryAdd(key, table);
            _frozen = _tables.ToFrozenDictionary();
        }
        Text(0); // builds the text index
        // A client export (with export.json) must carry every declared table and field; any data set must give each
        // declared field values of its kind. Missing keyed constant entries warn and fall back to server defaults so
        // a newer client export that drops or renames a PublicParam/constant key does not block startup.
        bool export = File.Exists(Path.Combine(Root, ExportManifest));
        var warnings = Config.ConfigValidator.Check(this, Config.ConfigTables.All, strict: export, failOnMissingConstants: false);
        if (warnings.Count > 0)
            LogMissingConfigConstants(log, warnings.Count, string.Join(", ", warnings.Take(20)));
        log.LogInformation(
            "Game data preloaded: {Tables} tables in {Ms} ms, managed heap {Mb} MB, {Views} config views checked{Strict}",
            files.Length, watch.ElapsedMilliseconds, GC.GetTotalMemory(false) >> 20, Config.ConfigTables.All.Count,
            export ? " against the client export" : "");
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Game data export is missing {Count} keyed config constant(s); server fallbacks will be used: {Sample}")]
    private static partial void LogMissingConfigConstants(ILogger logger, int count, string sample);

    /// <summary>tools/ConfigExport writes this next to config/ for a complete client export.</summary>
    public const string ExportManifest = "export.json";

    public JsonElement? Row(string table, long id)
    {
        // The key is formatted on the stack and looked up as a span: id.ToString() was a string per row read, and rows are
        // read thousands of times a second in combat. Same text as ToString() (current culture, as before).
        var rows = Table(table);
        Span<char> key = stackalloc char[24];
        if (rows is Dictionary<string, JsonElement> dict && dict.TryGetAlternateLookup<ReadOnlySpan<char>>(out var lookup)
            && id.TryFormat(key, out int written, default, System.Globalization.CultureInfo.CurrentCulture))
            return lookup.TryGetValue(key[..written], out var hit) ? hit : null;
        return rows.TryGetValue(id.ToString(), out var row) ? row : null;
    }

    /// <summary>Localized text (Localization_en: id -> {_kDes}); config "names" are arrays of text ids.</summary>
    public string Text(long id)
    {
        var texts = _texts;
        if (texts == null)
            lock (_sync)
            {
                texts = _texts;
                if (texts == null)
                {
                    texts = [];
                    foreach (var (_, row) in Table("Localization_en"))
                    {
                        if (row.TryGetProperty("_iID", out var tid) && row.TryGetProperty("_kDes", out var des) && des.ValueKind == JsonValueKind.String)
                            texts[tid.GetInt64()] = des.GetString()!;
                    }
                    _texts = texts; // published only when complete; readers never see a half-built index
                }
            }
        return texts.TryGetValue(id, out var text) ? text : "";
    }

    /// <summary>Text of a field holding [textId, ...].</summary>
    /// <summary>
    /// A localized text field [textId, param1, param2, ...]: the text with @{n} replaced by the n-th parameter, as the
    /// client's GetWordNew does (NPCConfig 7010001 _kName [10470000361, "1"] is "Lv. 1 Ore Vein").
    /// </summary>
    public string TextOf(JsonElement row, string field) => row.TryGetField(field, out var v) ? TextOf(v) : "";

    /// <summary>A localized text value [textId, param1, ...] as a config view reads it (a Raw field), placeholders filled.</summary>
    public string TextOf(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Array } v || v.GetArrayLength() == 0 || !v[0].TryGetInt64(out var id))
            return "";
        string text = Text(id);
        for (int i = 1; i < v.GetArrayLength(); i++)
        {
            string placeholder = "@{" + i + "}";
            if (text.Contains(placeholder))
                text = text.Replace(placeholder, v[i].ValueKind == JsonValueKind.String ? v[i].GetString() : v[i].GetRawText());
        }
        return text;
    }

    public string ItemName(long itemId) => Row("ItemConfig", itemId) is { } row ? TextOf(row, "_iName") : "";

    /// <summary>Items whose English name contains <paramref name="text"/> (case-insensitive), best match first.</summary>
    public IEnumerable<(long Id, string Name)> FindItems(string text) =>
        Table("ItemConfig").Values
            .Select(r => (Id: r.GetProperty("_iID").GetInt64(), Name: TextOf(r, "_iName")))
            .Where(i => i.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.Name.Length);

    /// <summary>JobConfig _kAttri: [[attrIdx, value], ...] base attributes of a career (Novice: Speed 113 = 700).</summary>
    public IReadOnlyDictionary<long, long> JobAttributes(int career)
    {
        var result = new Dictionary<long, long>();
        if (Row("JobConfig", career) is { } job && job.TryGetField("_kAttri", out var attri) && attri.ValueKind == JsonValueKind.Array)
        {
            foreach (var pair in attri.EnumerateArray())
                if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2) result[pair[0].GetInt64()] = pair[1].GetInt64();
        }
        return result;
    }

    /// <summary>An integer field of a row (0 when absent or not a number), exact beyond 2^53.</summary>
    public static long Int(JsonElement row, string field) => Config.ConfigValue.Integral(row, field);

    /// <summary>A field holding [[id, value, ...], ...] (attribute lists): (id, first value) pairs.</summary>
    public static IEnumerable<(long Id, double Value)> Pairs(JsonElement row, string field) =>
        row.TryGetField(field, out var list) ? Pairs(list) : [];

    public static IEnumerable<(long Id, double Value)> Pairs(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Array } list) yield break;
        foreach (var pair in list.EnumerateArray())
        {
            if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() >= 2 && Number(pair[0]) is { } id && Number(pair[1]) is { } value)
                yield return ((long)id, value);
        }
    }

    /// <summary>A number, also when the Lua table stored it as a string ("2000").</summary>
    public static double? Number(JsonElement e) => Config.ConfigValue.Number(e);

    /// <summary>
    /// A skill template (Config/Skill/skill_<scriptShow>.lua exported to data/skills): m_fAtkRange (m), m_fTotalTime (s),
    /// m_kAtkPoints (hit moments in s on the template timeline).
    /// </summary>
    public JsonElement? SkillTemplate(long scriptShow) =>
        _skillTemplates.TryGetValue(scriptShow, out var known) ? known : _skillTemplates.GetOrAdd(scriptShow, LoadSkillTemplate(scriptShow));

    private JsonElement? LoadSkillTemplate(long scriptShow)
    {
        string key = "skills/skill_" + scriptShow;
        if (_frozen is { } frozen && frozen.TryGetValue(key, out var hit)) return hit.Values.Cast<JsonElement?>().FirstOrDefault();
        lock (_sync)
        {
            if (!_tables.TryGetValue(key, out var table))
            {
                var path = Path.Combine(Root, "skills", "skill_" + scriptShow + ".json");
                table = File.Exists(path) ? LoadObject(path) : [];
                _tables[key] = table;
            }
            return table.Values.Cast<JsonElement?>().FirstOrDefault();
        }
    }

    /// <summary>A whole table exported to data/skills (Lua_Config_EffectData: effect id -> definition).</summary>
    public IReadOnlyDictionary<string, JsonElement> SkillTemplateTable(string name)
    {
        string key = "skills/" + name;
        if (_frozen is { } frozen && frozen.TryGetValue(key, out var hit)) return hit;
        lock (_sync)
        {
            if (_tables.TryGetValue(key, out var table)) return table;
            var path = Path.Combine(Root, "skills", name + ".json");
            table = File.Exists(path) ? LoadObject(path) : [];
            _tables[key] = table;
            return table;
        }
    }

    public string MapName(long sceneEntry) => Row("MapConfig", sceneEntry) is { } row ? TextOf(row, "_iName") : "";
}

/// <summary>Runs <see cref="GameData.Preload"/> at startup, before the game loop and the gates start.</summary>
public sealed class GameDataPreload(GameData data) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) { data.Preload(); return Task.CompletedTask; }
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
