namespace DangerouslyOffline.Core.Economy.FactionWars;

/// <summary>One faction of a system as the daily pass sees it.</summary>
public readonly record struct FwFaction(string Name,double Influence);
/// <summary>One conflict of a system as served (phase pending/active/recovering).</summary>
public readonly record struct FwConflict(string Type,string A,string B,string Phase,int Fought,int WonA,int WonB);
/// <summary>
/// One populated system at the start of a day: simulated (its BGS state) or not (the pack snapshot; the pass overlays its own strategic owner
/// deltas). Built by the host from what it already holds (no pack read).
/// </summary>
public sealed record FwSystem(ulong Address,bool Simulated,string Controller,IReadOnlyList<FwFaction> Factions,IReadOnlyDictionary<ulong,string> Owners,IReadOnlyList<FwConflict> Conflicts);

/// <summary>
/// What the faction-wars model reads of the galaxy, built once per pack load: the wealth index (with coordinates), each faction's traits
/// (allegiance, government, ethos) and its faction-index home. Pure lookups.
/// </summary>
public sealed class FactionWarWorld
{
    public required WealthIndex Wealth{get;init;}
    public required Func<string,FactionTraits?> Traits{get;init;}
    /// <summary>The faction index's home system of a faction (0 unknown).</summary>
    public required Func<string,ulong> Home{get;init;}
    /// <summary>The pack's served security level of a system (0 anarchy .. 3 high; null: 2 everywhere), the start of its 6.10 security drift.</summary>
    public Func<ulong,double>? Security{get;init;}
    /// <summary>Anchors (Q7: the EDO_BGS_BACKGROUND anchors on a server, the hubs in the harness) with the radius that must never go long without a war.</summary>
    public IReadOnlyList<(ulong Address,double RadiusLy)> Anchors{get;init;}=[];
    /// <summary>Round 3 (FW-D42 Q1): the on-foot settlements (market ids) of a system that can hold a ground fight; null: unknown (any asset counts).</summary>
    public Func<ulong,IReadOnlyCollection<ulong>?>? Settlements{get;init;}
    /// <summary>S3: markets (system, market id) with a Military economy, from the host's world build (the harness registers them on the policy instead).</summary>
    public Func<ulong,ulong,bool>? Military{get;init;}
    private NeighbourGrid? grid;
    /// <summary>The neighbour grid over the wealth index (built on first use; a host that adds systems later calls <see cref="ResetGrid"/>).</summary>
    public NeighbourGrid Grid=>Volatile.Read(ref grid)??Interlocked.CompareExchange(ref grid,new(Wealth.Systems.Where(s=>s.Coords is not null).Select(s=>(s.Address,s.Coords!.Value)),20),null)??grid!;
    public void ResetGrid()=>Volatile.Write(ref grid,null);
    public static double Distance((double X,double Y,double Z) a,(double X,double Y,double Z) b)=>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y)+(a.Z-b.Z)*(a.Z-b.Z));
}

/// <summary>A uniform grid over system coordinates for "systems within r ly" (r up to the cell size answers from 27 cells).</summary>
public sealed class NeighbourGrid
{
    private readonly double cell;
    private readonly Dictionary<(int,int,int),List<(ulong Address,(double X,double Y,double Z) At)>> cells=new();
    public NeighbourGrid(IEnumerable<(ulong Address,(double X,double Y,double Z) At)> systems,double cellLy)
    {
        cell=cellLy;
        foreach(var s in systems.OrderBy(s=>s.Address))
        {
            var key=Key(s.At);
            if(!cells.TryGetValue(key,out var list))cells[key]=list=[];
            list.Add(s);
        }
    }
    private (int,int,int) Key((double X,double Y,double Z) p)=>((int)Math.Floor(p.X/cell),(int)Math.Floor(p.Y/cell),(int)Math.Floor(p.Z/cell));
    /// <summary>Systems within <paramref name="radius"/> ly of <paramref name="at"/> (address order within each cell; the caller sorts when order matters).</summary>
    public IEnumerable<(ulong Address,double Distance)> Within((double X,double Y,double Z) at,double radius)
    {
        var (cx,cy,cz)=Key(at);var span=(int)Math.Ceiling(radius/cell);
        for(var x=cx-span;x<=cx+span;x++)for(var y=cy-span;y<=cy+span;y++)for(var z=cz-span;z<=cz+span;z++)
            if(cells.TryGetValue((x,y,z),out var list))
                foreach(var s in list){var d=FactionWarWorld.Distance(at,s.At);if(d<=radius)yield return (s.Address,d);}
    }
}
