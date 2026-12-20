using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

// ---- the terminal API shapes (contract 4.10 of the carrier route design, section 8.7; ids are strings, times ISO-8601 UTC) ----

internal sealed record CarrierOrderPlaceRef(string Name,double DistanceLy);
internal sealed record CarrierOrderPause(string Code,string Label);
internal sealed record CarrierOrdersEligibility(bool Ok,IReadOnlyList<string> Reasons,string? Contact,CarrierOrderPlaceRef? NearestPopulated,double LimitLy,
    CarrierOrderPause? DeliveriesPaused);
internal sealed record CarrierOrderHoldItem(string CommodityId,string Name,int Tonnes);
/// <summary>Used: the carrier's used space (crew, warehouse, hold); Free: what a new order may still take (free space less the tonnes still to arrive).</summary>
internal sealed record CarrierOrdersHold(int Used,int Free,int Capacity,IReadOnlyList<CarrierOrderHoldItem> Items);
internal sealed record CarrierOrderContractorView(string Name,string Class,string Ship,int Ships,int PerTrip,int TripMinutes);
internal sealed record CarrierOrderTrips(int Done,int Total);
internal sealed record CarrierOrderLogLine(string Utc,string Text);
/// <summary>The Order of contract 4.10. Status: searching | delivering | paused | done | cancelled.</summary>
internal sealed record CarrierOrderView(string Id,string CommodityId,string Name,int Tonnes,int PremiumPct,long UnitPrice,string Status,CarrierOrderPause? PausedReason,
    string PlacedUtc,string SearchingSinceUtc,CarrierOrderContractorView? Contractor,int Delivered,long Paid,CarrierOrderTrips Trips,string? NextBatchUtc,
    IReadOnlyList<CarrierOrderLogLine> Log);
/// <summary>GET carrier/orders.</summary>
internal sealed record CarrierOrdersRead(CarrierOrdersEligibility Eligible,CarrierOrdersHold Hold,long Reserved,long Balance,IReadOnlyList<CarrierOrderView> Orders)
{
    internal CacsFuelOffer? Fuel{get;init;}
    internal bool FuelService{get;init;}
}
internal sealed record CarrierOrderSellerRef(string Station,string System,double DistanceLy);
internal sealed record CarrierOrderGoodItem(string CommodityId,string Name,bool Illegal,long? AvgPrice,int MarketsCounted,CarrierOrderSellerRef? NearestSeller);
/// <summary>GET carrier/orders/goods.</summary>
internal sealed record CarrierOrderGoods(IReadOnlyList<CarrierOrderGoodItem> Items);
internal sealed record CarrierOrderOutlook(string Class,string Label,string Ships,double Share,int PerTrip,int DeliveryMinutes);
/// <summary>POST carrier/orders/quote. BalanceAfter: the available balance after the reserve (the balance itself does not move at placement).</summary>
internal sealed record CarrierOrderQuote(string QuoteId,string ExpiresUtc,string CommodityId,string Name,int Tonnes,long UnitPrice,long AvgPrice,int MarketsCounted,
    int PremiumPct,long Total,long BalanceAfter,CarrierOrderSellerRef Source,int FindMinutes,IReadOnlyList<CarrierOrderOutlook> Outlook,IReadOnlyList<string> Warnings);
/// <summary>POST carrier/orders/{id}/cancel.</summary>
internal sealed record CarrierOrderCancel(CarrierOrderView Order,long Refunded);

