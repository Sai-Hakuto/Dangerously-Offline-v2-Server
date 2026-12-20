using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_DeliveryWing (template 79973, short name "DeliveryWing", played solo) and the founder delivery (template 79969, "DeliveryFounder").
/// INFERRED families: 51 and 23 official board offers (EVIDENCE for the param order, variables, q38 0, 24 hours, fine = 1.1 × units × mean price,
/// the tonnages and reputations) and no accepted run. Built from Delivery 79966 (captured end to end): the same graph, cargo depot (partial
/// collects and deliveries, so one ship may carry a wing load in several trips, any tonnage), results and abandon rules.
/// <para>EVIDENCE per template: the wing offer adds the wing hints 66/67 between the route tip and the cargo-laden tip; the founder offer adds
/// "$MISSIONUTIL_CONTRACT_Minimum_Rank;" = "g+$MissionUtil_Founder_Requirement;+8" (type 14, flag 1) before the trade rank (23/23).
/// Wing, refitted 2026-11-08 on 51 offers (<see cref="WingUnits"/>, <see cref="WingReward"/>, <see cref="WingOptions"/>, <see cref="PickCargo"/>, the placed name): category 55, q38 0, 24 h, reputation 1.98,
/// the required rank is the commander's (51/51 Elite at trade rank 9; the solo template lowers it, the wing never did). POLICY: the founder tiers and #reward fit (≈ units × (800 + 0.3·mean + 8·ly)).
/// The founder payload says playerIsFounder false (live test: the client may refuse to accept a founder offer).</para>
/// </summary>
internal sealed class NativeDeliveryVariantFamily(bool founder):NativeDeliveryFamily
{
    /// <summary>Official 79973 template names by giver state/government (the client's texts exist for every one of them).</summary>
    internal static readonly string[] WingStates=["Boom","War","CivilWar","Famine","Outbreak"],WingGovernments=["Democracy","Confederacy"];
    /// <summary>EVIDENCE (51/51): the base reputation and influence. POLICY: the depot's reputation fine (no official sample).</summary>
    internal const double WingReputation=1.98;
    internal const int WingRepFine=40;
    /// <summary>EVIDENCE fit (51 offers): the tonnage is continuous, not tiered: 2726..3053 t (41 offers 2730..3039), and 10 of 51 are that range × 1.25 (3407..3816 t)
    /// and pay #reward × 1.25 exactly.</summary>
    internal const int WingUnitsLow=2726,WingUnitsHigh=3053,WingLargeShare=10,WingLargeOf=51;
    internal const double WingLargeFactor=1.25;
    /// <summary>One draw: the tonnage (bits above 6) and the large band (the draw modulo <see cref="WingLargeOf"/>).</summary>
    internal static int WingUnits(uint draw)
    {
        var units=WingUnitsLow+(int)((draw>>6)%(uint)(WingUnitsHigh-WingUnitsLow+1));
        return draw%WingLargeOf<WingLargeShare?(int)Math.Round(units*WingLargeFactor):units;
    }
    /// <summary>
    /// EVIDENCE: #reward does not depend on the tonnage or the cargo (five offers to one destination with 2757..3039 t of four goods carry the same value) and is
    /// six times a whole number. EVIDENCE fit (51 offers, largest error 1.12%): 6 × round(726120.7 + 11036.8·ly^0.66 + 36.661·ls^0.7), × 1.25 for the large band.
    /// </summary>
    internal static double WingReward(int units,double ly,double ls)=>
        (float)(6*Math.Round(726_120.7+11_036.8*Math.Pow(Math.Max(0,ly),0.66)+36.661*Math.Pow(Math.Max(0,ls),0.7))*(units>WingUnitsHigh?WingLargeFactor:1));
    /// <summary>Commodity rewards of the official wing offers (26 options, 34..63 units).</summary>
    internal static readonly string[] WingRewardCommodities=["NeofabricInsulation","HydrogenFuel","SurvivalEquipment","MineralExtractors","Pesticides","CoolingHoses","Bertrandite","Uraninite",
        "Biowaste","Nanobreakers","WaterPurifiers","ReactiveArmour","ModularTerminals","Haematite","AquaponicSystems","NonLethalWeapons","Scrap","Semiconductors","AgronomicTreatment","InsulatingMembrane","Silver"];
    /// <summary>Options 2 and 3 of an offer before the material option replaces one (R reputation, I influence, C commodity), POLICY weights: the official offers without a material option.</summary>
    private static readonly (char Second,char Third,int Weight)[] WingLayouts=[('C','I',5),('R','C',5),('C','R',4),('I','R',3),('R','I',3)];
    /// <summary>
    /// The official wing option layout. EVIDENCE: option 1 credits = 1.1·#reward + 0.0385 × units × mean price + 10000 (51/51, within 1.2 credits); a reputation or influence option
    /// boosts to 30 and pays option 1 − 100000 × (30 − base) (45/45: −2,802,000); a commodity option pays option 1 − 10000 − units × mean (8/8 where the mean is known from a
    /// cargo of the same good), 34..63 units. A material option replaces one of 2 and 3 (<see cref="NativeMissionRewards"/>). One board draw, as <see cref="NativeDeliveryFamily.Options"/>.
    /// </summary>
    internal static List<NativeMissionOption> WingOptions(double reward,double reputation,int units,long mean,Func<int,byte[]> random)
    {
        var draw=BitConverter.ToUInt32(random(4));
        var first=Math.Round(1.1*reward+0.0385*units*mean+10_000);
        var boosted=first-100_000*(30-reputation);
        var commodity=WingRewardCommodities[draw%(uint)WingRewardCommodities.Length];var count=34+(int)((draw>>8)%30);
        NativeMissionOption Pick(char kind)=>kind switch
        {
            'R'=>new(){Credits=boosted,Reputation=30,Influence=reputation,Boost=1},
            'I'=>new(){Credits=boosted,Reputation=reputation,Influence=30,Boost=2},
            _=>new(){Credits=Math.Max(0,first-10_000-count*NativeMissionCommodities.Mean(commodity)),Reputation=reputation,Influence=reputation,Boost=3,Commodity=commodity,CommodityQuantity=count},
        };
        var pick=(int)((draw>>16)%(uint)WingLayouts.Sum(row=>row.Weight));
        var layout=WingLayouts[^1];
        foreach(var row in WingLayouts){if(pick<row.Weight){layout=row;break;}pick-=row.Weight;}
        return [new(){Credits=first,Reputation=reputation,Influence=reputation,Boost=0},Pick(layout.Second),Pick(layout.Third)];
    }
    internal static readonly (int Units,double Reputation,int RepFine,int Weight)[] FounderTiers=
        [(54,3.96,30,2),(67,3.96,30,2),(81,4.62,30,3),(99,5.28,40,1),(123,5.28,40,1),(147,5.94,40,8),(183,5.94,40,5),(220,5.94,40,1)];
    internal static readonly string[] WingCargo=["Algae","Animalmeat","Clothing","Cobalt","CropHarvesters","DomesticAppliances","EvacuationShelter","Fish","FoodCartridges","Gallite","Gold","Grain",
        "Landmines","Liquor","NonLethalWeapons","Palladium","Polymers","ProgenitorCells","ReactiveArmour","Semiconductors","SurvivalEquipment","SyntheticMeat","Tobacco","Tritium","Water","Wine"];
    internal static readonly string[] FounderCargo=["SyntheticMeat","PerformanceEnhancers","EvacuationShelter","ReactiveArmour","AgriculturalMedicines","FoodCartridges",
        "NonLethalWeapons","BasicMedicines","SurvivalEquipment"];

