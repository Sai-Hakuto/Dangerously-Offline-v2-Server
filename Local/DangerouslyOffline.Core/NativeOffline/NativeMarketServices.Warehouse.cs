using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The Secure Warehouse of the commander's own carrier as its black market (POLICY, owner 2026-12-01; CARRIER-VENDOR.md "Secure Warehouse
/// black market"). The carrier's market model has no "Black Market" service and no commodity rows (StarsystemContentSource), so
/// <see cref="MarketModel.BlackMarket"/> listed nothing there although the simulated visitors (<see cref="NativeCarrierNpcTrade"/>) fill the
/// warehouse. Here the commander trades with the warehouse on the visitors' terms: buys its stock at the visitors' sale price
/// (<see cref="NativeCarrierNpcTradeOptions.SellPercent"/> of the median) and sells it any good of the visitors' catalogue at their purchase
/// price (<see cref="NativeCarrierNpcTradeOptions.BuyPercent"/>), within the room a visitor would meet (<see cref="NativeCarrierNpcTrade.WarehouseRoom"/>).
/// In 4.5 Commodity and Secure Trading share the stock ledger. The carrier bank pays and receives funds (mktS/mktB or whS/whB).
/// </summary>
internal sealed partial class NativeMarketServices
{
    /// <summary>The host's NPC trade options (set by OfflineGameData to the carrier management's); null = the defaults.</summary>
    internal Func<NativeCarrierNpcTradeOptions>? WarehouseOptions{get;set;}
    private NativeCarrierNpcTradeOptions WarehouseTerms()=>WarehouseOptions?.Invoke() is {Valid:true} options?options:NativeCarrierNpcTradeOptions.Default;

    /// <summary>The commander's own carrier when <paramref name="marketId"/> is its market and its Secure Warehouse (role blackmarket) is installed and running; else null.</summary>
    private static NativeOwnedCarrier? WarehouseCarrier(AccountState account,ulong marketId)
        =>account.NativeFleetCarrier?.ByMarket(marketId) is {} carrier&&carrier.Crew?.GetValueOrDefault(NativeCarrierNpcTrade.WarehouseRole) is {Enabled:true}?carrier:null;

    /// <summary>Share stock, visibility and pricing between listing, owner prices and both trade replies.</summary>
    private IReadOnlyList<MarketCommodity>? OwnerRows(AccountState account,ulong marketId,bool blackMarket)
    {
        var split=NativeContentBuild.LawAndDisorder(account);
        var hold=!blackMarket&&HoldCarrier(account,marketId) is {} holder?HoldRows(holder):null;
        if(!(blackMarket||split)||WarehouseCarrier(account,marketId) is not {} carrier)return hold;
        var rows=WarehouseRows(carrier,split,blackMarket);
        // An explicit private-hold test sale wins collisions at its own price. Never add the two stocks.
        return hold is null?rows:hold.Concat(rows).DistinctBy(r=>r.Id).ToArray();
    }

    internal string CarrierListFor(DatabaseState state,AccountState account,ulong systemAddress,ulong marketId,JsonElement inventory,bool blackMarket)
        =>OwnerRows(account,marketId,blackMarket) is {} rows?EconomyMappers.MarketList(inventory,rows,allowsDumping:!blackMarket)
            :ListFor(state,systemAddress,marketId,inventory,blackMarket);

    /// <summary>
    /// The warehouse's black-market rows, one per good of <see cref="NativeCarrierNpcTrade.WarehouseCatalogue"/> it holds or takes:
    /// stock = tonnes held and buyPrice = the visitors' sale price while it holds some; demand = the room it has for the good and
    /// sellPrice = fencePrice = the visitors' purchase price while that room is positive; legality "I" (the shape of the illegal rows
    /// the station black market serves, which the client shows on that screen). A good with neither is not listed.
    /// </summary>
    private IReadOnlyList<MarketCommodity> WarehouseRows(NativeOwnedCarrier carrier,bool split,bool blackMarket)
    {
        var terms=WarehouseTerms();var reference=HoldReference();
        var stock=(carrier.WarehouseStock??[]).ToDictionary(row=>row.Id,row=>row.Quantity);
        var rows=new List<MarketCommodity>();
        foreach(var good in NativeCarrierNpcTrade.WarehouseCatalogue)
        {
            if(split&&NativeCarrierNpcTrade.SecureGood(good.Id)!=blackMarket)continue;
            long held=stock.GetValueOrDefault(good.Id);
            var buy=NativeCarrierNpcTrade.Price(good.Median,terms.BuyPercent);
            var room=NativeCarrierNpcTrade.WarehouseRoom(carrier,good.Id,buy);
            if(held<=0&&room<=0)continue;
            var sell=room>0?buy:0;
            rows.Add(new MarketCommodity(good.Id,reference.Name(good.Id),reference.Category(good.Id),reference.Symbol(good.Id),held,
                held>0?NativeCarrierNpcTrade.Price(good.Median,terms.SellPercent):0,sell,blackMarket?sell:0,room,blackMarket?MarketModel.IllegalLegality:"",good.Median,
                room>0?2:0,held>0?2:0,room>0?1:0,held>0?1:0,0));
        }
        return rows;
    }

