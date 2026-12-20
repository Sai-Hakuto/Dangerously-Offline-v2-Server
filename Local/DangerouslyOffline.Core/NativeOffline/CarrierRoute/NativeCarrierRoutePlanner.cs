using System.Diagnostics;

namespace DangerouslyOffline.Core;

/// <summary>
/// The carrier route planner (CARRIER-ROUTE.md section 3, POLICY): pure, no state. A hop-layered search over the catalogue's 500 ly grid from
/// the carrier's position to a destination; an edge joins two systems at most <see cref="EdgeLy"/> apart. Layer k holds systems first reached
/// in k hops, each with the parent that gives it the shortest total distance among the previous layer, so the route found has the fewest hops
/// the search sees and, for those, the shortest distance through the kept layers. A system is checked with <c>allowed</c> (permit, anchor) only
/// when it is kept for a layer. Bounded by a node budget and a time budget (the plan runs inside a dispatch transaction).
/// <para>Beam (POLICY): in the Bubble a system has ~10^5 neighbours within 500 ly, so an exact search cannot finish in the budget (MEASURED,
/// 2026-10-29 pack, Release: an exact lexicographic A* expanded 7,184 systems in 1.5 s without reaching Colonia). Each layer keeps the
/// <see cref="BeamWidths"/>[0] systems nearest the destination (ties: shorter distance so far); a system not kept stays reachable by a later
/// layer, so a route can still bend around a gap. Where systems are sparse (where routes bend) a layer is smaller than the beam and the search is
/// exact there. A beam that finds no route is repeated wider; "gap" is answered when a layer reaches nothing new without anything pruned.</para>
/// </summary>
internal static class NativeCarrierRoutePlanner
{
    /// <summary>POLICY: 0.5 ly under the validator's range (NativeCarrierManagement.MaximumRange), so a hop at the edge never flips to 414 by rounding.</summary>
    internal const double EdgeLy=NativeCarrierManagement.MaximumRange-0.5;
    /// <summary>POLICY: at most this many systems kept per hop layer, widened once when the first search finds no route.</summary>
    internal static readonly int[] BeamWidths=[256,1024];
    /// <summary>POLICY: at most this many layer systems expanded and this much wall time per plan.</summary>
    internal const int DefaultExpansionBudget=200_000;
    internal static readonly TimeSpan DefaultTimeBudget=TimeSpan.FromMilliseconds(1500);

    internal sealed record Hop(ulong Address,string Name,double X,double Y,double Z,double DistanceLy);
    /// <summary>A found route (<see cref="Hops"/>: every hop after the start, the destination last) or a failure: gap (no path), budget, unknown_destination, unknown_start.</summary>
    internal sealed record Result(IReadOnlyList<Hop>? Hops,string? Failure,int Expanded,double ElapsedMs);

