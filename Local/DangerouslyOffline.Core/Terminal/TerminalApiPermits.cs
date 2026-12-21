using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// System permits in the terminal (TERMINAL-API.md section 19, docs/PERMITS.md): <c>GET permits</c> lists the permits for sale with today's price and
/// the ones that are never sold with the rule that grants them; <c>POST permits/{id}/buy</c> <c>{expectedTotal}</c> queues a purchase
/// (<see cref="NativePermitShop.Queue"/>), charged and granted at the next main-menu call; <c>POST permits/{id}/cancel</c> drops a queued one.
/// Same action pipeline as the fines: idempotency key, stored reply, refusals write nothing.
/// </summary>
public sealed partial class TerminalApi
{
    private static string PermitReason(string code)=>code switch
    {
        "permit_not_for_sale"=>Tr("Этот пропуск не продаётся: его дают ранг, репутация или сюжет.","This permit is not for sale: a rank, reputation or the story grants it."),
        "permit_owned"=>Tr("Пропуск уже есть.","You already hold this permit."),
        "permit_queued"=>Tr("Покупка уже в очереди: оплатится в главном меню.","The purchase is already queued: it is paid at the main menu."),
        "not_found"=>Tr("Такого пропуска в продаже нет.","No such permit for sale."),
        "action_unavailable"=>Tr("Сейчас это недоступно.","Not available now."),
        _=>Tr("Сейчас это недоступно.","Not available now."),
    };
    private static string TierLabel(string tier)=>tier switch
    {
        NativePermitShop.Landmark=>Tr("Знаменитая система","Landmark system"),
        NativePermitShop.Lockdown=>Tr("Закрытая зона","Lockdown zone"),
        NativePermitShop.Region=>Tr("Регион: системы без официального ключа игра строит сама","Region: the game builds systems without an official key itself"),
        _=>Tr("Закрытая система","Restricted system"),
    };
    private static string ClassLabel(string kind)=>kind switch
    {
        "rank"=>Tr("Ранг во флоте","Navy rank"),"reputation"=>Tr("Репутация","Reputation"),"story"=>Tr("Сюжет","Story"),_=>Tr("Достижение","Achievement"),
    };
    /// <summary>What a purchase does (shown in the confirmation): when the money moves and when the game sees the permit.</summary>
    private static JsonArray PermitEffects()=>new([
        Tr("Деньги спишутся в главном меню (Сохранить и выйти), не посреди полёта.","The money is charged at the main menu (Save and Exit), never mid-flight."),
        Tr("Пропуск появится в игре после Сохранить и выйти, затем Продолжить: тогда система откроется для прыжка.","The permit appears in the game after Save and Exit, then Continue: the system then opens for jumps."),
        Tr("Если к тому времени кредитов не хватит, пропуск не выдадут и придёт письмо.","If your credits no longer cover it by then, the permit is not issued and a mail says so."),
        Tr("Пропуск постоянный: его не отзывают.","The permit is permanent: it is never revoked.")]);

    private static IReadOnlyDictionary<uint,int> Catalogue(Context c)=>c.PermitCatalogue?.Invoke(c.Account)??new Dictionary<uint,int>();

    /// <summary>GET permits: the permits for sale the served catalogue locks, and the never-sold ones with their rule. Null: not served (404).</summary>
    private static JsonObject? PermitsRead(Context c)
    {
        if(c.PermitCatalogue is null)return null;
        var catalogue=Catalogue(c);
        var available=NativeJusticeActions.Available(c.Account);
        var items=new JsonArray();
        foreach(var offer in NativePermitShop.Offers.Where(offer=>NativePermitShop.Served(catalogue,offer.Id))
                    .OrderBy(offer=>NativePermitShop.Price(offer)).ThenBy(offer=>offer.Name,StringComparer.Ordinal))
        {
            var price=NativePermitShop.Price(offer);
            var owned=NativePermitShop.Owns(c.Account,offer.Id);var queued=NativePermitShop.Queued(c.Account,offer.Id);
            var reason=NativePermitShop.Unavailable(c.Account,offer.Id,catalogue);
            items.Add(new JsonObject
            {
                ["id"]=offer.Id.ToString(CultureInfo.InvariantCulture),["name"]=Tr(offer.NameRu,offer.Name),["tier"]=offer.Tier,["tierLabel"]=TierLabel(offer.Tier),
                ["systems"]=catalogue[offer.Id],["price"]=price,["owned"]=owned,
                ["queued"]=queued is null?null:new JsonObject{["total"]=queued.Price,["utc"]=TerminalViews.Utc(queued.QueuedUtc)},
                ["buy"]=new JsonObject{["available"]=reason is null,["reasonCode"]=reason?.Code,["reason"]=reason is {} why?PermitReason(why.Code):null,
                    ["total"]=price,["affordable"]=available>=price,["balanceAfter"]=available-price,["shortfall"]=Math.Max(0,price-available)},
            });
        }
        // Both columns describe only systems covered by the pilot's effective catalogue.
        var served=catalogue.Values.Any(count=>count>0);
        var closed=new JsonArray(NativePermitShop.NotForSale.Where(row=>NativePermitShop.Served(catalogue,row.Id)).Select(row=>(JsonNode)new JsonObject
        {
            ["id"]=row.Id.ToString(CultureInfo.InvariantCulture),["name"]=row.Id==52?"Shinrarta Dezhra (Founders World)":row.Name,["class"]=row.Class,["classLabel"]=ClassLabel(row.Class),
            ["rule"]=Tr(row.RuleRu,row.Rule),["owned"]=NativePermitShop.Owns(c.Account,row.Id),
        }).ToArray());
        return new JsonObject
        {
            ["items"]=items,["closed"]=closed,["served"]=served,["pricePercent"]=NativePermitShop.Percent,
            ["credits"]=c.Account.Commander.Credits,["available"]=available,["effects"]=items.Count>0?PermitEffects():new JsonArray(),["settles"]="menu",
            ["note"]=!served
                ?Tr("В каталоге сервера нет систем с ограниченным доступом.","The server catalogue lists no permit-locked systems.")
                :items.Count==0 && closed.Count==0
                    ?Tr("В системе действуют ограничения. В терминале нет подходящих пропусков.","Permit restrictions apply. No matching permits are listed in this terminal.")
                :items.Count==0
                    ?Tr("Эти пропуска выдаются за игру. Условия получения указаны справа.","Earn these permits through gameplay. See the requirements on the right.")
                :Tr("Здесь можно купить пропуска в закрытые системы и регионы. Пропуска за ранги, репутацию и сюжет выдаются в игре. Ранг «Элита» открывает все пропуска, кроме сюжетных без официального ключа системы.",
                    "Buy permits for restricted systems and regions here. Earn the others through rank, reputation or story progress. Elite in any Pilots' Federation rank grants all permits except story permits without an official system key."),
        };
    }

