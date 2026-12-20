using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>Exact native string/blob bytes. Mission strings are mostly UTF-8, but type-22 params carry
/// Latin-1 0xA3 separators, so the codec keeps raw bytes for a lossless round trip.</summary>
public readonly struct EdServerMissionText:IEquatable<EdServerMissionText>
{
    private readonly byte[]? bytes;
    public EdServerMissionText(ReadOnlySpan<byte> value){bytes=value.IsEmpty?null:value.ToArray();}
    private EdServerMissionText(byte[] owned,bool _){bytes=owned.Length==0?null:owned;}
    internal static EdServerMissionText Own(byte[] owned)=>new(owned,true);
    public static EdServerMissionText Empty=>default;
    public int Length=>bytes?.Length??0;
    public ReadOnlySpan<byte> Span=>bytes;
    public static implicit operator EdServerMissionText(string value)=>Own(Encoding.UTF8.GetBytes(value));
    public override string ToString()=>bytes is null?"":Encoding.UTF8.GetString(bytes);
    public bool Equals(EdServerMissionText other)=>Span.SequenceEqual(other.Span);
    public override bool Equals(object? obj)=>obj is EdServerMissionText other&&Equals(other);
    public override int GetHashCode(){var hash=new HashCode();hash.AddBytes(Span);return hash.ToHashCode();}
    public static bool operator==(EdServerMissionText left,EdServerMissionText right)=>left.Equals(right);
    public static bool operator!=(EdServerMissionText left,EdServerMissionText right)=>!left.Equals(right);
}

/// <summary>Native fBitField (53C3A0): compact bit length, then that many LSB-first bits.
/// Objective-class payloads are not interpreted here.</summary>
public readonly struct EdServerMissionBitField:IEquatable<EdServerMissionBitField>
{
    private readonly byte[]? bytes;
    public int BitLength{get;}
    public EdServerMissionBitField(int bitLength,ReadOnlySpan<byte> value)
    {
        if(bitLength is <0 or >EdServerMissionBoardCodec.MaximumBitFieldBits||value.Length!=(bitLength+7)/8)
            throw new ArgumentException("Invalid mission bit field length.");
        if(bitLength%8!=0&&value[^1]>>(bitLength%8)!=0)throw new ArgumentException("Noncanonical mission bit field padding.");
        BitLength=bitLength;bytes=value.IsEmpty?null:value.ToArray();
    }
    private EdServerMissionBitField(int bitLength,byte[] owned){BitLength=bitLength;bytes=owned.Length==0?null:owned;}
    internal static EdServerMissionBitField Own(int bitLength,byte[] owned)=>new(bitLength,owned);
    public ReadOnlySpan<byte> Span=>bytes;
    public bool Equals(EdServerMissionBitField other)=>BitLength==other.BitLength&&Span.SequenceEqual(other.Span);
    public override bool Equals(object? obj)=>obj is EdServerMissionBitField other&&Equals(other);
    public override int GetHashCode(){var hash=new HashCode();hash.Add(BitLength);hash.AddBytes(Span);return hash.ToHashCode();}
}

/// <summary>Param record 212C060: name, value, U8 type code, U32 flag.</summary>
public sealed record EdServerMissionParam(EdServerMissionText Name,EdServerMissionText Value,byte Type,uint Flag);

/// <summary>AcceptKey 212CAE0 (offer +68/+88/+A8/+B0), also the objective key of 212C910.
/// BlobB is the offer Payload XML or the objective MissionUpdate XML, kept opaque.</summary>
public sealed record EdServerMissionKey(EdServerMissionText BlobA,EdServerMissionText BlobB,EdServerMissionText Token,uint Id);

/// <summary>Offer record 212C980 (0xE0). Fields with unknown meaning keep their native offset names.</summary>
public sealed record EdServerMissionOffer
{
    public EdServerMissionText Template{get;init;}
    public EdServerMissionText Variant{get;init;}
    public EdServerMissionText Template2{get;init;}
    public EdServerMissionText Variables{get;init;}
    public uint Category{get;init;}
    public uint U24{get;init;}
    public uint U28{get;init;}
    public ushort H2C{get;init;}
    public ulong TemplateId{get;init;}
    public ulong TimeLimit{get;init;}
    public IReadOnlyList<EdServerMissionParam> Params{get;init;}=[];
    public EdServerMissionKey Key{get;init;}=new(default,default,default,0);
    public ulong GiverFaction{get;init;}=ulong.MaxValue;
    public uint Hash{get;init;}
    public bool BBC{get;init;}
    public uint Total{get;init;}
    public EdServerMissionText ShortName{get;init;}
    public uint UD0{get;init;}
    public EdServerMissionText SD8{get;init;}
    /// <summary>Our AUTHORED deterministic inactive sentinel: strings and lists empty, scalars zero except
    /// GiverFaction (+60) all-ones. The native constructor and captured inactive bytes do not prove that all
    /// native numeric defaults are zero.</summary>
    public static EdServerMissionOffer Inactive{get;}=new();
}

/// <summary>RPC80 query (984A40 / 212C540).</summary>
public sealed record EdServerMissionQuery(uint Correlation,ulong Market,ulong System,byte U8_10,EdServerMissionText Language,
    bool PassengerBoard,IReadOnlyList<uint> Categories,bool DigestOnly,IReadOnlyList<ulong> ScopeIds,bool BoolC);

