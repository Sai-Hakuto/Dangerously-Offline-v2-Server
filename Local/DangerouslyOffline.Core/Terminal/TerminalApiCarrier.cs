using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>The carrier services one terminal call works with (OfflineGameData hands them inside its store transaction).</summary>
/// <para>Management: the owner rules of the personal carrier (the calls POST carrier/come and carrier/support); null in tools without a game host.
/// Pushes: the push messages a call queues (the scheduled jump's carrierUpdated patch); the source sends them only after the transaction commits.</para>
/// <para>Contracts: the shipyard contracts (CARRIER-CONTRACTS.md); null or off: their endpoints answer 404.</para>
internal sealed record TerminalCarrierServices(NativeCarrierRouteService Routes,NativeCarrierOrderService Orders,Func<ulong,string?> SystemName,
    NativeCarrierManagement? Management=null,List<(string Name,string Payload)>? Pushes=null,NativeCarrierContractService? Contracts=null);

/// <summary>
/// The terminal's carrier endpoints (rs93; API-CONTRACT.md 4.8 route, 4.9 wallet, 4.10 delivery orders; TERMINAL-API.md section 11). Every read and
/// action runs inside the commander's store transaction with the carrier pre-pass before and after it (<see cref="ITerminalSource.CarrierAsync{T}"/>),
/// so a hop or a batch that is due shows at once; the POSTs share <see cref="ActionAsync"/>: idempotency key, stored reply, rate limit, envelope.
/// The services throw their own refusals (<see cref="NativeCarrierRouteException"/>, <see cref="NativeCarrierOrderException"/>) before anything changes.
/// </summary>
public sealed partial class TerminalApi
{
    private const int DefaultSearchLimit=NativeCarrierRouteService.MaximumSearch,DefaultGoodsLimit=NativeCarrierOrderService.MaximumGoods;

