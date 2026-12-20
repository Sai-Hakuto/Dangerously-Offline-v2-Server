using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// The memory of one archive of one object: the secondary archive of the server-admin controller. It takes the
/// state letters of that archive one by one, applies each to the state it builds on and keeps the last 32 results,
/// so that a later letter can be a change of one of them. In the game executable the reader of such a payload is
/// at 0x6339D0 and the index width is derived at 0x63B600. No lock: the owner serialises access.
/// Contract: docs/contracts/protocol/EdServerAdminSecondaryArchive.md.
/// </summary>
public sealed class EdServerAdminSecondaryArchive : IDisposable
{
    public const int FixedBits = 448, StringCount = 6, IndexBits = 9, MaximumStates = 32;

    private const int FixedBytes = FixedBits / 8;
    private const int EveryText = (1 << StringCount) - 1;
    private const int SequenceBits = 10, SizeBits = 32, MaximumTextBytes = 1024;

    private readonly ulong reference;
    private readonly ushort version;
    // What a full state starts from. Without given bytes it is zeros and a full state has to bring every bit.
    private readonly byte[] defaultFixed;
    private readonly bool defaultsVerified;
    private readonly int textsEmptyByDefault;
    private readonly Dictionary<ushort, Kept> kept = [];
    // Sequences in the order their states were stored, oldest first.
    private readonly Queue<ushort> storedOrder = new();
    private bool disposed;

    public int StateCount => kept.Count;

    public ushort LatestSequence { get; private set; }

    public EdServerAdminSecondaryArchive(ulong reference, ushort version, ReadOnlySpan<byte> verifiedFixedDefaults = default, byte verifiedEmptyStringMask = 63)
    {
        var defaultsFit = verifiedFixedDefaults.Length is 0 or FixedBytes;
        if (reference == 0 || reference > NativeBitRow.WidestReference || !defaultsFit || verifiedEmptyStringMask > EveryText)
            throw new ArgumentOutOfRangeException(nameof(reference));
        this.reference = reference;
        this.version = version;
        defaultsVerified = !verifiedFixedDefaults.IsEmpty;
        defaultFixed = new byte[FixedBytes];
        verifiedFixedDefaults.CopyTo(defaultFixed);
        textsEmptyByDefault = verifiedEmptyStringMask;
    }

    private EdServerAdminSecondaryArchive(EdServerAdminSecondaryArchive origin)
    {
        reference = origin.reference;
        version = origin.version;
        defaultsVerified = origin.defaultsVerified;
        defaultFixed = origin.defaultFixed.AsSpan().ToArray();
        textsEmptyByDefault = origin.textsEmptyByDefault;
        LatestSequence = origin.LatestSequence;
        foreach (var sequence in origin.storedOrder)
        {
            kept.Add(sequence, origin.kept[sequence].Copy());
            storedOrder.Enqueue(sequence);
        }
    }

