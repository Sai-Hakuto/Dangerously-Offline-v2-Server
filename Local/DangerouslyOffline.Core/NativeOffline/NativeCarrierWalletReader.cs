using System.Globalization;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

/// <summary>
/// The terminal's read of a carrier wallet (contract "4.9 Кошелёк носителя", CARRIER-WALLET.md): summary, per-category totals, chart buckets and a
/// filtered, paged list of rows, newest first. Read-only. Periods are UTC-day aligned like the commander wallet (API-CONTRACT.md 4.2): "today" is
/// the current UTC day in hourly buckets, "7d" / "30d" / "60d" the current UTC day and the 6 / 29 / 59 days before it in daily buckets.
/// </summary>
internal static class NativeCarrierWalletReader
{
    internal const int DefaultLimit=50,MaximumLimit=100;
    internal const long HourSeconds=3_600;
    internal static readonly string[] Periods=["today","7d","30d","60d"];
    internal static readonly string[] Kinds=["all","income","expense","transfer"];
    internal static int? Days(string? period)=>period switch{"today"=>1,"7d"=>7,"30d"=>30,"60d"=>60,_=>null};

    internal sealed record Reserved(long Orders,long Upkeep,long BarOrders);
    /// <summary>Income and expense of the i/e categories (transfers never count), net, the moving transfers, the bank and its reserves.</summary>
    internal sealed record Summary(long Income,long Expense,long Net,long Transfers,long Balance,long Available,Reserved Reserved);
    internal sealed record CategoryTotal(string Code,string Label,string Kind,long Income,long Expense);
    internal sealed record Bucket(long StartUnix,long Income,long Expense,long BalanceEnd);
    internal sealed record Row(long Seq,long Utc,long Amount,string Code,string Label,string Kind,string Text,string? Place,ulong System,long BalanceAfter,bool MovesBalance,bool DailyTotal);
    internal sealed record View(string Period,long From,long To,Summary Summary,IReadOnlyList<CategoryTotal> ByCategory,string BucketUnit,IReadOnlyList<Bucket> Buckets,
        IReadOnlyList<Row> Rows,string? NextCursor,int Retained,long? LifetimeSince,IReadOnlyList<CategoryTotal> Lifetime);

    /// <summary>
    /// The wallet of <paramref name="carrier"/> at <paramref name="now"/>. Throws <see cref="ArgumentException"/> (ParamName = the field) for an
    /// unknown period, kind or category or a malformed cursor; <paramref name="limit"/> is clamped to 1..<see cref="MaximumLimit"/>.
    /// </summary>
    /// <param name="cursor">The last seq seen (rows strictly older are returned); null = from the newest.</param>
    /// <param name="systemName">Resolves a row's system to its name (the row's place); null or a failing lookup: no place.</param>
    internal static View Read(NativeOwnedCarrier carrier,long now,string period="7d",string kind="all",string? category=null,string? cursor=null,
        int limit=DefaultLimit,Func<ulong,string?>? systemName=null)
    {
        var days=Days(period)??throw new ArgumentException("Unknown wallet period.","period");
        if(!Kinds.Contains(kind))throw new ArgumentException("Unknown wallet kind.","kind");
        if(category is not null&&!NativeCarrierWallet.Known(category))throw new ArgumentException("Unknown wallet category.","category");
        long? before=null;
        if(cursor is not null)before=long.TryParse(cursor,NumberStyles.None,CultureInfo.InvariantCulture,out var seq)?seq:throw new ArgumentException("Invalid wallet cursor.","cursor");
        limit=Math.Clamp(limit,1,MaximumLimit);
        var rows=carrier.Wallet?.Rows??[];
        var day=NativeCarrierWallet.DayStart(now);
        var from=day-(days-1)*NativeCarrierWallet.DaySeconds;
        var inPeriod=rows.Where(row=>row.Utc>=from).ToArray();

        var byCategory=Totals(inPeriod.GroupBy(row=>row.Code).ToDictionary(group=>group.Key,group=>(group.Where(row=>row.Amount>0).Sum(row=>row.Amount),group.Where(row=>row.Amount<0).Sum(row=>row.Amount))));
        long income=0,expense=0,transfers=0;
        foreach(var row in inPeriod)
        {
            var of=NativeCarrierWallet.Of(row.Code);
            switch(of.Kind)
            {
                case NativeCarrierWallet.Kind.Income:income=checked(income+row.Amount);break;
                case NativeCarrierWallet.Kind.Expense:expense=checked(expense+row.Amount);break;
                default:if(of.Moves)transfers=checked(transfers+row.Amount);break;
            }
        }
        var allocated=NativeCarrierManagement.BartenderAllocated(carrier);
        var summary=new Summary(income,expense,checked(income+expense),transfers,carrier.Balance,NativeCarrierManagement.Available(carrier),
            new(checked(allocated+NativeCarrierManagement.OrdersReserved(carrier)),carrier.ReservedBalance,allocated));

        // Buckets: hourly over today (up to the current hour), daily otherwise; balanceEnd carries the last row's balance forward.
        var size=days==1?HourSeconds:NativeCarrierWallet.DaySeconds;
        var count=days==1?(int)((now-from)/HourSeconds)+1:days;
        var buckets=new List<Bucket>(count);
        var balance=rows.Count==0?carrier.Balance:Before(rows[0]);
        var index=0;
        for(var bucket=0;bucket<count;bucket++)
        {
            var start=from+bucket*size;var end=start+size;
            long bucketIncome=0,bucketExpense=0;
            while(index<rows.Count&&rows[index].Utc<end)
            {
                var row=rows[index++];
                balance=row.BalanceAfter;
                if(row.Utc<start)continue;
                var of=NativeCarrierWallet.Of(row.Code);
                if(of.Kind==NativeCarrierWallet.Kind.Income)bucketIncome=checked(bucketIncome+row.Amount);
                else if(of.Kind==NativeCarrierWallet.Kind.Expense)bucketExpense=checked(bucketExpense+row.Amount);
            }
            buckets.Add(new(start,bucketIncome,bucketExpense,balance));
        }

        var page=new List<Row>(limit);string? next=null;
        for(var i=rows.Count-1;i>=0;i--)
        {
            var row=rows[i];
            if(row.Utc<from)break;
            if(before is {} limitSeq&&row.Seq>=limitSeq)continue;
            var of=NativeCarrierWallet.Of(row.Code);
            if(category is not null&&row.Code!=category||kind!="all"&&of.KindName!=kind)continue;
            if(page.Count==limit){next=page[^1].Seq.ToString(CultureInfo.InvariantCulture);break;}
            page.Add(new(row.Seq,row.Utc,row.Amount,row.Code,of.Label,of.KindName,NativeCarrierWalletText.Text(row),Place(row.System,systemName),row.System,row.BalanceAfter,of.Moves,
                row.Roll==NativeCarrierWalletRow.DailyTotal));
        }

        var lifetime=Totals((carrier.Wallet?.Lifetime??new()).ToDictionary(pair=>pair.Key,pair=>(pair.Value.Income,pair.Value.Expense)));
        return new(period,from,now,summary,byCategory,days==1?"hour":"day",buckets,page,next,rows.Count,carrier.Wallet?.SinceUnix,lifetime);
    }

