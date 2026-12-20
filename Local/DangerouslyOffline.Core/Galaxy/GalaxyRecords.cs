using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Galaxy;

/// <summary>One journal Parents element ({"Star":1}, {"Planet":3}, {"Null":0}).</summary>
public readonly record struct GalaxyParent(string Kind,uint BodyId);
/// <summary>One ring or belt (journal Scan Rings: metres, megatonnes).</summary>
public sealed record GalaxyRing(string Name,string RingClass,double? MassMT,double? InnerRad,double? OuterRad);

/// <summary>
/// One body of the galaxy store: the edo-body-pack/1 body record (journal Scan field names and units; see GALAXY-STORE.md section 4).
/// Every field except <see cref="BodyId"/> is optional (null = unknown). Materials, AtmosphereComposition and Composition are not kept
/// (memory budget: no consumer reads them). As an overlay patch, a non-null field overwrites the same field below it.
/// </summary>
public sealed record GalaxyBody(uint BodyId)
{
    public string? BodyName{get;init;}
    /// <summary>Star, Planet, Barycentre or BeltCluster (pack only; an overlay derives it from StarType/PlanetClass/the event).</summary>
    public string? BodyType{get;init;}
    public IReadOnlyList<GalaxyParent>? Parents{get;init;}
    public double? DistanceFromArrivalLS{get;init;}
    public string? StarType{get;init;}
    public int? Subclass{get;init;}
    public double? StellarMass{get;init;}
    /// <summary>Metres.</summary>
    public double? Radius{get;init;}
    public double? AbsoluteMagnitude{get;init;}
    public double? AgeMY{get;init;}
    public double? SurfaceTemperature{get;init;}
    public string? Luminosity{get;init;}
    public string? PlanetClass{get;init;}
    public double? MassEM{get;init;}
    /// <summary>m/s².</summary>
    public double? SurfaceGravity{get;init;}
    /// <summary>Pa.</summary>
    public double? SurfacePressure{get;init;}
    public bool? Landable{get;init;}
    public bool? TidalLock{get;init;}
    public string? TerraformState{get;init;}
    public string? Atmosphere{get;init;}
    public string? AtmosphereType{get;init;}
    public string? Volcanism{get;init;}
    public string? ReserveLevel{get;init;}
    /// <summary>Metres.</summary>
    public double? SemiMajorAxis{get;init;}
    public double? Eccentricity{get;init;}
    /// <summary>Degrees.</summary>
    public double? OrbitalInclination{get;init;}
    public double? Periapsis{get;init;}
    public double? AscendingNode{get;init;}
    public double? MeanAnomaly{get;init;}
    public string? MeanAnomalyEpoch{get;init;}
    /// <summary>Seconds (sign kept).</summary>
    public double? OrbitalPeriod{get;init;}
    public double? RotationPeriod{get;init;}
    /// <summary>Radians.</summary>
    public double? AxialTilt{get;init;}
    public IReadOnlyList<GalaxyRing>? Rings{get;init;}
    /// <summary>Provenance of the newest record merged into this body (edsm:…, spansh:…, journal:Scan, official:…).</summary>
    public string Source{get;init;}="";
    public string Updated{get;init;}="";

    /// <summary>Star, planet or anything else (barycentre, belt cluster, unknown).</summary>
    public NativeBodyKind Kind=>BodyType=="Star"||BodyType is null&&StarType is not null?NativeBodyKind.Star
        :BodyType=="Planet"||BodyType is null&&PlanetClass is not null?NativeBodyKind.Planet:NativeBodyKind.Other;

