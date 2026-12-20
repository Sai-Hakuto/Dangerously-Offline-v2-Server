using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Client;

/// <summary>
/// Honk tree (TEST launch profile only, client builds 334925, 337337 and 337574; docs/HONK-REVEAL.md "Client body tree and live refresh"). Two runtime aids for the
/// server's honk reveal (EDO_HONK_REVEAL):
/// <list type="bullet">
/// <item><b>report</b>: the client's own generated body tree of the current system (every body id with its kind, barycentres included) goes to
/// the server once per generated system, so the reveal credits every body, not only the FSSDiscoveryScan BodyCount lower bound.</item>
/// <item><b>refresh</b> (implies report): after the server credited new bodies of the current system, the runtime makes the client re-request
/// survey/info for it once, so the reveal shows without a relog.</item>
/// </list>
/// EVIDENCE (static, Ghidra ed334925 read-only, 2026-11-16):
/// <list type="bullet">
/// <item>0x1375420 is the exploration component's update: it runs the survey manager's reply handlers ([this+0x158]: 13AC950, 13ACF00, 13AD420,
/// 13AD1E0 → 13A3680 survey/info applier, 13ADD00, 13AD740) and then tail-calls <b>0x13A9E80(this)</b>.</item>
/// <item>0x13A9E80: while this+0x180 (the element count of the per-body map at this+0x168; 134B260 increments it, 130CE50 zeroes it) is 0, it
/// takes the generated system object S = [this+0x160]; when [S+0x90] &gt;= 2 and [S+4] == 5 it calls 1390720(manager, &amp;[S+0x258], ..., 2)
/// (survey/info cache check; a missing or short entry calls 1386480 = GET survey/info) and walks S's body hash map: bucket array [S+0x140],
/// bucket count [S+0x148]; an empty bucket holds its own address; node+0 = next, node+0x10 = body; a next pointer inside the bucket array is
/// the chain's end, the walk then continues with the first non-empty bucket after that slot. Body+0x18 = body id ((index &lt;&lt; 55) |
/// system address, compared with the survey item key), body+0x20 = kind (int, switch 0..7; per-body survey entries are made for 1, 2, 3, 7).</item>
/// <item>Kind names: the string table at 0x5E7E880 (0 Null, 1 Star, 2 Planet, 3 PlanetaryRing, 4 StellarRing, 5 SmallBody, 6 Station,
/// 7 AsteroidCluster, 8 Planet, 9 POI, 10 HyperbolicOrbiter, 11 ProvingGrounds); INFERRED to be the body+0x20 enum (same 0..7 range, 6 =
/// Station is the one kind 13885A0 treats apart).</item>
/// <item>0x1386480(manager, &amp;systemAddress): when the system has a survey cache entry, builds GET 2.0/elite/survey/info?systemAddr (deduplicated
/// against the requests in flight). Its reply goes through 13A3680, which ORs every item's bitmask into the cached one (3 → 7 upgrades; a
/// missing item is inserted) and notifies the listeners.</item>
/// <item>So the original walks the tree and checks the survey cache once per system (while the per-body map is empty): a honk later in the
/// visit never causes a survey/info read. The refresh therefore calls 1386480 itself, at the entry of 13A9E80 (the thread and the point in the
/// update where the client makes the same call).</item>
/// </list>
/// This type holds the pure parts (switch, pins, walker, wire format, rows); the in-process adapter is OfflineRuntime NativeHonkTreeHooks.
/// Rows carry system addresses and counts, never pointers.
/// </summary>
public static class NativeHonkTree
{
    public const string Variable="EDO_HONK_TREE";
    public const string RowTag="NATIVE_HONK";
    public const string Component="native.honk";
    /// <summary>PUT (body: the tree) and GET (the revision) of the server's honk-tree store; 404 unless the server's EDO_HONK_REVEAL is on.</summary>
    public const string Route="/2.0/elite/edo/honktree";
    public const int Schema=1;
    public const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    /// <summary>MaximumKind: the kind name table has 12 entries (0..11); the 13A9E80 switch handles 0..7 and sends the rest to its default (no
    /// survey entry). The walker accepts the whole table on purpose (an unusual kind is not a layout error); only <see cref="SurveyKinds"/> are
    /// ever credited.</summary>
    public const int MaximumIndex=511,MaximumBodies=512,MaximumBuckets=4096,MaximumSteps=4096,MaximumKind=11;

    public enum Mode{Off,Report,Refresh}
    /// <summary>"report" or "refresh" (report plus the survey/info refresh); anything else is off.</summary>
    public static Mode Parse(string? value)=>value?.Trim().ToLowerInvariant() switch{"report"=>Mode.Report,"refresh"=>Mode.Refresh,_=>Mode.Off};

