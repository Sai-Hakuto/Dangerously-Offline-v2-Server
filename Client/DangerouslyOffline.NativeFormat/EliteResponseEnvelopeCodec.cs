using System.Globalization;

namespace DangerouslyOffline.NativeFormat;

// Contract: docs/contracts/protocol/EliteResponseEnvelopeCodec.md

/// <summary>A reply as it travels: the Nonce and uncompressedSize header values and the Base64 body text.</summary>
public sealed record EliteEncryptedResponse(string Nonce, string UncompressedSize, string BodyBase64);

/// <summary>The content of a reply and the four bytes after the marker, which the game skips.</summary>
public sealed record EliteDecodedResponse(byte[] Payload, byte[] OpaquePrefix);

/// <summary>
/// Reads and writes the encrypted reply body the game expects from its web API.
/// Under ChaCha20 (transport key, the twelve Nonce header characters as nonce bytes, counter 0) lie:
/// the marker bytes 45 44 44 45, four bytes the game does not read, and one LZ4 block holding the
/// content. Encode preserves the original literal-only layout. EncodeCompact allows a smaller
/// block for large catalogue pages. The reader accepts either layout.
/// </summary>
public static class EliteResponseEnvelopeCodec
{
    public const int DefaultMaximumOutputSize = RawLz4Block.DefaultMaximumOutputSize;

    private const int FreeByteCount = 4;
    private const int HeaderSize = 8;
    private const int LiteralNibbleEscape = 15;

    private static ReadOnlySpan<byte> Marker => "EDDE"u8;

    public static EliteEncryptedResponse Encode(ReadOnlySpan<byte> key, string nonce, ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> opaquePrefix = default, int maximumOutputSize = DefaultMaximumOutputSize)
        => EncodeCore(key, nonce, payload, opaquePrefix, maximumOutputSize, false);

    public static EliteEncryptedResponse EncodeCompact(ReadOnlySpan<byte> key, string nonce, ReadOnlySpan<byte> payload)
        => EncodeCore(key, nonce, payload, default, DefaultMaximumOutputSize, true);

    private static EliteEncryptedResponse EncodeCore(ReadOnlySpan<byte> key, string nonce, ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> opaquePrefix, int maximumOutputSize, bool compact)
    {
        RequireKey(key);
        RequireNonce(nonce);
        RequireLimit(maximumOutputSize);
        if (payload.IsEmpty || payload.Length > maximumOutputSize)
        {
            throw new ArgumentOutOfRangeException(nameof(payload),
                "Encrypted EDDE payload must have a positive bounded size.");
        }

        if (!opaquePrefix.IsEmpty && opaquePrefix.Length != FreeByteCount)
        {
            throw new ArgumentException(
                "Opaque response prefix must be empty (four zero bytes) or exactly four bytes.", nameof(opaquePrefix));
        }

        // Length bytes of the literal run: none below 15, otherwise a row of 255s and one closing byte.
        int surplus = payload.Length - LiteralNibbleEscape;
        int lengthBytes = surplus < 0 ? 0 : (surplus / byte.MaxValue) + 1;

        byte[] plain = new byte[HeaderSize + 1 + lengthBytes + payload.Length];
        byte[] cipher = new byte[plain.Length];
        Span<byte> nonceBytes = stackalloc byte[IetfChaCha20.NonceSize];
        try
        {
            Marker.CopyTo(plain);
            opaquePrefix.CopyTo(plain.AsSpan(Marker.Length));

            var used = compact ? CompactLz4Block.TryWrite(payload, plain.AsSpan(HeaderSize)) : 0;
            if (used == 0)
            {
                int at = HeaderSize;
                plain[at++] = (byte)(Math.Min(payload.Length, LiteralNibbleEscape) << 4);
                if (surplus >= 0)
                {
                    for (int i = 1; i < lengthBytes; i++) plain[at++] = byte.MaxValue;
                    plain[at++] = (byte)(surplus % byte.MaxValue);
                }
                payload.CopyTo(plain.AsSpan(at));
                used = plain.Length - HeaderSize;
            }

            CopyNonce(nonce, nonceBytes);
            int size = HeaderSize + used;
            IetfChaCha20.Transform(key, nonceBytes, 0, plain.AsSpan(0,size), cipher.AsSpan(0,size));

            return new EliteEncryptedResponse(
                nonce,
                payload.Length.ToString(CultureInfo.InvariantCulture),
                Convert.ToBase64String(cipher,0,size));
        }
        finally
        {
            Array.Clear(plain);
            Array.Clear(cipher);
            nonceBytes.Clear();
        }
    }

