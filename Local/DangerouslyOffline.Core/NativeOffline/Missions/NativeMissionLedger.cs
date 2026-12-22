using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core;

/// <summary>
/// Per-commander mission state (AccountState.NativeMissions), server-side like the reputation table: the current station
/// board and the accepted missions. Every change commits in the same StateStore transaction as the credits and reputation
/// it accompanies. Older state files load an empty ledger. See testing_tools/living-world/backend/MISSIONS.md.
/// </summary>
public sealed class NativeMissionLedger
{
    /// <summary>Last allocated mission id (ids increase, like the captured ones); 0 before the first accept.</summary>
    public ulong LastMissionId{get;set;}
    /// <summary>Board counter: the offer key BlobA (captured as a decimal board id, echoed by the client).</summary>
    public uint LastBoard{get;set;}
    public NativeMissionBoard? Board{get;set;}
    public List<NativeMission> Active{get;set;}=[];
    /// <summary>NPC giver boards (RPC80 u8_10 6 concourse / 7 settlement), one per market and kind, kept apart from <see cref="Board"/> so an NPC query
    /// never rebuilds or replaces the terminal and ship boards (NPC-MISSIONS.md). Older state files load none.</summary>
    public List<NativeMissionBoard> NpcBoards{get;set;}=[];
    /// <summary>NPC board counter (the NPC boards' BlobA).</summary>
    public uint LastNpcBoard{get;set;}
    /// <summary>Reserved offers (the two-step illegal evacuation, <see cref="NativeIllegalEvacuation"/>): a completed leg 1 keeps its return offer here until accepted or expired, and the board of its station lists it. Null (not written) while empty, so an older state file loads unchanged.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public List<NativeMissionOffer>? Reservations{get;set;}
    /// <summary>Intervention missions that failed or were abandoned on any path (death included, T8), waiting for the next write that holds the world state to count
    /// their failure point (NativeInterventionMissions.Drain). Null (not written) while empty.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public List<NativeInterventionFailure>? InterventionFailures{get;set;}
    /// <summary>The body the commander last approached (GET commander/approachbody bodyAddr, the body id (index &lt;&lt; 55) | system), cleared by a hyperspace
    /// jump. Read only by the defended scan site's crime cover (NativeScanSiteCover body gate; the crime2 pre-script mission cover uses the timed copy in
    /// NativeSettlementAlarms.RecentApproach). 0 (not written): none known.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public ulong ApproachedBody{get;set;}

    internal void Validate()
    {
        if(Active is null||Active.Count>NativeMissionServices.MaximumActive||Active.Any(value=>value?.Offer is null||value.MissionId==0)
            ||Active.Select(value=>value.MissionId).Distinct().Count()!=Active.Count
            ||Active.Any(value=>value.Kills<0||value.Kills>Math.Max(0,value.Offer.KillCount)||value.BodyName is {Length:>256})
            ||Active.Any(value=>!NativeTouristStop.Valid(value.Offer.Stops)||value.Stop<0||value.Stop>=Math.Max(1,value.Offer.Stops?.Count??0))
            // A deliver-only depot (mining: the commander's own cargo is handed in, nothing is collected) counts deliveries without collections.
            ||Active.Any(value=>value.Collected<0||value.Delivered<0||value.Delivered>(NativeMissionFamilies.Find(value.Offer.Family) is INativeCargoDepotFamily{DepotCollects:false}?Math.Max(0,value.Offer.CargoQuantity):value.Collected)
                ||value.Collected>Math.Max(0,value.Offer.CargoQuantity))
            ||Active.Any(value=>value.Cabins is null||value.Cabins.Count>NativePassengerFamily.MaximumCabins||value.Cabins.Any(cabin=>cabin is null||cabin.Count is <1 or >NativePassengerFamily.MaximumPassengers
                ||cabin.Slot is null||cabin.Slot.Length is 0 or >64))
            ||Active.Any(value=>value.Negotiation is <0 or >NativeMissionServices.MaximumNegotiation||value.CreationData is {Length:>NativeMissionServices.MaximumCreationData})
            ||Active.Any(value=>!NativeWarAdapt.ValidFallbacks(value.Offer.WarFallbacks)||!NativeWarAdapt.ValidRedirect(value.WarRedirect))
            ||Active.Any(value=>value.Offer.PromotionNavy is not (null or "federation" or "empire")||value.Offer.PromotionRank is <0 or >NativeRankPolicy.AbsoluteMaximumRank)
            ||Reservations is {} reservations&&(reservations.Count>NativeMissionServices.MaximumReservations||reservations.Any(offer=>offer is null||offer.ReservedFrom==0))
            ||InterventionFailures is {} failures&&(failures.Count>NativeInterventionMissions.MaximumFailureNotes||failures.Any(note=>note is null||note.Intervention is not {Length:>0 and <=256}))
            ||NpcBoards is null||NpcBoards.Count>NativeMissionServices.MaximumNpcBoards
            ||NpcBoards.Any(value=>value?.Offers is null||value.Offers.Count>NativeMissionServices.MaximumNpcOffers||value.Offers.Any(offer=>offer is null))
            ||Board is {} board&&(board.Offers is null||board.Offers.Count>NativeMissionServices.MaximumBoardOffers+NativeMissionServices.MaximumReservations+NativeNavyPromotions.MaximumOffers||board.Offers.Any(value=>value is null)))
            throw new ArgumentException("Invalid native mission ledger.");
    }
}

