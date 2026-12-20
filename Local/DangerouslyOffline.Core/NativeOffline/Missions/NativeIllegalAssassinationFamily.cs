using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Mission_Assassinate_Illegal_BLOPS_Industrial (template 79941, category 59, short name "AssassinationIllegalBLOPS"; opt-in key "AssassinateIllegal"):
/// kill one named ship of a lawful faction in a nearby system, then collect the reward at the giver. INFERRED family: the private corpus v4 holds 15
/// content-unique official board offers (EVIDENCE: one template name; the options first, then GOTO_SYSTEM, TIME_LEFT, "fb" reputation requirement,
/// combat rank, Mission_Illegal_Warning and two empty records 27/30 (15/15); no target seed record (type 20) and no TARGET_FACTION; option 1 =
/// trunc(1.1·#Reward + 10000) and reputation = influence = 0.66 × (combat rank + 1) (15/15); q38 86400 and 24 h; targetType Politician and the
/// settlement/hack variables of the variable list below) and no accepted run. Built from Assassinate 79936 (captured end to end): the same state chain
/// (arrival → hunting → kill → collect → turn-in at the giver), target spawn (TrafficOverride/PlayerEventOverride on pilotName1's seed), panel and results.
/// <para>POLICY: one offer per giver (a rare template); the target faction is a lawful one (the controller of the target market when it is not an Anarchy faction, else another non-Anarchy
/// faction there; none: no offer); #Reward ≈ 360k + 260k per combat rank (fit over the 15 offers: rank 0 360..373k, 2 875..887k, 4 1.40M, 5 1.68M, 7
/// 2.32M), doubled at Cordial or better as the 79936 rule. The offer shows the captured "Politician" tag; the served chain keeps the 79936 pirate-lord
/// target internally (<see cref="NativeAssassinateFamily.PirateLord"/>), because the client's target spawn claim is granted per target tag
/// (<see cref="NativeAssassinateFamily.SpawnPrefixes"/>, captured for pirate lords only); the spawned ship therefore follows the 79936 spawn profile
/// with the lawful target faction. Whether its kill is a crime is the client's rule for that ship; no merc coins (not a pirate kill). The settlement
/// and hack variables name the target market and system (no settlement is involved in the served chain); the "_BLOPS" s08 suffix is not written.</para>
/// </summary>
internal class NativeIllegalAssassinationFamily:NativeAssassinateFamily
{
    internal const string ShownTarget="Politician",HackTarget="$MissionUtil_Settlement_Target_PostBox;";

    public override string Key=>"AssassinateIllegal";
    public override bool IllegalWork=>true;
    public override string Template=>"Mission_Assassinate_Illegal_BLOPS_Industrial";
    public override ulong TemplateId=>79941;
    public override uint Category=>59;
    public override string ShortName=>"AssassinationIllegalBLOPS";
    public override int BoardPass=>8;
    public override string? InferredFrom=>"Assassinate";
    /// <summary>One template name for every giver (15/15).</summary>
    public override string TemplateFor(NativeMissionOffer offer)=>Template;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    /// <summary>POLICY #Reward fit (see the class summary).</summary>
    internal static double Reward(int rank)=>360_000+260_000*rank;

    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>Adjusted(context,giver,ordinal).Take(1);
    private IEnumerable<NativeMissionOffer> Adjusted(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        var cordial=context.Standing is {} standing&&standing(giver.Id)>4;
        foreach(var offer in base.Generate(context,giver,ordinal))
        {
            if(NativeMassacreVariantFamily.Lawful(context,giver,offer) is not {} target)continue;
            offer.DestinationFaction=target.Id;offer.DestinationFactionName=target.Name;offer.DestinationSuperpower=target.Superpower;
            var reward=(Reward(offer.CombatRank)+BitConverter.ToUInt32(context.Random(4))%4_000)*(cordial?2.0:1.0);
            var commodity=offer.Options[2];
            offer.BaseReward=reward;offer.Options=Options(reward,offer.CombatRank,commodity.Commodity,commodity.CommodityQuantity);
            yield return offer;
        }
    }
    /// <summary>EVIDENCE: the official order (15/15): options, route, time, reputation requirement, rank, warning, records 27/30.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var all=base.OfferParams(offer);
        return
        [
            ..all.Where(value=>value.Type is 3 or 34 or 35 or 36 or 42 or 43 or 48 or 49),
            ..all.Where(value=>value.Type is 39 or 22 or 5),
            NativeMassacreVariantFamily.Reputation("fb"),
            RequiredCombatRank(offer.CombatRank),
            new("","Mission_Illegal_Warning",41,0),
            new("","",27,0),new("","",30,0),
        ];
    }
    /// <summary>EVIDENCE: the official variable list (15/15, in order).</summary>
    public override string Variables(NativeMissionOffer offer)
    {
        string Seed(int i)=>offer.PilotSeeds.Count>i?offer.PilotSeeds[i].ToString(CultureInfo.InvariantCulture):"0";
        return $":#targetType=$MissionUtil_FactionTag_{ShownTarget};:#factionToKill={offer.DestinationFactionName}:#altFactionToKill={offer.GiverName}"
            +$":#minorFaction={offer.GiverName}:#hackTarget={HackTarget}:#pilotName1=pilotNameSeed+{Seed(0)}+SeedEnd:#pilotName2=pilotNameSeed+{Seed(1)}+SeedEnd"
            +$":#Reward={F6(offer.BaseReward)}:#destinationSettlementName={offer.DestinationMarketName}:#destinationSettlementSystemName={offer.DestinationSystemName}"
            +$":#destinationStationName={offer.DestinationMarketName}:#destinationStationSystemName={offer.DestinationSystemName}"
            +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
            +$":#altDestinationStationName={offer.GiverMarketName}:#altDestinationStationSystemName={offer.GiverSystemName}"
            +$":#ContactSystem={offer.DestinationSystemName}:#NewDestinationStationSystemName={offer.DestinationSystemName}"+Contact(offer);
    }
    /// <summary>Not a pirate kill: no merc coins.</summary>
    public override long TurnInMercCoins(NativeMission mission,NativeMercCoinPolicy policy)=>0;
}