    // ---- pins (334925 RVAs; prologues read 2026-11-16 from <RE work folder>/EliteDangerous64-334925.exe, SHA ed5a8f8c...) ----
    /// <summary>0x13A9E80: push r13; sub rsp,60h; cmp qword [rcx+180h],0 (14 bytes, no RIP-relative instruction); then mov r13,rcx; jnz ...</summary>
    public const int WalkerRva=0x13A9E80;
    public const string WalkerPrologue="41554883ec604883b980010000004c8be90f85d2020000488b81600100004885";
    /// <summary>0x1386480: push rbx; push r14; sub rsp,28h; xor r8d,r8d; mov r14,rdx; mov rbx,rcx; call 137F2A0 (cache entry lookup); ...</summary>
    public const int RequestRva=0x1386480;
    public const string RequestPrologue="405341564883ec284533c04c8bf2488bd9e80a8effff4885c00f846d03000048";

    // Static comparison of the three recognised files, 2026-12-15. Both 32-byte entry
    // signatures, the body fields and the kind dispatch agree. Selection is by the
    // verified client build, never by searching a running process.
    public readonly record struct Layout(int Walker,int Request);
    public static Layout? ForBuild(uint version)=>version switch
    {
        334925=>new(WalkerRva,RequestRva),
        337337=>new(0x13D5160,0x13B1800),
        337574=>new(0x13D5460,0x13B1B00),
        337764=>new(0x13D5580,0x13B1C20),
        _=>null
    };

    // ---- layout ----
    public const int ComponentSurveyOffset=0x158,ComponentSystemOffset=0x160;
    public const int SystemStateOffset=0x4,SystemLevelOffset=0x90,SystemAddressOffset=0x258,BucketsOffset=0x140,BucketCountOffset=0x148;
    public const int NodeNextOffset=0x0,NodeBodyOffset=0x10,BodyIdOffset=0x18,BodyKindOffset=0x20;
    public const uint ReadyState=5,MinimumLevel=2;

    public static readonly IReadOnlyList<string> KindNames=["Null","Star","Planet","PlanetaryRing","StellarRing","SmallBody","Station","AsteroidCluster","Planet","POI","HyperbolicOrbiter","ProvingGrounds"];
    /// <summary>Kinds the client keeps per-body survey state for (13A9E80 / 13885A0 switch): Star, Planet, PlanetaryRing, AsteroidCluster.</summary>
    public static readonly IReadOnlySet<int> SurveyKinds=new HashSet<int>{1,2,3,7};
    public static string KindName(int kind)=>kind>=0&&kind<KindNames.Count?KindNames[kind]:"kind"+kind.ToString(CultureInfo.InvariantCulture);

    /// <summary>The data authority the runtime talks to (<see cref="Refusal"/>). The game process never reaches a Frontier server (zero network
    /// capabilities); its data goes to the local authority (offline) or through the launcher's bridge to our pinned server.</summary>
    public enum Session{Offline,RemoteSolo,Shared}

    /// <summary>The session kind of a runtime: no launcher bridge is <see cref="Session.Offline"/>; a bridge is <see cref="Session.RemoteSolo"/> only when
    /// the bridge says so (the bootstrapper writes the lease mode into the bridge header), else <see cref="Session.Shared"/>.</summary>
    public static Session SessionOf(bool bridged,bool remoteSoloBridge)=>!bridged?Session.Offline:remoteSoloBridge?Session.RemoteSolo:Session.Shared;

    /// <summary>Compatibility overload for the original 334925 test adapter.</summary>
    public static string? Refusal(Mode mode,bool currentBuild,Session session,Func<int,int,byte[]?> readCode)
        =>Refusal(mode,currentBuild?334925u:0u,session,readCode);

    /// <summary>Null when the hooks may be installed: a recognised layout, an offline or remote-solo session (our own server through the launcher's data bridge:
    /// the supported TEST mode), the walker prologue and (refresh only) the request prologue as pinned. Else the refusal ("build", "shared-online",
    /// "unreadable\twalker", "prologue\twalker", ... "request"). Owner run 2026-11-16: the gate refused every bridged session as "online", so the
    /// honk tree never ran in remote-solo, its only real use.</summary>
    public static string? Refusal(Mode mode,uint build,Session session,Func<int,int,byte[]?> readCode)
    {
        ArgumentNullException.ThrowIfNull(readCode);
        if(mode==Mode.Off)return "off";
        if(ForBuild(build) is not {} layout)return "build";
        if(session==Session.Shared)return "shared-online";
        if(Pin(layout.Walker,WalkerPrologue,"walker") is {} walker)return walker;
        return mode==Mode.Refresh?Pin(layout.Request,RequestPrologue,"request"):null;
        string? Pin(int rva,string prologue,string label)
        {
            var expected=Convert.FromHexString(prologue);
            byte[]? actual;
            try{actual=readCode(rva,expected.Length);}catch{return "unreadable\t"+label;}
            if(actual is null||actual.Length!=expected.Length)return "unreadable\t"+label;
            return actual.AsSpan().SequenceEqual(expected)?null:"prologue\t"+label;
        }
    }

