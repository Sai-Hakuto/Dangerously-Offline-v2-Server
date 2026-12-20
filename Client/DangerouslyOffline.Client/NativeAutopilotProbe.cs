using System.Globalization;
using System.Text.Json;

namespace DangerouslyOffline.Client;

/// <summary>
/// Autopilot probe (TEST only; client build 334925): the game's own "Tutorial Cruise duty" flies the commander's ship in supercruise toward the
/// destination the game has locked. Static evidence (EDO-autopilot-scratch/REPORT.md): the Apex taxi brain AITaxi (state 0 at 0xB7E570) cruises
/// with exactly one call, GroupDuties interface slot 0xE0 = SetTutorialCruise 0xEEF2A0, and ends it with slot 0xE8 = Clear 0xEAD1A0. The
/// GroupDuties component (type-id cell 0x5F44C98, BSS, read at use time) is the vessel's duty list; its interface vtable is 0x5165E08 (element
/// ctor 0xE87C00 stores it at +0x58; every slot does this-0x58). The duty reads the target from the nav-destination component 0x5F44D04, so the
/// probe never sets a target natively: it requires Status.json Destination to equal the server's "target" before it calls anything.
/// <para>The probe rides on the guard probe (<see cref="NativeGuardProbe"/>): its CPV thread binding, the vessel-manager capture and the pinned
/// component lookup (<see cref="NativeGuardProbe.LookupVariable"/>). This type holds the pure parts (gate, pins, intent and Status parsing, the
/// machine); the in-process adapter is OfflineRuntime NativeGuardHooks.Autopilot.</para>
/// </summary>
public static class NativeAutopilotProbe
{
    /// <summary>"1" arms the probe in the game (TEST launch profile only); the server setting of the same name answers <see cref="Route"/>.</summary>
    public const string Variable="EDO_AUTOPILOT_PROBE";
    public const string RowTag="NATIVE_AUTOPILOT";
    public const string Component="native.autopilot";
    public const string Route="/2.0/elite/edo/autopilotprobe";
    public const int Schema=1;

    /// <summary>GroupDuties interface vtable (334925 RVA) and its type-id cell (BSS: zero in the file, set by the engine at start).</summary>
    public const int DutiesTableRva=0x5165E08,DutiesTypeIdRva=0x5F44C98;
    public const int SetCruiseSlot=0xE0,ClearCruiseSlot=0xE8,TypeIdSlot=0x0;

    /// <summary>A function the probe calls (or checks) through a GroupDuties vtable slot. Prologues (32 bytes) read 2026-11-14 from
    /// <RE work folder>/EliteDangerous64-334925.exe and equal in game-library/2026.10.23.334925 (SHA ed5a8f8c...).</summary>
    public sealed record Pin(string Label,int Rva,string Prologue,int TableSlot)
    {
        public byte[] ExpectedBytes()=>Convert.FromHexString(Prologue);
    }

    public static IReadOnlyList<Pin> Pins { get; }=
    [
        // 0xEB9BC0: *out = [0x5F44C98]; return out (the interface's type-id getter: proves the vtable belongs to GroupDuties).
        new("duties-type-id",0xEB9BC0,"8b05d2b008058902488bc2c3cccccccc8b057a5607058902488bc2c3cccccccc",TypeIdSlot),
        // 0xEEF2A0 SetTutorialCruise: owned+alive vessel and an empty +0x168 slot -> new duty 0x250 (ctor 0xDE1360); else nothing.
        new("set-cruise",0xEEF2A0,"40534883ec20488bd9488b49c8488b01ff5020488bc8e815a475ff85c0747248",SetCruiseSlot),
        // 0xEAD1A0 ClearTutorialCruise: owned vessel -> (+0xF0)->vtbl[0x18](0), destroys +0x168 (a null slot is fine).
        new("clear-cruise",0xEAD1A0,"40534883ec20488bd9488b49c8488b01ff5020488bc8e815c579ff85c0743048",ClearCruiseSlot),
    ];

    public static bool Enabled(string? value)=>value=="1";

    public sealed record Plan(bool Install,string? Refusal)
    {
        public static Plan Off { get; }=new(false,null);
    }