    public override string Key=>founder?"DeliveryFounder":"DeliveryWing";
    public override string Template=>founder?"Mission_Delivery":"Mission_DeliveryWing_Boom";
    public override ulong TemplateId=>founder?79969UL:79973UL;
    public override string ShortName=>founder?"DeliveryFounder":"DeliveryWing";
    public override int BoardPass=>5;
    public override string? InferredFrom=>"Delivery";
    /// <summary>The wing and founder names follow <see cref="TemplateFor"/> (their own rule), not the 79966 state names.</summary>
    public override string? PlacedStateName(NativeMissionOffer offer)=>founder?null:WingName(offer);
    /// <summary>
    /// The wing name at placement (stored on the offer). EVIDENCE: 51 official offers. `Mission_Delivery_Agriculture` (not `Mission_DeliveryWing_Agriculture`) 10/10 from a station whose largest
    /// economy is Agri, none from any other. INFERRED, the suffix follows the DESTINATION faction, not the giver: where the deliver-to faction's state or government is known it is
    /// CivilWar 2/2, Famine 3/4, Outbreak 1/1, Confederacy 2/2, Cooperative 1/1, Democracy 1/1, whereas the giver's government matched 0/10 of the government names. POLICY for what the
    /// captures do not settle: Boom 3/6 and War 0/3 known destinations (giver in that state 8/11 and 1/5), CivilUnrest (one offer, its destination not in that state when captured); the
    /// base `Mission_DeliveryWing` otherwise (6 offers). Precedence (from offers where two apply): crisis states, then government, then Boom and War. The ordered rule reproduces 31 of the
    /// 51 names; 25 of the 51 have an unknown destination faction, so the rest cannot be checked.
    /// </summary>
    private static string WingName(NativeMissionOffer offer)
    {
        static string Letters(string text)=>new(text.Where(char.IsAsciiLetter).ToArray());
        if(offer.GiverEconomy=="Agriculture")return AgricultureTemplate;
        var destination=Letters(offer.DestinationState);
        if(new[]{"CivilWar","Famine","Outbreak","CivilUnrest"}.FirstOrDefault(value=>value.Equals(destination,StringComparison.OrdinalIgnoreCase)) is {} crisis)return "Mission_DeliveryWing_"+crisis;
        if(offer.DestinationGovernment.Length>0&&Government(offer.DestinationGovernment) is "Democracy" or "Confederacy" or "Cooperative")return "Mission_DeliveryWing_"+Government(offer.DestinationGovernment);
        var giver=Letters(offer.GiverState);
        foreach(var state in new[]{"Boom","War"})
            if(state.Equals(destination,StringComparison.OrdinalIgnoreCase)||state.Equals(giver,StringComparison.OrdinalIgnoreCase))return "Mission_DeliveryWing_"+state;
        return "Mission_DeliveryWing";
    }
    /// <summary>EVIDENCE: the cargo is a good the giver station exports (51/51 wing offers, 80/80 solo offers, by the station's own export list). One drawn from the giver's market rows with
    /// stock and a price; the observed goods when the board has no market table. The live economy still replaces it (<see cref="NativeLiveBoard.Delivery"/>).</summary>
    protected override string PickCargo(NativeMissionContext context,uint draw)
    {
        if(founder)return base.PickCargo(context,draw);
        var sold=context.Economy?.Market(context.Market)?.Commodities.Where(row=>row.Supply>0&&row.BuyPrice>0&&NativeMissionCommodities.Ordinary(row.CommodityId)).OrderBy(row=>row.CommodityId).ToArray();
        return sold is {Length:>0}?NativeMissionCommodities.Symbol(sold[draw%(uint)sold.Length].CommodityId):base.PickCargo(context,draw);
    }
    public override string TemplateFor(NativeMissionOffer offer)
    {
        if(founder)return Template;
        if(offer.StateName is {} placed)return placed;
        // An offer placed before names were stored keeps the name it was served with.
        var state=new string(offer.GiverState.Where(char.IsAsciiLetter).ToArray());var government=Government(offer.GiverGovernment);
        return WingStates.FirstOrDefault(value=>value.Equals(state,StringComparison.OrdinalIgnoreCase)) is {} s?"Mission_DeliveryWing_"+s
            :WingGovernments.Contains(government)?"Mission_DeliveryWing_"+government:Template;
    }
    protected override (int Units,double Reputation,int RepFine,int Weight)[] TierTable=>founder?FounderTiers:[];
    protected override (int Units,double Reputation,int RepFine) DrawCargo(Func<int,byte[]> random)=>founder?base.DrawCargo(random):(WingUnits(BitConverter.ToUInt32(random(4))),WingReputation,WingRepFine);
    protected override List<NativeMissionOption> BuildOptions(double reward,double reputation,int units,long mean,Func<int,byte[]> random)=>
        founder?base.BuildOptions(reward,reputation,units,mean,random):WingOptions(reward,reputation,units,mean,random);
    /// <summary>EVIDENCE: "Boom,l" on every option of all 51 official wing offers, whatever the giver's state (givers in war, civil war, expansion, none).</summary>
    protected override string GiverStateEffect(NativeMissionOffer offer)=>founder?base.GiverStateEffect(offer):"Boom";
    protected override string[] CargoTable=>founder?FounderCargo:WingCargo;
    protected override double Reward(int units,double ly,double ls,long mean)=>founder?(float)(units*(800+0.3*mean+8*ly)):WingReward(units,ly,ls);
    protected override IEnumerable<EdServerMissionParam> RankParams(NativeMissionOffer offer)=>founder
        ?[new("$MISSIONUTIL_CONTRACT_Minimum_Rank;","g+$MissionUtil_Founder_Requirement;+8",14,1),RequiredTradeRank(offer)]
        :[RequiredTradeRank(offer.TradeRank)];
    /// <summary>Test mode: the wing load is <see cref="NativeMissionTestMode.WingCargoUnits"/> t (a partial collect and a second trip stay testable with a
    /// small rack); the founder delivery is an ordinary delivery (1..4 t).</summary>
    protected override int TestUnits(int units)=>founder?base.TestUnits(units):NativeMissionTestMode.WingCargoUnits;
    protected override IEnumerable<EdServerMissionParam> WingParams=>founder?[]
        :[new("","MissionUtil_Contract_WingRecommended",66,0),new("","MissionUtil_Contract_Wing_OnlyShareOne",67,0)];
}

