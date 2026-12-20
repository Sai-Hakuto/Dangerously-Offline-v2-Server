using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// The eight clear bytes in front of every datagram, one 64-bit little-endian number: the sender's run number in the low
/// 48 bits (never zero), one flag bit the game sets for compressed letters, and a 15-bit packet counter on top.
/// </summary>
public readonly record struct EdServerDatagramHeader
{
    public const ulong MaximumRunId = 0x0000FFFFFFFFFFFF;
    public const ushort MaximumCounter = 0x7FFF;
    public ulong SenderRunId { get; }
    public bool OpaqueFlag { get; }
    public ushort PacketCounter { get; }

    private const int RunBits = 48;
    private const int CounterShift = RunBits + 1;

    public EdServerDatagramHeader(ulong senderRunId, bool opaqueFlag, ushort packetCounter)
    {
        if (senderRunId is 0 or > MaximumRunId) throw new ArgumentOutOfRangeException(nameof(senderRunId));
        if (packetCounter > MaximumCounter) throw new ArgumentOutOfRangeException(nameof(packetCounter));
        SenderRunId = senderRunId;
        OpaqueFlag = opaqueFlag;
        PacketCounter = packetCounter;
    }

    public static EdServerDatagramHeader Read(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < EdServerDatagramCodec.HeaderBytes)
            throw new InvalidDataException("The native UDP header requires eight bytes.");
        var number = BinaryPrimitives.ReadUInt64LittleEndian(packet);
        var run = number & MaximumRunId;
        if (run == 0) throw new InvalidDataException("Native UDP packets cannot have a zero sender runId.");
        // Fifteen bits are left above the flag, so the counter is always in range here.
        return new EdServerDatagramHeader(run, (number >> RunBits & 1) != 0, (ushort)(number >> CounterShift));
    }

    public void Write(Span<byte> packet)
    {
        // Only default(EdServerDatagramHeader) can get here with a bad value; the constructor lets nothing else through.
        if (SenderRunId is 0 or > MaximumRunId || PacketCounter > MaximumCounter)
            throw new InvalidDataException("The native UDP header has an invalid runId or counter.");
        if (packet.Length < EdServerDatagramCodec.HeaderBytes)
            throw new ArgumentException("The header destination requires eight bytes.", nameof(packet));
        var number = SenderRunId | (OpaqueFlag ? 1UL << RunBits : 0UL) | (ulong)PacketCounter << CounterShift;
        BinaryPrimitives.WriteUInt64LittleEndian(packet, number);
    }
}

/// <summary>
/// Letter bytes to a datagram and back: clear header, then the 16-bit checksum and the letters under the "mode 3" cipher
/// (AES-256, output feedback, seeded with the packet counter). Stateless; safe to call from any number of threads.
/// </summary>
public static class EdServerDatagramCodec
{
    public const int MaximumDatagramBytes = 65507;
    public const int HeaderBytes = 8;
    public const int ChecksumBytes = 2;

    private const int KeyBytes = 32;
    private const int BlockBytes = 16;
    private const int ClearPrefixBytes = HeaderBytes + ChecksumBytes;
    private const uint ChecksumStart = 0x1337;
    private const uint ChecksumPolynomial = 0xEDB88320;

    /// <summary>Key stream is produced this many bytes at a time; an ordinary datagram needs one round.</summary>
    private const int StreamChunkBytes = 2048;

    private static readonly uint[] ChecksumTable = BuildChecksumTable();
    private static readonly byte[] ZeroChunk = new byte[StreamChunkBytes];

