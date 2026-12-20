using System.Globalization;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// A colonisation construction hub served in its system's starsystem document (docs/COLONISATION-PLAYABLE-SPEC.md section 4.2): the market id,
/// the host's synthetic body site id, its pose (frame body address, position, rotation), the template it builds, the planned name, its distance
/// from the arrival star, the creation time (lastChanged) and the system key written into the arrival record.
/// </summary>
public sealed record ColonyDepotSite(ulong MarketId,ulong SiteId,string Name,string Template,ulong BodyAddress,double[] Position,double[] Rotation,
    double DistanceLs,long Created,string SystemKey)
{
    /// <summary>Served as the colonisation megaship (docs/COLONISATION-MEGASHIP-SPEC.md 2.1) instead of the orbital construction depot; the host's switch
    /// <c>EDO_COLONISATION_HUB</c> decides at serve time (nothing persisted), so a fallback to the depot also changes hubs that already exist.</summary>
    public bool Megaship{get;init;}
    public long FlightSeconds{get;init;}=ColonyDepots.ShipArrivalSeconds;
    /// <summary>The colonisation beacon object of a megaship hub (an <c>unownedSettlements</c> entry, MEGASHIP-SPEC 2.2); null for the depot.</summary>
    public ColonyBeaconSite? Beacon{get;init;}
    /// <summary>When the hub's market id moved band (NativeColonyClaim.MarketMovedUnix); 0 = never. Document stamp only.</summary>
    public long Moved{get;init;}
    /// <summary>The megaship's jump-out once the port is operational (docs/COLONISATION-PUBLISH-CRASH.md): the active instance's departure record and
    /// departureTime, in the carrier shape (StarsystemOverlay.CarrierMarket). Null: none served (no departure yet, or still pending).</summary>
    public CarrierSiteDeparture? Departure{get;init;}
    /// <summary>The "station under construction" object of a published colony: the orbital construction depot shape without the contribution
    /// services (nothing is delivered there), next to the megaship.</summary>
    public bool ConstructionSite{get;init;}
    /// <summary>The latest commander-visible change of this entry other than <see cref="Created"/> and <see cref="Moved"/> (a departure edge); 0 = none.
    /// Document stamp only (NativeStarsystemCatalog.ColonyChange).</summary>
    public long Stamp{get;init;}
    /// <summary>A surface construction depot (planetary/create): the captured planetaryConstructionDepot shape (docs/COLONISATION-SECONDARY-TEST-MATRIX.md 4.2).</summary>
    public bool Planetary{get;init;}
    /// <summary>A finished secondary facility (matrix 4.3, 4.4, 4.6); null: a hub, a depot or a construction site.</summary>
    public ColonyFacilityShape? Facility{get;init;}
    /// <summary>The faction a finished facility belongs to (the colony's controlling faction) and its government; null: Brewer Corporation, as every depot.</summary>
    public string? Owner{get;init;}
    public string? OwnerGovernment{get;init;}
    /// <summary>A finished Odyssey settlement's economies (pack names, served proportions, highest first) by its template's catalogue economy and its host
    /// body (<see cref="ColonySettlementProfile.Economies"/>); empty: Colony, as before phase (d) (a hub, a depot, an installation, a Horizons hub, or a
    /// host without the catalogue).</summary>
    public IReadOnlyList<(string Economy,double Proportion)> Economies{get;init;}=[];
    /// <summary>A finished Odyssey settlement lists the mission board (missions, missionsgenerated). The host sets it from the colony port's mission switch
    /// (EDO_COLONISATION_PORT_MISSIONS): a board at a one-faction colony was never flown. Being a mission destination does not depend on it.</summary>
    public bool Missions{get;init;}
    /// <summary>When this host first served the current <see cref="Economies"/> and <see cref="Missions"/> (document clock); 0 = none. Document stamp only,
    /// so a client holding the copy with the older economy or services refetches it (the ColonyPortSite.EconomyStamp pattern).</summary>
    public long EconomyStamp{get;init;}
    /// <summary>The finished Odyssey settlement's served economy set and board switch, the inputs of <see cref="EconomyStamp"/>.</summary>
    public string SettlementKey=>Facility is {Kind:ColonyFacilityKind.OdysseySettlement}
        ?string.Join(",",Economies.Select(item=>item.Economy+"="+item.Proportion.ToString(CultureInfo.InvariantCulture)))+"|"+Missions:"";
}

/// <summary>The three served classes of a finished secondary facility (docs/COLONISATION-SECONDARY-TEST-MATRIX.md 4.3, 4.4, 4.6).</summary>
public enum ColonyFacilityKind
{
    /// <summary>An orbital installation: gameplayPOI, InstallationBodySite, not dockable.</summary>
    Installation,
    /// <summary>An Odyssey surface settlement: onFootSettlement, OnFootSettlementBodySite, dockable.</summary>
    OdysseySettlement,
    /// <summary>A Horizons surface settlement ("hub"): gameplayPOI, BodySite, not dockable. Never the Odyssey shape.</summary>
    HorizonsSettlement,
}

/// <summary>How the finished gameplay name of a template is known. Nothing here is native-tested; this only separates the evidence tiers.</summary>
public enum ColonyFormEvidence
{
    /// <summary>Captured: official starsystem documents serve this template finished with this gameplay.</summary>
    Captured,
    /// <summary>Odyssey settlements: a naming rule that holds for every captured template (19 of 19).</summary>
    Rule,
    /// <summary>Client library only: the staged official catalogue's icon_symbol names this level and the level resource exists in client 334925.
    /// Never seen served finished.</summary>
    Catalogue,
}

/// <summary>
/// The served shape of a finished secondary facility. EVIDENCE (captured starsystem documents, entries carrying a colonisationTemplate; the per-template
/// gameplay names in <see cref="ColonyDepots.FacilityShape"/>): an orbital installation is a gameplayPOI (InstallationBodySite, script Installation_Standard,
/// services flightController and stationOperations "unavailable", no pads); an Odyssey settlement is an onFootSettlement (OnFootSettlementBodySite, script
/// Generate_Encounters, gameplay "&lt;decoration&gt;_Gameplay", dbname "Watson_..."); a Horizons settlement is a surface gameplayPOI (BodySite, gameplay
/// "Settlement_&lt;Size&gt;_&lt;Kind&gt;_00n", no services, no pads).
/// </summary>
public sealed record ColonyFacilityShape(ColonyFacilityKind Kind,string Gameplay,string Decoration,string DbName,(int Large,int Medium,int Small) Pads)
{
    /// <summary>An Odyssey surface settlement (the only dockable class).</summary>
    public bool Settlement=>Kind==ColonyFacilityKind.OdysseySettlement;
    /// <summary>A Horizons surface settlement (not dockable, surface).</summary>
    public bool Horizons=>Kind==ColonyFacilityKind.HorizonsSettlement;
    public ColonyFormEvidence Evidence{get;init;}=ColonyFormEvidence.Captured;
}

/// <summary>The colonisation beacon object (<c>Colonisation_NavBeacon_01</c>): its site id and its pose in the hub's body frame (the claim reply's address).</summary>
public sealed record ColonyBeaconSite(ulong SiteId,double[] Position);

