using System.Text.Json;

namespace DangerouslyOffline.Core;

// Strict readers for the JSON bodies of the game's requests (docs/contracts/core-state/NativeJson.md).
internal static class NativeJson {
    private const int DepthLimit = 24;

    internal static JsonDocument Parse(byte[] body) {
        var options = new JsonDocumentOptions { MaxDepth = DepthLimit, AllowDuplicateProperties = false };
        try
        {
            return JsonDocument.Parse(body, options);
        }
        catch (JsonException)
        {
            // Preserve syntax and depth failures. Only valid JSON can fail solely on duplicate names.
            options.AllowDuplicateProperties = true;
            using var syntaxCheck = JsonDocument.Parse(body, options);
            throw new InvalidDataException("Duplicate native JSON field.");
        }
    }

    /// <summary>Passes only a JSON object whose every member name is one of <paramref name="allowed"/> (exact case).</summary>
    internal static void Fields(JsonElement value, params string[] allowed) {
        var accepted = value.ValueKind == JsonValueKind.Object;
        if (accepted)
            foreach (var member in value.EnumerateObject())
                if (Array.IndexOf(allowed, member.Name) < 0) { accepted = false; break; }
        if (!accepted) throw new InvalidDataException("Unsupported native JSON fields.");
    }

    internal static JsonElement Field(JsonElement value, string name)
    {
        if (value.TryGetProperty(name, out var member)) return member;
        throw new InvalidDataException("Missing native JSON field.");
    }

    internal static ulong U64(JsonElement value, string name) {
        var member = Field(value, name);
        if (member.ValueKind == JsonValueKind.Number && member.TryGetUInt64(out var result)) return result;
        throw new InvalidDataException("Expected native unsigned integer.");
    }

    internal static uint U32(JsonElement value, string name) {
        var result = U64(value, name);
        if (result > uint.MaxValue) throw new InvalidDataException("Native integer exceeds UInt32.");
        return (uint)result;
    }

    internal static bool Boolean(JsonElement value, string name) =>
        Field(value, name).ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDataException("Expected native Boolean.")
        };

    internal static string Text(JsonElement value, string name, int maximum) {
        var member = Field(value, name);
        if (member.ValueKind == JsonValueKind.String)
        {
            var result = member.GetString()!;
            if (result.Length <= maximum && !result.Any(char.IsControl)) return result;
        }
        throw new InvalidDataException("Expected bounded native text.");
    }
}
