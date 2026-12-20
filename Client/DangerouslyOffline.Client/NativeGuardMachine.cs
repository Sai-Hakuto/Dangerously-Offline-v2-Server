using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Client;

/// <summary>Guard probe phase 1: the server toggle, Status.json gate and journal triggers (spec 2026-11-12-edo-guard-probe-design.md 3, 4.5, 5).</summary>
public static class GuardProtocol
{
    /// <summary>The TEST server's intent route (NativeGuardProbeServices). Query: seq (last intent seen), state, reason. A server without the
    /// setting answers 404: the runtime then never arms (gate 5).</summary>
    public const string Route="/2.0/elite/edo/guardprobe";
    public const int Schema=1;
    public const int PollMilliseconds=500;
    /// <summary>While On: no successful poll for this long turns the probe Off (dead-man switch, wall clock since the last 200).</summary>
    public const long DeadManMilliseconds=5_000;
    /// <summary>Status.json is rewritten by the game only when something changes, so "fresh" is the age of the runtime's last successful read.</summary>
    public const long StatusStaleMilliseconds=3_000;
    /// <summary>An intent older than this (server age) is ignored: a request typed long ago never fires later.</summary>
    public const long IntentMaxAgeMilliseconds=30_000;
    /// <summary>The machine evaluates at most this often (an intent or consent change evaluates at once).</summary>
    public const long TickMilliseconds=100;
    public const string InGameFlow="InGame";

    // Status.json Flags (documented journal format).
    public const long Docked=0x1,Landed=0x2,Supercruise=0x10,FsdMassLocked=0x10000,FsdCharging=0x20000,IsInDanger=0x400000,BeingInterdicted=0x800000,
        InMainShip=0x1000000,InFighter=0x2000000,InSrv=0x4000000,FsdJump=0x40000000;
    /// <summary>Status.json GuiFocus values of the maps and scanners (6 galaxy map, 7 system map, 8 orrery, 9 FSS, 10 SAA, 11 codex): the rules
    /// never switch the AI on while one is open (AddAIPilot with a map open is untested).</summary>
    public static bool MapFocus(int guiFocus)=>guiFocus is >= 6 and <= 11;

    // Rules (owner decisions 4-6, GuardRules).
    /// <summary>An attack line keeps the threat alive this long (owner journals: half of the gaps between UnderAttack lines in ship combat are 3 s
    /// or less, then a cluster at 60-70 s).</summary>
    public const long AttackWindowMilliseconds=15_000;
    /// <summary>While Status.json says IsInDanger, the threat lasts this long after the last attack line (covers the 60-70 s re-announce gap).</summary>
    public const long DangerWindowMilliseconds=90_000;
    /// <summary>The orders after which an attack does not hand the helm back (the AI is already fighting).</summary>
    public static bool CombatOrder(string? order)=>order is "aggressive" or "defensive" or "focus";
    public const string AutoOrder="defensive";
    // Status.json Flags2.
    public const long OnFoot=0x1,InTaxi=0x2,InMulticrew=0x4,TelepresenceMulticrew=0x20000,PhysicalMulticrew=0x40000,FsdHyperdriveCharging=0x80000;

    /// <summary>Why the ship may not be under guard now (ON refused, On turned Off), or null. Order: the most specific reason first.</summary>
    public static string? StatusBlock(long flags,long flags2)
    {
        if((flags2&OnFoot)!=0)return "on-foot";
        if((flags2&InTaxi)!=0)return "taxi";
        if((flags2&(InMulticrew|TelepresenceMulticrew|PhysicalMulticrew))!=0)return "multicrew";
        if((flags&InFighter)!=0)return "fighter";
        if((flags&InSrv)!=0)return "srv";
        if((flags&InMainShip)==0)return "not-main-ship";
        if((flags&Docked)!=0)return "docked";
        if((flags&Landed)!=0)return "landed";
        if((flags&FsdJump)!=0)return "fsd-jump";
        if((flags&Supercruise)!=0)return "supercruise";
        if((flags&FsdCharging)!=0)return "fsd-charging";
        if((flags2&FsdHyperdriveCharging)!=0)return "hyperdrive-charging";
        return null;
    }

