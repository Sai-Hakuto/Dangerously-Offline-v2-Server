namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Every rate and threshold of the live impact layer (phase 3, online.economy.liveImpact, docs/ECONOMY-LIVE.md section 10), in one place.
/// All values are POLICY tuned with testing_tools/economy-live/ImpactSim (owner direction 2026-11-08: "many missions -> the system goes into Boom,
/// missions against the faction pull it down"). The slider order is the analysis's (section 5.5); its Boom and Bust thresholds (0.4) are kept and Investment and Famine moved from 0.8 to 0.95, because in the simulation 0.8 made them the common states of steady play.
/// </summary>
public sealed record LiveImpactOptions
{
    public static LiveImpactOptions Default{get;}=new();
    /// <summary>Level change per mission influence level (+ to +++++ count 1 to 5).</summary>
    public double PerMissionLevel{get;init;}=0.006;
    /// <summary>The largest level change one faction takes in one tick, either way: reaching Boom always takes several days.</summary>
    public double DailyCap{get;init;}=0.25;
    /// <summary>Share of a level lost per BGS tick (0.07: half-life about 9.6 days).</summary>
    public double DecayPerTick{get;init;}=0.07;
    /// <summary>A level closer to neutral than this is neutral (and not stored).</summary>
    public double NeutralBelow{get;init;}=0.001;
    /// <summary>Share of the level kept when it starts a state: the push is spent, so a new state needs new work.</summary>
    public double LevelKeptOnStart{get;init;}=0.5;
    /// <summary>Bucket weights (analysis section 5.5), each per log2(1 + amount / scale) as in the influence model (BgsModel.Points): market trade profit or loss / 100k cr
    /// (economy), Universal Cartographics data / 1M cr (economy), bounties / 450k cr (security), murders (both), black-market sales / 100k cr (security: a loss for a lawful owner;
    /// an anarchy owner loses nothing, and gains the same amount from the sales of 337337 commanders, <see cref="BgsEffects.Smuggling45"/>).</summary>
    public double PerTradePoint{get;init;}=0.005;
    public double PerExplorationPoint{get;init;}=0.004;
    public double PerBountyPoint{get;init;}=0.015;
    public double PerMurderPoint{get;init;}=0.02;
    public double PerSmugglingPoint{get;init;}=0.01;
    /// <summary>Economy thresholds (analysis 5.5, levels in [-1, 1]): Investment &gt; Boom &gt; none &gt; Bust &gt; Famine.</summary>
    public double InvestmentAt{get;init;}=0.95;
    public double BoomAt{get;init;}=0.4;
    public double BustAt{get;init;}=-0.4;
    public double FamineAt{get;init;}=-0.95;
    /// <summary>Security thresholds: Civil Liberty &gt; none &gt; Civil Unrest &gt; Lockdown.</summary>
    public double CivilLibertyAt{get;init;}=0.7;
    public double CivilUnrestAt{get;init;}=-0.4;
    public double LockdownAt{get;init;}=-0.8;
    /// <summary>Crisis relief: tons of goods the crisis needs that take one day off it, and the most days relief can have taken per elapsed tick of the crisis.</summary>
    public double ReliefTonsPerDay{get;init;}=100;
    public double ReliefDaysPerTick{get;init;}=2;
    /// <summary>Ticks a relief record is kept after its crisis became active (longer than any crisis), and a started state after it ended (its cooldown plus the longest slot).</summary>
    public int ReliefRetainTicks{get;init;}=45;
    public int StateRetainTicks{get;init;}=40;
    internal void Validate()
    {
        double[] rates=[PerMissionLevel,DailyCap,PerTradePoint,PerExplorationPoint,PerBountyPoint,PerMurderPoint,PerSmugglingPoint,ReliefTonsPerDay,ReliefDaysPerTick];
        if(rates.Any(v=>!double.IsFinite(v)||v<0)||!double.IsFinite(DecayPerTick)||DecayPerTick is <0 or >=1||LevelKeptOnStart is <0 or >1||ReliefTonsPerDay<=0
            ||!(InvestmentAt>BoomAt&&BoomAt>0&&BustAt<0&&BustAt>FamineAt&&CivilLibertyAt>0&&CivilUnrestAt<0&&CivilUnrestAt>LockdownAt&&InvestmentAt<=1&&FamineAt>=-1&&LockdownAt>=-1&&CivilLibertyAt<=1)
            ||ReliefRetainTicks<1||StateRetainTicks<1)throw new ArgumentException("Invalid live impact options.");
    }
}

