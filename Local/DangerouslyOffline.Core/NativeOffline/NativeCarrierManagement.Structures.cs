using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// A dockable structure whose place the server knows (owner request 2026-11-16: "docked at the colonisation ship, the carrier should arrive next to it, so hauling
/// is short"): its market, frame (a body address of the system; body 0 = the system address), position, kind, the arrival text and the extra points of the
/// structure the arrival keeps clear of (the colonisation beacon object of a megaship hub).
/// <para>Only colonisation hubs qualify today (<see cref="NativeColonisationServices.Sites"/>): orbital stations have no server-side position (the client places
/// them on their orbit, <see cref="NativeCarrierManagement.SupportLocalMargin"/>), and the space-sites installations do not dock.</para>
/// </summary>
internal sealed record CarrierStructure(ulong Market,ulong Body,double[] Position,string Kind,string Where,IReadOnlyList<double[]> Keep);

internal sealed partial class NativeCarrierManagement
{
    /// <summary>The structure kind and pose source of a colonisation hub (megaship or construction depot).</summary>
    internal const string ColonyHubKind="colony-hub";
    /// <summary>Where texts of a colonisation hub pose (<see cref="SummonPlace.Where"/>, the jump's Arrive; the news and chat translate them).</summary>
    internal const string NextToColonyShip="next to the colonisation ship",NextToColonyDepot="next to the colony construction site",NextToColonyPort="next to the colony port";
    /// <summary>
    /// POLICY: the arrival band from the hub's centre. The arrival line runs straight away from the hub, so its closest point to the hub is the arrival point
    /// itself, which must keep <see cref="SupportStructureClearance"/> (15 km, the code's only structure rule): 16-20 km, short hauling and clear of the hub.
    /// </summary>
    internal const double HubOffsetMin=16_000,HubOffsetMax=20_000;
    /// <summary>
    /// POLICY: a flying commander this close to a colonisation hub (same frame) gets the hub pose instead of the pose next to the ship: the summon puts the
    /// carrier 15-30 km from the commander with no structure check (<see cref="NativeCarrierVendor.AnchorOffsetMax"/> + <see cref="SupportStructureClearance"/>
    /// = 45 km could land it on the hub).
    /// </summary>
    internal const double HubNearDistance=50_000;

    /// <summary>The dockable structures of a system whose place the server knows, for the account (host: the commander's colonisation hubs). Null: none.</summary>
    internal Func<AccountState,ulong,IReadOnlyList<CarrierStructure>>? Structures{get;set;}

    /// <summary>
    /// The hub pose of a call when the commander is DOCKED (current ship docked, not on foot) in <paramref name="system"/> at a structure of known place
    /// (<see cref="Structures"/>): <see cref="StructurePlace"/>. Null otherwise, or when no arrival point keeps every clearance (the caller keeps today's behaviour).
    /// </summary>
    internal SummonPlace? DockedStructurePlace(AccountState account,ulong id,ulong system)
    {
        if(account.NativeSave is not {OnFoot:null} save||save.Profile.CurrentSystem!=system)return null;
        if(save.Snapshot.Vessels.FirstOrDefault(ship=>ship.Id==save.Snapshot.CurrentVesselId)?.MarketLocation is not {} docked)return null;
        var all=StructuresOf(account,system);
        return all.FirstOrDefault(structure=>structure.Market==docked.MarketId) is {} at?StructurePlace(id,system,at,all):null;
    }

    /// <summary>
    /// The hub pose of a call when the commander FLIES (current ship undocked, not on foot) in <paramref name="system"/> within <see cref="HubNearDistance"/> of a
    /// colonisation hub in the same frame (positions of different frames are not comparable): the nearest one. The caller checks the position report's age.
    /// </summary>
    internal SummonPlace? NearHubPlace(AccountState account,ulong id,ulong system)
    {
        if(account.NativeSave is not {OnFoot:null} save||save.Profile.CurrentSystem!=system
            ||save.Snapshot.Vessels.FirstOrDefault(ship=>ship.Id==save.Snapshot.CurrentVesselId) is not {MarketLocation:null})return null;
        var frame=save.Snapshot.Location;
        double[] at=[frame.Position.X,frame.Position.Y,frame.Position.Z];
        if(!at.All(double.IsFinite))return null;
        var all=StructuresOf(account,system);
        var near=all.Where(structure=>structure.Kind==ColonyHubKind&&structure.Body==frame.Address)
            .Select(structure=>(Structure:structure,Distance:Distance(structure.Position,at))).Where(pair=>pair.Distance<=HubNearDistance)
            .OrderBy(pair=>pair.Distance).Select(pair=>pair.Structure).FirstOrDefault();
        return near is null?null:StructurePlace(id,system,near,all);
    }

    /// <summary>Docked at a known structure, else flying near a colonisation hub (<see cref="DockedStructurePlace"/>, <see cref="NearHubPlace"/>).</summary>
    private SummonPlace? HubPlace(AccountState account,ulong id,ulong system)=>DockedStructurePlace(account,id,system)??NearHubPlace(account,id,system);

