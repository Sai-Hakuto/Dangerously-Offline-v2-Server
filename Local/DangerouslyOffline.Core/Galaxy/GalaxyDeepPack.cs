using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DangerouslyOffline.Core.Galaxy;

/// <summary>
/// Constants and primitives of the deep tier format edo-body-deep/1 (spec 2026-11-01-galaxy-deep-tier-design.md section 4, normative; the data
/// box builder tools/body_deep.py MUST match): key h = SystemAddress * 0x9E3779B97F4A7C15 mod 2^64 (the multiplier of <see cref="GalaxyShardKey"/>,
/// bijective), index.bin = little-endian 24-byte entries {u64 firstHash, u64 offset, u32 compressedLength, u32 crc32}, blocks.bin = raw DEFLATE
/// blocks (RFC 1951, no zlib/gzip header) of JSON Lines {"a":address,"s":name,"bodies":[...]} ordered by h ascending.
/// </summary>
internal static class GalaxyDeepFormat
{
    internal const string Format="edo-body-deep/1",Key="fib64",ManifestFile="manifest.json",IndexFile="index.bin",BlocksFile="blocks.bin";
    internal const int EntryBytes=24;
    /// <summary>Hard cap of one inflated block (spec: a single system larger than the 128 KiB target gets its own block, at most 8 MiB).</summary>
    internal const long MaximumBlock=8L<<20;
    /// <summary>Compressed bound of one block: DEFLATE stored blocks add 5 bytes per 64 KiB, so an 8 MiB block never compresses beyond this.</summary>
    internal const long MaximumCompressed=MaximumBlock+(64L<<10);
    internal const long MaximumManifest=1L<<20;
    internal static ulong Hash(ulong systemAddress)=>unchecked(systemAddress*GalaxyShardKey.Multiplier);

    private static readonly uint[] Table=BuildTable();
    private static uint[] BuildTable()
    {
        var table=new uint[256];
        for(uint n=0;n<256;n++){var c=n;for(var k=0;k<8;k++)c=(c&1)!=0?0xEDB88320u^(c>>1):c>>1;table[n]=c;}
        return table;
    }
    /// <summary>CRC-32 IEEE 802.3 (reflected 0xEDB88320, initial and final inversion; Python zlib.crc32). Check value "123456789" → 0xCBF43926.
    /// Not the seeded replication CRC of NativeFormat (no final inversion there).</summary>
    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        var c=0xFFFFFFFFu;
        foreach(var b in data)c=Table[(c^b)&0xFF]^(c>>8);
        return ~c;
    }
}

/// <summary>
/// Reader of the deep tier pack edo-body-deep/1 (the full Spansh dump, about 77M systems with bodies; GALAXY-STORE.md "Deep tier"). manifest.json
/// is validated when the pack is opened; index.bin is verified lazily, once per (length, mtime), on the first lookup or <see cref="Prepare"/>: size a
/// multiple of 24 and equal to manifest blocks × 24, sha256 == manifest indexSha256, firstHash strictly ascending, every block inside blocks.bin
/// (whose length must equal manifest blocksBytes). The verification is one streaming pass; lookups never load the index (it may be 40 MB and
/// more): binary search with <see cref="RandomAccess.Read(SafeFileHandle,Span{byte},long)"/> for the last entry with firstHash &lt;= h, then that
/// block is read, its crc32 checked, inflated (raw DEFLATE, capped at <see cref="GalaxyDeepFormat.MaximumBlock"/>) and its lines scanned for "a".
/// Parsed systems, and absent ones (62% of systems have no bodies in any dump; EVIDENCE galaxy-count.json), stay in an LRU bounded by an
/// estimated size (bytes), not a count. Every fault (manifest, index, crc, inflate, parse, I/O) is an <see cref="InvalidDataException"/>; a
/// failed block, or the index, is negatively cached for <see cref="RetrySeconds"/> (the next calls throw at once without re-reading), so a
/// damaged block fails closed for its own systems only. Files are opened per read with FileShare.Read|Delete (restaging a pack on Windows is
/// not blocked). Thread-safe (one lock); the parser runs under it and calls nothing else.
/// </summary>
internal sealed class GalaxyDeepPack<T> where T:class
{
    internal const long RetrySeconds=30;
    private const long IndexKey=-1;
    private sealed record Manifest(long Built,long Systems,long Bodies,long Blocks,string IndexSha256,long BlocksBytes);
    private readonly record struct Entry(ulong FirstHash,long Offset,int Length,uint Crc);
    private sealed record Cached(ulong Address,T? Record,long Bytes);
    private readonly Dictionary<ulong,LinkedListNode<Cached>> cache=new();
    private readonly LinkedList<Cached> order=new();
    private readonly object gate=new();
    private readonly Func<JsonElement,ulong,T> parse;
    private readonly Func<T,long> estimate;
    private readonly Func<long> clock;
    private readonly Dictionary<long,long> failedUntil=new();
    private Manifest manifest;
    private (long Length,DateTime Written)? verified;
    private long cachedBytes;
    internal string Root{get;}
    internal long Budget{get;}
    internal long BuiltUnix{get{lock(gate)return manifest.Built;}}
    internal long Systems{get{lock(gate)return manifest.Systems;}}
    internal long CachedBytes{get{lock(gate)return cachedBytes;}}
    internal int CachedSystems{get{lock(gate)return cache.Count;}}
    /// <summary>Blocks read, verified and inflated (a cache miss inside the index range).</summary>
    internal long BlockLoads{get;private set;}
    /// <summary>Block or index reads that failed (each failure is then served from the negative cache until its backoff ends).</summary>
    internal long Failures{get;private set;}
    /// <summary>Full index passes (sha256 + order + bounds); one per (length, mtime) of index.bin.</summary>
    internal long IndexVerifications{get;private set;}