/// <summary>A state started by a level (persisted per faction, at most one per slider lane; <see cref="LiveImpact"/>).</summary>
public sealed class BgsHotState
{
    [System.Text.Json.Serialization.JsonPropertyName("c")]public string Code{get;set;}="";
    [System.Text.Json.Serialization.JsonPropertyName("p")]public long Pending{get;set;}
    [System.Text.Json.Serialization.JsonPropertyName("a")]public long Active{get;set;}
    [System.Text.Json.Serialization.JsonPropertyName("u")]public long Ended{get;set;}
}
/// <summary>Relief given to one crisis occurrence (code, tick it became active): the original end, the tons counted so far and the shortened end.</summary>
public sealed class BgsRelief
{
    [System.Text.Json.Serialization.JsonPropertyName("c")]public string Code{get;set;}="";
    [System.Text.Json.Serialization.JsonPropertyName("a")]public long Active{get;set;}
    [System.Text.Json.Serialization.JsonPropertyName("e")]public long Ended{get;set;}
    [System.Text.Json.Serialization.JsonPropertyName("t")]public double Tons{get;set;}
    [System.Text.Json.Serialization.JsonPropertyName("u")]public long Until{get;set;}
}
/// <summary>Live impact state of a faction in a system (null, not written, until the first effect). Bounded: two levels, two states, a few relief records.</summary>
public sealed class BgsFactionImpact
{
    [System.Text.Json.Serialization.JsonPropertyName("e")]public double Economy{get;set;}
    [System.Text.Json.Serialization.JsonPropertyName("s")]public double Security{get;set;}
    [System.Text.Json.Serialization.JsonPropertyName("h")]public List<BgsHotState>? States{get;set;}
    [System.Text.Json.Serialization.JsonPropertyName("r")]public List<BgsRelief>? Relief{get;set;}
    internal bool Empty=>Economy==0&&Security==0&&States is null or {Count:0}&&Relief is null or {Count:0};
}

/// <summary>What the BGS tick needs to start a state: the rates, the schedule's pending ticks, and the live state source's answer to "is this lane idle and past its cooldown".</summary>
public sealed record LiveImpactGate(LiveImpactOptions Options,LiveStateOptions Live,Func<string,LiveLane,long,bool> LaneFree);

/// <summary>
/// Phase 3 of the live economy (ECONOMY-LIVE-ANALYSIS.md section 5.5, owner decisions 2026-11-08): pure rules over the BGS record. Each simulated faction has an economy level and a
/// security level in [-1, 1]; completed missions and the existing activity buckets move them, they decay toward neutral at each BGS tick, and a level past a threshold starts a real
/// state of that faction through the live-state overlay (<see cref="LiveStateSchedule"/> reads the started states like captured ones, so lanes stay single-occupancy and cooldowns hold).
/// Delivered goods shorten a crisis. BGS-managed states (war, civil war, election, expansion, retreat) are never started or ended here.
/// </summary>
public static class LiveImpact
{
    private const int MaximumStates=2,MaximumRelief=4,MaximumSpanTicks=365;
    private static readonly HashSet<string> Crises=new(StringComparer.Ordinal){"famine","outbreak","infrastructurefailure","drought","blight","naturaldisaster"};
    /// <summary>True for a state that delivered goods can shorten (normalized code; POLICY list, direction EVIDENCE F33).</summary>
    public static bool Crisis(string code)=>Crises.Contains(code);
    private static double L(double x)=>Math.Log2(1+Math.Max(0,x));
    private static double Round(double value)=>Math.Round(value,4,MidpointRounding.AwayFromZero);
    private static readonly LiveLane[] Sliders=[LiveLane.Economy,LiveLane.Security];

