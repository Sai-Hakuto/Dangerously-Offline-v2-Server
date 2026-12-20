using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core.Economy;

/// <summary>State of a pack's galaxy faction index (see EconomyPack.FactionIndexState).</summary>
public enum FactionIndexStatus{Absent,Ready,Unavailable}
/// <summary>Galaxy-wide commodity statistics from the pack's commodities.json (community dump derived).</summary>
public sealed record EconomyPackCommodity(uint Id,string Symbol,string Name,string Category,long? BuyMean,long? SellMean,long? BuyMin,long? BuyMax,long? SellMin,long? SellMax,bool Rare);
/// <summary>One baseline market row: [commodityId, supply, demand, buyPrice, sellPrice].</summary>
public sealed record EconomyMarketRow(uint CommodityId,long Supply,long Demand,long BuyPrice,long SellPrice);
public sealed record EconomyFaction(string Name,string State,IReadOnlyList<string> ActiveStates)
{
    /// <summary>Optional pack strings ("" when absent) and influence fraction (null when absent).</summary>
    public string Allegiance{get;init;}="";
    public string Government{get;init;}="";
    public double? Influence{get;init;}
    /// <summary>Pending and recovering states as the pack lists them (empty when absent; recovering needs a pack built with recoveringStates).</summary>
    public IReadOnlyList<string> PendingStates{get;init;}=[];
    public IReadOnlyList<string> RecoveringStates{get;init;}=[];
    /// <summary>Live impact state from the BGS overlay (started states and crisis relief; <see cref="LiveImpact"/>); null without one. Never mutated.</summary>
    public BgsFactionImpact? Impact{get;init;}
}
public sealed record EconomyMarket(ulong MarketId,string Name,string Type,double Distance,IReadOnlyList<string> Services,IReadOnlyDictionary<string,double> Economies,
    string ControllingFaction,string ControllingFactionState,IReadOnlyList<EconomyMarketRow> Commodities,IReadOnlyList<uint> Prohibited)
{
    // The October pack labels two classes of orbital NPC assets as planetary outposts.
    // Normalize only these exact source pairs, including reads from older trade indexes.
    internal static bool MisclassifiedShip(string? name,string? type)=>
        type=="Planetary Outpost"&&name is "System Colonisation Ship" or "Stronghold Carrier";
    public string Type{get;init;}=MisclassifiedShip(Name,Type)
        ?(Name=="Stronghold Carrier"?"Stronghold Carrier":"Mega ship"):Type;
    public bool HasService(string name)=>Services.Any(value=>string.Equals(value,name,StringComparison.OrdinalIgnoreCase));
    public bool HasBlackMarket=>HasService("Black Market")||HasService("blackmarket");
    // Capture provenance before WithBlackMarket adds any local services. Preserve through record copies.
    internal bool CatalogBlackMarket{get;init;}
    public bool IsFleetCarrier=>Type.Contains("Carrier",StringComparison.OrdinalIgnoreCase);
    /// <summary>Planetary/settlement station types (local heuristic over the Spansh station type).</summary>
    public bool IsSurface=>Type.Contains("Planetary",StringComparison.OrdinalIgnoreCase)||Type.Contains("Settlement",StringComparison.OrdinalIgnoreCase)||Type.Contains("Surface",StringComparison.OrdinalIgnoreCase);
    public string PrimaryEconomy{get;init;}="";
    public string Government{get;init;}="";
    /// <summary>Landing pad counts from the pack's [large, medium, small].</summary>
    public (int Large,int Medium,int Small) Pads{get;init;}
    public bool IsProhibited(uint id)=>Prohibited.Contains(id);
    /// <summary>Ship and outfitting module catalogue ids offered here (sorted, distinct; empty when the pack has none).</summary>
    public IReadOnlyList<uint> Shipyard{get;init;}=[];
    public IReadOnlyList<uint> Outfitting{get;init;}=[];
    /// <summary>
    /// Normalized states the baseline rows were captured under (<see cref="MarketModel.ActiveStates"/> of the pack record, stamped at parse).
    /// `with` copies keep it, so an overlay that changes the current state (conflicts, a BGS tick) scales the rows by
    /// current/snapshot only (S3: no double counting). Empty for markets built elsewhere: their rows are a no-state equilibrium.
    /// </summary>
    public IReadOnlyList<string> SnapshotStates{get;init;}=[];
    public EconomyMarketRow? Row(uint id)=>Commodities.FirstOrDefault(row=>row.CommodityId==id);
}
public sealed record SystemEconomy(ulong Address,string Name,IReadOnlyList<EconomyFaction> Factions,EconomyFaction? ControllingFaction,IReadOnlyList<EconomyMarket> Markets)
{
    public EconomyMarket? Market(ulong marketId)=>Markets.FirstOrDefault(market=>market.MarketId==marketId);
    /// <summary>Optional system fields from the pack ("" / null when absent).</summary>
    public (double X,double Y,double Z)? Coords{get;init;}
    public string Allegiance{get;init;}="";
    public string Government{get;init;}="";
    public string PrimaryEconomy{get;init;}="";
    public string SecondaryEconomy{get;init;}="";
    public string Security{get;init;}="";
    public long? Population{get;init;}
    /// <summary>Source data timestamp (ISO 8601 text as written by the pack builder).</summary>
    public string Date{get;init;}="";
    /// <summary>Powerplay members (Spansh names; "" / empty when the pack has none).</summary>
    public string ControllingPower{get;init;}="";
    public string PowerState{get;init;}="";
    public IReadOnlyList<string> Powers{get;init;}=[];
    /// <summary>Explicit conflict pairs (state code war/civilwar/election, attacker name, other name) set by <see cref="ConflictOverrides"/>;
    /// listed before the pack's influence pairing, whose factions they take out of it. Empty for a plain pack system.</summary>
    public IReadOnlyList<(string Type,string Attacker,string Other)> ConflictPairs{get;init;}=[];
    /// <summary>Conflicts of the background simulation (<see cref="BgsModel.Apply"/>) with day counters and stakes; listed after
    /// <see cref="ConflictPairs"/> and before the state-derived pairing. Empty for a plain pack system.</summary>
    public IReadOnlyList<BgsConflictView> BgsConflicts{get;init;}=[];
    /// <summary>Unix time of the last BGS tick that changed the system (0: none); the document's lastChanged is at least this (never past now).</summary>
    public long BgsStamp{get;init;}
    /// <summary>BGS state version the system was overlaid with (0: none); built documents are cached per version.</summary>
    public long BgsVersion{get;init;}
    /// <summary>True once the live state schedule (<see cref="LiveStateSchedule"/>) changed this view; it is never applied twice.</summary>
    public bool LiveStates{get;init;}
    /// <summary>
    /// Faction states the event director set on this view (docs/EVENT-DIRECTOR-SPEC.md 4.2). A market counts one from its first re-price window after the event's onset to the window
    /// after its end (<see cref="MarketModel.PricedStates"/>), so an entry outlives its active phase by up to one window. Empty without the director.
    /// </summary>
    public IReadOnlyList<DirectorStateMark> DirectorStates{get;init;}=[];
    /// <summary>Settlements the commander's side holds against its war opponent (ONF-20, <see cref="BgsModel.Secured"/>): market → (holder,
    /// opponent) faction names. While that pair is at war the war pass serves them as plain settlements, so they leave the battlesites.</summary>
    public IReadOnlyDictionary<ulong,(string Holder,string Opponent)> SecuredSettlements{get;init;}=new Dictionary<ulong,(string,string)>();
    /// <summary>Settlement states held by the commander's accepted missions (<see cref="SettlementStates"/>, POLICY): settlement market → the bgs_state word
    /// its document served when the job was offered. While the job runs the settlement keeps that word (and its scenarioCSMState). Empty: none held.</summary>
    public IReadOnlyDictionary<ulong,string> SettlementPins{get;init;}=new Dictionary<ulong,string>();
    /// <summary>Faction-id inputs of the pack snapshot (controller, names) once the BGS overlay may change the controller or the faction set,
    /// so ids never move (FactionIdentity ordinal 0 = the snapshot controller); null / empty: the system's own controller and names.</summary>
    public string? IdentityController{get;init;}
    public IReadOnlyList<string> IdentityNames{get;init;}=[];
    /// <summary>A colony system's levels from its finished facilities (<see cref="ColonySystemLevels"/>, online.economy.colonyLevels); null for every other
    /// system and while the switch is off. <see cref="StarsystemProfile.Levels"/> serves them instead of the band rule.</summary>
    public ColonyLevels? ColonyLevels{get;init;}
    /// <summary>Surface markets the surface cut left out of this view (<see cref="SurfaceCut"/>, EDO_SURFACE_KEEP); 0 for every other system and
    /// while the rule is off. The starsystem document takes its own stamp (<see cref="StarsystemDocumentBuilder.SurfaceCutOffset"/>).</summary>
    public int SurfaceCutMarkets{get;init;}
}

