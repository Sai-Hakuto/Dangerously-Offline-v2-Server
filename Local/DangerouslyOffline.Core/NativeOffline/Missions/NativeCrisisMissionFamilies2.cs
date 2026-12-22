using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// The second batch of docs/MISSION-REGISTRY.md (section 9): fleet and blockade contracts, finding lost cargo at a signal and delivering it, covert smuggling, covert and legal assassinations, donations, mining,
/// surface scans, new passenger groups and round-trip sightseeing. Every family is opt-in (group key <see cref="GroupKey"/>), INFERRED (no live run; test T1 gates unseen names), carries the analogue's captured
/// template id, and sits on two board passes after every other one, so "all,-CrisisMissions2" keeps the live board byte-identical and a default board never changes. Each name is chosen once and stored on the offer.
/// <para>POLICY shared: at most one offer per giver and family; the giver (or destination) condition is skipped in the mission test mode; the offer bounds of passes 22/23 apply again here.</para>
/// </summary>
internal static class NativeCrisisMissions2
{
    internal const int ShipPass=24,LoungePass=25,LastPass=LoungePass;
    /// <summary>Group opt-in key (any case): every family of this batch (and its exclusion, "all,-CrisisMissions2").</summary>
    internal const string GroupKey="CrisisMissions2";
    internal static bool Member(NativeMissionFamily family)=>family.BoardPass is ShipPass or LoungePass;
    /// <summary>POLICY: an unconditional name shows only at the board's first giver and on one board in <paramref name="oneIn"/> (fixed per system and time bucket, no draw), so it stays rare.</summary>
    internal static bool Occasional(NativeMissionContext context,int ordinal,uint oneIn)=>NativeCrisisMissions.Test(context)||ordinal==0&&NativeCrisisMissions.BoardShare(context)%oneIn==0;
    /// <summary>The family's offer under a giver-selected name, at most <paramref name="take"/> per giver; null name: no offer. A shared shape that adds no draw before the base generation.</summary>
    internal static IEnumerable<NativeMissionOffer> Named(NativeMissionContext context,StarsystemFaction giver,IReadOnlyList<NativeStateVariants.Variant> variants,Func<IEnumerable<NativeMissionOffer>> generate,Action<NativeMissionOffer>? touch=null)
    {
        if(NativeStateVariants.Pick(context,giver,variants) is not {} name)yield break;
        foreach(var offer in generate().Take(1)){offer.Variant=name;touch?.Invoke(offer);yield return offer;}
    }
    /// <summary>The stored name when the variants list it, else the first.</summary>
    internal static string StoredName(IReadOnlyList<NativeStateVariants.Variant> variants,NativeMissionOffer offer)=>variants.Any(value=>value.Name==offer.Variant)?offer.Variant:variants[0].Name;
    /// <summary>A destination state selected by letters only and any case.</summary>
    internal static bool StateIs(string state,IEnumerable<string> states){var letters=new string(state.Where(char.IsAsciiLetter).ToArray());return states.Any(value=>value.Equals(letters,StringComparison.OrdinalIgnoreCase));}

    internal static NativeMissionFamily[] Families=>
    [
        new NativeCourierFleetFamily(),new NativeDeliveryFleetFamily(),new NativeCollectFleetFamily(),new NativeCourierBlockadeFamily(),
        new NativeDeliveryLostCargoFamily(),new NativeSmuggleCovertFamily(),new NativeAssassinateCovertFamily(),new NativeAssassinateLegalStateFamily(),
        new NativeAltruismStateFamily(),new NativeDonationStateFamily(),new NativeMiningStateFamily(),
        new NativePassengerGroupsLeavingFamily(),..NativePassengerArrivingFamily.All,new NativeSightseeingRolesFamily(),
    ];
}

