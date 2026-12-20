using System.Globalization;
using DangerouslyOffline.Client;
using System.IO.Compression;
using System.Text.Json;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The carrier route catalogue (CARRIER-ROUTE.md section 3): every system a route hop may go to, with its daily-digest coordinates and its name,
/// in a grid of <see cref="CellLy"/> cells (one carrier range), for the planner (<see cref="NativeCarrierRoutePlanner"/>) and the name search.
/// <para>Source (POLICY): the economy pack's daily digest (every populated system with coordinates) with names from the galaxy body pack's systems
/// index (EVIDENCE: 154,497 of the 154,498 digest systems of the 2026-10-29 pack are named there). In packs up to economy-20261029b the digest
/// is NOT the market shards' system set: EVIDENCE the 29b shards hold 143,190 systems (the stations source) and 18,916 digest systems (12.2 %)
/// have no shard entry (e.g. HIP 60893, 113573448043); economy-20261029c and packs of the fixed builder list every digest system
/// (PACK-COVERAGE.md), the older packs stay supported. The jump validator (NativeCarrierManagement.Schedule/Coords) therefore reads the shard coordinates
/// first and this catalogue's second (<see cref="NativeCarrierRouteCatalogSource.Coords"/>), and a route hop also carries its planned
/// coordinates, so every planned hop is measured alike. Deep-space systems of the index are NOT hop candidates: they are in neither source,
/// the validator refuses them (418 unknown-system), unless a client journal reported their coordinates (TEST 2026-11-16, an unpopulated system
/// being colonised: <see cref="NativeCarrierManagement.ReportedCoords"/>); such a system may only be a route's last hop (the planner's
/// <c>outside</c> destination), never a waypoint. An unnamed digest system stays plannable but is not found by name.</para>
/// <para>Memory: an address, three doubles and a name reference per system plus one cell entry per occupied cell (about 10 MB for the real
/// digest). Immutable once built, so reads need no lock.</para>
/// </summary>
internal sealed class NativeCarrierRouteCatalog
{
    internal const double CellLy=NativeCarrierManagement.MaximumRange;
    internal const int MaximumSystems=DailyDigestPack.MaximumPages*DailyDigestPack.MaximumPageSize;
    private readonly ulong[] addresses;
    private readonly double[] x,y,z;
    private readonly string[] names,folded;
    private readonly Dictionary<long,(int Start,int Count)> cells;
    private readonly Dictionary<ulong,int> rows;
    /// <summary>Per row: 1 = a carrier anchor was found when the catalogue was built (sidecar rule), 0 = not known (the live check decides).</summary>
    private readonly byte[] anchored;

    internal int Count=>addresses.Length;
    internal ulong Address(int row)=>addresses[row];
    internal string Name(int row)=>names[row];
    internal (double X,double Y,double Z) Coords(int row)=>(x[row],y[row],z[row]);
    internal int? Row(ulong address)=>rows.TryGetValue(address&NativeOwnedCarrier.SystemMask,out var row)?row:null;
    /// <summary>True when the build found a carrier anchor for the row (no IO at plan time); false: unknown, the caller checks it live.</summary>
    internal bool Anchored(int row)=>anchored[row]!=0;
    internal int AnchoredCount=>anchored.Count(flag=>flag!=0);

    private NativeCarrierRouteCatalog(ulong[] addresses,double[] x,double[] y,double[] z,string[] names,Dictionary<long,(int,int)> cells,Func<ulong,bool>? anchor)
    {
        this.addresses=addresses;this.x=x;this.y=y;this.z=z;this.names=names;this.cells=cells;
        anchored=new byte[addresses.Length];
        if(anchor is not null)for(var i=0;i<addresses.Length;i++)if(anchor(addresses[i]))anchored[i]=1;
        folded=names.Select(Fold).ToArray();
        rows=new(addresses.Length);for(var i=0;i<addresses.Length;i++)rows[addresses[i]]=i;
    }

