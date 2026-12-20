using System.Globalization;
using System.Text;

namespace DangerouslyOffline.Core;

/// <summary>
/// POLICY mod (CARRIER-ORDERS.md, CHAT-COMMANDS.md): <c>/carrier order ...</c> and <c>/carrier orders</c>, the chat face of
/// <see cref="NativeCarrierOrderService"/> (the same calls the terminal will make). Replies are short plain-English mails (subject "Carrier orders",
/// an unread one is replaced). The quote the last <c>/carrier order &lt;commodity&gt; &lt;tonnes&gt; &lt;premium%&gt;</c> showed is remembered in memory
/// for <c>/carrier order go</c> (valid 5 minutes, as every quote).
/// </summary>
internal sealed partial class NativeChatCommands
{
    internal const string OrdersSubject="Carrier orders";
    /// <summary>The order service (null: delivery orders are not available on this host).</summary>
    internal NativeCarrierOrderService? Orders{get;init;}
    /// <summary>The quote the last <c>/carrier order ...</c> showed (in memory; calls are serialized).</summary>
    private string? shownQuote;

    private (string,string,string) CarrierOrders(AccountState account,long now)
    {
        if(Orders is not {} orders)return (OrdersSubject,"Delivery orders are not available on this server.","off");
        try{return (OrdersSubject,OrderList(orders.Read(account),now),"orders");}
        catch(NativeCarrierOrderException error){return (OrdersSubject,"Orders: "+error.Message,error.Code);}
    }

    private (string,string,string) CarrierOrder(AccountState account,string[] rest,long now)
    {
        if(Orders is not {} orders)return (OrdersSubject,"Delivery orders are not available on this server.","off");
        try
        {
            switch(rest)
            {
                case []:return (OrdersSubject,OrderUsage+"\n\n"+OrderList(orders.Read(account),now),"usage");
                case ["go" or "place" or "confirm"]:
                {
                    if(shownQuote is not {} id||orders.CachedQuote(id) is not {} quote)return (OrdersSubject,"Ask for a quote first: "+OrderUsage,"usage");
                    var view=orders.Place(account,id,quote.Total);shownQuote=null;
                    return (OrdersSubject,"Order "+view.Id+" placed: "+Tonnes(view.Tonnes)+" of "+view.Name+" at "+Credits(view.UnitPrice)+"/t (+"+view.PremiumPct+" %). "
                        +Credits(quote.Total)+" are reserved from the carrier's balance; each batch is paid on delivery. Now looking for a contractor (about "
                        +Wait(quote.FindMinutes)+").","placed");
                }
                case ["cancel",var id]:
                {
                    var result=orders.Cancel(account,id);
                    var underWay=result.Order.NextBatchUtc is not null;
                    return (OrdersSubject,"Order "+result.Order.Id+" cancelled after "+Tonnes(result.Order.Delivered)+" of "+Tonnes(result.Order.Tonnes)+". "
                        +Credits(result.Refunded)+" returned to the carrier's balance"+(underWay?"; the batch already under way is still delivered and paid.":"."),"cancelled");
                }
                case ["premium",var id,var text]:
                {
                    if(Percent(text) is not {} pct)return (OrdersSubject,"Usage: /carrier order premium <id> <0-100>%","usage");
                    var quote=orders.PremiumQuote(account,id,pct);
                    var view=orders.Premium(account,id,pct,quote.QuoteId);
                    return (OrdersSubject,"Order "+view.Id+": premium now +"+view.PremiumPct+" % ("+Credits(view.UnitPrice)+"/t, "+Credits(quote.Total)+" reserved). "
                        +"The search starts again (about "+Wait(quote.FindMinutes)+").","premium");
                }
                case ["cancel" or "premium",..]:return (OrdersSubject,OrderUsage,"usage");
                default:return Quote(account,orders,rest);
            }
        }
        catch(NativeCarrierOrderException error){return (OrdersSubject,"Order: "+error.Message,error.Code);}
    }

    private const string OrderUsage="Usage: /carrier order <commodity> <tonnes> <premium%> (e.g. /carrier order tritium 5000 25%), then /carrier order go. "
        +"/carrier orders lists them; /carrier order cancel <id>; /carrier order premium <id> <pct>.";

