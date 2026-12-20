using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

// The vocabulary of the mission context index (docs/MISSION-LOGIC-SPEC.md section 6): the small codes the rows store and the typed queries the
// family generators ask. Everything here is a value; nothing reads the world.

/// <summary>Station class (spec 6.3), from the pack market type.</summary>
internal enum MissionStationClass:byte{Unknown,Coriolis,Orbis,Ocellus,Outpost,AsteroidBase,Megaship,PlanetaryPort,PlanetaryOutpost,Settlement,Installation,OtherStarport}

/// <summary>Market services the planner reads (spec 6.3). Every indexed market has a commodity market, so that is not a flag.</summary>
[Flags]
internal enum MissionStationServices:byte
{
    None=0,Missions=1,Concourse=2,Bar=4,BlackMarket=8,Shipyard=16,Outfitting=32,InterstellarFactors=64,SearchAndRescue=128,
}

/// <summary>System security (spec 6.3).</summary>
internal enum MissionSecurity:byte{Unknown,Anarchy,Low,Medium,High}

/// <summary>Population bucket (spec 7): outpost world &lt; 10^5, minor &lt; 10^7, major &lt; 10^9, capital-scale ≥ 10^9.</summary>
internal enum MissionPopulation:byte{None,Outpost,Minor,Major,Capital}

/// <summary>The board role of a station (spec 7). PROVISIONAL thresholds until slice 3 sets them from the census distribution.</summary>
internal enum MissionStationRole:byte{Unknown,Producer,Consumer,Mixed,Service,Military,Colony}

/// <summary>Static per-system flags (pack and static data), plus the live ones the index overlays at read time.</summary>
[Flags]
internal enum MissionSystemFlags:ushort
{
    None=0,
    /// <summary>The body-site sidecar lists at least one ring (resource sites are placed on rings, <see cref="SystemPoi"/>).</summary>
    Rings=1,Megaship=2,TouristBeacon=4,Hub=8,
    /// <summary>An Anarchy faction is present (the pirate target rule).</summary>
    AnarchyFaction=16,
    /// <summary>Live: a faction is at war / in a civil war / in an election here (from the live faction states).</summary>
    War=32,CivilWar=64,Election=128,
    /// <summary>Live: the owner's Thargoid-war list names this system; the commander's own colony; a director event is active here.</summary>
    ThargoidWar=256,OwnColony=512,DirectorEvent=1024,
    /// <summary>The system holds stations but is not in the daily digest (not reachable through the neighbour grid).</summary>
    OutsideDigest=2048,
}

/// <summary>Distance bands (spec 6.4): 0 = the origin system, 1 = (0, 30] ly, 2 = (30, 50] ly.</summary>
[Flags]
internal enum MissionBands:byte{None=0,Here=1,Near=2,Far=4,HereAndNear=Here|Near,Away=Near|Far,All=Here|Near|Far}

/// <summary>Code tables (lower-case ASCII letters of the pack strings, <see cref="StarsystemDocumentBuilder.Code"/>).</summary>
internal static class MissionContextCodes
{
    internal const double NearLy=30,FarLy=50;
    /// <summary>Faction states with a bit each (normalized as <see cref="MarketModel.NormalizeState"/>). Unknown states are ignored.</summary>
    internal static readonly string[] States=["boom","bust","civilunrest","civilwar","election","expansion","famine","investment","lockdown","outbreak","retreat","war",
        "civilliberty","pirateattack","drought","blight","infrastructurefailure","naturaldisaster","publicholiday","terroristattack","coldwar","tradewar"];
    /// <summary>The pack spelling of each <see cref="States"/> entry (what a rebuilt <see cref="EconomyFaction"/> carries for the live view).</summary>
    internal static readonly string[] StateNames=["Boom","Bust","Civil Unrest","Civil War","Election","Expansion","Famine","Investment","Lockdown","Outbreak","Retreat","War",
        "Civil Liberty","Pirate Attack","Drought","Blight","Infrastructure Failure","Natural Disaster","Public Holiday","Terrorist Attack","Cold War","Trade War"];
    internal static readonly string[] Governments=["","anarchy","democracy","corporate","communism","feudal","dictatorship","theocracy","cooperative","patronage","confederacy",
        "prisoncolony","prison","engineer","carrier","none"];
    internal static readonly string[] Allegiances=["","federation","empire","alliance","independent","pilotsfederation","thargoid","guardian","none"];
    internal static readonly string[] Economies=["","agriculture","extraction","hightech","industrial","military","refinery","service","terraforming","tourism","colony",
        "prison","rescue","damaged","repair","carrier","engineer","privateenterprise","none"];
    private static readonly Dictionary<string,int> stateBits=States.Select((name,bit)=>(name,bit)).ToDictionary(item=>item.name,item=>item.bit,StringComparer.Ordinal);