    /// <summary>Status.json GuiFocus (absent or not a number = 0).</summary>
    public static int ParseGuiFocus(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json);
            return document.RootElement.ValueKind==JsonValueKind.Object&&document.RootElement.TryGetProperty("GuiFocus",out var focus)&&focus.TryGetInt32(out var value)?value:0;
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException){return 0;}
    }

    /// <summary>One Status.json document: Flags and Flags2 (absent = 0). Null when it is not a Status object with a numeric Flags.</summary>
    public static (long Flags,long Flags2)? ParseStatus(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json);
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("Flags",out var flags)||flags.ValueKind!=JsonValueKind.Number||!flags.TryGetInt64(out var value))return null;
            long second=0;
            if(root.TryGetProperty("Flags2",out var flags2)&&!(flags2.ValueKind==JsonValueKind.Number&&flags2.TryGetInt64(out second)))return null;
            return (value,second);
        }
        catch(JsonException){return null;}
    }

    /// <summary>Journal events after which the ship must not stay under guard (no Status flag precedes them): docking requests, fighter or SRV
    /// launch, a jump or supercruise start, death, a reload.</summary>
    public static IReadOnlySet<string> JournalTriggers { get; }=new HashSet<string>(StringComparer.Ordinal)
    {
        "DockingRequested","DockingGranted","LaunchFighter","LaunchSRV","VehicleSwitch","StartJump","SupercruiseEntry","FSDJump","Died","Resurrect",
        "Shutdown","LoadGame","Docked","Touchdown","CrewLaunchFighter"
    };

    /// <summary>Trigger lines that arrive after the ship is already gone or while the world reloads (death, respawn, a reload, the game closing):
    /// the machine ABANDONS (no vessel call) instead of running OFF, because RemoveAIPilot and the seat assign would act on a dying or rebuilt
    /// vessel. Respawn builds a fresh PlayerPilot (0xB89EA0).</summary>
    public static IReadOnlySet<string> JournalWorldGone { get; }=new HashSet<string>(StringComparer.Ordinal){"Died","Resurrect","LoadGame","Shutdown"};

    /// <summary>
    /// Phase 2: "/guard order &lt;name&gt;" -&gt; the order number IssueOrder 0x2DE4210 takes (its comms texts, EDO-guard-scratch/P2-ORDERS.md 4):
    /// 9 Defensive, 10 Aggressive, 11 FocusTarget (the receiver reads the target from the issuer = our ship: the commander's current target),
    /// 12 HoldFire, 13 StayPut, 15 Follow. 14 RequestDock is never accepted (its own branch; a dock request with the AI in our seat is untested).
    /// The runtime maps the intent's arg through this whitelist only; any other arg is refused.
    /// </summary>
    public static IReadOnlyDictionary<string,int> Orders { get; }=new Dictionary<string,int>(StringComparer.Ordinal)
    {
        ["follow"]=15,["focus"]=11,["aggressive"]=10,["defensive"]=9,["holdfire"]=12,["stay"]=13
    };
    public const string OrderVerb="order";

    /// <summary>The "event" of one journal line, or null.</summary>
    public static string? JournalEvent(string line)
    {
        JsonDocument journalRow;
        try{journalRow=JsonDocument.Parse(line);}
        catch(JsonException){return null;}
        using(journalRow)
        {
            var row=journalRow.RootElement;
            return row.ValueKind==JsonValueKind.Object&&row.TryGetProperty("event",out var name)&&name.ValueKind==JsonValueKind.String?name.GetString():null;
        }
    }

    /// <summary>The server's answer: {"schema":1,"seq":n,"verb":"on|off|order|","arg":"|dry|&lt;order name&gt;","ageMs":n}. Null when it is not schema 1 (no consent).</summary>
    public static GuardIntent? ParseIntent(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json);
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("schema",out var schema)||!schema.TryGetInt32(out var version)||version!=Schema)return null;
            if(!root.TryGetProperty("seq",out var seqElement)||!seqElement.TryGetInt64(out var seq)||seq<0)return null;
            var verb=root.TryGetProperty("verb",out var verbElement)&&verbElement.ValueKind==JsonValueKind.String?verbElement.GetString()??"":"";
            var arg=root.TryGetProperty("arg",out var argElement)&&argElement.ValueKind==JsonValueKind.String?argElement.GetString()??"":"";
            var age=root.TryGetProperty("ageMs",out var ageElement)&&ageElement.TryGetInt64(out var ms)?ms:0;
            return new(seq,Word(verb),Word(arg),Math.Max(0,age));
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){return null;}
    }

    /// <summary>A short lower-case word for rows and the poll query (letters, digits, '-', at most 32), "-" when empty.</summary>
    public static string Word(string? text)
    {
        if(string.IsNullOrEmpty(text))return "";
        var builder=new StringBuilder(Math.Min(text.Length,32));
        foreach(var c in text.Take(32))builder.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.'?c:c is >= 'A' and <= 'Z'?char.ToLowerInvariant(c):'_');
        return builder.ToString();
    }
}

/// <param name="Seq">Server sequence number (dedupe: each seq runs once).</param>
/// <param name="Verb">"on", "off", "order" or "" (no request yet).</param>
/// <param name="Arg">ON: "" or "dry" (run the checks and reads, call nothing that changes the seat). ORDER: the order name
/// (<see cref="GuardProtocol.Orders"/>).</param>
/// <param name="AgeMilliseconds">How long ago the server stored it.</param>
public sealed record GuardIntent(long Seq,string Verb,string Arg,long AgeMilliseconds);

/// <param name="Fresh">The runtime read and parsed Status.json within <see cref="GuardProtocol.StatusStaleMilliseconds"/>.</param>
/// <param name="GuiFocus">Status.json GuiFocus (0 = none).</param>
public sealed record GuardStatus(bool Fresh,long Flags,long Flags2,int GuiFocus=0)
{
    public static GuardStatus Missing { get; }=new(false,0,0);
    public string? Block=>Fresh?GuardProtocol.StatusBlock(Flags,Flags2):"stale";
}

/// <summary>Inputs of one evaluation, gathered by the adapter on the Update thread.</summary>
/// <param name="ThreadProblem">Null when the current thread is the bound CPV thread; else "no-cpv", "ambiguous" or "other".</param>
/// <param name="LastPollOk">Clock time of the last 200 from the server; 0 = never.</param>
/// <param name="JournalTriggers">Count of trigger journal lines seen so far (monotonic) and the last one's name.</param>
/// <param name="WorldGone">Count of <see cref="GuardProtocol.JournalWorldGone"/> lines seen so far (monotonic, kept by the poller): any increase
/// since ON means death, respawn, a reload or shutdown, and wins over every other reason.</param>
/// <param name="Rules">The rules the server served with the last good poll; null: none (no rule acts).</param>
/// <param name="AttackCount">Attack lines seen so far (monotonic, <see cref="GuardJournalWatch"/>); <paramref name="LastAttackAt"/> the clock of the last.</param>
/// <param name="InputKnown">The input sampler runs; <paramref name="LastInputAt"/> is the clock of the last player input (0 = none seen).</param>
/// <param name="Station">The station proxy (<see cref="GuardJournalWatch"/>); <paramref name="StationCrossings"/> inbound crossings so far (monotonic).</param>
public sealed record GuardInputs(long Now,string? ThreadProblem,string Flow,GuardStatus Status,GuardIntent? Intent,bool Consent,long LastPollOk,
    long JournalTriggers=0,string? LastJournalTrigger=null,long WorldGone=0,GuardRules? Rules=null,long AttackCount=0,long LastAttackAt=0,
    bool InputKnown=false,long LastInputAt=0,GuardStation Station=GuardStation.Unknown,long StationCrossings=0);

