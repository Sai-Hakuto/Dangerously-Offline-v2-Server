using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// LSB-first bit builder. The default bound is that of one objective-class payload (the fBitField of objective record 212C910,
/// <see cref="EdServerMissionBoardCodec.MaximumBitFieldBits"/>); containers that hold many objectives (the RPC90 record map and its reply)
/// pass their own, larger bound. Live run ffc899c5: the record map shared the objective bound, so three delivery missions (about 66 kbit of
/// ship-listener objectives, every objective under 10 kbit) failed RPC89 on every retry.
/// </summary>
public sealed class EdServerMissionBitWriter
{
    private readonly int maximumBits;
    private byte[] buffer=new byte[256];
    public EdServerMissionBitWriter():this(EdServerMissionBoardCodec.MaximumBitFieldBits){}
    public EdServerMissionBitWriter(int maximumBits)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBits);
        this.maximumBits=maximumBits;
    }
    public int Bits{get;private set;}
    public EdServerMissionBitWriter Put(ulong value,int count)
    {
        if(count is <0 or >64)throw new ArgumentOutOfRangeException(nameof(count));
        if(Bits>maximumBits-count)throw new ArgumentException(maximumBits==EdServerMissionBoardCodec.MaximumBitFieldBits
            ?"Mission objective data exceeds the private bound.":"Mission payload exceeds the private bound.");
        if((Bits+count+7)/8>buffer.Length)Array.Resize(ref buffer,Math.Max(buffer.Length*2,(Bits+count+7)/8));
        for(var i=0;i<count;i++,Bits++)if(((value>>i)&1)!=0)buffer[Bits/8]|=(byte)(1<<(Bits%8));
        return this;
    }
    public EdServerMissionBitWriter Wide(BigInteger value,int count)
    {
        if(value.Sign<0||value.GetBitLength()>count)throw new ArgumentOutOfRangeException(nameof(value));
        for(var offset=0;offset<count;offset+=64)Put((ulong)((value>>offset)&ulong.MaxValue),Math.Min(64,count-offset));
        return this;
    }
    public EdServerMissionBitWriter U8(byte value)=>Put(value,8);
    public EdServerMissionBitWriter U32(uint value)=>Put(value,32);
    public EdServerMissionBitWriter U64(ulong value)=>Put(value,64);
    public EdServerMissionBitWriter Bool(bool value)=>Put(value?1UL:0,1);
    public EdServerMissionBitWriter Count(int value)
    {
        if(value is <0 or >EdServerMissionBoardCodec.MaximumCount)throw new ArgumentException("Mission count exceeds the private bound.");
        return Compact(value);
    }
    /// <summary>Compact length of a bit field or byte vector (bounded by the data bound, not the list bound).</summary>
    public EdServerMissionBitWriter Length(int value)
    {
        if(value is <0 or >EdServerMissionBoardCodec.MaximumBitFieldBits)throw new ArgumentException("Mission length exceeds the private bound.");
        return Compact(value);
    }
    private EdServerMissionBitWriter Compact(int value)
    {
        var exponent=31-int.LeadingZeroCount(value+1);
        return Put((ulong)exponent,5).Put((ulong)(value+1-(1<<exponent)),exponent);
    }
    public EdServerMissionBitWriter Text(EdServerMissionText text)
    {
        if(text.Length>EdServerMissionBoardCodec.MaximumTextBytes)throw new ArgumentException("Mission string exceeds the private bound.");
        U32((uint)text.Length);foreach(var b in text.Span)U8(b);return this;
    }
    public EdServerMissionBitWriter Params(IReadOnlyList<EdServerMissionParam> parameters)
    {
        Count(parameters.Count);
        foreach(var parameter in parameters){Text(parameter.Name);Text(parameter.Value);U8(parameter.Type);U32(parameter.Flag);}
        return this;
    }
    public EdServerMissionBitField ToBitField()=>new(Bits,buffer.AsSpan(0,(Bits+7)/8));
    public byte[] ToBytes()=>buffer.AsSpan(0,(Bits+7)/8).ToArray();
}

