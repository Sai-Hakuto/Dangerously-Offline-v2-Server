using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;
using ClientTreeState=DangerouslyOffline.Core.Galaxy.ClientTreeState;

namespace DangerouslyOffline.Core;

/// <summary>
/// RPC18 system markers for the UDP path (<see cref="SystemPoi"/>). Called from replication sessions under the world gate, so it owns
/// its own economy-pack handle and body-site sidecar behind one lock instead of sharing the HTTP-serialized starsystem catalog.
/// A system listed in the private captured overlay (<see cref="SystemPoiOverlay"/>, env EDO_SYSTEM_POI_OVERLAY) is served its captured
/// markers as a base; every other system gets the <see cref="SystemPoi.Plan"/> rule. Without pack/sidecar data no rule markers are served
/// (the RPC module then answers with the empty list); an unreadable pack or sidecar is reported once per backoff and treated as absent.
/// An invalid overlay is reported and ignored until restart (rule markers only); an unreadable one is retried after the backoff.
/// Rule markers are POLICY (hash-placed, not official data): the first time a system is served rule markers, the log gets one
/// <c>world.objects.policy-placed</c> line with the system and the marker counts (once per system per process).
/// <para>Captured anchors must exist in the client's tree: the client resolves every item anchor against its own generated bodies and a missing
/// body is a null dereference (authored-bodies-334925.md 11.9, the Leesti minidump). The captured anchors are official body indices, so they are
/// trusted only when the system is served with its official key (<see cref="NativeSystemKeys.HasOfficial"/>: the client then generates the
/// official tree) and the client tree does not contradict it (no mapping yet, or <see cref="ClientTreeState.Identity"/>). Otherwise the captured
/// nav beacons (kind 2, anchored to the arrival star, body 0, 1 or 2, or in 2 close binaries to the pair barycentre, body 1 or 2) are kept, the kind-0 items (planets, moons)
/// and the ring-anchored resource sites (kind 3) are dropped, and the rule's resource sites on the rings the client confirmed take their place
/// (as for any uncaptured system without trusted anchors, below). That is logged once per system as <c>world.objects.anchor-unverified</c>
/// (RPC17 path only).</para>
/// <para>Rule resource sites follow the same trust: with trusted anchors they sit on the sidecar's (official) ring indices; otherwise only on
/// the rings the client itself confirmed (<see cref="Galaxy.GalaxyStore.ClientConfirmedRings"/>: a ring the client named at its own BodyID, with
/// the radii of its parent's Scan), never on a dump ring index or a guessed one. No confirmed ring: the nav beacon only. Each new confirmed ring
/// set is logged once as <c>world.objects.client-rings</c>. RPC17 is asked again at every instance change (live 2026-11-10: three replies for
/// one system in ten minutes), so a ring confirmed during a visit gets its sites at the next reply; a ring's sites depend only on the system and
/// that ring (<see cref="ConfirmedRingSiteBound"/>), so a later reply adds sites and never moves or drops one already served (except after the
/// client tree is re-learned, when the old ring indices are no longer evidence).</para>
/// <para>The rule beacon's anchor and distance follow the arrival star's class and size (<see cref="SystemPoi.BeaconPlacementOf"/>). Star facts
/// come from the staged body pack through this class's own reader (<see cref="Galaxy.GalaxyStore.IndependentBodyReader"/>: its own small
/// shard cache and lock, never the galaxy store's gate, pack records only), read only by <see cref="WarmStars"/> off the replication path
/// (the HTTP dispatch: a starsystem document, commander/hyperspace and every request naming a system, the committed current system after
/// each call and login; the NPC carrier route stops on a background thread). The replication path (RPC17 and the carrier placement that
/// shares these markers) reads the per-process decision only: a system not warmed yet is decided "unknown" at that moment (the former band,
/// logged once as <c>rpc18.stars.cold</c>) and keeps that decision for the process, as does a failed read, so a beacon never moves between
/// replies of one process. With trusted anchors a close-binary arrival star's beacon is anchored to the pair's barycentre (an official body of
/// the client's tree); otherwise to the client-frame main star.</para>
/// <para>Captured beacons follow the same trust: with untrusted anchors only a captured beacon on the client-frame main star is kept; one
/// anchored elsewhere (Marditj and Bentin: a barycentre the client's own tree may lack, a null-body crash) is replaced by the rule beacon.</para>
/// </summary>
internal sealed class NativeSystemPoi
{
    private const long RetrySeconds=30;
    private readonly string? packDirectory,overlayPath;
    private readonly Func<long> clock;
    private readonly object gate=new();
    private EconomyPack? pack;private BodySiteCatalog? sites;private SystemPoiOverlay? overlay;private bool overlayRefused;
    private long nextAttempt=long.MinValue,nextOverlayAttempt=long.MinValue;
    private readonly HashSet<ulong> policyLogged=[],anchorLogged=[];
    private readonly Dictionary<ulong,string> ringsLogged=[];
    /// <summary>
    /// Resource-site bound of a plan on client-confirmed rings: the RPC18 bound minus the beacon, instead of <see cref="SystemPoi.MaximumResourceSites"/>.
    /// POLICY: a ring carries at most 4 sites, so the 16-site cap would let a newly confirmed lower-index ring evict sites already served on a
    /// higher one; this bound is reached only with more than 15 confirmed rings.
    /// </summary>
    internal const int ConfirmedRingSiteBound=EdServerInstanceDefinitionMessageCodec.MaximumItems-1;
    /// <summary>Whether a system is served with its official key; tests replace it (default: the opt-in key table).</summary>
    internal Func<ulong,bool> HasOfficialKey{get;set;}=NativeSystemKeys.HasOfficial;
    /// <summary>The client-tree state of a system; tests replace it (default: the mapping the HTTP path last computed, null when none).</summary>
    internal Func<ulong,ClientTreeState?>? TreeState{get;set;}
    /// <summary>The rings the client confirmed in a system; tests replace it (default: <see cref="Galaxy.GalaxyStore.ClientConfirmedRings"/>, none
    /// without a galaxy store).</summary>
    internal Func<ulong,IReadOnlyList<RingBody>>? ConfirmedRings{get;set;}
    /// <summary>The public bodies of a system for the beacon's star facts; tests replace it (default: the galaxy store's body pack through
    /// <see cref="Galaxy.GalaxyStore.IndependentBodyReader"/>, none without a store or pack).</summary>
    internal Func<ulong,IReadOnlyList<Galaxy.GalaxyBody>?>? StarBodies{get;set;}
    /// <summary>The client-frame main star of a system for captured beacons with untrusted anchors; tests replace it (default: the sidecar's main
    /// star through the cached client-tree mapping, as the rule beacon uses).</summary>
    internal Func<ulong,uint?>? ClientMainStar{get;set;}
    /// <summary>Managed-size budget of the beacon star reader's own shard cache.</summary>
    internal const long StarReaderBudget=24L<<20;
    /// <summary>The body-pack reader and its opening backoff; guarded by <see cref="warmGate"/>, never touched under <see cref="gate"/>.</summary>
    private Func<ulong,IReadOnlyList<Galaxy.GalaxyBody>?>? starReader;private Galaxy.GalaxyStore? starReaderStore;private long nextStarReaderAttempt=long.MinValue;
    private readonly object warmGate=new();
    private const ulong SystemMask=(1UL<<55)-1;
    /// <summary>The per-process star-fact decision of each system (guarded by <see cref="gate"/>): its stars and barycentres (empty: the pack lacks
    /// the system), or null for "unknown" (not warmed before the first reply, or the read failed). Never replaced once set: the beacon must not
    /// move within a process. Unbounded (a few small records per visited system).</summary>
    private readonly Dictionary<ulong,IReadOnlyList<Galaxy.GalaxyBody>?> starMemo=[];
    /// <summary>The beacon placement of the last <see cref="Planned"/> call (caller holds the gate), for the policy log line.</summary>
    private BeaconPlacement? lastBeacon;