/// <summary>A failed or abandoned intervention mission whose failure point is not counted yet (docs/factions/INTERVENTION-SPEC.md 5.4): the intervention and the mission id.</summary>
public sealed class NativeInterventionFailure
{
    public string Intervention{get;set;}="";
    public ulong Mission{get;set;}
}

/// <summary>The offers generated for one docked market. A board is rebuilt when the market changes or it ages out (POLICY).</summary>
public sealed class NativeMissionBoard
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public bool VanillaLike{get;set;}
    /// <summary>The RPC80 u8_10 the board answers: 0 for the shared terminal/ship board, 6 or 7 for an NPC board.</summary>
    public byte Kind{get;set;}
    public ulong Market{get;set;}
    public ulong System{get;set;}
    public long Generated{get;set;}
    public long ValidUntil{get;set;}
    /// <summary>The board of an attacked station, shaped by NativeTwBoards.Shape (docs/TW-WAR-BOARDS-SPEC.md section 3): a reserved offer of a family removed there
    /// is not placed on it (it stays reserved). False (not written) for every other board. The JSON name stays "warOnly" (the board was war-only before
    /// 2026-11-18; older builds read the same flag).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public bool WarOnly{get;set;}
    /// <summary>The catalogue board of the market EDO_MISSION_CATALOGUE names (NativeMissionCatalogue): one offer per enabled family. False (not written) for every other board;
    /// a board whose flag disagrees with the switch is stale (replaced at the next digest).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public bool Catalogue{get;set;}
    /// <summary>Normalized local war and civil-war pairs when the board was generated. No field for peace.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? ConflictSignature{get;set;}
    /// <summary>The navy promotion signature when the board was generated (<see cref="NativeNavyPromotions.Signature"/>); null (not written) while no navy waits for a promotion.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? PromotionSignature{get;set;}
    public string BlobA{get;set;}="";
    public List<NativeMissionOffer> Offers{get;set;}=[];
}

