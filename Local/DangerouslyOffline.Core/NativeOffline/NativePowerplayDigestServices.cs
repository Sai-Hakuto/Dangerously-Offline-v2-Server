using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// Stable-host owner of the Powerplay galaxy digests and, while a Powerplay pack is active, of powers/list (see POWERPLAY-PACK.md).
/// The galaxy map draws Powerplay territories client-side from these three login reads; no further powerplay2 request follows.
/// - Pack: directory from the constructor, normally env <see cref="Variable"/>; unset, "" or invalid → no pack (fail-closed).
/// - No pack: page 0 → 200 {"systems":[],"lastModified":now}, later pages → 204 (the former hot-module answer); powers/list
///   falls through to the reference library.
/// - Pack: each page is the verified official body served verbatim (official pagination, row counts and per-page lastModified),
///   then 204 past the last page; powers/list is the pack's catalogue, so every digest power_id exists in the served catalogue.
/// - powers/list from any source (pack, shared definition, reference library) is served with its powerplay.lastTick / nextTick rolled
///   to the current weekly turn (<see cref="RollTicks(string,long)"/>); every other byte stays as captured.
/// - Conditional read: page 0 with If-Modified-Since equal to page 0's lastModified → 304 (empty). Any other date, a malformed
///   date or any other page → 200. Equality (not "older or equal") keeps a client cache from another server authoritative only
///   when it is exactly this pack's generation.
/// - pageNumber absent → 0; not a decimal UInt32 or above <see cref="MaximumPages"/> → 400.
/// The whole pack (hashes, structure, power-id coherence, catalogue rules) is validated before anything from it is served; a
/// content error disables it for the process lifetime, a transient read failure is retried after <see cref="RetrySeconds"/>.
/// Dispatch is serialized by OfflineGameData, so no locking is needed.
/// </summary>
internal sealed class NativePowerplayDigestServices
{
    internal const string Variable="EDO_POWERPLAY_PACK";
    internal const string Format="edo-powerplay-pack/1";
    internal const string SystemData="/2.0/elite/powerplay2/galaxydigest_systemdata_part";
    internal const string Score="/2.0/elite/powerplay2/galaxydigest_score_part";
    internal const string Powers="/2.0/elite/powerplay2/powers/list";
    internal const string IfModifiedSinceField=NativeConditionalRequest.IfModifiedSinceField;
    internal const uint MaximumPages=1024;
    internal const long RetrySeconds=30;
    private const int MaximumManifest=1024*1024,MaximumFile=32*1024*1024;
    private const long MaximumTotal=512L*1024*1024;

    private readonly string? root;
    private readonly Func<long> clock;
    private PowerplayPack? pack;
    private bool refused;private long nextAttempt=long.MinValue;private string? reported;
    internal int PackLoads{get;private set;}

