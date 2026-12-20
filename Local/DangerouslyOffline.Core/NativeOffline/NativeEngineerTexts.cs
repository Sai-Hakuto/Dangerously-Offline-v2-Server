using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// English engineer display text for a non-Russian game (Local/data/engineer-dialogue-en.json, embedded). Keyed like the staged Russian
/// <c>crafting/engineer/list</c>: section ("engineers"/"onfootengineers") → engineer id → field → {ru, en[, key]}.
/// SOURCES: an entry with "key" is the client's own English localisation text (build 334925) at that key, whose Russian text equals the
/// captured one; every other entry is an EDO translation of the captured Russian text (owner decision 2026-11-13). An entry is served only
/// when "ru" (first 16 hex of SHA-256 of the exact captured Russian UTF-8 string) matches the staged value, so a restaged list with changed
/// wording falls back to the role placeholders instead of showing a translation of different text.
/// </summary>
internal sealed class NativeEngineerTexts
{
    internal const string ResourceName="engineer-dialogue-en.json";
    private const int MaximumEntries=4096,MaximumText=8192;
    private static readonly string[] Sections=["engineers","onfootengineers"];
    private readonly Dictionary<(string Section,string Id,string Field),(string Source,string English)> entries;
    private NativeEngineerTexts(Dictionary<(string,string,string),(string,string)> entries)=>this.entries=entries;
    internal static readonly NativeEngineerTexts Empty=new([]);
    internal int Count=>entries.Count;
    internal IEnumerable<(string Section,string Id,string Field)> Keys=>entries.Keys;

    private static readonly Lazy<NativeEngineerTexts> bundled=new(()=>
    {
        var assembly=typeof(NativeEngineerTexts).Assembly;
        var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith("."+ResourceName,StringComparison.Ordinal));
        if(name is null)return Empty;
        using var stream=assembly.GetManifestResourceStream(name)!;using var document=JsonDocument.Parse(stream);
        return Parse(document.RootElement);
    });
    /// <summary>The embedded table. A malformed embedded table is a build defect and throws (the tests load it).</summary>
    internal static NativeEngineerTexts Bundled=>bundled.Value;

    internal static NativeEngineerTexts Parse(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("schema",out var schema)||schema.ValueKind!=JsonValueKind.Number||schema.GetInt32()!=1)
            throw new InvalidDataException("Unsupported engineer text table.");
        var entries=new Dictionary<(string,string,string),(string,string)>();
        foreach(var section in Sections)
        {
            if(!root.TryGetProperty(section,out var rows))continue;
            if(rows.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Engineer text table sections must be objects.");
            foreach(var row in rows.EnumerateObject())
            {
                if(row.Value.ValueKind!=JsonValueKind.Object||!ulong.TryParse(row.Name,out _))throw new InvalidDataException("Engineer text rows must be objects keyed by id.");
                foreach(var field in row.Value.EnumerateObject())
                {
                    var value=field.Value;
                    if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("ru",out var ru)||ru.ValueKind!=JsonValueKind.String
                        ||!value.TryGetProperty("en",out var en)||en.ValueKind!=JsonValueKind.String)
                        throw new InvalidDataException("Engineer text entries need ru and en strings.");
                    var source=ru.GetString()!;var english=en.GetString()!;
                    if(source.Length!=16||!source.All(char.IsAsciiHexDigitLower))throw new InvalidDataException("Engineer text source hash must be 16 lower-case hex digits.");
                    if(english.Length is 0 or >MaximumText||NativeNewsLanguage.Cyrillic(english))throw new InvalidDataException("Engineer English text must be non-empty Latin text.");
                    entries.Add((section,row.Name,field.Name),(source,english));
                    if(entries.Count>MaximumEntries)throw new InvalidDataException("Engineer text table is too large.");
                }
            }
        }
        return new(entries);
    }
    internal static string SourceHash(string russian)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(russian)))[..16];
    /// <summary>The English text for this engineer field, only when the table was written for exactly this Russian source text.</summary>
    internal bool TryGet(string section,string id,string field,string russian,out string english)
    {
        english="";
        if(!entries.TryGetValue((section,id,field),out var entry)||entry.Source!=SourceHash(russian))return false;
        english=entry.English;return true;
    }
}
