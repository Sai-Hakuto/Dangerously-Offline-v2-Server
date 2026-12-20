using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The client's scenario definition table (client build 334925, the five <c>.scenariodata</c> archives; extract <c>Local/data/scenario-definitions.json</c>,
/// built by <c>testing_tools/scenario-definitions/make_scenario_definitions.py</c> from branch development's <c>scenario-data.json</c>).
/// <para>PROVEN (docs/missions/REMAINING-2026-11-21.md section 1, branch development): every name the client can request with RPC136 is a
/// definition: the Lua script the server starts, the start distance and the script's parameters. 284 entries; 283 name a script (<c>tg_aftermath</c> names
/// none and keeps the identity answer). The table's keys are lowercase (the client's resource index); the wire names are mixed case, so the lookup ignores
/// case. Two recorded pairs agree with the table: <c>LUA_USS_PowerPlay_Convoy_Encounter_NOP_Traders_AmbushNOP_Timer</c> → <c>USS_PowerPlay_Convoy_Encounter</c>
/// (full-20261027-004142) and <c>POIScenario_Watson_Wreckage_Buggy_01_Medium</c> → <c>POI_Abandoned_Buggy</c> (full-20261119-211907, -221015).</para>
/// <para>Only identifiers and numbers are embedded: the script names of every definition, and the parameters of the scripts this server runs
/// (<see cref="ThargoidSignalScript"/>, the POI salvage scripts of <see cref="ItemEncounterScript"/>).</para>
/// </summary>
internal static class ScenarioDefinitions
{
    internal const string ResourceName="scenario-definitions.json";
    /// <summary>One definition: the request name (lowercase), the server script, the start distance (m) and the parameters (numbers or strings).</summary>
    internal sealed record Definition(string Name,string Script,double Distance,IReadOnlyDictionary<string,double> Numbers,IReadOnlyDictionary<string,string> Strings)
    {
        /// <summary>An integer parameter (the table's kind 3; a kind-7 float is truncated), or <paramref name="fallback"/>.</summary>
        internal int Int(string name,int fallback)=>Numbers.TryGetValue(name,out var value)&&double.IsFinite(value)?(int)Math.Clamp(value,int.MinValue,int.MaxValue):fallback;
        /// <summary>A number parameter, or <paramref name="fallback"/>.</summary>
        internal double Number(string name,double fallback)=>Numbers.TryGetValue(name,out var value)&&double.IsFinite(value)?value:fallback;
    }

    private static readonly Lazy<FrozenDictionary<string,Definition>> table=new(()=>Load(ReadResource()),LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Every definition with a script, keyed by the request name ignoring case.</summary>
    internal static IReadOnlyDictionary<string,Definition> All=>table.Value;
    /// <summary>The definition of a requested name (case ignored), or null.</summary>
    internal static Definition? Find(string requested)=>requested.Length is >0 and <=256&&table.Value.TryGetValue(requested,out var found)?found:null;

    private static string ReadResource()
    {
        var owner=typeof(ScenarioDefinitions).Assembly;
        var resource=owner.GetManifestResourceNames().FirstOrDefault(name=>name.EndsWith("."+ResourceName,StringComparison.Ordinal))
            ??throw new InvalidOperationException("The scenario definition table is not embedded.");
        using var stream=owner.GetManifestResourceStream(resource)??throw new InvalidOperationException("The scenario definition table is not readable.");
        using var reader=new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Parses the table (schema 1). Malformed rows are skipped; a duplicate key (case ignored) keeps the first.</summary>
    internal static FrozenDictionary<string,Definition> Load(string json)
    {
        using var document=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=8});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("schema",out var schema)||schema.GetInt32()!=1
            ||!root.TryGetProperty("definitions",out var definitions)||definitions.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("Unsupported scenario definition table.");
        var rows=new Dictionary<string,Definition>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in definitions.EnumerateObject())
        {
            if(entry.Value.ValueKind!=JsonValueKind.Object||!entry.Value.TryGetProperty("script",out var script)||script.ValueKind!=JsonValueKind.String
                ||script.GetString() is not {Length:>0 and <=128} name||rows.ContainsKey(entry.Name))continue;
            var distance=entry.Value.TryGetProperty("distance",out var d)&&d.ValueKind==JsonValueKind.Number?d.GetDouble():0;
            var numbers=new Dictionary<string,double>(StringComparer.Ordinal);var strings=new Dictionary<string,string>(StringComparer.Ordinal);
            if(entry.Value.TryGetProperty("params",out var parameters)&&parameters.ValueKind==JsonValueKind.Object)
                foreach(var p in parameters.EnumerateObject())
                {
                    if(p.Value.ValueKind==JsonValueKind.Number)numbers[p.Name]=p.Value.GetDouble();
                    else if(p.Value.ValueKind==JsonValueKind.String)strings[p.Name]=p.Value.GetString()!;
                }
            rows[entry.Name]=new(entry.Name.ToLowerInvariant(),name,distance,numbers,strings);
        }
        return rows.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A number for a log line (invariant).</summary>
    internal static string Text(double value)=>value.ToString("0.###",CultureInfo.InvariantCulture);
}
