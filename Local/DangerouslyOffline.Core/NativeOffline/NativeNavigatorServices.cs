using System.Globalization;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>Landing pads of a place by size (named members: the galaxy store's tuple is (Small, Medium, Large), the economy pack's (Large, Medium, Small)).</summary>
internal sealed record NavigatorPads(int Small,int Medium,int Large)
{
    public int Total=>Small+Medium+Large;
}

/// <summary>
/// A destination the navigator knows in one system: a station, settlement or fleet carrier (Id = market id) or a body (Id = body id). Carriers only:
/// <paramref name="Callsign"/> (the game's carrier names end with it), <paramref name="Owner"/> (<see cref="NavigatorCarrier"/>: own, squadron, npc, other)
/// and <paramref name="Docking"/> (the carrier's docking access as served: all, none, friends, squadron, squadronfriends).
/// </summary>
internal sealed record NavigatorPlace(string Kind,ulong Id,string Name,string? Type,double? DistanceLs,NavigatorPads? Pads,uint? BodyId,string? BodyName,
    string? Callsign=null,string? Owner=null,string? Docking=null)
{
    /// <summary>A place the ship can dock at (a station, settlement or fleet carrier: the ones with a market id).</summary>
    public bool Dockable=>Kind is NavigatorProtocol.KindStation or NavigatorProtocol.KindSettlement or NavigatorProtocol.KindCarrier;
}

/// <summary>Fleet carriers as navigator places: the owner words, the fixed pad set, the game's name form and the docking access rule.</summary>
internal static class NavigatorCarrier
{
    public const string Own="own",Squadron="squadron",Npc="npc",Other="other";
    /// <summary>Every fleet carrier has 16 pads: 4 small, 4 medium, 8 large (the game's carrier model, the same for every variant).</summary>
    public static readonly NavigatorPads Pads=new(4,4,8);
    /// <summary>The docking access value that lets any commander dock (fleetcarrier/system docking.accessLevel).</summary>
    public const string OpenAccess="all";
    /// <summary>The name the game gives a carrier: the vanity name and the callsign ("NAME CALLSIGN", the SupercruiseDestinationDrop Type of a carrier);
    /// the callsign alone without a vanity name.</summary>
    public static string Name(string? vanity,string callsign)=>string.IsNullOrWhiteSpace(vanity)?callsign:vanity.Trim()+" "+callsign;
    /// <summary>The commander may dock: the owner's own or squadron carrier always; any other only with open access.</summary>
    public static bool MayDock(NavigatorPlace place)=>place.Owner is Own or Squadron||string.Equals(place.Docking,OpenAccess,StringComparison.OrdinalIgnoreCase);
}
internal sealed record NavigatorSystemHit(ulong Address,string Name,double? DistanceLy);

/// <summary>The world data the navigator reads (OfflineGameData's galaxy store, economy pack and system catalogue; fakes in tests).</summary>
internal interface INavigatorWorld
{
    string? SystemName(ulong system);
    /// <summary>The known stations, settlements and bodies of <paramref name="system"/>; null when the system is not known locally.</summary>
    IReadOnlyList<NavigatorPlace>? Places(ulong system);
    /// <summary>Up to <paramref name="limit"/> systems for a name query, nearest to <paramref name="from"/> first among equal ranks; null while the catalogue is
    /// not ready (never "no match").</summary>
    IReadOnlyList<NavigatorSystemHit>? Search(string query,ulong from,int limit);
}

/// <summary>
/// The pad-fit rule (owner 2026-11-13: "land if possible" lands only where a pad fits the ship; unknown pad data = do not land, and say why). The ship's
/// size is the taxi rule's (<see cref="NativeTaxiServices.PadSize"/>: small, medium, else large, an unknown hull counts as large).
/// </summary>
internal static class NavigatorPadRule
{
    public const string Fits="fits",NotLandable="not-landable",PadsUnknown="pads-unknown",NoPads="no-pads",TooSmall="pad-too-small";
    public static char ShipSize(string? hull)=>string.IsNullOrEmpty(hull)?'L':NativeTaxiServices.PadSize(hull);

    /// <summary>(true, fits) or (false, the reason).</summary>
    public static (bool Land,string Reason) Decide(string? hull,string kind,NavigatorPads? pads)
    {
        if(kind is not (NavigatorProtocol.KindStation or NavigatorProtocol.KindSettlement or NavigatorProtocol.KindCarrier))return (false,NotLandable);
        if(pads is null)return (false,PadsUnknown);
        if(pads.Total<=0)return (false,NoPads);
        var fits=ShipSize(hull) switch{'S'=>pads.Total>0,'M'=>pads.Medium+pads.Large>0,_=>pads.Large>0};
        return fits?(true,Fits):(false,TooSmall);
    }
}

