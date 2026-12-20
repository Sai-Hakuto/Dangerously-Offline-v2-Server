using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The terminal's manual jump and arrival points (owner request 2026-11-13; TERMINAL-API.md 11.7). GET carrier/arrival-points?systemAddr= lists the points of a
/// system by category from known server data (<see cref="NativeCarrierManagement.ArrivalPoints"/>); POST carrier/jump {systemAddr, arrival?} schedules one jump with
/// the game panel's rules and an optional point (<see cref="NativeCarrierManagement.TerminalJump"/>); POST carrier/route/plan and POST carrier/route take an optional
/// <c>arrival</c> for the final stop. Every pick passes the carrier pose rules (body floor, rings, star clearances); one that cannot be used falls back to the
/// default arrival and the reply says why.
/// </summary>
public sealed partial class TerminalApi
{
    /// <summary>The optional <c>arrival</c> of a body: absent = null (keep), JSON null or "" = "" (none), a string = that id; anything else 400 invalid_argument.</summary>
    private static string? ArrivalId(JsonObject input)
    {
        if(!input.ContainsKey("arrival"))return null;
        if(input["arrival"] is null)return "";
        return input["arrival"] is JsonValue value&&value.TryGetValue<string>(out var text)&&text.Length<=64?text.Trim()
            :throw new TerminalRequestException(400,"invalid_argument",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]="arrival"});
    }

    private static ulong SystemField(string? text,string field)
        =>text is not null&&ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var system)&&(system&NativeOwnedCarrier.SystemMask) is >0 and var masked?masked
            :throw new TerminalRequestException(400,"invalid_argument",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]=field});

    /// <summary>A point's name in the request's language: a name made up for a point the data does not name (NativeCarrierManagement.BodyFallback and the
    /// others, stored in English) is translated; a real name is kept.</summary>
    internal static string ArrivalName(string name)
    {
        string? Rest(string prefix)=>name.StartsWith(prefix,StringComparison.Ordinal)&&name.Length>prefix.Length?name[prefix.Length..]:null;
        if(Rest(NativeCarrierManagement.BodyFallback) is {} body&&body.All(char.IsAsciiDigit))return Tr("Тело {0}","Body {0}",body);
        if(Rest(NativeCarrierManagement.StationFallback) is {} station&&station.All(char.IsAsciiDigit))return Tr("Станция {0}","Station {0}",station);
        if(Rest(NativeCarrierManagement.SettlementFallback) is {} on)return Tr("Поселение на {0}","Settlement on {0}",ArrivalName(on));
        if(Rest(NativeCarrierManagement.PortFallback) is {} port)return Tr("Порт на {0}","Port on {0}",ArrivalName(port));
        return name;
    }

    /// <summary>Where the carrier arrives at a point, as the terminal shows it.</summary>
    internal static string ArrivalLabel(string kind,string name)
    {
        var shown=ArrivalName(name);
        return kind switch
        {
            "surface"=>Tr("над {0}, на безопасной высоте","above {0}, at a safe altitude",shown),
            "station"=>Tr("рядом с {0} (у её планеты)","near {0} (by its parent body)",shown),
            "beacon"=>Tr("у навигационного маяка","at the nav beacon"),
            _=>Tr("рядом с {0}","near {0}",shown),
        };
    }

    /// <summary>Why a pick was moved or not used (<see cref="NativeCarrierJump.ArrivalFallback"/>).</summary>
    internal static string ArrivalFallbackText(string code)=>code switch
    {
        NativeCarrierManagement.ArrivalMoved=>Tr("точка сдвинута наружу, подальше от звезды","the point was moved outward, clear of the star"),
        NativeCarrierManagement.ArrivalNoRadius=>Tr("размер тела неизвестен, поэтому носитель прибудет в обычное место","the body's size is not known, so the carrier arrives at its usual place"),
        NativeCarrierManagement.ArrivalNoBeacon=>Tr("у системы нет известного маяка, поэтому носитель прибудет в обычное место","the system has no known nav beacon, so the carrier arrives at its usual place"),
        NativeCarrierManagement.ArrivalStar=>Tr("точка слишком близко к звезде, поэтому носитель прибудет в обычное место","the point is too close to a star, so the carrier arrives at its usual place"),
        _=>Tr("точка больше не известна, поэтому носитель прибудет в обычное место","the point is no longer known, so the carrier arrives at its usual place"),
    };

    /// <summary>GET carrier/arrival-points?systemAddr=: the categories bodies, stations, beacon, settlements, each with known (any point listed) and its items.</summary>
    private static JsonObject ArrivalPointsRead(AccountState account,TerminalCarrierServices services,IReadOnlyDictionary<string,string> fields)
    {
        _=services.Routes.Read(account);   // no_carrier without a personal carrier, as every carrier read
        var management=services.Management??throw new TerminalRequestException(404,"not_found",Tr("Не найдено.","Not found."));
        var system=SystemField(fields.GetValueOrDefault("systemAddr"),"systemAddr");
        var options=management.ArrivalPoints(account,system);
        var categories=new JsonArray();
        foreach(var (id,label) in new[]{("bodies",Tr("Планеты","Planets")),("stations",Tr("Станции","Stations")),("beacon",Tr("Навигационный маяк","Nav beacon")),("settlements",Tr("Поселения","Settlements"))})
        {
            var items=new JsonArray(options.Where(option=>option.Category==id).Select(option=>(JsonNode)new JsonObject
            {
                ["id"]=option.Id,["kind"]=option.Point.Kind,["name"]=option.Point.Kind=="beacon"?Tr("Навигационный маяк","Nav beacon"):ArrivalName(option.Point.Name),
                ["body"]=option.BodyName is null?null:ArrivalName(option.BodyName),
                ["label"]=option.Inferred?ArrivalLabel("body",option.BodyName??option.Point.Name):ArrivalLabel(option.Point.Kind,option.Point.Name),
                ["note"]=option.Inferred?Tr("точное место на поверхности неизвестно: носитель встанет рядом с телом","the exact surface spot is not known: the carrier arrives near the body"):null,
            }).ToArray());
            categories.Add(new JsonObject{["id"]=id,["label"]=label,["known"]=items.Count>0,["items"]=items});
        }
        return new JsonObject
        {
            ["system"]=new JsonObject{["systemAddr"]=TerminalViews.Id(system),["name"]=services.SystemName(system)??TerminalViews.Id(system)},
            ["categories"]=categories,
            ["defaultText"]=Tr("Без выбора точки носитель прибудет как обычно: к навигационному маяку или к одному из тел системы.",
                "Without a point the carrier arrives as usual: at the nav beacon or near a body of the system."),
        };
    }

    /// <summary>POST carrier/jump {systemAddr, arrival?}: one manual jump; a refusal (the game panel's rules) answers 409 jump_refused with details.reason.</summary>
    private static JsonObject CarrierJump(JsonObject input,AccountState account,TerminalCarrierServices services,long now)
    {
        _=services.Routes.Read(account);
        var management=services.Management??throw new TerminalRequestException(404,"not_found",Tr("Нет такого действия.","No such action."));
        var system=SystemField(Text(input,"systemAddr"),"systemAddr");
        var id=ArrivalId(input);
        NativeCarrierArrivalPoint? point=null;
        if(id is {Length:>0})
            point=management.ArrivalPoint(account,system,id)
                ??throw new TerminalRequestException(400,"arrival_invalid",Tr("Такой точки прибытия в этой системе нет.","That arrival point is not known in this system."),new JsonObject{["field"]="arrival"});
        var carrier=account.NativeFleetCarrier!.Carrier!;
        var from=carrier.SystemAddress;
        NativeCarrierJump jump;
        try{jump=management.TerminalJump(account,system,point);}
        catch(NativeDataException error)
        {
            var reason=error.Reason??"refused";
            throw new TerminalRequestException(409,"jump_refused",JumpRefusal(reason,error.Message),new JsonObject{["reason"]=reason,["detail"]=error.Message});
        }
        if(NativeCarrierPushPublisher.ScheduledJumpPatch(account,carrier,now) is {} push)services.Pushes?.Add(push);
        string Name(ulong address)=>services.SystemName(address) is {Length:>0} name?name:TerminalViews.Id(address);
        var label=carrier.VanityName.Length>0?carrier.VanityName+" ("+carrier.Callsign+")":"Fleet Carrier "+carrier.Callsign;
        var arrival=TerminalCarrierViews.Arrival(NativeCarrierRouteService.ArrivalView(jump.ArrivalPoint),jump.ArrivalFallback);
        var lines=new List<string>
        {
            from==system?Tr("{0} переместится внутри {1}: {2}, прыжок около {3} с.","{0} will move within {1}: {2}; the jump takes about {3} s.",label,Name(system),When(jump.DepartureUnix,now),NativeCarrierManagement.JumpSeconds)
                :Tr("{0} прыгнет из {1} в {2} ({3} св. лет): {4}, прыжок около {5} с.","{0} will jump from {1} to {2} ({3} ly): {4}; the jump takes about {5} s.",
                    label,Name(from),Name(system),jump.Distance.ToString("0.##",CultureInfo.InvariantCulture),When(jump.DepartureUnix,now),NativeCarrierManagement.JumpSeconds),
            Tr("Тритий: {0} т из {1} т.","Tritium: {0} t of {1} t.",jump.Fuel,carrier.Fuel),
        };
        if(jump.ArrivalPoint is {} chosen)
            lines.Add(jump.ArrivalFallback is null||jump.ArrivalFallback==NativeCarrierManagement.ArrivalMoved
                ?Tr("Прибудет {0}.","It arrives {0}.",ArrivalLabel(chosen.Kind,chosen.Name))+(jump.ArrivalFallback is null?"":" ("+ArrivalFallbackText(jump.ArrivalFallback)+")")
                :Tr("Выбранную точку ({0}) использовать нельзя: {1}.","The chosen point ({0}) cannot be used: {1}.",ArrivalName(chosen.Name),ArrivalFallbackText(jump.ArrivalFallback)));
        else lines.Add(Tr("Прибудет как обычно: к навигационному маяку или к одному из тел системы.","It arrives as usual: at the nav beacon or near a body of the system."));
        return new JsonObject{["jump"]=new JsonObject
        {
            ["from"]=new JsonObject{["systemAddr"]=TerminalViews.Id(from),["name"]=Name(from)},
            ["to"]=new JsonObject{["systemAddr"]=TerminalViews.Id(system),["name"]=Name(system)},
            ["distanceLy"]=jump.Distance,["departureUtc"]=TerminalViews.Utc(jump.DepartureUnix),["arrivalUtc"]=TerminalViews.Utc(jump.DepartureUnix+NativeCarrierManagement.JumpSeconds),
            ["tritium"]=jump.Fuel,["tritiumLeft"]=carrier.Fuel,["arrivalPoint"]=arrival,["whereDetail"]=jump.Arrive,["text"]=string.Join("\n",lines),
        }};
    }

    /// <summary>The refusal text of a manual jump by the jump validator's reason; an unknown reason keeps the server's English text.</summary>
    private static string JumpRefusal(string reason,string fallback)=>reason switch
    {
        "no-carrier"=>Tr("У вас нет своего носителя.","You do not own a carrier."),
        "cooldown"=>Tr("Прыжковый двигатель носителя остывает.","The carrier's jump drive is cooling down."),
        "lockdown"=>Tr("Текущий прыжок уже нельзя изменить: площадки закрыты.","The current jump can no longer be changed: the landing pads are locked."),
        "jumping"=>Tr("Носитель уже в прыжке.","The carrier is already jumping."),
        "taxi-hold"=>Tr("Поездка на такси привязывает вас к носителю.","A taxi ride ties you to the carrier."),
        "fuel"=>Tr("У носителя мало трития для этого.","The carrier has too little Tritium for this."),
        "range"=>Tr("Система дальше 500 св. лет от носителя: проложите маршрут.","The system is more than 500 ly from the carrier: plot a route."),
        "permit"=>Tr("В эту систему нужен допуск.","This system needs a permit."),
        "same-system"=>Tr("Носитель уже в этой системе: выберите точку прибытия, чтобы переместить его внутри системы.","The carrier is already in this system: choose an arrival point to move it within the system."),
        "same-body"=>Tr("Носитель уже у этой точки.","The carrier is already at this point."),
        "unknown-system"=>Tr("Система неизвестна серверу: носитель не может прыгнуть туда.","The system is unknown to the server: the carrier cannot jump there."),
        "unservable" or "system" or "no-anchor"=>Tr("Носитель не может прыгнуть в эту систему.","The carrier cannot jump to this system."),
        _=>fallback.Length>0?fallback:Tr("Прыжок отклонён.","The jump was refused."),
    };
}
