using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The mission context index of one state directory (docs/MISSION-LOGIC-SPEC.md 6.5), modelled on <see cref="NativeRouteIndexHost"/>: shared per
/// directory and reference-counted (one OfflineGameData per commander, one index). Opens <c>mci-&lt;key&gt;.bin</c> of the current pack or builds it
/// once on a thread of the lowest priority, after the market route index and the mission neighbour grid are ready (it waits for them, never
/// blocks a caller). While it is absent, refused or switched off, <see cref="Current"/> answers null and boards are built exactly as today.
/// Never throws to a caller. EDO_MISSION_CONTEXT=0 keeps it from being built at all.
/// </summary>
internal sealed class MissionContextHost:IDisposable
{
    internal const string SwitchVariable="EDO_MISSION_CONTEXT";
    internal static TimeSpan StartDelay{get;set;}=TimeSpan.FromSeconds(60);
    internal static TimeSpan WaitDelay{get;set;}=TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RetryDelay=TimeSpan.FromMinutes(10);
    /// <summary>POLICY: the build uses at most this share of one core, by time (<see cref="MissionContextIndex.DutyCycle"/>): thread priority is a
    /// no-op on Linux (the server runs on the mini PC), so it is no throttle there.</summary>
    internal static double BuildDuty{get;set;}=0.25;
    private static readonly Dictionary<string,MissionContextHost> Hosts=new(StringComparer.OrdinalIgnoreCase);
    private readonly string directory;
    private readonly Func<EconomyPack?> openPack;
    private readonly Func<EconomyRouteIndex?> routes;
    private readonly Func<bool> routesRefused;
    private readonly NativeMissionNeighbours neighbours;
    private readonly Func<EconomyReference?> reference;
    private readonly CancellationTokenSource cancel=new();
    private readonly object gate=new();
    private MissionContextIndex? index;
    private Thread? worker;
    private bool refused,disposed,reportedUnavailable;
    private int references;
    private DateTime nextAttempt=DateTime.MinValue;

    private MissionContextHost(string directory,Func<EconomyPack?> openPack,Func<EconomyRouteIndex?> routes,Func<bool> routesRefused,NativeMissionNeighbours neighbours,Func<EconomyReference?> reference)
    {this.directory=directory;this.openPack=openPack;this.routes=routes;this.routesRefused=routesRefused;this.neighbours=neighbours;this.reference=reference;}

    /// <summary>The shared host of a state directory (the file sits next to the route index); each caller releases it once with <see cref="Dispose"/>.</summary>
    internal static MissionContextHost Create(string stateDirectory,Func<EconomyPack?> openPack,Func<EconomyRouteIndex?> routes,Func<bool> routesRefused,
        NativeMissionNeighbours neighbours,Func<EconomyReference?> reference)
    {
        var directory=Path.Combine(LocalPaths.Directory(stateDirectory),"economy-routes");
        lock(Hosts)
        {
            if(!Hosts.TryGetValue(directory,out var host))Hosts[directory]=host=new MissionContextHost(directory,openPack,routes,routesRefused,neighbours,reference);
            host.references++;
            return host;
        }
    }
    internal static bool Enabled=>Environment.GetEnvironmentVariable(SwitchVariable)?.Trim().ToLowerInvariant() is not("0" or "false" or "off");

    /// <summary>The static index once ready; asks for an open or build otherwise (cheap and idempotent).</summary>
    internal MissionContextIndex? Current()
    {
        lock(gate){if(index is not null)return index;}
        if(Enabled)Start();else Unavailable("switched off ("+SwitchVariable+"=0)");
        lock(gate)return index;
    }
    internal bool Refused{get{lock(gate)return refused||!Enabled;}}
    /// <summary>Test seam: the worker in progress (null when none started).</summary>
    internal Thread? Worker{get{lock(gate)return worker;}}

