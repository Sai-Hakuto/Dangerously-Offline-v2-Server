using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Economy;

/// <summary>A surface market's public placement: body index, body name, body radius (metres) and surface latitude/longitude (degrees).
/// <see cref="Inferred"/>: the dump names the body but no coordinates, so latitude/longitude are the POLICY fallback
/// (<see cref="BodySiteCatalog.FallbackPlacement"/>).</summary>
public sealed record BodySite(uint BodyId,string BodyName,double Radius,double Latitude,double Longitude)
{
    public bool Inferred{get;init;}
    /// <summary>Added or replaced by the galaxy store (station pack or a player's ApproachSettlement, Galaxy.GalaxyStore.Sites): the document's
    /// lastChanged moves past a copy cached with the sidecar's view.</summary>
    public bool Refined{get;init;}
    /// <summary>POLICY (maintainer): a secret man-made object (placement data member "secret": true, default false) is served but never made known by a
    /// nav beacon scan; it becomes known only by other means (approached, a mission to it).</summary>
    public bool Secret{get;init;}
    /// <summary>Distance from arrival (ls) of the client body this placement was moved to when that is another body than the market's own
    /// (Galaxy.ClientBodyMap: class match, substitute, fallback); the document's distFromSystem then names the served body, not the dump one
    /// (Wolf 397: a settlement substituted onto Trus Madi at 136 ls kept its source body's 414 ls). Null: the market's own distance.</summary>
    public double? Distance{get;init;}
}
/// <summary>A planetary ring as its own body index (ring body address = index &lt;&lt; 55 | system), with inner/outer radius in metres.</summary>
public sealed record RingBody(uint BodyId,uint Parent,string Type,double Inner,double Outer);
/// <summary>Public body facts of one system: the main (arrival) star index, ring bodies and surface placements by market id.</summary>
public sealed record SystemBodySites(ulong Address,uint? MainStar,IReadOnlyList<RingBody> Rings,IReadOnlyDictionary<ulong,BodySite> Sites)
{
    /// <summary>Parent body of each orbital station by market id (shard member "o"; empty for a sidecar built before it existed).</summary>
    public IReadOnlyDictionary<ulong,OrbitalBody> Orbital{get;init;}=new Dictionary<ulong,OrbitalBody>();
    /// <summary>Unix seconds of the newest client-tree line when the placements depend on the client's own body tree (Galaxy.ClientBodyMap:
    /// remapped, partially confirmed or a hand-authored system confirmed 1:1); 0 otherwise. The document's lastChanged does not stay below it.</summary>
    public long ClientTreeStamp{get;init;}
    /// <summary>A hand-authored system whose client tree is not known yet: every body-bound placement was withheld (Galaxy.ClientBodyMap; only
    /// with the opt-in gate, GalaxyStore.GateAuthored).</summary>
    public bool ClientTreeWithheld{get;init;}
    /// <summary>A hand-authored system served 1:1 with nothing learned from the client yet (Galaxy.ClientBodyMap Identity, no client-tree
    /// stamp): its document takes its own lastChanged (<see cref="StarsystemDocumentBuilder.ClientTreeAuthoredOffset"/>), past a copy
    /// withheld under the former gate, so a client holding that copy refetches it.</summary>
    public bool ClientTreeAuthored{get;init;}
    /// <summary>The placements follow a client tree that is not learned yet (Galaxy.ClientBodyMap.Provisional or Partial: only bodies the client
    /// confirmed by name are served). The document takes its own stamp (<see cref="StarsystemDocumentBuilder.ClientTreeProvisionalOffset"/>,
    /// <see cref="StarsystemDocumentBuilder.ClientTreePendingOffset"/> without any client line), so a copy cached with guessed placements is refetched.</summary>
    public bool ClientTreeProvisional{get;init;}
    /// <summary>Surface placements withheld by Galaxy.ClientBodyMap (body not confirmed by the client yet, or unable to carry a surface object),
    /// by market id, in the dump frame. Not served; a system scan marks their sites known (POLICY, maintainer: they appear once their body is confirmed).</summary>
    public IReadOnlyDictionary<ulong,BodySite> Pending{get;init;}=new Dictionary<ulong,BodySite>();
    /// <summary>The client index of the body a dump (official) body index names, for objects kept verbatim with captured poses (overlay added
    /// markets, space sites and installations): only the same body (identity or name match; with the second argument true, a surface pose: also
    /// confirmed landable and with the official radius within 1 %, Galaxy.ClientBodyMap.SameBody), else null (withheld). Null delegate: the
    /// placements are 1:1.</summary>
    public Func<uint,bool,uint?>? SameBody{get;init;}
    /// <summary>A 1:1 system withheld at least one surface placement on a body that cannot carry it (Galaxy.ClientBodyMap.Unlandable): the
    /// document takes its own stamp (<see cref="StarsystemDocumentBuilder.UnlandableRuleOffset"/>), so a copy cached with that site is re-read.</summary>
    public bool UnlandableWithheld{get;init;}
    /// <summary>A mapped system withheld at least one surface placement whose own body is missing from the client's tree (Galaxy.ClientBodyMap:
    /// rules substitute-withheld / class-withheld, TEST 2026-11-18 Herfang; since the owner's 2026-12-04 rule only in a system without a table
    /// key, or a keyed one without any landable client body): the document takes its own stamp
    /// (<see cref="StarsystemDocumentBuilder.OtherBodyRuleOffset"/>), so a copy cached with the site on a substitute body is re-read.</summary>
    public bool OtherBodyWithheld{get;init;}
    /// <summary>A keyed system served at least one surface placement on another client body than its own (Galaxy.ClientBodyMap.Keyed, owner
    /// 2026-12-04: the best landable body instead of the Herfang withholding): the document takes its own stamp
    /// (<see cref="StarsystemDocumentBuilder.KeyedSubstituteOffset"/>), past a copy cached while that site was withheld.</summary>
    public bool KeyedSubstituted{get;init;}
    /// <summary>The markets of <see cref="Pending"/> withheld for that reason (not waiting for a body confirmation): a system scan never marks them
    /// known (NativeBodySiteDiscovery.SystemScanned; the document leaves them out of PendingBodySites).</summary>
    public IReadOnlySet<ulong> OtherBodyMarkets{get;init;}=new HashSet<ulong>();
    /// <summary>The fallback-key surface rule applies (Galaxy.UnkeyedSurface, EDO_UNKEYED_SURFACE hide/remap: the system is served without a table
    /// key, so the client generates its own bodies): surface placements are the rule's (hidden, or remapped onto frozen client bodies), and
    /// captured verbatim surface objects are withheld (<see cref="SameBody"/> answers null for a surface pose; overlay unowned entries likewise).</summary>
    public bool UnkeyedRule{get;init;}
    /// <summary>The fallback-key surface rule withheld at least one surface placement (listed in <see cref="Pending"/> and
    /// <see cref="OtherBodyMarkets"/>): the document takes its own stamp (<see cref="StarsystemDocumentBuilder.UnkeyedRuleOffset"/>), so a copy
    /// cached with the 1:1 placements is re-read.</summary>
    public bool UnkeyedWithheld{get;init;}
    /// <summary>The markets of <see cref="Sites"/> the fallback-key surface rule serves only because a commander is docked there (occupied, so the
    /// docked ship's station still spawns): their body is not a known client body (the previous 1:1 placement, or a frozen assignment while the
    /// switch is hide). OWNER RULE (maintainer, 2026-11-28): no mission targets a surface site until the remap serves it on the client's bodies, so
    /// mission generation treats these as withheld (NativeSystemPoi.MissionRenderable); the document still lists them.</summary>
    public IReadOnlySet<ulong> UnkeyedHeld{get;init;}=new HashSet<ulong>();
    /// <summary>The fallback-key rule's orbital stations (Galaxy.UnkeyedStations, the RPC67 entries served star-relative): their distance from
    /// arrival in ls, the served orbit (the document's distFromSystem; <see cref="StarsystemDocumentBuilder.UnkeyedStationOffset"/>). Empty
    /// otherwise.</summary>
    public IReadOnlyDictionary<ulong,double> OrbitalDistances{get;init;}=new Dictionary<ulong,double>();
    /// <summary>At least one of <see cref="OrbitalDistances"/> is the cold orbit (no star facts yet): the document's stamp differs from the warm one.</summary>
    public bool UnkeyedStationsCold{get;init;}
    /// <summary>At least one of <see cref="OrbitalDistances"/> is a frozen client planet's distance (Galaxy.UnkeyedStationPlanets,
    /// EDO_UNKEYED_STATIONS=planet): the document's stamp differs from the star-orbit one.</summary>
    public bool UnkeyedStationsPlanet{get;init;}
    /// <summary>The body indices of <see cref="Orbital"/> that are a station's OWN frame (the fallback-key rule: the served RPC67 entry's index, the
    /// station at its origin), not a natural parent body: carrier poses near the station, never offered as a body of their own. Empty otherwise.</summary>
    public IReadOnlySet<uint> StationFrames{get;init;}=new HashSet<uint>();
    /// <summary>The body a station belongs to: its surface placement's body (with radius), else its orbital parent; null when unknown.</summary>
    public OrbitalBody? StationBody(ulong market)=>Sites.TryGetValue(market,out var site)?new(site.BodyId,site.Radius):Orbital.GetValueOrDefault(market);
}
/// <summary>A station's parent body: index and radius in metres (null when the dump has none, e.g. a star without solarRadius).</summary>
public sealed record OrbitalBody(uint BodyId,double? Radius);

