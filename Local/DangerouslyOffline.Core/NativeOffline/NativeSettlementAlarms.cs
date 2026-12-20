using System.Globalization;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>
/// What the server knows about a settlement's alarm when a crime is reported (docs/justice/SETTLEMENT-ALARM.md). Step 1 (2026-11-22) was the diagnostic
/// below; step 2 (2026-11-29, OWNER RULE, simple variant) adds <see cref="Siren"/>: an on-foot crime at a settlement is booked on the pilot only while
/// its alarm is on (<see cref="NativeCombatServices"/> reads it when <see cref="SirenRuleVariable"/> is on).
/// <para>PROVEN (client 334925, SettlementUtils.lua AlarmTracker in library blob 4d9e2454..., lines 699-713): the official mission scripts learn about the
/// alarm by <c>WaitFor_GameEvent("Settlement_Alert")</c>. REC (4 private covert runs, docs/ENCOUNTER-TEMPLATES.md "Item encounters"): the client reports
/// that game event on the scenario channel as an RPC138 root state of kind 10 with Strings[11] = <c>Settlement_Alert</c>. NOT KNOWN: whether the client
/// sends it at a settlement where no mission script waits for it (the live probe below answers that), and which event, if any, ends the alarm.</para>
/// <para>Two sides write here. The scenario channel (<see cref="LocalScenarioAuthority"/>, through its committed effects) records the settlement visit
/// (the Generate_Encounters parent's bodysite id) and each settlement game event; the crime route (<see cref="NativeCombatServices"/>) asks
/// <see cref="Crime"/> and logs <c>justice alarm.probe</c>. Because the client reports every ~3 s, an alarm may arrive after the crime: the alarm side
/// logs <c>justice alarm.seen</c> with how many crimes at that site came before it. No commander, site or mission id is logged.</para>
/// Process-wide like <see cref="NativeSettlementStates.Shared"/>; bounded per commander; one lock, taken only on a visit change, a settlement game event
/// or an on-foot crime.
/// </summary>
internal sealed class NativeSettlementAlarms
{
    internal static NativeSettlementAlarms Shared{get;}=new();
    /// <summary>The report state kind of a client game event and its name key (REC: report kind 10 Strings 11, see <see cref="ItemEncounterScript.Alarm"/>).</summary>
    internal const byte GameEventKind=10,GameEventNameKey=11;
    /// <summary>Longest game event token kept; commanders and sites remembered (past them the table starts over).</summary>
    internal const int MaximumToken=64,MaximumUsers=256,MaximumNames=32;
    /// <summary>OWNER RULE switch (2026-11-29): on (default: absent or anything but 0/off/false): the siren rule; 0/off/false: every on-foot crime
    /// at a settlement is decided as before step 2. Read at each crime/commit (OfflineGameData); on TEST internal switches come from server.env.</summary>
    internal const string SirenRuleVariable="EDO_SETTLEMENT_SIREN_RULE";
    internal static bool SirenRuleFromEnvironment()=>SirenRuleFrom(Environment.GetEnvironmentVariable(SirenRuleVariable));
    internal static bool SirenRuleFrom(string? value)=>value?.Trim().ToLowerInvariant() is not("0" or "off" or "false");
    /// <summary>
    /// POLICY grace (milliseconds) after the alarm went off: the client reports the scenario channel every ~3 s and the crime comes over HTTP, so a crime
    /// committed while the siren still sounded can reach the server just after the report that ended it. Within this time it is still booked.
    /// </summary>
    internal const long SirenGraceMilliseconds=3000;
    /// <summary>Raw alarm sources kept per visit (buildings and rooms; past it the alarm stays on until an off arrives) and the longest source kept.</summary>
    internal const int MaximumSources=64,MaximumSourceLength=256;
    /// <summary>LIVE (TEST 2026-11-29, a settlement with no mission): the building and room alarm events. On: a name containing
    /// <see cref="AlarmOnMarker"/> (<c>&lt;Building&gt;_AnyAlarmActivated</c>, and per room); off: a name containing <see cref="AlarmOffMarker"/> for the
    /// same prefix. Settlement_Alert never arrived there.</summary>
    internal const string AlarmOnMarker="AnyAlarmActivated",AlarmOffMarker="AllAlarmsDeactivated";
    /// <summary>POLICY (review 2026-11-29): a visit that ended (RPC139 leave) still judges a crime at its site for this long (milliseconds), so a
    /// crime/commit that arrives just after the leave is decided by that visit's alarm (the HTTP and scenario channels are not ordered).</summary>
    internal const long EndedVisitMilliseconds=30_000;
    /// <summary>POLICY (review 2026-11-29): alarm changes reported before the visit is known (the parent scenario not yet opened) are kept this long
    /// (milliseconds), at most <see cref="MaximumPendingSignals"/> per commander, and applied when the visit starts.</summary>
    internal const long PendingSignalMilliseconds=10_000;
    internal const int MaximumPendingSignals=64;
    /// <summary>POLICY (review 2026-12-20): the approached body (commander/approachbody) can stand in for a settlement visit not yet known for this long
    /// (milliseconds), and only until a visit starts or ends (<see cref="Enter"/>, <see cref="Leave"/>): the crime2 pre-script mission cover
    /// (NativeCrime2Services) never outlives the approach it was inferred from.</summary>
    internal const long ApproachMilliseconds=180_000;
    private readonly object gate=new();
    private readonly Dictionary<uint,(ulong Body,long At)> approached=new();
    private readonly Func<long> clock;
    private readonly Dictionary<uint,Visit> byUser=new();
    private readonly Dictionary<uint,(Visit Visit,long LeftAt)> ended=new();
    private readonly Dictionary<uint,List<(Signal Signal,long At)>> pending=new();

