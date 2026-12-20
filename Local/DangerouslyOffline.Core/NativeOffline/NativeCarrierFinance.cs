namespace DangerouslyOffline.Core;

/// <summary>
/// C.A.C.S. owner finance cards for 337337. This is a read-only projection of the exchange inventories and bank
/// journal. A delivery order, private cargo and service revenue are not commodity market transactions.
/// </summary>
internal sealed class NativeCarrierFinance
{
    internal const int Weeks=8;
    internal sealed class Section
    {
        internal long StockValue { get; private set; }
        internal int TypesForSale { get; private set; }
        internal int UnitsForSale { get; private set; }
        internal long AllTimeProfit { get; private set; }
        internal long[] History { get; }=new long[Weeks];

        internal void Stock(int quantity,long median,int sellPercent,bool open)
        {
            // A suspended service still holds inventory, but its items cannot be bought.
            StockValue=Add(StockValue,NativeCarrierNpcTrade.Price(median,sellPercent)*quantity);
            if(open){TypesForSale++;UnitsForSale+=quantity;}
        }

        internal void Include(NativeCarrierWalletTotal total)
        {
            // Expense is signed. Lifetime covers even the rows lost to retention.
            AllTimeProfit=Add(AllTimeProfit,Add(total.Income,total.Expense));
        }

        internal void Record(int index,long amount)=>History[index]=Add(History[index],amount);
        private static long Add(long a,long b)=>(long)Int128.Clamp((Int128)a+b,long.MinValue,long.MaxValue);
    }

    internal Section Market { get; }=new();
    internal Section Warehouse { get; }=new();
    internal Section Bar { get; }=new();

    private Section? Department(string code)=>code switch
    {
        NativeCarrierWallet.BarSales or NativeCarrierWallet.BarPurchases=>Bar,
        NativeCarrierWallet.WarehouseSales or NativeCarrierWallet.WarehousePurchases=>Warehouse,
        NativeCarrierWallet.MarketSales or NativeCarrierWallet.MarketPurchases=>Market,
        _=>null
    };

    internal static NativeCarrierFinance Read(NativeOwnedCarrier carrier,NativeCarrierNpcTradeOptions terms,long now)
    {
        var cards=new NativeCarrierFinance();
        var bar=carrier.Crew?.GetValueOrDefault(NativeCarrierNpcTrade.BarRole) is {Enabled:true};
        var warehouse=carrier.Crew?.GetValueOrDefault(NativeCarrierNpcTrade.WarehouseRole) is {Enabled:true};
        // Stock records are unique per id. Only price rows that the relevant exchange can actually serve.
        foreach(var row in carrier.BartenderStock??[])
            if(row.Quantity>0&&NativeCarrierNpcTrade.BarMedian(row.Id) is {} median)
                cards.Bar.Stock(row.Quantity,median,terms.SellPercent,bar);
        foreach(var row in carrier.WarehouseStock??[])
            if(row.Quantity>0&&NativeCarrierNpcTrade.WarehouseGood(row.Id) is {} good)
                (NativeCarrierNpcTrade.SecureGood(good.Id)?cards.Warehouse:cards.Market).Stock(row.Quantity,good.Median,terms.SellPercent,warehouse);
        if(carrier.Wallet is not {} wallet)return cards;
        foreach(var (code,total) in wallet.Lifetime)cards.Department(code)?.Include(total);

        // POLICY: seven past upkeep weeks followed by the current week (Thursday at 07:00 UTC).
        var first=NativeCarrierUpkeep.Week(now)-(Weeks-1);
        foreach(var row in wallet.Rows)
        {
            if(row.Utc<0||row.Utc>now||cards.Department(row.Code) is not {} card)continue;
            var index=NativeCarrierUpkeep.Week(row.Utc)-first;
            if(index>=0&&index<Weeks)card.Record((int)index,row.Amount);
        }
        return cards;
    }
}
