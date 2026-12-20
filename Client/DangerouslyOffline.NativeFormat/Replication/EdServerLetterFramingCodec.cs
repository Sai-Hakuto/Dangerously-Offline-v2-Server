namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// The wrapping around one letter body: an optional 24-bit length in front (bits of body plus padding), optional zero
/// padding up to the next whole byte, and after a length the 16-bit trailer 0xFADE. SYNC (letter 0) never has length or
/// trailer. "Begin" deals with what stands before the body, "complete" with what follows it; the caller handles the
/// body in between. Stateless and allocation-free; a failed call moves no offset and writes no bit.
/// </summary>
public static class EdServerLetterFramingCodec
{
    public const ushort Trailer = 0xFADE;
    public const int MaximumBodyBits = 0xFFFFFF;

    private const int LengthBits = 24;
    private const int TrailerBits = 16;
    private const int NoPrefix = -1;

    public static EdServerLetterFrame BeginRead(ReadOnlySpan<byte> packet, ref int bitOffset,
        byte letterType, bool lengthDelimited, byte alignmentMode)
    {
        var start = bitOffset;
        RequireRoom(packet.Length, start, 0);
        if (!HasEnvelope(letterType, lengthDelimited))
            return new EdServerLetterFrame(start, null, NoPrefix, alignmentMode);

        RequireRoom(packet.Length, start, LengthBits);
        var at = start;
        var declared = (int)NativeBitRow.Take(packet, ref at, LengthBits);
        // Body and trailer must both fit before the length is trusted for anything.
        RequireRoom(packet.Length, at, (long)declared + TrailerBits);
        bitOffset = at;
        return new EdServerLetterFrame(at, at + declared, start, alignmentMode);
    }

    public static void CompleteRead(ReadOnlySpan<byte> packet, ref int bitOffset, EdServerLetterFrame frame)
    {
        var at = bitOffset;
        RequireSoundFrame(packet.Length, at, frame);
        // Padding is stepped over without a look: the game leaves stale bits there.
        if (frame.AlignmentMode != 0) at = NextWholeByte(at);
        if (frame.DeclaredBodyEndBit is { } declaredEnd)
        {
            if (at != declaredEnd)
                throw new InvalidDataException("The native letter body does not match its declared bit length.");
            if (NativeBitRow.Take(packet, ref at, TrailerBits) != Trailer)
                throw new InvalidDataException("The native letter trailer is not 0xFADE.");
        }
        bitOffset = at;
    }

    public static EdServerLetterFrame BeginWrite(Span<byte> packet, ref int bitOffset,
        byte letterType, bool lengthDelimited, byte alignmentMode)
    {
        var start = bitOffset;
        RequireRoom(packet.Length, start, 0);
        if (!HasEnvelope(letterType, lengthDelimited))
            return new EdServerLetterFrame(start, null, NoPrefix, alignmentMode);

        RequireRoom(packet.Length, start, LengthBits);
        // A placeholder; CompleteWrite fills in the length once the body is there.
        var at = start;
        NativeBitRow.Put(packet, ref at, 0, LengthBits);
        bitOffset = at;
        return new EdServerLetterFrame(at, null, start, alignmentMode);
    }

    public static void CompleteWrite(Span<byte> packet, ref int bitOffset, EdServerLetterFrame frame)
    {
        var bodyEnd = bitOffset;
        RequireSoundFrame(packet.Length, bodyEnd, frame);
        var paddedEnd = frame.AlignmentMode != 0 ? NextWholeByte(bodyEnd) : bodyEnd;
        var enveloped = frame.PrefixStartBit >= 0;
        var length = paddedEnd - frame.BodyStartBit;
        if (enveloped && length > MaximumBodyBits)
            throw new InvalidDataException("The native letter body exceeds its 24-bit length.");
        if (enveloped) RequireRoom(packet.Length, paddedEnd, TrailerBits);

        var at = bodyEnd;
        NativeBitRow.PutZeros(packet, ref at, paddedEnd - bodyEnd);
        if (enveloped)
        {
            var prefix = frame.PrefixStartBit;
            NativeBitRow.Put(packet, ref prefix, (ulong)length, LengthBits);
            NativeBitRow.Put(packet, ref at, Trailer, TrailerBits);
        }
        bitOffset = at;
    }

    /// <summary>Steps to the next whole byte. The bits stepped over are not read.</summary>
    public static void AlignRead(ReadOnlySpan<byte> packet, ref int bitOffset)
    {
        RequireRoom(packet.Length, bitOffset, 0);
        bitOffset = NextWholeByte(bitOffset);
    }

    /// <summary>Steps to the next whole byte and clears exactly the bits stepped over.</summary>
    public static void AlignWrite(Span<byte> packet, ref int bitOffset)
    {
        var at = bitOffset;
        RequireRoom(packet.Length, at, 0);
        NativeBitRow.PutZeros(packet, ref at, NextWholeByte(at) - at);
        bitOffset = at;
    }

    private static bool HasEnvelope(byte letterType, bool lengthDelimited) => lengthDelimited && letterType != 0;

    /// <summary>Rounds up to a whole byte; a result beyond the int range is an OverflowException (only reachable with
    /// buffers of hundreds of megabytes, far beyond any datagram).</summary>
    private static int NextWholeByte(int position) => checked((int)(((long)position + 7) & ~7L));

    /// <summary>With <paramref name="bits"/> zero this asks only whether the position itself is usable (the end included).</summary>
    private static void RequireRoom(int byteLength, int at, long bits)
    {
        if (!NativeBitRow.Holds(byteLength, at, bits))
            throw new InvalidDataException("Native letter envelope is truncated or has an invalid offset.");
    }

    /// <summary>
    /// A frame is a plain value anybody can make, so it is judged on every completion: first that both positions lie
    /// inside the bytes, then that the frame agrees with itself and with the position.
    /// </summary>
    private static void RequireSoundFrame(int byteLength, int position, EdServerLetterFrame frame)
    {
        RequireRoom(byteLength, frame.BodyStartBit, 0);
        RequireRoom(byteLength, position, 0);

        var sound = position >= frame.BodyStartBit && frame.PrefixStartBit >= NoPrefix;
        if (sound && frame.PrefixStartBit >= 0) sound = frame.PrefixStartBit == frame.BodyStartBit - LengthBits;
        if (sound && frame.DeclaredBodyEndBit is { } declaredEnd)
        {
            sound = declaredEnd >= position
                && declaredEnd >= frame.BodyStartBit
                && frame.PrefixStartBit >= 0
                && NativeBitRow.Holds(byteLength, declaredEnd, TrailerBits);
        }
        if (!sound) throw new InvalidDataException("Invalid native letter frame boundaries.");
    }
}

public readonly record struct EdServerLetterFrame(int BodyStartBit, int? DeclaredBodyEndBit,
    int PrefixStartBit, byte AlignmentMode);
