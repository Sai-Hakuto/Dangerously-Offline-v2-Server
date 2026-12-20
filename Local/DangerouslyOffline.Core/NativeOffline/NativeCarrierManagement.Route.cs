using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// A refused carrier route operation (CARRIER-ROUTE.md, contract codes of the terminal API section 4.2): <see cref="Code"/> is the stable machine
/// code (no_carrier, no_route, destination_invalid, permit_locked, plan_stale, route_active, route_not_found, invalid_state, schedule_invalid,
/// return_fuel_ack_required, catalog_loading), <see cref="Details"/> its details (e.g. reason, status). Thrown before anything changes.
/// </summary>
internal sealed class NativeCarrierRouteException(string code,string message,IReadOnlyDictionary<string,string>? details=null):InvalidOperationException(message)
{
    internal string Code{get;}=code;
    internal IReadOnlyDictionary<string,string> Details{get;}=details??new Dictionary<string,string>();
    /// <summary>The HTTP-style status for the terminal envelope (GameLinkReply.Status): 404 not found, 400 bad input, 503 loading, else 409.</summary>
    internal int Status=>Code switch{"no_carrier" or "route_not_found"=>404,"destination_invalid" or "schedule_invalid" or "arrival_invalid"=>400,"catalog_loading"=>503,_=>409};
}

/// <summary>
/// POLICY mod (CARRIER-ROUTE.md): the owned carrier's multi-jump route. Execution is a lazy deterministic catch-up inside the dispatch transaction
/// (<see cref="StepRoute"/>, run by <see cref="Advance(AccountState)"/> after the jump pre-pass): when a hop's jump completed and the carrier's
/// cooldown ended, the next hop is requested AT THAT VIRTUAL TIME through <see cref="Schedule"/>, the same path as a manual destination request
/// (validation, tritium, the docked owner's ride-along, pushes, diagnostics). Timing is the original one (preparation, jump, cooldown); several hops
/// may resolve in one catch-up after downtime. Every derived time comes from carrier and route fields, so a rolled-back dispatch replays the same way.
/// </summary>
internal sealed partial class NativeCarrierManagement
{
    /// <summary>The diagnostic route of hop requests (carrier.owner.jump.scheduled route, carrier.owner.refused route); never a client path.</summary>
    internal const string RouteHopRoute="route/hop";
    /// <summary>POLICY: a route may be scheduled at most 30 days ahead.</summary>
    internal const long RouteScheduleHorizon=30*86400;
    /// <summary>The subject of every route mail (start, pause, stop, completion; the chat replies use it too, so an unread one is replaced).</summary>
    internal const string RouteMailSubject="Carrier route";

    /// <summary>The carrier routes act on (POLICY: the personal carrier, as <c>/carrier come</c>; the squadron carrier is moved by its owner's jumps only).</summary>
    internal static NativeOwnedCarrier? RouteCarrier(AccountState account)=>account.NativeFleetCarrier?.Carrier;

    /// <summary>
    /// A route destination outside the route catalogue (an unpopulated system a commander reported, e.g. one being colonised; TEST 2026-11-16): its
    /// coordinates as the jump validator reads them (<see cref="JumpCoords"/>: pack, catalogue, the journal-reported StarPos, else the blind-jump
    /// boxel estimate) and whether <see cref="PoseCore"/> has an anchor there: always since the blind jump (owner request TEST 2026-11-25; a system
    /// without a beacon, sidecar or galaxy store body gets <see cref="BlindPose"/>). Never null since then.
    /// Only the last hop of a route may be such a system; waypoints stay catalogue systems.
    /// </summary>
    internal (double[] Coords,bool Anchored)? OutsideDestination(ulong system)=>(JumpCoords(system).Coords,true);

