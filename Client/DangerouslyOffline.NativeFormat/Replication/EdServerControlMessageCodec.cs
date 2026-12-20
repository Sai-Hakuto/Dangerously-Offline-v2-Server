namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>The fields of a SYNC letter as numbers. Contract: docs/contracts/protocol/EdServerControlMessageCodec.md.</summary>
public sealed record EdServerSyncMessage(
    ushort Protocol, ushort Sequence, ushort Acknowledgement, byte LetterTypeBits,
    uint ClockBits, bool LengthDelimited, byte AlignmentMode, ushort CompressionVersion,
    ReadOnlyMemory<byte> NameBytes, uint ObservedAddress, ushort ObservedPort,
    ReadOnlyMemory<byte> EncryptedKeyBytes, bool DiscoveryFlag, bool IsClient,
    uint BuildRevision, uint BaseRevision)
{
    // Name, key, address and clock stay out of logs.
    public override string ToString() => $"Native SYNC protocol={Protocol} typeBits={LetterTypeBits}; private fields omitted";
}

public readonly record struct EdServerAckMessage(ushort Sequence, ushort SelectiveMask, byte Allowance);

/// <summary>
/// The transport's own letters (SYNC, ACK, SEQ, identifier grant) and the letter type field.
/// Contract: docs/contracts/protocol/EdServerControlMessageCodec.md.
/// </summary>
public static class EdServerControlMessageCodec
{
    public const int InitialLetterTypeBits = 16;
    public const int MaximumNameBytes = 31; // all a five-bit length field can say
    public const int MaximumEncryptedKeyBytes = 4096;

    public static EdServerSyncMessage ReadSyncLetter(ReadOnlySpan<byte> bytes, ref int bitOffset, ushort expectedProtocol)
    {
        var at = bitOffset;
        if (Field(bytes, ref at, 16) != 0) throw new InvalidDataException("Expected a zero SYNC type/preamble.");
        var protocol = (ushort)Field(bytes, ref at, 16);
        if (protocol != expectedProtocol) throw new InvalidDataException("The native SYNC protocol version does not match.");
        var sequence = (ushort)Field(bytes, ref at, 16);
        var acknowledgement = (ushort)Field(bytes, ref at, 16);
        var typeBits = (byte)(Field(bytes, ref at, TypeWidthBits) + 1);
        var clock = (uint)Field(bytes, ref at, 32);
        var delimited = Field(bytes, ref at, 1) != 0;
        var alignment = (byte)Field(bytes, ref at, 8);
        var compression = (ushort)Field(bytes, ref at, 16);
        var nameLength = (int)Field(bytes, ref at, NameLengthBits);
        var name = Run(bytes, ref at, nameLength);
        var address = (uint)Field(bytes, ref at, 32);
        var port = (ushort)Field(bytes, ref at, 16);
        // Both parts of the key length are read before it is judged; it can name up to 2^32 - 2 bytes.
        var exponent = (int)Field(bytes, ref at, KeyExponentBits);
        var keyLength = (1UL << exponent) + Field(bytes, ref at, exponent) - 1;
        if (keyLength > MaximumEncryptedKeyBytes) throw new InvalidDataException("The native SYNC key vector exceeds the supported bound.");
        var key = Run(bytes, ref at, (int)keyLength);
        var discovery = Field(bytes, ref at, 1) != 0;
        var isClient = Field(bytes, ref at, 1) != 0;
        var build = (uint)Field(bytes, ref at, 32);
        var baseRevision = (uint)Field(bytes, ref at, 32);
        bitOffset = at;
        return new EdServerSyncMessage(protocol, sequence, acknowledgement, typeBits, clock, delimited, alignment, compression,
            name, address, port, key, discovery, isClient, build, baseRevision);
    }

