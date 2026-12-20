using System.Globalization;
using System.Text;

namespace DangerouslyOffline.Core.Economy;

/// <summary>What a headless run measured (spec section 10). Rates are per game day.</summary>
public sealed record DirectorSimulation(int Days,int Cells,int Systems,long Raw,long Accepted,long FalseRumours,IReadOnlyDictionary<string,long> ByKind,IReadOnlyList<long> ByTier,IReadOnlyDictionary<string,long> ByRegion,
    double NearRate,double NotableNearRate,double CrisisNearRate,int Samples,double GapCv,double SuddenShare,double TailOverThird,double TailOverSixTenths,double TailAtOne,long ExampleRepeats)
{
    /// <summary>A plain-text summary with the owner's targets next to the measured values (no system names: nothing private is printed).</summary>
    public string Summary()
    {
        var text=new StringBuilder();
        string N(double value)=>value.ToString("0.###",CultureInfo.InvariantCulture);
        void Line(string name,string value)=>text.Append(name.PadRight(34)).Append(value).Append('\n');
        text.Append("Event director: headless simulation, ").Append(Days).Append(" game days, ").Append(Cells).Append(" cells, ").Append(Systems).Append(" systems\n\n");
        Line("raw candidates",Raw+" ("+N(Raw/Math.Max(1.0,(double)Cells)/Math.Max(1,Days))+" per cell per day)");
        Line("accepted events",Accepted+" ("+N(Accepted/Math.Max(1.0,(double)Cells)/Math.Max(1,Days))+" per cell per day, "+N(100.0*Accepted/Math.Max(1,Raw))+"% of raw)");
        Line("false rumours",FalseRumours.ToString(CultureInfo.InvariantCulture));
        text.Append("\nRates around a commander in the bubble (").Append(Samples).Append(" sample points, within 50 ly):\n");
        Line("  background events / day",N(NearRate)+"      target 3 to 4");
        Line("  notable or bigger, every (days)",(NotableNearRate>0?N(1/NotableNearRate):"never")+"      target about 3");
        Line("  crisis, every (days)",(CrisisNearRate>0?N(1/CrisisNearRate):"never")+"      target about 21");
        text.Append("\nSurprise:\n");
        Line("  inter-arrival CV per cell",N(GapCv)+"      target > 1");
        Line("  sudden onsets (spike, step)",N(100*SuddenShare)+"%      target >= 60%");
        Line("  P(severity > 0.3)",N(100*TailOverThird)+"%      spec 9.3%");
        Line("  P(severity > 0.6)",N(100*TailOverSixTenths)+"%      spec 2.7%");
        Line("  P(severity = 1)",N(100*TailAtOne)+"%      spec 1%");
        Line("  same kind and system in 7 days",ExampleRepeats+"      target 0");
        text.Append("\nBy tier: ");
        for(var tier=0;tier<ByTier.Count;tier++)text.Append(((DirectorTier)tier).ToString().ToLowerInvariant()).Append(' ').Append(ByTier[tier]).Append(tier<ByTier.Count-1?"  ":"\n");
        text.Append("By region: ").Append(string.Join("  ",ByRegion.OrderByDescending(pair=>pair.Value).Select(pair=>pair.Key+" "+pair.Value))).Append('\n');
        text.Append("\nBy kind:\n");
        foreach(var (kind,count) in ByKind.OrderByDescending(pair=>pair.Value).ThenBy(pair=>pair.Key,StringComparer.Ordinal))Line("  "+kind,count.ToString(CultureInfo.InvariantCulture));
        return text.ToString();
    }
}

