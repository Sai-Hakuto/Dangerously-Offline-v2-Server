using System.Globalization;
using System.Text;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// PHASE 2 plug-in point (NPC-CARRIERS.md "Phase 2"): the stock profile of each NPC carrier. Null members keep the phase 1 defaults (the synthetic
/// carrier services, no commodity rows, no bar stock). The pricing/demand component of the carrier economy branch implements this interface; the
/// host sets <see cref="NativeNpcCarriers.Stock"/>. Phase 1 consults <see cref="Services"/> only (starsystem entry); <see cref="Commodities"/> and
/// <see cref="Bar"/> are read by the market and bar routes once phase 2 wires them.
/// </summary>
internal interface INpcCarrierStockProfile
{
    /// <summary>The starsystem entry's services (official keys and values, captured order), or null for the synthetic-carrier default.</summary>
    IReadOnlyList<(string Key,string Value)>? Services(NpcCarrierRef carrier,NpcCarrierPosition position);
    /// <summary>The carrier market's commodity rows at <paramref name="now"/>, or null for none.</summary>
    IReadOnlyList<EconomyMarketRow>? Commodities(NpcCarrierRef carrier,NpcCarrierPosition position);
    /// <summary>The concourse bar's stock at <paramref name="now"/> (microresource id, units, unit price), or null for none.</summary>
    IReadOnlyList<(ulong Id,int Units,long Price)>? Bar(NpcCarrierRef carrier,NpcCarrierPosition position);
}

/// <summary>
/// The NPC shuttle carriers on the stable host (POLICY mod, launcher opt-in <see cref="Variable"/>; NPC-CARRIERS.md). Serves their presence the way
/// the owned and synthetic carriers are served (starsystem carrier markets, fleetcarrier/system, fleetcarrier/info, galaxy map), carries a commander
/// docked aboard when the carrier jumps (the owned carrier's ride-along, NativeCarrierManagement.Carry) and answers schedule queries.
/// <para>Off by default. "on"/"1": routes generated from the economy pack's daily digest and the galaxy body pack index (seed
/// <see cref="DefaultSeed"/>) on a background thread of the lowest priority; a path: an <c>edo-npc-carrier-routes/1</c> file. Until the fleet is
/// ready (or when it failed) nothing is served and nothing moves. Dispatch is serialized by OfflineGameData; the fleet is immutable.</para>
/// </summary>
internal sealed class NativeNpcCarriers
{
    internal const string Variable="EDO_NPC_CARRIERS";
    /// <summary>POLICY: at most this many NPC carriers are listed in one system (the carrier a commander is aboard always is).</summary>
    internal const int MaximumPerSystem=4;
    internal const ulong DefaultSeed=0x4E50433031UL;
    /// <summary>POLICY: generated routes count time from this epoch (2026-11-01 00:00 UTC), so restarts keep every carrier where it was.</summary>
    internal const long DefaultEpoch=1_793_491_200;
    internal const int Fuel=800;
    /// <summary>Generator version written into a generated file's source; "on" regenerates a file of another version or pack.</summary>
    internal const string GeneratorVersion="npc-routes-gen/3";
    private volatile NpcCarrierFleet? fleet;
    private readonly object poseGate=new();
    private readonly Dictionary<(ulong Id,long Cycle,int K),(ulong Body,double[] Position,double[] Rotation)?> poses=new();
    private Thread? loader;

    internal NpcCarrierFleet? Fleet=>fleet;
    /// <summary>Unix time of every NPC carrier computation in the host (test seam; the wall clock by default).</summary>
    internal Func<long> Clock{get;set;}=()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    /// <summary>The pose of a visit: (carrier id, system, visit key, parking slot, assigned slots) to a body frame pose, null when the system has
    /// no anchor (the stop is then skipped: the carrier is not listed there). The slot is the carrier's index among the carriers whose routes
    /// touch the system (<see cref="Slot"/>), so every NPC carrier of a system parks at its own beacon slot; the count of those carriers marks
    /// where the spare slots begin. Set by the host to NativeCarrierManagement.VisitorPose.</summary>
    internal Func<ulong,ulong,long,int,int,(ulong Body,double[] Position,double[] Rotation)?>? Pose{get;set;}
    private readonly Dictionary<ulong,Dictionary<ulong,int>> slots=new();

    /// <summary>The carrier's index among the carriers whose routes touch <paramref name="system"/>, by carrier id (a pure function of the
    /// fleet: the same for every visit, independent of who is present).</summary>
    internal int Slot(NpcCarrierRef carrier,ulong system)=>Slots(carrier,system).Slot;

    /// <summary><see cref="Slot"/> and the number of carriers whose routes touch the system.</summary>
    internal (int Slot,int Count) Slots(NpcCarrierRef carrier,ulong system)
    {
        lock(poseGate)
        {
            if(!slots.TryGetValue(system,out var bySystem))
            {
                if(slots.Count>=4096)slots.Clear();
                var touching=fleet?.Touching(system)??[];
                bySystem=touching.Select(c=>c.Carrier.Id).Distinct().Order().Select((id,i)=>(id,i)).ToDictionary(p=>p.id,p=>p.i);
                slots[system]=bySystem;
            }
            return (bySystem.GetValueOrDefault(carrier.Carrier.Id),bySystem.Count);
        }
    }
    /// <summary>Phase 2 stock profile (null: phase 1 defaults).</summary>
    internal INpcCarrierStockProfile? Stock{get;set;}
    /// <summary>Permit-locked systems (the host's permit catalogue for the dispatching commander); such a stop is skipped like one without an anchor.</summary>
    internal Func<ulong,bool>? Locked{get;set;}

