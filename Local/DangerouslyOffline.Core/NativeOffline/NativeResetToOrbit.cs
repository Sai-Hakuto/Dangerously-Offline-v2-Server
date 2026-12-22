using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

/// <summary>
/// PUT commander/resettoorbit?mustOrbit=0|1 (empty body): the client's "move to a safe place" escape from a saved location it cannot load
/// (dialog $DIALOG_TEXT_ResetTerrainOption[_reason] / ResetPermissionsOption).
/// <para>EVIDENCE (client 334925, static RE): the load check 1D1AA80 stores ResetToOrbitMustOrbit = 0 on its reason-string branch and 1 on the
/// terrain / permission branches; 1D862B0 reads it and calls the builder 3440300 (url "2.0/elite/commander/resettoorbit" from 1D377D0, query
/// &amp;mustOrbit=&lt;0|1&gt;). The reply consumer 1CA82B0 waits for completion (9A3250, which retries 5xx/411/499: the live v29 3 s loop on 501),
/// logs "Error from ResetToOrbit, code %d" for a non-2xx and finishes either way; it never reads the body. So the reply is 200 {} and the
/// state the client reloads (savegame) must already be loadable.</para>
/// <para>POLICY: the commander is moved out of the docked or on-foot place into space next to it, in the current system (the save invariants: current
/// ship and commander in the current system): current ship MarketLocation null, LastMarketLocation = the market, Location = the place's frame offset
/// by <see cref="Clearance"/> (see <see cref="Frame"/>: the owned carrier's pose frame, a station's body frame or the nav beacon, else the saved frame
/// pushed out of the body), on-foot state and a boarded taxi ride
/// cleared, commander frame = the ship's. A landed ship and the ship of a commander driving its SRV on the ground move the same way, the SRV stowed,
/// and the save no longer says landed or near a planet (2026-12-22). A commander already in space is answered 200 without a change (a retry is idempotent); a move the
/// save validation refuses is logged and answered 200 without a change (never 5xx, which the client would retry forever).</para>
/// </summary>
internal static class NativeResetToOrbit
{
    internal const string Path="/2.0/elite/commander/resettoorbit";
    /// <summary>POLICY distance from the docked place (metres; outside a carrier's or station's hull and its no-fire zone edge).</summary>
    internal const double Clearance=10_000;