    /// <param name="clock">Milliseconds (default: process ticks); tests pass their own.</param>
    internal NativeSettlementAlarms(Func<long>? clock=null)=>this.clock=clock??(()=>Environment.TickCount64);

    /// <summary>One game event name in a visit: when it was first and last reported and how many reports carried it (NOT KNOWN whether the client
    /// repeats an event in every report while it lasts; these three tell).</summary>
    private sealed class Seen{internal long First;internal long Last;internal int Count;}
    private sealed class Visit
    {
        internal ulong Site;
        internal long EnteredAt;
        /// <summary>The first <see cref="RaisesAlarm"/> name of the visit (its first sighting is the alarm's start).</summary>
        internal string? AlarmName;
        internal string? LastEvent;
        internal int Crimes;
        internal long LastCrimeAt=-1;
        internal readonly Dictionary<string,Seen> Names=new(StringComparer.Ordinal);
        /// <summary>The raw prefixes (building or room) whose alarm is on, case-insensitive; never logged.</summary>
        internal readonly HashSet<string> Sources=new(StringComparer.OrdinalIgnoreCase);
        /// <summary>More than <see cref="MaximumSources"/> sources came on: the alarm counts as on until an off arrives.</summary>
        internal bool Overflow;
        /// <summary><c>Settlement_Alert</c> was reported: POLICY, on until the visit ends (no event is known to end it).</summary>
        internal bool Alert;
        /// <summary>When an off last ended an active source (-1: never), for <see cref="SirenGraceMilliseconds"/>.</summary>
        internal long LastOff=-1;
        internal bool On(long now)=>Alert||Overflow||Sources.Count>0||LastOff>=0&&now-LastOff<=SirenGraceMilliseconds;
    }

    /// <summary>What the server knew about the alarm when a crime came (all times in seconds, -1: never). AlarmAge is since the alarm's first
    /// sighting, AlarmLastSeen since its latest; AlarmCount the reports that carried it.</summary>
    /// <param name="Visit">A current visit (false also when only an ended one is known: <paramref name="Ended"/>).</param>
    /// <param name="Judged">The siren rule can judge the crime: a current visit at the crime's site, or a visit there that ended at most
    /// <see cref="EndedVisitMilliseconds"/> ago. Not judged (no visit known for this commander and site): the crime is decided as before step 2.</param>
    /// <param name="SirenOn">The siren rule's answer for a judged crime: the alarm is on now or went off at most <see cref="SirenGraceMilliseconds"/> ago.</param>
    /// <param name="Ended">The fields come from a visit that ended at most <see cref="EndedVisitMilliseconds"/> ago.</param>
    internal sealed record Probe(bool Visit,bool SiteMatch,bool AlarmSeen,string? AlarmName,long AlarmAgeSeconds,long AlarmLastSeenSeconds,int AlarmCount,
        string? LastEvent,long LastEventAgeSeconds,long VisitAgeSeconds,int CrimesThisVisit,bool SirenOn=false,bool Judged=false,bool Ended=false);

