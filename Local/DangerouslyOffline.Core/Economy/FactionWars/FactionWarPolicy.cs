using System.Diagnostics;

namespace DangerouslyOffline.Core.Economy.FactionWars;

/// <summary>Today's view of one war for hosts (zones by stage, pilots, pay): stage, hottest point, stakes, counters and each side's pay multiplier.</summary>
public sealed record WarInfo(ulong System,string Type,string A,string B,int Stage,bool Hot,ulong StakeA,ulong StakeB,int Fought,int WonA,int WonB,string Winner,double PayA,double PayB)
{
    /// <summary>The war began with an incident (owner FW-D38): its stake settlement is a ground fight from Opening day 1.</summary>
    public bool Incident{get;init;}
    public string Cause{get;init;}="";
    public int StageDay{get;init;}
    public double OpenA{get;init;}
    public double OpenB{get;init;}
    /// <summary>The attacker is criminal: the war skips Escalation (a raid).</summary>
    public bool Raid{get;init;}
}

/// <summary>
/// The faction-wars model (docs/faction-wars/SPEC-2026-11-20.md 6, FW-R1..FW-R18) as a <see cref="BgsWarPolicy"/>: the tactical hooks run inside
/// the BGS tick of simulated systems (stage machine, background battle, upkeep and commitments, outcomes, draw nudge and cooldowns, conquest
/// sticks, occupation, relations, intervention declarations and foothold arrivals); the daily pass (<see cref="BeginDay"/> / <see cref="EndDay"/>,
/// single-threaded, sorted) credits income, runs strategic wars of unsimulated systems, foothold campaigns and target choice. Pure: no I/O, no
/// clock; every draw is <see cref="BgsModel.Unit"/>. Money moves through the <see cref="FactionLedger"/> journal applied at day end, so the order
/// systems tick in never matters.
/// </summary>
public sealed class FactionWarPolicy:BgsWarPolicy
{
    private readonly FactionWarOptions o;
    private readonly FactionWarWorld world;
    public FactionLedger Ledger{get;private set;}
    public FactionWarStats Stats{get;}=new();
    public FactionWarOptions Options=>o;
    public FactionWarWorld World=>world;
    /// <summary>True: strategic wars run in unsimulated systems (EDO_FACTION_WARS=2); false: tactical tier only (=1).</summary>
    public bool Strategic{get;init;}=true;
    /// <summary>Foothold campaigns (6.6.2) may be started.</summary>
    public bool Footholds{get;init;}=true;

    public FactionWarPolicy(FactionWarWorld world,FactionWarOptions? options=null,FactionLedger? ledger=null)
    {
        o=options??FactionWarOptions.Default;this.world=world;Ledger=ledger??new(o);
        Import();
    }

    // ------------------------------------------------------------------ persistence of the policy's own state (coordinator A5)
    /// <summary>Restores declared-war splits, supporters, campaigns and recent war ticks from a loaded ledger.</summary>
    private void Import()
    {
        var st=Ledger.State;
        if(st.FirstDay!=0){firstDay=st.FirstDay;anchorBlind=true;}
        foreach(var d in st.Declared)declaredShares[(d.System,d.A,d.B,d.Start)]=d.Share;
        foreach(var x in st.Supporters)supporters.Add((x.System,x.Faction,x.Side));
        foreach(var c in st.Campaigns){var cp=new Campaign{Target=c.Target,Outsider=c.Outsider,Start=c.Start,Calm=c.Calm,Days=c.Days,Missions=c.Missions};cp.Credits.AddRange(c.Credits??[]);campaigns.Add(cp);}
        foreach(var x in st.Stories)stories[(x.System,x.A,x.B,x.Start)]=x;
        foreach(var w in st.LastWars)lastWar[w.System]=w.Tick;
        // S3 (spec 10.1): the day the last pass ran and what it left for the ticks, restored from the stored day section.
        if(st.Day is {} day)
        {
            today=day.Tick;adopted=day.Adopted;DayId=day.Id;
            foreach(var p in day.Declarations??[]){if(!declarations.TryGetValue(p.System,out var l))declarations[p.System]=l=[];l.Add((p.A,p.B));}
            foreach(var p in day.Ignite??[])ignite.Add((p.System,p.A,p.B));
            foreach(var a in day.Arrivals??[])QueueArrival(a);
            foreach(var (anchor,days) in day.Quiet??[])quiet[anchor]=days;
            foreach(var (name,delta) in day.Presence??[])presenceDelta[name]=delta;
            foreach(var c in day.Consumed??[])consumed[(c.System,c.Tick)]=c;
            Ledger.ImportDay(day.Journal,day.Bonds,day.Keys);
        }
    }
    /// <summary>Copies the policy's own state into the ledger (recent war ticks older than the calm window are not needed: calm saturates).</summary>
    private void Export()
    {
        var st=Ledger.State;
        st.Declared=declaredShares.OrderBy(x=>x.Key.Item1).ThenBy(x=>x.Key.Item2,StringComparer.Ordinal).ThenBy(x=>x.Key.Item3,StringComparer.Ordinal).ThenBy(x=>x.Key.Item4)
            .Select(x=>new DeclaredShare{System=x.Key.Item1,A=x.Key.Item2,B=x.Key.Item3,Start=x.Key.Item4,Share=Math.Round(x.Value,6)}).ToList();
        st.Supporters=supporters.OrderBy(x=>x.System).ThenBy(x=>x.Supporter,StringComparer.Ordinal).ThenBy(x=>x.Side,StringComparer.Ordinal)
            .Select(x=>new SupporterRecord{System=x.System,Faction=x.Supporter,Side=x.Side}).ToList();
        st.Campaigns=campaigns.Select(c=>new CampaignRecord{Target=c.Target,Outsider=c.Outsider,Start=c.Start,Calm=Math.Round(c.Calm,4),Days=c.Days,Missions=c.Missions,Credits=c.Credits.ToList()}).ToList();
        st.Stories=stories.OrderBy(x=>x.Key.Item1).ThenBy(x=>x.Key.Item2,StringComparer.Ordinal).ThenBy(x=>x.Key.Item3,StringComparer.Ordinal).ThenBy(x=>x.Key.Item4).Select(x=>x.Value).ToList();
        st.LastWars=lastWar.Where(x=>today==long.MinValue||today-x.Value<o.CalmDays).OrderBy(x=>x.Key).Select(x=>new LastWarTick{System=x.Key,Tick=x.Value}).ToList();
        if(today==long.MinValue){st.Day=null;return;}
        static DayPair P(ulong s,string a,string b)=>new(){System=s,A=a,B=b};
        static List<T>? N<T>(List<T> list)=>list.Count==0?null:list;
        var (journal,bonds,keys)=Ledger.ExportDay();
        st.Day=new FactionWarDay{Tick=today,Adopted=adopted,Id=DayId,
            Declarations=N(declarations.OrderBy(x=>x.Key).SelectMany(x=>x.Value.Select(d=>P(x.Key,d.Attacker,d.Defender))).ToList()),
            Ignite=N(ignite.OrderBy(x=>x.Item1).ThenBy(x=>x.Item2,StringComparer.Ordinal).ThenBy(x=>x.Item3,StringComparer.Ordinal).Select(x=>P(x.Item1,x.Item2,x.Item3)).ToList()),
            Arrivals=N(arrivals.OrderBy(x=>x.Key).SelectMany(x=>x.Value.Select(a=>a.Store(x.Key,compact:true))).ToList()),
            Quiet=quiet.Count==0?null:new(quiet),Presence=presenceDelta.Count==0?null:new(presenceDelta,StringComparer.Ordinal),
            Journal=N(journal),Bonds=N(bonds),Keys=N(keys),Consumed=N(consumed.OrderBy(x=>x.Key.Item1).ThenBy(x=>x.Key.Item2).Select(x=>x.Value).ToList())};
    }
    /// <summary>The edo-fw/1 bytes with the policy's own state; <see cref="FactionLedger.SerializeRelations"/> and <see cref="FactionLedger.SerializeGovernance"/> are the other two maps.</summary>
    public byte[] Serialize(){Export();return Ledger.Serialize();}

    // ------------------------------------------------------------------ daily tables (rebuilt by BeginDay)
    private long today=long.MinValue;
    /// <summary>The tick of the last daily pass (long.MinValue before the first).</summary>
    public long PassTick=>today;
    /// <summary>S3: the id of the day's tables, stored with the day (a host shares <see cref="DayContext"/> by it); a new pass clears it.</summary>
    public string? DayId{get;set;}
    /// <summary>S3 P7: the news audience counts the factions a commander fought for within this many days (FW-D43 Q4).</summary>
    public const int FoughtForDays=30;
    /// <summary>S3 P7: a commander (key) fought for <paramref name="faction"/> on <paramref name="tick"/> (kept 30 days, at most 32 factions per commander).</summary>
    public void Fought(string key,string faction,long tick)
    {
        if(key.Length==0||faction.Length==0)return;
        var map=Ledger.State.FoughtFor??=new(StringComparer.Ordinal);
        if(!map.TryGetValue(key,out var list)){if(map.Count>=o.MaximumRecords)return;map[key]=list=[];}
        list.RemoveAll(x=>x.Faction==faction||tick-x.Tick>FoughtForDays);
        list.Add(new(){Faction=faction,Tick=tick});
        if(list.Count>32)list.RemoveRange(0,list.Count-32);
    }
    private void PruneFought(long tick)
    {
        if(Ledger.State.FoughtFor is not {} map)return;
        foreach(var key in map.Keys.ToArray()){map[key].RemoveAll(x=>tick-x.Tick>FoughtForDays);if(map[key].Count==0)map.Remove(key);}
        if(map.Count==0)Ledger.State.FoughtFor=null;
    }
    // Fronts, presence, owned positions and the systems of the day are built by the pass as new maps and only read by the ticks, so one day's
    // context is shared by every copy of the policy that day (S3, DayContext); presence changes of the ticks are a separate, stored delta.
    private Dictionary<string,int> fronts=new(StringComparer.Ordinal);
    private Dictionary<string,int> presenceCount=new(StringComparer.Ordinal);
    private readonly Dictionary<string,int> presenceDelta=new(StringComparer.Ordinal);
    private int Presence(string name)=>presenceCount.GetValueOrDefault(name)+presenceDelta.GetValueOrDefault(name);
    private void AddPresence(string name,int delta)=>presenceDelta[name]=presenceDelta.GetValueOrDefault(name)+delta;
    private Dictionary<string,List<(double X,double Y,double Z)>> ownedAt=new(StringComparer.Ordinal);
    /// <summary>What each (system, tick) took from the day's lists (S3, spec 10.1 point 2): a replay of the key gets the same back.</summary>
    private readonly Dictionary<(ulong,long),DayConsumed> consumed=new();
    private readonly Dictionary<ulong,List<(string Attacker,string Defender)>> declarations=new();
    private readonly Dictionary<ulong,List<Arrival>> arrivals=new();
    private readonly Dictionary<(ulong,string,string),WarInfo> info=new();
    private readonly Dictionary<ulong,long> lastWar=new();
    private readonly Dictionary<(ulong,string,string,long),Track> tracks=new();
    private readonly List<Campaign> campaigns=[];
    /// <summary>Who supported whom in which system (dynamic relations at the war's end).</summary>
    private readonly HashSet<(ulong System,string Supporter,string Side)> supporters=[];
    /// <summary>The attacker's share of the pair's joint influence before a declared war set them equal (FW-D33).</summary>
    private readonly Dictionary<(ulong,string,string,long),double> declaredShares=new();
    private bool adopted;
    public IReadOnlyCollection<WarInfo> Today=>info.Values;
    public WarInfo? Info(ulong system,string a,string b)=>info.GetValueOrDefault((system,a,b))??info.GetValueOrDefault((system,b,a));
    public int Fronts(string faction)=>fronts.GetValueOrDefault(faction);
    public IReadOnlyList<Campaign> Campaigns=>campaigns;
    public int MaxFronts(double income)=>Math.Clamp(1+(int)Math.Floor(Math.Log2(1+Math.Max(0,income)/o.FrontIncomeScale)),1,o.MaximumFronts);

    private sealed class Track
    {
        public required long Start;public int Opening,Escalation;public bool Hot,Declared,Pack,Strategic,Raid;public int Gap=-1;
        public WarOutcome Outcome;public string Type="";
    }
    public sealed class Campaign
    {
        public required ulong Target{get;init;}
        public required string Outsider{get;init;}
        public required long Start{get;init;}
        public required double Calm{get;init;}
        public int Days{get;set;}
        public double Missions{get;set;}
        /// <summary>Commanders' foothold missions (owner FW-D40): key, resolved name, missions.</summary>
        public List<StoryCredit> Credits{get;}=[];
    }
    private sealed record Arrival(string Outsider,double Influence,double Calm,long? Start,string[]? HeroKeys)
    {
        // The pending queue is compacted on disk. A consumed entry must replay the exact values the tick used.
        internal DayArrival Store(ulong system,bool compact=false)=>new(){System=system,Outsider=Outsider,
            Influence=compact?Math.Round(Influence,6):Influence,Calm=compact?Math.Round(Calm,6):Calm,CampaignStart=Start,HeroKeys=HeroKeys};
    }
    private void QueueArrival(DayArrival a)
    {
        if(!arrivals.TryGetValue(a.System,out var list))arrivals[a.System]=list=[];
        list.Add(new(a.Outsider,a.Influence,a.Calm,a.CampaignStart,a.HeroKeys));
    }

    // ------------------------------------------------------------------ helpers
    private static BgsFaction? Find(BgsSystemState s,string name)=>s.Factions.FirstOrDefault(f=>f.Name==name&&!f.Gone);
    private FactionTraits Traits(BgsFaction f)=>FactionTraits.Of(f);
    private FactionTraits Traits(string name)=>world.Traits(name)??new("","","");
    private readonly Dictionary<string,Alignment> profiles=new(StringComparer.Ordinal);
    /// <summary>The static ideological base of two factions (6.6.1, FW-D27) from their cached alignment profiles (cheap arithmetic per pair).</summary>
    public int BaseScore(string a,string b)=>Relations.Base(Profile(a),Profile(b));
    /// <summary>The relation of two factions now: static base plus the dynamic part of the ledger.</summary>
    public Relation RelationOf(string a,string b)=>Relations.Of(BaseScore(a,b)+(Ledger.BondCount==0?0:Ledger.Bond(a,b)),o);
    /// <summary>Round 4 (pass time): relations memoised during the target choice of one daily pass (no bond changes there: the strategic tier, which
    /// moves bonds, runs before it, and the tick journal is applied at day end).</summary>
    private Dictionary<(string,string),Relation>? relCache;
    private Relation Rel(string a,string b)
    {
        if(relCache is null)return RelationOf(a,b);
        if(!relCache.TryGetValue((a,b),out var r))relCache[(a,b)]=r=RelationOf(a,b);
        return r;
    }
    public Alignment Profile(string faction)
    {
        if(profiles.TryGetValue(faction,out var p))return p;
        if(profiles.Count>500_000)profiles.Clear();
        return profiles[faction]=Relations.Profile(Traits(faction));
    }
    /// <summary>Pairs whose dynamic part changed their relation class from the static one (6.6.1 flips).</summary>
    public int Flips()=>Ledger.BondCount==0?0:BondPairs().Count(x=>Relations.Of(BaseScore(x.A,x.B),o)!=RelationOf(x.A,x.B));
    private IEnumerable<(string A,string B)> BondPairs()=>Ledger.BondKeys;
    /// <summary>W_sys × the system's prosperity under its controller (6.10).</summary>
    public double Wealth(ulong system)=>(world.Wealth.Find(system)?.Total??0)*Prosperity(system);
    public double Prosperity(ulong system)=>Ledger.Governance(system)?.Prosperity??1.0;
    private double Value(BgsAsset a)=>o.Asset(a.Rank);
    private double SystemWealth(BgsSystemState s)=>(world.Wealth.Find(s.Address)?.Total??o.WealthScale*(WealthIndex.PopulationTerm(s.Population,o)+s.Assets.Sum(Value)))*Prosperity(s.Address);
    private double Economy(ulong system,ulong market)=>world.Wealth.Find(system)?.Markets.TryGetValue(market,out var m)==true?m.Economy:1.0;
    private bool Military(ulong system,IEnumerable<ulong> owned)
    {
        var w=world.Wealth.Find(system);
        return w is not null&&owned.Any(m=>MilitaryMarkets.Contains((system,m))||world.Military?.Invoke(system,m)==true);
    }
    /// <summary>Markets with a Military economy (registered by the host with the wealth index; see <see cref="MarkMilitary"/>).</summary>
    private readonly HashSet<(ulong,ulong)> MilitaryMarkets=[];
    public void MarkMilitary(ulong system,ulong market)=>MilitaryMarkets.Add((system,market));
    private double Distance(string faction,ulong system)
    {
        if(world.Wealth.Find(system)?.Coords is not {} at||!ownedAt.TryGetValue(faction,out var list)||list.Count==0)return o.RangeLy;
        var best=double.MaxValue;
        foreach(var p in list)best=Math.Min(best,FactionWarWorld.Distance(at,p));
        return best;
    }
    private static double Round(double v)=>BgsModel.Round(v);
    private static void MoveBase(BgsFaction f,double delta)=>f.Base=Round(Math.Clamp(f.Base+delta,0,1));

