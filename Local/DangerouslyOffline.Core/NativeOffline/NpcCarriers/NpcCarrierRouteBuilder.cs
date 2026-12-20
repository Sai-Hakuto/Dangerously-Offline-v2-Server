using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>A system the route builder may use: coordinates (light years, Sol-relative), their uncertainty, population (0 = deep space).</summary>
internal sealed record NpcCandidate(ulong Address,double X,double Y,double Z,double Uncertainty,long Population)
{
    internal bool Populated=>Population>0;
    internal NpcStop Stop(string name)=>new(Address,name,X,Y,Z,Uncertainty,Populated);
}

/// <param name="StopAllowed">The server's stop check (a carrier anchor and a servable document, NativeNpcCarriers.Verifier); called only for
/// hub candidates and for the stops of a found path (repaired locally when one fails). Null: every candidate is allowed.</param>
internal sealed record NpcBuildOptions(ulong Seed,long EpochUnix,long NowUnix,int BubbleRoutes=10,NpcCarrierNames.Corpus? Corpus=null,
    IReadOnlySet<string>? ReservedCallsigns=null,NpcScheduleSettings? Settings=null,Func<ulong,bool>? StopAllowed=null);

/// <summary>
/// Deterministic route generation (NPC-CARRIERS.md "Route builder"). Same candidates + options = the same route set, byte for byte.
/// <list type="bullet">
/// <item>Bubble loops (POLICY): hubs = the most populated systems within <see cref="BubbleRadius"/> of Sol that are not permit locked; each loop
/// starts at a hub and adds 3-7 more hubs, each 10-140 ly from the previous one (260 ly when nothing is closer), picked among the six most populated
/// eligible ones; a hub serves at most three loops.</item>
/// <item>Long-haul chains (POLICY): from a Bubble hub to Colonia (3238296097059, Jaques Station's system) and to the system nearest Sagittarius A*
/// that our data can reach (Sgr A* itself, 20578934, is never a stop). Minimum-hop breadth-first paths over populated systems first; where populated
/// systems end (no populated system within 500 ly of the frontier toward the target), the path continues over deep-space systems of the body
/// pack. Every hop is &lt;= 500 ly at its worst case (centre distance + both coordinate uncertainties).</item>
/// <item>Coordinates (EVIDENCE for the decoder): populated systems carry the economy pack's coordinates; a deep-space system's are the centre of the
/// boxel its system address encodes (<see cref="BoxelCentre"/>; checked on all 154,498 populated systems of the 2026-10-29 pack: every one lies
/// inside its decoded boxel), with half the boxel diagonal as the uncertainty. Mass codes a-d only (boxel &lt;= 80 ly).</item>
/// </list>
/// </summary>
internal static class NpcCarrierRouteBuilder
{
    internal const ulong SagittariusA=20578934,Colonia=3238296097059;
    internal static readonly (double X,double Y,double Z) SagittariusCoords=(25.21875,-20.90625,25899.96875),ColoniaCoords=(-9530.5,-910.28125,19808.125);
    internal const double BubbleRadius=220,Range=NativeCarrierManagement.MaximumRange;
    /// <summary>POLICY: long-haul stops farther than this from Sol are "beyond the Bubble edge" and rest 10-60 min (populated or not).</summary>
    internal const double BubbleEdge=300;
    internal const int HubCount=60,MaximumHubUse=3,MaximumDeepMassCode=3;