    private async Task<GameLinkReply> CarrierReadAsync(string accountId,string route,IReadOnlyDictionary<string,string> fields,ITerminalSource source)
    {
        if(!source.CarrierServed||route is not("carrier/route" or "carrier/systems/search" or "carrier/wallet" or "carrier/orders" or "carrier/orders/goods" or "carrier/favourites" or "carrier/arrival-points"
            or "carrier/contracts" or "carrier/contracts/catalogue"))
            return Error(404,"not_found",Tr("Не найдено.","Not found."));
        try
        {
            return await source.CarrierAsync((state,account,services)=>
            {
                if(account.NativeSave is null)return Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));
                var now=clock();var seq=bus?.Position(accountId)??"e0:0";
                JsonNode data=route switch
                {
                    "carrier/route"=>WithCall(TerminalCarrierViews.Read(services.Routes.Read(account)),CallRead(account,services,now),FavouritesView(account,services)),
                    "carrier/favourites"=>WithFavourites(services.Routes.Read(account),account,services),
                    "carrier/arrival-points"=>ArrivalPointsRead(account,services,fields),
                    "carrier/systems/search"=>TerminalCarrierViews.Search(services.Routes.Search(account,fields.GetValueOrDefault("q")??"",Limit(fields,DefaultSearchLimit))),
                    "carrier/orders"=>TerminalCarrierViews.OrdersRead(services.Orders.Read(account)),
                    "carrier/orders/goods"=>TerminalCarrierViews.Goods(services.Orders.Goods(account,fields.GetValueOrDefault("q"),Limit(fields,DefaultGoodsLimit))),
                    "carrier/contracts"=>ContractsRead(account,services,now),
                    "carrier/contracts/catalogue"=>ContractCatalogueRead(account,services,fields),
                    _=>WalletRead(account,now,fields,services),
                };
                return Reply(new JsonObject{["api"]=TerminalEventBus.Api,["asOf"]=new JsonObject{["utc"]=TerminalViews.Utc(now),["seq"]=seq},["data"]=data});
            }).ConfigureAwait(false);
        }
        catch(NativeCarrierRouteException error){return CarrierFailure(error.Code,error.Message,error.Status,error.Details);}
        catch(NativeCarrierOrderException error){return CarrierFailure(error.Code,error.Message,error.Status,error.Details);}
        catch(NativeCarrierContractException error){return ContractFailure(error);}
        catch(TerminalRequestException error){return Error(error.Status,error.Code,error.Message,error.Details);}
        catch(NativeDataException error){return Error(error.Status==401?401:error.Status is >=400 and <600?error.Status:409,error.Status==401?"unauthorized":"action_unavailable",error.Status==401?Tr("Командир недоступен.","Commander unavailable."):error.Message);}
        catch(Exception error)when(error is TimeoutException or IOException){return Error(423,"state_busy",Tr("Сервер занят, повторите.","Server busy, retry."),retryAfterMs:500);}
    }

    /// <summary>GET carrier/wallet (4.9): the personal carrier, else the squadron carrier; the reader's <see cref="ArgumentException"/> names the bad field.</summary>
    private static JsonNode WalletRead(AccountState account,long now,IReadOnlyDictionary<string,string> fields,TerminalCarrierServices services)
    {
        if((account.NativeFleetCarrier?.Carrier??account.NativeFleetCarrier?.SquadronCarrier) is not {} carrier)
            throw new NativeCarrierRouteException("no_carrier","You do not own a fleet carrier.");
        var limit=Limit(fields,NativeCarrierWalletReader.DefaultLimit);
        try
        {
            return NativeCarrierWalletReader.ToJson(NativeCarrierWalletReader.Read(carrier,now,fields.GetValueOrDefault("period")??"7d",fields.GetValueOrDefault("kind")??"all",
                fields.GetValueOrDefault("category") is {Length:>0} category?category:null,fields.GetValueOrDefault("cursor") is {Length:>0} cursor?cursor:null,limit,services.SystemName));
        }
        catch(ArgumentException error)
        {
            throw new TerminalRequestException(400,"invalid_argument",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]=error.ParamName});
        }
    }

    /// <summary>A read's optional <c>limit</c> field; the reply bounds it to its own range. Malformed: <c>400 invalid_argument</c> with <c>details.field</c>.</summary>
    private static int Limit(IReadOnlyDictionary<string,string> fields,int fallback)
    {
        if(fields.GetValueOrDefault("limit") is not {Length:>0} text)return fallback;
        return int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value>=1?value
            :throw new TerminalRequestException(400,"invalid_argument",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]="limit"});
    }

    // ---------------- actions (ActionAsync) ----------------

    /// <summary>The action kinds that change nothing: their replies are not stored (a retry just computes again) and a stale plan or quote id is harmless.</summary>
    private static bool Stateless(string kind)=>kind is "carrierPlan" or "orderQuote";

    private JsonObject CarrierAction(string kind,string[] segments,JsonObject input,AccountState account,TerminalCarrierServices services,long now)
    {
        var routes=services.Routes;var orders=services.Orders;
        return kind switch
        {
            "carrierPlan"=>new JsonObject{["plan"]=TerminalCarrierViews.Plan(routes.Plan(account,Text(input,"destination")
                ??throw new NativeCarrierRouteException("destination_invalid","The destination is missing."),ArrivalId(input)))},
            "carrierStart"=>new JsonObject{["route"]=TerminalCarrierViews.Route(routes.Start(account,Text(input,"planId")
                ??throw new NativeCarrierRouteException("plan_stale","The plan is missing; plot the route again."),StartTime(input,now),
                input["acknowledgeNoReturn"] is JsonValue flag&&flag.TryGetValue<bool>(out var ack)&&ack,ArrivalId(input)))},
            "carrierJump"=>CarrierJump(input,account,services,now),
            "carrierSchedule"=>new JsonObject{["route"]=TerminalCarrierViews.Route(routes.Schedule(account,StartTime(input,now)
                ??throw new NativeCarrierRouteException("schedule_invalid","The start time is missing.")))},
            "carrierPause"=>new JsonObject{["route"]=TerminalCarrierViews.Route(routes.Pause(account))},
            "carrierResume"=>new JsonObject{["route"]=TerminalCarrierViews.Route(routes.Resume(account))},
            "carrierCancel"=>new JsonObject{["route"]=TerminalCarrierViews.Route(routes.Cancel(account))},
            "carrierCome" or "carrierSupport"=>CarrierCall(kind,account,services,now),
            "carrierFavouriteAdd" or "carrierFavouriteRename" or "carrierFavouriteRemove"=>FavouriteAction(kind,segments,input,account,services,now),
            "carrierContractOrder"=>ContractOrder(input,account,services,now),
            "carrierContractCancel"=>ContractCancel(segments[2],account,services,now),
            "carrierContractClear"=>ContractClear(input,account,services),
            "orderQuote"=>new JsonObject{["quote"]=TerminalCarrierViews.Quote(OrderQuote(account,orders,input))},
            "orderPlace"=>new JsonObject{["order"]=TerminalCarrierViews.Order(PlaceOrder(account,orders,input))},
            "orderPremium"=>new JsonObject{["order"]=TerminalCarrierViews.Order(orders.Premium(account,segments[2],Int(input,"premiumPct","premium_invalid"),
                Text(input,"quoteId")??throw QuoteMissing()))},
            _=>CancelOrder(account,orders,segments[2]),
        };
    }

    private static JsonObject CancelOrder(AccountState account,NativeCarrierOrderService orders,string id)
    {
        var cancel=orders.Cancel(account,id);
        return new JsonObject{["order"]=TerminalCarrierViews.Order(cancel.Order),["refunded"]=cancel.Refunded};
    }

    /// <summary>
    /// POST carrier/orders/quote. The terminal asks the same endpoint for a premium change of a searching order: that order's tonnes are already
    /// counted as pending, so a hold with no room for them again would refuse the quote (<c>hold_full</c>); the same order's own quote answers then.
    /// </summary>
    private static CarrierOrderQuote OrderQuote(AccountState account,NativeCarrierOrderService orders,JsonObject input)
    {
        var commodity=Text(input,"commodityId")??throw new NativeCarrierOrderException("commodity_invalid","Unknown commodity.");
        var tonnes=Int(input,"tonnes","tonnes_invalid");var premium=Int(input,"premiumPct","premium_invalid");
        try{return orders.Quote(account,commodity,tonnes,premium);}
        catch(NativeCarrierOrderException error)when(error.Code=="hold_full"&&SearchingOrder(account,commodity,tonnes) is not null)
        {
            return orders.PremiumQuote(account,SearchingOrder(account,commodity,tonnes)!.Id,premium);
        }
    }
    private static NativeCarrierOrder? SearchingOrder(AccountState account,string commodity,int tonnes)=>NativeCarrierManagement.OrderCarrier(account)?.Orders?.Items
        .FirstOrDefault(order=>order.Status=="searching"&&order.Tonnes==tonnes&&order.CommodityId.ToString(CultureInfo.InvariantCulture)==commodity);

    /// <summary>POST carrier/orders: the service refuses a changed total; while the quote is still current its fresh copy goes back in <c>details.quote</c> (4.10).</summary>
    private static CarrierOrderView PlaceOrder(AccountState account,NativeCarrierOrderService orders,JsonObject input)
    {
        var quoteId=Text(input,"quoteId")??throw QuoteMissing();
        var expected=Number(input,"expectedTotal")??throw new TerminalRequestException(400,"bad_request",Tr("Нужна сумма expectedTotal.","expectedTotal is required."));
        if(orders.CachedQuote(quoteId) is {} cached&&cached.Total!=expected)
            throw new TerminalRequestException(409,"quote_changed",CarrierText("quote_changed",""),new JsonObject{["reason"]="total",["quote"]=TerminalCarrierViews.Quote(cached)});
        return orders.Place(account,quoteId,expected);
    }
    private static NativeCarrierOrderException QuoteMissing()=>new("quote_changed","The quote id is missing.",new Dictionary<string,string>{["reason"]="expired"});

    private static int Int(JsonObject input,string name,string code)
    {
        var value=Number(input,name)??throw new NativeCarrierOrderException(code,"The field "+name+" is missing.");
        return value is >=int.MinValue and <=int.MaxValue?(int)value:throw new NativeCarrierOrderException(code,"The field "+name+" is out of range.");
    }

    /// <summary>The optional <c>startUtc</c> (absent or null: now); anything else must be an ISO-8601 time, else <c>schedule_invalid</c>.</summary>
    private static long? StartTime(JsonObject input,long now)
    {
        if(input["startUtc"] is null)return null;
        if(input["startUtc"] is JsonValue value&&value.TryGetValue<string>(out var text)&&DateTimeOffset.TryParse(text,CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var time))return time.ToUnixTimeSeconds();
        throw new NativeCarrierRouteException("schedule_invalid","The start time is not a valid UTC time.",new Dictionary<string,string>{["now"]=now.ToString(CultureInfo.InvariantCulture)});
    }

    // ---------------- refusals ----------------

    /// <summary>The numeric detail values of a carrier refusal (the rest stay strings: status, reason, field).</summary>
    private static readonly HashSet<string> NumericDetails=new(StringComparer.Ordinal){"needed","have","shortfall","free","total","available","min","max","radiusLy"};

    /// <summary>The envelope of a carrier refusal. <c>catalog_loading</c> is a 423 (retry soon): the launcher reads 503 as its own upstream failure.</summary>
    private static GameLinkReply CarrierFailure(string code,string message,int status,IReadOnlyDictionary<string,string> details)
    {
        var json=new JsonObject();
        foreach(var (key,value) in details)
            json[key]=NumericDetails.Contains(key)&&long.TryParse(value,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var number)?JsonValue.Create(number):JsonValue.Create(value);
        // The orders' insufficient_credits names "needed" and "available"; the terminal reads needed, have and shortfall.
        if(code=="insufficient_credits"&&json["available"] is not null&&json["needed"] is not null)
        {
            var needed=json["needed"]!.GetValue<long>();var have=json["available"]!.GetValue<long>();
            json["have"]=have;json["shortfall"]=Math.Max(0,needed-have);
        }
        return Error(code=="catalog_loading"?423:status,code,CarrierText(code,message),json,code=="catalog_loading"?5000:null);
    }

    /// <summary>The Russian text of a carrier refusal (the services speak English for the chat); an unknown code keeps the service's message.</summary>
    private static string CarrierText(string code,string fallback)=>code switch
    {
        "no_carrier"=>Tr("У вас нет своего носителя.","You do not own a carrier."),"route_not_found"=>Tr("Маршрута нет.","No route."),
        "destination_invalid"=>Tr("Такая цель маршрута недоступна.","This route destination is not available."),
        "schedule_invalid"=>Tr("Время старта должно быть в ближайшие 30 дней.","The start time must be within the next 30 days."),
        "catalog_loading"=>Tr("Каталог систем ещё загружается: повторите через минуту.","The system catalogue is still loading: retry in a minute."),
        "no_route"=>Tr("Маршрут до этой системы не найден.","No route to this system was found."),"permit_locked"=>Tr("В систему нужен допуск.","The system needs a permit."),
        "plan_stale"=>Tr("План устарел: постройте маршрут заново.","The plan is out of date: plot the route again."),
        "route_active"=>Tr("Уже есть активный маршрут.","A route is already active."),"invalid_state"=>Tr("Сейчас это недоступно.","Not available now."),
        "return_fuel_ack_required"=>Tr("Трития не хватит на обратный путь: подтвердите запуск.","Not enough Tritium for the way back: confirm the start."),
        "no_contact"=>Tr("Для заказов нужен работающий бар или Тайный склад.","Orders need a working bar or Secure Warehouse."),
        "illegal_needs_warehouse"=>Tr("Нелегальный товар доставляется только через Тайный склад.","Illegal goods are delivered only through the Secure Warehouse."),
        "far_from_populated"=>Tr("До ближайшей обитаемой системы больше 50 св. лет.","The nearest populated system is more than 50 ly away."),
        "hold_full"=>Tr("В трюме носителя нет места.","The carrier's hold is full."),"insufficient_credits"=>Tr("На балансе носителя не хватает средств.","The carrier balance is too low."),
        "quote_changed"=>Tr("Расчёт устарел: подтвердите новую сумму.","The quote is out of date: confirm the new amount."),"order_not_found"=>Tr("Заказ не найден.","Order not found."),
        "premium_invalid"=>Tr("Надбавка должна быть от 0 до 100%.","The premium must be from 0 to 100%."),
        "tonnes_invalid"=>Tr("Количество должно быть не меньше 1 т.","The quantity must be at least 1 t."),"commodity_invalid"=>Tr("Такой товар нельзя заказать.","This commodity cannot be ordered."),
        "not_sold_nearby"=>Tr("Рядом с носителем этот товар не продают.","This commodity is not sold near the carrier."),
        "fuel_unavailable"=>Tr("Условия доставки трития изменились. Обновите заказы.","Tritium delivery conditions changed. Refresh orders."),
        "too_many_orders"=>Tr("Слишком много открытых заказов.","Too many open orders."),_=>fallback,
    };
}

