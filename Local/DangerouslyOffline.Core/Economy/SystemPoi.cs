using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// The RPC18 instance definitions (system markers) of one system: the nav beacon and resource extraction sites.
/// Evidence (private captures, rebuilt 2026-11-03 from every official session: 274 RPC18 replies decoded exactly with
/// <see cref="EdServerInstanceDefinitionMessageCodec"/> and re-encoded bit for bit; 76 systems with markers, 2 with an empty reply):
/// - who places them: the server. Offline journals before the server first sent markers (2026-10-28) hold no NavBeacon and no
///   ResourceExtraction signal at all; the first such signal follows the change, and every system with one had markers served. The client does not generate them from StellarForge or
///   the system key. Beacon and resource-site poses are bit-identical in every reply of a system across sessions (22 multi-session systems):
///   the official placement is fixed per system, not rolled per visit.
/// - nav beacon: kind 2, "$MULTIPLAYER_SCENARIO42_TITLE;", prefab "Fixed_Human_Wreck", floats 2000/0, values [3,5,2], tail 2, zero rotation,
///   anchored to the system's arrival star (body index 0, 1 or 2; a close-binary barycentre in 2 systems, below), 2.9e8-1.05e10 m from it (median 1.06e9); direction uniform on the sphere
///   (mean |y|/r 0.52). For main-sequence arrival stars the distance is 1.6-3.5 star radii (72 systems, public radius); white dwarfs are far
///   outside that ratio. The template id follows the system allegiance: Alliance 128842321 (5/5), Empire 128842325 (1/1), Federation 128842327
///   (37 of 41), Independent and Pilots Federation 128842329 (27 of 29).
/// - compromised nav beacon: "$MULTIPLAYER_SCENARIO80_TITLE;" (official journal name "Compromised Nav Beacon", SignalType NavBeacon), tail 4,
///   the allegiance template + 1: Federation 128842328 (4 systems), Independent 128842330 (2 systems). It replaces the ordinary beacon in those
///   systems. A captured one is persistent. The solo event policy may temporarily replace an ordinary beacon on the same verified anchor.
/// - resource extraction sites: kind 3, prefab "StellarForge_AsteroidCluster", anchored to a ring body, position in the ring's frame with
///   radial distance inside [inner, outer] and |y| &lt;= 2.5 km. Templates: hazardous SCENARIO79 128842310 [8,5,3] tail 4;
///   high SCENARIO78 128842312 [3,8,5] tail 4; normal SCENARIO14 128842318 [3,8,5] tail 3; low SCENARIO77 128842315 [3,8,5] tail 2.
///   Rule weights (45-system analysis, 110 rings): sites per ring 0 (40), 1 (25), 2 (25), 3 (16), 4 (4); up to 14 sites per system. The site
///   type does NOT follow the ring type (Icy, Rocky, Metal Rich and Metallic rings all carry every type) nor the system security; captured
///   frequency normal 41, low 39, hazardous 31, high 28. The sidecar has no ring reserve level.
/// - The original sample lacked kind 1 and kind 4. A later November 19 capture contained two kind-4 life clouds.
///   They are replayed only via SystemPoiOverlay. Conflict zones use starsystem unownedSettlements "Warzone_PointRace_{Low,Med,High}_01".
/// - kind 0 is the fixed-event / scenario-site class (everything that is neither beacon nor resource site, prefabs Fixed_Human_*):
///   SCENARIO81 crash sites (official name "crash site", Fixed_Human_Debris, templates 128842224/128842225, values [6,7], radius 5000, tail 0),
///   $FIXED_EVENT_PROBE (Fixed_Human_Wreck, [4]), $FIXED_EVENT_CAPSHIP (Fixed_Human_Debris, [7,6]), $FIXED_EVENT_CHECKPOINT / CONVOY
///   (Fixed_Human_Generic, [5]) and $FIXED_EVENT_HIGHTHREATSCENARIO_T5 / T7 (Fixed_Human_Weapons, [3]). Crash sites and probes are persistent
///   (same pose in every reply over 6-7 sessions) and served from the overlay's fixed list; checkpoints, convoys and high-threat events move
///   between replies (event state) and are never served. Kind-0 items are never authored outside their captured system.
/// - the trailing U32 (tail) matches the signal threat level where the title names one (HIGHTHREATSCENARIO_T5 tail 5, _T7 tail 7); beacon 2,
///   compromised beacon 4, resource sites 2/3/4/4 fit that reading (INFERENCE).
/// - close binaries (body pack, 2026-11-11 re-analysis of the 76 captured beacons): 74 beacons are anchored to the arrival star itself, but
///   the 2 systems whose arrival star shares its immediate barycentre with a companion star at about 12 ls (Marditj 3961864063339: A+B
///   11 ls, anchor barycentre 1 at 7.95e9 m; Bentin 1183498375898: A+B 12 ls, anchor barycentre 2 at 1.05e10 m) are anchored to that
///   barycentre, at 2.29 and 2.92 times the pair's separation (sum of the two semi-major axes). The nearest star-anchored companion pairs
///   are at 24 ls (LHS 2813) and 36 ls (Tiapalan). See <see cref="BeaconPlacementOf"/>.
/// AUTHORED (POLICY, for systems without a captured reply; logged as world.objects.policy-placed): the allegiance beacon template (Empire
/// 128842325 from one captured system), a deterministic direction, a distance by the arrival star's class (<see cref="BeaconRuleOf"/>; the
/// close-binary barycentre anchor above when the client's tree is the official one), and per ring a deterministic site count and type
/// drawn from the captured distributions above, placed inside the ring with a ring-plane offset within 2.5 km. The official per-system values
/// are not derivable from public data.
/// </summary>
public static class SystemPoi
{
    public const ulong BeaconAlliance=128842321,BeaconEmpire=128842325,BeaconFederation=128842327,BeaconIndependent=128842329;
    /// <summary>Captured SCENARIO80 compromised nav beacons. No numeric variant was captured for Empire or Alliance.</summary>
    public const ulong BeaconFederation80=128842328,BeaconIndependent80=128842330;
    private const string NormalTitle="$MULTIPLAYER_SCENARIO42_TITLE;",CompromisedTitle="$MULTIPLAYER_SCENARIO80_TITLE;";

