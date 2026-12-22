using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;
using static DangerouslyOffline.Core.NativeMissionListener;

namespace DangerouslyOffline.Core;

/// <summary>
/// "OnFootStationDelivery" (OWNER REQUEST 2026-12-03: a delivery that needs no pick-up: the package is handed over at the station and taken to another
/// station): a concourse-terminal offer (Transportation tab) whose data package goes into the backpack on accept and is handed in at a mission terminal of
/// the destination station, an orbital station or a planetary port with a concourse in the same or a neighbour system.
/// <para>TEMPLATE (POLICY): Mission_Courier (79960, category 54). No on-foot template of client 334925 hands in at another station (every
/// Mission_OnFoot_* template targets a settlement or returns to the giver), and Mission_OnFoot_Delivery_Contact_MB names a contact person
/// ("Take a package to $#PilotName1;", "Meet with ...") that no station spawns. The courier texts fit with nothing false: "Deliver data to
/// &lt;station&gt; in the &lt;system&gt; system. The data will be stored on your computer ... You will receive your reward upon delivery."
/// EVIDENCE that the concourse lists category 54: the official Transportation-tab query asks for categories 46, 52, 53, 55 and 54
/// (<see cref="NativeOnFootBoardTabs"/>); no official concourse reply with a category-54 offer was captured (LIVE CHECK: the offer renders in the tab).</para>
/// <para>INFERRED from the courier (<see cref="NativeCourierFamily"/>: captured end to end): its objective graph, panel, options, variables, failure chain
/// and results. From the on-foot jobs: the accept from the humanoid listener with the giver station listed, the RPC84 s20 backpack row of the mission item
/// (80092's data row shape, with maintenance data for new offers), the hand-in on foot where the commander is
/// (no berthed ship) and the terminal hand-in VisitStation kind 2 with the mission type (the settlement families' giver hand-in).</para>
/// <para>POLICY rewards: option 1 = 1.1 × #reward + 10000 (the courier's captured rule) with #reward drawn so that option 1 is 56k..62k before premiums,
/// about 0.8 of the delivery contact's 72k..75k (no ground risk); the courier's far-station bonus and planetary premium on #reward. Opt-in with the
/// on-foot analogy group (board pass 9, "all").</para>
/// </summary>
internal sealed class NativeOnFootStationDeliveryFamily:NativeCourierFamily
{
    internal const string FamilyKey="OnFootStationDelivery",MissionType="MissionType_Delivery";
    /// <summary>POLICY #reward range (option 1 = 1.1 × #reward + 10000: 56.2k..61.7k before premiums).</summary>
    internal const int RewardLow=42_000,RewardHigh=47_000;
    /// <summary>POLICY: the courier's captured offer and mission lifetime (one day).</summary>
    internal const long OfferSeconds=24*3600;
    public override string Key=>FamilyKey;
    /// <summary>The courier base name only: the state names are ship-board evidence.</summary>
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>Template;
    public override string? InferredFrom=>"Courier";
    public override bool OnFootBoard=>true;
    public override int BoardPass=>NativeOnFootAnalogy.Pass;
    public override string OfferType=>MissionType;
    public override bool EngineerInvite=>false;
    /// <summary>The material option is ship-board courier evidence; the concourse offer keeps the three courier options.</summary>
    public override NativeMissionRewardLayout? RewardLayout=>null;
    /// <summary>A station destination is not a settlement: no settlement pin and no one-offer-per-settlement rule.</summary>
    internal override bool HoldsDestination=>false;
    /// <summary>EVIDENCE (every on-foot accept): RPC84 lists the giver station (empty) and the player listener.</summary>
    public override IReadOnlyList<NativeMissionListener> AcceptListeners{get;}=[GiverStation,Ship];
    /// <summary>EVIDENCE (on-foot jobs): RPC86 h148 0, b168 1.</summary>
    public override byte ProgressH148=>0;
    public override (bool B168,bool B169) ResultFlags(NativeMission mission)=>(true,false);
    /// <summary>EVIDENCE (on-foot offers): q38 is the offer's seconds left.</summary>
    public override ulong OfferTimeLimit(NativeMissionOffer offer,long now)=>(ulong)Math.Max(0,offer.Expiry-now);