    /// <summary>
    /// The boxel centre and uncertainty (half diagonal) a system address encodes (community-documented id64 layout: mass code in bits 0-2, then z,
    /// y, x boxel and sector fields whose widths follow the mass code; sector size 1280 ly; galaxy origin -49985, -40985, -24105 ly from Sol, the
    /// same offset as <see cref="NativeSyntheticPlayers.SolOffset"/>).
    /// </summary>
    internal static (double X,double Y,double Z,double Uncertainty,int MassCode) BoxelCentre(ulong address)
    {
        var mass=(int)(address&7);var bits=7-mass;var mask=(1UL<<bits)-1;var size=10.0*(1<<mass);
        var zb=(address>>3)&mask;var zs=(address>>(3+bits))&0x7F;
        var yb=(address>>(10+bits))&mask;var ys=(address>>(10+2*bits))&0x3F;
        var xb=(address>>(16+2*bits))&mask;var xs=(address>>(16+3*bits))&0x7F;
        return (-49985+xs*1280.0+xb*size+size/2,-40985+ys*1280.0+yb*size+size/2,-24105+zs*1280.0+zb*size+size/2,size*Math.Sqrt(3)/2,mass);
    }

    internal static NpcRouteSet Build(IReadOnlyList<NpcCandidate> input,Func<ulong,bool> excluded,Func<ulong,string?> name,NpcBuildOptions options,string source="")
    {
        var settings=options.Settings??new NpcScheduleSettings();
        var candidates=input.Where(c=>c.Address!=SagittariusA&&!excluded(c.Address)&&double.IsFinite(c.X)&&double.IsFinite(c.Y)&&double.IsFinite(c.Z))
            .DistinctBy(c=>c.Address).OrderBy(c=>c.Address).ToArray();
        var populated=candidates.Where(c=>c.Populated).ToArray();
        var memo=new Dictionary<ulong,bool>();
        bool Allowed(NpcCandidate c)
        {
            if(options.StopAllowed is null)return true;
            if(!memo.TryGetValue(c.Address,out var ok))memo[c.Address]=ok=options.StopAllowed(c.Address);
            return ok;
        }
        var hubs=populated.Where(c=>Distance(c,(0,0,0))<=BubbleRadius).OrderByDescending(c=>c.Population).ThenBy(c=>c.Address)
            .Where(Allowed).Take(HubCount).ToArray();
        if(hubs.Length<4)throw new InvalidDataException("Too few populated Bubble systems to build routes.");
        string Named(NpcCandidate c)=>name(c.Address) is {Length:>0} n?n:c.Address.ToString(CultureInfo.InvariantCulture);
        var drafts=new List<(string Id,string Kind,string Region,NpcCandidate[] Stops)>();
        var use=new Dictionary<ulong,int>();var starts=new HashSet<ulong>();
        for(var r=0;r<options.BubbleRoutes;r++)
        {
            var random=new NpcRandom(NpcRandom.Mix(options.Seed,0x42554231UL,(ulong)r));
            var loop=BubbleLoop(hubs,use,starts,ref random);
            if(loop is null)continue;
            foreach(var stop in loop)use[stop.Address]=use.GetValueOrDefault(stop.Address)+1;
            starts.Add(loop[0].Address);
            drafts.Add(("bubble-"+(drafts.Count+1).ToString("00",CultureInfo.InvariantCulture),NpcRoute.Loop,"bubble",loop));
        }
        foreach(var (region,targetAddress,coords) in new[]{("colonia",Colonia,ColoniaCoords),("sagittarius",SagittariusA,SagittariusCoords)})
        {
            var random=new NpcRandom(NpcRandom.Mix(options.Seed,0x4C4F4E47UL,(ulong)region.Length));
            var start=hubs[random.Next(Math.Min(10,hubs.Length))];
            var chain=LongHaul(candidates,populated,start,targetAddress,coords);
            if(chain is not null&&options.StopAllowed is not null)
            {
                chain=Repair(chain,candidates,Allowed);
                if(chain is null)OfflineDiagnostics.Current?.Write("warning","business.carrier","npc.carrier.route.dropped",
                    "A long-haul NPC carrier route could not be repaired around stops without an anchor; it is left out.",new Dictionary<string,string?>{["region"]=region});
            }
            if(chain is {Length:>=2})drafts.Add(("longhaul-"+region,NpcRoute.Chain,region,chain));
        }
        // Identities and schedules.
        var takenCallsigns=new HashSet<string>(options.ReservedCallsigns??new HashSet<string>(),StringComparer.OrdinalIgnoreCase);
        var takenNames=new HashSet<string>(StringComparer.Ordinal);
        var routes=new List<NpcRoute>();var n=0;
        foreach(var (id,kind,region,stops) in drafts)
        {
            var random=new NpcRandom(NpcRandom.Mix(options.Seed,0x53434844UL,(ulong)routes.Count));
            var bubble=region=="bubble";
            var legs=kind==NpcRoute.Loop?stops.Length:2*(stops.Length-1);
            var slot=Minutes(bubble?Uniform(ref random,14*3600,30*3600):Uniform(ref random,9*3600,12*3600));
            // Long haul (maintainer 2026-11-02): every stop beyond the Bubble edge rests 10-60 min (seeded per stop) before its departure countdown.
            var named=stops.Select(s=>s.Stop(Named(s))).ToArray();
            if(!bubble)
                for(var i=0;i<named.Length;i++)
                    if(Distance(stops[i],(0,0,0))>BubbleEdge)named[i]=named[i] with{Rest=Minutes(Uniform(ref random,600,3600))};
            var visitsOf=kind==NpcRoute.Loop?Enumerable.Range(0,named.Length).ToArray():Enumerable.Range(0,named.Length).Concat(Enumerable.Range(1,named.Length-2).Reverse()).ToArray();
            long Period()=>visitsOf.Sum(v=>named[v].Rest is {} rest?NpcCarrierSchedule.RestSlot(rest):slot);
            if(Period()%86400==0)slot+=60;   // a period of whole days would repeat departures at the same time of day
            var headway=bubble?Uniform(ref random,8*3600,24*3600):Uniform(ref random,1*86400,2*86400);
            var count=Math.Clamp((int)Math.Round(Period()/headway),bubble?2:1,bubble?12:8);
            NpcRoute? built=null;
            for(;count>=1&&built is null;count--)
            {
                var phases=Phases(kind,named,slot,count,settings);
                if(phases is null)continue;
                var carriers=new NpcCarrierIdentity[count];
                for(var j=0;j<count;j++)
                {
                    var index=n+j+1;
                    carriers[j]=new(NpcCarrierRoutes.CarrierId(index),NpcCarrierRoutes.MarketId(index),NpcCarrierNames.Callsign(options.Seed,index,takenCallsigns),
                        NpcCarrierNames.Name(options.Seed,index,options.Corpus,takenNames),NpcCarrierNames.OwnerName(options.Seed,index),phases[j]);
                }
                built=new NpcRoute(id,kind,region,slot,named,carriers);
                n+=count;
            }
            if(built is not null)routes.Add(built);
        }
        var set=new NpcRouteSet(options.Seed,options.EpochUnix/60*60,options.NowUnix,settings,routes.ToArray(),source);
        NpcCarrierRoutes.Validate(set);
        return set;
    }

