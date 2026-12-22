using System.Globalization;
using System.Numerics;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_Smuggle_Anarchy (template 80142, category 70, the board's Freelance tab, short name "SmuggleLong"; opt-in key "Smuggle"): carry a load of
/// illegal goods from the giver's station (cargo depot pick-up) to a station that prohibits them, without being scanned, then turn in there.
/// INFERRED family: the private corpus v4 holds 2 content-unique official board offers (EVIDENCE: Tobacco 72 t and PersonalWeapons 81 t; one reward
/// option written as plain flag-1 records (credits = #reward, reputation 1.995 / 2.66, influence 7.98 / 11.97); the cargo records of the delivery;
/// "$MissionUtil_Prohibited_Value:#prohibitingStation=&lt;destination&gt;;"; the "fb" reputation requirement; the FailOnScan, Illegal, Authority and Fine
/// warnings; the SilentRunning, Route and CargoLaden tips and "$MissionUtil_Contract_Dont_Get_Scanned;"; no fine record (type 44); q38 0; 36 h) and no
/// accepted run. Built from Delivery 79966 (captured end to end, live-verified offline): the same graph, cargo depot (collect at the giver, deliver at
/// the destination, partial trips), turn-in at the destination, results, and the abandon/failure rule (the cargo leaves the hold, undelivered
/// collected units are fined from the depot cash fine).
/// <para>FailOnScan (POLICY, stretch): the ship listener also carries a PlayerScanned objective (catalogue grammar: one bit, meaning UNKNOWN; written
/// as true) whose RPC85 fails the mission like the expiry Timeout. No official run shows whether this template issues PlayerScanned (registry 4.10,
/// OLD unit 14). EVIDENCE (live TEST 2026-11-22 19:45:55 UTC): the client fires it on a station cargo scan (journal "Scanned", ScanType Cargo); the
/// failure enters the shared failure chain (NativeMissionFailureChain; docs/missions/SMUGGLE-SCAN.md). Which scans count (any, or only the
/// authority's) is the client's decision: UNKNOWN.</para>
/// <para>POLICY: one offer per giver (a rare template); #reward = units × (2000 + 50·ly) (fit of the two offers: 1.27M at 330 ly, 1.72M at 374 ly); influence = 4 × reputation; any giver
/// (the official givers were Anarchy factions; the template name stays "_Anarchy"); the destination is a delivery destination of another faction
/// (the prohibition is shown, not checked); the captured microresource reward (MultimediaEntertainment ×1, 1 of 2 offers, in the one-option form) is
/// not served (<see cref="RewardLayout"/> none).</para>
/// </summary>
internal class NativeSmuggleFamily:NativeDeliveryFamily
{
    internal const string Scanned="PlayerScanned";
    internal static readonly (int Units,double Reputation,int RepFine,int Weight)[] SmuggleTiers=[(72,1.995,30,1),(81,2.66,40,1)];
    internal static readonly string[] SmuggleCargo=["Tobacco","PersonalWeapons"];
    /// <summary>POLICY 36 hours (both official offers).</summary>
    internal const long SmuggleOfferSeconds=36*3600;

    public override string Key=>"Smuggle";
    /// <summary>Its own graph; contraband is not redirected by the war (docs/TW-WAR-BOARDS-SPEC.md 16.4).</summary>
    public override NativeWarRedirectKind WarRedirect=>NativeWarRedirectKind.None;
    /// <summary>POLICY (owner 2026-11-08, "smuggling into it"): the destination faction is the one worked against (with liveImpact).</summary>
    public override bool ActsAgainst(NativeMission mission,ulong faction)=>faction==mission.Offer.DestinationFaction&&faction!=mission.Offer.GiverFaction;
    public override bool IllegalWork=>true;
    public override string Template=>"Mission_Smuggle_Anarchy";
    /// <summary>One template name for every giver (the Delivery state names are not smuggling names).</summary>
    public override string TemplateFor(NativeMissionOffer offer)=>Template;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override ulong TemplateId=>80142;
    public override uint Category=>70;
    public override string ShortName=>"SmuggleLong";
    public override int BoardPass=>8;
    public override string? InferredFrom=>"Delivery";
    public override NativeMissionRewardLayout? RewardLayout=>null;
    protected override (int Units,double Reputation,int RepFine,int Weight)[] TierTable=>SmuggleTiers;
    protected override string[] CargoTable=>SmuggleCargo;
    protected override double Reward(int units,double ly,double ls,long mean)=>Math.Round(units*(2000+50*ly));
    private static readonly IReadOnlyList<NativeMissionObjectiveSpec> objectives=
        [..NativeDeliveryFamily.Graph,new(NativeMissionListener.Ship,22,7,Scanned,NativeMissionTransition.Fail)];
    /// <summary>The 79966 objectives plus the PlayerScanned failure (POLICY, see the class summary).</summary>
    public override IReadOnlyList<NativeMissionObjectiveSpec> Objectives=>objectives;

    // ---------------------------------------------------------------- offers
    /// <summary>The single official option: credits = #reward, the tier's reputation, influence 4 × reputation.</summary>
    internal static List<NativeMissionOption> Single(double reward,double reputation)=>
        [new(){Credits=reward,Reputation=reputation,Influence=Math.Round(4*reputation,6),Boost=0}];
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>Adjusted(context,giver,ordinal).Take(1);
    /// <summary>Contraband is not market trade: the live economy never picks it.</summary>
    protected override bool LiveTrade=>false;
    private IEnumerable<NativeMissionOffer> Adjusted(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        foreach(var offer in base.Generate(context,giver,ordinal))
        {
            offer.Expiry=context.Now+SmuggleOfferSeconds;offer.Options=Single(offer.BaseReward,offer.Options[0].Reputation);
            yield return offer;
        }
    }
    /// <summary>Test mode: 1..4 t and the expiry; #reward, the cash fine and the option are the family's formulas on the new tonnage.</summary>
    public override bool TestParameters(NativeMissionOffer offer,NativeMissionTestMode settings,NativeMissionContext context)
    {
        TestExpiry(offer,settings,context);
        var units=NativeMissionTestMode.CargoUnits(offer.CargoQuantity);var mean=NativeMissionCommodities.Mean(offer.CargoCommodity);
        var reward=context.VanillaLike?Reward(units,offer.DistanceLy,offer.DestinationDistance,mean):PricedReward(units,offer.DistanceLy,offer.DestinationDistance,mean,NativeMissionPads.Surface(offer));
        offer.CargoQuantity=units;offer.BaseReward=reward;offer.CashFine=checked(units*mean);offer.Options=Single(reward,offer.Options[0].Reputation);
        return true;
    }
    private static EdServerMissionParam[] Option(NativeMissionOffer offer)=>
    [
        new("$MISSIONUTIL_CONTRACT_REWARD;",F6(offer.Options[0].Credits),3,1),
        new("$MissionUtil_Reputation_Effect;",F6(offer.Options[0].Reputation),34,1),
        new("$MissionUtil_Influence_Effect;",F6(offer.Options[0].Influence),35,1),
    ];
    private static EdServerMissionParam[] Cargo(NativeMissionOffer offer)=>
    [
        new("$MISSIONUTIL_CONTRACT_CARGO_TYPE;",$"{offer.CargoCommodity},$MissionUtil_Contract_CargoMissionCriticalWrapper:#commodity=${offer.CargoCommodity}_Name;; ({offer.CargoQuantity}) ",29,1),
        new("$MISSIONUTIL_CONTRACT_REQUIRED_CARGO_SPACE;",offer.CargoQuantity.ToString(CultureInfo.InvariantCulture),8,1),
        new("",$"{offer.CargoCommodity}:{offer.CargoQuantity}:mission:clean:true",74,1),
    ];
    /// <summary>EVIDENCE: the official order (2/2; the material records of one offer are not served).</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var option=Option(offer);
        return
        [
            option[0],..Cargo(offer),
            new("$MissionUtil_Contract_Other;",$"$MissionUtil_Prohibited_Value:#prohibitingStation={offer.DestinationMarketName};",2,0),
            new("$MISSIONUTIL_CONTRACT_DELIVERTO;",offer.DestinationFactionName,1,1),
            Station("$MISSIONUTIL_CONTRACT_GOTO_STATION;",offer.DestinationMarketName,offer.DestinationDistance,offer.DestinationKind),
            new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
            new("$MissionUtil_Contract_GoTo_System;",$"{offer.DestinationSystemName} ($MISSIONUTIL_CONTRACT_DISTANCE_VALUE:#targetDistance={F6(offer.DistanceLy)};)",39,0),
            new(new EdServerMissionText([0xA3]),Latin1Pound(offer.DestinationSystem.ToString(CultureInfo.InvariantCulture),offer.DestinationSystemName),22,0),
            TimeLeft(offer.Expiry),
            RequiredTradeRank(offer),
            NativeMassacreVariantFamily.Reputation("fb"),
            option[1],option[2],
            new("","Mission_FailOnScan_Warning",41,0),new("","Mission_Illegal_Warning",41,0),new("","Mission_Authority_Warning",41,0),new("","Mission_Fine_Warning",41,0),
            new("","Mission_SilentRunning_Tip",40,0),new("","Mission_Route_Tip",40,0),
            new("$MissionUtil_Contract_Other;","$MissionUtil_Contract_Dont_Get_Scanned;",2,1),
            new("","Mission_CargoLaden_Tip",40,0),
        ];
    }
    /// <summary>EVIDENCE: the official variable list (2/2, in order). POLICY: the alternative station is the destination.</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#CommodityName=${offer.CargoCommodity}_Name;:#CommodityQuantity={offer.CargoQuantity}:#destinationStationName={offer.DestinationMarketName}"
        +$":#destinationStationSystemName={offer.DestinationSystemName}:#reward={F6(offer.BaseReward)}"
        +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#altDestinationStationName={offer.DestinationMarketName}:#altDestinationStationSystemName={offer.DestinationSystemName}"+Contact(offer);

    // ---------------------------------------------------------------- objectives
    /// <summary>The delivery panel bits (catalogue field 11 = 1, field 13 = 9), as the analogue.</summary>
    private static readonly BigInteger PanelFlags=(BigInteger.One<<45)|(new BigInteger(9)<<47);
    /// <summary>
    /// PlayerScanned (one bit, true: POLICY); the panel and the drop-off VisitStation carry the one option in its flag-1 form (the delivery layouts
    /// otherwise); every other payload is the 79966 one.
    /// </summary>
    public override EdServerMissionBitField Objective(NativeMission mission,NativeMissionObjectiveSpec spec)
    {
        var offer=mission.Offer;
        switch(spec.Class)
        {
            case Scanned:return new EdServerMissionBitWriter().Bool(true).ToBitField();
            case EdServerMissionObjectiveCodec.Panel:
                return EdServerMissionObjectiveCodec.WritePanel(new()
                {
                    Template=TemplateFor(offer),Expiry=(ulong)offer.Expiry,MissionId=mission.MissionId,
                    Params=
                    [
                        ..Option(offer),..Cargo(offer),
                        Station("$MISSIONUTIL_CONTRACT_GOTO_STATION_PickUp;",offer.GiverMarketName,offer.GiverMarketDistance,offer.GiverDestinationKind),
                        new("",$"{offer.GiverMarket}:{offer.GiverMarketName}",23,0),
                        new("$MissionUtil_Contract_GoTo_System_PickUp;",offer.GiverSystemName,39,0),
                        new("",$"{offer.GiverSystem}:{offer.GiverSystemName}",22,0),
                        Station("$MISSIONUTIL_CONTRACT_GOTO_STATION_DropOff;",offer.DestinationMarketName,offer.DestinationDistance,offer.DestinationKind),
                        new("",$"{offer.DestinationMarket}:{offer.DestinationMarketName}",23,0),
                        new("$MissionUtil_Contract_GoTo_System_DropOff;",offer.DestinationSystemName,39,0),
                        new("",$"{offer.DestinationSystem}:{offer.DestinationSystemName}",22,0),
                        TimeLeft(offer.Expiry),
                        new("$MISSIONUTIL_CONTRACT_ASSOCIATE_ALT;",offer.GiverName,1,1),
                        new("$MISSIONUTIL_CONTRACT_DELIVERTO;",offer.DestinationFactionName,1,1),
                        new("$MissionUtil_Contract_Other;","$MissionUtil_Contract_Dont_Get_Scanned;",2,1),
                    ],
                    Systems=[offer.DestinationSystem,offer.DestinationSystem],Markets=[offer.DestinationMarket],Category=Category,Flags=PanelFlags,ShortName=ShortName,
                });
            case EdServerMissionObjectiveCodec.VisitStation when spec.Listener==NativeMissionListener.DestinationStation:
                return EdServerMissionObjectiveCodec.WriteVisitStation(new()
                {
                    Template=TemplateFor(offer),Kind=0,Category=Category,StationFaction=offer.DestinationFaction,Params=Option(offer),
                    ContactSeed=offer.ContactSeed,Avatar=Avatar(offer),ContactTitle=ContactTitle(offer),GiverFaction=offer.GiverFaction,GiverName=offer.GiverName,
                    TailWords=ContactWords(offer),MissionId=mission.MissionId,Market=offer.DestinationMarket,Flag15=true,
                });
            default:return base.Objective(mission,spec);
        }
    }
}
