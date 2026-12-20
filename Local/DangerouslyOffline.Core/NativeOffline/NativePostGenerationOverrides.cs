using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>One RPC67 override text for a generation key and where it came from (for diagnostics only).</summary>
internal sealed record PostGenerationOverride(byte[] Text,string Source);

/// <summary>
/// Private RPC66 -> RPC67 post-generation override pack (format edo-postgen-overrides/1, built outside Git by
/// testing_tools/living-world/backend/build_postgen_overrides.py; see POSTGEN-OVERRIDES.md). Directory from env
/// <see cref="Variable"/>.
/// - captured.json: official RPC67 texts per key, verbatim (wire bytes), "[]" included. Served first.
/// - generated/XXX.json.gz (shard = key &amp; 0xFFF): generated Placeholder/NewStation arrays for colony systems no capture covers.
/// - Neither: null, and the caller answers the established "[]".
/// The manifest and captured.json are validated when the pack is opened; a generated shard is validated (manifest sha256, UTF-8,
/// JSON array, size bound, key domain) on its first use. The client must not see the text for a key change during one native cache
/// lifetime (POSTGEN-KEY-POLICY.md), so every answer is memoised for the process lifetime: a shard that fails validation answers
/// null for all its keys, permanently, and is reported once. Thread-safe (the UDP path calls under the world gate).
/// </summary>
internal sealed class NativePostGenerationOverrides
{
    internal const string Variable="EDO_POSTGEN_OVERRIDES";
    internal const string Format="edo-postgen-overrides/1";
    internal const int Shards=4096;
    internal const int MaximumTextBytes=EdServerStellarForgeMessageCodec.MaximumCatalogueTextBytes;
    private const int MaximumManifest=16*1024*1024,MaximumCaptured=64*1024*1024,MaximumShard=16*1024*1024,MaximumShardText=64*1024*1024;
    private const int MaximumEntriesPerShard=65536;
    private static readonly UTF8Encoding Strict=new(false,true);

    private readonly string root;
    private readonly IReadOnlyDictionary<ulong,byte[]> captured;
    private readonly IReadOnlyDictionary<int,string> shardHashes;
    private readonly Dictionary<int,IReadOnlyDictionary<ulong,byte[]>> loaded=[];
    private readonly Lock gate=new();
    internal string ManifestSha256{get;}
    internal int CapturedKeys=>captured.Count;
    internal int GeneratedShards=>shardHashes.Count;

    private NativePostGenerationOverrides(string root,string manifestSha256,IReadOnlyDictionary<ulong,byte[]> captured,IReadOnlyDictionary<int,string> shardHashes)
    {this.root=root;ManifestSha256=manifestSha256;this.captured=captured;this.shardHashes=shardHashes;}

    /// <summary>The pack named by <see cref="Variable"/>; null when unset or invalid (reported; every key then answers "[]").</summary>
    internal static NativePostGenerationOverrides? FromEnvironment()=>Open(Environment.GetEnvironmentVariable(Variable));

