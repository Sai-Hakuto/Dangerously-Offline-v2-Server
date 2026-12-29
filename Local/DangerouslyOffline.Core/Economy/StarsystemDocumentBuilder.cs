using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>Built GET /2.0/elite/starsystem document plus counters for diagnostics and tests.</summary>
public sealed record StarsystemDocument(ulong Address,string Json,long CacheUntil,int Factions,int Polities,int Markets,
    IReadOnlyList<ulong> IdsBeyondDoublePrecision,int UnknownStationTypes)
{
    /// <summary>The document's minor factions with their <see cref="FactionIdentity"/> ids (factioninfo, vouchers and reputation read these).</summary>
    public IReadOnlyList<StarsystemFaction> FactionTable{get;init;}=[];
    /// <summary>True for the minimal document of a system the pack has no market data for (no factions, no polities; LOCAL POLICY).</summary>
    public bool Unpopulated{get;init;}
    /// <summary>Surface markets served without body-site members because no placement is known (the client cannot render them).</summary>
    public IReadOnlyList<ulong> UnplacedSurfaceMarkets{get;init;}=[];
    /// <summary>Surface markets served at the POLICY fallback point on the body the sidecar infers (<see cref="BodySite.Inferred"/>).</summary>
    public IReadOnlyList<ulong> InferredSurfaceMarkets{get;init;}=[];
    /// <summary>bodysiteId of every surface market served with body-site members (document order); the only ids a commander's
    /// discoveredBodySites may name for this document.</summary>
    public IReadOnlyList<ulong> PlacedBodySites{get;init;}=[];
    /// <summary>The placed sites marked secret (<see cref="BodySite.Secret"/>): a nav beacon scan does not make them known (POLICY, maintainer).</summary>
    public IReadOnlyList<ulong> SecretBodySites{get;init;}=[];
    /// <summary>Synthetic bodysiteIds of this document's surface markets whose placement is withheld until the client confirms their body
    /// (<see cref="SystemBodySites.Pending"/>), secret ones excluded: a system scan marks them known, and they are served as known once placed.</summary>
    public IReadOnlyList<ulong> PendingBodySites{get;init;}=[];
    /// <summary>Hash of the served surface placements (bodies and poses) and placed site ids; "" for documents not built from placements.</summary>
    public string PlacementSignature{get;init;}="";
    /// <summary>bodysiteId by market id for documents whose site ids are not the host's synthetic ids (pinned official documents); null for
    /// built documents, where a placed market's site id is <see cref="BodySiteFields.SyntheticSiteId"/>.</summary>
    public IReadOnlyDictionary<ulong,ulong>? SiteByMarket{get;init;}
    /// <summary>The document's starsystem.starsystem.lastChanged (0 when the document carries none it wrote itself).</summary>
    public long LastChanged{get;init;}
    /// <summary>True only when the writer applied the on-foot engineer model and terrain profile.</summary>
    internal bool GeneratedEngineerPort{get;init;}
    /// <summary>The BGS state version the document was built from (<see cref="SystemEconomy.BgsVersion"/>; 0: none). A cached document of an
    /// older version is rebuilt.</summary>
    public long BgsVersion{get;init;}
    /// <summary>The visiting-carrier signature the document was built with (NativeStarsystemCatalog.CarrierSignature, NPC shuttle carriers; 0: none).
    /// A cached document with another signature is rebuilt, so a carrier that arrived, departed or changed its departure state is served at once.</summary>
    public long CarrierSignature{get;init;}
    /// <summary>The live state schedule signature the document was built with (NativeLiveStates.Signature; 0: none). A cached document with another
    /// signature is rebuilt, so a scheduled state that started or ended is served at the system's next tick.</summary>
    public long LiveSignature{get;init;}
    /// <summary>The war escalation's stamp of the system when the document was built (docs/TW-WAR-BOARDS-SPEC.md section 15.6; 0: none): a different stamp
    /// rebuilds the cached document.</summary>
    public long WarSignature{get;init;}
    /// <summary>The settlement pins the document was built with (NativeStarsystemCatalog.SettlementPins, <see cref="SystemEconomy.SettlementPins"/>; 0: none):
    /// a different pin set rebuilds the cached document.</summary>
    public long PinSignature{get;init;}
    /// <summary>The learned settlement anchors' version of the system this document was built with (NativeSettlementAnchors.Version; 0: none).</summary>
    public long AnchorSignature{get;init;}
    /// <summary>Markets this document serves with a dark station state (<c>tw_Abandoned</c> or <c>offline</c>: no services, no docking; written by
    /// StarsystemWarPass). The starsystem route serves them normal again to a commander at one of them, or in this system with no other open port
    /// (docs/STATION-STATES.md, safety rules).</summary>
    public IReadOnlyList<ulong> DarkMarkets{get;init;}=[];
    /// <summary>The ports of this document that carry no dark state (StarsystemWarPass; 0 when the pass did not run).</summary>
    public int OpenPorts{get;init;}
    /// <summary>Every market of this document (ports, settlements, installations) served with a dark state: never a mission destination
    /// (NativeStarsystemCatalog.DarkStation).</summary>
    public IReadOnlyList<ulong> UnusableMarkets{get;init;}=[];

    /// <summary>The bodysiteId this document serves for a placed surface market, else null (orbital, unplaced or unknown market).</summary>
    public ulong? SiteOf(ulong marketId)
    {
        if(SiteByMarket is not null)return SiteByMarket.TryGetValue(marketId,out var listed)?listed:null;
        var site=(ulong)BodySiteFields.SyntheticSiteId(marketId);
        return PlacedBodySites.Contains(site)?site:null;
    }
}

/// <summary>One minor faction of a built document. <see cref="Superpower"/> is the allegiance's superpower id (0 = none known);
/// <see cref="States"/> are the normalized active states.</summary>
public sealed record StarsystemFaction(ulong Id,string Name,ulong HomeSystem,string HomeSystemName,double Influence,string Allegiance,ulong Superpower,
    bool Hidden,bool Controller,IReadOnlyList<string> States)
{
    /// <summary>The system whose document lists this faction (its influence is for this system); equals HomeSystem without a galaxy index.</summary>
    public ulong ListedSystem{get;init;}
    public string ListedSystemName{get;init;}="";
    /// <summary>The faction's government code (<see cref="StarsystemDocumentBuilder.Government"/>: "democracy", "prisoncolony", ...; "" when the
    /// source names none). Read by the frontier-justice claims (NativeJustice: money factor and appeal rules, FRONTIER-JUSTICE-DESIGN.md 4.1).</summary>
    public string Government{get;init;}="";
}

