using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>One RPC79 persistent mission record: the mission id and its variables string (the RPC84 s1 string, byte-identical).</summary>
public sealed record EdServerMissionVariablesRecord(ulong MissionId,EdServerMissionText Variables)
{
    public IReadOnlyList<EdServerMissionVariableElement> Elements{get;init;}=[];
}

/// <summary>
/// Native78/79 on the missions session: RPC78 = U32 correlation; RPC79 = U32 correlation and a compressed byte vector containing a record
/// map.984D60/933CE0 read its envelope;9B6AD0/9B5E20 expand the raw Snappy block;1D21000/1CA6CA0 fulfill the matching request.
/// <para>The client sends RPC78 once per login and takes from the reply the variables of every mission it holds (the strings that resolve
/// the $#...; tokens of the template texts: titles, panels, journal LocalisedName). Map (PROVEN, three official login maps with 0, 1 and 5
/// missions, including a failed mission still awaiting close): compact count x {U64 missionId, U32 length + bytes (the RPC84 s1 variables),
/// U64 count and the RPC84 s1 elements}, zero-padded to a multiple of 64 bits. Two seven-job login replies on 2026-10-31
/// carried the same site and item slots as acceptance for five on-foot missions. Without a record the client shows the raw
/// tokens after a restart.</para>
/// </summary>
public static class EdServerPersistentRecordMapMessageCodec
{
    public const byte RequestMethod=78,ReplyMethod=79;
    public const int MaximumMapBytes=1<<18;

