using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>One keyed bag entry: the U8 key and its typed value.</summary>
public readonly record struct ScenarioKeyed<T>(byte Key,T Value);
/// <summary>Three U32 words (9FA210).</summary>
public readonly record struct ScenarioTriple(uint A,uint B,uint C);

/// <summary>
/// The scenario property bag (reader 29C3D90): twelve keyed lists in this fixed order, each a compressed count and
/// (U8 key, value) entries. An empty bag is 60 bits.
/// </summary>
public sealed record ScenarioPropertyBag(
    IReadOnlyList<ScenarioKeyed<string>> Strings,IReadOnlyList<ScenarioKeyed<uint>> Numbers,IReadOnlyList<ScenarioKeyed<long>> Signed,
    IReadOnlyList<ScenarioKeyed<byte>> Bytes,IReadOnlyList<ScenarioKeyed<ulong>> Ids,IReadOnlyList<ScenarioKeyed<IReadOnlyList<string>>> StringLists,
    IReadOnlyList<ScenarioKeyed<IReadOnlyList<uint>>> NumberLists,IReadOnlyList<ScenarioKeyed<IReadOnlyList<long>>> SignedLists,
    IReadOnlyList<ScenarioKeyed<IReadOnlyList<byte>>> ByteLists,IReadOnlyList<ScenarioKeyed<IReadOnlyList<ulong>>> IdLists,
    IReadOnlyList<ScenarioKeyed<ScenarioPose>> Poses,IReadOnlyList<ScenarioKeyed<ScenarioTriple>> Triples)
{
    public static readonly ScenarioPropertyBag Empty=new([],[],[],[],[],[],[],[],[],[],[],[]);
    public static ScenarioPropertyBag WithIds(params ScenarioKeyed<ulong>[] ids)=>Empty with{Ids=ids};
}

/// <summary>The 136/138 target set (29C3820): four U64, a string vector and a U64 vector.</summary>
public sealed record ScenarioTargetSet(ulong First,ulong Second,ulong Third,ulong Fourth,IReadOnlyList<string> Names,IReadOnlyList<ulong> Ids)
{
    public static readonly ScenarioTargetSet None=new(ulong.MaxValue,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue,[],[]);
}

/// <summary>
/// RPC136 (client scenario request, reader 29A2670). <see cref="Handle"/> is the client's request counter (repeated unchanged
/// on retries); <see cref="Requester"/> is the requesting commander's id (never log it). Field meaning of A..G is not proven:
/// structure scenarios carried G = 8000.0f (the start distance) and E = F = 0xFFFFFFFF.
/// </summary>
public sealed record ScenarioRequest(uint Handle,string Name,ScenarioPose Pose,ulong A,ulong B,ScenarioTargetSet Targets,ulong C,ulong D,
    uint E,uint F,uint G,string Detail,ulong Requester);

/// <summary>
/// RPC145 (client encounter request, thunk 2A11ED0): U32, U64, then the RPC136 shape (U32 handle + the 29A2670 request body), an FString
/// and a U64, each group byte-padded. EVIDENCE (four private sessions, 23 frames, all decode to their exact width and re-encode bit for bit): the handle is the
/// parent RPC136 handle (the Generate_Encounters request sent just before it), the body names the encounter (ME_* or Encounter_*) at the
/// parent's position, its own requester is all ones and <see cref="Commander"/> equals the requester the official opener carried (bag
/// U64[5]). INFERRED: <see cref="Account"/> is a per-account constant; <see cref="Overrides"/> is the mission's XML override text;
/// <see cref="Mission"/> equals the body's first target (a mission id). Never log the ids or the text.
/// </summary>
public sealed record ScenarioEncounterRequest(uint Account,ulong Commander,ScenarioRequest Request,string Overrides,ulong Mission);

