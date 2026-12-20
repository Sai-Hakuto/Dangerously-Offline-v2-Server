using System.Security.Cryptography;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>One faction of the galaxy-wide index: its single home system and whether it controls that system.</summary>
public sealed record FactionIndexEntry(string Name,ulong Home,string HomeName,int Systems,bool ControlsHome,string Rule)
{
    /// <summary>Optional members of indexes built with them ("" / null when absent): Spansh government and allegiance, home coordinates (ly).</summary>
    public string Government{get;init;}="";
    public string Allegiance{get;init;}="";
    public (double X,double Y,double Z)? HomeCoords{get;init;}
}

/// <summary>An official faction id carried by the index's private overlay (captured), with its official home system name ("" unknown).</summary>
public sealed record FactionOfficialId(ulong Id,string HomeName);

/// <summary>
/// Galaxy-wide faction index of an economy pack (factions.json, "edo-faction-index/1", built by build_faction_index.py).
/// It gives every listed faction ONE home system (LOCAL POLICY heuristic, see REPUTATION.md), so <see cref="Id"/> is the same
/// in every system that lists the faction. Ordinals are assigned within the home system over the factions homed there
/// (<see cref="FactionIdentity.Assign"/>: the faction controlling its home takes 0, the others hash-probe), computed lazily per home
/// and cached. Loading is bounded by <see cref="MaximumBytes"/> and <see cref="MaximumEntries"/>; any invalid content throws.
/// <para>
/// OFFICIAL OVERLAY (optional members "official" {name: {id, homeName}} and "officialReserved" [id], FACTION-IDS.md): official ids
/// harvested from captures. The official scheme is <c>(slot &lt;&lt; 55) | officialHome</c>, where the slot is a creation order no
/// public dump carries, so it is data, not a rule. An official id wins for its name (also for names the entries lack), and every
/// official id (named or reserved) reserves its slot in its home, so no authored id equals an official one. The entries themselves
/// are unchanged by the overlay: <see cref="Legacy"/> is the same index without it and reproduces the ids minted before it existed
/// (the state migration maps them).
/// </para>
/// </summary>
public sealed class FactionIndex
{
    public const string Format="edo-faction-index/1",FileName="factions.json";
    public const long MaximumBytes=256L<<20;
    public const int MaximumEntries=4_000_000,MaximumOfficial=1_000_000;
    private readonly Dictionary<string,FactionIndexEntry> entries;
    private readonly Dictionary<ulong,List<FactionIndexEntry>> homed=new();
    private readonly Dictionary<ulong,IReadOnlyDictionary<string,ulong>> assigned=new();
    private readonly Dictionary<string,FactionOfficialId> official;
    private readonly HashSet<ulong> officialReserved;
    private readonly Dictionary<ulong,HashSet<int>> officialSlots=new();
    private readonly object gate=new();
    private FactionIndex? legacy;
    public int Count=>entries.Count;

    private FactionIndex(Dictionary<string,FactionIndexEntry> entries,Dictionary<string,FactionOfficialId>? official=null,HashSet<ulong>? reserved=null)
    {
        this.entries=entries;
        this.official=official??new(StringComparer.Ordinal);
        officialReserved=reserved??[];
        foreach(var entry in entries.Values)
        {
            if(!homed.TryGetValue(entry.Home,out var list))homed[entry.Home]=list=[];
            list.Add(entry);
        }
        foreach(var id in this.official.Values.Select(value=>value.Id).Concat(officialReserved))
        {
            if(!officialSlots.TryGetValue(FactionIdentity.HomeSystem(id),out var set))officialSlots[FactionIdentity.HomeSystem(id)]=set=[];
            set.Add(FactionIdentity.Ordinal(id));
        }
        OfficialDigest=Digest(this.official,officialReserved);
    }

    public FactionIndexEntry? Find(string name)=>entries.GetValueOrDefault(name);

    /// <summary>Every name the index knows: the entries and the official overlay.</summary>
    public IEnumerable<string> Names=>entries.Keys.Concat(official.Keys.Where(name=>!entries.ContainsKey(name)));

    /// <summary>The overlay's official ids by name (empty without an overlay).</summary>
    public IReadOnlyDictionary<string,FactionOfficialId> Official=>official;
    /// <summary>Official ids seen without a name (captured reputation rows): never minted for another name.</summary>
    public IReadOnlySet<ulong> OfficialReserved=>officialReserved;
    /// <summary>The official id of a name, or null when the overlay does not carry it.</summary>
    public ulong? OfficialId(string name)=>official.TryGetValue(name,out var value)?value.Id:null;
    /// <summary>Slots official ids (named or reserved) hold in <paramref name="home"/>; never assigned to another name there.</summary>
    public IReadOnlySet<int> OfficialOrdinals(ulong home)=>officialSlots.TryGetValue(home,out var set)?set:new HashSet<int>();
    /// <summary>SHA-256 (lowercase hex) of the overlay's (name, id) pairs and reserved ids; "" without an overlay. The state migration marker.</summary>
    public string OfficialDigest{get;}
    /// <summary>Home system name of a name: the official home when the overlay names one, else the entry's ("" when unknown).</summary>
    public string HomeName(string name)=>official.TryGetValue(name,out var value)&&value.HomeName.Length>0?value.HomeName:entries.GetValueOrDefault(name)?.HomeName??"";