/// <summary>One offer, stored with everything needed to re-serialize it and to serve the mission after accept.</summary>
public sealed class NativeMissionOffer
{
    // Both legs of a reserved evacuation use the pricing agreed at the first offer.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public bool VanillaReturn{get;set;}
    // Missing in legacy saves: preserve the family's existing station/port/settlement form rather than infer from a name or id.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public NativeMissionDestinationKind GiverDestinationKind{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public NativeMissionDestinationKind DestinationKind{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public NativeMissionDestinationKind AlternateDestinationKind{get;set;}
    /// <summary>The largest landing pad of the destination and of the giver station when the offer was placed (<see cref="NativeMissionPads"/>: 3 large,
    /// 2 medium, 1 small); 0 (not written) when unknown, as for offers placed before the pad rule, which are served unchanged.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public int DestinationPad{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public int GiverPad{get;set;}
    /// <summary>Allowlisted family key (<see cref="NativeMissionFamilies"/>).</summary>
    public string Family{get;set;}="";
    public uint KeyId{get;set;}
    public string Token{get;set;}="";
    public uint Hash{get;set;}
    public long Expiry{get;set;}
    public ulong GiverFaction{get;set;}
    public string GiverName{get;set;}="";
    public ulong GiverSuperpower{get;set;}
    public string GiverGovernment{get;set;}="";
    public string GiverState{get;set;}="";
    /// <summary>The giver station's economy when the offer is placed (<see cref="NativeDeliveryFamily.StationEconomy"/>), read only by
    /// <see cref="NativeMissionFamily.PlacedStateName"/>. Transient: never written to the ledger.</summary>
    [JsonIgnore]public string GiverEconomy{get;set;}="";
    /// <summary>The destination faction's government when the offer is generated, read only by <see cref="NativeMissionFamily.PlacedStateName"/>. Transient.</summary>
    [JsonIgnore]public string DestinationGovernment{get;set;}="";
    /// <summary>The state effect the reward options name when the live impact layer is on (<see cref="NativeMissionFamily.LiveEffectState"/>); null (not written) otherwise.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? EffectState{get;set;}
    /// <summary>The giver-state template name the family chose when the offer was placed (<see cref="NativeMissionFamily.PlacedStateName"/>), or
    /// null: the family's other naming rules. Fixed at placement, so a listed offer and an accepted mission keep the name they were served with
    /// (offers placed before state names existed have none and keep the base name). Not written when null.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? StateName{get;set;}
    /// <summary>A reserved offer (<see cref="NativeMissionLedger.Reservations"/>): the leg-1 mission id it continues; 0 (not written) for every other offer.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public ulong ReservedFrom{get;set;}
    /// <summary>The mission text probe's overrides for this offer (<see cref="NativeMissionTextProbe"/>, owner test aid, test mode only), fixed at
    /// placement so every reply serves the same text. Null (not written) for every other offer.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public NativeMissionTextOverride? TextProbe{get;set;}
    /// <summary>The live economy scarcity multiplier already in the offer's reward (docs/ECONOMY-LIVE.md section 5; 0: none, the board was built
    /// without liveBoard or the good is not scarce). Test mode keeps it when it re-prices the offer. Not written when 0.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public double Scarcity{get;set;}
    /// <summary>The route factor already in a route passenger offer's reward (PASSENGER-ROUTES.md; 0: not a route offer), and its route's name (null: not a route offer). Test mode keeps
    /// the factor when it re-prices an offer. Not written when 0 / null.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public double RouteFactor{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? RouteName{get;set;}
    /// <summary>The event director event this offer was made for (docs/EVENT-DIRECTOR-SPEC.md 4.4, online.director.missions); null (not written) for every other offer. The accepted mission keeps it: the turn-in feeds the event's relief, and it changes nothing else.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? Event{get;set;}
    /// <summary>The faction intervention this offer was made for (EDO_INTERVENTION, docs/factions/INTERVENTION-SPEC.md 4.3); null (not written) for every other offer. Its
    /// turn-in counts points, its failure or abandon costs one (5.4); it is listed only while the intervention is active or ready.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? Intervention{get;set;}
    /// <summary>The board category a Thargoid-war offer was placed in when it is not its family's own section (the Thargoid tab of the war file's
    /// "boardTabs":"thargoid", docs/TW-WAR-BOARDS-SPEC.md section 4); 0 (not written) for every other offer. Fixed at placement, so a listed offer and
    /// its accepted mission keep the tab they were served in.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public uint TabCategory{get;set;}
    /// <summary>Placed by the war-zone backfill (NativeTwBoards, docs/TW-WAR-BOARDS-SPEC.md 3.1) in a slot the shaping freed, not by a board pass; false (not
    /// written) for every other offer. Diagnostic only: nothing reads it to serve the offer (an older build ignores it).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public bool WarBackfill{get;set;}
    /// <summary>Placed by the board diversity shaper's refill (NativeMissionDiversity, docs/MISSION-LOGIC-SPEC.md slice 1) in a slot it freed; false (not written)
    /// for every other offer. Diagnostic only.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public bool DiversityRefill{get;set;}
    public ulong GiverMarket{get;set;}
    public string GiverMarketName{get;set;}="";
    public double GiverMarketDistance{get;set;}
    public ulong GiverSystem{get;set;}
    public string GiverSystemName{get;set;}="";
    public ulong DestinationMarket{get;set;}
    public string DestinationMarketName{get;set;}="";
    public double DestinationDistance{get;set;}
    public ulong DestinationSystem{get;set;}
    public string DestinationSystemName{get;set;}="";
    public ulong DestinationFaction{get;set;}
    public string DestinationFactionName{get;set;}="";
    public ulong DestinationSuperpower{get;set;}
    public double DistanceLy{get;set;}
    /// <summary>Courier: the #reward variable; donation: the donated amount.</summary>
    public double BaseReward{get;set;}
    public List<NativeMissionOption> Options{get;set;}=[];
    public uint ContactSeed{get;set;}
    /// <summary>Zero preserves existing boards and accepted contact jobs, including the original smuggling payload.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public uint DeliveryDataId{get;set;}
    public bool ContactFemale{get;set;}
    /// <summary>Contact relationship band at generation ("" = Neutral, for offers stored before this field).</summary>
    public string Relationship{get;set;}="";
    /// <summary>The offer key BlobB (Payload XML) exactly as sent; the accept must echo it byte-for-byte.</summary>
    public string Payload{get;set;}="";
    /// <summary>Assassinate: the target's faction tag ("PirateLord"), the three pilot name seeds (the client generates the NPC names from
    /// them; seed 1 is the target), and the combat rank requirement. Empty for other families.</summary>
    public string TargetTag{get;set;}="";
    public List<uint> PilotSeeds{get;set;}=[];
    /// <summary>Assassinate, massacre and rescue: the combat rank requirement tier; salvage and planetary scan: the exploration rank requirement tier
    /// (<see cref="NativeMissionDifficulty"/>; offers placed before 2026-11-07 hold the commander's rank instead). On-foot families: the commander's
    /// combat rank (merc coins only; their soldier requirement is fixed per family).</summary>
    public int CombatRank{get;set;}
    /// <summary>Trade families: the commander's trade rank at generation (Required_Trade_Rank n = <see cref="NativeMissionDifficulty.TradeTier"/>); 0 for older offers.
    /// Passenger display danger instead follows its owner POLICY variant range and offer hash, not this rank.</summary>
    public int TradeRank{get;set;}
    /// <summary>Delivery: the mission cargo (commodity symbol, e.g. "PerformanceEnhancers", and quantity), the cargo depot's cash fine
    /// (quantity × galactic mean price) and reputation fine, and the destination faction's state (turn-in summary). Empty for other families.</summary>
    public string CargoCommodity{get;set;}="";
    public int CargoQuantity{get;set;}
    public long CashFine{get;set;}
    public int RepFine{get;set;}
    public string DestinationState{get;set;}="";
    /// <summary>Passengers: the template variant (e.g. "Mission_PassengerBulk_REBEL_ARRIVING"), passenger type ("Terrorist"), count, required cabin
    /// class (0..4), name seed, whether the destination is named as a port (GOTO_PORT form), the alternative (redirect) and slavery destinations
    /// named by the offer variables, the redirect bonus and the time the offer stays listed. Empty for other families.</summary>
    public string Variant{get;set;}="";
    public string PassengerType{get;set;}="";
    public int PassengerCount{get;set;}
    public int CabinClass{get;set;}
    public uint PassengerSeed{get;set;}
    public bool PortForm{get;set;}
    public ulong AltMarket{get;set;}
    public string AltMarketName{get;set;}="";
    public double AltDistance{get;set;}
    public ulong AltSystem{get;set;}
    public string AltSystemName{get;set;}="";
    public string SlaveryMarketName{get;set;}="";
    public string SlaverySystemName{get;set;}="";
    public double RedirectBonus{get;set;}
    public long ListedUntil{get;set;}
    /// <summary>Massacre: the kills required (#killcount, $MissionUtil_Contract_Kills_Required;). 0 for other families.</summary>
    public int KillCount{get;set;}
    /// <summary>On-foot settlement families: the target settlement's bodysiteId (ProgressOnDistanceFromSettlement, RequestEncounter, the RPC84 element), its
    /// body name and body index (the GOTO_PLANET record "&lt;body&gt;:&lt;system | index &lt;&lt; 55&gt;"). 0 / "" for other families.</summary>
    public ulong SettlementSite{get;set;}
    public string SettlementBody{get;set;}="";
    public uint SettlementBodyId{get;set;}
    /// <summary>Skimmer massacre (NativeMassacreSkimmerFamily): the target settlement's gameplay level as its served starsystem document named it when the
    /// offer was generated (a client level id such as "Human_Small_Industrial_01_Gameplay"; it decides the skimmers there). Diagnostics only (the live
    /// count logs it). Null for other families; omitted from the state file while null.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? SettlementLevel{get;set;}
    /// <summary>On-foot settlement families: the family's target rule (NativeOnFootSettlementRules) chose this settlement (the rule was enforced when the
    /// offer was generated: always for a mandatory rule, else only with the OnFootSettlementRules opt-in outside test mode). The settlement kill authority
    /// (NativeMissionServices.SettlementKillAuthority) of a rule-derived family needs it. Omitted from the state file while false (older files: false).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool TargetRuleApplied{get;set;}
    /// <summary>Settlement offers: the bgs_state word the target settlement's document served when the offer was made (Economy.SettlementStates). While the
    /// mission is active the settlement keeps it (the document pin, OfflineGameData.SettlementPins). Omitted while null (older files: null, pinned as "none").</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? SettlementState{get;set;}
    /// <summary>NPC offers: the haggle table (param types 78/79 for small, medium, large: six values in the captured order), the U28 look of the giver,
    /// and the giver settlement's bodysiteId (the Encounter_RespawnMissionGiver target; 0 for a concourse giver). Empty / 0 for other families.</summary>
    public List<int> Haggle{get;set;}=[];
    public uint NpcLook{get;set;}
    public ulong GiverSite{get;set;}
    /// <summary>Generated in mission test mode (NativeMissionTestMode: near targets, small quantities, short expiry), for diagnosis after the fact. The
    /// mission keeps its stored parameters when the mode is turned off. Omitted from the state file while false (older files load false).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool TestMode{get;set;}
    /// <summary>Salvage, OWNER TEST AID (EDO_THARGOID_SIGNAL_TEST, <see cref="NativeSalvageFamily.SignalTestEvents"/>): the player event the
    /// PlayerEventOverride names instead of the captured cargo drop, fixed when the offer is generated so an accepted mission keeps it after the
    /// switch changes. Null (always for other families and while the switch is off): the captured name. Not written when null.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? PlayerEventName{get;set;}
    /// <summary>Planetary scan (NativePlanetaryScanFamily, online.missions.scanDefenders): the point-of-interest scene the SpawnPOI names, fixed when the offer
    /// is generated so an accepted mission keeps it after the switch changes. Null (always for other families and while the switch is off): the captured
    /// <see cref="NativePlanetaryScanFamily.PoiScene"/>. A "_Skimmers" scene marks a defended offer (docs/missions/SCAN-DEFENDERS.md). Not written when null.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? PoiScene{get;set;}
    /// <summary>Defended planetary scan (option C, docs/missions/SCAN-DEFENDERS.md): the Anarchy faction of the target system whose pirates the return leg's
    /// TrafficOverride (<see cref="NativeSalvageFamily.PirateProfile"/>) spawns, its name and superpower. 0 / null (not written): no pursuers.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public ulong ScanPirateFaction{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? ScanPirateFactionName{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public ulong ScanPirateSuperpower{get;set;}
    /// <summary>Sightseeing (NativeSightseeingFamily): the tourist-beacon stops in visiting order, whether the VIP passengers are wanted (passenger record
    /// tail "+1+1"), and the passengers' wish-list commodity (#CommodityName/#CommodityQuantity). Null / false / 0 for other families and older
    /// state files, and not written then.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public List<NativeTouristStop>? Stops{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public bool PassengerWanted{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? WishCommodity{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public int WishQuantity{get;set;}
    /// <summary>Megaship families (NativeMegashipFamily): the target megaship's bodysiteId (the ProgressOnEventRecieved u64), its served name and the
    /// body its arrival pose names (param 33 "name,bodyAddr", param 81), as the served starsystem document lists them when the offer was generated.
    /// 0 / null for other families and older state files, and not written then.</summary>
    /// <summary>The stations a war redirect may switch this offer's destination to (<see cref="NativeWarAdapt.Prepare"/>, docs/TW-WAR-BOARDS-SPEC.md 16.3), nearest
    /// to the destination first; null (not written) without a war list or escalation, for families the war does not redirect, and in older state.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public List<NativeMissionFallback>? WarFallbacks{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public ulong MegashipSite{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? MegashipName{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public ulong MegashipBody{get;set;}
    /// <summary>Read time only, never saved (<see cref="NativeMegashipFamily.Resolve"/>): the bodysiteId and body the served document now lists the target
    /// under when it no longer serves <see cref="MegashipSite"/> (the same ship under another capture's id; docs/missions/MEGASHIP-DUPLICATE.md); 0: as stored.</summary>
    [JsonIgnore]public ulong ResolvedMegashipSite{get;set;}
    [JsonIgnore]public ulong ResolvedMegashipBody{get;set;}
    /// <summary>War massacre (NativeMassacreConflictFamily): the giver's conflict type when the offer was generated ("War" or "CivilWar"; it names the
    /// template) and the offer's #altkillcount. Null / 0 for other families and older state files, and not written then.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? ConflictType{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public int AltKillCount{get;set;}
    /// <summary>A reserved offer (<see cref="NativeMissionLedger.Reservations"/>): the premium factor applied at its first placement (NativeMissionPremiums), 0 before; keeps a
    /// reservation from being priced again on later boards. 0 for board offers (priced once when generated) and older state files, and not written then.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public double PremiumFactor{get;set;}
    /// <summary>A navy promotion offer (<see cref="NativeNavyPromotionFamily"/>): the navy ("federation" / "empire") and the rank it promotes from. Null / 0
    /// (not written) for every other offer and in older state.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]public string? PromotionNavy{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]public int PromotionRank{get;set;}
}

