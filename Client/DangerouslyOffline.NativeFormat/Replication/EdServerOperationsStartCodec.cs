using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// A placed object of an operation (reader 968480): the native location of NativeLocationStringValue in binary form, i.e. the frame address
/// (system address in the low 55 bits, body index above), the position in that frame (three doubles), the rotation vector (three doubles,
/// converted by 86D9E0 into the object's matrix; not a claim of Euler angles) and the frame flag (one bit; true = the body's rotating frame).
/// </summary>
public sealed record EdServerOperationPlacement(ulong Frame,double X,double Y,double Z,double RotationX,double RotationY,double RotationZ,bool RotatingFrame);

/// <summary>One system of the RPC105 start reply (224C720 element, 16 bytes): the system address and its per-system key.</summary>
public sealed record EdServerOperationSystem(ulong System,ulong Key);

/// <summary>
/// The RPC105 start reply (reader 2254140): request id echoed, template name, template version, operation system, operation id, the start
/// placement (the runner station the commander is docked at), the runner market id, the systems with their keys, and an optional U32.
/// </summary>
public sealed record EdServerOperationStart(uint Request,EdServerMissionText Template,uint Version,ulong System,uint OperationId,
    EdServerOperationPlacement Placement,ulong Market,IReadOnlyList<EdServerOperationSystem> Systems,uint? Extra);

/// <summary>One member of the operation's wing in RPC109 (224A780 element, 0x20 bytes): the member's client run id (48 bits, the runID of its
/// HTTP calls), commander id, user id and plain name.</summary>
public sealed record EdServerOperationMember(ulong RunId,ulong CommanderId,uint UserId,EdServerMissionText Name);

/// <summary>One RPC110 list 1 element: three FStrings (mission details).</summary>
public sealed record EdServerOperationDetail(EdServerMissionText A,EdServerMissionText B,EdServerMissionText C);
/// <summary>An RPC110 objective timer: U32 duration (seconds), U64 start (Unix seconds, game clock; EVIDENCE 1 of 1: the send second).</summary>
public sealed record EdServerOperationTimer(uint Duration,ulong Start);
/// <summary>One RPC110 list 2 objective: FString key, FString text, U8, U8, U32, U32 (meanings unknown) and the optional timer.</summary>
public sealed record EdServerOperationObjective(EdServerMissionText Key,EdServerMissionText Text,byte A,byte B,uint C,uint D,EdServerOperationTimer? Timer);
/// <summary>One RPC110 list 5 element (TriggerBodysiteJump): the RPC107 bodysite id, the jump key inside it, the jump-in and the second
/// (INF jump-out) time, Unix seconds on the game clock or <see cref="EdServerOperationsStartCodec.NoTime"/>.</summary>
public sealed record EdServerOperationJump(ulong Bodysite,uint Key,ulong In,ulong Out);
/// <summary>A decoded RPC110 without list 3 (<see cref="EdServerOperationsStartCodec.TryReadState"/>).</summary>
public sealed record EdServerOperationState(uint OperationId,IReadOnlyList<EdServerOperationDetail> Details,IReadOnlyList<EdServerOperationObjective> Objectives,
    IReadOnlyList<(ulong Key,uint Value)> Values,IReadOnlyList<EdServerOperationJump> Jumps,IReadOnlyList<ulong> Set);

/// <summary>The RPC119 start request (client to server, missions controller, letter 22).</summary>
public sealed record EdServerOperationStartRequest(uint Request,EdServerMissionText Template,uint Version,ulong System,ulong WingId,byte Flag);