/// <summary>
/// A finished colonisation hub's primary port (slice 2, docs/COLONISATION-PLAYABLE-SPEC.md section 9): the established station's market id, name, template, faction,
/// economy and system values, as the document, market routes, starsystem/info and RPC67 serve them. Created is the established time (lastChanged).
/// </summary>
public sealed record ColonyPortSite(ulong System,ulong MarketId,string Name,string SystemName,string Template,ulong BodyAddress,double DistanceLs,long Created,
    string Faction,string Government,string Allegiance,string Economy,long Population)
{
    /// <summary>When the port's market id moved band (NativeColonyClaim.MarketMovedUnix) or the port was renamed; 0 = never. Document stamp only.</summary>
    public long Moved{get;init;}
    /// <summary>Ship and module catalogue ids the port sells (ColonyPortStock, POLICY); empty: the port lists no shipyard / no outfitting service.</summary>
    public IReadOnlyList<uint> Shipyard{get;init;}=[];
    public IReadOnlyList<uint> Outfitting{get;init;}=[];
    /// <summary>The port lists the mission board (EVIDENCE: missions and missionsgenerated on 100 of 100 captured colony ports). Off by default: a board at
    /// a one-faction generated system was never flown (docs/COLONISATION-PORT-FEATURES.md section 1.4); the host sets it from EDO_COLONISATION_PORT_MISSIONS.</summary>
    public bool Missions{get;init;}
    /// <summary>The fitted station livery the document serves in livery_modules.stationlivery (<see cref="ColonyDepots.LiveryFor"/>); null = none, as before.</summary>
    public string? Livery{get;init;}
    /// <summary>The document stamp the livery moves the port to (the host's start); 0 without a livery. Document stamp only.</summary>
    public long LiveryStamp{get;init;}
    /// <summary>The port's economies by its host body (<see cref="ColonyPortEconomy.Of"/>), pack names with the served proportions (1.0, 1.4, ...), highest
    /// first; empty: the single <see cref="Economy"/> recorded at publication.</summary>
    public IReadOnlyList<(string Economy,double Proportion)> Economies{get;init;}=[];
    /// <summary>The highest of <see cref="Economies"/>, else <see cref="Economy"/>.</summary>
    public string PrimaryEconomy=>Economies.Count>0?Economies[0].Economy:Economy;
    /// <summary>The pack economy map of the port: percentages (the document builder writes a value above 1 as value / 100, so 140 is served as 1.4).</summary>
    public IReadOnlyDictionary<string,double> EconomyMap=>Economies.Count>0
        ?Economies.GroupBy(item=>item.Economy).ToDictionary(group=>group.Key,group=>Math.Round(group.First().Proportion*100,2))
        :new Dictionary<string,double>{[Economy]=100};
    /// <summary>The served economies differ from the single publication economy at 1.0 (what every port served before the host-body rule).</summary>
    public bool EconomyDerived=>Economies.Count>0&&!(Economies.Count==1&&Economies[0].Economy==Economy&&Economies[0].Proportion==1.0);
    /// <summary>When this host first served the current <see cref="Economies"/> (document clock); 0 when they are the publication economy. Document stamp
    /// only, so a client holding a copy with the older economies refetches it.</summary>
    public long EconomyStamp{get;init;}
    /// <summary>The colony's levels from its finished facilities (online.economy.colonyLevels, <see cref="ColonySystemLevels"/>); null: the band rule and the
    /// publication population, as before. <see cref="Population"/> then carries <see cref="ColonyLevels.Population"/>.</summary>
    public ColonyLevels? Levels{get;init;}
    /// <summary>The port's colonisationLinks (online.economy.colonyLevels); null: the empty {primary:{},secondary:{}}, as before.</summary>
    public ColonyLinks? Links{get;init;}
    /// <summary>The document stamp of <see cref="Levels"/> and <see cref="Links"/> (0 while the switch is off): the host's start, the last facility completion
    /// and the start of the current UTC day (the population moves once a day), whichever is latest. Document stamp only.</summary>
    public long LevelsStamp{get;init;}
}

/// <summary>The captured construction-depot market shape (EVIDENCE: 12 space construction depots in official starsystem documents).</summary>
public static class ColonyDepots
{
    /// <summary>The owner of every captured construction depot (13 of 13): a hidden independent megaconstruction faction (EVIDENCE).</summary>
    public const string Owner="Brewer Corporation",OwnerGovernment="Megaconstruction";
    /// <summary>Spansh type of the hub market (keeps every depot code path, StarsystemDocumentBuilder.StationType → spaceConstructionDepot).</summary>
    public const string Type="Space Construction Depot";
    /// <summary>Pack-style service names of the hub (NativeColonisationServices.Active needs "Construction Services").</summary>
    public static readonly string[] Services=["Dock","Autodock","Market","Contacts","Refuel","Repair","Restock","Station Menu","Construction Services"];

    /// <summary>The hub as a pack market of its system (owner Brewer Corporation), so the document builder adds its polity and the market routes
    /// resolve it.</summary>
    public static EconomyMarket Market(ColonyDepotSite site)=>site.Facility is {} facility
        ?new(site.MarketId,site.Name,facility.Kind switch{ColonyFacilityKind.OdysseySettlement=>SettlementType,ColonyFacilityKind.HorizonsSettlement=>HorizonsType,_=>InstallationType},
            site.DistanceLs,facility.Settlement?ColonySettlementProfile.PackServices(site):[],
            facility.Settlement?ColonySettlementProfile.EconomyMap(site):new Dictionary<string,double>{["Colony"]=100},site.Owner??Owner,"None",[],[])
            {PrimaryEconomy=facility.Settlement?ColonySettlementProfile.PrimaryEconomy(site):"Colony",Government=site.Owner is null?OwnerGovernment:site.OwnerGovernment??"",Pads=facility.Pads}
        :new(site.MarketId,site.Name,site.Planetary?PlanetaryType:Type,site.DistanceLs,site.Megaship?ShipServices:site.ConstructionSite?SiteServices:Services,
            new Dictionary<string,double>{["Colony"]=100},Owner,"None",[],[]){PrimaryEconomy="Colony",Government=OwnerGovernment,Pads=(1,1,1)};

    /// <summary>
    /// Whether a served colony object is never a mission destination (a mission sent there could never be handed in, or would outlive it).
    /// EVIDENCE: no captured construction depot (74 orbital, 15 surface) lists missions; finished installations (581) and Horizons hubs (146) are not
    /// dockable (services flightController/stationOperations "unavailable"). POLICY: the megaship hub lists a board (<see cref="ShipServices"/>) but is
    /// excluded too, because it jumps out once the port is operational and a delivery to it would become impossible; the construction site is temporary.
    /// A finished Odyssey settlement stays a destination like every other on-foot settlement (dockable; the settlement mission families target it).
    /// </summary>
    public static bool NoMissionBoard(ColonyDepotSite site)=>site.Facility is not {Kind:ColonyFacilityKind.OdysseySettlement};

    // ---- secondary constructions (docs/COLONISATION-SECONDARY-TEST-MATRIX.md) ------------------------------------------------------------------------

    /// <summary>Pack types of a surface construction depot and of finished secondary facilities (the document entry is <see cref="Entry"/>'s, not the builder's).</summary>
    public const string PlanetaryType="Planetary Construction Depot",InstallationType="Installation",SettlementType="Odyssey Settlement";
    /// <summary>Pack type of a finished Horizons settlement. POLICY: a surface type (EconomyMarket.IsSurface) that is NOT "settlement": the builder and the
    /// mission code read "settlement" as an Odyssey onFootSettlement (dockable, on-foot targets), which a Horizons hub is not; the document entry is
    /// <see cref="Entry"/>'s own gameplayPOI either way.</summary>
    public const string HorizonsType="Surface Installation";
    /// <summary>The docking core every captured colony settlement lists (115 of 115); the rest of its services: <see cref="ColonySettlementProfile"/>.</summary>
    public static readonly string[] SettlementServices=["Dock","Autodock","Market","Contacts","Refuel","Repair","Restock","Station Menu"];

