using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The Thargoid-war (Mission_TW_*) families served so far (docs/TW-MISSIONS-SPEC.md, order of section 7): TW_PassengerEvacuation, TW_Collect /
/// TW_CollectWing, TW_Rescue, TW_Delivery and TW_Massacre. Every one is INFERRED (the live game has no Thargoid war; no official TW offer can be captured any more),
/// opt-in only (its key, or the group key <see cref="GroupKey"/>), offered only when EDO_TW_WAR lists war systems (<see cref="NativeThargoidWar"/>:
/// by givers docked in a war system, or for TW_Delivery and TW_Massacre by givers near one).
/// <para>Board sections (docs/TW-WAR-BOARDS-SPEC.md section 4; owner 2026-11-18, softening the 2026-11-07 "Thargoid tab only" decision): each family lists in
/// its analogue's own captured category (kill 43, supply/rescue/aid 55, passengers in the lounge 35/36). The war file's <c>"boardTabs":"thargoid"</c> puts
/// the non-passenger families back into the Thargoid tab (<see cref="NativeThargoidWar.Category"/>, recorded on the offer: <see cref="NativeMissionOffer.TabCategory"/>).
/// Passenger families stay in the lounge either way: the lounge sends the cabin context on accept (captured), the ship board was never proven to.</para>
/// </summary>
internal static class NativeThargoidWarFamilies
{
    /// <summary>Group opt-in key (any case): every TW family (the OnFootAnalogy precedent).</summary>
    internal const string GroupKey="Thargoid";
    /// <summary>POLICY (spec 4.7): the shared TW tip, appended after the analogue's tips (its official position is UNKNOWN).</summary>
    internal const string WarTip="Mission_ThargoidWar_Tip";
    /// <summary>The captured passenger tip the TW evacuation drops (spec 4.7: an evacuation leaving a war system cannot carry it).</summary>
    internal const string AvoidWarStatesTip="Mission_ThargoidWar_AvoidWarStates_Tip";
    /// <summary>
    /// POLICY (docs/TW-WAR-BOARDS-SPEC.md section 6.4; owner maintainer 2026-11-22: «таргоидов только не делай дешевле - они реально ендгейм ... они должны хорошо платить и
    /// давать ресурсы на инженеринг с миссий на них»): the guaranteed engineering-material option of the Thargoid-war families that had none, as (tier, minimum,
    /// maximum units). Option 3 of the three-option offer, not deducted from the credits (as the evacuation's, 6.1), so no Thargoid credit reward is lowered.
    /// No official Thargoid-war offer can be captured any more: the tiers and quantities are POLICY, sized on the official 80001 massacre layout (25 of 30
    /// offers carry a material, 12..18 units, CAPTURE corpus v4) and the evacuation's 20..30, and kept high-grade (4..5) because the work is endgame.
    /// The hunt's tier follows the interceptor (Cyclops 4, Basilisk/Medusa/Hydra 5); the rescue follows the giver station like the evacuation (Alert 3,
    /// UnderAttack 4, Burning 5).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string,(int Tier,int Minimum,int Maximum)> MassacreMaterial=new Dictionary<string,(int,int,int)>
        {["Cyclops"]=(4,10,16),["Basilisk"]=(5,12,18),["Medusa"]=(5,16,24),["Hydra"]=(5,20,30)};
    internal static readonly (int Tier,int Minimum,int Maximum) CollectMaterial=(4,10,16),CollectWingMaterial=(5,16,24),DeliveryMaterial=(4,10,16),
        ReinforcementMaterial=(4,12,20);
    /// <summary>The station-state tier of the evacuation and the rescue (Alert 3, UnderAttack 4, Burning 5), read from the stored name.</summary>
    internal static int StationTier(string variant)=>variant.EndsWith("_Burning",StringComparison.Ordinal)?5:variant.EndsWith("_UnderAttack",StringComparison.Ordinal)?4:3;
    internal static bool Member(NativeMissionFamily family)=>family is NativeTwPassengerEvacuationFamily or NativeTwCollectFamily or NativeTwDeliveryShapeFamily or NativeTwMassacreFamily or NativeTwRefugeeVipFamily
        or NativeTwReinforcementFamily;
    private static int noWarLogged;
    /// <summary>
    /// The docked giver's war state, or null when the family offers nothing here: no category, no war list (logged once per process,
    /// "missions/tw.no-war-systems"), not a war system, or a station state without a TW giver. Draws nothing.
    /// </summary>
    internal static (NativeThargoidWarPhase Phase,NativeThargoidStationState Station)? Giver(NativeMissionContext context,uint category)=>
        Active(context,category)?context.War!.GiverState(context):null;
    /// <summary>
    /// Whether a TW family may offer at all on this board: it has its category and the war list names war systems (else false, logged once per
    /// process, "missions/tw.no-war-systems"). Draws nothing.
    /// </summary>
    internal static bool Active(NativeMissionContext context,uint category)
    {
        if(category==0)return false;
        if(context.War is {Configured:true})return true;
        if(Interlocked.Exchange(ref noWarLogged,1)==0)
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","missions","tw.no-war-systems","A Thargoid-war family is opted in but EDO_TW_WAR lists no war system: it offers nothing.",
                new Dictionary<string,string?>{["variable"]=NativeThargoidWar.Variable});
        return false;
    }
    /// <summary>
    /// Records the Thargoid tab on a non-passenger offer when the war file asks for it (<see cref="NativeThargoidBoardTabs.Thargoid"/>); the default
    /// sections leave the field 0, so the family's own category applies. No draw.
    /// </summary>
    internal static void Tab(NativeMissionContext context,NativeMissionOffer offer)
    {
        if(context.War is {BoardTabs:NativeThargoidBoardTabs.Thargoid})offer.TabCategory=NativeThargoidWar.Category;
    }
    /// <summary>The offer's recorded tab (<see cref="Tab"/>), else the family's own category.</summary>
    internal static uint CategoryOf(uint own,NativeMissionOffer offer)=>offer.TabCategory!=0?offer.TabCategory:own;
    /// <summary>The offer's reward × the war file's reward scale (POLICY spec 4.6; 1.0 by default, so the analogue's own fit).</summary>
    internal static double Scaled(NativeMissionContext context,double reward)=>
        context.War is {} war&&war.RewardScale!=1.0?Math.Round(reward*war.RewardScale):reward;
    /// <summary>The analogue's params with the TW tip inserted right after its last type-40 tip (none: appended).</summary>
    internal static IReadOnlyList<EdServerMissionParam> WithWarTip(IEnumerable<EdServerMissionParam> analogue)
    {
        var list=analogue.ToList();
        var last=list.FindLastIndex(value=>value.Type==40);
        list.Insert(last<0?list.Count:last+1,new("",WarTip,40,0));
        return list;
    }
}