    /// <summary>Phases (slots) of <paramref name="count"/> carriers: evenly spaced, the common offset searched in quarter slots for the widest
    /// nominal arrival gap; null when even that gap cannot keep the minimum gap and a non-negative jitter.</summary>
    private static double[]? Phases(string kind,NpcStop[] stops,long slot,int count,NpcScheduleSettings settings)
    {
        var probe=new NpcRoute("probe",kind,"",slot,stops,[]);
        var visits=NpcCarrierSchedule.Visits(probe);var legs=visits.Length;
        var slots=NpcCarrierSchedule.Slots(probe,visits);
        var offsets=new long[legs+1];for(var k=0;k<legs;k++)offsets[k+1]=offsets[k]+slots[k];
        var mean=offsets[^1]/legs;
        var spacing=legs/(double)count;
        double[]? best=null;long bestGap=-1;
        // Only the relative spacing matters for a loop; a chain's out-and-back visits need the offset search.
        var steps=kind==NpcRoute.Loop?1:Math.Max(1,(int)Math.Ceiling(spacing*4));
        for(var s=0;s<steps;s++)
        {
            var phases=Enumerable.Range(0,count).Select(j=>Math.Round((j*spacing+s*0.25)%legs,4)).ToArray();
            var gap=NpcCarrierSchedule.NominalGap(visits,stops.Length,offsets,offsets[^1],phases.Select(p=>NpcCarrierSchedule.PhaseSeconds(p,mean)).ToArray(),
                stop=>stops[stop].Rest is null);
            if(gap>bestGap){bestGap=gap;best=phases;}
        }
        var plan=probe with{Carriers=best!.Select((p,j)=>new NpcCarrierIdentity((ulong)j,0,"","","",p)).ToArray()};
        return NpcCarrierSchedule.Plan(plan,settings,0,0) is null?null:best;
    }

