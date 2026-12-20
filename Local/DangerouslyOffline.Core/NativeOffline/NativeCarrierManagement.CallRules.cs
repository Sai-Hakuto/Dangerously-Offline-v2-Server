using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// POLICY (owner rules, maintainer 2026-11-13; CARRIER-SUPPORT.md 5.1): the two rules of every "call the carrier to me" action (<see cref="Summon"/>, <see cref="Support"/>:
/// <c>/carrier come</c>, <c>/carrier support</c>, the terminal's "to my system" and "to my position").
/// <list type="number">
/// <item>Not enough Tritium: a call whose jump (or whose whole route) needs more Tritium than the carrier has is refused before anything changes, with the numbers
/// (needed, available) and the next step (order Tritium).</item>
/// <item>Enough Tritium, more than <see cref="MaximumRange"/> (500 ly) away: the route planner plots hops to the commander's system and the route starts at once;
/// its final hop is a call jump (<see cref="NativeCarrierRoute.Call"/>): the arrival rules of the call (come: next to the commander; support: 5-7 km), settled
/// from the latest position at the pad lockdown (<see cref="SettleCallPose"/>). No route found: refused with the planner's reason.</item>
/// </list>
/// <para>Available Tritium (POLICY, the route rules so a call and a manual route agree): the Tritium Depot plus the Tritium in the carrier's cargo hold, spent
/// through the 30 % top-up (<see cref="AutofillTritium"/>) hop by hop, as <see cref="NativeCarrierRoutePlanner.Tritium"/> simulates a route plan and
/// <see cref="StepRoute"/> executes it. A single jump is the one-hop case of the same simulation; the call runs the top-up before it schedules, so the depot the
/// jump validator checks is the one the simulation used. The jump fuel formula is <see cref="FuelCost(NativeOwnedCarrier,double)"/> (distance and mass).</para>
/// <para><see cref="CheckCall"/> is the one evaluator: the call acts on it and the terminal's carrier read previews it (TERMINAL-API.md 11.4), so the preview says
/// what the call will do.</para>
/// </summary>
internal sealed partial class NativeCarrierManagement
{
    /// <summary>The planner's answer for a call route (<see cref="NativeCarrierRouteService.PlanCall"/>): the hops (the commander's system last), or a failure code
    /// (catalog_loading, unknown_start, permit, unknown_destination, no_anchor, gap, budget, too_long, error, unavailable).</summary>
    internal sealed record CallRouteHops(IReadOnlyList<NativeCarrierRouteHop>? Hops,string? Failure);
    /// <summary>The route planner of calls over 500 ly (OfflineGameData: <see cref="NativeCarrierRouteService.PlanCall"/>). Null: such a call is refused (no-route, unavailable).</summary>
    internal Func<AccountState,NativeOwnedCarrier,ulong,CallRouteHops>? CallRoutes{get;set;}

    /// <summary>
    /// What a call to <paramref name="System"/> needs now. DistanceLy: null when a coordinate is unknown (the jump validator then decides). Hops: the route when the
    /// distance exceeds 500 ly. PerHop / Needed: the Tritium per jump and in all (the support price raises the final jump). Available: depot + hold. Code: null
    /// (possible as far as the Tritium and the route go), "fuel" (short: <see cref="FirstShort"/> is the 1-based jump that runs dry), "no-route" or
    /// "route-loading" (Detail: the planner's failure code).
    /// </summary>
    internal sealed record CallCheck(ulong System,bool SameSystem,double? DistanceLy,IReadOnlyList<NativeCarrierRouteHop>? Hops,int[]? PerHop,int? Needed,int Available,
        string? Code,string? Detail,int? FirstShort)
    {
        internal bool Route=>Hops is not null;
    }

    /// <summary>A call route in a call's outcome: its destination, jumps (Current: 1-based jump under way or next), length, Tritium, next departure and ETA,
    /// and whether depot + hold also cover the way back.</summary>
    internal sealed record CallRouteInfo(ulong Destination,string DestinationName,int Hops,int Current,double TotalLy,int Tritium,long? NextDepartureUnix,long? EtaUnix,bool ReturnShort);

