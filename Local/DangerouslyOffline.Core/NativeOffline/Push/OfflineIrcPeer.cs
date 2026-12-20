using System.Globalization;
using System.Text;

namespace DangerouslyOffline.Core;

/// <summary>
/// One in-memory IRC session of the pinned client's comms socket (EDO_PUSH, PUSH-CHANNEL.md). Pure managed state machine: the offline runtime
/// feeds it the bytes the client's SendBytes slot receives and drains its queued server lines through the Poll/RecvRaw slots. No socket exists.
/// <para>EVIDENCE (client 334925, EDO-research/push-channel-irc-334925.md 2.2-2.4): the client sends PASS &lt;token&gt;, NICK &lt;username&gt;,
/// USER ... (registration sender 8300E0, possibly with a trailing NUL: SendString passes length+1) and arms a 15 s timer; login completes only on
/// numeric 266 (dispatch 828DE0 -&gt; LoggedIn 82C9D0); 001-005, 251/252/254/255 and 265 are ignored; PING is answered with PONG; ERROR logs the
/// client out. Received bytes are appended to a carry buffer and split on CRLF (82C110), so a line may span RecvRaw chunks.</para>
/// <para>EVIDENCE (official session, capture 20261101-000606 + LogChat netLog): the client never sends JOIN; the server joins it to
/// <c>#ed|x|sd|&lt;systemAddress&gt;</c> after the login and again on every system change ("removing channel" / "joined channel"), and carrier pushes
/// arrive as <c>:jsoni-&lt;16 hex&gt;!jsoni-&lt;hex&gt;@&lt;host&gt; PRIVMSG #ed|x|sd|&lt;systemAddress&gt; :{...}</c>. EVIDENCE (client 334925): dispatch
/// 828DE0 hands JOIN to 8286D0 with the TRAILING parameter as the channel (the message's +0x10 field, the same field PRIVMSG passes as the text)
/// and acts only when the prefix nick is the client's own; PART 8290D0 takes the first middle parameter, else the trailing; the push check 829780
/// (sender nick starts with "json", text starts with "{") runs before any channel validation, so the own nick also works as a target.</para>
/// <para>So: <see cref="JoinSystem"/> queues <c>:&lt;nick&gt;!&lt;nick&gt;@dangerouslyoffline.local PART :&lt;old&gt;</c> and <c>JOIN :&lt;new&gt;</c>; a push goes to the joined system
/// channel, or to the own nick before any channel is joined, from <see cref="Sender"/>.</para>
/// <para>POLICY: CR, LF and NUL never appear inside a queued line; input NUL bytes are dropped; unknown commands (JOIN, PRIVMSG, WHOIS, MODE ...)
/// are counted and ignored (no channel echo); a 120 s server PING keeps the session shaped like the official one (INFERENCE: about
/// 80 bytes every 2 min in the captures).</para>
/// Thread safety: every member locks; the client calls from its network thread, pushes come from the data authority and the hub timer.
/// </summary>
public sealed class OfflineIrcPeer
{
    public const string ServerName="dangerouslyoffline.local",SystemChannelPrefix="#ed|x|sd|";
    /// <summary>The system data channel of <paramref name="system"/> (EVIDENCE: official #ed|x|sd|&lt;systemAddress&gt;, decimal).</summary>
    public static string SystemChannel(ulong system)=>SystemChannelPrefix+system.ToString(CultureInfo.InvariantCulture);
    /// <summary>The push sender prefix, ":jsoni-&lt;hex&gt;!jsoni-&lt;hex&gt;@dangerouslyoffline.local" (official shape; the hex is per hub).</summary>
    public string Sender{get;}
    /// <summary>The joined system channel (null before the first <see cref="JoinSystem"/>).</summary>
    public string? Channel{get{lock(gate)return channel;}}
    private string? channel;
    public const int MaximumOutboundBytes=512*1024,MaximumLineBytes=32*1024,MaximumCarryBytes=64*1024;
    public const long KeepAliveMilliseconds=120_000;
    /// <summary>Diagnostic line text is cut to this length (a push line carries a whole JSON document).</summary>
    private const int LoggedTextChars=512;
    private readonly object gate=new();
    private readonly string? expectedToken;
    private readonly Queue<byte[]> outbound=[];
    private readonly List<byte> carry=[];
    private int outboundOffset,outboundBytes;
    private string? nick,pass;
    private bool user;
    private long nextPing;
    /// <summary>(event, fields): line.in, line.out, registered, rejected, overflow. Null in pure tests.</summary>
    public Action<string,IReadOnlyDictionary<string,string?>>? Diagnostic{get;init;}
    /// <param name="pushNick">The push sender nick (must start with "jsoni-": 829780 accepts any nick starting with "json"); default jsoni-0000000000000000.</param>
    public OfflineIrcPeer(string? expectedToken,string? pushNick=null)
    {
        this.expectedToken=expectedToken;
        pushNick??="jsoni-0000000000000000";
        if(!pushNick.StartsWith("jsoni-",StringComparison.Ordinal)||!pushNick.Skip(6).All(char.IsAsciiHexDigitLower)||pushNick.Length!=22)
            throw new ArgumentException("Invalid push sender nick.",nameof(pushNick));
        Sender=":"+pushNick+"!"+pushNick+"@"+ServerName;
    }

