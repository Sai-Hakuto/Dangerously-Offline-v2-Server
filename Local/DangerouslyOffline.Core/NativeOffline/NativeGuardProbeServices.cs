using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Guard probe, server side (spec design notes 3, 4.5; phase 1). TEST server only: the setting
/// <see cref="NativeGuardProbe.Variable"/>=1 enables it; without it (the live server) the poll route answers 404 and "/guard" answers "not
/// available", so a client carrying the switch never arms (gate 5).
/// <para>"/guard on [dry]" and "/guard off" store one intent {seq, verb, arg} for this session's commander (memory only, never in state.json); the
/// game runtime polls <see cref="GuardProtocol.Route"/> every 500 ms through the launcher's data bridge, runs each new seq once and reports its
/// state and reason with the next poll; "/guard status" mails that report. Phase 2: "/guard order &lt;name&gt;" stores {verb "order", arg name}
/// for the names of <see cref="GuardProtocol.Orders"/> only (the runtime refuses it unless the guard is On). Goto (phase 3) is not in this build.</para>
/// <para>The route is answered by <see cref="OfflineGameData"/> before its call gate and store transaction (a poll is not a game data call: no
/// commit, no data.authority row); the chat command runs inside the dispatch, so its intent is staged and published only after the commit
/// (<see cref="Commit"/>) or dropped (<see cref="Discard"/>). One lock guards the two sides.</para>
/// </summary>
internal sealed class NativeGuardProbeServices(bool enabled,Func<long> clockMilliseconds)
{
    internal const string Subject="Guard probe";
    internal const string Usage="Usage: /guard on | /guard on dry | /guard off | /guard status | /guard order <follow|focus|aggressive|defensive|holdfire|stay> (TEST server only; the probe client must be running).";
    internal const string UsageRussian="Команды: /guard on | /guard on dry | /guard off | /guard status | /guard order <follow|focus|aggressive|defensive|holdfire|stay> (только тестовый сервер; нужен клиент с зондом).";
    /// <summary>The order names in the whitelist order of <see cref="GuardProtocol.Orders"/>.</summary>
    internal static string OrderNames=>string.Join(", ",GuardProtocol.Orders.Keys);
    /// <summary>The order list. The mail follows the game's language (<see cref="NativeGameLanguage"/>): Russian for a Russian game, English otherwise
    /// (owner 2026-11-13: the English game font has no Cyrillic glyphs).</summary>
    internal static string OrderUsage(bool russian)=>russian
        ?"Приказы: /guard order <имя>, где имя: "+OrderNames+". focus = атаковать вашу текущую цель. Приказ выполняется только при включённой охране (/guard on)."
        :"Orders: /guard order <name>, where name is one of: "+OrderNames+". focus = attack your current target. An order runs only while the guard is on (/guard on).";
    /// <summary>Polls older than this mean the runtime is not polling (no probe client, or the game is closed).</summary>
    internal const long PollQuietMilliseconds=5_000;
    private readonly object gate=new();
    private long sequence;
    private (long Seq,string Verb,string Arg,long At)? current,staged;
    /// <summary>The navigator's defensive arrival (<see cref="HandOffDefensive"/>): the seq of its "on" intent; the "order defensive" follows once the runtime
    /// reports On for that seq. 0 = none pending.</summary>
    private long handOffOnSeq;
    private (string State,string Reason,long Seq,long At)? report;

    /// <summary>The server setting (read once at start by OfflineGameData). Settable for tests.</summary>
    internal bool Enabled{get;set;}=enabled;
    private GuardRules rules=GuardRules.Default;
    /// <summary>This session's commander's AI-mode rules (AccountState.GuardRules, defaults when none are stored): a memory copy, so the poll stays
    /// outside the store. OfflineGameData loads it at start; the terminal's rules action sets it after its transaction committed.</summary>
    internal GuardRules Rules{get{lock(gate)return rules;}set{lock(gate)rules=(value??GuardRules.Default).Normalized();}}
    internal static bool EnabledFromValue(string? value)=>(value??"").Trim()=="1";

