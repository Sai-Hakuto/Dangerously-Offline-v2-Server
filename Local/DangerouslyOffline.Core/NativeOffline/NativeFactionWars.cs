using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;
using DangerouslyOffline.Core.Economy.FactionWars;

namespace DangerouslyOffline.Core;

/// <summary>
/// Faction wars on a server (EDO_FACTION_WARS 1 or 2, TEST only; docs/faction-wars/SPEC-2026-11-20.md 10.1, 10.2): the host side of
/// <see cref="FactionWarPolicy"/> for <see cref="NativeBgsServices"/>.
/// <list type="bullet">
/// <item>World inputs (P2): built once on a background thread from the pack systems of the region (the EDO_BGS_BACKGROUND anchors, each with its radius
/// plus the intervention range): the wealth index (population, turnover, assets with ranks), traits and homes (pack factions, then the faction index),
/// served security, the on-foot settlements, military markets and the region's pack snapshot. A system seeded later outside the region is added from
/// the baseline the seed already read (<see cref="Include"/>). Nothing here reads a pack shard inside a transaction.</item>
/// <item>Transactions (P3, 10.1): every BGS write that runs a hook opens its own copy of the policy (<see cref="Open"/>) from the maps the transaction
/// loaded (DatabaseState.FactionWars, FactionWarRelations, FactionWarGovernance), mutates only that copy and writes it back in the same commit
/// (<see cref="Write"/>); a write that fails drops the copy, as it drops the BGS work. The day's read-only tables (<see cref="FactionWarPolicy.DayContext"/>)
/// are shared process-wide by the id of the pass that built them; a policy loaded without them (a restart, another instance) derives them.</item>
/// <item>The daily pass (P4) runs in the first such write of a game day (the day starts with the BGS tick window, so it precedes every tick of that day),
/// at most once (its key (pass, tick) is stored), and logs its time and the map sizes.</item>
/// <item>Commanders (P6): the policy keeps an opaque key per commander (a digest of the account id); the name is resolved only when a hero beat is
/// written (the name as the game shows it, the shadow cover, the commander's opt-out and the server switch), never stored.</item>
/// </list>
/// The world and the copies are read and changed only inside BGS writes (StateStore transactions: one at a time).
/// </summary>
internal sealed class NativeFactionWars
{
    /// <summary>EDO_FACTION_WARS_NAMED (default on): 0/off/false never names a commander in war news (owner FW-D40, the server switch).</summary>
    internal const string NamedVariable="EDO_FACTION_WARS_NAMED";
    /// <summary>Budget of the core map edo-fw/1 (coordinator FW-D45); a larger map is logged once a day (the ledger's own caps bound it).</summary>
    internal const int CoreBudgetBytes=1_500_000;
    /// <summary>Region bound (POLICY): at most this many pack systems around the anchors are read into the world.</summary>
    internal const int MaximumRegion=4096;

    /// <summary>What the world build produced: the model's world, the region's pack snapshot (unsimulated view) and how long and how much it took.</summary>
    internal sealed class World
    {
        internal required FactionWarWorld Model{get;init;}
        internal required Dictionary<ulong,FwSystem> Region{get;init;}
        internal required WealthIndex Wealth{get;init;}
        internal Dictionary<string,FactionTraits> Traits{get;}=new(StringComparer.Ordinal);
        internal Dictionary<ulong,double> Security{get;}=new();
        internal Dictionary<ulong,IReadOnlyCollection<ulong>> Settlements{get;}=new();
        internal HashSet<(ulong,ulong)> Military{get;}=[];
        internal double Milliseconds{get;set;}
        internal long Bytes{get;set;}
        internal FactionIndex? Index{get;init;}
        /// <summary>World changes and the day jobs that read the world off the store exclude each other: a change while a job runs waits in
        /// <see cref="Pending"/> and is applied by the next BGS write (<see cref="Flush"/>); writes themselves hold the workspace lease one at a time.</summary>
        internal readonly Lock Gate=new();
        internal int Jobs;
        internal readonly List<(SystemEconomy Pack,BgsSystemState Seeded)> Pending=[];
    }

    internal int Mode{get;}
    internal FactionWarOptions Options{get;}
    internal bool Named{get;init;}=true;
    /// <summary>Tests: the day's work (pass or derived tables) runs synchronously inside the write that needs it. The server runs it on its own thread,
    /// off the store, and the write that finds it finished only installs it.</summary>
    internal bool InlineDays{get;init;}
    /// <summary>A failed world build is retried after this long (writes wait meanwhile; nothing is written from an empty world).</summary>
    internal TimeSpan RetryAfter{get;init;}=TimeSpan.FromMinutes(1);
    private Task<World> building;
    private readonly Func<World>? rebuild;
    private readonly bool background;
    private World? ready;
    private int reportedNotReady;
    private long retryAt=long.MinValue;
    private string? sharedKey;
    /// <summary>Tests: the current world build (faulted after a failed build, until the retry starts).</summary>
    internal Task BuildTask=>building;