    /// <summary>
    /// market/trade with the owned carrier. Buy: the tonnes leave the warehouse stock and join the current
    /// ship's cargo as a market purchase does; the commander pays the listed buyPrice and the carrier bank receives it (wallet whS).
    /// Sell: the tonnes leave the ship's cargo and join the warehouse stock; the bank pays the listed sellPrice (wallet whB) within the
    /// warehouse's room. unitPrice must equal the listed price. Every check runs before anything moves; a failed commit restores the stock,
    /// the bank, the save, the credits and the cargo. No market delta, trade rank, BGS sale or event relief: the commander trades with his own carrier.
    /// </summary>
    private NativeDataReply WarehouseTrade(AccountState account,NativeCommanderSave save,NativeOwnedCarrier carrier,uint commodityId,TradeKind kind,long quantity,long unitPrice,
        long? finalQuantity,long? finalCredits,bool blackMarket,Func<int,string,NativeDataException> rejected)
    {
        var terms=WarehouseTerms();var reference=HoldReference();
        var good=NativeCarrierNpcTrade.WarehouseGood(commodityId)??throw rejected(409,"The Secure Warehouse does not trade that commodity.");
        if(NativeContentBuild.LawAndDisorder(account)&&NativeCarrierNpcTrade.SecureGood(commodityId)!=blackMarket)
            throw rejected(409,"This commodity belongs to the other carrier market.");
        var buying=kind==TradeKind.Buy;
        var price=NativeCarrierNpcTrade.Price(good.Median,buying?terms.SellPercent:terms.BuyPercent);
        if(unitPrice!=price)throw rejected(409,"Native market price differs from the Secure Warehouse price.");
        var stocked=(carrier.WarehouseStock??[]).FirstOrDefault(row=>row.Id==commodityId)?.Quantity??0;
        if(buying&&quantity>stocked)throw rejected(409,"The Secure Warehouse holds less of that commodity than the purchase.");
        if(!buying&&quantity>NativeCarrierNpcTrade.WarehouseRoom(carrier,commodityId,price))
            throw rejected(409,"The Secure Warehouse has no room or funds for that sale.");
        if(quantity>ushort.MaxValue)throw rejected(409,"Native cargo exceeds its local bound.");

        var current=save.ExportCurrent(account).Snapshot;
        var commanderId=current.CommanderNativeId;
        var vessel=current.Vessels.Single(ship=>ship.Id==current.CurrentVesselId);
        var cargo=vessel.Cargo.ToList();
        // Clean rows only (stolen trades are refused by the caller): a sale never takes stolen units, a purchase never joins a stolen stack.
        bool Good(NativeCargoSnapshot row)=>!NativeCargoDocuments.IsMission(row)&&reference.IdForSymbol(row.Commodity)==commodityId;
        bool Matches(NativeCargoSnapshot row)=>Good(row)&&!NativeCargoDocuments.IsStolen(row);
        var held=cargo.Where(Matches).Sum(row=>(long)row.Quantity);
        var other=cargo.Where(Good).Sum(row=>(long)row.Quantity)-held;
        long amount,nextCredits;
        try{amount=checked(price*quantity);nextCredits=checked(account.Commander.Credits+(buying?-amount:amount));}
        catch(OverflowException){throw rejected(409,"Native market trade exceeds the credit bound.");}
        if(nextCredits<0)throw rejected(409,"Insufficient credits for this native market trade.");
        if(nextCredits>MaximumCredits)throw rejected(409,"Native market trade exceeds the credit bound.");
        if(buying&&carrier.Balance>long.MaxValue-amount)throw rejected(409,"Native market trade exceeds the credit bound.");
        if(buying)
        {
            if(cargo.Sum(row=>(long)row.Quantity)+quantity>NativeStationModel.CargoCapacity(vessel))
                throw rejected(409,"Insufficient cargo capacity for this native market purchase.");
            var stack=cargo.FindIndex(row=>Matches(row)&&row.Owner==commanderId&&row.Quantity+quantity<=ushort.MaxValue);
            if(stack>=0)cargo[stack]=cargo[stack] with{Quantity=checked(cargo[stack].Quantity+(uint)quantity),TotalValue=checked(cargo[stack].TotalValue+amount)};
            else
            {
                if(cargo.Count>=MaximumCargoStacks)throw rejected(409,"Native cargo exceeds its local bound.");
                cargo.Add(new NativeCargoSnapshot{Commodity=reference.Symbol(commodityId).ToLowerInvariant(),Owner=commanderId,Quantity=(uint)quantity,TotalValue=amount,
                    Origin=carrier.MarketId,Marked=0});
            }
        }
        else
        {
            if(held<quantity)throw rejected(409,"Insufficient cargo for this native market sale.");
            var remaining=quantity;
            for(var index=0;index<cargo.Count&&remaining>0;)
            {
                var row=cargo[index];
                if(!Matches(row)||row.Quantity==0){index++;continue;}
                var take=(uint)Math.Min(row.Quantity,remaining);remaining-=take;
                var left=row.Quantity-take;
                if(left==0){cargo.RemoveAt(index);continue;}
                cargo[index]=row with{Quantity=left,TotalValue=checked((long)((Int128)row.TotalValue*left/row.Quantity))};
                index++;
            }
        }
        var heldAfter=buying?held+quantity:held-quantity;
        if(finalQuantity is {} reportedQuantity&&!FinalQuantityAgrees(reportedQuantity,heldAfter,other))
            throw rejected(409,"Native market final quantity differs from the local cargo.");
        if(finalCredits is {} reportedCredits&&reportedCredits!=nextCredits)
            throw rejected(409,"Native market final balance differs from the local credit calculation.");
        if(account.Commander.Revision is long.MaxValue)throw rejected(409,"Native inventory revision exhausted.");

        var now=clock();
        var previous=(Save:save,Credits:account.Commander.Credits,Cargo:account.Commander.Cargo,Revision:account.Commander.Revision,Balance:carrier.Balance,
            Stock:carrier.WarehouseStock?.Select(row=>UnknownMembers.Carry(row,new NativeCarrierStock{Id=row.Id,Quantity=row.Quantity})).ToList());
        var vessels=save.Snapshot.Vessels.Select(ship=>ship.Id==save.Snapshot.CurrentVesselId?ship with{Cargo=cargo.ToArray()}:ship).ToArray();
        var candidate=save with{Snapshot=save.Snapshot with{Credits=nextCredits,Vessels=vessels}};
        NativeDataReply reply;
        try
        {
            account.NativeSave=candidate;account.Commander.Credits=nextCredits;
            account.Commander.Cargo=cargo.Select((row,i)=>new InventoryStack{Id=NativeCommanderProjection.CargoKey(i),Name=row.Commodity,Quantity=checked((int)row.Quantity),Category="cargo"}).ToList();
            account.Commander.Revision=checked(previous.Revision+1);
            candidate.ValidateCurrent(account);
            NativeCarrierNpcTrade.StoreWarehouse(carrier,commodityId,buying?-(int)quantity:(int)quantity);
            // The carrier wallet (CARRIER-WALLET.md): the owner traded with his own warehouse (frequent: rolled up per UTC day after 48 h).
            var code=blackMarket?(buying?NativeCarrierWallet.WarehouseSales:NativeCarrierWallet.WarehousePurchases)
                :(buying?NativeCarrierWallet.MarketSales:NativeCarrierWallet.MarketPurchases);
            NativeCarrierWallet.Apply(carrier,buying?amount:-amount,code,
                new Dictionary<string,string>{["n"]=quantity.ToString(CultureInfo.InvariantCulture),["who"]="cmdr"},now/1000,frequent:true);
            using var inventory=Inventory(account);
            reply=new(200,EconomyMappers.MarketTrade(nextCredits,save.Profile.Debt,inventory.RootElement,now,OwnerRows(account,carrier.MarketId,blackMarket)!,allowsDumping:!blackMarket));
        }
        catch
        {
            account.NativeSave=previous.Save;account.Commander.Credits=previous.Credits;account.Commander.Cargo=previous.Cargo;account.Commander.Revision=previous.Revision;
            // The wallet row is the last state change (a journal appends only on commit); the store discards a throwing dispatch anyway (StateStore.UpdateLocked loads afresh).
            NativeCarrierWallet.RestoreUncommitted(carrier,previous.Balance);carrier.WarehouseStock=previous.Stock;
            throw;
        }
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.warehouse.trade","The commander traded with his carrier's Secure Warehouse.",
            new Dictionary<string,string?>{["kind"]=buying?"buy":"sell",["commodityId"]=commodityId.ToString(CultureInfo.InvariantCulture),
                ["quantity"]=quantity.ToString(CultureInfo.InvariantCulture),["amount"]=amount.ToString(CultureInfo.InvariantCulture),
                ["warehouseStock"]=NativeCarrierManagement.WarehouseStocked(carrier).ToString(CultureInfo.InvariantCulture)});
        return reply;
    }
}
