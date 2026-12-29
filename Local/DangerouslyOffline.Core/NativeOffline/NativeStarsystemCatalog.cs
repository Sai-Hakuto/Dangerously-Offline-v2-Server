using System.Text;
using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.Core.Galaxy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Starsystem documents for systems the save has no metadata for, and destination resolution for hyperspace.
/// Dispatched before NativeSystemData (and therefore before the terminal 501 path):
/// - the save's own metadata for the current system is always served by NativeSystemData (returns null);
/// - authored save metadata is persisted durably (bounded per-account file in the state directory, atomic
///   replace) before a jump drops it from the save, so the authored system is served again after jumping
///   back or after a restart. An absent file means no authored systems; a file that cannot be read or
///   parsed is never cached as empty and never overwritten: jumps that need it are rejected (409) until the
///   fault clears (transient) or the file is moved aside by hand (corrupt; the moved file is the backup);
/// - other addresses: bounded LRU of pack-built documents, else the offline economy pack
///   (directory from the constructor, else env EDO_ECONOMY_PACK; "" disables);
///   with no pack, an unreadable pack/shard, a listed-but-missing shard or an unavailable faction index/pins, returns null so the
///   existing 501/404 applies (fail closed); a system the pack authoritatively lacks (the pack only stores systems with markets) is
///   served a minimal document with no factions and no polities (LOCAL POLICY: no official reply for such a system is captured),
///   so a jump to any galaxy system commits;
/// - a pinned system (<see cref="NativePinnedStarsystems"/>, env EDO_PINNED_STARSYSTEMS) is served from its verified pinned document
///   instead of a pack build, and its faction table (factioninfo, reputation, vouchers, missions) is that document's table; every
///   pack-built document and the daily digest take the pinned official ids for factions homed in a pinned system (FACTION-COHERENCE.md).
/// A failed pack open is retried after <see cref="PackRetrySeconds"/> (same policy as the market routes).
/// Dispatch is serialized by OfflineGameData, so no locking is needed here.
/// </summary>
internal sealed class NativeStarsystemCatalog:INativeFactionDirectory
{
    internal const string PackVariable="EDO_ECONOMY_PACK";
    /// <summary>Built documents kept (LRU). 96, not 32 (2026-11-20): one mission board reads the documents of its destination systems (up to 8), the board
    /// system, up to 5 megaship systems and every sightseeing stop system in range (TEST, a Deciat-area station: about 35-47), in the same order in the
    /// warm-up and the board; a set larger than the cache swept in one order misses every time, so the warmed board rebuilt all of them.
    /// MEASURED (TEST and LIVE logs 2026-11-20, 503 starsystem replies): median 119 KB, p99 353 KB, largest 355 KB of JSON; held as a .NET string (2 bytes a
    /// char) plus the parsed tables, about 0.25 MB a typical document and 0.8 MB the largest, so 96 entries are about 25 MB typical, 75 MB worst case.</summary>
    internal const int BuiltCapacity=96,AuthoredCapacity=8;
    internal const long PackRetrySeconds=30;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private readonly string? directory;
    private readonly string? authoredPath;
    private readonly Dictionary<ulong,LinkedListNode<StarsystemDocument>> built=new();
    private readonly LinkedList<StarsystemDocument> order=new();
    private readonly Dictionary<ulong,StarsystemDocument> pinnedDocuments=new();
    private PinnedStarsystems? pinnedSource;
    private List<NativeSystemMetadata>? authored;
    private EconomyPack? pack;private EconomyReference? reference;
    private long nextOpenAttempt=long.MinValue;
    internal int BuiltCount=>built.Count;
    /// <summary>Whether the document of <paramref name="address"/> is built (or pinned): a read of it then parses no pack shard (it may still be rebuilt when
    /// its signatures changed, from parsed data). Memory only; callers hold the store, as for every catalog read.</summary>
    internal bool HasDocument(ulong address)=>built.ContainsKey(address&SystemMask)||Pinned.Current?.Find(address&SystemMask) is not null;
    internal int PackBuilds{get;private set;}
    internal int PackOpenAttempts{get;private set;}
    /// <summary>Wall clock (Unix seconds) of the served documents (cacheuntil, stamps, market windows). Settable so OfflineGameData.StarsystemClock
    /// can freeze it after construction; every reader goes through this property.</summary>
    internal Func<long> Clock{get;set;}=()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    /// <summary>War simulation overrides (<see cref="ConflictOverrides"/>, env EDO_CONFLICT_OVERRIDES) applied to pack systems before building;
    /// set before the first document is served.</summary>
    internal ConflictOverrides? Conflicts{get;set;}
    /// <summary>The background simulation (BGS.md): applied to pack systems before the conflict overrides; a cached document of an older
    /// BGS state version is rebuilt. Pinned documents never take it. Null: pack snapshot only.</summary>
    internal NativeBgsServices? Bgs{get;set;}
    /// <summary>The live state schedule (docs/ECONOMY-LIVE.md): applied after the BGS overlay and before the conflict overrides; a cached document
    /// built under another schedule signature is rebuilt. Null: off.</summary>
    internal NativeLiveStates? Live{get;set;}

    /// <param name="packDirectory">Economy pack root; null reads EDO_ECONOMY_PACK, "" disables.</param>
    /// <param name="stateDirectory">State directory holding the authored-metadata file; null keeps it in memory only (unit tests).</param>
    /// <param name="accountId">Account the authored-metadata file belongs to.</param>
    /// <param name="pinnedDirectory">Pinned starsystem documents; null reads EDO_PINNED_STARSYSTEMS, "" disables.</param>
    internal NativeStarsystemCatalog(string? packDirectory,string? stateDirectory=null,string? accountId=null,string? pinnedDirectory=null)
    {
        directory=packDirectory??Environment.GetEnvironmentVariable(PackVariable);
        Pinned=new(pinnedDirectory,()=>Clock());
        SpaceSites=new(()=>Clock());
        PoiLabels=new(()=>Clock());
        if(stateDirectory is not null&&accountId is not null)
            authoredPath=AuthoredPath(stateDirectory,accountId);
    }

    /// <summary>The host's pinned starsystem documents, shared with the daily digest so both use one faction-id map.</summary>
    internal NativePinnedStarsystems Pinned{get;}
    /// <summary>Captured space sites merged into pack-built documents (env EDO_SPACE_SITES, else the pack's space-sites.json; SPACE-SITES.md).
    /// Pinned originals are not merged; the separate serve-time label projection never mutates them.</summary>
    internal NativeSpaceSites SpaceSites{get;init;}
    private NativePoiLabels PoiLabels{get;}

