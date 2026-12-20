using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// One faction of a pinned starsystem document. <see cref="Global"/>: the faction is homed in the pinned system and its official id
/// follows the proven encoding there (<c>id &amp; SystemMask == home == pinned system</c>), so the id wins for that name in every system.
/// Otherwise the id is used only in the pinned system's own faction table (Brewer Corporation, Pilots' Federation Local Branch,
/// FleetCarrier, wildcard factions: their official ids do not encode their home, see FACTION-COHERENCE.md).
/// </summary>
public sealed record PinnedFaction(ulong Id,string Name,ulong Home,bool Global,double Influence,string Allegiance,ulong Superpower,bool Hidden,
    bool Controller,bool Wildcard,IReadOnlyList<string> States)
{
    /// <summary>The document's government_name as a government code (<see cref="StarsystemDocumentBuilder.Government"/>); "" when absent.</summary>
    public string Government{get;init;}="";
}

/// <summary>One verified pinned starsystem document (exact bytes, served as-is) with its faction table.</summary>
public sealed record PinnedStarsystem(ulong Address,string Name,string Sha256,string Json,long CacheUntil,int Polities,int Markets,ulong ControllerId,
    IReadOnlyList<PinnedFaction> Factions);

/// <summary>
/// Pinned starsystem documents: exact reviewed documents (real or authored) whose faction ids win over the faction-index policy.
/// Directory layout (kept OUTSIDE Git when the documents are real game data):
/// <c>pinned-starsystems.json</c> = {"format":"edo-pinned-starsystems/1","systems":[{"address":N,"file":"name.json","sha256":"hex"}]};
/// every listed file sits next to the manifest, is at most <see cref="MaximumDocumentBytes"/>, matches its sha256 and is a
/// starsystem document of that address. Any invalid content throws <see cref="InvalidDataException"/> (callers fail closed).
/// </summary>
public sealed class PinnedStarsystems
{
    public const string Format="edo-pinned-starsystems/1",ManifestName="pinned-starsystems.json";
    public const int MaximumSystems=64,MaximumDocumentBytes=4*1024*1024,MaximumFactions=512;
    private const long ManifestBytes=64*1024;
    private readonly Dictionary<ulong,PinnedStarsystem> systems;
    private readonly Dictionary<string,PinnedFaction> global=new(StringComparer.Ordinal);
    private readonly Dictionary<ulong,HashSet<int>> reserved=new();
    private readonly Dictionary<ulong,List<ulong>> listings=new();
    private readonly object gate=new();
    private (FactionIndex? Index,FactionIdPolicy Policy)? cachedPolicy;

    public IReadOnlyCollection<PinnedStarsystem> Systems=>systems.Values;
    /// <summary>sha256 (lowercase hex) of the manifest that was loaded; it names every document's sha256, so it identifies the whole pin set.</summary>
    public string ManifestSha256{get;private init;}="";

    private PinnedStarsystems(Dictionary<ulong,PinnedStarsystem> systems)
    {
        this.systems=systems;
        var ids=new Dictionary<ulong,string>();
        foreach(var system in systems.Values)
        foreach(var faction in system.Factions)
        {
            if(!listings.TryGetValue(faction.Id,out var list))listings[faction.Id]=list=[];
            list.Add(system.Address);
            if(!faction.Global)continue;
            // One identity map: a name pinned globally twice must agree, and no two global names may share an id.
            if(global.TryGetValue(faction.Name,out var existing)&&existing.Id!=faction.Id)
                throw new InvalidDataException("Two pinned documents give one faction name different ids.");
            if(ids.TryGetValue(faction.Id,out var owner)&&owner!=faction.Name)throw new InvalidDataException("Two pinned faction names share one id.");
            global[faction.Name]=faction;ids[faction.Id]=faction.Name;
            if(!reserved.TryGetValue(faction.Home,out var set))reserved[faction.Home]=set=[];
            set.Add(FactionIdentity.Ordinal(faction.Id));
        }
        // A system-scoped entry (e.g. listed in another pinned system) may repeat a global name or id only with the same pairing.
        foreach(var faction in systems.Values.SelectMany(system=>system.Factions).Where(f=>!f.Global))
            if(global.TryGetValue(faction.Name,out var named)&&named.Id!=faction.Id||ids.TryGetValue(faction.Id,out var owner)&&owner!=faction.Name)
                throw new InvalidDataException("A pinned faction repeats a globally pinned name or id with a different pairing.");
    }