/// <summary>
/// ServerOperationsScenarioBridge start calls (block 102..126 registered by 2261100; OPERATIONS.md sections 2b and 5b). Static RE of client
/// 334925: the reply descriptors are 105 = 5278660 (thunk 2264110 -> reader 2254140), 107 = 5278680 (2264450 -> 2255480), 108 = 5278690
/// (2264620), 109 = 52786A0 (2264460), 110 = 52786B0 (2264440 -> 2254F40), 111 = 52786C0 (22646B0), 112 = 52786D0 (2264420 -> 2254950),
/// 113 = 52786E0 (2264430 -> 2254CC0). Booleans are one bit; counts are the compact form (5-bit exponent).
/// <list type="bullet">
/// <item>RPC119 (client, missions controller): U32 request, FString template, U32 template version, U64 system (the lobby's), U64 wing id,
/// U8 (0 in 2 of 2). Answered by RPC105 (2 of 2).</item>
/// <item>RPC105 (server): U32 request (echoed), FString template, U32 version, U64 system, U32 operation id, placement (U64 frame, 6 doubles,
/// 1 bit), U64 runner market id, compact count x {U64 system, U64 key}, 1 bit + U32 when set. Decoded exactly and re-encoded bit for bit (2 of 2).</item>
/// <item>RPC120 (client, the primary controller of the operation session): U32 operation id, U32 (FFFFFFFF, 0x27, 7: meaning unknown), U8.
/// Answered in the same tick by RPC108, RPC110, RPC107, RPC109 (3 of 3), each starting with the U32 operation id.</item>
/// <item>RPC122 (client, primary controller, quit through the menu): U32 operation id. Answered by RPC111 or RPC112 (U32 operation id only).</item>
/// <item>RPC108: U32 operation id, U32 stage index (0 at the start, 1 after the first stage change).</item>
/// <item>RPC109 (reader 2264460 -> 224A780): U32 operation id, compact count x member {48-bit client run id, U64 commander id, U32 user id,
/// FString name}: the operation's wing (1 member in 2 of 2 solo samples, up to 4 in the joined run). It carries commander identity, so it is
/// built from the local commander, never replayed.</item>
/// </list>
/// Only the wire grammar lives here; which content is served belongs to the backend.
/// </summary>
public static class EdServerOperationsStartCodec
{
    public const byte StartRequestMethod=119,StartReplyMethod=105,DataRequestMethod=120,QuitRequestMethod=122,
        DataReplyMethod=107,StageReplyMethod=108,DataTailReplyMethod=109,WingReplyMethod=110,QuitReplyMethod=111,QuitAfterDeathReplyMethod=112,StageEndReplyMethod=113,
        CompletionReplyMethod=114;
    public const int DataRequestBits=8+32+32+8,QuitRequestBits=8+32,QuitReplyBits=8+32,StageReplyBits=8+64,StageEndBits=8+32,PlacementBits=64+6*64+1;
    public const int MaximumTemplateBytes=256,MaximumSystems=64,MaximumCompletionBytes=8192;

