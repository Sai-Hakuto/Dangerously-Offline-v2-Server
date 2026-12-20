using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DangerouslyOffline.NativeFormat;

// Contract: docs/contracts/protocol/IetfChaCha20.md
//
// The bare ChaCha20 stream cipher as RFC 8439 describes it in sections 2.1 to 2.4:
// 256-bit key, 96-bit nonce, 32-bit block counter. No Poly1305, no AEAD framing.
// The class is stateless; every working buffer lives on the stack and is zeroed on exit.
public static class IetfChaCha20
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int BlockSize = 64;

    private const int StateWords = 16;
    private const int CounterWord = 12;
    private const int DoubleRounds = 10;

    /// <summary>Writes the single key-stream block that belongs to <paramref name="counter"/>.</summary>
    public static void GenerateBlock(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, uint counter, Span<byte> output)
    {
        RequireKeyAndNonce(key, nonce);
        if (output.Length < BlockSize)
        {
            throw new ArgumentException("ChaCha20 block output must hold at least 64 bytes.", nameof(output));
        }

        Span<byte> target = output[..BlockSize];
        RequireClearOfKeyAndNonce(target, key, nonce);

        Span<uint> initial = stackalloc uint[StateWords];
        Span<uint> scratch = stackalloc uint[StateWords];
        try
        {
            LoadState(initial, key, nonce, counter);
            WriteKeyStreamBlock(initial, scratch, target);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(initial));
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(scratch));
        }
    }

    /// <summary>
    /// XORs <paramref name="input"/> with the key stream that starts at block <paramref name="initialCounter"/>.
    /// The same call encrypts and decrypts. Input and output may be the very same memory.
    /// </summary>
    public static void Transform(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, uint initialCounter,
        ReadOnlySpan<byte> input, Span<byte> output)
    {
        RequireKeyAndNonce(key, nonce);
        RequireEnoughBlocks(initialCounter, input.Length);
        if (output.Length < input.Length)
        {
            throw new ArgumentException("Output is smaller than the input.", nameof(output));
        }

        if (input.IsEmpty)
        {
            return;
        }

        Span<byte> target = output[..input.Length];
        RequireClearOfKeyAndNonce(target, key, nonce);
        if (input.Overlaps(target, out int shift) && shift != 0)
        {
            throw new ArgumentException("Input and output must not partially overlap.", nameof(output));
        }

        Span<uint> initial = stackalloc uint[StateWords];
        Span<uint> scratch = stackalloc uint[StateWords];
        Span<byte> keyStream = stackalloc byte[BlockSize];
        try
        {
            LoadState(initial, key, nonce, initialCounter);
            int done = 0;
            while (done < input.Length)
            {
                WriteKeyStreamBlock(initial, scratch, keyStream);
                int take = Math.Min(BlockSize, input.Length - done);
                for (int i = 0; i < take; i++)
                {
                    target[done + i] = (byte)(input[done + i] ^ keyStream[i]);
                }

                done += take;

                // The range check above made sure a further block is only asked for while the
                // counter can still grow; the wrap after the very last possible block is never used.
                initial[CounterWord] = unchecked(initial[CounterWord] + 1);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(initial));
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(scratch));
            CryptographicOperations.ZeroMemory(keyStream);
        }
    }

    /// <summary>Same as the span overload, but hands the result back in a fresh array.</summary>
    public static byte[] Transform(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, uint initialCounter,
        ReadOnlySpan<byte> input)
    {
        RequireKeyAndNonce(key, nonce);
        RequireEnoughBlocks(initialCounter, input.Length);
        if (input.IsEmpty)
        {
            return new byte[0];   // a new array on every call (contract rule 16)
        }

        byte[] result = new byte[input.Length];
        Transform(key, nonce, initialCounter, input, result);
        return result;
    }

    private static void RequireKeyAndNonce(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce)
    {
        if (key.Length != KeySize)
        {
            throw new ArgumentException("IETF ChaCha20 requires a 32-byte key.", nameof(key));
        }

        if (nonce.Length != NonceSize)
        {
            throw new ArgumentException("IETF ChaCha20 requires a 12-byte nonce.", nameof(nonce));
        }
    }

    // The block counter is 32 bits wide and must not wrap around inside one message.
    private static void RequireEnoughBlocks(uint firstCounter, int inputLength)
    {
        long blocksNeeded = ((long)inputLength + BlockSize - 1) / BlockSize;
        long blocksLeft = (long)uint.MaxValue - firstCounter + 1;
        if (blocksNeeded > blocksLeft)
        {
            throw new ArgumentOutOfRangeException("counter", "Input would exhaust the 32-bit ChaCha20 block counter.");
        }
    }

    private static void RequireClearOfKeyAndNonce(ReadOnlySpan<byte> written, ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce)
    {
        if (written.Overlaps(key) || written.Overlaps(nonce))
        {
            throw new ArgumentException("Output must not overwrite the caller's key or nonce.", "output");
        }
    }

    // RFC 8439 section 2.3: four constant words, eight key words, the counter, three nonce words.
    private static void LoadState(Span<uint> state, ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, uint counter)
    {
        // The ASCII text "expand 32-byte k", read as four little-endian words.
        state[0] = 0x61707865;
        state[1] = 0x3320646e;
        state[2] = 0x79622d32;
        state[3] = 0x6b206574;
        for (int word = 0; word < 8; word++)
        {
            state[4 + word] = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(word * 4, 4));
        }

        state[CounterWord] = counter;
        for (int word = 0; word < 3; word++)
        {
            state[13 + word] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(word * 4, 4));
        }
    }

    // The block function: twenty rounds over a copy, add the starting state, serialise little-endian.
    private static void WriteKeyStreamBlock(ReadOnlySpan<uint> initial, Span<uint> scratch, Span<byte> block)
    {
        initial.CopyTo(scratch);
        for (int round = 0; round < DoubleRounds; round++)
        {
            // Four column rounds ...
            QuarterRound(scratch, 0, 4, 8, 12);
            QuarterRound(scratch, 1, 5, 9, 13);
            QuarterRound(scratch, 2, 6, 10, 14);
            QuarterRound(scratch, 3, 7, 11, 15);

            // ... then four diagonal rounds.
            QuarterRound(scratch, 0, 5, 10, 15);
            QuarterRound(scratch, 1, 6, 11, 12);
            QuarterRound(scratch, 2, 7, 8, 13);
            QuarterRound(scratch, 3, 4, 9, 14);
        }

        for (int word = 0; word < StateWords; word++)
        {
            uint sum = unchecked(scratch[word] + initial[word]);
            BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(word * 4, 4), sum);
        }
    }

    // RFC 8439 section 2.1.
    private static void QuarterRound(Span<uint> s, int a, int b, int c, int d)
    {
        unchecked
        {
            s[a] += s[b];
            s[d] = BitOperations.RotateLeft(s[d] ^ s[a], 16);
            s[c] += s[d];
            s[b] = BitOperations.RotateLeft(s[b] ^ s[c], 12);
            s[a] += s[b];
            s[d] = BitOperations.RotateLeft(s[d] ^ s[a], 8);
            s[c] += s[d];
            s[b] = BitOperations.RotateLeft(s[b] ^ s[c], 7);
        }
    }
}
