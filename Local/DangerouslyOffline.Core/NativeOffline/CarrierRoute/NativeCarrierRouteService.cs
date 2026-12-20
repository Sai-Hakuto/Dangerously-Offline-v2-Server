using System.Globalization;
using DangerouslyOffline.Client;
using System.Security.Cryptography;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

// ---- the terminal API shapes (contract 4.2 of the carrier route design; ids are strings, coordinates in ly, times ISO-8601 UTC) ----

internal sealed record CarrierRouteCoords(double X,double Y,double Z);
internal sealed record CarrierRouteSystemRef(string SystemAddr,string Name);
/// <summary>Phase (API-CONTRACT 4.8): preparing | locked (pad lockdown, T-3:00 to the departure) | jumping | cooldown (no jump; the drive cools
/// down after a jump or a cancel: DestinationName is the carrier's system, DepartureUtc the moment the drive is ready).
/// <para>Route-tab sync (owner 2026-11-13, TERMINAL-API.md 11.5): Kind "route" (the running route's own hop), "manual" (any other jump: the carrier management
/// panel, /carrier come, /carrier support, the terminal's call buttons) or "cooldown"; SystemAddr, DistanceLy, Tritium and ArrivalUtc of a jump (null for the
/// cooldown); Support: a support jump (it arrives next to the commander, CARRIER-SUPPORT.md 5).</para></summary>
internal sealed record CarrierRouteJumpView(string DestinationName,string DepartureUtc,string Phase,string Kind="cooldown",string? SystemAddr=null,double? DistanceLy=null,
    int? Tritium=null,string? ArrivalUtc=null,bool Support=false,CarrierRouteArrival? ArrivalPoint=null,string? ArrivalFallback=null);
/// <summary>Tritium / TritiumCapacity: the depot; TritiumHold: tritium in the carrier's cargo hold (moved into the depot below 30 %).</summary>
internal sealed record CarrierRouteCarrierView(string Id,string Callsign,string Name,string SystemAddr,string SystemName,CarrierRouteCoords? Coords,int Tritium,
    int TritiumCapacity,int TritiumHold,CarrierRouteJumpView? Jump);
/// <summary>Status: done | jumping | preparing | pending.</summary>
internal sealed record CarrierRouteHopView(int N,string SystemAddr,string Name,CarrierRouteCoords Coords,double DistanceLy,int Tritium,string Status);
/// <summary>Code: owner | jump_cancelled | manual_jump | tritium | hop_refused | error; Detail: the machine detail (e.g. the refusal reason), beside the contract.</summary>
internal sealed record CarrierRouteStopReason(string Code,string Label,string? Detail);
/// <summary>
/// The Route of API-CONTRACT 4.8. Start: where the route began. Current: the 1-based n of the hop in progress or next to order (the hop count
/// once completed). TritiumNeededLeft: tritium for the hops not yet ordered (the jump under way fixed its own when ordered).
/// </summary>
internal sealed record CarrierRouteView(string Id,string Status,CarrierRouteStopReason? StopReason,bool Pausing,string StartUtc,CarrierRoutePlanStart Start,
    CarrierRouteSystemRef Destination,IReadOnlyList<CarrierRouteHopView> Hops,int Current,string? NextDepartureUtc,string? EtaUtc,string? EtaGameDate,int TritiumNeededLeft,
    CarrierRouteArrival? Arrival=null);
/// <summary>GET carrier/route.</summary>
internal sealed record CarrierRouteRead(CarrierRouteCarrierView Carrier,CarrierRouteView? Route);
internal sealed record CarrierRouteSearchItem(string SystemAddr,string Name,CarrierRouteCoords Coords,double DistanceLy,bool PermitLocked);
/// <summary>GET carrier/systems/search.</summary>
internal sealed record CarrierRouteSearch(IReadOnlyList<CarrierRouteSearchItem> Items);
internal sealed record CarrierRoutePlanHop(int N,string SystemAddr,string Name,CarrierRouteCoords Coords,double DistanceLy,int Tritium);
internal sealed record CarrierRoutePlanStart(string SystemAddr,string Name,CarrierRouteCoords Coords);
/// <summary>
/// POST carrier/route/plan (no state change). TritiumHave: the depot; TritiumTotalHave: depot + the carrier's stored tritium (the 30 % top-up
/// draws on it); FirstShortHop counts both. ReturnTritium: the way back (destination to start, the outbound route reversed); ReturnShort: depot +
/// hold do not cover there and back (owner rule 2026-11-08: the route then starts only with acknowledgeNoReturn).
/// </summary>
internal sealed record CarrierRoutePlan(string PlanId,string ExpiresUtc,CarrierRouteSystemRef Destination,IReadOnlyList<CarrierRoutePlanHop> Hops,
    CarrierRoutePlanStart Start,int Jumps,double TotalLy,int TritiumNeeded,int TritiumHave,int? FirstShortHop,string EtaUtc,string EtaGameDate,
    IReadOnlyList<string> Warnings,int ReturnTritium,int TritiumTotalHave,bool ReturnShort,CarrierRouteArrival? Arrival=null);
