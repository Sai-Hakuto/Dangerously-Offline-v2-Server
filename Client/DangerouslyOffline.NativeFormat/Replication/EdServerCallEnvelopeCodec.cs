namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>One remote call as an owned value. Contract: docs/contracts/protocol/EdServerCallEnvelopeCodec.md.</summary>
public sealed class EdServerCallEnvelope:IDisposable
{
    public ulong ObjectReference{get;}
    public bool Flag{get;}
    public int PayloadBits{get;}
    public EdServerCallEnvelope(ulong objectReference,bool flag,int payloadBits,ReadOnlySpan<byte> data)
        :this(objectReference,flag,payloadBits,data,EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits){}
    /// <summary>A Call the client sent (<see cref="EdServerCallEnvelopeCodec.ReadBody"/>): admitted up to
    /// <see cref="EdServerCallEnvelopeCodec.MaximumIncomingEnvelopePayloadBits"/>, what one reassembled fragment message can carry.
    /// Server-built envelopes use the public constructor and keep the shared bound.</summary>
    public static EdServerCallEnvelope CreateIncoming(ulong objectReference,bool flag,int payloadBits,ReadOnlySpan<byte> data)
        =>new(objectReference,flag,payloadBits,data,EdServerCallEnvelopeCodec.MaximumIncomingEnvelopePayloadBits);
    private EdServerCallEnvelope(ulong objectReference,bool flag,int payloadBits,ReadOnlySpan<byte> data,int maximumPayloadBits)
    {
        var sizeIsRight=payloadBits>=0&&payloadBits<=maximumPayloadBits&&data.Length==NativeBitRow.ByteCount(payloadBits);
        if(!sizeIsRight||objectReference>NativeBitRow.WidestReference)throw new ArgumentException("Invalid bounded native Call envelope.");
        // The unused high bits of a partly filled last byte have to be clear, so one payload has one byte form.
        var spare=payloadBits&7;
        if(spare!=0&&data[^1]>>spare!=0)throw new ArgumentException("Noncanonical native Call payload padding.");
        ObjectReference=objectReference;Flag=flag;PayloadBits=payloadBits;
        owned=data.ToArray();
    }

    // The envelope's private copy of the payload. Dispose zeroes it; it is never handed out as an array.
    private readonly byte[] owned;
    private readonly Lock gate=new();
    private volatile bool wiped;

    public byte[] CopyPayload()
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(wiped,this);
            return owned.AsSpan().ToArray();
        }
    }

    /// <summary>The owned bytes for the codecs of this assembly, without a copy. Refused once the envelope is disposed.</summary>
    internal ReadOnlySpan<byte> Payload
    {
        get
        {
            ObjectDisposedException.ThrowIf(wiped,this);
            return owned;
        }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(wiped)return;
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(owned);
            wiped=true;
        }
    }

    public override string ToString()=>$"Native Call envelope: {PayloadBits} payload bits; method execution not implied";
}