    /// <summary>Parses the opt-in: null = off; "" = generate; otherwise the route file path.</summary>
    internal static string? Parse(string? value)=>value?.Trim() switch
    {
        null or "" or "0" or "off" or "false"=>null,
        "1" or "on" or "true"=>"",
        var path=>path,
    };

    /// <summary>Tests and the host: serve this fleet.</summary>
    internal void Use(NpcCarrierFleet? value){fleet=value;lock(poseGate){poses.Clear();slots.Clear();}}
    /// <summary>Called on the loader thread (lowest priority) with every route stop system once the fleet is served (the host warms the nav
    /// beacon star facts of the stops there, off the replication path). Null: nothing.</summary>
    internal Action<IReadOnlyCollection<ulong>>? FleetReady{get;set;}

    /// <summary>Loads (or builds) the fleet on a background thread of the lowest priority; a failure is logged and nothing is served.</summary>
    internal void Start(Func<NpcRouteSet> load)
    {
        loader=new Thread(()=>
        {
            try
            {
                var set=load();var built=new NpcCarrierFleet(set);Use(built);
                FleetReady?.Invoke(set.Routes.SelectMany(route=>route.Stops).Select(stop=>stop.System).Distinct().ToArray());
                OfflineDiagnostics.Current?.Write("info","business.carrier","npc.carrier.fleet.ready","NPC carrier routes are served.",
                    new Dictionary<string,string?>{["routes"]=set.Routes.Length.ToString(CultureInfo.InvariantCulture),
                        ["carriers"]=built.Carriers.Count.ToString(CultureInfo.InvariantCulture),["source"]=set.Source});
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("error","business.carrier","npc.carrier.fleet.failed","NPC carrier routes could not be loaded; none are served.",exception:error);}
        }){IsBackground=true,Priority=ThreadPriority.Lowest,Name="npc-carrier-routes"};
        loader.Start();
    }
    /// <summary>Test seam: waits for <see cref="Start"/>.</summary>
    internal bool Wait(TimeSpan timeout)=>loader?.Join(timeout)??true;

    internal bool CallsignInUse(string callsign)=>fleet?.CallsignInUse(callsign)==true;

    // ---- visits: instance and pose ----

    /// <summary>The visit's instance id (1-200, hashed by carrier, cycle and visit; never the previous visit's).</summary>
    internal static int Instance(NpcCarrierRef carrier,long cycle,int k)
    {
        static int Raw(NpcCarrierRef c,long cy,int kk)=>1+(int)(NpcRandom.Mix(c.Plan.Seed,c.Carrier.Id,unchecked((ulong)cy),(ulong)kk,0x494E5354UL)%200);
        var (pc,pk)=k==0?(cycle-1,carrier.Plan.Legs-1):(cycle,k-1);
        var value=Raw(carrier,cycle,k);
        return value==Raw(carrier,pc,pk)?value%200+1:value;
    }