    /// <summary>This body with every non-null field of <paramref name="patch"/> (same BodyID) laid over it; provenance from the patch.</summary>
    public GalaxyBody Patch(GalaxyBody patch)=>new(BodyId)
    {
        BodyName=patch.BodyName??BodyName,BodyType=patch.BodyType??BodyType,Parents=patch.Parents??Parents,
        DistanceFromArrivalLS=patch.DistanceFromArrivalLS??DistanceFromArrivalLS,StarType=patch.StarType??StarType,Subclass=patch.Subclass??Subclass,
        StellarMass=patch.StellarMass??StellarMass,Radius=patch.Radius??Radius,AbsoluteMagnitude=patch.AbsoluteMagnitude??AbsoluteMagnitude,
        AgeMY=patch.AgeMY??AgeMY,SurfaceTemperature=patch.SurfaceTemperature??SurfaceTemperature,Luminosity=patch.Luminosity??Luminosity,
        PlanetClass=patch.PlanetClass??PlanetClass,MassEM=patch.MassEM??MassEM,SurfaceGravity=patch.SurfaceGravity??SurfaceGravity,
        SurfacePressure=patch.SurfacePressure??SurfacePressure,Landable=patch.Landable??Landable,TidalLock=patch.TidalLock??TidalLock,
        TerraformState=patch.TerraformState??TerraformState,Atmosphere=patch.Atmosphere??Atmosphere,AtmosphereType=patch.AtmosphereType??AtmosphereType,
        Volcanism=patch.Volcanism??Volcanism,ReserveLevel=patch.ReserveLevel??ReserveLevel,SemiMajorAxis=patch.SemiMajorAxis??SemiMajorAxis,
        Eccentricity=patch.Eccentricity??Eccentricity,OrbitalInclination=patch.OrbitalInclination??OrbitalInclination,Periapsis=patch.Periapsis??Periapsis,
        AscendingNode=patch.AscendingNode??AscendingNode,MeanAnomaly=patch.MeanAnomaly??MeanAnomaly,MeanAnomalyEpoch=patch.MeanAnomalyEpoch??MeanAnomalyEpoch,
        OrbitalPeriod=patch.OrbitalPeriod??OrbitalPeriod,RotationPeriod=patch.RotationPeriod??RotationPeriod,AxialTilt=patch.AxialTilt??AxialTilt,
        Rings=patch.Rings??Rings,Source=patch.Source.Length>0?patch.Source:Source,Updated=patch.Updated.Length>0?patch.Updated:Updated,
    };

    /// <summary>Estimated managed size in bytes (cache budget; overstates rather than understates).</summary>
    internal long EstimatedBytes=>640+GalaxyJson.Chars(BodyName)+GalaxyJson.Chars(StarType)+GalaxyJson.Chars(PlanetClass)+GalaxyJson.Chars(Atmosphere)
        +GalaxyJson.Chars(Volcanism)+GalaxyJson.Chars(Source)+GalaxyJson.Chars(Updated)+GalaxyJson.Chars(MeanAnomalyEpoch)+(Parents?.Count??0)*48
        +(Rings?.Sum(ring=>120+GalaxyJson.Chars(ring.Name)+GalaxyJson.Chars(ring.RingClass))??0);

