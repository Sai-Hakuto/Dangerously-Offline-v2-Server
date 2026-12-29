using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>One populated system of a digest page: the raw pack (Spansh) strings; <see cref="DailyDigestDocument"/> maps them.
/// <paramref name="DamagedMarkets"/>: the optional "damagedMarkets" member (Thargoid-war market state name, e.g. "tw_abandoned",
/// → count), written as the official "damaged_markets" object; null or empty = no member.</summary>
public sealed record DailyDigestRow(ulong Address,string Allegiance,string Government,string PrimaryEconomy,string SecondaryEconomy,string Security,
    long Population,double X,double Y,double Z,string ControllingFaction,string ControllingAllegiance,string ControllingGovernment,string State,
    IReadOnlyDictionary<string,int>? DamagedMarkets=null);
/// <summary>An unpopulated Thargoid/Guardian system the digest appends to every page.</summary>
public sealed record DailyDigestSpecial(ulong Address,string Allegiance);

/// <summary>
/// The daily-digest pages of an economy pack (digest/, "edo-daily-digest/1", built by build_daily_digest.py). The pack manifest
/// names sha256(digest/manifest.json) as "dailyDigestSha256"; that manifest names the sha256 of every page file, so every read
/// is verified. Rows are validated (address range, strictly ascending within a page, finite coordinates, nonnegative population);
/// any invalid content throws InvalidDataException. Nothing is cached here: callers bound their own caches.
/// </summary>
public sealed class DailyDigestPack
{
    public const string Format="edo-daily-digest/1",PageFormat="edo-daily-digest-page/1",SpecialFormat="edo-daily-digest-special/1";
    public const string DirectoryName="digest",ManifestName="manifest.json",SpecialName="special.json.gz";
    public const int MaximumPages=1024,MaximumPageSize=20_000,MaximumSpecial=100_000;
    public const long MaximumManifestBytes=1<<20,MaximumCompressedBytes=32L<<20,MaximumDecompressedBytes=64L<<20;
    /// <summary>Market states the "damagedMarkets" member may name (the official captured damaged_markets keys).</summary>
    public static readonly IReadOnlySet<string> DamagedMarketStates=new HashSet<string>(StringComparer.Ordinal){"tw_abandoned","tw_alert"};
    private readonly string directory;
    private readonly IReadOnlyDictionary<string,string> files;
    public int PageSize{get;}
    public int Pages{get;}
    public int Systems{get;}
    public long BuiltUnix{get;}
    /// <summary>The faction index the pages were built against (null = none); the server requires it to equal the pack's.</summary>
    public string? FactionIndexSha256{get;}

    private DailyDigestPack(string directory,IReadOnlyDictionary<string,string> files,int pageSize,int pages,int systems,long built,string? factionIndex)
    {this.directory=directory;this.files=files;PageSize=pageSize;Pages=pages;Systems=systems;BuiltUnix=built;FactionIndexSha256=factionIndex;}

    public static string PageName(int page)=>"page-"+page.ToString("000",CultureInfo.InvariantCulture)+".json.gz";

