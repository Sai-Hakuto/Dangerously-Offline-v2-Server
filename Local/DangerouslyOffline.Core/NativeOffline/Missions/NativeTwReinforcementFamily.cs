using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// TW_Reinforcements (opt-in key "TWReinforcements", also in the group key "Thargoid" and "all"; docs/TW-WAR-BOARDS-SPEC.md section 6.3; owner maintainer 2026-11-18:
/// «доставке солдат из соседних систем в такие станции»; «доставить туда специалистов типа медиков или инженеров»): carry soldiers, medics, aid workers,
/// security staff or scientists from a station near the war <b>into</b> a station of a listed war system.
/// <para>EVIDENCE (client build 334925 localisation): <c>Mission_PassengerBulk_{SOLDIER,MEDICAL,AIDWORKER,SECURITY,SCIENTIST}_ARRIVING</c> each have the 44-key set
/// of the served POLITICIAN_ARRIVING (the title "N &lt;type&gt; Seeking Transport", EN and RU); they are names of the bulk template 80094 (captured end to end:
/// MEDICAL, AIDWORKER, SECURITY offers on official boards). The client has no engineer passenger type: Scientist stands in for the engineers.</para>
/// <para>INFERRED: the 80094 graph, cabins, timers and destination turn-in, unchanged, except objective 41 (below).</para>
/// <para>Objective 41 (CAPTURE: every passenger mission carries <c>PlayerArrivedInSystem2</c> → Fail with the system-state mask 0x1E00000000, states 33..36, and
/// <c>_Passenger_InvalidSystem_ThargoidWar</c>): EDO_TW_WORLD serves states 33/34/35 for the listed systems, so the client would likely fail an inbound passenger
/// mission on arrival (INFERRED). Every family now serves that objective with mask 0 (docs/TW-WAR-BOARDS-SPEC.md section 16.2). OPEN: owner test W5.</para>
/// <para>POLICY: lounge category 35 (the analogue's); board pass <see cref="Pass"/>; a giver outside every listed system; destinations: stations of a listed
/// Alert or Invasion system whose state is Normal or UnderAttack (<see cref="NativeThargoidWar.SupplyTarget"/>), or of a Recovery system whose state is Repairing
/// or Normal, within the war file's neighbourRadiusLy; professions by weight (Soldier 3, Medical 2, AidWorker 2, Scientist 2, Security 1); 12..60 passengers in
/// class 1; credits 1.5 × the bulk fit (war hazard) × the war file's scale; the highest official reputation tier; no route destinations (a route would bypass the
/// war filter); RPC87 and the penalty as 80094. Test mode: 1..2 passengers (the bulk rule).</para>
/// </summary>
internal sealed class NativeTwReinforcementFamily:NativePassengerFamily
{
    /// <summary>Own board pass after every other one (28 is the Power contracts'): opting it in only appends offers and moves no earlier draw.</summary>
    internal const int Pass=29;
    internal const string FamilyKey="TWReinforcements";
    internal const int LiveMinimum=12,LiveMaximum=60;
    internal const double CreditFactor=1.5;
    /// <summary>The served names and passenger types (client names, 44 keys each) with their draw weights.</summary>
    internal static readonly (string Name,string Type,int Weight)[] Specialists=
    [
        ("Mission_PassengerBulk_SOLDIER_ARRIVING","Soldier",3),("Mission_PassengerBulk_MEDICAL_ARRIVING","Medical",2),("Mission_PassengerBulk_AIDWORKER_ARRIVING","AidWorker",2),
        ("Mission_PassengerBulk_SCIENTIST_ARRIVING","Scientist",2),("Mission_PassengerBulk_SECURITY_ARRIVING","Security",1),
    ];
    private static PassengerVariant Variant((string Name,string Type,int Weight) row)=>
        new(row.Name,row.Type,1,LiveMinimum,LiveMaximum,false,NativeMissionServices.InteractionUp,false,true,MinimumLevel:5,MaximumLevel:6);
    private static readonly PassengerVariant[] distinct=[..Specialists.Select(Variant)];
    /// <summary>One variant per specialist, repeated by its weight (the analogue draws uniformly).</summary>
    internal static readonly PassengerVariant[] TwVariants=[..Specialists.SelectMany(row=>Enumerable.Repeat(Variant(row),row.Weight))];
    private static readonly double[] topReputation=[NativeTwPassengerEvacuationFamily.TopReputation];
    private readonly uint category;
    /// <param name="category">The board category (production: 35, the bulk analogue's lounge category; 0 offers nothing).</param>
    internal NativeTwReinforcementFamily(uint category=NativeTwPassengerEvacuationFamily.LoungeCategory){this.category=category;}