    /// <summary>Reads one body record (shard body or overlay "body" object). A member of the wrong kind or out of range counts as absent.</summary>
    internal static GalaxyBody Read(JsonElement e,uint bodyId,string source,string updated)
    {
        double? D(string name)=>GalaxyJson.Number(e,name);
        string? S(string name)=>GalaxyJson.Text(e,name);
        bool? B(string name)=>GalaxyJson.Flag(e,name);
        return new(bodyId)
        {
            BodyName=S("BodyName"),BodyType=S("BodyType"),Parents=ReadParents(e),DistanceFromArrivalLS=GalaxyJson.NonNegative(D("DistanceFromArrivalLS")),
            StarType=S("StarType"),Subclass=e.TryGetProperty("Subclass",out var sub)&&sub.ValueKind==JsonValueKind.Number&&sub.TryGetInt32(out var subclass)?subclass:null,
            StellarMass=GalaxyJson.NonNegative(D("StellarMass")),Radius=GalaxyJson.Positive(D("Radius")),AbsoluteMagnitude=D("AbsoluteMagnitude"),AgeMY=D("Age_MY"),
            SurfaceTemperature=GalaxyJson.NonNegative(D("SurfaceTemperature")),Luminosity=S("Luminosity"),PlanetClass=S("PlanetClass"),
            MassEM=GalaxyJson.NonNegative(D("MassEM")),SurfaceGravity=GalaxyJson.NonNegative(D("SurfaceGravity")),SurfacePressure=GalaxyJson.NonNegative(D("SurfacePressure")),
            Landable=B("Landable"),TidalLock=B("TidalLock"),TerraformState=S("TerraformState"),Atmosphere=S("Atmosphere"),AtmosphereType=S("AtmosphereType"),
            Volcanism=S("Volcanism"),ReserveLevel=S("ReserveLevel"),SemiMajorAxis=GalaxyJson.NonNegative(D("SemiMajorAxis")),Eccentricity=GalaxyJson.NonNegative(D("Eccentricity")),
            OrbitalInclination=D("OrbitalInclination"),Periapsis=D("Periapsis"),AscendingNode=D("AscendingNode"),MeanAnomaly=D("MeanAnomaly"),
            MeanAnomalyEpoch=S("MeanAnomalyEpoch"),OrbitalPeriod=D("OrbitalPeriod"),RotationPeriod=D("RotationPeriod"),AxialTilt=D("AxialTilt"),Rings=ReadRings(e),
            Source=S("src") is {} src?src:source,Updated=S("updated") is {} at?at:updated,
        };
    }
    private static GalaxyParent[]? ReadParents(JsonElement e)
    {
        if(!e.TryGetProperty("Parents",out var list)||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>64)return null;
        var parents=new List<GalaxyParent>();
        foreach(var item in list.EnumerateArray())
            if(item.ValueKind==JsonValueKind.Object)
                foreach(var member in item.EnumerateObject())
                    if(member.Value.ValueKind==JsonValueKind.Number&&member.Value.TryGetUInt32(out var id)&&id<=GalaxyJson.MaximumBodyId&&member.Name.Length is >0 and <=32)
                        parents.Add(new(member.Name,id));
        return parents.ToArray();
    }
    private static GalaxyRing[]? ReadRings(JsonElement e)
    {
        if(!e.TryGetProperty("Rings",out var list)||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>64)return null;
        return list.EnumerateArray().Where(item=>item.ValueKind==JsonValueKind.Object).Select(item=>new GalaxyRing(GalaxyJson.Text(item,"Name")??"",
            GalaxyJson.Text(item,"RingClass")??"",GalaxyJson.NonNegative(GalaxyJson.Number(item,"MassMT")),GalaxyJson.NonNegative(GalaxyJson.Number(item,"InnerRad")),
            GalaxyJson.NonNegative(GalaxyJson.Number(item,"OuterRad")))).ToArray();
    }