/// <summary>The contract JSON of the carrier records (API-CONTRACT.md 4.8, 4.10), built by hand like every terminal view: ids strings, times ISO-8601 UTC.</summary>
internal static class TerminalCarrierViews
{
    private static JsonObject? Coords(CarrierRouteCoords? c)=>c is null?null:new JsonObject{["x"]=c.X,["y"]=c.Y,["z"]=c.Z};
    private static JsonObject System(CarrierRouteSystemRef s)=>new(){["systemAddr"]=s.SystemAddr,["name"]=s.Name};
    private static JsonObject Start(CarrierRoutePlanStart s)=>new(){["systemAddr"]=s.SystemAddr,["name"]=s.Name,["coords"]=Coords(s.Coords)};
    private static JsonArray Strings(IEnumerable<string> values)=>new(values.Select(value=>(JsonNode)JsonValue.Create(value)!).ToArray());

    internal static JsonObject Read(CarrierRouteRead view)
    {
        var c=view.Carrier;
        return new JsonObject
        {
            ["carrier"]=new JsonObject{["id"]=c.Id,["callsign"]=c.Callsign,["name"]=c.Name,["systemAddr"]=c.SystemAddr,["systemName"]=c.SystemName,["coords"]=Coords(c.Coords),["tritium"]=c.Tritium,
                ["tritiumCapacity"]=c.TritiumCapacity,["tritiumHold"]=c.TritiumHold,
                ["jump"]=c.Jump is {} jump?new JsonObject{["destinationName"]=jump.DestinationName,["departureUtc"]=jump.DepartureUtc,["phase"]=jump.Phase,
                    ["kind"]=jump.Kind,["systemAddr"]=jump.SystemAddr,["distanceLy"]=jump.DistanceLy,["tritium"]=jump.Tritium,["arrivalUtc"]=jump.ArrivalUtc,["support"]=jump.Support,
                    ["arrivalPoint"]=Arrival(jump.ArrivalPoint,jump.ArrivalFallback)}:null},
            ["route"]=view.Route is {} route?Route(route):null,
        };
    }

