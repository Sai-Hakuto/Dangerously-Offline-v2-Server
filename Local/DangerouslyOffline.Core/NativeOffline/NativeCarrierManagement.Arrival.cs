using System.Globalization;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The arrival point the owner chose for a jump sent from the terminal (owner request 2026-11-13; TERMINAL-API.md 11.7): a body, a station (near its parent
/// body), a surface port or settlement (above it, at the body floor) or the nav beacon. Persisted with the scheduled jump (<see cref="NativeCarrierJump.ArrivalPoint"/>)
/// and with a route for its final stop (<see cref="NativeCarrierRoute.Arrival"/>); absent in older saves (today's default arrival).
/// </summary>
public sealed class NativeCarrierArrivalPoint
{
    internal static readonly string[] Kinds=["body","station","surface","beacon"];
    /// <summary>body | station (orbital: near its parent body) | surface (a surface port or settlement: above it) | beacon.</summary>
    public string Kind{get;set;}="";
    /// <summary>The body index (body, station's parent, surface site's body); 0 for the beacon.</summary>
    public uint Body{get;set;}
    /// <summary>The market id of a station or surface site; 0 otherwise.</summary>
    public ulong Market{get;set;}
    /// <summary>The point's display name when it was chosen (body, station or settlement name; "Nav beacon").</summary>
    public string Name{get;set;}="";
    internal string Id=>Kind switch{"body"=>"body:"+Body.ToString(CultureInfo.InvariantCulture),"beacon"=>"beacon",_=>Kind+":"+Market.ToString(CultureInfo.InvariantCulture)};
    internal bool Valid()=>Kinds.Contains(Kind)&&Name is {Length:>0 and <=NativeCarrierRoute.MaximumText}&&(Kind is "station" or "surface")==(Market!=0)&&(Kind!="beacon"||Body==0);
}

/// <summary>One arrival point of a system's listing: <paramref name="Category"/> bodies | stations | beacon | settlements; <paramref name="BodyName"/> the body it is at
/// or above; <paramref name="Inferred"/>: a surface site whose latitude/longitude is a fallback (then the carrier goes near its body, not above it).</summary>
internal sealed record CarrierArrivalOption(string Id,string Category,NativeCarrierArrivalPoint Point,string? BodyName,bool Inferred);

internal sealed partial class NativeCarrierManagement
{
    /// <summary>Fallback codes of an arrival pick (<see cref="NativeCarrierJump.ArrivalFallback"/>): the point was used but moved out from a star, or the default
    /// arrival was used because the point could not be (no body radius known, no nav beacon, too close to a star, no longer listed).</summary>
    /// <summary>The English prefixes of names made up for points the data does not name (stored as is, for mails and logs; the terminal translates them,
    /// TerminalApi.ArrivalName).</summary>
    internal const string BodyFallback="Body ",StationFallback="Station ",SettlementFallback="Settlement on ",PortFallback="Port on ";
    internal const string ArrivalMoved="moved",ArrivalNoRadius="no-radius",ArrivalNoBeacon="no-beacon",ArrivalStar="star-clearance",ArrivalUnknown="unknown-point";

    /// <summary>
    /// The arrival points of <paramref name="system"/> from KNOWN server data only (POLICY, owner 2026-11-13): bodies with a radius (the body-site sidecar, the
    /// commander's own scans, the galaxy body pack's planets; never body 0, never a star), orbital stations (their parent body from the sidecar), surface ports and
    /// settlements served in the system (sidecar placements; never secret or withheld ones) and the nav beacon when the system has one. Empty without data.
    /// </summary>
    internal IReadOnlyList<CarrierArrivalOption> ArrivalPoints(AccountState account,ulong system)
    {
        var (sites,listed)=ArrivalFacts(system);
        string BodyName(uint index)=>listed.FirstOrDefault(b=>b.BodyId==index)?.BodyName is {Length:>0} name?name
            :sites?.Sites.Values.FirstOrDefault(s=>s.BodyId==index)?.BodyName is {Length:>0} sidecar?sidecar:BodyFallback+index.ToString(CultureInfo.InvariantCulture);
        var options=new List<CarrierArrivalOption>();
        foreach(var index in ArrivalBodies(account,system,sites,listed))
        {
            var name=Clip(BodyName(index));
            options.Add(new("body:"+index.ToString(CultureInfo.InvariantCulture),"bodies",new(){Kind="body",Body=index,Name=name},name,false));
        }
        SystemEconomy? economy=null;
        try{economy=pack()?.GetSystem(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        string MarketName(ulong market)=>economy?.Market(market)?.Name is {Length:>0} name?name:StationFallback+market.ToString(CultureInfo.InvariantCulture);
        foreach(var (market,parent) in (sites?.Orbital??new Dictionary<ulong,OrbitalBody>()).OrderBy(pair=>pair.Value.BodyId).ThenBy(pair=>pair.Key))
        {
            if(sites!.Sites.ContainsKey(market)||economy?.Market(market) is {IsFleetCarrier:true})continue;
            var name=Clip(MarketName(market));
            // A station's own frame (fallback-key rule, SystemBodySites.StationFrames): the arrival is posed next to the station itself.
            var frameOwn=sites.StationFrames.Contains(parent.BodyId);
            options.Add(new("station:"+market.ToString(CultureInfo.InvariantCulture),"stations",new(){Kind="station",Body=parent.BodyId,Market=market,Name=name},
                frameOwn?name:Clip(BodyName(parent.BodyId)),false));
        }
        foreach(var (market,site) in (sites?.Sites??new Dictionary<ulong,BodySite>()).OrderBy(pair=>pair.Value.BodyId).ThenBy(pair=>pair.Key))
        {
            if(site.Secret||!(site.Radius>0&&double.IsFinite(site.Radius)))continue;
            var row=economy?.Market(market);
            var settlement=row is null||row.Type.Contains("Settlement",StringComparison.OrdinalIgnoreCase)||!row.Type.Contains("Planetary",StringComparison.OrdinalIgnoreCase);
            var bodyName=site.BodyName is {Length:>0} named?named:BodyName(site.BodyId);
            var name=Clip(row?.Name is {Length:>0} marketName?marketName:(settlement?SettlementFallback:PortFallback)+bodyName);   // a site the pack does not name: by its body
            options.Add(new("surface:"+market.ToString(CultureInfo.InvariantCulture),settlement?"settlements":"stations",
                new(){Kind="surface",Body=site.BodyId,Market=market,Name=name},Clip(bodyName),site.Inferred));
        }
        if(Beacon(0,system,sites,null) is not null)options.Add(new("beacon","beacon",new(){Kind="beacon",Name="Nav beacon"},null,false));
        return options;
        static string Clip(string text)=>text.Length<=NativeCarrierRoute.MaximumText?text:text[..NativeCarrierRoute.MaximumText];
    }

    /// <summary>The arrival point <paramref name="id"/> of <paramref name="system"/> as listed now, or null (not listed: unknown data or a stale pick).</summary>
    internal NativeCarrierArrivalPoint? ArrivalPoint(AccountState account,ulong system,string? id)
        =>id is {Length:>0}?ArrivalPoints(account,system).FirstOrDefault(option=>option.Id==id)?.Point:null;

    /// <summary>
    /// The pose of an arrival pick, through the same safety rules as every carrier pose: a body (its radius from the sidecar, the commander's scans or the galaxy
    /// pack) or a station's parent body at 2-8 radii in the body's frame, never under the body floor max(1.6 r, r + 3,000 km), clear of its rings
    /// (<see cref="NativeCarrierVendor.ChosenBodyPose"/>); a surface port or settlement: straight above it (the served placement's surface normal,
    /// <see cref="BodySiteCatalog.Pose"/>) at the body floor and clear of the rings, rotation drawn as for a chosen body; the nav beacon: its parking ring
    /// (<see cref="Beacon"/>). Every body-frame pose then keeps the star and body clearances (<see cref="Settle"/>: moved outward in a star frame, refused in a
    /// planet frame). Null with the fallback code when the point cannot be used: the caller takes the default arrival.
    /// <para>INFERENCE (not verified live): a carrier pose is held in the body's non-rotating frame (bodyrot 0) while a settlement turns with the surface, so
    /// "above" holds at the arrival and the carrier may drift off the zenith as the body rotates; it stays at the safe altitude either way.</para>
    /// </summary>
    private ((ulong Body,double[] Position,double[] Rotation) Pose,string? Moved)? ArrivalPose(AccountState account,ulong id,ulong system,NativeCarrierArrivalPoint point,out string fallback)
    {
        fallback=ArrivalUnknown;
        var (sites,listed)=ArrivalFacts(system);
        if(point.Kind=="beacon")
        {
            if(Beacon(id,system,sites,Present(system,id)) is {} ring)return (ring,null);
            fallback=ArrivalNoBeacon;return null;
        }
        var jump=(account.NativeFleetCarrier?.ById(id)?.Jumps??0)+1L;
        var index=point.Body;
        if(index==0){fallback=ArrivalNoRadius;return null;}
        double? ringOuter=sites?.Rings.Where(ring=>ring.Parent==index&&double.IsFinite(ring.Outer)&&ring.Outer>0).Select(ring=>(double?)ring.Outer).Max()
            ??listed.FirstOrDefault(b=>b.BodyId==index)?.Rings?.Select(ring=>ring.OuterRad).Where(o=>o is >0).Max();
        (ulong Body,double[] Position,double[] Rotation) pose;
        BodySite? site=point.Kind=="surface"&&sites?.Sites.TryGetValue(point.Market,out var found)==true?found:null;
        if(point.Kind=="surface"&&site is {Inferred:false} above&&above.Radius>0&&double.IsFinite(above.Radius))
        {
            var (x,y,z,_,_,_)=BodySiteFields.Pose(above);
            var length=Math.Sqrt(x*x+y*y+z*z);
            if(!(length>0)){fallback=ArrivalNoRadius;return null;}
            var altitude=NativeCarrierVendor.RadiusFloor(above.Radius);
            if(ringOuter is {} outer&&double.IsFinite(outer)&&outer>0)altitude=Math.Max(altitude,outer+Math.Max(0.1*outer,NativeCarrierVendor.BodyDistanceMin));
            var (_,_,rotation,_)=NativeCarrierVendor.ChosenBodyPose(id,jump,system,above.BodyId,above.Radius,ringOuter);
            pose=(NativeCarrierVendor.BodyAddress(system,above.BodyId),[Math.Round(x/length*altitude,1),Math.Round(y/length*altitude,1),Math.Round(z/length*altitude,1)],rotation);
        }
        else
        {
            // a body, a station's parent body, an inferred surface site's body: near the body (no zenith claimed for an inferred placement)
            var radius=ArrivalRadius(account,system,sites,listed,point.Kind=="surface"&&site is not null?site.BodyId:index);
            if(radius is not {} r){fallback=ArrivalNoRadius;return null;}
            var (address,position,rotation,_)=NativeCarrierVendor.ChosenBodyPose(id,jump,system,point.Kind=="surface"&&site is not null?site.BodyId:index,r,ringOuter);
            pose=(address,position,rotation);
        }
        if(Settle(system,pose,sites) is not {} settled){fallback=ArrivalStar;return null;}
        return (settled,settled.Position.SequenceEqual(pose.Position)?null:ArrivalMoved);
    }

    /// <summary>A body's radius for an arrival pick: the sidecar, else the commander's scan or the catalogue (a planet), else the galaxy pack (a planet).</summary>
    private double? ArrivalRadius(AccountState account,ulong system,SystemBodySites? sites,IReadOnlyList<Galaxy.GalaxyBody> listed,uint index)
    {
        if(KnownRadii(sites).TryGetValue(index,out var known))return known.Radius;
        if(CarrierBodyKnowledge.Find(sites,account.NativeExploration,BodyCatalog,system,index) is {Kind:NativeBodyKind.Planet,Radius:{} scanned})return scanned;
        return listed.FirstOrDefault(b=>b.BodyId==index&&b.BodyType=="Planet")?.Radius is {} packed&&double.IsFinite(packed)&&packed>0?packed:null;
    }

    /// <summary>The bodies an arrival may be picked at: radius known (<see cref="ArrivalRadius"/>), never body 0 or a star; in body order.</summary>
    private IEnumerable<uint> ArrivalBodies(AccountState account,ulong system,SystemBodySites? sites,IReadOnlyList<Galaxy.GalaxyBody> listed)
    {
        var stars=new HashSet<uint>(listed.Where(IsStarBody).Select(b=>b.BodyId));
        if(sites?.MainStar is {} main)stars.Add(main);
        var candidates=new SortedSet<uint>(KnownRadii(sites).Keys);
        foreach(var body in listed.Where(b=>b.BodyType=="Planet"&&b.Radius is >0))candidates.Add(body.BodyId);
        foreach(var physics in account.NativeExploration?.Systems.FirstOrDefault(value=>value.SystemAddress==system)?.Physics??[])
            if(physics.Kind==NativeBodyKind.Planet)candidates.Add((uint)(physics.BodyAddress>>55));
        // A station's own frame (fallback-key rule) is the station, not a body of its own.
        foreach(var index in candidates)
            if(index!=0&&!stars.Contains(index)&&sites?.StationFrames.Contains(index)!=true&&CarrierBodyKnowledge.Find(sites,account.NativeExploration,BodyCatalog,system,index) is not {Kind:NativeBodyKind.Star}
                &&ArrivalRadius(account,system,sites,listed,index) is not null)
                yield return index;
    }

    private (SystemBodySites? Sites,IReadOnlyList<Galaxy.GalaxyBody> Listed) ArrivalFacts(ulong system)
    {
        SystemBodySites? sites=null;IReadOnlyList<Galaxy.GalaxyBody> listed=[];
        try{sites=bodies(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        try{listed=GalaxyBodies?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        return (sites,listed);
    }

    /// <summary>The countdown-news text of an arrival pick (English, as <see cref="ArriveText"/>).</summary>
    private static string ArrivalText(NativeCarrierArrivalPoint point,string? fallback,string defaultText)=>fallback switch
    {
        null=>point.Kind switch{"surface"=>"above "+point.Name+", at a safe altitude","beacon"=>"at its parking ring by the nav beacon","station"=>"near "+point.Name+" (by its parent body)",_=>"near "+point.Name},
        ArrivalMoved=>(point.Kind=="surface"?"above "+point.Name:"near "+point.Name)+", moved out to keep clear of the star",
        _=>defaultText+" (the chosen point "+point.Name+" could not be used: "+fallback+")",
    };

    /// <summary>
    /// The terminal's manual jump (POST carrier/jump, TERMINAL-API.md 11.7): the owner's jump request with the game panel's rules (<see cref="Schedule"/>: lockdown,
    /// cooldown, taxi hold, permit, range, tritium, servable destination; a jump scheduled before is replaced), with an optional arrival point; within the carrier's
    /// own system only with a point. Stops an active route (manual_jump), as the game panel does. Refusals throw <see cref="NativeDataException"/> before any change.
    /// </summary>
    internal NativeCarrierJump TerminalJump(AccountState account,ulong system,NativeCarrierArrivalPoint? point)
    {
        var now=clock();
        if(account.NativeFleetCarrier?.Carrier is not {} carrier)throw Refuse(404,"You do not own a fleet carrier.","no-carrier",TerminalJumpRoute);
        var query=new Dictionary<string,string>{["fleetCarrierId"]=Number(carrier.Id),["systemAddr"]=Number(system&NativeOwnedCarrier.SystemMask)};
        Schedule(account,carrier,query,now,TerminalJumpRoute,arrival:point);
        RouteInterrupted(account,carrier,now,"manual_jump");
        carrier.Theme=ServedTheme(carrier.Theme);
        return carrier.Jump!;
    }
    internal const string TerminalJumpRoute="terminal/carrier-jump";
}