/// <summary>
/// The delivery-order service surface (CARRIER-ORDERS.md; contract 4.10: Read, Goods, Quote, Place, Premium, Cancel), shared by the chat commands and,
/// later, the terminal OverlayApi. Every method runs inside the caller's dispatch transaction after the carrier pre-pass and returns plain records;
/// a refusal throws <see cref="NativeCarrierOrderException"/> before anything changes. Display texts (labels, warnings, log lines) are Russian, as
/// the terminal contract's display fields; chat formats its own English.
/// </summary>
internal sealed class NativeCarrierOrderService(NativeCarrierManagement management,Func<long> clock)
{
    /// <summary>POLICY: a quote is valid 5 minutes, at most 16 are kept (the oldest dropped).</summary>
    internal const long QuoteLifetimeSeconds=300;
    internal const int MaximumQuotes=16,MaximumGoods=8;
    private readonly object gate=new();
    private readonly List<Cached> quotes=[];
    private long counter;
    private sealed record Cached(string Id,long Expires,ulong CarrierId,ulong System,CarrierOrderQuote Quote,NativeCarrierManagement.OrderDraft Draft);

    private ICarrierOrderWorld World=>management.OrderWorld??throw Loading();

    // ---- reads ----

    internal CarrierOrdersRead Read(AccountState account)
    {
        var carrier=Carrier(account);var now=clock();
        var items=(carrier.CargoHold??[]).Select(row=>new CarrierOrderHoldItem(Id(row.Id),GoodName((uint)row.Id),row.Quantity)).ToArray();
        var hold=new CarrierOrdersHold(NativeCarrierManagement.UsedSpace(carrier),NativeCarrierManagement.OrderableSpace(carrier),carrier.CargoCapacity,items);
        var timedHistory=NativeContentBuild.LawAndDisorder(account);
        var orders=(carrier.Orders?.Items??[]).Where(order=>!timedHistory||!order.Expired(now)).Reverse().Select(order=>View(carrier,order,now)).ToArray();
        return new(Eligibility(carrier),hold,NativeCarrierManagement.OrdersReserved(carrier),carrier.Balance,orders)
            {Fuel=management.FuelOffer(account,automatic:false),FuelService=NativeContentBuild.LawAndDisorder(account)};
    }

    /// <summary>Up to <paramref name="limit"/> (1-8) goods matching <paramref name="query"/> (empty: the goods sold nearest), with their price near the carrier.</summary>
    internal CarrierOrderGoods Goods(AccountState account,string? query,int limit=MaximumGoods)
    {
        var carrier=Carrier(account);
        var world=World;
        var vicinity=Vicinity(world,carrier);
        var folded=Fold(query??"");
        var hits=world.Goods.Select(good=>(Good:good,Rank:folded.Length==0?0:Rank(good,folded),Sellers:vicinity.Of(good.Id)))
            .Where(hit=>hit.Rank<int.MaxValue&&(folded.Length>0||hit.Sellers.Count>0))
            .OrderBy(hit=>hit.Rank).ThenBy(hit=>hit.Sellers.Count>0?0:1).ThenBy(hit=>hit.Sellers.Count>0?hit.Sellers[0].DistanceLy:0).ThenBy(hit=>hit.Good.Name,StringComparer.Ordinal)
            .Take(Math.Clamp(limit,1,MaximumGoods));
        return new(hits.Select(hit=>
        {
            var (average,counted)=Average(hit.Sellers);
            var nearest=hit.Sellers.Count>0?Ref(hit.Sellers[0]):null;
            return new CarrierOrderGoodItem(Id(hit.Good.Id),hit.Good.Name,hit.Good.Illegal,counted>0?average:null,counted,nearest);
        }).ToArray());
    }

    // ---- quote and placement ----

    /// <summary>A priced quote for <paramref name="tonnes"/> of <paramref name="commodityId"/> at <paramref name="premiumPct"/>; cached 5 minutes, no state change.</summary>
    internal CarrierOrderQuote Quote(AccountState account,string commodityId,int tonnes,int premiumPct)=>
        commodityId==NativeCarrierManagement.FuelQuoteKey?FuelQuote(account,tonnes,premiumPct):QuoteCore(account,commodityId,tonnes,premiumPct,forOrder:null).Quote;

