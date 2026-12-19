using System.Text;
using System.Text.Json;

namespace Ro3Emu.DataExport;

/// <summary>
/// The English text map Ro3Emu.Loc.dll reads: "zh\ten" lines, \t \n \r \\ escaped.
/// A port of tools/Loc/build_locmap.js, in its order:
///   1. optional: re/loc/translation_queue.tsv rows that already have English in the client's tables (developers only);
///   2. every Localization_zh_CN / Localization_en pair of the player's own client: text equal to a table string gets
///      the client's own English (the most frequent English when one Chinese text has several);
///   3. our translations (src/Ro3Emu.Loc/translations/*.tsv, later files win).
/// RO3Emu.exe writes it to &lt;client&gt;/ro3emu/loc_en.tsv, which Ro3Loc loads after its embedded map, so the
/// release's Loc DLL carries no text taken from the client.
/// </summary>
public sealed class LocMapBuilder(string language = LocMapBuilder.English)
{
    /// <summary>The default map: the client's Chinese texts become English.</summary>
    public const string English = "en";

    /// <summary>
    /// The client's Simplified Chinese texts become Traditional Chinese: step 2 pairs Localization_zh_CN with the
    /// client's own Localization_zh_TW (the publisher's Taiwan wording), step 3 uses src/Ro3Emu.Setup.Core/translations-zhtw.
    /// </summary>
    public const string TraditionalChinese = "zh-TW";

    /// <summary>
    /// The client's own Localization_th supplies Thai text; this map supplies English for the strings it lacks
    /// (step 2 pairs Localization_zh_CN with Localization_en, using the English translations).
    /// </summary>
    public const string Thai = "th";

    /// <summary>Header version of a generated map; bump when the pairing rules change so an older map is rebuilt.</summary>
    public const int MapVersion = 3;

