namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>The fixed state letters of an object. Contract: docs/contracts/protocol/EdServerObjectReplicationCodec.md.</summary>
public sealed record EdServerDefaultObjectState(ulong ObjectReference,ushort ConstructionVersion,ushort Sequence,int OptionalPropertyCount);
public sealed record EdServerObjectStateAcknowledgement(ulong ObjectReference,bool SecondaryArchive,bool Live,ushort Sequence);
public sealed record EdServerObjectSalute(ulong ObjectReference,bool Certified,bool Live);

public static class EdServerObjectReplicationCodec
{
    public const byte LetterType=18;
    /// <summary>CertREP: the same REP body (651F20 reads UREP18/CertREP33). EVIDENCE: the official first ServerAdmin state used it.</summary>
    public const byte CertifiedLetterType=33;
    public const int MaximumOptionalProperties=512;
    public const byte AcknowledgementLetterType=19;
    public const byte SaluteLetterType=32;
    /// <summary>OBJLive (vtable 50CF848, receive 64FBA0): the bare ref48. EVIDENCE: the official server sent it right after each
    /// controller's first CertREP 33, in the same tick; 64FBA0 only sets GoLiveWhenReady when it is not already set.</summary>
    public const byte LiveLetterType=31;
    public const int LiveBodyBits=48;

