using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>Promotion by delivery: the normal 79966 cargo depot, listeners, deadline and settlement rules.
/// POLICY: one to four tonnes supplied by the issuer, preferentially precious metals. An unsuitable market
/// leaves the existing courier path available. Neither an accepted job nor a depot call rerolls the cargo.</summary>
internal sealed class NativeNavyDeliveryFamily:NativeDeliveryFamily
{
    internal const string FamilyKey="NavyDelivery",Federal="Mission_Delivery_RankFed",Imperial="Mission_Delivery_RankEmp";
    public override string Key=>FamilyKey;
    public override string Template=>Federal;
    public override string? PlacedStateName(NativeMissionOffer offer)=>null;
    public override string TemplateFor(NativeMissionOffer offer)=>offer.PromotionNavy=="empire"?Imperial:Federal;
    public override int BoardPass=>-1;
    public override bool EngineerInvite=>false;
    public override IEnumerable<NativeMissionOffer> Generate(NativeMissionContext context,StarsystemFaction giver,int ordinal)=>[];

    internal IEnumerable<NativeMissionOffer> Promotion(NativeMissionContext context,StarsystemFaction giver,int ordinal,string navy,int rank,long available=4)
    {
        if(available<=0||navy is not ("empire" or "federation")||giver.Superpower!=NativeNavyPromotions.Superpower(navy)||
            context.Economy?.Market(context.Market) is not {} origin||!NativeMissionHandIn.Board(origin))yield break;
        var sales=origin.Commodities.Where(r=>r.Supply>0&&r.BuyPrice>0&&!origin.Prohibited.Contains(r.CommodityId)
            &&NativeMissionCommodities.Ordinary(r.CommodityId))
            .Select(r=>(Row:r,Symbol:NativeMissionCommodities.Symbol(r.CommodityId)))
            .Where(item=>Precious(item.Symbol)||NativeLiveBoard.MarketGood(item.Row.CommodityId)
                &&NativeMissionCommodities.Category(item.Symbol).Trim() is "Metals" or "Minerals" or "Industrial Materials" or "Machinery" or "Technology").ToArray();
        if(sales.Length==0)yield break;

        var targets=context.Destinations.Where(d=>d.Market!=context.Market&&d.Faction.Id!=giver.Id&&
            NativeMissionHandIn.Possible(d)&&!d.OfflineSettlement).ToArray();
        if(targets.Length==0)yield break;
        var first=NativeMissionPads.Pick(targets,BitConverter.ToUInt32(context.Random(4)));
        for(var n=0;n<targets.Length;n++)
        {
            var to=targets[(first+n)%targets.Length];
            var market=(to.System==context.System?context.Economy:context.SystemOf?.Invoke(to.System))?.Market(to.Market);
            if(market is null||!NativeMissionHandIn.Board(market))continue;
            var legal=sales.Where(item=>!market.Prohibited.Contains(item.Row.CommodityId)).ToArray();
            if(legal.Length==0)continue;
            var priority=legal.Where(item=>Precious(item.Symbol)).ToArray();
            var pool=priority.Length==0?legal:priority;
            var item=pool[BitConverter.ToUInt32(context.Random(4))%(uint)pool.Length];
            var mean=NativeMissionCommodities.Mean(item.Symbol);
            if(mean<=0)continue;
            int units=1+(int)(BitConverter.ToUInt32(context.Random(4))%(uint)Math.Min(Math.Min(4L,available),item.Row.Supply));
            var scarcity=context.Live?.DestinationScarcity(to,item.Symbol)??1;
            var offer=Shipment(context,to,item.Symbol,mean,(units,3.96,30),scarcity);
            offer.PromotionNavy=navy;offer.PromotionRank=rank;offer.Variant=TemplateFor(offer);
            yield return offer;
        }
    }

    private static bool Precious(string symbol)=>symbol is "Gold" or "Platinum" or "Palladium" or "Silver";

    // Option 3 of an ordinary delivery pays 33..63 tonnes. A pilot with a four-tonne hold must be able to claim
    // any reward, so offer the delivery chain's influence choice instead (a material substitution is still valid).
    protected override List<NativeMissionOption> BuildOptions(double reward,double reputation,int units,long mean,Func<int,byte[]> random)
    {
        var options=base.BuildOptions(reward,reputation,units,mean,random);
        options[2]=new(){Credits=options[1].Credits,Reputation=reputation,Influence=options[1].Reputation,Boost=2};
        return options;
    }

    public override IReadOnlyList<EdServerMissionParam> OfferParams(NativeMissionOffer offer)
    {
        var rows=base.OfferParams(offer).ToList();
        if(offer.PromotionNavy is {} navy)
        {
            var at=rows.FindIndex(row=>row.Name.ToString()=="$MISSIONUTIL_CONTRACT_DELIVERTO;");
            rows.Insert(at<0?0:at+1,new(NativeNavyPromotionFamily.RankUpLabel,
                NativeNavyPromotions.Label(navy,offer.PromotionRank,NativeMissionDisplay.Russian),1,1));
        }
        return rows;
    }
}