    public static EdServerOperationStartRequest ReadStartRequest(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits<8+32+32||payload.Length!=(payloadBits+7)/8||payload[0]!=StartRequestMethod)throw new InvalidDataException("Invalid native operation start request.");
        var r=new Reader(payload,payloadBits,8);
        var request=(uint)r.Bits(32);var template=r.Text(MaximumTemplateBytes);var version=(uint)r.Bits(32);var system=r.Bits(64);var wing=r.Bits(64);var flag=(byte)r.Bits(8);
        if(!r.End)throw new InvalidDataException("Native operation start request has trailing data.");
        return new(request,template,version,system,wing,flag);
    }
    public static (uint OperationId,uint Value,byte Flag) ReadDataRequest(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits!=DataRequestBits||payload.Length!=10||payload[0]!=DataRequestMethod)throw new InvalidDataException("Invalid native operation data request.");
        return (BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]),BinaryPrimitives.ReadUInt32LittleEndian(payload[5..]),payload[9]);
    }
    public static uint ReadQuitRequest(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits!=QuitRequestBits||payload.Length!=5||payload[0]!=QuitRequestMethod)throw new InvalidDataException("Invalid native operation quit request.");
        return BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]);
    }
    /// <summary>RPC111 (or RPC112): the quit acknowledgement, U32 operation id.</summary>
    public static EdServerMissionWire WriteQuitReply(uint operationId,bool afterDeath=false)
    {
        var bytes=new byte[5];bytes[0]=afterDeath?QuitAfterDeathReplyMethod:QuitReplyMethod;BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1),operationId);
        return new(QuitReplyBits,bytes);
    }
    public const int MaximumMembers=4,MaximumNameBytes=256;
    public static (uint OperationId,IReadOnlyList<EdServerOperationMember> Members) ReadMembers(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits<8+32+5||payload.Length!=(payloadBits+7)/8||payload[0]!=DataTailReplyMethod)throw new InvalidDataException("Invalid native operation member list.");
        var r=new Reader(payload,payloadBits,8);var operation=(uint)r.Bits(32);
        var members=new EdServerOperationMember[r.Count(MaximumMembers)];
        for(var i=0;i<members.Length;i++)members[i]=new(r.Bits(48),r.Bits(64),(uint)r.Bits(32),r.Text(MaximumNameBytes));
        if(!r.End)throw new InvalidDataException("Native operation member list has trailing data.");
        return (operation,members);
    }
    /// <summary>RPC109: the operation's wing members.</summary>
    public static EdServerMissionWire WriteMembers(uint operationId,IReadOnlyList<EdServerOperationMember> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        if(members.Count>MaximumMembers)throw new ArgumentException("Operation member list exceeds the private bound.");
        var w=new EdServerMissionBitWriter(8+32+5+3+MaximumMembers*(48+64+32+32+MaximumNameBytes*8));
        w.U8(DataTailReplyMethod).U32(operationId).Count(members.Count);
        foreach(var member in members)
        {
            ArgumentNullException.ThrowIfNull(member);
            if(member.RunId>0xFFFF_FFFF_FFFFUL||member.Name.Length>MaximumNameBytes)throw new ArgumentException("Operation member exceeds the private bound.");
            w.Put(member.RunId,48).U64(member.CommanderId).U32(member.UserId).Text(member.Name);
        }
        return new(w.Bits,w.ToBytes());
    }
    /// <summary>RPC108: U32 operation id, U32 stage index.</summary>
    public static EdServerMissionWire WriteStageReply(uint operationId,uint stage)
    {
        var bytes=new byte[9];bytes[0]=StageReplyMethod;BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1),operationId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(5),stage);return new(StageReplyBits,bytes);
    }
    /// <summary>
    /// RPC114 (server, operation completed; EVIDENCE 1 of 1, full-20261113-023323 run 1, 0.1 s after RPC108 stage 4): U32 operation id, FString
    /// JSON (7,264 bits = 32 + 32 + 900 bytes). The JSON is the reward result: credits (the new balance), creditsDelta, debt, mercCoins,
    /// mercCoinsDelta, mercCoinThisWeek, mercCoinsInWeekAdjusted, microresources {item id: {creditreplacement, awarded, grade}},
    /// operationscompleted [template], completionpercentage, pp2merits.
    /// </summary>
    public static EdServerMissionWire WriteCompletion(uint operationId,ReadOnlySpan<byte> json)
    {
        if(json.Length is 0 or >MaximumCompletionBytes)throw new ArgumentException("Operation completion text exceeds the private bound.");
        var w=new EdServerMissionBitWriter(8+32+32+MaximumCompletionBytes*8);
        w.U8(CompletionReplyMethod).U32(operationId).Text(new EdServerMissionText(json.ToArray()));
        return new(w.Bits,w.ToBytes());
    }
    public static (uint OperationId,EdServerMissionText Json) ReadCompletion(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits<8+32+32||payload.Length!=(payloadBits+7)/8||payload[0]!=CompletionReplyMethod)throw new InvalidDataException("Invalid native operation completion.");
        var r=new Reader(payload,payloadBits,8);var operation=(uint)r.Bits(32);var json=r.Text(MaximumCompletionBytes);
        if(!r.End)throw new InvalidDataException("Native operation completion has trailing data.");
        return (operation,json);
    }
    /// <summary>RPC113: U32 operation id only (4 of 4 samples, each after a stage scenario stopped; its meaning beyond that is UNKNOWN).</summary>
    public static EdServerMissionWire WriteStageEnd(uint operationId)
    {
        var bytes=new byte[5];bytes[0]=StageEndReplyMethod;BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1),operationId);
        return new(StageEndBits,bytes);
    }

    public static EdServerOperationStart ReadStart(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits<8+32||payload.Length!=(payloadBits+7)/8||payload[0]!=StartReplyMethod)throw new InvalidDataException("Invalid native operation start reply.");
        var r=new Reader(payload,payloadBits,8);
        var request=(uint)r.Bits(32);var template=r.Text(MaximumTemplateBytes);var version=(uint)r.Bits(32);var system=r.Bits(64);var operation=(uint)r.Bits(32);
        var placement=ReadPlacement(ref r);var market=r.Bits(64);
        var systems=new EdServerOperationSystem[r.Count(MaximumSystems)];
        for(var i=0;i<systems.Length;i++)systems[i]=new(r.Bits(64),r.Bits(64));
        uint? extra=r.Bits(1)!=0?(uint)r.Bits(32):null;
        if(!r.End)throw new InvalidDataException("Native operation start reply has trailing data.");
        return new(request,template,version,system,operation,placement,market,systems,extra);
    }
    public static EdServerMissionWire WriteStart(EdServerOperationStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if(start.Template.Length>MaximumTemplateBytes||start.Systems.Count>MaximumSystems)throw new ArgumentException("Operation start reply exceeds the private bound.");
        var w=new EdServerMissionBitWriter(8192);
        w.U8(StartReplyMethod).U32(start.Request).Text(start.Template).U32(start.Version).U64(start.System).U32(start.OperationId);
        WritePlacement(w,start.Placement);w.U64(start.Market).Count(start.Systems.Count);
        foreach(var system in start.Systems){ArgumentNullException.ThrowIfNull(system);w.U64(system.System).U64(system.Key);}
        w.Bool(start.Extra is not null);if(start.Extra is {} extra)w.U32(extra);
        return new(w.Bits,w.ToBytes());
    }
    public static void WritePlacement(EdServerMissionBitWriter w,EdServerOperationPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(w);ArgumentNullException.ThrowIfNull(placement);
        w.U64(placement.Frame);
        foreach(var value in new[]{placement.X,placement.Y,placement.Z,placement.RotationX,placement.RotationY,placement.RotationZ})w.U64(BitConverter.DoubleToUInt64Bits(value));
        w.Bool(placement.RotatingFrame);
    }

    /// <summary>
    /// A server reply of the operation data group (RPC107..113) addressed to <paramref name="operationId"/> instead: the U32 operation id that
    /// leads every one of them (bits 8..39) is replaced, nothing else is touched. The payload is validated as a known reply method.
    /// </summary>
    public static byte[] Readdress(ReadOnlySpan<byte> payload,int payloadBits,uint operationId)
    {
        if(payloadBits<8+32||payload.Length!=(payloadBits+7)/8||payload[0] is not(DataReplyMethod or StageReplyMethod or DataTailReplyMethod or WingReplyMethod
            or QuitReplyMethod or QuitAfterDeathReplyMethod or StageEndReplyMethod))
            throw new InvalidDataException("Not a native operation data reply.");
        var copy=payload.ToArray();BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(1),operationId);return copy;
    }
    // ---------------- RPC110: the operation state (reader 2254F40; operations-runner-jumpin.md section 2.2) ----------------
    public const int MaximumStateEntries=64,MaximumStateTextBytes=4096;
    /// <summary>
    /// The RPC110 operation state (reader 2254F40): U32 operation id, then six compact-count lists: 1 = 3 x FString (mission details),
    /// 2 = objectives {FString key, FString text, U8, U8, U32, U32, Bool timer [U32 duration, U64 start]}, 3 = per-commander structs (two
    /// references of unknown grammar), 4 = {U64, U32}, 5 = bodysite jumps {U64 bodysite id, U32 jump key, U64 jump-in time, U64 jump-out time},
    /// 6 = a U64 set. A payload with list 3 non-empty is not decoded (null). EVIDENCE: the captured 127-, 352- and 978-bit messages of
    /// full-20261113-023323 decode to the last bit and re-encode byte-identical.
    /// </summary>
    public static EdServerOperationState? TryReadState(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits<8+32+6*5||payload.Length!=(payloadBits+7)/8||payload[0]!=WingReplyMethod)throw new InvalidDataException("Invalid native operation state.");
        var r=new Reader(payload,payloadBits,8);
        var operation=(uint)r.Bits(32);
        var details=new EdServerOperationDetail[r.Count(MaximumStateEntries)];
        for(var i=0;i<details.Length;i++)details[i]=new(r.Text(MaximumStateTextBytes),r.Text(MaximumStateTextBytes),r.Text(MaximumStateTextBytes));
        var objectives=new EdServerOperationObjective[r.Count(MaximumStateEntries)];
        for(var i=0;i<objectives.Length;i++)
        {
            var key=r.Text(MaximumStateTextBytes);var text=r.Text(MaximumStateTextBytes);
            var a=(byte)r.Bits(8);var b=(byte)r.Bits(8);var c=(uint)r.Bits(32);var d=(uint)r.Bits(32);
            EdServerOperationTimer? timer=r.Bits(1)!=0?new((uint)r.Bits(32),r.Bits(64)):null;
            objectives[i]=new(key,text,a,b,c,d,timer);
        }
        if(r.Count(MaximumStateEntries)!=0)return null;
        var values=new (ulong Key,uint Value)[r.Count(MaximumStateEntries)];
        for(var i=0;i<values.Length;i++)values[i]=(r.Bits(64),(uint)r.Bits(32));
        var jumps=new EdServerOperationJump[r.Count(MaximumStateEntries)];
        for(var i=0;i<jumps.Length;i++)jumps[i]=new(r.Bits(64),(uint)r.Bits(32),r.Bits(64),r.Bits(64));
        var set=new ulong[r.Count(MaximumStateEntries)];
        for(var i=0;i<set.Length;i++)set[i]=r.Bits(64);
        if(!r.End)throw new InvalidDataException("Native operation state has trailing data.");
        return new(operation,details,objectives,values,jumps,set);
    }
    /// <summary>RPC110 from a decoded state (list 3 empty).</summary>
    public static EdServerMissionWire WriteState(EdServerOperationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if(new[]{state.Details.Count,state.Objectives.Count,state.Values.Count,state.Jumps.Count,state.Set.Count}.Any(n=>n>MaximumStateEntries))
            throw new ArgumentException("Operation state exceeds the private bound.");
        var bits=8+32+6*16;
        foreach(var detail in state.Details)bits+=3*32+8*(Bounded(detail.A).Length+Bounded(detail.B).Length+Bounded(detail.C).Length);
        foreach(var o in state.Objectives)bits+=2*32+8*(Bounded(o.Key).Length+Bounded(o.Text).Length)+8+8+32+32+1+32+64;
        bits+=state.Values.Count*96+state.Jumps.Count*224+state.Set.Count*64;
        var w=new EdServerMissionBitWriter(bits);
        w.U8(WingReplyMethod).U32(state.OperationId).Count(state.Details.Count);
        foreach(var detail in state.Details)w.Text(detail.A).Text(detail.B).Text(detail.C);
        w.Count(state.Objectives.Count);
        foreach(var o in state.Objectives)
        {
            w.Text(o.Key).Text(o.Text).U8(o.A).U8(o.B).U32(o.C).U32(o.D).Bool(o.Timer is not null);
            if(o.Timer is {} timer)w.U32(timer.Duration).U64(timer.Start);
        }
        w.Count(0).Count(state.Values.Count);
        foreach(var (key,value) in state.Values)w.U64(key).U32(value);
        w.Count(state.Jumps.Count);
        foreach(var jump in state.Jumps){ArgumentNullException.ThrowIfNull(jump);w.U64(jump.Bodysite).U32(jump.Key).U64(jump.In).U64(jump.Out);}
        w.Count(state.Set.Count);
        foreach(var value in state.Set)w.U64(value);
        return new(w.Bits,w.ToBytes());
    }
    private static EdServerMissionText Bounded(EdServerMissionText text)=>
        text.Length>MaximumStateTextBytes?throw new ArgumentException("Operation state text exceeds the private bound."):text;

    /// <summary>The "no time" value of a jump time (EXE 223AF60: c or d == -1 resets the jump node's time).</summary>
    public const ulong NoTime=ulong.MaxValue;
    /// <summary>
    /// The state with its absolute game-clock times (Unix seconds) moved by <paramref name="seconds"/>: every list 5 jump-in and jump-out time
    /// except <see cref="NoTime"/>, and every list 2 objective timer's start other than 0 (the U64 after the timer flag and the U32 duration). Nothing else
    /// changes. A value the shift would carry out of the U64 range (never real Unix seconds) is kept.
    /// </summary>
    public static EdServerOperationState Shift(EdServerOperationState state,long seconds)
    {
        ArgumentNullException.ThrowIfNull(state);
        ulong Move(ulong value)
        {
            if(value==NoTime)return value;
            var magnitude=seconds==long.MinValue?1UL<<63:(ulong)Math.Abs(seconds);
            return seconds>=0?(value<NoTime-magnitude?value+magnitude:value):(value>=magnitude?value-magnitude:value);
        }
        return state with
        {
            Objectives=state.Objectives.Select(o=>o.Timer is {Start:not 0} t?o with{Timer=t with{Start=Move(t.Start)}}:o).ToArray(),
            Jumps=state.Jumps.Select(j=>j with{In=Move(j.In),Out=Move(j.Out)}).ToArray(),
        };
    }
    /// <summary>
    /// A recorded RPC110 addressed to <paramref name="operationId"/> with its absolute times moved by <paramref name="seconds"/> (<see cref="Shift"/>).
    /// A state that is not decoded (list 3 non-empty, or a grammar this reader does not take) is only readdressed; <c>Rebased</c> is false then.
    /// </summary>
    public static (byte[] Payload,bool Rebased) Rebase(ReadOnlySpan<byte> payload,int payloadBits,uint operationId,long seconds)
    {
        EdServerOperationState? state;
        try{state=TryReadState(payload,payloadBits);}catch(InvalidDataException)when(payload.Length>0&&payload[0]==WingReplyMethod){state=null;}
        if(state is null)return (Readdress(payload,payloadBits,operationId),false);
        using var wire=WriteState(Shift(state,seconds) with{OperationId=operationId});
        if(wire.PayloadBits!=payloadBits)throw new InvalidDataException("A rebased operation state changed its size.");
        return (wire.CopyPayload(),true);
    }

    /// <summary>The operation id a reply of the data group (RPC107..113) is addressed to.</summary>
    public static uint OperationOf(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits<8+32||payload.Length!=(payloadBits+7)/8)throw new InvalidDataException("Not a native operation data reply.");
        return BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]);
    }

    /// <summary>
    /// Every placement block whose frame names <paramref name="system"/> (low 55 bits) and whose six doubles are finite, by bit offset. Used to
    /// describe a captured RPC107 (EVIDENCE: 16 such blocks at fixed offsets in both solo samples; they are the only per-site content).
    /// </summary>
    public static IReadOnlyList<(int Bit,EdServerOperationPlacement Placement)> FindPlacements(ReadOnlySpan<byte> payload,int payloadBits,ulong system)
    {
        const ulong mask=0x007F_FFFF_FFFF_FFFFUL;var found=new List<(int,EdServerOperationPlacement)>();
        for(var bit=8;bit+PlacementBits<=payloadBits;bit++)
        {
            var r=new Reader(payload,payloadBits,bit);
            if((r.Bits(64)&mask)!=(system&mask))continue;
            r=new Reader(payload,payloadBits,bit);var placement=ReadPlacement(ref r);
            if(double.IsFinite(placement.X)&&double.IsFinite(placement.Y)&&double.IsFinite(placement.Z)&&double.IsFinite(placement.RotationX)
                &&double.IsFinite(placement.RotationY)&&double.IsFinite(placement.RotationZ))found.Add((bit,placement));
        }
        return found;
    }

    /// <summary>Stage parameter names whose U64 value is a minor faction id (RPC107 stage parameter maps).</summary>
    public static readonly IReadOnlyList<string> FactionParameters=["PrimaryFactionID","SecondaryFactionID"];
    /// <summary>The name <see cref="FindFactionParameters"/> gives a site element's owner faction.</summary>
    public const string SiteFaction="Site";
    /// <summary>
    /// Every faction parameter value of a captured RPC107: the FString name (U32 length + bytes, at any bit offset) directly followed by a U64
    /// faction id. EVIDENCE (3 captured templates): each stage parameter map names its keys twice; the first occurrence is followed by a type
    /// byte and the next key (a U64 above 2^60 when read as a value), the second by the value. Faction ids are below 2^60 (index &lt;&lt; 55 | home
    /// system, or a small fixed id), so only the value occurrence qualifies.
    /// </summary>
    public static IReadOnlyList<(int Bit,string Name,ulong Faction)> FindFactionParameters(ReadOnlySpan<byte> payload,int payloadBits)
    {
        var found=new List<(int,string,ulong)>();
        foreach(var name in FactionParameters)
        {
            var text=System.Text.Encoding.ASCII.GetBytes(name);var span=32+8*text.Length;
            for(var bit=8;bit+span+64<=payloadBits;bit++)
            {
                var r=new Reader(payload,payloadBits,bit);
                if(r.Bits(32)!=(ulong)text.Length)continue;
                var match=true;
                for(var i=0;i<text.Length&&match;i++)match=r.Bits(8)==text[i];
                if(!match)continue;
                var value=r.Bits(64);
                if(value is >0 and <1UL<<60)found.Add((bit+span,name,value));
            }
        }
        // Site elements: FString name, U64 market id (127000000..127001000, or all ones for none), U64 kind (below 2^16), U8 0, U64 owner
        // faction. EVIDENCE (3 templates): runners (a fixed owner), the megaship and the target site; the megaship's and the target's owners
        // equal the stage maps' primary or secondary faction.
        for(var bit=8;bit+32+136+64<=payloadBits;bit++)
        {
            var r=new Reader(payload,payloadBits,bit);
            var length=r.Bits(32);
            if(length is <4 or >80||bit+32+(int)length*8+136+64>payloadBits)continue;
            var printable=true;
            for(var i=0;i<(int)length&&printable;i++)printable=r.Bits(8) is >=32 and <127;
            if(!printable)continue;
            var market=r.Bits(64);var kind=r.Bits(64);
            if(!(market is >=127000000 and <=127001000||market==ulong.MaxValue)||kind>=1<<16||r.Bits(8)!=0)continue;
            var at=bit+32+(int)length*8+136;var owner=r.Bits(64);
            if(owner is >0 and <1UL<<60)found.Add((at,SiteFaction,owner));
        }
        return found.OrderBy(item=>item.Item1).ToArray();
    }
    /// <summary>A copy of an RPC107 payload with the U64 at each given bit offset replaced (the offsets of <see cref="FindFactionParameters"/>).</summary>
    public static byte[] ReplaceValues(ReadOnlySpan<byte> payload,int payloadBits,IEnumerable<(int Bit,ulong Value)> values)
    {
        if(payloadBits<8+32||payload.Length!=(payloadBits+7)/8||payload[0]!=DataReplyMethod)throw new InvalidDataException("Not a native operation data reply.");
        var copy=payload.ToArray();
        foreach(var (bit,value) in values)
        {
            if(bit<40||bit+64>payloadBits)throw new InvalidDataException("A replaced value lies outside the operation data.");
            for(var i=0;i<64;i++)
            {
                var p=bit+i;var mask=(byte)(1<<(p%8));
                copy[p/8]=(byte)(((value>>i)&1)!=0?copy[p/8]|mask:copy[p/8]&~mask);
            }
        }
        return copy;
    }

    private static EdServerOperationPlacement ReadPlacement(ref Reader r)
    {
        var frame=r.Bits(64);var values=new double[6];
        for(var i=0;i<6;i++)values[i]=BitConverter.UInt64BitsToDouble(r.Bits(64));
        return new(frame,values[0],values[1],values[2],values[3],values[4],values[5],r.Bits(1)!=0);
    }

    private ref struct Reader(ReadOnlySpan<byte> data,int limit,int position)
    {
        private readonly ReadOnlySpan<byte> data=data;
        private int p=position;
        public readonly bool End=>p==limit;
        public ulong Bits(int count)
        {
            if(count is <0 or >64||p>limit-count)throw new InvalidDataException("Truncated native operation payload.");
            ulong value=0;for(var i=0;i<count;i++,p++)value|=(ulong)((data[p/8]>>(p%8))&1)<<i;return value;
        }
        public int Count(int maximum)
        {
            var exponent=(int)Bits(5);var value=((1UL<<exponent)|Bits(exponent))-1;
            if(value>(ulong)maximum)throw new InvalidDataException("Native operation count exceeds the private bound.");
            return (int)value;
        }
        public EdServerMissionText Text(int maximum)
        {
            var length=Bits(32);
            if(length>(ulong)maximum||(long)length*8>limit-p)throw new InvalidDataException("Truncated native operation string.");
            var bytes=new byte[length];for(var i=0;i<bytes.Length;i++)bytes[i]=(byte)Bits(8);
            try{return new(bytes);}finally{CryptographicOperations.ZeroMemory(bytes);}
        }
    }
}
