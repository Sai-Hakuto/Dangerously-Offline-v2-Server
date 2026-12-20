using System.Diagnostics;
using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>One populated pack system near a point: its address, its distance (ly, from the index's single-precision pack coordinates) and the
/// Anarchy hint (the digest lists an Anarchy controller, or the faction index homes an Anarchy faction there). The hint only orders the pirate
/// search; the pack system's own faction table decides.</summary>
internal readonly record struct NativeMissionNeighbour(ulong System,double DistanceLy,bool AnarchyHint);

/// <summary>What the daily digest says of a populated system's controlling faction, as the economy already holds it (no shard is read).</summary>
/// <param name="Population">The digest's population of the system (0 when the index was built without it).</param>
internal readonly record struct NativeSystemController(string Faction,string State,string PrimaryEconomy,long Population=0);

/// <summary>
/// The mission neighbour index: every populated system of the economy pack with its pack (Sol-relative) coordinates, in a grid of
/// <see cref="CellLy"/> cells, so "the nearest systems within 50 ly" scans at most 27 cells instead of the galaxy.
/// <para>Source: the pack's daily digest (digest/, sha256-verified through the pack manifest's dailyDigestSha256; 154,498 populated rows in the
/// 2026-10-29 pack), plus the faction index (factions.json) for the Anarchy hint. No shard is read: the 13 shards holding the 787 populated
/// systems within 50 ly of Leesti are 13..36 MB of gzip each (about 200 MB of JSON for the largest). Market presence, renderability and the
/// controlling faction are not in the digest; the mission picker checks them on the pack system it actually uses, with a bounded number of
/// probes (<see cref="NativeMissionServices.MaximumNeighbourProbes"/>).</para>
/// <para>Memory: an address, three floats and a flag per system (21 bytes) plus one dictionary entry per occupied cell and one per system
/// (address to row, for <see cref="Coordinates"/>; about 24 bytes, 3.7 MB for 154,498 systems). Immutable once built,
/// so queries need no lock. MEASURED (2026-11-03, 2026-10-29 pack, Debug build): 154,498 systems in 10,960 cells, built in about 1.0 s on a
/// background thread (digest verification and parsing; the faction index load, 0.4 s, is shared with the starsystem documents), 7.2 MB
/// retained heap; a 50 ly query around Leesti (787 systems in range, nearest 64 returned) takes about 0.26 ms.</para>
/// </summary>
internal sealed class NativeMissionNeighbourIndex
{
    internal const double CellLy=50;
    /// <summary>Bound on indexed systems (the digest itself allows 1024 pages of 20,000 rows).</summary>
    internal const int MaximumSystems=DailyDigestPack.MaximumPages*DailyDigestPack.MaximumPageSize;
    private readonly ulong[] addresses;
    private readonly float[] x,y,z;
    private readonly bool[] anarchy;
    private readonly Dictionary<long,(int Start,int Count)> cells;
    /// <summary>Row of each indexed address (<see cref="Coordinates"/>).</summary>
    private readonly Dictionary<ulong,int> rows;
    /// <summary>The digest's controller facts per row, the strings shared (null: the index was built without them).</summary>
    private readonly (string Faction,string State,string Economy,long Population)[]? controllers;
    internal int Count=>addresses.Length;
    internal int Cells=>cells.Count;
    /// <summary>Approximate heap bytes of the arrays and the cell map (diagnostics).</summary>
    internal long Bytes=>addresses.LongLength*(8+4*3+1)+cells.Count*40L+rows.Count*24L+(controllers?.LongLength*32L??0);

    private NativeMissionNeighbourIndex(ulong[] addresses,float[] x,float[] y,float[] z,bool[] anarchy,Dictionary<long,(int,int)> cells,IEnumerable<(ulong Address,NativeSystemController Controller)>? facts)
    {
        this.addresses=addresses;this.x=x;this.y=y;this.z=z;this.anarchy=anarchy;this.cells=cells;
        rows=new(addresses.Length);for(var i=0;i<addresses.Length;i++)rows[addresses[i]]=i;
        if(facts is null)return;
        controllers=new (string,string,string,long)[addresses.Length];
        foreach(var (address,fact) in facts)if(rows.TryGetValue(address&FactionIdentity.SystemMask,out var row))controllers[row]=(fact.Faction,fact.State,fact.PrimaryEconomy,fact.Population);
    }
    /// <summary>The digest's controller facts of an indexed system; null for an address the digest does not list or one without a controller.</summary>
    internal NativeSystemController? Controller(ulong address)=>
        controllers is not null&&rows.TryGetValue(address&FactionIdentity.SystemMask,out var i)&&controllers[i].Faction is {Length:>0} faction?new(faction,controllers[i].State,controllers[i].Economy,controllers[i].Population):null;
    /// <summary>The pack coordinates (single precision, as indexed) of an indexed populated system, else null (an address the digest does not
    /// list: unpopulated, synthesized or unknown).</summary>
    internal (double X,double Y,double Z)? Coordinates(ulong address)=>rows.TryGetValue(address&FactionIdentity.SystemMask,out var i)?(x[i],y[i],z[i]):null;

    /// <summary>Builds the index from rows (address, pack coordinates, Anarchy hint). Rows with address 0 or non-finite coordinates are skipped;
    /// a repeated address keeps its first row.</summary>
    internal static NativeMissionNeighbourIndex Create(IEnumerable<(ulong Address,double X,double Y,double Z,bool Anarchy)> rows,Func<IEnumerable<(ulong Address,NativeSystemController Controller)>>? facts=null)
    {
        var list=new List<(long Key,ulong Address,float X,float Y,float Z,bool Anarchy)>();var seen=new HashSet<ulong>();
        foreach(var (address,px,py,pz,flag) in rows)
        {
            if(address==0||!double.IsFinite(px)||!double.IsFinite(py)||!double.IsFinite(pz)||!seen.Add(address&FactionIdentity.SystemMask))continue;
            if(list.Count>=MaximumSystems)throw new InvalidDataException("The mission neighbour index exceeds its system bound.");
            list.Add((Key(Cell(px),Cell(py),Cell(pz)),address&FactionIdentity.SystemMask,(float)px,(float)py,(float)pz,flag));
        }
        list.Sort((a,b)=>a.Key!=b.Key?a.Key.CompareTo(b.Key):a.Address.CompareTo(b.Address));
        var n=list.Count;
        var addresses=new ulong[n];var xs=new float[n];var ys=new float[n];var zs=new float[n];var flags=new bool[n];
        var cells=new Dictionary<long,(int,int)>();
        for(var i=0;i<n;i++)
        {
            var row=list[i];addresses[i]=row.Address;xs[i]=row.X;ys[i]=row.Y;zs[i]=row.Z;flags[i]=row.Anarchy;
            cells[row.Key]=cells.TryGetValue(row.Key,out var cell)?(cell.Item1,cell.Item2+1):(i,1);
        }
        return new(addresses,xs,ys,zs,flags,cells,facts?.Invoke());
    }

    /// <summary>
    /// Builds the index from an opened pack: the daily digest's populated rows (pack coordinates; the served page adds
    /// <see cref="DailyDigestDocument.CoordinateOffset"/>, the rows do not) and the Anarchy hint from the digest controller government and
    /// from the faction index homes. Throws InvalidDataException when the pack has no daily digest or a page is invalid.
    /// </summary>
    internal static NativeMissionNeighbourIndex FromPack(EconomyPack pack)
    {
        if(pack.DailyDigestSha256 is not {} hash)throw new InvalidDataException("The economy pack has no daily digest (populated systems with coordinates).");
        var digest=DailyDigestPack.Load(pack.Root,hash);
        var homes=new HashSet<ulong>();
        FactionIndex? factions=null;
        // An unavailable required index only loses the faction-home half of the hint.
        try{factions=pack.FactionIndex;}catch(InvalidDataException){}
        if(factions is not null)
            foreach(var name in factions.Names)
                if(factions.Find(name) is {} entry&&entry.Home!=0&&entry.Government.Length>0&&NativeMissionFamily.Government(entry.Government)=="Anarchy")homes.Add(entry.Home&FactionIdentity.SystemMask);
        // The controller facts are kept with the strings shared (about 10 MB for the whole digest; a row object per system would be about 100 MB).
        var pool=new Dictionary<string,string>(StringComparer.Ordinal);
        var facts=new List<(ulong,NativeSystemController)>();
        string Shared(string text){if(pool.TryGetValue(text,out var known))return known;pool[text]=text;return text;}
        return Create(Rows(),()=>facts);
        IEnumerable<(ulong,double,double,double,bool)> Rows()
        {
            for(var page=0;page<digest.Pages;page++)
                foreach(var row in digest.ReadPage(page))
                {
                    if(row.ControllingFaction.Length>0)facts.Add((row.Address,new(Shared(row.ControllingFaction),Shared(row.State),Shared(row.PrimaryEconomy),row.Population)));
                    yield return (row.Address,row.X,row.Y,row.Z,
                        row.ControllingGovernment.Length>0&&NativeMissionFamily.Government(row.ControllingGovernment)=="Anarchy"||homes.Contains(row.Address));
                }
        }
    }

    /// <summary>
    /// The indexed systems within <paramref name="radiusLy"/> of <paramref name="point"/>, nearest first (ties by address), at most
    /// <paramref name="maximum"/>, never <paramref name="exclude"/> (compared by system address).
    /// </summary>
    internal IReadOnlyList<NativeMissionNeighbour> Near((double X,double Y,double Z) point,ulong exclude,double radiusLy,int maximum)
    {
        if(maximum<=0||!(radiusLy>=0)||!double.IsFinite(point.X)||!double.IsFinite(point.Y)||!double.IsFinite(point.Z)||addresses.Length==0)return [];
        radiusLy=Math.Min(radiusLy,4*CellLy);
        exclude&=FactionIdentity.SystemMask;
        var limit=radiusLy*radiusLy;var found=new List<NativeMissionNeighbour>();
        for(var cx=Cell(point.X-radiusLy);cx<=Cell(point.X+radiusLy);cx++)
        for(var cy=Cell(point.Y-radiusLy);cy<=Cell(point.Y+radiusLy);cy++)
        for(var cz=Cell(point.Z-radiusLy);cz<=Cell(point.Z+radiusLy);cz++)
        {
            if(!cells.TryGetValue(Key(cx,cy,cz),out var cell))continue;
            for(var i=cell.Start;i<cell.Start+cell.Count;i++)
            {
                if(addresses[i]==exclude)continue;
                var dx=x[i]-point.X;var dy=y[i]-point.Y;var dz=z[i]-point.Z;var squared=dx*dx+dy*dy+dz*dz;
                if(squared<=limit)found.Add(new(addresses[i],Math.Sqrt(squared),anarchy[i]));
            }
        }
        found.Sort((a,b)=>a.DistanceLy!=b.DistanceLy?a.DistanceLy.CompareTo(b.DistanceLy):a.System.CompareTo(b.System));
        return found.Count>maximum?found.GetRange(0,maximum):found;
    }

    /// <summary>The occupied grid cells a sphere touches (the neighbour field's memo key: its cost follows the sphere, never the galaxy).</summary>
    internal IReadOnlyList<long> CellKeysNear((double X,double Y,double Z) point,double radiusLy)
    {
        if(!(radiusLy>=0)||!double.IsFinite(point.X)||!double.IsFinite(point.Y)||!double.IsFinite(point.Z))return [];
        var found=new List<long>();
        for(var cx=Cell(point.X-radiusLy);cx<=Cell(point.X+radiusLy);cx++)
        for(var cy=Cell(point.Y-radiusLy);cy<=Cell(point.Y+radiusLy);cy++)
        for(var cz=Cell(point.Z-radiusLy);cz<=Cell(point.Z+radiusLy);cz++)
            if(cells.ContainsKey(Key(cx,cy,cz)))found.Add(Key(cx,cy,cz));
        return found;
    }
    /// <summary>The indexed systems of one grid cell, in address order.</summary>
    internal IEnumerable<(ulong Address,float X,float Y,float Z)> InCell(long key)
    {
        if(!cells.TryGetValue(key,out var cell))yield break;
        for(var i=cell.Start;i<cell.Start+cell.Count;i++)yield return (addresses[i],x[i],y[i],z[i]);
    }
    /// <summary>The address at a row (for samples).</summary>
    internal ulong AddressAt(int row)=>addresses[row];

    private static int Cell(double value)=>(int)Math.Clamp(Math.Floor(value/CellLy),-(1<<20),(1<<20)-1);
    private static long Key(int cx,int cy,int cz)=>((long)(cx+(1<<20))<<42)|((long)(cy+(1<<20))<<21)|(long)(cz+(1<<20));
}

/// <summary>
/// The live neighbour source of the mission world: builds <see cref="NativeMissionNeighbourIndex"/> from the economy pack once, on a background
/// thread (<see cref="Start"/>; board generation runs inside a store transaction and never waits for it). Until the index is ready, and when the
/// pack has no usable digest, <see cref="Near"/> returns nothing, so boards keep the destinations they had without it. Never throws.
/// A transient read failure is retried after <see cref="RetrySeconds"/>; a content error (no digest, invalid page) is final for the process.
/// </summary>
internal sealed class NativeMissionNeighbours(Func<EconomyPack?> openPack,Func<long>? clock=null)
{
    internal const long RetrySeconds=30;
    private readonly object gate=new();
    private readonly Func<long> clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private NativeMissionNeighbourIndex? index;
    private Task? building;private bool refused;private long nextAttempt=long.MinValue;
    /// <summary>The built index (null until ready).</summary>
    internal NativeMissionNeighbourIndex? Index=>Volatile.Read(ref index);
    /// <summary>The build in progress or finished (tests wait on it); null before the first start.</summary>
    internal Task? Building{get{lock(gate)return building;}}

    /// <summary>Starts the background build when none is running or done and the pack opens; cheap and idempotent.</summary>
    internal void Start()
    {
        EconomyPack? pack;
        lock(gate)
        {
            if(index is not null||refused||building is {IsCompleted:false}||clock()<nextAttempt)return;
            nextAttempt=clock()+RetrySeconds;
        }
        try{pack=openPack();}
        catch(Exception error)when(error is not OutOfMemoryException){pack=null;}
        if(pack is null)return;
        lock(gate)
        {
            if(index is not null||refused||building is {IsCompleted:false})return;
            building=Task.Run(()=>Build(pack));
        }
    }

    private void Build(EconomyPack pack)
    {
        var watch=Stopwatch.StartNew();
        try
        {
            var built=NativeMissionNeighbourIndex.FromPack(pack);
            Volatile.Write(ref index,built);
            OfflineDiagnostics.Current?.Write("info","missions","neighbours.ready","The mission neighbour index is ready.",
                new Dictionary<string,string?>{["systems"]=built.Count.ToString(CultureInfo.InvariantCulture),["cells"]=built.Cells.ToString(CultureInfo.InvariantCulture),
                    ["bytes"]=built.Bytes.ToString(CultureInfo.InvariantCulture),["milliseconds"]=watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)});
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            OfflineDiagnostics.Current?.Write("warning","missions","neighbours.unavailable","The mission neighbour index could not be read; retried after a backoff.",exception:error);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            lock(gate)refused=true;
            OfflineDiagnostics.Current?.Write("warning","missions","neighbours.unavailable","The mission neighbour index cannot be built; missions keep the faction-home and stored-ship systems.",exception:error);
        }
    }

    /// <summary>The indexed pack coordinates of a populated system (see <see cref="NativeMissionNeighbourIndex.Coordinates"/>); null until the index is ready.</summary>
    internal (double X,double Y,double Z)? Coordinates(ulong system)
    {
        if(Index is {} ready)return ready.Coordinates(system);
        Start();
        return null;
    }

    /// <summary>The digest's controller facts of a system; null until the index is ready.</summary>
    internal NativeSystemController? Controller(ulong system)
    {
        if(Index is {} ready)return ready.Controller(system);
        Start();
        return null;
    }
    /// <summary>True when the index can never be built on this pack (no usable digest), so "not ready" will not pass.</summary>
    internal bool Refused{get{lock(gate)return refused;}}

    /// <summary>The nearest populated systems (see <see cref="NativeMissionNeighbourIndex.Near"/>); empty until the index is ready.</summary>
    internal IReadOnlyList<NativeMissionNeighbour> Near(ulong system,(double X,double Y,double Z) point,double radiusLy,int maximum)
    {
        if(Index is {} ready)return ready.Near(point,system,radiusLy,maximum);
        Start();
        return [];
    }
}