/// <summary>
/// Read-only economy pack ("edo-economy-pack/1", built by build_economy_pack.py). Shards are
/// loaded lazily; each instance remembers a bounded LRU of them and the process keeps one byte budget of parsed shards per pack directory (see Pool). All ids are read as exact UInt64/UInt32, never doubles.
/// A missing shard file means "no data" (null); a malformed shard throws InvalidDataException and
/// is never cached, so the caller decides whether to serve an empty market or fail the request.
/// When the manifest has an optional "shardSha256" map, every shard file is verified against it before parsing.
/// </summary>
public sealed class EconomyPack
{
    public const string Format="edo-economy-pack/1";
    public const int ShardCount=4096;
    public const int DefaultCacheShards=64;
    public const long DefaultMaxShardBytes=256L<<20;
    /// <summary>
    /// How many shards (by retained estimate) one instance remembers; what stays parsed is the process-wide <see cref="ProcessCacheBytes"/>. The shards are very uneven (median 10 KB gz, the largest 34 MB gz = 216 MB JSON = 475 MB parsed), so a shard count alone is no
    /// bound: 64 shards of the populated bubble are most of the pack (about 8 GB parsed). The two newest shards are always remembered, whatever their size, so that alternating
    /// reads of a large shard and any other shard never reparse the large one.
    /// </summary>
    public const long DefaultCacheBytes=640L<<20;
    /// <summary>A shard whose .json.gz is at most this big is cheap to load (a few MB parsed): see <see cref="SystemIfCheap"/>.</summary>
    public const long CheapShardFileBytes=2L<<20;
    private const int MaximumCommodities=16_384,MaximumOffers=4096;
    private const int MaximumMarketRows=EconomyPackLimits.MaximumMarketRows,MaximumMarketsPerSystem=EconomyPackLimits.MaximumMarketsPerSystem;
    /// <param name="JsonLengths">Each system's JSON bytes in the shard (the retained estimate of one cached system, <see cref="RememberSystem"/>).</param>
    /// <param name="Length">The shard file's identity when it was parsed (length, last write, manifest hash): what the cached systems of it were read from.</param>
    private sealed record Shard(int Key,IReadOnlyDictionary<ulong,SystemEconomy> Systems,long EstimatedBytes,IReadOnlyDictionary<ulong,int> JsonLengths,long Length,long Written,string? Hash);