    public bool Registered{get{lock(gate)return registered;}}
    private bool registered;
    /// <summary>True after ERROR was queued or the client sent QUIT: the runtime reports the socket closed once the queue is drained.</summary>
    public bool Closing{get{lock(gate)return closing;}}
    private bool closing;
    public string? Nick{get{lock(gate)return nick;}}
    public long LinesIn{get{lock(gate)return linesIn;}}
    public long LinesOut{get{lock(gate)return linesOut;}}
    public long Pushes{get{lock(gate)return pushes;}}
    public long Ignored{get{lock(gate)return ignored;}}
    private long linesIn,linesOut,pushes,ignored;
    public int QueuedBytes{get{lock(gate)return outboundBytes;}}

    /// <summary>Client bytes (one SendBytes call). Complete lines are handled at once; a partial last line waits in the carry buffer.</summary>
    public void Receive(ReadOnlySpan<byte> bytes,long nowMilliseconds)
    {
        lock(gate)
        {
            foreach(var value in bytes)
            {
                if(value==0)continue;
                if(value=='\n')
                {
                    var length=carry.Count>0&&carry[^1]=='\r'?carry.Count-1:carry.Count;
                    var line=Encoding.UTF8.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(carry)[..length]);
                    carry.Clear();
                    if(line.Length>0)HandleLocked(line,nowMilliseconds);
                    continue;
                }
                if(carry.Count>=MaximumCarryBytes)
                {
                    carry.Clear();
                    Emit("overflow",new Dictionary<string,string?>{["direction"]="in",["reason"]="line-exceeds-carry-bound"});
                }
                carry.Add(value);
            }
        }
    }

    /// <summary>True when server bytes wait (the keepalive PING is generated here once it is due).</summary>
    public bool HasOutbound(long nowMilliseconds){lock(gate){KeepAliveLocked(nowMilliseconds);return outboundBytes>0;}}

    /// <summary>Copies queued server bytes into <paramref name="destination"/> (lines may be split across reads); 0 when nothing waits.</summary>
    public int Read(Span<byte> destination,long nowMilliseconds)
    {
        lock(gate)
        {
            KeepAliveLocked(nowMilliseconds);
            var written=0;
            while(written<destination.Length&&outbound.TryPeek(out var head))
            {
                var count=Math.Min(head.Length-outboundOffset,destination.Length-written);
                head.AsSpan(outboundOffset,count).CopyTo(destination[written..]);
                written+=count;outboundOffset+=count;outboundBytes-=count;
                if(outboundOffset==head.Length){outbound.Dequeue();outboundOffset=0;}
            }
            return written;
        }
    }

    /// <summary>
    /// Queues one push line to the joined system channel (the own nick before any). False (nothing queued) before registration, after closing,
    /// for a document that is not one line of JSON object text, or when the outbound bound would be exceeded.
    /// </summary>
    public bool Push(string json)
    {
        lock(gate)
        {
            if(!registered||closing||nick is null)return false;
            if(json.Length==0||json[0]!='{'||json.AsSpan().IndexOfAny('\r','\n','\0')>=0)return false;
            if(!EnqueueLocked(OfflinePushEnvelope.Line(Sender,channel??nick,json)))return false;
            pushes++;return true;
        }
    }

    /// <summary>
    /// The server-side join to the system data channel of <paramref name="system"/> (0 = none): PART of the previous one, then JOIN, both with the
    /// client's own nick as prefix. No-op when already joined, before registration or after closing. True when lines were queued.
    /// </summary>
    public bool JoinSystem(ulong system)
    {
        lock(gate)
        {
            if(!registered||closing||nick is null||system==0)return false;
            var target=SystemChannel(system);
            if(target==channel)return false;
            var self=":"+nick+"!"+nick+"@"+ServerName;
            if(channel is not null&&!EnqueueLocked(self+" PART :"+channel))return false;
            if(!EnqueueLocked(self+" JOIN :"+target)){channel=null;return false;}
            channel=target;
            Emit("joined",new Dictionary<string,string?>{["channel"]=target});
            return true;
        }
    }

    private void HandleLocked(string line,long now)
    {
        linesIn++;
        var (command,parameters)=Parse(line);
        // The PASS argument is the session token: never logged (it is also registered as a diagnostic secret by the hub).
        Emit("line.in",new Dictionary<string,string?>{["command"]=command,["bytes"]=Encoding.UTF8.GetByteCount(line).ToString(CultureInfo.InvariantCulture),
            ["text"]=command=="PASS"?"PASS <redacted>":Cut(line),["ordinal"]=linesIn.ToString(CultureInfo.InvariantCulture)});
        switch(command)
        {
            case "PASS":pass=parameters.Count>0?parameters[0]:"";break;
            case "NICK":
                if(parameters.Count>0&&OfflinePushEnvelope.ValidNick(parameters[0]))nick=parameters[0];
                else{ignored++;Emit("rejected",new Dictionary<string,string?>{["reason"]="invalid-nick"});}
                break;
            case "USER":user=true;break;
            // A lone CR inside a client line survives the LF split; it is stripped so the echo can never make EnqueueLocked throw.
            case "PING":EnqueueLocked(":"+ServerName+" PONG "+ServerName+" :"+Clean(parameters.Count>0?parameters[^1]:ServerName));break;
            case "PONG":break;
            case "QUIT":closing=true;break;
            default:ignored++;break;
        }
        if(!registered&&!closing&&nick is not null&&user)RegisterLocked(now);
    }

    private void RegisterLocked(long now)
    {
        // EVIDENCE (live v29): the client's PASS is not the served token verbatim (28 characters for a 32-hex token, likely a base64 digest of
        // it), so an exact match logged the client out on every 5 s retry. POLICY: the peer is in-process and only ever answers the pinned
        // client, so any non-empty PASS registers; a missing PASS still fails closed. The presented form is logged (length only) for later RE.
        if(expectedToken is not null&&string.IsNullOrEmpty(pass))
        {
            closing=true;
            EnqueueLocked("ERROR :Closing Link: "+nick+" (invalid local credentials)");
            Emit("rejected",new Dictionary<string,string?>{["reason"]="missing-pass"});
            return;
        }
        if(expectedToken is not null)Emit("pass",new Dictionary<string,string?>{["length"]=pass!.Length.ToString(CultureInfo.InvariantCulture),
            ["matchesToken"]=string.Equals(pass,expectedToken,StringComparison.Ordinal)?"true":"false"});
        registered=true;
        foreach(var reply in Welcome(nick!))EnqueueLocked(reply);
        nextPing=now+KeepAliveMilliseconds;
        Emit("registered",new Dictionary<string,string?>{["nick"]=nick,["linesIn"]=linesIn.ToString(CultureInfo.InvariantCulture)});
    }

    /// <summary>
    /// The registration burst: 001-004 (ignored by the client), the LUSERS tail 251/255/265 (ignored) and 266, the numeric that completes the
    /// client's login (EVIDENCE 828A40 0x10A; the official server's LUSERS burst ends with 265/266, netLog "IRC unhandled code 253").
    /// </summary>
    internal static IReadOnlyList<string> Welcome(string nick)=>
    [
        ":"+ServerName+" 001 "+nick+" :Welcome to the local comms peer "+nick,
        ":"+ServerName+" 002 "+nick+" :Your host is "+ServerName,
        ":"+ServerName+" 003 "+nick+" :This server is local to the offline game",
        ":"+ServerName+" 004 "+nick+" "+ServerName+" edo-1 i n",
        ":"+ServerName+" 251 "+nick+" :There are 1 users on 1 server",
        ":"+ServerName+" 255 "+nick+" :I have 1 clients and 0 servers",
        ":"+ServerName+" 265 "+nick+" 1 1 :Current local users 1, max 1",
        ":"+ServerName+" 266 "+nick+" 1 1 :Current global users 1, max 1",
    ];

    private void KeepAliveLocked(long now)
    {
        if(!registered||closing||now<nextPing)return;
        nextPing=now+KeepAliveMilliseconds;
        EnqueueLocked("PING :"+ServerName);
    }

    private bool EnqueueLocked(string line)
    {
        if(line.AsSpan().IndexOfAny('\r','\n','\0')>=0)throw new ArgumentException("An IRC line must not contain CR, LF or NUL.",nameof(line));
        var bytes=Encoding.UTF8.GetBytes(line+"\r\n");
        if(bytes.Length>MaximumLineBytes||outboundBytes+bytes.Length>MaximumOutboundBytes)
        {
            Emit("overflow",new Dictionary<string,string?>{["direction"]="out",["bytes"]=bytes.Length.ToString(CultureInfo.InvariantCulture),
                ["queuedBytes"]=outboundBytes.ToString(CultureInfo.InvariantCulture)});
            return false;
        }
        outbound.Enqueue(bytes);outboundBytes+=bytes.Length;linesOut++;
        var command=Parse(line).Command;
        Emit("line.out",new Dictionary<string,string?>{["command"]=command,["bytes"]=bytes.Length.ToString(CultureInfo.InvariantCulture),
            ["text"]=Cut(line),["ordinal"]=linesOut.ToString(CultureInfo.InvariantCulture)});
        return true;
    }

    /// <summary>RFC 1459 shape: [":" prefix SP] command {SP middle} [SP ":" trailing]. Command upper-cased; numerics stay digits.</summary>
    internal static (string Command,IReadOnlyList<string> Parameters) Parse(string line)
    {
        var rest=line.AsSpan().TrimStart(' ');
        if(rest.Length>0&&rest[0]==':'){var space=rest.IndexOf(' ');rest=space<0?[]:rest[(space+1)..].TrimStart(' ');}
        var parameters=new List<string>();string command="";
        while(rest.Length>0)
        {
            if(command.Length>0&&rest[0]==':'){parameters.Add(rest[1..].ToString());break;}
            var space=rest.IndexOf(' ');var token=space<0?rest:rest[..space];
            if(command.Length==0)command=token.ToString().ToUpperInvariant();else parameters.Add(token.ToString());
            rest=space<0?[]:rest[(space+1)..].TrimStart(' ');
        }
        return (command,parameters);
    }

    private static string Clean(string text)=>string.Concat(text.Where(c=>c is not('\r' or '\n' or '\0')));
    private static string Cut(string text)=>text.Length<=LoggedTextChars?text:text[..LoggedTextChars]+"...";
    private void Emit(string name,IReadOnlyDictionary<string,string?> fields){try{Diagnostic?.Invoke(name,fields);}catch{}}
}
