using System.Globalization;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The terminal's carrier calls (TERMINAL-API.md 11.4): POST carrier/come ("Call to my system", the chat command <c>/carrier come</c>) and POST carrier/support
/// ("Jump to my position", <c>/carrier support</c>, server option online.carrierSupport). Both run <see cref="NativeCarrierManagement.Summon"/> /
/// <see cref="NativeCarrierManagement.Support"/>, the chat commands' own rules, inside <see cref="ITerminalSource.CarrierAsync{T}"/> (the carrier pre-pass before and
/// after, one transaction, the carrier pushes after the commit) through the shared action pipeline (idempotency key, stored reply, rate limit). A refusal changes
/// nothing and answers <c>409 call_refused</c> with <c>details.reason</c> (the chat command's reason code) and <c>details.detail</c> (its English text). The
/// terminal shows the reply text; no inbox mail is written (the chat command mails because chat has no other answer channel).
/// </summary>
public sealed partial class TerminalApi
{
    private static JsonObject CarrierCall(string kind,AccountState account,TerminalCarrierServices services,long now)
    {
        var management=services.Management??throw new TerminalRequestException(404,"not_found",Tr("Нет такого действия.","No such action."));
        var support=kind=="carrierSupport";
        var route=support?NativeCarrierManagement.TerminalSupportRoute:NativeCarrierManagement.TerminalSummonRoute;
        var from=account.NativeFleetCarrier?.Carrier?.SystemAddress??0;
        var outcome=support?management.Support(account,route):management.Summon(account,route);
        if(outcome.Kind=="refused")
        {
            var code=outcome.Code??"refused";
            // Owner rules 2026-11-13: a "fuel" refusal carries its numbers (needed, available = depot + hold, jumps of the route); no-route its planner code.
            throw new TerminalRequestException(409,"call_refused",CallRefusal(code,outcome,account,now),
                new JsonObject{["action"]=support?"support":"come",["reason"]=code,["detail"]=outcome.Reason,["tritiumNeeded"]=outcome.Needed,
                    ["tritiumAvailable"]=outcome.Available,["hops"]=outcome.Hops>0?outcome.Hops:null,["routeFailure"]=outcome.Detail});
        }
        var carrier=account.NativeFleetCarrier!.Carrier!;
        var here=account.NativeSave!.Profile.CurrentSystem;
        var label=carrier.VanityName.Length>0?carrier.VanityName+" ("+carrier.Callsign+")":"Fleet Carrier "+carrier.Callsign;
        string Name(ulong system)=>services.SystemName(system) is {Length:>0} name?name:system.ToString(CultureInfo.InvariantCulture);
        var jump=outcome.Kind is "scheduled" or "en-route" or "route"?carrier.Jump:null;
        // The chat command's push after a scheduled call (the owner panel shows the departure), sent by the source after the commit.
        if(outcome.Kind is "scheduled" or "route"&&jump is not null&&NativeCarrierPushPublisher.ScheduledJumpPatch(account,carrier,now) is {} push)services.Pushes?.Add(push);
        var lines=new List<string>();
        if(outcome.Route is {} plotted)
        {
            // Owner rule 2026-11-13: more than 500 ly away the call plots a route and starts it (or one is already under way).
            lines.AddRange(NativeCarrierManagement.RouteLines(plotted,started:outcome.Kind=="route",support,now));
            if(support&&outcome.Kind=="route")lines.Add(Tr("Следующий вызов поддержки через {0} мин.","Next support call in {0} min.",Minutes(carrier.SupportCooldownUntil-now)));
        }
        else switch(outcome.Kind)
        {
            case "aboard":lines.Add(Tr("Вы уже на борту {0}.","You are aboard {0} already.",label));break;
            case "in-place":
                lines.Add(support?Tr("{0} уже рядом с вами в {1}: ничего не изменилось, тритий не списан.","{0} is already next to you in {1}: nothing changed, nothing charged.",label,Name(here))
                    :Tr("{0} уже там, в {1}: ничего не изменилось.","{0} is already there in {1}: nothing changed.",label,Name(here)));
                break;
            case "en-route":
                lines.Add(support&&jump is {Support:true}
                    ?Tr("{0} уже летит в {1} как поддержка: {2}.","{0} is already on its way to {1} as support: {2}.",label,Name(jump.SystemAddress),When(jump.DepartureUnix,now))
                    :Tr("{0} уже летит в {1}: {2}.","{0} is already on its way to {1}: {2}.",label,Name(jump!.SystemAddress),When(jump.DepartureUnix,now)));
                break;
            default:   // scheduled: a normal jump, between systems or within the carrier's own (owner rule 2026-11-13: no instant move)
                lines.Add(jump!.SystemAddress==from
                    ?Tr("{0} прыгнет к вам внутри {1}: {2}, прыжок около {3} с.","{0} will jump to you within {1}: {2}; the jump takes about {3} s.",
                        label,Name(from),When(jump.DepartureUnix,now),NativeCarrierManagement.JumpSeconds)
                    :Tr("{0} прыгнет из {1} в {2} ({3} св. лет): {4}, прыжок около {5} с.","{0} will jump from {1} to {2} ({3} ly): {4}; the jump takes about {5} s.",
                        label,Name(from),Name(jump.SystemAddress),jump.Distance.ToString("0.##",CultureInfo.InvariantCulture),When(jump.DepartureUnix,now),NativeCarrierManagement.JumpSeconds));
                lines.Add(Tr("Тритий: {0} т из {1} т.","Tritium: {0} t of {1} t.",jump.Fuel,carrier.Fuel)
                    +(support?" "+Tr("Следующий вызов поддержки через {0} мин.","Next support call in {0} min.",Minutes(carrier.SupportCooldownUntil-now)):""));
                if(!support)lines.Add(NativeChatCommands.ArrivalNote(support:false,outcome));
                if(jump.Hidden)lines.Add(NativeChatCommands.HiddenNote());
                break;
        }
        if(support&&jump is {Support:true}&&outcome.Route is null)lines.Add(NativeChatCommands.ArrivalNote(support:true,outcome));
        if(support&&outcome.Kind is "scheduled" or "route")
            lines.Add(Tr("Сервер не видит корабли и боевые объекты. Пушки носителя защищают только носитель.","The server cannot see ships or battle objects. The carrier's guns defend the carrier only."));
        return new JsonObject{["call"]=new JsonObject
        {
            ["action"]=support?"support":"come",["kind"]=outcome.Kind,["text"]=string.Join("\n",lines),
            ["carrier"]=new JsonObject{["name"]=carrier.VanityName,["callsign"]=carrier.Callsign},
            ["from"]=new JsonObject{["systemAddr"]=TerminalViews.Id(from),["name"]=Name(from)},
            ["to"]=outcome.Route is {} target?new JsonObject{["systemAddr"]=TerminalViews.Id(target.Destination),["name"]=target.DestinationName}
                :jump is null?new JsonObject{["systemAddr"]=TerminalViews.Id(carrier.SystemAddress),["name"]=Name(carrier.SystemAddress)}
                :new JsonObject{["systemAddr"]=TerminalViews.Id(jump.SystemAddress),["name"]=Name(jump.SystemAddress)},
            ["distanceLy"]=jump?.Distance,["departureUtc"]=jump is null?null:TerminalViews.Utc(jump.DepartureUnix),
            ["arrivalUtc"]=jump is null?null:TerminalViews.Utc(jump.DepartureUnix+NativeCarrierManagement.JumpSeconds),
            ["tritium"]=outcome.Route?.Tritium??jump?.Fuel??outcome.Fuel,["tritiumLeft"]=carrier.Fuel,["supportJump"]=jump?.Support??false,
            ["jumpCooldownUntilUtc"]=carrier.CooldownUntil>now?TerminalViews.Utc(carrier.CooldownUntil):null,
            ["supportCooldownUntilUtc"]=carrier.SupportCooldownUntil>now?TerminalViews.Utc(carrier.SupportCooldownUntil):null,
            ["whereDetail"]=outcome.Where,["sameSystem"]=jump is not null&&jump.SystemAddress==from,["hidden"]=jump?.Hidden??false,
            ["departsInSeconds"]=jump is null?null:Math.Max(0,jump.DepartureUnix-now),
            ["route"]=outcome.Route is {} r?new JsonObject
            {
                ["destination"]=new JsonObject{["systemAddr"]=TerminalViews.Id(r.Destination),["name"]=r.DestinationName},["hops"]=r.Hops,["current"]=r.Current,
                ["totalLy"]=r.TotalLy,["tritium"]=r.Tritium,["nextDepartureUtc"]=r.NextDepartureUnix is {} n?TerminalViews.Utc(n):null,
                ["etaUtc"]=r.EtaUnix is {} e?TerminalViews.Utc(e):null,["returnShort"]=r.ReturnShort,
            }:null,
        }};
    }