    public static uint ReadRequest(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ReadRequest(message.Payload,message.PayloadBits);
    }
    /// <summary>RPC78 payload (method byte included): U32 correlation.</summary>
    public static uint ReadRequest(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits!=40||payload.Length!=5)throw new InvalidDataException("Invalid native record-map request shape.");
        if(payload[0]!=RequestMethod)throw new InvalidDataException("Invalid native record-map request method.");
        return BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]);
    }
    public static EdServerCallEnvelope CreateEmptyReply(ulong reference,uint requestId)
    {
        Span<byte> literal=stackalloc byte[EmptyReplyBytes];
        try
        {
            WriteEmpty(literal,requestId);
            return new(reference,false,EmptyReplyBytes*8,literal);
        }
        finally{literal.Clear();}
    }
    // The answer for a commander without missions is always these sixteen bytes; only the correlation number varies.
    private const int EmptyReplyBytes=16,CorrelationAt=1,BlockAt=5;
    // After the correlation number: the compact byte count ten (exponent 3 below, rest 3 above, in one byte), then the Snappy
    // block of an eight-byte map: content size 8, one literal run of 8 bytes. The eight map bytes behind it are zero.
    private static ReadOnlySpan<byte> EmptyBlockHead=>[3|3<<5,8,(8-1)<<2];
    /// <summary>The empty reply literal: compressed vector length 10 (exponent 3, residual 3), its ten bytes are varint raw-size 8, Snappy
    /// literal token (8-1)&lt;&lt;2 and eight zero bytes (map count 0 plus padding).</summary>
    private static void WriteEmpty(Span<byte> bytes,uint requestId)
    {
        bytes.Clear();
        bytes[0]=ReplyMethod;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[CorrelationAt..],requestId);
        EmptyBlockHead.CopyTo(bytes[BlockAt..]);
    }
    public static uint ReadEmptyReply(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.Flag||message.PayloadBits!=EmptyReplyBytes*8)throw new InvalidDataException("Invalid native empty record-map reply shape.");
        var payload=message.Payload;
        var mapAt=BlockAt+EmptyBlockHead.Length;
        var isTheLiteral=payload[0]==ReplyMethod&&payload[BlockAt..mapAt].SequenceEqual(EmptyBlockHead)&&payload[mapAt..].IndexOfAnyExcept((byte)0)<0;
        if(!isTheLiteral)throw new InvalidDataException("Expected the explicit empty native record map.");
        return BinaryPrimitives.ReadUInt32LittleEndian(payload[CorrelationAt..]);
    }

    /// <summary>Bits one record takes in the decompressed map.</summary>
    public static long RecordBits(EdServerMissionVariablesRecord record)
    {
        static int CompactBits(int count)=>5+System.Numerics.BitOperations.Log2((uint)count+1);
        long bits=64+32+8L*record.Variables.Length+64;
        if(record.Elements.Count>EdServerMissionBoardCodec.MaximumCount)throw new ArgumentException("Too many variable elements.");
        foreach(var element in record.Elements)
        {
            if(element.Items.Count>EdServerMissionBoardCodec.MaximumCount)throw new ArgumentException("Too many variable items.");
            bits+=64+CompactBits(element.Items.Count);
            foreach(var item in element.Items)
            {
                if(item.Data.Length>EdServerMissionBoardCodec.MaximumTextBytes)throw new ArgumentException("Variable item data is too long.");
                bits+=32+8L*item.Name.Length+8+CompactBits(item.Data.Length)+8L*item.Data.Length;
            }
        }
        return bits;
    }
    /// <summary>The decompressed map, padded to a multiple of 64 bits (the empty map is 8 zero bytes).</summary>
    public static byte[] WriteMap(IReadOnlyList<EdServerMissionVariablesRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var w=new EdServerMissionBitWriter(MaximumMapBytes*8);
        w.Count(records.Count);
        foreach(var record in records)
        {
            ArgumentNullException.ThrowIfNull(record);
            if(RecordBits(record)>MaximumMapBytes*8L-w.Bits)throw new ArgumentException("Mission variables map exceeds the private bound.");
            w.U64(record.MissionId).Text(record.Variables).U64((ulong)record.Elements.Count);
            foreach(var element in record.Elements)
            {
                w.U64(element.Q).Count(element.Items.Count);
                foreach(var item in element.Items)
                {
                    w.Text(item.Name).U8(item.Type).Length(item.Data.Length);
                    foreach(var b in item.Data.Span)w.U8(b);
                }
            }
        }
        var padded=Math.Max(64,(w.Bits+63)/64*64);
        if(padded/8>MaximumMapBytes)throw new ArgumentException("Mission variables map exceeds the private bound.");
        var bytes=new byte[padded/8];w.ToBytes().CopyTo(bytes,0);return bytes;
    }
    public static EdServerMissionVariablesRecord[] ReadMap(ReadOnlySpan<byte> map)
    {
        if(map.Length==0||map.Length%8!=0||map.Length>MaximumMapBytes)throw new InvalidDataException("Invalid mission variables map size.");
        var r=new Reader(map,map.Length*8);
        var records=new EdServerMissionVariablesRecord[r.Bound((ulong)r.Count(),160,EdServerMissionBoardCodec.MaximumCount)];
        for(var i=0;i<records.Length;i++)
        {
            var id=r.Bits(64);var variables=r.Text();
            var count=r.Bound(r.Bits(64),69,EdServerMissionBoardCodec.MaximumCount);
            records[i]=new(id,variables);
            if(count==0)continue;
            var elements=new EdServerMissionVariableElement[count];
            for(var j=0;j<count;j++)
            {
                var site=r.Bits(64);
                var items=new EdServerMissionVariableItem[r.Bound((ulong)r.Count(),45,EdServerMissionBoardCodec.MaximumCount)];
                for(var k=0;k<items.Length;k++)items[k]=new(r.Text(),(byte)r.Bits(8),r.Blob());
                elements[j]=new(site,items);
            }
            records[i]=records[i] with{Elements=elements};
        }
        while(!r.End)if(r.Bits(1)!=0)throw new InvalidDataException("Nonzero mission variables map padding.");
        return records;
    }
    /// <summary>RPC79 payload (method byte included, unaligned): U32 correlation, compact byte count, Snappy block. No record = the
    /// empty literal of <see cref="CreateEmptyReply"/>, bit for bit.</summary>
    public static EdServerMissionWire WriteReply(uint correlation,IReadOnlyList<EdServerMissionVariablesRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if(records.Count==0)
        {
            Span<byte> empty=stackalloc byte[16];WriteEmpty(empty,correlation);
            try{return new EdServerMissionWire(128,empty);}finally{empty.Clear();}
        }
        var compressed=EdServerSnappy.Compress(WriteMap(records));
        if(compressed.Length>MaximumMapBytes)throw new ArgumentException("Mission variables reply exceeds the private bound.");
        // Build within the codec's byte bound so the caller can measure and trim a reply above its transport envelope bound.
        var w=new EdServerMissionBitWriter(MaximumMapBytes*8+128);
        w.U8(ReplyMethod).U32(correlation).Length(compressed.Length);
        foreach(var b in compressed)w.U8(b);
        return new EdServerMissionWire(w.Bits,w.ToBytes());
    }
    public static (uint Correlation,EdServerMissionVariablesRecord[] Records) ReadReply(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits<8+32+5||payload.Length!=(payloadBits+7)/8||payload[0]!=ReplyMethod)throw new InvalidDataException("Invalid mission variables reply.");
        var r=new Reader(payload,payloadBits);r.Bits(8);
        var correlation=(uint)r.Bits(32);var length=r.Count();
        if(length>MaximumMapBytes)throw new InvalidDataException("Invalid mission variables reply.");
        var compressed=new byte[length];for(var i=0;i<length;i++)compressed[i]=(byte)r.Bits(8);
        // The empty literal is zero-padded to 128 bits; any other reply ends within its last byte.
        while(!r.End)if(r.Bits(1)!=0)throw new InvalidDataException("Mission variables reply has trailing data.");
        return (correlation,ReadMap(EdServerSnappy.Decompress(compressed,MaximumMapBytes)));
    }

    private ref struct Reader(ReadOnlySpan<byte> data,int limit)
    {
        private readonly ReadOnlySpan<byte> data=data;
        private int p;
        public readonly bool End=>p>=limit;
        public ulong Bits(int count)
        {
            if(count is <0 or >64||p>limit-count)throw new InvalidDataException("Truncated mission variables map.");
            ulong value=0;for(var i=0;i<count;i++,p++)value|=(ulong)((data[p/8]>>(p%8))&1)<<i;return value;
        }
        public int Count()
        {
            var exponent=(int)Bits(5);var value=((1UL<<exponent)|Bits(exponent))-1;
            if(value>(ulong)MaximumMapBytes||value>(ulong)(limit-p))throw new InvalidDataException("Mission variables count exceeds the private bound.");
            return (int)value;
        }
        public readonly int Bound(ulong count,int minimumBits,int maximum)
        {
            if(count>(ulong)maximum||count>(ulong)((limit-p)/minimumBits))
                throw new InvalidDataException("Truncated mission variables map.");
            return (int)count;
        }
        public EdServerMissionText Blob()
        {
            var bytes=new byte[Bound((ulong)Count(),8,EdServerMissionBoardCodec.MaximumTextBytes)];
            for(var i=0;i<bytes.Length;i++)bytes[i]=(byte)Bits(8);
            return new(bytes);
        }
        public EdServerMissionText Text()
        {
            var length=Bits(32);
            if(length>EdServerMissionBoardCodec.MaximumTextBytes||(long)length*8>limit-p)throw new InvalidDataException("Truncated mission variables map.");
            var bytes=new byte[length];for(var i=0;i<bytes.Length;i++)bytes[i]=(byte)Bits(8);return new(bytes);
        }
    }
}
