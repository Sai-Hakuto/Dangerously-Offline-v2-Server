using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The host side of the event director (docs/EVENT-DIRECTOR-SPEC.md, server.json <c>online.director</c>, every switch default off). Phases 1 to 3: it owns the pure background layer
/// over the pack's digest, the in-memory developer events and the merged event view that markets, states and news read. Nothing here writes <c>state.json</c>; the stored near-commander
/// layer of phase 4 (<see cref="NativeDirectorRealised"/>, <c>online.director.realised</c>) plugs in as one more <see cref="IDirectorEventLayer"/>. Never throws to a caller: until the digest index
/// is ready (built once on a background thread) there are no events.
/// </summary>
internal sealed class NativeDirector
{
    internal const long RetrySeconds=30;
    private readonly Func<EconomyPack?> openPack;
    private readonly Func<long> clock;
    private readonly Func<ulong,bool>? excluded;
    private readonly Func<uint,bool>? tradable;
    private readonly Lock gate=new();
    private DirectorEventView? view;
    private DirectorShocks? shocks;
    private readonly DevLayer dev=new();
    private Task? building;
    private bool refused;
    private long nextAttempt=long.MinValue;
    internal DirectorSettings Settings{get;}
    internal DirectorOptions Options{get;}
    internal DirectorKindTable Table=>DirectorKindTable.Bundled;
    /// <summary>The stored near-commander layer (null unless <c>enabled</c>, <c>markets</c> and <c>realised</c> are all on: with it null every path below is as in phases 1 to 3).</summary>
    internal NativeDirectorRealised? Realised{get;}
    /// <summary>The event missions (phase 5; null unless the stored layer and <c>missions</c> are on: with it null no board changes).</summary>
    internal NativeDirectorMissions? Missions{get;}

