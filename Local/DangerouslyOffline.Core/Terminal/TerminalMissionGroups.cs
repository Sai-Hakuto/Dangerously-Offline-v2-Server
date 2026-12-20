using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The Missions tab's groups (owner idea 2026-11-22, test sheet T-124): first the missions whose next action is near the commander, then the rest of
/// the current system, then everything else by time left.
/// <list type="number">
/// <item><c>here</c> «Здесь». On foot on a planet: the next action is on the same body (journal BodyID, else the body name), nearest first by the
/// angle between the commander's last surface coordinates (Touchdown, Liftoff, else the approached settlement) and the target settlement's
/// (journal ApproachSettlement; a settlement never approached has none and comes after the measured ones). In a ship, or on foot inside a
/// station: the next action is at the docked market, on the body the ship is at, or within <see cref="NearLs"/> of the commander. The server cannot
/// see the client's instance, and both distances are measured from the main star (the commander's: the journal DistFromStarLS or the body's catalogue
/// distance; the target's: the offer's), so the test is |target ls - commander ls|, a lower bound of the true separation.</item>
/// <item><c>system</c> «В этой системе»: the rest of the current system, by that same distance (from the star when the commander's is unknown); a
/// system-wide job (massacre, assassination: no market) after those with a distance.</item>
/// <item><c>other</c> «Остальные»: soonest expiry first; no expiry last.</item>
/// </list>
/// A mission with less than <see cref="UrgentSeconds"/> left is <c>urgent</c> in every group (a failed one and a server-assigned entry, whose clock is
/// its own, are not). Pure and total: it runs in the terminal read and inside the store's event diff (a throw there would drop the commit's events),
/// so every catalogue call is guarded and the result falls back to <c>other</c>.
/// </summary>
internal static class TerminalMissionGroups
{
    internal const double NearLs=1_000;
    internal const long UrgentSeconds=3_600;
    internal const string Here="here",InSystem="system",Other="other";
    internal static readonly IReadOnlyList<string> Order=[Here,InSystem,Other];

    /// <summary>Where the commander is. <see cref="Source"/>: "journal" (the last journal place of this system), "save" (system, dock and on-foot state
    /// only) or "none" (no save).</summary>
    internal sealed record Where(ulong System,bool OnFoot,bool OnPlanet,uint? Body,string? BodyName,double? DistanceLs,double? Latitude,double? Longitude,
        ulong Market,string Source);
    /// <summary>Where a mission's next action is.</summary>
    internal sealed record Target(ulong System,ulong Market,double? DistanceLs,uint? Body,string? BodyName,double? Latitude,double? Longitude);
    /// <summary>A mission's place in the list: its group, the sort key inside it (lower first; null last) and the urgent mark.</summary>
    internal sealed record Placement(string Group,double? SortKey,bool Urgent);

    internal static readonly Where Nowhere=new(0,false,false,null,null,null,null,null,0,"none");

    // ---------------------------------------------------------------- the commander

    /// <summary>The commander's place from the save (system, docked market, on foot) and, for the current system, the last journal place.</summary>
    internal static Where Of(AccountState account,NativeCommanderPlaces? places,ITerminalNames? names)
    {
        try
        {
            if(account.NativeSave is not {} save||save.Profile.CurrentSystem==0)return Nowhere;
            var system=save.Profile.CurrentSystem;
            var ship=save.Snapshot.Vessels.FirstOrDefault(vessel=>vessel.Id==save.Snapshot.CurrentVesselId);
            var onFoot=save.OnFoot is not null;
            // On foot after a taxi ride the commander walks at another market; else he is where the ship is docked.
            var market=save.OnFoot?.MarketId??ship?.MarketLocation?.MarketId??0;
            var journal=places?.Of(account.NativeUserId) is {} known&&known.System==system?known:null;
            if(journal is not null)
            {
                // The save's dock and on-foot state are authoritative (server routes); the journal gives the body, distance and coordinates.
                var planet=journal.OnPlanet||onFoot&&market==0&&journal.Body is not null;
                return new Where(system,onFoot,onFoot&&planet,journal.Body,journal.BodyName,
                    journal.DistanceLs??MarketDistance(names,system,market),journal.Latitude,journal.Longitude,market!=0?market:journal.Market,"journal");
            }
            // No journal place: the ship's uploaded location names a body (bits 55+), stale between launch uploads.
            uint? body=ship is not null&&(ship.Location.Address&Economy.FactionIdentity.SystemMask)==system&&ship.Location.Address>>55 is var index and >0 and <=511?(uint)index:null;
            return new Where(system,onFoot,onFoot&&market==0&&body is not null,body,null,MarketDistance(names,system,market),null,null,market,"save");
        }
        catch(Exception error)when(error is not OutOfMemoryException){return Nowhere;}
    }
    private static double? MarketDistance(ITerminalNames? names,ulong system,ulong market)
    {
        if(names is null||market==0)return null;
        try{return names.MarketDistanceLs(system,market) is {} ls&&double.IsFinite(ls)&&ls>0?ls:null;}
        catch(Exception error)when(error is not OutOfMemoryException){return null;}
    }

