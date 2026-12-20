using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_TW_RefugeeVIP (opt-in key "TWRefugeeVIP"; docs/TW-MISSIONS-SPEC.md section 5.6, registry THG-05 / TW-01): carry a refugee leader's party from a station under attack to a
/// station outside every war system, offered on the Thargoid tab of the ship board.
/// <para>EVIDENCE (client build 334925 localisation, read-only extract): the name has 168 own keys in EN and RU; the panel, failed-panel and _MissionComplete keys the 80099 chain
/// emits exist; the passenger type MissionUtil_Passenger_Type_Refugee_VIP exists.</para>
/// <para>INFERRED (no official TW offer or run exists any more): built from the VIP passenger 80099 (<see cref="NativePassengerVipFamily"/>, INFERRED from PassengerBulk 80094): the same
/// graph, cabin allocation, VIP passenger record, timers and destination turn-in. Since 2026-11-18 a lounge offer, category 36 (docs/TW-WAR-BOARDS-SPEC.md section 4): the lounge's
/// accept carries the "passenger" cabin context (captured for 80094), so the old ship-board risk (LIV-32) is gone and the family is in "all" and the group key.</para>
/// <para>POLICY: the template id is the analogue's (80099, spec 4.2); givers are stations the war list marks UnderAttack or Burning, the single state source of the board and of
/// EDO_TW_WORLD (<see cref="NativeThargoidWar.StationState"/>), so the rescue happens where the player sees the attack; the destinations are the board's pool (at most 8 systems within 50 ly) without
/// any listed system; a party of 4..12 (family and friends, owner 2026-11-18) in First or Luxury cabins; the reward is twice the 80099 fit (16 × the bulk fit), at most 25 M, with the far-station bonus every passenger family carries (<see cref="NativeFarStationReward"/>) × the war file's scale; no state names, no routes; no
/// redirect of the official chain (the keys exist but the VIP chain has none and the answer to its inbox was never captured; the server's own war redirect,
/// docs/TW-WAR-BOARDS-SPEC.md 16.3, uses its new-destination inbox when the destination enters the war); the USS pick-up branch (refugeeuss*, visituss) is not served (no spawn);
/// RPC87 and the penalty name the giver only (spec 4.6); the TW tip replaces the AvoidWarStates tip. Highest official reputation tier and a tier-5 material option. Test mode: a party of two, short expiry.</para>
/// </summary>
internal sealed class NativeTwRefugeeVipFamily:NativePassengerVipFamily
{
    /// <summary>Own pass after every other one (26 belongs to the shadow broker on development): opting it in only appends offers and moves no earlier draw.</summary>
    internal const int Pass=27;
    internal const string Name="Mission_TW_RefugeeVIP";
    /// <summary>POLICY (docs/TW-WAR-BOARDS-SPEC.md section 6.2; owner 2026-11-18: «не одни а с семьей или друзьями ... больше места в люкс и первом классе»): a party
    /// of 4..12 (the 80099 analogue: 2..6) in First (class 3, weight 2) or Luxury (class 4, weight 1) cabins. Test mode: <see cref="TestParty"/>.</summary>
    internal static readonly PassengerVariant[] TwVariants=[VipVariants[0] with{Name=Name,Type="Refugee",MinCount=4,MaxCount=12,CabinClass=3,Classes=[(3,2),(4,1)],CommodityOption=false,MinimumLevel=5,MaximumLevel=6}];
    /// <summary>POLICY: the credits are the 80099 fit × this factor (owner: «значительно больше денег»), at most <see cref="CreditCeiling"/> before the war file's scale.</summary>
    internal const double CreditFactor=2;
    internal const double CreditCeiling=25_000_000;
    /// <summary>Test mode: a party of two (one would not read as a family).</summary>
    internal const int TestParty=2;
    private static readonly double[] topReputation=[NativeTwPassengerEvacuationFamily.TopReputation];
    /// <summary>The lounge VIP category of the analogue (PassengerVIP 80099, 36; docs/TW-WAR-BOARDS-SPEC.md section 4).</summary>
    internal const uint LoungeCategory=36;
    private readonly uint category;
    /// <param name="category">The board category (production: <see cref="LoungeCategory"/>; 0 offers nothing).</param>
    internal NativeTwRefugeeVipFamily(uint category=LoungeCategory):base(false){this.category=category;}

