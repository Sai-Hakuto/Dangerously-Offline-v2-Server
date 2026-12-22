using System.Globalization;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core.Galaxy;

/// <summary>
/// "Our universe" (GALAXY-STORE.md): one read model of systems, bodies, stations, settlements, markets and factions for every server feature.
/// Layers per field, highest first (POLICY, section 3): official capture overlays (pinned documents and the captured starsystem overlay stay
/// verbatim in their own code; "official:*" overlay lines here) &gt; player discoveries (journal events, append-only workspace files plus the
/// packs' own overlays) &gt; community packs (body pack, station pack, economy pack, body-site sidecar; the deep pack below the body pack) &gt;
/// generated fallbacks. Packs are opened lazily from <see cref="Root"/> (body-pack/, station-pack/, deep-pack/; a missing or invalid pack is
/// "no data", retried after <see cref="RetrySeconds"/>); shards and deep-pack systems stay in byte-bounded LRUs. Thread-safe: one lock, held only around this store's own state and its
/// shard readers; the economy pack and the sidecar are called outside it. Missing or damaged data never throws: a damaged shard is "no data"
/// for its systems (reported once), an unreadable overlay is skipped (reported).
/// </summary>
public sealed class GalaxyStore:IBodyCatalog
{
    public const string Variable="EDO_GALAXY_PACK",DirectoryName="galaxy",DiscoveriesDirectory="galaxy-discoveries";
    /// <summary>Opt-in (exactly "1") former hand-authored gate for a client that still builds authored systems procedurally (non-Odyssey):
    /// see <see cref="GateAuthored"/>.</summary>
    public const string GateAuthoredVariable="EDO_CLIENTTREE_GATE_AUTHORED";
    public const string BodyPackFormat="edo-body-pack/1",BodyShardFormat="edo-body-pack-shard/1",StationPackFormat="edo-station-pack/1",StationShardFormat="edo-station-pack-shard/1";
    public const string DeepPackDirectory="deep-pack";
    public const long DefaultBodyBudget=96L<<20,DefaultStationBudget=32L<<20,DefaultDeepBudget=16L<<20,RetrySeconds=30;
    internal const double MaximumRadius=2e12;
    private sealed record BodySystem(string Name,GalaxyBody[] Bodies);
    private sealed record StationSystem(string Name,GalaxyStation[] Stations);
    private readonly object gate=new();
    private readonly GalaxyOverlay overlay=new();
    /// <summary>Systems whose journal-learned rows under a host colonisation id were ignored (<see cref="GalaxyOverlay.ColonyGhosts"/>).</summary>
    public bool IsColonyGhostSystem(ulong system){lock(gate){EnsureDiscoveries();return overlay.ColonyGhosts.Contains(system);}}
    private readonly long bodyBudget,stationBudget,deepBudget;
    // bodies: written under the gate, read lock-free (Volatile) by the replication path's cache peek (PostGenerationMap).
    private GalaxyPackShards<BodySystem>? bodies;private GalaxyPackShards<StationSystem>? stations;
    // deep: the deep tier (edo-body-deep/1), the lowest community body layer; never read by the replication path or the hand-authored index.
    private GalaxyDeepPack<BodySystem>? deep;
    private long nextBodyAttempt=long.MinValue,nextStationAttempt=long.MinValue,nextDeepAttempt=long.MinValue;
    private bool discoveriesRead;
    /// <summary>Directory holding body-pack/, station-pack/ and deep-pack/ (null: no packs, discoveries only).</summary>
    public string? Root{get;}
    /// <summary>Directory of the append-only discoveries files (null: discoveries are neither read nor written).</summary>
    public string? Discoveries{get;}
    public Func<long> Clock{get;init;}=()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    /// <summary>The economy pack consulted for names, coordinates, markets and factions (the starsystem catalog's handle); null: none.</summary>
    public Func<EconomyPack?>? Economy{get;set;}
    /// <summary>The body-site sidecar of a system (the catalog's handle); used to recognise echoed placements in ApproachSettlement. Null: none.</summary>
    public Func<ulong,SystemBodySites?>? Sidecar{get;set;}
    /// <summary>
    /// Opt-in former policy (GALAXY-STORE.md section 11, env <see cref="GateAuthoredVariable"/>=1): hand-authored systems are Withheld until the
    /// client tree is learned and Partial while it is incomplete, and RPC67 answers [] for them until then. Off by default (POLICY, maintainer,
    /// 2026-11-02): since v41 the client runs in Odyssey mode and renders the authored tree, so authored systems are placed 1:1 from the start and
    /// only a contradicting client tree remaps them (Mapped). Only for a client that builds authored systems procedurally.
    /// </summary>
    public bool GateAuthored{get;init;}
    /// <summary>
    /// Whether a system is served with a table key (the workspace store: <see cref="NativeSystemKeys.HasKey"/>, any source). Without
    /// <see cref="KeyStates"/> it also gives the key generation the discoveries lines are read and tagged under ("official" or "fallback"; tests,
    /// tools). Null: no system is keyed. It no longer decides the pack trust: <see cref="TreeProof"/>.
    /// </summary>
    public Func<ulong,bool>? OfficialKey{get;init;}
    /// <summary>
    /// The key each system is served with (the workspace store: <see cref="NativeSystemKeys.KeyState"/>): the generation new discoveries lines
    /// are tagged with when the host does not say (<see cref="KeyGeneration"/>) and the one lines are read under (GalaxyOverlay.KeyStates, raw:
    /// not masked by the gate). A "pack:&lt;hash&gt;" line is read only while the same key is served. Null: from <see cref="OfficialKey"/>.
    /// </summary>
    public Func<ulong,SystemKeyState>? KeyStates{get;init;}
    /// <summary>
    /// Whether the served key proves the client's body tree is the pack's (<see cref="ClientBodyMap.OfficialKey"/>; the workspace store:
    /// <see cref="NativeSystemKeys.HasOfficial"/>: a captured key, or a client-pack key while EDO_SYSTEM_KEYS_PACK_TRUSTED=1). Such a system trusts
    /// the pack placements from entry (Identity unless the client tree contradicts the dump). Not applied under <see cref="GateAuthored"/> (a
    /// client that builds authored systems procedurally does not render the authored tree whatever the key). Null: no system is (fail safe).
    /// </summary>
    public Func<ulong,bool>? TreeProof{get;init;}
    /// <summary>
    /// The fallback-key surface rule (<see cref="UnkeyedSurface.Variable"/>, spec 2026-11-28-edo-unkeyed-remap-design.md): for a system served with
    /// the fallback key (<see cref="KeyStateOf"/> generation "fallback") surface placements are hidden, or remapped onto the frozen client bodies
    /// (<see cref="UnkeyedSurfaceMode.Remap"/>). Null or <see cref="UnkeyedSurfaceMode.Off"/>: placements as before.
    /// </summary>
    public UnkeyedSurface? Unkeyed{get;init;}
    /// <summary>True when the fallback-key surface rule applies to <paramref name="system"/>.</summary>
    /// <summary>
    /// The fallback-key rule's served orbital stations of a system (host: the RPC67 answer, ClientTreePostGeneration.Stations): market -> the
    /// station's own frame index and orbit. With it, <see cref="Sites"/> of a system the rule covers names each orbital station by its OWN frame
    /// (<see cref="SystemBodySites.StationFrames"/>, radius <see cref="UnkeyedStations.CarrierRadius"/>), so carrier poses, resettoorbit, the carrier
    /// arrival "station" point and the taxi frame are near the station, and serves its orbit as distance (<see cref="SystemBodySites.OrbitalDistances"/>);
    /// an orbital market without a served entry has no parent (never the pack body, which the client tree does not have). Null: Orbital as before.
    /// </summary>
    public Func<ulong,IReadOnlyDictionary<ulong,UnkeyedStations.Served>>? UnkeyedStationOrbits{get;set;}
    /// <summary>
    /// EDO_UNKEYED_STATIONS=planet (<see cref="UnkeyedStationPlanets"/>, owner 2026-11-29): the frozen client-planet orbits of fallback-key
    /// stations. Null (the default, star): every station keeps the star orbit (<see cref="UnkeyedStations"/>), as before. Only with <see cref="Unkeyed"/>.
    /// </summary>
    public UnkeyedStationPlanets? UnkeyedPlanets{get;init;}
    /// <summary>The market ids of a system's generated RPC67 station entries (host: the generated override text; empty or null where no
    /// generated stations are served, e.g. a published colony port). With <see cref="UnkeyedPlanets"/> the freeze assigns these markets.</summary>
    public Func<ulong,IReadOnlyCollection<ulong>?>? UnkeyedStationMarkets{get;set;}
    /// <summary>The frozen client-planet record of a fallback-key system (<see cref="UnkeyedPlanets"/>); null without the switch, for a system the
    /// rule does not cover, or before the freeze. Memory only (the replication path: RPC67); the file is read at <see cref="Open"/>.</summary>
    public UnkeyedStationPlanets.View? UnkeyedStationPlanetsOf(ulong address)=>UnkeyedPlanets is {} planets&&UnkeyedApplies(address)?planets.Find(address):null;
    /// <summary>False while the freeze file of <see cref="UnkeyedPlanets"/> is unread (a transient read failure at <see cref="Open"/>, retried there
    /// and by every <see cref="FreezeUnkeyedStations"/>); true without the switch.</summary>
    public bool UnkeyedStationPlanetsReady=>UnkeyedPlanets?.Loaded??true;

