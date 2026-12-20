using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Autopilot probe, server side (EDO-autopilot-scratch/REPORT.md; client <see cref="NativeAutopilotProbe"/>). TEST server only: the setting
/// <see cref="NativeAutopilotProbe.Variable"/>=1 enables it; without it (the live server) the poll route answers 404 and "/autopilot" answers "not
/// available", so a client carrying the switch never arms.
/// <para>"/autopilot target &lt;name|body id&gt;" stores the destination the game must have locked (memory only); "/autopilot fly" (dry: checks and
/// rows only), "/autopilot fly live" (SetTutorialCruise on the commander's own ship) and "/autopilot stop" store one intent {seq, verb, arg}.
/// Like the guard probe, chat intents are staged and published only after the dispatch commits (<see cref="Commit"/>) or dropped
/// (<see cref="Discard"/>); STOP is the exception: published at once, it must never wait for anything.</para>
/// </summary>
internal sealed class NativeAutopilotProbeServices(bool enabled,Func<long> clockMilliseconds,long? bootId=null)
{
    /// <summary>This server process's id (start time in Unix ms unless given): served with every answer so a client sees a restart even when the
    /// new seq equals the old one.</summary>
    internal long Boot{get;}=bootId is >0?bootId.Value:Math.Max(1,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    internal const string Subject="Autopilot probe";
    internal const string Usage="Usage: /autopilot target <destination name | body id> | /autopilot fly (dry run) | /autopilot fly live | /autopilot stop | /autopilot status (TEST server only; in supercruise, with that destination locked in the game).";
    internal const string UsageRussian="Команды: /autopilot target <имя цели | id тела> | /autopilot fly (проверка) | /autopilot fly live | /autopilot stop | /autopilot status (только тестовый сервер; в суперкруизе, цель выбрана в игре).";
    internal const long PollQuietMilliseconds=5_000;
    private readonly object gate=new();
    private long sequence;
    private string target="";
    private (long Seq,string Verb,string Arg,long At)? current,staged;
    private (string State,string Reason,long Seq,string Destination,long At)? report;

    internal bool Enabled{get;set;}=enabled;
    internal static bool EnabledFromValue(string? value)=>(value??"").Trim()=="1";
    internal string Target{get{lock(gate)return target;}}

    /// <summary>GET <see cref="NativeAutopilotProbe.Route"/>: 404 unless enabled; else the current intent (seq 0 = none) and the target.</summary>
    internal NativeDataReply Answer(string method,IReadOnlyDictionary<string,string> fields)
    {
        if(!Enabled)return NativeDataReply.Json(new{error="Not found."},404);
        if(method!="GET")return NativeDataReply.Json(new{error="Unsupported autopilot probe method."},405);
        var now=clockMilliseconds();
        var state=GuardProtocol.Word(fields.GetValueOrDefault("state"));var reason=GuardProtocol.Word(fields.GetValueOrDefault("reason"));
        var destination=GuardProtocol.Word(fields.GetValueOrDefault("destination"));
        var seen=long.TryParse(fields.GetValueOrDefault("seq"),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var parsed)?parsed:-1;
        lock(gate)
        {
            var changed=report is not {} old||old.State!=state||old.Reason!=reason||old.Seq!=seen;
            report=(state,reason,seen,destination,now);
            if(changed)OfflineDiagnostics.Current?.Write("info",NativeAutopilotProbe.Component,"autopilot.report","Autopilot probe runtime state.",
                new Dictionary<string,string?>{["state"]=state,["reason"]=reason,["seq"]=seen.ToString(CultureInfo.InvariantCulture)});
            return current is {} intent
                ?NativeDataReply.Json(new{schema=NativeAutopilotProbe.Schema,boot=Boot,seq=intent.Seq,verb=intent.Verb,arg=intent.Arg,target,ageMs=Math.Max(0,now-intent.At)})
                :NativeDataReply.Json(new{schema=NativeAutopilotProbe.Schema,boot=Boot,seq=0L,verb="",arg="",target,ageMs=0L});
        }
    }

    /// <summary>"/autopilot ..." (words after "autopilot", lower-case): the mail (subject, body, outcome).</summary>
    internal (string Subject,string Body,string Outcome) Command(string[] words,bool russian=false)
    {
        string L(string ru,string en)=>russian?ru:en;
        if(!Enabled)return (Subject,NotAvailable(russian),"off");
        switch(words)
        {
            case ["target"]:return (Subject,L("Укажите цель: /autopilot target <имя | id тела>.","Name the destination: /autopilot target <name | body id>."),"usage");
            case ["target",..]:
            {
                var wanted=NativeAutopilotProbe.NormalizeTarget(string.Join(' ',words[1..]));
                lock(gate)target=wanted;
                OfflineDiagnostics.Current?.Write("info",NativeAutopilotProbe.Component,"autopilot.target","Autopilot probe target stored.",new Dictionary<string,string?>{["target"]=wanted});
                return (Subject,L("Цель: «"+wanted+"». Выберите её в игре, войдите в суперкруиз, затем /autopilot fly.",
                    "Target: \""+wanted+"\". Lock it in the game, enter supercruise, then /autopilot fly."),"target");
            }
            case ["fly"]:case ["fly","dry"]:return Stage("fly","dry",russian);
            case ["fly","live"]:return Stage("fly","live",russian);
            case ["stop"]:
                lock(gate)Publish("stop","",clockMilliseconds());
                return (Subject,L("autopilot: стоп отправлен.","autopilot: stop sent."),"requested");
            case ["status"]:return (Subject,Status(russian),"status");
            default:return (Subject,russian?UsageRussian:Usage,"usage");
        }
    }
    internal static string NotAvailable(bool russian)=>russian?"Зонд автопилота на этом сервере недоступен.":"The autopilot probe is not available on this server.";

    private (string,string,string) Stage(string verb,string arg,bool russian)
    {
        string L(string ru,string en)=>russian?ru:en;
        lock(gate)
        {
            if(target.Length==0)return (Subject,L("Сначала цель: /autopilot target <имя | id тела>.","Set the target first: /autopilot target <name | body id>."),"usage");
            var seq=Math.Max(sequence,staged?.Seq??0)+1;
            staged=(seq,verb,arg,0);
            var polled=report is {} last&&clockMilliseconds()-last.At<=PollQuietMilliseconds;
            return (Subject,"autopilot: "+L("запрос","requested")+" #"+seq.ToString(CultureInfo.InvariantCulture)+" "+verb+" "+arg+" -> \""+target+"\"."
                +(polled?L(" Результат покажет /autopilot status."," /autopilot status shows the result.")
                    :L(" Сейчас ни один клиент с зондом не опрашивает сервер."," No probe client is polling now.")),"requested");
        }
    }

    private string Status(bool russian)
    {
        string L(string ru,string en)=>russian?ru:en;
        lock(gate)
        {
            var now=clockMilliseconds();
            var lines=new List<string>{L("Цель: ","Target: ")+(target.Length>0?"\""+target+"\"":"-")};
            lines.Add(report is {} last
                ?L("Клиент: ","Runtime: ")+last.State+(last.Reason.Length>0?" ("+last.Reason+")":"")+L(", цель в игре: ",", game destination: ")+(last.Destination.Length>0?last.Destination:"-")
                    +L(", опрос "+Seconds(now-last.At)+" назад, запрос #",", polled "+Seconds(now-last.At)+" ago, request #")+Math.Max(0,last.Seq).ToString(CultureInfo.InvariantCulture)+"."
                :L("Клиент: опросов ещё не было.","Runtime: no poll yet."));
            lines.Add(current is {} intent?L("Последний запрос: #","Last request: #")+intent.Seq.ToString(CultureInfo.InvariantCulture)+" "+intent.Verb+(intent.Arg.Length>0?" "+intent.Arg:"")
                :L("Запросов ещё не было.","No request yet."));
            return string.Join("\n",lines);
        }
    }

    /// <summary>Inside the lock: a new current intent with the next seq (never one a staged command already announced).</summary>
    private long Publish(string verb,string arg,long now)
    {
        var seq=Math.Max(sequence,staged?.Seq??0)+1;
        sequence=seq;current=(seq,verb,arg,now);
        if(staged is {} pending&&pending.Seq<=seq)staged=null;
        OfflineDiagnostics.Current?.Write("info",NativeAutopilotProbe.Component,"autopilot.intent","Autopilot probe intent stored.",
            new Dictionary<string,string?>{["seq"]=seq.ToString(CultureInfo.InvariantCulture),["verb"]=verb,["arg"]=arg});
        return seq;
    }

    /// <summary>After the dispatch committed: the staged intent becomes the one the route serves.</summary>
    internal void Commit()
    {
        lock(gate)
        {
            if(staged is not {} value)return;
            staged=null;
            var seq=Math.Max(value.Seq,sequence+1);
            sequence=seq;current=(seq,value.Verb,value.Arg,clockMilliseconds());
            OfflineDiagnostics.Current?.Write("info",NativeAutopilotProbe.Component,"autopilot.intent","Autopilot probe intent stored.",
                new Dictionary<string,string?>{["seq"]=seq.ToString(CultureInfo.InvariantCulture),["verb"]=value.Verb,["arg"]=value.Arg});
        }
    }
    internal void Discard(){lock(gate)staged=null;}

    private static string Seconds(long milliseconds)=>(Math.Max(0,milliseconds)/1000.0).ToString("0.0",CultureInfo.InvariantCulture)+" s";
}