/// <summary>
/// Local body-site sidecar (format edo-bodysites/1, built from the public Spansh populated-systems dump by
/// testing_tools/living-world/backend/build_bodysites.py; kept outside Git next to the economy pack):
/// manifest.json {format, shardKey, shardSha256{"xxx.json.gz": sha256}} and shards/xxx.json.gz = {format:"edo-bodysites-shard/1",
/// systems:{"address":{m:mainStar|null, rg:[{b,p,t,i,o}], s:{"marketId":{b,n,r,lat,lon}}, o?:{"marketId":{b,r?}}, u?:{"marketId":{b,n,r}}}}} (o = parent body of
/// orbital stations: listed under it in the dump, else INFERRED by build_bodysites.py as the body nearest in distanceToArrival; optional,
/// absent in older sidecars; u = the body of a surface market the dump gives no coordinates for: the body it is listed under, else the landable
/// body nearest in distanceToArrival (INFERENCE, build_bodysites.py); optional, absent in older sidecars). A u entry is served as a placement with
/// the POLICY coordinates of <see cref="FallbackPlacement"/> (<see cref="BodySite.Inferred"/>); s always wins. Every shard is verified against the
/// manifest before parsing; invalid data throws <see cref="InvalidDataException"/> and callers fail closed (no placement served).
/// The official starsystem document carries every surface port and settlement as a body site with its own placement
/// (private captures, 50 documents: every dockablePlanetStation/onFootSettlement/gameplayPOI market has bodysiteId and
/// instances.0.arrival; no starport/outpost does). The economy pack lacks the placement, so it comes from this sidecar.
/// </summary>
public sealed class BodySiteCatalog
{
    public const string Format="edo-bodysites/1",ShardFormat="edo-bodysites-shard/1",DirectoryName="bodysites",Variable="EDO_BODYSITES";
    public const int CacheShards=16;
    private const long MaximumManifest=1<<20,MaximumShard=64L<<20;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private readonly string root;
    private readonly IReadOnlyDictionary<string,string> files;
    private readonly Dictionary<string,Dictionary<ulong,SystemBodySites>> cache=new(StringComparer.Ordinal);
    private readonly LinkedList<string> order=new();
    private readonly object gate=new();
    private bool reportedOrbital,reportedFallback;

