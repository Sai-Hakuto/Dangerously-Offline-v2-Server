namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>One state letter of an object with its payload as bits. Contract: docs/contracts/protocol/EdServerObjectUpdateCodec.md.</summary>
public sealed class EdServerObjectUpdate:IDisposable
{
    internal const int HighestSequence=1023,BaseSequenceBits=10;

    // Reference, archive bit and payload live in a Call envelope: it already owns, bounds and wipes a row of payload bits.
    private readonly EdServerCallEnvelope body;

    public ulong ObjectReference=>body.ObjectReference;
    public bool SecondaryArchive=>body.Flag;
    public ushort ConstructionVersion{get;}
    public ushort Sequence{get;}
    public int PayloadBits=>body.PayloadBits;

    public EdServerObjectUpdate(ulong reference,bool secondary,ushort version,ushort sequence,int payloadBits,ReadOnlySpan<byte> payload)
    {
        // A state always starts with its base sequence, and sequence 0 is not a state at all.
        if(sequence is 0 or >HighestSequence||payloadBits<BaseSequenceBits)throw new ArgumentException("Invalid native object state envelope.");
        body=new EdServerCallEnvelope(reference,secondary,payloadBits,payload);
        ConstructionVersion=version;Sequence=sequence;
    }

    public byte[] CopyPayload()=>body.CopyPayload();

    /// <summary>The first ten payload bits: 0 for a full state, otherwise the sequence this state is a change of.</summary>
    public ushort BaseSequence
    {
        get
        {
            var at=0;
            return (ushort)NativeBitRow.Take(body.Payload,ref at,BaseSequenceBits);
        }
    }

    internal ReadOnlySpan<byte> Payload=>body.Payload;

    public void Dispose()=>body.Dispose();

    public override string ToString()=>$"Native REP: version{ConstructionVersion}, sequence{Sequence}, payload{PayloadBits}bits; application not implied";
}

/// <summary>Letters 18 and 33 as an opaque payload. Contract: docs/contracts/protocol/EdServerObjectUpdateCodec.md.</summary>
public static class EdServerObjectUpdateCodec
{
    private const int ReferenceBits=48,VersionBits=16,SequenceBits=10,LengthBits=20;
    private const int HeadBits=ReferenceBits+1+VersionBits+SequenceBits+LengthBits;

    public static EdServerObjectUpdate ReadBody(ReadOnlySpan<byte> source,ref int bitOffset)
    {
        var at=bitOffset;
        NeedRoom(source.Length,at,HeadBits);
        var reference=NativeBitRow.Take(source,ref at,ReferenceBits);
        var secondary=NativeBitRow.Take(source,ref at,1)!=0;
        var version=(ushort)NativeBitRow.Take(source,ref at,VersionBits);
        var sequence=(ushort)NativeBitRow.Take(source,ref at,SequenceBits);
        // The wire carries the size less one, so 20 bits name 1 to 1 048 576.
        var payloadBits=(int)NativeBitRow.Take(source,ref at,LengthBits)+1;
        if(payloadBits is <EdServerObjectUpdate.BaseSequenceBits or >EdServerCallEnvelopeCodec.MaximumPayloadBits)
            throw new InvalidDataException("native-rep-payload-bound");
        NeedRoom(source.Length,at,payloadBits);
        var scratch=new byte[NativeBitRow.ByteCount(payloadBits)];
        try
        {
            NativeBitRow.TakeRun(source,ref at,scratch,payloadBits);
            // The update itself refuses sequence 0 (ArgumentException), as the contract keeps it.
            var update=new EdServerObjectUpdate(reference,secondary,version,sequence,payloadBits,scratch);
            bitOffset=at;
            return update;
        }
        finally{System.Security.Cryptography.CryptographicOperations.ZeroMemory(scratch);}
    }

    public static void WriteBody(Span<byte> destination,ref int bitOffset,EdServerObjectUpdate message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var payloadBits=message.PayloadBits;
        var at=bitOffset;
        // Room first, then the payload: a destination that is too small is reported before a disposed message.
        NeedRoom(destination.Length,at,(long)HeadBits+payloadBits);
        var payload=message.Payload;
        NativeBitRow.Put(destination,ref at,message.ObjectReference,ReferenceBits);
        NativeBitRow.Put(destination,ref at,message.SecondaryArchive?1UL:0UL,1);
        NativeBitRow.Put(destination,ref at,message.ConstructionVersion,VersionBits);
        NativeBitRow.Put(destination,ref at,message.Sequence,SequenceBits);
        NativeBitRow.Put(destination,ref at,(ulong)(payloadBits-1),LengthBits);
        NativeBitRow.PutRun(destination,ref at,payload,payloadBits);
        bitOffset=at;
    }

    private static void NeedRoom(int byteLength,int at,long bits)
    {
        if(!NativeBitRow.Holds(byteLength,at,bits))throw new InvalidDataException("native-rep-truncated");
    }
}