public enum GuardState{Disarmed,Off,On,Faulted}
/// <summary>Runtime-owned handle cells. Each non-zero cell holds one reference (taken with the engine's copy helper). Issuer and Ordered are the
/// two fresh vessel copies an order hands to IssueOrder 0x2DE4210, which releases (and nulls) both itself.</summary>
public enum GuardSlot{Vessel=0,Player=1,Ai=2,Issuer=3,Ordered=4}

/// <param name="Found">The seat component was found (and, for a cached read, the vessel still resolves to the entity it was found on).</param>
/// <param name="Local">seat+0x51 == 0 (the seat belongs to the local player).</param>
/// <param name="Pilot">The raw handle value at seat+0x38 (0 = empty seat), compared only, never dereferenced by the machine.</param>
/// <param name="CanNotify">*(seat+0x40) is non-null (0x658470's argument).</param>
public readonly record struct GuardSeat(bool Found,bool Local,ulong Pilot,bool CanNotify)
{
    public static GuardSeat None { get; }=new(false,false,0,false);
}

/// <summary>Thrown by an <see cref="IGuardNative"/> member BEFORE it calls anything (a pre-call check failed): nothing was changed.</summary>
public sealed class GuardRefusal(string reason) : Exception(reason)
{
    public string Reason { get; }=reason;
}

/// <summary>
/// The native side of the machine. Members marked "native" call game code; the machine writes a "call" row before each of them, so the last row
/// before a crash names the call that died. "Pure" members only read memory (through a guarded read) or our own cells.
/// </summary>
public interface IGuardNative
{
    /// <summary>Pure: a manager interface was captured by the CPV observer and still carries vtable 0x5294CD8 with the pinned slots.</summary>
    bool ManagerReady();
    /// <summary>Pure: the raw value of one of our cells (0 = empty).</summary>
    ulong Slot(GuardSlot slot);
    /// <summary>Pure: the cell is non-zero and its handle resolves to a live entity (*(h+0xC8) != 0).</summary>
    bool Resolves(GuardSlot slot);
    /// <summary>Pure: re-reads the seat found by the last <see cref="Seat"/>; Found is false when the vessel no longer resolves to the entity the
    /// seat was found on.</summary>
    GuardSeat CachedSeat();
    /// <summary>Native (0x2561290 = vtable +0x68, kind 3): the current vessel's handle into the empty Vessel cell (a reference). False: none.</summary>
    bool CurrentVessel();
    /// <summary>Native (0x2AC2BB0): the Vessel cell's class (1 ship, 3 fighter).</summary>
    int VesselClass();
    /// <summary>Native (indirect: the vessel entity's component lookup, target checked inside .text): the seat; cached for the members below.</summary>
    GuardSeat Seat();
    /// <summary>Native (0x62D0A0): copies seat+0x38 into the empty <paramref name="target"/> cell with a reference.</summary>
    void CopySeatPilot(GuardSlot target);
    /// <summary>Native (0x62F3A0): releases a non-empty cell's reference; the cell becomes 0.</summary>
    void Release(GuardSlot slot);
    /// <summary>Pure: zeroes a cell WITHOUT releasing (deliberate leak after a fault or when the world is gone).</summary>
    void Forget(GuardSlot slot);
    /// <summary>Native (0x2555DA0): AddAIPilot(iface, &amp;Vessel).</summary>
    void AddAiPilot();
    /// <summary>Native (0x2589740): RemoveAIPilot(iface, &amp;Vessel). Destroys whatever pilot sits in the seat: the machine calls it only when the
    /// seat holds the AI it saved.</summary>
    void RemoveAiPilot();
    /// <summary>Native (0x62FA40): seat+0x38 = <paramref name="source"/> (addref new, release old).</summary>
    void AssignSeat(GuardSlot source);
    /// <summary>Native (0x658470): notify the seat (argument *(seat+0x40), checked non-null).</summary>
    void NotifySeat();
    /// <summary>Native (0x62D0A0): copies the Vessel cell into the empty <paramref name="target"/> cell with a reference (an order's issuer or
    /// ordered vessel).</summary>
    void CopyVessel(GuardSlot target);
    /// <summary>Native (0x2DE4210): IssueOrder(<paramref name="order"/>, &amp;Issuer, &amp;Ordered, null ctx). IssueOrder releases and nulls BOTH cells on
    /// every path (P2-ORDERS.md 1); the ctx is only a UI object for a click sound and is null-checked (0x2DDAFF0).</summary>
    void IssueOrder(int order);
}

/// <summary>One row: JSONL event name, the TSV row text and the JSONL fields.</summary>
public sealed record GuardRow(string Event,string Text,IReadOnlyDictionary<string,string?> Fields);

