namespace DangerouslyOffline.NativeFormat;

// Contract: docs/contracts/protocol/EliteRequestEnvelopeCodec.md

/// <summary>A request as it travels: the Nonce header value and the two Base64 texts (URL query, body).</summary>
public sealed record EliteEncryptedRequest(string Nonce, string QueryBase64, string BodyBase64);

/// <summary>The plain query and body bytes of a request. Both arrays belong to whoever receives the record.</summary>
public sealed record EliteDecryptedRequest(byte[] Query, byte[] Body);

/// <summary>
/// Reads and writes the encrypted form of the game's HTTP requests. Query and body are one ChaCha20
/// stream (counter 0) keyed with the transport key; the twelve characters of the Nonce header are the
/// nonce bytes as they stand. The cipher bytes are cut at the query length and each piece is Base64 text.
/// </summary>
public static class EliteRequestEnvelopeCodec
{
    public const int MaximumPlaintextBytes = NativeCurlTransfer.MaximumRequestPlaintextBytes;

    // The longest pair of Base64 texts a request within the plain limit can produce.
    private const long MaximumEnvelopeCharacters = (4L * ((MaximumPlaintextBytes + 2) / 3)) + 4;

    public static EliteEncryptedRequest Encode(ReadOnlySpan<byte> key, string nonce,
        ReadOnlySpan<byte> query, ReadOnlySpan<byte> body)
    {
        RequireKey(key);
        RequireNonce(nonce);
        RequirePlainSize(query.Length, body.Length);

        byte[] plain = new byte[query.Length + body.Length];
        byte[] cipher = new byte[plain.Length];
        Span<byte> nonceBytes = stackalloc byte[IetfChaCha20.NonceSize];
        try
        {
            query.CopyTo(plain);
            body.CopyTo(plain.AsSpan(query.Length));
            CopyNonce(nonce, nonceBytes);
            IetfChaCha20.Transform(key, nonceBytes, 0, plain, cipher);

            string queryText = Convert.ToBase64String(cipher.AsSpan(0, query.Length));
            string bodyText = Convert.ToBase64String(cipher.AsSpan(query.Length));
            return new EliteEncryptedRequest(nonce, queryText, bodyText);
        }
        finally
        {
            Array.Clear(plain);
            Array.Clear(cipher);
            nonceBytes.Clear();
        }
    }

    public static EliteDecryptedRequest Decode(ReadOnlySpan<byte> key, EliteEncryptedRequest envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        RequireKey(key);
        RequireNonce(envelope.Nonce);
        string queryText = envelope.QueryBase64
            ?? throw new ArgumentNullException("envelope.QueryBase64");
        string bodyText = envelope.BodyBase64
            ?? throw new ArgumentNullException("envelope.BodyBase64");

        if ((long)queryText.Length + bodyText.Length > MaximumEnvelopeCharacters)
        {
            throw new ArgumentOutOfRangeException(nameof(envelope), "Request envelope exceeds the discovery limit.");
        }

        byte[]? queryCipher = null;
        byte[]? bodyCipher = null;
        byte[]? joined = null;
        byte[]? plain = null;
        Span<byte> nonceBytes = stackalloc byte[IetfChaCha20.NonceSize];
        try
        {
            queryCipher = ReadCanonicalBase64(queryText);
            bodyCipher = ReadCanonicalBase64(bodyText);
            RequirePlainSize(queryCipher.Length, bodyCipher.Length);

            joined = new byte[queryCipher.Length + bodyCipher.Length];
            queryCipher.CopyTo(joined, 0);
            bodyCipher.CopyTo(joined, queryCipher.Length);

            plain = new byte[joined.Length];
            CopyNonce(envelope.Nonce, nonceBytes);
            IetfChaCha20.Transform(key, nonceBytes, 0, joined, plain);

            byte[] query = plain.AsSpan(0, queryCipher.Length).ToArray();
            byte[] body = plain.AsSpan(queryCipher.Length).ToArray();
            return new EliteDecryptedRequest(query, body);
        }
        finally
        {
            Wipe(queryCipher);
            Wipe(bodyCipher);
            Wipe(joined);
            Wipe(plain);
            nonceBytes.Clear();
        }
    }

    private static void RequireKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != IetfChaCha20.KeySize)
        {
            throw new ArgumentException("Request key must contain exactly 32 bytes.", nameof(key));
        }
    }

    private static void RequireNonce(string? nonce)
    {
        bool valid = nonce is not null && nonce.Length == IetfChaCha20.NonceSize;
        for (int i = 0; valid && i < nonce!.Length; i++)
        {
            valid = char.IsAsciiHexDigit(nonce[i]);
        }

        if (!valid)
        {
            throw new ArgumentException(
                "Request nonce must contain exactly twelve hexadecimal ASCII characters.", nameof(nonce));
        }
    }

    private static void RequirePlainSize(int queryLength, int bodyLength)
    {
        if ((long)queryLength + bodyLength > MaximumPlaintextBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(bodyLength), "Request plaintext exceeds the discovery limit.");
        }
    }

    // The header characters themselves are the nonce: one ASCII byte per character.
    private static void CopyNonce(string nonce, Span<byte> destination)
    {
        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] = (byte)nonce[i];
        }
    }

    // Accepts only text that the bytes it stands for would be written as again.
    private static byte[] ReadCanonicalBase64(string text)
    {
        byte[] bytes = Convert.FromBase64String(text);
        bool canonical = false;
        char[] again = new char[text.Length];
        try
        {
            canonical = (long)text.Length == 4L * ((bytes.Length + 2) / 3)
                && Convert.TryToBase64Chars(bytes, again, out int count)
                && text.AsSpan().SequenceEqual(again.AsSpan(0, count));
        }
        finally
        {
            Array.Clear(again);
            if (!canonical)
            {
                Array.Clear(bytes);
            }
        }

        if (!canonical)
        {
            throw new FormatException("Request segments must use canonical standard Base64.");
        }

        return bytes;
    }

    private static void Wipe(byte[]? buffer)
    {
        if (buffer is not null)
        {
            Array.Clear(buffer);
        }
    }
}