/// <summary>COU-02 "CourierFleet": a second ordinary courier for a Federation or Empire giver, the base courier's second offer on 79960 (INFERRED from Courier; 23-key set). No rank gate (ranks are not in the board context). Reward: the base courier.</summary>
internal sealed class NativeCourierFleetFamily:NativeCourierFamily
{
    internal static readonly NativeStateVariants.Variant[] Variants=NativeStateVariants.Aligned("Mission_Courier");
    public override string Key=>"CourierFleet";
    public override string Template=>Variants[0].Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions2.StoredName(Variants,offer);
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
    public override string? InferredFrom=>"Courier";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        // POW-01: the Power contract takes this giver (one board, not two offers with the same title).
        if(NativePowerContracts.Takes(context,giver,"PowerCourier"))yield break;
        if(NativeStateVariants.Pick(context,giver,Variants) is not {} name)yield break;
        // The base generation's second offer, so the base courier's first offer keeps its destination.
        foreach(var offer in base.Generate(context,giver,ordinal).TakeLast(1)){offer.Variant=name;yield return offer;}
    }
}

/// <summary>COU-03 "CourierBlockade": Mission_Courier_Lockdown (the served name, an additional offer) to a station whose faction is in Lockdown (the text is about ending a lockdown; Pirate Attack does not fit it), reward x1.3 (POLICY). The base courier's hostile-ships warning already says the trip is risky. INFERRED from Courier.</summary>
internal sealed class NativeCourierBlockadeFamily:NativeCourierFamily
{
    internal const string Name="Mission_Courier_Lockdown";
    internal const double Premium=1.3;
    internal static readonly string[] States=["Lockdown"];
    public override string Key=>"CourierBlockade";
    public override string Template=>Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>Name;
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
    public override string? InferredFrom=>"Courier";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var test=NativeCrisisMissions.Test(context);
        NativeMissionDestination[] blocked=[..context.Destinations.Where(value=>value.Market!=context.Market&&(test||NativeCrisisMissions2.StateIs(value.State,States)))];
        if(blocked.Length==0)yield break;
        foreach(var offer in base.Generate(context with{Destinations=blocked},giver,ordinal).Take(1))
        {
            var reward=context.VanillaLike?offer.BaseReward:Math.Round(offer.BaseReward*Premium);
            offer.BaseReward=reward;offer.Options=Options(reward);
            yield return offer;
        }
    }
}

/// <summary>DEL-03 "DeliveryFleet": an ordinary delivery for a Federation or Empire giver, on Delivery 79966. No rank gate. INFERRED from Delivery. Reward: the 79966 fit.</summary>
internal sealed class NativeDeliveryFleetFamily:NativeDeliveryFamily
{
    internal static readonly NativeStateVariants.Variant[] Variants=NativeStateVariants.Aligned("Mission_Delivery");
    public override string Key=>"DeliveryFleet";
    public override string Template=>Variants[0].Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions2.StoredName(Variants,offer);
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
    public override string? InferredFrom=>"Delivery";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>NativePowerContracts.Takes(context,giver,"PowerDelivery")?[]:NativeCrisisMissions2.Named(context,giver,Variants,()=>base.Generate(context,giver,ordinal));
}

/// <summary>COL-02/COL-03 "CollectFleet": Mission_Collect for an aligned giver and _Industrial for an industrial station, on the Collect 79954 chain (INFERRED from Mining; 27-key set). Reward: the Collect fit.</summary>
internal sealed class NativeCollectFleetFamily():NativeCollectFamily(wing:false)
{
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeStateVariants.Aligned("Mission_Collect"),
        new("Mission_Collect_Industrial","Industrial",NativeStateVariants.Selector.Economy),
    ];
    public override string Key=>"CollectFleet";
    public override string Template=>Variants[0].Name;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions2.StoredName(Variants,offer);
    protected override string HandInTemplate(NativeMissionOffer offer)=>TemplateFor(offer);
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
    public override string? InferredFrom=>"Collect";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>NativeCrisisMissions2.Named(context,giver,Variants,()=>base.Generate(context,giver,ordinal));
}