/// <summary>The body of the call letters 20 to 23. Contract: docs/contracts/protocol/EdServerCallEnvelopeCodec.md.</summary>
public static class EdServerCallEnvelopeCodec
{
    /// <summary>
    /// One-call design budget (logical payload bits) that feature writers size themselves to (record maps, catalogue replies, user XML, admin text).
    /// It is not the admission bound of an envelope: see <see cref="MaximumEnvelopePayloadBits"/>.
    /// </summary>
    public const int MaximumPayloadBits=65536;
    /// <summary>
    /// Shared admission bound of a Call envelope, both directions: the constructor and <see cref="ReadBody"/> refuse a longer payload (logical bits;
    /// the byte length and the zero padding of the last byte are still checked exactly). The length field itself does not limit it: the unaligned
    /// form writes a 5-bit exponent e = floor(log2(bits + 1)) and e bits of (bits + 1 - 2^e) (lengths up to 2^32 - 2), the aligned form 31 bits.
    /// EVIDENCE: the official client decoded mission RPC87 replies of 153,711, 153,986 and 154,291 bits (material hand-ins, private captures
    /// 2026-10-26/28; the old comment's "largest 46,458 bits" predates them). POLICY: 2^18 = 262,144 bits, the mission board codec's own payload bound
    /// (<c>EdServerMissionBoardCodec.MaximumPayloadBits</c>), 1.7 x the largest official reply. Such a letter travels as reliable fragments
    /// (<see cref="EdServerFragmentCodec.MaximumOutgoingMessageBytes"/>, at most <see cref="EdServerFragmentCodec.MaximumParts"/> parts). An incoming
    /// Call has its own, larger bound: <see cref="MaximumIncomingEnvelopePayloadBits"/>.
    /// </summary>
    public const int MaximumEnvelopePayloadBits=1<<18;
    /// <summary>
    /// Admission bound of a Call the client sends (<see cref="ReadBody"/>, <see cref="EdServerCallEnvelope.CreateIncoming"/>): every bit of one
    /// reassembled fragment message (<see cref="EdServerFragmentCodec.MaximumIncomingMessageBytes"/>), so a letter the fragment layer accepts is
    /// never refused one layer down. EVIDENCE: TEST 2026-11-18 20:29:42.999, right after a Generate_Encounters opener near a surface settlement,
    /// the client sent a reliable fragment message above 32,832 bytes on the wire (the old shared bound); refused, it wedged the reliable window
    /// and the client left the game about 95 s later. Server-built envelopes keep <see cref="MaximumEnvelopePayloadBits"/>.
    /// </summary>
    public const int MaximumIncomingEnvelopePayloadBits=EdServerFragmentCodec.MaximumIncomingMessageBytes*8;
    /// <summary>Reads a Call the client sent: bounded by <see cref="MaximumIncomingEnvelopePayloadBits"/>.</summary>
    public static EdServerCallEnvelope ReadBody(ReadOnlySpan<byte> source,ref int bitOffset,bool alignedValues)
    {
        var at=bitOffset;
        NeedRoom(source.Length,at,HeadBits);
        var reference=NativeBitRow.Take(source,ref at,ReferenceBits);
        var flag=NativeBitRow.Take(source,ref at,1)!=0;
        ulong announced;
        if(alignedValues)
        {
            NeedRoom(source.Length,at,PlainLengthBits);
            announced=NativeBitRow.Take(source,ref at,PlainLengthBits);
        }
        else
        {
            NeedRoom(source.Length,at,ExponentBits);
            var exponent=(int)NativeBitRow.Take(source,ref at,ExponentBits);
            NeedRoom(source.Length,at,exponent);
            announced=(1UL<<exponent)+NativeBitRow.Take(source,ref at,exponent)-1;
        }
        // The announced length is judged as a number before any payload is looked for: it can name up to 2^32 - 2 bits.
        if(announced>MaximumIncomingEnvelopePayloadBits)throw new InvalidDataException("Native Call exceeds the local payload bound.");
        var payloadBits=(int)announced;
        NeedRoom(source.Length,at,payloadBits);
        var scratch=new byte[NativeBitRow.ByteCount(payloadBits)];
        try
        {
            NativeBitRow.TakeRun(source,ref at,scratch,payloadBits);
            var envelope=EdServerCallEnvelope.CreateIncoming(reference,flag,payloadBits,scratch);
            bitOffset=at;
            return envelope;
        }
        finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(scratch);}
    }

    public static int GetBodyBitLength(EdServerCallEnvelope message,bool alignedValues)
    {
        ArgumentNullException.ThrowIfNull(message);
        return HeadBits+LengthFieldBits(message.PayloadBits,alignedValues)+message.PayloadBits;
    }

    public static void WriteBody(Span<byte> target,ref int bitOffset,EdServerCallEnvelope message,bool alignedValues)
    {
        ArgumentNullException.ThrowIfNull(message);
        var payloadBits=message.PayloadBits;
        var at=bitOffset;
        // Room first, then the payload: a target that is too small is reported before a disposed message.
        NeedRoom(target.Length,at,(long)HeadBits+LengthFieldBits(payloadBits,alignedValues)+payloadBits);
        var payload=message.Payload;
        NativeBitRow.Put(target,ref at,message.ObjectReference,ReferenceBits);
        NativeBitRow.Put(target,ref at,message.Flag?1UL:0UL,1);
        if(alignedValues)NativeBitRow.Put(target,ref at,(ulong)payloadBits,PlainLengthBits);
        else NativeBitRow.PutCompact(target,ref at,(uint)payloadBits,ExponentBits);
        NativeBitRow.PutRun(target,ref at,payload,payloadBits);
        bitOffset=at;
    }

    private const int ReferenceBits=48,HeadBits=ReferenceBits+1,PlainLengthBits=31,ExponentBits=5;

    private static int LengthFieldBits(int payloadBits,bool alignedValues)
        =>alignedValues?PlainLengthBits:ExponentBits+NativeBitRow.CompactExponent((uint)payloadBits);

    private static void NeedRoom(int byteLength,int at,long bits)
    {
        if(!NativeBitRow.Holds(byteLength,at,bits))throw new InvalidDataException("Native Call envelope is truncated.");
    }
}