    private BodySiteCatalog(string root,IReadOnlyDictionary<string,string> files){this.root=root;this.files=files;}

    /// <summary>Opens the sidecar at <paramref name="directory"/>; null when it has no manifest (no placement data configured).</summary>
    public static BodySiteCatalog? TryOpen(string? directory)
    {
        if(string.IsNullOrEmpty(directory))return null;
        var manifest=Path.Combine(directory,"manifest.json");
        if(!File.Exists(manifest))return null;
        var info=new FileInfo(manifest);
        if(info.Length>MaximumManifest)throw new InvalidDataException("Body-site manifest exceeds its bound.");
        using var document=JsonDocument.Parse(File.ReadAllBytes(manifest));
        var value=document.RootElement;
        if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("format",out var format)||format.GetString()!=Format)
            throw new InvalidDataException("Body-site manifest has an unsupported format.");
        if(!value.TryGetProperty("shardSha256",out var map)||map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Body-site manifest lacks shard hashes.");
        var files=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var entry in map.EnumerateObject())
        {
            var hash=entry.Value.GetString()??"";
            if(entry.Name.Length!=11||!entry.Name.EndsWith(".json.gz",StringComparison.Ordinal)||!entry.Name[..3].All(char.IsAsciiHexDigitLower)
                ||hash.Length!=64||!hash.All(char.IsAsciiHexDigit))throw new InvalidDataException("Body-site manifest has an invalid shard entry.");
            files[entry.Name]=hash.ToLowerInvariant();
        }
        return new(directory,files);
    }

    /// <summary>The system's body facts, or null when the sidecar has none for it.</summary>
    public SystemBodySites? Get(ulong address)
    {
        if(address==0||address>SystemMask)return null;
        var name=((int)(address&0xFFF)).ToString("x3",CultureInfo.InvariantCulture)+".json.gz";
        if(!files.TryGetValue(name,out var hash))return null;
        lock(gate)
        {
            if(cache.TryGetValue(name,out var cached)){order.Remove(name);order.AddFirst(name);return cached.GetValueOrDefault(address);}
        }
        // A cold shard is read outside the lock, so readers of cached shards (the replication path's markers) never wait for it; two readers of
        // the same cold shard may both read it, the first stored copy wins.
        var loaded=Load(name,hash);
        lock(gate)
        {
            if(!cache.TryGetValue(name,out var shard))
            {
                shard=loaded;cache[name]=shard;order.AddFirst(name);
                while(order.Count>CacheShards){cache.Remove(order.Last!.Value);order.RemoveLast();}
            }
            else{order.Remove(name);order.AddFirst(name);}
            return shard.GetValueOrDefault(address);
        }
    }
    /// <summary>Test seam: called with the shard file name before a cold shard is read.</summary>
    internal Action<string>? Loading{get;set;}

    private Dictionary<ulong,SystemBodySites> Load(string name,string hash)
    {
        Loading?.Invoke(name);
        var path=Path.Combine(root,"shards",name);
        var info=new FileInfo(path);
        if(!info.Exists)throw new InvalidDataException("Body-site shard listed in the manifest is missing.");
        if(info.Length>MaximumShard)throw new InvalidDataException("Body-site shard exceeds its bound.");
        var compressed=File.ReadAllBytes(path);
        if(!Convert.ToHexStringLower(SHA256.HashData(compressed)).Equals(hash,StringComparison.Ordinal))
            throw new InvalidDataException("Body-site shard does not match its manifest hash.");
        using var input=new GZipStream(new MemoryStream(compressed),CompressionMode.Decompress);
        using var buffer=new MemoryStream();
        var chunk=new byte[81920];int read;
        while((read=input.Read(chunk,0,chunk.Length))>0){buffer.Write(chunk,0,read);if(buffer.Length>MaximumShard)throw new InvalidDataException("Body-site shard expands beyond its bound.");}
        using var document=JsonDocument.Parse(buffer.ToArray());
        var value=document.RootElement;
        if(!value.TryGetProperty("format",out var format)||format.GetString()!=ShardFormat||!value.TryGetProperty("systems",out var systems)||systems.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("Body-site shard has an unsupported format.");
        var result=new Dictionary<ulong,SystemBodySites>();
        foreach(var system in systems.EnumerateObject())
        {
            var address=ulong.Parse(system.Name,NumberStyles.None,CultureInfo.InvariantCulture);
            if(address==0||address>SystemMask)throw new InvalidDataException("Body-site shard has an invalid system address.");
            var body=system.Value;
            uint? main=body.TryGetProperty("m",out var m)&&m.ValueKind==JsonValueKind.Number?Index(m):null;
            var rings=new List<RingBody>();
            if(body.TryGetProperty("rg",out var rg))
                foreach(var ring in rg.EnumerateArray())
                    rings.Add(new(Index(ring.GetProperty("b")),Index(ring.GetProperty("p")),ring.GetProperty("t").GetString()??"",
                        Finite(ring,"i"),Finite(ring,"o")));
            var sites=new Dictionary<ulong,BodySite>();
            if(body.TryGetProperty("s",out var s))
                foreach(var site in s.EnumerateObject())
                {
                    var v=site.Value;var latitude=Finite(v,"lat");var longitude=Finite(v,"lon");var radius=Finite(v,"r");
                    if(latitude is <-90 or >90||longitude is <-360 or >360||radius<=0)throw new InvalidDataException("Body-site placement is out of range.");
                    sites[ulong.Parse(site.Name,NumberStyles.None,CultureInfo.InvariantCulture)]=new(Index(v.GetProperty("b")),v.GetProperty("n").GetString()??"",radius,latitude,longitude)
                        {Secret=Galaxy.GalaxyJson.Secret(v)};
                }
            if(body.TryGetProperty("u",out var u))
                foreach(var site in u.EnumerateObject())
                {
                    // Like o: an invalid optional entry is skipped (reported once), never the shard's public placements.
                    try
                    {
                        var market=ulong.Parse(site.Name,NumberStyles.None,CultureInfo.InvariantCulture);var v=site.Value;var radius=Finite(v,"r");
                        if(radius<=0)throw new InvalidDataException("Body-site placement is out of range.");
                        sites.TryAdd(market,FallbackPlacement(market,Index(v.GetProperty("b")),v.GetProperty("n").GetString()??"",radius)
                            with{Secret=Galaxy.GalaxyJson.Secret(v)});
                    }
                    catch(Exception error)when(error is InvalidDataException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException)
                    {
                        if(reportedFallback)continue;
                        reportedFallback=true;
                        OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.bodysite.fallback.skipped",
                            "An invalid fallback body-site entry was skipped (further ones are skipped silently).",
                            new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture),["market"]=site.Name},error);
                    }
                }
            var orbital=new Dictionary<ulong,OrbitalBody>();
            if(body.TryGetProperty("o",out var o))
                foreach(var station in o.EnumerateObject())
                {
                    // An invalid orbital entry (e.g. a body index beyond the nine-bit field) is skipped, not the shard: the optional "o" member
                    // must never cost the system's surface placements.
                    try
                    {
                        double? radius=station.Value.TryGetProperty("r",out _)?Finite(station.Value,"r"):null;
                        if(radius<=0)throw new InvalidDataException("Orbital body radius is out of range.");
                        orbital[ulong.Parse(station.Name,NumberStyles.None,CultureInfo.InvariantCulture)]=new(Index(station.Value.GetProperty("b")),radius);
                    }
                    catch(Exception error)when(error is InvalidDataException or FormatException or OverflowException or InvalidOperationException or KeyNotFoundException)
                    {
                        if(reportedOrbital)continue;
                        reportedOrbital=true;
                        OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.bodysite.orbital.skipped",
                            "An invalid orbital body-site entry was skipped (further ones are skipped silently).",
                            new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture),["market"]=station.Name},error);
                    }
                }
            result[address]=new(address,main,rings,sites){Orbital=orbital};
        }
        return result;
    }
    /// <summary>Latitude band of <see cref="FallbackPlacement"/>: away from the poles, where the minimal-rotation heading degenerates.</summary>
    public const double FallbackLatitudeLimit=60;
    /// <summary>
    /// POLICY (no public coordinates): a deterministic surface point on the named body, area-uniform within +-<see cref="FallbackLatitudeLimit"/>
    /// degrees latitude, from the market id (SplitMix64; low half = latitude, high half = longitude; 6 decimals like the dump).
    /// </summary>
    public static BodySite FallbackPlacement(ulong market,uint body,string name,double radius)
    {
        var h=BodySiteFields.Mix(market);
        var a=(h&0xFFFF_FFFFUL)/4294967296.0;var b=(h>>32)/4294967296.0;
        var latitude=Math.Asin(Math.Sin(FallbackLatitudeLimit*Math.PI/180)*(2*a-1))*180/Math.PI;
        return new(body,name,radius,Math.Round(latitude,6),Math.Round(b*360-180,6)){Inferred=true};
    }
    private static uint Index(JsonElement value)
    {
        var index=value.GetUInt32();
        if(index>511)throw new InvalidDataException("Body index exceeds the nine-bit body address field.");
        return index;
    }
    private static double Finite(JsonElement owner,string name)
    {
        var value=owner.GetProperty(name).GetDouble();
        if(!double.IsFinite(value))throw new InvalidDataException("Body-site value is not finite.");
        return value;
    }
}