    /// <param name="mode">1 tactical, 2 tactical + strategic.</param>
    /// <param name="build">Builds the world (on a background thread; a test passes a prepared world and <paramref name="background"/> false).</param>
    internal NativeFactionWars(int mode,Func<World> build,FactionWarOptions? options=null,bool background=true):this(mode,background?Start(build):Run(build),options,build,background){}
    private NativeFactionWars(int mode,Task<World> building,FactionWarOptions? options,Func<World>? rebuild,bool background)
    {
        if(mode is not(1 or 2))throw new ArgumentOutOfRangeException(nameof(mode));
        Mode=mode;Options=options??FactionWarOptions.Default;this.building=building;this.rebuild=rebuild;this.background=background;
    }
    private static Task<World> Run(Func<World> build){try{return Task.FromResult(build());}catch(Exception error)when(error is not OutOfMemoryException){return Task.FromException<World>(error);}}
    private static Task<World> Start(Func<World> build)=>Task.Factory.StartNew(build,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
    /// <summary>The server builds one world per workspace and anchor set: every commander's session (one host each) shares it (their BGS writes hold the
    /// workspace lease one at a time, so <see cref="Include"/> never races a reader); a failed build is retried by the next session.</summary>
    private static readonly Dictionary<string,Task<World>> shared=new(StringComparer.Ordinal);
    private static readonly Lock sharedGate=new();

    /// <summary>The server's switch value of <see cref="NamedVariable"/> (default on; "0", "off", "false" off).</summary>
    internal static bool NamedFromEnvironment(Func<string,string?>? variable=null)=>(variable??Environment.GetEnvironmentVariable)(NamedVariable)?.Trim().ToLowerInvariant() is not("0" or "off" or "false");
    /// <summary>Anchors get the war-stall radius of FW-D36 Q7 (50 ly), whatever their background radius.</summary>
    internal const double AnchorRadiusLy=50;
    /// <summary>Waits at most this long for the pack (opened by the first request) and the neighbour index before the world is built without them.</summary>
    internal static readonly TimeSpan PackWait=TimeSpan.FromMinutes(30);

    /// <summary>
    /// The server host (P2): on its own thread, once the pack is open (and, with anchors, the mission neighbour index is ready), the region's pack systems
    /// are streamed (EconomyPack.ScanSystems: no cache, no parse gate, so no request waits) and built into the world; the time and memory are logged.
    /// Region (POLICY): each EDO_BGS_BACKGROUND anchor and its populated neighbours within its radius plus the intervention range, at most
    /// <see cref="MaximumRegion"/> systems; without anchors the region is empty and only the systems the BGS seeds join the world.
    /// </summary>
    /// <param name="unavailable">True once the neighbour index can never be built: the region is then the anchors alone (logged); null: unknown.</param>
    /// <param name="workspace">The workspace the sessions share (the world and the day tables are shared only within it).</param>
    /// <param name="retryAfter">How long after a failed world build (or day job) it is tried again (default a minute).</param>
    /// <param name="scope">Tests: the key the world and the day tables are shared under, instead of the workspace path.</param>
    internal static NativeFactionWars FromPack(int mode,Func<NativeMissionNeighbourIndex?> neighbours,Func<EconomyPack?> pack,IReadOnlyList<NativeBgsBackground.Anchor> anchors,bool named,
        FactionWarOptions? options=null,Func<bool>? unavailable=null,string workspace="",TimeSpan? packWait=null,TimeSpan? retryAfter=null,string? scope=null)
    {
        var o=options??FactionWarOptions.Default;
        var key=(scope??Path.GetFullPath(workspace.Length==0?".":workspace))+"|"+string.Join(",",anchors.Select(a=>a.Address.ToString(CultureInfo.InvariantCulture)+":"+a.RadiusLy.ToString("R",CultureInfo.InvariantCulture)))+(ReferenceEquals(o,FactionWarOptions.Default)?"":"|custom");
        Task<World> task;
        World Build()=>BuildFromPack(mode,neighbours,pack,anchors,o,unavailable,packWait??PackWait);
        lock(sharedGate)
        {
            if(!shared.TryGetValue(key,out task!)||task.IsFaulted||task.IsCanceled||!ReferenceEquals(o,FactionWarOptions.Default))
                shared[key]=task=Start(Build);
        }
        // Missing simulated systems are read on their own thread the same way (no cache, no parse gate, never inside a transaction).
        return new(mode,task,o,Build,true){Named=named,Contexts=ContextCache.For(key),sharedKey=key,RetryAfter=retryAfter??TimeSpan.FromMinutes(1),
            Scan=(addresses,visit)=>pack()?.ScanSystems(addresses,visit,default,default,raw:true,problem:(shard,error)=>OfflineDiagnostics.Current?.Write("warning","economy","factionwars.world.shard",
                "A faction-wars world shard could not be read; its systems stay outside the world.",new Dictionary<string,string?>{["shard"]=shard},error))};
    }
    /// <summary>Reads pack systems off the store (null: missing systems never join the world after a restart).</summary>
    internal Action<IReadOnlyCollection<ulong>,Action<SystemEconomy>>? Scan{get;init;}
    private static World BuildFromPack(int mode,Func<NativeMissionNeighbourIndex?> neighbours,Func<EconomyPack?> pack,IReadOnlyList<NativeBgsBackground.Anchor> anchors,FactionWarOptions o,Func<bool>? unavailable,
        TimeSpan packWait)
    {
        {
            var started=Stopwatch.GetTimestamp();var memory=GC.GetTotalMemory(false);
            EconomyPack? opened=null;NativeMissionNeighbourIndex? index=null;
            while(Stopwatch.GetElapsedTime(started)<packWait)
            {
                opened=pack();index=anchors.Count==0?null:neighbours();
                if(opened is not null&&(anchors.Count==0||index is not null))break;
                if(opened is not null&&unavailable?.Invoke()==true)
                {
                    OfflineDiagnostics.Current?.Write("warning","economy","factionwars.world.noindex","The neighbour index is unavailable; the faction-wars region is the anchor systems only.");
                    break;
                }
                Thread.Sleep(packWait<TimeSpan.FromSeconds(10)?50:1000);
            }
            if(opened is null)throw new InvalidOperationException("The economy pack was not opened in time.");
            var waited=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var addresses=new List<ulong>();var seen=new HashSet<ulong>();
            void Add(ulong address){address&=FactionIdentity.SystemMask;if(addresses.Count<MaximumRegion&&seen.Add(address))addresses.Add(address);}
            foreach(var anchor in anchors)
            {
                Add(anchor.Address);
                if(index?.Coordinates(anchor.Address) is {} centre)foreach(var near in index.Near(centre,anchor.Address,anchor.RadiusLy+o.RangeLy,MaximumRegion))Add(near.System);
            }
            var systems=new List<SystemEconomy>(addresses.Count);
            var read=Stopwatch.GetTimestamp();
            if(addresses.Count>0)opened.ScanSystems(addresses,systems.Add,default,default,raw:true,problem:(shard,error)=>OfflineDiagnostics.Current?.Write("warning","economy","factionwars.world.shard",
                "A faction-wars world shard could not be read; its systems stay outside the world.",new Dictionary<string,string?>{["shard"]=shard},error));
            var readMs=Stopwatch.GetElapsedTime(read).TotalMilliseconds;
            var world=Build(systems,opened.FactionIndex,anchors.Select(a=>(a.Address&FactionIdentity.SystemMask,AnchorRadiusLy)).ToArray(),o);
            systems.Clear();
            var total=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            OfflineDiagnostics.Current?.Write("info","economy","factionwars.world.ready","The faction-wars world inputs are read.",new Dictionary<string,string?>
            {
                ["mode"]=mode.ToString(CultureInfo.InvariantCulture),["anchors"]=anchors.Count.ToString(CultureInfo.InvariantCulture),
                ["region"]=world.Region.Count.ToString(CultureInfo.InvariantCulture),["wealthSystems"]=world.Wealth.Count.ToString(CultureInfo.InvariantCulture),
                ["factions"]=world.Traits.Count.ToString(CultureInfo.InvariantCulture),["waitMs"]=waited.ToString("0",CultureInfo.InvariantCulture),
                ["readMs"]=readMs.ToString("0",CultureInfo.InvariantCulture),["buildMs"]=world.Milliseconds.ToString("0",CultureInfo.InvariantCulture),
                ["totalMs"]=total.ToString("0",CultureInfo.InvariantCulture),["worldBytes"]=world.Bytes.ToString(CultureInfo.InvariantCulture),
                ["heapDeltaBytes"]=Math.Max(0,GC.GetTotalMemory(false)-memory).ToString(CultureInfo.InvariantCulture),
            });
            return world;
        }
    }

    /// <summary>
    /// The world once built; null while it builds or after a failed build (the BGS defers its writes meanwhile, so no ledger is ever written from an empty
    /// world: the stored maps stay untouched). A failed build is logged and retried after <see cref="RetryAfter"/>.
    /// </summary>
    internal World? Ready()
    {
        if(ready is not null)return ready;
        var task=building;
        if(!task.IsCompleted)
        {
            if(Interlocked.Exchange(ref reportedNotReady,1)==0)OfflineDiagnostics.Current?.Write("info","economy","factionwars.world.wait",
                "Faction wars wait for their world inputs; the background simulation writes nothing until they are read.");
            return null;
        }
        if(task.IsCompletedSuccessfully)return ready=task.Result;
        var now=Stopwatch.GetTimestamp();
        lock(sharedGate)
        {
            if(retryAt==long.MinValue)
            {
                retryAt=now+(long)(RetryAfter.TotalSeconds*Stopwatch.Frequency);
                OfflineDiagnostics.Current?.Write("error","economy","factionwars.world.failed",
                    "The faction-wars world could not be built; the background simulation writes nothing (the stored maps stay as they are) until a retry succeeds.",
                    new Dictionary<string,string?>{["retrySeconds"]=RetryAfter.TotalSeconds.ToString("0",CultureInfo.InvariantCulture)},task.Exception?.GetBaseException());
            }
            else if(now>=retryAt&&rebuild is not null)
            {
                retryAt=long.MinValue;
                building=background?Start(rebuild):Run(rebuild);
                if(sharedKey is not null)shared[sharedKey]=building;
                if(building.IsCompletedSuccessfully)return ready=building.Result;
            }
        }
        return null;
    }

    // ------------------------------------------------------------------ P2: world inputs

    internal static World Empty(FactionWarOptions o)
    {
        var wealth=new WealthIndex(o);
        return new(){Model=new FactionWarWorld{Wealth=wealth,Traits=_=>null,Home=_=>0},Region=[],Wealth=wealth};
    }
    /// <summary>
    /// The world from pack systems (the region) and the faction index: what universe-sim's rig builds from its atlas, from the server's own pack reads.
    /// Pure (the caller streams the systems); measures its time and the managed memory it added.
    /// </summary>
    internal static World Build(IEnumerable<SystemEconomy> region,FactionIndex? index,IReadOnlyList<(ulong Address,double RadiusLy)> anchors,FactionWarOptions o,Func<ulong,ulong,bool>? settlements=null)
    {
        var started=Stopwatch.GetTimestamp();var before=GC.GetTotalMemory(false);
        var wealth=new WealthIndex(o);
        World? w=null;
        var traits=new Dictionary<string,FactionTraits>(StringComparer.Ordinal);
        var built=new World{Wealth=wealth,Region=[],Index=index,Model=new FactionWarWorld{Wealth=wealth,
            Traits=n=>w!.Traits.TryGetValue(n,out var t)?t:index?.Find(n) is {} e?FactionTraits.Of(e.Allegiance,e.Government):null,
            Home=n=>index?.Find(n)?.Home??0,
            Security=a=>w!.Security.TryGetValue(a,out var s)?s:2,
            Anchors=anchors,
            Settlements=a=>w!.Settlements.GetValueOrDefault(a),
            Military=(s,m)=>w!.Military.Contains((s,m))}};
        w=built;
        foreach(var pack in region)
        {
            var address=pack.Address&FactionIdentity.SystemMask;
            var seeded=BgsModel.Seed(pack,0,name=>index?.Find(name) is {} entry?entry.Home==address:name==(pack.ControllingFaction?.Name??""));
            if(seeded is null)continue;
            Add(built,pack,seeded,turnover:true,settlements);
            built.Region[address]=Of(seeded,simulated:false);
        }
        built.Model.ResetGrid();
        built.Milliseconds=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        built.Bytes=Math.Max(0,GC.GetTotalMemory(false)-before);
        return built;
    }
    private static void Add(World w,SystemEconomy pack,BgsSystemState seeded,bool turnover,Func<ulong,ulong,bool>? settlementTest)
    {
        var address=seeded.Address;
        var economy=pack.Markets.GroupBy(m=>m.MarketId).ToDictionary(g=>g.Key,g=>g.First());
        w.Wealth.Add(address,pack.Population??0,turnover?WealthIndex.Turnover(pack.Markets):0,
            seeded.Assets.Select(a=>new WealthAsset(a.Market,a.Rank,economy.GetValueOrDefault(a.Market)?.PrimaryEconomy??"")),pack.Coords);
        foreach(var f in pack.Factions)if(f.Name.Length>0)w.Traits.TryAdd(f.Name,FactionTraits.Of(f.Allegiance,f.Government));
        w.Security[address]=Governance.Level(pack.Security);
        var on=new List<ulong>();
        foreach(var m in pack.Markets)
        {
            if(WealthIndex.IsMilitary(m.PrimaryEconomy))w.Military.Add((address,m.MarketId));
            // POLICY: an on-foot settlement of the pack (the served document's onFootSettlement) can hold a ground fight; the conflict-zone layout check of
            // the served document (ConflictZones) is not read here (no document is built off a transaction), so this is a superset.
            if(settlementTest?.Invoke(address,m.MarketId)??SettlementStates.IsSettlement(m))on.Add(m.MarketId);
        }
        w.Settlements[address]=on;
    }
    /// <summary>True when a simulated system is not in the world yet (seeded before a restart outside the region) and was never asked for.</summary>
    internal bool Missing(ulong address)=>Ready() is {} w&&w.Wealth.Find(address) is null&&!Asked(address);
    /// <summary>
    /// A system the BGS just seeded outside the region joins the world from the baseline the seed read (a warm background baseline has no commodity rows:
    /// its turnover counts 0). Inside the seeding write; while a day job reads the world it waits for the next write (<see cref="Flush"/>). Never throws.
    /// </summary>
    internal void Include(SystemEconomy pack,BgsSystemState seeded)
    {
        if(Ready() is not {} w||w.Wealth.Find(seeded.Address) is not null)return;
        lock(w.Gate)
        {
            if(w.Jobs>0){if(w.Pending.Count<MaximumRegion)w.Pending.Add((pack,seeded));return;}
            Apply(w,pack,seeded);
            w.Model.ResetGrid();
        }
    }
    private static void Apply(World w,SystemEconomy pack,BgsSystemState seeded)
    {
        if(w.Wealth.Find(seeded.Address) is not null)return;
        try{Add(w,pack,seeded,turnover:pack.Markets.Any(m=>m.Commodities.Count>0),null);}
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","economy","factionwars.world.include","A seeded system could not join the faction-wars world.",exception:error);}
    }
    /// <summary>Applies the world changes that waited for a day job (inside a BGS write, never while a job reads the world).</summary>
    internal void Flush()
    {
        if(Ready() is not {} w)return;
        lock(w.Gate)
        {
            if(w.Jobs>0||w.Pending.Count==0)return;
            foreach(var (pack,seeded) in w.Pending)Apply(w,pack,seeded);
            w.Pending.Clear();
            w.Model.ResetGrid();
        }
    }
    /// <summary>Systems asked for once (bounded): a system the pack cannot give is not asked again in every write.</summary>
    private readonly HashSet<ulong> asked=[];
    private bool Asked(ulong address){lock(asked)return asked.Contains(address);}
    /// <summary>At most this many missing systems are asked for per write.</summary>
    internal const int MaximumRequestsPerWrite=64;
    /// <summary>
    /// Missing simulated systems (after a restart) are read on their own thread with <see cref="Scan"/> (no shard read inside a transaction) and join the
    /// world at a later write, with the assets of its live state. Each system is asked for once; at most <see cref="MaximumRequestsPerWrite"/> per call.
    /// </summary>
    internal void Request(IEnumerable<(ulong Address,BgsSystemState Live)> systems)
    {
        if(Ready() is not {} w||Scan is not {} scan)return;
        // The live simulated state of each system (a private copy: this write may still change its own), so the wealth assets it joins with are the
        // simulation's, not the pack's (review finding D); the pack read adds population, turnover, traits, security and settlements.
        var wanted=new Dictionary<ulong,BgsSystemState>();
        lock(asked)
            foreach(var (address,live) in systems)
            {
                if(wanted.Count>=MaximumRequestsPerWrite)break;
                if(asked.Count>=65_536)asked.Clear();
                if(asked.Add(address))wanted[address]=BgsModel.Clone(live);
            }
        if(wanted.Count==0)return;
        void Read()
        {
            try
            {
                scan(wanted.Keys,pack=>
                {
                    if(!wanted.TryGetValue(pack.Address&FactionIdentity.SystemMask,out var live))return;
                    lock(w.Gate)if(w.Pending.Count<MaximumRegion)w.Pending.Add((pack,live));
                });
            }
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","economy","factionwars.world.request","Missing faction-wars world systems could not be read.",exception:error);}
        }
        if(background)_=Task.Run(Read);else Read();
    }
    /// <summary>A system as the daily pass sees it (its own state; owners from its assets).</summary>
    internal static FwSystem Of(BgsSystemState s,bool simulated=true)
    {
        var owners=new Dictionary<ulong,string>();
        foreach(var a in s.Assets)owners[a.Market]=a.Owner;
        return new(s.Address,simulated,s.Controller,s.Factions.Where(f=>!f.Gone).Select(f=>new FwFaction(f.Name,f.Influence)).ToArray(),owners,
            s.Conflicts.Select(c=>new FwConflict(c.Type,c.A,c.B,c.Phase,c.Fought,c.WonA,c.WonB)).ToArray());
    }
    /// <summary>The region for a pass: every region system (its BGS state when simulated, else the pack snapshot) and every other simulated system.</summary>
    internal static List<FwSystem> RegionNow(World w,IReadOnlyDictionary<ulong,BgsSystemState> simulated)
    {
        var list=new List<FwSystem>(w.Region.Count+simulated.Count);
        foreach(var (address,pack) in w.Region)list.Add(simulated.TryGetValue(address,out var s)?Of(s):pack);
        foreach(var (address,s) in simulated)if(!w.Region.ContainsKey(address))list.Add(Of(s));
        return list;
    }

    // ------------------------------------------------------------------ P3/P4: one copy per write, the daily pass

    /// <summary>The game day of the daily pass: days start with the BGS tick window, so pass D runs before any system's tick D (BgsModel.TickOf).</summary>
    internal static long PassTick(long unix,BgsOptions o)
    {
        var (q,r)=Math.DivRem(unix-o.TickStartSeconds,86400L);
        return r<0?q-1:q;
    }
    /// <summary>One day's tables per pass id (the last few only); one per process by default, so the hosts of several commanders of one workspace share them.</summary>
    internal sealed class ContextCache
    {
        private readonly Dictionary<string,FactionWarPolicy.DayContext> contexts=new(StringComparer.Ordinal);
        private readonly List<string> order=[];
        private readonly Lock gate=new();
        internal void Remember(string id,FactionWarPolicy.DayContext context)
        {
            lock(gate)
            {
                if(contexts.ContainsKey(id)){Touch(id);return;}
                contexts[id]=context;order.Add(id);
                while(order.Count>8){contexts.Remove(order[0]);order.RemoveAt(0);}
            }
        }
        /// <summary>The tables of a pass id (the most recently used are kept).</summary>
        internal FactionWarPolicy.DayContext? Recall(string id){lock(gate){if(!contexts.TryGetValue(id,out var c))return null;Touch(id);return c;}}
        private void Touch(string id){order.Remove(id);order.Add(id);}
        private static readonly Dictionary<string,ContextCache> scopes=new(StringComparer.Ordinal);
        /// <summary>The cache of one workspace and anchor set (process-wide).</summary>
        internal static ContextCache For(string scope){lock(scopes){if(!scopes.TryGetValue(scope,out var c))scopes[scope]=c=new();return c;}}
    }
    internal static readonly ContextCache Process=new();
    /// <summary>The cache of day tables this host uses (a test gives a restarted host its own, as a new process would have).</summary>
    internal ContextCache Contexts{get;init;}=Process;
    private void Remember(string id,FactionWarPolicy.DayContext context)=>Contexts.Remember(id,context);
    private FactionWarPolicy.DayContext? Recall(string id)=>Contexts.Recall(id);

    /// <summary>Diagnostics of the last pass this host ran (tests and the log).</summary>
    internal (long Tick,double Milliseconds,int CoreBytes,int RelationBytes,int GovernanceBytes,int Records,int Wars,int Stories)? LastPass{get;private set;}
    private string? reportedRevision;
    /// <summary>Records the last load dropped as invalid (−1: the whole map was unreadable and the policy started from an empty ledger).</summary>
    internal int LastDropped{get;private set;}

    /// <summary>
    /// The policy copy of one BGS write (null while the world builds): loaded from the maps the transaction holds, with the day's tables, the war views
    /// rebuilt from the committed states (<paramref name="simulated"/>), and the daily pass when a new game day began. The pass's news join
    /// <paramref name="events"/>. The copy is written back by <see cref="Write"/> in the same commit, or dropped with a failed write.
    /// </summary>
    internal FactionWarPolicy? Open(DatabaseState state,IReadOnlyDictionary<ulong,BgsSystemState> simulated,long now,BgsOptions bo,List<WorldEvent> events)
    {
        if(Ready() is not {} w)return null;
        var t0=Stopwatch.GetTimestamp();
        var before=availableMilliseconds;availableMilliseconds=0;
        Flush();
        var maps=Maps(state);
        var policy=Load(maps,state.BgsRevision,w);
        var pass=PassTick(now,bo);
        var (tick,_,hash)=Peek(maps,state.BgsRevision);
        if(policy.PassTick<pass)
        {
            // The day's pass was computed off the store from exactly these maps: install it (its news join this write).
            if(Finished(hash,pass) is not {Pass:true,Core:not null} job)return null;
            policy=Load((job.Core,job.Relations!,job.Governance!),null,w);
            if(job.Context is null||!policy.Use(job.Context))return null;
            events.AddRange(job.Events);
            Installs++;
        }
        else if(!(policy.DayId is {} id&&Recall(id) is {} context&&policy.Use(context)))
        {
            // The day's tables as the day job read them from exactly these maps: a dropped or evicted id needs no cache (review finding A).
            if(Finished(hash,tick) is not {Context:{} derived}||!policy.Use(derived))return null;
            if(policy.DayId is {} known)Remember(known,derived);
        }
        policy.CommanderName=key=>Name(state,key);
        policy.Rebuild(simulated.Values);
        openMilliseconds=before+Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        return policy;
    }
    /// <summary>The finished day job whose base is <paramref name="hash"/> and whose day is <paramref name="tick"/> (null: none).</summary>
    private DayJob? Finished(string hash,long tick)=>dayJob is {IsCompletedSuccessfully:true} done&&done.Result.Base==hash&&done.Result.Tick==tick?done.Result:null;
    /// <summary>Tests and diagnostics: day passes installed by a write.</summary>
    internal int Installs{get;private set;}
    /// <summary>Tests and diagnostics: the in-transaction policy cost of the last write that committed a policy copy (the readiness check, the open and
    /// the write of the maps), and how many such writes there were.</summary>
    internal double LastPolicyMilliseconds{get;private set;}
    internal int PolicyWrites{get;private set;}
    private double availableMilliseconds,openMilliseconds;

    // ------------------------------------------------------------------ the day's work off the store

    private sealed class DayJob
    {
        internal required long Tick{get;init;}
        internal required string Base{get;init;}
        internal bool Pass{get;init;}
        internal byte[]? Core{get;init;}
        internal byte[]? Relations{get;init;}
        internal byte[]? Governance{get;init;}
        internal FactionWarPolicy.DayContext? Context{get;init;}
        internal List<WorldEvent> Events{get;init;}=[];
    }
    private Task<DayJob>? dayJob;
    private Task<DayJob>? settledJob;
    private long dayRetryAt=long.MinValue;
    /// <summary>Consecutive failed day jobs (reset by a success): the retry waits <see cref="RetryAfter"/> doubled per failure, at most <see cref="DayRetryCap"/>.</summary>
    internal int DayFailures{get;private set;}
    /// <summary>The longest wait before a failed day job is tried again.</summary>
    internal static readonly TimeSpan DayRetryCap=TimeSpan.FromMinutes(30);
    /// <summary>Test seam: the clock of the day-job retries (Stopwatch ticks).</summary>
    internal Func<long> Timestamp{get;init;}=Stopwatch.GetTimestamp;
    /// <summary>Test seam: runs first in every day job, on its thread (a test holds the job or makes it throw).</summary>
    internal Action? DayStarting{get;init;}
    /// <summary>Tests: the current day job (null: none started).</summary>
    internal Task? DayTask=>dayJob;
    /// <summary>The wait after <paramref name="failures"/> consecutive failed day jobs: <see cref="RetryAfter"/>, doubled per further failure, at most <see cref="DayRetryCap"/>.</summary>
    internal TimeSpan DayRetryDelay(int failures)
    {
        if(failures<=1)return RetryAfter<DayRetryCap?RetryAfter:DayRetryCap;
        var seconds=RetryAfter.TotalSeconds*Math.Pow(2,Math.Min(failures-1,30));
        return TimeSpan.FromSeconds(Math.Min(seconds,DayRetryCap.TotalSeconds));
    }
    private (string? Revision,long Tick,string? Id,string Hash) peeked=(null,0,null,"");

    /// <summary>
    /// Whether a write may open a policy copy now (S3, coordinator review 1: the day's heavy work never runs under the store's lock). True when the stored
    /// maps already hold today's pass and its tables are known, or when a pass computed from exactly these maps is ready to install. Otherwise the pass
    /// (or, after a restart, the day's tables) is started on its own thread from the published state (<paramref name="core"/> and its relations and governance
    /// maps, the immutable published <paramref name="simulated"/> states) and false is returned: the write leaves the policy alone this time.
    /// </summary>
    internal bool Available(DatabaseState state,IReadOnlyDictionary<ulong,BgsSystemState> simulated,long now,BgsOptions bo)
    {
        if(Ready() is not {} w)return false;
        var t0=Stopwatch.GetTimestamp();
        try{return Available(w,state,simulated,now,bo);}
        finally{availableMilliseconds=Stopwatch.GetElapsedTime(t0).TotalMilliseconds;}
    }
    private bool Available(World w,DatabaseState state,IReadOnlyDictionary<ulong,BgsSystemState> simulated,long now,BgsOptions bo)
    {
        var revision=state.BgsRevision;
        var maps=Maps(state);
        var (tick,id,hash)=Peek(maps,revision);
        var pass=PassTick(now,bo);
        var due=tick<pass;
        if(!due&&id is not null&&Recall(id) is not null)return true;
        var current=dayJob;
        Settle(current);
        // A pass job may also answer a day that looked done: a stored map that does not load starts again from an empty ledger (RunDay).
        bool Usable(DayJob job)=>job.Pass?job.Tick==pass:!due&&job.Context is not null;
        if(current is {IsCompletedSuccessfully:true}&&current.Result.Base==hash&&(current.Result.Tick==(due?pass:tick)||current.Result is {Pass:true}&&current.Result.Tick==pass))
        {
            if(Usable(current.Result))return true;
            // A finished job for these maps without what this write needs: start again, throttled (never wait for it forever).
            if(Timestamp()<dayRetryAt)return false;
        }
        if(current is {IsCompleted:false})return false;
        if(current is {IsFaulted:true}&&Timestamp()<dayRetryAt)return false;
        // Names as of now (the hero beats a pass may write: foothold campaigns); never stored.
        var names=state.Accounts.Values.ToDictionary(a=>Key(a.Id),a=>Name(state,Key(a.Id)),StringComparer.Ordinal);
        DayJob Run()=>RunDay(w,maps,hash,simulated,names,due?pass:tick,due,pass);
        dayRetryAt=Timestamp()+Ticks(RetryAfter);
        dayJob=InlineDays?RunDayInline(Run):Task.Factory.StartNew(Run,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        if(!InlineDays)return false;
        Settle(dayJob);
        return dayJob.IsCompletedSuccessfully&&Usable(dayJob.Result);
    }
    private static long Ticks(TimeSpan span)=>(long)(span.TotalSeconds*Stopwatch.Frequency);
    /// <summary>
    /// Takes note of a finished day job once (review finding B): a success clears the failure count; a failure is logged with its attempt number and the
    /// next retry, which waits <see cref="DayRetryDelay"/> (doubling up to <see cref="DayRetryCap"/>), so a fault that repeats is logged ever more rarely.
    /// </summary>
    private void Settle(Task<DayJob>? job)
    {
        if(job is not {IsCompleted:true}||ReferenceEquals(job,settledJob))return;
        settledJob=job;
        if(job.IsCompletedSuccessfully){DayFailures=0;return;}
        DayFailures++;
        var delay=DayRetryDelay(DayFailures);
        dayRetryAt=Timestamp()+Ticks(delay);
        OfflineDiagnostics.Current?.Write("error","economy","factionwars.day.failed","The faction-wars day's work failed off the store; the stored maps stay as they are and it is retried later.",
            new Dictionary<string,string?>{["attempt"]=DayFailures.ToString(CultureInfo.InvariantCulture),["retrySeconds"]=delay.TotalSeconds.ToString("0",CultureInfo.InvariantCulture)},
            job.Exception?.GetBaseException());
    }
    private static Task<DayJob> RunDayInline(Func<DayJob> run)
    {
        try{return Task.FromResult(run());}
        catch(Exception error)when(error is not OutOfMemoryException){return Task.FromException<DayJob>(error);}
    }
    /// <summary>True while the day's work runs off the store (writes that need the policy wait).</summary>
    internal bool DayRunning=>dayJob is {IsCompleted:false};
    private (string? Revision,(byte[] Core,byte[] Relations,byte[] Governance) Maps) mapsCache=(null,([],[],[]));
    /// <summary>The stored maps of a state as bytes (copies: a day job may read them off the store), cached by the BGS revision they were written under.</summary>
    private (byte[] Core,byte[] Relations,byte[] Governance) Maps(DatabaseState state)
    {
        var c=mapsCache;
        if(state.BgsRevision is {} revision&&c.Revision==revision)return c.Maps;
        var maps=(Raw(state.FactionWars),Raw(state.FactionWarRelations),Raw(state.FactionWarGovernance));
        mapsCache=(state.BgsRevision,maps);
        return maps;
    }
    private (long Tick,string? Id,string Hash) Peek((byte[] Core,byte[] Relations,byte[] Governance) maps,string? revision)
    {
        var p=peeked;
        if(revision is not null&&p.Revision==revision)return (p.Tick,p.Id,p.Hash);
        long tick=long.MinValue;string? id=null;
        if(maps.Core.Length>0)
            try
            {
                using var document=JsonDocument.Parse(maps.Core);
                if(document.RootElement.TryGetProperty("dy",out var day))
                {
                    if(day.TryGetProperty("k",out var k)&&k.TryGetInt64(out var value))tick=value;
                    if(day.TryGetProperty("id",out var token)&&token.ValueKind==JsonValueKind.String)id=token.GetString();
                }
            }
            catch(JsonException){}
        var hash=Hash(maps);
        if(revision is not null)peeked=(revision,tick,id,hash);
        return (tick,id,hash);
    }
    private static string Hash((byte[] Core,byte[] Relations,byte[] Governance) maps)
    {
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(maps.Core);sha.AppendData([0]);sha.AppendData(maps.Relations);sha.AppendData([0]);sha.AppendData(maps.Governance);
        return Convert.ToHexString(sha.GetHashAndReset());
    }
    /// <summary>
    /// The day's work on its own thread: the stored policy with its day's tables (derived when no host has them), then, when a new day began, yesterday's
    /// close and today's pass. The result is installed by the next write whose maps are still the ones it started from. Reads only immutable inputs and the
    /// world (world changes wait for it, <see cref="Include"/>).
    /// </summary>
    private DayJob RunDay(World w,(byte[] Core,byte[] Relations,byte[] Governance) maps,string hash,IReadOnlyDictionary<ulong,BgsSystemState> simulated,
        IReadOnlyDictionary<string,string?> names,long tick,bool due,long pass)
    {
        lock(w.Gate)w.Jobs++;
        try
        {
            DayStarting?.Invoke();
            var t0=Stopwatch.GetTimestamp();
            var policy=Load(maps,null,w);
            policy.CommanderName=key=>names.GetValueOrDefault(key);
            // The stored day looked done but the map does not load (another format, an unreadable ledger): the policy starts again from an empty
            // ledger and runs today's pass, whose write replaces the map (as documented for factionwars.state.invalid), instead of waiting for tables
            // no load can give.
            if(!due&&policy.PassTick==long.MinValue){due=true;tick=pass;}
            FactionWarPolicy.DayContext? context=null;
            if(policy.PassTick!=long.MinValue)
            {
                if(policy.DayId is {} id&&Recall(id) is {} recalled&&policy.Use(recalled))context=recalled;
                else
                {
                    // A restart (or another process's pass): the tables of the stored day from the region as it was published.
                    context=policy.Derive(RegionNow(w,simulated));
                    if(policy.DayId is {} known)Remember(known,context);
                }
            }
            // The tables travel with the result: the write that installs them needs no cache (a dropped id, an evicted entry).
            if(!due)return new(){Tick=tick,Base=hash,Context=context};
            policy.Rebuild(simulated.Values);
            if(policy.PassTick!=long.MinValue)policy.EndDay(policy.PassTick);
            policy.BeginDay(tick,RegionNow(w,simulated));
            var events=policy.DrainEvents().ToList();
            policy.DayId=Convert.ToHexString(SHA256.HashData(policy.Serialize()))[..16].ToLowerInvariant();
            Remember(policy.DayId,policy.Context!);
            var (core,relations,governance)=Bytes(policy);
            var ms=Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            LastPass=(tick,ms,core.Length,relations.Length,governance.Length,policy.Ledger.State.Records.Count,policy.Ledger.State.Wars.Count,policy.Stories.Count);
            OfflineDiagnostics.Current?.Write("info","economy","factionwars.pass","The faction-wars daily pass ran (off the store; the next write installs it).",new Dictionary<string,string?>
            {
                ["tick"]=tick.ToString(CultureInfo.InvariantCulture),["mode"]=Mode.ToString(CultureInfo.InvariantCulture),
                ["ms"]=ms.ToString("0.0",CultureInfo.InvariantCulture),["systems"]=(w.Region.Count+simulated.Keys.Count(a=>!w.Region.ContainsKey(a))).ToString(CultureInfo.InvariantCulture),
                ["coreBytes"]=core.Length.ToString(CultureInfo.InvariantCulture),["relationBytes"]=relations.Length.ToString(CultureInfo.InvariantCulture),
                ["governanceBytes"]=governance.Length.ToString(CultureInfo.InvariantCulture),["records"]=policy.Ledger.State.Records.Count.ToString(CultureInfo.InvariantCulture),
                ["cooldowns"]=policy.Ledger.CooldownCount.ToString(CultureInfo.InvariantCulture),["wars"]=policy.Ledger.State.Wars.Count.ToString(CultureInfo.InvariantCulture),
                ["stories"]=policy.Stories.Count.ToString(CultureInfo.InvariantCulture),["campaigns"]=policy.Campaigns.Count.ToString(CultureInfo.InvariantCulture),
            });
            if(core.Length>CoreBudgetBytes)OfflineDiagnostics.Current?.Write("warning","economy","factionwars.budget","edo-fw/1 is over its 1.5 MB budget.",
                new Dictionary<string,string?>{["coreBytes"]=core.Length.ToString(CultureInfo.InvariantCulture)});
            return new(){Tick=tick,Base=hash,Pass=true,Core=core,Relations=relations,Governance=governance,Context=policy.Context,Events=events};
        }
        finally{lock(w.Gate)w.Jobs--;}
    }
    private FactionWarPolicy Load((byte[] Core,byte[] Relations,byte[] Governance) maps,string? revision,World w)
    {
        var strategic=Mode==2;
        if(maps.Core.Length==0)return new FactionWarPolicy(w.Model,Options){Strategic=strategic};
        try
        {
            var ledger=FactionLedger.Deserialize(maps.Core,Options,out var dropped,maps.Relations,maps.Governance);
            if(revision is not null)LastDropped=dropped;
            if(dropped>0&&revision is not null&&revision!=reportedRevision)
            {
                reportedRevision=revision;
                OfflineDiagnostics.Current?.Write("warning","economy","factionwars.state.dropped","Invalid faction-wars records were dropped on load; the others are kept.",
                    new Dictionary<string,string?>{["dropped"]=dropped.ToString(CultureInfo.InvariantCulture)});
            }
            return new FactionWarPolicy(w.Model,Options,ledger){Strategic=strategic};
        }
        catch(InvalidDataException error)
        {
            if(revision is not null)LastDropped=-1;
            if(revision is not null&&revision!=reportedRevision)
            {
                reportedRevision=revision;
                OfflineDiagnostics.Current?.Write("error","economy","factionwars.state.invalid","The faction-wars map is unreadable; the policy starts again from an empty ledger (the next write replaces it).",exception:error);
            }
            return new FactionWarPolicy(w.Model,Options){Strategic=strategic};
        }
    }
    internal static byte[] Raw(JsonElement? element)=>element is {} value?Encoding.UTF8.GetBytes(value.GetRawText()):[];
    private static (byte[] Core,byte[] Relations,byte[] Governance) Bytes(FactionWarPolicy policy)=>(policy.Serialize(),policy.Ledger.SerializeRelations(),policy.Ledger.SerializeGovernance());

    /// <summary>
    /// Writes the copy's three maps into the state of this commit (only those whose bytes changed). The day section carries the id of the day's tables
    /// (a digest of the pass's map), so later copies of the day find them.
    /// </summary>
    internal void Write(DatabaseState state,FactionWarPolicy policy)
    {
        var t0=Stopwatch.GetTimestamp();
        // The id of the day's tables is fixed by the pass's own write (a digest of its map) and carried by every later write of that day.
        if(policy.PassTick!=long.MinValue&&policy.DayId is null&&policy.Context is {} context)
        {
            policy.DayId=Convert.ToHexString(SHA256.HashData(policy.Serialize()))[..16].ToLowerInvariant();
            Remember(policy.DayId,context);
        }
        var (core,relations,governance)=Bytes(policy);
        Set(state.FactionWars,core,value=>state.FactionWars=value);
        Set(state.FactionWarRelations,relations,value=>state.FactionWarRelations=value);
        Set(state.FactionWarGovernance,governance,value=>state.FactionWarGovernance=value);
        LastPolicyMilliseconds=openMilliseconds+Stopwatch.GetElapsedTime(t0).TotalMilliseconds;openMilliseconds=0;
        PolicyWrites++;
    }
    private static void Set(JsonElement? old,byte[] bytes,Action<JsonElement> set)
    {
        if(old is {} value&&Encoding.UTF8.GetBytes(value.GetRawText()).AsSpan().SequenceEqual(bytes))return;
        using var document=JsonDocument.Parse(bytes);
        set(document.RootElement.Clone());
    }

    // ------------------------------------------------------------------ P6: commanders

    /// <summary>The opaque key of a commander in the faction-wars maps (no id, no name is ever stored there).</summary>
    internal static string Key(string accountId)=>"c"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("edo-fw-commander|"+accountId)))[..16].ToLowerInvariant();
    /// <summary>
    /// The display name of a commander key at the moment a hero beat is written (owner FW-D40): the commander's name as the game shows it, a covered ship
    /// while a shadow identity covers the commander, null for an opt-out ("/news name off"), the server switch off, or a key no account of this state has.
    /// </summary>
    internal string? Name(DatabaseState state,string key)
    {
        foreach(var account in state.Accounts.Values)
        {
            if(Key(account.Id)!=key)continue;
            var name=account.NativeSave?.Profile.Name is {Length:>0} saved?saved:account.Commander.Name;
            var cover=NativeShadowCover.None;string? ship=null;
            if(account.NativeSave is {} save&&NativeShadowBroker.Active(account) is {} identity)
            {
                cover=NativeShadowBroker.CoverOf(save,identity);
                ship=save.ShipLabels.GetValueOrDefault(identity.VesselId)?.Name;
            }
            return WarHeroes.DisplayName(name,cover,ship,account.NativePreferences.FactionWarNewsOptOut,Named);
        }
        return null;
    }