    /// <summary>The pose of visit (cycle, k) at its stop, memoised; null when the stop has no anchor or is permit locked.</summary>
    internal (ulong Body,double[] Position,double[] Rotation)? VisitPose(NpcCarrierRef carrier,long cycle,int k)
    {
        var legs=carrier.Plan.Legs;
        while(k<0){k+=legs;cycle--;}while(k>=legs){k-=legs;cycle++;}
        var system=carrier.Route.Stops[carrier.Plan.Visits[k]].System;
        if(Locked?.Invoke(system)==true)return null;
        lock(poseGate)
        {
            if(poses.TryGetValue((carrier.Carrier.Id,cycle,k),out var known))return known;
            if(poses.Count>=8192)poses.Clear();
            (ulong,double[],double[])? pose=null;
            // A fault reading pose data (sidecar, markers, body pack) counts as "no anchor" and is memoised: it never fails a dispatch.
            var (slot,count)=Slots(carrier,system);
            try{pose=Pose?.Invoke(carrier.Carrier.Id,system,cycle*1000+k,slot,count);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","business.carrier","npc.carrier.pose.failed","An NPC carrier pose could not be computed; the stop is skipped.",exception:error);}
            if(pose is null)OfflineDiagnostics.Current?.Write("info","business.carrier","npc.carrier.stop.skipped","An NPC carrier stop has no carrier anchor; the carrier is not listed there.",
                new Dictionary<string,string?>{["carrierId"]=N(carrier.Carrier.Id),["system"]=N(system)});
            poses[(carrier.Carrier.Id,cycle,k)]=pose;
            return pose;
        }
    }

    // ---- presence ----

    /// <summary>
    /// The NPC carriers listed in <paramref name="system"/> at <paramref name="now"/>, as starsystem carrier markets (the owned carrier's shapes,
    /// NativeCarrierVendor.Site / IncomingSite): parked (with the departure from the confirmed phase on, unless withheld), and incoming (the
    /// destination listing from the confirmed phase until the jump completes, departure + 72 s). At most <see cref="MaximumPerSystem"/>; the carrier
    /// at <paramref name="aboard"/> first.
    /// </summary>
    internal IReadOnlyList<SyntheticCarrierSite> Sites(ulong system,long now,Func<ulong,string> systemKey,ulong aboard=0,bool withhold=false)
    {
        if(fleet is not {} source)return [];
        var listed=new List<(int Rank,long Order,ulong Id,SyntheticCarrierSite Site)>();
        foreach(var carrier in source.Touching(system))
        {
            var position=source.Position(carrier,now);var visit=position.Visit;
            var mine=carrier.Carrier.MarketId==aboard;
            if(position.Stop.System==system)
            {
                if(VisitPose(carrier,visit.Cycle,visit.Index) is not {} pose)continue;
                var instance=Instance(carrier,visit.Cycle,visit.Index);
                CarrierSiteDeparture? departure=null;
                if(!(withhold&&mine)&&position.DepartureState is not "pending")departure=Destination(carrier,visit,position.DepartureState,systemKey);
                listed.Add((mine?0:1,position.ServedArrival,carrier.Carrier.Id,new SyntheticCarrierSite(carrier.Carrier.Id,carrier.Carrier.MarketId,carrier.Carrier.Callsign,
                    instance,pose.Position,pose.Rotation,position.ServedArrival,pose.Body,null,Edge(position),Owner(carrier,position),departure)));
            }
            else if(position.Next.System==system&&NativeCarrierManagement.IncomingState(visit.Departure,now) is {} state
                &&Destination(carrier,visit,state,systemKey) is {} incoming)
            {
                var instance=Instance(carrier,visit.Cycle,visit.Index);
                listed.Add((mine?0:2,visit.Departure,carrier.Carrier.Id,new SyntheticCarrierSite(carrier.Carrier.Id,carrier.Carrier.MarketId,carrier.Carrier.Callsign,
                    instance,incoming.Position,incoming.Rotation,visit.Departure,incoming.BodyAddress,null,Edge(position),Owner(carrier,position),Incoming:incoming)));
            }
        }
        return listed.OrderBy(s=>s.Rank).ThenBy(s=>s.Order).ThenBy(s=>s.Id).Take(MaximumPerSystem).Select(s=>s.Site).ToArray();
    }

    /// <summary>The next visit's destination record (system, body, instance, pose, departure time) with <paramref name="state"/>; null without an anchor.</summary>
    private CarrierSiteDeparture? Destination(NpcCarrierRef carrier,NpcCarrierSchedule.Visit visit,string state,Func<ulong,string> systemKey)
    {
        var next=carrier.Route.Stops[visit.NextStop].System;
        if(VisitPose(carrier,visit.Cycle,visit.Index+1) is not {} pose)return null;
        var (nc,nk)=visit.Index+1>=carrier.Plan.Legs?(visit.Cycle+1,0):(visit.Cycle,visit.Index+1);
        return new(next,pose.Body!=0?pose.Body:next,Instance(carrier,nc,nk),pose.Position,pose.Rotation,visit.Departure,state,
            NativeCarrierManagement.OwnerDepartureState(state is "success"?"processed":state),systemKey(next));
    }

    private CarrierSiteOwner? Owner(NpcCarrierRef carrier,NpcCarrierPosition position)
        =>Stock?.Services(carrier,position) is {Count:>0} services?new(services,"None"):null;

    /// <summary>The latest passed edge at which this carrier's listing changed (incoming listed, processed, success, parked, departure confirmed and
    /// processed): the documents' lastChanged follows it, so a client holding an older copy refetches.</summary>
    internal static long Edge(NpcCarrierPosition position)
    {
        var (previous,departure,now)=(position.ServedArrival,position.Visit.Departure,position.Now);
        return new[]{previous-NativeCarrierManagement.ConfirmedLeadSeconds+1,previous-NativeCarrierManagement.ProcessedLeadSeconds,
            previous+NativeCarrierManagement.ArrivalSuccessLagSeconds,previous+NativeCarrierManagement.JumpSeconds,
            departure-NativeCarrierManagement.ConfirmedLeadSeconds+1,departure-NativeCarrierManagement.ProcessedLeadSeconds,
            departure+NativeCarrierManagement.ArrivalSuccessLagSeconds}.Where(edge=>edge<=now).DefaultIfEmpty(0).Max();
    }

    /// <summary>
    /// The built-document cache key of a system's NPC listings from schedule state only (no pose lookups, cheap enough for every document read):
    /// for each carrier whose route stops there, its visit (cycle, index) and the departure or incoming bucket while it is listed, the market aboard
    /// and the withholding. Poses are fixed per visit, so they need no part in it. 0 = no NPC carrier listed or about to be.
    /// </summary>
    internal long SignatureOf(ulong system,long now,ulong aboard,bool withhold)
    {
        if(fleet is not {} source)return 0;
        var hash=14695981039346656037UL;var any=false;
        foreach(var carrier in source.Touching(system))
        {
            var position=source.Position(carrier,now);var visit=position.Visit;
            string state;
            if(position.Stop.System==system)state=position.DepartureState;
            else if(position.Next.System==system&&NativeCarrierManagement.IncomingState(visit.Departure,now) is {} incoming)state="in:"+incoming;
            else continue;
            any=true;
            foreach(var c in string.Join('|',carrier.Carrier.Id,visit.Cycle,visit.Index,state,carrier.Carrier.MarketId==aboard,withhold)+";"){hash^=c;hash*=1099511628211UL;}
        }
        return any?(long)(hash&0x7FFF_FFFF_FFFF_FFFFUL)|1:0;
    }

    /// <summary>A stable signature of the served NPC listings (built-document cache key, NativeStarsystemCatalog.CarrierSignature); 0 = none.</summary>
    internal static long Signature(IEnumerable<SyntheticCarrierSite> sites)
    {
        var hash=14695981039346656037UL;var any=false;
        void Add(string text){foreach(var c in text){hash^=c;hash*=1099511628211UL;}}
        foreach(var site in sites.Where(s=>s.Id is >=NpcCarrierRoutes.IdBase and <NpcCarrierRoutes.IdLimit))
        {
            any=true;
            Add(string.Join('|',site.Id,site.Instance,site.Arrival,site.BodyAddress,site.Departure?.State??"-",site.Departure?.Timestamp??0,
                site.Departure?.System??0,site.Incoming?.State??"-",site.Incoming?.Timestamp??0)+";");
        }
        return any?(long)(hash&0x7FFF_FFFF_FFFF_FFFFUL)|1:0;
    }

    // ---- fleetcarrier/system, fleetcarrier/info ----

    /// <summary>The carrier record (visitor view: no owner members) at <paramref name="now"/>; Next = its departure from the confirmed phase on.</summary>
    internal NativeSyntheticPlayers.CarrierView? View(NpcCarrierRef carrier,long now,Func<ulong,string> systemKey,bool withhold=false)
    {
        if(fleet is not {} source)return null;
        var position=source.Position(carrier,now);var visit=position.Visit;
        if(VisitPose(carrier,visit.Cycle,visit.Index) is not {} pose)return null;
        NativeSyntheticPlayers.Departure? next=null;
        if(!withhold&&position.DepartureState is not "pending"&&Destination(carrier,visit,position.DepartureState,systemKey) is {} d)
            next=new(d.System,d.BodyAddress,d.Instance,d.Position,d.Rotation,d.Timestamp,d.SystemKey,d.State);
        var id=carrier.Carrier.Id;var number=(ulong)(id-NpcCarrierRoutes.IdBase);
        var crew=Enumerable.Range(0,NativeSyntheticPlayers.Roles.Count).Select(role=>NativeCarrierVendor.CrewName(id,role)).ToArray();
        var jumps=(int)Math.Clamp(visit.Cycle*carrier.Plan.Legs+visit.Index,0,int.MaxValue);
        return new(id,carrier.Carrier.MarketId,position.Stop.System,NpcCarrierRoutes.OwnerUserBase+number,NpcCarrierRoutes.OwnerCommanderBase+number,carrier.Carrier.Owner,
            0,"","",carrier.Carrier.Callsign,carrier.Carrier.Name,"normalOperation",position.ServedArrival,Math.Max(carrier.Plan.Epoch,Edge(position)),Instance(carrier,visit.Cycle,visit.Index),
            pose.Position,pose.Rotation,Fuel,0,"None","all",jumps,NativeCarrierVendor.DefaultLoadoutModules,crew,[(long)id*16+1,(long)id*16+2,(long)id*16+3],
            [(id&1)!=0,(id&2)!=0,(id&4)!=0],25000,pose.Body,null,next);
    }

    /// <summary>Visitor views of the carriers parked in <paramref name="system"/> (fleetcarrier/system), capped like <see cref="Sites"/>.</summary>
    internal IReadOnlyList<NativeSyntheticPlayers.CarrierView> Views(ulong system,long now,Func<ulong,string> systemKey,ulong aboard=0,bool withhold=false)
    {
        if(fleet is not {} source)return [];
        return Sites(system,now,systemKey,aboard,withhold).Where(site=>site.Incoming is null).Select(site=>source.ById(site.Id))
            .Select(carrier=>carrier is null?null:View(carrier,now,systemKey,withhold&&carrier.Carrier.MarketId==aboard)).OfType<NativeSyntheticPlayers.CarrierView>().ToArray();
    }

    /// <summary>Systems with a listed NPC carrier at <paramref name="now"/> and their coordinates (galaxy map markers).</summary>
    internal IEnumerable<(ulong System,double X,double Y,double Z)> MapSystems(long now)
    {
        if(fleet is not {} source)yield break;
        foreach(var carrier in source.Carriers)
        {
            var stop=source.Position(carrier,now).Stop;
            yield return (stop.System,stop.X,stop.Y,stop.Z);
        }
    }

    // ---- ride-along ----

    /// <summary>The NPC carrier whose market the commander's current vessel is at (docked, or on foot after leaving it there), else null.</summary>
    internal NpcCarrierRef? Aboard(AccountState account)
        =>fleet is {} source&&account.NativeSave?.Snapshot is {} snapshot
            &&snapshot.Vessels.FirstOrDefault(ship=>ship.Id==snapshot.CurrentVesselId)?.MarketLocation?.MarketId is {} market?source.ByMarket(market):null;

    private (ulong Id,long Cycle,int K)? lastRefusal;

    /// <summary>
    /// The rebuy berth (NativeCombatServices.LastDock) at an NPC carrier the commander is not aboard follows the carrier's present pose, as the
    /// owned carrier's berth follows its jumps (a respawn must not dock at a market that left the system). Nothing when the berth is elsewhere or
    /// the present stop has no anchor. Returns true when the berth moved. Never throws.
    /// </summary>
    internal bool FollowBerth(AccountState account,long now)
    {
        if(fleet is not {} source||account.NativeCombat.LastDock is not {} dock||source.ByMarket(dock.MarketId) is not {} carrier||Aboard(account)==carrier)return false;
        var visit=source.Position(carrier,now).Visit;
        if(VisitPose(carrier,visit.Cycle,visit.Index) is not {} pose)return false;
        var system=carrier.Route.Stops[visit.Stop].System;
        var frame=new NativeLocationStringValue(pose.Body!=0?pose.Body:system,new(pose.Position[0],pose.Position[1],pose.Position[2]),
            new(pose.Rotation[0],pose.Rotation[1],pose.Rotation[2]),false);
        if(dock.Location==frame)return false;
        dock.Location=frame;return true;
    }

    /// <summary>
    /// The served key of <paramref name="system"/> changed at a login: the ship docked at an NPC carrier there takes the carrier's pose of its present
    /// visit, computed under the new key (<see cref="FollowBerth"/>'s frame, the save moved by <paramref name="carry"/>). False when that pose is not known
    /// (the fleet is not loaded yet, the carrier has left, no anchor) or the save cannot follow: nothing changed.
    /// </summary>
    internal bool FollowKey(AccountState account,ulong system,long now,CarryFunction carry)
    {
        if(fleet is not {} source||account.NativeSave is not {} save||Aboard(account) is not {} carrier)return false;
        var visit=source.Position(carrier,now).Visit;
        if(carrier.Route.Stops[visit.Stop].System!=system||VisitPose(carrier,visit.Cycle,visit.Index) is not {} pose)return false;
        var place=new NativeCarrierJump{SystemAddress=system,BodyAddress=pose.Body,Position=pose.Position,Rotation=pose.Rotation};
        if(carry(account,save,carrier.Carrier.Id,carrier.Carrier.MarketId,place,NativeCarrierManagement.WithShip(save,system,carrier.Carrier.MarketId),out _) is not {} carried)return false;
        account.NativeSave=carried;
        return true;
    }

    internal delegate NativeCommanderSave? CarryFunction(AccountState account,NativeCommanderSave save,ulong carrierId,ulong market,NativeCarrierJump place,bool aboard,out string? problem);

    /// <summary>
    /// The ride-along of a commander aboard an NPC carrier (the owned carrier's rules, NativeCarrierManagement.Advance / RideAlong; POLICY: the NPC
    /// carrier never waits). Lazy (<paramref name="early"/> null): the commander follows the carrier's current visit once its jump completed
    /// (departure + 72 s), whatever happened while away (a relog days later lands at the carrier's present stop). Early (<paramref name="early"/> =
    /// the jump's destination, from the departure on): a replication transit, a commander/hyperspace report or a login completes the ride now.
    /// Outcomes: "completed" (moved; From/To), "arrived" (already there), "refused" (Carry refused: unservable destination, invalid save; nothing
    /// changes and the client's own reset-to-orbit flow can recover), null (not aboard, or not this jump).
    /// </summary>
    internal (string Outcome,ulong From,ulong To)? Advance(AccountState account,long now,ulong? early,CarryFunction carry)
    {
        if(fleet is not {} source||account.NativeSave is not {} save||Aboard(account) is not {} carrier)return null;
        var position=source.Position(carrier,now);var visit=position.Visit;
        if(early is {} target&&position.Jumping&&position.Next.System==target)visit=NpcCarrierSchedule.At(carrier.Plan,carrier.Index,visit.Cycle,visit.Index+1);
        var system=carrier.Route.Stops[visit.Stop].System;var from=save.Profile.CurrentSystem;
        if(from==system)return early==system?("arrived",from,system):null;
        // During the jump (departure .. departure + 72 s) a ride completed early is not undone by the lazy rule.
        if(early is null&&position.Jumping&&from==position.Next.System)return null;
        if(early is {} asked&&asked!=system)return null;
        string? problem="no-anchor";NativeCommanderSave? carried=null;
        if(VisitPose(carrier,visit.Cycle,visit.Index) is {} pose)
        {
            var place=new NativeCarrierJump{SystemAddress=system,BodyAddress=pose.Body,Position=pose.Position,Rotation=pose.Rotation};
            try{carried=carry(account,save,carrier.Carrier.Id,carrier.Carrier.MarketId,place,true,out problem);}
            catch(Exception error)when(error is not OutOfMemoryException){problem="error:"+error.GetType().Name;}
            if(carried is not null)
            {
                account.NativeSave=carried;account.Commander.Revision=checked(account.Commander.Revision+1);
                if(account.NativeCombat.LastDock is {} dock&&dock.MarketId==carrier.Carrier.MarketId)
                    dock.Location=new(place.BodyAddress!=0?place.BodyAddress:system,new(place.Position[0],place.Position[1],place.Position[2]),
                        new(place.Rotation[0],place.Rotation[1],place.Rotation[2]),false);
            }
        }
        // A refusal repeats on every dispatch until the carrier moves on: logged once per carrier visit.
        var key=(carrier.Carrier.Id,visit.Cycle,visit.Index);
        if(carried is null&&lastRefusal==key)return ("refused",from,system);
        lastRefusal=carried is null?key:null;
        OfflineDiagnostics.Current?.Write(carried is null?"warning":"info","business.carrier",carried is null?"npc.carrier.ride.refused":"npc.carrier.ride.completed",
            carried is null?"The commander aboard an NPC carrier could not be moved with it.":"The commander aboard an NPC carrier travelled with it.",
            new Dictionary<string,string?>{["carrierId"]=N(carrier.Carrier.Id),["callsign"]=carrier.Carrier.Callsign,["from"]=N(from),["to"]=N(system),
                ["early"]=early is null?"false":"true",["reason"]=problem});
        return (carried is null?"refused":"completed",from,system);
    }

    /// <summary>
    /// GET bodysite/state for an NPC carrier (the owned carrier's reply, NativeCarrierManagement.HandleBodySite; EVIDENCE: the client's 5 s carrier
    /// tick polls it for a record whose known departure or arrival state is behind its time bucket, reader 237F620): the current visit's instance
    /// answers arrival "success" and the departure's in-world state; the next visit's (incoming) instance answers its arrival state
    /// (NativeCarrierManagement.IncomingState). Another instance of an NPC carrier is 404 (final for the poll loop); a body site that is no NPC
    /// carrier is left to the owned carrier (null).
    /// </summary>
    internal NativeDataReply? HandleBodySite(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,long now)
    {
        if(path!=NativeCarrierManagement.BodySiteState||fleet is not {} source)return null;
        if(!ulong.TryParse(query.GetValueOrDefault("bodySiteId"),NumberStyles.None,CultureInfo.InvariantCulture,out var site)||source.ById(site) is not {} carrier)return null;
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        if(!int.TryParse(NativeProfileData.Field(query,"instanceId"),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var instance))
            throw new NativeDataException(400,"Invalid native field: instanceId");
        var position=source.Position(carrier,now);var visit=position.Visit;
        var current=Instance(carrier,visit.Cycle,visit.Index);
        var (nc,nk)=visit.Index+1>=carrier.Plan.Legs?(visit.Cycle+1,0):(visit.Cycle,visit.Index+1);
        string? arrival,departure=null;
        if(instance==current){arrival="success";departure=position.DepartureState;}
        else if(instance==Instance(carrier,nc,nk)&&NativeCarrierManagement.IncomingState(visit.Departure,now) is {} incoming)arrival=incoming;
        else throw new NativeDataException(404,"No local body site instance matches this state request.");
        OfflineDiagnostics.Current?.Write("info","business.carrier","npc.carrier.bodysite.state","NPC carrier instance state served.",
            new Dictionary<string,string?>{["carrierId"]=N(carrier.Carrier.Id),["instance"]=instance.ToString(CultureInfo.InvariantCulture),["arrival"]=arrival,["departure"]=departure});
        return new(200,NativeSyntheticPlayers.Render(writer=>
        {
            writer.WriteStartObject();
            writer.WriteNumber("bodySiteId",carrier.Carrier.Id);
            writer.WriteStartObject("instance");
            writer.WriteStartObject("arrival");writer.WriteNumber("instance_id",instance);writer.WriteString("state",arrival);writer.WriteEndObject();
            if(departure is not null){writer.WriteStartObject("departure");writer.WriteString("state",departure);writer.WriteEndObject();}
            writer.WriteEndObject();
            writer.WriteEndObject();
        }));
    }

    /// <summary>True when a generated route set was made by this generator from the pack directory named <paramref name="packDirectory"/> and
    /// every stop was verified (no UNVERIFIED leftovers); "on" reuses only such a file.</summary>
    internal static bool Current(NpcRouteSet set,string packDirectory)
        =>set.Source.StartsWith(GeneratorVersion+"; economy pack "+Path.GetFileName(Path.GetFullPath(packDirectory).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar))+" ",StringComparison.Ordinal)
            &&!set.Source.Contains("UNVERIFIED",StringComparison.Ordinal);