    /// <summary>
    /// The planner's cheap anchor check: the system has a nav beacon by the sidecar rule or a sidecar body of known radius, the anchors
    /// <see cref="PoseCore"/> uses for a destination without a requested body outside the commander's system (no economy-pack shard is read).
    /// The jump validator stays the authority: a hop it still refuses pauses the route (hop_refused).
    /// </summary>
    internal bool Anchorable(ulong system)
    {
        SystemBodySites? sites=null;
        try{sites=bodies(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        if(NativeCarrierVendor.Markers(system,null,sites).Any(m=>m.Kind==2&&(m.Anchor&NativeOwnedCarrier.SystemMask)==system))return true;
        return KnownRadii(sites).Count>0;
    }

    /// <summary>
    /// The catch-up of <paramref name="route"/> up to <paramref name="now"/> (see the class remarks). Returns true when the carrier or the route
    /// changed. Never throws: an unexpected fault pauses the route (error) so it is not retried on every dispatch.
    /// </summary>
    /// <param name="horizonOfPass">The pass inactivity horizon (<see cref="NativeCarrierActivity.SimulationHorizon"/>, read once per pre-pass and shared
    /// with the NPC trade and the upkeep); null: computed here.</param>
    private bool StepRoute(AccountState account,NativeOwnedCarrier carrier,NativeCarrierRoute route,long now,long? horizonOfPass=null)
    {
        var changed=false;
        // POLICY (owner rule 2026-11-08; NativeCarrierActivity): the carrier simulation of a commander absent 30 days is suspended. The catch-up
        // runs only up to the horizon; at the return the route continues from now (the next hop is requested now, normal preparation). A hop
        // requested before the cut-off still completes (its jump is the carrier's own scheduled jump, executed by the jump pre-pass).
        var horizon=Math.Min(now,horizonOfPass??NativeCarrierActivity.SimulationHorizon(account,now));
        if(horizon<now)
        {
            changed|=StepRouteUpTo(account,carrier,route,horizon);
            // NotBefore gates only new requests: a hop under way still completes at its own arrival, the next one is requested from now.
            if(route.Status=="running"&&route.NotBeforeUnix<now){route.NotBeforeUnix=now;changed=true;}
            // A scheduled start inside the absence (the owner scheduled it, then went away) starts no earlier than the return.
            if(route.Status=="scheduled"&&route.StartUnix>horizon&&route.StartUnix<now){route.StartUnix=now;route.NotBeforeUnix=now;changed=true;}
            if(route.Status is "running" or "scheduled")RouteLog("info","carrier.route.resumed","The owner returned after the 30-day suspension; the route continues from now.",
                route,now,("suspendedFrom",Number(horizon)),("auto","true"));
        }
        return StepRouteUpTo(account,carrier,route,now)|changed;
    }

    /// <summary>The catch-up proper up to <paramref name="now"/> (the simulation horizon).</summary>
    private bool StepRouteUpTo(AccountState account,NativeOwnedCarrier carrier,NativeCarrierRoute route,long now)
    {
        var changed=false;
        try
        {
            // Each pass resolves one hop at most (request, then completion); the bound only guards against a bug looping forever.
            for(var pass=0;pass<=3*route.Hops.Count+8;pass++)
            {
                if(route.Status=="scheduled")
                {
                    if(now<route.StartUnix)return changed;
                    route.Status="running";route.NotBeforeUnix=route.StartUnix;changed=true;
                    RouteLog("info","carrier.route.started","A scheduled carrier route started.",route,route.StartUnix);
                    RouteMail(account,"Your carrier route to "+DestinationName(route)+" has started ("+route.Hops.Count+" jumps).",route.StartUnix);
                }
                // POLICY (owner rule 2026-11-08): a route paused for tritium resumes by itself once the depot (after the cargo-hold top-up) covers the
                // next hop; the hop is requested from now (the time the tritium is seen), with the carrier's cooldown on top.
                if(route.Status=="paused"&&route.StopCode=="tritium"&&route.CurrentHop is {} waiting)
                {
                    if(AutofillTritium(carrier,now,"route-resume")>0)changed=true;
                    long? resumeAt=RouteHopFuel(carrier,route,waiting)<=carrier.Fuel?now:null;
                    // POLICY mod (CARRIER-ORDERS.md): a delivery order's tritium batch tops the depot up when it lands (the 30 % rule); the route
                    // resumes at that landing's virtual time, not at the next access.
                    while(resumeAt is null&&StepOrders(account,carrier,now,stopOnTritium:true) is {} landed)
                    {
                        changed=true;
                        if(RouteHopFuel(carrier,route,waiting)<=carrier.Fuel)resumeAt=landed;
                    }
                    if(resumeAt is not {} resume)return changed;
                    route.Status="running";route.NotBeforeUnix=resume;route.StopCode=null;route.StopDetail=null;route.HopDepartureUnix=0;changed=true;
                    RouteLog("info","carrier.route.resumed","A carrier route paused for tritium resumed by itself (the depot now covers the next jump).",route,resume,("auto","true"));
                }
                if(route.Status!="running")return changed;
                if(route.CurrentHop is not {} hop){CompleteRoute(account,route,now);return true;}
                if(route.HopDepartureUnix>0)
                {
                    if(carrier.Jump is {} jump)
                    {
                        // The hop is under way: it completes when due at this step's time (the jump pre-pass ran before a suspension horizon moved it).
                        if(jump.DepartureUnix==route.HopDepartureUnix&&jump.SystemAddress==hop.SystemAddress)
                        {
                            if(!Advance(account,carrier,now,early:false))return changed;
                            changed=true;continue;
                        }
                        // Not ours (every manual request stops the route first; defensive).
                        StopRoute(account,route,"manual_jump",null,now);return true;
                    }
                    if(carrier.SystemAddress!=hop.SystemAddress||carrier.ArrivalUnix<route.HopDepartureUnix)
                    {
                        // The jump vanished without arriving (a cancel path that did not pause the route): never requested again blindly.
                        PauseRoute(account,route,"hop_refused","jump_lost",now);return true;
                    }
                    hop.Done=true;hop.ArrivalUnix=carrier.ArrivalUnix;route.Current++;route.HopDepartureUnix=0;changed=true;
                    RouteLog("info","carrier.route.hop","A carrier route hop arrived.",route,hop.ArrivalUnix,
                        ("hop",Number(route.Current)),("system",Number(hop.SystemAddress)),("phase","arrived"));
                    if(route.Current>=route.Hops.Count){CompleteRoute(account,route,hop.ArrivalUnix);return true;}
                    if(route.Pausing){PauseRoute(account,route,"owner",null,hop.ArrivalUnix);return true;}
                    continue;
                }
                // A jump the route did not request (one already pending when a scheduled route began): wait for it and its cooldown.
                if(carrier.Jump is not null)return changed;
                // Already in the hop's system (a hop jump that completed after its marker was lost, e.g. by a fault): the hop counts as done.
                if(carrier.SystemAddress==hop.SystemAddress)
                {
                    hop.Done=true;hop.ArrivalUnix=carrier.ArrivalUnix;route.Current++;changed=true;
                    if(route.Current>=route.Hops.Count){CompleteRoute(account,route,Math.Max(carrier.ArrivalUnix,route.StartUnix));return true;}
                    continue;
                }
                var at=Math.Max(route.NotBeforeUnix,carrier.CooldownUntil);
                if(at>now)return changed;
                // The deliveries up to the request (their batches count in the jump mass; their tritium tops the depot up first).
                StepOrders(account,carrier,at);
                // The cargo-hold top-up before the hop's tritium check (a route pauses for tritium only when the hold has none left).
                if(AutofillTritium(carrier,at,"route-hop")>0)changed=true;
                try
                {
                    var final=route.Current==route.Hops.Count-1;
                    // The final hop of a call route (owner rule 2026-11-13) is the call's jump: the summon pose next to the commander, the support price.
                    var call=final&&route.Call is not null;
                    if(call&&route.Call=="support"&&SupportTritium(carrier)>carrier.Fuel)throw Refuse(415,"The carrier has too little tritium for this jump.","fuel",RouteHopRoute);
                    // the final stop takes the route's arrival pick (TERMINAL-API.md 11.7); a pick that no longer resolves falls back to the default arrival
                    Schedule(account,carrier,new Dictionary<string,string>{["fleetCarrierId"]=Number(carrier.Id),["systemAddr"]=Number(hop.SystemAddress)},at,RouteHopRoute,
                        summon:call,arrival:final&&!call?route.Arrival:null,planned:hop.Coords);
                    if(call)MarkCallJump(carrier,carrier.Jump!,route.Call=="support");
                }
                catch(NativeDataException error)
                {
                    // 415 = too little tritium (resume after refuelling); any other refusal keeps its reason. Nothing was changed by the refusal.
                    PauseRoute(account,route,error.Status==415?"tritium":"hop_refused",error.Reason??("http-"+Number(error.Status)),at);
                    // A tritium pause with open delivery orders: the next pass steps the deliveries and resumes at a tritium batch.
                    if(error.Status==415&&HasOpenOrders(carrier)){changed=true;continue;}
                    return true;
                }
                route.HopDepartureUnix=carrier.Jump!.DepartureUnix;changed=true;
                RouteLog("info","carrier.route.hop","A carrier route hop was requested.",route,at,("hop",Number(route.Current+1)),
                    ("system",Number(hop.SystemAddress)),("phase","requested"),("departure",Number(route.HopDepartureUnix)),("fuel",Number(carrier.Jump.Fuel)));
                // The requested jump may already be due (downtime): it runs now at its own virtual arrival, as any due jump.
                Advance(account,carrier,now,early:false);
            }
            PauseRoute(account,route,"error","pass-limit",now);
            return true;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("error","business.carrier","carrier.route.failed","The carrier route catch-up failed; the route is paused.",
                new Dictionary<string,string?>{["routeId"]=route.Id},error);
            try{PauseRoute(account,route,"error",error.GetType().Name,now);}
            catch(Exception again)when(again is not OutOfMemoryException){route.Status="paused";route.StopCode="error";route.HopDepartureUnix=0;route.Pausing=false;}
            return true;
        }
    }

    /// <summary>The tritium the next hop costs from where the carrier is now (the jump formula at its current mass; planned distance without coordinates).</summary>
    private static int NextHopFuel(NativeOwnedCarrier carrier,NativeCarrierRouteHop hop)
        =>FuelCost(carrier,carrier.Coords is {Length:3} at?NativeCarrierRoutePlanner.Distance((at[0],at[1],at[2]),(hop.Coords[0],hop.Coords[1],hop.Coords[2])):hop.Distance);

    // ---- owner operations (inside the dispatch transaction; validate first, then change) ----

    /// <summary>Starts <paramref name="route"/> (built from a current plan by the route service): now (running) or at <paramref name="startUnix"/>.</summary>
    internal NativeCarrierRoute RouteStart(AccountState account,NativeOwnedCarrier carrier,NativeCarrierRoute route,long? startUnix)
    {
        var now=clock();
        if(carrier.Route is {Active:true} active)throw new NativeCarrierRouteException("route_active","The carrier already has an active route.",
            new Dictionary<string,string>{["status"]=active.Status});
        if(startUnix is {} at)ValidateStart(at,now);
        // The plan starts where the carrier is now; a pending manual jump would move it first (and a hop request would replace that jump).
        if(carrier.Jump is not null)
            throw new NativeCarrierRouteException("invalid_state","The carrier has a jump scheduled; let it finish or cancel it, then plot the route.",
                new Dictionary<string,string>{["status"]="jump_pending"});
        route.CreatedUnix=now;route.StartUnix=startUnix??now;route.NotBeforeUnix=route.StartUnix;route.Status=startUnix is null?"running":"scheduled";
        route.Current=0;route.HopDepartureUnix=0;route.Pausing=false;route.StopCode=null;route.StopDetail=null;route.EndedUnix=0;
        route.Id="rt-"+Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("edo-carrier-route/"+Number(carrier.Id)+"/"+Number(now)+"/"
            +Number(route.Hops[^1].SystemAddress)+"/"+Number(carrier.Jumps))))[..16];
        carrier.Route=route;
        RouteLog("info",startUnix is null?"carrier.route.started":"carrier.route.scheduled",
            startUnix is null?"A carrier route started.":"A carrier route was scheduled.",route,now,("jumps",Number(route.Hops.Count)),
            ("totalLy",route.Hops.Sum(hop=>hop.Distance).ToString("0.#",CultureInfo.InvariantCulture)));
        RouteMail(account,startUnix is null
            ?"Your carrier route to "+DestinationName(route)+" has started: "+route.Hops.Count+" jumps."
            :"Your carrier route to "+DestinationName(route)+" ("+route.Hops.Count+" jumps) starts at "+Utc(route.StartUnix)+".",now);
        StepRoute(account,carrier,route,now);
        return route;
    }

