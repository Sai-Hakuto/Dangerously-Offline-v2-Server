using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>How many route requests may run at once in the process; another caller is refused (state_busy), never queued.</summary>
internal sealed class NativeRouteConcurrency
{
    internal const int Maximum=2;
    private int running;
    internal bool TryEnter(){if(Interlocked.Increment(ref running)<=Maximum)return true;Interlocked.Decrement(ref running);return false;}
    internal void Leave()=>Interlocked.Decrement(ref running);
}

/// <summary>
/// The route index of one state directory (docs/ECONOMY-ROUTES.md). A server process has one instance of OfflineGameData per connected commander but one state directory, so the index, its build
/// thread and the request limit are shared per directory: instances acquire the host and the last one out releases it. Opens the file of the current pack, or builds it once on a thread of the lowest
/// priority. A failed build is retried after a pause; a build that cannot succeed (no pack, a damaged pack, the index refused by its bounds) leaves the reader's status at unavailable. Never throws to a caller.
/// </summary>
internal sealed class NativeRouteIndexHost:IDisposable
{
    internal const string SwitchVariable="EDO_ROUTE_INDEX";
    internal static TimeSpan StartDelay{get;set;}=TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan RetryDelay=TimeSpan.FromMinutes(10);
    private static readonly Dictionary<string,NativeRouteIndexHost> Hosts=new(StringComparer.OrdinalIgnoreCase);
    private readonly NativeMarketServices markets;
    private readonly string directory;
    private readonly CancellationTokenSource cancel=new();
    private readonly object gate=new();
    private EconomyRouteIndex? index;
    private Thread? worker;
    private bool refused,failed,disposed;
    private int references;
    private DateTime nextAttempt=DateTime.MinValue;
    internal NativeRouteConcurrency Concurrency{get;}=new();

    private NativeRouteIndexHost(NativeMarketServices markets,string directory){this.markets=markets;this.directory=directory;}
    /// <summary>The shared host of a state directory; each caller releases it once with <see cref="Dispose"/>.</summary>
    /// <param name="stateDirectory">The server's state directory; the file lives in its economy-routes subdirectory.</param>
    internal static NativeRouteIndexHost Create(NativeMarketServices markets,string stateDirectory)
    {
        var directory=Path.Combine(LocalPaths.Directory(stateDirectory),"economy-routes");
        lock(Hosts)
        {
            if(!Hosts.TryGetValue(directory,out var host))Hosts[directory]=host=new NativeRouteIndexHost(markets,directory);
            host.references++;
            return host;
        }
    }

    /// <summary>EDO_ROUTE_INDEX=0 keeps the server from building the index at all (the tab then says unavailable).</summary>
    internal static bool Enabled=>Environment.GetEnvironmentVariable(SwitchVariable)?.Trim().ToLowerInvariant() is not("0" or "false" or "off");

    /// <summary>The index, once ready; asks for a build otherwise (cheap and idempotent).</summary>
    internal EconomyRouteIndex? Current()
    {
        lock(gate){if(index is not null)return index;}
        if(Enabled)Start();
        lock(gate)return index;
    }
    /// <summary>True when the index will not come now (the reader answers unavailable, the tab greys).</summary>
    internal bool Refused{get{lock(gate)return refused||failed||!Enabled;}}

    /// <summary>Starts the background open or build; a no-op while one runs, when ready, or during the retry pause.</summary>
    internal void Start()
    {
        lock(gate)
        {
            if(index is not null||refused||disposed||worker is {IsAlive:true}||!Enabled||DateTime.UtcNow<nextAttempt)return;
            nextAttempt=DateTime.UtcNow+RetryDelay;failed=false;
            worker=new Thread(Run){IsBackground=true,Priority=ThreadPriority.Lowest,Name="economy-route-index"};
            worker.Start();
        }
    }
    private void Run()
    {
        try
        {
            if(cancel.Token.WaitHandle.WaitOne(StartDelay))return;
            if(markets.OpenPack() is not {} pack){lock(gate)nextAttempt=DateTime.UtcNow+TimeSpan.FromSeconds(30);return;}
            var key=EconomyRouteIndex.PackKeyOf(pack);
            var found=EconomyRouteIndex.Open(directory,key);
            if(found is null)
            {
                var (built,result)=EconomyRouteIndex.Build(pack,directory,new EconomyRouteBuildOptions{Cancel=cancel.Token,Reference=markets.Reference});
                found=built;
                OfflineDiagnostics.Current?.Write("info","economy","routes.index.built","The market route index was built.",new Dictionary<string,string?>
                {
                    ["systems"]=result.Systems.ToString(CultureInfo.InvariantCulture),["markets"]=result.Markets.ToString(CultureInfo.InvariantCulture),["rows"]=result.Rows.ToString(CultureInfo.InvariantCulture),
                    ["bytes"]=result.Bytes.ToString(CultureInfo.InvariantCulture),["milliseconds"]=result.Milliseconds.ToString(CultureInfo.InvariantCulture),
                });
            }
            found.Problem=address=>OfflineDiagnostics.Current?.Write("warning","economy","routes.index.record","A route index record could not be read; the system is skipped.",new Dictionary<string,string?>{["system"]=address.ToString(CultureInfo.InvariantCulture)});
            lock(gate)
            {
                if(disposed){found.Dispose();return;}
                index=found;
            }
            OfflineDiagnostics.Current?.Write("info","economy","routes.index.ready","The market route index is ready.",new Dictionary<string,string?>
                {["systems"]=found.Count.ToString(CultureInfo.InvariantCulture),["bytes"]=found.FileBytes.ToString(CultureInfo.InvariantCulture),["memoryBytes"]=found.MemoryBytes.ToString(CultureInfo.InvariantCulture)});
        }
        catch(OperationCanceledException){}
        catch(InvalidDataException error)
        {
            lock(gate)refused=true;
            OfflineDiagnostics.Current?.Write("warning","economy","routes.index.refused","The market route index cannot be built on this pack.",exception:error);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            // A transient failure (disk full, no write permission): the tab says unavailable, not "still building", and the next request after the pause tries again.
            lock(gate)failed=true;
            OfflineDiagnostics.Current?.Write("warning","economy","routes.index.failed","The market route index could not be built; it is retried later.",exception:error);
        }
    }
    /// <summary>Releases one reference; the last one stops the build and closes the file.</summary>
    public void Dispose()
    {
        lock(Hosts)
        {
            if(--references>0)return;
            Hosts.Remove(directory);
        }
        cancel.Cancel();
        Thread? running;
        lock(gate){running=worker;disposed=true;}
        running?.Join(TimeSpan.FromSeconds(10));
        lock(gate){index?.Dispose();index=null;}
    }
}
