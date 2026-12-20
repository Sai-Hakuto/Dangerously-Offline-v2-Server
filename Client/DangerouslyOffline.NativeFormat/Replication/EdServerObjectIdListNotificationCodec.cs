namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>ServerAdmin keyed-value request RPC45 and its reply RPC46 (build 334925).
/// Registration 9790C0 appends it as global index 45 (callback 981E30, descriptor 5133A08, stored at root+198).
/// Reader 983A60: U64 (53C900), align (4C34130), vector&lt;U64&gt; (9359A0: compact U32 count, then count x
/// plain 64-bit), align. Sender is API table 5131E28 slot +E0 = 978AE0: U64 = object handle +B0, then the list.
/// Caller 3B871C0 (map-side component, ctor 3AC8F80) collects the U64 key at +10 of each 0x58-byte entry, sets
/// its request state to 2 and sends RPC45; with no entries it sets state 3 and sends nothing.
/// Reply RPC46 (callback 9875A0, descriptor 5133A18, reader 9839B0): U64, align, compact-count vector of
/// (U64 key, U64 value), align. 9875A0 delivers only when the U64 equals the owner object's id (+B0), then
/// interface 5F05DAC +40 = 3B51B30: in state 2 it stores each pair, copies values into matching entries (+48)
/// and moves to state 3. Without RPC46 the component waits in state 2 indefinitely. An empty pair list is the
/// "no server values" answer: state completes and entries keep their defaults.
/// Keys are system addresses (official capture: every non-empty RPC67 for an RPC45 key carries "SystemAddress" equal to
/// the key). Values are opaque server-side 64-bit identities (82 keys with identical "[]" RPC67 bodies carried 82 distinct
/// values, so they are not a hash of that content). Client defaults: the entry append site (3B0929B) writes +48 = 0, and
/// the consumer 3B458A0 passes the value to the service at component+B0 (slot +20) with mode 1 when it is 0 and mode 2
/// (server-identified) otherwise. Value 0 is therefore the client's own "no server value" state.</summary>
public static class EdServerObjectIdListNotificationCodec
{
    public const byte Method=45,ReplyMethod=46;
    /// <summary>Private bound on list entries; well above any observed request (37).</summary>
    public const int MaximumEntries=4096;

