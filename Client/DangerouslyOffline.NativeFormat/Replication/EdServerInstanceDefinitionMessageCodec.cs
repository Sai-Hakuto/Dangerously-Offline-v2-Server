using System.Buffers.Binary;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// One RPC18 instance-definition item (build 334925 item reader 968220). Wire order, no alignment inside the item:
/// U64 template (53C900, +0); pose 968480 = U64 anchor body address, six raw 64-bit words (position xyz, then a rotation
/// vector; doubles) and a 1-bit flag (1E61C0); U8 kind (53B9E0, +B0: 1 conflict zone, 2 nav beacon, 3 resource extraction
/// site, 4 codex; 0 = fixed event / scenario sites: SCENARIO81 crash sites, $FIXED_EVENT_*); FString title (+B8) and FString prefab (+C0), each a raw U32 byte length then
/// bytes (626C40); two 32-bit floats (+D0, +E0); U32 count and that many U32 values (+108); U32 (+110).
/// Official shapes (private captures): nav beacon kind 2, "$MULTIPLAYER_SCENARIO42_TITLE;"/"Fixed_Human_Wreck", floats 2000/0,
/// values [3,5,2], tail 2, anchored to the arrival star; resource sites kind 3 "StellarForge_AsteroidCluster" on a ring body. The trailing U32
/// matches the signal threat level where the title names one ($FIXED_EVENT_HIGHTHREATSCENARIO_T5 tail 5, _T7 tail 7; INFERENCE).
/// </summary>
public sealed record InstanceDefinitionItem(ulong Template,ulong Anchor,double X,double Y,double Z,double RotX,double RotY,double RotZ,
    bool PoseFlag,byte Kind,string Title,string Prefab,float Radius,float Value,IReadOnlyList<uint> Tags,uint Tail)
{
    /// <summary>Server-side only, never serialized: the RPC10 scenario (client state machine) name activated at this marker when it is not
    /// the template's default one (a per-visit nav beacon incident or an Anarchy-government beacon). Null: the template's default.</summary>
    public string? Scenario{get;init;}
}

/// <summary>RPC17/18 (build 334925): request reader 984000 takes target U64, system U64 and bool; reply reader 9837A0 takes the
/// correlated target U64, then 934850: a compressed U32 count (5-bit exponent of count+1, then that many residual bits) and that many
/// <see cref="InstanceDefinitionItem"/>s. Server-to-client calls are unaligned: the official empty reply is 77 bits, and every captured
/// non-empty reply decodes to exactly its declared width with this layout.</summary>
public static class EdServerInstanceDefinitionMessageCodec
{
    public const byte Method=17,ReplyMethod=18;
    /// <summary>Private bounds, well above any captured reply (11 items, 31-byte labels, 3 values).</summary>
    public const int MaximumItems=64,MaximumLabel=256,MaximumTags=32;

    public static (ulong Target,ulong System,bool Option) ReadRequest(ReadOnlySpan<byte> bytes,int bits,bool aligned)
    {
        // Method byte, two 64-bit numbers and one Boolean that fills a byte: the request only exists in the aligned mode.
        const int size=1+8+8+1;
        var shaped=aligned&&bits==size*8&&bytes.Length==size&&bytes[0]==Method&&bytes[size-1]<=1;
        if(!shaped)throw new InvalidDataException("Invalid native instance definition request.");
        var target=BinaryPrimitives.ReadUInt64LittleEndian(bytes[1..]);
        var system=BinaryPrimitives.ReadUInt64LittleEndian(bytes[9..]);
        if(target is 0 or >(1UL<<48)-1||system==0)throw new InvalidDataException("Invalid native instance definition identity.");
        return (target,system,bytes[size-1]==1);
    }
    public static EdServerCallEnvelope CreateEmptyReply(ulong controller,ulong target)=>CreateReply(controller,target,[]);

    public static EdServerCallEnvelope CreateReply(ulong controller,ulong target,IReadOnlyList<InstanceDefinitionItem> items)
    {
        if(target is 0 or >(1UL<<48)-1)throw new ArgumentException("A native target reference is required.");
        if(items.Count>MaximumItems)throw new ArgumentException("Too many native instance definitions.");
        var bits=8+64+5+32;
        foreach(var item in items)bits+=ItemBits(item);
        var payload=new byte[(bits+7)/8];var p=0;
        Write(payload,ref p,ReplyMethod,8);Write(payload,ref p,target,64);
        var exponent=System.Numerics.BitOperations.Log2((uint)items.Count+1);
        Write(payload,ref p,(ulong)exponent,5);Write(payload,ref p,(ulong)items.Count+1-(1UL<<exponent),exponent);
        foreach(var item in items)
        {
            Write(payload,ref p,item.Template,64);Write(payload,ref p,item.Anchor,64);
            foreach(var value in (ReadOnlySpan<double>)[item.X,item.Y,item.Z,item.RotX,item.RotY,item.RotZ])
                Write(payload,ref p,BitConverter.DoubleToUInt64Bits(value),64);
            Write(payload,ref p,item.PoseFlag?1UL:0UL,1);Write(payload,ref p,item.Kind,8);
            WriteLabel(payload,ref p,item.Title);WriteLabel(payload,ref p,item.Prefab);
            Write(payload,ref p,BitConverter.SingleToUInt32Bits(item.Radius),32);Write(payload,ref p,BitConverter.SingleToUInt32Bits(item.Value),32);
            Write(payload,ref p,(ulong)item.Tags.Count,32);foreach(var tag in item.Tags)Write(payload,ref p,tag,32);
            Write(payload,ref p,item.Tail,32);
        }
        return new(controller,false,p,payload.AsSpan(0,(p+7)/8));
    }