/// <summary>VisitStation data: completion target at one station (donation turn-in at the giver, courier turn-in at the destination).</summary>
public sealed record EdServerVisitStationData
{
    public required EdServerMissionText Template{get;init;}
    /// <summary>The second string (catalogue field 1); empty writes <see cref="Template"/> (every family but sightseeing). Captured sightseeing
    /// (official 2026-11-07): Template + "_Mission_PassengerCollectRewards".</summary>
    public EdServerMissionText Objective{get;init;}
    public IReadOnlyList<EdServerMissionParam> Params{get;init;}=[];
    /// <summary>Captured 1 for courier, 3 for donation (meaning unknown).</summary>
    public byte Kind{get;init;}
    public ulong Category{get;init;}
    /// <summary>Faction of the visited station (courier: the destination faction; donation: the giver).</summary>
    public ulong StationFaction{get;init;}
    public uint ContactSeed{get;init;}
    public EdServerMissionText Avatar{get;init;}
    public EdServerMissionText ContactTitle{get;init;}
    public ulong GiverFaction{get;init;}
    public EdServerMissionText GiverName{get;init;}
    /// <summary>The eight U32 words that open the fixed tail (meaning unknown). Captured: courier [0,4,0,0,0,0,4,2];
    /// donation [0,3,0,0,0,0,4,2] and, at another station, [3,4,0,0,0,0,9,2].</summary>
    public IReadOnlyList<uint> TailWords{get;init;}=[0,4,0,0,0,0,4,2];
    public ulong MissionId{get;init;}
    public ulong Market{get;init;}
    /// <summary>The two bools after the 0xFFFFFFFFFFFFFFFF word (catalogue fields 15 and 16). Captured: courier and donation (false, false);
    /// delivery (true, true) at the pick-up station and (true, false) at the drop-off station.</summary>
    public bool Flag15{get;init;}
    public bool Flag16{get;init;}
    /// <summary>Catalogue fields 19 and 20: the next market of the route and its name. Captured: delivery pick-up station → the drop-off
    /// market; every other sample ulong.MaxValue and "".</summary>
    public ulong RouteMarket{get;init;}=ulong.MaxValue;
    public EdServerMissionText RouteMarketName{get;init;}
    /// <summary>Catalogue fields 10, 11, 12 and 14. Captured courier, donation, assassination and delivery: 0x00D35160, 0xFFFFFFFF, true and
    /// 0xFFFFFFFFFFFFFFFF. Passengers: the client's per-mission passenger code, the passenger name seed, false and 3.</summary>
    public uint Field10{get;init;}=0x00D35160;
    public uint Field11{get;init;}=uint.MaxValue;
    public bool Field12{get;init;}=true;
    public ulong Field14{get;init;}=ulong.MaxValue;
    /// <summary>Catalogue field 21, the last string. Captured "" for every ship-board family; "MissionType_Massacre" on the on-foot massacre
    /// (official 2026-10-31). Empty writes the same 32 zero bits as before.</summary>
    public EdServerMissionText MissionType{get;init;}
}

/// <summary>MissionExternalPanelEntry data: the side-panel entry, abandon key included.</summary>
public sealed record EdServerMissionPanelData
{
    public required EdServerMissionText Template{get;init;}
    public ulong Expiry{get;init;}
    public ulong MissionId{get;init;}
    public IReadOnlyList<EdServerMissionParam> Params{get;init;}=[];
    public IReadOnlyList<ulong> Systems{get;init;}=[];
    public IReadOnlyList<ulong> Markets{get;init;}=[];
    public uint Category{get;init;}
    /// <summary>Opaque 119-bit block after the category (captured: courier bits 47 and 50, donation 0).</summary>
    public BigInteger Flags{get;init;}
    public EdServerMissionText ShortName{get;init;}
    /// <summary>The description key; empty means Template + "_description" (courier, donation). Assassinate captures "_Beacon_description"
    /// before the kill and "_CollectReward_description" after it.</summary>
    public EdServerMissionText Description{get;init;}
    /// <summary>The typed catalogue tail (fields 9..15) instead of the opaque <see cref="Flags"/> block; null keeps the opaque form. Captured on the
    /// on-foot massacre (official 2026-10-31): field 9 2 and the param list repeated as field 10 while hunting, 0 and an empty list after the kills,
    /// field 14 0 then 1, field 15 "MissionType_Massacre".</summary>
    public EdServerMissionPanelTail? Tail{get;init;}
}

/// <summary>MissionExternalPanelEntry catalogue fields 9..15 (u8, params, bool1, bool1, u32, u8, str); field meanings are not proven.</summary>
public sealed record EdServerMissionPanelTail(byte Field9,IReadOnlyList<EdServerMissionParam> Params,bool Field11,bool Field12,uint Field13,byte Field14,EdServerMissionText MissionType);

