using System.Globalization;

namespace DangerouslyOffline.Core.Economy;

/// <summary>The three mutually exclusive state lanes of a faction (one state per lane at a time; docs/ECONOMY-LIVE.md section 2).</summary>
public enum LiveLane{Event,Economy,Security}

/// <summary>
/// One scheduled state kind. <see cref="Share"/> is the official steady-state share of factions in it (EVIDENCE lower bound, controlling-faction
/// states of the 2026-10-29 pack digest, ECONOMY-LIVE-ANALYSIS.md section 4); <see cref="ActiveTicks"/> its active duration in BGS ticks (days);
/// <see cref="Weights"/> its POLICY preference by primary economy (normalised over the galaxy's economy mix, so the galactic share is kept).
/// </summary>
/// <see cref="PendingTicks"/>: the pending phase of this kind (null: <see cref="LiveStateOptions.PendingTicks"/>).
public sealed record LiveStateKind(string Code,string Label,LiveLane Lane,double Share,int ActiveTicks,IReadOnlyDictionary<string,double>? Weights=null,int? PendingTicks=null);

/// <summary>A scheduled state of one faction: code, document label, lane, phase ("pending", "active", "recovering") and its tick window
/// [<see cref="FromTick"/>, <see cref="UntilTick"/>).</summary>
public readonly record struct LiveStatePhase(string Faction,string Code,string Label,LiveLane Lane,string Phase,long FromTick,long UntilTick);

/// <summary>Tuning of the live state schedule (docs/ECONOMY-LIVE.md section 6). Each member says whether it is EVIDENCE, COMMUNITY or POLICY.</summary>
public sealed record LiveStateOptions
{
    public static LiveStateOptions Default{get;}=new();
    /// <summary>POLICY (owner decision 2026-11-08): every share is this multiple of the official one ("2x the official rates").</summary>
    public double RateScale{get;init;}=2;
    /// <summary>COMMUNITY (T2): one tick pending before a state starts.</summary>
    public int PendingTicks{get;init;}=1;
    /// <summary>POLICY: the recovering phase a document lists after a state ends (part of the cooldown, not in addition to it).</summary>
    public int RecoveringTicks{get;init;}=3;
    /// <summary>COMMUNITY (T2): about 14 days separate two events of one faction; POLICY 7 days for the slider lanes.</summary>
    public int EventCooldownTicks{get;init;}=14;
    public int SliderCooldownTicks{get;init;}=7;
    /// <summary>POLICY seed mixed into every draw (0: the shipped schedule). A new seed is a new galaxy history.</summary>
    public ulong Seed{get;init;}
    /// <summary>Read the states started and relieved by the live impact layer (online.economy.liveImpact). Off: the persisted impact records are ignored.</summary>
    public bool UseImpact{get;init;}
    internal void Validate()
    {
        if(!double.IsFinite(RateScale)||RateScale is <0 or >20||PendingTicks is <0 or >7||RecoveringTicks is <0 or >30||EventCooldownTicks is <0 or >60
            ||SliderCooldownTicks is <0 or >60||RecoveringTicks>Math.Min(EventCooldownTicks,SliderCooldownTicks))
            throw new ArgumentException("Invalid live state options.");
    }
}

/// <summary>
/// The pluggable source of time-dependent states over a system (docs/ECONOMY-LIVE.md section 7). Phase 1 is <see cref="LiveStateSchedule"/>
/// (closed form, no storage); a later flow or hot-slider layer can implement the same contract, so documents, markets and missions keep one entry.
/// </summary>
public interface ILiveStateSource
{
    /// <summary>The system with its live states applied (the same instance when nothing differs from <paramref name="system"/>).</summary>
    SystemEconomy Apply(SystemEconomy system,long nowUnix);
    /// <summary>The scheduled phases of every faction of the system at <paramref name="nowUnix"/> (snapshot states included until they end).</summary>
    IReadOnlyList<LiveStatePhase> Phases(SystemEconomy system,long nowUnix);
    /// <summary>A cheap key that changes whenever <see cref="Apply"/> may change for this system (built documents are cached by it).</summary>
    long Signature(ulong address,long nowUnix);
    /// <summary>True when <paramref name="lane"/> of the faction is idle at <paramref name="tick"/> and past its cooldown, so a state may start there
    /// (<paramref name="system"/> is the system before the live overlay, with the BGS overlay).</summary>
    bool LaneFree(SystemEconomy system,string faction,LiveLane lane,long tick);
}