    /// <summary>A login while the carrier the commander is aboard is jumping (departure passed, not yet arrived) completes the ride at once, as the
    /// owned carrier's load window does (NativeCarrierManagement.OpenLoadWindow), so the session loads docked in the destination.</summary>
    internal (string Outcome,ulong From,ulong To)? AdvanceAtLogin(AccountState account,long now,CarryFunction carry)
    {
        if(fleet is not {} source||Aboard(account) is not {} carrier)return null;
        var position=source.Position(carrier,now);
        return Advance(account,now,position.Jumping?position.Next.System:null,carry);
    }

    /// <summary>
    /// PUT commander/hyperspace while aboard an NPC carrier (the owned carrier's INFERENCE guard, NativeCarrierManagement.HandleHyperspace): a request
    /// naming the jump's destination from the departure on completes the ride (or finds it arrived) and answers the hyperspace reply; a refused ride
    /// answers 409 and changes nothing; anything else is left to the travel route (null).
    /// </summary>
    internal NativeDataReply? HandleHyperspace(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,long now,CarryFunction carry)
    {
        if(path!="/2.0/elite/commander/hyperspace"||method!="PUT"||Aboard(account) is null)return null;
        if(!ulong.TryParse(query.GetValueOrDefault("systemAddr"),NumberStyles.None,CultureInfo.InvariantCulture,out var system)||system is 0 or >0x007F_FFFF_FFFF_FFFFUL)return null;
        NativeProfileData.OwnCommander(account,query);
        if(Advance(account,now,system,carry) is not {} outcome)return null;
        if(outcome.Outcome=="refused")throw new NativeDataException(409,"The NPC carrier jump could not carry the commander.");
        return NativeTravelServices.Reply(system,account.NativeSave!.Profile.CurrentSystemKey);
    }