/// <summary>
/// Bit access shared by the object and call codecs of slice 10b1. A message is a row of bits: bit i of the row is bit (i mod 8) of
/// byte (i / 8), and a field is laid down starting with its lowest bit. Take and Put do not check room; callers ask
/// <see cref="Holds"/> for a whole field or body first.
/// </summary>
internal static class NativeBitRow
{
    /// <summary>The largest object reference: 48 bits.</summary>
    internal const ulong WidestReference=(1UL<<48)-1;

    internal static int ByteCount(int bits)=>(bits+7)>>3;

    /// <summary>True when <paramref name="bits"/> bits from bit <paramref name="at"/> lie inside <paramref name="byteLength"/> bytes.
    /// A negative position never does; a position at the end holds nothing but an empty field.</summary>
    internal static bool Holds(int byteLength,int at,long bits)=>at>=0&&bits>=0&&at+bits<=(long)byteLength*8;

    internal static ulong Take(ReadOnlySpan<byte> row,ref int at,int width)
    {
        var value=0UL;
        for(var done=0;done<width;)
        {
            var shift=at&7;
            var step=Math.Min(8-shift,width-done);
            var piece=(uint)(row[at>>3]>>shift)&((1u<<step)-1);
            value|=(ulong)piece<<done;
            done+=step;at+=step;
        }
        return value;
    }

    /// <summary>Lays down the low <paramref name="width"/> bits of <paramref name="value"/>: ones are set, zeros are cleared, the
    /// neighbouring bits stay.</summary>
    internal static void Put(Span<byte> row,ref int at,ulong value,int width)
    {
        for(var done=0;done<width;)
        {
            var shift=at&7;
            var step=Math.Min(8-shift,width-done);
            var mask=((1u<<step)-1)<<shift;
            var piece=((uint)(value>>done)<<shift)&mask;
            ref var cell=ref row[at>>3];
            cell=(byte)((cell&~mask)|piece);
            done+=step;at+=step;
        }
    }

    internal static void PutZeros(Span<byte> row,ref int at,int count)
    {
        while(count>0)
        {
            var step=Math.Min(count,64);
            Put(row,ref at,0,step);
            count-=step;
        }
    }

    /// <summary>floor(log2(value + 1)): the exponent in front of a compact number.</summary>
    internal static int CompactExponent(uint value)=>System.Numerics.BitOperations.Log2((ulong)value+1);

    internal static void PutCompact(Span<byte> row,ref int at,uint value,int exponentWidth)
    {
        var exponent=CompactExponent(value);
        Put(row,ref at,(ulong)exponent,exponentWidth);
        Put(row,ref at,(ulong)value+1-(1UL<<exponent),exponent);
    }

    /// <summary>Moves <paramref name="bits"/> bits of the row into <paramref name="payload"/>, which starts at its own bit 0.</summary>
    internal static void TakeRun(ReadOnlySpan<byte> row,ref int at,Span<byte> payload,int bits)
    {
        var whole=bits>>3;
        if((at&7)==0){row.Slice(at>>3,whole).CopyTo(payload);at+=whole*8;}
        else for(var i=0;i<whole;i++)payload[i]=(byte)Take(row,ref at,8);
        if((bits&7)!=0)payload[whole]=(byte)Take(row,ref at,bits&7);
    }

    /// <summary>Lays the first <paramref name="bits"/> bits of <paramref name="payload"/> into the row.</summary>
    internal static void PutRun(Span<byte> row,ref int at,ReadOnlySpan<byte> payload,int bits)
    {
        var whole=bits>>3;
        if((at&7)==0){payload[..whole].CopyTo(row[(at>>3)..]);at+=whole*8;}
        else for(var i=0;i<whole;i++)Put(row,ref at,payload[i],8);
        if((bits&7)!=0)Put(row,ref at,payload[whole],bits&7);
    }
}