    /// <summary>
    /// Pause: a requested hop still before the pad lockdown is cancelled as destination/cancel would (cancel cooldown); inside the lockdown or
    /// while jumping the route is "pausing" and pauses on that arrival; no hop under way: paused at once.
    /// </summary>
    internal NativeCarrierRoute RoutePause(AccountState account)
    {
        var (carrier,route)=ActiveRoute(account);var now=clock();
        if(route.Status!="running")throw InvalidState(route);
        if(route.Pausing)return route;
        if(route.HopDepartureUnix>0&&carrier.Jump is {} jump&&jump.DepartureUnix==route.HopDepartureUnix)
        {
            if(jump.DepartureUnix-now<=LockdownLeadSeconds)
            {
                route.Pausing=true;
                RouteLog("info","carrier.route.paused","A carrier route will pause on the arrival of the jump under way.",route,now,("pausing","true"));
                return route;
            }
            CancelJump(carrier,now);
        }
        PauseRoute(account,route,"owner",null,now);
        return route;
    }

    /// <summary>
    /// Resume: a paused route runs again from now (the next hop is requested now, or when the carrier's cooldown ends); pausing is cleared; a
    /// scheduled route starts now (the panel's "start now").
    /// </summary>
    internal NativeCarrierRoute RouteResume(AccountState account)
    {
        var (carrier,route)=ActiveRoute(account);var now=clock();
        if(route.Status=="scheduled")
        {
            route.Status="running";route.StartUnix=now;route.NotBeforeUnix=now;
            RouteLog("info","carrier.route.started","A scheduled carrier route was started now by its owner.",route,now);
            RouteMail(account,"Your carrier route to "+DestinationName(route)+" has started: "+route.Hops.Count+" jumps.",now);
            StepRoute(account,carrier,route,now);
            return route;
        }
        if(route.Status=="running"&&route.Pausing)
        {
            route.Pausing=false;
            RouteLog("info","carrier.route.resumed","A pausing carrier route keeps running.",route,now);
            return route;
        }
        if(route.Status!="paused")throw InvalidState(route);
        route.Status="running";route.NotBeforeUnix=now;route.StopCode=null;route.StopDetail=null;route.HopDepartureUnix=0;
        RouteLog("info","carrier.route.resumed","A carrier route resumed.",route,now);
        StepRoute(account,carrier,route,now);
        return route;
    }