    /// <summary>
    /// Builds the default route set from the economy pack (its daily digest: every populated system with coordinates and population; names from the
    /// pack) and the galaxy body pack's systems index (deep-space waypoints and names), with the optional private name corpus
    /// <c>{galaxy}/carrier-names-corpus.json</c>. Writes it to <paramref name="output"/> when given (atomic replace). Used by the server ("on") and
    /// the Tool (build-npc-carrier-routes).
    /// </summary>
    internal static NpcRouteSet Generate(string packDirectory,string? galaxyRoot,IReadOnlySet<ulong> permits,IReadOnlySet<string> reserved,string? output,
        long now,ulong seed=DefaultSeed,string? corpusPath=null)
    {
        var pack=EconomyPack.Open(packDirectory,cacheShards:2,cacheBytes:128L<<20);
        if(pack.DailyDigestSha256 is not {} digestHash)throw new InvalidDataException("The economy pack has no daily digest (populated systems with coordinates).");
        var digest=DailyDigestPack.Load(pack.Root,digestHash);
        var candidates=NpcCarrierRouteBuilder.FromDigest(digest).ToList();
        var names=new Dictionary<ulong,string>();
        var index=galaxyRoot is null?null:Path.Combine(galaxyRoot,"body-pack","systems-index.json.gz");
        if(index is not null&&File.Exists(index))
            candidates.AddRange(NpcCarrierRouteBuilder.FromBodyIndex(index,names,candidates.Select(c=>c.Address).ToHashSet()));
        var corpus=NpcCarrierNames.Corpus.Load(corpusPath??(galaxyRoot is null?null:Path.Combine(galaxyRoot,"carrier-names-corpus.json")));
        string? Name(ulong address)
        {
            if(names.TryGetValue(address,out var known))return known;
            try{return pack.GetSystem(address)?.Name;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
        }
        // Every stop must have a carrier anchor and a servable document with the server's own rules (VisitorPose on the real sidecar, markers and
        // body pack; a pack system or an authoritative absence); failing systems are excluded and the routes rebuilt (at most 6 rounds).
        var (anchored,servable)=Verifier(packDirectory,galaxyRoot,pack,candidates.Where(c=>c.Populated).Select(c=>c.Address).ToHashSet());
        var excluded=new HashSet<ulong>(permits);var dropped=new List<ulong>();
        NpcRouteSet set;
        for(var round=0;;round++)
        {
            set=NpcCarrierRouteBuilder.Build(candidates,excluded.Contains,Name,new NpcBuildOptions(seed,DefaultEpoch,now,10,corpus,reserved,
                StopAllowed:system=>servable(system)&&anchored(system)),
                GeneratorVersion+"; economy pack "+Path.GetFileName(Path.GetFullPath(packDirectory).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar))
                +(index is not null&&File.Exists(index)?" + body pack index":"")+(corpus is null?"":" + name corpus"));
            var failing=set.Routes.SelectMany(r=>r.Stops).Select(s=>s.System).Distinct().Where(s=>!servable(s)||!anchored(s)).ToArray();
            if(failing.Length==0)break;
            if(round>=5){set=set with{Source=set.Source+"; UNVERIFIED stops left (skipped at serving): "+string.Join(",",failing)};break;}
            foreach(var system in failing){excluded.Add(system);dropped.Add(system);}
        }
        if(dropped.Count>0)set=set with{Source=set.Source+"; dropped stops without an anchor or document: "+string.Join(",",dropped)};
        if(output is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
            var temporary=output+".tmp";
            File.WriteAllText(temporary,NpcCarrierRoutes.Write(set),new UTF8Encoding(false));
            File.Move(temporary,output,true);
        }
        return set;
    }