    /// <summary>Builds the catalogue from rows (address, coordinates, name or null). Address 0, non-finite coordinates and repeats are skipped.</summary>
    /// <param name="anchor">The build-time anchor check (a standalone sidecar reader, never the live catalog); null: every row unknown.</param>
    internal static NativeCarrierRouteCatalog Create(IEnumerable<(ulong Address,double X,double Y,double Z,string? Name)> input,Func<ulong,bool>? anchor=null)
    {
        var list=new List<(long Key,ulong Address,double X,double Y,double Z,string Name)>();var seen=new HashSet<ulong>();
        foreach(var (address,px,py,pz,name) in input)
        {
            var masked=address&NativeOwnedCarrier.SystemMask;
            if(masked==0||!double.IsFinite(px)||!double.IsFinite(py)||!double.IsFinite(pz)||!seen.Add(masked))continue;
            if(list.Count>=MaximumSystems)throw new InvalidDataException("The carrier route catalogue exceeds its system bound.");
            list.Add((Key(Cell(px),Cell(py),Cell(pz)),masked,px,py,pz,name is {Length:>0 and <=NativeCarrierRoute.MaximumText}?name:""));
        }
        list.Sort((a,b)=>a.Key!=b.Key?a.Key.CompareTo(b.Key):a.Address.CompareTo(b.Address));
        var n=list.Count;
        var addresses=new ulong[n];var xs=new double[n];var ys=new double[n];var zs=new double[n];var labels=new string[n];
        var cells=new Dictionary<long,(int,int)>();
        for(var i=0;i<n;i++)
        {
            var row=list[i];addresses[i]=row.Address;xs[i]=row.X;ys[i]=row.Y;zs[i]=row.Z;labels[i]=row.Name;
            cells[row.Key]=cells.TryGetValue(row.Key,out var cell)?(cell.Item1,cell.Item2+1):(i,1);
        }
        return new(addresses,xs,ys,zs,labels,cells,anchor);
    }

    /// <summary>
    /// Builds the catalogue from the real packs: the economy pack's daily digest (throws InvalidDataException without one) and, when
    /// <paramref name="galaxyRoot"/> holds body-pack/systems-index.json.gz, its names.
    /// </summary>
    internal static NativeCarrierRouteCatalog FromPacks(EconomyPack pack,string? galaxyRoot)
    {
        if(pack.DailyDigestSha256 is not {} hash)throw new InvalidDataException("The economy pack has no daily digest (populated systems with coordinates).");
        var digest=DailyDigestPack.Load(pack.Root,hash);
        var wanted=new List<(ulong Address,double X,double Y,double Z)>(digest.Systems);
        for(var page=0;page<digest.Pages;page++)
            foreach(var row in digest.ReadPage(page))wanted.Add((row.Address,row.X,row.Y,row.Z));
        var names=new Dictionary<ulong,string>(wanted.Count);
        var index=galaxyRoot is null?null:Path.Combine(galaxyRoot,"body-pack","systems-index.json.gz");
        if(index is not null&&File.Exists(index))ReadNames(index,wanted.Select(row=>row.Address&NativeOwnedCarrier.SystemMask).ToHashSet(),names);
        // The anchors on a private sidecar reader of the same pack (the live catalog's opens are not synchronized; NPC route Verifier pattern), so
        // a plan reads no disk for these systems.
        var sidecars=new NativeStarsystemCatalog(pack.Root);
        var reader=new NativeCarrierManagement(sidecars.OpenPack,()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds(),_=>{},
            system=>sidecars.OpenPack() is {} source?sidecars.Sidecar(source,system):null);
        // In sidecar shard order (address & 0xFFF), so every shard is read once.
        var anchors=new HashSet<ulong>();
        foreach(var address in wanted.Select(row=>row.Address&NativeOwnedCarrier.SystemMask).Distinct().OrderBy(address=>address&0xFFF).ThenBy(address=>address))
        {
            try{if(reader.Anchorable(address))anchors.Add(address);}
            catch(Exception error)when(error is not OutOfMemoryException){}
        }
        return Create(wanted.Select(row=>(row.Address,row.X,row.Y,row.Z,names.GetValueOrDefault(row.Address&NativeOwnedCarrier.SystemMask))),anchors.Contains);
    }

    /// <summary>The names of <paramref name="wanted"/> systems from an <c>edo-body-pack-index/1</c> file (gzip JSON {"systems":[[address,name],...]}).</summary>
    internal static void ReadNames(string path,IReadOnlySet<ulong> wanted,IDictionary<ulong,string> names)
    {
        using var file=File.OpenRead(path);using var gzip=new GZipStream(file,CompressionMode.Decompress);
        using var document=JsonDocument.Parse(gzip,new JsonDocumentOptions{MaxDepth=8});
        if(!document.RootElement.TryGetProperty("format",out var format)||format.GetString()!="edo-body-pack-index/1")
            throw new InvalidDataException("The body pack systems index is not edo-body-pack-index/1.");
        foreach(var row in document.RootElement.GetProperty("systems").EnumerateArray())
        {
            if(row.ValueKind!=JsonValueKind.Array||row.GetArrayLength()<2||!row[0].TryGetUInt64(out var address))continue;
            address&=NativeOwnedCarrier.SystemMask;
            if(wanted.Contains(address)&&row[1].ValueKind==JsonValueKind.String&&row[1].GetString() is {Length:>0 and <=64} text)names[address]=text;
        }
    }