    private GalaxyDeepPack(string root,Manifest manifest,Func<JsonElement,ulong,T> parse,Func<T,long> estimate,long budget,Func<long> clock)
    {Root=root;this.manifest=manifest;this.parse=parse;this.estimate=estimate;Budget=budget;this.clock=clock;}

    /// <summary>Opens the pack at <paramref name="directory"/> (manifest only: no index read); null when it has no manifest (not staged). An invalid
    /// manifest throws <see cref="InvalidDataException"/>.</summary>
    internal static GalaxyDeepPack<T>? TryOpen(string directory,Func<JsonElement,ulong,T> parse,Func<T,long> estimate,long budget,Func<long>? clock=null)
    {
        if(budget<1)throw new ArgumentOutOfRangeException(nameof(budget));
        var root=Path.GetFullPath(directory);
        if(!File.Exists(Path.Combine(root,GalaxyDeepFormat.ManifestFile)))return null;
        return new(root,ReadManifest(root),parse,estimate,budget,clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }

    private static Manifest ReadManifest(string root)
    {
        var path=Path.Combine(root,GalaxyDeepFormat.ManifestFile);
        try
        {
            if(!File.Exists(path))throw new InvalidDataException("Galaxy deep pack manifest is missing.");
            if(new FileInfo(path).Length>GalaxyDeepFormat.MaximumManifest)throw new InvalidDataException("Galaxy deep pack manifest exceeds its bound.");
            using var document=JsonDocument.Parse(File.ReadAllBytes(path),new JsonDocumentOptions{MaxDepth=8});
            var value=document.RootElement;
            if(value.ValueKind!=JsonValueKind.Object||GalaxyJson.Text(value,"format")!=GalaxyDeepFormat.Format)throw new InvalidDataException("Galaxy deep pack manifest is not edo-body-deep/1.");
            if(GalaxyJson.Text(value,"key")!=GalaxyDeepFormat.Key)throw new InvalidDataException("Galaxy deep pack key is unsupported.");
            if(Number(value,"indexEntry")!=GalaxyDeepFormat.EntryBytes)throw new InvalidDataException("Galaxy deep pack index entry size is unsupported.");
            var sha=GalaxyJson.Text(value,"indexSha256")??"";
            if(sha.Length!=64||!sha.All(char.IsAsciiHexDigit))throw new InvalidDataException("Galaxy deep pack indexSha256 is invalid.");
            var blocks=Number(value,"blocks");var bytes=Number(value,"blocksBytes");
            if(blocks is not >=0||bytes is not >=0)throw new InvalidDataException("Galaxy deep pack block counts are invalid.");
            return new(Number(value,"builtUnix")??0,Number(value,"systems")??0,Number(value,"bodies")??0,blocks.Value,sha.ToLowerInvariant(),bytes.Value);
        }
        catch(JsonException error){throw new InvalidDataException("Galaxy deep pack manifest is malformed.",error);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){throw new InvalidDataException("Galaxy deep pack manifest is unreadable.",error);}
        static long? Number(JsonElement value,string name)=>value.TryGetProperty(name,out var n)&&n.ValueKind==JsonValueKind.Number&&n.TryGetInt64(out var v)?v:null;
    }

    /// <summary>Verifies the index now (a background caller: the first lookup then pays nothing). Throws <see cref="InvalidDataException"/>.</summary>
    internal void Prepare(){lock(gate){using var index=OpenRead(GalaxyDeepFormat.IndexFile);Verified(index,clock());}}

    /// <summary>The system's record, or null when the pack has none. Throws <see cref="InvalidDataException"/> for a damaged index or block.</summary>
    internal T? Get(ulong address)
    {
        if(address is 0 or >GalaxyJson.SystemMask)return null;
        lock(gate)
        {
            if(cache.TryGetValue(address,out var node)){order.Remove(node);order.AddFirst(node);return node.Value.Record;}
            var now=clock();
            T? record;
            using(var index=OpenRead(GalaxyDeepFormat.IndexFile))
            {
                var count=Verified(index,now);
                long block;Entry entry;
                try{block=Search(index,count,GalaxyDeepFormat.Hash(address),out entry);}
                catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    failedUntil[IndexKey]=now+RetrySeconds;Failures++;
                    throw error as InvalidDataException??new InvalidDataException("Galaxy deep pack index is unreadable.",error);
                }
                if(block<0)record=null;
                else
                {
                    if(failedUntil.TryGetValue(block,out var until))
                    {
                        if(now<until)throw new InvalidDataException("Galaxy deep pack block failed recently; retried after a backoff.");
                        failedUntil.Remove(block);
                    }
                    try{record=Find(ReadBlock(entry),address);BlockLoads++;}
                    catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
                    {
                        failedUntil[block]=now+RetrySeconds;Failures++;
                        throw error as InvalidDataException??new InvalidDataException("Galaxy deep pack block is unreadable.",error);
                    }
                }
            }
            var bytes=96+(record is null?0:estimate(record));
            node=order.AddFirst(new Cached(address,record,bytes));cache[address]=node;cachedBytes+=bytes;
            while(cachedBytes>Budget&&order.Count>1){var last=order.Last!;order.RemoveLast();cache.Remove(last.Value.Address);cachedBytes-=last.Value.Bytes;}
            return record;
        }
    }