    /// <summary>The one evaluator of a call (see the class remarks); no state change, never throws.</summary>
    internal CallCheck CheckCall(AccountState account,NativeOwnedCarrier carrier,ulong system,bool support)
    {
        var stored=StoredTritium(carrier);var available=carrier.Fuel+stored;
        var minimum=support?SupportTritium(carrier):0;
        var same=system==carrier.SystemAddress;
        if((same?0:CallDistance(carrier,system)) is not {} distance)return new(system,false,null,null,null,null,available,null,null,null);
        IReadOnlyList<NativeCarrierRouteHop>? hops=null;double[] distances=[distance];
        // Exactly 500 ly is one jump (the validator refuses only beyond MaximumRange); beyond it the planner's hops (each at most 499.5 ly).
        if(distance>MaximumRange)
        {
            CallRouteHops planned;
            try{planned=CallRoutes?.Invoke(account,carrier,system)??new(null,"unavailable");}
            catch(Exception error)when(error is not OutOfMemoryException){planned=new(null,"error");}
            if(planned.Hops is not {Count:>0} found)
                return new(system,false,Math.Round(distance,2),null,null,null,available,planned.Failure=="catalog_loading"?"route-loading":"no-route",planned.Failure??"gap",null);
            hops=found;distances=found.Select(hop=>hop.Distance).ToArray();
        }
        var (perHop,total,firstShort)=NativeCarrierRoutePlanner.Tritium(distances,UsedSpace(carrier),carrier.Fuel,carrier.IsSquadron,carrier.FuelCapacity,stored,minimum);
        return new(system,same,Math.Round(distance,2),hops,perHop,total,available,firstShort is null?null:"fuel",null,firstShort);
    }

    /// <summary>The distance of a jump from the carrier to <paramref name="system"/> exactly as <see cref="Schedule"/> measures it (<see cref="CarrierCoords"/> and
    /// <see cref="JumpCoords"/>: real coordinates first, the blind-jump estimate last); null when not finite.</summary>
    private double? CallDistance(NativeOwnedCarrier carrier,ulong system)
    {
        var from=CarrierCoords(carrier).Coords;var to=JumpCoords(system).Coords;
        var distance=Math.Sqrt(from.Zip(to,(a,b)=>(a-b)*(a-b)).Sum());
        return double.IsFinite(distance)?distance:null;
    }

    /// <summary>The refusal of a call <see cref="CheckCall"/> blocks (rule 1, or no route): logged as carrier.owner.refused; nothing changed.</summary>
    private static SummonOutcome CallBlocked(CallCheck check,string path)
    {
        var message=check.Code switch
        {
            "fuel"=>"The carrier has too little tritium for this "+(check.Route?"route ("+Number(check.Hops!.Count)+" jumps)":"jump")+": it needs "+Number(check.Needed??0)
                +" t, the carrier has "+Number(check.Available)+" t (depot and hold).",
            "route-loading"=>"The system catalogue is still loading, so no route to your system can be plotted yet; try again in a minute.",
            _=>"Your system is more than 500 ly away and no carrier route reaches it ("+(check.Detail??"gap")+").",
        };
        _=Refuse(check.Code=="fuel"?415:418,message,check.Code??"refused",path);
        return new("refused",message,Code:check.Code,Needed:check.Needed,Available:check.Available,Detail:check.Detail,Hops:check.Hops?.Count??0);
    }