    /// <summary>The level change of one tick's effects, before the daily cap.</summary>
    /// <remarks>4.5 rule (docs/v2 LAW-AND-DISORDER-RULES.md section 9: selling stolen or illegal goods costs a lawful owner security and influence, a
    /// criminal owner gains): an anarchy (crim) owner's security rises by the 337337 commanders' share of the sales (<see cref="BgsEffects.Smuggling45"/>).
    /// POLICY magnitude: the lawful loss mirrored (same rate and curve, opposite sign). Sales of legacy commanders leave an anarchy owner at 0, as before.</remarks>
    public static (double Economy,double Security) Deltas(BgsEffects e,string ethos,LiveImpactOptions o)
    {
        var economy=o.PerMissionLevel*(e.EconomyUp-e.EconomyDown)+o.PerTradePoint*(L(e.Trade/100_000)-L(e.TradeLoss/100_000))+o.PerExplorationPoint*L(e.Exploration/1_000_000)-o.PerMurderPoint*L(e.Murders);
        var security=o.PerMissionLevel*(e.SecurityUp-e.SecurityDown)+o.PerBountyPoint*L(e.Bounty/450_000)-o.PerMurderPoint*L(e.Murders)
            -(ethos=="crim"?0:o.PerSmugglingPoint*L(e.Smuggling/100_000));
        if(ethos=="crim"&&e.Smuggling45>0)security+=o.PerSmugglingPoint*L(e.Smuggling45/100_000); // never touched without a 337337 sale
        return (economy,security);
    }
    /// <summary>The level after <paramref name="ticks"/> ticks without activity.</summary>
    public static double Decayed(double level,long ticks,LiveImpactOptions o)=>Snap(level*Math.Pow(1-o.DecayPerTick,Math.Max(0,ticks)),o);
    /// <summary>The level one tick later: decayed, then the capped change, kept in [-1, 1].</summary>
    public static double Next(double level,double delta,LiveImpactOptions o)=>Snap(Math.Clamp(level*(1-o.DecayPerTick)+Math.Clamp(delta,-o.DailyCap,o.DailyCap),-1,1),o);
    private static double Snap(double level,LiveImpactOptions o)=>Math.Abs(level)<o.NeutralBelow?0:Round(level);

    /// <summary>The state a level would start (the deepest band it has reached), or null while it stays between the thresholds.</summary>
    public static LiveStateKind? Trigger(LiveLane lane,double level,LiveImpactOptions o)
    {
        var code=lane switch
        {
            LiveLane.Economy=>level>=o.InvestmentAt?"investment":level>=o.BoomAt?"boom":level<=o.FamineAt?"famine":level<=o.BustAt?"bust":null,
            LiveLane.Security=>level>=o.CivilLibertyAt?"civilliberty":level<=o.LockdownAt?"lockdown":level<=o.CivilUnrestAt?"civilunrest":null,
            _=>null,
        };
        return code is null?null:LiveStateSchedule.Kind(code);
    }

    /// <summary>The skipped ticks of a catch-up (<see cref="BgsOptions.CatchUpTicks"/>): levels decay over them too, in closed form, instead of freezing.</summary>
    public static void Decay(BgsSystemState s,long ticks,LiveImpactOptions o)
    {
        foreach(var f in s.Factions)
        {
            if(f.Impact is not {} impact)continue;
            impact.Economy=Decayed(impact.Economy,ticks,o);impact.Security=Decayed(impact.Security,ticks,o);
            if(impact.Empty)f.Impact=null;
        }
    }

    /// <summary>
    /// One BGS tick of the levels (<see cref="BgsModel.Advance"/>): each faction's effects move its levels, levels decay, and a level past a threshold starts its state when the live
    /// source says the lane is idle and past its cooldown (asked only then: the answer can read the pack). A state starts as pending at this tick, with the schedule's calibrated
    /// pending and active durations. Returns true when a state started (a document shows it); level changes alone change no document.
    /// </summary>
    public static bool Step(BgsSystemState s,long k,IReadOnlyDictionary<string,BgsEffects> effects,LiveImpactGate gate)
    {
        var o=gate.Options;var changed=false;
        foreach(var f in s.Factions.Where(f=>!f.Gone))
        {
            effects.TryGetValue(f.Name,out var e);
            var impact=f.Impact;
            if(e is null&&impact is null)continue;
            var (de,ds)=e is null?(0.0,0.0):Deltas(e,f.Ethos,o);
            if(impact is null)
            {
                if(de==0&&ds==0)continue;
                impact=f.Impact=new();
            }
            impact.Economy=Next(impact.Economy,de,o);impact.Security=Next(impact.Security,ds,o);
            foreach(var lane in Sliders)
            {
                var level=lane==LiveLane.Economy?impact.Economy:impact.Security;
                if(Trigger(lane,level,o) is not {} kind)continue;
                // Its own started state still running or cooling down answers without reading the pack.
                if(impact.States?.Any(state=>LiveStateSchedule.Kind(state.Code)?.Lane==lane&&Relieved(impact,state.Code,state.Active,state.Ended)+gate.Live.SliderCooldownTicks>k)==true)continue;
                if(!gate.LaneFree(f.Name,lane,k))continue;
                impact.States??=[];
                impact.States.RemoveAll(state=>LiveStateSchedule.Kind(state.Code)?.Lane==lane);
                var active=k+(kind.PendingTicks??gate.Live.PendingTicks);
                impact.States.Add(new(){Code=kind.Code,Pending=k,Active=active,Ended=active+kind.ActiveTicks});
                var kept=Snap(level*o.LevelKeptOnStart,o);
                if(lane==LiveLane.Economy)impact.Economy=kept;else impact.Security=kept;
                changed=true;
            }
            impact.States?.RemoveAll(state=>k>state.Ended+o.StateRetainTicks);
            impact.Relief?.RemoveAll(relief=>k>relief.Active+o.ReliefRetainTicks);
            if(impact.States is {Count:0})impact.States=null;
            if(impact.Relief is {Count:0})impact.Relief=null;
            if(impact.Empty)f.Impact=null;
        }
        return changed;
    }

