namespace DangerouslyOffline.Core;

/// <summary>
/// Where an NPC shuttle carrier is at a given unix time: a pure function of its route, its phase, the route set's epoch and seed
/// (NPC-CARRIERS.md "Schedule"). No state, no background thread: every dispatch computes positions afresh, so there is no catch-up storm.
/// <para>Model (POLICY, maintainer 2026-11-02 "not a constant bus loop"): a route is a cycle of <see cref="Visits"/> (a loop visits its stops in order and
/// returns to the first; a long-haul chain runs out and back). Every visit owns a slot of <see cref="NpcRoute.SlotSeconds"/>; the cycle period is
/// P = legs x slot. Carrier j of the route starts its cycle Phase_j slots after the epoch, so n carriers spread over the cycle and a stop sees an
/// arrival about every P/n (the headway). The departure that ends visit k of cycle c is the slot end, less <see cref="Lead"/>, plus a jitter drawn
/// from splitmix64(seed, carrier, cycle, k) in [-J, +J] (whole minutes), so departures fall at random hours of the day and never repeat a
/// timetable; the jump takes <see cref="NativeCarrierManagement.JumpSeconds"/> and the carrier arrives at the next stop. J is bounded per carrier
/// and visit (<see cref="Plan"/>): the largest jitter that keeps every dwell at least the minimum dwell and the arrival it shifts at least the
/// minimum gap away from every other arrival at that stop, so a tight pair of arrivals (a chain's out and back visits) limits only its own
/// departures.</para>
/// <para>Timing constants are the owned carrier's (EVIDENCE/public sources, NativeCarrierManagement): departure 14-15 min after the plan
/// (the plan is announced <see cref="NativeCarrierManagement.PreparationSeconds"/> before it), 72 s jump, the in-world departure states
/// (pending, confirmed below 600 s, processed from 138 s). The post-jump cooldown (290 s) is always inside the dwell (minimum 6 h).</para>
/// </summary>
internal static class NpcCarrierSchedule
{
    /// <summary>The departure lies this far before the slot end (a whole minute, so departures are on whole minutes like the owned carrier's).</summary>
    internal const long Lead=120;

    /// <summary>The stop index of every visit of one cycle: loop 0..m-1; chain 0..m-1 then m-2..1 (out and back).</summary>
    internal static int[] Visits(NpcRoute route)
    {
        var m=route.Stops.Length;
        if(route.Kind==NpcRoute.Loop||m<3)return Enumerable.Range(0,m).ToArray();
        return Enumerable.Range(0,m).Concat(Enumerable.Range(1,m-2).Reverse()).ToArray();
    }

    /// <summary>
    /// The derived schedule of one route: visits, the slot of every visit and its start offset in the cycle, the period, the largest jitter
    /// bound, the smallest nominal arrival gap at a gap-ruled stop, and per carrier and visit the jitter bound of the departure ending that visit.
    /// </summary>
    internal sealed record RoutePlan(NpcRoute Route,int[] Visits,long[] Slots,long[] Offsets,long Period,long Jitter,long NominalGap,ulong Seed,long Epoch,long[][] Bounds)
    {
        internal int Legs=>Visits.Length;
        /// <summary>The mean slot (period / legs): the unit of a carrier's phase.</summary>
        internal long MeanSlot=>Period/Legs;
        /// <summary>The smallest per-departure jitter bound (the largest is <see cref="Jitter"/>).</summary>
        internal long MinimumJitter=>Bounds.SelectMany(b=>b).DefaultIfEmpty(0).Min();
        /// <summary>The most jumps a carrier of this route makes in any 24 h (from the slots and the jitter bounds).</summary>
        internal int MaximumJumpsPerDay
        {
            get
            {
                var most=0;
                for(var k=0;k<Legs;k++)
                {
                    long span=0;var jumps=0;
                    // Departures k, k+1, ... while they fit within 24 h of departure k at the worst-case jitter.
                    while(jumps<Legs*4){span+=Slots[(k+1+jumps)%Legs];if(span-2*Jitter>=86400)break;jumps++;}
                    most=Math.Max(most,jumps+1);
                }
                return most;
            }
        }
    }

    /// <summary>A rest stop's visit slot: the rest, then the 15-minute departure countdown, then the 72 s jump (dwell = rest + 15 min), whole minutes.</summary>
    internal static long RestSlot(long rest)=>(rest+RestCountdown+NativeCarrierManagement.JumpSeconds+59)/60*60;
    /// <summary>The departure countdown after a long-haul rest (the owned carrier's 14-15 min preparation, POLICY 15 min).</summary>
    internal const long RestCountdown=900;
    /// <summary>The shortest dwell at a rest stop: the 10 min minimum rest plus the countdown.</summary>
    internal const long MinimumRestDwell=600+RestCountdown;

    /// <summary>The slot of each visit: a rest stop's <see cref="RestSlot"/>, else the route's slot.</summary>
    internal static long[] Slots(NpcRoute route,int[] visits)=>visits.Select(v=>route.Stops[v].Rest is {} rest?RestSlot(rest):route.SlotSeconds).ToArray();