    /// <summary>Loads digest/manifest.json of <paramref name="packRoot"/> and checks it against <paramref name="expectedSha256"/> (lowercase hex).</summary>
    public static DailyDigestPack Load(string packRoot,string expectedSha256)
    {
        var directory=Path.Combine(packRoot,DirectoryName);
        var bytes=ReadBounded(Path.Combine(directory,ManifestName),MaximumManifestBytes);
        if(Convert.ToHexStringLower(SHA256.HashData(bytes))!=expectedSha256)throw new InvalidDataException("Daily digest manifest does not match the pack manifest dailyDigestSha256.");
        try
        {
            using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||EconomyPack.Text(root,"format")!=Format)throw new InvalidDataException($"Daily digest manifest is not {Format}.");
            int Int(string name,int min,int max)=>root.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out var n)&&n>=min&&n<=max?n
                :throw new InvalidDataException($"Daily digest manifest {name} is invalid.");
            var pageSize=Int("pageSize",1,MaximumPageSize);var pages=Int("pages",0,MaximumPages);var systems=Int("systems",0,MaximumPages*MaximumPageSize);
            if(systems>(long)pages*pageSize||pages>0&&systems<=(long)(pages-1)*pageSize)throw new InvalidDataException("Daily digest manifest page count does not match its system count.");
            var built=root.TryGetProperty("builtUnix",out var b)&&b.ValueKind==JsonValueKind.Number&&b.TryGetInt64(out var bu)?bu:0;
            string? factionIndex=null;
            if(root.TryGetProperty("factionIndexSha256",out var fi)&&fi.ValueKind!=JsonValueKind.Null)
                factionIndex=fi.ValueKind==JsonValueKind.String&&Hex(fi.GetString()!)?fi.GetString()!.ToLowerInvariant():throw new InvalidDataException("Daily digest manifest factionIndexSha256 is invalid.");
            if(!root.TryGetProperty("files",out var map)||map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Daily digest manifest has no files map.");
            var hashes=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var item in map.EnumerateObject())
            {
                if(hashes.Count>MaximumPages||item.Value.ValueKind!=JsonValueKind.String||!Hex(item.Value.GetString()!))throw new InvalidDataException("Daily digest manifest file entry is invalid.");
                hashes[item.Name]=item.Value.GetString()!.ToLowerInvariant();
            }
            for(var page=0;page<pages;page++)if(!hashes.ContainsKey(PageName(page)))throw new InvalidDataException("Daily digest manifest does not list every page.");
            if(!hashes.ContainsKey(SpecialName))throw new InvalidDataException("Daily digest manifest does not list the special file.");
            return new(directory,hashes,pageSize,pages,systems,built,factionIndex);
        }
        catch(JsonException error){throw new InvalidDataException("Daily digest manifest is not valid JSON.",error);}
    }

    /// <summary>The rows of one page (0 ≤ page &lt; <see cref="Pages"/>), verified against the manifest hash.</summary>
    public IReadOnlyList<DailyDigestRow> ReadPage(int page)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(page);ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(page,Pages);
        return Parse(PageName(page),PageFormat,root=>
        {
            if(!root.TryGetProperty("page",out var p)||!p.TryGetInt32(out var number)||number!=page)throw new InvalidDataException("Daily digest page number does not match its file.");
            var rows=new List<DailyDigestRow>();ulong previous=0;
            foreach(var item in Members(root,PageSize))
            {
                var address=Address(item);
                if(address<=previous)throw new InvalidDataException("Daily digest page rows are not in ascending address order.");
                previous=address;
                if(!item.TryGetProperty("population",out var pop)||!pop.TryGetInt64(out var population)||population<0)throw new InvalidDataException("Daily digest row population is invalid.");
                if(!item.TryGetProperty("coords",out var c)||c.ValueKind!=JsonValueKind.Array||c.GetArrayLength()!=3||c.EnumerateArray().Any(v=>v.ValueKind!=JsonValueKind.Number))
                    throw new InvalidDataException("Daily digest row coordinates are invalid.");
                var (x,y,z)=(c[0].GetDouble(),c[1].GetDouble(),c[2].GetDouble());
                if(!double.IsFinite(x)||!double.IsFinite(y)||!double.IsFinite(z))throw new InvalidDataException("Daily digest row coordinates are invalid.");
                Dictionary<string,int>? damaged=null;
                if(item.TryGetProperty("damagedMarkets",out var dm))
                {
                    if(dm.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Daily digest row damagedMarkets is invalid.");
                    damaged=new(StringComparer.Ordinal);
                    foreach(var state in dm.EnumerateObject())
                        if(!DamagedMarketStates.Contains(state.Name)||state.Value.ValueKind!=JsonValueKind.Number||!state.Value.TryGetInt32(out var count)||count is <1 or >4096
                            ||!damaged.TryAdd(state.Name,count))
                            throw new InvalidDataException("Daily digest row damagedMarkets entry is invalid.");
                }
                rows.Add(new(address,Text(item,"allegiance"),Text(item,"government"),Text(item,"primaryEconomy"),Text(item,"secondaryEconomy"),Text(item,"security"),
                    population,x,y,z,Text(item,"controllingFaction"),Text(item,"controllingAllegiance"),Text(item,"controllingGovernment"),Text(item,"state"),damaged));
            }
            if(page<Pages-1&&rows.Count!=PageSize||rows.Count==0)throw new InvalidDataException("Daily digest page has the wrong number of rows.");
            return rows;
        });
    }

    /// <summary>The special (unpopulated Thargoid/Guardian) rows, verified against the manifest hash.</summary>
    public IReadOnlyList<DailyDigestSpecial> ReadSpecial()=>Parse(SpecialName,SpecialFormat,root=>
    {
        var rows=new List<DailyDigestSpecial>();var seen=new HashSet<ulong>();
        foreach(var item in Members(root,MaximumSpecial))
        {
            var address=Address(item);
            if(!seen.Add(address))throw new InvalidDataException("Daily digest special rows repeat an address.");
            rows.Add(new(address,Text(item,"allegiance")));
        }
        return rows;
    });

    private T Parse<T>(string name,string format,Func<JsonElement,T> parse)
    {
        if(!files.TryGetValue(name,out var expected))throw new InvalidDataException("Daily digest file is not listed in its manifest.");
        var compressed=ReadBounded(Path.Combine(directory,name),MaximumCompressedBytes);
        if(Convert.ToHexStringLower(SHA256.HashData(compressed))!=expected)throw new InvalidDataException("Daily digest file sha256 does not match its manifest.");
        byte[] bytes;
        using(var input=new MemoryStream(compressed,false))using(var gzip=new GZipStream(input,CompressionMode.Decompress))using(var output=new MemoryStream())
        {
            var buffer=new byte[81920];int read;
            while((read=gzip.Read(buffer,0,buffer.Length))>0)
            {
                if(output.Length+read>MaximumDecompressedBytes)throw new InvalidDataException("Daily digest file exceeds its decompressed bound.");
                output.Write(buffer,0,read);
            }
            bytes=output.ToArray();
        }
        try
        {
            using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||EconomyPack.Text(root,"format")!=format)throw new InvalidDataException($"Daily digest file is not {format}.");
            return parse(root);
        }
        catch(JsonException error){throw new InvalidDataException("Daily digest file is not valid JSON.",error);}
        catch(InvalidOperationException error){throw new InvalidDataException("Daily digest file has a mistyped member.",error);}
        catch(FormatException error){throw new InvalidDataException("Daily digest file has a malformed number.",error);}
    }
    private static IEnumerable<JsonElement> Members(JsonElement root,int maximum)
    {
        if(!root.TryGetProperty("systems",out var list)||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>maximum)throw new InvalidDataException("Daily digest systems array is invalid.");
        foreach(var item in list.EnumerateArray())
            yield return item.ValueKind==JsonValueKind.Object?item:throw new InvalidDataException("Daily digest row is not an object.");
    }
    private static ulong Address(JsonElement item)=>item.TryGetProperty("address",out var a)&&a.ValueKind==JsonValueKind.Number&&a.TryGetUInt64(out var address)
        &&address is >0 and <=FactionIdentity.SystemMask?address:throw new InvalidDataException("Daily digest row address is invalid.");
    private static string Text(JsonElement item,string name)
    {
        var value=EconomyPack.Text(item,name);
        return value.Length<=256?value:throw new InvalidDataException("Daily digest row text exceeds its bound.");
    }
    private static bool Hex(string value)=>value.Length==64&&value.All(char.IsAsciiHexDigit);
    private static byte[] ReadBounded(string path,long maximum)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length>maximum)throw new InvalidDataException($"Daily digest file exceeds its bound: {Path.GetFileName(path)}.");
        var bytes=new byte[file.Length];file.ReadExactly(bytes);return bytes;
    }
}

