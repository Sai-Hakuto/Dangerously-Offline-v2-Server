using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

public readonly record struct EdServerMissionListQuery(uint Correlation,ulong Market,ulong System);

/// <summary>Current mission-list record grammar. Global80/81 routing requires descriptor proof.
/// Only a complete no-offers sentinel is authored; mission generation/acceptance is not implemented.</summary>
public static class EdServerMissionListMessageCodec
{
    public const byte RequestMethod=80,ReplyMethod=81;
    public const int EmptyReplyBits=712;
    public static EdServerMissionListQuery ReadRequest(EdServerCallEnvelope message,bool aligned)
    {
        if(!message.Flag||message.PayloadBits<275)throw new InvalidDataException("Invalid mission-list request flags/size.");
        var bytes=message.CopyPayload();var p=0;
        try
        {
            if(Read(bytes,ref p,8,message.PayloadBits)!=RequestMethod)throw new InvalidDataException("Invalid mission-list method.");
            var id=(uint)Read(bytes,ref p,32,message.PayloadBits);Align(bytes,ref p,message.PayloadBits,aligned);
            var market=Read(bytes,ref p,64,message.PayloadBits);var system=Read(bytes,ref p,64,message.PayloadBits);
            Read(bytes,ref p,8,message.PayloadBits);
            var name=Read(bytes,ref p,32,message.PayloadBits);
            if(name>1024)throw new InvalidDataException("Mission-list narrow string exceeds the private bound.");
            Skip(ref p,checked((int)name*8),message.PayloadBits);
            Read(bytes,ref p,1,message.PayloadBits);Vector(bytes,ref p,32,message.PayloadBits);
            Read(bytes,ref p,1,message.PayloadBits);Vector(bytes,ref p,64,message.PayloadBits);
            Read(bytes,ref p,1,message.PayloadBits);Align(bytes,ref p,message.PayloadBits,aligned);
            if(p!=message.PayloadBits)throw new InvalidDataException("Mission-list request has trailing data.");
            return new(id,market,system);
        }
        finally{CryptographicOperations.ZeroMemory(bytes.AsSpan());}
    }
    public static EdServerCallEnvelope CreateNoOffersReply(ulong controller,uint correlation)
    {
        var bytes=new byte[EmptyReplyBits/8];var p=0;
        Write(bytes,ref p,ReplyMethod,8);Write(bytes,ref p,correlation,32);
        for(var i=0;i<4;i++)Write(bytes,ref p,0,32); // four empty narrow strings
        for(var i=0;i<3;i++)Write(bytes,ref p,0,32);
        Write(bytes,ref p,0,16);Write(bytes,ref p,0,64);Write(bytes,ref p,0,64);
        for(var i=0;i<3;i++)Write(bytes,ref p,0,5); // three distinct compressed vectors
        Write(bytes,ref p,0,32);Write(bytes,ref p,0,32); // A8 string, B0 scalar
        Write(bytes,ref p,ulong.MaxValue,64); // native +60 default, not offset-sorted
        Write(bytes,ref p,0,32);Write(bytes,ref p,0,1);Write(bytes,ref p,0,32); // B8, BC, C0 total
        Write(bytes,ref p,0,32);Write(bytes,ref p,0,32);Write(bytes,ref p,0,32); // C8 string, D0, D8 string
        if(p!=EmptyReplyBits)throw new InvalidOperationException("Mission-list sentinel field accounting differs.");
        try{return new(controller,false,p,bytes);}finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    private static void Vector(ReadOnlySpan<byte> bytes,ref int p,int width,int bits)
    {
        var count=Read(bytes,ref p,32,bits);
        if(count>128)throw new InvalidDataException("Mission-list vector exceeds the private bound.");
        Skip(ref p,checked((int)count*width),bits);
    }
    private static void Skip(ref int p,int count,int bits)
    {if(p<0||count<0||p>bits-count)throw new InvalidDataException("Truncated mission-list field.");p+=count;}
    private static ulong Read(ReadOnlySpan<byte> bytes,ref int p,int count,int bits)
    {
        var start=p;Skip(ref p,count,bits);ulong value=0;
        for(var i=0;i<count;i++)value|=(ulong)((bytes[(start+i)/8]>>((start+i)%8))&1)<<i;
        return value;
    }
    private static void Align(ReadOnlySpan<byte> bytes,ref int p,int bits,bool enabled)
    {if(enabled&&p%8!=0&&Read(bytes,ref p,8-p%8,bits)!=0)throw new InvalidDataException("Nonzero mission-list alignment padding.");}
    private static void Write(Span<byte> payload,ref int position,ulong value,int width)
    {
        for(var i=0;i<width;i++,position++)
            if((value&(1UL<<i))!=0)payload[position>>3]|=(byte)(1<<(position&7));
    }
}