    // ------------------------------------------------------------------ P7: the news audience

    /// <summary>
    /// The GalNet audience of a commander (FW-D42 Q6): distance from the commander's current system, the factions the commander fought for in the last
    /// 30 days (from the stored credits), the anchors. Null when nothing is stored yet.
    /// </summary>
    internal NativeNewsStories.FactionWarAudience? Audience(DatabaseState state,AccountState account,Func<ulong,(double X,double Y,double Z)?> coordinates,long now,BgsOptions bo)
    {
        if(Ready() is not {} w)return null;
        var here=account.NativeSave?.Profile.CurrentSystem??0;
        var at=here==0?null:coordinates(here);
        var fought=new HashSet<string>(StringComparer.Ordinal);
        if(state.FactionWars is {} core&&core.TryGetProperty("ff",out var ff)&&ff.ValueKind==JsonValueKind.Object&&ff.TryGetProperty(Key(account.Id),out var list)&&list.ValueKind==JsonValueKind.Array)
        {
            var today=PassTick(now,bo);
            foreach(var row in list.EnumerateArray())
                if(row.TryGetProperty("f",out var f)&&f.GetString() is {Length:>0} faction&&row.TryGetProperty("k",out var k)&&k.TryGetInt64(out var tick)&&today-tick<=NativeNewsStories.FactionWarFoughtForDays)fought.Add(faction);
        }
        var anchors=w.Model.Anchors.Select(x=>x.Address).ToHashSet();
        return new(system=>at is {} a&&coordinates(system) is {} b?FactionWarWorld.Distance(a,b):null,fought,anchors);
    }
}