    /// <summary>Validates the exact layout and returns the list length. Throws on any mismatch, including
    /// trailing bits, nonzero padding or an over-bound count. Payload values are not retained.</summary>
    public static int ReadEntryCount(ReadOnlySpan<byte> payload,int bits,bool alignedValues)=>ReadEntryCount(payload,bits,alignedValues,out _);
    public static int ReadEntryCount(ReadOnlySpan<byte> payload,int bits,bool alignedValues,out ulong objectId)
        =>ReadEntries(payload,bits,alignedValues,out objectId,null);
    /// <summary>Same exact validation; also returns the keys (bounded by <see cref="MaximumEntries"/>).</summary>
    public static ulong[] ReadKeys(ReadOnlySpan<byte> payload,int bits,bool alignedValues,out ulong objectId)
    {var keys=new List<ulong>();ReadEntries(payload,bits,alignedValues,out objectId,keys);return keys.ToArray();}
    private static int ReadEntries(ReadOnlySpan<byte> payload,int bits,bool alignedValues,out ulong objectId,List<ulong>? keys)
    {
        if(bits<8+64+5||payload.Length!=(bits+7)/8)throw new InvalidDataException("Invalid native RPC45 bound.");
        var p=0;
        if(Read(payload,ref p,8,bits)!=Method)throw new InvalidDataException("Invalid native RPC45 method.");
        objectId=Read(payload,ref p,64,bits);Align(payload,ref p,bits,alignedValues);
        var exponent=(int)Read(payload,ref p,5,bits);
        if(exponent>31)throw new InvalidDataException("Invalid native RPC45 count.");
        var count=(1UL<<exponent)+Read(payload,ref p,exponent,bits)-1;
        if(count>MaximumEntries)throw new InvalidDataException("Native RPC45 list exceeds the private bound.");
        for(var i=0UL;i<count;i++){var key=Read(payload,ref p,64,bits);keys?.Add(key);}
        Align(payload,ref p,bits,alignedValues);
        if(p!=bits)throw new InvalidDataException("Native RPC45 has trailing bits.");
        return (int)count;
    }
    public static bool TryReadEntryCount(ReadOnlySpan<byte> payload,int bits,bool alignedValues,out int count,out ulong objectId)
    {
        try{count=ReadEntryCount(payload,bits,alignedValues,out objectId);return true;}
        catch(InvalidDataException){count=0;objectId=0;return false;}
    }
    public static bool TryReadKeys(ReadOnlySpan<byte> payload,int bits,bool alignedValues,out ulong[] keys,out ulong objectId)
    {
        try{keys=ReadKeys(payload,bits,alignedValues,out objectId);return true;}
        catch(InvalidDataException){keys=[];objectId=0;return false;}
    }
    /// <summary>RPC46 with one (key, value) pair per requested key, unaligned like the official reply
    /// (captured: 64 id + compact count + n x 128 bits, e.g. n=25 -> 3273 bits after the method byte).</summary>
    public static EdServerCallEnvelope CreateReply(ulong controller,ulong objectId,IReadOnlyList<ulong> keys,Func<ulong,ulong> value)
    {
        if(keys.Count>MaximumEntries)throw new ArgumentException("Too many RPC46 pairs.");
        var payload=new byte[(8+64+5+32+keys.Count*128+7)/8];var p=0;
        Write(payload,ref p,ReplyMethod,8);Write(payload,ref p,objectId,64);
        var exponent=System.Numerics.BitOperations.Log2((uint)keys.Count+1);
        Write(payload,ref p,(ulong)exponent,5);Write(payload,ref p,(ulong)keys.Count+1-(1UL<<exponent),exponent);
        foreach(var key in keys){Write(payload,ref p,key,64);Write(payload,ref p,value(key),64);}
        return new(controller,false,p,payload.AsSpan(0,(p+7)/8));
    }
    /// <summary>RPC46 with one (key, 0) pair per requested key, in request order: the official layout and widths, but
    /// every value is the client's own default 0 ("no server value", mode 1 in 3B458A0). Not used by the server; it
    /// documents the layout. Official values are always nonzero (mode 2).</summary>
    public static EdServerCallEnvelope CreateNoValueReply(ulong controller,ulong objectId,IReadOnlyList<ulong> keys)
        =>CreateReply(controller,objectId,keys,static _=>0UL);
    /// <summary>Test/inspection helper: exact decode of an RPC46 payload (method byte included, unaligned).</summary>
    public static (ulong Key,ulong Value)[] ReadReplyPairs(ReadOnlySpan<byte> payload,int bits,out ulong objectId)
    {
        if(bits<8+64+5||payload.Length!=(bits+7)/8)throw new InvalidDataException("Invalid native RPC46 bound.");
        var p=0;
        if(Read(payload,ref p,8,bits)!=ReplyMethod)throw new InvalidDataException("Invalid native RPC46 method.");
        objectId=Read(payload,ref p,64,bits);
        var exponent=(int)Read(payload,ref p,5,bits);
        var count=(1UL<<exponent)+Read(payload,ref p,exponent,bits)-1;
        if(count>MaximumEntries)throw new InvalidDataException("Native RPC46 list exceeds the private bound.");
        var pairs=new (ulong,ulong)[count];
        for(var i=0;i<(int)count;i++)pairs[i]=(Read(payload,ref p,64,bits),Read(payload,ref p,64,bits));
        if(p!=bits)throw new InvalidDataException("Native RPC46 has trailing bits.");
        return pairs;
    }
    /// <summary>RPC46 reply for the same owner id with an empty pair list. Server-to-client calls are written
    /// unaligned like the RPC3 assignment: 8 method + 64 id + 5-bit zero count exponent = 77 bits.</summary>
    public static EdServerCallEnvelope CreateEmptyReply(ulong controller,ulong objectId)
    {
        Span<byte> payload=stackalloc byte[10];payload.Clear();var p=0;
        Write(payload,ref p,ReplyMethod,8);Write(payload,ref p,objectId,64);Write(payload,ref p,0,5);
        return new(controller,false,p,payload[..((p+7)/8)]);
    }
    /// <summary>Test/author helper: builds a well-formed RPC45 payload (method byte included).</summary>
    public static byte[] Create(ulong objectId,IReadOnlyList<ulong> entries,bool alignedValues,out int bits)
    {
        if(entries.Count>MaximumEntries)throw new ArgumentException("Too many RPC45 entries.");
        var buffer=new byte[(8+64+8+5+32+entries.Count*64+16+7)/8];var p=0;
        Write(buffer,ref p,Method,8);Write(buffer,ref p,objectId,64);if(alignedValues)p=(p+7)&~7;
        var exponent=System.Numerics.BitOperations.Log2((uint)entries.Count+1);
        Write(buffer,ref p,(ulong)exponent,5);Write(buffer,ref p,(ulong)entries.Count+1-(1UL<<exponent),exponent);
        foreach(var entry in entries)Write(buffer,ref p,entry,64);
        if(alignedValues)p=(p+7)&~7;
        bits=p;return buffer.AsSpan(0,(p+7)/8).ToArray();
    }
    private static void Align(ReadOnlySpan<byte> payload,ref int position,int limit,bool aligned)
    {if(aligned&&position%8!=0&&Read(payload,ref position,8-position%8,limit)!=0)throw new InvalidDataException("Nonzero native RPC45 alignment padding.");}
    private static ulong Read(ReadOnlySpan<byte> payload,ref int position,int width,int limit)
    {
        if(width is <0 or >64||position<0||position+width>limit)throw new InvalidDataException("Truncated native RPC45.");
        var result=0UL;
        for(var i=0;i<width;i++,position++)
            if((payload[position>>3]&(1<<(position&7)))!=0)result|=1UL<<i;
        return result;
    }
    private static void Write(Span<byte> payload,ref int position,ulong value,int width)
    {
        for(var i=0;i<width;i++,position++)
            if((value&(1UL<<i))!=0)payload[position>>3]|=(byte)(1<<(position&7));
    }
}
