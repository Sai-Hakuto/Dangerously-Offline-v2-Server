using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// OWNER TEST AID (EDO_TERRAIN_TEST = path of an <see cref="Format"/> file, default off; testing_tools/terrain-test/README.md): extra surface sites at chosen
/// latitude/longitude and height on one body, appended to that system's <c>unownedSettlements</c>, to see in game whether the terrain stamp under a served
/// surface site rises to the site's served height and whether <c>flatteningTextureWidth/Height</c> widen it.
/// <para>EVIDENCE (private captures 2026-10-25..11-17, 300+ surface entries): a surface entry is <c>bodyrot 1</c> with instances.0.arrival {bodyAddr = body index
/// &lt;&lt; 55 | system, posX/Y/Z in metres in the body frame, rotX/Y/Z = the rotation vector that takes +Y to the surface normal (checked on 5 records, dot
/// product 0.999-1.000), timestamp null, state success}. |pos| is the body's mean radius (journal Radius) plus local terrain: -10.1 km .. +7.7 km over 30 bodies,
/// so official poses follow the real terrain. The pose here is <see cref="BodySiteFields.Pose"/> (the convention every served surface market uses) at mean radius
/// + <see cref="Site.HeightOffset"/>. CLIENT (RE 2026-11-25, served site parser 0x346EF60): flatteningTextureOverride (string), flatteningTextureWidth/Height
/// (float, default -1) are read for every entry; what the stamp does with them is the question of the test.</para>
/// <para>Every entry member except bodysiteId, instances and name comes from the file (copied from a captured record, testing_tools/terrain-test), so the
/// server adds no shape of its own. A site is served only in a system with an official key (<see cref="NativeSystemKeys.HasOfficial"/>): only then is body index N
/// the client's body N with the file's radius. The file member unkeyedSystems lifts that for the listed systems (a test of the unkeyed case itself). Off (unset, empty) or an invalid file: nothing is read or changed, every document is byte-identical.</para>
/// <para>Overrides move a served settlement market; clones serve a second, shifted copy of one (<see cref="Clone"/>), to tell the record from the position.
/// Discovery and missions do not see them (PlacedBodySites/SiteByMarket are taken before this pass); readers of the served text do: the settlement states
/// (NativeStarsystemCatalog.NoteSettlementStates, SettlementStates.Served), the taxi arrival (MarketArrival), the site-body map (NativeBodySiteDiscovery.SiteBodies)
/// and the ground conflict zones (FactionConflicts.Battlesites, which write zone state and reputation to the save). So a clone source and a test market are
/// refused when they are a conflict-zone settlement (scenarioCSMName <see cref="ConflictZones.SettlementScenario"/>). No server state knows a clone's market id.</para>
/// </summary>
internal static class TerrainTestPass
{
    internal const string Variable="EDO_TERRAIN_TEST";
    internal const string Format="edo-terrain-test/1";
    /// <summary>The reserved site ids (below the synthetic market ids 0x4000_0000|..., the AX ids 0xC000_0000|..., above the tourist block 700001-709999).</summary>
    internal const ulong FirstSiteId=0x3F00_0001UL,LastSiteId=0x3F00_03E7UL;
    internal const int MaximumSites=64,MaximumBytes=1<<20,MaximumEntryBytes=64<<10,MaximumText=128;
    /// <summary>The largest height offset from the mean radius, metres (the captured terrain spread is about +-10 km).</summary>
    internal const double MaximumOffset=20_000;
    private const double MinimumRadius=50_000,MaximumRadius=100_000_000,MaximumFlattening=100_000;
    private static readonly HashSet<string> Written=["bodysiteId","instances","name"];
    private static readonly string[] Flattening=["flatteningTextureOverride","flatteningTextureWidth","flatteningTextureHeight"];
    private static readonly HashSet<string> SiteMembers=["label","note","systemAddress","bodyId","bodyAddr","bodyRadiusMeters","latitude","longitude","heightOffsetMeters",
        "bodysiteId","name","entry","market",..Flattening];
    /// <summary>The reserved market ids of market test sites (a block no pack, carrier or colony mints).</summary>
    internal const ulong FirstMarketId=3_990_000_000UL,LastMarketId=3_990_000_999UL;
    /// <summary>The test faction's ordinal in the system (<see cref="FactionIdentity.Compose"/>; high, so it never meets a pack faction of an unpopulated system).</summary>
    internal const int FactionOrdinal=250;
    private static readonly HashSet<string> MarketMembers=["marketId","name","faction","bodyName","head"];
    private static readonly HashSet<string> OverrideMembers=["label","note","systemAddress","marketId","shiftMeters"];
    /// <summary>The largest horizontal shift of an overridden settlement, metres.</summary>
    internal const double MaximumShift=50_000;
    private static readonly HashSet<string> CloneMembers=["label","note","systemAddress","marketId","shiftMeters","keepSiteId"];
    /// <summary>The longest clone label (it is part of the clone's served name).</summary>
    internal const int MaximumCloneLabel=16;
    /// <summary>The formatting of every pass that rewrites a document as a node tree (listed in AotJsonMetadataTests.NodeFormattingOptions).</summary>
    private static JsonSerializerOptions Options=>ConflictZones.Options;

