using System.Text.Json;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>An endpoint station of the route table (facts from the economy pack, build_passenger_routes.py).</summary>
internal sealed record NativePassengerRouteStation(ulong Market,string Name,string Type,double Ls,string Faction);
/// <summary>A route network node: a system with its endpoint stations. Permit: the official permit id the system needs (0: open). Share: this hub's share of route offers (null: the policy's).</summary>
internal sealed record NativePassengerRouteHub(string Key,string System,ulong Address,(double X,double Y,double Z) Coords,string Kind,uint Permit,double? Share,IReadOnlyList<NativePassengerRouteStation> Stations);
/// <summary>A named route. Families: the family keys it serves (empty: every routed family). Variants: template names its offers use (empty: the family's own draw).
/// Wanted: share of its offers with a wanted VIP. Bonus: reward factor (at most <see cref="NativePassengerRouteTable.MaximumBonus"/>). Exact: only a giver in a From hub, never a giver near one.</summary>
internal sealed record NativePassengerRoute(string Name,IReadOnlyList<string> From,IReadOnlyList<string> To,IReadOnlyList<string> Families,int Weight,IReadOnlyList<string> Variants,double Wanted,double Bonus,bool Exact);

/// <summary>
/// The passenger route network (POLICY, owner request 2026-11-08; PASSENGER-ROUTES.md): hubs and named routes from the embedded edo-passenger-routes/1 file
/// (Local/data/passenger-routes.json, built by testing_tools/living-world/backend/build_passenger_routes.py from the economy pack). Each endpoint carries the facts
/// a board needs, so a route destination never opens an economy-pack shard (<see cref="NativeMissionServices.MaximumNeighbourShardLoads"/> is 0 on purpose).
/// </summary>
internal sealed class NativePassengerRouteTable
{
    internal const string Format="edo-passenger-routes/1";
    /// <summary>A wanted route must name these only: the record tail "+1+1" exists on VIP families (bulk stays "+0+0").</summary>
    private static readonly HashSet<string> VipFamilies=["PassengerVIP","PassengerVIPConflict"];
    /// <summary>Largest reward bonus of a route.</summary>
    internal const double MaximumBonus=2.0;
    /// <summary>POLICY distance premium past the fit: 1 + <see cref="TailPerLogDistance"/> × ln(ly / FitLy), at most <see cref="TailCap"/> (×2.0 at 60 ly). Bounded using the three
    /// official VIP offers at 54..64 ly, about ×3.5 of the official ≤ 20 ly median per passenger and 0.17..1.15 of our fit at 20 ly.</summary>
    internal const double TailPerLogDistance=0.9,TailCap=4.0;
    /// <summary>POLICY ceiling of a route offer's option 1: 5,000,000 + 2,000 per ly (official: bulk at most 4.85M within 20 ly; 80093 long range about 2.3M at 1,100 ly, 23M at 20,000 ly). A
    /// reward already above it at the fit distance is left alone.</summary>
    internal const double CapBase=5_000_000,CapPerLy=2_000;
    /// <summary>POLICY: extra mission time per light year of a route; the total is at most the official long-range mission length (80093: 28 days).</summary>
    internal const long ExpiryPerLySeconds=30,MaximumExpirySeconds=28*86_400;
    internal IReadOnlyList<NativePassengerRouteHub> Hubs{get;}
    internal IReadOnlyList<NativePassengerRoute> Routes{get;}
    internal double HubShare{get;}
    internal double NearShare{get;}
    internal double NearLy{get;}
    /// <summary>The bulk and VIP reward fits were made on official offers within this distance (every 80094 and 80099 offer: at most 19.8 ly).</summary>
    internal double FitLy{get;}
    /// <summary>Route destinations stay within this distance (longer trips belong to the official long-range template 80093, not served).</summary>
    internal double MaximumRouteLy{get;}
    private readonly Dictionary<string,NativePassengerRouteHub> byKey;
    private NativePassengerRouteTable(IReadOnlyList<NativePassengerRouteHub> hubs,IReadOnlyList<NativePassengerRoute> routes,double hubShare,double nearShare,double nearLy,double fitLy,double maximumRouteLy)
    {
        Hubs=hubs;Routes=routes;HubShare=hubShare;NearShare=nearShare;NearLy=nearLy;FitLy=fitLy;MaximumRouteLy=maximumRouteLy;
        byKey=hubs.ToDictionary(hub=>hub.Key,StringComparer.Ordinal);
    }
    internal NativePassengerRouteHub? Hub(string key)=>byKey.GetValueOrDefault(key);