/// <summary>
/// Objective-class payload layouts (inner grammar of the 212C910 fBitField), reconstructed from owned captures and
/// verified byte-exact against every captured VisitStation, MissionExternalPanelEntry and Timeout payload of the
/// courier and donation families. Field meanings past the labelled ones are not proven; constants are written as captured.
/// </summary>
public static class EdServerMissionObjectiveCodec
{
    public const string VisitStation="VisitStation",Panel="MissionExternalPanelEntry",Timeout="Timeout";
    public const int MaximumFlagBits=119;

    /// <summary>Timeout: U64 unix time then a 3-bit kind (captured 1 = mission expiry, 2 = a short courier timer).</summary>
    public static EdServerMissionBitField WriteTimeout(ulong unixTime,byte kind)
    {
        if(kind>7)throw new ArgumentOutOfRangeException(nameof(kind));
        return new EdServerMissionBitWriter().U64(unixTime).Put(kind,3).ToBitField();
    }
    public static (ulong UnixTime,byte Kind) ReadTimeout(EdServerMissionBitField data)
    {
        if(data.BitLength!=67)throw new InvalidDataException("Invalid mission timeout data.");
        var bytes=data.Span;return (BinaryPrimitives.ReadUInt64LittleEndian(bytes),(byte)(bytes[8]&7));
    }
    public static EdServerMissionBitField WriteVisitStation(EdServerVisitStationData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var w=new EdServerMissionBitWriter();
        w.Text(Concat(data.Template,"_name")).Text(data.Objective.Length==0?data.Template:data.Objective).Text(Concat(data.Template,"_MissionComplete")).Params(data.Params);
        w.U8(data.Kind).U64(data.Category).U64(data.StationFaction).U32(data.ContactSeed).Text(data.Avatar).Text(data.ContactTitle);
        w.U32(data.Field10).U32(data.Field11).Bool(data.Field12); // captured constants for every family but passengers
        w.U64(data.GiverFaction).Text(data.GiverName);
        if(data.TailWords.Count!=8)throw new ArgumentException("VisitStation needs eight tail words.");
        foreach(var value in data.TailWords)w.U32(value);
        w.Put(0,2).U64(data.Field14).Put((data.Flag15?1u:0)|(data.Flag16?2u:0),2).U64(data.MissionId).U64(data.Market).U64(data.RouteMarket).Text(data.RouteMarketName).Text(data.MissionType);
        return w.ToBitField();
    }
    public static EdServerMissionBitField WritePanel(EdServerMissionPanelData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if(data.Flags.Sign<0||data.Flags.GetBitLength()>MaximumFlagBits)throw new ArgumentOutOfRangeException(nameof(data));
        var w=new EdServerMissionBitWriter();
        w.Text(Concat(data.Template,"_name")).Text(data.Description.Length==0?Concat(data.Template,"_description"):data.Description).Text("MISSIONUTIL_SIDEPANEL_ABANDON_MISSION");
        w.U64(data.Expiry).U64(data.MissionId).Params(data.Params);
        w.Count(data.Systems.Count);foreach(var system in data.Systems)w.U64(system);
        w.Count(data.Markets.Count);foreach(var market in data.Markets)w.U64(market);
        if(data.Tail is {} tail)
        {
            if(!data.Flags.IsZero)throw new ArgumentException("A typed panel tail replaces the opaque flag block.");
            w.U64(data.Category).U8(tail.Field9).Params(tail.Params).Bool(tail.Field11).Bool(tail.Field12).U32(tail.Field13).U8(tail.Field14).Text(tail.MissionType);
        }
        else w.U32(data.Category).Wide(data.Flags,MaximumFlagBits);
        w.Text(data.ShortName);
        return w.ToBitField();
    }
    private static EdServerMissionText Concat(EdServerMissionText text,string suffix)=>new([..text.Span,..Encoding.ASCII.GetBytes(suffix)]);

    /// <summary>
    /// The objective XML the client echoes as the key BlobB (captured byte-exact form, single spaces, " />" terminator).
    /// </summary>
    public static string MissionUpdate(ulong missionId,ulong templateId,uint state,uint transition,string listener)=>
        $"<MissionUpdate missionid=\"{missionId}\" templateid=\"{templateId}\" currentstate=\"{state}\" transition=\"{transition}\" listener=\"{listener}\" />";
}