    /// <summary>The same entries without the official overlay: the ids minted before the overlay existed (this instance without one).</summary>
    public FactionIndex Legacy
    {
        get
        {
            if(official.Count==0&&officialReserved.Count==0)return this;
            var value=Volatile.Read(ref legacy);
            if(value is not null)return value;
            var built=new FactionIndex(entries);
            return Interlocked.CompareExchange(ref legacy,built,null)??built;
        }
    }

    private static string Digest(Dictionary<string,FactionOfficialId> official,HashSet<ulong> reserved)
    {
        if(official.Count==0&&reserved.Count==0)return "";
        var text=new System.Text.StringBuilder();
        foreach(var (name,value) in official.OrderBy(pair=>pair.Key,StringComparer.Ordinal))text.Append(name).Append('\0').Append(value.Id).Append('\n');
        text.Append('\n');
        foreach(var id in reserved.Order())text.Append(id).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
    }

    private FactionIndexEntry[]? located;
    /// <summary>
    /// Entries whose home coordinates lie within <paramref name="radius"/> ly of <paramref name="point"/>, in ordinal name order
    /// (empty for an index without home coordinates).
    /// </summary>
    public IReadOnlyList<FactionIndexEntry> Near((double X,double Y,double Z) point,double radius)
    {
        var all=Volatile.Read(ref located);
        if(all is null)
        {
            var built=entries.Values.Where(entry=>entry.HomeCoords is not null).OrderBy(entry=>entry.Name,StringComparer.Ordinal).ToArray();
            all=Interlocked.CompareExchange(ref located,built,null)??built;
        }
        var limit=radius*radius;
        return all.Where(entry=>entry.HomeCoords is var (x,y,z)&&(x-point.X)*(x-point.X)+(y-point.Y)*(y-point.Y)+(z-point.Z)*(z-point.Z)<=limit).ToArray();
    }

    /// <summary>The entries whose galaxy-wide home is <paramref name="home"/> (empty when none).</summary>
    public IReadOnlyList<FactionIndexEntry> HomedIn(ulong home)=>homed.TryGetValue(home,out var list)?list:[];

    /// <summary>The faction's galaxy-wide id (official first), or null when neither the overlay nor the entries know the name.</summary>
    public ulong? Id(string name)=>OfficialId(name)??(entries.TryGetValue(name,out var entry)?Assignment(entry.Home)[name]:null);

    /// <summary>Ordinals already taken in <paramref name="system"/> by factions homed there and by official ids (a per-system fallback id must avoid them).</summary>
    public IReadOnlySet<int> UsedOrdinals(ulong system)
    {
        var used=new HashSet<int>(OfficialOrdinals(system));
        if(homed.ContainsKey(system))used.UnionWith(Assignment(system).Values.Select(FactionIdentity.Ordinal));
        return used;
    }

    /// <summary>
    /// Authored ids of the entries homed in <paramref name="home"/> that carry no official id (and are not <paramref name="excluded"/>),
    /// avoiding every official slot there and <paramref name="reserved"/>. The controller keeps ordinal 0 only when 0 is free.
    /// </summary>
    public IReadOnlyDictionary<string,ulong> Authored(ulong home,Func<string,bool>? excluded=null,IReadOnlySet<int>? reserved=null)
    {
        var list=HomedIn(home).Where(entry=>!official.ContainsKey(entry.Name)&&excluded?.Invoke(entry.Name)!=true).ToArray();
        if(list.Length==0)return new Dictionary<string,ulong>();
        var controller=list.Where(entry=>entry.ControlsHome).Select(entry=>entry.Name).Order(StringComparer.Ordinal).FirstOrDefault()??"";
        var taken=new HashSet<int>(OfficialOrdinals(home));
        if(reserved is not null)taken.UnionWith(reserved);
        return FactionIdentity.Assign(home,controller,list.Select(entry=>entry.Name),taken);
    }

    private IReadOnlyDictionary<string,ulong> Assignment(ulong home)
    {
        lock(gate)
        {
            if(assigned.TryGetValue(home,out var ids))return ids;
            ids=Authored(home);
            assigned[home]=ids;return ids;
        }
    }