    internal static NativePostGenerationOverrides? Open(string? directory)
    {
        if(string.IsNullOrWhiteSpace(directory))return null;
        try
        {
            var pack=Load(Path.GetFullPath(directory.Trim()));
            OfflineDiagnostics.Current?.Write("info","protocol.stellarforge","postgen.pack.activated","Post-generation override pack verified.",
                new Dictionary<string,string?>{["capturedKeys"]=pack.CapturedKeys.ToString(CultureInfo.InvariantCulture),
                    ["generatedShards"]=pack.GeneratedShards.ToString(CultureInfo.InvariantCulture),["manifestSha256"]=pack.ManifestSha256[..12]});
            return pack;
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {
            OfflineDiagnostics.Current?.Write("error","protocol.stellarforge","postgen.pack.unavailable",
                "Post-generation override pack is invalid; every system answers the empty override list.",exception:error);
            return null;
        }
    }

    internal static NativePostGenerationOverrides Load(string root)
    {
        if(!Directory.Exists(root))throw new InvalidDataException("Post-generation override pack directory is missing.");
        var manifestBytes=Read(Path.Combine(root,"manifest.json"),MaximumManifest);
        using var parsed=JsonDocument.Parse(manifestBytes);var manifest=parsed.RootElement;
        if(manifest.GetProperty("format").GetString()!=Format)throw new InvalidDataException("Unsupported post-generation override pack format.");
        if(manifest.GetProperty("build").GetString()!=NativeClientBuild.FromHash(NativeClientBuild.CurrentHash).Build)
            throw new InvalidDataException("The post-generation override pack was built for a different client build.");
        if(manifest.GetProperty("maximumTextBytes").GetInt32()!=MaximumTextBytes)throw new InvalidDataException("The pack's text bound differs from the codec's.");
        var files=manifest.GetProperty("files");
        if(files.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Post-generation pack files is not an object.");
        string? capturedHash=null;var shards=new Dictionary<int,string>();
        foreach(var file in files.EnumerateObject())
        {
            var hash=file.Value.GetString()??"";
            if(hash.Length!=64||hash.Any(c=>!char.IsAsciiHexDigit(c)||char.IsAsciiLetterUpper(c)))throw new InvalidDataException("Invalid post-generation pack file hash.");
            if(file.Name=="captured.json"){capturedHash=hash;continue;}
            if(file.Name.Length!="generated/000.json.gz".Length||!file.Name.StartsWith("generated/",StringComparison.Ordinal)||!file.Name.EndsWith(".json.gz",StringComparison.Ordinal)
                ||!int.TryParse(file.Name.AsSpan(10,3),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var shard)
                ||file.Name.AsSpan(10,3).ToString()!=shard.ToString("x3",CultureInfo.InvariantCulture)||!shards.TryAdd(shard,hash))
                throw new InvalidDataException("Invalid post-generation pack file name.");
        }
        if(capturedHash is null)throw new InvalidDataException("The post-generation pack has no captured.json.");
        var capturedBytes=Read(Path.Combine(root,"captured.json"),MaximumCaptured);
        if(Convert.ToHexStringLower(SHA256.HashData(capturedBytes))!=capturedHash)throw new InvalidDataException("captured.json differs from its manifest sha256.");
        var entries=Entries(capturedBytes,null);
        return new(root,Convert.ToHexStringLower(SHA256.HashData(manifestBytes)),entries,shards);
    }

    /// <summary>The override for a key: captured, else generated, else null (answer "[]").</summary>
    internal PostGenerationOverride? Find(ulong key)
    {
        if(captured.TryGetValue(key,out var text))return new(text,"captured");
        var shard=(int)(key%Shards);
        if(!shardHashes.TryGetValue(shard,out var hash))return null;
        IReadOnlyDictionary<ulong,byte[]> entries;
        lock(gate)
        {
            if(!loaded.TryGetValue(shard,out entries!))
            {
                try
                {
                    var compressed=Read(Path.Combine(root,"generated",shard.ToString("x3",CultureInfo.InvariantCulture)+".json.gz"),MaximumShard);
                    if(Convert.ToHexStringLower(SHA256.HashData(compressed))!=hash)throw new InvalidDataException("A generated shard differs from its manifest sha256.");
                    entries=Entries(Inflate(compressed),shard);
                }
                catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException
                    or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
                {
                    // Never retried: a later success would change the answer for keys already answered "[]".
                    entries=new Dictionary<ulong,byte[]>();
                    OfflineDiagnostics.Current?.Write("error","protocol.stellarforge","postgen.shard.unavailable",
                        "A generated override shard is invalid; its systems answer the empty override list.",
                        new Dictionary<string,string?>{["shard"]=shard.ToString("x3",CultureInfo.InvariantCulture)},exception:error);
                }
                loaded[shard]=entries;
            }
        }
        return entries.TryGetValue(key,out text)?new(text,"generated"):null;
    }

    private static Dictionary<ulong,byte[]> Entries(byte[] document,int? shard)
    {
        using var parsed=JsonDocument.Parse(document,new JsonDocumentOptions{MaxDepth=8});var root=parsed.RootElement;
        if(root.GetProperty("format").GetString()!=Format)throw new InvalidDataException("Post-generation pack document has another format.");
        var map=root.GetProperty("entries");
        if(map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Post-generation entries is not an object.");
        var result=new Dictionary<ulong,byte[]>();
        foreach(var entry in map.EnumerateObject())
        {
            if(!ulong.TryParse(entry.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var key)||key>=1UL<<55
                ||key.ToString(CultureInfo.InvariantCulture)!=entry.Name||shard is {} s&&(int)(key%Shards)!=s)
                throw new InvalidDataException("Invalid post-generation key.");
            if(entry.Value.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Post-generation text is not a string.");
            var text=Strict.GetBytes(entry.Value.GetString()!);
            if(text.Length is 0 or >MaximumTextBytes)throw new InvalidDataException("Post-generation text exceeds its bound.");
            using(var array=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=16}))
                if(array.RootElement.ValueKind!=JsonValueKind.Array||array.RootElement.EnumerateArray().Any(item=>item.ValueKind!=JsonValueKind.Object))
                    throw new InvalidDataException("Post-generation text is not an array of objects.");
            if(!result.TryAdd(key,text)||result.Count>MaximumEntriesPerShard&&shard is not null)throw new InvalidDataException("Duplicate or excess post-generation keys.");
        }
        return result;
    }

    private static byte[] Inflate(byte[] compressed)
    {
        using var input=new GZipStream(new MemoryStream(compressed),CompressionMode.Decompress);
        using var output=new MemoryStream();
        var buffer=new byte[81920];int read;
        while((read=input.Read(buffer))>0)
        {
            if(output.Length+read>MaximumShardText)throw new InvalidDataException("A generated shard exceeds its bound.");
            output.Write(buffer,0,read);
        }
        return output.ToArray();
    }

    private static byte[] Read(string path,int limit)
    {
        var info=new FileInfo(path);
        if(!info.Exists)throw new InvalidDataException("A post-generation pack file is missing.");
        if(info.LinkTarget is not null)throw new InvalidDataException("Post-generation pack files must not be links.");
        if(info.Length>limit)throw new InvalidDataException("A post-generation pack file exceeds its bound.");
        return File.ReadAllBytes(path);
    }
}
