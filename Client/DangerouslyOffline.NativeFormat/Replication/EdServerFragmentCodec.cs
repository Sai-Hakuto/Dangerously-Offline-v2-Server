using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>Owned immutable fragment body. Payload is canonical LSB-first bits, excluding its length prefix.</summary>
public sealed class EdServerFragment : IDisposable
{
    private readonly byte[] payload;
    private readonly byte[] digest;
    private int disposed;
    public byte Part { get; }
    public bool Last { get; }
    public bool Compressed { get; }
    public int PayloadBits { get; }
    public ushort Checksum { get; }
    public ushort MessageSequence { get; }
    public ulong? ForwardTarget { get; }

    public EdServerFragment(byte part, bool last, bool compressed, int payloadBits, ushort checksum,
        ushort messageSequence, ulong? forwardTarget, ReadOnlySpan<byte> payload)
    {
        if (payloadBits is < 1 or > EdServerFragmentCodec.MaximumMessageBytes * 8 || payload.Length != (payloadBits + 7) / 8
            || payloadBits % 8 != 0 && (payload[^1] >> (payloadBits % 8)) != 0
            || forwardTarget is 0 or > 0xFFFF_FFFF_FFFFUL)
            throw new ArgumentException("Invalid bounded canonical fragment.");
        Part = part; Last = last; Compressed = compressed; PayloadBits = payloadBits;
        Checksum = checksum; MessageSequence = messageSequence; ForwardTarget = forwardTarget;
        this.payload = payload.ToArray();
        Span<byte> header = stackalloc byte[19]; header.Clear();
        header[0] = 1; header[1] = part;
        header[2] = (byte)((last ? 1 : 0) | (compressed ? 2 : 0) | (forwardTarget.HasValue ? 4 : 0));
        BinaryPrimitives.WriteInt32LittleEndian(header[3..], payloadBits);
        BinaryPrimitives.WriteUInt16LittleEndian(header[7..], checksum);
        BinaryPrimitives.WriteUInt16LittleEndian(header[9..], messageSequence);
        BinaryPrimitives.WriteUInt64LittleEndian(header[11..], forwardTarget.GetValueOrDefault());
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header); hash.AppendData(this.payload); digest = hash.GetHashAndReset(); header.Clear();
    }
    public byte[] CopyPayload() { ThrowIfDisposed(); return payload.ToArray(); }
    public byte[] CopyIdentityDigest() { ThrowIfDisposed(); return digest.ToArray(); }
    /// <summary>An independent copy (own payload and digest buffers); the immutable fields are not validated or hashed again.</summary>
    public EdServerFragment Clone()
    { ThrowIfDisposed(); return new(this); }
    private EdServerFragment(EdServerFragment source)
    {
        Part = source.Part; Last = source.Last; Compressed = source.Compressed; PayloadBits = source.PayloadBits;
        Checksum = source.Checksum; MessageSequence = source.MessageSequence; ForwardTarget = source.ForwardTarget;
        payload = source.payload.ToArray(); digest = source.digest.ToArray();
    }
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        { CryptographicOperations.ZeroMemory(payload); CryptographicOperations.ZeroMemory(digest); }
    }
}