    internal static JsonObject Route(CarrierRouteView r)=>new()
    {
        ["id"]=r.Id,["status"]=r.Status,["stopReason"]=r.StopReason is {} stop?new JsonObject{["code"]=stop.Code,["label"]=stop.Label,["detail"]=stop.Detail}:null,["pausing"]=r.Pausing,
        ["startUtc"]=r.StartUtc,["start"]=Start(r.Start),["destination"]=System(r.Destination),
        ["hops"]=new JsonArray(r.Hops.Select(hop=>(JsonNode)new JsonObject{["n"]=hop.N,["systemAddr"]=hop.SystemAddr,["name"]=hop.Name,["coords"]=Coords(hop.Coords),
            ["distanceLy"]=hop.DistanceLy,["tritium"]=hop.Tritium,["status"]=hop.Status}).ToArray()),
        ["current"]=r.Current,["nextDepartureUtc"]=r.NextDepartureUtc,["etaUtc"]=r.EtaUtc,["etaGameDate"]=r.EtaGameDate,["tritiumNeededLeft"]=r.TritiumNeededLeft,
        ["arrival"]=Arrival(r.Arrival,null),
    };

    /// <summary>An arrival point (TERMINAL-API.md 11.7): {id, kind, name, label, fallback, fallbackText}; label is where the carrier arrives, as the terminal shows it.</summary>
    internal static JsonObject? Arrival(CarrierRouteArrival? a,string? fallback)=>a is null?null:new JsonObject
    {
        ["id"]=a.Id,["kind"]=a.Kind,["name"]=a.Kind=="beacon"?Tr("Навигационный маяк","Nav beacon"):TerminalApi.ArrivalName(a.Name),["label"]=TerminalApi.ArrivalLabel(a.Kind,a.Name),["fallback"]=fallback,
        ["fallbackText"]=fallback is null?null:TerminalApi.ArrivalFallbackText(fallback),
    };