    /// <summary>Writes the body's known fields with journal names (no BodyID, src or updated: an overlay "body" object or an API view).</summary>
    internal void WriteFields(Utf8JsonWriter w)
    {
        void S(string name,string? value){if(value is not null)w.WriteString(name,value);}
        void D(string name,double? value){if(value is {} v)w.WriteNumber(name,v);}
        void B(string name,bool? value){if(value is {} v)w.WriteBoolean(name,v);}
        S("BodyName",BodyName);S("BodyType",BodyType);
        if(Parents is not null)
        {
            w.WriteStartArray("Parents");
            foreach(var parent in Parents){w.WriteStartObject();w.WriteNumber(parent.Kind,parent.BodyId);w.WriteEndObject();}
            w.WriteEndArray();
        }
        D("DistanceFromArrivalLS",DistanceFromArrivalLS);S("StarType",StarType);if(Subclass is {} sub)w.WriteNumber("Subclass",sub);D("StellarMass",StellarMass);
        D("Radius",Radius);D("AbsoluteMagnitude",AbsoluteMagnitude);D("Age_MY",AgeMY);D("SurfaceTemperature",SurfaceTemperature);S("Luminosity",Luminosity);
        S("PlanetClass",PlanetClass);D("MassEM",MassEM);D("SurfaceGravity",SurfaceGravity);D("SurfacePressure",SurfacePressure);B("Landable",Landable);
        B("TidalLock",TidalLock);S("TerraformState",TerraformState);S("Atmosphere",Atmosphere);S("AtmosphereType",AtmosphereType);S("Volcanism",Volcanism);
        S("ReserveLevel",ReserveLevel);D("SemiMajorAxis",SemiMajorAxis);D("Eccentricity",Eccentricity);D("OrbitalInclination",OrbitalInclination);
        D("Periapsis",Periapsis);D("AscendingNode",AscendingNode);D("MeanAnomaly",MeanAnomaly);S("MeanAnomalyEpoch",MeanAnomalyEpoch);
        D("OrbitalPeriod",OrbitalPeriod);D("RotationPeriod",RotationPeriod);D("AxialTilt",AxialTilt);
        if(Rings is not null)
        {
            w.WriteStartArray("Rings");
            foreach(var ring in Rings)
            {
                w.WriteStartObject();w.WriteString("Name",ring.Name);w.WriteString("RingClass",ring.RingClass);
                D("MassMT",ring.MassMT);D("InnerRad",ring.InnerRad);D("OuterRad",ring.OuterRad);w.WriteEndObject();
            }
            w.WriteEndArray();
        }
    }
    /// <summary>The known fields as one canonical JSON object (change detection: provenance is not part of it).</summary>
    internal string Canonical()=>GalaxyJson.Write(w=>{w.WriteStartObject();w.WriteNumber("BodyID",BodyId);WriteFields(w);w.WriteEndObject();});
    /// <summary>
    /// <see cref="Canonical"/> without the change-neutral fields: MeanAnomaly and its epoch move with every rescan (orbital motion) and
    /// DistanceFromArrivalLS drifts with it, so a rescan that changes only these is not a discovery (no line is appended for it).
    /// </summary>
    internal string Lasting()=>(this with{MeanAnomaly=null,MeanAnomalyEpoch=null,DistanceFromArrivalLS=null}).Canonical();
}

/// <summary>One economy share of a station (display name, proportion 0..1).</summary>
public readonly record struct GalaxyEconomyShare(string Name,double Proportion);

/// <summary>
/// One station of the galaxy store: the edo-station-pack/1 record (journal Docked/Location/ApproachSettlement names; GALAXY-STORE.md section 4).
/// Optional fields are null when unknown. <see cref="PlacementRank"/> is the rank of the layer that set Latitude/Longitude (merge result only).
/// </summary>
public sealed record GalaxyStation(ulong MarketId)
{
    public string? StationName{get;init;}
    /// <summary>Journal StationType (Orbis, Coriolis, Outpost, CraterPort, OnFootSettlement, ...); unknown dump types pass through.</summary>
    public string? StationType{get;init;}
    /// <summary>The raw dump type ("Orbis Starport", "Odyssey Settlement", ...): what the economy pack calls the market type.</summary>
    public string? TypeDisplay{get;init;}
    public bool? Surface{get;init;}
    public double? DistFromStarLS{get;init;}
    public (int Small,int Medium,int Large)? LandingPads{get;init;}
    public string? StationEconomy{get;init;}
    public IReadOnlyList<GalaxyEconomyShare>? StationEconomies{get;init;}
    public string? FactionName{get;init;}
    public string? FactionState{get;init;}
    public string? StationGovernment{get;init;}
    public string? StationAllegiance{get;init;}
    public IReadOnlyList<string>? StationServices{get;init;}
    public string? BodyName{get;init;}
    public uint? BodyId{get;init;}
    public double? Latitude{get;init;}
    public double? Longitude{get;init;}
    public string? StationState{get;init;}
    public bool? HasMarket{get;init;}
    public bool? IsCarrier{get;init;}
    public bool? IsConstructionDepot{get;init;}
    /// <summary>POLICY (maintainer): a secret object ("secret": true in pack/overlay/custom data; journal lines never set it) is not made known by a nav
    /// beacon scan (<see cref="Economy.BodySite.Secret"/>).</summary>
    public bool? Secret{get;init;}
    public string Source{get;init;}="";
    public string Updated{get;init;}="";
    /// <summary>Rank (<see cref="GalaxyRank"/>) of the layer that supplied Latitude/Longitude; 0 when the station has none.</summary>
    public int PlacementRank{get;init;}
    /// <summary>The client-tree epoch of the workspace journal line that supplied <see cref="BodyId"/> (a player's ApproachSettlement: the index is
    /// already in the client frame, GALAXY-STORE.md section 11); null when the index came from a pack, the dump or an official line (dump frame).</summary>
    public int? ClientEpoch{get;init;}

