using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// The two client controller calls the pinned 334925 client sends when its ship is destroyed, and the one
/// server reply the official service returned (capture full-20261025-231412, the only capture with a death;
/// shapes and counts only):
/// <list type="bullet">
/// <item>RPC129, primary controller, letter22: one Bool (descriptor51339C8, reader9840B0 -> 1E61C0, width1),
/// padded to a byte in the aligned (mode3) stream, i.e.8+8 bits. Sent true at destruction and false
/// after <c>PUT commander/death</c>. The official server sent nothing back for either call.</item>
/// <item>RPC123, missions controller, letter22: three U32, each followed by the alignment helper
/// (descriptor5278730, reader2264210), 8+96 bits. Registered by2261100, the
/// ServerOperationsScenarioBridge block (methods102..126). One sample; values are not recorded here.</item>
/// <item>RPC102, server to client on the same missions controller, letter22, flag clear: one U32
/// (descriptor5133898, reader982A70), 8+32 bits; envelope body99 bits unaligned. Observed value 0,
/// 0.75 s after RPC123 and before <c>PUT commander/death</c>.</item>
/// </list>
/// Field semantics are NOT proven (one sample). The private service has no operations/scenarios, so it
/// answers RPC123 with the captured constant result 0 and never echoes client values.
/// </summary>
public static class EdServerDeathSequenceCodec
{
    public const byte FlagMethod=129,OperationsNoticeMethod=123,OperationsResultMethod=102;
    public const int OperationsNoticeBits=8+96,OperationsResultBits=8+32;

    /// <summary>Aligned callers send the Bool padded to a byte (16 bits); unaligned ones send 9 bits. Padding must be zero.</summary>
    public static int FlagBits(bool alignedValues)=>alignedValues?16:9;

    public static bool ReadFlag(EdServerCallEnvelope message,bool alignedValues)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.PayloadBits!=FlagBits(alignedValues))throw new InvalidDataException("Invalid native RPC129 shape.");
        var data=message.CopyPayload();
        try
        {
            if(data[0]!=FlagMethod||data[1]>1)throw new InvalidDataException("Invalid native RPC129 value.");
            return data[1]!=0;
        }
        finally{CryptographicOperations.ZeroMemory(data.AsSpan());}
    }

    public static (uint First,uint Second,uint Third) ReadOperationsNotice(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.PayloadBits!=OperationsNoticeBits)throw new InvalidDataException("Invalid native RPC123 shape.");
        var data=message.CopyPayload();
        try
        {
            if(data[0]!=OperationsNoticeMethod)throw new InvalidDataException("Invalid native RPC123 method.");
            return (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1)),BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(5)),
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(9)));
        }
        finally{CryptographicOperations.ZeroMemory(data.AsSpan());}
    }

    /// <summary>The captured reply: method102, one U32 result, flag clear.</summary>
    public static EdServerCallEnvelope CreateOperationsResult(ulong reference,uint result=0)
    {
        Span<byte> data=stackalloc byte[5];data[0]=OperationsResultMethod;BinaryPrimitives.WriteUInt32LittleEndian(data[1..],result);
        return new(reference,false,OperationsResultBits,data);
    }

    public static uint ReadOperationsResult(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.Flag||message.PayloadBits!=OperationsResultBits)throw new InvalidDataException("Invalid native RPC102 shape.");
        var data=message.CopyPayload();
        try
        {
            if(data[0]!=OperationsResultMethod)throw new InvalidDataException("Invalid native RPC102 method.");
            return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1,sizeof(uint)));
        }
        finally{CryptographicOperations.ZeroMemory(data.AsSpan());}
    }
}
