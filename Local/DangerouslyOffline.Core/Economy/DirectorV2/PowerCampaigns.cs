namespace DangerouslyOffline.Core.Economy.DirectorV2;

// Separate strategic projection. Jurisdiction, minor-faction influence and assets are never written here.
internal sealed record Contractor(string Name,string Allegiance,string Government);
internal sealed record Circle(string Id,string Name,double X,double Y,double Z,long Population,string Economy,
    string Security,string Owner,string Status,string[] Presence,Contractor[] Factions,int Facilities);
internal sealed record Patron(string Name,string Bloc,string Method,string Focus,string Partner);
internal sealed record Mandate(string Power,string System,string Kind,int Cost,string Executor,string Partner,
    string Reason,string Target,double Effort,double Gain);
internal sealed record Pact(string A,string B,string Target,string Assault,string Cut,int Fee);
internal sealed record AccountBook(string Power,int Treasury,int Income,int Opening,int Spent,int Reserve);
internal sealed record Shift(string System,string From,string To,string Reason);
internal sealed record Petition(string System,string Power,string Executor,string Kind);
internal sealed record Dispute(string System,string A,string B);
internal sealed record Directive(string Bloc,string System,string Motive,int Value);
internal sealed record Week(int Start,int End,Mandate[] Claims,Pact[] Pacts,AccountBook[] Budgets,Petition[] Goals,
    Dispute[] Wars,Shift[] Results,string[] Disruptions,Directive[] Directives);

internal sealed class CampaignBoard
{
    // Limit planning work in unusually dense authored clusters. The radius remains 10 ly
    // in XYZ, regardless of the projection selected in the map.
    private const int Radius=10,MaxLinks=64,MaxCellProbes=128,Shortlist=64;
    private sealed class Front(Circle site,int index,ulong presence)
    {
        internal readonly Circle Site=site;
        internal readonly int Index=index;
        internal readonly ulong Presence=presence;
        internal readonly double Revenue=Math.Min(4,Math.Log10(1d+Math.Max(0,site.Population))*.43)+Math.Min(2,site.Facilities*.10);
        internal Front[] Links=[];
        internal ulong Owner,Reach;
    }
    private sealed record Bid(Patron Sponsor,Circle Site,string Kind,int Cost,Contractor Crew,double Effort,double Gain,string Reason)
    {
        internal string Power=>Sponsor.Name;
    }
    private readonly Dictionary<string,Circle> sites;
    private readonly Patron[] players;
    private readonly Dictionary<string,Front> fronts;
    private readonly Dictionary<string,ulong> seats;
    private readonly Dictionary<string,string> owners;
    private readonly Dictionary<string,int> cash=new();
    private readonly Dictionary<string,int> shockUntil=new();
    private readonly Dictionary<string,int> secureUntil=new();
    private readonly Dictionary<(string,string),double> pressure=new(),reliability=new(),threat=new();
    // Replacement parts, garrisons and patrols draw from the next two receipts. Repeated
    // failures make the same kind of operation less attractive even against a fresh target.
    private readonly Dictionary<string,(double Current,double Prior)> refit=new();
    private readonly Dictionary<(string Power,string Kind),double> replacement=new();
    private readonly Dictionary<(string,string),int> fatigued=new(),lastGoal=new();
    private readonly Dictionary<string,int> lastWar=new();
    private readonly Dictionary<string,int> isolation=new();
    private Directive[] priorities=[];
    private readonly HashSet<string> weekOneOwners;
    private readonly bool support,pacts;
    private readonly int seed;
    private int cycle;
    private Week? pending;
    private readonly Dictionary<string,int> prevBudget=new();
    internal CampaignBoard(IEnumerable<Circle> systems,IEnumerable<Patron> roster,int seed,bool support=true,bool alliances=true)
    {
        this.seed=seed;
        this.support=support;
        this.pacts=alliances&&support;
        players=roster.OrderBy(p=>p.Name,StringComparer.Ordinal).ToArray();
        if(players.Length>64)throw new InvalidDataException("The campaign supports at most 64 Powers.");
        seats=players.Select((p,i)=>(p.Name,Seat:1UL<<i)).ToDictionary(x=>x.Name,x=>x.Seat);
        sites=systems.OrderBy(s=>s.Id,StringComparer.Ordinal).ToDictionary(s=>s.Id);
        owners=sites.Values.ToDictionary(s=>s.Id,s=>s.Owner);
        weekOneOwners=owners.Where(x=>x.Value!="").Select(x=>x.Key).ToHashSet();
        foreach(var p in players)cash.Add(p.Name,18);
        if(owners.Values.Any(p=>p!=""&&!cash.ContainsKey(p)))throw new InvalidDataException("Unknown starting Power.");
        fronts=sites.Values.Select((s,index)=>new Front(s,index,s.Presence.Aggregate(0UL,(mask,p)=>mask|seats.GetValueOrDefault(p))))
            .ToDictionary(f=>f.Site.Id);
        IndexNeighbours();
    }