/// <summary>
/// Mission_TW_PassengerEvacuation_{Alert,UnderAttack,Burning} (opt-in key "TWPassengerEvacuation"; spec section 5.1): carry refugees from a station of
/// a war system to a station outside every war system.
/// <para>EVIDENCE (client build 334925 localisation, read-only extract): the three names have the complete key set (57 own keys each, every
/// referenced text resolved in EN and RU); the panel (_name, _description, _FailedPanel_description) and _MissionComplete keys the analogue emits
/// exist; there is no NewDestinationInbox key, so the redirect stays off; passenger type Refugee exists.</para>
/// <para>INFERRED (no official TW offer or run exists any more): built from the evacuation 80095 (<see cref="NativePassengerEvacuationFamily"/>,
/// INFERRED from PassengerBulk 80094, captured end to end): the same objective graph, timers (failure at expiry − 1400 s), cabin allocation and
/// destination turn-in. Since 2026-11-18 a lounge offer, category 35 (docs/TW-WAR-BOARDS-SPEC.md section 4): the lounge's accept carries the "passenger"
/// cabin context (captured for 80094), which settles the old ship-board live check L1.</para>
/// <para>POLICY: the template id is the analogue's (80095, spec 4.2), short name "TW_PassengerEvacuation"; the name follows the giver's station
/// state (Normal in an Alert system → _Alert, UnderAttack → _UnderAttack, Burning → _Burning; Repairing: none); passengers of a client profession
/// (<see cref="Professions"/>), 20..120, cabin class 1; reward = 0.75 × the bulk fit × the war file's reward scale (owner 2026-11-18: lower credits), the highest
/// official reputation tier and a guaranteed material option (<see cref="WarMaterial"/>, docs/TW-WAR-BOARDS-SPEC.md section 6.1); RPC87 and the penalty name the giver only (spec 4.6);
/// the TW tip replaces the AvoidWarStates tip; no speed bonus, assassins, escape-pod or impatience inboxes. Test mode: two passengers, short expiry.</para>
/// </summary>
internal sealed class NativeTwPassengerEvacuationFamily:NativePassengerFamily
{
    /// <summary>Own board pass after every earlier one (spec 4.3): opting it in only appends offers and moves no earlier draw.</summary>
    internal const int Pass=15;
    internal const string Stem="Mission_TW_PassengerEvacuation_";
    /// <summary>The served names by giver station state (complete client key sets; spec 2.2).</summary>
    internal static readonly IReadOnlyDictionary<NativeThargoidStationState,string> Names=new Dictionary<NativeThargoidStationState,string>
        {[NativeThargoidStationState.Normal]=Stem+"Alert",[NativeThargoidStationState.UnderAttack]=Stem+"UnderAttack",[NativeThargoidStationState.Burning]=Stem+"Burning"};
    /// <summary>
    /// POLICY (docs/TW-WAR-BOARDS-SPEC.md section 6.1; owner 2026-11-18: «вывезите много людей разных профессий - нам нужен генератор названий из возможных»): the
    /// professions an evacuation draws, with weights. The title is the client's own (<c>$#passenger1Quantity; $#passenger1Type; need evacuation</c>) and the type is
    /// the client's group name <c>MissionUtil_Passenger_Type_&lt;Type&gt;</c> (CLIENT: passenger-types.json, EN and RU), so the "name generator" only chooses among
    /// client names. The client has no engineer passenger type.
    /// </summary>
    internal static readonly (string Type,int Weight)[] Professions=[("Refugee",4),("Business",2),("Tourist",2),("Medical",1),("Scientist",1),("AidWorker",1),("Security",1),("Explorer",1),("Politician",1)];
    /// <summary>POLICY live passenger counts (official bulk offers 14..80, CAPTURE; above 80 is POLICY); test mode: <see cref="NativeMissionTestMode.EvacuationPassengers"/>.</summary>
    internal const int LiveMinimum=20,LiveMaximum=120;
    /// <summary>POLICY: the credits are this share of the bulk fit (before: 3.9 × it, the 80095 fit; owner: lower credits, more materials, reputation and influence).</summary>
    internal const double CreditShare=0.75;
    /// <summary>POLICY: the highest official passenger reputation/influence tier (3.96..5.94, CAPTURE), always.</summary>
    internal const double TopReputation=5.94;
    /// <summary>POLICY material option: 20..30 units (official options 4..20, CAPTURE) at the station state's tier (Alert 3, UnderAttack 4, Burning 5).</summary>
    internal const int MaterialMinimum=20,MaterialMaximum=30;
    private static PassengerVariant Variant(string type)=>
        new(Stem+"Alert",type,1,LiveMinimum,LiveMaximum,false,NativeMissionServices.InteractionUp,false,true,MinimumLevel:5,MaximumLevel:6);
    /// <summary>One variant per profession, repeated by its weight (the analogue draws a variant uniformly); the name is set from the giver station afterwards.</summary>
    internal static readonly PassengerVariant[] TwVariants=[..Professions.SelectMany(profession=>Enumerable.Repeat(Variant(profession.Type),profession.Weight))];
    private static readonly double[] topReputation=[TopReputation];
    /// <summary>The lounge category of the bulk analogue (CAPTURE 80094, 35; docs/TW-WAR-BOARDS-SPEC.md section 4).</summary>
    internal const uint LoungeCategory=35;
    private readonly uint category;
    /// <param name="category">The board category (production: <see cref="LoungeCategory"/>; 0 offers nothing).</param>
    internal NativeTwPassengerEvacuationFamily(uint category=LoungeCategory){this.category=category;}