/// <summary>Mission objective group of the RPC90 record map: one mission and its objectives for the requested listener.</summary>
public sealed record EdServerMissionRecord(ulong MissionId,IReadOnlyList<EdServerMissionObjective> Objectives);

/// <summary>
/// RPC89 named record request (984E70: U32 correlation, FString listener name) and its RPC90 reply (984D60/933CE0: U32 correlation,
/// compressed byte vector). The decompressed map is cnt x {U64 missionId, cnt x objective 212C910}, zero-padded to a 64-bit
/// multiple (all captured maps, the empty map is 8 bytes). The vector is a raw Snappy block (9B6AD0/9B5E20).
/// </summary>
public static class EdServerMissionRecordMapCodec
{
    public const byte RequestMethod=89,ReplyMethod=90;
    // Local decompressed-container budget for twenty active missions; transport still limits the compressed call separately.
    public const int MaximumNameBytes=1024,MaximumMapBytes=1<<18;

    public static (uint Correlation,string Name) ReadRequest(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits!=payload.Length*8||payload.Length<9||payload[0]!=RequestMethod)throw new InvalidDataException("Invalid named record request.");
        var length=BinaryPrimitives.ReadUInt32LittleEndian(payload[5..]);
        if(length is 0 or >MaximumNameBytes||length!=payload.Length-9||payload[9..].Contains((byte)0))throw new InvalidDataException("Invalid named record namespace.");
        return (BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]),new UTF8Encoding(false,true).GetString(payload[9..]));
    }
    /// <summary>Bits one record adds to the decompressed map (U64 mission id, objective count, objectives); throws like <see cref="WriteMap"/>
    /// when one of its objectives cannot be written.</summary>
    public static int RecordBits(EdServerMissionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var w=new MapWriter();w.Record(record);return w.Bits;
    }
    public static byte[] WriteMap(IReadOnlyList<EdServerMissionRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var w=new MapWriter();
        w.Count(records.Count);
        foreach(var record in records)w.Record(record);
        return w.ToPadded();
    }
    public static EdServerMissionRecord[] ReadMap(ReadOnlySpan<byte> map)
    {
        if(map.Length==0||map.Length%8!=0||map.Length>MaximumMapBytes)throw new InvalidDataException("Invalid mission record map size.");
        var r=new MapReader(map);
        var records=new EdServerMissionRecord[r.Count()];
        for(var i=0;i<records.Length;i++)
        {
            var id=r.U64();var objectives=new EdServerMissionObjective[r.Count()];
            for(var j=0;j<objectives.Length;j++)objectives[j]=r.Objective();
            records[i]=new(id,objectives);
        }
        r.RequireZeroPadding();
        return records;
    }
    /// <summary>RPC90 payload (method byte included, unaligned): U32 correlation, compact byte count, Snappy block.</summary>
    public static EdServerMissionWire WriteReply(uint correlation,IReadOnlyList<EdServerMissionRecord> records)
    {
        var map=WriteMap(records);
        var compressed=EdServerSnappy.Compress(map);
        if(compressed.Length>MaximumMapBytes)throw new ArgumentException("Mission record map exceeds the private bound.");
        var w=new EdServerMissionBitWriter(MaximumMapBytes*8+128);
        w.U8(ReplyMethod).U32(correlation).Length(compressed.Length);
        foreach(var b in compressed)w.U8(b);
        return new EdServerMissionWire(w.Bits,w.ToBytes());
    }
    public static (uint Correlation,EdServerMissionRecord[] Records) ReadReply(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits<8+32+5||payload.Length!=(payloadBits+7)/8||payload[0]!=ReplyMethod)throw new InvalidDataException("Invalid mission record map reply.");
        var r=new MapReader(payload,payloadBits);r.Skip(8);
        // The byte count of the Snappy block is a compact length bounded by the map, not a list count (blocks past 4096 bytes are valid).
        var correlation=(uint)r.Bits(32);var length=r.ByteLength(MaximumMapBytes);
        var compressed=new byte[length];for(var i=0;i<length;i++)compressed[i]=(byte)r.Bits(8);
        r.RequireEnd();
        return (correlation,ReadMap(EdServerSnappy.Decompress(compressed,MaximumMapBytes)));
    }

    private sealed class MapWriter
    {
        // The map holds many objectives: its bound is the map's, each objective's own data stays within MaximumBitFieldBits (Length).
        private readonly EdServerMissionBitWriter w=new(MaximumMapBytes*8);
        public int Bits=>w.Bits;
        public void Record(EdServerMissionRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);w.U64(record.MissionId);w.Count(record.Objectives.Count);
            foreach(var objective in record.Objectives)Objective(objective);
        }
        public void Count(int value)=>w.Count(value);
        public void U64(ulong value)=>w.U64(value);
        public void Objective(EdServerMissionObjective objective)
        {
            ArgumentNullException.ThrowIfNull(objective);
            Blob(objective.Key.BlobA);Blob(objective.Key.BlobB);w.Text(objective.Key.Token);w.U32(objective.Key.Id);
            w.Put(objective.Index,16);w.Text(objective.ObjectiveClass);
            w.Length(objective.Data.BitLength);var data=objective.Data.Span;
            for(var i=0;i<objective.Data.BitLength;i++)w.Put((ulong)((data[i/8]>>(i%8))&1),1);
        }
        private void Blob(EdServerMissionText text){w.Length(text.Length);foreach(var b in text.Span)w.U8(b);}
        public byte[] ToPadded()
        {
            var padded=(w.Bits+63)/64*64;if(padded==0)padded=64;
            if(padded/8>MaximumMapBytes)throw new ArgumentException("Mission record map exceeds the private bound.");
            var bytes=new byte[padded/8];w.ToBytes().CopyTo(bytes,0);return bytes;
        }
    }
    private ref struct MapReader
    {
        private readonly ReadOnlySpan<byte> data;private readonly int limit;private int p;
        public MapReader(ReadOnlySpan<byte> data,int? bits=null){this.data=data;limit=bits??data.Length*8;p=0;}
        public void Skip(int count){Bits(count);}
        private ulong Raw(){var exponent=(int)Bits(5);return ((1UL<<exponent)|Bits(exponent))-1;}
        public ulong Bits(int count)
        {
            if(count is <0 or >64||p>limit-count)throw new InvalidDataException("Truncated mission record map.");
            ulong value=0;for(var i=0;i<count;i++,p++)value|=(ulong)((data[p/8]>>(p%8))&1)<<i;return value;
        }
        public ulong U64()=>Bits(64);
        public int Count()
        {
            var value=Raw();
            if(value>EdServerMissionBoardCodec.MaximumCount||value>(ulong)(limit-p))throw new InvalidDataException("Mission record count exceeds the private bound.");
            return (int)value;
        }
        private EdServerMissionText Bytes(int length)
        {
            if(length>EdServerMissionBoardCodec.MaximumTextBytes||(long)length*8>limit-p)throw new InvalidDataException("Truncated mission record map.");
            var bytes=new byte[length];for(var i=0;i<length;i++)bytes[i]=(byte)Bits(8);return new(bytes);
        }
        public EdServerMissionObjective Objective()
        {
            var blobA=Bytes(checked((int)Math.Min(Raw(),int.MaxValue)));var blobB=Bytes(checked((int)Math.Min(Raw(),int.MaxValue)));var token=Bytes(checked((int)Bits(32)));var id=(uint)Bits(32);
            var index=(ushort)Bits(16);var cls=Bytes(checked((int)Bits(32)));
            var raw=Raw();if(raw>EdServerMissionBoardCodec.MaximumBitFieldBits||raw>(ulong)(limit-p))throw new InvalidDataException("Truncated mission record map.");
            var length=(int)raw;
            var bytes=new byte[(length+7)/8];for(var i=0;i<length;i++)if(Bits(1)!=0)bytes[i/8]|=(byte)(1<<(i%8));
            return new(new(blobA,blobB,token,id),index,cls,new(length,bytes));
        }
        public int ByteLength(int maximum)
        {
            var value=Raw();
            if(value>(ulong)maximum||value*8>(ulong)(limit-p))throw new InvalidDataException("Invalid mission record map reply.");
            return (int)value;
        }
        public void RequireZeroPadding(){while(p<limit)if(Bits(1)!=0)throw new InvalidDataException("Nonzero mission record map padding.");}
        public void RequireEnd(){if(p!=limit)throw new InvalidDataException("Mission record map reply has trailing data.");}
    }
}

