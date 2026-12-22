using System.Globalization;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

// One material kind a save knows: what it is, how much fits and how much is held.
public sealed record NativeMaterialStack(
    uint Id, string Name, string Type, int Capacity, int Quantity) : StateRecord;

// The material rows of a save: their check, the way inventory quantities reach them and their game document.
internal static class NativeMaterials
{
    private const int MostRows = 1024, MostNameLength = 160, MostCapacity = 1000;

    private static ArgumentException Refuse(string what) => new("Native materials: " + what + ".");

    private static string Key(uint id) => id.ToString(CultureInfo.InvariantCulture);

    internal static void Validate(IReadOnlyList<NativeMaterialStack> rows)
    {
        if (rows is null || rows.Count > MostRows) throw Refuse("the rows are missing or too many");
        var seen = new HashSet<uint>();
        foreach (var row in rows)
        {
            if (row is null || row.Id == 0 || !seen.Add(row.Id)) throw Refuse("every row needs its own identity");
            if (string.IsNullOrWhiteSpace(row.Name) || row.Name.Length > MostNameLength || row.Name.Any(char.IsControl)) throw Refuse("a row has no usable name");
            if (row.Type is not ("Raw" or "Encoded" or "Manufactured")) throw Refuse("a row has an unknown type");
            if (row.Capacity is < 1 or > MostCapacity) throw Refuse("a capacity is outside 1 to 1000");
            if (row.Quantity < 0 || row.Quantity > row.Capacity) throw Refuse("a quantity is outside its capacity");
        }
    }

    internal static IReadOnlyList<NativeMaterialStack> Apply(IReadOnlyList<NativeMaterialStack> baseline, CommanderState commander)
    {
        Validate(baseline);
        if (commander?.Materials is not { } held) throw Refuse("the inventory has no material list");
        var types = new Dictionary<string, string>(baseline.Count, StringComparer.Ordinal);
        foreach (var row in baseline) types[Key(row.Id)] = row.Type;

        var quantities = new Dictionary<string, int>(held.Count, StringComparer.Ordinal);
        foreach (var entry in held)
        {
            if (entry?.Id is null || !types.TryGetValue(entry.Id, out var type) || !string.Equals(type, entry.Category, StringComparison.Ordinal))
                throw Refuse("the inventory names a material the save does not know");
            if (!quantities.TryAdd(entry.Id, entry.Quantity)) throw Refuse("the inventory names a material twice");
        }

        var result = new NativeMaterialStack[baseline.Count];
        for (var position = 0; position < result.Length; position++)
            result[position] = baseline[position] with { Quantity = quantities.GetValueOrDefault(Key(baseline[position].Id)) };
        Validate(result);
        return result;
    }

    /// <summary>
    /// The captured reply member <c>microresources</c>: <c>{inventory:{id:{id,type,capacity,qty}},discovered:{}}</c>. Zero-quantity rows are
    /// kept, as officially. Discovery times are not tracked locally; discovered is the save's empty collection.
    /// </summary>
    internal static JsonObject Document(IReadOnlyList<NativeMaterialStack> rows)
    {
        var inventory = new JsonObject();
        foreach (var row in rows)
            inventory[Key(row.Id)] = new JsonObject { ["id"] = row.Id, ["type"] = row.Type, ["capacity"] = row.Capacity, ["qty"] = row.Quantity };
        return new JsonObject { ["inventory"] = inventory, ["discovered"] = new JsonObject() };
    }

    // Puts the rows into the "microresources" member of a savegame document; whatever else is there keeps its text.
    internal static string Compose(string document, IReadOnlyList<NativeMaterialStack> rows)
    {
        if (rows is { Count: 0 }) return document;
        Validate(rows);
        var root = JsonNode.Parse(document) as JsonObject;
        if (root?["microresources"] is not JsonObject microresources) throw Refuse("the document has no microresources object");
        var inventory = Document(rows)["inventory"]!;
        inventory.Parent!.AsObject().Remove("inventory");
        microresources["inventory"] = inventory;
        return root.ToJsonString();
    }
}