    public override string Key=>"TWPassengerEvacuation";
    public override string Template=>Stem+"Alert";
    public override ulong TemplateId=>80095;
    public override uint Category=>category;
    public override string ShortName=>"TW_PassengerEvacuation";
    /// <summary>A lounge offer (docs/TW-WAR-BOARDS-SPEC.md section 4): the lounge's accept carries the cabin context (captured for 80094).</summary>
    public override bool PassengerBoard=>true;
    public override int BoardPass=>Pass;
    public override string? InferredFrom=>"PassengerEvacuation";
    public override NativeMissionRewardLayout? RewardLayout=>null;
    protected override PassengerVariant[] VariantTable=>TwVariants;
    /// <summary>Every profession is evacuated (docs/MISSION-LOGIC-SPEC.md section 17): only calm systems outside the war, never the giver's own system.</summary>
    internal override bool Evacuates=>true;
    protected override double OfferReward(int count,int cabinClass,double ly,double ls)=>Math.Round(CreditShare*Reward(count,cabinClass,ly,ls));
    protected override double[] ReputationTable=>topReputation;
    /// <summary>The material tier by the giver station's state, read from the stored name (Alert 3, UnderAttack 4, Burning 5).</summary>
    internal override (int Tier,int Minimum,int Maximum)? WarMaterial(NativeMissionOffer offer)=>
        (NativeThargoidWarFamilies.StationTier(offer.Variant),MaterialMinimum,MaterialMaximum);
    protected override double ScaledReward(NativeMissionContext context,double reward)=>NativeThargoidWarFamilies.Scaled(context,reward);
    protected override int TestPassengers(int count)=>NativeMissionTestMode.EvacuationPassengers;
    /// <summary>The name for a giver state, or null (no evacuation from a Repairing station, nor from a Normal station outside an Alert system).</summary>
    internal static string? NameFor((NativeThargoidWarPhase Phase,NativeThargoidStationState Station) state)=>
        state.Station==NativeThargoidStationState.Normal&&state.Phase!=NativeThargoidWarPhase.Alert?null:Names.GetValueOrDefault(state.Station);
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeThargoidWarFamilies.Giver(context,Category) is not {} state||NameFor(state) is not {} name)yield break;
        var war=context.War!;
        var safe=context.Destinations.Where(value=>!war.IsWarSystem(value.System,value.SystemName,context.System)).ToArray();
        // The 80095 generation over the safe destinations; the drawn variant differs from the others by its name only, which follows the station.
        foreach(var offer in base.Generate(context with{Destinations=safe},giver,ordinal))
        {
            offer.Variant=name;
            yield return offer;
        }
    }
    /// <summary>The 80094/80095 param order without the AvoidWarStates tip, with the TW tip after the remaining ones.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
        NativeThargoidWarFamilies.WithWarTip(base.OfferParams(offer).Where(value=>value.Value.ToString()!=NativeThargoidWarFamilies.AvoidWarStatesTip));
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}

/// <summary>
/// Mission_TW_Collect_{Alert,UnderAttack,Recovery} (opt-in key "TWCollect") and Mission_TW_CollectWing_{Alert,UnderAttack,Repairing} ("TWCollectWing",
/// played solo; spec section 5.2): source N tonnes of a supply commodity and bring them to the giver in a war system.
/// <para>EVIDENCE (client build 334925 localisation): the six names have the complete key set (34 own keys each); the TW brief is the
/// Mission_Collect brief pair; the panel, failed-panel and _MissionComplete keys exist. Mission_TW_Collect_Repairing and
/// Mission_TW_CollectWing_Recovery have no client keys and are never served.</para>
/// <para>INFERRED: built from Collect 79954 / 79959 (<see cref="NativeCollectFamily"/>, INFERRED from Mining 80007): the giver-station hand-in graph,
/// the deliver-only cargo depot at the giver (partial hand-ins), the offer shape and variables, the turn-in and its results (giver only). The panel
/// and the hand-in carry the TW name (its own text set) instead of the base name.</para>
/// <para>POLICY: template ids the analogue's (spec 4.2), short names "TW_Collect" / "TW_CollectWing"; the name follows the giver's station state
/// (Normal in an Alert system → _Alert, UnderAttack → _UnderAttack, Repairing → _Recovery / wing _Repairing; Burning: none); the supply commodities
/// (OPEN: no source lists the official TW goods) are relief goods at Alert/UnderAttack and reconstruction goods at Repairing, each with a galactic
/// mean price; tonnage, reputation tiers and expiry as Collect; reward = the Collect fit × the war file's reward scale; a guaranteed material option (WarMaterial, docs/TW-WAR-BOARDS-SPEC.md section 6.4); the TW
/// tip after the analogue's tips. Test mode: 1..4 t (wing 6 t) and the short expiry.</para>
/// </summary>
internal sealed class NativeTwCollectFamily:NativeCollectFamily
{
    /// <summary>War supply contracts follow the war file, not the market.</summary>
    protected override bool LiveCollect=>false;
    /// <summary>Own board pass after every earlier one (spec 4.3).</summary>
    internal const int Pass=14;
    internal static readonly string[] SupplyCommodities=["AdvancedMedicines","BasicMedicines","FoodCartridges","Water","PowerGenerators","WaterPurifiers"];
    internal static readonly string[] RecoveryCommodities=["PowerGenerators","BuildingFabricators","StructuralRegulators","CeramicComposites","CMMComposite"];
    private static readonly Lazy<string[]> pricedSupply=new(()=>SupplyCommodities.Where(value=>NativeMissionCommodities.Mean(value)>0).ToArray()),
        pricedRecovery=new(()=>RecoveryCommodities.Where(value=>NativeMissionCommodities.Mean(value)>0).ToArray());
    private readonly bool wingTw;
    private readonly uint category;
    /// <summary>The Transport section of the Collect analogue (CAPTURE 79954, 55).</summary>
    internal const uint SectionCategory=55;
    /// <param name="category">The board category (production: <see cref="SectionCategory"/>; 0 offers nothing).</param>
    internal NativeTwCollectFamily(bool wing,uint category=SectionCategory):base(wing){wingTw=wing;this.category=category;}