    public static EliteDecodedResponse Decode(ReadOnlySpan<byte> key, EliteEncryptedResponse envelope,
        int maximumOutputSize = DefaultMaximumOutputSize)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        RequireKey(key);
        RequireNonce(envelope.Nonce);
        RequireLimit(maximumOutputSize);

        if (!TryReadSize(envelope.UncompressedSize, maximumOutputSize, out int size))
        {
            throw new InvalidDataException(
                "EDDE uncompressedSize must be a positive decimal integer within the configured limit.");
        }

        string bodyText = envelope.BodyBase64
            ?? throw new InvalidDataException("Encrypted EDDE response body is missing.");

        // No literal-only block of this size needs more text than this, so longer text is not read at all.
        long longestText = 4L * (((long)size + (size / 255) + 16 + HeaderSize + 2) / 3);
        if (bodyText.Length == 0 || bodyText.Length > longestText)
        {
            throw new InvalidDataException("Encrypted EDDE body is empty or exceeds the bounded raw-block size.");
        }

        byte[]? cipher = null;
        byte[]? plain = null;
        Span<byte> nonceBytes = stackalloc byte[IetfChaCha20.NonceSize];
        try
        {
            try
            {
                cipher = Convert.FromBase64String(bodyText);
            }
            catch (FormatException refused)
            {
                throw new InvalidDataException("EDDE response body is not standard Base64.", refused);
            }

            if (cipher.Length <= HeaderSize || !IsWrittenAs(cipher, bodyText))
            {
                throw new InvalidDataException(
                    "EDDE response body must be canonical padded Base64 with an eight-byte prefix and LZ4 token.");
            }

            plain = new byte[cipher.Length];
            CopyNonce(envelope.Nonce, nonceBytes);
            IetfChaCha20.Transform(key, nonceBytes, 0, cipher, plain);

            if (!plain.AsSpan(0, Marker.Length).SequenceEqual(Marker))
            {
                throw new InvalidDataException("Decrypted response does not contain the supported EDDE marker.");
            }

            byte[] payload = RawLz4Block.Decode(plain.AsSpan(HeaderSize), size, maximumOutputSize);
            byte[] freeBytes = plain.AsSpan(Marker.Length, FreeByteCount).ToArray();
            return new EliteDecodedResponse(payload, freeBytes);
        }
        finally
        {
            if (cipher is not null)
            {
                Array.Clear(cipher);
            }

            if (plain is not null)
            {
                Array.Clear(plain);
            }

            nonceBytes.Clear();
        }
    }

    private static void RequireKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != IetfChaCha20.KeySize)
        {
            throw new ArgumentException("Response transport key must contain exactly 32 bytes.", nameof(key));
        }
    }

    private static void RequireNonce(string? nonce)
    {
        bool valid = nonce is not null && nonce.Length == IetfChaCha20.NonceSize;
        for (int i = 0; valid && i < nonce!.Length; i++)
        {
            valid = nonce[i] is >= ' ' and <= '~';
        }

        if (!valid)
        {
            throw new ArgumentException(
                "Response nonce must contain exactly twelve printable ASCII characters, used as raw bytes.",
                nameof(nonce));
        }
    }

    private static void RequireLimit(int maximumOutputSize)
    {
        if (maximumOutputSize < 0 || maximumOutputSize > RawLz4Block.HardMaximumOutputSize)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumOutputSize),
                "EDDE output limit exceeds the supported bound.");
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

    // Plain ASCII digits only; the value must lie in 1..limit. Leading zeros do no harm. NUL characters at the very end
    // are ignored, as the framework's number parsing has always done for this field.
    private static bool TryReadSize(string? text, int limit, out int size)
    {
        size = 0;
        text = text?.TrimEnd('\0');
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        long value = 0;
        foreach (char c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }

            value = (value * 10) + (c - '0');
            if (value > limit)
            {
                return false;
            }
        }

        if (value == 0)
        {
            return false;
        }

        size = (int)value;
        return true;
    }

    // True when encoding 'bytes' gives exactly 'text' (no white space, no stray spare bits).
    private static bool IsWrittenAs(byte[] bytes, string text)
    {
        if (text.Length != 4L * ((bytes.Length + 2) / 3))
        {
            return false;
        }

        char[] again = new char[text.Length];
        try
        {
            return Convert.TryToBase64Chars(bytes, again, out int count)
                && text.AsSpan().SequenceEqual(again.AsSpan(0, count));
        }
        finally
        {
            Array.Clear(again);
        }
    }
}