public sealed record EdServerMissionScopeCount(ulong ScopeId,uint Count);
public sealed record EdServerMissionDigestEntry(uint Category,IReadOnlyList<EdServerMissionScopeCount> Counts);
/// <summary>RPC82 reply (9848D0 / 212C510): ordered digest map, then offer records.</summary>
public sealed record EdServerMissionDigestReply(uint Correlation,IReadOnlyList<EdServerMissionDigestEntry> Digest,IReadOnlyList<EdServerMissionOffer> Offers);
/// <summary>RPC81 (959B00): one offer; Offer.Total = number of RPC81 messages in the reply.</summary>
public sealed record EdServerMissionOfferMessage(uint Correlation,EdServerMissionOffer Offer);

/// <summary>fArray entry (A81570 / A4B6E0): key, type hash, typed value. The type hash is djb2 (h=5381; h=h*33+c) of the
/// native type name, which A4B6E0 resolves through its factory map: "uint32", "uint64", "fStringA", "float" and "bool" are known.
/// A float keeps its raw IEEE bits in <see cref="Number"/>. A bool (0x7C94B391, the Inbox/RPC85 Choice context) is ONE bit on the wire
/// (reader 1512B0 → 1E61C0, writer 151310 → 1E64A0) with no per-entry alignment: the next entry starts at the following bit, and RPC85
/// aligns only after the whole context; <see cref="Number"/> is 0 or 1.</summary>
public sealed record EdServerMissionContextEntry(EdServerMissionText Key,uint TypeHash,ulong Number,EdServerMissionText Text)
{
    public const uint U32Type=0x2074E92A,U64Type=0x2074E98F,StringType=0xA9F095E3,FloatType=0x0F71E19B,BoolType=0x7C94B391;
    /// <summary>djb2 of "fArray&lt; PassengerCabinAvailability, 0, fAllocator &gt;" (AcceptPassenger's optional "PassengerAvailability" context,
    /// maintainer V5): compressed count, then rows U32,U32,U32,U32,FString,bool1,U32,bool1 without per-row alignment.</summary>
    public const uint PassengerCabinAvailabilityType=0xFD3C5DF3;
    /// <summary>The rows of a <see cref="PassengerCabinAvailabilityType"/> entry (empty for every other type).</summary>
    public IReadOnlyList<EdServerPassengerCabinAvailability> Cabins{get;init;}=[];
    public float Single=>TypeHash==FloatType?BitConverter.UInt32BitsToSingle((uint)Number):throw new InvalidOperationException("Mission context entry is not a float.");
    public bool Boolean=>TypeHash==BoolType?Number!=0:throw new InvalidOperationException("Mission context entry is not a bool.");
    public static EdServerMissionContextEntry PassengerCabins(EdServerMissionText key,IReadOnlyList<EdServerPassengerCabinAvailability> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if(rows.Count>EdServerMissionBoardCodec.MaximumVectorCount||rows.Any(row=>row is null))throw new ArgumentException("Invalid passenger cabin availability.");
        return new(key,PassengerCabinAvailabilityType,0,default){Cabins=rows.ToArray()};
    }
    public static uint TypeHashOf(string nativeTypeName)
    {
        ArgumentNullException.ThrowIfNull(nativeTypeName);
        var hash=5381u;foreach(var c in Encoding.ASCII.GetBytes(nativeTypeName))hash=unchecked(hash*33+c);return hash;
    }
    public static EdServerMissionContextEntry U32(EdServerMissionText key,uint value)=>new(key,U32Type,value,default);
    public static EdServerMissionContextEntry U64(EdServerMissionText key,ulong value)=>new(key,U64Type,value,default);
    public static EdServerMissionContextEntry Float(EdServerMissionText key,float value)=>new(key,FloatType,BitConverter.SingleToUInt32Bits(value),default);
    public static EdServerMissionContextEntry String(EdServerMissionText key,EdServerMissionText value)=>new(key,StringType,0,value);
    public static EdServerMissionContextEntry Bool(EdServerMissionText key,bool value)=>new(key,BoolType,value?1UL:0,default);
}

/// <summary>One PassengerCabinAvailability row (native stride 0x20). Wire order U32 +00, +04, +08, +0C, FString +10, bool1 +1C, U32 +18, bool1 +1D
/// (the last U32 is serialized between the two bools). Field meanings are not proven, so the native offsets name them.</summary>
public sealed record EdServerPassengerCabinAvailability(uint U00,uint U04,uint U08,uint U0C,EdServerMissionText S10,bool B1C,uint U18,bool B1D);

/// <summary>RPC83 accept request (95A0C0).</summary>
public sealed record EdServerMissionAccept(uint Correlation,EdServerMissionKey Key,IReadOnlyList<EdServerMissionText> Listeners,
    IReadOnlyList<EdServerMissionContextEntry> Context,EdServerMissionText Language,bool Flag);

/// <summary>Objective record 212C910 (0x88).</summary>
public sealed record EdServerMissionObjective(EdServerMissionKey Key,ushort Index,EdServerMissionText ObjectiveClass,EdServerMissionBitField Data);
public sealed record EdServerMissionListenerObjectives(EdServerMissionText Listener,IReadOnlyList<EdServerMissionObjective> Objectives);
public sealed record EdServerMissionVariableItem(EdServerMissionText Name,byte Type,EdServerMissionText Data);
/// <summary>RPC84 S1 element; its count is a raw U64 on the wire.</summary>
public sealed record EdServerMissionVariableElement(ulong Q,IReadOnlyList<EdServerMissionVariableItem> Items);
/// <summary>List element 381CE80 (212A560 lists in RPC84 S2 and RPC87).</summary>
public sealed record EdServerMissionListEntry(EdServerMissionText S,ulong Q,uint U0,uint U1,uint U18,uint U1C,bool B20,bool B21,bool B23);