    private (string,string,string) Quote(AccountState account,NativeCarrierOrderService orders,string[] rest)
    {
        if(rest.Length<3||Quantity(rest[^2]) is not {} tonnes||Percent(rest[^1]) is not {} pct)return (OrdersSubject,OrderUsage,"usage");
        var name=string.Join(' ',rest[..^2]);
        var items=orders.Goods(account,name).Items;
        var folded=NativeCarrierOrderService.Fold(name);
        var exact=items.Where(item=>NativeCarrierOrderService.Fold(item.Name)==folded).ToArray();
        if(items.Count==0)return (OrdersSubject,"No commodity called \""+Clip(name)+"\" is known.","unknown-commodity");
        if(exact.Length!=1&&items.Count>1)
        {
            var list=new StringBuilder("Several commodities match \""+Clip(name)+"\":");
            foreach(var item in items)list.Append("\n- ").Append(item.Name).Append(item.AvgPrice is {} avg?" ("+Credits(avg)+"/t nearby)":" (not sold nearby)")
                .Append(item.Illegal?", illegal":"");
            return (OrdersSubject,list.Append("\nType the full name.").ToString(),"ambiguous");
        }
        var good=exact.Length==1?exact[0]:items[0];
        var quote=orders.Quote(account,good.CommodityId,tonnes,pct);
        shownQuote=quote.QuoteId;
        var text=new StringBuilder();
        text.Append("Quote: ").Append(Tonnes(quote.Tonnes)).Append(" of ").Append(quote.Name).Append(" at +").Append(quote.PremiumPct).Append(" %.");
        text.Append("\nAverage price ").Append(Credits(quote.AvgPrice)).Append("/t over the ").Append(quote.MarketsCounted).Append(quote.MarketsCounted==1?" nearest market":" nearest markets")
            .Append("; with the premium ").Append(Credits(quote.UnitPrice)).Append("/t. Total ").Append(Credits(quote.Total)).Append('.');
        text.Append("\nBought at ").Append(quote.Source.Station).Append(", ").Append(quote.Source.System).Append(" (").Append(Ly(quote.Source.DistanceLy)).Append(").");
        text.Append("\nA contractor accepts in about ").Append(Wait(quote.FindMinutes)).Append(". Likely contractors:");
        foreach(var outlook in quote.Outlook.Where(o=>o.Share>=0.03))
            text.Append("\n- ").Append(Class(outlook.Class)).Append(" (").Append(outlook.Ships).Append("): ").Append(Math.Round(outlook.Share*100)).Append(" %, ")
                .Append(Tonnes(outlook.PerTrip)).Append(" per trip, delivery about ").Append(Wait(outlook.DeliveryMinutes));
        text.Append("\nAvailable after the reserve: ").Append(Credits(quote.BalanceAfter)).Append('.');
        if(quote.BalanceAfter<0)text.Append(" NOT ENOUGH: deposit credits to the carrier first.");
        if(pct<10)text.Append("\nAt a premium below 10 % nobody may take the order for a long time.");
        if(quote.CommodityId==NativeCarrierManagement.TritiumCommodityId.ToString(CultureInfo.InvariantCulture))
            text.Append("\nTritium lands in the cargo hold and tops the depot up below 30 %.");
        text.Append("\n/carrier order go places it (valid for 5 minutes).");
        return (OrdersSubject,text.ToString(),"quoted");
    }

    private static string OrderList(CarrierOrdersRead read,long now)
    {
        var lines=new List<string>();
        var e=read.Eligible;
        lines.Add("Carrier orders: "+(e.Ok?"open":"closed ("+string.Join(", ",e.Reasons.Select(Reason))+")")
            +(e.NearestPopulated is {} near?"; nearest populated system "+(near.DistanceLy==0?"is the carrier's own":near.Name+" at "+Ly(near.DistanceLy)):"")+".");
        if(e.DeliveriesPaused is {} paused)lines.Add("Deliveries paused: "+PauseText(paused.Code)+".");
        lines.Add("Hold: "+Tonnes(read.Hold.Free)+" free for orders of "+Tonnes(read.Hold.Capacity)+"; reserved for orders "+Credits(read.Reserved)+"; balance "+Credits(read.Balance)+".");
        var shown=read.Orders.Where(o=>o.Status is not("done" or "cancelled")).Concat(read.Orders.Where(o=>o.Status is "done" or "cancelled").Take(3)).ToArray();
        if(shown.Length==0)lines.Add("No orders yet. "+OrderUsage);
        foreach(var order in shown)
        {
            var line=order.Id+": "+Tonnes(order.Tonnes)+" of "+order.Name+" (+"+order.PremiumPct+" %), "+order.Status;
            if(order.Contractor is {} c)line+=", "+c.Name+" ("+c.Ship+")";
            line+=", "+Tonnes(order.Delivered)+" delivered, "+Credits(order.Paid)+" paid";
            if(order.Status=="searching")line+=", looking for a contractor since "+NativeCarrierManagement.Utc(Unix(order.SearchingSinceUtc));
            if(order.NextBatchUtc is {} next)line+=", next batch "+When(Unix(next),now);
            if(order.PausedReason is {} reason)line+=" ("+PauseText(reason.Code)+")";
            lines.Add(line+".");
        }
        return string.Join("\n",lines);
    }

    private static string Reason(string code)=>code switch
    {
        "no_contact"=>"no running bar or Secure Warehouse","far_from_populated"=>"more than 50 ly from populated space","hold_full"=>"no free space",
        "catalog_loading"=>"system catalogue loading",_=>code,
    };
    private static string PauseText(string code)=>code switch
    {
        "jumping"=>"the carrier is jumping","far_from_populated"=>"more than 50 ly from populated space","suspended"=>"you were away 30 days",_=>code,
    };
    private static string Class(string key)=>key switch{"small"=>"Small haulers","medium"=>"Medium haulers","large"=>"Large haulers","wing"=>"Wing of large haulers",_=>key};
    private static string Tonnes(long tonnes)=>tonnes.ToString("#,0",CultureInfo.InvariantCulture)+" t";
    private static string Wait(int minutes)=>minutes>=90?(minutes/60.0).ToString("0.#",CultureInfo.InvariantCulture)+" h":Math.Max(1,minutes)+" min";
    private static int? Percent(string text)=>int.TryParse(text.TrimEnd('%'),NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:null;
    private static int? Quantity(string text)=>int.TryParse(text.Replace(",","").Replace("_","").TrimEnd('t'),NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:null;
}