    /// <summary>
    /// Gates, in order: the switch is exactly "1"; the guard probe's machine exists in this process (<paramref name="guardMissing"/> null: the CPV
    /// observer, the server bridge and the profile folder are present; it owns the CPV thread, the manager capture and the lookup pin); the exe hash
    /// is 334925's; every pinned prologue matches; every GroupDuties vtable slot points at its pinned function.
    /// </summary>
    /// <param name="guardMissing">Null when the guard machine was created; else what it lacks ("guard-probe-off", "cpv-observer", "no-bridge",
    /// "no-profile", or the guard's own refusal).</param>
    public static Plan Decide(string? switchValue,string? guardMissing,string? executableSha256,Func<int,int,byte[]?> readCode,Func<int,long?> readPointerRva)
    {
        ArgumentNullException.ThrowIfNull(readCode);ArgumentNullException.ThrowIfNull(readPointerRva);
        if(!Enabled(switchValue))return Plan.Off;
        if(guardMissing is not null)return new(false,"guard-"+guardMissing);
        if(!string.Equals(executableSha256,NativeClientBuild.CurrentHash,StringComparison.Ordinal))return new(false,"build");
        foreach(var pin in Pins)
        {
            byte[]? actual;
            try{actual=readCode(pin.Rva,32);}catch{return new(false,"unreadable\t"+pin.Label);}
            if(actual is null||!actual.AsSpan().SequenceEqual(pin.ExpectedBytes()))return new(false,"prologue\t"+pin.Label);
            long? target;
            try{target=readPointerRva(DutiesTableRva+pin.TableSlot);}catch{return new(false,"vtable\t"+pin.Label);}
            if(target!=pin.Rva)return new(false,"vtable\t"+pin.Label);
        }
        return new(true,null);
    }

