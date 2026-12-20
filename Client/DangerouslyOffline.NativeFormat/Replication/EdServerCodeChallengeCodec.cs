using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>One RPC133 code-integrity challenge: table index, byte length and image RVA of a client code slice, CRC seed.</summary>
public readonly record struct EdServerCodeChallenge(uint Index,uint Length,uint Rva,uint Seed);

/// <summary>The client's RPC134 answer: the challenge's first three words echoed and the CRC of its own code slice.</summary>
public readonly record struct EdServerCodeChallengeAnswer(uint Index,uint Length,uint Rva,uint Crc);

/// <summary>
/// RPC133 (server to client) and RPC134 (client to server) on the ServerAdmin controller, both letter 22 (delivery class 1), flag clear,
/// four U32 each (136 payload bits with the method byte).
/// RPC133 = {index, length, RVA, seed}; RPC134 = {index, length, RVA, CRC}, where CRC is the reflected CRC-32 (polynomial 0xEDB88320)
/// of the length bytes at RVA in the client's mapped image, register initialised to the seed and NOT inverted at the end.
/// Evidence (private captures, 172 official RPC133 and 172 RPC134 in 18 sessions):
/// - the official server cycled one fixed 13-entry table (index 1..13, then 1 again), the same entries and the same seed 0xFFE02443 in
///   every session and on every server node; the index advances per push and kept counting across separate captures on the same node;
/// - every RPC133 is answered immediately by RPC134 (172/172) echoing the first 12 bytes; each index always got the same CRC;
/// - all 13 slices lie in .text of the 2026.10.23.334925 image and all 13 CRCs recompute exactly from that file with the rule above;
/// - placement: after every RPC3 island assignment, following RPC12 (130/130), and standalone 0.1-0.4 s after every client RPC130
///   (42/42 RPC130 answered; every standalone RPC133 follows an RPC130).
/// It is a server-side integrity check of the client code. The client does not wait for anything after answering; whether a missing
/// or different challenge changes client behaviour is unknown.
/// </summary>
public static class EdServerCodeChallengeCodec
{
    public const byte ChallengeMethod=133,AnswerMethod=134;
    public const int PayloadBits=8+128;
    public const uint OfficialSeed=0xFFE0_2443;

    /// <summary>The official 13-entry table (index, length, RVA) and the CRC the 334925 client answered for each entry.</summary>
    public static readonly IReadOnlyList<(EdServerCodeChallenge Challenge,uint Crc334925)> Official=
    [
        (new(1,0x60,0x028B_B440,OfficialSeed),0xDDBC_9129),
        (new(2,0x60,0x028B_F4E0,OfficialSeed),0xCEE5_7238),
        (new(3,0x320,0x02C7_1AC0,OfficialSeed),0x0440_DD09),
        (new(4,0x3A0,0x02C7_1E60,OfficialSeed),0x534C_B2D1),
        (new(5,0xE60,0x02C7_23A0,OfficialSeed),0xFAD8_3128),
        (new(6,0x260,0x0380_1BE0,OfficialSeed),0x3CC3_CC74),
        (new(7,0xC0,0x043B_3F20,OfficialSeed),0x8215_881F),
        (new(8,0x2E0,0x02F5_F0A0,OfficialSeed),0xC5EA_09EF),
        (new(9,0x40,0x0054_1CA0,OfficialSeed),0x7354_D004),
        (new(10,0x120,0x0055_6980,OfficialSeed),0x167D_94D5),
        (new(11,0x620,0x01B2_E300,OfficialSeed),0x8C17_A5AF),
        (new(12,0x9E0,0x02E4_BE20,OfficialSeed),0xF4CB_6605),
        (new(13,0x1E0,0x02CC_6220,OfficialSeed),0xAD25_7959),
    ];

    /// <summary>The table entry following <paramref name="previousIndex"/> (0 = none issued yet), wrapping 13 to 1 as officially.</summary>
    public static EdServerCodeChallenge Next(uint previousIndex)=>Official[(int)(previousIndex%(uint)Official.Count)].Challenge;

    /// <summary>The official entry for an index, or null for an index outside 1..13.</summary>
    public static (EdServerCodeChallenge Challenge,uint Crc334925)? Entry(uint index)=>index is >=1 and <=13?Official[(int)index-1]:null;

    public static EdServerCallEnvelope CreateChallenge(ulong controller,EdServerCodeChallenge challenge)
    {
        Span<byte> payload=stackalloc byte[17];payload[0]=ChallengeMethod;
        BinaryPrimitives.WriteUInt32LittleEndian(payload[1..],challenge.Index);BinaryPrimitives.WriteUInt32LittleEndian(payload[5..],challenge.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[9..],challenge.Rva);BinaryPrimitives.WriteUInt32LittleEndian(payload[13..],challenge.Seed);
        return new(controller,false,PayloadBits,payload);
    }

    /// <summary>Exact decode of an RPC133 payload (method byte included).</summary>
    public static EdServerCodeChallenge ReadChallenge(ReadOnlySpan<byte> payload,int bits)
    {
        var (index,length,rva,last)=Words(payload,bits,ChallengeMethod);return new(index,length,rva,last);
    }

    /// <summary>Exact decode of an RPC134 payload (method byte included). Every field is a whole byte, so the aligned and the unaligned
    /// client streams carry the same 136 bits.</summary>
    public static EdServerCodeChallengeAnswer ReadAnswer(ReadOnlySpan<byte> payload,int bits)
    {
        var (index,length,rva,last)=Words(payload,bits,AnswerMethod);return new(index,length,rva,last);
    }

    public static EdServerCodeChallengeAnswer ReadAnswer(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if(message.Flag)throw new InvalidDataException("Invalid native RPC134 flag.");
        var payload=message.CopyPayload();
        try{return ReadAnswer(payload,message.PayloadBits);}
        finally{CryptographicOperations.ZeroMemory(payload.AsSpan());}
    }

    /// <summary>The answer rule: reflected CRC-32 (0xEDB88320) over <paramref name="code"/>, register initialised to
    /// <paramref name="seed"/>, no final inversion. With seed 0xFFFFFFFF, inverting the result gives the standard CRC-32.</summary>
    public static uint Crc(ReadOnlySpan<byte> code,uint seed)
    {
        var crc=seed;
        foreach(var value in code)
        {
            crc^=value;
            for(var bit=0;bit<8;bit++)crc=(crc&1)!=0?(crc>>1)^0xEDB8_8320u:crc>>1;
        }
        return crc;
    }

    private static (uint,uint,uint,uint) Words(ReadOnlySpan<byte> payload,int bits,byte method)
    {
        if(bits!=PayloadBits||payload.Length!=17||payload[0]!=method)throw new InvalidDataException("Invalid native code-challenge shape.");
        return(BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]),BinaryPrimitives.ReadUInt32LittleEndian(payload[5..]),
            BinaryPrimitives.ReadUInt32LittleEndian(payload[9..]),BinaryPrimitives.ReadUInt32LittleEndian(payload[13..]));
    }
}