    private static readonly Lazy<NativePassengerRouteTable> bundled=new(()=>
    {
        var assembly=typeof(NativePassengerRouteTable).Assembly;
        var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith(".passenger-routes.json",StringComparison.Ordinal))
            ??throw new InvalidDataException("The embedded passenger route table is missing.");
        using Stream stream=assembly.GetManifestResourceStream(name)!;
        using var memory=new MemoryStream();stream.CopyTo(memory);
        return Parse(memory.ToArray());
    });
    internal static NativePassengerRouteTable Bundled=>bundled.Value;

    /// <summary>Parses and validates the table; any invalid content throws.</summary>
    internal static NativePassengerRouteTable Parse(ReadOnlySpan<byte> utf8)
    {
        var reader=new Utf8JsonReader(utf8);
        using var document=JsonDocument.ParseValue(ref reader);
        var root=document.RootElement;
        if(root.GetProperty("format").GetString()!=Format)throw new InvalidDataException("Unknown passenger route table format.");
        var policy=root.GetProperty("policy");
        double Share(string name)=>policy.GetProperty(name).GetDouble() is var value and >=0 and <=1?value:throw new InvalidDataException($"Invalid passenger route {name}.");
        double Positive(string name)=>policy.GetProperty(name).GetDouble() is var value and >0?value:throw new InvalidDataException($"Invalid passenger route {name}.");
        var hubs=new List<NativePassengerRouteHub>();
        foreach(var hub in root.GetProperty("hubs").EnumerateArray())
        {
            var coords=hub.GetProperty("coords").EnumerateArray().Select(value=>value.GetDouble()).ToArray();
            if(coords.Length!=3)throw new InvalidDataException("Invalid passenger route hub coordinates.");
            var stations=hub.GetProperty("stations").EnumerateArray().Select(station=>new NativePassengerRouteStation(station.GetProperty("market").GetUInt64(),Text(station,"name"),Text(station,"type"),
                station.GetProperty("ls").GetDouble(),Text(station,"faction"))).ToArray();
            if(stations.Length==0)throw new InvalidDataException("A passenger route hub has no station.");
            double? share=hub.TryGetProperty("share",out var value)?value.GetDouble():null;
            if(share is <0 or >1)throw new InvalidDataException("Invalid passenger route hub share.");
            hubs.Add(new(Text(hub,"key"),Text(hub,"system"),hub.GetProperty("address").GetUInt64(),(coords[0],coords[1],coords[2]),Text(hub,"kind"),hub.GetProperty("permit").GetUInt32(),share,stations));
        }
        var keys=hubs.Select(hub=>hub.Key).ToHashSet(StringComparer.Ordinal);
        if(keys.Count!=hubs.Count)throw new InvalidDataException("Duplicate passenger route hub.");
        var routes=new List<NativePassengerRoute>();
        foreach(var route in root.GetProperty("routes").EnumerateArray())
        {
            var value=new NativePassengerRoute(Text(route,"name"),Strings(route,"from"),Strings(route,"to"),Strings(route,"families"),route.GetProperty("weight").GetInt32(),Strings(route,"variants"),
                route.GetProperty("wanted").GetDouble(),route.GetProperty("bonus").GetDouble(),route.GetProperty("exact").GetBoolean());
            if(value.Weight<1||value.Wanted is <0 or >1||value.Bonus is <1 or >MaximumBonus||value.From.Count==0||value.To.Count==0||!value.From.Concat(value.To).All(keys.Contains)
                ||value.Wanted>0&&(value.Families.Count==0||!value.Families.All(VipFamilies.Contains)))
                throw new InvalidDataException($"Invalid passenger route {value.Name}.");
            routes.Add(value);
        }
        return new(hubs,routes,Share("hubShare"),Share("nearShare"),Positive("nearLy"),Positive("fitLy"),Positive("maxRouteLy"));
        static string Text(JsonElement element,string name)=>element.GetProperty(name).GetString() is {Length:>0} value?value:throw new InvalidDataException($"Missing passenger route member {name}.");
        static string[] Strings(JsonElement element,string name)=>element.GetProperty(name).EnumerateArray().Select(value=>value.GetString()??"").ToArray();
    }

    /// <summary>The reward factor of a route: the distance premium past <see cref="FitLy"/> and the route's bonus.</summary>
    internal double Factor(double ly,double bonus)=>Math.Min(TailCap,1+TailPerLogDistance*Math.Log(Math.Max(ly,FitLy)/FitLy))*bonus;
    /// <summary>Option 1 of a route offer: <paramref name="reward"/> (the family's price at <see cref="FitLy"/> at most) times the factor, within the ceiling for that distance.</summary>
    internal double Priced(double reward,double factor,double ly)=>Math.Round(Math.Min(reward*factor,Math.Max(reward,CapBase+CapPerLy*ly)));
    /// <summary>Extra mission seconds for <paramref name="ly"/>; with <paramref name="baseSeconds"/>, at most <see cref="MaximumExpirySeconds"/>.</summary>
    internal static long ExtraSeconds(double ly,long baseSeconds)=>Math.Min((long)(Math.Max(0,ly)*ExpiryPerLySeconds),Math.Max(0,MaximumExpirySeconds-baseSeconds));
}

