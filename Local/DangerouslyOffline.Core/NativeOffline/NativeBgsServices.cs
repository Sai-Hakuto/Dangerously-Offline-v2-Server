using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The background simulation host (testing_tools/living-world/backend/BGS.md) over <see cref="BgsModel"/>:
/// <list type="bullet">
/// <item>Persistence: DatabaseState.Bgs (edo-bgs/1 per system) and BgsRevision, written only inside a StateStore transaction (the HTTP dispatch
/// and the missions session's TryUpdate), so they commit with the action that caused them. At most <see cref="BgsOptions.MaximumSystems"/>
/// systems (least recently seen evicted). An invalid entry is logged once, left untouched and served as the pack snapshot.</item>
/// <item>Which systems are simulated (POLICY): the commander's current system (seeded on each dispatch), systems a player effect names and
/// expansion targets. Other systems use the pack snapshot with an optional ownership overlay for evictions.</item>
/// <item>Reads (documents, market view, factioninfo) use an immutable snapshot published after each write; ticks are deterministic, so a
/// snapshot published before a commit that then fails is recomputed identically from disk (the revision differs and is reparsed).</item>
/// <item>Pinned (verbatim official) documents never take the overlay.</item>
/// </list>
/// </summary>
internal sealed partial class NativeBgsServices
{
    internal const string Variable="EDO_BGS",TickVariable="EDO_BGS_TICK";
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    private const int MaximumExpansionCandidates=8,MaximumQueuedEffects=256;
    private readonly BgsOptions options;
    private readonly Func<long> clock;
    private readonly Func<ulong,SystemEconomy?> baseline;
    private readonly Func<FactionIndex?> index;
    /// <param name="Interventions">The stored intervention map (edo-iv/1; null: none stored, or the stored one is invalid) and <paramref name="Directed"/>: a timer
    /// of a simulated system carries intervention fields.</param>
    private sealed record Snapshot(string Revision,IReadOnlyDictionary<ulong,BgsSystemState> Systems,IReadOnlySet<ulong> Invalid,bool Staged=false,
        InterventionState? Interventions=null,bool Directed=false,IReadOnlyDictionary<string,JsonElement>? Ownership=null);
    private volatile Snapshot snapshot=new("\0",new Dictionary<ulong,BgsSystemState>(),new HashSet<ulong>());
    private readonly HashSet<ulong> reported=[];
    private readonly Lock gate=new();
    private readonly List<(ulong System,ulong Faction,double Influence,bool Combat,bool Failed,string Commander)> queued=[];
    private readonly List<(ulong System,ulong Faction,double Economy,double Security)> queuedImpact=[];
    private readonly List<(ulong System,ulong Faction,string Commodity,int Units)> queuedRelief=[];
    /// <summary>Visited systems that could not be seeded (no pack data or no simulated faction); bounded, cleared when full.</summary>
    private readonly HashSet<ulong> unseedable=[];
    /// <summary>Called once per system a committed write changed (the mission context index drops that system's live view); null: nobody listens.</summary>
    internal Action<ulong>? Changed{get;set;}
    /// <summary>Called when the published snapshot is read again from another revision (every system may have changed); null: nobody listens.</summary>
    internal Action? Reloaded{get;set;}
    /// <summary>Systems never simulated (the host's pinned official documents); null: none.</summary>
    internal Func<ulong,bool>? Excluded{get;init;}
    /// <summary>
    /// TEST-ONLY background systems (EDO_BGS_BACKGROUND, <see cref="NativeBgsBackground"/>; null: off and nothing below runs): systems kept simulated
    /// although no commander visits them, each with its pack baseline already read off the store transaction. A dispatch seeds at most
    /// <see cref="BackgroundSeedsPerDispatch"/> of them, and only while the persisted systems stay below <see cref="BackgroundShare"/> of
    /// <see cref="BgsOptions.MaximumSystems"/> (background seeding never causes an eviction). Their expansions are placed only into other warm background
    /// systems and their live impact gate reads the warm baseline, so no pack shard is read inside a transaction on their behalf; a member that is not warm yet
    /// (after a restart, while its baseline is read again) places no expansion and its gate counts as busy.
    /// </summary>
    internal BackgroundSource? Background{get;set;}
    /// <summary>The warm background systems (nearest to their anchor first) and the membership test (only the anchors while the members are not resolved).</summary>
    internal sealed record BackgroundSource(Func<IReadOnlyList<(ulong Address,SystemEconomy Baseline)>> Ready,Func<ulong,bool> Member);
    internal const int BackgroundSeedsPerDispatch=8;
    internal const double BackgroundShare=0.75;
    /// <summary>
    /// Factions of a system whose conflicts a fixed override decides (ConflictOverrides: the named factions, every faction with replacePack);
    /// null for a system without an override. Their simulated conflicts are released and they start none (<see cref="BgsModel.Advance"/>).
    /// </summary>
    internal Func<ulong,Func<string,bool>?>? Held{get;init;}
    /// <summary>
    /// Faction wars (docs/faction-wars/SPEC-2026-11-20.md 8.1 T1, 10.2 P1): an externally driven war policy passed to every seed and tick (the universe-sim
    /// harness and tests call its daily pass themselves); null keeps today's behaviour byte for byte. The server never sets it: it attaches
    /// <see cref="FactionWars"/>, whose policy lives in each <see cref="Work"/> (10.1). A policy is accepted only while the switch is on
    /// (<see cref="FactionWarsMode"/> 1 or 2).
    /// </summary>
    internal BgsWarPolicy? WarPolicy
    {
        get=>warPolicy;
        set
        {
            if(value is not null&&FactionWarsMode==0)throw new InvalidOperationException("A faction-wars policy needs EDO_FACTION_WARS 1 or 2.");
            warPolicy=value;
        }
    }
    private BgsWarPolicy? warPolicy;
    /// <summary>EDO_FACTION_WARS (TEST only, read once at start): 0, unset or any unknown value off (byte-identical), 1 the tactical tier, 2 the tactical and
    /// the strategic tier.</summary>
    internal const string FactionWarsVariable="EDO_FACTION_WARS";
    /// <summary>The switch value this host runs with (0 off, 1 tactical, 2 tactical + strategic); set by <see cref="FromEnvironment"/> or a test.</summary>
    internal int FactionWarsMode{get;init;}
    /// <summary>The mode of an EDO_FACTION_WARS value: "1" and "2" switch it on, everything else is off (null when the value is neither empty nor "0", so the caller can report it).</summary>
    internal static int? ParseFactionWars(string? value)=>value?.Trim() switch{null or "" or "0"=>0,"1"=>1,"2"=>2,_=>null};
    /// <summary>
    /// The server's faction wars (S3, docs/faction-wars/SPEC-2026-11-20.md 10.1): every write that runs a hook works on its own copy of the policy
    /// (<see cref="Work.Fw"/>, loaded from the maps this transaction holds) and commits it with the BGS map. Set once at start by the host while
    /// <see cref="FactionWarsMode"/> is on; null (off) keeps today's behaviour byte for byte. While its world inputs are still read, BGS writes wait.
    /// </summary>
    internal NativeFactionWars? FactionWars
    {
        get=>factionWars;
        set
        {
            if(value is not null&&FactionWarsMode==0)throw new InvalidOperationException("Faction wars need EDO_FACTION_WARS 1 or 2.");
            factionWars=value;
        }
    }
    private NativeFactionWars? factionWars;
    /// <summary>A war policy runs (externally driven, or the server's).</summary>
    private bool PolicyOn=>warPolicy is not null||factionWars is not null;
    /// <summary>The server's faction wars are on but their world is not read yet: the write is left for a later dispatch (ticks catch up).</summary>
    /// <summary>
    /// S3 (coordinator review 1): the server's faction wars cannot give this write a policy copy yet: their world is still read, or the day's pass (or the
    /// day's tables after a restart) is being computed off the store, started here. The write leaves every policy hook alone (no tick, no seed, no
    /// credit) and the next dispatch tries again; nothing heavy ever runs under the store's lock. Always false with the switch off.
    /// </summary>
    private bool Blocked(Snapshot current,DatabaseState state)=>factionWars is {} host&&!host.Available(state,current.Systems,Now,options);
    /// <summary>BGS writes that need the policy wait now (see <see cref="Blocked"/>); false whenever the switch is off.</summary>
    internal bool Waiting(DatabaseState state)
    {
        if(factionWars is null)return false;
        try{return Blocked(Sync(state),state);}
        catch(Exception error)when(error is not OutOfMemoryException){OfflineDiagnostics.Current?.Write("warning","economy","factionwars.wait.failed","The faction-wars readiness check failed.",exception:error);return true;}
    }
    /// <summary>Test seam: a system whose tick should throw (null: never).</summary>
    internal Func<ulong,bool>? FailTick{get;set;}
    /// <summary>The policy of this write: the externally driven one, else this write's own copy of the server's (opened at the first hook that needs it).</summary>
    private BgsWarPolicy? Policy(Work work)
    {
        if(warPolicy is not null)return warPolicy;
        if(factionWars is not {} host)return null;
        if(work.Fw is null)
        {
            // A system simulated before a restart outside the region joins the world: from its warm background baseline at once (already in memory), else
            // it is read on the world's own thread and joins at a later write (coordinator review 2: no shard read inside a transaction).
            List<(ulong,BgsSystemState)>? ask=null;
            foreach(var (address,state) in work.Systems)
                if(host.Missing(address))
                {
                    if(Warm(address) is {} warm)host.Include(warm,state);
                    else (ask??=[]).Add((address,state));
                }
            if(ask is not null)host.Request(ask);
        }
        return work.Fw??=host.Open(work.State,work.Systems,Now,options,work.Events)??throw new InvalidOperationException("The faction-wars world is not ready.");
    }
    /// <summary>S3: systems whose tick failed with a policy copy (the whole write was dropped), skipped until their next tick so the other systems advance.</summary>
    private readonly Dictionary<ulong,long> quarantined=[];
    private bool Quarantined(ulong address){lock(gate)return quarantined.TryGetValue(address,out var tick)&&TickNow(address)<=tick;}