    private static uint PermitId(string text)=>uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)?id
        :throw new TerminalRequestException(404,"not_found",PermitReason("not_found"));

    /// <summary>POST permits/{id}/buy: <c>{expectedTotal}</c> must equal today's price, else <c>quote_changed</c> with <c>details.quote</c>; then queued.</summary>
    private static JsonObject PermitBuy(Context c,string idText,JsonObject input)
    {
        var id=PermitId(idText);var catalogue=Catalogue(c);
        if(NativePermitShop.Unavailable(c.Account,id,catalogue) is var (status,code,_))throw new TerminalRequestException(status,code,PermitReason(code));
        var offer=NativePermitShop.FindOffer(id)!;var price=NativePermitShop.Price(offer);
        var available=NativeJusticeActions.Available(c.Account);
        if(Number(input,"expectedTotal") is not {} expected||expected!=price)
            throw new TerminalRequestException(409,"quote_changed",Tr("Цена изменилась: подтвердите ещё раз.","The price changed: confirm again."),
                new JsonObject{["quote"]=new JsonObject{["total"]=price,["available"]=true,["affordable"]=available>=price,["balanceAfter"]=available-price,
                    ["shortfall"]=Math.Max(0,price-available)}});
        NativePermitPurchase queued;
        try{queued=NativePermitShop.Queue(c.Account,id,catalogue,c.Now);}
        catch(PermitShopException error)
        {
            var details=error.Details is null?null:new JsonObject(error.Details.Select(pair=>KeyValuePair.Create(pair.Key,(JsonNode?)JsonValue.Create(pair.Value))));
            var message=error.Code=="insufficient_credits"&&error.Details?.GetValueOrDefault("shortfall") is >0 and var shortfall
                ?Tr("Не хватает ","Short by ")+TerminalViews.Credits(shortfall)+" cr.":PermitReason(error.Code);
            throw new TerminalRequestException(error.Status,error.Code,message,details);
        }
        return new JsonObject
        {
            ["queued"]=true,["settles"]="menu",["id"]=offer.Id.ToString(CultureInfo.InvariantCulture),["name"]=Tr(offer.NameRu,offer.Name),["total"]=queued.Price,
            ["credits"]=c.Account.Commander.Credits,["available"]=NativeJusticeActions.Available(c.Account),
            ["text"]=Tr("Покупка пропуска (","Purchase of the permit (")+Tr(offer.NameRu,offer.Name)+Tr(") в очереди: ",") queued: ")+TerminalViews.Credits(queued.Price)
                +Tr(" cr спишутся в главном меню. Пропуск появится в игре после Сохранить и выйти, затем Продолжить.",
                    " cr will be charged at the main menu. The permit appears in the game after Save and Exit, then Continue."),
            ["walletSeq"]=new JsonArray(),
        };
    }

    /// <summary>POST permits/{id}/cancel: drops a queued purchase (nothing was charged yet).</summary>
    private static JsonObject PermitCancel(Context c,string idText)
    {
        var id=PermitId(idText);
        if(!NativePermitShop.Cancel(c.Account,id))throw new TerminalRequestException(409,"nothing_queued",Tr("Эта покупка не в очереди.","This purchase is not queued."));
        return new JsonObject{["cancelled"]=true,["id"]=id.ToString(CultureInfo.InvariantCulture),["available"]=NativeJusticeActions.Available(c.Account),
            ["text"]=Tr("Покупка пропуска отменена: ничего не списано.","Permit purchase cancelled: nothing was charged.")};
    }
}