    /// <summary>Cancel: the route is closed and the carrier stays where it is (a requested hop before the lockdown is cancelled; inside it, it still arrives).</summary>
    internal NativeCarrierRoute RouteCancel(AccountState account)
    {
        var (carrier,route)=ActiveRoute(account);var now=clock();
        if(route.HopDepartureUnix>0&&carrier.Jump is {} jump&&jump.DepartureUnix==route.HopDepartureUnix&&jump.DepartureUnix-now>LockdownLeadSeconds)
            CancelJump(carrier,now);
        route.Status="cancelled";route.EndedUnix=now;route.Pausing=false;route.HopDepartureUnix=0;route.StopCode=null;route.StopDetail=null;
        RouteLog("info","carrier.route.stopped","A carrier route was cancelled by its owner.",route,now,("code","cancelled"));
        RouteMail(account,"Your carrier route to "+DestinationName(route)+" was cancelled after "+route.Hops.Count(hop=>hop.Done)+" of "+route.Hops.Count
            +" jumps. The carrier stays where it is.",now);
        return route;
    }

    /// <summary>Reschedule: a scheduled or paused route starts (again) at <paramref name="startUnix"/>, in (now, now + 30 days].</summary>
    internal NativeCarrierRoute RouteReschedule(AccountState account,long startUnix)
    {
        var (_,route)=ActiveRoute(account);var now=clock();
        if(route.Status is not("scheduled" or "paused"))throw InvalidState(route);
        ValidateStart(startUnix,now);
        route.Status="scheduled";route.StartUnix=startUnix;route.NotBeforeUnix=startUnix;route.StopCode=null;route.StopDetail=null;route.Pausing=false;route.HopDepartureUnix=0;
        RouteLog("info","carrier.route.scheduled","A carrier route was rescheduled.",route,now);
        RouteMail(account,"Your carrier route to "+DestinationName(route)+" now starts at "+Utc(startUnix)+".",now);
        return route;
    }