    /// <summary>Exact decode of an RPC18 payload (method byte included); throws on trailing bits or any bound.</summary>
    public static IReadOnlyList<InstanceDefinitionItem> ReadReply(ReadOnlySpan<byte> payload,int bits,out ulong target)
    {
        if(bits<8+64+5||payload.Length!=(bits+7)/8)throw new InvalidDataException("Invalid native RPC18 bound.");
        var p=0;
        if(Read(payload,ref p,8,bits)!=ReplyMethod)throw new InvalidDataException("Invalid native RPC18 method.");
        return ReadBody(payload,ref p,bits,out target);
    }
    /// <summary>Exact decode of RPC18 argument bits (method byte excluded), the form a private capture stores.</summary>
    public static IReadOnlyList<InstanceDefinitionItem> ReadReplyArguments(ReadOnlySpan<byte> arguments,int bits,out ulong target)
    {
        if(bits<64+5||arguments.Length!=(bits+7)/8)throw new InvalidDataException("Invalid native RPC18 argument bound.");
        var p=0;return ReadBody(arguments,ref p,bits,out target);
    }
    private static IReadOnlyList<InstanceDefinitionItem> ReadBody(ReadOnlySpan<byte> data,ref int p,int bits,out ulong target)
    {
        target=Read(data,ref p,64,bits);
        var exponent=(int)Read(data,ref p,5,bits);
        if(exponent>31)throw new InvalidDataException("Invalid native RPC18 count.");
        var count=(1UL<<exponent)+Read(data,ref p,exponent,bits)-1;
        if(count>MaximumItems)throw new InvalidDataException("Native RPC18 list exceeds the private bound.");
        var items=new List<InstanceDefinitionItem>((int)count);
        for(var i=0;i<(int)count;i++)items.Add(ReadItem(data,ref p,bits));
        if(p!=bits)throw new InvalidDataException("Native RPC18 has trailing bits.");
        return items;
    }
    private static InstanceDefinitionItem ReadItem(ReadOnlySpan<byte> data,ref int p,int bits)
    {
        var template=Read(data,ref p,64,bits);var anchor=Read(data,ref p,64,bits);
        Span<double> pose=stackalloc double[6];
        for(var i=0;i<6;i++)pose[i]=BitConverter.UInt64BitsToDouble(Read(data,ref p,64,bits));
        var flag=Read(data,ref p,1,bits)!=0;var kind=(byte)Read(data,ref p,8,bits);
        var title=ReadLabel(data,ref p,bits);var prefab=ReadLabel(data,ref p,bits);
        var radius=BitConverter.UInt32BitsToSingle((uint)Read(data,ref p,32,bits));var value=BitConverter.UInt32BitsToSingle((uint)Read(data,ref p,32,bits));
        var tagCount=Read(data,ref p,32,bits);
        if(tagCount>MaximumTags)throw new InvalidDataException("Native RPC18 item values exceed the private bound.");
        var tags=new uint[tagCount];for(var i=0;i<tags.Length;i++)tags[i]=(uint)Read(data,ref p,32,bits);
        var tail=(uint)Read(data,ref p,32,bits);
        return new(template,anchor,pose[0],pose[1],pose[2],pose[3],pose[4],pose[5],flag,kind,title,prefab,radius,value,tags,tail);
    }
    private static int ItemBits(InstanceDefinitionItem item)
    {
        if(item.Tags.Count>MaximumTags)throw new ArgumentException("Too many native instance definition values.");
        return 64+64+6*64+1+8+LabelBits(item.Title)+LabelBits(item.Prefab)+32+32+32+32*item.Tags.Count+32;
    }
    private static int LabelBits(string value)
    {
        if(value.Length>MaximumLabel||value.Any(c=>c is <(char)0x20 or >(char)0x7E))throw new ArgumentException("Invalid native instance definition label.");
        return 32+8*value.Length;
    }
    private static void WriteLabel(Span<byte> data,ref int p,string value)
    {
        Write(data,ref p,(ulong)value.Length,32);
        foreach(var c in value)Write(data,ref p,c,8);
    }
    private static string ReadLabel(ReadOnlySpan<byte> data,ref int p,int bits)
    {
        var length=Read(data,ref p,32,bits);
        if(length>MaximumLabel)throw new InvalidDataException("Native RPC18 label exceeds the private bound.");
        var chars=new char[length];for(var i=0;i<chars.Length;i++)chars[i]=(char)Read(data,ref p,8,bits);
        return new string(chars);
    }
    private static ulong Read(ReadOnlySpan<byte> payload,ref int position,int width,int limit)
    {
        if(width is <0 or >64||position<0||position+width>limit)throw new InvalidDataException("Truncated native RPC18.");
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