/// <summary>
/// Current334925 fragment letters3/4: reader4C397B0, writer4C2BEA0, reassembler4C3BF60.
/// Raw DEFLATE is a whole-message transform. Caps and identical-duplicate acceptance
/// are explicit private policies, not recovered native timeouts or quotas.
/// </summary>
public static class EdServerFragmentCodec
{
    /// <summary>
    /// Letter budget of one incoming fragment part: the 1360-byte datagram of the MTU this server probes for and requires
    /// (LocalReplicationSession), which one fragment letter can never exceed.
    /// </summary>
    public const int IncomingPartBudgetBytes = 1360;
    /// <summary>
    /// Bound of one incoming (client-to-server) message, on the wire and after DEFLATE: what the wire format can carry,
    /// <see cref="MaximumParts"/> parts (an 8-bit part index) of one <see cref="IncomingPartBudgetBytes"/> letter each (348,160 bytes).
    /// EVIDENCE: the client's RPC138 scenario report reaches 241,448 bits (30,181 bytes) in the official captures. Live failures:
    /// v58 2026-11-03 10:38:00 (16 KiB bound) and TEST 2026-11-18 20:29:42.999 (32,832-byte bound, a message above it right after a
    /// Generate_Encounters opener near a surface settlement): each time the group was refused as fragment-message-bound, every later
    /// group was receive-window-required and the client left the game 93-95 s later. A message above this bound is now dropped by the
    /// session's inbox (LocalFragmentInbox) instead of refusing its reliable group.
    /// </summary>
    public const int MaximumIncomingMessageBytes = MaximumParts * IncomingPartBudgetBytes;
    /// <summary>Reassembly bound (<see cref="Reassemble"/>, one fragment's payload): <see cref="MaximumIncomingMessageBytes"/>.</summary>
    public const int MaximumMessageBytes = MaximumIncomingMessageBytes;
    /// <summary>
    /// Bound of one outgoing (server-to-client) original letter: a <see cref="EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits"/> reply with its
    /// letter type and call header. Incoming reassembly has its own bound (<see cref="MaximumIncomingMessageBytes"/>). The wire limit is
    /// <see cref="MaximumParts"/> parts (an 8-bit part index) of one letter budget each; DEFLATE usually shrinks such a reply well below it.
    /// </summary>
    public const int MaximumOutgoingMessageBytes = EdServerCallEnvelopeCodec.MaximumEnvelopePayloadBits / 8 + 64;
    public const int MaximumParts = 256;
    private const int MaximumInputParts = 512;
    private const string BoundErrorKey = "EdServerFragmentCodec.bound";

    /// <summary>
    /// True for a <see cref="Reassemble"/> refusal of a well-formed message whose size exceeds a private bound (assembled wire bits or
    /// inflated bytes). Deterministic: retransmitting the same parts cannot cure it, so a receiver drops the message instead of refusing the
    /// reliable group that carries it. Corruption (checksum, DEFLATE grammar, conflicting duplicates) is not a bound error.
    /// </summary>
    public static bool IsBoundError(Exception error) => error is InvalidDataException && error.Data.Contains(BoundErrorKey);
    private static InvalidDataException BoundError(string message)
    { var error = new InvalidDataException(message); error.Data[BoundErrorKey] = true; return error; }

    /// <summary>Read after the enclosing letter type; does not consume outer alignment or trailing letters.</summary>
    public static EdServerFragment ReadBody(ReadOnlySpan<byte> bytes, ref int bitOffset)
    {
        var p = bitOffset;
        var part = (byte)Read(bytes, ref p, 8);
        var last = Read(bytes, ref p, 1) != 0;
        var compressed = Read(bytes, ref p, 1) != 0;
        var exponent = (int)Read(bytes, ref p, 5);
        var length = (1UL << exponent) + Read(bytes, ref p, exponent) - 1;
        if (length is 0 or > MaximumMessageBytes * 8UL)
            throw new InvalidDataException("Fragment payload exceeds the private bit bound.");
        Require(bytes, p, checked((int)length));
        var payload = new byte[((int)length + 7) / 8];
        try
        {
            for (var i = 0; i < (int)length; i++)
                payload[i / 8] |= (byte)(Read(bytes, ref p, 1) << (i % 8));
            var checksum = (ushort)Read(bytes, ref p, 16);
            var sequence = (ushort)Read(bytes, ref p, 16);
            ulong? forward = Read(bytes, ref p, 1) != 0 ? Read(bytes, ref p, 48) : null;
            if (forward == 0) throw new InvalidDataException("Forwarded fragment has a zero target.");
            var result = new EdServerFragment(part, last, compressed, (int)length, checksum, sequence, forward, payload);
            bitOffset = p;
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(payload.AsSpan()); }
    }