    private void IndexNeighbours()
    {
        static (int,int,int) Cell(Circle s)=>((int)Math.Floor(s.X/Radius),(int)Math.Floor(s.Y/Radius),(int)Math.Floor(s.Z/Radius));
        var cells=new Dictionary<(int,int,int),List<Front>>();
        foreach(var f in fronts.Values)
        {
            var s=f.Site;
            if(!double.IsFinite(s.X)||!double.IsFinite(s.Y)||!double.IsFinite(s.Z))
                throw new InvalidDataException($"Invalid coordinates for {s.Id}.");
            var key=Cell(s);
            if(!cells.TryGetValue(key,out var cell))cells.Add(key,cell=[]);
            cell.Add(f);
        }
        var found=new List<(double Squared,int Index,Front Other)>();
        foreach(var f in fronts.Values)
        {
            var s=f.Site;
            var (x,y,z)=Cell(s);
            found.Clear();
            for(int dx=-1;dx<=1;dx++)
            for(int dy=-1;dy<=1;dy++)
            for(int dz=-1;dz<=1;dz++)
            {
                if(!cells.TryGetValue((x+dx,y+dy,z+dz),out var cell))continue;
                // Oversubscribed cells use a stable, distributed sample, avoiding an all-pairs
                // fallback even when thousands of imported points have the same coordinates.
                int probes=Math.Min(MaxCellProbes,cell.Count);
                for(int i=0;i<probes;i++)
                {
                    var other=cell[probes==cell.Count?i:(int)((f.Index+(long)i*cell.Count/probes)%cell.Count)];
                    if(other==f)continue;
                    var a=other.Site.X-s.X;
                    var b=other.Site.Y-s.Y;
                    var c=other.Site.Z-s.Z;
                    var r2=a*a+b*b+c*c;
                    if(r2<=Radius*Radius)found.Add((r2,other.Index,other));
                }
            }
            found.Sort(static (a,b)=>a.Squared!=b.Squared?a.Squared.CompareTo(b.Squared):a.Index.CompareTo(b.Index));
            f.Links=new Front[Math.Min(MaxLinks,found.Count)];
            for(int i=0;i<f.Links.Length;i++)f.Links[i]=found[i].Other;
        }
    }

    private void ObserveReach()
    {
        foreach(var f in fronts.Values)f.Owner=seats.GetValueOrDefault(owners[f.Site.Id]);
        foreach(var f in fronts.Values)
        {
            f.Reach=f.Presence|f.Owner;
            foreach(var link in f.Links)
                if(link.Owner!=0&&!Cut(link.Site.Id))f.Reach|=link.Owner;
        }
    }
    internal string Control(string system)=>owners[system];
    // Local simulation jitter. The stable seed and ordered inputs avoid process-local string hashes.
    private static double Jitter(uint value)
    {
        unchecked
        {
            value=(value^(value>>16))*0x7feb352d;
            value=(value^(value>>15))*0x846ca68b;
            return (value^(value>>16))*(1d/4294967296);
        }
    }
    private double Noise(string decision,string power,string system)
    {
        unchecked
        {
            var h=(uint)seed+0x9E3779B9u*(uint)cycle;
            foreach(char c in decision)h=(h^c)*16777619u;
            h*=16777619u;
            foreach(char c in power)h=(h^c)*16777619u;
            h*=16777619u;
            foreach(char c in system)h=(h^c)*16777619u;
            return Jitter(h);
        }
    }
    private bool Cut(string id)=>shockUntil.GetValueOrDefault(id)>cycle;

