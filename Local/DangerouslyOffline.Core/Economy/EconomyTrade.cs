namespace DangerouslyOffline.Core.Economy;

public enum TradeKind{Buy,Sell}
/// <param name="LawAndDisorder">The trader is a 337337 commander (docs/v2 LAW-AND-DISORDER-RULES.md section 9): a criminal market owner
/// (<see cref="EconomyTrade.CriminalOwner"/>) buys stolen goods on its open market. False (legacy): stolen goods sell only to a black market.</param>
public sealed record TradeRequest(uint CommodityId,TradeKind Kind,long Quantity,long UnitPrice,bool BlackMarket=false,bool Stolen=false,bool LawAndDisorder=false);
/// <summary>
/// Validated trade. CreditDelta is the expected change of the commander's credits (negative for buys),
/// computed from the accepted client unitPrice; root compares it with the client-reported finalCredits.
/// Rejected trades return the input state unchanged (with Accepted=false and a stable Rejection code).
/// </summary>
/// <param name="Bottom">A sale at the bottom price (MarketModel.OpportunisticSellPrice or BottomSellPrice): no consumer took the goods, so it relieves no shortage or crisis.</param>
public sealed record TradeResult(bool Accepted,string Rejection,MarketDeltaState State,long CreditDelta,long ModelUnitPrice,MarketSnapshot Snapshot,bool SearchRescue=false,bool Bottom=false);

public static class EconomyTrade
{
    public const string RejectQuantity="quantity",RejectCommodity="commodity",RejectProhibited="prohibited",RejectStock="stock",
        RejectPrice="price",RejectBlackMarket="blackmarket",RejectStolen="stolen";