    /// <summary>The <c>call</c> object of GET carrier/route: what the two call buttons would do now (no change). Null without a personal carrier or a game host.</summary>
    private static JsonObject? CallRead(AccountState account,TerminalCarrierServices services,long now)
    {
        if(services.Management is not {} management||account.NativeFleetCarrier?.Carrier is not {} carrier||account.NativeSave is null)return null;
        var system=account.NativeSave.Profile.CurrentSystem;
        // Owner rules 2026-11-13: the one evaluator the calls act on (NativeCarrierManagement.CheckCall), so the buttons know before the click.
        var come=management.CheckCall(account,carrier,system,support:false);
        var help=management.CheckCall(account,carrier,system,support:true);
        var settings=management.SupportSettings;
        var support=Preview(help);
        support["enabled"]=settings.Enabled;support["tritium"]=help.Needed;support["cooldownSeconds"]=settings.CooldownSeconds;
        support["maxPositionAgeSeconds"]=settings.MaxPositionAgeSeconds;
        support["readyUtc"]=carrier.SupportCooldownUntil>now?TerminalViews.Utc(carrier.SupportCooldownUntil):null;
        // Owner request 2026-11-16: docked at (or flying near) the colonisation hub, both calls arrive next to the hub; the terminal says so instead of its usual lines.
        var hub=management.HubArrivalPreview(account);
        return new JsonObject
        {
            ["arrivalKind"]=hub is null?null:NativeCarrierManagement.ColonyHubKind,["arrivalText"]=hub is null?null:NativeChatCommands.HubArrivalNote(hub),
            ["commanderSystemAddr"]=TerminalViews.Id(system),["commanderSystemName"]=services.SystemName(system),["sameSystem"]=come.SameSystem,
            ["distanceLy"]=come.DistanceLy,["comeTritium"]=come.Needed,["tritiumAvailable"]=come.Available,["maxJumpLy"]=NativeCarrierManagement.MaximumRange,
            ["come"]=Preview(come),["support"]=support,
        };
    }