    private string Stem=>wingTw?"Mission_TW_CollectWing_":"Mission_TW_Collect_";
    public override string Key=>wingTw?"TWCollectWing":"TWCollect";
    public override string Template=>Stem+"Alert";
    public override uint Category=>category;
    public override string ShortName=>wingTw?"TW_CollectWing":"TW_Collect";
    public override uint CategoryOf(NativeMissionOffer offer)=>NativeThargoidWarFamilies.CategoryOf(Category,offer);
    public override int BoardPass=>Pass;
    public override string? InferredFrom=>wingTw?"CollectWing":"Collect";
    public override NativeMissionRewardLayout? RewardLayout=>null;
    /// <summary>The guaranteed material option (docs/TW-WAR-BOARDS-SPEC.md section 6.4): tier 4 (wing 5).</summary>
    internal override (int Tier,int Minimum,int Maximum)? WarMaterial(NativeMissionOffer offer)=>
        wingTw?NativeThargoidWarFamilies.CollectWingMaterial:NativeThargoidWarFamilies.CollectMaterial;
    /// <summary>The name stored on the offer (<see cref="NativeMissionOffer.Variant"/>); the base name for an offer without one.</summary>
    public override string TemplateFor(NativeMissionOffer offer)=>offer.Variant.StartsWith(Stem,StringComparison.Ordinal)?offer.Variant:Template;
    protected override string HandInTemplate(NativeMissionOffer offer)=>TemplateFor(offer);
    /// <summary>The name for a giver state, or null (no supply contract from a Burning station, nor from a Normal station outside an Alert system).</summary>
    internal string? NameFor((NativeThargoidWarPhase Phase,NativeThargoidStationState Station) state)=>state.Station switch
    {
        NativeThargoidStationState.Normal when state.Phase==NativeThargoidWarPhase.Alert=>Stem+"Alert",
        NativeThargoidStationState.UnderAttack=>Stem+"UnderAttack",
        NativeThargoidStationState.Repairing=>Stem+(wingTw?"Repairing":"Recovery"),
        _=>null,
    };
    /// <summary>Every name this family can serve (the never-serve names are not among them).</summary>
    internal IEnumerable<string> Names=>[Stem+"Alert",Stem+"UnderAttack",Stem+(wingTw?"Repairing":"Recovery")];
    /// <summary>The Collect draws (commodity, tonnes, reputation tier) on the war-state commodity list.</summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeThargoidWarFamilies.Giver(context,Category) is not {} state||NameFor(state) is not {} name)yield break;
        var list=state.Station==NativeThargoidStationState.Repairing?pricedRecovery.Value:pricedSupply.Value;
        if(list.Length==0)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var commodity=list[Draw((uint)list.Length)];
        var units=wingTw?426+(int)Draw(1726):16+(int)Draw(75);
        var pick=(int)Draw((uint)Reputations.Sum(row=>row.Weight));var reputation=Reputations[^1].Reputation;
        foreach(var (value,weight) in Reputations){if(pick<weight){reputation=value;break;}pick-=weight;}
        var reward=NativeThargoidWarFamilies.Scaled(context,CollectReward(wingTw,units,commodity));
        var offer=new NativeMissionOffer
        {
            Family=Key,Expiry=context.Now+CollectOfferSeconds,BaseReward=reward,TradeRank=Math.Clamp(context.TradeRank,0,8),
            Options=CollectOptions(wingTw,reward,reputation,context.Random),CargoCommodity=commodity,CargoQuantity=units,Variant=name,
        };
        NativeThargoidWarFamilies.Tab(context,offer);
        yield return offer;
    }
    /// <summary>Test mode: 1..4 t (wing <see cref="NativeMissionTestMode.WingCargoUnits"/>) and the expiry; the reward is the scaled fit on the new tonnage.</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        var units=wingTw?NativeMissionTestMode.WingCargoUnits:NativeMissionTestMode.CargoUnits(offer.CargoQuantity);
        var reward=NativeThargoidWarFamilies.Scaled(context,CollectReward(wingTw,units,offer.CargoCommodity));
        offer.CargoQuantity=units;offer.BaseReward=reward;offer.Options=CollectOptions(wingTw,reward,offer.Options[0].Reputation,context.Random);
        return true;
    }
    /// <summary>The Collect param order with the TW tip after its tips.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>NativeThargoidWarFamilies.WithWarTip(base.OfferParams(offer));
}

/// <summary>
/// The Delivery-shaped Thargoid-war families (docs/TW-MISSIONS-SPEC.md section 5.3): TW_Rescue (<see cref="NativeTwRescueFamily"/>) and TW_Delivery
/// (<see cref="NativeTwDeliveryFamily"/>). Both are INFERRED from Delivery 79966 (<see cref="NativeDeliveryFamily"/>, captured end to end).
/// <para>EVIDENCE (client build 334925 localisation, read-only extract): the TW rescue and delivery key sets have no beaconscanned*, pirates* or
/// destination* keys (the signal chain of Rescue 80127) but have the gotcargo, missioncomplete, failure and lostcargo keys and a destination-station
/// brief: the Delivery shape (depot pick-up at the giver, drop-off and turn-in at the destination). The Delivery panel, failed panel and
/// _MissionComplete keys exist for all four names.</para>
/// <para>INFERRED: the 79966 objective graph, cargo depot, CheckPlayerCargo arming, turn-in readiness and abandon/expiry release, unchanged.</para>
/// <para>POLICY: the analogue's template id 79966 (spec 4.2); the Thargoid tab's category; board pass <see cref="Pass"/>; no 79966 state names (the
/// name is the family's own); reward = the 79966 fit with the far-station bonus (<see cref="NativeFarStationReward"/>: the destination is a station
/// with a known ls) × the war file's reward scale; a guaranteed material option (each family's <see cref="NativeMissionFamily.WarMaterial"/>,
/// docs/TW-WAR-BOARDS-SPEC.md section 6.4); RPC87 and the abandon penalty name the giver only (spec 4.6).</para>
/// </summary>
internal abstract class NativeTwDeliveryShapeFamily:NativeDeliveryFamily
{
    /// <summary>Pods and war aid follow the war file, not the market: the live economy never picks them.</summary>
    protected override bool LiveTrade=>false;
    /// <summary>Into or around war systems by design: the war never redirects them (docs/TW-WAR-BOARDS-SPEC.md 16.4).</summary>
    public override NativeWarRedirectKind WarRedirect=>NativeWarRedirectKind.None;
    /// <summary>
    /// Own board pass after every earlier one (spec 4.3; pass 16 is taken by the planetary rescue on development): opting either family in
    /// only appends offers and moves no earlier draw. TW_Rescue needs a giver inside a war system and TW_Delivery one outside, so on any board at
    /// most one of them draws.
    /// </summary>
    internal const int Pass=17;
    private readonly uint category;
    /// <summary>The Transport section of the Delivery analogue (CAPTURE 79966, 55).</summary>
    internal const uint SectionCategory=55;
    /// <param name="category">The board category (production: <see cref="SectionCategory"/>; 0 offers nothing).</param>
    protected NativeTwDeliveryShapeFamily(uint category){this.category=category;}
    public override ulong TemplateId=>79966;
    public override uint Category=>category;
    public override uint CategoryOf(NativeMissionOffer offer)=>NativeThargoidWarFamilies.CategoryOf(Category,offer);
    public override int BoardPass=>Pass;
    public override string? InferredFrom=>"Delivery";
    public override NativeMissionRewardLayout? RewardLayout=>null;
    /// <summary>Every name this family can serve (the absent names are not among them).</summary>
    internal abstract IReadOnlyList<string> Names{get;}
    /// <summary>The 79966 state names (Mission_Delivery_War, ...) are not TW names: the TW name is chosen by the family alone.</summary>
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    /// <summary>The name stored on the offer (<see cref="NativeMissionOffer.Variant"/>) when it is one of <see cref="Names"/>; else the base name.</summary>
    public override string TemplateFor(NativeMissionOffer offer)=>Names.Contains(offer.Variant)?offer.Variant:Template;
    protected override double ScaledReward(NativeMissionContext context,double reward)=>NativeThargoidWarFamilies.Scaled(context,reward);
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}