    /// <summary>The rows of the cell (<paramref name="cx"/>, <paramref name="cy"/>, <paramref name="cz"/>) as (start, count), else (0, 0).</summary>
    internal (int Start,int Count) CellRows(int cx,int cy,int cz)=>cells.TryGetValue(Key(cx,cy,cz),out var cell)?cell:(0,0);
    internal static int Cell(double value)=>(int)Math.Clamp(Math.Floor(value/CellLy),-(1<<20),(1<<20)-1);
    private static long Key(int cx,int cy,int cz)=>((long)(cx+(1<<20))<<42)|((long)(cy+(1<<20))<<21)|(long)(cz+(1<<20));

    // ---- name search ----

    /// <summary>The minimum query length (contract 4.2: min 2 chars).</summary>
    internal const int MinimumQuery=2;
    /// <summary>One search hit: the row and its rank (0 exact, 1 prefix, 2 word prefix, 3 substring, 4 near spelling).</summary>
    internal readonly record struct Hit(int Row,int Rank,double DistanceLy);

    /// <summary>
    /// The best <paramref name="limit"/> systems for <paramref name="query"/>, case- and space-insensitive: exact &gt; prefix &gt; word prefix
    /// (a word of the name starts with it) &gt; substring &gt; near spelling (POLICY: edit distance of the query to the name's prefix of the same
    /// length, 1 for queries of 3-5 characters and 2 from 6; none below 3). Ties: nearer to <paramref name="from"/> first, then name, then address.
    /// A query shorter than <see cref="MinimumQuery"/> finds nothing.
    /// </summary>
    internal IReadOnlyList<Hit> Search(string query,(double X,double Y,double Z)? from,int limit=5)
    {
        var q=Fold(query);
        if(q.Length<MinimumQuery||limit<=0)return [];
        var fuzzy=q.Length>=6?2:q.Length>=3?1:0;
        var found=new List<Hit>();
        for(var i=0;i<folded.Length;i++)
        {
            var name=folded[i];
            if(name.Length==0)continue;
            int rank;
            if(name==q)rank=0;
            else if(name.StartsWith(q,StringComparison.Ordinal))rank=1;
            else if(name.Contains(" "+q,StringComparison.Ordinal)||name.Contains("-"+q,StringComparison.Ordinal))rank=2;
            else if(name.Contains(q,StringComparison.Ordinal))rank=3;
            else if(fuzzy>0&&PrefixDistance(q,name,fuzzy)<=fuzzy)rank=4;
            else continue;
            var distance=from is {} p?Math.Sqrt((x[i]-p.X)*(x[i]-p.X)+(y[i]-p.Y)*(y[i]-p.Y)+(z[i]-p.Z)*(z[i]-p.Z)):0;
            found.Add(new(i,rank,distance));
        }
        found.Sort((a,b)=>a.Rank!=b.Rank?a.Rank.CompareTo(b.Rank):a.DistanceLy!=b.DistanceLy?a.DistanceLy.CompareTo(b.DistanceLy)
            :string.CompareOrdinal(names[a.Row],names[b.Row]) is var c&&c!=0?c:addresses[a.Row].CompareTo(addresses[b.Row]));
        return found.Count>limit?found.GetRange(0,limit):found;
    }

    /// <summary>The exact (case- and space-insensitive) name match nearest to <paramref name="from"/>, else null.</summary>
    internal int? Exact(string name,(double X,double Y,double Z)? from)=>Search(name,from,1) is [{Rank:0} hit]?hit.Row:null;