    // Long-horizon state policy can shape a patron's return. It cannot requisition a fleet or award an asset.
    private IEnumerable<Directive> Priorities(Dictionary<string,Contractor[]> presence)
    {
        foreach(string bloc in new[]{"Federation","Empire","Alliance"})
        {
            var friendly=players.Where(p=>p.Bloc==bloc).Aggregate(0UL,(mask,p)=>mask|seats[p.Name]);
            if(friendly==0)continue;
            Directive? best=null;
            foreach(var f in fronts.Values)
            {
                var s=f.Site;
                if((friendly&f.Reach)==0||presence[s.Id].Length==0)continue;
                int contacts=0,links=0,rivals=0;
                foreach(var contractor in presence[s.Id])if(contractor.Allegiance==bloc)contacts++;
                foreach(var link in f.Links)
                    if((link.Owner&friendly)!=0)links++;
                    else if(link.Owner!=0)rivals++;
                bool domestic=(friendly&f.Owner)!=0;
                // Gross revenue potential is a proxy until a route ledger provides realised flows.
                int value=(int)Math.Min(28,3*Math.Log10(1d+Math.Max(0,s.Population)))+Math.Min(25,s.Facilities);
                int corridor=Math.Min(18,links*4)+Math.Min(8,rivals*2);
                int demand=bloc switch
                {
                    "Federation" when s.Economy is "Industrial" or "High Tech"=>14,
                    "Empire" when s.Economy is "Extraction" or "Refinery" or "Military"=>14,
                    "Alliance" when s.Economy is "Agriculture" or "Industrial"=>14,
                    _=>0
                };
                int score=value+corridor+demand+Math.Min(10,contacts*5)+(domestic?(Cut(s.Id)?10:-15):0);
                if(priorities.Any(o=>o.Bloc==bloc&&o.System==s.Id))score-=16;
                if(score<30||best!=null&&best.Value>=score)continue;
                best=new(bloc,s.Id,domestic?"Обезопасить снабжение":demand>0?"Доступ к профильной отрасли":
                    links>=2?"Связать опорные системы":"Доступ к крупному рынку",Math.Min(score,100));
            }
            if(best!=null)yield return best;
        }
    }
    private double Help(string id,string power,ISet<string>? disabled=null)
    {
        if(!support||power.Length==0||Cut(id)||disabled?.Contains(id)==true)return 0;
        // A single neighbour is useful. The sixth one cannot make a knot of systems invulnerable.
        int count=0;
        var seat=seats[power];
        foreach(var link in fronts[id].Links)
            if(link.Owner==seat&&!Cut(link.Site.Id)&&disabled?.Contains(link.Site.Id)!=true)count++;
        return 4.6*count/(count+2.5);
    }
    private double Hold(Circle s)
    {
        string current=owners[s.Id];
        if(current=="")return 2.7;
        double baseValue=5.7;
        if(weekOneOwners.Contains(s.Id)&&s.Owner==current)
            baseValue+=s.Status switch{"Stronghold"=>1.3,"Fortified"=>.7,_=>0};
        return baseValue+(secureUntil.GetValueOrDefault(s.Id)>cycle?1.5:0);
    }
    private static bool Fits(Patron p,Contractor f)=>p.Partner switch
    {
        "Democratic"=>f.Government is "Democracy" or "Cooperative" or "Confederacy",
        "Authoritarian"=>f.Government is "Feudal" or "Dictatorship" or "Patronage",
        "Anarchic"=>f.Government=="Anarchy",
        _=>f.Government==p.Partner
    };
    private static double Value(Patron p,PowerPersona persona,Front front)
    {
        var s=front.Site;
        var utility=front.Revenue+persona.Industry(s);
        if(s.Security==p.Focus||s.Economy==p.Focus)utility+=2;
        if(p.Method=="trade")utility+=Math.Min(1.6,.08*s.Facilities);
        if(p.Method=="relief"&&s.Security=="Low"||p.Method=="order"&&s.Security=="High"||
           p.Method=="mandate"&&s.Economy=="Military"||p.Method=="autonomy"&&s.Security=="Low")utility+=1.4;
        return 5+utility;
    }