    private CarrierOrderQuote FuelQuote(AccountState account,int tonnes,int premium)
    {
        var carrier=Carrier(account);
        if(management.FuelOffer(account,automatic:false) is not {} offer||tonnes<=0||tonnes>offer.Tonnes||premium!=0)
            throw new NativeCarrierOrderException("fuel_unavailable","Refresh the fuel offer for this carrier.");
        offer=offer with{Tonnes=tonnes};
        var now=clock();
        var id="q-"+Guid.NewGuid().ToString("N")[..16];
        var quote=new CarrierOrderQuote(id,Iso(now+QuoteLifetimeSeconds),NativeCarrierManagement.FuelQuoteKey,"Tritium",tonnes,offer.UnitPrice,
            offer.BasePrice,1,0,offer.Total,NativeCarrierManagement.Available(carrier)-offer.Total,
            new("C.A.C.S.",offer.Source,offer.DistanceLy),0,[],[]);
        Remember(new(id,now+QuoteLifetimeSeconds,carrier.Id,carrier.SystemAddress,quote,NativeCarrierManagement.TankerDraft(offer)),now);
        return quote;
    }

    private Cached QuoteCore(AccountState account,string commodityId,int tonnes,int premiumPct,NativeCarrierOrder? forOrder)
    {
        var carrier=Carrier(account);var now=clock();
        if(premiumPct is <0 or >NativeCarrierOrderRules.MaximumPremium)
            throw new NativeCarrierOrderException("premium_invalid","The premium must be 0 to 100 percent.",new Dictionary<string,string>{["min"]="0",["max"]="100"});
        if(tonnes<=0)throw new NativeCarrierOrderException("tonnes_invalid","The quantity must be at least 1 t.");
        var world=World;
        var good=Good(world,commodityId);
        Check(carrier,good,forOrder is null?tonnes:0);
        var sellers=Vicinity(world,carrier).Of(good.Id);
        if(sellers.Count==0)throw new NativeCarrierOrderException("not_sold_nearby","No market within "+NativeCarrierOrderRules.SearchRadiusLy+" ly of the carrier sells "+good.Name+".",
            new Dictionary<string,string>{["radiusLy"]=NativeCarrierOrderRules.SearchRadiusLy.ToString(CultureInfo.InvariantCulture)});
        var (average,counted)=Average(sellers);
        var unit=NativeCarrierOrderRules.UnitPrice(average,premiumPct);
        var total=checked(unit*tonnes);
        var sources=new List<NativeCarrierOrderSource>();
        foreach(var pad in new[]{"S","M","L"})
            if(sellers.FirstOrDefault(seller=>seller.Serves(pad)) is {} seller)
                sources.Add(new(){Pad=pad,MarketId=seller.MarketId,Station=Clip(seller.Station),SystemAddress=seller.SystemAddress,SystemName=Clip(seller.SystemName),
                    Coords=seller.Coords.ToArray(),DistanceLy=seller.DistanceLy,Price=seller.Price});
        bool HasSource(string pad)=>sources.Any(source=>source.Pad==pad);
        var mix=NativeCarrierOrderRules.Mix(premiumPct,HasSource);
        var outlook=NativeCarrierOrderRules.Classes.Select((type,index)=>
        {
            // The farthest seller the class's landable ships use (the large pad one for the big haulers).
            var source=type.Landable(HasSource).Select(ship=>sources.First(s=>s.Pad==ship.Pad)).OrderByDescending(s=>s.DistanceLy).FirstOrDefault();
            var seconds=source is null?0:NativeCarrierOrderRules.DeliverySeconds(tonnes,type.TypicalPerTrip,source.DistanceLy,type.TypicalRange);
            return new CarrierOrderOutlook(type.Key,type.Label,type.ShipList,Math.Round(mix[index],3),type.TypicalPerTrip,(int)((seconds+59)/60));
        }).ToArray();
        var available=NativeCarrierManagement.Available(carrier)+(forOrder?.Reserved??0);
        var warnings=new List<string>();
        if(premiumPct<10)warnings.Add(Tr("При надбавке ниже 10% исполнитель может долго не найтись.","Below a 10% premium a contractor may take long to find."));
        if(total>available)warnings.Add(Tr("Не хватает средств: доступно ","Not enough funds: available ")+Cr(available)+Tr(" cr, нужно "," cr, needed ")+Cr(total)+" cr.");
        if(good.Id==NativeCarrierManagement.TritiumCommodityId)warnings.Add(Tr("Тритий из трюма сам переливается в бак, когда в баке меньше 30%.","Tritium in the hold flows into the depot by itself when the depot is below 30%."));
        if(carrier.Orders is {PauseCode:{} paused})warnings.Add(Tr("Доставка сейчас на паузе: ","Delivery is paused now: ")+PauseLabel(paused)+".");
        if(sources.All(source=>source.Pad!="L"))warnings.Add(Tr("Рядом нет рынка с большой площадкой: большие корабли этот заказ не возьмут.","No market with a large pad nearby: large ships will not take this order."));
        var id="q-"+Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("edo-carrier-order-quote/"+Number(carrier.Id)+"/"+Number(now)+"/"
            +Number(Interlocked.Increment(ref counter))+"/"+Number(good.Id)+"/"+Number(tonnes)+"/"+Number(premiumPct))))[..16];
        var quote=new CarrierOrderQuote(id,Iso(now+QuoteLifetimeSeconds),Id(good.Id),good.Name,tonnes,unit,average,counted,premiumPct,total,available-total,Ref(sellers[0]),
            (int)Math.Round(NativeCarrierOrderRules.FindMinutes(premiumPct)+NativeCarrierOrderRules.MinimumWaitSeconds/60.0,MidpointRounding.AwayFromZero),outlook,warnings);
        var cached=new Cached(id,now+QuoteLifetimeSeconds,carrier.Id,carrier.SystemAddress,quote,new(good,tonnes,premiumPct,average,counted,unit,total,sources));
        Remember(cached,now);
        return cached;
    }

    private void Remember(Cached cached,long now)
    {
        lock(gate)
        {
            quotes.RemoveAll(entry=>entry.Expires<=now);
            quotes.Add(cached);
            if(quotes.Count>MaximumQuotes)quotes.RemoveAt(0);
        }
    }

    /// <summary>The cached quote <paramref name="quoteId"/> (chat: the confirmation shows its total); null when unknown or expired.</summary>
    internal CarrierOrderQuote? CachedQuote(string quoteId){lock(gate)return quotes.FirstOrDefault(entry=>entry.Id==quoteId&&entry.Expires>clock())?.Quote;}

    /// <summary>Places the order of a current quote (<paramref name="expectedTotal"/> must equal its total): the total is reserved, the search starts.</summary>
    internal CarrierOrderView Place(AccountState account,string quoteId,long expectedTotal)
    {
        var carrier=Carrier(account);var now=clock();
        var cached=Current(carrier,quoteId,now);
        if(cached.Quote.Total!=expectedTotal)throw QuoteChanged("total",cached.Quote.Total);
        var draft=cached.Draft;
        if(draft.FuelDelivery)
        {
            if(management.FuelOffer(account,automatic:false) is not {} offer||offer.Tonnes<draft.Tonnes||offer.UnitPrice!=draft.UnitPrice
                ||offer.Source!=draft.Sources[0].SystemName||offer.DistanceLy!=draft.Sources[0].DistanceLy)
                throw QuoteChanged("fuel",draft.Total);
        }
        else Check(carrier,draft.Good,draft.Tonnes);
        if(carrier.Orders?.Items.Count(order=>order.Status is "searching" or "delivering")>=NativeCarrierOrders.MaximumOpen)
            throw new NativeCarrierOrderException("too_many_orders","The carrier already has "+NativeCarrierOrders.MaximumOpen+" open orders.");
        if(draft.Total>NativeCarrierManagement.Available(carrier))
            throw new NativeCarrierOrderException("insufficient_credits","The carrier's available balance does not cover the order.",
                new Dictionary<string,string>{["needed"]=Number(draft.Total),["available"]=Number(NativeCarrierManagement.Available(carrier))});
        var order=management.OrderPlace(account,carrier,draft);
        Forget(quoteId);
        return View(carrier,order,clock());
    }

    /// <summary>A new premium for a searching order (a quote for its commodity and tonnes at that premium); the search starts again.</summary>
    internal CarrierOrderView Premium(AccountState account,string orderId,int premiumPct,string quoteId)
    {
        var carrier=Carrier(account);var now=clock();
        var order=Find(carrier,orderId);
        if(order.Status!="searching")throw InvalidState(order,carrier);
        if(premiumPct is <0 or >NativeCarrierOrderRules.MaximumPremium)
            throw new NativeCarrierOrderException("premium_invalid","The premium must be 0 to 100 percent.",new Dictionary<string,string>{["min"]="0",["max"]="100"});
        var cached=Current(carrier,quoteId,now);
        if(cached.Draft.FuelDelivery||cached.Draft.Good.Id!=order.CommodityId||cached.Draft.Tonnes!=order.Tonnes||cached.Draft.PremiumPct!=premiumPct)throw QuoteChanged("order",cached.Quote.Total);
        if(cached.Draft.Total-order.Reserved>NativeCarrierManagement.Available(carrier))
            throw new NativeCarrierOrderException("insufficient_credits","The carrier's available balance does not cover the higher total.",
                new Dictionary<string,string>{["needed"]=Number(cached.Draft.Total-order.Reserved),["available"]=Number(NativeCarrierManagement.Available(carrier))});
        management.OrderPremium(account,carrier,order,cached.Draft);
        Forget(quoteId);
        return View(carrier,order,clock());
    }

    /// <summary>The quote a premium change needs (the order's commodity and tonnes at <paramref name="premiumPct"/>); the order's own reserve counts as available.</summary>
    internal CarrierOrderQuote PremiumQuote(AccountState account,string orderId,int premiumPct)
    {
        var carrier=Carrier(account);
        var order=Find(carrier,orderId);
        if(order.Status!="searching")throw InvalidState(order,carrier);
        return QuoteCore(account,Id(order.CommodityId),order.Tonnes,premiumPct,order).Quote;
    }

    /// <summary>Cancels an order (searching or delivering); a batch already under way is still delivered and paid. Returns the order and the refund.</summary>
    internal CarrierOrderCancel Cancel(AccountState account,string orderId)
    {
        var carrier=Carrier(account);
        var order=Find(carrier,orderId);
        if(order.Status is not("searching" or "delivering"))throw InvalidState(order,carrier);
        var refunded=management.OrderCancel(account,carrier,order);
        return new(View(carrier,order,clock()),refunded);
    }

    // ---- eligibility ----

    /// <summary>The eligibility of new orders (contract eligible): contact, the 50 ly rule, the free space; the current delivery pause.</summary>
    internal CarrierOrdersEligibility Eligibility(NativeOwnedCarrier carrier)
    {
        var reasons=new List<string>();
        var contact=Contact(carrier);
        if(contact is null)reasons.Add("no_contact");
        var near=Nearest(carrier);
        if(management.OrderWorld is null||near is null)reasons.Add("catalog_loading");
        else if(near.DistanceLy>NativeCarrierOrderRules.PopulatedLimitLy)reasons.Add("far_from_populated");
        if(NativeCarrierManagement.OrderableSpace(carrier)<=0)reasons.Add("hold_full");
        var pause=carrier.Orders is {PauseCode:{} code}&&carrier.Orders.Open.Any(o=>!o.FuelDelivery)?new CarrierOrderPause(code,PauseLabel(code)):null;
        return new(reasons.Count==0,reasons,contact,near,NativeCarrierOrderRules.PopulatedLimitLy,pause);
    }

    /// <summary>bar | warehouse | both | null: the running services that take orders (installed and active).</summary>
    internal static string? Contact(NativeOwnedCarrier carrier)
    {
        var bar=carrier.Crew?.GetValueOrDefault(NativeCarrierNpcTrade.BarRole) is {Enabled:true};
        var warehouse=carrier.Crew?.GetValueOrDefault(NativeCarrierNpcTrade.WarehouseRole) is {Enabled:true};
        return bar&&warehouse?"both":bar?"bar":warehouse?"warehouse":null;
    }

    private CarrierOrderPlaceRef? Nearest(NativeOwnedCarrier carrier)
    {
        if(carrier.Orders is {NearLy:>=0} orders&&orders.NearOf==carrier.SystemAddress)return new(orders.NearName,orders.NearLy);
        CarrierOrderPlace? place=null;
        try{place=management.OrderWorld?.NearestPopulated(carrier.SystemAddress,carrier.Coords);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){}
        return place is null||!double.IsFinite(place.DistanceLy)||place.DistanceLy<0?null:new(place.Name,Math.Min(place.DistanceLy,1e7));
    }

    /// <summary>The checks a new order (or a premium change, <paramref name="tonnes"/> 0) must pass now; throws the contract code.</summary>
    private void Check(NativeOwnedCarrier carrier,CarrierOrderGood good,int tonnes)
    {
        if(good.Id==NativeCarrierManagement.TritiumCommodityId&&NativeCarrierManagement.HasTanker(carrier))
            throw new NativeCarrierOrderException("fuel_unavailable","A tanker is already en route.");
        var contact=Contact(carrier);
        if(contact is null)throw new NativeCarrierOrderException("no_contact","Orders need a running concourse bar or Secure Warehouse on the carrier.");
        if(good.Illegal&&contact is not("warehouse" or "both"))
            throw new NativeCarrierOrderException("illegal_needs_warehouse",good.Name+" is illegal: only a running Secure Warehouse takes such orders.");
        var near=Nearest(carrier);
        if(near is null)throw Loading();
        if(near.DistanceLy>NativeCarrierOrderRules.PopulatedLimitLy)
            throw new NativeCarrierOrderException("far_from_populated","The carrier is more than 50 ly from a populated system.",
                new Dictionary<string,string>{["nearest"]=near.Name,["distanceLy"]=near.DistanceLy.ToString("0.##",CultureInfo.InvariantCulture)});
        var free=NativeCarrierManagement.OrderableSpace(carrier);
        if(tonnes>free)throw new NativeCarrierOrderException("hold_full","The carrier has only "+free.ToString("#,0",CultureInfo.InvariantCulture)+" t free for orders.",
            new Dictionary<string,string>{["free"]=Number(free)});
    }

    // ---- views ----

    internal static CarrierOrderView View(NativeOwnedCarrier carrier,NativeCarrierOrder order,long now)
    {
        var paused=!order.FuelDelivery&&carrier.Orders?.PauseCode is {} code&&order.Status is "searching" or "delivering"?new CarrierOrderPause(code,PauseLabel(code)):null;
        var status=paused is not null?"paused":order.Status;
        var contractor=order.Contractor is {} c?new CarrierOrderContractorView(c.Name,c.Class,c.Ships>1?c.Ships+" x "+c.Ship:c.Ship,c.Ships,c.PerTrip,
            (int)((order.RoundTripSeconds+59)/60)):null;
        var next=order.InFlight>0&&order.DueUnix>0&&order.Status is "delivering" or "cancelled"?Iso(order.DueUnix):null;
        var log=order.Log.AsEnumerable().Reverse().Select(entry=>new CarrierOrderLogLine(Iso(entry.Utc),LogText(entry))).ToArray();
        var name=order.FuelDelivery?Tr("Тритий · C.A.C.S.","Tritium · C.A.C.S."):order.Name;
        if(order.FuelDelivery&&contractor is not null&&order.Sources.FirstOrDefault() is {} source)
            contractor=contractor with{Name="C.A.C.S. · "+source.SystemName,Ship=source.DistanceLy.ToString("0.##",CultureInfo.InvariantCulture)+
                Tr(" св. лет"," ly")+" · x"+(NativeCarrierManagement.FuelMultiplier(source.DistanceLy)/10000m).ToString("0.##",CultureInfo.InvariantCulture)};
        return new(order.Id,Id(order.CommodityId),name,order.Tonnes,order.PremiumPct,order.UnitPrice,status,paused,Iso(order.PlacedUnix),Iso(order.SearchingSinceUnix),
            contractor,order.Delivered,order.Paid+(order.Unbilled?.Sum(batch=>(long)batch.Tonnes*order.UnitPrice)??0),new(order.TripsDone,order.TripsTotal),next,log);
    }

    internal static string PauseLabel(string code)=>code switch
    {
        "jumping"=>Tr("носитель прыгает, доставка ждёт","the carrier is jumping, delivery waits"),
        "far_from_populated"=>Tr("до обитаемых систем дальше 50 св. лет","more than 50 ly from populated systems"),
        "suspended"=>Tr("вас не было 30 дней, симуляция приостановлена","you were away 30 days, the simulation is suspended"),
        _=>code,
    };

    /// <summary>The text of a log event in the language of the terminal request (rendered at read time from its stored code and numbers).</summary>
    internal static string LogText(NativeCarrierOrderEvent entry)=>entry.Code switch
    {
        "tanker"=>Tr("Танкер в пути из ","Tanker en route from ")+entry.R+" · "+T(entry.Q),
        "depot"=>Tr("Доставлено в бак: ","Delivered to depot: ")+T(entry.Q),
        "placed"=>Tr("заказ размещён: ","order placed: ")+T(entry.Q)+Tr(", надбавка +",", premium +")+entry.N+"%",
        "premium"=>Tr("надбавка +","premium +")+entry.N+Tr("%, поиск начат заново","%, search restarted"),
        "accepted"=>Tr("заказ принят: ","order accepted: ")+(entry.R??Tr("исполнитель","contractor")),
        "batch"=>Tr("рейс ","trip ")+entry.N+": "+T(entry.Q)+Tr(", в трюм",", into the hold"),
        "hold_full"=>Tr("трюм полон: ","hold full: ")+T(entry.Q)+Tr(" ждут места"," waiting for room"),
        "paused"=>Tr("доставка на паузе: ","delivery paused: ")+PauseLabel(entry.R??""),
        "resumed"=>Tr("доставка продолжается","delivery resumed"),
        "completed"=>Tr("заказ выполнен: ","order completed: ")+T(entry.Q),
        "cancelled" when entry.R=="far_from_populated"=>Tr("заказ отменён автоматически, носитель вне зоны доставки (50 св. лет)","order cancelled automatically, carrier outside the 50 ly delivery area"),
        "cancelled"=>entry.N>0?Tr("заказ отменён, рейс в пути (","order cancelled, the trip under way (")+T(entry.N)+Tr(") ещё доставят",") will still be delivered"):Tr("заказ отменён","order cancelled"),
        "refunded"=>Tr("возврат ","refund ")+Cr(entry.Q)+" cr",
        _=>entry.Code,
    };

    // ---- helpers ----

    private static NativeOwnedCarrier Carrier(AccountState account)
        =>NativeCarrierManagement.OrderCarrier(account)??throw new NativeCarrierOrderException("no_carrier","You do not own a fleet carrier.");
    private static NativeCarrierOrder Find(NativeOwnedCarrier carrier,string id)
    {
        var key=id.Trim().ToLowerInvariant();
        if(!key.StartsWith("ord-",StringComparison.Ordinal))key="ord-"+key;
        return carrier.Orders?.Items.FirstOrDefault(order=>order.Id==key)
            ??throw new NativeCarrierOrderException("order_not_found","No order "+id+".",new Dictionary<string,string>{["id"]=id});
    }
    private static NativeCarrierOrderException InvalidState(NativeCarrierOrder order,NativeOwnedCarrier carrier)
        =>new("invalid_state","The order cannot do that while it is "+View(carrier,order,0).Status+".",new Dictionary<string,string>{["status"]=View(carrier,order,0).Status});
    private static NativeCarrierOrderException Loading()=>new("catalog_loading","The system catalogue is still loading; try again in a few seconds.");
    private static NativeCarrierOrderException QuoteChanged(string reason,long total)
        =>new("quote_changed","The quote is no longer valid; ask for a new one.",new Dictionary<string,string>{["reason"]=reason,["total"]=Number(total)});

    private Cached Current(NativeOwnedCarrier carrier,string quoteId,long now)
    {
        Cached? cached;
        lock(gate)cached=quotes.FirstOrDefault(entry=>entry.Id==quoteId);
        if(cached is null||cached.Expires<=now)throw QuoteChanged("expired",0);
        if(cached.CarrierId!=carrier.Id||cached.System!=carrier.SystemAddress)throw QuoteChanged("carrier_moved",cached.Quote.Total);
        return cached;
    }
    private void Forget(string quoteId){lock(gate)quotes.RemoveAll(entry=>entry.Id==quoteId);}

    private static CarrierOrderVicinity Vicinity(ICarrierOrderWorld world,NativeOwnedCarrier carrier)
        =>world.Vicinity(carrier.SystemAddress,carrier.Coords)??throw Loading();

    private static CarrierOrderGood Good(ICarrierOrderWorld world,string commodityId)
        =>uint.TryParse(commodityId,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&world.Goods.FirstOrDefault(good=>good.Id==id) is {} good?good
            :throw new NativeCarrierOrderException("commodity_invalid","Unknown commodity.",new Dictionary<string,string>{["commodityId"]=commodityId});

    private string GoodName(uint id)=>management.OrderWorld?.Goods.FirstOrDefault(good=>good.Id==id)?.Name
        ??(DangerouslyOffline.Core.Economy.EconomyReference.BundledNative.TryGetValue(id,out var info)?NativeCarrierOrderRules.Spell(info.Name):Id(id));

    /// <summary>The mean price of the nearest <see cref="NativeCarrierOrderRules.PriceMarkets"/> sellers (integer, half up) and how many were counted.</summary>
    internal static (long Average,int Counted) Average(IReadOnlyList<CarrierOrderSeller> sellers)
    {
        var used=sellers.Take(NativeCarrierOrderRules.PriceMarkets).ToArray();
        if(used.Length==0)return (0,0);
        var sum=used.Sum(seller=>seller.Price);
        return ((2*sum+used.Length)/(2*used.Length),used.Length);
    }

    /// <summary>Name match rank: 0 exact (name or symbol), 1 prefix, 2 word prefix, 3 substring; int.MaxValue none.</summary>
    internal static int Rank(CarrierOrderGood good,string folded)
    {
        var name=Fold(good.Name);var symbol=Fold(good.Symbol);
        if(name==folded||symbol==folded||name.Replace(" ","")==folded.Replace(" ",""))return 0;
        if(name.StartsWith(folded,StringComparison.Ordinal)||symbol.StartsWith(folded.Replace(" ",""),StringComparison.Ordinal))return 1;
        if(name.Split(' ').Any(word=>word.StartsWith(folded,StringComparison.Ordinal)))return 2;
        return name.Contains(folded,StringComparison.Ordinal)?3:int.MaxValue;
    }
    internal static string Fold(string text)=>string.Join(' ',text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private static CarrierOrderSellerRef Ref(CarrierOrderSeller seller)=>new(seller.Station,seller.SystemName,seller.DistanceLy);
    private static string Clip(string text)=>text.Length>NativeCarrierRoute.MaximumText?text[..NativeCarrierRoute.MaximumText]:text;
    internal static string Iso(long unix)=>DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(unix,0,253402300799)).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture);
    private static string Id(ulong id)=>id.ToString(CultureInfo.InvariantCulture);
    private static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string Number(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string T(long tonnes)=>tonnes.ToString("#,0",CultureInfo.InvariantCulture).Replace(',',' ')+Tr(" т"," t");
    private static string Cr(long credits)=>credits.ToString("#,0",CultureInfo.InvariantCulture).Replace(',',' ');
}