    public static byte[] EncodeMode3(EdServerDatagramHeader header, ReadOnlySpan<byte> letterBytes, ReadOnlySpan<byte> key)
    {
        RequireKey(key);
        if (letterBytes.Length > MaximumDatagramBytes - ClearPrefixBytes)
            throw new ArgumentOutOfRangeException(nameof(letterBytes));
        Span<byte> head = stackalloc byte[HeaderBytes];
        header.Write(head);

        var packet = new byte[ClearPrefixBytes + letterBytes.Length];
        try
        {
            head.CopyTo(packet);
            letterBytes.CopyTo(packet.AsSpan(ClearPrefixBytes));
            // The checksum field is still zero here, as the checksum wants it.
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(HeaderBytes), ComputeChecksum(packet));
            TransformMode3(packet.AsSpan(HeaderBytes), key, header.PacketCounter);
            return packet;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(packet);
            throw;
        }
    }

    public static EdServerDecodedDatagram DecodeMode3(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> key)
    {
        RequireKey(key);
        if (packet.Length is < ClearPrefixBytes or > MaximumDatagramBytes)
            throw new InvalidDataException("Native UDP datagram length is outside the supported bounds.");
        var header = EdServerDatagramHeader.Read(packet);

        var sealedBytes = packet.Length - HeaderBytes;
        var rented = ArrayPool<byte>.Shared.Rent(sealedBytes);
        var clear = rented.AsSpan(0, sealedBytes);
        try
        {
            packet[HeaderBytes..].CopyTo(clear);
            TransformMode3(clear, key, header.PacketCounter);
            var letters = clear[ChecksumBytes..];

            // Same bytes the sender summed: header, two zero bytes, letters. Fed in three pieces to avoid a second copy.
            ReadOnlySpan<byte> emptyField = [0, 0];
            var register = Advance(ChecksumStart, packet[..HeaderBytes]);
            register = Advance(register, emptyField);
            register = Advance(register, letters);
            if (BinaryPrimitives.ReadUInt16LittleEndian(clear) != (ushort)register)
                throw new InvalidDataException("Native UDP checksum verification failed.");
            return new EdServerDecodedDatagram(header, letters.ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Low 16 bits of a reflected CRC-32 register (polynomial 0xEDB88320) that starts at 0x1337 and is not inverted at the
    /// end. The caller passes the clear datagram with zeros in its checksum field.
    /// </summary>
    public static ushort ComputeChecksum(ReadOnlySpan<byte> clearPacketWithZeroChecksum) =>
        (ushort)Advance(ChecksumStart, clearPacketWithZeroChecksum);

    /// <summary>
    /// Exclusive-ors <paramref name="payload"/> with the mode-3 key stream, in place. The stream is AES-256 in output
    /// feedback: block one is the encryption of the seed, each later block the encryption of the one before. The same
    /// call undoes itself.
    /// </summary>
    public static void TransformMode3(Span<byte> payload, ReadOnlySpan<byte> key, ushort packetCounter)
    {
        RequireKey(key);
        if (packetCounter > EdServerDatagramHeader.MaximumCounter) throw new ArgumentOutOfRangeException(nameof(packetCounter));
        if (payload.Length > MaximumDatagramBytes - HeaderBytes) throw new ArgumentOutOfRangeException(nameof(payload));
        if (payload.IsEmpty) return;

        // Feeding zeros through cipher block chaining gives exactly the output-feedback stream: every output block is
        // the encryption of the previous output block, and the first one the encryption of the seed. That lets the
        // platform run a whole chunk of blocks in one call instead of one call per block.
        Span<byte> feedback = stackalloc byte[BlockBytes];
        Span<byte> stream = stackalloc byte[StreamChunkBytes];
        using var aes = Aes.Create();
        try
        {
            aes.SetKey(key);
            // Seed: the counter as a 32-bit little-endian number, four times.
            for (var at = 0; at < BlockBytes; at += sizeof(uint))
                BinaryPrimitives.WriteUInt32LittleEndian(feedback[at..], packetCounter);

            while (!payload.IsEmpty)
            {
                var take = Math.Min(payload.Length, StreamChunkBytes);
                var whole = (take + BlockBytes - 1) / BlockBytes * BlockBytes;
                var chunk = stream[..whole];
                aes.EncryptCbc(ZeroChunk.AsSpan(0, whole), feedback, chunk, PaddingMode.None);
                chunk[^BlockBytes..].CopyTo(feedback);
                Combine(payload[..take], chunk);
                payload = payload[take..];
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(stream);
            CryptographicOperations.ZeroMemory(feedback);
        }
    }

    private static void Combine(Span<byte> data, ReadOnlySpan<byte> stream)
    {
        var at = 0;
        if (Vector.IsHardwareAccelerated)
        {
            for (var width = Vector<byte>.Count; at <= data.Length - width; at += width)
                (new Vector<byte>(data[at..]) ^ new Vector<byte>(stream[at..])).CopyTo(data[at..]);
        }
        for (; at < data.Length; at++) data[at] ^= stream[at];
    }

    private static uint Advance(uint register, ReadOnlySpan<byte> bytes)
    {
        var table = ChecksumTable;
        foreach (var value in bytes) register = table[(byte)(register ^ value)] ^ register >> 8;
        return register;
    }

    private static uint[] BuildChecksumTable()
    {
        var table = new uint[256];
        for (var index = 0u; index < 256; index++)
        {
            var entry = index;
            for (var round = 0; round < 8; round++)
                entry = (entry & 1) != 0 ? entry >> 1 ^ ChecksumPolynomial : entry >> 1;
            table[index] = entry;
        }
        return table;
    }

    private static void RequireKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyBytes)
            throw new ArgumentException("Native UDP mode 3 requires exactly 32 key bytes.", nameof(key));
    }
}

/// <summary>
/// A datagram that passed the checksum: its header and its letter bytes, still unparsed. Owns the letter bytes and wipes
/// them when disposed.
/// </summary>
public sealed class EdServerDecodedDatagram : IDisposable
{
    private byte[]? _letters;

    internal EdServerDecodedDatagram(EdServerDatagramHeader header, byte[] letters)
    {
        Header = header;
        _letters = letters;
    }

    public EdServerDatagramHeader Header { get; }

    public ReadOnlyMemory<byte> OpaqueLetterBytes =>
        Volatile.Read(ref _letters) ?? throw new ObjectDisposedException(nameof(EdServerDecodedDatagram));

    public void Dispose()
    {
        // Whoever swaps the array out is the one that wipes it; a second or concurrent call finds null.
        var letters = Interlocked.Exchange(ref _letters, null);
        if (letters is not null) CryptographicOperations.ZeroMemory(letters);
    }

    public override string ToString() =>
        Volatile.Read(ref _letters) is { } letters
            ? $"Native UDP: {letters.Length} opaque letter bytes; handshake unverified"
            : "Native UDP: disposed";
}