    // ---------------------------------------------------------------- the mission

    /// <summary>Where the mission's next action is: the hand-in place once only the hand-in is left, the giver's depot for a pickup, the drop depot for a
    /// delivery, the current stop of a sightseeing trip, else the destination (the giver when the offer has none).</summary>
    internal static Target TargetOf(NativeMission mission,TerminalMissionGuide.Guide guide,NativeCommanderPlaces? places=null,uint user=0,ITerminalNames? names=null)
    {
        var offer=mission.Offer;var family=NativeMissionFamilies.Find(offer.Family);
        (ulong Market,ulong System) at;
        switch(guide.Current)
        {
            case TerminalMissionGuide.StepId.HandIn:at=Safe(()=>family?.HandInPlace(mission))??(offer.GiverMarket,offer.GiverSystem);break;
            case TerminalMissionGuide.StepId.Pickup:at=(offer.GiverMarket,offer.GiverSystem);break;
            case TerminalMissionGuide.StepId.Deliver:
                at=family is INativeCargoDepotFamily depot?Safe(()=>(ValueTuple<ulong,ulong>?)depot.DepotDropOff(mission))??(offer.DestinationMarket,offer.DestinationSystem)
                    :(offer.DestinationMarket,offer.DestinationSystem);
                break;
            default:
                if(offer.Stops is {Count:>0} stops&&family is NativeSightseeingFamily)
                {
                    var stop=stops[Math.Clamp(mission.Stop,0,stops.Count-1)];
                    return new Target(stop.System,0,null,null,null,null,null);
                }
                if(offer.DestinationSystem==0)return Place(offer,offer.GiverMarket,offer.GiverSystem,places,user,names);
                return Place(offer,offer.DestinationMarket,offer.DestinationSystem,places,user,names);
        }
        if(at.Market==0)at=at.System!=0?at:(offer.GiverMarket,offer.GiverSystem);
        return Place(offer,at.Market,at.System,places,user,names);
    }
    /// <summary>One of the offer's markets with its system, distance and body (the offer's own fields; an approached settlement's coordinates).</summary>
    private static Target Place(NativeMissionOffer offer,ulong market,ulong system,NativeCommanderPlaces? places,uint user,ITerminalNames? names)
    {
        double? ls=null;uint? body=null;string? bodyName=null;
        if(market!=0&&market==offer.DestinationMarket){system=offer.DestinationSystem;ls=offer.DestinationDistance;}
        else if(market!=0&&market==offer.GiverMarket){system=offer.GiverSystem;ls=offer.GiverMarketDistance;}
        else if(market!=0&&market==offer.AltMarket){system=offer.AltSystem;ls=offer.AltDistance;}
        else if(system==0)system=offer.DestinationSystem!=0?offer.DestinationSystem:offer.GiverSystem;
        // The on-foot settlement families name the target settlement's body (the GOTO_PLANET record).
        if(market!=0&&market==offer.DestinationMarket&&(offer.SettlementBodyId>0||offer.SettlementBody.Length>0))
        {body=offer.SettlementBodyId>0?offer.SettlementBodyId:null;bodyName=offer.SettlementBody.Length>0?offer.SettlementBody:null;}
        if(ls is not {} known||!double.IsFinite(known)||known<=0)ls=market==0?null:MarketDistance(names,system,market);
        double? lat=null,lon=null;
        if(places?.SettlementOf(user,market) is {} site&&site.System==system)
        {
            lat=site.Latitude;lon=site.Longitude;body??=site.Body;
            if(bodyName is null&&site.BodyName.Length>0)bodyName=site.BodyName;
        }
        return new Target(system,market,ls,body,bodyName,lat,lon);
    }