    /// <summary>
    /// Encode type3 plus body, without a SEQ wrapper. Original input includes the
    /// serialized letter type and any final zero byte padding. Compression is used
    /// only when shorter; this local choice also bounds compressed assembly storage.
    /// Returned arrays belong to the caller and are zero padded to a byte boundary.
    /// </summary>
    public static IReadOnlyList<byte[]> EncodeReliable(ReadOnlySpan<byte> serializedLetter,
        ushort messageSequence, int maximumEncodedLetterBytes, int typeBits = 16, bool compress = true)
    {
        if (serializedLetter.Length is < 1 or > MaximumOutgoingMessageBytes)
            throw new ArgumentException("Original letter exceeds the private size bound.", nameof(serializedLetter));
        if (typeBits is < 2 or > 16 || maximumEncodedLetterBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumEncodedLetterBytes));
        var checksum = ComputeChecksum(serializedLetter);
        var wire = serializedLetter.ToArray(); var compressed = false;
        var result = new List<byte[]>();
        try
        {
            if (compress)
            {
                using var output = new MemoryStream();
                using (var deflater = new DeflateStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
                    deflater.Write(serializedLetter);
                var candidate = output.ToArray();
                if (output.TryGetBuffer(out var temporary)) CryptographicOperations.ZeroMemory(temporary.AsSpan());
                if (candidate.Length < wire.Length)
                { CryptographicOperations.ZeroMemory(wire); wire = candidate; compressed = true; }
                else CryptographicOperations.ZeroMemory(candidate);
            }
            var low = 1; var high = Math.Min(wire.Length, maximumEncodedLetterBytes); var chunk = 0;
            while (low <= high)
            {
                var middle = low + (high - low) / 2;
                if (EncodedBytes(middle, typeBits) <= maximumEncodedLetterBytes) { chunk = middle; low = middle + 1; }
                else high = middle - 1;
            }
            if (chunk == 0 || (wire.Length + chunk - 1) / chunk > MaximumParts)
                throw new InvalidDataException("Fragment budget cannot encode this message within256 parts.");
            for (var offset = 0; offset < wire.Length; offset += chunk)
            {
                var size = Math.Min(chunk, wire.Length - offset); var n = size * 8;
                var bytes = new byte[EncodedBytes(size, typeBits)]; var p = 0;
                Write(bytes, ref p, 3, typeBits);
                Write(bytes, ref p, (byte)result.Count, 8);
                Write(bytes, ref p, offset + size == wire.Length ? 1UL : 0, 1);
                Write(bytes, ref p, compressed ? 1UL : 0, 1);
                var exponent = BitOperations.Log2((uint)n + 1);
                Write(bytes, ref p, (uint)exponent, 5);
                Write(bytes, ref p, (uint)n + 1 - (1U << exponent), exponent);
                foreach (var value in wire.AsSpan(offset, size)) Write(bytes, ref p, value, 8);
                Write(bytes, ref p, checksum, 16); Write(bytes, ref p, messageSequence, 16);
                Write(bytes, ref p, 0, 1); // no forwarding target
                result.Add(bytes);
            }
            return result.AsReadOnly();
        }
        catch { foreach (var bytes in result) CryptographicOperations.ZeroMemory(bytes); throw; }
        finally { CryptographicOperations.ZeroMemory(wire); }
    }
    private static int EncodedBytes(int bytes, int typeBits) =>
        (typeBits + 48 + BitOperations.Log2((uint)(bytes * 8) + 1) + bytes * 8 + 7) / 8;