/// <summary>
/// DEL-05 "DeliveryLostCargo": find a lost shipment at a signal source and deliver it to a station: Mission_Delivery_Scoop (and _Boom / _Bust / _CivilUnrest / _Outbreak for a giver in that state), on the Salvage 80130 graph with its template id and
/// category (the proven signal source and canisters; INFERRED: the name, the delivery leg and the turn-in at a station that is not the giver). The signal is in a nearby other system (the one <c>#startSystemName</c> names, "scan the nav beacon there"), the drop-off in another; the signal system is stored in the Alt* fields,
/// the drop-off in Destination* (the listener and turn-in rule of Delivery). The graph is Salvage's without its pirate inbox, traffic and bonus target (these names carry no such text); the cargo label inbox (_ScoopInbox) replaces the found-cargo pirate message, and the state 1 inbox is _BeaconScannedInbox_001. Reward: the salvage fit x 1.2 (POLICY).
/// Not depot cargo (the canisters are collected over the cargo bridge), so no pick-up is shown at the giver.
/// </summary>
internal sealed class NativeDeliveryLostCargoFamily:NativeSalvageFamily
{
    /// <summary>The commander must travel to the drop-off station: the board applies the far-star premium (NativeMissionPremiums).</summary>
    internal override NativeFarStarRule FarStar=>NativeFarStarRule.Destination;
    internal const string Base="Mission_Delivery_Scoop";
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeCrisisMissions.StateRows(Base,"Boom","Bust","CivilUnrest","Outbreak"),
    ];
    /// <summary>POLICY: the base name's share (one board in this many, first giver only).</summary>
    internal const uint BaseOneIn=4;
    /// <summary>POLICY (registry "base + search bonus").</summary>
    internal const double Premium=1.2;
    /// <summary>The goods of a shipment (a black box is not one; the signal table's own commodities, EVIDENCE from Salvage).</summary>
    internal static readonly string[] Goods=["ComercialSamples","EncriptedDataStorage"];
    internal const ushort ScoopInbox=14;
    public override string Key=>"DeliveryLostCargo";
    public override string Template=>Base;
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
    public override string? InferredFrom=>"Salvage";
    public override bool EngineerInvite=>false;
    public override NativeMissionRewardLayout? RewardLayout=>null;
    protected override string ObjectiveTemplate(NativeMissionOffer offer)=>TemplateFor(offer);
    protected override string SignalInboxText(NativeMissionOffer offer)=>TemplateFor(offer)+"_BeaconScannedInbox_001";
    /// <summary>The return panels carry the offer's description (no client key names the pirate step on these names).</summary>
    protected override string PiratePanelDescription(NativeMissionOffer offer)=>"";
    protected override (string Text,EdServerMissionParam[] Params) InboxContent(NativeMission mission,NativeMissionObjectiveSpec spec)=>
        spec.Index==ScoopInbox?(TemplateFor(mission.Offer)+"_ScoopInbox",[]):base.InboxContent(mission,spec);
    public override string TemplateFor(NativeMissionOffer offer)=>offer.Variant==Base||Variants.Any(value=>value.Name==offer.Variant)?offer.Variant:Base;
    protected override (ulong System,string Name) SignalSystem(NativeMissionOffer offer)=>(offer.AltSystem,offer.AltSystemName);
    protected override (ulong Market,string MarketName,double Distance,NativeMissionDestinationKind Kind,ulong System,string SystemName,ulong Faction) ReturnStation(NativeMissionOffer offer)=>
        (offer.DestinationMarket,offer.DestinationMarketName,offer.DestinationDistance,offer.DestinationKind,offer.DestinationSystem,offer.DestinationSystemName,offer.DestinationFaction);
    private static readonly IReadOnlyList<NativeMissionObjectiveSpec> graph=[..Build(new NativeSalvageFamily().Objectives)];
    private static IEnumerable<NativeMissionObjectiveSpec> Build(IReadOnlyList<NativeMissionObjectiveSpec> salvage)
    {
        foreach(var spec in salvage)
        {
            // No pirate step on these names: its inbox, its traffic and its bonus target have no client text here.
            if(spec.Class is Traffic or Assassinated||spec.Class==Inbox&&spec.State==Pirates)continue;
            yield return spec.Class==EdServerMissionObjectiveCodec.VisitStation&&spec.State==Return?spec with{Listener=NativeMissionListener.DestinationStation}:spec;
            // The cargo label after the recovered state's voice notification (t0) and its panel (t1).
            if(spec.Index==15&&spec.State==Recovered)yield return new(NativeMissionListener.Ship,ScoopInbox,2,Inbox,NativeMissionTransition.Progress,Recovered);
        }
    }
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>graph;
    /// <summary>No pirate step on these names: the return panel names no bonus target.</summary>
    protected override EdServerMissionParam[] ReturnPanelTarget(NativeMissionOffer offer)=>[];
    /// <summary>The hand-in is at a station other than the giver: as the Delivery drop-off VisitStation.</summary>
    protected override bool ReturnFlag15=>true;
    public override (ulong Market,ulong System) TurnInTarget(NativeMission mission)=>(mission.Offer.DestinationMarket,mission.Offer.DestinationSystem);
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var picked=NativeStateVariants.Pick(context,giver,Variants);
        if(picked is null&&!NativeCrisisMissions2.Occasional(context,ordinal,BaseOneIn))yield break;
        var name=picked??Base;
        NativeMissionDestination[] drops=[..context.Destinations.Where(value=>value.Market!=context.Market&&value.Faction.Id!=giver.Id&&!FactionIdentity.IsSuperpower(value.Faction.Id)&&value.Faction.Name.Length is >0 and <=128)];
        if(drops.Length==0)yield break;
        uint Draw(uint bound)=>BitConverter.ToUInt32(context.Random(4))%bound;
        foreach(var offer in base.Generate(context,giver,ordinal))
        {
            // The signal system is the destination Salvage drew; the drop-off a station of another system when the pool has one.
            var signal=(offer.DestinationSystem,offer.DestinationSystemName,offer.DestinationKind,offer.DestinationMarket,offer.DestinationMarketName);
            NativeMissionDestination[] away=[..drops.Where(value=>(value.System&FactionIdentity.SystemMask)!=(signal.DestinationSystem&FactionIdentity.SystemMask))];
            var pool=away.Length>0?away:drops;var drop=pool[Draw((uint)pool.Length)];
            offer.Variant=name;offer.CargoCommodity=Goods[Draw((uint)Goods.Length)];
            offer.PlayerEventName=null; // the owner's Thargoid signal test must not replace the shipment of this job
            offer.AltSystem=signal.DestinationSystem;offer.AltSystemName=signal.DestinationSystemName;offer.AltMarket=signal.DestinationMarket;offer.AltMarketName=signal.DestinationMarketName;offer.AlternateDestinationKind=signal.DestinationKind;
            offer.DestinationKind=drop.Kind;offer.DestinationMarket=drop.Market;offer.DestinationMarketName=drop.MarketName;offer.DestinationDistance=drop.DistanceLs;
            offer.DestinationSystem=drop.System;offer.DestinationSystemName=drop.SystemName;offer.DestinationFaction=drop.Faction.Id;offer.DestinationFactionName=drop.Faction.Name;offer.DestinationSuperpower=drop.Faction.Superpower;
            var reward=context.VanillaLike?offer.BaseReward:Math.Round(offer.BaseReward*Premium);var commodity=offer.Options[1];
            offer.BaseReward=reward;offer.Options=Options(reward,offer.CombatRank,commodity.Commodity,commodity.CommodityQuantity);
            yield return offer;
        }
    }
    /// <summary>The 80130 records (no associated faction: there is no pirate) with the drop-off station row after the signal system.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var list=base.OfferParams(offer).Where(value=>value.Type!=1).ToList();
        var after=list.FindIndex(value=>value.Type==22)+1;
        list.InsertRange(after,[new(NativeMissionDestinationText.Key("$MISSIONUTIL_CONTRACT_GOTO_STATION_DropOff;",offer.DestinationKind),$"$MissionUtil_Station:#StationName={offer.DestinationMarketName}; ($MISSIONUTIL_CONTRACT_DISTANCE_LS_VALUE:#targetDistance={F6(offer.DestinationDistance)};)",38,0),
            new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),new("$MISSIONUTIL_CONTRACT_DELIVERTO;",offer.DestinationFactionName,1,1)]);
        return list;
    }
    /// <summary>The 80130 list with the signal system in the start slots the client text reads (#startSystemName, #startStationSystemName) and the drop-off in the destination slots.</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#CommodityName=${offer.CargoCommodity}_Name;:#CommodityQuantity={offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)}"
        +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.AltSystemName}:#startStationSystemName={offer.AltSystemName}"
        +$":#altDestinationStationName={offer.DestinationMarketName}:#altDestinationStationSystemName={offer.DestinationSystemName}:#reward={F6(offer.BaseReward)}"
        +$":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}:#minorFaction={offer.DestinationFactionName}:#factionToKill={offer.DestinationFactionName}"
        +Contact(offer);
    /// <summary>The delivery shape's result: giver up, destination up (no pirate is down).</summary>
    public override IReadOnlyList<(ulong Faction,ulong Superpower,ulong System,bool Giver,bool Down)> TurnInFactions(NativeMission mission)=>
    [
        (mission.Offer.GiverFaction,mission.Offer.GiverSuperpower,mission.Offer.GiverSystem,true,false),
        (mission.Offer.DestinationFaction,mission.Offer.DestinationSuperpower,mission.Offer.DestinationSystem,false,false),
    ];
}