    public EdServerAdminSecondaryArchive Fork()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return new EdServerAdminSecondaryArchive(this);
    }

    public void Apply(EdServerObjectUpdate update)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(update);
        if (update.ObjectReference != reference || !update.SecondaryArchive || update.ConstructionVersion != version)
            throw new InvalidDataException("controller-secondary-schema-mismatch");

        var sequence = update.Sequence;
        var payloadBits = update.PayloadBits;
        var payload = update.CopyPayload();
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        Kept? work = null;
        try
        {
            SHA256.HashData(payload, digest);
            kept.TryGetValue(sequence, out var sameSequence);
            // The very same letter again: taken without being read.
            if (sameSequence is not null && CryptographicOperations.FixedTimeEquals(digest, sameSequence.Digest)) return;

            var reader = new Bits(payload, payloadBits);
            var baseSequence = (ushort)reader.Take(SequenceBits);
            int knownTexts;
            if (baseSequence == 0)
            {
                work = new Kept(defaultFixed.AsSpan().ToArray());
                knownTexts = textsEmptyByDefault;
            }
            else
            {
                if (!kept.TryGetValue(baseSequence, out var changed))
                    throw new NotSupportedException("controller-secondary-base-unavailable");
                work = changed.Copy();
                knownTexts = EveryText;
            }

            var previousRunEnd = -1;
            var fixedBitsGiven = 0;
            var textsGiven = 0;
            while (reader.Left > 0)
            {
                var index = (int)reader.Take(IndexBits);
                if (index < FixedBits)
                {
                    var end = (int)reader.Take(IndexBits);
                    // Runs go strictly forward with a gap between them, are not empty and stay inside the row.
                    if (index <= previousRunEnd || end <= index || end > FixedBits)
                        throw new InvalidDataException("controller-secondary-fixed-run");
                    for (var position = index; position < end; position++)
                    {
                        var cell = (byte)(1 << (position & 7));
                        if (reader.Take(1) != 0) work.Fixed[position >> 3] |= cell;
                        else work.Fixed[position >> 3] &= (byte)~cell;
                    }
                    previousRunEnd = end;
                    fixedBitsGiven += end - index;
                    continue;
                }

                var text = index - FixedBits;
                if (text >= StringCount || (textsGiven >> text & 1) != 0)
                    throw new InvalidDataException("controller-secondary-variable-index");
                var size = reader.Take(SizeBits);
                if (size < SizeBits || size > (ulong)reader.Left)
                    throw new InvalidDataException("controller-secondary-variable-length");
                var byteCount = reader.Take(SizeBits);
                if (byteCount > MaximumTextBytes || byteCount * 8 != size - SizeBits)
                    throw new InvalidDataException("controller-secondary-string-length");
                var bytes = new byte[(int)byteCount];
                for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)reader.Take(8);
                CryptographicOperations.ZeroMemory(work.Texts[text]);
                work.Texts[text] = bytes;
                textsGiven |= 1 << text;
            }

            if (baseSequence == 0 && !defaultsVerified && fixedBitsGiven != FixedBits)
                throw new NotSupportedException("controller-secondary-defaults-unverified");
            if ((knownTexts | textsGiven) != EveryText)
                throw new NotSupportedException("controller-secondary-string-defaults-unverified");

            if (sameSequence is not null)
            {
                // The sequence is taken. The same values said another way are fine; other values are not.
                if (!work.HasTheValuesOf(sameSequence))
                    throw new InvalidDataException("controller-secondary-changed-duplicate");
                return;
            }

            digest.CopyTo(work.Digest);
            kept.Add(sequence, work);
            storedOrder.Enqueue(sequence);
            work = null;
            LatestSequence = sequence;
            while (kept.Count > MaximumStates)
            {
                if (kept.Remove(storedOrder.Dequeue(), out var oldest)) oldest.Wipe();
            }
        }
        finally
        {
            work?.Wipe();
            CryptographicOperations.ZeroMemory(payload);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    public byte[] CopyFixedState(ushort sequence)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return kept[sequence].Fixed.AsSpan().ToArray();
    }

    public byte[] CopyString(ushort sequence, int index)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (index < 0 || index >= StringCount) throw new ArgumentOutOfRangeException(nameof(index));
        return kept[sequence].Texts[index].AsSpan().ToArray();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var state in kept.Values) state.Wipe();
        kept.Clear();
        storedOrder.Clear();
        CryptographicOperations.ZeroMemory(defaultFixed);
        LatestSequence = 0;
    }

    // Reads a payload front to back and refuses to read past its last bit.
    private ref struct Bits(ReadOnlySpan<byte> row, int length)
    {
        private readonly ReadOnlySpan<byte> row = row;
        private int at;

        internal readonly int Left => length - at;

        internal ulong Take(int width)
        {
            if (width > Left) throw new InvalidDataException("controller-secondary-truncated");
            return NativeBitRow.Take(row, ref at, width);
        }
    }

    private sealed class Kept
    {
        internal byte[] Fixed { get; }
        internal byte[][] Texts { get; } = new byte[StringCount][];
        // Of the payload this state was first stored from.
        internal byte[] Digest { get; } = new byte[SHA256.HashSizeInBytes];

        internal Kept(byte[] fixedState)
        {
            Fixed = fixedState;
            for (var i = 0; i < StringCount; i++) Texts[i] = [];
        }

        internal Kept Copy()
        {
            var copy = new Kept(Fixed.AsSpan().ToArray());
            for (var i = 0; i < StringCount; i++) copy.Texts[i] = Texts[i].AsSpan().ToArray();
            Digest.CopyTo(copy.Digest, 0);
            return copy;
        }

        internal bool HasTheValuesOf(Kept other)
        {
            if (!Fixed.AsSpan().SequenceEqual(other.Fixed)) return false;
            for (var i = 0; i < StringCount; i++)
            {
                if (!Texts[i].AsSpan().SequenceEqual(other.Texts[i])) return false;
            }
            return true;
        }

        internal void Wipe()
        {
            CryptographicOperations.ZeroMemory(Fixed);
            foreach (var text in Texts) CryptographicOperations.ZeroMemory(text);
            CryptographicOperations.ZeroMemory(Digest);
        }
    }
}