    public readonly record struct Body(int Index,int Kind);
    /// <summary>One generated system: its address and every body (ascending index).</summary>
    public sealed record Tree(ulong System,IReadOnlyList<Body> Bodies)
    {
        public int Count(Func<int,bool> kind)=>Bodies.Count(body=>kind(body.Kind));
    }
    /// <summary>The walk's outcome. <see cref="NotReady"/>: the system is still generating (try again later); <see cref="Error"/>: the memory
    /// does not have the pinned layout (report nothing for this system).</summary>
    public sealed record WalkResult(Tree? Tree,bool NotReady,string? Error);

    /// <summary>The state check 13A9E80 makes before it walks: [S+4] == 5 and [S+0x90] &gt;= 2.</summary>
    public static bool Ready(uint state,uint level)=>state==ReadyState&&level>=MinimumLevel;

    /// <summary>
    /// Walks the body hash map of the generated system object at <paramref name="system"/> exactly as 13A9E80 does (see the type remarks),
    /// with safe reads only. All or nothing: any body whose id is not of the system, whose index is above 511 or whose kind is outside 0..11, a
    /// repeated index, an unreadable node, a loop or a cap hit is a layout error and no tree is returned.
    /// </summary>
    public static WalkResult Walk(ulong system,NativeMemoryReader read)
    {
        ArgumentNullException.ThrowIfNull(read);
        if(!Plausible(system))return new(null,false,"system-pointer");
        if(U32(read,system+SystemStateOffset) is not {} state||U32(read,system+SystemLevelOffset) is not {} level)return new(null,false,"system-unreadable");
        if(!Ready(state,level))return new(null,true,null);
        if(U64(read,system+SystemAddressOffset) is not {} address||address is 0||address>SystemMask)return new(null,false,"address");
        if(U64(read,system+BucketsOffset) is not {} buckets||U64(read,system+BucketCountOffset) is not {} count)return new(null,false,"map-unreadable");
        if(count is 0 or >MaximumBuckets||!Plausible(buckets))return new(null,false,"map-shape");
        var slots=new byte[checked((int)count*8)];
        if(!read(buckets,slots))return new(null,false,"buckets-unreadable");
        var end=buckets+count*8;
        ulong Slot(ulong index)=>BinaryPrimitives.ReadUInt64LittleEndian(slots.AsSpan(checked((int)index*8)));
        // The first non-empty bucket at or after slot index (an empty bucket holds its own address); 0 = none.
        ulong FirstFrom(ulong index)
        {
            for(;index<count;index++){var value=Slot(index);if(value!=buckets+index*8)return value;}
            return 0;
        }
        var bodies=new Dictionary<int,int>();
        var visited=new HashSet<ulong>();
        var node=FirstFrom(0);
        var steps=0;
        while(node!=0)
        {
            if(++steps>MaximumSteps)return new(null,false,"steps");
            if(!Plausible(node)||!visited.Add(node))return new(null,false,"chain");
            if(U64(read,node+NodeNextOffset) is not {} next||U64(read,node+NodeBodyOffset) is not {} body||!Plausible(body))return new(null,false,"node");
            if(U64(read,body+BodyIdOffset) is not {} id||I32(read,body+BodyKindOffset) is not {} kind)return new(null,false,"body");
            var index=(int)(id>>55);
            if((id&SystemMask)!=address)return new(null,false,"foreign-id");
            if(index>MaximumIndex)return new(null,false,"index");
            if(kind is <0 or >MaximumKind)return new(null,false,"kind");
            if(!bodies.TryAdd(index,kind))return new(null,false,"duplicate");
            if(bodies.Count>MaximumBodies)return new(null,false,"bodies");
            // A next pointer inside the bucket array ends this chain: continue with the first non-empty bucket after that slot (13A9E80).
            if(next>=buckets&&next<end)
            {
                if((next-buckets)%8!=0)return new(null,false,"sentinel");
                node=FirstFrom((next-buckets)/8+1);
            }
            else node=next;
        }
        if(bodies.Count==0)return new(null,false,"empty");
        return new(new(address,bodies.OrderBy(pair=>pair.Key).Select(pair=>new Body(pair.Key,pair.Value)).ToArray()),false,null);
    }