/// <summary>
/// The GET /2.0/elite/starsystem/dailydigest_part body: {"systems":{"&lt;address&gt;":{...}}} (see DAILY-DIGEST.md).
/// PROVEN from captured official pages joined with the pack: the enum tables below and the member order/types; the internal
/// coordinate frame (Sol-relative light years + <see cref="CoordinateOffset"/>); the minimal Thargoid/Guardian entries appended to every page.
/// LOCAL POLICY: <see cref="DevelopmentLevel"/>, <see cref="StandardOfLiving"/>, <see cref="SystemValue"/>, <see cref="TechLevel"/> (neutral
/// constants: the pack has no source), <see cref="SecurityLevel"/> (one value inside each captured band), starsystem_id = the address,
/// tw_rescueMarket false, oldMinorFactionIDs [], unknown names → 0 / null, minorfactionId = the controlling faction's
/// <see cref="FactionIdentity"/> id (0 without a controller).
/// </summary>
public static class DailyDigestDocument
{
    /// <summary>Allegiance code (<see cref="StarsystemDocumentBuilder.Code"/>) → digest factionId (138,714 joined systems; Thargoid 9 / Guardian 11 from the minimal entries).</summary>
    public static readonly IReadOnlyDictionary<string,int> AllegianceIds=new Dictionary<string,int>(StringComparer.Ordinal)
        {["empire"]=2,["federation"]=3,["independent"]=4,["alliance"]=5,["thargoid"]=9,["pilotsfederation"]=10,["guardian"]=11};
    /// <summary>Government code → governmentId (captured join; 2, 4 and 14 were never observed).</summary>
    public static readonly IReadOnlyDictionary<string,int> GovernmentIds=new Dictionary<string,int>(StringComparer.Ordinal)
        {["anarchy"]=1,["democracy"]=3,["corporate"]=5,["communism"]=6,["feudal"]=7,["dictatorship"]=8,["theocracy"]=9,["cooperative"]=10,
         ["patronage"]=11,["confederacy"]=12,["prisoncolony"]=13,["prison"]=15};
    /// <summary>Economy code → economies id (captured join; other economies were never observed in a system digest).</summary>
    public static readonly IReadOnlyDictionary<string,int> EconomyIds=new Dictionary<string,int>(StringComparer.Ordinal)
        {["extraction"]=2,["agriculture"]=3,["industrial"]=4,["service"]=5,["hightech"]=6,["refinery"]=7,["military"]=8,["terraforming"]=12,["tourism"]=20,["colony"]=22};
    /// <summary>Digest x/y/z = pack (Sol-relative) coordinates + this offset (exact for 123,051 of 138,714 joined systems, the rest within 0.03 ly).</summary>
    public static readonly (double X,double Y,double Z) CoordinateOffset=(49985,40985,24105);
    public const int DevelopmentLevel=50,StandardOfLiving=50,SystemValue=50,TechLevel=50;
    /// <summary>Captured securityLevel bands: Low &lt; 40, Medium 40..79, High ≥ 80.</summary>
    public const int LowSecurity=20,MediumSecurity=60,HighSecurity=100;