    /// <summary>
    /// The nav beacon state machines the client ships (client library 337337, STATIC ac954620287b84ef171727f6e542e653d8b20f74,
    /// Items/StateMachines/ScenarioStateMachines/NavBeaconScenarios, 11 machines; their ship sets read from the per-machine CodeStateMachine
    /// archives' MaintainShipPopulation references, EVIDENCE):
    /// - {Alliance,Empire,Federation,Independent}Beacon_Traffic: NonAnarchy_{BountyHunter,Pirates,Police,Smugglers,Traders} (4 archives).
    /// - the same four _Compromised: NonAnarchy_{BountyHunter,Pirates,Smugglers,Traders}_Hard, no police (4 archives).
    /// - AnarchyBeacon_Traffic: Anarchy_{BountyHunters,Pirates,Smugglers,Traders}, no police; AnarchyBeacon_Traffic_Compromised: their _Hard sets.
    /// - ThargoidBeacon_Traffic: NonAnarchy_AX_Military only (AX military patrols).
    /// Only the Federation, Alliance and Independent ordinary machines and the Federation/Independent compromised marker templates were
    /// captured; which official systems used the Anarchy or Thargoid machines is not captured (their selection below is POLICY).
    /// </summary>
    internal const string AnarchyTraffic="AnarchyBeacon_Traffic",AnarchyTrafficCompromised="AnarchyBeacon_Traffic_Compromised",ThargoidTraffic="ThargoidBeacon_Traffic";

    /// <summary>
    /// Per-visit traffic on one verified beacon. An ambiguous overlay is left untouched. A captured compromised beacon never rolls,
    /// but its visit can suppress piracy on an AX front or in lockdown and select Anarchy traffic. Compromised: the captured
    /// Federation / Independent compromised template (others keep their
    /// verified numeric template), the SCENARIO80 title and threat 4, and the compromised state machine of the allegiance (Anarchy government:
    /// the Anarchy one). Thargoid: the marker is unchanged (no captured Thargoid-beacon marker), only the traffic is the AX-military machine.
    /// No incident in an Anarchy-government system: the Anarchy machine (no police).
    /// </summary>
    internal static IReadOnlyList<InstanceDefinitionItem> VisitBeacons(ulong system,IReadOnlyList<InstanceDefinitionItem> markers,Func<ulong,BeaconVisit>? visit,
        Func<ulong,BeaconVisit>? capturedVisit=null)
    {
        if(visit is null&&capturedVisit is null)return markers;
        int index=-1;
        for(int i=0;i<markers.Count;i++)
        {
            if(markers[i].Kind!=2)continue;
            if(index>=0)return markers; // ambiguous overlay
            index=i;
        }
        if(index<0||markers[index] is not {Prefab:"Fixed_Human_Wreck"} beacon)return markers;
        BeaconVisit chosen;
        if(beacon is {Title:CompromisedTitle,Tail:4,Template:BeaconFederation80 or BeaconIndependent80}&&capturedVisit!=null)
        {
            chosen=capturedVisit(system);
            if(chosen is {Incident:BeaconIncident.Compromised,Anarchy:false})return markers;
            // Restore only the known ordinary mate, without moving the anchor or touching the overlay.
            beacon=beacon with{Template=beacon.Template==BeaconFederation80?BeaconFederation:BeaconIndependent,Title=NormalTitle,Tail=2,Scenario=null};
        }
        else if(beacon is {Title:NormalTitle,Tail:2,Template:BeaconAlliance or BeaconEmpire or BeaconFederation or BeaconIndependent}&&visit!=null)
            chosen=visit(system);
        else return markers;
        InstanceDefinitionItem changed=chosen.Incident switch
        {
            BeaconIncident.Compromised=>beacon with{Template=beacon.Template switch{BeaconFederation=>BeaconFederation80,BeaconIndependent=>BeaconIndependent80,_=>beacon.Template},
                Title=CompromisedTitle,Tail=4,Scenario=chosen.Anarchy?AnarchyTrafficCompromised:CompromisedTraffic(beacon.Template)},
            BeaconIncident.Thargoid=>beacon with{Scenario=ThargoidTraffic},
            _=>chosen.Anarchy?beacon with{Scenario=AnarchyTraffic}:beacon,
        };
        if(ReferenceEquals(changed,markers[index]))return markers;
        var result=markers.ToArray();
        result[index]=changed;
        return result;
    }