    private IEnumerable<Bid> Bids(Patron p,PowerPersona persona,Front front,Contractor[] roster,Dictionary<string,int> assets,bool war)
    {
        var s=front.Site;
        var id=s.Id;
        var owner=owners[id];
        double allied=Help(id,p.Name),hostile=Help(id,owner);
        bool own=owner==p.Name;
        var prior=pressure.GetValueOrDefault((p.Name,id));
        double risk=threat.GetValueOrDefault((p.Name,id));
        var value=Value(p,persona,front);
        var directive=priorities.FirstOrDefault(d=>d.Bloc==p.Bloc&&d.System==id);
        bool sameBloc=owner!=""&&!own&&p.Bloc!="Independent"&&players.Any(q=>q.Name==owner&&q.Bloc==p.Bloc);
        foreach(var kind in own?new[]{"defend"}:owner==""?new[]{"attack"}:new[]{"attack","undermine"})
        {
            var cost=kind switch{"attack"=>6,"defend"=>3,_=>4};
            var targetPlayer=players.FirstOrDefault(x=>x.Name==owner);
            var tolerance=kind=="attack"?persona.Attack:persona.Disruption;
            var provision=own?0:cost*replacement.GetValueOrDefault((p.Name,kind))*(1-tolerance*.008);
            var bias=persona.Interest(kind,war)+.6*Noise(kind,p.Name,id)-provision;
            foreach(var f in roster)
            {
                var key=(p.Name,f.Name);
                int holdings=assets.GetValueOrDefault(f.Name);
                bool native=f.Allegiance!="Independent"&&f.Allegiance==p.Bloc;
                bool loyal=!own&&targetPlayer!=null&&f.Allegiance!="Independent"&&f.Allegiance==targetPlayer.Bloc&&!native;
                bool covert=kind=="undermine";
                double trust=reliability.GetValueOrDefault(key);
                // Local participation has a separate reservation price. A settled proprietor has more to lose.
                double local=(native?1.5:f.Allegiance=="Independent"?.45:-.9)+(Fits(p,f)?1:0)+trust
                    +(own?Math.Min(2,holdings*.45):holdings==0?.55:-Math.Min(2,holdings*.32))
                    -(loyal?2:0)-(covert&&f.Government!="Anarchy"?.5:0)-(war&&!own?.6:0)
                    +Noise("offer",f.Name,id)-.45;
                if(local<.05)continue;
                double effort=(kind=="attack"?6.4:kind=="defend"?2.2:4.9)+Math.Min(1.6,.40*local)+Math.Min(1.1,.19*holdings)
                    +(covert&&p.Method=="order"?.5:0);
                var interest=kind switch
                {
                    "defend"=>value*Math.Min(.95,.11+.27*risk+(war?.28:0)+(Cut(id)?.33:0))-.23*hostile,
                    "undermine"=>.52*value+.86*hostile+.4*allied-(Cut(id)?5:0)-1.45,
                    _=>value*Math.Clamp(.71+.075*(effort+allied*.6-Hold(s)-hostile)+.07*prior,.07,.98)
                };
                // All players see the same opening board. No one sees the other side's orders.
                double political=directive!=null&&!sameBloc?directive.Value*.042:0;
                double net=interest+political-cost-(sameBloc?2.4:0)-.6*fatigued.GetValueOrDefault((p.Name,id))+bias;
                if(net<.1)continue;
                yield return new(p,s,kind,cost,f,effort,net,political>0?directive!.Motive:kind switch
                {
                    "defend" when Cut(id)=>"Восстановить линию снабжения",
                    "defend" when war=>"Удержать позиции во время войны",
                    "defend"=>"Отразить повторное давление",
                    "undermine"=>"Ослабить соседнюю сеть поддержки",
                    _ when prior>0=>"Закрепить влияние прошлой недели",
                    _ when persona.Research>=80&&s.Economy is "High Tech" or "HighTech"=>"Получить доступ к исследовательским центрам",
                    _ when persona.Research>=80&&s.Economy=="Industrial"=>"Развить прикладные исследования",
                    _ when owner==""=>"Занять свободную систему",
                    _ when s.Economy==p.Focus=>"Получить доступ к профильной отрасли",
                    _=>"Расширить зону влияния"
                });
            }
        }
    }