    /// <summary>The balance before <paramref name="row"/> (a non-moving row leaves it as it was).</summary>
    private static long Before(NativeCarrierWalletRow row)=>NativeCarrierWallet.Of(row.Code).Moves?row.BalanceAfter-row.Amount:row.BalanceAfter;

    /// <summary>Every known category in display order (zeros included), then any unknown code present, with its income and expense sums.</summary>
    private static IReadOnlyList<CategoryTotal> Totals(Dictionary<string,(long Income,long Expense)> sums)
        =>NativeCarrierWallet.Categories.Select(category=>category.Code).Concat(sums.Keys.Where(code=>!NativeCarrierWallet.Known(code)).Order(StringComparer.Ordinal))
            .Select(code=>{var of=NativeCarrierWallet.Of(code);var sum=sums.GetValueOrDefault(code);return new CategoryTotal(code,of.Label,of.KindName,sum.Income,sum.Expense);}).ToArray();

    private static string? Place(ulong system,Func<ulong,string?>? systemName)
    {
        if(system==0||systemName is null)return null;
        // POLICY: a name is cosmetic; any lookup fault means no place, never a failed read.
        try{return systemName(system) is {Length:>0} name?name:null;}
        catch(Exception error)when(error is not OutOfMemoryException){return null;}
    }

    internal static string Iso(long unix)=>DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture);

    /// <summary>The contract body ("data" of the envelope, API-CONTRACT.md section 3) of <paramref name="view"/>: camelCase, ids as strings, times ISO-8601 UTC.</summary>
    internal static JsonObject ToJson(View view)
    {
        static JsonObject Category(CategoryTotal total)=>new(){["code"]=total.Code,["label"]=total.Label,["kind"]=total.Kind,["income"]=total.Income,["expense"]=total.Expense};
        var day=view.BucketUnit=="day";
        return new()
        {
            ["period"]=view.Period,["from"]=Iso(view.From),["to"]=Iso(view.To),
            ["summary"]=new JsonObject{["income"]=view.Summary.Income,["expense"]=view.Summary.Expense,["net"]=view.Summary.Net,["transfers"]=view.Summary.Transfers,
                ["balance"]=view.Summary.Balance,["available"]=view.Summary.Available,
                ["reserved"]=new JsonObject{["orders"]=view.Summary.Reserved.Orders,["upkeep"]=view.Summary.Reserved.Upkeep,["barOrders"]=view.Summary.Reserved.BarOrders}},
            ["categories"]=new JsonArray(view.ByCategory.Select(total=>(JsonNode)Category(total)).ToArray()),
            ["series"]=new JsonObject{["bucket"]=view.BucketUnit,["points"]=new JsonArray(view.Buckets.Select(bucket=>(JsonNode)new JsonObject
                {["start"]=day?Iso(bucket.StartUnix)[..10]:Iso(bucket.StartUnix),["income"]=bucket.Income,["expense"]=bucket.Expense,["balanceEnd"]=bucket.BalanceEnd}).ToArray())},
            ["items"]=new JsonArray(view.Rows.Select(row=>(JsonNode)new JsonObject
            {
                ["seq"]=row.Seq.ToString(CultureInfo.InvariantCulture),["utc"]=Iso(row.Utc),["amount"]=row.Amount,["balanceAfter"]=row.BalanceAfter,["kind"]=row.Kind,
                ["code"]=row.Code,["label"]=row.Label,["text"]=row.Text,
                ["place"]=row.Place is {} place?new JsonObject{["systemAddress"]=row.System.ToString(CultureInfo.InvariantCulture),["system"]=place}:null,
                ["movesBalance"]=row.MovesBalance,["dailyTotal"]=row.DailyTotal,
            }).ToArray()),
            ["nextCursor"]=view.NextCursor,["retained"]=view.Retained,
            ["lifetimeSince"]=view.LifetimeSince is {} since?Iso(since):null,
            ["lifetime"]=new JsonArray(view.Lifetime.Select(total=>(JsonNode)Category(total)).ToArray()),
        };
    }
}