    public static int SecurityLevel(string security)=>StarsystemDocumentBuilder.Code(security) switch{"high"=>HighSecurity,"medium"=>MediumSecurity,_=>LowSecurity};
    /// <summary>Controlling-faction state as the digest writes it: lowercase letters, "" for none/expansion/retreat (official "" for 97% of pack Expansion).</summary>
    public static string State(string state)=>StarsystemDocumentBuilder.Code(state) switch
    {
        "" or "none" or "expansion" or "retreat"=>"",
        var code=>StarsystemDocumentBuilder.WireState(code),
    };
    /// <summary>The controlling faction's allegiance first (99.1% agreement), then the system's; 0 when neither is known.</summary>
    public static int FactionId(DailyDigestRow row)=>Lookup(AllegianceIds,row.ControllingAllegiance)??Lookup(AllegianceIds,row.Allegiance)??0;
    public static int GovernmentId(DailyDigestRow row)=>Lookup(GovernmentIds,row.ControllingGovernment)??Lookup(GovernmentIds,row.Government)??0;
    public static int? EconomyId(string economy)=>Lookup(EconomyIds,economy);
    private static int? Lookup(IReadOnlyDictionary<string,int> table,string value)=>table.TryGetValue(StarsystemDocumentBuilder.Code(value),out var id)?id:null;