    public override string Key=>"TWRefugeeVIP";
    public override string Template=>Name;
    public override uint Category=>category;
    public override string ShortName=>"TW_RefugeeVIP";
    /// <summary>A lounge offer since 2026-11-18 (docs/TW-WAR-BOARDS-SPEC.md section 4): the lounge's accept carries the cabin context (captured for 80094), which
    /// removes the ship-board accept risk that made this family a named-only opt-in; it now joins the group key and "all" (still nothing without EDO_TW_WAR).</summary>
    public override bool PassengerBoard=>true;
    public override int BoardPass=>Pass;
    public override string? InferredFrom=>"PassengerVIP";
    public override bool EngineerInvite=>false;
    public override NativeMissionRewardLayout? RewardLayout=>null;
    protected override PassengerVariant[] VariantTable=>TwVariants;
    /// <summary>The name follows the war, not the giver's pack state: the VIP state names (War, CivilWar, Boom, ...) never apply.</summary>
    protected override PassengerVariant[] VariantsFor(string state)=>TwVariants;
    protected override IEnumerable<PassengerVariant> KnownVariants=>TwVariants;
    /// <summary>A route destination would bypass the safe-destination filter of <see cref="Generate"/>.</summary>
    protected override bool Routed=>false;
    /// <summary>The party is evacuated (docs/MISSION-LOGIC-SPEC.md section 17): only calm systems outside the war, never the giver's own system.</summary>
    internal override bool Evacuates=>true;
    /// <summary>The ceiling applies after the far-station bonus and before the war file's scale (docs/TW-WAR-BOARDS-SPEC.md 6.2).</summary>
    protected override double ScaledReward(NativeMissionContext context,double reward)=>NativeThargoidWarFamilies.Scaled(context,Math.Min(CreditCeiling,reward));
    protected override double OfferReward(int count,int cabinClass,double ly,double ls)=>Math.Round(CreditFactor*base.OfferReward(count,cabinClass,ly,ls));
    protected override int TestPassengers(int count)=>TestParty;
    /// <summary>Test mode: First class only, so a quick test needs no luxury cabins; then the analogue's test re-pricing.</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        offer.CabinClass=3;
        return base.TestParameters(offer,settings,context);
    }
    protected override double[] ReputationTable=>topReputation;
    /// <summary>A material option of tier 5 (POLICY, docs/TW-WAR-BOARDS-SPEC.md section 6.2).</summary>
    internal override (int Tier,int Minimum,int Maximum)? WarMaterial(NativeMissionOffer offer)=>
        (5,NativeTwPassengerEvacuationFamily.MaterialMinimum,NativeTwPassengerEvacuationFamily.MaterialMaximum);
    /// <summary>Whether the war state gives this family a giver (station state UnderAttack or Burning in a listed system).</summary>
    internal static bool UnderAttack((NativeThargoidWarPhase Phase,NativeThargoidStationState Station) state)=>
        state.Station is NativeThargoidStationState.UnderAttack or NativeThargoidStationState.Burning;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(NativeThargoidWarFamilies.Giver(context,Category) is not {} state||!UnderAttack(state))return [];
        var war=context.War!;
        return base.Generate(context with{Destinations=context.Destinations.Where(value=>!war.IsWarSystem(value.System,value.SystemName,context.System)).ToArray()},giver,ordinal);
    }
    /// <summary>The 80094 cabin check; a refusal logs one line for live check LIV-32 (no accept path logs otherwise): whether the client sent the "passenger" cabin context on the ship board is the open question.</summary>
    public override string? Accepting(AccountState account,NativeMissionLedger ledger,NativeMission mission,EdServerMissionAccept accept,long now)
    {
        var refusal=base.Accepting(account,ledger,mission,accept,now);
        if(refusal is not null)DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","missions","tw.refugee.accept-refused","A Thargoid-war VIP passenger accept was refused.",
            new Dictionary<string,string?>{["mission"]=mission.MissionId.ToString(System.Globalization.CultureInfo.InvariantCulture),["reason"]=refusal,["cabinContext"]=accept.Context.Any(entry=>entry.Key.ToString()==ContextKey)?"present":"absent"});
        return refusal;
    }
    /// <summary>The 80099 param order without the AvoidWarStates tip, with the TW tip after the remaining tip.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
        NativeThargoidWarFamilies.WithWarTip(base.OfferParams(offer).Where(value=>value.Value.ToString()!=NativeThargoidWarFamilies.AvoidWarStatesTip));
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false)];
    public override IReadOnlyList<(ulong Faction,ulong Superpower,bool Giver)> PenaltyFactions(NativeMission mission)=>
        [(mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,true)];
}