    /// <summary>The compromised state machine of an ordinary beacon template's allegiance.</summary>
    private static string CompromisedTraffic(ulong template)=>template switch
    {
        BeaconAlliance=>"AllianceBeacon_Traffic_Compromised",BeaconEmpire=>"EmpireBeacon_Traffic_Compromised",
        BeaconFederation=>"FederationBeacon_Traffic_Compromised",_=>"IndependentBeacon_Traffic_Compromised",
    };

    /// <summary>The RPC10 spec number of a beacon template (captured for the Federation 6, Alliance 4 and Independent 5 beacons; compromised
    /// templates use their allegiance's; Empire: <see cref="EmpireBeaconSpecPlaceholder"/>). The client compares it with 1 only.</summary>
    private static uint BeaconSpec(ulong template)=>template switch
    {
        BeaconFederation or BeaconFederation80=>6,BeaconAlliance=>4,BeaconEmpire=>EmpireBeaconSpecPlaceholder,_=>5,
    };
    /// <summary>Authored bound on resource sites per system (captured maximum 14), well inside the RPC18 item bound.</summary>
    public const int MaximumResourceSites=16;
    /// <summary>Largest ring-plane offset of an authored site (captured |y| up to 2486 m).</summary>
    public const double RingPlaneOffsetMeters=2500;
    private const string ResourcePrefab="StellarForge_AsteroidCluster";
    private static readonly (int Scenario,ulong Template,uint[] Tags,uint Tail)[] ResourceKinds=
    [
        (79,128842310,[8,5,3],4),(78,128842312,[3,8,5],4),(14,128842318,[3,8,5],3),(77,128842315,[3,8,5],2),
    ];
    /// <summary>Captured frequency of each <see cref="ResourceKinds"/> entry (139 ring sites).</summary>
    private static readonly int[] ResourceKindWeights=[31,28,41,39];
    /// <summary>Captured rings carrying 0..4 resource sites (110 rings).</summary>
    private static readonly int[] SitesPerRingWeights=[40,25,25,16,4];

    /// <summary>
    /// Marker templates the planner or a captured overlay can serve whose RPC10 scenarios were never captured: no scenario is pushed at
    /// them. Theories for native verification only (never authored): high/normal sites
    /// "*HighIntensity"/"*MediumIntensity" with neighbouring sub-templates (128842313/128842314, 128842319/128842320) by analogy with low
    /// (128842316/128842317 + the site id) and hazardous (128842311 + the site id). Kind-0 crash sites: one push was captured at 128842224
    /// (ScenarioName "Wreckage_HighlinerAntares", spec 1, plus a "SystemLevelIdx" property of an uncaptured type tag 0x2074E98F whose value
    /// differed between visits); it is not authored (kind-0 items are never matched by <see cref="NearestMarker"/>).
    /// </summary>
    public static readonly IReadOnlySet<ulong> UncapturedScenarioTemplates=new HashSet<ulong>{128842312,128842318};