    /// <summary>Lower-case invariant with runs of white space collapsed to one space and trimmed.</summary>
    internal static string Fold(string text)=>string.Join(' ',text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    /// <summary>The Levenshtein distance of <paramref name="q"/> to the best prefix of <paramref name="name"/> (length q +- bound), early exit above <paramref name="bound"/>.</summary>
    private static int PrefixDistance(string q,string name,int bound)
    {
        var m=q.Length;var n=Math.Min(name.Length,m+bound);
        if(n<m-bound)return bound+1;
        Span<int> previous=stackalloc int[n+1];Span<int> current=stackalloc int[n+1];
        for(var j=0;j<=n;j++)previous[j]=j;
        for(var i=1;i<=m;i++)
        {
            current[0]=i;var best=current[0];
            for(var j=1;j<=n;j++)
            {
                var cost=q[i-1]==name[j-1]?0:1;
                current[j]=Math.Min(Math.Min(previous[j]+1,current[j-1]+1),previous[j-1]+cost);
                if(current[j]<best)best=current[j];
            }
            if(best>bound)return bound+1;
            var swap=previous;previous=current;current=swap;
        }
        // The query against any prefix of length m-bound..n (insertions/deletions at the end are free: it is a prefix match).
        var result=int.MaxValue;
        for(var j=Math.Max(0,m-bound);j<=n;j++)result=Math.Min(result,previous[j]);
        return result;
    }
}

/// <summary>
/// The live catalogue of the data authority: built once from the packs on a background thread (<see cref="Current"/> starts it on first use;
/// a store transaction never waits for it), so search and plan answer catalog_loading until it is ready. The pack is resolved by the caller of
/// <see cref="Current"/> (inside the store transaction: the live pack open is not synchronized) and handed to the build, which reads only its
/// files. No pack yet, or a transient read failure: retried after <see cref="RetrySeconds"/>; a content error (no digest) is final for the
/// process. Tests inject a catalogue with <see cref="Override"/>.
/// </summary>
internal sealed class NativeCarrierRouteCatalogSource(Func<EconomyPack?> openPack,Func<string?> galaxyRoot,Func<long>? clock=null)
{
    internal const long RetrySeconds=30;
    private readonly object gate=new();
    private NativeCarrierRouteCatalog? ready,injected;
    private Task? building;
    private long retryAt;
    private bool final;
    private readonly Func<long> now=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    /// <summary>Test seam: this catalogue instead of the packs (null: the packs again).</summary>
    internal void Override(NativeCarrierRouteCatalog? catalog){lock(gate)injected=catalog;}

    /// <summary>The catalogue when ready, else null (a build is started in the background when none runs).</summary>
    internal NativeCarrierRouteCatalog? Current()
    {
        lock(gate)
        {
            if(injected is not null)return injected;
            if(ready is not null)return ready;
            if(final||building is not null||now()<retryAt)return null;
            EconomyPack? pack;
            try{pack=openPack();}
            catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException){pack=null;}
            if(pack is null){retryAt=now()+RetrySeconds;return null;}
            building=Task.Factory.StartNew(()=>Build(pack),CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
            return null;
        }
    }

    /// <summary>
    /// The catalogue's coordinates of <paramref name="system"/> (address masked), or null when it is not in the catalogue or the catalogue is not
    /// ready (a build is started as by <see cref="Current"/>). The jump validator's fallback after the economy pack's market shards.
    /// </summary>
    internal double[]? Coords(ulong system)=>Current() is {} catalog&&catalog.Row(system) is {} row&&catalog.Coords(row) is var (x,y,z)?[x,y,z]:null;

    /// <summary>A build is running (<see cref="Current"/> answers null for now, not for good).</summary>
    internal bool Building{get{lock(gate)return building is not null;}}
    /// <summary>Waits for a running build (tests and tools only; never inside a store transaction).</summary>
    internal void Wait(){Task? running;lock(gate)running=building;running?.Wait();}

    private void Build(EconomyPack pack)
    {
        // A background build on the game PC: below the game's own threads.
        try{Thread.CurrentThread.Priority=ThreadPriority.BelowNormal;}catch(Exception error)when(error is ThreadStateException or PlatformNotSupportedException){}
        long started=System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var catalog=NativeCarrierRouteCatalog.FromPacks(pack,galaxyRoot());
            lock(gate){ready=catalog;building=null;}
            OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.route.catalog.ready","The carrier route catalogue is ready.",
                new Dictionary<string,string?>{["systems"]=catalog.Count.ToString(CultureInfo.InvariantCulture),
                    ["anchored"]=catalog.AnchoredCount.ToString(CultureInfo.InvariantCulture),
                    ["ms"]=System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("0",CultureInfo.InvariantCulture)});
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            lock(gate){retryAt=now()+RetrySeconds;building=null;}
            OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.route.catalog.failed","The carrier route catalogue could not be read; retried later.",exception:error);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            lock(gate){final=true;building=null;}
            OfflineDiagnostics.Current?.Write("error","business.carrier","carrier.route.catalog.failed","The carrier route catalogue cannot be built; routes are unavailable.",exception:error);
        }
    }
}
