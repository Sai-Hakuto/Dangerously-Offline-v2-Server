using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using static DangerouslyOffline.Core.TerminalLanguage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The terminal's "Гард" tab (guard probe, TEST server only; GUARD-PROBE.md, TERMINAL-API.md section 14): <c>GET /edo/v1/guard</c> (what the server knows:
/// the runtime's last report and the last request) and <c>POST /edo/v1/guard/request</c> {verb, arg} (the buttons). Both answer 404 <c>not_found</c> unless
/// the server setting EDO_GUARD_PROBE=1 is on, so the live server shows no tab.
/// <para>A request runs the chat command's own function (<see cref="NativeGuardProbeServices.Command"/> with the words "/guard" would get), so the terminal
/// and the chat create identical intents {seq, verb, arg}; only the buttons on <see cref="GuardButtons"/> are accepted. The intent lives in memory: nothing
/// is written to the state (no idempotency record; a repeated ON is refused by the runtime as already-on).</para>
/// </summary>
public sealed partial class TerminalApi
{
    /// <summary>The orders the tab offers (guard phase 2: "/guard order &lt;name&gt;"). The service decides what it does with them: before phase 2 it answers
    /// "not in this build" and stages nothing.</summary>
    internal static readonly string[] GuardOrders=["focus","aggressive","defensive","holdfire","follow","stay"];

    /// <summary>The allow-list: (verb, arg) of a button, as the chat command's words; null for anything else.</summary>
    internal static string[]? GuardButtons(string verb,string arg)=>(verb,arg) switch
    {
        ("on","")=>["on"],
        ("on","dry")=>["on","dry"],
        ("off","")=>["off"],
        ("order",var order) when GuardOrders.Contains(order)=>["order",order],
        _=>null,
    };

    private static bool GuardServed(ITerminalSource source)=>source.Guard is {Enabled:true};
    private static GameLinkReply GuardNotFound()=>Error(404,"not_found",Tr("Не найдено.","Not found."));