    /// <summary>The server's answer: {"schema":1,"boot":n,"seq":n,"verb":"fly|stop|","arg":"dry|live|","target":"...","ageMs":n}; null unless
    /// schema 1. "boot" identifies the server process (its seq restarts at 1 with a new boot); absent = 0.</summary>
    public static AutopilotIntent? ParseIntent(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json);
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("schema",out var schema)||!schema.TryGetInt32(out var version)||version!=Schema)return null;
            if(!root.TryGetProperty("seq",out var seqElement)||!seqElement.TryGetInt64(out var seq)||seq<0)return null;
            string Text(string name)=>root.TryGetProperty(name,out var element)&&element.ValueKind==JsonValueKind.String?element.GetString()??"":"";
            var age=root.TryGetProperty("ageMs",out var ageElement)&&ageElement.TryGetInt64(out var ms)?ms:0;
            var boot=root.TryGetProperty("boot",out var bootElement)&&bootElement.TryGetInt64(out var bootValue)?bootValue:0;
            return new(seq,GuardProtocol.Word(Text("verb")),GuardProtocol.Word(Text("arg")),NormalizeTarget(Text("target")),Math.Max(0,age),boot);
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){return null;}
    }

    /// <summary>Trimmed, at most 64 characters, control characters dropped. Empty = no target.</summary>
    public static string NormalizeTarget(string? text)
    {
        if(string.IsNullOrWhiteSpace(text))return "";
        var kept=new string(text.Trim().Where(c=>!char.IsControl(c)).Take(64).ToArray());
        return kept.Trim();
    }

    /// <summary>Status.json Destination {System, Body, Name} (journal manual), or null when absent or malformed.</summary>
    public static AutopilotDestination? ParseDestination(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json);
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("Destination",out var destination)||destination.ValueKind!=JsonValueKind.Object)return null;
            long system=destination.TryGetProperty("System",out var s)&&s.TryGetInt64(out var sv)?sv:0;
            int? body=destination.TryGetProperty("Body",out var b)&&b.TryGetInt32(out var bv)?bv:null;
            var name=destination.TryGetProperty("Name_Localised",out var local)&&local.ValueKind==JsonValueKind.String?local.GetString()
                :destination.TryGetProperty("Name",out var n)&&n.ValueKind==JsonValueKind.String?n.GetString():null;
            var raw=destination.TryGetProperty("Name",out var r)&&r.ValueKind==JsonValueKind.String?r.GetString()??"":"";
            return new(system,body,NormalizeTarget(name),NormalizeTarget(raw));
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException){return null;}
    }

    /// <summary>A number names Destination.Body (the system-local body id; stations have one too); text names Destination.Name (raw or localised,
    /// case-insensitive). Empty target or no destination: false.</summary>
    public static bool TargetMatches(string target,AutopilotDestination? destination)
    {
        if(destination is null||target.Length==0)return false;
        if(int.TryParse(target,NumberStyles.None,CultureInfo.InvariantCulture,out var body))return destination.Body==body;
        return string.Equals(target,destination.Name,StringComparison.OrdinalIgnoreCase)||string.Equals(target,destination.RawName,StringComparison.OrdinalIgnoreCase);
    }

    public static string SkipRow(string reason)=>RowTag+"\tskip\t"+reason;

    /// <summary>
    /// The order of the pre-call checks of every native operation (the runtime's reads behind <see cref="IDutiesReads"/>): manager ready, our
    /// vessel cell empty, then the current vessel is copied into the cell (released in finally, whatever happens next); the vessel resolves and
    /// is a ship (class 1); the component-lookup target equals the guard's pin; the type id is non-zero; the lookup returns a component whose
    /// vtable is <see cref="DutiesTableRva"/> and whose slots still hold the pins. Only then <paramref name="use"/> runs with the interface.
    /// Every failed check throws <see cref="GuardRefusal"/> before the next step.
    /// </summary>
    public static void WithDuties(IDutiesReads reads,Action<nint> use)
    {
        ArgumentNullException.ThrowIfNull(reads);ArgumentNullException.ThrowIfNull(use);
        Require(reads.ManagerReady(),"no-manager");
        Require(reads.CellEmpty(),"cell-busy");
        reads.LoadCurrentVessel();
        try
        {
            Require(reads.VesselResolves(),"vessel-unresolved");
            Require(reads.VesselClass()==1,"not-a-ship");
            if(reads.LookupRefusal() is {} refusal)throw new GuardRefusal(refusal);
            var typeId=reads.TypeId();
            Require(typeId!=0,"type-id-zero");
            var duties=reads.LookupDuties(typeId);
            Require(duties!=0,"no-duties");
            Require(reads.ObjectTableRva(duties)==DutiesTableRva,"duties-vtable");
            foreach(var pin in Pins)Require(reads.TableSlotRva(DutiesTableRva+pin.TableSlot)==pin.Rva,"duties-slot-"+pin.Label);
            use(duties);
        }
        finally{reads.ReleaseVessel();}
    }
    private static void Require(bool condition,string reason){if(!condition)throw new GuardRefusal(reason);}
}

/// <summary>The runtime's reads and the two read-only native steps <see cref="NativeAutopilotProbe.WithDuties"/> needs, in its order.</summary>
public interface IDutiesReads
{
    bool ManagerReady();
    bool CellEmpty();
    /// <summary>Native: vessel manager slot 0x68 (kind 3) copies the current vessel's handle into our cell.</summary>
    void LoadCurrentVessel();
    bool VesselResolves();
    int VesselClass();
    /// <summary>Null when the container's slot-0 lookup target equals the guard's pin (NativeGuardProbe.LookupRefusal), else the refusal.</summary>
    string? LookupRefusal();
    uint TypeId();
    /// <summary>Native: the pinned component lookup (container, typeId).</summary>
    nint LookupDuties(uint typeId);
    long? ObjectTableRva(nint component);
    long? TableSlotRva(int rva);
    /// <summary>Native: handle release of our cell when it holds a handle; always leaves the cell empty.</summary>
    void ReleaseVessel();
}

/// <param name="Verb">"fly", "stop" or "" (nothing requested yet).</param>
/// <param name="Arg">FLY: "dry" (checks and rows only) or "live" (calls SetTutorialCruise).</param>
/// <param name="Target">The destination the owner named (/autopilot target): a body id or a destination name.</param>
/// <param name="Boot">The server process's boot id (0 = not sent): a change means a restarted server whose seq starts again.</param>
public sealed record AutopilotIntent(long Seq,string Verb,string Arg,string Target,long AgeMilliseconds,long Boot=0);

