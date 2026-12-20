namespace DangerouslyOffline.Core;

/// <summary>
/// The commander's colonisation claims and their construction hubs (docs/COLONISATION-PLAYABLE-SPEC.md section 3). Server-side state, not part
/// of the savegame; older state files load an empty ledger and older builds ignore the member. Readers skip (and log) a claim that fails
/// <see cref="NativeColonyClaim.Valid"/>; nothing is repaired silently.
/// </summary>
public sealed class NativeColonisationLedger
{
    internal const int MaximumClaims=16,MaximumSerial=1023;
    public List<NativeColonyClaim> Claims{get=>claims??=[];set=>claims=value;}
    private List<NativeColonyClaim>? claims;
    /// <summary>The next hub serial of this commander (market id band, spec section 5); never reused.</summary>
    public int Serial{get;set;}
    /// <summary>ARX deployment tokens bought through constructioneffort/purchase (docs/COLONISATION-ARX-STATION.md), oldest first. Additive: older state
    /// files load an empty list and older builds ignore the member. Readers skip a token that fails <see cref="NativeColonyToken.Valid"/>.</summary>
    public List<NativeColonyToken> Tokens{get=>tokens??=[];set=>tokens=value;}
    private List<NativeColonyToken>? tokens;
    internal const int MaximumTokens=64;

    /// <summary>The open (claimed or deployed) claim, else null.</summary>
    internal NativeColonyClaim? Open=>Claims.FirstOrDefault(claim=>claim?.Valid()==true&&claim.State is NativeColonyClaim.Claimed or NativeColonyClaim.Deployed);
    /// <summary>The valid live (not failed) claim of <paramref name="system"/> (newest first), else null.</summary>
    internal NativeColonyClaim? ForSystem(ulong system)=>Claims.LastOrDefault(claim=>claim?.SystemAddress==system&&claim.Valid()&&!claim.IsFailed);
    /// <summary>The valid live (not failed) claim whose hub is <paramref name="market"/>, else null.</summary>
    internal NativeColonyClaim? ForMarket(ulong market)=>Claims.LastOrDefault(claim=>claim?.Depot?.MarketId==market&&claim.Valid()&&!claim.IsFailed);
    /// <summary>The failed (cancelled) claim of <paramref name="system"/>, else null: the system is in cleanup (candidate_filters.cleanup_systems).</summary>
    internal NativeColonyClaim? Cleanup(ulong system)=>Claims.LastOrDefault(claim=>claim?.SystemAddress==system&&claim.Valid()&&claim.IsFailed);
    /// <summary>The systems of every valid failed claim, oldest first, each once.</summary>
    internal IReadOnlyList<ulong> CleanupSystems=>Claims.Where(claim=>claim?.Valid()==true&&claim.IsFailed).Select(claim=>claim.SystemAddress).Distinct().ToArray();
}

/// <summary>One ARX deployment token (docs/COLONISATION-ARX-STATION.md): the catalogue category's freeBuildSku bought for its skuCost from the local ARX
/// ledger. Unused until it completes one construction of that category; then <see cref="UsedUnix"/>, <see cref="UsedMarket"/> and <see cref="UsedTemplate"/>
/// record which.</summary>
public sealed class NativeColonyToken
{
    public string Sku{get;set;}="";
    /// <summary>ARX charged (0 never: a token is only recorded after a charge).</summary>
    public int Cost{get;set;}
    public long BoughtUnix{get;set;}
    public long? UsedUnix{get;set;}
    public ulong? UsedMarket{get;set;}
    public string? UsedTemplate{get;set;}
    internal bool Unused=>UsedUnix is null;
    internal bool Valid()=>NativeStoreServices.ValidSku(Sku)&&Cost is >0 and <=NativeArxLedger.MaximumBalance&&BoughtUnix>0
        &&(UsedUnix is null?UsedMarket is null&&UsedTemplate is null:UsedUnix>=BoughtUnix&&UsedMarket is not null and not 0&&UsedTemplate is {Length:>0 and <=128});
}