    /// <summary>
    /// The client replaces the <c>^{N}</c> markers of a localization value with <c>&lt;color=#...&gt;</c> tags before
    /// it reaches a text sink, so Ro3Loc sees only the text between the tags (e.g. <c>[主线]</c>). Strips those
    /// numeric markers to make the markerless variant of a table pair.
    /// </summary>
    public static string StripColorMarkers(string text)
    {
        if (text.IndexOf("^{", StringComparison.Ordinal) < 0) return text;
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length;)
        {
            int close = text[i] == '^' && i + 2 < text.Length && text[i + 1] == '{' ? text.IndexOf('}', i + 2) : -1;
            bool marker = close > i + 2;
            for (int j = i + 2; marker && j < close; j++)
                if (text[j] < '0' || text[j] > '9') marker = false;
            if (marker) { i = close + 1; continue; }
            sb.Append(text[i++]);
        }
        return sb.ToString();
    }

    public static bool IsSupported(string? language) => language is English or TraditionalChinese or Thai;

    /// <summary>The language code as written here ("zh-tw" -> "zh-TW"), or null when it is not one we build.</summary>
    public static string? Supported(string? language) => language?.ToLowerInvariant() switch
    {
        "en" => English,
        "zh-tw" => TraditionalChinese,
        "th" => Thai,
        _ => null,
    };

    private readonly OrderedDictionary<string, string> _map = new(StringComparer.Ordinal);
    private bool Chinese => language == TraditionalChinese;

    /// <summary>The language a map file was built for (<see cref="English"/> when its first line does not say).</summary>
    public static string LanguageOf(string path)
    {
        try
        {
            var first = File.ReadLines(path, Encoding.UTF8).FirstOrDefault() ?? "";
            if (first.Contains($"(language {TraditionalChinese})", StringComparison.Ordinal)) return TraditionalChinese;
            if (first.Contains($"(language {Thai})", StringComparison.Ordinal)) return Thai;
            return English;
        }
        catch (IOException) { return English; }
    }

    /// <summary>The map format in a generated file's first line; 1 when the line has no (map vN) tag.</summary>
    public static int MapVersionOf(string path)
    {
        const string tag = "(map v";
        try
        {
            var first = File.ReadLines(path, Encoding.UTF8).FirstOrDefault() ?? "";
            int start = first.IndexOf(tag, StringComparison.Ordinal);
            if (start < 0) return 1;
            start += tag.Length;
            int end = first.IndexOf(')', start);
            return end > start && int.TryParse(first.AsSpan(start, end - start), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int version) ? version : 1;
        }
        catch (IOException) { return 1; }
    }

    /// <summary>Whether <paramref name="path"/> is a current generated map for <paramref name="language"/>.</summary>
    public static bool IsCurrent(string path, string language) =>
        File.Exists(path) && LanguageOf(path) == language && MapVersionOf(path) == MapVersion;

    public int FromQueue { get; private set; }
    public int FromTables { get; private set; }
    public int Ours { get; private set; }
    public int Count => _map.Count;

    /// <summary>Han, kana and CJK radicals/compatibility ideographs; punctuated text like "【Boss】Example" needs no translation.</summary>
    public static bool HasCjk(string s)
    {
        foreach (char c in s)
            if ((c >= '\u3040' && c <= '\u9FFF') || (c >= '\u2E80' && c <= '\u2FDF') || (c >= '\uF900' && c <= '\uFAFF')) return true;
        return false;
    }

    /// <summary>Step 1: the translation queue (columns text, existing_en).</summary>
    public void AddQueue(string tsvPath)
    {
        foreach (var row in ReadTsv(tsvPath))
        {
            row.TryGetValue("existing_en", out var en);
            row.TryGetValue("text", out var text);
            if (string.IsNullOrEmpty(en) || en == "None" || HasCjk(en) || !HasCjk(text ?? "")) continue;
            _map[text!] = en;
            FromQueue++;
        }
    }

    /// <summary>
    /// Step 2: the client's own zh_CN / target pairs (ConfigExport JSON of Localization_zh_CN and of Localization_en,
    /// or of Localization_zh_TW for <see cref="TraditionalChinese"/>).
    /// </summary>
    public void AddClientTables(string zhCnJson, string targetJson)
    {
        using var zh = JsonDocument.Parse(File.ReadAllBytes(zhCnJson));
        using var en = JsonDocument.Parse(File.ReadAllBytes(targetJson));
        var enRows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in en.RootElement.EnumerateObject()) enRows[p.Name] = p.Value;
        var votes = new OrderedDictionary<string, OrderedDictionary<string, int>>(StringComparer.Ordinal);
        var plainVotes = new OrderedDictionary<string, OrderedDictionary<string, int>>(StringComparer.Ordinal);
        foreach (var (key, row) in JsOrder(zh.RootElement))
        {
            string? z = Des(row), e = enRows.TryGetValue(key, out var enRow) ? Des(enRow) : null;
            if (z == null || e == null || !HasCjk(z) || !TargetUsable(e)) continue;
            Vote(votes, z, e);
            string plainZ = StripColorMarkers(z);
            if (plainZ == z || !HasCjk(plainZ)) continue;
            string plainE = StripColorMarkers(e);
            if (TargetUsable(plainE)) Vote(plainVotes, plainZ, plainE);
        }
        AddVotes(votes);
        foreach (var (z, v) in plainVotes)
        {
            if (_map.ContainsKey(z)) continue;
            _map[z] = Best(v);
            FromTables++;
        }
    }

    /// <summary>A Taiwan text equal to the source is kept too: Ro3Loc falls back to the English map embedded in the client
    /// DLL for every text this file does not hold, so a missing 背包 would show "Backpack".</summary>
    private bool TargetUsable(string e) =>
        e.Trim().Length != 0 && e != "None" && (Chinese ? HasCjk(e) : !HasCjk(e));

    private void AddVotes(OrderedDictionary<string, OrderedDictionary<string, int>> votes)
    {
        foreach (var (z, v) in votes)
        {
            if (_map.ContainsKey(z)) continue;
            _map[z] = Best(v);
            FromTables++;
        }
    }

    private static void Vote(OrderedDictionary<string, OrderedDictionary<string, int>> votes, string text, string target)
    {
        if (!votes.TryGetValue(text, out var v)) votes[text] = v = new OrderedDictionary<string, int>(StringComparer.Ordinal);
        v[target] = v.TryGetValue(target, out var count) ? count + 1 : 1;
    }

    // The most frequent target; on a tie the first seen (a stable sort by count, as the JS did).
    private static string Best(OrderedDictionary<string, int> v)
    {
        string best = "";
        int bestCount = 0;
        foreach (var (text, count) in v)
            if (count > bestCount) { best = text; bestCount = count; }
        return best;
    }

    /// <summary>Step 3: our translations, "zh\ttext" per line; each source is one file's text, applied in order.</summary>
    public void AddTranslations(IEnumerable<string> fileTexts)
    {
        foreach (var text in fileTexts)
        {
            foreach (var raw in text.TrimStart('\uFEFF').Split('\n'))
            {
                var l = raw.EndsWith('\r') ? raw[..^1] : raw;
                if (l.Length == 0 || l.StartsWith('#')) continue;
                int tab = l.IndexOf('\t');
                if (tab <= 0) continue;
                string zh = Unescape(l[..tab]), en = Unescape(l[(tab + 1)..]).Trim();
                if (en.Length == 0 || !HasCjk(zh) || (!Chinese && HasCjk(en))) continue;
                if (Chinese && _map.ContainsKey(zh)) continue; // the publisher's Taiwan wording stays; ours fill what its table lacks
                _map[zh] = en;
                Ours++;
            }
        }
    }

    /// <summary>The translation files of a folder, sorted by name (src/Ro3Emu.Loc/translations).</summary>
    public static IEnumerable<string> TranslationFiles(string dir) =>
        Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.tsv").OrderBy(Path.GetFileName, StringComparer.Ordinal).Select(f => File.ReadAllText(f, Encoding.UTF8))
            : [];

    public void Write(string path)
    {
        // The first line starts the same in every language: ClientPatcher.GeneratedLocHeader tells our file from a hand-made one.
        string sources = Chinese ? "src/Ro3Emu.Setup.Core/translations-zhtw/*.tsv" : "src/Ro3Emu.Loc/translations/*.tsv";
        var body = new StringBuilder($"# zh\ten - generated by RO3Emu (language {language}) (map v{MapVersion}), do not edit (edit {sources})\n");
        foreach (var (zh, en) in _map) body.Append(Escape(zh)).Append('\t').Append(Escape(en)).Append('\n');
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, body.ToString(), new UTF8Encoding(false));
    }

    private static string? Des(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty("_kDes", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;

    /// <summary>Object.entries order: array-index keys ascending by value, then the other keys as written.</summary>
    private static IEnumerable<(string Key, JsonElement Value)> JsOrder(JsonElement obj)
    {
        var props = obj.EnumerateObject().Select(p => (p.Name, p.Value)).ToList();
        static bool Index(string k, out uint v) => uint.TryParse(k, System.Globalization.NumberStyles.None, null, out v) && v != uint.MaxValue && v.ToString() == k;
        var numeric = props.Where(p => Index(p.Name, out _)).OrderBy(p => uint.Parse(p.Name));
        return numeric.Concat(props.Where(p => !Index(p.Name, out _)));
    }

    private static List<Dictionary<string, string>> ReadTsv(string file)
    {
        var lines = File.ReadAllText(file, Encoding.UTF8).TrimStart('\uFEFF').Split('\n').ToList();
        var header = lines[0].TrimEnd('\r').Split('\t');
        lines.RemoveAt(0);
        return [.. lines.Where(l => l.Trim().Length > 0).Select(l =>
        {
            var cells = l.TrimEnd('\r').Split('\t');
            var row = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < header.Length; i++) row[header[i]] = Unescape(i < cells.Length ? cells[i] : "");
            return row;
        })];
    }

    private static string Unescape(string s)
    {
        if (!s.Contains('\\')) return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char c = s[++i];
                sb.Append(c switch { 't' => '\t', 'n' => '\n', 'r' => '\r', _ => c });
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
}