    internal static JsonObject Search(CarrierRouteSearch search)=>new()
    {
        ["items"]=new JsonArray(search.Items.Select(item=>(JsonNode)new JsonObject{["systemAddr"]=item.SystemAddr,["name"]=item.Name,["coords"]=Coords(item.Coords),
            ["distanceLy"]=item.DistanceLy,["permitLocked"]=item.PermitLocked}).ToArray()),
    };

    internal static JsonObject Plan(CarrierRoutePlan p)=>new()
    {
        ["planId"]=p.PlanId,["expiresUtc"]=p.ExpiresUtc,["destination"]=System(p.Destination),["start"]=Start(p.Start),
        ["hops"]=new JsonArray(p.Hops.Select(hop=>(JsonNode)new JsonObject{["n"]=hop.N,["systemAddr"]=hop.SystemAddr,["name"]=hop.Name,["coords"]=Coords(hop.Coords),
            ["distanceLy"]=hop.DistanceLy,["tritium"]=hop.Tritium}).ToArray()),
        ["jumps"]=p.Jumps,["totalLy"]=p.TotalLy,["tritiumNeeded"]=p.TritiumNeeded,["tritiumHave"]=p.TritiumHave,["tritiumTotalHave"]=p.TritiumTotalHave,
        ["returnTritium"]=p.ReturnTritium,["returnShort"]=p.ReturnShort,["firstShortHop"]=p.FirstShortHop,["etaUtc"]=p.EtaUtc,["etaGameDate"]=p.EtaGameDate,["warnings"]=Strings(p.Warnings),
        ["arrival"]=Arrival(p.Arrival,null),
    };