/// <summary>SMU-01 covert names "SmuggleCovert": covert smuggling names on the Smuggle 80142 chain (Mission_Smuggle_BLOPS and _Lockdown, _War, _Famine, _Outbreak by giver state; the base BLOPS name for a Dictatorship giver). Their plain description reads as the ordinary smuggling job (no #blopsdestination, a key this chain never sends). Reputation-only consequences (owner decision 4).</summary>
internal sealed class NativeSmuggleCovertFamily:NativeSmuggleWordingFamily
{
    private const string Blops="Mission_Smuggle_BLOPS";
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeCrisisMissions.StateRows(Blops,"Lockdown","War","Famine","Outbreak"),
        new(Blops,"Dictatorship",NativeStateVariants.Selector.Government),
    ];
    protected override IReadOnlyList<NativeStateVariants.Variant> Names=>Variants;
    public override string Key=>"SmuggleCovert";
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
}

/// <summary>ASS-02 "AssassinateCovert": Mission_Assassinate_Illegal_BLOPS_Bust / _CivilLiberty / _Election / _Famine by giver state and _Theocracy by government, the covert names on the illegal assassination 79941 (INFERRED from it). Consequences: the base chain's reputation only.</summary>
internal sealed class NativeAssassinateCovertFamily:NativeIllegalAssassinationFamily
{
    private const string Blops="Mission_Assassinate_Illegal_BLOPS";
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeCrisisMissions.StateRows(Blops,"Bust","CivilLiberty","Election","Famine"),
        new(Blops+"_Theocracy","Theocracy",NativeStateVariants.Selector.Government),
    ];
    public override string Key=>"AssassinateCovert";
    public override string Template=>Variants[0].Name;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions2.StoredName(Variants,offer);
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
    public override string? InferredFrom=>"AssassinateIllegal";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>NativeCrisisMissions2.Named(context,giver,Variants,()=>base.Generate(context,giver,ordinal));
}