/// <summary>
/// Mission_TW_Rescue_{Alert,UnderAttack,Burning} (opt-in key "TWRescue"; spec section 5.3): take escape pods from a station of a war system (depot
/// pick-up at the giver) to a station outside every war system, and turn in there.
/// <para>EVIDENCE: the three names have their own key sets (33 / 39 / 39 keys, EN and RU). Mission_TW_Rescue_Burning_title references a text the
/// client lacks (Mission_TW_Burning_UnderAttack_Name); the spec's workaround (section 6) is never to emit that key. The 79966 graph emits no _title
/// key (the client has no Mission_Delivery_title either), so the name is served (live check L3 is run on it); MissionThargoidWarTests checks that no
/// reply names a Mission_TW_*_title key.</para>
/// <para>POLICY: the name follows the giver's station state (Normal in an Alert system → _Alert, UnderAttack → _UnderAttack, Burning → _Burning;
/// Repairing: none); cargo OccupiedCryoPod (OPEN: the official pod commodity is unknown; DamagedEscapePod is the alternative); 4..20 pods with the
/// 79966 reputation steps; no credit fine: the pods are mission cargo the commander never bought, so the cash fine is 0 everywhere it is read (offer,
/// depot, hold value, abandon i150, release) and the offer drops the fine param and Mission_Fine_Warning; the TW tip after the analogue's tips. Test
/// mode: 1..2 pods and the short expiry.</para>
/// </summary>
internal sealed class NativeTwRescueFamily:NativeTwDeliveryShapeFamily
{
    internal const string Stem="Mission_TW_Rescue_";
    internal const string Pod="OccupiedCryoPod",FineWarning="Mission_Fine_Warning";
    /// <summary>POLICY pod loads (4..20) with the 79966 base reputation steps; the reputation fine stays the depot's report only.</summary>
    internal static readonly (int Units,double Reputation,int RepFine,int Weight)[] PodTiers=[(4,3.96,30,3),(8,4.62,30,4),(12,5.28,40,4),(16,5.94,40,3),(20,5.94,40,2)];
    private static readonly string[] pods=[Pod];
    /// <summary>The served names by giver station state.</summary>
    internal static readonly IReadOnlyDictionary<NativeThargoidStationState,string> ByStation=new Dictionary<NativeThargoidStationState,string>
        {[NativeThargoidStationState.Normal]=Stem+"Alert",[NativeThargoidStationState.UnderAttack]=Stem+"UnderAttack",[NativeThargoidStationState.Burning]=Stem+"Burning"};
    private static readonly string[] names=[..ByStation.Values];
    internal NativeTwRescueFamily(uint category=SectionCategory):base(category){}

    public override string Key=>"TWRescue";
    public override string Template=>Stem+"Alert";
    public override string ShortName=>"TW_Rescue";
    internal override IReadOnlyList<string> Names=>names;
    protected override (int Units,double Reputation,int RepFine,int Weight)[] TierTable=>PodTiers;
    protected override string[] CargoTable=>pods;
    /// <summary>The guaranteed material option of the evacuation (docs/TW-WAR-BOARDS-SPEC.md section 6.4): the giver station's tier, 20..30 units.</summary>
    internal override (int Tier,int Minimum,int Maximum)? WarMaterial(NativeMissionOffer offer)=>
        (NativeThargoidWarFamilies.StationTier(offer.Variant),NativeTwPassengerEvacuationFamily.MaterialMinimum,NativeTwPassengerEvacuationFamily.MaterialMaximum);
    /// <summary>Test mode: 1..2 pods.</summary>
    protected override int TestUnits(int units)=>1+(int)((uint)units%2);
    /// <summary>The name for a giver state, or null (no rescue from a Repairing station, nor from a Normal station outside an Alert system).</summary>
    internal static string? NameFor((NativeThargoidWarPhase Phase,NativeThargoidStationState Station) state)=>
        state.Station==NativeThargoidStationState.Normal&&state.Phase!=NativeThargoidWarPhase.Alert?null:ByStation.GetValueOrDefault(state.Station);
    /// <summary>The 79966 generation over the destinations outside every war system, with the pods and no cash fine. Draws nothing when it offers nothing.</summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeThargoidWarFamilies.Giver(context,Category) is not {} state||NameFor(state) is not {} name)yield break;
        var war=context.War!;
        var safe=context.Destinations.Where(value=>!war.IsWarSystem(value.System,value.SystemName,context.System)).ToArray();
        foreach(var offer in base.Generate(context with{Destinations=safe},giver,ordinal))
        {
            offer.Variant=name;offer.CashFine=0;
            NativeThargoidWarFamilies.Tab(context,offer);
            yield return offer;
        }
    }
    /// <summary>The 79966 test parameters on the pod count, then no cash fine again.</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        var applied=base.TestParameters(offer,settings,context);
        offer.CashFine=0;
        return applied;
    }
    /// <summary>The 79966 params without the fine (type 44) and the fine warning, with the TW tip after the remaining tips.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
        NativeThargoidWarFamilies.WithWarTip(base.OfferParams(offer).Where(value=>value.Type!=44&&value.Value.ToString()!=FineWarning));
}

