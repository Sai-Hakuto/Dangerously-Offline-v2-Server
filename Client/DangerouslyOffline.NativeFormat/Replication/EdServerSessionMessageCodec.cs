namespace DangerouslyOffline.NativeFormat.Replication;

public enum EdServerSessionLetter : byte { Request = 13, Members = 14, Joined = 15, Left = 16 }

public sealed record EdServerSessionRequest(ulong SessionId, ulong InitialObjectIdBase);
public sealed record EdServerSessionMembers(ulong SessionId, ulong InitialObjectIdBase, IReadOnlyList<ulong> MachineRunIds);
/// <summary>What the two object sets mean in the game is not known; their names say nothing about it.</summary>
public sealed record EdServerSessionJoined(ulong SessionId, IReadOnlyList<ulong> FirstObjectIds, IReadOnlyList<ulong> SecondObjectIds);
public readonly record struct EdServerSessionLeft(ulong SessionId);

/// <summary>The bodies of letters 13 to 16 as numbers. Contract: docs/contracts/protocol/EdServerSessionMessageCodec.md.</summary>
public static class EdServerSessionMessageCodec
{
    public const ulong MaximumWireId = 0xFFFFFFFFFFFF;
    public const int DefaultMaximumCollectionCount = 4096;
    public const int HardMaximumCollectionCount = 65534;

    public static EdServerSessionRequest ReadRequestBody(ReadOnlySpan<byte> bytes, ref int bitOffset)
    {
        NeedRoom(bytes.Length, bitOffset, RequestBits);
        var session = NativeBitRow.Take(bytes, ref bitOffset, IdBits);
        return new EdServerSessionRequest(session, NativeBitRow.Take(bytes, ref bitOffset, BaseBits));
    }

    public static void WriteRequestBody(Span<byte> bytes, ref int bitOffset, EdServerSessionRequest message)
    {
        ArgumentNullException.ThrowIfNull(message);
        CheckId(message.SessionId);
        NeedRoom(bytes.Length, bitOffset, RequestBits);
        NativeBitRow.Put(bytes, ref bitOffset, message.SessionId, IdBits);
        NativeBitRow.Put(bytes, ref bitOffset, message.InitialObjectIdBase, BaseBits);
    }

    public static EdServerSessionLeft ReadLeftBody(ReadOnlySpan<byte> bytes, ref int bitOffset)
    {
        NeedRoom(bytes.Length, bitOffset, IdBits);
        return new EdServerSessionLeft(NativeBitRow.Take(bytes, ref bitOffset, IdBits));
    }

    public static void WriteLeftBody(Span<byte> bytes, ref int bitOffset, EdServerSessionLeft message)
    {
        CheckId(message.SessionId);
        NeedRoom(bytes.Length, bitOffset, IdBits);
        NativeBitRow.Put(bytes, ref bitOffset, message.SessionId, IdBits);
    }

    public static EdServerSessionMembers ReadMembersBody(ReadOnlySpan<byte> bytes, ref int bitOffset,
        int maximumCount = DefaultMaximumCollectionCount)
    {
        CheckBound(maximumCount);
        var at = bitOffset;
        NeedRoom(bytes.Length, at, IdBits);
        var session = NativeBitRow.Take(bytes, ref at, IdBits);
        NeedRoom(bytes.Length, at, BaseBits);
        var objectBase = NativeBitRow.Take(bytes, ref at, BaseBits);
        var count = TakeCount(bytes, ref at, MemberExponentBits, maximumCount);
        NeedRoom(bytes.Length, at, (long)IdBits * count);
        var machines = TakeIds(bytes, ref at, count);
        bitOffset = at;
        return new EdServerSessionMembers(session, objectBase, machines);
    }

    public static void WriteMembersBody(Span<byte> bytes, ref int bitOffset, EdServerSessionMembers message,
        int maximumCount = DefaultMaximumCollectionCount)
    {
        ArgumentNullException.ThrowIfNull(message);
        CheckBound(maximumCount);
        CheckId(message.SessionId);
        var machines = message.MachineRunIds;
        var count = CheckList(machines, maximumCount);
        var at = bitOffset;
        NeedRoom(bytes.Length, at, RequestBits + CountBits(count, MemberExponentBits) + (long)IdBits * count);
        NativeBitRow.Put(bytes, ref at, message.SessionId, IdBits);
        NativeBitRow.Put(bytes, ref at, message.InitialObjectIdBase, BaseBits);
        NativeBitRow.PutCompact(bytes, ref at, (uint)count, MemberExponentBits);
        PutIds(bytes, ref at, machines, count);
        bitOffset = at;
    }