    /// <summary>One test site: where it stands (body index, mean radius, degrees, metres above the mean radius) and the captured entry members it serves.</summary>
    internal sealed record Site(string Label,ulong System,uint Body,double BodyRadius,double Latitude,double Longitude,double HeightOffset,ulong SiteId,string Name,JsonObject Entry)
    {
        internal ulong BodyAddress=>(ulong)Body<<55|System;
        /// <summary>Served as an Odyssey settlement market of a test faction (polities[].markets) instead of an unowned entry; null: unowned.</summary>
        internal TestMarket? Market{get;init;}
    }
    /// <summary>A market test site's market: id, name, owner faction name (one test polity per name) and the body name the market record carries.</summary>
    internal sealed record TestMarket(ulong MarketId,string Name,string Faction,string BodyName)
    {
        /// <summary>
        /// Market head members that replace the defaults (file member market.head, objects only: <see cref="HeadMembers"/>), so a test market can carry
        /// a served settlement's services, economies, pads and activity; livery_modules and activity_type are written only when given. Null: X0's head.
        /// </summary>
        internal JsonObject? Head{get;init;}
    }
    /// <summary>The market head members a file may give (the served record's order: economies, services, livery_modules, hasLandingPads, activity_type).</summary>
    private static readonly string[] HeadMembers=["economies","services","livery_modules","hasLandingPads","activity_type"];
    /// <summary>
    /// A served settlement market moved along its latitude circle by <paramref name="ShiftMeters"/> (positive: increasing longitude in the served frame,
    /// lon = atan2(posZ, posX)) at its own distance from the body centre; id, dbname, market and every other member stay as served.
    /// </summary>
    internal sealed record Override(string Label,ulong System,ulong MarketId,double ShiftMeters);
    /// <summary>
    /// A second copy of a served settlement market (<paramref name="SourceMarketId"/>): its served record copied member for member into the same polity's
    /// markets and moved along the latitude circle like an <see cref="Override"/> (from the source's pose as served, before an override moves it). Market id
    /// <paramref name="MarketId"/> = <see cref="LastMarketId"/> - the clone's index in the file; name "&lt;source name&gt; Clone &lt;label&gt;"; bodysiteId the
    /// source's (<paramref name="KeepSiteId"/>) or <paramref name="SiteId"/> = <see cref="LastSiteId"/> - the index. Nothing else in a served record is an id.
    /// </summary>
    internal sealed record Clone(string Label,ulong System,ulong SourceMarketId,double ShiftMeters,bool KeepSiteId,ulong MarketId,ulong SiteId);

    /// <summary>The parsed file. <paramref name="officialKey"/> (default <see cref="NativeSystemKeys.HasOfficial"/>) decides which systems may serve their sites.</summary>
    internal sealed class Selection(IReadOnlyList<Site> sites,bool reveal,Func<ulong,bool>? officialKey=null,IReadOnlyList<Override>? overrides=null,
        IReadOnlyList<Clone>? clones=null,IReadOnlySet<ulong>? unkeyed=null)
    {
        /// <summary>Systems the file serves although they have no official key (file member unkeyedSystems; owner test 2026-11-28: does a
        /// settlement stand on the client's generated terrain there?).</summary>
        internal IReadOnlySet<ulong> Unkeyed{get;}=unkeyed??new HashSet<ulong>();
        internal IReadOnlyList<Site> Sites{get;}=sites;
        /// <summary>Served settlements whose pose is shifted (file member overrides).</summary>
        internal IReadOnlyList<Override> Overrides{get;}=overrides??[];
        internal IReadOnlyList<Override> OverridesFor(ulong system)=>Overrides.Where(item=>item.System==system).ToArray();
        /// <summary>Second copies of served settlements (file member clones).</summary>
        internal IReadOnlyList<Clone> Clones{get;}=clones??[];
        internal IReadOnlyList<Clone> ClonesFor(ulong system)=>Clones.Where(item=>item.System==system).ToArray();
        /// <summary>The sites' ids are also listed in the document's discoveredBodySites (file member revealSites, default true), so the client knows them.</summary>
        internal bool Reveal{get;}=reveal;
        private readonly Func<ulong,bool> keyed=officialKey??NativeSystemKeys.HasOfficial;
        private readonly ConcurrentDictionary<ulong,byte> announced=new();
        internal IReadOnlyList<Site> For(ulong system)=>Sites.Where(site=>site.System==system).ToArray();
        internal bool Keyed(ulong system)=>keyed(system)||Unkeyed.Contains(system);
        internal Selection WithKeys(Func<ulong,bool> officialKey)=>new(Sites,Reveal,officialKey,Overrides,Clones,Unkeyed);
        /// <summary>True the first time a system's outcome is logged in this process.</summary>
        internal bool FirstReport(ulong system)=>announced.TryAdd(system,0);
    }