    public PinnedStarsystem? Find(ulong address)=>systems.GetValueOrDefault(address);
    /// <summary>The globally pinned faction of that name (homed in a pinned system), or null.</summary>
    public PinnedFaction? Global(string name)=>global.GetValueOrDefault(name);
    public IEnumerable<string> GlobalNames=>global.Keys;
    /// <summary>Ordinals that globally pinned factions hold in <paramref name="home"/> (never assigned to another name there).</summary>
    public IReadOnlySet<int> ReservedOrdinals(ulong home)=>reserved.TryGetValue(home,out var set)?set:new HashSet<int>();
    /// <summary>The pinned systems whose document lists the faction id (empty when none).</summary>
    public IReadOnlyList<ulong> ListingSystems(ulong factionId)=>listings.TryGetValue(factionId,out var list)?list:[];

    /// <summary>The id policy for this pin set over <paramref name="index"/>, cached for the last index instance.</summary>
    public FactionIdPolicy Policy(FactionIndex? index)
    {
        lock(gate)
        {
            if(cachedPolicy is {} cached&&ReferenceEquals(cached.Index,index))return cached.Policy;
            var policy=new FactionIdPolicy(index,this);
            cachedPolicy=(index,policy);return policy;
        }
    }

    /// <summary>Loads and verifies the manifest and every listed document in <paramref name="directory"/>.</summary>
    public static PinnedStarsystems Load(string directory)
    {
        var manifestPath=Path.Combine(directory,ManifestName);
        var manifest=Read(manifestPath,ManifestBytes,"Pinned starsystem manifest");
        var systems=new Dictionary<ulong,PinnedStarsystem>();
        try
        {
            using var document=JsonDocument.Parse(manifest,new JsonDocumentOptions{MaxDepth=8});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format
                ||!root.TryGetProperty("systems",out var list)||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>MaximumSystems)
                throw new InvalidDataException($"Pinned starsystem manifest is not {Format}.");
            foreach(var item in list.EnumerateArray())
            {
                if(item.ValueKind!=JsonValueKind.Object||!item.TryGetProperty("address",out var a)||a.ValueKind!=JsonValueKind.Number||!a.TryGetUInt64(out var address)||address==0||address>FactionIdentity.SystemMask
                    ||!item.TryGetProperty("file",out var f)||f.ValueKind!=JsonValueKind.String||!item.TryGetProperty("sha256",out var h)||h.ValueKind!=JsonValueKind.String)
                    throw new InvalidDataException("Pinned starsystem manifest entry is invalid.");
                var file=f.GetString()!;var sha=h.GetString()!.ToLowerInvariant();
                // A plain file name next to the manifest: no directories, no traversal.
                if(file.Length is 0 or >128||file!=Path.GetFileName(file)||file is "." or ".."||file.IndexOfAny(Path.GetInvalidFileNameChars())>=0||file==ManifestName)
                    throw new InvalidDataException("Pinned starsystem file name is invalid.");
                if(sha.Length!=64||!sha.All(char.IsAsciiHexDigit))throw new InvalidDataException("Pinned starsystem sha256 is invalid.");
                if(systems.ContainsKey(address))throw new InvalidDataException("Pinned starsystem manifest repeats an address.");
                var bytes=Read(Path.Combine(directory,file),MaximumDocumentBytes,"Pinned starsystem document");
                if(Convert.ToHexStringLower(SHA256.HashData(bytes))!=sha)throw new InvalidDataException("Pinned starsystem document does not match its sha256.");
                systems[address]=Parse(address,sha,bytes);
            }
        }
        catch(JsonException error){throw new InvalidDataException("Pinned starsystem manifest is not valid JSON.",error);}
        // Any other content surprise (wrongly typed member, overflow) is a content error too, so callers cache it and fail closed.
        catch(Exception error)when(error is InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {throw new InvalidDataException("Pinned starsystem content is invalid.",error);}
        return new(systems){ManifestSha256=Convert.ToHexStringLower(SHA256.HashData(manifest))};
    }