    public static EdServerSessionJoined ReadJoinedBody(ReadOnlySpan<byte> bytes, ref int bitOffset,
        int maximumCount = DefaultMaximumCollectionCount)
    {
        CheckBound(maximumCount);
        var at = bitOffset;
        NeedRoom(bytes.Length, at, IdBits);
        var session = NativeBitRow.Take(bytes, ref at, IdBits);
        // Each count is judged when it is complete, the first before the second is read.
        var firstCount = TakeCount(bytes, ref at, ObjectExponentBits, maximumCount);
        var secondCount = TakeCount(bytes, ref at, ObjectExponentBits, maximumCount);
        if (firstCount + secondCount > maximumCount)
            throw new InvalidDataException("The combined native session object count exceeds the configured bound.");
        NeedRoom(bytes.Length, at, (long)IdBits * (firstCount + secondCount));
        var first = TakeIds(bytes, ref at, firstCount);
        var second = TakeIds(bytes, ref at, secondCount);
        bitOffset = at;
        return new EdServerSessionJoined(session, first, second);
    }

    public static void WriteJoinedBody(Span<byte> bytes, ref int bitOffset, EdServerSessionJoined message,
        int maximumCount = DefaultMaximumCollectionCount)
    {
        ArgumentNullException.ThrowIfNull(message);
        CheckBound(maximumCount);
        CheckId(message.SessionId);
        var first = message.FirstObjectIds;
        var firstCount = CheckList(first, maximumCount);
        var second = message.SecondObjectIds;
        var secondCount = CheckList(second, maximumCount);
        if (firstCount + secondCount > maximumCount) throw new ArgumentOutOfRangeException(nameof(message));
        var at = bitOffset;
        var countBits = CountBits(firstCount, ObjectExponentBits) + CountBits(secondCount, ObjectExponentBits);
        NeedRoom(bytes.Length, at, IdBits + countBits + (long)IdBits * (firstCount + secondCount));
        NativeBitRow.Put(bytes, ref at, message.SessionId, IdBits);
        NativeBitRow.PutCompact(bytes, ref at, (uint)firstCount, ObjectExponentBits);
        NativeBitRow.PutCompact(bytes, ref at, (uint)secondCount, ObjectExponentBits);
        PutIds(bytes, ref at, first, firstCount);
        PutIds(bytes, ref at, second, secondCount);
        bitOffset = at;
    }

    private const int IdBits = 48, BaseBits = 64, RequestBits = IdBits + BaseBits;
    // The member count has a five-bit exponent, the two object counts a four-bit one.
    private const int MemberExponentBits = 5, ObjectExponentBits = 4;

    private static void NeedRoom(int byteLength, int at, long bits)
    {
        if (!NativeBitRow.Holds(byteLength, at, bits))
            throw new InvalidDataException("Native session message is truncated or has an invalid bit offset.");
    }

    // The parameter names of the three argument refusals are pinned by the contract: "maximum", "id", "ids".
    private static void CheckBound(int maximum)
    {
        if (maximum < 0 || maximum > HardMaximumCollectionCount) throw new ArgumentOutOfRangeException(nameof(maximum));
    }

    private static void CheckId(ulong id)
    {
        if (id > MaximumWireId) throw new ArgumentOutOfRangeException(nameof(id));
    }

    private static int CheckList(IReadOnlyList<ulong> ids, int maximum)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var count = ids.Count;
        if (count > maximum) throw new ArgumentOutOfRangeException(nameof(ids));
        for (var i = 0; i < count; i++) CheckId(ids[i]);
        return count;
    }

    private static int CountBits(int count, int exponentWidth) => exponentWidth + NativeBitRow.CompactExponent((uint)count);

    // A compact count: exponent, then rest. It is compared with the bound as a 64-bit number once both parts are read.
    private static int TakeCount(ReadOnlySpan<byte> bytes, ref int at, int exponentWidth, int maximum)
    {
        NeedRoom(bytes.Length, at, exponentWidth);
        var exponent = (int)NativeBitRow.Take(bytes, ref at, exponentWidth);
        NeedRoom(bytes.Length, at, exponent);
        var count = (1UL << exponent) + NativeBitRow.Take(bytes, ref at, exponent) - 1;
        if (count > (ulong)maximum) throw new InvalidDataException("The native session collection exceeds the configured bound.");
        return (int)count;
    }

    private static ulong[] TakeIds(ReadOnlySpan<byte> bytes, ref int at, int count)
    {
        var ids = new ulong[count];
        for (var i = 0; i < count; i++) ids[i] = NativeBitRow.Take(bytes, ref at, IdBits);
        return ids;
    }

    private static void PutIds(Span<byte> bytes, ref int at, IReadOnlyList<ulong> ids, int count)
    {
        for (var i = 0; i < count; i++) NativeBitRow.Put(bytes, ref at, ids[i], IdBits);
    }
}