    public static EdServerObjectSalute ReadSaluteBody(ReadOnlySpan<byte> source,ref int bitOffset)
    {
        var p=bitOffset;
        Require(source.Length,p,SaluteBits);
        var reference=Read(source,ref p,ReferenceBits);
        var certified=Read(source,ref p,1)!=0;
        var live=Read(source,ref p,1)!=0;
        bitOffset=p;
        return new(reference,certified,live);
    }
    public static void WriteSaluteBody(Span<byte> destination,ref int bitOffset,EdServerObjectSalute message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.ObjectReference>NativeBitRow.WidestReference)throw new ArgumentOutOfRangeException(nameof(message));
        var p=bitOffset;
        Require(destination.Length,p,SaluteBits);
        Write(destination,ref p,message.ObjectReference,ReferenceBits);
        Write(destination,ref p,message.Certified?1UL:0UL,1);
        Write(destination,ref p,message.Live?1UL:0UL,1);
        bitOffset=p;
    }

    public static ulong ReadLiveBody(ReadOnlySpan<byte> source,ref int bitOffset){var p=bitOffset;var value=Read(source,ref p,48);bitOffset=p;return value;}
    public static void WriteLiveBody(Span<byte> destination,ref int bitOffset,ulong objectReference)
    {
        if(objectReference>0xFFFFFFFFFFFF)throw new ArgumentOutOfRangeException(nameof(objectReference));
        Require(destination.Length,bitOffset,48);var p=bitOffset;Write(destination,ref p,objectReference,48);bitOffset=p;
    }

    public static EdServerObjectStateAcknowledgement ReadAcknowledgementBody(ReadOnlySpan<byte> source,ref int bitOffset)
    {
        var p=bitOffset;
        Require(source.Length,p,AcknowledgementBits);
        var reference=Read(source,ref p,ReferenceBits);
        var secondary=Read(source,ref p,1)!=0;
        var live=Read(source,ref p,1)!=0;
        var sequence=(ushort)Read(source,ref p,SequenceBits);
        bitOffset=p;
        return new(reference,secondary,live,sequence);
    }
    public static void WriteAcknowledgementBody(Span<byte> destination,ref int bitOffset,EdServerObjectStateAcknowledgement message)
    {
        ArgumentNullException.ThrowIfNull(message);
        // Sequence 0 may be acknowledged; only the width of the field limits it.
        if(message.ObjectReference>NativeBitRow.WidestReference||message.Sequence>HighestSequence)throw new ArgumentOutOfRangeException(nameof(message));
        var p=bitOffset;
        Require(destination.Length,p,AcknowledgementBits);
        Write(destination,ref p,message.ObjectReference,ReferenceBits);
        Write(destination,ref p,message.SecondaryArchive?1UL:0UL,1);
        Write(destination,ref p,message.Live?1UL:0UL,1);
        Write(destination,ref p,message.Sequence,SequenceBits);
        bitOffset=p;
    }

    public static int GetDefaultBodyBitLength(EdServerDefaultObjectState message)
    {
        Validate(message);
        return StateHeadBits+SequenceBits+message.OptionalPropertyCount;
    }

    public static void WriteDefaultBody(Span<byte> destination,ref int bitOffset,EdServerDefaultObjectState message)
    {
        Validate(message);
        var payloadBits=SequenceBits+message.OptionalPropertyCount;
        var p=bitOffset;
        Require(destination.Length,p,StateHeadBits+payloadBits);
        WriteStateHead(destination,ref p,message,payloadBits,0);
        bitOffset=p;
    }

    /// <summary>Upper bound on the u32 entries of one vector override (<see cref="WriteU32VectorBody"/>).</summary>
    public const int MaximumVectorEntries=4096;
    /// <summary>
    /// Base-0 primary-archive REP: the registered defaults plus ONE variable override, a compressed-count u32 vector. After the
    /// <see cref="WriteDefaultBody"/> header (payloadLengthMinusOne = 9 + mask + index + 32 + L), base 0 and the zero optional mask:
    /// index (<paramref name="indexBits"/> wide) = <paramref name="propertyIndex"/>, len32 = L = 5 + e + 32N, the compressed count
    /// (5 bits e, e bits r, N = 2^e + r - 1; the formula of the RPC14 vector, <see cref="EdServerPeerInfoMessageCodec.CreatePlayerInfoReply"/>),
    /// then N x u32, all LSB-first. EVIDENCE (official full-20261031-044401 / full-20261101-000606): the ServerAdmin controller's first
    /// state carries exactly this with index 98 = the capability keys (<see cref="NativeCapabilitySet"/>).
    /// <paramref name="baseSequence"/> &gt; 0 writes the same override as a delta on that acknowledged state (EVIDENCE: 9 of ~375 later official
    /// controller deltas, letter 18 with base = an earlier sequence, re-sent override 98 and nothing else); the length does not change.
    /// </summary>
    public static int GetU32VectorBodyBitLength(EdServerDefaultObjectState message,int indexBits,int propertyIndex,int count)
    { Validate(message);ValidateVector(indexBits,propertyIndex,count);return 105+message.OptionalPropertyCount+indexBits+32+VectorBits(count); }

    public static void WriteU32VectorBody(Span<byte> destination,ref int bitOffset,EdServerDefaultObjectState message,int indexBits,int propertyIndex,ReadOnlySpan<uint> values,
        ushort baseSequence=0)
    {
        Validate(message);ValidateVector(indexBits,propertyIndex,values.Length);
        var valueBits=VectorBits(values.Length);
        var payloadBits=SequenceBits+message.OptionalPropertyCount+indexBits+ValueLengthBits+valueBits;
        var p=bitOffset;
        Require(destination.Length,p,StateHeadBits+payloadBits);
        // A change can only build on a state that came earlier.
        if(baseSequence>=message.Sequence)throw new ArgumentOutOfRangeException(nameof(baseSequence));
        WriteStateHead(destination,ref p,message,payloadBits,baseSequence);
        Write(destination,ref p,(ulong)propertyIndex,indexBits);
        Write(destination,ref p,(ulong)valueBits,ValueLengthBits);
        NativeBitRow.PutCompact(destination,ref p,(uint)values.Length,CountExponentBits);
        foreach(var value in values)Write(destination,ref p,value,NumberBits);
        bitOffset=p;
    }

    /// <summary>Reads a <see cref="WriteU32VectorBody"/> REP (tests and diagnostics); any other override layout is refused.</summary>
    public static (EdServerDefaultObjectState State,uint[] Values) ReadU32VectorBody(ReadOnlySpan<byte> source,ref int bitOffset,int expectedOptionalPropertyCount,int indexBits,int propertyIndex)
    {
        var p=bitOffset;var (state,baseSequence,values)=ReadU32VectorDelta(source,ref p,expectedOptionalPropertyCount,indexBits,propertyIndex);
        if(baseSequence!=0)throw new NotSupportedException("Delta replication requires a separate base-state implementation.");
        bitOffset=p;return (state,values);
    }
    /// <summary>Reads a <see cref="WriteU32VectorBody"/> REP with any base sequence (0 = full state, else the delta's base).</summary>
    public static (EdServerDefaultObjectState State,ushort BaseSequence,uint[] Values) ReadU32VectorDelta(ReadOnlySpan<byte> source,ref int bitOffset,int expectedOptionalPropertyCount,int indexBits,int propertyIndex)
    {
        RequireExpectedCount(expectedOptionalPropertyCount);ValidateVector(indexBits,propertyIndex,0);
        var p=bitOffset;
        var head=ReadStateHead(source,ref p,"Secondary native archives are outside the vector-override subset.");
        if(head.Sequence==0)throw new InvalidDataException("Sequence zero is a native dry-run marker.");
        var baseSequence=(ushort)Read(source,ref p,SequenceBits);
        if(baseSequence>=head.Sequence)throw new InvalidDataException("A native delta's base follows its sequence.");
        if(AnyBitSet(source,ref p,expectedOptionalPropertyCount))
            throw new NotSupportedException("Optional property overrides are outside the vector-override subset.");
        if(Read(source,ref p,indexBits)!=(ulong)propertyIndex)throw new InvalidDataException("Unexpected native property override index.");
        var announcedValueBits=Read(source,ref p,ValueLengthBits);
        var exponent=(int)Read(source,ref p,CountExponentBits);
        if(exponent>HighestCountExponent)throw new InvalidDataException("Native vector exceeds the private bound.");
        var count=(1UL<<exponent)+Read(source,ref p,exponent)-1;
        if(count>MaximumVectorEntries)throw new InvalidDataException("Native vector exceeds the private bound.");
        // Both lengths follow from the count: the one in front of the value and the payload size in the state head.
        var valueBits=VectorBits((int)count);
        var payloadBits=SequenceBits+expectedOptionalPropertyCount+indexBits+ValueLengthBits+valueBits;
        if(announcedValueBits!=(ulong)valueBits||head.PayloadBits!=payloadBits)
            throw new InvalidDataException("Native vector override length differs from its count.");
        Require(source.Length,p,NumberBits*(int)count);
        var values=new uint[(int)count];
        for(var i=0;i<values.Length;i++)values[i]=(uint)Read(source,ref p,NumberBits);
        bitOffset=p;
        return (new(head.Reference,head.Version,head.Sequence,expectedOptionalPropertyCount),baseSequence,values);
    }

    public static EdServerDefaultObjectState ReadDefaultBody(ReadOnlySpan<byte> source,ref int bitOffset,int expectedOptionalPropertyCount)
    {
        RequireExpectedCount(expectedOptionalPropertyCount);
        var p=bitOffset;
        var head=ReadStateHead(source,ref p,"Secondary native archives are outside the initial-default subset.");
        if(head.PayloadBits!=SequenceBits+expectedOptionalPropertyCount)
            throw new InvalidDataException("Initial-default REP length differs from the verified schema.");
        Require(source.Length,p,head.PayloadBits);
        if(head.Sequence==0)throw new InvalidDataException("Sequence zero is a native dry-run marker.");
        if(Read(source,ref p,SequenceBits)!=0)throw new NotSupportedException("Delta replication requires a separate base-state implementation.");
        if(AnyBitSet(source,ref p,expectedOptionalPropertyCount))
            throw new NotSupportedException("Reflected property overrides are outside the initial-default subset.");
        bitOffset=p;
        return new(head.Reference,head.Version,head.Sequence,expectedOptionalPropertyCount);
    }

    // Field widths of the letters in this file.
    private const int ReferenceBits=48,VersionBits=16,SequenceBits=10,PayloadLengthBits=20,ValueLengthBits=32,CountExponentBits=5,NumberBits=32;
    private const int SaluteBits=ReferenceBits+2,AcknowledgementBits=ReferenceBits+2+SequenceBits;
    // A state up to its payload: reference, archive bit, version, sequence, payload size less one.
    private const int StateHeadBits=ReferenceBits+1+VersionBits+SequenceBits+PayloadLengthBits;
    private const int HighestSequence=(1<<SequenceBits)-1;
    // floor(log2(MaximumVectorEntries + 1)): a larger exponent cannot name a count within the bound.
    private const int HighestCountExponent=12;

    private readonly record struct StateHead(ulong Reference,ushort Version,ushort Sequence,int PayloadBits);

    // Field by field, each read checking only its own bits: a secondary archive is refused (NotSupportedException with the
    // caller's text) as soon as its bit is read, even when the rest of the head is missing (original order, review of 10b1).
    private static StateHead ReadStateHead(ReadOnlySpan<byte> source,ref int p,string secondaryRefusal)
    {
        var reference=Read(source,ref p,ReferenceBits);
        if(Read(source,ref p,1)!=0)throw new NotSupportedException(secondaryRefusal);
        var version=(ushort)Read(source,ref p,VersionBits);
        var sequence=(ushort)Read(source,ref p,SequenceBits);
        return new(reference,version,sequence,(int)Read(source,ref p,PayloadLengthBits)+1);
    }

    /// <summary>The head of a primary state, its base sequence and the all-clear mask of the optional properties.</summary>
    private static void WriteStateHead(Span<byte> destination,ref int p,EdServerDefaultObjectState message,int payloadBits,ushort baseSequence)
    {
        Write(destination,ref p,message.ObjectReference,ReferenceBits);
        Write(destination,ref p,0,1);
        Write(destination,ref p,message.ConstructionVersion,VersionBits);
        Write(destination,ref p,message.Sequence,SequenceBits);
        Write(destination,ref p,(ulong)(payloadBits-1),PayloadLengthBits);
        Write(destination,ref p,baseSequence,SequenceBits);
        NativeBitRow.PutZeros(destination,ref p,message.OptionalPropertyCount);
    }

    // True at the first set bit (the rest is not read); a mask cut off before any set bit is a truncation.
    private static bool AnyBitSet(ReadOnlySpan<byte> source,ref int p,int count)
    {
        for(var i=0;i<count;i++)
            if(Read(source,ref p,1)!=0)return true;
        return false;
    }

    private static void RequireExpectedCount(int expectedOptionalPropertyCount)
    {
        if(expectedOptionalPropertyCount is <0 or >MaximumOptionalProperties)throw new ArgumentOutOfRangeException(nameof(expectedOptionalPropertyCount));
    }

    private static void Validate(EdServerDefaultObjectState message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.ObjectReference>NativeBitRow.WidestReference||message.Sequence is 0 or >HighestSequence
           ||message.OptionalPropertyCount is <0 or >MaximumOptionalProperties)
            throw new ArgumentOutOfRangeException(nameof(message));
    }
    private static void ValidateVector(int indexBits,int propertyIndex,int count)
    {
        if(indexBits is <1 or >16||propertyIndex<0||propertyIndex>=1<<indexBits||count is <0 or >MaximumVectorEntries)
            throw new ArgumentOutOfRangeException(nameof(count));
    }
    private static int VectorBits(int count)=>5+System.Numerics.BitOperations.Log2((uint)count+1)+32*count;
    /// <summary>Room for <paramref name="bits"/> bits at bit <paramref name="position"/> of <paramref name="length"/> bytes.</summary>
    private static void Require(int length,int position,int bits)
    {
        if(!NativeBitRow.Holds(length,position,bits))throw new InvalidDataException("Initial native replication body is truncated.");
    }
    private static ulong Read(ReadOnlySpan<byte> data,ref int p,int bits)
    {
        Require(data.Length,p,bits);
        return NativeBitRow.Take(data,ref p,bits);
    }
    private static void Write(Span<byte> data,ref int p,ulong value,int bits)=>NativeBitRow.Put(data,ref p,value,bits);
}