    private static byte[] Read(string path,long bound,string what)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length<=0||file.Length>bound)throw new InvalidDataException(what+" is empty or exceeds its size bound.");
        var bytes=new byte[file.Length];file.ReadExactly(bytes);return bytes;
    }

    /// <summary>Parses one verified document's faction table (minorFactions, then wildcardFactions as hidden, system-scoped entries).</summary>
    public static PinnedStarsystem Parse(ulong address,string sha256,byte[] bytes)
    {
        string json;
        try{json=new UTF8Encoding(false,true).GetString(bytes);}
        catch(DecoderFallbackException error){throw new InvalidDataException("Pinned starsystem document is not UTF-8.",error);}
        try
        {
            using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=64});
            if(document.RootElement.ValueKind!=JsonValueKind.Object||!document.RootElement.TryGetProperty("starsystem",out var outer)||outer.ValueKind!=JsonValueKind.Object
                ||!outer.TryGetProperty("starsystem",out var inner)||inner.ValueKind!=JsonValueKind.Object)
                throw new InvalidDataException("Pinned starsystem document lacks starsystem.starsystem.");
            if(!inner.TryGetProperty("address",out var a)||!UInt64(a,out var actual)||actual!=address)
                throw new InvalidDataException("Pinned starsystem document address differs from its manifest entry.");
            var name=inner.TryGetProperty("name",out var n)&&n.ValueKind==JsonValueKind.String?n.GetString()!:"";
            var controller=inner.TryGetProperty("minorfaction_id",out var c)&&c.ValueKind==JsonValueKind.Number&&c.TryGetUInt64(out var cid)?cid:0;
            var cacheUntil=outer.TryGetProperty("cacheuntil",out var cu)&&cu.ValueKind==JsonValueKind.Number&&cu.TryGetInt64(out var until)?until:0;
            var polities=outer.TryGetProperty("polities",out var p)&&p.ValueKind==JsonValueKind.Object?p.EnumerateObject().Count():0;
            var markets=p.ValueKind==JsonValueKind.Object?p.EnumerateObject().Sum(polity=>polity.Value.ValueKind==JsonValueKind.Object
                &&polity.Value.TryGetProperty("markets",out var m)&&m.ValueKind==JsonValueKind.Object?m.EnumerateObject().Count():0):0;
            var factions=new List<PinnedFaction>();
            void Add(JsonElement container,bool wildcard)
            {
                if(container.ValueKind!=JsonValueKind.Object)return;
                foreach(var item in container.EnumerateObject())
                {
                    if(factions.Count>=MaximumFactions)throw new InvalidDataException("Pinned starsystem document lists too many factions.");
                    var value=item.Value;
                    if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("id",out var i)||!UInt64(i,out var id)||id==0
                        ||!value.TryGetProperty("name",out var fn)||fn.ValueKind!=JsonValueKind.String||fn.GetString()!.Length is 0 or >256
                        ||!value.TryGetProperty("homesystem_id",out var hs)||!UInt64(hs,out var home)||item.Name!=id.ToString(CultureInfo.InvariantCulture))
                        throw new InvalidDataException("Pinned starsystem faction entry is invalid.");
                    if(factions.Any(f=>f.Id==id||f.Name==fn.GetString()))
                    {
                        // A wildcard repeating a listed member adds nothing; a conflicting repeat is invalid.
                        if(wildcard&&factions.Any(f=>f.Id==id&&f.Name==fn.GetString()))continue;
                        throw new InvalidDataException("Pinned starsystem document repeats a faction id or name.");
                    }
                    var major=value.TryGetProperty("majorfaction_id",out var mj)&&UInt64(mj,out var mid)&&FactionIdentity.IsSuperpower(mid)?mid:0;
                    var allegiance=value.TryGetProperty("majorfaction_name",out var mn)&&mn.ValueKind==JsonValueKind.String?StarsystemDocumentBuilder.Code(mn.GetString()!):"";
                    var influence=value.TryGetProperty("influence",out var inf)&&inf.ValueKind==JsonValueKind.Number&&inf.TryGetDouble(out var x)&&double.IsFinite(x)?Math.Clamp(x,0,1):0;
                    var hidden=wildcard||value.TryGetProperty("hidden",out var hd)&&(hd.ValueKind==JsonValueKind.True||hd.ValueKind==JsonValueKind.Number&&hd.TryGetInt32(out var hv)&&hv!=0);
                    var states=new List<string>();
                    void State(string text){var s=MarketModel.NormalizeState(text);if(s.Length>0&&s!="none"&&!states.Contains(s))states.Add(s);}
                    if(value.TryGetProperty("state",out var st)&&st.ValueKind==JsonValueKind.String)State(st.GetString()!);
                    if(value.TryGetProperty("states",out var ss)&&ss.ValueKind==JsonValueKind.Object)
                        foreach(var s in ss.EnumerateObject())
                            if(s.Value.ValueKind==JsonValueKind.Object&&s.Value.TryGetProperty("name",out var sn)&&sn.ValueKind==JsonValueKind.String
                                &&(!s.Value.TryGetProperty("state",out var phase)||phase.ValueKind!=JsonValueKind.String||phase.GetString()=="active"))State(sn.GetString()!);
                    var global=!wildcard&&home==address&&FactionIdentity.HomeSystem(id)==address;
                    var government=value.TryGetProperty("government_name",out var gn)&&gn.ValueKind==JsonValueKind.String&&gn.GetString()!.Length is >0 and <=64
                        ?StarsystemDocumentBuilder.Government(gn.GetString()!):"";
                    factions.Add(new(id,fn.GetString()!,home,global,influence,allegiance,major,hidden,!wildcard&&id==controller,wildcard,states){Government=government});
                }
            }
            if(inner.TryGetProperty("minorFactions",out var minor))Add(minor,false);
            if(controller!=0&&!factions.Any(f=>f.Controller))throw new InvalidDataException("Pinned starsystem controller is not a listed minor faction.");
            if(inner.TryGetProperty("wildcardFactions",out var wild))Add(wild,true);
            return new(address,name,sha256,json,cacheUntil,polities,markets,controller,factions);
        }
        catch(JsonException error){throw new InvalidDataException("Pinned starsystem document is not valid JSON.",error);}
        catch(Exception error)when(error is InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {throw new InvalidDataException("Pinned starsystem document content is invalid.",error);}
    }

    /// <summary>Ids are JSON integers in the documents seen; wildcard entries were seen with string ids in some captures, both are accepted.</summary>
    private static bool UInt64(JsonElement value,out ulong result)
    {
        result=0;
        return value.ValueKind switch
        {
            JsonValueKind.Number=>value.TryGetUInt64(out result),
            JsonValueKind.String=>ulong.TryParse(value.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out result),
            _=>false,
        };
    }
}

