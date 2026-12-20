using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// ARX store thumbnails: GET /2.0/elite/media/image?cmdrId=&amp;file=global/textures/LiveryStore/...dds&amp;raw=1 (captured request shape,
/// 185 official answers for 76 files, all <c>image/dds</c>; the decoded bodies are plain DDS and identical across sessions). Every captured
/// file is a featured-page <c>homepage_background_icon</c> path (folders Bundle, Carousel, Square, Transparent_Small); catalogue items carry
/// no media path (their store previews are rendered by the client).
/// <para>Served from a PRIVATE local cache staged into the workspace by stage_reference_docs.py (--only store/media):
/// <c>native-resources/media/manifest.json</c> = {format:"edo-store-media/1", images:{file:{file:"&lt;sha256&gt;.dds", sha256, length}}} next to
/// the hash-named bodies. The manifest is re-read on every request (hot reload); each body is checked for length, sha256 and the DDS magic.
/// A valid request for a file that is not staged answers 404 in the local error shape (no official miss was captured), never 501.</para>
/// </summary>
internal sealed class NativeStoreMedia(string workspace)
{
    internal const string Path="/2.0/elite/media/image",Format="edo-store-media/1",Prefix="global/textures/LiveryStore/",ContentType="image/dds";
    private const int MaximumManifest=1024*1024,MaximumImage=16*1024*1024,MaximumImages=4096,MaximumFile=256;
    private readonly string root=System.IO.Path.Combine(System.IO.Path.GetFullPath(workspace),"native-resources","media");

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path!=Path)return null;
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        if(query.TryGetValue("raw",out var raw)&&raw!="1")throw new NativeDataException(400,"Invalid native media selection.");
        var file=NativeProfileData.Field(query,"file");
        if(!ValidFile(file))throw new NativeDataException(400,"Invalid native media file.");
        // The transport unescapes %XX only; a client that form-encodes the captured space as '+' still finds the file.
        var entries=Entries();
        var entry=entries.GetValueOrDefault(file)??(file.Contains('+')?entries.GetValueOrDefault(file.Replace('+',' ')):null)
            ??throw Missing(file,entries.Count==0?"nothing-staged":"not-staged");
        byte[] content;
        try{content=ReadBounded(System.IO.Path.Combine(root,entry.File),MaximumImage);}
        catch(Exception error)when(error is InvalidDataException or UnauthorizedAccessException or IOException)
        {throw Missing(file,"unreadable");}
        if(content.Length!=entry.Length||Convert.ToHexStringLower(SHA256.HashData(content))!=entry.Sha256||!IsDds(content))
            throw Missing(file,"damaged"); // a damaged cache entry is treated as absent
        return NativeDataReply.Bytes(content,ContentType);
    }

    private readonly object reportedGate=new();
    private readonly HashSet<string> reported=new(StringComparer.Ordinal);
    /// <summary>
    /// The 404 of a valid request for a file the cache cannot serve, logged once per file as media.image.missing with the requested path (a game texture
    /// path, already validated by <see cref="ValidFile"/>) and the reason. The 337337/337764 smoke tests saw these 404s without a file name
    /// (COMPATIBILITY-2026-12-13.md), so which thumbnail to stage could not be told. The answer stays 404: the store kept working through them, and no
    /// official miss of this route was captured (the 204 miss belongs to media/image_dxt_convert).
    /// </summary>
    private NativeDataException Missing(string file,string reason)
    {
        bool first;
        lock(reportedGate)first=reported.Count<512&&reported.Add(file);
        if(first)OfflineDiagnostics.Current?.Write("warning","resources.media","media.image.missing",
            "A store thumbnail the client asked for is not in the staged media cache; answered 404.",new Dictionary<string,string?>{["file"]=file,["reason"]=reason});
        return new NativeDataException(404,"Unknown native media file.");
    }

    /// <summary>A store texture path: the captured LiveryStore prefix, .dds, printable ASCII without traversal (a captured name has a space; '+' may encode it).</summary>
    internal static bool ValidFile(string file)=>file.Length is >0 and <=MaximumFile&&file.StartsWith(Prefix,StringComparison.Ordinal)
        &&file.EndsWith(".dds",StringComparison.OrdinalIgnoreCase)&&!file.Contains("..",StringComparison.Ordinal)&&!file.Contains("//",StringComparison.Ordinal)
        &&file.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.' or '/' or ' ' or '+');
    internal static bool IsDds(ReadOnlySpan<byte> content)=>content.Length>=128&&content[..4].SequenceEqual("DDS "u8);

    internal sealed record Entry(string File,string Sha256,int Length);

    /// <summary>The staged media manifest (empty when nothing is staged). A malformed manifest serves nothing.</summary>
    private Dictionary<string,Entry> Entries()
    {
        var manifest=System.IO.Path.Combine(root,"manifest.json");
        if(!File.Exists(manifest))return new(StringComparer.Ordinal);
        try{using var document=JsonDocument.Parse(ReadBounded(manifest,MaximumManifest));return Parse(document.RootElement);}
        catch(Exception error)when(error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            OfflineDiagnostics.Current?.Write("error","resources.media","media.manifest.rejected","The local store media manifest is invalid; no thumbnails are served.",exception:error);
            return new(StringComparer.Ordinal);
        }
    }
    internal static Dictionary<string,Entry> Parse(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||root.EnumerateObject().Any(member=>member.Name is not("format" or "images"))
            ||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format
            ||!root.TryGetProperty("images",out var images)||images.ValueKind!=JsonValueKind.Object||images.EnumerateObject().Count()>MaximumImages)
            throw new InvalidDataException("Invalid local store media manifest.");
        var entries=new Dictionary<string,Entry>(StringComparer.Ordinal);
        foreach(var image in images.EnumerateObject())
        {
            var value=image.Value;
            if(!ValidFile(image.Name)||value.ValueKind!=JsonValueKind.Object
                ||!value.TryGetProperty("file",out var file)||file.ValueKind!=JsonValueKind.String
                ||!value.TryGetProperty("sha256",out var sha)||sha.ValueKind!=JsonValueKind.String
                ||!value.TryGetProperty("length",out var length)||!length.TryGetInt32(out var bytes)||bytes is <128 or >MaximumImage)
                throw new InvalidDataException("Invalid local store media entry.");
            var hash=sha.GetString()!;
            if(hash.Length!=64||!hash.All(c=>char.IsAsciiHexDigitLower(c)||char.IsAsciiDigit(c))||file.GetString()!=hash+".dds"||!entries.TryAdd(image.Name,new(hash+".dds",hash,bytes)))
                throw new InvalidDataException("Invalid local store media entry.");
        }
        return entries;
    }
    private static byte[] ReadBounded(string path,int maximum)
    {
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("A local store media file cannot use a filesystem link.");
        using FileStream source=new(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(source.Length is 0||source.Length>maximum)throw new InvalidDataException("Invalid local store media size.");
        var content=new byte[checked((int)source.Length)];source.ReadExactly(content);return content;
    }
}