/// <summary>
/// Body-site members of a surface market in the starsystem document (official member order, private captures 2026-10-25).
/// Exact from the evidence: bodyAddr = body index &lt;&lt; 55 | system; arrival position = point on the body sphere at the market's
/// latitude/longitude (official |pos| equals the body radius within terrain height; latitude = asin(y/r), longitude = atan2(z,x),
/// checked on 50 official sites); arrival rot = rotation vector taking local +Y to the surface normal (max error 3e-7 on 50 sites).
/// AUTHORED (theory, flagged for native verification): the heading about the normal (minimal rotation, official sites differ),
/// the exact surface height (body radius, terrain ignored), the bodysiteId (synthetic, from the market id) and the layout strings
/// (station/gameplay/decoration/dbname), which are chosen deterministically from layouts seen in official documents of the same
/// kind, economy and pad class; the official layout of a given market is unknown without its captured document.
/// </summary>
public static class BodySiteFields
{
    public static bool IsSurfaceKind(string poiType)=>poiType is "dockablePlanetStation" or "onFootSettlement" or "gameplayPOI";

    // dockablePlanetStation layouts seen in official documents (letter, gameplay variant, decoration economy+allegiance tag).
    private static readonly (string Letter,string Gameplay,string Tag)[] Ports=
    [
        ("A","001","CivFed"),("C","001","CivInd"),("E","001","CivFed"),("E","001","CivInd"),("E","002","IndInd"),("E","003","IndFed"),("E","003","SciFed"),
        ("F","001","CivFed"),("F","001","CivInd"),("F","002","IndFed"),("F","003","SciFed"),("G","001","CivInd"),("H","002","CivFed"),("I","001","CivFed"),
        ("I","002","IndFed"),("J","003","IndFed"),("E","003","CivFed"),("F","001","CivAll"),("G","001","CivFed"),("G","001","CivPir"),("G","003","CivFed"),
        ("H","001","CivFed"),("H","001","CivInd"),("I","001","CivFed"),("J","002","CivFed"),("E","001","CivAll"),("E","002","IndAll"),("G","001","CivInd"),
        ("I","001","CivAll"),("B","001","CivAll"),("E","002","IndFed"),("F","001","SciInd"),("F","003","SciInd"),("G","001","IndInd"),("H","001","CivInd"),
    ];
    // onFootSettlement layouts seen in official documents: (economy key, pad class L/M/S, size, number). Gameplay/dbname derive from them.
    private static readonly (string Economy,char Pads,string Size,string Number)[] Settlements=
    [
        ("Agricultural",'S',"Small","02"),("Agricultural",'S',"Tiny","01"),("Agricultural",'L',"Medium","01"),("Agricultural",'L',"Medium","02"),("Agricultural",'L',"Small","01"),
        ("Extraction",'S',"Tiny","01"),("Extraction",'M',"Small","01"),("Extraction",'L',"Medium","01"),("Extraction",'L',"Medium","02"),("Extraction",'L',"Small","02"),
        ("Research_Bio",'S',"Small","01"),("Research_Bio",'S',"Small","02"),("Research_Bio",'S',"Tiny","01"),("Research_Bio",'L',"Medium","01"),
        ("Industrial",'S',"Tiny","01"),("Industrial",'M',"Small","03"),("Industrial",'L',"Medium","01"),("Industrial",'L',"Small","01"),("Industrial",'L',"Small","02"),
        ("Military",'S',"Small","01"),("Military",'M',"Small","02"),("Military",'M',"Small","03"),("Military",'M',"Tiny","01"),("Military",'L',"Medium","01"),
        ("Tourism",'M',"Tiny","01"),("Tourism",'L',"Medium","01"),("Tourism",'L',"Small","01"),("Tourism",'L',"Small","02"),
    ];
    // Surface gameplayPOI (colony settlements without services) seen in official documents: (gameplay, dbname).
    private static readonly (string Gameplay,string DbName)[] Installations=
    [
        ("Settlement_Tiny_Extraction_002","Settlement_Tiny"),("Settlement_Tiny_Extraction_001","Settlement_Tiny"),("Settlement_Tiny_Military_001","Settlement_Tiny"),
        ("Settlement_Tiny_Scientific_001","Settlement_Tiny"),("Settlement_Small_Extraction_001","Settlement_Small_Extraction_001"),("Settlement_Small_Civilian_001","Settlement_Small"),
        ("Settlement_Small_HighTech_003","Settlement_Small_HighTech_003"),("Settlement_Medium_Scientific_001","Settlement_Medium"),
        ("Settlement_Medium_Civilian_001","Settlement_Large_Medium"),("Settlement_Large_Industrial_003","Settlement_Large"),
    ];
    private const string DefaultDust="{\"R\":0.928401,\"G\":0.918586,\"B\":0.86467}";