    /// <summary>
    /// A destination of this job: a docking station with a concourse (pack service "Social Space"), a mission board and a medium or large pad
    /// (<see cref="NativeMissionFamily.Scoped"/>: the turn-in is at its terminal), never a settlement or megaship, never the giver station.
    /// </summary>
    internal static bool Destination(NativeMissionDestination value,ulong giverMarket)=>value.Concourse&&!value.Settlement&&value.Market!=giverMarket
        &&value.Kind is NativeMissionDestinationKind.Station or NativeMissionDestinationKind.Port&&value.MarketName.Length is >0 and <=128&&value.SystemName.Length is >0 and <=128;

    /// <summary>One offer per giver: a destination drawn among the concourse stations of the destination pool (the giver's system and its neighbours).</summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var candidates=context.Destinations.Where(value=>Destination(value,context.Market)).ToArray();
        if(candidates.Length==0)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        var destination=candidates[Draw((uint)candidates.Length)];
        var drawn=RewardLow+Draw(RewardHigh-RewardLow+1);
        var reward=context.VanillaLike?drawn:NativeMissionPads.Premium(NativeFarStationReward.Scale(drawn,destination.DistanceLs),destination.Surface);
        yield return new()
        {
            Family=Key,DeliveryDataId=NativeDeliveryData.Pick(Draw),Expiry=context.Now+OfferSeconds,BaseReward=reward,Options=Options(reward),TradeRank=Math.Clamp(context.TradeRank,0,8),
            DestinationPad=destination.Pad,DestinationKind=destination.Kind,DestinationMarket=destination.Market,DestinationMarketName=destination.MarketName,DestinationDistance=destination.DistanceLs,
            DestinationSystem=destination.System,DestinationSystemName=destination.SystemName,DistanceLy=destination.DistanceLy,
            DestinationFaction=destination.Faction.Id,DestinationFactionName=destination.Faction.Name,DestinationSuperpower=destination.Faction.Superpower,
        };
    }

    // ---------------------------------------------------------------- the package
    // Keep Mission_Courier's fixed variable list. The extra cargo line uses the same item token as contact offers.
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>
        [..base.OfferParams(offer),new("$MISSIONUTIL_CONTRACT_MICRORESOURCE_TYPE_GOODS;",$"${NativeDeliveryData.For(offer).Symbol}_Name; (1) ",2,1)];
    /// <summary>The package is carried in every live state (a relog serves it again, <see cref="NativeOnFootLocker.Served"/>); the hand-in removes it.</summary>
    internal override (string List,uint Id,int Quantity,long Value)? CarriedItem(NativeMission mission)=>
        PenaltyApplied(mission)?null:NativeDeliveryData.Row(mission);
    internal override bool NeedsItem(NativeMission mission)=>CarriedItem(mission) is not null;
    /// <summary>As 80092's accept: the item in the backpack datas with the mission id.</summary>
    public override string AcceptBackpack(NativeMission mission)=>NativeDeliveryData.Backpack(mission);

    /// <summary>The courier's objectives, with the hand-in at the destination's terminal: VisitStation kind 2 and the mission type (the on-foot hand-in).</summary>
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        if(spec.Class!=EdServerMissionObjectiveCodec.VisitStation)return base.Objective(mission,spec);
        var offer=mission.Offer;
        return EdServerMissionObjectiveCodec.WriteVisitStation(new()
        {
            Template=TemplateFor(offer),Params=[..CourierOptionParams(offer),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1),new("$MISSIONUTIL_CONTRACT_REWARD_OPTIONAL;","0.000000",45,1)],Kind=2,Category=Category,StationFaction=offer.DestinationFaction,ContactSeed=offer.ContactSeed,
            Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,TailWords=ContactWords(offer),
            MissionId=mission.MissionId,Market=offer.DestinationMarket,MissionType=MissionType,
        });
    }
}