/// <summary>The route network as the host offers it (server.json online.economy.passengerRoutes; PASSENGER-ROUTES.md). Faction: the galaxy faction index entry of a name (no shard read), null when unknown.</summary>
internal sealed record NativePassengerRouteOptions(NativePassengerRouteTable Table,Func<string,StarsystemFaction?> Faction);

/// <summary>What one offer draws from the network: its destination, and the route that gave it.</summary>
internal sealed record NativePassengerRouteChoice(NativeMissionDestination Destination,NativePassengerRoute Route,double Factor);

/// <summary>
/// The route view of one board (NativeMissionServices.Generate): the giver's hub (the system itself or, for a route not marked Exact, the nearest hub within NearLy) and, per route,
/// its endpoints this commander can fly to. <see cref="Build"/> reads no shard and draws nothing; a giver that is no node has no view, so its board is exactly the board without routes.
/// </summary>
internal sealed class NativePassengerRouteBoard
{
    private readonly NativePassengerRouteTable table;
    private readonly double share;
    private readonly List<(NativePassengerRoute Route,NativeMissionDestination[] Destinations)> routes;
    private readonly NativeBoardSystems? systems;
    private NativePassengerRouteBoard(NativePassengerRouteTable table,double share,List<(NativePassengerRoute,NativeMissionDestination[])> routes,NativeBoardSystems? systems)
    {this.table=table;this.share=share;this.routes=routes;this.systems=systems;}
    internal NativePassengerRouteTable Table=>table;
    internal IEnumerable<NativePassengerRoute> Routes=>routes.Select(value=>value.Route);

    private static NativePassengerRouteHub? Node(NativePassengerRouteTable table,ulong address,(double X,double Y,double Z) point)=>
        table.Hubs.FirstOrDefault(hub=>hub.Address==address)
        ??table.Hubs.Select(hub=>(hub,distance:Distance(hub.Coords,point))).Where(value=>value.distance<=table.NearLy)
            .OrderBy(value=>value.distance).ThenBy(value=>value.hub.Address).Select(value=>value.hub).FirstOrDefault();

    /// <summary>Candidate hubs for the background pack preload. No account reads here: permits and faction checks still run at board creation.</summary>
    internal static IReadOnlyList<ulong> HubSystems(NativePassengerRouteTable table,SystemEconomy here,IReadOnlySet<string> families)
    {
        var address=here.Address&FactionIdentity.SystemMask;
        if(here.Coords is not {} point||Node(table,address,point) is not {} node)return [];
        var exact=node.Address==address;
        if((exact?node.Share??table.HubShare:table.NearShare)<=0)return [];
        return table.Routes.Where(route=>route.From.Contains(node.Key)&&(exact||!route.Exact)
                &&(route.Families.Count==0||route.Families.Any(families.Contains)))
            .SelectMany(route=>route.To).Distinct().Where(key=>key!=node.Key).Select(table.Hub).OfType<NativePassengerRouteHub>()
            .Where(hub=>hub.Address!=address&&Distance(hub.Coords,point)<=table.MaximumRouteLy)
            .Select(hub=>hub.Address).Distinct().OrderBy(EconomyPack.ShardKey).ThenBy(value=>value).ToArray();
    }