    /// <summary>Parses and validates the file; anything invalid throws <see cref="InvalidDataException"/>.</summary>
    internal static Selection Parse(ReadOnlySpan<byte> bytes,Func<ulong,bool>? officialKey=null)
    {
        if(bytes.Length>MaximumBytes)throw new InvalidDataException("Terrain-test file exceeds its bound.");
        if(bytes.StartsWith("﻿"u8))bytes=bytes[3..];
        JsonNode? node;
        try{node=JsonNode.Parse(bytes,documentOptions:new JsonDocumentOptions{MaxDepth=32,CommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true});}
        catch(JsonException error){throw new InvalidDataException("Terrain-test file is not valid JSON.",error);}
        if(node is not JsonObject root||Text(root["format"])!=Format)throw new InvalidDataException("Terrain-test file is not "+Format+".");
        var reveal=true;
        if(root["revealSites"] is {} flag)reveal=flag.GetValueKind() switch
        {
            JsonValueKind.True=>true,JsonValueKind.False=>false,_=>throw new InvalidDataException("Terrain-test revealSites is not a boolean."),
        };
        var unkeyed=new HashSet<ulong>();
        if(root["unkeyedSystems"] is JsonArray unkeyedList)
        {
            if(unkeyedList.Count>MaximumSites)throw new InvalidDataException("Terrain-test file lists too many unkeyedSystems.");
            foreach(var item in unkeyedList)
                if(Id(item) is not {} system||system==0||system>FactionIdentity.SystemMask||!unkeyed.Add(system))
                    throw new InvalidDataException("Terrain-test unkeyedSystems holds an invalid or repeated systemAddress.");
        }
        else if(root.ContainsKey("unkeyedSystems"))throw new InvalidDataException("Terrain-test unkeyedSystems is not an array.");
        var overrides=new List<Override>();
        if(root["overrides"] is JsonArray overrideList)
        {
            if(overrideList.Count>MaximumSites)throw new InvalidDataException("Terrain-test file lists too many overrides.");
            foreach(var item in overrideList)
            {
                var entry=ParseOverride(item);
                if(overrides.Any(o=>o.System==entry.System&&o.MarketId==entry.MarketId))throw new InvalidDataException("Terrain-test file repeats an override.");
                overrides.Add(entry);
            }
        }
        else if(root.ContainsKey("overrides"))throw new InvalidDataException("Terrain-test overrides is not an array.");
        var clones=new List<Clone>();
        if(root["clones"] is JsonArray cloneList)
        {
            if(cloneList.Count>MaximumSites)throw new InvalidDataException("Terrain-test file lists too many clones.");
            foreach(var item in cloneList)
            {
                var entry=ParseClone(item,clones.Count);
                if(clones.Any(c=>c.Label==entry.Label))throw new InvalidDataException("Terrain-test file repeats a clone label.");
                if(clones.Any(c=>c.System==entry.System&&c.SourceMarketId==entry.SourceMarketId&&c.ShiftMeters==entry.ShiftMeters&&c.KeepSiteId==entry.KeepSiteId))
                    throw new InvalidDataException("Terrain-test file repeats a clone (same source, shift and keepSiteId).");
                clones.Add(entry);
            }
        }
        else if(root.ContainsKey("clones"))throw new InvalidDataException("Terrain-test clones is not an array.");
        var list=root["sites"] as JsonArray;
        if(list is null&&root.ContainsKey("sites"))throw new InvalidDataException("Terrain-test sites is not an array.");
        if((list?.Count??0)+overrides.Count+clones.Count==0||list?.Count>MaximumSites)throw new InvalidDataException("Terrain-test file lists no sites or too many.");
        var sites=new List<Site>();var ids=new HashSet<ulong>();
        foreach(var item in list??[])
        {
            var site=ParseSite(item);
            if(!ids.Add(site.SiteId))throw new InvalidDataException("Terrain-test file repeats a bodysiteId.");
            sites.Add(site);
        }
        // The clones' ids are counted down from the top of each reserved block; no site may hold one.
        var marketIds=sites.Select(s=>s.Market?.MarketId).OfType<ulong>().ToHashSet();
        if(overrides.Any(o=>clones.Any(c=>c.MarketId==o.MarketId)))throw new InvalidDataException("Terrain-test override names a clone's market id.");
        if(clones.Any(c=>marketIds.Contains(c.MarketId)||!c.KeepSiteId&&ids.Contains(c.SiteId)))
            throw new InvalidDataException("Terrain-test site holds an id of a clone (clones count down from the top of the reserved market and site blocks).");
        return new(sites,reveal,officialKey,overrides,clones,unkeyed);
    }