    private static void ValidateStart(long at,long now)
    {
        if(at<=now||at>now+RouteScheduleHorizon)throw new NativeCarrierRouteException("schedule_invalid","The start must be in the future, at most 30 days ahead.",
            new Dictionary<string,string>{["min"]=Utc(now+1),["max"]=Utc(now+RouteScheduleHorizon)});
    }

    private static (NativeOwnedCarrier Carrier,NativeCarrierRoute Route) ActiveRoute(AccountState account)
    {
        var carrier=RouteCarrier(account)??throw new NativeCarrierRouteException("no_carrier","You do not own a fleet carrier.");
        if(carrier.Route is not {} route)throw new NativeCarrierRouteException("route_not_found","The carrier has no route.");
        if(!route.Active)throw InvalidState(route);
        return (carrier,route);
    }
    private static NativeCarrierRouteException InvalidState(NativeCarrierRoute route)
        =>new("invalid_state","The route cannot do that while it is "+route.Status+(route.Pausing?" (pausing)":"")+".",
            new Dictionary<string,string>{["status"]=route.Pausing?"pausing":route.Status});

    // ---- interruptions by other carrier operations ----

    /// <summary>
    /// A manual destination request or a summon that changed the carrier stops an active route (<paramref name="code"/> manual_jump). The stop detail names what
    /// replaced the route (TERMINAL-API.md 11.5): "jump:&lt;system address&gt;" for a scheduled jump, "moved" for a move within the system.
    /// </summary>
    private static void RouteInterrupted(AccountState account,NativeOwnedCarrier carrier,long now,string code)
    {
        if(carrier.Route is {Active:true} route)StopRoute(account,route,code,carrier.Jump is {} jump?"jump:"+Number(jump.SystemAddress):"moved",now);
    }