    internal static NativePassengerRouteBoard? Build(NativePassengerRouteOptions options,AccountState account,INativeMissionWorld world,SystemEconomy here,ulong docked,NativeBoardSystems? systems=null,Func<ulong,bool>? locked=null)
    {
        var table=options.Table;
        if(here.Coords is not {} point)return null;
        var address=here.Address&FactionIdentity.SystemMask;
        if(Node(table,address,point) is not {} node)return null;
        var exact=node.Address==address;
        var share=exact?node.Share??table.HubShare:table.NearShare;
        var routes=new List<(NativePassengerRoute,NativeMissionDestination[])>();
        foreach(var route in table.Routes.Where(value=>value.From.Contains(node.Key)&&(exact||!value.Exact)))
        {
            var destinations=route.To.Where(key=>key!=node.Key).Select(table.Hub).OfType<NativePassengerRouteHub>().Where(hub=>Enterable(account,hub,locked)).SelectMany(hub=>Endpoints(options,world,hub,point,docked,address,systems)).ToArray();
            if(destinations.Length>0)routes.Add((route,destinations));
        }
        return routes.Count==0?null:new(table,share,routes,systems);
    }
    /// <summary>EVIDENCE: Sol, Achenar, Alioth and Shinrarta Dezhra are permit systems (official catalogue, 2026-11-04). The commander needs the permit (the imported profile's owned list), or
    /// the offer could not be completed. The served catalogue (<paramref name="locked"/>) may lock a hub the table lists as open.</summary>
    private static bool Enterable(AccountState account,NativePassengerRouteHub hub,Func<ulong,bool>? locked)=>(hub.Permit==0||NativePermitShop.Owns(account,hub.Permit))&&locked?.Invoke(hub.Address)!=true;
    private static IEnumerable<NativeMissionDestination> Endpoints(NativePassengerRouteOptions options,INativeMissionWorld world,NativePassengerRouteHub hub,(double X,double Y,double Z) point,ulong docked,ulong giverSystem,NativeBoardSystems? systems)
    {
        var ly=Distance(hub.Coords,point);
        if(hub.Address==giverSystem||ly>options.Table.MaximumRouteLy)yield break;
        foreach(var station in hub.Stations)
        {
            if(station.Market==docked||!world.MissionStation(station.Market)||options.Faction(station.Faction) is not {} faction||FactionIdentity.IsSuperpower(faction.Id)||faction.Name.Length is 0 or >128)continue;
            // The largest pad from the curated station type (NativeMissionPads.RankOfType): no pack read; an unknown type is left out (the route families land there).
            if(NativeMissionPads.RankOfType(station.Type) is var pad&&pad<NativeMissionPads.Medium)continue;
            // A surface hub the client cannot render (no placement, or withheld: its own body is missing from the client's tree) is never offered.
            // A surface hub station is checked as the pack's own market (its type and services decide the surface kind; the table's shape only when
            // the pack does not list it). An orbital one needs no check, and no pack read: a hub may lie in a shard the board does not load.
            if(BodySiteFields.IsSurfaceKind(StarsystemDocumentBuilder.StationType(station.Type).PoiType))
            {
                if(systems?.AdmitHub(hub.Address,surface:true)==false)continue;
                var owner=systems is null?world.System(hub.Address):systems.Read(hub.Address);
                if(!NativeMissionServices.MissionUsable(world,hub.Address,owner?.Market(station.Market)
                    ??new EconomyMarket(station.Market,station.Name,station.Type,station.Ls,["Dock"],new Dictionary<string,double>(),station.Faction,"",[],[])))continue;
            }
            yield return new(station.Market,station.Name,station.Ls,hub.Address,hub.System,ly,faction,MarketType:station.Type,Pad:pad);
        }
    }
    private static double Distance((double X,double Y,double Z) p,(double X,double Y,double Z) q)=>Math.Sqrt((p.X-q.X)*(p.X-q.X)+(p.Y-q.Y)*(p.Y-q.Y)+(p.Z-q.Z)*(p.Z-q.Z));

    /// <summary>The route choice of one offer slot of <paramref name="family"/>, or null for an ordinary destination. <paramref name="draw"/> is the family's board draw.</summary>
    internal NativePassengerRouteChoice? Pick(string family,Func<uint,uint> draw)
    {
        var eligible=routes.Where(value=>value.Route.Families.Count==0||value.Route.Families.Contains(family)).ToArray();
        if(eligible.Length==0||draw(1000)>=share*1000)return null;
        var pick=draw((uint)eligible.Sum(value=>value.Route.Weight));
        foreach(var (route,destinations) in eligible)
        {
            if(pick>=route.Weight){pick-=(uint)route.Weight;continue;}
            var destination=destinations[draw((uint)destinations.Length)];
            // The policy, war fallbacks and hand-in validation may all read this distant system. If the budget is spent, keep an ordinary
            // destination in this slot instead of starting another shard parse under the mission lock.
            if(systems?.AdmitHub(destination.System)==false)return null;
            return new(destination,route,table.Factor(destination.DistanceLy,route.Bonus));
        }
        return null;
    }
    /// <summary>Whether this choice carries a wanted VIP (its own draw).</summary>
    internal static bool Wanted(NativePassengerRouteChoice choice,Func<uint,uint> draw)=>choice.Route.Wanted>0&&draw(1000)<choice.Route.Wanted*1000;
}