    // ------------------------------------------------------------------ tactical hooks
    internal override bool Step(BgsSystemState s,BgsConflict c,long k,BgsOptions bo,BgsEffects ea,BgsEffects eb)
    {
        var t0=Stopwatch.GetTimestamp();
        try{return StepCore(s,c,k,bo,ea,eb);}
        finally{Stats.PolicyTicks++;Stats.PolicyMilliseconds+=Stopwatch.GetElapsedTime(t0).TotalMilliseconds;}
    }
    private bool StepCore(BgsSystemState s,BgsConflict c,long k,BgsOptions bo,BgsEffects ea,BgsEffects eb)
    {
        if(c.Stage is null)
        {
            if(c.Phase==BgsModel.Recovering)return false;     // a flat recovering day (seeded): today's rule ends it
            c.Stage=c.Phase==BgsModel.Pending?WarProgress.Preparation:WarProgress.Opening;c.StageDay=0;
            TrackOf(s.Address,c,pack:true);
            BeginStory(s,c,k,bo);
        }
        if(o.OccupationAtWar>0&&lastAtWarPush.GetValueOrDefault(s.Address,long.MinValue)!=k){lastAtWarPush[s.Address]=k;PushAtWar(s,bo);}
        var wsys=SystemWealth(s);
        var a=Find(s,c.A);var b=Find(s,c.B);
        if(a is null||b is null)return false;
        var track=TrackOf(s.Address,c);
        if(c.Stage==WarProgress.WindDown)
        {
            Ledger.Spend(c.A,o.Upkeep[3]*wsys,false);Ledger.Spend(c.B,o.Upkeep[3]*wsys,false);
            SamplePay(s,c,a,b,WarProgress.WindDown,k,wsys);
            Publish(s,c,k,wsys);
            if(k>=c.Until){s.Conflicts.Remove(c);Close(s.Address,c,k,track);}
            return true;
        }
        var stage=c.Stage.Value;
        var p=new WarProgress{Stage=stage,StageDay=c.StageDay,Fought=c.Fought,WonA=c.WonA,WonB=c.WonB,OpenA=c.OpenA,OpenB=c.OpenB,Hot=c.Hot,OneSided=c.OneSided};
        var input=default(WarDayInput);
        bool desperateA=false,desperateB=false;
        if(stage is WarProgress.Opening or WarProgress.Escalation)
        {
            var (ca,da)=Commitment(s,c,a,true);var (cb,db)=Commitment(s,c,b,false);
            desperateA=da;desperateB=db;
            c.CommitA=Round(ca);c.CommitB=Round(cb);
            var sa=Strength(s,a,true,ca+Support(s,a,b));var sb=Strength(s,b,false,cb+Support(s,b,a));
            var bg=WarStrength.Battle(sa,sb,s.Address,k,c.A,c.B,o);
            var (pa,sa2)=Score(ea);var (pb,sb2)=Score(eb);
            // Q9 (FW-D39): the opening is decided by space combat and missions, and by ground zones where an incident start opened one.
            input=new(pa,pb,sa2,sb2,o.OpeningKill*ea.WarKills+o.OpeningMission*ea.CombatMissions+o.OpeningGroundZone*ea.GroundZones,
                o.OpeningKill*eb.WarKills+o.OpeningMission*eb.CombatMissions+o.OpeningGroundZone*eb.GroundZones,bg,
                Relations.CharacterOf(a.Ethos)==Character.Criminal,da&&db);
            if(StoryOf(s.Address,c) is {} story)
            {
                if(stage==WarProgress.Opening){story.OpenA+=input.OpenA+(bg>0?o.OpeningBackground:0);story.OpenB+=input.OpenB+(bg<0?o.OpeningBackground:0);}
                story.PrimaryA+=pa+(bg>0?o.DayBackground:0);story.PrimaryB+=pb+(bg<0?o.DayBackground:0);
            }
            Ledger.Spend(c.A,ca,da,o.WearinessPerWarDay);Ledger.Spend(c.B,cb,db,o.WearinessPerWarDay);
        }
        Ledger.Spend(c.A,o.Upkeep[stage]*wsys,desperateA);Ledger.Spend(c.B,o.Upkeep[stage]*wsys,desperateB);
        var r=WarStages.Tick(p,input,o);
        c.Stage=p.Stage;c.StageDay=p.StageDay;c.Fought=p.Fought;c.WonA=p.WonA;c.WonB=p.WonB;c.OpenA=Round(p.OpenA);c.OpenB=Round(p.OpenB);c.Hot=p.Hot;c.OneSided=p.OneSided;
        if(r.Activated){c.Phase=BgsModel.Active;c.ActiveSinceUnix=BgsModel.TickUnix(s.Address,k,bo);}
        if(r.Fought)
        {
            if(stage==WarProgress.Opening)track.Opening++;else track.Escalation++;
            if(stage==WarProgress.Escalation&&track.Escalation==1)track.Gap=Math.Abs(c.WonA-c.WonB);
            // Capture points of won war days (ONF-20) are a ground matter: only in Escalation, where ground zones exist (6.3); a repelled or blitzed
            // opening moves no settlement besides its stake (FW-D21).
            if(r.Day!=0&&stage==WarProgress.Escalation)BgsModel.BackgroundPoint(s,c,r.Day>0,k,bo);
        }
        if(r.StageChanged&&p.Stage==WarProgress.Escalation)Story(s.Address,c,k,bo,"escalation");
        if(r.BecameHot)Story(s.Address,c,k,bo,"peak");
        if(c.Hot)track.Hot=true;
        track.Raid=input.Raid;
        if(r.Outcome!=WarOutcome.None)Conclude(s,c,k,bo,p,r.Outcome,a,b,wsys,track);
        SamplePay(s,c,a,b,stage,k,wsys);
        Publish(s,c,k,wsys);
        return true;
    }
    /// <summary>6.1 war day score under the switch: missions count toward victory (FW-D6); the side's CombatMissions bucket holds its war missions.</summary>
    private (double Primary,double Secondary) Score(BgsEffects e)=>(0.1*e.WarKills+0.025*e.GroundKills+BgsModel.GroundZoneScore*e.GroundZones+o.DayMission*e.CombatMissions,
        (e.Bonds+e.Bounty)/1_000_000+0.1*(e.Missions+e.CombatMissions));

    /// <summary>6.4 daily commitment of a side and whether it is desperate.</summary>
    private (double Commit,bool Desperate) Commitment(BgsSystemState s,BgsConflict c,BgsFaction side,bool attacker)
    {
        var self=attacker?c.WonA:c.WonB;var enemy=attacker?c.WonB:c.WonA;
        var stake=attacker?c.StakeA:c.StakeB;
        var desperate=enemy-self>=o.LeadDays||stake!=0&&(s.Controller==side.Name&&BgsModel.Stake(s,side.Name)==stake
            ||world.Home(side.Name)==s.Address&&s.Assets.Count(x=>x.Owner==side.Name)==1);
        var rate=desperate?o.CommitDesperate:self-enemy>=o.LeadDays?o.CommitLeading:o.CommitNormal;
        if(!attacker&&Relations.CharacterOf(side.Ethos)==Character.Social)rate*=o.SocialDefence;
        var treasury=Ledger.Treasury(side.Name);
        var basis=treasury>0?treasury:desperate&&!Ledger.AtDebtFloor(side.Name)?Math.Max(0,Ledger.DebtFloor(side.Name)-Ledger.Debt(side.Name)):0;
        return (rate*basis/Math.Max(1,fronts.GetValueOrDefault(side.Name)),desperate);
    }
    /// <summary>6.6.1: allies of a side present in the system add 25% of their own commitment capacity and pay it (allies of both sides stay out).</summary>
    private double Support(BgsSystemState s,BgsFaction side,BgsFaction enemy)
    {
        double sum=0;
        foreach(var x in s.Factions)
        {
            if(x.Gone||x.Name==side.Name||x.Name==enemy.Name)continue;
            if(Rel(x.Name,side.Name)!=Relation.Allied||Rel(x.Name,enemy.Name)==Relation.Allied)continue;
            var capacity=o.CommitNormal*Math.Max(0,Ledger.Treasury(x.Name))/Math.Max(1,fronts.GetValueOrDefault(x.Name));
            var support=o.AllySupport*capacity;
            if(support<=0)continue;
            sum+=support;Ledger.Spend(x.Name,support,false);
            if(supporters.Count<100_000)supporters.Add((s.Address,x.Name,side.Name));
        }
        return sum;
    }
    private double Strength(BgsSystemState s,BgsFaction side,bool attacker,double commit)
    {
        var owned=s.Assets.Where(x=>x.Owner==side.Name).Select(x=>x.Market).ToArray();
        var distance=owned.Length>0?0:Distance(side.Name,s.Address);
        return WarStrength.Strength(commit,world.Home(side.Name)==s.Address,s.Controller==side.Name,attacker,distance,Military(s.Address,owned),o);
    }

    /// <summary>The outcome of a war (6.1, 6.7, FW-D21, FW-D25): blitz/decided transfer the loser's stake and swing ±1.5 pp; repelled swings 1.5 pp from the
    /// attacker to the defender and sinks the attacker's penalty; a draw nudges 1 pp to the defender and tires both. Every swing also moves Base.</summary>
    private void Conclude(BgsSystemState s,BgsConflict c,long k,BgsOptions bo,WarProgress p,WarOutcome outcome,BgsFaction a,BgsFaction b,double wsys,Track track)
    {
        c.Phase=BgsModel.Recovering;c.Until=k+o.WindDownTicks;
        BgsModel.EndContest(s,c.A,c.B);
        // A declared war showed both sides equal (like the official pending pairs); its end gives the pair back its pre-war split of their joint
        // influence (FW-D33), so declaring is no influence gift. Base never moved.
        if(declaredShares.Remove((s.Address,c.A,c.B,c.Start),out var shareA))
        {
            var joint=a.Influence+b.Influence;a.Influence=Round(joint*shareA);b.Influence=Round(joint-a.Influence);
        }
        var side=WarStages.Winner(p,outcome);
        track.Outcome=side==0?WarOutcome.Draw:outcome;
        StoryOutcome(s,c,k,bo,outcome,side);
        // 6.6.1 dynamic part (FW-D27): opponents drift apart, the supporters of each side toward it, enemies of the loser toward the winner.
        Ledger.BondLater(c.A,c.B,side==0?o.DynamicDrawOpponents:o.DynamicOpponents);
        foreach(var (sys,supporter,supported) in supporters.Where(x=>x.System==s.Address&&(x.Side==c.A||x.Side==c.B)).ToArray())
        {Ledger.BondLater(supporter,supported,o.DynamicSupporters);supporters.Remove((sys,supporter,supported));}
        if(side!=0)
        {
            var (w,l)=side>0?(c.A,c.B):(c.B,c.A);
            foreach(var x in s.Factions.Where(f=>!f.Gone&&f.Name!=w&&f.Name!=l))
                if(Rel(x.Name,l)==Relation.Hostile)Ledger.BondLater(x.Name,w,o.DynamicSharedEnemy);
        }
        if(side==0)
        {
            c.Winner="";
            Swing(b,a,o.DrawNudge,bo.Floor);
            Ledger.Spend(c.A,0,false,o.WearinessPerDraw);Ledger.Spend(c.B,0,false,o.WearinessPerDraw);
            Ledger.Cool(s.Address,c.A,c.B,k+o.CooldownDrawDays);Ledger.Fought(s.Address,c.A,c.B,k);
            return;
        }
        var (winner,loser)=side>0?(a,b):(b,a);
        c.Winner=winner.Name;
        Ledger.Cool(s.Address,c.A,c.B,k+o.CooldownDecidedDays);Ledger.Fought(s.Address,c.A,c.B,k);
        Ledger.Beaten(loser.Name,winner.Name,k);
        if(outcome==WarOutcome.Repelled)
        {
            Swing(b,a,o.RepelSwing,bo.Floor);
            Ledger.Spend(c.A,o.RepelPenaltyDays*o.Upkeep[1]*wsys,false);
            return;
        }
        var stake=side>0?c.StakeB:c.StakeA;
        if(stake!=0&&s.Assets.FirstOrDefault(x=>x.Market==stake) is {} asset&&asset.Owner==loser.Name)
        {
            if(loser.Name==s.Controller&&BgsModel.Stake(s,loser.Name)==stake)s.Controller=winner.Name;
            asset.Owner=winner.Name;
            Ledger.Captured(winner.Name,stake,k);
        }
        Swing(winner,loser,bo.PostConflictSwing,bo.Floor);
    }
    /// <summary>Moves influence from <paramref name="from"/> to <paramref name="to"/> (never below the floor) and their Base with it (conquest sticks).</summary>
    private static void Swing(BgsFaction to,BgsFaction from,double amount,double floor)
    {
        var x=Math.Max(0,Math.Min(amount,from.Influence-floor));
        to.Influence=Round(to.Influence+x);from.Influence=Round(from.Influence-x);
        MoveBase(to,x);MoveBase(from,-x);
    }
    private void Publish(BgsSystemState s,BgsConflict c,long k,double wsys)
    {
        var (ma,mb)=(Multiplier(s,c,c.A,true,wsys),Multiplier(s,c,c.B,false,wsys));
        var story=StoryOf(s.Address,c);
        info[(s.Address,c.A,c.B)]=new(s.Address,c.Type,c.A,c.B,c.Stage??-1,c.Hot,c.StakeA,c.StakeB,c.Fought,c.WonA,c.WonB,c.Winner,ma,mb){Incident=(story?.Incident??false)||c.Ignited,Cause=story?.Cause??"",StageDay=c.StageDay,OpenA=c.OpenA,OpenB=c.OpenB,
            Raid=Find(s,c.A) is {} attacker&&Relations.CharacterOf(attacker.Ethos)==Character.Criminal};
    }
    /// <summary>6.4 WarPay M of one side today.</summary>
    private double Multiplier(BgsSystemState s,BgsConflict c,string side,bool attacker,double wsys)
    {
        var stake=attacker?c.StakeA:c.StakeB;
        double stakeShare=0;
        if(stake!=0&&s.Assets.FirstOrDefault(x=>x.Market==stake) is {} asset)
        {
            var sumA=s.Assets.Sum(Value);
            var assetIncome=sumA>0?wsys*o.AssetShareWeight*Value(asset)/sumA*Economy(s.Address,stake):0;
            var income=Ledger.Income(side);
            stakeShare=income>0?assetIncome/income:1;
        }
        var loserWind=c.Stage==WarProgress.WindDown&&c.Winner.Length>0&&c.Winner!=side;
        return WarPay.Multiplier(attacker?c.WonA:c.WonB,attacker?c.WonB:c.WonA,c.Fought,stakeShare,loserWind,Ledger.AtDebtFloor(side),o);
    }
    /// <summary>The modelled offer stream (harness): each side, each family of the stage, one offer a day with a sampled premium (60% none, 25% ×1.15,
    /// 15% ×1.4; planetary families ×1.3 on top), capped at 3.0.</summary>
    private void SamplePay(BgsSystemState s,BgsConflict c,BgsFaction a,BgsFaction b,int stage,long k,double wsys)
    {
        foreach(var (side,attacker) in new[]{(a,true),(b,false)})
        {
            var m=Multiplier(s,c,side.Name,attacker,wsys);
            var self=attacker?c.WonA:c.WonB;var enemy=attacker?c.WonB:c.WonA;
            var role=c.Stage==WarProgress.WindDown?(c.Winner.Length==0?"draw":c.Winner==side.Name?"winner":"loser"):self>enemy?"leader":self<enemy?"trailer":"level";
            Stats.For($"{stage}|{role}|M").Add(m);
            Stats.For($"{stage}|all|M").Add(m);
            Stats.For("all|all|M").Add(m);
            foreach(var (family,factor,covert,planetary) in WarPay.Families(stage,o))
            {
                var premium=WarPay.Premium(BgsModel.Unit(s.Address,k,"fw-premium|"+family+"|"+side.Name),planetary,o);
                // Q3: ordinary war missions under the 2.6 cap; the covert band is reported on its own (its cap 3.0).
                if(covert){Stats.For("covert|all|combined").Add(WarPay.CovertCombined(m,premium,o));Stats.WarOffers++;continue;}
                var combined=WarPay.Combined(factor,m,premium,o);
                Stats.For($"{stage}|all|combined").Add(combined);
                Stats.For("all|all|combined").Add(combined);
                Stats.WarOffers++;
            }
            if(stage is WarProgress.Opening or WarProgress.Escalation)
            {
                var income=Ledger.Income(side.Name);
                // Q4: what a 50 MCr/day pilot can draw from this giver in a day, as a share of its income.
                if(income>0)Stats.PilotShare.Add(Math.Min(50,WarPay.DailyCap(income,o))/income*100);
            }
        }
    }