/// <summary>
/// Builds a starsystem document from one economy-pack system. Layout follows the captured native
/// document: {discoveredBodySites, starsystem{starsystem{...}, polities, unownedSettlements, tw_rescueMarket, cacheuntil}}.
/// Every member the native reader requires (INTERIM-01 Update 7, see <see cref="StarsystemDocumentContract"/>) is emitted;
/// unknown containers are emitted as {} (a present member with zero elements).
/// Local choices (no game-data provenance) are documented on each mapper below:
/// - minor-faction ids follow <see cref="FactionIdentity"/> ((ordinal &lt;&lt; 55) | home address, proven encoding; home and
///   ordinal are local policy since the pack has no faction ids): the pack's galaxy faction index gives each listed faction one
///   home and so one id in every system (see <see cref="FactionIds"/>); homesystem_id = that home address. Ids with ordinal &gt;= 1 exceed 2^53,
///   as captured official faction ids do (e.g. ordinal 1 and 4 ids in captured documents), so they are not listed as precision risks;
/// - system levels, threshold tables, effects, powerplay_v2, market economies, tw_rescueMarket and wildcard factions follow
///   <see cref="StarsystemProfile"/>; faction states carry active, pending and recovering phases; conflicts pair factions that share a
///   war/civil war/election state (see WriteConflicts);
/// - laws.crimes is the official table of the polity's allegiance and government (<see cref="PolityLaws"/>);
///   restrictedCommodities and illegalMicroresources are {} (no pack source);
/// - polity faction_id (major-faction id) is emitted only for allegiances observed in a real document.
/// Market ids are written as exact JSON integers. Ids at or above 2^53 are kept exact but listed in
/// <see cref="StarsystemDocument.IdsBeyondDoublePrecision"/>: the native reader stores numbers as doubles.
/// </summary>
public static class StarsystemDocumentBuilder
{
    public const ulong MaxExactDouble=1UL<<53;
    /// <summary>Seconds past max(lastChanged, pack build) for a hand-authored system whose placements are withheld until the client tree is learned (POLICY).</summary>
    public const long ClientTreeWithheldOffset=3*3600;
    /// <summary>Seconds past lastChanged (plus the client-tree stamp mod 1 h) for a client-frame document whose tree stamp is not later (POLICY).</summary>
    public const long ClientTreeFrameOffset=4*3600;
    /// <summary>Seconds past max(lastChanged, pack build) for a hand-authored system served 1:1 before any client-tree line (POLICY): past the
    /// withheld stamp (+3 h) and every client-frame stamp of the same base (+4 h + at most 1 h), so a copy served under the former gate is
    /// refetched.</summary>
    public const long ClientTreeAuthoredOffset=5*3600+60;
    /// <summary>Seconds past max(lastChanged, pack build) for a system whose client tree is not learned and has no client line yet (POLICY,
    /// development: placements withheld until the client names their body): past the authored 1:1 stamp (+5 h 1 min) earlier builds
    /// served, so a client holding a copy with guessed placements refetches it.</summary>
    public const long ClientTreePendingOffset=6*3600+120;
    /// <summary>Seconds past the client-tree stamp for a provisional document (tree not learned: name-confirmed bodies only), so it never shares a
    /// stamp with a copy of the same tree stamp served 1:1 or fully mapped by an earlier build (that one kept +0 or +1).</summary>
    public const long ClientTreeProvisionalOffset=2;
    /// <summary>Seconds past the stamp for a document that withholds a surface placement under the landability rule (rule version 1,
    /// development), so a copy cached with that site before the rule is re-read (never past now).</summary>
    public const long UnlandableRuleOffset=5;
    /// <summary>Seconds past the stamp for a document that withholds a surface placement on another body than its own (substitute or class match,
    /// development): past the +1 a copy with that substituted site carried (its moved distance), so it is re-read (never past now).</summary>
    public const long OtherBodyRuleOffset=7;
    /// <summary>Seconds past the stamp for a keyed document that serves a surface placement on another body than its own (<see cref="SystemBodySites.KeyedSubstituted"/>,
    /// owner 2026-12-04): past a copy cached while that site was withheld (+7, plus the moved-distance +1), so it is re-read (never past now).</summary>
    public const long KeyedSubstituteOffset=9;
    /// <summary>Stamp offset of a document whose surface placements the fallback-key surface rule withheld (<see cref="SystemBodySites.UnkeyedWithheld"/>,
    /// EDO_UNKEYED_SURFACE): past a copy cached with the 1:1 placements of a system the client generates on its own.</summary>
    public const long UnkeyedRuleOffset=11;
    /// <summary>Stamp offset of a document whose orbital stations the fallback-key rule serves star-relative (<see cref="SystemBodySites.OrbitalDistances"/>:
    /// distFromSystem is the served orbit): past a copy cached with the pack distances; the warm orbit one second past the cold one (no star facts yet), so a cold copy is re-read;
    /// two more when a station orbits a frozen client planet (EDO_UNKEYED_STATIONS=planet: distFromSystem is that planet's distance), so a star-orbit copy is re-read.</summary>
    public const long UnkeyedStationOffset=13;
    /// <summary>Stamp offset of a document whose surface markets the surface cut left out (<see cref="SystemEconomy.SurfaceCutMarkets"/>, EDO_SURFACE_KEEP):
    /// past a copy cached with them and past every sum of the other rule offsets (5, 7, 9, 11, 13-16; 7 and 9 never together with 11-16), so a client holding that copy refetches it.</summary>
    public const long SurfaceCutOffset=41;
    public const string UnaffiliatedFaction="Unaffiliated";
    /// <summary>
    /// Public galactic reference coordinates (ly) for the captured "distances" members. Sol and Colonia reproduce a captured
    /// table exactly; Achenar/Alioth differ from it by up to ~0.25 ly (the native side uses slightly different points).
    /// </summary>
    public static readonly (string Key,double X,double Y,double Z)[] DistanceReferences=
        [("sol",0,0,0),("achenar",67.5,-119.46875,24.84375),("alioth",-33.65625,72.46875,-20.65625),("colonia",-9530.5,-910.28125,19808.125)];
    /// <summary>
    /// Superpower ids: federation 3, independent 4, pilotsfederation 10 observed in a captured document; empire 2 and alliance 5 are the
    /// captured factioninfo / journal Reputation ids (F-REPUTATION-FIGHTERS.md section 1). Others are unknown.
    /// </summary>
    public static readonly IReadOnlyDictionary<string,uint> MajorFactionIds=new Dictionary<string,uint>(StringComparer.Ordinal)
        {["empire"]=2,["federation"]=3,["independent"]=4,["alliance"]=5,["pilotsfederation"]=10};
    internal static readonly Dictionary<string,string> MajorFactionNames=new(StringComparer.Ordinal)
        {["federation"]="Federation",["independent"]="Independent",["pilotsfederation"]="PilotsFederation",["empire"]="Empire",["alliance"]="Alliance",
         ["thargoid"]="Thargoid",["guardian"]="Guardian"};

    /// <param name="factionIndex">Galaxy-wide faction index: listed names take their one galaxy-wide id; names it lacks keep the per-system policy.</param>
    public static StarsystemDocument Build(SystemEconomy system,EconomyReference reference,long nowUnixSeconds,long packBuiltUnix=0,FactionIndex? factionIndex=null)
        =>Build(system,reference,nowUnixSeconds,packBuiltUnix,new FactionIdPolicy(factionIndex,null));

    /// <param name="policy">The host's faction-id map: pinned ids (<see cref="PinnedStarsystems"/>) first, then the faction index, then the per-system rule.</param>
    public static StarsystemDocument Build(SystemEconomy system,EconomyReference reference,long nowUnixSeconds,long packBuiltUnix,FactionIdPolicy policy)
        =>Build(system,reference,nowUnixSeconds,packBuiltUnix,policy,null);

    /// <param name="bodySites">Public surface placements of the system (<see cref="BodySiteCatalog"/>); a surface market (planetary port,
    /// settlement, surface installation) is served as a body site only when its placement is known, otherwise it stays a plain market
    /// (counted in <see cref="StarsystemDocument.UnplacedSurfaceMarkets"/>; the client cannot render it).</param>
    public static StarsystemDocument Build(SystemEconomy system,EconomyReference reference,long nowUnixSeconds,long packBuiltUnix,FactionIdPolicy policy,SystemBodySites? bodySites)
        =>Build(system,reference,nowUnixSeconds,packBuiltUnix,policy,bodySites,null);

    /// <param name="content">Post-generation content (<see cref="StarsystemContent"/>): the private overlay and the system's synthetic carriers,
    /// which replace the pack's (real player) carrier markets. Null keeps the plain pack document.</param>
    public static StarsystemDocument Build(SystemEconomy system,EconomyReference reference,long nowUnixSeconds,long packBuiltUnix,FactionIdPolicy policy,SystemBodySites? bodySites,
        StarsystemContentSource? content)=>Build(system,reference,nowUnixSeconds,packBuiltUnix,policy,bodySites,content,null);

