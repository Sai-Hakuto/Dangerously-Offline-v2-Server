using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace DangerouslyOffline.Core;

/// <summary>
/// The two lists compiled into this assembly as JSON resources: the item list of the management editors and the material rows of a
/// new native save. Contract: docs/contracts/core-state/BundledData.md.
/// </summary>
public static class BundledData {
    private static readonly Lazy<CatalogEntry[]> items = new(() => Rows<CatalogEntry>("catalog.json"), LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<NativeMaterialStack[]> materials = new(() => Rows<NativeMaterialStack>("native-materials.json"), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Local/data/catalog.json in file order; the same instance on every call.</summary>
    public static IReadOnlyList<CatalogEntry> Catalog => items.Value;

    /// <summary>Local/data/native-materials.json in file order; the same instance on every call.</summary>
    public static IReadOnlyList<NativeMaterialStack> NativeMaterials => materials.Value;

    // The resource is the first one whose manifest name ends with a dot and the file name. No such resource, or JSON null, is an empty list.
    private static TRow[] Rows<TRow>(string fileName) {
        var owner = typeof(BundledData).Assembly;
        var suffix = "." + fileName;
        string? resource = null;
        foreach (var candidate in owner.GetManifestResourceNames())
            if (candidate.EndsWith(suffix, StringComparison.Ordinal)) { resource = candidate; break; }
        if (resource is null) return [];
        using var content = owner.GetManifestResourceStream(resource);
        if (content is null) return [];
        var shape = (JsonTypeInfo<TRow[]>)Wire.Json.GetTypeInfo(typeof(TRow[]));
        return JsonSerializer.Deserialize(content, shape) ?? [];
    }
}
