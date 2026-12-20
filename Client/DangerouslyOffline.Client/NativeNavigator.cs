using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Client;

/// <summary>
/// EDO Navigator, phase 1 (spec design notes; owner decisions 2026-11-13): the commander's OWN ship travels to a
/// destination in the CURRENT system by the game's stock modules (Supercruise Assist, Advanced Docking Computer) driven by key macros, each step confirmed
/// by Status.json or the journal. The executor runs in the bootstrapper (outside the game's zero-capability AppContainer, medium integrity, the edo-pilot
/// input path); no native function of the game is called. This file holds the wire protocol with the TEST server and the Status.json / journal parsing
/// (pure, tested without a game). The step machine is <see cref="NavigatorMachine"/>, the binds reader <see cref="NavigatorBinds"/>.
/// <para>Privacy: nothing here keeps or logs a raw Status.json or journal line (they can carry the balance, the commander name and the FID): only the
/// parsed fields named below.</para>
/// </summary>
public static class NavigatorProtocol
{
    /// <summary>The bootstrapper's switch (a TEST launch profile carries it). The server reads the same name (an internal switch on the TEST host) and answers
    /// <see cref="Route"/> only with it; the live server has neither, so the executor stays Disarmed (gate 1, fail closed).</summary>
    public const string Variable="EDO_NAVIGATOR";
    /// <summary>The executor's poll route (GET, query: seq, state, step, reason, binds, status, tseen, tsys, tbody, tname).</summary>
    public const string Route="/2.0/elite/edo/navprobe";
    public const int Schema=1;
    public const int PollMilliseconds=500;
    /// <summary>While running: no successful poll for this long aborts (dead-man switch).</summary>
    public const long DeadManMilliseconds=5_000;
    /// <summary>An intent older than this (server age) is never started.</summary>
    public const long IntentMaxAgeMilliseconds=30_000;
    public const string Go="go",Abort="abort";
    public const string ActionArrive="arrive",ActionLand="land";
    public const string KindStation="station",KindSettlement="settlement",KindBody="body",KindPoint="point";
    /// <summary>A fleet carrier: a server and terminal kind only. The executor's wire never carries it: the server sends a carrier as
    /// <see cref="KindStation"/> with its market id (a carrier drop is a SupercruiseDestinationDrop with its MarketID, its Docked event names the
    /// callsign with the same MarketID), so an executor of any version flies it like a station.</summary>
    public const string KindCarrier="carrier";
    public const string SourceGame="game",SourceList="list";
    /// <summary>The executor's reason when an arrive start finds the ship already beside its target (state arrived, no key pressed).</summary>
    public const string AlreadyNear="already-near";

    public static bool Enabled(string? value)=>(value??"").Trim()=="1";

    /// <summary>A short word for the wire and the logs: [a-z0-9.:_-], at most 48 characters, lower case (anything else becomes '-').</summary>
    public static string Word(string? value)
    {
        if(string.IsNullOrEmpty(value))return "";
        var builder=new StringBuilder(Math.Min(value.Length,48));
        foreach(var c in value)
        {
            if(builder.Length==48)break;
            var lower=char.ToLowerInvariant(c);
            builder.Append(lower is >='a' and <='z' or >='0' and <='9' or '.' or ':' or '_' or '-'?lower:'-');
        }
        return builder.ToString();
    }

    /// <summary>Like <see cref="Word"/> but keeping the case (binds action names): [A-Za-z0-9.:_-], at most 48 characters.</summary>
    public static string Token(string? value)
    {
        if(string.IsNullOrEmpty(value))return "";
        var builder=new StringBuilder(Math.Min(value.Length,48));
        foreach(var c in value)
        {
            if(builder.Length==48)break;
            builder.Append(c is >='a' and <='z' or >='A' and <='Z' or >='0' and <='9' or '.' or ':' or '_' or '-'?c:'-');
        }
        return builder.ToString();
    }

    /// <summary>A place name for the wire: printable characters only, trimmed, at most 64 characters.</summary>
    public static string Name(string? value)
    {
        if(string.IsNullOrWhiteSpace(value))return "";
        var builder=new StringBuilder();
        foreach(var c in value.Trim())
        {
            if(builder.Length==64)break;
            builder.Append(char.IsControl(c)?' ':c);
        }
        return builder.ToString();
    }