    /// <param name="allowed">The stop check of a waypoint (not the start; the destination is checked by the caller before planning).</param>
    /// <param name="outside">The destination's coordinates and name when it is not in the catalogue (an unpopulated system a commander reported, e.g.
    /// one being colonised): it is then only the last hop, every waypoint stays a catalogue system. Ignored for a catalogue destination.</param>
    internal static Result Plan(NativeCarrierRouteCatalog catalog,ulong startAddress,(double X,double Y,double Z) start,ulong destination,Func<ulong,bool> allowed,
        double range=EdgeLy,int expansionBudget=DefaultExpansionBudget,TimeSpan? timeBudget=null,int[]? beams=null,(double X,double Y,double Z,string Name)? outside=null)
    {
        var clock=Stopwatch.StartNew();var budget=timeBudget??DefaultTimeBudget;
        // Node ids: catalogue rows 0..n-1, n for the start (it need not be in the catalogue) and n+1 for a destination outside the catalogue. Flat
        // arrays: a Bubble layer touches ~10^5 systems, so per-node dictionary work would dominate.
        var n=catalog.Count;var Start=n;
        int goal;(double X,double Y,double Z) target;
        if(catalog.Row(destination) is {} listed){goal=listed;target=catalog.Coords(listed);}
        else if(outside is {} place&&double.IsFinite(place.X)&&double.IsFinite(place.Y)&&double.IsFinite(place.Z)){goal=n+1;target=(place.X,place.Y,place.Z);}
        else return new(null,"unknown_destination",0,0);
        if(!double.IsFinite(start.X)||!double.IsFinite(start.Y)||!double.IsFinite(start.Z))return new(null,"unknown_start",0,0);
        var virtualGoal=goal>n;
        var best=new double[n+2];var parent=new int[n+2];var kept=new bool[n+2];var verdicts=new sbyte[n];
        var startRow=catalog.Row(startAddress)??-1;
        var expanded=0;var limit=range*range;
        var touched=new List<int>();
        foreach(var width in beams??BeamWidths)
        {
            Array.Fill(best,double.PositiveInfinity);Array.Fill(parent,-1);Array.Clear(kept);
            if(startRow>=0)kept[startRow]=true;   // the start's own row is never a waypoint
            best[Start]=0;kept[Start]=true;
            var layer=new List<int>{Start};var pruned=false;
            for(var hop=1;hop<=NativeCarrierRoute.MaximumHops;hop++)
            {
                touched.Clear();
                foreach(var node in layer)
                {
                    if(++expanded>expansionBudget||(expanded&15)==0&&clock.Elapsed>budget)return new(null,"budget",expanded,clock.Elapsed.TotalMilliseconds);
                    var at=node==Start?start:catalog.Coords(node);
                    var (cx,cy,cz)=(NativeCarrierRouteCatalog.Cell(at.X),NativeCarrierRouteCatalog.Cell(at.Y),NativeCarrierRouteCatalog.Cell(at.Z));
                    var so=best[node];
                    for(var dx=-1;dx<=1;dx++)for(var dy=-1;dy<=1;dy++)for(var dz=-1;dz<=1;dz++)
                    {
                        var (first,count)=catalog.CellRows(cx+dx,cy+dy,cz+dz);
                        for(var row=first;row<first+count;row++)
                        {
                            if(kept[row])continue;
                            var p=catalog.Coords(row);
                            var ddx=p.X-at.X;var ddy=p.Y-at.Y;var ddz=p.Z-at.Z;
                            var squared=ddx*ddx+ddy*ddy+ddz*ddz;
                            if(squared>limit)continue;
                            var g=so+Math.Sqrt(squared);
                            if(double.IsPositiveInfinity(best[row]))touched.Add(row);
                            else if(g>=best[row])continue;
                            best[row]=g;parent[row]=node;
                        }
                    }
                    // A destination outside the catalogue is reached from any kept node within range (never a waypoint itself).
                    if(virtualGoal)
                    {
                        var gx=target.X-at.X;var gy=target.Y-at.Y;var gz=target.Z-at.Z;
                        var reach=gx*gx+gy*gy+gz*gz;
                        if(reach<=limit&&so+Math.Sqrt(reach) is var g&&g<best[goal]){best[goal]=g;parent[goal]=node;}
                    }
                }
                if(!double.IsPositiveInfinity(best[goal]))
                    return new(Path(catalog,parent,goal,start,Start,virtualGoal?(destination,target,outside!.Value.Name):null),null,expanded,clock.Elapsed.TotalMilliseconds);
                if(touched.Count==0)break;
                // The next layer: the allowed systems nearest the destination, at most the beam width.
                if(touched.Count>width)pruned=true;
                var order=touched.ToArray();var keys=new double[order.Length];
                for(var i=0;i<order.Length;i++)keys[i]=Remaining(catalog,order[i],target);
                Array.Sort(keys,order);   // deterministic: the scan order is
                layer=new List<int>(Math.Min(width,order.Length));
                foreach(var row in order)
                {
                    if(layer.Count<width)
                    {
                        // The stop check may read a sidecar (the live fallback): the time budget holds here too.
                        if(verdicts[row]==0)
                        {
                            if(clock.Elapsed>budget)return new(null,"budget",expanded,clock.Elapsed.TotalMilliseconds);
                            verdicts[row]=allowed(catalog.Address(row))?(sbyte)1:(sbyte)-1;
                        }
                        if(verdicts[row]>0){kept[row]=true;layer.Add(row);continue;}
                        kept[row]=true;   // refused: never a waypoint
                    }
                    // Not kept: reachable again from a later layer.
                    if(!kept[row]){best[row]=double.PositiveInfinity;parent[row]=-1;}
                }
                if(layer.Count==0)break;
            }
            if(!pruned)return new(null,"gap",expanded,clock.Elapsed.TotalMilliseconds);
        }
        return new(null,"gap",expanded,clock.Elapsed.TotalMilliseconds);
    }

    private static double Remaining(NativeCarrierRouteCatalog catalog,int row,(double X,double Y,double Z) target)=>Distance(catalog.Coords(row),target);

