using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>334925 ServerAdmin global8: registration9790C0 (including the first two shared entries),
/// descriptor5133888, reader982E30: U32, align, U32, align. Callback987D50 forwards to an optional service.
/// Field meanings are unresolved; this is not resource-bridge local8 (985730).</summary>
public static class EdServerControllerNotificationCodec
{
    public const byte Method=8;
    public static (uint First,uint Second) Read(EdServerCallEnvelope call)
    {
        if(call.PayloadBits!=72)throw new InvalidDataException("Invalid controller8 notification size.");
        var bytes=call.CopyPayload();
        try
        {
            if(bytes[0]!=Method)throw new InvalidDataException("Invalid controller8 notification method.");
            return(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(1)),BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(5)));
        }
        finally{CryptographicOperations.ZeroMemory(bytes.AsSpan());}
    }
}