    /// <summary>
    /// What the terminal's call buttons would do about the arrival point now (GET carrier/route call preview): the hub pose's text when the commander is docked
    /// at, or flying near, a structure of known place in the current system; null otherwise (the usual arrival rules).
    /// </summary>
    internal string? HubArrivalPreview(AccountState account)
    {
        if(account.NativeFleetCarrier?.Carrier is not {} carrier||account.NativeSave is not {} save)return null;
        try
        {
            if(DockedStructurePlace(account,carrier.Id,save.Profile.CurrentSystem) is {} docked)return docked.Where;
            // Flying near the hub counts with a fresh report only, as the calls check it (Support; SettleCallPose at the lockdown).
            var age=account.LastSavegameUploadUnix>0?Math.Max(0,clock()-account.LastSavegameUploadUnix):long.MaxValue;
            return age<=SupportSettings.MaxPositionAgeSeconds?NearHubPlace(account,carrier.Id,save.Profile.CurrentSystem)?.Where:null;
        }
        catch(Exception error)when(error is not OutOfMemoryException){return null;}   // a preview never fails the route read
    }

    private IReadOnlyList<CarrierStructure> StructuresOf(AccountState account,ulong system)
    {
        try
        {
            return (Structures?.Invoke(account,system)??[]).Where(structure=>structure.Position is {Length:3}&&structure.Position.All(double.IsFinite)
                &&(structure.Body&NativeOwnedCarrier.SystemMask)==system).ToArray();
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            // An optional refinement: a failing structure source never fails a call, which then keeps its usual arrival.
            OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.hub.structures.failed","The known structures of a system could not be read; the call keeps its usual arrival.",
                new Dictionary<string,string?>{["system"]=Number(system)},error);
            return [];
        }
    }

    /// <summary>
    /// The arrival point next to <paramref name="structure"/>: the first of <see cref="SupportTries"/> hashed offsets of <see cref="HubOffsetMin"/>-<see cref="HubOffsetMax"/>
    /// from its centre in its frame (stable for the carrier and the structure, so a repeat call finds the carrier in place) whose point keeps the frame's star and
    /// body clearances unmoved (<see cref="Settle"/>; the far end of the arrival line too) and whose arrival line (<see cref="SupportApproach"/> outward) keeps
    /// <see cref="SupportStructureClearance"/> from every structure and its extra points (the beacon object), every served space site and every other carrier
    /// in the frame, and <see cref="SupportMarkerClearance"/> from the markers. POLICY: as <see cref="SummonPose"/>, the 1 ls instance spacing of the parking
    /// rings is waived next to the structure; the physical clearances stay. Null when no offset qualifies.
    /// </summary>
    private SummonPlace? StructurePlace(ulong id,ulong system,CarrierStructure structure,IReadOnlyList<CarrierStructure> all)
    {
        SystemBodySites? sites=null;
        try{sites=bodies(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        var frame=structure.Body;
        static bool Usable(double[] at)=>at is {Length:3}&&at.All(double.IsFinite);
        var obstacles=new List<(double[] Position,double Clearance)>();
        foreach(var other in all.Where(other=>other.Body==frame))
        {
            obstacles.Add((other.Position,SupportStructureClearance));
            foreach(var point in other.Keep)if(Usable(point))obstacles.Add((point,SupportStructureClearance));
        }
        IReadOnlyList<(ulong Body,double[] Position)> served=[];
        try{served=ServedObjects?.Invoke(system)??[];}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        foreach(var (body,position) in served)if(body==frame&&Usable(position))obstacles.Add((position,SupportStructureClearance));
        foreach(var (body,position) in Present(system,id))if(body==frame&&Usable(position))obstacles.Add((position,SupportStructureClearance));
        foreach(var marker in NativeCarrierVendor.Markers(system,MarkerSource,sites))
            if(marker.Anchor==frame&&double.IsFinite(marker.X)&&double.IsFinite(marker.Y)&&double.IsFinite(marker.Z))obstacles.Add(([marker.X,marker.Y,marker.Z],SupportMarkerClearance));
        var check=Check(system,frame,sites);
        for(var attempt=0;attempt<SupportTries;attempt++)
        {
            var (offset,rotation)=NativeCarrierVendor.SupportOffset(id,structure.Market,attempt,HubOffsetMin,HubOffsetMax);
            var length=Magnitude(offset);
            if(!(length>0))continue;
            var position=structure.Position.Zip(offset,(a,b)=>Math.Round(a+b,1)).ToArray();
            var far=position.Zip(offset,(a,b)=>a+b/length*SupportApproach).ToArray();
            if(check is {} c&&(!c.Valid(position)||!c.Valid(far)))continue;
            if(obstacles.Any(o=>LineDistance(position,far,o.Position)<o.Clearance))continue;
            return new((frame,position,rotation),ColonyHubKind,structure.Where);
        }
        OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.hub.pose.unsatisfied",
            "No arrival point next to the structure keeps every clearance; the call's usual arrival is used.",
            new Dictionary<string,string?>{["system"]=Number(system),["market"]=Number(structure.Market),["bodyAddr"]=Number(frame)});
        return null;
    }
}