/// <summary>RPC84 accept result (959D90).</summary>
public sealed record EdServerMissionAcceptResult
{
    public uint Correlation{get;init;}
    public IReadOnlyList<EdServerMissionListenerObjectives> Listeners{get;init;}=[];
    public EdServerMissionText Variables{get;init;}
    public IReadOnlyList<EdServerMissionVariableElement> Elements{get;init;}=[];
    public bool Success{get;init;}
    public ulong MissionId{get;init;}
    public EdServerMissionText Error{get;init;}
    public uint U08{get;init;}
    public bool B0C{get;init;}
    public bool B0D{get;init;}
    public EdServerMissionText S10{get;init;}
    public EdServerMissionText S18{get;init;}
    public EdServerMissionText S20{get;init;}
    public ushort U28{get;init;}
    public IReadOnlyList<EdServerMissionListEntry> Entries{get;init;}=[];
    public ulong Market{get;init;}
}

/// <summary>RPC85 objective transition request (984CD0); Key is an RPC84 objective key.</summary>
public sealed record EdServerMissionTransition(uint Correlation,EdServerMissionKey Key,IReadOnlyList<EdServerMissionText> Listeners,
    IReadOnlyList<EdServerMissionContextEntry> Context);

public sealed record EdServerMissionRewardEntry(EdServerMissionText S,ulong Q8,ulong Q10,ulong Q18,uint U,bool B);
public sealed record EdServerMissionFactionSummary(EdServerMissionText Text,byte Type,ulong Q);
/// <summary>Effect entry: Value is the raw U32 (observed as an IEEE float influence delta).</summary>
public sealed record EdServerMissionFactionEffect(ulong Q,byte Type,uint Value);
/// <summary>Faction change; Value is the raw U32 (observed as an IEEE float reputation delta).</summary>
public sealed record EdServerMissionFactionChange(ulong FactionId,IReadOnlyList<EdServerMissionFactionSummary> Summaries,
    IReadOnlyList<EdServerMissionFactionEffect> Effects,byte U8,uint Value);

/// <summary>RPC87 objective result (959920): Result 212C7A0 then Effects 212C260.</summary>
public sealed record EdServerMissionTransitionResult
{
    public uint Correlation{get;init;}
    public long CreditDelta{get;init;}
    public long I08{get;init;}
    public long I10{get;init;}
    public ushort H18{get;init;}
    public ushort H1A{get;init;}
    public ushort H148{get;init;}
    public long I150{get;init;}
    public ulong Q158{get;init;}=ulong.MaxValue;
    public EdServerMissionText S160{get;init;}
    public EdServerMissionText S20{get;init;}
    public EdServerMissionText S38{get;init;}
    public EdServerMissionText S28{get;init;}
    public EdServerMissionText S30{get;init;}
    public bool B168{get;init;}
    public bool B169{get;init;}
    public IReadOnlyList<EdServerMissionListEntry> Entries{get;init;}=[];
    public EdServerMissionText S190{get;init;}
    public bool B198{get;init;}
    public IReadOnlyList<EdServerMissionRewardEntry> Rewards{get;init;}=[];
    public ulong GiverFaction{get;init;}
    public EdServerMissionText ShortName{get;init;}
    public bool HasOffer{get;init;}
    /// <summary>Always present on the wire, even when HasOffer is false.</summary>
    public EdServerMissionOffer Offer{get;init;}=EdServerMissionOffer.Inactive;
    public IReadOnlyList<EdServerMissionFactionChange> Factions{get;init;}=[];
    public IReadOnlyList<EdServerMissionText> Strings{get;init;}=[];
    public long CreditDelta2{get;init;}
    public bool B48{get;init;}
    public bool B49{get;init;}
    public EdServerMissionText S50{get;init;}
    public EdServerMissionText S58{get;init;}
    public EdServerMissionText S60{get;init;}
    public EdServerMissionText S68{get;init;}
    public byte U70{get;init;}
}

/// <summary>RPC86 objective progress (984B80): U32 |A| listener objectives (935380, the RPC84 list) |A| result 212C7A0 |A|.
/// The server answers RPC85 with RPC86 when a transition continues the mission and with RPC87 when it ends it.</summary>
public sealed record EdServerMissionProgressResult
{
    public uint Correlation{get;init;}
    public IReadOnlyList<EdServerMissionListenerObjectives> Listeners{get;init;}=[];
    /// <summary>The 212C7A0 result block; only its result fields are written (Factions/Strings/CreditDelta2.. belong to RPC87).</summary>
    public EdServerMissionTransitionResult Result{get;init;}=new();
}

/// <summary>Owned mission payload: method byte plus arguments, LSB-first, unaligned server-to-client form.
/// RPC81/83/84 bodies may exceed an incoming call's <see cref="EdServerCallEnvelopeCodec.MaximumPayloadBits"/>; the codec bounds every payload by
/// <see cref="EdServerMissionBoardCodec.MaximumPayloadBits"/>, which is the reply envelope bound
/// (<see cref="EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits"/>), so <see cref="ToEnvelope"/> always succeeds.</summary>
public sealed class EdServerMissionWire:IDisposable
{
    private readonly byte[] owned;
    private int closed;
    public int PayloadBits{get;}
    internal EdServerMissionWire(int bits,ReadOnlySpan<byte> data){PayloadBits=bits;owned=data.ToArray();}
    public byte[] CopyPayload(){ObjectDisposedException.ThrowIf(Volatile.Read(ref closed)!=0,this);return owned.ToArray();}
    /// <summary>Reply envelope (flag false).</summary>
    public EdServerCallEnvelope ToEnvelope(ulong controller)
    {ObjectDisposedException.ThrowIf(Volatile.Read(ref closed)!=0,this);return new(controller,false,PayloadBits,owned);}
    public void Dispose()
    {
        if(Interlocked.CompareExchange(ref closed,1,0)!=0)return;
        CryptographicOperations.ZeroMemory(owned.AsSpan());
    }
}