    /// <summary>
    /// AUTHORED (owner 2026-11-28, Empire systems showed the beacon marker with no beacon): the Empire beacon scenario. The name is the client's
    /// state machine Items/StateMachines/ScenarioStateMachines/NavBeaconScenarios/EmpireBeacon_Traffic (client library 334925, beside the
    /// captured Federation/Alliance/Independent ones). The spec number is NOT captured: static RE (session note empire-beacon-spectype.md) found
    /// that the client reads ScenarioSpecType only in the AI ship spawner and only compares it with 1 (capital-ship name seed); scenario start
    /// reads Location and ScenarioName only. 3 is a placeholder outside 1 and the captured 4/5/6.
    /// </summary>
    public const uint EmpireBeaconSpecPlaceholder=3;

    /// <summary>
    /// RPC10 scenarios activated at an RPC18 marker, by the marker's template (<see cref="EdServerScenarioLocationMessageCodec"/>).
    /// Captured (private, 11548 pushes, the Location pose bit-equal to the marker): Federation beacon 128842327 FederationBeacon_Traffic spec 6;
    /// Alliance beacon 128842321 AllianceBeacon_Traffic spec 4; low resource site 128842315 Authority/PiratesLowIntensity (316/317, spec 0)
    /// and MinersLowIntensity (315, spec 2); hazardous site 128842310 PiratesAnarchy (311, spec 0) and MinersAnarchy (310, spec 2).
    /// Independent / Pilots Federation beacon 128842329 IndependentBeacon_Traffic spec 5 (official full-20261029-213852, CD-33 8748: 6 identical
    /// pushes; claims MaintainNavBeacon, NonAnarchy_*, AIFixedScenarioAmbientSpawner_0/1 as at the Federation and Alliance beacons).
    /// Compromised state-machine names: client-library 337337, STATIC ac954620287b84ef171727f6e542e653d8b20f74,
    /// NavBeaconScenarios (also present in 334925). Their RPC10 spec numbers are inferred from the ordinary beacon of each allegiance.
    /// High (128842312) and normal (128842318) sites were never dropped into in a capture: their scenario names are unknown and none is authored.
    /// Order: the low-site drop carried Authority and Pirates first (Miners followed on pose updates); the hazardous drop Pirates then Miners.
    /// </summary>
    public static IReadOnlyList<(ulong Template,string Name,uint SpecType)> Scenarios(ulong markerTemplate)=>markerTemplate switch
    {
        BeaconFederation=>[(BeaconFederation,"FederationBeacon_Traffic",6)],
        BeaconAlliance=>[(BeaconAlliance,"AllianceBeacon_Traffic",4)],
        BeaconIndependent=>[(BeaconIndependent,"IndependentBeacon_Traffic",5)],
        BeaconEmpire=>[(BeaconEmpire,"EmpireBeacon_Traffic",EmpireBeaconSpecPlaceholder)],
        BeaconFederation80=>[(BeaconFederation80,"FederationBeacon_Traffic_Compromised",6)],
        BeaconIndependent80=>[(BeaconIndependent80,"IndependentBeacon_Traffic_Compromised",5)],
        128842315=>[(128842316,"AuthorityLowIntensity",0),(128842317,"PiratesLowIntensity",0),(128842315,"MinersLowIntensity",2)],
        128842310=>[(128842311,"PiratesAnarchy",0),(128842310,"MinersAnarchy",2)],
        _=>[],
    };

    /// <summary>Farthest normal-space island request still taken as arriving at a marker. Captured drops: beacons at 2000 m (the item's
    /// first float), resource sites at 13.8-20.4 km; authored bound with margin.</summary>
    public const double ScenarioArrivalMeters=50_000;

    /// <summary>The RPC10 pushes for a normal-space island request at <paramref name="frame"/> (x, y, z in that frame): the scenarios of the
    /// nearest beacon or resource-site marker anchored to the same frame within <see cref="ScenarioArrivalMeters"/>, none otherwise.</summary>
    public static IReadOnlyList<ScenarioLocation> ScenariosAt(IReadOnlyList<InstanceDefinitionItem> markers,ulong frame,double x,double y,double z)
        =>NearestMarker(markers,frame,x,y,z) is {} nearest?ScenariosOf(nearest):[];

    /// <summary>The nearest beacon or resource-site marker anchored to <paramref name="frame"/> within <see cref="ScenarioArrivalMeters"/>
    /// of (x, y, z), or null. A marker whose template has no known scenario is still returned (see <see cref="UncapturedScenarioTemplates"/>).</summary>
    public static InstanceDefinitionItem? NearestMarker(IReadOnlyList<InstanceDefinitionItem> markers,ulong frame,double x,double y,double z)
    {
        InstanceDefinitionItem? nearest=null;var best=ScenarioArrivalMeters;
        foreach(var marker in markers)
        {
            if(marker.Anchor!=frame||marker.Kind is not(2 or 3))continue;
            var distance=Math.Sqrt((x-marker.X)*(x-marker.X)+(y-marker.Y)*(y-marker.Y)+(z-marker.Z)*(z-marker.Z));
            if(distance<=best){best=distance;nearest=marker;}
        }
        return nearest;
    }

