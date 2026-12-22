using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// Combat promotion missions (docs/v2/NAVY-PROMOTIONS-1220.md section "Combat promotions"). The client ships navy combat names for both navies:
/// Mission_Massacre_RankFed / _RankEmp ("Federal Navy Strike Contract" / "Imperial Navy Strike Contract") and Mission_Assassinate_RankFed / _RankEmp
/// ("… Strike Contract Authorised"). PROVEN (client 337337 English loc 21903df0…): the massacre names carry the same 37 keys as
/// Mission_Massacre_Legal_Military (the MassacreSolo 79996 name), the assassination names the 59-key set of Mission_Assassinate 79936.
/// SOURCED (research note 3.3): promotion titles read "… Navy … Strike …". INFERRED: those names serve these chains. POLICY: they are promotion offers only,
/// placed by the board's promotion step like the courier and the freight; a family with no target here gives no offer and the courier stays.
/// </summary>
internal interface INativeNavyCombatPromotion
{
    /// <summary>The handler key whose gate status this promotion follows.</summary>
    string BaseKey{get;}
    IEnumerable<NativeMissionOffer> Promotion(NativeMissionContext context,StarsystemFaction giver,int ordinal,string navy,int rank);
}

internal static class NativeNavyCombatPromotions
{
    /// <summary>POLICY (owner 2026-12-20): a navy strike pays more than the courier promotion beside it: its base family's credits and reputation
    /// (every option, and the base reward) times this factor. Influence, kill counts and commodity rewards stay the base family's.</summary>
    internal const double RewardFactor=1.5;
    /// <summary>The navy and the rank the offer promotes from, written into a promotion offer built by a base family, with the strike premium.</summary>
    internal static IEnumerable<NativeMissionOffer> Mark(IEnumerable<NativeMissionOffer> offers,string key,string navy,int rank,string federal,string imperial,bool vanillaLike=false)
    {
        if(navy is not ("federation" or "empire"))yield break;
        foreach(var offer in offers)
        {
            offer.Family=key;offer.PromotionNavy=navy;offer.PromotionRank=rank;offer.Variant=navy=="empire"?imperial:federal;
            if(!vanillaLike)offer.BaseReward=Math.Round(offer.BaseReward*RewardFactor);
            foreach(var option in offer.Options){if(!vanillaLike)option.Credits=Math.Round(option.Credits*RewardFactor);option.Reputation*=RewardFactor;}
            yield return offer;
        }
    }
    /// <summary>The rank-up row after the destination row (as the courier and the freight promotions); a strike has none, so after its last row,
    /// keeping the official order of the target block (kills required, target faction) intact.</summary>
    internal static IReadOnlyList<EdServerMissionParam> WithRankUp(IReadOnlyList<EdServerMissionParam> rows,NativeMissionOffer offer)
    {
        if(offer.PromotionNavy is not {} navy)return rows;
        var list=rows.ToList();
        var at=list.FindIndex(row=>row.Name.ToString()=="$MISSIONUTIL_CONTRACT_DELIVERTO;");
        list.Insert(at<0?list.Count:at+1,new(NativeNavyPromotionFamily.RankUpLabel,NativeNavyPromotions.Label(navy,offer.PromotionRank,NativeMissionDisplay.Russian),1,1));
        return list;
    }
}

/// <summary>"NavyMassacre": the navy Strike Contract on the solo legal massacre 79996 chain (pirates near the giver, the kill objective, the turn-in at the giver).</summary>
internal sealed class NativeNavyMassacreFamily():NativeMassacreVariantFamily(NativeMassacreVariant.SoloLegal),INativeNavyCombatPromotion
{
    internal const string FamilyKey="NavyMassacre",Federal="Mission_Massacre_RankFed",Imperial="Mission_Massacre_RankEmp";
    public override string Key=>FamilyKey;
    public string BaseKey=>"MassacreSolo";
    public override string Template=>Federal;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>offer.PromotionNavy=="empire"?Imperial:Federal;
    public override int BoardPass=>-1;
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>[];
    public IEnumerable<NativeMissionOffer> Promotion(NativeMissionContext context,StarsystemFaction giver,int ordinal,string navy,int rank)=>
        NativeNavyCombatPromotions.Mark(base.Generate(context,giver,ordinal),Key,navy,rank,Federal,Imperial,context.VanillaLike);
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>NativeNavyCombatPromotions.WithRankUp(base.OfferParams(offer),offer);
}

/// <summary>"NavyAssassinate": the navy Strike Contract Authorised on the assassination 79936 chain (one named target near the giver).</summary>
internal sealed class NativeNavyAssassinateFamily:NativeAssassinateFamily,INativeNavyCombatPromotion
{
    internal const string FamilyKey="NavyAssassinate",Federal="Mission_Assassinate_RankFed",Imperial="Mission_Assassinate_RankEmp";
    public override string Key=>FamilyKey;
    public string BaseKey=>"Assassinate";
    public override string Template=>Federal;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>offer.PromotionNavy=="empire"?Imperial:Federal;
    public override int BoardPass=>-1;
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>[];
    public IEnumerable<NativeMissionOffer> Promotion(NativeMissionContext context,StarsystemFaction giver,int ordinal,string navy,int rank)=>
        NativeNavyCombatPromotions.Mark(base.Generate(context,giver,ordinal),Key,navy,rank,Federal,Imperial,context.VanillaLike);
    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)=>NativeNavyCombatPromotions.WithRankUp(base.OfferParams(offer),offer);
}