/// <summary>RPC150 typed payload (29C3A10): U8 type; 5 = U8 + items, 7/8/9 = U8, 21 = three U8, any other type has no body.</summary>
public sealed record ScenarioEventPayload(byte Type,IReadOnlyList<byte> Values,IReadOnlyList<ScenarioEventPayloadItem> Items)
{
    /// <summary>The default (0x33) the native reader stores for "no payload".</summary>
    public static readonly ScenarioEventPayload None=new(0x33,[],[]);
    internal static int ValueCount(byte type)=>type switch{5 or 7 or 8 or 9=>1,21=>3,_=>0};
}
public readonly record struct ScenarioEventPayloadItem(string Text,uint Number,bool Flag);
/// <summary>RPC150 reference entry (25A6890).</summary>
public sealed record ScenarioEventReference(ulong First,ulong Second,string Text,string Detail,int Number);
/// <summary>RPC150 object entry (25CC140).</summary>
public sealed record ScenarioEventObject(ulong First,ulong Second,ulong Third,ulong Fourth,byte ByteA,byte ByteB,byte ByteC,string Name,
    uint NumberA,uint NumberB,uint NumberC,(uint Number,ulong Id)? Optional,IReadOnlyList<ulong> IdsA,string Text,ulong Id,bool Flag,
    IReadOnlyList<ulong> IdsB,string Label,uint NumberD,int Signed);

/// <summary>RPC150 server scenario event: bag, kind, message id (acknowledged by RPC141/RPC152), scenario id (RPC148) and payload.</summary>
public sealed record ScenarioEvent(ScenarioPropertyBag Bag,byte Kind,ulong Message,ulong Scenario,ScenarioEventPayload Payload,
    IReadOnlyList<ScenarioEventReference> References,IReadOnlyList<ScenarioEventObject> Objects);

/// <summary>RPC138 sub-record: bag, U8, U64 (29A3C40 element).</summary>
public sealed record ScenarioReportState(ScenarioPropertyBag Bag,byte Kind,ulong Id);
public sealed record ScenarioReportObject(ulong Key,ScenarioPropertyBag Bag,IReadOnlyList<ScenarioReportState> States);
public sealed record ScenarioReportGroup(ulong Id,IReadOnlyList<string> Names,ScenarioTriple Values);
public sealed record ScenarioReportRoot(ScenarioPropertyBag Bag,ulong Requester,bool FlagA,bool FlagB,IReadOnlyList<ScenarioTargetSet> Targets,string Name);
/// <summary>RPC138 periodic client scenario report (29B71F0), ~every 3 s while a scenario is active; never answered.</summary>
public sealed record ScenarioReport(IReadOnlyList<ScenarioReportObject> Objects,IReadOnlyList<ScenarioReportState> States,IReadOnlyList<ulong> IdsA,
    IReadOnlyList<(ulong Id,string Name)> NamesA,IReadOnlyList<(ulong Id,string Name)> NamesB,IReadOnlyList<ScenarioReportGroup> Groups,
    ScenarioReportRoot Root,IReadOnlyList<ulong> IdsB,IReadOnlyList<ulong> IdsC,bool Flag);

/// <summary>
/// Scenario state-machine channel on the ServerAdmin controller, build 334925, all calls letter 23, flag clear.
/// Client to server (aligned mode 3; each argument group is byte-padded): RPC136 request, RPC138 report, RPC139 leave (no
/// arguments), RPC141 event acknowledgement {U64 message, Bool accepted, Bool flag}, RPC142 confirmation {U64}, RPC144 Bool
/// subscription, RPC145 encounter request (<see cref="ScenarioEncounterRequest"/>). Server to client (unaligned): RPC148 started {FString name, U64 scenario id, 3 doubles position},
/// RPC149 stopped {FString name, U64 scenario id}, RPC150 event, RPC152 acknowledgement result {U64 message, U64 value},
/// RPC153 confirmation result {U64}. Grammar from the readers behind descriptors 5309EE8..5309F78 (thunks 2A11A90..2A12220);
/// evidence: all 877 recorded frames (two private sessions) decode to their exact width with zero padding and re-encode
/// bit for bit (the private corpus test).
/// </summary>
public static class EdServerScenarioChannelCodec
{
    public const byte RequestMethod=136,ReportMethod=138,LeaveMethod=139,AcknowledgeMethod=141,ConfirmMethod=142,SubscribeMethod=144,
        EncounterMethod=145,StartedMethod=148,StoppedMethod=149,EventMethod=150,AcknowledgeResultMethod=152,ConfirmResultMethod=153;
    /// <summary>The opener event kind: sent once after the client subscribes (RPC144 true) to a started scenario.</summary>
    public const byte OpenerKind=84;
    /// <summary>The opener bag key that carries the requester (RPC136 last U64).</summary>
    public const byte RequesterKey=5;
    public const int MaximumText=4096,MaximumCount=4096;