/// <summary>ServerMissionBridge mission-board grammar (global 80..87), proven against an owned live 334925 capture.
/// Payloads include the leading 8-bit ServerAdmin method byte. Values are LSB-first. Readers take an explicit
/// alignment mode: aligned pads with zero bits to a byte boundary at each native align point (observed for
/// client-to-server messages); unaligned is the server-to-client form. Writers produce the unaligned form.
/// Only the wire grammar lives here: offer generation, mission state and wallet effects belong to the backend.</summary>
public static class EdServerMissionBoardCodec
{
    public const byte QueryMethod=80,OfferMethod=81,DigestMethod=82,AcceptMethod=83,AcceptResultMethod=84,TransitionMethod=85,ProgressMethod=86,TransitionResultMethod=87;
    public const int MaximumPayloadBits=1<<18,MaximumTextBytes=MaximumPayloadBits/8,MaximumBitFieldBits=1<<16,MaximumCount=4096,MaximumVectorCount=256;
    // Minimum encoded sizes, used to reject counts that cannot fit before allocating.
    private const int ParamBits=32+32+8+32,KeyBits=5+5+32+32,OfferBits=32*4+32*3+16+64+64+5+KeyBits+64+32+1+32+32+32+32,
        DigestEntryBits=32+5,ScopeCountBits=64+32,ContextBits=32+32+1,ObjectiveBits=KeyBits+16+32+5,ListenerBits=32+5,
        ElementBits=64+5,ItemBits=32+8+5,CabinBits=32*4+32+1+32+1,ListEntryBits=32+64+32*4+3,RewardBits=32+64*3+32+1,FactionBits=64+5+5+8+32,SummaryBits=32+8+64,EffectBits=64+8+32;

    public static EdServerMissionQuery ReadQuery(EdServerCallEnvelope message,bool aligned)=>Envelope(message,aligned,ReadQuery);
    public static EdServerMissionAccept ReadAccept(EdServerCallEnvelope message,bool aligned)=>Envelope(message,aligned,ReadAccept);
    public static EdServerMissionTransition ReadTransition(EdServerCallEnvelope message,bool aligned)=>Envelope(message,aligned,ReadTransition);

    public static EdServerMissionQuery ReadQuery(ReadOnlySpan<byte> payload,int payloadBits,bool aligned)
    {
        var r=Open(payload,payloadBits,aligned,QueryMethod);
        var correlation=r.U32();r.Align();
        var market=r.U64();var system=r.U64();var u8=r.U8();var language=r.Text();var passenger=r.Bool();
        var categories=new uint[r.Bound(r.U32(),32,MaximumVectorCount)];
        for(var i=0;i<categories.Length;i++)categories[i]=r.U32();
        var digest=r.Bool();
        var scopes=new ulong[r.Bound(r.U32(),64,MaximumVectorCount)];
        for(var i=0;i<scopes.Length;i++)scopes[i]=r.U64();
        var c=r.Bool();r.Align();r.End();
        return new(correlation,market,system,u8,language,passenger,categories,digest,scopes,c);
    }
    public static EdServerMissionOfferMessage ReadOfferMessage(ReadOnlySpan<byte> payload,int payloadBits,bool aligned)
    {
        var r=Open(payload,payloadBits,aligned,OfferMethod);
        var correlation=r.U32();r.Align();var offer=ReadOffer(ref r);r.Align();r.End();
        return new(correlation,offer);
    }
    public static EdServerMissionDigestReply ReadDigestReply(ReadOnlySpan<byte> payload,int payloadBits,bool aligned)
    {
        var r=Open(payload,payloadBits,aligned,DigestMethod);
        var correlation=r.U32();r.Align();
        var digest=new EdServerMissionDigestEntry[r.Count(DigestEntryBits)];
        for(var i=0;i<digest.Length;i++)
        {
            var category=r.U32();var counts=new EdServerMissionScopeCount[r.Count(ScopeCountBits)];
            for(var j=0;j<counts.Length;j++)counts[j]=new(r.U64(),r.U32());
            digest[i]=new(category,counts);
        }
        var offers=new EdServerMissionOffer[r.Count(OfferBits)];
        for(var i=0;i<offers.Length;i++)offers[i]=ReadOffer(ref r);
        r.Align();r.End();
        return new(correlation,digest,offers);
    }
    public static EdServerMissionAccept ReadAccept(ReadOnlySpan<byte> payload,int payloadBits,bool aligned)
    {
        var r=Open(payload,payloadBits,aligned,AcceptMethod);
        var correlation=r.U32();r.Align();var key=ReadKey(ref r);r.Align();var listeners=ReadTexts(ref r);r.Align();
        var context=ReadContext(ref r);r.Align();var language=r.Text();r.Align();var flag=r.Bool();r.Align();r.End();
        return new(correlation,key,listeners,context,language,flag);
    }
    public static EdServerMissionAcceptResult ReadAcceptResult(ReadOnlySpan<byte> payload,int payloadBits,bool aligned)
    {
        var r=Open(payload,payloadBits,aligned,AcceptResultMethod);
        var correlation=r.U32();r.Align();
        var listeners=ReadListeners(ref r);
        r.Align();
        var variables=r.Text();var elements=new EdServerMissionVariableElement[r.Bound(r.U64(),ElementBits,MaximumCount)];
        for(var i=0;i<elements.Length;i++)
        {
            var q=r.U64();var items=new EdServerMissionVariableItem[r.Count(ItemBits)];
            for(var j=0;j<items.Length;j++)items[j]=new(r.Text(),r.U8(),r.Blob());
            elements[i]=new(q,items);
        }
        r.Align();var success=r.Bool();r.Align();var missionId=r.U64();r.Align();
        var result=new EdServerMissionAcceptResult
        {
            Correlation=correlation,Listeners=listeners,Variables=variables,Elements=elements,Success=success,MissionId=missionId,
            Error=r.Text(),U08=r.U32(),B0C=r.Bool(),B0D=r.Bool(),S10=r.Text(),S18=r.Text(),S20=r.Text(),U28=r.U16(),
            Entries=ReadListEntries(ref r),Market=r.U64(),
        };
        r.Align();r.End();return result;
    }
    public static EdServerMissionTransition ReadTransition(ReadOnlySpan<byte> payload,int payloadBits,bool aligned)
    {
        var r=Open(payload,payloadBits,aligned,TransitionMethod);
        var correlation=r.U32();r.Align();var key=ReadKey(ref r);r.Align();var listeners=ReadTexts(ref r);r.Align();
        var context=ReadContext(ref r);r.Align();r.End();
        return new(correlation,key,listeners,context);
    }
    public static EdServerMissionProgressResult ReadProgressResult(ReadOnlySpan<byte> payload,int payloadBits,bool aligned)
    {
        var r=Open(payload,payloadBits,aligned,ProgressMethod);
        var correlation=r.U32();r.Align();var listeners=ReadListeners(ref r);r.Align();
        var result=ReadResult(ref r,correlation);r.Align();r.End();
        return new(){Correlation=correlation,Listeners=listeners,Result=result};
    }
    public static EdServerMissionTransitionResult ReadTransitionResult(ReadOnlySpan<byte> payload,int payloadBits,bool aligned)
    {
        var r=Open(payload,payloadBits,aligned,TransitionResultMethod);
        var correlation=r.U32();r.Align();
        var result=ReadResult(ref r,correlation);
        r.Align();
        var factions=new EdServerMissionFactionChange[r.Count(FactionBits)];
        for(var i=0;i<factions.Length;i++)
        {
            var faction=r.U64();
            var summaries=new EdServerMissionFactionSummary[r.Count(SummaryBits)];
            for(var j=0;j<summaries.Length;j++)summaries[j]=new(r.Text(),r.U8(),r.U64());
            var effects=new EdServerMissionFactionEffect[r.Count(EffectBits)];
            for(var j=0;j<effects.Length;j++)effects[j]=new(r.U64(),r.U8(),r.U32());
            factions[i]=new(faction,summaries,effects,r.U8(),r.U32());
        }
        result=result with
        {
            Factions=factions,Strings=ReadTexts(ref r),CreditDelta2=r.I64(),B48=r.Bool(),B49=r.Bool(),
            S50=r.Text(),S58=r.Text(),S60=r.Text(),S68=r.Text(),U70=r.U8(),
        };
        r.Align();r.End();return result;
    }