/// <summary>
/// The one faction-id map of the stable host: pinned ids first (<see cref="PinnedStarsystems"/>), then the index's official overlay
/// (captured official ids, <see cref="FactionIndex.Official"/>), then the pack faction index, then the per-system rule
/// (<see cref="FactionIdentity.Assign"/>). Official slots are reserved in every home like pinned ones. Index ordinals are recomputed for every home touched by a pin (the pinned
/// system itself and the index home of every globally pinned name): pinned names leave the index's per-home assignment and their
/// ordinals are reserved there, so no authored id can equal a pinned one. Homes no pin touches use the index's own cached ids unchanged.
/// </summary>
public sealed class FactionIdPolicy
{
    public FactionIndex? Index{get;}
    public PinnedStarsystems? Pins{get;}
    private readonly HashSet<ulong> touched=new();
    private readonly Dictionary<ulong,IReadOnlyDictionary<string,ulong>> assigned=new();
    private readonly object gate=new();

    public FactionIdPolicy(FactionIndex? index,PinnedStarsystems? pins)
    {
        Index=index;Pins=pins;
        if(pins is null)return;
        foreach(var system in pins.Systems)touched.Add(system.Address);
        foreach(var name in pins.GlobalNames)
        {
            touched.Add(pins.Global(name)!.Home);
            if(index?.Find(name) is {} entry)touched.Add(entry.Home);
        }
    }

    /// <summary>The galaxy-wide id of a name (pinned, else official, else indexed), or null when none knows it.</summary>
    public ulong? Id(string name)
    {
        if(Pins?.Global(name) is {} pinned)return pinned.Id;
        if(Index?.OfficialId(name) is {} official)return official;
        if(Index?.Find(name) is not {} entry)return null;
        return touched.Contains(entry.Home)?Assignment(entry.Home)[name]:Index.Id(name);
    }

    /// <summary>Ordinals a per-system fallback id in <paramref name="system"/> must avoid (indexed and pinned factions homed there).</summary>
    public IReadOnlySet<int> UsedOrdinals(ulong system)
    {
        var used=new HashSet<int>(Pins?.ReservedOrdinals(system)??new HashSet<int>());
        if(Index is not null)used.UnionWith(touched.Contains(system)?Assignment(system).Values.Select(FactionIdentity.Ordinal).Concat(Index.OfficialOrdinals(system))
            :Index.UsedOrdinals(system));
        return used;
    }

    /// <summary>Home system name for a galaxy-wide id's faction ("" when unknown).</summary>
    public string HomeName(string name)=>Pins?.Global(name) is {} pinned?Pins.Find(pinned.Home)?.Name??"":Index?.HomeName(name)??"";

    private IReadOnlyDictionary<string,ulong> Assignment(ulong home)
    {
        lock(gate)
        {
            if(assigned.TryGetValue(home,out var ids))return ids;
            ids=Index!.Authored(home,name=>Pins?.Global(name) is not null,Pins?.ReservedOrdinals(home));
            assigned[home]=ids;return ids;
        }
    }
}