    /// <summary>EVIDENCE: gameplay of every captured finished installation by colonisationTemplate (25 templates, 518 entries, one value each; plus
    /// Installation_Pirate_Base_001, captured finished as Installation_PirateBase_001 on 2026-11-17 in 2 systems, the gameplay the catalogue's icon_symbol
    /// had predicted). A template outside the table has no captured finished form and is never offered (nothing is invented).</summary>
    private static readonly Dictionary<string,string> InstallationGameplay=new(StringComparer.Ordinal)
    {
        ["Installation_Bar_001"]="Installation_Bar_001",["Installation_Bar_002"]="Installation_Bar_002",
        ["Installation_Communication_Station_001"]="Installation_CommunicationStation_001",["Installation_Communication_Station_002"]="Installation_CommunicationStation_002",
        ["Installation_Communication_Station_003"]="Installation_CommunicationStation_003",["Installation_Government_001"]="Installation_Government_001",
        ["Installation_Medical_001"]="Installation_Medical_001",["Installation_Medical_002"]="Installation_Medical_002",
        ["Installation_Military_001"]="Installation_Military_001",["Installation_Military_002"]="Installation_Military_002",
        ["Installation_Mining_Outpost_001"]="Installation_MiningOutpost_001",["Installation_Mining_Outpost_002"]="Installation_Industrial_001",
        ["Installation_Pirate_Base_001"]="Installation_PirateBase_001",
        ["Installation_Pirate_Base_002"]="Installation_PirateBase_002",["Installation_Relay_Station_001"]="Installation_RelayStation_001",
        ["Installation_Relay_Station_002"]="Installation_RelayStation_002",["Installation_Research_Station_002"]="Installation_ResearchStation_002",
        ["Installation_Research_Station_003"]="Installation_ResearchStation_003",["Installation_Research_Station_004"]="Installation_ResearchStation_004",
        ["Installation_Satellite_001"]="Installation_Satelite_001",["Installation_Satellite_002"]="Installation_SensorArray_002",
        ["Installation_Satellite_003"]="Installation_SensorArray_004",["Installation_Security_Station_001"]="Installation_SecurityStation_001",
        ["Installation_Security_Station_002"]="Installation_SecurityStation_002",["Installation_Security_Station_004"]="Installation_SensorArray_003",
        ["Installation_Space_Farm_001"]="Installation_SpaceFarm_001",
    };
    /// <summary>
    /// CATALOGUE (client library, never captured finished, never native-tested; gap G7): the five installation templates without a captured finished entry
    /// (a sixth, Installation_Pirate_Base_001, has been captured finished since 2026-11-17 and moved to the captured table: the icon had predicted it).
    /// Source: the staged official catalogue's <c>icon_symbol</c> ("ColonisationLayoutImages_&lt;level&gt;"), and the named level exists in client 334925
    /// (client-reference/334925, views/development/installation-finished-form-candidates.csv). The predictor was checked against the 25 captured rows
    /// above: icon_symbol names the captured gameplay for 24 of 25, including the three non-obvious SensorArray rows; the 25th differs only in spelling
    /// (icon Installation_Satellite_001, captured and level Installation_Satelite_001). Security Station 3 rests on the same icon evidence (SensorArray_001,
    /// the one SensorArray layout no captured template uses), not only on elimination.
    /// </summary>
    private static readonly Dictionary<string,string> CatalogueInstallationGameplay=new(StringComparer.Ordinal)
    {
        ["Installation_Research_Station_001"]="Installation_ResearchStation_001",
        ["Installation_Security_Station_003"]="Installation_SensorArray_001",["Installation_Tourist_001"]="Installation_Tourist_001",
        ["Installation_Tourist_002"]="Installation_Tourist_002",["Installation_Tourist_003"]="Installation_Tourist_003",
    };
    /// <summary>
    /// The finished level and dbname of the 13 Horizons settlement templates (gap G6; docs/COLONISATION-SECONDARY-TEST-MATRIX.md 4.6). Nothing is native-tested.
    /// <para>Level: the staged official catalogue's icon_symbol (13 of 13) and hologram stem (12 of 13) name it, and the level resource exists in client 334925
    /// (client-reference/334925, views/development/horizons-finished-form-candidates.csv). EVIDENCE (146 captured colony entries of 5 templates,
    /// private captures to 2026-11-17): officially a finished hub is served as one of several numbered variants of its family (Refinery M: 001, 002, 003;
    /// Scientific L: 002, 003 only; Exploration L: 001, 003; Industrial L: 001, 002; Civilian M: 001, 002), and the variant rule is UNKNOWN. POLICY: the
    /// catalogue's level, i.e. the blueprint the construction site showed, so the in-place swap shows the structure that was being built. Captured = this
    /// template was captured finished with exactly this level (4 templates); Catalogue = the level is known from the client library only.</para>
    /// <para>dbname: EVIDENCE one value per captured template (M: Settlement_Large_Medium, 2 of 2; L: Settlement_Large, 2 of 3; Scientific L:
    /// Settlement_Huge). INFERRED for the 8 uncaptured: M Settlement_Large_Medium, L Settlement_Large, S Settlement_Small (the dbname of a captured
    /// non-colony Settlement_Small_Civilian site; no colony S hub captured).</para>
    /// <para>Industrial_M_003: the catalogue's hologram is "Horizon_Settlement_Industrial_L_001_Blueprint", a resource the client does not have; its
    /// icon_symbol and the client's level and blueprint name Settlement_Medium_Industrial_003. The catalogue is the official document staged and served
    /// verbatim, so its hologram is left as officially served; only the finished level is ours.</para>
    /// </summary>
    private static readonly Dictionary<string,(string Level,string DbName,ColonyFormEvidence Evidence)> HorizonsGameplay=new(StringComparer.Ordinal)
    {
        ["Horizon_Settlement_Civilian_M_001"]=("Settlement_Medium_Civilian_001",HorizonsMedium,ColonyFormEvidence.Captured),
        ["Horizon_Settlement_Exploration_L_001"]=("Settlement_Large_Exploration_001",HorizonsLarge,ColonyFormEvidence.Captured),
        ["Horizon_Settlement_Industrial_L_001"]=("Settlement_Large_Industrial_001",HorizonsLarge,ColonyFormEvidence.Captured),
        ["Horizon_Settlement_Refinery_M_001"]=("Settlement_Medium_Refinery_001",HorizonsMedium,ColonyFormEvidence.Captured),
        // Captured finished as Settlement_Large_Scientific_002/003 with dbname Settlement_Huge; the catalogue's level 001 is served (POLICY above).
        ["Horizon_Settlement_Scientific_L_001"]=("Settlement_Large_Scientific_001","Settlement_Huge",ColonyFormEvidence.Catalogue),
        ["Horizon_Settlement_Extraction_L_001"]=("Settlement_Large_Extraction_001",HorizonsLarge,ColonyFormEvidence.Catalogue),
        ["Horizon_Settlement_Military_L_001"]=("Settlement_Large_Military_001",HorizonsLarge,ColonyFormEvidence.Catalogue),
        ["Horizon_Settlement_Military_M_001"]=("Settlement_Medium_Military_001",HorizonsMedium,ColonyFormEvidence.Catalogue),
        ["Horizon_Settlement_Scientific_M_001"]=("Settlement_Medium_Scientific_001",HorizonsMedium,ColonyFormEvidence.Catalogue),
        ["Horizon_Settlement_Industrial_M_002"]=("Settlement_Medium_Industrial_002",HorizonsMedium,ColonyFormEvidence.Catalogue),
        ["Horizon_Settlement_Industrial_M_003"]=("Settlement_Medium_Industrial_003",HorizonsMedium,ColonyFormEvidence.Catalogue),
        ["Horizon_Settlement_Outpost_S_001"]=("Settlement_Small_Outpost_001",HorizonsSmall,ColonyFormEvidence.Catalogue),
        ["Horizon_Settlement_High_Tech_S_001"]=("Settlement_Small_HighTech_001",HorizonsSmall,ColonyFormEvidence.Catalogue),
    };
    private const string HorizonsSmall="Settlement_Small",HorizonsMedium="Settlement_Large_Medium",HorizonsLarge="Settlement_Large";
    private static readonly global::System.Text.RegularExpressions.Regex SettlementTemplate=new(@"^Settlement_(Agriculture|Extraction|Industrial|Military|Research_Bio|Tourism)_([SML])_0(\d\d)$",
        global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The finished shape of a secondary template, or null when the host cannot serve it (dockable orbital stations, planetary ports, anything outside the
    /// tables). Installations: 26 captured rows and 5 catalogue rows; Horizons settlements: <see cref="HorizonsGameplay"/> (their own gameplayPOI shape, never
    /// the Odyssey one). EVIDENCE: Odyssey settlements by rule, 19 of 19 captured templates:
    /// "Settlement_&lt;Family&gt;_&lt;S|M|L&gt;_0nn" is decoration "Human_&lt;Tiny|Small|Medium&gt;_&lt;Family&gt;_nn" (Agriculture reads Agricultural), gameplay
    /// decoration + "_Gameplay", dbname "Watson_&lt;Family&gt;_&lt;T|S|M&gt;_nn"; pads by size (captured hasLandingPads: Tiny small only, Small small and
    /// medium or all three, Medium all three; the smaller Small form is used).
    /// </summary>
    public static ColonyFacilityShape? FacilityShape(string template,bool planetary)
    {
        if(!planetary)
            return InstallationGameplay.TryGetValue(template,out var gameplay)?new(ColonyFacilityKind.Installation,gameplay,"","",(0,0,0))
                :CatalogueInstallationGameplay.TryGetValue(template,out gameplay)?new(ColonyFacilityKind.Installation,gameplay,"","",(0,0,0)){Evidence=ColonyFormEvidence.Catalogue}
                :null;
        if(HorizonsGameplay.TryGetValue(template,out var hub))
            return new(ColonyFacilityKind.HorizonsSettlement,hub.Level,"",hub.DbName,(0,0,0)){Evidence=hub.Evidence};
        if(SettlementTemplate.Match(template) is not {Success:true} match)return null;
        var family=match.Groups[1].Value=="Agriculture"?"Agricultural":match.Groups[1].Value;
        var (size,letter,pads)=match.Groups[2].Value switch{"S"=>("Tiny","T",(0,0,1)),"M"=>("Small","S",(0,1,1)),_=>("Medium","M",(1,1,1))};
        var decoration="Human_"+size+"_"+family+"_"+match.Groups[3].Value;
        return new(ColonyFacilityKind.OdysseySettlement,decoration+"_Gameplay",decoration,"Watson_"+family+"_"+letter+"_"+match.Groups[3].Value,pads){Evidence=ColonyFormEvidence.Rule};
    }

    /// <summary>EVIDENCE (15 captured planetaryConstructionDepot entries): the surface depot's gameplay and dbname by the template's size: Large for an L
    /// settlement and for planetary ports, Medium for an M settlement. INFERRED: an S settlement takes the Medium depot (none captured); every Horizons hub
    /// takes the Large depot (no Horizons depot captured; their bills, 9,919-9,924 t, exceed every Odyssey L settlement's, and their dbnames are large).</summary>
    public static (string Gameplay,string DbName) PlanetDepot(string template)
        =>SettlementTemplate.Match(template) is {Success:true} match&&match.Groups[2].Value!="L"?("Colonisation_Medium_PlanetDepot_01","Col_Depot_Medium_01")
            :("Colonisation_Large_PlanetDepot_01","Col_Depot_Large_01");

    /// <summary>
    /// A finished secondary facility's document entry, the captured member order (docs/COLONISATION-SECONDARY-TEST-MATRIX.md 4.3 and 4.4). Installation: the
    /// 581 captured gameplayPOI installations (services "unavailable", economies {}, missions {}, activity_type {}, scriptStartDistance 8000, no pads,
    /// tithe or licensing). Settlement: the 268 captured colony onFootSettlement entries (bodyrot 1, scenarioCSMState Online, safeDropDistance 3000,
    /// scriptStartDistance 1000, movePlayerOnLogin 0, licensing horizons and odyssey 1, arrival suppressInActiveIsland true). The instance is the newer
    /// captured form with the system key (63 gameplayPOI and every settlement entry), which a fallback-key system needs.
    /// The entry sits in the polity of its owner, the colony's controlling faction (<see cref="ColonyDepotSite.Owner"/>). A settlement's economies,
    /// services, activity, difficulty and tags: <see cref="ColonySettlementProfile"/> (phase (d)); missions {target: true} (115 of 115 captured).
    /// </summary>
    private static JsonObject FacilityEntry(JsonObject built,ColonyDepotSite site,ColonyFacilityShape shape,ulong address,string systemName)
    {
        if(shape.Horizons)return HorizonsEntry(built,site,shape,address,systemName);
        var settlement=shape.Settlement;
        var services=settlement?ColonySettlementProfile.DocumentServices(site):new JsonObject{["flightController"]="unavailable",["stationOperations"]="unavailable"};
        // A settlement's imported/exported are the builder's (its market rows); an installation lists none (EVIDENCE 4.3).
        JsonNode Traded(string member)=>settlement&&built[member] is JsonObject rows?rows.DeepClone():new JsonObject();
        (string Difficulty,string Tag)? difficulty=settlement?ColonySettlementProfile.Difficulty(site.MarketId):null;
        var market=new JsonObject
        {
            ["id"]=site.MarketId,["name"]=site.Name,["outpostType"]=settlement?"starport":"",["poiType"]=settlement?"onFootSettlement":"gameplayPOI",["colonisationTemplate"]=site.Template,
            ["imported"]=Traded("imported"),["exported"]=Traded("exported"),["services"]=services,["livery_modules"]=new JsonObject{["stationlivery"]=null},
            ["economies"]=settlement?ColonySettlementProfile.DocumentEconomies(site):new JsonObject(),
            ["market_state"]="",["bgs_state"]="none",["next_bgs_state"]="none",["links"]=new JsonObject(),
            ["missions"]=settlement?new JsonObject{["target"]=true}:new JsonObject(),["activity_type"]=settlement?ColonySettlementProfile.Activity(site):new JsonObject(),
            ["customizationStates"]=new JsonObject(),["bodysiteId"]=site.SiteId,["bodyrot"]=settlement?1:0,["bodyrotInSpace"]=0,["hidden"]=0,["station"]="",["gameplay"]=shape.Gameplay,
            ["interiorGameplay"]="",["decoration"]=shape.Decoration,["cruiseDecoration"]="",["extraDecoration"]="",["levels"]=new JsonObject(),
            ["bodysiteprototype"]=settlement?"OnFootSettlementBodySite":"InstallationBodySite",["fssSignalType"]="Body_Human_Generic",["overrides"]="",["scenarioCSMName"]="",
            ["scenarioCSMState"]=settlement?"Online":"",["dbname"]=shape.DbName,["dust"]="",["difficulty"]=difficulty?.Difficulty??"",["audioLayer"]="",["audioMessage"]="",
            ["audioStart"]=null,["audioInterval"]=null,["audioRepeatCount"]=null,["flatteningTextureOverride"]="",["flatteningTextureWidth"]=null,["flatteningTextureHeight"]=null,
            ["encounters"]=new JsonObject(),["movePlayerOnLogin"]=settlement?0:1,["safeDropDistance"]=settlement?3000:10000,
            ["distFromSystem"]=built["distFromSystem"]?.DeepClone()??Math.Round(site.DistanceLs,6),["scriptName"]=settlement?"Generate_Encounters":"Installation_Standard",
            ["scriptStartDistance"]=settlement?1000:8000,["scriptParameters"]=new JsonObject(),
            ["tags"]=difficulty is {} tier?new JsonObject{["0"]=tier.Tag}:new JsonObject(),["generated"]=true,["activeInstance"]=0,
        };
        var arrival=new JsonObject{["instance_id"]=0,["starsystem_id"]=address,["systemAddress"]=address,["bodyAddr"]=site.BodyAddress!=0?site.BodyAddress:address,
            ["posX"]=site.Position[0],["posY"]=site.Position[1],["posZ"]=site.Position[2],["rotX"]=site.Rotation[0],["rotY"]=site.Rotation[1],["rotZ"]=site.Rotation[2],
            ["timestamp"]=site.Created,["state"]="success",["systemKey"]=site.SystemKey,["suppressInActiveIsland"]=settlement,["alwaysVisible"]=false};
        market["instances"]=new JsonObject{["0"]=new JsonObject{["systemAddress"]=address,["body_site_id"]=site.SiteId,["instance_id"]=0,["arrival"]=arrival}};
        market["departureTime"]=null;
        if(settlement)
        {
            market["hasLandingPads"]=new JsonObject{["small"]=shape.Pads.Small>0?1:0,["medium"]=shape.Pads.Medium>0?1:0,["large"]=shape.Pads.Large>0?1:0};
            market["licensing"]=new JsonObject{["horizons"]=1,["odyssey"]=1};
        }
        market["colonisationLinks"]=new JsonObject{["primary"]=new JsonObject(),["secondary"]=new JsonObject()};
        market["bodyName"]=systemName;
        return market;
    }

    /// <summary>
    /// A finished Horizons settlement ("hub") entry. EVIDENCE: the 146 captured colony entries of 5 Horizon_Settlement_* templates (private captures to
    /// 2026-11-17), all in a polity's markets, member order as <see cref="FacilityEntry"/>: poiType gameplayPOI, outpostType "starport", services
    /// flightController and stationOperations "unavailable" (not dockable), missions {}, activity_type {}, bodyrot 1, station "", decoration "",
    /// bodysiteprototype BodySite, scenarioCSMName and scenarioCSMState "", dust "", movePlayerOnLogin 1, scriptName "", scriptStartDistance null, tags {},
    /// generated true, the newer instance form with the system key, arrival suppressInActiveIsland true and alwaysVisible false, no hasLandingPads, no
    /// licensing, colonisationLinks {primary:{}, secondary:{}}. Values that vary officially and are POLICY here: economies (captured: the family's economy,
    /// e.g. Refinery 1.4, by body; here Colony, as the finished Odyssey settlement, gap G3), difficulty (captured low, medium or high by system; here low),
    /// safeDropDistance (captured 3000 or 10000; here 3000, the only value of 2 of the 5 templates).
    /// </summary>
    private static JsonObject HorizonsEntry(JsonObject built,ColonyDepotSite site,ColonyFacilityShape shape,ulong address,string systemName)
    {
        var market=new JsonObject
        {
            ["id"]=site.MarketId,["name"]=site.Name,["outpostType"]="starport",["poiType"]="gameplayPOI",["colonisationTemplate"]=site.Template,
            ["imported"]=new JsonObject(),["exported"]=new JsonObject(),
            ["services"]=new JsonObject{["flightController"]="unavailable",["stationOperations"]="unavailable"},
            ["livery_modules"]=new JsonObject{["stationlivery"]=null},["economies"]=new JsonObject{["107"]=new JsonObject{["name"]="Colony",["proportion"]=1}},
            ["market_state"]="",["bgs_state"]="none",["next_bgs_state"]="none",["links"]=new JsonObject(),["missions"]=new JsonObject(),["activity_type"]=new JsonObject(),
            ["customizationStates"]=new JsonObject(),["bodysiteId"]=site.SiteId,["bodyrot"]=1,["bodyrotInSpace"]=0,["hidden"]=0,["station"]="",["gameplay"]=shape.Gameplay,
            ["interiorGameplay"]="",["decoration"]="",["cruiseDecoration"]="",["extraDecoration"]="",["levels"]=new JsonObject(),
            ["bodysiteprototype"]="BodySite",["fssSignalType"]="Body_Human_Generic",["overrides"]="",["scenarioCSMName"]="",["scenarioCSMState"]="",
            ["dbname"]=shape.DbName,["dust"]="",["difficulty"]="$PLANET_security_status_low;",["audioLayer"]="",["audioMessage"]="",
            ["audioStart"]=null,["audioInterval"]=null,["audioRepeatCount"]=null,["flatteningTextureOverride"]="",["flatteningTextureWidth"]=null,["flatteningTextureHeight"]=null,
            ["encounters"]=new JsonObject(),["movePlayerOnLogin"]=1,["safeDropDistance"]=3000,
            ["distFromSystem"]=built["distFromSystem"]?.DeepClone()??Math.Round(site.DistanceLs,6),["scriptName"]="",["scriptStartDistance"]=null,
            ["scriptParameters"]=new JsonObject(),["tags"]=new JsonObject(),["generated"]=true,["activeInstance"]=0,
        };
        var arrival=new JsonObject{["instance_id"]=0,["starsystem_id"]=address,["systemAddress"]=address,["bodyAddr"]=site.BodyAddress!=0?site.BodyAddress:address,
            ["posX"]=site.Position[0],["posY"]=site.Position[1],["posZ"]=site.Position[2],["rotX"]=site.Rotation[0],["rotY"]=site.Rotation[1],["rotZ"]=site.Rotation[2],
            ["timestamp"]=site.Created,["state"]="success",["systemKey"]=site.SystemKey,["suppressInActiveIsland"]=true,["alwaysVisible"]=false};
        market["instances"]=new JsonObject{["0"]=new JsonObject{["systemAddress"]=address,["body_site_id"]=site.SiteId,["instance_id"]=0,["arrival"]=arrival}};
        market["departureTime"]=null;
        market["colonisationLinks"]=new JsonObject{["primary"]=new JsonObject(),["secondary"]=new JsonObject()};
        market["bodyName"]=systemName;
        return market;
    }
    /// <summary>The megaship's pack-style services: the depot's plus the four the captured ship's document lists (missions, engineer = Workshop, facilitator =
    /// Interstellar Factors, searchrescue), so the server's own service checks (remote workshop, factors) agree with what the client is shown.</summary>
    public static readonly string[] ShipServices=[..Services,"Missions","Workshop","Interstellar Factors Contact","Search and Rescue"];
    /// <summary>POLICY: the construction site's services: the depot's without Construction Services (its build is the finished hub's, nothing is
    /// delivered here).</summary>
    public static readonly string[] SiteServices=[..Services.Where(service=>service!="Construction Services")];

    /// <summary>
    /// The captured member order and values of a space construction depot entry, with this hub's identity and pose; for a megaship hub
    /// (<see cref="ColonyDepotSite.Megaship"/>) the captured colonisation megaship's values in the same member order (EVIDENCE: the 8 documents after the beacon,
    /// capture full-20261113-212536; MEGASHIP-SPEC 2.1): poiType colonisationmegaship, station MS_DockableCoreBTwinHull, gameplay "", MegaShipBodySite,
    /// movePlayerOnLogin 0, scriptName "", the four extra services, alwaysVisible true and the arrival stamp <see cref="ShipArrivalSeconds"/> after the beacon.
    /// </summary>
    /// <summary>
    /// Whether a colony site is served where the client can render it: <see cref="Entry"/> writes it with its own bodysiteId on its own body
    /// (a colony settlement is placed by the colonisation data, never through the galaxy placement merge, so NativeSystemPoi.Renderable does
    /// not know it). Not served renderably: no bodysiteId, or no body (the arrival would fall back to the system address, body 0: the star),
    /// or no finite point.
    /// </summary>
    public static bool SurfaceRenderable(ColonyDepotSite site)=>site.SiteId!=0&&site.BodyAddress!=0&&(site.BodyAddress>>55)!=0
        &&site.Position is {Length:3} position&&position.All(double.IsFinite);
    internal static JsonObject Entry(JsonObject built,ColonyDepotSite site,ulong address,string systemName)
    {
        if(site.Facility is {} shape)return FacilityEntry(built,site,shape,address,systemName);
        var ship=site.Megaship;var surface=site.Planetary&&!ship;
        var (surfaceGameplay,surfaceDb)=PlanetDepot(site.Template);
        // EVIDENCE: the megaship's services in captured order (missions after colonisationcontribution; engineer, facilitator, searchrescue last).
        var services=new JsonObject{["dock"]="ok",["contacts"]="ok",["commodities"]="ok",["refuel"]="ok",["repair"]="ok",["rearm"]="ok",["autodock"]="ok",
            ["stationmenu"]="ok"};
        // The construction site takes no deliveries (POLICY): no contribution screen and no colonisation registration.
        if(!site.ConstructionSite)services["colonisationcontribution"]="ok";
        if(ship)services["missions"]="ok";
        if(!site.ConstructionSite)services["registeringcolonisation"]="faction";
        if(ship){services["engineer"]="ok";services["facilitator"]="ok";services["searchrescue"]="ok";}
        var market=new JsonObject
        {
            ["id"]=site.MarketId,["name"]=site.Name,["outpostType"]="starport",["poiType"]=ship?"colonisationmegaship":surface?"planetaryConstructionDepot":"spaceConstructionDepot",["colonisationTemplate"]=site.Template,
            ["imported"]=new JsonObject(),["exported"]=new JsonObject(),
            ["services"]=services,
            ["livery_modules"]=new JsonObject{["stationlivery"]=null},
            ["economies"]=new JsonObject{["107"]=new JsonObject{["name"]="Colony",["proportion"]=1}},
            ["market_state"]="",["bgs_state"]="none",["next_bgs_state"]="none",["links"]=new JsonObject(),["missions"]=new JsonObject{["target"]=false},
            ["activity_type"]=new JsonObject{["0"]="Trader"},["customizationStates"]=new JsonObject(),
            ["bodysiteId"]=site.SiteId,["bodyrot"]=surface?1:0,["bodyrotInSpace"]=0,["hidden"]=0,["station"]=ship?"MS_DockableCoreBTwinHull":"",
            ["gameplay"]=ship?"":surface?surfaceGameplay:"Colonisation_OrbitalDepot_01",
        };
        foreach(var member in new[]{"interiorGameplay","decoration","cruiseDecoration","extraDecoration"})market[member]="";
        market["levels"]=new JsonObject();market["bodysiteprototype"]=ship?"MegaShipBodySite":"InstallationBodySite";market["fssSignalType"]="Body_Human_Generic";
        foreach(var member in new[]{"overrides","scenarioCSMName","scenarioCSMState","dbname","dust","difficulty","audioLayer","audioMessage"})market[member]="";
        // EVIDENCE (15 captured planetaryConstructionDepot entries): scenarioCSMName Installation_Standard, dbname Col_Depot_<size>_01, bodyrot 1, licensing
        // horizons 1 (6 of 15; a surface site needs Horizons) and the arrival flag suppressInActiveIsland true; every other member as the orbital depot.
        if(surface){market["scenarioCSMName"]="Installation_Standard";market["dbname"]=surfaceDb;}
        market["audioStart"]=null;market["audioInterval"]=null;market["audioRepeatCount"]=null;market["flatteningTextureOverride"]="";
        market["flatteningTextureWidth"]=null;market["flatteningTextureHeight"]=null;market["encounters"]=new JsonObject();market["movePlayerOnLogin"]=ship?0:1;
        market["safeDropDistance"]=10000;market["distFromSystem"]=built["distFromSystem"]?.DeepClone()??Math.Round(site.DistanceLs,6);
        market["scriptName"]=ship?"":"Installation_Standard";market["scriptStartDistance"]=1000;market["scriptParameters"]=new JsonObject();market["tags"]=new JsonObject();
        market["generated"]=true;market["activeInstance"]=0;
        var arrival=new JsonObject{["instance_id"]=0,["starsystem_id"]=address,["systemAddress"]=address,["bodyAddr"]=site.BodyAddress!=0?site.BodyAddress:address,
            ["posX"]=site.Position[0],["posY"]=site.Position[1],["posZ"]=site.Position[2],["rotX"]=site.Rotation[0],["rotY"]=site.Rotation[1],["rotZ"]=site.Rotation[2],
            ["timestamp"]=ship?site.Created+site.FlightSeconds:site.Created,["state"]="success",["systemKey"]=site.SystemKey,["suppressInActiveIsland"]=surface,["alwaysVisible"]=ship};
        var instance=new JsonObject{["systemAddress"]=address,["body_site_id"]=site.SiteId,["instance_id"]=0,["arrival"]=arrival};
        market["instances"]=new JsonObject{["0"]=instance};
        // The megaship's jump-out (docs/COLONISATION-PUBLISH-CRASH.md), the carrier departure shape: the active instance's departure record (the client's
        // in-world record +0xA8 timestamp / +0x154 state, reader 0x3466FC0) and departureTime, the planned location. EVIDENCE (client 334925): the
        // docking controller (0x2C84660 -> 0x2CB5FC0) reads this record on every docking request; a live station whose record vanished crashed it.
        if(site.Departure is {} departure)
        {
            instance["departure"]=StarsystemContent.DepartureRecord(departure,departure.State);
            market["departureTime"]=new JsonObject{["systemAddress"]=departure.System,["body_site_id"]=site.SiteId,["instance_id"]=departure.Instance,
                ["arrival"]=StarsystemContent.DepartureRecord(departure,departure.PlannedState)};
        }
        else market["departureTime"]=null;
        market["facilitatorTithe"]=0.25;
        market["hasLandingPads"]=new JsonObject{["small"]=1,["medium"]=1,["large"]=1};
        market["licensing"]=new JsonObject{["horizons"]=surface?1:0,["odyssey"]=0};
        market["colonisationLinks"]=new JsonObject();
        market["bodyName"]=systemName;
        return market;
    }

    // ---- the colonisation megaship and its beacon object (MEGASHIP-SPEC items 11-12) -----------------------------------------------------------------

    /// <summary>EVIDENCE: the colonisation ship's arrival stamp lies 210 s after the beacon (capture full-20261113-212536: the ship's arrival.timestamp, and the
    /// claimed digest's colonisation_megaship_arrival); the client shows it as a 3-minute countdown. One value for the document and the digest/push rows.</summary>
    public const long ShipArrivalSeconds=210;
    /// <summary>EVIDENCE: the beacon object's arrival stamp lies 5 s after the beacon (one sample, 205 s before the ship's).</summary>
    public const long BeaconArrivalSeconds=5;
    /// <summary>EVIDENCE: the megaship's panel name is this localisation key, a space, then a generated ship name.</summary>
    public const string ShipNamePrefix="$EXT_PANEL_ColonisationShip; ",BeaconName="$EXT_PANEL_ColonisationBeacon_Site;";
    /// <summary>
    /// POLICY (LIVE-TEST): the ship's distance from the beacon object, radially outward in the same body frame. Officially the beacon sits at the claim's address
    /// (the star or a star-frame body, 0.2-5.1 Gm) and the ship about 32 Mm from the first-station planet; ours keeps both in the one live-proven hub frame (the
    /// NPC-carrier visitor pose) and parts them so the ship never appears on a commander who drops at the beacon (beacon safe drop 5 km, ship 10 km).
    /// </summary>
    public const double ShipOffsetMetres=25_000;
    private static readonly string[] ShipFirst=["Aldane","Brask","Corvel","Dunmore","Eskel","Faron","Garrow","Halden","Iverne","Jorund","Kestral","Lorne","Maravel","Norrin",
        "Orsk","Pellam"];
    private static readonly string[] ShipSecond=["Venture","Promise","Resolve","Passage","Crossing","Horizon","Bounty","Pioneer"];

    /// <summary>POLICY: the megaship's served name, "$EXT_PANEL_ColonisationShip; " + a synthetic two-word name picked by the hub's market id (never a real ship's
    /// name; the official generator is unknown, one captured sample).</summary>
    public static string ShipName(ulong marketId)
    {
        var mix=BodySiteFields.Mix(marketId^0x434F_4C53_4849_5021UL);
        return ShipNamePrefix+ShipFirst[(int)(mix%(ulong)ShipFirst.Length)]+" "+ShipSecond[(int)(mix/(ulong)ShipFirst.Length%(ulong)ShipSecond.Length)];
    }

    /// <summary>The ship's position: the hub's planned position moved <see cref="ShipOffsetMetres"/> away from the frame body (so never towards it).</summary>
    public static double[] ShipPosition(double[] beacon)=>Outward(beacon,ShipOffsetMetres);

    /// <summary>
    /// POLICY (owner, 2026-11-16): the construction site's distance from the beacon object, radially outward in the same frame: 10 km short of the
    /// megaship (beyond the beacon's 5 km safe drop, inside the site's own 10 km safe drop of the ship), so it appears next to the megaship.
    /// </summary>
    public const double SiteOffsetMetres=15_000;
    /// <summary>The construction site's position (<see cref="SiteOffsetMetres"/> outward from the beacon object, the megaship's ray).</summary>
    public static double[] SitePosition(double[] beacon)=>Outward(beacon,SiteOffsetMetres);

    /// <summary>POLICY (LIVE-TEST): the n-th secondary orbital construction at the port's body: the hub's ray, 150 km further out per construction.</summary>
    public const double FacilityOffsetMetres=150_000;
    public static double[] FacilityPosition(double[] beacon,int ordinal)=>Outward(beacon,FacilityOffsetMetres*ordinal);
    /// <summary>POLICY (LIVE-TEST): a finished orbital facility stands this far beyond its construction depot on the depot's ray from the frame body (outside
    /// the depot's 10 km safe drop), so it can appear while the depot is still there.</summary>
    public const double BuiltOffsetMetres=20_000;
    public static double[] BuiltPosition(double[] depot)=>Outward(depot,BuiltOffsetMetres);

    private static double[] Outward(double[] beacon,double offset)
    {
        var length=Math.Sqrt(beacon.Sum(v=>v*v));
        if(!(length>1))return [Math.Round(beacon[0]+offset,5),beacon[1],beacon[2]];
        var scale=(length+offset)/length;
        return beacon.Select(v=>Math.Round(v*scale,5)).ToArray();
    }

    /// <summary>
    /// A served station name for people (terminal names; the navigator has its own translated TerminalApi.NavDisplayName): the megaship's panel key
    /// becomes words ("$EXT_PANEL_ColonisationShip; Halden Horizon" -> "Colonisation ship Halden Horizon"); any other leading "$...;" localisation key is
    /// dropped; other names unchanged.
    /// </summary>
    public static string DisplayName(string? name)
    {
        if(string.IsNullOrEmpty(name))return name??"";
        if(name.StartsWith(ShipNamePrefix,StringComparison.Ordinal)&&name.Length>ShipNamePrefix.Length)return "Colonisation ship "+name[ShipNamePrefix.Length..].Trim();
        if(name.StartsWith("$EXT_PANEL_ColonisationBeacon",StringComparison.Ordinal))return "Colonisation beacon";
        if(name[0]=='$'&&name.IndexOf(';') is var end and >0)
        {
            var rest=name[(end+1)..].Trim();
            return rest.Length>0?rest:name;
        }
        return name;
    }

    /// <summary>The beacon object's site id: the host's synthetic site id space, from an input no market id has (market ids are below 2^32), never the hub's.</summary>
    public static ulong BeaconSiteId(ulong marketId,ulong hubSiteId)
    {
        var id=(ulong)BodySiteFields.SyntheticSiteId(marketId|(1UL<<40));
        return id!=hubSiteId?id:id^1;
    }

    /// <summary>
    /// The beacon object as an <c>unownedSettlements</c> entry. EVIDENCE (capture full-20261113-212536, 8 documents after the beacon; MEGASHIP-SPEC 2.2): the
    /// captured member order and values (gameplay Colonisation_NavBeacon_01, BodySite, station "", movePlayerOnLogin 0, safeDropDistance 5000,
    /// distFromSystem 1, scriptStartDistance null, generated false, activity_type {}, the beacon panel name, departureTime null) and one instance at the claim's
    /// beacon address, arrival <see cref="BeaconArrivalSeconds"/> after the beacon, suppressInActiveIsland and alwaysVisible true.
    /// </summary>
    internal static JsonObject BeaconEntry(ColonyDepotSite hub,ColonyBeaconSite beacon,ulong address)
    {
        var entry=new JsonObject{["bodysiteId"]=beacon.SiteId,["bodyrot"]=0,["bodyrotInSpace"]=0,["hidden"]=0,["station"]="",["gameplay"]="Colonisation_NavBeacon_01"};
        foreach(var member in new[]{"interiorGameplay","decoration","cruiseDecoration","extraDecoration"})entry[member]="";
        entry["levels"]=new JsonObject();entry["bodysiteprototype"]="BodySite";entry["fssSignalType"]="Body_Human_Generic";
        foreach(var member in new[]{"overrides","scenarioCSMName","scenarioCSMState","dbname","dust","difficulty","audioLayer","audioMessage"})entry[member]="";
        entry["audioStart"]=null;entry["audioInterval"]=null;entry["audioRepeatCount"]=null;entry["flatteningTextureOverride"]="";
        entry["flatteningTextureWidth"]=null;entry["flatteningTextureHeight"]=null;entry["encounters"]=new JsonObject();entry["movePlayerOnLogin"]=0;
        entry["safeDropDistance"]=5000;entry["distFromSystem"]=1;entry["scriptName"]="";entry["scriptStartDistance"]=null;entry["scriptParameters"]=new JsonObject();
        entry["tags"]=new JsonObject();entry["generated"]=false;entry["activity_type"]=new JsonObject();entry["activeInstance"]=0;
        var arrival=new JsonObject{["instance_id"]=0,["starsystem_id"]=address,["systemAddress"]=address,["bodyAddr"]=hub.BodyAddress!=0?hub.BodyAddress:address,
            ["posX"]=beacon.Position[0],["posY"]=beacon.Position[1],["posZ"]=beacon.Position[2],["rotX"]=0,["rotY"]=0,["rotZ"]=0,
            ["timestamp"]=hub.Created+BeaconArrivalSeconds,["state"]="success",["systemKey"]=hub.SystemKey,["suppressInActiveIsland"]=true,["alwaysVisible"]=true};
        entry["instances"]=new JsonObject{["0"]=new JsonObject{["systemAddress"]=address,["body_site_id"]=beacon.SiteId,["instance_id"]=0,["arrival"]=arrival}};
        entry["name"]=BeaconName;entry["departureTime"]=null;
        return entry;
    }

    // ---- slice 2: the primary port ---------------------------------------------------------------------------------------------------------------

    /// <summary>Catalogue primary template → pack market type, RPC67 StationType and Prototype, subtype and customisations (the existing generator's shapes,
    /// POSTGEN-OVERRIDES.md; EVIDENCE for the template names: colonisationTemplate of the 43 captured primary ports). An unknown template maps to the outpost
    /// default (POLICY: the claim route admits only catalogue templates).</summary>
    public static (string Type,string StationType,string Prototype,string? SubType,string[] Customisations) Shape(string template)
    {
        if(template.StartsWith("Coriolis",StringComparison.Ordinal))return ("Coriolis Starport","Coriolis","Coriolis",null,["Federation","IndustrialA"]);
        if(template.StartsWith("ONeillOrbis",StringComparison.Ordinal))return ("Orbis Starport","Orbis","ONeillOrbis",null,["IndSmall01","ServicesA"]);
        if(template.StartsWith("ONeillCylinder",StringComparison.Ordinal))return ("Orbis Starport","Orbis","ONeillCylinder",null,["IndSmall01","ServicesA"]);
        if(template.StartsWith("BernalSphere",StringComparison.Ordinal))return ("Ocellus Starport","Bernal","BernalSphere",null,["IndSmall01","HighTechA"]);
        if(template.StartsWith("Dodec",StringComparison.Ordinal))return ("Dodec Starport","Dodec","Dodec",null,["Federation","IndustrialA"]);
        var (prototype,sub)=template switch
        {
            "Outpost_Scientific_001"=>("OutpostScientific","Scientific"),
            "Outpost_Military_001"=>("OutpostMilitary","Military"),
            "Outpost_Industrial_001"=>("OutpostIndustrial","Industrial"),
            "Outpost_Civilian_001"=>("OutpostCivilian","Civilian"),
            _=>("OutpostCommercial","Commercial"),
        };
        return ("Outpost","Outpost",prototype,sub,["Small01"]);
    }

    /// <summary>The services every colony port had in slice 2; still the common core of <see cref="PortServicesOf"/>.</summary>
    public static readonly string[] PortServices=["Dock","Autodock","Market","Contacts","Refuel","Repair","Restock","Station Menu","Social Space"];

    /// <summary>
    /// The port's services by station class, pack names (docs/COLONISATION-PORT-FEATURES.md section 1).
    /// EVIDENCE (100 finished dockable orbital colony ports in the captured starsystem documents, by colonisationTemplate): every starport (38 of 38:
    /// Coriolis 21, Orbis 6, Asteroid 5, Ocellus 3, Dodec 3) lists dock, contacts, socialspace, commodities, refuel, repair, rearm, outfitting, shipyard,
    /// missionsgenerated, crewlounge, autodock, powerplay, stationmenu, shop, registeringcolonisation, missions, engineer and livery, whatever its economies;
    /// Orbis, Ocellus and Dodec (12 of 12) add exploration and vistagenomics; searchrescue 38 of 38 (3 as "faction"); facilitator Orbis 6 of 6. Outposts
    /// (62 of 62): the core, socialspace, refuel, repair, rearm, missions, missionsgenerated, powerplay and engineer; commodities 59, searchrescue 55,
    /// facilitator 50; no shipyard (0 of 62), outfitting 12 of 62. No orbital colony port lists pioneersupplies, bartender, apexinterstellar,
    /// frontlinesolutions or tuning (0 of 100; 117 of 117 ordinary starports list them).
    /// POLICY (owner, 2026-11-17: the dock services work at once, the stock grows): outposts also get outfitting; every port gets Pioneer Supplies and
    /// the bartender (an empty concourse shop was reported as a defect). Not served: missions and missionsgenerated (LIVE-TEST behind
    /// <see cref="ColonyPortSite.Missions"/>), powerplay, shop, livery, registeringcolonisation (no route or no pack source). Shipyard and Outfitting are listed
    /// only with stock (<see cref="Port"/>).
    /// </summary>
    /// <summary>The port is generated as an outpost (<see cref="Shape"/>: every template without a starport shape).</summary>
    public static bool IsOutpost(string template)=>Shape(template).StationType=="Outpost";

    /// <param name="anarchy">The colony's faction turned Anarchy (online.economy.colonyPiracyAnarchy, brief B5): the port adds a black market and drops search and
    /// rescue, the rule the Odyssey colony settlements already follow (ColonySettlementProfile.SearchRescue). POLICY.</param>
    public static IReadOnlyList<string> PortServicesOf(string template,bool missions=false,bool anarchy=false)
    {
        // The class the port is generated as (<see cref="Shape"/>): a template without a starport shape is served as an outpost, services included.
        var outpost=IsOutpost(template);
        var orbis=template.StartsWith("ONeill",StringComparison.Ordinal);
        var large=orbis||template.StartsWith("BernalSphere",StringComparison.Ordinal)||template.StartsWith("Dodec",StringComparison.Ordinal);
        var services=new List<string>(PortServices){"Outfitting","Workshop","Search and Rescue","Pioneer Supplies","Bartender"};
        // Shop + Livery: every captured Coriolis colony port has both (docs/COLONISATION-PORT-FEATURES.md table); without them the ship screen shows
        // LIVERY UNAVAILABLE and the Vehicle Extras / Pre-built Ships store does not open (owner report 2026-11-17). Pack stations already map them.
        if(!outpost)services.AddRange(["Shipyard","Crew Lounge","Shop","Livery"]);
        if(large)services.AddRange(["Universal Cartographics","Vista Genomics"]);
        if(outpost||orbis)services.Add("Interstellar Factors Contact");
        if(missions)services.AddRange(["Missions","Missions Generated"]);
        if(anarchy){services.Remove("Search and Rescue");services.Add("Black Market");}
        return services;
    }

    /// <summary>EVIDENCE: hasLandingPads of the captured primary ports (outposts 22/22 no large pad; tier-2 and tier-3 ports 19/19 large) as (large, medium, small) counts.</summary>
    private static (int,int,int) PadsOf(string template)=>Pads(template);
    /// <summary>The port's (large, medium, small) pad counts by template (<see cref="PadsOf"/>), for the terminal's place list.</summary>
    public static (int Large,int Medium,int Small) Pads(string template)=>template.StartsWith("Outpost",StringComparison.Ordinal)?(0,2,2):(4,4,4);

    /// <summary>EVIDENCE: outpostType of the captured primary ports by template (22/22 outposts name their economy family, ports are "starport"), else null (builder value).</summary>
    public static string? OutpostType(string template)=>template switch
    {
        "Outpost_Scientific_001"=>"scientific","Outpost_Military_001"=>"military","Outpost_Industrial_001"=>"industrial","Outpost_Civilian_001"=>"civilian",
        "Outpost_Commercial_001" or "Outpost_Criminal_001"=>"commercial",_=>null,
    };

    /// <summary>The primary port as a pack market of its system, owned by the controlling faction, with no rows (S6 <see cref="MarketGenerator.Fill"/> generates them).</summary>
    public static EconomyMarket Port(ColonyPortSite site)=>new(site.MarketId,site.Name,Shape(site.Template).Type,site.DistanceLs,
        // A shop without stock is not listed: the client would open an empty shipyard or outfitting screen (a host without a price list).
        PortServicesOf(site.Template,site.Missions,site.Levels?.Anarchy==true).Where(service=>service switch{"Shipyard"=>site.Shipyard.Count>0,"Outfitting"=>site.Outfitting.Count>0,_=>true}).ToArray(),
        site.EconomyMap,site.Faction,"None",[],[])
        {PrimaryEconomy=site.PrimaryEconomy,Government=site.Government,Pads=PadsOf(site.Template),Shipyard=site.Shipyard,Outfitting=site.Outfitting};

    /// <summary>The colony as a system of its own (POLICY: one controlling faction at influence 1, the supporting faction; EVIDENCE: the primary port is the system
    /// controller market 43/43, the colonising faction controls 8/11 young colonies, population from the catalogue's initialPopulationIncrease). Same object for
    /// the starsystem document and the market routes. <paramref name="baseSystem"/> keeps the store's name and coordinates.</summary>
    public static SystemEconomy System(ColonyPortSite site,SystemEconomy baseSystem)
    {
        var faction=new EconomyFaction(site.Faction,"None",[]){Allegiance=site.Allegiance,Government=site.Government,Influence=1.0};
        var system=baseSystem with{Name=site.SystemName.Length>0?site.SystemName:baseSystem.Name,Factions=[faction],ControllingFaction=faction,Markets=[Port(site)],
            Population=site.Population,PrimaryEconomy=site.PrimaryEconomy,Allegiance=site.Allegiance,Government=site.Government};
        // online.economy.colonyLevels (brief A3): the computed levels and population; the band text follows the base security (POLICY: before state overlays),
        // Anarchy only after the colonyPiracyAnarchy flip (brief B5; the port's government is then "anarchy").
        if(site.Levels is not {} levels)return system;
        return WithColonyStates(system with{ColonyLevels=levels,Population=levels.Population,Security=ColonySystemLevels.Band(Math.Floor(levels.Security),levels.Anarchy)});
    }

    /// <summary>
    /// online.economy.colonyPiracy (brief B4): a colony with a finished Pirate Base and a negative catalogue security sum shows Pirate Attack on its controlling
    /// faction. Applied when the colony system is built and again after the BGS and live overlays, because the live schedule drops a state of a scheduled kind
    /// that it did not start (LiveStateSchedule.Apply; D43). POLICY (D43, one state per lane): while the live schedule holds a state of the Event lane on the
    /// faction (Outbreak, Drought, a scheduled Pirate Attack...; pending, active or recovering), no Pirate Attack is added, so two Event states and their
    /// multipliers never stack; it returns once that lane is free. Any other system, and every colony while the switch is off, is returned unchanged.
    /// </summary>
    public static SystemEconomy WithColonyStates(SystemEconomy system)
    {
        if(system.ColonyLevels is not {PirateAttack:true}||system.ControllingFaction is not {} controller)return system;
        static bool EventLane(string state)=>LiveStateSchedule.Kind(state)?.Lane==LiveLane.Event;
        if(controller.ActiveStates.Concat(controller.PendingStates).Concat(controller.RecoveringStates).Any(EventLane))return system;
        var next=controller with{ActiveStates=[..controller.ActiveStates,ColonyPiracy.PirateAttackState],
            State=MarketModel.NormalizeState(controller.State) is "" or "none"?ColonyPiracy.PirateAttackState:controller.State};
        return system with{ControllingFaction=next,Factions=system.Factions.Select(faction=>faction.Name==controller.Name?next:faction).ToArray()};
    }

    /// <summary>The port's members the document builder leaves generic (EVIDENCE: colonisationTemplate = the template id and colonisationLinks {primary, secondary}
    /// on the captured primary ports, outpostType by template).</summary>
    internal static void ApplyPort(JsonObject market,ColonyPortSite site)
    {
        market["colonisationTemplate"]=site.Template;
        if(OutpostType(site.Template) is {} outpost)market["outpostType"]=outpost;
        market["colonisationLinks"]=site.Links?.Json()??new JsonObject{["primary"]=new JsonObject(),["secondary"]=new JsonObject()};
        // After the market rules, which set {"stationlivery":null} on every market: the livery the architect fitted (or the TEST opt-in's), only of the port's family.
        if(site.Livery is {} livery&&ColonyPortLiveries.Fitted(site.Template,livery) is {} fitted)market["livery_modules"]=new JsonObject{["stationlivery"]=fitted};
    }

    /// <summary>TEST server only (settings registry, internal): the station livery a colony port of the matching model shows. Absent: none.</summary>
    public const string LiveryVariable="EDO_COLONISATION_PORT_LIVERY";
    /// <summary>
    /// EVIDENCE (captured official starsystem documents, docs/COLONISATION-PORT-FEATURES.md section 3): the only two values ever seen in
    /// livery_modules.stationlivery, on 3 of 100 finished colony ports (Dodec 2, Coriolis 1), spelled as captured. STATIC: both are named station-livery
    /// fittables of client build 334925 (client library, views/development/station-livery-resources.csv). The switch serves no other name (the panel's fit does, ColonyPortLiveries):
    /// their spelling in a document was never seen, and no store id, SKU or price is known for any of them.
    /// </summary>
    public static readonly IReadOnlyList<string> CapturedLiveries=["CoriolisStationLivery_Contrast_03","DodecStationLivery_Contrast_03"];

    /// <summary>
    /// The livery a port of <paramref name="template"/> shows for the setting <paramref name="setting"/>: the captured spelling when the setting names
    /// one of <see cref="CapturedLiveries"/> (case and surrounding spaces ignored) and the livery's station model is the port's (Coriolis livery on a
    /// Coriolis template, Dodec on Dodec, the pairs the captures show); else null, so every other port keeps {"stationlivery":null}.
    /// </summary>
    public static string? LiveryFor(string template,string? setting)
    {
        if(setting?.Trim() is not {Length:>0} wanted)return null;
        var livery=CapturedLiveries.FirstOrDefault(name=>string.Equals(name,wanted,StringComparison.OrdinalIgnoreCase));
        if(livery is null)return null;
        var model=livery[..livery.IndexOf("StationLivery_",StringComparison.Ordinal)];
        return template.StartsWith(model,StringComparison.Ordinal)?livery:null;
    }

    /// <summary>"&lt;body address&gt;,x,y,z,0,0,0,0" (five decimals): the 8-component body-site universal address of the claimed digest
    /// (beacon_body_site_ua, 899 rows, EVIDENCE) and of the client parser's count-8 branch (C188).</summary>
    public static string UniversalAddress(ulong bodyAddress,double[] position)=>string.Join(',',
        [bodyAddress.ToString(CultureInfo.InvariantCulture),..position.Select(v=>v.ToString("F5",CultureInfo.InvariantCulture)),"0","0","0","0"]);
}
