using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.NativeFormat.Replication;

public sealed record EdServerResourceClaim(uint Request,uint Context,ulong Owner,string Resource,IReadOnlyList<uint> Candidates,
    uint Minimum,uint Maximum,bool Timed,byte Flag);
public readonly record struct EdServerResourceRenewal(uint Request,ulong Entity);

/// <summary>ServerAdmin resource wire grammar, independently checked against 3619 selected 334925 records:
/// RPC56 claim, RPC59 renew and RPC60 release (client to server) and RPC62 result (server to client).
/// Client claim sender is 1D3D960; result consumer 1D78900(request, entity, value). A zero entity is a
/// denial. Only the wire grammar lives here: grant policy and entity lifetime belong to the session.</summary>
public static class EdServerResourceClaimCodec
{
    public const byte ClaimMethod=56,RenewMethod=59,ReleaseMethod=60,ResultMethod=62;
    public const int ResultBits=8+128,RenewBits=8+96,ReleaseBits=8+64;
    public const int MaximumResourceBytes=128,MaximumCandidates=256;
    public static EdServerResourceClaim ReadClaim(EdServerCallEnvelope message,bool aligned)
    {
        ArgumentNullException.ThrowIfNull(message);
        // Live ServerAdmin56 evidence is aligned mode3. The bridge-local serializer has
        // two single-bit flags, but its global descriptor identity has not been proved;
        // aligned captures cannot distinguish a final byte from bool plus padding.
        if(!aligned)throw new InvalidDataException("Compact ServerAdmin resource claims are not verified.");
        if(message.PayloadBits is <8+32+32+64+32+5+64+1+8 or >EdServerCallEnvelopeCodec.MaximumPayloadBits)
            throw new InvalidDataException("Invalid resource-claim size.");
        var bytes=message.CopyPayload();var bits=message.PayloadBits;var p=0;
        try
        {
            if(Read(bytes,ref p,8,bits)!=ClaimMethod)throw new InvalidDataException("Invalid resource-claim method.");
            var request=(uint)Read(bytes,ref p,32,bits);var context=(uint)Read(bytes,ref p,32,bits);var owner=Read(bytes,ref p,64,bits);
            var length=Read(bytes,ref p,32,bits);
            if(length is 0 or >MaximumResourceBytes)throw new InvalidDataException("Resource-claim name exceeds the private bound.");
            var name=new byte[length];
            for(var i=0;i<name.Length;i++)name[i]=(byte)Read(bytes,ref p,8,bits);
            if(name.Any(c=>c is <0x20 or >0x7E))throw new InvalidDataException("Resource-claim name is not printable ASCII.");
            var count=Compressed(bytes,ref p,bits);
            if(count>MaximumCandidates)throw new InvalidDataException("Resource-claim candidate list exceeds the private bound.");
            var candidates=new uint[count];
            for(var i=0;i<candidates.Length;i++)candidates[i]=(uint)Read(bytes,ref p,32,bits);
            Align(bytes,ref p,bits,aligned);
            var minimum=(uint)Read(bytes,ref p,32,bits);var maximum=(uint)Read(bytes,ref p,32,bits);
            var timed=Read(bytes,ref p,1,bits)!=0;Align(bytes,ref p,bits,aligned);var flag=(byte)Read(bytes,ref p,8,bits);
            if(p!=bits)throw new InvalidDataException("Resource claim has trailing data.");
            return new(request,context,owner,Encoding.ASCII.GetString(name),candidates,minimum,maximum,timed,flag);
        }
        finally{CryptographicOperations.ZeroMemory(bytes.AsSpan());}
    }
    public static EdServerResourceRenewal ReadRenewal(EdServerCallEnvelope message)
    {
        var bytes=Fixed(message,RenewMethod,RenewBits);var p=8;
        try{return new((uint)Read(bytes,ref p,32,RenewBits),Read(bytes,ref p,64,RenewBits));}
        finally{CryptographicOperations.ZeroMemory(bytes.AsSpan());}
    }
    public static ulong ReadRelease(EdServerCallEnvelope message)
    {
        var bytes=Fixed(message,ReleaseMethod,ReleaseBits);var p=8;
        try{return Read(bytes,ref p,64,ReleaseBits);}
        finally{CryptographicOperations.ZeroMemory(bytes.AsSpan());}
    }
    /// <summary>RPC62. Observed grants select a candidate; the offline authority owns selection policy.
    /// Observed renewals echo the entity. Entity zero denies.</summary>
    public static EdServerCallEnvelope CreateResult(ulong controller,uint request,ulong entity,uint value)
    {
        Span<byte> payload=stackalloc byte[ResultBits/8];payload.Clear();var p=0;
        Write(payload,ref p,ResultMethod,8);Write(payload,ref p,request,32);Write(payload,ref p,entity,64);Write(payload,ref p,value,32);
        try{return new(controller,false,p,payload);}finally{CryptographicOperations.ZeroMemory(payload);}
    }
    public static EdServerCallEnvelope CreateDenial(ulong controller,uint request)=>CreateResult(controller,request,0,0);
    private static byte[] Fixed(EdServerCallEnvelope message,byte method,int bits)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.PayloadBits!=bits)throw new InvalidDataException("Invalid resource-claim message size.");
        var bytes=message.CopyPayload();var p=0;
        if(Read(bytes,ref p,8,bits)!=method){CryptographicOperations.ZeroMemory(bytes);throw new InvalidDataException("Invalid resource-claim method.");}
        return bytes;
    }
    private static uint Compressed(ReadOnlySpan<byte> bytes,ref int p,int bits)
    {
        var exponent=(int)Read(bytes,ref p,5,bits);
        return (uint)((1UL<<exponent)+Read(bytes,ref p,exponent,bits)-1);
    }
    private static void Align(ReadOnlySpan<byte> bytes,ref int p,int bits,bool enabled)
    {if(enabled&&p%8!=0&&Read(bytes,ref p,8-p%8,bits)!=0)throw new InvalidDataException("Nonzero resource-claim alignment padding.");}
    private static ulong Read(ReadOnlySpan<byte> bytes,ref int p,int count,int bits)
    {
        if(count is <0 or >64||p<0||p>bits-count)throw new InvalidDataException("Truncated resource-claim field.");
        ulong value=0;for(var i=0;i<count;i++,p++)value|=(ulong)((bytes[p/8]>>(p%8))&1)<<i;return value;
    }
    private static void Write(Span<byte> payload,ref int position,ulong value,int width)
    {
        for(var i=0;i<width;i++,position++)
            if((value&(1UL<<i))!=0)payload[position>>3]|=(byte)(1<<(position&7));
    }
}
