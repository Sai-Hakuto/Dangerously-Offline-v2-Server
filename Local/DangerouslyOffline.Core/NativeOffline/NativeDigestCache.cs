using System.Globalization;
using System.IO.Compression;
using System.Text;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Prepared pages of the login digests (dailydigest_part, colonisation galaxydigest_established_part, powerplay2 galaxydigest_*_part), shared by
/// every session of the process. EVIDENCE (TEST owner login 2026-12-04): every login fetched 45 daily, 88 colonisation and 28 Powerplay pages
/// (about 134 MB) and each new session (OnlineGameHost builds a new OfflineGameData per login) rebuilt every daily page (~460-650 ms each, 20.8 s).
/// <para>A <see cref="DigestGeneration"/> is the set of pages of one digest for one set of inputs (its key: pack, digest and index hashes, pins,
/// the live hour). A page is built once per generation, by whichever session asks first (or by a background fill), and is then served as the
/// same bytes. Bodies are kept gzip-compressed (UTF-8; about 15% of the text), so all three digests cost about 20 MB, not the ~270 MB of .NET
/// strings; a page is inflated per request (a few ms).</para>
/// <para>Bounded: per digest the current generation and the last complete one (served while a newer one is filled, so a running download
/// never mixes generations: see the daily digest's per-session pin). Older generations are dropped here and freed once no session holds them.</para>
/// </summary>
internal static class NativeDigestCache
{
    /// <summary>POLICY: slots (one per digest and base key) kept at once; the least recently used is dropped. Production has one base per digest
    /// (three slots); more appear only while inputs change (a pack swap) or in tests.</summary>
    internal const int MaximumSlots=16;
    private static readonly object gate=new();
    private static readonly Dictionary<(string Digest,string Base),Slot> slots=new();
    private static long uses;
    private sealed class Slot{internal required DigestGeneration Current;internal DigestGeneration? Complete;internal long Used;}

    /// <summary>The generation of <paramref name="digest"/> with <paramref name="key"/>: the current one of its base when it has that key, else a new
    /// empty current one (the previous current stays reachable through <see cref="LastComplete"/> when it was complete).</summary>
    /// <param name="baseKey">The key without the parts that only date a generation (the daily digest's live hour); equal to the key otherwise.</param>
    /// <param name="tag">A value the generation's builder needs (the daily digest's live hour).</param>
    internal static DigestGeneration Generation(string digest,string key,int pages,string? baseKey=null,long tag=0)
    {
        baseKey??=key;
        lock(gate)
        {
            if(slots.TryGetValue((digest,baseKey),out var slot))
            {
                slot.Used=++uses;
                if(slot.Current.Key==key&&slot.Current.Pages==pages)return slot.Current;
                if(slot.Current.Complete)slot.Complete=slot.Current;
                return slot.Current=new DigestGeneration(digest,key,baseKey,pages,tag);
            }
            while(slots.Count>=MaximumSlots)slots.Remove(slots.MinBy(pair=>pair.Value.Used).Key);
            var created=new DigestGeneration(digest,key,baseKey,pages,tag);
            slots[(digest,baseKey)]=new Slot{Current=created,Used=++uses};
            return created;
        }
    }
    /// <summary>The newest complete generation of <paramref name="digest"/> with <paramref name="baseKey"/>, or null.</summary>
    internal static DigestGeneration? LastComplete(string digest,string baseKey)
    {
        lock(gate)
        {
            if(!slots.TryGetValue((digest,baseKey),out var slot))return null;
            return slot.Current.Complete?slot.Current:slot.Complete;
        }
    }
    /// <summary>Compressed bytes held by the cached generations (diagnostics and the memory test).</summary>
    internal static long CompressedBytes
    {
        get{lock(gate)return slots.Values.Sum(slot=>slot.Current.CompressedBytes+(slot.Complete is {} complete&&!ReferenceEquals(complete,slot.Current)?complete.CompressedBytes:0));}
    }
    /// <summary>Test seam: forgets every generation.</summary>
    internal static void Reset(){lock(gate)slots.Clear();}

    internal static DigestPage Prepare(string text,long? lastModified)
    {
        var plain=Encoding.UTF8.GetBytes(text);
        using var output=new MemoryStream(plain.Length/5+64);
        using(var gzip=new GZipStream(output,CompressionLevel.Fastest,leaveOpen:true))gzip.Write(plain);
        return new(output.ToArray(),plain.Length,lastModified);
    }
}

/// <summary>One prepared page: its UTF-8 body gzip-compressed, the body length and its Last-Modified (unix seconds, null: none).</summary>
internal sealed record DigestPage(byte[] Gzip,int Length,long? LastModified)
{
    /// <summary>The body text, byte for byte as it was prepared.</summary>
    internal string Text()
    {
        var plain=new byte[Length];
        using(var gzip=new GZipStream(new MemoryStream(Gzip,writable:false),CompressionMode.Decompress))gzip.ReadExactly(plain);
        return Encoding.UTF8.GetString(plain);
    }
}

/// <summary>The pages of one digest for one key. Pages are written at most once (first writer wins); reads need no lock.</summary>
internal sealed class DigestGeneration(string digest,string key,string baseKey,int pages,long tag)
{
    private readonly DigestPage?[] bodies=new DigestPage?[pages];
    private int built;private int filling;private long compressed;
    internal string Digest{get;}=digest;
    internal string Key{get;}=key;
    /// <summary>The key without the parts that only date a generation (the live hour): generations with one base differ in time only.</summary>
    internal string BaseKey{get;}=baseKey;
    internal int Pages{get;}=pages;
    /// <summary>A value of the generation's own inputs its builder needs (the daily digest: the live hour).</summary>
    internal long Tag{get;}=tag;
    internal bool Complete=>Volatile.Read(ref built)==Pages;
    internal int Built=>Volatile.Read(ref built);
    internal long CompressedBytes=>Interlocked.Read(ref compressed);
    internal DigestPage? Page(int page)=>page>=0&&page<Pages?Volatile.Read(ref bodies[page]):null;
    /// <summary>Stores a page unless one is there already; returns the stored page (the existing one on a race).</summary>
    internal DigestPage Store(int page,DigestPage body)
    {
        var existing=Interlocked.CompareExchange(ref bodies[page],body,null);
        if(existing is not null)return existing;
        Interlocked.Add(ref compressed,body.Gzip.Length);
        if(Interlocked.Increment(ref built)==Pages)
            OfflineDiagnostics.Current?.Write("info","data.authority","digest.cache.ready","A login digest generation is prepared.",new Dictionary<string,string?>
            {["digest"]=Digest,["pages"]=Pages.ToString(CultureInfo.InvariantCulture),["compressedBytes"]=CompressedBytes.ToString(CultureInfo.InvariantCulture)});
        return body;
    }
    /// <summary>Claims the generation's single background fill; false when one is running.</summary>
    internal bool TryClaimFill()=>Interlocked.CompareExchange(ref filling,1,0)==0;
    internal void ReleaseFill()=>Volatile.Write(ref filling,0);
}