/// <summary>One sightseeing stop: the tourist beacon (bodysiteId, served name), its system and the body it is placed at (the arrival bodyAddr the
/// client acquires), and its distance from the giver's system.</summary>
public sealed class NativeTouristStop
{
    public ulong System{get;set;}
    public string SystemName{get;set;}="";
    public ulong Site{get;set;}
    public string Name{get;set;}="";
    public ulong Body{get;set;}
    public double DistanceLy{get;set;}
    /// <summary>Board-time only (never stored): the beacon's catalogue fame (NativeSightseeingCatalogue.Fame) and its system's coordinates, read by the
    /// hot-route planner and the reward while the offer is generated.</summary>
    [JsonIgnore]internal int Fame{get;set;}
    [JsonIgnore]internal (double X,double Y,double Z)? At{get;set;}
    /// <summary>Private bounds: at most <see cref="NativeSightseeingFamily.MaximumStops"/> stops with bounded names; null (no stops) is valid.</summary>
    internal static bool Valid(List<NativeTouristStop>? stops)=>stops is null||stops.Count is >=1 and <=NativeSightseeingFamily.MaximumStops
        &&stops.All(stop=>stop is not null&&stop.System!=0&&stop.Site!=0&&stop.SystemName is {Length:>0 and <=128}&&stop.Name is {Length:>0 and <=128}
            &&double.IsFinite(stop.DistanceLy)&&stop.DistanceLy>=0);
}