    /// <summary>Case- and space-insensitive name equality (Status.json and journal names against the server's catalogue).</summary>
    public static bool SameName(string? a,string? b)
    {
        static string Fold(string? text)=>string.Join(' ',(text??"").Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        var left=Fold(a);return left.Length>0&&left==Fold(b);
    }

    /// <summary>
    /// A station, settlement, carrier or megaship named by the game against a target name: <see cref="SameName"/>; or the same text after a localisation key
    /// prefix ("$EXT_PANEL_ColonisationShip; Halden Horizon" = "Halden Horizon", in case a build writes a localised form on one side only); or the same
    /// fleet-carrier callsign as the last word (a carrier's Docked and docking events name the callsign alone, "NTI-1BM"; the drop, the nav panel and the
    /// server's catalogue "NAME CALLSIGN"; the form of a carrier's Status.json Destination is not proven, so both match).
    /// </summary>
    public static bool SamePlace(string? a,string? b)
    {
        if(SameName(a,b))return true;
        if(SameName(Plain(a),Plain(b)))return true;
        return Callsign(a) is {} left&&Callsign(b) is {} right&&string.Equals(left,right,StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The text after a leading "$KEY;" localisation key ("" when nothing follows it); any other text as it is.</summary>
    public static string Plain(string? text)
    {
        var value=(text??"").Trim();
        if(value.Length<2||value[0]!='$')return value;
        var end=value.IndexOf(';');
        return end<0?value:value[(end+1)..].Trim();
    }

    /// <summary>The fleet-carrier callsign that ends <paramref name="text"/> (a last word of 3 letters or digits, '-', 3 letters or digits), else null.</summary>
    public static string? Callsign(string? text)
    {
        var words=(text??"").Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        if(words.Length==0)return null;
        var last=words[^1];
        if(last.Length!=7||last[3]!='-')return null;
        for(var i=0;i<7;i++)if(i!=3&&!char.IsAsciiLetterOrDigit(last[i]))return null;
        return last;
    }

    /// <summary>One poll answer: the current intent (seq 0 = none). Null when it is not a schema-1 answer.</summary>
    public static NavigatorIntent? ParseIntent(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json);
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("schema",out var schema)||!schema.TryGetInt32(out var value)||value!=Schema)return null;
            if(!root.TryGetProperty("seq",out var seqElement)||!seqElement.TryGetInt64(out var seq)||seq<0)return null;
            var verb=Text(root,"verb")??"";
            var age=root.TryGetProperty("ageMs",out var ageElement)&&ageElement.TryGetInt64(out var ageValue)?ageValue:0;
            var dry=root.TryGetProperty("dry",out var dryElement)&&dryElement.ValueKind==JsonValueKind.True;
            NavigatorTarget? target=null;string action=ActionArrive,arrival="handBack",source=SourceGame;
            if(root.TryGetProperty("plan",out var plan)&&plan.ValueKind==JsonValueKind.Object)
            {
                action=Text(plan,"action")==ActionLand?ActionLand:ActionArrive;
                arrival=Text(plan,"arrival")=="defensive"?"defensive":"handBack";
                source=Text(plan,"source")==SourceList?SourceList:SourceGame;
                if(plan.TryGetProperty("target",out var t)&&t.ValueKind==JsonValueKind.Object&&Text(t,"name") is {Length:>0} name&&Text(t,"kind") is {} kind
                    &&kind is KindStation or KindSettlement or KindBody or KindPoint)
                    target=new(kind,Name(name),Number(t,"system"),Number(t,"marketId"),t.TryGetProperty("bodyId",out var b)&&b.ValueKind==JsonValueKind.Number&&b.TryGetUInt32(out var body)?body:null,
                        t.TryGetProperty("travelLs",out var travel)&&travel.ValueKind==JsonValueKind.Number&&travel.TryGetDouble(out var ls)&&double.IsFinite(ls)&&ls>=0?ls:null);
            }
            if(verb==Go&&target is null)return null;
            return new(seq,verb is Go or Abort?verb:"",age,dry,action,arrival,source,target);
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){return null;}
    }