    /// <param name="excluded">Systems the director never touches (the host's pinned official documents).</param>
    /// <param name="tradable">Goods an event may name (the live board's rule).</param>
    internal NativeDirector(DirectorSettings settings,Func<EconomyPack?> openPack,Func<long> clock,Func<ulong,bool>? excluded=null,Func<uint,bool>? tradable=null,DirectorOptions? options=null)
    {
        Settings=settings;this.openPack=openPack;this.clock=clock;this.excluded=excluded;this.tradable=tradable;
        Options=options??new DirectorOptions{Seed=settings.Seed};
        Options.Validate();
        Realised=settings is {Enabled:true,Markets:true,Realised:true}?new NativeDirectorRealised(this):null;
        Missions=Realised is not null&&settings.Missions?new NativeDirectorMissions(this,Realised):null;
    }
    /// <summary>True for a system the director never touches (the host's pinned official documents).</summary>
    internal bool Excludes(ulong system)=>excluded?.Invoke(system)==true;
    /// <summary>True when this event may carry a faction state on this server (<c>states</c> on and the kind allows it at its tier): such an event stays out of the stored layer.</summary>
    internal bool StateBorne(DirectorEvent item)=>Settings.States&&item.Kind.State.Length>0&&DirectorKindTable.MaySetState(item.Kind.State,item.Kind.StateMinTier,item.Tier);
    /// <summary>Test seam: a host over a given galaxy, ready at once.</summary>
    internal static NativeDirector ForGalaxy(DirectorSettings settings,DirectorGalaxy galaxy,Func<long> clock,DirectorOptions? options=null,Func<ulong,bool>? excluded=null,Func<uint,bool>? tradable=null)
    {
        var director=new NativeDirector(settings,()=>null,clock,excluded,tradable,options);
        director.Install(galaxy);
        return director;
    }
    private void Install(DirectorGalaxy galaxy)
    {
        var background=new DirectorBackground(galaxy,Options);
        var built=new DirectorEventView(background,Realised is null?[dev]:[dev,Realised],excluded);
        lock(gate){shocks=new DirectorShocks(built,Options,tradable);view=built;}
    }
    /// <summary>The market term installed in <see cref="EconomyModelOptions.Shocks"/>; a forwarder, so the market service can be built before the index is ready.</summary>
    internal IShockSource Shocks=>new Forward(this);
    private sealed class Forward(NativeDirector owner):IShockSource
    {
        public MarketShock? At(EconomyMarket market,SystemEconomy? system,long windowStartUnixMs,EconomyReference reference)
        {
            try{return owner.Current?.Shocks.At(market,system,windowStartUnixMs,reference);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                OfflineDiagnostics.Current?.Write("warning","director","shock.failed","An event shock could not be evaluated; the market is served without it.",exception:error);
                return null;
            }
        }
    }
    private (DirectorEventView View,DirectorShocks Shocks)? Current
    {
        get
        {
            lock(gate)if(view is not null)return (view,shocks!);
            Start();
            return null;
        }
    }
    /// <summary>The merged event view (null until the index is ready).</summary>
    internal DirectorEventView? View=>Current?.View;
    internal DirectorShocks? MarketShocks=>Current?.Shocks;
    /// <summary>Starts the background index build when none is running or done and the pack opens; cheap and idempotent.</summary>
    internal void Start()
    {
        EconomyPack? pack;
        lock(gate)
        {
            if(view is not null||refused||building is {IsCompleted:false}||clock()<nextAttempt)return;
            nextAttempt=clock()+RetrySeconds;
        }
        try{pack=openPack();}
        catch(Exception error)when(error is not OutOfMemoryException){pack=null;}
        if(pack is null)return;
        lock(gate)
        {
            if(view is not null||refused||building is {IsCompleted:false})return;
            building=Task.Run(()=>Build(pack));
        }
    }
    private void Build(EconomyPack pack)
    {
        try
        {
            var galaxy=DirectorGalaxy.FromPack(pack,Options.CellLy);
            Install(galaxy);
            OfflineDiagnostics.Current?.Write("info","director","index.ready","The event director's galaxy index is ready.",new Dictionary<string,string?>{["systems"]=galaxy.Count.ToString(CultureInfo.InvariantCulture)});
        }
        catch(Exception error)when(error is UnauthorizedAccessException or IOException)
        {
            OfflineDiagnostics.Current?.Write("warning","director","index.unavailable","The event director's galaxy index could not be read; retried after a backoff.",exception:error);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            lock(gate)refused=true;
            OfflineDiagnostics.Current?.Write("warning","director","index.unavailable","The event director's galaxy index cannot be built; no events will run.",exception:error);
        }
    }
    /// <summary>The events running in the cells around a point at <paramref name="unix"/>, with their distance, nearest first.</summary>
    internal IReadOnlyList<(DirectorEvent Event,double Distance)> Running((double X,double Y,double Z) point,double ly,long unix)
    {
        if(View is not {} current)return [];
        var list=new List<(DirectorEvent,double)>();
        foreach(var cell in current.Background.Galaxy.CellsNear(point.X,point.Y,point.Z,ly))
            foreach(var item in current.Running(cell,unix))
                if(Distance(item,point) is var distance&&distance<=ly)list.Add((item,distance));
        return list.OrderBy(entry=>entry.Item2).ThenBy(entry=>entry.Item1.Id,StringComparer.Ordinal).ToArray();
    }
    /// <summary>The accepted candidates (false rumours included) of the cells around a point with raw hours in [fromHour, toHour), by onset.</summary>
    internal IReadOnlyList<(DirectorEvent Event,double Distance)> Candidates((double X,double Y,double Z) point,double ly,long fromHour,long toHour)
    {
        if(View is not {} current)return [];
        var list=new List<(DirectorEvent,double)>();
        foreach(var cell in current.Background.Galaxy.CellsNear(point.X,point.Y,point.Z,ly))
            foreach(var item in current.Background.Candidates(cell,fromHour,toHour))
                if(excluded?.Invoke(item.System)!=true&&Distance(item,point) is var distance&&distance<=ly)list.Add((item,distance));
        return list.OrderBy(entry=>entry.Item1.Onset).ThenBy(entry=>entry.Item1.Id,StringComparer.Ordinal).ToArray();
    }
    private static double Distance(DirectorEvent item,(double X,double Y,double Z) point)
    {
        double dx=item.X-point.X,dy=item.Y-point.Y,dz=item.Z-point.Z;
        return Math.Sqrt(dx*dx+dy*dy+dz*dz);
    }
    /// <summary>The coordinates of a populated system (null: not indexed, or the index is not ready).</summary>
    internal (double X,double Y,double Z)? Point(ulong system)=>View?.Background.Galaxy.Find(system) is {} found?(found.X,found.Y,found.Z):null;
    /// <summary>
    /// The events of one system (state-capable or not) that have started and are still within <paramref name="tailHours"/> of their end at <paramref name="unix"/>; background plus developer
    /// events. The window look-back covers the longest event and its tail.
    /// </summary>
    internal IReadOnlyList<DirectorEvent> OfSystem(ulong system,long unix,int tailHours)
    {
        if(View is not {} current||current.Background.Galaxy.Find(system) is not {} here)return [];
        var hour=Math.DivRem(unix,3600).Quotient;
        var cell=DirectorCell.At(here.X,here.Y,here.Z,Options.CellLy);
        var found=new Dictionary<string,DirectorEvent>(StringComparer.Ordinal);
        foreach(var item in current.Background.Between(cell,hour-DirectorKindTable.MaxDurationHours-tailHours-1,hour+1))
            if(item.System==here.Address&&item.Onset<=unix&&unix<item.End+tailHours*3600L)found[item.Id]=item;
        foreach(var item in dev.All())
            if(item.System==here.Address&&item.Onset<=unix&&unix<item.End+tailHours*3600L)found[item.Id]=item;
        return found.Values.OrderBy(item=>item.Onset).ThenBy(item=>item.Id,StringComparer.Ordinal).ToArray();
    }