    internal static uint StateBit(string state)=>stateBits.TryGetValue(MarketModel.NormalizeState(state),out var bit)?1u<<bit:0;
    internal static uint StateMask(IEnumerable<string> states){uint mask=0;foreach(var state in states)mask|=StateBit(state);return mask;}
    internal static uint StateMask(params string[] states)=>StateMask((IEnumerable<string>)states);
    internal static IEnumerable<string> StateList(uint mask){for(var bit=0;bit<States.Length;bit++)if((mask&(1u<<bit))!=0)yield return StateNames[bit];}
    internal const byte AnarchyGovernment=1;
    /// <summary>Government code; the pack's "Private Ownership" / "Fleet Carrier" are the carrier code and "Workshop (Engineer)" the engineer code, as
    /// <see cref="StarsystemDocumentBuilder.Government"/> maps them.</summary>
    internal static byte Government(string value)=>StarsystemDocumentBuilder.Code(value) switch
    {
        "privateownership" or "fleetcarrier"=>(byte)Array.IndexOf(Governments,"carrier"),
        "workshopengineer"=>(byte)Array.IndexOf(Governments,"engineer"),
        "government"=>0,
        var code=>code.StartsWith("government",StringComparison.Ordinal)?Lookup(Governments,code[10..]):Lookup(Governments,code),
    };
    internal static byte Allegiance(string value)=>Lookup(Allegiances,value);
    internal static byte Economy(string value)
    {
        var code=StarsystemDocumentBuilder.Code(value);
        if(code.StartsWith("economy",StringComparison.Ordinal))code=code[7..];
        code=code switch{"agri"=>"agriculture","hightechnology"=>"hightech","tourist"=>"tourism",_=>code};
        var index=Array.IndexOf(Economies,code);
        return (byte)(index<0?0:index);
    }
    internal static MissionSecurity Security(string value)=>StarsystemDocumentBuilder.Code(value) switch
    {
        "anarchy" or "lawless"=>MissionSecurity.Anarchy,"low"=>MissionSecurity.Low,"medium"=>MissionSecurity.Medium,"high"=>MissionSecurity.High,_=>MissionSecurity.Unknown,
    };
    internal static MissionPopulation Population(long? population)=>population switch
    {
        null or <=0=>MissionPopulation.None,<100_000=>MissionPopulation.Outpost,<10_000_000=>MissionPopulation.Minor,<1_000_000_000=>MissionPopulation.Major,_=>MissionPopulation.Capital,
    };
    internal static MissionStationClass Class(string type)
    {
        var t=type.ToLowerInvariant();
        if(t.Length==0)return MissionStationClass.Settlement;   // Spansh null type: an Odyssey settlement (StarsystemDocumentBuilder.StationType)
        if(t.Contains("settlement"))return MissionStationClass.Settlement;
        if(t.Contains("installation"))return MissionStationClass.Installation;
        if(t.Contains("mega ship")||t.Contains("megaship"))return MissionStationClass.Megaship;
        if(t.Contains("planetary port")||t.Contains("planet station"))return MissionStationClass.PlanetaryPort;
        if(t.Contains("planetary"))return MissionStationClass.PlanetaryOutpost;
        if(t.Contains("coriolis"))return MissionStationClass.Coriolis;
        if(t.Contains("orbis"))return MissionStationClass.Orbis;
        if(t.Contains("ocellus"))return MissionStationClass.Ocellus;
        if(t.Contains("asteroid"))return MissionStationClass.AsteroidBase;
        if(t.Contains("outpost"))return MissionStationClass.Outpost;
        if(t.Contains("starport")||t.Contains("dodec")||t.Contains("bernal"))return MissionStationClass.OtherStarport;
        return MissionStationClass.Unknown;
    }
    /// <summary>Settlement-like classes (the ground view); every other class is the space view.</summary>
    internal static bool Ground(MissionStationClass value)=>value is MissionStationClass.Settlement or MissionStationClass.Installation;
    internal static bool Surface(MissionStationClass value)=>value is MissionStationClass.PlanetaryPort or MissionStationClass.PlanetaryOutpost or MissionStationClass.Settlement or MissionStationClass.Installation;
    internal static MissionStationServices Services(EconomyMarket market)
    {
        var services=MissionStationServices.None;
        if(market.HasService("Missions")||market.HasService("Missions Generated"))services|=MissionStationServices.Missions;
        if(market.HasService("Social Space"))services|=MissionStationServices.Concourse;
        if(market.HasService("Bartender"))services|=MissionStationServices.Bar;
        if(market.HasBlackMarket)services|=MissionStationServices.BlackMarket;
        if(market.HasService("Shipyard"))services|=MissionStationServices.Shipyard;
        if(market.HasService("Outfitting"))services|=MissionStationServices.Outfitting;
        if(market.HasService("Interstellar Factors Contact"))services|=MissionStationServices.InterstellarFactors;
        if(market.HasService("Search and Rescue"))services|=MissionStationServices.SearchAndRescue;
        return services;
    }
    private static byte Lookup(string[] table,string value)
    {
        var index=Array.IndexOf(table,StarsystemDocumentBuilder.Code(value));
        return (byte)(index<0?0:index);
    }
    internal static string Name(string[] table,byte code)=>code<table.Length?table[code]:"";

