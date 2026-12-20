using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>A route stop: a real system of our data. Uncertainty: light years of possible coordinate error (0 for economy-pack coordinates;
/// half the boxel diagonal for coordinates decoded from the system address, <see cref="NpcCarrierRouteBuilder.BoxelCentre"/>). Rest: a long-haul
/// stop beyond the Bubble edge rests this many seconds (600-3600) before its 15-minute departure countdown instead of the route's slot
/// (<see cref="NpcCarrierSchedule.RestSlot"/>); null = an ordinary stop.</summary>
internal sealed record NpcStop(ulong System,string Name,double X,double Y,double Z,double Uncertainty,bool Populated,long? Rest=null)
{
    internal double DistanceTo(NpcStop other)=>Math.Sqrt((X-other.X)*(X-other.X)+(Y-other.Y)*(Y-other.Y)+(Z-other.Z)*(Z-other.Z));
    /// <summary>The largest possible true distance (centre distance plus both uncertainties): the bound the 500 ly rule is checked on.</summary>
    internal double WorstDistanceTo(NpcStop other)=>DistanceTo(other)+Uncertainty+other.Uncertainty;
}
/// <summary>One NPC carrier of a route: identity (reserved bands, <see cref="NpcCarrierRoutes"/>) and its phase in slots.</summary>
internal sealed record NpcCarrierIdentity(ulong Id,ulong MarketId,string Callsign,string Name,string Owner,double Phase);
/// <summary>A route: Kind loop or chain (out and back); Region bubble / colonia / sagittarius (free text, reported only).</summary>
internal sealed record NpcRoute(string Id,string Kind,string Region,long SlotSeconds,NpcStop[] Stops,NpcCarrierIdentity[] Carriers)
{
    internal const string Loop="loop",Chain="chain";
}
/// <summary>
/// Schedule bounds (POLICY, maintainer 2026-11-02): at ordinary stops a minimum dwell of 6 h and a minimum gap of 2 h between two arrivals at one stop;
/// jitter at most 4 h; a Bubble carrier (a route without rest stops) makes at most <see cref="JumpsPerDay"/> jumps in any 24 h (its daily budget;
/// 0 = no budget). Rest stops (long haul beyond the Bubble edge) rest 10-60 min and have no arrival gap.
/// </summary>
internal sealed record NpcScheduleSettings(long MinDwellSeconds=6*3600,long MinGapSeconds=2*3600,long MaxJitterSeconds=4*3600,int JumpsPerDay=3);
internal sealed record NpcRouteSet(ulong Seed,long EpochUnix,long GeneratedUnix,NpcScheduleSettings Settings,NpcRoute[] Routes,string Source="");

/// <summary>
/// The route file <c>edo-npc-carrier-routes/1</c> (NPC-CARRIERS.md "Route file"): private workspace data (system names and coordinates of our
/// packs), read and written here. Identity bands (LOCAL POLICY, below every band in use): carrier id 7,000,000-7,999,999 (real captured ids about
/// 1.6-1.7 M; owned 8,000,000+, synthetic 9,000,000+), market id 3,770,000,000 + 256 x n below 3,780,000,000 (real 3.70-3.72e9; owned 3.78e9+,
/// synthetic 3.79e9+, colonisation era 3.9e9+), owner commander id 0xE00000 + n and user id 0x1E00000 + n (real below 0xC00000 / 14 M; synthetic
/// 0xF00000+ / 0x1F00000+).
/// </summary>
internal static class NpcCarrierRoutes
{
    internal const string Format="edo-npc-carrier-routes/1";
    internal const ulong IdBase=7_000_000,IdLimit=8_000_000,MarketBase=3_770_000_000,MarketStride=256,MarketLimit=3_780_000_000;
    internal const ulong OwnerCommanderBase=0xE00000,OwnerUserBase=0x1E00000;
    internal const int MaximumRoutes=64,MaximumStops=160,MaximumCarriersPerRoute=24;
    internal const long MaximumFileBytes=8L<<20;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;

    internal static ulong CarrierId(int n)=>IdBase+(ulong)n;
    internal static ulong MarketId(int n)=>MarketBase+MarketStride*(ulong)n;

    internal static string Write(NpcRouteSet set)=>NativeSyntheticPlayers.Render(writer=>
    {
        writer.WriteStartObject();
        writer.WriteString("format",Format);writer.WriteNumber("seed",set.Seed);writer.WriteNumber("epochUnix",set.EpochUnix);
        writer.WriteNumber("generatedUnix",set.GeneratedUnix);writer.WriteString("source",set.Source);
        writer.WriteStartObject("schedule");
        writer.WriteNumber("minDwellSeconds",set.Settings.MinDwellSeconds);writer.WriteNumber("minGapSeconds",set.Settings.MinGapSeconds);
        writer.WriteNumber("maxJitterSeconds",set.Settings.MaxJitterSeconds);writer.WriteNumber("jumpsPerDay",set.Settings.JumpsPerDay);
        writer.WriteEndObject();
        writer.WriteStartArray("routes");
        foreach(var route in set.Routes)
        {
            writer.WriteStartObject();
            writer.WriteString("id",route.Id);writer.WriteString("kind",route.Kind);writer.WriteString("region",route.Region);writer.WriteNumber("slotSeconds",route.SlotSeconds);
            writer.WriteStartArray("stops");
            foreach(var stop in route.Stops)
            {
                writer.WriteStartObject();
                writer.WriteNumber("system",stop.System);writer.WriteString("name",stop.Name);
                writer.WriteStartArray("coords");writer.WriteNumberValue(stop.X);writer.WriteNumberValue(stop.Y);writer.WriteNumberValue(stop.Z);writer.WriteEndArray();
                writer.WriteNumber("uncertainty",stop.Uncertainty);writer.WriteBoolean("populated",stop.Populated);
                if(stop.Rest is {} rest)writer.WriteNumber("restSeconds",rest);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("carriers");
            foreach(var carrier in route.Carriers)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id",carrier.Id);writer.WriteNumber("marketId",carrier.MarketId);writer.WriteString("callsign",carrier.Callsign);
                writer.WriteString("name",carrier.Name);writer.WriteString("owner",carrier.Owner);writer.WriteNumber("phase",carrier.Phase);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    });

    /// <summary>Reads and validates a route file; throws InvalidDataException naming the first problem.</summary>
    internal static NpcRouteSet Read(byte[] json)
    {
        try
        {
            using var document=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=16});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||Text(root,"format")!=Format)throw new InvalidDataException("The route file is not "+Format+".");
            var schedule=root.GetProperty("schedule");
            var settings=new NpcScheduleSettings(schedule.GetProperty("minDwellSeconds").GetInt64(),schedule.GetProperty("minGapSeconds").GetInt64(),
                schedule.GetProperty("maxJitterSeconds").GetInt64(),schedule.TryGetProperty("jumpsPerDay",out var budget)?budget.GetInt32():0);
            if(settings.MinDwellSeconds is <3600 or >7*86400||settings.MinGapSeconds is <0 or >7*86400||settings.MaxJitterSeconds is <0 or >7*86400||settings.JumpsPerDay is <0 or >24)
                throw new InvalidDataException("The route file schedule bounds are out of range.");
            var routes=new List<NpcRoute>();
            foreach(var r in root.GetProperty("routes").EnumerateArray())
            {
                var stops=r.GetProperty("stops").EnumerateArray().Select(s=>
                {
                    var c=s.GetProperty("coords");
                    return new NpcStop(s.GetProperty("system").GetUInt64(),Text(s,"name")??"",c[0].GetDouble(),c[1].GetDouble(),c[2].GetDouble(),
                        s.GetProperty("uncertainty").GetDouble(),s.TryGetProperty("populated",out var p)&&p.ValueKind==JsonValueKind.True,
                        s.TryGetProperty("restSeconds",out var r)?r.GetInt64():null);
                }).ToArray();
                var carriers=r.GetProperty("carriers").EnumerateArray().Select(c=>new NpcCarrierIdentity(c.GetProperty("id").GetUInt64(),
                    c.GetProperty("marketId").GetUInt64(),Text(c,"callsign")??"",Text(c,"name")??"",Text(c,"owner")??"",c.GetProperty("phase").GetDouble())).ToArray();
                routes.Add(new(Text(r,"id")??"",Text(r,"kind")??"",Text(r,"region")??"",r.GetProperty("slotSeconds").GetInt64(),stops,carriers));
            }
            var set=new NpcRouteSet(root.GetProperty("seed").GetUInt64(),root.GetProperty("epochUnix").GetInt64(),
                root.TryGetProperty("generatedUnix",out var g)&&g.TryGetInt64(out var gu)?gu:0,settings,routes.ToArray(),Text(root,"source")??"");
            Validate(set);
            return set;
        }
        catch(Exception error)when(error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("The route file is malformed: "+error.Message,error);
        }
    }

    /// <summary>
    /// The invariants every served route set keeps (also run on a generated set): bounded counts, real addresses, distinct stops in a row,
    /// every hop &lt;= 500 ly at its worst-case distance, identities inside the reserved bands and unique, valid callsigns and names, a plannable
    /// schedule (<see cref="NpcCarrierSchedule.Plan"/>).
    /// </summary>
    internal static void Validate(NpcRouteSet set)
    {
        if(set.Routes.Length is 0 or >MaximumRoutes)throw new InvalidDataException("The route file has no routes or too many.");
        if(set.EpochUnix%60!=0||set.EpochUnix<0)throw new InvalidDataException("The route file epoch is not a whole minute.");
        var ids=new HashSet<ulong>();var markets=new HashSet<ulong>();var callsigns=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var routeIds=new HashSet<string>(StringComparer.Ordinal);
        foreach(var route in set.Routes)
        {
            if(route.Id.Length is 0 or >32||!routeIds.Add(route.Id))throw new InvalidDataException("A route id is empty, too long or repeated.");
            if(route.Kind is not(NpcRoute.Loop or NpcRoute.Chain))throw new InvalidDataException("Route "+route.Id+" has an unknown kind.");
            if(route.Stops.Length<2||route.Stops.Length>MaximumStops)throw new InvalidDataException("Route "+route.Id+" has "+route.Stops.Length.ToString(CultureInfo.InvariantCulture)+" stops (2-"+MaximumStops.ToString(CultureInfo.InvariantCulture)+").");
            if(route.Carriers.Length is 0 or >MaximumCarriersPerRoute)throw new InvalidDataException("Route "+route.Id+" has no carriers or too many.");
            foreach(var stop in route.Stops)
                if(stop.System is 0 or >SystemMask||!double.IsFinite(stop.X)||!double.IsFinite(stop.Y)||!double.IsFinite(stop.Z)
                    ||!double.IsFinite(stop.Uncertainty)||stop.Uncertainty is <0 or >250||stop.Name.Length>64||stop.Rest is <600 or >3600)
                    throw new InvalidDataException("Route "+route.Id+" has an invalid stop.");
            var legs=NpcCarrierSchedule.Visits(route);
            for(var k=0;k<legs.Length;k++)
            {
                var (a,b)=(route.Stops[legs[k]],route.Stops[legs[(k+1)%legs.Length]]);
                if(a.System==b.System)throw new InvalidDataException("Route "+route.Id+" jumps from a stop to the same system.");
                if(a.WorstDistanceTo(b)>NativeCarrierManagement.MaximumRange)
                    throw new InvalidDataException("Route "+route.Id+" has a hop longer than "+NativeCarrierManagement.MaximumRange.ToString(CultureInfo.InvariantCulture)+" ly.");
            }
            foreach(var carrier in route.Carriers)
            {
                if(carrier.Id is <IdBase or >=IdLimit||carrier.MarketId is <MarketBase or >=MarketLimit||(carrier.MarketId-MarketBase)%MarketStride!=0
                    ||!ids.Add(carrier.Id)||!markets.Add(carrier.MarketId))throw new InvalidDataException("Route "+route.Id+" has a carrier identity outside its band or repeated.");
                if(!NativeCarrierVendor.ValidCallsign(carrier.Callsign)||!callsigns.Add(carrier.Callsign))throw new InvalidDataException("Route "+route.Id+" has an invalid or repeated callsign.");
                if(NpcCarrierNames.Normalize(carrier.Name)!=carrier.Name||NpcCarrierNames.Normalize(carrier.Owner)!=carrier.Owner)
                    throw new InvalidDataException("Route "+route.Id+" has an invalid carrier or owner name.");
                if(!double.IsFinite(carrier.Phase)||carrier.Phase<0||carrier.Phase>=legs.Length)throw new InvalidDataException("Route "+route.Id+" has an invalid phase.");
            }
            if(NpcCarrierSchedule.Plan(route,set.Settings,set.Seed,set.EpochUnix) is null)
                throw new InvalidDataException("Route "+route.Id+" cannot keep the minimum dwell and arrival gap.");
        }
    }

    private static long Median(NpcCarrierSchedule.RoutePlan plan){var all=plan.Bounds.SelectMany(b=>b).Order().ToArray();return all.Length==0?0:all[all.Length/2];}
    private static string? Text(JsonElement element,string name)=>element.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;

    /// <summary>A short report of a route set (route, stops with names and hop distances, carriers, headway) for the tool and the docs.</summary>
    internal static string Report(NpcRouteSet set)
    {
        var text=new StringBuilder();
        foreach(var route in set.Routes)
        {
            var plan=NpcCarrierSchedule.Plan(route,set.Settings,set.Seed,set.EpochUnix)!;
            var visits=plan.Visits;
            text.Append(CultureInfo.InvariantCulture,$"{route.Id} ({route.Kind}, {route.Region}): {route.Stops.Length} stops, {route.Carriers.Length} carriers, slot {route.SlotSeconds/3600.0:0.0} h, ");
            text.Append(CultureInfo.InvariantCulture,$"cycle {plan.Period/86400.0:0.0} d, headway {plan.Period/(double)route.Carriers.Length/3600.0:0.0} h, jitter +-{plan.MinimumJitter/60}..{plan.Jitter/60} min (median {Median(plan)/60}), at most {plan.MaximumJumpsPerDay} jumps/day");
            if(route.Kind==NpcRoute.Chain)text.Append(CultureInfo.InvariantCulture,$", one way {(plan.Offsets[route.Stops.Length-1]-plan.Offsets[0])/86400.0:0.0} d");
            text.Append('\n');
            for(var i=0;i<route.Stops.Length;i++)
            {
                var stop=route.Stops[i];
                var hop=i==0?(route.Kind==NpcRoute.Loop?stop.DistanceTo(route.Stops[^1]):0):stop.DistanceTo(route.Stops[i-1]);
                text.Append(CultureInfo.InvariantCulture,$"  {i,3} {stop.Name} ({stop.System}){(stop.Populated?"":" [deep]")} hop {hop:0.0} ly{(stop.Uncertainty>0?$" (+-{stop.Uncertainty*2:0.0})":"")}{(stop.Rest is {} rest?$" rest {rest/60} min":"")}\n");
            }
            text.Append("  carriers: ").AppendJoin(", ",route.Carriers.Select(c=>c.Callsign+" \""+c.Name+"\"")).Append('\n');
        }
        return text.ToString();
    }
}
