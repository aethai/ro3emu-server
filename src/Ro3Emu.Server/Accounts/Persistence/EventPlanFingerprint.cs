using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ro3Emu.Server.Accounts.Persistence;

/// <summary>Bind replay to the detached command values, never to caller-side apply callbacks.
/// Only concrete plan fields are included: writer revision expectations are checked separately.
/// Field names and types intentionally make incompatible command versions refuse an old replay.
/// </summary>
internal static class EventPlanFingerprint
{
    internal static string Capture(RoleItemPlan plan) => Hash(plan.Guards, plan.Parts);

    /// <summary>SHA-256 (hex) of the JSON of [guards, parts]; the bytes hashed are the stored request fingerprint's input.</summary>
    internal static string Hash(object? guards, object? parts)
    {
        using var stream = new MemoryStream(1024);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            Write(writer, guards, 0);
            Write(writer, parts, 0);
            writer.WriteEndArray();
        }
        // The stream's own buffer, not a ToArray copy: the same bytes.
        return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
    }

    /// <summary>A type's fingerprinted fields in their written order, with the property names already encoded. Pure
    /// reflection metadata, the same for every host, so one process-wide cache serves all (it holds no game state).</summary>
    private sealed record FieldOrder(JsonEncodedText TypeName, (FieldInfo Field, JsonEncodedText Name)[] Fields);

    private static readonly ConcurrentDictionary<Type, FieldOrder> Orders = new();

    private static FieldOrder OrderOf(Type type)
    {
        var fields = new List<FieldInfo>();
        for (Type? current = type; current is not null && current != typeof(DbPlan) && current != typeof(object); current = current.BaseType)
            fields.AddRange(current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        // Guard plans retain revision captures for admission, not as business command values.
        // A fresh capture of an unchanged guarded blob must replay after an unrelated part advances.
        return new FieldOrder(JsonEncodedText.Encode(type.FullName!), [.. fields
            .OrderBy(field => field.DeclaringType!.FullName + "/" + field.Name, StringComparer.Ordinal)
            .Where(field => field.FieldType != typeof(RoleRevisionVector) && field.FieldType != typeof(OwnerRevisionValue)
                && field.FieldType != typeof(OwnerRevisionValue?))
            .Select(field => (field, JsonEncodedText.Encode(field.DeclaringType!.FullName + "/" + field.Name)))]);
    }

    private static readonly JsonEncodedText TypeProperty = JsonEncodedText.Encode("type");

    private static void Write(Utf8JsonWriter writer, object? value, int depth)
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
                writer.WriteStartArray(); Write(writer, entry.Key, depth + 1); Write(writer, entry.Value, depth + 1); writer.WriteEndArray();
            }
            writer.WriteEndArray();
            return;
        }
        if (value is IEnumerable sequence)
        {
            writer.WriteStartArray();
            foreach (var item in sequence) Write(writer, item, depth + 1);
            writer.WriteEndArray();
            return;
        }
        if (type.Assembly != typeof(DbPlan).Assembly && !type.IsValueType)
            throw new InvalidDataException("Unsupported detached event value: " + type.FullName);
        var order = Orders.GetOrAdd(type, OrderOf);
        writer.WriteStartObject();
        writer.WriteString(TypeProperty, order.TypeName);
        foreach (var (field, name) in order.Fields)
        {
            writer.WritePropertyName(name);
            Write(writer, field.GetValue(value), depth + 1);
        }
        writer.WriteEndObject();
    }
}