    private SafeFileHandle OpenRead(string name)
    {
        try{return File.OpenHandle(Path.Combine(Root,name),FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,FileOptions.RandomAccess);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){throw new InvalidDataException($"Galaxy deep pack {name} is unreadable.",error);}
    }

    /// <summary>Entry count of a verified index (caller holds the gate). Verification runs once per (length, mtime) of index.bin; the manifest is
    /// re-read with it (a restaged pack: manifest copied last). A failure is negatively cached for <see cref="RetrySeconds"/>.</summary>
    private long Verified(SafeFileHandle index,long now)
    {
        if(failedUntil.TryGetValue(IndexKey,out var until))
        {
            if(now<until)throw new InvalidDataException("Galaxy deep pack index failed recently; retried after a backoff.");
            failedUntil.Remove(IndexKey);
        }
        try
        {
            var length=RandomAccess.GetLength(index);var written=File.GetLastWriteTimeUtc(index);
            if(verified is {} known&&known.Length==length&&known.Written==written)return length/GalaxyDeepFormat.EntryBytes;
            verified=null;
            var current=ReadManifest(Root);
            if(length%GalaxyDeepFormat.EntryBytes!=0)throw new InvalidDataException("Galaxy deep pack index size is not a multiple of 24.");
            if(length/GalaxyDeepFormat.EntryBytes!=current.Blocks)throw new InvalidDataException("Galaxy deep pack index entry count differs from the manifest.");
            long blocksLength;
            using(var blocks=OpenRead(GalaxyDeepFormat.BlocksFile))blocksLength=RandomAccess.GetLength(blocks);
            if(blocksLength!=current.BlocksBytes)throw new InvalidDataException("Galaxy deep pack blocks.bin size differs from the manifest.");
            using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer=new byte[GalaxyDeepFormat.EntryBytes*43690];
            long position=0;ulong previous=0;var first=true;
            while(position<length)
            {
                var want=(int)Math.Min(buffer.Length,length-position);
                ReadExactly(index,buffer.AsSpan(0,want),position,"index.bin");
                sha.AppendData(buffer,0,want);
                for(var at=0;at<want;at+=GalaxyDeepFormat.EntryBytes)
                {
                    var entry=Decode(buffer.AsSpan(at,GalaxyDeepFormat.EntryBytes));
                    if(!first&&entry.FirstHash<=previous)throw new InvalidDataException("Galaxy deep pack index is not sorted by firstHash.");
                    if(entry.Length<=0||entry.Length>GalaxyDeepFormat.MaximumCompressed||entry.Offset<0||entry.Offset>blocksLength-entry.Length)
                        throw new InvalidDataException("Galaxy deep pack index entry points outside blocks.bin.");
                    previous=entry.FirstHash;first=false;
                }
                position+=want;
            }
            if(Convert.ToHexStringLower(sha.GetHashAndReset())!=current.IndexSha256)throw new InvalidDataException("Galaxy deep pack index sha256 does not match the manifest.");
            IndexVerifications++;
            if(current!=manifest){manifest=current;cache.Clear();order.Clear();cachedBytes=0;failedUntil.Clear();}
            verified=(length,written);
            return length/GalaxyDeepFormat.EntryBytes;
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            failedUntil[IndexKey]=now+RetrySeconds;Failures++;
            throw error as InvalidDataException??new InvalidDataException("Galaxy deep pack index is unreadable.",error);
        }
    }

