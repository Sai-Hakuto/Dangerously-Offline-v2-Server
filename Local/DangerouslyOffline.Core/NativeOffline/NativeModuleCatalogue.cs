using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Static stats of one official module id (private catalogue, format edo-module-catalogue/1, built outside Git by
/// testing_tools/living-world/backend/build_module_catalogue.py). Every member except the symbol is optional: a value no source
/// covered is null. Ammo is the unengineered maximum load {clip, hopper}; CostPerRound is the rearm price of one round.
/// Mass and power are server-side knowledge only: no captured wire document carries them (the client reads its own data).
/// BaseCost is the published (EDDiscovery) list price; it prices only modules no captured outfitting list carries (technology broker
/// unlocks, NativeShipyardServices.UnlockedOffer), never an ordinary market offer.
/// </summary>
internal sealed record CatalogueModule(uint Id,string Symbol,int? Class,string? Rating,string? Slot,double? Mass,double? Power,
    NativeModuleAmmo? Ammo,long? CostPerRound,long? Cost,long? BaseCost=null);

internal sealed class NativeModuleCatalogue
{
    internal const string Format="edo-module-catalogue/1";
    internal const long MaximumFileBytes=32L<<20;
    private const int MaximumModules=16_384,MaximumName=160;
    /// <summary>Upper bound of one ammunition load (the largest captured is an AFMU's 8,100 rounds).</summary>
    internal const uint MaximumRounds=1_000_000;
    internal const long MaximumCostPerRound=1_000_000;
    internal IReadOnlyDictionary<uint,CatalogueModule> Modules{get;}
    private NativeModuleCatalogue(IReadOnlyDictionary<uint,CatalogueModule> modules)=>Modules=modules;

    /// <summary>The entry for an id whose catalogue symbol names the same module (case-insensitive); null for an unknown or rebound id.</summary>
    internal CatalogueModule? Module(uint id,string name)=>Modules.TryGetValue(id,out var module)&&string.Equals(module.Symbol,name,StringComparison.OrdinalIgnoreCase)?module:null;
    /// <summary>The row that carries the load and the price per round of a module: its own, else (an id without any row: Merc Gear) that of the ordinary module of the
    /// same symbol. EVIDENCE: the client keeps clip and reserve in the weapon asset, which it finds by symbol, so every id of a symbol has the same base load.
    /// POLICY: Merc Gear pays the ordinary module's price per round; the client does not hold it and the 4.5 recordings show no Merc Gear being rearmed.</summary>
    internal CatalogueModule? Ammunition(uint id,string name)=>Modules.ContainsKey(id)?Module(id,name)
        :Modules.Values.Where(module=>string.Equals(module.Symbol,name,StringComparison.OrdinalIgnoreCase)).MinBy(module=>module.Id);

    internal static NativeModuleCatalogue Load(string path)
    {
        if(!File.Exists(path))throw new InvalidDataException("Module catalogue file is missing.");
        if(new FileInfo(path).Length>MaximumFileBytes)throw new InvalidDataException("Module catalogue file exceeds its bound.");
        try{return Parse(File.ReadAllBytes(path));}
        catch(JsonException error){throw new InvalidDataException("Module catalogue file is malformed.",error);}
        catch(InvalidOperationException error){throw new InvalidDataException("Module catalogue file has a mistyped member.",error);}
        catch(FormatException error){throw new InvalidDataException("Module catalogue file has a malformed number.",error);}
    }

    internal static NativeModuleCatalogue Parse(ReadOnlySpan<byte> bytes)
    {
        using var document=JsonDocument.Parse(bytes.ToArray(),new JsonDocumentOptions{MaxDepth=16});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format)
            throw new InvalidDataException($"Module catalogue file is not {Format}.");
        if(!root.TryGetProperty("modules",out var map)||map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Module catalogue member modules is not an object.");
        var members=map.EnumerateObject().ToArray();
        if(members.Length>MaximumModules)throw new InvalidDataException("Module catalogue exceeds its bound.");
        var modules=new Dictionary<uint,CatalogueModule>(members.Length);
        foreach(var member in members)
        {
            if(!uint.TryParse(member.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0)throw new InvalidDataException("Module catalogue id is invalid.");
            if(modules.ContainsKey(id))throw new InvalidDataException("Module catalogue has duplicate ids.");
            var value=member.Value;
            if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Module catalogue entry is not an object.");
            var symbol=value.TryGetProperty("symbol",out var s)&&s.ValueKind==JsonValueKind.String&&s.GetString() is {Length:>0 and <=MaximumName} text
                &&text.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch=='_')?text:throw new InvalidDataException("Module catalogue symbol is invalid.");
            int? size=Optional(value,"class") is {} c?(c.ValueKind==JsonValueKind.Number&&c.TryGetInt32(out var n)&&n is >=0 and <=8?n:throw new InvalidDataException("Module catalogue class is invalid.")):null;
            var rating=Optional(value,"rating") is {} r?(r.ValueKind==JsonValueKind.String&&r.GetString() is {Length:1} letter&&char.IsAsciiLetterUpper(letter[0])?letter
                :throw new InvalidDataException("Module catalogue rating is invalid.")):null;
            var slot=Optional(value,"slot") is {} k?(k.ValueKind==JsonValueKind.String&&k.GetString() is "hardpoint" or "utility" or "core" or "optional" or "armour"?k.GetString()
                :throw new InvalidDataException("Module catalogue slot kind is invalid.")):null;
            NativeModuleAmmo? ammo=null;
            if(Optional(value,"ammo") is {} a)
            {
                if(a.ValueKind!=JsonValueKind.Object||!a.TryGetProperty("clip",out var clip)||!clip.TryGetUInt32(out var clipRounds)||clipRounds>MaximumRounds
                    ||!a.TryGetProperty("hopper",out var hopper)||!hopper.TryGetUInt32(out var hopperRounds)||hopperRounds>MaximumRounds||clipRounds+hopperRounds==0)
                    throw new InvalidDataException("Module catalogue ammunition is invalid.");
                ammo=new(clipRounds,hopperRounds);
            }
            var perRound=Optional(value,"costPerRound") is {} p?(p.ValueKind==JsonValueKind.Number&&p.TryGetInt64(out var round)&&round is >=0 and <=MaximumCostPerRound?round
                :throw new InvalidDataException("Module catalogue cost per round is invalid.")):(long?)null;
            var cost=Optional(value,"cost") is {} x?(x.ValueKind==JsonValueKind.Number&&x.TryGetInt64(out var price)&&price is >=0 and <=NativeStationModel.MaximumCredits?price
                :throw new InvalidDataException("Module catalogue cost is invalid.")):(long?)null;
            var baseCost=Optional(value,"baseCost") is {} y?(y.ValueKind==JsonValueKind.Number&&y.TryGetInt64(out var listed)&&listed is >=0 and <=NativeStationModel.MaximumCredits?listed
                :throw new InvalidDataException("Module catalogue base cost is invalid.")):(long?)null;
            modules[id]=new(id,symbol,size,rating,slot,Measure(value,"mass"),Measure(value,"power"),ammo,perRound,cost,baseCost);
        }
        return new(modules);
    }
    private static JsonElement? Optional(JsonElement value,string name)=>value.TryGetProperty(name,out var x)&&x.ValueKind!=JsonValueKind.Null?x:null;
    private static double? Measure(JsonElement value,string name)=>Optional(value,name) is {} x
        ?(x.ValueKind==JsonValueKind.Number&&x.GetDouble() is var number&&double.IsFinite(number)&&number is >=0 and <=100_000?number:throw new InvalidDataException($"Module catalogue {name} is invalid."))
        :null;
}

/// <summary>
/// Lazily loads <see cref="NativeModuleCatalogue"/> from EDO_MODULE_CATALOGUE (optional; unset = no catalogue, the documented fallbacks).
/// A missing or invalid file is logged and retried after 30 s; meanwhile the server behaves as without a catalogue.
/// </summary>
internal sealed class NativeModuleCatalogueSource
{
    internal const string Variable="EDO_MODULE_CATALOGUE";
    internal const long RetryMilliseconds=30_000;
    private readonly object gate=new();
    private readonly string? path;
    private readonly Func<long> clock;
    private long nextAttempt=long.MinValue;
    private NativeModuleCatalogue? loaded;
    internal NativeModuleCatalogueSource(string? path,Func<long>? clock=null)
    {
        this.path=string.IsNullOrWhiteSpace(path)?null:path.Trim();
        this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
    internal static NativeModuleCatalogueSource FromEnvironment()=>new(Environment.GetEnvironmentVariable(Variable));
    internal NativeModuleCatalogue? Get()
    {
        lock(gate)
        {
            if(loaded is not null||path is null)return loaded;
            var now=clock();
            if(now<nextAttempt)return null;
            try{loaded=NativeModuleCatalogue.Load(path);}
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                nextAttempt=now+RetryMilliseconds;
                OfflineDiagnostics.Current?.Write("warning","shipyard","modules.unavailable","Local module catalogue is invalid; module stats fall back to owned instances.",exception:error);
            }
            return loaded;
        }
    }
}
