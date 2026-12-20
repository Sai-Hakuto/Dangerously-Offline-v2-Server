using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// Opt-in private product entitlements (<c>EDO_ENTITLEMENTS=&lt;path&gt;</c>, schema <c>edo-entitlements/1</c>: <c>{"schema":..., "skus":[...]}</c>):
/// the owner's own product and cosmetic SKUs as the official server listed them in the RPC14 self reply (extracted from private captures
/// by testing_tools/living-world/backend/extract_entitlements.py into the workspace native-resources, outside Git).
/// <para>They join <see cref="NativeCosmetics"/>' entitlement set FIRST, so they reach every reader (GET /2.0/elite/user &lt;sku&gt;, the RPC14
/// self reply, the override-98 keys, the store owned flags) and the 256-string RPC14 bound never drops them (the nine capabilities stay last).
/// EVIDENCE: the official vector held 182-190 SKUs before the nine capabilities (full-20261031-044401 .. full-20261101-072857).</para>
/// <para>EVIDENCE (research authored-bodies-334925.md section 9): LoadGame "Odyssey" does not read these; it reads GameSeason and the
/// override-98 SPACE_LEGS key. POLICY: absent variable = no product SKU (the previous behaviour); an unreadable or invalid pack is logged and
/// ignored, never fatal; the consumable ship-bundle rule of NativeCosmetics still applies to these SKUs.</para>
/// </summary>
internal static class NativeProductEntitlements
{
    internal const string Variable="EDO_ENTITLEMENTS";
    internal const string Schema="edo-entitlements/1";
    /// <summary>Private bounds: the official vector is far below them.</summary>
    internal const int MaximumSkus=1024,MaximumFileBytes=1024*1024;

    /// <summary>The pack named by <see cref="Variable"/>; empty when unset.</summary>
    internal static IReadOnlyList<string> FromEnvironment()=>Load(Environment.GetEnvironmentVariable(Variable));

    /// <summary>The distinct valid SKUs of the pack at <paramref name="path"/> in file order; empty for a null/blank path or an invalid pack
    /// (logged, without SKU names).</summary>
    internal static IReadOnlyList<string> Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return [];
        string? reason=null;
        try
        {
            var file=new FileInfo(path);
            if(!file.Exists)reason="missing";
            else if(file.Length>MaximumFileBytes)reason="too-large";
            else
            {
                using var document=JsonDocument.Parse(File.ReadAllBytes(file.FullName));var root=document.RootElement;
                if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("schema",out var schema)||schema.ValueKind!=JsonValueKind.String||schema.GetString()!=Schema)
                    reason="schema";
                else if(!root.TryGetProperty("skus",out var list)||list.ValueKind!=JsonValueKind.Array)reason="skus";
                else if(list.GetArrayLength()>MaximumSkus)reason="too-many";
                else
                {
                    var skus=new List<string>();var seen=new HashSet<string>(StringComparer.Ordinal);var invalid=0;
                    foreach(var item in list.EnumerateArray())
                    {
                        if(item.ValueKind==JsonValueKind.String&&item.GetString() is {} sku&&NativeStoreServices.ValidSku(sku)
                            &&!NativeUserXml.Capabilities.Contains(sku,StringComparer.Ordinal))
                        {if(seen.Add(sku))skus.Add(sku);}
                        else invalid++;
                    }
                    DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.cosmetics","entitlements.pack.loaded",
                        "Private product entitlements loaded (opt-in).",new Dictionary<string,string?>{["skus"]=skus.Count.ToString(),["skipped"]=invalid.ToString()});
                    return skus;
                }
            }
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {reason=error.GetType().Name;}
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","business.cosmetics","entitlements.pack.invalid",
            "The private product entitlement pack is unusable; no product SKU is served.",new Dictionary<string,string?>{["reason"]=reason});
        return [];
    }
}