/// <summary>
/// Mission_TW_Delivery (opt-in key "TWDelivery"; spec section 5.3): carry an aid load from a giver outside the war to a station of a nearby war
/// system (depot pick-up at the giver, drop-off and turn-in at the destination).
/// <para>EVIDENCE: the client name has its own key set (34 keys, EN and RU: the TW_Collect suffixes plus killgotcargo); the brief is
/// Mission_DeliverGoods to the destination station; Mission_ThargoidWar_ContributeDestination_Tip exists.</para>
/// <para>POLICY (spec 4.4): the giver is in no listed system; the destination is a station of a listed Alert or Invasion system within the war file's
/// massacreRadiusLy of the giver (and, as for 79966, of another faction) whose station state is Normal or UnderAttack (an allow-list); cargo the TW_Collect relief
/// list (<see cref="NativeTwCollectFamily.SupplyCommodities"/>); the 79966 tiers and cash fine (the goods are the commander's load); the TW tip and
/// the contribute-destination tip after the analogue's tips. The "here:" form never offers it (its giver is always in the war system): a war file
/// naming a nearby system does. Test mode: the 79966 one (1..4 t, short expiry).</para>
/// </summary>
internal sealed class NativeTwDeliveryFamily:NativeTwDeliveryShapeFamily
{
    internal const string Name="Mission_TW_Delivery";
    internal const string ContributeTip="Mission_ThargoidWar_ContributeDestination_Tip";
    private static readonly string[] names=[Name];
    private static readonly Lazy<string[]> pricedSupply=new(()=>NativeTwCollectFamily.SupplyCommodities.Where(value=>NativeMissionCommodities.Mean(value)>0).ToArray());
    internal NativeTwDeliveryFamily(uint category=SectionCategory):base(category){}

    public override string Key=>"TWDelivery";
    public override string Template=>Name;
    public override string ShortName=>"TW_Delivery";
    internal override IReadOnlyList<string> Names=>names;
    protected override string[] CargoTable=>pricedSupply.Value;
    /// <summary>The guaranteed material option (docs/TW-WAR-BOARDS-SPEC.md section 6.4): tier 4.</summary>
    internal override (int Tier,int Minimum,int Maximum)? WarMaterial(NativeMissionOffer offer)=>NativeThargoidWarFamilies.DeliveryMaterial;
    /// <summary>A destination TW_Delivery may target (see the class summary): an allow-list of station states, Normal or UnderAttack
    /// (<see cref="NativeThargoidWar.SupplyTarget"/>), so no later state value can become a supply destination by default.</summary>
    internal static bool Target(NativeThargoidWar war,NativeMissionDestination destination,ulong boardSystem)=>
        destination.DistanceLy<=war.MassacreRadiusLy
        &&war.StationState(destination.System,destination.SystemName,destination.Market,destination.MarketName,boardSystem) is
            {Phase:NativeThargoidWarPhase.Alert or NativeThargoidWarPhase.Invasion,Station:var station}&&NativeThargoidWar.SupplyTarget(station);
    /// <summary>The 79966 generation over the war destinations, for a giver outside every war system. Draws nothing when it offers nothing.</summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(!NativeThargoidWarFamilies.Active(context,Category))yield break;
        var war=context.War!;
        if(war.IsWarSystem(context.System,context.SystemName,context.System)||CargoTable.Length==0)yield break;
        var targets=context.Destinations.Where(value=>Target(war,value,context.System)).ToArray();
        foreach(var offer in base.Generate(context with{Destinations=targets},giver,ordinal))
        {
            offer.Variant=Name;
            NativeThargoidWarFamilies.Tab(context,offer);
            yield return offer;
        }
    }
    /// <summary>The 79966 params with the TW tip and the contribute-destination tip after its tips.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var list=NativeThargoidWarFamilies.WithWarTip(base.OfferParams(offer)).ToList();
        list.Insert(list.FindIndex(value=>value.Value.ToString()==NativeThargoidWarFamilies.WarTip)+1,new("",ContributeTip,40,0));
        return list;
    }
}

