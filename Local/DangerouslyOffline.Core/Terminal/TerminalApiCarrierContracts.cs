using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// Shipyard contracts (owner 2026-11-17; TERMINAL-API.md section 18, CARRIER-CONTRACTS.md): <c>GET carrier/contracts</c> (state), <c>GET
/// carrier/contracts/catalogue</c> (what can be ordered), <c>POST carrier/contracts</c> (order) and <c>POST carrier/contracts/{id}/cancel</c>, in the
/// carrier transaction (<see cref="ITerminalSource.CarrierAsync{T}"/>) and the carrier action pipeline (idempotency key, stored reply). Every endpoint answers
/// 404 <c>not_found</c> while EDO_CARRIER_CONTRACTS is off, so the add-on hides its CONTRACTS and BLACK MARKET sub-tabs.
/// </summary>
public sealed partial class TerminalApi
{
    internal const int DefaultCatalogueLimit=50,MaximumCatalogueLimit=100;

    private static NativeCarrierContractService ContractsOn(TerminalCarrierServices services)=>services.Contracts is {Enabled:true} on?on
        :throw new TerminalRequestException(404,"not_found",Tr("Не найдено.","Not found."));

    /// <summary>GET carrier/contracts: credits, the owned carriers with their shipyard/outfitting state, the rules and every contract (newest first).</summary>
    private static JsonObject ContractsRead(AccountState account,TerminalCarrierServices services,long now)
    {
        ContractsOn(services);
        var carriers=account.NativeFleetCarrier?.Owned.ToArray()??[];
        var contracts=carriers.SelectMany(carrier=>(carrier.Contracts?.Items??[]).Select(item=>(Carrier:carrier,Item:item)))
            .OrderByDescending(pair=>pair.Item.IsOpen).ThenByDescending(pair=>pair.Item.OrderedUnix).ThenByDescending(pair=>pair.Item.Id,StringComparer.Ordinal);
        return new JsonObject
        {
            ["credits"]=NativeStationModel.Current(account).Snapshot.Credits,["available"]=NativeJusticeActions.Available(account),
            ["maxOpen"]=NativeCarrierContracts.MaximumOpen,["open"]=NativeCarrierContractRules.OpenCount(account),
            ["maxQuantity"]=NativeCarrierContracts.MaximumQuantity,["maxShips"]=NativeCarrierContracts.MaximumShips,
            ["carriers"]=new JsonArray(carriers.Select(carrier=>(JsonNode)new JsonObject
            {
                ["marketId"]=TerminalViews.Id(carrier.MarketId),["fleetCarrierId"]=TerminalViews.Id(carrier.Id),["name"]=CarrierLabel(carrier),["callsign"]=carrier.Callsign,
                ["squadron"]=carrier.IsSquadron,["shipyard"]=NativeCarrierContractRules.Running(carrier,NativeCarrierContract.Ship),
                ["outfitting"]=NativeCarrierContractRules.Running(carrier,NativeCarrierContract.Module),
                ["bank"]=Math.Max(0,NativeCarrierManagement.Available(carrier)),["shipUnits"]=NativeCarrierContractRules.ShipUnits(carrier),
            }).ToArray()),
            ["delivery"]=Tr("Доставка: 2 минуты за заказ до 1 000 cr, +2 мин 10 с за каждое десятикратное увеличение суммы, не дольше 15 минут. Доставленное ждёт на носителе: корабли на его верфи, модули в его снаряжении, по 1 cr за штуку, пока не кончится заказанное количество. Без работающей верфи или снаряжения носителя товар ждёт, пока службу не включат.",
                "Delivery: 2 minutes for an order up to 1,000 cr, +2 min 10 s for every tenfold total, at most 15 minutes. Delivered items wait at the carrier: ships in its shipyard, modules in its outfitting, 1 cr each until the ordered quantity is used up. Without a running shipyard or outfitting they wait until the service is on."),
            ["payment"]=Tr("Заказ оплачивается сразу из банка носителя (пополнение: управление носителем → финансы). Отмена возвращает в банк носителя стоимость ещё не купленных штук. На один носитель — не больше {0} кораблей в заказах.",
                "An order is paid at once from the carrier bank (deposit: carrier management, finance). A cancel returns the price of the units not yet bought to the carrier bank. At most {0} ships on order per carrier.",
                NativeCarrierContracts.MaximumShips),
            ["contracts"]=new JsonArray(contracts.Select(pair=>(JsonNode)ContractView(pair.Item,pair.Carrier,now)).ToArray()),
        };
    }

