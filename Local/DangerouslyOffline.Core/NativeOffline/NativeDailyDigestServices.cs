using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// GET /2.0/elite/starsystem/dailydigest_part (stable host only; HotNativeReadModule refuses the path): the galaxy-map
/// summary (allegiance, government, economies, state, population, controlling minor faction) of every populated system,
/// served page by page from the economy pack's precomputed digest (see DAILY-DIGEST.md and build_daily_digest.py).
/// - pageNumber absent → 0; not a decimal UInt32 or above <see cref="DailyDigestPack.MaximumPages"/> → 400;
/// - page past the last one → 204, the native paginator's explicit end (as official); also 204 for every page while the
///   pack, its digest or a required faction index is unavailable (the previous fixed answer), so the map stays empty
///   instead of carrying ids that would differ from /starsystem;
/// - a pinned system's row takes its pinned document's minorfaction_id; configured pins that cannot be used withhold the digest (204);
/// - minorfactionId = <see cref="StarsystemDocumentBuilder.FactionIds"/> of the controller with the host's id map (pins, then the faction index),
///   the same function the starsystem documents, factioninfo and reputation use. Equal to the document's id whenever the index
///   lists the controller or ordinal 0 of its system is free; only an unindexed controller whose system's ordinal 0 is held by
///   an indexed faction could take a different hashed ordinal without the optional membership index.
/// - Crime2 builds add the present minor factions when the application carries a matching digest membership index.
/// A digest whose recorded faction index differs from the pack's is refused (content error, cached for the pack's lifetime);
/// a transient read failure is retried after <see cref="RetrySeconds"/>. Dispatch is serialized by OfflineGameData, so no locking is needed.
/// <para>Prepared pages (<see cref="NativeDigestCache"/>, shared by every session of the process): a page is built once per generation, keyed by the
/// pack root and its digest and faction index hashes, the index state, the pins manifest and, with live states, the live settings and the hour. When
/// a new generation (the next hour) is not complete yet, the last complete one of the same inputs is served while <see cref="Serialize"/> fills the
/// new one in the background, page by page under the host's call gate. A download is pinned to the generation its page 0 came from (until its
/// 204, a new page 0, or <see cref="PinSeconds"/>), so its pages never mix generations. Served bytes equal a fresh build of the same generation.</para>
/// </summary>
internal sealed class NativeDailyDigestServices(Func<EconomyPack?> openPack,Func<long> clock,NativePinnedStarsystems? pinned=null)
{
    internal const string Operation="/2.0/elite/starsystem/dailydigest_part";
    internal const string CacheName="dailydigest";
    internal const long RetrySeconds=30;
    /// <summary>POLICY: how long a download stays on the generation its page 0 came from (a native download takes seconds to minutes).</summary>
    internal const long PinSeconds=900;
    /// <summary>governmentId of Anarchy (<see cref="DailyDigestDocument.GovernmentIds"/>): the rows whose level follows <see cref="SecurityLevels"/> for 337337.</summary>
    internal const int AnarchyGovernmentId=1;
    private EconomyPack? owner;private DailyDigestPack? digest;private IReadOnlyList<DailyDigestSpecial>? specials;
    private bool refused;private long nextAttempt=long.MinValue;private string? reported;
    private DigestGeneration? download;private long downloadAt;
    /// <summary>A background fill that met an unreadable page stops new fills (and the stale-generation answer) until then; requests build on demand
    /// meanwhile, so the refusal and backoff of a failing page apply as without a fill.</summary>
    private long fillRetryAt=long.MinValue;
    internal int PageBuilds{get;private set;}
    /// <summary>Runs a background page build serialized with the host's dispatch (OfflineGameData's call gate); null: pages are built on demand only.</summary>
    internal Func<Action,Task>? Serialize{get;set;}
    /// <summary>Community-goal markers per system (JSON array text) for the dispatching commander; injected into served pages, never cached.</summary>
    internal Func<AccountState,IReadOnlyDictionary<ulong,string>>? Initiatives{get;set;}
    internal int DigestLoads{get;private set;}
    /// <summary>The 4.5 security levels (<see cref="NativeSecurityLevels"/>; null: none). A 337337 commander's pages serve them for every anarchy-controlled
    /// row (governmentId 1, population &gt; 0) and come from their own cache generation; a legacy commander's pages are the same bytes as without it.</summary>
    internal Func<NativeSecurityLevels>? SecurityLevels{get;set;}
    // The application archive changes only at a server upgrade. Share one bounded load across commanders, never open it for legacy.
    private static readonly Lazy<FactionMemberships?> InstalledMemberships=new(()=>ReadMemberships(Path.Combine(AppContext.BaseDirectory,FactionMemberships.FileName)));
    internal Func<FactionMemberships?> Memberships{get;init;}=()=>InstalledMemberships.Value;
    private bool mismatchReported;
    internal static FactionMemberships? ReadMemberships(string path)
    {
        try{return FactionMemberships.Load(path);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","data.authority","dailydigest.memberships.unavailable",
                "Cannot load faction-memberships.json.gz. The daily digest will omit the 4.5 faction map.",exception:error);
            return null;
        }
    }
    /// <summary>The live state schedule (online.economy.liveStates; null: off): each row's controller state follows it. Pages are then rebuilt
    /// once per hour (rows tick at their own times inside the BGS tick window, 16:00-03:00 UTC by default) and served with that hour as Last-Modified.</summary>
    internal NativeLiveStates? Live{get;set;}
    internal ManualWorld? Scenarios{get;set;}
    private (DailyDigestPack Source,Dictionary<ulong,DailyDigestRow> Rows)? rowIndex;
    /// <summary>One system's digest row (every page read once per digest, then kept: about 155,000 small rows), null when absent or unreadable.
    /// For the /economy chat command; the served pages never use it.</summary>
    internal DailyDigestRow? Row(ulong address)
    {
        try
        {
            if(openPack() is not {} pack||Digest(pack) is not {} source)return null;
            if(rowIndex is not {} index||!ReferenceEquals(index.Source,source))
            {
                var rows=new Dictionary<ulong,DailyDigestRow>();
                for(var page=0;page<source.Pages;page++)foreach(var row in source.ReadPage(page))rows[row.Address]=row;
                rowIndex=index=(source,rows);
            }
            return index.Rows.GetValueOrDefault(address);
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){Report("Daily digest rows could not be read.",error);return null;}
    }

    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path!=Operation)return null;
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        uint page=0;
        if(query.TryGetValue("pageNumber",out var text)&&(!uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out page)||page>DailyDigestPack.MaximumPages))
            throw new NativeDataException(400,"Invalid daily digest page.");
        if(openPack() is not {} pack||Digest(pack) is not {} source||page>=source.Pages){download=null;return NoContent;}
        var crime2=NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2;
        if(Inputs(pack,source,report:true,crime2) is not {} inputs)return NoContent;
        var number=(int)page;var now=clock();
        var hour=inputs.Live is null?long.MinValue:Math.DivRem(now,3600L,out var r)-(r<0?1:0);
        var current=NativeDigestCache.Generation(CacheName,inputs.BaseKey+"|"+hour.ToString(CultureInfo.InvariantCulture),source.Pages,inputs.BaseKey,hour);
        // Page 0 starts a download: the current generation when it is complete, else (with a background fill) the last complete one of the same inputs
        // while the new hour is filled, else the current one built page by page. Later pages stay on the download's generation.
        var generation=number>0&&download is {} held&&held.BaseKey==inputs.BaseKey&&held.Pages==source.Pages&&now-downloadAt<PinSeconds?held
            :current.Complete||Serialize is null||now<Volatile.Read(ref fillRetryAt)?current:NativeDigestCache.LastComplete(CacheName,inputs.BaseKey)??current;
        if(number==0){download=generation;downloadAt=now;}
        if(!current.Complete)Fill(current,crime2);
        DigestPage prepared;
        try{prepared=generation.Page(number)??generation.Store(number,Build(source,inputs,generation.Tag,number));}
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // A page that cannot be served ends the native paging early instead of failing it; the whole digest is re-verified later.
            Report("Daily digest page could not be read; paging ends here.",error);
            digest=null;specials=null;download=null;nextAttempt=clock()+RetrySeconds;
            return NoContent;
        }
        var json=prepared.Text();
        // A generation is shared by the entire process. Rebuild only a page that contains a
        // selected scenario, using the same pinned hour. Never store the private projection.
        if(Scenarios is {} world&&world.IncludesPage(json,now))
        {
            try{json=Build(source,inputs,generation.Tag,number,now).Text();}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                OfflineDiagnostics.Current?.Write("warning","data.authority","dailydigest.scenario.failed",
                    "The local scenario page could not be rebuilt. Serving the original digest page.",exception:error);
            }
        }
        return new(200,Inject(account,json),prepared.LastModified);
    }

    /// <summary>What a page build reads besides the digest: the id policy, the live schedule and the generation base key; null while withheld.</summary>
    private sealed record BuildInputs(FactionIdPolicy Policy,NativeLiveStates? Live,string BaseKey,NativeSecurityLevels? Security,FactionMemberships? Members);
    private BuildInputs? Inputs(EconomyPack pack,DailyDigestPack source,bool report,bool crime2)
    {
        // A required faction index that is unavailable withholds the digest like the starsystem documents (fallback ids would differ).
        var indexState=pack.FactionIndexState;
        if(indexState==FactionIndexStatus.Unavailable){if(report)Report("Required faction index is unavailable; the daily digest is withheld.",null);return null;}
        var index=indexState==FactionIndexStatus.Ready?pack.FactionIndex:null;
        var policy=pinned is null?new FactionIdPolicy(index,null):pinned.Policy(index);
        if(policy is null){if(report)Report("Pinned starsystem documents are unavailable; the daily digest is withheld.",null);return null;}
        var live=Live is {Source:not null}?Live:null;
        // Everything a page depends on but the hour: a new pack, digest, index or pin set (or other live settings) is another generation.
        var key=string.Join('|',pack.Root,source.FactionIndexSha256??"-",pack.DailyDigestSha256,indexState.ToString(),index is null?"no-index":"index",
            policy.Pins?.ManifestSha256??"no-pins",live is null?"static":"live:"+live.Fingerprint);
        // A 337337 commander's pages are their own generation (legacy keys and bytes unchanged): anarchy rows carry the 4.5 security levels.
        var security=crime2?SecurityLevels?.Invoke()??NativeSecurityLevels.Empty:null;
        if(security is not null)key+="|crime2:"+security.Key;
        var members=crime2?Memberships():null;
        if(members is not null&&!members.Matches(pack.DailyDigestSha256,source.Systems))
        {
            if(report&&!mismatchReported)
            {
                mismatchReported=true;
                OfflineDiagnostics.Current?.Write("warning","data.authority","dailydigest.memberships.mismatch",
                    "The faction membership index belongs to a different daily digest. Its faction map is omitted.");
            }
            members=null;
        }
        if(members is not null)key+="|members:"+members.Key;
        return new(policy,live,key,security,members);
    }

    private DigestPage Build(DailyDigestPack source,BuildInputs inputs,long hour,int number,long? scenarioTime=null)
    {
        specials??=source.ReadSpecial();
        var rows=source.ReadPage(number);
        var live=inputs.Live;var policy=inputs.Policy;
        // Live states: the controller's state as the schedule serves it at this hour (the same key the starsystem document uses).
        if(live is not null)rows=rows.Select(row=>live.PrimaryState(row.Address,row.ControllingFaction,row.State,row.PrimaryEconomy,hour*3600) is var state
            &&state!=row.State?row with{State=state}:row).ToArray();
        if(scenarioTime is {} now&&Scenarios is {} world)
            rows=rows.Select(row=>policy.Pins?.Find(row.Address) is null?world.Digest(row,now):row).ToArray();
        // WritePage consumes a row before asking for the next. Reuse the map rather than allocating one per populated system.
        var scratch=inputs.Members is null?null:new Dictionary<ulong,string>();
        var json=DailyDigestDocument.WritePage(rows,specials,row=>Identify(row,policy,inputs.Members,scratch),
            inputs.Security is {} security?row=>row.Population>0&&DailyDigestDocument.GovernmentId(row)==AnarchyGovernmentId?security.Level(row.Address):null:null);
        PageBuilds++;
        return NativeDigestCache.Prepare(json,LastModified(source,live is null?long.MinValue:hour));
    }

    private static (ulong Controller,IReadOnlyDictionary<ulong,string>? Members) Identify(DailyDigestRow row,FactionIdPolicy policy,
        FactionMemberships? members,Dictionary<ulong,string>? scratch)
    {
        var pin=policy.Pins?.Find(row.Address);
        var controller=row.ControllingFaction;
        if(members is null||scratch is null||!members.TryGet(row.Address,out var names))
            return (controller.Length==0?0:pin?.ControllerId??StarsystemDocumentBuilder.FactionIds(row.Address,controller,[],policy)[controller],null);
        scratch.Clear();
        if(pin is not null)
        {
            foreach(var faction in pin.Factions)if(!faction.Wildcard)scratch.TryAdd(faction.Id,faction.Name);
            return (pin.ControllerId,scratch);
        }
        // Most names have a global identity. Only assign local ordinals if needed, over the entire row (including colliding names).
        IReadOnlyDictionary<string,ulong>? local=null;
        ulong Id(string name)=>policy.Id(name)??(local??=StarsystemDocumentBuilder.FactionIds(row.Address,controller,names,policy))[name];
        try
        {
            var id=controller.Length==0?0:Id(controller);
            if(id!=0)scratch.Add(id,controller);
            foreach(var name in names)
            {
                if(name==controller)continue;
                if(!scratch.TryAdd(Id(name),name))throw new InvalidDataException("Repeated faction id in a daily digest row.");
            }
            return (id,scratch);
        }
        catch(InvalidDataException error)
        {
            // Bad optional data cannot end the client's download early.
            OfflineDiagnostics.Current?.Write("warning","data.authority","dailydigest.memberships.conflict",
                "The system's membership ids could not be assigned. Serving its controller only.",exception:error);
            return (controller.Length==0?0:StarsystemDocumentBuilder.FactionIds(row.Address,controller,[],policy)[controller],null);
        }
    }

    /// <summary>
    /// Fills the missing pages of <paramref name="generation"/> in the background, one page per turn of <see cref="Serialize"/> (the host's call gate,
    /// so the builders' readers stay serialized with dispatch and a request waits for at most one page build). Stops when the inputs moved on (another
    /// pack, index or pin set) or a page cannot be read (the request path reports and retries that). One fill per generation at a time.
    /// </summary>
    private void Fill(DigestGeneration generation,bool crime2)
    {
        if(Serialize is not {} serialize||clock()<Volatile.Read(ref fillRetryAt)||!generation.TryClaimFill())return;
        _=Task.Run(async()=>
        {
            try
            {
                for(var page=0;page<generation.Pages;page++)
                {
                    if(generation.Page(page) is not null)continue;
                    var go=true;var number=page;
                    await serialize(()=>
                    {
                        if(generation.Page(number) is not null)return;
                        if(openPack() is not {} pack||Digest(pack) is not {} source||source.Pages!=generation.Pages
                            ||Inputs(pack,source,report:false,crime2) is not {} inputs||inputs.BaseKey!=generation.BaseKey){go=false;return;}
                        generation.Store(number,Build(source,inputs,generation.Tag,number));
                    }).ConfigureAwait(false);
                    if(!go)break;
                }
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                // Read under no gate: a plain long written once here; the request path only compares it (a stale read costs one more stale answer).
                Volatile.Write(ref fillRetryAt,clock()+RetrySeconds);
                OfflineDiagnostics.Current?.Write("warning","data.authority","dailydigest.fill.failed","The background daily digest fill stopped; pages are built on demand.",exception:error);
            }
            finally{generation.ReleaseFill();}
        });
    }

    /// <summary>
    /// Adds <c>"initiatives":[...]</c> after the securityLevel of each page entry that hosts a community goal (EVIDENCE: the optional member
    /// follows securityLevel, the last member of an entry). Both damaged_markets and factions can contain nested objects. A page
    /// without such a system is returned unchanged; a provider failure leaves the page as it is.
    /// </summary>
    private string Inject(AccountState account,string json)
    {
        IReadOnlyDictionary<ulong,string> markers;
        try{markers=Initiatives?.Invoke(account)??new Dictionary<ulong,string>();}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","data.authority","dailydigest.initiatives.failed","Community goal markers could not be built.",exception:error);return json;}
        return InjectInitiatives(json,markers);
    }
    internal static string InjectInitiatives(string json,IReadOnlyDictionary<ulong,string> markers)
    {
        if(markers.Count==0)return json;
        var insertions=new List<(int Offset,string Array)>();
        foreach(var (system,array) in markers)
        {
            var label="\""+system.ToString(CultureInfo.InvariantCulture)+"\":{";
            var key=json.IndexOf(label,StringComparison.Ordinal);
            if(key<0)continue;
            const string Member="\"securityLevel\":";
            var at=json.IndexOf(Member,key,StringComparison.Ordinal);
            if(at<0)continue;
            var end=at+Member.Length;
            while(end<json.Length&&(char.IsAsciiDigit(json[end])||json[end] is '-' or '.'))end++;
            if(end>=json.Length||json[end]!='}')continue;
            // Check only the matched row. Counting braces misreads nested objects and faction names containing a brace.
            var start=key+label.Length-1;
            try
            {
                using var entry=JsonDocument.Parse(json.AsMemory(start,end-start+1));
                if(entry.RootElement.TryGetProperty("securityLevel",out _))insertions.Add((end,array));
            }
            catch(JsonException){continue;} // A missing securityLevel would span two rows.
        }
        if(insertions.Count==0)return json;
        var text=new System.Text.StringBuilder(json);
        foreach(var (offset,array) in insertions.OrderByDescending(i=>i.Offset))text.Insert(offset,",\"initiatives\":"+array);
        return text.ToString();
    }

    private static NativeDataReply NoContent=>new(204,"");
    /// <summary>
    /// Official 200 pages carry Last-Modified (their generation time) and 204 carries none; the client never revalidates this
    /// path. POLICY: every page carries the digest build time (none when the manifest has no positive builtUnix).
    /// </summary>
    private static long? LastModified(DailyDigestPack source,long hour=long.MinValue)=>
        hour!=long.MinValue&&hour*3600>source.BuiltUnix?hour*3600:source.BuiltUnix>0?source.BuiltUnix:null;

    private DailyDigestPack? Digest(EconomyPack pack)
    {
        if(!ReferenceEquals(owner,pack)){owner=pack;digest=null;specials=null;refused=false;nextAttempt=long.MinValue;}
        if(digest is not null||refused)return digest;
        if(pack.DailyDigestSha256 is not {} expected){refused=true;Report("The economy pack has no daily digest; the galaxy map summary stays empty.",null,"info");return null;}
        if(clock()<nextAttempt)return null;
        DigestLoads++;
        try
        {
            var loaded=DailyDigestPack.Load(pack.Root,expected);
            if(loaded.FactionIndexSha256!=pack.FactionIndexSha256)
                throw new InvalidDataException("The daily digest was built against a different faction index than the pack names.");
            digest=loaded;
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {nextAttempt=clock()+RetrySeconds;Report("Daily digest could not be read; retried after a backoff.",error);}
        catch(InvalidDataException error){refused=true;Report("Daily digest is invalid; the galaxy map summary stays empty.",error,"error");}
        return digest;
    }

    private void Report(string message,Exception? error,string level="warning")
    {
        if(reported==message+error?.Message)return;
        reported=message+error?.Message;
        OfflineDiagnostics.Current?.Write(level,"data.authority","dailydigest.unavailable",message,exception:error);
    }
}
