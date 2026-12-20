namespace DangerouslyOffline.Core.Economy;

/// <summary>Local 4.5 policy for goods without reliable legal market rows. One supply lot per
/// replenishment period gets through in High, two in Medium, three in Low and four in Criminal.
/// The shared S5 model converts this capacity to tonnes per hour at the commodity's mean price.</summary>
internal sealed class ContrabandFlow(SystemEconomy system,ulong marketId,MarketDeltaState? state,long now,
    EconomyReference reference,EconomyModelOptions options,double slowdown)
{
    private const int Unrestricted=4;
    private readonly int lots=EconomyTrade.CriminalSystem(system)?Unrestricted:DailyDigestDocument.SecurityLevel(system.Security) switch
    {
        DailyDigestDocument.HighSecurity=>1,
        DailyDigestDocument.MediumSecurity=>2,
        _=>3
    };

    public long Supply=>lots*options.BlackMarketStock;

    // Stable local consumption, independent of the pilot. One lot of residual demand even at a supplier.
    public long Capacity(uint id)
    {
        var local=128+(long)(MarketModel.Mix(marketId^((ulong)id<<32))%193);
        return local*(Unrestricted+1-lots)/Unrestricted;
    }

    public CommodityDelta Current(uint id)=>state?.Commodities.TryGetValue(id,out var delta)==true
        ?MarketModel.Restock(delta,now,Supply,Capacity(id),reference.MeanPrice(id),options,slowdown)
        :new(0,0,now);

    public long Demand(uint id)=>Math.Max(0,Capacity(id)+Current(id).Demand);

    public long Bid(uint id,long baseline,bool full=false)
    {
        var capacity=Capacity(id);
        var deviation=full?0:Current(id).Demand;
        var demand=Math.Max(0,capacity+deviation);
        // Normal sell curves only discount gluts. Derive the starting price from unmet local
        // demand per inbound tonne, with diminishing returns. Purchases cannot raise the bid.
        var shortfall=(double)(Unrestricted-lots)/Unrestricted;
        var pressure=Math.Sqrt(1+shortfall*demand/(2*lots*Math.Max(1,options.BlackMarketStock)));
        return MarketModel.SellPrice(baseline*pressure,demand,capacity,reference.MeanPrice(id),options,
            MarketModel.GlutFactor(deviation,capacity,options));
    }

    public long Ask(uint id,long peakBid)
    {
        var mean=reference.MeanPrice(id);
        // Normal wholesale volume is two lots. BuyPrice applies the common low-stock curve.
        var wholesale=mean*options.BlackMarketBuyPremium*Math.Sqrt(2d/lots);
        return Math.Max(checked(peakBid+1),MarketModel.BuyPrice(wholesale,Math.Max(0,Supply+Current(id).Stock),Supply,mean,options));
    }
}
