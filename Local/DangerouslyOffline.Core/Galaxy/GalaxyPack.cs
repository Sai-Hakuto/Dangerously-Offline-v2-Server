using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace DangerouslyOffline.Core.Galaxy;

/// <summary>
/// Shard key of the data-box packs (edo-body-pack/1, edo-station-pack/1; EDO-galaxy-data docs/BODY-PACK.md "Shard key"): the top 12 bits of a
/// 64-bit Fibonacci hash of the system address, three lower-case hex digits. EVIDENCE (the format's own test vectors): Sol 10477373803 → "177",
/// Shinrarta Dezhra 3932277478106 → "3a7", 0 → "000". The economy pack and the body-site sidecar keep their own key (address &amp; 0xFFF).
/// </summary>
public static class GalaxyShardKey
{
    public const ulong Multiplier=11400714819323198485UL;
    public static string Of(ulong systemAddress)=>((int)(unchecked(systemAddress*Multiplier)>>52)).ToString("x3",CultureInfo.InvariantCulture);
}

/// <summary>
/// One read-only sharded pack of the data box: manifest.json {format, shardSha256?{"xxx": sha256 of shards/xxx.json.gz}} and gzip shards
/// {format, shard, systems{"address": T}}. Shards load lazily and stay in an LRU bounded by an estimated managed size (bytes), not a shard count:
/// the game PC is memory-constrained (GALAXY-STORE.md section 5). With a shardSha256 map every shard is verified before parsing and a listed but
/// missing file is invalid; an unlisted shard means "no data". Every system key must hash to its shard. Any fault is an
/// <see cref="InvalidDataException"/>; a failed shard key is negatively cached for <see cref="RetrySeconds"/> (the next calls throw at once
/// without re-reading, re-hashing or re-parsing it), so callers that catch only InvalidData/IO/access errors stay closed and cheap.
/// Thread-safe (one lock); the parser runs under it and calls nothing else.
/// </summary>
internal sealed class GalaxyPackShards<T> where T:class
{
    internal const long MaximumManifest=8L<<20,MaximumShard=64L<<20;
    private sealed record Shard(string Key,IReadOnlyDictionary<ulong,T> Systems,long Bytes);
    private readonly Dictionary<string,LinkedListNode<Shard>> cache=new(StringComparer.Ordinal);
    private readonly LinkedList<Shard> order=new();
    private readonly object gate=new();
    private readonly IReadOnlyDictionary<string,string>? hashes;
    private readonly string shardFormat;
    private readonly Func<JsonElement,ulong,T> parse;
    private readonly Func<T,long> estimate;
    private readonly Func<long> clock;
    private readonly Dictionary<string,long> failedUntil=new(StringComparer.Ordinal);
    internal const long RetrySeconds=30;
    internal string Root{get;}
    internal long BuiltUnix{get;}
    internal long Budget{get;}
    internal long CachedBytes{get{lock(gate)return order.Sum(shard=>shard.Bytes);}}
    internal int CachedShards{get{lock(gate)return cache.Count;}}
    internal long ShardLoads{get;private set;}
    /// <summary>Shard reads that failed (each failure is then served from the negative cache until its backoff ends).</summary>
    internal long ShardFailures{get;private set;}

    private GalaxyPackShards(string root,long built,IReadOnlyDictionary<string,string>? hashes,string shardFormat,Func<JsonElement,ulong,T> parse,Func<T,long> estimate,long budget,
        Func<long> clock)
    {Root=root;BuiltUnix=built;this.hashes=hashes;this.shardFormat=shardFormat;this.parse=parse;this.estimate=estimate;Budget=budget;this.clock=clock;}