    private static NpcCandidate[]? BubbleLoop(NpcCandidate[] hubs,Dictionary<ulong,int> use,HashSet<ulong> starts,ref NpcRandom random)
    {
        var open=hubs.Take(40).Where(h=>!starts.Contains(h.Address)&&use.GetValueOrDefault(h.Address)<MaximumHubUse).ToArray();
        if(open.Length==0)return null;
        var start=open[random.Next(open.Length)];
        var size=4+random.Next(5);
        var loop=new List<NpcCandidate>{start};
        while(loop.Count<size)
        {
            var current=loop[^1];
            NpcCandidate[] options=[];
            foreach(var reach in new[]{140.0,260.0})
            {
                options=hubs.Where(h=>!loop.Contains(h)&&use.GetValueOrDefault(h.Address)<MaximumHubUse&&Distance(h,current) is >=10 and var d&&d<=reach
                        &&Worst(h,start)<=Range).OrderByDescending(h=>h.Population).ThenBy(h=>h.Address).Take(6).ToArray();
                if(options.Length>0)break;
            }
            if(options.Length==0)break;
            loop.Add(options[random.Next(options.Length)]);
        }
        return loop.Count>=3?loop.ToArray():null;
    }

    private static NpcCandidate[]? LongHaul(NpcCandidate[] all,NpcCandidate[] populated,NpcCandidate start,ulong targetAddress,(double X,double Y,double Z) target)
    {
        // Populated systems first, as far toward the target as they reach.
        var (reach,parent)=Search(populated,Array.IndexOf(populated,start));
        var depth=Depths(parent);
        var arrived=Enumerable.Range(0,populated.Length).Where(i=>reach[i]&&(populated[i].Address==targetAddress||Distance(populated[i],target)<=50)).ToArray();
        // Where populated systems do not reach the target: leave them where hops so far + the remaining distance in deep-space hops is smallest
        // (a frontier on the way, not the populated system nearest the target by another region).
        var near=arrived.Length>0?arrived.OrderBy(i=>populated[i].Address==targetAddress?0:1).ThenBy(i=>depth[i]).ThenBy(i=>populated[i].Address).First()
            :Enumerable.Range(0,populated.Length).Where(i=>reach[i]).OrderBy(i=>depth[i]+Distance(populated[i],target)/(Range-40)).ThenBy(i=>populated[i].Address).First();
        var path=Path(populated,parent,near);
        if(arrived.Length>0)return path;
        // The rest over every candidate (populated and deep space) from that frontier system.
        var from=Array.FindIndex(all,c=>c.Address==populated[near].Address);
        var (reached,links)=Search(all,from);
        var end=Enumerable.Range(0,all.Length).Where(i=>reached[i]).OrderBy(i=>Distance(all[i],target)-(all[i].Populated?50:0)).ThenBy(i=>all[i].Address).First();
        if(end==from)return path;
        return path.Concat(Path(all,links,end).Skip(1)).ToArray();
    }