    /// <summary>GET <see cref="GuardProtocol.Route"/>: 404 unless enabled; else the current intent (seq 0 = none) and the stored report.</summary>
    internal NativeDataReply Answer(string method,IReadOnlyDictionary<string,string> fields)
    {
        if(!Enabled)return NativeDataReply.Json(new{error="Not found."},404);
        if(method!="GET")return NativeDataReply.Json(new{error="Unsupported guard probe method."},405);
        var now=clockMilliseconds();
        var state=GuardProtocol.Word(fields.GetValueOrDefault("state"));var reason=GuardProtocol.Word(fields.GetValueOrDefault("reason"));
        var seen=long.TryParse(fields.GetValueOrDefault("seq"),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var parsed)?parsed:-1;
        lock(gate)
        {
            var changed=report is not {} old||old.State!=state||old.Reason!=reason||old.Seq!=seen;
            report=(state,reason,seen,now);
            // The navigator's hand-off: the runtime applied the "on" (its report carries that seq): On -> the Defensive order follows; anything else drops it.
            if(handOffOnSeq!=0&&seen>=handOffOnSeq)
            {
                var on=state=="on";
                if(on&&current is {} last&&last.Seq==handOffOnSeq)Publish(GuardProtocol.OrderVerb,GuardProtocol.AutoOrder,now);
                OfflineDiagnostics.Current?.Write(on?"info":"warning","guard.probe","guard.handoff",on?"Navigator hand-off: guard on, Defensive ordered.":"Navigator hand-off: the guard did not turn on.",
                    new Dictionary<string,string?>{["state"]=state,["reason"]=reason,["seq"]=seen.ToString(CultureInfo.InvariantCulture)});
                handOffOnSeq=0;
            }
            if(changed)OfflineDiagnostics.Current?.Write("info","guard.probe","guard.report","Guard probe runtime state.",
                new Dictionary<string,string?>{["state"]=state,["reason"]=reason,["seq"]=seen.ToString(CultureInfo.InvariantCulture)});
            // The rules ride on every answer (the runtime keeps the last ones it got; GuardRules.Parse).
            return current is {} intent
                ?NativeDataReply.Json(new{schema=GuardProtocol.Schema,seq=intent.Seq,verb=intent.Verb,arg=intent.Arg,ageMs=Math.Max(0,now-intent.At),rules=rules.Wire()})
                :NativeDataReply.Json(new{schema=GuardProtocol.Schema,seq=0L,verb="",arg="",ageMs=0L,rules=rules.Wire()});
        }
    }

    /// <summary>"/guard ..." (words after "guard"): returns the mail (subject, body, outcome) in English, or in Russian for a Russian game
    /// (<paramref name="russian"/>, <see cref="NativeGameLanguage.Russian"/>). ON/OFF are staged until the dispatch commits.</summary>
    internal (string Subject,string Body,string Outcome) Command(string[] words,bool russian=false)
    {
        string L(string ru,string en)=>russian?ru:en;
        if(!Enabled)return (Subject,NotAvailable(russian),"off");
        switch(words)
        {
            case ["on"]:return Stage("on","",russian);
            case ["on","dry"]:return Stage("on","dry",russian);
            case ["off"]:return Stage("off","",russian);
            case ["status"]:return (Subject,Status(russian),"status");
            case ["order",var name] when GuardProtocol.Orders.ContainsKey(name):return Stage(GuardProtocol.OrderVerb,name,russian);
            case ["order",var name]:return (Subject,L("Неизвестный приказ «"+GuardProtocol.Word(name)+"». ","Unknown order \""+GuardProtocol.Word(name)+"\". ")+OrderUsage(russian),"usage");
            case ["order",..]:return (Subject,OrderUsage(russian),"usage");
            case ["goto",..]:return (Subject,L("/guard goto в этой сборке нет (фаза 2: on, on dry, off, status, order).","/guard goto is not in this build (phase 2: on, on dry, off, status, order)."),"later");
            default:return (Subject,russian?UsageRussian:Usage,"usage");
        }
    }
    /// <summary>The answer of a server without the guard probe (also NativeChatCommands' answer when no guard service exists).</summary>
    internal static string NotAvailable(bool russian)=>russian?"Зонд охраны на этом сервере недоступен.":"The guard probe is not available on this server.";

    private (string,string,string) Stage(string verb,string arg,bool russian)
    {
        string L(string ru,string en)=>russian?ru:en;
        lock(gate)
        {
            var seq=sequence+1;
            staged=(seq,verb,arg,0);
            var polled=report is {} last&&clockMilliseconds()-last.At<=PollQuietMilliseconds;
            // An order runs only while the runtime is On: say so at once when the last report is not On (the runtime refuses it with "not-on").
            var notOn=verb==GuardProtocol.OrderVerb&&polled&&report is {} seen&&seen.State!="on"
                ?L(" Охрана сейчас не включена ("+seen.State+"): игра откажет в приказе; сначала /guard on."," The guard is not on now ("+seen.State+"): the game will refuse the order; use /guard on first."):"";
            return (Subject,"guard: "+L("запрос","requested")+" #"+seq.ToString(CultureInfo.InvariantCulture)+" "+verb+(arg.Length>0?" "+arg:"")+"."
                +(polled?L(" Игра примет его в течение секунды; результат покажет /guard status."," The game picks it up within a second; /guard status shows the result.")
                    :L(" Сейчас ни один клиент с зондом не опрашивает сервер: запрос выполнится, только если игра опросит его в течение 30 с.",
                        " No probe client is polling now: it runs only if the game polls within 30 s."))+notOn,"requested");
        }
    }

