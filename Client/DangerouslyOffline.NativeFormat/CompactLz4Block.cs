using System.Buffers.Binary;

namespace DangerouslyOffline.NativeFormat;

/// <summary>Greedy independent LZ4 block for large catalogue replies. The decoder needs no
/// dictionary. Abandon compression if the encoded stream would be as large as the input.</summary>
public static class CompactLz4Block
{
    public static int TryWrite(ReadOnlySpan<byte> input, Span<byte> destination)
    {
        if(input.Length>RawLz4Block.HardMaximumOutputSize)throw new ArgumentOutOfRangeException(nameof(input));
        if(input.Length<13)return 0;
        var output=destination[..Math.Min(input.Length-1,destination.Length)];
        var recent=new int[65536];
        int anchor=0, at=0, written=0;
        while(at<=input.Length-12)
        {
            var word=BinaryPrimitives.ReadUInt32LittleEndian(input[at..]);
            var slot=(int)(unchecked(word*2654435761u)>>16);
            int match=recent[slot]-1;
            recent[slot]=at+1;
            if(match<0 || at-match>ushort.MaxValue || !input.Slice(match,4).SequenceEqual(input.Slice(at,4)))
            {
                at++;
                continue;
            }
            int count=4;
            while(at+count<input.Length-5 && input[match+count]==input[at+count])count++;
            int literals=at-anchor;
            if(output.Length-written<3+literals+ExtraBytes(literals)+ExtraBytes(count-4))return 0;
            output[written++]=(byte)((Math.Min(15,literals)<<4)|Math.Min(15,count-4));
            WriteLength(output,ref written,literals);
            input[anchor..at].CopyTo(output[written..]);
            written+=literals;
            BinaryPrimitives.WriteUInt16LittleEndian(output[written..],(ushort)(at-match));
            written+=2;
            WriteLength(output,ref written,count-4);
            anchor=at+=count;
        }
        int tail=input.Length-anchor;
        if(output.Length-written<1+tail+ExtraBytes(tail))return 0;
        output[written++]=(byte)(Math.Min(15,tail)<<4);
        WriteLength(output,ref written,tail);
        input[anchor..].CopyTo(output[written..]);
        return written+tail;
    }

    private static int ExtraBytes(int size)=>size<15?0:1+(size-15)/255;
    private static void WriteLength(Span<byte> output,ref int at,int size)
    {
        if(size<15)return;
        size-=15;
        while(size>=255){output[at++]=255;size-=255;}
        output[at++]=(byte)size;
    }
}