    private static Site ParseSite(JsonNode? item)
    {
        if(item is not JsonObject site||site.Any(p=>!SiteMembers.Contains(p.Key)))throw new InvalidDataException("Terrain-test site has an unknown member.");
        var label=Text(site["label"])??"";
        InvalidDataException Bad(string what)=>new("Terrain-test site "+(label.Length is >0 and <=16?label+" ":"")+what);
        if(label.Length>MaximumText||label.Any(char.IsControl))throw Bad("has an invalid label.");
        if(Id(site["systemAddress"]) is not {} system||system==0||system>FactionIdentity.SystemMask)throw Bad("has an invalid systemAddress.");
        uint body;
        if(Id(site["bodyAddr"]) is {} address)
        {
            if((address&FactionIdentity.SystemMask)!=system||address>>55==0)throw Bad("has a bodyAddr of another system or no body.");
            body=(uint)(address>>55);
            if(site["bodyId"] is not null&&Id(site["bodyId"])!=body)throw Bad("has a bodyId that differs from its bodyAddr.");
        }
        else if(Id(site["bodyId"]) is {} index&&index is >0 and <512)body=(uint)index;
        else throw Bad("names no body (bodyId 1-511 or bodyAddr).");
        if(Number(site["bodyRadiusMeters"]) is not {} radius||radius is <MinimumRadius or >MaximumRadius)throw Bad("has an invalid bodyRadiusMeters.");
        if(Number(site["latitude"]) is not {} latitude||latitude is < -90 or >90)throw Bad("has an invalid latitude.");
        if(Number(site["longitude"]) is not {} longitude||longitude is < -360 or >360)throw Bad("has an invalid longitude.");
        var offset=site["heightOffsetMeters"] is null?0:Number(site["heightOffsetMeters"])??double.NaN;
        if(double.IsNaN(offset)||Math.Abs(offset)>MaximumOffset)throw Bad("has an invalid heightOffsetMeters.");
        var id=Id(site["bodysiteId"]);
        if(id is not (>=FirstSiteId and <=LastSiteId))throw Bad("has a bodysiteId outside the reserved block.");
        if(Text(site["name"]) is not {Length:>0 and <=MaximumText} name||name.Any(char.IsControl))throw Bad("has an invalid name.");
        if(site["entry"] is not JsonObject entry||entry.Any(p=>Written.Contains(p.Key)))throw Bad("has no entry object, or one that carries bodysiteId, instances or name.");
        if(Id(entry["bodyrot"]) is not 1||Text(entry["bodysiteprototype"]) is not {Length:>0})throw Bad("entry is not a surface body site (bodyrot 1, bodysiteprototype).");
        if(entry.ToJsonString().Length>MaximumEntryBytes)throw Bad("entry exceeds its bound.");
        var copy=(JsonObject)entry.DeepClone();
        // Flattening overrides replace the entry's member in place (or are appended when the captured entry has none).
        foreach(var member in Flattening)
        {
            if(!site.TryGetPropertyValue(member,out var value))continue;
            if(member=="flatteningTextureOverride"?value is not null&&(Text(value) is not {} texture||texture.Length>MaximumText||texture.Any(char.IsControl))
                :value is not null&&Number(value) is not (>=-1 and <=MaximumFlattening))throw Bad("has an invalid "+member+".");
            copy[member]=value?.DeepClone();
        }
        TestMarket? market=null;
        if(site["market"] is {} node)
        {
            if(node is not JsonObject m||m.Any(p=>!MarketMembers.Contains(p.Key))||Id(m["marketId"]) is not (>=FirstMarketId and <=LastMarketId)
                ||!Bounded(Text(m["name"]))||!Bounded(Text(m["faction"]))||!Bounded(Text(m["bodyName"])))
                throw Bad("has an invalid market (marketId in the reserved block, name, faction, bodyName).");
            if(Text(copy["bodysiteprototype"])!="OnFootSettlementBodySite")throw Bad("market entry is not an OnFootSettlementBodySite.");
            if(Text(copy["scenarioCSMName"])==ConflictZones.SettlementScenario)throw Bad("market entry is a conflict-zone settlement.");
            JsonObject? head=null;
            if(m.ContainsKey("head"))
            {
                if(m["head"] is not JsonObject given||given.Any(p=>!HeadMembers.Contains(p.Key)||p.Value is not JsonObject)||given.ToJsonString().Length>MaximumEntryBytes)
                    throw Bad("has an invalid market head (objects only: "+string.Join(", ",HeadMembers)+").");
                head=(JsonObject)given.DeepClone();
            }
            market=new(Id(m["marketId"])!.Value,Text(m["name"])!,Text(m["faction"])!,Text(m["bodyName"])!){Head=head};
        }
        return new(label,system,body,radius,latitude,longitude,offset,id.Value,name,copy){Market=market};
    }

    private static Override ParseOverride(JsonNode? item)
    {
        if(item is not JsonObject entry||entry.Any(p=>!OverrideMembers.Contains(p.Key)))throw new InvalidDataException("Terrain-test override has an unknown member.");
        var label=Text(entry["label"])??"";
        if(label.Length>MaximumText||label.Any(char.IsControl))throw new InvalidDataException("Terrain-test override has an invalid label.");
        if(Id(entry["systemAddress"]) is not {} system||system==0||system>FactionIdentity.SystemMask)throw new InvalidDataException("Terrain-test override has an invalid systemAddress.");
        if(Id(entry["marketId"]) is not {} market||market==0)throw new InvalidDataException("Terrain-test override has an invalid marketId.");
        if(Number(entry["shiftMeters"]) is not {} shift||Math.Abs(shift)>MaximumShift||shift==0)throw new InvalidDataException("Terrain-test override has an invalid shiftMeters.");
        return new(label,system,market,shift);
    }

    private static Clone ParseClone(JsonNode? item,int index)
    {
        if(item is not JsonObject entry||entry.Any(p=>!CloneMembers.Contains(p.Key)))throw new InvalidDataException("Terrain-test clone has an unknown member.");
        if(Text(entry["label"]) is not {Length:>0 and <=MaximumCloneLabel} label||label.Any(char.IsControl))throw new InvalidDataException("Terrain-test clone has an invalid label.");
        InvalidDataException Bad(string what)=>new("Terrain-test clone "+label+" "+what);
        if(entry.TryGetPropertyValue("note",out var note)&&(Text(note) is not {} text||text.Length>4*MaximumText||text.Any(char.IsControl)))throw Bad("has an invalid note.");
        if(Id(entry["systemAddress"]) is not {} system||system==0||system>FactionIdentity.SystemMask)throw Bad("has an invalid systemAddress.");
        if(Id(entry["marketId"]) is not {} market||market==0||market is >=FirstMarketId and <=LastMarketId)
            throw Bad("has an invalid marketId (a served market outside the reserved block).");
        if(Number(entry["shiftMeters"]) is not {} shift||Math.Abs(shift)>MaximumShift||shift==0)throw Bad("has an invalid shiftMeters.");
        var keep=entry["keepSiteId"]?.GetValueKind() switch{JsonValueKind.True=>true,JsonValueKind.False=>false,_=>throw Bad("has no boolean keepSiteId.")};
        return new(label,system,market,shift,keep,LastMarketId-(ulong)index,keep?0:LastSiteId-(ulong)index);
    }