/// <summary>The arrival point of a plan's or route's final stop (TERMINAL-API.md 11.7): its listing id, kind and name.</summary>
internal sealed record CarrierRouteArrival(string Id,string Kind,string Name);

/// <summary>
/// The carrier route service surface (CARRIER-ROUTE.md; contract 4.2: Read, Search, Plan, Start, Pause, Resume, Cancel, Schedule), shared by the
/// chat commands and, later, the terminal OverlayApi. Every method runs inside the caller's dispatch transaction on the commander's account (the
/// catch-up of <see cref="NativeCarrierManagement.Advance(AccountState)"/> has run first) and returns plain records; a refusal throws
/// <see cref="NativeCarrierRouteException"/> with the contract code before anything changes. Display texts of the records (stop reason labels,
/// warnings, game dates) follow the terminal request's language (TerminalLanguage; Russian outside one); chat formats its own English text.
/// </summary>
internal sealed class NativeCarrierRouteService(NativeCarrierManagement management,NativeCarrierRouteCatalogSource catalogs,
    Func<AccountState,IReadOnlySet<ulong>> permits,Func<ulong,string?> systemName,Func<long> clock)
{
    /// <summary>POLICY: a plan is valid 5 minutes, at most 16 are kept (the oldest dropped).</summary>
    internal const long PlanLifetimeSeconds=300;
    internal const int MaximumPlans=16,MaximumSearch=5;
    private readonly object gate=new();
    private readonly List<CachedPlan> plans=[];
    private sealed record CachedPlan(string Id,long Expires,ulong CarrierId,ulong System,int Fuel,int UsedSpace,int Stored,CarrierRoutePlan Plan,List<NativeCarrierRouteHop> Hops,
        NativeCarrierArrivalPoint? Arrival=null);

    internal NativeCarrierRouteCatalog? Catalog=>catalogs.Current();
    /// <summary>The live anchor verdicts of systems the catalogue build did not find anchored, per catalogue instance (static data: no expiry).</summary>
    private NativeCarrierRouteCatalog? verdictsOf;
    private readonly Dictionary<ulong,bool> verdicts=[];
    /// <summary>The planner's stop check: not permit locked, and anchored (the catalogue's build-time flag, else the live check, cached).</summary>
    private Func<ulong,bool> StopCheck(NativeCarrierRouteCatalog catalog,IReadOnlySet<ulong> locked)
    {
        if(!ReferenceEquals(verdictsOf,catalog)){verdicts.Clear();verdictsOf=catalog;}
        return system=>
        {
            if(locked.Contains(system))return false;
            if(catalog.Row(system) is {} row&&catalog.Anchored(row))return true;
            if(!verdicts.TryGetValue(system,out var known))verdicts[system]=known=management.Anchorable(system);
            return known;
        };
    }

    // ---- reads ----

    internal CarrierRouteRead Read(AccountState account)
    {
        var carrier=Carrier(account);var now=clock();
        return new(CarrierView(carrier,now),carrier.Route is {} route?RouteView(carrier,route,now):null);
    }

    /// <summary>
    /// The favourites' describer (TERMINAL-API.md 11.6): for a system, its catalogue name, the distance from the carrier and the permit lock; null when the route
    /// catalogue does not know it (the planner could not reach it). The carrier, its position and the permit set are taken once, so a list of favourites costs one
    /// lookup each. Throws catalog_loading while the catalogue loads and no_carrier without a carrier.
    /// </summary>
    internal Func<ulong,(string Name,double? DistanceLy,bool PermitLocked)?> Describer(AccountState account)
    {
        var carrier=Carrier(account);
        var catalog=Catalog??throw Loading();
        var from=Position(carrier);var locked=permits(account);
        return system=>
        {
            if(catalog.Row(system) is not {} row)return null;
            var at=catalog.Coords(row);
            double? distance=from is {} f?Math.Round(Math.Sqrt(Math.Pow(at.X-f.X,2)+Math.Pow(at.Y-f.Y,2)+Math.Pow(at.Z-f.Z,2)),2):null;
            return (catalog.Name(row).Length>0?catalog.Name(row):SystemName(system),distance,locked.Contains(catalog.Address(row)));
        };
    }

    /// <summary>Up to <paramref name="limit"/> (1-5) systems for <paramref name="query"/> (catalogue rank, then distance from the carrier).</summary>
    internal CarrierRouteSearch Search(AccountState account,string query,int limit=MaximumSearch)
    {
        var carrier=Carrier(account);
        var catalog=Catalog??throw Loading();
        var from=Position(carrier);var locked=permits(account);
        var hits=catalog.Search(query,from,Math.Clamp(limit,1,MaximumSearch));
        return new(hits.Select(hit=>
        {
            var p=catalog.Coords(hit.Row);var address=catalog.Address(hit.Row);
            return new CarrierRouteSearchItem(Id(address),catalog.Name(hit.Row),new(p.X,p.Y,p.Z),Math.Round(from is null?0:hit.DistanceLy,2),locked.Contains(address));
        }).ToArray());
    }

    /// <summary>
    /// Plots a route to <paramref name="destination"/> (a system address, else an exact system name) and caches it for 5 minutes; no state change.
    /// </summary>
    internal CarrierRoutePlan Plan(AccountState account,string destination,string? arrivalId=null)
    {
        var carrier=Carrier(account);var now=clock();
        var catalog=Catalog??throw Loading();
        var from=Position(carrier)??throw new NativeCarrierRouteException("no_route","The carrier's position is unknown locally.",Reason("unknown_start"));
        ulong target;
        if(ulong.TryParse(destination,NumberStyles.None,CultureInfo.InvariantCulture,out var address)&&address is >0 and <=NativeOwnedCarrier.SystemMask)target=address;
        else if(catalog.Exact(destination,from) is {} row)target=catalog.Address(row);
        else throw new NativeCarrierRouteException("destination_invalid","No system of that name is known locally.",Reason("unknown_name"));
        if(target==carrier.SystemAddress)throw new NativeCarrierRouteException("destination_invalid","The carrier is already in that system.",Reason("current_system"));
        var locked=permits(account);
        if(locked.Contains(target))throw new NativeCarrierRouteException("permit_locked","The destination system is permit locked.");
        var outside=Outside(catalog,target,out var refusal);
        if(refusal=="unknown_destination")throw new NativeCarrierRouteException("no_route","The destination is not a system a carrier route can reach.",Reason("unknown_destination"));
        if(refusal=="no_anchor"||outside is null&&!StopCheck(catalog,new HashSet<ulong>())(target))
            throw new NativeCarrierRouteException("destination_invalid","The destination system has no local anchor for a carrier.",Reason("no_anchor"));
        var result=NativeCarrierRoutePlanner.Plan(catalog,carrier.SystemAddress,from,target,StopCheck(catalog,locked),outside:outside);
        OfflineDiagnostics.Current?.Write(result.Hops is null?"warning":"info","business.carrier","carrier.route.planned",
            result.Hops is null?"No carrier route was found.":"A carrier route was planned.",
            new Dictionary<string,string?>{["from"]=Id(carrier.SystemAddress),["to"]=Id(target),["jumps"]=result.Hops?.Count.ToString(CultureInfo.InvariantCulture),
                ["failure"]=result.Failure,["expanded"]=result.Expanded.ToString(CultureInfo.InvariantCulture),
                ["ms"]=result.ElapsedMs.ToString("0.#",CultureInfo.InvariantCulture)});
        if(result.Hops is not {} found)
            throw new NativeCarrierRouteException("no_route",result.Failure=="budget"?"The route search ran out of its budget; choose a nearer destination."
                :"No route of hops within 500 ly reaches that system; choose a nearer destination.",Reason(result.Failure??"gap"));
        if(found.Count>NativeCarrierRoute.MaximumHops)
            throw new NativeCarrierRouteException("no_route","The route is longer than a carrier route can be.",Reason("too_long"));
        var used=NativeCarrierManagement.UsedSpace(carrier);var stored=NativeCarrierManagement.StoredTritium(carrier);
        var distances=found.Select(hop=>hop.DistanceLy).ToArray();
        var (costs,total,firstShort)=NativeCarrierRoutePlanner.Tritium(distances,used,carrier.Fuel,carrier.IsSquadron,carrier.FuelCapacity,stored);
        var (back,_,_)=NativeCarrierRoutePlanner.Return(distances,used,carrier.Fuel,carrier.IsSquadron,carrier.FuelCapacity,stored);
        // API-CONTRACT 4.8: short when the outbound need + the way back exceed depot + hold.
        var returnShort=total+back>carrier.Fuel+stored;
        var timeline=NativeCarrierRoutePlanner.Timeline(Math.Max(now,carrier.CooldownUntil),found.Count);
        var hops=found.Select((hop,i)=>new NativeCarrierRouteHop{SystemAddress=hop.Address,Name=hop.Name,Coords=[hop.X,hop.Y,hop.Z],
            Distance=Math.Round(hop.DistanceLy,2),Tritium=costs[i]}).ToList();
        var warnings=new List<string>();
        if(firstShort is {} shortHop)warnings.Add(Tr("Не хватит трития: нужно ","Not enough Tritium: need ")+Tons(total)+Tr(", есть ",", have ")+Tons(carrier.Fuel+stored)
            +Tr(" (бак и трюм). Дозаправка нужна к прыжку "," (depot and hold). Refuel needed by jump ")+shortHop+".");
        if(returnShort)warnings.Add(Tr("Внимание: трития не хватит на обратный путь. Туда и обратно нужно ","Warning: not enough Tritium for the way back. The round trip needs ")+Tons(total+back)
            +Tr(", есть ",", have ")+Tons(carrier.Fuel+stored)+Tr(". Запуск только с подтверждением.",". Start only with confirmation."));
        if(stored>0)warnings.Add(Tr("В трюме носителя ","The carrier's hold has ")+Tons(stored)+Tr(" трития: бак пополняется автоматически, когда в нём меньше 30%."," of Tritium: the depot refills by itself when below 30%."));
        if(found.Any(hop=>hop.Name.Length==0))warnings.Add(Tr("Часть систем маршрута без названия в локальных данных.","Some route systems have no name in the local data."));
        var arrival=Arrival(account,target,arrivalId);
        var id=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));var expires=now+PlanLifetimeSeconds;
        var plan=new CarrierRoutePlan(id,Iso(expires),new(Id(target),hops[^1].Name),
            hops.Select((hop,i)=>new CarrierRoutePlanHop(i+1,Id(hop.SystemAddress),hop.Name,Coords(hop.Coords),hop.Distance,hop.Tritium)).ToArray(),
            new(Id(carrier.SystemAddress),SystemName(carrier.SystemAddress),new(from.X,from.Y,from.Z)),hops.Count,Math.Round(hops.Sum(hop=>hop.Distance),1),
            total,carrier.Fuel,firstShort,Iso(timeline[^1].Arrival),GameDate(timeline[^1].Arrival),warnings,back,carrier.Fuel+stored,returnShort,ArrivalView(arrival));
        lock(gate)
        {
            plans.RemoveAll(cached=>cached.Expires<now);
            plans.Add(new(id,expires,carrier.Id,carrier.SystemAddress,carrier.Fuel,used,stored,plan,hops,arrival));
            if(plans.Count>MaximumPlans)plans.RemoveAt(0);
        }
        return plan;
    }

    // ---- the hops of a carrier call over 500 ly (owner rule 2026-11-13; NativeCarrierManagement.CheckCall) ----

    /// <summary>POLICY: a call's hop list is kept this long for the same carrier position, target and permits (the terminal's carrier read asks on every refresh).</summary>
    internal const long CallPlanLifetimeSeconds=300;
    private const int MaximumCallPlans=8;
    private sealed record CachedCallPlan(NativeCarrierRouteCatalog Catalog,ulong From,(double X,double Y,double Z) At,ulong Target,int Locks,long Expires,
        NativeCarrierManagement.CallRouteHops Answer);
    private readonly List<CachedCallPlan> callPlans=[];

    /// <summary>
    /// The hops from the carrier to <paramref name="target"/> (the commander's system) for a carrier call, or the planner's failure; no state change, never throws.
    /// The same planner, stop check and destination rules as <see cref="Plan"/> (destination in the catalogue or reported by a journal, not permit locked, anchored), without its plan cache:
    /// the answer is memoized per catalogue, carrier position, target and permit set (<see cref="CallPlanLifetimeSeconds"/>), so the terminal's preview and the
    /// call that follows see the same hops. Failure codes: catalog_loading, unknown_start, permit, unknown_destination, no_anchor, gap, budget, too_long.
    /// </summary>
    internal NativeCarrierManagement.CallRouteHops PlanCall(AccountState account,NativeOwnedCarrier carrier,ulong target)
    {
        try
        {
            if(Catalog is not {} catalog)return new(null,"catalog_loading");
            if(Position(carrier) is not {} from)return new(null,"unknown_start");
            var locked=permits(account);
            if(locked.Contains(target))return new(null,"permit");
            var locks=locked.Count;foreach(var system in locked)locks=HashCode.Combine(locks,system);
            var now=clock();
            lock(gate)
            {
                callPlans.RemoveAll(cached=>cached.Expires<now);
                if(callPlans.FirstOrDefault(cached=>ReferenceEquals(cached.Catalog,catalog)&&cached.From==carrier.SystemAddress&&cached.At==from&&cached.Target==target&&cached.Locks==locks)
                    is {} hit)return hit.Answer;
            }
            NativeCarrierManagement.CallRouteHops answer;
            var outside=Outside(catalog,target,out var refusal);
            if(refusal is not null)answer=new(null,refusal);
            else if(outside is null&&!StopCheck(catalog,new HashSet<ulong>())(target))answer=new(null,"no_anchor");
            else
            {
                var result=NativeCarrierRoutePlanner.Plan(catalog,carrier.SystemAddress,from,target,StopCheck(catalog,locked),outside:outside);
                OfflineDiagnostics.Current?.Write(result.Hops is null?"warning":"info","business.carrier","carrier.call.route.planned",
                    result.Hops is null?"No carrier route was found for a call.":"A carrier route was planned for a call.",
                    new Dictionary<string,string?>{["from"]=Id(carrier.SystemAddress),["to"]=Id(target),["jumps"]=result.Hops?.Count.ToString(CultureInfo.InvariantCulture),
                        ["failure"]=result.Failure,["expanded"]=result.Expanded.ToString(CultureInfo.InvariantCulture),["ms"]=result.ElapsedMs.ToString("0.#",CultureInfo.InvariantCulture)});
                answer=result.Hops is not {} found?new(null,result.Failure??"gap")
                    :found.Count>NativeCarrierRoute.MaximumHops?new(null,"too_long")
                    :new(found.Select(hop=>new NativeCarrierRouteHop{SystemAddress=hop.Address,Name=hop.Name,Coords=[hop.X,hop.Y,hop.Z],Distance=Math.Round(hop.DistanceLy,2)}).ToArray(),null);
            }
            lock(gate)
            {
                callPlans.Add(new(catalog,carrier.SystemAddress,from,target,locks,now+CallPlanLifetimeSeconds,answer));
                if(callPlans.Count>MaximumCallPlans)callPlans.RemoveAt(0);
            }
            return answer;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("error","business.carrier","carrier.call.route.failed","The route of a carrier call could not be planned.",exception:error);
            return new(null,"error");
        }
    }

    // ---- actions (contract 4.2) ----

    /// <summary>
    /// POST carrier/route {planId, startUtc|null, acknowledgeNoReturn}: starts the cached plan now or schedules it. A plan whose tritium does not
    /// cover the way back (ReturnShort) is refused with return_fuel_ack_required {needed, have, shortfall} unless <paramref name="acknowledgeNoReturn"/>.
    /// </summary>
    /// <param name="arrivalId">The final stop's arrival point (TERMINAL-API.md 11.7): null keeps the plan's own (or none), "" clears it, an id picks one of the
    /// destination's listed points (else 400 arrival_invalid).</param>
    internal CarrierRouteView Start(AccountState account,string planId,long? startUnix,bool acknowledgeNoReturn=false,string? arrivalId=null)
    {
        var carrier=Carrier(account);var now=clock();
        CachedPlan? cached;
        lock(gate)cached=plans.FirstOrDefault(plan=>plan.Id==planId);
        if(cached is null||cached.Expires<now)throw new NativeCarrierRouteException("plan_stale","The plan expired; plot the route again.",Reason("expired"));
        if(cached.CarrierId!=carrier.Id||cached.System!=carrier.SystemAddress||cached.Fuel!=carrier.Fuel||cached.UsedSpace!=NativeCarrierManagement.UsedSpace(carrier)
            ||cached.Stored!=NativeCarrierManagement.StoredTritium(carrier))
            throw new NativeCarrierRouteException("plan_stale","The carrier moved or its load changed since the plan; plot the route again.",Reason("carrier_changed"));
        if(cached.Plan.ReturnShort&&!acknowledgeNoReturn)
        {
            var needed=cached.Plan.TritiumNeeded+cached.Plan.ReturnTritium;var have=cached.Plan.TritiumTotalHave;
            throw new NativeCarrierRouteException("return_fuel_ack_required","The carrier's tritium does not cover the way back; confirm to start anyway.",
                new Dictionary<string,string>{["needed"]=Id((ulong)needed),["have"]=Id((ulong)have),["shortfall"]=Id((ulong)Math.Max(0,needed-have))});
        }
        var position=Position(carrier)??throw new NativeCarrierRouteException("plan_stale","The carrier's position is unknown locally; plot the route again.",Reason("unknown_start"));
        var startEstimated=carrier.CoordsEstimated&&management.CarrierCoords(carrier).Estimated;
        var arrival=arrivalId is null?cached.Arrival:Arrival(account,cached.Hops[^1].SystemAddress,arrivalId);
        var route=new NativeCarrierRoute
        {
            Arrival=arrival,
            StartSystem=carrier.SystemAddress,StartName=SystemName(carrier.SystemAddress),StartCoords=[position.X,position.Y,position.Z],StartCoordsEstimated=startEstimated,
            Hops=cached.Hops.Select(hop=>new NativeCarrierRouteHop{SystemAddress=hop.SystemAddress,Name=hop.Name,Coords=[..hop.Coords],Distance=hop.Distance,Tritium=hop.Tritium}).ToList(),
        };
        management.RouteStart(account,carrier,route,startUnix);
        lock(gate)plans.RemoveAll(plan=>plan.Id==planId);   // a plan starts once
        return RouteView(carrier,route,now);
    }

    internal CarrierRouteView Pause(AccountState account)=>View(account,management.RoutePause(account));
    internal CarrierRouteView Resume(AccountState account)=>View(account,management.RouteResume(account));
    internal CarrierRouteView Cancel(AccountState account)=>View(account,management.RouteCancel(account));
    /// <summary>POST carrier/route/schedule {startUtc}: reschedules a scheduled or paused route.</summary>
    internal CarrierRouteView Schedule(AccountState account,long startUnix)=>View(account,management.RouteReschedule(account,startUnix));

    /// <summary>The plan cached under <paramref name="planId"/> while it is valid (chat shows it again), else null.</summary>
    internal CarrierRoutePlan? CachedPlanOf(string planId)
    {
        var now=clock();
        lock(gate)return plans.FirstOrDefault(plan=>plan.Id==planId&&plan.Expires>=now)?.Plan;
    }

    /// <summary>The arrival point <paramref name="id"/> of <paramref name="system"/> (null or "": none); a point not listed now: 400 arrival_invalid.</summary>
    private NativeCarrierArrivalPoint? Arrival(AccountState account,ulong system,string? id)
        =>id is not {Length:>0}?null:management.ArrivalPoint(account,system,id)
            ??throw new NativeCarrierRouteException("arrival_invalid","That arrival point is not known in the destination system.",Reason("unknown_point"));
    internal static CarrierRouteArrival? ArrivalView(NativeCarrierArrivalPoint? point)=>point is null?null:new(point.Id,point.Kind,point.Name);

    // ---- projections ----

    private CarrierRouteView View(AccountState account,NativeCarrierRoute route)=>RouteView(Carrier(account),route,clock());

    /// <summary>The Route of contract 4.8 at <paramref name="now"/>, from the carrier and route fields alone (the terminal's events render it inside the store).</summary>
    internal static CarrierRouteView RouteView(NativeOwnedCarrier carrier,NativeCarrierRoute route,long now)
    {
        var jump=route.HopDepartureUnix>0&&carrier.Jump is {} pending&&pending.DepartureUnix==route.HopDepartureUnix?pending:null;
        var hops=route.Hops.Select((hop,i)=>new CarrierRouteHopView(i+1,Id(hop.SystemAddress),hop.Name,Coords(hop.Coords),hop.Distance,hop.Tritium,
            hop.Done?"done":i==route.Current&&jump is not null?now>=jump.DepartureUnix?"jumping":"preparing":"pending")).ToArray();
        var (next,eta)=RouteTimes(carrier,route,now);
        // Tritium for the hops not yet ordered, from the carrier's current tritium and mass (after the jump under way burnt what it fixed).
        var left=route.Hops.Skip(route.Current).Select(hop=>hop.Distance).ToArray();
        var needed=0;
        if(route.Active&&left.Length>0)
        {
            var fuel=carrier.Fuel;
            if(jump is not null){fuel-=jump.Fuel;left=left[1..];}
            needed=NativeCarrierRoutePlanner.Tritium(left,NativeCarrierManagement.UsedSpace(carrier),Math.Max(0,fuel),carrier.IsSquadron).Total;
        }
        var stop=route.StopCode is {} code?new CarrierRouteStopReason(code,Label(code,route.StopDetail),route.StopDetail):null;
        return new(route.Id,route.Status,stop,route.Pausing,Iso(route.StartUnix),
            new(Id(route.StartSystem),route.StartName,new(route.StartCoords[0],route.StartCoords[1],route.StartCoords[2])),
            new(Id(route.Hops[^1].SystemAddress),route.Hops[^1].Name),hops,
            Math.Min(route.Current,route.Hops.Count-1)+1,next is {} n?Iso(n):null,eta is {} e?Iso(e):null,eta is {} g?GameDate(g):null,needed,ArrivalView(route.Arrival));
    }

    /// <summary>The next departure and the ETA of <paramref name="route"/> at <paramref name="now"/> (null when none): from the jump under way, else from the
    /// earliest request, with the original timing (the same rounding as Schedule); a completed route's ETA is its arrival.</summary>
    internal static (long? Next,long? Eta) RouteTimes(NativeOwnedCarrier carrier,NativeCarrierRoute route,long now)
    {
        var jump=route.HopDepartureUnix>0&&carrier.Jump is {} pending&&pending.DepartureUnix==route.HopDepartureUnix?pending:null;
        long? next=null,eta=null;
        if(route.Status=="completed")eta=route.Hops[^1].ArrivalUnix;
        else if(route.Active)
        {
            // The rest of the timeline with the original timing (the same rounding as Schedule): from the jump under way, else from the earliest request.
            var remaining=route.Hops.Count-route.Current;long request;
            if(jump is not null)
            {
                next=jump.DepartureUnix;eta=jump.DepartureUnix+NativeCarrierManagement.JumpSeconds;
                request=eta.Value+NativeCarrierManagement.PostJumpCooldown;remaining--;
            }
            else
            {
                request=Math.Max(Math.Max(now,carrier.CooldownUntil),route.Status=="scheduled"?route.StartUnix:route.NotBeforeUnix);
                if(carrier.Jump is {} other)request=Math.Max(request,other.DepartureUnix+NativeCarrierManagement.JumpSeconds+NativeCarrierManagement.PostJumpCooldown);
            }
            var timeline=NativeCarrierRoutePlanner.Timeline(request,remaining);
            if(timeline.Length>0){next??=route.Status=="paused"?null:timeline[0].Departure;eta=timeline[^1].Arrival;}
        }
        return (next,eta);
    }

    private CarrierRouteCarrierView CarrierView(NativeOwnedCarrier carrier,long now)
    {
        var jump=carrier.Jump is {} j?new CarrierRouteJumpView(SystemName(j.SystemAddress),Iso(j.DepartureUnix),
                now>=j.DepartureUnix?"jumping":j.DepartureUnix-now<=NativeCarrierManagement.LockdownLeadSeconds?"locked":"preparing",
                carrier.Route is {Status:"running"} running&&running.HopDepartureUnix==j.DepartureUnix&&running.CurrentHop?.SystemAddress==j.SystemAddress?"route":"manual",
                Id(j.SystemAddress),Math.Round(j.Distance,2),j.Fuel,Iso(j.DepartureUnix+NativeCarrierManagement.JumpSeconds),j.Support,ArrivalView(j.ArrivalPoint),j.ArrivalFallback)
            :now<carrier.CooldownUntil?new CarrierRouteJumpView(SystemName(carrier.SystemAddress),Iso(carrier.CooldownUntil),"cooldown"):null;
        return new(Id(carrier.Id),carrier.Callsign,carrier.VanityName.Length>0?carrier.VanityName:"Fleet Carrier "+carrier.Callsign,Id(carrier.SystemAddress),
            SystemName(carrier.SystemAddress),Position(carrier) is {} p?new(p.X,p.Y,p.Z):null,carrier.Fuel,carrier.FuelCapacity,
            NativeCarrierManagement.StoredTritium(carrier),jump);
    }

    // ---- helpers ----

    /// <summary>
    /// A destination outside the catalogue (an unpopulated system a commander reported, e.g. one being colonised; TEST 2026-11-16): its coordinates and
    /// name for the planner's last hop (<see cref="NativeCarrierManagement.OutsideDestination"/>), or null for a catalogue destination. Refusal:
    /// unknown_destination (no coordinates known anywhere), no_anchor (no carrier anchor there); null otherwise.
    /// </summary>
    private (double X,double Y,double Z,string Name)? Outside(NativeCarrierRouteCatalog catalog,ulong target,out string? refusal)
    {
        refusal=null;
        if(catalog.Row(target) is not null)return null;
        if(management.OutsideDestination(target) is not {} far){refusal="unknown_destination";return null;}
        if(!far.Anchored){refusal="no_anchor";return null;}
        var name=SystemName(target);
        if(name.Length>NativeCarrierRoute.MaximumText)name=name[..NativeCarrierRoute.MaximumText];
        return (far.Coords[0],far.Coords[1],far.Coords[2],name);
    }

    private static NativeOwnedCarrier Carrier(AccountState account)
        =>NativeCarrierManagement.RouteCarrier(account)??throw new NativeCarrierRouteException("no_carrier","You do not own a fleet carrier.");
    /// <summary>The carrier's coordinates: stored real ones, else the catalogue's, else the jump validator's (<see cref="NativeCarrierManagement.CarrierCoords"/>:
    /// journal StarPos, else the blind-jump estimate). A stored estimate never wins over real coordinates.</summary>
    private (double X,double Y,double Z)? Position(NativeOwnedCarrier carrier)
    {
        if(!carrier.CoordsEstimated&&carrier.Coords is {Length:3} c&&c.All(double.IsFinite))return (c[0],c[1],c[2]);
        if(Catalog is {} catalog&&catalog.Row(carrier.SystemAddress) is {} row)return catalog.Coords(row);
        var (at,_)=management.CarrierCoords(carrier);
        return at is {Length:3}&&at.All(double.IsFinite)?(at[0],at[1],at[2]):null;
    }
    private string SystemName(ulong system)
    {
        try{if(systemName(system) is {Length:>0} name)return name;}
        catch(Exception error)when(error is not OutOfMemoryException){}
        return Catalog is {} catalog&&catalog.Row(system) is {} row&&catalog.Name(row).Length>0?catalog.Name(row):"system "+Id(system);
    }
    private static NativeCarrierRouteException Loading()=>new("catalog_loading","The system catalogue is still loading; try again in a minute.");
    private static Dictionary<string,string> Reason(string reason)=>new(){["reason"]=reason};
    private static CarrierRouteCoords Coords(double[] c)=>new(c[0],c[1],c[2]);
    internal static string Id(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string Tons(int value)=>value.ToString("#,0",CultureInfo.InvariantCulture).Replace(',',' ')+Tr(" т"," t");
    internal static string Iso(long unix)=>DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,253402300799)).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture);
    /// <summary>The short month name (1-12) in the language of the terminal request (a function: never a cached table).</summary>
    private static string Month(int month)=>month switch
    {
        1=>Tr("ЯНВ","JAN"),2=>Tr("ФЕВ","FEB"),3=>Tr("МАР","MAR"),4=>Tr("АПР","APR"),5=>Tr("МАЙ","MAY"),6=>Tr("ИЮН","JUN"),
        7=>Tr("ИЮЛ","JUL"),8=>Tr("АВГ","AUG"),9=>Tr("СЕН","SEP"),10=>Tr("ОКТ","OCT"),11=>Tr("НОЯ","NOV"),_=>Tr("ДЕК","DEC"),
    };
    /// <summary>The in-game display date of the terminal contract ("07 НОЯ 3312, 14:21": UTC, year + 1286).</summary>
    internal static string GameDate(long unix)
    {
        var t=DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,253402300799)).UtcDateTime;
        return t.Day.ToString("00",CultureInfo.InvariantCulture)+" "+Month(t.Month)+" "+(t.Year+1286).ToString(CultureInfo.InvariantCulture)+", "
            +t.ToString("HH:mm",CultureInfo.InvariantCulture);
    }
    /// <summary>The display label of a stop/pause code in the language of the terminal request (terminal glyph budget: Basic Latin, Latin-1, Cyrillic).</summary>
    internal static string Label(string code,string? detail)=>code switch
    {
        "owner"=>Tr("Пауза по вашей команде","Paused by your order"),
        "jump_cancelled"=>Tr("Прыжок отменён владельцем","Jump cancelled by the owner"),
        "manual_jump"=>Tr("Остановлен: ручной прыжок или вызов носителя","Stopped: manual jump or carrier recall"),
        "tritium"=>Tr("мало трития","low Tritium"),
        "hop_refused"=>Tr("Прыжок отклонён: ","Jump refused: ")+Refusal(detail),
        "carrier_unavailable"=>Tr("Носитель недоступен","Carrier unavailable"),
        "error"=>Tr("Внутренняя ошибка (","Internal error (")+(detail??Tr("неизвестно","unknown"))+")",
        _=>code,
    };
    /// <summary>A readable reason of a refused hop (the validator's refusal reason; <see cref="NativeCarrierManagement.StopText"/> is the English
    /// chat/mail twin); an unmapped reason is shown as its machine code in parentheses.</summary>
    internal static string Refusal(string? detail)=>detail switch
    {
        "unknown-system"=>Tr("система неизвестна серверу","the system is unknown to the server"),
        "unservable"=>Tr("сервер не может обслужить эту систему","the server cannot serve this system"),
        "no-anchor"=>Tr("в системе нет точки для стоянки носителя","the system has no place to park the carrier"),
        "range"=>Tr("система дальше 500 св. лет","the system is more than 500 ly away"),
        "permit"=>Tr("в систему нужен допуск","the system needs a permit"),
        "cooldown"=>Tr("прыжковый двигатель остывает","the jump drive is cooling down"),
        "jumping"=>Tr("носитель уже в прыжке","the carrier is already jumping"),
        "lockdown"=>Tr("площадки уже закрыты","the landing pads are already locked"),
        "taxi-hold"=>Tr("поездка на такси привязывает вас к носителю","a taxi ride ties you to the carrier"),
        "jump_lost"=>Tr("прыжок маршрута пропал","the route's jump was lost"),
        null or ""=>Tr("причина неизвестна","reason unknown"),
        _=>"("+detail+")",
    };
}