    /// <summary>The RPC10 pushes of one marker: its template's <see cref="Scenarios"/>, each located at the marker's pose.</summary>
    public static IReadOnlyList<ScenarioLocation> ScenariosOf(InstanceDefinitionItem marker)
    {
        var pose=new ScenarioPose(marker.Anchor,marker.X,marker.Y,marker.Z,marker.RotX,marker.RotY,marker.RotZ,marker.PoseFlag);
        // A per-visit traffic choice (VisitBeacons) names its state machine; the template and spec stay the marker's.
        if(marker is {Kind:2,Scenario:{Length:>0} scenario})
            return [EdServerScenarioLocationMessageCodec.Create(marker.Template,pose,scenario,BeaconSpec(marker.Template))];
        // RPC10 serializes ScenarioName separately from the template. Only these two allegiances share their numeric id.
        if(marker is {Kind:2,Title:CompromisedTitle,Tail:4})
        {
            if(marker.Template==BeaconEmpire)
                return [EdServerScenarioLocationMessageCodec.Create(BeaconEmpire,pose,"EmpireBeacon_Traffic_Compromised",EmpireBeaconSpecPlaceholder)];
            if(marker.Template==BeaconAlliance)
                return [EdServerScenarioLocationMessageCodec.Create(BeaconAlliance,pose,"AllianceBeacon_Traffic_Compromised",4)];
        }
        return Scenarios(marker.Template).Select(s=>EdServerScenarioLocationMessageCodec.Create(s.Template,pose,s.Name,s.SpecType)).ToArray();
    }

    /// <summary>Beacon template id for an allegiance code (lowercase letters, see <see cref="StarsystemDocumentBuilder.Code"/>).</summary>
    public static ulong BeaconTemplate(string allegiance)=>allegiance switch
        {"alliance"=>BeaconAlliance,"empire"=>BeaconEmpire,"federation"=>BeaconFederation,_=>BeaconIndependent};

    /// <summary>Markers for <paramref name="address"/>: one nav beacon (anchored to the main star, body 0 when the main star is not public,
    /// or the close-binary barycentre of <paramref name="beacon"/>), then resource sites on rings. A system without public body facts (not in
    /// the populated-systems source) gets no markers: both official empty RPC18 replies (69 argument bits) were for systems absent from that
    /// source, and every captured system with a beacon is in it. <paramref name="maximumResourceSites"/>: the system's site bound (rings in
    /// index order fill it); a ring's sites depend only on the system and the ring's index. <paramref name="beacon"/>: the beacon's anchor
    /// and distance (<see cref="BeaconPlacementOf"/>); null: the main star with no star facts (the unknown-class band).</summary>
    public static IReadOnlyList<InstanceDefinitionItem> Plan(ulong address,SystemBodySites? sites,string allegiance,int maximumResourceSites=MaximumResourceSites,
        BeaconPlacement? beacon=null)
    {
        var items=new List<InstanceDefinitionItem>();
        if(sites is null)return items;
        var hash=BodySiteFields.Mix(address);
        // Direction: uniform on the sphere from two hash words; distance by the arrival star's class (BeaconRuleOf).
        var u=(hash&0xFFFF_FFFF)/(double)0x1_0000_0000*2-1;var phi=(hash>>32)/(double)0x1_0000_0000*2*Math.PI;
        var placed=beacon??BeaconPlacementOf(address,sites.MainStar,null,trustedTree:false);
        var distance=placed.Distance;var planar=Math.Sqrt(1-u*u);
        var star=(ulong)placed.Anchor<<55|address;
        items.Add(new(BeaconTemplate(allegiance),star,Math.Round(distance*planar*Math.Cos(phi)),Math.Round(distance*u),Math.Round(distance*planar*Math.Sin(phi)),0,0,0,
            false,2,NormalTitle,"Fixed_Human_Wreck",2000,0,[3,5,2],2));
        var resources=0;
        foreach(var ring in sites.Rings.Where(r=>double.IsFinite(r.Inner)&&double.IsFinite(r.Outer)&&r.Outer>r.Inner&&r.Inner>0).OrderBy(r=>r.BodyId))
        {
            var ringHash=BodySiteFields.Mix(address^((ulong)ring.BodyId<<55));
            var count=Pick(SitesPerRingWeights,ringHash);
            for(var n=0;n<count&&resources<maximumResourceSites;n++,resources++)
            {
                var siteHash=BodySiteFields.Mix(ringHash+(ulong)n+1);
                var kind=ResourceKinds[Pick(ResourceKindWeights,BodySiteFields.Mix(siteHash))];
                var radius=ring.Inner+(ring.Outer-ring.Inner)*(0.05+0.9*((siteHash>>8&0xFFFF)/65536.0));
                var angle=(siteHash>>24&0xFFFF)/65536.0*2*Math.PI;
                var offset=((siteHash>>40&0xFFFF)/65535.0*2-1)*RingPlaneOffsetMeters;
                items.Add(new(kind.Template,(ulong)ring.BodyId<<55|address,Math.Round(radius*Math.Cos(angle),3),Math.Round(offset,3),Math.Round(radius*Math.Sin(angle),3),0,0,0,
                    false,3,$"$MULTIPLAYER_SCENARIO{kind.Scenario}_TITLE;",ResourcePrefab,2000,0,kind.Tags,kind.Tail));
            }
        }
        return items;
    }

