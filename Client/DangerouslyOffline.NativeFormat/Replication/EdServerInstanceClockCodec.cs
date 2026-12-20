using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// RPC12, server to client on the ServerAdmin controller, letter 22 (delivery class 1), flag clear: one U64, the island server's clock
/// in milliseconds (72 payload bits with the method byte).
/// Evidence (private captures, 130 official RPC12): every RPC3 island assignment is followed in the same frame by RPC12 then RPC133
/// (130/130, flight modes 0 and 1, docked starts included). Consecutive values advance by the elapsed wall time to within a few ms
/// (+112,626 over 112.62 s). The value minus UTC is constant per server node (5 distinct bases, 7.5 h to 103 h): it is the node's uptime,
/// not Unix time, so any monotonic millisecond clock with a plausible base is equivalent.
/// </summary>
public static class EdServerInstanceClockCodec
{
    public const byte Method=12;
    public const int PayloadBits=8+64;

    public static EdServerCallEnvelope CreatePush(ulong controller,ulong milliseconds)
    {
        Span<byte> payload=stackalloc byte[9];payload[0]=Method;BinaryPrimitives.WriteUInt64LittleEndian(payload[1..],milliseconds);
        return new(controller,false,PayloadBits,payload);
    }

    /// <summary>Exact decode of an RPC12 payload (method byte included).</summary>
    public static ulong ReadPush(ReadOnlySpan<byte> payload,int bits)
    {
        if(bits!=PayloadBits||payload.Length!=9||payload[0]!=Method)throw new InvalidDataException("Invalid native RPC12 shape.");
        return BinaryPrimitives.ReadUInt64LittleEndian(payload[1..]);
    }

    public static ulong ReadPush(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.Flag)throw new InvalidDataException("Invalid native RPC12 flag.");
        var payload=message.CopyPayload();
        try{return ReadPush(payload,message.PayloadBits);}
        finally{CryptographicOperations.ZeroMemory(payload.AsSpan());}
    }
}
