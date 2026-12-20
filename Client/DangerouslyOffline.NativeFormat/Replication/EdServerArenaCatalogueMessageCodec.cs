namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>Calls 70 and 71, the Arena mode list. Contract: docs/contracts/protocol/EdServerArenaCatalogueMessageCodec.md.</summary>
public static class EdServerArenaCatalogueMessageCodec
{
    private const byte RequestMethod = 70, ReplyMethod = 71;
    // The empty list: the method byte, then a compact count of zero, which is five clear bits.
    private const int EmptyReplyBits = 8 + 5;

    /// <summary>Accepts call 70. The flag of the call is the caller's business and is not looked at.</summary>
    public static void ReadRequest(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.PayloadBits != 8) throw new InvalidDataException("Invalid native Arena catalogue request shape.");
        if (message.Payload[0] != RequestMethod) throw new InvalidDataException("Invalid native Arena catalogue request method.");
    }

    /// <summary>Call 71 without a single mode: this server has no Arena.</summary>
    public static EdServerCallEnvelope CreateEmptyReply(ulong reference)
        => new(reference, false, EmptyReplyBits, [ReplyMethod, 0]);

    public static void ReadEmptyReply(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Flag || message.PayloadBits != EmptyReplyBits) throw new InvalidDataException("Invalid native empty Arena catalogue shape.");
        var payload = message.Payload;
        if (payload[0] != ReplyMethod || payload[1] != 0) throw new InvalidDataException("Expected the explicit empty Arena catalogue.");
    }
}