    /// <summary>Accept out-of-order input and identical duplicates. Does not dispose inputs.</summary>
    public static byte[] Reassemble(IReadOnlyList<EdServerFragment> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count is < 1 or > MaximumInputParts) throw new InvalidDataException("Invalid fragment collection bound.");
        var ordered = new EdServerFragment?[MaximumParts];
        var digests = new byte[MaximumParts][]; var payloads = new byte[MaximumParts][];
        byte[]? joined = null, result = null; var returned = false;
        try
        {
            var first = parts[0] ?? throw new InvalidDataException("Null fragment.");
            var last = -1; var maximum = -1; var totalBits = 0;
            foreach (var part in parts)
            {
                if (part is null || part.Checksum != first.Checksum || part.MessageSequence != first.MessageSequence
                    || part.Compressed != first.Compressed || part.ForwardTarget != first.ForwardTarget)
                    throw new InvalidDataException("Fragment group identity differs.");
                if (part.ForwardTarget.HasValue) throw new InvalidDataException("Forwarded fragments are outside the local reassembly policy.");
                var digest = part.CopyIdentityDigest(); var index = part.Part;
                if (ordered[index] is not null)
                {
                    try { if (!CryptographicOperations.FixedTimeEquals(digests[index], digest)) throw new InvalidDataException("Conflicting duplicate fragment."); }
                    finally { CryptographicOperations.ZeroMemory(digest); }
                    continue;
                }
                ordered[index] = part; digests[index] = digest; payloads[index] = part.CopyPayload();
                totalBits = checked(totalBits + part.PayloadBits);
                if (totalBits > MaximumMessageBytes * 8) throw BoundError("Assembled input exceeds the private bound.");
                maximum = Math.Max(maximum, index);
                if (part.Last) { if (last >= 0 && last != index) throw new InvalidDataException("Multiple final fragments."); last = index; }
            }
            if (last < 0 || maximum != last) throw new InvalidDataException("Incomplete or overlong fragment group.");
            joined = new byte[(totalBits + 7) / 8]; var at = 0;
            for (var i = 0; i <= last; i++)
            {
                var part = ordered[i] ?? throw new InvalidDataException("Missing fragment index.");
                for (var bit = 0; bit < part.PayloadBits; bit++, at++)
                    joined[at / 8] |= (byte)(((payloads[i][bit / 8] >> (bit % 8)) & 1) << (at % 8));
            }
            if (first.Compressed && totalBits % 8 != 0)
                throw new InvalidDataException("Native compressed fragments contain a byte stream.");
            result = first.Compressed ? Inflate(joined) : joined;
            if (ComputeChecksum(result) != first.Checksum) throw new InvalidDataException("Fragment checksum mismatch.");
            returned = true; return result;
        }
        finally
        {
            foreach (var bytes in payloads) if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            foreach (var bytes in digests) if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            if (joined is not null && (!returned || !ReferenceEquals(joined, result))) CryptographicOperations.ZeroMemory(joined);
            if (!returned && result is not null && !ReferenceEquals(joined, result)) CryptographicOperations.ZeroMemory(result);
        }
    }

    /// <summary>
    /// The checksum of a whole letter before it was cut into parts. It follows the same rule as the checksum of a datagram
    /// (docs/contracts/protocol/EdServerDatagramCodec.md), so the one implementation of that rule serves both.
    /// </summary>
    public static ushort ComputeChecksum(ReadOnlySpan<byte> bytes) => EdServerDatagramCodec.ComputeChecksum(bytes);
    private static byte[] Inflate(byte[] input)
    {
        using var source = new ExactDeflateInput(input);
        using var inflater = new DeflateStream(source, CompressionMode.Decompress);
        var output = new byte[MaximumMessageBytes + 1]; var count = 0;
        try
        {
            while (true)
            {
                var n = inflater.Read(output.AsSpan(count));
                if (n == 0) break;
                count += n;
                if (count > MaximumMessageBytes) throw BoundError("Inflated fragment message exceeds the private bound.");
            }
            if (count == 0 || source.Consumed != input.Length) throw new InvalidDataException("Empty or trailing raw-DEFLATE message.");
            return output.AsSpan(0, count).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(output); }
    }
    // No native zlib call or reflection. A one-byte source prevents inflater
    // read-ahead from hiding trailing bytes; throwing at EOF distinguishes an
    // unfinished stream from a decoder that actually reached its final block.
    private sealed class ExactDeflateInput(byte[] bytes) : Stream
    {
        private int position;
        internal int Consumed => position;
        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            if (position == bytes.Length) throw new InvalidDataException("Truncated raw-DEFLATE message.");
            buffer[0] = bytes[position++]; return 1;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private static void Require(ReadOnlySpan<byte> bytes, int p, int count)
    { if (p < 0 || count < 0 || (long)p + count > (long)bytes.Length * 8) throw new InvalidDataException("Truncated fragment field."); }
    private static ulong Read(ReadOnlySpan<byte> source, ref int position, int width)
    {
        Require(source, position, width);
        var result = 0UL;
        for (var i = 0; i < width; i++, position++)
            if ((source[position >> 3] & (1 << (position & 7))) != 0) result |= 1UL << i;
        return result;
    }
    private static void Write(Span<byte> target, ref int position, ulong value, int width)
    {
        for (var i = 0; i < width; i++, position++)
            if ((value & (1UL << i)) != 0) target[position >> 3] |= (byte)(1 << (position & 7));
    }
}