/// <summary>
/// The headless simulator skeleton (spec section 10): walks a cell at a time through N game days over the pure background layer. The realised layer, synthetic commanders and
/// the economy metrics join in later phases. Memory stays bounded: per run the only retained events are those of the cells around the sample points.
/// </summary>
public static class DirectorSimulator
{
    private const double BubbleLy=500,NearLy=50;
    /// <summary>The inter-arrival CV is measured over cells with at least this many populated systems: in a nearly empty cell the system cooldown alone sets the spacing.</summary>
    private const int CvMinimumMembers=20;
    private static readonly (string Name,double X,double Y,double Z,double Ly)[] Regions=[("bubble",0,0,0,BubbleLy),("colonia",-9530.5,-910.3,19808.1,500)];
    private static string Region(float x,float y,float z)
    {
        foreach(var region in Regions)
        {
            double dx=x-region.X,dy=y-region.Y,dz=z-region.Z;
            if(dx*dx+dy*dy+dz*dz<=region.Ly*region.Ly)return region.Name;
        }
        return "other";
    }
    /// <param name="startHour">The first simulated game hour (hours since the Unix epoch).</param>
    /// <param name="samples">Bubble systems sampled as commanders for the within-50-ly rates (spread evenly over the bubble's populated systems).</param>
    /// <param name="sampleRadiusLy">Sample points are bubble systems within this radius of Sol.</param>
    public static DirectorSimulation Run(DirectorBackground background,long startHour,int days,int samples=400,double sampleRadiusLy=BubbleLy)
    {
        ArgumentNullException.ThrowIfNull(background);ArgumentOutOfRangeException.ThrowIfLessThan(days,1);
        var galaxy=background.Galaxy;var cells=galaxy.Cells.ToArray();var hours=days*24L;var endHour=startHour+hours;
        // The sample points: every n-th system of the bubble (address order inside the cell order, so the run is deterministic).
        var bubble=new List<DirectorSystem>();
        foreach(var cell in cells)foreach(ref readonly var member in galaxy.Members(cell))if(member.X*member.X+member.Y*member.Y+member.Z*member.Z<=sampleRadiusLy*sampleRadiusLy)bubble.Add(member);
        var step=Math.Max(1,bubble.Count/Math.Max(1,samples));
        var points=new List<DirectorSystem>();
        for(var i=0;i<bubble.Count&&points.Count<samples;i+=step)points.Add(bubble[i]);
        var near=new HashSet<long>();
        foreach(var point in points)foreach(var cell in galaxy.CellsNear(point.X,point.Y,point.Z,NearLy))near.Add(cell.Key);
        var kept=new Dictionary<long,List<DirectorEvent>>();
        long raw=0,accepted=0,falseRumours=0,sudden=0,overThird=0,overSix=0,atOne=0,repeats=0;
        var byKind=new Dictionary<string,long>(StringComparer.Ordinal);var byTier=new long[4];var byRegion=new Dictionary<string,long>(StringComparer.Ordinal);
        double cvSum=0;var cvCells=0;
        foreach(var cell in cells)
        {
            raw+=background.RawCount(cell,startHour,endHour);
            var candidates=background.Candidates(cell,startHour,endHour);
            var real=candidates.Where(item=>!item.IsFalse).ToArray();
            falseRumours+=candidates.Count-real.Length;accepted+=real.Length;
            foreach(var item in real)
            {
                byKind[item.Kind.Id]=byKind.GetValueOrDefault(item.Kind.Id)+1;byTier[(int)item.Tier]++;
                var region=Region(item.X,item.Y,item.Z);byRegion[region]=byRegion.GetValueOrDefault(region)+1;
                if(item.Shape!=DirectorShape.Ramp)sudden++;
                if(item.Severity>0.3)overThird++;
                if(item.Severity>0.6)overSix++;
                if(item.Severity>=1)atOne++;
            }
            var bySystem=new Dictionary<(ulong,string),long>();
            foreach(var item in real)
            {
                if(bySystem.TryGetValue((item.System,item.Kind.Id),out var last)&&item.Onset-last<7*86400)repeats++;
                bySystem[(item.System,item.Kind.Id)]=item.Onset;
            }
            if(real.Length>=10&&galaxy.Members(cell).Length>=CvMinimumMembers)
            {
                var gaps=new double[real.Length-1];
                for(var i=1;i<real.Length;i++)gaps[i-1]=real[i].Onset-real[i-1].Onset;
                var mean=gaps.Average();
                if(mean>0){cvSum+=Math.Sqrt(gaps.Sum(gap=>(gap-mean)*(gap-mean))/gaps.Length)/mean;cvCells++;}
            }
            if(near.Contains(cell.Key))kept[cell.Key]=[..real];
            background.ClearCache();
        }
        double all=0,notable=0,crisis=0;
        foreach(var point in points)
        {
            foreach(var cell in galaxy.CellsNear(point.X,point.Y,point.Z,NearLy))
            {
                if(!kept.TryGetValue(cell.Key,out var events))continue;
                foreach(var item in events)
                {
                    double dx=item.X-point.X,dy=item.Y-point.Y,dz=item.Z-point.Z;
                    if(dx*dx+dy*dy+dz*dz>NearLy*NearLy)continue;
                    all++;
                    if(item.Tier>=DirectorTier.Notable)notable++;
                    if(item.Tier==DirectorTier.Crisis)crisis++;
                }
            }
        }
        var sampleDays=Math.Max(1.0,points.Count*(double)days);
        var divisor=Math.Max(1.0,(double)accepted);
        return new(days,cells.Length,galaxy.Count,raw,accepted,falseRumours,byKind,byTier,byRegion,all/sampleDays,notable/sampleDays,crisis/sampleDays,points.Count,cvCells==0?0:cvSum/cvCells,
            sudden/divisor,overThird/divisor,overSix/divisor,atOne/divisor,repeats);
    }
}