    /// <summary>
    /// Freezes the client-planet orbits of a fallback-key system's stations (<see cref="UnkeyedStationPlanets.Freeze"/>) when the kept mapping is a
    /// learned client tree proven complete by a body count (Mapped, not provisional, <see cref="ClientBodyMap.CountComplete"/>: the surface
    /// remap's proof) and the generated text lists markets the record does not hold yet. Off the replication path only (journal upload, start,
    /// starsystem document). Returns true when the record changed (the system's documents must be rebuilt). Never throws for data faults.
    /// </summary>
    public bool FreezeUnkeyedStations(ulong address)
    {
        if(UnkeyedPlanets is not {} planets||UnkeyedStationMarkets is not {} source||!UnkeyedApplies(address))return false;
        // A file still unread after a transient failure at start: read again here (off the replication path).
        if(!planets.Loaded)planets.Preload(attempts:1);
        if(cachedMaps.GetValueOrDefault(address) is not {State:ClientTreeState.Mapped,Provisional:false,ClientMax:not null,CountComplete:true} map)return false;
        IReadOnlyCollection<ulong>? markets;
        try{markets=source(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return false;}
        if(markets is not {Count:>0})return false;
        var known=planets.Find(address);
        if(known is not null&&markets.All(known.Stations.ContainsKey))return false;
        // The planet set is taken once, from the first proven tree; later markets fill its free slots (UnkeyedStationPlanets.Freeze).
        var candidates=known is null?UnkeyedStationPlanets.Candidates(map.ClientScans):[];
        return planets.Freeze(address,map.Fingerprint,Clock(),candidates,markets) is not null;
    }

    /// <summary>Runs <see cref="FreezeUnkeyedStations"/> for every system with a kept mapping (host start, after <see cref="UnkeyedStationMarkets"/>
    /// is bound; <see cref="Warm"/> computed the mappings). Returns the systems frozen now.</summary>
    public int FreezeLearnedUnkeyedStations()
    {
        if(UnkeyedPlanets is null||UnkeyedStationMarkets is null)return 0;
        var count=0;
        foreach(var system in cachedMaps.Keys.Order().ToArray())if(FreezeUnkeyedStations(system))count++;
        return count;
    }
    public bool UnkeyedApplies(ulong system)=>Unkeyed is {Mode:not UnkeyedSurfaceMode.Off}&&KeyStateOf(system).Generation==GalaxyOverlay.FallbackGeneration;
    /// <summary>The served key state of <paramref name="system"/> (<see cref="KeyStates"/>, else <see cref="OfficialKey"/>).</summary>
    public SystemKeyState KeyStateOf(ulong system)
        =>KeyStates?.Invoke(system)??(OfficialKey?.Invoke(system)==true?SystemKeyState.Official:SystemKeyState.Fallback);

    public GalaxyStore(string? root,string? discoveries,long bodyBudget=DefaultBodyBudget,long stationBudget=DefaultStationBudget,long deepBudget=DefaultDeepBudget)
    {
        Root=string.IsNullOrWhiteSpace(root)?null:Path.GetFullPath(root);Discoveries=string.IsNullOrWhiteSpace(discoveries)?null:Path.GetFullPath(discoveries);
        if(bodyBudget<1||stationBudget<1||deepBudget<1)throw new ArgumentOutOfRangeException(nameof(bodyBudget));
        this.bodyBudget=bodyBudget;this.stationBudget=stationBudget;this.deepBudget=deepBudget;
        overlay.KeyStates=KeyStateOf;
    }

    /// <summary>
    /// The store of a workspace: env <see cref="Variable"/> names the pack directory (body-pack/, station-pack/, deep-pack/) or "off" (no store: every
    /// consumer behaves as before the galaxy store); unset or empty = {workspace}/native-resources/galaxy. Discoveries: {workspace}/galaxy-discoveries.
    /// </summary>
    public static GalaxyStore? FromEnvironment(string workspace)=>Open(workspace,Environment.GetEnvironmentVariable(Variable));
    public static GalaxyStore? Open(string workspace,string? setting)
    {
        if(setting?.Trim().ToLowerInvariant() is "off" or "0" or "false")return null;
        var full=Path.GetFullPath(workspace);var discoveries=Path.Combine(full,DiscoveriesDirectory);
        var unkeyed=UnkeyedSurface.Parse(Environment.GetEnvironmentVariable(UnkeyedSurface.Variable));
        // EDO_UNKEYED_STATIONS (default star): only together with the fallback-key surface rule; the file is read now, never first on RPC67.
        var planets=unkeyed!=UnkeyedSurfaceMode.Off&&UnkeyedStationPlanets.Parse(Environment.GetEnvironmentVariable(UnkeyedStationPlanets.Variable))==UnkeyedStationsMode.Planet
            ?new UnkeyedStationPlanets(discoveries):null;
        planets?.Preload();
        return new(setting is {Length:>0}?setting.Trim():Path.Combine(full,"native-resources",DirectoryName),discoveries)
            {GateAuthored=Environment.GetEnvironmentVariable(GateAuthoredVariable)=="1",OfficialKey=NativeSystemKeys.HasKey,KeyStates=NativeSystemKeys.KeyState,TreeProof=NativeSystemKeys.HasOfficial,
             Unkeyed=unkeyed==UnkeyedSurfaceMode.Off?null:new UnkeyedSurface(unkeyed,discoveries),UnkeyedPlanets=planets};
    }

    // ---------------------------------------------------------------- API

    /// <summary>
    /// Everything known about a system, or null when no layer knows it. Name: economy pack &gt; player FSDJump/Location &gt; body/station pack and
    /// overlay StarSystem. Coordinates: economy pack &gt; StarPos.
    /// </summary>
    public GalaxySystem? GetSystem(ulong address)
    {
        if(address is 0 or >GalaxyJson.SystemMask)return null;
        var economy=EconomySystem(address);var cut=CutOf(address);
        lock(gate)
        {
            var bodyName=MergedBodies(address).Name;var list=ClientFrameBodies(address);var (stationName,stationList)=MergedStations(address);
            var known=overlay.Systems.GetValueOrDefault(address);
            var name=economy?.Name is {Length:>0} e?e:known.Name is {Length:>0} n?n:bodyName.Length>0?bodyName:stationName.Length>0?stationName:overlay.Names.GetValueOrDefault(address)??"";
            var coords=economy?.Coords??known.Coords;
            if(name.Length==0&&coords is null&&list.Count==0&&stationList.Count==0&&economy is null)return null;
            return new(address,name,coords,list,CutStations(address,stationList,cut));
        }
    }
    /// <summary>
    /// The name and coordinates a client journal reported for a system (FSDJump/Location StarSystem and StarPos, the discoveries overlay; the name also
    /// from a scan or dock line), or nulls. In memory only: no pack shard is read, so per-request validators and name lookups may call it (unlike
    /// <see cref="GetSystem"/>, which merges the body and station layers). Real coordinates only: a system no journal reported has none.
    /// </summary>
    public (string? Name,(double X,double Y,double Z)? Coords) ReportedSystem(ulong address)
    {
        if(address is 0 or >GalaxyJson.SystemMask)return (null,null);
        lock(gate)
        {
            EnsureDiscoveries();
            var known=overlay.Systems.GetValueOrDefault(address);
            var name=known.Name is {Length:>0} n?n:overlay.Names.GetValueOrDefault(address) is {Length:>0} other?other:null;
            return (name,known.Coords);
        }
    }
    /// <summary>The system's bodies by client index (sorted by BodyID): all layers merged while the client's tree agrees with the dump, the client's
    /// own tree when it does not (GALAXY-STORE.md section 11); empty when none is known.</summary>
    public IReadOnlyList<GalaxyBody> GetBodies(ulong address){lock(gate)return ClientFrameBodies(address);}
    /// <summary>The system's bodies in the dump frame (body pack, pack overlay, official lines; the client's journal lines excluded).</summary>
    public IReadOnlyList<GalaxyBody> GetDumpBodies(ulong address){lock(gate)return DumpBodies(address);}
    public GalaxyBody? GetBody(ulong address,uint bodyId)=>GetBodies(address).FirstOrDefault(body=>body.BodyId==bodyId);
    /// <summary>The system's stations (all layers merged, sorted by MarketID; fleet carriers included when a layer lists them).</summary>
    public IReadOnlyList<GalaxyStation> GetStations(ulong address){var cut=CutOf(address);lock(gate)return CutStations(address,MergedStations(address).Stations,cut);}
    /// <summary>
    /// The surface cut (<see cref="SurfaceCut"/>, EDO_SURFACE_KEEP): in a cut system the stations the rule cuts (<see cref="SurfaceCut.CutsMarket"/> over the
    /// uncut market: the raw pack market when the pack lists it, else the station as a market; one classifier with the pack view) are left out of every
    /// station list this store hands out (<see cref="GetSystem"/>, <see cref="GetStations"/>, <see cref="GetSettlements"/>, <see cref="Synthesize"/>). The merged
    /// layers themselves (body naming, the client-tree map, the unkeyed remap's sources) stay whole. Off, or another system: the list itself.
    /// </summary>
    private static IReadOnlyList<GalaxyStation> CutStations(ulong address,IReadOnlyList<GalaxyStation> stations,(SurfaceCut Rule,SystemEconomy? Raw)? cut)
    {
        if(stations.Count==0||cut is not var (rule,raw))return stations;
        var gone=stations.Where(station=>!station.Carrier&&station.MarketId!=0&&rule.CutsMarket(address,raw?.Market(station.MarketId)??Market(station)))
            .Select(station=>station.MarketId).ToHashSet();
        return gone.Count==0?stations:stations.Where(station=>!gone.Contains(station.MarketId)).ToArray();
    }
    /// <summary>The rule and the system's raw pack entry when the surface cut applies to <paramref name="address"/>; null otherwise. Read outside the gate.</summary>
    private (SurfaceCut Rule,SystemEconomy? Raw)? CutOf(ulong address)=>SurfaceCut.Current is {} cut&&cut.Cuts(address)?(cut,RawEconomy(address)):null;
    private SystemEconomy? RawEconomy(ulong address)
    {
        try{return Economy?.Invoke()?.GetRawSystem(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }
    /// <summary>
    /// A market as the uncut sources list it (the surface cut's classification input): the raw pack market, else the merged station as a market, else a
    /// body-site sidecar surface site (a settlement); null when no source knows it. Login relocation and the mission rule ask this.
    /// </summary>
    public EconomyMarket? UncutMarket(ulong address,ulong market)
    {
        if(RawEconomy(address)?.Market(market) is {} raw)return raw;
        GalaxyStation? station;lock(gate)station=MergedStations(address).Stations.FirstOrDefault(value=>value.MarketId==market);
        if(station is not null)return Market(station);
        SystemBodySites? sidecar=null;
        try{sidecar=Sidecar?.Invoke(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        return sidecar?.Sites.ContainsKey(market)==true||sidecar?.Pending.ContainsKey(market)==true?SidecarSettlement(market):null;
    }
    /// <summary>
    /// For a market only the players' own journals name (the workspace discoveries; every Docked line adds one): whether it is a surface station. Null
    /// when the economy pack, the station pack with its overlay, an official:* line or the body-site sidecar knows it too, or nobody does.
    /// </summary>
    public bool? JournalOnlySurface(ulong address,ulong market)
    {
        if(RawEconomy(address)?.Market(market) is not null)return null;
        GalaxyStation? station;
        lock(gate)
        {
            if(MergedStations(address,journals:false).Stations.Any(value=>value.MarketId==market))return null;
            station=MergedStations(address).Stations.FirstOrDefault(value=>value.MarketId==market);
        }
        if(station is null)return null;
        var sidecar=Sidecar?.Invoke(address);
        return sidecar?.Sites.ContainsKey(market)==true||sidecar?.Pending.ContainsKey(market)==true||sidecar?.Orbital.ContainsKey(market)==true?null:IsSurface(station);
    }
    /// <summary>A sidecar surface site no other source lists: its market as a settlement (the sidecar holds surface markets only).</summary>
    private static EconomyMarket SidecarSettlement(ulong market)=>new(market,"","Settlement",0,[],new Dictionary<string,double>(),"","",[],[]);
    /// <summary>
    /// The surface cut over the served placements (<see cref="Sites"/>): in a cut system every placement whose uncut market the rule cuts (the same
    /// classifier as the pack view, so a kept market such as a planetary construction depot keeps its placement) leaves Sites, Pending and their market
    /// sets; orbital parents stay. Off, or another system: the placements themselves.
    /// </summary>
    private SystemBodySites? CutSites(ulong address,SystemBodySites? sites)
    {
        if(sites is null||sites.Sites.Count+sites.Pending.Count==0||CutOf(address) is not var (rule,raw))return sites;
        Dictionary<ulong,GalaxyStation> stations;
        lock(gate)stations=MergedStations(address).Stations.GroupBy(station=>station.MarketId).ToDictionary(group=>group.Key,group=>group.First());
        EconomyMarket Uncut(ulong market)=>raw?.Market(market)??(stations.TryGetValue(market,out var station)?Market(station):SidecarSettlement(market));
        var gone=sites.Sites.Keys.Concat(sites.Pending.Keys).Where(market=>!(stations.TryGetValue(market,out var station)&&station.Carrier)&&rule.CutsMarket(address,Uncut(market))).ToHashSet();
        if(gone.Count==0)return sites;
        return sites with
        {
            Sites=sites.Sites.Where(pair=>!gone.Contains(pair.Key)).ToDictionary(),Pending=sites.Pending.Where(pair=>!gone.Contains(pair.Key)).ToDictionary(),
            OtherBodyMarkets=sites.OtherBodyMarkets.Where(market=>!gone.Contains(market)).ToHashSet(),UnkeyedHeld=sites.UnkeyedHeld.Where(market=>!gone.Contains(market)).ToHashSet(),
        };
    }
    /// <summary>The systems where the client reported at least one station body index (<see cref="ClientTreeFacts.Stations"/>): the candidate systems
    /// of the alarm-mode rescue (docs/ALARM-MODE.md section 4), whose stations can have a known own frame (<see cref="StationFrameBody"/>).</summary>
    public IReadOnlyList<ulong> SystemsWithStationFrames(){lock(gate){EnsureDiscoveries();return overlay.Facts.Where(pair=>pair.Value.Stations.Count>0).Select(pair=>pair.Key).OrderBy(key=>key).ToArray();}}
    /// <summary>
    /// An orbital station's OWN body index in the client's frame (GAL-27), the frame a ship docked there is in (taxi end point, shipyard transfer):
    /// the index the client reported for the station's name with BodyType Station (journal Location/SupercruiseExit, client-tree "body" lines of
    /// the current epoch and key generation, <see cref="ClientTreeFacts.Stations"/>). EVIDENCE: Garay Terminal 60 (parent 15), Shifnalport 54.
    /// Null (the caller falls back to the parent body) when the market is unknown, a fleet carrier or a surface station (its frame is its planet),
    /// has no name, no station index carries its name, two indices carry it, or a scanned or named natural body holds that index (a body wins,
    /// as in <see cref="ClientBodyMap"/>). The name match is trimmed and case-insensitive (OnboardingStations rule).
    /// </summary>
    public uint? StationFrameBody(ulong address,ulong market)
    {
        if(market==0)return null;
        GalaxyStation? station;IReadOnlyList<GalaxyStation> all;
        lock(gate){all=MergedStations(address).Stations.ToArray();station=all.FirstOrDefault(s=>s.MarketId==market);}
        if(station is null||station.Carrier||IsSurface(station))return null;
        var name=station.StationName is {Length:>0} named?named:EconomySystem(address)?.Market(market)?.Name;
        if(string.IsNullOrWhiteSpace(name))return null;
        // Two markets of the system with this name: a client-reported index cannot be told apart, so the parent fallback serves (review).
        if(all.Count(other=>!other.Carrier&&other.MarketId!=market&&string.Equals(other.StationName?.Trim(),name.Trim(),StringComparison.OrdinalIgnoreCase))>0)return null;
        lock(gate)
        {
            var facts=overlay.FactsOf(address);
            uint? found=null;
            foreach(var (id,label) in facts.Stations)
            {
                if(!string.Equals(label.Trim(),name.Trim(),StringComparison.OrdinalIgnoreCase))continue;
                if(found is not null)return null;
                found=id;
            }
            if(found is not {} index||facts.Named.ContainsKey(index)||overlay.ClientBodies(address).Any(body=>body.BodyId==index))return null;
            return index;
        }
    }
    /// <summary>Surface stations (ports, outposts, settlements, depots) that name their body: the candidates for a surface placement.</summary>
    public IReadOnlyList<GalaxyStation> GetSettlements(ulong address)=>GetStations(address).Where(station=>!station.Carrier&&station.BodyId is not null&&IsSurface(station)).ToArray();
    /// <summary>The market: the economy pack's when it lists the system, else the station-pack market of <see cref="Synthesize"/> (no commodities).</summary>
    public EconomyMarket? GetMarket(ulong address,ulong marketId)=>(EconomySystem(address)??Synthesize(address))?.Market(marketId);
    /// <summary>Minor factions: the economy pack's when it lists the system, else those derived from station factions by <see cref="Synthesize"/>.</summary>
    public IReadOnlyList<EconomyFaction> GetFactions(ulong address)=>(EconomySystem(address)??Synthesize(address))?.Factions??[];

    /// <summary>IBodyCatalog for carrier poses: kind, radius and distance of a body of any system the store knows (null: unknown).</summary>
    public BodyCatalogEntry? Find(ulong system,uint body)
        =>GetBody(system,body) is {} found?new BodyCatalogEntry(found.Kind,found.Radius is >0 and <=MaximumRadius?found.Radius:null,found.DistanceFromArrivalLS):null;

    /// <summary>The discovery switch (<see cref="GalaxyDiscovery.Variable"/>; the host sets it from the environment): who discovered the bodies the
    /// store knows only from the community packs. Default <see cref="GalaxyDiscoveryMode.Fresh"/>.</summary>
    public GalaxyDiscoveryMode Discovery{get;set;}=GalaxyDiscoveryMode.Fresh;

    /// <summary>
    /// Exploration physics of a body the commander has not scanned; null when unknown or when a star/planet lacks its class or mass. Never written
    /// into the commander's ledger (the commander's own journal Scan, with the flags the client showed, always wins there). POLICY
    /// (<see cref="Discovery"/>): <see cref="NativeBodyPhysics.WasDiscovered"/> and WasMapped are true (no first-discovery or first-mapping bonus)
    /// in Known mode, for a body some player of this server or an official line reported (a workspace or official overlay slot), and for every body
    /// of a settled system (<see cref="GalaxyDiscovery.Settled"/>); in Fresh mode a body known only from the community packs (body pack, deep pack,
    /// the packs' own overlay lines) of any other system is undiscovered and unmapped.
    /// </summary>
    /// <summary>The last system's client-frame bodies (caller holds the gate): a sale values every body of a system in a row, and each lookup would rebuild the list.</summary>
    private IReadOnlyList<GalaxyBody> FrameBodiesOnce(ulong system)
    {
        if(lastFrame is {} kept&&kept.System==system)return kept.Bodies;
        var bodies=ClientFrameBodies(system);lastFrame=(system,bodies);return bodies;
    }
    private (ulong System,IReadOnlyList<GalaxyBody> Bodies)? lastFrame;
    public NativeBodyPhysics? Physics(ulong bodyAddress)
    {
        var system=bodyAddress&GalaxyJson.SystemMask;var index=(uint)(bodyAddress>>55);
        var fresh=Discovery==GalaxyDiscoveryMode.Fresh;
        var economy=fresh?EconomySystem(system):null;
        GalaxyBody? body;bool known;
        lock(gate)
        {
            body=FrameBodiesOnce(system).FirstOrDefault(item=>item.BodyId==index);
            if(body is null)return null;
            known=!fresh||Reported(system,index)||GalaxyDiscovery.Settled(economy,MergedStations(system).Stations);
        }
        var radius=body.Radius is >0 and <=MaximumRadius?body.Radius:null;
        var distance=body.DistanceFromArrivalLS is >=0 and <=NativeExplorationLedger.MaximumDistanceLs?body.DistanceFromArrivalLS:null;
        return body.Kind switch
        {
            NativeBodyKind.Star when body.StarType is {Length:>0} type&&body.StellarMass is {} mass=>new()
                {BodyAddress=bodyAddress,Kind=NativeBodyKind.Star,Class=type,Mass=mass,Arrival=distance==0,Radius=radius,DistanceLs=distance,WasDiscovered=known,WasMapped=known},
            NativeBodyKind.Planet when body.PlanetClass is {Length:>0} planet&&body.MassEM is {} earth=>new()
                {BodyAddress=bodyAddress,Kind=NativeBodyKind.Planet,Class=planet,Mass=earth,Terraformable=body.TerraformState=="Terraformable",Radius=radius,DistanceLs=distance,
                 WasDiscovered=known,WasMapped=known},
            NativeBodyKind.Other when body.BodyType is "BeltCluster" or "Barycentre"=>new(){BodyAddress=bodyAddress,Kind=NativeBodyKind.Other,WasDiscovered=known,WasMapped=known},
            _=>null,
        };
    }

    /// <summary>True when the system counts as settled for the discovery switch (<see cref="GalaxyDiscovery.Settled"/>: economy pack population or a
    /// non-carrier market, or a non-carrier station in the station layers).</summary>
    public bool Settled(ulong address)
    {
        if(address is 0 or >GalaxyJson.SystemMask)return false;
        var economy=EconomySystem(address);
        if(GalaxyDiscovery.Settled(economy,[]))return true;
        lock(gate)return GalaxyDiscovery.Settled(null,MergedStations(address).Stations);
    }

    /// <summary>A player of this server (workspace journal line) or an official line reported the body: not community-only (caller holds the gate).
    /// Slot 0 is the pack's own overlay (journals appended on the data box: community data like the shards).</summary>
    private bool Reported(ulong system,uint body)
        =>overlay.Bodies.GetValueOrDefault(system)?.GetValueOrDefault(body) is {} slots&&slots.Skip(1).Any(slot=>slot is not null);

    /// <summary>
    /// The system's body facts for documents, carriers, markers and mission destinations: the body-site sidecar merged with the store
    /// (one function for every consumer, so a market the document places is also the one NativeSystemPoi reports renderable). Surface placement:
    /// player ApproachSettlement &gt; sidecar s &gt; station-pack Latitude/Longitude &gt; sidecar u &gt; station-pack BodyID only (the POLICY fallback
    /// point); a placement needs a radius (sidecar radius of that body, else the body pack's); none = not placed. Orbital parents: sidecar o &gt;
    /// station-pack BodyID with a known radius. Main star: sidecar m &gt; the body-pack star at 0 ls. A placement the store added or replaced is
    /// <see cref="BodySite.Refined"/> (the document's lastChanged moves past a copy cached with the sidecar's view). Returns the sidecar itself
    /// when the store adds nothing, and null when neither knows anything.
    /// </summary>
    public SystemBodySites? Sites(ulong address,SystemBodySites? sidecar)
    {
        // Memoised per system (development: every mission destination, hub and offer asks Renderable, which used to re-merge under the
        // gate each time): valid while the discoveries overlay is unchanged (overlayVersion, bumped on every applied journal line and on the first
        // read of the discoveries) and for the same sidecar object (the sidecar's shard cache hands out one object per system).
        // The fallback-key surface store's version too (a freeze, an assignment or an occupancy change).
        var version=Volatile.Read(ref overlayVersion);var unkeyedVersion=(Unkeyed?.Version??0)+(UnkeyedPlanets?.Version??0);
        if(sitesMemo.TryGetValue(address,out var hit)&&hit.Version==version&&hit.Unkeyed==unkeyedVersion&&ReferenceEquals(hit.Sidecar,sidecar))return hit.Result;
        var result=CutSites(address,SitesCore(address,sidecar));Interlocked.Increment(ref sitesMerges);
        if(sitesMemo.Count>=MaximumSitesMemo)sitesMemo.Clear();
        // A cold station orbit (no star facts yet) is not kept: the next read serves the warm one.
        if(result?.UnkeyedStationsCold!=true)sitesMemo[address]=(version,unkeyedVersion,sidecar,result);
        return result;
    }
    private const int MaximumSitesMemo=2048;
    private long sitesMerges;
    /// <summary>Diagnostics and tests: placement merges actually computed (memo misses).</summary>
    internal long SitesMerges=>Interlocked.Read(ref sitesMerges);
    private long overlayVersion;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,(long Version,long Unkeyed,SystemBodySites? Sidecar,SystemBodySites? Result)> sitesMemo=new();
    private SystemBodySites? SitesCore(ulong address,SystemBodySites? sidecar)
    {
        IReadOnlyList<GalaxyBody> list;IReadOnlyList<GalaxyStation> stationList;ClientBodyMap map;IReadOnlyList<GalaxyBody> clientList;int epoch;
        Dictionary<ulong,(uint,string?)>? packBodies=null;IReadOnlyList<GalaxyStation>? dumpStations=null;
        var unkeyed=UnkeyedApplies(address);
        lock(gate)
        {
            list=DumpBodies(address);stationList=MergedStations(address).Stations;map=MapOf(address,list,sidecar,stationList);
            Remember(map);
            clientList=overlay.ClientBodies(address);epoch=overlay.Epochs.GetValueOrDefault(address);
            // The pack's own (dump-frame) body of each station: a journal approach patches BodyId into the client frame (MergedStations).
            if(map.State is not (ClientTreeState.Unknown or ClientTreeState.Identity)&&stationList.Any(station=>station.ClientEpoch is not null))
                foreach(var station in Shard(StationPack(),address)?.Stations??[])
                    if(station.BodyId is {} packBody)(packBodies??=new())[station.MarketId]=(packBody,station.BodyName);
            // The fallback-key surface rule reads the dump frame only: a station a player's approach patched (client index) counts with its pack entry.
            if(unkeyed)
            {
                var pack=stationList.Any(station=>station.ClientEpoch is not null)
                    ?(Shard(StationPack(),address)?.Stations??[]).GroupBy(station=>station.MarketId).ToDictionary(g=>g.Key,g=>g.First()):null;
                dumpStations=stationList.Select(station=>station.ClientEpoch is null?station:pack?.GetValueOrDefault(station.MarketId)).OfType<GalaxyStation>().ToArray();
            }
        }
        var clientFrame=new HashSet<ulong>();
        var oneToOne=map.State is ClientTreeState.Unknown or ClientTreeState.Identity;
        // The client body a dump body is served on as its own (identity or name) in a remapped tree: an echo confirms a placement only there
        // (1:1 trees serve every placement on its own index, unchanged).
        bool OwnBody(uint dumpBody,string? dumpName,uint clientBody)
            =>map.Resolve(dumpBody,BodyPurpose.Surface,null,dumpName) is {ClientId:{} id,Rule:"name" or "identity"}&&id==clientBody;
        var merged=list.Count==0&&stationList.Count==0?sidecar:Merge(address,sidecar,list,stationList,clientList,epoch,oneToOne,clientFrame,map.SystemName,
            oneToOne?null:OwnBody,packBodies);
        var served=Remap(map,merged,clientFrame,stationList);
        return unkeyed?UnkeyedSites(Unkeyed!,address,map,sidecar,list,dumpStations!,clientList,served):served;
    }

    /// <summary>
    /// The fallback-key surface rule (<see cref="Unkeyed"/>, spec 2026-11-28-edo-unkeyed-remap-design.md section 5) over the served placements of a
    /// system the client generates from the fallback key: orbital parents, main star and rings stay as <paramref name="served"/> has them; every
    /// surface placement is taken from the dump frame (sidecar and station pack; a player's approach under the fallback tree names the body our own
    /// 1:1 placement put it on, not evidence) and is hidden (<see cref="SystemBodySites.Pending"/>, never made known by a system scan), except
    /// (a) in <see cref="UnkeyedSurfaceMode.Remap"/> a market with a frozen assignment: served on that client body with the client's radius and
    /// name, and (b) a market a commander was docked at when it was last served (occupied): it keeps that placement, so the docked ship's station is
    /// still spawned - its frozen assignment when it has one (also in <see cref="UnkeyedSurfaceMode.Hide"/>, after a switch from remap), else its
    /// previous 1:1 placement. <paramref name="dumpStations"/>: the stations in the dump frame (a client-patched entry replaced by its pack entry). POLICY (owner 2026-11-28): unlike the Herfang rule (other-body-withheld; superseded for keyed systems by the owner 2026-12-04, ClientBodyMap.Keyed), a site is moved to another body on
    /// purpose, more than 100 km from any other and at most 12 per body (EVIDENCE R6/R9 2026-11-28: our own records stand correctly then).
    /// </summary>
    private SystemBodySites? UnkeyedSites(UnkeyedSurface rule,ulong address,ClientBodyMap map,SystemBodySites? sidecar,IReadOnlyList<GalaxyBody> list,
        IReadOnlyList<GalaxyStation> dumpStations,IReadOnlyList<GalaxyBody> clientList,SystemBodySites? served)
    {
        if(served is null)return null;
        var dump=(list.Count==0&&dumpStations.Count==0?sidecar:Merge(address,sidecar,list,dumpStations,[],0,true,new HashSet<ulong>(),map.SystemName))?.Sites
            ??new Dictionary<ulong,BodySite>();
        UnkeyedSurface.SystemView? view;
        if(rule.Mode==UnkeyedSurfaceMode.Remap)
        {
            var bodies=list.GroupBy(b=>b.BodyId).ToDictionary(g=>g.Key,g=>g.First());
            var stationTypes=dumpStations.GroupBy(s=>s.MarketId).ToDictionary(g=>g.Key,g=>
                g.First().TypeDisplay is {Length:>0} display?display:DisplayType(g.First().StationType));
            var economyTypes=RawEconomy(address)?.Markets.GroupBy(m=>m.MarketId).ToDictionary(g=>g.Key,g=>g.First().Type);
            var sources=dump.Select(pair=>new UnkeyedSurfaceRemap.Source(pair.Key,pair.Value,bodies.GetValueOrDefault(pair.Value.BodyId)?.PlanetClass,
                bodies.GetValueOrDefault(pair.Value.BodyId)?.SurfaceGravity)
                {Priority=UnkeyedSurfaceRemap.PriorityFor(stationTypes.GetValueOrDefault(pair.Key),economyTypes?.GetValueOrDefault(pair.Key))}).ToArray();
            // Frozen for good: only on a count-proven tree (FSSAllBodiesFound before the last Scan lines would freeze a partial set).
            view=rule.Remap(address,map.CountComplete,map.Fingerprint,Clock(),UnkeyedCandidates(clientList),sources);
        }
        else view=rule.Find(address);
        var frozen=rule.Mode==UnkeyedSurfaceMode.Remap&&view is {Frozen:>0};
        var clientBodies=view?.Bodies.ToDictionary(b=>b.Id);
        var sites=new Dictionary<ulong,BodySite>();var hidden=new Dictionary<ulong,BodySite>();var held=new HashSet<ulong>();
        foreach(var (market,site) in dump)
        {
            var occupied=view?.Occupied.Contains(market)==true;
            if((frozen||occupied)&&view is {Frozen:>0}&&view.Sites.TryGetValue(market,out var assigned)&&clientBodies!.TryGetValue(assigned.Body,out var body))
            {
                sites[market]=new BodySite(body.Id,body.Name,body.Radius,assigned.Latitude,assigned.Longitude)
                    {Refined=true,Secret=site.Secret,Distance=body.Distance is {} at&&double.IsFinite(at)&&at>=0?at:null};
                // Served by the remap itself only in remap mode; under hide it stands only for the docked commander (no mission target).
                if(!frozen)held.Add(market);
                continue;
            }
            if(occupied){sites[market]=site;held.Add(market);continue;}
            hidden[market]=site;
        }
        var signature=string.Join("|",rule.Mode,view?.Frozen??0,sites.Count,hidden.Count);
        if(!unkeyedLogged.TryGetValue(address,out var last)||last!=signature)
        {
            unkeyedLogged[address]=signature;
            OfflineDiagnostics.Current?.Write("info","data.authority","galaxy.unkeyed.applied",
                "A fallback-key system: its surface placements follow the unkeyed surface rule (hidden, or on frozen client bodies).",
                new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture),["mode"]=rule.Mode.ToString(),["frozen"]=frozen.ToString(),
                    ["served"]=sites.Count.ToString(CultureInfo.InvariantCulture),["hidden"]=hidden.Count.ToString(CultureInfo.InvariantCulture),
                    ["occupied"]=(view?.Occupied.Count(dump.ContainsKey)??0).ToString(CultureInfo.InvariantCulture),["complete"]=map.Complete.ToString(),["label"]="POLICY"});
        }
        var sameBody=served.SameBody;
        var orbital=served.Orbital;IReadOnlyDictionary<ulong,double> orbitalDistances=new Dictionary<ulong,double>();var frames=new HashSet<uint>();var cold=false;long planet=0;
        if(UnkeyedStationOrbits is {} source)
        {
            // EDO_UNKEYED_STATIONS=planet: a proven tree not frozen yet (the switch turned on later, a start without uploads) is frozen here.
            FreezeUnkeyedStations(address);
            IReadOnlyDictionary<ulong,UnkeyedStations.Served> served2;
            try{served2=source(address);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                served2=new Dictionary<ulong,UnkeyedStations.Served>();
                OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.unkeyed.stations.unreadable","The served orbital stations are unreadable; the system's orbital stations have no parent for now.",exception:error);
            }
            var moved=new Dictionary<ulong,OrbitalBody>();var distances=new Dictionary<ulong,double>();
            foreach(var (market,station) in served2)
            {
                if(sites.ContainsKey(market)||hidden.ContainsKey(market))continue;
                moved[market]=new OrbitalBody(station.Frame,UnkeyedStations.CarrierRadius);frames.Add(station.Frame);
                // A station on a client planet (UnkeyedStationPlanets): that planet's distance from arrival, as the RPC67 parent says.
                distances[market]=Math.Round(station.Distance??station.Orbit/SystemPoi.LightSecond,6);cold|=station.Cold;planet=Math.Max(planet,station.Planet);
            }
            orbital=moved;orbitalDistances=distances;
        }
        return served with{Orbital=orbital,OrbitalDistances=orbitalDistances,StationFrames=frames,UnkeyedStationsCold=cold,UnkeyedStationsPlanet=planet>0,Sites=sites,Pending=hidden,OtherBodyMarkets=hidden.Keys.ToHashSet(),OtherBodyWithheld=false,KeyedSubstituted=false,UnlandableWithheld=false,
            ClientTreeProvisional=false,ClientTreeWithheld=false,ClientTreeAuthored=false,UnkeyedRule=true,UnkeyedWithheld=hidden.Count>0,UnkeyedHeld=held,
            // The freeze and the last occupancy change move the stamp: a market that turns hidden again after its commander left is a new document.
            // The client-planet freeze too (EDO_UNKEYED_STATIONS=planet): the station distances change with it.
            ClientTreeStamp=Math.Max(Math.Max(served.ClientTreeStamp,planet),Math.Max(frozen?view!.Frozen:0,view?.OccupancyChanged??0)),
            // Captured verbatim surface poses name official body indices the fallback tree does not have: withheld. Orbital: as before.
            SameBody=(body,surface)=>surface?null:sameBody is null?body:sameBody(body,false)};
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,string> unkeyedLogged=new();

    /// <summary>The landable client bodies of a tree (a scanned planet, landable, not a gas giant, a valid radius): the remap's candidates.</summary>
    internal static IReadOnlyList<UnkeyedSurface.Body> UnkeyedCandidates(IReadOnlyList<GalaxyBody> clientList)=>clientList
        .Where(b=>b.Kind==NativeBodyKind.Planet&&b.Landable==true&&b.Radius is >0 and <=MaximumRadius&&!(b.PlanetClass is {} cls
            &&(cls.Contains("gas giant",StringComparison.OrdinalIgnoreCase)||cls.StartsWith("Sudarsky",StringComparison.OrdinalIgnoreCase))))
        .Select(b=>new UnkeyedSurface.Body(b.BodyId,b.BodyName??"",b.Radius!.Value,b.PlanetClass,b.DistanceFromArrivalLS,b.SurfaceGravity)).ToArray();

    /// <summary>
    /// Records where the commander of <paramref name="account"/> is docked (current ship's station, on-foot market) in fallback-key systems the
    /// unkeyed surface rule covers, and releases the account's other occupations (<see cref="UnkeyedSurface.Occupy"/>). Returns the systems whose
    /// occupancy changed (their documents must be rebuilt). Nothing without the rule.
    /// </summary>
    public IReadOnlyCollection<ulong> UnkeyedOccupy(string account,IEnumerable<(ulong System,ulong Market)> docked)
    {
        if(Unkeyed is not {Mode:not UnkeyedSurfaceMode.Off} rule)return [];
        return rule.Occupy(account,docked.Where(pair=>pair.Market!=0&&UnkeyedApplies(pair.System)).Distinct().ToArray(),Clock());
    }

    /// <summary>The placement merge of <see cref="Sites"/> in the dump frame (sidecar and station-pack indices); placements a player's approach of
    /// the current epoch named are in the client frame and listed in <paramref name="clientFrame"/>.</summary>
    private static SystemBodySites? Merge(ulong address,SystemBodySites? sidecar,IReadOnlyList<GalaxyBody> list,IReadOnlyList<GalaxyStation> stationList,
        IReadOnlyList<GalaxyBody> clientList,int epoch,bool oneToOne,HashSet<ulong> clientFrame,string? systemName=null,
        Func<uint,string?,uint,bool>? ownBody=null,IReadOnlyDictionary<ulong,(uint,string?)>? packBodies=null)
    {
        var sites=new Dictionary<ulong,BodySite>(sidecar?.Sites??new Dictionary<ulong,BodySite>());
        var orbital=new Dictionary<ulong,OrbitalBody>(sidecar?.Orbital??new Dictionary<ulong,OrbitalBody>());
        var changed=false;
        double? Radius(uint body)
        {
            foreach(var site in sidecar?.Sites.Values??[])if(site.BodyId==body&&site.Radius>0&&double.IsFinite(site.Radius))return site.Radius;
            foreach(var parent in sidecar?.Orbital.Values??[])if(parent.BodyId==body&&parent.Radius is {} r&&r>0&&double.IsFinite(r))return r;
            return list.FirstOrDefault(b=>b.BodyId==body)?.Radius is {} pack&&pack is >0 and <=MaximumRadius?pack:null;
        }
        // The client radius of a client-frame body: its own scan; 1:1: the dump's; a body the client only named under a proper name: the radius of
        // the dump body of that name when the dump knows it as landable (EVIDENCE Wolf 397: proper-named bodies keep Spansh's physics). A
        // designation needs the client's scan (its physics may differ: client "Wolf 397 2" 6,466 km vs Spansh 5,125 km).
        double? ClientRadius(uint body,string name)
        {
            if(clientList.FirstOrDefault(b=>b.BodyId==body)?.Radius is {} own&&own is >0 and <=MaximumRadius)return own;
            if(oneToOne)return Radius(body);
            if(name.Length==0||!ClientBodyMap.AuthoredRisk(systemName,[(name,false)]))return null;
            var namesake=list.FirstOrDefault(b=>b.BodyName is {} n&&string.Equals(n.Trim(),name.Trim(),StringComparison.OrdinalIgnoreCase)&&b.Kind!=NativeBodyKind.Star);
            return namesake is {Landable:true,Radius:{} r}&&r is >0 and <=MaximumRadius?r:null;
        }
        foreach(var station in stationList)
        {
            if(station.Carrier||station.BodyId is not {} body)continue;
            // A player's approach names a client index: of an older epoch it belongs to a tree the client no longer builds (ignored).
            var client=station.ClientEpoch is {} written;
            if(client&&station.ClientEpoch!=epoch)continue;
            var name=station.BodyName??(client?clientList:list).FirstOrDefault(b=>b.BodyId==body)?.BodyName??"";
            if(!IsSurface(station))
            {
                if(!client&&!orbital.ContainsKey(station.MarketId)&&!sites.ContainsKey(station.MarketId)&&Radius(body) is {} parentRadius)
                {orbital[station.MarketId]=new(body,parentRadius);changed=true;}
                continue;
            }
            sites.TryGetValue(station.MarketId,out var existing);
            var player=station.PlacementRank>=GalaxyRank.Player;
            // An approach without its own coordinates (an echo of our served placement; any coordinates on the record are the pack's) confirms
            // the placement only on the dump body's own client body (identity or name). On another body it is our substitute played back, not
            // the client's: the dump-frame placement is kept and ClientBodyMap.Apply withholds it (TEST 2026-11-18: Romero Deposits, officially
            // on "Herfang A 1 a", echoed on the substitute "Herfang A 8 c" and stood half under hills), or, in a keyed system (owner 2026-12-04),
            // substitutes it again deterministically onto the same best landable body.
            if(client&&!player&&ownBody is not null&&(existing is not null?(existing.BodyId,existing.BodyName):
                packBodies?.GetValueOrDefault(station.MarketId) is {} packed?packed:((uint,string?)?)null) is {} dump&&!ownBody(dump.Item1,dump.Item2,body))
            {
                if(existing is null&&station.Latitude is {} dumpLat&&station.Longitude is {} dumpLon&&Radius(dump.Item1) is {} dumpRadius)
                {sites[station.MarketId]=new(dump.Item1,dump.Item2??"",dumpRadius,dumpLat,dumpLon){Refined=true,Secret=station.Secret==true};changed=true;}
                continue;
            }
            if((client?ClientRadius(body,name):Radius(body)) is not {} radius)continue;
            if(client&&!player&&existing is not null)
            {
                // EVIDENCE: a player's approach of this epoch whose coordinates were our own served ones (an echo, stored without them, Ingest;
                // any coordinates on the record are the pack's): the client rendered and approached this placement on that client body (Leesti:
                // Vatermann LLC on client 13 "Leesti 2 c"), so it is confirmed there, also while the rest of the tree is not learned.
                if(existing.BodyId!=body||existing.Radius!=radius){sites[station.MarketId]=existing with{BodyId=body,BodyName=name,Radius=radius,Refined=true};changed=true;}
                clientFrame.Add(station.MarketId);
                continue;
            }
            if(station.Latitude is {} lat&&station.Longitude is {} lon)
            {
                if(existing is not null&&!existing.Inferred&&!player)continue;
                if(existing is not null&&!existing.Inferred&&existing.BodyId==body&&Math.Abs(existing.Latitude-lat)<1e-6&&Math.Abs(existing.Longitude-lon)<1e-6)
                {if(client)clientFrame.Add(station.MarketId);continue;}
                sites[station.MarketId]=new(body,name,radius,lat,lon){Refined=true,Secret=existing?.Secret==true||station.Secret==true};changed=true;
                if(client)clientFrame.Add(station.MarketId);else clientFrame.Remove(station.MarketId);
            }
            else if(existing is null)
            {
                sites[station.MarketId]=BodySiteCatalog.FallbackPlacement(station.MarketId,body,name,radius) with{Refined=true,Secret=station.Secret==true};changed=true;
                if(client)clientFrame.Add(station.MarketId);
            }
        }
        // A station the pack or our custom data marks secret keeps its placement secret, whichever layer placed it (POLICY, maintainer).
        foreach(var station in stationList)
            if(station.Secret==true&&sites.TryGetValue(station.MarketId,out var placed)&&!placed.Secret){sites[station.MarketId]=placed with{Secret=true};changed=true;}
        var main=sidecar?.MainStar??list.Where(b=>b.Kind==NativeBodyKind.Star&&b.DistanceFromArrivalLS==0).Select(b=>(uint?)b.BodyId).FirstOrDefault();
        if(!changed&&main==sidecar?.MainStar)return sidecar;
        return new(address,main,sidecar?.Rings??[],sites){Orbital=orbital};
    }

    /// <summary>
    /// The placements in the client frame (<see cref="ClientBodyMap.Apply"/>); 1:1 systems keep their placements except a surface placement on a
    /// body that cannot carry it (<see cref="ClientBodyMap.Unlandable"/>, withheld in every state). Every change of the decisions of a system is
    /// logged once (substitutions and withheld unlandable placements with their POLICY label).
    /// </summary>
    private SystemBodySites? Remap(ClientBodyMap map,SystemBodySites? merged,IReadOnlySet<ulong> clientFrame,IReadOnlyList<GalaxyStation> stationList)
    {
        if(merged is null)return null;
        Dictionary<ulong,double>? distances=null;
        double? Distance(ulong market)
        {
            if(distances is null)
            {
                distances=new();
                foreach(var station in stationList)if(station.DistFromStarLS is {} d)distances[station.MarketId]=d;
                try{foreach(var listed in EconomySystem(map.Address)?.Markets??[])if(listed.Distance>0)distances[listed.MarketId]=listed.Distance;}
                catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            }
            return distances.TryGetValue(market,out var value)?value:null;
        }
        var decisions=new List<(ulong Market,uint DumpBody,BodyResolution Resolution)>();
        var result=map.Apply(merged,clientFrame,Distance,decisions);
        if(!map.Matters&&decisions.Count==0){loggedMaps.TryRemove(map.Address,out _);return result;}
        var signature=$"{map.State}|{map.Fingerprint}|{map.Complete}|"+string.Join(";",decisions.Select(d=>$"{d.Market}:{d.DumpBody}>{d.Resolution.ClientId}:{d.Resolution.Rule}"));
        if(loggedMaps.TryGetValue(map.Address,out var last)&&last==signature)return result;
        loggedMaps[map.Address]=signature;
        var system=map.Address.ToString(CultureInfo.InvariantCulture);
        OfflineDiagnostics.Current?.Write("info","data.authority","galaxy.clienttree.mapping",
            "Body-bound placements of this system follow the client's own body tree (dump body indices are remapped, substituted or withheld).",
            new Dictionary<string,string?>{["system"]=system,["state"]=map.State.ToString(),["fingerprint"]=map.Fingerprint,["complete"]=map.Complete.ToString(),
                ["conflicts"]=map.Conflicts.ToString(CultureInfo.InvariantCulture),["epoch"]=map.Epoch.ToString(CultureInfo.InvariantCulture),
                ["remapped"]=decisions.Count(d=>d.Resolution.Rule is "name" or "class" or "class-window").ToString(CultureInfo.InvariantCulture),
                ["substituted"]=decisions.Count(d=>d.Resolution.Rule=="substituted").ToString(CultureInfo.InvariantCulture),
                ["otherBodyWithheld"]=decisions.Count(d=>d.Resolution.Rule is "substitute-withheld" or "class-withheld").ToString(CultureInfo.InvariantCulture),
                ["withheld"]=decisions.Count(d=>d.Resolution.ClientId is null).ToString(CultureInfo.InvariantCulture),
                ["pending"]=decisions.Count(d=>d.Resolution.Rule=="pending").ToString(CultureInfo.InvariantCulture),
                ["unlandable"]=decisions.Count(d=>d.Resolution.Rule=="unlandable").ToString(CultureInfo.InvariantCulture),
                ["provisional"]=map.Provisional.ToString(),["officialKey"]=map.OfficialKey.ToString(),
                ["label"]=map.State==ClientTreeState.Withheld||map.Provisional?"POLICY":map.Complete||map.OfficialKey&&map.State==ClientTreeState.Identity?"EVIDENCE":"INFERENCE"});
        // With the official key the client renders the official tree, so a contradiction is unexpected (a tree recorded under another key, a
        // co-op friend's file, a pack error): the client tree still wins (Mapped), and the conflict is reported for review.
        if(map.OfficialKey&&map.State==ClientTreeState.Mapped)
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.clienttree.keyed-conflict",
                "A system served with its official key has a recorded client tree that contradicts the body pack; the client tree wins (placements remapped).",
                new Dictionary<string,string?>{["system"]=system,["conflicts"]=map.Conflicts.ToString(CultureInfo.InvariantCulture),["epoch"]=map.Epoch.ToString(CultureInfo.InvariantCulture),
                    ["fingerprint"]=map.Fingerprint,["complete"]=map.Complete.ToString(),["label"]="POLICY"});
        foreach(var (market,dumpBody,resolution) in decisions.Where(d=>d.Resolution.Rule=="unlandable").Take(32))
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.site.unlandable",
                "A surface object would sit on a star, ring, belt, barycentre, gas giant or a body known as not landable; it is withheld.",
                new Dictionary<string,string?>{["system"]=system,["market"]=market.ToString(CultureInfo.InvariantCulture),["dumpBody"]=dumpBody.ToString(CultureInfo.InvariantCulture),
                    ["state"]=map.State.ToString(),["label"]="POLICY"});
        foreach(var (market,dumpBody,resolution) in decisions.Where(d=>d.Resolution.Rule is "substitute-withheld" or "class-withheld").Take(32))
            OfflineDiagnostics.Current?.Write("info","data.authority","galaxy.clienttree.other-body-withheld",
                "A surface object whose own body is missing from the client's tree is withheld: on another body the client builds it on unprepared terrain.",
                new Dictionary<string,string?>{["system"]=system,["market"]=market.ToString(CultureInfo.InvariantCulture),["dumpBody"]=dumpBody.ToString(CultureInfo.InvariantCulture),
                    ["rule"]=resolution.Rule,["route"]=resolution.Route,["keyed"]=map.Keyed.ToString(),["evidence"]="TEST 2026-11-18 Herfang: a settlement substituted onto another body stood half under hills",["label"]=resolution.Label});
        foreach(var (market,dumpBody,resolution) in decisions.Where(d=>d.Resolution.ClientId is not null&&(d.Resolution.Rule=="substituted"||d.Resolution.Route is not null)).Take(32))
            OfflineDiagnostics.Current?.Write("info","data.authority","galaxy.clienttree.substituted",
                "A dump body has no counterpart in the client's tree; the object is placed on a substitute body.",
                new Dictionary<string,string?>{["system"]=system,["market"]=market.ToString(CultureInfo.InvariantCulture),["dumpBody"]=dumpBody.ToString(CultureInfo.InvariantCulture),
                    ["dumpBodyName"]=map.Dump(dumpBody),["clientBody"]=resolution.ClientId?.ToString(CultureInfo.InvariantCulture),["clientBodyName"]=resolution.ClientId is {} id?map.Client(id)?.Name:null,
                    ["route"]=resolution.Route??resolution.Rule,["keyed"]=map.Keyed.ToString(),
                    ["evidence"]=resolution.Route is null?"client tree: no body with the dump body's name, class within the distance window or a sibling"
                        :"owner 2026-12-04: a keyed system places the site on the best landable client body (the client flattens the terrain)",["label"]=resolution.Label});
        return result;
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,string> loggedMaps=new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,ClientBodyMap> cachedMaps=new();

    /// <summary>
    /// The dump → client body mapping of a system (GALAXY-STORE.md section 11), computed from the dump bodies (body pack, its overlay, official
    /// lines), the sidecar's and station pack's body names and the client tree of the current epoch. Thread-safe; loads the body pack shard.
    /// </summary>
    public ClientBodyMap Map(ulong address,SystemBodySites? sidecar=null)
    {
        lock(gate)return MapOf(address,DumpBodies(address),sidecar,MergedStations(address).Stations);
    }

    /// <summary>
    /// The last mapping <see cref="Sites"/> computed for a system (with the sidecar's and station pack's body names), without any lock or pack
    /// read (the replication path: RPC18 markers, RPC67); null when none was computed in this process yet.
    /// </summary>
    public ClientBodyMap? CachedMap(ulong address)=>cachedMaps.GetValueOrDefault(address);

    /// <summary>Keeps a mapping for the replication path: only one that matters is kept; every computed system is remembered as computed. The
    /// client-confirmed rings (<see cref="ClientConfirmedRings"/>) are kept for every computed mapping, also a 1:1 one.</summary>
    private void Remember(ClientBodyMap map)
    {
        computedMaps[map.Address]=0;
        if(map.Matters)cachedMaps[map.Address]=map;else cachedMaps.TryRemove(map.Address,out _);
        if(map.ConfirmedRings.Count>0)confirmedRings[map.Address]=map.ConfirmedRings;else confirmedRings.TryRemove(map.Address,out _);
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,IReadOnlyList<RingBody>> confirmedRings=new();

    /// <summary>
    /// The planet rings the client confirmed in the system's current client tree (<see cref="ClientBodyMap.ConfirmedRings"/>: a ring the client
    /// named at its own BodyID, with the radii of its parent's Scan) from the last mapping computed in this process, without any lock or pack read
    /// (the replication path: RPC18 resource sites where the dump frame is not trusted). Empty when none. Mappings are computed at
    /// <see cref="Warm"/>, after every journal upload that changed the system's tree, and by <see cref="Sites"/>; a new epoch (re-learn) or another
    /// key generation replaces the list with the new tree's.
    /// </summary>
    public IReadOnlyList<RingBody> ClientConfirmedRings(ulong address)=>confirmedRings.TryGetValue(address,out var rings)?rings:[];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,byte> computedMaps=new();

    /// <summary>Computes and keeps the mapping of a system with the sidecar's names (<see cref="Sidecar"/>, read outside the gate).</summary>
    private ClientBodyMap Refresh(ulong address)
    {
        SystemBodySites? sidecar=null;
        try{sidecar=Sidecar?.Invoke(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        ClientBodyMap map;
        // Remember under the gate too, so a slower refresh never replaces a newer mapping from an ingest (review 2026-11-11).
        lock(gate){map=MapOf(address,DumpBodies(address),sidecar,MergedStations(address).Stations);Remember(map);}
        return map;
    }

    /// <summary>
    /// The mapping for an RPC67 answer on the replication path: cache only — never a shard read, never the store's gate (a route sends RPC66 for
    /// 25–61 systems at once under the world gate). The kept mapping when there is one; null (the generated text as is) for a system computed as
    /// 1:1 or not known to be hand-authored, and for every system without a kept mapping unless <see cref="GateAuthored"/>; with the opt-in
    /// gate, for a hand-authored system without a mapping (<see cref="AuthoredIndex"/>, else a shard already in
    /// the cache) a Withheld mapping (answer []) and the system is queued for <see cref="DrainPending"/> off that path. Systems with a client tree
    /// are computed at <see cref="Warm"/> and after every journal upload, so a learned tree is normally kept already.
    /// </summary>
    public ClientBodyMap? PostGenerationMap(ulong address)=>PostGenerationLookup(address).Map;

    /// <summary>
    /// <see cref="PostGenerationMap"/> with whether the answer is settled: false while neither a computed mapping, the hand-authored index nor a
    /// cached shard can tell whether the system is hand-authored (the first run before the index is built); the caller must then not memoise.
    /// </summary>
    public (ClientBodyMap? Map,bool Settled) PostGenerationLookup(ulong address)
    {
        if(cachedMaps.TryGetValue(address,out var kept))return (kept,true);
        // Without the opt-in gate a hand-authored system is 1:1 until a computed mapping says otherwise: the generated text as is, settled.
        if(computedMaps.ContainsKey(address)||!GateAuthored)return (null,true);
        bool? flagged=authoredIndex is {} index?index.Contains(address):null;
        if(flagged is null&&Volatile.Read(ref bodies) is {} pack&&pack.TryPeek(address,out var record))
            flagged=record is not null&&ClientBodyMap.AuthoredRisk(record.Name,record.Bodies.Select(b=>(b.BodyName,b.Kind==NativeBodyKind.Star)));
        if(flagged!=true)return (null,flagged is not null);
        if(pendingSet.TryAdd(address,0))pending.Enqueue(address);
        return (ClientBodyMap.Pending(address),true);
    }
    /// <summary>
    /// The facts of a fallback-key system's RPC67 station entries under the fallback-key rule (<see cref="UnkeyedStations"/>); null when the rule
    /// does not apply (switch off, or the system is served with a table key). The replication path: cache only, never a shard read and never the
    /// store's gate. The body pack's cached record gives the arrival star and the planets' distances; a learned client tree's own arrival star wins
    /// when it is at another index. A shard not cached yet: unsettled facts (the caller does not memoise them) and the system is queued for
    /// <see cref="DrainPending"/>, which loads it off that path.
    /// </summary>
    public UnkeyedStations.Facts? UnkeyedStationFacts(ulong address)
    {
        if(!UnkeyedApplies(address))return null;
        var clientStar=cachedMaps.GetValueOrDefault(address)?.ClientArrivalStar();
        IReadOnlyList<GalaxyBody>? dump=null;var warm=false;
        if(Volatile.Read(ref bodies) is {} pack&&pack.TryPeek(address,out var record)){warm=true;dump=record?.Bodies;}
        if(!warm&&pendingSet.TryAdd(address,0))pending.Enqueue(address);
        return UnkeyedStations.FactsOf(address,dump,clientStar,warm);
    }
    private readonly System.Collections.Concurrent.ConcurrentQueue<ulong> pending=new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,byte> pendingSet=new();

    /// <summary>Computes the mappings the replication path queued (<see cref="PostGenerationMap"/>); called by the host off that path (HTTP
    /// dispatch), at most <paramref name="maximum"/> systems and about <paramref name="budget"/> per call (the rest the next call). Returns the
    /// number computed.</summary>
    public int DrainPending(int maximum=int.MaxValue,TimeSpan? budget=null)
    {
        var count=0;var started=System.Diagnostics.Stopwatch.GetTimestamp();
        while(count<maximum&&(budget is not {} limit||System.Diagnostics.Stopwatch.GetElapsedTime(started)<limit)&&pending.TryDequeue(out var address))
        {
            pendingSet.TryRemove(address,out _);
            try{Refresh(address);count++;}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        }
        return count;
    }

    /// <summary>The systems of the body pack the hand-authored heuristic flags (<see cref="ClientBodyMap.AuthoredRisk"/>); null until
    /// <see cref="BuildAuthoredIndex"/> finished.</summary>
    public IReadOnlySet<ulong>? AuthoredIndex=>authoredIndex;
    private volatile HashSet<ulong>? authoredIndex;
    public const string AuthoredIndexFile="authored-index.json",AuthoredIndexFormat="edo-authored-index/1";
    /// <summary>Version of the hand-authored rule (<see cref="ClientBodyMap.AuthoredRisk"/>); a cached index of another version is rebuilt.</summary>
    public const int AuthoredRuleVersion=1;

    /// <summary>
    /// Builds <see cref="AuthoredIndex"/> by one pass over every body-pack shard (verified, not cached), or reads it from
    /// {discoveries}/authored-index.json when that file names the same body-pack manifest (sha256). Run by the host on a background thread of
    /// the lowest priority; never on the replication path. A damaged shard is skipped (reported once). Returns the flagged count, -1 without a pack.
    /// </summary>
    public int BuildAuthoredIndex(CancellationToken cancel=default,TimeSpan? pause=null)
    {
        GalaxyPackShards<BodySystem>? pack;
        lock(gate)pack=BodyPack();
        if(pack is null)return -1;
        var manifest=Path.Combine(pack.Root,"manifest.json");
        string sha;
        try
        {
            // Key: rule version + manifest sha256; a manifest without shard hashes also names the pack by its build time and shard sizes.
            var key=new StringBuilder($"rule={AuthoredRuleVersion};manifest=").Append(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(manifest))));
            if(!pack.Hashed)
            {
                key.Append(";built=").Append(pack.BuiltUnix.ToString(CultureInfo.InvariantCulture));
                foreach(var shard in pack.Keys())
                {
                    var file=new FileInfo(Path.Combine(pack.Root,"shards",shard+".json.gz"));
                    key.Append(';').Append(shard).Append('=').Append(file.Exists?file.Length.ToString(CultureInfo.InvariantCulture):"-");
                }
            }
            sha=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())));
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){return -1;}
        var cache=Discoveries is null?null:Path.Combine(Discoveries,AuthoredIndexFile);
        try
        {
            if(cache is not null&&File.Exists(cache))
            {
                using var document=JsonDocument.Parse(File.ReadAllBytes(cache));
                var root=document.RootElement;
                if(GalaxyJson.Text(root,"format")==AuthoredIndexFormat&&GalaxyJson.Text(root,"key")==sha&&root.TryGetProperty("systems",out var list)&&list.ValueKind==JsonValueKind.Array)
                {
                    authoredIndex=list.EnumerateArray().Where(v=>v.ValueKind==JsonValueKind.Number&&v.TryGetUInt64(out _)).Select(v=>v.GetUInt64()).ToHashSet();Interlocked.Increment(ref overlayVersion);
                    return authoredIndex.Count;
                }
            }
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException){}
        var flagged=new HashSet<ulong>();var reported=false;var skipped=0;
        foreach(var key in pack.Keys())
        {
            cancel.ThrowIfCancellationRequested();
            if(pause is {} wait&&wait>TimeSpan.Zero&&cancel.WaitHandle.WaitOne(wait))cancel.ThrowIfCancellationRequested();
            try
            {
                foreach(var (address,system) in pack.ReadUncached(key))
                    if(ClientBodyMap.AuthoredRisk(system.Name,system.Bodies.Select(b=>(b.BodyName,b.Kind==NativeBodyKind.Star))))flagged.Add(address);
            }
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                skipped++;
                if(reported)continue;
                reported=true;
                OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.authoredindex.shard","A body-pack shard could not be read for the hand-authored index; its systems count as procedural.",
                    new Dictionary<string,string?>{["shard"]=key},error);
            }
        }
        authoredIndex=flagged;Interlocked.Increment(ref overlayVersion);
        // An index with skipped shards stays in memory only (the next start builds it again); a cancelled build writes nothing.
        cancel.ThrowIfCancellationRequested();
        if(cache is not null&&skipped==0)
        {
            try
            {
                Directory.CreateDirectory(Discoveries!);
                var temporary=cache+".tmp";
                File.WriteAllText(temporary,GalaxyJson.Write(w=>{w.WriteStartObject();w.WriteString("format",AuthoredIndexFormat);w.WriteString("key",sha);
                    w.WriteNumber("rule",AuthoredRuleVersion);
                    w.WriteStartArray("systems");foreach(var address in flagged.Order())w.WriteNumberValue(address);w.WriteEndArray();w.WriteEndObject();}));
                File.Move(temporary,cache,true);
            }
            catch(Exception error)when(error is IOException or UnauthorizedAccessException){}
        }
        OfflineDiagnostics.Current?.Write("info","data.authority","galaxy.authoredindex.built","Hand-authored system index built from the body pack.",
            new Dictionary<string,string?>{["flagged"]=flagged.Count.ToString(CultureInfo.InvariantCulture),["skippedShards"]=skipped.ToString(CultureInfo.InvariantCulture),["label"]="INFERENCE"});
        return flagged.Count;
    }

    /// <summary>Caller holds the gate.</summary>
    private ClientBodyMap MapOf(ulong address,IReadOnlyList<GalaxyBody> dumpList,SystemBodySites? sidecar,IReadOnlyList<GalaxyStation> stationList)
    {
        var names=new Dictionary<uint,string>();
        foreach(var site in sidecar?.Sites.Values??[])if(site.BodyName.Length>0)names.TryAdd(site.BodyId,site.BodyName);
        foreach(var station in stationList)if(station.ClientEpoch is null&&station.BodyId is {} body&&station.BodyName is {Length:>0} name)names.TryAdd(body,name);
        var systemName=overlay.Systems.GetValueOrDefault(address).Name is {Length:>0} known?known:DumpRecord(address)?.Name is {Length:>0} packed?packed
            :overlay.Names.GetValueOrDefault(address);
        var keyed=!GateAuthored&&TreeProof?.Invoke(address)==true;
        // Any table key (owner 2026-12-04, ClientBodyMap.Keyed): surface sites whose own body is missing go to the best landable client body.
        var anyKey=KeyStateOf(address).Generation!=GalaxyOverlay.FallbackGeneration;
        var map=ClientBodyMap.Build(address,systemName,dumpList,names,overlay.ClientBodies(address),overlay.FactsOf(address),GateAuthored,keyed,anyKey);
        return map;
    }

    /// <summary>
    /// A system the economy pack lacks, built from the station pack (GALAXY-STORE.md section 5): stations (no carriers) become markets without
    /// commodities; factions are the distinct station factions, influence = share of stations; the controller is the faction of the best station
    /// (starport &gt; planetary port &gt; outpost &gt; settlement, then large and medium pads). Name and coordinates from <see cref="GetSystem"/>.
    /// Null when the store knows nothing about the system; a system without stations has no markets and no factions (the minimal document).
    /// </summary>
    public SystemEconomy? Synthesize(ulong address)
    {
        if(GetSystem(address) is not {} known)return null;
        var listed=known.Stations.Where(station=>!station.Carrier&&station.MarketId!=0).ToArray();
        var markets=listed.Select(Market).ToArray();
        var named=listed.Where(station=>station.FactionName is {Length:>0}).ToArray();
        var factions=named.GroupBy(station=>station.FactionName!,StringComparer.Ordinal).Select(group=>new EconomyFaction(group.Key,group.Select(s=>s.FactionState).FirstOrDefault(s=>s is {Length:>0})??"None",[])
        {
            Allegiance=group.Select(s=>s.StationAllegiance).FirstOrDefault(s=>s is {Length:>0})??"",Government=group.Select(s=>s.StationGovernment).FirstOrDefault(s=>s is {Length:>0})??"",
            Influence=Math.Round((double)group.Count()/named.Length,6),
        }).ToArray();
        var best=named.OrderBy(station=>Rank(StarsystemDocumentBuilder.StationType(Market(station).Type,station.StationEconomy??"",true).PoiType))
            .ThenByDescending(station=>station.LandingPads?.Large??0).ThenByDescending(station=>station.LandingPads?.Medium??0).ThenBy(station=>station.MarketId).FirstOrDefault();
        var controller=best is null?null:factions.First(f=>f.Name==best.FactionName);
        var date=listed.Select(station=>DateTimeOffset.TryParse(station.Updated,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var at)?at:(DateTimeOffset?)null)
            .Where(at=>at is not null).Max();
        return new(address,known.Name,factions,controller,markets)
        {
            Coords=known.Coords,Allegiance=controller?.Allegiance??"",Government=controller?.Government??"",
            PrimaryEconomy=best?.StationEconomy??"",Date=date?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture)??"",
        };
        static int Rank(string poi)=>poi switch{"starport"=>0,"dockablePlanetStation"=>1,"outpost"=>2,"onFootSettlement"=>3,_=>4};
    }

    /// <summary>A station-pack station as an economy-pack market (no commodities, no prohibited list).</summary>
    internal static EconomyMarket Market(GalaxyStation station)
    {
        var type=station.TypeDisplay is {Length:>0} display?display:DisplayType(station.StationType);
        var economies=(station.StationEconomies??[]).Where(item=>item.Name.Length>0).GroupBy(item=>item.Name,StringComparer.Ordinal)
            .ToDictionary(group=>group.Key,group=>group.Sum(item=>item.Proportion),StringComparer.Ordinal);
        var pads=station.LandingPads??(0,0,0);
        var market=new EconomyMarket(station.MarketId,station.StationName??"",type,station.DistFromStarLS??0,station.StationServices??[],economies,station.FactionName??"",
            station.FactionState??"",[],[]){PrimaryEconomy=station.StationEconomy??"",Government=station.StationGovernment??"",Pads=(pads.Large,pads.Medium,pads.Small)};
        // Station-pack services come from the catalog too. A system synthesized here skips EconomyPack.ParseMarket.
        return market.HasBlackMarket?market with{CatalogBlackMarket=true}:market;
    }
    /// <summary>The dump display type for a journal StationType (the economy pack's market type vocabulary); unknown types pass through.</summary>
    internal static string DisplayType(string? journal)=>journal switch
    {
        "Orbis"=>"Orbis Starport","Coriolis"=>"Coriolis Starport","Ocellus"=>"Ocellus Starport","Dodec"=>"Dodec Starport","AsteroidBase"=>"Asteroid base",
        "Outpost"=>"Outpost","CraterPort"=>"Planetary Port","CraterOutpost"=>"Planetary Outpost","SurfaceStation"=>"Planetary Outpost","OnFootSettlement"=>"Settlement",
        "MegaShip"=>"Mega ship","FleetCarrier"=>"Drake-Class Carrier","SpaceConstructionDepot"=>"Space Construction Depot","PlanetaryConstructionDepot"=>"Planetary Construction Depot",
        null=>"",_=>journal,
    };
    private static bool IsSurface(GalaxyStation station)
    {
        var type=station.TypeDisplay is {Length:>0} display?display:DisplayType(station.StationType);
        return !EconomyMarket.MisclassifiedShip(station.StationName,type)&&(station.Surface==true
            ||BodySiteFields.IsSurfaceKind(StarsystemDocumentBuilder.StationType(type,station.StationEconomy??"",true).PoiType));
    }

    // ---------------------------------------------------------------- journal discoveries

    private static readonly string[] Events=["\"Scan\"","\"ScanBaryCentre\"","\"FSDJump\"","\"Location\"","\"CarrierJump\"","\"Docked\"","\"ApproachSettlement\"",
        "\"NavBeaconScan\"","\"FSSDiscoveryScan\"","\"FSSAllBodiesFound\"","\"SupercruiseExit\"","\"ApproachBody\"","\"Touchdown\"",
        "\"FSSBodySignals\"","\"SAASignalsFound\"","\"SAAScanComplete\"","\"Liftoff\"","\"LeaveBody\"","\"Embark\"","\"Disembark\""];
    /// <summary>LOCAL file of client-tree lines (edo-client-tree/1: reset, facts, body) next to the discoveries files.</summary>
    public const string ClientTreesFile="client-trees.jsonl";

    /// <summary>One client-tree event of an upload, in journal order: a Scan body, a named location body or a body count.</summary>
    private sealed record ClientEvent(int Order,ulong System,string? SystemName,string Stamp,string Source)
    {
        internal GalaxyBody? Body{get;init;}
        internal uint NamedId{get;init;}
        internal ClientBodyName? Named{get;init;}
        internal int? NumBodies{get;init;}
        internal int? FssBodyCount{get;init;}
        internal bool AllFound{get;init;}
    }

    /// <summary>
    /// Player discoveries from a journal upload (PUT /2.0/elite/journal): Scan/ScanBaryCentre → body lines, FSDJump/Location/CarrierJump →
    /// system lines (name, StarPos), Docked/ApproachSettlement → station lines. A line is appended only when it changes the merged state
    /// (re-uploads add nothing). An ApproachSettlement placement equal to the one this server serves is an echo of our own document and is not
    /// recorded as a placement. TRUST (BODY-PACK.md): BodyID 0-511, a valid SystemAddress, finite in-range values; fleet carriers are refused.
    /// Client tree (section 11): Scan body lines are the client's own bodies (compared with the client layer, not the dump); NavBeaconScan
    /// NumBodies, FSSDiscoveryScan BodyCount, FSSAllBodiesFound and the body name/BodyID of location, approach, landing, body-signal and surface-scan events
    /// (Location, FSDJump, CarrierJump, SupercruiseExit, ApproachBody, Touchdown, Liftoff, LeaveBody, Embark/Disembark on a planet, ApproachSettlement,
    /// FSSBodySignals, SAASignalsFound, SAAScanComplete) become edo-client-tree/1 lines. A record
    /// that contradicts the stored client tree (another name or class at the same BodyID, another body count) starts a new epoch (a reset line):
    /// the tree is learned again from that record on. Returns the number of lines appended; never throws for content.
    /// </summary>
    public int Ingest(ReadOnlySpan<byte> journal)=>Ingest(journal,out _);

    /// <summary>
    /// The systemKey generation a journal line of <paramref name="system"/> was learned under when the host does not say
    /// (<see cref="Ingest(ReadOnlySpan{byte},out IReadOnlyCollection{ulong},Func{ulong,string?})"/>): the served key's generation now
    /// (<see cref="KeyStateOf"/>: "official", "pack:&lt;hash&gt;" or "fallback").
    /// </summary>
    public string KeyGeneration(ulong system)=>KeyStateOf(system).Generation;

    /// <inheritdoc cref="Ingest(ReadOnlySpan{byte})"/>
    /// <param name="treeChanged">Systems whose client tree changed (their documents must be rebuilt: the placements may move).</param>
    /// <param name="keyGeneration">The systemKey generation per system the client ran under (development, GAL-25: every new line
    /// carries it as "kg"; the host derives it from the key it sent, NativeSystemKeys.Generation); null result = untagged; null = <see cref="KeyGeneration"/>.</param>
    public int Ingest(ReadOnlySpan<byte> journal,out IReadOnlyCollection<ulong> treeChanged,Func<ulong,string?>? keyGeneration=null)
    {
        keyGeneration??=KeyGeneration;
        treeChanged=[];
        if(Discoveries is null||journal.Length==0)return 0;
        var events=new List<ClientEvent>();
        var stationPatches=new List<(ulong System,string? Name,GalaxyStation Station,bool Approach)>();
        var systemLines=new List<(ulong System,string Name,(double,double,double)? Coords,string Stamp,string Source)>();
        foreach(var line in Encoding.UTF8.GetString(journal).Split('\n'))
        {
            if(line.Length is 0 or >GalaxyOverlay.MaximumLine||!Events.Any(e=>line.Contains(e,StringComparison.Ordinal)))continue;
            try
            {
                using var document=JsonDocument.Parse(line,new JsonDocumentOptions{MaxDepth=16});
                var e=document.RootElement;
                if(e.ValueKind!=JsonValueKind.Object||GalaxyJson.Text(e,"event") is not {} name||GalaxyJson.Address(e,"SystemAddress") is not {} system)continue;
                var stamp=GalaxyJson.Text(e,"timestamp")??"";var source="journal:"+name;var systemName=GalaxyJson.Text(e,"StarSystem");
                var at=new ClientEvent(events.Count,system,systemName,stamp,source);
                switch(name)
                {
                    case "Scan" or "ScanBaryCentre":
                        if(!e.TryGetProperty("BodyID",out var id)||id.ValueKind!=JsonValueKind.Number||!id.TryGetUInt32(out var index)||index>GalaxyJson.MaximumBodyId)continue;
                        var body=GalaxyBody.Read(e,index,source,stamp) with{Source=source,Updated=stamp};
                        if(body.Radius is >MaximumRadius)body=body with{Radius=null};
                        body=body with
                        {
                            BodyType=name=="ScanBaryCentre"?"Barycentre":body.StarType is not null?"Star":body.PlanetClass is not null?"Planet"
                                :body.BodyName?.Contains("Belt Cluster",StringComparison.Ordinal)==true?"BeltCluster":null,
                            MeanAnomalyEpoch=body.MeanAnomaly is not null&&stamp.Length>0?stamp:null,
                        };
                        events.Add(at with{Body=body});break;
                    case "FSDJump" or "Location" or "CarrierJump":
                        if(systemName is {Length:>0})systemLines.Add((system,systemName,GalaxyOverlay.Coords(e),stamp,source));
                        if(NamedBody(e,"Body",GalaxyJson.Text(e,"BodyType")) is {} located)events.Add(at with{NamedId=located.Id,Named=located.Name});
                        break;
                    case "SupercruiseExit":
                        if(NamedBody(e,"Body",GalaxyJson.Text(e,"BodyType")) is {} exit)events.Add(at with{NamedId=exit.Id,Named=exit.Name});
                        break;
                    case "ApproachBody" or "Touchdown" or "Liftoff" or "LeaveBody":
                        if(NamedBody(e,"Body","Planet") is {} planet)events.Add(at with{NamedId=planet.Id,Named=planet.Name});
                        break;
                    case "Embark" or "Disembark":
                        // Only on a planet: aboard a carrier or station the Body is the nearest body (EVIDENCE Wolf 397: Embark Body "Wolf 397" 0, the star).
                        if(GalaxyJson.Flag(e,"OnPlanet")==true&&NamedBody(e,"Body","Planet") is {} surface)events.Add(at with{NamedId=surface.Id,Named=surface.Name});
                        break;
                    case "FSSBodySignals" or "SAASignalsFound" or "SAAScanComplete":
                        // Body-signal and surface-scan events name the body (BodyName + BodyID); a name ending in " Ring" is a ring.
                        var signalType=GalaxyJson.Text(e,"BodyName")?.EndsWith(" Ring",StringComparison.Ordinal)==true?"PlanetaryRing":"Planet";
                        if(NamedBody(e,"BodyName",signalType) is {} signalled)events.Add(at with{NamedId=signalled.Id,Named=signalled.Name});
                        break;
                    case "NavBeaconScan":
                        if(Count(e,"NumBodies") is {} bodies)events.Add(at with{NumBodies=bodies});
                        break;
                    case "FSSDiscoveryScan":
                        if(Count(e,"BodyCount") is {} count)events.Add(at with{FssBodyCount=count});
                        break;
                    case "FSSAllBodiesFound":
                        events.Add(at with{AllFound=true});
                        break;
                    case "Docked" or "ApproachSettlement":
                        if(name=="ApproachSettlement"&&NamedBody(e,"BodyName","Planet") is {} settled)events.Add(at with{NamedId=settled.Id,Named=settled.Name});
                        if(!e.TryGetProperty("MarketID",out var m)||m.ValueKind!=JsonValueKind.Number||!m.TryGetUInt64(out var market)||market==0)continue;
                        // A colonisation hub, site or port of this host is served from the colonisation ledger, never learned as a station.
                        if(NativeColonies.IsColonyMarket(market))continue;
                        if(StationPatch(e,market,name=="ApproachSettlement",source,stamp) is {} station)stationPatches.Add((system,systemName,station,name=="ApproachSettlement"));
                        break;
                }
            }
            catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){}
        }
        if(events.Count+stationPatches.Count+systemLines.Count==0)return 0;
        // Served placements (sidecar + store) of the approached systems, read outside the lock (the sidecar belongs to another component).
        var served=new Dictionary<ulong,(SystemBodySites? Sidecar,SystemBodySites? Merged)>();
        foreach(var system in stationPatches.Where(p=>p.Approach).Select(p=>p.System).Distinct())
        {
            SystemBodySites? sidecar=null;
            try{sidecar=Sidecar?.Invoke(system);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
            served[system]=(sidecar,SafeSites(system,sidecar));
        }
        var systems=systemLines.GroupBy(p=>p.System).Select(g=>g.Last()).ToArray();
        // Ingests are serialized by the append lock: lines are built under the read gate, written (fsync) outside it, and folded into memory only
        // after their file accepted them (a refused append, e.g. at the cap, leaves memory unchanged). Readers never wait on the disk.
        lock(appendGate)
        {
            var bodyLines=new List<(ulong System,string Line)>();var stationLines=new List<string>();var systemList=new List<string>();
            var approached=new HashSet<ulong>();   // systems whose station lines name a client body (a player's approach): placements may move
            var treeLines=new List<(ulong System,string Line)>();
            Dictionary<ulong,int> epochsBefore,newEpochs;
            lock(gate)
            {
                EnsureDiscoveries();
                epochsBefore=events.Select(e=>e.System).Distinct().ToDictionary(system=>system,system=>overlay.Epochs.GetValueOrDefault(system));
                var epochs=newEpochs=ClientEvents(events,bodyLines,treeLines);
                var pending=new Dictionary<(ulong,ulong),GalaxyStation>();
                foreach(var (system,name,raw,approach) in stationPatches)
                {
                    var patch=raw;
                    if(approach&&patch.Latitude is {} lat&&patch.Longitude is {} lon&&Echo(system,patch.MarketId,lat,lon,served.GetValueOrDefault(system)))
                        patch=patch with{Latitude=null,Longitude=null,PlacementRank=0};
                    var before=pending.TryGetValue((system,patch.MarketId),out var queued)?queued:MergedStations(system).Stations.FirstOrDefault(s=>s.MarketId==patch.MarketId);
                    if(before is not null&&before.Patch(patch,GalaxyRank.Player).Canonical()==before.Canonical())continue;
                    pending[(system,patch.MarketId)]=before?.Patch(patch,GalaxyRank.Player)??patch;
                    // An approach names a client-frame body index of the system's current epoch (GalaxyStation.ClientEpoch on read).
                    var epoch=epochs.TryGetValue(system,out var learned)?learned:overlay.Epochs.GetValueOrDefault(system);
                    if(patch.BodyId is not null)approached.Add(system);
                    stationLines.Add(GalaxyOverlay.Tag(GalaxyJson.Write(w=>{w.WriteStartObject();w.WriteString("format",GalaxyOverlay.StationFormat);w.WriteString("op","upsert");w.WriteNumber("SystemAddress",system);
                        w.WriteNumber("MarketID",patch.MarketId);if(name is not null)w.WriteString("StarSystem",name);w.WriteString("timestamp",patch.Updated);w.WriteString("source",patch.Source);
                        if(epoch>0&&patch.BodyId is not null)w.WriteNumber("epoch",epoch);
                        w.WriteStartObject("station");patch.WriteFields(w);w.WriteEndObject();w.WriteEndObject();}),keyGeneration(system)));
                }
                foreach(var (system,name,coords,stamp,source) in systems)
                {
                    var known=overlay.Systems.GetValueOrDefault(system);
                    if(known.Name==name&&(coords is null||known.Coords==coords))continue;
                    systemList.Add(GalaxyOverlay.Tag(GalaxyJson.Write(w=>{w.WriteStartObject();w.WriteString("format",GalaxyOverlay.SystemFormat);w.WriteNumber("SystemAddress",system);w.WriteString("StarSystem",name);
                        if(coords is {} c){w.WriteStartArray("StarPos");w.WriteNumberValue(c.Item1);w.WriteNumberValue(c.Item2);w.WriteNumberValue(c.Item3);w.WriteEndArray();}
                        w.WriteString("timestamp",stamp);w.WriteString("source",source);w.WriteEndObject();}),keyGeneration(system)));
                }
                // Body and client-tree lines carry the generation as well (one per system of this upload).
                var generations=bodyLines.Concat(treeLines).Select(l=>l.System).Distinct().ToDictionary(system=>system,system=>keyGeneration(system));
                bodyLines=bodyLines.Select(l=>(l.System,GalaxyOverlay.Tag(l.Line,generations[l.System]))).ToList();
                treeLines=treeLines.Select(l=>(l.System,GalaxyOverlay.Tag(l.Line,generations[l.System]))).ToList();
            }
            var accepted=new List<string>();var changed=new HashSet<ulong>();
            // Body lines first: they carry their epoch, so readers start a new tree from them even without the reset line. When scans.jsonl refuses
            // the batch (cap, I/O), the tree lines of systems that changed epoch in it are not written either (no reset without its tree).
            var bodiesWritten=GalaxyOverlay.Append(Path.Combine(Discoveries,"scans.jsonl"),bodyLines.Select(t=>t.Line).ToArray(),DiscoveriesCap);
            if(bodiesWritten){accepted.AddRange(bodyLines.Select(t=>t.Line));changed.UnionWith(bodyLines.Select(t=>t.System));}
            else treeLines=treeLines.Where(t=>!bodyLines.Any(b=>b.System==t.System)||epochsBefore.GetValueOrDefault(t.System)==newEpochs.GetValueOrDefault(t.System)).ToList();
            if(GalaxyOverlay.Append(Path.Combine(Discoveries,ClientTreesFile),treeLines.Select(t=>t.Line).ToArray(),DiscoveriesCap))
            {accepted.AddRange(treeLines.Select(t=>t.Line));changed.UnionWith(treeLines.Select(t=>t.System));}
            if(GalaxyOverlay.Append(Path.Combine(Discoveries,"stations.jsonl"),stationLines,DiscoveriesCap)){accepted.AddRange(stationLines);changed.UnionWith(approached);}
            if(GalaxyOverlay.Append(Path.Combine(Discoveries,"systems.jsonl"),systemList,DiscoveriesCap))accepted.AddRange(systemList);
            if(accepted.Count>0)lock(gate){foreach(var line in accepted)overlay.ApplyAppended(line);overlay.ReportKeySkips();lastFrame=null;Interlocked.Increment(ref overlayVersion);}
            // The mapping of every changed system is computed here (HTTP path), so RPC67/RPC18 on the replication path see it at once. A system
            // whose mapping neither mattered before nor matters now (a procedural system learning its 1:1 tree) changes no document, except under the
            // fallback-key remap (Unkeyed): there a complete tree freezes the client bodies and brings the hidden surface sites back.
            var relevant=new HashSet<ulong>();
            foreach(var system in changed)
            {
                var before=cachedMaps.GetValueOrDefault(system);
                if(Refresh(system).Matters||before is not null||Unkeyed is {Mode:UnkeyedSurfaceMode.Remap}&&UnkeyedApplies(system))relevant.Add(system);
                // EDO_UNKEYED_STATIONS=planet: the first proven tree freezes the stations' client planets (the next RPC67 answer and document).
                if(FreezeUnkeyedStations(system))relevant.Add(system);
            }
            treeChanged=relevant;
            return accepted.Count;
        }
    }

    /// <summary>
    /// Builds the client-tree lines of one upload (caller holds the gate). Per system, in journal order, against the stored client tree of the
    /// current epoch: a contradicting record writes a reset line and starts the next epoch (that record and the later ones form the new tree);
    /// a record that changes nothing lasting is skipped; several scans of one body in an upload fold into one line. Returns the epoch of every
    /// system the upload touched.
    /// </summary>
    private Dictionary<ulong,int> ClientEvents(List<ClientEvent> events,List<(ulong System,string Line)> bodyLines,List<(ulong System,string Line)> treeLines)
    {
        var epochs=new Dictionary<ulong,int>();
        foreach(var group in events.GroupBy(e=>e.System))
        {
            var system=group.Key;
            var epoch=overlay.Epochs.GetValueOrDefault(system);
            var bodies=overlay.ClientBodies(system).ToDictionary(b=>b.BodyId);
            var facts=overlay.FactsOf(system);
            var queued=new Dictionary<uint,(string? Name,GalaxyBody Patch,int Order)>();
            var lines=new List<(int Order,bool Tree,string Line)>();
            void Flush()
            {
                foreach(var (id,(name,patch,order)) in queued)lines.Add((order,false,BodyLine(system,name,patch,epoch)));
                queued.Clear();
            }
            foreach(var e in group.OrderBy(e=>e.Order))
            {
                // A record older than the current epoch's start belongs to an earlier tree (a re-sent old journal, a co-op friend's file): skipped.
                var at=Unix(e.Stamp);
                if(facts.EpochStart>0&&at<facts.EpochStart)continue;
                if(Contradiction(e,bodies,facts) is {} reason)
                {
                    // Only a record at least as new as the stored tree's newest line can start a new tree; an older contradicting one is skipped.
                    if(at<facts.Stamp)continue;
                    Flush();
                    var fingerprint=$"{bodies.Count}/{facts.NumBodies?.ToString(CultureInfo.InvariantCulture)??"?"}";
                    epoch++;bodies.Clear();facts=new ClientTreeFacts{Epoch=epoch,EpochStart=at==long.MaxValue?0:at,Stamp=at==long.MaxValue?0:at};
                    var next=epoch;
                    lines.Add((e.Order,true,GalaxyJson.Write(w=>{w.WriteStartObject();w.WriteString("format",GalaxyOverlay.ClientTreeFormat);w.WriteString("op","reset");
                        w.WriteNumber("SystemAddress",system);w.WriteNumber("epoch",next);w.WriteString("reason",reason);w.WriteString("previous",fingerprint);
                        w.WriteString("timestamp",e.Stamp);w.WriteString("source",e.Source);w.WriteEndObject();})));
                    OfflineDiagnostics.Current?.Write("info","data.authority","galaxy.clienttree.relearn",
                        "The client's body tree of a system changed (fingerprint mismatch); it is learned again and its placements are remapped.",
                        new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["epoch"]=next.ToString(CultureInfo.InvariantCulture),["reason"]=reason,
                            ["label"]="EVIDENCE"});
                }
                if(e.Body is {} patch)
                {
                    var before=bodies.GetValueOrDefault(patch.BodyId);
                    // Change-neutral fields (GalaxyBody.Lasting): a rescan that only moves the mean anomaly is not appended.
                    if(before is not null&&before.Patch(patch).Lasting()==before.Lasting())continue;
                    bodies[patch.BodyId]=before?.Patch(patch)??patch;
                    if(at!=long.MaxValue&&at>facts.Stamp)facts=facts with{Stamp=at};
                    queued[patch.BodyId]=queued.TryGetValue(patch.BodyId,out var earlier)?(e.SystemName??earlier.Name,earlier.Patch.Patch(patch),earlier.Order):(e.SystemName,patch,e.Order);
                }
                else if(e.Named is {} named)
                {
                    if(named.Type=="Station")
                    {
                        if(facts.Stations.TryGetValue(e.NamedId,out var station)&&station==named.Name||bodies.ContainsKey(e.NamedId)||facts.Named.ContainsKey(e.NamedId))continue;
                        facts=facts with{Stations=new Dictionary<uint,string>(facts.Stations){[e.NamedId]=named.Name}};
                    }
                    else
                    {
                        if(facts.Named.TryGetValue(e.NamedId,out var known)&&known==named)continue;
                        facts=facts with{Named=new Dictionary<uint,ClientBodyName>(facts.Named){[e.NamedId]=named}};
                    }
                    if(at!=long.MaxValue&&at>facts.Stamp)facts=facts with{Stamp=at};
                    var (id,value,written)=(e.NamedId,named,epoch);
                    lines.Add((e.Order,true,GalaxyJson.Write(w=>{w.WriteStartObject();w.WriteString("format",GalaxyOverlay.ClientTreeFormat);w.WriteString("op","body");
                        w.WriteNumber("SystemAddress",system);w.WriteNumber("epoch",written);w.WriteNumber("BodyID",id);w.WriteString("BodyName",value.Name);w.WriteString("BodyType",value.Type);
                        w.WriteString("timestamp",e.Stamp);w.WriteString("source",e.Source);w.WriteEndObject();})));
                }
                else
                {
                    var next=facts with{NumBodies=e.NumBodies??facts.NumBodies,FssBodyCount=e.FssBodyCount??facts.FssBodyCount,AllFound=facts.AllFound||e.AllFound};
                    if(next==facts)continue;
                    facts=at!=long.MaxValue&&at>next.Stamp?next with{Stamp=at}:next;
                    var written=epoch;
                    lines.Add((e.Order,true,GalaxyJson.Write(w=>{w.WriteStartObject();w.WriteString("format",GalaxyOverlay.ClientTreeFormat);w.WriteString("op","facts");
                        w.WriteNumber("SystemAddress",system);w.WriteNumber("epoch",written);
                        if(e.NumBodies is {} n)w.WriteNumber("NumBodies",n);if(e.FssBodyCount is {} c)w.WriteNumber("BodyCount",c);if(e.AllFound)w.WriteBoolean("AllBodiesFound",true);
                        w.WriteString("timestamp",e.Stamp);w.WriteString("source",e.Source);w.WriteEndObject();})));
                }
            }
            Flush();
            foreach(var (_,tree,line) in lines.OrderBy(l=>l.Order))(tree?treeLines:bodyLines).Add((system,line));
            epochs[system]=epoch;
        }
        return epochs;
    }

    /// <summary>A journal timestamp in unix seconds; an unparseable one counts as the newest (journal events always carry ISO timestamps).</summary>
    private static long Unix(string stamp)=>DateTimeOffset.TryParse(stamp,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var parsed)?parsed.ToUnixTimeSeconds():long.MaxValue;

    private static string BodyLine(ulong system,string? name,GalaxyBody patch,int epoch)=>GalaxyJson.Write(w=>{w.WriteStartObject();w.WriteString("format",GalaxyOverlay.BodyFormat);
        w.WriteString("op","upsert");w.WriteNumber("SystemAddress",system);w.WriteNumber("BodyID",patch.BodyId);if(name is not null)w.WriteString("StarSystem",name);
        if(epoch>0)w.WriteNumber("epoch",epoch);w.WriteString("timestamp",patch.Updated);w.WriteString("source",patch.Source);
        w.WriteStartObject("body");patch.WriteFields(w);w.WriteEndObject();w.WriteEndObject();});

    /// <summary>
    /// Why a record contradicts the stored client tree (null: it does not). Fingerprint rule (EVIDENCE: the offline tree is deterministic, body
    /// 13 = "Leesti 2 c" in two sessions): the same BodyID with another name, body type or class, or another NavBeaconScan NumBodies. A missing
    /// value is never a contradiction. Not a contradiction (POLICY, no reset ping-pong): a station index that collides with a body index (the
    /// station pair is not recorded, a scanned body wins) and FSS counts (FSSDiscoveryScan BodyCount and FSSAllBodiesFound Count are not
    /// established to count the same bodies; they only mark completeness).
    /// </summary>
    private static string? Contradiction(ClientEvent e,IReadOnlyDictionary<uint,GalaxyBody> bodies,ClientTreeFacts facts)
    {
        static bool Differ(string? a,string? b)=>a is not null&&b is not null&&!string.Equals(a.Trim(),b.Trim(),StringComparison.OrdinalIgnoreCase);
        if(e.Body is {} body)
        {
            var id=body.BodyId.ToString(CultureInfo.InvariantCulture);
            if(bodies.GetValueOrDefault(body.BodyId) is {} known)
            {
                if(Differ(known.BodyName,body.BodyName))return $"body {id}: name '{known.BodyName}' -> '{body.BodyName}'";
                if(Differ(known.BodyType,body.BodyType))return $"body {id}: type {known.BodyType} -> {body.BodyType}";
                if(Differ(known.PlanetClass,body.PlanetClass)||Differ(known.StarType,body.StarType))return $"body {id}: class changed";
            }
            if(facts.Named.TryGetValue(body.BodyId,out var named)&&Differ(named.Name.Length>0?named.Name:null,body.BodyName))return $"body {id}: name '{named.Name}' -> '{body.BodyName}'";
            return null;
        }
        if(e.Named is {} pair)
        {
            var id=e.NamedId.ToString(CultureInfo.InvariantCulture);
            if(pair.Type=="Station")return null;
            var name=pair.Name.Length>0?pair.Name:null;
            if(bodies.GetValueOrDefault(e.NamedId) is {} known&&Differ(known.BodyName,name))return $"body {id}: name '{known.BodyName}' -> '{name}'";
            if(facts.Named.TryGetValue(e.NamedId,out var before)&&Differ(before.Name.Length>0?before.Name:null,name))return $"body {id}: name '{before.Name}' -> '{name}'";
            return null;
        }
        if(e.NumBodies is {} count&&facts.NumBodies is {} stored&&count!=stored&&bodies.Count>0)return $"NumBodies {stored} -> {count}";
        return null;
    }

    /// <summary>A named body of a location event (Body/BodyName + BodyID; BodyType "Null" = no body, skipped); null when absent or invalid.</summary>
    private static (uint Id,ClientBodyName Name)? NamedBody(JsonElement e,string nameMember,string? type)
    {
        if(!e.TryGetProperty("BodyID",out var b)||b.ValueKind!=JsonValueKind.Number||!b.TryGetUInt32(out var id)||id>GalaxyJson.MaximumBodyId)return null;
        if(type is null or "Null"||GalaxyJson.Text(e,nameMember) is not {Length:>0} name)return null;
        return (id,new ClientBodyName(name,type));
    }
    private static int? Count(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out var n)&&n is >=0 and <=4096?n:null;
    private readonly object appendGate=new();
    /// <summary>Size cap of each discoveries file (bytes); an append beyond it is refused and nothing is folded into memory.</summary>
    internal long DiscoveriesCap{get;init;}=GalaxyOverlay.MaximumFile;
    /// <summary>Diagnostics and tests: folded overlay records (bodies + stations), independent of the number of lines read.</summary>
    internal int FoldedRecords{get{lock(gate)return overlay.Bodies.Values.Sum(map=>map.Count)+overlay.Stations.Values.Sum(map=>map.Count);}}

    /// <summary>
    /// True when a reported settlement position is one this server has served or could have served (the client renders our documents, and
    /// a copy cached before a pack was staged may still show an older point): the placement served now, the POLICY fallback point of the market
    /// (it depends on the market id only), the sidecar's coordinates or the station pack's. Such a report is not a discovery; recording it would
    /// let an echo of a fallback outrank the community data forever. Caller holds the lock.
    /// </summary>
    private bool Echo(ulong system,ulong market,double lat,double lon,(SystemBodySites? Sidecar,SystemBodySites? Merged) served)
    {
        static bool Same(double latitude,double longitude,double otherLatitude,double otherLongitude)
            =>Math.Abs(latitude-otherLatitude)<1e-4&&Math.Abs(((longitude-otherLongitude)%360+540)%360-180)<1e-4;
        if(served.Merged?.Sites.GetValueOrDefault(market) is {} now&&Same(lat,lon,now.Latitude,now.Longitude))return true;
        if(served.Sidecar?.Sites.GetValueOrDefault(market) is {} side&&Same(lat,lon,side.Latitude,side.Longitude))return true;
        var fallback=BodySiteCatalog.FallbackPlacement(market,0,"",1);
        if(Same(lat,lon,fallback.Latitude,fallback.Longitude))return true;
        return Shard(StationPack(),system)?.Stations.FirstOrDefault(s=>s.MarketId==market) is {Latitude:{} packLat,Longitude:{} packLon}&&Same(lat,lon,packLat,packLon);
    }

    private SystemBodySites? SafeSites(ulong system,SystemBodySites? sidecar)
    {
        try{return Sites(system,sidecar);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return sidecar;}
    }

    private static GalaxyStation? StationPatch(JsonElement e,ulong market,bool approach,string source,string stamp)
    {
        var type=GalaxyJson.Text(e,"StationType");
        if(type=="FleetCarrier"||GalaxyJson.Text(e,"StationGovernment")=="$government_Carrier;")return null;
        string? Localised(string name)=>GalaxyJson.Text(e,name+"_Localised")??(GalaxyJson.Text(e,name) is {} raw&&!raw.StartsWith('$')?raw:null);
        string? faction=null,state=null;
        if(e.TryGetProperty("StationFaction",out var f)&&f.ValueKind==JsonValueKind.Object){faction=GalaxyJson.Text(f,"Name");state=GalaxyJson.Text(f,"FactionState");}
        (int,int,int)? pads=null;
        if(e.TryGetProperty("LandingPads",out var p)&&p.ValueKind==JsonValueKind.Object)
            pads=(Pad(p,"Small"),Pad(p,"Medium"),Pad(p,"Large"));
        GalaxyEconomyShare[]? economies=null;
        if(e.TryGetProperty("StationEconomies",out var list)&&list.ValueKind==JsonValueKind.Array&&list.GetArrayLength()<=32)
            economies=list.EnumerateArray().Where(item=>item.ValueKind==JsonValueKind.Object)
                .Select(item=>(Name:GalaxyJson.Text(item,"Name_Localised")??"",Share:GalaxyJson.NonNegative(GalaxyJson.Number(item,"Proportion"))??0))
                .Where(item=>item.Name.Length>0).Select(item=>new GalaxyEconomyShare(item.Name,item.Share)).ToArray();
        double? latitude=null,longitude=null;uint? body=null;
        if(approach)
        {
            latitude=GalaxyJson.Number(e,"Latitude");longitude=GalaxyJson.Number(e,"Longitude");
            if(latitude is not(>=-90 and <=90)||longitude is not(>=-360 and <=360)){latitude=null;longitude=null;}
            body=e.TryGetProperty("BodyID",out var b)&&b.ValueKind==JsonValueKind.Number&&b.TryGetUInt32(out var id)&&id<=GalaxyJson.MaximumBodyId?id:null;
            if(body is null){latitude=null;longitude=null;}
        }
        return new(market)
        {
            StationName=GalaxyJson.Text(e,approach?"Name":"StationName"),StationType=type,Surface=approach?true:null,
            DistFromStarLS=GalaxyJson.NonNegative(GalaxyJson.Number(e,"DistFromStarLS")),LandingPads=pads,StationEconomy=Localised("StationEconomy"),StationEconomies=economies,
            FactionName=faction,FactionState=state,StationGovernment=Localised("StationGovernment"),StationAllegiance=GalaxyJson.Text(e,"StationAllegiance"),
            BodyName=approach?GalaxyJson.Text(e,"BodyName"):null,BodyId=body,Latitude=latitude,Longitude=longitude,
            Source=source,Updated=stamp,PlacementRank=latitude is not null?GalaxyRank.Player:0,
        };
        static int Pad(JsonElement pads,string name)=>pads.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out var n)&&n is >=0 and <=1000?n:0;
    }

    // ---------------------------------------------------------------- layers (callers hold the lock)

    /// <summary>The dump frame: body-pack shard, the pack's overlay and official lines (the client's own journal lines excluded).</summary>
    private IReadOnlyList<GalaxyBody> DumpBodies(ulong address)=>MergedBodies(address,client:false).Bodies;

    /// <summary>
    /// The bodies by client index (carrier poses, exploration values): the dump folded with the client's lines while the client tree agrees with
    /// the dump (1:1); the client tree alone when it contradicts the dump or the system is hand-authored and not confirmed (dump indices there
    /// name other bodies or none). Caller holds the gate.
    /// </summary>
    private IReadOnlyList<GalaxyBody> ClientFrameBodies(ulong address)
    {
        var dumpList=DumpBodies(address);
        var map=MapOf(address,dumpList,null,MergedStations(address).Stations);
        return map.State is ClientTreeState.Unknown or ClientTreeState.Identity?MergedBodies(address).Bodies:overlay.ClientBodies(address);
    }

    /// <summary>
    /// The community record of a system's bodies (caller holds the gate): the body-pack shard's when it lists bodies, else the deep pack's (the lowest
    /// community layer: it never overrides the body pack), else the body-pack record (name only) or null. Overlay lines fold on top of either.
    /// </summary>
    private BodySystem? DumpRecord(ulong address)
    {
        var shard=Shard(BodyPack(),address);
        return shard is {Bodies.Length:>0}?shard:Deep(address)??shard;
    }

    private (string Name,IReadOnlyList<GalaxyBody> Bodies) MergedBodies(ulong address,bool client=true)
    {
        if(address is 0 or >GalaxyJson.SystemMask)return ("",[]);
        EnsureDiscoveries();
        var shard=DumpRecord(address);
        if(overlay.Bodies.GetValueOrDefault(address) is not {} folded)return (shard?.Name??"",shard?.Bodies??[]);
        var map=(shard?.Bodies??[]).ToDictionary(body=>body.BodyId);
        foreach(var (id,slots) in folded)
        {
            map.TryGetValue(id,out var current);
            for(var index=0;index<slots.Length;index++)
            {
                var slot=slots[index];
                if(slot is null||!client&&index==1)continue;
                if(slot.Deleted)current=null;
                if(slot.Patch is {} patch)current=current is null?patch:current.Patch(patch);
            }
            if(current is null)map.Remove(id);else map[id]=current;
        }
        return (shard?.Name??"",map.Values.OrderBy(body=>body.BodyId).ToArray());
    }

    /// <param name="journals">False: without the stations and members the players' own journals reported (slot 1, <see cref="GalaxyOverlay.Index"/>).</param>
    private (string Name,IReadOnlyList<GalaxyStation> Stations) MergedStations(ulong address,bool journals=true)
    {
        if(address is 0 or >GalaxyJson.SystemMask)return ("",[]);
        EnsureDiscoveries();
        var shard=Shard(StationPack(),address);
        if(overlay.Stations.GetValueOrDefault(address) is not {} folded)return (shard?.Name??"",shard?.Stations??[]);
        var map=(shard?.Stations??[]).ToDictionary(station=>station.MarketId);
        foreach(var (id,slots) in folded)
        {
            map.TryGetValue(id,out var current);
            for(var index=0;index<slots.Length;index++)
            {
                if(slots[index] is not {} slot||!journals&&index==1)continue;
                var rank=GalaxyOverlay.RankOf(index);
                if(slot.Deleted)current=null;
                if(slot.Patch is {} patch)current=current is null?patch with{PlacementRank=patch.Latitude is not null?rank:0}:current.Patch(patch,rank);
            }
            if(current is null)map.Remove(id);else map[id]=current;
        }
        return (shard?.Name??"",map.Values.OrderBy(station=>station.MarketId).ToArray());
    }

    /// <summary>A damaged shard is "no data" for its systems (fail closed per system), reported once per shard.</summary>
    private T? Shard<T>(GalaxyPackShards<T>? pack,ulong address) where T:class
    {
        try{return pack?.Get(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if(reportedShards.Add(pack!.Root+"/"+GalaxyShardKey.Of(address)))
                OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.shard.invalid","A galaxy pack shard is unreadable; its systems are served without pack data.",
                    new Dictionary<string,string?>{["shard"]=GalaxyShardKey.Of(address)},error);
            return null;
        }
    }
    private readonly HashSet<string> reportedShards=new(StringComparer.Ordinal);

    /// <summary>The deep pack's record (caller holds the gate). A damaged index or block is "no data" for its systems, reported once per fault.</summary>
    private BodySystem? Deep(ulong address)
    {
        var pack=DeepPack();
        try{return pack?.Get(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if(reportedShards.Add(pack!.Root+"/"+error.Message))
                OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.deeppack.invalid","A galaxy deep pack block or its index is unreadable; its systems are served without deep data.",
                    new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture)},error);
            return null;
        }
    }

    /// <summary>The deep pack (manifest only; the index is verified on the first lookup or by <see cref="PrepareDeepPack"/>). Caller holds the gate.</summary>
    private GalaxyDeepPack<BodySystem>? DeepPack()
    {
        if(deep is not null||Root is null)return deep;
        var now=Clock();
        if(now<nextDeepAttempt)return null;
        nextDeepAttempt=now+RetrySeconds;
        try{deep=GalaxyDeepPack<BodySystem>.TryOpen(Path.Combine(Root,DeepPackDirectory),ParseDeepBodies,BodyBytes,deepBudget,Clock);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.deeppack.unavailable","Galaxy deep pack could not be opened; retried after a backoff.",exception:error);
        }
        return deep;
    }

    /// <summary>
    /// Verifies the deep pack's index now (sha256, order, bounds: one streaming pass over index.bin), outside the store's gate, so the first lookup
    /// does not pay for it (a lookup arriving during the pass waits for it). Called by the host on its background thread of the lowest priority; a
    /// failure is reported and retried by lookups.
    /// </summary>
    public void PrepareDeepPack()
    {
        GalaxyDeepPack<BodySystem>? pack;
        lock(gate)pack=DeepPack();
        try{pack?.Prepare();}
        catch(InvalidDataException error)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.deeppack.index","Galaxy deep pack index failed verification; deep data is not served until it is restaged.",exception:error);
        }
    }
    private static long BodyBytes(BodySystem system)=>64+GalaxyJson.Chars(system.Name)+system.Bodies.Sum(body=>body.EstimatedBytes);

    private void EnsureDiscoveries()
    {
        if(discoveriesRead)return;
        discoveriesRead=true;
        if(Discoveries is null)return;
        foreach(var file in new[]{"scans.jsonl","stations.jsonl","systems.jsonl",ClientTreesFile})
        {
            try{overlay.Read(Path.Combine(Discoveries,file),workspace:true);}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException)
            {
                OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.discoveries.unreadable","Galaxy discoveries file could not be read; it is not appended to this session.",
                    new Dictionary<string,string?>{["file"]=file},error);
            }
        }
        overlay.ReportKeySkips();
        Interlocked.Increment(ref overlayVersion);
    }

    /// <summary>
    /// A reader of the body pack's own shards that shares nothing with this store: its own LRU of <paramref name="budget"/> bytes and its own
    /// lock, pack records only (no pack overlay, deep pack, discoveries or client lines), so its answers depend only on the staged pack. For the
    /// replication path (RPC18 beacon star facts, NativeSystemPoi): it never takes this store's gate and never counts in
    /// <see cref="BodyShardLoads"/>. Null without a staged body pack; an invalid manifest or shard throws <see cref="InvalidDataException"/>.
    /// </summary>
    internal Func<ulong,IReadOnlyList<GalaxyBody>?>? IndependentBodyReader(long budget)
    {
        if(Root is null)return null;
        var pack=GalaxyPackShards<BodySystem>.TryOpen(Path.Combine(Root,"body-pack"),BodyPackFormat,BodyShardFormat,ParseBodies,BodyBytes,budget,Clock);
        return pack is null?null:address=>pack.Get(address)?.Bodies;
    }

    private GalaxyPackShards<BodySystem>? BodyPack()
    {
        if(bodies is not null||Root is null)return bodies;
        var now=Clock();
        if(now<nextBodyAttempt)return null;
        nextBodyAttempt=now+RetrySeconds;
        try
        {
            bodies=GalaxyPackShards<BodySystem>.TryOpen(Path.Combine(Root,"body-pack"),BodyPackFormat,BodyShardFormat,ParseBodies,BodyBytes,bodyBudget,Clock);
            if(bodies is not null)ReadPackOverlay(Path.Combine(bodies.Root,"overlay","scans.jsonl"));
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.bodypack.unavailable","Galaxy body pack could not be opened; retried after a backoff.",exception:error);
        }
        return bodies;
    }

    private GalaxyPackShards<StationSystem>? StationPack()
    {
        if(stations is not null||Root is null)return stations;
        var now=Clock();
        if(now<nextStationAttempt)return null;
        nextStationAttempt=now+RetrySeconds;
        try
        {
            stations=GalaxyPackShards<StationSystem>.TryOpen(Path.Combine(Root,"station-pack"),StationPackFormat,StationShardFormat,ParseStations,
                system=>64+GalaxyJson.Chars(system.Name)+system.Stations.Sum(station=>station.EstimatedBytes),stationBudget,Clock);
            if(stations is not null)ReadPackOverlay(Path.Combine(stations.Root,"overlay","stations.jsonl"));
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.stationpack.unavailable","Galaxy station pack could not be opened; retried after a backoff.",exception:error);
        }
        return stations;
    }

    private void ReadPackOverlay(string path)
    {
        try{overlay.Read(path,workspace:false);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.overlay.unreadable","A galaxy pack overlay could not be read; its lines are not served.",exception:error);
        }
    }

    /// <summary>A body-pack shard system value (edo-body-pack-shard/1: StarSystem, bodies).</summary>
    private static BodySystem ParseBodies(JsonElement value,ulong address)=>new(GalaxyJson.Text(value,"StarSystem")??"",BodyList(value));
    /// <summary>A deep-pack line (edo-body-deep/1: a, s, bodies); the bodies use the shard schema, so the same parser reads them.</summary>
    private static BodySystem ParseDeepBodies(JsonElement value,ulong address)=>new(GalaxyJson.Text(value,"s")??"",BodyList(value));
    /// <summary>The "bodies" array of a body-pack shard system or a deep-pack line (same record schema and units, tools/body_pack.py export):
    /// bodies without a valid BodyID are skipped, duplicates keep the first, sorted by BodyID.</summary>
    private static GalaxyBody[] BodyList(JsonElement value)
    {
        var list=new List<GalaxyBody>();
        if(value.TryGetProperty("bodies",out var bodies))
        {
            if(bodies.ValueKind!=JsonValueKind.Array||bodies.GetArrayLength()>4096)throw new InvalidDataException("Galaxy body pack system has an invalid body list.");
            foreach(var body in bodies.EnumerateArray())
                if(body.ValueKind==JsonValueKind.Object&&body.TryGetProperty("BodyID",out var id)&&id.ValueKind==JsonValueKind.Number&&id.TryGetUInt32(out var index)&&index<=GalaxyJson.MaximumBodyId)
                    list.Add(GalaxyBody.Read(body,index,"",""));
        }
        return list.DistinctBy(body=>body.BodyId).OrderBy(body=>body.BodyId).ToArray();
    }

    private static StationSystem ParseStations(JsonElement value,ulong address)
    {
        var list=new List<GalaxyStation>();
        if(value.TryGetProperty("stations",out var items))
        {
            if(items.ValueKind!=JsonValueKind.Array||items.GetArrayLength()>4096)throw new InvalidDataException("Galaxy station pack system has an invalid station list.");
            foreach(var item in items.EnumerateArray())
                if(item.ValueKind==JsonValueKind.Object&&item.TryGetProperty("MarketID",out var id)&&id.ValueKind==JsonValueKind.Number&&id.TryGetUInt64(out var market)&&market!=0)
                    list.Add(GalaxyStation.Read(item,market,"",""));
        }
        return new(GalaxyJson.Text(value,"StarSystem")??"",list.DistinctBy(station=>station.MarketId).OrderBy(station=>station.MarketId).ToArray());
    }

    private SystemEconomy? EconomySystem(ulong address)
    {
        try{return Economy?.Invoke()?.GetSystem(address);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){return null;}
    }

    /// <summary>
    /// Opens the packs (manifests and their overlays; the deep pack's manifest only, its index is verified lazily or by <see cref="PrepareDeepPack"/>)
    /// and reads the workspace discoveries now, so the first lookups (also from the UDP path: carrier poses, mission destinations) do not pay for
    /// it. Called by the host at startup; safe to call again.
    /// </summary>
    public void Warm()
    {
        ulong[] learned;
        lock(gate){EnsureDiscoveries();BodyPack();StationPack();DeepPack();learned=overlay.Facts.Keys.Union(overlay.Bodies.Where(p=>p.Value.Values.Any(slots=>slots[1] is not null)).Select(p=>p.Key)).ToArray();}
        // Every system with a client tree gets its mapping now (startup, off the replication path): RPC66 for a route arrives before any
        // starsystem document is built, and RPC67 answers are memoised per key.
        foreach(var system in learned)
        {
            try{Refresh(system);}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        }
    }

    /// <summary>Diagnostics and tests: body-pack shard loads into the cache (the replication path must never cause one).</summary>
    internal long BodyShardLoads=>Volatile.Read(ref bodies)?.ShardLoads??0;

    /// <summary>Diagnostics and tests: deep-pack block loads (the replication path and the hand-authored index must never cause one).</summary>
    internal long DeepBlockLoads{get{lock(gate)return deep?.BlockLoads??0;}}
    /// <summary>Diagnostics and tests: estimated bytes and systems of the deep-pack cache.</summary>
    internal (long Bytes,int Systems) DeepCacheState(){lock(gate)return (deep?.CachedBytes??0,deep?.CachedSystems??0);}

    /// <summary>Diagnostics and tests: shard reads that failed (served from the negative cache until their backoff ends).</summary>
    internal long ShardFailures{get{lock(gate)return (bodies?.ShardFailures??0)+(stations?.ShardFailures??0);}}

    /// <summary>Diagnostics and tests: estimated bytes and shard counts of the two caches.</summary>
    internal (long BodyBytes,int BodyShards,long StationBytes,int StationShards) CacheState()
    {
        lock(gate)return (bodies?.CachedBytes??0,bodies?.CachedShards??0,stations?.CachedBytes??0,stations?.CachedShards??0);
    }
}
