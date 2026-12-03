using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Ro3Emu.Server.Data;

/// <summary>
/// Field reads on the wide rows of the client's tables (SkillConfig 110 fields, NPCConfig 114, ItemConfig 79).
/// <see cref="JsonElement.TryGetProperty(string, out JsonElement)"/> transcodes the name and scans the object's
/// properties one by one: about 0.7 us a read on those rows, 13% of the game loop's time. The rows of a registered
/// document (a config table: loaded once, never disposed) get an index on their first read instead: their values by
/// position, and a shape (name to position) shared by the rows that have the same fields in the same order. A read
/// gives what TryGetProperty gives, the last of duplicate names included; anything else (another document, a small
/// object, a runtime without the fields below) is read by TryGetProperty.
/// </summary>
public static class JsonFields
{
    /// <summary>Below this many properties the scan is about as fast as the index.</summary>
    internal const int MinProperties = 16;

    /// <summary>Shapes kept per document; a table with more (PublicParamConfig) builds the extra ones per row.</summary>
    private const int ShapesKept = 8;

    // Keyed by the document, which belongs to one host's GameData: the entry goes when the document does (the values'
    // references back to the document do not keep it). Nothing else may hold a Rows, Slots or element of the index.
    private static readonly ConditionalWeakTable<JsonDocument, Rows> Indexed = [];

    /// <summary>Whether this runtime's JsonElement has the fields the index identifies a row by.</summary>
    internal static bool Enabled { get; } = Probe();

    /// <summary>Indexes a document that is never disposed and lives as long as its readers, when it has an object
    /// wide enough to gain: the root (a skill template) or a row under it (a config table).</summary>
    internal static void Register(JsonDocument document)
    {
        if (Enabled && HasWideObject(document.RootElement)) Indexed.TryAdd(document, new Rows());
    }

    /// <summary>Indexes the document of a row built at run time and kept for many reads (a skill row with its
    /// modifiers applied, <see cref="Game.SkillParameterRules"/>).</summary>
    internal static JsonElement Kept(JsonElement row)
    {
        if (Enabled && row.ValueKind == JsonValueKind.Object && Parent(ref row) is { } document
            && row.EnumerateObject().Count() >= MinProperties)
            Indexed.TryAdd(document, new Rows());
        return row;
    }

    /// <summary>TryGetProperty, through the index when the object has one.</summary>
    public static bool TryGetField(this JsonElement obj, string name, out JsonElement value)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Enabled && obj.ValueKind == JsonValueKind.Object && Parent(ref obj) is { } document
            && Indexed.TryGetValue(document, out var rows) && rows.Of(obj, Index(ref obj)) is { } slots)
            return slots.TryGet(name, out value);
        return obj.TryGetProperty(name, out value);
    }

    private static bool HasWideObject(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() >= MinProperties) return true;
        var rows = root.ValueKind switch
        {
            JsonValueKind.Object => root.EnumerateObject().Select(p => p.Value),
            JsonValueKind.Array => root.EnumerateArray(),
            _ => [],
        };
        return rows.Any(r => r.ValueKind == JsonValueKind.Object && r.EnumerateObject().Count() >= MinProperties);
    }

    // JsonElement is its document and the position of its token in the document's metadata (System.Text.Json since
    // .NET Core 3.0). The references are only read, never written. Probe checks both before the index is used.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_parent")]
    private static extern ref JsonDocument? Parent(ref JsonElement element);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_idx")]
    private static extern ref int Index(ref JsonElement element);

    private static bool Probe()
    {
        try
        {
            return ProbeCore();
        }
        catch (Exception) // a runtime without the fields (MissingFieldException) or with other ones: no index
        {
            return false;
        }
    }

    // Separate, so that resolving the accessors happens inside Probe's try.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ProbeCore()
    {
        var json = "{" + string.Join(',', Enumerable.Range(0, MinProperties).Select(i => $"\"f{i}\":{i}")) + "}";
        using var document = JsonDocument.Parse($$"""{"a":{{json}},"b":{{json.Replace("\"f1\":1", "\"f1\":-1")}}}""");
        var root = document.RootElement;
        JsonElement a = root.GetProperty("a"), b = root.GetProperty("b"), again = root.GetProperty("a");
        if (!ReferenceEquals(Parent(ref root), document) || !ReferenceEquals(Parent(ref a), document)
            || Index(ref a) != Index(ref again) || Index(ref a) == Index(ref b) || Index(ref root) == Index(ref a))
            return false;
        var rows = new Rows();
        return rows.Of(a, Index(ref a)) is { } sa && sa.TryGet("f1", out var va) && va.GetInt32() == 1
            && rows.Of(b, Index(ref b)) is { } sb && sb.TryGet("f1", out var vb) && vb.GetInt32() == -1;
    }

    private sealed class Rows
    {
        private readonly ConcurrentDictionary<int, Slots?> _rows = new();
        private Shape[] _shapes = [];

        /// <summary>The object's index, built on its first read (null: small enough to scan).</summary>
        internal Slots? Of(JsonElement obj, int position) =>
            _rows.TryGetValue(position, out var known) ? known : _rows.GetOrAdd(position, Build(obj));

        private Slots? Build(JsonElement obj)
        {
            var names = new List<string>();
            var values = new List<JsonElement>();
            foreach (var property in obj.EnumerateObject())
            {
                names.Add(property.Name);
                values.Add(property.Value);
            }
            if (names.Count < MinProperties) return null;
            return new Slots(ShapeOf(names), [.. values]);
        }

        private Shape ShapeOf(List<string> names)
        {
            var kept = Volatile.Read(ref _shapes);
            foreach (var shape in kept)
                if (shape.Names.AsSpan().SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(names)))
                    return shape;
            var made = new Shape([.. names]);
            if (kept.Length < ShapesKept) Volatile.Write(ref _shapes, [.. kept, made]); // a racing writer may drop one
            return made;
        }
    }

    private sealed class Shape
    {
        internal Shape(string[] names)
        {
            Names = names;
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < names.Length; i++) positions[names[i]] = i; // the last of duplicates, as TryGetProperty
            Positions = positions.ToFrozenDictionary(StringComparer.Ordinal);
        }

        internal string[] Names { get; }
        internal FrozenDictionary<string, int> Positions { get; }
    }

    private sealed class Slots(Shape shape, JsonElement[] values)
    {
        internal bool TryGet(string name, out JsonElement value)
        {
            if (shape.Positions.TryGetValue(name, out int at))
            {
                value = values[at];
                return true;
            }
            value = default;
            return false;
        }
    }
}