public sealed record AutopilotDestination(long System,int? Body,string Name,string RawName);

public enum AutopilotState{Disarmed,Idle,Cruising,Faulted}

/// <summary>The native side, behind an interface so the machine is tested without a game. Each member checks what it relies on and throws
/// <see cref="GuardRefusal"/> before calling anything when a check fails.</summary>
public interface IAutopilotNative
{
    /// <summary>Resolves the current vessel's GroupDuties interface and verifies its vtable and slots; throws on any mismatch. Calls no game
    /// function except the vessel lookup and the pinned component lookup (both read-only).</summary>
    void Resolve();
    void SetCruise();
    void ClearCruise();
}

/// <param name="ThreadProblem">Null when the current thread is the guard's bound CPV thread.</param>
/// <param name="StatusFresh">Status.json was read within <see cref="GuardProtocol.StatusStaleMilliseconds"/>.</param>
/// <param name="LastPollOk">Clock time of the last 200 from the server; 0 = never.</param>
/// <param name="InputKnown">The input sampler works; <paramref name="LastInputAt"/> is the clock of the newest physical input.</param>
/// <param name="WorldGone">Monotonic count of Died/Resurrect/LoadGame/Shutdown journal lines (the autopilot's own journal tail).</param>
/// <param name="ThreadId">The native id of the thread running this tick.</param>
/// <param name="JournalFresh">The autopilot's own journal tail read the journal folder recently: <paramref name="WorldGone"/> is live.</param>
/// <param name="GuardOn">The guard's AI pilot holds the helm (/guard on): two controllers would fight, so the autopilot refuses and ends.</param>
public sealed record AutopilotInputs(long Now,string? ThreadProblem,string Flow,bool StatusFresh,long Flags,long Flags2,AutopilotDestination? Destination,
    AutopilotIntent? Intent,bool Consent,long LastPollOk,bool InputKnown,long LastInputAt,long WorldGone,uint ThreadId=0,bool JournalFresh=true,bool GuardOn=false);

/// <summary>
/// Disarmed -> (consent) Idle -> (fly live, all checks) Cruising -> (stop, input, drop, target change, stale status, lost server, world gone,
/// leaving the game) Idle. Faulted is sticky: a native call threw something other than a refusal. Every native call is preceded by a row.
/// </summary>
public sealed class AutopilotMachine(IAutopilotNative native,Action<GuardRow> emit)
{
    /// <summary>Input this soon after our own SetCruise is not counted (the key press that sent the chat line is older anyway).</summary>
    public const long InputGraceMilliseconds=300;
    /// <summary>A clear that cannot run on a safe thread for this long gives up: Faulted ("thread-lost"), nothing is called again in this process;
    /// the duty then lives until the vessel is rebuilt (relog). Visible in /autopilot status and the native.autopilot log.</summary>
    public const long ThreadLostMilliseconds=10_000;
    public AutopilotState State{get;private set;}=AutopilotState.Disarmed;
    public string Reason{get;private set;}="";
    public long LastSeq{get;private set;}=-1;
    private long startedAt,baselineWorldGone;
    /// <summary>A stop (or a new request) seen while cruising: kept until the clear ran, since its seq is consumed at once.</summary>
    private string? pendingReason;
    private string target="";
    private long lastBoot,threadBlockedSince;
    /// <summary>The thread SetTutorialCruise ran on (it was the guard's bound CPV thread then).</summary>
    private uint flyThread;

