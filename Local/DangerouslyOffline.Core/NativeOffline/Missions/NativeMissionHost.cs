using System.Security.Cryptography;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>A reply payload for the missions session: method byte included, unaligned server-to-client form.</summary>
internal sealed record NativeMissionReply(int PayloadBits,byte[] Payload);

/// <summary>
/// Runs <see cref="NativeMissionServices"/> for the missions session against the durable state.
/// The UDP path holds the world gate while an HTTP update may hold the store and wait for that gate, so the store is entered with a
/// bounded wait (<see cref="StateStore.TryUpdate{T}"/>); when busy the call is rejected and the client retransmits it.
/// Each call commits durably before its reply is queued. A retransmitted state-changing call (same bytes) gets the cached reply
/// instead of a second commit, so a rolled-back reliable group or a lost reply never applies a mission twice.
/// Every failure surfaces as <see cref="InvalidDataException"/>: the session rejects the group, nothing is written.
/// <paramref name="missionGate"/> defaults to the committed replay gate (<see cref="NativeMissionGate.Committed"/>); <paramref name="random"/>
/// to the system RNG (tests pass a seeded source); <paramref name="coins"/> to the merc coin policy of the environment, read once;
/// <paramref name="ranks"/> to the rank policy of the environment (EDO_RANK_POLICY, NativeRankPolicy).
/// </summary>
internal sealed class NativeMissionHost(StateStore store,string accountId,INativeMissionWorld world,Func<long> clock,NativeMissionGate? missionGate=null,Func<int,byte[]>? random=null,
    NativeMercCoinPolicy? coins=null,NativeRankPolicy? ranks=null,NativeMissionTestMode? testMode=null)
{
    private readonly NativeMercCoinPolicy coinPolicy=coins??NativeMercCoinPolicy.FromEnvironment();
    private readonly NativeRankPolicy rankPolicy=ranks??NativeRankPolicy.FromEnvironment();
    /// <summary>The mission test mode (EDO_MISSION_TESTMODE, read once; its "missions/testmode.on" warning is logged when the host is built).</summary>
    private readonly NativeMissionTestMode testPolicy=testMode??NativeMissionTestMode.FromEnvironment();
    /// <summary>Runs at the end of every mission transaction with its state (the BGS drains the effects the call queued); null: nothing.</summary>
    internal Action<DatabaseState>? Committing{get;set;}
    /// <summary>Called at the start of every store attempt of a mission call (a retried attempt drops what the failed one staged); null: nothing.</summary>
    internal Action? Attempting{get;set;}
    /// <summary>Called once a mission call's state change committed (the war escalation counts the staged effort then); null: nothing.</summary>
    internal Action? Committed{get;set;}
    internal Func<OfflinePushHub?> InboxChannel{get;set;}=static()=>OfflinePushHub.Current;
    internal static readonly TimeSpan StoreWait=TimeSpan.FromMilliseconds(250);
    internal const int ReplayEntries=32;
    private readonly object gate=new();
    private readonly LinkedList<(string Key,NativeMissionReply[] Replies)> replays=new();
    /// <summary>The commander's assassination targets after the last mission call (spawn prefix, target system, state), and the last ship
    /// listener the missions session named. Read by the primary session's claim authority without entering the store.</summary>
    private volatile TargetSnapshot targets=new([],null);
    private sealed record TargetSnapshot(IReadOnlyList<(string Prefix,ulong System,uint State)> Missions,string? Ship);
    /// <summary>The target tag of the commander's accepted interceptor mission after the last mission call (<see cref="InterceptorTag"/>);
    /// null: none. Seeded from the saved state by <see cref="Prime"/> so a mission accepted before a restart counts before the first call.</summary>
    private volatile string? interceptorTarget;

    /// <summary>
    /// The interceptor tag (Cyclops, Basilisk, Medusa or Hydra) of the commander's accepted interceptor mission that still needs kills (see <see cref="InterceptorTag"/>),
    /// for the Thargoid test switch value "mission" (<see cref="ThargoidEncounterTest.FollowMission"/>). Read by the primary session's scenario
    /// authority without entering the store.
    /// </summary>
    internal string? InterceptorTarget()=>interceptorTarget;
    /// <summary>The tag of the commander's interceptor mission (<see cref="NativeMissionFamily.InterceptorTarget"/>; accepted order) still needing kills: the one
    /// targeting the current system first; otherwise an interceptor test preset (they spawn anywhere, as before), never a Thargoid-war massacre of another system (its
    /// kill objective is scoped to the target system, so a spawn elsewhere could not count). Null: none.</summary>
    internal static string? InterceptorTag(AccountState account)=>InterceptorTag(account,ThargoidEncounterTest.FollowsWarMassacresOnly);
    /// <param name="warMassacresOnly">The implicit Thargoid-war follow (<see cref="ThargoidEncounterTest.FollowTwMission"/>): ignore interceptor test presets.</param>
    internal static string? InterceptorTag(AccountState account,bool warMassacresOnly)
    {
        var hunting=(account.NativeMissions?.Active??[]).Where(mission=>NativeMissionTestMode.IsInterceptorTag(mission.Offer.TargetTag)&&mission.Kills<mission.Offer.KillCount
                &&!NativeMissionFailureChain.Done(mission)
                &&mission.State is not(NativeMassacreFamily.Complete or NativeMassacreFamily.Collect)
                &&NativeMissionFamilies.Find(mission.Offer.Family)?.InterceptorTarget(mission.Offer) is not null
                &&!(warMassacresOnly&&NativeMissionTestMode.IsInterceptorOffer(mission.Offer))).ToArray();
        if(hunting.Length==0)return null;
        var here=(account.NativeSave?.Profile.CurrentSystem??0)&FactionIdentity.SystemMask;
        return (hunting.FirstOrDefault(mission=>(mission.Offer.DestinationSystem&FactionIdentity.SystemMask)==here)
            ??hunting.FirstOrDefault(mission=>NativeMissionTestMode.IsInterceptorOffer(mission.Offer)))?.Offer.TargetTag;
    }
    /// <summary>Seeds the interceptor tag from the saved state (<see cref="InterceptorTag"/>, read in the store at startup, before any session), and
    /// republishes it after a committed HTTP call that changed it (OfflineGameData: a death failing the interceptor mission, owner rule THG-16), so the
    /// Thargoid switch "mission" stops following a failed mission before the next mission call. Known limit: a mission call that committed before that
    /// HTTP call but publishes after it can restore the earlier tag until its next call.</summary>
    internal void Prime(string? tag)=>interceptorTarget=tag;
    /// <summary>Replaces the target only while it still holds <paramref name="expected"/> (an HTTP commit outside the store lock must not
    /// overwrite a newer target a session-thread mission transaction set in between).</summary>
#pragma warning disable CS0420 // Interlocked gives the volatile field its own full fence.
    internal void Refresh(string? expected,string? tag)
    {
        // By value: the tag strings are rebuilt per call, so a reference compare-and-set would never match.
        while(true)
        {
            var current=interceptorTarget;
            if(!string.Equals(current,expected,StringComparison.Ordinal))return;
            if(ReferenceEquals(Interlocked.CompareExchange(ref interceptorTarget,tag,current),current))return;
        }
    }
#pragma warning restore CS0420

    /// <summary>
    /// The mission-target spawn quota for the claim authority. A new claim needs an assassination before the kill (state 0 or 26) whose
    /// target system is the system of the last ship listener, in normal space (captured: the official server denied the target claim nine
    /// times while the ship listener was in supercruise and granted it right after the normal-space listener of the target system). A
    /// renewal needs only an active matching mission (captured: renewed after the kill). Missions held before a restart count once the
    /// missions session has made a call.
    /// </summary>
    internal int TargetQuota(string prefix,bool renewal)
    {
        var snapshot=targets;
        if(renewal)return snapshot.Missions.Count(value=>value.Prefix==prefix);
        if(snapshot.Ship is not {} ship||!ship.Contains("-normal:",StringComparison.Ordinal)||NativeAssassinateFamily.ListenerSystem(ship) is not {} system)return 0;
        return snapshot.Missions.Count(value=>value.Prefix==prefix&&value.State is 0 or NativeAssassinateFamily.Hunting
            &&(value.System&FactionIdentity.SystemMask)==(system&FactionIdentity.SystemMask));
    }
    private static IReadOnlyList<(string Prefix,ulong System,uint State)> Targets(AccountState account)=>(account.NativeMissions?.Active??[])
        .Where(mission=>NativeMissionFamilies.Find(mission.Offer.Family) is NativeAssassinateFamily&&!NativeMissionFailureChain.Done(mission)&&NativeAssassinateFamily.SpawnPrefixes.TryGetValue(mission.Offer.TargetTag,out _))
        .Select(mission=>(NativeAssassinateFamily.SpawnPrefixes[mission.Offer.TargetTag],mission.Offer.DestinationSystem,mission.State)).ToArray();
    /// <summary>The ship listener a mission call names (RPC89 name, RPC83/RPC85 listeners); null when it names none or does not parse.</summary>
    private static string? ShipListener(NativeMissionCall call)
    {
        try
        {
            IEnumerable<string> names=call.Method switch
            {
                EdServerMissionRecordMapCodec.RequestMethod=>[EdServerMissionRecordMapCodec.ReadRequest(call.Payload,call.PayloadBits).Name],
                EdServerMissionBoardCodec.TransitionMethod=>EdServerMissionBoardCodec.ReadTransition(call.Payload,call.PayloadBits,call.Aligned).Listeners.Select(value=>value.ToString()),
                EdServerMissionBoardCodec.AcceptMethod=>EdServerMissionBoardCodec.ReadAccept(call.Payload,call.PayloadBits,call.Aligned).Listeners.Select(value=>value.ToString()),
                _=>[],
            };
            return names.FirstOrDefault(value=>value.StartsWith("localplayer_ship:",StringComparison.Ordinal)&&value.Length<=256);
        }
        catch(InvalidDataException){return null;}
    }

    /// <summary>The board warm-up of this host's world (null: none). A board query of a system whose warm-up holds the store is refused at once as
    /// "mission-store-busy" (<see cref="NativeMissionBoardWarmer.InStore"/>): it runs under the UDP world gate and never waits there. During the warm-up's
    /// wait and preload (<see cref="NativeMissionBoardWarmer.Running"/>) it is served with a board that starts no cold read.</summary>
    internal NativeMissionBoardWarmer? Warmer{get;set;}

    internal NativeMissionReply[]? Handle(NativeMissionCall call)
    {
        if(!NativeMissionServices.Handles(call.Method))return null;
        // Outside the host lock and the store. The query runs under the UDP world gate: waiting here for a warm-up (up to 10 s before, Fable audit
        // 2026-11-12) stopped both channels acknowledging. A warm-up of the queried system inside the store refuses the query at once as busy; the client
        // retransmits (the session's poison-group breaker never counts *-store-busy). A warm-up still waiting for the neighbour index or preloading outside
        // the store does not: the query is served now, its board starting no cold read (degraded, rebuilt after DegradedBoardSeconds).
        var coldReads=true;
        if(call.Method==EdServerMissionBoardCodec.QueryMethod&&Warmer is {} warmer)
        {
            ulong? querySystem;
            try{querySystem=EdServerMissionBoardCodec.ReadQuery(call.Payload,call.PayloadBits,call.Aligned).System;}
            catch(Exception error)when(error is not OutOfMemoryException){querySystem=null;} // the call itself rejects a malformed query below
            if(querySystem is {} target&&warmer.InStore(target))
            {
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("debug","missions","board.warm.busy","A board query arrived while its system's warm-up holds the store; refused as busy.",
                    new Dictionary<string,string?>{["system"]=target.ToString(System.Globalization.CultureInfo.InvariantCulture)});
                throw new InvalidDataException("mission-store-busy");
            }
            if(querySystem is {} preloading&&warmer.Running(preloading))
            {
                coldReads=false;
                DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("debug","missions","board.warm.preloading","A board query arrived while its system's warm-up preloads; a board built now starts no cold read.",
                    new Dictionary<string,string?>{["system"]=preloading.ToString(System.Globalization.CultureInfo.InvariantCulture)});
            }
        }
        var ship=ShipListener(call);
        var replayable=call.Method is EdServerMissionBoardCodec.AcceptMethod or EdServerMissionBoardCodec.TransitionMethod;
        var key=replayable?Convert.ToHexString(SHA256.HashData([..BitConverter.GetBytes(call.PayloadBits),(byte)(call.Aligned?1:0),..call.Payload])):"";
        lock(gate)
        {
            if(replayable&&replays.FirstOrDefault(entry=>entry.Key==key) is {Replies:{} cached})return Copy(cached);
            NativeMissionReply[] replies;var changed=false;IReadOnlyList<(string Prefix,ulong System,uint State)>? nextTargets=null;string? nextInterceptor=null;
            NativeMissionBoard? published=null;
            var inboxChanged=false;
            IReadOnlyList<NativeScenarioFeeds.PoiMission>? nextPoi=null;uint poiUser=0;uint legalUser=0;
            try
            {
                if(!store.TryUpdate(StoreWait,state=>
                {
                    Attempting?.Invoke();
                    inboxChanged=false;
                    if(!(state.Accounts.TryGetValue(accountId,out var value)&&!value.Disabled&&value.NativeSave is not null))
                    {
                        // RPC78 is on the login path: without a commander it answers the empty variables map instead of rejecting the group.
                        if(call.Method!=NativeMissionServices.VariablesMethod)throw new InvalidDataException("A complete local commander is required for missions.");
                        using var empty=EdServerPersistentRecordMapMessageCodec.WriteReply(EdServerPersistentRecordMapMessageCodec.ReadRequest(call.Payload,call.PayloadBits),[]);
                        return [new NativeMissionReply(empty.PayloadBits,empty.CopyPayload())];
                    }
                    var account=value;
                    var navyNotice=NativeNavyNotification.Before(account,call.Method,rankPolicy,missionGate);
                    var before=Fingerprint(account);
                    // Wallet capture point (TerminalConcept CONCEPT.md 9.1): turn-in rewards, donations and mission fines of this RPC.
                    var walletMark=NativeWallet.Begin(account);NativeWallet.Origin(account,"mission.rpc"+call.Method.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    var activeBefore=account.NativeMissions.Active.ToList();var legalBefore=LegalRows(account);
                    var failedBefore=activeBefore.Where(NativeMissionFailureChain.Done).Select(mission=>mission.MissionId).ToHashSet();
                    // BGS effects the call queued go into this transaction (a throwing call discards the state; the queue is emptied either way).
                    List<EdServerMissionWire> wires;
                    try
                    {
                        wires=NativeMissionServices.Handle(account,call,world,clock(),random,missionGate,coinPolicy,rankPolicy,testPolicy,coldReads,Warmer);
                        inboxChanged=navyNotice?.Store(account,rankPolicy,clock())==true;
                    }
                    finally{Committing?.Invoke(state);}
                    // A mission item stops being one once its mission no longer needs it (handed over, handed in, abandoned, failed, gone).
                    if(call.Method==EdServerMissionBoardCodec.QueryMethod)published=account.NativeMissions.Board;
                    NativeOnFootLocker.Prune(account,"mission");
                    NativeWalletRoutes.Mission(account,walletMark,activeBefore,clock(),failedBefore);
                    nextTargets=Targets(account);nextInterceptor=InterceptorTag(account);nextPoi=NativeOnFootSalvageFamily.PoiJobs(account);poiUser=account.NativeUserId;
                    // A mission-failure fine the server now holds (NativeMissionFailureFine): the client re-reads its ship's legal rows on crimeUpdate.
                    legalUser=LegalRows(account)!=legalBefore?account.NativeUserId:0;
                    try{changed=Fingerprint(account)!=before;return wires.Select(wire=>new NativeMissionReply(wire.PayloadBits,wire.CopyPayload())).ToArray();}
                    finally{foreach(var wire in wires)wire.Dispose();}
                },out replies))throw new InvalidDataException("mission-store-busy");
                // Published only once the call committed.
                if(inboxChanged)NativeNavyNotification.Publish(InboxChannel());
                if(published is not null)Warmer?.Schedule(published);
                if(nextTargets is not null){targets=new(nextTargets,ship??targets.Ship);interceptorTarget=nextInterceptor;}
                // The crash-site jobs for the scenario channel's POI salvage script (NativeScenarioFeeds), once committed.
                if(nextPoi is not null)NativeScenarioFeeds.Shared.PublishPoi(poiUser,nextPoi);
                // EVIDENCE (client 334925, NativeJusticeClear): crimeUpdate arms the legal manager's commander/ship re-read, whose ship.legalStates carry the
                // rows the server holds. Live effect on the HUD: UNKNOWN (TERMINAL-API.md 16).
                if(legalUser!=0)NativeServerAdminMessages.Shared.Publish(legalUser,NativeJusticeClear.CrimeUpdate);
                Committed?.Invoke();
            }
            catch(InvalidDataException){throw;}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                throw new InvalidDataException("Mission call rejected: "+error.Message,error);
            }
            // Only a committed state change is replayed; a refusal or an unchanged progress reply is evaluated again on retransmit.
            if(replayable&&changed)
            {
                replays.AddFirst((key,Copy(replies)));
                while(replays.Count>ReplayEntries)replays.RemoveLast();
            }
            try
            {
                OfflineDiagnostics.Current?.Write("info","protocol.rpc","mission.call","Mission call completed.",
                    new Dictionary<string,string?>{["rpcMethod"]=call.Method.ToString(),["replies"]=replies.Length.ToString(),["stateChanged"]=changed.ToString(),
                        ["replyMethod"]=replies.Length>0&&replies[0].Payload.Length>0?replies[0].Payload[0].ToString():""});
            }
            catch(Exception error)when(error is not OutOfMemoryException){}
            return replies;
        }
    }
    private static string Fingerprint(AccountState account)=>System.Text.Json.JsonSerializer.Serialize(account.NativeMissions,Wire.Json)
        +"#"+account.Commander.Revision+"#"+System.Text.Json.JsonSerializer.Serialize(account.NativeReputation,Wire.Json)
        +"#"+account.NativeProfile.OnFoot?.ShipLocker.GetRawText()+"#"+account.NativeProfile.OnFoot?.Backpack?.GetRawText();
    /// <summary>The legal rows a mission call can change: the v1 bounty/fine rows and, for a 337337+ commander (NativeMissionFailureFine.RecordCrime2),
    /// the crime2 ledger's confirmed faction and Power rows.</summary>
    internal static string LegalRows(AccountState account)=>string.Join(";",account.NativeCombat.Bounties.Select(row=>row.FactionId+":"+row.Value+":"+row.Fines))
        +"|"+(account.NativeCrime2 is {} crime2
            ?string.Join(";",crime2.Factions.OrderBy(pair=>pair.Key).Select(pair=>"f"+pair.Key+":"+pair.Value.Fine+":"+pair.Value.Bounty))
                +"|"+string.Join(";",crime2.Powers.OrderBy(pair=>pair.Key).Select(pair=>"p"+pair.Key+":"+pair.Value.Fine+":"+pair.Value.Bounty))
            :"");
    private static NativeMissionReply[] Copy(NativeMissionReply[] replies)=>replies.Select(reply=>reply with{Payload=reply.Payload.ToArray()}).ToArray();
}

