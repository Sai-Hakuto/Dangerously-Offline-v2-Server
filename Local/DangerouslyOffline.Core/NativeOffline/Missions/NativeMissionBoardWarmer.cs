using System.Diagnostics;
using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Board warm-up: prepares a disposable draft for solo hosts or runs just the world reads (<see cref="NativeMissionServices.Warm"/>) on a
/// background thread as soon as the commander is at a station, so the first RPC80 of the visit finds the pack shards and starsystem documents
/// cached and answers in milliseconds instead of seconds (EVIDENCE 2026-11-05, Leesti on the 2026-10-29 pack, Debug probe: 3.4..3.7 s cold,
/// 8..14 ms warm; live v67 took 8.1 s with the game running).
/// <para>A prepared draft is isolated from the committed board. Its inputs are checked against the real scope, ranks,
/// active missions, politics and expiry before the first eligible request adopts it. Test boards keep their seeded draws.</para>
/// <para>Thread safety: the reads run inside <see cref="StateStore.Read{T}"/>, the gate that already serializes every starsystem-catalog and pack
/// read (HTTP dispatch, mission calls). A warm-up never takes the UDP world gate. An RPC80 of a system whose warm-up is inside the store is refused at
/// once as "mission-store-busy" (<see cref="InStore"/>; the client retries): the query runs under the UDP world gate, so it never waits for the warm-up
/// there (Fable audit 2026-11-12: a wait of up to 10 s stopped both channels acknowledging). While the warm-up waits for the neighbour index or preloads
/// outside the store (<see cref="Running"/>), the query is served at once with a degraded board that starts no cold read (NativeBoardBudget.ForbidCold),
/// rebuilt in full by the first digest query after NativeMissionServices.DegradedBoardSeconds (tab queries keep the board the client's digest counted, so a
/// degraded board deliberately lasts the whole screen visit).</para>
/// <para>Triggers (OfflineGameData): the first DockingBays grant of a market in the selected system (the client runs that station's instance:
/// the drop at the station, about 1..2 min before the board in the v67 runs), the docked savegame (the market is recorded), and the host start
/// when the save is docked (a relog at a station). One warm-up per system per <see cref="NativeMissionServices.BoardSeconds"/>.</para>
/// </summary>
/// <param name="preload">Loads the current system's economy-pack shards outside the store (EconomyPack is locked by itself; the starsystem catalog is
/// not, so only raw pack reads go here), so the store is held only for the rest; null: none.</param>
/// <param name="missionGate">The mission gate of the host whose boards it warms (default: the committed gate, as the host's), so it reads for the same families.</param>
internal sealed class NativeMissionBoardWarmer(StateStore store,string accountId,INativeMissionWorld world,NativeMissionTestMode test,Func<Task?>? neighboursReady=null,
    bool enabled=true,Action<ulong>? preload=null,NativeMissionGate? missionGate=null,Func<long>? clock=null,NativeRankPolicy? ranks=null,
    Action<NativeMissionServices.BoardRead>? preloadRow=null):IDisposable
{
    internal NativeMissionServices.PreparedStationBoard? Prepared{get;}=
        enabled&&clock is not null&&ranks is not null&&!test.Enabled?new():null;
    private Timer? rotation;
    private (ulong System,ulong Market,long Until)? scheduled;

    /// <summary>Only a committed query schedules the next draft. One shot, no polling while away from the board.</summary>
    internal void Schedule(NativeMissionBoard board)
    {
        if(Prepared is null||board.Catalogue)return;
        var key=(board.System,board.Market,board.ValidUntil);
        lock(gate)
        {
            if(disposed||scheduled==key)return;
            rotation?.Dispose();
            scheduled=key;
            var delay=TimeSpan.FromSeconds(Math.Clamp(board.ValidUntil-clock!()-45,1,NativeMissionServices.BoardSeconds));
            rotation=new Timer(_=>Rotate(key),null,delay,Timeout.InfiniteTimeSpan);
        }
    }
    internal bool Rotate((ulong System,ulong Market,long Until) key)
    {
        lock(gate)
        {
            if(disposed||scheduled!=key)return false;
            return Request(key.System,key.Market,"rotation",key.Until);
        }
    }
    /// <summary>Owner switch: "0", "off" or "false" turns the warm-up off (every board is then built at its query, as before), any other value on;
    /// unset: <c>defaultOn</c> (on for the local solo host, off for the shared-world host).</summary>
    internal const string Variable="EDO_BOARD_WARMUP";
    internal static bool EnabledFromEnvironment(bool defaultOn=true)=>Environment.GetEnvironmentVariable(Variable)?.Trim().ToLowerInvariant() switch
    {
        null or ""=>defaultOn,
        "0" or "off" or "false"=>false,
        _=>true,
    };
    /// <summary>POLICY: how long a warm-up waits for the mission neighbour index (the destination top-up and test targets need it).</summary>
    internal static readonly TimeSpan NeighbourWait=TimeSpan.FromSeconds(30);
    /// <summary>POLICY: a warm-up that did not warm (commander elsewhere, no market, failure) is not retried for its system before this, so the
    /// DockingBays grants of a busy station (every few seconds) start no thread and no store read each.</summary>
    internal const long RetryMilliseconds=30_000;
    private sealed class Job
    {
        internal readonly ManualResetEventSlim Done=new(false);
        /// <summary>True once the warm-up waits for or holds the store (<see cref="NativeMissionBoardWarmer.InStore"/>), until it ends.</summary>
        internal volatile bool InStore;
    }
    private readonly object gate=new();
    private readonly Dictionary<ulong,Job> running=[];
    /// <summary>Last finished warm-up per system: when, and whether it warmed.</summary>
    private readonly Dictionary<ulong,(long At,bool Warmed,ulong Market)> finishedAt=[];
    private bool disposed;
    /// <summary>Warm-ups finished (any outcome); tests.</summary>
    internal int Finished{get{lock(gate)return finished;}}
    private int finished;
    /// <summary>Outcome of the last finished warm-up ("warmed", "moved", "no-market", ...); tests and diagnostics.</summary>
    internal string? LastOutcome{get{lock(gate)return lastOutcome;}}
    private string? lastOutcome;
    /// <summary>Test seam: runs on the warm-up thread before it asks for the store.</summary>
    internal Action? BeforeStore{get;set;}

    /// <summary>
    /// Starts a warm-up of <paramref name="system"/> unless one is running for it, one warmed it less than
    /// <see cref="NativeMissionServices.BoardSeconds"/> ago or one failed to less than <see cref="RetryMilliseconds"/> ago. Cheap and non-blocking (called from the UDP commit and HTTP paths). Returns true when one
    /// was started.
    /// </summary>
    internal bool Request(ulong system,ulong market,string reason,long? priorExpiry=null)
    {
        system&=FactionIdentity.SystemMask;
        if(system==0)return false;
        var job=new Job();
        lock(gate)
        {
            if(!enabled||disposed||running.ContainsKey(system))return false;
            var now=Environment.TickCount64;
            foreach(var stale in finishedAt.Where(entry=>now-entry.Value.At>=NativeMissionServices.BoardSeconds*1000).Select(entry=>entry.Key).ToList())finishedAt.Remove(stale);
            if(reason!="rotation"&&finishedAt.TryGetValue(system,out var last)&&
                (Prepared is null||((market==0||market==last.Market)&&(reason!="solo-login"||Prepared.Ready)))&&
                Environment.TickCount64-last.At<(last.Warmed?NativeMissionServices.BoardSeconds*1000:RetryMilliseconds))return false;
            running[system]=job;
        }
        try{new Thread(()=>Run(system,market,reason,job,priorExpiry)){IsBackground=true,Name="mission-board-warmup"}.Start();}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            lock(gate)running.Remove(system);
            job.Done.Set();
            Log("warning","board.warm.failed","The board warm-up thread could not be started.",new(),error);
            return false;
        }
        return true;
    }

    /// <summary>Whether a warm-up of <paramref name="system"/> is running. Non-blocking (the warmer's own lock only): a board query asks it under the
    /// UDP world gate and is refused as busy instead of waiting.</summary>
    internal bool Running(ulong system)
    {
        lock(gate)return running.ContainsKey(system&FactionIdentity.SystemMask);
    }
    /// <summary>Whether a warm-up of <paramref name="system"/> waits for or holds the store (its document builds): a board query then is refused as busy
    /// instead of queueing behind it. While it waits for the neighbour index or preloads outside the store, a query runs at once and builds a degraded board without cold reads
    /// (NativeMissionHost, coordinator 2026-11-20: refusing for the whole warm-up, up to 30 s neighbour wait plus about 20 s cold preload, was the RPC82 stall
    /// in another form). Non-blocking.</summary>
    internal bool InStore(ulong system)
    {
        lock(gate)return running.TryGetValue(system&FactionIdentity.SystemMask,out var job)&&job.InStore;
    }
    /// <summary>Test seam: runs on the warm-up thread inside the store, before the reads.</summary>
    internal Action? InsideStore{get;set;}

    private void Run(ulong system,ulong market,string reason,Job job,long? priorExpiry)
    {
        var watch=Stopwatch.StartNew();var outcome="failed";long storeMs=0,preloadMs=0,maxSliceMs=0;var documents=0;
        bool StillDocked(AccountState pilot)=>!pilot.Disabled&&pilot.NativeSave is {} save&&save.Profile.CurrentSystem==system&&
            NativeTaxiServices.CommanderMarket(save)==market&&pilot.NativeMissions.Board is {} held&&held.Market==market&&held.ValidUntil==priorExpiry;
        try
        {
            if(priorExpiry!=null&&!store.Read(state=>state.Accounts.TryGetValue(accountId,out var pilot)&&StillDocked(pilot)).GetAwaiter().GetResult())
            {outcome="moved";return;}
            // The neighbour index first (outside the store): without it the warm-up would miss the top-up systems the board reads. Only a build
            // already started is awaited (the delegate never starts one: that opens the catalog's pack, which is serialized by the store).
            try{neighboursReady?.Invoke()?.Wait(NeighbourWait);}
            catch(Exception error)when(error is not OutOfMemoryException){}
            if(Disposed){outcome="disposed";return;}
            var loading=Stopwatch.StartNew();
            // A preload failure only leaves that read to the store part (which reports it as the board build always did).
            try{preload?.Invoke(system);}
            catch(Exception error)when(error is not OutOfMemoryException){}
            preloadMs=loading.ElapsedMilliseconds;
            if(Prepared!=null&&preloadRow!=null)
            {
                // The station routes use this very store. Do not hold its gate while reading a pack,
                // or across an entire batch of tourist destinations. A waiting buyer can proceed
                // between any two documents. No mutable state escapes the read lease.
                bool SameVisit(AccountState a)=>!a.Disabled&&a.NativeSave is {} save&&
                    (save.Profile.CurrentSystem&FactionIdentity.SystemMask)==system&&
                    (priorExpiry==null||StillDocked(a));
                var reads=store.Read(state=>state.Accounts.TryGetValue(accountId,out var a)&&SameVisit(a)
                    ?NativeMissionServices.DraftReads(a,world,system,missionGate??NativeMissionGate.Committed)
                    :null).GetAwaiter().GetResult();
                if(reads==null){outcome="moved";return;}
                var preparation=Stopwatch.StartNew();
                foreach(var item in reads)
                {
                    if(Disposed){outcome="disposed";return;}
                    if(preparation.Elapsed>=NativeBoardBudget.WarmLimit)break;
                    try{preloadRow(item);}
                    catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        Log("warning","board.preload.unavailable","Skipping an unavailable optional system during board preparation.",
                            new(){["system"]=item.Address.ToString(CultureInfo.InvariantCulture)},ex);
                        continue;
                    }
                    if(Disposed){outcome="disposed";return;}
                    var valid=store.Read(state=>
                    {
                        if(!state.Accounts.TryGetValue(accountId,out var a)||!SameVisit(a))return false;
                        var slice=Stopwatch.StartNew();
                        // A row may have been evicted or unavailable. Skip it instead of parsing under the gate.
                        if(!world.DocumentCold(item.Address))
                        {
                            world.Factions(item.Address);
                            documents++;
                        }
                        maxSliceMs=Math.Max(maxSliceMs,slice.ElapsedMilliseconds);
                        return true;
                    }).GetAwaiter().GetResult();
                    if(!valid){outcome="moved";return;}
                }
                preloadMs=loading.ElapsedMilliseconds;
            }
            if(Disposed){outcome="disposed";return;}
            BeforeStore?.Invoke();
            // From here the warm-up waits for or holds the store: a board query of this system is refused as busy (InStore) instead of queueing behind it.
            job.InStore=true;
            outcome=store.Read(state=>
            {
                var held=Stopwatch.StartNew();
                try
                {
                    InsideStore?.Invoke();
                    if(!state.Accounts.TryGetValue(accountId,out var account)||account.Disabled)return "no-commander";
                    if(((account.NativeSave?.Profile.CurrentSystem??0)&FactionIdentity.SystemMask)!=system)return "moved";
                    if(priorExpiry!=null&&!StillDocked(account))return "moved";
                    if(Prepared is {} pending)
                        return pending.Build(account,world,market,clock!(),missionGate??NativeMissionGate.Committed,ranks!,staged:preloadRow!=null);
                    return NativeMissionServices.Warm(account,world,market,test,missionGate);
                }
                finally{storeMs=held.ElapsedMilliseconds;}
            }).GetAwaiter().GetResult();
        }
        catch(ObjectDisposedException){outcome="disposed";}
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            Log("warning","board.warm.failed","The board warm-up failed; the board is built at the query as before.",new(),error);
        }
        finally
        {
            lock(gate)
            {
                running.Remove(system);finished++;lastOutcome=outcome;
                if(outcome!="disposed")finishedAt[system]=(Environment.TickCount64,outcome=="warmed",market);
            }
            job.Done.Set();
            Log("info","board.warm","Board warm-up finished.",
                new(){["system"]=system.ToString(CultureInfo.InvariantCulture),["market"]=market.ToString(CultureInfo.InvariantCulture),["reason"]=reason,
                    ["documents"]=documents.ToString(CultureInfo.InvariantCulture),["maxDocumentMs"]=maxSliceMs.ToString(CultureInfo.InvariantCulture),
                    ["outcome"]=outcome,["totalMs"]=watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture),
                    ["preloadMs"]=preloadMs.ToString(CultureInfo.InvariantCulture),["storeMs"]=storeMs.ToString(CultureInfo.InvariantCulture)});
        }
    }
    private bool Disposed{get{lock(gate)return disposed;}}
    /// <summary>Diagnostics never fail a warm-up thread or the query that waited.</summary>
    private static void Log(string level,string name,string message,Dictionary<string,string?> fields,Exception? error=null)
    {
        try{OfflineDiagnostics.Current?.Write(level,"missions",name,message,fields,error);}
        catch(Exception failure)when(failure is not OutOfMemoryException){}
    }

    /// <summary>Stops new warm-ups and waits (bounded) for running ones, before the store is disposed.</summary>
    public void Dispose()
    {
        Job[] jobs;
        lock(gate){disposed=true;rotation?.Dispose();jobs=running.Values.ToArray();}
        foreach(var job in jobs)job.Done.Wait(TimeSpan.FromSeconds(10));
    }
}