    /// <param name="spaceSites">The system's captured space sites (<see cref="SpaceSitePass"/>), merged after the overlay and before the war pass,
    /// also for an unpopulated system (a Titan wreck needs no market). Null keeps the document unchanged.</param>
    public static StarsystemDocument Build(SystemEconomy system,EconomyReference reference,long nowUnixSeconds,long packBuiltUnix,FactionIdPolicy policy,SystemBodySites? bodySites,
        StarsystemContentSource? content,SpaceSiteSystem? spaceSites)=>Build(system,reference,nowUnixSeconds,packBuiltUnix,policy,bodySites,content,spaceSites,null);

    /// <param name="workshops">Engineer workshops by market id (<see cref="EngineerWorkshops"/>), applied after the overlay: a placed workshop market
    /// is served with the official engineer-base members. Null or empty keeps the document unchanged.</param>
    public static StarsystemDocument Build(SystemEconomy system,EconomyReference reference,long nowUnixSeconds,long packBuiltUnix,FactionIdPolicy policy,SystemBodySites? bodySites,
        StarsystemContentSource? content,SpaceSiteSystem? spaceSites,IReadOnlyDictionary<ulong,EngineerWorkshop>? workshops)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(system);ArgumentNullException.ThrowIfNull(reference);
        if(content is not null)system=content.WithCarriers(system);
        if(system.Address==0)throw new ArgumentException("System address is required.");
        var systemName=system.Name.Length>0?system.Name:system.Address.ToString(CultureInfo.InvariantCulture);
        var controllerName=system.ControllingFaction?.Name is {Length:>0} cn?cn:"";
        var allegiance=Code(system.Allegiance) is {Length:>0} sa?sa:Code(system.ControllingFaction?.Allegiance??"");

        // Factions: pack factions first, then a hidden element for every controlling faction the pack does not list.
        // Ids are assigned over the complete name set first (ordinal 0 = controller), so they do not depend on market order.
        string MarketOwner(EconomyMarket market)=>market.ControllingFaction.Length>0?market.ControllingFaction:controllerName.Length>0?controllerName:UnaffiliatedFaction;
        // A BGS overlay keeps the snapshot's controller and names as the id inputs, so a war that moves control or a retreat moves no id.
        var ids=FactionIds(system.Address,system.IdentityController??controllerName,system.Factions.Where(f=>f.Name.Length>0).Select(f=>f.Name)
            .Concat(system.Markets.DistinctBy(m=>m.MarketId).Select(MarketOwner)).Concat(system.IdentityNames.Where(n=>n.Length>0)).Distinct(StringComparer.Ordinal).ToArray(),policy);
        var factions=new List<FactionEntry>();
        FactionEntry Add(string name,EconomyFaction? source,bool hidden,string government)
        {
            var entry=new FactionEntry(name,ids[name],source,hidden,
                Government(source?.Government is {Length:>0} g?g:government),
                Code(source?.Allegiance??"") is {Length:>0} a?a:name==controllerName&&allegiance.Length>0?allegiance:"independent");
            factions.Add(entry);return entry;
        }
        foreach(var f in system.Factions.Where(f=>f.Name.Length>0).DistinctBy(f=>f.Name))Add(f.Name,f,false,"");
        FactionEntry Owner(string name,string government)=>factions.FirstOrDefault(f=>f.Name==name)
            ??Add(name,name==controllerName?system.ControllingFaction:null,name!=controllerName||system.ControllingFaction?.Influence is null,government);
        var controller=controllerName.Length>0?Owner(controllerName,system.Government):null;

