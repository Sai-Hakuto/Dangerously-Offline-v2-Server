using System.Collections.Concurrent;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>Tuning of the neighbour field (docs/ECONOMY-LIVE.md section 11). Every number is POLICY unless a member says otherwise; the direction comes from ECONOMY-LIVE-ANALYSIS section 5.4.</summary>
internal sealed record NeighbourFieldOptions
{
    public static NeighbourFieldOptions Default{get;}=new();
    /// <summary>The neighbour link: 20 ly (the analysis's link radius, and the director's SpreadLy).</summary>
    public double RadiusLy{get;init;}=20;
    /// <summary>A source's capacity is min(1, sqrt(population / this)): a small colony cannot move a large neighbour (COMMUNITY direction: capacity grows with the square root of population).</summary>
    public double CapacityPopulation{get;init;}=1e7;
    /// <summary>Normaliser of the source strength: ln(need or supply multiple) / ln(this), so a need of 6 (the table's largest) is strength 1 and a measured Boom is about 0.32.</summary>
    public double StrengthScale{get;init;}=6;
    /// <summary>Active ticks over which a source reaches full strength (first tick half, then full).</summary>
    public int RampTicks{get;init;}=2;
    /// <summary>Fraction a source's pressure keeps each tick of its recovering phase (the analysis's 22 h half-life, rounded to one tick).</summary>
    public double DecayPerTick{get;init;}=0.5;
    /// <summary>A pressure below this is ignored, so a rounding-level effect moves no row (the market stays byte-identical there).</summary>
    public double MinimumPressure{get;init;}=0.02;
    /// <summary>A shortage nearby takes up to this share of a row's supply (the analysis's clamp: supply x 0.8 at most).</summary>
    public double SupplyLoss{get;init;}=0.2;
    /// <summary>A glut nearby takes up to this share of a row's demand. The analysis's formula raises demand here (x1.3); its own live test and the director's glut kind lower it, so this slice lowers it; see docs/ECONOMY-LIVE.md section 11.</summary>
    public double DemandLoss{get;init;}=0.15;
    /// <summary>The largest price force of the field: the director's shortage and glut price terms (EVENT-DIRECTOR-SPEC 4.1) at this share of their full size, because a volume factor alone does not move the listed price (the curve reads stock against the scaled cap).</summary>
    public double PriceForce{get;init;}=0.15;
    public double ShortageBuyTerm{get;init;}=0.4;
    public double ShortageSellTerm{get;init;}=0.6;
    public double GlutBuyTerm{get;init;}=0.3;
    /// <summary>How long the first read may wait for the neighbour index (the index is built about a second after the game data is created).</summary>
    public int ReadyWaitMilliseconds{get;init;}=5000;
    internal void Validate()
    {
        static bool Ok(double value,double low,double high)=>double.IsFinite(value)&&value>=low&&value<=high;
        if(!Ok(RadiusLy,0.5,200)||!Ok(CapacityPopulation,1,1e12)||!Ok(StrengthScale,1.01,1000)||RampTicks is <1 or >30||!Ok(DecayPerTick,0,1)||!Ok(MinimumPressure,0,1)
            ||!Ok(SupplyLoss,0,1)||!Ok(DemandLoss,0,1)||!Ok(PriceForce,0,1)||!Ok(ShortageBuyTerm,0,1)||!Ok(ShortageSellTerm,0,1)||!Ok(GlutBuyTerm,0,1)||ReadyWaitMilliseconds is <0 or >60_000)
            throw new ArgumentException("Invalid neighbour field options.");
    }
}

