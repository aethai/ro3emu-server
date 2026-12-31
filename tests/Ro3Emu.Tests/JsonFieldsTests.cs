using System.Text;
using System.Text.Json;
using Ro3Emu.Server.Data;

namespace Ro3Emu.Tests;

public class JsonFieldsTests
{
    [Fact]
    public void TheRuntimeHasTheFieldsTheIndexReads() => Assert.True(JsonFields.Enabled);

    [Fact]
    public void IndexedOffsetsBelongToTheirOwnDocumentAndSkipNestedValues()
    {
        string fields = string.Join(',', Enumerable.Range(0, JsonFields.MinProperties)
            .Select(i => FormattableString.Invariant($"\"f{i}\":0")));
        using var left = JsonDocument.Parse("[{" + fields + ",\"list\":[[1],null],\"tail\":false}]");
        using var right = JsonDocument.Parse("[{" + fields + ",\"list\":[[2,3],{}],\"tail\":true}]");
        JsonFields.Register(left, readsBeforeIndex: 1);
        JsonFields.Register(right, readsBeforeIndex: 1);
        foreach (var document in new[] { left, right, left })
        {
            var row = document.RootElement[0];
            AssertSame(row, "list");
            AssertSame(row, "tail");
        }
    }

    [Fact]
    public void AnIndexedRowReadsWhatTryGetPropertyReads()
    {
        // Two rows of one shape, one of another, a duplicate name (the last wins), an escaped name and nested objects.
        var json = new StringBuilder("[");
        for (int row = 0; row < 3; row++)
        {
            json.Append(row == 0 ? "{" : ",{");
            int fields = row == 2 ? 30 : 20;
            for (int i = 0; i < fields; i++) json.Append(System.Globalization.CultureInfo.InvariantCulture, $"\"_f{i}\":{row * 100 + i},");
            json.Append("\"_f3\":\"dup\",\"_\\u0065sc\":7,\"_nested\":{\"_f1\":-1}}");
        }
        json.Append(']');
        using var document = JsonDocument.Parse(json.ToString());
        JsonFields.Register(document, readsBeforeIndex: 1);
        var rows = document.RootElement.EnumerateArray().ToArray();
        string[] names = ["_f0", "_f1", "_f3", "_f19", "_f25", "_esc", "_nested", "_missing", "_F1", ""];

        for (int pass = 0; pass < 2; pass++) // the first read builds the index, the second uses it
            foreach (var row in rows)
                foreach (var name in names)
                    AssertSame(row, name);
        foreach (var row in rows) AssertSame(row.GetProperty("_nested"), "_f1");
    }

    [Fact]
    public void EqualWidthsWithALateMismatchDoNotMixValuesAcrossShapes()
    {
        var prefix = string.Join(',', Enumerable.Range(0, 20).Select(i => $"\"f{i}\":{i}"));
        using var document = JsonDocument.Parse($$"""[{{{prefix}},"x":1},{{{prefix}},"y":2},{{{prefix}},"\u0079":3}]""");
        JsonFields.Register(document, readsBeforeIndex: 1);
        foreach (var row in document.RootElement.EnumerateArray())
            foreach (var name in new[] { "f0", "f19", "x", "y" })
                AssertSame(row, name);
    }

    [Fact]
    public void OtherDocumentsAndNonObjectsAreReadAsBefore()
    {
        using var small = JsonDocument.Parse("""{"a":1,"b":2}""");
        JsonFields.Register(small);
        AssertSame(small.RootElement, "b");
        AssertSame(small.RootElement, "c");

        var wide = "{" + string.Join(',', Enumerable.Range(0, 40).Select(i => $"\"k{i}\":{i}")) + "}";
        using var unregistered = JsonDocument.Parse(wide);
        AssertSame(unregistered.RootElement, "k39");

        // Many rows of few fields: the root is wide, no row is.
        var narrowTable = "{" + string.Join(',', Enumerable.Range(0, 40).Select(i => $"\"{i}\":{{\"_iID\":{i},\"_kDes\":\"x\"}}")) + "}";
        using var narrow = JsonDocument.Parse(narrowTable);
        JsonFields.Register(narrow);
        Assert.False(JsonFields.Indexes(narrow));
        AssertSame(narrow.RootElement.GetProperty("7"), "_kDes");

        Assert.Throws<ArgumentNullException>(() => default(JsonElement).TryGetField(null!, out _));
        using var array = JsonDocument.Parse("[1,2]");
        JsonFields.Register(array);
        Assert.Throws<InvalidOperationException>(() => array.RootElement.TryGetField("a", out _));
        Assert.Throws<InvalidOperationException>(() => default(JsonElement).TryGetField("a", out _));
    }