    /// <summary>
    /// The server's own stop checks on standalone readers of the given packs: a carrier anchor (NativeCarrierManagement.VisitorPose with the
    /// body-site sidecar, the RPC18 marker rule and the galaxy body pack) and a servable starsystem document (a pack system, or one the pack
    /// authoritatively lacks: the minimal document).
    /// </summary>
    /// <remarks>Bounded memory (the game PC is memory-constrained): no economy-pack shard is read (the beacon rule from the sidecar, as
    /// NativeCarrierVendor.Markers falls back to; a populated digest system is a pack system; a deep-space one needs only the pack's shard
    /// listing), and the body pack reader gets a small cache.</remarks>
    internal static (Func<ulong,bool> Anchored,Func<ulong,bool> Servable) Verifier(string packDirectory,string? galaxyRoot,EconomyPack pack,IReadOnlySet<ulong> populated)
    {
        var catalog=new NativeStarsystemCatalog(packDirectory);
        var galaxy=galaxyRoot is null?null:new Galaxy.GalaxyStore(galaxyRoot,null,16L<<20,4L<<20);
        var management=new NativeCarrierManagement(catalog.OpenPack,()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds(),_=>{},
            system=>catalog.OpenPack() is {} source?catalog.Sidecar(source,system):null)
        {GalaxyBodies=galaxy is null?null:galaxy.GetBodies};
        bool Anchored(ulong system){try{return management.VisitorPose(NpcCarrierRoutes.IdBase,system,0) is not null;}catch(Exception error)when(error is not OutOfMemoryException){return false;}}
        bool Servable(ulong system)
        {
            try{return populated.Contains(system)||pack.AbsenceIsAuthoritative(system);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return false;}
        }
        return (Anchored,Servable);
    }