    /// <summary>One alarm change from a raw game event name: on or off, and its source (the raw text before the marker); Alert: Settlement_Alert.</summary>
    internal readonly record struct Signal(bool On,string Source,bool Alert=false);

    /// <summary>What the alarm side logs: whether this is the name's first sighting in the visit, and the crimes reported before it.</summary>
    internal sealed record Sighting(bool First,bool Raises,int CrimesBefore,long LastCrimeAgeSeconds,long VisitAgeSeconds);

    /// <summary>A finished visit, for the leave summary: per alarm-related name its count and first / last age (seconds before the leave).</summary>
    internal sealed record Summary(long VisitAgeSeconds,int Crimes,IReadOnlyList<(string Name,int Count,long FirstAgeSeconds,long LastAgeSeconds)> Events);

    /// <summary>
    /// The settlement game events in one RPC138 report: each root state of kind 10 with a Strings[11] name, as a bounded token (the name up to its first
    /// character outside [A-Za-z0-9_], at most <see cref="MaximumToken"/> characters), so an event that carries an id (<c>MissionAccept:&lt;id&gt;</c>) keeps
    /// only its name. Empty when the report has none (the usual case: no allocation).
    /// </summary>
    internal static IReadOnlyList<string> GameEvents(ScenarioReport report)
    {
        List<string>? names=null;
        foreach(var state in report.States)
        {
            if(state.Kind!=GameEventKind)continue;
            foreach(var entry in state.Bag.Strings)
                if(entry.Key==GameEventNameKey&&Token(entry.Value) is {} token)(names??=[]).Add(token);
        }
        return names is null?[]:names;
    }

    /// <summary>
    /// The alarm changes in one RPC138 report, from the raw Strings[11] names (not the <see cref="Token"/>: a long building name would lose its suffix
    /// at <see cref="MaximumToken"/>). Empty when there are none (no allocation).
    /// </summary>
    internal static IReadOnlyList<Signal> AlarmSignals(ScenarioReport report)
    {
        List<Signal>? signals=null;
        foreach(var state in report.States)
        {
            if(state.Kind!=GameEventKind)continue;
            foreach(var entry in state.Bag.Strings)
                if(entry.Key==GameEventNameKey&&Classify(entry.Value) is {} signal)(signals??=[]).Add(signal);
        }
        return signals is null?[]:signals;
    }

    /// <summary>A raw game event name as an alarm change, else null: exactly <c>Settlement_Alert</c> (on), a name containing <see cref="AlarmOffMarker"/>
    /// (off) or <see cref="AlarmOnMarker"/> (on), case-insensitive; the source is the text before the marker without its trailing '_', at most
    /// <see cref="MaximumSourceLength"/> characters.</summary>
    internal static Signal? Classify(string? name)
    {
        if(string.IsNullOrEmpty(name))return null;
        // Exactly Settlement_Alert: the damaged variants (Settlement_AlertDamagedHuman, ...) are settlement states that may last the whole visit.
        if(string.Equals(name,ItemEncounterScript.Alarm,StringComparison.Ordinal))return new(true,ItemEncounterScript.Alarm,true);
        var off=name.IndexOf(AlarmOffMarker,StringComparison.OrdinalIgnoreCase);
        if(off>=0)return new(false,Source(name,off));
        var on=name.IndexOf(AlarmOnMarker,StringComparison.OrdinalIgnoreCase);
        return on>=0?new(true,Source(name,on)):null;
    }
    private static string Source(string name,int marker)
    {
        var source=name[..marker].TrimEnd('_');
        return source.Length<=MaximumSourceLength?source:source[..MaximumSourceLength];
    }