    /// <summary>
    /// True for an Odyssey settlement layout ("Human_{Size}_{Economy}_{NN}_Gameplay") of the layout table: every one of those 28 layouts was
    /// captured with its conflict-zone variant "..._Gameplay_CZ" (private captures, 128 conflict-zone settlements in 19 documents).
    /// </summary>
    public static bool HasConflictZoneVariant(string gameplay)=>Settlements.Any(r=>gameplay==$"Human_{r.Size}_{r.Economy}_{r.Number}_Gameplay");

    /// <summary>Synthetic, deterministic body-site id (positive Int32) for a market without a captured official id.</summary>
    public static int SyntheticSiteId(ulong marketId)=>(int)(0x4000_0000UL|(Mix(marketId)&0x3FFF_FFFFUL));

    /// <summary>Arrival pose on the body sphere: position (metres, body frame) and the rotation vector taking +Y to the normal.</summary>
    public static (double X,double Y,double Z,double RotX,double RotY,double RotZ) Pose(BodySite site)
    {
        var lat=site.Latitude*Math.PI/180;var lon=site.Longitude*Math.PI/180;
        double nx=Math.Cos(lat)*Math.Cos(lon),ny=Math.Sin(lat),nz=Math.Cos(lat)*Math.Sin(lon);
        // Axis = Y x n = (nz, 0, -nx); angle = acos(ny). At the poles the axis vanishes: identity (north) or a half turn about X (south).
        var axis=Math.Sqrt(nz*nz+nx*nx);var angle=Math.Acos(Math.Clamp(ny,-1,1));
        double rx=0,ry=0,rz=0;
        if(axis>1e-12){rx=nz/axis*angle;rz=-nx/axis*angle;}
        else if(ny<0)rx=Math.PI;
        return (Round(site.Radius*nx),Round(site.Radius*ny),Round(site.Radius*nz),Math.Round(rx,6),Math.Round(ry,6),Math.Round(rz,6));
    }

