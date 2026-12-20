namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>The numbers of the built-in letters (registry of build 332841).</summary>
public enum EdServerBuiltInLetter : byte
{
    Sync = 0,
    Ack = 1,
    Sequence = 2,
    ReliableFragment = 3,
    UnreliableFragment = 4,
    Route = 5,
    MtuTest = 6,
    MtuReply = 7,
    IdAllocationRequest = 10,
    IdAllocated = 11
}

/// <summary>Letters 6 and 7, the datagram size probe and its answer. Contract: docs/contracts/protocol/EdServerMtuMessageCodec.md.</summary>
public static class EdServerMtuMessageCodec
{
    public static EdServerMtuTest ReadTest(ReadOnlySpan<byte> packedData, ref int bitOffset)
    {
        var at = bitOffset;
        NeedRoom(packedData.Length, at, SizeBits + CountBits);
        var mtu = (ushort)NativeBitRow.Take(packedData, ref at, SizeBits);
        var count = (int)NativeBitRow.Take(packedData, ref at, CountBits);
        // Every padding byte has to be there before the copy is made.
        NeedRoom(packedData.Length, at, 8 * count);
        var padding = new byte[count];
        NativeBitRow.TakeRun(packedData, ref at, padding, 8 * count);
        bitOffset = at;
        return new EdServerMtuTest(mtu, padding);
    }

    public static ushort ReadReply(ReadOnlySpan<byte> packedData, ref int bitOffset)
    {
        NeedRoom(packedData.Length, bitOffset, SizeBits);
        return (ushort)NativeBitRow.Take(packedData, ref bitOffset, SizeBits);
    }

    public static void WriteTest(Span<byte> packedData, ref int bitOffset, ushort mtu, ReadOnlySpan<byte> padding)
    {
        if (padding.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(padding));
        NeedRoom(packedData.Length, bitOffset, SizeBits + CountBits + 8 * padding.Length);
        NativeBitRow.Put(packedData, ref bitOffset, mtu, SizeBits);
        NativeBitRow.Put(packedData, ref bitOffset, (ulong)padding.Length, CountBits);
        NativeBitRow.PutRun(packedData, ref bitOffset, padding, 8 * padding.Length);
    }

    public static void WriteReply(Span<byte> packedData, ref int bitOffset, ushort mtu)
    {
        NeedRoom(packedData.Length, bitOffset, SizeBits);
        NativeBitRow.Put(packedData, ref bitOffset, mtu, SizeBits);
    }

    private const int SizeBits = 16, CountBits = 16;

    private static void NeedRoom(int byteLength, int at, int bits)
    {
        if (!NativeBitRow.Holds(byteLength, at, bits))
            throw new InvalidDataException("The packed MTU message is truncated or its bit offset is invalid.");
    }
}

/// <summary>A received size probe: the size under test and a copy of its padding.</summary>
public sealed class EdServerMtuTest
{
    internal EdServerMtuTest(ushort mtu, byte[] padding)
    {
        Mtu = mtu;
        Padding = padding;
    }

    public ushort Mtu { get; }
    public ReadOnlyMemory<byte> Padding { get; }
}