    /// <summary>Per-account authored-metadata file inside the state directory.</summary>
    internal static string AuthoredPath(string stateDirectory,string accountId)
        =>Path.Combine(LocalPaths.Directory(stateDirectory),"starsystem-authored",Wire.Digest(accountId)[..32]+".json");

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path!="/2.0/elite/starsystem")return null;
        // Same request checks as NativeSystemData, so an invalid request is rejected identically.
        NativeProfileData.OwnCommander(account,query);NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
        if(!query.TryGetValue("systemAddr",out var text)||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var address))
            throw new NativeDataException(400,"Native system address required.");
        if(query.TryGetValue("cachedTimeStamp",out var cached)&&!ulong.TryParse(cached,NumberStyles.None,CultureInfo.InvariantCulture,out _))
            throw new NativeDataException(400,"Invalid native system cache timestamp.");
        var save=account.NativeSave;
        if(save?.SystemMetadata is {} metadata&&metadata.Address==address&&save.Profile.CurrentSystem==address)return null;
        // Read-only: an unreadable authored file is not cached and falls through to the pack/existing answer;
        // the next request reads it again.
        if(TryLoadAuthored(out var records)&&records.LastOrDefault(value=>value.Address==address) is {} record)return new(200,record.Serialize(address));
        if(Document(address) is not {} document)return null;
        // The settlement parent script reads the states this commander was served (NativeSettlementStates, ParentScavengerScript).
        NativeSettlementStates.Shared.Publish(account.NativeUserId,SettlementStates.Served(document.Json));
        if(SpaceZoneFlow.Enabled&&NativeContentBuild.LawAndDisorder(account))
            NativeScenarioFeeds.Shared.PublishZoneFactions(account.NativeUserId,address,document.FactionTable);
        var changed=Changed(document);
        // Pilot safety (docs/STATION-STATES.md): a dark station (Abandoned/Offline) is served normal to a commander at it, in this system with no
        // other open port, or without a readable save. The guarded copy's stamp lies one past the dark copy's final (personalized) stamp, so the
        // personal raise below cannot make the two copies equal. The cached document is never changed.
        if(NativeStationStateSafety.ForCommander(document,save,()=>DarkStamp(document,account,changed)) is not {} guarded)return null;
        document=guarded;
        var personalized=NativeBodySiteDiscovery.Personalize(document,account,changed);
        // Project verified pinned documents too, but never mutate the pinned/cached original.
        // Authored metadata returned above remains outside this captured-label path.
        PoiLabels.Refresh(Pack()?.Root);
        personalized=PoiLabels.Apply(personalized,address,query.GetValueOrDefault("language"),SpaceSites.Current?.Find(address),Pinned.Current?.Find(address) is not null);
        // EDO_TERRAIN_TEST: the test sites are listed as known in the reply only (the cached document keeps the empty list Personalize expects).
        personalized=TerrainTestPass.Reveal(personalized,TerrainTest,address);
        return new(200,personalized);
    }

    // A site revealed after the pack date can mask a newer profile stamp in Personalize's max().
    // Give generated engineer ports one stable refresh per catalogue. GET and push must agree
    // even when the catalogue evicts the system. Keep pinned and unmodified ports untouched.
    private long? engineerPortRefresh;
    private long Changed(StarsystemDocument document)
    {
        var changed=Changed(document.Address);
        if(!document.GeneratedEngineerPort)return changed;
        return Math.Max(changed,engineerPortRefresh??=Clock());
    }

    /// <summary>Unix seconds of a commander-visible change of a pack document's content outside its own stamp: an owned carrier placed there,
    /// or placements moved by a client-tree change in this process (<see cref="ClientTreeChanged"/>). 0 = none.</summary>
    private long Changed(ulong address)=>Math.Max(Math.Max(Math.Max(OwnedCarrierChange(address),ColonyChange(address)),
        Pinned.Current?.Find(address) is null?Math.Max(placementChanged.GetValueOrDefault(address),SettlementStateChange(address)):0),WarChange(address));
    /// <summary>The war escalation's last change of this system (EDO_TW_ESCALATION; docs/TW-WAR-BOARDS-SPEC.md section 15.6), pinned documents included: a front's
    /// stage change, also its end, moves the served stamp past the war copy a client holds. 0: none (the switch off: no stamp changes).</summary>
    private long WarChange(ulong address)=>Math.Max(WarStamp?.Invoke(address)??0,Scenarios?.Stamp(address,Clock())??0);
    internal ManualWorld? Scenarios{get;set;}

    /// <summary>A colonisation hub created in this system moves lastChanged to its creation (the owned-carrier rule), so a client holding the
    /// earlier document refetches it (docs/COLONISATION-PLAYABLE-SPEC.md 4.2). A pinned document never carries a hub. 0 = none.</summary>
    private long ColonyChange(ulong address)
    {
        if(Pinned.Current?.Find(address) is not null)return 0;
        // A hub or port whose market id moved band (NativeSaveRepair.ColonyMarkets) also moves the stamp, so the client drops a document with the old id.
        // A finished settlement's economy/board stamp (ColonyDepotSite.EconomyStamp) too: a copy with the older economy or services is refetched.
        var hub=ColonySites?.Invoke(address) is {Count:>0} hubs?hubs.Max(site=>Math.Max(Math.Max(site.Created,site.Moved),Math.Max(site.Stamp,site.EconomyStamp))):0;
        // A system whose ghost hub rows were ignored on load (docs/COLONISATION-PUBLISH-CRASH.md): the document served while they counted kept their
        // timestamps, which can lie past every colony stamp; the stamp moves to this host's start so a client holding that copy refetches it.
        if(ColonyGhostStamp?.Invoke(address) is {} ghost)hub=Math.Max(hub,ghost);
        if(ColonyPort?.Invoke(address) is not {} port)return hub;
        // The port's economies by its host body (ColonyPortSite.EconomyStamp): a copy with the older economies is refetched.
        var stamp=Math.Max(Math.Max(hub,port.EconomyStamp),Math.Max(port.Created,port.Moved));
        // The levels, population and links (online.economy.colonyLevels; 0 while off): a copy with older ones is refetched.
        stamp=Math.Max(stamp,port.LevelsStamp);
        // A port that shows a TEST livery (ColonyPortSite.LiveryStamp, the host's start) is always later than the same port without it, so the copy
        // without it is refetched.
        return port.LiveryStamp>0?Math.Max(stamp+1,port.LiveryStamp):stamp;
    }

    /// <summary>Stages systemDataChanged for <paramref name="system"/> (sent by <see cref="FlushAnnouncements"/> after the commit), e.g. after a
    /// colonisation hub appeared there.</summary>
    internal void AnnounceChanged(AccountState account,ulong system)
    {
        // The stamp moves to now (never backwards: a removed hub takes its creation stamp with it), so the client refetches.
        placementChanged[system]=Math.Max(Clock(),placementChanged.GetValueOrDefault(system));
        AnnounceReveals(account,[system]);
    }
    private readonly Dictionary<ulong,long> placementChanged=new();

    /// <summary>
    /// A journal upload changed the client body tree of these systems (GALAXY-STORE.md section 11): their built documents are dropped and rebuilt.
    /// When a rebuilt document places other surface sites, or a site on another body or pose (<see cref="StarsystemDocument.PlacementSignature"/>),
    /// than the copy built before (a body the client just confirmed, e.g. ApproachBody of
    /// Trus Madi while gliding), its served lastChanged moves to now (server clock; past every copy served before in this process) and the
    /// logged-in client is told (systemDataChanged with the lastChanged the next read serves, staged like the reveals: sent after the store
    /// transaction committed, <see cref="FlushAnnouncements"/>). Returns the systems announced.
    /// </summary>
    internal IReadOnlyCollection<ulong> ClientTreeChanged(AccountState account,IEnumerable<ulong> systems)
    {
        var moved=new List<ulong>();
        foreach(var system in systems.Distinct())
        {
            var before=built.TryGetValue(system,out var node)?node.Value.PlacementSignature:null;
            // The stamp a copy served before carried: the new one must lie past it even within the same second.
            var prior=before is not null?ServedLastChanged(account,system)??0:0;
            Invalidate(system);
            if(Pinned.Current?.Find(system) is not null||Document(system) is not {} after)continue;
            if(before is not null&&before==after.PlacementSignature)continue;
            if(before is null&&after.PlacedBodySites.Count==0)continue;
            placementChanged[system]=Math.Max(Clock(),prior+1);
            if(placementChanged.Count>BuiltCapacity*8)foreach(var stale in placementChanged.OrderBy(entry=>entry.Value).Take(placementChanged.Count-BuiltCapacity*8).Select(entry=>entry.Key).ToArray())
                placementChanged.Remove(stale);
            moved.Add(system);
        }
        AnnounceReveals(account,moved);
        return moved;
    }

    /// <summary>An owned carrier placed in this system moves lastChanged past its purchase, so a client holding the earlier document refreshes it.
    /// A pinned (verbatim official) document never carries it and stays byte-identical. 0 = none.</summary>
    private long OwnedCarrierChange(ulong address)
        =>Pinned.Current?.Find(address) is null&&OwnedCarrierSites?.Invoke(address) is {Count:>0} owned?owned.Max(site=>site.Placed??site.Arrival):0;

    /// <summary>The lastChanged the next GET starsystem serves this commander for a pack or pinned document (<see cref="NativeBodySiteDiscovery.Personalize"/>:
    /// max of the document's, the latest contributing reveal and the owned carrier's placement); null without such a document.
    /// A commander the pilot guard covers gets the guarded copy, one second past that (<see cref="NativeStationStateSafety.ForCommander"/>).</summary>
    internal long? ServedLastChanged(AccountState account,ulong address)
    {
        if(Document(address) is not {} document)return null;
        var dark=DarkStamp(document,account,Changed(document));
        return NativeStationStateSafety.NeedsGuard(document,account.NativeSave,out _)?dark+1:dark;
    }
    /// <summary>The lastChanged <see cref="NativeBodySiteDiscovery.Personalize"/> serves this commander for <paramref name="document"/> as it is.</summary>
    private static long DarkStamp(StarsystemDocument document,AccountState account,long changed)
    {
        var (_,revealed)=NativeBodySiteDiscovery.Known(document,account);
        return Math.Max(document.LastChanged,Math.Max(revealed,changed));
    }

    // ---------------------------------------------------------------- dark stations (no services, no docking)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,byte> servedDark=new();
    private readonly object pinnedDarkLock=new();
    private (PinnedStarsystems? Source,IReadOnlySet<ulong> Ids) pinnedDark=(null,new HashSet<ulong>());
    /// <summary>
    /// Whether a market shows, or may show, a dark state (Abandoned or Offline): any market a served document carried dark (ports and settlements,
    /// built or pinned), any market a pinned official document carries dark (read once per pinned set, served or not), or what the station-state
    /// world asks for by id. Such a market is never a mission destination (the host's no-mission-board check).
    /// </summary>
    internal bool DarkStation(ulong market)
    {
        if(servedDark.ContainsKey(market)||ThargoidWorld?.DarkStation(market)==true)return true;
        var pins=Pinned.Current;
        if(pins is null)return false;
        lock(pinnedDarkLock)
        {
            if(!ReferenceEquals(pinnedDark.Source,pins))
            {
                var ids=new HashSet<ulong>();
                foreach(var pinned in pins.Systems)ids.UnionWith(StarsystemWarPass.DarkIds(pinned.Json));
                pinnedDark=(pins,ids);
            }
            return pinnedDark.Ids.Contains(market);
        }
    }
    private StarsystemDocument NoteDark(StarsystemDocument document)
    {
        foreach(var market in document.UnusableMarkets)servedDark.TryAdd(market,0);
        return document;
    }

    /// <summary>
    /// Tells the logged-in client that a system's document changed for this commander (host: the push hub's systemDataChanged
    /// {"systemAddress":"&lt;decimal&gt;","lastChanged":n}; EVIDENCE handler 1C5FE70 re-requests a cached starsystem document whose lastChanged is
    /// older). Called after a reveal added known sites (beacon scan, FSS discovery scan, approach), with the lastChanged the next GET serves, so
    /// the client shows the sites without a relog. Returns whether a session took it. Null: nothing is announced (tests, no push channel).
    /// </summary>
    internal Func<ulong,long,bool>? Announce{get;set;}

    /// <summary>Stages the announcement of <paramref name="systems"/> with the lastChanged the next read serves (computed now, from the state
    /// this transaction commits). Sent by <see cref="FlushAnnouncements"/> after the store transaction returned, like the carrier pushes, so a
    /// failed commit never leaves a push for a rolled-back reveal; <see cref="DiscardAnnouncements"/> drops what a failed call staged.</summary>
    private void AnnounceReveals(AccountState account,IEnumerable<ulong> systems)
    {
        if(Announce is null)return;
        foreach(var system in systems)
            if(ServedLastChanged(account,system) is {} stamp){staged.RemoveAll(entry=>entry.System==system);staged.Add((system,stamp));}
    }
    private readonly List<(ulong System,long LastChanged)> staged=[];

    /// <summary>Drops announcements staged by a call whose store transaction did not commit (called before every dispatch).</summary>
    internal void DiscardAnnouncements()=>staged.Clear();

    /// <summary>Sends the staged announcements (<see cref="Announce"/>) once the store transaction returned; logs starsystem.reveal.announced
    /// per system.</summary>
    internal void FlushAnnouncements()
    {
        if(staged.Count==0)return;
        var queued=staged.ToArray();staged.Clear();
        if(Announce is not {} announce)return;
        foreach(var (system,stamp) in queued)
        {
            var delivered=announce(system,stamp);
            OfflineDiagnostics.Current?.Write(delivered?"info":"warning","data.authority","starsystem.reveal.announced",
                delivered?"Known surface sites changed; systemDataChanged pushed so the client re-reads the starsystem document."
                    :"Known surface sites changed; systemDataChanged not delivered (no logged-in comms session), the next starsystem read shows them.",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["lastChanged"]=stamp.ToString(CultureInfo.InvariantCulture),
                    ["delivered"]=delivered?"true":"false"});
        }
    }

    /// <summary>
    /// PUT survey/beacon/scan?systemAddr (official: empty body, always 200 {"result":"Success"}; the bodies are revealed by the PUT
    /// survey/trade/buy the client sends around it, NativeSurveyServices.TradeBuy).
    /// POLICY (maintainer): every placed surface site of the system's served document that is not secret becomes known
    /// (<see cref="NativeBodySiteDiscovery.SystemScanned"/>, <see cref="NativeKnownBodySitesLedger"/>), announced to the client when that changed
    /// them (<see cref="Announce"/>). The reply never changes.
    /// </summary>
    internal NativeDataReply? HandleBeaconScan(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path!=NativeBodySiteDiscovery.BeaconScan)return null;
        NativeProfileData.OwnCommander(account,query);NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);
        if(!query.TryGetValue("systemAddr",out var text)||!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var address)
            ||address==0||address>SystemMask)
            throw new NativeDataException(400,"Invalid native identifier: systemAddr");
        if(Document(address) is {Unpopulated:false} document&&NativeBodySiteDiscovery.SystemScanned(account,document,Clock()))
            AnnounceReveals(account,[address]);
        return NativeDataReply.Json(new{result="Success"});
    }

    /// <summary>
    /// The same reveals from the commander's journal upload (POLICY, maintainer): NavBeaconScan and FSSDiscoveryScan (the system scan, "honk") make
    /// every non-secret placed site of that system known (<see cref="NativeBodySiteDiscovery.SystemScanned"/>; the honk needs no nav beacon in
    /// the system); ApproachSettlement makes the approached settlement known (secret ones included: found by other means). Returns the systems
    /// whose known sites changed; each one is announced to the client (<see cref="Announce"/>). Unparseable lines are skipped; never throws for
    /// content. No route is called for the honk (live 2026-11-02 Wolf 397: only GET fss/signals and survey/info*), so the journal is its signal.
    /// Body events (Scan of any ScanType, FSSBodySignals, SAASignalsFound, SAAScanComplete, ApproachBody; POLICY, maintainer 2026-11-11) make the
    /// non-secret surface sites placed on that client body known (<see cref="NativeBodySiteDiscovery.BodiesScanned"/>); they are collected per
    /// system, so a beacon upload with dozens of detail scans resolves each document once. The host ingests the client tree first
    /// (<see cref="ClientTreeChanged"/>), so a scan that confirms a body places and reveals its sites in the same upload.
    /// </summary>
    internal IReadOnlyCollection<ulong> JournalReveals(AccountState account,ReadOnlySpan<byte> journal)
    {
        var changed=new HashSet<ulong>();
        if(journal.Length==0)return changed;
        Dictionary<ulong,HashSet<uint>>? scannedBodies=null;
        foreach(var line in Encoding.UTF8.GetString(journal).Split('\n'))
        {
            if(line.Length is 0 or >262144||!SystemEvents.Any(name=>line.Contains(name,StringComparison.Ordinal))&&!BodyEvents.Any(name=>line.Contains(name,StringComparison.Ordinal)))
                continue;
            try
            {
                using var parsed=JsonDocument.Parse(line,new JsonDocumentOptions{MaxDepth=16});
                var e=parsed.RootElement;
                if(e.ValueKind!=JsonValueKind.Object||!e.TryGetProperty("event",out var name)||name.ValueKind!=JsonValueKind.String
                    ||!e.TryGetProperty("SystemAddress",out var a)||!a.TryGetUInt64(out var address)||address is 0 or >SystemMask)continue;
                var kind=name.GetString();
                if(kind is "Scan" or "FSSBodySignals" or "SAASignalsFound" or "SAAScanComplete" or "ApproachBody")
                {
                    // Collected per system; resolved against the served document once, after every line was read.
                    if(e.TryGetProperty("BodyID",out var b)&&b.ValueKind==JsonValueKind.Number&&b.TryGetUInt32(out var body)&&body<=GalaxyJson.MaximumBodyId)
                    {
                        scannedBodies??=new();
                        if(!scannedBodies.TryGetValue(address,out var set))scannedBodies[address]=set=new();
                        set.Add(body);
                    }
                    continue;
                }
                if(Document(address) is not {Unpopulated:false} document)continue;
                var revealed=kind switch
                {
                    "NavBeaconScan" or "FSSDiscoveryScan"=>NativeBodySiteDiscovery.SystemScanned(account,document,Clock()),
                    "ApproachSettlement"=>e.TryGetProperty("MarketID",out var m)&&m.TryGetUInt64(out var market)&&NativeBodySiteDiscovery.Approached(account,document,market,Clock()),
                    _=>false,
                };
                if(revealed)changed.Add(address);
            }
            catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){}
        }
        if(scannedBodies is not null)
            foreach(var (address,bodies) in scannedBodies)
                if(Document(address) is {Unpopulated:false} document&&NativeBodySiteDiscovery.BodiesScanned(account,document,bodies,Clock()))changed.Add(address);
        AnnounceReveals(account,changed);
        return changed;
    }

    /// <summary>Journal events that reveal a whole system or one settlement (<see cref="JournalReveals"/>), as quoted names: a cheap line filter.</summary>
    private static readonly string[] SystemEvents=["\"NavBeaconScan\"","\"FSSDiscoveryScan\"","\"ApproachSettlement\""];
    /// <summary>Journal events that reveal the surface sites of one client body (<see cref="NativeBodySiteDiscovery.BodiesScanned"/>), quoted.</summary>
    private static readonly string[] BodyEvents=["\"Scan\"","\"FSSBodySignals\"","\"SAASignalsFound\"","\"SAAScanComplete\"","\"ApproachBody\""];

    internal const string FactionConflictsPath="/2.0/elite/starsystem/factionconflicts";

    /// <summary>
    /// GET starsystem/factionconflicts?cmdrId&amp;starsystemId (<see cref="FactionConflicts"/>): the conflicts of the system's served pack or
    /// pinned document, else the official empty reply (authored systems, no pack, no document). The system is starsystemId (official query;
    /// systemAddr/systemAddress accepted), else the commander's current system; like GET starsystem it may name any system.
    /// </summary>
    internal NativeDataReply? HandleFactionConflicts(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path!=FactionConflictsPath)return null;
        NativeProfileData.OwnCommander(account,query);NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
        if(account.NativeSave is not{} save)throw new NativeDataException(409,"A complete fresh local commander is required.");
        var address=save.Profile.CurrentSystem;
        foreach(var name in new[]{"starsystemId","systemAddr","systemAddress"})
        {
            if(!query.TryGetValue(name,out var text))continue;
            if(!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out address))throw new NativeDataException(400,"Invalid native identifier: "+name);
            break;
        }
        var authored=save.SystemMetadata is {} metadata&&metadata.Address==address&&save.Profile.CurrentSystem==address;
        var json=authored?null:Document(address)?.Json;
        return new(200,FactionConflicts.Reply(json));
    }

    /// <summary>
    /// The ground conflict zones (battlesites) of a system's served pack or pinned document, as GET starsystem/factionconflicts lists them;
    /// empty for the commander's authored current system, without a document or without an active war (GROUND-CONFLICT-ZONES.md).
    /// </summary>
    internal IReadOnlyList<FactionConflicts.Battlesite> Battlesites(AccountState account,ulong address)
    {
        var save=account.NativeSave;
        if(save is null||save.SystemMetadata is {} metadata&&metadata.Address==address&&save.Profile.CurrentSystem==address)return [];
        return FactionConflicts.Battlesites(Document(address)?.Json);
    }

    /// <summary>The arrival frame of <paramref name="market"/> in the served document of <paramref name="system"/> (long-range taxi surface destinations), else null.</summary>
    internal FactionConflicts.BattlesiteArrival? MarketArrival(ulong system,ulong market)
    {
        var json=Document(system)?.Json;
        if(json is null)return null;
        var key=system&SystemMask;
        // One parse per served document and system (a price list asks once per surface market, the login repair once per docked surface ship);
        // bounded, cleared when full; locked like SettlementLevel's levels (concurrent readers never see a torn entry).
        lock(arrivals)
        {
            if(!arrivals.TryGetValue(key,out var cached)||!ReferenceEquals(cached.Json,json))
            {
                if(arrivals.Count>=64)arrivals.Clear();
                arrivals[key]=cached=(json,FactionConflicts.MarketArrivals(json));
            }
            return cached.Map.TryGetValue(market,out var arrival)?arrival:null;
        }
    }
    private readonly Dictionary<ulong,(string Json,IReadOnlyDictionary<ulong,FactionConflicts.BattlesiteArrival> Map)> arrivals=[];
    /// <summary>The gameplay level (the client level id) the served document of <paramref name="system"/> gives <paramref name="market"/>, else null (no
    /// document, an orbital market, or none served). The skimmer massacre offers only where that level has skimmers (NativeMassacreSkimmerFamily); a
    /// captured system's verbatim members and pinned documents are read as served, not re-derived.</summary>
    internal string? SettlementLevel(ulong system,ulong market)
    {
        var json=Document(system)?.Json;
        if(json is null)return null;
        var key=system&SystemMask;
        // One parse per served document and system (a board asks once per settlement destination); bounded, cleared when full.
        lock(levels)
        {
            if(!levels.TryGetValue(key,out var cached)||!ReferenceEquals(cached.Json,json))
            {
                if(levels.Count>=64)levels.Clear();
                levels[key]=cached=(json,FactionConflicts.MarketStrings(json,"gameplay"));
            }
            return cached.Map.TryGetValue(market,out var level)?level:null;
        }
    }
    private readonly Dictionary<ulong,(string Json,IReadOnlyDictionary<ulong,string> Map)> levels=[];
    /// <summary>
    /// False when the client is served a document of this system that does not name the market at all (it never spawns that station); null when that is
    /// not known: no document or one without stations (a colonisation ship may stand in such a system unlisted), an authored
    /// record, or the system the save's own imported metadata answers for (<see cref="Handle"/>).
    /// </summary>
    internal bool? ServesMarket(AccountState account,ulong system,ulong market)
    {
        if(account.NativeSave?.SystemMetadata?.Address==system||IsAuthored(system)||Document(system) is not {Unpopulated:false,Markets:>0} document)return null;
        var id=market.ToString(CultureInfo.InvariantCulture);
        for(var at=document.Json.IndexOf(id,StringComparison.Ordinal);at>=0;at=document.Json.IndexOf(id,at+1,StringComparison.Ordinal))
            if((at==0||!char.IsAsciiDigit(document.Json[at-1]))&&(at+id.Length==document.Json.Length||!char.IsAsciiDigit(document.Json[at+id.Length])))return true;
        return false;
    }

    /// <summary>bodysiteId of a market served with body-site members in the system's document, else null (no placement, no document).</summary>
    internal ulong? PlacedBodySite(ulong system,ulong market)
    {
        return Document(system)?.SiteOf(market);
    }
    /// <summary>The ru/en titles of a captured tourist beacon for the mission texts (NativeMissionDisplay): the same poi-labels.json the starsystem GET
    /// projects, refreshed here too (a board can be built before any GET), exact system/site/gameplay/captured-name binding; null without one.</summary>
    internal (string Ru,string En)? TouristTitle(ulong system,ulong site,string source)
    {
        PoiLabels.Refresh(Pack()?.Root);
        return PoiLabels.TouristTitle(system,site,source);
    }
    /// <summary>The megaship (bodysiteprototype MegaShipBodySite) <paramref name="site"/> of <paramref name="system"/> exactly as the served document lists
    /// it (client-frame arrival body), else null: no document, or the space-sites pass withheld it (NativeMegashipFamily targets only served megaships).</summary>
    /// <summary>The tourist beacon <paramref name="site"/> as the served document of <paramref name="system"/> lists it, else null (sightseeing stops,
    /// NativeServedTouristBeacons).</summary>
    internal NativeTouristBeacon? ServedTouristBeacon(ulong system,ulong site)=>
        Document(system) is {} document?NativeServedTouristBeacons.Served(document.Json,system,"",site):null;
    internal NativeMegaship? ServedMegaship(ulong system,ulong site,string? name)=>Document(system) is {} document?NativeMegashipFamily.Served(document.Json,system,site,name):null;
    /// <summary>The active war/civil war pairs (type "war"/"civilwar", the two faction ids) the served document of <paramref name="system"/> lists in
    /// conflictDetails (<see cref="ConflictZones.ActivePairs"/>): the conflicts its conflict zones are served for. Empty without a document or an active
    /// conflict. The war massacre (NativeMassacreConflictFamily) offers only against the giver's opponent named here. Known gap (as the board's faction
    /// table, which reads the same document): the commander's authored current system is served from its authored metadata instead, so a pack war
    /// there is offered although the client gets no zones for it (<see cref="Battlesites"/> excludes that system; the mission world has no account).</summary>
    internal IReadOnlyList<(string Type,ulong First,ulong Second)> Wars(ulong system)=>
        Document(system) is {} document?ConflictZones.ActivePairs(document.Json).Select(war=>(war.Type,war.First,war.Second)).ToArray():[];

    /// <summary>
    /// Resolves the hyperspace destination before anything is committed. First durably persists the save's
    /// current authored metadata (the jump is about to drop it). Returns false when no starsystem document
    /// can be served for the destination. <paramref name="restore"/> is the authored metadata to put back
    /// into the save when the destination is an authored system, else null. An unreadable authored file
    /// rejects the jump with 409 before anything is written, so older authored systems are never discarded.
    /// </summary>
    internal bool ResolveDestination(AccountState account,ulong destination,bool packAllowed,out NativeSystemMetadata? restore)
    {
        restore=null;
        var save=account.NativeSave;
        if(save?.SystemMetadata is {} current&&current.Address==save.Profile.CurrentSystem)
        {
            if(current.Address==destination){restore=current;return true;}
            PersistAuthored(current);
        }
        if(RequireAuthored().LastOrDefault(value=>value.Address==destination) is {} record){restore=record;return true;}
        return packAllowed&&Document(destination) is not null;
    }

    /// <summary>Faction table of the pack-built document for a system (null without pack data, including the minimal document of a
    /// system with no stations). Authored save metadata carries no factions.</summary>
    public IReadOnlyList<StarsystemFaction>? Factions(ulong systemAddress)=>Document(systemAddress) is {Unpopulated:false} document?document.FactionTable:null;

    /// <summary>True while configured pins or the open pack's required faction index cannot be used (faction ids must not be minted).</summary>
    public bool FactionIdsUnavailable=>Pinned.Unavailable||Pack() is {} source&&IndexState(source)==FactionIndexStatus.Unavailable;

    /// <summary>Pinned systems whose document lists <paramref name="factionId"/> (official ids that do not encode their home).</summary>
    public IReadOnlyList<ulong> PinnedListings(ulong factionId)=>Pinned.Current?.ListingSystems(factionId)??[];

    /// <summary>The ready pack faction index when it carries an official overlay, with the usable pins; null otherwise (no migration then).</summary>
    internal (FactionIndex Index,PinnedStarsystems? Pins)? OfficialOverlay()
    {
        if(Pinned.Unavailable||Pack() is not {} source||IndexState(source)!=FactionIndexStatus.Ready)return null;
        return source.FactionIndex is {OfficialDigest.Length:>0} index?(index,Pinned.Current):null;
    }

    private string? reportedIndexProblem;
    private FactionIndexStatus IndexState(EconomyPack source)
    {
        var state=source.FactionIndexState;
        if(source.FactionIndexProblem is {} problem&&problem!=reportedIndexProblem)
        {
            reportedIndexProblem=problem;
            OfflineDiagnostics.Current?.Write(state==FactionIndexStatus.Unavailable?"error":"warning","data.authority","starsystem.factionindex",
                state==FactionIndexStatus.Unavailable
                    ?"Required faction index is unavailable; pack documents and faction ids are withheld (transient read failures are retried)."
                    :"Optional faction index could not be used; the per-system faction-id rule applies.",
                new Dictionary<string,string?>{["problem"]=problem});
        }
        return state;
    }

    private StarsystemDocument? Document(ulong address)
    {
        if(address==0||address>SystemMask)return null;
        // Configured pins that cannot be used withhold every document (pack ids would be minted without the pinned map).
        if(Pinned.Unavailable)return null;
        if(Pinned.Current is {} pins&&pins.Find(address) is {} pinned)return PinnedDocument(pins,pinned);
        var now=Clock();
        // A deployed, replaced or removed space-sites file changes built documents: drop them so they are rebuilt with the new set.
        if(SpaceSites.Refresh(Pack()?.Root)){built.Clear();order.Clear();huntSites.Clear();}
        if(built.TryGetValue(address,out var node))
        {
            if(node.Value.CacheUntil>now&&node.Value.BgsVersion==(Bgs?.Version(address)??0)&&node.Value.CarrierSignature==Signature(address)&&node.Value.LiveSignature==(Live?.Signature(address,now)??0)
               &&node.Value.WarSignature==WarChange(address)&&node.Value.PinSignature==PinSignature(Pins(address))
               &&node.Value.AnchorSignature==(Anchors?.Version(address)??0))
            {order.Remove(node);order.AddFirst(node);return node.Value;}
            Invalidate(address);
        }
        if(Pack() is not {} source)return null;
        SystemEconomy? system;
        try{system=source.GetSystem(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.pack.invalid","Economy pack shard is unreadable; no pack document served.",exception:error);
            return null;
        }
        // A required faction index that is unavailable withholds the document like a failed pack open (fallback ids would differ).
        var indexState=IndexState(source);
        if(indexState==FactionIndexStatus.Unavailable)return null;
        StarsystemDocument document;
        var policy=Pinned.Policy(indexState==FactionIndexStatus.Ready?source.FactionIndex:null);
        if(policy is null)return null;
        // A populated system the pack lists without markets (the community dumps know none of its stations; packs from economy-20261029c on
        // carry every daily-digest system): the galaxy store's stations, under the pack's own factions and population.
        system=WithStoreStations(system,Synthesized);
        var unpopulated=system is null;var synthesized=false;
        if(unpopulated)
        {
            // LOCAL POLICY (no official reply for a system without markets is captured): an authoritative pack absence is a
            // system with no stations, served as a minimal document (no factions, no polities, population 0, empty distances,
            // name = address digits). A damaged pack (listed shard file missing) withholds it like an unreadable shard.
            if(!source.AbsenceIsAuthoritative(address))
            {
                OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.pack.invalid","Economy pack shard listed in the manifest is missing; no document served.");
                return null;
            }
            // The galaxy store (GALAXY-STORE.md section 5): a system with station-pack factions is built as a populated document from the
            // station pack; otherwise the minimal document keeps the store's name and coordinates (no stations).
            system=Synthesized(address)??new SystemEconomy(address,"",[],null,[]);
            // An established colony (slice 2): the published port and its controlling faction replace the empty system.
            if(ColonyPort?.Invoke(address) is {} established&&system.Factions.Count==0)system=ColonyDepots.System(established,system);
            if(system.Factions.Count>0){unpopulated=false;synthesized=true;}
            else system=system with{Markets=[]};
        }
        // POLICY (NPC-CARRIERS.md "Deep space"): a system without stations still lists the carriers parked in it (owned or NPC shuttle carriers),
        // owned by the hidden FleetCarrier faction as in a populated document; it stays Unpopulated (no faction table, no beacon reveals).
        // INFERENCE: official deep-space carriers are listed in their system's document the same way (the client renders carriers from it).
        // The visiting-carrier signature is taken before the build, so an edge passing during it rebuilds at the next read instead of hiding.
        var signature=Signature(address);
        var anchorSignature=Anchors?.Version(address)??0;
        var lone=unpopulated?Content(source,address):null;
        if(lone is not null&&lone.Owned.Count==0&&lone.Carriers is not {Count:>0}&&lone.Colonies.Count==0)lone=null;
        if(!unpopulated&&Bgs is {} bgs)system=bgs.Apply(system!);
        // One now for the signature and the overlay, so the cached document is exactly the schedule of the tick it is keyed by.
        var liveSignature=Live?.Signature(address,now)??0;
        var warSignature=WarChange(address);
        if(!unpopulated&&Live is {} live)system=live.Apply(system!,now);
        if(!unpopulated&&Conflicts is {} conflicts)system=conflicts.Apply(system!);
        // A pirate colony's Pirate Attack after the overlays (online.economy.colonyPiracy; the live schedule drops a state it did not start). Unchanged otherwise.
        if(!unpopulated)system=ColonyDepots.WithColonyStates(system!);
        if(!unpopulated&&Scenarios is {} scenarios)system=scenarios.View(system!,now);
        // The settlements the commander's accepted missions hold keep the state they were offered with (SettlementStates, POLICY).
        var heldSettlements=Pins(address);
        if(!unpopulated&&heldSettlements.Count>0)system=system! with{SettlementPins=heldSettlements};
        var sites=unpopulated?null:BodySites(source,address);
        var content=unpopulated?null:Content(source,address);
        var spaceSites=SpaceSites.Current?.Find(address);
        try{document=StarsystemDocumentBuilder.Build(system!,reference!,now,source.BuiltUnix,policy,sites,content??lone,spaceSites,unpopulated?null:Workshops?.Invoke()) is var made&&unpopulated?made with{Unpopulated=true}:made;}
        catch(Exception error)when(error is InvalidDataException or ArgumentException or OverflowException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // A pack record the builder cannot turn into a valid document keeps the existing answer instead of a 400.
            OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.pack.unbuildable","Pack system could not be built into a starsystem document.",exception:error);
            // POLICY: a system synthesized from the galaxy store falls back to its minimal document (name, coordinates), so a jump there still
            // commits; before the store such a system was served the minimal document anyway.
            // A deep-space system whose carriers could not be built keeps its minimal document (the carriers are not listed).
            if(!synthesized&&lone is null)return null;
            try{document=StarsystemDocumentBuilder.Build(new SystemEconomy(address,system!.Name,[],null,[]){Coords=system.Coords},reference!,now,source.BuiltUnix,policy,null,null,spaceSites,null)
                with{Unpopulated=true};}
            catch(Exception again)when(again is InvalidDataException or ArgumentException or OverflowException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.pack.unbuildable","The minimal document could not be built either.",exception:again);
                return null;
            }
        }
        PackBuilds++;
        if(document.UnplacedSurfaceMarkets.Count>0)
            OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.bodysite.unplaced",
                "Surface markets have no known placement and are served without body sites (the client cannot render them).",
                new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture),
                    ["markets"]=string.Join(",",document.UnplacedSurfaceMarkets.Take(16).Select(id=>id.ToString(CultureInfo.InvariantCulture))),
                    ["count"]=document.UnplacedSurfaceMarkets.Count.ToString(CultureInfo.InvariantCulture)});
        if(document.InferredSurfaceMarkets.Count>0)
            OfflineDiagnostics.Current?.Write("info","data.authority","starsystem.bodysite.inferred",
                "Surface markets without public coordinates are served at the fallback point on their inferred body.",
                new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture),
                    ["markets"]=string.Join(",",document.InferredSurfaceMarkets.Take(16).Select(id=>id.ToString(CultureInfo.InvariantCulture))),
                    ["count"]=document.InferredSurfaceMarkets.Count.ToString(CultureInfo.InvariantCulture)});
        if(document.IdsBeyondDoublePrecision.Count>0)
            OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.pack.precision","Pack starsystem carries ids at or above 2^53 (kept exact).",
                new Dictionary<string,string?>{["count"]=document.IdsBeyondDoublePrecision.Count.ToString(CultureInfo.InvariantCulture)});
        document=document with{CarrierSignature=signature,LiveSignature=liveSignature,WarSignature=warSignature,PinSignature=PinSignature(heldSettlements),
            AnchorSignature=anchorSignature};
        // Station looks (EDO_TW_WORLD, EDO_STATION_STATE_TEST) and the safety scrub, both gated by the station model (the pack market type).
        var models=Models(system!);
        if(ThargoidWorld is {} world)document=world.Apply(document,system!.Name,now,models);
        if(StarsystemWarPass.Scrub(document,NativeStationStateSafety.Gate(address,models)) is not {} scrubbed)return null;
        document=NoteDark(scrubbed);
        // The war world's natural AX zones (EDO_TW_WORLD with a war file; docs/TW-WAR-BOARDS-SPEC.md section 7), then EDO_AX_ZONE_TEST (null: off): one AX zone
        // in the chosen system, after the conflict pass and the Thargoid world; it adds nothing where natural zones are served.
        if(ThargoidWorld?.AxZoneTiers(address,system!.Name) is {Count:>0} tiers)document=AxZoneTestPass.ApplyNatural(document,tiers,sites,now);
        if(AxZone is {} ax&&ax.Address==address)document=AxZoneTestPass.Apply(document,ax,sites,now);
        // EDO_TERRAIN_TEST (null: off): the owner's extra surface test sites of this system (testing_tools/terrain-test).
        document=TerrainTestPass.Apply(document,TerrainTest,now);
        NoteSettlementStates(document,system!,sites);
        built[address]=order.AddFirst(document);
        while(built.Count>BuiltCapacity)Invalidate(order.Last!.Value.Address);
        return document;
    }

    /// <summary>
    /// The pinned document as served (exact verified bytes) with its own faction table: ids, names, controller (minorfaction_id),
    /// influence, hidden, superpower (majorfaction_id) and active states come from the document; wildcard factions are listed hidden.
    /// </summary>
    /// <summary>The pack market type (station model) of each market id of a system, for the station-state safety gate.</summary>
    private static Func<ulong,string?> Models(SystemEconomy system)
    {
        var types=new Dictionary<ulong,string>();
        foreach(var market in system.Markets)types.TryAdd(market.MarketId,market.Type);
        return market=>types.TryGetValue(market,out var type)?type:null;
    }
    /// <summary>The pack's market types for a pinned system, read only when a market is asked (null when the pack has none or cannot be read).</summary>
    private Func<ulong,string?> PinnedModels(ulong address)
    {
        Func<ulong,string?>? read=null;
        return market=>
        {
            if(read is null)
            {
                try{read=Pack()?.GetSystem(address) is {} system?Models(system):_=>null;}
                catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){read=_=>null;}
            }
            return read(market);
        };
    }

    private StarsystemDocument? PinnedDocument(PinnedStarsystems pins,PinnedStarsystem pinned)
    {
        if(!ReferenceEquals(pinnedSource,pins)){pinnedDocuments.Clear();pinnedSource=pins;}
        var warSignature=WarChange(pinned.Address);
        if(pinnedDocuments.TryGetValue(pinned.Address,out var cached)&&cached.WarSignature==warSignature)return cached;
        string HomeName(PinnedFaction faction)=>faction.Home==pinned.Address?pinned.Name:pins.Find(faction.Home)?.Name??"";
        var table=pinned.Factions.Select(f=>new StarsystemFaction(f.Id,f.Name,f.Home,HomeName(f),f.Influence,f.Allegiance,f.Superpower,f.Hidden,f.Controller,f.States)
            {ListedSystem=pinned.Address,ListedSystemName=pinned.Name,Government=f.Government}).ToArray();
        // The official site ids of the pinned text (never synthetic), so known sites, the beacon rule and mission destinations name the served ids.
        var sites=NativeBodySiteDiscovery.OfficialSites(pinned.Json);
        var document=new StarsystemDocument(pinned.Address,pinned.Json,pinned.CacheUntil,pinned.Factions.Count(f=>!f.Wildcard),pinned.Polities,pinned.Markets,[],0)
            {FactionTable=table,PlacedBodySites=sites.Placed,SiteByMarket=sites.ByMarket,LastChanged=sites.LastChanged};
        // The pinned text names no station model: the pack's market types for the same system, else unknown (every dark value refused).
        var models=PinnedModels(pinned.Address);
        if(ThargoidWorld is {} world)document=world.Apply(document,pinned.Name,Clock(),models);
        // A dark value that cannot be checked is not served (fail closed; nothing is cached, so the next read tries again).
        if(StarsystemWarPass.Scrub(document,NativeStationStateSafety.Gate(pinned.Address,models)) is not {} scrubbed)return null;
        document=NoteDark(scrubbed);
        if(ThargoidWorld?.AxZoneTiers(pinned.Address,pinned.Name) is {Count:>0} tiers)
            document=AxZoneTestPass.ApplyNatural(document,tiers,Pack() is {} natural?BodySites(natural,pinned.Address):null,Clock());
        if(AxZone is {} ax&&ax.Address==pinned.Address)document=AxZoneTestPass.Apply(document,ax,Pack() is {} source?BodySites(source,pinned.Address):null,Clock());
        document=TerrainTestPass.Apply(document,TerrainTest,Clock());
        document=document with{WarSignature=warSignature};
        pinnedDocuments[pinned.Address]=document;
        return document;
    }

    /// <summary>The launcher never offers overrides for private authored systems. A confirmed
    /// missing file is a normal pack-only account. A read failure withholds scenario editing.</summary>
    internal bool IsAuthored(ulong system)=>!TryLoadAuthored(out var records)||records.Any(record=>record.Address==system);

    private List<NativeSystemMetadata> RequireAuthored()
        =>TryLoadAuthored(out var records)?records
            :throw new NativeDataException(409,"Authored system metadata could not be read; the jump is rejected and nothing is changed.");

    /// <summary>
    /// Loads (and caches) the authored records. Only a confirmed absent file yields an empty list; a failed
    /// read or invalid content returns false and leaves the cache unset, so the next call reads again and
    /// nothing is persisted over the file.
    /// </summary>
    private bool TryLoadAuthored(out List<NativeSystemMetadata> records)
    {
        if(authored is not null||authoredPath is null){records=authored??=[];return true;}
        records=[];
        byte[] bytes;
        // File.Exists reports false on access errors too, so absence is taken only from the open itself.
        try{bytes=File.ReadAllBytes(authoredPath);}
        catch(Exception error)when(error is FileNotFoundException or DirectoryNotFoundException){records=authored=[];return true;}
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.authored.unreadable",
                "Authored starsystem file could not be read; jumps are rejected until it is readable again.",exception:error);
            return false;
        }
        try
        {
            var values=JsonSerializer.Deserialize<NativeSystemMetadata[]>(bytes,Wire.Json);
            if(values is null||values.Any(value=>value is null))throw new InvalidDataException("Invalid authored starsystem file.");
            foreach(var value in values)value.Validate(value.Address);
            records=authored=values.TakeLast(AuthoredCapacity).ToList();
            return true;
        }
        catch(Exception error)when(error is JsonException or InvalidDataException or ArgumentException)
        {
            // Never repaired implicitly: moving the file aside (it is the backup) is the explicit recovery step.
            OfflineDiagnostics.Current?.Write("error","data.authority","starsystem.authored.corrupt",
                "Authored starsystem file is invalid; jumps are rejected until the file is moved aside by hand (the moved file is the backup).",
                new Dictionary<string,string?>{["path"]=authoredPath},exception:error);
            return false;
        }
    }

    /// <summary>Durably records authored metadata (bounded, newest last, atomic replace) before the save drops it.</summary>
    private void PersistAuthored(NativeSystemMetadata metadata)
    {
        var records=RequireAuthored();
        var existing=records.FindLastIndex(value=>value.Address==metadata.Address);
        if(existing>=0&&records[existing]==metadata)return;
        var next=records.Where(value=>value.Address!=metadata.Address).Append(metadata).TakeLast(AuthoredCapacity).ToList();
        if(authoredPath is not null)
        {
            var temporary=authoredPath+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(authoredPath)!);
                using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {file.Write(JsonSerializer.SerializeToUtf8Bytes(next.ToArray(),Wire.Json));file.Flush(flushToDisk:true);}
                File.Move(temporary,authoredPath,overwrite:true);
            }
            catch(Exception error)when(error is UnauthorizedAccessException or IOException)
            {
                OfflineDiagnostics.Current?.Write("error","data.authority","starsystem.authored.write","Authored starsystem metadata could not be persisted; the jump is rejected.",exception:error);
                throw new NativeDataException(409,"Authored system metadata could not be persisted before the jump.");
            }
            finally{if(File.Exists(temporary)){File.Delete(temporary);}}
        }
        authored=next;
    }

    /// <summary>The catalog's economy pack (opened lazily with the same retry backoff), shared with the daily digest so one faction index serves both.</summary>
    internal EconomyPack? OpenPack()=>Pack();
    /// <summary>The pack if it is already open, else null; never opens it (the open is not synchronized: callers outside the store transaction, such as
    /// the mission board warm-up preload, use only this).</summary>
    internal EconomyPack? OpenedPack=>Volatile.Read(ref pack);

    /// <summary>
    /// Public surface placements for one system: the body-site sidecar from env EDO_BODYSITES, else the pack's "bodysites" directory.
    /// A missing sidecar serves no placements; an invalid one is reported and retried after <see cref="PackRetrySeconds"/>.
    /// </summary>
    internal SystemBodySites? BodySites(EconomyPack source,ulong address)
    {
        var sidecar=Sidecar(source,address);
        if(Galaxy is not {} galaxy)return sidecar;
        try{return galaxy.Sites(address,sidecar);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.sites.invalid","Galaxy placements are unreadable; the sidecar's placements are served.",exception:error);
            return sidecar;
        }
    }

    /// <summary>The galaxy store (GalaxyStore: station-pack placements, body-pack main star, systems absent from the economy pack); set by the host. Null: none.</summary>
    internal GalaxyStore? Galaxy{get;set;}

    /// <summary>
    /// <paramref name="system"/> with the stations of <paramref name="store"/> (the galaxy store's synthesized system) when the pack lists it
    /// without markets, else unchanged. The pack's factions, controller, population and system fields stay: a station owned by a faction the pack
    /// does not list becomes the document's hidden faction, as for any pack market. Shared by the starsystem document and the market view, so
    /// both serve the same stations.
    /// </summary>
    internal static SystemEconomy? WithStoreStations(SystemEconomy? system,Func<ulong,SystemEconomy?>? store)
    {
        if(system is not {Markets.Count:0}||store is null)return system;
        return store(system.Address) is {Markets.Count:>0} stored?system with{Markets=stored.Markets}:system;
    }

    private SystemEconomy? Synthesized(ulong address)
    {
        try{return Galaxy?.Synthesize(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.system.invalid","Galaxy data of a system is unreadable; the minimal document is served.",exception:error);
            return null;
        }
    }

    /// <summary>The body-site sidecar's own entry for a system (no galaxy store layers); null without one.</summary>
    internal SystemBodySites? Sidecar(EconomyPack source,ulong address)
    {
        var now=Clock();
        if(bodySiteCatalog is null&&now>=nextBodySiteAttempt)
        {
            try
            {
                bodySiteCatalog=BodySiteCatalog.TryOpen(Environment.GetEnvironmentVariable(BodySiteCatalog.Variable) is {Length:>0} configured?configured
                    :Path.Combine(source.Root,BodySiteCatalog.DirectoryName));
                if(bodySiteCatalog is null)nextBodySiteAttempt=now+PackRetrySeconds;
            }
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
            {
                nextBodySiteAttempt=now+PackRetrySeconds;
                OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.bodysite.unavailable","Body-site sidecar could not be opened; retried after a backoff.",exception:error);
            }
        }
        try{return bodySiteCatalog?.Get(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or FormatException or OverflowException or KeyNotFoundException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.bodysite.invalid","Body-site shard is unreadable; no placements served.",exception:error);
            return null;
        }
    }
    private BodySiteCatalog? bodySiteCatalog;
    private long nextBodySiteAttempt=long.MinValue;

    /// <summary>
    /// Synthetic fleet carriers of a system (same set fleetcarrier/system serves); null when no synthetic carrier set is available, in which
    /// case the pack's carrier markets stay. Set by the host after the synthetic players are opened.
    /// </summary>
    internal Func<ulong,IReadOnlyList<SyntheticCarrierSite>?>? CarrierSites{get;set;}
    /// <summary>The current commander's owned carriers in a system (fleetcarrier/vendor/buy); set by the host. Empty or null: none.</summary>
    internal Func<ulong,IReadOnlyList<SyntheticCarrierSite>?>? OwnedCarrierSites{get;set;}
    /// <summary>The commander's colonisation hubs in a system (NativeColonisationServices.Sites, opt-in EDO_COLONISATION); set by the host. Null or
    /// empty: none.</summary>
    internal Func<ulong,IReadOnlyList<ColonyDepotSite>>? ColonySites{get;set;}
    /// <summary>The stamp of a system whose ghost colonisation rows were ignored on load (the host's start), else null.</summary>
    internal Func<ulong,long?>? ColonyGhostStamp{get;set;}
    /// <summary>The commander's established colony port in a system, if any (slice 2); set by the host. Null: none.</summary>
    internal Func<ulong,ColonyPortSite?>? ColonyPort{get;set;}
    /// <summary>The visiting carriers' signature of a system (NativeNpcCarriers.Signature over the served listings); set by the host. Null or 0: none.</summary>
    internal Func<ulong,long>? CarrierSignature{get;set;}
    /// <summary>EDO_TW_WORLD (null: off, the documents are untouched): writes the Thargoid war of a listed system into its document.</summary>
    internal NativeThargoidWorld? ThargoidWorld{get;set;}
    /// <summary>EDO_TW_ESCALATION (null: off): the escalation's stamp of a system (its last front change, 0: none); set by the host.</summary>
    internal Func<ulong,long>? WarStamp{get;set;}
    /// <summary>EDO_AX_ZONE_TEST (null: off, the documents are untouched): one Thargoid zone signal in the chosen system's document, built or pinned.</summary>
    internal AxZoneTestPass.Selection? AxZone{get;set;}
    /// <summary>EDO_TERRAIN_TEST (null: off, the documents are untouched): extra surface test sites in the file's keyed systems, built or pinned.</summary>
    internal TerrainTestPass.Selection? TerrainTest{get;set;}
    private long Signature(ulong address)=>CarrierSignature?.Invoke(address)??0;
    /// <summary>The settlement states the commander's accepted missions hold in a system (settlement market → the bgs_state word it was offered with;
    /// <see cref="SystemEconomy.SettlementPins"/>); set by the host. Null or empty: none.</summary>
    internal Func<ulong,IReadOnlyDictionary<ulong,string>?>? SettlementPins{get;set;}
    private IReadOnlyDictionary<ulong,string> Pins(ulong address)=>SettlementPins?.Invoke(address) is {Count:>0} pins?pins:EmptyPins;
    private static readonly IReadOnlyDictionary<ulong,string> EmptyPins=new Dictionary<ulong,string>();
    /// <summary>A stable signature of a pin set (0: none).</summary>
    internal static long PinSignature(IReadOnlyDictionary<ulong,string> pins)
    {
        if(pins.Count==0)return 0;
        var hash=0x5EED_0000_0000_0001UL;
        foreach(var (market,word) in pins.OrderBy(p=>p.Key))
        {
            hash=BodySiteFields.Mix(hash^market);
            foreach(var c in word)hash=BodySiteFields.Mix(hash^c);
        }
        return (long)(hash&0x7FFF_FFFF_FFFF_FFFFUL)|1;
    }
    /// <summary>Per system: the served settlement-state signature of the last document built (<see cref="SettlementStates.Signature"/>) and the time a
    /// rebuild changed it (in this process; bounded). A changed state (a pin taken or released, a state that started or ended) moves the served lastChanged
    /// past that time (<see cref="Changed"/>), so a client holding the earlier copy refetches it.</summary>
    private readonly Dictionary<ulong,(long Signature,long ChangedAt)> settlementStates=new();
    internal const int SettlementStateMemory=1024;
    // F10 reads alongside catalog updates. Publish immutable rows, never read the mutable LRU from F10.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,TerminalHuntSite[]> huntSites=new();
    internal IReadOnlyList<TerminalHuntSite>? HuntSites(ulong address)=>huntSites.GetValueOrDefault(address);
    private void NoteSettlementStates(StarsystemDocument document,SystemEconomy system,SystemBodySites? sites)
    {
        var served=SettlementStates.Served(document.Json);
        NativeSettlementStates.Shared.Publish(0,served);
        huntSites[document.Address]=TerminalHuntSite.From(system,sites,served);
        var signature=SettlementStates.Signature(document.Json);
        if(settlementStates.TryGetValue(document.Address,out var known))
        {
            if(known.Signature!=signature)settlementStates[document.Address]=(signature,Clock());
            return;
        }
        if(settlementStates.Count>=SettlementStateMemory)settlementStates.Clear();
        settlementStates[document.Address]=(signature,0);
    }
    private long SettlementStateChange(ulong address)=>settlementStates.TryGetValue(address,out var known)?known.ChangedAt:0;
    /// <summary>The on-foot settlement <paramref name="market"/> of <paramref name="system"/> as the served document lists it (its bodysiteId, bgs_state
    /// and scenarioCSMState), else null: no document, not a placed settlement.</summary>
    internal ServedSettlement? ServedSettlement(ulong system,ulong market)=>Document(system) is {} document&&SettlementStates.Served(document.Json).TryGetValue(market,out var served)
        ?served:null;
    /// <summary>Engineer workshops by market id (the staged engineer definitions, <see cref="EngineerWorkshops"/>); set by the host. Null: none.</summary>
    internal Func<IReadOnlyDictionary<ulong,EngineerWorkshop>?>? Workshops{get;set;}

    /// <summary>Drops the cached built document of <paramref name="address"/> (its content changed, e.g. a carrier was bought there).</summary>
    internal void Invalidate(ulong address)
    {
        if(built.Remove(address,out var node))order.Remove(node);
        huntSites.TryRemove(address,out _);
    }

    /// <summary>
    /// Post-generation content of one system (SYSTEM-CONTENT.md): the private starsystem overlay (env EDO_STARSYSTEM_OVERLAY, else the pack's
    /// "overlay" directory verified by the pack manifest) and the system's synthetic carriers. An invalid overlay is reported and retried after
    /// <see cref="PackRetrySeconds"/>; documents are then served with the code rules only.
    /// </summary>
    internal StarsystemContentSource Content(EconomyPack source,ulong address)
    {
        var now=Clock();
        if(!overlayOpened&&now>=nextOverlayAttempt)
        {
            try{overlay=StarsystemOverlay.TryOpen(source.Root,Environment.GetEnvironmentVariable(StarsystemOverlay.Variable));overlayOpened=true;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
            {
                nextOverlayAttempt=now+PackRetrySeconds;
                OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.overlay.unavailable","Starsystem overlay could not be opened; documents use the code rules only (retried after a backoff).",exception:error);
            }
        }
        return new(overlay,CarrierSites?.Invoke(address)){Owned=OwnedCarrierSites?.Invoke(address)??[],Colonies=ColonySites?.Invoke(address)??[],
            Ports=ColonyPort?.Invoke(address) is {} port?[port]:[],
            LearnedAnchors=Anchors is {} anchors?(system,site)=>anchors.Find(system,site) is {} a?(a.Body,a.X,a.Y,a.Z):null:null};
    }
    private StarsystemOverlay? overlay;private bool overlayOpened;
    /// <summary>F2: the learned settlement anchors served for placed settlements without a captured official arrival (host:
    /// <see cref="NativeSettlementAnchors.Shared"/>); a change rebuilds the system's cached document. Null: none.</summary>
    internal NativeSettlementAnchors? Anchors{get;set;}
    private long nextOverlayAttempt=long.MinValue;

    private EconomyPack? Pack()
    {
        if(pack is not null||string.IsNullOrWhiteSpace(directory))return pack;
        // A failed open is retried after a short backoff instead of being cached until restart.
        var now=Clock();
        if(now<nextOpenAttempt)return null;
        PackOpenAttempts++;
        try{var opened=EconomyPack.Open(directory,blackMarketEverywhere:EconomyPack.BlackMarketEverywhereFromEnvironment());opened.Clock=Clock;reference=new(opened.Commodities);pack=opened;}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            nextOpenAttempt=now+PackRetrySeconds;
            OfflineDiagnostics.Current?.Write("warning","data.authority","starsystem.pack.unavailable","Economy pack could not be opened; retried after a backoff.",exception:error);
        }
        return pack;
    }
}
