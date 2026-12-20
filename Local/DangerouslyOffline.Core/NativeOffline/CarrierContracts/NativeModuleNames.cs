using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The client's own module names and outfitting labels (Local/data/module-names.json, embedded; built from the client localisation of build 334925 by
/// testing_tools/carrier-contracts/build_module_names.py): "<symbol>_name" in English and Russian, keyed by the lowercase symbol, and the outfitting
/// section and mount labels. Used by the shipyard contract catalogue (CARRIER-CONTRACTS.md) to name and group modules as the game does.
/// </summary>
internal sealed class NativeModuleNames
{
    internal const string ResourceName="module-names.json";
    private const int MaximumEntries=8192,MaximumText=80;
    private readonly Dictionary<string,(string En,string Ru)> modules;
    private readonly Dictionary<string,(string En,string Ru)> labels;
    private NativeModuleNames(Dictionary<string,(string,string)> modules,Dictionary<string,(string,string)> labels){this.modules=modules;this.labels=labels;}
    internal static readonly NativeModuleNames Empty=new([],[]);
    internal int Count=>modules.Count;

    /// <summary>Optional path of a replacement table (the mod manager's paired module-names document: the embedded table plus module clones).</summary>
    internal const string Variable="EDO_MODULE_NAMES";
    internal const long MaximumFileBytes=8L<<20;

    private static readonly Lazy<NativeModuleNames> bundled=new(()=>Resolve(Environment.GetEnvironmentVariable(Variable)));
    /// <summary>The table at <paramref name="path"/> when it is set and valid; otherwise (logged) the embedded table.</summary>
    internal static NativeModuleNames Resolve(string? path)
    {
        if(path is {Length:>0})
        {
            try{return Load(path.Trim());}
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                or System.Security.SecurityException)
            {
                OfflineDiagnostics.Current?.Write("warning","shipyard","module-names.unavailable","The EDO_MODULE_NAMES table is invalid; the embedded names are used.",exception:error);
            }
        }
        var assembly=typeof(NativeModuleNames).Assembly;
        var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith("."+ResourceName,StringComparison.Ordinal));
        if(name is null)return Empty;
        using var stream=assembly.GetManifestResourceStream(name)!;using var document=JsonDocument.Parse(stream);
        return Parse(document.RootElement);
    }
    /// <summary>The EDO_MODULE_NAMES table when set and valid, else the embedded table. A malformed embedded table is a build defect and throws (the tests load it).</summary>
    internal static NativeModuleNames Bundled=>bundled.Value;
    /// <summary><see cref="Bundled"/>, or <see cref="Empty"/> (logged) when even the embedded table cannot be read: for static initialisers that must not throw.</summary>
    internal static NativeModuleNames SafeBundled()
    {
        try{return Bundled;}
        catch(Exception error) when(error is InvalidDataException or JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            OfflineDiagnostics.Current?.Write("error","shipyard","module-names.embedded","The embedded module name table is unreadable; module names fall back to symbols.",exception:error);
            return Empty;
        }
    }
    /// <summary>A table file (format edo-module-names/1, schema 1, at most 8 MiB). Every malformed content is an <see cref="InvalidDataException"/>
    /// (a non-object entry or a fractional schema would otherwise surface as InvalidOperationException or FormatException).</summary>
    internal static NativeModuleNames Load(string path)
    {
        if(new FileInfo(path).Length>MaximumFileBytes)throw new InvalidDataException("The module name table exceeds its bound.");
        try
        {
            using var document=JsonDocument.Parse(File.ReadAllBytes(path));
            return Parse(document.RootElement);
        }
        catch(Exception error) when(error is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw new InvalidDataException("The module name table is malformed.",error);
        }
    }

    internal static NativeModuleNames Parse(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("schema",out var schema)||schema.ValueKind!=JsonValueKind.Number||schema.GetInt32()!=1)
            throw new InvalidDataException("Unsupported module name table.");
        static Dictionary<string,(string,string)> Read(JsonElement root,string member)
        {
            var table=new Dictionary<string,(string,string)>(StringComparer.OrdinalIgnoreCase);
            if(!root.TryGetProperty(member,out var items)||items.ValueKind!=JsonValueKind.Object)return table;
            foreach(var item in items.EnumerateObject())
            {
                if(table.Count>=MaximumEntries)throw new InvalidDataException("The module name table exceeds its bound.");
                var en=item.Value.TryGetProperty("en",out var e)&&e.ValueKind==JsonValueKind.String?e.GetString()!:"";
                var ru=item.Value.TryGetProperty("ru",out var r)&&r.ValueKind==JsonValueKind.String?r.GetString()!:en;
                if(en.Length is 0 or >MaximumText||ru.Length>MaximumText||en.Any(char.IsControl)||ru.Any(char.IsControl))
                    throw new InvalidDataException("The module name table has an invalid entry.");
                table[item.Name]=(en,ru.Length>0?ru:en);
            }
            return table;
        }
        return new(Read(root,"modules"),Read(root,"labels"));
    }

    /// <summary>The client's name of <paramref name="symbol"/> in English and Russian, or null.</summary>
    internal (string En,string Ru)? Module(string symbol)=>modules.TryGetValue(symbol,out var found)?found:null;
    /// <summary>An outfitting label (core, optional, hardpoint, utility, fixed, gimballed, turret), or null.</summary>
    internal (string En,string Ru)? Label(string key)=>labels.TryGetValue(key,out var found)?found:null;
}
