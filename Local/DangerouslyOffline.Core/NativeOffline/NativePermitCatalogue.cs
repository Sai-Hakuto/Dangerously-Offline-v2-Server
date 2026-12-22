using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>One set of definitions for client jump locks, the permit shop, grants, travel policies and the pilot editor.
/// Supplying an explicit empty catalogue is meaningful. Only an absent catalogue uses the shipped fallback.</summary>
internal static class NativePermitCatalogue
{
    internal const string Route = "/2.0/elite/resources/permits";
    private static readonly Lazy<NativeDataReply> bundled = new(Load);
    private static readonly ConditionalWeakTable<string, HashSet<ulong>> indexes = new();

    internal static NativeDataReply Resolve(AccountState account, NativeReferenceLibrary library,
        NativeReferenceLibrary law, SharedGalaxyStore? shared, NativeUniverseResources? resources)
    {
        var staged = (NativeContentBuild.LawAndDisorder(account) ? law.Read(Route) : null)
            ?? shared?.Definition(Route) ?? library.Read(Route);
        if (staged is not null) return staged;
        if (account.NativeProfile.PermitDefinitions is { } imported) return NativeDataReply.Json(imported);
        return resources?.Permits.Count > 0 ? Reply(resources.Permits) : bundled.Value;
    }

    internal static IReadOnlySet<ulong> Systems(string document) =>
        indexes.GetValue(document, static source => NativePermitShop.CatalogueSystems(source).Values.SelectMany(a => a).ToHashSet());

    /// <summary>The systems the catalogue keeps this commander out of: listed by a permit they do not hold (each one, when several list the same system).</summary>
    internal static Func<ulong, bool> Locks(AccountState account, string document)
    {
        // Collected once: an imported or workspace catalogue is a new string at every read, which no cache keyed by the string finds again.
        var closed = NativePermitShop.CatalogueSystems(document).Where(rule => !NativePermitShop.Owns(account, rule.Key)).SelectMany(rule => rule.Value).ToHashSet();
        return closed.Contains;
    }

    private static NativeDataReply Reply(IEnumerable<NativePermitDefinition> definitions) =>
        NativeDataReply.Json(new { permits = definitions.ToDictionary(r => r.Id.ToString(CultureInfo.InvariantCulture), r => r.Public()) });

    private static NativeDataReply Load()
    {
        // The 4.5 survey contains only permit IDs and system addresses. No imported names, player records or grants.
        var assembly = typeof(NativePermitCatalogue).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(".permit-systems.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException("Missing packaged permit catalogue.");
        using var json = JsonDocument.Parse(stream);
        var definitions = new List<NativePermitDefinition>();
        foreach (var row in json.RootElement.EnumerateObject())
        {
            var id = uint.Parse(row.Name, NumberStyles.None, CultureInfo.InvariantCulture);
            var title = NativePermitShop.FindOffer(id)?.Name ?? NativePermitShop.FindClosed(id)?.Name ?? "";
            definitions.Add(new NativePermitDefinition
            {
                Id = id,
                Description = Convert.ToHexStringLower(Encoding.UTF8.GetBytes(title)),
                Systems = row.Value.EnumerateArray().Select(n => n.GetUInt64()).ToArray()
            });
        }
        new NativeUniverseResources { Permits = definitions }.Validate();
        var document = Reply(definitions);
        using var validated = JsonDocument.Parse(document.Payload);
        NativeReferenceLibrary.ValidatePermits(validated.RootElement);
        return document;
    }
}