/// <summary>
/// Mission_Assassinate wing template 79953 (short name "AssassinationWing", played solo). INFERRED family: 20 official board offers (EVIDENCE: the
/// 79936 offer with the wing hints 66/67 and "$MissionUtil_Contract_Required_Combat_Rank;" = "+b" (type 10) after the tips, 20/20; its variables
/// lack the repeated altDestinationStationSystemName) and no accepted run. Built from Assassinate 79936: graph, target spawn, merc coins, results.
/// </summary>
internal sealed class NativeAssassinationWingFamily:NativeAssassinateFamily
{
    public override string Key=>"AssassinationWing";
    public override ulong TemplateId=>79953;
    public override string ShortName=>"AssassinationWing";
    public override int BoardPass=>5;
    public override string? InferredFrom=>"Assassinate";
    protected override bool RepeatsAltSystem=>false;
    /// <summary>EVIDENCE: every official 79953 offer requires combat Elite, +8 (20/20 older corpus, 2/2 on 2026-11-07).</summary>
    protected override int Tier(uint draw)=>8;
    protected override bool EliteHint(NativeMissionOffer offer)=>false;
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
    [
        ..base.OfferParams(offer),
        new("","MissionUtil_Contract_WingRecommended",66,0),new("","MissionUtil_Contract_Wing_OnlyShareOne",67,0),
        EliteHintParam,
    ];
}