/// <summary>
/// The phase-1 state machine (spec 4.6). Disarmed -&gt; (server consent) -&gt; Off -&gt; On -&gt; Off; Faulted is sticky (no native call after it).
/// Not thread-safe by itself: the adapter calls <see cref="Tick"/> and <see cref="OnCpv"/> under one lock; <see cref="OnCpv"/> re-entered
/// from inside a step (a CPV fired by our own AddAIPilot) is deferred to the end of that step.
/// </summary>
public sealed class GuardMachine(IGuardNative native,Action<GuardRow> sink)
{
    private long lastSeq=-1,onSince,journalMark,worldGoneMark;
    /// <summary>The highest world-gone count a CPV reported while a step was running (decided at the end of that step).</summary>
    private long cpvDeferredWorldGone;
    /// <summary>The Status.json view of the last evaluation, copied into every row (decimal flags; spec 4.7).</summary>
    private GuardStatus lastStatus=GuardStatus.Missing;
    private bool busy,cpvDeferred,threadWarned,inFaultOff;
    // Rules (owner decisions 4-6). autoEngaged: the current On was switched on by the rules (autoStep: such a step is running; both mark rows auto=1).
    private bool autoEngaged,autoStep,pendingDefensive;
    /// <summary>engagedAt: clock of the automatic ON. consumedAttack: the attack count an episode ended at (auto-ON attempted, operator acted,
    /// input abort, station). attackMark / stationMark: the counts at ON. seenAttack / seenAttackAt: the last attack line the machine saw.
    /// idleFrom: the player's idle time is counted from here at the earliest (episode start, hand-back).</summary>
    private long engagedAt,consumedAttack,attackMark,stationMark,seenAttack,seenAttackAt,idleFrom;
    private string? lastOrder;
    private string autoWait="";

    public GuardState State { get; private set; }=GuardState.Disarmed;
    /// <summary>The current On was switched on by the rules (auto-defend), not by the operator.</summary>
    public bool AutoEngaged=>autoEngaged;
    /// <summary>The last refusal / outcome reason (a short word), for /guard status.</summary>
    public string Reason { get; private set; }="";
    /// <summary>The last intent sequence the machine consumed (sent back on every poll).</summary>
    public long LastSeq=>lastSeq;

    /// <summary>Consent's first answer: its seq is the baseline (an intent stored before this process armed never runs).</summary>
    public void Baseline(long seq){if(seq>lastSeq)lastSeq=seq;}

    public void Tick(GuardInputs input)
    {
        if(State==GuardState.Faulted)return;
        try{Evaluate(input);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            // Spec 5: a managed exception turns the probe Faulted; one OFF attempt first when the AI may be in the seat.
            if(State==GuardState.On&&!inFaultOff)
            {
                inFaultOff=true;
                try{Off("exception-"+error.GetType().Name,"auto-off",input.Now);}catch(Exception again)when(again is not OutOfMemoryException){}
            }
            Fault("exception-"+error.GetType().Name);
        }
    }

    private void Evaluate(GuardInputs input)
    {
        lastStatus=input.Status;
        TrackAttacks(input);
        if(State==GuardState.Disarmed)
        {
            if(!input.Consent)return;
            State=GuardState.Off;Reason="armed";
            Row("armed-server","server consent received; Off",("state","Off"));
        }
        GuardIntent? intent=null;
        // The server restarted (its sequence starts again): re-baseline on its seq; that intent is not run.
        if(input.Intent is {} restarted&&restarted.Seq<lastSeq)
        {
            Row("rebaseline","server seq "+restarted.Seq+" below "+lastSeq+": baseline moved, intent not run",("seq",Text(restarted.Seq)),("previous",Text(lastSeq)));
            lastSeq=restarted.Seq;
        }
        if(input.Intent is {} offered&&offered.Seq>lastSeq&&offered.Verb.Length>0)
        {
            lastSeq=offered.Seq;
            if(offered.AgeMilliseconds>GuardProtocol.IntentMaxAgeMilliseconds)Refused(offered,"stale-intent");
            else{intent=offered;Row("intent","seq "+offered.Seq+" "+offered.Verb+(offered.Arg.Length>0?" "+offered.Arg:""),("seq",Text(offered.Seq)),("verb",offered.Verb),("arg",offered.Arg));}
        }
        else if(input.Intent is {} later&&later.Seq>lastSeq)lastSeq=later.Seq;
        // Death, respawn, reload, shutdown win over everything, also over a thread problem: abandoning makes no native call.
        if(State==GuardState.On&&WorldGoneReason(input.WorldGone) is {} lost)
        {
            if(intent is not null)Refused(intent,lost);
            Abandon(lost);return;
        }
        if(input.ThreadProblem is {} problem)
        {
            if(intent is not null)Refused(intent,"thread-"+problem);
            if(State==GuardState.On&&!threadWarned)
            {
                threadWarned=true;
                Row("thread","On, but the Update tick is off the bound CPV thread ("+problem+"): OFF only from the CPV observer",("problem",problem));
            }
            return;
        }
        if(State==GuardState.On)
        {
            var order=intent?.Verb==GuardProtocol.OrderVerb?intent:null;
            if(intent is {Verb:"on"})Refused(intent,"already-on");
            else if(intent is not null&&intent.Verb!="off"&&order is null)Refused(intent,"verb");
            // Death, respawn, reload, shutdown first (they win over flow, status, server-lost and the operator): the vessel is dying or being
            // rebuilt, so no RemoveAIPilot and no seat write.
            if(WorldGoneReason(input.WorldGone) is {} gone){Abandon(gone);return;}
            // Validation: a vessel that no longer resolves is abandoned without any vessel call.
            if(!native.ManagerReady()){if(order is not null)Refused(order,"manager-gone");Abandon("manager-gone");return;}
            if(!native.Resolves(GuardSlot.Vessel)){if(order is not null)Refused(order,"vessel-gone");Abandon("vessel-gone");return;}
            if(intent is {Verb:"off"}){consumedAttack=input.AttackCount;Off("operator","off",input.Now);return;}
            var trigger=AutoOffReason(input)??RuleOffReason(input);
            if(trigger is null)
            {
                var seat=native.CachedSeat();
                if(!seat.Found)trigger="seat-lost";
                else if(seat.Pilot!=native.Slot(GuardSlot.Ai))trigger="seat-changed";
            }
            if(trigger is not null)
            {
                // The helm goes back first; an order that arrived with the trigger is refused with the trigger's reason.
                if(order is not null)Refused(order,trigger);
                // Rule 4: a hand-back on attack keeps the attack episode (the player gets the delay from now, then the AI defends); every other
                // reason ends it, so the rules do not switch the AI straight back on.
                if(trigger=="attack")idleFrom=input.Now;else consumedAttack=input.AttackCount;
                Off(trigger,"auto-off",input.Now);
                return;
            }
            if(order is not null){pendingDefensive=false;Order(order,input);}
            else if(pendingDefensive)
            {
                // The rules' second step (the tick after the automatic ON): the Defensive order. Refused or failed: the helm goes back.
                pendingDefensive=false;
                if(IssueNamed(GuardProtocol.AutoOrder,null,input)){if(State==GuardState.On)Reason="auto-"+GuardProtocol.AutoOrder;}
                else if(State==GuardState.On){var why=Reason;consumedAttack=input.AttackCount;Off("auto-order-"+why,"auto-off",input.Now);}
            }
            return;
        }
        // Off
        if(intent is null){AutoDefend(input);return;}
        // The operator acts: the attack episode so far is theirs.
        consumedAttack=input.AttackCount;
        var block=OnBlock(input);
        switch(intent.Verb)
        {
            case "off":Refused(intent,"already-off");return;
            case "on" when intent.Arg is "" or "dry":On(intent.Arg=="dry",input,block);return;
            case GuardProtocol.OrderVerb:Refused(intent,"not-on");return;
            default:Refused(intent,"verb");return;
        }
    }