    public const double LightSecond=299_792_458;
    /// <summary>Captured main-sequence beacon distance in arrival-star radii (72 systems: 1.63-3.51, median 2.6).</summary>
    public const double BeaconRatioMin=1.6,BeaconRatioMax=3.5;
    /// <summary>Captured closest beacon (2.926e8 m, Ross 248, an M V star of radius 1.11e8 m at 2.63 radii): the floor of every class.</summary>
    public const double BeaconFloor=2.9e8;
    /// <summary>The unknown-class band (no star facts): the former rule's 0.6-1.8e9 m, which holds the captured median 1.06e9 m.</summary>
    public const double UnknownMin=6e8,UnknownMax=1.8e9;
    /// <summary>
    /// Largest pair separation (the arrival star's and its companion's semi-major axes about their shared immediate barycentre) that anchors
    /// the beacon to that barycentre. POLICY threshold between the captured cases: 11.6 and 12 ls anchored to the barycentre (2 of 2), 24 and
    /// 36 ls anchored to the star (LHS 2813, Tiapalan).
    /// </summary>
    public const double CloseBinaryMaxSeparation=18*LightSecond;
    /// <summary>Close-binary beacon distance from the barycentre in pair separations (captured 2.29 and 2.92).</summary>
    public const double BinaryRatioMin=2.25,BinaryRatioMax=2.95;

    /// <summary>
    /// The arrival star's class for the beacon rule, from journal StarType and Luminosity: N neutron star, H black hole, the supermassive one,
    /// D* white dwarfs, W* Wolf-Rayet, C/CN/CJ/CH/CHd/CS/S/MS carbon stars, *Giant* types and O-M stars of luminosity class 0/I/II/III giants,
    /// TTS/AeBe young stars, L/T/Y brown dwarfs, O/B/A/F/G/K/M main sequence; anything else (or no type) unknown.
    /// </summary>
    public static BeaconStarClass ClassOf(string? starType,string? luminosity)
    {
        var type=starType?.Trim()??"";var cls=luminosity?.Trim()??"";
        if(type.Length==0)return BeaconStarClass.Unknown;
        if(type=="N")return BeaconStarClass.NeutronStar;
        if(type=="H")return BeaconStarClass.BlackHole;
        if(type=="SupermassiveBlackHole")return BeaconStarClass.SupermassiveBlackHole;
        if(type[0]=='D')return BeaconStarClass.WhiteDwarf;
        if(type[0]=='W')return BeaconStarClass.WolfRayet;
        if(type is "C" or "CN" or "CJ" or "CH" or "CHd" or "CS" or "S" or "MS")return BeaconStarClass.CarbonStar;
        if(type.Contains("Giant",StringComparison.OrdinalIgnoreCase))return BeaconStarClass.Giant;
        if(type is "TTS" or "AeBe")return BeaconStarClass.YoungStar;
        if(type is "L" or "T" or "Y")return BeaconStarClass.BrownDwarf;
        if(type is "O" or "B" or "A" or "F" or "G" or "K" or "M")
            return cls.StartsWith('0')||cls.StartsWith('I')&&!cls.StartsWith("IV",StringComparison.Ordinal)?BeaconStarClass.Giant:BeaconStarClass.MainSequence;
        return BeaconStarClass.Unknown;
    }