    /// <summary>RPC82: digest map plus offer records (observed with zero records).</summary>
    public static EdServerMissionWire WriteDigestReply(EdServerMissionDigestReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        using var w=new Writer(DigestMethod);
        w.U32(reply.Correlation);w.Count(Checked(reply.Digest).Count);
        foreach(var entry in reply.Digest)
        {
            ArgumentNullException.ThrowIfNull(entry);
            w.U32(entry.Category);w.Count(Checked(entry.Counts).Count);
            foreach(var count in entry.Counts){ArgumentNullException.ThrowIfNull(count);w.U64(count.ScopeId);w.U32(count.Count);}
        }
        w.Count(Checked(reply.Offers).Count);foreach(var offer in reply.Offers)WriteOffer(w,offer);
        return w.Finish();
    }
    /// <summary>RPC81: one offer. Every message of one reply carries the same Offer.Total.</summary>
    public static EdServerMissionWire WriteOfferMessage(EdServerMissionOfferMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var w=new Writer(OfferMethod);w.U32(message.Correlation);WriteOffer(w,message.Offer);return w.Finish();
    }
    public static EdServerMissionWire WriteAcceptResult(EdServerMissionAcceptResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        using var w=new Writer(AcceptResultMethod);w.U32(result.Correlation);
        WriteListeners(w,result.Listeners);
        w.Text(result.Variables);w.U64((ulong)Checked(result.Elements).Count);
        foreach(var element in result.Elements)
        {
            ArgumentNullException.ThrowIfNull(element);
            w.U64(element.Q);w.Count(Checked(element.Items).Count);
            foreach(var item in element.Items){ArgumentNullException.ThrowIfNull(item);w.Text(item.Name);w.U8(item.Type);w.Blob(item.Data);}
        }
        w.Bool(result.Success);w.U64(result.MissionId);
        w.Text(result.Error);w.U32(result.U08);w.Bool(result.B0C);w.Bool(result.B0D);w.Text(result.S10);w.Text(result.S18);w.Text(result.S20);
        w.U16(result.U28);WriteListEntries(w,result.Entries);w.U64(result.Market);
        return w.Finish();
    }
    public static EdServerMissionWire WriteTransitionResult(EdServerMissionTransitionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        using var w=new Writer(TransitionResultMethod);w.U32(result.Correlation);
        WriteResult(w,result);
        w.Count(Checked(result.Factions).Count);
        foreach(var faction in result.Factions)
        {
            ArgumentNullException.ThrowIfNull(faction);
            w.U64(faction.FactionId);
            w.Count(Checked(faction.Summaries).Count);
            foreach(var summary in faction.Summaries){ArgumentNullException.ThrowIfNull(summary);w.Text(summary.Text);w.U8(summary.Type);w.U64(summary.Q);}
            w.Count(Checked(faction.Effects).Count);
            foreach(var effect in faction.Effects){ArgumentNullException.ThrowIfNull(effect);w.U64(effect.Q);w.U8(effect.Type);w.U32(effect.Value);}
            w.U8(faction.U8);w.U32(faction.Value);
        }
        WriteTexts(w,result.Strings);w.I64(result.CreditDelta2);w.Bool(result.B48);w.Bool(result.B49);
        w.Text(result.S50);w.Text(result.S58);w.Text(result.S60);w.Text(result.S68);w.U8(result.U70);
        return w.Finish();
    }