/// <summary>Raw Snappy block format (no framing): a greedy single-hash LZ77 encoder and a bounded decoder.</summary>
public static class EdServerSnappy
{
    public static byte[] Compress(ReadOnlySpan<byte> input)
    {
        var output=new List<byte>(input.Length/2+16);
        var length=(uint)input.Length;
        while(length>=0x80){output.Add((byte)(length|0x80));length>>=7;}
        output.Add((byte)length);
        var table=new int[1<<14];Array.Fill(table,-1);
        int position=0,literalStart=0;
        while(position+4<=input.Length)
        {
            var key=BinaryPrimitives.ReadUInt32LittleEndian(input[position..]);
            var hash=(int)((key*0x1E35A7BDu)>>18);
            var candidate=table[hash];table[hash]=position;
            if(candidate>=0&&position-candidate<=0xFFFF&&BinaryPrimitives.ReadUInt32LittleEndian(input[candidate..])==key)
            {
                var match=4;while(position+match<input.Length&&input[candidate+match]==input[position+match])match++;
                Literal(output,input[literalStart..position]);
                var offset=position-candidate;var remaining=match;
                while(remaining>0)
                {
                    var chunk=Math.Min(remaining,64);
                    output.Add((byte)(((chunk-1)<<2)|2));output.Add((byte)offset);output.Add((byte)(offset>>8));
                    remaining-=chunk;
                }
                position+=match;literalStart=position;
            }
            else position++;
        }
        Literal(output,input[literalStart..]);
        return output.ToArray();
    }
    private static void Literal(List<byte> output,ReadOnlySpan<byte> literal)
    {
        while(!literal.IsEmpty)
        {
            var chunk=Math.Min(literal.Length,65536);var n=chunk-1;
            if(n<60)output.Add((byte)(n<<2));
            else if(n<256){output.Add(60<<2);output.Add((byte)n);}
            else{output.Add(61<<2);output.Add((byte)n);output.Add((byte)(n>>8));}
            foreach(var b in literal[..chunk])output.Add(b);
            literal=literal[chunk..];
        }
    }
    public static byte[] Decompress(ReadOnlySpan<byte> input,int maximum)
    {
        int p=0;ulong size=0;var shift=0;
        while(true)
        {
            if(p>=input.Length||shift>28)throw new InvalidDataException("Invalid Snappy length.");
            var b=input[p++];size|=(ulong)(b&0x7F)<<shift;shift+=7;if(b<0x80)break;
        }
        if(size>(ulong)maximum)throw new InvalidDataException("Snappy block exceeds the private bound.");
        var output=new byte[size];var o=0;
        while(p<input.Length)
        {
            var tag=input[p++];int length,offset;
            switch(tag&3)
            {
                case 0:
                    length=tag>>2;
                    if(length>=60)
                    {
                        var n=length-59;if(p+n>input.Length)throw new InvalidDataException("Truncated Snappy literal.");
                        long wide=0;for(var i=0;i<n;i++)wide|=(long)input[p+i]<<(8*i);p+=n;
                        if(wide>=int.MaxValue)throw new InvalidDataException("Invalid Snappy literal.");
                        length=(int)wide;
                    }
                    length++;
                    if(length>input.Length-p||length>output.Length-o)throw new InvalidDataException("Invalid Snappy literal.");
                    input.Slice(p,length).CopyTo(output.AsSpan(o));p+=length;o+=length;continue;
                case 1:
                    if(p>=input.Length)throw new InvalidDataException("Truncated Snappy copy.");
                    length=((tag>>2)&7)+4;offset=((tag>>5)<<8)|input[p++];break;
                case 2:
                    if(p+2>input.Length)throw new InvalidDataException("Truncated Snappy copy.");
                    length=(tag>>2)+1;offset=input[p]|(input[p+1]<<8);p+=2;break;
                default:
                    if(p+4>input.Length)throw new InvalidDataException("Truncated Snappy copy.");
                    length=(tag>>2)+1;offset=(int)BinaryPrimitives.ReadUInt32LittleEndian(input[p..]);p+=4;break;
            }
            if(offset<=0||offset>o||length>output.Length-o)throw new InvalidDataException("Invalid Snappy copy.");
            for(var i=0;i<length;i++,o++)output[o]=output[o-offset];
        }
        if(o!=output.Length)throw new InvalidDataException("Snappy block length mismatch.");
        return output;
    }
}