    /// <param name="packDirectory">Economy pack root; null reads EDO_ECONOMY_PACK, "" disables pack data.</param>
    /// <param name="overlayPath">Captured marker overlay file; null reads EDO_SYSTEM_POI_OVERLAY, "" disables it.</param>
    internal NativeSystemPoi(string? packDirectory,Func<long> clock,string? overlayPath=null)
    {
        this.packDirectory=packDirectory??Environment.GetEnvironmentVariable(NativeStarsystemCatalog.PackVariable);this.clock=clock;
        this.overlayPath=overlayPath??Environment.GetEnvironmentVariable(SystemPoiOverlay.Variable);
    }

    /// <summary>Optional visit-stable solo policy. Invoked outside the marker lock only for an eligible visible nav beacon, never for carrier parking.</summary>
    internal Func<ulong,BeaconVisit>? BeaconTraffic{get;set;}
    internal Func<ulong,BeaconVisit>? CapturedBeaconTraffic{get;set;}
    /// <summary>RPC18 and RPC10 read the same visit policy over the same verified placements.</summary>
    internal IReadOnlyList<InstanceDefinitionItem> Items(ulong address)=>SystemPoi.VisitBeacons(address,Items(address,logPolicy:true),BeaconTraffic,CapturedBeaconTraffic);
    /// <summary>The same markers for internal placement (carrier parking): never logs, so the policy line marks a system the client asked for.</summary>
    internal IReadOnlyList<InstanceDefinitionItem> ItemsWithoutLog(ulong address)=>Items(address,logPolicy:false);