    /// <param name="packDirectory">Powerplay pack root; null or "" disables.</param>
    internal NativePowerplayDigestServices(string? packDirectory,Func<long> clock)
    {
        root=string.IsNullOrWhiteSpace(packDirectory)?null:Path.GetFullPath(packDirectory.Trim());
        this.clock=clock;
    }
    internal static NativePowerplayDigestServices FromEnvironment(Func<long> clock)=>new(Environment.GetEnvironmentVariable(Variable),clock);

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path is not (SystemData or Score or Powers))return null;
        if(path==Powers)
        {
            // Without an active pack the reference library (or its documented gap) answers, exactly as before.
            if(Active() is not {} active)return null;
            NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
            return Serve(active,active.PowersFile) is {} served?Rolled(served):null;
        }
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        uint page=0;
        if(query.TryGetValue("pageNumber",out var text)&&(!uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out page)||page>MaximumPages))
            throw new NativeDataException(400,"Invalid Powerplay digest page.");
        if(Active() is not {} current)
            // 3464C40 stops the native page task on HTTP 204; 1417BC0/1417230 accept an empty systems array on page 0.
            return page==0?new(200,"{\"systems\":[],\"lastModified\":"+clock().ToString(CultureInfo.InvariantCulture)+"}"):NoContent;
        var pages=path==SystemData?current.SystemData:current.Score;
        if(page>=pages.Count)return NoContent;
        var selected=pages[(int)page];
        if(page==0&&query.TryGetValue(IfModifiedSinceField,out var since)&&HttpDate(since) is {} date&&date==selected.LastModified)
            return new(304,"",selected.LastModified);
        return Serve(current,selected)??NoContent;
    }

    private static NativeDataReply NoContent=>new(204,"");

    /// <summary>A powers/list reply with its weekly ticks rolled to this service's clock (<see cref="RollTicks(string,long)"/>).</summary>
    internal NativeDataReply Rolled(NativeDataReply reply)=>reply.Status==200&&reply.Binary is null?reply with{Payload=RollTicks(reply.Payload,clock())}:reply;

    /// <summary>
    /// Rewrites only the top-level powerplay.lastTick and powerplay.nextTick numbers of a powers/list body: lastTick becomes the tick that
    /// started the current weekly turn (Thursday 07:00 UTC, <see cref="NativePowerplayAssignments.TurnStart"/>) and nextTick the following
    /// one, so lastTick &lt;= now &lt; nextTick. EVIDENCE: the client decodes both as uint64 (powers-schema-evidence.md); OBSERVED (owner):
    /// with the captured (frozen) pair, whose nextTick lies in the past, every login reported that a new political cycle is being prepared.
    /// Both numbers are spliced in place, so member order, number formats, whitespace and string escapes elsewhere stay byte-identical.
    /// A body without a powerplay object, or a tick that is absent or not a uint64, stays unchanged there. powers/list carries no
    /// Last-Modified and is never revalidated (<see cref="NativeConditionalRequest.Forwards"/>), so no validator has to change with it.
    /// </summary>
    internal static string RollTicks(string body,long now)
    {
        var bytes=Encoding.UTF8.GetBytes(body);
        var offset=bytes.AsSpan().StartsWith("\uFEFF"u8)?3:0;   // a UTF-8 BOM decoded into the string
        var lastTick=NativePowerplayAssignments.TurnStart(now);
        var edits=new List<(int Start,int Length,long Value)>();
        try
        {
            var reader=new Utf8JsonReader(bytes.AsSpan(offset));
            while(reader.Read())
            {
                if(reader.TokenType!=JsonTokenType.PropertyName||reader.CurrentDepth!=1||!reader.ValueTextEquals("powerplay"u8))continue;
                if(!reader.Read()||reader.TokenType!=JsonTokenType.StartObject)continue;
                while(reader.Read()&&reader.CurrentDepth>1)
                {
                    if(reader.TokenType!=JsonTokenType.PropertyName||reader.CurrentDepth!=2)continue;
                    long? value=reader.ValueTextEquals("lastTick"u8)?lastTick:reader.ValueTextEquals("nextTick"u8)?lastTick+NativePowerplayAssignments.TurnSeconds:null;
                    if(!reader.Read()||value is null||reader.TokenType!=JsonTokenType.Number||!reader.TryGetUInt64(out _))continue;
                    edits.Add((offset+(int)reader.TokenStartIndex,reader.ValueSpan.Length,value.Value));
                }
            }
        }
        catch(JsonException){return body;}   // not reached for a served body: every source validated its document as JSON
        if(edits.Count==0)return body;
        var output=new MemoryStream(bytes.Length+8);var position=0;
        foreach(var (start,length,value) in edits)
        {
            output.Write(bytes,position,start-position);
            output.Write(Encoding.ASCII.GetBytes(value.ToString(CultureInfo.InvariantCulture)));
            position=start+length;
        }
        output.Write(bytes,position,bytes.Length-position);
        return Encoding.UTF8.GetString(output.GetBuffer(),0,(int)output.Length);
    }

    private NativeDataReply? Serve(PowerplayPack active,PackFile file)
    {
        try{return new(200,ReadVerified(active.Root,file),file.LastModified);}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            // A file changed or vanished after validation: drop the whole pack (never serve half of it) and re-verify later.
            Report("A Powerplay pack file could not be served; the pack is re-verified after a backoff.",error);
            Verified.TryRemove(new KeyValuePair<string,PowerplayPack>(active.Root,active));
            pack=null;nextAttempt=clock()+RetrySeconds;return null;
        }
    }

    /// <summary>
    /// The world event of the active pack generation (NEWS-STATS.md section 5; the pack is static, so a new generation is the only Powerplay
    /// change there is). Null until the client's login reads activated the pack (this never loads it).
    /// </summary>
    /// <summary>
    /// Whether the served powers/list names this power: only with an active pack (the fallback reference catalogue has one authored power whose id
    /// is no official power). NativePowerplayAssignments treats a pledge to a power outside the served catalogue as no pledge.
    /// </summary>
    internal bool Serves(uint powerId)=>powerId!=0&&Active()?.PowerIds.Contains(powerId)==true;
    /// <summary>The active pack catalogue's power rank table (NativePowerplayRanks); null without an active pack (nobody is served as pledged).</summary>
    internal NativePowerplayRanks.Table? RankTable()=>Active()?.RankTable;
    /// <summary>The served catalogue's S1 members (commodities per power, hand-in merits, microresource lists); null without an active pack.</summary>
    internal NativePowerplayCatalogue? Catalogue()=>Active()?.Catalogue;
    internal WorldEvent? Snapshot(long now)=>pack is {} active
        ?WorldEventSources.PowerplaySnapshot(active.ManifestSha256,active.SystemData.FirstOrDefault()?.LastModified??now,now):null;
    private PowerplayPack? Active()
    {
        if(pack is not null||refused||root is null)return pack;
        if(clock()<nextAttempt)return null;
        PackLoads++;
        try
        {
            pack=Shared(root)??PowerplayPack.Load(root);
            Verified[root]=pack;
            OfflineDiagnostics.Current?.Write("info","data.authority","powerplay.pack.activated","Powerplay pack verified; digests and powers/list are served from it.",
                new Dictionary<string,string?>{["systemDataPages"]=pack.SystemData.Count.ToString(CultureInfo.InvariantCulture),
                    ["scorePages"]=pack.Score.Count.ToString(CultureInfo.InvariantCulture),["manifestSha256"]=pack.ManifestSha256[..12]});
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {nextAttempt=clock()+RetrySeconds;Report("Powerplay pack could not be read; retried after a backoff.",error);}
        catch(Exception error)when(error is InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or DecoderFallbackException)
        {refused=true;Report("Powerplay pack is invalid; Powerplay territories stay empty.",error,"error");}
        return pack;
    }

    /// <summary>
    /// Packs verified by any session of this process, by root. A new session (OnlineGameHost builds one per login) reuses the verified pack while its
    /// manifest.json still hashes to the same sha256 instead of reading and parsing every page again (~24 MB); every served page is still read and
    /// checked against its hash (<see cref="ReadVerified"/>), and a failed check drops the shared entry too.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string,PowerplayPack> Verified=new(StringComparer.Ordinal);
    private static PowerplayPack? Shared(string root)
    {
        if(!Verified.TryGetValue(root,out var known))return null;
        RefuseLink(root);
        var manifest=Read(Path.Combine(root,"manifest.json"),MaximumManifest);
        return Convert.ToHexStringLower(SHA256.HashData(manifest))==known.ManifestSha256?known:null;
    }

    /// <summary>RFC 1123 date as the client sends it ("Thu, 22 Oct 2026 07:59:53 GMT"); null when absent or malformed.</summary>
    internal static long? HttpDate(string? text)=>
        !string.IsNullOrWhiteSpace(text)&&DateTimeOffset.TryParseExact(text.Trim(),"r",CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var value)?value.ToUnixTimeSeconds():null;

    private void Report(string message,Exception? error,string level="warning")
    {
        if(reported==message+error?.Message)return;
        reported=message+error?.Message;
        OfflineDiagnostics.Current?.Write(level,"data.authority","powerplay.pack.unavailable",message,exception:error);
    }

    internal sealed record PackFile(string File,string Sha256,long Bytes,long? LastModified);
    internal sealed record PowerplayPack(string Root,string ManifestSha256,PackFile PowersFile,IReadOnlyList<PackFile> SystemData,IReadOnlyList<PackFile> Score)
    {
        /// <summary>The power ids of the pack's powers/list catalogue.</summary>
        internal IReadOnlySet<uint> PowerIds{get;init;}=new HashSet<uint>();
        /// <summary>The catalogue's rankThresholds read as the client reads them (the client default when absent).</summary>
        internal NativePowerplayRanks.Table RankTable{get;init;}=NativePowerplayRanks.Table.ClientDefault;
        /// <summary>What Powerplay S1 reads from the catalogue (lenient: never refuses the pack).</summary>
        internal NativePowerplayCatalogue Catalogue{get;init;}=NativePowerplayCatalogue.Empty;
        internal static PowerplayPack Load(string root)
        {
            RefuseLink(root);
            var manifestBytes=Read(Path.Combine(root,"manifest.json"),MaximumManifest);
            using var parsed=JsonDocument.Parse(manifestBytes);var manifest=parsed.RootElement;
            if(manifest.GetProperty("format").GetString()!=Format)throw new InvalidDataException("Unsupported Powerplay pack format.");
            if(manifest.GetProperty("build").GetString()!=NativeClientBuild.FromHash(NativeClientBuild.CurrentHash).Build)
                throw new InvalidDataException("The Powerplay pack was built for a different client build.");
            long total=0;
            var powersEntry=manifest.GetProperty("powers");
            var powersFile=Entry(powersEntry,null,ref total);   // official powers/list has no Last-Modified
            var powerIds=new HashSet<uint>();NativePowerplayRanks.Table rankTable;NativePowerplayCatalogue catalogue;
            using(var powers=JsonDocument.Parse(ReadVerified(root,powersFile)))
            {
                if(powers.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("The Powerplay catalogue must be an object.");
                NativeReferenceLibrary.ValidatePowers(powers.RootElement,NativeClientBuild.FromHash(NativeClientBuild.CurrentHash).Version);
                rankTable=NativePowerplayRanks.Parse(powers.RootElement);
                catalogue=NativePowerplayCatalogue.Parse(powers.RootElement);
                foreach(var power in powers.RootElement.GetProperty("powers").EnumerateArray())
                    if(!power.GetProperty("id").TryGetUInt32(out var id)||id==0||!powerIds.Add(id))throw new InvalidDataException("Invalid or duplicate power id.");
            }
            var systemData=Pages(root,manifest.GetProperty("systemdata"),NativePowerplayDigestServices.SystemData,powerIds,systemDataRows:true,ref total);
            var score=Pages(root,manifest.GetProperty("score"),NativePowerplayDigestServices.Score,powerIds,systemDataRows:false,ref total);
            return new(root,Convert.ToHexStringLower(SHA256.HashData(manifestBytes)),powersFile,systemData,score){PowerIds=powerIds,RankTable=rankTable,Catalogue=catalogue};
        }
        private static List<PackFile> Pages(string root,JsonElement section,string operation,HashSet<uint> powerIds,bool systemDataRows,ref long total)
        {
            if(section.GetProperty("operation").GetString()!=operation)throw new InvalidDataException("Powerplay pack section names a different operation.");
            var entries=section.GetProperty("pages");
            if(entries.ValueKind!=JsonValueKind.Array||entries.GetArrayLength() is 0 or >(int)MaximumPages)throw new InvalidDataException("Invalid Powerplay page list.");
            var pages=new List<PackFile>();var rows=0L;
            foreach(var entry in entries.EnumerateArray())
            {
                var file=Entry(entry,entry.GetProperty("lastModified").GetInt64(),ref total);
                if(file.LastModified<=0)throw new InvalidDataException("Invalid Powerplay page lastModified.");
                var expectedRows=entry.GetProperty("rows").GetInt32();
                using var page=JsonDocument.Parse(ReadVerified(root,file));
                var body=page.RootElement;
                if(body.ValueKind!=JsonValueKind.Object||body.EnumerateObject().Count()!=2
                    ||body.GetProperty("lastModified").GetInt64()!=file.LastModified)throw new InvalidDataException("Powerplay page body differs from its manifest entry.");
                var systems=body.GetProperty("systems");
                if(systems.ValueKind!=JsonValueKind.Array||systems.GetArrayLength()!=expectedRows||expectedRows==0)
                    throw new InvalidDataException("Powerplay page row count differs from its manifest entry.");
                foreach(var row in systems.EnumerateArray())Row(row,powerIds,systemDataRows);
                rows+=expectedRows;pages.Add(file);
            }
            if(section.GetProperty("rows").GetInt64()!=rows)throw new InvalidDataException("Powerplay section row total differs from its pages.");
            return pages;
        }
        private static void Row(JsonElement row,HashSet<uint> powerIds,bool systemData)
        {
            if(row.ValueKind!=JsonValueKind.Object||!row.GetProperty("starsystem_address").TryGetUInt64(out var address)||address==0)
                throw new InvalidDataException("Invalid Powerplay system row.");
            if(systemData)
            {
                if(!Known(row.GetProperty("power_id"),powerIds))throw new InvalidDataException("A Powerplay system names a power missing from the catalogue.");
                if(row.GetProperty("power_state").GetString() is not ("POWERPLAY_STATE_EXPLOITED" or "POWERPLAY_STATE_FORTIFIED" or "POWERPLAY_STATE_STRONGHOLD"))
                    throw new InvalidDataException("Unknown Powerplay system state.");
            }
            var preparations=row.GetProperty("preparations");
            if(preparations.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Invalid Powerplay preparations.");
            foreach(var preparation in preparations.EnumerateArray())
                if(preparation.ValueKind!=JsonValueKind.Object||!Known(preparation.GetProperty("power_id"),powerIds))
                    throw new InvalidDataException("A Powerplay preparation names a power missing from the catalogue.");
        }
        private static bool Known(JsonElement value,HashSet<uint> powerIds)=>value.TryGetUInt32(out var id)&&powerIds.Contains(id);
        private static PackFile Entry(JsonElement entry,long? lastModified,ref long total)
        {
            var file=entry.GetProperty("file").GetString()??"";
            var hash=entry.GetProperty("sha256").GetString()??"";
            var bytes=entry.GetProperty("bytes").GetInt64();
            var parts=file.Split('/');
            if(file.Length is 0 or >160||parts.Length>2||parts.Any(part=>part.Length==0||part is "." or ".."
                    ||part.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('-' or '_' or '.')))
                ||!file.EndsWith(".json",StringComparison.Ordinal)||hash.Length!=64||hash.Any(c=>!char.IsAsciiHexDigit(c)||char.IsAsciiLetterUpper(c))
                ||bytes is <=0 or >MaximumFile)throw new InvalidDataException("Invalid Powerplay pack file entry.");
            total+=bytes;if(total>MaximumTotal)throw new InvalidDataException("The Powerplay pack exceeds its size bound.");
            return new(file,hash,bytes,lastModified);
        }
    }

    private static string ReadVerified(string root,PackFile file)
    {
        var path=Path.Combine(root,file.File.Replace('/',Path.DirectorySeparatorChar));
        RefuseLink(Path.GetDirectoryName(path)!);
        var bytes=Read(path,MaximumFile);
        if(bytes.LongLength!=file.Bytes||Convert.ToHexStringLower(SHA256.HashData(bytes))!=file.Sha256)
            throw new InvalidDataException("Powerplay pack file integrity verification failed: "+file.File);
        return new UTF8Encoding(false,true).GetString(bytes);
    }
    private static byte[] Read(string path,int limit)
    {
        RefuseLink(path);
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length is <=0||input.Length>limit)throw new InvalidDataException("Invalid Powerplay pack file length.");
        var content=new byte[(int)input.Length];
        input.ReadExactly(content);
        return content;
    }
    private static void RefuseLink(string path)
    {if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("The Powerplay pack cannot use filesystem links.");}
}