/// <summary>
/// Mission_PassengerVIP: template 80099 ("PassengerVIP") and the conflict template 80101 ("PassengerVIPConflict"), category 36, on the passenger
/// lounge. INFERRED families: 6 + 7 official lounge offers (EVIDENCE: params, variables, the VIP passenger record "seed+n+class+type+1+0", the
/// traits (type 56), type 55 "1.000000", reputation 2.64..3.30, q38 = the seconds left, 2..3 hours) and no accepted run. Built from
/// PassengerBulk 80094 (captured twice): cabins checked at accept, graph, timers, results; no redirect (its inbox text is template-specific).
/// <para>POLICY: the base variant (tourists, economy class 1, 2..6 passengers) for every giver; #reward ≈ 16 × the bulk fit; the VIP's wish list
/// (CommodityName) "Wine" × 3.</para>
/// <para>State variants (<see cref="StateVariants"/>): EVIDENCE (lounge of capture full-20261105-015004, 34 VIP offers; earlier corpus for the
/// _BOOM names): the official names, their passenger types (#passenger1Type ..._VIP) and cabin classes, and the variable list (19 names, identical
/// to the base variant's in every offer). Each name has the complete client localisation set of the served _CEO_BOOM name (build 334925, 83
/// keys, checked 2026-11-05); a name without it is never added. INFERENCE: the template id (80099 or 80101; the new offers are not field-decoded,
/// so both families use the same table). POLICY: the state mapping follows the name suffix (Boom → _BOOM, Expansion → _EXPANSION, War → _WAR,
/// CivilWar → _CIVILWAR); a giver in a matching state draws uniformly among the base and its state's variants, any other giver exactly as before;
/// 2..6 passengers (every one of the 34 official VIP counts); the tourist traits and wish list of the base variant.</para>
/// </summary>
internal class NativePassengerVipFamily(bool conflict):NativePassengerFamily
{
    internal static readonly PassengerVariant[] VipVariants=[new("Mission_PassengerVIP","Tourist",1,2,6,true,NativeMissionServices.InteractionUp,false,true,MinimumLevel:2,MaximumLevel:4)];
    internal static readonly PassengerVariant[] ConflictVariants=[VipVariants[0] with{MinimumLevel=7,MaximumLevel=8}];
    private static PassengerVariant Vip(string suffix,string type,params (int Class,int Weight)[] classes)
        =>VipVariants[0] with{Name="Mission_PassengerVIP_"+suffix,Type=type,CabinClass=classes[0].Class,Classes=classes.Length>1?classes:null};
    /// <summary>The official state names by giver state (see the class summary): name suffix, passenger type, cabin classes with their offer counts.</summary>
    internal static readonly IReadOnlyDictionary<string,PassengerVariant[]> StateVariants=new Dictionary<string,PassengerVariant[]>(StringComparer.OrdinalIgnoreCase)
    {
        // 2026-11-05: _CEO_BOOM 4 (class 3 ×3, class 2 ×1), _Criminal_BOOM 2 (class 2), _Tourist_BOOM 1 (class 2).
        // 2026-11-07 (capture full-20261107-105116): _Celebrity_BOOM 1 (MinorCelebrity, class 3).
        ["Boom"]=[Vip("CEO_BOOM","Business",(2,1),(3,3)),Vip("Criminal_BOOM","Criminal",(2,1)),Vip("Tourist_BOOM","Tourist",(2,1)),Vip("Celebrity_BOOM","MinorCelebrity",(3,1))],
        // _Explorer_EXPANSION 4 (class 1 ×2, class 2 ×2), _CEO_EXPANSION 1 (class 2). 2026-11-07: _Tourist_EXPANSION 1 (class 4).
        ["Expansion"]=[Vip("Explorer_EXPANSION","Explorer",(1,2),(2,2)),Vip("CEO_EXPANSION","Business",(2,1)),Vip("Tourist_EXPANSION","Tourist",(4,1))],
        // _Terrorist_WAR 3 (class 1), _Doctor_WAR 2 (class 1, 2), _General_WAR 1 (class 2), _Scientist_WAR 1 (class 1).
        ["War"]=[Vip("Terrorist_WAR","Terrorist",(1,1)),Vip("Doctor_WAR","Medical",(1,1),(2,1)),Vip("General_WAR","Soldier",(2,1)),Vip("Scientist_WAR","Scientist",(1,1))],
        // 2026-11-07 on 80099: _Doctor_CIVILWAR 1 (Medical, class 2), _Scientist_CIVILWAR 1 (class 3), _Terrorist_CIVILWAR 1 (class 1).
        ["CivilWar"]=[Vip("Doctor_CIVILWAR","Medical",(2,1)),Vip("Scientist_CIVILWAR","Scientist",(3,1)),Vip("Terrorist_CIVILWAR","Terrorist",(1,1))],
    };
    /// <summary>State names seen on one of the two templates only (2026-11-07), served only by that family: _HeadofState_CIVILWAR 1 (HeadOfState,
    /// class 4) on the conflict template 80101; _HeadofState_ELECTION 2 (HeadOfState, class 3) on 80099. Each has the complete 83-key localisation set.
    /// Not served: _Whistleblower_ELECTION (80101, PoliticalPrisoner): its passenger record is the wanted form "+1+1", which needs the wanted-VIP
    /// lifecycle (no accepted run), so it is not a pure name variant. The route network serves the wanted record on the Robigo run only (PASSENGER-ROUTES.md), opt-in.</summary>
    internal static readonly IReadOnlyDictionary<string,PassengerVariant[]> ConflictOnlyVariants=new Dictionary<string,PassengerVariant[]>(StringComparer.OrdinalIgnoreCase)
        {["CivilWar"]=[Vip("HeadofState_CIVILWAR","HeadOfState",(4,1))]};
    internal static readonly IReadOnlyDictionary<string,PassengerVariant[]> BaseOnlyVariants=new Dictionary<string,PassengerVariant[]>(StringComparer.OrdinalIgnoreCase)
        {["Election"]=[Vip("HeadofState_ELECTION","HeadOfState",(3,1))]};
    private IReadOnlyDictionary<string,PassengerVariant[]> OwnVariants=>conflict?ConflictOnlyVariants:BaseOnlyVariants;
    private PassengerVariant[] StateTable(string state)
    {
        var shared=StateVariants.TryGetValue(state,out var variants)?variants:[];
        return OwnVariants.TryGetValue(state,out var own)?[..shared,..own]:shared;
    }
    private PassengerVariant Levels(PassengerVariant variant)=>conflict?variant with{MinimumLevel=7,MaximumLevel=8}:variant;
    protected override PassengerVariant[] VariantsFor(string state)=>StateTable(state) is {Length:>0} extra?[..VariantTable,..extra.Select(Levels)]:VariantTable;
    protected override IEnumerable<PassengerVariant> KnownVariants=>VariantTable.Concat(StateVariants.Values.SelectMany(value=>value)
        .Concat(OwnVariants.Values.SelectMany(value=>value)).Select(Levels));
    internal static readonly double[] VipReputations=[2.64,2.97,3.30];
    internal static readonly string[] TouristTraits=["Cowardly","Indifferent","LVT","Carefree","Demanding"];
    internal const long VipSeconds=10_800;