    public void Tick(AutopilotInputs input)
    {
        if(State==AutopilotState.Faulted)return;
        if(State==AutopilotState.Disarmed)
        {
            if(!input.Consent)return;
            State=AutopilotState.Idle;baselineWorldGone=input.WorldGone;
            // The intent present at consent is old (typed before this game ran): never run it.
            LastSeq=input.Intent?.Seq??0;lastBoot=input.Intent?.Boot??0;
            Row("consent","seq="+LastSeq.ToString(CultureInfo.InvariantCulture));
        }
        // A new server boot id: the server restarted and its seq starts again at 1, so every intent of the new boot is new (the age rule still
        // drops stale ones). Without a boot id (0), a seq below the last one seen is the same sign: rebaseline without running it.
        // While cruising either one ends the run.
        if(input.Intent is {} next)
        {
            if(next.Boot!=0&&lastBoot!=0&&next.Boot!=lastBoot)
            {
                LastSeq=0;Row("rebaseline","boot\tseq="+next.Seq.ToString(CultureInfo.InvariantCulture));
                if(State==AutopilotState.Cruising)pendingReason??="server-restarted";
            }
            else if(next.Seq<LastSeq)
            {
                LastSeq=next.Seq;Row("rebaseline","seq="+LastSeq.ToString(CultureInfo.InvariantCulture));
                if(State==AutopilotState.Cruising)pendingReason??="server-restarted";
            }
            if(next.Boot!=0)lastBoot=next.Boot;
        }
        if(State==AutopilotState.Cruising){Watch(input);return;}
        if(input.Intent is not {} intent||intent.Seq<=LastSeq)return;
        LastSeq=intent.Seq;
        if(intent.AgeMilliseconds>GuardProtocol.IntentMaxAgeMilliseconds){Refuse(intent,"intent-old");return;}
        switch(intent.Verb)
        {
            case "stop":Row("stop.idle","seq="+intent.Seq.ToString(CultureInfo.InvariantCulture));Reason="stopped";return;
            case "fly":Fly(intent,input);return;
            default:Refuse(intent,"verb");return;
        }
    }

    private void Fly(AutopilotIntent intent,AutopilotInputs input)
    {
        if(Block(input,intent.Target,starting:true) is {} blocked){Refuse(intent,blocked);return;}
        var dry=intent.Arg!="live";
        try
        {
            Row("call","resolve\tseq="+intent.Seq.ToString(CultureInfo.InvariantCulture));
            native.Resolve();
        }
        catch(GuardRefusal refusal){Refuse(intent,refusal.Reason);return;}
        catch(Exception error){Fault("resolve-"+error.GetType().Name);return;}   // nothing was started: Faulted holds no duty
        if(dry){Reason="dry-ok";Row("fly.dry","would call GroupDuties+0xE0 (0xEEF2A0) toward "+Describe(input.Destination));return;}
        Row("call","set-cruise\tseq="+intent.Seq.ToString(CultureInfo.InvariantCulture)+"\ttarget="+Describe(input.Destination));
        string? failed=null;
        try{native.SetCruise();}
        catch(GuardRefusal refusal){Refuse(intent,refusal.Reason);return;}   // thrown by a pre-call check: nothing was started
        catch(Exception error){failed="set-failed-"+error.GetType().Name;}
        // From here the duty may be live (also after an unexpected exception at or after the call): Cruising, so every ending clears it.
        State=AutopilotState.Cruising;startedAt=input.Now;target=intent.Target;Reason=failed??"cruising";baselineWorldGone=input.WorldGone;
        pendingReason=failed;flyThread=input.ThreadId;threadBlockedSince=0;
        Row(failed is null?"fly.applied":"fly.failed","seq="+intent.Seq.ToString(CultureInfo.InvariantCulture)+(failed is null?"":"\t"+failed));
    }

