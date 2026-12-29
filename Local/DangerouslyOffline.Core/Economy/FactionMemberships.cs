using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>4.5 Criminal Records needs every present faction. The faction index records homes, not membership.
/// The optional application resource is built for one digest. Keep names, since the active pack and pins decide ids.</summary>
internal sealed class FactionMemberships
{
    internal const string FileName="faction-memberships.json.gz",Format="edo-faction-memberships/1";
    private const int MaxCompressed=16<<20,MaxBytes=64<<20,MaxSystems=350_000,MaxNames=2_000_000,MaxPerSystem=64;
    private readonly Dictionary<ulong,ImmutableArray<string>> systems;
    internal string DailyDigestSha256{get;}
    internal string Key{get;}
    internal int Count=>systems.Count;

    private FactionMemberships(Dictionary<ulong,ImmutableArray<string>> systems,string digest,string key)
    {
        this.systems=systems;DailyDigestSha256=digest;Key=key;
    }

    internal bool Matches(string? digest,int count)=>DailyDigestSha256==digest&&systems.Count==count;
    internal bool TryGet(ulong address,out ImmutableArray<string> names)=>systems.TryGetValue(address,out names);

    internal static FactionMemberships Load(string path)
    {
        using var input=File.OpenRead(path);
        if(input.Length is <18 or >MaxCompressed)throw new InvalidDataException("Invalid faction membership file length.");
        var bytes=new byte[input.Length];input.ReadExactly(bytes);
        return Parse(bytes);
    }

    internal static FactionMemberships Parse(byte[] compressed)
    {
        if(compressed.Length is <18 or >MaxCompressed)throw new InvalidDataException("Invalid faction membership file length.");
        // The builder emits a single gzip member. Bound its advertised length before allocating and verify it against the stream.
        var length=BinaryPrimitives.ReadUInt32LittleEndian(compressed.AsSpan(compressed.Length-4));
        if(length is 0 or >MaxBytes)throw new InvalidDataException("Invalid faction membership content length.");
        var bytes=new byte[length];
        using(var gzip=new GZipStream(new MemoryStream(compressed,false),CompressionMode.Decompress))
        {
            gzip.ReadExactly(bytes);
            if(gzip.ReadByte()!=-1)throw new InvalidDataException("Unexpected additional faction membership data.");
        }
        // A streaming JSON reader avoids a second full DOM. Pool repeated names locally, never in the process string intern table.
        var reader=new Utf8JsonReader(bytes);
        var systems=new Dictionary<ulong,ImmutableArray<string>>();
        var names=new HashSet<string>(StringComparer.Ordinal);
        var row=new List<string>();
        string? format=null,digest=null;
        var count=0;var seenSystems=false;
        Require(ref reader,JsonTokenType.StartObject);
        while(reader.Read()&&reader.TokenType==JsonTokenType.PropertyName)
        {
            if(reader.ValueTextEquals("format"u8)&&format is null)
            {
                Require(ref reader,JsonTokenType.String);format=reader.GetString();
            }
            else if(reader.ValueTextEquals("dailyDigestSha256"u8)&&digest is null)
            {
                Require(ref reader,JsonTokenType.String);digest=reader.GetString();
            }
            else if(reader.ValueTextEquals("systems"u8)&&!seenSystems)
            {
                seenSystems=true;
                Require(ref reader,JsonTokenType.StartObject);
                while(reader.Read()&&reader.TokenType==JsonTokenType.PropertyName)
                {
                    if(systems.Count>=MaxSystems||reader.ValueSpan.Length is 0 or >17||reader.ValueSpan[0]==(byte)'0'||
                       !ulong.TryParse(reader.ValueSpan,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||
                       address is 0 or >FactionIdentity.SystemMask)
                        throw new InvalidDataException("Invalid faction membership address.");
                    Require(ref reader,JsonTokenType.StartArray);row.Clear();
                    while(reader.Read()&&reader.TokenType==JsonTokenType.String)
                    {
                        if(row.Count>=MaxPerSystem||++count>MaxNames||reader.ValueSpan.Length>1536)
                            throw new InvalidDataException("Faction membership bounds exceeded.");
                        var name=reader.GetString()!;
                        if(string.IsNullOrWhiteSpace(name)||name=="*"||name.Length>256||name.Any(char.IsControl)||row.Contains(name))
                            throw new InvalidDataException("Invalid or repeated faction name.");
                        if(!names.TryGetValue(name,out var canonical)){canonical=name;names.Add(name);}
                        row.Add(canonical);
                    }
                    if(reader.TokenType!=JsonTokenType.EndArray||!systems.TryAdd(address,[..row]))
                        throw new InvalidDataException("Invalid or repeated faction membership row.");
                }
                if(reader.TokenType!=JsonTokenType.EndObject)throw new InvalidDataException("Invalid faction membership systems.");
            }
            else throw new InvalidDataException("Unexpected or repeated faction membership property.");
        }
        if(reader.TokenType!=JsonTokenType.EndObject||reader.Read()||format!=Format||digest is not {Length:64}||
            !digest.All(char.IsAsciiHexDigit)||systems.Count==0)
            throw new InvalidDataException("Invalid faction membership document.");
        return new(systems,digest.ToLowerInvariant(),Convert.ToHexStringLower(SHA256.HashData(compressed)));
    }

    private static void Require(ref Utf8JsonReader reader,JsonTokenType token)
    {
        if(!reader.Read()||reader.TokenType!=token)throw new InvalidDataException("Unexpected faction membership token.");
    }
}