    /// <summary>RPC86: listener objectives then the 212C7A0 result block.</summary>
    public static EdServerMissionWire WriteProgressResult(EdServerMissionProgressResult progress)
    {
        ArgumentNullException.ThrowIfNull(progress);ArgumentNullException.ThrowIfNull(progress.Result);
        using var w=new Writer(ProgressMethod);w.U32(progress.Correlation);
        WriteListeners(w,progress.Listeners);WriteResult(w,progress.Result);
        return w.Finish();
    }

    // ---------------------------------------------------------------- shared records
    /// <summary>212C7A0 result block, shared by RPC86 and RPC87.</summary>
    private static EdServerMissionTransitionResult ReadResult(ref Reader r,uint correlation)=>new()
    {
        Correlation=correlation,CreditDelta=r.I64(),I08=r.I64(),I10=r.I64(),H18=r.U16(),H1A=r.U16(),H148=r.U16(),I150=r.I64(),Q158=r.U64(),
        S160=r.Text(),S20=r.Text(),S38=r.Text(),S28=r.Text(),S30=r.Text(),B168=r.Bool(),B169=r.Bool(),Entries=ReadListEntries(ref r),
        S190=r.Text(),B198=r.Bool(),Rewards=ReadRewards(ref r),GiverFaction=r.U64(),ShortName=r.Text(),HasOffer=r.Bool(),Offer=ReadOffer(ref r),
    };
    private static void WriteResult(Writer w,EdServerMissionTransitionResult result)
    {
        w.I64(result.CreditDelta);w.I64(result.I08);w.I64(result.I10);w.U16(result.H18);w.U16(result.H1A);w.U16(result.H148);
        w.I64(result.I150);w.U64(result.Q158);
        w.Text(result.S160);w.Text(result.S20);w.Text(result.S38);w.Text(result.S28);w.Text(result.S30);w.Bool(result.B168);w.Bool(result.B169);
        WriteListEntries(w,result.Entries);w.Text(result.S190);w.Bool(result.B198);
        w.Count(Checked(result.Rewards).Count);
        foreach(var reward in result.Rewards)
        {
            ArgumentNullException.ThrowIfNull(reward);
            w.Text(reward.S);w.U64(reward.Q8);w.U64(reward.Q10);w.U64(reward.Q18);w.U32(reward.U);w.Bool(reward.B);
        }
        w.U64(result.GiverFaction);w.Text(result.ShortName);w.Bool(result.HasOffer);WriteOffer(w,result.Offer);
    }
    /// <summary>935380 listener list: cnt x {FStr listener, cnt x objective 212C910}; RPC84, RPC86 and the RPC90 record map share the objective.</summary>
    private static EdServerMissionListenerObjectives[] ReadListeners(ref Reader r)
    {
        var listeners=new EdServerMissionListenerObjectives[r.Count(ListenerBits)];
        for(var i=0;i<listeners.Length;i++)
        {
            var listener=r.Text();var objectives=new EdServerMissionObjective[r.Count(ObjectiveBits)];
            for(var j=0;j<objectives.Length;j++)objectives[j]=ReadObjective(ref r);
            listeners[i]=new(listener,objectives);
        }
        return listeners;
    }
    private static EdServerMissionObjective ReadObjective(ref Reader r)=>new(ReadKey(ref r),r.U16(),r.Text(),r.BitField());
    private static void WriteObjective(Writer w,EdServerMissionObjective objective)
    {
        ArgumentNullException.ThrowIfNull(objective);
        WriteKey(w,objective.Key);w.U16(objective.Index);w.Text(objective.ObjectiveClass);w.BitField(objective.Data);
    }
    private static void WriteListeners(Writer w,IReadOnlyList<EdServerMissionListenerObjectives> listeners)
    {
        w.Count(Checked(listeners).Count);
        foreach(var listener in listeners)
        {
            ArgumentNullException.ThrowIfNull(listener);
            w.Text(listener.Listener);w.Count(Checked(listener.Objectives).Count);
            foreach(var objective in listener.Objectives)WriteObjective(w,objective);
        }
    }
    private static EdServerMissionKey ReadKey(ref Reader r)=>new(r.Blob(),r.Blob(),r.Text(),r.U32());
    private static void WriteKey(Writer w,EdServerMissionKey key)
    {ArgumentNullException.ThrowIfNull(key);w.Blob(key.BlobA);w.Blob(key.BlobB);w.Text(key.Token);w.U32(key.Id);}
    private static EdServerMissionOffer ReadOffer(ref Reader r)
    {
        var offer=new EdServerMissionOffer
        {
            Template=r.Text(),Variant=r.Text(),Template2=r.Text(),Variables=r.Text(),Category=r.U32(),U24=r.U32(),U28=r.U32(),H2C=r.U16(),
            TemplateId=r.U64(),TimeLimit=r.U64(),
        };
        var parameters=new EdServerMissionParam[r.Count(ParamBits)];
        for(var i=0;i<parameters.Length;i++)parameters[i]=new(r.Text(),r.Text(),r.U8(),r.U32());
        return offer with
        {
            Params=parameters,Key=ReadKey(ref r),GiverFaction=r.U64(),Hash=r.U32(),BBC=r.Bool(),Total=r.U32(),ShortName=r.Text(),UD0=r.U32(),SD8=r.Text(),
        };
    }
    private static void WriteOffer(Writer w,EdServerMissionOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        w.Text(offer.Template);w.Text(offer.Variant);w.Text(offer.Template2);w.Text(offer.Variables);
        w.U32(offer.Category);w.U32(offer.U24);w.U32(offer.U28);w.U16(offer.H2C);w.U64(offer.TemplateId);w.U64(offer.TimeLimit);
        w.Count(Checked(offer.Params).Count);
        foreach(var parameter in offer.Params)
        {ArgumentNullException.ThrowIfNull(parameter);w.Text(parameter.Name);w.Text(parameter.Value);w.U8(parameter.Type);w.U32(parameter.Flag);}
        WriteKey(w,offer.Key);w.U64(offer.GiverFaction);w.U32(offer.Hash);w.Bool(offer.BBC);w.U32(offer.Total);
        w.Text(offer.ShortName);w.U32(offer.UD0);w.Text(offer.SD8);
    }
    private static EdServerMissionText[] ReadTexts(ref Reader r)
    {
        var texts=new EdServerMissionText[r.Count(32)];
        for(var i=0;i<texts.Length;i++)texts[i]=r.Text();
        return texts;
    }
    private static void WriteTexts(Writer w,IReadOnlyList<EdServerMissionText> texts)
    {w.Count(Checked(texts).Count);foreach(var text in texts)w.Text(text);}
    private static EdServerMissionContextEntry[] ReadContext(ref Reader r)
    {
        var entries=new EdServerMissionContextEntry[r.Count(ContextBits)];
        for(var i=0;i<entries.Length;i++)
        {
            var key=r.Text();var type=r.U32();
            entries[i]=type switch
            {
                EdServerMissionContextEntry.U32Type=>EdServerMissionContextEntry.U32(key,r.U32()),
                EdServerMissionContextEntry.StringType=>EdServerMissionContextEntry.String(key,r.Text()),
                EdServerMissionContextEntry.FloatType=>new(key,EdServerMissionContextEntry.FloatType,r.U32(),default),
                EdServerMissionContextEntry.U64Type=>EdServerMissionContextEntry.U64(key,r.U64()),
                EdServerMissionContextEntry.BoolType=>EdServerMissionContextEntry.Bool(key,r.Bool()),
                EdServerMissionContextEntry.PassengerCabinAvailabilityType=>EdServerMissionContextEntry.PassengerCabins(key,ReadCabins(ref r)),
                _=>throw new InvalidDataException("Mission context value type is not known; its length cannot be bounded."),
            };
        }
        return entries;
    }
    /// <summary>fArray&lt;PassengerCabinAvailability&gt; (reader 204DC60 → 204F470, rows 381CF30): compressed count, rows without alignment.</summary>
    private static EdServerPassengerCabinAvailability[] ReadCabins(ref Reader r)
    {
        var count=r.Count(CabinBits);
        if(count>MaximumVectorCount)throw new InvalidDataException("Mission count exceeds the private bound.");
        var rows=new EdServerPassengerCabinAvailability[count];
        for(var i=0;i<rows.Length;i++)rows[i]=new(r.U32(),r.U32(),r.U32(),r.U32(),r.Text(),r.Bool(),r.U32(),r.Bool());
        return rows;
    }
    private static EdServerMissionListEntry[] ReadListEntries(ref Reader r)
    {
        var entries=new EdServerMissionListEntry[r.Count(ListEntryBits)];
        for(var i=0;i<entries.Length;i++)entries[i]=new(r.Text(),r.U64(),r.U32(),r.U32(),r.U32(),r.U32(),r.Bool(),r.Bool(),r.Bool());
        return entries;
    }
    private static void WriteListEntries(Writer w,IReadOnlyList<EdServerMissionListEntry> entries)
    {
        w.Count(Checked(entries).Count);
        foreach(var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            w.Text(entry.S);w.U64(entry.Q);w.U32(entry.U0);w.U32(entry.U1);w.U32(entry.U18);w.U32(entry.U1C);
            w.Bool(entry.B20);w.Bool(entry.B21);w.Bool(entry.B23);
        }
    }
    private static EdServerMissionRewardEntry[] ReadRewards(ref Reader r)
    {
        var rewards=new EdServerMissionRewardEntry[r.Count(RewardBits)];
        for(var i=0;i<rewards.Length;i++)rewards[i]=new(r.Text(),r.U64(),r.U64(),r.U64(),r.U32(),r.Bool());
        return rewards;
    }
    private static IReadOnlyList<T> Checked<T>(IReadOnlyList<T>? list)
    {
        ArgumentNullException.ThrowIfNull(list);
        if(list.Count>MaximumCount)throw new ArgumentException("Mission list exceeds the private bound.");
        return list;
    }