    /// <summary>
    /// Writes one page: the rows in order, then every Thargoid/Guardian special whose address is not a row of this page.
    /// <paramref name="minorFaction"/> gives the controlling faction's id for a row with a controller. <paramref name="security"/> (null: none) may
    /// replace a row's securityLevel with a non-null result: the 337337 level of an anarchy-controlled system (NativeSecurityLevels).
    /// </summary>
    public static string Write(IReadOnlyList<DailyDigestRow> rows,IReadOnlyList<DailyDigestSpecial> specials,Func<DailyDigestRow,ulong> minorFaction,
        Func<DailyDigestRow,int?>? security=null)
        =>WritePage(rows,specials,row=>(row.ControllingFaction.Length>0?minorFaction(row):0,null),security);

    /// <summary>Resolve the controller and the optional 4.5 faction map together so both use the same identity assignment.</summary>
    internal static string WritePage(IReadOnlyList<DailyDigestRow> rows,IReadOnlyList<DailyDigestSpecial> specials,
        Func<DailyDigestRow,(ulong Controller,IReadOnlyDictionary<ulong,string>? Members)> identify,Func<DailyDigestRow,int?>? security)
    {
        var buffer=new ArrayBufferWriter<byte>(rows.Count*400+specials.Count*64+64);
        using(var writer=new Utf8JsonWriter(buffer,new JsonWriterOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))
        {
            writer.WriteStartObject();writer.WriteStartObject("systems");
            var written=new HashSet<ulong>();
            foreach(var row in rows)
            {
                if(!written.Add(row.Address))throw new InvalidDataException("Daily digest page repeats an address.");
                var address=row.Address.ToString(CultureInfo.InvariantCulture);
                writer.WriteStartObject(address);
                writer.WriteNumber("factionId",FactionId(row));
                var (controller,members)=identify(row);
                writer.WriteNumber("minorfactionId",controller);
                writer.WriteNumber("governmentId",GovernmentId(row));
                writer.WriteNumber("developmentLevel",DevelopmentLevel);writer.WriteNumber("standardOfLiving",StandardOfLiving);
                writer.WriteNumber("population",row.Population);
                writer.WriteNumber("systemValue",SystemValue);writer.WriteNumber("techLevel",TechLevel);
                writer.WriteStartArray("economies");writer.WriteNumberValue(EconomyId(row.PrimaryEconomy)??0);
                if(EconomyId(row.SecondaryEconomy) is {} secondary)writer.WriteNumberValue(secondary);else writer.WriteNullValue();
                writer.WriteEndArray();
                writer.WriteString("state",State(row.State));
                writer.WriteString("starsystem_id",address);writer.WriteNumber("systemAddr",row.Address);
                writer.WriteBoolean("tw_rescueMarket",false);writer.WriteStartArray("oldMinorFactionIDs");writer.WriteEndArray();
                writer.WriteNumber("x",row.X+CoordinateOffset.X);writer.WriteNumber("y",row.Y+CoordinateOffset.Y);writer.WriteNumber("z",row.Z+CoordinateOffset.Z);
                // Captured member order: damaged_markets (only when present) sits between z and securityLevel.
                if(row.DamagedMarkets is {Count:>0} damaged)
                {
                    writer.WriteStartObject("damaged_markets");
                    foreach(var (state,count) in damaged.OrderBy(pair=>pair.Key,StringComparer.Ordinal))writer.WriteNumber(state,count);
                    writer.WriteEndObject();
                }
                // 4.5 captures: string-valued object keyed by decimal faction id, [] for a system with no factions.
                if(members is not null)
                {
                    if(members.Count==0){writer.WriteStartArray("factions");writer.WriteEndArray();}
                    else
                    {
                        writer.WriteStartObject("factions");
                        foreach(var (id,name) in members)writer.WriteString(id.ToString(CultureInfo.InvariantCulture),name);
                        writer.WriteEndObject();
                    }
                }
                writer.WriteNumber("securityLevel",security?.Invoke(row)??SecurityLevel(row.Security));
                writer.WriteEndObject();
            }
            foreach(var special in specials)
            {
                // Captured minimal entries are Thargoid (9) or Guardian (11) only.
                if(Lookup(AllegianceIds,special.Allegiance) is not ({} id and (9 or 11))||!written.Add(special.Address))continue;
                writer.WriteStartObject(special.Address.ToString(CultureInfo.InvariantCulture));
                writer.WriteNumber("factionId",id);writer.WriteNumber("governmentId",0);writer.WriteNumber("securityLevel",0);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
