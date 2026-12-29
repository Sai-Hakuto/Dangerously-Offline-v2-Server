using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The data authority of one commander. The game's own HTTP-style requests arrive here inside the process and each gets one reply;
/// nothing listens on a socket and nothing is passed on to a remote or official service.
/// </summary>
public sealed partial class OfflineGameData : INativeGameData, ITerminalSource
{
    private readonly StateStore store; // the workspace state: every data call is one transaction on it
    /// <summary>server.json online.bank.paymentMission (default on): an overdue loan assigns the payment mission.</summary>
    private readonly bool paymentMission;
    /// <summary>The name a client journal reported for a system (galaxy store discoveries overlay, in memory: no shard read); null: none.</summary>
    private string? ReportedName(ulong system)=>universe?.ReportedSystem(system).Name;
    /// <summary>Display names for the terminal (wallet places, events, reads) from this session's catalogs.</summary>
    private readonly TerminalNames terminalNames;
    private sealed class TerminalNames(OfflineGameData data) : ITerminalNames
    {
        public IReadOnlyList<TerminalHuntSite>? HuntSites(ulong system)=>data.starsystems.HuntSites(system);
        public string? System(ulong address)
        {
            // OpenedPack, never OpenPack: the open is not synchronized and terminal reads run beside data calls (the board warm-up's rule).
            // Names are per-row reads: loaded or small shards only, then the route catalogue's in-memory names; a large shard is never loaded for a name.
            try
            {
                if(data.starsystems.OpenedPack?.SystemIfCheap(address)?.Name is {Length:>0} name)return name;
                if(data.markets.OpenPack()?.SystemIfCheap(address)?.Name is {Length:>0} market)return market;
                if(data.carrierRoutes.Catalog is {} catalog&&catalog.Row(address) is {} row&&catalog.Name(row) is {Length:>0} listed)return listed;
                // A system only a client journal named (an unpopulated system being colonised): the discoveries overlay, in memory.
                return data.ReportedName(address);
            }
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
        }
        public string? Station(ulong system,ulong market)
        {
            // The commander's colony markets first (port, hub, construction site: not in any pack), then the packs; people's names, never a panel key.
            if(NativeColonies.IsColonyMarket(market))
            {
                if(data.colonyPorts.FirstOrDefault(port=>port.MarketId==market) is {} port)return port.Name;
                if(data.colonyHubs.FirstOrDefault(hub=>hub.Site.MarketId==market) is {Site:{} hub})return Economy.ColonyDepots.DisplayName(hub.Name);
            }
            try{return Economy.ColonyDepots.DisplayName(data.starsystems.OpenedPack?.SystemIfCheap(system)?.Market(market)?.Name??data.markets.OpenPack()?.SystemIfCheap(system)?.Market(market)?.Name) is {Length:>0} name?name:null;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
        }
        public string? Faction(ulong id)
        {
            // The commander's own records answer first (TerminalApi.FactionName); this table is only read when its shard costs nothing.
            try{return data.starsystems.OpenedPack?.SystemIfCheap(Economy.FactionIdentity.HomeSystem(id)) is null?null:data.starsystems.Factions(Economy.FactionIdentity.HomeSystem(id))?.FirstOrDefault(faction=>faction.Id==id)?.Name;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException){return null;}
        }
        public double? MarketDistanceLs(ulong system,ulong market)
        {
            // The colony markets carry their own distance; then the packs, cheap shards only (the event diff calls this inside a commit).
            if(NativeColonies.IsColonyMarket(market))return data.colonyPorts.FirstOrDefault(port=>port.MarketId==market)?.DistanceLs;
            try{return (data.markets.OpenPack()?.SystemIfCheap(system)?.Market(market)??data.starsystems.OpenedPack?.SystemIfCheap(system)?.Market(market))?.Distance is {} ls&&ls>0?ls:null;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
        }
        public bool HasBlackMarket(ulong system,ulong market)
        {
            try{return (data.markets.OpenPack()?.SystemIfCheap(system)??data.starsystems.OpenedPack?.SystemIfCheap(system))?.Market(market)?.HasBlackMarket==true;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return false;}
        }
        public bool HasBlackMarket(ulong system,ulong market,bool lawAndDisorder)
        {
            if(!lawAndDisorder)return HasBlackMarket(system,market);
            // The system the market routes read (store stations, BGS overlay), so the terminal and market/list agree.
            try{return data.markets.SystemInfo(system) is {} found&&Economy.EconomyTrade.PlacedBlackMarkets(found,true).Market(market)?.HasBlackMarket==true;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return false;}
        }
        public NativeBankStation? BankStationIfCheap(ulong system,ulong market)
        {
            try{if(data.markets.OpenPack()?.SystemIfCheap(system) is null||data.starsystems.OpenedPack?.SystemIfCheap(system) is null)return null;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
            return BankStation(system,market);
        }
        /// <summary>The bank's inputs: the market-data pack's station and controlling faction (its government and pending states), the served
        /// faction table's id and current states (BGS and conflict overlays included).</summary>
        public NativeBankStation? BankStation(ulong system,ulong market)
        {
            try
            {
                if(data.markets.OpenPack()?.GetSystem(system) is not {} economy||economy.Market(market) is not {} station)return null;
                var controller=economy.Factions.FirstOrDefault(faction=>faction.Name==station.ControllingFaction);
                var served=data.starsystems.Factions(system)?.FirstOrDefault(faction=>faction.Name==station.ControllingFaction);
                var states=served?.States is {Count:>0} current?current:controller is null?[]:controller.ActiveStates.Count>0?controller.ActiveStates:[controller.State];
                return new(system,economy.Name,market,station.Name,station.Type,served?.Id??0,station.ControllingFaction,
                    station.Government.Length>0?station.Government:controller?.Government??"",station.PrimaryEconomy,states,controller?.PendingStates??[]);
            }
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException){return null;}
        }
    }
    /// <summary>The personal terminal's read API for this session's commander (TerminalConcept API-CONTRACT.md; Kind "overlay" of the game link).
    /// The account is this session's, never one named in the request.</summary>
    public Task<GameLinkReply> TerminalAsync(TerminalApi api,GameLinkRequest request)=>api.HandleAsync(accountId,request,this);
    Task<T> ITerminalSource.ReadAsync<T>(Func<DatabaseState,T> read)=>store.Read(state=>read(ObservePermitResources(state)));
    /// <summary>A terminal action: serialized with the native data calls (the call gate, then the store transaction, the order InvokeAsync and the
    /// live grant use); never takes the world gate.</summary>
    async Task<T> ITerminalSource.UpdateAsync<T>(Func<DatabaseState,T> update)
    {
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try{return await store.Update(state=>update(ObservePermitResources(state))).ConfigureAwait(false);}
        finally{calls.Release();}
    }
    /// <summary>The longest the reputation read waits for the game's data calls before it answers state_busy.</summary>
    private static readonly TimeSpan TerminalFactionsWait=TimeSpan.FromSeconds(2);
    /// <summary>The reputation read's one lookup: the shard is loaded outside every gate (EconomyPack locks itself), the table is built under the call gate (the catalog is not
    /// synchronized) and never under the store transaction.</summary>
    async Task<IReadOnlyList<Economy.StarsystemFaction>?> ITerminalSource.SystemFactionsAsync(ulong system)
    {
        try{starsystems.OpenedPack?.GetSystem(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
        if(!await calls.WaitAsync(TerminalFactionsWait).ConfigureAwait(false))throw new TimeoutException("The game's data calls hold the gate.");
        try{return starsystems.Factions(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException){return null;}
        finally{calls.Release();}
    }
    private NativeCrisisBoard? crisisBoard;
    NativeCrisisBoard? ITerminalSource.CrisisBoard=>crisisBoard;
    private NativeRouteFinder? routeFinder;
    private NativeRouteIndexHost? routeIndexHost;
    /// <summary>The mission context index (docs/MISSION-LOGIC-SPEC.md section 6, slice 0: read-only, no family reads it): the shared static layer and
    /// this world's view of it (BGS and live states, own colony, the war list).</summary>
    private MissionContextHost? contextHost;
    private MissionContextSource? contextSource;
    internal MissionContextIndex? ContextIndex=>contextSource?.Index;
    /// <summary>The populated-system grid the pirate sectors read (online.economy.colonyPiracy): the mission neighbour source.</summary>
    private NativeMissionNeighbours? piracyNeighbours;
    NativeRouteFinder? ITerminalSource.RouteFinder=>routeFinder;
    /// <summary>Powerplay for the terminal's pledge and leave actions (§0 D3): only with an active Powerplay pack.</summary>
    Func<uint,bool>? ITerminalSource.PowerServed=>powerplay.RankTable() is null?null:powerplay.Serves;
    NativePowerplayRanks.Table? ITerminalSource.PowerRanks=>powerplay.RankTable();
    bool ITerminalSource.CarrierServed=>true;
    /// <summary>Test seam: the pushes the last committed terminal carrier call queued (sent only on a live push channel).</summary>
    internal IReadOnlyList<(string Name,string Payload)> TerminalCallPushes{get;private set;}=[];
    /// <summary>A terminal carrier call: the owned-carrier pre-pass (jumps, route, NPC trade, deliveries) before and after it inside one store transaction,
    /// serialized with the game's data calls; the carrier pushes go out after the commit, as for <see cref="CarrierRouteCall{T}"/>. A throw writes nothing.</summary>
    async Task<T> ITerminalSource.CarrierAsync<T>(Func<DatabaseState,AccountState,TerminalCarrierServices,T> call)
    {
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var pushes=new List<(string Name,string Payload)>();
            var services=new TerminalCarrierServices(carrierRoutes,carrierOrders,terminalNames.System,carrierManagement,pushes,carrierContracts);
            var result=await store.Update(state=>
            {
                var account=Account(state);
                pushes.Clear();   // a retried transaction starts again from nothing
                var worldMark=WorldEventSources.Mark(account);   // what this pass resolves is not visible to the next data call's mark
                ObserveOwnedCarrier(account);
                var value=call(state,account,services);
                ObserveOwnedCarrier(account);
                ObserveWorld(state,account,worldMark);
                return value;
            }).ConfigureAwait(false);
            OfflinePushHub.Current?.Carrier.Commit();
            TerminalCallPushes=pushes;
            // The call's own pushes (a carrier call that scheduled a jump: carrierUpdated), sent after the commit as the chat command sends them; never throws.
            if(OfflinePushHub.Current is {} hub)
                foreach(var (name,payload) in pushes)
                {
                    try{hub.Push(name,payload);}
                    catch(Exception error)when(error is not OutOfMemoryException)
                    {OfflineDiagnostics.Current?.Write("error","terminal","terminal.push.failed","A terminal carrier call push could not be sent.",new Dictionary<string,string?>{["push"]=name},error);}
                }
            return result;
        }
        finally{calls.Release();}
    }
    NativeGuardProbeServices? ITerminalSource.Guard=>GuardProbe;
    /// <summary>A terminal guard request (the Гард tab): under the call gate, which every data call holds from its Discard to its Flush, so the
    /// request's stage and commit are never split by a dispatch. No store transaction: the intent lives in memory only.</summary>
    async Task<T> ITerminalSource.GuardAsync<T>(Func<NativeGuardProbeServices,T> call)
    {
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try{return call(GuardProbe);}
        finally{calls.Release();}
    }
    NativeNavigatorServices? ITerminalSource.Navigator=>Navigator;
    /// <summary>The navigator (TEST server only, internal switch EDO_NAVIGATOR=1): the executor's poll route and the terminal's nav endpoints.</summary>
    internal NativeNavigatorServices Navigator { get; }

    /// <summary>The navigator's view of this session's catalogues: the galaxy store's stations, settlements and bodies (pads from the store, else the
    /// economy pack; an economy pack row without pads counts as unknown), the economy pack's markets the store lacks, and the route catalogue's names.</summary>
    private sealed class NavigatorWorld(OfflineGameData data) : INavigatorWorld
    {
        public string? SystemName(ulong system)
        {
            try{return data.terminalNames.System(system)??data.universe?.GetSystem(system)?.Name;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
        }
        public IReadOnlyList<NavigatorPlace>? Places(ulong system)
        {
            try
            {
                var economy=data.markets.OpenPack()?.GetSystem(system);
                var galaxy=data.universe?.GetSystem(system);
                // POLICY: a carrier fault never hides the stations and bodies (logged, the list goes without carriers).
                List<NavigatorPlace> carriers=[];
                try{carriers=Carriers(system);}
                catch(Exception error)when(error is not OutOfMemoryException)
                {OfflineDiagnostics.Current?.Write("warning","navigator","nav.carriers.failed","The navigator's carrier list could not be built.",exception:error);}
                if(economy is null&&galaxy is null)return carriers.Count>0?carriers:null;
                var places=new List<NavigatorPlace>(carriers);var seen=new HashSet<ulong>(carriers.Select(carrier=>carrier.Id));
                var surface=data.universe?.GetSettlements(system).Select(station=>station.MarketId).ToHashSet()??[];
                NavigatorPads? EconomyPads(Economy.EconomyMarket? market)=>market is {} m&&m.Pads.Large+m.Pads.Medium+m.Pads.Small>0?new(m.Pads.Small,m.Pads.Medium,m.Pads.Large):null;
                // The commander's colonisation hubs: the galaxy store learns a hub from the owner's own Docked event, whose DistFromStarLS is 0 (owner journals
                // 2026-11-16, the megaship and the carrier alike), and the hub's pack market carries |position| in its FRAME body. The hub's own pose gives the
                // distance from the arrival star instead (HubDistance; null when its frame body's distance is unknown).
                var hubs=data.colonyHubs.Where(hub=>hub.System==system).GroupBy(hub=>hub.Site.MarketId).ToDictionary(group=>group.Key,group=>group.First().Site);
                // By market id, or by the megaship's name: a journal-learned row may carry an older market id of the same hub (its band can move).
                var hubNames=hubs.Values.GroupBy(hub=>hub.Name,StringComparer.OrdinalIgnoreCase).ToDictionary(group=>group.Key,group=>group.First(),StringComparer.OrdinalIgnoreCase);
                double? Distance(ulong market,string? name,double? known)=>hubs.TryGetValue(market,out var hub)
                    ||name is {} text&&text.StartsWith(Economy.ColonyDepots.ShipNamePrefix,StringComparison.Ordinal)&&hubNames.TryGetValue(text,out hub)?HubDistance(hub,system):known;
                foreach(var station in data.universe?.GetStations(system)??[])
                {
                    if(station.Carrier||station.IsConstructionDepot==true||string.IsNullOrWhiteSpace(station.StationName)||NativeColonies.IsColonyMarket(station.MarketId)
                        ||!seen.Add(station.MarketId))continue;
                    var pads=station.LandingPads is {} p?new NavigatorPads(p.Small,p.Medium,p.Large):EconomyPads(economy?.Market(station.MarketId));
                    places.Add(new(surface.Contains(station.MarketId)||station.Surface==true?NavigatorProtocol.KindSettlement:NavigatorProtocol.KindStation,station.MarketId,
                        station.StationName!,station.StationType??station.TypeDisplay,Distance(station.MarketId,station.StationName,station.DistFromStarLS),pads,station.BodyId,station.BodyName));
                }
                // The commander's colony (docs/COLONISATION-PUBLISH-CRASH.md): the published port, the construction site and the megaship as the documents serve
                // them (the galaxy store no longer learns them from journals, NativeColonies.IsColonyMarket). Names stay the game's own (the executor matches them;
                // the terminal shows NavDisplayName). Snapshots (volatile, replaced whole by the dispatch).
                foreach(var port in data.colonyPorts)
                    if(port.System==system&&seen.Add(port.MarketId))
                    {
                        var (_,stationType,_,_,_)=Economy.ColonyDepots.Shape(port.Template);var (large,medium,small)=Economy.ColonyDepots.Pads(port.Template);
                        places.Add(new(NavigatorProtocol.KindStation,port.MarketId,port.Name,stationType,port.DistanceLs>0?port.DistanceLs:null,new(small,medium,large),null,null));
                    }
                foreach(var (hubSystem,hub) in data.colonyHubs)
                    // A finished orbital installation or Horizons hub has no pads (not a place to dock at; both are listed by the market loop below);
                    // a finished Odyssey settlement and a surface depot are settlements.
                    if(hubSystem==system&&hub.Facility is not {Settlement:false}&&seen.Add(hub.MarketId))
                        // EVIDENCE (owner journal 2026-11-16, Docked at the megaship): LandingPads Small 8, Medium 8, Large 16. The depot shape: POLICY one of each.
                        places.Add(new(hub.Planetary?NavigatorProtocol.KindSettlement:NavigatorProtocol.KindStation,hub.MarketId,hub.Name,
                            hub.Megaship?"MegaShip":hub.Facility is not null?"OnFootSettlement":hub.Planetary?"PlanetaryConstructionDepot":"SpaceConstructionDepot",
                            HubDistance(hub,system),hub.Megaship?new(8,8,16):hub.Facility is {} shape?new(shape.Pads.Small,shape.Pads.Medium,shape.Pads.Large):new(1,1,1),null,null));
                foreach(var market in economy?.Markets??[])
                {
                    if(market.IsFleetCarrier||string.IsNullOrWhiteSpace(market.Name)||!seen.Add(market.MarketId))continue;
                    places.Add(new(market.IsSurface?NavigatorProtocol.KindSettlement:NavigatorProtocol.KindStation,market.MarketId,market.Name,market.Type,
                        Distance(market.MarketId,market.Name,market.Distance>0?market.Distance:null),EconomyPads(market),null,null));
                }
                foreach(var body in data.universe?.GetBodies(system)??[])
                {
                    if(body.BodyType is not ("Planet" or "Star")||string.IsNullOrWhiteSpace(body.BodyName))continue;
                    places.Add(new(NavigatorProtocol.KindBody,body.BodyId,body.BodyName!,body.PlanetClass??body.StarType??body.BodyType,body.DistanceFromArrivalLS,null,body.BodyId,null));
                }
                return places;
            }
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
        }
        /// <summary>
        /// The fleet carriers the game lists in <paramref name="system"/> for this session's commander, as the starsystem document and fleetcarrier/system
        /// serve them: the owned carriers parked there (never the incoming listing of a jump that has not completed), the NPC shuttle carriers parked there
        /// (incoming ones skipped) and the synthetic players' carriers. Pads: the carrier's fixed set. Distance: the site's when known, else the frame body's
        /// distance from the arrival star (body pack), else |position| / c in the body-0 frame; null when the frame body's distance is unknown.
        /// <para>Thread: the terminal calls this outside the call gate, so it reads snapshots only: <see cref="ownedCarriers"/> (any system) and
        /// <see cref="navVisitors"/> (the NPC and synthetic carriers of the commander's current system, taken by the dispatch pre-pass under the gate,
        /// whose sources are not synchronized). Another system lists the owned carriers only (it is "next phase" for travel anyway).</para>
        /// </summary>
        private List<NavigatorPlace> Carriers(ulong system)
        {
            var list=new List<NavigatorPlace>();var seen=new HashSet<ulong>();
            Dictionary<uint,double>? bodyLs=null;
            double? Distance(Economy.SyntheticCarrierSite site)
            {
                if(site.Distance is double known&&double.IsFinite(known)&&known>=0)return known;
                var frame=site.BodyAddress==0||site.BodyAddress==system?0u:(uint)(site.BodyAddress>>55);
                if(frame==0)
                    return site.Position is {Length:3} p&&p.All(double.IsFinite)?Math.Sqrt(p[0]*p[0]+p[1]*p[1]+p[2]*p[2])/NativeCarrierVendor.LightSecond:null;
                bodyLs??=(data.universe?.GetBodies(system)??[]).Where(body=>body.DistanceFromArrivalLS is double d&&double.IsFinite(d))
                    .GroupBy(body=>body.BodyId).ToDictionary(group=>group.Key,group=>group.First().DistanceFromArrivalLS!.Value);
                return bodyLs.TryGetValue(frame,out var ls)?ls:null;
            }
            void Add(Economy.SyntheticCarrierSite site,string? vanity,string owner,string? docking)
            {
                if(site.Incoming is not null||site.MarketId==0||string.IsNullOrWhiteSpace(site.Callsign)||!seen.Add(site.MarketId))return;
                list.Add(new(NavigatorProtocol.KindCarrier,site.MarketId,NavigatorCarrier.Name(vanity,site.Callsign),"FleetCarrier",Distance(site),NavigatorCarrier.Pads,
                    null,null,site.Callsign,owner,docking));
            }
            foreach(var mine in data.ownedCarriers)
                if(mine.System==system)Add(mine.Site,mine.Name,mine.Squadron?NavigatorCarrier.Squadron:NavigatorCarrier.Own,null);
            if(data.navVisitors is {} visitors&&visitors.System==system)
                foreach(var visitor in visitors.Carriers)Add(visitor.Site,visitor.Vanity,visitor.Owner,visitor.Docking);
            return list;
        }
        /// <summary>A colonisation hub's distance from the arrival star: in the star frame (body address 0 or the system's) |position| / c (the claim's
        /// DistanceLs); in a body frame that body's distance from the arrival star (the galaxy store's bodies), else null (unknown: the terminal shows none).</summary>
        private double? HubDistance(Economy.ColonyDepotSite hub,ulong system)
        {
            if(hub.BodyAddress==0||hub.BodyAddress==system||hub.BodyAddress>>55==0)return double.IsFinite(hub.DistanceLs)&&hub.DistanceLs>=0?hub.DistanceLs:null;
            var frame=(uint)(hub.BodyAddress>>55);
            return (data.universe?.GetBodies(system)??[]).FirstOrDefault(body=>body.BodyId==frame)?.DistanceFromArrivalLS is double ls&&double.IsFinite(ls)&&ls>=0?ls:null;
        }

        public IReadOnlyList<NavigatorSystemHit>? Search(string query,ulong from,int limit)
        {
            if(data.carrierRoutes.Catalog is not {} catalog)return null;
            (double X,double Y,double Z)? origin=catalog.Row(from) is {} row?catalog.Coords(row):null;
            return catalog.Search(query,origin,limit).Select(hit=>new NavigatorSystemHit(catalog.Address(hit.Row),catalog.Name(hit.Row),origin is null?null:hit.DistanceLy)).ToArray();
        }
    }
    NativeWalletJournal? ITerminalSource.Journal=>store.WalletJournal;
    bool ITerminalSource.PaymentMission=>paymentMission;
    ITerminalNames ITerminalSource.Names=>terminalNames;
    /// <summary>The commander's last journal places (T-124: the Missions tab's groups); memory only, fed by the journal uploads.</summary>
    private readonly NativeCommanderPlaces places=new();
    NativeCommanderPlaces? ITerminalSource.Places=>places;
    private NativeLocalPlayerInformation? lastPlayer; // last RPC14 player information read from the store (Volatile access)
    private readonly string accountId; // the one account this data source serves
    private readonly NativeReferenceLibrary references; // staged definition documents (native-resources)
    /// <summary>The 4.5 definition documents (native-resources-337337, docs/v2/V2-CONTENT.md), served to 337337 commanders before <see cref="references"/>.</summary>
    private readonly NativeReferenceLibrary lawAndDisorderReferences;
    /// <summary>Hunting grounds (EDO_TW_HUNTING, off by default; docs/TW-WAR-BOARDS-SPEC.md section 14): extra rows of the served region list. Null: off.
    /// Settable for tests; the war escalation lifecycle (section 15) adds and removes grounds through <see cref="NativeHuntingGrounds.Store"/>.</summary>
    internal NativeHuntingGrounds? HuntingGrounds{get;set;}
    /// <summary>The war escalation lifecycle (EDO_TW_ESCALATION, off by default; docs/TW-WAR-BOARDS-SPEC.md section 15): one engine per workspace and process. Null: off.</summary>
    internal NativeThargoidEscalation? Escalation{get;private set;}
    private readonly NativeThargoidWar? directedWar;
    internal NativeThargoidWar SessionWar=>directedWar??Escalation?.War??NativeThargoidWar.FromEnvironment();
    private INativeEscalationWorld? escalationWorld;
    /// <summary>Test seam: count this host's effort into <paramref name="engine"/> (EDO_TW_ESCALATION itself is read once per process).</summary>
    internal void UseEscalation(NativeThargoidEscalation engine,INativeEscalationWorld world){escalationWorld=world;Escalation=engine;}
    /// <summary>The escalation effort a data call (AX kills) and a mission call (TW turn-ins) staged: dropped at each store attempt, counted after the commit.</summary>
    private readonly NativeEscalationEffortBuffer dataEfforts=new(),missionEfforts=new();
    /// <summary>The permit systems the seeding skips (staged reference, else the commander's imported catalogue), refreshed inside a data call's transaction.</summary>
    private volatile IReadOnlySet<ulong> escalationPermits=new HashSet<ulong>();
    private long escalationPermitsAt;
    private readonly HotNativeReadModule readModules; // loader of the replaceable business module (native-business)
    private readonly NativeMarketServices markets;
    private readonly ShipyardCatalogue shipyard;
    private readonly NativeJournalArchive journals; // receipts of the journal uploads
    private readonly bool sharedMode; // a shared world directory was given
    private readonly SharedGalaxyStore? galaxy; // the shared galaxy, in shared mode only
    private readonly NativeStarsystemCatalog starsystems;
    /// <summary>The background simulation (BGS.md, env EDO_BGS / EDO_BGS_TICK); null when disabled.</summary>
    private readonly NativeBgsServices? bgs;
    /// <summary>Commander interventions (EDO_INTERVENTION, docs/factions/INTERVENTION-SPEC.md; null: off): the "/intervene" command and the mission side.</summary>
    private readonly NativeInterventions? interventions;
    /// <summary>The live state schedule (server.json online.economy.liveStates, docs/ECONOMY-LIVE.md); null: off.</summary>
    private readonly NativeLiveStates? live;
    private readonly NativeDirector? director;
    private readonly NativeBeaconEvents beaconEvents;
    private readonly NativeDirectorNews? directorNews;
    /// <summary>"Our universe" (GALAXY-STORE.md): body/station packs, economy pack and the players' journal discoveries; null with EDO_GALAXY_PACK=off.</summary>
    private readonly Galaxy.GalaxyStore? universe;
    /// <summary>The Universal Cartographics settled rule per system, kept for the process and warmed off the request path (NativeExplorationSettledCache).</summary>
    private readonly NativeExplorationSettledCache explorationSettled;
    /// <summary>Who discovered community-known bodies (EDO_DISCOVERY_MODE; GALAXY-STORE.md "Deep tier"): the galaxy store's exploration physics and the survey's public bodies.</summary>
    private readonly Galaxy.GalaxyDiscoveryMode discovery;
    /// <summary>Host justice switches (server.json online.justice; FRONTIER-JUSTICE-DESIGN.md slice 1). Local offline sessions use the defaults.</summary>
    private readonly JusticeSettings justice;
    private readonly NativeDailyDigestServices dailyDigest;
    /// <summary>The 4.5 security levels of anarchy-controlled systems for 337337 commanders (EDO_SECURITY_LEVELS_337337; NativeSecurityLevels).</summary>
    private readonly NativeSecurityLevelSource securityLevels;
    private readonly NativeThargoidDigestServices thargoidDigest;
    private readonly NativeSurveyServices survey;
    /// <summary>The honk reveal switch (EDO_HONK_REVEAL / EDO_HONK_REVEAL_UNGATED, read at start; docs/HONK-REVEAL.md). Tests replace it.</summary>
    internal NativeHonkReveal HonkReveal{get;set;}=NativeHonkReveal.FromEnvironment();
    private readonly NativeTreeRequest? treeRequest;
    /// <summary>The honk reveal's pack trust per journal system (system, current system, current key): <see cref="NativeSystemKeys.TreeProven(ulong,ulong,string?)"/>;
    /// tests pass a table and the trust switch.</summary>
    internal Func<ulong,ulong,string?,bool> TreeProven{get;set;}=NativeSystemKeys.TreeProven;
    private readonly NativePowerplayDigestServices powerplay;
    /// <summary>Powerplay S2 rank rewards (power modules, rebuy and weapon cost perks) over the served catalogue and the pack control.</summary>
    private readonly NativePowerplayRewards powerplayRewards;
    private readonly NativeSyntheticPlayers syntheticPlayers;
    private readonly NativeCarrierVendor carrierVendor;
    /// <summary>Owner management of the commander's own carrier (banking, crew, finance, docking, theme, name, jumps; NativeCarrierManagement).</summary>
    private readonly NativeCarrierManagement carrierManagement;
    /// <summary>POLICY (our mod): chat command line on user/textchatlog ("/help", "/carrier come", "/carrier status"; NativeChatCommands, CHAT-COMMANDS.md).</summary>
    private readonly NativeChatCommands chatCommands;
    /// <summary>Guard probe (TEST server only, EDO_GUARD_PROBE=1): /guard intents and the runtime's poll route (NativeGuardProbeServices).</summary>
    internal NativeGuardProbeServices GuardProbe { get; }
    /// <summary>Autopilot probe (TEST server only, EDO_AUTOPILOT_PROBE=1): /autopilot intents and the runtime's poll route (NativeAutopilotProbeServices).</summary>
    internal NativeAutopilotProbeServices AutopilotProbe { get; }
    /// <summary>POLICY mod: the owned carrier's multi-jump routes (CARRIER-ROUTE.md): the system catalogue (built in the background) and the service.</summary>
    private readonly NativeCarrierRouteCatalogSource carrierRouteCatalogs;
    private readonly NativeCarrierRouteService carrierRoutes;
    /// <summary>POLICY mod: the owned carrier's delivery orders (CARRIER-ORDERS.md): the service the chat and the terminal share.</summary>
    private readonly NativeCarrierOrderService carrierOrders;
    /// <summary>Shipyard contracts (CARRIER-CONTRACTS.md; EDO_CARRIER_CONTRACTS).</summary>
    private readonly NativeCarrierContractService carrierContracts;
    /// <summary>Test seam: the shipyard contract service (tests switch it on).</summary>
    internal NativeCarrierContractService CarrierContracts=>carrierContracts;
    /// <summary>The selected commander's owned carriers (personal, squadron) as starsystem markets (system, site); refreshed from the account by every dispatch.</summary>
    private volatile IReadOnlyList<OwnedCarrierSite> ownedCarriers=[];
    /// <summary>The host start: the owned carrier entry's stamp floor while it offers the colonisation contact (EDO_COLONISATION_CARRIER), so a client
    /// holding the document from a run without the contact refetches it.</summary>
    private readonly long colonisationCarrierStamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    /// <summary>The owned carrier's market (System, Site) and, from the confirmed phase of a jump until it executes, its incoming listing in the destination.</summary>
    /// Name and Squadron: the carrier's vanity name and variant (the navigator's carrier list).
    private sealed record OwnedCarrierSite(ulong System,Economy.SyntheticCarrierSite Site,(ulong System,Economy.SyntheticCarrierSite Site)? Incoming=null,
        string Name="",bool Squadron=false);
    /// <summary>The navigator's visiting carriers of one system (NPC shuttle carriers, synthetic players' carriers): site, vanity name, owner word, docking access.</summary>
    private sealed record NavVisitors(ulong System,IReadOnlyList<(Economy.SyntheticCarrierSite Site,string? Vanity,string Owner,string? Docking)> Carriers);
    /// <summary>The visiting carriers of the commander's current system for the navigator's list (TEST server only, <see cref="Navigator"/> enabled): taken
    /// by every dispatch pre-pass under the call gate (<see cref="ObserveNavVisitors"/>), read by the terminal thread; null until the first dispatch.</summary>
    private volatile NavVisitors? navVisitors;
    /// <summary>NPC shuttle carriers (POLICY mod, launcher opt-in EDO_NPC_CARRIERS; NativeNpcCarriers, NPC-CARRIERS.md). Empty until a fleet is loaded.</summary>
    private readonly NativeNpcCarriers npcCarriers=new();
    /// <summary>The RPC18 markers (set at startup) whose nav beacon star facts the HTTP dispatch warms (<see cref="WarmBeaconStars"/>).</summary>
    private NativeSystemPoi? starMarkers;
    /// <summary>Pause between NPC carrier stop warm reads (background, lowest priority: no IO/GC spike).</summary>
    private static readonly TimeSpan StopWarmPause=TimeSpan.FromMilliseconds(20);
    /// <summary>Query fields that name a system in the client's requests (starsystem, commander/hyperspace, factionconflicts, ...).</summary>
    private static readonly string[] SystemFields=["systemAddr","systemAddress","starsystemId","starsystemAddress"];
    /// <summary>
    /// Warms the nav beacon star facts (<see cref="NativeSystemPoi.WarmStars(ulong)"/>) of every system a request names (the client fetches the
    /// target's starsystem document before a jump and sends commander/hyperspace) and of <paramref name="current"/>: off the replication path,
    /// so RPC17 finds them decided. Never fails the call.
    /// </summary>
    private void WarmBeaconStars(IReadOnlyDictionary<string,string> fields,ulong? current)
    {
        if(starMarkers is not {} markers)return;
        try
        {
            foreach(var name in SystemFields)
                if(fields.TryGetValue(name,out var text)&&ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var named))markers.WarmStars(named);
            if(current is {} system and not 0)markers.WarmStars(system);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","data.authority","rpc18.stars.warm.failed","Nav beacon star facts could not be warmed; retried with the next call.",exception:error);}
    }
    /// <summary>The selected commander's colonisation hubs (EDO_COLONISATION; docs/COLONISATION-PLAYABLE-SPEC.md) as starsystem markets; refreshed from
    /// the account by every dispatch and after every colonisation request (ObserveColonies). Calls are serialized.</summary>
    private volatile IReadOnlyList<(ulong System,Economy.ColonyDepotSite Site)> colonyHubs=[];
    /// <summary>The selected commander's established colony ports (slice 2), same refresh; the replication path reads the RPC67 texts built from it.</summary>
    private volatile IReadOnlyList<Economy.ColonyPortSite> colonyPorts=[];
    private readonly NativeColonyPostGeneration colonyPostGeneration=new();
    /// <summary>The dispatching commander's context for the NPC carrier listings (pinned system-key rule, the NPC market aboard, the load-window
    /// withholding); refreshed by every dispatch (ObserveOwnedCarrier). Calls are serialized.</summary>
    private volatile NpcListingContext? npcContext;
    private sealed record NpcListingContext(ulong CurrentSystem,string CurrentKey,ulong Aboard,bool Withhold)
    {
        internal string Key(ulong system)=>system==CurrentSystem&&CurrentKey.Length>0?CurrentKey:NativeSystemKeys.Text(system);
    }
    /// <summary>Systems whose cached documents are stale after a purchase, re-placement or carrier change (a jump: both systems); dropped after the owned carrier is observed.</summary>
    private readonly HashSet<ulong> placedSystems=[];
    private readonly NativeEngineeringServices engineering;
    /// <summary>EDO_TECHBROKER_PRICE_CREDITS test price (null: off), read once per game session.</summary>
    private readonly long? techBrokerPrice;
    private readonly bool techBrokerStore;
    /// <summary>EDO_STORE_IMPORTED_COSMETICS=1: the imported owned cosmetics count as owned in the ARX store (off by default).</summary>
    private readonly bool importedCosmetics;
    /// <summary>The commander's one entitlement source (NativeCosmetics, COSMETICS.md): store owned flags, GET user, RPC14, override 98, equip checks.</summary>
    private readonly NativeCosmetics cosmetics;
    /// <summary>EDO_ONFOOT_INFERRED=1: on-foot operations that write inferred catalogue ids are allowed (off by default, NativeOnFootVendorServices.InferredIds).</summary>
    private readonly bool onFootInferred;
    /// <summary>EDO_TAXI_MOVES_SHIP=1 (B0 test aid, off by default): a taxi or dropship ride to a padded market moves the current ship there (NativeTaxiServices.ShipFollows).</summary>
    private readonly bool taxiMovesShip;
    /// <summary>Alarm mode (EDO_ALARM_MODE, docs/ALARM-MODE.md): the failed-login counter is observed and the rescue is served.</summary>
    private readonly bool alarmMode;
    /// <summary>EDO_TAXI_LONG_RANGE=1 (test switch, off by default): taxi destinations of other systems, long-range bookings and taxi/hyperspace (TAXI.md "Long-range taxi").</summary>
    private readonly bool taxiLongRange;
    private readonly NativeStoreMedia storeMedia;
    /// <summary>The 4.5 ARX store of 337337 commanders (store/*, media/image_dxt_convert; docs/v2/STORE2.md).</summary>
    private readonly NativeStore2Services store2;
    /// <summary>Private tourist-beacon texts (EDO_TOURIST_BEACONS; unset: generic texts).</summary>
    private readonly NativeTouristBeaconTexts beaconTexts = NativeTouristBeaconTexts.FromEnvironment();
    /// <summary>Vista prices from an explicit override, the workspace or the packaged server catalogue.</summary>
    private readonly NativeOrganicsTable organicsTable;
    /// <summary>Construction efforts from pack depots and the staged colonisation catalogue; claim refusals.</summary>
    private readonly NativeColonisationServices colonisation;
    /// <summary>Operations (OPERATIONS.md): screen reads always; lobbies and the recorded solo start with EDO_OPERATIONS (stable host only).</summary>
    private readonly NativeOperationsServices operations;
    /// <summary>The game mode of a commander/login being dispatched (calls are serialized); applied to <see cref="operations"/> after its commit.</summary>
    private string? operationLogin;
    /// <summary>Emulated community goals (initiative/*, digest markers, contribution hooks; COMMUNITY-GOALS.md).</summary>
    private readonly NativeCommunityGoalServices communityGoals;
    /// <summary>Commander statistics (commander/stats; accumulation hooks around every dispatch; NEWS-STATS.md).</summary>
    private readonly NativeCommanderStatistics statistics;
    /// <summary>Wall clock (Unix seconds) of the played-time accrual in <see cref="statistics"/>; read on every dispatch, so a test can freeze it
    /// after construction (whole-second ticks otherwise make a byte-for-byte state comparison across two calls depend on timing).</summary>
    internal Func<long> StatisticsClock{get;set;}=UnixNow;
    /// <summary>Wall clock (Unix seconds) of the starsystem documents (the catalog's clock; default <see cref="UnixNow"/>). A document carries
    /// cacheuntil = now + 9 h, so two reads in different seconds differ byte for byte; a test that compares documents across a reload freezes it.</summary>
    internal Func<long> StarsystemClock{get=>starsystems.Clock;set=>starsystems.Clock=value;}
    /// <summary>Local news, GalNet and GalNet audio from the world and the authorable feed (EDO_NEWS_FEED; NEWS-STATS.md).</summary>
    private readonly NativeNewsServices news;
    /// <summary>Test seam: this session's background simulation (null when EDO_BGS is off).</summary>
    internal NativeBgsServices? BgsServices => bgs;
    private readonly SemaphoreSlim calls = new(initialCount: 1, maxCount: 1); // the call gate: one data call at a time
    /// <summary>
    /// The account as the latest committed (or unchanged) data transaction of this instance left it, with the state file's stamp under that
    /// transaction's lease (<see cref="StateStore.LastUpdate"/>); null before the first one or when another update came in between. The digest
    /// reads (<see cref="DigestRead"/>) answer from it while the state file still carries that stamp. No transaction touches the object again
    /// (each loads a new state); the only writer left is a digest read itself: the daily digest's community-goal markers run the goal generator and
    /// pruning on the commander's goal ledger, so <see cref="DigestRead"/> compares that ledger before and after and, when it changed, drops the
    /// snapshot and answers through the full path, which makes the same change inside a transaction and persists it.
    /// </summary>
    private (AccountState Account, StateStore.FileStamp? Stamp)? digestReader;
    /// <summary>Digest page reads answered without the store transaction (<see cref="DigestRead"/>); a test seam.</summary>
    internal int DigestReads { get; private set; }
    /// <summary>Digest reads that changed the snapshot's goal ledger and were answered by the full path instead (<see cref="DigestRead"/>); a test seam.</summary>
    internal int DigestFallbacks { get; private set; }
    /// <summary>Test seam: the daily digest's community-goal marker provider (default: the community goal service's).</summary>
    internal Func<AccountState, IReadOnlyDictionary<ulong, string>>? DigestInitiatives { get => dailyDigest.Initiatives; set => dailyDigest.Initiatives = value; }
    /// <summary>The faction-id migration plan of the current overlay (built once per session, see NativeFactionIdMigration).</summary>
    private NativeFactionIdMigration.Plan? factionIdPlan;
    private bool loggedIn, selected; // user login and commander login of this session; written under the call gate only
    /// <summary>server/list document prepared outside the store transaction (calls are serialized by <c>calls</c>).</summary>
    private string? directoryDocument;
    private readonly string localPassword = Wire.Secret(); // never changes while the instance lives
    public ulong RunId { get; }
    public OfflineWorldAuthority World { get; }
    /// <summary>The directory document this session's world hands the client (runId, connectionDetails, encryptionKey per role), for the TEST-only
    /// datagram recorder of the server (docs/PACKET-RECORDER-SPEC.md). Null before the user login bound the identity and after disposal.</summary>
    public string? DatagramDirectoryDocument()
    {
        try { return World.DirectoryDocument(); }
        catch (Exception error) when (error is NativeDataException or ObjectDisposedException) { return null; }
    }
    INativeWorldAuthority INativeGameData.World=>World;
    public long SaveCommits { get; private set; }
    public long JournalCommits { get; private set; }
    /// <param name="economyPackDirectory">Offline economy pack for starsystem documents of unsaved systems; null reads EDO_ECONOMY_PACK, "" disables.</param>
    /// <param name="powerplayPackDirectory">Private Powerplay pack (digests + powers/list); null reads EDO_POWERPLAY_PACK, "" disables.</param>
    /// <param name="importedCosmetics">Count the imported owned cosmetics as owned in the ARX store; null reads EDO_STORE_IMPORTED_COSMETICS.</param>
    /// <param name="communityGoalsPack">Community goal pack file; null reads EDO_COMMUNITY_GOALS, "" = generator only, "off" disables the feature.</param>
    /// <param name="galaxyPackDirectory">Galaxy pack directory (body-pack/, station-pack/, deep-pack/); null reads EDO_GALAXY_PACK, "" = {workspace}/native-resources/galaxy, "off" disables.</param>
    /// <param name="entitlementsPack">Private product entitlement pack (edo-entitlements/1); null reads EDO_ENTITLEMENTS, "" = none.</param>
    /// <param name="discoveryMode">Who discovered community-known bodies (GALAXY-STORE.md "Deep tier"); null reads EDO_DISCOVERY_MODE (absent = fresh).</param>
    /// <param name="newsFeed">News feed file (edo-news/1); null reads EDO_NEWS_FEED, "" = none.</param>
    /// <param name="economySettings">Host economy switches (server.json online.economy, docs/ECONOMY-DYNAMIC.md); null = all off.</param>
    /// <param name="justiceSettings">Host justice switches (server.json online.justice, FRONTIER-JUSTICE-DESIGN.md slice 1); null = the empty misfire reply.</param>
    /// <param name="directorSettings">The event director's switches (server.json online.director, docs/EVENT-DIRECTOR-SPEC.md); null = off.</param>
    /// <param name="carrierSupportSettings">Host switch of <c>/carrier support</c> (server.json online.carrierSupport, CARRIER-SUPPORT.md); null = off.</param>
    /// <param name="missionSettings">Host mission switches (server.json online.missions, docs/MISSION-LOGIC-SPEC.md 13.4); null = off.</param>
    public OfflineGameData(string directory, string accountId,SharedWorldDirectory? sharedWorld=null,ushort? networkProtocol=null,string? economyPackDirectory=null,
        string? powerplayPackDirectory=null,bool? importedCosmetics=null,bool? onFootInferred=null,string? communityGoalsPack=null,string? galaxyPackDirectory=null,
        string? entitlementsPack=null,string? newsFeed=null,Galaxy.GalaxyDiscoveryMode? discoveryMode=null,Economy.EconomySettings? economySettings=null,
        JusticeSettings? justiceSettings=null,BankSettings? bankSettings=null,Economy.DirectorSettings? directorSettings=null,CarrierSupportSettings? carrierSupportSettings=null,
        bool? taxiMovesShip=null,bool? taxiLongRange=null,MissionSettings? missionSettings=null,OfflineWorldSeams? worldSeams=null,
        LocalSessionWorkerSettings? sessionWorker=null,bool? alarmMode=null)
    {
        RunId=worldSeams?.ClientRunId??NewRunId(); // seam: a replay tool fixes the client run id; default random
        treeRequest=sharedWorld is null?NativeTreeRequest.Open(directory):null;
        // Scenario channel: private recorded starts (EDO_SCENARIO_TEMPLATES); unset or invalid sends the opener only. Bound first: the mission gate offers
        // only families whose scenario encounters these templates (or the code) can serve, and constructor-time readers of the gate (the engineers'
        // invitation rotation, the board warm-up) must see the same answer as the boards.
        var loadedScenarioTemplates=ScenarioReplayTemplates.FromEnvironment();
        NativeEncounterServing.Bind(loadedScenarioTemplates);
        justice=justiceSettings??new();
        paymentMission=(bankSettings??new()).PaymentMission;
        discovery=discoveryMode??Galaxy.GalaxyDiscovery.FromEnvironment();
        if(HonkReveal.Mode!=HonkRevealMode.Off)OfflineDiagnostics.Current?.Write("info","data.authority","survey.honk.on",
            "The FSS discovery scan reveals the system's bodies as the commander's discovery (EDO_HONK_REVEAL).",
            new Dictionary<string,string?>{["mode"]=HonkReveal.Mode.ToString(),["ungated"]=HonkReveal.Ungated.ToString()});
        this.onFootInferred=onFootInferred??NativeOnFootVendorServices.InferredFromEnvironment();
        this.taxiMovesShip=taxiMovesShip??NativeTaxiServices.MovesShipFromEnvironment();
        this.alarmMode=alarmMode??NativeAlarmMode.FromEnvironment();
        if(this.taxiMovesShip)OfflineDiagnostics.Current?.Write("info","business.taxi","taxi.ship-follow.on",
            "The ship follows taxi and dropship rides to padded markets (EDO_TAXI_MOVES_SHIP, a test aid).");
        this.importedCosmetics=importedCosmetics??NativeStoreServices.ImportedCosmeticsFromEnvironment();
        starsystems=new(economyPackDirectory,directory,accountId);
        organicsTable=NativeOrganicsTable.ForWorkspace(directory);
        starsystems.Conflicts=Economy.ConflictOverrides.FromEnvironment(); // war simulation overrides (EDO_CONFLICT_OVERRIDES); unset = pack states
        // Background simulation over the raw pack systems (the overlay is applied by the catalog and the market view, before the overrides).
        // The raw pack systems (Economy.SurfaceCut not applied): the seeded and persisted BGS state must not depend on the cut, so switching it off restores it.
        bgs=NativeBgsServices.FromEnvironment(system=>
        {
            try{return starsystems.OpenPack()?.GetRawSystem(system);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
        },()=>starsystems.OpenPack()?.FactionIndex,UnixNow,variable:worldSeams?.BgsVariables,excluded:system=>starsystems.Pinned.Current?.Find(system) is not null,
            held:system=>starsystems.Conflicts?.Find(system) is not {} entry?null:entry.ReplacePack?_=>true
                :entry.Conflicts.SelectMany(c=>new[]{c.Attacker,c.Other}).ToHashSet(StringComparer.Ordinal).Contains);
        starsystems.Bgs=bgs;
        // Live economy phase 1 (opt-in): seeded event/economy/security states over the pack snapshot, after the BGS overlay wherever it applies.
        // Live economy phase 3 (opt-in; needs the schedule and the BGS): missions move faction levels, levels start states, deliveries shorten crises.
        var liveImpact=economySettings?.LiveImpact==true&&economySettings.LiveStates&&bgs is not null;
        if(economySettings?.LiveImpact==true&&!liveImpact)OfflineDiagnostics.Current?.Write("warning","economy","live.impact.needs.states","online.economy.liveImpact needs liveStates and the BGS; the layer stays off.");
        var liveOptions=liveImpact?Economy.LiveStateOptions.Default with{UseImpact=true}:null;
        // The event director (opt-in, every switch default off): the pure background layer over the pack's digest; off leaves every path below exactly as without it.
        if(directorSettings?.Enabled==true)
        {
            director=new NativeDirector(directorSettings,starsystems.OpenPack,UnixNow,system=>starsystems.Pinned.Current?.Find(system) is not null,NativeLiveBoard.MarketGood);
            director.Start();
            directorNews=directorSettings.News?new NativeDirectorNews(director):null;
            OfflineDiagnostics.Current?.Write("info","director","director.on","The event director is on (online.director).",new Dictionary<string,string?>{["markets"]=directorSettings.Markets?"on":"off",
                ["states"]=directorSettings.States?"on":"off",["news"]=directorSettings.News?"on":"off",["devCommands"]=directorSettings.DevCommands?"on":"off",["realised"]=director.Realised is null?"off":"on",["missions"]=director.Missions is null?"off":"on"});
        }
        live=economySettings?.LiveStates==true?new NativeLiveStates(()=>starsystems.OpenPack()?.BuiltUnix,UnixNow,liveOptions,bgs:bgs?.Options)
            {Excluded=system=>starsystems.Pinned.Current?.Find(system) is not null,Impact=liveImpact?bgs!.ImpactOf:null,
             // State-borne events (lever L6/L9, not live-tested): their own switch, on top of markets (owner decision 10). Without it every event is a pure market shock.
             Factory=director is {Settings.States:true,Settings.Markets:true}?snapshot=>new DirectorStateSource(new Economy.LiveStateSchedule(snapshot,liveOptions,bgs?.Options),director!,bgs?.Options):null}:null;
        starsystems.Live=live;
        if(liveImpact)
        {
            bgs!.Impact=new(Economy.LiveImpactOptions.Default,live!.Options,()=>live!.Source);
            OfflineDiagnostics.Current?.Write("info","economy","live.impact.on","Live economy impact is on (online.economy.liveImpact): missions move faction levels and can start booms and busts.");
        }
        if(live is not null)OfflineDiagnostics.Current?.Write("info","economy","live.states.on","Live economy states are on (online.economy.liveStates): seeded events, booms and unrest change over time.");
        securityLevels=worldSeams?.SecurityLevels is {} securityPath?new(securityPath):NativeSecurityLevelSource.FromEnvironment();
        dailyDigest=new(starsystems.OpenPack,UnixNow,starsystems.Pinned){Live=live,SecurityLevels=securityLevels.Get};
        // The war escalation (EDO_TW_ESCALATION): the escalatable war list every reader shares, and the stamps that move a front system's documents.
        Escalation=NativeThargoidEscalation.FromEnvironment(directory,NativeThargoidWar.FromEnvironment());
        if(Escalation is {} fronts)starsystems.WarStamp=address=>fronts.Snapshot.Stamp(address);
        starsystems.AxZone=Economy.AxZoneTestPass.FromEnvironment();
        starsystems.TerrainTest=Economy.TerrainTestPass.FromEnvironment();
        powerplay=powerplayPackDirectory is null?NativePowerplayDigestServices.FromEnvironment(UnixNow):new(powerplayPackDirectory,UnixNow);
        powerplayRewards=new(powerplay.Serves,powerplay.RankTable,powerplay.Catalogue,PowerplayControl);
        syntheticPlayers=new(economyPackDirectory);
        starsystems.CarrierSites=syntheticPlayers.CarrierSites;
        starsystems.OwnedCarrierSites=OwnedCarrierSites;
        starsystems.ColonySites=ColonyHubs;
        // Ghost colonisation rows ignored on load: their systems' documents take this host's start as a stamp (docs/COLONISATION-PUBLISH-CRASH.md).
        var ghostStart=UnixNow();
        starsystems.ColonyGhostStamp=system=>universe?.IsColonyGhostSystem(system)==true?ghostStart:null;
        starsystems.ColonyPort=ColonyPort;
        // The settlement states the commander's accepted missions hold (Economy.SettlementStates, POLICY): refreshed from the ledger by every dispatch.
        starsystems.SettlementPins=system=>settlementPins.GetValueOrDefault(system);
        // A reveal (beacon scan, FSS discovery scan, approach) pushes systemDataChanged with the lastChanged the next read serves (opt-in push
        // channel EDO_PUSH=1), so the client re-reads the document and shows the newly known sites without a relog. systemAddress is a JSON
        // integer: the client's handler reads the official quoted form as 0 and re-reads nothing (NativeCarrierPushPublisher.SystemDataChangedRefresh).
        starsystems.Announce=(system,lastChanged)=>OfflinePushHub.Current is {CanPush:true} hub
            &&hub.Push(NativeCarrierPushPublisher.SystemDataChangedName,NativeCarrierPushPublisher.SystemDataChangedRefresh(system,lastChanged));
        starsystems.Workshops=EngineerBases; // engineer bases in pack documents (ENGINEERING.md "Workshops in the world")
        // The owned carrier's callsign avoids synthetic and NPC shuttle carrier callsigns.
        carrierVendor=new(starsystems.OpenPack,callsign=>syntheticPlayers.CallsignInUse(callsign)||npcCarriers.CallsignInUse(callsign),UnixNow,system=>placedSystems.Add(system),
            system=>starsystems.OpenPack() is {} source?starsystems.BodySites(source,system):null);
        carrierManagement=new(starsystems.OpenPack,UnixNow,system=>placedSystems.Add(system),
            system=>starsystems.OpenPack() is {} source?starsystems.BodySites(source,system):null,PermitLocked,
            // owner/livery module names: the captured carrier catalogue, then the staged store items.
            name=>syntheticPlayers.CatalogueModule(name)??NativeStoreServices.FindCosmeticByName(references.Read,name),
            // A docked owner rides along only into a servable destination (the hyperspace check; restores authored metadata).
            ResolveDestination,
            // owner/livery: a store-listed carrier cosmetic must be entitled (the same set the store and GET user report).
            (owner,name)=>cosmetics.OwnsModule(owner,name)){NpcTradeOptions=NativeCarrierNpcTradeOptions.FromEnvironment(),UpkeepEnabled=NativeCarrierUpkeep.FromEnvironment(),SupportSettings=carrierSupportSettings??new(),
            BlindAboard=NativeCarrierManagement.BlindAboardFromEnvironment()};
        // System names: the stable-host pack (as the carrier documents), else the market-data pack.
        // Carrier routes: the digest + body-pack-index catalogue (background build on first use) and the service the chat and the terminal share.
        carrierRouteCatalogs=new(starsystems.OpenPack,()=>universe?.Root);
        carrierRoutes=new(carrierManagement,carrierRouteCatalogs,account=>NativePermitCatalogue.Systems(PermitDocument(account)),
            system=>starsystems.OpenPack()?.GetSystem(system)?.Name??markets.SystemInfo(system)?.Name??ReportedName(system),UnixNow);
        // A carrier call more than 500 ly away plots its route with the same planner (owner rule 2026-11-13; NativeCarrierManagement.CallRules.cs).
        carrierManagement.CallRoutes=carrierRoutes.PlanCall;
        // The jump validator's coordinates after the market shards: the route catalogue (the digest's populated systems), so a system the planner
        // offers or the galaxy map picks is not refused unknown-system for lacking market rows (live test 2026-11-14, HIP 60893).
        carrierManagement.CatalogCoords=carrierRouteCatalogs.Coords;
        // Delivery orders: the pack's markets and populations plus the route catalogue's populated systems (CARRIER-ORDERS.md section 3).
        carrierManagement.OrderWorld=new NativeCarrierOrderWorld(starsystems.OpenPack,carrierRouteCatalogs.Current);
        carrierOrders=new(carrierManagement,UnixNow);
        chatCommands=new(carrierManagement,UnixNow,system=>starsystems.OpenPack()?.GetSystem(system)?.Name??markets.SystemInfo(system)?.Name??ReportedName(system))
            {Npc=npcCarriers,Routes=carrierRoutes,Orders=carrierOrders,
                PowerRank=a=>NativePowerplayRanks.Served(a,powerplay.Serves,powerplay.RankTable())};
        GuardProbe=new(NativeGuardProbeServices.EnabledFromValue(Environment.GetEnvironmentVariable(NativeGuardProbe.Variable)),()=>Environment.TickCount64);
        chatCommands.Guard=GuardProbe;
        AutopilotProbe=new(NativeAutopilotProbeServices.EnabledFromValue(Environment.GetEnvironmentVariable(NativeAutopilotProbe.Variable)),()=>Environment.TickCount64);
        chatCommands.Autopilot=AutopilotProbe;
        // The navigator (TEST server only): the internal switch EDO_NAVIGATOR=1; the defensive arrival goes through the guard service.
        Navigator=new(NativeNavigatorServices.EnabledFromValue(Environment.GetEnvironmentVariable(NavigatorProtocol.Variable)),()=>Environment.TickCount64,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        {
            World=new NavigatorWorld(this),HandOff=GuardProbe.HandOffDefensive,
            Changed=report=>TerminalEventBus.Current?.Publish(this.accountId,[("nav.status",new System.Text.Json.Nodes.JsonObject
                {["state"]=report.State,["step"]=report.Step,["reason"]=report.Reason,["seq"]=report.Seq})]),
        };
        // Exploration credit draws from the synthetic commander pool; discoverer credit only in colonisation-era or unpopulated systems.
        survey=new(economyPackDirectory,UnixNow)
        {
            Commanders=syntheticPlayers.Commanders,CarrierCount=system=>syntheticPlayers.CarrierCount(system)+(OwnedCarrierSites(system)?.Count??0),
            Discoverable=system=>Discoverable(starsystems,system),PermitLocked=PermitLocked,
            Unclaimed=system=>discovery==Galaxy.GalaxyDiscoveryMode.Fresh&&!Settled(starsystems,universe,system),
            // Settled systems are already discovered in both discovery modes (NativeSurveyServices.SettledPolicy; GalaxyStore.Physics uses the same rule).
            // POLICY (PreexistingSettlement): only a system settled before the commander (the pre-colonisation bubble) loses his own credit; a read fault
            // counts as such here (display only: conservative, nothing is paid from it).
            Settled=system=>PreexistingSettlement(starsystems,universe,system)??true,
            ObservedBodies=treeRequest is null?null:(account,system)=>treeRequest.Observed(account.NativeSave?.Profile,system),
            ClientTree=system=>HonkReveal.Mode==HonkRevealMode.Off?null:HonkReveal.Trees.Find(system)
        };
        if (OfflineDiagnostics.Current is { } secretLog) secretLog.RegisterSecret(localPassword); // the log never shows it
        (this.accountId, sharedMode) = (accountId, sharedWorld is not null);
        galaxy = sharedWorld is null ? null : new SharedGalaxyStore(directory);
        references = new(directory);
        lawAndDisorderReferences = new(directory, NativeReferenceLibrary.LawAndDisorderFolder, NativeClientBuild.FromHash(NativeClientBuild.V2Hash).Build, optional: true);
        HuntingGrounds = NativeHuntingGrounds.FromEnvironment(directory, NativeThargoidWorld.FromEnvironment());
        // The fronts' signal rows go through the hunting store (section 15.6); without EDO_TW_HUNTING an Incursion is news only (logged once).
        if (Escalation is { } engine) engine.Hunting ??= HuntingGrounds?.Store;
        // EDO_ENTITLEMENTS (opt-in): the owner's own product SKUs join the entitlement set first (NativeProductEntitlements); absent = none.
        cosmetics = new(references.Read, owner => NativeTechBrokerServices.UnlockedSkus(owner, BrokerReference), this.importedCosmetics,
            entitlementsPack is null ? NativeProductEntitlements.FromEnvironment() : NativeProductEntitlements.Load(entitlementsPack),
            NativeCosmetics.CarrierLiverySkus) { LawAndDisorderSkus = name => store2.CosmeticSkus(name) };
        storeMedia = new NativeStoreMedia(directory);
        store2 = new NativeStore2Services(directory,snapshot=>NativeStoreServices.Unfittable45(snapshot,references.Read,lawAndDisorderReferences.Read),
            TimeProvider.System,localParts:true);
        readModules = new(directory);
        store = new(directory);
        var identity=store.Read(state=>
        {
            var account=Account(state);
            return (User:account.NativeUserId,Version:account.NativeSave?.Profile.GameVersion.Version,
                Scenarios:ManualWorld.For(account,sharedMode,UnixNow));
        }).GetAwaiter().GetResult();
        var scenarios=starsystems.Scenarios=identity.Scenarios;
        dailyDigest.Scenarios=scenarios;
        if(scenarios is {HasInvasions:true})directedWar=(Escalation?.War??NativeThargoidWar.FromEnvironment()).WithScenarios(scenarios);
        var thargoidWorld=starsystems.ThargoidWorld=NativeThargoidWorld.WithScenarios(NativeThargoidWorld.FromEnvironment(),scenarios);
        thargoidDigest=new(()=>starsystems.OpenPack()?.Root,UnixNow)
            {War=thargoidWorld is null?null:now=>thargoidWorld.DigestRows(now,ResolveSystemName,ThargoidWorldPorts),
             WarModified=thargoidWorld is null?null:()=>Math.Max(Escalation?.Snapshot.Latest??0,scenarios?.FrontStamp??0)};
        // Live economy phase 4, first slice (docs/ECONOMY-LIVE.md section 11): shortages and gluts reach nearby systems' rows. Needs the schedule; stacked under the director.
        var missionNeighbours=piracyNeighbours=new NativeMissionNeighbours(starsystems.OpenPack);
        // TEST-only background simulation (EDO_BGS_BACKGROUND, default off): systems around owner-named anchors tick without a visit. Their baselines are streamed on
        // the switch's own thread from the already opened pack (never opened there: the open is not synchronized) without its cache or parse gate, so no request
        // waits for them and no transaction reads a shard for them.
        if(bgs is not null&&NativeBgsBackground.FromEnvironment(()=>{if(missionNeighbours.Index is {} index)return index;if(starsystems.OpenedPack is not null)missionNeighbours.Start();return null;},
            (systems,pause,visit)=>starsystems.OpenedPack?.ScanSystems(systems,visit,default,pause,raw:true,problem:(shard,error)=>OfflineDiagnostics.Current?.Write("warning","economy",
                "bgs.background.shard","A background simulation shard could not be read; its systems stay the pack snapshot.",new Dictionary<string,string?>{["shard"]=shard},error)),
            variable:worldSeams?.BgsVariables,unavailable:()=>missionNeighbours.Refused) is {} background)
            bgs.Background=background.Source;
        // Faction wars (EDO_FACTION_WARS 1 or 2, TEST only; docs/faction-wars/SPEC-2026-11-20.md 10.2): the war policy over the BGS. Its world inputs are read on
        // their own thread from the opened pack around the EDO_BGS_BACKGROUND anchors; off (unset, 0 or anything else) nothing below runs.
        if(bgs is {FactionWarsMode:>0} warHost)
            warHost.FactionWars=NativeFactionWars.FromPack(warHost.FactionWarsMode,()=>{if(missionNeighbours.Index is {} index)return index;if(starsystems.OpenedPack is not null)missionNeighbours.Start();return null;},
                ()=>worldSeams?.FactionWarsHold?.Invoke()==true?null:starsystems.OpenedPack,
                NativeBgsBackground.Parse((worldSeams?.BgsVariables??Environment.GetEnvironmentVariable)(NativeBgsBackground.Variable))??[],NativeFactionWars.NamedFromEnvironment(worldSeams?.BgsVariables),
                unavailable:()=>missionNeighbours.Refused,workspace:directory,packWait:worldSeams?.FactionWarsPackWait,scope:worldSeams?.FactionWarsScope);
        // The pack open is not synchronized: outside a transaction the escalation reads the indexes only once the pack is open (else: still building, retried).
        if(Escalation is not null)escalationWorld=new OfflineEscalationWorld(
            ()=>{if(missionNeighbours.Index is {} index)return index;if(starsystems.OpenedPack is not null)missionNeighbours.Start();return null;},
            // Nothing is seeded before a data call's transaction read the permit systems (the first call after a start would otherwise skip them).
            ()=>starsystems.OpenedPack is null||Interlocked.Read(ref escalationPermitsAt)==0?null:carrierRouteCatalogs.Current(),
            address=>colonyHubs.Any(hub=>hub.System==address)||ColonyPort(address) is not null||escalationPermits.Contains(address),
            address=>universe?.ReportedSystem(address).Coords);   // the galaxy store opens later in this constructor: read at call time
        var neighbourField=NativeNeighbourField.FromSettings(economySettings,live,missionNeighbours);
        markets = NativeMarketServices.FromEnvironment(economySettings,Economy.ComposedShocks.Compose(director is {Settings.Markets:true}?director.Shocks:null,neighbourField));
        markets.WarehouseOptions = () => carrierManagement.NpcTradeOptions;
        syntheticPlayers.TradeOptions = carrierVendor.TradeOptions = markets.WarehouseOptions;
        terminalNames = new TerminalNames(this);
        store.Names = terminalNames;
        store.Places = places;
        // The galaxy store: placements and bodies for the starsystem documents, carrier poses, markers and exploration values; systems the
        // economy pack lacks (GALAXY-STORE.md). Packs under {workspace}/native-resources/galaxy unless EDO_GALAXY_PACK names another directory.
        // F2 (GROUND-CONFLICT-ZONES.md "Settlement height"): the settlement base origins clients report (RPC136), shared (the server host
        // persists them in {workspace}/galaxy-discoveries/settlement-anchors.json); served for placed settlements without a captured official arrival.
        starsystems.Anchors = NativeSettlementAnchors.Shared;
        universe = Galaxy.GalaxyStore.Open(directory, galaxyPackDirectory ?? Environment.GetEnvironmentVariable(Galaxy.GalaxyStore.Variable));
        if (universe is not null)
        {
            universe.Economy = markets.OpenPack; universe.Discovery = discovery;
            universe.Sidecar = system => starsystems.OpenPack() is {} source ? starsystems.Sidecar(source, system) : null;
            starsystems.Galaxy = universe; carrierManagement.BodyCatalog = universe; markets.Fallback = universe.Synthesize;
            // Manifests, pack overlays and discoveries are read here (host startup), not on the first replication-path lookup.
            universe.Warm();
            // The hand-authored index (only with the opt-in gate EDO_CLIENTTREE_GATE_AUTHORED=1: RPC67 answers [] for such systems until their
            // tree is known) is built once per body pack on a background thread of the lowest priority, never on the replication path; cached in
            // galaxy-discoveries/authored-index.json. The start is delayed and shards are read with a pause between them (no GC/IO spike on the
            // game PC); DisposeAsync cancels and joins it. Without the gate nothing reads it, so it is not built.
            var index=universe;var cancel=indexCancel.Token;
            if(universe.GateAuthored)
            {
            indexThread=new Thread(()=>
            {
                // The deep pack's index (sha256 over index.bin) is verified first on the same thread, so no request pays for it.
                try{if(!cancel.WaitHandle.WaitOne(AuthoredIndexStartDelay)){index.PrepareDeepPack();index.BuildAuthoredIndex(cancel,AuthoredIndexShardPause);}}
                catch(OperationCanceledException){}
                catch(Exception error)when(error is not OutOfMemoryException)
                {OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.authoredindex.failed","The hand-authored index could not be built.",exception:error);}
            }){IsBackground=true,Priority=ThreadPriority.Lowest,Name="galaxy-authored-index"};
            indexThread.Start();
            }
        }
        // Community goals: generated goals are placed at market-data pack stations with a resolvable controlling faction.
        communityGoals = new(communityGoalsPack, UnixNow, markets.SystemInfo, starsystems.Factions)
        {
            OrdersEnabled=pilot=>!sharedMode&&director?.Missions is not null&&NativeContentBuild.LawAndDisorder(pilot),
            OrderNews=directorNews is not null
        };
        dailyDigest.Initiatives = communityGoals.DigestInitiatives;
        // The background fill of a new daily digest generation builds one page per turn of the call gate (serialized with dispatch, like every page build).
        dailyDigest.Serialize = async build =>
        {
            await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try { build(); }
            finally { calls.Release(); }
        };
        statistics = new(() => StatisticsClock(), ProgressCoordinates, () => markets.LastSale);
        news = new(newsFeed ?? NativeNewsServices.FeedFromEnvironment(), UnixNow)
        {
            // The system as its document serves it (BGS overlay), the simulated systems for faction-wide conflicts, names from the packs.
            System = system => markets.SystemInfo(system) is {} economy ? bgs?.Apply(economy) ?? economy : null,
            Simulated = () => bgs?.Views() ?? [],
            SystemName = system => starsystems.OpenPack()?.GetSystem(system)?.Name ?? markets.SystemInfo(system)?.Name ?? npcCarriers.Fleet?.StopName(system),
            MarketName = (system, market) => markets.Market(system, market)?.Name,
            // NPC shuttle carriers (NPC-CARRIERS.md): the next arrivals and departures of the station's system.
            CarrierSchedule = (system, now, russian) => npcCarriers.NewsSchedule(system, npcCarriers.Clock(), russian,
                address => npcCarriers.Fleet?.StopName(address) ?? starsystems.OpenPack()?.GetSystem(address)?.Name ?? address.ToString(CultureInfo.InvariantCulture))
        };
        // News hooks (EDO_NEWS_HOOKS, default off; docs/news/NEWS-HOOKS.md): off, no hook event is logged or derived and every reply is unchanged.
        NewsHooks = NativeNewsHooks.EnabledFromValue((worldSeams?.BgsVariables ?? Environment.GetEnvironmentVariable)(NativeNewsHooks.Variable)) ? new NativeNewsHooks() : null;
        // Thargoid war and colonisation news (EDO_NEWS_WORLD, default off): off, the reply is unchanged whatever EDO_TW_WAR and EDO_COLONISATION say.
        // The war escalation (EDO_TW_ESCALATION) serves its fronts' stories even without EDO_NEWS_WORLD (then nothing else: Base off).
        var worldNewsOn = NativeWorldNews.EnabledFromValue(Environment.GetEnvironmentVariable(NativeWorldNews.Variable));
        WorldNews = worldNewsOn || Escalation is not null
            ? new NativeWorldNews(SessionWar, system => news.SystemName(system), ColonySystemName)
                { Base = worldNewsOn, Escalation = Escalation is { } newsFronts ? () => newsFronts.Snapshot : null } : null;
        // Market routes see the same system as the document: synthetic and owned carriers and the war simulation overrides.
        var conflictOverrides=starsystems.Conflicts;
        // The pricing half is shared with the route finder, so it cannot drift from market/list.
        Economy.SystemEconomy Priced(Economy.SystemEconomy system)
        {
            var simulated=bgs?.Apply(system)??system;
            if(live is not null)simulated=live.Apply(simulated);
            // A pirate colony's Pirate Attack after the overlays (online.economy.colonyPiracy), as the document serves it. Unchanged otherwise.
            var priced=Economy.ColonyDepots.WithColonyStates(conflictOverrides?.Apply(simulated)??simulated);
            return scenarios?.View(priced,UnixNow())??priced;
        }
        markets.PricingView=Priced;
        markets.SystemView=system=>new Economy.StarsystemContentSource(null,syntheticPlayers.CarrierSites(system.Address)){Owned=OwnedCarrierSites(system.Address)??[],Colonies=ColonyHubs(system.Address)}
                .WithCarriers(Priced(system));
        markets.Colonised=system=>colonyHubs.Any(hub=>hub.System==system);
        markets.ColonyPort=ColonyPort;
        var prices = worldSeams?.ReferencePrices is { } pricesPath ? new NativeReferencePriceSource(pricesPath) : NativeReferencePriceSource.FromEnvironment();
        ColonyPortPrices = prices.Get;
        // Cosmetic fits (modules/trade) name the store item's module id; its identity comes from the staged ARX store documents.
        // ARX ship bundles (shipyard/ships/list <bundles>, shipyard/bundles/redeem) resolve their loadouts from the same library.
        var library = references;
        var moduleStats = NativeModuleCatalogueSource.FromEnvironment();
        var lawAndDisorderPrices = NativeReferencePriceSource.LawAndDisorderFromEnvironment();
        shipyard = new(markets.Market, prices.Get, markets.SystemInfo, UnixNow, moduleStats.Get,
            id => NativeStoreServices.FindCosmetic(library.Read, id), sku => NativeStoreBundles.Resolve(library.Read, sku), cosmetics.Owns,StationBody,
            NativeLockedModules.FromEnvironment(), SurfacePort, powerplayRewards,
            // 4.5 (docs/v2/V2-CONTENT.md): a 337337 commander's catalogue adds the EDO_REFERENCE_PRICES_337337 supplement and the 4.5 loadouts (ShipyardCatalogue.For).
            lawAndDisorderPrices.Get, sku => NativeStoreBundles.Resolve(lawAndDisorderReferences.Read, sku),
            // 4.5 (docs/v2/STORE2.md): a 337337 commander's cosmetic fits resolve through the 4.5 loadouts and store first, then the legacy documents.
            id => NativeStoreServices.FindCosmetic45(lawAndDisorderReferences.Read, store2.CosmeticSkus, store2.Sells, library.Read, id));
        // Shipyard contracts (CARRIER-CONTRACTS.md): the catalogue reads the same price list, module catalogue and unlocks, plus the staged broker list.
        carrierContracts = new(shipyard, () => NativeTechBrokerServices.EveryUnlockedModule(BrokerReference)) { Enabled = NativeCarrierContractService.EnabledFromEnvironment() };
        if (carrierContracts.Enabled) OfflineDiagnostics.Current?.Write("info", "business.carrier", "carrier.contracts.on",
            "Shipyard contracts are on (EDO_CARRIER_CONTRACTS). The terminal can order ships and modules for owned carriers.");
        // Remote-workshop crafts check the docked market's Workshop service in the same view the starsystem document serves (carriers included).
        engineering = NativeEngineeringServices.FromEnvironment(UnixNow, (system, market) =>
        {
            try { return markets.Market(system, market); }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { return null; }
        }, moduleStats.Get);
        // Domino Green's distance can only be earned on inter-system rides.
        this.taxiLongRange=taxiLongRange??NativeTaxiServices.LongRangeFromEnvironment(engineering.FaithfulAccess||engineering.FaithfulOnFootAccess);
        if(this.taxiLongRange)OfflineDiagnostics.Current?.Write("info","business.taxi","taxi.long-range.on",
            "Inter-system taxi destinations and jumps are enabled.");
        // Faithful engineer invitations (docs/engineers/ENGINEERS-UNLOCK-SPEC.md): factions by system and name, coordinates and surface markets.
        engineering.OnFootOffers = OnFootOffers;
        engineering.InvitationText = EngineerInvitation;
        engineering.World = new NativeEngineerWorld(EngineerFaction, ProgressCoordinates, (system, market) =>
        {
            try { return (markets.Market(system, market)??CatalogSystem(system)?.Market(market))?.IsSurface; }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { return null; }
        });
        // Playable colonisation (opt-in EDO_COLONISATION, stable host only: a shared-world host serves its documents from the shared store).
        // Systems: the market view (BGS, carriers, hubs), else the catalog's pack (the same EDO_ECONOMY_PACK; tests give only the catalog one).
        colonisation = new(system => markets.SystemInfo(system) ?? CatalogSystem(system), path => galaxy?.Definition(path) ?? library.Read(path))
        {
            Enabled = NativeColonisationServices.EnabledFromEnvironment() && !sharedMode, Megaship = NativeColonisationServices.MegashipFromEnvironment(),
            TestAid = NativeColonisationServices.TestAidFromEnvironment(), TestScale = NativeColonisationServices.TestScaleFromEnvironment(),
            Secondary = NativeColonisationServices.SecondaryFromEnvironment(),
            // EDO_COLONISATION_CARRIER (NativeColonisationCarrier.cs): the owned carrier offers the colonisation contact; its range is measured from the
            // carrier's system with the carrier jump validator's coordinates (real ones, else the id64 boxel estimate with its uncertainty).
            CarrierContact = NativeColonisationServices.CarrierFromEnvironment(),
            PopulatedSystems = carrierRouteCatalogs.Current,
            ReportedTarget = address => universe?.ReportedSystem(address)??default,
            SystemPosition = system =>
            {
                var (at, estimated) = carrierManagement.JumpCoords(system);
                return (at, estimated ? NpcCarrierRouteBuilder.BoxelCentre(system).Uncertainty : 0);
            },
            CarrierPosition = carrier =>
            {
                var (at, estimated) = carrierManagement.CarrierCoords(carrier);
                return (at, estimated ? NpcCarrierRouteBuilder.BoxelCentre(carrier.SystemAddress).Uncertainty : 0);
            },
            // server.json online.economy.colonyLevels (docs COLONY-LEVELS-PIRACY-BRIEF slice A): levels, population and links from the finished facilities.
            ColonyLevels = economySettings?.ColonyLevels == true, LevelsStartStamp = UnixNow(),
            // online.economy.colonyPiracy (needs colonyLevels) and colonyPiracyAnarchy (needs colonyPiracy): brief slice B.
            PiracyEnabled = economySettings is { ColonyPiracy: true, ColonyLevels: true },
            PiracyAnarchyEnabled = economySettings is { ColonyPiracyAnarchy: true, ColonyPiracy: true, ColonyLevels: true },
            // The slot model's body facts: the galaxy store (body packs and journal Scans, client body indexes); without it the commander's own scans.
            Bodies = universe is {} bodyStore ? bodyStore.GetBodies : null,
            BuildDelaySeconds = NativeColonisationServices.BuildDelayFromEnvironment(), Clock = UnixNow, Claimable = ColonyClaimable, PermitLocked = PermitLocked,
            SystemName = ColonySystemName, Factions = starsystems.Factions,
            // The hub's anchor: the NPC carrier visitor pose (nav-beacon ring, known body, galaxy-pack planet; frames proven stable live), rotation 0.
            Pose = (id, system) => carrierManagement.VisitorPose(id, system, 0) is {} pose ? (pose.Body, pose.Position) : null,
        };
        if (colonisation.Enabled) OfflineDiagnostics.Current?.Write("info", "business.colonisation", "colonisation.optin.on",
            "Playable colonisation is on (EDO_COLONISATION): claims, beacons, construction hubs and contributions are served.");
        if (colonisation.Enabled && colonisation.ColonyLevels) OfflineDiagnostics.Current?.Write("warning", "business.colonisation", "colonisation.levels.on",
            "Colony levels are on (online.economy.colonyLevels, TEST server only): a colony's security, wealth, standard of living, development, tech level, population and links follow its finished facilities.");
        if (economySettings?.ColonyPiracy == true && !colonisation.PiracyEnabled) OfflineDiagnostics.Current?.Write("warning", "economy", "colony.piracy.needs.levels",
            "online.economy.colonyPiracy needs colonyLevels; the layer stays off.");
        if (economySettings?.ColonyPiracyAnarchy == true && !colonisation.PiracyAnarchyEnabled) OfflineDiagnostics.Current?.Write("warning", "economy", "colony.piracy.anarchy.needs.piracy",
            "online.economy.colonyPiracyAnarchy needs colonyPiracy and colonyLevels; the layer stays off.");
        if (colonisation.Enabled && colonisation.PiracyEnabled) OfflineDiagnostics.Current?.Write("warning", "business.colonisation", "colonisation.piracy.on",
            "Pirate colonies are on (online.economy.colonyPiracy, TEST server only): Pirate Bases pay the architect a daily kickback and show Pirate Attack.",
            new Dictionary<string, string?> { ["anarchy"] = colonisation.PiracyAnarchyEnabled ? "on" : "off" });
        if (colonisation.Enabled && colonisation.Secondary) OfflineDiagnostics.Current?.Write("warning", "business.colonisation", "colonisation.secondary.on",
            "Secondary colony constructions are on (EDO_COLONISATION_SECONDARY, TEST server only): installations and settlements are offered in an established colony.");
        if (colonisation.Enabled && colonisation.TestAid) OfflineDiagnostics.Current?.Write("warning", "business.colonisation", "colonisation.testaid.on",
            "Colonisation test aids are on (EDO_COLONISATION_TESTAID=1, TEST server only): /colony fill, /colony expire and /colony stock answer; the own carrier's market sells its cargo hold.",
            new Dictionary<string, string?> { ["requirementScale"] = colonisation.RequirementScale.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        // The /colony stock hold sale: the own carrier's commodity market offers its cargo hold only while the test aids are on (read per request).
        markets.HoldSale = () => colonisation.Enabled && colonisation.TestAid;
        operations = NativeOperationsServices.FromEnvironment(UnixNow, sharedMode);
        operations.ClientRunId = RunId;
        operations.Factions = starsystems.Factions;
        techBrokerPrice = NativeTechBrokerServices.PriceFromEnvironment();
        techBrokerStore = NativeTechBrokerServices.StoreFromEnvironment();
        // The commander's AI-mode rules (TEST server guard probe): the poll serves a memory copy, so it never opens the store.
        GuardProbe.Rules = store.Read(state => state.Accounts.TryGetValue(accountId, out var owner) ? owner.GuardRules : null).GetAwaiter().GetResult() ?? GuardRules.Default;
        var protocol=networkProtocol??(identity.Version switch {
            334925 => NativeClientBuild.FromHash(NativeClientBuild.CurrentHash).NetworkProtocol,
            337337 => NativeClientBuild.FromHash(NativeClientBuild.V2Hash).NetworkProtocol,
            337574 => NativeClientBuild.FromHash(NativeClientBuild.V2Patch1Hash).NetworkProtocol,
            337764 => NativeClientBuild.FromHash(NativeClientBuild.V2Patch2Hash).NetworkProtocol,
            332841 or null => NativeClientBuild.FromHash(NativeClientBuild.LegacyHash).NetworkProtocol,
            _ => throw new InvalidDataException("The saved client revision has no explicit native protocol profile.")
        });
        World = new(RunId,identity.User,sharedWorld?.Allocator,sharedWorld is null?null:target=>sharedWorld.Resolve(RunId,target),sharedWorld is null?null:committed=>sharedWorld.Complete(RunId,committed),protocol,worldSeams,
            // R3: the server host passes its settings (on by default there); in process the worker is off unless EDO_SESSION_WORKER asks for it.
            sessionWorker??LocalSessionWorkerSettings.FromEnvironment(defaultEnabled:false));
        // The AX zone settle transaction (docs/TW-WAR-BOARDS-SPEC.md section 13.5): the scenario channel asks for it when ally points or a boss end
        // should move the stored run without a kill of the commander's own.
        axSettler = identity.User == 0 ? null : NativeAxZoneRuns.Shared.RegisterSettler(identity.User, SettleAxZoneAsync);
        // The ground zone settle transaction (NativeGroundZone): the scenario channel asks for it when reported deaths and captures should move the run.
        groundSettler = identity.User == 0 ? null : NativeGroundZoneRuns.Shared.RegisterSettler(identity.User, SettleGroundZoneAsync);
        // F2 early: a settlement approach report (RPC5) learns the dropship destination's base origin and announces the document.
        // The bounties the client reports for its kills (RPC130) are stored by a transaction of their own.
        killRewards = identity.User == 0 ? null : NativeKillRewards.Shared.Register(identity.User, () => SettleKillRewardsAsync(identity.User));
        approachLearner = identity.User == 0 ? null : NativeScenarioFeeds.Shared.RegisterApproach(identity.User, SettlementApproachAsync);
        World.SetRpcModule(rpcLetter => sharedWorld?.Handle(RunId, rpcLetter) is { } sharedReply ? sharedReply : readModules.InvokeRpc(rpcLetter)); // a shared world answers first
        // Missions session: the durable mission business (allowlisted families) before the read module.
        var markers=new NativeSystemPoi(economyPackDirectory,UnixNow){Galaxy=universe};
        beaconEvents=new NativeBeaconEvents(UnixNow,director);
        if(!sharedMode)
        {
            markers.BeaconTraffic=beaconEvents.Traffic;
            markers.CapturedBeaconTraffic=beaconEvents.CapturedTraffic;
        }
        // Carrier poses in systems without a verified body site anchor to the nav beacon (captured overlay, else the rule).
        carrierManagement.MarkerSource=markers.ItemsWithoutLog;
        // Nav beacon star facts are read off the replication path only (NativeSystemPoi.WarmStars): by the HTTP dispatch for every system a
        // request names and the committed current system, and for the NPC carrier route stops on the route loader's background thread.
        starMarkers=markers;
        var warmCancel=indexCancel.Token;
        npcCarriers.FleetReady=stops=>
        {
            try{markers.WarmStars(stops,StopWarmPause,warmCancel);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","data.authority","rpc18.stars.warm.failed","NPC carrier stop beacon star facts could not be warmed.",exception:error);}
        };
        // NPC shuttle carriers (EDO_NPC_CARRIERS): poses by the owned carrier's anchor rules (deep-space stops: galaxy body pack planets), the
        // fleetcarrier/system, info and galaxy-map views, and the built documents' cache key (a carrier that came or went rebuilds the document).
        carrierManagement.GalaxyBodies=universe is null?null:universe.GetBodies;
        // Systems no pack source knows (an unpopulated system being colonised, TEST 2026-11-16): the coordinates a client journal reported (FSDJump/
        // Location StarPos), so the owner can call or send the carrier there; never invented, an unreported deep-space system stays unknown.
        carrierManagement.ReportedCoords=universe is null?null:system=>universe.ReportedSystem(system).Coords is {} at?[at.X,at.Y,at.Z]:null;
        npcCarriers.Pose=carrierManagement.VisitorPose;
        carrierVendor.FrameStandOff=carrierManagement.FrameStandOff;
        // Served space sites (megaships, installations: captured arrival frame and position): every carrier keeps 1 ls from them (own instance).
        carrierManagement.ServedObjects=SpaceSitePositions;
        // Dockable structures of known place (owner request 2026-11-16): the commander's colonisation hubs as served (EDO_COLONISATION gate, the megaship's served
        // position and its beacon object), so a call while docked at (or flying near) the hub arrives next to it.
        // The published port too (2026-11-16 live: a call next to it was refused as "body-unknown"): the server placed it through RPC67 at the origin of its own
        // body frame (NativeColonyPostGeneration.PortBody), so a commander reporting that frame flies next to it.
        // A surface site (a planetary depot or a settlement) is no carrier anchor: its position is a point on the ground.
        carrierManagement.Structures=(account,system)=>colonisation.Sites(account).Where(hub=>hub.System==system&&!hub.Site.Planetary)
            .Select(hub=>new CarrierStructure(hub.Site.MarketId,hub.Site.BodyAddress!=0?hub.Site.BodyAddress:system,hub.Site.Position,NativeCarrierManagement.ColonyHubKind,
                hub.Site.Megaship?NativeCarrierManagement.NextToColonyShip:NativeCarrierManagement.NextToColonyDepot,
                hub.Site.Beacon is {} beacon?[beacon.Position]:[]))
            .Concat(colonisation.Ports(account).Where(port=>port.System==system&&colonyPostGeneration.PortBody(system) is not null)
                .Select(port=>new CarrierStructure(port.MarketId,colonyPostGeneration.PortBody(system)!.Value,[0,0,0],NativeCarrierManagement.ColonyHubKind,
                    NativeCarrierManagement.NextToColonyPort,[]))).ToArray();
        // Beacon parking slots (CARRIER-VENDOR.md): the owned carrier keeps clear of every other carrier listed in its destination; NPC carriers
        // have their own slots and keep clear of the static synthetic carriers.
        static IReadOnlyList<(ulong Body,double[] Position)> Frames(ulong system,IEnumerable<Economy.SyntheticCarrierSite>? sites)
            =>sites?.Select(s=>(s.BodyAddress!=0?s.BodyAddress:system,s.Position)).ToArray()??[];
        carrierManagement.StaticCarriers=system=>Frames(system,syntheticPlayers.CarrierSites(system));
        // The owned carrier only (OwnedCarrierSites also lists NPC carriers, whose poses are being computed here): parked or incoming site.
        carrierManagement.OwnedCarriers=system=>Frames(system,OwnedOnly(system));
        // The personal and the squadron carrier keep their 1 ls from each other too (Present excludes the carrier being placed).
        carrierManagement.OwnedPresent=system=>OwnedOnly(system)?.Select(s=>(s.Id,s.BodyAddress!=0?s.BodyAddress:system,s.Position)).ToArray()??[];
        carrierManagement.CarriersPresent=system=>Frames(system,(syntheticPlayers.CarrierSites(system)??[]).Concat(NpcSites(system)));
        // Carrier call jumps (CARRIER-SUPPORT.md 5): the arrival mail names the system; a hidden call jump (sameSystemJump off) refreshes the commander's
        // starsystem document after the commit (integer systemDataChanged, the form the client acts on).
        carrierManagement.SystemName=system=>starsystems.OpenPack()?.GetSystem(system)?.Name??markets.SystemInfo(system)?.Name??ReportedName(system);
        carrierManagement.Refresh=starsystems.AnnounceChanged;
        syntheticPlayers.NpcViews=(account,system)=>npcContext is var c?npcCarriers.Views(system,npcCarriers.Clock(),s=>c?.Key(s)??NativeSystemKeys.Text(s),c?.Aboard??0,c?.Withhold??false):[];
        syntheticPlayers.NpcView=(account,id)=>npcCarriers.Fleet?.ById(id) is {} visiting&&npcContext is var c
            ?npcCarriers.View(visiting,npcCarriers.Clock(),s=>c?.Key(s)??NativeSystemKeys.Text(s),c?.Withhold==true&&c.Aboard==visiting.Carrier.MarketId):null;
        syntheticPlayers.NpcMapSystems=()=>npcCarriers.MapSystems(npcCarriers.Clock());
        starsystems.CarrierSignature=system=>npcContext is var c&&npcCarriers.Fleet is not null?npcCarriers.SignatureOf(system,npcCarriers.Clock(),c?.Aboard??0,c?.Withhold??false):0;
        // Mission neighbour systems: the populated-system index of the starsystem catalog's pack (the instance that holds the faction index), built
        // on a background thread from now on so the first board does not wait for it.
        missionNeighbours.Start();
        // Live-economy chat commands (/economy near|system): neighbour index, digest rows and route-catalogue names; they answer only with liveStates on.
        chatCommands.Engineering=engineering;
        chatCommands.Colonisation=colonisation;
        chatCommands.FactionWarNews=bgs?.FactionWars is not null;
        chatCommands.Economy=new NativeEconomyCommands
        {
            Live=live,Coordinates=missionNeighbours.Coordinates,Near=missionNeighbours.Near,Row=dailyDigest.Row,
            // Names from the route catalogue only (no pack shard is opened to name a listed system).
            Name=system=>carrierRouteCatalogs.Current() is {} names&&names.Row(system) is {} at?names.Name(at):null,
            Find=(name,from)=>carrierRouteCatalogs.Current() is {} catalog&&(catalog.Exact(name,from)??catalog.Search(name,from,1).Select(hit=>(int?)hit.Row).FirstOrDefault()) is {} row
                ?catalog.Address(row):null,
            Raw=system=>{try{return starsystems.OpenPack()?.GetSystem(system);}catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}},
            View=markets.SystemInfo,
            Overlay=liveImpact?bgs!.Apply:null,
            Levels=liveImpact?bgs!.ImpactOf:null,
        };
        // The terminal's crisis list (Mission Control): the same in-memory sources as /economy near, never a shard per row.
        // A local, not the field: DisposeAsync clears the field, and these closures may still run.
        var routeHost=routeIndexHost=NativeRouteIndexHost.Create(markets,directory);
        routeFinder=new NativeRouteFinder(markets,routeHost.Current,routeHost.Concurrency)
        {
            Live=live,Coordinates=missionNeighbours.Coordinates,Near=missionNeighbours.Near,
            Reported=system=>universe?.ReportedSystem(system).Coords,ReportedName=ReportedName,
            Unavailable=()=>routeHost.Refused||missionNeighbours.Refused||markets.OpenPack() is null,
            Ready=()=>{if(missionNeighbours.Index is not null||missionNeighbours.Refused)return true;missionNeighbours.Start();return false;},
            Name=system=>carrierRouteCatalogs.Current() is {} names&&names.Row(system) is {} at?names.Name(at):null,
            Find=name=>carrierRouteCatalogs.Current() is {} catalog&&(catalog.Exact(name,null)??catalog.Search(name,null,1).Select(hit=>(int?)hit.Row).FirstOrDefault()) is {} row?catalog.Address(row):null,
        };
        routeHost.Start();
        // The mission context index (slice 0): built once per pack after the route index and the neighbour grid, in the background; nothing waits for it.
        var contextHostLocal=contextHost=MissionContextHost.Create(directory,markets.OpenPack,routeHost.Current,()=>routeHost.Refused,missionNeighbours,()=>markets.Reference);
        var contextWar=SessionWar;
        contextSource=new MissionContextSource(contextHostLocal.Current,()=>new MissionContextLive
        {
            // The system as the documents serve it (BGS, live states, conflict and colony overrides): the same view as market/list.
            View=(system,_)=>Priced(system),
            Sites=MissionContextSite,
            // Entries listed by address (a name-only entry of the war file is matched where a board names its system, not here).
            ThargoidWar=address=>contextWar.IsWarSystem(address,"",0),
            OwnColonySystem=address=>colonyHubs.Any(hub=>hub.System==address)||colonyPorts.Any(port=>port.System==address),
            OwnColony=OwnColonyDestination,
            NoMissionBoard=market=>EngineerListWorkshops()?.ContainsKey(market)==true||starsystems.DarkStation(market)||ColonyWithoutMissionBoard(market),
        });
        if(bgs is not null){bgs.Changed=address=>contextSource?.Invalidate(address);bgs.Reloaded=()=>contextSource?.InvalidateAll();}
        contextHostLocal.Start();   // built in the background at start (after its start delay and the route index), not on the first command
        chatCommands.Missions=new MissionContextCommands(()=>contextSource?.Index,()=>contextHost?.Refused==true,
            system=>carrierRouteCatalogs.Current() is {} names&&names.Row(system) is {} at?names.Name(at):null,NativeMissionCommodities.Reference);
        crisisBoard=new NativeCrisisBoard
        {
            Live=live,Unavailable=()=>missionNeighbours.Refused||starsystems.OpenedPack is null,
            // A failed build retries here too (never opens the pack from this thread: Unavailable has already answered when it is not open).
            Ready=()=>{if(missionNeighbours.Index is not null||missionNeighbours.Refused)return true;missionNeighbours.Start();return false;},
            Coordinates=missionNeighbours.Coordinates,Near=missionNeighbours.Near,Controller=missionNeighbours.Controller,
            // the commander's unpopulated system (a colony being built): the coordinates his journal reported (TEST 2026-11-16, "outside populated space")
            Reported=system=>universe?.ReportedSystem(system).Coords,ReportedName=ReportedName,
            Name=system=>carrierRouteCatalogs.Current() is {} names&&names.Row(system) is {} at?names.Name(at):null,
            NamesPending=()=>carrierRouteCatalogs.Current() is null&&carrierRouteCatalogs.Building,
            Managed=bgs is null?null:bgs.Read,Pad=system=>starsystems.OpenedPack?.KnownLargestPad(system),
            Excluded=system=>starsystems.Pinned.Current?.Find(system) is not null,
            // Wars, civil wars and elections of every faction (owner 2026-12-03): the mission context index's faction tables through its live layer (BGS, live
            // states, conflict overrides: what the documents serve), in memory; the live view is built only for a system with a conflict state or a live writer.
            // Null while the index is not built (or EDO_MISSION_CONTEXT=0): the controller's own state stands, as before.
            Conflicts=(system,now)=>contextSource?.Index?.Conflicts(system,now,address=>bgs?.Read(address) is not null||starsystems.Conflicts?.Find(address) is not null),
        };
        if(director is not null)
            chatCommands.Director=new NativeDirectorCommands(director,
                system=>carrierRouteCatalogs.Current() is {} names&&names.Row(system) is {} at?names.Name(at):null,
                system=>{try{return starsystems.OpenPack()?.PeekSystem(system);}catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}},
                NativeMissionCommodities.Reference);
        // Commander interventions (EDO_INTERVENTION, default off): the mission side (offers, points, failure notes) and the chat command over the BGS host, the only writer.
        if(bgs is {InterventionsOn:true} directed)
        {
            NativeInterventions? entry=null;
            var interventionMissions=new NativeInterventionMissions(directed){Warm=system=>entry?.Warm(system)};
            NativeInterventionMissions.Enabled=true;
            string? RouteName(ulong system)=>carrierRouteCatalogs.Current() is {} names&&names.Row(system) is {} at?names.Name(at):null;
            bool Pinned(ulong system)=>starsystems.Pinned.Current?.Find(system) is not null;
            bool Colony(ulong system)=>colonyHubs.Any(hub=>hub.System==system)||colonyPorts.Any(port=>port.System==system);
            directed.ThargoidTarget=address=>contextWar.IsWarSystem(address,"",0);
            directed.ColonyTarget=Colony;
            interventions=entry=new NativeInterventions(directed,interventionMissions,new(missionNeighbours.Near,missionNeighbours.Coordinates,RouteName,starsystems.Factions,
                (system,market)=>markets.Market(system,market)?.ControllingFaction,
                // A target's faction names only when its pack system is already in memory (no shard read inside the dispatch, I-5).
                system=>markets.OpenPack() is {} pack&&pack.InMemory(system)?markets.SystemInfo(system)?.Factions.Select(faction=>faction.Name).ToArray():null,
                ()=>starsystems.OpenPack()?.FactionIndex,Pinned,address=>contextWar.IsWarSystem(address,"",0),Colony,
                // Off the store: the target's shard in both pack instances, so its boards' destinations and documents need no parse later (T13).
                system=>{markets.OpenPack()?.GetSystem(system);starsystems.OpenedPack?.GetSystem(system);},
                system=>missionNeighbours.Controller(system)?.Faction));
            chatCommands.Interventions=interventions;
            OfflineDiagnostics.Current?.Write("info","economy","intervention.on","Commander interventions are on (EDO_INTERVENTION).");
        }
        MissionWorld=new OfflineMissionWorld(markets.SystemInfo,starsystems,World.Docking,markers.Renderable,markers.PlacedBodySite,markers.SurfaceSite)
            {NewsSink=NewsHooks is {} newsHooks?newsHooks.Stage:null,Influence=bgs is null?null:bgs.FactionWars is null?bgs.Queue:(system,faction,influence,combat,failed)=>bgs.Queue(system,faction,influence,combat,failed,accountId),ImpactSink=liveImpact?bgs!.QueueImpact:null,ReliefSink=liveImpact?bgs!.QueueRelief:null,NeighbourSource=missionNeighbours,NoMissionBoard=market=>EngineerListWorkshops()?.ContainsKey(market)==true||starsystems.DarkStation(market)||ColonyWithoutMissionBoard(market),
                PermitSource=account=>NativePermitCatalogue.Locks(account,PermitDocument(account)),
                OwnColonySource=OwnColonyDestination,ContextSource=()=>contextSource?.Index,UncutSource=UncutMarket,
                // The served settlement states (Economy.SettlementStates): the abandoned / offline jobs target only settlements served offline.
                ServedSettlementSource=starsystems.ServedSettlement,
                // The board budget's cold-read tests (NativeBoardBudget): memory only, never waiting for a parse under way (EconomyPack.InMemory).
                DocumentColdSource=system=>!starsystems.HasDocument(system)&&starsystems.OpenedPack?.InMemory(system)!=true,
                TouristDocumentColdSource=system=>!starsystems.HasDocument(system),
                SystemColdSource=system=>markets.OpenPack()?.InMemory(system)!=true,
                Powerplay=PowerplayControl,PowerServed=powerplay.Serves,TouristBeaconSource=()=>NativeSightseeingFamily.FromSpaceSites(starsystems.SpaceSites.Current),
                ServedTouristBeaconSource=starsystems.ServedTouristBeacon,
                TouristTitleSource=starsystems.TouristTitle,
                MegashipSource=()=>NativeMegashipFamily.FromSpaceSites(starsystems.SpaceSites.Current),ServedMegashipSource=starsystems.ServedMegaship,SettlementLevelSource=starsystems.SettlementLevel,
                War=SessionWar,WarSource=starsystems.Wars,
                // The war escalation's effort (section 15.3): a TW turn-in names its giver and destination systems; counted after the mission call committed.
                TwTurnInSink=offer=>{if(Escalation is {} turnIns)missionEfforts.Stage(new([offer.GiverSystem,offer.DestinationSystem],false,turnIns.Policy.TurnInPoints,"tw.turnin"));},
                // Event director phase 5 (opt-in, online.director.missions): extra offers for a realised event near the commander.
                DirectorMissionSource=director?.Missions,
                // Commander interventions (EDO_INTERVENTION): offers aimed at a nominated target, their points and failure notes.
                InterventionSource=interventions?.Missions,
                // Live economy phase 2 (opt-in): goods by the stations' demand/supply views, scarcity rewards, crisis-gated evacuation and aid.
                LiveBoardOptions=economySettings?.LiveBoard==true?NativeLiveBoardOptions.Default:null,
                MissionLogic=missionSettings?.Mode??NativeMissionLogic.Off,MissionPremiums=missionSettings?.Premiums==true,VanillaLike=missionSettings?.VanillaLike==true,
                // The smuggling scan evasion (online.missions.smuggleEvasion): on by default with its base chance.
                SmuggleEvasion=missionSettings?.SmuggleEvasion??NativeSmuggleEvasion.DefaultBase,
                // Defended planetary scans (online.missions.scanDefenders, opt-in): tier 7-8 scan offers name the skimmer scene.
                ScanDefenders=missionSettings?.ScanDefenders==true,
                // The in-system share cap of the diversity shaper (online.missions.inSystemShare, rule D12; read only with logic diversity).
                InSystemShare=missionSettings?.InSystemShare??NativeMissionDiversity.DefaultInSystemShare,
                // The passenger route network (opt-in): endpoint facts come from the embedded table; the pack's faction index names the faction (no shard read).
                PassengerRouteOptions=economySettings?.PassengerRoutes==true?new(NativePassengerRouteTable.Bundled,name=>RouteFaction(starsystems.OpenedPack,name)):null,
                // The long-distance expedition (opt-in): far destinations from the carrier route catalogue (every populated system with pack coordinates; no shard read).
                LongRangeOptions=economySettings?.PassengerLongRange==true?new(()=>carrierRouteCatalogs.Current() is {} catalog?Enumerable.Range(0,catalog.Count).Select(row=>{var c=catalog.Coords(row);return new NativeLongRangeSystem(catalog.Address(row),catalog.Name(row),c.X,c.Y,c.Z);}):null):null};
        if(economySettings?.LiveBoard==true)OfflineDiagnostics.Current?.Write("info","missions","live.board.on","Live economy mission hooks are on (online.economy.liveBoard).");
        if(missionSettings is {Premiums:true,VanillaLike:false})OfflineDiagnostics.Current?.Write("info","missions","premiums.on","The far-star and time-limit mission premiums are on (online.missions.premiums).");
        if(missionSettings?.ScanDefenders==true)OfflineDiagnostics.Current?.Write("info","missions","scan-defenders.on","Tier 7-8 planetary scans are defended by skimmers (online.missions.scanDefenders).");
        if(missionSettings?.Mode==NativeMissionLogic.Diversity)OfflineDiagnostics.Current?.Write("info","missions","logic.diversity","The board diversity shaper is on (online.missions.logic=diversity).");
        if(economySettings?.PassengerRoutes==true)OfflineDiagnostics.Current?.Write("info","missions","passenger.routes.on","The passenger route network is on (online.economy.passengerRoutes).");
        if(economySettings?.PassengerLongRange==true)OfflineDiagnostics.Current?.Write("info","missions","passenger.longrange.on","The long-distance expedition 80093 is on (online.economy.passengerLongRange; it also needs EDO_MISSION_OPTIN LongDistanceExpedition).");
        // One test mode for the host and its board warm-up (read once; its "missions/testmode.on" warning is logged here).
        var missionTestMode=NativeMissionTestMode.FromEnvironment();
        // Default on for the local solo host; off for the shared-world (remote) host unless EDO_BOARD_WARMUP is set.
        // The scenario authority's templates (loaded and bound to the mission gate at the start of this constructor).
        if(loadedScenarioTemplates is {} scenarioTemplates)World.SetScenarioTemplates(scenarioTemplates);
        var warmupEnabled=NativeMissionBoardWarmer.EnabledFromEnvironment(defaultOn:sharedWorld is null);
        if(!warmupEnabled)OfflineDiagnostics.Current?.Write("info","missions","board.warm.off","The mission board warm-up is off (EDO_BOARD_WARMUP); boards are built at their query.");
        boardWarmer=new NativeMissionBoardWarmer(store,accountId,MissionWorld,missionTestMode,()=>missionNeighbours.Building,warmupEnabled,
            // The current system's shard in both pack instances (market view, starsystem catalog): seconds cold, and EconomyPack locks itself. The
            // catalog's pack is only read when already open (its open is not synchronized; the neighbour index start above opens it here).
            // Ordinary drafts stage relevant destination rows in preloadRow, one document lease at a time.
            // Test-mode boards keep the read-only warm-up and its original draw order.
            system=>
            {
                var here=markets.OpenPack()?.GetSystem(system);
                if(here is not null && markets.OpenPack() is {} routePack)
                    foreach(var address in NativeMissionServices.PreloadPassengerSystems(MissionWorld,here,missionTestMode,NativeMissionGate.Committed))
                    {
                        if(indexCancel.IsCancellationRequested)return;
                        routePack.GetSystem(address);
                    }
                if(starsystems.OpenedPack is not {} catalog)return;
                catalog.GetSystem(system);
                if(missionTestMode.Enabled&&here is not null)foreach(var address in NativeMissionServices.PreloadSystems(MissionWorld,here,missionTestMode))
                {
                    if(indexCancel.IsCancellationRequested)return;
                    catalog.GetSystem(address);
                }
                // The targets of interventions run from this system (T13): their stations are the intervention offers' destinations.
                foreach(var record in interventions?.Missions.Running(system)??[]){markets.OpenPack()?.GetSystem(record.Target);catalog.GetSystem(record.Target);}
            },clock:UnixNow,ranks:NativeRankPolicy.FromEnvironment(),preloadRow:item=>
            {
                if(indexCancel.IsCancellationRequested)return;
                if(item.Market)markets.OpenPack()?.GetSystem(item.Address);
                starsystems.OpenedPack?.GetSystem(item.Address);
            });
        // News hooks (EDO_NEWS_HOOKS): their staging joins the host's store hooks (NativeNewsHooks.Join; unchanged without them).
        var (missionAttempting,missionCommitting)=NativeNewsHooks.Join(NewsHooks,missionEfforts.Discard,
            bgs is null&&director?.Missions is null?null:state=>{bgs?.Drain(state,starsystems.Factions);director?.Missions?.Drain(state,UnixNow(),markets.SystemInfo);});
        // Interventions (EDO_INTERVENTION): their turn-ins are dropped with a retried attempt and counted, with the account's failure notes, at the end of the transaction.
        if(interventions?.Missions is {} counted)
        {
            var (attempting,committing)=(missionAttempting,missionCommitting);
            missionAttempting=()=>{attempting?.Invoke();counted.Discard();};
            missionCommitting=state=>{committing?.Invoke(state);counted.Drain(state,accountId);};
        }
        missionHost=new NativeMissionHost(store,accountId,MissionWorld,UnixNow,testMode:missionTestMode)
            {Committing=missionCommitting,Warmer=boardWarmer,
             Attempting=missionAttempting,Committed=()=>RecordEscalation(missionEfforts)};
        // Board warm-up triggers (NativeMissionBoardWarmer): the first DockingBays grant of a market in the selected system (the client entered that
        // station's instance, before the docking request), the docked savegame (InvokeAsync), and here a save already docked (relog at a station).
        // Operations (slice 6c): a grant at the extraction runner inside an operation is the dock the chain's completion waits for.
        World.Docking.Granted=(market,system)=>{boardWarmer.Request(system,market,"docking-grant");operations.Granted(market);};
        // Operations completion (session thread, after RPC114): the reward is stored on the account at once when the store is free (bounded wait, as
        // the cargo bridge); otherwise the next data call stores it (InvokeAsync, operations.Rewards). It is paid at the return.
        operations.CompletionRecorded=()=>
        {
            if(!store.TryUpdate(NativeMissionHost.StoreWait,state=>
            {
                if(state.Accounts.TryGetValue(accountId,out var owner)&&!owner.Disabled)operations.Rewards(owner,leaving:false);
                return true;
            },out _))
                OfflineDiagnostics.Current?.Write("info","business.operations","operations.reward.deferred","The store was busy; the next data call stores the operation reward.");
        };
        // Universal Cartographics: the settled rule of every system with unsold data is read now, off the request path (a cold first list read one
        // economy shard per ledger system: 71 s on TEST 2026-12-01); newly scanned systems follow from the survey and journal routes.
        // The catalog's pack open is not synchronized, so it happens here (no data call runs yet) and the warm thread only reads OpenedPack: an unopened
        // pack (a failed open in its backoff) warms nothing, and the request's own read retries the open as before.
        starsystems.OpenPack();
        explorationSettled=new(()=>starsystems.OpenedPack?.Root,system=>PreexistingSettlement(starsystems,universe,system),NativeSystemKeys.HasKey,indexCancel.Token,
            background:system=>starsystems.OpenedPack is null?null:PreexistingSettlement(starsystems,universe,system));
        explorationSettled.Warm(store.Read(state=>state.Accounts.TryGetValue(accountId,out var explorer)
            ?explorer.NativeExploration.Systems.Where(NativeExplorationSaleServices.HasUnsold).Select(system=>system.SystemAddress).ToArray():[]).GetAwaiter().GetResult());
        var dockedAtStart=store.Read(state=>state.Accounts.TryGetValue(accountId,out var owner)&&owner.NativeSave is {} save
            &&NativeTaxiServices.CommanderMarket(save.ExportCurrent(owner)) is {} at?(System:save.Profile.CurrentSystem,Market:at):((ulong System,ulong Market)?)null).GetAwaiter().GetResult();
        if(dockedAtStart is var (startSystem,startMarket))boardWarmer.Request(startSystem,startMarket,"docked-at-start");
        World.SetMissionHost(missionHost.Handle);
        // Both sessions: the Operations catalogue and start path (RPC117/118/119 missions, RPC120/122 primary); answers nothing unless opted in.
        World.SetOperationsHost(operations.HandleNative,()=>operations.Site);
        World.SetMissionTargets(missionHost.TargetQuota);
        // Thargoid test switch "mission": the accepted interceptor test mission's tag, seeded from the save (a mission accepted before a restart).
        missionHost.Prime(store.Read(state=>state.Accounts.TryGetValue(accountId,out var owner)?NativeMissionHost.InterceptorTag(owner):null).GetAwaiter().GetResult());
        World.SetMissionInterceptorTarget(missionHost.InterceptorTarget);
        // The scenario channel's POI salvage script: the crash-site jobs of the save (a job accepted before a restart binds before the first mission call).
        if(store.Read(state=>state.Accounts.TryGetValue(accountId,out var owner)?(owner.NativeUserId,NativeOnFootSalvageFamily.PoiJobs(owner)):default).GetAwaiter().GetResult()
            is {Item1:not 0} poiJobs)NativeScenarioFeeds.Shared.PublishPoi(poiJobs.Item1,poiJobs.Item2);
        // Primary session: canister collection (RPC100 -> RPC101, salvage and ordinary scooped cargo) into the durable hold.
        World.SetCargoBridge(new NativeCargoBridgeHost(store,accountId,()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Handle);
        // RPC13 self lookup -> RPC14 player information (commander, ship, unlock SKUs + mode capabilities), read from the store at request
        // time (the official reply followed ship changes). A busy store or a missing save keeps the native unavailable reply.
        // POLICY: when the store stays busy past the wait (HTTP holds it while waiting on the world gate, typical right after the session
        // join) the last player information read from the store or served with /2.0/elite/user is reused: the client asks only on reload or a
        // ship change, so one timeout must not cost the whole session its capability set. Only an absent save keeps the unavailable reply.
        // A store or reference read fault (I/O, JSON) is treated like a busy store, so it never escapes the session's datagram handler.
        World.SetLocalPlayer(()=>
        {
            Exception? fault=null;
            try
            {
                if(store.TryUpdate(NativeMissionHost.StoreWait,state=>state.Accounts.TryGetValue(accountId,out var owner)&&!owner.Disabled
                    ?cosmetics.Player(owner):null,out var player))
                {Volatile.Write(ref lastPlayer,player);return player;}
            }
            catch(Exception error)when(error is not OutOfMemoryException){fault=error;}
            var cached=Volatile.Read(ref lastPlayer);
            if(fault is not null)OfflineDiagnostics.Current?.Write("warning","protocol.rpc","player.lookup.failed","Reading the local player information failed; the cached value is used.",
                new Dictionary<string,string?>{["available"]=(cached is not null).ToString()},fault);
            else OfflineDiagnostics.Current?.Write("debug","protocol.rpc","player.lookup.cached","The store was busy; the cached player information is used.",
                new Dictionary<string,string?>{["available"]=(cached is not null).ToString()});
            return cached;
        });
        // Replication transit (NativeCarrierManagement.Transit): an RPC17/RPC2 naming another system than the selected one completes the owner's
        // carrier ride-along into the jump destination from the departure on (live v34: the client asks for the destination from inside the tunnel,
        // before any data call could run the lazy completion). The UDP path holds the world gate, so the store is only tried within StoreWait (the
        // lock order of InvokeAsync); a busy store or a fault leaves the request refused, and the client's retransmission asks again.
        World.SetTransit(system=>
        {
            Exception? fault=null;
            try
            {
                if(store.TryUpdate(NativeMissionHost.StoreWait,state=>
                {
                    if(!(state.Accounts.TryGetValue(accountId,out var owner)&&!owner.Disabled))return null;
                    var mark=WorldEventSources.Mark(owner);
                    var moved=carrierManagement.Transit(owner,system)??NpcTransit(owner,system);
                    ObserveWorld(state,owner,mark);
                    return moved;
                },out var moved))return moved;
            }
            catch(Exception error)when(error is not OutOfMemoryException){fault=error;}
            OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.owner.jump.transit.unavailable",
                fault is null?"The store was busy; the replication transit check is retried with the next request.":"The replication transit check failed.",
                new Dictionary<string,string?>{["system"]=system.ToString(System.Globalization.CultureInfo.InvariantCulture)},fault);
            return null;
        });
        World.SetInstanceDefinitions(markers.Items);
        // RPC66 -> RPC67: private override pack (EDO_POSTGEN_OVERRIDES); unset or invalid answers "[]" for every key.
        // Generated texts follow the client's body tree where it contradicts the dump (ClientTreePostGeneration; captured texts stay verbatim).
        var postGeneration=NativePostGenerationOverrides.FromEnvironment();
        PostGenerationText=postGeneration is null?null:postGeneration.Find;
        var clientTreePostGeneration=postGeneration is not null&&universe is not null?new ClientTreePostGeneration(postGeneration.Find,universe.PostGenerationLookup,universe.UnkeyedStationFacts,
            universe.UnkeyedPlanets is not null?universe.UnkeyedStationPlanetsOf:null,universe.UnkeyedPlanets is not null?()=>universe.UnkeyedStationPlanetsReady:null):null;
        Func<ulong,PostGenerationOverride?>? postGenerationFind=postGeneration is null?null:clientTreePostGeneration is not null?clientTreePostGeneration.Find:postGeneration.Find;
        // EDO_UNKEYED_SURFACE: the served star-relative stations name each orbital station by its own frame in the placements (carriers, taxi, distance).
        // A system whose published colony port answers RPC67 serves no generated stations (the colony text replaces them): none named there.
        if(universe is {} unkeyedStore&&clientTreePostGeneration is {} unkeyedServed)
        {
            unkeyedStore.UnkeyedStationOrbits=key=>colonisation.Enabled&&colonyPostGeneration.Covers(key)?new Dictionary<ulong,Galaxy.UnkeyedStations.Served>():unkeyedServed.Stations(key);
            // EDO_UNKEYED_STATIONS=planet: the markets of the generated text are the ones the freeze assigns to client planets (none where a colony answers).
            if(unkeyedStore.UnkeyedPlanets is not null)
            {
                unkeyedStore.UnkeyedStationMarkets=key=>colonisation.Enabled&&colonyPostGeneration.Covers(key)?null:ClientTreePostGeneration.GeneratedMarkets(postGeneration!.Find(key));
                unkeyedStore.FreezeLearnedUnkeyedStations();   // trees learned before this start (host start, off the replication path)
            }
        }
        // The colony layer sits in front of both memos (a published colony answers even a key the pack captured as "[]"); off: nothing is bound beyond the pack, as before.
        if(colonisation.Enabled)World.SetPostGenerationOverrides(colonyPostGeneration.Wrap(postGenerationFind,()=>colonisation.Enabled,universe is {} tree?tree.PostGenerationLookup:null,
            universe is not null?universe.UnkeyedStationFacts:null));
        else if(postGenerationFind is not null)World.SetPostGenerationOverrides(postGenerationFind);
        journals = new NativeJournalArchive(store.DirectoryPath, accountId);
        if(NativeNpcCarriers.Parse(Environment.GetEnvironmentVariable(NativeNpcCarriers.Variable)) is {} npcSetting)StartNpcCarriers(npcSetting,directory,economyPackDirectory);
    }

    /// <summary>Test seam: the live world facts the mission business reads (pack systems, faction tables, placements, neighbours). Its starsystem
    /// catalog is not thread-safe: read it only inside a store transaction (as the mission host and the board warm-up do).</summary>
    internal OfflineMissionWorld MissionWorld{get;}
    /// <summary>Test seam: the mission board warm-up.</summary>
    internal NativeMissionBoardWarmer BoardWarmer=>boardWarmer;
    /// <summary>The interceptor test target the missions host publishes (the Thargoid test switch "mission" reads it); for tests.</summary>
    internal string? MissionInterceptorTarget=>missionHost.InterceptorTarget();
    /// <summary>The NPC carrier service (tests load a fleet into it with <see cref="NativeNpcCarriers.Use"/>).</summary>
    internal NativeNpcCarriers NpcCarriers=>npcCarriers;
    /// <summary>Test seam: the owned-carrier management (pose hooks such as GalaxyBodies).</summary>
    internal NativeCarrierManagement CarrierManagement=>carrierManagement;

    /// <summary>
    /// EDO_NPC_CARRIERS: a route file path is read, "on" generates the default routes from the economy pack and the galaxy body pack index (written
    /// to {state}/npc-carriers/routes-generated.json for inspection), on a background thread; permit systems (the staged permit catalogue, else the
    /// imported profile's) are never stops, and the owned carrier's callsign is reserved.
    /// </summary>
    private void StartNpcCarriers(string setting,string directory,string? economyPackDirectory)
    {
        var (permits,reserved)=store.Read(state=>
        {
            var account=Account(state);
            var locked=PermitSystems(account, state.NativeResources);
            var owned=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var carrier in account.NativeFleetCarrier?.Owned??[])if(carrier.Callsign is {Length:>0} callsign)owned.Add(callsign);
            return (locked,owned);
        }).GetAwaiter().GetResult();
        npcCarriers.Locked=permits.Contains;
        var pack=economyPackDirectory??Environment.GetEnvironmentVariable(NativeStarsystemCatalog.PackVariable);
        var galaxyRoot=universe?.Root;
        var output=Path.Combine(LocalPaths.Directory(directory),"npc-carriers","routes-generated.json");
        npcCarriers.Start(()=>
        {
            if(setting.Length>0)
            {
                var info=new FileInfo(setting);
                if(!info.Exists||info.Length>NpcCarrierRoutes.MaximumFileBytes)throw new InvalidDataException("The NPC carrier route file is missing or too large.");
                return NpcCarrierRoutes.Read(File.ReadAllBytes(setting));
            }
            // POLICY: generated once; a valid earlier file is reused (delete it to regenerate after a pack update).
            if(string.IsNullOrWhiteSpace(pack))throw new InvalidDataException("No economy pack is configured; NPC carrier routes cannot be generated.");
            // Reused only when it was made by this generator from the same pack with every stop verified.
            if(File.Exists(output))
            {
                try
                {
                    if(new FileInfo(output).Length<=NpcCarrierRoutes.MaximumFileBytes&&NpcCarrierRoutes.Read(File.ReadAllBytes(output)) is var earlier&&NativeNpcCarriers.Current(earlier,pack))
                        return earlier;
                    OfflineDiagnostics.Current?.Write("info","business.carrier","npc.carrier.routes.regenerate","The generated NPC carrier route file is from another generator or pack; it is regenerated.");
                }
                catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
                {OfflineDiagnostics.Current?.Write("warning","business.carrier","npc.carrier.routes.regenerate","The generated NPC carrier route file is unreadable; it is regenerated.",exception:error);}
            }
            return NativeNpcCarriers.Generate(pack,galaxyRoot,permits,reserved,output,UnixNow());
        });
    }

    /// <summary>The NPC carrier listings of a system for the dispatching commander (empty without a fleet).</summary>
    private IReadOnlyList<Economy.SyntheticCarrierSite> NpcSites(ulong system)
    {
        if(npcCarriers.Fleet is null)return [];
        var context=npcContext;
        return npcCarriers.Sites(system,npcCarriers.Clock(),s=>context?.Key(s)??NativeSystemKeys.Text(s),context?.Aboard??0,context?.Withhold??false);
    }

    /// <summary>
    /// The body index of a station's frame (taxi booking end points, shipyard transfer frames of older saves; GAL-27), or null when unknown.
    /// A surface station: its site body (the planet). An orbital station: its OWN body index as the client recorded it
    /// (<see cref="Galaxy.GalaxyStore.StationFrameBody"/>); while the client has not reported it, the parent body of the placements
    /// (<see cref="Economy.SystemBodySites.StationBody"/>, POLICY fallback: a body of the system near the station, not its frame), logged once
    /// per market (<c>galaxy.stationbody.parent</c>).
    /// </summary>
    internal uint? StationBody(ulong system, ulong market)
    {
        var sites = starsystems.OpenPack() is {} source ? starsystems.BodySites(source, system) : null;
        if (sites?.Sites.TryGetValue(market, out var site) == true) return site.BodyId;
        // EDO_UNKEYED_SURFACE: the station's own frame as served (a learned frame first, then the client's report, then the served index); never the
        // pack parent, a body the client's own tree does not have (SystemBodySites.StationFrames).
        if (UnkeyedFrame(sites, system, market, learnedOnly: true) is {} learned) return learned;
        try { if (universe?.StationFrameBody(system, market) is {} own) return own; }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        { OfflineDiagnostics.Current?.Write("warning", "data.authority", "galaxy.stationbody.invalid", "The station's own body index is unreadable; the parent body is used.", exception: error); }
        if (UnkeyedFrame(sites, system, market, learnedOnly: false) is {} servedFrame) return servedFrame;
        if (universe?.UnkeyedApplies(system) == true && universe.UnkeyedStationOrbits is not null) return null;
        if (sites?.StationBody(market) is not {} parent) return null;
        if (stationBodyFallbacks.TryAdd((system, market), 0))
            OfflineDiagnostics.Current?.Write("info", "data.authority", "galaxy.stationbody.parent",
                "The client has not reported this station's own body index; its parent body is used for the station frame.",
                new Dictionary<string, string?> { ["system"] = system.ToString(CultureInfo.InvariantCulture), ["market"] = market.ToString(CultureInfo.InvariantCulture),
                    ["body"] = parent.BodyId.ToString(CultureInfo.InvariantCulture), ["label"] = "POLICY" });
        return parent.BodyId;
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong System, ulong Market), byte> stationBodyFallbacks = new();

    /// <summary>
    /// The station's frame body under the served key when the server KNOWS it (the login re-anchor, <see cref="NativeStationBodies"/>): a surface
    /// station's served placement body, else an orbital station's own index the client reported under the served key generation
    /// (<see cref="Galaxy.GalaxyStore.StationFrameBody"/>). Null otherwise: unlike <see cref="StationBody"/> never the parent body (a guess that would
    /// move a docked ship into a planet's frame).
    /// </summary>
    /// <summary>
    /// The pose a ship parked at a surface market has (TAXI.md "Surface ports"): the market's arrival frame in the served starsystem document
    /// (instances.0.arrival: body, surface position, rotation) with frame flag 1; null for an orbital market or without a served document. EVIDENCE:
    /// 7 of 7 captured surface ports serve their docked ships at exactly that frame. A fault reads as null (the caller's fallbacks).
    /// </summary>
    internal DangerouslyOffline.Client.Storage.NativeLocationStringValue? SurfacePort(ulong system, ulong market)
    {
        try
        {
            return starsystems.MarketArrival(system, market) is {} arrival && arrival.Body != 0
                ? new DangerouslyOffline.Client.Storage.NativeLocationStringValue(arrival.Body, new(arrival.X, arrival.Y, arrival.Z), new(arrival.RotX, arrival.RotY, arrival.RotZ), true) : null;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or NativeDataException)
        {
            OfflineDiagnostics.Current?.Write("warning", "shipyard", "surface.port.unreadable", "The surface market's arrival frame could not be read.", exception: error);
            return null;
        }
    }

    /// <summary>An orbital station's own frame in a fallback-key system for the taxi list. Without the served station orbits (no RPC67 override pack)
    /// <see cref="StationBody"/> would answer the pack parent, a planet the client need not have: null then.</summary>
    private uint? KeylessStation(ulong system, ulong market) => universe?.UnkeyedStationOrbits is null ? null : StationBody(system, market);
    /// <summary>A surface market of a fallback-key system served only for a docked ship (<see cref="Economy.SystemBodySites.UnkeyedHeld"/>).</summary>
    private bool KeylessHeld(ulong system, ulong market) => starsystems.OpenPack() is {} source && starsystems.BodySites(source, system)?.UnkeyedHeld.Contains(market) == true;

    /// <summary>The fallback-key rule's served frame of an orbital station (<see cref="Economy.SystemBodySites.StationFrames"/>); with
    /// <paramref name="learnedOnly"/> only when the RPC67 answer is in a learned client frame. Null otherwise.</summary>
    private uint? UnkeyedFrame(Economy.SystemBodySites? sites, ulong system, ulong market, bool learnedOnly)
    {
        if (sites?.Orbital.TryGetValue(market, out var orbital) != true || !sites.StationFrames.Contains(orbital!.BodyId)) return null;
        if (!learnedOnly) return orbital.BodyId;
        try { return universe?.UnkeyedStationOrbits?.Invoke(system).TryGetValue(market, out var served) == true && served.Learned && served.Frame == orbital.BodyId ? served.Frame : null; }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { return null; }
    }

    internal uint? KnownStationFrame(ulong system, ulong market)
    {
        var sites = starsystems.OpenPack() is {} source ? starsystems.BodySites(source, system) : null;
        if (sites?.Sites.TryGetValue(market, out var site) == true) return site.BodyId;
        // EDO_UNKEYED_SURFACE: the index the served RPC67 answer gives the station in a learned client frame (the colony-port shape: the client
        // reported that index back, EVIDENCE TEST 2026-11-16), so a ship docked under the generated base (before the tree was learned) follows it.
        if (UnkeyedFrame(sites, system, market, learnedOnly: true) is {} learned) return learned;
        return universe?.StationFrameBody(system, market);
    }

    /// <summary>
    /// A Power Contact at this market (§0 D13): the pack station lists the Powerplay service and is not a fleet carrier (no contact actions at
    /// carriers in S1; a colony station counts only when its own service list has the contact, which the pack does not hold).
    /// </summary>
    private bool PowerContactAt(ulong system, ulong market)
    {
        const string Service = "Powerplay";
        try { if (starsystems.OpenPack()?.GetMarket(system, market) is {} station) return station.HasService(Service) && !station.IsFleetCarrier; }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { }
        return markets.Market(system, market) is {} known && known.HasService(Service) && !known.IsFleetCarrier;
    }

    /// <summary>True when the market (stable-host pack, else the market-data pack) has an Interstellar Factors contact (voucher/redeem facilitator=1).</summary>
    private bool FacilitatorMarket(ulong system, ulong market)
    {
        const string Factors = "Interstellar Factors Contact";
        try { if (starsystems.OpenPack()?.GetMarket(system, market) is {} station) return station.HasService(Factors); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { }
        return markets.Market(system, market)?.HasService(Factors) == true;
    }

    public async Task<NativeDataReply> InvokeAsync(string method, string operation, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        // The guard probe's poll (every 500 ms from the TEST client's runtime) reads memory only: answered before the per-call diagnostic row,
        // the call gate and the store transaction (404 unless the server setting is on; a body is refused like any oversized GET).
        if (operation == GuardProtocol.Route) return body.Length == 0 ? GuardProbe.Answer(method, fields) : Error(413, "Native data exceeds its local bound.");
        // The autopilot probe's poll (TEST client runtime, every 500 ms): memory only, like the guard's.
        if (operation == NativeAutopilotProbe.Route) return body.Length == 0 ? AutopilotProbe.Answer(method, fields) : Error(413, "Native data exceeds its local bound.");
        // The navigator executor's poll (every 500 ms from the bootstrapper of a TEST launch): memory only, like the guard's.
        if (operation == NavigatorProtocol.Route) return body.Length == 0 ? Navigator.Answer(method, fields) : Error(413, "Native data exceeds its local bound.");
        // The honk tree's revision poll (TEST client runtime, after each journal upload; EDO_HONK_TREE): memory only, like the guard's. The PUT of a
        // tree goes through the gate below (it may extend a stored credit).
        if (operation == NativeHonkTree.Route && method == "GET")
            return body.Length == 0 ? treeRequest?.Revision(fields) ?? HonkReveal.Answer(method, fields) : Error(413, "Native data exceeds its local bound.");
        using var diagnostic = BeginCall(method, operation, fields, body);
        if (Admit(method, operation, body) is {} inadmissible) return inadmissible;
        // Timing of the closing row (operation.end): hostWaitMs (the host's gates before this call), waitMs (the call gate), workMs (gate held until the
        // reply), selectMs (the world-gate system selection after it). durationMs = waitMs + workMs + selectMs (+ the diagnostic row writes).
        // storeWaitMs (the store gate and the workspace.lock lease) and worldWaitMs (the world authority's gate) say where a call waited
        // outside its own gates (R3 spec 3.6; the 2026-11-19 incident's 53 s were in neither hostWaitMs, waitMs nor workMs).
        var lockWaits=NativeCallTiming.BeginWaits();
        var gateQueued=System.Diagnostics.Stopwatch.GetTimestamp();
        if(diagnostic is not null&&NativeCallTiming.QueuedAt is {} hostQueued&&hostQueued<=gateQueued)
            diagnostic.AnnotateMilliseconds("hostWaitMs",System.Diagnostics.Stopwatch.GetElapsedTime(hostQueued,gateQueued).TotalMilliseconds);
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        var gateEntered=System.Diagnostics.Stopwatch.GetTimestamp();
        diagnostic?.AnnotateMilliseconds("waitMs",System.Diagnostics.Stopwatch.GetElapsedTime(gateQueued,gateEntered).TotalMilliseconds);
        // The login digests' page reads are answered without the store transaction when they can be (DigestRead): no file lease, no state load.
        NativeDataReply? digestReply;
        try{digestReply=DigestRead(diagnostic,method,operation,fields,body);}
        catch{diagnostic?.AnnotateMilliseconds("workMs",System.Diagnostics.Stopwatch.GetElapsedTime(gateEntered).TotalMilliseconds);calls.Release();throw;}
        if(digestReply is not null)
        {
            diagnostic?.AnnotateMilliseconds("workMs",System.Diagnostics.Stopwatch.GetElapsedTime(gateEntered).TotalMilliseconds);
            diagnostic?.AnnotateMilliseconds("storeWaitMs",lockWaits.StoreMilliseconds);
            diagnostic?.AnnotateMilliseconds("worldWaitMs",lockWaits.WorldMilliseconds);
            calls.Release();
            return digestReply;
        }
        ulong? observedSystem=null;var observed=false;
        NativeFactionIdMigration.Plan? factionPlan=null;
        // Everything between acquiring the call gate and the dispatch's try/finally releases the gate on any exception (a leaked gate would hang
        // every later data call).
        try
        {
            // Body mappings the replication path queued (RPC67, cache only) are computed here, off the UDP path, within a small budget per call
            // (GALAXY-STORE.md section 11); a failure is logged and never fails the call.
            try{universe?.DrainPending(DrainBudgetSystems,TimeSpan.FromMilliseconds(DrainBudgetMilliseconds));}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.clienttree.drain.failed","Queued body mappings could not be computed; retried with the next call.",exception:error);}
            // Nav beacon star facts of the systems this request names, before the client can ask RPC17 for them (off the world gate).
            WarmBeaconStars(fields,null);
            // Lock order: the UDP path holds the world gate and may wait (bounded) for the store, so nothing that takes the world gate
            // runs inside store.Update. The directory document is prepared before it; the selected system is applied after it.
            try{directoryDocument=operation=="/2.0/elite/server/list"&&loggedIn?World.DirectoryDocument():null;}
            catch(NativeDataException){directoryDocument=null;}
            // The faction-id migration plan is built outside the store transaction (once per overlay); Run applies it inside.
            try{if(starsystems.OfficialOverlay() is var (index,pins))factionPlan=factionIdPlan=NativeFactionIdMigration.Prepare(index,pins,factionIdPlan);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("error","data.authority","faction.ids.migration.failed","Faction-id migration plan could not be built; ids stay as stored.",exception:error);}
            chatCommands.Discard();starsystems.DiscardAnnouncements();
            // The war escalation advances on read, outside the store transaction (its lock is a leaf): every reader of this call sees the fronts as of now.
            AdvanceEscalation();
        }
        catch{directoryDocument=null;diagnostic?.AnnotateMilliseconds("workMs",System.Diagnostics.Stopwatch.GetElapsedTime(gateEntered).TotalMilliseconds);calls.Release();throw;}
        try
        {
            // Login binds the runtime identity (world gate) before the transaction; the dispatch below validates the rest.
            if(operation=="/2.0/elite/user/login"&&method=="GET"&&body.Length==0)World.BindIdentity(fields);
            NativeLocalPlayerInformation? changedPlayer=null;string? changedInterceptor=null,priorInterceptor=null;var interceptorChanged=false;
            DatabaseState? transactionState=null;AccountState? transactionAccount=null;
            NativePowerplayUpdates.Pending? powerNotice=null;ulong walletSequence=0;
            var (reply,committedSystem,docked)=await store.Update(state =>
            {
                powerNotice=null;
                var account=Account(state);walletSequence=account.NativeWallet?.Sequence??0;changedPlayer=null;transactionState=state;transactionAccount=account;interceptorChanged=false;operationLogin=null;inFlightCrimeUser=0;crime2Pushes=[];
                dataEfforts.Discard();   // a retried attempt counts only its own effort (section 15.3)
                if(Escalation is not null&&UnixNow()-Interlocked.Read(ref escalationPermitsAt)>=600){escalationPermits=PermitSystems(account, state.NativeResources);Interlocked.Exchange(ref escalationPermitsAt,UnixNow());}
                // colonisationUpdate rows staged by an earlier (failed or retried) attempt never leave (NativeColonisationServices.FlushPushes).
                colonisation.DiscardPushes();
                var interceptorBefore=NativeMissionHost.InterceptorTag(account);priorInterceptor=interceptorBefore;
                var entitlementRevision=NativeCosmetics.Revision(account);
                // Move of stored faction ids to the pack's official overlay (once per overlay, marker in the reputation ledger, and again
                // whenever a stale client document echoed a legacy id); commits with this call.
                if(factionPlan is not null)NativeFactionIdMigration.Run(account,factionPlan,store.BackupFactionIds);
                // A save written before its system's official key was known carries address ^ 1: it moves to the official key (opt-in
                // EDO_SYSTEM_KEYS), so the login generation matches the pack placements the galaxy store serves for keyed systems. Login only:
                // mid-session the client already generated the current system under the key it was sent (a server restart under a new table
                // must not swap the key under a running client; its next login migrates).
                if(operation=="/2.0/elite/user/login")
                {
                    MoveToServedKeys(account);
                    store2.RestoreShipPurchases(account);
                    var loadedSystem=account.NativeSave?.Profile.CurrentSystem;
                    // The surface cut (EDO_SURFACE_KEEP): a commander docked or on foot at a surface market the cut left out is moved into space next
                    // to it (the resettoorbit move): the client never spawns a cut station, so a ship saved there would never reach EnteringLocation.
                    // Before the occupancy and the re-anchor, which read the docked market. A fault is logged and never fails the login.
                    void LeaveCut()
                    {
                        try{LeaveCutMarket(account);}
                        catch(Exception error)when(error is not OutOfMemoryException)
                        {OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.surface-cut.relocate-failed","A commander at a cut surface market could not be moved; the save stays as it was.",exception:error);}
                    }
                    LeaveCut();
                    // The fallback-key surface rule (EDO_UNKEYED_SURFACE): a commander docked at a surface market the rule would hide keeps that
                    // market at its previous placement (the client must still spawn the station the ship is docked at), and its other occupations are
                    // released. Before the re-anchor, which reads the served placement. A fault is logged and never fails the login.
                    try{if(universe?.UnkeyedOccupy(account.Id,DockedMarkets(account)) is {Count:>0} occupied)foreach(var system in occupied)starsystems.Invalidate(system);}
                    catch(Exception error)when(error is not OutOfMemoryException)
                    {OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.unkeyed.occupy-failed","Docked surface markets could not be recorded for the unkeyed surface rule.",exception:error);}
                    // A station a data update no longer lists: the client never spawns it either, so whoever is there is moved the same way. After the
                    // occupancy, which keeps a hidden docked market served. A fault is logged and never fails the login.
                    try{LeaveGoneMarket(account);}
                    catch(Exception error)when(error is not OutOfMemoryException)
                    {OfflineDiagnostics.Current?.Write("warning","data.authority","save.station-gone.relocate-failed","A commander at a station the data no longer lists could not be moved; the save stays as it was.",exception:error);}
                    // Put back with a ship in another system by one of the two moves: under that system's key as served now, and off a cut market there.
                    if(account.NativeSave?.Profile.CurrentSystem!=loadedSystem){MoveToServedKeys(account);LeaveCut();}
                    // After the key move: a station frame saved under another key's body tree names a body where the station no longer is,
                    // and the client never reaches EnteringLocation (live 2026-11-19). Re-anchored to the station's body under the served key;
                    // unknown stays as saved. A fault is logged and never fails the login.
                    try{NativeStationBodies.Reanchor(account,KnownStationFrame);}
                    catch(Exception error)when(error is not OutOfMemoryException)
                    {OfflineDiagnostics.Current?.Write("warning","data.authority","save.station-body.failed","Saved station frames could not be checked; they stay as saved.",exception:error);}
                    // Docked ships the taxi destination path placed in the rotating zero frame before 2026-11-23 get the official docked form
                    // (flag 0, same body; TAXI.md "Docked frame form"). A fault is logged and never fails the login.
                    try{NativeShipyardServices.RepairDockedFrames(account,shipyard.Surface);}
                    catch(Exception error)when(error is not OutOfMemoryException)
                    {OfflineDiagnostics.Current?.Write("warning","shipyard","ship.frame.repair.failed","Docked ship frames could not be checked; they stay as saved.",exception:error);}
                    // The current ship docked at a surface port stands at the port's served arrival frame, the official docked pose there (TAXI.md
                    // "Docked at a surface port at login"): a client-reported pad pose that no longer matches the served arrival (e.g. after a learned
                    // settlement anchor moved it) hung the login (live 2026-11-29). After the cut, the unkeyed occupation and the re-anchor, which
                    // decide the served placement. A fault is logged and never fails the login.
                    try{NativeShipyardServices.AlignSurfaceDocked(account,shipyard.Surface);}
                    catch(Exception error)when(error is not OutOfMemoryException)
                    {OfflineDiagnostics.Current?.Write("warning","shipyard","ship.frame.surface-docked.failed","The docked surface ship's frame could not be checked; it stays as saved.",exception:error);}
                    // Hull slot mods of the running price pack (added compartments, resized slots): an owned hull's stored definition follows
                    // them, and a disabled mod's slots and oversize modules leave again (NativeHullSlotMigration POLICY). A fault leaves the save as it was.
                    try{NativeHullSlotMigration.MigrateSave(account,shipyard.Prices());}
                    catch(Exception error)when(error is not OutOfMemoryException)
                    {OfflineDiagnostics.Current?.Write("warning","shipyard","hullslots.migration.failed","Hull slot mod migration failed; the save stays as it was.",exception:error);}
                }
                observedSystem=account.NativeSave?.Profile.CurrentSystem;observed=true;
                var before=CurrentMarket(account);
                var statsMark=NativeCommanderStatistics.Before(account,operation,fields);
                var engineerMark=NativeEngineeringServices.Before(account);
                var powerplayMark=NativePowerplayAssignments.Before(account,operation,powerplay.Serves,fields);
                var standings=NativeChatCommands.Standing(account);
                var powerBefore=NativePowerplayUpdates.Before(account,method);
                var meritsMark=NativePowerplayMerits.Before(account,operation,fields,powerplay.Serves);
                // World events of the owned carrier and engineer unlocks: what this transaction changed (before the carrier pre-pass in Dispatch).
                var worldMark=WorldEventSources.Mark(account);
                // The bank's weekly step (interest, rolls, recoveries; CONCEPT.md 9.7.4) before the route, so the route sees current balances.
                NativeBank.Advance(state,UnixNow(),terminalNames,paymentMission);
                // Wallet capture point (TerminalConcept CONCEPT.md 9.1): the dispatch's observed balance change under the route's category.
                var walletMark=NativeWallet.Begin(account);NativeWallet.Origin(account,method+" "+operation);
                // Operations rewards (OPERATIONS.md 8b): a completion reward still in memory is stored, and stored rewards are paid once the
                // commander is out of the operation, at the latest in the login back (before its route, so the savegame read after it shows them).
                operations.Rewards(account,leaving:operation=="/2.0/elite/commander/login"&&fields.TryGetValue("gameMode",out var rewardMode)&&rewardMode!="operation");
                if(DispatchFault?.Invoke(operation) is {} fault)throw fault;   // test seam only (null in production)
                var crimeSystem=account.NativeSave?.Profile.CurrentSystem;
                var result=Dispatch(state, account, method, operation, fields, body, worldMark);
                // Authorise procurement when the pilot enters the affected system. This also
                // makes an appeal discoverable through the news before opening the CG board.
                if(result.Status==200&&loggedIn&&selected&&operations.SiteSystem is null
                    &&(operation==CommanderLoginRoute&&operationLogin=="solo"||crimeSystem!=account.NativeSave?.Profile.CurrentSystem
                        ||operation==NativeMarketServices.ListPath))
                    AdvanceOrders(state,account,issue:true);
                // crime2 (NativeCrime2Services.Observe): UCB expiry (login drops, death confirms, a system change and the to=supercruise telemetry drop),
                // the notoriety decay step, and their RPC0 texts (published after the commit). Legacy: nothing.
                if(NativeCrime2Services.Observe(account,method,operation,fields,body,result.Status,crimeSystem,UnixNow()) is {Count:>0} crime2Texts&&account.NativeUserId!=0)
                    crime2Pushes=[..crime2Texts.Select(text=>(account.NativeUserId,text))];
                // Alarm mode (docs/ALARM-MODE.md section 3): the commander login opens an attempt, an in-world journal event closes it; same transaction.
                if(alarmMode)ObserveAlarm(account,operation,body,result.Status);
                // A hull bought or refitted under a hull slot mod is recorded in the save's ledger at once (ledger only), so the mod's slots
                // and oversize modules are reverted even if the mod is disabled before the next login. A fault is logged and never fails the call.
                try{NativeHullSlotMigration.Record(account,shipyard.Prices());}
                catch(Exception error)when(error is not OutOfMemoryException)
                {OfflineDiagnostics.Current?.Write("warning","shipyard","hullslots.record.failed","Hull slot mod ledger could not be updated.",exception:error);}
                // Captured Russian display text of powers/list and techbroker/list reaches a non-Russian game in English (NativeDisplayLanguage).
                result=NativeDisplayLanguage.Project(operation,result,fields.GetValueOrDefault("language")??NativeGameLanguage.Of(account));
                // A 337337 commander's starsystem documents carry the 4.5 law table and anarchy security levels (NativeCrime2Laws.ProjectStarsystem); legacy: the same reply.
                result=NativeCrime2Laws.ProjectStarsystem(account,operation,result,securityLevels.Get,UnixNow(),markets.SystemInfo);
                NativeWalletRoutes.Observe(account,operation,fields,walletMark,()=>NativeWalletRoutes.Place(account,terminalNames));
                statistics.Observe(account,operation,fields,result,statsMark);
                // Engineer invitation counters and the faithful evaluation (after the statistics it reads; before the world events, which see its unlocks).
                // Rows the schema migration stored are not news: they join the world mark's "before" set.
                if(engineering.Observe(account,operation,fields,result,engineerMark) is {Count:>0} migratedUnlocks)
                    worldMark=worldMark with{Unlocked=worldMark.Unlocked.Union(migratedUnlocks).ToHashSet()};
                NativePowerplayAssignments.Observe(account,operation,fields,result,powerplayMark,account.NativeSave?.Profile.CurrentSystem??0,PowerplayControl,UnixNow(),markets.LastSale);
                NativePowerplayMerits.Observe(account,operation,fields,result,meritsMark,account.NativeSave?.Profile.CurrentSystem??0,PowerplayControl,UnixNow(),markets.LastSale);
                if(result.Status is >=200 and <300)chatCommands.RivalMail(account,standings,UnixNow());
                try{powerNotice=NativePowerplayUpdates.After(account,powerBefore,result.Status,operation,fields,PowerplayControl);}
                catch(Exception error)when(error is not OutOfMemoryException)
                {OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay.update.skipped","Powerplay changes could not be announced.",exception:error);}
                ObserveWorld(state,account,worldMark);
                if(factionPlan is not null)NativeFactionIdMigration.Run(account,factionPlan,store.BackupFactionIds);
                NativeCombatServices.Observe(account);
                // Frontier justice slice 4 (online.justice.summons): the summons step after the route, so a crime, a crime/pay or a payment of this call
                // is seen. A fault is logged and never fails the data call.
                try{NativeJusticeSummons.Step(account,justice,MissionWorld,UnixNow());}
                catch(Exception error)when(error is not OutOfMemoryException)
                {OfflineDiagnostics.Current?.Write("error","business.combat","justice.summons.failed","The summons step failed.",exception:error);}
                // The colony steward missions (TEST only): kept per finished own settlement while the switch is on, removed otherwise.
                try{StewardStep(account);}
                catch(Exception error)when(error is not OutOfMemoryException)
                {OfflineDiagnostics.Current?.Write("error","business.colonisation","colonisation.steward.failed","The colony steward step failed.",exception:error);}
                // An order or a broker unlock changed the entitlement set: publish the new session vector once this dispatch is durable.
                if(NativeCosmetics.Revision(account)!=entitlementRevision)changedPlayer=cosmetics.Player(account);
                // The interceptor test target this dispatch changed (OWNER RULE THG-16: a death fails the interceptor mission): republished once durable.
                changedInterceptor=NativeMissionHost.InterceptorTag(account);interceptorChanged=changedInterceptor!=interceptorBefore;
                var after=CurrentMarket(account);
                return (result, account.NativeSave?.Profile.CurrentSystem, after is not null&&after!=before);
            }).ConfigureAwait(false);
            // The digest reads' account: this transaction's, when the store's latest update is this one (its stamp then belongs to it).
            digestReader=store.LastUpdate is {} last&&ReferenceEquals(last.State,transactionState)&&transactionAccount is not null?(transactionAccount,last.Stamp):null;
            // The wallet's settle step ran after the route built its reply: a garnished income is answered with the balance that is left.
            if(transactionAccount is not null)reply=NativeWallet.AfterGarnish(transactionAccount,walletSequence,reply);
            // store.Update returned, so this state is durable (a throwing Dispatch writes nothing and skips this).
            // colonisationUpdate rows of this committed dispatch (claim, beacon, cancel, cleanup) go to the ServerAdmin RPC0 outbox first: it never throws, so
            // a later post-commit step that fails cannot lose a row whose state is already durable.
            colonisation.FlushPushes();
            // A committed commander/login moves the Operations state (enter the started operation, or end it and drop the lobby).
            if(operationLogin is {} loginMode&&reply.Status==200)
            {
                operations.Login(loginMode);
                if(loginMode=="solo" && transactionAccount?.NativeSave is {} sessionSave &&
                    NativeTaxiServices.CommanderMarket(sessionSave) is {} market)
                    boardWarmer.Request(sessionSave.Profile.CurrentSystem,market,"solo-login");
            }
            // EDO_PUSH only: owned-carrier changes of this committed dispatch are pushed now, outside the store transaction (enqueue only).
            // The committed system first, so the carrier pushes below already target its channel (ObserveOwnedCarrier saw the pre-dispatch one).
            OfflinePushHub.Current?.ObserveSystem(committedSystem??0);
            beaconEvents.ObserveSystem(committedSystem??0,newVisit:operationLogin=="solo"&&reply.Status==200,sharedMode?null:BeaconFactsOf);
            OfflinePushHub.Current?.Carrier.Commit();
            OfflinePushHub.Current?.NpcCarrier.Commit();
            // The Thargoid test switch "mission" stops following an interceptor mission this dispatch failed (without waiting for a mission call).
            // Compare-and-set: a session-thread mission call that set a newer target after this commit released the lock wins (review).
            if(interceptorChanged)missionHost.Refresh(priorInterceptor,changedInterceptor);
            // The entitlement set changed (store order, broker unlock): the RPC13 fallback and every live controller's override 98 follow it.
            if(changedPlayer is not null)
            {
                Volatile.Write(ref lastPlayer,changedPlayer);World.PublishEntitlements(changedPlayer.Entitlements);
                OfflineDiagnostics.Current?.Write("info","business.cosmetics","entitlements.published","The commander's entitlement set changed; the session vector is republished.",
                    new Dictionary<string,string?>{["entries"]=changedPlayer.Entitlements.Count.ToString(CultureInfo.InvariantCulture)});
            }
            // Chat command replies (newInboxMessage, carrierUpdated after a summon) of this committed dispatch, live push channel only.
            chatCommands.Flush(OfflinePushHub.Current);
            if(engineering.TakeMailed())NativeNavyNotification.Publish(OfflinePushHub.Current);
            powerNotice?.Publish(NativeServerAdminMessages.Shared);
            // Queued fines settled in flight at this committed traderoutes call (SettleInFlight): the client re-reads its ship's legal rows on crimeUpdate,
            // as after native/justice-clear (NativeJusticeClear). ServerAdmin RPC0 outbox, never throws.
            if(inFlightCrimeUser!=0){NativeServerAdminMessages.Shared.Publish(inFlightCrimeUser,NativeJusticeClear.CrimeUpdate);inFlightCrimeUser=0;}
            // crime2 texts of this committed dispatch (ucbClear after a supercruise or system clear, the 4.5 notoriety decay push). Never throws.
            foreach(var (crime2User,crime2Text) in crime2Pushes)NativeServerAdminMessages.Shared.Publish(crime2User,crime2Text);
            crime2Pushes=[];
            // Reveals of this committed dispatch (beacon scan, FSS discovery scan, approach): systemDataChanged, after the commit.
            starsystems.FlushAnnouncements();
            // The war escalation's effort of this committed dispatch (AX kills, section 15.3).
            RecordEscalation(dataEfforts);
            // Select the committed system now so UDP/RPC context follows a jump without waiting for the next HTTP call.
            observedSystem=committedSystem;
            // The committed current system (login, a jump, a carrier ride): its beacon star facts before the session selects it.
            WarmBeaconStars(new Dictionary<string,string>(),committedSystem);
            if (SavegameCommitted(method, operation, reply))
            {
                // A durably recorded new market consumes the docking authority that admitted it; the board warm-up of the system starts unless the
                // docking grant already started it.
                if(docked){World.Docking.Clear();boardWarmer.Request(committedSystem??0,0,"docked");}
                CountSaveCommit(body.Length);
            }
            return CompleteCall(diagnostic, reply);
        }
        catch (NativeDataException error) { await AlarmLoginRefusedAsync(operation).ConfigureAwait(false); return CallRejected(diagnostic, error); }
        catch (Exception error) when (InvalidCallData(error)) { await AlarmLoginRefusedAsync(operation).ConfigureAwait(false); return CallInvalid(diagnostic, error); }
        catch (Exception error)
        {
            CallFailed(diagnostic, error);
            // A commander login that crashed in its transaction (nothing was written, ObserveAlarm never ran) is a failed login too (docs/ALARM-MODE.md 3).
            if (error is not OutOfMemoryException) await AlarmLoginRefusedAsync(operation).ConfigureAwait(false);
            throw;
        }
        finally
        {
            // Outside the store transaction (see the lock-order note above), also after a rejected dispatch.
            // Inside an operation the session's system is the operation site (the client teleported there; the save keeps the origin).
            var selectStarted=System.Diagnostics.Stopwatch.GetTimestamp();
            diagnostic?.AnnotateMilliseconds("workMs",System.Diagnostics.Stopwatch.GetElapsedTime(gateEntered,selectStarted).TotalMilliseconds);
            try{if(loggedIn&&observed)World.SelectSystem(operations.SiteSystem??observedSystem);}
            finally
            {
                diagnostic?.AnnotateMilliseconds("selectMs",System.Diagnostics.Stopwatch.GetElapsedTime(selectStarted).TotalMilliseconds);
                diagnostic?.AnnotateMilliseconds("storeWaitMs",lockWaits.StoreMilliseconds);
                diagnostic?.AnnotateMilliseconds("worldWaitMs",lockWaits.WorldMilliseconds);
                directoryDocument=null;calls.Release();
            }
        }
    }
    /// <summary>
    /// Live owner test grant (LiveGrantInbox, TEST-CHEATS.md section 1b): the same balance step as native/grant-credits and
    /// native/grant-arx, or the fill-locker step of the Tool's offline fill-locker (section 6), applied by the data authority that owns this workspace while the game runs. It is serialized with every
    /// native data call (<c>calls</c>, then the store transaction, the order InvokeAsync uses) and never takes the world gate.
    /// Only this session's account can be named. Throws (nothing written) when a bound or the account check fails.
    /// </summary>
    public async Task<LiveGrantResult> ApplyLiveGrantAsync(LiveGrantRequest request)
    {
        request.Validate();
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            return await store.Update(state =>
            {
                var account=Account(state);
                if(request.AccountId is {} target&&!string.Equals(target,accountId,StringComparison.Ordinal))
                    throw new InvalidDataException("The live grant names another account than the running game's.");
                if(request.Mode==LiveGrantMode.Powerplay)
                {
                    // Powerplay administrator command (§0 D10): the ledger only; the client sees it at its next commander/reputation read.
                    var before=account.NativePowerplay.TotalMerits;var saved=store.BackupPowerplay(account);
                    var summary=NativePowerplayPledge.Admin(account,request.PowerplayCommand!,request.Value,UnixNow(),powerplay.Serves,NativePowerplayPolicy.Current);
                    return new LiveGrantResult(before,account.NativePowerplay.TotalMerits,saved){Powerplay=summary.ToJsonString()};
                }
                if(request.Mode==LiveGrantMode.Fill)
                {
                    // fill-locker (TEST-CHEATS.md section 6): the ship locker, not a balance.
                    var fill=TestGrants.FillLocker(store,account,request.Value);
                    return new LiveGrantResult(fill.Previous,fill.Current,fill.Backup){Locker=fill.Categories};
                }
                var goal=request.Mode==LiveGrantMode.Add
                    ?TestGrants.AddTarget(request.Kind,TestGrants.Balance(account,request.Kind),request.Value):request.Value;
                var (previous,current,backup)=TestGrants.Apply(store,account,request.Kind,goal);
                return new LiveGrantResult(previous,current,backup);
            }).ConfigureAwait(false);
        }
        finally{calls.Release();}
    }
    /// <summary>The simulated NPC trade tuning of the owned carrier (EDO_CARRIER_NPC_TRADE at construction); tests set it directly.</summary>
    internal NativeCarrierNpcTradeOptions CarrierNpcTrade { get => carrierManagement.NpcTradeOptions; set => carrierManagement.NpcTradeOptions = value; }
    /// <summary>The weekly carrier upkeep charge (EDO_CARRIER_UPKEEP at construction, default off); tests set it directly.</summary>
    internal bool CarrierUpkeep { get => carrierManagement.UpkeepEnabled; set => carrierManagement.UpkeepEnabled = value; }
    /// <summary>Test seam: the carrier route catalogue to use instead of the packs (null: the packs).</summary>
    internal NativeCarrierRouteCatalog? CarrierRouteCatalog { set => carrierRouteCatalogs.Override(value); }
    /// <summary>Test seam: the delivery orders' galaxy view (null: the packs again).</summary>
    internal ICarrierOrderWorld? CarrierOrderWorld { set => carrierManagement.OrderWorld = value ?? new NativeCarrierOrderWorld(starsystems.OpenPack, carrierRouteCatalogs.Current); }
    /// <summary>
    /// A delivery-order service call (CARRIER-ORDERS.md, contract 4.10; the terminal OverlayApi's entry) inside one store transaction, serialized with
    /// the game's data calls: the carrier pre-pass first, the call, then the pre-pass again. A refusal (NativeCarrierOrderException) writes nothing.
    /// </summary>
    internal async Task<T> CarrierOrderCall<T>(Func<NativeCarrierOrderService,AccountState,T> call)
    {
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var result=await store.Update(state=>
            {
                var account=Account(state);
                ObserveOwnedCarrier(account);
                var value=call(carrierOrders,account);
                ObserveOwnedCarrier(account);
                return value;
            }).ConfigureAwait(false);
            OfflinePushHub.Current?.Carrier.Commit();
            return result;
        }
        finally{calls.Release();}
    }
    /// <summary>
    /// A carrier route service call (CARRIER-ROUTE.md, contract 4.2; the terminal OverlayApi's entry) inside one store transaction, serialized with
    /// the game's data calls: the owned-carrier pre-pass (jump and route catch-up) first, the call, then the pre-pass again so a requested hop is
    /// observable (stale systems, push plan); the carrier pushes go out after the commit. A refusal (NativeCarrierRouteException) writes nothing.
    /// </summary>
    internal async Task<T> CarrierRouteCall<T>(Func<NativeCarrierRouteService,AccountState,T> call)
    {
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var result=await store.Update(state=>
            {
                var account=Account(state);
                ObserveOwnedCarrier(account);
                var value=call(carrierRoutes,account);
                ObserveOwnedCarrier(account);
                return value;
            }).ConfigureAwait(false);
            OfflinePushHub.Current?.Carrier.Commit();
            return result;
        }
        finally{calls.Release();}
    }
    /// <summary>The Thargoid war and colonisation news (EDO_NEWS_WORLD at construction, default off: null); tests set it directly.</summary>
    internal NativeWorldNews? WorldNews { get; set; }
    /// <summary>The news hooks (EDO_NEWS_HOOKS at construction, default off: null; NativeNewsHooks).</summary>
    internal NativeNewsHooks? NewsHooks { get; private set; }
    /// <summary>Playable colonisation (EDO_COLONISATION at construction, default off); tests set it directly.</summary>
    internal bool Colonisation { get => colonisation.Enabled; set => colonisation.Enabled = value; }
    /// <summary>The price list a colony port's shipyard and outfitting stock is drawn from (ColonyPortStock): the shipyard routes' own list; tests set it.</summary>
    internal Func<NativeReferencePrices?>? ColonyPortPrices { get; set; }
    /// <summary>A colony port lists the mission board (EDO_COLONISATION_PORT_MISSIONS, default off: LIVE-TEST, docs/COLONISATION-PORT-FEATURES.md 1.4).</summary>
    internal bool ColonyPortMissions { get; set; } = Environment.GetEnvironmentVariable("EDO_COLONISATION_PORT_MISSIONS")?.Trim().ToLowerInvariant() is "1" or "on" or "true";
    /// <summary>The colony steward missions (EDO_COLONISATION_STEWARD, TEST only, default off; NativeColonyStewardFamily).</summary>
    internal bool ColonySteward { get; set; } = Environment.GetEnvironmentVariable("EDO_COLONISATION_STEWARD")?.Trim().ToLowerInvariant() is "1" or "on" or "true";
    /// <summary>The station livery a colony port of the matching model shows (EDO_COLONISATION_PORT_LIVERY, TEST only, default off: one of
    /// <see cref="Economy.ColonyDepots.CapturedLiveries"/>; docs/ENGINEERS-CLIENT-LIBRARY.md "Station livery"). Anything else: no livery, as before.</summary>
    internal string? ColonyPortLivery { get; set; } = Environment.GetEnvironmentVariable(Economy.ColonyDepots.LiveryVariable);
    /// <summary>The document stamp of a port that shows the livery: this host's start, so a client holding the copy without it refetches (the ghost-row rule).</summary>
    private readonly long colonyLiveryStamp=UnixNow();
    /// <summary>Test seam: the first hub is the colonisation megaship (EDO_COLONISATION_HUB, default) or the orbital depot.</summary>
    internal bool ColonyMegaship { get => colonisation.Megaship; set => colonisation.Megaship = value; }
    /// <summary>Test seam: secondary constructions (EDO_COLONISATION_SECONDARY, TEST only, default off).</summary>
    internal bool ColonySecondary { get => colonisation.Secondary; set => colonisation.Secondary = value; }
    /// <summary>Test seam: the slot model's body facts (the galaxy store's bodies by default).</summary>
    internal Func<ulong,IReadOnlyList<Galaxy.GalaxyBody>>? ColonyBodies { get => colonisation.Bodies; set => colonisation.Bodies = value; }
    /// <summary>Test seam: the TEST-server chat test aids (EDO_COLONISATION_TESTAID).</summary>
    internal bool ColonyTestAid { get => colonisation.TestAid; set => colonisation.TestAid = value; }
    /// <summary>Test seam: the build period of a published colony in seconds (EDO_COLONISATION_BUILD_DELAY).</summary>
    internal long ColonyBuildDelay { get => colonisation.BuildDelaySeconds; set => colonisation.BuildDelaySeconds = value; }
    /// <summary>Test seam: the TEST-server requirement scale (EDO_COLONISATION_TESTSCALE; in force only with the test aids).</summary>
    internal decimal ColonyTestScale { get => colonisation.TestScale; set => colonisation.TestScale = value; }
    /// <summary>Operations lobbies and starts (EDO_OPERATIONS at construction, default off); tests set Enabled and Pack directly.</summary>
    internal NativeOperationsServices Operations => operations;
    private static ulong? CurrentMarket(AccountState account) => account.NativeSave?.Snapshot is {} snapshot
        ? snapshot.Vessels.SingleOrDefault(ship => ship.Id == snapshot.CurrentVesselId)?.MarketLocation?.MarketId : null;
    /// <summary>
    /// The login's move to the system keys served now (NativeSystemKeys.MigrateSave). Per system the key and the frames of the old key's body tree
    /// change together, or neither does: a new key over an old frame hangs the login. A commander a long-range taxi took to another system than his ship:
    /// a ride this login ends anyway (NativeTaxiServices.EndRides) ends first, so the reunion is under the served key; one who stands at a station his
    /// system's new key gives no place goes back to the ship. The key kept for the ship's system (ShipSystemKey) moves too while the ship's place is good
    /// under the new one; else the old key stays with the old place until he is back with the ship. Carriers move in the same step
    /// (<see cref="CarriersLeaveOldTree"/>). Never throws.
    /// </summary>
    internal void MoveToServedKeys(AccountState account)
    {
        bool Outdated(ulong system, string key) => NativeSystemKeys.CurrentKey(system, key) != key;
        Together(() =>
        {
            if (account.NativeSave is not {} save || !NativeResetToOrbit.ShipElsewhere(save)) return;
            var current = Outdated(save.Profile.CurrentSystem, save.Profile.CurrentSystemKey);
            if (!current && !(save.ShipSystemKey is {} pin && Outdated(pin.System, pin.Key))) return;
            NativeTaxiServices.EndRides(account, ResolveDestination);
            save = account.NativeSave;
            if (current && NativeResetToOrbit.ShipElsewhere(save) && NativeResetToOrbit.StaleWalker(save, KnownStationFrame)) NativeResetToOrbit.Rejoin(account, ResolveDestination);
        });
        Together(() =>
        {
            if (!NativeSystemKeys.MigrateSave(account)) return;
            var left = NativeResetToOrbit.LeaveOldTree(account, KnownStationFrame, carrierManagement.SafePlace);
            CarriersLeaveOldTree(account, account.NativeSave!.Profile.CurrentSystem);
            if (left is not null)
                OfflineDiagnostics.Current?.Write("info", "data.authority", "system-keys.save.relocated",
                    "The commander was at a place of the body tree of the system's old key; the ship was moved into space.", new Dictionary<string, string?> { ["outcome"] = left });
        });
        Together(() =>
        {
            if (account.NativeSave is not { ShipSystemKey: {} pin } save || !Outdated(pin.System, pin.Key) || NativeResetToOrbit.StaleShip(save, KnownStationFrame)) return;
            account.NativeSave = save with { ShipSystemKey = pin with { Key = NativeSystemKeys.CurrentKey(pin.System, pin.Key) } };
            CarriersLeaveOldTree(account, pin.System);
        });

        void Together(Action step)
        {
            var (save, commander) = (account.NativeSave, account.Commander);
            try { step(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                (account.NativeSave, account.Commander) = (save, commander);
                OfflineDiagnostics.Current?.Write("warning", "data.authority", "system-keys.save.relocate-failed", "The save could not leave the old key's body tree; it keeps the old key.", exception: error);
            }
        }
    }
    /// <summary>
    /// The places of <paramref name="system"/> that follow the server's own records (NativeStationBodies.ServerFramed) leave the old key's body tree: the
    /// owned carriers with everything docked at them, and the ship docked at an NPC carrier. Throws for a commander or ship on a body of the old tree
    /// at any other such market (a colony site keeps its recorded pose; an NPC carrier whose pose is not known now): the caller keeps the old key. The
    /// owned carriers go last: only the save is rolled back, and they change nothing when they throw.
    /// </summary>
    private void CarriersLeaveOldTree(AccountState account, ulong system)
    {
        var save = account.NativeSave!;
        bool Recorded(ulong? market, DangerouslyOffline.Client.Storage.NativeLocationStringValue? frame) => market is {} at && frame is {} place && (place.Address & NativeOwnedCarrier.SystemMask) == system
            && place.Address >> 55 != 0 && NativeStationBodies.ServerFramed(at) && account.NativeFleetCarrier?.ByMarket(at) is null;
        var ship = NativeAlarmRescue.StuckShip(save); var docked = Recorded(ship?.MarketLocation?.MarketId, ship?.Location);
        if (docked && !npcCarriers.FollowKey(account, system, npcCarriers.Clock(), carrierManagement.Carry)
            || Recorded(save.OnFoot?.MarketId, save.OnFoot?.MarketFrame) && !(docked && save.OnFoot!.MarketId == ship!.MarketLocation!.MarketId))
            throw new InvalidOperationException("The commander is at a market whose place under the new key is not known.");
        carrierManagement.LeaveOldTree(account, system);
        if (docked && account.NativeCombat.LastDock is {} berth && berth.MarketId == ship!.MarketLocation!.MarketId)
            berth.Location = account.NativeSave!.Snapshot.Vessels.First(vessel => vessel.Id == ship.Id).Location;
    }
    /// <summary>
    /// POLICY (surface cut, Economy.SurfaceCut, owner 2026-11-29): at login whatever of the commander is at a surface market the cut leaves out is
    /// relocated (NativeResetToOrbit.LeaveCutMarket): the current ship docked there (also with the commander in its SRV or fighter, or on foot) moves
    /// into space next to it by the resettoorbit move, vehicles stowed; the safe place is the system's nav beacon (NativeCarrierManagement.SafePlace),
    /// since the cut market has no placement. A ship at a kept place with the commander on foot at, or riding a taxi to or from, a cut market stays
    /// where it is and the commander is back aboard. Whether a market is cut is a pure function of the rule over the uncut market (<see cref="UncutMarket"/>).
    /// Returns the outcome, null when nothing applies. Switching the cut off later does not dock him back.
    /// </summary>
    internal string? LeaveCutMarket(AccountState account)
    {
        if (Economy.SurfaceCut.Current is not {} cut) return null;
        if (NativeResetToOrbit.LeaveCutMarket(account, (system, market) => cut.Cuts(system) && cut.CutsMarket(system, UncutMarket(system, market)),
                carrierManagement.SafePlace, ResolveDestination) is not var (outcome, left)) return null;
        OfflineDiagnostics.Current?.Write(outcome is "moved" or "aboard" ? "info" : "warning", "data.authority", "galaxy.surface-cut.relocated",
            "A commander was at a surface market the surface cut leaves out; what was there was relocated.",
            new Dictionary<string, string?> { ["market"] = left?.ToString(CultureInfo.InvariantCulture), ["outcome"] = outcome, ["label"] = "POLICY" });
        return outcome;
    }
    /// <summary>
    /// The move of <see cref="LeaveCutMarket"/> for a station the served system document no longer names (every data update may drop one). Fleet carriers
    /// and colony markets follow the server's own records and are left alone; so is a market any other source still knows, and everything when no
    /// document is served (<see cref="StationGone"/>).
    /// </summary>
    internal string? LeaveGoneMarket(AccountState account)
    {
        if (NativeResetToOrbit.LeaveCutMarket(account, (system, market) => StationGone(account, system, market),
                carrierManagement.SafePlace, ResolveDestination) is not var (outcome, left)) return null;
        OfflineDiagnostics.Current?.Write(outcome is "moved" or "aboard" ? "info" : "warning", "data.authority", "save.station-gone.relocated",
            "A commander was at a station the served system no longer lists; what was there was relocated.",
            new Dictionary<string, string?> { ["market"] = left?.ToString(CultureInfo.InvariantCulture), ["outcome"] = outcome, ["label"] = "POLICY" });
        return outcome;
    }
    /// <summary>
    /// True when the client no longer has the station: the served document does not name it and no other source knows it. The commander's own journal
    /// is no such source (his Docked line names every station he ever used), but a station only the journal knows can still be the client's:
    /// <list type="bullet">
    /// <item>a surface port exists only in the served document: gone;</item>
    /// <item>an orbital station listed in the system's RPC67 text (<see cref="PostGenerationText"/>) is spawned from it: kept;</item>
    /// <item>else by its market id (POSTGEN overrides, EVIDENCE static RE): from 4.2e9 colony ports, which only RPC67 creates: gone; 1.0e9 to 4.2e9
    /// procedural stations the client generates itself: kept; below 1.0e9 the older stations, which the client builds in the systems of its own
    /// list only. POLICY: a keyed system may be on that list: kept; else gone.</item>
    /// </list>
    /// </summary>
    private bool StationGone(AccountState account, ulong system, ulong market)
    {
        const ulong Procedural = 1_000_000_000, Colony = 4_200_000_000;
        if (NativeStationBodies.ServerFramed(market) || starsystems.ServesMarket(account, system, market) != false) return false;
        if (UncutMarket(system, market) is null) return KnownStationFrame(system, market) is null;
        if (universe?.JournalOnlySurface(system, market) is not {} surface || markets.OpenPack()?.GetRawSystem(system)?.Market(market) is not null) return false;
        if (surface) return true;
        if (market is >= Procedural and < Colony || market < Procedural && NativeSystemKeys.HasKey(system)) return false;
        return PostGenerationText?.Invoke(system) is not {} text || !Names(text.Text, market);

        static bool Names(byte[] text, ulong market)
        {
            var id = market.ToString(CultureInfo.InvariantCulture); var json = System.Text.Encoding.UTF8.GetString(text);
            for (var at = json.IndexOf(id, StringComparison.Ordinal); at >= 0; at = json.IndexOf(id, at + 1, StringComparison.Ordinal))
                if ((at == 0 || !char.IsAsciiDigit(json[at - 1])) && (at + id.Length == json.Length || !char.IsAsciiDigit(json[at + id.Length]))) return true;
            return false;
        }
    }
    /// <summary>The raw post-generation texts of the override pack (which stations RPC67 gives the client); null: none served. Settable by tests.</summary>
    internal Func<ulong, PostGenerationOverride?>? PostGenerationText { get; set; }
    /// <summary>A market as the uncut sources list it (the surface cut's classifier input): the galaxy store's uncut view, else the raw pack market.</summary>
    internal Economy.EconomyMarket? UncutMarket(ulong system, ulong market)
    {
        try { return universe?.UncutMarket(system, market) ?? markets.OpenPack()?.GetRawSystem(system)?.Market(market); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { return null; }
    }
    /// <summary>The (system, market) pairs the commander is docked at: the current ship's station and the on-foot market.</summary>
    internal static IReadOnlyList<(ulong System, ulong Market)> DockedMarkets(AccountState account)
    {
        const ulong SystemMask = 0x007F_FFFF_FFFF_FFFFUL;
        if (account.NativeSave is not {} save) return [];
        var docked = new List<(ulong, ulong)>();
        if (save.Snapshot.Vessels.FirstOrDefault(ship => ship.Id == save.Snapshot.CurrentVesselId) is {MarketLocation: {} market} current)
            docked.Add((current.Location.Address & SystemMask, market.MarketId));
        if (save.OnFoot is {MarketId: {} footMarket, MarketFrame: {} frame}) docked.Add((frame.Address & SystemMask, footMarket));
        return docked;
    }
    private AccountState Account(DatabaseState state)
    {
        ObservePermitResources(state);
        // Only a stored account that was not disabled can own a data source.
        if (state.Accounts.TryGetValue(accountId, out var owner) && !owner.Disabled) return owner;
        throw new NativeDataException(401, "The selected local account is unavailable.");
    }
    /// <summary>The owned carrier of the dispatching commander when it is in <paramref name="system"/> (calls are serialized; see <see cref="ownedCarriers"/>).</summary>
    /// <summary>Frame and position of every served space site of a system (instances.0.arrival bodyAddr, posX/Y/Z); entries without them skipped.</summary>
    private IReadOnlyList<(ulong Body,double[] Position)> SpaceSitePositions(ulong system)
    {
        // Colonisation hubs of the system: every carrier keeps its distance from them too.
        var positions=new List<(ulong,double[])>(ColonyHubs(system).Select(hub=>(hub.BodyAddress!=0?hub.BodyAddress:system,hub.Position)));
        if(starsystems.SpaceSites.Current?.Find(system) is not {} entry)return positions;
        foreach(var site in entry.Sites)
        {
            try
            {
                if(site["instances"]?["0"]?["arrival"] is not System.Text.Json.Nodes.JsonObject arrival)continue;
                var body=arrival["bodyAddr"]?.GetValue<ulong>()??system;
                double[] at=[arrival["posX"]?.GetValue<double>()??double.NaN,arrival["posY"]?.GetValue<double>()??double.NaN,arrival["posZ"]?.GetValue<double>()??double.NaN];
                if(at.All(double.IsFinite))positions.Add((body,at));
            }
            catch(Exception error)when(error is InvalidOperationException or FormatException or OverflowException){}
        }
        return positions;
    }
    private Economy.ColonyPortSite? ColonyPort(ulong system)=>colonyPorts.FirstOrDefault(port=>port.System==system);
    /// <summary>A served colony object without a mission board (never a mission destination): a construction depot, the megaship hub or construction site,
    /// a finished installation or Horizons hub (<see cref="Economy.ColonyDepots.NoMissionBoard"/>), and the primary port while it lists no mission board
    /// (EDO_COLONISATION_PORT_MISSIONS off). A finished Odyssey settlement stays a destination.</summary>
    /// <summary>The document stamp of a port's host-body economies (<see cref="Economy.ColonyPortSite.EconomyStamp"/>): kept while they do not change,
    /// moved to the document clock (later than the previous stamp) when they first differ from the publication economy or change again.</summary>
    private long EconomyStamp(Economy.ColonyPortSite port,Economy.ColonyPortSite? previous)
    {
        if(!port.EconomyDerived)return 0;
        if(previous is not null&&previous.Economies.SequenceEqual(port.Economies))return previous.EconomyStamp;
        return Math.Max(starsystems.Clock(),(previous?.EconomyStamp??0)+1);
    }
    /// <summary>A finished Odyssey settlement's document stamp (<see cref="Economy.ColonyDepotSite.EconomyStamp"/>): kept while its economies and board
    /// switch do not change, moved to the document clock (later than the previous stamp) when they are first served by this host or change.</summary>
    private Economy.ColonyDepotSite SettlementStamp(Economy.ColonyDepotSite site,Economy.ColonyDepotSite? previous)
    {
        if(previous is not null&&previous.SettlementKey==site.SettlementKey)return site with{EconomyStamp=previous.EconomyStamp};
        // Past the clock, the previous stamp and the site's own stamps, so the change is later than any copy of this settlement served before.
        var own=Math.Max(Math.Max(site.Created,site.Moved),site.Stamp);
        return site with{EconomyStamp=Math.Max(starsystems.Clock(),Math.Max(previous?.EconomyStamp??0,previous is null?0:own)+1)};
    }
    /// <summary>A market of the commander's own colony (owner rule 2026-11-17, hostile mission families never target it): in one of his colony systems,
    /// his finished Odyssey settlement, or any market owned by the colony's faction there (the port's faction, the owner of his finished facilities).</summary>
    /// <summary>The site flags of a system for the mission context index, from <see cref="MissionContextSites"/> made again whenever the space-sites
    /// data changes (it may load after the index is bound).</summary>
    private MissionSystemFlags MissionContextSite(ulong system)
    {
        var source=starsystems.SpaceSites.Current;
        var known=Volatile.Read(ref contextSites);
        if(known is null||!ReferenceEquals(known.Source,source))Volatile.Write(ref contextSites,known=new(source,MissionContextSites(source)));
        return known.Sites.GetValueOrDefault(system&Economy.FactionIdentity.SystemMask);
    }
    private sealed record ContextSites(object? Source,Dictionary<ulong,MissionSystemFlags> Sites);
    private ContextSites? contextSites;
    /// <summary>The small static site sets of the mission context index: megaships and tourist beacons of the space-sites data, the passenger hubs.</summary>
    private static Dictionary<ulong,MissionSystemFlags> MissionContextSites(Economy.SpaceSites? spaceSites)
    {
        var sites=new Dictionary<ulong,MissionSystemFlags>();
        void Mark(ulong system,MissionSystemFlags flag){system&=Economy.FactionIdentity.SystemMask;sites[system]=sites.GetValueOrDefault(system)|flag;}
        try
        {
            foreach(var megaship in NativeMegashipFamily.FromSpaceSites(spaceSites))Mark(megaship.System,MissionSystemFlags.Megaship);
            foreach(var beacon in NativeSightseeingFamily.FromSpaceSites(spaceSites))Mark(beacon.System,MissionSystemFlags.TouristBeacon);
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {OfflineDiagnostics.Current?.Write("warning","missions","mci.sites","The space-sites data cannot be read; the index has no megaship or beacon flags.",exception:error);}
        foreach(var hub in NativePassengerRouteTable.Bundled.Hubs)Mark(hub.Address,MissionSystemFlags.Hub);
        return sites;
    }
    private bool OwnColonyDestination(ulong system,ulong market,string faction)
    {
        var hubs=colonyHubs;var ports=colonyPorts;
        if(!hubs.Any(hub=>hub.System==system)&&!ports.Any(port=>port.System==system))return false;
        return hubs.Any(hub=>hub.System==system&&(hub.Site.MarketId==market&&hub.Site.Facility is {Kind:Economy.ColonyFacilityKind.OdysseySettlement}
                ||hub.Site.Facility is not null&&hub.Site.Owner==faction))
            ||ports.Any(port=>port.System==system&&(port.MarketId==market||port.Faction==faction));
    }
    /// <summary>The body site of one of the commander's finished colony Odyssey settlements in that system (NativeCombatServices.AccessCrime).</summary>
    internal bool OwnColonySettlementSite(ulong system,ulong site)=>site!=0&&colonyHubs.Any(hub=>(hub.System&0x007F_FFFF_FFFF_FFFFUL)==system&&hub.Site.SiteId==site
        &&hub.Site.Facility is {Kind:Economy.ColonyFacilityKind.OdysseySettlement});
    /// <summary>
    /// Keeps one colony steward mission per finished colony Odyssey settlement of the commander while <see cref="ColonySteward"/> is on (giver: the
    /// colony's primary port and faction; the settlement's body site carries the grant), and removes every steward mission whose settlement is gone or
    /// when the switch is off. Returns whether the mission ledger changed (it is part of this dispatch's transaction).
    /// </summary>
    /// <summary>The colony settlement is served renderably (<see cref="Economy.ColonyDepots.SurfaceRenderable"/>). Test seam:
    /// <see cref="ColonySettlementServedOverride"/>.</summary>
    private bool ColonySettlementServed(ulong system,Economy.ColonyDepotSite site)
        =>ColonySettlementServedOverride is {} seam?seam(system,site.MarketId):Economy.ColonyDepots.SurfaceRenderable(site);
    internal Func<ulong,ulong,bool>? ColonySettlementServedOverride{get;set;}
    internal bool StewardStep(AccountState account)
    {
        var prefix=NativeServerMissions.ColonySteward+":";
        var wanted=new Dictionary<string,(ulong System,Economy.ColonyDepotSite Site,Economy.ColonyPortSite Port)>(StringComparer.Ordinal);
        if(ColonySteward&&colonisation.Enabled)
            foreach(var (system,site) in colonyHubs)
                // Only a settlement the client can render (development; owner rule 2026-11-19). A colony settlement is served from the
                // colonisation data with its own body address, not through the galaxy placement merge (NativeSystemPoi.Renderable / MissionUsable
                // would wrongly reject it), so its own served shape is the test.
                if(site.Facility is {Kind:Economy.ColonyFacilityKind.OdysseySettlement}&&colonyPorts.FirstOrDefault(port=>port.System==system) is {} port
                    &&ColonySettlementServed(system,site))
                    wanted[NativeServerMissions.Tag(NativeServerMissions.ColonySteward,site.MarketId.ToString(System.Globalization.CultureInfo.InvariantCulture))]=(system,site,port);
        var changed=false;
        foreach(var stale in account.NativeMissions.Active.Where(mission=>mission.ServerAssigned is {} tag&&tag.StartsWith(prefix,StringComparison.Ordinal)&&!wanted.ContainsKey(tag))
            .Select(mission=>mission.ServerAssigned!).ToArray())
            changed|=NativeServerMissions.Remove(account,stale);
        foreach(var (tag,(system,site,port)) in wanted)
        {
            var faction=MissionWorld.Factions(system)?.FirstOrDefault(value=>value.Name==port.Faction)?.Id??0;
            var giver=new NativeServerMissions.Giver(system,port.SystemName,port.MarketId,port.Name,faction,port.Faction);
            changed|=NativeServerMissions.Keep(account,tag,giver,UnixNow(),0,null,"ColonySteward",offer=>
            {
                offer.DestinationMarket=site.MarketId;offer.DestinationMarketName=site.Name;offer.DestinationSystem=system;offer.DestinationSystemName=port.SystemName;
                offer.DestinationFaction=faction;offer.DestinationFactionName=port.Faction;offer.SettlementSite=site.SiteId;
            }).Changed;
        }
        return changed;
    }
    private bool ColonyWithoutMissionBoard(ulong market)=>colonyHubs.Any(hub=>hub.Site.MarketId==market&&Economy.ColonyDepots.NoMissionBoard(hub.Site))
        ||colonyPorts.Any(port=>port.MarketId==market&&!port.Missions);
    /// <summary>The settlement states the active missions of every commander of the host hold (NativeMissionContext.SettlementPins, merged: earliest pin
    /// wins), by system; refreshed by every dispatch.</summary>
    private IReadOnlyDictionary<ulong,IReadOnlyDictionary<ulong,string>> settlementPins=new Dictionary<ulong,IReadOnlyDictionary<ulong,string>>();
    private IReadOnlyList<Economy.ColonyDepotSite> ColonyHubs(ulong system)
    {
        var hubs=colonyHubs.Where(hub=>hub.System==system).Select(hub=>hub.Site).ToArray();
        return hubs.Length>0?hubs:[];
    }
    /// <summary>Refreshes <see cref="colonyHubs"/> from the account and drops the cached documents of every system whose hubs changed.</summary>
    private void ObserveColonies(AccountState account)
    {
        var before=colonyHubs;
        // A finished Odyssey settlement lists the board with the port's switch, and its economy/board stamp follows the port's EconomyStamp pattern.
        var settlementMissions=ColonyPortMissions;
        var after=colonisation.Sites(account).Select(hub=>hub.Site.Facility is {Kind:Economy.ColonyFacilityKind.OdysseySettlement}
            ?(hub.System,Site:SettlementStamp(hub.Site with{Missions=settlementMissions},before.FirstOrDefault(previous=>previous.Site.MarketId==hub.Site.MarketId).Site)):hub).ToArray();
        colonyHubs=after;
        static string Key(IEnumerable<(ulong System,Economy.ColonyDepotSite Site)> hubs,ulong system)=>string.Join(";",hubs.Where(hub=>hub.System==system)
            .Select(hub=>string.Join(",",hub.Site.MarketId,hub.Site.Created,hub.Site.BodyAddress,string.Join(" ",hub.Site.Position),hub.Site.Name,hub.Site.SystemKey,hub.Site.Megaship,
                hub.Site.ConstructionSite,hub.Site.Departure?.Timestamp,hub.Site.Departure?.State,hub.Site.Planetary,hub.Site.Facility?.Gameplay,hub.Site.Template,hub.Site.Owner,hub.Site.Stamp,
                hub.Site.SettlementKey,hub.Site.OwnerGovernment)));
        foreach(var system in before.Concat(after).Select(hub=>hub.System).Distinct())
            if(Key(before,system)!=Key(after,system))starsystems.Invalidate(system);
        // The port's shipyard and outfitting stock (ColonyPortStock, POLICY): the host's price list at the level of the colony's finished facilities.
        var portPrices=ColonyPortPrices?.Invoke();var portMissions=ColonyPortMissions;var portLivery=ColonyPortLivery;
        var portsBefore=colonyPorts;
        IReadOnlyList<Economy.ColonyPortSite> portsAfter=colonisation.Ports(account)
            .Select(port=>ColonyPortStock.With(port,portPrices,colonisation.FinishedFacilities(account,port.System)) with{Missions=portMissions})
            // The TEST opt-in only paints a port the architect never customised (a fitted or removed livery has a stamp of its own).
            .Select(port=>port.LiveryStamp==0&&Economy.ColonyDepots.LiveryFor(port.Template,portLivery) is {} livery?port with{Livery=livery,LiveryStamp=colonyLiveryStamp}:port)
            .Select(port=>port with{EconomyStamp=EconomyStamp(port,portsBefore.FirstOrDefault(previous=>previous.MarketId==port.MarketId))}).ToArray();
        colonyPorts=portsAfter;
        // The document names the port and lists its services: a rename, a stock that appeared (or left), the mission switch and the livery rebuild it.
        static string PortKey(Economy.ColonyPortSite? port)=>port is null?"":string.Join("\u001f",port.MarketId,port.Name,port.Shipyard.Count>0,port.Outfitting.Count>0,port.Missions,port.Livery,
            string.Join(",",port.Economies.Select(item=>item.Economy+"="+item.Proportion.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            // online.economy.colonyLevels: the levels, population and links (empty while the switch is off).
            port.Levels?.Key,port.Links?.Key,port.LevelsStamp);
        foreach(var system in portsBefore.Concat(portsAfter).Select(port=>port.System).Distinct())
            if(PortKey(portsBefore.FirstOrDefault(port=>port.System==system))!=PortKey(portsAfter.FirstOrDefault(port=>port.System==system)))starsystems.Invalidate(system);
        colonyPostGeneration.Update(portsAfter,universe is {} store2?system=>store2.GetBodies(system):null);
    }
    /// <summary>A system without any station the host knows (economy pack absence, galaxy store): a colonisation claim target.</summary>
    private bool ColonyClaimable(ulong address)
    {
        try
        {
            if(starsystems.OpenPack() is not {} pack||pack.GetSystem(address) is not null||!pack.AbsenceIsAuthoritative(address))return false;
            return universe?.Synthesize(address) is not {Markets.Count:>0};
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return false;}
    }
    // A host can have a starsystem catalogue without a trading pack. Only use measured coordinates.
    private (double X,double Y,double Z)? ProgressCoordinates(ulong system) =>
        markets.SystemInfo(system)?.Coords??CatalogSystem(system)?.Coords;

    /// <summary>
    /// The facts a new beacon visit is decided on (<see cref="NativeBeaconEvents"/>), read once per visit after the dispatch committed: the
    /// BGS view of the system (government, security, the controller's states) and whether it is a Thargoid front with the war world on.
    /// Null: the system is not in the trading pack (base policy).
    /// </summary>
    private BeaconFacts? BeaconFactsOf(ulong system)
    {
        if(TaxiSystem(system) is not {} view)return null;
        var controller=view.ControllingFaction;
        var government=view.Government.Length>0?view.Government:controller?.Government??"";
        IReadOnlyList<string> states=controller is null?[]
            :[..new[]{controller.State}.Concat(controller.ActiveStates).Select(Economy.MarketModel.NormalizeState).Where(s=>s.Length>0&&s!="none").Distinct()];
        var front=starsystems.ThargoidWorld?.IsBeaconFront(system,view.Name)==true;
        return new(government.Contains("anarchy",StringComparison.OrdinalIgnoreCase),view.Security,states,front);
    }

    private Economy.SystemEconomy? CatalogSystem(ulong address)
    {
        try{return starsystems.OpenPack()?.GetSystem(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }
    private string? ColonySystemName(ulong address)
    {
        try{return universe?.GetSystem(address)?.Name;}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }
    private IReadOnlyList<Economy.SyntheticCarrierSite>? OwnedOnly(ulong system)
    {
        var sites=ownedCarriers.SelectMany(mine=>mine.System==system?[mine.Site]:mine.Incoming is {} coming&&coming.System==system?[coming.Site]:Array.Empty<Economy.SyntheticCarrierSite>())
            .ToArray();
        return sites.Length>0?sites:null;
    }
    private IReadOnlyList<Economy.SyntheticCarrierSite>? OwnedCarrierSites(ulong system)
    {
        var owned=OwnedOnly(system);
        // NPC shuttle carriers are listed like the owned carrier (never replacing the pack's carriers on their own; lastChanged follows their edges).
        var visiting=NpcSites(system);
        return visiting.Count==0?owned:[..owned??[],..visiting];
    }
    /// <summary>market/list of the owned carrier's market for owner/marketprice (the commander's inventory, as market/list serves it).</summary>
    private string CarrierMarketList(DatabaseState state,AccountState account,ulong system,ulong market,bool blackMarket)
    {
        using var inventory=NativeMarketServices.Inventory(account);
        return markets.CarrierListFor(state,account,system,market,inventory.RootElement,blackMarket);
    }
    /// <summary>
    /// The shipyard contracts awaiting their charge and the refunds due (CARRIER-CONTRACTS.md), in the main-menu window after the claims and fines, inside
    /// the dispatch transaction. Never throws: a fault restores the save, the contracts and the wallet rows of this step and is logged (retried next time).
    /// </summary>
    private void PayPiracy(AccountState account)
    {
        // Off (online.economy.colonyPiracy): only a colony that already keeps a record moves its clock (nothing is paid); nothing is written otherwise.
        if (!colonisation.Enabled || account.NativeSave is null || !account.NativeColonisation.Claims.Any(claim => claim?.Piracy is not null
            || colonisation.PiracyOn && claim?.Facilities.Any(facility => facility?.IsBuilt == true && Economy.ColonySystemLevels.IsPirateBase(facility.TemplateId)) == true)) return;
        // The colony ports of THIS commander's ledger before the sector is valued: the colony's own market (distance 0) is read from them, and they are otherwise
        // refreshed only later in the dispatch (after a restart, or in co-op after another commander's dispatch, they would be missing or someone else's).
        ObserveColonies(account);
        // Commit replaces the save and the inventory the credits are read from; the claims' piracy records are restored with them on a fault.
        var save = account.NativeSave; var commander = account.Commander; var rows = account.WalletScratch?.Pending.Count ?? 0;
        var records = account.NativeColonisation.Claims.Where(claim => claim is not null).Select(claim => (Claim: claim, Record: claim.Piracy, Day: claim.Piracy?.Day ?? 0,
            Rows: claim.Piracy?.Rows.ToList())).ToList();
        try { colonisation.PayKickbacks(account, carrierManagement.Horizon(account).Horizon, PiracyLoss); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            account.NativeSave = save; account.Commander = commander;
            account.WalletScratch?.Pending.RemoveRange(rows, account.WalletScratch.Pending.Count - rows);
            foreach (var (claim, record, day, kept) in records) { claim.Piracy = record; if (record is not null) { record.Day = day; record.Rows = kept!; } }
            OfflineDiagnostics.Current?.Write("error", "business.colonisation", "colony.piracy.failed", "The pirate kickback failed; nothing moved, retried at the next main menu.", exception: error);
        }
    }
    /// <summary>Populated systems a pirate sector reads at most (a bound: about 60 lie within 20 ly in the densest bubble regions).</summary>
    private const int MaximumPiracySector = 512;
    /// <summary>
    /// The simulated daily loss of a pirate colony's sector (brief B1, B2): the colony itself at distance 0 and every populated system within 20 ly (the mission
    /// neighbour grid), each with its served security level and the value of the goods on sale (stock × the price the station sells at, over the rows market/list
    /// serves without a commander's trades; read from the route index, never a shard). Null while the grid or the route index is still building, so the clock
    /// waits. Without a grid or index for good, or without the colony's coordinates, the colony's own market is the sector.
    /// </summary>
    /// <summary>POLICY: after a sector that was not ready (grid or route index still building) the next attempt waits this long; after an unreadable sector, an
    /// hour. Until then a main menu answers at once without a scan (the clock waits; the days are paid at the next successful attempt).</summary>
    private const long PiracyNotReadySeconds = 600, PiracyUnreadableSeconds = 3600;
    /// <summary>The next attempt per colony system after a sector that gave no answer (in memory; a restart tries at once).</summary>
    private readonly Dictionary<ulong, long> piracyRetry = new();
    private double? PiracyLoss(ulong colony, int bases)
    {
        var now = UnixNow();
        if (piracyRetry.TryGetValue(colony, out var next) && now < next) return null;
        double? loss;
        try { loss = SectorLoss(colony, bases, now); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning", "business.colonisation", "colony.piracy.sector.unreadable", "A pirate colony's sector could not be read; its kickback waits an hour.",
                new Dictionary<string, string?> { ["target"] = colony.ToString(CultureInfo.InvariantCulture) }, error);
            piracyRetry[colony] = now + PiracyUnreadableSeconds;
            return null;
        }
        if (loss is null) piracyRetry[colony] = now + PiracyNotReadySeconds; else piracyRetry.Remove(colony);
        return loss;
    }
    private double? SectorLoss(ulong colony, int bases, long now)
    {
        if (markets.Reference is not { } reference) return null;
        var sector = new List<Economy.PiracySectorSystem>();
        // The colony's own market (distance 0, the heaviest weight): its port as this commander's ledger serves it now (PayPiracy observes the colonies first).
        if (markets.SystemInfo(colony) is { } own) sector.Add(new(0, Economy.StarsystemProfile.Levels(own).Security, GoodsValue(own, reference, now)));
        (double X, double Y, double Z)? point;
        try { point = universe?.GetSystem(colony)?.Coords; }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { point = null; }
        if (point is { } at && piracyNeighbours is { } grid)
        {
            if (grid.Index is null && !grid.Refused) { grid.Start(); return null; }
            var index = routeIndexHost?.Current();
            if (index is null && routeIndexHost is { Refused: false }) return null;
            var skipped = 0;
            if (index is not null)
                foreach (var neighbour in grid.Near(colony, at, Economy.ColonyPiracy.RadiusLy, MaximumPiracySector))
                {
                    if (neighbour.System == colony) continue;
                    // One unreadable neighbour is left out of the day's sector rather than stalling the whole colony.
                    try
                    {
                        if (index.ReadHead(neighbour.System) is not { } head) continue;
                        var system = markets.PricedSystem(index.Materialize(index.Full(head)), reference);
                        sector.Add(new(neighbour.DistanceLy, Economy.StarsystemProfile.Levels(system).Security, GoodsValue(system, reference, now)));
                    }
                    catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException) { skipped++; }
                }
            if (skipped > 0) OfflineDiagnostics.Current?.Write("warning", "business.colonisation", "colony.piracy.sector.partial", "Some systems of a pirate colony's sector were unreadable and left out.",
                new Dictionary<string, string?> { ["target"] = colony.ToString(CultureInfo.InvariantCulture), ["skipped"] = skipped.ToString(CultureInfo.InvariantCulture) });
        }
        return Economy.ColonyPiracy.Loss(bases, sector);
    }
    private double GoodsValue(Economy.SystemEconomy system, Economy.EconomyReference reference, long now) =>
        system.Markets.Where(market => !market.IsFleetCarrier).Sum(market => Economy.ColonyPiracy.GoodsValue(market, markets.ListedRows(system, market, null, now * 1000, reference)));
    private static int eliteFailureReported;
    private void SettlePermits(AccountState account, NativeUniverseResources resources)
    {
        var now = UnixNow();
        // The owner's Elite rule first (docs/PERMITS.md "Elite"), so a queued purchase of a permit it grants is skipped without a charge. The served
        // catalogue is parsed only for a story permit not held yet; a story permit needs an official key (NativeSystemKeys) for every system it lists.
        try
        {
            IReadOnlyDictionary<uint, ulong[]>? catalogue = null;
            NativePermitShop.GrantElite(account, id => (catalogue ??= NativePermitShop.CatalogueSystems(PermitDocument(account, resources))).GetValueOrDefault(id),
                NativeSystemKeys.HasOfficial, "main-menu");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Once per process: the pass runs at every main-menu call.
            if (Interlocked.Exchange(ref eliteFailureReported, 1) == 0)
                OfflineDiagnostics.Current?.Write("warning", "business.permits", "permit.elite.failed", "Elite permits were not checked: the key table or the catalogue is unavailable.", exception: error);
        }
        if (account.NativePermits is { Pending.Count: > 0 })
        {
            // Commit replaces the save the credits are read from; the profile list and the ledger are restored with it on a fault.
            var save = account.NativeSave; var commander = account.Commander; var rows = account.WalletScratch?.Pending.Count ?? 0;
            var permits = account.NativeProfile.SystemPermits.ToList(); var regions = account.NativeProfile.RegionPermits.ToList();
            var ledger = UnknownMembers.Copy(account.NativePermits);
            try
            {
                if (NativePermitShop.Settle(account, now) is { } result)
                {
                    using var language = TerminalLanguage.Scope(NativeGameLanguage.Of(account));
                    var (subject, body) = NativePermitShop.Mail(result);
                    NativeChatCommands.ServerMail(account, subject, body, now);
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                account.NativeSave = save; account.Commander = commander;
                account.WalletScratch?.Pending.RemoveRange(rows, account.WalletScratch.Pending.Count - rows);
                account.NativeProfile.SystemPermits = permits; account.NativeProfile.RegionPermits = regions;
                account.NativePermits = ledger;
                if (account.NativePermits is not null) account.NativePermits.Pending.Clear();
                OfflineDiagnostics.Current?.Write("error", "business.permits", "permit.settle.failed", "Queued permit purchases failed; nothing was charged and they are dropped.", exception: error);
            }
        }
        try
        {
            NativePermitShop.RestoreOwned(account);
            // No faction index (a pack without one): the issuers cannot be named, so the reputation permits stay as they are.
            if (starsystems.OpenPack()?.FactionIndex is { } index) NativePermitShop.GrantReputation(account, index.Id, "main-menu");
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning", "business.permits", "permit.reputation.failed", "Reputation permits were not checked: the faction index is unavailable.", exception: error);
        }
    }
    /// <summary>Merc Gear of the first public version (NativeMercGearRepair), in the main-menu window: on a fault the save stays as it was, logged, tried again at the
    /// next main menu.</summary>
    private void RepairMercGear(AccountState account)
    {
        var save = account.NativeSave; var commander = account.Commander;
        try { NativeMercGearRepair.Apply(account, shipyard.For(account).Prices(), shipyard.ModuleCatalogue()); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            account.NativeSave = save; account.Commander = commander;
            OfflineDiagnostics.Current?.Write("error", "business.shipyard", "merc.repair.failed", "Merc Gear of the first version could not be repaired; the save stays as it was, tried again at the next main menu.", exception: error);
        }
    }
    /// <summary>The fuel capacity of refitted ships (NativeFuelTanks), in the main-menu window; a fault leaves the save as it was, as above.</summary>
    private static void RepairFuelCapacity(AccountState account)
    {
        var save = account.NativeSave; var commander = account.Commander;
        try { NativeFuelTanks.Repair(account); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            account.NativeSave = save; account.Commander = commander;
            OfflineDiagnostics.Current?.Write("error", "business.shipyard", "fuel.capacity.repair.failed", "The fuel capacity of a refitted ship could not be corrected; the save stays as it was, tried again at the next main menu.", exception: error);
        }
    }
    /// <summary>The approach suite of Copperheads sold without one (NativeApproachSuiteRepair), in the main-menu window; a fault leaves the save as it was.</summary>
    private static void RepairApproachSuite(AccountState account)
    {
        var save = account.NativeSave; var commander = account.Commander;
        try { NativeApproachSuiteRepair.Apply(account); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            account.NativeSave = save; account.Commander = commander;
            OfflineDiagnostics.Current?.Write("error", "business.shipyard", "approach.suite.repair.failed", "A Copperhead could not be given its approach suite; the save stays as it was, tried again at the next main menu.", exception: error);
        }
    }
    /// <summary>The 4.5 Kill Warrant Scanner refund (NativeKillWarrantRefund) of the main-menu window: on a fault nothing moves (the save, the inventory, the squadron
    /// bank and the pending wallet rows are restored), it is logged and retried at the next main menu.</summary>
    private static void RefundKillWarrantScanners(AccountState account)
    {
        if (account.NativeSave is null || !NativeContentBuild.LawAndDisorder(account)) return;
        var save = account.NativeSave; var commander = account.Commander; var rows = account.WalletScratch?.Pending.Count ?? 0;
        var squadron = account.NativeProfile?.Squadron; var bank = squadron?.BankCredits;
        try { NativeKillWarrantRefund.Apply(account); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            account.NativeSave = save; account.Commander = commander;
            account.WalletScratch?.Pending.RemoveRange(rows, account.WalletScratch.Pending.Count - rows);
            if (squadron is not null) squadron.BankCredits = bank;
            OfflineDiagnostics.Current?.Write("error", "business.shipyard", "kws.refund.failed", "The Kill Warrant Scanner refund failed; nothing moved, retried at the next main menu.", exception: error);
        }
    }
    private void SettleGoalRewards(AccountState account)
    {
        // Commit replaces both the save and the inventory the credits are read from: both, and the goal ledger, are restored on a fault.
        var save = account.NativeSave; if (save is null) return;
        var commander = account.Commander; var rows = account.WalletScratch?.Pending.Count ?? 0;
        var ledger = account.NativeCommunityGoals; var generated = ledger.Generated.ToList();
        var entries = ledger.Entries.Select(entry => (Entry: entry, entry.Redeemed, entry.RewardPaid)).ToList();
        try { communityGoals.SettleLapsed(account); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            account.NativeSave = save; account.Commander = commander;
            account.WalletScratch?.Pending.RemoveRange(rows, account.WalletScratch.Pending.Count - rows);
            ledger.Generated.Clear(); ledger.Generated.AddRange(generated);
            ledger.Entries.Clear();
            foreach (var (entry, redeemed, paid) in entries) { entry.Redeemed = redeemed; entry.RewardPaid = paid; ledger.Entries.Add(entry); }
            OfflineDiagnostics.Current?.Write("error", "community.goals", "goal.lapsed.failed", "The unclaimed community goal rewards failed; nothing moved, retried at the next main menu.", exception: error);
        }
    }
    private void SettleContracts(AccountState account)
    {
        if (!NativeCarrierContractRules.All(account).Any(item => item.Status == NativeCarrierContract.Unpaid || item.RefundDue > 0)) return;
        // Commit replaces both the save and the inventory the credits are read from: both are restored on a fault.
        var save = account.NativeSave; var commander = account.Commander; var rows = account.WalletScratch?.Pending.Count ?? 0;
        var books = account.NativeFleetCarrier!.Owned.Select(carrier => (Carrier: carrier, Book: UnknownMembers.Copy(carrier.Contracts))).ToList();
        try { NativeCarrierContractRules.Settle(account, UnixNow()); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            account.NativeSave = save; account.Commander = commander;
            account.WalletScratch?.Pending.RemoveRange(rows, account.WalletScratch.Pending.Count - rows);
            foreach (var (carrier, book) in books) carrier.Contracts = book;
            OfflineDiagnostics.Current?.Write("error", "business.carrier", "carrier.contract.settle.failed", "The shipyard contract charges failed; nothing moved, retried at the next main menu.", exception: error);
        }
    }
    private void ObserveOwnedCarrier(AccountState account)
    {
        // Arrival countdowns are derived on Local News reads; the dispatch prepass creates no personal countdown mail.
        // The 30-day inactivity rule (NativeCarrierActivity): ONE horizon for every catch-up of this pass (route hops, NPC trade, upkeep), read
        // before any of them (the NPC clock stands in for an unstamped account) and before the activity stamp at the end of the pass.
        var (horizon,lastActivity)=carrierManagement.Horizon(account);
        // A scheduled jump whose time has passed moves the carrier, and a running route requests its due hops up to the horizon (both systems
        // become stale; commits with this call).
        carrierManagement.Advance(account,horizon);
        // A commander aboard an NPC shuttle carrier follows it once its jump completed, and a rebuy berth at an NPC carrier follows the carrier
        // (commits with this call; NativeNpcCarriers.Advance / FollowBerth). POLICY: an NPC fault is logged and never fails the dispatch.
        NpcCarrierRef? aboardNpc=null;
        try{if(npcCarriers.Advance(account,npcCarriers.Clock(),null,carrierManagement.Carry) is {Outcome:"completed"} ride){placedSystems.Add(ride.From);placedSystems.Add(ride.To);}}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("error","business.carrier","npc.carrier.prepass.failed","The NPC carrier ride-along check failed.",exception:error);}
        try{npcCarriers.FollowBerth(account,npcCarriers.Clock());}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("error","business.carrier","npc.carrier.prepass.failed","The NPC carrier rebuy berth check failed.",exception:error);}
        try{aboardNpc=npcCarriers.Aboard(account);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("error","business.carrier","npc.carrier.prepass.failed","The NPC carrier aboard check failed.",exception:error);}
        var aboardChanged=npcContext?.Aboard!=(aboardNpc?.Carrier.MarketId??0);
        npcContext=new(account.NativeSave?.Profile.CurrentSystem??0,account.NativeSave?.Profile.CurrentSystemKey??"",aboardNpc?.Carrier.MarketId??0,
            aboardNpc is not null&&carrierManagement.LoadWindowOpen);
        // POLICY mod: simulated NPC visitors trade with the owned carrier's bar and Secure Warehouse for the hours since the last dispatch
        // (EDO_CARRIER_NPC_TRADE; stock and bank balance only, commits with this call).
        carrierManagement.Trade(account,horizon);
        // Weekly upkeep (EDO_CARRIER_UPKEEP, default off: the clock moves, nothing is charged; commits with this call).
        carrierManagement.Upkeep(account,horizon);
        // Delivery orders (CARRIER-ORDERS.md): the batches landed by the catch-up are billed now, after the NPC trade and the upkeep, so the wallet's
        // hourly NPC rows keep their period times (the reserve keeps the money aside meanwhile); commits with this call.
        carrierManagement.BillOrders(account);
        carrierManagement.RequestLocalTritium(account);
        // The game activity stamp (at most hourly), after the catch-ups above, so they clipped to the previous activity; commits with this call.
        carrierManagement.Touch(account,lastActivity);
        // A carrier still parked by the body-0 rule moves to its vendor station's body once that is known (commits with this call).
        if(carrierVendor.Replace(account) is {} replaced)placedSystems.Add(replaced);
        // A carrier that jumped onto the stale body-0 pose moves to its system's nav beacon anchor with the places keyed by its market (commits with this call).
        carrierManagement.Reanchor(account);
        var previousCarriers=ownedCarriers;var now=UnixNow();
        if(carrierManagement.SupportSettings.CombatCover)
            NativeScenarioFeeds.Shared.PublishCover(account.NativeUserId,CarrierCombatCover.Read(account,carrierManagement.SupportSettings,now));
        var sites=new List<OwnedCarrierSite>();
        foreach(var carrier in account.NativeFleetCarrier?.Owned??[])
            if(NativeCarrierVendor.Site(account,carrier,carrier.SystemAddress,now,carrierManagement.WithholdsStarsystemDeparture(account,carrier),
                colonisation.CarrierContactServed,colonisation.CarrierContactServed?colonisationCarrierStamp:0) is {} site)
                sites.Add(new(carrier.SystemAddress,site,NativeCarrierVendor.IncomingSite(account,carrier,now),carrier.VanityName,carrier.IsSquadron));
        ownedCarriers=sites;
        // The served departure (schedule, cancel, each state bucket, the load-window guard) and the incoming listing are part of the cached built
        // documents: a change drops them, so the next starsystem read carries the current state (a few rebuilds per jump). Per carrier (by id).
        static bool Same(Economy.CarrierSiteDeparture? a,Economy.CarrierSiteDeparture? b)=>a is null?b is null:a.SameAs(b);
        foreach(var id in sites.Select(s=>s.Site.Id).Concat(previousCarriers.Select(s=>s.Site.Id)).Distinct())
        {
            var owned=sites.FirstOrDefault(s=>s.Site.Id==id);var previous=previousCarriers.FirstOrDefault(s=>s.Site.Id==id);
            if(owned is not null&&previous is {} before&&before.System==owned.System&&!Same(owned.Site.Departure,before.Site.Departure))
                placedSystems.Add(owned.System);
            var (incomingNow,incomingBefore)=(owned?.Incoming,previous?.Incoming);
            if(incomingNow?.System!=incomingBefore?.System)
            {
                if(incomingBefore is {} gone)placedSystems.Add(gone.System);
                if(incomingNow is {} coming)placedSystems.Add(coming.System);
            }
            else if(incomingNow is {} coming&&!Same(coming.Site.Incoming,incomingBefore!.Value.Site.Incoming))placedSystems.Add(coming.System);
        }
        // Invalidated only after the new carrier is observable, so no rebuild in between caches a document without it.
        foreach(var system in placedSystems)starsystems.Invalidate(system);
        placedSystems.Clear();
        // EDO_PUSH only (null hub: nothing runs): cache the owned carrier's in-world plan for bodysiteInstanceUpdate; pushed after the commit.
        OfflinePushHub.Current?.Carrier.Observe(account,UnixNow(),carrierManagement.WithholdsStarsystemDeparture(account));
        // EDO_PUSH only: the NPC shuttle carrier the commander is aboard gets the same pushes (its plan, after the commit).
        // A commander who just boarded owes the carrier's current departure (the record from the starsystem read may predate it).
        if(OfflinePushHub.Current is {} pushes&&npcContext is {} npc)
        {
            try
            {
                var aboardView=aboardNpc is null?null:npcCarriers.View(aboardNpc,npcCarriers.Clock(),npc.Key,npc.Withhold);
                pushes.NpcCarrier.ObserveView(aboardView,aboardView is null?"":npc.Key(aboardView.System),npc.CurrentSystem,aboardView is not null,npc.Withhold);
                if(aboardChanged&&aboardView is not null)pushes.NpcCarrier.Resend();
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("error","push.carrier","push.npc.observe.failed","The NPC carrier push plan could not be built.",exception:error);}
        }
        // EDO_PUSH only: the comms session follows the commander's system data channel. This is the pre-dispatch (already committed) system;
        // InvokeAsync observes the dispatch's committed system again after the commit.
        OfflinePushHub.Current?.ObserveSystem(account.NativeSave?.Profile.CurrentSystem??0);
        ObserveNavVisitors(account.NativeSave?.Profile.CurrentSystem??0);
    }
    /// <summary>
    /// The navigator's visiting carriers of <paramref name="system"/> (TEST server only: nothing runs unless the navigator is enabled): the NPC shuttle
    /// carriers listed there and the synthetic players' carriers, read here under the call gate and published as one snapshot for the terminal thread
    /// (<see cref="navVisitors"/>). POLICY: a fault is logged and never fails the dispatch (the list then keeps the owned carriers only).
    /// </summary>
    internal void ObserveNavVisitors(ulong system)
    {
        if(!Navigator.Enabled||system==0)return;
        try
        {
            var carriers=new List<(Economy.SyntheticCarrierSite,string?,string,string?)>();
            foreach(var site in NpcSites(system))
                carriers.Add((site,npcCarriers.Fleet?.ById(site.Id)?.Carrier.Name,NavigatorCarrier.Npc,NavigatorCarrier.OpenAccess));
            foreach(var carrier in syntheticPlayers.CarriersIn(system))
                carriers.Add((new(carrier.Id,carrier.MarketId,carrier.Callsign,carrier.Instance,carrier.Position,carrier.Rotation,carrier.Arrival),carrier.VanityName,
                    NavigatorCarrier.Other,carrier.Docking));
            navVisitors=new(system,carriers);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            navVisitors=null;
            OfflineDiagnostics.Current?.Write("warning","navigator","nav.carriers.failed","The navigator's visiting carriers could not be read.",exception:error);
        }
    }
    /// <summary>The commander whose queued fines this dispatch settled in flight (crimeUpdate after the commit); 0: none. Under the call gate.</summary>
    private uint inFlightCrimeUser;
    /// <summary>RPC0 texts NativeCrime2Services.Observe returned in the current transaction attempt (reset per attempt), published after the commit.</summary>
    private (uint User,string Text)[] crime2Pushes=[];
    /// <summary>
    /// The queued claim and fine payments, settled at a traderoutes call in a selected session (dock, nav beacon scan; PAYMENT-SETTLE-MOMENTS.md
    /// "Recommended change"). Only when something is queued (so the claim deadline sweep keeps its main-menu cadence), the call costs 0 and the
    /// client's finalBalance equals the server balance: a client already out of sync settles nothing (logged), the main menu pays it later.
    /// Same order and code as the main menu (SettleClaims, then SettleFines): inside the dispatch transaction, mailed, never throws.
    /// </summary>
    private void SettleInFlight(AccountState account, IReadOnlyDictionary<string,string> fields)
    {
        if (account.NativeJustice is not { } ledger || ledger.PendingPayments.Count + ledger.PendingFines.Count == 0 || account.NativeSave is null) return;
        if (fields.GetValueOrDefault("cost") != "0"
            || !long.TryParse(fields.GetValueOrDefault("finalBalance"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var final)) return;
        var credits = NativeStationModel.Current(account).Snapshot.Credits;
        if (final != credits)
        {
            OfflineDiagnostics.Current?.Write("warning", "chat", "justice.settle.deferred", "Queued payments wait for the main menu: the client's balance differs from the server's.",
                new Dictionary<string,string?> { ["finalBalance"] = final.ToString(CultureInfo.InvariantCulture), ["credits"] = credits.ToString(CultureInfo.InvariantCulture) });
            return;
        }
        var (claims, fines) = (ledger.PendingPayments.Count, ledger.PendingFines.Count);
        var rows = LegalRows(account);
        chatCommands.SettleClaims(account);
        chatCommands.SettleFines(account);
        if (LegalRows(account) != rows && account.NativeUserId != 0) inFlightCrimeUser = account.NativeUserId;
        OfflineDiagnostics.Current?.Write("info", "chat", "justice.settle.inflight", "Queued payments settled at a docking or nav beacon scan.",
            new Dictionary<string,string?> { ["claims"] = claims.ToString(CultureInfo.InvariantCulture), ["fines"] = fines.ToString(CultureInfo.InvariantCulture),
                ["charged"] = (credits - NativeStationModel.Current(account).Snapshot.Credits).ToString(CultureInfo.InvariantCulture) });
    }
    /// <summary>The game's fine and bounty rows as one comparable value (count and total): a change asks the client to re-read its legal map.</summary>
    private static (int, long) LegalRows(AccountState account)
    {
        var rows = NativeFinePayments.Rows(account);
        return (rows.Count, rows.Aggregate(0L, (sum, row) => NativeWallet.Saturate(sum, row.Value)));
    }
    /// <param name="worldMark">The account's world-event mark taken before this transaction (a news read publishes what changed so far first).</param>
    private NativeDataReply Dispatch(DatabaseState state, AccountState account, string method, string path, IReadOnlyDictionary<string,string> fields, byte[] body,
        WorldEventSources.AccountMark? worldMark = null)
    {
        // The game's language for texts written outside a request that names it (chat command mails; NativeGameLanguage).
        NativeGameLanguage.Observe(account, path, fields);
        // A login ends the previous session's taxi rides before the carrier pre-pass (its Advance must not see stale ride markers); OpenLoadWindow repeats it.
        if (path == "/2.0/elite/commander/login" && method == "PUT")
        {
            NativeTaxiServices.EndRides(account, ResolveDestination);
            // A login starts a new session: a ground-zone run whose session never sent RPC139 (and was not disposed) is over (GROUND-CONFLICT-ZONES.md).
            NativeGroundZoneRuns.Shared.EndAll(account.NativeUserId);
            NativeAxZoneRuns.Shared.EndAll(account.NativeUserId);
        }
        // No game session selected (main menu after Save and Exit, or the launch between user/login and PUT commander/login): a squadron bank
        // transfer queued by chat is applied now, before the client reads the commander again (NativeSquadronBank.Queue: never in flight).
        // loggedIn too: after a host restart both flags are false while a client may still fly; its calls get 401 until it logs in again, and
        // nothing may move before that. Commits with this call; never throws.
        // Claim payments queued by /pay (FRONTIER-JUSTICE-DESIGN.md slice 2) settle in the same window, after the squadron transfer.
        // Game fines and bounties queued from the terminal (NativeFinePayments) settle in the same window, after the claims.
        if (loggedIn && !selected) { chatCommands.SettleSquadronBank(account); chatCommands.SettleClaims(account); chatCommands.SettleFines(account); SettleContracts(account); PayPiracy(account); }
        // Community goal rewards whose claim window passed while the commander was away (COMMUNITY-GOALS.md, Claiming). Same window; never throws.
        if (loggedIn && !selected) SettleGoalRewards(account);
        // 4.5 (docs/v2 LAW-AND-DISORDER-RULES.md section 12): a 337337 commander's Kill Warrant Scanners are refunded and removed in the same window
        // (NativeKillWarrantRefund; legacy commanders: nothing runs). Idempotent; commits with this call; never throws.
        if (loggedIn && !selected) RefundKillWarrantScanners(account);
        // Merc Gear bought in the first public version gets its blueprint and load in the same window (NativeMercGearRepair). Idempotent; never throws.
        if (loggedIn && !selected) RepairMercGear(account);
        // Copperheads sold without the planetary approach suite (NativeApproachSuiteRepair). Same window; idempotent; never throws.
        if (loggedIn && !selected) RepairApproachSuite(account);
        // Ships refitted before 2026-12-29 kept the fuel capacity they were bought with (NativeFuelTanks). Same window; idempotent; never throws.
        if (loggedIn && !selected) RepairFuelCapacity(account);
        // Rank-granted system permits (NativeRankRewards): a save whose ranks already reach them (older state, a re-import) owns them before the
        // client reads commander/savegame again. Idempotent; commits with this call.
        if (loggedIn && !selected) NativeRankRewards.Grant(account, "main-menu");
        // Permits (docs/PERMITS.md): Elite opens every permit but the unkeyed story ones, the queued terminal purchases are charged and granted, the
        // purchased ones come back after a re-import, and the faction-reputation permits follow the Allied band. Same window and transaction as the rank permits; never throws.
        if (loggedIn && !selected) SettlePermits(account, state.NativeResources);
        // In flight (PAYMENT-SETTLE-MOMENTS.md, 2026-11-23): the client sends PUT starsystem/traderoutes by itself at every docking and nav beacon scan,
        // with cost 0 and its balance, and stores the reply's absolute credits (NativeTravelServices answers them after this). The main-menu window above
        // stays the fallback.
        if (loggedIn && selected && method == "PUT" && path == "/2.0/elite/starsystem/traderoutes") SettleInFlight(account, fields);
        // The system can be requested during loading before commander selection is restored.
        if(loggedIn&&method=="GET"&&path=="/2.0/elite/starsystem"&&body.Length==0
            &&ulong.TryParse(fields.GetValueOrDefault("systemAddr"),NumberStyles.None,CultureInfo.InvariantCulture,out var arriving))
            carrierManagement.EnterSupportLocation(account,arriving);
        ObserveOwnedCarrier(account);
        // A finished hub the commander is no longer docked at becomes the primary port (slice 2); the document change is announced after the commit.
        // A publication fault must never break the request (a finished hub would otherwise fail every dispatch): logged, retried by the next dispatch.
        // An open claim past its deadline (24 h without a beacon, 28 days unfinished) fails first, lazily, so every later read of this call sees it (COMPLETION-SPEC
        // step 6); its hub leaves the documents (announced after the commit). A fault is logged and retried by the next dispatch.
        if(loggedIn)
            try{foreach(var expired in colonisation.Expire(account))starsystems.AnnounceChanged(account,expired);}
            catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("error","business.colonisation","colonisation.expire.failed","Expiring overdue colonisation claims failed.",exception:error);}
        if(loggedIn)
            try{foreach(var published in colonisation.Publish(account))starsystems.AnnounceChanged(account,published);}
            catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("error","business.colonisation","colonisation.publish.failed","Publishing a finished colony failed.",exception:error);}
        // A new client run (user/login, no instance loaded yet): construction sites give way to their ports, departed hubs leave (docs/COLONISATION-PUBLISH-CRASH.md).
        if(path is "/2.0/elite/user/login")
            try{foreach(var gone in colonisation.ClientStarted(account))starsystems.AnnounceChanged(account,gone);}
            catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("error","business.colonisation","colonisation.client.failed","The colonisation client-start step failed.",exception:error);}
        // Hunting grounds: start this session's route catalogue build at the client start, so the region list fetched right after can name its centres
        // (inside the store transaction, as Current requires). The names it resolves are kept for the process (NativeHuntingGrounds).
        if(path=="/2.0/elite/user/login"&&(HuntingGrounds is not null||colonisation.CarrierContactServed))carrierRouteCatalogs.Current();
        // The build period's clock: the megaship's departure window and edges (announced so a client in the system re-reads its record), its retirement.
        if(loggedIn)
            try{foreach(var due in colonisation.Advance(account))starsystems.AnnounceChanged(account,due);}
            catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("error","business.colonisation","colonisation.advance.failed","The colonisation build-period step failed.",exception:error);}
        // A session starts from the main menu (no session was selected: no instance is loaded): finished secondary depots give way to their facilities,
        // in place. A login while a session is still selected (no logout came first: a mode switch, a client that lost its session) retires nothing.
        if(loggedIn&&!selected&&path=="/2.0/elite/commander/login"&&method=="PUT")
            try{foreach(var swapped in colonisation.SessionStarted(account))starsystems.AnnounceChanged(account,swapped);}
            catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("error","business.colonisation","colonisation.secondary.failed","The secondary construction session step failed.",exception:error);}
        // Secondary constructions: a finished depot leaves once the commander left its system.
        if(loggedIn)
            try{foreach(var due in colonisation.AdvanceSecondary(account))starsystems.AnnounceChanged(account,due);}
            catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("error","business.colonisation","colonisation.secondary.failed","The secondary construction step failed.",exception:error);}
        // Pirate colonies (online.economy.colonyPiracyAnarchy): the Anarchy timers; a government flip is announced. Never fails the request.
        if(loggedIn)
            try{foreach(var flipped in colonisation.AdvancePiracy(account))starsystems.AnnounceChanged(account,flipped);}
            catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("error","business.colonisation","colony.piracy.failed","The pirate colony government step failed.",exception:error);}
        // A cancelled claim's second STATUS_FAILED push, once it is due (opt-in only, in a selected game session; staged, sent after the commit). Never fails the request.
        if(loggedIn&&selected)try{colonisation.Observe(account);}
        catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("error","business.colonisation","colonisation.observe.failed","The colonisation push step failed.",exception:error);}
        ObserveColonies(account);
        // Co-op: the pins of every commander of this host, merged (the built documents are shared; one commander's dispatch must not drop another's pins).
        settlementPins=NativeMissionContext.SettlementPins(state.Accounts.Values.Where(value=>!value.Disabled).Select(value=>value.NativeMissions).OfType<NativeMissionLedger>());
        // Background simulation: the commander's system is seeded and every persisted system's due ticks run (commits with this call; never throws).
        bgs?.Advance(state, account.NativeSave?.Profile.CurrentSystem ?? 0);
        // Event director (online.director.realised, off: a null reference): the hour's tick and the state the chat commands of this call write to (commits with this call; never throws).
        director?.Realised?.Begin(state, UnixNow(), bgs is {FactionWarsMode:>0}&&NativeContentBuild.LawAndDisorder(account)
            ?bgs.ActiveDirectorWars:null, bgs is null?null:bgs.ObservesSystem);
        // Interventions (EDO_INTERVENTION): the state "/intervene" writes to in this call, and the failure points a death or lost hold noted on the account (T8).
        interventions?.Begin(state, account);
        var bgsMark = bgs is null ? null : NativeBgsServices.Before(account, path, fields);
        if (ServerTime(method, path, body) is {} time) return time;
            // EVIDENCE (official login reply field names): user carries an integer id, the account id the ServerAdmin controller's capability
            // keys are built from (CONFORMANCE.md, station-menu Disembark). INFERENCE: the client's capability query id comes from it.
        if (UserLogin(account, method, path, body) is {} login) return login;
        if (SessionGate(fields) is {} gate) return gate;
        if(loggedIn&&selected&&operations.SiteSystem is null)
        {
            var listing=method=="GET"&&path is NativeCommunityGoalServices.List or NativeCommunityGoalServices.CommanderList;
            if(listing){NativeProfileData.OwnCommander(account,fields);NativeProfileData.NoBody(body);}
            AdvanceOrders(state,account,listing);
        }
        // The crime model of the save's build (docs/v2/CRIME2-SLICE1.md): a 337337 commander gets the crime2 routes and commander/indanger here and 404 on
        // the retired v1 crime routes; a legacy commander gets 404 on crime2/* and keeps every v1 route below unchanged.
        if (NativeCrime2Services.Handle(account, method, path, fields, body, starsystems, UnixNow, justice,OwnColonySettlementSite) is {} crime2)
        {
            if(crime2.CrimeBooked is not null)ObserveBgs(state,account,path,fields,crime2,bgsMark);
            return crime2;
        }
        // The 4.5 ARX store (store/*, media/image_dxt_convert) of a 337337 commander; a legacy commander gets null here and the routes below as before.
        // Ship bundles resolve through the commander's shipyard catalogue (4.5 loadouts first for 337337), the very resolver the redeem uses.
        if (store2.Handle(account, method, path, fields, body, sku => shipyard.For(account).Bundle(sku), cosmetics.Set,
            loadouts => NativeShipyardServices.BundlesProblem(account, shipyard, loadouts), () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) is {} store2Reply)
            return store2Reply;
        // Exobiology (organic/log, sample, analyse, trade/list, trade/sell) first after the session gate: no other module may claim or refuse these
        // routes, because the client disconnects the player on any non-2xx reply to log/sample/analyse (NativeOrganicServices, owner decision D2).
        if (NativeOrganicServices.Handle(state, account, method, path, fields, body, (system, market) => markets.Market(system, market), UnixNow, organicsTable,
            NativeRankPolicy.FromEnvironment()) is {} organic) return organic;
        // Powerplay digests (and, with an active pack, powers/list) precede the shared and reference definitions so the served
        // catalogue always contains every power the digests name. The hot read module no longer lists these routes.
        if (powerplay.Handle(account, method, path, fields, body) is {} powerplayReply) return powerplayReply;
        // Technology broker unlocks (PUT techbroker/trade) and the list marking them; test policies EDO_TECHBROKER_PRICE_CREDITS / _STORE_MODULES.
        if (NativeTechBrokerServices.Handle(account, method, path, fields, body, techBrokerPrice, BrokerReference, shipyard.Prices, shipyard.Modules, techBrokerStore) is {} broker) return broker;
        if (path == NativePermitCatalogue.Route)
        {
            ReadGuard(account, method, fields, body);
            return NativePermitCatalogue.Resolve(account, references, lawAndDisorderReferences, galaxy, state.NativeResources);
        }
        // 4.5 definitions (docs/v2/V2-CONTENT.md): a 337337 commander reads the native-resources-337337 document first (before a shared or
        // ordinary definition); a document it lacks falls through. A legacy commander never reads this folder. The store's featured list stays with
        // the ledger-aware store handler below.
        if (path is not (NativeReferenceLibrary.EngineerList or NativeStoreServices.Featured) && NativeContentBuild.LawAndDisorder(account) && lawAndDisorderReferences.Read(path) is {} lawReference)
        {
            ReadGuard(account, method, fields, body);
            return ProjectReference(account, path, fields, lawReference, operation => lawAndDisorderReferences.Read(operation) ?? references.Read(operation));
        }
        if (SharedDefinition(path) is {} sharedDefinition)
        {
            ReadGuard(account, method, fields, body);
            // A shared powers/list is a captured snapshot too: its weekly ticks are rolled like the pack's (NativePowerplayDigestServices.RollTicks).
            // Shared loading tips with Cyrillic reach a non-Russian client as the English tips (the English font has no Cyrillic; NativeStartupResources).
            if(path==NativeStartupResources.TipsPath)return NativeStartupResources.StagedTips(sharedDefinition,fields.GetValueOrDefault("language"),NativeContentBuild.LawAndDisorder(account));
            if(path==NativeHuntingGrounds.Operation)return HuntingRegions(sharedDefinition,account);
            return path==NativePowerplayDigestServices.Powers?powerplay.Rolled(sharedDefinition):sharedDefinition;
        }
        if (SharedSystem(account, method, path, fields, body) is {} sharedSystem) return sharedSystem;
        // The ARX store (featured, commander/dlc, order) reads its staged documents through the library and the commander's ledger;
        // it precedes the generic reference branch, which would otherwise serve featured verbatim. Categories stays a plain reference (served
        // above from the 4.5 folder to a 337337 commander); commander/dlc filters by the categories of the commander's build (4.5 first for 337337).
        if (path is NativeStoreServices.Featured or NativeStoreServices.Dlc or NativeStoreServices.Order
            && NativeStoreServices.Handle(account, method, path, fields, body, cosmetics,
                loadout => NativeShipyardServices.BundleProblem(account, shipyard, loadout), colonisation.LiveryScope(account, CurrentMarket(account)),
                NativeContentBuild.LawAndDisorder(account) ? operation => lawAndDisorderReferences.Read(operation) ?? references.Read(operation) : null,
                store2) is {} store)
            return path == NativeStoreServices.Order ? store : NativeStoreLanguage.Project(store, fields.GetValueOrDefault("language"), references.Read);
        // ingamestore (a link to a Frontier web page; the official 4.5 BuyArx reply is a web-store token link): 404 + log by POLICY, never the
        // retried 501 (NativeStoreServices.HandleInGameStore).
        if (NativeStoreServices.HandleInGameStore(account, method, path, fields, body) is {} storeLink) return storeLink;
        // Store thumbnails (media/image) from the private staged media cache; 404 when a file is not staged (never the terminal 501).
        if (storeMedia.Handle(account, method, path, fields, body) is {} media) return media;
        // Community goals (initiative/list, commander/list, optin, optout, redeem) precede the hot read module, which answers commander/list empty.
        if (communityGoals.Handle(account, method, path, fields, body) is {} goals) return goals;
        if ((path==NativeReferenceLibrary.EngineerList?references.ReadEngineerList(fields.GetValueOrDefault("language")):references.Read(path)) is {} reference)
        {
            ReadGuard(account, method, fields, body);
            return ProjectReference(account, path, fields, reference, references.Read);
        }
        if (NativeProfileData.Handle(account, method, path, fields, body) is {} profileReply) return profileReply;
        // Contribution hooks (trade sales, voucher redemptions, exploration sales) run after a succeeded route and never fail it.
        if (markets.Handle(state, account, method, path, fields, body) is {} market)
        {
            communityGoals.Observe(account, path, fields, market, null);
            ObserveBgs(state, account, path, fields, market, null);
            ObserveRelief(state, path, market);
            if(path==NativeMarketServices.TradePath&&market.Status==200&&markets.LastSale is not null)
                ReceiveOrder(state,account);
            return market;
        }
        // POLICY (OPERATIONS.md slice 5): no death is written to the commander inside an operation (EVIDENCE: the death in run 2 sent no
        // commander/death; the operation restarted its stage instead). Refused like the savegame there, so the origin save stays untouched.
        if (path == NativeCombatServices.Death && method == "PUT" && operations.RefusesSave)
        {
            OfflineDiagnostics.Current?.Write("warning", "business.operations", "operations.death.refused", "A commander/death inside an operation was refused; nothing is written.");
            return Error(409, "No death record inside an operation.");
        }
        var goalMark = communityGoals.Before(account, path);
        // Ledger-backed combat routes (voucher/list and resurrect GETs included) precede the hot read module.
        // voucher/redeem facilitator=1: a pack station with an Interstellar Factors contact may redeem out-of-jurisdiction vouchers (the owned carrier is checked inside).
        if (NativeCombatServices.Handle(account, method, path, fields, body, ResolveDestination, starsystems, (system, market) => markets.Market(system, market)?.Name,
            FacilitatorMarket, NativeRankPolicy.FromEnvironment(), UnixNow, system => starsystems.Battlesites(account, system), justice: justice, axEncounter: AxEncounterEnabled, ownColonySite: OwnColonySettlementSite, warPhase: CrimeWarPhase,
            axKilled: Escalation is null ? null : (system, shipType, mapped) => dataEfforts.Stage(new([system], true, NativeEscalationPolicy.KillPoints(shipType, mapped), "ax.kill")),
            organics: organicsTable, rebuyMultiplier: powerplayRewards.RebuyMultiplier, sirenRule: NativeSettlementAlarms.SirenRuleFromEnvironment(), bountyReported: NativeKillRewards.Shared.Reporting(account.NativeUserId)) is {} combat)
        { communityGoals.Observe(account, path, fields, combat, goalMark); ObserveBgs(state, account, path, fields, combat, bgsMark); PublishGroundZone(state, account); return combat; }
        // The inbox is server-owned save state; it precedes (and is refused by) the hot read module.
        if (NativeInboxServices.Handle(account, method, path, fields, body, UnixNow) is {} inbox) return inbox;
        // The galaxy-map digest is derived from the stable host's pack and faction index; it precedes (and is refused by) the hot read module.
        if (dailyDigest.Handle(account, method, path, fields, body) is {} digest) return digest;
        // Commander statistics: the captured 15-group document from the statistics ledger and the save (NEWS-STATS.md section 3).
        if (path == NativeCommanderStatistics.Path) return statistics.Read(account, method, fields, body);
        // Local news (starport/news), GalNet (news/global) and GalNet audio (media/audio): world-generated items plus the feed (NEWS-STATS.md).
        // A news read first publishes what this transaction already changed (a carrier jump the pre-pass completed) and the clock-driven events
        // (goal phases, the Powerplay pack, the one-time back-fill), so the reply never lags one read behind the log (NEWS-STATS.md section 5).
        if (path is NativeNewsServices.LocalPath or NativeNewsServices.GalnetPath)
        {
            if (worldMark is not null) ObserveWorld(state, account, worldMark);
            PublishWorld(state, account);
        }
        // NPC carrier arrivals and departures of the station's system join the log's events for this read only: derived from the pure schedule for
        // the recent window with deterministic ids (NativeNpcCarriers.Events), never stored, so a fleet that jumps about a hundred times a day
        // cannot evict the stored events of the bounded log (the schedule is their source of truth, as the log is a derived feed).
        if (news.Handle(account, method, path, fields, body, () => WithLocalEvents(WorldEventLog.Read(state), account, path, fields),
            bgs?.FactionWars is { } wars ? () => wars.Audience(state, account, system => piracyNeighbours?.Index?.Coordinates(system) ?? markets.SystemInfo(system)?.Coords, UnixNow(), bgs.Options) : null) is {} newsReply) return newsReply;
        // The Thargoid war overlay is the pack's optional thargoid-digest.json, rolled to the current weekly tick (empty without it).
        if (thargoidDigest.Handle(account, method, path, fields, body) is {} thargoid) return thargoid;
        // Fleet carrier vendor (vendor/list, vendor/buy): stable-host purchase of the commander's own carrier; precedes the hot read module.
        if (carrierVendor.Handle(account, method, path, fields, body) is {} vendor) { ObserveOwnedCarrier(account); return vendor; }
        // Owner management of the commander's own carrier (crew/jobspecifications, owner/*, crew/*, destination); precedes the hot read module.
        if (carrierManagement.Handle(account, method, path, fields, body, (system, market, blackMarket) => CarrierMarketList(state, account, system, market, blackMarket)) is {} managed)
        { ObserveOwnedCarrier(account); return managed; }
        // In-world state poll of the owned carrier's instance (bodysite/state; the client's 5 s carrier tick while a departure is pending).
        // The colonisation megaship's jump-out answers first for its own body site (null for any other).
        if ((colonisation.HandleBodySite(account, method, path, fields, body) ?? npcCarriers.HandleBodySite(account, method, path, fields, body, npcCarriers.Clock())
            ?? carrierManagement.HandleBodySite(account, method, path, fields, body)) is {} bodySite) return bodySite;
        // Tritium Depot donation (fuel/deposit) to any player-owned carrier of the state, the donor's own or another account's (co-op).
        if (carrierManagement.HandleFuelDeposit(state, account, method, path, fields, body) is {} deposit) { ObserveOwnedCarrier(account); return deposit; }
        // Session load window: fleetcarrier/info without the departure for the owner aboard until the first fleetcarrier/system (NativeCarrierManagement).
        if (carrierManagement.HandleLoadWindow(account, method, path, fields, body) is {} loading) return loading;
        // Synthetic player content (colonisation digests, fleet carriers) is stable-host only and precedes the hot read module.
        if (syntheticPlayers.Handle(account, method, path, fields, body) is {} players) return colonisation.OwnDigest(account, path, fields, syntheticPlayers.DigestPages(path)) ?? players;
        // Known bodies: the commander's multiscans plus the pack's public body ids (stable host; the hot module refuses the path), and the
        // nav beacon data (PUT survey/trade/buy: every body of the system becomes known, bitmask 3).
        // The client's generated body tree (TEST runtime, EDO_HONK_TREE) for the honk reveal; 404 unless EDO_HONK_REVEAL is on (docs/HONK-REVEAL.md).
        if (path == NativeHonkTree.Route)
        {
            var honkProfile = account.NativeSave?.Profile;
            if(treeRequest is not null)return treeRequest.Receive(honkProfile,method,fields,body);
            // The pack is trusted only for a key that proves the tree (NativeSystemKeys.TreeProven: client-pack keys only with EDO_SYSTEM_KEYS_PACK_TRUSTED=1).
            return HonkReveal.Report(account, method, fields, body, survey, system =>
                TreeProven(system, honkProfile?.CurrentSystem ?? 0, honkProfile?.CurrentSystemKey));
        }
        if (survey.Handle(account, method, path, fields, body) is {} surveyed) { WarmExplorationSettled(account); return surveyed; }
        // Every other fleetcarrier/* route (and the squadron routes carrier management may call): 404 + log, never the retried 501.
        if (NativeCarrierManagement.Fallback(account, method, path, fields, body) is {} refused) return refused;
        // Nav beacon scan: in a system whose controlling faction is at least Friendly, every placed surface site becomes known (ledger write).
        if (starsystems.HandleBeaconScan(account, method, path, fields, body) is {} beacon) return beacon;
        // Faction conflicts come from the served starsystem document (same pairs and ids); before the hot read module.
        if (starsystems.HandleFactionConflicts(account, method, path, fields, body) is {} conflicts) return conflicts;
        // Operations: screen reads (slice 1, no state); with EDO_OPERATIONS the lobby, wing and active/start routes (slices 3 and 4, memory only).
        if (operations.Handle(account, method, path, fields, body) is {} operation) return operation;
        // Small stable-host routes from the route-coverage inventory (commander/avatar changes the save); before the hot read module.
        if (NativeAuxiliaryServices.Handle(account, method, path, fields, body, UnixNow, powerplay.Serves, colonisation.CleanupSystems, powerplay.Catalogue, powerplay.RankTable,colonisation.Quote,survey) is {} auxiliary)
        {
            // POLICY (our mod): a validated chat line starting with "/" is a local command answered by inbox mail; the reply stays the captured 204.
            if (path == NativeAuxiliaryServices.TextChatLog && auxiliary.Status == 204 && chatCommands.Handle(account, fields, body)) ObserveOwnedCarrier(account);
            return auxiliary;
        }
        // Tourist-beacon scans (scannable/info, scannable/scan): ledger, codex archive and inbox mail; before the hot read module.
        if (NativeScannableServices.Handle(account, method, path, fields, body, UnixNow, beaconTexts, system => markets.SystemInfo(system)?.Name) is {} scannable) return scannable;
        // Engineering (progression, recipes, crafts, pins) is ledger- and save-backed; it precedes (and is refused by) the hot read module.
        if (engineering.Handle(account, method, path, fields, body) is {} engineered) return engineered;
        // Colonisation: construction efforts per system (constructioneffortmaterials) and claim refusals; before the hot read module.
        if (colonisation.Handle(account, method, path, fields, body) is {} colonised)
        {
            // A hub created or removed: the cached document is dropped and systemDataChanged is staged (sent after the commit).
            ObserveColonies(account);
            if (colonisation.Changed is {} changedSystem) starsystems.AnnounceChanged(account, changedSystem);
            return colonised;
        }
        // Material trader (materialtrader/list, materialtrader/trade): pack market services and economy, the save's materials; before the hot read module.
        if (NativeMaterialTraderServices.Handle(account, method, path, fields, body, (system, market) => markets.Market(system, market)) is {} trader) return trader;
        // Universal Cartographics (survey/trade/list/sell, sell, multisell): the exploration ledger's unsold data, credits and crew wages.
        if (NativeExplorationSaleServices.Handle(account, method, path, fields, body, (system, market) => markets.Market(system, market), UnixNow, NativeRankPolicy.FromEnvironment(), universe is null ? null : universe.Physics,
            explorationSettled.Get) is {} cartographics)
        { communityGoals.Observe(account, path, fields, cartographics, goalMark); ObserveBgs(state, account, path, fields, cartographics, bgsMark); return cartographics; }
        // Powerplay S1 (docs/powerplay/POWERPLAY-COMPLETION-SPEC.md §0): pledge, unpledge and the Power Contact's commodity and espionage routes;
        // every refusal is a soft 200 with the unchanged document (§0 D1).
        if (NativePowerContactServices.Paths.Contains(path))
        {
            var now = UnixNow();
            var context = new NativePowerContactServices.Context(now, powerplay.Serves, powerplay.Catalogue() ?? NativePowerplayCatalogue.Empty, PowerplayControl,
                PowerContactAt, () => NativeReputationServices.Document(account, NativeStationModel.Current(account), NativeCommanderServices.RankOrder, now,
                    powerplay.Serves, powerplay.RankTable()), NativePowerplayPolicy.Current)
                { Ranks = powerplay.RankTable(), Mail = (subject, text) => chatCommands.Mail(account, subject, text, now) };
            return NativePowerContactServices.Handle(state, account, method, path, fields, body, context)!;
        }
        // Powerplay rank rewards (care packages) at the Power Contact: the list and the claim (the claim adds ship materials to the save).
        if (NativePowerplayCarePackages.Handle(account, method, path, fields, body, UnixNow(), powerplay.Serves, powerplay.RankTable(),notifications:chatCommands) is {} package) return package;
        // Ship-material pickups (commander/microresources/collect) change the save; the backpack transfer is a validated acknowledgement.
        if (NativeMicroresourceServices.Handle(account, method, path, fields, body, reference: references.Read) is {} microresources) return microresources;
        // Apex taxi (taxi/prices, taxi/booking; the ride itself is vessel/embark|disembark?taxi=1 below): pack destinations of the current system
        // and a server-owned booking; the Frontline dropship adds the ground conflict zones of the served document (GROUND-CONFLICT-ZONES.md);
        // before the hot read module.
        // A dropship booking at a zone first scores what the channel counted (NativeCombatServices.SettleGroundZone), so an end is written before the retreat.
        if (path == NativeTaxiServices.Booking && method == "PUT")
            NativeCombatServices.SettleGroundZone(account, starsystems, system => starsystems.Battlesites(account, system), UnixNow());
        // EDO_TAXI_LONG_RANGE: other systems' destinations (pack coordinates and an official key or the fallback-key rule's served frames) and PUT taxi/hyperspace.
        if (NativeTaxiServices.Handle(account, method, path, fields, body, TaxiSystem, StationBody, system => starsystems.Battlesites(account, system), UnixNow,
            taxiLongRange ? new NativeTaxiServices.LongRange(NativeSystemKeys.HasOfficial, NativeSystemKeys.Text, ResolveDestination, starsystems.MarketArrival,
                new(system => universe?.UnkeyedApplies(system) == true, KeylessStation, KeylessHeld)) : null) is {} taxi)
        { PublishGroundZone(state, account); return taxi; }
        // On foot (vessel/disembark, vessel/embark) is host-owned save state next to the launch bays; before the hot read module.
        // EDO_TAXI_MOVES_SHIP (B0 test aid): a ride to a padded market also moves the current ship there.
        if (NativeVesselServices.Handle(account, method, path, fields, body, UnixNow, taxiMovesShip
            ? new NativeTaxiServices.ShipFollow(TaxiSystem, StationBody, system => starsystems.Battlesites(account, system), SurfacePort) : null, taxiLongRange) is {} vessel) return vessel;
        // The client's "move to a safe place" escape from an unloadable saved location (commander/resettoorbit); before the hot read module.
        if (NativeResetToOrbit.Handle(account, method, path, fields, body, carrierManagement.SafePlace) is {} reset) return reset;
        // The on-foot escape pod (commander/escape): back aboard the current ship, unsold organic data cleared; never non-2xx (it disconnects).
        if (NativeCommanderEscape.Handle(account, method, path, fields, body, ResolveDestination, organicsTable) is {} escape) return escape;
        // On-foot vendors (vendors/items, personafittables/equip; every other vendors/* route 404 + log, never the retried 501); before the hot read module.
        if (NativeOnFootVendorServices.Handle(account, method, path, fields, body, NativeContentBuild.LawAndDisorder(account)
            ? id => NativeStoreServices.FindCosmetic45(lawAndDisorderReferences.Read, store2.CosmeticSkus, store2.Sells, references.Read, id)?.Name
            : id => NativeStoreServices.FindCosmetic(references.Read, id)?.Name, onFootInferred, carrierManagement.NpcTradeOptions, OnFootOffersAt) is {} onFootVendor) return onFootVendor;
        // Suit loadouts (commander/inventory/change|modify|createloadout; the other inventory routes 404 + log, never the retried 501); before the hot read module.
        if (NativeOnFootLoadoutServices.Handle(account, method, path, fields, body) is {} loadout) return loadout;
        // Jettison / limpet launch (cargo/eject) changes the current ship's hold; before the hot read module.
        if (NativeCargoEjectServices.Handle(account, method, path, fields, body, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) is {} ejected) return ejected;
        // Ring mining (asteroid/motherlode list and mine; cargo/refinery/process changes the bins and the hold); before the hot read module.
        if (NativeMiningServices.Handle(account, method, path, fields, body, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) is {} mining) return mining;
        // Squadron reads of an imported profile (and its perk catalogue when no reference document is staged); before the hot read module.
        if (NativeSquadronServices.Handle(account, method, path, fields, body) is {} squadron) return squadron;
        // The mission cargo depot shares the mission ledger and the hold with the missions session; it precedes (and is refused by) the hot read module.
        if (NativeCargoDepotServices.Handle(account, method, path, fields, body, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), system => World.Docking.Markets(system)) is {} depot) return depot;
        // Ship name / ident (shipyard/livery/name) changes the save's ship labels; before the hot read module.
        if (NativeLiveryServices.Handle(account, method, path, fields, body) is {} livery) return livery;
        // The hot module receives no commander exploration data. Keep its validation and empty fallback.
        if (method=="GET" && body.Length==0 && path is NativePersonalCodex.Summary or NativePersonalCodex.Region
            && NativeContentBuild.LawAndDisorder(account) && account.NativeExploration is {} explored
            && NativePersonalCodex.Read(explored,path,fields,location =>
            {
                // No market shard or planetary tree loads in a read of the entire exploration history.
                var reported=universe?.ReportedSystem(location)??default;
                if(reported is {Name:{Length:>0},Coords:not null})return reported;
                if(carrierRouteCatalogs.Current() is {} names&&names.Row(location) is {} row)
                    return (reported.Name??names.Name(row),reported.Coords??names.Coords(row));
                return reported;
            }) is {} codex) return codex;
        if (readModules.Invoke(account,method,path,fields,body) is {} moduleReply) return moduleReply;
        if (NativeCommanderServices.Handle(account, method, path, fields, body, UnixNow, powerplay.Serves, powerplay.RankTable) is {} services) return services;
        if (NativeBookmarkOperations.Handle(account, method, path, fields, body, null, terminalNames.System, terminalNames.Station) is {} bookmarkReply) return bookmarkReply;
        if (NativeShipData.Handle(account, method, path, fields, body, shipyard) is {} ship) return ship;
        if (starsystems.Handle(account, method, path, fields, body) is {} packSystem) return packSystem;
        if (NativeSystemData.Handle(account, method, path, fields, body) is {} systemReply) return systemReply;
        // A hyperspace report while aboard the owned carrier completes its ride-along instead of undocking (INFERENCE guard, NativeCarrierManagement).
        if (carrierManagement.HandleHyperspace(account, method, path, fields) is {} rideAlong) { ObserveOwnedCarrier(account); return rideAlong; }
        // The same guard aboard an NPC shuttle carrier (NativeNpcCarriers.HandleHyperspace).
        if (npcCarriers.HandleHyperspace(account, method, path, fields, npcCarriers.Clock(), carrierManagement.Carry) is {} npcRide) { ObserveOwnedCarrier(account); return npcRide; }
        if (NativeTravelServices.Handle(account, method, path, fields, body, ResolveDestination, survey.Settled) is {} travel) return travel;
        if (NativeShipyardServices.Handle(account, method, path, fields, body, shipyard) is {} yard) return yard;
        if (NativeStationServices.Handle(account, method, path, fields, body, starsystems, shipyard.Prices, shipyard.Modules) is {} station) return station;
        if (NativeStoreServices.Handle(account, method, path, fields, body) is {} storeFront) return storeFront;
        switch (path) // the routes answered here
        {
            case ServerListRoute:
                ReadGuard(account, method, fields, body);
                return new(200,directoryDocument??throw new NativeDataException(409,"The local runtime identity has not reached its native login boundary."));
            case CommanderLoginRoute:
                var gameMode = CommanderLoginMode(account, method, fields, body);
                // gameMode=operation (EVIDENCE 3 of 3 operation starts) only after a served RPC119 start (EDO_OPERATIONS); any other mode ends one.
                // The operations state follows the login only once this transaction is durable (operationLogin, applied in InvokeAsync).
                if(gameMode=="operation"?!operations.CanEnter:gameMode!="solo"&&(!sharedMode||gameMode!="open"))return Error(501,"Unsupported private game mode: "+gameMode);
                if (ContentGating(fields) is {} ungated) return ungated;
                operationLogin = gameMode;
                // A new solo visit gets fresh station offers. Accepted missions and NPC boards have separate ledgers.
                if(gameMode=="solo")NativeMissionServices.NewSoloVisit(account);
                // The client reads the inbox right after this call: past notices become one letter a week.
                NativeInboxDigest.Fold(account,UnixNow());
                selected = true;
                // Opens the carrier load window (and completes a ride-along already due); the cached owned-carrier site follows a completed jump.
                carrierManagement.OpenLoadWindow(account);
                // A login aboard an NPC carrier whose jump is under way completes that ride (the session loads in the destination).
                npcCarriers.AdvanceAtLogin(account, npcCarriers.Clock(), carrierManagement.Carry);
                ObserveOwnedCarrier(account);
                return NativeDataReply.Json(new{OK="Logged in"});
            case CommanderLogoutRoute:
                CommanderLogoutGuard(account, method, fields, body);
                selected = false; carrierManagement.CloseLoadWindow("commander/logout"); return new(200, "{}");
            case UserRoute:
                // The sku table is the commander's entitlement set (NativeCosmetics: broker unlocks, purchased store skus with pack contents,
                // defaults, ...), read from the store on every call: refresh=1 (sent at every store open, 54 of 67 official requests) serves the
                // current set; the client's ownership refresh (1E458E0) reads only this list (cosmetics-334925.md 1.2).
                GetWithoutBody(method, body);
                if (fields.TryGetValue("refresh", out var refresh) && refresh is not ("0" or "1")) return Error(400, "Invalid native refresh selection.");
                {
                    var skus=cosmetics.Skus(account);
                    Volatile.Write(ref lastPlayer,NativeUserXml.Player(account,skus)); // seeds the RPC13 self-lookup fallback (see SetLocalPlayer)
                    return new(200, NativeUserXml.Write(account, [..skus, ..cosmetics.CarrierLivery(account)])); // + a carrier owner's livery grant (user document only)
                }
            case SavegameRoute:
                CommanderGuard(account, fields);
                if (method == "PUT")
                {
                    // POLICY: the save keeps the commander's origin while he is in an operation (EVIDENCE: the client sent no savegame then).
                    if (operations.RefusesSave) { OfflineDiagnostics.Current?.Write("warning", "business.operations", "operations.save.refused",
                        "A savegame upload inside an operation was refused; the origin stays saved."); return Error(409, "No savegame inside an operation."); }
                    carrierManagement.CloseLoadWindow("commander/savegame");
                    var docking=World.Docking.Markets(account.NativeSave?.Profile.CurrentSystem);
                    // Launch-bay keys and the launched vehicle's own entry are host-owned; the save module sees the rest.
                    var (upload,patches)=selected?NativeLaunchbay.Split(account,body,taxiMovesShip):(body,[]);
                    var uploaded=readModules.InvokeSave(account,selected,upload,docking)??NativeSavegameUpload.Handle(account, selected, upload, docking);
                    if(uploaded.Status==200)
                    {
                        NativeLaunchbay.ApplyUpload(account,patches);
                        account.LastSavegameUploadUnix=UnixNow();
                        if(carrierManagement.SupportSettings.CombatCover)
                            NativeScenarioFeeds.Shared.PublishCover(account.NativeUserId,CarrierCombatCover.Read(account,carrierManagement.SupportSettings,account.LastSavegameUploadUnix));
                    }
                    return uploaded;
                }
                GetWithoutBody(method, body);
                NativeShadowBroker.NoteRelog(account);
                return SavegameDocument(account);
            case SystemKeyRoute:
                GetWithoutBody(method, body);
                if (SystemKeyAddress(fields, out var address) is {} unparsed) return unparsed;
                if (address == 0 || address > Economy.FactionIdentity.SystemMask) return Error(400, "Invalid system address.");
                if (SystemKeySave(account, out var saved) is {} unsaved) return unsaved;
                // Official answers any valid system (captured for systems the commander never visited). The key is the one hyperspace and
                // RPC46 send: the saved key for the current system, else NativeSystemKeys (the official key when the opt-in table has it, else
                // address^1), so every path seeds the client's generation of a system the same way.
                var systemKey = saved.Profile.CurrentSystem == address ? saved.Profile.CurrentSystemKey : NativeSystemKeys.Text(address);
                return new(200, new XElement("response", new XElement("systemAddress", address), new XElement("key", systemKey)).ToString(SaveOptions.DisableFormatting));
            case CommoditiesRoute:
                return Commodities(state, account, method, fields, body);
            case PrivateGroupRoute:
                return PrivateGroup(account, method, fields, body);
            case ArxBalanceRoute:
                return ArxBalance(account, method, fields, body);
            case EventRoute:
                // CAPTURE: the official server answers every event {"logged":"ok"} (full-20261209-205116, client 337337; and 32 of 32 in full-20261129-063258,
                // client 334925), so both builds get it. The telemetry a 337337 server acts on (supercruise entry, cargo demands) is read after the route,
                // in NativeCrime2Services.Observe; everything else is discarded locally.
                NativeProfileData.Verb(method, "POST"); TelemetryFailure(body); return new(200, NativeCrime2Services.EventLogged);
            case JournalRoute:
                var added = JournalStore(account, method, fields, body);
                // POLICY (OPERATIONS.md slice 5): inside an operation (EVIDENCE: 12 journal uploads with insideOperation in runs 1 and 2) the upload is
                // archived, but nothing of it reaches the commander's state (exploration values, revealed sites): the operation is a separate game
                // mode and the save keeps the origin.
                var insideOperation=operations.RefusesSave||fields.TryGetValue("insideOperation",out var insideFlag)&&insideFlag=="1";
                if(insideOperation)OfflineDiagnostics.Current?.Write("info","business.operations","operations.journal.archived",
                    "Journal upload inside an operation: archived only; no exploration value or site reveal is applied.",
                    new Dictionary<string,string?>{["newReceipt"]=added.ToString()});
                // Body physics and FSS completion for Universal Cartographics values (EXPLORATION-PAYOUTS.md); idempotent, never fails the upload.
                if(!insideOperation){NativeExplorationJournal.Ingest(account.NativeExploration,body);WarmExplorationSettled(account);}
                // Player discoveries for the galaxy store (append-only workspace files; GALAXY-STORE.md section 3); best effort, never fails the upload.
                // A changed client body tree moves that system's placements (GALAXY-STORE.md section 11): its built document is dropped, so the next
                // starsystem read carries the remapped sites and a later lastChanged. Only a new receipt is ingested: a re-sent journal never changes a tree.
                // A body the client just confirmed (development) places its sites: systemDataChanged is pushed after the commit, like a reveal.
                // Every new line carries the systemKey generation the client ran under (GAL-25): the key this server sent, the save's for the
                // current system (NativeSystemKeys.Generation); lines of the other generation are ignored when read.
                var current=account.NativeSave?.Profile;
                try{if(universe is not null&&added){universe.Ingest(body,out var treeChanged,system=>NativeSystemKeys.Generation(system,current?.CurrentSystem??0,current?.CurrentSystemKey));
                    starsystems.ClientTreeChanged(account,treeChanged);}}
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException)
                {OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.discoveries.failed","Journal discoveries could not be recorded; the upload is unaffected.",exception:error);}
                // The commander's place inside the system (T-124: the terminal's mission groups); memory only, a re-sent upload changes nothing.
                // The body distance is the client-frame body's (the journal BodyID is the client's index); best effort, never fails the upload.
                // After the galaxy ingest: a first visit's place gets its distance from the bodies this same upload's Scan lines added.
                if(added&&!insideOperation)
                    try{places.Ingest(account.NativeUserId,body,(system,index)=>universe?.GetBody(system,index)?.DistanceFromArrivalLS);}
                    catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException)
                    {OfflineDiagnostics.Current?.Write("warning","data.authority","terminal.place.failed","The commander's journal place could not be read; the upload is unaffected.",exception:error);}
                // POLICY (maintainer): a nav beacon scan makes every non-secret man-made object of the system known; an approached settlement becomes known.
                try{if(added&&!insideOperation)starsystems.JournalReveals(account,body);}
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or NativeDataException)
                {OfflineDiagnostics.Current?.Write("warning","data.authority","bodysite.reveal.failed","Journal reveals could not be applied; the upload is unaffected.",exception:error);}
                // Honk reveal (EDO_HONK_REVEAL, docs/HONK-REVEAL.md): an FSS discovery scan with an engineered DSS credits the system's provable
                // bodies to the commander; the pack is trusted only for a system the client ran under its official key, and only when that key
                // proves the tree (NativeSystemKeys.TreeProven: a client-pack key only with EDO_SYSTEM_KEYS_PACK_TRUSTED=1).
                try{if(added&&!insideOperation)HonkReveal.Apply(account,body,survey,system=>
                    TreeProven(system,current?.CurrentSystem??0,current?.CurrentSystemKey));}
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or NativeDataException)
                {OfflineDiagnostics.Current?.Write("warning","data.authority","survey.honk.failed","The honk reveal could not be applied; the upload is unaffected.",exception:error);}
                // Rescue 80127 (owner rule 2026-12-01, NativeRescueFamily.Hidden): a honk in the target system earns the signal's reveal for a mission whose
                // drawn outcome lets the honk reveal it. Independent of EDO_HONK_REVEAL and of the scanner gate; best effort, never fails the upload.
                try{if(added&&!insideOperation)NativeRescueFamily.JournalHonks(account,body);}
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or NativeDataException)
                {OfflineDiagnostics.Current?.Write("warning","missions","rescue.honk-reveal.failed","The rescue honk reveal could not be applied; the upload is unaffected.",exception:error);}
                return JournalReceipt(added, body);
            case UserLogoutRoute:
                NativeProfileData.Verb(method, "PUT"); NativeProfileData.NoBody(body); loggedIn = selected = false; World.Docking.Clear();
                carrierManagement.CloseLoadWindow("user/logout"); return new(200, "{}");
        }
        if (NativeStartupResources.Read(path, fields.GetValueOrDefault("language"), NativeContentBuild.LawAndDisorder(account)) is {} resource) { Read(); return resource; }
        return Unimplemented(method, path);
        void Read() => ReadGuard(account, method, fields, body);
    }
    /// <summary>
    /// Telemetry is discarded, except that a client-side failure report (e.g. "when=Livery&amp;reason=BadShipLoadout&amp;..." sent just before
    /// the client disconnects with reason Livery) is logged, bounded, so the failing validator check is visible in the run log.
    /// </summary>
    private static void TelemetryFailure(byte[] body)
    {
        if(body.Length==0||OfflineDiagnostics.Current is null)return;
        var text=System.Text.Encoding.UTF8.GetString(body,0,Math.Min(body.Length,64*1024));
        var at=text.IndexOf("reason=",StringComparison.Ordinal);
        if(at<0)return;
        var start=Math.Max(0,at-256);
        var excerpt=new string(text.AsSpan(start,Math.Min(text.Length-start,1536)).ToArray().Select(c=>char.IsControl(c)?' ':c).ToArray());
        OfflineDiagnostics.Current.Write("warning","data.authority","telemetry.failure","Client telemetry reported a failure reason.",
            new Dictionary<string,string?>{["excerpt"]=excerpt,["requestBytes"]=body.Length.ToString(CultureInfo.InvariantCulture)});
    }
    /// <summary>
    /// Hyperspace destination check. Local mode: authored metadata or the economy pack. Shared mode serves
    /// starsystem only from the shared galaxy, so a destination there must be a galaxy system or authored metadata.
    /// </summary>
    private bool ResolveDestination(AccountState account,ulong destination,out NativeSystemMetadata? restore)
    {
        if(galaxy is null)return starsystems.ResolveDestination(account,destination,packAllowed:true,out restore);
        if(starsystems.ResolveDestination(account,destination,packAllowed:false,out restore))return true;
        return galaxy.Snapshot().Systems.ContainsKey(destination);
    }
    internal static long UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    /// <summary>
    /// Combat context for the frontier-justice misfire rule (FRONTIER-JUSTICE-DESIGN.md 5.1, "a server-enabled AX encounter"). POLICY approximation: the
    /// server spawns Thargoids only through the owner test switches (EDO_THARGOID_ENCOUNTER_TEST, EDO_NHSS_TEST, EDO_THARGOID_SCENARIO_TEST) and the Thargoid-war massacre (TWMassacre with EDO_TW_WAR), and no per-system spawn record
    /// reaches the HTTP routes, so while either switch is on every system counts as an AX encounter system.
    /// </summary>
    /// <summary>The id64 of a system named in the war file (the route catalogue, populated systems with coordinates; null: unknown or not built yet).</summary>
    /// <summary>
    /// The served form of a staged reference document (ordinary or 4.5 library): store categories and loadouts projected to the client
    /// language, staged tips likewise, the region list with hunting rows, powers/list with rolled ticks; any other document verbatim.
    /// <paramref name="read"/> resolves the documents a projection consults (the library the document came from, then the ordinary one).
    /// </summary>
    private NativeDataReply ProjectReference(AccountState account, string path, IReadOnlyDictionary<string,string> fields, NativeDataReply reference, Func<string,NativeDataReply?> read)
    {
        if(path==NativeReferenceLibrary.EngineerList&&NativeContentBuild.LawAndDisorder(account)&&shipyard.For(account).Prices() is {} offers)
            return NativeEngineerDialogue.FactoryOffers(reference,fields.GetValueOrDefault("language")??NativeGameLanguage.Of(account),offers.CoinStock);
        // The store's category names (captured with language=ru) reach a non-Russian client without Cyrillic (NativeStoreLanguage).
        // resources/loadouts too: its locStrings/receipt are the pre-built ship titles, descriptions and contents (owner report 2026-11-17).
        if (path is NativeStoreServices.Categories or NativeStoreBundles.Loadouts) return NativeStoreLanguage.Project(reference, fields.GetValueOrDefault("language") ?? NativeGameLanguage.Of(account), read);
        // Staged loading tips likewise (a captured list is Russian: captured with language=ru).
        if (path == NativeStartupResources.TipsPath) return NativeStartupResources.StagedTips(reference, fields.GetValueOrDefault("language"), NativeContentBuild.LawAndDisorder(account));
        // The region list with today's hunting ground rows (EDO_TW_HUNTING); the official rows stay byte for byte.
        if (path == NativeHuntingGrounds.Operation) return HuntingRegions(reference, account);
        // The fallback powers/list (no active pack) is a fixed document: its weekly ticks are rolled like the pack's.
        return path == NativePowerplayDigestServices.Powers ? powerplay.Rolled(reference) : reference;
    }
    /// <summary>The served region list: the staged list plus today's hunting ground rows, or the staged reply itself when the switch is off. The target systems
    /// of the commander's accepted Thargoid-war hunts that still need kills keep their war row every day (NativeHuntingGrounds.Compose).</summary>
    private NativeDataReply HuntingRegions(NativeDataReply staged,AccountState account)=>HuntingGrounds is {} hunting
        ?hunting.Compose(staged,UnixNow(),new HuntingNames(carrierRouteCatalogs.Current()),(account.NativeMissions?.Active??[])
            .Where(mission=>mission.Offer.Family=="TWMassacre"&&mission.Kills<mission.Offer.KillCount
                &&mission.State is not(NativeMassacreFamily.Complete or NativeMassacreFamily.Collect))
            .Select(mission=>mission.Offer.DestinationSystem).ToArray())
        :staged;
    /// <summary>Test seam: this route catalogue instead of the packs (null: the packs again).</summary>
    internal void OverrideRouteCatalog(NativeCarrierRouteCatalog? catalog)=>carrierRouteCatalogs.Override(catalog);
    /// <summary>The route catalogue as the hunting ground composer reads it (null: still building; reading it starts the build).</summary>
    private sealed class HuntingNames(NativeCarrierRouteCatalog? catalog):INativeHuntingNames
    {
        public bool Ready=>catalog is not null;
        public string? Canonical(string name)=>catalog?.Exact(name,null) is {} row?catalog.Name(row):null;
        public string? Name(ulong address)=>catalog?.Row(address) is {} row?catalog.Name(row):null;
    }
    private ulong? ResolveSystemName(string name)=>carrierRouteCatalogs.Current() is {} catalog&&catalog.Exact(name,null) is {} row?catalog.Address(row):null;
    private int? ThargoidWorldPorts(ulong address)
    {
        try{return starsystems.OpenPack()?.GetSystem(address) is {} system?NativeThargoidWorld.PortCount(system):null;}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }

    /// <summary>The war phase of the commander's system for the crime rule (docs/TW-WAR-BOARDS-SPEC.md 16.5): the effective war list (file and escalation fronts);
    /// a name-listed system is matched through the news names. Null outside the war or without a war list.</summary>
    private NativeThargoidWarPhase? CrimeWarPhase(ulong system)
    {
        var war = SessionWar;
        if (!war.Configured) return null;
        var name = war.Systems.Any(listed => listed.Address == 0) ? news.SystemName(system) ?? "" : "";
        return NativeWarAdapt.Phase(war, system, name);
    }
    private static bool AxEncounterEnabled(ulong system) => ThargoidEncounterTest.EffectiveFromEnvironment() is not null || NhssScenarioTest.FromEnvironment() is not null || ThargoidScenarioTest.FromEnvironment() is not null;

    /// <summary>
    /// Clock-driven world events (NEWS-STATS.md section 5): the one-time back-fill of the log from the state that existed before it (BGS
    /// conflicts and timers; goals follow from their own lifecycle pass), community goal phases, and the active Powerplay pack generation.
    /// Runs before each news read only (the only consumers; every event time is the source's own, so when it runs does not matter, and no
    /// other route writes state because of it). Never throws: the log is derived.
    /// </summary>
    private void PublishWorld(DatabaseState state, AccountState account)
    {
        var now = UnixNow();
        try
        {
            var sink = WorldEventLog.Sink(state);
            if (state.WorldEventsSeeded == 0) { bgs?.Backfill(state, sink); state.WorldEventsSeeded = 1; }
            communityGoals.PublishLifecycle(account, now, sink);
            // The owned carrier's position (a carrier bought before the log existed has no arrival event; a known id is a no-op).
            foreach (var position in WorldEventSources.CarrierPositions(account, now)) if (!sink.Contains(position.Id)) sink.Publish(position);
            if (powerplay.Snapshot(now) is {} snapshot) sink.Publish(snapshot);
            directorNews?.PublishGalnet(state, account, now);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { OfflineDiagnostics.Current?.Write("warning", "news", "world.event.publish.failed", "Clock-driven world events could not be published.", exception: error); }
    }
    /// <summary>The log plus request-time owned-carrier countdown and NPC events for Local News. Derived items are never persisted.</summary>
    private IReadOnlyList<WorldEvent> WithLocalEvents(IReadOnlyList<WorldEvent> stored, AccountState account, string path, IReadOnlyDictionary<string,string> fields)
    {
        stored = WithWorldNews(stored, account, path, fields);
        if(directorNews is not null&&path!=NativeNewsServices.LocalPath)
            stored=directorNews.CurrentChapters(stored,UnixNow());
        stored = WithHookNews(stored, path, fields);
        if(directorNews is not null&&director is not null&&NativeContentBuild.LawAndDisorder(account))
        {
            try
            {
                var now=UnixNow();
                if(path==NativeNewsServices.GalnetPath)
                    stored=[..stored,NativeRegistryNews.Feature(now,director.Options.Seed)];
                else if(path==NativeNewsServices.LocalPath&&ulong.TryParse(fields.GetValueOrDefault("systemAddr"),out var address)
                    &&address!=0&&!director.Excludes(address)&&markets.SystemInfo(address) is {} local)
                {
                    var front=SessionWar.Listed(address,local.Name);
                    var encounter=HuntingGrounds?.Store.Grounds.Any(g=>g.Presence>0&&g.Chance>0&&g.System.Equals(local.Name,StringComparison.OrdinalIgnoreCase))==true;
                    stored=[..stored,..NativeRegistryNews.Local(local,now,director.Options.Seed,front?.Phase,encounter)];
                }
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","director","registry.news.failed","Could not derive regional news.",exception:error);}
        }
        if (path != NativeNewsServices.LocalPath || !ulong.TryParse(fields.GetValueOrDefault("systemAddr"), NumberStyles.None, CultureInfo.InvariantCulture, out var system)) return stored;
        var countdowns=WorldEventSources.CarrierCountdowns(account,UnixNow()).ToArray();
        if(countdowns.Length>0)stored=stored.Concat(countdowns).ToArray();
        // Director news is derived for this read only (the pure layer is its source of truth), so the bounded log keeps war and goal news; a persisted GalNet story keeps its id.
        if(directorNews is not null)
        {
            try
            {
                var seen = stored.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                stored = stored.Concat(directorNews.Local(system, UnixNow()).Where(item => seen.Add(item.Id))).ToArray();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { OfflineDiagnostics.Current?.Write("warning", "director", "news.read.failed", "Director news could not be derived for this read.", exception: error); }
        }
        try
        {
            var derived = npcCarriers.Events(system, npcCarriers.Clock());
            if (derived.Count == 0) return stored;
            var known = stored.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            return stored.Concat(derived.Where(item => known.Add(item.Id))).OrderByDescending(item => item.Time).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { OfflineDiagnostics.Current?.Write("warning", "news", "world.event.npc.failed", "NPC carrier world events could not be derived.", exception: error); return stored; }
    }
    /// <summary>
    /// The news hooks' state stories for this read (EDO_NEWS_HOOKS, NativeNewsHooks.States; off: logged hook events are hidden): Local News reads the reader system's live state phases (the BGS overlay
    /// carries the live impact records), GalNet the deep states player work started in the simulated systems. Derived, never stored.
    /// </summary>
    private IReadOnlyList<WorldEvent> WithHookNews(IReadOnlyList<WorldEvent> stored, string path, IReadOnlyDictionary<string,string> fields)
    {
        // Off: hook events an earlier run logged are not shown either (the switch rolls the feature back whole).
        // Intervention stories (EDO_INTERVENTION) stay while interventions are on: they replace the generic expansion stories (T14), so hiding them would leave none.
        if (NewsHooks is null) return stored.Any(item => WorldEventKinds.Hook(item.Kind)) ? stored.Where(item => !WorldEventKinds.Hook(item.Kind) || interventions is not null && item.Kind == WorldEventKinds.InterventionStep).ToArray() : stored;
        if (path is not (NativeNewsServices.LocalPath or NativeNewsServices.GalnetPath)) return stored;
        try
        {
            var now = UnixNow(); var options = bgs?.Options ?? Economy.BgsOptions.Default;
            IReadOnlyList<WorldEvent> derived = [];
            if (path == NativeNewsServices.GalnetPath) { if (bgs is not null) derived = NativeNewsHooks.GalnetStates(bgs.HotStates(), now, options); }
            else if (ulong.TryParse(fields.GetValueOrDefault("systemAddr"), NumberStyles.None, CultureInfo.InvariantCulture, out var system)
                && live is { } states && states.Excluded?.Invoke(system) != true && states.Source is { } source && markets.SystemInfo(system) is { } economy)
            {
                var served = bgs?.Apply(economy) ?? economy;
                derived = NativeNewsHooks.States(served, source.Phases(served, now), options);
            }
            if (derived.Count == 0) return stored;
            var known = stored.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            return stored.Concat(derived.Where(item => known.Add(item.Id))).OrderByDescending(item => item.Time).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { OfflineDiagnostics.Current?.Write("warning", "news", "world.event.hooks.failed", "News hook state stories could not be derived.", exception: error); return stored; }
    }
    /// <summary>The Thargoid war and colonisation stories for this read (EDO_NEWS_WORLD, NativeWorldNews): derived from the war list and the claims, never stored, so a war file of 256 systems cannot evict the bounded log.</summary>
    private IReadOnlyList<WorldEvent> WithWorldNews(IReadOnlyList<WorldEvent> stored, AccountState account, string path, IReadOnlyDictionary<string,string> fields)
    {
        if (WorldNews is not { } world || path is not (NativeNewsServices.LocalPath or NativeNewsServices.GalnetPath)) return stored;
        try
        {
            IReadOnlyList<WorldEvent> derived = path == NativeNewsServices.GalnetPath ? world.Galnet(account, UnixNow(), colonisation.Enabled)
                : ulong.TryParse(fields.GetValueOrDefault("systemAddr"), NumberStyles.None, CultureInfo.InvariantCulture, out var system) ? world.Local(account, system, UnixNow(), colonisation.Enabled) : [];
            if (derived.Count == 0) return stored;
            var known = stored.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            return stored.Concat(derived.Where(item => known.Add(item.Id))).OrderByDescending(item => item.Time).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { OfflineDiagnostics.Current?.Write("warning", "news", "world.event.news.failed", "Thargoid war or colonisation news could not be derived.", exception: error); return stored; }
    }
    /// <summary>
    /// The world event of the commander's ended ground conflict-zone run (NativeGroundZone.Ended, kind ground.zone.ended), in the transaction that
    /// ended it; its id is the run, so a later call for the same run is a no-op (never throws: the log is derived).
    /// </summary>
    private void PublishGroundZone(DatabaseState state, AccountState account)
    {
        SettleGroundZone(state, account);
        try
        {
            if (NativeGroundZone.Ended(account.NativeCombat.GroundZone, (system, id) => starsystems.Factions(system)?.FirstOrDefault(f => f.Id == id)?.Name) is {} ended)
                WorldEventLog.Sink(state).Publish(ended);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { OfflineDiagnostics.Current?.Write("warning", "news", "world.event.groundzone.failed", "The ground zone world event could not be published.", exception: error); }
    }
    /// <summary>
    /// ONF-20 (owner MOD, GROUND-CONFLICT-ZONES.md "Settlement capture"): the commander's ended ground-zone run, once (its record's Settled flag,
    /// in this transaction): the winner's capture point and war-day zone in the BGS state (NativeBgsServices.ZoneEnded), then the commander's
    /// capture reward (NativeSettlementCapture) only when that write succeeded. Without the BGS simulation, or in a system it does not keep
    /// (pinned documents), nothing is counted (logged by ZoneEnded).
    /// </summary>
    /// <summary>The taxi's system: the pack view with the BGS overlay (market owners after captures, the settlements the commander's side secured).</summary>
    private Economy.SystemEconomy? TaxiSystem(ulong system) => markets.SystemInfo(system) is { } economy ? bgs?.Apply(economy) ?? economy : null;
    private void SettleGroundZone(DatabaseState state, AccountState account) => NativeSettlementCapture.Settle(state, account, bgs, starsystems.Factions,
        (system, market) => starsystems.Battlesites(account, system).FirstOrDefault(site => site.Market == market) is { Market: not 0 } site ? site.Owner : 0,
        (system, market) => markets.Market(system, market)?.Name, system => markets.SystemInfo(system)?.Name, UnixNow(), NativeServerAdminMessages.Shared);
    /// <summary>
    /// The id of an engineer-inviting faction in its system (Party of Yoru, Eurybia Blue Mafia, Sirius Corporation, Colonia Council): the served
    /// document's faction table, by exact name (case-insensitive), else the one faction whose name contains every word of it. Null without a document.
    /// </summary>
    private ulong? EngineerFaction(ulong system, string name)
    {
        try
        {
            if (starsystems.Factions(system) is not { } factions) return null;
            if (factions.FirstOrDefault(faction => string.Equals(faction.Name, name, StringComparison.OrdinalIgnoreCase)) is { } exact) return exact.Id;
            var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var near = factions.Where(faction => words.All(word => faction.Name.Contains(word, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
            return near.Length == 1 ? near[0].Id : null;
        }
        // It also runs on the faithful progression read: any document fault leaves the invitation unmet, never fails the read.
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }
    /// <summary>Owned-carrier and engineer-unlock world events of one transaction (never throws: the log is derived).</summary>
    private void ObserveWorld(DatabaseState state, AccountState account, WorldEventSources.AccountMark mark)
    {
        try { WorldEventSources.Observe(WorldEventLog.Sink(state), account, mark, engineering.UnlockSubject, UnixNow()); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { OfflineDiagnostics.Current?.Write("warning", "news", "world.event.observe.failed", "Carrier or engineer world events could not be published.", exception: error); }
    }
    /// <summary>A committed market trade counts as event relief (online.director.realised, off: nothing), in this transaction (never throws, never changes the reply).</summary>
    private void ObserveRelief(DatabaseState state, string path, NativeDataReply reply)
    {
        if (director?.Realised is {} realised && path == NativeMarketServices.TradePath && reply.Status is >= 200 and < 300 && markets.LastTrade is {} trade) realised.Relieve(state, trade);
    }
    /// <summary>BGS player effects of a succeeded route (NativeBgsServices.Observe; never throws, never changes the reply).</summary>
    private void ObserveBgs(DatabaseState state, AccountState account, string path, IReadOnlyDictionary<string,string> fields, NativeDataReply reply, NativeBgsServices.Mark? mark)
        => bgs?.Observe(state, account, path, fields, reply, mark, starsystems.Factions, (system, market) => markets.Market(system, market), markets.LastSale);
    /// <summary>The BGS read API for the market model and diagnostics: a simulated system's factions, states, conflicts and owners (null: pack snapshot).</summary>
    internal Economy.BgsSystemView? Bgs(ulong system) => bgs?.Read(system);
    /// <summary>The technology broker's game definitions: the shared galaxy's when hosted, else the staged reference document.</summary>
    private NativeDataReply? BrokerReference(string operation) => galaxy?.Definition(operation) ?? references.Read(operation);
    /// <summary>What one engineer list document says; replaced as a whole, so a concurrent reader never sees a new source with old offers.</summary>
    private sealed record EngineerList(NativeDataReply Source,IReadOnlyDictionary<ulong,Economy.EngineerWorkshop>? Map,IReadOnlyDictionary<uint,IReadOnlySet<string>>? Offers);
    private EngineerList? engineerList;
    private readonly IReadOnlyDictionary<ulong,Economy.EngineerWorkshop> onFootBases=
        Economy.EngineerWorkshops.OnFootBases(Environment.GetEnvironmentVariable(Economy.EngineerWorkshops.OnFootBasesVariable));
    /// <summary>The bases the starsystem documents shape: the ship engineers' workshops and the enabled on-foot bases. The mission board and carrier
    /// order rules read <see cref="EngineerListWorkshops"/> only: an on-foot base stays an ordinary port there.</summary>
    private IReadOnlyDictionary<ulong,Economy.EngineerWorkshop>? EngineerBases()
    {
        var ship=EngineerListWorkshops();
        return onFootBases.Count==0?ship:ship is null?onFootBases:ship.Concat(onFootBases).DistinctBy(pair=>pair.Key).ToDictionary();
    }
    /// <summary>Workshops of the served engineer definitions (shared galaxy first, else the staged document), parsed once per document; null without one.</summary>
    private IReadOnlyDictionary<ulong,Economy.EngineerWorkshop>? EngineerListWorkshops()=>ServedEngineerList()?.Map;
    /// <summary>The modifications an on-foot engineer offers (null: no definition, so nothing to check).</summary>
    private IReadOnlySet<string>? OnFootOffers(uint engineer)=>ServedEngineerList()?.Offers?.GetValueOrDefault(engineer);
    private IReadOnlySet<string>? OnFootOffersAt(ulong market)=>NativeEngineerInvites.OnFoot.FirstOrDefault(row=>row.MarketId==market) is {} engineer?OnFootOffers(engineer.Id):null;
    /// <summary>The invitation letter in the served engineer definitions, in the language the account's game reads them in; null without one.</summary>
    private (string From,string Subject,string Body)? EngineerInvitation(AccountState account,uint engineer)
    {
        if(references.ReadEngineerList(NativeGameLanguage.Of(account)) is not {Status:200} list)return null;
        using var document=System.Text.Json.JsonDocument.Parse(list.Payload);
        return NativeEngineerInvites.Invitation(document.RootElement,engineer);
    }
    private EngineerList? ServedEngineerList()
    {
        if(BrokerReference(NativeReferenceLibrary.EngineerList) is not {Status:200} list)return null;
        var current=engineerList;
        if(current is null||!ReferenceEquals(list,current.Source)&&list.Payload!=current.Source.Payload) // the shared galaxy answers a new reply per call
        {
            IReadOnlyDictionary<ulong,Economy.EngineerWorkshop>? map;IReadOnlyDictionary<uint,IReadOnlySet<string>>? offers=null;
            try{using var document=System.Text.Json.JsonDocument.Parse(list.Payload);map=Economy.EngineerWorkshops.FromEngineerList(document.RootElement,Environment.GetEnvironmentVariable(Economy.EngineerWorkshops.PrefabsVariable));offers=NativeEngineerInvites.OnFootOffers(document.RootElement);}
            catch(System.Text.Json.JsonException){map=null;}
            engineerList=current=new(list,map,offers);
        }
        return current;
    }
    private static NativeDataReply Error(int status, string detail)
    {
        return NativeDataReply.Json(new { error = detail }, status);
    }
    /// <summary>The discovery switch's settled rule (Galaxy.GalaxyDiscovery.Settled): the galaxy store's view (market-data economy pack + station layers)
    /// or the stable-host economy pack (the survey's own pack; the two packs may differ when the host names one explicitly). A read fault counts as
    /// settled (the pre-switch behaviour).</summary>
    private static bool Settled(NativeStarsystemCatalog catalog,Galaxy.GalaxyStore? universe,ulong system)
    {
        try{return universe?.Settled(system)==true||Galaxy.GalaxyDiscovery.Settled(catalog.OpenPack()?.GetSystem(system),[]);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return true;}
    }
    /// <summary>
    /// Powerplay control of a system for the personal assignments (NativePowerplayAssignments): the economy pack's controlling power and state,
    /// the same source as the starsystem document's powerplay_v2 the client shows. A controlled state (Exploited, Fortified, Stronghold) → the power id
    /// (null when the power has no known id); any other state (unoccupied, prepared, contested) → 0; no pack or no row → null (nothing counts).
    /// </summary>
    private NativePowerplayAssignments.Control? PowerplayControl(ulong system)
    {
        if(starsystems.OpenPack() is not {} pack)return null;
        Economy.SystemEconomy? economy;
        try{economy=pack.GetSystem(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
        return economy is null?null:NativePowerplayAssignments.ControlOf(economy);
    }

    /// <summary>
    /// LOCAL POLICY (SYNTHETIC-PLAYERS.md, "Exploration credit"): a system's bodies carry first-discoverer credit when it was not in the
    /// original catalogue: no pack market data, population 0, or colonisation era (lowest non-carrier market id at least 3,900,000,000,
    /// the synthetic digest's rule). Official: discoverers in 5 of 13 systems (3 colonies, 1 unpopulated), none in the bubble systems.
    /// </summary>
    private static bool Discoverable(NativeStarsystemCatalog catalog,ulong system)
    {
        if(catalog.OpenPack() is not {} pack)return false;
        Economy.SystemEconomy? economy;
        try{economy=pack.GetSystem(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return false;}
        return DiscoverableEconomy(economy);
    }
    /// <summary>The economy-pack part of <see cref="Discoverable"/>: no row, population 0, no non-carrier market, or colonisation era (lowest
    /// non-carrier market id at least 3,900,000,000).</summary>
    internal static bool DiscoverableEconomy(Economy.SystemEconomy? economy)
    {
        if(economy is null||economy.Population is null or 0)return true;
        var stations=economy.Markets.Where(market=>!market.IsFleetCarrier).Select(market=>market.MarketId).ToArray();
        return stations.Length==0||stations.Min()>=3_900_000_000UL;
    }

    /// <summary>Queues the commander's current system for the settled-rule warm (a scan there makes it a sale candidate); never blocks.</summary>
    private void WarmExplorationSettled(AccountState account)
    {
        if(account.NativeSave?.Profile.CurrentSystem is {} system and not 0&&!explorationSettled.Known(system))explorationSettled.Warm([system]);
    }
    /// <summary>
    /// POLICY (owner 2026-11-29, NativeSurveyServices.SettledPolicy): the "already discovered" rule applies to a system settled independently of the
    /// commander only: settled (<see cref="Settled(NativeStarsystemCatalog,Galaxy.GalaxyStore?,ulong)"/>, the GalaxyStore rule) and not
    /// <see cref="Discoverable"/> (the economy pack lists it populated with a pre-colonisation market, i.e. the original bubble). EVIDENCE: official
    /// discoveredby names first discoverers in 5 of 13 systems (3 colonies, 1 unpopulated, 1 populated miss) and in no bubble system
    /// (SYNTHETIC-PLAYERS.md). A colony (the commander's own, whose stations only reach the station overlay, or a colonisation-era pack system) and
    /// an unpopulated system keep the commander's own first discoveries, first mappings and sale bonuses. Without an economy pack a settled system
    /// counts as pre-existing (no evidence it is a colony). Null: a read fault (the caller decides: display conservative, sale not settled).
    /// </summary>
    private static bool? PreexistingSettlement(NativeStarsystemCatalog catalog,Galaxy.GalaxyStore? universe,ulong system)
        =>PreexistingSettlement(()=>universe?.Settled(system)==true||Galaxy.GalaxyDiscovery.Settled(catalog.OpenPack()?.GetSystem(system),[]),
            ()=>catalog.OpenPack() is {} pack?(true,pack.GetSystem(system)):(false,null));
    /// <summary>The rule of <see cref="PreexistingSettlement(NativeStarsystemCatalog,Galaxy.GalaxyStore?,ulong)"/> over its two reads (testable).</summary>
    internal static bool? PreexistingSettlement(Func<bool> settled,Func<(bool HasPack,Economy.SystemEconomy? Economy)> economy)
    {
        try
        {
            if(!settled())return false;
            var (hasPack,row)=economy();
            return !hasPack||!DiscoverableEconomy(row);
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }

    /// <summary>
    /// A replication request naming another system while the commander is aboard an NPC shuttle carrier jumping there (the owned carrier's transit
    /// rule, NativeCarrierManagement.Transit): the ride completes (or is found arrived) and the system becomes selected; else null.
    /// </summary>
    private ulong? NpcTransit(AccountState account,ulong system)
    {
        var outcome=npcCarriers.Advance(account,npcCarriers.Clock(),system,carrierManagement.Carry);
        if(outcome is not null)OfflineDiagnostics.Current?.Write(outcome.Value.Outcome=="refused"?"warning":"info","business.carrier","npc.carrier.ride.transit",
            "A replication request named the NPC carrier's jump destination while the commander is aboard.",
            new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["outcome"]=outcome.Value.Outcome});
        return outcome is {Outcome:"completed" or "arrived"}?system:null;
    }

    /// <summary>A passenger route endpoint's faction from the pack's galaxy faction index (no shard read); null when the index or the name is unavailable.</summary>
    private static Economy.StarsystemFaction? RouteFaction(Economy.EconomyPack? pack,string name)
    {
        try
        {
            if(pack?.FactionIndex is not {} index||index.Id(name) is not {} id||index.Find(name) is not {} entry)return null;
            var code=new string(entry.Allegiance.Where(char.IsAsciiLetter).Select(char.ToLowerInvariant).ToArray());
            return new(id,name,Economy.FactionIdentity.HomeSystem(id),entry.HomeName,0,entry.Allegiance,Economy.FactionIdentity.Superpower(code),false,false,[]);
        }
        catch(InvalidDataException){return null;}
        catch(IOException){return null;}
        catch(UnauthorizedAccessException){return null;}
    }
    // Shop, carrier and survey callbacks receive only the account. Bind a custom resource override to that
    // transaction's account object, never to the player ID or session. No nested read of the store lease.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<AccountState, NativeUniverseResources> permitResources = new();
    private DatabaseState ObservePermitResources(DatabaseState state)
    {
        if (state.Accounts.TryGetValue(accountId, out var owner))
        {
            if (state.NativeResources.Permits.Count > 0) permitResources.AddOrUpdate(owner, state.NativeResources);
            else permitResources.Remove(owner);
        }
        return state;
    }
    private string PermitDocument(AccountState account, NativeUniverseResources? resources = null) =>
        NativePermitCatalogue.Resolve(account, references, lawAndDisorderReferences, galaxy,
            resources ?? (permitResources.TryGetValue(account, out var current) ? current : null)).Payload;
    /// <summary>The permit shop's view of the served catalogue (NativePermitShop.Catalogue): id to listed system count.</summary>
    Func<AccountState,IReadOnlyDictionary<uint,int>>? ITerminalSource.PermitCatalogue=>account=>NativePermitShop.Catalogue(PermitDocument(account));
    private HashSet<ulong> PermitSystems(AccountState account, NativeUniverseResources resources) =>
        new(NativePermitCatalogue.Systems(PermitDocument(account, resources)));

    /// <summary>Advances the war escalation (section 15.5); a fault is logged and never fails the data call.</summary>
    private void AdvanceEscalation()
    {
        if(Escalation is not {} engine||escalationWorld is not {} view)return;
        try{engine.Advance(UnixNow(),view);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("error","missions","tw.escalation.failed","The war escalation could not advance; retried with the next call.",exception:error);}
    }
    /// <summary>Counts the effort a committed call staged (section 15.3); a fault is logged and never fails the call.</summary>
    private void RecordEscalation(NativeEscalationEffortBuffer buffer)
    {
        var efforts=buffer.Drain();
        if(efforts.Count==0||Escalation is not {} engine||escalationWorld is not {} view)return;
        try{engine.Record(efforts,UnixNow(),view);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("error","missions","tw.escalation.failed","The war escalation could not count an effort.",exception:error);}
    }

    private bool PermitLocked(AccountState account,ulong system) => NativePermitCatalogue.Systems(PermitDocument(account)).Contains(system);

    // ---- The call envelope and the routes the data source answers itself (docs/contracts/core-data/OfflineGameData.md, "Extracted sections").
    private const string ServerListRoute = "/2.0/elite/server/list", CommanderLoginRoute = "/2.0/elite/commander/login", CommanderLogoutRoute = "/2.0/elite/commander/logout",
        UserRoute = "/2.0/elite/user", SavegameRoute = "/2.0/elite/commander/savegame", SystemKeyRoute = "/2.0/elite/starsystem/key", CommoditiesRoute = "/2.0/elite/resources/commodities",
        PrivateGroupRoute = "/2.0/elite/user/privategroup", ArxBalanceRoute = "/2.0/elite/user/arcs/balance", EventRoute = "/2.0/elite/event",
        JournalRoute = "/2.0/elite/journal", UserLogoutRoute = "/2.0/elite/user/logout";
    private static OfflineDiagnosticLog.Operation? BeginCall(string method, string operation, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        if (OfflineDiagnostics.Current is not { } log) return null;
        // The query is logged by field name only; values may carry identity.
        var names = fields.Keys.ToArray();
        Array.Sort(names, StringComparer.Ordinal);
        var described = new Dictionary<string, string?>
        {
            ["method"] = method,
            ["path"] = operation,
            ["queryFields"] = string.Join(',', names),
            ["requestBytes"] = body.Length.ToString(CultureInfo.InvariantCulture)
        };
        return log.Begin("data.authority", method + " " + operation, described);
    }
    /// <summary>
    /// The login digests' page reads (GET dailydigest_part, powerplay2 galaxydigest_systemdata_part / _score_part, colonisation
    /// galaxydigest_established_part) without the store transaction. EVIDENCE (TEST owner login 2026-12-04): 161 such reads per login each paid the
    /// full transaction (state load, pre-pass, encode; ~50-60 ms) and one Powerplay page failed 500 on a busy workspace.lock.
    /// <para>They read no state but the commander's id (OwnCommander), the community-goal markers of the daily digest and the session gate, so they are
    /// answered from <see cref="digestReader"/>, the account of this instance's latest transaction, while the state file still has that transaction's
    /// stamp (any later write by any store or process moves the stamp and the read takes the full path, which refreshes it). Returns null (the full
    /// path) on a shared-world host, without a valid snapshot, for any other route or method, and for the colonisation page that carries the
    /// commander's own colony rows (<see cref="NativeColonisationServices.OwnDigest"/>, after the synthetic pages).</para>
    /// <para>POLICY: such a read no longer runs the lazy steps every transaction starts with (colonisation expiry and publication, the BGS and bank
    /// steps, settlement windows); they run with the next other data call, and none of them changes what these pages contain.</para>
    /// The reply is completed (diagnostic row) here; a handler refusal is answered as on the full path.
    /// </summary>
    private NativeDataReply? DigestRead(OfflineDiagnosticLog.Operation? diagnostic, string method, string operation, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        if (method != "GET" || operation is not (NativeDailyDigestServices.Operation or NativePowerplayDigestServices.SystemData or NativePowerplayDigestServices.Score
            or NativeSyntheticPlayers.Established)) return null;
        if (galaxy is not null || digestReader is not { } reader || reader.Account.Disabled || store.Stamp() != reader.Stamp) return null;
        var account = reader.Account;
        if (operation == NativeSyntheticPlayers.Established && colonisation.Enabled)
        {
            // OwnDigest's own page rule: the page right after the synthetic pages (an unreadable number counts as 0, as there).
            var page = fields.TryGetValue("pageNumber", out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
            if (page == syntheticPlayers.DigestPages(operation)) return null;
        }
        try
        {
            if (SessionGate(fields) is { } gate) return CompleteCall(diagnostic, gate);
            // The daily digest's markers (communityGoals.DigestInitiatives) generate and prune goals in the ledger: a read that would change it
            // (a new generator slot, an expired goal) must not change only this memory snapshot. Compared as stored (the ledger is small).
            var goalsBefore = operation == NativeDailyDigestServices.Operation ? GoalLedgerText(account) : null;
            var reply = operation switch
            {
                NativeDailyDigestServices.Operation => dailyDigest.Handle(account, method, operation, fields, body),
                NativeSyntheticPlayers.Established => syntheticPlayers.Handle(account, method, operation, fields, body),
                _ => powerplay.Handle(account, method, operation, fields, body),
            };
            if (goalsBefore is not null && GoalLedgerText(account) != goalsBefore)
            {
                // The snapshot is no longer the stored state: dropped; the full path (a new load) builds the same page and commits the ledger change.
                digestReader = null; DigestFallbacks++;
                return null;
            }
            if (reply is null) return null;
            DigestReads++;
            return CompleteCall(diagnostic, reply);
        }
        catch (NativeDataException error) { DigestReads++; return CallRejected(diagnostic, error); }
        catch (Exception error) when (InvalidCallData(error)) { return CallInvalid(diagnostic, error); }
        catch (Exception error) { CallFailed(diagnostic, error); throw; }
    }
    private static string? GoalLedgerText(AccountState account) => Wire.Tree(account.NativeCommunityGoals, typeof(NativeCommunityGoalLedger))?.ToJsonString();
    private static NativeDataReply? Admit(string method, string operation, byte[] body)
    {
        const int largestBody = 8 * 1024 * 1024, longestOperation = 512;
        if (body.Length > largestBody || operation.Length > longestOperation) return Error(413, "Native data exceeds its local bound.");
        return method is "GET" or "PUT" or "POST" or "DELETE" ? null : Error(405, "Unsupported native data operation.");
    }
    private static bool SavegameCommitted(string method, string operation, NativeDataReply reply)
    {
        return reply.Status is >= 200 and < 300 && method == "PUT" && operation == SavegameRoute;
    }
    private void CountSaveCommit(int requestBytes)
    {
        SaveCommits++;
        OfflineDiagnostics.Current?.Write("info", "save", "save.commit", "A savegame upload is durable.",
            new Dictionary<string, string?>
            {
                ["saveCommits"] = SaveCommits.ToString(CultureInfo.InvariantCulture),
                ["requestBytes"] = requestBytes.ToString(CultureInfo.InvariantCulture)
            });
    }
    private static NativeDataReply CompleteCall(OfflineDiagnosticLog.Operation? diagnostic, NativeDataReply reply)
    {
        var refused = reply.Status >= 400;
        var size = reply.Binary is { } binary ? binary.Length : System.Text.Encoding.UTF8.GetByteCount(reply.Payload);
        OfflineDiagnostics.Current?.Write(refused ? "warning" : "debug", "data.authority", "data.reply", "The data call was answered.",
            new Dictionary<string, string?>
            {
                ["httpStatus"] = reply.Status.ToString(CultureInfo.InvariantCulture),
                ["responseBytes"] = size.ToString(CultureInfo.InvariantCulture)
            });
        diagnostic?.Complete(refused ? "rejected" : "completed");
        return reply;
    }
    private static NativeDataReply CallRejected(OfflineDiagnosticLog.Operation? diagnostic, NativeDataException error)
    {
        diagnostic?.Complete("rejected");
        OfflineDiagnostics.Current?.Write("warning", "data.authority", "data.rejected", "A handler refused the data call.",
            new Dictionary<string, string?> { ["httpStatus"] = error.Status.ToString(CultureInfo.InvariantCulture) }, error);
        return Error(error.Status, error.Message);
    }
    private static bool InvalidCallData(Exception error)
    {
        return error is JsonException or ArgumentException or InvalidDataException or OverflowException;
    }
    private static NativeDataReply CallInvalid(OfflineDiagnosticLog.Operation? diagnostic, Exception error)
    {
        diagnostic?.Complete("failed");
        OfflineDiagnostics.Current?.Write("error", "data.authority", "data.invalid", "The data call met inconsistent local data.", exception: error);
        return Error(400, "Native local data is inconsistent: " + error.Message);
    }
    private static void CallFailed(OfflineDiagnosticLog.Operation? diagnostic, Exception error)
    {
        diagnostic?.Complete("failed");
        OfflineDiagnostics.Current?.Write("error", "data.authority", "data.failed", "The data call ended with an unexpected failure.", exception: error);
    }
    private static NativeDataReply? ServerTime(string method, string path, byte[] body)
    {
        if (path != "/2.0/server/time") return null;
        GetWithoutBody(method, body);
        return NativeDataReply.Json(new { unixTimestamp = UnixNow() });
    }
    private NativeDataReply? UserLogin(AccountState account, string method, string path, byte[] body)
    {
        if (path != "/2.0/elite/user/login") return null;
        GetWithoutBody(method, body);
        loggedIn = true;
        // "EDO-" is a wire value of the session protocol: the client echoes the TURN user as it was sent.
        return NativeDataReply.Json(new
        {
            fid = "F" + account.NativeUserId.ToString(CultureInfo.InvariantCulture),
            user = new { email = account.Email, id = account.NativeUserId },
            runId = RunId,
            turnPassword = localPassword,
            turnUser = "EDO-" + RunId.ToString(CultureInfo.InvariantCulture)
        });
    }
    private NativeDataReply? SessionGate(IReadOnlyDictionary<string,string> fields)
    {
        if (!loggedIn) return Error(401, "Select the local identity first.");
        // A request that names a run must name this one; other spellings of the field are not judged.
        if (fields.TryGetValue("runID", out var named)
            && !(ulong.TryParse(named, NumberStyles.None, CultureInfo.InvariantCulture, out var run) && run == RunId))
            return Error(401, "Local runtime identity differs.");
        return null;
    }
    private NativeDataReply? SharedDefinition(string path)
    {
        return galaxy?.Definition(path);
    }
    private NativeDataReply? SharedSystem(AccountState account, string method, string path, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        if (galaxy is not { } shared || path != "/2.0/elite/starsystem") return null;
        ReadGuard(account, method, fields, body);
        if (!fields.TryGetValue("systemAddr", out var named) || !ulong.TryParse(named, NumberStyles.None, CultureInfo.InvariantCulture, out var address))
            throw new NativeDataException(400, "Invalid shared system address.");
        return shared.System(address, account.NativeSave?.SystemMetadata);
    }
    private static void ReadGuard(AccountState account, string method, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        GetWithoutBody(method, body);
        NativeProfileData.OwnCommander(account, fields);
    }
    private static void GetWithoutBody(string method, byte[] body)
    {
        NativeProfileData.Verb(method, "GET");
        NativeProfileData.NoBody(body);
    }
    private static void CommanderGuard(AccountState account, IReadOnlyDictionary<string,string> fields)
    {
        NativeProfileData.OwnCommander(account, fields);
    }
    private static string CommanderLoginMode(AccountState account, string method, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        NativeProfileData.Verb(method, "PUT");
        NativeProfileData.NoBody(body);
        NativeProfileData.OwnCommander(account, fields);
        return NativeProfileData.Field(fields, "gameMode");
    }
    private static NativeDataReply? ContentGating(IReadOnlyDictionary<string,string> fields)
    {
        var known = !fields.TryGetValue("contentGating", out var gating) || gating is "0" or "1";
        return known ? null : Error(400, "Unknown local content mode.");
    }
    private static void CommanderLogoutGuard(AccountState account, string method, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        NativeProfileData.Verb(method, "PUT");
        NativeProfileData.NoBody(body);
        // A client without a commander sends the marker "Invalid" instead of an id.
        var unnamed = fields.TryGetValue("cmdrId", out var commander) && commander == "Invalid";
        if (!unnamed) NativeProfileData.OwnCommander(account, fields);
    }
    private static NativeDataReply SavegameDocument(AccountState account)
    {
        if (account.NativeSave is not { } save) return Error(409, "No complete local native save is installed.");
        return new NativeDataReply(200, save.SerializeCurrent(account));
    }
    private static NativeDataReply? SystemKeyAddress(IReadOnlyDictionary<string,string> fields, out ulong address)
    {
        var named = NativeProfileData.Field(fields, "systemAddr");
        return ulong.TryParse(named, NumberStyles.None, CultureInfo.InvariantCulture, out address) ? null : Error(400, "Invalid system address.");
    }
    private static NativeDataReply? SystemKeySave(AccountState account, out NativeCommanderSave saved)
    {
        saved = account.NativeSave!;
        return saved is null ? Error(409, "No local system is saved.") : null;
    }
    private static NativeDataReply Commodities(DatabaseState state, AccountState account, string method, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        ReadGuard(account, method, fields, body);
        // The client fills its commodity table (name -> cost_mean) from this document only, and the mission board's commodity reward card
        // shows that cost_mean as "Avg. Value" (client 334925: table parser 0x1E34470, card 0x20D826E). A workspace without stored definitions
        // and without a staged reference document (the remote-solo LIVE/TEST workspaces) used to answer an empty list, so every card read 0.
        // Fallback: the bundled table the server itself prices markets and missions with (EconomyReference), the document Deploy-Local stages.
        // A 337337 commander gets the 4.5 document (docs/v2/V2-CONTENT.md) under the same condition; a staged native-resources-337337 copy
        // was already served by the reference branch.
        if (state.NativeResources.Commodities.Count == 0 && NativeContentBuild.LawAndDisorder(account) && Economy.EconomyReference.BundledLawAndDisorderDocument is {} law) return new(200, law);
        if (state.NativeResources.Commodities.Count == 0 && Economy.EconomyReference.BundledNativeDocument is {} bundled) return new(200, bundled);
        var rows = new List<object>(state.NativeResources.Commodities.Count);
        foreach (var commodity in state.NativeResources.Commodities) rows.Add(commodity.Public());
        return NativeDataReply.Json(new { commodities = rows });
    }
    private static NativeDataReply PrivateGroup(AccountState account, string method, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        ReadGuard(account, method, fields, body);
        // The commander has no private groups: the member list of any group selection is empty.
        return NativeProfileData.Field(fields, "returnType") == "users"
            ? new NativeDataReply(200, "<response><users /></response>")
            : Error(400, "Unknown local group selection.");
    }
    private static NativeDataReply ArxBalance(AccountState account, string method, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        ReadGuard(account, method, fields, body);
        return NativeDataReply.Json(new { balance = new { total_balance = account.NativeArx.TotalBalance } });
    }
    private bool JournalStore(AccountState account, string method, IReadOnlyDictionary<string,string> fields, byte[] body)
    {
        NativeProfileData.Verb(method, "PUT");
        NativeProfileData.OwnCommander(account, fields);
        var stored = journals.Store(body);
        if (stored) JournalCommits++;
        return stored;
    }
    private NativeDataReply JournalReceipt(bool added, byte[] body)
    {
        OfflineDiagnostics.Current?.Write("info", "save.journal", "journal.receipt", "A journal upload was acknowledged.",
            new Dictionary<string, string?>
            {
                ["newReceipt"] = added.ToString(),
                ["requestBytes"] = body.Length.ToString(CultureInfo.InvariantCulture),
                ["journalCommits"] = JournalCommits.ToString(CultureInfo.InvariantCulture)
            });
        return new NativeDataReply(200, "{}");
    }
    private static NativeDataReply Unimplemented(string method, string path)
    {
        OfflineDiagnostics.Current?.Write("warning", "data.authority", "operation.unimplemented", "No handler answers this operation.",
            new Dictionary<string, string?> { ["method"] = method, ["path"] = path, ["httpStatus"] = "501" });
        return Error(501, "Local native operation has not been implemented: " + path);
    }
    private static ulong NewRunId()
    {
        // 48 random bits; zero is not an identity, so it is drawn again.
        Span<byte> drawn = stackalloc byte[sizeof(ulong)];
        ulong run;
        do
        {
            drawn.Clear();
            RandomNumberGenerator.Fill(drawn[..6]);
            run = BinaryPrimitives.ReadUInt64LittleEndian(drawn);
        }
        while (run == 0);
        return run;
    }
    public ValueTask DisposeAsync()
    {
        axDisposed = true; Interlocked.Exchange(ref axSettler, null)?.Dispose(); Interlocked.Exchange(ref groundSettler, null)?.Dispose(); Interlocked.Exchange(ref approachLearner, null)?.Dispose(); Interlocked.Exchange(ref killRewards, null)?.Dispose();
        // The background hand-authored index stops before the store and workspace go away (it never writes its file once cancelled).
        // Idempotent (callers may dispose twice): the token source is cancelled, never disposed (it owns no unmanaged wait handle unless waited on,
        // and the index thread may still be leaving its wait).
        indexCancel.Cancel();
        // The context host first: its build reads the route index, so it is cancelled and joined before the route index can be closed. Each
        // shared host is released once per instance, however often this runs.
        Interlocked.Exchange(ref contextHost,null)?.Dispose();
        Interlocked.Exchange(ref routeIndexHost,null)?.Dispose();
        indexThread?.Join(TimeSpan.FromSeconds(10));
        explorationSettled.Dispose();
        boardWarmer.Dispose();
        World.Dispose(); return store.DisposeAsync();
    }
    private readonly CancellationTokenSource indexCancel=new();
    private IDisposable? axSettler, groundSettler, approachLearner, killRewards;
    /// <summary>
    /// Credits the queued kill rewards of the commander (<see cref="NativeKillRewards"/>) in one store transaction, serialized like
    /// <see cref="SettleAxZoneAsync"/>, with the Powerplay progress a bounty brings. They leave the queue once that is durable.
    /// </summary>
    private async Task SettleKillRewardsAsync(uint user)
    {
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(axDisposed,this);
            var rewards=NativeKillRewards.Shared.Pending(user);
            if(rewards.Count==0)return;
            var notice=await store.Update(state =>
            {
                var account=Account(state);var now=UnixNow();chatCommands.Discard();
                var standings=NativeChatCommands.Standing(account);
                var pending=CreditKillRewards(account,starsystems,rewards,powerplay.Serves,PowerplayControl,now);
                chatCommands.RivalMail(account,standings,now);
                return pending;
            }).ConfigureAwait(false);
            NativeKillRewards.Shared.Settled(user,rewards);
            chatCommands.Flush(OfflinePushHub.Current);
            notice?.Publish(NativeServerAdminMessages.Shared);
        }
        finally{calls.Release();}
    }
    /// <summary>The bounties of these calls with their Powerplay progress and merits, and what the client must be told about the latter after the commit.
    /// A bounty earned before the present pledge (it waited for the store) pays, but brings the new power nothing.</summary>
    internal static NativePowerplayUpdates.Pending? CreditKillRewards(AccountState account,INativeFactionDirectory factions,
        IEnumerable<NativeKillRewards.Entry> rewards,Func<uint,bool> served,Func<ulong,NativePowerplayAssignments.Control?> control,long now)
    {
        var none=new Dictionary<string,string>();var done=new NativeDataReply(200,"");var shown=NativePowerplayUpdates.Before(account,"PUT");
        foreach(var reward in rewards)
        {
            // A pledge dated after "now" (the PC clock was set back) says nothing about the order.
            if(account.NativePowerplay is {JoinTime:var joined}&&joined<=now&&reward.At<joined){NativeCombatServices.CreditBounties(account,factions,reward.Call);continue;}
            var progress=NativePowerplayAssignments.Before(account,NativeCombatServices.Kill,served,none);
            var merits=NativePowerplayMerits.Before(account,NativeCombatServices.Kill,none,served);
            NativeCombatServices.CreditBounties(account,factions,reward.Call);
            var system=account.NativeSave?.Profile.CurrentSystem??0;
            NativePowerplayAssignments.Observe(account,NativeCombatServices.Kill,none,done,progress,system,control,now);
            NativePowerplayMerits.Observe(account,NativeCombatServices.Kill,none,done,merits,system,control,now);
        }
        try{return NativePowerplayUpdates.After(account,shown,200,NativeCombatServices.Kill,none,control);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","business.powerplay","powerplay.update.skipped","Powerplay changes could not be announced.",exception:error);
            return null;
        }
    }
    private volatile bool axDisposed;
    /// <summary>
    /// The AX zone settle step in one store transaction, serialized with the game's data calls (<c>calls</c>, then the store, the order InvokeAsync uses):
    /// <see cref="NativeCombatServices.SettleAxZone"/>. Requested by the scenario channel (<see cref="NativeAxZoneRuns.RequestSettle"/>).
    /// </summary>
    internal async Task SettleAxZoneAsync()
    {
        // A request queued before the dispose is skipped quietly (the store is gone).
        if(axDisposed)return;
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try{if(axDisposed)return;await store.Update(state => NativeCombatServices.SettleAxZone(Account(state), starsystems, UnixNow())).ConfigureAwait(false);}
        finally{calls.Release();}
    }
    /// <summary>
    /// The ground zone settle step in one store transaction, serialized like <see cref="SettleAxZoneAsync"/>: <see cref="NativeCombatServices.SettleGroundZone"/>,
    /// then the ended run's world event and capture (<see cref="PublishGroundZone"/>). Requested by the scenario channel (<see cref="NativeGroundZoneRuns.RequestSettle"/>).
    /// </summary>
    internal async Task SettleGroundZoneAsync()
    {
        if(axDisposed)return;
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if(axDisposed)return;
            await store.Update(state =>
            {
                var account=Account(state);
                if(!NativeCombatServices.SettleGroundZone(account, starsystems, system => starsystems.Battlesites(account, system), UnixNow()))return false;
                PublishGroundZone(state, account);return true;
            }).ConfigureAwait(false);
        }
        finally{calls.Release();}
    }
    /// <summary>
    /// The settlement-approach step in one store transaction, serialized like the zone settles: <see cref="NativeSettlementApproach.Learn"/>, then the
    /// changed system's document is announced (systemDataChanged after the commit, like a reveal).
    /// </summary>
    internal async Task SettlementApproachAsync(double x, double y, double z)
    {
        if(axDisposed)return;
        await calls.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if(axDisposed)return;
            starsystems.DiscardAnnouncements();
            await store.Update(state =>
            {
                var account=Account(state);
                if(NativeSettlementApproach.Learn(account, system => starsystems.Battlesites(account, system), NativeSettlementAnchors.Shared, x, y, z, UnixNow()) is not {} system)return false;
                starsystems.AnnounceChanged(account, system);return true;
            }).ConfigureAwait(false);
            starsystems.FlushAnnouncements();
        }
        finally{calls.Release();}
    }
    /// <summary>The mission board warm-up (NativeMissionBoardWarmer); stopped before the store is disposed.</summary>
    private readonly NativeMissionBoardWarmer boardWarmer;
    /// <summary>The missions session host; an HTTP route that changes the interceptor test target (a death failing the mission, THG-16) republishes it
    /// (<see cref="NativeMissionHost.Prime"/>) once its transaction is durable.</summary>
    private readonly NativeMissionHost missionHost;
    private Thread? indexThread;
    /// <summary>POLICY: the hand-authored index starts this long after the host (startup I/O first) and pauses between shards.</summary>
    internal static TimeSpan AuthoredIndexStartDelay{get;set;}=TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan AuthoredIndexShardPause=TimeSpan.FromMilliseconds(5);
    /// <summary>POLICY: queued body mappings computed per data call (at most this many systems and about this many milliseconds; the rest next call).</summary>
    internal const int DrainBudgetSystems=4,DrainBudgetMilliseconds=50;

    // ---- Alarm mode (docs/ALARM-MODE.md) ----

    private const string AlarmLoginRoute="/2.0/elite/commander/login";
    /// <summary>Test seam: an exception thrown inside the data call's transaction, before the route (a crashing route). Null in production.</summary>
    internal Func<string,Exception?>? DispatchFault{get;set;}

    /// <summary>Counter step inside the data call's transaction: the commander login opens an attempt (an error reply counts at once), a journal
    /// upload with an in-world event closes an open one. Never throws (a fault is logged; the data call is unaffected).</summary>
    private void ObserveAlarm(AccountState account,string operation,byte[] body,int status)
    {
        try
        {
            if(operation==AlarmLoginRoute)
                NativeAlarmLogins.Login(account.NativeAlarm??=new NativeAlarmLedger(),UnixNow(),status is >=200 and <300,RunId);
            else if(operation==JournalRoute&&account.NativeAlarm is {PendingSince:not null} ledger&&NativeAlarmLogins.IsInWorld(body))
                NativeAlarmLogins.InWorld(ledger,UnixNow(),RunId);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","business.alarm","alarm.observe.failed","The alarm mode login counter could not be updated.",exception:error);}
    }

    /// <summary>A refused commander login (its transaction wrote nothing) counts as a failed login in a small transaction of its own.</summary>
    private async Task AlarmLoginRefusedAsync(string operation)
    {
        if(!alarmMode||operation!=AlarmLoginRoute)return;
        try{await store.Update(state=>{NativeAlarmLogins.Login(Account(state).NativeAlarm??=new NativeAlarmLedger(),UnixNow(),accepted:false,RunId);return true;}).ConfigureAwait(false);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","business.alarm","alarm.observe.failed","The alarm mode login counter could not be updated.",exception:error);}
    }

    /// <summary>
    /// The alarm-mode rescue (docs/ALARM-MODE.md section 6) for this account: the nearest reliable station, then (when <paramref name="execute"/>)
    /// the backup and the rescue in one store transaction, the counter reset and the rescue record. The caller (the host) refuses while the
    /// commander is online. <paramref name="stations"/> replaces the served candidates (tests). Throws <see cref="NativeAlarmException"/> on refusal.
    /// </summary>
    public async Task<JsonObject> AlarmRescueAsync(bool execute,string? requestId,IEnumerable<NativeAlarmStation>? stations=null)
    {
        if(!alarmMode)throw new NativeAlarmException(404,"unavailable","Alarm mode is off.");
        if(execute&&!NativeAlarmMode.ValidRequestId(requestId))
            throw new NativeAlarmException(409,"request_id_required","An executed rescue needs a requestId of 8-64 characters [A-Za-z0-9_-].");
        // The candidates are read before the transaction (galaxy and economy reads do not hold the store gate).
        var candidates=(stations??AlarmStations()).ToArray();
        if(!execute)
            return await store.Read(state=>
            {
                var account=Account(state);
                var (plan,_)=AlarmPlan(account,candidates);
                return NativeAlarmRescue.Reply(plan,dryRun:true,changed:false,requestId,null);
            }).ConfigureAwait(false);
        string? logged=null;NativeAlarmPlan? done=null;
        var reply=await store.Update(state=>
        {
            var account=Account(state);done=null;
            if(account.NativeAlarm?.LastRescue is {} last&&last.RequestId==requestId)
            {
                var replay=JsonNode.Parse(last.Reply)!.AsObject();replay["replayed"]=true;replay["changed"]=false;
                return replay;
            }
            var (plan,_)=AlarmPlan(account,candidates);
            // Backup first (every member the rescue changes); a failed backup refuses the rescue and nothing is written. A refused rescue removes its
            // backup again, so retries never push out the backup of the last executed rescue (pruning runs only after a commit).
            var backup=store.BackupAlarm(account);
            try{NativeAlarmRescue.Apply(account,plan);}
            catch{store.DeleteBackup(backup);throw;}
            var result=NativeAlarmRescue.Reply(plan,dryRun:false,changed:true,requestId,backup);
            var ledger=account.NativeAlarm??=new NativeAlarmLedger();
            ledger.LoginFailures=0;ledger.PendingSince=null;
            ledger.LastRescue=new NativeAlarmRescueRecord{RequestId=requestId!,At=UnixNow(),System=plan.Destination.System,SystemName=plan.Destination.SystemName,
                Market=plan.Destination.Market,StationName=plan.Destination.StationName,SidewinderId=plan.SidewinderId,Backup=backup,Reply=result.ToJsonString()};
            logged=account.Id;done=plan;
            return result;
        }).ConfigureAwait(false);
        if(done is not null&&logged is not null)
        {
            var backup=reply["backup"]?.GetValue<string>()??"";
            NativeAlarmRescue.Log(logged,done,backup);
            // Never turns the committed rescue into a failure: a pruning fault is logged only.
            try{await store.Read(state=>{store.PruneAlarmBackups(Account(state),backup);return true;}).ConfigureAwait(false);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","business.alarm","alarm.backup.prune-failed","Old alarm backups could not be pruned; the rescue stands.",exception:error);}
        }
        return reply;
    }

    private (NativeAlarmPlan Plan,ulong? Excluded) AlarmPlan(AccountState account,IReadOnlyList<NativeAlarmStation> candidates)
    {
        if(account.NativeSave is null)throw new NativeAlarmException(409,"no_save","The commander has no save to rescue.");
        var save=NativeStationModel.Current(account);
        var excluded=NativeTaxiServices.CommanderMarket(save);
        var origin=save.Profile.CurrentSystem;
        var coords=candidates.FirstOrDefault(station=>station.System==origin)?.Coords??AlarmCoords(origin);
        var rejected=new Dictionary<ulong,string>();
        if(NativeAlarmDestinations.Choose(coords,candidates,excluded,rejected) is not {} chosen)
        {
            OfflineDiagnostics.Current?.Write("warning","business.alarm","alarm.rescue.no-destination","Alarm mode found no reliable station.",
                new Dictionary<string,string?>{["candidates"]=candidates.Count.ToString(CultureInfo.InvariantCulture),
                    ["reasons"]=string.Join(",",rejected.Values.GroupBy(value=>value).Select(group=>group.Key+":"+group.Count()))});
            throw new NativeAlarmException(409,"no_destination","No reliable station was found for the rescue.");
        }
        return (NativeAlarmRescue.Plan(account,chosen.Station,chosen.DistanceLy),excluded);
    }

    /// <summary>
    /// The rescue candidates as this server serves them (docs/ALARM-MODE.md section 4): every station of the systems with client-reported station
    /// frames plus the onboarding docked starts, with the economy view (BGS, live and conflict overlays), the key table, the Thargoid war and the
    /// colony checks. A system whose data cannot be read is skipped (logged once per call).
    /// </summary>
    private IEnumerable<NativeAlarmStation> AlarmStations()
    {
        var onboarding=OnboardingPack.Default.Starts.Where(start=>start.Dock is not null).ToArray();
        var systems=new SortedSet<ulong>(onboarding.Select(start=>start.SystemAddress&OnboardingStart.SystemMask));
        try{if(universe is not null)foreach(var system in universe.SystemsWithStationFrames())systems.Add(system);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {OfflineDiagnostics.Current?.Write("warning","business.alarm","alarm.candidates.failed","Client-reported station frames could not be read; onboarding starts only.",exception:error);}
        var war=SessionWar;
        var result=new List<NativeAlarmStation>();
        foreach(var system in systems)
        {
            try{result.AddRange(AlarmStationsOf(system,onboarding,war));}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or FormatException)
            {OfflineDiagnostics.Current?.Write("warning","business.alarm","alarm.candidates.system-failed","A rescue candidate system could not be read; it is skipped.",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture)},exception:error);}
        }
        return result;
    }

    private IEnumerable<NativeAlarmStation> AlarmStationsOf(ulong system,IReadOnlyList<OnboardingStart> onboarding,NativeThargoidWar war)
    {
        var economy=markets.SystemInfo(system);
        var galaxy=universe?.GetSystem(system);
        var name=galaxy?.Name is {Length:>0} known?known:economy?.Name??onboarding.FirstOrDefault(start=>(start.SystemAddress&OnboardingStart.SystemMask)==system)?.SystemName??"";
        var coords=galaxy?.Coords??economy?.Coords;
        var states=new List<string>();
        foreach(var faction in economy?.Factions??[]){states.Add(faction.State);states.AddRange(faction.ActiveStates);}
        foreach(var pair in economy?.ConflictPairs??[])states.Add(pair.Type);
        var keyed=NativeSystemKeys.HasKey(system);
        var thargoid=war.IsWarSystem(system,name,0);
        var ghost=universe?.IsColonyGhostSystem(system)==true;
        var stations=universe?.GetStations(system)??[];
        var ids=new SortedSet<ulong>(stations.Select(station=>station.MarketId));
        foreach(var market in economy?.Markets??[])ids.Add(market.MarketId);
        foreach(var market in ids)
        {
            if(market==0)continue;
            var station=stations.FirstOrDefault(value=>value.MarketId==market);
            var listed=economy?.Market(market);
            var dock=onboarding.FirstOrDefault(start=>start.Dock?.MarketId==market&&(start.SystemAddress&OnboardingStart.SystemMask)==system)?.Dock;
            var governments=new List<string>();
            if(station?.StationGovernment is {Length:>0} stationGovernment)governments.Add(stationGovernment);
            if(listed?.Government is {Length:>0} marketGovernment)governments.Add(marketGovernment);
            if(economy?.Government is {Length:>0} systemGovernment)governments.Add(systemGovernment);
            if(economy?.ControllingFaction?.Government is {Length:>0} factionGovernment)governments.Add(factionGovernment);
            int? large=station?.LandingPads is {} pads?pads.Large:listed is not null&&listed.Pads!=default?listed.Pads.Large:null;
            yield return new NativeAlarmStation(system,name,market,station?.StationName??listed?.Name??"",station?.StationType??listed?.Type??"")
            {
                Coords=coords,Surface=station?.Surface==true||listed?.IsSurface==true,Carrier=station?.Carrier==true||listed?.IsFleetCarrier==true,
                Colony=ghost||NativeColonies.IsColonyMarket(market)||station?.IsConstructionDepot==true,Secret=station?.Secret==true,LargePads=large,
                Services=[..station?.StationServices??[],..listed?.Services??[]],Governments=governments,States=states,Keyed=keyed,ThargoidWar=thargoid,
                StationState=station?.StationState,FrameBody=KnownStationFrame(system,market)??dock?.FrameBody
            };
        }
    }

    /// <summary>The coordinates of <paramref name="system"/> (galaxy store, else the economy pack); null when unknown (the rescue then measures from Sol).</summary>
    private (double X,double Y,double Z)? AlarmCoords(ulong system)
    {
        if(system==0)return null;
        try{return universe?.GetSystem(system)?.Coords??markets.SystemInfo(system)?.Coords;}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }
}