    public static bool Plausible(ulong pointer)=>pointer>=0x10000&&pointer<0x0000_8000_0000_0000UL&&(pointer&7)==0;
    private static ulong? U64(NativeMemoryReader read,ulong address){Span<byte> b=stackalloc byte[8];return read(address,b)?BinaryPrimitives.ReadUInt64LittleEndian(b):null;}
    private static uint? U32(NativeMemoryReader read,ulong address){Span<byte> b=stackalloc byte[4];return read(address,b)?BinaryPrimitives.ReadUInt32LittleEndian(b):null;}
    private static int? I32(NativeMemoryReader read,ulong address){Span<byte> b=stackalloc byte[4];return read(address,b)?BinaryPrimitives.ReadInt32LittleEndian(b):null;}

    // ---- wire format: PUT Route?systemAddr=N, body "index kind\n" per body (ascending); replies {"schema":1,"rev":n} ----
    public static byte[] Encode(Tree tree)
    {
        var text=new StringBuilder();
        foreach(var body in tree.Bodies)text.Append(body.Index.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(body.Kind.ToString(CultureInfo.InvariantCulture)).Append('\n');
        return Encoding.ASCII.GetBytes(text.ToString());
    }
    /// <summary>The bodies of a PUT body, or null when it is malformed (bad line, index above 511, kind outside 0..11, a repeated index, more
    /// than 512 bodies, none at all).</summary>
    public static IReadOnlyList<Body>? Decode(ReadOnlySpan<byte> body)
    {
        if(body.Length is 0 or >MaximumBodies*12)return null;
        var bodies=new SortedDictionary<int,int>();
        foreach(var line in Encoding.ASCII.GetString(body).Split('\n',StringSplitOptions.RemoveEmptyEntries))
        {
            var parts=line.Split(' ');
            if(parts.Length!=2||!int.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out var index)
                ||!int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out var kind)
                ||index>MaximumIndex||kind>MaximumKind||!bodies.TryAdd(index,kind)||bodies.Count>MaximumBodies)return null;
        }
        return bodies.Count==0?null:bodies.Select(pair=>new Body(pair.Key,pair.Value)).ToArray();
    }
    /// <summary>The revision of a server reply ({"schema":1,"rev":n}), or null.</summary>
    public static long? Revision(string? payload)
    {
        if(string.IsNullOrEmpty(payload))return null;
        try
        {
            using var json=JsonDocument.Parse(payload);
            var root=json.RootElement;
            return root.ValueKind==JsonValueKind.Object&&root.TryGetProperty("schema",out var schema)&&schema.TryGetInt32(out var s)&&s==Schema
                &&root.TryGetProperty("rev",out var rev)&&rev.TryGetInt64(out var value)&&value>=0?value:null;
        }
        catch(JsonException){return null;}
    }

    /// <summary>True when a server revision asks for a refresh: above every revision this visit has seen (-1 = none yet) and above 0 (no credit).</summary>
    public static bool Raises(long seen,long value)=>value>Math.Max(seen,0);

    // ---- rows ----
    public static string ArmedRow(Mode mode,Session session)=>"PROBE\thonk-tree\tmode="+mode.ToString().ToLowerInvariant()
        +"\tsession="+(session switch{Session.RemoteSolo=>"remote-solo",Session.Shared=>"shared",_=>"offline"});
    public static string SkipRow(string reason)=>"PROBE_SKIP\thonk-tree\t"+reason;
    public static string TreeRow(Tree tree)=>RowTag+"\ttree\tsystem="+tree.System.ToString(CultureInfo.InvariantCulture)+"\tbodies="+tree.Bodies.Count.ToString(CultureInfo.InvariantCulture)
        +"\tmax="+tree.Bodies[^1].Index.ToString(CultureInfo.InvariantCulture)+"\tkinds="+Kinds(tree);
    public static string Kinds(Tree tree)=>string.Join(',',tree.Bodies.GroupBy(body=>body.Kind).OrderBy(group=>group.Key)
        .Select(group=>KindName(group.Key)+":"+group.Count().ToString(CultureInfo.InvariantCulture)));
    public static string LayoutRow(string reason)=>RowTag+"\tlayout-mismatch\t"+reason+"\tnothing reported for this system";
    public static string ReportRow(ulong system,int status,long? revision)=>RowTag+"\treport\tsystem="+system.ToString(CultureInfo.InvariantCulture)
        +"\tstatus="+status.ToString(CultureInfo.InvariantCulture)+"\trev="+(revision?.ToString(CultureInfo.InvariantCulture)??"none");
    public static string RefreshRow(ulong system,long revision)=>RowTag+"\trefresh\tsystem="+system.ToString(CultureInfo.InvariantCulture)
        +"\trev="+revision.ToString(CultureInfo.InvariantCulture)+"\trequesting survey/info (1386480; the server log shows whether the GET came)";
}