    /// <summary>
    /// Buys lower stock. Normal sales and 4.5 contraband deliveries lower demand.
    /// Fencing stolen legal goods and legacy black-market sales leave the market unchanged.
    /// Black-market purchases (LOCAL POLICY, <see cref="EconomyModelOptions.BlackMarketBuys"/>): a good illegal here that the black market
    /// offers (<see cref="BlackMarketLaw.Offers"/>) is bought at <see cref="MarketModel.BlackMarketBuyPrice"/> from
    /// <see cref="MarketModel.BlackMarketStock"/>, under blackMarket=0 or 1 alike: market/list and its blackmarket=1 variant show the same row,
    /// and the client trade builder (0x143437150) takes the black-market flag and the buy/sell direction as independent arguments. No other
    /// purchase uses blackMarket=1. No captured trade has blackMarket=1.
    /// Existing deltas are recovered to now (<see cref="MarketModel.Recover"/>) before the trade is added, so the stored timestamp is always now.
    /// S4: the stored delta also keeps the deviation the listed price was computed from (<see cref="CommodityDelta.Priced"/>), so the reply and
    /// every list in the same price window show the new stock at the old price.
    /// </summary>
    public static TradeResult Apply(EconomyMarket market,SystemEconomy? system,MarketDeltaState? state,TradeRequest request,long nowUnixMs,EconomyReference reference,EconomyModelOptions? options=null)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(request);ArgumentNullException.ThrowIfNull(reference);
        options??=EconomyModelOptions.Default;options.Validate();
        state??=MarketDeltaState.Empty(market.MarketId);
        var before=MarketModel.Evaluate(market,system,state,nowUnixMs,reference,options,request.LawAndDisorder);
        TradeResult Reject(string reason,long price=0)=>new(false,reason,state,0,price,before);
        // S4 grace (EconomyModelOptions.PriceGraceMinutes): the client may hold the list of the market's window that just ended.
        long Listed(long current,Func<MarketCommodity,long> side)
        {
            if(request.UnitPrice==current||options.PriceGraceMinutes<=0||MarketModel.WindowStart(nowUnixMs,market.MarketId,options) is not {} start
                ||nowUnixMs-start>=options.PriceGraceMinutes*60_000||state.Commodities.Any(item=>(item.Key&~ContrabandFlow.UnderTheCounter)==request.CommodityId&&item.Value.UpdatedUnixMs>=start))return current;
            return MarketModel.Evaluate(market,system,state,start-1,reference,options).Find(request.CommodityId) is {} previous&&side(previous)==request.UnitPrice?request.UnitPrice:current;
        }
        // The same grace for the 4.5 black market, whose quotes move per window: the list just before the boundary, unless the good was traded since.
        MarketSnapshot? Ended()=>before.Flow is null||options.PriceGraceMinutes<=0||MarketModel.WindowStart(nowUnixMs,market.MarketId,options) is not {} start
            ||nowUnixMs-start>=options.PriceGraceMinutes*60_000||state.Commodities.Any(item=>(item.Key&~ContrabandFlow.UnderTheCounter)==request.CommodityId&&item.Value.UpdatedUnixMs>=start)
            ?null:MarketModel.Evaluate(market,system,state,start-1,reference,options,request.LawAndDisorder);
        if(request.Quantity<=0||request.Quantity>options.MaxTradeQuantity)return Reject(RejectQuantity);
        // The eight rescue goods are never bought: official rows show stock 0 (6 of 6) and no captured trade buys one, so even a pack row with supply is not sold here.
        if(request.Kind==TradeKind.Buy&&MarketModel.IsSearchRescueGood(request.CommodityId))return Reject(RejectCommodity);
        var row=before.Find(request.CommodityId);
        // Search and Rescue handover (EVIDENCE: full-20261108-114451): an ordinary market/trade sell of a rescue good at the contact. The request carries no marker and
        // the good is not in the normal market. Priced at the searchrescue=1 list sell price, accepted at demand 0, and the market is untouched (no delta, the same list after).
        // The credited amount (list price less any NPC crew wages) is settled by NativeMarketServices, like a voucher redemption.
        if(request.Kind==TradeKind.Sell&&!request.BlackMarket&&MarketModel.SearchRescueOffer(market,request.CommodityId,reference) is {} rescue)
        {
            if(request.Stolen)return Reject(RejectStolen);
            if(request.UnitPrice<=0||Math.Abs(request.UnitPrice-rescue.SellPrice)>rescue.SellPrice*options.TradeTolerance)return Reject(RejectPrice,rescue.SellPrice);
            long gross;
            try{gross=checked(rescue.SellPrice*request.Quantity);}catch(OverflowException){return Reject(RejectQuantity,rescue.SellPrice);}
            return new(true,"",state,gross,rescue.SellPrice,before,SearchRescue:true);
        }
        long price;
        if(request.Kind==TradeKind.Buy)
        {
            var law=market.HasBlackMarket?new BlackMarketLaw(market,system,reference):null;
            // Illegal goods are offered on either screen, goods the station also buys openly only under the counter.
            var counter=law?.IsIllegal(request.CommodityId)==true||request is{BlackMarket:true,LawAndDisorder:true}&&law is not null;
            var offer=counter?MarketModel.BlackMarketOffer(before,market,law,state,request.CommodityId,reference,options):null;
            if(counter&&(offer is null||offer.BuyPrice!=request.UnitPrice||offer.Stock<request.Quantity)&&Ended() is {} ended
                &&MarketModel.BlackMarketOffer(ended,market,law,state,request.CommodityId,reference,options) is {} last&&last.BuyPrice==request.UnitPrice&&last.Stock>=request.Quantity
                // Not below what the station pays by now: that would be a free profit.
                &&last.BuyPrice>Math.Max(MarketModel.BlackMarketPrice(before,law!,request.CommodityId,false,reference,options),before.Find(request.CommodityId)?.SellPrice??0))offer=last;
            if(offer is not null)
            {
                if(offer.Stock<request.Quantity)return Reject(RejectStock,offer.BuyPrice);
                price=offer.BuyPrice;
            }
            else
            {
                if(request.BlackMarket)return Reject(RejectBlackMarket);
                if(row is null||row.BuyPrice<=0)return Reject(RejectCommodity);
                if(market.IsProhibited(request.CommodityId)||law?.IsIllegal(request.CommodityId)==true)return Reject(RejectProhibited);
                if(row.Stock<request.Quantity)return Reject(RejectStock,row.BuyPrice);
                price=Listed(row.BuyPrice,value=>value.BuyPrice);
            }
        }
        else if(request.BlackMarket)
        {
            if(!market.HasBlackMarket)return Reject(RejectBlackMarket);
            // Black markets buy only goods illegal here (BlackMarketLaw) or stolen goods, at the price the blackmarket=1 listing shows.
            var law=new BlackMarketLaw(market,system,reference);
            if(!law.IsIllegal(request.CommodityId)&&!request.Stolen)return Reject(RejectBlackMarket);
            price=MarketModel.BlackMarketPrice(before,law,request.CommodityId,request.Stolen,reference,options);
            if(price!=request.UnitPrice&&law.IsIllegal(request.CommodityId)&&Ended() is {} ended
                &&MarketModel.BlackMarketPrice(ended,law,request.CommodityId,request.Stolen,reference,options)==request.UnitPrice)price=request.UnitPrice;
            if(price<=0)return Reject(RejectCommodity);
        }
        else
        {
            // 4.5 (section 9): "criminal factions buy stolen goods on their open market", at the open price, for a 337337 commander only.
            if(request.Stolen&&!(request.LawAndDisorder&&CriminalOwner(market,system)))return Reject(RejectStolen);
            if(market.IsProhibited(request.CommodityId))return Reject(RejectProhibited);
            // The bottom price (owner decision 2026-11-24): the opportunistic buyer of a legal good this full market does not trade (MarketModel.OpportunisticSellPrice),
            // or the sell side of a legal buy-only row (MarketModel.BottomSellPrice). A fixed price: the market state is untouched, like a black-market sale.
            var bottom=row is null?MarketModel.OpportunisticSellPrice(market,system,request.CommodityId,reference,options)
                :row.SellPrice<=0?MarketModel.BottomSellPrice(market,system,row,reference,options):0;
            if(bottom>0)
            {
                if(request.UnitPrice<=0||Math.Abs(request.UnitPrice-bottom)>bottom*options.TradeTolerance)return Reject(RejectPrice,bottom);
                long paid;
                try{paid=checked(bottom*request.Quantity);}catch(OverflowException){return Reject(RejectQuantity,bottom);}
                return new(true,"",state,paid,bottom,before,Bottom:true);
            }
            if(row is null||row.SellPrice<=0)return Reject(RejectCommodity);
            price=Listed(row.SellPrice,value=>value.SellPrice);
        }
        if(request.UnitPrice<=0||Math.Abs(request.UnitPrice-price)>price*options.TradeTolerance)return Reject(RejectPrice,price);
        var flow=before.Flow;
        var contraband=flow is not null&&(request is{Kind:TradeKind.Buy,BlackMarket:true}||new BlackMarketLaw(market,system,reference).IsIllegal(request.CommodityId));
        var key=contraband?flow!.Key(request.CommodityId):request.CommodityId;
        long credits;
        try{credits=checked((contraband?price:request.UnitPrice)*request.Quantity*(request.Kind==TradeKind.Buy?-1:1));}
        catch(OverflowException){return Reject(RejectQuantity,price);}
        if(request.Kind==TradeKind.Sell&&request.BlackMarket&&!contraband)
            return new(true,"",state,credits,price,before);
        var deltas=new Dictionary<uint,CommodityDelta>(state.Commodities);
        var exists=deltas.TryGetValue(request.CommodityId,out var existing);
        var current=contraband?flow!.Settled(request.CommodityId):
            exists?MarketModel.Recover(market,system,request.CommodityId,existing!,nowUnixMs,reference,options):new(0,0,nowUnixMs);
        // The local black market requotes immediately. Normal commodities keep their price window.
        var priced=!contraband&&MarketModel.Windowed(options)&&market.Row(request.CommodityId) is not null&&!market.IsProhibited(request.CommodityId);
        var basis=priced&&exists?MarketModel.PriceBasis(market,system,request.CommodityId,existing!,nowUnixMs,reference,options):current;
        var updated=request.Kind==TradeKind.Buy
            ?new CommodityDelta(checked(current.Stock-request.Quantity),current.Demand,nowUnixMs)
            :new CommodityDelta(current.Stock,checked(current.Demand-request.Quantity),nowUnixMs);
        // POLICY glut decline (EconomyModelOptions.GlutMaxDecline): a sale past the threshold is priced from its new deviation at once, so the next
        // list and trade already show the decline (this trade was charged the listed price; the reply carries the new one).
        var pricedDemand=basis.Demand;
        if(priced&&request.Kind==TradeKind.Sell&&market.Row(request.CommodityId) is {} sold&&MarketModel.GlutFactor(updated.Demand,
            MarketModel.Equilibrium(sold,market,options.ApplyBgsModifiers?MarketModel.PricedStates(market,system,nowUnixMs,options):null,reference.Category(request.CommodityId),options.StateConsequences,
                options.StateConsequences&&options.ApplyBgsModifiers?MarketModel.WarProgress(market,system,MarketModel.PricedStates(market,system,nowUnixMs,options),nowUnixMs,options):0,
                MarketModel.ShockAt(market,system,nowUnixMs,reference,options)?.Factor(request.CommodityId)).Demand,options)<1)
            pricedDemand=updated.Demand;
        deltas[key]=updated with{Priced=priced?(basis.Stock,pricedDemand):null};
        var next=new MarketDeltaState(market.MarketId,deltas);
        return new(true,"",next,credits,price,MarketModel.Evaluate(market,system,next,nowUnixMs,reference,options,request.LawAndDisorder));
    }

    /// <summary>The government code of a criminal faction ("anarchy"; 4.5 shows it as "Criminal").</summary>
    public const string CriminalGovernment="anarchy";
    /// <summary>
    /// Whether <paramref name="system"/> is a criminal system (POLICY owner 2026-12-10, black markets for 337337 commanders): its controlling faction's
    /// government is <see cref="CriminalGovernment"/>, read as the starsystem document serves starsystem.government (the controller as a system faction,
    /// else the pack controller, else the system's government). RULES section 8: negative security comes from a criminal controlling faction.
    /// </summary>
    public static bool CriminalSystem(SystemEconomy? system)
    {
        if(system?.ControllingFaction is not {} controller||controller.Name.Length==0)return false;
        var faction=system.Factions.FirstOrDefault(value=>value.Name==controller.Name)??controller;
        var government=faction.Government is {Length:>0} own?own:system.Government;
        return StarsystemDocumentBuilder.Government(government)==CriminalGovernment;
    }
    /// <summary>
    /// Preserve catalog services in every security band. Automatic additions remain criminal-only.
    /// </summary>
    public static SystemEconomy PlacedBlackMarkets(SystemEconomy system,bool lawAndDisorder)=>!lawAndDisorder||CriminalSystem(system)
        ||!system.Markets.Any(market=>market.HasBlackMarket&&!market.IsFleetCarrier&&!market.CatalogBlackMarket)
        ?system:system with{Markets=system.Markets.Select(m=>m.CatalogBlackMarket?m:WithoutBlackMarket(m)).ToArray()};
    /// <summary>The market without its black market (the "Black Market" service); a fleet carrier keeps its services.</summary>
    public static EconomyMarket WithoutBlackMarket(EconomyMarket market)=>market.IsFleetCarrier||!market.HasBlackMarket?market
        :market with{Services=market.Services.Where(value=>!string.Equals(value,"Black Market",StringComparison.OrdinalIgnoreCase)&&!string.Equals(value,"blackmarket",StringComparison.OrdinalIgnoreCase)).ToArray()};
    /// <summary>
    /// Whether <paramref name="market"/>'s owner is a criminal faction: its minor faction type, as the starsystem document serves it
    /// (<see cref="StarsystemDocumentBuilder.FactionType(string,string)"/>), is "crim" (government Anarchy; 4.5 shows it as "Criminal"). The owner is the
    /// market's controlling faction, else the system controller (as the BGS sale hook names it); its government is the system faction's, else the
    /// controller's, else the market's, else the system's. A Pilots' Federation owner is never criminal.
    /// </summary>
    public static bool CriminalOwner(EconomyMarket market,SystemEconomy? system)
    {
        var owner=market.ControllingFaction.Length>0?market.ControllingFaction:system?.ControllingFaction?.Name??"";
        var faction=system?.Factions.FirstOrDefault(value=>value.Name==owner)??(system?.ControllingFaction is {} controller&&controller.Name==owner?controller:null);
        var government=faction?.Government is {Length:>0} own?own:market.Government is {Length:>0} local?local:system?.Government??"";
        var allegiance=faction?.Allegiance??"";
        return StarsystemDocumentBuilder.FactionType(StarsystemDocumentBuilder.Government(government),StarsystemDocumentBuilder.Code(allegiance))=="crim";
    }
}