    // ---- delivery orders (4.10) ----

    private static JsonObject? Pause(CarrierOrderPause? pause)=>pause is null?null:new JsonObject{["code"]=pause.Code,["label"]=pause.Label};
    private static string Ships(int count)=>English?(count==1?En("1 ship"):En("{0} ships",count)):count==1?"1 корабль":count is >=2 and <=4?count+" корабля":count+" кораблей"; // lang-ok: plural

    internal static JsonObject OrdersRead(CarrierOrdersRead view)
    {
        var result=new JsonObject
        {
        ["eligible"]=new JsonObject{["ok"]=view.Eligible.Ok,["reasons"]=Strings(view.Eligible.Reasons),["contact"]=view.Eligible.Contact,
            ["nearestPopulated"]=view.Eligible.NearestPopulated is {} near?new JsonObject{["name"]=near.Name,["distanceLy"]=near.DistanceLy}:null,
            ["limitLy"]=view.Eligible.LimitLy,["deliveriesPaused"]=Pause(view.Eligible.DeliveriesPaused)},
        ["hold"]=new JsonObject{["used"]=view.Hold.Used,["free"]=view.Hold.Free,["capacity"]=view.Hold.Capacity,
            ["items"]=new JsonArray(view.Hold.Items.Select(item=>(JsonNode)new JsonObject{["commodityId"]=item.CommodityId,["name"]=item.Name,["tonnes"]=item.Tonnes}).ToArray())},
        ["reserved"]=view.Reserved,["balance"]=view.Balance,
        ["orders"]=new JsonArray(view.Orders.Select(order=>(JsonNode)Order(order)).ToArray()),
        };
        if(view.FuelService)result["fuelService"]=true;
        if(view.Fuel is {} f)result["fuelDelivery"]=new JsonObject{
            ["source"]=f.Source,["distanceLy"]=f.DistanceLy,["tonnes"]=f.Tonnes,["unitPrice"]=f.UnitPrice,
            ["total"]=f.Total,["multiplierBps"]=f.MultiplierBps,["etaSeconds"]=f.EtaSeconds};
        return result;
    }