/// <summary>ASS-01 "AssassinateLegalState": Mission_Assassinate_Legal_Bust / _CivilUnrest by giver state and _Communism / _Feudal by government, on Assassinate 79936 (INFERRED; 59-key set).</summary>
internal sealed class NativeAssassinateLegalStateFamily:NativeAssassinateFamily
{
    private const string Legal="Mission_Assassinate_Legal";
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeCrisisMissions.StateRows(Legal,"Bust","CivilUnrest"),
        new(Legal+"_Communism","Communism",NativeStateVariants.Selector.Government),new(Legal+"_Feudal","Feudal",NativeStateVariants.Selector.Government),
    ];
    public override string Key=>"AssassinateLegalState";
    public override string Template=>Variants[0].Name;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions2.StoredName(Variants,offer);
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
    public override string? InferredFrom=>"Assassinate";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>NativeCrisisMissions2.Named(context,giver,Variants,()=>base.Generate(context,giver,ordinal));
}

/// <summary>ALT-01 "AltruismState": Mission_Altruism_Famine / _Outbreak / _Bust / _CivilUnrest by giver state and _Theocracy by government, on Altruism 79934 (INFERRED; 13-key set). The reward stays reputation only.</summary>
internal sealed class NativeAltruismStateFamily:NativeAltruismFamily
{
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeCrisisMissions.StateRows("Mission_Altruism","Famine","Outbreak","Bust","CivilUnrest"),
        new("Mission_Altruism_Theocracy","Theocracy",NativeStateVariants.Selector.Government),
    ];
    public override string Key=>"AltruismState";
    public override string Template=>Variants[0].Name;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions2.StoredName(Variants,offer);
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
    public override string? InferredFrom=>"Altruism";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>NativeCrisisMissions2.Named(context,giver,Variants,()=>base.Generate(context,giver,ordinal));
}

