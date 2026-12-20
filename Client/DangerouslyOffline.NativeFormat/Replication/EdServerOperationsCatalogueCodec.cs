using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>One reward row of an operation template (224BD90 element, 0x38 bytes).</summary>
public sealed record EdServerOperationReward(byte Kind,ulong First,ulong Second,EdServerMissionText Description,IReadOnlyList<uint> Values);

/// <summary>One operation template record (224AD70 element, 0x60 bytes). Systems = the candidate systems of a system-scoped reply.</summary>
public sealed record EdServerOperationTemplate(EdServerMissionText Name,EdServerMissionText Image,byte Kind,byte Difficulty,byte Variant,
    IReadOnlyList<EdServerOperationReward> Rewards,uint Slots,IReadOnlyList<ulong> Systems);

/// <summary>The decompressed catalogue of RPC103/RPC104 (read after Snappy by 2254440).</summary>
public sealed record EdServerOperationsCatalogue(uint Version,ulong ValidUntil,ulong System,uint Range,
    IReadOnlyList<(ulong System,uint Value)> SystemValues,IReadOnlyList<EdServerOperationTemplate> Templates);

/// <summary>
/// ServerOperationsScenarioBridge catalogue calls on the missions session (block 102..126 registered by 2261100; OPERATIONS.md section 5a).
/// <list type="bullet">
/// <item>RPC118 (client to server, letter 22): U32 request, U8 (0 in the one sample), 8+40 bits. Answered by RPC104.</item>
/// <item>RPC117 (client to server, letter 22): U32 request, U64 system address, U32 (float bits: FLT_MAX when the screen opens, 0 at lobby
/// create), U8 (0 in 5 of 5), 8+136 bits. Answered by RPC103.</item>
/// <item>RPC103 and RPC104 (server to client, letter 22, flag clear, unaligned; descriptor 5278650, reader 2264120 -> 2254440): U32 request
/// (the request's id echoed, 6 of 6), compact byte count, a raw Snappy block (9B6DF0 varint size, 9B6EB0 expand). The block is a bit stream:
/// U32 template version, U64 valid-until (unix seconds; about one hour after the reply in both samples), U64 system (the RPC117 system; 0 in
/// RPC104), U32 (float 15.0 in 6 of 6), compact count x {U64 system, U32 value} (224CF50), compact count x template (224AD70: FString name,
/// FString image, U8 kind, U8 difficulty, U8 variant, compact count x reward {U8, U64, U64, FString, 6 x U32} (224BD90), U32, compact count
/// x U64 system (9359A0)), zero-padded to a multiple of 64 bits (decoded exactly: 1 RPC104 and 1 RPC103 sample).</item>
/// </list>
/// Only the wire grammar lives here; which content is served belongs to the backend.
/// </summary>
public static class EdServerOperationsCatalogueCodec
{
    public const byte CatalogueRequestMethod=118,SystemRequestMethod=117,CatalogueReplyMethod=104,SystemReplyMethod=103;
    public const int CatalogueRequestBits=8+40,SystemRequestBits=8+136;
    public const int MaximumCatalogueBytes=1<<16,MaximumTemplates=256,MaximumRewards=64,MaximumSystems=4096,MaximumTextBytes=1024,RewardValues=6;

