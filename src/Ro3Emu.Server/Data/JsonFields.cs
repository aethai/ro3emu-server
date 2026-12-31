using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Ro3Emu.Server.Data;

/// <summary>
/// Field reads on the wide rows of the client's tables (SkillConfig 110 fields, NPCConfig 114, ItemConfig 79).
/// <see cref="JsonElement.TryGetProperty(string, out JsonElement)"/> transcodes the name and scans the object's
/// properties one by one: about 0.7 us a read on those rows, 13% of the game loop's time. The rows of a registered
/// document (a config table: loaded once, never disposed) that are read again and again get an index: their values by
/// position, and a shape (name to position) shared by the rows that have the same fields in the same order. A row is
/// indexed on its <see cref="ReadsBeforeIndex"/>th read, so a scan of a whole table (once, to build a lookup) indexes
/// nothing. A found field is what TryGetProperty finds, the last of duplicate names included; a name the index lacks,
/// another document, a small object, a row whose names do not decode and a runtime without the fields below are read
/// by TryGetProperty.
/// </summary>
public static class JsonFields
{
    /// <summary>Below this many properties the scan is about as fast as the index.</summary>
    internal const int MinProperties = 16;

    /// <summary>A row is indexed on this read; the reads before scan.</summary>
    internal const int ReadsBeforeIndex = 8;

    /// <summary>Shapes kept per document; a table with more (PublicParamConfig) builds the extra ones per row.</summary>
    private const int ShapesKept = 8;

    // Keyed by the document, which belongs to one host's GameData: the entry goes when the document does (the values'
    // references back to the document do not keep it). Nothing else may hold a Rows, Slots or element of the index.
    private static readonly ConditionalWeakTable<JsonDocument, Rows> Indexed = [];

    /// <summary>Whether this runtime's JsonElement has the fields the index identifies a row by.</summary>
    internal static bool Enabled { get; } = Probe();

    /// <summary>Indexes a table document (rows under the root, or groups of rows) that is never disposed and lives as
    /// long as its readers, when a row is wide enough to gain.</summary>
    internal static void Register(JsonDocument document, int readsBeforeIndex = ReadsBeforeIndex)
    {
        if (Enabled && HasWideRow(document.RootElement)) Indexed.TryAdd(document, new Rows(readsBeforeIndex));
    }

    /// <summary>Whether the document is indexed (for tests).</summary>
    internal static bool Indexes(JsonDocument document) => Indexed.TryGetValue(document, out _);

    /// <summary>Indexes the document of a row built at run time and kept for many reads (a skill row with its
    /// modifiers applied, <see cref="Game.SkillParameterRules"/>).</summary>
    internal static JsonElement Kept(JsonElement row)
    {
        if (Enabled && row.ValueKind == JsonValueKind.Object && Parent(ref row) is { } document
            && row.GetPropertyCount() >= MinProperties)
            Indexed.TryAdd(document, new Rows(ReadsBeforeIndex));
        return row;
    }

    /// <summary>TryGetProperty, through the index when the object has one.</summary>
    public static bool TryGetField(this JsonElement obj, string propertyName, out JsonElement value)
    {
        ArgumentNullException.ThrowIfNull(propertyName);
        if (Enabled && obj.ValueKind == JsonValueKind.Object && Parent(ref obj) is { } document
            && Indexed.TryGetValue(document, out var rows) && rows.Of(obj, Index(ref obj)) is { } slots)
        {
            if (slots.TryGet(document, propertyName, out value)) return true;
            // Every name of an indexed row decoded, so TryGetProperty would miss too, unless the asked name holds a
            // surrogate: an unpaired one throws there, and that is left to it.
            if (!propertyName.AsSpan().ContainsAnyInRange((char)0xD800, (char)0xDFFF)) return false;
        }
        return obj.TryGetProperty(propertyName, out value);
    }