    /// <param name="baseline">The raw pack system (no overlay) for seeding and expansion targets; null when the pack lacks it.</param>
    /// <param name="clock">Unix seconds.</param>
    internal NativeBgsServices(Func<ulong,SystemEconomy?> baseline,Func<FactionIndex?> index,Func<long> clock,BgsOptions? options=null)
    {
        this.options=options??BgsOptions.Default;this.options.Validate();
        this.baseline=baseline;this.index=index;this.clock=clock;
    }
    internal BgsOptions Options=>options;
    /// <summary>The live impact layer (server.json online.economy.liveImpact, set once at startup by the host); null: off. Its source is the live state schedule, built lazily.</summary>
    internal LiveImpactHost? Impact{get;set;}
    /// <summary>What the live impact layer needs from the host.</summary>
    internal sealed record LiveImpactHost(LiveImpactOptions Options,LiveStateOptions Live,Func<ILiveStateSource?> Source);
    /// <summary>The live impact gate of one state's ticks. Without the schedule or the pack (startup, a read error) a lane counts as busy: the start waits for the next tick.</summary>
    private LiveImpactGate? Gate(BgsSystemState state)=>Impact is not {} impact?null:new(impact.Options,impact.Live,(faction,lane,tick)=>
        impact.Source() is {} source&&Baseline(state.Address) is {} pack&&source.LaneFree(BgsModel.Apply(pack,state),faction,lane,tick));
    /// <summary>The warm baseline of a background system (<see cref="Background"/>), else null.</summary>
    private SystemEconomy? Warm(ulong address)
    {
        if(Background is not {} source)return null;
        foreach(var (system,pack) in source.Ready())if((system&SystemMask)==(address&SystemMask))return pack;
        return null;
    }
    /// <summary>A system's baseline for a tick-time read: the warm one of a background system, null for a background member not warm yet (no shard is read for
    /// it inside a transaction), else the pack's.</summary>
    private SystemEconomy? Baseline(ulong address)=>Warm(address) is {} warm?warm:Background?.Member(address)==true?null:baseline(address);
    /// <summary>The live impact record of one faction of a simulated system (null: none).</summary>
    /// <summary>News hooks (EDO_NEWS_HOOKS, set once at start by the host): each tick also publishes the factions' contract momentum (NativeNewsHooks.Momentum).</summary>
    internal bool NewsHooks{get;init;}
    /// <summary>Test seam: the momentum source (null: NativeNewsHooks.Momentum).</summary>
    internal Func<BgsSystemState,BgsSystemState,BgsOptions,IEnumerable<WorldEvent>>? MomentumSource{get;init;}
    /// <summary>Every state the live impact layer started, per simulated system and faction (the news hooks' GalNet stories; read from the published snapshot).</summary>
    internal IEnumerable<(ulong Address,string Faction,string Government,BgsHotState State)> HotStates()=>snapshot.Systems.Values.OrderBy(s=>s.Address)
        .SelectMany(s=>s.Factions.Where(f=>!f.Gone&&f.Impact?.States is {Count:>0}).SelectMany(f=>f.Impact!.States!.Select(h=>(s.Address,f.Name,f.Government,h))));
    internal BgsFactionImpact? ImpactOf(ulong address,string faction)=>snapshot.Systems.TryGetValue(address,out var state)?state.Factions.FirstOrDefault(f=>f.Name==faction&&!f.Gone)?.Impact:null;