    /// <summary>
    /// Writes the body-site members of one surface market (between customizationStates and distFromSystem in official order), or nothing
    /// when <paramref name="site"/> is null. <paramref name="allegiance"/> is the owner's allegiance code, <paramref name="security"/> the
    /// system's security code (low/medium/high). <paramref name="settlementState"/> is a settlement's scenarioCSMState (<see cref="SettlementStates"/>:
    /// it follows the settlement's served bgs_state); other kinds serve "".
    /// </summary>
    public static void Write(Utf8JsonWriter writer,ulong systemAddress,EconomyMarket market,string poiType,string outpostType,string allegiance,string security,BodySite site,
        string settlementState=SettlementStates.Online)
    {
        var settlement=poiType=="onFootSettlement";var installation=poiType=="gameplayPOI";
        string station,gameplay,decoration,cruise,dbname,prototype;
        if(settlement)
        {
            var row=PickSettlement(market);
            decoration=$"Human_{row.Size}_{row.Economy}_{row.Number}";gameplay=decoration+"_Gameplay";cruise="";station="";
            dbname=$"Watson_{row.Economy}_{row.Size[0]}_{row.Number}";prototype="OnFootSettlementBodySite";
        }
        else if(installation)
        {
            var row=Installations[(int)(Mix(market.MarketId)%(ulong)Installations.Length)];
            station="";gameplay=row.Gameplay;decoration="";cruise="";dbname=row.DbName;prototype="BodySite";
        }
        else
        {
            var row=PickPort(outpostType,allegiance,market.MarketId);
            station="PlanetPort"+row.Letter;gameplay=$"Port{row.Letter}_Gameplay_{row.Gameplay}";decoration=$"Port{row.Letter}_deco1_{row.Tag}";
            cruise=decoration+"_Cruise";dbname=station;prototype="BodySite";
        }
        var difficulty=poiType=="dockablePlanetStation"?"":security switch{"high"=>"$PLANET_security_status_high;","medium"=>"$PLANET_security_status_medium;",_=>"$PLANET_security_status_low;"};
        writer.WriteNumber("bodysiteId",SyntheticSiteId(market.MarketId));writer.WriteNumber("bodyrot",1);writer.WriteNumber("bodyrotInSpace",0);writer.WriteNumber("hidden",0);
        writer.WriteString("station",station);writer.WriteString("gameplay",gameplay);writer.WriteString("interiorGameplay","");
        writer.WriteString("decoration",decoration);writer.WriteString("cruiseDecoration",cruise);writer.WriteString("extraDecoration","");
        Empty(writer,"levels");writer.WriteString("bodysiteprototype",prototype);writer.WriteString("fssSignalType","Body_Human_Generic");
        writer.WriteString("overrides","");writer.WriteString("scenarioCSMName","");writer.WriteString("scenarioCSMState",settlement?settlementState:"");
        writer.WriteString("dbname",dbname);writer.WriteString("dust",settlement?"":DefaultDust);writer.WriteString("difficulty",difficulty);
        writer.WriteString("audioLayer","");writer.WriteString("audioMessage","");writer.WriteNull("audioStart");writer.WriteNull("audioInterval");writer.WriteNull("audioRepeatCount");
        writer.WriteString("flatteningTextureOverride","");writer.WriteNull("flatteningTextureWidth");writer.WriteNull("flatteningTextureHeight");
        Empty(writer,"encounters");writer.WriteNumber("movePlayerOnLogin",0);writer.WriteNumber("safeDropDistance",settlement?10000:0);
    }

