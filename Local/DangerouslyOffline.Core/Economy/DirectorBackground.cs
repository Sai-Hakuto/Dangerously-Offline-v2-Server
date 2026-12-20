using System.Globalization;

namespace DangerouslyOffline.Core.Economy;

/// <summary>A cube of the galaxy grid (spec 3.1), keyed by integer cube coordinates.</summary>
public readonly record struct DirectorCell(int X,int Y,int Z)
{
    private const int Offset=1<<20;
    public static DirectorCell At(double x,double y,double z,int cellLy)=>new(Coordinate(x,cellLy),Coordinate(y,cellLy),Coordinate(z,cellLy));
    private static int Coordinate(double value,int cellLy)=>(int)Math.Clamp(Math.Floor(value/cellLy),-Offset,Offset-1);
    public long Key=>((long)(X+Offset)<<42)|((long)(Y+Offset)<<21)|(long)(Z+Offset);
    public override string ToString()=>string.Create(CultureInfo.InvariantCulture,$"{X},{Y},{Z}");
}

/// <summary>A populated system as the digest lists it: the only inputs of the pure background layer.</summary>
public readonly record struct DirectorSystem(ulong Address,float X,float Y,float Z,long Population,string PrimaryEconomy,string SecondaryEconomy,string Security)
{
    public bool HasEconomy(string economy)=>PrimaryEconomy.Equals(economy,StringComparison.OrdinalIgnoreCase)||SecondaryEconomy.Equals(economy,StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The populated systems of a pack by cell (spec 3.1), built once per pack from the daily digest; immutable, so queries need no lock. No shard is read: the
/// economy, population and security of the digest are all the background layer may read (shards are 13-36 MB of gzip each).
/// </summary>
public sealed class DirectorGalaxy
{
    private readonly DirectorSystem[] systems;
    private readonly Dictionary<long,(DirectorCell Cell,int Start,int Count)> cells;
    private readonly Dictionary<ulong,int> rows;
    public int CellLy{get;}
    public int Count=>systems.Length;
    public IEnumerable<DirectorCell> Cells=>cells.Values.Select(cell=>cell.Cell).OrderBy(cell=>cell.Key);
    private DirectorGalaxy(DirectorSystem[] systems,Dictionary<long,(DirectorCell,int,int)> cells,int cellLy)
    {
        this.systems=systems;this.cells=cells;CellLy=cellLy;
        rows=new(systems.Length);for(var i=0;i<systems.Length;i++)rows[systems[i].Address]=i;
    }
    /// <summary>Builds the index. A row without a population or with a repeated address is skipped; economy strings are interned.</summary>
    public static DirectorGalaxy Create(IEnumerable<DirectorSystem> rows,int cellLy=50)
    {
        var list=new List<(long Key,DirectorSystem Row)>();var seen=new HashSet<ulong>();var names=new Dictionary<string,string>(StringComparer.Ordinal);
        string Intern(string text){if(!names.TryGetValue(text,out var known))names[text]=known=text;return known;}
        foreach(var row in rows)
        {
            if(row.Address==0||row.Population<=0||!float.IsFinite(row.X)||!float.IsFinite(row.Y)||!float.IsFinite(row.Z))continue;
            var address=row.Address&FactionIdentity.SystemMask;
            if(!seen.Add(address))continue;
            list.Add((DirectorCell.At(row.X,row.Y,row.Z,cellLy).Key,row with{Address=address,PrimaryEconomy=Intern(row.PrimaryEconomy),SecondaryEconomy=Intern(row.SecondaryEconomy),Security=Intern(row.Security)}));
        }
        list.Sort((a,b)=>a.Key!=b.Key?a.Key.CompareTo(b.Key):a.Row.Address.CompareTo(b.Row.Address));
        var systems=new DirectorSystem[list.Count];var cells=new Dictionary<long,(DirectorCell,int,int)>();
        for(var i=0;i<list.Count;i++)
        {
            var row=list[i].Row;systems[i]=row;
            cells[list[i].Key]=cells.TryGetValue(list[i].Key,out var cell)?(cell.Item1,cell.Item2,cell.Item3+1):(DirectorCell.At(row.X,row.Y,row.Z,cellLy),i,1);
        }
        return new(systems,cells,cellLy);
    }
    /// <summary>The index of a pack's daily digest. Throws InvalidDataException when the pack has none.</summary>
    public static DirectorGalaxy FromPack(EconomyPack pack,int cellLy=50)
    {
        if(pack.DailyDigestSha256 is not {} hash)throw new InvalidDataException("The economy pack has no daily digest (populated systems with coordinates).");
        var digest=DailyDigestPack.Load(pack.Root,hash);
        return Create(Rows(),cellLy);
        IEnumerable<DirectorSystem> Rows()
        {
            for(var page=0;page<digest.Pages;page++)
                foreach(var row in digest.ReadPage(page))
                    yield return new(row.Address,(float)row.X,(float)row.Y,(float)row.Z,row.Population,row.PrimaryEconomy,row.SecondaryEconomy,row.Security);
        }
    }
    public ReadOnlySpan<DirectorSystem> Members(DirectorCell cell)=>cells.TryGetValue(cell.Key,out var found)?systems.AsSpan(found.Start,found.Count):default;
    public DirectorSystem? Find(ulong address)=>rows.TryGetValue(address&FactionIdentity.SystemMask,out var row)?systems[row]:null;
    /// <summary>The cells a sphere touches (occupied cells only).</summary>
    public IEnumerable<DirectorCell> CellsNear(double x,double y,double z,double radiusLy)
    {
        var low=DirectorCell.At(x-radiusLy,y-radiusLy,z-radiusLy,CellLy);var high=DirectorCell.At(x+radiusLy,y+radiusLy,z+radiusLy,CellLy);
        for(var cx=low.X;cx<=high.X;cx++)for(var cy=low.Y;cy<=high.Y;cy++)for(var cz=low.Z;cz<=high.Z;cz++)
            if(cells.ContainsKey(new DirectorCell(cx,cy,cz).Key))yield return new(cx,cy,cz);
    }
}

/// <summary>
/// One director event. Everything else (goods, factors, news) is derived from it. <see cref="Origin"/>: 'b' background, 'd' a developer spawn; 'f' (focus) and 't' (twist child)
/// are the stored layers of phase 4. <see cref="ReliefAt"/> is the player relief of phase 4 (0 for every event outside the stored layer).
/// </summary>
/// <param name="From">The first moment the relief counts (unix): a window that started earlier keeps its price (spec 2.2).</param>
/// <param name="Relief">The relief committed before <paramref name="From"/>, in [0, 1].</param>
public readonly record struct DirectorReliefStep(long From,double Relief);

public sealed record DirectorEvent(string Id,DirectorKind Kind,DirectorCell Cell,ulong System,float X,float Y,float Z,long Onset,int DurationHours,double Severity,DirectorTier Tier,DirectorShape Shape,ulong Seed,char Origin='b')
{
    /// <summary>Hours before onset the rumour appears (0: none).</summary>
    public int RumourLeadHours{get;init;}
    /// <summary>A false rumour: the event never comes; only its rumour is served.</summary>
    public bool IsFalse{get;init;}
    /// <summary>The player relief of this event, oldest step first (empty: none). Read through <see cref="ReliefAt"/>, never as one current value, so a commit cannot move a price inside a running window.</summary>
    public IReadOnlyList<DirectorReliefStep> ReliefSteps{get;init;}=[];
    /// <summary>A second spike from this moment (unix; 0: none). Set by the aftershock twist, always in the future, so it cannot move a price inside a running window.</summary>
    public long Aftershock{get;init;}
    /// <summary>The station a market-scope event is aimed at (0: the hashed pick of <see cref="DirectorShocks.Target"/>). Set by a developer spawn; the stored layer of phase 4 keeps it as "mk".</summary>
    public ulong TargetMarket{get;init;}
    /// <summary>An early end (unix; 0: the event runs its shape). Stored for developer ends now and for player relief in phase 4.</summary>
    public long EarlyEnd{get;init;}
    public long End=>EarlyEnd>0?Math.Min(EarlyEnd,NaturalEnd):NaturalEnd;
    private long NaturalEnd=>Onset+(long)Math.Ceiling(EndHours*3600);
    /// <summary>The hours from onset at which the event ends (2.2: when f falls under 0.05, or at its duration; a step adds its 2-hour release).</summary>
    public double EndHours
    {
        get
        {
            var duration=(double)DurationHours;
            var natural=Shape switch
            {
                DirectorShape.Spike=>Math.Min(duration,Kind.HalfLifeHours*FadeHalfLives),
                DirectorShape.Double=>Math.Min(duration,SecondSpikeHour+Kind.HalfLifeHours*FadeHalfLives),
                DirectorShape.Step=>duration+ReleaseHours,
                _=>duration,
            };
            return Aftershock<=0?natural:Math.Max(natural,Math.Min(AftershockHour+Kind.HalfLifeHours*FadeHalfLives,DirectorKindTable.MaxDurationHours));
        }
    }
    private double AftershockHour=>(Aftershock-Onset)/3600.0;
    private const double FadeHalfLives=4.3219280948873626,ReleaseHours=2,SecondSpikeLow=0.3,SecondSpikeSpan=0.4,SecondSpikeMinimum=0.5;
    private double SecondSpikeHour=>DurationHours*(SecondSpikeLow+SecondSpikeSpan*LiveStateSchedule.Unit(Seed,1,0xD1_0B1EUL));
    private double SecondSpikeSize=>SecondSpikeMinimum+(1-SecondSpikeMinimum)*LiveStateSchedule.Unit(Seed,2,0xD1_0B1EUL);
    /// <summary>The shape f in [0, 1] at <paramref name="tau"/> hours after onset (2.2).</summary>
    public double Curve(double tau)
    {
        if(tau<0||tau>=EndHours)return 0;
        var value=BaseCurve(tau);
        return Aftershock>0&&tau>=AftershockHour?Math.Max(value,SecondSpikeSize*Math.Pow(2,-(tau-AftershockHour)/Kind.HalfLifeHours)):value;
    }
    private double BaseCurve(double tau)
    {
        var duration=(double)DurationHours;
        switch(Shape)
        {
            case DirectorShape.Spike:return Math.Pow(2,-tau/Kind.HalfLifeHours);
            case DirectorShape.Double:
            {
                var value=Math.Pow(2,-tau/Kind.HalfLifeHours);
                if(tau>=SecondSpikeHour)value+=SecondSpikeSize*Math.Pow(2,-(tau-SecondSpikeHour)/Kind.HalfLifeHours);
                return Math.Min(1,value);
            }
            case DirectorShape.Step:return tau<duration?1:Math.Max(0,(duration+ReleaseHours-tau)/ReleaseHours);
            default:
            {
                var ramp=Math.Min(Kind.RampHours,duration/3);
                if(tau<ramp)return tau/ramp;
                return tau<duration-ramp?1:Math.Max(0,(duration-tau)/ramp);
            }
        }
    }
    /// <summary>F(t) = s · f(τ) · (1 − relief); 0 outside the event (2.2). The caller passes the market's window start, so a price never changes inside a window.</summary>
    public double Force(long unix)=>unix<Onset||unix>=End?0:Severity*Curve((unix-Onset)/3600.0)*(1-ReliefAt(unix));
    /// <summary>The relief committed before <paramref name="unix"/> (2.2): a window start reads what was committed before it, so a later commit never reaches a window already running.</summary>
    public double ReliefAt(long unix)
    {
        var relief=0.0;
        foreach(var step in ReliefSteps)
        {
            if(step.From>unix)break;
            relief=step.Relief;
        }
        return Math.Clamp(relief,0,1);
    }
    /// <summary>True while the event runs at <paramref name="unix"/> (from its onset to its end).</summary>
    public bool Running(long unix)=>!IsFalse&&unix>=Onset&&unix<End;
}

/// <summary>
/// The background layer (spec 3.2): a pure, deterministic function of (seed, cell, hour, pack). It stores nothing, covers every populated cell of the galaxy and uses its own seed stream
/// (salt <c>edo-director/1</c>; S1), so knowing the state schedule tells nothing about it. Timing is irregular: per hour a hashed hazard modulated by a hidden "mood" per cell (S2).
/// Severity is a truncated Pareto (S3): most events are small, about 1% are a crisis. The suppression rules read raw candidates only, never whether an earlier one was accepted,
/// so a lazy read equals a stepwise one. Reads are bucketed and cached; every read gives the same answer, cached or not.
/// </summary>
public sealed class DirectorBackground
{
    private const string Salt="edo-director/1";
    private const int BucketHours=256,MaxCachedBuckets=1<<14,SuperPeriodDays=40;
    private static readonly ulong BgSalt=Fnv("bg"),SevSalt=Fnv("sev"),AnchorSalt=Fnv("anchor"),KindSalt=Fnv("kind"),SystemSalt=Fnv("system"),ShapeSalt=Fnv("shape"),DurationSalt=Fnv("duration"),
        RumourSalt=Fnv("rumour"),FalseSalt=Fnv("false"),LeadSalt=Fnv("lead"),MoodPhaseSalt=Fnv("mood.phase"),MoodLengthSalt=Fnv("mood.length"),MoodValueSalt=Fnv("mood.value"),MoodAngleSalt=Fnv("mood.angle");
    private readonly DirectorGalaxy galaxy;
    public DirectorOptions Options{get;}
    public DirectorKindTable Table{get;}
    private readonly ulong key;
    private readonly Lock gate=new();
    private readonly Dictionary<(long Cell,long Bucket),Bucket> buckets=new();

    private sealed record Raw(long Hour,int FirstKind,int Cost,DirectorEvent Event);
    private sealed class Bucket(Raw[] raws){public readonly Raw[] Raws=raws;public DirectorEvent[]? Accepted;}

    public DirectorBackground(DirectorGalaxy galaxy,DirectorOptions? options=null,DirectorKindTable? table=null)
    {
        this.galaxy=galaxy;Options=options??DirectorOptions.Default;Options.Validate();Table=table??DirectorKindTable.Bundled;
        key=Mix(Options.Seed^Fnv(Salt));
    }
    public DirectorGalaxy Galaxy=>galaxy;

    private static ulong Fnv(string text)
    {
        var h=14695981039346656037UL;
        foreach(var c in text){h^=c;h*=1099511628211UL;}
        return h;
    }
    private static ulong Mix(ulong z)
    {
        z+=0x9E37_79B9_7F4A_7C15UL;
        z=(z^(z>>30))*0xBF58_476D_1CE4_E5B9UL;z=(z^(z>>27))*0x94D0_49BB_1331_11EBUL;
        return z^(z>>31);
    }
    private ulong CellKey(DirectorCell cell)=>key^Mix((ulong)cell.Key);
    private static double Unit(ulong cellKey,long hour,ulong salt)=>LiveStateSchedule.Unit(cellKey,hour,salt);

    // ------------------------------------------------------------------ mood (S2)

    /// <summary>
    /// The mood multiplier of a cell at an hour: a log-normal of mean 1 per hashed period of 2-10 days. Time is cut into fixed 40-day super-periods (their phase hashed per cell); inside
    /// one, hashed cuts make the periods, so any hour is read without walking from an origin. A period shorter than the minimum at the end of a super-period joins the one before.
    /// </summary>
    internal double Mood(DirectorCell cell,long hour){var k=CellKey(cell);return Period(k,hour).Mood;}
    /// <summary>The key of the near-commander draws of a cell (spec 3.3): a function of the director seed and the cell, on a stream of its own, so they say nothing about the background draws.</summary>
    internal ulong FocusKey(DirectorCell cell)=>CellKey(cell)^Fnv("focus");
    private (long End,double Mood) Period(ulong cellKey,long hour)
    {
        var length=SuperPeriodDays*24L;
        var phase=(long)(Unit(cellKey,0,MoodPhaseSalt)*length);
        var (quotient,remainder)=Math.DivRem(hour-phase,length);
        if(remainder<0){quotient--;remainder+=length;}
        long start=0;
        for(var cut=0;;cut++)
        {
            var span=(Options.MoodPeriodDaysMin+(int)(Unit(cellKey,quotient*64+cut,MoodLengthSalt)*(Options.MoodPeriodDaysMax-Options.MoodPeriodDaysMin+1)))*24L;
            var end=start+span;
            if(length-end<Options.MoodPeriodDaysMin*24L)end=length;
            if(remainder<end)
            {
                var z=Math.Sqrt(-2*Math.Log(Math.Max(1e-12,1-Unit(cellKey,quotient*64+cut,MoodValueSalt))))*Math.Cos(2*Math.PI*Unit(cellKey,quotient*64+cut,MoodAngleSalt));
                return (phase+quotient*length+end,Math.Exp(Options.MoodSigma*z-Options.MoodSigma*Options.MoodSigma/2));
            }
            start=end;
        }
    }

    // ------------------------------------------------------------------ raw candidates (one per bucket, cached)

    private static long FloorDiv(long value,long divisor){var (q,r)=Math.DivRem(value,divisor);return r<0?q-1:q;}
    private Bucket GetBucket(DirectorCell cell,long bucket)
    {
        lock(gate)
        {
            if(buckets.TryGetValue((cell.Key,bucket),out var known))return known;
            var built=new Bucket(BuildRaws(cell,bucket));
            if(buckets.Count>=MaxCachedBuckets)buckets.Clear();
            buckets[(cell.Key,bucket)]=built;
            return built;
        }
    }
    private Raw[] BuildRaws(DirectorCell cell,long bucket)
    {
        var members=galaxy.Members(cell);
        if(members.Length==0)return [];
        var cellKey=CellKey(cell);
        var raws=new List<Raw>();
        long moodEnd=long.MinValue;double mood=1;
        var start=bucket*BucketHours;
        for(var hour=start;hour<start+BucketHours;hour++)
        {
            if(hour>=moodEnd)(moodEnd,mood)=Period(cellKey,hour);
            if(Unit(cellKey,hour,BgSalt)>=Options.BaseRatePerDay*mood/24)continue;
            if(BuildRaw(cell,cellKey,hour,members) is {} raw)raws.Add(raw);
        }
        return raws.ToArray();
    }
    /// <summary>True when a raw candidate exists at the hour (the back-scan of the repetition rule; the same draw as <see cref="BuildRaws"/>).</summary>
    private bool RawAt(ulong cellKey,long hour)=>Unit(cellKey,hour,BgSalt)<Options.BaseRatePerDay*Period(cellKey,hour).Mood/24;

    internal DirectorTier TierOf(double severity)=>severity>=Options.CrisisCut?DirectorTier.Crisis:severity>=Options.MajorCut?DirectorTier.Major:severity>=Options.NotableCut?DirectorTier.Notable:DirectorTier.Minor;

    /// <summary>The kind picks of a candidate: the two weighted picks over the kinds whose preconditions hold for a hashed member system (-1: none).</summary>
    internal (int First,int Second) Picks(ulong cellKey,long hour,DirectorTier tier,ReadOnlySpan<DirectorSystem> members)
    {
        var anchor=members[(int)(Unit(cellKey,hour,AnchorSalt)*members.Length)];
        var weights=new double[Table.Kinds.Count];double total=0;
        for(var i=0;i<weights.Length;i++)
        {
            if(!Eligible(Table.Kinds[i],anchor,tier))continue;
            var kind=Table.Kinds[i];
            weights[i]=kind.Weight*(kind.Pre.Economies.Count==0?1:kind.Pre.Economies.Any(economy=>anchor.PrimaryEconomy.Equals(economy,StringComparison.OrdinalIgnoreCase))?2:1);
            total+=weights[i];
        }
        if(total<=0)return (-1,-1);
        var first=Weighted(weights,Unit(cellKey,hour,KindSalt)*total);
        total-=weights[first];
        if(total<=0)return (first,-1);
        var saved=weights[first];weights[first]=0;
        var second=Weighted(weights,Unit(cellKey,hour,KindSalt+1)*total);
        weights[first]=saved;
        return (first,second);
    }
    private static int Weighted(double[] weights,double draw)
    {
        var last=-1;
        for(var i=0;i<weights.Length;i++)
        {
            if(weights[i]<=0)continue;
            last=i;
            if(draw<weights[i])return i;
            draw-=weights[i];
        }
        return last;
    }
    internal static bool Eligible(DirectorKind kind,in DirectorSystem system,DirectorTier tier)
    {
        var pre=kind.Pre;
        if(tier<pre.MinTier||system.Population<pre.Population)return false;
        if(pre.Security.Count>0&&!pre.Security.Contains(system.Security,StringComparer.OrdinalIgnoreCase))return false;
        foreach(var economy in pre.AbsentEconomies)if(system.HasEconomy(economy))return false;
        if(pre.Economies.Count==0)return true;
        foreach(var economy in pre.Economies)if(system.HasEconomy(economy))return true;
        return false;
    }
    private Raw? BuildRaw(DirectorCell cell,ulong cellKey,long hour,ReadOnlySpan<DirectorSystem> members)
    {
        var severity=Math.Min(1,Options.SeverityFloor*Math.Pow(1-Unit(cellKey,hour,SevSalt),-1/Options.TailAlpha));
        var tier=TierOf(severity);
        var (first,second)=Picks(cellKey,hour,tier,members);
        if(first<0)return null;
        // Repetition: when the previous raw candidate of this cell has the same first pick, this one uses its second pick. Reads the raw draw only.
        var chosen=first;
        if(second>=0&&PreviousFirstPick(cell,cellKey,hour)==first)chosen=second;
        var kind=Table.Kinds[chosen];
        // The system: a √population weighted pick among the members that satisfy the kind.
        if(PickSystem(kind,tier,members,Unit(cellKey,hour,SystemSalt)) is not {} picked)return null;
        var shape=PickShape(kind,Unit(cellKey,hour,ShapeSalt));
        var hours=DurationOf(kind,Unit(cellKey,hour,DurationSalt));
        var seed=Mix(cellKey^Mix((ulong)hour)^0xD1EC_7042UL);
        var rumoured=kind.RumourChance>0&&Unit(cellKey,hour,RumourSalt)<kind.RumourChance;
        var @event=new DirectorEvent("dir:"+seed.ToString("x16",CultureInfo.InvariantCulture),kind,cell,picked.Address,picked.X,picked.Y,picked.Z,(hour+1)*3600,hours,severity,tier,shape,seed)
        {
            RumourLeadHours=rumoured?Options.RumourLeadHoursMin+(int)(Unit(cellKey,hour,LeadSalt)*(Options.RumourLeadHoursMax-Options.RumourLeadHoursMin+1)):0,
            IsFalse=rumoured&&Unit(cellKey,hour,FalseSalt)<Options.FalseRumourShare,
        };
        return new(hour,first,Options.TierCost[(int)tier],@event);
    }
    /// <summary>The hours an event of this kind runs, for a uniform draw in [0, 1).</summary>
    internal static int DurationOf(DirectorKind kind,double draw)=>kind.DurationDaysMin*24+(int)(draw*((kind.DurationDaysMax-kind.DurationDaysMin)*24+1));
    /// <summary>A √population weighted pick among <paramref name="members"/> that satisfy the kind (null: none does), for a uniform draw in [0, 1).</summary>
    internal static DirectorSystem? PickSystem(DirectorKind kind,DirectorTier tier,ReadOnlySpan<DirectorSystem> members,double unit)
    {
        double total=0;
        foreach(ref readonly var member in members)if(Eligible(kind,member,tier))total+=Math.Sqrt(member.Population);
        if(total<=0)return null;
        var draw=unit*total;
        DirectorSystem picked=default;
        foreach(ref readonly var member in members)
        {
            if(!Eligible(kind,member,tier))continue;
            picked=member;
            var weight=Math.Sqrt(member.Population);
            if(draw<weight)break;
            draw-=weight;
        }
        return picked;
    }
    internal static DirectorShape PickShape(DirectorKind kind,double draw)
    {
        var total=kind.Shapes.Values.Sum();draw*=total;
        var shapes=kind.Shapes.OrderBy(pair=>pair.Key).ToArray();
        foreach(var (shape,weight) in shapes)
        {
            if(draw<weight)return shape;
            draw-=weight;
        }
        return shapes[^1].Key;
    }
    private int PreviousFirstPick(DirectorCell cell,ulong cellKey,long hour)
    {
        var members=galaxy.Members(cell);
        for(var probe=hour-1;probe>=hour-DirectorKindTable.MaxDurationHours;probe--)
        {
            if(!RawAt(cellKey,probe))continue;
            var severity=Math.Min(1,Options.SeverityFloor*Math.Pow(1-Unit(cellKey,probe,SevSalt),-1/Options.TailAlpha));
            var first=Picks(cellKey,probe,TierOf(severity),members).First;
            if(first>=0)return first;
        }
        return -1;
    }

    // ------------------------------------------------------------------ the suppression rules (raw candidates only)

    private DirectorEvent[] Accepted(DirectorCell cell,long bucket)
    {
        var current=GetBucket(cell,bucket);
        if(current.Accepted is {} done)return done;
        var earlier=new List<Raw>();
        for(var b=bucket-2;b<bucket;b++)earlier.AddRange(GetBucket(cell,b).Raws);
        earlier.AddRange(current.Raws);
        var accepted=new List<DirectorEvent>();
        var firstOfBucket=earlier.Count-current.Raws.Length;
        for(var index=firstOfBucket;index<earlier.Count;index++)
            if(Passes(earlier,index))accepted.Add(earlier[index].Event);
        lock(gate)return current.Accepted=accepted.ToArray();
    }
    private bool Passes(List<Raw> raws,int index)
    {
        var candidate=raws[index];
        var cooldown=Options.SystemCooldownDays*24;var sameKind=Options.SameKindCooldownDays*24;int running=0;long spent=0;
        for(var i=index-1;i>=0;i--)
        {
            var other=raws[i];
            var age=candidate.Hour-other.Hour;
            if(age>DirectorKindTable.MaxDurationHours)break;
            if(other.Event.System==candidate.Event.System&&(age<=cooldown||age<=sameKind&&other.Event.Kind==candidate.Event.Kind))return false;
            if(candidate.Event.Onset>=other.Event.Onset&&candidate.Event.Onset<other.Event.End&&++running>=Options.MaxBackgroundPerCell)return false;
            if(age<24)spent+=other.Cost;
        }
        return spent<Options.CellBudgetPerDay;
    }

    // ------------------------------------------------------------------ queries

    /// <summary>The accepted candidates (real events and false rumours) whose raw hour is in [fromHour, toHour), in time order.</summary>
    public IReadOnlyList<DirectorEvent> Candidates(DirectorCell cell,long fromHour,long toHour)
    {
        var list=new List<DirectorEvent>();
        for(var bucket=FloorDiv(fromHour,BucketHours);bucket<=FloorDiv(toHour-1,BucketHours);bucket++)
            foreach(var item in Accepted(cell,bucket))
            {
                var hour=item.Onset/3600-1;
                if(hour>=fromHour&&hour<toHour)list.Add(item);
            }
        return list;
    }
    /// <summary>The real events (no false rumours) whose raw hour is in [fromHour, toHour).</summary>
    public IReadOnlyList<DirectorEvent> Between(DirectorCell cell,long fromHour,long toHour)=>Candidates(cell,fromHour,toHour).Where(item=>!item.IsFalse).ToArray();
    /// <summary>The events of the cell running at <paramref name="unix"/> (onset passed, end not reached).</summary>
    public IReadOnlyList<DirectorEvent> Running(DirectorCell cell,long unix)
    {
        var hour=FloorDiv(unix,3600);
        return Candidates(cell,hour-DirectorKindTable.MaxDurationHours-1,hour+1).Where(item=>item.Running(unix)).ToArray();
    }
    /// <summary>Raw candidates in [fromHour, toHour), before the suppression rules (the simulator's raw rate).</summary>
    public int RawCount(DirectorCell cell,long fromHour,long toHour)
    {
        var count=0;
        for(var bucket=FloorDiv(fromHour,BucketHours);bucket<=FloorDiv(toHour-1,BucketHours);bucket++)
            foreach(var raw in GetBucket(cell,bucket).Raws)if(raw.Hour>=fromHour&&raw.Hour<toHour)count++;
        return count;
    }
    /// <summary>Drops the bucket cache (a simulator walking the whole galaxy keeps its memory bounded).</summary>
    public void ClearCache(){lock(gate)buckets.Clear();}
    /// <summary>The severity draw of a uniform u in [0, 1), for tests of the tail.</summary>
    internal double SeverityOf(double u)=>Math.Min(1,Options.SeverityFloor*Math.Pow(1-u,-1/Options.TailAlpha));
}
