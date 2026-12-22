using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The terminal's "Navigator" tab (TEST server only; spec 2026-11-13-edo-navigation-design.md, owner decisions 2026-11-13; TERMINAL-API.md section 15):
/// <list type="bullet">
/// <item><c>GET /edo/v1/nav</c>: the executor's report, the game's current target (Status.json Destination, resolved against the local catalogue with the
/// pad-fit line), the ship (size, Supercruise Assist, Advanced Docking Computer), the settings and the last request.</item>
/// <item><c>GET /edo/v1/nav/systems?q=</c>: system search (up to <see cref="NavSearchLimit"/>, nearest first among equal ranks).</item>
/// <item><c>GET /edo/v1/nav/destinations?system=</c> (absent = current): the known stations, settlements and bodies of a system with their pads and the
/// land decision; another system is listed but its travel is "next phase" (phase 1 travels in the current system only).</item>
/// <item><c>POST /edo/v1/nav/start</c> {source: game|list, system, kind, id, land, dry, arrival?}, <c>POST /edo/v1/nav/stop</c>, <c>POST /edo/v1/nav/settings</c>
/// {landIfPossible}.</item>
/// </list>
/// Every endpoint answers 404 <c>not_found</c> unless the server's internal switch EDO_NAVIGATOR=1 is on, so the live server shows no tab. The intent lives in
/// memory (no idempotency record); the settings are one small store transaction (AccountState.GuardRules.LandIfPossible).
/// </summary>
public sealed partial class TerminalApi
{
    internal const int NavSearchLimit=8,NavListLimit=200;
    /// <summary>Supercruise Assist and the Advanced Docking Computer by their internal module names (case-insensitive: the save writes Int_SuperCruiseAssist).</summary>
    internal const string NavAssistModule="Int_SuperCruiseAssist",NavDockingModule="Int_DockingComputer_Advanced";

    private static bool NavServed(ITerminalSource source)=>source.Navigator is {Enabled:true};

    /// <summary>What the navigator needs from the commander's state (read in one store read).</summary>
    internal sealed record NavCommander(ulong System,ulong Market,bool Docked,bool OnFoot,string? Hull,bool Assist,bool Docking,GuardRules Rules);

    internal static NavCommander? NavCommanderOf(AccountState account)
    {
        if(account.Disabled||account.NativeSave is not {} save)return null;
        var ship=save.Snapshot.Vessels.FirstOrDefault(v=>v.Id==save.Snapshot.CurrentVesselId);
        var modules=ship?.Modules.Where(slot=>slot.Module is not null).Select(slot=>slot.Module!.Name).ToArray()??[];
        bool Has(string name)=>modules.Any(module=>string.Equals(module,name,StringComparison.OrdinalIgnoreCase));
        return new(save.Profile.CurrentSystem,ship?.MarketLocation?.MarketId??0,NativeJusticeActions.Docked(account),save.OnFoot is not null,ship?.Name,
            Has(NavAssistModule),Has(NavDockingModule),(account.GuardRules??GuardRules.Default).Normalized());
    }

    private async Task<NavCommander?> NavCommanderAsync(string accountId,ITerminalSource source)
    {
        var commander=await source.ReadAsync(state=>state.Accounts.TryGetValue(accountId,out var account)?NavCommanderOf(account):null).ConfigureAwait(false);
        return commander is not null&&source.Navigator?.CommanderView is {} view?view(commander):commander;
    }