    // ---- world events and Local News (NEWS-STATS.md section 5) ----

    /// <summary>How far back a Local News read derives NPC carrier events (POLICY: two days; older visits are no longer news).</summary>
    internal const long EventWindowSeconds=2*86400;
    internal const int MaximumEvents=12;

    /// <summary>
    /// The NPC carrier arrivals at and departures from <paramref name="system"/> in the last <see cref="EventWindowSeconds"/> as world events,
    /// derived from the pure schedule when the system's Local News is read (no background thread; the log ignores an id it already has).
    /// Ids name the occurrence: carrier id, cycle and visit, so a re-derived event is the same event. Kinds carrier.npc.arrived (System = the
    /// arrival system; payload name, callsign, from) and carrier.npc.departed (System = the system left; payload to); thread per carrier, so
    /// its departure replaces its arrival story. Time = the arrival (departure + 72 s) or the departure. Stops the carrier is not listed at
    /// (no anchor, permit) give no event. Newest <see cref="MaximumEvents"/> only.
    /// </summary>
    internal IReadOnlyList<WorldEvent> Events(ulong system,long now)
    {
        if(fleet is not {} source)return [];
        var output=new List<WorldEvent>();
        foreach(var carrier in source.Touching(system))
            foreach(var visit in NpcCarrierSchedule.Between(carrier.Plan,carrier.Index,now-EventWindowSeconds-NativeCarrierManagement.JumpSeconds,now+1))
            {
                var route=carrier.Route;
                if(route.Stops[visit.Stop].System!=system||VisitPose(carrier,visit.Cycle,visit.Index) is null)continue;
                var payload=new List<(string,object?)>{("name",carrier.Carrier.Name),("callsign",carrier.Carrier.Callsign),("thread","carrier:npc:"+carrier.Carrier.Id)};
                if(visit.Arrival<=now&&visit.Arrival>=now-EventWindowSeconds)
                    output.Add(new(WorldEventLog.Id(WorldEventKinds.NpcCarrierArrived,carrier.Carrier.Id,visit.Cycle,visit.Index),visit.Arrival,WorldEventKinds.NpcCarrierArrived,
                        system,[],[],"",WorldEventLog.Payload([..payload,("from",route.Stops[visit.PreviousStop].System)])));
                if(visit.Departure<=now&&visit.Departure>=now-EventWindowSeconds)
                    output.Add(new(WorldEventLog.Id(WorldEventKinds.NpcCarrierDeparted,carrier.Carrier.Id,visit.Cycle,visit.Index),visit.Departure,WorldEventKinds.NpcCarrierDeparted,
                        system,[],[],"",WorldEventLog.Payload([..payload,("to",route.Stops[visit.NextStop].System)])));
            }
        return output.OrderByDescending(e=>e.Time).ThenBy(e=>e.Id,StringComparer.Ordinal).Take(MaximumEvents).ToArray();
    }