    private void Watch(AutopilotInputs input)
    {
        // World gone (death, respawn, reload, shutdown): the vessel and its duty die with it; no call on a dying vessel.
        if(input.WorldGone!=baselineWorldGone){Abandon("world-gone");return;}
        if(input.Intent is {} intent&&intent.Seq>LastSeq){LastSeq=intent.Seq;pendingReason??=intent.Verb=="stop"?"stop":"new-intent";}
        var reason=pendingReason;
        reason??=input.Flow!=GuardProtocol.InGameFlow?"left-game"
            :!input.JournalFresh?"journal-lost"
            :!input.InputKnown?"input-unknown"
            :input.LastInputAt>startedAt+InputGraceMilliseconds?"input"
            :input.Now-input.LastPollOk>GuardProtocol.DeadManMilliseconds?"server-lost"
            :Block(input,target,starting:false);
        if(reason is null)return;
        // The duty outranks the player's control, so it must end. The reason is latched until a clear succeeds: a deferred, refused or failed clear
        // stays Cruising and retries every tick (one row per cause). Outside InGame (a flow flicker, a menu) the clear waits for InGame.
        pendingReason=reason;
        if(input.Flow!=GuardProtocol.InGameFlow){Once("clear.deferred",reason+"\tflow="+GuardProtocol.Word(input.Flow));return;}
        // Thread: the bound CPV thread, or the very thread SetTutorialCruise ran on (it was the bound thread then, so a clear there is as safe as
        // the call was), e.g. when the CPV binding later turns ambiguous. Any other thread waits; after ThreadLostMilliseconds give up for good.
        if(input.ThreadProblem is not null&&input.ThreadId!=flyThread)
        {
            if(threadBlockedSince==0)threadBlockedSince=input.Now;
            if(input.Now-threadBlockedSince>ThreadLostMilliseconds)
            {
                Row("thread-lost",reason+"\tno safe thread; nothing is called again; the duty stays until a relog");
                Fault("thread-lost");return;
            }
            Once("clear.deferred",reason+"\tthread="+input.ThreadProblem);return;
        }
        threadBlockedSince=0;
        try{Row("call","clear-cruise\t"+reason);native.ClearCruise();}
        catch(GuardRefusal refusal){Once("clear.refused",reason+"\t"+refusal.Reason);return;}
        catch(Exception error){Once("clear.failed",reason+"\t"+error.GetType().Name);return;}
        State=AutopilotState.Idle;Reason=reason;pendingReason=null;lastOnce="";Row("clear",reason);
    }

    /// <summary>Why the duty may not start (starting) or must end now, or null.</summary>
    private static string? Block(AutopilotInputs input,string wanted,bool starting)
    {
        if(starting&&input.ThreadProblem is {} thread)return "thread-"+thread;
        if(starting&&!input.JournalFresh)return "journal-unknown";
        if(input.Flow!=GuardProtocol.InGameFlow)return "not-in-game";
        if(input.GuardOn)return "guard-on";
        if(!input.StatusFresh)return "status-stale";
        if((input.Flags2&(GuardProtocol.OnFoot|GuardProtocol.InTaxi|GuardProtocol.InMulticrew|GuardProtocol.TelepresenceMulticrew|GuardProtocol.PhysicalMulticrew))!=0)return "not-own-helm";
        if((input.Flags&GuardProtocol.InMainShip)==0)return "not-main-ship";
        if((input.Flags&(GuardProtocol.Docked|GuardProtocol.Landed))!=0)return "docked";
        if((input.Flags&GuardProtocol.Supercruise)==0)return starting?"not-supercruise":"dropped";
        if((input.Flags&(GuardProtocol.FsdCharging|GuardProtocol.FsdJump))!=0||(input.Flags2&GuardProtocol.FsdHyperdriveCharging)!=0)return "fsd";
        if(starting&&!input.InputKnown)return "input-unknown";
        if(wanted.Length==0)return "no-target";
        if(input.Destination is null)return starting?"no-destination":"destination-lost";
        if(!NativeAutopilotProbe.TargetMatches(wanted,input.Destination))return starting?"destination-mismatch":"destination-changed";
        return null;
    }

    private static string Describe(AutopilotDestination? destination)=>destination is null?"-"
        :GuardProtocol.Word(destination.Name.Length>0?destination.Name:destination.RawName)+"/body="+(destination.Body?.ToString(CultureInfo.InvariantCulture)??"-");

    private void Refuse(AutopilotIntent intent,string reason)
    {
        Reason=reason;
        Row("refused",intent.Verb+"\t"+reason+"\tseq="+intent.Seq.ToString(CultureInfo.InvariantCulture));
    }
    private string lastOnce="";
    private void Once(string name,string text){if(lastOnce==name+"\t"+text)return;lastOnce=name+"\t"+text;Row(name,text);}
    private void Abandon(string reason){State=AutopilotState.Idle;Reason=reason;pendingReason=null;Row("abandoned",reason);}
    private void Fault(string reason){State=AutopilotState.Faulted;Reason=reason;Row("faulted",reason);}
    private void Row(string name,string text)=>emit(new GuardRow(name,NativeAutopilotProbe.RowTag+"\t"+name+"\t"+text,
        new Dictionary<string,string?>{["state"]=State.ToString(),["reason"]=Reason,["seq"]=LastSeq.ToString(CultureInfo.InvariantCulture)}));
}