/// <summary>
/// Mission_TW_Massacre_{Cyclops,Basilisk,Medusa,Hydra}_{Singular,Plural} (opt-in key "TWMassacre"; docs/TW-MISSIONS-SPEC.md section 5.4): destroy N Thargoid interceptors of
/// one type in a war system, then collect the reward at the giver.
/// <para>EVIDENCE (client build 334925 localisation): the eight names have complete key sets (Medusa_Singular has no CollectRewardInbox_001 body, so the massacre completion inbox is
/// not issued for it: NativeMassacreFamily.CollectInboxAbsent); there is no NavBeaconScanned key (see below); the Orthrus names do not exist and are never served; Scout is not served (no Scout kill tag is proven). Live test
/// 2026-11-08 16:37 UTC (rs98, the ax-cyclops test preset on this graph): the kill reached the server as npc/kill, a missions RPC85 PlayerKillsFactionShip with
/// stateChanged followed in the same second and a second RPC85 right after (the count, 4 → 16), and the mission was turned in at the giver (the game journal shows
/// MissionCompleted): the objective payload below (faction all-ones, tag = the type) and the 4 → 16 → giver chain are live-proven for the Cyclops; INFERRED for the other three types (same predicate).</para>
/// <para>INFERRED: the analogue is Massacre 80001 with the interceptor payload (faction all-ones, tag = type): the whole objective graph, including the emptied Traffic and PlayerEvent records of
/// the live-proven preset (zero spawns, zero events, so states 9/11 and the NavBeaconScanned inbox are unreachable; the spec's "not issued" wording was tightened to this live shape).</para>
/// <para>POLICY (spec 4.4, 4.6, 5.4; docs/TW-WAR-BOARDS-SPEC.md 4 and 5.1): template id 80001; category the Combat section (43; the war file may ask for the Thargoid tab); board pass <see cref="Pass"/>; types drawn by <see cref="TypeWeights"/>; offered by a giver inside a listed Alert or Invasion system for its own system, and to a giver outside every listed war system, for a listed Alert or Invasion system within
/// massacreRadiusLy, or in the "here:Invasion" test form for the current system; TargetType the client's MissionUtil_FactionTag_* keys (present in EN and RU); the target faction param names the
/// Thargoids (MissionUtil_FactionTag_Thargoid), not the local minor faction; reward = kills × the type's AX bond × 0.5 × the war file's reward scale (the bonds are paid separately by
/// npc/kill); required combat tiers Cyclops 4, Basilisk 5, Medusa 6, Hydra 7; Plural counts Cyclops 2..6, Basilisk 2..4, Medusa 2..3, Hydra 2; RPC87 and the penalty name the giver only;
/// no merc coins; rank ladder combat. Owner decision 2026-11-07: the mission SURVIVES ship death (no PlayerDies objective; the THG-16 rule is limited to the test presets). Test mode: kill count 1 (EDO_MASSACRE_KILLS honoured), the name follows the count.</para>
/// </summary>
internal sealed class NativeTwMassacreFamily:NativeMassacreFamily
{
    /// <summary>Own board pass after every earlier one (spec 4.3; 18..20 are taken): opting it in only appends offers and moves no earlier draw.</summary>
    internal const int Pass=21;
    internal const string Stem="Mission_TW_Massacre_";
    /// <summary>POLICY share of the AX bond value in the mission reward (spec 5.4).</summary>
    internal const double BondShare=0.5;
    /// <summary>The served interceptor types: required combat tier and Plural kill counts (POLICY, spec 5.4).</summary>
    internal static readonly (string Tag,int Rank,int[] Counts)[] Types=[("Cyclops",4,[2,3,4,5,6]),("Basilisk",5,[2,3,4]),("Medusa",6,[2,3]),("Hydra",7,[2])];
    private static readonly string[] names=[..Types.SelectMany(type=>new[]{Stem+type.Tag+"_Singular",Stem+type.Tag+"_Plural"})];
    /// <summary>Every name this family can serve (the absent and Scout names are not among them).</summary>
    internal static IReadOnlyList<string> Names=>names;
    /// <summary>POLICY (docs/TW-WAR-BOARDS-SPEC.md section 5.1): the draw weights of <see cref="Types"/> (Cyclops 6, Basilisk 2, Medusa 1, Hydra 1). Kill counting is
    /// live-proven only when the kill matches the objective's tag, and only for the Cyclops (THG-16), so most hunts name the Cyclops.</summary>
    internal static readonly int[] TypeWeights=[6,2,1,1];
    /// <summary>The index in <see cref="Types"/> of a pick below the weights' sum without <paramref name="skip"/> (-1: none skipped).</summary>
    internal static int Weighted(uint pick,int skip=-1)
    {
        var last=-1;
        for(var i=0;i<TypeWeights.Length;i++){if(i==skip)continue;last=i;if(pick<TypeWeights[i])return i;pick-=(uint)TypeWeights[i];}
        return last;
    }
    private readonly uint category;
    /// <summary>The Combat section of the Massacre analogue (CAPTURE 80001, 43).</summary>
    internal const uint SectionCategory=43;
    /// <param name="category">The board category (production: <see cref="SectionCategory"/>; 0 offers nothing).</param>
    internal NativeTwMassacreFamily(uint category=SectionCategory){this.category=category;}