    // ---------------------------------------------------------------- bit access
    private delegate T SpanReader<T>(ReadOnlySpan<byte> payload,int payloadBits,bool aligned);
    private static T Envelope<T>(EdServerCallEnvelope message,bool aligned,SpanReader<T> read)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(!message.Flag)throw new InvalidDataException("Invalid mission request flag.");
        var bytes=message.CopyPayload();
        try{return read(bytes,message.PayloadBits,aligned);}
        finally{CryptographicOperations.ZeroMemory(bytes.AsSpan());}
    }
    private static Reader Open(ReadOnlySpan<byte> payload,int bits,bool aligned,byte method)
    {
        if(bits is <8+32 or >MaximumPayloadBits||payload.Length!=(bits+7)/8)throw new InvalidDataException("Invalid mission payload size.");
        if(bits%8!=0&&payload[^1]>>(bits%8)!=0)throw new InvalidDataException("Noncanonical mission payload padding.");
        var r=new Reader(payload,bits,aligned);
        if(r.U8()!=method)throw new InvalidDataException("Invalid mission method.");
        return r;
    }
    private ref struct Reader(ReadOnlySpan<byte> data,int limit,bool aligned)
    {
        private readonly ReadOnlySpan<byte> data=data;
        private int p;
        private ulong Bits(int count)
        {
            if(count is <0 or >64||p>limit-count)throw new InvalidDataException("Truncated mission field.");
            ulong value=0;for(var i=0;i<count;i++,p++)value|=(ulong)((data[p/8]>>(p%8))&1)<<i;return value;
        }
        public byte U8()=>(byte)Bits(8);
        public ushort U16()=>(ushort)Bits(16);
        public uint U32()=>(uint)Bits(32);
        public ulong U64()=>Bits(64);
        public long I64()=>unchecked((long)Bits(64));
        public bool Bool()=>Bits(1)!=0;
        public void Align(){if(aligned&&p%8!=0&&Bits(8-p%8)!=0)throw new InvalidDataException("Nonzero mission alignment padding.");}
        public readonly void End(){if(p!=limit)throw new InvalidDataException("Mission message has trailing data.");}
        /// <summary>Rejects a count above the bound or one whose minimum encoding exceeds the remaining bits.</summary>
        public readonly int Bound(ulong count,int minimumBits,int maximum)
        {
            if(count>(ulong)maximum||count*(ulong)minimumBits>(ulong)(limit-p))throw new InvalidDataException("Mission count exceeds the private bound.");
            return (int)count;
        }
        public int Count(int minimumBits)
        {
            var exponent=(int)Bits(5);
            return Bound(((1UL<<exponent)|Bits(exponent))-1,minimumBits,MaximumCount);
        }
        public EdServerMissionText Text()=>Bytes(Bound(U32(),8,MaximumTextBytes));
        public EdServerMissionText Blob()
        {
            var exponent=(int)Bits(5);
            return Bytes(Bound(((1UL<<exponent)|Bits(exponent))-1,8,MaximumTextBytes));
        }
        private EdServerMissionText Bytes(int length)
        {
            var bytes=new byte[length];for(var i=0;i<bytes.Length;i++)bytes[i]=(byte)Bits(8);
            return EdServerMissionText.Own(bytes);
        }
        public EdServerMissionBitField BitField()
        {
            var exponent=(int)Bits(5);
            var length=Bound(((1UL<<exponent)|Bits(exponent))-1,1,MaximumBitFieldBits);
            var bytes=new byte[(length+7)/8];
            for(var i=0;i<length;i++)if(Bits(1)!=0)bytes[i/8]|=(byte)(1<<(i%8));
            return EdServerMissionBitField.Own(length,bytes);
        }
    }
    /// <summary>Unaligned server-to-client writer; native align points are no-ops in this form.</summary>
    private sealed class Writer:IDisposable
    {
        private byte[] buffer=new byte[512];
        private int p;
        public Writer(byte method)=>U8(method);
        public void Dispose()=>CryptographicOperations.ZeroMemory(buffer); // also wipes on a failed write
        private void Bits(ulong value,int count)
        {
            if(p>MaximumPayloadBits-count)throw new ArgumentException("Mission payload exceeds the private bound.");
            if((p+count+7)/8>buffer.Length)
            {
                var grown=new byte[Math.Min(Math.Max(buffer.Length*2,(p+count+7)/8),MaximumPayloadBits/8)];
                buffer.CopyTo(grown,0);CryptographicOperations.ZeroMemory(buffer);buffer=grown;
            }
            for(var i=0;i<count;i++,p++)if(((value>>i)&1)!=0)buffer[p/8]|=(byte)(1<<(p%8));
        }
        public void U8(byte value)=>Bits(value,8);
        public void U16(ushort value)=>Bits(value,16);
        public void U32(uint value)=>Bits(value,32);
        public void U64(ulong value)=>Bits(value,64);
        public void I64(long value)=>Bits(unchecked((ulong)value),64);
        public void Bool(bool value)=>Bits(value?1UL:0,1);
        public void Count(int value)
        {
            if(value is <0 or >MaximumBitFieldBits)throw new ArgumentException("Mission count exceeds the private bound.");
            var exponent=31-int.LeadingZeroCount(value+1);
            Bits((ulong)exponent,5);Bits((ulong)(value+1-(1<<exponent)),exponent);
        }
        public void Text(EdServerMissionText text){Length(text);U32((uint)text.Length);Raw(text.Span);}
        public void Blob(EdServerMissionText text){Length(text);Count(text.Length);Raw(text.Span);}
        public void BitField(EdServerMissionBitField field)
        {
            Count(field.BitLength);var bytes=field.Span;
            for(var i=0;i<field.BitLength;i++)Bits((ulong)((bytes[i/8]>>(i%8))&1),1);
        }
        private static void Length(EdServerMissionText text)
        {if(text.Length>MaximumTextBytes)throw new ArgumentException("Mission string exceeds the private bound.");}
        private void Raw(ReadOnlySpan<byte> bytes){foreach(var value in bytes)Bits(value,8);}
        public EdServerMissionWire Finish()
        {
            try{return new(p,buffer.AsSpan(0,(p+7)/8));}
            finally{CryptographicOperations.ZeroMemory(buffer);}
        }
    }
}