    /// <summary>
    /// Replaces every stop of <paramref name="path"/> that fails <paramref name="allowed"/> (the endpoints too, by the nearest allowed system
    /// within reach of the neighbour) with the minimum-hop detour between its allowed neighbours over allowed systems near that segment (a local
    /// breadth-first search, the check evaluated lazily). Null when a segment cannot be repaired.
    /// </summary>
    private static NpcCandidate[]? Repair(NpcCandidate[] path,NpcCandidate[] all,Func<NpcCandidate,bool> allowed)
    {
        var list=path.ToList();
        // Endpoints: the nearest allowed system within reach of the next (previous) stop.
        if(!allowed(list[^1]))
        {
            var used=list.Select(c=>c.Address).ToHashSet();
            var near=all.Where(c=>!used.Contains(c.Address)&&Worst(c,list[^2])<=Range).OrderBy(c=>Distance(c,list[^1])).ThenBy(c=>c.Address).FirstOrDefault(allowed);
            if(near is null)return null;
            list[^1]=near;
        }
        if(!allowed(list[0]))return null;
        for(var i=1;i<list.Count-1;i++)
        {
            if(allowed(list[i]))continue;
            var (a,b)=(list[i-1],list[i+1]);
            while(!allowed(b)&&i+2<list.Count){list.RemoveAt(i+1);b=list[i+1];}
            // The path came back to the same system around the failing stop: drop the stop and the repeat.
            if(a.Address==b.Address){list.RemoveRange(i,2);i--;continue;}
            var mid=((a.X+b.X)/2,(a.Y+b.Y)/2,(a.Z+b.Z)/2);var radius=Distance(a,b)/2+Range;
            var region=all.Where(c=>c.Address==a.Address||c.Address==b.Address||Distance(c,mid)<=radius).ToArray();
            var from=Array.FindIndex(region,c=>c.Address==a.Address);var to=Array.FindIndex(region,c=>c.Address==b.Address);
            var (reached,parent)=Search(region,from,to,allowed);
            if(!reached[to])return null;
            var detour=Path(region,parent,to);
            list.RemoveAt(i);
            list.InsertRange(i,detour[1..^1]);
            i+=detour.Length-3;
        }
        return list.ToArray();
    }

    /// <summary>Breadth-first search over hops of at most <see cref="Range"/> ly (worst case) on a 500 ly grid; each node is scanned once.</summary>
    private static (bool[] Reached,int[] Parent) Search(NpcCandidate[] nodes,int start,int target=-1,Func<NpcCandidate,bool>? allowed=null)
    {
        var cells=new Dictionary<(int,int,int),List<int>>();
        for(var i=0;i<nodes.Length;i++)
        {
            var key=Cell(nodes[i]);
            if(!cells.TryGetValue(key,out var list))cells[key]=list=[];
            list.Add(i);
        }
        var reached=new bool[nodes.Length];var parent=new int[nodes.Length];Array.Fill(parent,-1);
        var queue=new Queue<int>();reached[start]=true;queue.Enqueue(start);
        while(queue.Count>0)
        {
            var i=queue.Dequeue();var (cx,cy,cz)=Cell(nodes[i]);
            for(var dx=-1;dx<=1;dx++)for(var dy=-1;dy<=1;dy++)for(var dz=-1;dz<=1;dz++)
            {
                if(!cells.TryGetValue((cx+dx,cy+dy,cz+dz),out var list))continue;
                var kept=0;
                for(var at=0;at<list.Count;at++)
                {
                    var j=list[at];
                    if(reached[j])continue;
                    if(Worst(nodes[i],nodes[j])<=Range)
                    {
                        // A node the stop check refuses is dropped (never a stop); the target counts as allowed.
                        if(allowed is not null&&j!=target&&!allowed(nodes[j]))continue;
                        reached[j]=true;parent[j]=i;queue.Enqueue(j);
                        if(j==target)return (reached,parent);
                    }
                    else list[kept++]=j;
                }
                list.RemoveRange(kept,list.Count-kept);
            }
        }
        return (reached,parent);
    }

