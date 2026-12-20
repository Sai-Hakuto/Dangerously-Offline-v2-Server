using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>The game's time value: signed seconds and nanoseconds of one sign. Contract: docs/contracts/protocol/EdServerClockMessageCodec.md.</summary>
public readonly record struct EdServerNetworkTime
{
    private const int NanosecondsPerSecond = 1_000_000_000;
    // Windows file time, the unit FromUtc counts in: 100 ns steps.
    private const long FileTimeStepsPerSecond = 10_000_000;

    public long Seconds { get; }
    public int Nanoseconds { get; }

    public EdServerNetworkTime(long seconds, int nanoseconds)
    {
        var wholeSecondOrMore = nanoseconds <= -NanosecondsPerSecond || nanoseconds >= NanosecondsPerSecond;
        var signsDisagree = (seconds > 0 && nanoseconds < 0) || (seconds < 0 && nanoseconds > 0);
        if (wholeSecondOrMore || signsDisagree) throw new ArgumentException("Noncanonical native clock value.");
        Seconds = seconds;
        Nanoseconds = nanoseconds;
    }

    public static EdServerNetworkTime FromTimestamp(long timestamp, long frequency)
    {
        // Only the parameter name: the framework's plain message, no actual value in it.
        if (frequency <= 0) throw new ArgumentOutOfRangeException(nameof(frequency));
        // The remainder has the sign of the timestamp and is smaller than the frequency; its product with 10^9 needs 128 bits.
        var (seconds, remainder) = Math.DivRem(timestamp, frequency);
        var nanoseconds = (Int128)remainder * NanosecondsPerSecond / frequency;
        return new EdServerNetworkTime(seconds, (int)nanoseconds);
    }

    public static EdServerNetworkTime FromUtc(DateTimeOffset utc) => FromTimestamp(utc.ToFileTime(), FileTimeStepsPerSecond);
}

/// <summary>Calls 20 and 21, the clock exchange. Contract: docs/contracts/protocol/EdServerClockMessageCodec.md.</summary>
public static class EdServerClockMessageCodec
{
    public const byte RequestMethod=20,ReplyMethod=21;

    public static EdServerNetworkTime ReadRequest(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        // The envelope's own numbers are judged before its payload is asked for.
        if (!message.Flag || message.PayloadBits != RequestBytes * 8) throw new InvalidDataException("Invalid native clock request shape.");
        var payload = message.Payload;
        if (payload[0] != RequestMethod) throw new InvalidDataException("Invalid native clock request method.");
        return TimeAt(payload, 1);
    }

    public static EdServerCallEnvelope CreateReply(ulong reference, EdServerNetworkTime request, EdServerNetworkTime received, EdServerNetworkTime sent)
    {
        var payload = new byte[ReplyBytes];
        try
        {
            payload[0] = ReplyMethod;
            PutTime(payload, 1, request);
            PutTime(payload, 1 + TimeBytes, received);
            PutTime(payload, 1 + 2 * TimeBytes, sent);
            return new EdServerCallEnvelope(reference, true, ReplyBytes * 8, payload);
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    public static (EdServerNetworkTime Request, EdServerNetworkTime Received, EdServerNetworkTime Sent) ReadReply(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.Flag || message.PayloadBits != ReplyBytes * 8) throw new InvalidDataException("Invalid native clock reply shape.");
        var payload = message.Payload;
        if (payload[0] != ReplyMethod) throw new InvalidDataException("Invalid native clock reply method.");
        var request = TimeAt(payload, 1);
        var received = TimeAt(payload, 1 + TimeBytes);
        var sent = TimeAt(payload, 1 + 2 * TimeBytes);
        return (request, received, sent);
    }

    // A time on the wire: nanoseconds (32 bits), then seconds (64 bits), both signed and little-endian.
    private const int TimeBytes = 12, RequestBytes = 1 + TimeBytes, ReplyBytes = 1 + 3 * TimeBytes;

    private static EdServerNetworkTime TimeAt(ReadOnlySpan<byte> payload, int index)
    {
        var nanoseconds = BinaryPrimitives.ReadInt32LittleEndian(payload[index..]);
        var seconds = BinaryPrimitives.ReadInt64LittleEndian(payload[(index + 4)..]);
        try { return new EdServerNetworkTime(seconds, nanoseconds); }
        catch (ArgumentException refusal) { throw new InvalidDataException("Invalid native clock value.", refusal); }
    }

    private static void PutTime(Span<byte> payload, int index, EdServerNetworkTime time)
    {
        BinaryPrimitives.WriteInt32LittleEndian(payload[index..], time.Nanoseconds);
        BinaryPrimitives.WriteInt64LittleEndian(payload[(index + 4)..], time.Seconds);
    }
}