    /// <summary>
    /// The stack set (owner rule R8, spec 8.4 K1): goods players stack wing mining and supply missions for. The mining-wing list
    /// (<see cref="NativeMiningFamily.WingCommodities"/>) plus the precious metals and the mined gems; at most 32 (one bit each).
    /// </summary>
    internal static readonly string[] StackGoods=Bounded([..NativeMiningFamily.WingCommodities,"Platinum","Palladium","Gold","Silver","Painite","LowTemperatureDiamond","Tritium",
        "Monazite","Musgravite","Grandidierite","Alexandrite","Benitoite","Serendibite","Rhodplumsite","Opal"]);
    /// <summary>A stack entry stores its good as one byte.</summary>
    private static string[] Bounded(string[] goods)=>goods.Length<=byte.MaxValue?goods:throw new InvalidOperationException("The stack set exceeds 255 goods.");
    /// <summary>Everything the stored codes mean (the index file key includes it, so a changed table never reinterprets an old file).</summary>
    internal static string Schema=>string.Join("|",States)+"#"+string.Join("|",Governments)+"#"+string.Join("|",Allegiances)+"#"+string.Join("|",Economies)+"#"
        +string.Join("|",StackGoods)+"#"+string.Join("|",Enum.GetNames<MissionStationClass>())+"#"+string.Join("|",Enum.GetNames<MissionStationServices>())+"#ls2";
    /// <summary>Distance from the arrival star in two bytes: exact whole ls below 16,384, then 16 ls steps up to 802,800 ls (a far-star test needs no more).</summary>
    internal static ushort EncodeLs(double ls)
    {
        if(!(ls>0))return 0;
        if(ls<16_384)return (ushort)Math.Round(ls);
        return (ushort)Math.Min(ushort.MaxValue,16_384+Math.Round((ls-16_384)/16));
    }
    internal static double DecodeLs(ushort value)=>value<16_384?value:16_384+(value-16_384)*16.0;
    /// <summary>POLICY (spec 8.4 K1): a stack source sells at most at this share of the pack median buy price of the good (cheap among the pack's own
    /// sellers; the bundled galactic mean is off for some goods, e.g. Water). Every ratio the index stores is against that median.</summary>
    internal const double CheapRatio=0.9;
    /// <summary>POLICY (spec 8.4 K1): a stack source holds at least 64 t (supply class 7); a few tonnes at an odd price is no source for a wing load
    /// (MEASURED: without it, single low-stock rows at 10% of the median made Gold and Palladium "cheap" everywhere around Deciat).</summary>
    internal const byte StackMinimumSupplyClass=7;
    /// <summary>A supply class 0..15 (0: no stock): log2 of the stock in tonnes, so 1 t is class 1 and 32,768 t or more class 15.</summary>
    internal static byte SupplyClass(long supply)=>supply<=0?(byte)0:(byte)Math.Min(15,1+(int)Math.Floor(Math.Log2(supply)));
    /// <summary>Buy price as a percentage of a reference price (the index passes the pack median), 0..255 (0: no price or no reference).</summary>
    internal static byte PriceRatio(long price,long mean)=>price<=0||mean<=0?(byte)0:(byte)Math.Clamp(Math.Round(100.0*price/mean),1,255);
}