    internal void Start()
    {
        lock(gate)
        {
            if(index is not null||refused||disposed||worker is {IsAlive:true}||!Enabled||DateTime.UtcNow<nextAttempt)return;
            nextAttempt=DateTime.UtcNow+RetryDelay;
            // Lowest priority helps on Windows only; the duty cycle is the throttle everywhere.
            worker=new Thread(Run){IsBackground=true,Priority=ThreadPriority.Lowest,Name="mission-context-index"};
            worker.Start();
        }
    }
    private void Unavailable(string reason)
    {
        lock(gate){if(reportedUnavailable)return;reportedUnavailable=true;}
        OfflineDiagnostics.Current?.Write("info","missions","mci.unavailable","The mission context index is not available; boards are built without it.",
            new Dictionary<string,string?>{["reason"]=reason});
    }
    private void Run()
    {
        try
        {
            if(cancel.Token.WaitHandle.WaitOne(StartDelay))return;
            EconomyRouteIndex? market;NativeMissionNeighbourIndex? grid;EconomyPack? pack;
            for(;;)
            {
                pack=openPack();market=routes();grid=neighbours.Index;
                if(pack is not null&&market is not null&&grid is not null)break;
                if(routesRefused()||neighbours.Refused){lock(gate)refused=true;Unavailable(routesRefused()?"the market route index is unavailable":"the neighbour grid is unavailable");return;}
                if(grid is null&&pack is not null)neighbours.Start();
                if(cancel.Token.WaitHandle.WaitOne(WaitDelay))return;
            }
            var bodies=Environment.GetEnvironmentVariable(BodySiteCatalog.Variable) is {Length:>0} configured?configured:Path.Combine(pack.Root,BodySiteCatalog.DirectoryName);
            var key=MissionContextIndex.KeyOf(market.PackKey,bodies);
            var watch=System.Diagnostics.Stopwatch.StartNew();
            Func<NativeMissionNeighbourIndex?> gridSource=()=>neighbours.Index;
            var found=MissionContextIndex.Open(directory,key,gridSource);
            if(found is null)
            {
                BodySiteCatalog? catalog=null;
                try{catalog=BodySiteCatalog.TryOpen(bodies);}
                catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {OfflineDiagnostics.Current?.Write("warning","missions","mci.bodysites","The body-site sidecar cannot be read; the index has no rings or placed settlements.",exception:error);}
                var (built,result)=MissionContextIndex.Build(key,MissionContextIndex.DigestOf(pack),market,catalog is null?null:catalog.Get,reference()??new EconomyReference(pack.Commodities),
                    gridSource,cancel:cancel.Token,duty:BuildDuty,factionHome:FactionHomes(pack));
                // Disposed during the build: nothing is written (the route index may already be gone).
                cancel.Token.ThrowIfCancellationRequested();
                // A failed write (disk full, read-only state directory) loses only the file: the built index is served, and the next start builds again.
                try
                {
                    Directory.CreateDirectory(directory);
                    built.Write(MissionContextIndex.FilePath(directory,key));
                    Sweep(directory,MissionContextIndex.FilePath(directory,key));
                }
                catch(Exception error)when(error is UnauthorizedAccessException or IOException)
                {OfflineDiagnostics.Current?.Write("warning","missions","mci.write.failed","The mission context index file could not be written; the built index is served.",exception:error);}
                found=built;
                OfflineDiagnostics.Current?.Write("info","missions","mci.built","The mission context index was built.",new Dictionary<string,string?>
                {
                    ["systems"]=result.Systems.ToString(CultureInfo.InvariantCulture),["stations"]=result.Stations.ToString(CultureInfo.InvariantCulture),
                    ["factionEntries"]=result.FactionEntries.ToString(CultureInfo.InvariantCulture),["factionNames"]=result.FactionNames.ToString(CultureInfo.InvariantCulture),
                    ["outsideDigest"]=result.OutsideDigest.ToString(CultureInfo.InvariantCulture),["milliseconds"]=result.Milliseconds.ToString(CultureInfo.InvariantCulture),
                    ["sleptMilliseconds"]=result.SleptMilliseconds.ToString(CultureInfo.InvariantCulture),["duty"]=BuildDuty.ToString(CultureInfo.InvariantCulture),
                });
            }
            lock(gate)
            {
                if(disposed)return;
                index=found;
            }
            OfflineDiagnostics.Current?.Write("info","missions","mci.ready","The mission context index is ready.",new Dictionary<string,string?>
                {["systems"]=found.SystemCount.ToString(CultureInfo.InvariantCulture),["stations"]=found.StationCount.ToString(CultureInfo.InvariantCulture),
                 ["bytes"]=found.Bytes.ToString(CultureInfo.InvariantCulture),["milliseconds"]=watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)});
        }
        catch(OperationCanceledException){}
        catch(InvalidDataException error)
        {
            lock(gate)refused=true;
            Unavailable("cannot be built on this pack");
            OfflineDiagnostics.Current?.Write("warning","missions","mci.refused","The mission context index cannot be built on this pack.",exception:error);
        }
        catch(OutOfMemoryException error)
        {
            // The index is optional: out of memory turns it off for this process (boards are built without it), never takes the server down.
            lock(gate)refused=true;
            Unavailable("out of memory while building");
            OfflineDiagnostics.Current?.Write("error","missions","mci.oom","The mission context index ran out of memory; it is off for this process.",exception:error);
        }
        catch(Exception error)
        {
            // Transient (disk full, no write permission): retried after the pause by the next caller.
            OfflineDiagnostics.Current?.Write("warning","missions","mci.failed","The mission context index could not be built; it is retried later.",exception:error);
        }
    }
    /// <summary>
    /// Removes what earlier builds left in the directory: other index files (<c>mci-*.bin</c>), set-aside ones (<c>*.invalid</c>) and this
    /// process's own temporary files. Another process's temporary file (a build in progress elsewhere) is left alone unless it is a day old.
    /// </summary>
    internal static void Sweep(string directory,string keep)
    {
        var own="."+Environment.ProcessId.ToString(CultureInfo.InvariantCulture)+".tmp";
        foreach(var file in Directory.EnumerateFiles(directory,"mci-*"))
        {
            if(string.Equals(file,keep,StringComparison.OrdinalIgnoreCase))continue;
            var name=Path.GetFileName(file);
            var stale=name.EndsWith(".bin",StringComparison.Ordinal)||name.EndsWith(".invalid",StringComparison.Ordinal)||name.EndsWith(own,StringComparison.Ordinal)
                ||name.EndsWith(".tmp",StringComparison.Ordinal)&&File.GetLastWriteTimeUtc(file)<DateTime.UtcNow.AddDays(-1);
            if(stale)try{File.Delete(file);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }

    /// <summary>The faction index's home system of a faction (0: unknown); null when the pack has no usable faction index.</summary>
    internal static Func<string,ulong>? FactionHomes(EconomyPack pack)
    {
        FactionIndex? factions;
        try{factions=pack.FactionIndex;}catch(InvalidDataException){return null;}
        return factions is null?null:name=>factions.Find(name)?.Home??0;
    }
    public void Dispose()
    {
        lock(Hosts)
        {
            if(references<=0||--references>0)return;
            // Only this instance: a host registered again under the same directory is not touched.
            if(Hosts.TryGetValue(directory,out var registered)&&ReferenceEquals(registered,this))Hosts.Remove(directory);
        }
        cancel.Cancel();
        Thread? running;
        lock(gate){running=worker;disposed=true;}
        running?.Join(TimeSpan.FromSeconds(10));
        lock(gate)index=null;
    }
}

/// <summary>
/// One world's view of the shared index (per OfflineGameData): the host's static layer bound to this world's live layer (its BGS view, own
/// colony, Thargoid-war list). Re-binds when the host's index changes. Null until the index is ready.
/// </summary>
internal sealed class MissionContextSource(Func<MissionContextIndex?> current,Func<MissionContextLive> live)
{
    private readonly Lock gate=new();
    private (MissionContextIndex Static,MissionContextIndex Bound)? bound;
    internal MissionContextIndex? Index
    {
        get
        {
            if(current() is not {} ready)return null;
            lock(gate){if(bound is {} known&&ReferenceEquals(known.Static,ready))return known.Bound;}
            // The live layer is made outside the lock (it reads the host's site data); a concurrent first read may make two, the first stored wins.
            var view=ready.Bind(live());
            lock(gate)
            {
                if(bound is {} known&&ReferenceEquals(known.Static,ready))return known.Bound;
                bound=(ready,view);
                return view;
            }
        }
    }
    /// <summary>Drops one system's live view (the BGS tick's written systems); a no-op until the index is bound.</summary>
    internal void Invalidate(ulong system){MissionContextIndex? view;lock(gate)view=bound?.Bound;view?.Invalidate(system);}
    internal void InvalidateAll(){MissionContextIndex? view;lock(gate)view=bound?.Bound;view?.Live.InvalidateAll();}
}
