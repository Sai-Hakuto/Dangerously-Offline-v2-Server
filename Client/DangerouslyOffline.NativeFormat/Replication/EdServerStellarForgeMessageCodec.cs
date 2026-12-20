using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat.Replication;

/// <summary>
/// Pinned native RPC66/67: U64 generation key; reply U64 and a narrow FString.
/// Empty replies keep the native procedural world; override documents (private pack, NativePostGenerationOverrides) are sent verbatim.
/// Current334925 3CCFAA0 treats an empty string as a successful no-change operation, leaving
/// the native procedural world intact (legacy332841 consumer was3CCCE80).
/// The echoed UInt64 is an opaque generation key, not a proven public system address.
/// It does not create or validate that world.
/// </summary>
public static class EdServerStellarForgeMessageCodec
{
    public const byte RequestMethod = 66, ReplyMethod = 67;

    // Byte positions inside a payload: the method, the 64-bit key, and in an answer the 32-bit text length and the text.
    private const int KeyAt = 1, TextLengthAt = 9, TextAt = 13;

    public static ulong ReadRequest(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.PayloadBits != TextLengthAt * 8) throw new InvalidDataException("Invalid native post-generation request shape.");
        var payload = message.Payload;
        if (payload[0] != RequestMethod) throw new InvalidDataException("Invalid native post-generation request method.");
        return BinaryPrimitives.ReadUInt64LittleEndian(payload[KeyAt..]);
    }

    /// <summary>The answer with an empty text: the game keeps the system it generated. <paramref name="systemAddress"/> is the
    /// key of the request, echoed as it came.</summary>
    public static EdServerCallEnvelope CreateNoOverridesReply(ulong reference, ulong systemAddress)
    {
        Span<byte> payload = stackalloc byte[TextAt];
        payload.Clear();
        payload[0] = ReplyMethod;
        BinaryPrimitives.WriteUInt64LittleEndian(payload[KeyAt..], systemAddress);
        try { return new(reference, false, TextAt * 8, payload); }
        finally { payload.Clear(); }
    }

    /// <summary>Observed established-system wire response: an explicit empty JSON array.
    /// This reaches the native JSON application path, unlike an empty FString. Use a fixed
    /// choice for a whole native cache lifetime; do not replace one form with another in flight.</summary>
    public static EdServerCallEnvelope CreateEmptyCatalogueReply(ulong reference,ulong generationKey)
    {
        Span<byte> data=stackalloc byte[15];data.Clear();data[0]=ReplyMethod;
        BinaryPrimitives.WriteUInt64LittleEndian(data[1..],generationKey);
        BinaryPrimitives.WriteUInt32LittleEndian(data[9..],2);data[13]=(byte)'[';data[14]=(byte)']';
        try{return new(reference,false,120,data);}finally{data.Clear();}
    }

    /// <summary>Largest override text one RPC67 payload carries: method byte, U64 key and U32 length within
    /// <see cref="EdServerCallEnvelopeCodec.MaximumPayloadBits"/> (8179 bytes).</summary>
    public const int MaximumCatalogueTextBytes=(EdServerCallEnvelopeCodec.MaximumPayloadBits-8-64-32)/8;

    /// <summary>Official non-empty wire response: the narrow text verbatim (no terminator), as the captured official server sends it
    /// (for example Placeholder bodies and NewStation entries). The client reads U64, aligns, then the FString (626C40); the text is
    /// applied by 39375C0. "[]" yields exactly <see cref="CreateEmptyCatalogueReply"/>. The caller owns the JSON content.</summary>
    public static EdServerCallEnvelope CreateCatalogueReply(ulong reference,ulong generationKey,ReadOnlySpan<byte> text)
    {
        if(text.Length is 0 or >MaximumCatalogueTextBytes)throw new ArgumentOutOfRangeException(nameof(text),"Invalid post-generation override text length.");
        var data=new byte[13+text.Length];data[0]=ReplyMethod;
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(1),generationKey);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(9),(uint)text.Length);text.CopyTo(data.AsSpan(13));
        try{return new(reference,false,data.Length*8,data);}finally{CryptographicOperations.ZeroMemory(data);}
    }

    /// <summary>Reads any RPC67 reply with a narrow text (empty, "[]" or an override document); returns the key.</summary>
    public static ulong ReadCatalogueReply(EdServerCallEnvelope message,out byte[] text)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Flag || message.PayloadBits < TextAt * 8 || message.PayloadBits % 8 != 0)
            throw new InvalidDataException("Invalid native post-generation reply shape.");
        var payload = message.Payload;
        var announced = BinaryPrimitives.ReadUInt32LittleEndian(payload[TextLengthAt..]);
        if (payload[0] != ReplyMethod || announced != (uint)(payload.Length - TextAt))
            throw new InvalidDataException("Invalid native post-generation reply text length.");
        text = payload[TextAt..].ToArray();
        return BinaryPrimitives.ReadUInt64LittleEndian(payload[KeyAt..]);
    }

    /// <summary>Reads one of the two answers that change nothing: the empty text or the empty JSON list.</summary>
    public static ulong ReadNoOverridesReply(EdServerCallEnvelope message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Flag || message.PayloadBits is not (TextAt * 8 or (TextAt + 2) * 8))
            throw new InvalidDataException("Invalid native empty post-generation reply shape.");
        var payload = message.Payload;
        var text = payload[TextAt..];
        var nothingToChange = payload[0] == ReplyMethod
            && BinaryPrimitives.ReadUInt32LittleEndian(payload[TextLengthAt..]) == (uint)text.Length
            && (text.IsEmpty || text.SequenceEqual("[]"u8));
        if (!nothingToChange) throw new InvalidDataException("Expected an explicit no-overrides post-generation reply.");
        return BinaryPrimitives.ReadUInt64LittleEndian(payload[KeyAt..]);
    }
}