    public static byte[] EncodeSyncLetter(EdServerSyncMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var name = message.NameBytes.Span;
        var key = message.EncryptedKeyBytes.Span;
        if (!IsTypeWidth(message.LetterTypeBits, 1) || name.Length > MaximumNameBytes || key.Length > MaximumEncryptedKeyBytes)
            throw new ArgumentOutOfRangeException(nameof(message));
        var bits = FixedSyncBits + 8 * name.Length + NativeBitRow.CompactExponent((uint)key.Length) + 8 * key.Length;
        var letter = new byte[NativeBitRow.ByteCount(bits)];
        var at = 0;
        NativeBitRow.Put(letter, ref at, 0, 16);
        NativeBitRow.Put(letter, ref at, message.Protocol, 16);
        NativeBitRow.Put(letter, ref at, message.Sequence, 16);
        NativeBitRow.Put(letter, ref at, message.Acknowledgement, 16);
        NativeBitRow.Put(letter, ref at, (ulong)(message.LetterTypeBits - 1), TypeWidthBits);
        NativeBitRow.Put(letter, ref at, message.ClockBits, 32);
        NativeBitRow.Put(letter, ref at, Bit(message.LengthDelimited), 1);
        NativeBitRow.Put(letter, ref at, message.AlignmentMode, 8);
        NativeBitRow.Put(letter, ref at, message.CompressionVersion, 16);
        NativeBitRow.Put(letter, ref at, (ulong)name.Length, NameLengthBits);
        NativeBitRow.PutRun(letter, ref at, name, 8 * name.Length);
        NativeBitRow.Put(letter, ref at, message.ObservedAddress, 32);
        NativeBitRow.Put(letter, ref at, message.ObservedPort, 16);
        NativeBitRow.PutCompact(letter, ref at, (uint)key.Length, KeyExponentBits);
        NativeBitRow.PutRun(letter, ref at, key, 8 * key.Length);
        NativeBitRow.Put(letter, ref at, Bit(message.DiscoveryFlag), 1);
        NativeBitRow.Put(letter, ref at, Bit(message.IsClient), 1);
        NativeBitRow.Put(letter, ref at, message.BuildRevision, 32);
        NativeBitRow.Put(letter, ref at, message.BaseRevision, 32);
        return letter;
    }

    public static EdServerAckMessage ReadAckBody(ReadOnlySpan<byte> bytes, ref int bitOffset)
    {
        var at = bitOffset;
        var sequence = (ushort)Field(bytes, ref at, 16);
        var mask = (ushort)Field(bytes, ref at, MaskBits);
        var allowance = (byte)Field(bytes, ref at, AllowanceBits);
        // The whole body has to be there before the sequence is judged.
        if (sequence == 0) throw new InvalidDataException("Native ACK sequence cannot be zero.");
        bitOffset = at;
        return new EdServerAckMessage(sequence, mask, allowance);
    }

    public static ushort ReadSequenceBody(ReadOnlySpan<byte> bytes, ref int bitOffset)
    {
        var at = bitOffset;
        var sequence = (ushort)Field(bytes, ref at, 16);
        if (sequence == 0) throw new InvalidDataException("Native SEQ sequence cannot be zero.");
        bitOffset = at;
        return sequence;
    }

    /// <summary>The base of a granted identifier block; every value is carried.</summary>
    public static ulong ReadAllocatedIdBody(ReadOnlySpan<byte> bytes, ref int bitOffset)
    {
        var at = bitOffset;
        var allocatedBase = Field(bytes, ref at, 64);
        bitOffset = at;
        return allocatedBase;
    }

    public static byte[] EncodeAllocatedIdLetter(ulong allocatedBase, int letterTypeBits)
    {
        if (!IsTypeWidth(letterTypeBits, GrantTypeMinimumBits)) throw new ArgumentOutOfRangeException(nameof(letterTypeBits));
        var letter = new byte[NativeBitRow.ByteCount(letterTypeBits + 64)];
        var at = 0;
        PutGrant(letter, ref at, allocatedBase, letterTypeBits);
        return letter;
    }

    public static byte[] EncodeAckLetter(EdServerAckMessage message, int letterTypeBits)
    {
        if (!CanBeWritten(message)) throw new ArgumentOutOfRangeException(nameof(message));
        if (!IsTypeWidth(letterTypeBits, 1)) throw new ArgumentOutOfRangeException(nameof(letterTypeBits));
        var letter = new byte[NativeBitRow.ByteCount(letterTypeBits + AckBodyBits)];
        var at = 0;
        PutAck(letter, ref at, message, letterTypeBits);
        return letter;
    }

    public static void WriteLetterType(Span<byte> bytes, ref int bitOffset, byte type, int letterTypeBits)
    {
        if (!IsTypeWidth(letterTypeBits, 1) || type >> letterTypeBits != 0) throw new ArgumentOutOfRangeException(nameof(letterTypeBits));
        NeedRoom(bytes.Length, bitOffset, letterTypeBits);
        NativeBitRow.Put(bytes, ref bitOffset, type, letterTypeBits);
    }

    public static void WriteSequenceLetter(Span<byte> bytes, ref int bitOffset, ushort sequence, int letterTypeBits)
    {
        if (sequence == 0 || !IsTypeWidth(letterTypeBits, 2)) throw new ArgumentOutOfRangeException(nameof(sequence));
        NeedRoom(bytes.Length, bitOffset, letterTypeBits + 16);
        NativeBitRow.Put(bytes, ref bitOffset, SequenceLetterType, letterTypeBits);
        NativeBitRow.Put(bytes, ref bitOffset, sequence, 16);
    }