    private IReadOnlyList<InstanceDefinitionItem> Items(ulong address,bool logPolicy)
    {
        lock(gate)
        {
            OpenOverlay();
            if(overlay?.Get(address) is {} captured)return Verified(address,captured,logPolicy);
            var planned=Planned(address,logPolicy);
            if(logPolicy&&planned.Count>0&&policyLogged.Add(address))
                OfflineDiagnostics.Current?.Write("info","data.authority","world.objects.policy-placed",
                    "No captured RPC18 reply for this system: its nav beacon and resource sites are placed by the local rule (POLICY), not official data.",
                    new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture),
                        ["beacons"]=planned.Count(i=>i.Kind==2).ToString(CultureInfo.InvariantCulture),
                        ["resourceSites"]=planned.Count(i=>i.Kind==3).ToString(CultureInfo.InvariantCulture),
                        ["beaconTemplate"]=planned.FirstOrDefault(i=>i.Kind==2)?.Template.ToString(CultureInfo.InvariantCulture),
                        ["beaconAnchor"]=lastBeacon?.Anchor.ToString(CultureInfo.InvariantCulture),["beaconDistance"]=lastBeacon?.Distance.ToString("0",CultureInfo.InvariantCulture),
                        ["beaconStarClass"]=lastBeacon?.Class.ToString(),["beaconBasis"]=lastBeacon?.Basis});
            return planned;
        }
    }

    /// <summary>True when the captured (official) body indices of <paramref name="address"/> are the client's: official key, no contradicting tree.</summary>
    private bool AnchorsTrusted(ulong address)
    {
        if(!HasOfficialKey(address))return false;
        var state=TreeState is {} source?source(address):Galaxy?.CachedMap(address)?.State;
        return state is null or ClientTreeState.Identity;
    }

    /// <summary>The captured list when its anchors are trusted; else its beacons on the client-frame main star, the rule beacon in place of
    /// any captured beacon anchored elsewhere (a barycentre), and the rule's resource sites (see the class remarks).</summary>
    private IReadOnlyList<InstanceDefinitionItem> Verified(ulong address,IReadOnlyList<InstanceDefinitionItem> captured,bool log)
    {
        if(AnchorsTrusted(address))return captured;
        // Body 0 (the tree's root) exists in every client tree; the client-frame main star is the one the rule anchors to as well.
        var main=ClientMainStar is {} seam?seam(address):ClientFrame(address).Bodies?.MainStar;
        var beacons=captured.Where(i=>i.Kind==2).ToArray();
        var kept=beacons.Where(i=>(i.Anchor&SystemMask)==address&&(uint)(i.Anchor>>55) is var body&&(body==0||body==main)).ToList();
        var replaced=beacons.Length-kept.Count;
        var dropped=captured.Count-beacons.Length;
        if(replaced==0&&dropped==0)return captured;
        IReadOnlyList<InstanceDefinitionItem> planned=replaced>0||captured.Any(i=>i.Kind==3)?Planned(address,log):[];
        var ruleBeacons=replaced>0&&kept.Count==0?planned.Where(i=>i.Kind==2).ToArray():[];
        // Keep a recorded compromise even when its old anchor is unsafe. Take the entire pose from the client-frame rule.
        if(ruleBeacons.Length==1&&beacons is [{Template:SystemPoi.BeaconFederation80 or SystemPoi.BeaconIndependent80,
            Title:"$MULTIPLAYER_SCENARIO80_TITLE;",Tail:4} capturedThreat])
            ruleBeacons[0]=ruleBeacons[0] with{Template=capturedThreat.Template,Title=capturedThreat.Title,Tail=capturedThreat.Tail};
        kept.InsertRange(0,ruleBeacons);
        var rule=captured.Any(i=>i.Kind==3)?planned.Where(i=>i.Kind==3).ToArray():[];
        kept.AddRange(rule.Take(EdServerInstanceDefinitionMessageCodec.MaximumItems-kept.Count));
        if(log&&anchorLogged.Add(address))
            OfflineDiagnostics.Current?.Write("warning","data.authority","world.objects.anchor-unverified",
                "Captured RPC18 anchors are not verified in the client's tree (no official key, or the client tree contradicts it): only captured nav beacons on the client-frame main star are served (a beacon anchored elsewhere is replaced by the rule beacon); resource sites come from the local rule on the rings the client confirmed (none until it names one).",
                new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture),
                    ["officialKey"]=HasOfficialKey(address).ToString(),
                    ["keptBeacons"]=(beacons.Length-replaced).ToString(CultureInfo.InvariantCulture),
                    ["replacedBeacons"]=replaced.ToString(CultureInfo.InvariantCulture),
                    ["ruleBeacons"]=ruleBeacons.Length.ToString(CultureInfo.InvariantCulture),
                    ["droppedFixed"]=captured.Count(i=>i.Kind==0).ToString(CultureInfo.InvariantCulture),
                    ["droppedLifeClouds"]=captured.Count(i=>i.Kind==4).ToString(CultureInfo.InvariantCulture),
                    ["droppedResourceSites"]=captured.Count(i=>i.Kind==3).ToString(CultureInfo.InvariantCulture),
                    ["ruleResourceSites"]=rule.Length.ToString(CultureInfo.InvariantCulture)});
        return kept;
    }

    /// <summary>The sidecar bodies of a system in the client frame, its allegiance code and the dump main star (caller holds the gate).</summary>
    private (SystemBodySites? Bodies,string Allegiance,uint? DumpMain) ClientFrame(ulong address)
    {
        Open();
        SystemBodySites? bodies=null;var allegiance="";uint? dumpMain=null;
        try
        {
            // The sidecar (SystemPoi.Plan needs MainStar and Rings): this runs on the replication path under the world gate, so it never
            // waits on the galaxy store's gate or shard loads. Systems outside the sidecar get no markers (EVIDENCE in SystemPoi.Plan). The
            // beacon's star facts (Stars) are the per-process decision only; the body pack is read by WarmStars, off this path (one shard
            // parse: about 20 ms, 45 ms for the first read with the manifest, measured 2026-11-11).
            bodies=sites?.Get(address);
            dumpMain=bodies?.MainStar;
            // The client-frame view of the beacon star and ring bodies (GALAXY-STORE.md section 11), from the mapping the HTTP path last
            // computed (no lock, no shard read): dump ring indices are dropped where the client tree contradicts the dump or is not known yet.
            if(Galaxy?.CachedMap(address) is {Matters:true} map)bodies=map.Apply(bodies);
            if(pack?.GetSystem(address) is {} system)
                allegiance=StarsystemDocumentBuilder.Code(system.Allegiance) is {Length:>0} a?a:StarsystemDocumentBuilder.Code(system.ControllingFaction?.Allegiance??"");
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or FormatException or OverflowException or KeyNotFoundException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","rpc18.data.invalid","System marker data is unreadable; no markers are served.",exception:error);
        }
        return (bodies,allegiance,dumpMain);
    }

    /// <summary>The <see cref="SystemPoi.Plan"/> markers from the sidecar in the client frame (caller holds the gate).</summary>
    private IReadOnlyList<InstanceDefinitionItem> Planned(ulong address,bool log)
    {
        var (bodies,allegiance,dumpMain)=ClientFrame(address);
        // Resource sites are anchored to ring bodies by index. Without an official system key the client generates its own planets and rings
        // (authored-bodies-334925.md 10.3), so a dump ring index can name a body the client does not have: the client then dereferences a
        // null body while placing the marker (EliteDangerous64.exe+0x3CE4847 in 3CE4700 via 3CF3720/2EBA1E0; Smei Ti ring 22, test server
        // 2026-11-10; same class as the Leesti crash, 11.9). There the rule plans only on the rings the client itself confirmed (named at its own
        // BodyID, radii from its parent's Scan): the beacon keeps its arrival-star anchor (it depends on the system, its arrival star and the staged body pack), and without a
        // confirmed ring only the beacon is served.
        var trusted=AnchorsTrusted(address);
        var beacon=bodies is null?null:SystemPoi.BeaconPlacementOf(address,bodies.MainStar,Stars(address),trusted,dumpMain);
        lastBeacon=beacon;
        if(trusted)return SystemPoi.Plan(address,bodies,allegiance,beacon:beacon);
        IReadOnlyList<RingBody> confirmed=[];
        if(bodies is not null)
        {
            confirmed=ConfirmedRings is {} source?source(address):Galaxy?.ClientConfirmedRings(address)??[];
            bodies=bodies with{Rings=confirmed};
        }
        var plan=SystemPoi.Plan(address,bodies,allegiance,ConfirmedRingSiteBound,beacon);
        if(log&&confirmed.Count>0)
        {
            var signature=string.Join(",",confirmed.Select(r=>r.BodyId.ToString(CultureInfo.InvariantCulture)));
            if(ringsLogged.GetValueOrDefault(address)!=signature)
            {
                ringsLogged[address]=signature;
                OfflineDiagnostics.Current?.Write("info","data.authority","world.objects.client-rings",
                    "Resource sites are placed by the local rule (POLICY) on the rings the client itself confirmed (its own ring BodyIDs and radii, EVIDENCE); other rings get none.",
                    new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture),["rings"]=signature,
                        ["parents"]=string.Join(",",confirmed.Select(r=>r.Parent.ToString(CultureInfo.InvariantCulture))),
                        ["resourceSites"]=plan.Count(i=>i.Kind==3).ToString(CultureInfo.InvariantCulture),["label"]="POLICY"});
            }
        }
        return plan;
    }

    /// <summary>
    /// True unless the market is a surface port, settlement or installation (<see cref="BodySiteFields.IsSurfaceKind"/>) whose body-site
    /// placement is unknown (the starsystem document then lists it without a body site and the client cannot show it; a placement on a body
    /// that cannot carry it, or not yet confirmed by the client, is withheld by Galaxy.ClientBodyMap and so unknown here).
    /// </summary>
    /// <para>Mission generation is its only reader (INativeMissionWorld.Renderable, NativeMissionServices.MissionUsable): it also answers false for
    /// a market the fallback-key surface rule serves only for a docked commander (<see cref="MissionRenderable"/>).</para>
    internal bool Renderable(ulong address,EconomyMarket market)
    {
        if(!BodySiteFields.IsSurfaceKind(StarsystemDocumentBuilder.StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0).PoiType))return true;
        try{return MissionRenderable(market,Placements(address));}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or FormatException or OverflowException or KeyNotFoundException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","rpc18.data.invalid","Body-site data is unreadable; surface destinations are withheld.",exception:error);
            return false;
        }
    }

    /// <summary>
    /// The one mission predicate over merged placements: an orbital market always; a surface market only with a served placement that is not
    /// <see cref="SystemBodySites.UnkeyedHeld"/>. OWNER RULE (maintainer, 2026-11-28): in a fallback-key system no mission targets a surface site until
    /// the remap serves it on the client's bodies; hidden (hide, remap before the freeze, remap without a place) is already absent from Sites,
    /// and a site kept only for a docked commander is excluded here. With the rule off UnkeyedHeld is empty: unchanged.
    /// </summary>
    internal static bool MissionRenderable(EconomyMarket market,SystemBodySites? placements)
    {
        if(!BodySiteFields.IsSurfaceKind(StarsystemDocumentBuilder.StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0).PoiType))return true;
        return placements is {} served&&served.Sites.ContainsKey(market.MarketId)&&!served.UnkeyedHeld.Contains(market.MarketId);
    }

    /// <summary>The bodysiteId the starsystem document serves for this surface market (placed in the sidecar), else null.</summary>
    internal ulong? PlacedBodySite(ulong address,EconomyMarket market)
    {
        if(!BodySiteFields.IsSurfaceKind(StarsystemDocumentBuilder.StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0).PoiType))return null;
        return Renderable(address,market)?(ulong)BodySiteFields.SyntheticSiteId(market.MarketId):null;
    }

    /// <summary>The sidecar placement (body index, name, radius, position) of a placed surface market, else null.</summary>
    internal BodySite? SurfaceSite(ulong address,EconomyMarket market)
    {
        if(PlacedBodySite(address,market) is null)return null;
        try{return Placements(address)?.Sites.GetValueOrDefault(market.MarketId);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or FormatException or OverflowException or KeyNotFoundException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","rpc18.data.invalid","Body-site data is unreadable; surface destinations are withheld.",exception:error);
            return null;
        }
    }
    /// <summary>
    /// The merged placements of a system (sidecar, then the galaxy store's merge). The gate is held only to open the sidecar: the sidecar and the
    /// galaxy store lock themselves and may read cold shards, which must never stall the replication path's <see cref="Items"/> (the mission board
    /// warm-up and the mission destinations call this for other systems while the client enters a station instance).
    /// </summary>
    private SystemBodySites? Placements(ulong address)
    {
        BodySiteCatalog? sidecar;
        lock(gate){Open();sidecar=sites;}
        return Placements(address,sidecar?.Get(address));
    }
    /// <summary>Test seam: the opened sidecar (null without one).</summary>
    internal BodySiteCatalog? Sidecar{get{lock(gate){Open();return sites;}}}

    /// <summary>The galaxy store (set by the host): the same placement merge as the starsystem document, so Renderable agrees with it. Null: sidecar only.</summary>
    internal Galaxy.GalaxyStore? Galaxy{get;set;}
    private SystemBodySites? Placements(ulong address,SystemBodySites? sidecar)=>Galaxy is {} galaxy?galaxy.Sites(address,sidecar):sidecar;

    /// <summary>
    /// The star facts of a system for its beacon (caller holds the gate): the per-process decision only, never a shard read. The test seam
    /// <see cref="StarBodies"/> is in memory and read directly. Without a galaxy store there is no source (null, nothing decided). A system not
    /// warmed yet is decided "unknown" now (null kept for the process) and logged once as <c>rpc18.stars.cold</c>.
    /// </summary>
    private IReadOnlyList<Galaxy.GalaxyBody>? Stars(ulong address)
    {
        if(starMemo.TryGetValue(address,out var known))return known;
        if(StarBodies is {} seam)
        {
            IReadOnlyList<Galaxy.GalaxyBody>? read=seam(address) is {} all?Kept(all):null;
            starMemo[address]=read;
            return read;
        }
        if(Galaxy is null)return null;
        starMemo[address]=null;
        OfflineDiagnostics.Current?.Write("warning","data.authority","rpc18.stars.cold",
            "Nav beacon star facts were not warmed before the system's first marker reply: its rule beacon uses the unknown-star band for the rest of this process.",
            new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture)});
        return null;
    }
    private static IReadOnlyList<Galaxy.GalaxyBody> Kept(IReadOnlyList<Galaxy.GalaxyBody> all)
        =>all.Where(b=>b.Kind==NativeBodyKind.Star||b.BodyType=="Barycentre").ToArray();

    /// <summary>Warms the star facts of one system (see <see cref="WarmStars(IEnumerable{ulong},TimeSpan?,CancellationToken)"/>).</summary>
    internal void WarmStars(ulong address)=>WarmStars([address]);
    /// <summary>
    /// Reads the star facts of <paramref name="addresses"/> from the body pack, off the replication path: the shard read runs outside
    /// <see cref="gate"/> (only the reader's own lock), and the result is kept only when the system has no decision yet (a reply already decided
    /// it "unknown": that stays). A failed read is kept as "unknown" too (logged), so a beacon never switches band within the process. Returns
    /// the number of systems newly decided. <paramref name="pause"/>: wait between reads (background warm-up).
    /// </summary>
    internal int WarmStars(IEnumerable<ulong> addresses,TimeSpan? pause=null,CancellationToken cancel=default)
    {
        var decided=0;
        foreach(var address in addresses)
        {
            if(cancel.IsCancellationRequested)break;
            if(address is 0||address>SystemMask)continue;
            lock(gate)if(starMemo.ContainsKey(address))continue;
            IReadOnlyList<Galaxy.GalaxyBody>? read;
            lock(warmGate)
            {
                // No pack (or its opening failed and backs off): decided unknown for the process, like a failed read.
                var source=StarBodies??Reader();
                try{read=source is null?null:source(address) is {} all?Kept(all):[];}
                catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
                {
                    read=null;
                    OfflineDiagnostics.Current?.Write("warning","data.authority","rpc18.stars.unavailable",
                        "Body pack shard is unreadable for nav beacon star facts: the system's rule beacon uses the unknown-star band for this process.",
                        new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture)},error);
                }
            }
            lock(gate)if(starMemo.TryAdd(address,read))decided++;
            if(pause is {} wait&&cancel.WaitHandle.WaitOne(wait))break;
        }
        return decided;
    }

    /// <summary>The body-pack reader (caller holds <see cref="warmGate"/>); null without a galaxy store or pack, or while its opening backs off.</summary>
    private Func<ulong,IReadOnlyList<Galaxy.GalaxyBody>?>? Reader()
    {
        if(Galaxy is not {} galaxy)return null;
        if(!ReferenceEquals(starReaderStore,galaxy)){starReader=null;starReaderStore=galaxy;nextStarReaderAttempt=long.MinValue;}
        if(starReader is not null)return starReader;
        var now=clock();
        if(now<nextStarReaderAttempt)return null;
        nextStarReaderAttempt=now+RetrySeconds;
        try{starReader=galaxy.IndependentBodyReader(StarReaderBudget);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","rpc18.stars.unavailable","Body pack could not be opened for nav beacon star facts; retried after a backoff.",exception:error);
        }
        return starReader;
    }

    private void OpenOverlay()
    {
        if(overlay is not null||overlayRefused||string.IsNullOrWhiteSpace(overlayPath))return;
        var now=clock();
        if(now<nextOverlayAttempt)return;
        nextOverlayAttempt=now+RetrySeconds;
        try{overlay=SystemPoiOverlay.Load(overlayPath);}
        catch(Exception error)when(error is InvalidDataException or JsonException)
        {
            overlayRefused=true;
            OfflineDiagnostics.Current?.Write("error","data.authority","rpc18.overlay.invalid","Captured system marker overlay is invalid; rule markers are served until restart.",exception:error);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","rpc18.overlay.unavailable","Captured system marker overlay could not be read; retried after a backoff.",exception:error);
        }
    }

    private void Open()
    {
        if(pack is not null&&sites is not null||string.IsNullOrWhiteSpace(packDirectory))return;
        var now=clock();
        if(now<nextAttempt)return;
        nextAttempt=now+RetrySeconds;
        try
        {
            pack??=EconomyPack.Open(packDirectory,4,blackMarketEverywhere:EconomyPack.BlackMarketEverywhereFromEnvironment(),cacheBytes:128L<<20);
            sites??=BodySiteCatalog.TryOpen(Environment.GetEnvironmentVariable(BodySiteCatalog.Variable) is {Length:>0} configured?configured
                :Path.Combine(pack.Root,BodySiteCatalog.DirectoryName));
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","rpc18.data.unavailable","System marker data could not be opened; retried after a backoff.",exception:error);
        }
    }
}