    /// <summary>While On: "world-gone" when a death / respawn / reload / shutdown line arrived since ON, else null.</summary>
    private string? WorldGoneReason(long worldGone)=>worldGone>worldGoneMark?"world-gone":null;

    /// <summary>While On: the first reason to give the helm back, or null. World gone (checked first: the caller abandons), flow, Status.json,
    /// the server dead-man, a trigger journal line.</summary>
    public string? AutoOffReason(GuardInputs input)
    {
        if(WorldGoneReason(input.WorldGone) is {} gone)return gone;
        if(input.Flow!=GuardProtocol.InGameFlow)return "flow";
        if(input.Status.Block is {} block)return "status-"+block;
        if(input.LastPollOk==0||input.Now-input.LastPollOk>GuardProtocol.DeadManMilliseconds)return "server-lost";
        if(input.JournalTriggers>journalMark)return "journal-"+GuardProtocol.Word(input.LastJournalTrigger??"event");
        return null;
    }

    /// <summary>A new attack line: a new episode starts (the idle clock restarts) when the previous one ended or its threat had lapsed.</summary>
    private void TrackAttacks(GuardInputs input)
    {
        if(input.AttackCount<=seenAttack)return;
        if(seenAttack<=consumedAttack||seenAttackAt==0||input.LastAttackAt-seenAttackAt>GuardProtocol.AttackWindowMilliseconds)
            idleFrom=input.LastAttackAt!=0?input.LastAttackAt:input.Now;
        seenAttack=input.AttackCount;seenAttackAt=input.LastAttackAt;
    }

    /// <summary>The threat of the last attack line is still on: within <see cref="GuardProtocol.AttackWindowMilliseconds"/> (at least the delay
    /// plus 5 s), or within
    /// <see cref="GuardProtocol.DangerWindowMilliseconds"/> while a fresh Status.json says IsInDanger.</summary>
    public static bool ThreatActive(GuardInputs input)
    {
        if(input.LastAttackAt==0)return false;
        var age=input.Now-input.LastAttackAt;
        // A delay longer than the window would never fire: the window is at least the delay plus 5 s.
        var window=Math.Max(GuardProtocol.AttackWindowMilliseconds,(input.Rules?.AutoDefendDelayMs??0)+5_000L);
        return age<=window
            ||input.Status.Fresh&&(input.Status.Flags&GuardProtocol.IsInDanger)!=0&&age<=GuardProtocol.DangerWindowMilliseconds;
    }

    /// <summary>
    /// While On, after the phase-1 auto-OFF reasons: the rules' reasons to give the helm back, or null. No rules served: null (phase-2 behaviour).
    /// Rule 5: an inbound station crossing since ON ("station"; any On, also the operator's). Abort on input: a guard the rules switched on goes Off on
    /// any player input after it engaged, or when input can no longer be read ("input", "input-unknown"). Rule 4: a new attack line while the
    /// operator's guard flies without a combat order hands the helm back ("attack"; an auto-engaged guard and aggressive / defensive / focus keep
    /// fighting).
    /// </summary>
    private string? RuleOffReason(GuardInputs input)
    {
        // The rules vanished from the poll (a malformed object) while the rules hold the helm: fail closed.
        if(input.Rules is not {} rules)return autoEngaged?"rules-lost":null;
        var attacked=input.AttackCount>attackMark;attackMark=input.AttackCount;
        if(rules.StationRadiusKm>0&&input.StationCrossings>stationMark)return "station";
        if(autoEngaged&&rules.AbortOnInput)
        {
            if(!input.InputKnown)return "input-unknown";
            if(input.LastInputAt>engagedAt)return "input";
        }
        if(rules.AutoDefend&&attacked&&!autoEngaged&&!GuardProtocol.CombatOrder(lastOrder))return "attack";
        return null;
    }