    public override string Key=>conflict?"PassengerVIPConflict":"PassengerVIP";
    public override string Template=>"Mission_PassengerVIP";
    public override ulong TemplateId=>conflict?80101UL:80099UL;
    public override uint Category=>36;
    public override string ShortName=>conflict?"PassengerVIPConflict":"PassengerVIP";
    public override int BoardPass=>6;
    public override string? InferredFrom=>"Passengers";
    protected override PassengerVariant[] VariantTable=>conflict?ConflictVariants:VipVariants;
    protected override double[] ReputationTable=>VipReputations;
    protected override long DurationSeconds=>VipSeconds;
    /// <summary>Listed until shortly before it expires (q38 is the time left, not a listing time).</summary>
    protected override long ListingSeconds=>VipSeconds-1_200;
    protected override double OfferReward(int count,int cabinClass,double ly,double ls)=>Math.Round(16*Reward(count,cabinClass,ly,ls));
    /// <summary>"+1+1" for a route offer's wanted VIP (PASSENGER-ROUTES.md: EVIDENCE 13 of 90 official VIP offers), else "+1+0".</summary>
    protected override string RecordTail(NativeMissionOffer offer)=>offer.PassengerWanted?"+1+1":"+1+0";
    protected override bool Routed=>true;
    /// <summary>Test mode: one VIP passenger.</summary>
    protected override int TestPassengers(int count)=>NativeMissionTestMode.VipPassengers;
    /// <summary>POLICY (coordinator 2026-11-23, "test mode never shrinks pay"): PassengerVIP and PassengerVIPConflict price a test offer on the drawn 2..8
    /// passengers and the drawn (test-mode) destination and route factor; one VIP flies. The subclasses (VIP crisis, illegal evacuation return, Thargoid
    /// refugee VIP) keep their own test pricing.</summary>
    protected override bool TestKeepsDrawnPay=>Key is "PassengerVIP" or "PassengerVIPConflict";
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);
    /// <summary>EVIDENCE: the official order (options, record ×3, route, time, rank, 55, route tip, five traits, deliver-to, ThargoidWar tip).</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var record=PassengerRecord(offer);
        return
        [
            ..OptionParams(offer),new("",record,50,1),new("",record,51,1),new("",record,52,1),
            // EVIDENCE: the wanted VIP's only other difference from a plain offer (13/13): the type-41 warning, flag 1, after the records.
            ..(offer.PassengerWanted?new EdServerMissionParam[]{new("","MissionUtil_Contract_Passenger_Wanted",41,1)}:[]),..Goto(offer),
            new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
            new("$MissionUtil_Contract_GoTo_System;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
            new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
            TimeLeft(offer.Expiry),DangerParam(offer),new("","1.000000",55,1),new("","Mission_Route_Tip",40,0),
            ..TouristTraits.Select(trait=>new EdServerMissionParam($"Mission_VipTrait_{trait}_short",$"Mission_VipTrait_{trait}",56,0)),
            new("$MISSIONUTIL_CONTRACT_DELIVERTO;",offer.DestinationFactionName,1,1),new("","Mission_ThargoidWar_AvoidWarStates_Tip",40,0),
        ];
    }
    /// <summary>EVIDENCE: the official VIP variable list (13/13). POLICY values: the tourist location is the destination station.</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#passenger1Type=$MissionUtil_Passenger_Type_{offer.PassengerType}_VIP;:#passenger1Name=passengerNameSeed+{offer.PassengerSeed}+SeedEnd"
        +$":#passenger1Quantity={offer.PassengerCount}:#passenger1Cabin=$MissionUtil_Passenger_Cabin_Class{offer.CabinClass};"
        +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}"
        +$":#altDestinationStationName={offer.AltMarketName}:#altDestinationStationSystemName={offer.AltSystemName}:#AltDestinationSystemName={offer.AltSystemName}"
        +$":#TouristLocation01={offer.DestinationMarketName}:#TouristSystemName={offer.DestinationSystemName}:#CommodityName=$Wine_Name;:#CommodityQuantity=3"
        +$":#DestinationSystemName={offer.DestinationSystemName}"+Contact(offer);
}