    public static void WriteAckLetter(Span<byte> bytes, ref int bitOffset, EdServerAckMessage message, int letterTypeBits)
    {
        if (!CanBeWritten(message) || !IsTypeWidth(letterTypeBits, 1)) throw new ArgumentOutOfRangeException(nameof(message));
        NeedRoom(bytes.Length, bitOffset, letterTypeBits + AckBodyBits);
        PutAck(bytes, ref bitOffset, message, letterTypeBits);
    }

    public static void WriteAllocatedIdLetter(Span<byte> bytes, ref int bitOffset, ulong allocatedBase, int letterTypeBits)
    {
        if (!IsTypeWidth(letterTypeBits, GrantTypeMinimumBits)) throw new ArgumentOutOfRangeException(nameof(letterTypeBits));
        NeedRoom(bytes.Length, bitOffset, letterTypeBits + 64);
        PutGrant(bytes, ref bitOffset, allocatedBase, letterTypeBits);
    }

    public static bool IsZeroPadding(ReadOnlySpan<byte> bytes, int bitOffset)
    {
        NeedRoom(bytes.Length, bitOffset, 0);
        // A started byte: only its bits from the offset upwards count.
        if ((bitOffset & 7) != 0 && bytes[bitOffset >> 3] >> (bitOffset & 7) != 0) return false;
        return bytes[((bitOffset + 7) >> 3)..].IndexOfAnyExcept((byte)0) < 0;
    }

    public static byte ReadLetterType(ReadOnlySpan<byte> bytes, ref int bitOffset, int letterTypeBits)
    {
        if (!IsTypeWidth(letterTypeBits, 1)) throw new ArgumentOutOfRangeException(nameof(letterTypeBits));
        var type = Field(bytes, ref bitOffset, letterTypeBits);
        // Known behaviour, kept: the offset is already behind the field when the value is refused.
        if (type > byte.MaxValue) throw new InvalidDataException("The letter type is outside the verified native registry range.");
        return (byte)type;
    }

    private const int TypeWidthBits = 4, NameLengthBits = 5, KeyExponentBits = 5;
    private const int MaskBits = 10, AllowanceBits = 6, AckBodyBits = 16 + MaskBits + AllowanceBits;
    // Every fixed field of a SYNC letter, with the five exponent bits of the key length.
    private const int FixedSyncBits = 249;
    // Type 11 does not fit in fewer than four bits.
    private const int GrantTypeMinimumBits = 4;
    private const ulong AckLetterType = 1, SequenceLetterType = 2, GrantLetterType = 11;

    private static ulong Bit(bool value) => value ? 1UL : 0UL;

    private static bool IsTypeWidth(int width, int least) => width >= least && width <= InitialLetterTypeBits;

    private static bool CanBeWritten(EdServerAckMessage message)
        => message.Sequence != 0 && message.SelectiveMask < 1 << MaskBits && message.Allowance < 1 << AllowanceBits;

    private static void NeedRoom(int byteLength, int at, long bits)
    {
        if (!NativeBitRow.Holds(byteLength, at, bits))
            throw new InvalidDataException("Native control letter is truncated or has an invalid offset.");
    }

    private static ulong Field(ReadOnlySpan<byte> bytes, ref int at, int width)
    {
        NeedRoom(bytes.Length, at, width);
        return NativeBitRow.Take(bytes, ref at, width);
    }

    // A run of whole bytes as an array of its own; all of it has to be there before the array is made.
    private static byte[] Run(ReadOnlySpan<byte> bytes, ref int at, int count)
    {
        NeedRoom(bytes.Length, at, 8L * count);
        var run = new byte[count];
        NativeBitRow.TakeRun(bytes, ref at, run, 8 * count);
        return run;
    }

    private static void PutAck(Span<byte> row, ref int at, EdServerAckMessage message, int letterTypeBits)
    {
        NativeBitRow.Put(row, ref at, AckLetterType, letterTypeBits);
        NativeBitRow.Put(row, ref at, message.Sequence, 16);
        NativeBitRow.Put(row, ref at, message.SelectiveMask, MaskBits);
        NativeBitRow.Put(row, ref at, message.Allowance, AllowanceBits);
    }

    private static void PutGrant(Span<byte> row, ref int at, ulong allocatedBase, int letterTypeBits)
    {
        NativeBitRow.Put(row, ref at, GrantLetterType, letterTypeBits);
        NativeBitRow.Put(row, ref at, allocatedBase, 64);
    }
}