/// <summary>One claim (spec section 3). State: claimed → deployed (the hub exists) → complete (every requirement provided); claimed or deployed →
/// failed (cancelled, or its deadline passed: claimed after 24 h without a beacon, deployed after 28 days unfinished; kept as a record, its hub gone, the
/// system in cleanup).</summary>
public sealed class NativeColonyClaim
{
    internal const string Claimed="claimed",Deployed="deployed",Complete="complete",Failed="failed";
    internal const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    public ulong SystemAddress{get;set;}
    public string State{get;set;}=Claimed;
    public long ClaimedUnix{get;set;}
    public long? DeployedUnix{get;set;}
    public long? CompletedUnix{get;set;}
    /// <summary>Cancel time of a failed claim (claim/cancel); null otherwise. Additive: an older build reads a failed claim as invalid and ignores it.</summary>
    public long? FailedUnix{get;set;}
    /// <summary>The second STATUS_FAILED push (beacon gone) was staged; additive.</summary>
    public bool CleanupAnnounced{get;set;}
    /// <summary>Why a failed claim failed: <see cref="Cancelled"/>, <see cref="BeaconTimeout"/> or <see cref="ConstructionTimeout"/>; null on older records (a cancel).
    /// Additive; diagnostics and the test aid only (the client sees the same STATUS_FAILED rows either way).</summary>
    public string? FailReason{get;set;}
    internal const string Cancelled="cancelled",BeaconTimeout="beacon-timeout",ConstructionTimeout="construction-timeout";
    public ulong OriginMarket{get;set;}
    public ulong OriginSystem{get;set;}
    public string OriginSystemName{get;set;}="";
    public string SupportingFaction{get;set;}="";
    public ulong SupportingFactionId{get;set;}
    public string TemplateId{get;set;}="";
    public string Recipe{get;set;}="";
    public long Cost{get;set;}
    /// <summary>Travel agreed at purchase. Legacy claims and stations keep the standard arrival.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long CarrierFlightSeconds{get;set;}
    internal long ArrivalDelay=>CarrierFlightSeconds>0?CarrierFlightSeconds:Economy.ColonyDepots.ShipArrivalSeconds;
    /// <summary>When the store-open repair moved this claim's hub or port market id out of the legacy band (NativeSaveRepair.ColonyMarkets); null otherwise.
    /// The system's document stamp takes it (NativeStarsystemCatalog.ColonyChange), so a client holding a document with the old id refetches it. Additive.</summary>
    public long? MarketMovedUnix{get;set;}
    /// <summary>The planned hub (identity and pose fixed at the claim; <see cref="NativeColonyDepot.CreatedUnix"/> 0 until the beacon).</summary>
    public NativeColonyDepot? Depot{get;set;}
    /// <summary>The published primary port (slice 2, docs/COLONISATION-PLAYABLE-SPEC.md section 9): set once on a Complete claim when the finished hub is
    /// replaced by the real station. Additive: an older build ignores it and keeps serving the completed hub.</summary>
    public NativeColonyStation? Station{get;set;}
    /// <summary>Secondary constructions of an established colony (docs/COLONISATION-SECONDARY-TEST-MATRIX.md): installations and settlements built after the
    /// primary port, each with its own construction depot. Additive: an older build ignores the member; absent in older state files.</summary>
    public List<NativeColonyFacility> Facilities{get=>facilities??=[];set=>facilities=value;}
    private List<NativeColonyFacility>? facilities;
    internal const int MaximumFacilities=32;
    /// <summary>The colony's pirate installations (online.economy.colonyPiracy; docs/COLONY-LEVELS-PIRACY.md): the kickback clock, its ledger rows and the
    /// Anarchy timers. Additive (an older build ignores it); deliberately outside <see cref="Valid"/>: a damaged record is replaced, never hides the colony.</summary>
    public NativeColonyPiracy? Piracy{get;set;}
    /// <summary>The claim is established: complete with a valid published primary port (a hand-edited invalid Station leaves the claim a finished hub, not an established colony).</summary>
    internal bool Established=>State==Complete&&Station?.Valid()==true;
    /// <summary>Cancelled (claim/cancel): no hub, no digest row, no story; only cleanup_systems and the re-claim refusal read it.</summary>
    internal bool IsFailed=>State==Failed;

    internal bool Valid()=>SystemAddress is not 0 and <=SystemMask&&State is Claimed or Deployed or Complete or Failed&&ClaimedUnix>0&&Cost>=0
        &&(State==Failed)==(FailedUnix is >0)&&FailReason is null or {Length:<=32}&&MarketMovedUnix is null or >0
        &&TemplateId is {Length:>0 and <=128}&&Recipe is {Length:>0 and <=64}&&OriginSystemName is {Length:<=256}&&SupportingFaction is {Length:<=256}
        &&Depot is {} depot&&depot.Valid(SystemAddress)&&(State is Claimed or Failed||depot.CreatedUnix>0&&depot.Required.Count>0)
        &&Facilities.Count<=MaximumFacilities&&Facilities.All(facility=>facility?.Valid(SystemAddress)==true)
        &&(Facilities.Count==0||Facilities.SelectMany(facility=>facility.MarketIds).Append(depot.MarketId).Concat(Station is {} port?[port.MarketId,port.SiteMarketId]:[])
            .Where(id=>id!=0).GroupBy(id=>id).All(group=>group.Count()==1));
}