    /// <summary>A fleet carrier (pack flag, journal type or dump type): never a settlement, a document market or a discovery.</summary>
    public bool Carrier=>IsCarrier==true||StationType=="FleetCarrier"||TypeDisplay?.Contains("Carrier",StringComparison.OrdinalIgnoreCase)==true;

    public GalaxyStation Patch(GalaxyStation patch,int rank)
    {
        var placed=patch.Latitude is not null&&patch.Longitude is not null;
        return new(MarketId)
        {
            StationName=patch.StationName??StationName,StationType=patch.StationType??StationType,TypeDisplay=patch.TypeDisplay??TypeDisplay,Surface=patch.Surface??Surface,
            DistFromStarLS=patch.DistFromStarLS??DistFromStarLS,LandingPads=patch.LandingPads??LandingPads,StationEconomy=patch.StationEconomy??StationEconomy,
            StationEconomies=patch.StationEconomies??StationEconomies,FactionName=patch.FactionName??FactionName,FactionState=patch.FactionState??FactionState,
            StationGovernment=patch.StationGovernment??StationGovernment,StationAllegiance=patch.StationAllegiance??StationAllegiance,
            StationServices=patch.StationServices??StationServices,BodyName=patch.BodyName??BodyName,BodyId=patch.BodyId??BodyId,
            Latitude=placed?patch.Latitude:Latitude,Longitude=placed?patch.Longitude:Longitude,StationState=patch.StationState??StationState,
            HasMarket=patch.HasMarket??HasMarket,IsCarrier=patch.IsCarrier??IsCarrier,IsConstructionDepot=patch.IsConstructionDepot??IsConstructionDepot,Secret=patch.Secret??Secret,
            Source=patch.Source.Length>0?patch.Source:Source,Updated=patch.Updated.Length>0?patch.Updated:Updated,PlacementRank=placed?rank:PlacementRank,
            ClientEpoch=patch.BodyId is not null?patch.ClientEpoch:ClientEpoch,
        };
    }

    internal long EstimatedBytes=>420+GalaxyJson.Chars(StationName)+GalaxyJson.Chars(StationType)+GalaxyJson.Chars(TypeDisplay)+GalaxyJson.Chars(StationEconomy)
        +GalaxyJson.Chars(FactionName)+GalaxyJson.Chars(FactionState)+GalaxyJson.Chars(StationGovernment)+GalaxyJson.Chars(StationAllegiance)+GalaxyJson.Chars(BodyName)
        +GalaxyJson.Chars(Source)+GalaxyJson.Chars(Updated)+(StationEconomies?.Sum(item=>48+GalaxyJson.Chars(item.Name))??0)+(StationServices?.Sum(item=>32+GalaxyJson.Chars(item))??0);