/// <summary>One answer of an inverted query (spec 6.6): a row of the index (a station row for stations and settlements, a system row for systems).</summary>
internal readonly record struct MissionCandidate(int Row,double DistanceLy,double DistanceLs,int Band,float Score);

/// <summary>The systems around an origin in bands (spec 6.4), nearest first; band 0 is the origin itself (distance 0).</summary>
internal sealed class MissionNeighbourhood(ulong origin,int[] rows,float[] distances,byte[] bands,int outsideIndex,bool complete)
{
    /// <summary>False while the neighbour grid is not built: only the origin is listed, and nothing derived from it is cached.</summary>
    internal bool Complete{get;}=complete;
    internal ulong Origin{get;}=origin;
    /// <summary>System rows of the index, nearest first (ties by address); the origin first when the index holds it.</summary>
    internal ReadOnlySpan<int> Rows=>rows;
    internal ReadOnlySpan<float> Distances=>distances;
    internal ReadOnlySpan<byte> Bands=>bands;
    internal int Count=>rows.Length;
    /// <summary>Neighbour systems the grid found that the index does not hold (diagnostics; never answered).</summary>
    internal int Unindexed{get;}=outsideIndex;
    internal int InBand(int band){var n=0;foreach(var b in bands)if(b==band)n++;return n;}
    internal long Bytes=>rows.LongLength*9+64;
}

/// <summary>
/// An inverted station query (spec 6.6, space view): which stations around the origin can take a mission of this type. Collection members compare
/// by reference in the result cache, so a caller reuses one instance per board for cache hits.
/// </summary>
internal sealed record MissionStationQuery
{
    internal MissionBands Bands{get;init;}=MissionBands.HereAndNear;
    /// <summary>Upper bound on the distance inside the bands (ly).</summary>
    internal double MaximumLy{get;init;}=MissionContextCodes.FarLy;
    /// <summary>0 any, 1 small, 2 medium, 3 large (the mission-pads rule: a landing hand-in needs the commander's pad).</summary>
    internal int MinimumPad{get;init;}
    /// <summary>Allowed classes; null: every space class (never settlements or installations: <see cref="MissionContextIndex.Settlements"/> is the ground view).</summary>
    internal IReadOnlyCollection<MissionStationClass>? Classes{get;init;}
    internal bool SurfaceAllowed{get;init;}=true;
    internal MissionStationServices Services{get;init;}
    /// <summary>The station only buys this commodity (it is on its shortage list).</summary>
    internal uint? Shortage{get;init;}
    /// <summary>The station sells this commodity with stock; with <see cref="MaximumPriceRatio"/> only at or below that share of the pack median (the
    /// stack source query, owner rule R8). Stack goods are answered from the stack set (any stock), other goods from the surplus list.</summary>
    internal uint? Surplus{get;init;}
    internal double MaximumPriceRatio{get;init;}
    /// <summary>The surplus row's stock at least this supply class (<see cref="MissionContextCodes.SupplyClass"/>; 1: any stock, 7: ≥ 64 t).</summary>
    internal byte MinimumSupplyClass{get;init;}=1;
    /// <summary>Far-from-star stations: at least this distance from the arrival star (ls).</summary>
    internal double MinimumLs{get;init;}
    /// <summary>The controller is one of these factions (names); null: any.</summary>
    internal IReadOnlyCollection<string>? ControllerIn{get;init;}
    /// <summary>The controller is none of these factions (e.g. the giver itself); null: any.</summary>
    internal IReadOnlyCollection<string>? ControllerNotIn{get;init;}
    /// <summary>The controller has at least one of these states (live; <see cref="MissionContextCodes.StateMask(string[])"/>); 0: any.</summary>
    internal uint ControllerStates{get;init;}
    internal bool ExcludeOwnColony{get;init;}
    /// <summary>The docked market (never its own destination).</summary>
    internal ulong ExcludeMarket{get;init;}
    /// <summary>Only stations with a mission board (not an engineer workshop, <see cref="MissionContextLive.MissionStation"/>).</summary>
    internal bool MissionStationsOnly{get;init;}=true;
    internal int Limit{get;init;}=64;
}