/// <summary>
/// One secondary construction (docs/COLONISATION-SECONDARY-TEST-MATRIX.md): the catalogue template, its construction depot (identity, pose, bill and
/// progress: the hub's own class) and the market id reserved for the finished facility (depots and finished stations never share an id, EVIDENCE as for the
/// primary port). State: building -> complete. The depot stays served after completion until the next client run (<see cref="DepotGoneUnix"/>): removing a
/// live station's record crashed the client (docs/COLONISATION-PUBLISH-CRASH.md).
/// </summary>
public sealed class NativeColonyFacility
{
    internal const string Building="building",Built="complete";
    public string TemplateId{get;set;}="";
    /// <summary>A surface construction (planetary/create); false: an orbital one (space/create).</summary>
    public bool Planetary{get;set;}
    public string State{get;set;}=Building;
    /// <summary>The facility's served name (POLICY: generated by the host; the official generator is unknown).</summary>
    public string Name{get;set;}="";
    public long CreatedUnix{get;set;}
    public long? CompletedUnix{get;set;}
    /// <summary>The finished facility's market id, reserved at creation, served once the depot left; never the depot's.</summary>
    public ulong BuiltMarketId{get;set;}
    /// <summary>When the finished depot left the documents (a new client run after completion); null while the depot is served.</summary>
    public long? DepotGoneUnix{get;set;}
    public NativeColonyDepot? Depot{get;set;}
    internal bool IsBuilt=>State==Built;
    /// <summary>The depot is still in the documents (while building, and finished until the commander left the system or started the game again).</summary>
    internal bool DepotServed=>DepotGoneUnix is null;
    /// <summary>Migration only; null for every facility built from 2026-11-18 on (a finished facility takes its depot's exact place). Set by the
    /// 2026-11-17 build (the facility 20 km beside its still-served depot; moved into the depot's place when the depot leaves) and by the correction of a
    /// depot the first build put on the hub's ray instead of its body's orbit (NativeColonisationServices.RetireDepot). The depot's frame.</summary>
    public double[]? BuiltPosition{get;set;}
    /// <summary>The finished facility is served: once its depot left (in the depot's place); the 2026-11-17 build's facility beside its depot stays served.</summary>
    internal bool FacilityServed=>IsBuilt&&(BuiltPosition is not null||DepotGoneUnix is not null);
    internal IEnumerable<ulong> MarketIds=>[Depot?.MarketId??0,BuiltMarketId];
    /// <summary>When the architect last renamed the finished facility (the terminal's colony tab or the game's rename routes; docs/COLONISATION-PORT-FEATURES.md
    /// section 2); null: never. The served facility's document stamp takes it, so a client holding the old name refetches. Additive. A rename while the
    /// facility is still being built stamps its depot (<see cref="NativeColonyDepot.RenamedUnix"/>) and leaves this null, so an older build still reads
    /// the record as valid.</summary>
    public long? RenamedUnix{get;set;}

    internal bool Valid(ulong system)=>TemplateId is {Length:>0 and <=128}&&State is Building or Built&&Name is {Length:>0 and <=128}&&CreatedUnix>0
        &&(State==Built)==(CompletedUnix is >0)&&DepotGoneUnix is null or >0&&(DepotGoneUnix is null||State==Built)&&(RenamedUnix is null||State==Built&&RenamedUnix>0)
        &&(BuiltPosition is null||State==Built&&!Planetary&&BuiltPosition.Length==3&&BuiltPosition.All(double.IsFinite))
        &&BuiltMarketId is >=NativeColonies.MarketBase and <NativeColonies.MarketLimit
        &&Depot is {} depot&&depot.Valid(system)&&depot.CreatedUnix>0&&depot.Required.Count>0&&depot.MarketId!=BuiltMarketId;
}