    /// <summary>Reads one station record (shard station or overlay "station" object). Mistyped or out-of-range members count as absent.</summary>
    internal static GalaxyStation Read(JsonElement e,ulong marketId,string source,string updated)
    {
        (int,int,int)? pads=null;
        if(e.TryGetProperty("LandingPads",out var p)&&p.ValueKind==JsonValueKind.Object)
            pads=(Pad(p,"Small"),Pad(p,"Medium"),Pad(p,"Large"));
        string? faction=null,state=null;
        if(e.TryGetProperty("StationFaction",out var f))
        {
            if(f.ValueKind==JsonValueKind.Object){faction=GalaxyJson.Text(f,"Name");state=GalaxyJson.Text(f,"FactionState");}
            else if(f.ValueKind==JsonValueKind.String)faction=GalaxyJson.Clip(f.GetString());
        }
        GalaxyEconomyShare[]? economies=null;
        if(e.TryGetProperty("StationEconomies",out var list)&&list.ValueKind==JsonValueKind.Array&&list.GetArrayLength()<=32)
            economies=list.EnumerateArray().Where(item=>item.ValueKind==JsonValueKind.Object&&GalaxyJson.Text(item,"Name") is not null)
                .Select(item=>new GalaxyEconomyShare(GalaxyJson.Text(item,"Name")!,GalaxyJson.NonNegative(GalaxyJson.Number(item,"Proportion"))??0)).ToArray();
        string[]? services=null;
        if(e.TryGetProperty("StationServices",out var s)&&s.ValueKind==JsonValueKind.Array&&s.GetArrayLength()<=128)
            services=s.EnumerateArray().Where(item=>item.ValueKind==JsonValueKind.String).Select(item=>GalaxyJson.Clip(item.GetString())!).Where(item=>item.Length>0).ToArray();
        var latitude=GalaxyJson.Number(e,"Latitude");var longitude=GalaxyJson.Number(e,"Longitude");
        if(latitude is not(>=-90 and <=90)||longitude is not(>=-360 and <=360)){latitude=null;longitude=null;}
        uint? body=e.TryGetProperty("BodyID",out var b)&&b.ValueKind==JsonValueKind.Number&&b.TryGetUInt32(out var id)&&id<=GalaxyJson.MaximumBodyId?id:null;
        return new(marketId)
        {
            StationName=GalaxyJson.Text(e,"StationName"),StationType=GalaxyJson.Text(e,"StationType"),TypeDisplay=GalaxyJson.Text(e,"TypeDisplay"),
            Surface=GalaxyJson.Flag(e,"Surface"),DistFromStarLS=GalaxyJson.NonNegative(GalaxyJson.Number(e,"DistFromStarLS")),LandingPads=pads,
            StationEconomy=GalaxyJson.Text(e,"StationEconomy"),StationEconomies=economies,FactionName=faction,FactionState=state,
            StationGovernment=GalaxyJson.Text(e,"StationGovernment"),StationAllegiance=GalaxyJson.Text(e,"StationAllegiance"),StationServices=services,
            BodyName=GalaxyJson.Text(e,"BodyName"),BodyId=body,Latitude=latitude,Longitude=longitude,StationState=GalaxyJson.Text(e,"StationState"),
            HasMarket=GalaxyJson.Flag(e,"HasMarket"),IsCarrier=GalaxyJson.Flag(e,"IsCarrier"),IsConstructionDepot=GalaxyJson.Flag(e,"IsConstructionDepot"),Secret=e.TryGetProperty("secret",out _)?GalaxyJson.Secret(e):null,
            Source=GalaxyJson.Text(e,"src") is {} src?src:source,Updated=GalaxyJson.Text(e,"updated") is {} at?at:updated,
            PlacementRank=latitude is not null?GalaxyRank.Community:0,
        };
        static int Pad(JsonElement pads,string name)=>pads.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out var n)&&n is >=0 and <=1000?n:0;
    }

    internal void WriteFields(Utf8JsonWriter w)
    {
        void S(string name,string? value){if(value is not null)w.WriteString(name,value);}
        void D(string name,double? value){if(value is {} v)w.WriteNumber(name,v);}
        void B(string name,bool? value){if(value is {} v)w.WriteBoolean(name,v);}
        S("StationName",StationName);S("StationType",StationType);S("TypeDisplay",TypeDisplay);B("Surface",Surface);D("DistFromStarLS",DistFromStarLS);
        if(LandingPads is {} pads){w.WriteStartObject("LandingPads");w.WriteNumber("Small",pads.Small);w.WriteNumber("Medium",pads.Medium);w.WriteNumber("Large",pads.Large);w.WriteEndObject();}
        S("StationEconomy",StationEconomy);
        if(StationEconomies is not null)
        {
            w.WriteStartArray("StationEconomies");
            foreach(var item in StationEconomies){w.WriteStartObject();w.WriteString("Name",item.Name);w.WriteNumber("Proportion",item.Proportion);w.WriteEndObject();}
            w.WriteEndArray();
        }
        if(FactionName is not null){w.WriteStartObject("StationFaction");w.WriteString("Name",FactionName);S("FactionState",FactionState);w.WriteEndObject();}
        S("StationGovernment",StationGovernment);S("StationAllegiance",StationAllegiance);
        if(StationServices is not null){w.WriteStartArray("StationServices");foreach(var item in StationServices)w.WriteStringValue(item);w.WriteEndArray();}
        S("BodyName",BodyName);if(BodyId is {} body)w.WriteNumber("BodyID",body);D("Latitude",Latitude);D("Longitude",Longitude);S("StationState",StationState);
        B("HasMarket",HasMarket);B("IsCarrier",IsCarrier);B("IsConstructionDepot",IsConstructionDepot);B("secret",Secret);
    }
    internal string Canonical()=>GalaxyJson.Write(w=>{w.WriteStartObject();w.WriteNumber("MarketID",MarketId);WriteFields(w);w.WriteEndObject();});
}