    /// <summary>
    /// The systems the process has read, kept parsed beside the shard pool (perf 2026-11-19). A shard is the unit of parsing (thousands of systems, 0.5..4 s, up to
    /// hundreds of MB) and the pool keeps about two populated shards: MEASURED on TEST 2026-11-19, 36 parses (76 s) in 20 minutes over 10 distinct shards, every
    /// jump and every shipyard modules/list reparsing shards it had parsed minutes before, because the few systems a session reads (current, home, jump origin and
    /// destination, the shipyard's reference stations) sit in different shards. A system read once is answered from here while its shard is not resident.
    /// <para>The same values: an entry is the very <see cref="SystemEconomy"/> its shard parse produced (records are immutable), for the same pack root, black-market
    /// policy and commodity table, and the same shard identity (the manifest hash when the pack lists one). A hit never checks the shard file again: that is the
    /// staleness a resident shard already has; a reparse of a shard whose file changed drops that shard's entries.</para>
    /// <para>Residency: the shard pool is unchanged (a resident shard is still read first, so recency and the pin behave as before). A miss answered here leaves the
    /// shard unparsed, so the memory-only readers (<see cref="PeekSystem"/>, <see cref="SystemIfCheap"/>) answer from here for the systems read before, and no longer
    /// for an unread sibling of that shard that a reparse would have made resident.</para>
    /// Its own lock: never the instance gate or the parse gate, so a hit does not queue behind a parse.
    /// </summary>
    private sealed class SystemCache
    {
        internal readonly Dictionary<(string Root,bool BlackMarket,int Commodities,ulong Address),LinkedListNode<SystemEntry>> Nodes=new();
        internal readonly LinkedList<SystemEntry> Order=new();
        internal long Bytes;
    }
    /// <param name="System">Null: the shard holds no such system.</param>
    private sealed record SystemEntry((string Root,bool BlackMarket,int Commodities,ulong Address) Key,SystemEconomy? System,long Bytes,long Length,long Written,string? Hash);
    private static readonly SystemCache Systems=new();
    /// <summary>Default <see cref="SystemCacheBytes"/>: a few hundred populated systems (the average populated system parses to about 70 KB, a hub to a few MB).</summary>
    public const long DefaultSystemCacheBytes=128L<<20;
    private static long systemCacheBytes=DefaultSystemCacheBytes;
    /// <summary>The retained estimate the process keeps of read systems (<see cref="SystemCache"/>), all packs together; least recently used first out.</summary>
    public static long SystemCacheBytes
    {
        get=>Interlocked.Read(ref systemCacheBytes);
        set{ArgumentOutOfRangeException.ThrowIfLessThan(value,0);Interlocked.Exchange(ref systemCacheBytes,value);lock(Systems)TrimSystems(value);}
    }
    /// <summary>Entries and retained estimate of the read-system cache (diagnostics and tests).</summary>
    public static (int Systems,long Bytes) SystemCacheUsage{get{lock(Systems)return (Systems.Order.Count,Systems.Bytes);}}
    private static long processShardParses;
    /// <summary>Shard parses this process made (all packs; tests and diagnostics).</summary>
    internal static long ProcessShardParses=>Interlocked.Read(ref processShardParses);
    /// <summary>Test barrier for a cold load after entering the process-wide parse gate.</summary>
    internal Action<int>? BeforeShardParse{get;set;}
    /// <summary>Test switch: false answers every miss by its shard again, as before the read-system cache (replies must not depend on it).</summary>
    internal static bool SystemCacheEnabled{get;set;}=true;
    private (string,bool,int,ulong) SystemKey(ulong address)=>(Root,BlackMarketEverywhere,Commodities.Count,address);
    private string? ExpectedHash(ulong address)=>shardHashes is not null&&shardHashes.TryGetValue(ShardKey(address).ToString("x3",CultureInfo.InvariantCulture),out var hash)?hash:null;
    /// <summary>The shard file identity (length, last write) this instance answers for, per shard: taken the first time the instance needs it (one stat per shard
    /// and instance) and from each parse it makes. As with a resident shard, an instance never notices a later change of the file; a new instance does.</summary>
    private readonly Dictionary<int,(long Length,long Written)> shardFiles=new();
    private (long Length,long Written)? ShardFile(int key)
    {
        lock(shardFiles)if(shardFiles.TryGetValue(key,out var known))return known;
        var info=new FileInfo(Path.Combine(Root,"shards",key.ToString("x3",CultureInfo.InvariantCulture)+".json.gz"));
        if(!info.Exists)return null;
        lock(shardFiles)return shardFiles[key]=(info.Length,info.LastWriteTimeUtc.Ticks);
    }
    /// <summary>A system this process read before (null value: its shard holds none), from memory and at most one stat per shard and instance.</summary>
    private bool CachedSystem(ulong address,out SystemEconomy? system)
    {
        system=null;
        if(!SystemCacheEnabled)return false;
        var hash=ExpectedHash(address);
        // A shard over this instance's own bound is refused by its parse (InvalidDataException), never answered from another instance's read.
        if(ShardFile(ShardKey(address)) is not var (length,written)||length>maxShardBytes)return false;
        lock(Systems)
        {
            if(!Systems.Nodes.TryGetValue(SystemKey(address),out var node)||node.Value.Hash!=hash||node.Value.Length!=length||node.Value.Written!=written)return false;
            if(node!=Systems.Order.First){Systems.Order.Remove(node);Systems.Order.AddFirst(node);}
            system=node.Value.System;return true;
        }
    }
    /// <summary>Keeps what <paramref name="shard"/> answered for <paramref name="address"/> (the shard's own object), most recently used first.</summary>
    private void RememberSystem(Shard shard,ulong address,SystemEconomy? system)
    {
        if(!SystemCacheEnabled)return;
        var bytes=system is null?1024:EstimateBytes(shard.JsonLengths.GetValueOrDefault(address));
        var budget=SystemCacheBytes;
        if(bytes>budget)return;
        var key=SystemKey(address);
        lock(Systems)
        {
            if(Systems.Nodes.TryGetValue(key,out var node))
            {
                if(ReferenceEquals(node.Value.System,system)&&node.Value.Length==shard.Length&&node.Value.Written==shard.Written&&node.Value.Hash==shard.Hash)
                {
                    if(node!=Systems.Order.First){Systems.Order.Remove(node);Systems.Order.AddFirst(node);}
                    return;
                }
                Systems.Order.Remove(node);Systems.Nodes.Remove(key);Systems.Bytes-=node.Value.Bytes;
            }
            Systems.Nodes[key]=Systems.Order.AddFirst(new SystemEntry(key,system,bytes,shard.Length,shard.Written,shard.Hash));Systems.Bytes+=bytes;
            TrimSystems(budget);
        }
    }
    /// <summary>A parse of a shard whose file differs from the one its cached systems came from drops them. Caller holds no cache lock.</summary>
    private void ForgetChangedSystems(Shard shard)
    {
        lock(Systems)
            foreach(var node in Systems.Nodes.Values.Where(node=>node.Value.Key.Root==Root&&node.Value.Key.BlackMarket==BlackMarketEverywhere&&node.Value.Key.Commodities==Commodities.Count
                &&ShardKey(node.Value.Key.Address)==shard.Key&&(node.Value.Length!=shard.Length||node.Value.Written!=shard.Written||node.Value.Hash!=shard.Hash)).ToList())
            {Systems.Order.Remove(node);Systems.Nodes.Remove(node.Value.Key);Systems.Bytes-=node.Value.Bytes;}
    }
    private static void TrimSystems(long budget)
    {
        while(Systems.Bytes>budget&&Systems.Order.Last is {} last){Systems.Order.RemoveLast();Systems.Nodes.Remove(last.Value.Key);Systems.Bytes-=last.Value.Bytes;}
    }
    /// <summary>
    /// The parsed shards the process keeps, across every instance over one pack directory. An instance (market view, starsystem catalog, POI, carrier orders, NPC carriers; one set
    /// per signed-in commander) remembers its shards weakly; only this pool holds them. It used to be each instance's own LRU, so the process could keep the sum of five budgets,
    /// each with two shards of up to 475 MB over it: MEASURED 2026-11-12, one docked-at-start board warm-up in a populated system (shard 2ca) left 1.1 GB of shards live after a full
    /// collection and peaked at 4.9 GB private bytes. The pool keeps the most recently used shards within <see cref="ProcessCacheBytes"/> and always the two newest, whatever their size,
    /// so alternating reads of two large shards (by any instances) never reparse either.
    /// </summary>
    private sealed class Pool
    {
        internal readonly LinkedList<Shard> Order=new();
        internal readonly Dictionary<Shard,LinkedListNode<Shard>> Nodes=new(ReferenceEqualityComparer.Instance);
        internal long Bytes,LastUse;
    }
    private static long poolClock;
    private static readonly Dictionary<string,Pool> Pools=new(StringComparer.Ordinal);
    private const int MaximumPools=16;
    /// <summary>Default <see cref="ProcessCacheBytes"/>: the old budget of one instance, now for all of them together.</summary>
    public const long DefaultProcessCacheBytes=640L<<20;
    private static long processCacheBytes=DefaultProcessCacheBytes;
    /// <summary>The retained estimate the process keeps of one pack's parsed shards, all instances together; the two newest shards are kept above it (see <see cref="Pool"/>).</summary>
    public static long ProcessCacheBytes
    {
        get=>Interlocked.Read(ref processCacheBytes);
        set{ArgumentOutOfRangeException.ThrowIfLessThan(value,1);Interlocked.Exchange(ref processCacheBytes,value);}
    }
    /// <summary>Shards and retained estimate the process keeps for this instance's pack directory (diagnostics and tests).</summary>
    public (int Shards,long Bytes) ProcessCache{get{lock(Pools)return (pool.Order.Count,pool.Bytes);}}
    private readonly Pool pool;
    private static Pool PoolFor(string root)
    {
        lock(Pools)
        {
            if(Pools.TryGetValue(root,out var known))return known;
            // Tools and tests open many pack directories: the least recently used pools let their shards go (an instance still holding one keeps using it, unlisted).
            foreach(var stale in Pools.OrderBy(entry=>entry.Value.LastUse).Take(Math.Max(0,Pools.Count-MaximumPools+1)).Select(entry=>entry.Key).ToList())Pools.Remove(stale);
            return Pools[root]=new();
        }
    }
    /// <summary>Marks <paramref name="shard"/> the most recently used of its pool and drops the least recently used ones over the budget (they stay reachable only while some caller
    /// still holds them, and are reparsed when asked for again).</summary>
    private void Hold(Shard shard)
    {
        lock(Pools)
        {
            pool.LastUse=++poolClock;
            if(pool.Nodes.TryGetValue(shard,out var node)){if(node!=pool.Order.First){pool.Order.Remove(node);pool.Order.AddFirst(node);}return;}
            pool.Nodes[shard]=pool.Order.AddFirst(shard);pool.Bytes+=shard.EstimatedBytes;
            var budget=ProcessCacheBytes;
            while(pool.Bytes>budget&&pool.Order.Count>MinimumCachedShards){var last=pool.Order.Last!;pool.Order.RemoveLast();pool.Nodes.Remove(last.Value);pool.Bytes-=last.Value.EstimatedBytes;}
        }
    }
    /// <summary>Parsed shards are immutable, so the instances over one pack (market view, starsystem catalog, POI, carrier orders) share them while any of them holds one.</summary>
    private static readonly Dictionary<(string Root,bool BlackMarket,int Key,long Length,long Written,string? Hash,int Commodities),WeakReference<Shard>> SharedShards=[];
    /// <summary>The largest landing pad of every system whose shard this process has parsed, per pack directory (the instances of one pack share it, as they share the parsed shards). A shard
    /// leaves the cache, the pad stays: one small entry per system, so a few MB at most for the whole galaxy.</summary>
    private static readonly Dictionary<string,System.Collections.Concurrent.ConcurrentDictionary<ulong,byte>> PadsByRoot=[];
    private const int MaximumPadRoots=16;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong,byte> knownPads;
    /// <summary>One shard parse at a time in the process: a parse streams the shard one system at a time, but its result is hundreds of MB for a populated shard.</summary>
    private static readonly object ParseGate=new();
    private const int MaximumSharedEntries=8192;
    private const int MinimumCachedShards=2;
    /// <summary>How long <see cref="SystemIfCheap"/> waits for the pack: long enough for another cached lookup, far too short for a parse.</summary>
    private const int CheapLockWaitMs=50;
    /// <summary>Measured on the largest shard: 216 MB of JSON parse to 475 MB retained (2.2x), rounded up.</summary>
    private static long EstimateBytes(long jsonBytes)=>jsonBytes*5/2+4096;
    /// <summary>A parse above this many bytes of JSON asks for a background collection: its buffers would otherwise wait for the next natural gen2.</summary>
    private const long CollectAfterJsonBytes=64L<<20;
    /// <summary>One shard this instance remembers: weakly, the process-wide <see cref="Pool"/> decides what stays parsed.</summary>
    private sealed class Cached(Shard shard)
    {
        internal readonly int Key=shard.Key;
        internal readonly long Bytes=shard.EstimatedBytes;
        internal readonly WeakReference<Shard> Target=new(shard);
    }
    private readonly Dictionary<int,LinkedListNode<Cached>> cache=new();
    private readonly LinkedList<Cached> order=new();
    // Shard residency, recency and the pin only. No stream, parse or wait on ParseGate under this lock.
    private readonly object gate=new();
    private readonly object factionGate=new();
    private readonly int capacity;
    private readonly long maxShardBytes;
    private readonly long cacheBytes;
    private long cachedBytes;
    private readonly Dictionary<string,uint> symbols;
    public string Root{get;}
    public long BuiltUnix{get;}
    public IReadOnlyDictionary<uint,EconomyPackCommodity> Commodities{get;}
    /// <summary>Shards this instance remembers that are still parsed (within its own count and byte bounds; the process-wide pool may have released others).</summary>
    public int CachedShards{get{lock(gate)return cache.Values.Count(node=>node.Value.Target.TryGetTarget(out _));}}
    /// <summary>The retained estimate of <see cref="CachedShards"/> (see <see cref="DefaultCacheBytes"/>).</summary>
    public long CachedBytes{get{lock(gate)return cache.Values.Where(node=>node.Value.Target.TryGetTarget(out _)).Sum(node=>node.Value.Bytes);}}
    public long ShardLoads{get;private set;}
    private readonly IReadOnlyDictionary<string,string>? shardHashes;
    private readonly string? factionIndexHash;
    /// <summary>sha256 of factions.json named by the manifest (lowercase hex), or null when the manifest names none.</summary>
    public string? FactionIndexSha256=>factionIndexHash;
    /// <summary>sha256 of digest/manifest.json named by the manifest ("dailyDigestSha256", lowercase hex), or null: the pack has no daily digest.</summary>
    public string? DailyDigestSha256{get;private init;}
    private FactionIndex? factionIndex;private InvalidDataException? factionIndexError;private bool factionIndexLoaded;
    private long nextFactionIndexAttempt=long.MinValue;
    /// <summary>Seconds before a transient faction-index read failure is retried (same backoff as a failed pack open).</summary>
    public const long FactionIndexRetrySeconds=30;
    /// <summary>Unix-seconds clock for the faction-index retry backoff (tests inject one).</summary>
    public Func<long> Clock{get;set;}=()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    /// <summary>Number of faction-index read attempts (diagnostics and tests: a cached content error causes no further reads).</summary>
    public int FactionIndexLoads{get;private set;}
    /// <summary>The last faction-index failure (null when none), for diagnostics.</summary>
    public string? FactionIndexProblem{get;private set;}
    private EconomyPack(string root,long built,IReadOnlyDictionary<uint,EconomyPackCommodity> commodities,int capacity,long maxShardBytes,IReadOnlyDictionary<string,string>? shardHashes,
        string? factionIndexHash=null,long cacheBytes=DefaultCacheBytes)
    {
        knownPads=PadsFor(root);pool=PoolFor(root);
        this.cacheBytes=cacheBytes;this.shardHashes=shardHashes;this.factionIndexHash=factionIndexHash;Root=root;BuiltUnix=built;Commodities=commodities;this.capacity=capacity;this.maxShardBytes=maxShardBytes;
        symbols=new(StringComparer.OrdinalIgnoreCase);
        foreach(var value in commodities.Values.OrderBy(value=>value.Id)){if(value.Symbol.Length>0)symbols.TryAdd(value.Symbol,value.Id);if(value.Name.Length>0)symbols.TryAdd(value.Name,value.Id);}
    }
    /// <summary>The shard holding <paramref name="systemAddress"/> (systemAddress &amp; 0xFFF).</summary>
    public static int ShardKey(ulong systemAddress)=>(int)(systemAddress&(ShardCount-1));
    public static string ShardFileName(ulong systemAddress)=>ShardKey(systemAddress).ToString("x3",CultureInfo.InvariantCulture)+".json.gz";

