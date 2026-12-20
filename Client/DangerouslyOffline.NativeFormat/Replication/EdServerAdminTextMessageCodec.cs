using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// RPC0, server to client on the ServerAdmin controller, letter 22 (delivery class 1), flag clear: one string, a U32 little-endian byte
/// count followed by that many UTF-8 bytes (no terminator).
/// EVIDENCE (private captures full-20261027-024126 and full-20261101-000606, client 334925): every RPC0 the official server sent held one
/// text message, XML (<c>&lt;engineerUpdate&gt;</c>, <c>&lt;voucherUpdate&gt;</c>, ...) or JSON (<c>{"cmd":"colonisationUpdate",...}</c>).
/// A captured 176-byte letter body decodes as a 48-bit reference, flag 0, a compressed length of 1344 bits, then the payload
/// <c>00 | A3 00 00 00 | 163 bytes of XML</c>, which fills the body exactly. The client hands the text to ServerAdminRegister (1D65510):
/// XML first (1D9CDE0: root tag looked up in the subscription map), else JSON (1D9CAC0: root member "cmd").
/// </summary>
public static class EdServerAdminTextMessageCodec
{
    public const byte Method=0;
    /// <summary>Text bound: the method byte, the count and the text stay within <see cref="EdServerCallEnvelopeCodec.MaximumPayloadBits"/>.</summary>
    public const int MaximumTextBytes=EdServerCallEnvelopeCodec.MaximumPayloadBits/8-5;

    public static EdServerCallEnvelope CreatePush(ulong controller,string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var count=Encoding.UTF8.GetByteCount(text);
        if(count is 0 or >MaximumTextBytes)throw new ArgumentOutOfRangeException(nameof(text),"Invalid native RPC0 text length.");
        var payload=new byte[5+count];
        try
        {
            payload[0]=Method;BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(1,4),(uint)count);Encoding.UTF8.GetBytes(text,payload.AsSpan(5));
            return new(controller,false,payload.Length*8,payload);
        }
        finally{CryptographicOperations.ZeroMemory(payload.AsSpan());}
    }

    /// <summary>Exact decode of an RPC0 payload (method byte included).</summary>
    public static string ReadPush(ReadOnlySpan<byte> payload,int bits)
    {
        if(bits%8!=0||payload.Length!=bits/8||payload.Length<6||payload[0]!=Method
            ||BinaryPrimitives.ReadUInt32LittleEndian(payload[1..5])!=(uint)(payload.Length-5))
            throw new InvalidDataException("Invalid native RPC0 shape.");
        return new UTF8Encoding(false,true).GetString(payload[5..]);
    }

    public static string ReadPush(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.Flag)throw new InvalidDataException("Invalid native RPC0 flag.");
        var payload=message.CopyPayload();
        try{return ReadPush(payload,message.PayloadBits);}
        finally{CryptographicOperations.ZeroMemory(payload.AsSpan());}
    }
}