/// <summary>A system as the galaxy store knows it: name ("" unknown), coordinates (ly, null unknown), bodies and stations (merged layers).</summary>
public sealed record GalaxySystem(ulong Address,string Name,(double X,double Y,double Z)? Coords,IReadOnlyList<GalaxyBody> Bodies,IReadOnlyList<GalaxyStation> Stations);

/// <summary>POLICY layer ranks (GALAXY-STORE.md section 3): higher wins field by field; equal ranks apply in file order.</summary>
public static class GalaxyRank
{
    public const int Generated=0,Community=1,Player=2,Official=3;
    /// <summary>Rank of an overlay line by its source: "official:*" lines are official, every other line is a player discovery.</summary>
    public static int Of(string? source)=>source?.StartsWith("official:",StringComparison.Ordinal)==true?Official:Player;
}

/// <summary>Bounded JSON helpers of the galaxy readers.</summary>
internal static class GalaxyJson
{
    internal const uint MaximumBodyId=511;
    internal const int MaximumText=256;
    internal const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    internal static long Chars(string? value)=>value is null?0:24+2L*value.Length;
    internal static string? Clip(string? value)=>value is null?null:value.Length>MaximumText?value[..MaximumText]:value;
    internal static string? Text(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String?Clip(v.GetString()):null;
    internal static double? Number(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetDouble(out var d)&&double.IsFinite(d)?d:null;
    internal static bool? Flag(JsonElement e,string name)=>e.TryGetProperty(name,out var v)?v.ValueKind switch{JsonValueKind.True=>true,JsonValueKind.False=>false,_=>null}:null;
    internal static double? NonNegative(double? value)=>value is >=0?value:null;
    internal static double? Positive(double? value)=>value is >0?value:null;
    internal static string Write(Action<Utf8JsonWriter> body)
    {
        var buffer=new System.Buffers.ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer,new JsonWriterOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))body(writer);
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
    internal static ulong? Address(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetUInt64(out var a)&&a is >0 and <=SystemMask?a:null;
    internal static string Key(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
    /// <summary>The optional "secret" member of placement/custom data (POLICY, maintainer): absent or false = not secret; true = secret; any other value
    /// is treated as secret (the safer reading) and reported once.</summary>
    internal static bool Secret(JsonElement e)
    {
        if(!e.TryGetProperty("secret",out var v)||v.ValueKind==JsonValueKind.False)return false;
        if(v.ValueKind==JsonValueKind.True)return true;
        if(!reportedSecret)
        {
            reportedSecret=true;
            OfflineDiagnostics.Current?.Write("warning","data.authority","placement.secret.malformed","A placement's \"secret\" member is not a boolean; it is treated as secret.");
        }
        return true;
    }
    private static bool reportedSecret;
}