    /// <summary>
    /// LOCAL POLICY switch (default on): "0", "false" or "off" in this variable keeps the pack's own "Black Market" services only.
    /// See <see cref="BlackMarketEverywhere"/>.
    /// </summary>
    public const string BlackMarketVariable="EDO_BLACKMARKET_EVERYWHERE";
    /// <summary>Reads <see cref="BlackMarketVariable"/>: absent or any other value means on.</summary>
    public static bool BlackMarketEverywhereFromEnvironment()=>ParseBlackMarketEverywhere(Environment.GetEnvironmentVariable(BlackMarketVariable));
    public static bool ParseBlackMarketEverywhere(string? value)=>value?.Trim().ToLowerInvariant() is not("0" or "false" or "off");
    /// <summary>
    /// LOCAL POLICY (a black market is always there, expensive and mostly illegal): when true, every non-carrier market that has a
    /// commodity market (a "Market" service or commodity rows) also gets the "Black Market" service at parse time, so the
    /// starsystem services (blackmarket "ok"), marketdata service_blackmarket/blackMarket, market/list blackmarket=1 and black-market
    /// sales agree. The pack itself lists the service on only about 40% of such markets (Spansh data).
    /// </summary>
    public bool BlackMarketEverywhere{get;private init;}

    public static EconomyPack Open(string directory,int cacheShards=DefaultCacheShards,long maxShardBytes=DefaultMaxShardBytes,bool blackMarketEverywhere=true,long cacheBytes=DefaultCacheBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(cacheBytes,1);
        if(cacheShards is <1 or >ShardCount)throw new ArgumentOutOfRangeException(nameof(cacheShards));
        if(maxShardBytes is <1024 or >(2L<<30))throw new ArgumentOutOfRangeException(nameof(maxShardBytes));
        var root=Path.GetFullPath(directory);
        var built=0L;Dictionary<string,string>? hashes=null;string? factionHash=null,digestHash=null;
        using(var manifest=ParseFile(Path.Combine(root,"manifest.json"),1<<20))
        {
            var value=manifest.RootElement;
            if(value.ValueKind!=JsonValueKind.Object||Text(value,"format")!=Format)throw new InvalidDataException($"Economy pack manifest is not {Format}.");
            if(value.TryGetProperty("shards",out var shards)&&(!shards.TryGetInt32(out var count)||count!=ShardCount))throw new InvalidDataException("Economy pack shard count is unsupported.");
            built=OptionalLong(value,"builtUnix")??0;
            if(value.TryGetProperty("factionIndexSha256",out var factionSha)&&factionSha.ValueKind!=JsonValueKind.Null)
            {
                factionHash=factionSha.ValueKind==JsonValueKind.String?factionSha.GetString()!.ToLowerInvariant():"";
                if(factionHash.Length!=64||!factionHash.All(char.IsAsciiHexDigit))throw new InvalidDataException("Economy pack factionIndexSha256 is invalid.");
            }
            if(value.TryGetProperty("dailyDigestSha256",out var digestSha)&&digestSha.ValueKind!=JsonValueKind.Null)
            {
                digestHash=digestSha.ValueKind==JsonValueKind.String?digestSha.GetString()!.ToLowerInvariant():"";
                if(digestHash.Length!=64||!digestHash.All(char.IsAsciiHexDigit))throw new InvalidDataException("Economy pack dailyDigestSha256 is invalid.");
            }
            // Optional {"<shard>": "<sha256 hex of the .json.gz file>"}; keys may be "001" or "001.json.gz".
            if(value.TryGetProperty("shardSha256",out var map)&&map.ValueKind!=JsonValueKind.Null)
            {
                if(map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Economy pack shardSha256 is not an object.");
                hashes=new(StringComparer.OrdinalIgnoreCase);
                foreach(var item in map.EnumerateObject())
                {
                    var name=item.Name.EndsWith(".json.gz",StringComparison.OrdinalIgnoreCase)?item.Name[..^8]:item.Name;
                    var hex=item.Value.ValueKind==JsonValueKind.String?item.Value.GetString()!:"";
                    if(name.Length!=3||!int.TryParse(name,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var shard)||shard>=ShardCount
                        ||hex.Length!=64||!hex.All(char.IsAsciiHexDigit)||hashes.Count>=ShardCount)throw new InvalidDataException("Economy pack shardSha256 entry is invalid.");
                    hashes[name]=hex.ToLowerInvariant();
                }
            }
        }
        var commodities=new Dictionary<uint,EconomyPackCommodity>();
        using(var document=ParseFile(Path.Combine(root,"commodities.json"),64<<20))
        {
            var value=document.RootElement;
            if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Economy pack commodities.json is not an object.");
            foreach(var item in value.EnumerateObject())
            {
                if(!uint.TryParse(item.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0||item.Value.ValueKind!=JsonValueKind.Object||commodities.Count>=MaximumCommodities)
                    throw new InvalidDataException("Economy pack commodity entry is invalid.");
                var c=item.Value;
                commodities[id]=new(id,Text(c,"symbol"),Text(c,"name"),Text(c,"category"),OptionalLong(c,"buyMean"),OptionalLong(c,"sellMean"),
                    OptionalLong(c,"buyMin"),OptionalLong(c,"buyMax"),OptionalLong(c,"sellMin"),OptionalLong(c,"sellMax"),
                    c.TryGetProperty("rare",out var rare)&&(rare.ValueKind==JsonValueKind.True||rare.ValueKind==JsonValueKind.Number&&rare.TryGetInt32(out var r)&&r!=0));
            }
        }
        if(!Directory.Exists(Path.Combine(root,"shards")))throw new InvalidDataException("Economy pack has no shards directory.");
        return new(root,built,commodities,cacheShards,maxShardBytes,hashes,factionHash,cacheBytes){DailyDigestSha256=digestHash,BlackMarketEverywhere=blackMarketEverywhere};
    }

    /// <summary>Whether the manifest names factionIndexSha256, which makes the faction index mandatory.</summary>
    public bool FactionIndexRequired=>factionIndexHash is not null;

    /// <summary>
    /// Faction-index state now: <see cref="FactionIndexStatus.Ready"/> (loaded), <see cref="FactionIndexStatus.Absent"/> (none, or an
    /// optional index that failed: the per-system faction-id rule applies) or <see cref="FactionIndexStatus.Unavailable"/> (the manifest
    /// names the index and it cannot be used now: no pack faction ids may be produced, because fallback ids would differ).
    /// Loaded lazily. Content errors (hash mismatch, invalid JSON, bounds, any unexpected exception) are cached for the pack's
    /// lifetime and never re-read; transient I/O errors (sharing violation, access denied, a file not yet present while the manifest
    /// names it) are retried after <see cref="FactionIndexRetrySeconds"/>.
    /// </summary>
    public FactionIndexStatus FactionIndexState
    {
        get
        {
            lock(factionGate)
            {
                if(!factionIndexLoaded&&factionIndexError is null&&Clock()>=nextFactionIndexAttempt)LoadFactionIndex();
                if(factionIndexLoaded)return factionIndex is null?FactionIndexStatus.Absent:FactionIndexStatus.Ready;
                return FactionIndexRequired?FactionIndexStatus.Unavailable:FactionIndexStatus.Absent;
            }
        }
    }

    /// <summary>
    /// The galaxy-wide faction index (factions.json), or null when the per-system rule applies (no index, or an optional index that
    /// failed). Throws InvalidDataException while a required index is unavailable (see <see cref="FactionIndexState"/>): never a silent fallback.
    /// </summary>
    public FactionIndex? FactionIndex=>FactionIndexState switch
    {
        FactionIndexStatus.Ready=>factionIndex,
        FactionIndexStatus.Unavailable=>throw new InvalidDataException("The pack's faction index is unavailable: "+(factionIndexError?.Message??"transient read failure, retried after a backoff.")),
        _=>null
    };

    private void LoadFactionIndex()
    {
        var path=Path.Combine(Root,FactionIndex.FileName);
        FactionIndexLoads++;
        try
        {
            if(!FactionIndexRequired&&!File.Exists(path)){factionIndex=null;factionIndexLoaded=true;return;}
            factionIndex=FactionIndex.Load(path,factionIndexHash);factionIndexLoaded=true;
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException)
        {
            // Transient: retried after the backoff. An optional index meanwhile leaves the per-system rule in force.
            nextFactionIndexAttempt=Clock()+FactionIndexRetrySeconds;FactionIndexProblem=error.Message;
            if(!FactionIndexRequired&&error is FileNotFoundException or DirectoryNotFoundException){factionIndex=null;factionIndexLoaded=true;}
        }
        catch(Exception error)
        {
            // Content (or unexpected) failure: cached, never re-read. An optional index falls back to the per-system rule.
            factionIndex=null;FactionIndexProblem=error.Message;
            if(FactionIndexRequired)factionIndexError=error as InvalidDataException??new InvalidDataException("Faction index could not be loaded.",error);
            else factionIndexLoaded=true;
        }
    }

    /// <summary>System economy for the address, or null when the pack has no market data for it.</summary>
    /// <remarks>Every public system reader (this, <see cref="PeekSystem"/>, <see cref="SystemIfCheap"/>, <see cref="FindCachedMarket"/>, <see cref="ScanSystems"/>)
    /// hands out the surface cut's view (<see cref="SurfaceCut.Applied"/>, EDO_SURFACE_KEEP; off = the parsed object itself). The caches keep the parsed systems.</remarks>
    public SystemEconomy? GetSystem(ulong systemAddress)=>SurfaceCut.Applied(GetSystemCore(systemAddress,pin:true));
    /// <summary>The parsed system without the surface cut: for state that is SEEDED and persisted (the BGS seed and baseline, the faction-war world), so
    /// switching the cut off restores everything; the cut applies on the outward reads of that state. Every other reader uses <see cref="GetSystem"/>.</summary>
    public SystemEconomy? GetRawSystem(ulong systemAddress)=>GetSystemCore(systemAddress,pin:true);
    /// <summary>
    /// <paramref name="pin"/>: this read is the instance's real read (its shard becomes <see cref="newest"/>). Cheap display-name lookups (<see cref="SystemIfCheap"/>) refresh
    /// recency but never take the pin: a name pass over many systems must not unpin the commander's large current shard and let the collector take it.
    /// </summary>
    private SystemEconomy? GetSystemCore(ulong systemAddress,bool pin)
    {
        var key=ShardKey(systemAddress);
        if(!Monitor.TryEnter(gate,pin?0:CheapLockWaitMs))
        {
            if(CachedSystem(systemAddress,out var known)||!pin)return known;
            Monitor.Enter(gate);
        }
        try
        {
            // A resident shard first (its recency and the pin as before), then the systems read before, then a parse.
            if(Live(key,pin) is {} shard)return ReadSystem(shard,systemAddress,remember:pin);
            if(CachedSystem(systemAddress,out var known))return known;
        }
        finally{Monitor.Exit(gate);}

        // A board preload can take seconds per shard. Only cold readers share that wait.
        // SystemIfCheap may load a small shard but never joins the process-wide parse queue.
        var path=Path.Combine(Root,"shards",ShardFileName(systemAddress));
        if(pin)
        {
            if(!File.Exists(path))return null;
        }
        else
        {
            var file=new FileInfo(path);
            if(!file.Exists||file.Length>CheapShardFileBytes||!Monitor.TryEnter(ParseGate))return null;
        }
        try
        {
            var shard=LoadShard(path,key);
            lock(gate)
            {
                // Concurrent cold requests share the same immutable parse through SharedShards.
                // Publish and charge a resident shard exactly once, even for different rows in it.
                if(Live(key,pin) is {} published)return ReadSystem(published,systemAddress,remember:true);
                ShardLoads++;
                lock(shardFiles)shardFiles[key]=(shard.Length,shard.Written);
                Hold(shard);if(pin)newest=shard;
                cache[key]=order.AddFirst(new Cached(shard));cachedBytes+=shard.EstimatedBytes;
                while(cache.Count>capacity||cachedBytes>cacheBytes&&cache.Count>MinimumCachedShards)Forget(Victim());
                return ReadSystem(shard,systemAddress,remember:true);
            }
        }
        finally{if(!pin)Monitor.Exit(ParseGate);}
    }
    private SystemEconomy? ReadSystem(Shard shard,ulong address,bool remember)
    {
        var system=shard.Systems.TryGetValue(address,out var found)?found:null;
        if(remember)RememberSystem(shard,address,system);
        return system;
    }
    /// <summary>The remembered shard of <paramref name="key"/> while it is still parsed, made the most recently used here and in the pool; a released one is forgotten. It becomes
    /// <see cref="newest"/> only when <paramref name="pin"/>. Caller holds the gate.</summary>
    private Shard? Live(int key,bool pin)
    {
        if(!cache.TryGetValue(key,out var node))return null;
        if(!node.Value.Target.TryGetTarget(out var shard)){Forget(node);return null;}
        if(node!=order.First){order.Remove(node);order.AddFirst(node);}
        Hold(shard);if(pin)newest=shard;
        return shard;
    }
    /// <summary>The least recently used remembered shard other than the pinned <see cref="newest"/>: unpinned cheap reads move ahead of the pin, and evicting it here would
    /// unpin it all the same. Caller holds the gate and has more than one shard remembered.</summary>
    private LinkedListNode<Cached> Victim()
    {
        var last=order.Last!;
        return newest is {} kept&&last.Value.Key==kept.Key&&last.Previous is {} previous?previous:last;
    }
    /// <summary>A remembered shard that is still parsed, without touching any recency (peeks). Caller holds the gate.</summary>
    private Shard? Peek(int key)=>cache.TryGetValue(key,out var node)&&node.Value.Target.TryGetTarget(out var shard)?shard:null;
    private void Forget(LinkedListNode<Cached> node){order.Remove(node);cache.Remove(node.Value.Key);cachedBytes-=node.Value.Bytes;if(newest is {} kept&&kept.Key==node.Value.Key)newest=null;}
    /// <summary>The shard this instance used last, held strongly: the pool may let it go after a burst of other reads (a board warm-up reads six populated shards), and the
    /// next read of the commander's own system (RPC18 markers on the replication path, a market list) must not pay a multi-second reparse for it. Most instances' newest is
    /// the same shard object (the current system's), so this costs about one shard.</summary>
    private Shard? newest;
    public EconomyMarket? GetMarket(ulong systemAddress,ulong marketId)=>GetSystem(systemAddress)?.Market(marketId);

    /// <summary>The largest landing pad of the system's own stations (fleet carriers do not count), read from memory only: 3 large, 2 medium, 1 small, 0 no station; null when its shard has not
    /// been parsed in this process, or its stations list no pads. Never reads a shard and never waits for a parse (a list of systems must not load the galaxy).</summary>
    public int? KnownLargestPad(ulong systemAddress)=>knownPads.TryGetValue(systemAddress,out var pad)?pad:null;
    private static System.Collections.Concurrent.ConcurrentDictionary<ulong,byte> PadsFor(string root)
    {
        lock(PadsByRoot)
        {
            if(PadsByRoot.TryGetValue(root,out var known))return known;
            if(PadsByRoot.Count>=MaximumPadRoots)PadsByRoot.Clear();   // tools and tests open many packs; an instance keeps its own map
            return PadsByRoot[root]=new();
        }
    }
    private static byte? LargestPad(SystemEconomy system)
    {
        var stations=system.Markets.Where(market=>!market.IsFleetCarrier).ToArray();
        if(stations.Length==0)return 0;
        var largest=stations.Max(market=>market.Pads.Large>0?3:market.Pads.Medium>0?2:market.Pads.Small>0?1:0);
        return largest==0?null:(byte)largest;
    }

    /// <summary>
    /// False when a null <see cref="GetSystem"/> cannot be trusted as "the pack has no market data for this system": the manifest's
    /// shardSha256 map lists the address's shard but the shard file is missing (a damaged pack). A pack without that map only
    /// writes shards that hold systems, so a missing file there is a genuine absence. <see cref="GetSystem"/> itself is unchanged.
    /// </summary>
    public bool AbsenceIsAuthoritative(ulong systemAddress)
    {
        if(shardHashes is null)return true;
        var name=((int)(systemAddress&(ShardCount-1))).ToString("x3",CultureInfo.InvariantCulture);
        return !shardHashes.ContainsKey(name)||File.Exists(Path.Combine(Root,"shards",ShardFileName(systemAddress)));
    }
    /// <summary>A system from an already loaded shard only, or null: never reads or decompresses a shard (a chat command listing many systems must not stall the data authority).</summary>
    public SystemEconomy? PeekSystem(ulong systemAddress)=>SurfaceCut.Applied(PeekSystemCore(systemAddress));
    private SystemEconomy? PeekSystemCore(ulong systemAddress)
    {
        // A system read before is the same object a loaded shard would give (see SystemCache), so it answers first and never waits for a parse.
        if(CachedSystem(systemAddress,out var known))return known;
        lock(gate)return Peek(ShardKey(systemAddress)) is {} shard&&shard.Systems.TryGetValue(systemAddress,out var system)?system:null;
    }
    /// <summary>
    /// Whether <see cref="GetSystem"/> of <paramref name="systemAddress"/> would answer without a shard parse: the system was read before (the read-system
    /// cache) or its shard is loaded. Never waits: while this instance is busy (a parse under way) the answer is false, so a caller that skips cold reads
    /// never queues behind one (the mission board's read budget, NativeBoardBudget).
    /// </summary>
    public bool InMemory(ulong systemAddress)
    {
        if(CachedSystem(systemAddress,out _))return true;
        if(!Monitor.TryEnter(gate))return false;
        try{return Peek(ShardKey(systemAddress)) is not null;}
        finally{Monitor.Exit(gate);}
    }
    /// <summary>
    /// A system without the cost of a large shard: from an already loaded shard, or by loading its shard when the file is small (<see cref="CheapShardFileBytes"/>); null otherwise.
    /// For display names and other per-row reads: a large shard costs seconds and hundreds of MB, and is never loaded on their behalf. It runs inside store transactions, so it
    /// never queues behind a parse: while this pack or the process-wide parse is busy the answer is null.
    /// </summary>
    public SystemEconomy? SystemIfCheap(ulong systemAddress)=>SurfaceCut.Applied(GetSystemCore(systemAddress,pin:false));
    /// <summary>Market lookup by id across already cached shards only (market/list carries no system address).</summary>
    public (SystemEconomy System,EconomyMarket Market)? FindCachedMarket(ulong marketId)
    {
        lock(gate)
            foreach(var cached in order)
                if(cached.Target.TryGetTarget(out var shard))
                    foreach(var system in shard.Systems.Values)
                        if(system.Market(marketId) is not null)
                            return SurfaceCut.Applied(system) is {} view&&view.Market(marketId) is {} market?(view,market):null;
        return null;
    }

    private Shard LoadShard(string path,int key)
    {
        var info=new FileInfo(path);
        if(info.Length>maxShardBytes)throw new InvalidDataException("Economy shard exceeds its compressed bound.");
        var name=key.ToString("x3",CultureInfo.InvariantCulture);
        string? expected=null;
        if(shardHashes is not null&&!shardHashes.TryGetValue(name,out expected))throw new InvalidDataException("Economy shard is not listed in the manifest shardSha256 map.");
        var shared=(Root,BlackMarketEverywhere,key,info.Length,info.LastWriteTimeUtc.Ticks,expected,Commodities.Count);
        Shard shard;long jsonBytes;var watch=System.Diagnostics.Stopwatch.StartNew();
        lock(ParseGate)
        {
            if(SharedShards.TryGetValue(shared,out var weak)&&weak.TryGetTarget(out var known))return known;
            BeforeShardParse?.Invoke(key);
            watch.Restart();Interlocked.Increment(ref processShardParses);
            var (systems,lengths,length)=ParseShard(path,key,expected);
            shard=new(key,systems,EstimateBytes(length),lengths,info.Length,info.LastWriteTimeUtc.Ticks,expected);jsonBytes=length;
            foreach(var (address,system) in systems)if(LargestPad(system) is {} pad)knownPads[address]=pad;
            if(SharedShards.Count>=MaximumSharedEntries)
                foreach(var dead in SharedShards.Where(entry=>!entry.Value.TryGetTarget(out _)).Select(entry=>entry.Key).ToList())SharedShards.Remove(dead);
            SharedShards[shared]=new(shard);
        }
        ForgetChangedSystems(shard);
        if(jsonBytes>=CollectAfterJsonBytes)GC.Collect(2,GCCollectionMode.Forced,blocking:false);
        // A parse is the pack's one large memory event (a populated shard parses to hundreds of MB): the log shows which ones a request paid for.
        var (held,heldBytes)=ProcessCache;
        OfflineDiagnostics.Current?.Write("debug","economy","shard.parsed","Economy pack shard parsed.",new Dictionary<string,string?>{
            ["shard"]=name,["jsonBytes"]=jsonBytes.ToString(CultureInfo.InvariantCulture),["systems"]=shard.Systems.Count.ToString(CultureInfo.InvariantCulture),
            ["milliseconds"]=watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture),["processShards"]=held.ToString(CultureInfo.InvariantCulture),
            ["processBytes"]=heldBytes.ToString(CultureInfo.InvariantCulture)});
        return shard;
    }
    /// <summary>
    /// Calls <paramref name="visit"/> with every system of every shard, parsed by the very code <see cref="GetSystem"/> uses (<see cref="ParseSystem"/>), one system at a time: a shard is read as a stream
    /// and its systems are parsed and dropped one by one, so the largest shard (216 MB of JSON, 475 MB parsed) costs a buffer of its largest system and a few MB of objects, and the LRU, the shared
    /// shards and the commander's hot shard are not touched. For the route index (docs/ECONOMY-ROUTES.md). A shard that fails the manifest hash or is malformed is skipped and reported through
    /// <paramref name="problem"/>; the pause runs between shards. Cancellation stops between systems.
    /// </summary>
    public void ScanSystems(Action<SystemEconomy> visit,CancellationToken cancel=default,TimeSpan pause=default,Action<string,Exception>? problem=null)
        =>ScanSystems(visit,cancel,pause,problem,raw:false);
    /// <param name="raw">True: the parsed systems without the surface cut (seeded, persisted state; <see cref="GetRawSystem"/>).</param>
    public void ScanSystems(Action<SystemEconomy> visit,CancellationToken cancel,TimeSpan pause,Action<string,Exception>? problem,bool raw)
    {
        ArgumentNullException.ThrowIfNull(visit);
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var path in Directory.EnumerateFiles(Path.Combine(Root,"shards"),"*.json.gz").Order(StringComparer.Ordinal))
        {
            cancel.ThrowIfCancellationRequested();
            var name=Path.GetFileName(path)[..^8];
            seen.Add(name);
            if(name.Length!=3||!int.TryParse(name,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var key)||key<0||key>=ShardCount)continue;
            string? expected=null;
            if(shardHashes is not null&&!shardHashes.TryGetValue(name,out expected)){problem?.Invoke(name,new InvalidDataException("Economy shard is not listed in the manifest shardSha256 map."));continue;}
            try{ScanShard(path,key,expected,(system,_)=>visit(raw?system:SurfaceCut.Applied(system)!),cancel);}
            catch(Exception error)when(error is InvalidDataException or IOException or JsonException){problem?.Invoke(name,error);}
            if(pause>TimeSpan.Zero&&cancel.WaitHandle.WaitOne(pause))cancel.ThrowIfCancellationRequested();
        }
        // A shard the manifest promises but the directory lacks is a hole in the pack, not an absence.
        if(shardHashes is not null)foreach(var name in shardHashes.Keys.Where(name=>!seen.Contains(name)))problem?.Invoke(name,new InvalidDataException("Economy shard listed in the manifest is missing."));
    }
    /// <summary>
    /// The listed systems only, streamed like <see cref="ScanSystems(Action{SystemEconomy},CancellationToken,TimeSpan,Action{string,Exception})"/> but over the shards that hold them
    /// (in shard order, the pause between shards): the LRU, the shared shards, the commander's hot shard and the parse gate are not touched, so a background reader never makes
    /// a request wait for a parse. A system the pack lacks is not visited; a shard that fails its manifest hash or is malformed is skipped and reported through <paramref name="problem"/>.
    /// For the TEST-only background simulation (NativeBgsBackground).
    /// </summary>
    public void ScanSystems(IReadOnlyCollection<ulong> addresses,Action<SystemEconomy> visit,CancellationToken cancel=default,TimeSpan pause=default,Action<string,Exception>? problem=null)
        =>ScanSystems(addresses,visit,cancel,pause,problem,raw:false);
    /// <param name="raw">True: the parsed systems without the surface cut (seeded, persisted state; <see cref="GetRawSystem"/>).</param>
    public void ScanSystems(IReadOnlyCollection<ulong> addresses,Action<SystemEconomy> visit,CancellationToken cancel,TimeSpan pause,Action<string,Exception>? problem,bool raw)
    {
        ArgumentNullException.ThrowIfNull(addresses);ArgumentNullException.ThrowIfNull(visit);
        var wanted=addresses.ToHashSet();
        foreach(var group in wanted.GroupBy(address=>(int)(address&(ShardCount-1))).OrderBy(group=>group.Key))
        {
            cancel.ThrowIfCancellationRequested();
            var name=group.Key.ToString("x3",CultureInfo.InvariantCulture);
            var path=Path.Combine(Root,"shards",name+".json.gz");
            if(!File.Exists(path))continue;
            string? expected=null;
            if(shardHashes is not null&&!shardHashes.TryGetValue(name,out expected)){problem?.Invoke(name,new InvalidDataException("Economy shard is not listed in the manifest shardSha256 map."));continue;}
            try{ScanShard(path,group.Key,expected,(system,_)=>{if(wanted.Contains(system.Address))visit(raw?system:SurfaceCut.Applied(system)!);},cancel);}
            catch(Exception error)when(error is InvalidDataException or IOException or JsonException){problem?.Invoke(name,error);}
            if(pause>TimeSpan.Zero&&cancel.WaitHandle.WaitOne(pause))cancel.ThrowIfCancellationRequested();
        }
    }
    /// <summary>Streams one shard: its systems are parsed and handed to <paramref name="visit"/> one at a time, so the buffer holds the largest system, never the whole shard. Returns the
    /// decompressed size; over <paramref name="maximumJsonBytes"/> the shard is refused (<see cref="InvalidDataException"/>). A scan (<paramref name="forCache"/> false, the route index) records
    /// each system's largest pad as it goes; a cache load records nothing itself (the caller publishes the pads of a shard that parsed completely) and, like the whole-document parse it
    /// replaced, refuses anything but whitespace after the shard object.</summary>
    private long ScanShard(string path,int key,string? expected,Action<SystemEconomy,int> visit,CancellationToken cancel,long maximumJsonBytes=long.MaxValue,bool forCache=false)
    {
        var compressed=File.ReadAllBytes(path);
        if(compressed.LongLength>maxShardBytes)throw new InvalidDataException("Economy shard exceeds its compressed bound.");
        if(expected is not null&&Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(compressed))!=expected)throw new InvalidDataException("Economy shard sha256 does not match the manifest.");
        using var gzip=new GZipStream(new MemoryStream(compressed,false),CompressionMode.Decompress);
        var buffer=new byte[1<<20];
        var count=0;var start=0;var final=false;long total=0;
        var state=new JsonReaderState(new JsonReaderOptions{MaxDepth=32});
        void Refill()
        {
            if(start>0){Buffer.BlockCopy(buffer,start,buffer,0,count-start);count-=start;start=0;}
            if(count==buffer.Length)
            {
                if(buffer.LongLength*2>maxShardBytes)throw new InvalidDataException("Economy shard system exceeds its bound.");
                Array.Resize(ref buffer,buffer.Length*2);
            }
            while(count<buffer.Length)
            {
                var read=gzip.Read(buffer,count,buffer.Length-count);
                if(read==0){final=true;break;}
                count+=read;total+=read;
                if(total>maximumJsonBytes)throw new InvalidDataException("Economy shard exceeds its decompressed bound.");
            }
        }
        Refill();
        var open=false;
        for(;;)
        {
            cancel.ThrowIfCancellationRequested();
            ulong address=0;int valueStart=0,valueLength=0,consumed=0;var have=false;var end=false;JsonReaderState next=default;
            // One iteration consumes one token group from the buffer; the ref struct reader cannot live across a refill.
            {
                var reader=new Utf8JsonReader(buffer.AsSpan(start,count-start),final,state);
                if(!open)
                {
                    if(reader.Read())
                    {
                        if(reader.TokenType!=JsonTokenType.StartObject)throw new InvalidDataException("Economy shard is not an object.");
                        open=true;consumed=(int)reader.BytesConsumed;next=reader.CurrentState;have=true;
                    }
                }
                else if(reader.Read())
                {
                    if(reader.TokenType==JsonTokenType.EndObject){end=true;consumed=(int)reader.BytesConsumed;}
                    else if(reader.TokenType!=JsonTokenType.PropertyName)throw new InvalidDataException("Economy shard system key is invalid.");
                    else
                    {
                        if(!ulong.TryParse(reader.ValueSpan,NumberStyles.None,CultureInfo.InvariantCulture,out address)||(int)(address&(ShardCount-1))!=key)throw new InvalidDataException("Economy shard system key is invalid.");
                        if(reader.Read()&&reader.TokenType==JsonTokenType.StartObject)
                        {
                            var from=(int)reader.TokenStartIndex;
                            if(reader.TrySkip())
                            {
                                valueStart=start+from;valueLength=(int)reader.BytesConsumed-from;consumed=(int)reader.BytesConsumed;next=reader.CurrentState;have=true;
                            }
                        }
                        else if(reader.TokenType!=JsonTokenType.PropertyName&&reader.TokenType!=JsonTokenType.None)throw new InvalidDataException("Economy shard system is not an object.");
                    }
                }
            }
            if(end)
            {
                if(!forCache)return total;
                start+=consumed;
                for(;;)
                {
                    foreach(var b in buffer.AsSpan(start,count-start))
                        if(b is not((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))throw new InvalidDataException("Economy shard has content after its object.");
                    start=count;
                    if(final)return total;
                    Refill();
                }
            }
            if(!have)
            {
                if(final)throw new InvalidDataException("Economy shard JSON is truncated.");
                Refill();continue;
            }
            if(valueLength>0)
            {
                try
                {
                    using var document=JsonDocument.Parse(buffer.AsMemory(valueStart,valueLength),new JsonDocumentOptions{MaxDepth=32});
                    var system=ParseSystem(address,document.RootElement);
                    if(!forCache&&LargestPad(system) is {} pad)knownPads[address]=pad;
                    visit(system,valueLength);
                }
                catch(JsonException error){throw new InvalidDataException("Economy shard JSON is malformed.",error);}
                catch(InvalidOperationException error){throw new InvalidDataException("Economy shard has a mistyped member.",error);}
                catch(FormatException error){throw new InvalidDataException("Economy shard has a malformed number.",error);}
            }
            start+=consumed;state=next;
            if(count-start<256&&!final)Refill();
        }
    }
    /// <summary>
    /// A whole shard for the cache, streamed by <see cref="ScanShard"/> (the route index reader, the same <see cref="ParseSystem"/>). It used to decompress the shard into one buffer and
    /// parse one JsonDocument over all of it: for the largest shard 227 MB of JSON plus the token table of that document on top of the parsed result, for every parse. MEASURED 2026-11-12 (a docked-at-start
    /// board warm-up over six populated shards of 76 to 227 MB of JSON): 4.9 GB peak private bytes and 10.5 GB allocated before, 1.6 GB and 4.8 GB streamed.
    /// </summary>
    private (IReadOnlyDictionary<ulong,SystemEconomy> Systems,IReadOnlyDictionary<ulong,int> JsonLengths,long JsonBytes) ParseShard(string path,int key,string? expected)
    {
        var systems=new Dictionary<ulong,SystemEconomy>();var lengths=new Dictionary<ulong,int>();
        try
        {
            var json=ScanShard(path,key,expected,(system,length)=>{systems[system.Address]=system;lengths[system.Address]=length;},CancellationToken.None,maxShardBytes,forCache:true);
            return (systems,lengths,json);
        }
        catch(JsonException error){throw new InvalidDataException("Economy shard JSON is malformed.",error);}
    }
    private SystemEconomy ParseSystem(ulong address,JsonElement value)
    {
        var factions=new List<EconomyFaction>();
        if(value.TryGetProperty("factions",out var list)&&list.ValueKind==JsonValueKind.Array)
            foreach(var f in list.EnumerateArray())if(f.ValueKind==JsonValueKind.Object)factions.Add(new(Text(f,"name"),Text(f,"state"),Strings(f,"activeStates"))
                {Allegiance=Text(f,"allegiance"),Government=Text(f,"government"),Influence=OptionalDouble(f,"influence"),
                 PendingStates=Strings(f,"pendingStates"),RecoveringStates=Strings(f,"recoveringStates")});
        EconomyFaction? controlling=null;
        if(value.TryGetProperty("controllingFaction",out var cf)&&cf.ValueKind==JsonValueKind.Object)
        {
            var name=Text(cf,"name");
            var member=factions.FirstOrDefault(f=>f.Name==name);
            controlling=new(name,Text(cf,"state"),member?.ActiveStates??[])
            {
                Allegiance=Text(cf,"allegiance") is {Length:>0} a?a:member?.Allegiance??"",
                Government=Text(cf,"government") is {Length:>0} g?g:member?.Government??"",Influence=member?.Influence,
                PendingStates=member?.PendingStates??[],RecoveringStates=member?.RecoveringStates??[]
            };
        }
        if(!value.TryGetProperty("markets",out var markets)||markets.ValueKind!=JsonValueKind.Array||markets.GetArrayLength()>MaximumMarketsPerSystem)
            throw new InvalidDataException("Economy shard system has no market array.");
        var parsed=new List<EconomyMarket>();
        foreach(var m in markets.EnumerateArray())parsed.Add(ParseMarket(m));
        (double,double,double)? coords=null;
        if(value.TryGetProperty("coords",out var c)&&c.ValueKind==JsonValueKind.Array&&c.GetArrayLength()==3&&c.EnumerateArray().All(x=>x.ValueKind==JsonValueKind.Number))
        {
            var (x,y,z)=(c[0].GetDouble(),c[1].GetDouble(),c[2].GetDouble());
            if(double.IsFinite(x)&&double.IsFinite(y)&&double.IsFinite(z))coords=(x,y,z);
        }
        var system=new SystemEconomy(address,Text(value,"name"),factions,controlling,parsed);
        return system with
        {
            Markets=parsed.Select(market=>market with{SnapshotStates=MarketModel.ActiveStates(market,system)}).ToArray(),
            Coords=coords,Allegiance=Text(value,"allegiance"),Government=Text(value,"government"),PrimaryEconomy=Text(value,"primaryEconomy"),
            SecondaryEconomy=Text(value,"secondaryEconomy"),Security=Text(value,"security"),
            Population=OptionalLong(value,"population") is long population&&population>=0?population:null,Date=Text(value,"date"),
            ControllingPower=Text(value,"controllingPower"),PowerState=Text(value,"powerState"),Powers=Strings(value,"powers"),
        };
    }
    private EconomyMarket ParseMarket(JsonElement m)
    {
        if(m.ValueKind!=JsonValueKind.Object||!m.TryGetProperty("marketId",out var idValue)||idValue.ValueKind!=JsonValueKind.Number||!idValue.TryGetUInt64(out var marketId)||marketId==0)
            throw new InvalidDataException("Economy market id is invalid.");
        var rows=new List<EconomyMarketRow>();
        if(m.TryGetProperty("commodities",out var commodities)&&commodities.ValueKind!=JsonValueKind.Null)
        {
            if(commodities.ValueKind!=JsonValueKind.Array||commodities.GetArrayLength()>MaximumMarketRows)throw new InvalidDataException("Economy market commodities are invalid.");
            foreach(var row in commodities.EnumerateArray())
            {
                if(row.ValueKind!=JsonValueKind.Array||row.GetArrayLength()!=5||row[0].ValueKind!=JsonValueKind.Number||!row[0].TryGetUInt32(out var id)||id==0)
                    throw new InvalidDataException("Economy market row is invalid.");
                rows.Add(new(id,Count(row[1]),Count(row[2]),Count(row[3]),Count(row[4])));
            }
        }
        var prohibited=new List<uint>();
        if(m.TryGetProperty("prohibited",out var list)&&list.ValueKind==JsonValueKind.Array)
            foreach(var p in list.EnumerateArray())
            {
                // The builder keeps integer ids and passes through bare strings; resolve strings by symbol/name, ignore unknown ones.
                if(p.ValueKind==JsonValueKind.Number&&p.TryGetUInt32(out var id))prohibited.Add(id);
                else if(p.ValueKind==JsonValueKind.String&&symbols.TryGetValue(p.GetString()!,out var resolved))prohibited.Add(resolved);
                else if(p.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Economy prohibited entry is invalid.");
            }
        var economies=new Dictionary<string,double>(StringComparer.Ordinal);
        if(m.TryGetProperty("economies",out var e)&&e.ValueKind==JsonValueKind.Object)
            foreach(var item in e.EnumerateObject())if(item.Value.ValueKind==JsonValueKind.Number)economies[item.Name]=item.Value.GetDouble();
        var faction="";
        if(m.TryGetProperty("controllingFaction",out var cf))faction=cf.ValueKind switch{JsonValueKind.String=>cf.GetString()!,JsonValueKind.Object=>Text(cf,"name"),_=>""};
        var distance=m.TryGetProperty("distance",out var d)&&d.ValueKind==JsonValueKind.Number?d.GetDouble():0;
        var market=new EconomyMarket(marketId,Text(m,"name"),Text(m,"type"),double.IsFinite(distance)?distance:0,Strings(m,"services"),economies,faction,Text(m,"controllingFactionState"),
            rows.OrderBy(row=>row.CommodityId).ToArray(),prohibited.Distinct().Order().ToArray()){PrimaryEconomy=Text(m,"primaryEconomy"),Government=Text(m,"government"),Pads=(Pad(m,0),Pad(m,1),Pad(m,2)),
            Shipyard=Ids(m,"shipyard"),Outfitting=Ids(m,"outfitting")};
        if(market.HasBlackMarket)return market with{CatalogBlackMarket=true};
        return BlackMarketEverywhere?WithBlackMarket(market):market;
    }
    /// <summary><see cref="BlackMarketEverywhere"/> for one market: adds "Black Market" to a non-carrier commodity market that lacks it.</summary>
    public static EconomyMarket WithBlackMarket(EconomyMarket market)
    {
        ArgumentNullException.ThrowIfNull(market);
        if(market.HasBlackMarket||market.IsFleetCarrier||!market.HasService("Market")&&market.Commodities.Count==0)return market;
        return market with{Services=[..market.Services,"Black Market"]};
    }
    /// <summary>Optional bounded array of nonzero UInt32 catalogue ids; absent/null → empty, anything else malformed.</summary>
    private static uint[] Ids(JsonElement m,string name)
    {
        if(!m.TryGetProperty(name,out var list)||list.ValueKind==JsonValueKind.Null)return [];
        if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>MaximumOffers)throw new InvalidDataException($"Economy market {name} list is invalid.");
        var ids=new uint[list.GetArrayLength()];var index=0;
        foreach(var item in list.EnumerateArray())
            ids[index++]=item.ValueKind==JsonValueKind.Number&&item.TryGetUInt32(out var id)&&id!=0?id:throw new InvalidDataException($"Economy market {name} id is invalid.");
        return ids.Distinct().Order().ToArray();
    }
    private static int Pad(JsonElement m,int index)=>m.TryGetProperty("pads",out var pads)&&pads.ValueKind==JsonValueKind.Array&&pads.GetArrayLength()>index
        &&pads[index].ValueKind==JsonValueKind.Number&&pads[index].TryGetInt32(out var n)&&n is >=0 and <=1000?n:0;
    private static long Count(JsonElement value)=>value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var x)&&x>=0&&x<=1_000_000_000_000?x
        :throw new InvalidDataException("Economy market row value is invalid.");
    private static JsonDocument ParseFile(string path,long limit)
    {
        if(!File.Exists(path))throw new InvalidDataException($"Economy pack file is missing: {Path.GetFileName(path)}.");
        if(new FileInfo(path).Length>limit)throw new InvalidDataException($"Economy pack file exceeds its bound: {Path.GetFileName(path)}.");
        try{return JsonDocument.Parse(File.ReadAllBytes(path),new JsonDocumentOptions{MaxDepth=32});}
        catch(JsonException error){throw new InvalidDataException($"Economy pack file is malformed: {Path.GetFileName(path)}.",error);}
    }
    internal static string Text(JsonElement value,string name)=>value.TryGetProperty(name,out var x)&&x.ValueKind==JsonValueKind.String?x.GetString()!:"";
    private static long? OptionalLong(JsonElement value,string name)=>value.TryGetProperty(name,out var x)&&x.ValueKind==JsonValueKind.Number&&x.TryGetInt64(out var n)?n:null;
    private static double? OptionalDouble(JsonElement value,string name)=>value.TryGetProperty(name,out var x)&&x.ValueKind==JsonValueKind.Number&&x.GetDouble() is var d&&double.IsFinite(d)?d:null;
    private static IReadOnlyList<string> Strings(JsonElement value,string name)=>value.TryGetProperty(name,out var x)&&x.ValueKind==JsonValueKind.Array
        ?x.EnumerateArray().Where(item=>item.ValueKind==JsonValueKind.String).Select(item=>item.GetString()!).ToArray():[];
}