    /// <summary>Loads and validates factions.json; <paramref name="expectedSha256"/> (lowercase hex) is checked when given.</summary>
    public static FactionIndex Load(string path,string? expectedSha256)
    {
        byte[] bytes;
        using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if(file.Length>MaximumBytes)throw new InvalidDataException("Faction index exceeds its size bound.");
            bytes=new byte[file.Length];file.ReadExactly(bytes);
        }
        if(expectedSha256 is not null&&Convert.ToHexStringLower(SHA256.HashData(bytes))!=expectedSha256)
            throw new InvalidDataException("Faction index does not match manifest factionIndexSha256.");
        try
        {
            using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=16});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format
                ||!root.TryGetProperty("factions",out var factions)||factions.ValueKind!=JsonValueKind.Object)
                throw new InvalidDataException($"Faction index is not {Format}.");
            var entries=new Dictionary<string,FactionIndexEntry>(StringComparer.Ordinal);
            foreach(var item in factions.EnumerateObject())
            {
                var value=item.Value;
                if(item.Name.Length is 0 or >256||value.ValueKind!=JsonValueKind.Object||entries.Count>=MaximumEntries
                    ||!value.TryGetProperty("home",out var home)||!home.TryGetUInt64(out var address)||address==0||address>FactionIdentity.SystemMask
                    ||!value.TryGetProperty("systems",out var systems)||!systems.TryGetInt32(out var count)||count<1)
                    throw new InvalidDataException("Faction index entry is invalid.");
                var controls=value.TryGetProperty("controlsHome",out var flag)&&flag.ValueKind==JsonValueKind.True;
                var rule=value.TryGetProperty("rule",out var r)&&r.ValueKind==JsonValueKind.String?r.GetString()!:"";
                var homeName=value.TryGetProperty("homeName",out var n)&&n.ValueKind==JsonValueKind.String?n.GetString()!:"";
                if(homeName.Length>256)throw new InvalidDataException("Faction index entry is invalid.");
                (double,double,double)? coords=null;
                if(value.TryGetProperty("homeCoords",out var c)&&c.ValueKind==JsonValueKind.Array&&c.GetArrayLength()==3&&c.EnumerateArray().All(x=>x.ValueKind==JsonValueKind.Number)
                    &&(c[0].GetDouble(),c[1].GetDouble(),c[2].GetDouble()) is var (x,y,z)&&double.IsFinite(x)&&double.IsFinite(y)&&double.IsFinite(z))coords=(x,y,z);
                string Optional(string member)=>value.TryGetProperty(member,out var v)&&v.ValueKind==JsonValueKind.String&&v.GetString()!.Length<=64?v.GetString()!:"";
                if(!entries.TryAdd(item.Name,new(item.Name,address,homeName,count,controls,rule){Government=Optional("government"),Allegiance=Optional("allegiance"),HomeCoords=coords}))
                    throw new InvalidDataException("Faction index repeats a name.");
            }
            var official=new Dictionary<string,FactionOfficialId>(StringComparer.Ordinal);
            var owners=new HashSet<ulong>();
            static bool OfficialId(JsonElement value,out ulong id)=>value.TryGetUInt64(out id)&&id!=0&&id<=long.MaxValue&&FactionIdentity.HomeSystem(id)!=0;
            if(root.TryGetProperty("official",out var overlay)&&overlay.ValueKind!=JsonValueKind.Null)
            {
                if(overlay.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Faction index official overlay is invalid.");
                foreach(var item in overlay.EnumerateObject())
                {
                    var value=item.Value;
                    if(item.Name.Length is 0 or >256||value.ValueKind!=JsonValueKind.Object||official.Count>=MaximumOfficial
                        ||!value.TryGetProperty("id",out var i)||i.ValueKind!=JsonValueKind.Number||!OfficialId(i,out var id))
                        throw new InvalidDataException("Faction index official entry is invalid.");
                    var homeName=value.TryGetProperty("homeName",out var hn)&&hn.ValueKind==JsonValueKind.String?hn.GetString()!:"";
                    if(homeName.Length>256||!owners.Add(id)||!official.TryAdd(item.Name,new(id,homeName)))
                        throw new InvalidDataException("Faction index official overlay repeats a name or an id.");
                }
            }
            var reserved=new HashSet<ulong>();
            if(root.TryGetProperty("officialReserved",out var held)&&held.ValueKind!=JsonValueKind.Null)
            {
                if(held.ValueKind!=JsonValueKind.Array||held.GetArrayLength()>MaximumOfficial)throw new InvalidDataException("Faction index official reserved ids are invalid.");
                foreach(var item in held.EnumerateArray())
                    if(item.ValueKind!=JsonValueKind.Number||!OfficialId(item,out var id)||owners.Contains(id)||!reserved.Add(id))
                        throw new InvalidDataException("Faction index official reserved id is invalid.");
            }
            var index=new FactionIndex(entries,official,reserved);
            if(index.homed.Any(pair=>pair.Value.Count+index.OfficialOrdinals(pair.Key).Count>=FactionIdentity.MaximumOrdinals))throw new InvalidDataException("Faction index homes more factions in one system than the ordinal space holds.");
            return index;
        }
        catch(JsonException error){throw new InvalidDataException("Faction index is not valid JSON.",error);}
    }
}