    /// <summary>
    /// While Off with no intent this tick: rule 4's automatic ON. All must hold: rules served with autoDefend; an attack episode not yet ended and its
    /// threat active; the input sampler runs and no player input for the delay (counted from the episode start or the hand-back at the earliest);
    /// the station proxy says Far (rule 5; Unknown counts as near) unless the radius is 0; no map open; the ON gate (flow, Status.json, server).
    /// One attempt per episode: a refused ON is not retried until a new attack line after it. A waiting reason is logged when it changes.
    /// </summary>
    private void AutoDefend(GuardInputs input)
    {
        if(input.Rules is not {AutoDefend:true} rules||input.AttackCount<=consumedAttack||!ThreatActive(input)){autoWait="";return;}
        var wait=!input.InputKnown?"input-unknown"
            :input.Now-Math.Max(input.LastInputAt,idleFrom)<rules.AutoDefendDelayMs?"input"
            :rules.StationRadiusKm>0&&input.Station!=GuardStation.Far?"station-"+input.Station.ToString().ToLowerInvariant()
            :GuardProtocol.MapFocus(input.Status.GuiFocus)?"map"
            :OnBlock(input);
        if(wait is not null)
        {
            if(wait!=autoWait)Row("auto-wait","auto-defend waits: "+wait,("reason",wait),("auto","1"));
            autoWait=wait;return;
        }
        autoWait="";consumedAttack=input.AttackCount;
        autoStep=true;
        try
        {
            Row("auto-defend","attack "+Text(input.AttackCount)+", no input for "+Text(input.Now-Math.Max(input.LastInputAt,idleFrom))+" ms: ON, then "+GuardProtocol.AutoOrder,
                ("attackCount",Text(input.AttackCount)),("delayMs",Text(rules.AutoDefendDelayMs)),("station",input.Station.ToString()),("auto","1"));
            On(false,input,null);
        }
        finally{autoStep=false;}
        if(State==GuardState.On){autoEngaged=true;engagedAt=input.Now;pendingDefensive=true;Reason="auto-on";}
    }

    /// <summary>While Off: why ON is refused now, or null.</summary>
    public static string? OnBlock(GuardInputs input)
    {
        if(input.Flow!=GuardProtocol.InGameFlow)return "flow";
        if(input.Status.Block is {} block)return "status-"+block;
        if(input.LastPollOk==0||input.Now-input.LastPollOk>GuardProtocol.DeadManMilliseconds)return "server-lost";
        return null;
    }

    /// <summary>The CPV observer saw 0x2556830 (vessel re-creation) on the engine's thread, before the original runs: hand the helm back first.</summary>
    /// <param name="worldGone">The poller's current <see cref="GuardInputs.WorldGone"/> count: a CPV after death or a reload abandons.</param>
    public void OnCpv(long now,long worldGone=0)
    {
        // Inside one of our own steps (a CPV fired by our AddAIPilot / RemoveAIPilot): decided at the end of the step.
        if(busy)
        {
            cpvDeferred=true;cpvDeferredWorldGone=Math.Max(cpvDeferredWorldGone,worldGone);
            Row("cpv-deferred","CPV fired inside a guard step; OFF (or ABANDON after a world-gone line) follows the step if the guard is On",
                ("worldGone",Text(worldGone)));
            return;
        }
        if(State!=GuardState.On)return;
        if(WorldGoneReason(worldGone) is {} gone){Abandon("cpv-"+gone);return;}
        try{Off("cpv","auto-off",now);}
        catch(Exception error)when(error is not OutOfMemoryException){Fault("exception-"+error.GetType().Name);}
    }

    private void On(bool dry,GuardInputs input,string? block)
    {
        if(block is not null){Refuse("on",block);return;}
        if(!native.ManagerReady()){Refuse("on","no-manager");return;}
        // Off never holds references; a leftover cell is a bug: forget it rather than release a handle of unknown age.
        foreach(var slot in Enum.GetValues<GuardSlot>())if(native.Slot(slot)!=0){Row("leftover","cell "+slot+" was not empty; forgotten",("slot",slot.ToString()));native.Forget(slot);}
        cpvDeferred=false;cpvDeferredWorldGone=0;busy=true;
        try
        {
            GuardSeat seat;
            try
            {
                Call("current-vessel");
                if(!native.CurrentVessel()){Refuse("on","no-vessel");return;}
                if(!native.Resolves(GuardSlot.Vessel)){ReleaseAll();Refuse("on","vessel-unresolved");return;}
                Call("vessel-class");
                var kind=native.VesselClass();
                if(kind!=1){ReleaseAll();Refuse("on","class-"+kind.ToString(CultureInfo.InvariantCulture));return;}
                Call("seat-lookup");
                seat=native.Seat();
                var problem=!seat.Found?"no-seat":!seat.Local?"seat-not-local":!seat.CanNotify?"seat-no-notify":null;
                if(problem is not null){ReleaseAll();Refuse("on",problem);return;}
                // Live 2026-11-12 (334925): while the commander flies the ship the seat's pilot handle is EMPTY; RemoveAIPilot (0x2589740)
                // itself writes the empty handle back. So an empty seat is the normal player state: nothing to hold, OFF restores "empty".
                // A non-empty seat (some other pilot) keeps the old path: hold it with a reference and put it back on OFF.
                if(seat.Pilot!=0)
                {
                    Call("copy-player");
                    native.CopySeatPilot(GuardSlot.Player);
                    if(native.Slot(GuardSlot.Player)!=seat.Pilot||!native.Resolves(GuardSlot.Player)){ReleaseAll();Refuse("on","player-unresolved");return;}
                }
            }
            catch(GuardRefusal refusal){ReleaseAll();Refuse("on",refusal.Reason);return;}
            var held=seat.Pilot!=0;
            Row("on.saved","class 1, seat found, local, "+(held?"player pilot held":"seat empty (player flies)"),("dry",dry?"1":"0"),("vesselClass","1"),
                ("seatLocal","1"),("seatPilot",held?"held":"empty"),("playerResolves",held?"1":"-"));
            if(dry)
            {
                ReleaseAll();Reason="dry-ok";
                Row("on.dry","dry run: would call add-ai-pilot now; nothing changed",("state","Off"));
                return;
            }
            Call("add-ai-pilot");
            native.AddAiPilot();
            var after=native.CachedSeat();
            var player=native.Slot(GuardSlot.Player);
            if(!after.Found){Fault("on-seat-lost");return;}
            // Our held player pilot must still be a live entity (F1): if not, nothing is written back and nothing more is called.
            if(player!=0&&!native.Resolves(GuardSlot.Player)){Fault("player-lost");return;}
            // Empty seat before and after (player==0): AddAIPilot did nothing; nothing to undo.
            if(after.Pilot==player)
            {
                ReleaseAll();Refuse("on","add-noop");return;
            }
            if(after.Pilot==0)
            {
                // AddAIPilot left the seat empty (the crash path): put the player back before anything else runs.
                Refill(after);
                if(State==GuardState.Faulted)return;
                if(native.CachedSeat().Pilot!=player){Fault("verify");return;}
                ReleaseAll();Refuse("on","add-empty");return;
            }
            Call("copy-ai");
            try{native.CopySeatPilot(GuardSlot.Ai);}
            catch(GuardRefusal refusal){Fault("on-"+refusal.Reason);return;}
            State=GuardState.On;Reason="applied";onSince=input.Now;journalMark=input.JournalTriggers;worldGoneMark=input.WorldGone;threadWarned=false;
            attackMark=input.AttackCount;stationMark=input.StationCrossings;lastOrder=null;autoEngaged=false;pendingDefensive=false;
            Row("on.applied","AI pilot in the seat; "+(player!=0?"player pilot held":"seat was empty"),("state","On"),("aiResolves",native.Resolves(GuardSlot.Ai)?"1":"0"),
                ("playerResolves",native.Resolves(GuardSlot.Player)?"1":"0"));
        }
        finally{busy=false;}
        AfterStep("on",input);
    }

