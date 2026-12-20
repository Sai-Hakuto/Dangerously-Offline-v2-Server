using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core;

/// <summary>
/// Write-only JSON encoder behind <see cref="NativeDataReply.Json"/>. It walks the value by its run-time type and, for projections
/// declared in this assembly, by their public getters, so it needs no serializer metadata under NativeAOT (the assembly is rooted by
/// the publishing projects). Contract: docs/contracts/core-data/NativeDataJson.md.
/// </summary>
internal static class NativeDataJson
{
    private const int DeepestLevel = 32;
    private const int LongestSequence = 200_000;
    private const int LargestDocument = 8 * 1024 * 1024;
    private static readonly Assembly Own = typeof(NativeDataJson).Assembly;

    internal static string Serialize(object? value)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Emit(writer, value, 0);
            writer.Flush();
        }
        if (buffer.WrittenCount > LargestDocument) throw new InvalidDataException("The reply document is larger than the local bound allows.");
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void Emit(Utf8JsonWriter writer, object? value, int level)
    {
        if (level > DeepestLevel) throw new InvalidDataException("The reply document is nested deeper than the local bound allows.");
        switch (value)
        {
            case null: writer.WriteNullValue(); return;
            case JsonElement element: element.WriteTo(writer); return;
            case JsonNode node: node.WriteTo(writer); return;
            case string text: writer.WriteStringValue(text); return;
            case bool flag: writer.WriteBooleanValue(flag); return;
            case byte number: writer.WriteNumberValue((uint)number); return;
            case sbyte number: writer.WriteNumberValue((int)number); return;
            case short number: writer.WriteNumberValue((int)number); return;
            case ushort number: writer.WriteNumberValue((uint)number); return;
            case int number: writer.WriteNumberValue(number); return;
            case uint number: writer.WriteNumberValue(number); return;
            case long number: writer.WriteNumberValue(number); return;
            case ulong number: writer.WriteNumberValue(number); return;
            case float number: writer.WriteNumberValue(number); return;
            case double number: writer.WriteNumberValue(number); return;
            case decimal number: writer.WriteNumberValue(number); return;
            case DateTimeOffset moment: writer.WriteStringValue(moment); return;
            case DateTime moment: writer.WriteStringValue(moment); return;
            case IDictionary map: EmitMap(writer, map, level); return;
            case IEnumerable sequence: EmitSequence(writer, sequence, level); return;
            default: EmitProjection(writer, value, level); return;
        }
    }

    private static void EmitMap(Utf8JsonWriter writer, IDictionary map, int level)
    {
        writer.WriteStartObject();
        var entries = map.GetEnumerator();
        try
        {
            while (entries.MoveNext())
            {
                var name = Convert.ToString(entries.Key, CultureInfo.InvariantCulture)
                    ?? throw new InvalidDataException("A reply dictionary key has no text form.");
                writer.WritePropertyName(name);
                Emit(writer, entries.Value, level + 1);
            }
        }
        finally
        {
            (entries as IDisposable)?.Dispose();
        }
        writer.WriteEndObject();
    }

    private static void EmitSequence(Utf8JsonWriter writer, IEnumerable sequence, int level)
    {
        writer.WriteStartArray();
        var written = 0;
        foreach (var item in sequence)
        {
            if (written == LongestSequence) throw new InvalidDataException("A reply sequence is longer than the local bound allows.");
            written++;
            Emit(writer, item, level + 1);
        }
        writer.WriteEndArray();
    }

    private static void EmitProjection(Utf8JsonWriter writer, object value, int level)
    {
        var type = value.GetType();
        if (type.Assembly != Own) throw new InvalidDataException("Only projections declared by the core can be written to a reply: " + type.FullName);
        writer.WriteStartObject();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length != 0) continue;
            if (property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always }) continue;
            var declared = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name;
            writer.WritePropertyName(declared ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name));
            Emit(writer, property.GetValue(value), level + 1);
        }
        writer.WriteEndObject();
    }
}