    /// <summary>
    /// <see cref="Variable"/> "0"/"off"/"false" disables the simulation (null). <see cref="TickVariable"/> sets the tick window as "HH:MM-HH:MM"
    /// or one time "HH:MM" (UTC, uniform inside it; default 16:00-03:00 weighted by the measured hourly transitions, BgsOptions.TickHourWeights);
    /// an invalid value keeps the default (reported).
    /// </summary>
    internal static NativeBgsServices? FromEnvironment(Func<ulong,SystemEconomy?> baseline,Func<FactionIndex?> index,Func<long> clock,Func<string,string?>? variable=null,
        Func<ulong,bool>? excluded=null,Func<ulong,Func<string,bool>?>? held=null)
    {
        variable??=Environment.GetEnvironmentVariable;
        if(variable(Variable)?.Trim().ToLowerInvariant() is "0" or "off" or "false")return null;
        var options=BgsOptions.Default;
        if(variable(TickVariable) is {Length:>0} window)
        {
            if(ParseWindow(window) is var (start,length))options=options with{TickStartSeconds=start,TickWindowSeconds=length,TickHourWeights=null};
            else OfflineDiagnostics.Current?.Write("warning","economy","bgs.tick.invalid","EDO_BGS_TICK is not HH:MM or HH:MM-HH:MM; the default window is used.");
        }
        var wars=ParseFactionWars(variable(FactionWarsVariable));
        if(wars is null)OfflineDiagnostics.Current?.Write("warning","economy","factionwars.invalid","EDO_FACTION_WARS is not 0, 1 or 2; faction wars stay off.");
        else if(wars>0)OfflineDiagnostics.Current?.Write("info","economy","factionwars.switch","Faction wars are switched on (EDO_FACTION_WARS, a TEST switch).",
            new Dictionary<string,string?>{["mode"]=wars==2?"2 (tactical + strategic)":"1 (tactical)"});
        return new(baseline,index,clock,options){Excluded=excluded,Held=held,FactionWarsMode=wars??0,NewsHooks=NativeNewsHooks.EnabledFromValue(variable(NativeNewsHooks.Variable)),
            RetainOwners=variable(RetainOwnersVariable)?.Trim()=="1",
            InterventionsOn=InterventionsFromValue(variable(InterventionVariable))};
    }
    internal static (int Start,int Length)? ParseWindow(string text)
    {
        static int? Time(string value)=>TimeOnly.TryParseExact(value.Trim(),"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var time)
            ?time.Hour*3600+time.Minute*60:null;
        var parts=text.Split('-');
        if(parts.Length is 0 or >2||Time(parts[0]) is not {} start)return null;
        if(parts.Length==1)return (start,1);
        if(Time(parts[1]) is not {} end)return null;
        var length=(end-start+86400)%86400;
        return length==0?null:(start,length);
    }

    // ------------------------------------------------------------------ read API

    // The director reads the post-tick snapshot. Only BGS can start, resolve or award a conflict.
    internal bool ObservesSystem(ulong address)=>snapshot.Systems.ContainsKey(address);
    internal IEnumerable<DirectorWar> ActiveDirectorWars()
    {
        foreach(var system in snapshot.Systems.Values)
            foreach(var c in system.Conflicts)
                if(c.Phase==BgsModel.Active&&c.Type is BgsModel.War or BgsModel.CivilWar)
                    yield return new(WorldEventLog.Id("war",system.Address,c.Type,c.A,c.B,c.Start),system.Address,c.A,c.B,c.Fought,c.WonA,c.WonB,
                        system.Factions.FirstOrDefault(f=>f.Name==system.Controller)?.Allegiance??"");
    }

    /// <summary>The persisted state of a system as served (null: the system is the pack snapshot). For the market model and diagnostics.</summary>
    internal BgsSystemView? Read(ulong address)=>snapshot.Systems.TryGetValue(address,out var state)?BgsModel.View(state,options):null;
    /// <summary>Every simulated system's view (the news generator reads faction-wide conflicts and expansions; NEWS-STATS.md).</summary>
    internal IReadOnlyList<BgsSystemView> Views()=>snapshot.Systems.Values.Select(state=>BgsModel.View(state,options)).ToArray();
    /// <summary>The state version a document of this system is built from (0: no state).</summary>
    internal long Version(ulong address)
    {
        var current=snapshot;
        return current.Systems.TryGetValue(address,out var state)?state.Version:Ownership(current,address)?.Version??0;
    }
    /// <summary>The pack system with its BGS state applied (unchanged without one).</summary>
    internal SystemEconomy Apply(SystemEconomy system)
    {
        var current=snapshot;
        if(current.Systems.TryGetValue(system.Address,out var state))return BgsModel.Apply(system,state);
        if(Ownership(current,system.Address) is not {} row||BgsModel.Seed(system,0) is not {} cold)return system;
        RestoreOwnership(cold,row);
        return BgsModel.Apply(system,cold);
    }

    // ------------------------------------------------------------------ writes (inside a StateStore transaction)

    private sealed class Work(Snapshot from,DatabaseState state)
    {
        /// <summary>The state of this transaction (the faction-wars copy is loaded from its maps and written back into them).</summary>
        internal DatabaseState State=>state;
        internal Snapshot Prior=>from;
        /// <summary>This write's copy of the server's faction-war policy (S3, spec 10.1): null until a hook needs it; written by Commit, dropped otherwise.</summary>
        internal Economy.FactionWars.FactionWarPolicy? Fw;
        /// <summary>World events of this work (NEWS-STATS.md section 5): per tick, per seed and per expansion arrival; published by Commit.</summary>
        internal readonly List<WorldEvent> Events=[];
        internal readonly Dictionary<ulong,BgsSystemState> Systems=new(from.Systems);
        internal readonly HashSet<ulong> Dirty=[];
        internal readonly HashSet<ulong> Invalid=new(from.Invalid);
        /// <summary>The intervention map as published (never mutated) and this write's own copy (<see cref="NativeBgsServices.EditInterventions"/>, written by Commit).</summary>
        internal readonly InterventionState? StoredInterventions=from.Interventions;
        internal InterventionState? Interventions;
        /// <summary>Intervention ends this write decided (placement outcomes): applied to the records by Commit before it reconciles the rest.</summary>
        internal readonly Dictionary<string,(string Phase,string Outcome,long Tick)> Ends=new(StringComparer.Ordinal);
        /// <summary>A private copy of a published state (published states are never mutated).</summary>
        internal BgsSystemState? Edit(ulong address)
        {
            if(!Systems.TryGetValue(address,out var state))return null;
            if(Dirty.Add(address))Systems[address]=state=BgsModel.Clone(state);
            return state;
        }
    }

    /// <summary>The published snapshot, or the state's entries parsed again when another writer (or a failed commit) left another revision.</summary>
    private Snapshot Sync(DatabaseState state)
    {
        var current=snapshot;
        var revision=state.BgsRevision??"";
        if(current.Revision==revision)return current;
        var systems=new Dictionary<ulong,BgsSystemState>();var invalid=new HashSet<ulong>();
        foreach(var (key,value) in state.Bgs??[])
        {
            if(!ulong.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address==0||address>SystemMask){Report(0,key);continue;}
            try{systems[address]=BgsModel.Deserialize(System.Text.Encoding.UTF8.GetBytes(value.GetRawText()),address);}
            catch(Exception error)when(error is InvalidDataException or InvalidOperationException){invalid.Add(address);Report(address,key,error);}
        }
        snapshot=new(revision,systems,invalid,FactionWarsMode==0&&Staged(systems.Values),ReadInterventions(state),systems.Values.Any(DirectedTimers),state.BgsOwnership);
        Notify(null);
        return snapshot;
    }
    /// <summary>Tells the listeners which systems changed (null: all of them); a listener's failure never fails the BGS write.</summary>
    private void Notify(IEnumerable<ulong>? systems)
    {
        try
        {
            if(systems is null)Reloaded?.Invoke();
            else if(Changed is {} changed)foreach(var system in systems)changed(system);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","economy","bgs.listener.failed","A listener of BGS changes failed; the BGS state is written.",exception:error);}
    }
    private void Report(ulong address,string key,Exception? error=null)
    {
        lock(gate)if(!reported.Add(address))return;
        OfflineDiagnostics.Current?.Write("warning","economy","bgs.state.invalid","A BGS state entry is invalid; the system is served as the pack snapshot and the entry is kept.",
            new Dictionary<string,string?>{["system"]=key},error);
    }
    private void Commit(DatabaseState state,Work work)
    {
        // Interventions (spec 3.2): the records follow this write's timers and placements, and their sources stay pinned, before anything is written.
        Reconcile(work);
        if(work.Dirty.Count==0&&work.Fw is null&&work.Interventions is null)return;
        // Compute the eviction set and any compact ownership rows before changing the transaction's maps.
        ulong[] evicted=[];
        if(work.Systems.Count>options.MaximumSystems)
        {
            var pinned=PinnedSources(work);
            evicted=work.Systems.Values.Where(s=>!pinned.Contains(s.Address)).OrderBy(s=>s.Seen).ThenBy(s=>s.Address)
                .Take(work.Systems.Count-options.MaximumSystems).Select(s=>s.Address).ToArray();
        }
        var ownership=RetainedOwnership(work,evicted);
        // S3 (spec 10.1 point 1): the policy copy of this write is written in the same transaction as the BGS map, under the same revision.
        if(work.Fw is {} fw)
        {
            work.Events.AddRange(fw.DrainEvents());
            factionWars!.Write(state,fw);
        }
        var map=new Dictionary<string,JsonElement>(state.Bgs??[],StringComparer.Ordinal);
        foreach(var address in work.Dirty)
        {
            var key=address.ToString(CultureInfo.InvariantCulture);
            if(!work.Systems.TryGetValue(address,out var system)){map.Remove(key);continue;}
            using var document=JsonDocument.Parse(BgsModel.Serialize(system));
            map[key]=document.RootElement.Clone();
        }
        // Eviction (POLICY): beyond the bound, the least recently seen states go. Invalid entries stay.
        // The source of a running intervention is never evicted (T1): its timer and ready flag would be lost.
        foreach(var gone in evicted)
        {
            work.Systems.Remove(gone);map.Remove(Text(gone));work.Dirty.Add(gone);
        }
        if(work.Interventions is {} interventions)
        {
            using var document=JsonDocument.Parse(InterventionModel.Serialize(interventions));
            state.Interventions=document.RootElement.Clone();
        }
        // World events (NEWS-STATS.md section 5) of this write, in its transaction (the log is derived; a failure to publish never fails the
        // BGS write). Ids name the occurrence, so a tick repeated after a failed commit publishes nothing new.
        try
        {
            var sink=WorldEventLog.Sink(state);
            foreach(var item in work.Events)sink.Publish(item);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","news","world.event.bgs.failed","BGS world events could not be published; the BGS state is written.",exception:error);}
        var revision=Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
        state.Bgs=map;state.BgsOwnership=ownership;state.BgsRevision=revision;
        snapshot=new(revision,work.Systems,work.Invalid,FactionWarsMode==0&&Staged(work.Systems.Values),work.Interventions??work.StoredInterventions,
            work.Systems.Values.Any(DirectedTimers),ownership);
        Notify(work.Dirty);
    }
    private long Now=>clock();
    private long TickNow(ulong address)=>BgsModel.TickOf(address,Now,options);

    /// <summary>A new state for a pack system (null: no pack data, no simulated faction, or an invalid entry is kept for it). <paramref name="given"/>: the
    /// system's baseline already read (a warm background system), so the pack is not read.</summary>
    private BgsSystemState? Seed(Work work,ulong address,SystemEconomy? given=null)
    {
        if(address==0||address>SystemMask||work.Invalid.Contains(address))return null;
        if(work.Systems.TryGetValue(address,out _))return work.Edit(address);
        if(Excluded?.Invoke(address)==true||(given??baseline(address)) is not {} pack)return null;
        var factions=index();
        var controller=pack.ControllingFaction?.Name??"";
        // Native = homed here by the galaxy faction index; without one (or for names it lacks) only the controller (POLICY).
        var policy=Policy(work);
        var row=Ownership(work.Prior,address);
        var seeded=BgsModel.Seed(pack,TickNow(address),name=>factions?.Find(name) is {} entry?entry.Home==address:name==controller,options,Now,row is null?policy:null);
        if(seeded is null)return null;
        if(row is not null)
        {
            RestoreOwnership(seeded,row);
            seeded.Version++;
            // A newer strategic result takes precedence over the last tactical owner.
            policy?.Seeded(seeded,Now,options);
        }
        work.Systems[address]=seeded;work.Dirty.Add(address);
        work.Events.AddRange(WorldEventSources.Bgs(null,seeded,options));
        factionWars?.Include(pack,seeded);
        return seeded;
    }
    /// <summary>A conflict carries faction-war stage fields (sg sd oa ob ca cb hp os ig).</summary>
    private static bool Staged(BgsConflict c)=>c.Stage is not null||c.StageDay!=0||c.OpenA!=0||c.OpenB!=0||c.CommitA!=0||c.CommitB!=0||c.Hot||c.OneSided||c.Ignited;
    private static bool Staged(IEnumerable<BgsSystemState> systems)=>systems.Any(s=>s.Conflicts.Any(Staged));
    /// <summary>
    /// S3 P10 rollback: with EDO_FACTION_WARS off, the stage fields a policy left on conflicts are stripped once (the first write after the start with the
    /// switch off): the flat BGS then serves its own rules again. A state that never ran the policy has none, so nothing is written (byte-identical off).
    /// The faction-wars maps are left as they are (the flat BGS never reads them).
    /// </summary>
    private void Strip(Work work)
    {
        var count=0;
        foreach(var address in work.Systems.Where(x=>x.Value.Conflicts.Any(Staged)).Select(x=>x.Key).ToArray())
            foreach(var c in work.Edit(address)!.Conflicts.Where(Staged))
            {c.Stage=null;c.StageDay=0;c.OpenA=c.OpenB=0;c.CommitA=c.CommitB=0;c.Hot=c.OneSided=c.Ignited=false;count++;}
        OfflineDiagnostics.Current?.Write("info","economy","factionwars.stripped","Faction-war stage fields were stripped from the BGS (EDO_FACTION_WARS is off).",
            new Dictionary<string,string?>{["conflicts"]=count.ToString(CultureInfo.InvariantCulture),["systems"]=work.Dirty.Count.ToString(CultureInfo.InvariantCulture)});
    }
    /// <summary>Releases overridden conflicts and runs the due ticks of one state; the expansions that ended are added to <paramref name="ended"/>.</summary>
    private void Tick(Work work,BgsSystemState state,List<BgsExpansion> ended)
    {
        BgsModel.StampWars(state,Now);
        var held=Held?.Invoke(state.Address);
        // A released pair changes the document now: its stamp moves too (at least one second, never past now), so clients refetch.
        if(held is not null&&BgsModel.Release(state,held))
            state.Stamp=Math.Min(Now,Math.Max(state.Stamp+1,BgsModel.TickUnix(state.Address,state.Tick,options)));
        // The server's policy copy is opened only when a tick is due (a write that ticks nothing never loads it).
        var policy=TickNow(state.Address)>state.Tick?Policy(work):warPolicy;
        // Each tick that changed the system is diffed on its own, so a conflict that starts and ends inside a catch-up is still news.
        ended.AddRange(BgsModel.Advance(state,TickNow(state.Address),options,held,(prior,after)=>
        {
            work.Events.AddRange(WorldEventSources.Bgs(prior,after,options));
            // The news is derived: a hook that throws is logged and never aborts the tick or its write.
            if(NewsHooks)
                try{work.Events.AddRange((MomentumSource??NativeNewsHooks.Momentum)(prior,after,options).ToArray());}
                catch(Exception error)when(error is not OutOfMemoryException)
                {OfflineDiagnostics.Current?.Write("warning","news","world.event.hooks.failed","Contract momentum could not be written as news; the BGS tick is unaffected.",exception:error);}
        },Gate(state),policy).Expansions);
        // Faction-war news: the policy's stories join this write's world events (ahead of the commit, in tick order).
        if(policy is Economy.FactionWars.FactionWarPolicy news)work.Events.AddRange(news.DrainEvents());
    }
    /// <summary>True when the state has a due tick, a war without a start time (stamped once, by the first dispatch after the upgrade) or a simulated conflict an override now decides.</summary>
    private bool Due(BgsSystemState state)=>TickNow(state.Address)>state.Tick||BgsModel.HasUnstampedWar(state)
        ||Held?.Invoke(state.Address) is {} held&&state.Conflicts.Any(c=>held(c.A)||held(c.B));
    /// <summary>Places every ended expansion in a stable order (source, faction); expansions that end while a target catches up join the queue.</summary>
    private void PlaceAll(Work work,List<BgsExpansion> ended)
    {
        for(var guard=0;ended.Count>0&&guard<64;guard++)
        {
            var next=ended.OrderBy(e=>e.Source).ThenBy(e=>e.Faction,StringComparer.Ordinal).ThenBy(e=>e.Tick).First();
            ended.Remove(next);
            if(next.Target!=0)PlaceIntervention(work,next,ended);else Place(work,next,ended);
        }
        if(ended.Count>0)OfflineDiagnostics.Current?.Write("warning","economy","bgs.expansion.dropped","Expansions beyond the placement bound were not placed.",
            new Dictionary<string,string?>{["count"]=ended.Count.ToString(CultureInfo.InvariantCulture)});
    }
    /// <summary>
    /// Expansion target (PUBLIC priority, first rule only): the nearest system within <see cref="BgsOptions.ExpansionRangeLy"/> from the faction
    /// index's homes around the source with fewer than 7 factions and without the faction; at most a few candidates are read. No index or no
    /// candidate: the expansion only taxes the source (logged). Invasions of 7-faction systems and retreated-system preference are UNKNOWN here.
    /// </summary>
    private void Place(Work work,BgsExpansion expansion,List<BgsExpansion> ended)
    {
        var placed=false;
        try
        {
            // A background source (EDO_BGS_BACKGROUND) reads no pack shard here: its own warm baseline gives the origin (a member not warm yet places nothing),
            // and only warm background systems (or systems already simulated) are targets.
            var member=Background?.Member(expansion.Source)==true;
            if(index() is {} factions&&Baseline(expansion.Source)?.Coords is {} origin)
            {
                var candidates=factions.Near(origin,options.ExpansionRangeLy).Where(e=>e.Home!=expansion.Source&&e.HomeCoords is not null)
                    .Select(e=>(e.Home,Distance:Distance(origin,e.HomeCoords!.Value))).DistinctBy(e=>e.Home).OrderBy(e=>e.Distance).ThenBy(e=>e.Home)
                    .Take(MaximumExpansionCandidates).ToArray();
                foreach(var (home,_) in candidates)
                {
                    // A target a running intervention reserved (I-7) is skipped by natural expansions.
                    if(Reserved(work,home))continue;
                    var given=member?Warm(home):null;
                    if(member&&given is null&&!work.Systems.ContainsKey(home))continue;
                    // Faction wars (harness only until S3): an expansion never seeds a system that is not simulated yet; the strategic layer carries it.
                    if(PolicyOn&&given is null&&!work.Systems.ContainsKey(home))continue;
                    var target=Seed(work,home,given);
                    if(target is null)continue;
                    Tick(work,target,ended);
                    var prior=BgsModel.Clone(target);
                    if(!BgsModel.Arrive(target,expansion,options,Now))continue;
                    work.Events.AddRange(WorldEventSources.Bgs(prior,target,options));
                    target.Seen=Math.Max(target.Seen,target.Tick);placed=true;
                    OfflineDiagnostics.Current?.Write("info","economy","bgs.expansion","A faction expanded into a nearby system.",new Dictionary<string,string?>
                        {["source"]=Text(expansion.Source),["target"]=Text(home)});
                    break;
                }
            }
        }
        catch(Exception error)when(error is InvalidDataException or IOException or UnauthorizedAccessException)
        {OfflineDiagnostics.Current?.Write("warning","economy","bgs.expansion.failed","An expansion target could not be read.",exception:error);}
        if(!placed&&PolicyOn&&index() is {} near&&Baseline(expansion.Source)?.Coords is {} from)
            placed=Policy(work)!.PlaceStrategic(expansion,near.Near(from,options.ExpansionRangeLy).Where(e=>e.Home!=expansion.Source&&e.HomeCoords is not null)
                .Select(e=>(e.Home,Distance:Distance(from,e.HomeCoords!.Value))).DistinctBy(e=>e.Home).OrderBy(e=>e.Distance).ThenBy(e=>e.Home)
                .Take(MaximumExpansionCandidates).Select(e=>e.Home).ToArray());
        if(!placed)OfflineDiagnostics.Current?.Write("info","economy","bgs.expansion.untargeted","An expansion ended without a target system.",
            new Dictionary<string,string?>{["source"]=Text(expansion.Source)});
    }
    private static double Distance((double X,double Y,double Z) a,(double X,double Y,double Z) b)=>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y)+(a.Z-b.Z)*(a.Z-b.Z));
    private static string Text(ulong value)=>value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Dispatch pre-pass: seeds <paramref name="visit"/> (the commander's current system; 0 = none) and runs every persisted system's due ticks.
    /// Never throws: a failure is logged and the dispatch continues with the published state.
    /// </summary>
    internal void Advance(DatabaseState state,ulong visit)
    {
        try
        {
            var current=Sync(state);
            var background=BackgroundDue(current);
            // Fast path (every dispatch): nothing to seed, nothing due, the visit already marked seen.
            var visitDone=visit==0||current.Invalid.Contains(visit)||(current.Systems.TryGetValue(visit,out var known)?known.Seen>=known.Tick:Unseedable(visit));
            if(visitDone&&background.Count==0&&!current.Staged&&!(current.Directed&&!InterventionsOn)&&!OrphanedRecords(current)&&!current.Systems.Values.Any(Due))return;
            if(Blocked(current,state))return;
            var work=new Work(current,state);
            if(current.Staged)Strip(work);
            if(current.Directed&&!InterventionsOn)StripInterventions(work);
            if(visit!=0&&!work.Systems.ContainsKey(visit))
            {
                if(Seed(work,visit) is {} seeded)seeded.Seen=seeded.Tick;
                else lock(gate){if(unseedable.Count>=1024)unseedable.Clear();unseedable.Add(visit);}
            }
            foreach(var (address,pack) in background)
            {
                if(work.Systems.ContainsKey(address))continue;
                if(Seed(work,address,pack) is {} seeded)seeded.Seen=seeded.Tick;
                else lock(gate){if(unseedable.Count>=1024)unseedable.Clear();unseedable.Add(address);}
            }
            var ended=new List<BgsExpansion>();
            HashSet<ulong>? warm=null;
            foreach(var address in work.Systems.Keys.ToArray())
            {
                if(!work.Systems.TryGetValue(address,out var existing)||!Due(existing)||factionWars is not null&&Quarantined(address))continue;
                // One system that fails to tick keeps its published state; the others still advance.
                var mark=ended.Count;var events=work.Events.Count;
                try
                {
                    var ticked=work.Edit(address)!;
                    if(FailTick?.Invoke(address)==true)throw new InvalidOperationException("Test seam: this system's tick fails.");
                    Tick(work,ticked,ended);
                    // A warm background system counts as seen at every tick: the oldest-seen eviction then takes the untouched visited systems first.
                    if(Background is {} source&&(warm??=source.Ready().Select(r=>r.Address&SystemMask).ToHashSet()).Contains(address))ticked.Seen=Math.Max(ticked.Seen,ticked.Tick);
                }
                catch(Exception error)when(error is not OutOfMemoryException)
                {
                    // S3: the policy copy already holds this system's partial effects; the whole write is dropped (nothing commits). The system is skipped until
                    // its next tick, so the next dispatch advances the others (as the flat path keeps one failing system's published state).
                    if(work.Fw is not null)
                    {
                        lock(gate){if(quarantined.Count>=1024)quarantined.Clear();quarantined[address]=TickNow(address);}
                        OfflineDiagnostics.Current?.Write("warning","economy","factionwars.tick.failed","One system's tick failed with faction wars on; the write is dropped and the system waits for its next tick.",
                            new Dictionary<string,string?>{["system"]=Text(address)},error);
                        throw;
                    }
                    ended.RemoveRange(mark,ended.Count-mark);work.Events.RemoveRange(events,work.Events.Count-events);
                    if(current.Systems.TryGetValue(address,out var published))work.Systems[address]=published;else work.Systems.Remove(address);
                    work.Dirty.Remove(address);
                    OfflineDiagnostics.Current?.Write("warning","economy","bgs.tick.failed","One system's BGS tick failed; it keeps its published state.",
                        new Dictionary<string,string?>{["system"]=Text(address)},error);
                }
            }
            PlaceAll(work,ended);
            if(visit!=0&&work.Systems.TryGetValue(visit,out var here)&&here.Seen<here.Tick)work.Edit(visit)!.Seen=here.Tick;
            Commit(state,work);
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","economy","bgs.advance.failed","The BGS pre-pass failed; documents keep the published state.",exception:error);}
    }

    private bool Unseedable(ulong address){lock(gate)return unseedable.Contains(address);}
    /// <summary>The warm background systems this dispatch seeds (<see cref="Background"/>): not yet persisted, not invalid, not known unseedable; at most
    /// <see cref="BackgroundSeedsPerDispatch"/>, and none once the persisted systems reach <see cref="BackgroundShare"/> of the maximum. Empty when off.</summary>
    private List<(ulong Address,SystemEconomy Baseline)> BackgroundDue(Snapshot current)
    {
        var due=new List<(ulong,SystemEconomy)>();
        if(Background is not {} source)return due;
        var room=Math.Min(BackgroundSeedsPerDispatch,(int)(options.MaximumSystems*BackgroundShare)-current.Systems.Count);
        if(room<=0)return due;
        foreach(var (system,pack) in source.Ready())
        {
            var address=system&SystemMask;
            if(address==0||current.Systems.ContainsKey(address)||current.Invalid.Contains(address)||Unseedable(address)||due.Any(d=>d.Item1==address))continue;
            due.Add((address,pack));
            if(due.Count>=room)break;
        }
        return due;
    }

    /// <summary>
    /// First run of the world-event log: the conflicts and expansion/retreat timers every persisted system already has are announced as if
    /// the systems were newly seeded (their own ids and tick times), so news does not go blank after the upgrade.
    /// </summary>
    internal void Backfill(DatabaseState state,IWorldEventSink sink)
    {
        foreach(var system in Sync(state).Systems.Values.OrderBy(value=>value.Address))
            foreach(var item in WorldEventSources.Bgs(null,system,options))sink.Publish(item);
    }

    /// <summary>Records one player effect for the next tick of <paramref name="system"/> (seeded first, advanced to now). Never throws.</summary>
    /// <param name="commander">The account whose action it was ("" none): with faction wars on, its war credit (owner FW-D40) is kept under the commander's key.</param>
    internal void Record(DatabaseState state,ulong system,string faction,BgsEffect effect,double amount,string commander="")
    {
        if(faction.Length==0||!double.IsFinite(amount)||amount<=0)return;
        try
        {
            var current=Sync(state);
            var work=new Work(current,state);
            if(Blocked(current,state))
            {
                // The policy waits (world or day being prepared): the effect is kept on a system already simulated, for its next tick; no tick, no seed and
                // no war credit now.
                if(work.Edit(system&SystemMask) is not {} held)return;
                BgsModel.Add(held,faction,effect,amount);
                Commit(state,work);
                return;
            }
            if(Seed(work,system&SystemMask) is not {} target)return;
            var ended=new List<BgsExpansion>();
            Tick(work,target,ended);
            PlaceAll(work,ended);
            BgsModel.Add(target,faction,effect,amount);
            if(commander.Length>0&&factionWars is not null)Credit(work,target,faction,effect,amount,commander);
            target.Seen=target.Tick;
            Commit(state,work);
            OfflineDiagnostics.Current?.Write("debug","economy","bgs.effect","A player effect was recorded for the next tick.",new Dictionary<string,string?>
                {["system"]=Text(system&SystemMask),["effect"]=effect.ToString(),["amount"]=amount.ToString("R",CultureInfo.InvariantCulture)});
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","economy","bgs.effect.failed","A BGS player effect could not be recorded; the route is unaffected.",exception:error);}
    }

    /// <summary>
    /// S3 P6 (owner FW-D40): a commander's contribution to a side of a staged war of this system (a ship war kill, a ground kill, a won ground zone, a
    /// combat mission), weighted like the policy's own opening and war-day scores (6.1); the opening part only in Opening. The policy stores the
    /// commander's key only (<see cref="NativeFactionWars.Key"/>) and resolves the name when a hero beat is written. Not at war: nothing.
    /// </summary>
    private void Credit(Work work,BgsSystemState s,string side,BgsEffect effect,double amount,string commander)
    {
        var o=factionWars!.Options;
        var (opening,primary)=effect switch
        {
            BgsEffect.WarKill=>(o.OpeningKill*amount,0.1*amount),
            BgsEffect.GroundKill=>(0,0.025*amount),
            BgsEffect.GroundZone=>(o.OpeningGroundZone*amount,BgsModel.GroundZoneScore*amount),
            BgsEffect.CombatMission=>(o.OpeningMission*amount,o.DayMission*amount),
            _=>(0d,0d),
        };
        if(opening<=0&&primary<=0)return;
        var war=s.Conflicts.FirstOrDefault(c=>c.Type is BgsModel.War or BgsModel.CivilWar&&c.Stage is Economy.FactionWars.WarProgress.Opening or Economy.FactionWars.WarProgress.Escalation&&(c.A==side||c.B==side));
        if(war is null||Policy(work) is not Economy.FactionWars.FactionWarPolicy fw)return;
        var key=NativeFactionWars.Key(commander);
        fw.Credit(s.Address,side,key,war.Stage==Economy.FactionWars.WarProgress.Opening?opening:0,primary);
        fw.Fought(key,side,fw.PassTick==long.MinValue?NativeFactionWars.PassTick(Now,options):fw.PassTick);
    }

    // ------------------------------------------------------------------ ground conflict zones (ONF-20, owner MOD, POLICY)

    /// <summary>
    /// An ended ground conflict-zone run at a settlement (GROUND-CONFLICT-ZONES.md "Settlement capture"): the winner gets one zone of war-day score
    /// (<see cref="BgsEffect.GroundZone"/>) and one capture point at the settlement (<see cref="BgsModel.Point"/>; the run counts once per
    /// settlement). A hold that changes the holder, the owner or the secured flag moves the document stamp (one second past the last, never past
    /// now) so the client refetches the document, and the capture's world event is published with the write. Null when nothing was counted (no
    /// BGS state for the system, an invalid entry, a repeated run) or the write failed; never throws.
    /// </summary>
    /// <param name="side">The commander's side (the run's awarding faction) and <paramref name="enemy"/> its opponent, by name.</param>
    /// <param name="owner">The settlement owner's name from the served document (used only when the settlement is not a BGS asset).</param>
    internal BgsSettlementPoint? ZoneEnded(DatabaseState state,ulong system,string run,ulong market,string winner,string loser,string side,string enemy,long time,string owner="",string commander="")
    {
        if(winner.Length==0||loser.Length==0||market==0)return null;
        try
        {
            var current=Sync(state);
            var work=new Work(current,state);
            if(Blocked(current,state))return null;
            var address=system&SystemMask;
            if(Seed(work,address) is not {} target)
            {
                OfflineDiagnostics.Current?.Write("info","economy","bgs.settlement.unsimulated","A ground zone ended in a system without BGS state; no capture point is kept.",
                    new Dictionary<string,string?>{["system"]=Text(address)});
                return null;
            }
            var ended=new List<BgsExpansion>();
            Tick(work,target,ended);
            PlaceAll(work,ended);
            var prior=BgsModel.Clone(target);var version=target.Version;
            var point=BgsModel.Point(target,market,winner,loser,time,winner==side?BgsModel.CauseMercenary:BgsModel.CauseRetaken,options,run,side,enemy,owner);
            if(point is not null)
            {
                BgsModel.Add(target,winner,BgsEffect.GroundZone,1);
                // S3 P6: the commander's won zone counts for the side they fought for (a lost run credits nothing).
                if(commander.Length>0&&factionWars is not null&&winner==side)Credit(work,target,side,BgsEffect.GroundZone,1,commander);
                if(target.Version!=version)target.Stamp=Math.Min(Now,Math.Max(target.Stamp+1,BgsModel.TickUnix(target.Address,target.Tick,options)));
                work.Events.AddRange(WorldEventSources.Bgs(prior,target,options));
                OfflineDiagnostics.Current?.Write("info","economy",point.Captured?"bgs.settlement.captured":point.Held?"bgs.settlement.held":"bgs.settlement.point",
                    "A ground zone gave its winner a settlement capture point.",new Dictionary<string,string?>{["system"]=Text(address),["market"]=Text(market),
                        ["points"]=point.Points.ToString(CultureInfo.InvariantCulture),["secured"]=point.Secured?"1":"0"});
            }
            target.Seen=target.Tick;
            Commit(state,work);
            return point;
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {
            OfflineDiagnostics.Current?.Write("warning","economy","bgs.settlement.failed","A settlement capture point could not be recorded.",exception:error);
            return null;
        }
    }

    // ------------------------------------------------------------------ missions (UDP path)

    /// <summary>Mission influence effect → levels (POLICY): the captured option influence values 0.66 … 5.94 map to + … +++++ (5.94 = 5, at least 1).</summary>
    internal static double Levels(double influence)=>Math.Clamp(Math.Round(Math.Abs(influence)*5/5.94,MidpointRounding.AwayFromZero),1,5);
    /// <summary>Queued by the mission business with liveImpact (<see cref="INativeMissionWorld.Impact"/>); drained by <see cref="Drain"/>.</summary>
    internal void QueueImpact(ulong system,ulong faction,double economy,double security)
    {
        lock(gate)if(queuedImpact.Count<MaximumQueuedEffects)queuedImpact.Add((system,faction,economy,security));
    }
    /// <summary>Queued by the mission business with liveImpact (<see cref="INativeMissionWorld.Relief"/>); drained by <see cref="Drain"/>.</summary>
    internal void QueueRelief(ulong system,ulong faction,string commodity,int units)
    {
        lock(gate)if(queuedRelief.Count<MaximumQueuedEffects)queuedRelief.Add((system,faction,commodity,units));
    }
    /// <summary>
    /// Goods reached a faction (a mission hand-in or a market sale) with liveImpact on: an active crisis of that faction whose need covers the goods' category is shortened
    /// (<see cref="LiveImpact.Relieve"/>). Reads the system's live phases, so it costs one schedule evaluation per delivery. Never throws.
    /// </summary>
    internal void Relieve(DatabaseState state,ulong system,string faction,string category,int units)
    {
        if(Impact is not {} impact||faction.Length==0||category.Length==0||units<=0)return;
        try
        {
            var current=Sync(state);
            var work=new Work(current,state);
            if(Blocked(current,state))return;
            var address=system&SystemMask;
            if(Seed(work,address) is not {} target)return;
            var ended=new List<BgsExpansion>();
            Tick(work,target,ended);
            PlaceAll(work,ended);
            if(impact.Source() is not {} source||baseline(address) is not {} pack)return;
            var relieved=false;
            foreach(var phase in source.Phases(BgsModel.Apply(pack,target),BgsModel.TickUnix(address,target.Tick,options)))
                if(phase.Faction==faction&&phase.Phase==BgsModel.Active&&LiveImpact.Crisis(phase.Code)&&StateNeeds.Need([phase.Code],category)>1)
                    relieved|=LiveImpact.Relieve(target,faction,phase.Code,phase.FromTick,phase.UntilTick,target.Tick,units,impact.Options);
            if(!relieved)return;
            target.Seen=target.Tick;
            Commit(state,work);
            OfflineDiagnostics.Current?.Write("debug","economy","bgs.relief","Delivered goods shortened a crisis.",new Dictionary<string,string?>{["system"]=Text(address),["units"]=units.ToString(CultureInfo.InvariantCulture)});
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","economy","bgs.relief.failed","Crisis relief could not be recorded; the delivery is unaffected.",exception:error);}
    }
    /// <summary>Queued by the mission business inside its transaction (<see cref="INativeMissionWorld.Influence"/>); drained by <see cref="Drain"/>.</summary>
    internal void Queue(ulong system,ulong faction,double influence,bool combat,bool failed)=>Queue(system,faction,influence,combat,failed,"");
    /// <param name="commander">The account of the mission's commander (S3 P6 war credit; "" none).</param>
    internal void Queue(ulong system,ulong faction,double influence,bool combat,bool failed,string commander)
    {
        lock(gate)if(queued.Count<MaximumQueuedEffects)queued.Add((system,faction,influence,combat,failed,commander));
    }
    /// <summary>
    /// Records the queued mission effects into <paramref name="state"/> (called at the end of the missions transaction; a throwing call discards
    /// the state, and the queue is emptied either way). Faction ids are resolved to names through the served faction table of their system.
    /// A turn-in adds its levels (combat families count as combat missions); a negative turn-in (assassination target) and a failure count as failed.
    /// </summary>
    internal void Drain(DatabaseState state,Func<ulong,IReadOnlyList<StarsystemFaction>?> factions)
    {
        (ulong System,ulong Faction,double Influence,bool Combat,bool Failed,string Commander)[] items;
        (ulong System,ulong Faction,double Economy,double Security)[] impacts;
        (ulong System,ulong Faction,string Commodity,int Units)[] reliefs;
        lock(gate){items=queued.ToArray();queued.Clear();impacts=queuedImpact.ToArray();queuedImpact.Clear();reliefs=queuedRelief.ToArray();queuedRelief.Clear();}
        string? Name(ulong system,ulong faction)
        {
            try{return factions(system&SystemMask)?.FirstOrDefault(f=>f.Id==faction)?.Name;}
            catch(Exception error)when(error is not OutOfMemoryException)
            {OfflineDiagnostics.Current?.Write("warning","economy","bgs.effect.failed","A mission faction could not be resolved.",exception:error);return null;}
        }
        foreach(var (system,faction,economy,security) in impacts)
        {
            if(Name(system,faction) is not {} name)continue;
            if(economy>0)Record(state,system,name,BgsEffect.EconomyUp,economy);else if(economy<0)Record(state,system,name,BgsEffect.EconomyDown,-economy);
            if(security>0)Record(state,system,name,BgsEffect.SecurityUp,security);else if(security<0)Record(state,system,name,BgsEffect.SecurityDown,-security);
        }
        foreach(var (system,faction,commodity,units) in reliefs)
            if(Name(system,faction) is {} name)Relieve(state,system,name,NativeMissionCommodities.Category(commodity),units);
        foreach(var (system,faction,influence,combat,failed,commander) in items)
        {
            var name=Name(system,faction);
            if(name is null)continue;
            if(failed)Record(state,system,name,BgsEffect.MissionFailed,1);
            else if(influence<0)Record(state,system,name,BgsEffect.MissionFailed,Levels(influence));
            else if(influence>0)Record(state,system,name,combat?BgsEffect.CombatMission:BgsEffect.Mission,Levels(influence),commander);
        }
    }

    // ------------------------------------------------------------------ HTTP route hooks

    /// <summary>State captured before a hooked route runs: the voucher rows, the balance, and whether a crime/commit uid was already recorded.</summary>
    /// <param name="ZoneRun">The commander's ground-zone record (run key, kills) before the route: a kill that advanced a run is a zone kill (ONF-20).</param>
    /// <param name="Vouchers">Each row's awarding faction, type, value, AX part and issuing system (<see cref="NativeCombatServices.IssuerSystem"/>).</param>
    internal sealed record Mark(IReadOnlyList<(ulong Faction,string Type,long Value,long Ax,ulong Issuer)> Vouchers,long Credits,bool Replay=false,(string Run,int Kills)? ZoneRun=null);
    internal static Mark? Before(AccountState account,string path,IReadOnlyDictionary<string,string>? query=null)=>path is NativeCombatServices.VoucherRedeem
        or NativeCombatServices.Kill or NativeExplorationSaleServices.Sell or NativeExplorationSaleServices.Multisell or NativeCombatServices.Crime
        ?new(account.NativeCombat.Vouchers.Select(v=>(v.FactionId,v.Type,v.Value,v.AxValue,NativeCombatServices.IssuerSystem(v))).ToArray(),account.NativeSave?.Snapshot.Credits??0,
            path==NativeCombatServices.Crime&&NativeCombatServices.CrimeReplay(account.NativeCombat,query),
            account.NativeCombat.GroundZone is {} zone?(zone.Run,zone.Kills):null):null;
    /// <summary>A kill that advanced a ground conflict-zone run (a new run record, or more kills in the same run) after <paramref name="mark"/>.</summary>
    internal static bool ZoneKill(AccountState account,Mark mark)=>account.NativeCombat.GroundZone is {} zone
        &&(mark.ZoneRun is not {} before||before.Run!=zone.Run||before.Kills!=zone.Kills);

    /// <summary>A crime/commit the server recorded as a murder: murder type, nonzero recordFactionId (the client's clean verdict) and a uid not
    /// already recorded before the route ran. OWNER RULE (2026-11-10; TEST report 2026-11-21: six legal massacre kills each booked a Murder): a crime the
    /// route excused (an on-foot job's work, NativeCombatLedger.ExcusedCrimes) or the war left undetected (UndetectedCrimes) is no murder here either.</summary>
    internal static bool RecordedMurder(IReadOnlyDictionary<string,string> query,Mark? mark,NativeCombatLedger? ledger=null)=>mark is {Replay:false}
        &&query.GetValueOrDefault("crimeType") is "murder" or "onFoot_murder"
        &&ulong.TryParse(query.GetValueOrDefault("recordFactionId"),NumberStyles.None,CultureInfo.InvariantCulture,out var record)&&record!=0
        &&!(ulong.TryParse(query.GetValueOrDefault("uid"),NumberStyles.None,CultureInfo.InvariantCulture,out var uid)&&uid.ToString(CultureInfo.InvariantCulture) is var key
            &&(ledger?.ExcusedCrimes?.Contains(key)==true||ledger?.UndetectedCrimes?.Contains(key)==true));
    /// <summary>A committed market sale (NativeMarketServices.LastSale): the owner of the market, revenue, the sold units' purchase value.</summary>
    /// <param name="Category">The sold commodity's market category and <paramref name="Units"/> its quantity (crisis relief with liveImpact).</param>
    /// <param name="Bottom">Sold at the bottom price (opportunistic buyer): recorded as trade, relieves no crisis.</param>
    /// <param name="Stolen">Stolen goods sold (a black market, or a criminal owner's open market for a 337337 commander): recorded as smuggling, as
    /// a black-market sale, once per sale.</param>
    internal sealed record Sale(ulong System,ulong Market,string Owner,long Revenue,long Cost,bool BlackMarket,bool SearchRescue=false,string Category="",int Units=0,bool Bottom=false,
        bool Stolen=false);

    /// <summary>
    /// Player effects of a succeeded route (BGS.md "How player actions feed it"); never throws and never changes the reply.
    /// trade sale → the market owner (profit: trade, loss: trade at a loss; black market: smuggling); voucher redeem → bounties for each issuing
    /// faction present here, bonds for their side; warzone kill → a kill for the side the bond row credits; murder → the victim faction;
    /// Universal Cartographics sale → exploration for the market owner.
    /// </summary>
    internal void Observe(DatabaseState state,AccountState account,string path,IReadOnlyDictionary<string,string> query,NativeDataReply reply,Mark? mark,
        Func<ulong,IReadOnlyList<StarsystemFaction>?> factions,Func<ulong,ulong,EconomyMarket?> market,Sale? sale)
    {
        if(reply.Status is <200 or >=300)return;
        try
        {
            var system=account.NativeSave?.Profile.CurrentSystem??0;
            string? Name(ulong id)=>factions(system)?.FirstOrDefault(f=>f.Id==id)?.Name;
            string Owner(EconomyMarket m)=>m.ControllingFaction.Length>0?m.ControllingFaction
                :factions(system)?.FirstOrDefault(f=>f.Controller)?.Name??"";
            switch(path)
            {
                // POLICY: a Search and Rescue handover is not market trade and moves no influence (no capture ties one to influence; its reputation effect alone says nothing about BGS).
                case NativeMarketServices.TradePath when sale is {SearchRescue:false}:
                {
                    var profit=sale.Revenue-sale.Cost;
                    if(sale.BlackMarket||sale.Stolen)
                    {
                        Record(state,sale.System,sale.Owner,BgsEffect.Smuggling,sale.Revenue);
                        // 4.5 (docs/v2 LAW-AND-DISORDER-RULES.md section 9): a 337337 commander's sale also feeds an anarchy owner's security gain
                        // (LiveImpact.Deltas). The seller's build comes from the account, as for the voucher case below; a legacy sale records only the above.
                        if(NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2)Record(state,sale.System,sale.Owner,BgsEffect.Smuggling45,sale.Revenue);
                    }
                    else if(profit>0)Record(state,sale.System,sale.Owner,BgsEffect.Trade,profit);
                    else if(profit<0)Record(state,sale.System,sale.Owner,BgsEffect.TradeLoss,-profit);
                    if(!sale.BlackMarket&&!sale.Bottom)Relieve(state,sale.System,sale.Owner,sale.Category,sale.Units);
                    break;
                }
                // 4.5 (docs/v2 LAW-AND-DISORDER-RULES.md section 5): a 337337 commander redeems anywhere and the issuer need not be present, so the
                // effect goes to the issuing faction in its own system (the row's issuer), as a legacy redemption in that system would record it.
                case NativeCombatServices.VoucherRedeem when mark is not null&&NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2:
                    foreach(var group in mark.Vouchers.GroupBy(v=>(v.Faction,v.Type,v.Issuer)))
                    {
                        var removed=group.Sum(v=>Math.Max(0,v.Value-v.Ax))-account.NativeCombat.Vouchers.Where(v=>v.FactionId==group.Key.Faction&&v.Type==group.Key.Type
                            &&NativeCombatServices.IssuerSystem(v)==group.Key.Issuer).Sum(v=>Math.Max(0,v.Value-v.AxValue));
                        if(removed<=0||factions(group.Key.Issuer)?.FirstOrDefault(f=>f.Id==group.Key.Faction)?.Name is not {} issuer)continue;
                        if(group.Key.Type=="bounty")Record(state,group.Key.Issuer,issuer,BgsEffect.Bounty,removed);
                        else if(group.Key.Type=="bond")Record(state,group.Key.Issuer,issuer,BgsEffect.Bond,removed);
                    }
                    break;
                case NativeCombatServices.VoucherRedeem when mark is not null:
                    foreach(var group in mark.Vouchers.GroupBy(v=>(v.Faction,v.Type)))
                    {
                        // POLICY (THG-07): the AX part of a bond row is Pilots Federation work, not the faction's war; it moves no influence.
                        var removed=group.Sum(v=>Math.Max(0,v.Value-v.Ax))-account.NativeCombat.Vouchers.Where(v=>v.FactionId==group.Key.Faction&&v.Type==group.Key.Type).Sum(v=>Math.Max(0,v.Value-v.AxValue));
                        if(removed<=0||Name(group.Key.Faction) is not {} name)continue;
                        if(group.Key.Type=="bounty")Record(state,system,name,BgsEffect.Bounty,removed);
                        else if(group.Key.Type=="bond")Record(state,system,name,BgsEffect.Bond,removed);
                    }
                    break;
                case NativeCombatServices.Kill when mark is not null&&query.GetValueOrDefault("warzone") is "1" or "true":
                {
                    var ground=query.GetValueOrDefault("vesselType")=="humanoid";
                    // POLICY (ONF-20): a kill inside a ground conflict-zone run is not a ground kill; the ended run scores as one zone for its winner
                    // (ZoneEnded). A run abandoned without an outcome (relog, disconnect) therefore scores nothing.
                    if(ground&&ZoneKill(account,mark))break;
                    foreach(var row in account.NativeCombat.Vouchers.Where(v=>v.Type=="bond"))
                        if(row.Value>mark.Vouchers.Where(v=>v.Faction==row.FactionId&&v.Type=="bond").Sum(v=>v.Value)&&Name(row.FactionId) is {} side)
                            Record(state,system,side,ground?BgsEffect.GroundKill:BgsEffect.WarKill,1,factionWars is null?"":account.Id);
                    break;
                }
                // Only a murder the server recorded: the client sends recordFactionId only for a clean victim (without it nothing is recorded, a wanted
                // ship included), and a retransmitted uid (RecentCrimes before the route) is the same crime again.
                case NativeCrime2Services.Commit when reply.CrimeBooked is {Crime:"murder" or "onFoot_murder"} booked&&booked.System==system:
                case NativeCombatServices.Crime when RecordedMurder(query,mark,account.NativeCombat):
                    if(ulong.TryParse(query.GetValueOrDefault("victimFactionId"),NumberStyles.None,CultureInfo.InvariantCulture,out var victim)&&Name(victim) is {} murdered)
                        Record(state,system,murdered,BgsEffect.Murder,1);
                    break;
                case NativeExplorationSaleServices.Sell or NativeExplorationSaleServices.Multisell when mark is not null:
                {
                    var earned=(account.NativeSave?.Snapshot.Credits??0)-mark.Credits;
                    if(earned>0&&ulong.TryParse(query.GetValueOrDefault("marketId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&market(system,id) is {} station)
                        Record(state,system,Owner(station),BgsEffect.Exploration,earned);
                    break;
                }
            }
        }
        catch(Exception error)when(error is not OutOfMemoryException)
        {OfflineDiagnostics.Current?.Write("warning","economy","bgs.hook.failed","A BGS hook failed; the route's own reply is unaffected.",new Dictionary<string,string?>{["route"]=path},error);}
    }
}