    [Fact]
    public void ManyShapesAndRowsBuiltAtRunTimeReadAsBefore()
    {
        // A wide row read first, then a row whose fields are its prefix: the shorter one has no fields of the wider.
        var wide = "{" + string.Join(',', Enumerable.Range(0, 30).Select(i => $"\"p{i}\":{i}")) + "}";
        var prefix = "{" + string.Join(',', Enumerable.Range(0, 20).Select(i => $"\"p{i}\":{-i}")) + "}";
        using var pair = JsonDocument.Parse($"[{wide},{prefix}]");
        JsonFields.Register(pair, readsBeforeIndex: 1);
        Assert.True(JsonFields.Indexes(pair));
        foreach (var row in pair.RootElement.EnumerateArray())
            foreach (var name in new[] { "p0", "p19", "p20", "p29" })
                AssertSame(row, name);

        // Twelve shapes (more than are kept), read in turn: each row still reads its own fields.
        var rows = Enumerable.Range(0, 12).Select(s =>
            "{" + string.Join(',', Enumerable.Range(0, 16 + s).Select(i => $"\"s{(i + s) % (16 + s)}\":{s * 1000 + i}")) + "}");
        using var document = JsonDocument.Parse("[" + string.Join(',', rows) + "]");
        JsonFields.Register(document, readsBeforeIndex: 1);
        for (int pass = 0; pass < 2; pass++)
            foreach (var row in document.RootElement.EnumerateArray())
                foreach (var name in new[] { "s0", "s5", "s15", "s20", "s27", "x" })
                    AssertSame(row, name);

        var built = JsonFields.Kept(JsonSerializer.SerializeToElement(
            Enumerable.Range(0, 20).ToDictionary(i => $"_k{i}", i => i * 3)));
        foreach (var name in new[] { "_k0", "_k19", "_k20" }) AssertSame(built, name);
    }

    [Fact]
    public void NamesThatDoNotDecodeReadAsBefore()
    {
        // A row with a lone surrogate escape among its names, and a lone surrogate asked of an ordinary row.
        var fields = string.Join(',', Enumerable.Range(0, 20).Select(i => $"\"f{i}\":{i}"));
        // The raw string keeps the six characters \uD800: a JSON escape that decodes to no valid UTF-16 name.
        using var document = JsonDocument.Parse($$"""[{"\uD800":0,{{fields}},"good":1},{{{fields}}}]""");
        JsonFields.Register(document);
        var rows = document.RootElement.EnumerateArray().ToArray();
        var lone = new string((char)0xD800, 1);
        for (int read = 0; read < JsonFields.ReadsBeforeIndex + 2; read++)
        {
            AssertSame(rows[0], "good");
            AssertSame(rows[1], "f7");
            var expected = Record.Exception(() => rows[1].TryGetProperty(lone, out _));
            var actual = Record.Exception(() => rows[1].TryGetField(lone, out _));
            Assert.IsAssignableFrom<ArgumentException>(expected);
            Assert.Equal(expected.GetType(), actual?.GetType());
        }
    }

    private static void AssertSame(JsonElement obj, string name)
    {
        bool expected = obj.TryGetProperty(name, out var want);
        Assert.Equal(expected, obj.TryGetField(name, out var got));
        if (expected) Assert.Equal(want.GetRawText(), got.GetRawText());
    }
}
