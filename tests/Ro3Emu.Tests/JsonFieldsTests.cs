using System.Text;
using System.Text.Json;
using Ro3Emu.Server.Data;

namespace Ro3Emu.Tests;

public class JsonFieldsTests
{
    [Fact]
    public void TheRuntimeHasTheFieldsTheIndexReads() => Assert.True(JsonFields.Enabled);

    [Fact]
    public void AnIndexedRowReadsWhatTryGetPropertyReads()
    {
        // Two rows of one shape, one of another, a duplicate name (the last wins), an escaped name and nested objects.
        var json = new StringBuilder("[");
        for (int row = 0; row < 3; row++)
        {
            json.Append(row == 0 ? "{" : ",{");
            int fields = row == 2 ? 30 : 20;
            for (int i = 0; i < fields; i++) json.Append($"\"_f{i}\":{row * 100 + i},");
            json.Append("\"_f3\":\"dup\",\"_\\u0065sc\":7,\"_nested\":{\"_f1\":-1}}");
        }
        json.Append(']');
        using var document = JsonDocument.Parse(json.ToString());
        JsonFields.Register(document);
        var rows = document.RootElement.EnumerateArray().ToArray();
        string[] names = ["_f0", "_f1", "_f3", "_f19", "_f25", "_esc", "_nested", "_missing", "_F1", ""];

        for (int pass = 0; pass < 2; pass++) // the first read builds the index, the second uses it
            foreach (var row in rows)
                foreach (var name in names)
                    AssertSame(row, name);
        foreach (var row in rows) AssertSame(row.GetProperty("_nested"), "_f1");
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

        using var array = JsonDocument.Parse("[1,2]");
        JsonFields.Register(array);
        Assert.Throws<InvalidOperationException>(() => array.RootElement.TryGetField("a", out _));
        Assert.Throws<InvalidOperationException>(() => default(JsonElement).TryGetField("a", out _));
    }

    [Fact]
    public void ManyShapesAndRowsBuiltAtRunTimeReadAsBefore()
    {
        // Twelve shapes (more than are kept), read in turn: each row still reads its own fields.
        var rows = Enumerable.Range(0, 12).Select(s =>
            "{" + string.Join(',', Enumerable.Range(0, 16 + s).Select(i => $"\"s{(i + s) % (16 + s)}\":{s * 1000 + i}")) + "}");
        using var document = JsonDocument.Parse("[" + string.Join(',', rows) + "]");
        JsonFields.Register(document);
        for (int pass = 0; pass < 2; pass++)
            foreach (var row in document.RootElement.EnumerateArray())
                foreach (var name in new[] { "s0", "s5", "s15", "s20", "s27", "x" })
                    AssertSame(row, name);

        var built = JsonFields.Kept(JsonSerializer.SerializeToElement(
            Enumerable.Range(0, 20).ToDictionary(i => $"_k{i}", i => i * 3)));
        foreach (var name in new[] { "_k0", "_k19", "_k20" }) AssertSame(built, name);
    }

    private static void AssertSame(JsonElement obj, string name)
    {
        bool expected = obj.TryGetProperty(name, out var want);
        Assert.Equal(expected, obj.TryGetField(name, out var got));
        if (expected) Assert.Equal(want.GetRawText(), got.GetRawText());
    }
}