/// <summary>
/// Mission_PassengerBulk_Evacuation_POLITICIAN_LEAVING (template 80095, category 35, short name "PassengerBulk_Evacuation"), on the passenger
/// lounge. INFERRED family: 2 official offers (EVIDENCE: the PassengerBulk param order and variables exactly, politicians in class-2 cabins,
/// 66..117 passengers, q38 a listing time as the bulk) and no accepted run. Built from PassengerBulk 80094 with its one variant and no redirect.
/// EVIDENCE (lounge of capture full-20261105-015004, 11 offers): cabin class 2 ×7 and class 1 ×4, drawn with those weights.
/// POLICY: #reward ≈ 3.9 × the bulk fit (the two official offers); 60..120 passengers for both classes (the official class-1 offers carried 215,
/// more than most local cabin fits seat).
/// </summary>
internal class NativePassengerEvacuationFamily:NativePassengerFamily
{
    internal static readonly PassengerVariant[] EvacuationVariants=
        [new("Mission_PassengerBulk_Evacuation_POLITICIAN_LEAVING","Politician",2,60,120,false,NativeMissionServices.InteractionUp,false,true,[(1,4),(2,7)],MinimumLevel:5,MaximumLevel:6)];
    public override string Key=>"PassengerEvacuation";
    public override string Template=>"Mission_PassengerBulk_Evacuation_POLITICIAN_LEAVING";
    public override ulong TemplateId=>80095;
    public override string ShortName=>"PassengerBulk_Evacuation";
    public override int BoardPass=>6;
    public override string? InferredFrom=>"Passengers";
    protected override PassengerVariant[] VariantTable=>EvacuationVariants;
    protected override double OfferReward(int count,int cabinClass,double ly,double ls)=>Math.Round(3.9*Reward(count,cabinClass,ly,ls));
    /// <summary>Every passenger of an evacuation is an evacuee (docs/MISSION-LOGIC-SPEC.md section 17): never into a war or crisis system (so never within its troubled giver system).</summary>
    internal override bool Evacuates=>true;
    /// <summary>
    /// Evacuations only from a system in a crisis (EVIDENCE: every captured evacuation offer was in a system with a War or Civil War faction; INFERRED for
    /// outbreak, famine, natural disaster, infrastructure failure, terrorist attack) or at Thargoid war (owner 2026-11-21), nothing drawn otherwise, and only
    /// towards calm systems. Live economy (liveBoard, docs/ECONOMY-LIVE.md section 5): its crisis factor and calm list. Without liveBoard the same gate from
    /// the pack's own states, skipped in the test mode (owner 2026-11-21, docs/MISSION-LOGIC-SPEC.md section 17; supersedes MISSION-REGISTRY PAX-02 "offers
    /// anywhere without liveBoard").
    /// </summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(context.Live is not {} live)return NativePassengerDestinationPolicy.EvacuationOrigin(context)?base.Generate(context,giver,ordinal):[];
        if(live.Evacuation<=0&&NativePassengerDestinationPolicy.Phase(context,context.System,context.SystemName) is null)return [];
        return base.Generate(context with{Destinations=live.Calm(context.Destinations)},giver,ordinal);
    }
    /// <summary>Live economy: the calm destinations, as <see cref="Generate"/> draws them.</summary>
    internal override IReadOnlyList<NativeMissionDestination> WarFallbackPool(NativeMissionContext context,IReadOnlyList<NativeMissionDestination> pool)=>
        context.Live is {} live?live.Calm(pool):pool;
    /// <summary>Live economy: the crisis factor of the giver system on top (war x1.25, civil war and outbreak x1.5, natural disaster x2; at most x4).</summary>
    protected override double ScaledReward(NativeMissionContext context,double reward)=>context.Live is {Evacuation:>0} live?Math.Round(reward*live.Evacuation):reward;
    /// <summary>The 80094 generation without this family's gate (the additive evacuation names decide their own).</summary>
    protected IEnumerable<NativeMissionOffer> BaseGenerate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>base.Generate(context,giver,ordinal);
    /// <summary>Test mode: two politicians (in the offer's class-1 or class-2 cabin).</summary>
    protected override int TestPassengers(int count)=>NativeMissionTestMode.EvacuationPassengers;
}