    /// <summary>A CPV that fired inside our own step (deferred by <see cref="OnCpv"/>): OFF, or ABANDON after a world-gone line, now.</summary>
    private void AfterStep(string step,GuardInputs input)
    {
        if(cpvDeferred&&State==GuardState.On)
        {
            cpvDeferred=false;
            if(WorldGoneReason(Math.Max(cpvDeferredWorldGone,input.WorldGone)) is {} gone)Abandon("cpv-during-"+step+"-"+gone);
            else Off("cpv-during-"+step,"auto-off",input.Now);
        }
        cpvDeferred=false;cpvDeferredWorldGone=0;
    }

    /// <summary>
    /// Phase 2 ORDER (only On, after the world-gone / manager / vessel / auto-OFF / seat checks of Evaluate): the name goes through the
    /// whitelist <see cref="GuardProtocol.Orders"/>; two fresh copies of the Vessel cell (issuer and ordered vessel: the commander's own ship,
    /// P2-ORDERS.md 3), then IssueOrder 0x2DE4210(n, &amp;issuer, &amp;ordered, null). IssueOrder releases and nulls both cells itself; a cell still
    /// holding a handle afterwards (not expected) is released by us. A refusal before the call releases the copies taken. State stays On.
    /// </summary>
    private void Order(GuardIntent intent,GuardInputs input)=>IssueNamed(intent.Arg,intent,input);

    /// <summary>One order by name: the operator's (<paramref name="intent"/> set: refusals carry its seq) or the rules' Defensive order (null: no seq,
    /// rows auto=1; the server's sequence is never touched). True when IssueOrder was called.</summary>
    private bool IssueNamed(string name,GuardIntent? intent,GuardInputs input)
    {
        void No(string reason){if(intent is not null)Refused(intent,reason);else Refuse(GuardProtocol.OrderVerb,reason);}
        if(!GuardProtocol.Orders.TryGetValue(name,out var number)){No("order-name");return false;}
        foreach(var slot in OrderSlots)if(native.Slot(slot)!=0){Row("leftover","cell "+slot+" was not empty; forgotten",("slot",slot.ToString()));native.Forget(slot);}
        var numberText=number.ToString(CultureInfo.InvariantCulture);
        cpvDeferred=false;cpvDeferredWorldGone=0;busy=true;
        try
        {
            try
            {
                Call("copy-issuer");
                native.CopyVessel(GuardSlot.Issuer);
                Call("copy-ordered");
                native.CopyVessel(GuardSlot.Ordered);
                if(native.Slot(GuardSlot.Issuer)==0||native.Slot(GuardSlot.Ordered)==0){ReleaseCells(OrderSlots);No("order-copy");return false;}
                Call("issue-order",("order",name),("orderNumber",numberText));
                native.IssueOrder(number);
            }
            catch(GuardRefusal refusal){ReleaseCells(OrderSlots);No(refusal.Reason);return false;}
            var consumed=native.Slot(GuardSlot.Issuer)==0&&native.Slot(GuardSlot.Ordered)==0;
            if(!consumed)ReleaseCells(OrderSlots);
            var seat=native.CachedSeat();
            Reason="order-"+name;lastOrder=name;
            Row("order",name+" "+numberText+" issued (issuer = ordered = own ship)"+(consumed?"":"; cells were not consumed, released"),("seq",intent is null?"-":Text(intent.Seq)),
                ("order",name),("orderNumber",numberText),("consumed",consumed?"1":"0"),("aiInSeat",seat.Found&&seat.Pilot==native.Slot(GuardSlot.Ai)?"1":"0"),
                ("vesselResolves",native.Resolves(GuardSlot.Vessel)?"1":"0"));
        }
        finally{busy=false;}
        AfterStep("order",input);
        return true;
    }

    private static readonly GuardSlot[] OrderSlots=[GuardSlot.Issuer,GuardSlot.Ordered];