/// <summary>The primary port a finished hub became (slice 2): a station of its own (official depots and ports never share a market id, EVIDENCE: 18 depot and
/// effort ids, 43 port ids, no overlap), its faction, the template's economy and the system values frozen at publication.</summary>
public sealed class NativeColonyStation
{
    public ulong MarketId{get;set;}
    public string Name{get;set;}="";
    public string SystemName{get;set;}="";
    public long EstablishedUnix{get;set;}
    /// <summary>The system's controlling faction (the supporting faction, POLICY) with the origin's government and allegiance codes (or POLICY defaults).</summary>
    public string Faction{get;set;}="";
    public string Government{get;set;}="";
    public string Allegiance{get;set;}="";
    /// <summary>The template's catalogue market economy (Colony, Industrial, High Tech, Military); Contraband outposts use Colony (POLICY: no generator data).</summary>
    public string Economy{get;set;}="";
    public long Population{get;set;}

    // ---- the build period (docs/COLONISATION-PUBLISH-CRASH.md): additive members; a station published by an older build has none of them and is
    // ---- served as before (operational at once, the hub already gone, no construction site).

    /// <summary>When the port becomes operational (publication + EDO_COLONISATION_BUILD_DELAY); the hub (megaship) departs then. Null: an older
    /// publication, operational at once and the hub gone.</summary>
    public long? OperationalUnix{get;set;}
    /// <summary>The megaship's scheduled departure (its jump-out), fixed when the departure window opens; null before that.</summary>
    public long? HubDepartureUnix{get;set;}
    /// <summary>When the finished hub left the starsystem documents (after its departure, never while the commander is in the system); null while served.</summary>
    public long? HubGoneUnix{get;set;}
    /// <summary>The "station under construction" object's market id (an orbital construction site next to the megaship, served from publication until
    /// the next client run, when the post-generated port can appear); 0: none.</summary>
    public ulong SiteMarketId{get;set;}
    /// <summary>When the construction site left the documents; null while served (only with <see cref="SiteMarketId"/>).</summary>
    public long? SiteGoneUnix{get;set;}

    // ---- renaming (docs/COLONISATION-PORT-FEATURES.md section 2): additive members; an older station has none (no rights, no rename used).

    /// <summary>The architect bought the rename rights of this facility (rename/renamerights, the local ARX ledger): custom names and unlimited generated ones.</summary>
    public bool RenameRights{get;set;}
    /// <summary>Generated (binomial) renames used without the rights; the free allowance is NativeColonisationServices.FreeGeneratedRenames.</summary>
    public int GeneratedRenames{get;set;}
    /// <summary>When the port was last renamed; null: never. The system document's stamp takes it, so a client holding the old name refetches.</summary>
    public long? RenamedUnix{get;set;}

    // ---- facility customisation (docs/COLONISATION-PORT-FEATURES.md section 3): additive members; an older station has none (no livery).

    /// <summary>The station livery the architect fitted (starport/owner/livery), in the client's spelling (Economy.ColonyPortLiveries); null: none.</summary>
    public string? Livery{get;set;}
    /// <summary>When the livery was last fitted or removed; null: never. The system document's stamp takes it, so the client refetches the port.</summary>
    public long? LiveryUnix{get;set;}

    /// <summary>The finished hub is still served (a build period publication whose hub has not left yet).</summary>
    internal bool HubServed=>OperationalUnix is not null&&HubGoneUnix is null;
    /// <summary>The construction site is still served.</summary>
    internal bool SiteServed=>SiteMarketId!=0&&SiteGoneUnix is null;

    internal bool Valid()=>MarketId is >=NativeColonies.MarketBase and <NativeColonies.MarketLimit&&EstablishedUnix>0&&Population is >=0 and <=100_000_000_000
        &&Name is {Length:>0 and <=128}&&SystemName is {Length:<=256}&&Faction is {Length:>0 and <=256}&&Government is {Length:<=64}&&Allegiance is {Length:<=64}&&Economy is {Length:>0 and <=64}
        &&OperationalUnix is null or >0&&HubDepartureUnix is null or >0&&HubGoneUnix is null or >0&&SiteGoneUnix is null or >0
        &&GeneratedRenames is >=0 and <=1_000_000&&RenamedUnix is null or >0
        &&(Livery is null||DangerouslyOffline.Core.Economy.ColonyPortLiveries.Canonical(Livery)==Livery)&&LiveryUnix is null or >0
        &&(SiteMarketId==0||SiteMarketId is >=NativeColonies.MarketBase and <NativeColonies.MarketLimit&&SiteMarketId!=MarketId)
        &&(OperationalUnix is not null||HubDepartureUnix is null&&HubGoneUnix is null&&SiteMarketId==0);
}