/// <summary>The live world facts for missions: pack systems (market services), pack faction tables and the launch docking authority.</summary>
internal sealed class OfflineMissionWorld(Func<ulong,SystemEconomy?> system,INativeFactionDirectory factions,LocalDockingAuthority docking,
    Func<ulong,EconomyMarket,bool>? renderable=null,Func<ulong,EconomyMarket,ulong?>? placedBodySite=null,Func<ulong,EconomyMarket,BodySite?>? surfaceSite=null):INativeMissionWorld
{
    public BodySite? SurfaceSite(ulong systemAddress,EconomyMarket market)=>surfaceSite?.Invoke(systemAddress,market);
    public bool Renderable(ulong systemAddress,EconomyMarket market)=>renderable?.Invoke(systemAddress,market)??true;
    public ulong? PlacedBodySite(ulong systemAddress,EconomyMarket market)=>placedBodySite?.Invoke(systemAddress,market);
    /// <summary>A placed settlement as the served document lists it (NativeStarsystemCatalog.ServedSettlement); null: none known.</summary>
    internal Func<ulong,ulong,ServedSettlement?>? ServedSettlementSource{get;init;}
    /// <summary>The uncut market source (Economy.SurfaceCut; the host's OfflineGameData.UncutMarket); null: none known.</summary>
    internal Func<ulong,ulong,EconomyMarket?>? UncutSource{get;init;}
    public EconomyMarket? UncutMarket(ulong systemAddress,ulong marketId)=>UncutSource?.Invoke(systemAddress,marketId);
    public ServedSettlement? ServedSettlement(ulong systemAddress,ulong marketId)=>ServedSettlementSource?.Invoke(systemAddress,marketId);
    /// <summary>Markets without a mission board (engineer workshops) or that cannot be used (a dark station look, NativeThargoidWorld.DarkStation); null: every market has one.</summary>
    internal Func<ulong,bool>? NoMissionBoard{get;init;}
    public bool MissionStation(ulong marketId)=>NoMissionBoard?.Invoke(marketId)!=true;
    /// <summary>The commander's own colony markets (system, market, faction; NativeMissionDestination.OwnColony); null: none.</summary>
    internal Func<ulong,ulong,string,bool>? OwnColonySource{get;init;}
    /// <summary>The war escalation's turn-in sink (EDO_TW_ESCALATION; null: off).</summary>
    internal Action<NativeMissionOffer>? TwTurnInSink{get;init;}
    public void TwTurnedIn(NativeMissionOffer offer)=>TwTurnInSink?.Invoke(offer);
    public bool OwnColony(ulong systemAddress,ulong marketId,string faction)=>OwnColonySource?.Invoke(systemAddress,marketId,faction)==true;
    public SystemEconomy? System(ulong systemAddress)=>system(systemAddress);
    public IReadOnlyList<StarsystemFaction>? Factions(ulong systemAddress)=>factions.Factions(systemAddress);
    public IReadOnlyCollection<ulong> DockingMarkets(ulong systemAddress)=>docking.Markets(systemAddress);
    /// <summary>BGS sink (NativeBgsServices.Queue); null: mission influence changes no faction.</summary>
    internal Action<ulong,ulong,double,bool,bool>? Influence{get;init;}
    /// <summary>The nearest populated pack systems (NativeMissionNeighbours, built in the background); null: no neighbour systems.</summary>
    internal NativeMissionNeighbours? NeighbourSource{get;init;}
    public IReadOnlyList<NativeMissionNeighbour> Neighbours(ulong systemAddress,(double X,double Y,double Z) coords,double radiusLy,int maximum)=>
        NeighbourSource?.Near(systemAddress,coords,radiusLy,maximum)??[];
    public (double X,double Y,double Z)? Coordinates(ulong systemAddress)=>NeighbourSource?.Coordinates(systemAddress);
    void INativeMissionWorld.Influence(ulong systemAddress,ulong faction,double influence,bool combat,bool failed)=>Influence?.Invoke(systemAddress,faction,influence,combat,failed);
    /// <summary>News hooks sink (NativeNewsHooks.Stage, EDO_NEWS_HOOKS); null: off, the event is dropped.</summary>
    internal Action<WorldEvent>? NewsSink{get;init;}
    void INativeMissionWorld.News(WorldEvent? item){if(item is not null)NewsSink?.Invoke(item);}
    /// <summary>The live impact sinks (server.json online.economy.liveImpact); null: off.</summary>
    internal Action<ulong,ulong,double,double>? ImpactSink{get;init;}
    internal Action<ulong,ulong,string,int>? ReliefSink{get;init;}
    bool INativeMissionWorld.LiveImpact=>ImpactSink is not null;
    void INativeMissionWorld.Impact(ulong systemAddress,ulong faction,double economyLevels,double securityLevels)=>ImpactSink?.Invoke(systemAddress,faction,economyLevels,securityLevels);
    void INativeMissionWorld.Relief(ulong systemAddress,ulong faction,string commodity,int units)=>ReliefSink?.Invoke(systemAddress,faction,commodity,units);
    /// <summary>The served tourist beacons (sightseeing stops); null: none.</summary>
    internal Func<IReadOnlyList<NativeTouristBeacon>>? TouristBeaconSource{get;init;}
    IReadOnlyList<NativeTouristBeacon> INativeMissionWorld.TouristBeacons()=>TouristBeaconSource?.Invoke()??[];
    /// <summary>A tourist beacon as the served starsystem document lists it (NativeStarsystemCatalog.ServedTouristBeacon); null: the
    /// <see cref="TouristBeaconSource"/> entry (no document builder).</summary>
    internal Func<ulong,ulong,NativeTouristBeacon?>? ServedTouristBeaconSource{get;init;}
    NativeTouristBeacon? INativeMissionWorld.ServedTouristBeacon(ulong system,ulong site)=>ServedTouristBeaconSource is {} served?served(system,site)
        :((INativeMissionWorld)this).TouristBeacons().FirstOrDefault(value=>value.System==system&&value.Site==site);
    /// <summary>The ru/en titles of a captured tourist beacon (NativeStarsystemCatalog.TouristTitle, the poi-labels.json sidecar); null: none.</summary>
    internal Func<ulong,ulong,string,(string Ru,string En)?>? TouristTitleSource{get;init;}
    (string Ru,string En)? INativeMissionWorld.TouristTitle(ulong system,ulong site,string source)=>TouristTitleSource?.Invoke(system,site,source);
    /// <summary>The space-sites megaships (megaship target candidates); null: none.</summary>
    internal Func<IReadOnlyList<NativeMegaship>>? MegashipSource{get;init;}
    /// <summary>A megaship as the served starsystem document lists it (NativeStarsystemCatalog.ServedMegaship); null: no megaship is served.</summary>
    internal Func<ulong,ulong,string?,NativeMegaship?>? ServedMegashipSource{get;init;}
    IReadOnlyList<NativeMegaship> INativeMissionWorld.Megaships()=>MegashipSource?.Invoke()??[];
    NativeMegaship? INativeMissionWorld.ServedMegaship(ulong system,ulong site,string? name)=>ServedMegashipSource?.Invoke(system,site,name);
    /// <summary>A market's gameplay level as the served starsystem document gives it (NativeStarsystemCatalog.SettlementLevel); null: none known.</summary>
    internal Func<ulong,ulong,string?>? SettlementLevelSource{get;init;}
    string? INativeMissionWorld.ServedSettlementLevel(ulong systemAddress,ulong market)=>SettlementLevelSource?.Invoke(systemAddress,market);
    /// <summary>The owner's Thargoid-war list (EDO_TW_WAR); null: none.</summary>
    internal NativeThargoidWar? War{get;init;}
    NativeThargoidWar INativeMissionWorld.ThargoidWar()=>War??NativeThargoidWar.None;
    /// <summary>The active war pairs of a served starsystem document (NativeStarsystemCatalog.Wars); null: none.</summary>
    internal Func<ulong,IReadOnlyList<(string Type,ulong First,ulong Second)>>? WarSource{get;init;}
    IReadOnlyList<(string Type,ulong First,ulong Second)> INativeMissionWorld.Wars(ulong systemAddress)=>WarSource?.Invoke(systemAddress)??[];
    /// <summary>The event director's missions (server.json online.director.missions); null: off.</summary>
    internal NativeDirectorMissions? DirectorMissionSource{get;init;}
    NativeDirectorMissions? INativeMissionWorld.DirectorMissions=>DirectorMissionSource;
    /// <summary>Commander interventions (EDO_INTERVENTION); null: off.</summary>
    internal NativeInterventionMissions? InterventionSource{get;init;}
    NativeInterventionMissions? INativeMissionWorld.Interventions=>InterventionSource;
    /// <summary>The live economy mission hooks (server.json online.economy.liveBoard); null: off.</summary>
    internal NativeLiveBoardOptions? LiveBoardOptions{get;init;}
    NativeLiveBoardOptions? INativeMissionWorld.LiveBoard=>LiveBoardOptions;
    /// <summary>The mission board logic (server.json online.missions.logic); Off by default.</summary>
    internal NativeMissionLogic MissionLogic{get;init;}
    NativeMissionLogic INativeMissionWorld.MissionLogic=>MissionLogic;
    /// <summary>The far-star and time-limit premiums (server.json online.missions.premiums); off by default.</summary>
    internal bool VanillaLike{get;init;}
    bool INativeMissionWorld.VanillaLike=>VanillaLike;
    /// <summary>The permit locks of the served catalogue for a commander (OfflineGameData.PermitLock); null: none.</summary>
    internal Func<AccountState,Func<ulong,bool>>? PermitSource{get;init;}
    Func<ulong,bool>? INativeMissionWorld.PermitLock(AccountState account)=>PermitSource?.Invoke(account);
    internal bool MissionPremiums{get;init;}
    bool INativeMissionWorld.MissionPremiums=>MissionPremiums;
    /// <summary>The smuggling scan evasion base chance (server.json online.missions.smuggleEvasion, NativeSmuggleEvasion); 0: off.</summary>
    internal int SmuggleEvasion{get;init;}
    int INativeMissionWorld.SmuggleEvasion=>SmuggleEvasion;
    /// <summary>The in-system share cap of the diversity shaper (server.json online.missions.inSystemShare, rule D12); 30 by default.</summary>
    internal int InSystemShare{get;init;}=NativeMissionDiversity.DefaultInSystemShare;
    int INativeMissionWorld.InSystemShare=>InSystemShare;
    /// <summary>Defended planetary scans (server.json online.missions.scanDefenders, docs/missions/SCAN-DEFENDERS.md); off by default.</summary>
    internal bool ScanDefenders{get;init;}
    bool INativeMissionWorld.ScanDefenders=>ScanDefenders;
    /// <summary>The passenger route network (server.json online.economy.passengerRoutes); null: off.</summary>
    internal NativePassengerRouteOptions? PassengerRouteOptions{get;init;}
    NativePassengerRouteOptions? INativeMissionWorld.PassengerRoutes=>PassengerRouteOptions;
    /// <summary>The long-distance expedition destinations (server.json online.economy.passengerLongRange); null: off.</summary>
    internal NativeLongRangeOptions? LongRangeOptions{get;init;}
    NativeLongRangeOptions? INativeMissionWorld.LongRange=>LongRangeOptions;
    /// <summary>Powerplay control of a system (activity merits); null: none.</summary>
    internal Func<ulong,NativePowerplayAssignments.Control?>? Powerplay{get;init;}
    /// <summary>Whether the served powers/list names a power; null: no pledge counts.</summary>
    internal Func<uint,bool>? PowerServed{get;init;}
    NativePowerplayAssignments.Control? INativeMissionWorld.PowerplayControl(ulong systemAddress)=>Powerplay?.Invoke(systemAddress);
    /// <summary>The mission context index of this world (MissionContextSource); null: none.</summary>
    internal Func<IMissionContextIndex?>? ContextSource{get;init;}
    IMissionContextIndex? INativeMissionWorld.ContextIndex=>ContextSource?.Invoke();
    /// <summary>Whether a document or pack-system read may parse a shard (the board budget's cold-read test); null: unknown (cold).</summary>
    internal Func<ulong,bool>? DocumentColdSource{get;init;}
    internal Func<ulong,bool>? TouristDocumentColdSource{get;init;}
    bool INativeMissionWorld.TouristDocumentCold(ulong systemAddress)=>(TouristDocumentColdSource??DocumentColdSource)?.Invoke(systemAddress)??true;
    internal Func<ulong,bool>? SystemColdSource{get;init;}
    bool INativeMissionWorld.DocumentCold(ulong systemAddress)=>DocumentColdSource?.Invoke(systemAddress)??true;
    bool INativeMissionWorld.SystemCold(ulong systemAddress)=>SystemColdSource?.Invoke(systemAddress)??true;
    bool INativeMissionWorld.ServesPower(uint powerId)=>PowerServed?.Invoke(powerId)==true;
}