    /// <summary>
    /// What one call would do now (TERMINAL-API.md 11.4, owner rules 2026-11-13): tritiumNeeded (the jump, or the whole route; null with an unknown distance),
    /// tritiumAvailable (depot + hold), route (more than 500 ly: a route is plotted and started), hops (1 for one jump; null when no route was found), blocked
    /// (null, "fuel", "no-route", "route-loading"), blockedText (the reason in the request's language), routeFailure (the planner's code of a no-route).
    /// </summary>
    private static JsonObject Preview(NativeCarrierManagement.CallCheck check)=>new()
    {
        ["tritiumNeeded"]=check.Needed,["tritiumAvailable"]=check.Available,["route"]=check.Route||check.Code is "no-route" or "route-loading",
        ["hops"]=check.Hops?.Count??(check.Code is "no-route" or "route-loading"?null:1),["blocked"]=check.Code,
        ["blockedText"]=check.Code switch
        {
            null=>null,
            "fuel"=>NativeCarrierManagement.ShortText(check.Needed??0,check.Available,check.Hops?.Count??1),
            _=>NativeCarrierManagement.NoRouteText(check.Detail),
        },
        ["routeFailure"]=check.Code is "fuel"?null:check.Detail,
    };

    private static JsonObject WithCall(JsonObject read,JsonObject? call,JsonObject favourites){read["call"]=call;read["favourites"]=favourites;return read;}
    /// <summary>GET carrier/favourites: the list alone (the route read is taken first only for its no_carrier refusal).</summary>
    private static JsonObject WithFavourites(CarrierRouteRead _,AccountState account,TerminalCarrierServices services)=>FavouritesView(account,services);

    private static long Minutes(long seconds)=>Math.Max(1,(seconds+59)/60);
    /// <summary>"departs in 14:37 (14:31:00 UTC)" (<see cref="NativeCarrierManagement.Departs"/>).</summary>
    private static string When(long unix,long now)=>NativeCarrierManagement.Departs(unix,now);