/// <summary>
/// A colony's pirate installations (docs COLONY-LEVELS-PIRACY-BRIEF B3, B5): the kickback clock (the last UTC day reached; 0 before the first sight), one ledger row
/// per paid day (bounded, oldest out first) and the Anarchy timers (UTC days; the start days are stored so a restart neither repeats nor loses a step).
/// </summary>
public sealed class NativeColonyPiracy
{
    internal const int MaximumRows=64;
    public long Day{get;set;}
    public List<NativeColonyPiracyRow> Rows{get=>rows??=[];set=>rows=value;}
    private List<NativeColonyPiracyRow>? rows;
    /// <summary>The first day the catalogue security sum was seen at or below the Anarchy threshold (B5); null otherwise.</summary>
    public long? NegativeSinceDay{get;set;}
    /// <summary>The day the controlling faction turned Anarchy; null while it keeps its own government.</summary>
    public long? AnarchySinceDay{get;set;}
    /// <summary>The first day the sum was seen at 0 or above while in Anarchy; null otherwise.</summary>
    public long? RecoverSinceDay{get;set;}
    internal bool Valid()=>Day>=0&&Rows.Count<=MaximumRows&&Rows.All(row=>row?.Valid()==true)
        &&NegativeSinceDay is null or >0&&AnarchySinceDay is null or >0&&RecoverSinceDay is null or >0&&(RecoverSinceDay is null||AnarchySinceDay is not null);
}

/// <summary>One paid day of a pirate kickback: the day (UTC day number), the simulated sector loss and the kickback (credits), the effective bases.</summary>
public sealed class NativeColonyPiracyRow
{
    public long Day{get;set;}
    public long Loss{get;set;}
    public long Kickback{get;set;}
    public int Bases{get;set;}
    internal bool Valid()=>Day>0&&Loss>=0&&Kickback is >=0 and <=Economy.ColonyPiracy.CapPerBase*Economy.ColonyPiracy.MaximumBases&&Bases is >=1 and <=Economy.ColonyPiracy.MaximumBases;
}

/// <summary>The construction hub of a claim: identity, pose and the effort's requirement and progress per commodity symbol.</summary>
public sealed class NativeColonyDepot
{
    internal const int MaximumRows=64;
    internal const long MaximumUnits=100_000_000;
    public ulong MarketId{get;set;}
    public ulong SiteId{get;set;}
    public string Name{get;set;}="";
    public ulong BodyAddress{get;set;}
    public double[] Position{get;set;}=[0,0,0];
    public double[] Rotation{get;set;}=[0,0,0];
    public double DistanceLs{get;set;}
    /// <summary>Beacon time (the hub exists from then on); 0 while the claim is not deployed.</summary>
    public long CreatedUnix{get;set;}
    public Dictionary<string,long> Required{get;set;}=new(StringComparer.Ordinal);
    public Dictionary<string,long> Provided{get;set;}=new(StringComparer.Ordinal);
    /// <summary>+1 per accepted contribution.</summary>
    public long Revision{get;set;}
    /// <summary>When a rename of the facility or port it builds last changed <see cref="Name"/> (docs/COLONISATION-PORT-FEATURES.md section 2: a
    /// construction site carries its facility's planned name); null: never. The served depot entry's document stamp takes it. Additive: an older build
    /// ignores it (and serves the renamed <see cref="Name"/> as it is).</summary>
    public long? RenamedUnix{get;set;}

    internal bool Valid(ulong system)=>MarketId is >=NativeColonies.MarketBase and <NativeColonies.MarketLimit&&SiteId is not 0 and <0x8000_0000UL
        &&Name is {Length:>0 and <=128}&&(BodyAddress&NativeColonyClaim.SystemMask)==system
        &&Position is {Length:3}&&Position.All(double.IsFinite)&&Rotation is {Length:3}&&Rotation.All(double.IsFinite)&&double.IsFinite(DistanceLs)&&DistanceLs>=0
        &&CreatedUnix>=0&&Revision>=0&&RenamedUnix is null or >0&&Required is not null&&Provided is not null&&Required.Count<=MaximumRows&&Provided.Count<=MaximumRows
        &&Required.All(row=>row.Key.Length is >0 and <=64&&row.Value is >0 and <=MaximumUnits)
        &&Provided.All(row=>Required.TryGetValue(row.Key,out var required)&&row.Value>=0&&row.Value<=required);

    internal bool Done=>Required.Count>0&&Required.All(row=>Provided.GetValueOrDefault(row.Key)>=row.Value);
}
