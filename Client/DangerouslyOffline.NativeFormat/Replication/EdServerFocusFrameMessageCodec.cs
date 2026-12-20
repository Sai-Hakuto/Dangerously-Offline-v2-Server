using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

// The native register allocates HookId once and stores it in the island helper.
// It is neither a user identity nor a new per-call correlation.
public readonly record struct EdServerFocusFrameUpdate(uint HookId, ulong FrameAddress,
    double X, double Y, double Z, double Rotation1, double Rotation2, double Rotation3, bool Flag);

/// <summary>Current334925 primary controller4:982AE0→968480; sender987FD0→968910.
/// U32 + full frame(U64,six doubles,Boolean), with outer-only alignment.</summary>
public static class EdServerFocusFrameMessageCodec
{
    public const byte Method = 4;
    public static EdServerFocusFrameUpdate Read(EdServerCallEnvelope message, bool aligned)
    {
        if (message.Flag || message.PayloadBits != (aligned ? 496 : 489))
            throw new InvalidDataException("Invalid focus-frame flags or complete record size.");
        var bytes = message.CopyPayload();
        try
        {
            if (bytes[0] != Method || (bytes[61] & 0xFE) != 0)
                throw new InvalidDataException("Invalid focus-frame method or alignment padding.");
            var frame = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(5));
            var hook = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(1));
            if (frame == 0 || hook == 0) throw new InvalidDataException("Native focus frame has no hook or reference.");
            var x = Number(bytes, 13); var y = Number(bytes, 21); var z = Number(bytes, 29);
            var r1 = Number(bytes, 37); var r2 = Number(bytes, 45); var r3 = Number(bytes, 53);
            return new(hook, frame,
                x, y, z, r1, r2, r3, (bytes[61] & 1) != 0);
        }
        finally { CryptographicOperations.ZeroMemory(bytes.AsSpan()); }
    }
    private static double Number(ReadOnlySpan<byte> bytes, int offset)
    {
        var value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]));
        if (!double.IsFinite(value)) throw new InvalidDataException("Nonfinite native focus-frame component.");
        return value;
    }
}