/// <summary>ALT-02 "AltruismCreditsState": Mission_AltruismCredits_Famine / _Outbreak / _Bust / _CivilUnrest by giver state and _Educational at a High Tech station, on AltruismCredits 79935 (INFERRED; 13-key set). The reward stays reputation only.</summary>
internal sealed class NativeDonationStateFamily:NativeDonationFamily
{
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeCrisisMissions.StateRows("Mission_AltruismCredits","Famine","Outbreak","Bust","CivilUnrest"),
        new("Mission_AltruismCredits_Educational","HighTech",NativeStateVariants.Selector.Economy),
    ];
    public override string Key=>"AltruismCreditsState";
    public override string Template=>Variants[0].Name;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions2.StoredName(Variants,offer);
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
    public override string? InferredFrom=>"AltruismCredits";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>NativeCrisisMissions2.Named(context,giver,Variants,()=>base.Generate(context,giver,ordinal));
}

/// <summary>MIN-01 "MiningState": Mission_Mining_Boom / _Bust / _CivilLiberty by giver state, _Extraction at an extraction station and _Imperial for an Empire giver, on Mining 80007 (INFERRED; 9-key set). Reward: the Mining fit.</summary>
internal sealed class NativeMiningStateFamily():NativeMiningFamily(wing:false)
{
    internal static readonly NativeStateVariants.Variant[] Variants=
    [
        ..NativeCrisisMissions.StateRows("Mission_Mining","Boom","Bust","CivilLiberty"),
        new("Mission_Mining_Extraction","Extraction",NativeStateVariants.Selector.Economy),new("Mission_Mining_Imperial","Empire",NativeStateVariants.Selector.Allegiance),
    ];
    public override string Key=>"MiningState";
    public override string Template=>Variants[0].Name;
    public override string TemplateFor(NativeMissionOffer offer)=>NativeCrisisMissions2.StoredName(Variants,offer);
    protected override string HandInTemplate(NativeMissionOffer offer)=>TemplateFor(offer);
    public override int BoardPass=>NativeCrisisMissions2.ShipPass;
    public override string? InferredFrom=>"Mining";
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>NativeCrisisMissions2.Named(context,giver,Variants,()=>base.Generate(context,giver,ordinal));
}

/// <summary>PAX-01 "PassengerGroupsLeaving": new bulk groups leaving a giver in a matching state (aid workers, business people, political prisoners, rebels, celebrities), on PassengerBulk 80094 (INFERRED; 44-key sets). Reward: the bulk fit.</summary>
internal sealed class NativePassengerGroupsLeavingFamily:NativePassengerFamily
{
    private static PassengerVariant Row(string name,string type,int minimum=8,int maximum=40)=>new("Mission_PassengerBulk_"+name,type,1,minimum,maximum,false,NativeMissionServices.InteractionUp,false,true);
    private static readonly PassengerVariant Aid=Row("AIDWORKER_LEAVING","AidWorker"),Business=Row("BUSINESS_LEAVING","Business",6,24),Prisoner=Row("POLPRISONER_LEAVING","PoliticalPrisoner"),Rebel=Row("REBEL_LEAVING","Terrorist"),Celebrity=Row("CELEBRITY_LEAVING","MinorCelebrity",2,8);
    internal static readonly IReadOnlyDictionary<string,PassengerVariant[]> ByState=new Dictionary<string,PassengerVariant[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Famine"]=[Aid],["Outbreak"]=[Aid,Celebrity],["Bust"]=[Business,Celebrity],["CivilUnrest"]=[Rebel,Aid],["Lockdown"]=[Prisoner],["War"]=[Rebel],["CivilWar"]=[Rebel,Prisoner],
    };
    internal static readonly PassengerVariant[] All=[..ByState.Values.SelectMany(value=>value).Distinct()];
    public override string Key=>"PassengerGroupsLeaving";
    public override string Template=>All[0].Name;
    public override int BoardPass=>NativeCrisisMissions2.LoungePass;
    public override string? InferredFrom=>"Passengers";
    public override bool EngineerInvite=>false;
    protected override bool Routed=>false;
    protected override PassengerVariant[] VariantTable=>All;
    protected override PassengerVariant[] VariantsFor(string state)=>ByState.TryGetValue(state,out var variants)?variants:[All[0]];
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        if(!NativeCrisisMissions.Test(context)&&!ByState.ContainsKey(GiverState(context,giver)))yield break;
        foreach(var offer in base.Generate(context,giver,ordinal).Take(1))yield return offer;
    }
}