    private static GameLinkReply NavNotFound()=>Error(404,"not_found",Tr("Не найдено.","Not found."));
    private static GameLinkReply NavUnauthorized()=>Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));

    private async Task<GameLinkReply> NavReadAsync(string accountId,string route,IReadOnlyDictionary<string,string> fields,ITerminalSource source)
    {
        if(!NavServed(source))return NavNotFound();
        try
        {
            if(await NavCommanderAsync(accountId,source).ConfigureAwait(false) is not {} commander)return NavUnauthorized();
            var nav=source.Navigator!;
            JsonNode? data=route switch
            {
                "nav"=>NavView(nav,commander,source.Guard),
                "nav/systems"=>NavSystems(nav,commander,fields.GetValueOrDefault("q")??""),
                "nav/destinations"=>NavDestinations(nav,commander,fields.GetValueOrDefault("system")),
                _=>null,
            };
            return data is null?NavNotFound():Reply(NavEnvelope(accountId,data.AsObject()));
        }
        catch(TerminalRequestException error){return Error(error.Status,error.Code,error.Message,error.Details);}
        catch(Exception error)when(error is TimeoutException or IOException){return Busy();}
    }

    private JsonObject NavEnvelope(string accountId,JsonObject data)=>new()
    {
        ["api"]=TerminalEventBus.Api,["asOf"]=new JsonObject{["utc"]=TerminalViews.Utc(clock()),["seq"]=bus?.Position(accountId)??"e0:0"},["data"]=data,
    };

    // ---------------- reads ----------------

    internal static JsonObject NavView(NativeNavigatorServices nav,NavCommander c,NativeGuardProbeServices? guard)
    {
        var report=nav.LastReport;var polling=nav.Polling;var intent=nav.Current;
        var world=nav.World;
        var size=NavigatorPadRule.ShipSize(c.Hull);
        return new JsonObject
        {
            ["enabled"]=true,["polling"]=polling,
            ["executor"]=report is null?null:new JsonObject
            {
                ["state"]=report.State,["stateLabel"]=NavStateLabel(report.State),["step"]=report.Step,["stepLabel"]=NavStepLabel(report.Step),
                ["reason"]=report.Reason,["reasonLabel"]=NavReasonLabel(report.Reason),["appliedSeq"]=Math.Max(0,report.Seq),["binds"]=report.Binds,
                ["bindsOk"]=report.Binds=="ok",["bindsLabel"]=NavBindsLabel(report.Binds),["statusFresh"]=report.Status=="fresh",
            },
            ["current"]=new JsonObject{["system"]=Id(c.System),["systemName"]=world?.SystemName(c.System),["docked"]=c.Docked,["market"]=Id(c.Market),["onFoot"]=c.OnFoot},
            ["ship"]=new JsonObject{["hull"]=c.Hull,["size"]=size.ToString(),["sizeLabel"]=NavSizeLabel(size),["assist"]=c.Assist,["docking"]=c.Docking},
            ["settings"]=new JsonObject{["landIfPossible"]=c.Rules.LandIfPossible,["arrivalDefault"]=c.Rules.ArrivalDefault,["requireModules"]=c.Rules.RequireModules,
                ["guard"]=guard is {Enabled:true}},
            ["gameTarget"]=NavGameTarget(nav,c,report),
            ["request"]=intent is null?null:new JsonObject
            {
                ["seq"]=intent.Seq,["verb"]=intent.Verb,["dry"]=intent.Dry,["ageMs"]=Math.Max(0,nav.AgeMs(intent)),
                ["action"]=intent.Plan?.Action,["arrival"]=intent.Plan?.Arrival,["target"]=intent.Plan is {} p?NavDisplayName(p.Target.Name):null,
                ["label"]=intent.Verb==NavigatorProtocol.Abort?Tr("стоп","stop"):NavPlanLabel(intent.Plan),
            },
            ["modulesText"]=NavModulesText(c),
            ["note"]=report is null
                // The executor keeps asking until the game session exists (ProbeConsentGate), so "nothing yet" usually means no game session yet.
                ?Tr("Навигатор в игре ещё не подключился. Он подключается в течение нескольких секунд после входа в игру (тестовый профиль запуска с EDO_NAVIGATOR=1). Если вы уже в игре и строка не меняется, игра запущена без этого профиля.",
                    "The navigator in the game has not connected yet. It connects within seconds after you enter the game (the TEST launch profile with EDO_NAVIGATOR=1). If you are in the game and this line stays, the game runs without that profile.")
                :polling?"":Tr("Навигатор давно не отвечал: игра закрыта или запущена без тестового профиля.","The navigator has not polled for a while: the game is closed or runs without the TEST profile."),
        };
    }

    private static string Id(ulong value)=>value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The game's target (the executor's last Status.json Destination) resolved against the catalogue of its system.</summary>
    private static JsonObject NavGameTarget(NativeNavigatorServices nav,NavCommander c,NativeNavigatorServices.Report? report)
    {
        // supported: yes (a Destination was seen in this session), unknown (none seen yet: no target set, or this client never writes it), off (no executor).
        var supported=report is null?"off":report.TargetSeen?"yes":"unknown";
        var json=new JsonObject{["supported"]=supported,["present"]=false};
        if(report?.Target is not {} target||target.Name.Length==0)
        {
            json["text"]=supported switch
            {
                // A target in the game is optional: a start from the list selects it in the game's nav panel by itself (owner 2026-11-16).
                "yes" or "unknown"=>Tr("В игре цель не выбрана. Это не обязательно: выберите цель в списке, навигатор сам выберет её в игре.",
                    "No target is set in the game. It is not needed: pick a destination in the list and the navigator selects it in the game itself."),
                _=>Tr("Навигатор в игре не запущен.","The navigator is not running in the game."),
            };
            return json;
        }
        var place=NavResolve(nav.World,target.System,target.Body,target.Name);
        var current=target.System==c.System||target.System==0;
        json["present"]=true;json["system"]=Id(target.System==0?c.System:target.System);json["systemName"]=nav.World?.SystemName(target.System==0?c.System:target.System);
        json["current"]=current;
        Place(json,place,c);
        json["text"]=current?"":Tr("Цель в другой системе: навигатор летает только внутри текущей системы.","The target is in another system: the navigator flies only within the current system.");
        return json;
    }

    /// <summary>
    /// A Destination (name, body id) as a catalogue place of its system; an unknown name is a "point" (a signal, beacon or other POI: arrive only).
    /// A fleet carrier matches by its callsign anywhere in the name (the game's form of a carrier Destination is not proven: "NAME CALLSIGN" in the
    /// drop event, the callsign alone in Docked), before the body id, so a carrier Destination with Body 0 never resolves to the star.
    /// </summary>
    internal static NavigatorPlace NavResolve(INavigatorWorld? world,ulong system,int body,string name)
    {
        var places=world?.Places(system)??[];
        return places.FirstOrDefault(p=>p.Kind is NavigatorProtocol.KindStation or NavigatorProtocol.KindSettlement&&NavigatorProtocol.SameName(p.Name,name))
            ??places.FirstOrDefault(p=>p.Kind==NavigatorProtocol.KindCarrier&&(NavigatorProtocol.SameName(p.Name,name)||HasCallsign(name,p.Callsign)))
            ??places.FirstOrDefault(p=>p.Kind==NavigatorProtocol.KindBody&&(NavigatorProtocol.SameName(p.Name,name)||body>=0&&p.Id==(ulong)body))
            ??new NavigatorPlace(NavigatorProtocol.KindPoint,0,name,null,null,null,null,null);
    }

    /// <summary>True when <paramref name="callsign"/> (XXX-XXX) is a whole word of <paramref name="text"/> (case-insensitive; words split at anything but a
    /// letter, digit or '-').</summary>
    internal static bool HasCallsign(string? text,string? callsign)
    {
        if(string.IsNullOrEmpty(text)||string.IsNullOrEmpty(callsign))return false;
        for(var at=text.IndexOf(callsign,StringComparison.OrdinalIgnoreCase);at>=0;at=text.IndexOf(callsign,at+1,StringComparison.OrdinalIgnoreCase))
        {
            static bool Word(char c)=>char.IsLetterOrDigit(c)||c=='-';
            var end=at+callsign.Length;
            if((at==0||!Word(text[at-1]))&&(end==text.Length||!Word(text[end])))return true;
        }
        return false;
    }

    /// <summary>The distance below which a place shows none (it would read "0.0 ls": the arrival star itself, or a place the catalogue puts on top of it).</summary>
    internal const double NavShownDistanceLs=0.05;

    /// <summary>
    /// The name the terminal shows for a place. The game names a colonisation megaship by a localisation key ("$EXT_PANEL_ColonisationShip; Halden Horizon":
    /// Status.json Destination, Docked, the docking events and the destination drop all write it so, owner journals 2026-11-16): shown as "Colonisation ship
    /// Halden Horizon"; any other "$KEY; text" shows its text. The executor still matches the game's own name (gameName, the plan's target).
    /// </summary>
    internal static string NavDisplayName(string name)
    {
        if(name.StartsWith(Economy.ColonyDepots.ShipNamePrefix,StringComparison.Ordinal)&&name[Economy.ColonyDepots.ShipNamePrefix.Length..].Trim() is {Length:>0} ship)
            return Tr("Корабль колонизации {0}","Colonisation ship {0}",ship);
        return NavigatorProtocol.Plain(name) is {Length:>0} plain?plain:name;
    }

    /// <summary>Writes one place's members (kind, id, name to show, the game's name, type, distance, pads, land decision) into <paramref name="json"/>.</summary>
    private static JsonObject Place(JsonObject json,NavigatorPlace p,NavCommander c)
    {
        var (land,reason)=NavLand(p,c);
        json["kind"]=p.Kind;json["kindLabel"]=NavKindLabel(p.Kind);json["id"]=Id(p.Id);json["name"]=NavDisplayName(p.Name);json["gameName"]=p.Name;json["type"]=p.Type;
        json["distanceLs"]=p.DistanceLs is double d&&double.IsFinite(d)&&d>=NavShownDistanceLs?Math.Round(d,1):null;json["body"]=p.BodyName;
        json["pads"]=p.Pads is {} pads?new JsonObject{["s"]=pads.Small,["m"]=pads.Medium,["l"]=pads.Large}:null;
        if(p.Kind==NavigatorProtocol.KindCarrier)
        {
            json["callsign"]=p.Callsign;json["owner"]=p.Owner;json["ownerLabel"]=NavCarrierOwnerLabel(p.Owner);json["docking"]=p.Docking;
        }
        json["land"]=new JsonObject{["possible"]=land,["reason"]=reason,["text"]=NavLandText(land,reason,p,c)};
        return json;
    }

    internal const string NavCarrierClosed="carrier-access";

    /// <summary>The land decision for this ship: the pad-fit rule, a carrier's docking access, then the docking computer (owner: no fitting pad or no
    /// computer = arrive and hand back).</summary>
    internal static (bool Land,string Reason) NavLand(NavigatorPlace place,NavCommander c)
    {
        var (fits,reason)=NavigatorPadRule.Decide(c.Hull,place.Kind,place.Pads);
        if(!fits)return (false,reason);
        if(place.Kind==NavigatorProtocol.KindCarrier&&!NavigatorCarrier.MayDock(place))return (false,NavCarrierClosed);
        return c.Docking?(true,reason):(false,"no-docking-computer");
    }

    private static string NavLandText(bool land,string reason,NavigatorPlace p,NavCommander c)
    {
        var size=NavSizeLabel(NavigatorPadRule.ShipSize(c.Hull));
        if(land)return Tr("Посадка: да (есть площадка для этого корабля, размер: {0}).","Land: yes (a pad fits this {0} ship).",size);
        return reason switch
        {
            NavigatorPadRule.NotLandable=>Tr("Посадка: нет (сюда только прилёт).","Land: no (arrive only here)."),
            NavigatorPadRule.PadsUnknown=>Tr("Посадка: нет (площадки неизвестны, не садимся).","Land: no (pads unknown, no landing)."),
            NavigatorPadRule.NoPads=>Tr("Посадка: нет (здесь нет площадок).","Land: no (no landing pads here)."),
            NavigatorPadRule.TooSmall=>Tr("Посадка: нет (нет площадки для корабля, размер: {0}).","Land: no (no pad for a {0} ship).",size),
            "no-docking-computer"=>Tr("Посадка: нет (нет продвинутого стыковочного компьютера).","Land: no (no Advanced Docking Computer fitted)."),
            NavCarrierClosed=>Tr("Посадка: нет (носитель закрыт для стыковки чужих кораблей, сюда только прилёт).","Land: no (the carrier does not take other commanders' ships: arrive only)."),
            _=>Tr("Посадка: нет.","Land: no."),
        };
    }

    private static string NavModulesText(NavCommander c)
    {
        var assist=c.Assist?Tr("ассистент круиза есть","Supercruise Assist fitted"):Tr("НЕТ ассистента круиза","NO Supercruise Assist");
        var docking=c.Docking?Tr("стыковочный компьютер есть","docking computer fitted"):Tr("нет продвинутого стыковочного компьютера (только прилёт)","no Advanced Docking Computer (arrive only)");
        return Tr("Модули: ","Modules: ")+assist+", "+docking+".";
    }

    private static JsonObject NavSystems(NativeNavigatorServices nav,NavCommander c,string query)
    {
        var q=query.Trim();
        if(q.Length<2)return new JsonObject{["ready"]=true,["items"]=new JsonArray(),["text"]=Tr("Введите не меньше 2 букв.","Type at least 2 letters.")};
        if(q.Length>64)throw new TerminalRequestException(400,"invalid_argument",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]="q"});
        var hits=nav.World?.Search(q,c.System,NavSearchLimit);
        if(hits is null)return new JsonObject{["ready"]=false,["items"]=new JsonArray(),["text"]=Tr("Каталог систем ещё строится, повторите через минуту.","The system catalogue is still being built; retry in a minute.")};
        return new JsonObject
        {
            ["ready"]=true,
            ["items"]=new JsonArray(hits.Select(hit=>(JsonNode)new JsonObject
            {
                ["system"]=Id(hit.Address),["name"]=hit.Name,["distanceLy"]=hit.DistanceLy is {} d?Math.Round(d,2):null,["current"]=hit.Address==c.System,
            }).ToArray()),
            ["text"]=hits.Count==0?Tr("Системы с таким именем нет в каталоге.","No system of that name is in the catalogue."):"",
        };
    }

    private static JsonObject NavDestinations(NativeNavigatorServices nav,NavCommander c,string? systemText)
    {
        var system=c.System;
        if(!string.IsNullOrEmpty(systemText)&&!ulong.TryParse(systemText,NumberStyles.None,CultureInfo.InvariantCulture,out system))
            throw new TerminalRequestException(400,"invalid_argument",Tr("Неверный параметр запроса.","Bad request parameter."),new JsonObject{["field"]="system"});
        if(nav.World?.Places(system) is not {} places)
            throw new TerminalRequestException(404,"nav_unknown_system",Tr("Эта система неизвестна локально.","This system is not known locally."),new JsonObject{["system"]=Id(system)});
        var current=system==c.System;
        // Carriers: the commander's own first (own, squadron), then the NPC and other carriers; each group nearest first.
        static int Rank(NavigatorPlace p)=>p.Owner switch{NavigatorCarrier.Own=>0,NavigatorCarrier.Squadron=>1,NavigatorCarrier.Npc=>2,_=>3};
        JsonArray List(string kind)=>new(places.Where(p=>p.Kind==kind).OrderBy(Rank).ThenBy(p=>p.DistanceLs??double.MaxValue).ThenBy(p=>p.Name,StringComparer.Ordinal)
            .Take(NavListLimit).Select(p=>(JsonNode)Place(new JsonObject(),p,c)).ToArray());
        var stations=List(NavigatorProtocol.KindStation);var settlements=List(NavigatorProtocol.KindSettlement);var bodies=List(NavigatorProtocol.KindBody);
        var carriers=List(NavigatorProtocol.KindCarrier);
        return new JsonObject
        {
            ["system"]=Id(system),["systemName"]=nav.World.SystemName(system),["current"]=current,
            ["travel"]=new JsonObject{["allowed"]=current,["reason"]=current?"":"other-system",
                ["text"]=current?"":Tr("Только цели в текущей системе.","Only targets in your current system.")},
            ["stations"]=stations,["settlements"]=settlements,["carriers"]=carriers,["bodies"]=bodies,
            ["text"]=places.Count==0?Tr("В этой системе нет известных станций, поселений, носителей и планет.","No known stations, settlements, carriers or planets in this system."):"",
        };
    }

    // ---------------- actions ----------------

    private async Task<GameLinkReply> NavActionAsync(string accountId,string kind,JsonObject input,ITerminalSource source)
    {
        var nav=source.Navigator!;
        try
        {
            if(kind=="navSettings")return await NavSettingsAsync(accountId,input,source).ConfigureAwait(false);
            if(kind=="navStop")
            {
                // STOP never waits for the store: the abort intent first, the view only when the commander can be read now.
                var stop=nav.Stop();
                NavCommander? reader=null;
                // Whatever the store answers (busy, unauthorised, failing), the abort is already queued: STOP always answers 200, the view is optional.
                try{reader=await NavCommanderAsync(accountId,source).ConfigureAwait(false);}
                catch(Exception error)when(error is not OutOfMemoryException){}
                return Reply(NavEnvelope(accountId,new JsonObject
                {
                    ["outcome"]="stopped",["request"]=new JsonObject{["seq"]=stop.Seq,["verb"]=stop.Verb},
                    ["text"]=Tr("Стоп отправлен: управление у вас.","Stop sent: you have the helm."),["nav"]=reader is null?null:NavView(nav,reader,source.Guard),
                }));
            }
            if(await NavCommanderAsync(accountId,source).ConfigureAwait(false) is not {} commander)return NavUnauthorized();
            if(nav.Busy)throw NavRefused("nav_busy",Tr("Навигатор уже ведёт корабль: сначала СТОП.","The navigator is already flying: press STOP first."));
            var (plan,dry)=NavPlanFrom(input,nav,commander,source.Guard);
            if(!nav.Polling)throw NavRefused("nav_not_polling",Tr("Навигатор в игре не отвечает: запустите игру с тестовым профилем.","The navigator in the game is not answering: start the game with the TEST profile."));
            if(nav.LastReport is {} report&&report.Binds!="ok"&&report.Binds.Length>0)
                throw NavRefused("nav_binds",NavBindsLabel(report.Binds));
            var (intent,refusal)=nav.Start(plan,dry);
            if(intent is null)throw NavRefused("nav_busy",refusal=="busy"?Tr("Навигатор уже ведёт корабль: сначала СТОП.","The navigator is already flying: press STOP first."):refusal??"");
            var text=(dry?Tr("Проверка (dry): ","Check (dry): "):Tr("Старт: ","Start: "))+NavPlanLabel(plan)+". "
                +(plan.LandReason.Length>0?NavLandText(false,plan.LandReason,plan.Target,commander)+" ":"")
                +(dry?Tr("Клавиши не нажимаются.","No key is pressed."):Tr("Закройте терминал: через 3 с после этого корабль полетит сам. Затем любая клавиша, мышь или стик = отмена.",
                    "Close the terminal: 3 s later the ship flies itself. After that any key, mouse or stick = cancel."));
            return Reply(NavEnvelope(accountId,new JsonObject
            {
                ["outcome"]=dry?"dry":"started",["request"]=new JsonObject{["seq"]=intent.Seq,["verb"]=intent.Verb,["dry"]=dry},["text"]=text,
                ["plan"]=new JsonObject{["action"]=plan.Action,["arrival"]=plan.Arrival,["land"]=plan.Land,["landReason"]=plan.LandReason,["target"]=NavDisplayName(plan.Target.Name),
                    ["gameName"]=plan.Target.Name,["kind"]=plan.Target.Kind},
                ["nav"]=NavView(nav,commander,source.Guard),
            }));
        }
        catch(TerminalRequestException error){return Error(error.Status,error.Code,error.Message,error.Details);}
        catch(Exception error)when(error is TimeoutException or IOException){return Busy();}
    }

    private static TerminalRequestException NavRefused(string code,string message,JsonObject? details=null)=>new(409,code,message,details);

    /// <summary>
    /// The plan of a start request, or a refusal (409). Game source: the executor's last reported Destination; list source: {system, kind, id} from the catalogue.
    /// Phase 1 travels in the current system only. Land = the request's "land" (the tab's checkbox, default the stored "land if possible") AND the pad fits AND an
    /// Advanced Docking Computer is fitted; otherwise the ship arrives and the helm comes back. Defensive arrival needs the guard on this server, an "arrive"
    /// action and a target that is not a station (owner rule 5: no combat AI near a station; a 0 km radius turns the rule off).
    /// </summary>
    internal static (NativeNavigatorServices.Plan Plan,bool Dry) NavPlanFrom(JsonObject input,NativeNavigatorServices nav,NavCommander c,NativeGuardProbeServices? guard)
    {
        bool? Flag(string name)=>input[name] is JsonValue value&&value.TryGetValue<bool>(out var flag)?flag:null;
        var source=Text(input,"source")??"";
        if(source is not (NavigatorProtocol.SourceGame or NavigatorProtocol.SourceList))
            throw new TerminalRequestException(400,"nav_invalid",Tr("Нужен источник цели: game или list.","A target source is required: game or list."),new JsonObject{["field"]="source"});
        if(c.OnFoot)throw NavRefused("nav_not_in_ship",Tr("Командир не в корабле.","The commander is not aboard the ship."));
        // Supercruise Assist is always required: the executor has no steering of its own (the module check in the rules cannot waive it).
        if(!c.Assist)
            throw NavRefused("nav_modules",Tr("Нужен ассистент круиза (Supercruise Assist): без него навигатор не может вести корабль.",
                "Supercruise Assist is required: without it the navigator cannot fly the ship."));
        NavigatorPlace place;ulong system;
        if(source==NavigatorProtocol.SourceGame)
        {
            if(nav.LastReport?.Target is not {} target||target.Name.Length==0)
                throw NavRefused("nav_no_target",Tr("В игре цель не выбрана.","No target is set in the game."));
            system=target.System==0?c.System:target.System;
            place=NavResolve(nav.World,system,target.Body,target.Name);
            // A carrier picked in the game travels under the name the game reported: the executor compares Status.json Destination with the plan's name,
            // and the game's form of a carrier Destination is not proven (the catalogue's "NAME CALLSIGN" may differ).
            if(place.Kind==NavigatorProtocol.KindCarrier)place=place with{Name=target.Name};
        }
        else
        {
            if(!ulong.TryParse(Text(input,"system")??"",NumberStyles.None,CultureInfo.InvariantCulture,out system)||system==0)system=c.System;
            var kind=Text(input,"kind")??"";
            if(!ulong.TryParse(Text(input,"id")??"",NumberStyles.None,CultureInfo.InvariantCulture,out var id))
                throw new TerminalRequestException(400,"nav_invalid",Tr("Нужна цель из списка.","A destination from the list is required."),new JsonObject{["field"]="id"});
            if(nav.World?.Places(system) is not {} places)
                throw new TerminalRequestException(404,"nav_unknown_system",Tr("Эта система неизвестна локально.","This system is not known locally."));
            place=places.FirstOrDefault(p=>p.Kind==kind&&p.Id==id)
                ??throw new TerminalRequestException(404,"nav_unknown_destination",Tr("Такой цели в системе нет.","No such destination in this system."));
        }
        if(system!=c.System)throw NavRefused("nav_next_phase",Tr("Только цели в текущей системе.","Only targets in your current system."),new JsonObject{["system"]=Id(system)});
        if(c.Docked&&c.Market!=0&&place.Dockable&&place.Id==c.Market)
            throw NavRefused("nav_already_there",Tr("Вы уже здесь.","You are already there."));
        var wantLand=Flag("land")??c.Rules.LandIfPossible;
        var (canLand,landReason)=NavLand(place,c);
        var land=wantLand&&canLand;
        var action=land?NavigatorProtocol.ActionLand:NavigatorProtocol.ActionArrive;
        var arrival=Text(input,"arrival") is {} asked&&asked is GuardRules.HandBack or GuardRules.Defensive?asked:c.Rules.ArrivalDefault;
        // A fleet carrier counts as a station here (owner rule 5: no combat AI where commanders dock).
        if(arrival==GuardRules.Defensive&&(land||guard is not {Enabled:true}||place.Kind is NavigatorProtocol.KindStation or NavigatorProtocol.KindCarrier&&c.Rules.StationRadiusKm>0))
            arrival=GuardRules.HandBack;
        return (new(action,arrival,source,place,system,nav.World?.SystemName(system),land,wantLand&&!canLand?landReason:"",
            NavTravelBound(place,nav.World?.Places(system),c)),Flag("dry")??false);
    }

    /// <summary>
    /// The upper bound of the supercruise distance in light seconds for the executor's travel watchdog: the target's distance from the arrival star plus the
    /// start's (the docked station's, else the farthest known place of the system, since a ship in supercruise can be anywhere). Null when the target's
    /// distance is unknown (the executor then uses its fixed bound).
    /// </summary>
    internal static double? NavTravelBound(NavigatorPlace target,IReadOnlyList<NavigatorPlace>? places,NavCommander c)
    {
        if(target.DistanceLs is not double to||!double.IsFinite(to)||to<0)return null;
        var known=(places??[]).Select(p=>p.DistanceLs).Where(d=>d is double v&&double.IsFinite(v)&&v>=0).Select(d=>d!.Value).ToArray();
        var from=c.Docked&&c.Market!=0&&places?.FirstOrDefault(p=>p.Dockable&&p.Id==c.Market)
            is {DistanceLs:double start}&&double.IsFinite(start)&&start>=0?start:known.Length>0?known.Max():to;
        return Math.Round(to+from,1);
    }

    /// <summary>POST nav/settings {landIfPossible}: the stored default of the tab's checkbox (AccountState.GuardRules; the guard's memory copy follows).</summary>
    private async Task<GameLinkReply> NavSettingsAsync(string accountId,JsonObject input,ITerminalSource source)
    {
        if(input["landIfPossible"] is not JsonValue value||!value.TryGetValue<bool>(out var land))
            return Error(400,"nav_invalid",Tr("Нужно поле landIfPossible (true или false).","The field landIfPossible (true or false) is required."),new JsonObject{["field"]="landIfPossible"});
        var guard=source.Guard;
        var saved=await source.UpdateAsync(state=>
        {
            if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled||account.NativeSave is null)return false;
            var rules=UnknownMembers.Carry(account.GuardRules,(account.GuardRules??GuardRules.Default) with{LandIfPossible=land});
            account.GuardRules=rules;
            if(guard is not null)guard.Rules=rules;
            return true;
        }).ConfigureAwait(false);
        if(!saved)return NavUnauthorized();
        var commander=await NavCommanderAsync(accountId,source).ConfigureAwait(false);
        return Reply(NavEnvelope(accountId,new JsonObject
        {
            ["outcome"]="saved",["text"]=land?Tr("Сохранено: садиться, если возможно.","Saved: land if possible."):Tr("Сохранено: только прилёт.","Saved: arrive only."),
            ["nav"]=commander is null?null:NavView(source.Navigator!,commander,guard),
        }));
    }

    // ---------------- labels ----------------

    internal static string NavPlanLabel(NativeNavigatorServices.Plan? plan)=>plan is null?"":
        (plan.Action==NavigatorProtocol.ActionLand?Tr("сесть: ","land: "):Tr("прилететь: ","arrive: "))+NavDisplayName(plan.Target.Name)
        +(plan.Arrival==GuardRules.Defensive?Tr(" (по прибытии ИИ: оборона)"," (on arrival the AI defends)"):"");

    internal static string NavSizeLabel(char size)=>size switch{'S'=>Tr("малый","small"),'M'=>Tr("средний","medium"),_=>Tr("большой","large")};

    internal static string NavKindLabel(string kind)=>kind switch
    {
        NavigatorProtocol.KindStation=>Tr("станция","station"),NavigatorProtocol.KindSettlement=>Tr("поселение","settlement"),
        NavigatorProtocol.KindBody=>Tr("планета","planet"),NavigatorProtocol.KindCarrier=>Tr("носитель","carrier"),_=>Tr("точка","point"),
    };

    internal static string? NavCarrierOwnerLabel(string? owner)=>owner switch
    {
        NavigatorCarrier.Own=>Tr("ваш носитель","your carrier"),NavigatorCarrier.Squadron=>Tr("носитель эскадрильи","squadron carrier"),
        NavigatorCarrier.Npc=>Tr("НПС-носитель","NPC carrier"),NavigatorCarrier.Other=>Tr("носитель другого командира","another commander's carrier"),_=>null,
    };

    internal static string NavStateLabel(string state)=>state switch
    {
        "disarmed"=>Tr("Не готов","Not ready"),"idle"=>Tr("Ждёт","Waiting"),"countdown"=>Tr("Старт через 3 с","Starting in 3 s"),"running"=>Tr("Летит","Flying"),
        "paused"=>Tr("Пауза (игра не на переднем плане)","Paused (the game is not in front)"),"arrived"=>Tr("Прибыл","Arrived"),"aborted"=>Tr("Остановлен","Stopped"),
        "dry-done"=>Tr("Проверка пройдена","Check done"),_=>state,
    };

    internal static string NavStepLabel(string step)=>step switch
    {
        ""=>"","countdown"=>Tr("отсчёт","countdown"),"wait-terminal"=>Tr("ждёт, пока вы закроете терминал","waiting for you to close the terminal"),
        "near"=>Tr("запрос стыковки рядом с целью","requesting docking beside the target"),"launch"=>Tr("взлёт","launch"),"clear"=>Tr("уход от станции","leaving the station"),
        "select"=>Tr("поиск цели в панели","finding the target in the panel"),"cruise"=>Tr("вход в круиз","entering supercruise"),
        "assist"=>Tr("ассистент круиза","supercruise assist"),"travel"=>Tr("круиз, ассистент ведёт","supercruise, the assist flies"),
        "stop"=>Tr("остановка","stopping"),"request"=>Tr("запрос стыковки","requesting docking"),"granted"=>Tr("ждём разрешения","waiting for permission"),
        "approach"=>Tr("посадка, стыковочный компьютер","landing, docking computer"),_=>step,
    };

    internal static string NavReasonLabel(string reason)=>reason switch
    {
        ""=>"","arrived"=>Tr("прибыли, управление у вас","arrived, you have the helm"),"docked"=>Tr("сели, управление у вас","docked, you have the helm"),
        "player-input"=>Tr("вы взяли управление","you took the controls"),"stopped"=>Tr("остановлено кнопкой СТОП","stopped with STOP"),
        "attacked"=>Tr("атака: управление у вас","attack: you have the helm"),"interdicted"=>Tr("перехват: управление у вас","interdiction: you have the helm"),
        "not-foreground"=>Tr("игра не на переднем плане 30 с","the game was not in front for 30 s"),"server-lost"=>Tr("нет связи с сервером","no server connection"),
        "status-stale"=>Tr("Status.json не обновляется","Status.json is not updating"),"wrong-drop"=>Tr("выход из круиза не у цели","dropped out of supercruise away from the target"),
        "target-changed"=>Tr("цель в игре сменилась","the target in the game changed"),"target-lost"=>Tr("цель в игре снята","the target in the game was cleared"),
        "no-game-target"=>Tr("в игре цель не выбрана: выберите цель в списке или в игре","no target set in the game: pick one in the list or in the game"),
        // An older executor only (before 2026-11-16 it refused every start until a target had been locked in the game once).
        "destination-unsupported"=>Tr("старый навигатор: сначала выберите любую цель в игре, затем повторите","an older navigator: select any target in the game once, then retry"),
        "launch-row"=>Tr("взлёт не удался: открылось другое меню","launch failed: another menu opened"),
        "mass-locked"=>Tr("масс-блок: рядом станция или носитель. Отлетите, пока масс-блок не пропадёт, и повторите (или подлетите к цели ближе 7,5 км, чтобы сесть)",
            "mass-locked: a station or carrier is near. Fly away until the mass lock clears and retry (or come within 7.5 km of the target to land)"),
        NavigatorProtocol.AlreadyNear=>Tr("вы уже у цели, управление у вас","you are already at the target, you have the helm"),
        "too-far-mass-locked"=>Tr("до цели больше 7,5 км, а масс-блок мешает круизу: подлетите ближе 7,5 км или отлетите, пока масс-блок не пропадёт",
            "the target is beyond 7.5 km and the mass lock blocks supercruise: fly within 7.5 km, or away until the mass lock clears"),
        "timeout-near"=>Tr("цель не ответила на запрос стыковки (её нет в контактах?): подлетите ближе 7,5 км или отлетите, пока масс-блок не пропадёт",
            "the target did not answer the docking request (not in Contacts?): fly within 7.5 km, or away until the mass lock clears"),
        "terminal-open"=>Tr("терминал не закрыт 60 с: старт отменён","the terminal stayed open for 60 s: the start was cancelled"),
        "docking-wrong-station"=>Tr("запрос стыковки ушёл другой станции: отмените его в панели контактов, управление у вас",
            "the docking request went to another station: cancel it in the Contacts panel, you have the helm"),
        "not-in-nav-panel"=>Tr("цели нет в левой панели","the target is not in the left panel"),"docked-elsewhere"=>Tr("сели не туда","docked somewhere else"),
        "died"=>Tr("корабль погиб","the ship was destroyed"),"game-left"=>Tr("игра вышла в меню","the game left to the menu"),"jumped"=>Tr("прыжок в другую систему","jumped to another system"),
        "intent-stale"=>Tr("запрос устарел","the request was too old"),"docking-timeout"=>Tr("стыковка не успела","docking timed out"),
        "docking-cancelled"=>Tr("стыковка отменена","docking cancelled"),
        "assist-not-engaged"=>Tr("ассистент круиза не включился: тяга 0, управление у вас","Supercruise Assist did not engage: throttle zero, you have the helm"),
        "no-progress"=>Tr("цель не достигнута за расчётное время: тяга 0, управление у вас","the target was not reached in the expected time: throttle zero, you have the helm"),
        "hyperdrive-charging"=>Tr("заряжается гиперпрыжок: отмените его своей клавишей прыжка","a hyperspace jump is charging: cancel it with your jump key"),
        "fsd-charging"=>Tr("заряжается FSD без команды навигатора: управление у вас","the FSD is charging without a navigator command: you have the helm"),
        "keys-failed"=>Tr("клавиши не нажимаются (Windows отказал)","the keys could not be pressed (Windows refused them)"),
        NavigatorBinds.HyperOnlyWord=>NavBindsLabel(NavigatorBinds.HyperOnlyWord),
        _ when reason.StartsWith("timeout-",StringComparison.Ordinal)=>Tr("время шага вышло: ","step timed out: ")+NavStepLabel(reason["timeout-".Length..]),
        _ when reason.StartsWith("docking-denied",StringComparison.Ordinal)=>Tr("стыковка отклонена","docking denied")+(reason.Length>"docking-denied-".Length?" ("+reason["docking-denied-".Length..]+")":""),
        // The reason path carries the binds word lower-cased with '-' for ':' (NavigatorProtocol.Word); NavigatorBinds.Decode reads both forms.
        _ when reason.StartsWith("binds-",StringComparison.Ordinal)=>NavBindsLabel(reason["binds-".Length..]),
        _=>reason,
    };

    /// <summary>The terminal text of an executor binds word (<see cref="NavigatorBinds.Decode"/>: every unbound action is named; the legacy
    /// "missing:&lt;action&gt;" and "jump-key:&lt;action&gt;" words of older clients included).</summary>
    internal static string NavBindsLabel(string binds)
    {
        if(binds.Length==0)return "";
        var info=NavigatorBinds.Decode(binds);
        return info.Kind switch
        {
            "ok"=>Tr("Клавиши: все назначены.","Keys: all bound."),
            "unreadable"=>Tr("Клавиши: файл назначений не прочитан (нужен StartPreset и .binds в тестовом профиле).","Keys: the bindings could not be read (the TEST profile needs StartPreset and .binds)."),
            // In-game binding first: pilot navbinds refuses a profile whose StartPreset lines name an install preset (navbinds.py, "never writes there").
            "unbound"=>Tr("Клавиши: нет годной клавиши клавиатуры для: ","Keys: no usable keyboard key for: ")+string.Join(", ",info.Actions)
                +Tr(" (не назначено, или строки 1–3 StartPreset.4.start дают разные клавиши). Назначьте их в игре: Настройки → Управление (круиз и тяга — в управлении кораблём).",
                    " (not bound, or lines 1-3 of StartPreset.4.start give different keys). Bind them in the game: Options > Controls (supercruise and throttle are ship controls)."),
            // One literal per language: the catalogue test keys a Tr call by its literal arguments.
            "hyper-only"=>Tr("Клавиши: нужна отдельная клавиша «Круиз» (Supercruise). «Гипер/круиз» (HyperSuperCombination) может начать гиперпрыжок, навигатор её не нажимает: назначьте Supercruise в игре (Настройки → Управление, управление кораблём).",
                "Keys: a separate Supercruise key is required. HyperSuperCombination can start a hyperspace jump, so the navigator never presses it: bind Supercruise in the game (Options > Controls, ship controls)."),
            "jump-key"=>Tr("Клавиши: клавиша действия ","Keys: the key of ")+info.Actions[0]
                +(info.JumpAction is {} jump?Tr(" нажимает и прыжок ("," also triggers a jump (")+jump+")":Tr(" также запускает прыжок (HyperSuperCombination или Hyperspace)"," also starts a jump (HyperSuperCombination or Hyperspace)"))
                +Tr(": клавиша прыжка или её сочетание с модификатором не годится. Назначьте ему клавишу, которую не использует ни один прыжок.",
                    ": a jump key, also with a modifier added, does not do. Bind it to a key that no jump action uses."),
            _=>binds,
        };
    }
}
