using System.Globalization;

namespace DangerouslyOffline.Core;

/// <summary>One NPC carrier of a loaded route set: its route, plan and index in the route.</summary>
internal sealed record NpcCarrierRef(int RouteIndex,int Index,NpcRoute Route,NpcCarrierIdentity Carrier,NpcCarrierSchedule.RoutePlan Plan,int Number);

/// <summary>Where a carrier is at <see cref="Now"/>: the visit whose span [arrival, next arrival) holds it.</summary>
internal readonly record struct NpcCarrierPosition(NpcCarrierRef Ref,NpcCarrierSchedule.Visit Visit,long Now)
{
    internal NpcStop Stop=>Ref.Route.Stops[Visit.Stop];
    internal NpcStop Next=>Ref.Route.Stops[Visit.NextStop];
    /// <summary>The departure has passed: the jump (72 s) is under way; the carrier still counts as in its origin until the next arrival.</summary>
    internal bool Jumping=>Now>=Visit.Departure;
    /// <summary>The in-world departure state (pending, confirmed, processed), same edges as the owned carrier (NativeCarrierManagement.DepartureState).</summary>
    internal string DepartureState=>NativeCarrierManagement.DepartureState(Visit.Departure,Now);
    /// <summary>The arrival timestamp served for this visit: the previous departure (EVIDENCE: official planned.arrival.timestamp = departure time).</summary>
    internal long ServedArrival=>Visit.Arrival-NativeCarrierManagement.JumpSeconds;
}

/// <summary>A schedule event at a system: an arrival from <see cref="Other"/> or a departure to it.</summary>
internal sealed record NpcScheduleEvent(NpcCarrierRef Carrier,bool Arrival,long Time,NpcStop Here,NpcStop Other);

/// <summary>
/// A loaded route set with its derived plans and indexes: pure queries over <see cref="NpcCarrierSchedule"/> (position, presence per system,
/// upcoming arrivals and departures per system, next stops per carrier). Immutable and thread-safe; no clock of its own.
/// The schedule query API (<see cref="Upcoming"/>, <see cref="NextStops"/>, <see cref="Find"/>) is what the chat commands call, and what Local
/// News / GalNet can call later (no dependency on chat).
/// </summary>
internal sealed class NpcCarrierFleet
{
    internal NpcRouteSet Set{get;}
    internal IReadOnlyList<NpcCarrierRef> Carriers{get;}
    private readonly Dictionary<ulong,NpcCarrierRef> byId=new(),byMarket=new();
    private readonly Dictionary<string,NpcCarrierRef> byCallsign=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ulong,NpcCarrierRef[]> bySystem;
    private readonly Dictionary<ulong,string> names=new();

    internal NpcCarrierFleet(NpcRouteSet set)
    {
        NpcCarrierRoutes.Validate(set);
        Set=set;
        var list=new List<NpcCarrierRef>();var touching=new Dictionary<ulong,List<NpcCarrierRef>>();
        for(var r=0;r<set.Routes.Length;r++)
        {
            var route=set.Routes[r];
            var plan=NpcCarrierSchedule.Plan(route,set.Settings,set.Seed,set.EpochUnix)!;
            for(var i=0;i<route.Carriers.Length;i++)
            {
                var item=new NpcCarrierRef(r,i,route,route.Carriers[i],plan,list.Count);
                list.Add(item);byId[item.Carrier.Id]=item;byMarket[item.Carrier.MarketId]=item;byCallsign[item.Carrier.Callsign]=item;
                foreach(var system in route.Stops.Select(s=>s.System).Distinct())
                {
                    if(!touching.TryGetValue(system,out var at))touching[system]=at=[];
                    at.Add(item);
                }
            }
            foreach(var stop in route.Stops)if(stop.Name.Length>0)names.TryAdd(stop.System,stop.Name);
        }
        Carriers=list;bySystem=touching.ToDictionary(p=>p.Key,p=>p.Value.ToArray());
    }

    internal NpcCarrierRef? ById(ulong id)=>byId.GetValueOrDefault(id);
    internal NpcCarrierRef? ByMarket(ulong market)=>byMarket.GetValueOrDefault(market);
    internal bool CallsignInUse(string callsign)=>byCallsign.ContainsKey(callsign);
    /// <summary>A route stop's name (route file), else null.</summary>
    internal string? StopName(ulong system)=>names.GetValueOrDefault(system);
    /// <summary>Systems any route stops at (galaxy map candidates).</summary>
    internal IEnumerable<ulong> Systems=>bySystem.Keys;
    /// <summary>Carriers whose route stops at <paramref name="system"/> (presence candidates).</summary>
    internal IReadOnlyList<NpcCarrierRef> Touching(ulong system)=>bySystem.GetValueOrDefault(system)??[];

    internal NpcCarrierPosition Position(NpcCarrierRef carrier,long now)=>new(carrier,NpcCarrierSchedule.Locate(carrier.Plan,carrier.Index,now),now);

    /// <summary>A carrier by callsign (case-insensitive) or by vanity name (case-insensitive, whole name); null when none.</summary>
    internal NpcCarrierRef? Find(string text)
    {
        text=text.Trim();
        if(byCallsign.TryGetValue(text,out var found))return found;
        return Carriers.FirstOrDefault(c=>string.Equals(c.Carrier.Name,text,StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A stop system by name (case-insensitive) among the route stops; null when no route stops there.</summary>
    internal ulong? FindSystem(string text)
    {
        text=text.Trim();
        foreach(var (system,name) in names)if(string.Equals(name,text,StringComparison.OrdinalIgnoreCase))return system;
        return ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var address)&&bySystem.ContainsKey(address)?address:null;
    }

    /// <summary>
    /// Arrivals at and departures from <paramref name="system"/> in [from, to), time ordered, at most <paramref name="limit"/>. An arrival's time is
    /// its arrival (departure + jump); the stop it comes from is <see cref="NpcScheduleEvent.Other"/>.
    /// </summary>
    internal IReadOnlyList<NpcScheduleEvent> Upcoming(ulong system,long from,long to,int limit=64)
    {
        var events=new List<NpcScheduleEvent>();
        foreach(var carrier in Touching(system))
            foreach(var visit in NpcCarrierSchedule.Between(carrier.Plan,carrier.Index,from,to))
            {
                var route=carrier.Route;
                if(route.Stops[visit.Stop].System!=system)continue;
                if(visit.Arrival>=from&&visit.Arrival<to)events.Add(new(carrier,true,visit.Arrival,route.Stops[visit.Stop],route.Stops[visit.PreviousStop]));
                if(visit.Departure>=from&&visit.Departure<to)events.Add(new(carrier,false,visit.Departure,route.Stops[visit.Stop],route.Stops[visit.NextStop]));
            }
        return events.OrderBy(e=>e.Time).ThenBy(e=>e.Carrier.Carrier.Id).Take(limit).ToList();
    }

    /// <summary>The carrier's current visit and the next <paramref name="count"/> visits from <paramref name="from"/>.</summary>
    internal IReadOnlyList<NpcCarrierSchedule.Visit> NextStops(NpcCarrierRef carrier,long from,int count)
        =>NpcCarrierSchedule.Between(carrier.Plan,carrier.Index,from,long.MaxValue,count+1).ToList();
}