    /// <summary>Hop count from the search start of every reached node (parent chains), -1 when unreached.</summary>
    private static int[] Depths(int[] parent)
    {
        var depth=new int[parent.Length];Array.Fill(depth,-2);
        int Of(int i)
        {
            var chain=new Stack<int>();
            while(i>=0&&depth[i]==-2){chain.Push(i);i=parent[i];}
            var d=i<0?-1:depth[i];
            while(chain.Count>0){d++;depth[chain.Pop()]=d;}
            return d;
        }
        for(var i=0;i<parent.Length;i++)if(depth[i]==-2)Of(i);
        return depth;
    }

    private static NpcCandidate[] Path(NpcCandidate[] nodes,int[] parent,int end)
    {
        var path=new List<NpcCandidate>();
        for(var i=end;i>=0;i=parent[i])path.Add(nodes[i]);
        path.Reverse();return path.ToArray();
    }

    private static (int,int,int) Cell(NpcCandidate c)=>((int)Math.Floor(c.X/Range),(int)Math.Floor(c.Y/Range),(int)Math.Floor(c.Z/Range));
    private static double Distance(NpcCandidate a,NpcCandidate b)=>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y)+(a.Z-b.Z)*(a.Z-b.Z));
    private static double Distance(NpcCandidate a,(double X,double Y,double Z) b)=>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y)+(a.Z-b.Z)*(a.Z-b.Z));
    private static double Worst(NpcCandidate a,NpcCandidate b)=>Distance(a,b)+a.Uncertainty+b.Uncertainty;
    private static double Uniform(ref NpcRandom random,double low,double high)=>low+random.NextDouble()*(high-low);
    private static long Minutes(double seconds)=>(long)Math.Round(seconds/60)*60;

    // ---- candidate sources ----

    /// <summary>Every populated system of the economy pack's daily digest (coordinates and population; exact coordinates).</summary>
    internal static IEnumerable<NpcCandidate> FromDigest(DailyDigestPack digest)
    {
        for(var page=0;page<digest.Pages;page++)
            foreach(var row in digest.ReadPage(page))
                yield return new(row.Address,row.X,row.Y,row.Z,0,Math.Max(1,row.Population));
    }

    /// <summary>
    /// Deep-space candidates and names from the body pack's systems index (<c>edo-body-pack-index/1</c>, gzip JSON {"systems":[[address,name],...]}):
    /// systems with bodies, coordinates from <see cref="BoxelCentre"/> (mass codes a-d). Names of every listed system go to <paramref name="names"/>.
    /// </summary>
    internal static List<NpcCandidate> FromBodyIndex(string path,IDictionary<ulong,string> names,IReadOnlySet<ulong> skip)
    {
        var list=new List<NpcCandidate>();
        using var file=File.OpenRead(path);using var gzip=new GZipStream(file,CompressionMode.Decompress);
        using var document=JsonDocument.Parse(gzip,new JsonDocumentOptions{MaxDepth=8});
        if(!document.RootElement.TryGetProperty("format",out var format)||format.GetString()!="edo-body-pack-index/1")
            throw new InvalidDataException("The body pack systems index is not edo-body-pack-index/1.");
        foreach(var row in document.RootElement.GetProperty("systems").EnumerateArray())
        {
            if(row.GetArrayLength()<2||!row[0].TryGetUInt64(out var address)||address==0)continue;
            if(row[1].GetString() is {Length:>0 and <=64} text)names[address]=text;
            if(skip.Contains(address))continue;
            var (x,y,z,u,mass)=BoxelCentre(address);
            if(mass<=MaximumDeepMassCode)list.Add(new(address,x,y,z,u,0));
        }
        return list;
    }
}