    /// <summary>
    /// Applies a report's alarm changes to the commander's visit. On adds its source. Off removes its source and every source under it (name boundary:
    /// the source itself or <c>source_...</c>, case-insensitive; a building's off also ends its rooms; an empty source ends all), ends an overflow, and
    /// when it ended something it starts the grace (a repeated off does not extend it). Settlement_Alert is never ended by an off.
    /// Without a current visit the changes are kept (<see cref="PendingSignalMilliseconds"/>) for the next <see cref="Enter"/>, and a visit that ended
    /// at most <see cref="EndedVisitMilliseconds"/> ago takes them too (an off after the leave still counts for a late crime).
    /// </summary>
    internal void Signals(uint user,IReadOnlyList<Signal> signals)
    {
        if(user==0||signals.Count==0)return;
        lock(gate)
        {
            var now=clock();
            if(byUser.TryGetValue(user,out var visit)){Apply(visit,signals,now);return;}
            if(Recent(user,now) is {} left)Apply(left,signals,now);
            if(!pending.TryGetValue(user,out var list))
            {
                if(pending.Count>=MaximumUsers)pending.Clear();
                pending[user]=list=[];
            }
            list.RemoveAll(entry=>now-entry.At>PendingSignalMilliseconds);
            foreach(var signal in signals)if(list.Count<MaximumPendingSignals)list.Add((signal,now));
        }
    }
    private static void Apply(Visit visit,IEnumerable<Signal> signals,long now)
    {
        foreach(var signal in signals)
        {
            if(signal.Alert){visit.Alert=true;continue;}
            if(signal.On)
            {
                if(visit.Sources.Count<MaximumSources)visit.Sources.Add(signal.Source);
                else if(!visit.Sources.Contains(signal.Source))visit.Overflow=true;
                continue;
            }
            var removed=visit.Sources.RemoveWhere(source=>Under(source,signal.Source));
            if(removed>0||visit.Overflow)visit.LastOff=now;
            visit.Overflow=false;
        }
    }
    /// <summary>Whether <paramref name="source"/> is <paramref name="off"/> itself or under it (<c>off_...</c>), case-insensitive; an empty off covers all.</summary>
    internal static bool Under(string source,string off)=>off.Length==0||source.Length>=off.Length&&source.StartsWith(off,StringComparison.OrdinalIgnoreCase)
        &&(source.Length==off.Length||source[off.Length]=='_');
    /// <summary>The visit that ended at most <see cref="EndedVisitMilliseconds"/> ago (dropped when older); under the gate.</summary>
    private Visit? Recent(uint user,long now)
    {
        if(!ended.TryGetValue(user,out var left))return null;
        if(now-left.LeftAt<=EndedVisitMilliseconds)return left.Visit;
        ended.Remove(user);return null;
    }

    /// <summary>OWNER RULE (2026-11-29, simple variant): whether the settlement alarm is on for a crime at <paramref name="site"/> now: a current visit at
    /// that site (or one that ended at most <see cref="EndedVisitMilliseconds"/> ago) with the alarm on, or ended at most <see cref="SirenGraceMilliseconds"/>
    /// ago. A crime before the alarm rose is never promoted later.</summary>
    internal bool Siren(uint user,ulong site)
    {
        lock(gate)
        {
            var now=clock();
            var visit=user==0?null:byUser.TryGetValue(user,out var current)?current:Recent(user,now);
            return site!=0&&visit is not null&&visit.Site==site&&visit.On(now);
        }
    }

