using System.Globalization;
using System.Security.Cryptography;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The server-push channel of an owned offline game (opt-in EDO_PUSH=1; design and live test: testing_tools/living-world/backend/PUSH-CHANNEL.md;
/// evidence: EDO-research/push-channel-irc-334925.md). The offline runtime replaces five slots of the client's TLS comms socket class with
/// in-memory shims (InProcessIrcSocket) and, only after they are verified and self-tested, publishes this hub as <see cref="Current"/>.
/// <para>POLICY (fail closed): <see cref="Current"/> stays null without the flag or when any hook check fails. comms/login then keeps today's empty
/// reply, so the client never gets credentials for an endpoint we do not answer. With the hub live the socket shims answer every connect locally
/// (the original connect is never called), and comms/login serves an ASCII nick and a random per-process token.</para>
/// <para>Events (component push.irc): push.irc.connect, push.irc.line.in, push.irc.line.out, push.irc.push, plus live, registered, close,
/// login.put, login.complete, probe.sent, probe.result; the carrier publisher writes push.carrier.*.</para>
/// </summary>
public sealed class OfflinePushHub : IDisposable
{
    public const string FlagVariable="EDO_PUSH",ProbeVariable="EDO_PUSH_PROBE",EnvelopeVariable="EDO_PUSH_ENVELOPE";
    /// <summary>EVIDENCE: default host &lt;prefix&gt; + irc.orerve.net (9A7230) and port 6661 (82B150 +0x148 = 0x1A05; 6660-6665 select the TLS class).</summary>
    public const string Host="irc.orerve.net";public const ushort Port=6661;
    /// <summary>
    /// refreshLogin probe timing (PUSH-CHANNEL.md): first probe after the login PUT, then <see cref="ProbeAttempts"/> identical
    /// {"cmd":"refreshLogin"} pushes one spacing apart, each observed for the window.
    /// POLICY: the window is 6 s = the client's 0.1-5 s refresh timer (824C30) plus its advance cadence and the local HTTP round trip; the
    /// exact delay of the first PUT after each probe is logged as putDelayMs, so a hit at 5.8 s reads differently from one at 1.2 s.
    /// Three attempts (POLICY) tell a routed envelope (3 of 3) from a coincidental PUT (1 of 3).
    /// </summary>
    internal const long ProbeStartDelayMs=2000,ProbeWindowMs=6000,ProbeSpacingMs=10_000,CarrierTickMs=5000;
    internal const int ProbeAttempts=3;
    private const string Component="push.irc";

    /// <summary>The live hub (null: flag off, or a hook check failed). Set once by the runtime.</summary>
    public static OfflinePushHub? Current{get=>Volatile.Read(ref current);set=>Volatile.Write(ref current,value);}
    private static OfflinePushHub? current;
    /// <summary>EDO_PUSH=1 (exactly "1"; anything else leaves every behaviour unchanged).</summary>
    public static bool Requested=>Environment.GetEnvironmentVariable(FlagVariable)=="1";

    private sealed class Session(nint key,OfflineIrcPeer peer,bool selfTest)
    {
        internal readonly nint Key=key;internal readonly OfflineIrcPeer Peer=peer;internal readonly bool SelfTest=selfTest;internal bool Announced;
    }
    private readonly object gate=new();
    private readonly Dictionary<nint,Session> sessions=[];
    private readonly Func<long> milliseconds;
    private readonly string token=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    /// <summary>The push sender nick: EVIDENCE (official session) jsoni-&lt;16 hex&gt;; random per process here.</summary>
    private readonly string pushNick="jsoni-"+Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    /// <summary>Test seam: the push sender prefix of this hub's sessions.</summary>
    internal string PushSender=>":"+pushNick+"!"+pushNick+"@"+OfflineIrcPeer.ServerName;
    /// <summary>The commander's saved current system (0 = unknown), observed by every data call; the session is joined to its data channel.</summary>
    private long observedSystem;
    private string? username;
    private Session? active;
    private long loginPuts,lastPutAt=-1,sessionPutsAtRegistration;
    private Timer? timer;
    private int ticking;
    private long nextCarrierTick;
    // Probe state: attempt index (0-based; -1 = not scheduled), next action time, PUT count when the attempt was sent.
    private int probeIndex=-1;private long probeAt,probeSentAt,probePutsBefore,probePutDelay=-1;private bool probeAwaiting;

    public bool Live{get;private set;}
    public bool Probe{get;}
    /// <summary>Owned-carrier bodysiteInstanceUpdate publisher (fed by the data authority, ticked by this hub's timer).</summary>
    internal NativeCarrierPushPublisher Carrier{get;}
    /// <summary>The same publisher for the NPC shuttle carrier the commander is aboard (NativeNpcCarriers; one at a time, visitor view).</summary>
    internal NativeCarrierPushPublisher NpcCarrier{get;}

    public OfflinePushHub(bool probe,string? envelope,Func<long>? milliseconds=null,Func<long>? unixSeconds=null)
    {
        this.milliseconds=milliseconds??(()=>Environment.TickCount64);
        Probe=probe;
        // EVIDENCE: the client routes by root "cmd" only (OfflinePushEnvelope); the setting names that one shape, anything else is ignored.
        if(!OfflinePushEnvelope.ValidSetting(envelope))
            Write("warning","envelope.unknown","EDO_PUSH_ENVELOPE accepts only \"cmd\"; the value is ignored and the cmd envelope is used.",new(){["value"]=envelope});
        Carrier=new(this,unixSeconds??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        NpcCarrier=new(this,unixSeconds??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        OfflineDiagnostics.Current?.RegisterSecret(token);
    }
    /// <summary>The hub for this process from the environment (EDO_PUSH_PROBE=1, EDO_PUSH_ENVELOPE).</summary>
    public static OfflinePushHub FromEnvironment()=>new(Environment.GetEnvironmentVariable(ProbeVariable)=="1",Environment.GetEnvironmentVariable(EnvelopeVariable));

    public void Dispose()
    {
        Live=false;
        timer?.Dispose();timer=null;
        lock(gate){sessions.Clear();active=null;}
        Interlocked.CompareExchange(ref current,null,this);
    }

    /// <summary>EVIDENCE-pinned endpoint: &lt;env prefix&gt;irc.orerve.net, port 6661 (official prefix empty). Anything else is refused by the connect shim.</summary>
    public static bool AcceptsEndpoint(string host,ushort port)=>port==Port&&host.Length<=128&&host.EndsWith(Host,StringComparison.OrdinalIgnoreCase)
        &&host.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-');

    /// <summary>Called by the runtime once every hook is installed and self-tested. Starts the 1 s hub timer unless <paramref name="startTimer"/> is false (tests).</summary>
    public void MarkLive(bool startTimer=true)
    {
        Live=true;
        Write("info","live","Server-push channel is live: comms/login serves local credentials and the comms socket is answered in memory.",
            new(){["host"]=Host,["port"]=Port.ToString(CultureInfo.InvariantCulture),["envelope"]=OfflinePushEnvelope.Shape,["probe"]=Probe?"1":"0"});
        if(startTimer)timer=new Timer(_=>Tick(),null,TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(1));
    }

    /// <summary>comms/login credentials (null unless live). Username: ASCII "cmdr" + native user id; token: random per process (a diagnostic secret).</summary>
    public (string Username,string Token)? Credentials(ulong nativeUserId)
    {
        if(!Live)return null;
        var name="cmdr"+nativeUserId.ToString(CultureInfo.InvariantCulture);
        lock(gate)
        {
            if(username!=name)
            {
                username=name;
                Write("info","credentials","comms/login serves local IRC credentials.",new(){["username"]=name});
            }
        }
        return (name,token);
    }

    // ---- sessions (called by the runtime's socket shims on the client's network thread) ----

    /// <summary>A connect accepted by the shim: a fresh peer replaces any session of a reused socket address.</summary>
    public OfflineIrcPeer Open(nint key,string host,ushort port,bool selfTest=false)
    {
        Session session=null!;
        var peer=new OfflineIrcPeer(selfTest?null:token,pushNick){Diagnostic=(name,fields)=>PeerEvent(session,name,fields)};
        session=new(key,peer,selfTest);
        lock(gate)
        {
            if(sessions.Remove(key,out var stale)&&ReferenceEquals(active,stale))active=null;
            sessions[key]=session;
        }
        Write(selfTest?"debug":"info","connect","Comms socket connect answered by the in-memory IRC peer (no DNS, socket or TLS).",
            new(){["host"]=host,["port"]=port.ToString(CultureInfo.InvariantCulture),["selfTest"]=selfTest?"true":"false"});
        return peer;
    }
    public OfflineIrcPeer? Find(nint key){lock(gate)return sessions.TryGetValue(key,out var session)?session.Peer:null;}
    public void Close(nint key,string reason)
    {
        Session? session;
        lock(gate){if(!sessions.Remove(key,out session))return;if(ReferenceEquals(active,session))active=null;}
        Write(session.SelfTest?"debug":"info","close","Comms socket session closed.",new(){["reason"]=reason,["selfTest"]=session.SelfTest?"true":"false",
            ["linesIn"]=session.Peer.LinesIn.ToString(CultureInfo.InvariantCulture),["linesOut"]=session.Peer.LinesOut.ToString(CultureInfo.InvariantCulture),
            ["pushes"]=session.Peer.Pushes.ToString(CultureInfo.InvariantCulture)});
    }
    private void PeerEvent(Session session,string name,IReadOnlyDictionary<string,string?> fields)
    {
        if(session.SelfTest&&name is "line.in" or "line.out")return;
        var copy=new Dictionary<string,string?>(fields){["selfTest"]=session.SelfTest?"true":"false"};
        if(name=="registered"&&!session.SelfTest)
        {
            lock(gate){active=session;sessionPutsAtRegistration=loginPuts;session.Announced=false;}
            Write("info","registered","Client registration accepted; 001..266 queued (266 completes the client's IRC login).",copy);
            return;
        }
        Write(name is "rejected" or "overflow"?"warning":"debug",name,"IRC line protocol event.",copy);
    }

    // ---- push API ----

    /// <summary>True while a registered comms session exists (a push would be queued). The carrier publisher's resend waits for it.</summary>
    internal bool CanPush{get{lock(gate)return Live&&active is not null;}}
    /// <summary>Queues a named push ({"cmd":name, payload members}) to the logged-in session. False when no registered session exists.</summary>
    public bool Push(string name,string payloadJson)
    {
        string json;
        try{json=OfflinePushEnvelope.Build(name,payloadJson);}
        catch(Exception error)when(error is ArgumentException or InvalidDataException or System.Text.Json.JsonException)
        {Write("error","push","Push envelope could not be built.",new(){["name"]=name,["delivered"]="false"},error);return false;}
        OfflineIrcPeer? peer=SyncChannel();
        var delivered=Live&&peer is not null&&peer.Push(json);
        Write(delivered?"info":"warning","push",delivered?"Push queued for the client.":"Push dropped: no logged-in comms session.",
            new(){["name"]=name,["envelope"]=OfflinePushEnvelope.Shape,["bytes"]=json.Length.ToString(CultureInfo.InvariantCulture),
                ["delivered"]=delivered?"true":"false",["text"]=json.Length<=1024?json:json[..1024]+"..."});
        return delivered;
    }

    /// <summary>
    /// The commander's saved current system, from every data call (only a field write: it runs inside the store update). The hub joins the
    /// session to that system's data channel at its next tick or push (EVIDENCE: the official server joins the client to #ed|x|sd|&lt;system&gt;
    /// after the login and on every system change; the client sends no JOIN).
    /// </summary>
    public void ObserveSystem(ulong system)=>Interlocked.Exchange(ref observedSystem,unchecked((long)system));
    /// <summary>Joins the active session to the observed system's channel when it differs (outside the hub lock); returns the active peer.</summary>
    private OfflineIrcPeer? SyncChannel()
    {
        OfflineIrcPeer? peer;lock(gate)peer=active?.Peer;
        var system=unchecked((ulong)Interlocked.Read(ref observedSystem));
        if(peer is not null&&system!=0&&peer.JoinSystem(system))
            Write("info","joined","Comms session joined to the system data channel (server-side JOIN, as the official server does).",
                new(){["channel"]=OfflineIrcPeer.SystemChannel(system)});
        return peer;
    }

    /// <summary>
    /// PUT comms/login seen by the data authority. EVIDENCE: LoggedIn(true) 82C9D0 issues it (state 3) after 266, and refreshLogin (824C30) re-issues
    /// it after a random 0.1-5 s timer in state 4. The gap since the previous PUT is logged so a probe hit can be told apart from a coincidence.
    /// </summary>
    public void ObserveLoginPut(string? serverAddr)
    {
        if(!Live)return;
        var now=milliseconds();long count,gap;bool first;
        lock(gate)
        {
            count=++loginPuts;gap=lastPutAt<0?-1:now-lastPutAt;lastPutAt=now;
            first=active is {Announced:false}&&loginPuts==sessionPutsAtRegistration+1;
            if(first)active!.Announced=true;
            if(probeAwaiting&&probePutDelay<0)probePutDelay=now-probeSentAt;
            if(first&&Probe&&probeIndex<0){probeIndex=0;probeAt=now+ProbeStartDelayMs;probeAwaiting=false;}
        }
        // A new comms session owes the carrier's current departure (a push lost before the login, or a record loaded without one). Outside the hub
        // lock (lock order publisher -> hub -> peer); only a flag: this runs inside the data call's store update, the push follows on Commit/Tick.
        if(first){Carrier.Resend();NpcCarrier.Resend();}
        Write("info","login.put","PUT comms/login observed.",new(){["ordinal"]=count.ToString(CultureInfo.InvariantCulture),
            ["sinceLastPutMs"]=gap<0?null:gap.ToString(CultureInfo.InvariantCulture),["serverAddr"]=serverAddr,
            ["probeWindowOpen"]=ProbeWindowOpen(now)?"true":"false"});
        if(first)Write("info","login.complete","Comms login completed: the client sent its LoggedIn(true) PUT after 266.",
            new(){["serverAddr"]=serverAddr,["probe"]=Probe?"scheduled":"off"});
    }
    private bool ProbeWindowOpen(long now){lock(gate)return probeAwaiting&&now-probeSentAt<=ProbeWindowMs;}

    /// <summary>Hub timer body (1 s): the refreshLogin probe schedule and the carrier publisher (every 5 s). Never re-entered; never throws.</summary>
    public void Tick()
    {
        if(Interlocked.Exchange(ref ticking,1)!=0)return;
        try
        {
            var now=milliseconds();
            if(Live)SyncChannel();
            ProbeStep(now);
            if(now>=nextCarrierTick){nextCarrierTick=now+CarrierTickMs;Carrier.Tick();NpcCarrier.Tick();}
        }
        catch(Exception error){Write("error","tick.failed","Push hub tick failed.",null,error);}
        finally{Volatile.Write(ref ticking,0);}
    }

    /// <summary>
    /// EVIDENCE-based oracle (research 3.3.1): InitActivate subscribes refreshLogin (functor 5121468 -&gt; 824C30), which arms a 0.1-5 s timer that
    /// then re-sends PUT comms/login in state 4; 824C30 ignores the payload, so {"cmd":"refreshLogin"} is the whole message (carrier-jump-arming
    /// 1.3). A routed push therefore yields a PUT within the window. <see cref="ProbeAttempts"/> attempts, one per <see cref="ProbeSpacingMs"/>.
    /// EVIDENCE (334925, every access to IrcGameClient+0xB68 in 81F000-835000): the constructor zeroes it (821021), 824C30 arms it only when it is
    /// not above 0 (comiss at 824C40), and the advance (8252AE) counts it down and sends the PUT once it reaches 0 in state 4 (8252CC). Nothing else
    /// re-arms it, so after the LoggedIn PUT the timer is idle: a later PUT in a live session comes from refreshLogin (or a new login after a
    /// reconnect, which logs push.irc.connect/registered first).
    /// </summary>
    private void ProbeStep(long now)
    {
        int attempt;
        lock(gate)
        {
            if(probeIndex<0||probeIndex>=ProbeAttempts)return;
            attempt=probeIndex+1;
            if(probeAwaiting)
            {
                if(now-probeSentAt<ProbeWindowMs)return;
                var hit=loginPuts>probePutsBefore;
                probeAwaiting=false;probeIndex++;probeAt=probeSentAt+ProbeSpacingMs;
                var fields=new Dictionary<string,string?>{["envelope"]=OfflinePushEnvelope.Shape,["attempt"]=Attempt(attempt),["confirmed"]=hit?"true":"false",
                    ["putsInWindow"]=(loginPuts-probePutsBefore).ToString(CultureInfo.InvariantCulture),["windowMs"]=ProbeWindowMs.ToString(CultureInfo.InvariantCulture),
                    ["putDelayMs"]=probePutDelay<0?null:probePutDelay.ToString(CultureInfo.InvariantCulture)};
                Write("info","probe.result",hit?"refreshLogin probe answered by a PUT comms/login: the cmd envelope is routed.":"No PUT comms/login within the probe window.",fields);
                return;
            }
            if(now<probeAt)return;
        }
        var sent=Push("refreshLogin","{}");
        lock(gate)
        {
            if(!sent){probeAt=now+ProbeSpacingMs;return;}
            probeAwaiting=true;probeSentAt=now;probePutsBefore=loginPuts;probePutDelay=-1;
        }
        Write("info","probe.sent","refreshLogin probe pushed; a PUT comms/login within the window confirms the envelope.",
            new(){["envelope"]=OfflinePushEnvelope.Shape,["attempt"]=Attempt(attempt)});
    }
    private static string Attempt(int attempt)=>attempt.ToString(CultureInfo.InvariantCulture)+"/"+ProbeAttempts.ToString(CultureInfo.InvariantCulture);

    /// <summary>Test seam: the PUT count and whether a probe is waiting.</summary>
    internal (long Puts,int ProbeIndex,bool Awaiting) ProbeState{get{lock(gate)return (loginPuts,probeIndex,probeAwaiting);}}

    private static void Write(string level,string name,string message,Dictionary<string,string?>? fields,Exception? exception=null,string? eventName=null)
        =>OfflineDiagnostics.Current?.Write(level,Component,eventName??"push.irc."+name,message,fields,exception);
}