        // Polities: one per controlling faction, in first-market order; ownerless markets go to the system controller.
        var polities=new List<(FactionEntry Owner,List<EconomyMarket> Markets)>();
        var unknownTypes=0;var beyond=new List<ulong>();
        foreach(var market in system.Markets.DistinctBy(m=>m.MarketId))
        {
            var owner=Owner(MarketOwner(market),market.Government);
            var polity=polities.FirstOrDefault(p=>p.Owner==owner);
            if(polity.Owner is null){polity=(owner,new());polities.Add(polity);}
            polity.Markets.Add(market);
            if(StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0).PoiType=="none")unknownTypes++;
            if(market.MarketId>=MaxExactDouble)beyond.Add(market.MarketId);
        }
        if(system.Address>=MaxExactDouble)beyond.Insert(0,system.Address);

        var allMarkets=polities.SelectMany(p=>p.Markets).ToArray();
        var controlled=polities.Where(p=>p.Owner==controller).SelectMany(p=>p.Markets).ToArray();
        var controllerMarket=(controlled.Length>0?controlled:allMarkets)
            .OrderBy(m=>StationRank(StationType(m.Type,m.PrimaryEconomy,m.Services.Count>0).PoiType)).ThenByDescending(m=>m.Pads.Large).ThenByDescending(m=>m.Pads.Medium)
            .FirstOrDefault();
        var cacheUntil=checked(nowUnixSeconds+EconomyMappers.CacheSeconds);
        var lastChanged=DateTimeOffset.TryParse(system.Date,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var date)
            ?Math.Max(0,date.ToUnixTimeSeconds()):packBuiltUnix>0?packBuiltUnix:nowUnixSeconds;
        // The client sends lastChanged back as cachedTimeStamp (official capture: equal values). A document that gains body sites differs
        // from one cached before placements were served, so its stamp moves past the pack build (deterministic, never beyond now).
        // Surface markets served at a POLICY fallback point (BodySite.Inferred) were unplaced before the sidecar named their body: their documents
        // take the next stamp, so a copy cached without them is refetched.
        var inferred=allMarkets.Where(m=>BodySiteFields.IsSurfaceKind(StationType(m.Type,m.PrimaryEconomy,m.Services.Count>0).PoiType)
            &&bodySites?.Sites.TryGetValue(m.MarketId,out var s)==true&&s.Inferred).Select(m=>m.MarketId).ToArray();
        // Placements the galaxy store added or replaced (BodySite.Refined: station pack, player ApproachSettlement) take the stamp after that.
        var refined=allMarkets.Any(m=>bodySites?.Sites.TryGetValue(m.MarketId,out var s)==true&&s.Refined);
        if(bodySites is {Sites.Count:>0}&&packBuiltUnix>=lastChanged&&packBuiltUnix<nowUnixSeconds)
            lastChanged=refined&&packBuiltUnix+3<=nowUnixSeconds?packBuiltUnix+3:inferred.Length>0&&packBuiltUnix+2<=nowUnixSeconds?packBuiltUnix+2:packBuiltUnix+1;
        // A BGS tick that changed the system moves the stamp to that tick (never past now), so a client holding the earlier document refetches it.
        if(system.BgsStamp>lastChanged&&system.BgsStamp<=nowUnixSeconds)lastChanged=system.BgsStamp;
        // Placements that follow the client's own body tree (GALAXY-STORE.md section 11). Client-frame documents never share a stamp with a
        // dump-frame one: the newest client-tree line when it is later, else lastChanged + 4 h + (tree stamp mod 1 h), which moves with every
        // re-learn. A hand-authored system whose tree is unknown takes lastChanged/pack build + 3 h when its placements are withheld (opt-in
        // gate), + 5 h 1 min when it is served 1:1 (default). All lie past every deterministic bump above (+1/+2/+3) and the war/workshop passes
        // start from them, so a copy cached in another frame (or under the former gate) is refetched.
        if(bodySites?.ClientTreeStamp is >0 and var treeStamp)
        {
            var floor=treeStamp>lastChanged&&treeStamp<=nowUnixSeconds?treeStamp:lastChanged+ClientTreeFrameOffset+treeStamp%3600;
            if(floor<=nowUnixSeconds&&floor>lastChanged)lastChanged=floor;
            if(bodySites.ClientTreeProvisional&&lastChanged+ClientTreeProvisionalOffset<=nowUnixSeconds)lastChanged+=ClientTreeProvisionalOffset;
        }
        else if(bodySites?.ClientTreeProvisional==true&&Math.Max(lastChanged,packBuiltUnix)+ClientTreePendingOffset is var unlearned&&unlearned<=nowUnixSeconds&&unlearned>lastChanged)
            lastChanged=unlearned;
        else if(bodySites?.ClientTreeWithheld==true&&Math.Max(lastChanged,packBuiltUnix)+ClientTreeWithheldOffset is var withheld&&withheld<=nowUnixSeconds&&withheld>lastChanged)
            lastChanged=withheld;
        else if(bodySites?.ClientTreeAuthored==true&&Math.Max(lastChanged,packBuiltUnix)+ClientTreeAuthoredOffset is var authored&&authored<=nowUnixSeconds&&authored>lastChanged)
            lastChanged=authored;
        if(bodySites?.UnlandableWithheld==true&&lastChanged+UnlandableRuleOffset<=nowUnixSeconds)lastChanged+=UnlandableRuleOffset;
        if(bodySites?.OtherBodyWithheld==true&&lastChanged+OtherBodyRuleOffset<=nowUnixSeconds)lastChanged+=OtherBodyRuleOffset;
        if(bodySites?.KeyedSubstituted==true&&lastChanged+KeyedSubstituteOffset<=nowUnixSeconds)lastChanged+=KeyedSubstituteOffset;
        if(bodySites?.UnkeyedWithheld==true&&lastChanged+UnkeyedRuleOffset<=nowUnixSeconds)lastChanged+=UnkeyedRuleOffset;
        if(system.SurfaceCutMarkets>0&&lastChanged+SurfaceCutOffset<=nowUnixSeconds)lastChanged+=SurfaceCutOffset;
        if(bodySites is {OrbitalDistances.Count:>0}&&allMarkets.Any(m=>bodySites.OrbitalDistances.ContainsKey(m.MarketId)))
        {
            var offset=UnkeyedStationOffset+(bodySites.UnkeyedStationsCold?0:1)+(bodySites.UnkeyedStationsPlanet?2:0);
            if(lastChanged+offset<=nowUnixSeconds)lastChanged+=offset;
        }
        // A placement moved to another body serves that body's distance (BodySite.Distance, development): one second past the stamp
        // the same placements had before, so a copy cached with the source body's distance is refetched (never beyond now).
        if(bodySites?.Sites.Values.Any(s=>s.Distance is not null)==true&&lastChanged+1<=nowUnixSeconds)lastChanged++;
        var nowMs=checked(nowUnixSeconds*1000);
        var levels=StarsystemProfile.Levels(system);
        var wildcards=StarsystemProfile.Wildcards(system,policy,factions.Select(f=>f.Name).ToHashSet(StringComparer.Ordinal));

        var unplaced=new List<ulong>();var placed=new List<ulong>();
        var json=Write(writer=>
        {
            writer.WriteStartObject();
            Empty(writer,"discoveredBodySites");
            writer.WriteStartObject("starsystem");
            writer.WriteStartObject("starsystem");
            writer.WriteNumber("id",system.Address);writer.WriteNumber("address",system.Address);writer.WriteString("name",systemName);
            writer.WriteNumber("techlevel",levels.TechLevel);writer.WriteNumber("developmentlevel",levels.DevelopmentLevel);
            writer.WriteNumber("standardofliving",levels.StandardOfLiving);writer.WriteNumber("security",levels.Security);writer.WriteNumber("wealth",levels.Wealth);
            writer.WriteNumber("population",system.Population??0);
            if(allegiance.Length>0)
            {
                writer.WriteString("faction",allegiance);
                if(MajorFactionIds.TryGetValue(allegiance,out var major))writer.WriteNumber("faction_id",major);
            }
            writer.WriteStartObject("distances");
            if(system.Coords is {} c)
                foreach(var r in DistanceReferences)
                    writer.WriteNumber(r.Key,Math.Round(Math.Sqrt((c.X-r.X)*(c.X-r.X)+(c.Y-r.Y)*(c.Y-r.Y)+(c.Z-r.Z)*(c.Z-r.Z)),6));
            writer.WriteEndObject();
            if(controller is not null)
            {
                writer.WriteString("government",controller.Government);writer.WriteString("minorfaction_type",FactionType(controller));
                WriteState(writer,"minorfaction_state",controller.Source?.State);writer.WriteNumber("minorfaction_id",controller.Id);
            }
            else if(Government(system.Government) is {Length:>0} government)writer.WriteString("government",government);
            writer.WriteNumber("lastChanged",lastChanged);writer.WriteNumber("versionLastChanged",0);
            writer.WriteStartObject("minorFactions");
            foreach(var f in factions)WriteFaction(writer,f,system.Address);
            writer.WriteEndObject();
            Empty(writer,"displacedFactions");Empty(writer,"nearbyFactions");
            writer.WriteStartObject("wildcardFactions");
            foreach(var w in wildcards)WriteWildcard(writer,w,policy);
            writer.WriteEndObject();
            WriteConflicts(writer,factions,system.Address,systemName,system.ConflictPairs,system.BgsConflicts,allMarkets,controllerMarket?.MarketId);
            if(controllerMarket is not null){writer.WriteString("systemcontroller",controllerMarket.Name);writer.WriteNumber("systemcontroller_market_id",controllerMarket.MarketId);}
            StarsystemProfile.WriteThresholds(writer,levels);
            writer.WriteString("state","");writer.WriteBoolean("isColonised",false);
            StarsystemProfile.WriteEffects(writer,system.Address);
            StarsystemProfile.WritePowerplay(writer,system);
            writer.WriteEndObject();

            writer.WriteStartObject("polities");
            for(var index=0;index<polities.Count;index++)
            {
                var (owner,markets)=polities[index];
                writer.WriteStartObject(index.ToString(CultureInfo.InvariantCulture));
                writer.WriteString("faction",owner.Allegiance);writer.WriteString("government",owner.Government);
                if(MajorFactionIds.TryGetValue(owner.Allegiance,out var major))writer.WriteNumber("faction_id",major);
                writer.WriteString("name",systemName);
                writer.WriteStartObject("laws");PolityLaws.WriteCrimes(writer,owner.Allegiance,owner.Government);Empty(writer,"modifiers");writer.WriteEndObject();
                writer.WriteStartObject("illegalCommodities");
                var illegal=0;
                // About half of the pack's markets came without a list; a polity with none gets its side's law, less what it trades openly.
                var banned=markets.SelectMany(m=>m.Prohibited).Distinct().ToArray();
                if(banned.Length==0&&markets.Any(m=>m.Commodities.Count>0&&!m.IsFleetCarrier))
                    banned=ContrabandLaws.Known.Where(id=>ContrabandLaws.Bans(id,owner.Allegiance,owner.Government)==true&&!markets.Any(m=>m.Row(id) is {} row&&(row.BuyPrice>0||row.SellPrice>0))).ToArray();
                foreach(var id in banned.Order())writer.WriteString((illegal++).ToString(CultureInfo.InvariantCulture),reference.Symbol(id));
                writer.WriteEndObject();
                Empty(writer,"restrictedCommodities");
                writer.WriteNumber("controllingMinorFaction",owner.Id);
                writer.WriteStartObject("markets");
                foreach(var market in markets)if(!WriteMarket(writer,market,system,reference,nowMs,owner.Allegiance,bodySites,placed))unplaced.Add(market.MarketId);
                writer.WriteEndObject();
                Empty(writer,"illegalMicroresources");
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            Empty(writer,"unownedSettlements");
            writer.WriteBoolean("tw_rescueMarket",StarsystemProfile.RescueMarket(system));writer.WriteNumber("cacheuntil",cacheUntil);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
        var withheldAdded=new List<ulong>();
        if(content is not null)
        {
            json=StarsystemContent.Apply(json,system.Address,systemName,content,placed,nowUnixSeconds,out var arrivalStamp,bodySites?.SameBody,withheldAdded,bodySites?.UnkeyedRule==true);
            if(arrivalStamp is {} arrived)lastChanged=arrived;
        }
        json=EngineerWorkshops.Apply(json,workshops,nowUnixSeconds,out var workshopStamp,out var engineerPort);if(workshopStamp is {} shaped)lastChanged=shaped;
        json=SpaceSitePass.Apply(json,spaceSites,nowUnixSeconds,placed,out var siteStamp,bodySites?.SameBody,
            spaceSites?.OrbitalSpaceBeacons==true?SpaceSitePass.Radii(bodySites):null);if(siteStamp is {} moved)lastChanged=moved;
        // War pass (after the overlay): conflict zones for every active war/civil war of the document (ConflictZones); settlements the
        // commander's side secured against its opponent (ONF-20) stay plain while that pair is at war.
        var secured=system.SecuredSettlements.Count==0?null:system.SecuredSettlements
            .Select(pair=>(Market:pair.Key,Holder:factions.FirstOrDefault(f=>f.Name==pair.Value.Holder)?.Id,Opponent:factions.FirstOrDefault(f=>f.Name==pair.Value.Opponent)?.Id))
            .Where(x=>x.Holder is not null&&x.Opponent is not null).ToDictionary(x=>x.Market,x=>(x.Holder!.Value,x.Opponent!.Value));
        json=ConflictZones.Apply(json,system.Address,bodySites,nowUnixSeconds,out _,out var warStamp,secured);
        if(warStamp is {} stamp)lastChanged=stamp;
        var missing=StarsystemDocumentContract.Missing(json);
        if(missing.Count>0)throw new InvalidDataException("Built starsystem document lacks required members: "+string.Join(", ",missing));
        string HomeName(FactionEntry f)=>FactionIdentity.HomeSystem(f.Id)==system.Address?systemName:policy.HomeName(f.Name);
        var table=factions.Select(f=>new StarsystemFaction(f.Id,f.Name,FactionIdentity.HomeSystem(f.Id),HomeName(f),Influence(f),f.Allegiance,FactionIdentity.Superpower(f.Allegiance),
            f.Hidden,f==controller,(f.Source?.ActiveStates??[]).Select(MarketModel.NormalizeState).Where(s=>s.Length>0&&s!="none").Distinct().ToArray())
            {ListedSystem=system.Address,ListedSystemName=systemName,Government=f.Government}).ToArray();
        return new(system.Address,json,cacheUntil,factions.Count,polities.Count,allMarkets.Length,beyond,unknownTypes){FactionTable=table,UnplacedSurfaceMarkets=unplaced,InferredSurfaceMarkets=inferred,PlacedBodySites=placed,LastChanged=lastChanged,
            SecretBodySites=allMarkets.Where(m=>bodySites?.Sites.TryGetValue(m.MarketId,out var s)==true&&s.Secret).Select(m=>(ulong)BodySiteFields.SyntheticSiteId(m.MarketId))
                .Where(placed.Contains).ToArray(),
            GeneratedEngineerPort=engineerPort,PlacementSignature=PlacementHash(allMarkets,bodySites,placed),
            PendingBodySites=allMarkets.Where(m=>BodySiteFields.IsSurfaceKind(StationType(m.Type,m.PrimaryEconomy,m.Services.Count>0).PoiType)
                &&bodySites?.Pending.TryGetValue(m.MarketId,out var p)==true&&!p.Secret&&!bodySites.OtherBodyMarkets.Contains(m.MarketId)).Select(m=>(ulong)BodySiteFields.SyntheticSiteId(m.MarketId))
                .Where(site=>!placed.Contains(site)).Concat(withheldAdded).ToArray(),
            BgsVersion=system.BgsVersion};
    }

    /// <summary>
    /// Ids of one document's factions. With a galaxy index, a listed name takes its galaxy-wide id (same in every system); the
    /// others are homed here under the per-system policy, avoiding the ordinals the index gives factions homed here (the controller
    /// keeps ordinal 0 only when it is unindexed and 0 is free). Without an index, every name is homed here (<see cref="FactionIdentity.Assign"/>).
    /// </summary>
    public static IReadOnlyDictionary<string,ulong> FactionIds(ulong system,string controller,IReadOnlyCollection<string> names,FactionIndex? factionIndex)
        =>FactionIds(system,controller,names,new FactionIdPolicy(factionIndex,null));

    /// <summary>
    /// Ids of one document's factions under the host's one id map (<see cref="FactionIdPolicy"/>): a globally pinned name takes its
    /// official id, an indexed name its galaxy-wide id, and the others are homed here under the per-system rule, avoiding every ordinal
    /// an indexed or pinned faction holds here. With neither pins nor an index this is exactly <see cref="FactionIdentity.Assign"/>.
    /// </summary>
    public static IReadOnlyDictionary<string,ulong> FactionIds(ulong system,string controller,IReadOnlyCollection<string> names,FactionIdPolicy policy)
    {
        if(policy.Index is null&&policy.Pins is null)return FactionIdentity.Assign(system,controller,names);
        var output=new Dictionary<string,ulong>(StringComparer.Ordinal);
        foreach(var name in names.Append(controller).Where(name=>name.Length>0).Distinct(StringComparer.Ordinal))
            if(policy.Id(name) is {} id)output[name]=id;
        var local=names.Where(name=>!output.ContainsKey(name)).ToArray();
        if(local.Length>0||controller.Length>0&&!output.ContainsKey(controller))
            foreach(var (name,id) in FactionIdentity.Assign(system,output.ContainsKey(controller)?"":controller,local,policy.UsedOrdinals(system)))output[name]=id;
        return output;
    }

    private sealed record FactionEntry(string Name,ulong Id,EconomyFaction? Source,bool Hidden,string Government,string Allegiance);

    private static double Influence(FactionEntry f)=>f.Source?.Influence is {} i&&i>=0?Math.Min(i,1):0;

    private static void WriteFaction(Utf8JsonWriter writer,FactionEntry f,ulong systemId)
    {
        writer.WriteStartObject(f.Id.ToString(CultureInfo.InvariantCulture));
        writer.WriteNumber("id",f.Id);writer.WriteString("name",f.Name);writer.WriteNumber("influence",Influence(f));
        writer.WriteString("influence_trend","");
        writer.WriteNumber("homesystem_id",FactionIdentity.HomeSystem(f.Id));writer.WriteString("government_name",f.Government);writer.WriteString("type",FactionType(f));
        if(MajorFactionIds.TryGetValue(f.Allegiance,out var major))writer.WriteNumber("majorfaction_id",major);
        writer.WriteString("majorfaction_name",MajorFactionNames.TryGetValue(f.Allegiance,out var majorName)?majorName:f.Allegiance);
        WriteState(writer,"state",f.Source?.State);
        writer.WriteStartObject("states");
        var index=0;
        foreach(var (state,phase) in States(f.Source))
        {
            writer.WriteStartObject((index++).ToString(CultureInfo.InvariantCulture));
            writer.WriteString("name",state);writer.WriteString("state",phase);writer.WriteString("trend","");
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteStartObject("permits");
        Empty(writer,"region");Empty(writer,"system");Empty(writer,"regionHyperspacePermits");Empty(writer,"systemHyperspacePermits");
        writer.WriteEndObject();
        writer.WriteBoolean("hidden",f.Hidden);writer.WriteBoolean("issuesBounties",!f.Hidden);writer.WriteBoolean("player_faction",false);
        // Official: hidden factions (Pilots' Federation Local Branch, engineers, prisons) are findable; only FleetCarrier and powers are not.
        writer.WriteBoolean("isFindable",f.Name!="FleetCarrier"&&!FactionType(f).StartsWith("power",StringComparison.Ordinal));
        writer.WriteEndObject();
    }

    /// <summary>A faction's document states: active, then pending, then recovering (official phases; a name appears once per phase).</summary>
    public static IReadOnlyList<(string Name,string Phase)> States(EconomyFaction? source)
    {
        if(source is null)return [];
        static IEnumerable<string> Codes(IEnumerable<string> states)=>states.Select(MarketModel.NormalizeState).Where(s=>s.Length>0&&s!="none").Select(WireState).Distinct();
        return Codes(source.ActiveStates).Select(s=>(s,"active")).Concat(Codes(source.PendingStates).Select(s=>(s,"pending")))
            .Concat(Codes(source.RecoveringStates).Select(s=>(s,"recovering"))).ToArray();
    }

    /// <summary>Conflict state codes, which are also the conflicts keys.</summary>
    private static readonly string[] ConflictStates=["war","civilwar","election"];
    /// <summary>EVIDENCE: a conflict ends at 4 won days (BgsOptions.ConflictWinDays); no official document shows more.</summary>
    internal const int MaximumWonDays=4;
    /// <summary>
    /// conflicts {type:{n:{"0":id1,"1":id2}}} and conflictDetails {n:{...}} from three sources, each faction in one pair:
    /// 1. explicit pairs (<see cref="ConflictOverrides"/>): active, day counters 0, stakes null;
    /// 2. background-simulation conflicts (<see cref="SystemEconomy.BgsConflicts"/>, pending/active only; a recovering one is not listed, the
    ///    official shape of an ended conflict is UNKNOWN): status, fought_days, won_days1/2 from the state, winner null, attacker = faction 1, and
    ///    each side's stake market (id, name, market_systemcontroller 1 for the system controller's market, else 0; null members without a stake);
    /// 3. visible factions sharing an active or pending war/civil war/election state, paired in descending influence (pack order on ties):
    ///    status "active" when both sides have it active, else "pending"; day counters 0, max_days 7, winner null, attacker = faction 1, stakes null.
    /// </summary>
    private static void WriteConflicts(Utf8JsonWriter writer,IReadOnlyList<FactionEntry> factions,ulong address,string systemName,
        IReadOnlyList<(string Type,string Attacker,string Other)> explicitPairs,IReadOnlyList<BgsConflictView> simulated,IReadOnlyList<EconomyMarket> markets,ulong? controllerMarket)
    {
        var pairs=new List<(string Type,FactionEntry A,FactionEntry B,bool Active,BgsConflictView? State)>();
        var taken=new HashSet<string>(StringComparer.Ordinal);
        FactionEntry? Visible(string name)=>factions.FirstOrDefault(f=>f.Name==name&&!f.Hidden);
        foreach(var (type,attacker,other) in explicitPairs)
            if(ConflictStates.Contains(type)&&Visible(attacker) is {} a&&Visible(other) is {} b&&a!=b&&!taken.Contains(a.Name)&&!taken.Contains(b.Name))
            {pairs.Add((type,a,b,true,null));taken.Add(a.Name);taken.Add(b.Name);}
        foreach(var c in simulated)
            if(c.Status is "pending" or "active"&&ConflictStates.Contains(c.Type)&&Visible(c.A) is {} a&&Visible(c.B) is {} b&&a!=b&&!taken.Contains(a.Name)&&!taken.Contains(b.Name))
            {pairs.Add((c.Type,a,b,c.Status=="active",c));taken.Add(a.Name);taken.Add(b.Name);}
        foreach(var type in ConflictStates)
        {
            var sides=factions.Where(f=>!f.Hidden&&!taken.Contains(f.Name))
                .Select(f=>(Faction:f,Phase:States(f.Source).Where(s=>s.Name==type&&s.Phase!="recovering").Select(s=>s.Phase).FirstOrDefault()))
                .Where(x=>x.Phase is not null).OrderByDescending(x=>Influence(x.Faction)).ToArray();
            for(var i=0;i+1<sides.Length;i+=2)pairs.Add((type,sides[i].Faction,sides[i+1].Faction,sides[i].Phase=="active"&&sides[i+1].Phase=="active",null));
        }
        writer.WriteStartObject("conflicts");
        foreach(var group in pairs.GroupBy(p=>p.Type).OrderBy(g=>Array.IndexOf(ConflictStates,g.Key)))
        {
            writer.WriteStartObject(group.Key);
            var n=0;
            foreach(var p in group)
            {
                writer.WriteStartObject((n++).ToString(CultureInfo.InvariantCulture));
                writer.WriteNumber("0",p.A.Id);writer.WriteNumber("1",p.B.Id);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        void Stake(string side,ulong market)
        {
            if(market!=0&&markets.FirstOrDefault(m=>m.MarketId==market) is {} stake)
            {
                writer.WriteNumber("market_id"+side,stake.MarketId);writer.WriteString("market_name"+side,stake.Name);
                writer.WriteNumber("market_systemcontroller"+side,stake.MarketId==controllerMarket?1:0);
            }
            else{writer.WriteNull("market_id"+side);writer.WriteNull("market_name"+side);writer.WriteNull("market_systemcontroller"+side);}
        }
        writer.WriteStartObject("conflictDetails");
        for(var i=0;i<pairs.Count;i++)
        {
            var (type,a,b,active,state)=pairs[i];
            writer.WriteStartObject(i.ToString(CultureInfo.InvariantCulture));
            writer.WriteNumber("faction_id1",a.Id);writer.WriteString("faction_name1",a.Name);Parent(writer,"faction_parent1",a);
            writer.WriteNumber("faction_id2",b.Id);writer.WriteString("faction_name2",b.Name);Parent(writer,"faction_parent2",b);
            writer.WriteNumber("system_address",address);writer.WriteString("system_name",systemName);writer.WriteString("type",type);
            writer.WriteNumber("fought_days",state?.Fought??0);writer.WriteNumber("max_days",7);
            // EVIDENCE: first to 4 won days, so 4 is the official maximum (the flat BGS never exceeds it; a staged faction war can count 5-6 when its
                // opening days add up, docs/faction-wars/SPEC-2026-11-20.md 6.1): the served counters are clamped to it.
                writer.WriteNumber("won_days1",Math.Min(MaximumWonDays,state?.WonA??0));writer.WriteNumber("won_days2",Math.Min(MaximumWonDays,state?.WonB??0));
            writer.WriteString("status",active?"active":"pending");writer.WriteNull("winner");writer.WriteNumber("attacker",a.Id);
            Stake("1",state?.StakeA??0);Stake("2",state?.StakeB??0);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }
    private static void Parent(Utf8JsonWriter writer,string name,FactionEntry f)
    {
        if(MajorFactionIds.TryGetValue(f.Allegiance,out var major))writer.WriteNumber(name,major);else writer.WriteNull(name);
    }

    /// <summary>
    /// One wildcardFactions element (official member order; influence/sp/ep 0, no states, visible, issues bounties). The id is the
    /// faction's galaxy-wide id from the host policy; government/allegiance come from the index (independent when absent).
    /// </summary>
    private static void WriteWildcard(Utf8JsonWriter writer,FactionIndexEntry entry,FactionIdPolicy policy)
    {
        if(policy.Id(entry.Name) is not {} id)return;
        var government=Government(entry.Government);var allegiance=Code(entry.Allegiance) is {Length:>0} a?a:"independent";
        var major=MajorFactionIds.TryGetValue(allegiance,out var m)?m:MajorFactionIds["independent"];
        writer.WriteStartObject(id.ToString(CultureInfo.InvariantCulture));
        writer.WriteNumber("id",id);writer.WriteNumber("parent_id",major);writer.WriteString("name",entry.Name);writer.WriteNumber("homesystem_id",FactionIdentity.HomeSystem(id));
        writer.WriteString("government_name",government);writer.WriteNull("group_id");writer.WriteString("type",FactionType(government,allegiance));
        writer.WriteNumber("majorfaction_id",major);writer.WriteString("majorfaction_name",MajorFactionNames.TryGetValue(allegiance,out var majorName)?majorName:"Independent");
        writer.WriteBoolean("player_faction",false);
        writer.WriteNumber("sp",0);writer.WriteNull("sp_trend");writer.WriteNumber("ep",0);writer.WriteNull("ep_trend");
        writer.WriteNumber("influence",0);writer.WriteNull("influence_trend");writer.WriteNull("state");Empty(writer,"states");
        writer.WriteStartObject("permits");
        Empty(writer,"region");Empty(writer,"system");Empty(writer,"regionHyperspacePermits");Empty(writer,"systemHyperspacePermits");
        writer.WriteEndObject();
        writer.WriteBoolean("hidden",false);writer.WriteBoolean("issuesBounties",true);
        writer.WriteEndObject();
    }

    /// <returns>False for a surface market without a known placement (written without body-site members).</returns>
    private static bool WriteMarket(Utf8JsonWriter writer,EconomyMarket market,SystemEconomy system,EconomyReference reference,long nowMs,string allegiance,SystemBodySites? bodySites,
        List<ulong> placed)
    {
        var (poi,outpost)=StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0);
        if(poi=="megaship")outpost=MegashipOutpostType(market);
        var fields=EconomyMappers.StarsystemFields(market,MarketModel.Evaluate(market,system,null,nowMs,reference))
            with{Economies=StarsystemProfile.MarketEconomies(market,poi)};
        writer.WriteStartObject(market.MarketId.ToString(CultureInfo.InvariantCulture));
        writer.WriteNumber("id",market.MarketId);writer.WriteString("name",market.Name);
        writer.WriteString("outpostType",outpost);writer.WriteString("poiType",poi);writer.WriteString("colonisationTemplate","");
        EconomyMappers.WriteStarsystemFields(writer,fields);
        writer.WriteString("market_state","");
        // An on-foot settlement serves its own bgs_state and the scenarioCSMState that follows from it (SettlementStates: the official rule, the POLICY
        // subset and the mission pins); every other market the owner's state.
        var settlementKind=poi=="onFootSettlement";
        var state=settlementKind?SettlementStates.ServedBgsState(market,system.Markets,system.SettlementPins):MarketModel.NormalizeState(market.ControllingFactionState);
        writer.WriteString("bgs_state",state.Length>0?state:"none");writer.WriteString("next_bgs_state","none");
        Empty(writer,"links");
        // Official documents mark docking markets as mission targets (starports and surface ports: {"target":true}; installations: {}). CAPTURE
        // (full-20261213-132738, every decoded body): all 332 on-foot settlements carry {"target":true}, so a settlement without services
        // (StationType still serves it as onFootSettlement) is a target too.
        writer.WriteStartObject("missions");if(market.Services.Count>0||settlementKind)writer.WriteBoolean("target",true);writer.WriteEndObject();
        Empty(writer,"customizationStates");
        var surface=BodySiteFields.IsSurfaceKind(poi);
        var site=surface&&bodySites?.Sites.TryGetValue(market.MarketId,out var known)==true?known:null;
        var security=Code(system.Security);
        if(site is not null){BodySiteFields.Write(writer,system.Address,market,poi,outpost,allegiance,security,site,SettlementStates.CsmState(state));placed.Add((ulong)BodySiteFields.SyntheticSiteId(market.MarketId));}
        // A placement the client tree moved to another body serves that body's distance (BodySite.Distance), so the market's frame stays one body.
        // An orbital station the fallback-key rule serves star-relative: the served orbit (Galaxy.UnkeyedStations), so the document matches RPC67.
        writer.WriteNumber("distFromSystem",Math.Round(site?.Distance??(!surface&&bodySites?.OrbitalDistances.TryGetValue(market.MarketId,out var orbit)==true?orbit:market.Distance),6));
        if(site is not null){BodySiteFields.WriteTail(writer,system.Address,market,poi,security,site);writer.WriteString("bodyName",site.BodyName);}
        Empty(writer,"colonisationLinks");
        writer.WriteEndObject();
        return !surface||site is not null;
    }

    /// <summary>A hash of every served surface placement (market, body, latitude, longitude, radius) and of the placed site ids, so a placement that
    /// moves to another body or pose is told apart from the copy before it (NativeStarsystemCatalog.ClientTreeChanged).</summary>
    private static string PlacementHash(IEnumerable<EconomyMarket> markets,SystemBodySites? bodySites,IEnumerable<ulong> placed)
    {
        var text=new System.Text.StringBuilder();
        foreach(var market in markets.OrderBy(m=>m.MarketId))
            if(bodySites?.Sites.TryGetValue(market.MarketId,out var s)==true)
                text.Append(CultureInfo.InvariantCulture,$"{market.MarketId}:{s.BodyId}:{s.Latitude:R}:{s.Longitude:R}:{s.Radius:R};");
        foreach(var site in placed.Order())text.Append(CultureInfo.InvariantCulture,$"{site},");
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    /// <summary>
    /// Pack (Spansh) station type → (poiType, outpostType), spelled as in the captured document
    /// (the native table compares against None/Starport/Outpost/... at 0x5384C30; captured values are camelCase).
    /// outpostType for outposts/planetary ports: Military economy → "military", Colony → "industrial", else "civilian" (local heuristic
    /// checked against one captured system). An absent type (Spansh null) is an Odyssey settlement when the station lists services,
    /// otherwise a colonisation installation ("gameplayPOI"). Unrecognized types → "none" (native table index 0).
    /// </summary>
    public static (string PoiType,string OutpostType) StationType(string type,string primaryEconomy="",bool hasServices=true)
    {
        var t=type.ToLowerInvariant().Trim();
        var economy=Code(primaryEconomy);
        var economyClass=economy switch{"military"=>"military","colony"=>"industrial",_=>"civilian"};
        if(t.Length==0)return hasServices?("onFootSettlement",""):("gameplayPOI",economy=="colony"?"industrial":"");
        if(t.Contains("carrier"))return ("fleetcarrier","fleetcarrier");
        if(t.Contains("construction depot")||t.Contains("constructiondepot"))
            return t.Contains("planet")?("planetaryConstructionDepot",""):("spaceConstructionDepot","");
        if(t.Contains("mega ship")||t.Contains("megaship"))return ("megaship","");
        if(t.Contains("settlement"))return ("onFootSettlement","");
        if(t.Contains("planetary")||t.Contains("planet station"))return ("dockablePlanetStation",economyClass);
        if(t.Contains("coriolis")||t.Contains("orbis")||t.Contains("ocellus")||t.Contains("dodec")||t.Contains("bernal")||t.Contains("asteroid")||t.Contains("starport"))
            return ("starport","starport");
        if(t.Contains("outpost"))return ("outpost",economyClass);
        return ("none","");
    }
    /// <summary>
    /// outpostType of a dockable megaship (poiType "megaship"). EVIDENCE (5 of 5 megaships in private official documents, 2026-10/11): the
    /// Rescue and Prison economy megaships (a rescue ship and a detention ship, both with a shipyard) carry "megaship"; the three High Tech
    /// megaships carry "starport". The primary economy decides (else the largest share). INFERRED: every other megaship economy follows
    /// the High Tech ones. <see cref="StationType"/> keeps "" so its callers (station ranking, body sites, taxi) are unchanged; only the
    /// served document member uses this.
    /// </summary>
    public static string MegashipOutpostType(EconomyMarket market)=>IsMegashipEconomy(market.PrimaryEconomy is {Length:>0} primary?primary
        :market.Economies.OrderByDescending(item=>item.Value).ThenBy(item=>item.Key,StringComparer.Ordinal).Select(item=>item.Key).FirstOrDefault()??"")?"megaship":"starport";
    private static bool IsMegashipEconomy(string economy)=>Code(economy) is "rescue" or "prison";
    private static int StationRank(string poi)=>poi switch{"starport"=>0,"dockablePlanetStation"=>1,"outpost"=>2,"onFootSettlement"=>3,_=>4};

    /// <summary>Lowercase ASCII letters only ("Pilots Federation" → "pilotsfederation", "Prison Colony" → "prisoncolony").</summary>
    public static string Code(string value)=>new string(value.Where(char.IsAsciiLetter).Select(char.ToLowerInvariant).ToArray());
    /// <summary>Government code; Spansh "Fleet Carrier"/"Private Ownership" → captured "carrier", "Workshop (Engineer)" → "engineer", absent → "none".</summary>
    public static string Government(string value)=>Code(value) switch
    {
        "" or "none" =>"none",
        "fleetcarrier" or "privateownership" or "carrier" =>"carrier",
        "workshopengineer" or "engineer" =>"engineer",
        var code=>code,
    };
    /// <summary>
    /// minorfaction type from government (local mapping consistent with the captured document:
    /// democracy/confederacy → social, dictatorship → auth, corporate/carrier → corp, anarchy → crim;
    /// cooperative/communism → social, feudal/patronage/theocracy/prisoncolony → auth, engineer and prison keep their own captured type, otherwise corp).
    /// The Pilots Federation's own faction is "auth" in the capture.
    /// </summary>
    private static string FactionType(FactionEntry f)=>FactionType(f.Government,f.Allegiance);
    internal static string FactionType(string government,string allegiance)=>allegiance=="pilotsfederation"?"auth":government switch
    {
        "democracy" or "confederacy" or "cooperative" or "communism" =>"social",
        "dictatorship" or "feudal" or "patronage" or "theocracy" or "prisoncolony" =>"auth",
        "engineer" or "prison" =>government,
        "anarchy" =>"crim",
        _ =>"corp",
    };
    /// <summary>
    /// The served name of a state code. EVIDENCE: the official GET starsystem of capture full-20261028-213150 lists a faction state
    /// <c>{"name":"terrorism","state":"recovering"}</c> (the daily digest's name too); the pack's "Terrorist Attack" normalizes to "terroristattack".
    /// Every other code is served as normalized.
    /// </summary>
    public static string WireState(string code)=>code=="terroristattack"?"terrorism":code;
    private static void WriteState(Utf8JsonWriter writer,string name,string? state)
    {
        var code=WireState(MarketModel.NormalizeState(state??""));
        if(code.Length==0||code=="none")writer.WriteNull(name);else writer.WriteString(name,code);
    }

    private static void Empty(Utf8JsonWriter writer,string name){writer.WriteStartObject(name);writer.WriteEndObject();}
    private static string Write(Action<Utf8JsonWriter> body)
    {
        var buffer=new ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer,new JsonWriterOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))body(writer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

/// <summary>
/// Native required-member contract for the starsystem document (INTERIM-01 Update 7 + Update 6 gates,
/// ported from stage-a/stage_a.py REQUIRED/FACTION_GATE). A missing required member makes the native
/// reader discard the whole document; a faction element missing a gate member is silently dropped.
/// </summary>
public static class StarsystemDocumentContract
{
    public static readonly string[] Inner=["lastChanged","population","name","address","id","distances"];
    public static readonly string[] Outer=["starsystem","polities","unownedSettlements"];
    public static readonly string[] Polity=["name","laws","laws.crimes","markets","illegalCommodities","restrictedCommodities","illegalMicroresources"];
    public static readonly string[] Market=["id","imported","exported","services","economies","links"];
    public static readonly string[] Faction=["type","name","permits","permits.region","permits.system","states"];
    public static readonly string[] FactionGate=["type","influence","hidden","homesystem_id"];
    public static readonly string[] Crime=["fine","bounty"];
    public static readonly string[] State=["trend","state","name"];
    private static readonly string[] Objects=["distances","polities","unownedSettlements","laws.crimes","markets","imported","exported","services","economies","links",
        "permits.region","permits.system","states","illegalCommodities","restrictedCommodities","illegalMicroresources"];

    /// <summary>Paths of missing required members, wrong container kinds, gate failures or unresolved references ("" = valid).</summary>
    public static IReadOnlyList<string> Missing(string json)
    {
        var missing=new List<string>();
        using var document=JsonDocument.Parse(json);
        var root=document.RootElement;
        if(!root.TryGetProperty("starsystem",out var outer)||outer.ValueKind!=JsonValueKind.Object){missing.Add("starsystem");return missing;}
        Require(outer,"starsystem",Outer,missing);
        if(!outer.TryGetProperty("starsystem",out var inner)||inner.ValueKind!=JsonValueKind.Object)return missing;
        Require(inner,"starsystem.starsystem",Inner,missing);
        var factionIds=new HashSet<ulong>();
        if(inner.TryGetProperty("minorFactions",out var factions))
            foreach(var f in Elements(factions))
            {
                var path="minorFactions."+(f.TryGetProperty("name",out var n)?n.ToString():"?");
                Require(f,path,Faction,missing);
                if(!f.TryGetProperty("id",out var id)||!id.TryGetUInt64(out var value))missing.Add(path+".id");else factionIds.Add(value);
                foreach(var gate in FactionGate)if(!f.TryGetProperty(gate,out var g)||g.ValueKind==JsonValueKind.Null)missing.Add(path+"."+gate+"(gate)");
                if(f.TryGetProperty("states",out var states))foreach(var s in Elements(states))Require(s,path+".states[]",State,missing);
            }
        var marketIds=new HashSet<ulong>();
        if(outer.TryGetProperty("polities",out var polities))
            foreach(var p in Elements(polities))
            {
                Require(p,"polity",Polity,missing);
                if(p.TryGetProperty("laws",out var laws)&&laws.TryGetProperty("crimes",out var crimes))foreach(var c in Elements(crimes))Require(c,"polity.laws.crimes[]",Crime,missing);
                if(p.TryGetProperty("controllingMinorFaction",out var cmf)&&(!cmf.TryGetUInt64(out var owner)||!factionIds.Contains(owner)))missing.Add("polity.controllingMinorFaction(unresolved)");
                if(p.TryGetProperty("markets",out var markets))
                    foreach(var m in Elements(markets))
                    {
                        Require(m,"market",Market,missing);
                        if(m.TryGetProperty("id",out var id)&&id.TryGetUInt64(out var value))marketIds.Add(value);
                    }
            }
        if(inner.TryGetProperty("systemcontroller_market_id",out var controller)&&(!controller.TryGetUInt64(out var cm)||!marketIds.Contains(cm)))
            missing.Add("systemcontroller_market_id(unresolved)");
        return missing;
    }
    private static IEnumerable<JsonElement> Elements(JsonElement container)=>container.ValueKind==JsonValueKind.Object
        ?container.EnumerateObject().Select(item=>item.Value).Where(value=>value.ValueKind==JsonValueKind.Object).ToArray():[];
    private static void Require(JsonElement node,string path,string[] members,List<string> missing)
    {
        foreach(var member in members)
        {
            var current=node;var found=true;
            foreach(var part in member.Split('.'))
            {
                if(current.ValueKind!=JsonValueKind.Object||!current.TryGetProperty(part,out var next)){found=false;break;}
                current=next;
            }
            if(!found)missing.Add(path+"."+member);
            else if(Objects.Contains(member)&&current.ValueKind!=JsonValueKind.Object)missing.Add(path+"."+member+"(object)");
        }
    }
}