    /// <param name="safePlace">A pose in space at a market of a system (the station's body frame or the system's nav beacon; NativeCarrierManagement.SafePlace),
    /// null when none is known locally.</param>
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<ulong,ulong,(ulong Body,double[] Position,double[] Rotation)?>? safePlace=null)
    {
        if(path!=Path)return null;
        NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        var mustOrbit=query.GetValueOrDefault("mustOrbit");
        // Driving on the ground: the rover the login would resume in is stowed and its ship moves.
        var (outcome,market)=MoveToSpace(account,safePlace,vehicles:NativeSurfaceResume.ActiveRover(NativeStationModel.Current(account)) is not null);
        return Done(outcome,mustOrbit,market,outcome.StartsWith("refused:",StringComparison.Ordinal)?"warning":"info");
    }

    /// <summary>
    /// The move of <see cref="Handle"/> (also the login's way out of a cut surface market, Economy.SurfaceCut): the current ship out of its docked or
    /// on-foot place into space next to it. Returns the outcome ("moved", "in-space", "no-current-ship", "refused:&lt;error&gt;") and the market it left.
    /// </summary>
    /// <param name="vehicles">The surface cut's form (Economy.SurfaceCut): a launched vehicle (SRV, fighter) that is current hands over to its parent ship,
    /// every deployed vehicle of that ship is stowed (no rebuild charged), and the ship moves even when only the commander was away from it.</param>
    internal static (string Outcome,ulong? Market) MoveToSpace(AccountState account,Func<ulong,ulong,(ulong Body,double[] Position,double[] Rotation)?>? safePlace,
        bool vehicles=false)
    {
        var save=NativeStationModel.Current(account);
        var current=save.Snapshot.Vessels.FirstOrDefault(vessel=>vessel.Id==save.Snapshot.CurrentVesselId);
        // A launched vehicle is current (SRV, fighter): its parent ship is the one that moves (the surface cut's form only).
        if(vehicles&&current is {ParentShipId:{} parent})current=save.Snapshot.Vessels.FirstOrDefault(vessel=>vessel.Id==parent&&vessel.ParentShipId is null);
        // No owned current vessel (an SRV, a taxi or a crew seat is current): nothing this route can move; answered as in space (never 5xx).
        if(current is not {} ship||ship.ParentShipId is not null)return ("no-current-ship",null);
        var market=ship.MarketLocation;
        var away=vehicles&&(save.Snapshot.CurrentVesselId!=ship.Id||save.TaxiBooking is {Boarded:true}||NativeLaunchbay.Entries(save,ship.Id).Any(entry=>entry.Deployed));
        // Landed (the client's last upload): the terrain dialog comes back forever when such a ship is answered as already in space.
        var landed=market is null&&save.UploadState?.VesselExtras.TryGetValue(ship.Id,out var extra)==true&&extra.ValueKind==System.Text.Json.JsonValueKind.Object
            &&extra.TryGetProperty("landed",out var down)&&down.ValueKind==System.Text.Json.JsonValueKind.True;
        if(market is null&&save.OnFoot is null&&!away&&!landed)return ("in-space",null);
        NativeLocationStringValue frame;
        try{frame=Frame(account,ship,market,safePlace);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or OverflowException)
        {return ("refused:"+error.GetType().Name,market?.MarketId);}
        var moved=ship with{MarketLocation=null,LastMarketLocation=market??ship.LastMarketLocation,Location=frame,LastLocation=market is null?ship.LastLocation:ship.Location};
        var candidate=Flying(save,ship.Id) with
        {
            Snapshot=save.Snapshot with{Location=frame,Vessels=save.Snapshot.Vessels.Select(vessel=>vessel.Id==ship.Id?moved:vessel).ToArray()},
            OnFoot=null,TaxiBooking=save.TaxiBooking is {Boarded:true}?null:save.TaxiBooking
        };
        if(vehicles)candidate=Aboard(candidate,ship.Id);
        try{NativeStationModel.Commit(account,candidate);}
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or OverflowException)
        {return ("refused:"+error.GetType().Name,market?.MarketId);}
        return ("moved",market?.MarketId);
    }

    /// <summary>
    /// The commander back aboard <paramref name="ship"/> (the surface cut's form): the ship is current and parent, its deployed vehicles are stowed
    /// (Deployed and PlayerControlled cleared, no rebuild charged), the on-foot state and a boarded taxi ride end, the commander frame is the ship's.
    /// </summary>
    internal static NativeCommanderSave Aboard(NativeCommanderSave save,uint ship)
    {
        var vessel=save.Snapshot.Vessels.First(value=>value.Id==ship);
        var result=save with
        {
            Snapshot=save.Snapshot with{CurrentVesselId=ship,ParentVesselId=ship,Location=vessel.Location},
            OnFoot=null,TaxiBooking=save.TaxiBooking is {Boarded:true}?null:save.TaxiBooking
        };
        foreach(var entry in NativeLaunchbay.Entries(result,ship).Where(entry=>entry.Deployed||entry.PlayerControlled).ToArray())
            result=NativeLaunchbay.With(result,ship,entry with{Deployed=false,PlayerControlled=false});
        return result;
    }

    /// <summary>
    /// The surface cut at login (Economy.SurfaceCut, owner 2026-11-29). <paramref name="cut"/>(system, market): the rule cuts that market. POLICY:
    /// the current ship docked at a cut market (also with the commander in its SRV or fighter, or on foot) moves into space next to it, vehicles
    /// stowed (<see cref="MoveToSpace"/>, vehicles form); a ship at a kept place with the commander on foot at a cut market (a taxi ride ended there) or
    /// riding a taxi to or from one stays where it is and the commander is back aboard it (<see cref="Aboard"/>), in the ship's system when a long-range
    /// taxi took him to another one (<see cref="Rejoin"/>). A ship docked at a cut market of another system than the commander's never moves into his:
    /// a ride that ends with this login ends first; while he stands at a good place there the ship waits until he is back in its system. Returns null
    /// when nothing is at a cut market or nothing moves yet.
    /// </summary>
    internal static (string Outcome,ulong? Market)? LeaveCutMarket(AccountState account,Func<ulong,ulong,bool> cut,
        Func<ulong,ulong,(ulong Body,double[] Position,double[] Rotation)?>? safePlace,HyperspaceDestinationResolver? resolve=null)
    {
        const ulong Mask=0x007F_FFFF_FFFF_FFFFUL;
        if(account.NativeSave is null)return null;
        var save=NativeStationModel.Current(account);
        var current=save.Snapshot.Vessels.FirstOrDefault(vessel=>vessel.Id==save.Snapshot.CurrentVesselId);
        var ship=current is {ParentShipId:{} parent}?save.Snapshot.Vessels.FirstOrDefault(vessel=>vessel.Id==parent):current;
        bool Cut(ulong system,ulong market)=>system!=0&&market!=0&&cut(system,market);
        if(ship?.MarketLocation is {} docked&&Cut(ship.Location.Address&Mask,docked.MarketId))
        {
            if(!ShipElsewhere(save))return MoveToSpace(account,safePlace,vehicles:true);
            var before=(account.NativeSave,account.Commander);string failure;
            try
            {
                NativeTaxiServices.EndRides(account,resolve);
                var now=NativeStationModel.Current(account);
                if(ShipElsewhere(now))
                {
                    if(now.OnFoot is not {MarketId:{} stands,MarketFrame:{} place}||!Cut(place.Address&Mask,stands))return null;
                    Rejoin(account,resolve);
                }
                var result=MoveToSpace(account,safePlace,vehicles:true);
                if(result.Outcome=="moved")return result;
                failure=result.Outcome;
            }
            catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or OverflowException){failure="refused:"+error.GetType().Name;}
            (account.NativeSave,account.Commander)=before;
            return (failure,docked.MarketId);
        }
        ulong? at=save.OnFoot is {MarketId:{} foot,MarketFrame:{} frame}&&Cut(frame.Address&Mask,foot)?foot
            :save.TaxiBooking is {Boarded:true} ride?(Cut(ride.System,ride.Source)?ride.Source:Cut(ride.EndSystem,ride.Destination)?ride.Destination:null):null;
        if(at is null)return null;
        if(ship is null||ship.ParentShipId is not null)return ("no-current-ship",at);
        try{Rejoin(account,resolve);}
        catch(Exception error)when(error is NativeDataException or ArgumentException or InvalidOperationException or OverflowException)
        {return ("refused:"+error.GetType().Name,at);}
        return ("aboard",at);
    }

    /// <summary>True when the commander's ship is in another system than he is (a long-range taxi took him there, TAXI.md).</summary>
    internal static bool ShipElsewhere(NativeCommanderSave save)
        =>NativeAlarmRescue.StuckShip(save) is {} ship&&(ship.Location.Address&0x007F_FFFF_FFFF_FFFFUL)!=save.Profile.CurrentSystem;
    /// <summary>The commander back aboard his ship where it is (<see cref="Aboard"/>), in its system (NativeTaxiServices.Reunite). Throws when the save refuses.</summary>
    internal static void Rejoin(AccountState account,HyperspaceDestinationResolver? resolve)
    {
        var save=NativeStationModel.Current(account);
        if(NativeAlarmRescue.StuckShip(save) is not {} ship)throw new InvalidOperationException("The commander has no ship to go back to.");
        NativeStationModel.Commit(account,NativeTaxiServices.Reunite(account,Aboard(save,ship.Id),resolve));
    }
    /// <summary>
    /// A frame of <paramref name="system"/> on a body of the tree of its old key that nothing translates to the new one: at a body, or at a station
    /// (<paramref name="market"/>) whose body is not known under the served key. Carriers and colony markets follow the server's own records.
    /// </summary>
    private static bool Stale(NativeLocationStringValue frame,ulong? market,ulong system,Func<ulong,ulong,uint?> stationFrame)
        =>(frame.Address&0x007F_FFFF_FFFF_FFFFUL)==system&&frame.Address>>55!=0
            &&(market is not {} at||!NativeStationBodies.ServerFramed(at)&&stationFrame(system,at) is null);
    /// <summary>True when the commander stands at a station his system's new key leaves without a known place (<see cref="Stale"/>).</summary>
    internal static bool StaleWalker(NativeCommanderSave save,Func<ulong,ulong,uint?> stationFrame)
        =>save.OnFoot is {MarketId:{} foot,MarketFrame:{} standing}&&Stale(standing,foot,save.Profile.CurrentSystem,stationFrame);
    /// <summary>True when the ship's place is lost under the new key of the ship's own system (<see cref="Stale"/>).</summary>
    internal static bool StaleShip(NativeCommanderSave save,Func<ulong,ulong,uint?> stationFrame)
        =>NativeAlarmRescue.StuckShip(save) is {} ship&&Stale(ship.Location,ship.MarketLocation?.MarketId,ship.Location.Address&0x007F_FFFF_FFFF_FFFFUL,stationFrame);

    /// <summary>
    /// The login after the served key of the current system changed (NativeSystemKeys.MigrateSave: every data update may ship new keys). A frame
    /// address holds a body index of the tree the client generates from the key, so a frame saved under the old key names another body, or none,
    /// and the client never reaches EnteringLocation (EVIDENCE for a station frame, live 2026-11-19, NativeStationBodies; INFERENCE for every other
    /// frame of the same address form). NativeStationBodies re-anchors a station whose body is known under the new key
    /// (<paramref name="stationFrame"/>); nothing can translate the rest: a ship landed or flying at a body, or docked at a station not known yet.
    /// POLICY: that ship moves into space at a place that does not depend on the old tree (<paramref name="safePlace"/>: next to the station's
    /// planet, else at the nav beacon; else the system frame, body 0, the form every hyperspace arrival is saved in), commander aboard, every
    /// vehicle stowed with its cargo; nothing is lost. The commander alone at such a station (on foot, his ship elsewhere in the system) is back
    /// aboard; a commander whose ship is in another system is put back with it before (OfflineGameData.MoveToServedKeys). Carriers and colony markets
    /// follow the server's own records. Returns null when no frame is stale, else the outcome. Throws when a stale frame has no way out or the
    /// save refuses every place: the caller then keeps the old key too (key and frames change together).
    /// </summary>
    internal static string? LeaveOldTree(AccountState account,Func<ulong,ulong,uint?> stationFrame,
        Func<ulong,ulong,(ulong Body,double[] Position,double[] Rotation)?>? safePlace)
    {
        const ulong Mask=0x007F_FFFF_FFFF_FFFFUL;
        var save=NativeStationModel.Current(account);var system=save.Profile.CurrentSystem;
        // The commander's own frame at a station; a frame on the ground resumes only on the ship's body and goes with the ship.
        var walker=StaleWalker(save,stationFrame);
        if(NativeAlarmRescue.StuckShip(save) is not {Alive:true} ship||(ship.Location.Address&Mask)!=system)
            return walker?throw new InvalidOperationException("The commander stands on the old tree and has no ship here to go back to."):null;
        if(!Stale(ship.Location,ship.MarketLocation?.MarketId,system,stationFrame))
        {
            if(!walker)return null;
            NativeStationModel.Commit(account,Aboard(save,ship.Id));
            return "aboard";
        }
        var places=new List<NativeLocationStringValue>();
        if(safePlace?.Invoke(system,ship.MarketLocation?.MarketId??ship.Id) is {} safe)
            places.Add(new(safe.Body,Outwards(new(safe.Position[0],safe.Position[1],safe.Position[2]),Clearance),new(safe.Rotation[0],safe.Rotation[1],safe.Rotation[2]),false));
        places.Add(new(system,new(NativeCarrierVendor.StarSafeDistance,0,0),new(0,0,0),false));
        for(var at=0;;at++)
        {
            var moved=ship with{MarketLocation=null,Location=places[at]};
            if(ship.MarketLocation is {} left)moved=moved with{LastMarketLocation=left,LastLocation=ship.Location};
            var candidate=Aboard(Flying(save,ship.Id) with
                {Snapshot=save.Snapshot with{Vessels=save.Snapshot.Vessels.Select(vessel=>vessel.Id==ship.Id?moved:vessel).ToArray()}},ship.Id);
            try{NativeStationModel.Commit(account,candidate);return at==0&&places.Count>1?"moved":"moved-system-frame";}
            catch(Exception error)when(at+1<places.Count&&error is NativeDataException or ArgumentException or InvalidOperationException or OverflowException){}
        }
    }
    /// <summary>The save with <paramref name="ship"/> no longer landed or near a planet (the stored upload state would serve both again).</summary>
    private static NativeCommanderSave Flying(NativeCommanderSave save,uint ship)=>save.UploadState is not {} upload?save
        :save with{UploadState=upload with{NearPlanet=false,VesselExtras=NativeAlarmRescue.NotLanded(upload.VesselExtras,ship)}};

    /// <summary>POLICY floor from the frame's body when its radius is unknown: <see cref="NativeCarrierVendor.UnknownRadiusDistance"/>, or 1.5 times the
    /// saved distance (a surface position is at about one radius; 1.5 r clears the client's 1.2 r cull).</summary>
    internal const double SurfaceFactor=1.5;

    /// <summary>
    /// The place in space (frame flag false). The owned carrier: its pose frame (body address, else the system address) offset by
    /// <see cref="Clearance"/> outwards (carrier poses are already outside their body). Any other market: <paramref name="safePlace"/> (the station's
    /// body frame at a cull-safe distance, else the system's nav beacon), since the saved docked frame may be a berth placeholder (e.g. (1,2,3)
    /// after hyperspace) close to a body or star centre. Otherwise (no safe place, or on foot without a market): the saved frame pushed out to
    /// max(<see cref="NativeCarrierVendor.UnknownRadiusDistance"/>, <see cref="SurfaceFactor"/> |p|), as CommanderAnchor does for an unknown radius.
    /// </summary>
    private static NativeLocationStringValue Frame(AccountState account,NativeShipSnapshot ship,NativeMarketLocation? market,
        Func<ulong,ulong,(ulong Body,double[] Position,double[] Rotation)?>? safePlace)
    {
        var system=account.NativeSave!.Profile.CurrentSystem;
        if(account.NativeFleetCarrier?.ByMarket(market?.MarketId) is {} carrier&&carrier.SystemAddress==system&&carrier.BodyAddress!=0)
        {
            var p=new NativeLocationVector3(carrier.Position[0],carrier.Position[1],carrier.Position[2]);
            return new(carrier.BodyAddress,Outwards(p,Clearance),new(carrier.Rotation[0],carrier.Rotation[1],carrier.Rotation[2]),false);
        }
        if(market is not null&&safePlace?.Invoke(system,market.MarketId) is {} safe)
            return new(safe.Body,Outwards(new(safe.Position[0],safe.Position[1],safe.Position[2]),Clearance),new(safe.Rotation[0],safe.Rotation[1],safe.Rotation[2]),false);
        var basis=ship.Location with{FrameFlag=false};
        // A frame naming another system (stale) is replaced by the system itself so the save invariants hold.
        if((basis.Address&0x007F_FFFF_FFFF_FFFFUL)!=system)basis=new(system,basis.Position,basis.RotationVector,false);
        var q=basis.Position;var length=Math.Sqrt(q.X*q.X+q.Y*q.Y+q.Z*q.Z);
        var floor=Math.Max(NativeCarrierVendor.UnknownRadiusDistance,SurfaceFactor*length);
        return basis with{Position=Outwards(q,Math.Max(Clearance,floor-length))};
    }

    /// <summary><paramref name="p"/> moved <paramref name="distance"/> metres away from its frame's origin (along +y when at the origin).</summary>
    private static NativeLocationVector3 Outwards(NativeLocationVector3 p,double distance)
    {
        var length=Math.Sqrt(p.X*p.X+p.Y*p.Y+p.Z*p.Z);
        var (x,y,z)=length>1?(p.X/length,p.Y/length,p.Z/length):(0d,1d,0d);
        return new(Math.Round(p.X+x*distance,1),Math.Round(p.Y+y*distance,1),Math.Round(p.Z+z*distance,1));
    }

    private static NativeDataReply Done(string outcome,string? mustOrbit,ulong? market,string level="info")
    {
        OfflineDiagnostics.Current?.Write(level,"business.commander","commander.resettoorbit","commander/resettoorbit answered.",
            new Dictionary<string,string?>{["outcome"]=outcome,["mustOrbit"]=mustOrbit,["market"]=market?.ToString(CultureInfo.InvariantCulture)});
        return new(200,"{}");
    }
}