/// <summary>
/// Phase 1 of the live economy (ECONOMY-LIVE-ANALYSIS.md section 5.3, owner decisions 2026-11-08): a closed-form, seeded state schedule.
/// <list type="bullet">
/// <item>Pure: a phase is a function of (system address, faction name, BGS tick, seed). Nothing is stored; any system has a history on its first read.</item>
/// <item>Three lanes per faction (<see cref="LiveLane"/>): events (Outbreak, Infrastructure Failure, ...), the economy slider (Investment, Boom, Bust,
/// Famine) and the security slider (Civil Liberty, Civil Unrest, Lockdown). One state per lane at a time.</item>
/// <item>Time is cut into slots of <see cref="SlotTicks"/> per lane and faction (phase-shifted by a hash). A slot holds at most one state:
/// pending, active for the kind's duration, then recovering; a cooldown keeps two states of a lane apart, across slot borders too.</item>
/// <item>Transitions happen at the system's BGS tick (<see cref="BgsModel.TickOf"/>), never inside a tick, so a price window never sees a half-applied
/// state and a document stamp exists for each change.</item>
/// <item>The pack snapshot is the starting point: at the snapshot tick every system is served as captured. A captured state of a scheduled kind
/// ends at a deterministic tick within its duration, recovers, and the faction then joins the slots (no slot state starts before the snapshot ended
/// plus the cooldown). BGS-managed states (war, civil war, election, expansion, retreat) are never touched.</item>
/// <item>Markets read the active states (<see cref="MarketModel.ActiveStates"/>), so the measured state table applies unchanged; pending and recovering
/// states are listed in documents only.</item>
/// </list>
/// </summary>
public sealed class LiveStateSchedule:ILiveStateSource
{
    /// <summary>POLICY economy preferences (COMMUNITY direction, ECONOMY-LIVE-ANALYSIS.md section 5.3).</summary>
    private static readonly Dictionary<string,double> Agricultural=new(StringComparer.OrdinalIgnoreCase){["Agriculture"]=3,["Terraforming"]=1.5},
        Farming=new(StringComparer.OrdinalIgnoreCase){["Agriculture"]=3},Manufacturing=new(StringComparer.OrdinalIgnoreCase){["Industrial"]=2,["Refinery"]=2},
        Dry=new(StringComparer.OrdinalIgnoreCase){["Agriculture"]=3,["Terraforming"]=2},Crowded=new(StringComparer.OrdinalIgnoreCase){["Agriculture"]=2,["Tourism"]=1.5,["Service"]=1.5},
        Rich=new(StringComparer.OrdinalIgnoreCase){["High Tech"]=1.5,["Tourism"]=1.5,["Service"]=1.5},Poor=new(StringComparer.OrdinalIgnoreCase){["Extraction"]=1.5,["Colony"]=2},
        Remote=new(StringComparer.OrdinalIgnoreCase){["Extraction"]=1.5,["Colony"]=1.5};
    /// <summary>
    /// The scheduled kinds. Shares: EVIDENCE lower bounds (section 4: Outbreak 0.25%, Public Holiday 0.05%, Drought 0.04%, Infrastructure Failure 0.03%,
    /// Pirate Attack 0.02%, Terrorist Attack 0.02%, Blight 0.01%, Natural Disaster &lt;0.01% taken as 0.005%; Boom 1.46%, Bust 0.07%, Investment 0.06%,
    /// Famine 0.02%; Civil Unrest 0.82%, Lockdown 0.30%, Civil Liberty 0.08%). Durations EVIDENCE (docs/ECONOMY-CALIBRATION.md section 5,
    /// Kaplan-Meier over EDDN episodes, 2026-11-01..08): Public Holiday 2 d (median 1.93), Pirate Attack 3 d (2.92), Terrorist Attack 3 d (2.90),
    /// Drought 4 d (4.02), Blight 5 d (5.05), Natural Disaster 5 d (5.12), Civil Liberty 6 d (6.15). Censored by the one-week capture, POLICY within
    /// the evidence: Outbreak 8 d (51% still active at 7 d), Infrastructure Failure 12 d (93% at 7 d), Civil Unrest and Lockdown 14 d (95% and 100%
    /// at 7 d), Boom 21 d (96%), Bust, Investment and Famine 14 d (81-86%). Pending: one tick, two for Outbreak (EVIDENCE: pending → active 2.14 d).
    /// </summary>
    public static readonly IReadOnlyList<LiveStateKind> Kinds=
    [
        new("outbreak","Outbreak",LiveLane.Event,0.0025,8,Crowded,PendingTicks:2),
        new("publicholiday","Public Holiday",LiveLane.Event,0.0005,2),
        new("drought","Drought",LiveLane.Event,0.0004,4,Dry),
        new("infrastructurefailure","Infrastructure Failure",LiveLane.Event,0.0003,12,Manufacturing),
        new("pirateattack","Pirate Attack",LiveLane.Event,0.0002,3,Remote),
        new("terroristattack","Terrorist Attack",LiveLane.Event,0.0002,3),
        new("blight","Blight",LiveLane.Event,0.0001,5,Farming),
        new("naturaldisaster","Natural Disaster",LiveLane.Event,0.00005,5,Agricultural),
        new("boom","Boom",LiveLane.Economy,0.0146,21,Rich),
        new("bust","Bust",LiveLane.Economy,0.0007,14,Poor),
        new("investment","Investment",LiveLane.Economy,0.0006,14,Rich),
        new("famine","Famine",LiveLane.Economy,0.0002,14,Farming),
        new("civilunrest","Civil Unrest",LiveLane.Security,0.0082,14),
        new("lockdown","Lockdown",LiveLane.Security,0.0030,14),
        new("civilliberty","Civil Liberty",LiveLane.Security,0.0008,6),
    ];
    private static readonly Dictionary<string,LiveStateKind> byCode=Kinds.ToDictionary(kind=>kind.Code,StringComparer.Ordinal);
    /// <summary>EVIDENCE (section 4): primary economy of the 154,498 populated systems with coordinates; the economy weights are normalised over it.</summary>
    public static readonly IReadOnlyDictionary<string,double> EconomyMix=new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase)
        {["Industrial"]=53_255,["Extraction"]=31_097,["Military"]=22_256,["High Tech"]=18_270,["Refinery"]=11_537,["Agriculture"]=9_714,
         ["Service"]=3_533,["Tourism"]=2_376,["Colony"]=1_378,["Terraforming"]=1_082};
    /// <summary>True for a state this schedule owns (any phase); false for BGS-managed and unknown states.</summary>
    public static bool Scheduled(string state)=>byCode.ContainsKey(MarketModel.NormalizeState(state));
    public static LiveStateKind? Kind(string state)=>byCode.GetValueOrDefault(MarketModel.NormalizeState(state));

    private readonly LiveStateOptions options;
    private readonly BgsOptions bgs;
    private readonly long snapshotUnix;
    private static readonly LiveLane[] Lanes=Enum.GetValues<LiveLane>();
    /// <summary>Per lane: the kinds and their slot probabilities in a fixed order, unweighted (an economy outside the mix) and per mix economy.</summary>
    private readonly (LiveStateKind Kind,double P)[][] unweighted;
    private readonly Dictionary<string,(LiveStateKind Kind,double P)[][]> weighted=new(StringComparer.OrdinalIgnoreCase);
    private readonly int[] slotTicks;

    /// <param name="snapshotUnix">The pack's build time (EconomyPack.BuiltUnix): the instant the captured states are true.</param>
    public LiveStateSchedule(long snapshotUnix,LiveStateOptions? options=null,BgsOptions? bgs=null)
    {
        this.options=options??LiveStateOptions.Default;this.options.Validate();
        this.bgs=bgs??BgsOptions.Default;this.snapshotUnix=snapshotUnix;
        slotTicks=Lanes.Select(lane=>Kinds.Where(kind=>kind.Lane==lane).Max(kind=>Pending(kind)+kind.ActiveTicks)+Cooldown(lane)+1).ToArray();
        var total=EconomyMix.Values.Sum();
        // p = f·L/D (steady-state share f = p·D/L), then the economy preference normalised to mean 1 over the galaxy mix.
        double P(LiveStateKind kind)=>kind.Share*this.options.RateScale*slotTicks[(int)kind.Lane]/kind.ActiveTicks;
        double Mean(LiveStateKind kind)=>kind.Weights is null?1:EconomyMix.Sum(pair=>pair.Value*Weight(kind,pair.Key))/total;
        unweighted=Lanes.Select(lane=>Kinds.Where(kind=>kind.Lane==lane).Select(kind=>(kind,P(kind))).ToArray()).ToArray();
        foreach(var economy in EconomyMix.Keys)
            weighted[economy]=Lanes.Select(lane=>Kinds.Where(kind=>kind.Lane==lane).Select(kind=>(kind,P(kind)*Weight(kind,economy)/Mean(kind))).ToArray()).ToArray();
        foreach(var bands in weighted.Values.Append(unweighted))
            for(var lane=0;lane<bands.Length;lane++)
                if(bands[lane].Sum(band=>band.P)>1)throw new ArgumentException("Live state rates exceed one state per slot in lane "+Lanes[lane]+".");
    }
    /// <summary>The pending ticks of a kind (its own, else the options').</summary>
    private int Pending(LiveStateKind kind)=>kind.PendingTicks??options.PendingTicks;
    private static double Weight(LiveStateKind kind,string economy)=>kind.Weights?.GetValueOrDefault(economy,1)??1;
    public LiveStateOptions Options=>options;
    public long SnapshotUnix=>snapshotUnix;
    /// <summary>Slot length per lane: the longest pending + active duration of the lane + the cooldown + 1 (event lane: Infrastructure Failure 1 + 12, + 14 + 1 = 28 days).</summary>
    public int SlotTicks(LiveLane lane)=>slotTicks[(int)lane];
    private (LiveStateKind Kind,double P)[][] Bands(string economy)=>weighted.TryGetValue(economy,out var bands)?bands:unweighted;
    /// <summary>POLICY bound of the backward slot search for the latest transition (about 20 years of event slots).</summary>
    internal const int MaximumBackSlots=300;
    private int Cooldown(LiveLane lane)=>lane==LiveLane.Event?options.EventCooldownTicks:options.SliderCooldownTicks;

    /// <summary>The probability that one slot of a faction in <paramref name="economy"/> holds <paramref name="kind"/>.</summary>
    public double SlotProbability(LiveStateKind kind,string economy)=>Bands(economy)[(int)kind.Lane].First(value=>value.Kind.Code==kind.Code).P;

    // ------------------------------------------------------------------ draws

    private static ulong FactionKey(ulong address,string faction,ulong seed)=>address^Fnv(faction)^(seed*0x9E37_79B9_7F4A_7C15UL);
    /// <summary>Purpose salts of the draws (FNV-1a of "live.{lane}.{what}"), computed once.</summary>
    private static readonly ulong[] PhaseSalt=Salts("phase"),KindSalt=Salts("kind"),StartSalt=Salts("start");
    private static ulong[] Salts(string what)=>Enum.GetValues<LiveLane>().Select(lane=>Fnv("live."+lane.ToString().ToLowerInvariant()+"."+what)).ToArray();
    private static ulong Fnv(string text)
    {
        var h=14695981039346656037UL;
        foreach(var c in text){h^=c;h*=1099511628211UL;}
        return h;
    }
    /// <summary>A uniform draw in [0,1) from (key, tick, salt): SplitMix64 finalisers, the same construction as <see cref="BgsModel.Unit"/>.</summary>
    internal static double Unit(ulong key,long tick,ulong salt)=>(Mix(Mix(key^0x9E37_79B9_7F4A_7C15UL)^Mix((ulong)tick)^salt)>>11)*(1.0/(1UL<<53));
    private static ulong Mix(ulong z)
    {
        z+=0x9E37_79B9_7F4A_7C15UL;
        z=(z^(z>>30))*0xBF58_476D_1CE4_E5B9UL;z=(z^(z>>27))*0x94D0_49BB_1331_11EBUL;
        return z^(z>>31);
    }

    /// <summary>
    /// The slot state of one faction lane that holds <paramref name="tick"/>: kind and its pending start, active start, active end and recovered tick
    /// (recovering ends = active end + <see cref="LiveStateOptions.RecoveringTicks"/>); null when the slot holds none.
    /// </summary>
    internal (LiveStateKind Kind,long Pending,long Active,long Ended,long Recovered)? Slot(ulong key,LiveLane lane,string economy,long tick)=>
        Slot(key,lane,Bands(economy)[(int)lane],tick);
    private (LiveStateKind Kind,long Pending,long Active,long Ended,long Recovered)? Slot(ulong key,LiveLane lane,(LiveStateKind Kind,double P)[] bands,long tick)
    {
        var length=slotTicks[(int)lane];
        var phase=(long)(Unit(key,0,PhaseSalt[(int)lane])*length);
        var k=Math.DivRem(tick-phase,length,out var r);if(r<0)k--;
        var start=phase+k*length;
        var u=Unit(key,k,KindSalt[(int)lane]);
        LiveStateKind? chosen=null;
        foreach(var (kind,p) in bands)
        {
            if(u<p){chosen=kind;break;}
            u-=p;
        }
        if(chosen is null)return null;
        // The state fits the slot with its cooldown: pending + active + cooldown <= slot length - offset.
        var room=length-Pending(chosen)-chosen.ActiveTicks-Cooldown(lane);
        var offset=room<=0?0:(long)(Unit(key,k,StartSalt[(int)lane])*(room+1));
        var pending=start+offset;var active=pending+Pending(chosen);var ended=active+chosen.ActiveTicks;
        return (chosen,pending,active,ended,ended+options.RecoveringTicks);
    }

    /// <summary>The captured end of a snapshot state of a faction (diagnostics and tests): <see cref="SnapshotEnd(ulong,LiveStateKind,long)"/>.</summary>
    internal long SnapshotEnd(ulong address,string faction,string state,long snapshotTick)=>SnapshotEnd(FactionKey(address,faction,options.Seed),Kind(state)!,snapshotTick);
    /// <summary>The captured end of a snapshot state: within its duration after the snapshot tick (at least one tick after it).</summary>
    internal long SnapshotEnd(ulong key,LiveStateKind kind,long snapshotTick)=>
        snapshotTick+1+(long)(Unit(key,snapshotTick,Fnv("live.snapshot."+kind.Code))*kind.ActiveTicks);

    // ------------------------------------------------------------------ phases

    public long Signature(ulong address,long nowUnix)=>nowUnix<snapshotUnix?0:BgsModel.TickOf(address,nowUnix,bgs);

    public IReadOnlyList<LiveStatePhase> Phases(SystemEconomy system,long nowUnix)=>Compute(system,nowUnix,latest:false).Phases;

    /// <summary>The phases of every faction (with a positive influence, or the controller) and the tick of the latest transition (0: none since the snapshot).</summary>
    /// <param name="latest">Also search earlier slots for the latest transition (the stamp; <see cref="Apply"/>); without it only the slot of now is read.</param>
    /// <param name="earliest">When given, called per faction and lane with the first tick at which a new state of that lane may start.</param>
    private (List<LiveStatePhase> Phases,long LastChange) Compute(SystemEconomy system,long nowUnix,bool latest=true,Action<string,LiveLane,long>? earliest=null)
    {
        var phases=new List<LiveStatePhase>();long last=0;
        if(nowUnix<snapshotUnix)return (phases,0);
        var tick=BgsModel.TickOf(system.Address,nowUnix,bgs);
        var snapshotTick=BgsModel.TickOf(system.Address,snapshotUnix,bgs);
        if(tick<=snapshotTick)return (phases,0);
        var bands=Bands(system.PrimaryEconomy);
        void Seen(long at){if(at<=tick&&at>snapshotTick&&at>last)last=at;}
        foreach(var faction in system.Factions)
        {
            if(!Simulated(system,faction))continue;
            var key=FactionKey(system.Address,faction.Name,options.Seed);
            var impact=options.UseImpact?faction.Impact:null;
            foreach(var lane in Lanes)
            {
                // Every captured state of this lane (a pack faction may hold two of one lane, e.g. Boom and Investment): an active one keeps until its
                // own hashed end, a pending one starts at the next tick for its duration, then each recovers; a recovering one stays listed for the
                // recovering ticks. The lane's slots open after the last of them ended plus the cooldown.
                long blockedUntil=snapshotTick+1;
                foreach(var (held,wasPending) in Captured(faction,lane))
                {
                    var active=wasPending?snapshotTick+1:snapshotTick;
                    var ended=LiveImpact.Relieved(impact,held.Code,active,wasPending?active+held.ActiveTicks:SnapshotEnd(key,held,snapshotTick));
                    var recovered=ended+options.RecoveringTicks;
                    Seen(active);Seen(ended);Seen(recovered);
                    if(tick<active)phases.Add(new(faction.Name,held.Code,held.Label,lane,"pending",snapshotTick,active));
                    else if(tick<ended)phases.Add(new(faction.Name,held.Code,held.Label,lane,"active",active,ended));
                    else if(tick<recovered)phases.Add(new(faction.Name,held.Code,held.Label,lane,"recovering",ended,recovered));
                    blockedUntil=Math.Max(blockedUntil,ended+Cooldown(lane));
                }
                foreach(var recovering in faction.RecoveringStates.Select(Kind).Where(kind=>kind?.Lane==lane).Select(kind=>kind!).DistinctBy(kind=>kind.Code))
                {
                    var until=snapshotTick+1+options.RecoveringTicks;
                    Seen(until);
                    if(tick<until&&phases.All(p=>p.Faction!=faction.Name||p.Code!=recovering.Code))
                        phases.Add(new(faction.Name,recovering.Code,recovering.Label,lane,"recovering",snapshotTick,until));
                    blockedUntil=Math.Max(blockedUntil,until);
                }
                // States started by a level (live impact), read like captured ones: listed in their phases, and later slot states of the lane wait for the end plus the cooldown.
                if(impact?.States is {} hot)foreach(var started in hot)
                {
                    if(Kind(started.Code) is not {} held||held.Lane!=lane)continue;
                    var ended=LiveImpact.Relieved(impact,held.Code,started.Active,started.Ended);
                    var recovered=ended+options.RecoveringTicks;
                    Seen(started.Pending);Seen(started.Active);Seen(ended);Seen(recovered);
                    if(tick>=started.Pending&&tick<recovered&&phases.All(p=>p.Faction!=faction.Name||p.Lane!=lane))
                    {
                        var (name,from,until)=tick<started.Active?("pending",started.Pending,started.Active):tick<ended?("active",started.Active,ended):("recovering",ended,recovered);
                        phases.Add(new(faction.Name,held.Code,held.Label,lane,name,from,until));
                    }
                    blockedUntil=Math.Max(blockedUntil,ended+Cooldown(lane));
                }
                var free=blockedUntil;
                // Slot states: the slot holding this tick, then earlier slots back to the first one with a started state (its transitions are the
                // latest change, for the stamp) or to the snapshot. A state never reaches past its own slot, so only the current slot can be listed.
                var length=SlotTicks(lane);
                for(var (probe,steps)=(tick,0);probe>=snapshotTick-length&&steps<(latest?MaximumBackSlots:1);probe-=length,steps++)
                {
                    if(Slot(key,lane,bands[(int)lane],probe) is not var (kind,pending,active,scheduledEnd,_)||pending<blockedUntil||pending>tick)continue;
                    var ended=LiveImpact.Relieved(impact,kind.Code,active,scheduledEnd);
                    var recovered=ended+options.RecoveringTicks;
                    free=Math.Max(free,ended+Cooldown(lane));
                    Seen(pending);Seen(active);Seen(ended);Seen(recovered);
                    if(tick<recovered&&phases.All(p=>p.Faction!=faction.Name||p.Lane!=lane))
                    {
                        var (name,from,until)=tick<active?("pending",pending,active):tick<ended?("active",active,ended):("recovering",ended,recovered);
                        phases.Add(new(faction.Name,kind.Code,kind.Label,lane,name,from,until));
                    }
                    break;
                }
                earliest?.Invoke(faction.Name,lane,free);
            }
        }
        return (phases,last);
    }
    /// <summary>The lane holds no phase at the tick and its last state's cooldown has run (captured, started and slot states, relief applied). The caller starts its state at this tick, so a
    /// later slot state waits for it (<c>pending &lt; blockedUntil</c>); a slot state already started means the lane is not free.</summary>
    public bool LaneFree(SystemEconomy system,string faction,LiveLane lane,long tick)
    {
        var free=false;
        var (phases,_)=Compute(system,BgsModel.TickUnix(system.Address,tick,bgs),latest:false,(name,which,first)=>{if(name==faction&&which==lane)free=tick>=first;});
        return free&&phases.All(p=>p.Faction!=faction||p.Lane!=lane);
    }
    /// <summary>POLICY: every faction with a positive influence is scheduled (hidden 0% factions such as the Pilots' Federation are not); a faction
    /// without an influence only when it controls the system.</summary>
    private static bool Simulated(SystemEconomy system,EconomyFaction faction)=>faction.Influence is double influence?influence>0
        :faction.Name==system.ControllingFaction?.Name;
    /// <summary>Every captured state of a lane: the active ones (active list and primary state), then the pending ones not also active.</summary>
    private static IEnumerable<(LiveStateKind Kind,bool Pending)> Captured(EconomyFaction faction,LiveLane lane)
    {
        var active=faction.ActiveStates.Append(faction.State).Select(Kind).Where(kind=>kind?.Lane==lane).Select(kind=>kind!).DistinctBy(kind=>kind.Code).ToArray();
        foreach(var kind in active)yield return (kind,false);
        foreach(var kind in faction.PendingStates.Select(Kind).Where(kind=>kind?.Lane==lane).Select(kind=>kind!).DistinctBy(kind=>kind.Code))
            if(active.All(value=>value.Code!=kind.Code))yield return (kind,true);
    }

    // ------------------------------------------------------------------ overlay

    /// <summary>
    /// The system with its scheduled states: per simulated faction the scheduled kinds of its active, pending and recovering lists are replaced by the
    /// schedule's phases (other states keep their order and stay first), the faction's primary state follows (a scheduled primary state that ended
    /// gives way to the first remaining active state, else "None"; a faction in "None" takes its first scheduled active state), each market the
    /// faction owns takes its new primary state as controllingFactionState, and the BGS stamp moves to the latest transition (never past now), so a
    /// client holding the earlier document refetches it. Unchanged input is returned as is.
    /// </summary>
    public SystemEconomy Apply(SystemEconomy system,long nowUnix)
    {
        ArgumentNullException.ThrowIfNull(system);
        var (phases,last)=Compute(system,nowUnix);
        if(last==0&&phases.Count==0)return system;
        var snapshotTick=BgsModel.TickOf(system.Address,snapshotUnix,bgs);
        var changed=new Dictionary<string,EconomyFaction>(StringComparer.Ordinal);
        var factions=system.Factions.Select(faction=>
        {
            if(!Simulated(system,faction))return faction;
            var own=phases.Where(p=>p.Faction==faction.Name).ToArray();
            // The captured list order is kept: other states and scheduled states still in this phase stay where they were (with their own
            // spelling), a state that left the phase is dropped, a state that entered it is appended.
            string[] Merge(IReadOnlyList<string> original,string phase)
            {
                var wanted=own.Where(p=>p.Phase==phase).Select(p=>p.Code).ToList();
                var result=new List<string>(original.Count+wanted.Count);
                foreach(var state in original)
                {
                    if(!Scheduled(state)){result.Add(state);continue;}
                    if(wanted.Remove(Kind(state)!.Code))result.Add(state);
                }
                foreach(var code in wanted)result.Add(byCode[code].Label);
                return result.ToArray();
            }
            var active=Merge(faction.ActiveStates,"active");
            var pending=Merge(faction.PendingStates,"pending");
            var recovering=Merge(faction.RecoveringStates,"recovering");
            bool Holds(string state)=>active.Any(value=>MarketModel.NormalizeState(value)==MarketModel.NormalizeState(state));
            var primary=faction.State;
            if(Scheduled(primary)&&!Holds(primary))primary=active.FirstOrDefault()??"None";
            // A faction in "None" takes the first state that STARTED after the snapshot (a captured active state never flips the primary state).
            else if(MarketModel.NormalizeState(primary) is "" or "none"&&own.FirstOrDefault(p=>p.Phase=="active"&&p.FromTick>snapshotTick) is {Label.Length:>0} started)
                primary=started.Label;
            if(primary==faction.State&&active.SequenceEqual(faction.ActiveStates)&&pending.SequenceEqual(faction.PendingStates)&&recovering.SequenceEqual(faction.RecoveringStates))
                return faction;
            var next=faction with{State=primary,ActiveStates=active,PendingStates=pending,RecoveringStates=recovering};
            changed[faction.Name]=next;return next;
        }).ToArray();
        var stamp=last==0?system.BgsStamp:Math.Max(system.BgsStamp,Math.Min(nowUnix,BgsModel.TickUnix(system.Address,last,bgs)));
        // Any change of a faction moves the stamp at least to the first tick after the snapshot, so a document cached from the pack is refetched.
        if(changed.Count>0)stamp=Math.Max(stamp,Math.Min(nowUnix,BgsModel.TickUnix(system.Address,snapshotTick+1,bgs)));
        // A state that came and went leaves the factions as captured, but the stamp stays at its end: a copy cached while it was listed is refetched.
        if(changed.Count==0)return stamp==system.BgsStamp?system:system with{BgsStamp=stamp};
        var controller=system.ControllingFaction is {} cf&&changed.TryGetValue(cf.Name,out var updated)?updated:system.ControllingFaction;
        var markets=system.Markets.Select(market=>
        {
            var owner=market.ControllingFaction.Length>0?market.ControllingFaction:system.ControllingFaction?.Name??"";
            return changed.TryGetValue(owner,out var faction)&&!string.Equals(market.ControllingFactionState,faction.State,StringComparison.Ordinal)
                ?market with{ControllingFactionState=faction.State}:market;
        }).ToArray();
        return system with{Factions=factions,ControllingFaction=controller,Markets=markets,BgsStamp=stamp};
    }

    /// <summary>Diagnostics text of one phase (the live-test helper prints it).</summary>
    public static string Describe(LiveStatePhase phase)=>string.Create(CultureInfo.InvariantCulture,
        $"{phase.Faction}: {phase.Label} {phase.Phase} ticks {phase.FromTick}..{phase.UntilTick}");
}