    public override string Key=>FamilyKey;
    /// <summary>Its destination is a war system by design (docs/TW-WAR-BOARDS-SPEC.md 16.3): never redirected away from it.</summary>
    public override NativeWarRedirectKind WarRedirect=>NativeWarRedirectKind.None;
    public override string Template=>Specialists[0].Name;
    public override ulong TemplateId=>80094;
    public override uint Category=>category;
    public override string ShortName=>"TW_Reinforcements";
    public override int BoardPass=>Pass;
    public override string? InferredFrom=>"Passengers";
    public override NativeMissionRewardLayout? RewardLayout=>null;
    /// <summary>The guaranteed material option (docs/TW-WAR-BOARDS-SPEC.md section 6.4): tier 4, in place of the influence option.</summary>
    internal override (int Tier,int Minimum,int Maximum)? WarMaterial(NativeMissionOffer offer)=>NativeThargoidWarFamilies.ReinforcementMaterial;
    /// <summary>The material option keeps the boosted influence of the influence option it replaces: no influence lever is lost.</summary>
    internal override bool WarMaterialKeepsInfluence=>true;
    protected override PassengerVariant[] VariantTable=>TwVariants;
    protected override PassengerVariant[] VariantsFor(string state)=>TwVariants;
    protected override IEnumerable<PassengerVariant> KnownVariants=>distinct;
    protected override bool Routed=>false;
    protected override double[] ReputationTable=>topReputation;
    protected override double OfferReward(int count,int cabinClass,double ly,double ls)=>Math.Round(CreditFactor*Reward(count,cabinClass,ly,ls));
    protected override double ScaledReward(NativeMissionContext context,double reward)=>NativeThargoidWarFamilies.Scaled(context,reward);
    /// <summary>The 80094 params without the AvoidWarStates tip (the destination is in the war by design), with the TW tip and the contribute-destination tip
    /// after the remaining tips (as TW_Delivery; review of slice 5).</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var list=NativeThargoidWarFamilies.WithWarTip(base.OfferParams(offer).Where(value=>value.Value.ToString()!=NativeThargoidWarFamilies.AvoidWarStatesTip)).ToList();
        list.Insert(list.FindIndex(value=>value.Value.ToString()==NativeThargoidWarFamilies.WarTip)+1,new("",NativeTwDeliveryFamily.ContributeTip,40,0));
        return list;
    }
    /// <summary>A destination this family may target (see the class summary). No draw.</summary>
    internal static bool Target(NativeThargoidWar war,NativeMissionDestination destination,ulong boardSystem)=>
        destination.DistanceLy<=war.NeighbourRadiusLy
        &&war.StationState(destination.System,destination.SystemName,destination.Market,destination.MarketName,boardSystem) is {} state
        &&(state.Phase is NativeThargoidWarPhase.Alert or NativeThargoidWarPhase.Invasion&&NativeThargoidWar.SupplyTarget(state.Station)
            ||state.Phase==NativeThargoidWarPhase.Recovery&&state.Station is NativeThargoidStationState.Repairing or NativeThargoidStationState.Normal);
    /// <summary>The 80094 generation over the war destinations, for a giver outside every listed system. Draws nothing when it offers nothing.</summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(!NativeThargoidWarFamilies.Active(context,Category))return [];
        var war=context.War!;
        if(war.IsWarSystem(context.System,context.SystemName,context.System))return [];
        var targets=context.Destinations.Where(value=>Target(war,value,context.System)).ToArray();
        return targets.Length==0?[]:base.Generate(context with{Destinations=targets},giver,ordinal);
    }
}