    /// <summary>The name part of a game event: leading [A-Za-z0-9_] characters, at most <see cref="MaximumToken"/>, with every run of
    /// <see cref="MaximumDigitRun"/> or more digits replaced by <c>#</c> (an id inside a name never reaches a log); null when empty.</summary>
    internal static string? Token(string? value)
    {
        if(string.IsNullOrEmpty(value))return null;
        var length=0;
        while(length<value.Length&&length<MaximumToken&&(char.IsAsciiLetterOrDigit(value[length])||value[length]=='_'))length++;
        if(length==0)return null;
        var name=value[..length];
        return System.Text.RegularExpressions.Regex.Replace(name,"[0-9]{"+MaximumDigitRun+",}","#",System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }
    /// <summary>Digit runs this long or longer are ids, not name parts.</summary>
    internal const int MaximumDigitRun=6;

    /// <summary>
    /// Whether a game event name is about the settlement's alarm or security state (kept and logged): the settlement state-machine names
    /// (<c>Settlement_*</c>, CLIENT: every settlement level lists Settlement_Online, Settlement_Alert, Settlement_Offline...) and any name with alarm,
    /// alert, lockdown, trespass or intruder in it. Case-insensitive.
    /// </summary>
    internal static bool AlarmRelated(string name)=>name.StartsWith("Settlement_",StringComparison.OrdinalIgnoreCase)
        ||name.Contains("alarm",StringComparison.OrdinalIgnoreCase)||name.Contains("alert",StringComparison.OrdinalIgnoreCase)
        ||name.Contains("lockdown",StringComparison.OrdinalIgnoreCase)||name.Contains("trespass",StringComparison.OrdinalIgnoreCase)
        ||name.Contains("intruder",StringComparison.OrdinalIgnoreCase);

    /// <summary>PROVEN (AlarmTracker): the event the official scripts treat as "the alarm went off" (also its damaged variants, CLIENT level names).</summary>
    internal static bool RaisesAlarm(string name)=>name.StartsWith(ItemEncounterScript.Alarm,StringComparison.Ordinal);

    /// <summary>The commander is at the settlement <paramref name="site"/> (the live Generate_Encounters parent's bodysite id): always a new visit (the
    /// authority calls it once per parent; a new session after a disconnect, death or relog without a leave must not inherit an old alarm).</summary>
    internal void Enter(uint user,ulong site)
    {
        if(user==0)return;
        lock(gate)
        {
            if(byUser.Count>=MaximumUsers&&!byUser.ContainsKey(user))byUser.Clear();
            var now=clock();
            var visit=byUser[user]=new Visit{Site=site,EnteredAt=now};
            ended.Remove(user);
            // A visit is known from now on: the approached body no longer stands in for it (ApproachMilliseconds).
            approached.Remove(user);
            // Alarm changes reported before the parent opened belong to this visit (kept at most PendingSignalMilliseconds).
            if(pending.Remove(user,out var early))Apply(visit,early.Where(entry=>now-entry.At<=PendingSignalMilliseconds).Select(entry=>entry.Signal),now);
        }
    }

    /// <summary>
    /// The site that judges a crime2 crime (which carries no locationId): the current visit's, else that of a visit that ended at most
    /// <see cref="EndedVisitMilliseconds"/> ago (the same window the v1 path and <see cref="Crime"/> honour: the HTTP and scenario channels are not
    /// ordered, so a kill made inside can reach the server just after the leave); 0 when neither is known.
    /// </summary>
    internal ulong JudgingSite(uint user)
    {
        if(user==0)return 0;
        lock(gate)return byUser.TryGetValue(user,out var visit)?visit.Site:Recent(user,clock())?.Site??0;
    }

    /// <summary>The commander approached <paramref name="body"/> (GET commander/approachbody; 0 forgets it, e.g. at a hyperspace jump).</summary>
    internal void Approach(uint user,ulong body)
    {
        if(user==0)return;
        lock(gate)
        {
            if(body==0){approached.Remove(user);return;}
            if(approached.Count>=MaximumUsers&&!approached.ContainsKey(user))approached.Clear();
            approached[user]=(body,clock());
        }
    }

    /// <summary>The body approached at most <see cref="ApproachMilliseconds"/> ago with no settlement visit started or ended since; 0 otherwise.</summary>
    internal ulong RecentApproach(uint user)
    {
        if(user==0)return 0;
        lock(gate)
        {
            if(!approached.TryGetValue(user,out var last))return 0;
            if(clock()-last.At<=ApproachMilliseconds)return last.Body;
            approached.Remove(user);return 0;
        }
    }

    /// <summary>Forgets everything known about <paramref name="user"/> (visits, signals, approach); tests that share <see cref="Shared"/> start clean.</summary>
    internal void Forget(uint user)
    {
        lock(gate){byUser.Remove(user);ended.Remove(user);pending.Remove(user);approached.Remove(user);}
    }

    /// <summary>The commander left the instance (RPC139): the visit ends; its summary, or null when there was none.</summary>
    internal Summary? Leave(uint user)
    {
        if(user==0)return null;
        lock(gate)
        {
            if(!byUser.Remove(user,out var visit))return null;
            var now=clock();
            approached.Remove(user);
            // The ended visit still judges a late crime at its site (EndedVisitMilliseconds).
            if(ended.Count>=MaximumUsers)ended.Clear();
            ended[user]=(visit,now);
            return new(Age(visit.EnteredAt,now),visit.Crimes,visit.Names.Where(e=>AlarmRelated(e.Key)).OrderBy(e=>e.Value.First).ThenBy(e=>e.Key,StringComparer.Ordinal)
                .Select(e=>(e.Key,e.Value.Count,Age(e.Value.First,now),Age(e.Value.Last,now))).ToArray());
        }
    }

    /// <summary>One settlement game event (any name; only <see cref="AlarmRelated"/> ones become the visit's last event, only <see cref="RaisesAlarm"/>
    /// ones raise it); null when the commander has no visit.</summary>
    internal Sighting? Event(uint user,string name)
    {
        if(user==0)return null;
        lock(gate)
        {
            if(!byUser.TryGetValue(user,out var visit))return null;
            var now=clock();var first=false;
            if(!visit.Names.TryGetValue(name,out var seen))
            {
                // Past the bound a new name is neither kept nor reported as new: other names fill at most MaximumNames, alarm-related ones up to twice that.
                if(visit.Names.Count<(AlarmRelated(name)?2*MaximumNames:MaximumNames)){visit.Names[name]=seen=new Seen{First=now};first=true;}
            }
            if(seen is not null){seen.Last=now;seen.Count++;}
            var raises=RaisesAlarm(name);
            if(raises&&seen is not null)visit.AlarmName??=name;
            if(AlarmRelated(name)&&seen is not null)visit.LastEvent=name;
            return new(first,raises,visit.Crimes,Age(visit.LastCrimeAt,now),Age(visit.EnteredAt,now));
        }
    }

    /// <summary>An on-foot crime at <paramref name="site"/> (the crime's locationId): what was known; a new crime (<paramref name="count"/>, not a
    /// retransmitted uid) is counted for the alarm side.</summary>
    internal Probe Crime(uint user,ulong site,bool count=true)
    {
        lock(gate)
        {
            var now=clock();
            if(user==0)return new(false,false,false,null,-1,-1,0,null,-1,-1,0);
            var current=byUser.TryGetValue(user,out var live);
            // No current visit: a visit that ended at most EndedVisitMilliseconds ago judges a late crime; nothing known otherwise.
            if((current?live:Recent(user,now)) is not {} visit)return new(false,false,false,null,-1,-1,0,null,-1,-1,0);
            if(count){visit.Crimes++;visit.LastCrimeAt=now;}
            var alarm=visit.AlarmName is {} a?visit.Names[a]:null;var last=visit.LastEvent is {} l?visit.Names[l]:null;
            var match=site!=0&&visit.Site==site;
            return new(current,match,alarm is not null,visit.AlarmName,Age(alarm?.First??-1,now),Age(alarm?.Last??-1,now),alarm?.Count??0,
                visit.LastEvent,Age(last?.Last??-1,now),Age(visit.EnteredAt,now),visit.Crimes,match&&visit.On(now),Judged:match,Ended:!current);
        }
    }

    private static long Age(long at,long now)=>at<0?-1:Math.Max(0,now-at)/1000;

    /// <summary>The probe's log fields (no ids).</summary>
    internal static Dictionary<string,string?> Fields(Probe probe)=>new()
    {
        ["visit"]=probe.Visit?"1":"0",["siteMatch"]=probe.SiteMatch?"1":"0",["alarmSeen"]=probe.AlarmSeen?"1":"0",["alarmName"]=probe.AlarmName??"none",
        ["alarmAgeSeconds"]=Number(probe.AlarmAgeSeconds),["alarmLastSeenSeconds"]=Number(probe.AlarmLastSeenSeconds),["alarmCount"]=Number(probe.AlarmCount),["lastEvent"]=probe.LastEvent??"none",
        ["lastEventAgeSeconds"]=Number(probe.LastEventAgeSeconds),["visitAgeSeconds"]=Number(probe.VisitAgeSeconds),["crimesThisVisit"]=Number(probe.CrimesThisVisit),
        ["sirenOn"]=probe.SirenOn?"1":"0",["judged"]=probe.Judged?"1":"0",["visitEnded"]=probe.Ended?"1":"0",
    };
    /// <summary>The leave summary's events as one bounded text: <c>name=count/firstAge/lastAge</c> (seconds before the leave), comma-separated; "none".</summary>
    internal static string Events(Summary summary)=>summary.Events.Count==0?"none"
        :string.Join(",",summary.Events.Select(e=>e.Name+"="+Number(e.Count)+"/"+Number(e.FirstAgeSeconds)+"/"+Number(e.LastAgeSeconds)));
    internal static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
}