    public static bool IsClientMethod(byte method)=>method is RequestMethod or ReportMethod or LeaveMethod or AcknowledgeMethod or ConfirmMethod or SubscribeMethod or EncounterMethod;

    // ---- client calls (method byte included) ----
    public static ScenarioRequest ReadRequest(ReadOnlySpan<byte> payload,int bits,bool aligned)
    {
        var r=Open(payload,bits,RequestMethod,aligned);
        var request=ReadRequestBody(r);r.End();return request;
    }
    public static byte[] WriteRequest(ScenarioRequest request,bool aligned,out int bits)
    {
        ArgumentNullException.ThrowIfNull(request);
        var w=new Writer(aligned);w.U8(RequestMethod);WriteRequestBody(w,request);
        return w.Finish(out bits);
    }
    public static ScenarioEncounterRequest ReadEncounter(ReadOnlySpan<byte> payload,int bits,bool aligned)
    {
        var r=Open(payload,bits,EncounterMethod,aligned);
        var account=r.U32();r.Align();var commander=r.U64();r.Align();var request=ReadRequestBody(r);
        var overrides=r.Text();r.Align();var mission=r.U64();r.Align();r.End();
        return new(account,commander,request,overrides,mission);
    }
    public static byte[] WriteEncounter(ScenarioEncounterRequest encounter,bool aligned,out int bits)
    {
        ArgumentNullException.ThrowIfNull(encounter);
        var w=new Writer(aligned);w.U8(EncounterMethod);w.U32(encounter.Account);w.Align();w.U64(encounter.Commander);w.Align();
        WriteRequestBody(w,encounter.Request);w.Text(encounter.Overrides);w.Align();w.U64(encounter.Mission);w.Align();
        return w.Finish(out bits);
    }
    /// <summary>U32 handle, padding, the 29A2670 body, padding: the RPC136 arguments, embedded unchanged in RPC145.</summary>
    private static ScenarioRequest ReadRequestBody(Reader r)
    {
        var handle=r.U32();r.Align();
        var request=new ScenarioRequest(handle,r.Text(),r.Pose(),r.U64(),r.U64(),r.Targets(),r.U64(),r.U64(),r.U32(),r.U32(),r.U32(),r.Text(),r.U64());
        r.Align();return request;
    }
    private static void WriteRequestBody(Writer w,ScenarioRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        w.U32(request.Handle);w.Align();w.Text(request.Name);w.Pose(request.Pose);w.U64(request.A);w.U64(request.B);
        w.Targets(request.Targets);w.U64(request.C);w.U64(request.D);w.U32(request.E);w.U32(request.F);w.U32(request.G);w.Text(request.Detail);w.U64(request.Requester);w.Align();
    }
    public static ScenarioReport ReadReport(ReadOnlySpan<byte> payload,int bits,bool aligned)
    {
        // A report may exceed the 64 Kbit call bound: up to 241,448 bits in full-20261101-072857 (the first report after a subscribe carried
        // 673 groups and named the new avatar). A report near a surface settlement exceeded the old 2^18 envelope bound (TEST 2026-11-18):
        // the incoming envelope bound applies (what one reassembled fragment message carries).
        var r=Open(payload,bits,ReportMethod,aligned,EdServerCallEnvelopeCodec.MaximumIncomingEnvelopePayloadBits);
        var objects=r.List(x=>new ScenarioReportObject(x.U64(),x.Bag(),x.List(ReadState)));
        var states=r.List(ReadState);var idsA=r.List(x=>x.U64());
        var namesA=r.List(x=>(x.U64(),x.Text()));var namesB=r.List(x=>(x.U64(),x.Text()));
        var groups=r.List(x=>new ScenarioReportGroup(x.U64(),x.List(y=>y.Text()),x.Triple()));
        var bag=r.Bag();var requester=r.U64();var flagA=r.Bool();var flagB=r.Bool();var count=r.U32();
        if(count>MaximumCount)throw new InvalidDataException("Native scenario report exceeds the private bound.");
        var targets=new ScenarioTargetSet[count];for(var i=0;i<targets.Length;i++)targets[i]=r.Targets();
        var root=new ScenarioReportRoot(bag,requester,flagA,flagB,targets,r.Text());
        var report=new ScenarioReport(objects,states,idsA,namesA,namesB,groups,root,r.List(x=>x.U64()),r.List(x=>x.U64()),r.Bool());
        r.Align();r.End();return report;
        static ScenarioReportState ReadState(Reader x)=>new(x.Bag(),x.U8(),x.U64());
    }
    public static byte[] WriteReport(ScenarioReport report,bool aligned,out int bits)
    {
        ArgumentNullException.ThrowIfNull(report);
        var w=new Writer(aligned,EdServerCallEnvelopeCodec.MaximumIncomingEnvelopePayloadBits);w.U8(ReportMethod);
        w.List(report.Objects,(x,o)=>{x.U64(o.Key);x.Bag(o.Bag);x.List(o.States,WriteState);});
        w.List(report.States,WriteState);w.List(report.IdsA,(x,v)=>x.U64(v));
        w.List(report.NamesA,(x,v)=>{x.U64(v.Id);x.Text(v.Name);});w.List(report.NamesB,(x,v)=>{x.U64(v.Id);x.Text(v.Name);});
        w.List(report.Groups,(x,g)=>{x.U64(g.Id);x.List(g.Names,(y,s)=>y.Text(s));x.Triple(g.Values);});
        w.Bag(report.Root.Bag);w.U64(report.Root.Requester);w.Bool(report.Root.FlagA);w.Bool(report.Root.FlagB);
        w.U32((uint)report.Root.Targets.Count);foreach(var target in report.Root.Targets)w.Targets(target);w.Text(report.Root.Name);
        w.List(report.IdsB,(x,v)=>x.U64(v));w.List(report.IdsC,(x,v)=>x.U64(v));w.Bool(report.Flag);w.Align();
        return w.Finish(out bits);
        static void WriteState(Writer x,ScenarioReportState s){x.Bag(s.Bag);x.U8(s.Kind);x.U64(s.Id);}
    }
    public static (ulong Message,bool Accepted,bool Flag) ReadAcknowledge(ReadOnlySpan<byte> payload,int bits,bool aligned)
    {
        var r=Open(payload,bits,AcknowledgeMethod,aligned);
        var message=r.U64();r.Align();var accepted=r.Bool();r.Align();var flag=r.Bool();r.Align();r.End();return (message,accepted,flag);
    }
    public static byte[] WriteAcknowledge(ulong message,bool accepted,bool flag,bool aligned,out int bits)
    {var w=new Writer(aligned);w.U8(AcknowledgeMethod);w.U64(message);w.Align();w.Bool(accepted);w.Align();w.Bool(flag);w.Align();return w.Finish(out bits);}
    public static ulong ReadConfirm(ReadOnlySpan<byte> payload,int bits,bool aligned)
    {var r=Open(payload,bits,ConfirmMethod,aligned);var message=r.U64();r.Align();r.End();return message;}
    public static byte[] WriteConfirm(ulong message,bool aligned,out int bits){var w=new Writer(aligned);w.U8(ConfirmMethod);w.U64(message);w.Align();return w.Finish(out bits);}
    public static bool ReadSubscribe(ReadOnlySpan<byte> payload,int bits,bool aligned)
    {var r=Open(payload,bits,SubscribeMethod,aligned);var active=r.Bool();r.Align();r.End();return active;}
    public static byte[] WriteSubscribe(bool active,bool aligned,out int bits){var w=new Writer(aligned);w.U8(SubscribeMethod);w.Bool(active);w.Align();return w.Finish(out bits);}
    public static void ReadLeave(ReadOnlySpan<byte> payload,int bits){var r=Open(payload,bits,LeaveMethod,false);r.End();}