    /// <summary>Opens the pack at <paramref name="directory"/>; null when it has no manifest (not staged). An invalid manifest throws.</summary>
    internal static GalaxyPackShards<T>? TryOpen(string directory,string format,string shardFormat,Func<JsonElement,ulong,T> parse,Func<T,long> estimate,long budget,
        Func<long>? clock=null)
    {
        var root=Path.GetFullPath(directory);
        var manifest=Path.Combine(root,"manifest.json");
        if(!File.Exists(manifest))return null;
        if(new FileInfo(manifest).Length>MaximumManifest)throw new InvalidDataException("Galaxy pack manifest exceeds its bound.");
        try
        {
            using var document=JsonDocument.Parse(File.ReadAllBytes(manifest),new JsonDocumentOptions{MaxDepth=16});
            var value=document.RootElement;
            if(value.ValueKind!=JsonValueKind.Object||GalaxyJson.Text(value,"format")!=format)throw new InvalidDataException($"Galaxy pack manifest is not {format}.");
            if(value.TryGetProperty("shardCount",out var count)&&(!count.TryGetInt32(out var n)||n!=4096))throw new InvalidDataException("Galaxy pack shard count is unsupported.");
            var built=value.TryGetProperty("builtUnix",out var b)&&b.ValueKind==JsonValueKind.Number&&b.TryGetInt64(out var unix)?unix:0;
            Dictionary<string,string>? hashes=null;
            if(value.TryGetProperty("shardSha256",out var map)&&map.ValueKind!=JsonValueKind.Null)
            {
                if(map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Galaxy pack shardSha256 is not an object.");
                hashes=new(StringComparer.Ordinal);
                foreach(var item in map.EnumerateObject())
                {
                    var name=item.Name.EndsWith(".json.gz",StringComparison.Ordinal)?item.Name[..^8]:item.Name;
                    var hex=item.Value.ValueKind==JsonValueKind.String?item.Value.GetString()!:"";
                    if(name.Length!=3||!name.All(char.IsAsciiHexDigitLower)||hex.Length!=64||!hex.All(char.IsAsciiHexDigit)||hashes.Count>=4096)
                        throw new InvalidDataException("Galaxy pack shardSha256 entry is invalid.");
                    hashes[name]=hex.ToLowerInvariant();
                }
            }
            return new(root,built,hashes,shardFormat,parse,estimate,budget,clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        }
        catch(JsonException error){throw new InvalidDataException("Galaxy pack manifest is malformed.",error);}
    }

    /// <summary>
    /// The system's record when its shard is already cached, without any file read and without waiting for a shard load in progress (the
    /// replication path): true and the record (null: the shard has no such system); false when the shard is not cached or the cache is busy.
    /// </summary>
    internal bool TryPeek(ulong address,out T? record)
    {
        record=null;
        if(address is 0 or >GalaxyJson.SystemMask||!Monitor.TryEnter(gate))return false;
        try
        {
            if(!cache.TryGetValue(GalaxyShardKey.Of(address),out var node))return false;
            record=node.Value.Systems.GetValueOrDefault(address);
            return true;
        }
        finally{Monitor.Exit(gate);}
    }

    /// <summary>True when the manifest lists a sha256 per shard.</summary>
    internal bool Hashed=>hashes is not null;
    /// <summary>Every shard key of the pack (the manifest's, else the shard files present).</summary>
    internal IReadOnlyList<string> Keys()=>hashes?.Keys.Order(StringComparer.Ordinal).ToArray()
        ??(Directory.Exists(Path.Combine(Root,"shards"))?Directory.EnumerateFiles(Path.Combine(Root,"shards"),"*.json.gz").Select(path=>Path.GetFileName(path)[..^8])
            .Where(key=>key.Length==3&&key.All(char.IsAsciiHexDigitLower)).Order(StringComparer.Ordinal).ToArray():[]);

    /// <summary>One shard read, verified and parsed, without touching the cache (a background scan over the whole pack). Throws
    /// <see cref="InvalidDataException"/> for a damaged shard; an absent shard is empty.</summary>
    internal IReadOnlyDictionary<ulong,T> ReadUncached(string key)
    {
        var path=Path.Combine(Root,"shards",key+".json.gz");
        string? expected=null;
        if(hashes is not null&&!hashes.TryGetValue(key,out expected))return new Dictionary<ulong,T>();
        if(!File.Exists(path))
        {
            if(expected is not null)throw new InvalidDataException("Galaxy pack shard listed in the manifest is missing.");
            return new Dictionary<ulong,T>();
        }
        return Load(path,key,expected).Systems;
    }

    /// <summary>The system's record, or null when the pack has none. Throws <see cref="InvalidDataException"/> for a damaged shard.</summary>
    internal T? Get(ulong address)
    {
        if(address is 0 or >GalaxyJson.SystemMask)return null;
        var key=GalaxyShardKey.Of(address);
        lock(gate)
        {
            if(cache.TryGetValue(key,out var node)){order.Remove(node);order.AddFirst(node);return node.Value.Systems.GetValueOrDefault(address);}
            var now=clock();
            if(failedUntil.TryGetValue(key,out var until))
            {
                if(now<until)throw new InvalidDataException("Galaxy pack shard failed recently; retried after a backoff.");
                failedUntil.Remove(key);
            }
            var path=Path.Combine(Root,"shards",key+".json.gz");
            string? expected=null;
            if(hashes is not null&&!hashes.TryGetValue(key,out expected))return null;
            Shard shard;
            try
            {
                if(!File.Exists(path))
                {
                    if(expected is not null)throw new InvalidDataException("Galaxy pack shard listed in the manifest is missing.");
                    return null;
                }
                shard=Load(path,key,expected);ShardLoads++;
            }
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){failedUntil[key]=now+RetrySeconds;ShardFailures++;throw;}
            node=order.AddFirst(shard);cache[key]=node;
            var total=order.Sum(item=>item.Bytes);
            while(total>Budget&&order.Count>1){var last=order.Last!;order.RemoveLast();cache.Remove(last.Value.Key);total-=last.Value.Bytes;}
            return shard.Systems.GetValueOrDefault(address);
        }
    }

    private Shard Load(string path,string key,string? expected)
    {
        try
        {
            if(new FileInfo(path).Length>MaximumShard)throw new InvalidDataException("Galaxy pack shard exceeds its compressed bound.");
            var compressed=File.ReadAllBytes(path);
            if(expected is not null&&Convert.ToHexStringLower(SHA256.HashData(compressed))!=expected)throw new InvalidDataException("Galaxy pack shard sha256 does not match the manifest.");
            using var input=new GZipStream(new MemoryStream(compressed,false),CompressionMode.Decompress);
            using var buffer=new MemoryStream();
            var chunk=new byte[81920];int read;
            while((read=input.Read(chunk,0,chunk.Length))>0){buffer.Write(chunk,0,read);if(buffer.Length>MaximumShard)throw new InvalidDataException("Galaxy pack shard exceeds its decompressed bound.");}
            using var document=JsonDocument.Parse(buffer.GetBuffer().AsMemory(0,(int)buffer.Length),new JsonDocumentOptions{MaxDepth=32});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||GalaxyJson.Text(root,"format")!=shardFormat||!root.TryGetProperty("systems",out var systems)||systems.ValueKind!=JsonValueKind.Object)
                throw new InvalidDataException("Galaxy pack shard has an unsupported format.");
            if(GalaxyJson.Text(root,"shard") is {} named&&named!=key)throw new InvalidDataException("Galaxy pack shard names another key.");
            var output=new Dictionary<ulong,T>();long bytes=256;
            foreach(var item in systems.EnumerateObject())
            {
                if(!ulong.TryParse(item.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address is 0 or >GalaxyJson.SystemMask
                    ||GalaxyShardKey.Of(address)!=key||item.Value.ValueKind!=JsonValueKind.Object)
                    throw new InvalidDataException("Galaxy pack shard system key is invalid.");
                var record=parse(item.Value,address);output[address]=record;bytes+=96+estimate(record);
            }
            return new(key,output,bytes);
        }
        catch(InvalidDataException){throw;}
        catch(Exception error)when(error is JsonException or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException or ArgumentException)
        {throw new InvalidDataException("Galaxy pack shard is malformed.",error);}
    }
}