    /// <summary>
    /// The next NPC carrier arrivals and departures of <paramref name="system"/> (48 h, at most 3) as one short Local News item (title, text),
    /// English or Russian; null when there are none. POLICY: the schedule query of the chat commands, shown at the station.
    /// </summary>
    internal (string Title,string Text)? NewsSchedule(ulong system,long now,bool russian,Func<ulong,string> name)
    {
        if(fleet is not {} source)return null;
        var lines=new List<string>();
        foreach(var e in source.Upcoming(system,now,now+48*3600,24))
        {
            var visit=NpcCarrierSchedule.Locate(e.Carrier.Plan,e.Carrier.Index,e.Arrival?e.Time:e.Time-1);
            if(VisitPose(e.Carrier,visit.Cycle,visit.Index) is null)continue;
            var at=DateTimeOffset.FromUnixTimeSeconds(e.Time).UtcDateTime;
            // No ':' in Local News free text (NativeNewsServices.LocalText turns it into " -"), so times read "14.30 UTC".
            var when=(at.Date==DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.Date?"":at.ToString("dd MMM ",CultureInfo.InvariantCulture).ToUpperInvariant())
                +at.ToString("HH'.'mm",CultureInfo.InvariantCulture)+" UTC";
            var carrier=e.Carrier.Carrier.Name+" ("+e.Carrier.Carrier.Callsign+")";
            lines.Add(russian
                ?when+" - "+carrier+(e.Arrival?" прибывает из системы ":" отправляется в систему ")+name(e.Other.System)
                :when+" - "+carrier+(e.Arrival?" arrives from ":" departs for ")+NativeNewsLanguage.Name(name(e.Other.System),false));
            if(lines.Count==3)break;
        }
        if(lines.Count==0)return null;
        return (russian?"Расписание флотоносцев":"Fleet Carrier Schedule",string.Join("\n",lines));
    }

    // ---- schedule texts (chat commands; plain text, short) ----

    /// <summary>"/carriers [system]": carriers here now and the next arrivals and departures (48 h).</summary>
    internal string DescribeSystem(ulong system,long now,Func<ulong,string> name)
    {
        if(fleet is not {} source)return "NPC carrier routes are not loaded.";
        var text=new StringBuilder();
        var here=Sites(system,now,_=>"",0).Where(s=>s.Incoming is null).Select(s=>source.ById(s.Id)).OfType<NpcCarrierRef>().ToArray();
        text.Append("NPC carriers in ").Append(name(system)).Append(": ");
        if(here.Length==0)text.Append("none\n");
        else
        {
            text.Append('\n');
            foreach(var carrier in here)
            {
                var position=source.Position(carrier,now);
                text.Append("- ").Append(Label(carrier)).Append(" leaves for ").Append(name(position.Next.System)).Append(' ').Append(When(position.Visit.Departure,now)).Append('\n');
            }
        }
        var events=source.Upcoming(system,now,now+48*3600,12);
        text.Append("Next 48 h:");
        if(events.Count==0)text.Append(" no arrivals or departures.");
        foreach(var e in events)
            text.Append('\n').Append(When(e.Time,now)).Append(' ').Append(e.Arrival?"arrives ":"departs ").Append(Label(e.Carrier))
                .Append(e.Arrival?" from ":" to ").Append(name(e.Other.System));
        return text.ToString();
    }

    /// <summary>"/route &lt;callsign or name&gt;": where the carrier is and its next stops with times.</summary>
    internal string DescribeCarrier(NpcCarrierRef carrier,long now,Func<ulong,string> name,int count=6)
    {
        if(fleet is not {} source)return "NPC carrier routes are not loaded.";
        var position=source.Position(carrier,now);
        var text=new StringBuilder();
        text.Append(Label(carrier)).Append(" (route ").Append(carrier.Route.Id).Append(", ").Append(carrier.Route.Stops.Length).Append(" stops)\n");
        text.Append(position.Jumping?"Jumping to ":"Now at ").Append(name(position.Jumping?position.Next.System:position.Stop.System));
        if(!position.Jumping)text.Append(", leaves ").Append(When(position.Visit.Departure,now));
        foreach(var visit in source.NextStops(carrier,now,count).Skip(1))
            text.Append('\n').Append(name(carrier.Route.Stops[visit.Stop].System)).Append(": ").Append(When(visit.Arrival,now)).Append(" to ").Append(When(visit.Departure,now));
        return text.ToString();
    }

    internal static string Label(NpcCarrierRef carrier)=>carrier.Carrier.Name+" "+carrier.Carrier.Callsign;

    /// <summary>A time as "HH:mm UTC (in 3 h 20 min)" / "(12 min ago)"; dates beyond today as "dd MMM HH:mm UTC".</summary>
    internal static string When(long time,long now)
    {
        var at=DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime;var today=DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime.Date;
        var stamp=at.Date==today?at.ToString("HH:mm",CultureInfo.InvariantCulture):at.ToString("dd MMM HH:mm",CultureInfo.InvariantCulture);
        var delta=Math.Abs(time-now);
        var span=delta>=86400?(delta/86400)+" d "+(delta%86400/3600)+" h":delta>=3600?(delta/3600)+" h "+(delta%3600/60)+" min":(delta/60)+" min";
        return stamp+" UTC ("+(time>=now?"in "+span:span+" ago")+")";
    }

    private static string N(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
}