    private static string CarrierLabel(NativeOwnedCarrier carrier)=>carrier.VanityName.Length>0?carrier.VanityName+" ("+carrier.Callsign+")":"Fleet Carrier "+carrier.Callsign;

    private static string ContractStatus(NativeCarrierContract item,long now)=>item.Status switch
    {
        NativeCarrierContract.Unpaid=>"awaiting_payment",
        NativeCarrierContract.Paid=>now>=item.DeliverUnix?"delivered":"in_transit",
        _=>item.Status,
    };

    private static JsonObject ContractView(NativeCarrierContract item,NativeOwnedCarrier carrier,long now)
    {
        var status=ContractStatus(item,now);var usable=NativeCarrierContractRules.Running(carrier,item.Kind);var ship=item.Kind==NativeCarrierContract.Ship;
        string? note=status switch
        {
            "awaiting_payment"=>Tr("Оплата {0} cr с вашего счёта при следующем выходе в главное меню (Save and Exit); до неё товар на носителе не появится.",
                "{0} cr is charged at your next main menu (Save and Exit); the item does not appear at the carrier before that.",TerminalViews.Credits(item.Price)),
            "in_transit"=>null,
            "delivered"=>usable?ship?Tr("Ждёт на верфи носителя: осталось {0} из {1}, по 1 cr.","Waiting in the carrier's shipyard: {0} of {1} left, 1 cr each.",item.Remaining,item.Quantity)
                    :Tr("Ждёт в снаряжении носителя: осталось {0} из {1}, по 1 cr.","Waiting in the carrier's outfitting: {0} of {1} left, 1 cr each.",item.Remaining,item.Quantity)
                :ship?Tr("Доставлено, но верфь носителя не работает: включите её в управлении носителем.","Delivered, but the carrier's shipyard is not running: turn it on in carrier management.")
                    :Tr("Доставлено, но снаряжение носителя не работает: включите его в управлении носителем.","Delivered, but the carrier's outfitting is not running: turn it on in carrier management."),
            "failed"=>Tr("Не оплачено: при выходе в главное меню не хватило кредитов.","Not paid: there were not enough credits at the main menu."),
            "cancelled"=>item.RefundDue>0?Tr("Возврат {0} cr при следующем выходе в главное меню.","{0} cr is refunded at your next main menu.",TerminalViews.Credits(item.RefundDue)):null,
            _=>null,
        };
        if(item.BlackMarket&&!ship&&status is "awaiting_payment" or "in_transit" or "delivered")
            note=(note is null?"":note+" ")+Tr("Модуль с чёрного рынка «горячий»: в хранилище он помечен, очистка стоит {0} cr.","A black-market module is hot: it is marked in storage, cleaning costs {0} cr.",
                TerminalViews.Credits(item.CleanCost));
        return new JsonObject
        {
            ["id"]=item.Id,["carrierMarketId"]=TerminalViews.Id(carrier.MarketId),["carrier"]=CarrierLabel(carrier),["kind"]=item.Kind,["itemId"]=TerminalViews.Id(item.ItemId),
            ["symbol"]=item.Symbol,["name"]=NativeCarrierContractRules.DisplayName(item.Kind,item.Symbol),["size"]=item.Size,["rating"]=item.Rating,["blackMarket"]=item.BlackMarket,["hot"]=item.BlackMarket&&!ship,
            ["basePrice"]=item.BasePrice,["price"]=item.Price,["unitPrice"]=item.UnitPrice,["quantity"]=item.Quantity,["collected"]=item.UnitsBought,
            ["remaining"]=item.Remaining,["payment"]=item.CarrierPaid?NativeCarrierContract.CarrierPayment:"credits",["status"]=status,["statusLabel"]=ContractStatusLabel(status),
            ["orderedUtc"]=TerminalViews.Utc(item.OrderedUnix),["deliverUtc"]=TerminalViews.Utc(item.DeliverUnix),
            ["paidUtc"]=item.PaidUnix>0?TerminalViews.Utc(item.PaidUnix):null,["closedUtc"]=item.ClosedUnix>0?TerminalViews.Utc(item.ClosedUnix):null,
            ["etaSeconds"]=item.IsOpen?Math.Max(0,item.DeliverUnix-now):0,["usable"]=usable,["note"]=note,["cancellable"]=item.IsOpen,["refund"]=item.RefundDue,
        };
    }