    /// <summary>Members that follow distFromSystem in official order (scriptName .. instances, licensing, bodyName).</summary>
    public static void WriteTail(Utf8JsonWriter writer,ulong systemAddress,EconomyMarket market,string poiType,string security,BodySite site)
    {
        var settlement=poiType=="onFootSettlement";
        writer.WriteString("scriptName",settlement?"Generate_Encounters":"");
        if(settlement)writer.WriteNumber("scriptStartDistance",1000);else writer.WriteNull("scriptStartDistance");
        Empty(writer,"scriptParameters");
        writer.WriteStartObject("tags");
        if(settlement)writer.WriteString("0",security switch{"high"=>"Hard","medium"=>"Medium",_=>"Easy"});
        writer.WriteEndObject();
        writer.WriteBoolean("generated",settlement);writer.WriteNumber("activeInstance",0);
        var (x,y,z,rx,ry,rz)=Pose(site);
        writer.WriteStartObject("instances");writer.WriteStartObject("0");writer.WriteStartObject("arrival");
        writer.WriteNumber("starsystem_id",systemAddress);writer.WriteNumber("systemAddress",systemAddress);
        writer.WriteNumber("bodyAddr",((ulong)site.BodyId<<55)|systemAddress);
        writer.WriteNumber("posX",x);writer.WriteNumber("posY",y);writer.WriteNumber("posZ",z);
        writer.WriteNumber("rotX",rx);writer.WriteNumber("rotY",ry);writer.WriteNumber("rotZ",rz);
        writer.WriteNull("timestamp");writer.WriteString("state","success");
        writer.WriteEndObject();writer.WriteEndObject();writer.WriteEndObject();
        if(poiType!="gameplayPOI")
        {
            writer.WriteStartObject("licensing");writer.WriteNumber("horizons",1);writer.WriteNumber("odyssey",settlement?1:0);writer.WriteEndObject();
        }
    }