    // ---- server pushes (method byte included, unaligned) ----
    public static EdServerCallEnvelope CreateStarted(ulong controller,string name,ulong scenario,double x,double y,double z)
    {var w=new Writer(false);w.U8(StartedMethod);w.Text(name);w.U64(scenario);w.Double(x);w.Double(y);w.Double(z);return w.Envelope(controller);}
    public static (string Name,ulong Scenario,double X,double Y,double Z) ReadStarted(ReadOnlySpan<byte> payload,int bits)
    {var r=Open(payload,bits,StartedMethod,false);var value=(r.Text(),r.U64(),r.Double(),r.Double(),r.Double());r.End();return value;}
    public static EdServerCallEnvelope CreateStopped(ulong controller,string name,ulong scenario)
    {var w=new Writer(false);w.U8(StoppedMethod);w.Text(name);w.U64(scenario);return w.Envelope(controller);}
    public static (string Name,ulong Scenario) ReadStopped(ReadOnlySpan<byte> payload,int bits)
    {var r=Open(payload,bits,StoppedMethod,false);var value=(r.Text(),r.U64());r.End();return value;}
    public static EdServerCallEnvelope CreateEvent(ulong controller,ScenarioEvent value)
    {var w=new Writer(false);w.U8(EventMethod);WriteEventBody(w,value);return w.Envelope(controller);}
    /// <summary>The recorded opener (4/4 starts, 8+287 bits): bag {U64[5] = requester}, kind 84, no payload, no vectors.</summary>
    public static ScenarioEvent Opener(ulong message,ulong scenario,ulong requester)
        =>new(ScenarioPropertyBag.WithIds(new ScenarioKeyed<ulong>(RequesterKey,requester)),OpenerKind,message,scenario,ScenarioEventPayload.None,[],[]);
    public static ScenarioEvent ReadEvent(ReadOnlySpan<byte> payload,int bits)
    {var r=Open(payload,bits,EventMethod,false);var value=ReadEventBody(r);r.End();return value;}
    /// <summary>Exact decode of RPC150 argument bits (method byte excluded), the form a private capture stores.</summary>
    public static ScenarioEvent ReadEventArguments(ReadOnlySpan<byte> arguments,int bits)
    {var r=new Reader(arguments,bits,false);var value=ReadEventBody(r);r.End();return value;}
    public static EdServerCallEnvelope CreateAcknowledgeResult(ulong controller,ulong message,ulong value)
    {var w=new Writer(false);w.U8(AcknowledgeResultMethod);w.U64(message);w.U64(value);return w.Envelope(controller);}
    public static (ulong Message,ulong Value) ReadAcknowledgeResult(ReadOnlySpan<byte> payload,int bits)
    {var r=Open(payload,bits,AcknowledgeResultMethod,false);var value=(r.U64(),r.U64());r.End();return value;}
    public static EdServerCallEnvelope CreateConfirmResult(ulong controller,ulong message)
    {var w=new Writer(false);w.U8(ConfirmResultMethod);w.U64(message);return w.Envelope(controller);}
    public static ulong ReadConfirmResult(ReadOnlySpan<byte> payload,int bits)
    {var r=Open(payload,bits,ConfirmResultMethod,false);var value=r.U64();r.End();return value;}