/// <summary>
/// The navigator, server side (spec 2026-11-13-edo-navigation-design.md 3, 4.5; phase 1). TEST server only: the internal switch
/// <see cref="NavigatorProtocol.Variable"/>=1 enables it; without it (the live server) the poll route answers 404 and the terminal's nav endpoints 404, so an
/// executor never arms. One intent at a time for this session's commander, in memory only (never in state.json); the executor in the bootstrapper polls
/// <see cref="NavigatorProtocol.Route"/> every 500 ms and reports its state, step, reason, bindings check and the game's target (Status.json Destination).
/// <para>The poll is answered by <see cref="OfflineGameData"/> before its call gate and store transaction (a poll is not a game data call). The terminal's
/// start and stop run under the service's own lock (nothing is staged across a dispatch).</para>
/// <para>Arrival hand-off: when the executor reports "arrived" for an intent whose arrival is "defensive", <see cref="HandOff"/> asks the guard service to
/// switch the guard on and then order Defensive (the runtime's guard poller runs them; the guard's own gates and auto-off triggers apply).</para>
/// </summary>
internal sealed class NativeNavigatorServices(bool enabled,Func<long> clockMilliseconds,long firstSequence=0)
{
    internal const long PollQuietMilliseconds=5_000;
    private readonly object gate=new();
    /// <summary>The last seq handed out. The session starts it at the Unix time in milliseconds, so the seqs of a restarted server are always above the
    /// ones a running executor already took (it consents once per launch and never runs a seq at or below the last it saw).</summary>
    private long sequence=firstSequence;
    internal long Sequence{get{lock(gate)return sequence;}}

    /// <summary>One plan: what the executor does (the wire "plan" object).</summary>
    /// <summary>One plan. <paramref name="TravelLs"/>: the supercruise distance bound for the executor's travel watchdog (TerminalApi.NavTravelBound; null = unknown).</summary>
    internal sealed record Plan(string Action,string Arrival,string Source,NavigatorPlace Target,ulong System,string? SystemName,bool Land,string LandReason,
        double? TravelLs=null);
    internal sealed record Intent(long Seq,string Verb,Plan? Plan,bool Dry,long At);
    internal sealed record Report(string State,string Step,string Reason,long Seq,string Binds,string Status,bool Docked,bool TargetSeen,
        (ulong System,int Body,string Name)? Target,long At);

    private Intent? current;
    private Report? report;
    private long handedSeq;

    internal bool Enabled{get;set;}=enabled;
    internal INavigatorWorld? World{get;set;}
    /// <summary>The defensive arrival hand-off (the guard service's <see cref="NativeGuardProbeServices.HandOffDefensive"/>); null: no guard on this server.
    /// Returns null when queued, else the refusal word.</summary>
    internal Func<string?>? HandOff{get;set;}
    /// <summary>Called (outside the lock) when the executor's report changed: the terminal event "nav.status".</summary>
    internal Action<Report>? Changed{get;set;}

    internal static bool EnabledFromValue(string? value)=>NavigatorProtocol.Enabled(value);
    /// <summary>Test seam: replaces the commander facts the terminal reads (hull, modules) without a catalogue-valid save. Null in production.</summary>
    internal Func<TerminalApi.NavCommander,TerminalApi.NavCommander>? CommanderView{get;set;}

    /// <summary>GET <see cref="NavigatorProtocol.Route"/>: 404 unless enabled; else the current intent (seq 0 = none).</summary>
    internal NativeDataReply Answer(string method,IReadOnlyDictionary<string,string> fields)
    {
        if(!Enabled)return NativeDataReply.Json(new{error="Not found."},404);
        if(method!="GET")return NativeDataReply.Json(new{error="Unsupported navigator probe method."},405);
        var now=clockMilliseconds();
        string W(string name)=>NavigatorProtocol.Word(fields.GetValueOrDefault(name));
        var seen=long.TryParse(fields.GetValueOrDefault("seq"),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var parsed)?parsed:-1;
        (ulong,int,string)? target=ulong.TryParse(fields.GetValueOrDefault("tsys"),NumberStyles.None,CultureInfo.InvariantCulture,out var system)
            &&fields.GetValueOrDefault("tname") is {} name
            ?(system,int.TryParse(fields.GetValueOrDefault("tbody"),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var body)?body:-1,NavigatorProtocol.Name(name)):null;
        var next=new Report(W("state"),W("step"),W("reason"),seen,NavigatorProtocol.Token(fields.GetValueOrDefault("binds")),W("status"),fields.GetValueOrDefault("docked")=="1",fields.GetValueOrDefault("tseen")=="1",target,now);
        Report? changed=null;Func<string?>? handOff=null;long handSeq=0;
        object answer;
        lock(gate)
        {
            var old=report;
            if(old is null||old.State!=next.State||old.Step!=next.Step||old.Reason!=next.Reason||old.Seq!=next.Seq||old.Binds!=next.Binds||old.Target!=next.Target
                ||old.Status!=next.Status)
            {
                changed=next;
                OfflineDiagnostics.Current?.Write("info","navigator","nav.report","Navigator executor state.",new Dictionary<string,string?>
                {
                    ["state"]=next.State,["step"]=next.Step,["reason"]=next.Reason,["seq"]=seen.ToString(CultureInfo.InvariantCulture),["binds"]=next.Binds,
                    ["status"]=next.Status,["targetSeen"]=next.TargetSeen?"1":"0",["target"]=next.Target?.Item3,
                });
            }
            report=next;
            // Defensive arrival: once per intent, on the executor's "arrived" report for that intent.
            if(next.State=="arrived"&&current is {Verb:NavigatorProtocol.Go,Plan:{Arrival:"defensive"}} intent&&intent.Seq==seen&&handedSeq<intent.Seq)
            {
                handedSeq=intent.Seq;handOff=HandOff;handSeq=intent.Seq;
            }
            answer=current is {} value?Wire(value,now):new{schema=NavigatorProtocol.Schema,seq=0L,verb="",ageMs=0L,dry=false};
        }
        if(handOff is not null)
        {
            var refusal=handOff();
            OfflineDiagnostics.Current?.Write(refusal is null?"info":"warning","navigator","nav.handoff",refusal is null?"Defensive arrival: guard on and Defensive queued."
                :"Defensive arrival refused; the helm stays with the player.",new Dictionary<string,string?>{["seq"]=handSeq.ToString(CultureInfo.InvariantCulture),["refusal"]=refusal});
        }
        if(changed is not null)try{Changed?.Invoke(changed);}catch{}
        return NativeDataReply.Json(answer);
    }

