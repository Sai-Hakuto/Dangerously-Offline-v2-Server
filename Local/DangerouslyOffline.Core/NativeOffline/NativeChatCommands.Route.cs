using System.Globalization;
using System.Text;

namespace DangerouslyOffline.Core;

/// <summary>
/// POLICY mod (CARRIER-ROUTE.md, CHAT-COMMANDS.md): <c>/carrier route ...</c>, the chat face of <see cref="NativeCarrierRouteService"/> (the same
/// calls the terminal will make). Replies are short plain-English mails with the route subject (an unread route mail is replaced, never piled up).
/// The plotted plan is remembered in memory for <c>go</c> and <c>at</c> (valid 5 minutes, as every plan).
/// </summary>
internal sealed partial class NativeChatCommands
{
    /// <summary>The route service (null: routes are not available on this host).</summary>
    internal NativeCarrierRouteService? Routes{get;init;}
    /// <summary>The plan the last <c>/carrier route &lt;system&gt;</c> showed (in memory; calls are serialized).</summary>
    private string? shownPlan;
    /// <summary>POLICY: the plotted plan's hop list in the mail is cut to the first 20 and the last 5 hops beyond 30.</summary>
    internal const int ListedHops=30;

    private (string,string,string) CarrierRoute(AccountState account,string[] rest,long now)
    {
        const string Subject=NativeCarrierManagement.RouteMailSubject;
        if(Routes is not {} routes)return (Subject,"Carrier routes are not available on this server.","off");
        try
        {
            switch(rest)
            {
                case [] or ["status"]:return (Subject,RouteStatus(routes.Read(account),now),"status");
                case ["go" or "start"] or ["go" or "start","confirm"]:
                {
                    if(shownPlan is not {} plan)return (Subject,"Plot a route first: /carrier route <system name>.","usage");
                    if(routes.CachedPlanOf(plan) is {ReturnShort:true} risky&&rest.Length==1)return (Subject,NoReturn(risky,"/carrier route go confirm"),"return_fuel_ack_required");
                    var view=routes.Start(account,plan,null,acknowledgeNoReturn:rest.Length==2);shownPlan=null;
                    return (Subject,"Route to "+view.Destination.Name+" started: "+view.Hops.Count+" jumps.\n"+Progress(view,now),"started");
                }
                case ["at",..]:
                {
                    var confirm=rest.Length==4&&rest[3]=="confirm";
                    if(rest.Length!=3&&!confirm||!DateTime.TryParseExact(rest[1]+" "+rest[2],"yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var when))
                        return (Subject,"Usage: /carrier route at YYYY-MM-DD HH:MM (UTC), e.g. /carrier route at "
                            +DateTimeOffset.FromUnixTimeSeconds(now+3600).UtcDateTime.ToString("yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture)+".","usage");
                    var at=new DateTimeOffset(when,TimeSpan.Zero).ToUnixTimeSeconds();
                    CarrierRouteView view;
                    if(routes.Read(account).Route is {Status:"scheduled" or "paused"})view=routes.Schedule(account,at);
                    else if(shownPlan is {} plan)
                    {
                        if(routes.CachedPlanOf(plan) is {ReturnShort:true} risky&&!confirm)
                            return (Subject,NoReturn(risky,"/carrier route at "+rest[1]+" "+rest[2]+" confirm"),"return_fuel_ack_required");
                        view=routes.Start(account,plan,at,acknowledgeNoReturn:confirm);shownPlan=null;
                    }
                    else return (Subject,"Plot a route first: /carrier route <system name>; then /carrier route at YYYY-MM-DD HH:MM.","usage");
                    return (Subject,"Route to "+view.Destination.Name+" ("+view.Hops.Count+" jumps) starts at "+NativeCarrierManagement.Utc(at)+".","scheduled");
                }
                case ["pause"]:
                {
                    var view=routes.Pause(account);
                    return (Subject,view.Pausing?"The carrier's jump to "+view.Hops[view.Current-1].Name+" can no longer be cancelled (the pads are locked); "
                        +"the route pauses when it arrives.":"Route to "+view.Destination.Name+" paused after "+view.Hops.Count(hop=>hop.Status=="done")+" of "
                        +view.Hops.Count+" jumps. Resume it with /carrier route resume.","paused");
                }
                case ["resume"]:
                {
                    var view=routes.Resume(account);
                    return (Subject,view.Status=="running"?"Route to "+view.Destination.Name+" resumed.\n"+Progress(view,now)
                        :RouteStatus(routes.Read(account),now),"resumed");
                }
                case ["cancel"]:
                {
                    var view=routes.Cancel(account);
                    return (Subject,"Route to "+view.Destination.Name+" cancelled after "+view.Hops.Count(hop=>hop.Status=="done")+" of "+view.Hops.Count
                        +" jumps; the carrier stays where it is"+(view.Hops.Any(hop=>hop.Status is "preparing" or "jumping")?" (the jump already under way still arrives).":"."),"cancelled");
                }
                default:return Plot(account,routes,string.Join(' ',rest),now);
            }
        }
        catch(NativeCarrierRouteException error){return (Subject,"Route: "+error.Message,error.Code);}
    }

    private (string,string,string) Plot(AccountState account,NativeCarrierRouteService routes,string name,long now)
    {
        const string Subject=NativeCarrierManagement.RouteMailSubject;
        if(NativeCarrierRouteCatalog.Fold(name).Length<NativeCarrierRouteCatalog.MinimumQuery)return (Subject,"Type at least two letters of the system name.","usage");
        var items=routes.Search(account,name).Items;
        string address;
        // A system address (id64) no catalogue name matches: planned as is (blind jump: a system no source knows is measured by its boxel estimate).
        if(items.Count==0&&ulong.TryParse(name.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var id64)&&id64 is >0 and <=NativeOwnedCarrier.SystemMask)
            address=id64.ToString(CultureInfo.InvariantCulture);
        else
        {
            if(items.Count==0)return (Subject,"No system called \""+Clip(name)+"\" is known locally.","unknown-system");
            var exact=items.Where(item=>NativeCarrierRouteCatalog.Fold(item.Name)==NativeCarrierRouteCatalog.Fold(name)).ToArray();
            if(exact.Length!=1&&items.Count>1)
            {
                var list=new StringBuilder("Several systems match \""+Clip(name)+"\":");
                foreach(var item in items)list.Append("\n- ").Append(item.Name).Append(" (").Append(Ly(item.DistanceLy)).Append(item.PermitLocked?", permit locked)":")");
                return (Subject,list.Append("\nType the full name: /carrier route <system name>.").ToString(),"ambiguous");
            }
            var target=exact.Length==1?exact[0]:items[0];
            if(target.PermitLocked)return (Subject,target.Name+" is permit locked; a carrier cannot jump there.","permit_locked");
            address=target.SystemAddr;
        }
        var plan=routes.Plan(account,address);
        shownPlan=plan.PlanId;
        var text=new StringBuilder();
        text.Append("Route to ").Append(plan.Destination.Name).Append(": ").Append(plan.Jumps).Append(plan.Jumps==1?" jump, ":" jumps, ").Append(Ly(plan.TotalLy)).Append('.');
        text.Append("\nFrom ").Append(plan.Start.Name).Append(':');
        for(var i=0;i<plan.Hops.Count;i++)
        {
            if(plan.Hops.Count>ListedHops&&i==20){text.Append("\n  ... ").Append(plan.Hops.Count-25).Append(" more ...");i=plan.Hops.Count-5;}
            var hop=plan.Hops[i];
            text.Append("\n").Append(hop.N).Append(". ").Append(hop.Name.Length>0?hop.Name:"system "+hop.SystemAddr).Append(" (").Append(Ly(hop.DistanceLy))
                .Append(", ").Append(hop.Tritium).Append(" t)");
        }
        text.Append("\nTritium: ").Append(plan.TritiumNeeded.ToString("#,0",CultureInfo.InvariantCulture)).Append(" t needed, ")
            .Append(plan.TritiumHave.ToString("#,0",CultureInfo.InvariantCulture)).Append(" t aboard");
        if(plan.TritiumTotalHave>plan.TritiumHave)text.Append(", ").Append((plan.TritiumTotalHave-plan.TritiumHave).ToString("#,0",CultureInfo.InvariantCulture))
            .Append(" t more in the carrier's cargo hold (it tops the depot up below 30 %)");
        text.Append(plan.FirstShortHop is {} shortHop?" (refuel before jump "+shortHop+").":".");
        text.Append("\nWay back: ").Append(plan.ReturnTritium.ToString("#,0",CultureInfo.InvariantCulture)).Append(" t");
        text.Append(plan.ReturnShort?". WARNING: the tritium does not cover the trip there and back; starting needs confirm.":" (covered).");
        text.Append("\nArrival if started now: ").Append(NativeCarrierManagement.Utc(Unix(plan.EtaUtc))).Append(" (each jump: about 15 min preparation, 72 s jump, 290 s cooldown).");
        text.Append("\n/carrier route go starts it now; /carrier route at YYYY-MM-DD HH:MM (UTC) schedules it. This plan is valid for 5 minutes.");
        return (Subject,text.ToString(),"planned");
    }

    /// <summary>The owner rule's warning for a plan without tritium for the way back, and the confirming command.</summary>
    private static string NoReturn(CarrierRoutePlan plan,string confirm)
    {
        var needed=plan.TritiumNeeded+plan.ReturnTritium;
        return "WARNING: the carrier's tritium ("+plan.TritiumTotalHave.ToString("#,0",CultureInfo.InvariantCulture)+" t, depot and hold) does not cover the trip to "
            +plan.Destination.Name+" and back ("+needed.ToString("#,0",CultureInfo.InvariantCulture)+" t, "
            +Math.Max(0,needed-plan.TritiumTotalHave).ToString("#,0",CultureInfo.InvariantCulture)+" t short). Type "+confirm+" to start it anyway.";
    }

    private static string RouteStatus(CarrierRouteRead read,long now)
    {
        if(read.Route is not {} route)return "No carrier route. Plot one with /carrier route <system name>.";
        var done=route.Hops.Count(hop=>hop.Status=="done");
        var head="Route to "+route.Destination.Name+": "+route.Status+(route.Pausing?" (pausing on arrival)":"")+", "+done+" of "+route.Hops.Count+" jumps done.";
        var reason=route.StopReason is {} stop?"\nReason: "+NativeCarrierManagement.StopText(stop.Code,stop.Detail):"";
        return route.Status switch
        {
            "running"=>head+"\n"+Progress(route,now),
            "scheduled"=>head+"\nStarts: "+NativeCarrierManagement.Utc(Unix(route.StartUtc))+(route.EtaUtc is {} eta?"; arrival about "+NativeCarrierManagement.Utc(Unix(eta)):"")+".",
            "paused"=>head+reason+"\nResume with /carrier route resume, or move the start with /carrier route at YYYY-MM-DD HH:MM.",
            _=>head+reason,
        };
    }

    private static string Progress(CarrierRouteView route,long now)
    {
        var current=route.Hops.FirstOrDefault(hop=>hop.Status is "preparing" or "jumping");
        var line=current is not null
            ?"Jump "+current.N+" of "+route.Hops.Count+" to "+current.Name+": "+current.Status+(route.NextDepartureUtc is {} departure?", departure "+When(Unix(departure),now):"")+"."
            :route.NextDepartureUtc is {} next?"Next departure about "+When(Unix(next),now)+".":"Waiting for the carrier.";
        return line+(route.EtaUtc is {} eta?"\nArrival about "+NativeCarrierManagement.Utc(Unix(eta))+".":"")
            +"\nTritium for the rest: "+route.TritiumNeededLeft.ToString("#,0",CultureInfo.InvariantCulture)+" t.";
    }

    private static long Unix(string iso)=>DateTimeOffset.ParseExact(iso,"yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal).ToUnixTimeSeconds();
    private static string Ly(double ly)=>ly.ToString(ly>=100?"#,0":"0.#",CultureInfo.InvariantCulture)+" ly";
}