    /// <summary>
    /// Decode any channel method from capture argument bits (method byte excluded) and re-encode it; true when the
    /// re-encoding equals the input bit for bit. Client calls use the aligned mode-3 form, server pushes the unaligned one.
    /// </summary>
    public static bool RoundTripsArguments(byte method,ReadOnlySpan<byte> arguments,int bits)
    {
        var payload=new byte[(bits+8+7)/8];payload[0]=method;
        for(var bit=0;bit<bits;bit++)if((arguments[bit/8]>>(bit%8)&1)!=0)payload[(bit+8)/8]|=(byte)(1<<((bit+8)%8));
        var total=bits+8;byte[] again;int againBits;
        switch(method)
        {
            case RequestMethod:again=WriteRequest(ReadRequest(payload,total,true),true,out againBits);break;
            case EncounterMethod:again=WriteEncounter(ReadEncounter(payload,total,true),true,out againBits);break;
            case ReportMethod:again=WriteReport(ReadReport(payload,total,true),true,out againBits);break;
            case LeaveMethod:ReadLeave(payload,total);again=[LeaveMethod];againBits=8;break;
            case AcknowledgeMethod:{var a=ReadAcknowledge(payload,total,true);again=WriteAcknowledge(a.Message,a.Accepted,a.Flag,true,out againBits);break;}
            case ConfirmMethod:again=WriteConfirm(ReadConfirm(payload,total,true),true,out againBits);break;
            case SubscribeMethod:again=WriteSubscribe(ReadSubscribe(payload,total,true),true,out againBits);break;
            case StartedMethod:{var s=ReadStarted(payload,total);using var e=CreateStarted(1,s.Name,s.Scenario,s.X,s.Y,s.Z);again=e.CopyPayload();againBits=e.PayloadBits;break;}
            case StoppedMethod:{var s=ReadStopped(payload,total);using var e=CreateStopped(1,s.Name,s.Scenario);again=e.CopyPayload();againBits=e.PayloadBits;break;}
            case EventMethod:{using var e=CreateEvent(1,ReadEvent(payload,total));again=e.CopyPayload();againBits=e.PayloadBits;break;}
            case AcknowledgeResultMethod:{var s=ReadAcknowledgeResult(payload,total);using var e=CreateAcknowledgeResult(1,s.Message,s.Value);again=e.CopyPayload();againBits=e.PayloadBits;break;}
            case ConfirmResultMethod:{using var e=CreateConfirmResult(1,ReadConfirmResult(payload,total));again=e.CopyPayload();againBits=e.PayloadBits;break;}
            default:throw new ArgumentException("Not a scenario channel method.");
        }
        return againBits==total&&again.AsSpan().SequenceEqual(payload);
    }