    // Calling Plan repeatedly cannot release or change a mandate. End is exclusive.
    internal Week Plan(int day,Dictionary<string,Contractor[]> membership,Dictionary<string,Dictionary<string,int>> holdings,
        ISet<string> wars)
    {
        if(pending is {} frozen&&day>=frozen.Start&&day<frozen.End)return frozen;
        if(day!=cycle*7||pending!=null)throw new InvalidOperationException("Settle the prior week first.");
        var available=new Dictionary<string,int>();
        var emergency=new Dictionary<string,int>();
        var fees=new Dictionary<string,int>();
        var options=new List<Bid>();
        ObserveReach();
        if(cycle%4==0)priorities=Priorities(membership).ToArray();
        var held=new int[players.Length];
        var exposed=new double[players.Length];
        var revenue=new double[players.Length];
        var active=new bool[players.Length];
        var styles=players.Select(p=>PowerPersona.For(p.Name)).ToArray();
        var duties=players.Select(p=>priorities.FirstOrDefault(d=>d.Bloc==p.Bloc)?.System).ToArray();
        // Each reachable site enters one of three shortlists per Power: home, expansion, rival.
        // A lucrative uncontested sector cannot crowd every threatened or rival system off the ballot.
        var shortlists=Enumerable.Range(0,3*players.Length)
            .Select(_=>new PriorityQueue<Front,(double Score,int Tie)>(Shortlist+1)).ToArray();
        foreach(var f in fronts.Values)
        {
            var id=f.Site.Id;
            var remaining=f.Reach;
            if(remaining==0)continue;
            var war=wars.Contains(id);
            var cut=Cut(id);
            while(remaining!=0)
            {
                int i=System.Numerics.BitOperations.TrailingZeroCount(remaining);
                remaining&=remaining-1;
                var p=players[i];
                var value=Value(p,styles[i],f);
                active[i]=true;
                bool own=f.Owner==(1UL<<i);
                if(own)
                {
                    held[i]++;
                    revenue[i]+=value;
                    exposed[i]+=cut||war?1:Math.Min(1,threat.GetValueOrDefault((p.Name,id)));
                }
                if(membership[id].Length==0)continue;
                double local=own?threat.GetValueOrDefault((p.Name,id))*3:pressure.GetValueOrDefault((p.Name,id));
                // Reserve some room for new fronts and give the next four-week priority weight.
                double score=value+local+(cut&&own?5:0)+(war?1+styles[i].Relief*.035:0)
                    +(duties[i]==id?10:0)+2*Jitter(unchecked((uint)(seed+cycle*20219+i*28793+f.Index*16387)));
                var queue=shortlists[3*i+(own?0:f.Owner==0?1:2)];
                var priority=(score,-f.Index);
                if(queue.Count<Shortlist)queue.Enqueue(f,priority);
                else queue.EnqueueDequeue(f,priority);
            }
        }
        for(int i=0;i<players.Length;i++)
        {
            var p=players[i];
            // Administrative costs eat a growing fraction of gross receipts, not an unbounded
            // quadratic penalty that wipes out an entire galaxy's defence allowance.
            int gross=!active[i]?0:13+(int)(revenue[i]/9*(42d/(42d+held[i])));
            var upkeep=refit.GetValueOrDefault(p.Name);
            int income=Math.Max(0,gross-(int)Math.Ceiling(.65*upkeep.Current+.35*upkeep.Prior));
            prevBudget[p.Name]=Math.Max(cash[p.Name],Math.Min(64,cash[p.Name]+income));
            available[p.Name]=prevBudget[p.Name];fees[p.Name]=0;
            // A patrol costs 3 points. At most five systems can be defended. A risk-tolerant
            // leader holds fewer resources back, a relief-oriented one protects more of them.
            double caution=.5+.005*(styles[i].Relief-styles[i].Attack);
            emergency[p.Name]=(int)Math.Ceiling(3*Math.Min(5,exposed[i])*caution);
            for(int lane=0;lane<3;lane++)
                foreach(var (front,_) in shortlists[3*i+lane].UnorderedItems)
                {
                    var id=front.Site.Id;
                    options.AddRange(Bids(p,styles[i],front,membership[id],holdings[id],wars.Contains(id)));
                }
        }

        var bids=options.OrderByDescending(b=>b.Gain+.25*b.Effort).ThenBy(b=>b.Power,StringComparer.Ordinal)
            .ThenBy(b=>b.Site.Id,StringComparer.Ordinal).ThenBy(b=>b.Crew.Name,StringComparer.Ordinal)
            .ThenBy(b=>b.Kind,StringComparer.Ordinal).ToArray();
        var taken=new List<Mandate>();
        var alliances=new List<Pact>();
        var commissioned=new HashSet<(string,string)>();
        var contracts=new Dictionary<string,int>();
        var byPower=new Dictionary<string,int>();
        var byKind=new Dictionary<(string,string),int>();
        var ordered=new HashSet<(string,string)>();
        bool Free(Bid b,int extra=0)=>available[b.Power]>=b.Cost+extra+(b.Kind=="defend"?0:emergency[b.Power])&&
            byPower.GetValueOrDefault(b.Power)<10&&byKind.GetValueOrDefault((b.Power,b.Kind))<5&&!ordered.Contains((b.Power,b.Site.Id))&&
            !commissioned.Contains((b.Site.Id,b.Crew.Name))&&contracts.GetValueOrDefault(b.Crew.Name)<3&&
            !alliances.Any(a=>(a.A==b.Power&&a.B==owners[b.Site.Id]||a.B==b.Power&&a.A==owners[b.Site.Id])&&b.Kind!="defend");
        void Commit(Bid b,string partner="",int fee=0)
        {
            taken.Add(new(b.Power,b.Site.Id,b.Kind,b.Cost,b.Crew.Name,partner,b.Reason,owners[b.Site.Id],
                Math.Round(b.Effort,2),Math.Round(b.Gain+fee,2)));
            available[b.Power]-=b.Cost;
            if(b.Kind=="defend")emergency[b.Power]=Math.Max(0,emergency[b.Power]-b.Cost);
            commissioned.Add((b.Site.Id,b.Crew.Name));
            ordered.Add((b.Power,b.Site.Id));
            byPower[b.Power]=byPower.GetValueOrDefault(b.Power)+1;
            byKind[(b.Power,b.Kind)]=byKind.GetValueOrDefault((b.Power,b.Kind))+1;
            contracts[b.Crew.Name]=contracts.GetValueOrDefault(b.Crew.Name)+1;
        }

        // Pact: one member attacks a hub, the other cuts an adjacent support source for a fee.
        // Both must gain versus their independent alternatives. Neither can transfer a system by agreement.
        if(pacts)
        {
            static double Hurdle(string power)=>.8-.004*PowerPersona.For(power).Diplomacy;
            var raids=bids.Where(b=>b.Kind=="undermine").GroupBy(b=>b.Site.Id)
                .ToDictionary(g=>g.Key,g=>g.DistinctBy(b=>b.Power).ToArray());
            var opportunity=bids.GroupBy(b=>b.Power).ToDictionary(g=>g.Key,g=>g.Select(b=>b.Gain/b.Cost).Max());
            var signers=new HashSet<string>();
            foreach(var a in bids.Where(b=>b.Kind=="attack"&&owners[b.Site.Id]!=""&&Help(b.Site.Id,owners[b.Site.Id])>=2).DistinctBy(b=>(b.Power,b.Site.Id)))
            {
                if(signers.Contains(a.Power)||!Free(a,1))continue;
                var defender=owners[a.Site.Id];
                var candidates=fronts[a.Site.Id].Links.Select(f=>f.Site.Id).Where(x=>owners[x]==defender&&!Cut(x)&&raids.ContainsKey(x))
                    .SelectMany(x=>raids[x]).Where(b=>b.Power!=a.Power&&!signers.Contains(b.Power)&&Free(b)&&b.Gain+1>=Hurdle(b.Power)*opportunity[b.Power]*b.Cost);
                var partner=candidates.OrderByDescending(b=>b.Gain+.3*b.Effort).FirstOrDefault();
                if(partner==null)continue;
                double benefit=.22*Value(a.Sponsor,PowerPersona.For(a.Power),fronts[a.Site.Id])+.4*reliability.GetValueOrDefault((a.Power,partner.Power));
                if(benefit<=1||a.Gain+benefit-1<Hurdle(a.Power)*opportunity[a.Power]*(a.Cost+1))continue;
                alliances.Add(new(a.Power,partner.Power,defender,a.Site.Id,partner.Site.Id,1));
                available[a.Power]--;fees[partner.Power]++;
                Commit(a with{Gain=a.Gain+benefit},partner.Power,-1);
                Commit(partner,a.Power,1);
                signers.Add(a.Power);signers.Add(partner.Power);
            }
        }
        foreach(var b in bids)
            if(Free(b)&&!alliances.Any(x=>(x.A==b.Power&&x.Cut==b.Site.Id)||(x.B==b.Power&&x.Assault==b.Site.Id)))
                Commit(b);
        var budgets=players.Select(p=>new AccountBook(p.Name,cash[p.Name],prevBudget[p.Name]-cash[p.Name],
            prevBudget[p.Name],prevBudget[p.Name]-available[p.Name],available[p.Name]+fees[p.Name])).ToArray();
        var goals=new List<Petition>();
        var disputes=new List<Dispute>();
        foreach(var g in taken.GroupBy(o=>o.System))
        {
            var attack=g.FirstOrDefault(o=>o.Kind=="attack");
            var defence=g.FirstOrDefault(o=>o.Kind=="defend");
            if(attack!=null&&defence!=null&&!wars.Contains(g.Key)&&cycle>=lastWar.GetValueOrDefault(g.Key))
            {
                disputes.Add(new(g.Key,attack.Executor,defence.Executor));
                lastWar[g.Key]=cycle+5;
            }
            // A patron may decline to fund evacuation. Another committed party can take
            // responsibility. Ordinary civilian requests have an independent local authority.
            var sponsor=wars.Contains(g.Key)
                ?g.FirstOrDefault(c=>c.Kind is "defend" or "attack"&&Noise("evacuation",c.Power,g.Key)<PowerPersona.For(c.Power).Relief*.01)
                :defence??attack;
            if(sponsor!=null&&sites[g.Key].Facilities>0&&(wars.Contains(g.Key)||Cut(g.Key)||sponsor.Partner!="")&&
                cycle>=lastGoal.GetValueOrDefault((sponsor.Power,g.Key)))
            {
                goals.Add(new(g.Key,sponsor.Power,sponsor.Executor,wars.Contains(g.Key)?"evacuation":defence!=null?"supply":"convoy"));
                lastGoal[(sponsor.Power,g.Key)]=cycle+4;
            }
        }
        return pending=new(day,day+7,taken.ToArray(),alliances.ToArray(),budgets,goals.ToArray(),disputes.ToArray(),[],[],priorities);
    }