    private static (string Letter,string Gameplay,string Tag) PickPort(string outpostType,string allegiance,ulong marketId)
    {
        var economy=outpostType switch{"scientific"=>"Sci","industrial" or "mining"=>"Ind",_=>"Civ"};
        var side=allegiance switch{"federation"=>"Fed","alliance"=>"All",_=>"Ind"};
        var rows=Ports.Where(r=>r.Tag==economy+side).ToArray();
        if(rows.Length==0)rows=Ports.Where(r=>r.Tag.StartsWith(economy,StringComparison.Ordinal)).ToArray();
        if(rows.Length==0)rows=Ports;
        return rows[(int)(Mix(marketId)%(ulong)rows.Length)];
    }
    /// <summary>The gameplay level a built document writes for an onFootSettlement market ("Human_{Size}_{Economy}_{NN}_Gameplay", <see cref="Write"/>);
    /// a captured system's verbatim members or a pinned document may serve another (read the served document for what the client loads).</summary>
    public static string SettlementGameplay(EconomyMarket market){var row=PickSettlement(market);return $"Human_{row.Size}_{row.Economy}_{row.Number}_Gameplay";}
    private static (string Economy,char Pads,string Size,string Number) PickSettlement(EconomyMarket market)
    {
        var economy=StarsystemDocumentBuilder.Code(market.PrimaryEconomy) switch
        {
            "agriculture" or "agricultural" =>"Agricultural","extraction" or "refinery" =>"Extraction","hightech" or "research" =>"Research_Bio",
            "military" =>"Military","tourism" or "service" =>"Tourism",_=>"Industrial",
        };
        var pads=market.Pads.Large>0?'L':market.Pads.Medium>0?'M':'S';
        var rows=Settlements.Where(r=>r.Economy==economy&&r.Pads==pads).ToArray();
        if(rows.Length==0)rows=Settlements.Where(r=>r.Economy==economy).ToArray();
        return rows[(int)(Mix(market.MarketId)%(ulong)rows.Length)];
    }
    private static double Round(double value)=>Math.Round(value,6);
    private static void Empty(Utf8JsonWriter writer,string name){writer.WriteStartObject(name);writer.WriteEndObject();}
    /// <summary>SplitMix64 finalizer: a stable, platform-independent hash for deterministic layout choice.</summary>
    internal static ulong Mix(ulong value)
    {
        value+=0x9E37_79B9_7F4A_7C15UL;
        value=(value^(value>>30))*0xBF58_476D_1CE4_E5B9UL;value=(value^(value>>27))*0x94D0_49BB_1331_11EBUL;
        return value^(value>>31);
    }
}