    private static ScenarioEvent ReadEventBody(Reader r)
    {
        var bag=r.Bag();var kind=r.U8();var message=r.U64();var scenario=r.U64();
        var type=r.U8();var values=new byte[ScenarioEventPayload.ValueCount(type)];
        for(var i=0;i<values.Length&&i<1;i++)values[i]=r.U8();
        var items=type==5?r.List(x=>new ScenarioEventPayloadItem(x.Text(),x.U32(),x.Bool())):[];
        for(var i=1;i<values.Length;i++)values[i]=r.U8();
        var references=r.List(x=>new ScenarioEventReference(x.U64(),x.U64(),x.Text(),x.Text(),(int)x.U32()));
        var objects=r.List(x=>new ScenarioEventObject(x.U64(),x.U64(),x.U64(),x.U64(),x.U8(),x.U8(),x.U8(),x.Text(),x.U32(),x.U32(),x.U32(),
            x.Bool()?(x.U32(),x.U64()):null,x.List(y=>y.U64()),x.Text(),x.U64(),x.Bool(),x.List(y=>y.U64()),x.Text(),x.U32(),(int)x.U32()));
        return new(bag,kind,message,scenario,new(type,values,items),references,objects);
    }
    private static void WriteEventBody(Writer w,ScenarioEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        w.Bag(value.Bag);w.U8(value.Kind);w.U64(value.Message);w.U64(value.Scenario);
        var payload=value.Payload;
        if(payload.Values.Count!=ScenarioEventPayload.ValueCount(payload.Type)||payload.Type!=5&&payload.Items.Count!=0)
            throw new ArgumentException("Invalid native scenario event payload.");
        w.U8(payload.Type);
        if(payload.Values.Count>0)w.U8(payload.Values[0]);
        if(payload.Type==5)w.List(payload.Items,(x,i)=>{x.Text(i.Text);x.U32(i.Number);x.Bool(i.Flag);});
        for(var i=1;i<payload.Values.Count;i++)w.U8(payload.Values[i]);
        w.List(value.References,(x,v)=>{x.U64(v.First);x.U64(v.Second);x.Text(v.Text);x.Text(v.Detail);x.U32((uint)v.Number);});
        w.List(value.Objects,(x,o)=>
        {
            x.U64(o.First);x.U64(o.Second);x.U64(o.Third);x.U64(o.Fourth);x.U8(o.ByteA);x.U8(o.ByteB);x.U8(o.ByteC);x.Text(o.Name);
            x.U32(o.NumberA);x.U32(o.NumberB);x.U32(o.NumberC);
            x.Bool(o.Optional.HasValue);if(o.Optional is {} optional){x.U32(optional.Number);x.U64(optional.Id);}
            x.List(o.IdsA,(y,v)=>y.U64(v));x.Text(o.Text);x.U64(o.Id);x.Bool(o.Flag);x.List(o.IdsB,(y,v)=>y.U64(v));x.Text(o.Label);x.U32(o.NumberD);x.U32((uint)o.Signed);
        });
    }