    /// <summary>
    /// The arrival pose moved by <paramref name="shift"/> metres along its latitude circle: position and orientation turned together about the body's pole
    /// axis (+Y), so the distance from the centre and the site's heading relative to the surface are kept. Null when the pose is on the pole axis.
    /// </summary>
    internal static (double X,double Y,double Z,double RotX,double RotY,double RotZ)? Shift(double x,double y,double z,double rx,double ry,double rz,double shift)
    {
        var ring=Math.Sqrt(x*x+z*z);
        if(!(ring>1)||!double.IsFinite(shift))return null;
        // Turning by -a about +Y raises lon = atan2(z, x) by a.
        var a=shift/ring;var phi=-a;
        double c=Math.Cos(phi),sn=Math.Sin(phi);
        double nx=x*c+z*sn,nz=-x*sn+z*c;
        // Orientation: q' = qY(phi) * q.
        var angle=Math.Sqrt(rx*rx+ry*ry+rz*rz);
        double qw=Math.Cos(angle/2),qx=0,qy=0,qz=0;
        if(angle>1e-12){var k=Math.Sin(angle/2)/angle;qx=rx*k;qy=ry*k;qz=rz*k;}
        double hw=Math.Cos(phi/2),hy=Math.Sin(phi/2);
        double w2=hw*qw-hy*qy,x2=hw*qx+hy*qz,y2=hw*qy+hy*qw,z2=hw*qz-hy*qx;
        if(w2<0){w2=-w2;x2=-x2;y2=-y2;z2=-z2;}
        var half=Math.Acos(Math.Clamp(w2,-1,1));var sinHalf=Math.Sin(half);
        double ox=0,oy=0,oz=0;
        if(sinHalf>1e-12){var f=2*half/sinHalf;ox=x2*f;oy=y2*f;oz=z2*f;}
        return (Math.Round(nx,6),y,Math.Round(nz,6),Math.Round(ox,6),Math.Round(oy,6),Math.Round(oz,6));
    }

    private static bool Bounded(string? text)=>text is {Length:>0 and <=MaximumText}&&!text.Any(char.IsControl);

    private static readonly Lazy<Selection?> environment=new(()=>FromPath(Environment.GetEnvironmentVariable(Variable)));
    /// <summary>The environment's selection, read once per process (a changed file needs a restart).</summary>
    internal static Selection? FromEnvironment()=>environment.Value;

    /// <summary>The file at <paramref name="path"/>, or null: off (unset or empty) or unusable (one refusal line; the path itself is not logged).</summary>
    internal static Selection? FromPath(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        try
        {
            var info=new FileInfo(path.Trim());
            if(!info.Exists)throw new InvalidDataException("Terrain-test file does not exist.");
            if(info.Length>MaximumBytes)throw new InvalidDataException("Terrain-test file exceeds its bound.");
            var selection=Parse(File.ReadAllBytes(info.FullName));
            OfflineDiagnostics.Current?.Write("warning","data.authority","terrain-test.on","Terrain test is on (owner test aid): extra surface sites are served in the file's systems.",
                new Dictionary<string,string?>{["variable"]=Variable,["sites"]=selection.Sites.Count.ToString(CultureInfo.InvariantCulture),
                    ["clones"]=selection.Clones.Count.ToString(CultureInfo.InvariantCulture),
                    ["systems"]=string.Join(",",selection.Sites.Select(s=>s.System).Concat(selection.Clones.Select(c=>c.System))
                        .Concat(selection.Overrides.Select(o=>o.System)).Distinct().Select(s=>s.ToString(CultureInfo.InvariantCulture))),
                    ["unkeyedSystems"]=string.Join(",",selection.Unkeyed.Order().Select(s=>s.ToString(CultureInfo.InvariantCulture)))});
            return selection;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("error","data.authority","terrain-test.invalid","The terrain test file is unusable; the test stays off.",
                new Dictionary<string,string?>{["variable"]=Variable},exception:error);
            return null;
        }
    }

    /// <summary>The site's arrival pose: <see cref="BodySiteFields.Pose"/> on a sphere of mean radius + height offset.</summary>
    internal static (double X,double Y,double Z,double RotX,double RotY,double RotZ) Pose(Site site)=>
        BodySiteFields.Pose(new BodySite(site.Body,"",site.BodyRadius+site.HeightOffset,site.Latitude,site.Longitude));