/// <summary>Passengers placed in one cabin slot of the mission's ship at accept (client allocation, validated against the ship's cabins).</summary>
public sealed class NativePassengerCabin
{
    public string Slot{get;set;}="";
    public int Count{get;set;}
}

/// <summary>One reward option (RewardChoice is its 1-based position). Boost: 0 credits, 1 reputation, 2 influence.</summary>
public sealed class NativeMissionOption
{
    public double Credits{get;set;}
    public double Reputation{get;set;}
    public double Influence{get;set;}
    /// <summary>0 credits, 1 reputation, 2 influence, 3 commodity (<see cref="Commodity"/>), 4 microresource (<see cref="Microresource"/>).</summary>
    public int Boost{get;set;}
    /// <summary>A commodity reward (symbol, e.g. "MicroControllers") granted as cargo at turn-in; "" for none.</summary>
    public string Commodity{get;set;}="";
    public int CommodityQuantity{get;set;}
    /// <summary>
    /// A microresource reward (offer records 42/48, RPC87 S50 "&lt;symbol&gt;,&lt;qty&gt;;"): an on-foot item credited to the ship locker or a ship material
    /// credited to the save's materials (NativeOnFootRewards); "" for none. Absent in older state files (none: the option pays credits only).
    /// </summary>
    public string Microresource{get;set;}="";
    public int MicroresourceQuantity{get;set;}
}

