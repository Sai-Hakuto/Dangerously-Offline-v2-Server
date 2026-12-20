using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.NativeFormat.Replication;

public sealed record EdServerStoredStateRegistration(uint Handle,ulong Island,ulong Key,string Name);
public readonly record struct EdServerStoredStateValue(uint Handle,uint Value);

/// <summary>334925 ServerStoredStateBridge, global49..55 on the155-method owner.
/// Descriptor5133BC8/reader985DB0: U32 handle, U64 island, U64 key, narrow FString.
/// Native54 initializes a shared value,53 applies a value update,52 completes handle release.
/// Native55 only detaches remote tracking; it must not be invented as an ordinary register ACK.</summary>
public static class EdServerStoredStateCodec
{
    public const byte RegisterMethod=49,SetMethod=50,ReleaseMethod=51,ReleasedMethod=52,ChangedMethod=53,InitialMethod=54,DetachedMethod=55;
    public const int MaximumNameBytes=512;
    private static readonly UTF8Encoding Utf8=new(false,true);
    public static EdServerStoredStateRegistration ReadRegistration(EdServerCallEnvelope call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if(call.PayloadBits%8!=0||call.PayloadBits<208||call.PayloadBits>(25+MaximumNameBytes)*8)
            throw new InvalidDataException("Invalid stored-state registration size.");
        var bytes=call.CopyPayload();
        try
        {
            if(bytes[0]!=RegisterMethod)throw new InvalidDataException("Invalid stored-state registration method.");
            var size=BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(21));
            if(size==0||size>MaximumNameBytes||size!=bytes.Length-25)throw new InvalidDataException("Invalid stored-state name bound.");
            var name=Utf8.GetString(bytes.AsSpan(25));
            if(name.Any(char.IsControl))throw new InvalidDataException("Invalid stored-state name.");
            return new(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(1)),BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(5)),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(13)),name);
        }
        finally{CryptographicOperations.ZeroMemory(bytes.AsSpan());}
    }
    public static EdServerStoredStateValue ReadSet(EdServerCallEnvelope call)
    {
        var bytes=Fixed(call,SetMethod,72);
        try{return new(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(1)),BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(5)));}
        finally{CryptographicOperations.ZeroMemory(bytes.AsSpan());}
    }
    public static uint ReadRelease(EdServerCallEnvelope call)
    {
        var bytes=Fixed(call,ReleaseMethod,40);
        try{return BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(1));}finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    public static EdServerCallEnvelope CreateInitial(ulong controller,uint handle,uint value)=>Pair(controller,InitialMethod,handle,value);
    public static EdServerCallEnvelope CreateChanged(ulong controller,uint handle,uint value)=>Pair(controller,ChangedMethod,handle,value);
    public static EdServerCallEnvelope CreateReleased(ulong controller,uint handle)
    {
        Span<byte> bytes=stackalloc byte[5];bytes[0]=ReleasedMethod;BinaryPrimitives.WriteUInt32LittleEndian(bytes[1..],handle);
        try{return new(controller,false,40,bytes);}finally{bytes.Clear();}
    }
    private static EdServerCallEnvelope Pair(ulong controller,byte method,uint handle,uint value)
    {
        Span<byte> bytes=stackalloc byte[9];bytes[0]=method;BinaryPrimitives.WriteUInt32LittleEndian(bytes[1..],handle);BinaryPrimitives.WriteUInt32LittleEndian(bytes[5..],value);
        try{return new(controller,false,72,bytes);}finally{bytes.Clear();}
    }
    private static byte[] Fixed(EdServerCallEnvelope call,byte method,int bits)
    {
        ArgumentNullException.ThrowIfNull(call);
        if(call.PayloadBits!=bits)throw new InvalidDataException("Invalid stored-state message size.");
        var bytes=call.CopyPayload();
        if(bytes[0]!=method){CryptographicOperations.ZeroMemory(bytes);throw new InvalidDataException("Invalid stored-state method.");}
        return bytes;
    }
}