    // The root's children are the rows (or groups of rows, Grouped tables); the root itself is never read by field.
    private static bool HasWideRow(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in root.EnumerateObject())
                if (IsOrHoldsWideRow(child.Value)) return true;
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in root.EnumerateArray())
                if (IsOrHoldsWideRow(child)) return true;
        }
        return false;
    }

    private static bool IsOrHoldsWideRow(JsonElement child)
    {
        if (child.ValueKind == JsonValueKind.Object) return child.GetPropertyCount() >= MinProperties;
        if (child.ValueKind != JsonValueKind.Array) return false;
        foreach (var row in child.EnumerateArray())
            if (row.ValueKind == JsonValueKind.Object && row.GetPropertyCount() >= MinProperties) return true;
        return false;
    }

    // JsonElement is its document and the position of its token in the document's metadata (System.Text.Json since
    // .NET Core 3.0). The references are only read, never written. Probe checks both before the index is used.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_parent")]
    private static extern ref JsonDocument? Parent(ref JsonElement element);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_idx")]
    private static extern ref int Index(ref JsonElement element);

    // All values in a row belong to the caller's document. Store only token offsets so the GC
    // doesn't have to trace the same document reference once per field. Probe exercises this too.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern JsonElement ElementAt(JsonDocument document, int index);

    private static int Offset(JsonElement value) => Index(ref value);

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
        var json = "{" + string.Join(',', Enumerable.Range(0, MinProperties).Select(i => FormattableString.Invariant($"\"f{i}\":{i}"))) + "}";
        using var document = JsonDocument.Parse($$"""{"a":{{json}},"b":{{json.Replace("\"f1\":1", "\"f1\":-1")}}}""");
        var root = document.RootElement;
        JsonElement a = root.GetProperty("a"), b = root.GetProperty("b"), again = root.GetProperty("a");
        if (!ReferenceEquals(Parent(ref root), document) || !ReferenceEquals(Parent(ref a), document)
            || Index(ref a) != Index(ref again) || Index(ref a) == Index(ref b) || Index(ref root) == Index(ref a))
            return false;
        var rows = new Rows(1);
        return rows.Of(a, Index(ref a)) is { } sa && sa.TryGet(document, "f1", out var va) && va.GetInt32() == 1
            && rows.Of(b, Index(ref b)) is { } sb && sb.TryGet(document, "f1", out var vb) && vb.GetInt32() == -1;
    }

    private sealed class Rows(int readsBeforeIndex)
    {
        private readonly ConcurrentDictionary<int, RowState> _rows = new();
        private Shape[] _shapes = [];

        /// <summary>The object's index once it is built (null: not read often enough yet, or scanned for good).</summary>
        internal Slots? Of(JsonElement obj, int position)
        {
            if (!_rows.TryGetValue(position, out var state)) state = _rows.GetOrAdd(position, static _ => new RowState());
            if (Volatile.Read(ref state.Slots) is { } slots) return slots;
            if (state.ScanOnly || Interlocked.Increment(ref state.Reads) < readsBeforeIndex) return null;
            slots = Build(obj);
            if (slots == null) state.ScanOnly = true;
            else Volatile.Write(ref state.Slots, slots); // two threads may both build: either index is the same
            return slots;
        }

        private Slots? Build(JsonElement obj)
        {
            int count = obj.GetPropertyCount();
            if (count < MinProperties) return null;
            var offsets = new int[count];
            try
            {
                // Most rows repeat the first shape. Compare the encoded keys without allocating a
                // string per property. A partial match is overwritten by the next pass.
                var kept = Volatile.Read(ref _shapes);
                foreach (var shape in kept)
                {
                    if (shape.Names.Length != count) continue;
                    int at = 0;
                    foreach (var property in obj.EnumerateObject())
                    {
                        if (!property.NameEquals(shape.Names[at])) break;
                        offsets[at++] = Offset(property.Value);
                    }
                    if (at == count) return new Slots(shape, offsets);
                }
                var names = new string[count];
                int index = 0;
                foreach (var property in obj.EnumerateObject())
                {
                    names[index] = property.Name;
                    offsets[index++] = Offset(property.Value);
                }
                var made = new Shape(names);
                if (kept.Length < ShapesKept) Volatile.Write(ref _shapes, [.. kept, made]); // a racing writer may drop one
                return new Slots(made, offsets);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                return null; // a name that does not decode (a lone surrogate escape): TryGetProperty reads this row
            }
        }
    }

    private sealed class RowState
    {
        internal int Reads;
        internal volatile bool ScanOnly;
        internal Slots? Slots;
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

    private sealed class Slots(Shape shape, int[] offsets)
    {
        internal bool TryGet(JsonDocument document, string name, out JsonElement value)
        {
            if (shape.Positions.TryGetValue(name, out int at))
            {
                value = ElementAt(document, offsets[at]);
                return true;
            }
            value = default;
            return false;
        }
    }
}