    private string Status(bool russian)
    {
        string L(string ru,string en)=>russian?ru:en;
        lock(gate)
        {
            var now=clockMilliseconds();
            var lines=new List<string>();
            if(report is {} last)
                lines.Add(L("Клиент: ","Runtime: ")+last.State+(last.Reason.Length>0?" ("+last.Reason+")":"")+L(", последний опрос "+Seconds(now-last.At)+" назад, выполнен запрос #",
                    ", last poll "+Seconds(now-last.At)+" ago, applied request #")+Math.Max(0,last.Seq).ToString(CultureInfo.InvariantCulture)+".");
            else lines.Add(L("Клиент: опросов ещё не было (клиент с зондом не запущен или его переключатель выключен).",
                "Runtime: no poll yet (the probe client is not running, or its switch is off)."));
            lines.Add(current is {} intent?L("Последний запрос: #","Last request: #")+intent.Seq.ToString(CultureInfo.InvariantCulture)+" "+intent.Verb+(intent.Arg.Length>0?" "+intent.Arg:"")
                +", "+Seconds(now-intent.At)+L(" назад."," ago."):L("Запросов ещё не было.","No request yet."));
            return string.Join("\n",lines);
        }
    }

    /// <summary>What the server knows now, for the terminal's Гард tab (GET /edo/v1/guard): the runtime's last report and the last committed
    /// request, each with its age in milliseconds; Polling as in the request mail (a poll within <see cref="PollQuietMilliseconds"/>).</summary>
    internal sealed record GuardView((string State,string Reason,long AppliedSeq,long AgeMs)? Report,(long Seq,string Verb,string Arg,long AgeMs)? Request,bool Polling,
        GuardRules Rules);
    internal GuardView View()
    {
        lock(gate)
        {
            var now=clockMilliseconds();
            var runtime=report is {} last?(last.State,last.Reason,last.Seq,Math.Max(0,now-last.At)):((string,string,long,long)?)null;
            var request=current is {} intent?(intent.Seq,intent.Verb,intent.Arg,Math.Max(0,now-intent.At)):((long,string,string,long)?)null;
            return new(runtime,request,runtime is {} r&&r.Item4<=PollQuietMilliseconds,rules);
        }
    }

    /// <summary>
    /// The navigator's defensive arrival (spec 4.4, owner decision 4): "on" now, then "order defensive" once the runtime reports On for it (<see cref="Answer"/>).
    /// Published directly under this service's lock (the caller is the navigator's poll, outside the session's call gate, so nothing is staged). Returns null
    /// when queued, else the refusal word (no guard on this server, or the runtime is not polling).
    /// </summary>
    internal string? HandOffDefensive()
    {
        if(!Enabled)return "no-guard";
        lock(gate)
        {
            var now=clockMilliseconds();
            if(report is not {} last||now-last.At>PollQuietMilliseconds)return "guard-not-polling";
            handOffOnSeq=Publish("on","",now);
            return null;
        }
    }

    /// <summary>A new current intent (inside the lock): the next seq, never one a staged chat command already announced.</summary>
    private long Publish(string verb,string arg,long now)
    {
        var seq=Math.Max(sequence,staged?.Seq??0)+1;
        sequence=seq;current=(seq,verb,arg,now);
        OfflineDiagnostics.Current?.Write("info","guard.probe","guard.intent","Guard probe intent stored.",
            new Dictionary<string,string?>{["seq"]=seq.ToString(CultureInfo.InvariantCulture),["verb"]=verb,["arg"]=arg,["by"]="navigator"});
        return seq;
    }

    /// <summary>After the dispatch committed: the staged intent becomes the one the route serves (a seq the navigator's hand-off published meanwhile is
    /// never reused).</summary>
    internal void Commit()
    {
        lock(gate)
        {
            if(staged is not {} value)return;
            var seq=Math.Max(value.Seq,sequence+1);
            staged=null;sequence=seq;current=(seq,value.Verb,value.Arg,clockMilliseconds());
            OfflineDiagnostics.Current?.Write("info","guard.probe","guard.intent","Guard probe intent stored.",
                new Dictionary<string,string?>{["seq"]=seq.ToString(CultureInfo.InvariantCulture),["verb"]=value.Verb,["arg"]=value.Arg});
        }
    }
    /// <summary>Before every data call (and when a dispatch failed): drops what was staged.</summary>
    internal void Discard(){lock(gate)staged=null;}

    private static string Seconds(long milliseconds)=>(Math.Max(0,milliseconds)/1000.0).ToString("0.0",CultureInfo.InvariantCulture)+" s";
}