/// <summary>An accepted mission. Objective keys are derived from Secret, so re-issued objectives keep stable ids.</summary>
public sealed class NativeMission
{
    public ulong MissionId{get;set;}
    public long Accepted{get;set;}
    public string Secret{get;set;}="";
    /// <summary>8 hex digits shared by all objective keys of the mission (captured).</summary>
    public string ObjectiveToken{get;set;}="";
    /// <summary>The mission state (objective key currentstate). 0 at accept; multi-stage families advance it on progress transitions.</summary>
    public uint State{get;set;}
    public NativeMissionOffer Offer{get;set;}=new();
    /// <summary>Delivery cargo depot: units this commander collected at the origin and delivered at the destination (mission/cargodepot).</summary>
    public int Collected{get;set;}
    public int Delivered{get;set;}
    /// <summary>Delivery: the client's last CheckPlayerCargo report (t5 = it now carries the whole load, t6 = it no longer does); null before
    /// any report, when the depot counts decide. The two checks are armed against this report so a reply never re-arms the check the client
    /// just fired (see <see cref="NativeDeliveryFamily"/>). Omitted from the state file while null.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? CargoAboard{get;set;}
    /// <summary>Salvage graph: the most units of this mission's cargo the current hold has held after a cargo-bridge collection (one unit per canister,
    /// EVIDENCE). The hand-in needs that many aboard (none lost since). Omitted from the state file while 0 (older files: 0).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int CargoPeak{get;set;}
    /// <summary>A ship scan missed this mission's cargo (NativeSmuggleEvasion): until this Unix time the scan objective is not issued and a late scan
    /// report is answered as missed again. Omitted from the state file while 0.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public long ScanQuietUntil{get;set;}
    /// <summary>Planetary scan: the Unix time the data-link upload finished (the mission first reached state 4 or 1), the start of the defended site's
    /// crime-cover grace window (NativeScanSiteCover). Omitted from the state file while 0 (older files: 0, no grace window).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public long ScanUploaded{get;set;}
    /// <summary>Rescue 80127 (<see cref="NativeRescueFamily"/>, owner rule 2026-12-01): the commander earned the reveal of the target signal (the target
    /// system's nav beacon scanned, or the discovery scan for a mission whose drawn outcome lets the honk reveal it). Omitted from the state file while
    /// false (older files: false).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool RevealEarned{get;set;}
    /// <summary>Cargo-gated hand-ins: the server's hold carried the units owed when the current mission call began
    /// (<see cref="NativeMissionFamily.Observe"/>). Never stored.</summary>
    [JsonIgnore]
    public bool HoldCovers{get;set;}
    /// <summary>
    /// The mission's objectives leave out the microresource records 42/48 (NativeOnFootRewards.Compact), decided once at accept when one of its states'
    /// replies would not fit one local call, and kept for every later reply of the mission (accept, progress, record map), so its panels never change form.
    /// Omitted from the state file while false (older files: false).
    /// </summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool CompactRewards{get;set;}
    /// <summary>Passengers: the vessel whose cabins hold them, the cabin allocation, the client's per-mission passenger code (accept context, echoed
    /// in the cabin list and the destination VisitStation) and the base time of the re-armed passenger timers.</summary>
    public uint PassengerVessel{get;set;}
    public List<NativePassengerCabin> Cabins{get;set;}=[];
    public uint PassengerCode{get;set;}
    public long TimerBase{get;set;}
    /// <summary>Massacre: qualifying kills the client reported (one PlayerKillsFactionShip RPC85 each), and the body the client named when it
    /// scanned the target system's nav beacon (RPC85 context bodyName / bodyAddress; shown in the panel). Defaults for other families.</summary>
    public int Kills{get;set;}
    /// <summary>Thargoid hunts (<see cref="NativeMassacreFamily.ServerKill"/>, audit E-02): kills of the hunted interceptor type the server credited on PUT npc/kill
    /// (the second count beside the client's PlayerKillsFactionShip). The next client kill report moves <see cref="Kills"/> to at least this count. Omitted from
    /// the state file while 0 (older files: 0).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int ServerKills{get;set;}
    /// <summary>Thargoid hunts: the client's kill reports counted since <see cref="ServerKills"/> exists (it catches up with <see cref="Kills"/> while no
    /// server kill was counted, so older files need no migration). Omitted from the state file while 0.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int ReportedKills{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? BodyName{get;set;}
    public ulong BodyAddress{get;set;}
    /// <summary>NPC missions: the accept's NegotiationChoice (0 plain accept, 1..3 small/medium/large; the reward was scaled at accept) and the giver NPC's
    /// CreationData JSON exactly as the client sent it (echoed by the respawn encounter; matched against humanoid kill reports). Null without one.</summary>
    public int Negotiation{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? CreationData{get;set;}
    /// <summary>Sightseeing: the index of the current stop in <see cref="NativeMissionOffer.Stops"/> (the body acquired there is <see cref="BodyName"/> /
    /// <see cref="BodyAddress"/>). 0 for other families; omitted from the state file while 0 (older files: 0).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int Stop{get;set;}
    /// <summary>A server-assigned mission (<see cref="NativeServerMissions"/>): "kind:reference", e.g. "justice.summons:3"; null for accepted missions and in
    /// older state. Its transitions are routed to the owner of its kind; the expiry sweep never fails it while its owner keeps it.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ServerAssigned{get;set;}
    /// <summary>Illegal settlement work (<see cref="NativeSettlementKillAuthority.Illegal"/>): the settlement owner's reputation loss was taken
    /// (NativeMissionServices.SettlementRaid, once per mission). Omitted from the state file while false (older files: false).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool SettlementPenalised{get;set;}
    /// <summary>The site-less on-foot massacre (80055/80056): the body sites where crime/commit reported this mission's excused target kills while it
    /// hunted (at most <see cref="NativeMissionServices.MaximumKillSites"/>). Once the count is reached the authority holds only there
    /// (NativeMissionServices.SettlementKillAuthority). Null (not written) before the first one and in older state (then the system matches).</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public List<ulong>? KillSites{get;set;}
    /// <summary>The war's decision for this mission (<see cref="NativeWarAdapt.AfterProgress"/>, docs/TW-WAR-BOARDS-SPEC.md 16.3/16.4): made once, when a progress
    /// RPC85 finds the destination in a war system. Null (not written) otherwise and in older state.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public NativeWarRedirect? WarRedirect{get;set;}
}