    /// <summary>
    /// Goods that answer a crisis shorten it: <see cref="LiveImpactOptions.ReliefTonsPerDay"/> tons take one day off, at most <see cref="LiveImpactOptions.ReliefDaysPerTick"/> days per
    /// elapsed tick of the crisis, and it ends at the next tick at the earliest (transitions stay on ticks). The record is keyed by (code, active tick), so it never touches a later
    /// occurrence. <paramref name="ended"/> is the crisis's end as served now. Returns true when the shortened end moved or tons were counted.
    /// </summary>
    public static bool Relieve(BgsSystemState s,string faction,string code,long active,long ended,long now,double tons,LiveImpactOptions o)
    {
        if(!Crisis(code)||tons<=0||!double.IsFinite(tons)||active>now||ended<=now||s.Factions.FirstOrDefault(f=>f.Name==faction&&!f.Gone) is not {} f)return false;
        var impact=f.Impact??=new();
        var list=impact.Relief??=[];
        var relief=list.FirstOrDefault(r=>r.Code==code&&r.Active==active);
        if(relief is null)
        {
            // Only a record whose crisis is over may go: removing one still in force would bring the crisis back.
            if(list.Count>=MaximumRelief&&list.OrderBy(r=>r.Active).FirstOrDefault(r=>r.Ended<=now) is {} over)list.Remove(over);
            if(list.Count>=MaximumRelief)return false;
            list.Add(relief=new(){Code=code,Active=active,Ended=ended,Until=ended});
        }
        var limit=(now-active+1)*o.ReliefDaysPerTick*o.ReliefTonsPerDay;
        var before=(relief.Tons,relief.Until);
        relief.Tons=Math.Min(limit,relief.Tons+tons);
        relief.Until=Math.Min(relief.Until,Math.Max(now+1,relief.Ended-(long)Math.Floor(relief.Tons/o.ReliefTonsPerDay)));
        return before!=(relief.Tons,relief.Until);
    }
    /// <summary>The end of a state occurrence with its relief applied.</summary>
    internal static long Relieved(BgsFactionImpact? impact,string code,long active,long ended)
    {
        if(impact?.Relief is not {} list)return ended;
        foreach(var relief in list)
            if(relief.Code==code&&relief.Active==active)return Math.Min(ended,relief.Until);
        return ended;
    }
    /// <summary>Bounds of a persisted impact (<see cref="BgsModel.Deserialize"/>).</summary>
    internal static bool Valid(BgsFactionImpact? impact)
    {
        if(impact is null)return true;
        static bool Level(double v)=>double.IsFinite(v)&&Math.Abs(v)<=1;
        var states=impact.States??[];var relief=impact.Relief??[];
        static bool Code(string? code)=>code is {Length:>0 and <=64};
        static bool Span(long a,long b)=>a>=0&&b>=a&&b-a<=MaximumSpanTicks;
        return Level(impact.Economy)&&Level(impact.Security)&&states.Count<=MaximumStates&&relief.Count<=MaximumRelief
            &&states.All(x=>x is not null&&Code(x.Code)&&LiveStateSchedule.Kind(x.Code) is {Lane:not LiveLane.Event}&&Span(x.Pending,x.Active)&&Span(x.Active,x.Ended)&&x.Active<x.Ended)
            &&states.Select(x=>LiveStateSchedule.Kind(x.Code)!.Lane).Distinct().Count()==states.Count
            &&relief.All(x=>x is not null&&Code(x.Code)&&Crisis(x.Code)&&double.IsFinite(x.Tons)&&x.Tons is >=0 and <=1e9&&Span(x.Active,x.Until)&&Span(x.Until,x.Ended));
    }
}