    private static string? Text(JsonElement element,string member)=>element.TryGetProperty(member,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
    /// <summary>A number sent as a JSON number or a decimal string (ids above 2^53 travel as strings).</summary>
    private static ulong Number(JsonElement element,string member)
    {
        if(!element.TryGetProperty(member,out var value))return 0;
        if(value.ValueKind==JsonValueKind.Number&&value.TryGetUInt64(out var number))return number;
        return value.ValueKind==JsonValueKind.String&&ulong.TryParse(value.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:0;
    }

    /// <summary>The poll's query fields: the executor's report plus the game target from Status.json (only parsed fields).</summary>
    public static Dictionary<string,string> PollFields(NavigatorReport report,NavigatorStatus status,bool destinationSeen)
    {
        var fields=new Dictionary<string,string>
        {
            ["seq"]=report.Seq.ToString(CultureInfo.InvariantCulture),["state"]=Word(report.State),["step"]=Word(report.Step),["reason"]=Word(report.Reason),
            ["binds"]=Token(report.Binds),["status"]=status.Fresh?"fresh":status.Read?"stale":"missing",["tseen"]=destinationSeen?"1":"0",
            ["docked"]=status.Fresh&&(status.Flags&NavigatorStatus.Docked)!=0?"1":"0",
        };
        if(status.Destination is {} target)
        {
            fields["tsys"]=target.System.ToString(CultureInfo.InvariantCulture);
            fields["tbody"]=target.Body.ToString(CultureInfo.InvariantCulture);
            fields["tname"]=Name(target.Name);
        }
        return fields;
    }
}

/// <summary>A target of the server's plan: kind (station | settlement | body | point), its name, system address, market id (stations and settlements),
/// body id (bodies) and <paramref name="TravelLs"/>: the server's upper bound of the supercruise distance in light seconds (the target's distance from the
/// arrival star plus the start's, or the farthest known place when the start is not known; null = unknown). It sizes the travel watchdog
/// (<see cref="NavigatorMachine.TravelCapMs"/>).</summary>
public sealed record NavigatorTarget(string Kind,string Name,ulong System,ulong MarketId,uint? BodyId,double? TravelLs=null);

/// <summary>The server's current intent. Verb "go" (with a plan) or "abort"; "" = none. Action arrive | land; arrival handBack | defensive (the server
/// switches the guard on after the "arrived" report; the executor only reports); source game (the target the player set in the game) | list.</summary>
public sealed record NavigatorIntent(long Seq,string Verb,long AgeMs,bool Dry,string Action,string Arrival,string Source,NavigatorTarget? Target);

/// <summary>What the executor reports with every poll.</summary>
public sealed record NavigatorReport(long Seq,string State,string Step,string Reason,string Binds);

/// <summary>Status.json Destination (journal manual: System = system address, Body = body id, Name). Build 334925 writes it (owner run 2026-11-16: the
/// colonisation megaship as {System 672028829081, Body 0, Name "$EXT_PANEL_ColonisationShip; Halden Horizon"}, no Name_Localised).</summary>
public sealed record NavigatorDestination(ulong System,int Body,string Name);

/// <summary>
/// One Status.json read as the navigator needs it. <see cref="Read"/>: the file was parsed at least once; <see cref="Fresh"/>: the last successful read is
/// recent (<see cref="StaleMilliseconds"/>). <see cref="HasDestinationKey"/> tells "no target set" (key absent) from "this build never writes it" only
/// together with <see cref="NavigatorMachine"/>'s session memory (a Destination seen once in this session proves the build writes it).
/// </summary>
public sealed record NavigatorStatus(bool Read,bool Fresh,long Flags,long Flags2,int GuiFocus,NavigatorDestination? Destination)
{
    public const long StaleMilliseconds=3_000;
    public static NavigatorStatus Missing { get; }=new(false,false,0,0,0,null);
    // Flags (journal manual; the same values as GuardProtocol).
    public const long Docked=0x1,Landed=0x2,Supercruise=0x10,FsdMassLocked=0x10000,FsdCharging=0x20000,FsdCooldown=0x40000,IsInDanger=0x400000,BeingInterdicted=0x800000,
        InMainShip=0x1000000,InFighter=0x2000000,InSrv=0x4000000,FsdJump=0x40000000;
    public const long OnFoot=0x1,InTaxi=0x2,InMulticrew=0x4,TelepresenceMulticrew=0x20000,PhysicalMulticrew=0x40000;
    /// <summary>Flags2 bit 19 "FSD hyperdrive charging" (journal manual; EXTERNAL, absent in older builds): a HYPERSPACE charge, never a supercruise one.</summary>
    public const long FsdHyperdriveCharging=0x80000;
    public bool Has(long flag)=>(Flags&flag)!=0;

    /// <summary>Parses one Status.json text; null when it is not an object with a numeric Flags (a half-written file: keep the previous read).</summary>
    public static NavigatorStatus? Parse(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json);
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("Flags",out var flags)||!flags.TryGetInt64(out var value))return null;
            long second=0;
            if(root.TryGetProperty("Flags2",out var flags2)&&!flags2.TryGetInt64(out second))return null;
            var focus=root.TryGetProperty("GuiFocus",out var focusElement)&&focusElement.TryGetInt32(out var focusValue)?focusValue:0;
            NavigatorDestination? destination=null;
            if(root.TryGetProperty("Destination",out var d)&&d.ValueKind==JsonValueKind.Object)
            {
                var system=d.TryGetProperty("System",out var s)&&s.TryGetUInt64(out var address)?address:0;
                var body=d.TryGetProperty("Body",out var b)&&b.TryGetInt32(out var bodyId)?bodyId:-1;
                // Name_Localised (a localised signal or settlement name) is preferred when present: it is what the server's catalogue names.
                var name=d.TryGetProperty("Name_Localised",out var localised)&&localised.ValueKind==JsonValueKind.String&&localised.GetString() is {Length:>0} l?l
                    :d.TryGetProperty("Name",out var n)&&n.ValueKind==JsonValueKind.String?n.GetString()??"":"";
                if(system!=0||name.Length>0)destination=new(system,body,NavigatorProtocol.Name(name));
            }
            return new(true,true,value,second,focus,destination);
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){return null;}
    }

    /// <summary>Why the commander is not flying his own ship now (the navigator refuses or aborts), or null.</summary>
    public string? NotFlying()
    {
        if((Flags2&OnFoot)!=0)return "on-foot";
        if((Flags2&InTaxi)!=0)return "taxi";
        if((Flags2&(InMulticrew|TelepresenceMulticrew|PhysicalMulticrew))!=0)return "multicrew";
        if(Has(InFighter))return "fighter";
        if(Has(InSrv))return "srv";
        if(!Has(InMainShip))return "not-main-ship";
        if(Has(Landed))return "landed";
        if(Has(FsdJump))return "fsd-jump";
        return null;
    }
}