/// <summary>
/// Shortages and surpluses that spread to nearby systems (economy phase 4, first slice; docs/ECONOMY-LIVE.md section 11; server.json <c>online.economy.neighbourField</c>, needs <c>liveStates</c>, default off).
/// <para>A pure read-time kernel, not the stored flow field of ECONOMY-LIVE-ANALYSIS 5.4 (that is a CSR graph, an hourly tick and a snapshot file, and it is not built): a market's rows take a bounded factor
/// from the states of the systems within <see cref="NeighbourFieldOptions.RadiusLy"/>, read from the undecorated live schedule and the digest's controller facts. Nothing is stored, so restarts and rollback are trivial.</para>
/// <para>The sample time is the UTC day of the market's re-price window start: a source is read once per day, a price window never sees a change, and a re-read or a new process gives the same numbers.</para>
/// <para>Cost: memoised per (grid cell, day) and per (system, day), both bounded; the cost of a read follows the cells around one system, never the galaxy, and no economy shard is opened.</para>
/// </summary>
internal sealed class NativeNeighbourField:IShockSource
{
    private const int MaximumCells=8192,MaximumSystems=20_000;
    private const long DaySeconds=86_400;
    private static readonly IReadOnlyList<(string Code,IReadOnlyList<(string Category,double Need)> Needs)> ShortageKinds=
        StateNeeds.Crises.Keys.Where(code=>LiveStateSchedule.Kind(code) is not null).Order(StringComparer.Ordinal)
            .Select(code=>(code,(IReadOnlyList<(string Category,double Need)>)StateNeeds.NeedsOf(code).Select(need=>(need.Category,need.Factor)).ToArray())).ToArray();
    /// <summary>The categories a shortage can name; the last pressure slot is the glut plane, which applies to every category.</summary>
    private static readonly string[] Slots=ShortageKinds.SelectMany(kind=>kind.Needs.Select(need=>need.Category)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    private static readonly Dictionary<string,int> SlotOf=Slots.Select((category,index)=>(category,index)).ToDictionary(pair=>pair.category,pair=>pair.index,StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string,int> CategoryCache=new(StringComparer.Ordinal);
    private static int Slot(string category)=>CategoryCache.GetOrAdd(category,static value=>SlotOf.TryGetValue(MarketModel.NormalizeCategory(value),out var slot)?slot:-1);

    /// <summary>One system of the field's memo: where it is, how large it is, what it pushes (shortage strength per slot, then the glut strength).</summary>
    private sealed record Source(ulong Address,float X,float Y,float Z,float[] Push);

    private readonly Func<NativeMissionNeighbourIndex?> grid;
    private readonly Func<ulong,NativeSystemController,long,IReadOnlyList<LiveStatePhase>> phases;
    private readonly Func<long?> snapshot;
    private readonly BgsOptions bgs;
    private readonly NeighbourFieldOptions options;
    private readonly Func<ulong,bool> excluded;
    private readonly Lock gate=new();
    private readonly Dictionary<(long Cell,long Day),Source[]> cells=new();
    private readonly Dictionary<(ulong System,long Day),float[]?> systems=new();
    private readonly double glutStrength;
    private long waitStartedMs=-1;private int warned;
    /// <summary>The last UTC day a read found the field unavailable before any read had succeeded (no index, no pack): it stays off through that day, so the index arriving later cannot move a price inside a window already priced without it. Set only until the first success, so a later failure cannot switch off systems already priced.</summary>
    private long offThroughDay=long.MinValue;
    private bool served;
    /// <summary>Starts the index build (idempotent); the host's mission neighbour source. A test leaves it empty.</summary>
    internal Action Start{get;init;}=()=>{};
    /// <summary>The build in progress or done; null before one exists.</summary>
    internal Func<Task?> Building{get;init;}=()=>null;
    /// <summary>True when this pack can never give the index: the field stays off for the process.</summary>
    internal Func<bool> Refused{get;init;}=()=>false;
    /// <summary>Entries held by the memo (diagnostics, the measurement).</summary>
    internal int MemoEntries{get{lock(gate)return cells.Count+systems.Count;}}

    internal NativeNeighbourField(Func<NativeMissionNeighbourIndex?> grid,Func<ulong,NativeSystemController,long,IReadOnlyList<LiveStatePhase>> phases,Func<long?> snapshot,BgsOptions bgs,NeighbourFieldOptions? options=null,Func<ulong,bool>? excluded=null)
    {
        this.grid=grid;this.phases=phases;this.snapshot=snapshot;this.bgs=bgs;this.options=options??NeighbourFieldOptions.Default;this.options.Validate();this.excluded=excluded??(_=>false);
        glutStrength=Strength(MarketModel.StateMultipliers(["boom"],"").Supply);
    }

    /// <summary>The field the host installs: null when the switch is off, and off with a warning when the schedule is missing (the same rule as liveImpact).</summary>
    internal static NativeNeighbourField? FromSettings(EconomySettings? settings,NativeLiveStates? live,NativeMissionNeighbours neighbours)
    {
        if(settings?.NeighbourField!=true)return null;
        if(live is null)
        {
            OfflineDiagnostics.Current?.Write("warning","economy","live.neighbour.needs.states","online.economy.neighbourField needs liveStates; the layer stays off.");
            return null;
        }
        OfflineDiagnostics.Current?.Write("info","economy","live.neighbour.on","The neighbour field is on (online.economy.neighbourField).");
        return Over(live,neighbours);
    }

    /// <summary>The field over a host's live schedule and mission neighbour index.</summary>
    internal static NativeNeighbourField Over(NativeLiveStates live,NativeMissionNeighbours neighbours)=>
        new(()=>neighbours.Index,live.ScheduledPhases,()=>live.SnapshotUnix,live.Bgs,excluded:address=>live.Excluded?.Invoke(address)==true)
        {
            Start=neighbours.Start,Building=()=>neighbours.Building,Refused=()=>neighbours.Refused,
        };

    public bool Affects(ulong system,long windowStartUnixMs)=>false;

    public MarketShock? At(EconomyMarket market,SystemEconomy? system,long windowStartUnixMs,EconomyReference reference)
    {
        if(Pressures(market,system,windowStartUnixMs) is not {} pressures)return null;
        var rows=new Dictionary<uint,ShockFactor>();
        foreach(var row in market.Commodities)
        {
            if(row.CommodityId==MarketModel.DronesId||market.IsProhibited(row.CommodityId))continue;
            if(Factor(pressures,Slot(reference.Category(row.CommodityId))) is {} factor)rows[row.CommodityId]=factor;
        }
        return rows.Count==0?null:new(rows,1,false);
    }
    public Func<string,MarketModel.StateEffect?>? CategoryRatio(EconomyMarket market,SystemEconomy? system,long windowStartUnixMs)
    {
        if(Pressures(market,system,windowStartUnixMs) is not {} pressures)return null;
        return category=>Factor(pressures,Slot(category)) is {} factor?new MarketModel.StateEffect(factor.Supply,factor.Demand,factor.Buy,factor.Sell):null;
    }

    private ShockFactor? Factor(float[] pressures,int slot)
    {
        var shortage=slot>=0?(double)pressures[slot]:0d;var glut=(double)pressures[^1];
        if(shortage==0&&glut==0)return null;
        var buy=(1+options.ShortageBuyTerm*options.PriceForce*shortage)*(1-options.GlutBuyTerm*options.PriceForce*glut);
        return new(1-options.SupplyLoss*shortage,1-options.DemandLoss*glut,buy,1+options.ShortageSellTerm*options.PriceForce*shortage,double.PositiveInfinity);   // no combined bound: that is the director's (spec 6.3), and a neighbour must not cut the state effect of the market itself
    }

    private float[]? Pressures(EconomyMarket market,SystemEconomy? system,long windowStartUnixMs)
    {
        if(system is null||!DirectorShocks.TradeGradeType(market)||excluded(system.Address))return null;
        var address=system.Address&FactionIdentity.SystemMask;
        var day=Math.DivRem(windowStartUnixMs,DaySeconds*1000).Quotient;
        var key=(address,day);
        lock(gate)
        {
            if(systems.TryGetValue(key,out var known))return known;
            if(day<=offThroughDay)return null;
        }
        try
        {
            if(Grid() is not {} ready||snapshot() is null)return Unavailable(key);
            var computed=Compute(ready,address,day);
            lock(gate)
            {
                // The first answer for a (system, day) stands: a read that raced this one and already served "no field", or stored one, keeps the price it served.
                if(systems.TryGetValue(key,out var known))return known;
                if(day<=offThroughDay)return null;
                served=true;
                Store(key,computed);
                return computed;
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            // A failure must never reach the price path, and it must not switch off a system already priced: it is the "no field" answer of this (system, day) alone.
            if(Interlocked.Exchange(ref warned,1)==0)OfflineDiagnostics.Current?.Write("warning","economy","live.neighbour.failed","The neighbour field failed; the system is served without it for the day.",exception:error);
            return Unavailable(key);
        }
    }
    /// <summary>Before the first success the whole day is off (see <see cref="offThroughDay"/>); after it, only this (system, day), and a value a racing read already stored stands. Returns what the key now answers.</summary>
    private float[]? Unavailable((ulong System,long Day) key)
    {
        lock(gate)
        {
            if(systems.TryGetValue(key,out var known))return known;
            if(!served)offThroughDay=Math.Max(offThroughDay,key.Day);
            else Store(key,null);
            return null;
        }
    }
    /// <summary>Stores a (system, day) answer. On overflow the days a price window can no longer start on go first, so a value being served stays memoised.</summary>
    private void Store((ulong System,long Day) key,float[]? value)
    {
        if(systems.Count>=MaximumSystems)
        {
            foreach(var old in systems.Keys.Where(item=>item.Day<key.Day-1).ToArray())systems.Remove(old);
            if(systems.Count>=MaximumSystems)systems.Clear();
        }
        systems[key]=value;
    }

    /// <summary>The bounded wait for the neighbour index: every reader waits for it, up to one deadline for the whole process; a refused index means no field at all.</summary>
    private NativeMissionNeighbourIndex? Grid()
    {
        if(grid() is {} ready)return ready;
        if(Refused())return null;
        long remaining;
        lock(gate)
        {
            if(waitStartedMs<0)waitStartedMs=Environment.TickCount64;
            remaining=options.ReadyWaitMilliseconds-(Environment.TickCount64-waitStartedMs);
        }
        if(remaining>0)try{Start();Building()?.Wait(checked((int)remaining));}
        catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("warning","economy","live.neighbour.index.failed","The neighbour index could not be read; the field is off for now.",exception:error);}
        var found=grid();
        if(found is null&&Interlocked.Exchange(ref warned,1)==0)OfflineDiagnostics.Current?.Write("warning","economy","live.neighbour.index.slow","The neighbour index was not ready in time; markets are served without the neighbour field until it is.");
        return found;
    }

    private float[]? Compute(NativeMissionNeighbourIndex ready,ulong address,long day)
    {
        if(ready.Coordinates(address) is not {} here)return null;
        var sums=new double[Slots.Length+1];
        var radius=options.RadiusLy;var unix=day*DaySeconds;
        foreach(var cell in ready.CellKeysNear(here,radius))
            foreach(var source in SourcesOf(ready,cell,day))
            {
                if(source.Address==address)continue;
                double dx=source.X-here.X,dy=source.Y-here.Y,dz=source.Z-here.Z;
                var squared=dx*dx+dy*dy+dz*dz;
                if(squared>=radius*radius)continue;
                var weight=1-Math.Sqrt(squared)/radius;
                for(var i=0;i<sums.Length;i++)sums[i]+=weight*source.Push[i];
            }
        var self=ready.Controller(address) is {} controller?phases(address,controller,unix):[];
        var any=false;var result=new float[sums.Length];
        for(var i=0;i<sums.Length;i++)
        {
            if(sums[i]<=0||Excluded(self,i))continue;
            var pressure=Math.Round(1-Math.Exp(-sums[i]),4,MidpointRounding.AwayFromZero);
            if(pressure<options.MinimumPressure)continue;
            result[i]=(float)pressure;any=true;
        }
        return any?result:null;
    }
    /// <summary>True when the target system's own active state already covers this plane: its own measured state effect stands and a neighbour adds nothing on top of it.</summary>
    private static bool Excluded(IReadOnlyList<LiveStatePhase> self,int plane)
    {
        foreach(var phase in self)
        {
            if(phase.Phase!="active")continue;
            if(plane==Slots.Length){if(phase.Code=="boom")return true;continue;}
            if(ShortageStrength(phase.Code,Slots[plane])>0)return true;
        }
        return false;
    }
    private static double ShortageStrength(string code,string slot)
    {
        foreach(var (kind,needs) in ShortageKinds)
            if(kind==code)
                foreach(var (category,need) in needs)
                    if(category==slot)return need;
        return 0;
    }

    private Source[] SourcesOf(NativeMissionNeighbourIndex ready,long cell,long day)
    {
        var key=(cell,day);
        lock(gate)if(cells.TryGetValue(key,out var known))return known;
        var unix=day*DaySeconds;var found=new List<Source>();
        var captured=snapshot()??throw new InvalidOperationException("The pack's snapshot time is not available.");
        foreach(var (address,x,y,z) in ready.InCell(cell))
        {
            if(excluded(address)||ready.Controller(address) is not {} controller)continue;
            var push=Push(address,controller,phases(address,controller,unix),BgsModel.TickOf(address,unix,bgs),BgsModel.TickOf(address,captured,bgs));
            if(push is not null)found.Add(new(address,x,y,z,push));
        }
        var built=found.ToArray();
        lock(gate)
        {
            if(cells.Count>=MaximumCells)cells.Clear();
            cells[key]=built;
        }
        return built;
    }

    /// <summary>What one source pushes at this tick (null: nothing): the phase profile x capacity x strength, shortage per slot and glut last.</summary>
    private float[]? Push(ulong address,NativeSystemController controller,IReadOnlyList<LiveStatePhase> list,long tick,long snapshotTick)
    {
        var capacity=Math.Min(1,Math.Sqrt(Math.Max(0,controller.Population)/options.CapacityPopulation));
        if(capacity<=0||list.Count==0)return null;
        float[]? push=null;
        foreach(var phase in list)
        {
            var profile=Profile(phase,tick);
            if(profile<=0||!PostSnapshot(phase,snapshotTick))continue;
            if(phase.Code=="boom")
            {
                push??=new float[Slots.Length+1];
                push[^1]+=(float)(capacity*profile*glutStrength);
                continue;
            }
            foreach(var (kind,needs) in ShortageKinds)
            {
                if(kind!=phase.Code)continue;
                foreach(var (category,need) in needs)
                {
                    if(need<=1)continue;
                    push??=new float[Slots.Length+1];
                    push[SlotOf[category]]+=(float)(capacity*profile*Strength(need));
                }
            }
        }
        return push;
    }
    /// <summary>The phase's weight at this tick: active ramps over <see cref="NeighbourFieldOptions.RampTicks"/>, recovering halves per tick, pending is nothing.</summary>
    private double Profile(LiveStatePhase phase,long tick)=>phase.Phase switch
    {
        "active"=>Math.Min(1,(double)(tick-phase.FromTick+1)/options.RampTicks),
        "recovering"=>Math.Pow(options.DecayPerTick,tick-phase.FromTick+1),
        _=>0,
    };
    /// <summary>The field is an anomaly against the capture: a state that was already there at the pack's snapshot pushes nothing (a captured active state, or the recovery from one).</summary>
    private static bool PostSnapshot(LiveStatePhase phase,long snapshotTick)
    {
        if(phase.FromTick<=snapshotTick)return false;
        if(phase.Phase!="recovering")return true;
        var duration=LiveStateSchedule.Kind(phase.Code)?.ActiveTicks??0;
        return phase.FromTick-duration>snapshotTick;
    }
    /// <summary>Need on the 0..1 source scale; the Boom glut is the same scale over the measured overall supply multiple (ln(1.786)/ln(6) = 0.32).</summary>
    private double Strength(double need)=>Math.Clamp(Math.Log(need)/Math.Log(options.StrengthScale),0,1);
}