/// <summary>An inverted system query (spec 6.6): target systems for kill, recovery and war jobs.</summary>
internal sealed record MissionSystemQuery
{
    internal MissionBands Bands{get;init;}=MissionBands.HereAndNear;
    internal double MaximumLy{get;init;}=MissionContextCodes.FarLy;
    /// <summary>Allowed security levels; null: any.</summary>
    internal IReadOnlyCollection<MissionSecurity>? Security{get;init;}
    /// <summary>Some faction of the system has one of these states (live); a controller with it scores higher. 0: any.</summary>
    internal uint States{get;init;}
    internal bool RequireRings{get;init;}
    internal bool RequireMegaship{get;init;}
    internal bool RequireTouristBeacon{get;init;}
    internal bool RequireAnarchyFaction{get;init;}
    /// <summary>One of these factions is present with at least <see cref="MinimumInfluence"/> (the "rival-faction systems near X" query; slice 5
    /// passes the giver's rivals from the triad). Null: any.</summary>
    internal IReadOnlyCollection<string>? FactionPresent{get;init;}
    internal double MinimumInfluence{get;init;}
    /// <summary>A faction of this set is at war or in a civil war here and another faction here is too (the "giver's bloc fights" query). Null: no test.</summary>
    internal IReadOnlyCollection<string>? WarParty{get;init;}
    internal bool ExcludeOwnColony{get;init;}
    internal int Limit{get;init;}=64;
}

/// <summary>An inverted settlement query (spec 6.6, ground view): placed Odyssey settlements.</summary>
internal sealed record MissionSettlementQuery
{
    internal MissionBands Bands{get;init;}=MissionBands.HereAndNear;
    internal double MaximumLy{get;init;}=MissionContextCodes.NearLy;
    /// <summary>Allowed settlement economies (<see cref="MissionContextCodes.Economy"/> codes); null: any.</summary>
    internal IReadOnlyCollection<byte>? Economies{get;init;}
    internal IReadOnlyCollection<string>? OwnerIn{get;init;}
    internal IReadOnlyCollection<string>? OwnerNotIn{get;init;}
    /// <summary>Allowed owner governments (<see cref="MissionContextCodes.Government"/> codes, e.g. Anarchy for the legal kill jobs); null: any.</summary>
    internal IReadOnlyCollection<byte>? OwnerGovernments{get;init;}
    /// <summary>Excluded owner governments (the illegal kill jobs: never Anarchy-owned).</summary>
    internal IReadOnlyCollection<byte>? OwnerGovernmentsNot{get;init;}
    internal bool PlacedOnly{get;init;}=true;
    /// <summary>Settlements an active mission or another offer already holds (the caller's ledger); null: none.</summary>
    internal IReadOnlySet<ulong>? Taken{get;init;}
    internal bool ExcludeOwnColony{get;init;}
    internal int Limit{get;init;}=64;
}

internal enum MissionLaneKind:byte{Hubs,Trade,Sights}

/// <summary>A lane (spec 6.3): a passenger hub reachable from the origin, or a trade pair (a surplus station here, a shortage station near).</summary>
internal readonly record struct MissionLane(MissionLaneKind Kind,ulong FromSystem,ulong FromMarket,ulong ToSystem,ulong ToMarket,uint Commodity,double DistanceLy,string Label);

/// <summary>A stack-worthy good of a station (owner rule R8): its cheapest source within bands 0-1.</summary>
/// <para><paramref name="Generated"/>: the source's rows come from the market generator, not the pack.</para>
internal readonly record struct MissionStackGood(uint Commodity,string Symbol,int SourceRow,int Band,double DistanceLy,double PriceRatio,byte SupplyClass,bool Generated=false);