    // ---------------------------------------------------------------- the grouping

    /// <summary>The group, sort key and urgent mark of one mission for the commander at <paramref name="where"/>. Never throws.</summary>
    internal static Placement Place(NativeMission mission,TerminalMissionGuide.Guide guide,Where where,long now,NativeCommanderPlaces? places=null,uint user=0,
        ITerminalNames? names=null)
    {
        long? expiry=null;
        try{expiry=ExpiryOf(mission);}
        catch(Exception error)when(error is not OutOfMemoryException){}
        var urgent=guide.Status!="failed"&&mission.ServerAssigned is null&&expiry is >0 and var at&&at-now<UrgentSeconds;
        try{return Group(TargetOf(mission,guide,places,user,names),where,expiry,urgent);}
        catch(Exception error)when(error is not OutOfMemoryException){return new Placement(Other,expiry is >0?expiry:null,urgent);}
    }
    /// <summary>The expiry the mission item shows (the family's own, else the offer's).</summary>
    internal static long? ExpiryOf(NativeMission mission)
    {
        var family=NativeMissionFamilies.Find(mission.Offer.Family);
        try{return family is null?mission.Offer.Expiry:family.ExpiryOf(mission);}
        catch(Exception error)when(error is not OutOfMemoryException){return mission.Offer.Expiry;}
    }

    internal static Placement Group(Target target,Where where,long? expiry,bool urgent)
    {
        var other=new Placement(Other,expiry is >0?expiry:null,urgent);
        if(where.System==0||target.System!=where.System)return other;
        double? gap=target.DistanceLs is {} to&&where.DistanceLs is {} from?Math.Abs(to-from):null;
        var fromStar=target.DistanceLs;
        if(where.OnFoot&&where.OnPlanet)
        {
            var sameBody=SameBody(target,where);
            if(sameBody)return new Placement(Here,Angle(target,where),urgent);
            return new Placement(InSystem,gap??fromStar,urgent);
        }
        if(where.Market!=0&&target.Market==where.Market)return new Placement(Here,0,urgent);
        if(where.Body is not null&&SameBody(target,where))return new Placement(Here,gap??0,urgent);
        if(gap is {} near&&near<=NearLs)return new Placement(Here,near,urgent);
        return new Placement(InSystem,gap??fromStar,urgent);
    }
    /// <summary>The same body by index or by name (names are unique in a system; the offer's index is not proven to be the client frame's in every
    /// system, ClientBodyMap remaps site bodies).</summary>
    private static bool SameBody(Target target,Where where)=>
        target.Body is {} a&&where.Body is {} b&&a==b
        ||target.BodyName is {Length:>0} x&&where.BodyName is {Length:>0} y&&string.Equals(x.Trim(),y.Trim(),StringComparison.OrdinalIgnoreCase);
    /// <summary>The central angle (radians) between the commander's and the target's surface coordinates; null when either is unknown. On one body the
    /// angle orders the targets as the surface distance does.</summary>
    internal static double? Angle(Target target,Where where)
    {
        if(target.Latitude is not {} la1||target.Longitude is not {} lo1||where.Latitude is not {} la2||where.Longitude is not {} lo2)return null;
        double R(double degrees)=>degrees*Math.PI/180;
        var h=Math.Pow(Math.Sin(R(la2-la1)/2),2)+Math.Cos(R(la1))*Math.Cos(R(la2))*Math.Pow(Math.Sin(R(lo2-lo1)/2),2);
        return 2*Math.Asin(Math.Min(1,Math.Sqrt(Math.Max(0,h))));
    }