    /// <summary>The refusal text of a call, by the chat command's reason code; an unknown code keeps the server's English text.</summary>
    private static string CallRefusal(string code,NativeCarrierManagement.SummonOutcome outcome,AccountState account,long now)
    {
        var fallback=outcome.Reason??"";
        if(outcome.Clearance is {} range)
            return Tr("До центра {0} сейчас {1} км, для прибытия нужно минимум {2} км. Отдалитесь ещё на {3} км и дождитесь обновления позиции. Тритий не списан.",
                "Distance from the centre of {0} is {1} km. Arrival requires at least {2} km. Move {3} km farther out and wait for the next position update. No Tritium charged.",
                range.Body,Math.Round(range.Current/1000),Math.Ceiling(range.Minimum/1000),Math.Ceiling((range.Minimum-range.Current)/1000));
        // Owner rules 2026-11-13: short of Tritium with the numbers and the next step; no route with the planner's reason.
        if(code=="fuel"&&outcome.Needed is {} needed&&outcome.Available is {} available)return NativeCarrierManagement.ShortText(needed,available,outcome.Hops);
        if(code is "no-route" or "route-loading")return NativeCarrierManagement.NoRouteText(code=="route-loading"?"catalog_loading":outcome.Detail);
        if(code.StartsWith("stored:",StringComparison.Ordinal))return Tr("Корабли на хранении не смогли последовать за носителем; носитель остаётся.","The ships stored on the carrier could not follow it; the carrier stays.");
        return code switch
        {
            "off"=>Tr("Поддержка носителем выключена на этом сервере.","Carrier support is switched off on this server."),
            "no-carrier"=>Tr("У вас нет своего носителя.","You do not own a carrier."),
            "no-commander"=>Tr("Командир недоступен.","Commander unavailable."),
            "support-cooldown"=>Tr("Команда поддержки отдыхает: ещё {0} мин.","The support crew is standing down: {0} min left.",
                Minutes((account.NativeFleetCarrier?.Carrier?.SupportCooldownUntil??now)-now)),
            "cooldown"=>Tr("Прыжковый двигатель носителя остывает.","The carrier's jump drive is cooling down."),
            "jump-pending"=>Tr("У носителя уже запланирован прыжок: сначала отмените его в панели управления носителем.","The carrier has a jump scheduled: cancel it in the carrier management panel first."),
            "lockdown"=>Tr("Текущий прыжок уже нельзя изменить: площадки закрыты.","The current jump can no longer be changed: the landing pads are locked."),
            "jumping"=>Tr("Носитель уже в прыжке.","The carrier is already jumping."),
            "taxi-hold"=>Tr("Поездка на такси привязывает вас к носителю.","A taxi ride ties you to the carrier."),
            "not-flying"=>Tr("Взлетите (не в доке и не пешком) и вызовите снова.","Launch and fly (not docked, not on foot), then call again."),
            "fuel"=>Tr("У носителя мало трития для этого.","The carrier has too little Tritium for this."),
            "stale-position"=>Tr("У сервера нет свежей позиции вашего корабля: игра присылает её раз в минуту-две, повторите чуть позже.",
                "The server has no fresh report of your position: the game sends one every minute or two, retry shortly."),
            "no-anchor"=>Tr("От вашей позиции носитель не поставить: вылетите в открытый космос и повторите.","Your position cannot anchor the carrier: fly into open space and retry."),
            "surface"=>Tr("Вы слишком близко к поверхности: поднимитесь в открытый космос и повторите.","You are too close to a surface: climb into open space and retry."),
            "body-unknown"=>Tr("Размер ближайшего тела неизвестен, точку прибытия не проверить. Используйте вызов в систему.",
                "The size of the body you are near is not known, so the arrival point cannot be checked. Use the call to your system."),
            "star" or "body" or "ring"=>Tr("Вы слишком близко к звезде, планете или кольцам: носитель не может безопасно прибыть.","You are too close to a star, a planet or rings for the carrier to arrive safely."),
            "station"=>Tr("Рядом орбита станции. Измените расстояние до звезды хотя бы на 100 км и повторите вызов.","Station orbit nearby. Change your distance from the star by at least 100 km and retry."),
            "obstacle"=>Tr("Все линии прибытия перекрыты известными объектами.","Every arrival line is blocked by a known object."),
            "range"=>Tr("Ваша система дальше 500 св. лет от носителя.","Your system is more than 500 ly from the carrier."),
            "permit"=>Tr("В вашу систему нужен допуск.","Your system needs a permit."),
            "unknown-system" or "unservable" or "system" or "same-body"=>Tr("Носитель не может прыгнуть в вашу систему.","The carrier cannot jump to your system."),
            _=>fallback.Length>0?fallback:Tr("Вызов отклонён.","The call was refused."),
        };
    }
}