    /// <summary>
    /// Plans <paramref name="route"/>. The departure ending visit k of carrier j may move by J(j,k) = the smallest of: the maximum jitter; half the
    /// dwell slack of visit k and of visit k+1 (slot - 72 s - that visit's minimum dwell: the setting at an ordinary stop, 25 min at a rest stop);
    /// (g - minimum gap) / 2, where g is the smallest nominal gap between the arrival this departure shifts (visit k+1) and any other arrival at
    /// that stop (rest stops have no minimum gap: carriers of a long-haul route pass each other there); and for a route without rest stops (the
    /// Bubble) half the slack of the daily budget: any <see cref="NpcScheduleSettings.JumpsPerDay"/> consecutive slots minus 24 h. Floored to whole
    /// minutes. Why it holds: a dwell is slot - 72 s + J(k) - J(k-1); two arrivals d apart move by at most (g_x - gap) / 2 + (g_y - gap) / 2 &lt;=
    /// d - gap; JumpsPerDay + 1 departures span the slots between them minus at most 2 J &gt;= 24 h. Returns null when a bound is negative (the
    /// loader refuses such a route).
    /// </summary>
    internal static RoutePlan? Plan(NpcRoute route,NpcScheduleSettings settings,ulong seed,long epoch)
    {
        var visits=Visits(route);
        if(visits.Length<2||route.Carriers.Length==0||route.SlotSeconds<=0||route.SlotSeconds%60!=0)return null;
        var slots=Slots(route,visits);
        var offsets=new long[visits.Length+1];
        for(var k=0;k<visits.Length;k++)offsets[k+1]=offsets[k]+slots[k];
        var period=offsets[^1];
        var mean=period/visits.Length;
        var phases=route.Carriers.Select(c=>PhaseSeconds(c.Phase,mean)).ToArray();
        bool Rest(int stop)=>route.Stops[stop].Rest is not null;
        long MinDwell(int k)=>Rest(visits[k])?MinimumRestDwell:settings.MinDwellSeconds;
        long Gap(int stop)=>Rest(stop)?0:settings.MinGapSeconds;
        var slack=new long[visits.Length];
        for(var k=0;k<visits.Length;k++){slack[k]=(slots[k]-NativeCarrierManagement.JumpSeconds-MinDwell(k))/2;if(slack[k]<0)return null;}
        // The daily budget (Bubble routes): every window of JumpsPerDay consecutive slots must last a day, jitter included.
        var budget=long.MaxValue;
        if(settings.JumpsPerDay>0&&!route.Stops.Any(s=>s.Rest is not null))
            for(var k=0;k<visits.Length;k++)
            {
                long window=0;for(var i=0;i<settings.JumpsPerDay;i++)window+=slots[(k+1+i)%visits.Length];
                budget=Math.Min(budget,(window-86400)/2);
            }
        if(budget<0)return null;
        // Nominal arrivals (modulo the period) per stop, for the per-arrival gap.
        var byStop=new Dictionary<int,List<long>>();
        for(var j=0;j<phases.Length;j++)
            for(var k=0;k<visits.Length;k++)
            {
                if(!byStop.TryGetValue(visits[k],out var list))byStop[visits[k]]=list=[];
                list.Add(Mod(phases[j]+offsets[k],period));
            }
        var gap=NominalGap(visits,route.Stops.Length,offsets,period,phases,stop=>!Rest(stop));
        if(gap<settings.MinGapSeconds)return null;
        var bounds=new long[phases.Length][];
        for(var j=0;j<phases.Length;j++)
        {
            bounds[j]=new long[visits.Length];
            for(var k=0;k<visits.Length;k++)
            {
                var next=(k+1)%visits.Length;
                var at=Mod(phases[j]+offsets[next],period);
                var own=period;var self=false;
                foreach(var other in byStop[visits[next]])
                {
                    var d=Mod(other-at,period);d=Math.Min(d,period-d);
                    if(d==0&&!self){self=true;continue;}   // the arrival itself
                    own=Math.Min(own,d);
                }
                var byGap=(own-Gap(visits[next]))/2;
                if(byGap<0)return null;
                bounds[j][k]=Math.Min(Math.Min(settings.MaxJitterSeconds,budget),Math.Min(Math.Min(slack[k],slack[next]),byGap))/60*60;
            }
        }
        var largest=bounds.SelectMany(b=>b).Max();
        return new(route,visits,slots,offsets,period,largest,gap,seed,epoch,bounds);
    }

    /// <summary>A phase (in mean slots) as whole-minute seconds.</summary>
    internal static long PhaseSeconds(double phase,long meanSlot)=>(long)Math.Round(phase*meanSlot/60.0)*60;