    // ------------------------------------------------------------------ developer events (in memory: a test aid, lost at restart; the persisted layer is phase 4)

    private sealed class DevLayer:IDirectorEventLayer
    {
        private readonly Lock gate=new();
        private readonly List<DirectorEvent> events=[];
        private long revision;
        public long Revision{get{lock(gate)return revision;}}
        public IEnumerable<DirectorEvent> Running(DirectorCell cell,long unix){lock(gate)return events.Where(item=>item.Cell==cell&&item.Running(unix)).ToArray();}
        internal IReadOnlyList<DirectorEvent> All(){lock(gate)return events.ToArray();}
        internal void Add(DirectorEvent item,int maximum)
        {
            lock(gate){events.Add(item);while(events.Count>maximum)events.RemoveAt(0);revision++;}
        }
        internal bool End(string id,long unix)
        {
            lock(gate)
            {
                var index=events.FindIndex(item=>item.Id==id||item.Id.EndsWith(id,StringComparison.Ordinal));
                if(index<0)return false;
                // The end takes effect at each market's next window (Force reads the window start), never inside a window.
                events[index]=events[index] with{EarlyEnd=Math.Max(events[index].Onset+1,unix)};
                revision++;
                return true;
            }
        }
    }
    internal const int MaximumDevEvents=16;
    /// <summary>
    /// A developer spawn at <paramref name="system"/> (spec 4.8): onset now, but a market takes it from its next re-price window start, so there is no change inside a window. It bypasses the
    /// budget and the cooldowns, never the clamps. Null: the system is unknown, or the kind's preconditions fail outright.
    /// </summary>
    /// <param name="market">The station to aim a market-scope event at (0: the hashed pick).</param>
    internal DirectorEvent? Spawn(DirectorKind kind,ulong system,DirectorTier tier,DirectorShape? shape,long now,ulong market=0)
    {
        if(View?.Background.Galaxy.Find(system) is not {} here||excluded?.Invoke(here.Address)==true)return null;
        var cuts=new[]{0.0,Options.NotableCut,Options.MajorCut,Options.CrisisCut,1.0};
        var severity=(cuts[(int)tier]+cuts[(int)tier+1])/2;
        var chosen=shape??kind.Shapes.OrderByDescending(pair=>pair.Value).ThenBy(pair=>pair.Key).First().Key;
        var seed=LiveStateSchedule_Hash(kind.Id,system,now);
        var item=new DirectorEvent("dir:"+seed.ToString("x16",CultureInfo.InvariantCulture),kind,DirectorCell.At(here.X,here.Y,here.Z,Options.CellLy),here.Address,here.X,here.Y,here.Z,now,
            (kind.DurationDaysMin+kind.DurationDaysMax)*12,severity,tier,chosen,seed,'d'){TargetMarket=market};
        // With the stored layer on, a spawn is stored and takes relief and twists; one that may carry a faction state stays in memory, as a state needs the phase 1-3 path (owner decision 10).
        if(Realised is null||StateBorne(item)||!Realised.Store(item,now))dev.Add(item,MaximumDevEvents);
        return item;
    }
    private static ulong LiveStateSchedule_Hash(string kind,ulong system,long now)
    {
        var h=14695981039346656037UL;
        foreach(var c in kind){h^=c;h*=1099511628211UL;}
        return (h^system)*0x9E37_79B9_7F4A_7C15UL^(ulong)now;
    }
    /// <summary>Ends a developer event or, with the stored layer on, a stored one (the id or its last characters). False: no such event (other background events end by their shape).</summary>
    internal bool EndDev(string id,long now)=>dev.End(id,now)||Realised?.End(id,now)==true;
    internal IReadOnlyList<DirectorEvent> DevEvents=>dev.All();
}