    /// <summary>The list order: group (here, system, other), then the sort key (null last), then the accept order.</summary>
    internal static IReadOnlyList<(NativeMission Mission,TerminalMissionGuide.Guide Guide,Placement Placement)> Sort(
        IEnumerable<(NativeMission Mission,TerminalMissionGuide.Guide Guide,Placement Placement)> missions)=>
        missions.Select((item,index)=>(item,index))
            .OrderBy(pair=>Rank(pair.item.Placement.Group)).ThenBy(pair=>pair.item.Placement.SortKey is null?1:0).ThenBy(pair=>pair.item.Placement.SortKey??0)
            .ThenBy(pair=>pair.index).Select(pair=>pair.item).ToArray();
    internal static int Rank(string group)=>group switch{Here=>0,InSystem=>1,_=>2};

    // ---------------------------------------------------------------- texts

    /// <summary>The group's label in the request's language.</summary>
    internal static string Label(string group)=>group switch
    {
        Here=>Tr("ЗДЕСЬ","HERE"),InSystem=>Tr("В ЭТОЙ СИСТЕМЕ","IN THIS SYSTEM"),_=>Tr("ОСТАЛЬНЫЕ","ELSEWHERE"),
    };
    /// <summary>What the group means and how precise it is, for the commander at <paramref name="where"/>.</summary>
    internal static string Hint(string group,Where where)=>group switch
    {
        Here when where.OnFoot&&where.OnPlanet=>where.BodyName is {Length:>0} body
            ?Tr("Цель на том же теле, что и вы ({0}); ближние первыми.","The target is on the same body as you ({0}); nearest first.",body)
            :Tr("Цель на том же теле, что и вы; ближние первыми.","The target is on the same body as you; nearest first."),
        Here when where.DistanceLs is null=>Tr("Цель там, где вы пристыкованы, или на том же теле.","The target is where you are docked or on the same body."),
        Here=>Tr("Цель не дальше 1 000 св. с от вас (по расстоянию от звезды).","The target is within 1,000 ls of you (by distance from the star)."),
        InSystem=>where.DistanceLs is null?Tr("Ближние к звезде первыми.","Nearest to the star first."):Tr("Ближние к вам первыми.","Nearest to you first."),
        _=>Tr("Сначала те, у которых меньше всего времени.","Soonest deadline first."),
    };

    /// <summary>The mission item's additive fields (API-CONTRACT section 4: an older add-on ignores them).</summary>
    internal static void Annotate(JsonObject item,Placement placement)
    {
        item["group"]=placement.Group;
        item["sortKey"]=placement.SortKey is {} key?Math.Round(key,6):null;
        item["urgent"]=placement.Urgent;
    }
    /// <summary>The missions read's <c>groups</c>: every group that has a mission, in order, with its label, hint and count.</summary>
    internal static JsonArray Groups(IEnumerable<Placement> placements,Where where)
    {
        var counts=placements.GroupBy(value=>value.Group).ToDictionary(group=>group.Key,group=>group.Count());
        return new JsonArray(Order.Where(counts.ContainsKey).Select(group=>(JsonNode)new JsonObject
            {["id"]=group,["label"]=Label(group),["hint"]=Hint(group,where),["count"]=counts[group]}).ToArray());
    }
    /// <summary>The missions read's <c>position</c>: what the grouping knew about the commander.</summary>
    internal static JsonObject Position(Where where)=>new()
    {
        ["source"]=where.Source,["onFoot"]=where.OnFoot,["onPlanet"]=where.OnPlanet,["body"]=where.BodyName,
        ["distanceLs"]=where.DistanceLs is {} ls?Math.Round(ls,1):null,["docked"]=where.Market!=0,
    };

    private static T? Safe<T>(Func<T?> read) where T:struct
    {
        try{return read();}
        catch(Exception error)when(error is not OutOfMemoryException){return null;}
    }
}
