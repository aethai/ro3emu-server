using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Romsg;

namespace Ro3Emu.LoadTest;

/// <summary>
/// Makes load-test roles look like a long-played account, so per-kill costs that grow with account state show up:
/// <see cref="ItemIds"/> picks the items S10 grants in setup (--age-items), and <see cref="AgeDatabase"/> (--age-db, run
/// offline while the server is stopped) fills every role of a bot prefix with a full monster Codex and collected cards.
/// </summary>
internal static class AgedAccounts
{
    /// <summary>ItemConfig _iType 1: a currency (RoleProgress.Currency), not a bag row.</summary>
    private const int Currency = 1;

    /// <summary>Half unstackable equipment (one row each), half stackable goods, by item id, from ItemConfig.</summary>
    public static int[] ItemIds(string repositoryRoot, int count)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repositoryRoot, "data", "config", "ItemConfig.json")));
        var rows = doc.RootElement.EnumerateObject().Select(p => p.Value).ToArray();
        static int I(JsonElement row, string name) => row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        var equipment = rows.Where(r => I(r, "_iStackLimit") == 1 && I(r, "_iEquipPart") > 0 && I(r, "_iLevelNeed") <= 99)
            .Select(r => I(r, "_iID")).Where(id => id > 0).Order().Take(count / 2);
        var goods = rows.Where(r => I(r, "_iStackLimit") > 1 && I(r, "_iIsUse") == 0 && I(r, "_iType") != Currency)
            .Select(r => I(r, "_iID")).Where(id => id > 0).Order().Take(count - count / 2);
        return [.. equipment.Concat(goods)];
    }

    /// <summary>--age-db DB --prefix NAME [--codex-monsters N] [--codex-cards N] [--data DIR]</summary>
    public static void AgeDatabase(string[] args)
    {
        string Arg(string name, string? fallback = null)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback ?? throw new ArgumentException(name + " required");
        }
        string db = Arg("--age-db"), prefix = Arg("--prefix");
        int monsters = int.Parse(Arg("--codex-monsters", "1000"), CultureInfo.InvariantCulture);
        int cards = int.Parse(Arg("--codex-cards", "300"), CultureInfo.InvariantCulture);
        string data = Arg("--data", Path.Combine(Environment.CurrentDirectory, "data"));

        using var npcDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data, "config", "NPCConfig.json")));
        int[] wild = [.. npcDoc.RootElement.EnumerateObject()
            .Where(p => p.Value.TryGetProperty("_iWildMonsters", out var w) && w.ValueKind == JsonValueKind.Number && w.GetInt32() == 1)
            .Select(p => int.Parse(p.Name, CultureInfo.InvariantCulture)).Order().Take(monsters)];
        using var cardDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data, "config", "CardConfig.json")));
        var cardRows = cardDoc.RootElement.ValueKind == JsonValueKind.Array
            ? cardDoc.RootElement.EnumerateArray().ToArray() : [.. cardDoc.RootElement.EnumerateObject().Select(p => p.Value)];
        int[] cardIds = [.. cardRows
            .Where(r => r.TryGetProperty("_iShowLibrary", out var s) && s.ValueKind == JsonValueKind.Number && s.GetInt32() == 1)
            .Where(r => r.TryGetProperty("_iCardID", out var c) && c.ValueKind == JsonValueKind.Number)
            .Select(r => r.GetProperty("_iCardID").GetInt32()).Where(id => id > 0).Distinct().Order().Take(cards)];

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        connection.Open();
        var roles = new List<(long Id, byte[]? Library)>();
        using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT id, library FROM role WHERE account LIKE $p ESCAPE '\\'";
            select.Parameters.AddWithValue("$p", prefix.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%");
            using var reader = select.ExecuteReader();
            while (reader.Read()) roles.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : (byte[])reader[1]));
        }
        using var tx = connection.BeginTransaction();
        foreach (var (id, blob) in roles)
        {
            var library = blob is { Length: > 0 } ? DBLibraryInfo.Parser.ParseFrom(blob) : new DBLibraryInfo();
            var random = new Random((int)id);
            foreach (int npc in wild)
                library.Monsters[npc] = new LibraryMonsterInfo { MonsterId = npc, KillCount = random.Next(50, 20000), Unlock = true };
            foreach (int card in cardIds)
                library.Cards[card] = new LibraryCardInfo { CardId = card, Unlock = true, CardStar = random.Next(1, 4) };
            using var update = connection.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE role SET library = $b WHERE id = $id";
            update.Parameters.AddWithValue("$b", library.ToByteArray());
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }
        tx.Commit();
        Console.WriteLine($"Aged {roles.Count} roles of {prefix}: {wild.Length} Codex monsters, {cardIds.Length} cards each.");
    }
}