    private static object Wire(Intent intent,long now)=>new
    {
        schema=NavigatorProtocol.Schema,seq=intent.Seq,verb=intent.Verb,ageMs=Math.Max(0,now-intent.At),dry=intent.Dry,
        plan=intent.Plan is {} plan?new
        {
            action=plan.Action,arrival=plan.Arrival,source=plan.Source,
            // A carrier travels as a station (NavigatorProtocol.KindCarrier): its drop and its Docked event are matched by the market id.
            target=new{kind=plan.Target.Kind==NavigatorProtocol.KindCarrier?NavigatorProtocol.KindStation:plan.Target.Kind,name=plan.Target.Name,
                system=plan.System.ToString(CultureInfo.InvariantCulture),marketId=plan.Target.Dockable?plan.Target.Id.ToString(CultureInfo.InvariantCulture):"0",
                bodyId=plan.Target.Kind==NavigatorProtocol.KindBody?(uint?)plan.Target.Id:plan.Target.BodyId,travelLs=plan.TravelLs},
        }:null,
    };

    internal long AgeMs(Intent intent)=>clockMilliseconds()-intent.At;
    /// <summary>The executor polled within <see cref="PollQuietMilliseconds"/>.</summary>
    internal bool Polling{get{lock(gate)return report is {} last&&clockMilliseconds()-last.At<=PollQuietMilliseconds;}}
    internal Report? LastReport{get{lock(gate)return report;}}
    internal Intent? Current{get{lock(gate)return current;}}
    /// <summary>The executor is in a run of the current intent (its last report says so and is fresh).</summary>
    internal bool Busy{get{lock(gate)return BusyLocked();}}
    private bool BusyLocked()=>report is {} last&&clockMilliseconds()-last.At<=PollQuietMilliseconds&&last.State is "countdown" or "running" or "paused"
        ||current is {Verb:NavigatorProtocol.Go} intent&&(report is null||report.Seq<intent.Seq)&&clockMilliseconds()-intent.At<=NavigatorProtocol.IntentMaxAgeMilliseconds;

    /// <summary>A new "go" (null + "busy" while a run is under way).</summary>
    internal (Intent? Intent,string? Refusal) Start(Plan plan,bool dry)
    {
        lock(gate)
        {
            if(BusyLocked())return (null,"busy");
            var intent=new Intent(++sequence,NavigatorProtocol.Go,plan,dry,clockMilliseconds());
            current=intent;
            OfflineDiagnostics.Current?.Write("info","navigator","nav.intent","Navigator intent stored.",new Dictionary<string,string?>
            {
                ["seq"]=intent.Seq.ToString(CultureInfo.InvariantCulture),["verb"]=intent.Verb,["action"]=plan.Action,["arrival"]=plan.Arrival,["source"]=plan.Source,
                ["kind"]=plan.Target.Kind,["target"]=plan.Target.Name,["system"]=plan.System.ToString(CultureInfo.InvariantCulture),["dry"]=dry?"1":"0",
            });
            return (intent,null);
        }
    }

    /// <summary>"abort": the executor stops whatever runs (a later seq than the go).</summary>
    internal Intent Stop()
    {
        lock(gate)
        {
            var intent=new Intent(++sequence,NavigatorProtocol.Abort,current?.Plan,false,clockMilliseconds());
            current=intent;
            OfflineDiagnostics.Current?.Write("info","navigator","nav.intent","Navigator intent stored.",new Dictionary<string,string?>
                {["seq"]=intent.Seq.ToString(CultureInfo.InvariantCulture),["verb"]=intent.Verb});
            return intent;
        }
    }
}