    /// <summary>
    /// OFF (spec 4.6): the seat decides. Our AI: RemoveAIPilot, then the held player pilot back with assign + notify. Empty: assign + notify only.
    /// The player already: nothing. Anything else: Faulted without a write (main menu restores; RemoveAIPilot would destroy an unknown pilot).
    /// Then seat+0x38 must equal the held player pilot; the cells are released.
    /// </summary>
    private void Off(string reason,string kind,long now)
    {
        // The world is gone (the CPV of a teardown, a journal trigger after death): ABANDON, never a vessel call.
        if(!native.ManagerReady()){Abandon(reason+"-manager-gone");return;}
        if(!native.Resolves(GuardSlot.Vessel)){Abandon(reason+"-vessel-gone");return;}
        busy=true;
        try
        {
            Row(kind,reason+" after "+Text(Math.Max(0,now-onSince))+" ms",("reason",reason),("onMs",Text(Math.Max(0,now-onSince))));
            GuardSeat seat;
            try{Call("seat-lookup");seat=native.Seat();}
            catch(GuardRefusal refusal){Fault("off-"+refusal.Reason);return;}
            if(!seat.Found){Fault("off-no-seat");return;}
            var ai=native.Slot(GuardSlot.Ai);var player=native.Slot(GuardSlot.Player);
            string outcome;
            if(ai!=0&&seat.Pilot==ai)
            {
                Call("remove-ai-pilot");
                native.RemoveAiPilot();
                var after=native.CachedSeat();
                if(!after.Found){Fault("off-seat-lost");return;}
                // Empty-seat ON (player==0): RemoveAIPilot leaving the seat empty IS the restore; with a held pilot, put it back.
                if(after.Pilot==0&&player!=0){Refill(after);if(State==GuardState.Faulted)return;}
                else if(after.Pilot!=player){Fault("off-after-remove");return;}
                outcome="off.restored";
            }
            else if(seat.Pilot==player)outcome="off.already";
            else if(seat.Pilot==0){Refill(seat);if(State==GuardState.Faulted)return;outcome="off.refilled";}
            else{Fault("seat-foreign");return;}
            var check=native.CachedSeat();
            if(!check.Found||check.Pilot!=player){Fault("verify");return;}
            ReleaseAll();
            State=GuardState.Off;Reason=reason;EndAuto();
            Row(outcome,"player pilot in the seat ("+reason+")",("state","Off"),("reason",reason));
        }
        catch(GuardRefusal refusal){Fault("off-"+refusal.Reason);}
        finally{busy=false;}
    }

    /// <summary>Assign the held player pilot into the empty seat, then notify (skipped, and Faulted, when the notify object is missing).</summary>
    private void Refill(GuardSeat seat)
    {
        // Never write a handle whose entity is gone into the seat.
        if(!native.Resolves(GuardSlot.Player)){Fault("player-lost");return;}
        Call("assign-seat");
        native.AssignSeat(GuardSlot.Player);
        if(!seat.CanNotify){Fault("no-notify");return;}
        Call("notify-seat");
        native.NotifySeat();
    }

    /// <summary>The vessel is gone (death, teardown): no vessel call; the references are forgotten (released into a pool that may be gone = crash).</summary>
    private void Abandon(string reason)
    {
        foreach(var slot in Enum.GetValues<GuardSlot>())native.Forget(slot);
        State=GuardState.Off;Reason=reason;EndAuto();
        Row("abandoned",reason+": references forgotten, no native call",("state","Off"),("reason",reason));
    }

    private void Fault(string reason)
    {
        foreach(var slot in Enum.GetValues<GuardSlot>())native.Forget(slot);
        State=GuardState.Faulted;Reason=reason;EndAuto();
        Row("faulted",reason+": no further native call in this process; restore by the main menu",("state","Faulted"),("reason",reason));
    }

    /// <summary>The guard left On (OFF, abandon, fault): the rules' engagement ends with it.</summary>
    private void EndAuto(){autoEngaged=false;pendingDefensive=false;}

    private void ReleaseAll()=>ReleaseCells([GuardSlot.Ordered,GuardSlot.Issuer,GuardSlot.Ai,GuardSlot.Player,GuardSlot.Vessel]);

    private void ReleaseCells(GuardSlot[] slots)
    {
        foreach(var slot in slots)
        {
            if(native.Slot(slot)==0)continue;
            Call("release-"+slot.ToString().ToLowerInvariant());
            native.Release(slot);
        }
    }

    private void Refuse(string what,string reason){Reason=reason;Row("refused",what+" "+reason,("verb",what),("reason",reason),("state",State.ToString()));}
    private void Refused(GuardIntent intent,string reason){Reason=reason;Row("refused","seq "+intent.Seq+" "+intent.Verb+" "+reason,("seq",Text(intent.Seq)),("verb",intent.Verb),("reason",reason),("state",State.ToString()));}
    /// <summary>The row written BEFORE a native call.</summary>
    private void Call(string step,params (string Key,string? Value)[] extra)
        =>Row("call",step+(extra.Length>0?" "+string.Join(" ",extra.Select(pair=>pair.Value)):""),[("step",step),("state",State.ToString()),..extra]);

    private void Row(string eventName,string text,params (string Key,string? Value)[] fields)
    {
        var map=new Dictionary<string,string?>
        {
            ["state"]=State.ToString(),["auto"]=autoStep||autoEngaged?"1":"0",["statusFresh"]=lastStatus.Fresh?"1":"0",
            ["flags"]=lastStatus.Flags.ToString(CultureInfo.InvariantCulture),["flags2"]=lastStatus.Flags2.ToString(CultureInfo.InvariantCulture)
        };
        foreach(var (key,value) in fields)map[key]=value;
        sink(new(eventName,NativeGuardProbe.RowTag+"\t"+eventName+"\t"+text.Replace('\t',' ').Replace('\n',' '),map));
    }
    private static string Text(long value)=>value.ToString(CultureInfo.InvariantCulture);
}