    public static (uint Request,byte Flag) ReadCatalogueRequest(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits!=CatalogueRequestBits||payload.Length!=6||payload[0]!=CatalogueRequestMethod)
            throw new InvalidDataException("Invalid native operations catalogue request.");
        return (BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]),payload[5]);
    }
    public static (uint Request,ulong System,uint Range,byte Flag) ReadSystemRequest(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits!=SystemRequestBits||payload.Length!=18||payload[0]!=SystemRequestMethod)
            throw new InvalidDataException("Invalid native operations system catalogue request.");
        return (BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]),BinaryPrimitives.ReadUInt64LittleEndian(payload[5..]),
            BinaryPrimitives.ReadUInt32LittleEndian(payload[13..]),payload[17]);
    }

    /// <summary>The decompressed catalogue, zero-padded to a multiple of 64 bits.</summary>
    public static byte[] WriteCatalogue(EdServerOperationsCatalogue catalogue)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        if(catalogue.SystemValues.Count>MaximumSystems||catalogue.Templates.Count>MaximumTemplates)
            throw new ArgumentException("Operations catalogue exceeds the private bound.");
        var w=new EdServerMissionBitWriter(MaximumCatalogueBytes*8);
        w.U32(catalogue.Version).U64(catalogue.ValidUntil).U64(catalogue.System).U32(catalogue.Range).Count(catalogue.SystemValues.Count);
        foreach(var (system,value) in catalogue.SystemValues)w.U64(system).U32(value);
        w.Count(catalogue.Templates.Count);
        foreach(var template in catalogue.Templates)
        {
            ArgumentNullException.ThrowIfNull(template);
            if(template.Rewards.Count>MaximumRewards||template.Systems.Count>MaximumSystems)throw new ArgumentException("Operation template exceeds the private bound.");
            Text(w,template.Name);Text(w,template.Image);w.U8(template.Kind).U8(template.Difficulty).U8(template.Variant).Count(template.Rewards.Count);
            foreach(var reward in template.Rewards)
            {
                ArgumentNullException.ThrowIfNull(reward);
                if(reward.Values.Count!=RewardValues)throw new ArgumentException("An operation reward has six values.");
                w.U8(reward.Kind).U64(reward.First).U64(reward.Second);Text(w,reward.Description);
                foreach(var value in reward.Values)w.U32(value);
            }
            w.U32(template.Slots).Count(template.Systems.Count);
            foreach(var system in template.Systems)w.U64(system);
        }
        var padded=Math.Max(64,(w.Bits+63)/64*64);
        var bytes=new byte[padded/8];w.ToBytes().CopyTo(bytes,0);return bytes;
    }
    public static EdServerOperationsCatalogue ReadCatalogue(ReadOnlySpan<byte> data)
    {
        if(data.Length==0||data.Length%8!=0||data.Length>MaximumCatalogueBytes)throw new InvalidDataException("Invalid operations catalogue size.");
        var r=new Reader(data,data.Length*8);
        var version=(uint)r.Bits(32);var until=r.Bits(64);var system=r.Bits(64);var range=(uint)r.Bits(32);
        var values=new (ulong,uint)[r.Count(MaximumSystems)];
        for(var i=0;i<values.Length;i++)values[i]=(r.Bits(64),(uint)r.Bits(32));
        var templates=new EdServerOperationTemplate[r.Count(MaximumTemplates)];
        for(var i=0;i<templates.Length;i++)
        {
            var name=r.Text();var image=r.Text();var kind=(byte)r.Bits(8);var difficulty=(byte)r.Bits(8);var variant=(byte)r.Bits(8);
            var rewards=new EdServerOperationReward[r.Count(MaximumRewards)];
            for(var j=0;j<rewards.Length;j++)
            {
                var rewardKind=(byte)r.Bits(8);var first=r.Bits(64);var second=r.Bits(64);var description=r.Text();
                var numbers=new uint[RewardValues];for(var k=0;k<numbers.Length;k++)numbers[k]=(uint)r.Bits(32);
                rewards[j]=new(rewardKind,first,second,description,numbers);
            }
            var slots=(uint)r.Bits(32);var systems=new ulong[r.Count(MaximumSystems)];
            for(var j=0;j<systems.Length;j++)systems[j]=r.Bits(64);
            templates[i]=new(name,image,kind,difficulty,variant,rewards,slots,systems);
        }
        // Zero padding to the 64-bit boundary; anything else is trailing data.
        if(data.Length*8-r.Position>=64)throw new InvalidDataException("Operations catalogue has trailing data.");
        while(!r.End)if(r.Bits(1)!=0)throw new InvalidDataException("Nonzero operations catalogue padding.");
        return new(version,until,system,range,values,templates);
    }

    /// <summary>RPC103/RPC104 payload (method byte included, unaligned): U32 request, compact byte count, Snappy block.</summary>
    public static EdServerMissionWire WriteReply(byte method,uint request,EdServerOperationsCatalogue catalogue)
    {
        if(method is not(CatalogueReplyMethod or SystemReplyMethod))throw new ArgumentException("Not an operations catalogue reply method.");
        var compressed=EdServerSnappy.Compress(WriteCatalogue(catalogue));
        if(compressed.Length>MaximumCatalogueBytes)throw new ArgumentException("Operations catalogue reply exceeds the private bound.");
        var w=new EdServerMissionBitWriter(MaximumCatalogueBytes*8+128);
        w.U8(method).U32(request).Length(compressed.Length);
        foreach(var b in compressed)w.U8(b);
        return new EdServerMissionWire(w.Bits,w.ToBytes());
    }
    public static (byte Method,uint Request,EdServerOperationsCatalogue Catalogue) ReadReply(ReadOnlySpan<byte> payload,int payloadBits)
    {
        if(payloadBits<8+32+5||payload.Length!=(payloadBits+7)/8||payload[0] is not(CatalogueReplyMethod or SystemReplyMethod))
            throw new InvalidDataException("Invalid operations catalogue reply.");
        var r=new Reader(payload,payloadBits);var method=(byte)r.Bits(8);
        var request=(uint)r.Bits(32);var length=r.Count(MaximumCatalogueBytes);
        var compressed=new byte[length];for(var i=0;i<length;i++)compressed[i]=(byte)r.Bits(8);
        if(!r.End)throw new InvalidDataException("Operations catalogue reply has trailing data.");
        return (method,request,ReadCatalogue(EdServerSnappy.Decompress(compressed,MaximumCatalogueBytes)));
    }

    private static void Text(EdServerMissionBitWriter w,EdServerMissionText text)
    {
        if(text.Length>MaximumTextBytes)throw new ArgumentException("Operations catalogue string exceeds the private bound.");
        w.Text(text);
    }

    private ref struct Reader(ReadOnlySpan<byte> data,int limit)
    {
        private readonly ReadOnlySpan<byte> data=data;
        private int p;
        public readonly bool End=>p>=limit;
        public readonly int Position=>p;
        public ulong Bits(int count)
        {
            if(count is <0 or >64||p>limit-count)throw new InvalidDataException("Truncated operations catalogue.");
            ulong value=0;for(var i=0;i<count;i++,p++)value|=(ulong)((data[p/8]>>(p%8))&1)<<i;return value;
        }
        public int Count(int maximum)
        {
            var exponent=(int)Bits(5);var value=((1UL<<exponent)|Bits(exponent))-1;
            if(value>(ulong)maximum)throw new InvalidDataException("Operations catalogue count exceeds the private bound.");
            return (int)value;
        }
        public EdServerMissionText Text()
        {
            var length=Bits(32);
            if(length>MaximumTextBytes||(long)length*8>limit-p)throw new InvalidDataException("Truncated operations catalogue string.");
            var bytes=new byte[length];for(var i=0;i<bytes.Length;i++)bytes[i]=(byte)Bits(8);
            try{return new(bytes);}finally{CryptographicOperations.ZeroMemory(bytes);}
        }
    }
}
