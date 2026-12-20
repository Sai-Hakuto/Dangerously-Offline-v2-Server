using DangerouslyOffline.Client;
using System.Collections.Concurrent;

namespace DangerouslyOffline.Core;

/// <summary>
/// The Universal Cartographics settled rule (OfflineGameData.PreexistingSettlement: settled before the commander, so no first-discovery credit) kept per
/// system for the process, so a sale list never reads cold economy shards on the request path. MEASURED (TEST 2026-12-01 and locally on the same
/// ledger and packs): the rule reads the system's economy-pack row, a cold shard costs 0.2-3.3 s to parse and the pool keeps about two of the large
/// ones, so the first list after a start took 71 s on TEST (80 s locally, 48 parses for 75 ledger systems).
/// <para>Exact, not a policy: with an economy pack the rule is "the pack row is a pre-colonisation settlement" (the galaxy-store half is implied by such a
/// row), so the answer depends only on the opened pack (an instance never notices a later change of its files) and the surface cut (its identity and
/// its only runtime input, whether the system has a key, are part of the entry). Without a pack, or on a read fault (null), nothing is kept: the next call asks
/// again, as before (a fault counts as not settled at a sale and must not be locked in).</para>
/// <para>Filled by the requests themselves (a miss computes inline, as before) and off the request path by <see cref="Warm"/>: the commander's unsold
/// ledger systems at the session start and each newly scanned system, one at a time on a lowest-priority thread, grouped by shard so a shard is
/// parsed once.</para>
/// </summary>
internal sealed class NativeExplorationSettledCache:IDisposable
{
    /// <summary>Process-wide (the commander sessions of one host share the packs and their parses), by pack directory and system.</summary>
    private static readonly ConcurrentDictionary<(string Root,string Cut,ulong System),(bool Settled,bool Keyed)> Entries=new();
    private const int MaximumEntries=1<<16;
    private const int ShardMask=Economy.EconomyPack.ShardCount-1;

    private readonly Func<string?> root;
    private readonly Func<ulong,bool?> compute,background;
    private readonly Func<ulong,bool> keyed;
    private readonly CancellationToken cancel;
    private readonly ConcurrentQueue<ulong> queue=new();
    private readonly SemaphoreSlim signal=new(0);
    private readonly object start=new();
    private Thread? worker;

    /// <param name="root">The opened economy pack's directory (null: no pack, nothing is kept).</param>
    /// <param name="compute">The rule itself (null: a read fault).</param>
    /// <param name="keyed">Whether the system has a key now (NativeSystemKeys.HasKey: the surface cut's runtime input).</param>
    /// <param name="background">The rule as the warm thread may run it (default <paramref name="compute"/>): the host's never opens a pack (the
    /// catalog's open is not synchronized), it answers null instead.</param>
    internal NativeExplorationSettledCache(Func<string?> root,Func<ulong,bool?> compute,Func<ulong,bool> keyed,CancellationToken cancel,Func<ulong,bool?>? background=null)
    {
        this.root=root;this.compute=compute;this.keyed=keyed;this.cancel=cancel;this.background=background??compute;
    }

    /// <summary>Kept answers (tests and diagnostics).</summary>
    internal static int Count=>Entries.Count;
    /// <summary>Test seam: forgets every kept answer.</summary>
    internal static void Clear()=>Entries.Clear();

    /// <summary>The rule for <paramref name="system"/>: the kept answer, else computed now (and kept unless null or without a pack).</summary>
    internal bool? Get(ulong system)=>Get(system,compute);
    private bool? Get(ulong system,Func<ulong,bool?> compute)
    {
        var directory=root();
        var hasKey=keyed(system);
        if(directory is not null&&Entries.TryGetValue((directory,Cut,system),out var kept)&&kept.Keyed==hasKey)return kept.Settled;
        var found=compute(system);
        if(found is {} value&&directory is not null&&(Entries.Count<MaximumEntries||Entries.ContainsKey((directory,Cut,system))))Entries[(directory,Cut,system)]=(value,hasKey);
        return found;
    }

    /// <summary>Whether an answer is kept for <paramref name="system"/> (no computation).</summary>
    internal bool Known(ulong system)=>root() is {} directory&&Entries.TryGetValue((directory,Cut,system),out var kept)&&kept.Keyed==keyed(system);
    /// <summary>The surface cut in force (keep-list and key table identity; a test scope is another cut).</summary>
    private static string Cut=>Economy.SurfaceCut.Current?.Identity??"";

    /// <summary>
    /// Queues <paramref name="systems"/> for the background thread (started on first use, lowest priority; stopped by the token or <see cref="Dispose"/>).
    /// Never blocks and never fails the caller.
    /// </summary>
    internal void Warm(IEnumerable<ulong> systems)
    {
        if(cancel.IsCancellationRequested||Enqueue(systems)==0)return;
        lock(start)
        {
            if(worker is null)
            {
                worker=new Thread(Run){IsBackground=true,Priority=ThreadPriority.Lowest,Name="uc-settled-warm"};
                worker.Start();
            }
        }
        signal.Release();
    }

    /// <summary>Queues systems for <see cref="Drain"/> without starting the thread (tests); returns how many were queued.</summary>
    internal int Enqueue(IEnumerable<ulong> systems)
    {
        var added=0;
        foreach(var system in systems)if(system!=0){queue.Enqueue(system);added++;}
        return added;
    }

    /// <summary>Computes the queued systems not known yet, grouped by economy shard (the address's low bits) so each cold shard is parsed once.</summary>
    internal void Drain()
    {
        var batch=new HashSet<ulong>();
        while(queue.TryDequeue(out var system))batch.Add(system);
        foreach(var system in batch.Where(value=>!Known(value)).OrderBy(value=>(int)(value&ShardMask)).ThenBy(value=>value))
        {
            if(cancel.IsCancellationRequested)return;
            try{Get(system,background);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                OfflineDiagnostics.Current?.Write("warning","data.authority","uc.settled.warm.failed","A Universal Cartographics settled rule could not be warmed; the sale computes it.",
                    new Dictionary<string,string?>{["system"]=system.ToString(System.Globalization.CultureInfo.InvariantCulture)},error);
            }
        }
    }

    private void Run()
    {
        try
        {
            while(!cancel.IsCancellationRequested)
            {
                signal.Wait(cancel);
                var watch=System.Diagnostics.Stopwatch.StartNew();var before=Count;
                Drain();
                if(Count>before)OfflineDiagnostics.Current?.Write("debug","data.authority","uc.settled.warmed","Universal Cartographics settled rules warmed off the request path.",
                    new Dictionary<string,string?>{["added"]=(Count-before).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["milliseconds"]=watch.ElapsedMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)});
            }
        }
        catch(OperationCanceledException){}
    }

    /// <summary>Joins the background thread (bounded); the owner cancels the token first.</summary>
    public void Dispose()
    {
        Thread? running;
        lock(start)running=worker;
        running?.Join(TimeSpan.FromSeconds(10));
    }
}
