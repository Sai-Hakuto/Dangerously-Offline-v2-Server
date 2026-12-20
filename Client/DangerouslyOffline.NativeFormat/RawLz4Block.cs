namespace DangerouslyOffline.NativeFormat;

// Contract: docs/contracts/protocol/RawLz4Block.md
//
// Reader for one stand-alone block of the LZ4 block format (lz4 project, doc/lz4_Block_format.md)
// whose decoded size is known in advance. This is not the frame format: there is no magic number,
// no checksum and no history from earlier blocks. Writing blocks is not done here.
public static class RawLz4Block
{
    public const int DefaultMaximumOutputSize = 16 * 1024 * 1024;
    public const int HardMaximumOutputSize = 64 * 1024 * 1024;

    private const int MinimumMatchLength = 4;
    private const int LengthNibbleEscape = 15;
    private const int MinimumFinalLiterals = 5;
    private const int MinimumTailFromLastMatchStart = 12;

    public static byte[] Decode(ReadOnlySpan<byte> input, int expectedSize,
        int maximumOutputSize = DefaultMaximumOutputSize)
    {
        if (maximumOutputSize < 0 || maximumOutputSize > HardMaximumOutputSize)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumOutputSize),
                "LZ4 output limit exceeds the supported bound.");
        }

        if (expectedSize < 0 || expectedSize > maximumOutputSize)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedSize),
                "Expected LZ4 output exceeds the configured limit.");
        }

        if (input.IsEmpty)
        {
            throw new InvalidDataException("LZ4 raw block is missing its final sequence token.");
        }

        byte[] content = new byte[expectedSize];
        bool finished = false;
        try
        {
            Unpack(input, content);
            finished = true;
            return content;
        }
        finally
        {
            if (!finished)
            {
                Array.Clear(content);
            }
        }
    }

    // Fills 'content' completely from the sequences of 'block', or throws InvalidDataException.
    private static void Unpack(ReadOnlySpan<byte> block, Span<byte> content)
    {
        int read = 0;
        int written = 0;
        int lastMatchStart = -1;

        while (true)
        {
            if (read == block.Length)
            {
                // Only reachable after a match: the block stopped without its closing literal run.
                throw new InvalidDataException(
                    "LZ4 block ends with a match instead of a final literal sequence.");
            }

            byte token = block[read++];

            int literalCount = ReadLength(block, ref read, token >> 4, content.Length - written);
            if (block.Length - read < literalCount)
            {
                throw new InvalidDataException("LZ4 literal sequence is truncated.");
            }

            block.Slice(read, literalCount).CopyTo(content[written..]);
            read += literalCount;
            written += literalCount;

            if (read == block.Length)
            {
                // The closing sequence: literals only; the match half of its token is not looked at.
                if (written != content.Length)
                {
                    throw new InvalidDataException("LZ4 decoded size does not match the expected size.");
                }

                bool hadMatch = lastMatchStart >= 0;
                if (hadMatch && (literalCount < MinimumFinalLiterals
                        || content.Length - lastMatchStart < MinimumTailFromLastMatchStart))
                {
                    throw new InvalidDataException("LZ4 final literal or last-match restriction is violated.");
                }

                return;
            }

            if (block.Length - read < 2)
            {
                throw new InvalidDataException("LZ4 match offset is truncated.");
            }

            int distance = block[read] | (block[read + 1] << 8);
            read += 2;
            if (distance == 0 || distance > written)
            {
                throw new InvalidDataException("LZ4 match offset must refer to previously decoded bytes.");
            }

            int room = content.Length - written;
            if (room < MinimumMatchLength)
            {
                throw new InvalidDataException("LZ4 match exceeds the expected output size.");
            }

            int matchLength = MinimumMatchLength
                + ReadLength(block, ref read, token & 0x0F, room - MinimumMatchLength);

            // One byte at a time: source and destination may overlap, which repeats a pattern.
            lastMatchStart = written;
            int source = written - distance;
            for (int i = 0; i < matchLength; i++)
            {
                content[written++] = content[source++];
            }
        }
    }

    // Reads a length that starts as a four-bit value and may continue in further bytes.
    // The running total is compared with 'room' at every step, so it can neither overflow nor
    // grow beyond what the output can still take.
    private static int ReadLength(ReadOnlySpan<byte> block, ref int read, int nibble, int room)
    {
        if (nibble > room)
        {
            throw new InvalidDataException("LZ4 length exceeds the expected output size.");
        }

        if (nibble != LengthNibbleEscape)
        {
            return nibble;
        }

        int length = nibble;
        byte extra;
        do
        {
            if (read == block.Length)
            {
                throw new InvalidDataException("LZ4 length extension is truncated.");
            }

            extra = block[read++];
            length += extra;
            if (length > room)
            {
                throw new InvalidDataException("LZ4 extended length exceeds the expected output size.");
            }
        }
        while (extra == byte.MaxValue);

        return length;
    }
}