    /// <summary>The last block whose firstHash &lt;= <paramref name="hash"/> (unsigned compare), or -1 below the first block.</summary>
    private static long Search(SafeFileHandle index,long count,ulong hash,out Entry found)
    {
        found=default;
        Span<byte> buffer=stackalloc byte[GalaxyDeepFormat.EntryBytes];
        long lo=0,hi=count-1,result=-1;
        while(lo<=hi)
        {
            var mid=lo+(hi-lo)/2;
            ReadExactly(index,buffer,mid*GalaxyDeepFormat.EntryBytes,"index.bin");
            var entry=Decode(buffer);
            if(entry.FirstHash<=hash){result=mid;found=entry;lo=mid+1;}else hi=mid-1;
        }
        return result;
    }

    private static Entry Decode(ReadOnlySpan<byte> data)=>new(BinaryPrimitives.ReadUInt64LittleEndian(data),(long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(data[8..]),long.MaxValue),
        (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data[16..]),int.MaxValue),BinaryPrimitives.ReadUInt32LittleEndian(data[20..]));

    private static void ReadExactly(SafeFileHandle file,Span<byte> buffer,long offset,string name)
    {
        var done=0;
        while(done<buffer.Length)
        {
            var read=RandomAccess.Read(file,buffer[done..],offset+done);
            if(read<=0)throw new InvalidDataException($"Galaxy deep pack {name} is truncated.");
            done+=read;
        }
    }

    /// <summary>One block: read, crc32 of the compressed bytes, raw DEFLATE inflate under the 8 MiB cap.</summary>
    private byte[] ReadBlock(Entry entry)
    {
        var compressed=new byte[entry.Length];
        using(var blocks=OpenRead(GalaxyDeepFormat.BlocksFile))ReadExactly(blocks,compressed,entry.Offset,"blocks.bin");
        if(GalaxyDeepFormat.Crc32(compressed)!=entry.Crc)throw new InvalidDataException("Galaxy deep pack block crc32 does not match the index.");
        using var input=new DeflateStream(new MemoryStream(compressed,false),CompressionMode.Decompress);
        using var output=new MemoryStream();
        var chunk=new byte[81920];int read;
        while((read=input.Read(chunk,0,chunk.Length))>0)
        {
            output.Write(chunk,0,read);
            if(output.Length>GalaxyDeepFormat.MaximumBlock)throw new InvalidDataException("Galaxy deep pack block exceeds its inflated bound.");
        }
        return output.ToArray();
    }

    private static ReadOnlySpan<byte> Prefix=>"{\"a\":"u8;

    /// <summary>The line of <paramref name="address"/> in an inflated block (null: absent). Lines start with {"a":digits (builder order); other
    /// lines are parsed as JSON to find "a". Only the matching line is parsed in full.</summary>
    private T? Find(byte[] block,ulong address)
    {
        var rest=block.AsSpan();var start=0;
        try
        {
            while(rest.Length>0)
            {
                var end=rest.IndexOf((byte)'\n');
                var line=end<0?rest:rest[..end];
                var lineStart=start;
                rest=end<0?[]:rest[(end+1)..];start+=end<0?line.Length:end+1;
                if(line.Length>0&&line[^1]=='\r')line=line[..^1];
                if(line.IsEmpty)continue;
                ulong? found=null;
                if(line.StartsWith(Prefix))
                {
                    var digits=line[Prefix.Length..];var n=0;ulong value=0;
                    while(n<digits.Length&&digits[n] is >=(byte)'0' and <=(byte)'9'&&n<20){value=unchecked(value*10+(ulong)(digits[n]-'0'));n++;}
                    if(n>0&&n<20&&n<digits.Length&&digits[n] is (byte)','or(byte)'}')found=value;
                }
                if(found is {} quick&&quick!=address)continue;
                using var document=JsonDocument.Parse(block.AsMemory(lineStart,line.Length),new JsonDocumentOptions{MaxDepth=32});
                var root=document.RootElement;
                if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("a",out var a)||a.ValueKind!=JsonValueKind.Number||!a.TryGetUInt64(out var key))
                    throw new InvalidDataException("Galaxy deep pack line has no system address.");
                if(key!=address)continue;
                return parse(root,address);
            }
            return null;
        }
        catch(InvalidDataException){throw;}
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException or ArgumentException)
        {throw new InvalidDataException("Galaxy deep pack block is malformed.",error);}
    }
}