    /// <summary>POLICY: the owner cancelling the route's jump in game (destination/cancel) pauses the route (jump_cancelled); resume continues it.</summary>
    private static void RouteJumpCancelled(AccountState account,NativeOwnedCarrier carrier,long now)
    {
        if(carrier.Route is {Status:"running"} route)PauseRoute(account,route,route.Pausing?"owner":"jump_cancelled",null,now);
    }

    // ---- transitions (diagnostics and mail; times are the event's virtual time) ----

    private static void PauseRoute(AccountState account,NativeCarrierRoute route,string code,string? detail,long at)
    {
        route.Status="paused";route.Pausing=false;route.StopCode=code;route.StopDetail=Clip(detail);route.HopDepartureUnix=0;
        RouteLog(code=="owner"?"info":"warning","carrier.route.paused","A carrier route paused.",route,at,("code",code),("detail",route.StopDetail));
        RouteMail(account,"Your carrier route to "+DestinationName(route)+" is paused after "+route.Hops.Count(hop=>hop.Done)+" of "+route.Hops.Count+" jumps: "
            +StopText(code,route.StopDetail)+(code=="tritium"?" It resumes by itself once the carrier has the tritium (tritium in the cargo hold tops the depot up below 30 %), or with /carrier route resume."
                :" Resume it with /carrier route resume."),at);
    }