    private static string ContractStatusLabel(string status)=>status switch
    {
        "awaiting_payment"=>Tr("ЖДЁТ ОПЛАТЫ","AWAITING PAYMENT"),
        "in_transit"=>Tr("В ПУТИ","IN TRANSIT"),
        "delivered"=>Tr("ДОСТАВЛЕНО","DELIVERED"),
        "collected"=>Tr("КУПЛЕНО","COLLECTED"),
        "cancelled"=>Tr("ОТМЕНЁН","CANCELLED"),
        _=>Tr("НЕ ОПЛАЧЕН","FAILED"),
    };

    /// <summary>GET carrier/contracts/catalogue: the orderable items of one market (normal or black), filtered, at most <c>limit</c>.</summary>
    private static JsonObject ContractCatalogueRead(AccountState account,TerminalCarrierServices services,IReadOnlyDictionary<string,string> fields)
    {
        var contracts=ContractsOn(services);
        var market=fields.GetValueOrDefault("market") is {Length:>0} m?m:"normal";
        if(market is not("normal" or "black"))throw Invalid("market");
        var kind=fields.GetValueOrDefault("kind") is {Length:>0} k?k:"all";
        if(kind is not("all" or NativeCarrierContract.Ship or NativeCarrierContract.Module))throw Invalid("kind");
        int? size=null;
        if(fields.GetValueOrDefault("size") is {Length:>0} sizeText)
            size=int.TryParse(sizeText,NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)&&parsed is >=0 and <=8?parsed:throw Invalid("size");
        string? rating=null;
        if(fields.GetValueOrDefault("rating") is {Length:>0} ratingText)
            rating=ratingText.Length==1&&char.ToUpperInvariant(ratingText[0]) is >='A' and <='I'?ratingText.ToUpperInvariant():throw Invalid("rating");
        var limit=Math.Min(MaximumCatalogueLimit,Limit(fields,DefaultCatalogueLimit));
        var query=(fields.GetValueOrDefault("q")??"").Trim();
        var group=(fields.GetValueOrDefault("group")??"").Trim();
        if(group.Length>80)throw Invalid("group");
        var black=market=="black";
        // One view per item: its display name in the request's language, section and group (the game's outfitting grouping).
        var listed=contracts.Catalogue(account).Where(item=>item.Black==black&&(kind=="all"||item.Kind==kind))
            .Select(item=>(Item:item,Name:NativeCarrierContractRules.DisplayName(item.Kind,item.Symbol),Section:NativeCarrierContractRules.Section(item.Kind,item.Symbol),
                Group:NativeCarrierContractRules.Group(item.Kind,item.Symbol))).ToList();
        var groups=listed.GroupBy(entry=>entry.Group).Select(entries=>entries.First())
            .OrderBy(entry=>Array.IndexOf(NativeCarrierContractRules.Sections,entry.Section)).ThenBy(entry=>NativeCarrierContractRules.GroupLabel(entry.Item.Kind,entry.Item.Symbol),StringComparer.CurrentCultureIgnoreCase)
            .Select(entry=>(JsonNode)new JsonObject{["id"]=entry.Group,["label"]=NativeCarrierContractRules.GroupLabel(entry.Item.Kind,entry.Item.Symbol),["section"]=entry.Section,
                ["sectionLabel"]=NativeCarrierContractRules.SectionLabel(entry.Section),["count"]=listed.Count(other=>other.Group==entry.Group)}).ToArray();
        var matches=listed.Where(entry=>(group.Length==0||entry.Group==group)&&(size is null||entry.Item.Size==size)&&(rating is null||entry.Item.Rating==rating)
                &&(query.Length==0||entry.Name.Contains(query,StringComparison.OrdinalIgnoreCase)||entry.Item.Name.Contains(query,StringComparison.OrdinalIgnoreCase)
                    ||entry.Item.Symbol.Contains(query,StringComparison.OrdinalIgnoreCase)))
            .OrderBy(entry=>Array.IndexOf(NativeCarrierContractRules.Sections,entry.Section)).ThenBy(entry=>entry.Name,StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(entry=>entry.Item.Size).ThenBy(entry=>entry.Item.Rating,StringComparer.Ordinal).ToList();
        string? note=null;
        if(contracts.Shop.Prices() is null)note=Tr("На сервере нет прайс-листа: заказывать нечего.","The server has no price list: nothing can be ordered.");
        else if(black)note=Tr("Чёрный рынок: то, что вам недоступно. Корабль ×5, модуль ×10 к обычной цене; модуль приходит «горячим».",
            "Black market: what is not available to you. A ship x5, a module x10 of the ordinary price; a module arrives hot.");
        return new JsonObject
        {
            ["market"]=market,["total"]=matches.Count,["note"]=note,["groups"]=new JsonArray(groups),
            ["items"]=new JsonArray(matches.Take(limit).Select(entry=>(Entry:entry,Item:entry.Item)).Select(pair=>{var item=pair.Item;return (JsonNode)new JsonObject
            {
                ["kind"]=item.Kind,["itemId"]=TerminalViews.Id(item.Id),["symbol"]=item.Symbol,["name"]=pair.Entry.Name,["group"]=pair.Entry.Group,["section"]=pair.Entry.Section,
                ["category"]=item.Category,["size"]=item.Size,
                ["rating"]=item.Rating,["basePrice"]=item.BasePrice,["price"]=item.Price,["markup"]=item.Markup,["blackMarket"]=item.Black,
                ["reason"]=item.Reason is {} reason?ContractReason(reason,item):null,["deliverySeconds"]=NativeCarrierContractRules.DeliverySeconds(item.Price),
                ["warning"]=item.Gated?Tr("Игра может скрыть этот модуль в снаряжении, пока он не открыт у техброкера; тогда отмените контракт (полный возврат).",
                    "The game may hide this module in outfitting until it is unlocked at a technology broker; then cancel the contract (full refund)."):null,
            };}).ToArray()),
        };
    }
    private static TerminalRequestException Invalid(string field)=>new(400,"invalid_argument",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]=field});

    private static readonly string[] FederationRanks=["None","Recruit","Cadet","Midshipman","Petty Officer","Chief Petty Officer","Warrant Officer","Ensign","Lieutenant",
        "Lieutenant Commander","Post Commander","Post Captain","Rear Admiral","Vice Admiral","Admiral"];
    private static readonly string[] EmpireRanks=["None","Outsider","Serf","Master","Squire","Knight","Lord","Baron","Viscount","Count","Earl","Marquis","Duke","Prince","King"];
    private static string ContractReason(string reason,ContractOffer item)=>reason switch
    {
        NativeCarrierContractRules.ReasonRank when item.Navy=="federation"=>Tr("Нужен ранг флота Федерации {0} ({1}).","Needs Federation navy rank {0} ({1}).",
            FederationRanks[Math.Clamp(item.RequiredRank??0,0,14)],item.RequiredRank??0),
        NativeCarrierContractRules.ReasonRank=>Tr("Нужен ранг флота Империи {0} ({1}).","Needs Imperial navy rank {0} ({1}).",EmpireRanks[Math.Clamp(item.RequiredRank??0,0,14)],item.RequiredRank??0),
        NativeCarrierContractRules.ReasonGuardian=>Tr("Технология Стражей: открывается у техброкера.","Guardian technology: unlocked at a technology broker."),
        NativeCarrierContractRules.ReasonTechBroker=>Tr("Открывается только у техброкера.","Unlocked only at a technology broker."),
        NativeCarrierContractRules.ReasonMk2=>Tr("Модуль Mk II: на этом сервере закрыт.","Mk II module: locked on this server."),
        _=>Tr("Награда Powerplay: на этом сервере закрыта.","Powerplay reward: locked on this server."),
    };

    /// <summary>POST carrier/contracts {kind, itemId, carrierMarketId?, expectedPrice}: the new contract (nothing is charged now).</summary>
    private static JsonObject ContractOrder(JsonObject input,AccountState account,TerminalCarrierServices services,long now)
    {
        var contracts=ContractsOn(services);
        var kind=Text(input,"kind");
        if(kind is not(NativeCarrierContract.Ship or NativeCarrierContract.Module))throw Invalid("kind");
        if(Text(input,"itemId") is not {} itemText||!uint.TryParse(itemText,NumberStyles.None,CultureInfo.InvariantCulture,out var itemId)||itemId==0)throw Invalid("itemId");
        ulong? carrierMarket=null;
        if(input["carrierMarketId"] is not null)
            carrierMarket=Text(input,"carrierMarketId") is {} carrierText&&ulong.TryParse(carrierText,NumberStyles.None,CultureInfo.InvariantCulture,out var market)?market:throw Invalid("carrierMarketId");
        var expected=Number(input,"expectedPrice")??throw Invalid("expectedPrice");
        var quantity=1;
        if(input["quantity"] is not null)
            quantity=Number(input,"quantity") is >=1 and <=NativeCarrierContracts.MaximumQuantity and var q?(int)q:throw Invalid("quantity");
        var contract=NativeCarrierContractRules.Order(account,contracts.Shop,contracts.BrokerSymbols(),kind,itemId,carrierMarket,quantity,expected,now);
        var carrier=NativeCarrierContractRules.Owner(account,contract)!;
        return new JsonObject
        {
            ["contract"]=ContractView(contract,carrier,now),["available"]=NativeJusticeActions.Available(account),["bank"]=Math.Max(0,NativeCarrierManagement.Available(carrier)),
            ["text"]=Tr("Контракт {0}: {1} x {2} для {3}. {4} cr списано из банка носителя; доставка около {5} мин.",
                "Contract {0}: {1} x {2} for {3}. {4} cr was paid from the carrier bank; delivery in about {5} min.",
                contract.Id,contract.Quantity,NativeCarrierContractRules.DisplayName(contract.Kind,contract.Symbol),CarrierLabel(carrier),TerminalViews.Credits(contract.Price),
                (contract.DeliverUnix-contract.OrderedUnix+59)/60),
        };
    }

    /// <summary>POST carrier/contracts/{id}/cancel: the cancelled contract and the refund queued for the next main menu (0 when nothing was charged yet).</summary>
    private static JsonObject ContractCancel(string id,AccountState account,TerminalCarrierServices services,long now)
    {
        ContractsOn(services);
        var (refund,to)=NativeCarrierContractRules.Cancel(account,id,now,out var contract);
        var carrier=NativeCarrierContractRules.Owner(account,contract);
        return new JsonObject
        {
            ["contract"]=carrier is null?null:ContractView(contract,carrier,now),["refunded"]=refund,["refundedTo"]=to,
            ["text"]=refund==0?Tr("Контракт {0} отменён, возвращать нечего.","Contract {0} cancelled, nothing to refund.",contract.Id)
                :to==NativeCarrierContract.CarrierPayment?Tr("Контракт {0} отменён: {1} cr вернулись в банк носителя.","Contract {0} cancelled: {1} cr went back to the carrier bank.",
                    contract.Id,TerminalViews.Credits(refund))
                :Tr("Контракт {0} отменён: {1} cr вернутся при следующем выходе в главное меню.","Contract {0} cancelled: {1} cr is refunded at your next main menu.",
                    contract.Id,TerminalViews.Credits(refund)),
        };
    }

    /// <summary>POST carrier/contracts/clear {market?}: removes the closed contracts of that market (both when absent); never an open one or a refund due.</summary>
    private static JsonObject ContractClear(JsonObject input,AccountState account,TerminalCarrierServices services)
    {
        ContractsOn(services);
        bool? black=null;
        if(input["market"] is not null)black=Text(input,"market") switch{"normal"=>false,"black"=>true,_=>throw Invalid("market")};
        var removed=NativeCarrierContractRules.Clear(account,black);
        return new JsonObject{["removed"]=removed,["text"]=Tr("Убрано из истории: {0}.","Removed from the history: {0}.",removed)};
    }

    private static GameLinkReply ContractFailure(NativeCarrierContractException error)=>Error(error.Status,error.Code,error.Message,
        error.Details is null?null:new JsonObject(error.Details.Select(pair=>KeyValuePair.Create(pair.Key,(JsonNode?)JsonValue.Create(pair.Value)))));
}