    private Track TrackOf(ulong system,BgsConflict c,bool pack=false,bool declared=false)
    {
        var key=(system,c.A,c.B,c.Start);
        if(!tracks.TryGetValue(key,out var t))tracks[key]=t=new(){Start=c.Start,Pack=pack,Declared=declared,Type=c.Type};
        return t;
    }
    private void Close(ulong system,BgsConflict c,long k,Track t)
    {
        Story(system,c,k,null,"winddown");
        stories.Remove((system,c.A,c.B,c.Start));
        tracks.Remove((system,c.A,c.B,c.Start));
        Stats.AddWar(new(system,t.Type,c.A,c.B,t.Start,k,t.Opening,t.Escalation,t.Outcome,t.Hot,t.Gap,t.Strategic,t.Declared,t.Pack,t.Raid));
    }
    internal override void Removed(BgsSystemState s,BgsConflict c,long k)
    {
        tracks.Remove((s.Address,c.A,c.B,c.Start));declaredShares.Remove((s.Address,c.A,c.B,c.Start));stories.Remove((s.Address,c.A,c.B,c.Start));
        supporters.RemoveWhere(x=>x.System==s.Address&&(x.Side==c.A||x.Side==c.B));
    }

    // ------------------------------------------------------------------ occupation (6.7, FW-D25)
    /// <summary>The largest bloc of pairwise-allied asset owners of a system and its share of ΣA (greedy by owned value).</summary>
    public (HashSet<string> Members,double Share,string Leader) Bloc(IEnumerable<(string Owner,double Value)> assets)
    {
        var owned=new Dictionary<string,double>(StringComparer.Ordinal);double sum=0;
        foreach(var (owner,value) in assets){sum+=value;if(owner.Length>0)owned[owner]=owned.GetValueOrDefault(owner)+value;}
        if(sum<=0||owned.Count==0)return ([],0,"");
        var order=owned.OrderByDescending(x=>x.Value).ThenBy(x=>x.Key,StringComparer.Ordinal).Select(x=>x.Key).ToArray();
        HashSet<string> best=[];double bestShare=-1;var leader="";
        foreach(var seed in order)
        {
            var members=new List<string>{seed};
            foreach(var other in order)
                if(other!=seed&&members.All(m=>Rel(m,other)==Relation.Allied))members.Add(other);
            var share=members.Sum(m=>owned[m])/sum;
            if(share>bestShare+1e-12){bestShare=share;best=members.ToHashSet(StringComparer.Ordinal);leader=seed;}
        }
        return (best,bestShare,leader);
    }
    internal override bool Influence(BgsSystemState s,long k,BgsOptions bo,List<BgsFaction> free)
    {
        var t0=Stopwatch.GetTimestamp();
        var changed=false;
        try
        {
            var (bloc,share,leader)=Bloc(s.Assets.Select(x=>(x.Owner,Value(x))));
            if(share<o.OccupationShare||leader.Length==0)return false;
            var receivers=free.Where(f=>bloc.Contains(f.Name)).ToList();
            if(receivers.Count==0)return false;
            foreach(var f in free)
            {
                if(bloc.Contains(f.Name)||Rel(f.Name,leader)==Relation.Allied)continue;
                var loss=Math.Min(Math.Max(0,f.Influence-bo.Floor),o.OccupationFixed+o.OccupationRate*f.Influence);
                if(loss>1e-9)
                {
                    f.Influence-=loss;MoveBase(f,-loss);
                    var total=receivers.Sum(x=>x.Influence);
                    foreach(var x in receivers){var part=total>0?loss*x.Influence/total:loss/receivers.Count;x.Influence+=part;MoveBase(x,part);}
                    Stats.OccupationInfluenceMoved+=loss;Stats.AddPushed(s.Address,f.Name);changed=true;
                }
                // Below 7% with assets left (non-natives only): one asset every 3 days, the least valuable first, to the bloc's most influential member.
                if(f.Native||f.Influence>=o.ConflictMinimum||!BgsModel.Owns(s,f.Name))continue;
                if((ulong)(k+(long)(BgsModel.Unit(s.Address,0,"fw-occupy|"+f.Name)*o.OccupationAssetDays))%(ulong)o.OccupationAssetDays!=0)continue;
                var taker=receivers.OrderByDescending(x=>x.Influence).ThenBy(x=>x.Name,StringComparer.Ordinal).First();
                var asset=s.Assets.Where(x=>x.Owner==f.Name).OrderByDescending(x=>x.Rank).ThenBy(x=>x.Market).First();
                if(f.Name==s.Controller&&BgsModel.Stake(s,f.Name)==asset.Market)s.Controller=taker.Name;
                asset.Owner=taker.Name;
                Ledger.Captured(taker.Name,asset.Market,k);
                Stats.OccupationAssetsMoved++;changed=true;
            }
            return changed;
        }
        finally{Stats.PolicyMilliseconds+=Stopwatch.GetElapsedTime(t0).TotalMilliseconds;}
    }

    /// <summary>
    /// Round 4 (FW-D44, the push-out root cause): under occupation the occupier's expansion tax goes only to its bloc, to factions allied with the
    /// bloc's leader and to natives, never to the factions the occupation pushes out. The trace showed the flat rule handing the 13–15 point tax to
    /// those outsiders every 13 days, which lifted them back over 7% and cancelled their retreat. With no such receiver the occupier keeps the tax.
    /// </summary>
    internal override bool ExpansionTax(BgsSystemState s,BgsFaction f,double take,BgsOptions bo)
    {
        var (bloc,share,leader)=Bloc(s.Assets.Select(x=>(x.Owner,Value(x))));
        if(share<o.OccupationShare||leader.Length==0||!bloc.Contains(f.Name))return false;
        var receivers=BgsModel.Unlocked(s,f).Where(x=>bloc.Contains(x.Name)||x.Native||Rel(x.Name,leader)==Relation.Allied).ToList();
        Stats.ExpansionTaxesKept++;
        var total=receivers.Sum(x=>x.Influence);
        if(take<=0||total<=0)return true;
        f.Influence-=take;
        foreach(var x in receivers)x.Influence+=take*x.Influence/total;
        return true;
    }
    private readonly Dictionary<ulong,long> lastAtWarPush=new();
    /// <summary>
    /// Round 3 (FW-D42 Q3): under occupation a faction locked in a war or civil war is pushed out too, at <see cref="FactionWarOptions.OccupationAtWar"/>
    /// of the normal daily loss, to the bloc's free members. It runs in the conflict step (before the tick's influence step measures the free total, so
    /// the BGS settle keeps the moved influence); assets do not move while the faction fights.
    /// </summary>
    private void PushAtWar(BgsSystemState s,BgsOptions bo)
    {
        var (bloc,share,leader)=Bloc(s.Assets.Select(x=>(x.Owner,Value(x))));
        if(share<o.OccupationShare||leader.Length==0)return;
        var locked=s.Conflicts.Where(c=>c.Phase!=BgsModel.Recovering).SelectMany(c=>new[]{c.A,c.B}).ToHashSet(StringComparer.Ordinal);
        // Locked only: a faction in a war's wind-down is free again and the normal occupation of the influence step takes it.
        var atWar=s.Conflicts.Where(c=>c.Type is BgsModel.War or BgsModel.CivilWar&&c.Phase!=BgsModel.Recovering).SelectMany(c=>new[]{c.A,c.B}).ToHashSet(StringComparer.Ordinal);
        var receivers=s.Factions.Where(f=>!f.Gone&&bloc.Contains(f.Name)&&!locked.Contains(f.Name)).ToList();
        if(receivers.Count==0)return;
        foreach(var f in s.Factions)
        {
            if(f.Gone||!atWar.Contains(f.Name)||bloc.Contains(f.Name)||Rel(f.Name,leader)==Relation.Allied)continue;
            var loss=Round(o.OccupationAtWar*Math.Min(Math.Max(0,f.Influence-bo.Floor),o.OccupationFixed+o.OccupationRate*f.Influence));
            if(loss<=1e-9)continue;
            // Rounded like a swing: the locked faction is not settled by the influence step.
            f.Influence=Round(f.Influence-loss);MoveBase(f,-loss);
            var total=receivers.Sum(x=>x.Influence);
            foreach(var x in receivers){var part=total>0?loss*x.Influence/total:loss/receivers.Count;x.Influence+=part;MoveBase(x,part);}
            Stats.OccupationInfluenceMoved+=loss;Stats.OccupationAtWarMoved+=loss;
        }
    }

    // ------------------------------------------------------------------ triggers, declarations, arrivals
    internal override bool Allow(BgsSystemState s,BgsFaction attacker,BgsFaction defender,string type,long k)
    {
        if(type is not(BgsModel.War or BgsModel.CivilWar))return true;
        if(Rel(attacker.Name,defender.Name)==Relation.Allied){Stats.TriggerBlockedAllied++;return false;}
        if(Ledger.Cooling(s.Address,attacker.Name,defender.Name,k)){Stats.TriggerBlockedCooldown++;return false;}
        return true;
    }
    internal override void Started(BgsSystemState s,BgsConflict c,long k)
    {
        if(c.Type is not(BgsModel.War or BgsModel.CivilWar))return;
        c.Stage=WarProgress.Preparation;c.StageDay=0;
        if(Rel(c.A,c.B)==Relation.Allied)Stats.AlliedWarsStarted++;
        TrackOf(s.Address,c);
        BeginStory(s,c,k,null);
        Stats.TriggerStarts++;
        lastWar[s.Address]=k;
    }
    /// <summary>A war the policy declares (intervention case a, a foothold war): influences set equal like the trigger (148/148 official pending pairs).</summary>
    private bool StartWar(BgsSystemState s,BgsFaction attacker,BgsFaction defender,long k,HashSet<string> busy,bool declared)
    {
        if(busy.Contains(attacker.Name)||busy.Contains(defender.Name)||s.Conflicts.Count>=o.MaximumConflicts
           ||attacker.Influence<o.ConflictMinimum||defender.Influence<o.ConflictMinimum||Ledger.Cooling(s.Address,attacker.Name,defender.Name,k)
           ||Rel(attacker.Name,defender.Name)==Relation.Allied||BgsModel.Stake(s,defender.Name)==0&&BgsModel.Stake(s,attacker.Name)==0)return false;
        var type=BgsModel.Type(attacker,defender);
        if(type==BgsModel.Election)type=BgsModel.War;     // a declared war is a war even between like ethos
        var sum=attacker.Influence+defender.Influence;
        if(o.RestoreDeclaredInfluence&&sum>0&&declaredShares.Count<100_000)declaredShares[(s.Address,attacker.Name,defender.Name,k)]=attacker.Influence/sum;
        var mean=Round(sum/2);attacker.Influence=mean;defender.Influence=mean;
        var residue=Round(sum-2*mean);
        if(residue!=0&&BgsModel.Unlocked(s).Where(f=>f!=attacker&&f!=defender).MaxBy(f=>f.Influence) is {} other)other.Influence=Round(other.Influence+residue);
        var c=new BgsConflict{Type=type,A=attacker.Name,B=defender.Name,Phase=BgsModel.Pending,Until=k+1,StakeA=BgsModel.Stake(s,attacker.Name),
            StakeB=BgsModel.Stake(s,defender.Name),Start=k,Stage=WarProgress.Preparation};
        s.Conflicts.Add(c);
        busy.Add(attacker.Name);busy.Add(defender.Name);
        TrackOf(s.Address,c,declared:declared);
        BeginStory(s,c,k,null);
        lastWar[s.Address]=k;
        return true;
    }
    /// <summary>S3 (spec 10.1 point 2): the tick's effects carry the key (system, tick). A key the ledger already holds is a replay: what that tick consumed
    /// of the day's lists is given back, so the replay consumes the same and its journal entries are not added twice.</summary>
    internal override void BeginTick(BgsSystemState s,long k)
    {
        Ledger.BeginKey(s.Address,k);
        if(!Ledger.Replaying||!consumed.Remove((s.Address,k),out var back))return;
        foreach(var a in back.Arrivals??[])QueueArrival(a);
        foreach(var p in back.Declarations??[]){if(!declarations.TryGetValue(p.System,out var l))declarations[p.System]=l=[];l.Add((p.A,p.B));}
        foreach(var p in back.Ignite??[])ignite.Add((p.System,p.A,p.B));
    }
    private DayConsumed Consumed(ulong system,long k)
    {
        if(!consumed.TryGetValue((system,k),out var c))consumed[(system,k)]=c=new(){System=system,Tick=k};
        return c;
    }
    internal override bool Declare(BgsSystemState s,long k,BgsOptions bo,HashSet<string> busy)
    {
        var changed=false;
        if(arrivals.Remove(s.Address,out var incoming))
        {
            (Consumed(s.Address,k).Arrivals??=[]).AddRange(incoming.Select(a=>a.Store(s.Address)));
            foreach(var arrival in incoming)changed|=Arrive(s,k,bo,busy,arrival);
        }
        if(declarations.Remove(s.Address,out var list))
        {
            (Consumed(s.Address,k).Declarations??=[]).AddRange(list.Select(d=>new DayPair{System=s.Address,A=d.Attacker,B=d.Defender}));
            foreach(var (attacker,defender) in list)
            {
                if(Find(s,attacker) is {} a&&Find(s,defender) is {} d&&StartWar(s,a,d,k,busy,true))
                {
                    Stats.Declared++;changed=true;
                    if(TakeIgnite(s.Address,k,attacker,defender))Ignite(s,s.Conflicts[^1],k,bo);
                }
                else Stats.DeclarationsRejected++;
            }
        }
        if(ignite.Count>0)
            foreach(var c in s.Conflicts.ToArray())
                if(TakeIgnite(s.Address,k,c.A,c.B)&&c.Stage is WarProgress.Preparation or WarProgress.Opening&&!c.Ignited){Ignite(s,c,k,bo);Stats.AnchorIgnited++;changed=true;}
        return changed;
    }
    private bool TakeIgnite(ulong system,long k,string a,string b)
    {
        if(!ignite.Remove((system,a,b)))return false;
        (Consumed(system,k).Ignite??=[]).Add(new(){System=system,A=a,B=b});
        return true;
    }
    /// <summary>6.6.2 arrival: displacement in a full system (the lowest non-native, assetless, unlocked faction not allied to the outsider), arrival at
    /// 5% + 0.5 pp per foothold mission (cap 12%), then a war against the dominant bloc's weakest owner at 7% or more, else a 14-day pair cooldown.</summary>
    private bool Arrive(BgsSystemState s,long k,BgsOptions bo,HashSet<string> busy,Arrival arrival)
    {
        if(Find(s,arrival.Outsider) is not null){Stats.FootholdsDropped++;return false;}
        var ot=Traits(arrival.Outsider);
        var displaced=false;
        if(s.Factions.Count(f=>!f.Gone)>=o.MaximumFactions)
        {
            var unlocked=BgsModel.Unlocked(s);
            // FW-R12: the displaced faction must be present elsewhere (never destroyed); the others must be able to pay the arrival.
            var leave=unlocked.Where(f=>!f.Native&&!BgsModel.Owns(s,f.Name)&&!busy.Contains(f.Name)&&Rel(f.Name,arrival.Outsider)!=Relation.Allied&&Presence(f.Name)>1)
                .OrderBy(f=>f.Influence).ThenBy(f=>f.Name,StringComparer.Ordinal).FirstOrDefault();
            var room=unlocked.Where(f=>f!=leave).Sum(f=>Math.Max(0,f.Influence+(leave?.Influence??0)*f.Influence/Math.Max(1e-9,unlocked.Where(x=>x!=leave).Sum(x=>x.Influence))-bo.Floor));
            if(leave is null||room<Math.Min(o.ArrivalCap,arrival.Influence)||!BgsModel.Remove(s,leave)){Stats.FootholdsClosedFull++;return false;}
            s.Timers.RemoveAll(t=>t.Faction==leave.Name);
            AddPresence(leave.Name,-1);
            Stats.Displacements++;
            displaced=true;
        }
        var influence=Math.Min(o.ArrivalCap,arrival.Influence);
        if(!BgsModel.Arrive(s,new(s.Address,arrival.Outsider,ot.Government,ot.Allegiance,k),bo with{ExpansionArrival=influence},BgsModel.TickUnix(s.Address,k,bo)))
        {Stats.FootholdsDropped++;return displaced;}   // a displacement already changed the system
        Stats.FootholdsArrived++;
        AddPresence(arrival.Outsider,1);
        AnnounceArrival(s.Address,arrival,Math.Max(today,k),bo);
        var outsider=Find(s,arrival.Outsider)!;
        var arrived=outsider.Influence;
        var war=false;
        if(outsider.Influence>=o.ConflictMinimum-1e-9)
        {
            Stats.FootholdsReached7++;
            var (bloc,_,_)=Bloc(s.Assets.Select(x=>(x.Owner,Value(x))));
            var target=s.Factions.Where(f=>!f.Gone&&bloc.Contains(f.Name)&&f.Influence>=o.ConflictMinimum&&!busy.Contains(f.Name))
                .OrderBy(f=>s.Assets.Where(x=>x.Owner==f.Name).Sum(Value)).ThenBy(f=>f.Name,StringComparer.Ordinal).FirstOrDefault();
            if(target is null)Stats.FootholdNoTarget++;
            else if(StartWar(s,outsider,target,k,busy,true)){war=true;Stats.FootholdWars++;}
            else Stats.FootholdStartFailed++;
        }
        if(!war)foreach(var f in s.Factions.Where(f=>!f.Gone&&f.Name!=outsider.Name))Ledger.Cool(s.Address,outsider.Name,f.Name,k+o.FootholdCooldownDays);
        Stats.AddFoothold((s.Address,arrival.Outsider,k,k,arrived,war));
        return true;
    }
    internal override bool MayRetreat(BgsSystemState s,BgsFaction f)
    {
        // The same day may approve several retreats of one faction: each approval counts down its presence (a retreat that later fails keeps it
        // counted out, which only errs toward keeping the faction).
        if(Presence(f.Name)>1){AddPresence(f.Name,-1);return true;}
        Stats.RetreatsVetoed++;
        return false;
    }

