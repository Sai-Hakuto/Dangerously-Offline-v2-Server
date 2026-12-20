using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// The client's massacre data (Local/data/massacre-client-data.json, embedded; format edo-massacre-client-data/1, identifiers only, built by
/// testing_tools/mission-client-data/build_massacre_client_data.py from the client library 334925): the massacre traffic profiles, the massacre player
/// events, and per level the skimmer groups its archive names.
/// <para>EVIDENCE (docs/missions REMAINING-2026-11-21 section 5.2): no mission mechanism spawns skimmers (no profile, event or scenario names one); the 53
/// skimmer groups are referenced by levels, so a skimmer massacre's targets are the target settlement's own skimmers. INFERRED: a named group means a
/// spawner in that level. Odyssey settlements: Agricultural and Extraction layouts name gunskimmers, Industrial laserskimmers, Research_Bio
/// laserskimmers_shield (Small 01: none), Military bossskimmers (Medium 01 also gunskimmers_shield), Tourism none.</para>
/// </summary>
internal sealed class NativeSkimmerLevels
{
    internal const string ResourceName="massacre-client-data.json",Format="edo-massacre-client-data/1";
    private const int MaximumEntries=4096,MaximumName=128,MaximumGroups=64;
    private readonly Dictionary<string,string[]> levels;
    private NativeSkimmerLevels(IReadOnlySet<string> profiles,IReadOnlySet<string> events,Dictionary<string,string[]> levels)
    {Profiles=profiles;PlayerEvents=events;this.levels=levels;}
    /// <summary>The client's massacre traffic profiles (Massacre_&lt;Tag&gt;&lt;Easy|Medium|Hard&gt;_Maint), exact names.</summary>
    internal IReadOnlySet<string> Profiles{get;}
    /// <summary>The client's massacre player events (massacre_*_playerevent), exact names.</summary>
    internal IReadOnlySet<string> PlayerEvents{get;}
    internal int LevelCount=>levels.Count;

    private static readonly Lazy<NativeSkimmerLevels> bundled=new(()=>
    {
        var assembly=typeof(NativeSkimmerLevels).Assembly;
        var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith("."+ResourceName,StringComparison.Ordinal))
            ??throw new InvalidDataException("The massacre client data is not embedded.");
        using var stream=assembly.GetManifestResourceStream(name)!;using var document=JsonDocument.Parse(stream);
        return Parse(document.RootElement);
    });
    /// <summary>The embedded table. A malformed embedded table is a build defect and throws (the tests load it).</summary>
    internal static NativeSkimmerLevels Bundled=>bundled.Value;

    internal static NativeSkimmerLevels Parse(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format
            ||!root.TryGetProperty("profiles",out var profiles)||!root.TryGetProperty("playerEvents",out var events)||!root.TryGetProperty("skimmerLevels",out var items)
            ||items.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("Unsupported massacre client data.");
        var table=new Dictionary<string,string[]>(StringComparer.OrdinalIgnoreCase);
        foreach(var level in items.EnumerateObject())
        {
            if(table.Count>=MaximumEntries||!Plain(level.Name)||table.ContainsKey(level.Name))throw new InvalidDataException("The massacre client data has an invalid level.");
            table[level.Name]=Names(level.Value,MaximumGroups);
        }
        return new(Names(profiles,MaximumEntries).ToHashSet(StringComparer.Ordinal),Names(events,MaximumEntries).ToHashSet(StringComparer.Ordinal),table);
    }
    private static string[] Names(JsonElement value,int maximum)
    {
        if(value.ValueKind!=JsonValueKind.Array||value.GetArrayLength()>maximum)throw new InvalidDataException("The massacre client data has an invalid list.");
        var names=value.EnumerateArray().Select(item=>item.ValueKind==JsonValueKind.String?item.GetString()!:"").ToArray();
        if(names.Any(name=>!Plain(name)))throw new InvalidDataException("The massacre client data has an invalid name.");
        return names;
    }
    private static bool Plain(string name)=>name.Length is >0 and <=MaximumName&&name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_');

    /// <summary>The skimmer groups the level <paramref name="level"/> names (case-insensitive level id), empty when the level names none or is unknown.</summary>
    internal static IReadOnlyList<string> Groups(string? level)=>level is {Length:>0}&&Bundled.levels.TryGetValue(level,out var groups)?groups:[];
    /// <summary>
    /// A group whose drones the kill objective's tag Skimmer covers (POLICY from the names): a "*skimmers*" group that is neither the boss drones
    /// (bossskimmers*, the official BossSkimmer tag) nor the Guardian sentinels (ancientskimmers*); the Thargoid scavenger groups (tg_scavenger*) are not
    /// skimmers. UNKNOWN until the live count: whether the laser and shield variants answer the tag Skimmer.
    /// </summary>
    internal static bool SkimmerGroup(string group)=>group.Contains("skimmers",StringComparison.OrdinalIgnoreCase)
        &&!group.StartsWith("bossskimmers",StringComparison.OrdinalIgnoreCase)&&!group.StartsWith("ancientskimmers",StringComparison.OrdinalIgnoreCase);
    /// <summary>True when the level names at least one <see cref="SkimmerGroup"/> (a skimmer massacre target there has targets).</summary>
    internal static bool HasSkimmers(string? level)=>Groups(level).Any(SkimmerGroup);
}
