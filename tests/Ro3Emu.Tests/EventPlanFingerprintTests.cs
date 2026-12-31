using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>
/// The request fingerprint of an event plan is stored and compared on replay, so a faster capture must hash the same
/// bytes. The legacy capture below is the implementation the stored fingerprints came from, kept verbatim.
/// </summary>
public sealed class EventPlanFingerprintTests
{
    private enum Sample { Zero, One, Ten = 10 }

    public static TheoryData<string> Corpus() => [.. Graphs().Keys];

    private static Dictionary<string, (object? Guards, object? Parts)> Graphs() => new()
    {
        ["empty"] = (Array.Empty<DbPlan>(), Array.Empty<DbPlan>()),
        ["nulls"] = (null, null),
        ["plans"] = (new DbPlan[] { new AuctionBonusClaimPlan(42, "bonus/1") },
            new DbPlan[] { new AccountBanWritePlan("acc", "reason \"quoted\" <b>&", 1, null, "gm"),
                new AccountTokenPlan("kind", "acc", "tok", 2, 3), new AccountBanWritePlan("ążć", "é", -1, 7, "x") }),
        ["values"] = (new object?[] { new AwardGrant(132, 3), new AwardGrant(1, -2, 1, 99), null, Sample.Ten, (byte)7, 'c',
            1.5d, 2.25f, 10.75m, new DateTime(2026, 12, 2, 1, 2, 3, DateTimeKind.Utc), new DateTimeOffset(2026, 12, 2, 1, 2, 3, TimeSpan.FromHours(1)),
            Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"), new byte[] { 0, 1, 255 }, "text", long.MaxValue, true },
            new object?[] { new EconomyAsset(EconomyAssetKind.Item, 5, "e"), new InvItem { Guid = 9, Entry = 10, Stack = 3, Pack = 1, Grid = 2 } }),
        ["dictionaries"] = (new Dictionary<long, long> { [10] = 1, [2] = 2, [-1] = 3, [100] = 4 },
            new object[] { new Dictionary<string, int> { ["b"] = 1, ["a"] = 2, ["B"] = 3, ["ą"] = 4 },
                new Dictionary<int, List<AwardGrant>> { [3] = [new(1, 1)], [20] = [], [1] = [new(2, 2), new(3, 3)] } }),
        ["nested"] = (new List<object?> { new List<object?> { new List<long> { 1, 2 }, null }, new[] { Sample.One, Sample.Zero } },
            new object[] { new List<InvItem> { new() { Guid = 1 }, new() { Guid = 2, Entry = 3 } } }),
    };

    [Theory]
    [MemberData(nameof(Corpus))]
    public void FasterCaptureHashesTheSameBytesAsTheStoredFingerprints(string name)
    {
        var (guards, parts) = Graphs()[name];
        Assert.Equal(LegacyHash(guards, parts), EventPlanFingerprint.Hash(guards, parts));
        Assert.Equal(LegacyHash(guards, parts), EventPlanFingerprint.Hash(guards, parts)); // and again, from the cache
    }

    /// <summary>The digest the pre-cache capture gave this fixture, written out, so a change to both captures above (or to the
    /// JSON encoder they share) cannot pass unnoticed. Primary-constructor plans carry compiler-generated field names.</summary>
    [Fact]
    public void ARealPlanStillHashesToItsStoredDigest()
    {
        var (guards, parts) = Graphs()["plans"];
        Assert.Equal("5CAE62C81DD5A2AFF51521DEFA93C6266A601199716D9C9195A6A8BD3D968B00", EventPlanFingerprint.Hash(guards, parts));
    }

    [Fact]
    public void LargePlansAndOversizedTokensMatchTheStoredFormat()
    {
        var items = Enumerable.Range(1, 512).Select(i => new InvItem { Guid = i, Entry = i, Stack = 1 }).ToArray();
        object[] parts = [items, new string('ą', 90000), new byte[100000], items, "tail"];
        Assert.Equal(LegacyHash(null, parts), EventPlanFingerprint.Hash(null, parts));
    }

    private static string LegacyHash(object? guards, object? parts)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            LegacyWrite(writer, guards, 0);
            LegacyWrite(writer, parts, 0);
            writer.WriteEndArray();
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    private static void LegacyWrite(Utf8JsonWriter writer, object? value, int depth)
    {
        if (depth > 32) throw new InvalidDataException("Event plan value graph is too deep.");
        if (value is null) { writer.WriteNullValue(); return; }
        var type = value.GetType();
        if (value is string text) { writer.WriteStringValue(text); return; }
        if (value is byte[] bytes) { writer.WriteBase64StringValue(bytes); return; }
        if (type.IsPrimitive || type.IsEnum || value is decimal or Guid or DateTime or DateTimeOffset)
        {
            JsonSerializer.Serialize(writer, value, type);
            return;
        }
        if (value is Delegate || value is IDisposable || value is Type)
            throw new InvalidDataException("Event plans may only capture detached values: " + type.FullName);
        if (value is IDictionary dictionary)
        {
            var entries = new List<DictionaryEntry>();
            var cursor = dictionary.GetEnumerator();
            while (cursor.MoveNext()) entries.Add(cursor.Entry);
            writer.WriteStartArray();
            foreach (DictionaryEntry entry in entries
                         .OrderBy(entry => JsonSerializer.Serialize(entry.Key, entry.Key.GetType()), StringComparer.Ordinal))
            {
                writer.WriteStartArray(); LegacyWrite(writer, entry.Key, depth + 1); LegacyWrite(writer, entry.Value, depth + 1); writer.WriteEndArray();
            }
            writer.WriteEndArray();
            return;
        }
        if (value is IEnumerable sequence)
        {
            writer.WriteStartArray();
            foreach (var item in sequence) LegacyWrite(writer, item, depth + 1);
            writer.WriteEndArray();
            return;
        }
        if (type.Assembly != typeof(DbPlan).Assembly && !type.IsValueType)
            throw new InvalidDataException("Unsupported detached event value: " + type.FullName);
        writer.WriteStartObject();
        writer.WriteString("type", type.FullName);
        var fields = new List<FieldInfo>();
        for (Type? current = type; current is not null && current != typeof(DbPlan) && current != typeof(object); current = current.BaseType)
            fields.AddRange(current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        foreach (var field in fields.OrderBy(field => field.DeclaringType!.FullName + "/" + field.Name, StringComparer.Ordinal))
        {
            if (field.FieldType == typeof(RoleRevisionVector) || field.FieldType == typeof(OwnerRevisionValue)
                || field.FieldType == typeof(OwnerRevisionValue?)) continue;
            writer.WritePropertyName(field.DeclaringType!.FullName + "/" + field.Name);
            LegacyWrite(writer, field.GetValue(value), depth + 1);
        }
        writer.WriteEndObject();
    }
}