    /// <summary>
    /// The beacon distance rule of a star class. Ratio classes: k in [RatioMin, RatioMax] times the star's radius (no radius: the absolute band);
    /// absolute classes: [AbsoluteMin, AbsoluteMax] metres from the star's centre; never below <see cref="BeaconRule.Floor"/> nor 1.6 radii.
    /// EVIDENCE: main sequence (70 captured: A 1, F 2, G 5, K 22, M 40; 1.63-3.51 radii) and L brown dwarfs (2: 2.86, 2.97 radii); white
    /// dwarfs (2: DA 6.63e8 m, DC 1.62e9 m, i.e. 167 and 185 radii, so a radius ratio does not hold for them). POLICY (never captured): T/Y
    /// dwarfs, young stars, giants, carbon stars and Wolf-Rayet stars take the main-sequence ratio (they have a real photosphere radius in the
    /// pack; a Wolf-Rayet star also at least 3 ls for its heat); neutron stars and black holes 3-6 ls (well beyond 1 ls; their exclusion
    /// zones and jet cones are compact, as the white dwarfs' 2-5 ls beacons show); the supermassive black hole 100-200 ls (Sagittarius A*'s
    /// Schwarzschild radius is about 40 ls).
    /// </summary>
    public static BeaconRule BeaconRuleOf(BeaconStarClass starClass)=>starClass switch
    {
        BeaconStarClass.MainSequence=>new(starClass,BeaconRatioMin,BeaconRatioMax,UnknownMin,UnknownMax,BeaconFloor,"EVIDENCE"),
        BeaconStarClass.BrownDwarf=>new(starClass,BeaconRatioMin,BeaconRatioMax,UnknownMin,UnknownMax,BeaconFloor,"EVIDENCE (L), POLICY (T, Y)"),
        BeaconStarClass.WhiteDwarf=>new(starClass,0,0,UnknownMin,UnknownMax,UnknownMin,"EVIDENCE (2 captured inside the band)"),
        BeaconStarClass.NeutronStar or BeaconStarClass.BlackHole=>new(starClass,0,0,3*LightSecond,6*LightSecond,3*LightSecond,"POLICY"),
        BeaconStarClass.SupermassiveBlackHole=>new(starClass,0,0,100*LightSecond,200*LightSecond,100*LightSecond,"POLICY"),
        BeaconStarClass.WolfRayet=>new(starClass,BeaconRatioMin,BeaconRatioMax,3*LightSecond,6*LightSecond,3*LightSecond,"POLICY"),
        _=>new(starClass,BeaconRatioMin,BeaconRatioMax,UnknownMin,UnknownMax,BeaconFloor,"POLICY"),
    };

    /// <summary>The closest a beacon may come to the centre of a star of this rule and radius (metres; null or invalid radius: unknown).</summary>
    public static double BeaconMinimum(BeaconRule rule,double? radius)
    {
        var r=radius is {} value&&double.IsFinite(value)&&value>0?value:0;
        return Math.Max(Math.Max(rule.Floor,BeaconRatioMin*r),rule.RatioMax>0&&r>0?rule.RatioMin*r:rule.AbsoluteMin);
    }

    /// <summary>
    /// The rule beacon's anchor and distance for <paramref name="address"/>. <paramref name="bodies"/>: the system's public bodies (body pack,
    /// official indices; stars and barycentres are enough), null when unknown. <paramref name="trustedTree"/>: the client generates the official
    /// tree (official key, no contradicting client tree), so the pack's arrival star (DistanceFromArrivalLS 0) and its barycentres are the
    /// client's bodies; otherwise the anchor is <paramref name="mainStar"/> (the client-frame main star) and the facts are those of
    /// <paramref name="factsStar"/> (the dump main star; default <paramref name="mainStar"/>). With a trusted tree an arrival star whose immediate
    /// barycentre holds a companion star within <see cref="CloseBinaryMaxSeparation"/> anchors the beacon to that barycentre (EVIDENCE 2 of 2,
    /// class remarks) at <see cref="BinaryRatioMin"/>-<see cref="BinaryRatioMax"/> pair separations, at least every pair star's apoapsis plus its
    /// own <see cref="BeaconMinimum"/>. Deterministic per system. Without star facts: the unknown-class band, drawn exactly as the former rule.
    /// </summary>
    public static BeaconPlacement BeaconPlacementOf(ulong address,uint? mainStar,IReadOnlyList<Galaxy.GalaxyBody>? bodies,bool trustedTree,uint? factsStar=null)
    {
        var draw=BodySiteFields.Mix(BodySiteFields.Mix(address));
        var unit=(draw>>11)/(double)(1UL<<53);
        var arrival=trustedTree?bodies?.Where(b=>b.Kind==NativeBodyKind.Star&&b.DistanceFromArrivalLS==0).OrderBy(b=>b.BodyId).FirstOrDefault():null;
        var anchor=arrival?.BodyId??mainStar??0;
        var facts=arrival??bodies?.FirstOrDefault(b=>b.BodyId==(factsStar??mainStar??0)&&b.Kind==NativeBodyKind.Star);
        var starClass=ClassOf(facts?.StarType,facts?.Luminosity);var rule=BeaconRuleOf(starClass);
        if(arrival is not null&&CloseBinary(arrival,bodies!) is var (barycentre,separation,clearance))
            return new(barycentre,Math.Round(Math.Max(separation*(BinaryRatioMin+unit*(BinaryRatioMax-BinaryRatioMin)),clearance)),starClass,true,"close-binary barycentre");
        var radius=facts?.Radius is {} r&&double.IsFinite(r)&&r>0?r:(double?)null;
        double distance;string basis;
        if(rule.RatioMax>0&&radius is {} known){distance=known*(rule.RatioMin+unit*(rule.RatioMax-rule.RatioMin));basis="radius ratio";}
        else{distance=rule.AbsoluteMin+draw%(ulong)(rule.AbsoluteMax-rule.AbsoluteMin);basis="absolute band";}
        return new(anchor,Math.Round(Math.Max(distance,BeaconMinimum(rule,radius))),starClass,false,basis);
    }