    internal Week Settle(int day)
    {
        var plan=pending??throw new InvalidOperationException("No active mandates.");
        if(day!=plan.End)throw new InvalidOperationException("A campaign must run seven days.");
        var changes=new List<Shift>();
        var blocked=new HashSet<string>();
        var expenses=new Dictionary<(string Power,string Kind),(double Work,int Cost)>();
        var spare=new Dictionary<(string,string),double>();
        var force=plan.Claims.ToDictionary(o=>o,o=>o.Effort*(.72+.56*Noise("delivery",o.Power,o.System)));
        var groups=plan.Claims.GroupBy(o=>o.System).ToDictionary(g=>g.Key,g=>g.ToArray());
        foreach(var (id,claims) in groups)
        {
            var defence=claims.FirstOrDefault(c=>c.Kind=="defend");
            var resistance=4.4+Help(id,owners[id])*.33+(defence==null?0:force[defence]*.6);
            foreach(var raid in claims.Where(c=>c.Kind=="undermine"&&force[c]>resistance))
            {
                spare[(raid.Power,id)]=force[raid]-resistance;
                blocked.Add(id);
            }
        }
        foreach(var key in pressure.Keys.ToArray())pressure[key]*=.55;
        foreach(var key in threat.Keys.ToArray())threat[key]*=.54;
        foreach(var key in fatigued.Keys.ToArray())fatigued[key]=Math.Max(0,fatigued[key]-1);
        foreach(var (id,claims) in groups)
        {
            string incumbent=owners[id];
            var defence=claims.FirstOrDefault(c=>c.Kind=="defend");
            double hold=Hold(sites[id])+Help(id,incumbent,blocked)+(defence==null?0:force[defence]);
            var attacks=claims.Where(c=>c.Kind=="attack").ToArray();
            var scores=new List<(Mandate Order,double Score)>();
            foreach(var c in attacks)
            {
                double assist=Help(id,c.Power,blocked)*.60;
                // Only capacity left over after overcoming the donor's own defences can assist the assault.
                var pact=plan.Pacts.FirstOrDefault(p=>p.A==c.Power&&p.Assault==id);
                double breach=pact==null?0:Math.Min(Help(id,incumbent),spare.GetValueOrDefault((pact.B,pact.Cut)));
                double score=pressure.GetValueOrDefault((c.Power,id))+force[c]+assist+breach-hold;
                pressure[(c.Power,id)]=Math.Clamp(score,0,8);
                scores.Add((c,score));
            }
            var sorted=scores.OrderByDescending(x=>x.Score).ToArray();
            if(sorted.Length>0&&sorted[0].Score>=(incumbent==""?3:2.5)&&
                (sorted.Length==1||sorted[0].Score-sorted[1].Score>=.75))
                changes.Add(new(id,incumbent,sorted[0].Order.Power,incumbent==""?"Установлен контроль":"Прорыв обороны"));
            if(incumbent!="")threat[(incumbent,id)]=Math.Min(4,threat.GetValueOrDefault((incumbent,id))+attacks.Length+claims.Count(c=>c.Kind=="undermine")*.7);
            foreach(var c in claims)
            {
                var success=c.Kind switch{"attack"=>changes.Any(x=>x.System==id&&x.To==c.Power),
                    "defend"=>!changes.Any(x=>x.System==id),_=>spare.ContainsKey((c.Power,id))};
                // Successful attacks need a garrison. A defeated force has to replace ships
                // and materiel. These are planning costs, never player credits or kill claims.
                double burden=c.Kind switch{"attack"=>success?.4:.9,"defend"=>success?.08:.6,_=>success?.18:.6};
                var expense=expenses.GetValueOrDefault((c.Power,c.Kind));
                expenses[(c.Power,c.Kind)]=(expense.Work+c.Cost*burden,expense.Cost+c.Cost);
                var pair=(c.Power,c.Executor);
                reliability[pair]=.8*reliability.GetValueOrDefault(pair)+(success?.24:-.14);
                fatigued[(c.Power,id)]=success?1:3;
            }
        }
        foreach(var c in plan.Pacts)
        {
            var pair=(c.A,c.B);
            reliability[pair]=.7*reliability.GetValueOrDefault(pair)+(spare.ContainsKey((c.B,c.Cut))?.5:-.4);
        }
        foreach(var (id,owner) in owners)
        {
            // Consecutive unsupported disruptions may force a withdrawal. They never name a successor.
            bool stranded=owner!=""&&(blocked.Contains(id)||Cut(id))&&
                (!groups.TryGetValue(id,out var local)||!local.Any(c=>c.Kind=="defend"))
                &&!fronts[id].Links.Any(f=>owners[f.Site.Id]==owner&&!blocked.Contains(f.Site.Id)&&!Cut(f.Site.Id))&&!changes.Any(c=>c.System==id);
            if(!stranded){isolation.Remove(id);continue;}
            isolation[id]=isolation.GetValueOrDefault(id)+1;
            if(isolation[id]>=2)changes.Add(new(id,owner,"","Отход после двух недель срыва снабжения"));
        }
        foreach(var id in blocked)shockUntil[id]=cycle+2;
        foreach(var m in changes)
        {
            owners[m.System]=m.To;
            weekOneOwners.Remove(m.System);
            secureUntil[m.System]=cycle+3;
            shockUntil.Remove(m.System);
            foreach(var p in players)pressure.Remove((p.Name,m.System));
        }
        foreach(var b in plan.Budgets)
        {
            cash[b.Power]=b.Reserve;
            var required=expenses.Where(e=>e.Key.Power==b.Power).Sum(e=>e.Value.Work);
            refit[b.Power]=(required,refit.GetValueOrDefault(b.Power).Current);
        }
        foreach(var (key,expense) in expenses)
        {
            double fraction=expense.Work/expense.Cost;
            replacement[key]=.5*fraction+.5*replacement.GetValueOrDefault(key,fraction);
        }
        cycle++;
        pending=null;
        return plan with{Results=changes.ToArray(),Disruptions=blocked.Order(StringComparer.Ordinal).ToArray()};
    }
}