    /// <summary>401 when the session's commander is unavailable (as every other read); null when it is there.</summary>
    private static async Task<GameLinkReply?> GuardCommanderAsync(string accountId,ITerminalSource source)
    {
        var present=await source.ReadAsync(state=>state.Accounts.TryGetValue(accountId,out var account)&&!account.Disabled&&account.NativeSave is not null).ConfigureAwait(false);
        return present?null:Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));
    }

    private async Task<GameLinkReply> GuardReadAsync(string accountId,ITerminalSource source)
    {
        if(!GuardServed(source))return GuardNotFound();
        if(await GuardCommanderAsync(accountId,source).ConfigureAwait(false) is {} refused)return refused;
        return Reply(GuardEnvelope(accountId,GuardJson(source.Guard!.View())));
    }

    private async Task<GameLinkReply> GuardActionAsync(string accountId,JsonObject input,ITerminalSource source)
    {
        var verb=Text(input,"verb")??"";var arg=Text(input,"arg")??"";
        if(GuardButtons(verb,arg) is not {} words)
            return Error(400,"guard_invalid",Tr("Такой команды у гарда нет.","The guard has no such command."),new JsonObject{["verb"]=GuardProtocol.Word(verb),["arg"]=GuardProtocol.Word(arg)});
        if(await GuardCommanderAsync(accountId,source).ConfigureAwait(false) is {} refused)return refused;
        var (outcome,body,view,committed)=await source.GuardAsync(guard=>
        {
            var before=guard.View().Request?.Seq??0;
            guard.Discard();   // a dispatch that failed after staging leaves its intent staged until the next data call: never publish it here
            var (_,text,result)=guard.Command(words);
            guard.Commit();
            var after=guard.View();
            return (result,text,after,after.Request is {} request&&request.Seq!=before);
        }).ConfigureAwait(false);
        var json=GuardJson(view);
        if(!committed)
        {
            // The service refused (before phase 2: an order is "not in this build"). Its own words are the answer; a known outcome is translated.
            var message=outcome switch
            {
                "later"=>Tr("Этой команды в этой сборке ещё нет: работают включение, проверка, выключение и статус.",body),
                "off"=>Tr("Гард недоступен на этом сервере.",body),
                _=>body,
            };
            return Error(409,"guard_refused",message,new JsonObject{["outcome"]=outcome,["guard"]=json});
        }
        var request=view.Request!.Value;
        var text=Tr("Запрос #","Request #")+request.Seq.ToString(CultureInfo.InvariantCulture)+Tr(" отправлен: "," sent: ")+GuardLabel(request.Verb,request.Arg)+". "
            +(view.Polling?Tr("Игра подхватит его за секунду.","The game picks it up within a second.")
                :Tr("Игра сейчас не опрашивает сервер: запрос выполнится, только если опрос начнётся в течение 30 с.","The game is not polling now: the request runs only if it polls within 30 s."));
        return Reply(GuardEnvelope(accountId,new JsonObject
        {
            ["outcome"]=outcome,["request"]=new JsonObject{["seq"]=request.Seq,["verb"]=request.Verb,["arg"]=request.Arg},["text"]=text,["guard"]=json,
        }));
    }

    /// <summary>
    /// <c>POST /edo/v1/guard/rules</c> {autoDefend, autoDefendDelayMs, stationRadiusKm, abortOnInput, arrivalDefault, requireModules}: the player's AI-mode
    /// rules (owner decisions 4-6). Every member is required with its type and range (<see cref="GuardRulesFrom"/>); stored in AccountState.GuardRules in one
    /// store transaction, then the memory copy the runtime's poll serves is replaced. No idempotency record (saving the same rules twice is harmless).
    /// </summary>
    private async Task<GameLinkReply> GuardRulesActionAsync(string accountId,JsonObject input,ITerminalSource source)
    {
        if(GuardRulesFrom(input) is not {} rules)
            return Error(400,"guard_rules_invalid",Tr("Правила гарда заданы неверно: нужны все поля в допустимых пределах.","The guard rules are invalid: every field is required within its range."),
                new JsonObject{["delayMs"]=GuardRules.MinimumDelayMs+".."+GuardRules.MaximumDelayMs,["stationRadiusKm"]="0.."+GuardRules.MaximumRadiusKm,
                    ["arrivalDefault"]=GuardRules.HandBack+"|"+GuardRules.Defensive});
        var guard=source.Guard!;
        var saved=await source.UpdateAsync(state=>
        {
            if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled||account.NativeSave is null)return false;
            // The memory copy is set inside the serialized transaction, so two overlapping saves leave the store and the poll on the same rules.
            // "landIfPossible" is optional (the Navigator tab owns it): a body without it keeps the stored value.
            var saved=input["landIfPossible"] is JsonValue land&&land.TryGetValue<bool>(out var flag)?rules with{LandIfPossible=flag}
                :rules with{LandIfPossible=account.GuardRules?.LandIfPossible??GuardRules.Default.LandIfPossible};
            saved=UnknownMembers.Carry(account.GuardRules,saved);
            account.GuardRules=saved;guard.Rules=saved;return true;
        }).ConfigureAwait(false);
        if(!saved)return Error(401,"unauthorized",Tr("Командир недоступен.","Commander unavailable."));
        return Reply(GuardEnvelope(accountId,new JsonObject
        {
            ["outcome"]="saved",["text"]=Tr("Правила сохранены: игра получит их при следующем опросе.","Rules saved: the game gets them at its next poll."),
            ["guard"]=GuardJson(source.Guard.View()),
        }));
    }

    /// <summary>The rules of a request body, or null when a member is missing, has the wrong type or is out of range (no clamping: the tab sends valid values).</summary>
    internal static GuardRules? GuardRulesFrom(JsonObject input)
    {
        bool? Flag(string name)=>input[name] is JsonValue value&&value.TryGetValue<bool>(out var flag)?flag:null;
        int? Number(string name)=>input[name] is JsonValue value&&value.TryGetValue<int>(out var number)?number:null;
        if(Flag("autoDefend") is not {} auto||Number("autoDefendDelayMs") is not {} delay||Number("stationRadiusKm") is not {} radius||Flag("abortOnInput") is not {} abort
            ||Text(input,"arrivalDefault") is not {} arrival||Flag("requireModules") is not {} modules)return null;
        if(delay is < GuardRules.MinimumDelayMs or > GuardRules.MaximumDelayMs||radius is < 0 or > GuardRules.MaximumRadiusKm||arrival is not (GuardRules.HandBack or GuardRules.Defensive))return null;
        return new GuardRules{AutoDefend=auto,AutoDefendDelayMs=delay,StationRadiusKm=radius,AbortOnInput=abort,ArrivalDefault=arrival,RequireModules=modules};
    }

    private static JsonObject GuardRulesJson(GuardRules rules)=>new()
    {
        ["autoDefend"]=rules.AutoDefend,["autoDefendDelayMs"]=rules.AutoDefendDelayMs,["stationRadiusKm"]=rules.StationRadiusKm,["abortOnInput"]=rules.AbortOnInput,
        ["arrivalDefault"]=rules.ArrivalDefault,["requireModules"]=rules.RequireModules,["landIfPossible"]=rules.LandIfPossible,
        ["limits"]=new JsonObject{["delayMinMs"]=GuardRules.MinimumDelayMs,["delayMaxMs"]=GuardRules.MaximumDelayMs,["radiusMaxKm"]=GuardRules.MaximumRadiusKm},
    };

    private JsonObject GuardEnvelope(string accountId,JsonObject data)=>new()
    {
        ["api"]=TerminalEventBus.Api,["asOf"]=new JsonObject{["utc"]=TerminalViews.Utc(clock()),["seq"]=bus?.Position(accountId)??"e0:0"},["data"]=data,
    };

    private static JsonObject GuardJson(NativeGuardProbeServices.GuardView view)=>new()
    {
        ["enabled"]=true,["polling"]=view.Polling,
        ["runtime"]=view.Report is {} report?new JsonObject
        {
            ["state"]=report.State,["stateLabel"]=GuardStateLabel(report.State),["reason"]=report.Reason,["appliedSeq"]=Math.Max(0,report.AppliedSeq),["pollAgeMs"]=report.AgeMs,
        }:null,
        ["request"]=view.Request is {} request?new JsonObject
        {
            ["seq"]=request.Seq,["verb"]=request.Verb,["arg"]=request.Arg,["label"]=GuardLabel(request.Verb,request.Arg),["ageMs"]=request.AgeMs,
        }:null,
        ["orders"]=new JsonArray(GuardOrders.Select(order=>(JsonNode)JsonValue.Create(order)).ToArray()),
        ["rules"]=GuardRulesJson(view.Rules),
        ["note"]=view.Report is null
            ?Tr("Игра ещё не опрашивала сервер: нужен тестовый клиент с гардом (EDO_GUARD_PROBE в профиле).","The game has not polled yet: it needs the test client with the guard (EDO_GUARD_PROBE in the profile).")
            :view.Polling?"":Tr("Игра давно не опрашивала сервер: клиент гарда не запущен или игра в меню.","The game has not polled for a while: the guard client is not running or the game is in the menu."),
    };

    /// <summary>The runtime's state word (NativeGuardMachine states, reduced by GuardProtocol.Word) for the tab; an unknown word stays as sent.</summary>
    internal static string GuardStateLabel(string state)=>state switch
    {
        "on"=>Tr("Включён","On"),"off"=>Tr("Выключен","Off"),"faulted"=>Tr("Сбой","Faulted"),"disarmed"=>Tr("Не готов","Disarmed"),_=>state,
    };
    internal static string GuardLabel(string verb,string arg)=>(verb,arg) switch
    {
        ("on","")=>Tr("включить","on"),("on","dry")=>Tr("проверка (dry)","on dry"),("off","")=>Tr("выключить","off"),
        ("order","focus")=>Tr("приказ: атаковать мою цель","order: focus"),("order","aggressive")=>Tr("приказ: агрессивно","order: aggressive"),
        ("order","defensive")=>Tr("приказ: оборона","order: defensive"),("order","holdfire")=>Tr("приказ: не стрелять","order: hold fire"),
        ("order","follow")=>Tr("приказ: следовать","order: follow"),("order","stay")=>Tr("приказ: стоять","order: stay"),
        _=>arg.Length>0?verb+" "+arg:verb,
    };
}