/// <summary>PAX-01/PAX-04 arrivals: a group travelling to a destination in a matching state (one instance per name, keys below; INFERRED from PassengerBulk 80094; 44-key sets). The medics are the served name under a new condition with a x1.2 premium (POLICY).</summary>
internal sealed class NativePassengerArrivingFamily(string key,string name,string type,string[] states,double premium):NativePassengerFamily
{
    private readonly PassengerVariant[] variants=[new("Mission_PassengerBulk_"+name,type,1,8,40,false,NativeMissionServices.InteractionUp,false,true)];
    internal static readonly NativePassengerArrivingFamily[] All=
    [
        new("PassengerMedicsArriving","MEDICAL_ARRIVING","Medical",["Outbreak","NaturalDisaster"],1.2),new("PassengerSoldiersArriving","SOLDIER_ARRIVING","Soldier",["War","CivilWar"],1),
        new("PassengerScientistsArriving","SCIENTIST_ARRIVING","Scientist",["Outbreak"],1),new("PassengerProtestersArriving","PROTESTOR_ARRIVING","Protester",["CivilUnrest","Lockdown"],1),
    ];
    internal string[] States{get;}=states;
    public override string Key=>key;
    public override string Template=>variants[0].Name;
    public override int BoardPass=>NativeCrisisMissions2.LoungePass;
    public override string? InferredFrom=>"Passengers";
    public override bool EngineerInvite=>false;
    protected override bool Routed=>false;
    protected override PassengerVariant[] VariantTable=>variants;
    protected override double ScaledReward(NativeMissionContext context,double reward)=>Math.Round(reward*premium);
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var test=NativeCrisisMissions.Test(context);
        NativeMissionDestination[] matching=[..context.Destinations.Where(value=>value.Market!=context.Market&&(test||NativeCrisisMissions2.StateIs(value.State,States)))];
        if(matching.Length==0)yield break;
        foreach(var offer in base.Generate(context with{Destinations=matching},giver,ordinal).Take(1))yield return offer;
    }
}

/// <summary>PAX-06 "SightseeingRoles": round-trip VIP tours by giver state (doctor, scientist, CEO, celebrity, tourist), never the wanted record form (owner decision: no Wanted from a mission), on the Sightseeing 80097 graph (INFERRED under these names; 106-key sets). A giver with a role table offers that role instead of the base name.</summary>
internal sealed class NativeSightseeingRolesFamily():NativeSightseeingFamily(conflict:false)
{
    private static SightseeingVariant Role(string suffix,string type,params (int Class,int Weight)[] classes)=>V(suffix,type,0,1,classes);
    internal static readonly IReadOnlyDictionary<string,SightseeingVariant[]> Roles=new Dictionary<string,SightseeingVariant[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Outbreak"]=[Role("Doctor_OUTBREAK","Medical",(2,1)),Role("Scientist_OUTBREAK","Scientist",(1,1))],
        ["Famine"]=[Role("Doctor_FAMINE","Medical",(2,1)),Role("Scientist_FAMINE","Scientist",(1,1))],
        ["Bust"]=[Role("CEO_BUST","Business",(3,1))],
        ["CivilUnrest"]=[Role("Doctor_CIVILUNREST","Medical",(2,1))],
        ["CivilWar"]=[Role("Scientist_CIVILWAR","Scientist",(1,1))],
        ["Boom"]=[Role("Celebrity_BOOM","MinorCelebrity",(4,1)),Role("Tourist_BOOM","Tourist",(1,1))],
    };
    protected override IReadOnlyDictionary<string,SightseeingVariant[]> States=>Roles;
    internal override SightseeingVariant[] VariantsOf(string state)=>Roles.TryGetValue(state,out var roles)?roles:[Roles["Outbreak"][0]];
    public override string Key=>"SightseeingRoles";
    public override string Template=>Roles["Outbreak"][0].Name;
    public override int BoardPass=>NativeCrisisMissions2.LoungePass;
    public override string? InferredFrom=>"Sightseeing";
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>
        NativeCrisisMissions.Test(context)||Roles.ContainsKey(GiverState(context,giver))?base.Generate(context,giver,ordinal):[];
}