    /// <summary>The served entry: bodysiteId, the file's entry members in their order, instances.0.arrival (the captured member order), name.</summary>
    internal static JsonObject Entry(Site site)
    {
        var (x,y,z,rx,ry,rz)=Pose(site);
        var entry=new JsonObject{["bodysiteId"]=site.SiteId};
        foreach(var (key,value) in site.Entry)entry[key]=value?.DeepClone();
        entry["instances"]=new JsonObject{["0"]=new JsonObject{["arrival"]=new JsonObject
        {
            ["starsystem_id"]=site.System,["systemAddress"]=site.System,["bodyAddr"]=site.BodyAddress,["posX"]=x,["posY"]=y,["posZ"]=z,
            ["rotX"]=rx,["rotY"]=ry,["rotZ"]=rz,["timestamp"]=null,["state"]="success",
        }}};
        entry["name"]=site.Name;
        return entry;
    }

    /// <summary>
    /// The document with the selection's sites of its system appended to unownedSettlements, lastChanged moved forward deterministically (never past now);
    /// else the same instance. Idempotent: a site whose id the document already serves is not added again. The cached document keeps an empty
    /// discoveredBodySites (NativeBodySiteDiscovery.Personalize moves the stamp only then); <see cref="Reveal"/> lists the ids in the final reply.
    /// </summary>
    internal static StarsystemDocument Apply(StarsystemDocument document,Selection? selection,long nowUnixSeconds)
    {
        if(selection is null)return document;
        var sites=selection.For(document.Address);
        var overrides=selection.OverridesFor(document.Address);
        var clones=selection.ClonesFor(document.Address);
        if(sites.Count==0&&overrides.Count==0&&clones.Count==0)return document;
        if(!selection.Keyed(document.Address))
        {
            if(selection.FirstReport(document.Address))
                OfflineDiagnostics.Current?.Write("warning","data.authority","terrain-test.unkeyed","The terrain test system has no official system key and is not in unkeyedSystems; its test sites are not served.",
                    new Dictionary<string,string?>{["system"]=document.Address.ToString(CultureInfo.InvariantCulture)});
            return document;
        }
        try
        {
            var json=Apply(document.Json,sites,nowUnixSeconds,out var stamp,out var added,overrides,clones);
            if(ReferenceEquals(json,document.Json))return document;
            if(selection.FirstReport(document.Address))
                OfflineDiagnostics.Current?.Write("warning","data.authority","terrain-test.served","Terrain test sites are served in this system.",
                    new Dictionary<string,string?>{["system"]=document.Address.ToString(CultureInfo.InvariantCulture),["sites"]=added.ToString(CultureInfo.InvariantCulture)});
            return document with{Json=json,LastChanged=stamp??document.LastChanged};
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","terrain-test.failed","The terrain test sites could not be written; the plain document is served.",
                new Dictionary<string,string?>{["system"]=document.Address.ToString(CultureInfo.InvariantCulture)},exception:error);
            return document;
        }
    }

    internal static string Apply(string json,IReadOnlyList<Site> sites,long nowUnixSeconds,out long? lastChanged,out int added,IReadOnlyList<Override>? overrides=null,
        IReadOnlyList<Clone>? clones=null)
    {
        lastChanged=null;added=0;
        if(JsonNode.Parse(json) is not JsonObject root||root["starsystem"] is not JsonObject outer||outer["starsystem"] is not JsonObject inner)return json;
        var used=ConflictZones.AllSiteIds(outer);
        if(outer["unownedSettlements"] is not JsonObject unowned)outer["unownedSettlements"]=unowned=new JsonObject();
        var ids=new List<ulong>();
        var markets=MarketIds(outer);
        foreach(var site in sites)
        {
            if(site.Market is {} market)
            {
                if(markets.Contains(market.MarketId)||!used.Add(site.SiteId))continue;
                AddMarket(outer,inner,site,market);markets.Add(market.MarketId);ids.Add(site.SiteId);
                continue;
            }
            if(!used.Add(site.SiteId))continue;
            var key=unowned.Count;
            while(unowned.ContainsKey(key.ToString(CultureInfo.InvariantCulture)))key++;
            unowned[key.ToString(CultureInfo.InvariantCulture)]=Entry(site);
            ids.Add(site.SiteId);
        }
        // Clones copy their source as served, before an override moves it; a clone whose market id (or new site id) the document serves is not added again.
        foreach(var item in clones??[])
        {
            if(markets.Contains(item.MarketId)||!item.KeepSiteId&&used.Contains(item.SiteId))continue;
            if(CloneMarket(outer,item) is {} skipped)
            {
                OfflineDiagnostics.Current?.Write("warning","data.authority","terrain-test.clone.skipped","A terrain test clone is not served.",
                    new Dictionary<string,string?>{["clone"]=item.Label,["market"]=item.SourceMarketId.ToString(CultureInfo.InvariantCulture),["reason"]=skipped});
                continue;
            }
            markets.Add(item.MarketId);
            if(!item.KeepSiteId)used.Add(item.SiteId);
            ids.Add(item.MarketId);
        }
        foreach(var item in overrides??[])
            if(ShiftMarket(outer,item))ids.Add(item.MarketId^0x5348_4946_5400_0000UL);
        if(ids.Count==0)return json;
        added=ids.Count;
        var last=Id(inner["lastChanged"]) is {} value?(long)value:0;
        if(ConflictZones.Bump(last,ids.Aggregate(BodySiteFields.Mix(0x5445_5252_4149_4EUL^(Id(inner["id"])??0)),(fold,id)=>BodySiteFields.Mix(fold^id)),nowUnixSeconds) is {} bumped)
        {inner["lastChanged"]=bumped;lastChanged=bumped;}
        return root.ToJsonString(Options);
    }

    /// <summary>Shifts the served market's arrival pose. Not idempotent: the catalog runs the pass once on each freshly built or pinned document.</summary>
    private static bool ShiftMarket(JsonObject outer,Override item)
    {
        if(outer["polities"] is not JsonObject polities)return false;
        foreach(var (_,polity) in polities)
        {
            if(polity?["markets"]?[item.MarketId.ToString(CultureInfo.InvariantCulture)] is not JsonObject market
                ||market["instances"]?["0"]?["arrival"] is not JsonObject arrival)continue;
            if(Number(arrival["posX"]) is not {} x||Number(arrival["posY"]) is not {} y||Number(arrival["posZ"]) is not {} z
                ||Number(arrival["rotX"]) is not {} rx||Number(arrival["rotY"]) is not {} ry||Number(arrival["rotZ"]) is not {} rz)return false;
            if(Shift(x,y,z,rx,ry,rz,item.ShiftMeters) is not {} moved)return false;
            arrival["posX"]=moved.X;arrival["posZ"]=moved.Z;arrival["rotX"]=moved.RotX;arrival["rotY"]=moved.RotY;arrival["rotZ"]=moved.RotZ;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Adds the clone to its source market's polity: the source record deep-copied in its member order, with id, name, bodysiteId (and the arrival's
    /// body_site_id, which colony records carry) replaced and the arrival pose shifted. Null when added; else why nothing was added.
    /// </summary>
    private static string? CloneMarket(JsonObject outer,Clone item)
    {
        if(outer["polities"] is not JsonObject polities)return "source not served";
        foreach(var (_,polity) in polities)
        {
            if(polity?["markets"] is not JsonObject markets||markets[item.SourceMarketId.ToString(CultureInfo.InvariantCulture)] is not JsonObject source)continue;
            if(Id(source["bodysiteId"]) is not {} sourceSite||Text(source["name"]) is not {} name)return "source has no bodysiteId or name";
            if(Text(source["scenarioCSMName"])==ConflictZones.SettlementScenario)return "source is a conflict-zone settlement";
            var copy=(JsonObject)source.DeepClone();
            if(copy["instances"]?["0"]?["arrival"] is not JsonObject arrival
                ||Number(arrival["posX"]) is not {} x||Number(arrival["posY"]) is not {} y||Number(arrival["posZ"]) is not {} z
                ||Number(arrival["rotX"]) is not {} rx||Number(arrival["rotY"]) is not {} ry||Number(arrival["rotZ"]) is not {} rz
                ||Shift(x,y,z,rx,ry,rz,item.ShiftMeters) is not {} moved)return "source pose missing or on the pole axis";
            var site=item.KeepSiteId?sourceSite:item.SiteId;
            arrival["posX"]=moved.X;arrival["posZ"]=moved.Z;arrival["rotX"]=moved.RotX;arrival["rotY"]=moved.RotY;arrival["rotZ"]=moved.RotZ;
            if(arrival.ContainsKey("body_site_id"))arrival["body_site_id"]=site;
            copy["id"]=item.MarketId;copy["name"]=name+" Clone "+item.Label;copy["bodysiteId"]=site;
            markets[item.MarketId.ToString(CultureInfo.InvariantCulture)]=copy;
            return null;
        }
        return "source not served";
    }

    private static HashSet<ulong> MarketIds(JsonObject outer)
    {
        var ids=new HashSet<ulong>();
        if(outer["polities"] is not JsonObject polities)return ids;
        foreach(var (_,polity) in polities)
            if(polity?["markets"] is JsonObject list)
                foreach(var (_,market) in list)
                    if(Id(market?["id"]) is {} id)ids.Add(id);
        return ids;
    }

    /// <summary>
    /// A market test site: an Odyssey settlement market in the shape our builder serves every pack settlement (StarsystemDocumentBuilder.WriteMarket +
    /// BodySiteFields.Write/WriteTail: head, the file's body-site members, instances, licensing, bodyName, colonisationLinks) under a test polity of an
    /// independent corporate faction (CAPTURE: polity and minorFactions members of an official settlement owner). The faction exists only in the served
    /// JSON: no server state (economy, BGS, missions, reputation) knows it, so the market has no services and nothing else reacts to it (POLICY, TEST aid).
    /// </summary>
    private static void AddMarket(JsonObject outer,JsonObject inner,Site site,TestMarket market)
    {
        var faction=FactionIdentity.Compose(FactionOrdinal,site.System);
        if(inner["minorFactions"] is not JsonObject factions)inner["minorFactions"]=factions=new JsonObject();
        var key=faction.ToString(CultureInfo.InvariantCulture);
        if(!factions.ContainsKey(key))factions[key]=new JsonObject
        {
            ["id"]=faction,["name"]=market.Faction,["influence"]=1.0,["influence_trend"]="",["homesystem_id"]=site.System,["government_name"]="corporate",
            ["type"]="corp",["majorfaction_id"]=FactionIdentity.Independent,["majorfaction_name"]="Independent",["state"]="none",["states"]=new JsonObject(),
            ["permits"]=new JsonObject{["region"]=new JsonObject(),["system"]=new JsonObject(),["regionHyperspacePermits"]=new JsonObject(),["systemHyperspacePermits"]=new JsonObject()},
            ["hidden"]=false,["issuesBounties"]=true,["player_faction"]=false,["isFindable"]=true,
        };
        if(outer["polities"] is not JsonObject polities)outer["polities"]=polities=new JsonObject();
        var polity=polities.Select(p=>p.Value).OfType<JsonObject>().FirstOrDefault(p=>Id(p["controllingMinorFaction"])==faction);
        if(polity is null)
        {
            using var laws=new MemoryStream();
            using(var writer=new Utf8JsonWriter(laws))
            {
                writer.WriteStartObject();PolityLaws.WriteCrimes(writer,"independent","corporate");writer.WriteStartObject("modifiers");writer.WriteEndObject();writer.WriteEndObject();
            }
            polity=new JsonObject
            {
                ["faction"]="independent",["government"]="corporate",["faction_id"]=FactionIdentity.Independent,["name"]=Text(inner["name"])??"",
                ["laws"]=JsonNode.Parse(laws.ToArray()),["illegalCommodities"]=new JsonObject(),["restrictedCommodities"]=new JsonObject(),
                ["controllingMinorFaction"]=faction,["markets"]=new JsonObject(),["illegalMicroresources"]=new JsonObject(),
            };
            var index=polities.Count;
            while(polities.ContainsKey(index.ToString(CultureInfo.InvariantCulture)))index++;
            polities[index.ToString(CultureInfo.InvariantCulture)]=polity;
        }
        var record=new JsonObject
        {
            ["id"]=market.MarketId,["name"]=market.Name,["outpostType"]="",["poiType"]="onFootSettlement",["colonisationTemplate"]="",["imported"]=new JsonObject(),
            ["exported"]=new JsonObject(),
        };
        // The head in the served record's order (BodySites/StarsystemDocumentBuilder.WriteMarket); a file head replaces a default or adds an optional member.
        JsonNode? Head(string name,JsonNode? fallback)=>market.Head?[name]?.DeepClone()??fallback;
        record["economies"]=Head("economies",new JsonObject());
        record["services"]=Head("services",new JsonObject());
        if(Head("livery_modules",null) is {} livery)record["livery_modules"]=livery;
        record["hasLandingPads"]=Head("hasLandingPads",new JsonObject{["small"]=1,["medium"]=1,["large"]=0});
        record["market_state"]="";record["bgs_state"]="none";record["next_bgs_state"]="none";record["links"]=new JsonObject();record["missions"]=new JsonObject();
        if(Head("activity_type",null) is {} activity)record["activity_type"]=activity;
        record["customizationStates"]=new JsonObject();
        foreach(var (name,value) in Entry(site))if(name!="name")record[name]=value?.DeepClone();
        record["licensing"]=new JsonObject{["horizons"]=1,["odyssey"]=1};
        record["bodyName"]=market.BodyName;
        record["colonisationLinks"]=new JsonObject();
        ((JsonObject)polity["markets"]!)[market.MarketId.ToString(CultureInfo.InvariantCulture)]=record;
    }

    /// <summary>
    /// The reply text with the served test sites of <paramref name="address"/> listed in discoveredBodySites (<see cref="Selection.Reveal"/>, keyed systems only),
    /// so the client knows them without a scan. Run on the final reply, after NativeBodySiteDiscovery.Personalize, so the commander's own stamp rule still
    /// applies to the cached document. Unchanged (the same string) when off, for another system, or when nothing is to add.
    /// </summary>
    internal static string Reveal(string json,Selection? selection,ulong address)
    {
        if(selection is null||!selection.Reveal)return json;
        var sites=selection.For(address);
        if(sites.Count==0||!selection.Keyed(address))return json;
        try
        {
            if(JsonNode.Parse(json) is not JsonObject root||root["starsystem"]?["unownedSettlements"] is not JsonObject unowned)return json;
            var served=unowned.Select(p=>Id(p.Value?["bodysiteId"])).OfType<ulong>().ToHashSet();
            sites=sites.Where(site=>site.Market is null).ToArray();
            if(root["discoveredBodySites"] is not JsonObject discovered)return json;
            var known=discovered.Select(p=>Id(p.Value)).OfType<ulong>().ToHashSet();
            var changed=false;
            foreach(var site in sites)
            {
                if(!served.Contains(site.SiteId)||!known.Add(site.SiteId))continue;
                var key=discovered.Count;
                while(discovered.ContainsKey(key.ToString(CultureInfo.InvariantCulture)))key++;
                discovered[key.ToString(CultureInfo.InvariantCulture)]=site.SiteId;changed=true;
            }
            return changed?root.ToJsonString(Options):json;
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","terrain-test.reveal.failed","The terrain test sites could not be revealed; the reply is served as built.",
                new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture)},exception:error);
            return json;
        }
    }

    private static string? Text(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.String?value.GetValue<string>():null;
    private static ulong? Id(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.Number&&value.TryGetValue<ulong>(out var id)?id
        :node is JsonValue other&&other.GetValueKind()==JsonValueKind.Number&&ulong.TryParse(other.ToJsonString(),NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:null;
    private static double? Number(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.Number&&value.TryGetValue<double>(out var number)
        &&double.IsFinite(number)?number:null;
}