    // ------------------------------------------------------------------ strategic arrivals (Q6)
    internal override bool PlaceStrategic(BgsExpansion expansion,IReadOnlyList<ulong> candidates)
    {
        if(Ledger.State.Arrivals.Count>=o.MaximumOwnerDeltas)return false;
        foreach(var address in candidates)
        {
            if(!sysByAddress.TryGetValue(address,out var sys)||sys.Source.Simulated||sys.Present(expansion.Faction)
               ||sys.Source.Factions.Count+Ledger.State.Arrivals.Count(x=>x.System==address)>=o.MaximumFactions||Ledger.State.Arrivals.Any(x=>x.System==address&&x.Faction==expansion.Faction))continue;
            Ledger.State.Arrivals.Add(new(){System=address,Faction=expansion.Faction,Government=expansion.Government,Allegiance=expansion.Allegiance,Influence=0.05,Tick=expansion.Tick});
            Stats.StrategicArrivals++;
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ hand-over on Seed (6.8)
    internal override void Seeded(BgsSystemState s,long nowUnix,BgsOptions bo)
    {
        SeededCore(s,nowUnix,bo);
        // Round 5: a newly seeded state starts from the pack; the stories and tracks of the system's earlier simulated wars (evicted state) are gone.
        DropOrphans(s.Address,(a,b,start)=>s.Conflicts.Any(c=>c.A==a&&c.B==b&&c.Start==start));
    }
    /// <summary>Drops the stories and tracks of a system whose war no longer exists (round 5: stories hold commander keys; never kept for a gone war).</summary>
    private void DropOrphans(ulong system,Func<string,string,long,bool> exists)
    {
        foreach(var key in stories.Keys.Where(x=>x.Item1==system&&!exists(x.Item2,x.Item3,x.Item4)).ToArray()){stories.Remove(key);Stats.StoriesPruned++;}
        foreach(var key in tracks.Keys.Where(x=>x.Item1==system&&!exists(x.Item2,x.Item3,x.Item4)).ToArray())tracks.Remove(key);
    }
    /// <summary>
    /// Daily (round 5): stories and tracks whose war no longer exists are dropped (a conflict released by an override or replaced at hand-over
    /// leaves no story behind). The daily snapshot lists every conflict of a simulated system; an unsimulated system has no tactical war.
    /// </summary>
    private void PruneOrphans()
    {
        bool Alive((ulong System,string A,string B,long Start) key)=>sysByAddress.TryGetValue(key.System,out var sys)&&sys.Source.Simulated
            &&sys.Source.Conflicts.Any(c=>c.A==key.A&&c.B==key.B);
        foreach(var key in stories.Keys.Where(x=>!Alive(x)).ToArray()){stories.Remove(key);Stats.StoriesPruned++;}
        foreach(var key in tracks.Keys.Where(x=>!Alive(x)).ToArray())tracks.Remove(key);
    }
    private void SeededCore(BgsSystemState s,long nowUnix,BgsOptions bo)
    {
        foreach(var a in Ledger.State.Arrivals.Where(x=>x.System==s.Address).ToArray())
        {
            Ledger.State.Arrivals.Remove(a);
            if(BgsModel.Arrive(s,new(s.Address,a.Faction,a.Government,a.Allegiance,a.Tick),bo with{ExpansionArrival=a.Influence},nowUnix))Stats.ArrivalsHandedOver++;
        }
        var deltas=Ledger.State.Owners.Where(x=>x.System==s.Address).ToArray();
        foreach(var d in deltas)
        {
            if(s.Assets.FirstOrDefault(x=>x.Market==d.Market) is {} asset&&s.Factions.Any(f=>f.Name==d.Owner&&!f.Gone))
            {
                asset.Owner=d.Owner;
                if(d.Controller)s.Controller=d.Owner;
            }
            Ledger.State.Owners.Remove(d);
        }
        foreach(var w in Ledger.State.Wars.Where(x=>x.System==s.Address).ToArray())
        {
            Ledger.State.Wars.Remove(w);
            // Only the same pair's pack conflict is replaced; a side busy in another seeded conflict keeps that one (the strategic war is dropped,
            // counted), so no other served pair ends and restarts at the hand-over.
            s.Conflicts.RemoveAll(c=>c.A==w.A&&c.B==w.B||c.A==w.B&&c.B==w.A);
            if(w.Done&&Find(s,w.A) is {} da&&Find(s,w.B) is {} db)
            {
                // A concluded pack war shows its result when its system is first seen: the swing (or the draw nudge) and a fresh pair cooldown, so the
                // pair the pack left at equal influence does not re-trigger at once.
                if(w.Winner==w.A)Swing(da,db,bo.PostConflictSwing,bo.Floor);
                else if(w.Winner==w.B)Swing(db,da,bo.PostConflictSwing,bo.Floor);
                else Swing(db,da,o.DrawNudge,bo.Floor);
                Ledger.Cool(s.Address,w.A,w.B,s.Tick+(w.Winner.Length>0?o.CooldownDecidedDays:o.CooldownDrawDays));Ledger.Fought(s.Address,w.A,w.B,s.Tick);
                continue;
            }
            if(w.Done||Find(s,w.A) is null||Find(s,w.B) is null)continue;
            if(s.Conflicts.Any(c=>c.A==w.A||c.B==w.A||c.A==w.B||c.B==w.B)){Stats.HandoversDropped++;continue;}
            var phase=w.Stage==WarProgress.Preparation?BgsModel.Pending:w.Stage==WarProgress.WindDown?BgsModel.Recovering:BgsModel.Active;
            var c=new BgsConflict{Type=w.Type,A=w.A,B=w.B,Phase=phase,Fought=w.Fought,WonA=w.WonA,WonB=w.WonB,
                StakeA=s.Assets.Any(x=>x.Market==w.StakeA&&x.Owner==w.A)?w.StakeA:BgsModel.Stake(s,w.A),
                StakeB=s.Assets.Any(x=>x.Market==w.StakeB&&x.Owner==w.B)?w.StakeB:BgsModel.Stake(s,w.B),
                Winner=w.Winner,Until=w.Stage==WarProgress.WindDown?w.Until:s.Tick+1,Start=w.Start,ActiveSinceUnix=phase==BgsModel.Active?nowUnix:0,
                Stage=w.Stage,StageDay=w.StageDay,OpenA=Round(w.OpenA),OpenB=Round(w.OpenB),Hot=w.Hot,OneSided=w.OneSided};
            s.Conflicts.Add(c);
            var key=(s.Address,w.A,w.B,w.Start);
            if(strategicTracks.Remove(key,out var t))tracks[key]=t;
            Stats.Handovers++;
        }
    }

    // ------------------------------------------------------------------ the daily pass
    internal sealed class Sys
    {
        public required FwSystem Source;public required WealthSystem? Wealth;public required Dictionary<ulong,string> Owners;
        public double SumA;public readonly Dictionary<string,double> OwnedA=new(StringComparer.Ordinal);
        public readonly Dictionary<string,(ulong Market,double Value,int Rank)> Stake=new(StringComparer.Ordinal);
        public readonly HashSet<string> Busy=new(StringComparer.Ordinal);
        public double Calm;public HashSet<string>? Bloc;public string Leader="";public double BlocShare;public string Controller="";public long CalmSince;
        /// <summary>Round 4 (pass time): today's W_sys × prosperity and the ruin flag, computed once per system and day (both final once the systems loop ran).</summary>
        public double DayWealth=double.NaN;public int DayRuined=-1;
        /// <summary>Round 4 (pass time): the utility bound's numerator (income 1, without the cap bonus): over every stake holder, and against the weakest bloc owner.</summary>
        public double DayMaxNum=double.NaN,DayFootNum=double.NaN;
        /// <summary>The bloc owner with the least asset value (a foothold's defender), once per day; "" when none.</summary>
        public string? DayWeakest;
        public double Influence(string name){foreach(var f in Source.Factions)if(f.Name==name)return f.Influence;return 0;}
        public bool Present(string name){foreach(var f in Source.Factions)if(f.Name==name)return true;return false;}
    }
    private readonly Dictionary<(ulong,string,string,long),Track> strategicTracks=new();
    private Dictionary<ulong,Sys> sysByAddress=new();

    /// <summary>
    /// S3 (spec 10.1): one day's read-only tables, built by the daily pass and shared by every copy of the policy that day (each server transaction
    /// works on its own copy loaded from the stored maps): the systems of the day, the owned positions, fronts, presence, today's income and the
    /// governance records (only the pass changes them, on its own copy). Never changed after the pass.
    /// </summary>
    public sealed class DayContext
    {
        public long Tick{get;internal init;}
        internal Dictionary<ulong,Sys> Systems{get;init;}=null!;
        internal Dictionary<string,List<(double X,double Y,double Z)>> OwnedAt{get;init;}=null!;
        internal Dictionary<string,int> Fronts{get;init;}=null!;
        internal Dictionary<string,int> Presence{get;init;}=null!;
        internal IReadOnlyDictionary<string,double> Income{get;init;}=null!;
        internal Dictionary<ulong,GovernanceRecord> Governance{get;init;}=null!;
        public int SystemCount=>Systems.Count;
    }
    /// <summary>The tables of the last pass or <see cref="Derive"/> (null before either).</summary>
    public DayContext? Context{get;private set;}
    /// <summary>Takes one day's tables (a copy of the policy for one transaction, after the pass of <see cref="DayContext.Tick"/>). False when they belong to another day.</summary>
    public bool Use(DayContext context)
    {
        if(context.Tick!=today)return false;
        Context=context;sysByAddress=context.Systems;ownedAt=context.OwnedAt;fronts=context.Fronts;presenceCount=context.Presence;
        Ledger.UseIncome(context.Income);Ledger.UseGovernance(context.Governance);
        return true;
    }
    /// <summary>
    /// S3: rebuilds the tables of the day the last pass ran (<see cref="PassTick"/>) without any of its effects, for a policy loaded after a restart:
    /// the systems, fronts, presence, owned positions and income from the region as it is now, and the governance records the pass would hold
    /// (an unwritten record is the replay of the pack through today, 6.10).
    /// </summary>
    public DayContext Derive(IReadOnlyList<FwSystem> systems)
    {
        var tick=today==long.MinValue?0:today;
        Ledger.ForkGovernance();
        // The region as it is now already holds the presence changes of the day's ticks: the stored delta would count them twice.
        presenceDelta.Clear();
        var (_,income,_)=Tables(tick,systems,live:false);
        Ledger.UseIncome(income.ToDictionary(x=>x.Key,x=>Math.Max(0,x.Value),StringComparer.Ordinal));
        return Context=Capture(tick);
    }
    private DayContext Capture(long tick)=>new(){Tick=tick,Systems=sysByAddress,OwnedAt=ownedAt,Fronts=fronts,Presence=presenceCount,
        Income=Ledger.IncomeMap,Governance=Ledger.GovernanceMap};
    /// <summary>
    /// S3 (spec 10.1 point 3): today's war views (<see cref="Today"/>, <see cref="Info"/>) rebuilt from committed states: every staged war or civil war of
    /// the simulated systems. A copy of the policy loaded from the stored maps starts with them, so the anchor rule of the next pass reads yesterday's wars.
    /// </summary>
    public void Rebuild(IEnumerable<BgsSystemState> states)
    {
        info.Clear();
        foreach(var s in states)
            foreach(var c in s.Conflicts)
                if(c.Stage is not null&&c.Type is BgsModel.War or BgsModel.CivilWar&&Find(s,c.A) is not null&&Find(s,c.B) is not null)Publish(s,c,s.Tick,SystemWealth(s));
        anchorBlind=false;
    }

    /// <summary>
    /// Start of game day <paramref name="tick"/>: income, ledger credit, strategic wars, foothold campaigns, target choice (declarations for simulated
    /// systems are applied by their next tick). <paramref name="systems"/> must be every populated system of the region, in any order.
    /// </summary>
    public void BeginDay(long tick,IReadOnlyList<FwSystem> systems)
    {
        var t0=Stopwatch.GetTimestamp();
        today=tick;
        if(firstDay==long.MinValue)firstDay=tick;
        // S3: the pass journals under the key (pass, tick); the day's lists start empty (new maps: the previous day's context stays intact).
        Ledger.BeginKey(0,tick);
        DayId=null;
        PruneFought(tick);
        lastInfo.Clear();foreach(var (key,value) in info)lastInfo[key]=value;ignite.Clear();
        info.Clear();declarations.Clear();arrivals.Clear();consumed.Clear();presenceDelta.Clear();
        Ledger.ForkGovernance();
        Ledger.DecayBonds();
        var (list,income,atWar)=Tables(tick,systems,live:true);
        var tA=Stopwatch.GetTimestamp();
        Ledger.Credit(income,atWar,tick);
        Context=Capture(tick);
        Ledger.Expire(tick);
        PruneOrphans();
        PruneHeroes(tick);
        BeginDayRest(tick,list,t0,tA);
    }
    /// <summary>
    /// The systems loop of the pass: the day's systems, fronts, presence, owned positions (new maps) and today's income per faction; <paramref name="live"/>
    /// also runs the day's controller effects (6.10) with their news, else (<see cref="Derive"/>) only replays the governance records that are missing.
    /// </summary>
    private (List<Sys> List,Dictionary<string,double> Income,HashSet<string> AtWar) Tables(long tick,IReadOnlyList<FwSystem> systems,bool live)
    {
        fronts=new(StringComparer.Ordinal);presenceCount=new(StringComparer.Ordinal);ownedAt=new(StringComparer.Ordinal);sysByAddress=new();
        var income=new Dictionary<string,double>(StringComparer.Ordinal);
        var atWar=new HashSet<string>(StringComparer.Ordinal);
        var list=new List<Sys>(systems.Count);
        var overlay=Ledger.State.Owners.GroupBy(x=>x.System).ToDictionary(g=>g.Key,g=>g.ToArray());
        var strategicHere=Ledger.State.Wars.Where(x=>!x.Done&&x.Stage!=WarProgress.WindDown).Select(x=>x.System).ToHashSet();
        var pendingArrivals=Ledger.State.Arrivals.GroupBy(x=>x.System).ToDictionary(g=>g.Key,g=>g.ToArray());
        foreach(var raw in systems.OrderBy(x=>x.Address))
        {
            var src=raw;
            // Q6: a strategic arrival is present in the unsimulated system (its influence taken from the others in proportion).
            if(!src.Simulated&&pendingArrivals.TryGetValue(src.Address,out var incoming))
            {
                var share=incoming.Sum(x=>x.Influence);
                src=src with{Factions=src.Factions.Select(f=>new FwFaction(f.Name,f.Influence*(1-share))).Concat(incoming.Select(x=>new FwFaction(x.Faction,x.Influence))).ToArray()};
            }
            var owners=new Dictionary<ulong,string>(src.Owners);
            if(!src.Simulated&&overlay.TryGetValue(src.Address,out var deltas))foreach(var d in deltas)owners[d.Market]=d.Owner;
            var w=world.Wealth.Find(src.Address);
            var sys=new Sys{Source=src,Wealth=w,Owners=owners};
            if(w is not null)
                foreach(var (market,owner) in owners)
                {
                    if(!w.Markets.TryGetValue(market,out var m))continue;
                    sys.SumA+=m.Value;
                    if(owner.Length==0)continue;
                    sys.OwnedA[owner]=sys.OwnedA.GetValueOrDefault(owner)+m.Value;
                    if(!sys.Stake.TryGetValue(owner,out var st)||m.Rank<st.Rank||m.Rank==st.Rank&&market<st.Market)sys.Stake[owner]=(market,m.Value,m.Rank);
                }
            foreach(var c in src.Conflicts)
            {
                sys.Busy.Add(c.A);sys.Busy.Add(c.B);
                if(c.Type is BgsModel.War or BgsModel.CivilWar&&c.Phase!=BgsModel.Recovering)
                {
                    atWar.Add(c.A);atWar.Add(c.B);
                    fronts[c.A]=fronts.GetValueOrDefault(c.A)+1;fronts[c.B]=fronts.GetValueOrDefault(c.B)+1;
                    lastWar[src.Address]=tick;
                }
            }
            // 6.10 controller effects (FW-D28): the controller's family pulls security and prosperity; prosperity scales the income below.
            var controller=src.Controller;
            if(!src.Simulated&&overlay.TryGetValue(src.Address,out var cd)&&cd.LastOrDefault(d=>d.Controller) is {} taken)controller=taken.Owner;
            sys.Controller=controller;
            // Derive (S3 restart): the record the pass of this day would hold; a missing one is the pack's replay through today.
            if(!live&&w is not null&&controller.Length>0)Ledger.Govern(src.Address,world.Security?.Invoke(src.Address)??2,controller,Profile(controller).Family,tick+1);
            else if(w is not null&&controller.Length>0)
            {
                var g=Ledger.Govern(src.Address,world.Security?.Invoke(src.Address)??2,controller,Profile(controller).Family,tick);
                var since=g.RuinedSince;
                var warHere=src.Conflicts.Any(c=>c.Type is BgsModel.War or BgsModel.CivilWar&&c.Phase!=BgsModel.Recovering)||strategicHere.Contains(src.Address);
                switch(Governance.Day(g,controller,Profile(controller).Family,warHere,tick,o))
                {
                    case 1:Stats.Ruins++;Emit("fw.ruin",src.Address,tick,null,[controller],("faction",controller),("thread",WorldEventLog.Id("thread",src.Address,"ruin",g.Ruins)));break;
                    case -1:
                        Stats.Recoveries++;Stats.AddRuinDays(tick-since);
                        if(controller!=g.RuinController){Stats.Liberations++;Emit("fw.liberation",src.Address,tick,null,[controller,g.RuinController],("faction",controller),("loser",g.RuinController),("thread",WorldEventLog.Id("thread",src.Address,"ruin",g.Ruins)));}
                        break;
                }
            }
            if(w is not null)
            {
                var split=WealthIndex.Split(w,owners,src.Factions.Select(f=>(f.Name,f.Influence)),o,m=>owners.TryGetValue(m,out var who)&&Ledger.Integrating(who,m,tick));
                var prosperity=Prosperity(src.Address);
                foreach(var (name,value) in split)income[name]=income.GetValueOrDefault(name)+value*prosperity*Ledger.WearinessFactor(name);
                if(w.Coords is {} at)foreach(var owner in sys.OwnedA.Keys){if(!ownedAt.TryGetValue(owner,out var l))ownedAt[owner]=l=[];l.Add(at);}
            }
            foreach(var f in src.Factions)presenceCount[f.Name]=presenceCount.GetValueOrDefault(f.Name)+1;
            list.Add(sys);sysByAddress[src.Address]=sys;
        }
        // Strategic wars and campaigns hold fronts too.
        foreach(var war in Ledger.State.Wars.Where(x=>!x.Done&&x.Stage!=WarProgress.WindDown))
        {atWar.Add(war.A);atWar.Add(war.B);fronts[war.A]=fronts.GetValueOrDefault(war.A)+1;fronts[war.B]=fronts.GetValueOrDefault(war.B)+1;lastWar[war.System]=tick;}
        foreach(var cp in campaigns)fronts[cp.Outsider]=fronts.GetValueOrDefault(cp.Outsider)+1;
        return (list,income,atWar);
    }
    private void BeginDayRest(long tick,List<Sys> list,long t0,long tA)
    {
        var tB=Stopwatch.GetTimestamp();
        // Calm (6.6.2) and the bloc of every system with assets.
        foreach(var sys in list)
        {
            if(sys.SumA<=0)continue;
            var (bloc,share,leader)=Bloc(sys.Owners.Where(x=>sys.Wealth!.Markets.ContainsKey(x.Key)).Select(x=>(x.Value,sys.Wealth!.Markets[x.Key].Value)));
            sys.Bloc=bloc;sys.BlocShare=share;sys.Leader=leader;
            var peace=lastWar.TryGetValue(sys.Source.Address,out var lw)?tick-lw:tick-firstDay;
            sys.CalmSince=(lastWar.TryGetValue(sys.Source.Address,out var lw2)?lw2:firstDay)+o.CalmDays;
            var dominance=Math.Clamp((share-0.5)/0.5,0,1);
            sys.Calm=Math.Min(1,peace/(double)o.CalmDays)*dominance;
            if(sys.Calm>=1-1e-9&&!Stats.CalmOne.ContainsKey(sys.Source.Address))
            {
                Stats.AddCalm(sys.Source.Address,(tick,-1));
                if(Stats.TrackFootholds){Stats.FootEligible[sys.Source.Address]=Eligible(sys);Stats.FootFlags.Remove(sys.Source.Address);Stats.FootBest.Remove(sys.Source.Address);}
            }
            // Round 5 (harness statistics): a system that loses calm before any campaign reached it ends its mark; a later calm starts a new one.
            else if(sys.Calm<1-1e-9&&Stats.CalmOne.TryGetValue(sys.Source.Address,out var mark)&&mark.Campaign<0)
            {Stats.AddCalmLost((sys.Source.Address,mark.Calm,tick));Stats.CalmOne.Remove(sys.Source.Address);}
        }
        var t1=Stopwatch.GetTimestamp();
        if(Strategic)RunStrategic(tick,list);
        var tS=Stopwatch.GetTimestamp();
        RunCampaigns(tick);
        var t2=Stopwatch.GetTimestamp();
        relCache=new(4096);
        Choose(tick,list);
        var tC=Stopwatch.GetTimestamp();
        AntiStall(tick,list);
        var tD=Stopwatch.GetTimestamp();
        // After a restart the views of yesterday's wars are not known yet (they are rebuilt by today's ticks): skip the anchor rule for this one pass
        // rather than read every anchor as uncovered (one day without a check stays within the 3-day target).
        if(anchorBlind)anchorBlind=false;else AnchorGround(tick);
        relCache=null;
        // Pass profile (round 4): systems loop, credit + expire, calm and blocs, strategic wars, campaigns, target choice, anchors at 50 ly, anchor ground rule.
        long[] marks=[t0,tA,tB,t1,tS,t2,tC,tD,Stopwatch.GetTimestamp()];
        for(var i=0;i<8;i++)Stats.PassParts[i]+=Stopwatch.GetElapsedTime(marks[i],marks[i+1]).TotalMilliseconds;
        Stats.Passes++;Stats.PassMilliseconds+=Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }
    private long firstDay=long.MinValue;
    /// <summary>End of the day: the spending journal is applied (sorted).</summary>
    public void EndDay(long tick)
    {
        var t0=Stopwatch.GetTimestamp();
        Ledger.Close(tick);
        Stats.PassMilliseconds+=Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    // ------------------------------------------------------------------ strategic tier (6.8)
    private void RunStrategic(long tick,List<Sys> list)
    {
        if(!adopted)
        {
            adopted=true;
            foreach(var sys in list.Where(x=>!x.Source.Simulated))
                foreach(var c in sys.Source.Conflicts.Where(c=>c.Type is BgsModel.War or BgsModel.CivilWar&&c.Phase!=BgsModel.Recovering))
                {
                    if(Ledger.State.Wars.Count>=o.MaximumStrategicWars)break;
                    var w=new StrategicWar{System=sys.Source.Address,Type=c.Type,A=c.A,B=c.B,Stage=c.Phase==BgsModel.Pending?0:1,Fought=c.Fought,WonA=c.WonA,WonB=c.WonB,
                        StakeA=sys.Stake.TryGetValue(c.A,out var sa)?sa.Market:0,StakeB=sys.Stake.TryGetValue(c.B,out var sb)?sb.Market:0,Start=tick,Pack=true};
                    Ledger.State.Wars.Add(w);
                    strategicTracks[(w.System,w.A,w.B,w.Start)]=new(){Start=tick,Pack=true,Strategic=true,Type=w.Type};
                    Stats.StrategicAdopted++;
                }
        }
        foreach(var w in Ledger.State.Wars.Where(x=>!x.Done).OrderBy(x=>x.System).ThenBy(x=>x.A,StringComparer.Ordinal).ThenBy(x=>x.B,StringComparer.Ordinal).ToArray())
        {
            if(!sysByAddress.TryGetValue(w.System,out var sys)||sys.Source.Simulated)continue;
            StrategicDay(w,sys,tick);
        }
    }
    private void StrategicDay(StrategicWar w,Sys sys,long tick)
    {
        var key=(w.System,w.A,w.B,w.Start);
        if(!strategicTracks.TryGetValue(key,out var track))strategicTracks[key]=track=new(){Start=w.Start,Strategic=true,Type=w.Type};
        var wsys=Wealth(w.System);
        if(!sys.Present(w.A)||!sys.Present(w.B)){Ledger.State.Wars.Remove(w);strategicTracks.Remove(key);return;}
        if(w.Stage==WarProgress.WindDown)
        {
            Ledger.Spend(w.A,o.Upkeep[3]*wsys,false);Ledger.Spend(w.B,o.Upkeep[3]*wsys,false);
            if(tick>=w.Until)
            {
                strategicTracks.Remove(key);
                Stats.AddWar(new(w.System,w.Type,w.A,w.B,track.Start,tick,track.Opening,track.Escalation,track.Outcome,track.Hot,track.Gap,true,false,w.Pack,track.Raid));
                if(w.Pack)w.Done=true;else Ledger.State.Wars.Remove(w);
            }
            return;
        }
        var p=w.Progress;var stage=p.Stage;
        var input=default(WarDayInput);bool da=false,db=false;
        if(stage is WarProgress.Opening or WarProgress.Escalation)
        {
            var (ca,xa)=StrategicCommit(w,sys,w.A,true);var (cb,xb)=StrategicCommit(w,sys,w.B,false);da=xa;db=xb;
            var sa=StrategicStrength(sys,w.A,true,ca);var sb=StrategicStrength(sys,w.B,false,cb);
            var bg=WarStrength.Battle(sa,sb,w.System,tick,w.A,w.B,o);
            input=new(0,0,0,0,0,0,bg,Relations.CharacterOf(Traits(w.A).Ethos)==Character.Criminal,da&&db);
            Ledger.Spend(w.A,ca,da,o.WearinessPerWarDay);Ledger.Spend(w.B,cb,db,o.WearinessPerWarDay);
        }
        Ledger.Spend(w.A,o.Upkeep[stage]*wsys,da);Ledger.Spend(w.B,o.Upkeep[stage]*wsys,db);
        var r=WarStages.Tick(p,input,o);
        w.Store(p);
        if(r.Fought){if(stage==WarProgress.Opening)track.Opening++;else track.Escalation++;if(stage==WarProgress.Escalation&&track.Escalation==1)track.Gap=Math.Abs(w.WonA-w.WonB);}
        if(w.Hot)track.Hot=true;
        track.Raid=input.Raid;
        if(r.Outcome==WarOutcome.None)return;
        w.Until=tick+o.WindDownTicks;
        var side=WarStages.Winner(p,r.Outcome);
        track.Outcome=side==0?WarOutcome.Draw:r.Outcome;
        Ledger.Bond(w.A,w.B,side==0?o.DynamicDrawOpponents:o.DynamicOpponents);
        if(side==0)
        {
            Ledger.Spend(w.A,0,false,o.WearinessPerDraw);Ledger.Spend(w.B,0,false,o.WearinessPerDraw);
            Ledger.Cool(w.System,w.A,w.B,tick+o.CooldownDrawDays);Ledger.Fought(w.System,w.A,w.B,tick);return;
        }
        var (winner,loser)=side>0?(w.A,w.B):(w.B,w.A);
        w.Winner=winner;
        Ledger.Cool(w.System,w.A,w.B,tick+o.CooldownDecidedDays);Ledger.Fought(w.System,w.A,w.B,tick);
        Ledger.Beaten(loser,winner,tick);
        if(r.Outcome==WarOutcome.Repelled){Ledger.Spend(w.A,o.RepelPenaltyDays*o.Upkeep[1]*wsys,false);return;}
        var stake=side>0?w.StakeB:w.StakeA;
        if(stake==0||!sys.Owners.TryGetValue(stake,out var owner)||owner!=loser)return;
        // The controller loses control with its highest-ranked asset (as Finish).
        var controller=sys.Source.Controller==loser&&sys.Stake.TryGetValue(loser,out var top)&&top.Market==stake;
        var delta=Ledger.State.Owners.FirstOrDefault(x=>x.System==w.System&&x.Market==stake);
        if(delta is null)
        {
            if(Ledger.State.Owners.Count>=o.MaximumOwnerDeltas)return;
            Ledger.State.Owners.Add(delta=new(){System=w.System,Market=stake});
        }
        delta.Owner=winner;delta.Controller|=controller;
        sys.Owners[stake]=winner;
        Ledger.Captured(winner,stake,tick);
    }
    private (double,bool) StrategicCommit(StrategicWar w,Sys sys,string side,bool attacker)
    {
        var self=attacker?w.WonA:w.WonB;var enemy=attacker?w.WonB:w.WonA;
        var stake=attacker?w.StakeA:w.StakeB;
        var desperate=enemy-self>=o.LeadDays||stake!=0&&(sys.Source.Controller==side&&sys.Stake.TryGetValue(side,out var top)&&top.Market==stake
            ||world.Home(side)==w.System&&sys.Owners.Values.Count(x=>x==side)==1);
        var rate=desperate?o.CommitDesperate:self-enemy>=o.LeadDays?o.CommitLeading:o.CommitNormal;
        if(!attacker&&Relations.CharacterOf(Traits(side).Ethos)==Character.Social)rate*=o.SocialDefence;
        var t=Ledger.Treasury(side);
        var basis=t>0?t:desperate&&!Ledger.AtDebtFloor(side)?Math.Max(0,Ledger.DebtFloor(side)-Ledger.Debt(side)):0;
        return (rate*basis/Math.Max(1,fronts.GetValueOrDefault(side)),desperate);
    }
    private double StrategicStrength(Sys sys,string side,bool attacker,double commit)
    {
        var owned=sys.Owners.Where(x=>x.Value==side).Select(x=>x.Key).ToArray();
        var distance=owned.Length>0?0:Distance(side,sys.Source.Address);
        return WarStrength.Strength(commit,world.Home(side)==sys.Source.Address,sys.Source.Controller==side,attacker,distance,Military(sys.Source.Address,owned),o);
    }

    // ------------------------------------------------------------------ foothold campaigns (6.6.2)
    /// <summary>Foothold missions a pilot completed for a campaign today (each adds 0.5 pp at arrival).</summary>
    public void FootholdMissions(ulong target,string outsider,double count)
    {
        foreach(var c in campaigns)if(c.Target==target&&c.Outsider==outsider)c.Missions+=Math.Max(0,count);
    }
    private void RunCampaigns(long tick)
    {
        foreach(var c in campaigns.ToArray())
        {
            c.Days++;
            var wsys=Wealth(c.Target);
            Ledger.Spend(c.Outsider,o.InfiltrationUpkeep*wsys,false);
            // Other commanders' foothold work: uniform 0..2 × mean missions a day.
            c.Missions+=Math.Floor(BgsModel.Unit(c.Target,tick,"fw-foothold|"+c.Outsider)*(2*o.FootholdBackgroundMissions+1));
            Stats.FootholdOffers+=4;
            for(var i=0;i<4;i++)Stats.For("foothold|all|combined").Add(WarPay.Foothold(c.Calm,BgsModel.Unit(c.Target,tick,"fw-fpremium|"+i)<0.7?1.0:1.15,o));
            if(c.Days<o.InfiltrationDays)continue;
            campaigns.Remove(c);
            if(!sysByAddress.TryGetValue(c.Target,out var sys)||!sys.Source.Simulated){Stats.FootholdsDropped++;continue;}
            var heroes=c.Credits.Where(x=>x.Key is {Length:>0 and <=256}&&x.Opening>=o.HeroMinimum&&x.Opening>=o.HeroShare*Math.Max(1,c.Missions))
                .Select(x=>x.Key).Order(StringComparer.Ordinal).Take(16).ToArray();
            QueueArrival(new(){System=c.Target,Outsider=c.Outsider,Influence=o.ArrivalBase+o.ArrivalPerMission*c.Missions,
                Calm=c.Calm,CampaignStart=c.Start,HeroKeys=o.HeroNews&&heroes.Length>0?heroes:null});
        }
    }
    /// <summary>Only a successful tactical placement publishes news. Older queued rows already announced at the day pass.</summary>
    private void AnnounceArrival(ulong system,Arrival arrival,long tick,BgsOptions bo)
    {
        if(!o.StoryNews||Ledger.Replaying||arrival.Start is not {} start)return;
        var faction=arrival.Outsider;
        Emit("fw.foothold.arrived",system,tick,bo,[faction],("faction",faction),("thread",WorldEventLog.Id("thread",system,"foothold",faction,start)));
        if(!o.HeroNews||arrival.HeroKeys is null)return;
        foreach(var key in arrival.HeroKeys)
        {
            if(Ledger.State.Heroes.TryGetValue(key,out var last)&&tick-last<o.HeroCooldownDays)continue;
            if(Named(key) is not {} name)continue;
            var record=new StoryRecord{System=system,A=faction,B=sysByAddress.TryGetValue(system,out var ts)?ts.Leader:"",Start=start,Chain=stories0.Chains[0].Id};
            if(!EmitBeat(record,WarStories.Beat(stories0,record,"hero.foothold",commander:name,heroKey:key),tick,bo,key))continue;
            Ledger.State.Heroes[key]=tick;
            Stats.Heroes++;
        }
    }

    // ------------------------------------------------------------------ intervention (6.6)
    private sealed record Choice(string Faction,double Utility,ulong System,string Defender,bool Foothold,bool Strategic,double Calm);
    private void Choose(long tick,List<Sys> list)
    {
        var choices=new List<Choice>();
        var byFaction=new Dictionary<string,List<Sys>>(StringComparer.Ordinal);
        foreach(var sys in list)foreach(var f in sys.Source.Factions){if(!byFaction.TryGetValue(f.Name,out var l))byFaction[f.Name]=l=[];l.Add(sys);}
        // Foothold targets: calm systems with assets, no campaign, no war, outside the faction.
        var calmTargets=Footholds?list.Where(x=>(x.Calm>=o.FootholdMinimumCalm||Ledger.Governance(x.Source.Address)?.RuinedSince>=0)&&x.SumA>0&&x.Bloc is {Count:>0}&&x.Wealth?.Coords is not null).ToDictionary(x=>x.Source.Address):new Dictionary<ulong,Sys>();
        var campaignTargets=campaigns.Select(c=>c.Target).ToHashSet();
        // A grid over today's calm or ruined targets only (the foothold search reads it; same answers as the galaxy grid filtered by calmTargets).
        var calmGrid=new NeighbourGrid(calmTargets.Values.Select(x=>(x.Source.Address,x.Wealth!.Coords!.Value)),o.RangeLy);
        var nearCache=new Dictionary<(double X,double Y,double Z),((ulong Address,double Distance)[] Hits,double MaxNum)>();
        foreach(var (name,present) in byFaction.OrderBy(x=>x.Key,StringComparer.Ordinal))
        {
            var incomeSelf=Ledger.Income(name);
            if(incomeSelf<=0||Ledger.Debt(name)>0)continue;
            if(fronts.GetValueOrDefault(name)>=MaxFronts(incomeSelf))continue;
            var treasury=Ledger.Treasury(name);
            var ft=Traits(name);
            Choice? best=null;
            void Consider(Choice c,double threshold){if(c.Utility>threshold&&(best is null||c.Utility>best.Utility+1e-12))best=c;}
            var ta=Stopwatch.GetTimestamp();
            // Round 4 (pass time): no target here or in a foothold can pass the bound when its numerator is at most this (UtilityBound <= threshold).
            var need=(o.UtilityThreshold-o.CapUtilityBonus)*Math.Max(1,incomeSelf);
            // Round 7 (owner FW-D48): a foothold into a calm system passes a lower threshold (the calm attraction), so the skip test uses the lowest one.
            var needFoot=(o.UtilityThreshold-o.FootholdThresholdPull-o.CapUtilityBonus)*Math.Max(1,incomeSelf);
            // (a) a system where both are present and the target owns an asset.
            foreach(var sys in present)
            {
                if(sys.Wealth is null||sys.SumA<=0||sys.Busy.Contains(name)||sys.Source.Conflicts.Count>=o.MaximumConflicts)continue;
                if(MaxNum(sys)<=need){Stats.BoundPruned++;continue;}
                var mine=sys.Influence(name);
                if(mine<o.ConflictMinimum||treasury<o.TargetUpkeepDays*o.Upkeep[1]*SysWealth(sys))continue;
                foreach(var g in sys.Source.Factions)
                {
                    if(g.Name==name||g.Influence<o.ConflictMinimum||sys.Busy.Contains(g.Name)||!sys.Stake.ContainsKey(g.Name))continue;
                    // Round 4 (pass time): the cheap upper bound first, before relations and cooldowns are looked up (it never changes a choice).
                    if(UtilityBound(sys,g.Name,incomeSelf)<=o.UtilityThreshold){Stats.BoundPruned++;continue;}
                    var gt=Traits(g.Name);
                    var rel=Rel(name,g.Name);
                    if(rel==Relation.Allied||Ledger.Cooling(sys.Source.Address,name,g.Name,tick))continue;
                    if(!sys.Source.Simulated&&!Strategic)continue;
                    var u=Utility(name,ft,incomeSelf,treasury,sys,g.Name,gt,rel,!sys.OwnedA.ContainsKey(name),sys.Calm,tick);
                    if(double.IsNaN(u))continue;
                    if(Ledger.Recently(sys.Source.Address,name,g.Name,tick))u-=o.PairRecentPenalty;     // round 4: a pair that fought here within 30 days
                    Consider(new(name,u,sys.Source.Address,g.Name,false,!sys.Source.Simulated,0),o.UtilityThreshold);
                }
            }
            var tb=Stopwatch.GetTimestamp();Stats.ChooseParts[0]+=Stopwatch.GetElapsedTime(ta,tb).TotalMilliseconds;
            // (b)/(c) foothold: a calm neighbour within 20 ly of an owned asset, where the faction is not present.
            if(Stats.TrackFootholds&&Footholds&&ownedAt.TryGetValue(name,out var skipped)&&calmTargets.Count>0&&FootMax(skipped)<=needFoot)
                foreach(var at in skipped)foreach(var (address,_) in nearCache[at].Hits)if(!calmTargets[address].Present(name))Foot(address,1|4|256);   // every target below the bound
            if(Footholds&&ownedAt.TryGetValue(name,out var owned)&&calmTargets.Count>0&&FootMax(owned)>needFoot)
            {
                // The nearest calm or ruined systems within range where the faction is absent (at most FootholdCandidates, like the expansion search).
                // Round 4 (pass time): one grid query per owned position and day (sorted by distance, then address), shared by every faction owning an
                // asset there; a faction with one position reads it directly, the others merge (the nearest distance per system) as before.
                IEnumerable<ulong> nearest;
                if(owned.Count==1)nearest=nearCache[owned[0]].Hits.Select(h=>h.Address);
                else
                {
                    var near=new Dictionary<ulong,double>();
                    foreach(var at in owned)
                        foreach(var (address,d) in nearCache[at].Hits)
                            if(!near.TryGetValue(address,out var best0)||d<best0)near[address]=d;
                    nearest=near.OrderBy(x=>x.Value).ThenBy(x=>x.Key).Select(x=>x.Key);
                }
                foreach(var address in nearest.Where(x=>!campaignTargets.Contains(x)&&!calmTargets[x].Present(name)).Take(o.FootholdCandidates))
                    {
                        var sys=calmTargets[address];
                        Foot(address,1);
                        // Round 7 (FW-D48): a foothold is a cheap, short campaign: a smaller treasury reserve.
                        if(treasury<o.FootholdReserveShare*o.TargetUpkeepDays*o.Upkeep[1]*SysWealth(sys)){Foot(address,4|512);continue;}
                        var footThreshold=FootThreshold(sys);
                        // Round 4 (pass time): the cheap bound against the weakest bloc owner first (the defender below), before the relation checks.
                        var weakest=Weakest(sys);
                        if(weakest.Length==0||UtilityBound(sys,weakest,incomeSelf,foot:true)<=footThreshold){Stats.BoundPruned++;Foot(address,4|256);continue;}
                        var rel=Rel(name,sys.Leader);
                        if(rel==Relation.Allied||sys.Bloc!.Any(m=>Rel(name,m)==Relation.Allied)){Foot(address,2);continue;}
                        // Full: a displaceable faction must exist (non-native, assetless, not allied to the outsider).
                        if(sys.Source.Factions.Count>=o.MaximumFactions&&!sys.Source.Factions.Any(f=>world.Home(f.Name)!=address&&!sys.OwnedA.ContainsKey(f.Name)&&Rel(name,f.Name)!=Relation.Allied))
                        {continue;}
                        var defender=weakest;
                        var u=Utility(name,ft,incomeSelf,treasury,sys,defender,Traits(defender),rel,true,sys.Calm,tick,pruneAt:footThreshold,foot:true);
                        if(double.IsNaN(u)){Foot(address,4);continue;}
                        Foot(address,u>footThreshold?8:4);
                        if(Stats.TrackFootholds&&Stats.CalmOne.TryGetValue(address,out var fm)&&fm.Campaign<0&&(!Stats.FootBest.TryGetValue(address,out var fb)||u>fb.Utility))Stats.FootBest[address]=(u,footThreshold);
                        Consider(new(name,u,address,defender,true,!sys.Source.Simulated,sys.Calm),footThreshold);
                    }
            }
            Stats.ChooseParts[1]+=Stopwatch.GetElapsedTime(tb).TotalMilliseconds;
            if(best is not null)choices.Add(best);
            if(best is {Foothold:true})Foot(best.System,16);
        }
        double FootMax(List<(double X,double Y,double Z)> positions)
        {
            var max=double.NegativeInfinity;
            foreach(var at in positions)
            {
                if(!nearCache.TryGetValue(at,out var entry))
                {
                    var hits=calmGrid.Within(at,o.RangeLy).OrderBy(x=>x.Distance).ThenBy(x=>x.Address).ToArray();
                    var m=double.NegativeInfinity;foreach(var (address,_) in hits)m=Math.Max(m,FootNum(calmTargets[address]));
                    nearCache[at]=entry=(hits,m);
                }
                max=Math.Max(max,entry.MaxNum);
            }
            return max;
        }
        // Apply the best choices first; one campaign per target, a defender once per system and day.
        var taken=new HashSet<(ulong,string)>();
        // Q8/Q11: at most FootholdDailyPer1000 new campaigns a day per 1,000 populated systems; an outsider at most once per FootholdOutsiderDays.
        // Round 4 (FW-D43 Q3): fully calm systems first, the most recently calmed first (calm-since age), so a newly calm system is reached while it
        // is still calm; the systems calm for a long time take the capacity that is left, and systems not yet fully calm (calm 0.75 to 1) come last.
        var footholdCap=(int)Math.Ceiling(o.FootholdDailyPer1000*list.Count(x=>x.Wealth is not null)/1000.0);
        var footholdsToday=0;
        long Since(Choice x)=>sysByAddress.TryGetValue(x.System,out var t)?t.CalmSince:long.MinValue;
        var ordered=choices.Where(x=>x.Foothold).OrderBy(x=>Since(x)<=tick?0:1).ThenByDescending(Since).ThenByDescending(x=>x.Utility).ThenBy(x=>x.Faction,StringComparer.Ordinal)
            .Concat(choices.Where(x=>!x.Foothold).OrderByDescending(x=>x.Utility).ThenBy(x=>x.Faction,StringComparer.Ordinal));
        foreach(var c in ordered)
        {
            if(c.Foothold)
            {
                if(campaignTargets.Contains(c.System)||(!sysByAddress.TryGetValue(c.System,out var target)||!target.Source.Simulated)){Foot(c.System,128);continue;}
                if(Ledger.Find(c.Faction) is {LastFoothold:>0} last&&tick-last.LastFoothold<o.FootholdOutsiderDays){Foot(c.System,64);continue;}
                if(footholdsToday>=footholdCap){Stats.FootholdsCapped++;Foot(c.System,32);continue;}
                footholdsToday++;
                Ledger.Touch(c.Faction,tick).LastFoothold=tick;
                campaigns.Add(new(){Target=c.System,Outsider=c.Faction,Start=tick,Calm=c.Calm});
                campaignTargets.Add(c.System);
                Ledger.Touch(c.Faction,tick);
                Stats.FootholdsStarted++;
                Emit("fw.foothold.started",c.System,tick,null,[c.Faction],("faction",c.Faction),("thread",WorldEventLog.Id("thread",c.System,"foothold",c.Faction,tick)));
                if(Stats.CalmOne.TryGetValue(c.System,out var calm)&&calm.Campaign<0)Stats.AddCalm(c.System,(calm.Calm,tick));
                continue;
            }
            if(!taken.Add((c.System,c.Defender))||!taken.Add((c.System,c.Faction)))continue;
            Ledger.Touch(c.Faction,tick);Ledger.Touch(c.Defender,tick);
            if(c.Strategic)
            {
                var sys=sysByAddress[c.System];
                if(Ledger.State.Wars.Count>=o.MaximumStrategicWars||Ledger.State.Wars.Any(w=>w.System==c.System&&!w.Done&&(w.A==c.Faction||w.B==c.Faction||w.A==c.Defender||w.B==c.Defender)))continue;
                var type=world.Home(c.Faction)==c.System&&world.Home(c.Defender)==c.System?BgsModel.CivilWar:BgsModel.War;
                var w=new StrategicWar{System=c.System,Type=type,A=c.Faction,B=c.Defender,Stage=0,StakeA=sys.Stake.TryGetValue(c.Faction,out var sa)?sa.Market:0,
                    StakeB=sys.Stake.TryGetValue(c.Defender,out var sb)?sb.Market:0,Start=tick};
                Ledger.State.Wars.Add(w);
                strategicTracks[(w.System,w.A,w.B,w.Start)]=new(){Start=tick,Strategic=true,Declared=true,Type=type};
                sys.Busy.Add(c.Faction);sys.Busy.Add(c.Defender);
                Stats.StrategicStarts++;
                continue;
            }
            if(!declarations.TryGetValue(c.System,out var dl))declarations[c.System]=dl=[];
            dl.Add((c.Faction,c.Defender));
        }
    }
    private double MaxNum(Sys sys)
    {
        if(!double.IsNaN(sys.DayMaxNum))return sys.DayMaxNum;
        var max=double.NegativeInfinity;
        foreach(var g in sys.Stake.Keys){var b=UtilityBound(sys,g,1);if(!double.IsNaN(b))max=Math.Max(max,b-o.CapUtilityBonus);}
        return sys.DayMaxNum=max;
    }
    private double FootNum(Sys sys)
    {
        if(!double.IsNaN(sys.DayFootNum))return sys.DayFootNum;
        var weakest=Weakest(sys);
        var b=weakest.Length==0?double.NaN:UtilityBound(sys,weakest,1,foot:true);
        return sys.DayFootNum=double.IsNaN(b)?double.NegativeInfinity:b-o.CapUtilityBonus;
    }
    private static string Weakest(Sys sys)=>sys.DayWeakest??=sys.Bloc?.Where(m=>sys.OwnedA.ContainsKey(m)).OrderBy(m=>sys.OwnedA[m]).ThenBy(m=>m,StringComparer.Ordinal).FirstOrDefault()??"";
    /// <summary>Round 7 (owner FW-D48: the calmer a system, the likelier outsiders intervene): the utility threshold of a foothold into it.</summary>
    private double FootThreshold(Sys sys)=>o.UtilityThreshold-o.FootholdThresholdPull*Math.Clamp(sys.Calm,0,1);
    private double SysWealth(Sys sys)=>double.IsNaN(sys.DayWealth)?sys.DayWealth=Wealth(sys.Source.Address):sys.DayWealth;
    private bool SysRuined(Sys sys)=>(sys.DayRuined<0?sys.DayRuined=Ledger.Governance(sys.Source.Address) is {RuinedSince:>=0}?1:0:sys.DayRuined)==1;
    /// <summary>A safe upper bound of <see cref="Utility"/> for any attacker with this income (every factor at its maximum; no bound for a ruined system).</summary>
    private double UtilityBound(Sys sys,string defender,double incomeSelf,bool foot=false)
    {
        if(sys.Wealth is not {} w||!sys.Stake.TryGetValue(defender,out var stake))return double.NaN;
        if(SysRuined(sys))return double.PositiveInfinity;
        var economy=w.Markets.TryGetValue(stake.Market,out var m)?m.Economy:1;
        var wsys=SysWealth(sys);
        var target=wsys*o.AssetShareWeight*stake.Value/sys.SumA*economy*Math.Max(1.0,o.CorporatePorts);
        return Ceiling(target*o.UtilityHorizonDays-o.ExpectedUpkeepDays*wsys,incomeSelf,foot);
    }
    /// <summary>
    /// A safe upper bound of the utility from its raw gain (target × horizon − upkeep, an upper bound itself: P ≤ 1, cost ≥ upkeep). A positive raw
    /// gain takes every factor at its maximum. Round 8: a foothold's threshold can be negative, so a negative raw gain is bounded too: every factor
    /// at its minimum (capped at 1) and the distance factor at the foothold range (a candidate is always within it); weariness and the home
    /// penalty only lower the utility. A war keeps the old bound (0 for a loss), which never prunes below its threshold of 1.
    /// </summary>
    private double Ceiling(double raw,double incomeSelf,bool foot)
    {
        var scaled=raw>=0||!foot
            ?Math.Max(0,raw)*Math.Max(1.0,Math.Max(o.AuthoritarianOffence,Math.Max(o.CriminalOffence,o.SocialOffence)))*Math.Max(1.0,o.RelationHostile)*(1+o.RevancheBonus)*(1+o.CalmPull+o.LiberationPull)
            :raw*Math.Min(1.0,Math.Min(o.AuthoritarianOffence,Math.Min(o.CriminalOffence,o.SocialOffence)))*Math.Min(1.0,o.RelationHostile)/(1+o.RangeLy/o.UtilityDistanceLy);
        return scaled/Math.Max(1,incomeSelf)+o.CapUtilityBonus;
    }
    /// <summary>6.6 utility in days of own income (NaN when the target cannot be attacked, e.g. a criminal raider and no settlement stake).</summary>
    private double Utility(string name,FactionTraits ft,double incomeSelf,double treasury,Sys sys,string defender,FactionTraits gt,Relation rel,bool outsider,double calm,long tick,bool prune=true,double? pruneAt=null,bool foot=false)
    {
        var w=sys.Wealth!;
        if(!sys.Stake.TryGetValue(defender,out var stake))return double.NaN;
        var character=Relations.CharacterOf(ft.Ethos);
        if(character==Character.Criminal&&stake.Rank!=BgsModel.SettlementRank)return double.NaN;
        var economy=w.Markets.TryGetValue(stake.Market,out var m)?m.Economy:1;
        var wsys=SysWealth(sys);
        // A liberator values a ruined system at the prosperity it would rebuild (its own family's target), not at today's ruin (FW-D34).
        var gov=Ledger.Governance(sys.Source.Address);
        var liberation=gov is {RuinedSince:>=0}&&sys.Controller.Length>0&&name!=sys.Controller&&Profile(name).Stance!=Stance.Anarchy&&Rel(name,sys.Controller)!=Relation.Allied
            &&(defender==sys.Controller||Rel(defender,sys.Controller)==Relation.Allied);
        var valued=liberation?(world.Wealth.Find(sys.Source.Address)?.Total??0)*Math.Max(gov!.Prosperity,Governance.ProsperityTarget(Profile(name).Family,o)):wsys;
        var target=valued*o.AssetShareWeight*stake.Value/sys.SumA*economy*(character==Character.Corporate&&stake.Rank<=2?o.CorporatePorts:1);
        // Safe upper bound (P ≤ 1, cost ≥ upkeep, every factor at its maximum, distance factor ≤ 1, penalties ≥ 0): skip the full evaluation when
        // even the bound cannot pass. It never changes a choice, only the pass time.
        // Round 8: a foothold prunes against its own (lower) threshold with the foothold bound.
        var ceiling=Ceiling(target*o.UtilityHorizonDays-o.ExpectedUpkeepDays*wsys,incomeSelf,foot);
        if(prune&&ceiling<=(pruneAt??o.UtilityThreshold))return double.NaN;
        var myFronts=fronts.GetValueOrDefault(name)+1;
        var cSelf=o.CommitNormal*Math.Max(0,treasury)/myFronts;
        var cDef=o.CommitNormal*Math.Max(0,Ledger.Treasury(defender))/Math.Max(1,fronts.GetValueOrDefault(defender));
        if(Relations.CharacterOf(gt.Ethos)==Character.Social)cDef*=o.SocialDefence;
        foreach(var x in sys.Source.Factions)
        {
            if(x.Name==name||x.Name==defender)continue;
            if(Rel(x.Name,defender)==Relation.Allied&&Rel(x.Name,name)!=Relation.Allied)cDef+=o.AllySupport*o.CommitNormal*Math.Max(0,Ledger.Treasury(x.Name))/Math.Max(1,fronts.GetValueOrDefault(x.Name));
        }
        var ownedHere=sys.OwnedA.ContainsKey(name);
        var d=ownedHere?0:Distance(name,sys.Source.Address);
        var defendersOwned=sys.Owners.Where(x=>x.Value==defender).Select(x=>x.Key);
        var sSelf=WarStrength.Strength(cSelf,world.Home(name)==sys.Source.Address,sys.Source.Controller==name,true,d,Military(sys.Source.Address,sys.Owners.Where(x=>x.Value==name).Select(x=>x.Key)),o,o.UtilityStrengthExponent);
        var sDef=WarStrength.Strength(cDef,world.Home(defender)==sys.Source.Address,sys.Source.Controller==defender,false,0,Military(sys.Source.Address,defendersOwned),o,o.UtilityStrengthExponent);
        var pWin=WarStrength.WinChance(sSelf,sDef);
        var cost=o.ExpectedUpkeepDays*wsys+o.CostCommitDays*cSelf;
        var characterFactor=character switch{Character.Authoritarian=>o.AuthoritarianOffence,Character.Social=>o.SocialOffence,Character.Criminal=>o.CriminalOffence,_=>1.0};
        var relation=rel==Relation.Hostile?o.RelationHostile:1.0;
        var pull=1+o.CalmPull*calm*(outsider?1:0);
        // 6.10 liberation (FW-D28): a ruined system draws lawful factions that are not allied to its controller, against the controller's bloc.
        if(liberation)pull+=o.LiberationPull*Governance.Ruin(gov!,o);
        var revanche=Ledger.Revanche(name,defender,tick)?1+o.RevancheBonus:1;
        var u=(target*o.UtilityHorizonDays*pWin-cost)*characterFactor*relation*pull*revanche/(1+d/o.UtilityDistanceLy)/Math.Max(1,incomeSelf);
        u-=o.WearinessUtility*Ledger.Weariness(name);
        if(world.Home(defender)==sys.Source.Address)u-=o.NativeHomePenalty;
        if(treasury>=o.TreasuryCapDays*incomeSelf-1e-6)u+=o.CapUtilityBonus;
        return u;
    }

    // ------------------------------------------------------------------ anchors never go quiet (Q7)
    private readonly Dictionary<ulong,int> quiet=new();
    /// <summary>An anchor with no war (pending or active, tactical or strategic) within its radius for AnchorQuietDays days gets the best available war
    /// there declared regardless of the utility threshold (validity rules still hold: 7%, not allied, no cooldown, a stake, nobody busy).</summary>
    private void AntiStall(long tick,List<Sys> list)
    {
        if(world.Anchors.Count==0)return;
        foreach(var (anchor,radius) in world.Anchors.OrderBy(x=>x.Address))
        {
            if(world.Wealth.Find(anchor)?.Coords is not {} at)continue;
            var near=world.Grid.Within(at,radius).Select(x=>x.Address).Where(sysByAddress.ContainsKey).Select(a=>sysByAddress[a]).OrderBy(x=>x.Source.Address).ToArray();
            var war=near.Any(x=>x.Source.Conflicts.Any(c=>c.Type is BgsModel.War or BgsModel.CivilWar&&c.Phase!=BgsModel.Recovering)
                ||Ledger.State.Wars.Any(w=>w.System==x.Source.Address&&!w.Done&&w.Stage!=WarProgress.WindDown)||declarations.ContainsKey(x.Source.Address));
            quiet[anchor]=war?0:quiet.GetValueOrDefault(anchor)+1;
            if(quiet[anchor]<o.AnchorQuietDays)continue;
            Choice? best=null;
            foreach(var sys in near)
            {
                if(sys.Wealth is null||sys.SumA<=0||sys.Source.Conflicts.Count>=o.MaximumConflicts||!sys.Source.Simulated&&!Strategic)continue;
                foreach(var f in sys.Source.Factions)
                {
                    if(f.Influence<o.ConflictMinimum||sys.Busy.Contains(f.Name))continue;
                    var income=Ledger.Income(f.Name);if(income<=0)continue;
                    foreach(var g in sys.Source.Factions)
                    {
                        if(g.Name==f.Name||g.Influence<o.ConflictMinimum||sys.Busy.Contains(g.Name)||!sys.Stake.ContainsKey(g.Name))continue;
                        var rel=Rel(f.Name,g.Name);
                        if(rel==Relation.Allied||Ledger.Cooling(sys.Source.Address,f.Name,g.Name,tick))continue;
                        var u=Utility(f.Name,Traits(f.Name),income,Ledger.Treasury(f.Name),sys,g.Name,Traits(g.Name),rel,!sys.OwnedA.ContainsKey(f.Name),sys.Calm,tick,prune:false);
                        if(double.IsNaN(u))continue;
                        if(Ledger.Recently(sys.Source.Address,f.Name,g.Name,tick))u-=o.PairRecentPenalty;
                        if(best is null||u>best.Utility+1e-12)best=new(f.Name,u,sys.Source.Address,g.Name,false,!sys.Source.Simulated,0);
                    }
                }
            }
            if(best is null)continue;
            var target=sysByAddress[best.System];
            target.Busy.Add(best.Faction);target.Busy.Add(best.Defender);
            if(best.Strategic)
            {
                if(Ledger.State.Wars.Count>=o.MaximumStrategicWars)continue;
                var w=new StrategicWar{System=best.System,Type=BgsModel.War,A=best.Faction,B=best.Defender,Stage=0,StakeA=target.Stake.TryGetValue(best.Faction,out var sa)?sa.Market:0,
                    StakeB=target.Stake.TryGetValue(best.Defender,out var sb)?sb.Market:0,Start=tick};
                Ledger.State.Wars.Add(w);
                strategicTracks[(w.System,w.A,w.B,w.Start)]=new(){Start=tick,Strategic=true,Declared=true,Type=w.Type};
            }
            else
            {
                if(!declarations.TryGetValue(best.System,out var dl))declarations[best.System]=dl=[];
                dl.Add((best.Faction,best.Defender));
            }
            Stats.AnchorForced++;
            quiet[anchor]=0;
        }
    }

    // ------------------------------------------------------------------ anchor rule for ground fights (round 3, FW-D42 Q1)
    /// <summary>Yesterday's end-of-day war views (the daily pass runs before today's ticks).</summary>
    private readonly Dictionary<(ulong,string,string),WarInfo> lastInfo=new();
    /// <summary>Wars to turn into ground fights at their next tick (system, attacker, defender): existing wars and today's anchor declarations.</summary>
    private readonly HashSet<(ulong,string,string)> ignite=[];
    /// <summary>The policy was rebuilt from a stored ledger and has not seen a day yet.</summary>
    private bool anchorBlind;
    /// <summary>
    /// Every anchor keeps an on-foot war within <see cref="FactionWarOptions.AnchorGroundLy"/> at all times. A war covers the anchor when it will still
    /// serve a ground fight after today's tick: an incident or ignited war in Preparation or Opening, or an Escalation that cannot end today. Without
    /// cover, the nearest ongoing war in Preparation or Opening with a settlement of either side becomes a ground fight at its stake (ignited), or else
    /// the best valid war there is declared and starts in Opening as an incident. FW-D27 holds: never between allies, no cooldown, 7%, a stake.
    /// Only simulated systems take part (a ground fight needs a tactical war).
    /// </summary>
    private void AnchorGround(long tick)
    {
        if(world.Anchors.Count==0||o.AnchorGroundLy<=0)return;
        var bySystem=lastInfo.Values.GroupBy(x=>x.System).ToDictionary(g=>g.Key,g=>g.OrderBy(x=>x.A,StringComparer.Ordinal).ThenBy(x=>x.B,StringComparer.Ordinal).ToArray());
        foreach(var (anchor,_) in world.Anchors.OrderBy(x=>x.Address))
        {
            if(world.Wealth.Find(anchor)?.Coords is not {} at)continue;
            var why=new int[7];
            if(AnchorWithin(at,o.AnchorGroundLy,tick,bySystem,why))continue;
            // Round 4 (FW-D43): no valid pair within 20 ly: the mercenary taxi range (30 ly) may carry the ground fight.
            if(o.AnchorFallbackLy>o.AnchorGroundLy&&AnchorWithin(at,o.AnchorFallbackLy,tick,bySystem,new int[7]))
            {Stats.AnchorFallback++;Stats.AnchorFallbackBy[anchor]=Stats.AnchorFallbackBy.GetValueOrDefault(anchor)+1;continue;}
            // Harness diagnostics: which anchor found no pair, and why the pairs within 20 ly failed (under 7%, busy, no stake, no on-foot settlement,
            // allied, cooling, the system full or without assets).
            Stats.AnchorGroundNone++;Stats.AnchorNone[anchor]=Stats.AnchorNone.GetValueOrDefault(anchor)+1;
            for(var i=0;i<why.Length;i++)Stats.AnchorWhy[i]+=why[i];
        }
    }
    /// <summary>One anchor within one radius: true when a war there already covers it, or one was ignited or declared; false when no valid pair exists.</summary>
    private bool AnchorWithin((double X,double Y,double Z) at,double radius,long tick,Dictionary<ulong,WarInfo[]> bySystem,int[] why)
    {
        var near=world.Grid.Within(at,radius).OrderBy(x=>x.Distance).ThenBy(x=>x.Address)
            .Where(x=>sysByAddress.TryGetValue(x.Address,out var y)&&y.Source.Simulated).Select(x=>sysByAddress[x.Address]).ToArray();
        WarInfo? candidate=null;
        foreach(var sys in near)
        {
            foreach(var w in bySystem.GetValueOrDefault(sys.Source.Address)??[])
            {
                if(w.Type is not(BgsModel.War or BgsModel.CivilWar)||!Ground(sys,w.A,w.B))continue;
                if(ignite.Contains((w.System,w.A,w.B))||CoversToday(w))return true;
                if(candidate is null&&w.Stage is WarProgress.Preparation or WarProgress.Opening&&!w.Incident)candidate=w;
            }
            if(declarations.TryGetValue(sys.Source.Address,out var dl)&&dl.Any(d=>ignite.Contains((sys.Source.Address,d.Attacker,d.Defender))))return true;
        }
        if(candidate is not null){ignite.Add((candidate.System,candidate.A,candidate.B));return true;}
        Choice? best=null;
        foreach(var sys in near)
        {
            if(sys.Wealth is null||sys.SumA<=0||sys.Source.Conflicts.Count>=o.MaximumConflicts){why[6]++;continue;}
            foreach(var f in sys.Source.Factions)
            {
                if(f.Influence<o.ConflictMinimum){why[0]++;continue;}
                if(sys.Busy.Contains(f.Name)){why[1]++;continue;}
                var income=Ledger.Income(f.Name);if(income<=0)continue;
                foreach(var g in sys.Source.Factions)
                {
                    if(g.Name==f.Name)continue;
                    if(g.Influence<o.ConflictMinimum){why[0]++;continue;}
                    if(sys.Busy.Contains(g.Name)){why[1]++;continue;}
                    if(!sys.Stake.ContainsKey(g.Name)){why[2]++;continue;}
                    if(!Ground(sys,f.Name,g.Name)){why[3]++;continue;}
                    var rel=Rel(f.Name,g.Name);
                    if(rel==Relation.Allied){why[4]++;continue;}
                    if(Ledger.Cooling(sys.Source.Address,f.Name,g.Name,tick)){why[5]++;continue;}
                    var u=Utility(f.Name,Traits(f.Name),income,Ledger.Treasury(f.Name),sys,g.Name,Traits(g.Name),rel,!sys.OwnedA.ContainsKey(f.Name),sys.Calm,tick,prune:false);
                    if(double.IsNaN(u))continue;
                    if(Ledger.Recently(sys.Source.Address,f.Name,g.Name,tick))u-=o.PairRecentPenalty;
                    if(best is null||u>best.Utility+1e-12)best=new(f.Name,u,sys.Source.Address,g.Name,false,false,0);
                }
            }
        }
        if(best is null)return false;
        var target=sysByAddress[best.System];
        target.Busy.Add(best.Faction);target.Busy.Add(best.Defender);
        if(!declarations.TryGetValue(best.System,out var list))declarations[best.System]=list=[];
        list.Add((best.Faction,best.Defender));
        ignite.Add((best.System,best.Faction,best.Defender));
        Stats.AnchorGroundDeclared++;
        return true;
    }
    /// <summary>Either side holds an on-foot settlement in the system (the host's eligibility; without it, any asset).</summary>
    private bool Ground(Sys sys,string a,string b)
    {
        var eligible=world.Settlements?.Invoke(sys.Source.Address);
        foreach(var (market,owner) in sys.Owners)
            if((owner==a||owner==b)&&(eligible is null||eligible.Contains(market)))return true;
        return false;
    }
    /// <summary>The war still serves a ground fight after today's tick (from its state at the end of yesterday).</summary>
    private bool CoversToday(WarInfo w)=>w.Stage switch
    {
        WarProgress.Preparation=>w.Incident,
        // An Opening may end today from its minimum day on: a raid always can, a war near the opening threshold can be blitzed or repelled.
        WarProgress.Opening=>w.Incident&&(w.StageDay+1<o.OpeningMinDays||!w.Raid&&Math.Max(w.OpenA,w.OpenB)<o.OpeningThreshold/2),
        WarProgress.Escalation=>w.StageDay+1<o.EscalationMaxDays&&(w.StageDay+1<o.EscalationMinDays||Math.Max(w.WonA,w.WonB)+1<o.WinDays),
        _=>false,
    };
    /// <summary>Turns a war in Preparation or Opening into a ground fight at its stake settlement: a Preparation war opens at once (an incident).</summary>
    private void Ignite(BgsSystemState s,BgsConflict c,long k,BgsOptions bo)
    {
        c.Ignited=true;
        if(c.Stage==WarProgress.Preparation)
        {
            c.Stage=WarProgress.Opening;c.StageDay=0;c.Phase=BgsModel.Active;c.ActiveSinceUnix=BgsModel.TickUnix(s.Address,k,bo);
        }
        if(StoryOf(s.Address,c) is {Incident:false} record)EmitBeat(record,WarStories.Beat(stories0,record,"incident"),k,bo);
        Publish(s,c,k,SystemWealth(s));
    }

    // ------------------------------------------------------------------ casus belli, story chains, news (owner FW-D38..FW-D40)
    private readonly StoryCatalogue stories0=StoryCatalogue.BuiltIn;
    private readonly Dictionary<(ulong,string,string,long),StoryRecord> stories=new();
    private readonly List<WorldEvent> events=[];
    /// <summary>The news events produced since the last drain (the host publishes them with its BGS write; bounded).</summary>
    public IReadOnlyList<WorldEvent> DrainEvents(){var list=events.ToArray();events.Clear();return list;}
    public IReadOnlyCollection<StoryRecord> Stories=>stories.Values;
    /// <summary>Harness/test seam: sees every news event the policy emits (the host still publishes them).</summary>
    public Action<WorldEvent>? Observe{get;set;}
    private StoryRecord? StoryOf(ulong system,BgsConflict c)=>stories.GetValueOrDefault((system,c.A,c.B,c.Start));
    private void BeginStory(BgsSystemState s,BgsConflict c,long k,BgsOptions? bo)
    {
        if(stories.ContainsKey((s.Address,c.A,c.B,c.Start)))return;
        if(stories.Count>=o.MaximumStrategicWars*4){Stats.StoriesSkipped++;return;}
        var record=WarStories.Begin(stories0,s.Address,c.A,c.B,c.Start,c.Type,c.StakeB!=0?c.StakeB:c.StakeA,Rel(c.A,c.B),Profile(c.A),Profile(c.B),o.IncidentScale);
        stories[(s.Address,c.A,c.B,c.Start)]=record;
        Stats.Causes[record.Cause]=Stats.Causes.GetValueOrDefault(record.Cause)+1;
        if(record.Incident)Stats.IncidentStarts++;else Stats.QuietStarts++;
        EmitBeat(record,WarStories.Beat(stories0,record,"start"),k,bo);
        EmitBeat(record,WarStories.Beat(stories0,record,record.Incident?"incident":"quiet"),k,bo);
    }
    private void Story(ulong system,BgsConflict c,long k,BgsOptions? bo,string stage)
    {
        if(StoryOf(system,c) is {} record)EmitBeat(record,WarStories.Beat(stories0,record,stage),k,bo);
    }
    /// <summary>The outcome beat (attacker, defender or draw) and the decisive commanders (hero beats; liberation when a ruined system changed hands).</summary>
    private void StoryOutcome(BgsSystemState s,BgsConflict c,long k,BgsOptions bo,WarOutcome outcome,int side)
    {
        if(StoryOf(s.Address,c) is not {} record)return;
        var (winner,loser)=side>0?(c.A,c.B):side<0?(c.B,c.A):("","");
        EmitBeat(record,WarStories.Beat(stories0,record,side>0?"attacker":side<0?"defender":"draw",winner,loser),k,bo);
        if(!o.HeroNews||side==0)return;
        var liberation=Ledger.Governance(s.Address) is {RuinedSince:>=0} g&&g.Controller==loser&&outcome!=WarOutcome.Repelled;
        foreach(var (credit,stage) in WarHeroes.Decisive(record,outcome,winner,o.HeroShare,o.HeroMinimum))
        {
            if(Ledger.State.Heroes.TryGetValue(credit.Key,out var last)&&k-last<o.HeroCooldownDays)continue;
            // Round 5: the name is resolved now (opt-out and shadow cover as of today); no name, no hero beat; the cooldown starts only with a beat.
            if(Named(credit.Key) is not {} name)continue;
            var heroStage=stage=="hero.war"&&liberation?"hero.liberation":stage;
            if(!EmitBeat(record,WarStories.Beat(stories0,record,heroStage,winner,loser,name,credit.Key),k,bo,credit.Key))continue;
            Ledger.State.Heroes[credit.Key]=k;
            Stats.Heroes++;
        }
    }
    /// <summary>
    /// Round 5: the host's display name of a commander key at the moment a hero beat is written (<see cref="WarHeroes.DisplayName"/>: the name as the
    /// game shows it, a covered ship, or null for an opt-out or the server switch off). Null callback or null result: the commander is never named.
    /// Names are never stored.
    /// </summary>
    public Func<string,string?>? CommanderName{get;set;}
    /// <summary>Round 5: hero cooldowns are kept only while they still matter, at most 4,096.</summary>
    private void PruneHeroes(long tick)
    {
        var heroes=Ledger.State.Heroes;
        foreach(var key in heroes.Where(x=>tick-x.Value>=o.HeroCooldownDays).Select(x=>x.Key).ToArray())heroes.Remove(key);
        if(heroes.Count>4096)foreach(var key in heroes.OrderBy(x=>x.Value).ThenBy(x=>x.Key,StringComparer.Ordinal).Take(heroes.Count-4096).Select(x=>x.Key).ToArray())heroes.Remove(key);
    }
    /// <summary>Harness diagnostics: eligible outsiders of a newly calm system (see <see cref="FactionWarStats.TrackFootholds"/>).</summary>
    private (int Range,int Range10,int Hostile) Eligible(Sys target)
    {
        if(target.Wealth?.Coords is not {} at||target.Bloc is null)return (0,0,0);
        var present=target.Source.Factions.Select(f=>f.Name).ToHashSet(StringComparer.Ordinal);
        var range=new HashSet<string>(StringComparer.Ordinal);var range10=new HashSet<string>(StringComparer.Ordinal);var hostile=new HashSet<string>(StringComparer.Ordinal);
        foreach(var (address,d) in world.Grid.Within(at,o.RangeLy+10))
        {
            if(!sysByAddress.TryGetValue(address,out var s))continue;
            foreach(var owner in s.OwnedA.Keys)
            {
                if(present.Contains(owner)||range10.Contains(owner)&&(d>o.RangeLy||range.Contains(owner))||Ledger.Income(owner)<=0)continue;
                if(Rel(owner,target.Leader)==Relation.Allied||target.Bloc.Any(m=>Rel(owner,m)==Relation.Allied))continue;
                range10.Add(owner);
                if(d<=o.RangeLy){range.Add(owner);if(Rel(owner,target.Leader)==Relation.Hostile)hostile.Add(owner);}
            }
        }
        return (range.Count,range10.Count,hostile.Count);
    }
    private void Foot(ulong address,int bit)
    {
        if(!Stats.TrackFootholds||!Stats.CalmOne.TryGetValue(address,out var mark)||mark.Campaign>=0||today-mark.Calm>90)return;
        Stats.FootFlags[address]=Stats.FootFlags.GetValueOrDefault(address)|bit;
    }
    private string? Named(string key)=>CommanderName?.Invoke(key) is {} name&&!string.IsNullOrWhiteSpace(name)?name:null;
    /// <summary>A commander's contribution to a side of the war in <paramref name="system"/> (owner FW-D40), by the host's commander key only.</summary>
    public void Credit(ulong system,string side,string key,double opening,double primary)
    {
        if(key.Length==0||!double.IsFinite(opening)||!double.IsFinite(primary))return;
        var record=stories.Values.Where(x=>x.System==system&&(x.A==side||x.B==side)).OrderByDescending(x=>x.Start).FirstOrDefault();
        if(record is null)return;
        var credit=record.Credits.FirstOrDefault(x=>x.Key==key);
        if(credit is null){if(record.Credits.Count>=16)return;record.Credits.Add(credit=new(){Key=key,Side=side});}
        credit.Side=side;credit.Opening+=Math.Max(0,opening);credit.Primary+=Math.Max(0,primary);
    }
    /// <summary>A commander's foothold missions for a running campaign.</summary>
    public void CreditFoothold(ulong target,string outsider,string key,double missions)
    {
        if(key.Length==0||!double.IsFinite(missions))return;
        foreach(var c in campaigns.Where(x=>x.Target==target&&x.Outsider==outsider))
        {
            c.Missions+=Math.Max(0,missions);
            var credit=c.Credits.FirstOrDefault(x=>x.Key==key);
            if(credit is null){if(c.Credits.Count>=16)continue;c.Credits.Add(credit=new(){Key=key,Side=outsider});}
            credit.Opening+=Math.Max(0,missions);
        }
    }
    /// <summary>A story beat as a world event. A hero beat (<paramref name="heroKey"/>) has its own news thread (the war's thread + the commander's digest),
    /// so it neither hides nor is hidden by the war's own beats and the BGS conflict events (which share the war's thread). True when emitted.</summary>
    private bool EmitBeat(StoryRecord record,StoryLine? line,long k,BgsOptions? bo,string heroKey="")
    {
        if(line is null||!o.StoryNews)return false;
        var war=WorldEventLog.Id("thread",record.System,record.Type,record.A,record.B,record.Start);
        var thread=heroKey.Length>0?WorldEventLog.Id("thread",record.System,record.Type,record.A,record.B,record.Start,"hero",WarStories.HeroDigest(heroKey)):war;
        return Emit("fw.story",record.System,k,bo,[record.A,record.B],("title",line.Title),("text",line.Text),("a",record.A),("b",record.B),("type",record.Type),
            ("asset",record.Asset==0?null:record.Asset),("cause",record.Cause),("chain",record.Chain),("stage",line.Stage),("beat",line.Index),
            ("thread",thread),("hero",heroKey.Length>0?"1":null),("war",heroKey.Length>0?war:null));
    }
    private bool Emit(string kind,ulong system,long k,BgsOptions? bo,IReadOnlyList<string> factions,params (string Key,object? Value)[] payload)
    {
        if(!o.StoryNews)return false;
        Stats.News[kind]=Stats.News.GetValueOrDefault(kind)+1;
        var item0=new WorldEvent("",0,kind,system,factions,[],"",WorldEventLog.Payload(payload));
        Observe?.Invoke(item0);
        if(events.Count>=10_000){Stats.NewsDropped++;return false;}
        var id=WorldEventLog.Id(kind,system,k,string.Join("|",payload.Where(x=>x.Key is "thread" or "stage" or "beat" or "title").Select(x=>x.Value?.ToString()??"")));
        events.Add(new(id,BgsModel.TickUnix(system,k,bo??BgsOptions.Default),kind,system,factions.Where(f=>f.Length>0).ToArray(),[],"",WorldEventLog.Payload(payload))); return true;
    }}