    /// <summary>The smallest circular gap (seconds, modulo the period) between two nominal arrivals at one gap-ruled stop, over all carriers.</summary>
    internal static long NominalGap(int[] visits,int stops,long[] offsets,long period,long[] phases,Func<int,bool>? ruled=null)
    {
        var best=long.MaxValue;
        for(var stop=0;stop<stops;stop++)
        {
            if(ruled is not null&&!ruled(stop))continue;
            var times=new List<long>();
            foreach(var phase in phases)
                for(var k=0;k<visits.Length;k++)
                    if(visits[k]==stop)times.Add(Mod(phase+offsets[k],period));
            if(times.Count<2)continue;
            times.Sort();
            for(var i=0;i<times.Count;i++)
            {
                var next=i+1<times.Count?times[i+1]:times[0]+period;
                best=Math.Min(best,next-times[i]);
            }
        }
        return best==long.MaxValue?period:best;
    }

    /// <summary>One visit of a carrier: the stop it is at between Arrival (inclusive) and Departure (exclusive), and the next stop it jumps to.</summary>
    internal readonly record struct Visit(long Cycle,int Index,int Stop,int NextStop,int PreviousStop,long Arrival,long Departure)
    {
        /// <summary>The arrival in the next stop (departure + jump).</summary>
        internal long NextArrival=>Departure+NativeCarrierManagement.JumpSeconds;
    }

    private static long Start(RoutePlan plan,int carrier)=>plan.Epoch+PhaseSeconds(plan.Route.Carriers[carrier].Phase,plan.MeanSlot);

    /// <summary>The visit of carrier <paramref name="carrier"/> (index in the route) whose span [arrival, next arrival) contains <paramref name="now"/>.</summary>
    internal static Visit Locate(RoutePlan plan,int carrier,long now)
    {
        var u=now-Start(plan,carrier);
        var cycle=FloorDiv(u,plan.Period);
        var w=u-cycle*plan.Period;
        // The nominal visit: the last offset at or before w (binary search over the cycle's offsets).
        var k0=Array.BinarySearch(plan.Offsets,0,plan.Legs,w);
        if(k0<0)k0=~k0-1;
        for(var delta=-1;delta<=1;delta++)
        {
            var (c,k)=Normalize(plan,cycle,k0+delta);
            var visit=At(plan,carrier,c,k);
            if(visit.Arrival<=now&&now<visit.NextArrival)return visit;
        }
        // Unreachable while every jitter stays below half of both adjacent slots (Plan guarantees it); kept total for safety.
        var (cc,kk)=Normalize(plan,cycle,k0);
        return At(plan,carrier,cc,kk);
    }

    /// <summary>Visit <paramref name="k"/> of cycle <paramref name="cycle"/> of a carrier, with its arrival (the previous departure + jump).</summary>
    internal static Visit At(RoutePlan plan,int carrier,long cycle,int k)
    {
        (cycle,k)=Normalize(plan,cycle,k);
        var (pc,pk)=Normalize(plan,cycle,k-1);
        var departure=Departure(plan,carrier,cycle,k);
        var arrival=Departure(plan,carrier,pc,pk)+NativeCarrierManagement.JumpSeconds;
        var visits=plan.Visits;
        return new(cycle,k,visits[k],visits[(k+1)%visits.Length],visits[(k-1+visits.Length)%visits.Length],arrival,departure);
    }

    /// <summary>The departure ending visit k of cycle c: slot end - <see cref="Lead"/> + jitter (whole minutes).</summary>
    internal static long Departure(RoutePlan plan,int carrier,long cycle,int k)
        =>Start(plan,carrier)+cycle*plan.Period+plan.Offsets[k+1]-Lead+Jitter(plan,carrier,cycle,k);

    /// <summary>splitmix64(seed, carrier id, cycle, visit) uniform over the whole minutes of [-J, +J], J = this departure's bound.</summary>
    internal static long Jitter(RoutePlan plan,int carrier,long cycle,int k)
    {
        var minutes=plan.Bounds[carrier][k]/60;
        if(minutes<=0)return 0;
        var draw=NpcRandom.Mix(plan.Seed,plan.Route.Carriers[carrier].Id,unchecked((ulong)cycle),(ulong)k);
        return ((long)(draw%(ulong)(2*minutes+1))-minutes)*60;
    }

    /// <summary>The visits of a carrier whose span overlaps [from, to), in time order (bounded by <paramref name="limit"/>).</summary>
    internal static IEnumerable<Visit> Between(RoutePlan plan,int carrier,long from,long to,int limit=4096)
    {
        var visit=Locate(plan,carrier,from);
        for(var i=0;i<limit&&visit.Arrival<to;i++)
        {
            yield return visit;
            visit=At(plan,carrier,visit.Cycle,visit.Index+1);
        }
    }

    private static (long Cycle,int K) Normalize(RoutePlan plan,long cycle,int k)
    {
        var legs=plan.Visits.Length;
        while(k<0){k+=legs;cycle--;}
        while(k>=legs){k-=legs;cycle++;}
        return (cycle,k);
    }
    internal static long FloorDiv(long a,long b)=>a>=0?a/b:-((-a+b-1)/b);
    internal static long Mod(long a,long b)=>((a%b)+b)%b;
}
