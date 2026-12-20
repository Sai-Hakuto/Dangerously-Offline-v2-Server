using System.Globalization;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// MISSION_Salvage_Illegal (template 80132, category 66, short name "SalvageIllegal"; opt-in key "SalvageIllegal"): recover a black box from a signal
/// source in a nearby system and bring it back to the giver. INFERRED family: the private corpus v4 holds 6 content-unique official board offers
/// (EVIDENCE: the cargo records name the stolen wrapper "$MissionUtil_Contract_CargoStolenWrapper:#commodity=…" and "&lt;C&gt;:&lt;n&gt;:mission:stolen:true"; no
/// ASSOCIATE_ASS record; black boxes, 1..2 units; exploration rank; option 1 = trunc(1.1·#reward + 10000) and reputation = influence = 0.66 × (rank + 1)
/// (6/6); q38 0; lower-case destinationstationsystemname/startstationsystemname variables) and one official accept + abandon (registry 4.7). Built from
/// Salvage 80130 (captured end to end, live-verified offline): the same state chain, signal event, canisters over the cargo bridge, pirates on the
/// way back, turn-in at the giver and results.
/// <para>POLICY: the turn-in is at the giver as the analogue (the official black-market rule of an illegal salvage is not captured); the canisters
/// are mission cargo as the analogue, flagged stolen as the cargo record says (<see cref="StolenCargo"/>); the panels keep the analogue's cargo
/// text; the cargo is black boxes as every official offer.</para>
/// </summary>
internal sealed class NativeSalvageIllegalFamily:NativeSalvageFamily
{
    /// <summary>EVIDENCE: the official cargo record "&lt;C&gt;:&lt;n&gt;:mission:stolen:true" and the "(Stolen)" cargo wrapper (6/6).</summary>
    public override bool StolenCargo=>true;
    /// <summary>Illegal work against its target (owner rule 2026-11-17): never the architect's own colony settlement or faction.</summary>
    public override bool MayTargetOwnColony=>false;
    internal const string BlackBox="USSCargoBlackBox";

    public override string Key=>"SalvageIllegal";
    public override bool IllegalWork=>true;
    public override string Template=>"MISSION_Salvage_Illegal";
    public override ulong TemplateId=>80132;
    public override uint Category=>66;
    public override string ShortName=>"SalvageIllegal";
    public override int BoardPass=>8;
    public override string? InferredFrom=>"Salvage";
    /// <summary>The 80130 generation with the official cargo of this template (6/6 black boxes).</summary>
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)
    {
        foreach(var offer in base.Generate(context,giver,ordinal)){offer.CargoCommodity=BlackBox;yield return offer;}
    }
    /// <summary>EVIDENCE: the official order (6/6): the 80130 list with the stolen cargo records and without the associated faction.</summary>
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var quantity=offer.CargoQuantity.ToString(CultureInfo.InvariantCulture);
        return base.OfferParams(offer).Where(value=>value.Type!=1).Select(value=>value.Type switch
        {
            29=>value with{Value=$"{offer.CargoCommodity},$MissionUtil_Contract_CargoStolenWrapper:#commodity=$MissionUtil_Contract_CargoMissionCriticalWrapper:#commodity=${offer.CargoCommodity}_Name;;; ({quantity}) "},
            74=>value with{Value=$"{offer.CargoCommodity}:{quantity}:mission:stolen:true"},
            _=>value,
        }).ToArray();
    }
    /// <summary>EVIDENCE: the official variable list (6/6, in order; two keys in lower case as captured).</summary>
    public override string Variables(NativeMissionOffer offer)=>
        $":#CommodityName=${offer.CargoCommodity}_Name;:#CommodityQuantity={offer.CargoQuantity.ToString(CultureInfo.InvariantCulture)}"
        +$":#startStationName={offer.GiverMarketName}:#startSystemName={offer.GiverSystemName}:#startStationSystemName={offer.GiverSystemName}"
        +$":#altDestinationStationName={offer.AltMarketName}:#altDestinationStationSystemName={offer.AltSystemName}:#reward={F6(offer.BaseReward)}"
        +$":#destinationstationsystemname={offer.DestinationSystemName}:#startstationsystemname={offer.GiverSystemName}"+Contact(offer);
}