    internal static JsonObject Order(CarrierOrderView o)=>new()
    {
        ["id"]=o.Id,["commodityId"]=o.CommodityId,["name"]=o.Name,["tonnes"]=o.Tonnes,["premiumPct"]=o.PremiumPct,["unitPrice"]=o.UnitPrice,["status"]=o.Status,["pausedReason"]=Pause(o.PausedReason),
        ["placedUtc"]=o.PlacedUtc,["searchingSinceUtc"]=o.SearchingSinceUtc,
        ["contractor"]=o.Contractor is {} c?new JsonObject{["name"]=c.Name,["class"]=c.Class,["ship"]=c.Ship,["ships"]=Ships(c.Ships),["perTrip"]=c.PerTrip,["tripMinutes"]=c.TripMinutes}:null,
        ["delivered"]=o.Delivered,["paid"]=o.Paid,["trips"]=new JsonObject{["done"]=o.Trips.Done,["total"]=o.Trips.Total},["nextBatchUtc"]=o.NextBatchUtc,
        ["log"]=new JsonArray(o.Log.Select(line=>(JsonNode)new JsonObject{["utc"]=line.Utc,["text"]=line.Text}).ToArray()),
    };

    internal static JsonObject Goods(CarrierOrderGoods goods)=>new()
    {
        ["items"]=new JsonArray(goods.Items.Select(good=>(JsonNode)new JsonObject{["commodityId"]=good.CommodityId,["name"]=good.Name,["illegal"]=good.Illegal,["avgPrice"]=good.AvgPrice,
            ["marketsCounted"]=good.MarketsCounted,["nearestSeller"]=good.NearestSeller is {} seller?new JsonObject{["station"]=seller.Station,["system"]=seller.System,["distanceLy"]=seller.DistanceLy}:null}).ToArray()),
    };

    internal static JsonObject Quote(CarrierOrderQuote q)=>new()
    {
        ["quoteId"]=q.QuoteId,["expiresUtc"]=q.ExpiresUtc,["commodityId"]=q.CommodityId,["name"]=q.Name,["tonnes"]=q.Tonnes,["unitPrice"]=q.UnitPrice,["avgPrice"]=q.AvgPrice,
        ["marketsCounted"]=q.MarketsCounted,["premiumPct"]=q.PremiumPct,["total"]=q.Total,["balanceAfter"]=q.BalanceAfter,
        ["source"]=new JsonObject{["station"]=q.Source.Station,["system"]=q.Source.System,["distanceLy"]=q.Source.DistanceLy},["findMinutes"]=q.FindMinutes,
        ["outlook"]=new JsonArray(q.Outlook.Select(item=>(JsonNode)new JsonObject{["class"]=item.Class,["label"]=item.Label,["ships"]=item.Ships,["share"]=item.Share,["perTrip"]=item.PerTrip,
            ["deliveryMinutes"]=item.DeliveryMinutes}).ToArray()),
        ["warnings"]=Strings(q.Warnings),
    };
}