/// <summary>
/// One journal event the navigator uses, reduced to the fields it reads (never the commander name, FID or money). Null for every other line.
/// <see cref="Body"/>: Body (SupercruiseExit, ApproachBody, Location) or Type (SupercruiseDestinationDrop); <see cref="Station"/>: StationName (Docked,
/// Docking*, Undocked) or Name (ApproachSettlement); <see cref="Reason"/>: DockingDenied Reason, UnderAttack Target, HullDamage PlayerPilot.
/// </summary>
public sealed record NavigatorEvent(string Name,string Body="",string BodyType="",string Station="",ulong MarketId=0,ulong System=0,string Reason="")
{
    /// <summary>The events the machine reacts to.</summary>
    public static readonly IReadOnlySet<string> Known=new HashSet<string>(StringComparer.Ordinal)
    {
        "Undocked","Docked","DockingRequested","DockingGranted","DockingDenied","DockingTimeout","DockingCancelled","SupercruiseEntry","SupercruiseExit",
        "SupercruiseDestinationDrop","ApproachSettlement","ApproachBody","Interdicted","EscapeInterdiction","UnderAttack","HullDamage","Died","LoadGame",
        "Shutdown","FSDJump","StartJump","Location","Touchdown","Liftoff",
    };

    public static NavigatorEvent? Parse(string line)
    {
        if(line.Length<10)return null;
        try{
            using var journalRow=JsonDocument.Parse(line);var root=journalRow.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("event",out var e)||e.ValueKind!=JsonValueKind.String||e.GetString() is not {} name||!Known.Contains(name))
                return null;
            string T(string member)=>root.TryGetProperty(member,out var value)&&value.ValueKind==JsonValueKind.String?NavigatorProtocol.Name(value.GetString()):"";
            ulong N(string member)=>root.TryGetProperty(member,out var value)&&value.TryGetUInt64(out var number)?number:0;
            string Localised(string member)=>T(member+"_Localised") is {Length:>0} l?l:T(member);
            return name switch
            {
                "SupercruiseExit"=>new(name,Body:T("Body"),BodyType:T("BodyType"),System:N("SystemAddress")),
                "ApproachBody"=>new(name,Body:T("Body"),System:N("SystemAddress")),
                "SupercruiseDestinationDrop"=>new(name,Body:Localised("Type"),MarketId:N("MarketID")),
                "ApproachSettlement"=>new(name,Station:Localised("Name"),MarketId:N("MarketID"),Body:T("BodyName"),System:N("SystemAddress")),
                "Docked" or "Undocked" or "DockingRequested" or "DockingGranted" or "DockingTimeout" or "DockingCancelled"
                    =>new(name,Station:T("StationName"),MarketId:N("MarketID"),System:N("SystemAddress")),
                "DockingDenied"=>new(name,Station:T("StationName"),MarketId:N("MarketID"),Reason:NavigatorProtocol.Word(T("Reason"))),
                "UnderAttack"=>new(name,Reason:NavigatorProtocol.Word(T("Target"))),
                "StartJump"=>new(name,Reason:NavigatorProtocol.Word(T("JumpType")),System:N("SystemAddress")),
                "HullDamage"=>new(name,Reason:root.TryGetProperty("PlayerPilot",out var pilot)&&pilot.ValueKind==JsonValueKind.True
                    &&!(root.TryGetProperty("Fighter",out var fighter)&&fighter.ValueKind==JsonValueKind.True)?"you":"other"),
                "Location" or "FSDJump"=>new(name,Body:T("Body"),BodyType:T("BodyType"),Station:T("StationName"),MarketId:N("MarketID"),System:N("SystemAddress"),
                    Reason:root.TryGetProperty("Docked",out var docked)&&docked.ValueKind==JsonValueKind.True?"docked":""),
                _=>new(name),
            };
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){return null;}
    }
}