    /// <summary>The barycentre, pair separation and clearance (farthest pair star's apoapsis plus its <see cref="BeaconMinimum"/>) of a close
    /// binary around <paramref name="arrival"/>; null when its immediate parent is not a barycentre with a companion star within
    /// <see cref="CloseBinaryMaxSeparation"/> or a semi-major axis is unknown.</summary>
    private static (uint Barycentre,double Separation,double Clearance)? CloseBinary(Galaxy.GalaxyBody arrival,IReadOnlyList<Galaxy.GalaxyBody> bodies)
    {
        if(arrival.Parents is not {Count:>0} parents||parents[0].Kind!="Null"||arrival.SemiMajorAxis is not {} own||!(own>0)||!double.IsFinite(own))return null;
        var companions=bodies.Where(b=>b.BodyId!=arrival.BodyId&&b.Kind==NativeBodyKind.Star&&b.Parents is {Count:>0} p&&p[0]==parents[0]).ToArray();
        if(companions.Length==0||companions.Any(c=>c.SemiMajorAxis is not {} a||!(a>0)||!double.IsFinite(a)))return null;
        var separation=own+companions.Max(c=>c.SemiMajorAxis!.Value);
        if(separation>CloseBinaryMaxSeparation)return null;
        var clearance=companions.Append(arrival).Max(star=>star.SemiMajorAxis!.Value*(1+Math.Clamp(star.Eccentricity??0,0,0.99))
            +BeaconMinimum(BeaconRuleOf(ClassOf(star.StarType,star.Luminosity)),star.Radius));
        return (parents[0].BodyId,separation,clearance);
    }

    /// <summary>Index drawn from <paramref name="weights"/> by the high word of <paramref name="hash"/>.</summary>
    private static int Pick(int[] weights,ulong hash)
    {
        var roll=(long)((hash>>32)%(ulong)weights.Sum());
        for(var i=0;i<weights.Length;i++){if(roll<weights[i])return i;roll-=weights[i];}
        return weights.Length-1;
    }
}

/// <summary>The class of the star a rule beacon is placed against (<see cref="SystemPoi.ClassOf"/>).</summary>
public enum BeaconStarClass{Unknown,MainSequence,BrownDwarf,YoungStar,Giant,CarbonStar,WolfRayet,WhiteDwarf,NeutronStar,BlackHole,SupermassiveBlackHole}

/// <summary>A beacon distance rule (<see cref="SystemPoi.BeaconRuleOf"/>): ratio band (RatioMax 0: none), absolute band and floor in metres.</summary>
public sealed record BeaconRule(BeaconStarClass Class,double RatioMin,double RatioMax,double AbsoluteMin,double AbsoluteMax,double Floor,string Evidence);

/// <summary>A rule beacon's anchor body index and distance (metres) from the anchor's centre, the star class and what decided it.</summary>
public sealed record BeaconPlacement(uint Anchor,double Distance,BeaconStarClass Class,bool Barycentre,string Basis);

/// <summary>A per-visit nav beacon incident (<see cref="SystemPoi.VisitBeacons"/>): none, pirates hold the beacon, or AX military guard it.</summary>
internal enum BeaconIncident{None,Compromised,Thargoid}

/// <summary>The beacon traffic of one visit: its incident and whether the system's government is Anarchy (the police-free machines).</summary>
internal readonly record struct BeaconVisit(BeaconIncident Incident,bool Anarchy);