    /// <summary>
    /// Rule 2: starts the route of <paramref name="check"/> to the commander's system. The first hop is requested through the normal jump path now
    /// (<see cref="Schedule"/>: every refusal rule, before any change; it replaces a pending jump as every call does); then an active route is stopped
    /// (manual_jump, as a call's jump stops it) and the call route takes its place, running, its first hop under way. Later hops follow by the route catch-up
    /// (<see cref="StepRoute"/>); the final one is the call jump (<see cref="NativeCarrierRoute.Call"/>). No start mail: the call's own reply says it.
    /// </summary>
    private SummonOutcome CallRouteStart(AccountState account,NativeOwnedCarrier carrier,CallCheck check,long now,string path,bool support)
    {
        var hops=check.Hops!;
        var (start,startEstimated)=CarrierCoords(carrier);   // real coordinates first, the blind-jump estimate last (flagged on the route)
        var single=hops.Count==1;   // not reachable today (beyond 500 ly every route has 2+ hops); kept so a one-hop plan is still the call's jump
        if(single&&support&&SupportTritium(carrier)>carrier.Fuel)throw Refuse(415,"The carrier has too little tritium for this jump.","fuel",path);
        Schedule(account,carrier,new Dictionary<string,string>{["fleetCarrierId"]=Number(carrier.Id),["systemAddr"]=Number(hops[0].SystemAddress)},now,path,summon:single,planned:hops[0].Coords);
        var jump=carrier.Jump!;
        if(single)MarkCallJump(carrier,jump,support);
        RouteInterrupted(account,carrier,now,"manual_jump");
        carrier.Theme=ServedTheme(carrier.Theme);   // a jump plan does not move the version (Handle)
        var route=new NativeCarrierRoute
        {
            Call=support?"support":"come",StartSystem=carrier.SystemAddress,StartName=CallSystemName(carrier.SystemAddress),StartCoords=[..start],StartCoordsEstimated=startEstimated,
            Hops=hops.Select((hop,i)=>new NativeCarrierRouteHop{SystemAddress=hop.SystemAddress,Name=hop.Name,Coords=[..hop.Coords],Distance=hop.Distance,
                Tritium=check.PerHop is {} costs&&i<costs.Length?costs[i]:0}).ToList(),
            CreatedUnix=now,StartUnix=now,NotBeforeUnix=now,Status="running",Current=0,HopDepartureUnix=jump.DepartureUnix,
        };
        route.Id="rt-"+Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("edo-carrier-route/"+Number(carrier.Id)+"/"+Number(now)+"/"
            +Number(route.Hops[^1].SystemAddress)+"/"+Number(carrier.Jumps))))[..16];
        carrier.Route=route;
        RouteLog("info","carrier.route.started","A carrier call started a route (the commander is more than 500 ly away).",route,now,("jumps",Number(route.Hops.Count)),
            ("totalLy",route.Hops.Sum(hop=>hop.Distance).ToString("0.#",CultureInfo.InvariantCulture)),("call",route.Call),("tritium",Number(check.Needed??0)),("path",path));
        return new("route",Fuel:check.Needed??0,Where:jump.Arrive,Needed:check.Needed,Available:check.Available,Hops:route.Hops.Count,Route:RouteInfo(carrier,route,now));
    }

    /// <summary>
    /// A call while a call route to <paramref name="system"/> is under way (running or scheduled): it is kept ("en-route": a repeat never re-plots or pushes the
    /// departure back). A support call turns a come route into a support route; when the final jump is already scheduled it is marked as <see cref="EnRoute"/>
    /// marks a plain call jump (not once its pose is settled); rule 1 holds for what is left of the route with the support price on its final jump (a "fuel"
    /// refusal, nothing changed). Null: no such route.
    /// </summary>
    private SummonOutcome? RouteEnRoute(NativeOwnedCarrier carrier,ulong system,bool support,int minimumFuel,long now,string path)
    {
        if(carrier.Route is not {Status:"running" or "scheduled",Call:not null} route||route.Hops[^1].SystemAddress!=system)return null;
        if(support&&route.Call!="support")
        {
            if(RouteLeftShort(carrier,route,SupportTritium(carrier)) is {} shortOf)return CallBlocked(shortOf,path);
            if(carrier.Jump is {} pending&&pending.SystemAddress==system)
            {
                EnRoute(carrier,system,here:false,support:true,minimumFuel,now,path);
                if(pending.Support)route.Call="support";
            }
            else route.Call="support";
        }
        return new("en-route",Fuel:route.Hops.Sum(hop=>hop.Tritium),Where:carrier.Jump?.Arrive,Hops:route.Hops.Count,Route:RouteInfo(carrier,route,now));
    }

    /// <summary>
    /// The "fuel" check of the hops of <paramref name="route"/> not yet flown with <paramref name="lastMinimum"/> on its final jump (a jump under way keeps the
    /// Tritium it fixed), from depot + hold through the top-up; null when they are covered (or nothing is left to check).
    /// </summary>
    private CallCheck? RouteLeftShort(NativeOwnedCarrier carrier,NativeCarrierRoute route,int lastMinimum)
    {
        var left=route.Hops.Skip(route.Current).ToList();
        var fuel=carrier.Fuel;var fixedFuel=0;
        if(route.HopDepartureUnix>0&&carrier.Jump is {} pending&&pending.DepartureUnix==route.HopDepartureUnix&&left.Count>0)
        {
            fixedFuel=pending.Fuel;fuel-=pending.Fuel;left.RemoveAt(0);
        }
        if(left.Count==0)return null;
        var stored=StoredTritium(carrier);
        var (perHop,total,firstShort)=NativeCarrierRoutePlanner.Tritium(left.Select(hop=>hop.Distance).ToArray(),UsedSpace(carrier),Math.Max(0,fuel),carrier.IsSquadron,
            carrier.FuelCapacity,stored,lastMinimum);
        // The numbers cover the hops not yet flown (a jump under way included), so the text names that many jumps.
        return firstShort is null&&fuel>=0?null:new(route.Hops[^1].SystemAddress,false,null,route.Hops.Skip(route.Current).ToList(),perHop,total+fixedFuel,carrier.Fuel+stored,
            "fuel",null,firstShort);
    }

    /// <summary>The final jump of a call route as a call jump: support marks <see cref="NativeCarrierJump.Support"/> at the support price. A come jump needs no mark:
    /// <see cref="CallRouteFinal"/> makes it a call jump (its pose settled next to the commander at the pad lockdown) even when the commander was elsewhere when
    /// it was requested, without claiming a summon pose it may not have (<see cref="NativeOwnedCarrier.Summoned"/> follows <see cref="NativeCarrierJump.Summon"/>).</summary>
    private void MarkCallJump(NativeOwnedCarrier carrier,NativeCarrierJump jump,bool support)
    {
        if(support){jump.Support=true;jump.Fuel=Math.Max(jump.Fuel,Math.Min(carrier.Fuel,SupportTritium(carrier)));}
    }

    /// <summary>True when <paramref name="jump"/> is the final hop of a running call route (<see cref="NativeCarrierRoute.Call"/>): a call jump for the pose
    /// settled at the pad lockdown and the arrival mail, like <see cref="NativeCarrierJump.Summon"/> and <see cref="NativeCarrierJump.Support"/>.</summary>
    private static bool CallRouteFinal(NativeOwnedCarrier carrier,NativeCarrierJump jump)
        =>carrier.Route is {Status:"running",Call:not null} route&&route.HopDepartureUnix==jump.DepartureUnix&&route.Current==route.Hops.Count-1
            &&route.Hops[^1].SystemAddress==jump.SystemAddress;

    /// <summary>The least Tritium the next hop of <paramref name="route"/> needs: the jump formula from where the carrier is, and the support price for a support
    /// route's final hop.</summary>
    private int RouteHopFuel(NativeOwnedCarrier carrier,NativeCarrierRoute route,NativeCarrierRouteHop hop)
        =>Math.Max(NextHopFuel(carrier,hop),route.Call=="support"&&ReferenceEquals(hop,route.Hops[^1])?SupportTritium(carrier):0);

    /// <summary>The <see cref="CallRouteInfo"/> of <paramref name="route"/> at <paramref name="now"/> (times as the route view derives them).</summary>
    internal CallRouteInfo RouteInfo(NativeOwnedCarrier carrier,NativeCarrierRoute route,long now)
    {
        var (next,eta)=NativeCarrierRouteService.RouteTimes(carrier,route,now);
        var distances=route.Hops.Select(hop=>hop.Distance).ToArray();
        var (_,_,returnShort)=NativeCarrierRoutePlanner.Return(distances,UsedSpace(carrier),carrier.Fuel,carrier.IsSquadron,carrier.FuelCapacity,StoredTritium(carrier));
        var destination=route.Hops[^1];
        return new(destination.SystemAddress,destination.Name.Length>0?destination.Name:CallSystemName(destination.SystemAddress),route.Hops.Count,
            Math.Min(route.Current,route.Hops.Count-1)+1,Math.Round(route.Hops.Sum(hop=>hop.Distance),1),route.Hops.Sum(hop=>hop.Tritium),next,eta,returnShort);
    }

    private string CallSystemName(ulong system)
    {
        string? name=null;
        try{name=SystemName?.Invoke(system);}
        catch(Exception error)when(error is not OutOfMemoryException){}
        name=string.IsNullOrWhiteSpace(name)?"system "+Number(system):name;
        return name.Length>NativeCarrierRoute.MaximumText?name[..NativeCarrierRoute.MaximumText]:name;
    }

    // ---- texts shared by the chat replies and the terminal (in the current text language, TerminalLanguage.Tr) ----

    /// <summary>The refusal of rule 1 with its numbers and the next step: "The jump is impossible: it needs N t of Tritium, the carrier has M t (depot and hold)."</summary>
    internal static string ShortText(int needed,int available,int hops)
        =>(hops>1
            ?TerminalLanguage.Tr("Прыжок к вам невозможен: маршрут из {0} прыжков требует {1} т трития, у носителя {2} т (бак и трюм).",
                "The jump to you is impossible: the route of {0} jumps needs {1} t of Tritium, the carrier has {2} t (depot and hold).",hops,needed,available)
            :TerminalLanguage.Tr("Прыжок к вам невозможен: нужно {0} т трития, у носителя {1} т (бак и трюм).",
                "The jump to you is impossible: it needs {0} t of Tritium, the carrier has {1} t (depot and hold).",needed,available))
            +" "+TerminalLanguage.Tr("Закажите тритий: вкладка ЗАКАЗЫ терминала (F10) или /carrier order Tritium <тонн> <надбавка%>, затем /carrier order go (нужен работающий бар или Secure Warehouse на носителе).",
                "Order Tritium: the ORDERS tab of the terminal (F10) or /carrier order Tritium <tonnes> <premium%>, then /carrier order go (a running bar or Secure Warehouse on the carrier is needed).");

    /// <summary>Why no route reaches the commander's system, by the planner's failure code.</summary>
    internal static string NoRouteText(string? failure)=>failure switch
    {
        "catalog_loading"=>TerminalLanguage.Tr("Ваша система дальше 500 св. лет, а каталог систем ещё загружается: повторите через минуту.",
            "Your system is more than 500 ly away and the system catalogue is still loading: try again in a minute."),
        "unknown_destination"=>TerminalLanguage.Tr("Ваша система дальше 500 св. лет и её нет в каталоге маршрутов: маршрут не проложить. Подлетите ближе к обитаемым системам.",
            "Your system is more than 500 ly away and is not in the route catalogue, so no route can be plotted. Fly closer to populated systems."),
        "no_anchor"=>TerminalLanguage.Tr("Ваша система дальше 500 св. лет, и в ней нет известной стоянки для носителя: маршрут не проложить.",
            "Your system is more than 500 ly away and has no known parking place for a carrier, so no route can be plotted."),
        "permit"=>TerminalLanguage.Tr("В вашу систему нужен допуск.","Your system needs a permit."),
        "budget"=>TerminalLanguage.Tr("Ваша система дальше 500 св. лет, и поиск маршрута не уложился в лимит: подлетите ближе и повторите.",
            "Your system is more than 500 ly away and the route search ran out of its budget: fly closer and retry."),
        "too_long"=>TerminalLanguage.Tr("Ваша система дальше 500 св. лет, а маршрут к ней длиннее допустимого.",
            "Your system is more than 500 ly away and the route to it is longer than a carrier route can be."),
        "unknown_start"=>TerminalLanguage.Tr("Положение носителя неизвестно: маршрут не проложить.","The carrier's position is not known, so no route can be plotted."),
        _=>TerminalLanguage.Tr("Ваша система дальше 500 св. лет, и маршрут из прыжков до 500 св. лет до неё не найден.",
            "Your system is more than 500 ly away and no route of jumps within 500 ly reaches it."),
    };

    /// <summary>The reply lines of a call that started (or keeps) a route: where, jumps, light years, Tritium, next departure, ETA, the arrival rule, the way back.</summary>
    internal static List<string> RouteLines(CallRouteInfo route,bool started,bool support,long now)
    {
        var lines=new List<string>
        {
            started
                ?TerminalLanguage.Tr("Ваша система дальше 500 св. лет: проложен и запущен маршрут в {0}: {1} прыжков, {2} св. лет, тритий {3} т.",
                    "Your system is more than 500 ly away: a route to {0} is plotted and started: {1} jumps, {2} ly, Tritium {3} t.",
                    route.DestinationName,route.Hops,route.TotalLy.ToString("0.#",CultureInfo.InvariantCulture),route.Tritium)
                :TerminalLanguage.Tr("Носитель уже идёт к вам маршрутом в {0}: прыжок {1} из {2}.","The carrier is already on its route to you in {0}: jump {1} of {2}.",
                    route.DestinationName,route.Current,route.Hops),
        };
        if(route.NextDepartureUnix is {} next)lines.Add(TerminalLanguage.Tr("Следующий прыжок: {0}.","Next jump: {0}.",Departs(next,now)));
        if(route.EtaUnix is {} eta)lines.Add(TerminalLanguage.Tr("Прибытие к вам: {0}.","Arrival at your system: {0}.",Utc(eta)));
        lines.Add(support
            ?TerminalLanguage.Tr("Последний прыжок как поддержка: за 3 минуты до вылета, если вы летите в той системе, точка прибытия переносится в 5-7 км от вашей последней позиции.",
                "The final jump is a support jump: 3 minutes before its departure, if you are flying in that system, the arrival point moves to 5-7 km from your latest reported position.")
            :TerminalLanguage.Tr("Последний прыжок как вызов: за 3 минуты до вылета, если вы летите в той системе, точка прибытия переносится в 15-30 км от вашей последней позиции.",
                "The final jump is a call: 3 minutes before its departure, if you are flying in that system, the arrival point moves to 15-30 km from your latest reported position."));
        if(route.ReturnShort)lines.Add(TerminalLanguage.Tr("Внимание: трития не хватит на обратный путь.","Warning: the Tritium will not cover the way back."));
        if(started)lines.Add(TerminalLanguage.Tr("Маршрут виден во вкладке МАРШРУТ; ручной прыжок его остановит, вызов в другую систему заменит.",
            "The route shows in the ROUTE tab; a manual jump stops it, a call to another system replaces it."));
        return lines;
    }
}