    private static Reader Open(ReadOnlySpan<byte> payload,int bits,byte method,bool aligned,int maximumBits=EdServerCallEnvelopeCodec.MaximumPayloadBits)
    {
        if(bits<8||bits>maximumBits||payload.Length!=(bits+7)/8)throw new InvalidDataException("Invalid native scenario call bound.");
        var r=new Reader(payload,bits,aligned);
        if(r.U8()!=method)throw new InvalidDataException("Invalid native scenario call method.");
        return r;
    }

    private sealed class Reader(ReadOnlySpan<byte> source,int bits,bool aligned)
    {
        private readonly byte[] buffer=source.ToArray();private int p;
        internal ulong Bits(int count)
        {
            if(count is <0 or >64||p+count>bits)throw new InvalidDataException("Truncated native scenario call.");
            ulong value=0;for(var bit=0;bit<count;bit++,p++)value|=(ulong)((buffer[p/8]>>(p%8))&1)<<bit;return value;
        }
        internal byte U8()=>(byte)Bits(8);
        internal uint U32()=>(uint)Bits(32);
        internal ulong U64()=>Bits(64);
        internal bool Bool()=>Bits(1)!=0;
        internal double Double()=>BitConverter.UInt64BitsToDouble(Bits(64));
        internal uint Count()
        {
            var exponent=(int)Bits(5);var value=(1UL<<exponent)+Bits(exponent)-1;
            if(value>MaximumCount)throw new InvalidDataException("Native scenario list exceeds the private bound.");
            return (uint)value;
        }
        internal string Text()
        {
            var length=Bits(32);
            if(length>MaximumText)throw new InvalidDataException("Native scenario text exceeds the private bound.");
            var chars=new char[length];for(var i=0;i<chars.Length;i++)chars[i]=(char)Bits(8);return new string(chars);
        }
        internal ScenarioPose Pose()=>new(U64(),Double(),Double(),Double(),Double(),Double(),Double(),Bool());
        internal ScenarioTriple Triple()=>new(U32(),U32(),U32());
        internal ScenarioTargetSet Targets()=>new(U64(),U64(),U64(),U64(),List(x=>x.Text()),List(x=>x.U64()));
        internal T[] List<T>(Func<Reader,T> item){var items=new T[Count()];for(var i=0;i<items.Length;i++)items[i]=item(this);return items;}
        internal ScenarioPropertyBag Bag()=>new(
            List(x=>new ScenarioKeyed<string>(x.U8(),x.Text())),List(x=>new ScenarioKeyed<uint>(x.U8(),x.U32())),
            List(x=>new ScenarioKeyed<long>(x.U8(),(long)x.U64())),List(x=>new ScenarioKeyed<byte>(x.U8(),x.U8())),
            List(x=>new ScenarioKeyed<ulong>(x.U8(),x.U64())),List(x=>new ScenarioKeyed<IReadOnlyList<string>>(x.U8(),x.List(y=>y.Text()))),
            List(x=>new ScenarioKeyed<IReadOnlyList<uint>>(x.U8(),x.List(y=>y.U32()))),List(x=>new ScenarioKeyed<IReadOnlyList<long>>(x.U8(),x.List(y=>(long)y.U64()))),
            List(x=>new ScenarioKeyed<IReadOnlyList<byte>>(x.U8(),x.List(y=>y.U8()))),List(x=>new ScenarioKeyed<IReadOnlyList<ulong>>(x.U8(),x.List(y=>y.U64()))),
            List(x=>new ScenarioKeyed<ScenarioPose>(x.U8(),x.Pose())),List(x=>new ScenarioKeyed<ScenarioTriple>(x.U8(),x.Triple())));
        internal void Align(){if(aligned&&p%8!=0&&Bits(8-p%8)!=0)throw new InvalidDataException("Nonzero native scenario alignment padding.");}
        internal void End()
        {
            if(p!=bits)throw new InvalidDataException("Native scenario call has trailing bits.");
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    /// <summary>Server pushes stay within <see cref="EdServerCallEnvelopeCodec.MaximumPayloadBits"/>; only a client report (tests, round
    /// trips) may be written up to the incoming envelope bound.</summary>
    private sealed class Writer(bool aligned,int maximumBits=EdServerCallEnvelopeCodec.MaximumPayloadBits)
    {
        private byte[] data=new byte[64];private int p;
        internal void Bits(ulong value,int count)
        {
            if(p+count>maximumBits)throw new ArgumentException("Native scenario call exceeds the payload bound.");
            if((p+count+7)/8>data.Length)Array.Resize(ref data,Math.Max(data.Length*2,(p+count+7)/8));
            for(var bit=0;bit<count;bit++,p++)if(((value>>bit)&1)!=0)data[p/8]|=(byte)(1<<(p%8));
        }
        internal void U8(byte value)=>Bits(value,8);
        internal void U32(uint value)=>Bits(value,32);
        internal void U64(ulong value)=>Bits(value,64);
        internal void Bool(bool value)=>Bits(value?1UL:0UL,1);
        internal void Double(double value)=>Bits(BitConverter.DoubleToUInt64Bits(value),64);
        internal void Count(int count)
        {
            if(count is <0 or >MaximumCount)throw new ArgumentException("Native scenario list exceeds the private bound.");
            var exponent=System.Numerics.BitOperations.Log2((uint)count+1);Bits((ulong)exponent,5);Bits((ulong)count+1-(1UL<<exponent),exponent);
        }
        internal void Text(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if(value.Length>MaximumText||value.Any(c=>c>0xFF))throw new ArgumentException("Invalid native scenario text.");
            U32((uint)value.Length);foreach(var c in value)U8((byte)c);
        }
        internal void Pose(ScenarioPose pose)
        {U64(pose.Anchor);Double(pose.X);Double(pose.Y);Double(pose.Z);Double(pose.RotX);Double(pose.RotY);Double(pose.RotZ);Bool(pose.Flag);}
        internal void Triple(ScenarioTriple value){U32(value.A);U32(value.B);U32(value.C);}
        internal void Targets(ScenarioTargetSet value)
        {
            ArgumentNullException.ThrowIfNull(value);
            U64(value.First);U64(value.Second);U64(value.Third);U64(value.Fourth);List(value.Names,(x,s)=>x.Text(s));List(value.Ids,(x,v)=>x.U64(v));
        }
        internal void List<T>(IReadOnlyList<T> items,Action<Writer,T> item){ArgumentNullException.ThrowIfNull(items);Count(items.Count);foreach(var value in items)item(this,value);}
        internal void Bag(ScenarioPropertyBag bag)
        {
            ArgumentNullException.ThrowIfNull(bag);
            List(bag.Strings,(x,e)=>{x.U8(e.Key);x.Text(e.Value);});List(bag.Numbers,(x,e)=>{x.U8(e.Key);x.U32(e.Value);});
            List(bag.Signed,(x,e)=>{x.U8(e.Key);x.U64((ulong)e.Value);});List(bag.Bytes,(x,e)=>{x.U8(e.Key);x.U8(e.Value);});
            List(bag.Ids,(x,e)=>{x.U8(e.Key);x.U64(e.Value);});List(bag.StringLists,(x,e)=>{x.U8(e.Key);x.List(e.Value,(y,s)=>y.Text(s));});
            List(bag.NumberLists,(x,e)=>{x.U8(e.Key);x.List(e.Value,(y,v)=>y.U32(v));});List(bag.SignedLists,(x,e)=>{x.U8(e.Key);x.List(e.Value,(y,v)=>y.U64((ulong)v));});
            List(bag.ByteLists,(x,e)=>{x.U8(e.Key);x.List(e.Value,(y,v)=>y.U8(v));});List(bag.IdLists,(x,e)=>{x.U8(e.Key);x.List(e.Value,(y,v)=>y.U64(v));});
            List(bag.Poses,(x,e)=>{x.U8(e.Key);x.Pose(e.Value);});List(bag.Triples,(x,e)=>{x.U8(e.Key);x.Triple(e.Value);});
        }
        internal void Align(){if(aligned&&p%8!=0)Bits(0,8-p%8);}
        internal byte[] Finish(out int bits){bits=p;var result=data[..((p+7)/8)];CryptographicOperations.ZeroMemory(data);return result;}
        internal EdServerCallEnvelope Envelope(ulong controller)
        {var payload=Finish(out var bits);try{return new(controller,false,bits,payload);}finally{CryptographicOperations.ZeroMemory(payload);}}
    }
}