    private static void StopRoute(AccountState account,NativeCarrierRoute route,string code,string? detail,long at)
    {
        route.Status="stopped";route.Pausing=false;route.StopCode=code;route.StopDetail=Clip(detail);route.HopDepartureUnix=0;route.EndedUnix=at;
        RouteLog("warning","carrier.route.stopped","A carrier route stopped.",route,at,("code",code),("detail",route.StopDetail));
        RouteMail(account,"Your carrier route to "+DestinationName(route)+" stopped after "+route.Hops.Count(hop=>hop.Done)+" of "+route.Hops.Count+" jumps: "
            +StopText(code,route.StopDetail),at);
    }

    private static void CompleteRoute(AccountState account,NativeCarrierRoute route,long at)
    {
        route.Status="completed";route.Pausing=false;route.HopDepartureUnix=0;route.EndedUnix=at;route.Current=route.Hops.Count;
        RouteLog("info","carrier.route.completed","A carrier route completed.",route,at,("jumps",Number(route.Hops.Count)));
        RouteMail(account,"Your carrier has arrived in "+DestinationName(route)+" after "+route.Hops.Count+" jumps ("
            +route.Hops.Sum(hop=>hop.Distance).ToString("#,0",CultureInfo.InvariantCulture)+" ly).",at);
    }

    /// <summary>A short plain-English reason of a pause or stop (chat and mails).</summary>
    internal static string StopText(string? code,string? detail)=>code switch
    {
        "owner"=>"paused by you.",
        "jump_cancelled"=>"you cancelled the carrier's jump.",
        "manual_jump"=>"you ordered another jump (or summoned the carrier).",
        "tritium"=>"the carrier has too little tritium for the next jump.",
        "hop_refused"=>"the next jump was refused: "+RefusalText(detail)+".",
        "carrier_unavailable"=>"the carrier is no longer available.",
        "error"=>"an internal error ("+(detail??"unknown")+").",
        _=>code??"unknown.",
    };

    /// <summary>A readable English reason of a refused hop (the terminal's localized twin is NativeCarrierRouteService.Refusal).</summary>
    internal static string RefusalText(string? detail)=>detail switch
    {
        "unknown-system"=>"the system is unknown to the server",
        "unservable"=>"the server cannot serve this system",
        "no-anchor"=>"the system has no place to park the carrier",
        "range"=>"the system is more than 500 ly away",
        "permit"=>"the system needs a permit",
        "cooldown"=>"the jump drive is cooling down",
        "jumping"=>"the carrier is already jumping",
        "lockdown"=>"the landing pads are already locked",
        "taxi-hold"=>"a taxi ride ties you to the carrier",
        "jump_lost"=>"the route's jump was lost",
        null or ""=>"reason unknown",
        _=>"("+detail+")",
    };

    private static string DestinationName(NativeCarrierRoute route)=>route.Hops[^1].Name is {Length:>0} name?name:"system "+Number(route.Hops[^1].SystemAddress);
    private static string? Clip(string? text)=>text is null?null:text.Length>NativeCarrierRoute.MaximumText?text[..NativeCarrierRoute.MaximumText]:text;
    internal static string Utc(long unix)=>DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,253402300799)).UtcDateTime.ToString("yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture)+" UTC";

    private static void RouteMail(AccountState account,string body,long at)
        =>NativeChatCommands.ServerMail(account,RouteMailSubject,body,at);

    /// <summary>carrier.route.* rows: the route id and statuses, never the commander's name or id (the carrier id derives from it, so it is left out).</summary>
    private static void RouteLog(string level,string name,string message,NativeCarrierRoute route,long at,params (string Key,string? Value)[] extra)
    {
        var fields=new Dictionary<string,string?>{["routeId"]=route.Id,["status"]=route.Status,["pausing"]=route.Pausing?"true":"false",["current"]=Number(route.Current),
            ["hops"]=Number(route.Hops.Count),["at"]=Number(at)};
        foreach(var (key,value) in extra)fields[key]=value;
        OfflineDiagnostics.Current?.Write(level,"business.carrier",name,message,fields);
    }
}