    public override string Key=>"TWMassacre";
    /// <summary>The TW reward (kills x bond share x war scale) has no standing term: no Cordial x2.</summary>
    internal override double CapturedStanding(double standing)=>1.0;
    public override string Template=>Stem+"Cyclops_Singular";
    public override uint Category=>category;
    public override string ShortName=>"TW_Massacre";
    public override uint CategoryOf(NativeMissionOffer offer)=>NativeThargoidWarFamilies.CategoryOf(Category,offer);
    public override int BoardPass=>Pass;
    public override string? InferredFrom=>"Massacre";
    public override NativeMissionRewardLayout? RewardLayout=>null;
    /// <summary>The guaranteed material option (docs/TW-WAR-BOARDS-SPEC.md section 6.4): tier and units by the interceptor type (an unknown tag: the Cyclops row).</summary>
    internal override (int Tier,int Minimum,int Maximum)? WarMaterial(NativeMissionOffer offer)=>
        NativeThargoidWarFamilies.MassacreMaterial.TryGetValue(offer.TargetTag,out var row)?row:NativeThargoidWarFamilies.MassacreMaterial["Cyclops"];
    /// <summary>The hunt may also pay AX salvage (<see cref="NativeMissionRewards.WarSalvage"/>).</summary>
    internal override bool WarSalvage(NativeMissionOffer offer)=>true;
    /// <summary>Test mode: the current system's stations first (where the target is in the "here:Invasion" form).</summary>
    public override NativeMissionTestTarget TestTarget=>NativeMissionTestTarget.Station;
    public override string? InterceptorTarget(NativeMissionOffer offer)=>NativeMissionTestMode.IsInterceptorTag(offer.TargetTag)?offer.TargetTag:null;
    public override string TemplateFor(NativeMissionOffer offer)=>names.Contains(offer.Variant)?offer.Variant:Template;
    /// <summary>The template name for a type and a kill count (a count of one is the Singular text).</summary>
    internal static string NameFor(string tag,int kills)=>Stem+tag+(kills==1?"_Singular":"_Plural");
    /// <summary>POLICY: kills × the AX bond of the type × the bond share × the war file's reward scale.</summary>
    private static double Reward(NativeMissionContext context,string tag,int kills)=>NativeThargoidWarFamilies.Scaled(context,Math.Round(kills*NativeAxBonds.Values[tag]*BondShare));
    /// <summary>A destination TW_Massacre may target: a station of a listed Alert or Invasion system within massacreRadiusLy of the giver (spec 4.4); the "here:Invasion" form lists only the board's system.
    /// The station's own state is on an allow-list (<see cref="NativeThargoidWar.CombatTarget"/>): an Abandoned, Offline or BurningHuman station is never the named destination.</summary>
    internal static bool Target(NativeThargoidWar war,NativeMissionDestination destination,ulong boardSystem)=>
        destination.DistanceLy<=war.MassacreRadiusLy
        &&war.StationState(destination.System,destination.SystemName,destination.Market,destination.MarketName,boardSystem) is
            {Phase:NativeThargoidWarPhase.Alert or NativeThargoidWarPhase.Invasion,Station:var station}&&NativeThargoidWar.CombatTarget(station);
    /// <summary>Draws nothing when it offers nothing. A giver inside a listed system offers none (spec 4.4) except in the "here:Invasion" test form.</summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(!NativeThargoidWarFamilies.Active(context,Category))yield break;
        var war=context.War!;
        // docs/TW-WAR-BOARDS-SPEC.md section 5.1 (owner 2026-11-18: kill missions at the attacked stations): a giver inside a listed Alert or Invasion system
        // offers the hunt for its own system; a giver outside hunts in a listed system within massacreRadiusLy (spec 4.4).
        var phase=war.PhaseOf(context.System,context.SystemName,context.System);var inWar=phase is not null;
        if(inWar&&phase is not (NativeThargoidWarPhase.Alert or NativeThargoidWarPhase.Invasion))yield break;
        var targets=context.Destinations.Where(value=>Target(war,value,context.System)&&!FactionIdentity.IsSuperpower(value.Faction.Id)&&value.Faction.Name.Length is >0 and <=128
                &&(!inWar||(value.System&FactionIdentity.SystemMask)==(context.System&FactionIdentity.SystemMask)))
            .GroupBy(value=>value.System).Select(group=>group.First()).ToArray();
        if(targets.Length==0)yield break;
        (string Tag,int Rank,int[] Counts)[] types=context.Test?.InterceptorTag is {} tag?[..Types.Where(value=>value.Tag==tag)]:Types;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var start=Draw((uint)targets.Length);var first=-1;
        // Two offers of two different types (one with a single test-preset type): a war system has one target here, so a repeated type would be a clone.
        for(var i=0;i<2&&i<types.Length;i++)
        {
            var index=types.Length==Types.Length?Weighted(Draw((uint)(TypeWeights.Sum()-(first<0?0:TypeWeights[first]))),first):0;first=index;
            var type=types[index];var target=targets[(start+i)%targets.Length];
            var kills=KillOverride??(Draw(2)==0?1:type.Counts[Draw((uint)type.Counts.Length)]);
            var reward=Reward(context,type.Tag,kills);
            var commodity=NativeAssassinateFamily.RewardCommodities[Draw((uint)NativeAssassinateFamily.RewardCommodities.Length)];
            var quantity=34+(int)Draw(30);
            var offer=new NativeMissionOffer
            {
                Family=Key,Expiry=context.Now+(long)OfferSeconds,BaseReward=reward,Options=Options(reward,type.Rank,commodity,quantity),KillCount=kills,Variant=NameFor(type.Tag,kills),
                DestinationKind=target.Kind,DestinationMarket=target.Market,DestinationMarketName=target.MarketName,DestinationDistance=target.DistanceLs,
                DestinationSystem=target.System,DestinationSystemName=target.SystemName,DistanceLy=target.DistanceLy,
                DestinationFaction=target.Faction.Id,DestinationFactionName=target.Faction.Name,DestinationSuperpower=target.Faction.Superpower,
                TargetTag=type.Tag,CombatRank=type.Rank,
            };
            NativeThargoidWarFamilies.Tab(context,offer);
            yield return offer;
        }
    }
    /// <summary>Test mode: one kill unless <see cref="NativeMassacreFamily.KillCountVariable"/> is set; the expiry; the reward and the name follow the count.</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        var kills=KillOverride??1;
        var reward=Reward(context,offer.TargetTag,kills);
        var option=offer.Options[2];
        offer.KillCount=kills;offer.BaseReward=reward;offer.Variant=NameFor(offer.TargetTag,kills);
        offer.Options=Options(reward,offer.CombatRank,option.Commodity,option.CommodityQuantity);
        return true;
    }
    /// <summary>The 80001 params with the Thargoids as the target faction (the key form of the captured TargetType param, EVIDENCE: the client has the key) and the TW tip after the tips.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var list=NativeThargoidWarFamilies.WithWarTip(base.OfferParams(offer)).ToList();
        list[0]=new("$MISSIONUTIL_CONTRACT_TARGET_FACTION;","MissionUtil_FactionTag_Thargoid",0,1);
        return list;
    }
    /// <summary>The Thargoids are not a minor faction: the giver only (spec 4.6).</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];

    // ---------------------------------------------------------------- the hand-in at the giver (TEST 2026-11-20: no hand-in, only Abandon)
    // The hunt usually happens in the giver's own system (spec 5.1), so the commander re-docks at a station listener the client already knows and asks no
    // RPC89 for it: the giver VisitStation must arrive on an RPC86 (the generic turn-in push of every family, NativeMissionServices.TurnInStationPush: the voice
    // reply that enters Collect in the giver system lists the giver station). EVIDENCE for the shape: the war massacre 79989 (the same in-system
    // kill-then-collect graph, two official runs): RPC86 echoes the listeners the RPC85 named and lists the giver station even when empty.
    /// <summary>EVIDENCE (79989): RPC86 echoes the listeners the RPC85 named.</summary>
    public override bool ProgressEchoesListeners=>true;
    /// <summary>EVIDENCE (79989): the giver station, when named, is listed even without objectives.</summary>
    public override bool ProgressListsGiverStation=>true;
    // After the count the panel names the giver's station (EVIDENCE client 334925: every TW_Massacre name has "_CollectReward_description" =
    // Mission_CollectReward; the 79989 Collect panel uses that key): the Massacre default CompletedDescription since 2026-11-23.
}