    internal static double Distance((double X,double Y,double Z) a,(double X,double Y,double Z) b)
        =>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y)+(a.Z-b.Z)*(a.Z-b.Z));

    /// <param name="outside">The destination outside the catalogue (node startNode + 1): its address, coordinates and name.</param>
    private static List<Hop> Path(NativeCarrierRouteCatalog catalog,int[] parent,int goal,(double X,double Y,double Z) start,int startNode,
        (ulong Address,(double X,double Y,double Z) At,string Name)? outside)
    {
        var rows=new List<int>();
        for(var node=goal;node!=startNode;node=parent[node])rows.Add(node);
        rows.Reverse();
        var hops=new List<Hop>(rows.Count);var previous=start;
        foreach(var row in rows)
        {
            if(row>startNode&&outside is {} last){hops.Add(new(last.Address,last.Name,last.At.X,last.At.Y,last.At.Z,Distance(previous,last.At)));break;}
            var p=catalog.Coords(row);
            hops.Add(new(catalog.Address(row),catalog.Name(row),p.X,p.Y,p.Z,Distance(previous,p)));
            previous=p;
        }
        return hops;
    }

    /// <summary>
    /// Tritium per hop with the jump fuel formula (NativeCarrierManagement.FuelCost) as the carrier burns it, with the owner's automatic top-up
    /// (POLICY, NativeCarrierManagement.AutofillTritium): before each hop a depot below 30 % of <paramref name="capacity"/> takes tritium from the
    /// <paramref name="stored"/> tonnes of the carrier's cargo hold (used space falls by what the depot gains, so the jump mass is unchanged). After the
    /// first hop that runs short the depot is taken as 0 (a lower bound until a refuel). Returns the per-hop cost, the total and the first hop
    /// (1-based) whose cost exceeds the depot after the top-up, else null.
    /// <para><paramref name="lastMinimum"/>: the least the final hop costs (a support call charges at least the support price, CARRIER-SUPPORT.md 5.0).</para>
    /// </summary>
    internal static (int[] PerHop,int Total,int? FirstShort) Tritium(IReadOnlyList<double> distances,int usedSpace,int fuel,bool squadron,int capacity=0,int stored=0,int lastMinimum=0)
    {
        var costs=new int[distances.Count];var left=fuel;int? shortAt=null;var total=0;
        for(var i=0;i<distances.Count;i++)
        {
            if(stored>0&&left>=0&&NativeCarrierManagement.BelowAutofill(left,capacity))
            {
                var moved=Math.Min(stored,capacity-left);
                if(moved>0){stored-=moved;left+=moved;usedSpace=Math.Max(0,usedSpace-moved);}
            }
            var cost=NativeCarrierManagement.FuelCost(usedSpace,Math.Max(0,left),squadron,distances[i]);
            if(i==distances.Count-1)cost=Math.Max(cost,lastMinimum);
            costs[i]=cost;total+=cost;
            if(shortAt is null&&cost>left)shortAt=i+1;
            left-=cost;
        }
        return (costs,total,shortAt);
    }

    /// <summary>
    /// POLICY (owner rule 2026-11-08): the tritium of the way back. The return route is the outbound one reversed: the hop graph is undirected with
    /// symmetric costs, so the reversed minimum-hop, shortest path is a minimum-hop, shortest path from the destination back to the start (the same
    /// planner's answer). The round trip is simulated as one sequence (outbound, then back) from the depot and the stored tritium with the top-up;
    /// returns the return leg's tonnes, the round trip's need and whether it runs short anywhere.
    /// </summary>
    internal static (int ReturnTritium,int RoundTrip,bool Short) Return(IReadOnlyList<double> distances,int usedSpace,int fuel,bool squadron,int capacity,int stored)
    {
        var both=distances.Concat(distances.Reverse()).ToArray();
        var (costs,total,firstShort)=Tritium(both,usedSpace,fuel,squadron,capacity,stored);
        return (costs.Skip(distances.Count).Sum(),total,firstShort is not null);
    }

    /// <summary>
    /// The hop timeline with the original timing (NativeCarrierManagement: departure on a whole minute 14-15 min after the request, 72 s jump,
    /// 290 s cooldown before the next request): the departure and arrival of each of <paramref name="hops"/> hops when the first is requested at
    /// <paramref name="firstRequest"/>.
    /// </summary>
    internal static (long Departure,long Arrival)[] Timeline(long firstRequest,int hops)
    {
        var result=new (long,long)[Math.Max(0,hops)];var request=firstRequest;
        for(var i=0;i<result.Length;i++)
        {
            var departure=NativeCarrierManagement.DepartureFor(request);var arrival=departure+NativeCarrierManagement.JumpSeconds;
            result[i]=(departure,arrival);request=arrival+NativeCarrierManagement.PostJumpCooldown;
        }
        return result;
    }
}
