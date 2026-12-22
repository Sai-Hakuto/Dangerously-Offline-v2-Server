using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// One community goal (CG, the native "initiative") as this host models it: identity, place, window, tier table and the emulated
/// community. Serialized into <see cref="NativeCommunityGoalLedger.Generated"/>, so every member is a plain settable property.
/// <para>EVIDENCE (initiative/list, 27 official replies over one week, four goals): goalType/activityType pairs trade/tradelist,
/// mining/mining, combat/combatbond, exploration/carto; 5 or 6 tiers; topNContributors 10 with rewardLevels 25/50/75/100; one cash
/// entry per reward row (5).</para>
/// </summary>
public sealed class CommunityGoal
{
    public ulong Id{get;set;}
    public string GoalType{get;set;}="";
    public string ActivityType{get;set;}="";
    /// <summary>Optional plain icon name (EVIDENCE: "MissionIcons_Mining" on the mining goal only); "" omits the member.</summary>
    public string IconOverride{get;set;}="";
    public string Title{get;set;}="";
    public string Subtitle{get;set;}="";
    public string Body{get;set;}="";
    /// <summary>Bulletin text once the goal is complete (EVIDENCE: empty while active, filled after the end).</summary>
    public string Success{get;set;}="";
    public string Fail{get;set;}="";
    /// <summary>overrides/unittext, written as plain text (EVIDENCE: "" or a no-break space).</summary>
    public string UnitText{get;set;}="";
    public ulong SystemAddress{get;set;}
    public string SystemName{get;set;}="";
    public ulong MarketId{get;set;}
    public string MarketName{get;set;}="";
    public long StartUnix{get;set;}
    public long ExpiryUnix{get;set;}
    /// <summary>Counted commodities (native ids) of a trade or mining goal; with <see cref="Categories"/> also empty every commodity counts.</summary>
    public List<uint> Commodities{get;set;}=[];
    /// <summary>Counted native commodity categories ("Minerals", "Metals", ...), besides <see cref="Commodities"/>.</summary>
    public List<string> Categories{get;set;}=[];
    public int TopNContributors{get;set;}=10;
    public List<int> RewardLevels{get;set;}=[25,50,75,100];
    public List<CommunityGoalTier> Tiers{get;set;}=[];
    public CommunityGoalFaction Faction{get;set;}=new();
    /// <summary>The emulated community at the end of the window (excluding this commander).</summary>
    public long FinalTotal{get;set;}
    public long FinalContributors{get;set;}
    /// <summary>Shape exponents of the fill curves (total = F·u^a, contributors = N·u^b over the weighted elapsed fraction u).</summary>
    public double TotalExponent{get;set;}=CommunityGoalModel.DefaultTotalExponent;
    public double ContributorExponent{get;set;}=CommunityGoalModel.DefaultContributorExponent;
    /// <summary>Pack, calendar generator, or a funded local director order.</summary>
    public string Source{get;set;}="pack";
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DirectorAction? Action{get;set;}
    /// <summary>The bulletin texts in another game language (pack <c>"texts": {"en": {...}, "ru": {...}}</c>), by code; null for none (generated
    /// goals). A pack captured in Russian carries its English wording here (EDO wording, not an official text). See <see cref="For"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,CommunityGoalTexts>? Texts{get;set;}

    internal bool Counts(uint commodity)
    {
        if(Commodities.Count==0&&Categories.Count==0)return true;
        if(Commodities.Contains(commodity))return true;
        return Categories.Count>0&&EconomyReference.BundledNative.TryGetValue(commodity,out var info)
            &&Categories.Any(value=>string.Equals(value.Trim(),info.Category.Trim(),StringComparison.OrdinalIgnoreCase));
    }
    /// <summary>Reward rows: [0 = top N commanders when topNContributors &gt; 0] + rewardLevels (STATIC parser FUN_143400c20: a 0 is pushed
    /// before the levels when topNContributors != 0; the reward UI FUN_142110a20 treats level 0 as the "Top N players" row and indexes cash
    /// in parallel).</summary>
    internal IReadOnlyList<int> Rows=>TopNContributors>0?[0,..RewardLevels]:RewardLevels;
    /// <summary>A deep copy (recurring pack goals are instantiated from one template).</summary>
    internal CommunityGoal Copy()
    {
        var copy=UnknownMembers.Carry(this,(CommunityGoal)MemberwiseClone());
        copy.Action=Action is null?null:Action with{};
        copy.Commodities=[..Commodities];copy.Categories=[..Categories];copy.RewardLevels=[..RewardLevels];
        copy.Tiers=Tiers.Select(tier=>UnknownMembers.Carry(tier,new CommunityGoalTier{Label=tier.Label,Target=tier.Target,Cash=[..tier.Cash],Bonus=tier.Bonus})).ToList();
        copy.Faction=UnknownMembers.Carry(Faction,new CommunityGoalFaction{Id=Faction.Id,Name=Faction.Name,HomeSystem=Faction.HomeSystem,Government=Faction.Government,Allegiance=Faction.Allegiance});
        return copy;
    }

    /// <summary>
    /// The goal as the game shows it in <paramref name="language"/> (NativeGameLanguage: ru or en): the texts of <see cref="Texts"/> for that
    /// language replace the primary ones (an empty member keeps the primary text). An English game never gets a Russian tier label: a label
    /// with Cyrillic and no English replacement becomes "Tier N" (owner 2026-11-13: English is the main language; the English font has no
    /// Cyrillic glyphs). Returns this goal itself when nothing changes.
    /// </summary>
    internal CommunityGoal For(string language)
    {
        var texts=Texts?.GetValueOrDefault(language);
        var english=language!="ru";
        if(texts is null&&!(english&&Tiers.Any(tier=>NativeNewsLanguage.Cyrillic(tier.Label))))return this;
        var copy=Copy();
        if(texts is not null)
        {
            static string Pick(string value,string primary)=>value.Length>0?value:primary;
            copy.Title=Pick(texts.Title,Title);copy.Subtitle=Pick(texts.Subtitle,Subtitle);copy.Body=Pick(texts.Body,Body);
            copy.Success=Pick(texts.Success,Success);copy.Fail=Pick(texts.Fail,Fail);copy.UnitText=Pick(texts.UnitText,UnitText);
        }
        for(var i=0;i<copy.Tiers.Count;i++)
        {
            var label=texts is not null&&i<texts.Tiers.Count&&texts.Tiers[i].Length>0?texts.Tiers[i]:copy.Tiers[i].Label;
            copy.Tiers[i].Label=english&&NativeNewsLanguage.Cyrillic(label)?"Tier "+(i+1).ToString(CultureInfo.InvariantCulture):label;
        }
        return copy;
    }

    private static bool XmlText(string? text){if(text is null)return false;try{XmlConvert.VerifyXmlChars(text);return true;}catch(XmlException){return false;}}
    /// <summary>Structural checks shared by pack goals and stored generated goals; throws <see cref="InvalidDataException"/>.</summary>
    internal void Validate()
    {
        static void Require(bool condition,string message){if(!condition)throw new InvalidDataException("Invalid community goal: "+message);}
        Require(Id is >0 and <=uint.MaxValue,"id");
        Require(CommunityGoalModel.Kinds.Contains((GoalType,ActivityType)),"goalType/activityType "+GoalType+"/"+ActivityType);
        Require(Title.Length is >0 and <=256&&Subtitle.Length<=1024&&Body.Length<=8192&&Success.Length<=4096&&Fail.Length<=4096&&UnitText.Length<=64&&IconOverride.Length<=64,"text bounds");
        // Every text is written into XML (plain or hex-encoded): characters XML cannot carry are refused here, not at serialisation.
        Require(new[]{GoalType,ActivityType,IconOverride,Title,Subtitle,Body,Success,Fail,UnitText,SystemName,MarketName,Faction.Name,Faction.Government,Faction.Allegiance}
            .Concat(Categories).Concat(Tiers.SelectMany(tier=>new[]{tier.Label,tier.Bonus})).All(XmlText),"text characters (XML 1.0 only)");
        Require(SystemAddress is >0 and <=FactionIdentity.SystemMask&&SystemName.Length is >0 and <=128,"system");
        Require(MarketId is >0 and <ulong.MaxValue&&MarketName.Length is >0 and <=128,"market");
        Require(StartUnix>0&&ExpiryUnix>StartUnix&&ExpiryUnix-StartUnix<=CommunityGoalModel.MaximumDurationSeconds,"window");
        Require(Commodities.Count<=64&&Categories.Count<=16&&Categories.All(value=>value.Length is >0 and <=64),"commodity filter");
        Require(TopNContributors is >=0 and <=1000&&RewardLevels.Count is >0 and <=8&&RewardLevels.All(value=>value is >0 and <=100)
            &&RewardLevels.Zip(RewardLevels.Skip(1)).All(pair=>pair.First<pair.Second)&&RewardLevels[^1]==100,"reward levels (ascending, ending at 100)");
        Require(Tiers.Count is >0 and <=10,"tier count");
        var rows=Rows.Count;
        for(var i=0;i<Tiers.Count;i++)
        {
            var tier=Tiers[i];
            Require(tier.Label.Length is >0 and <=64&&tier.Bonus.Length<=256,"tier label");
            Require(tier.Target>0&&(i==0||tier.Target>Tiers[i-1].Target),"tier targets (positive, ascending)");
            Require(tier.Cash.Count==rows&&tier.Cash.All(value=>value is >=0 and <=CommunityGoalModel.MaximumCash),"tier cash (one per reward row)");
        }
        Require(Faction.Id>0&&Faction.Name.Length is >0 and <=128&&Faction.Government.Length<=32&&Faction.Allegiance.Length<=32,"targetFaction");
        // The community alone never completes a goal early (only this commander's contribution can push it to the top tier).
        if(Source=="director")
            Require(FinalTotal==0&&FinalContributors==0&&GoalType=="trade"&&Commodities.Count==1&&Categories.Count==0,"solo order");
        else
        {
            Require(FinalTotal>=1&&FinalTotal<Tiers[^1].Target,"finalTotal (positive, below the top tier)");
            Require(FinalContributors is >=1 and <=10_000_000,"finalContributors");
        }
        Require(TotalExponent is >=0.2 and <=5&&ContributorExponent is >=0.2 and <=5,"curve exponents");
    }
}
/// <summary>A community goal's bulletin texts in one other language (<see cref="CommunityGoal.Texts"/>); an empty member keeps the primary text,
/// <see cref="Tiers"/> are the tier labels in tier order.</summary>
public sealed class CommunityGoalTexts
{
    public string Title{get;set;}="";
    public string Subtitle{get;set;}="";
    public string Body{get;set;}="";
    public string Success{get;set;}="";
    public string Fail{get;set;}="";
    public string UnitText{get;set;}="";
    public List<string> Tiers{get;set;}=[];
}
public sealed class CommunityGoalTier
{
    public string Label{get;set;}="";
    public long Target{get;set;}
    /// <summary>Credits per reward row (<see cref="CommunityGoal.Rows"/>), same order.</summary>
    public List<long> Cash{get;set;}=[];
    public string Bonus{get;set;}="";
}
/// <summary>The goal's target faction; government/allegiance are names or codes ("Corporate", "Federation").</summary>
public sealed class CommunityGoalFaction
{
    public ulong Id{get;set;}
    public string Name{get;set;}="";
    public ulong HomeSystem{get;set;}
    public string Government{get;set;}="";
    public string Allegiance{get;set;}="";
}

/// <summary>The emulated state of one goal at one instant, with this commander's contribution on top.</summary>
internal sealed record CommunityGoalState(long CommunityTotal,long CommunityContributors,long Total,long Contributors,bool Complete,int TierReached,
    long Contribution,int Percentile,long Rank,bool TopN,int RewardRow,long Reward);

/// <summary>
/// The fill model (POLICY, calibrated on EVIDENCE). Official progress of one mining goal (7-day window), sampled over
/// 284 commander/list replies: currentQty/final = 0.430, 0.567, 0.736, 0.896 at elapsed fractions 0.468, 0.610, 0.778, 0.909, which
/// u^1.1 fits within 0.025; numContributors/final = 0.594, 0.721, 0.845, 0.934 at the same points, fitted by u^0.68 (the contributor
/// count is front-loaded, the total nearly linear). Hourly rates were higher in the UTC evening (34..42k/h at 19..24 UTC against
/// 23..27k/h at 16..18 UTC, mean 23.7k/h), hence the diurnal weight peaking at 21 UTC. Seeded per goal:
/// <list type="bullet">
/// <item>u(t) = W(t)/W(end), W = Σ hourly weights w_h = (1 + A·cos(2π(hourOfDay−21)/24))·(1 + J·r_h), r_h ∈ [−1,1) from SHA-256(seed, h);
/// A = <see cref="DiurnalAmplitude"/>, J = <see cref="HourlyJitter"/>; w_h &gt; 0, so both curves are monotone.</item>
/// <item>community total = round(F·u^a), contributors = round(N·u^b); both frozen at the end (or at an early completion).</item>
/// <item>the commander's contribution is added on top (and one contributor once it is positive); tiers are the targets the sum reached;
/// the goal completes at expiry or when the sum reaches the top tier (SOURCED: a CG ends at the top tier or at expiry).</item>
/// <item>standing: the other contributors' amounts are log-normal with mean (community total / contributors) and σ =
/// <see cref="ContributionSigma"/>; rank = 1 + ⌊N·P(X &gt; x)⌋, percentile = ⌈100·rank/(N+1)⌉ (1..100), 100 without a contribution
/// (EVIDENCE: commanderPercentile 100 for a non-contributor). A commander within topNContributors reports percentile 0 (INFERENCE: the
/// client's row for level 0 is "Top N players").</item>
/// <item>reward = tiers[tierReached−1].cash[row]: row 0 for the top N, else the first reward level ≥ percentile (INFERENCE from the
/// parallel levels/cash vectors; SOURCED: credits = f(tier reached, percentile band)).</item>
/// </list>
/// </summary>
internal static class CommunityGoalModel
{
    internal const double DefaultTotalExponent=1.1,DefaultContributorExponent=0.68,DiurnalAmplitude=0.4,HourlyJitter=0.25,ContributionSigma=1.6;
    internal const long MaximumDurationSeconds=60L*86400,MaximumCash=10_000_000_000,MaximumContribution=1_000_000_000_000_000;
    /// <summary>EVIDENCE: the four captured goalType/activityType pairs; POLICY (pack only, the client's handling is unverified): combat/bounty.</summary>
    internal static readonly (string Goal,string Activity)[] Kinds=
        [("trade","tradelist"),("mining","mining"),("combat","combatbond"),("exploration","carto"),("combat","bounty")];
    /// <summary>The generator only uses the captured pairs.</summary>
    internal static readonly (string Goal,string Activity)[] CapturedKinds=Kinds[..4];

    internal static CommunityGoalState Evaluate(CommunityGoal goal,long now,long contribution,long completedUnix=0)
    {
        var end=goal.ExpiryUnix;
        if(completedUnix>0&&completedUnix<end)end=completedUnix;
        var at=Math.Min(now,end);
        var u=goal.FinalTotal==0?0:Fraction(goal,at);
        var communityTotal=(long)Math.Round(goal.FinalTotal*Math.Pow(u,goal.TotalExponent));
        var communityContributors=(long)Math.Round(goal.FinalContributors*Math.Pow(u,goal.ContributorExponent));
        contribution=Math.Max(0,contribution);
        var total=checked(communityTotal+contribution);
        var contributors=communityContributors+(contribution>0?1:0);
        var tier=goal.Tiers.Count(value=>value.Target<=total);
        var complete=now>=goal.ExpiryUnix||(completedUnix>0&&now>=completedUnix)||tier==goal.Tiers.Count;
        var (rank,percentile)=Standing(communityTotal,communityContributors,contribution);
        var topN=contribution>0&&goal.TopNContributors>0&&rank<=goal.TopNContributors;
        if(topN)percentile=0;
        var rows=goal.Rows;var row=-1;
        if(contribution>0)row=topN?0:Enumerable.Range(0,rows.Count).FirstOrDefault(index=>rows[index]>0&&rows[index]>=percentile,rows.Count-1);
        var reward=tier>0&&row>=0?goal.Tiers[tier-1].Cash[row]:0;
        return new(communityTotal,communityContributors,total,contributors,complete,tier,contribution,percentile,contribution>0?rank:0,topN,row,reward);
    }

    /// <summary>The weighted elapsed fraction u ∈ [0, 1] at <paramref name="at"/> (0 before the start, 1 at and after the expiry).</summary>
    internal static double Fraction(CommunityGoal goal,long at)
    {
        if(at<=goal.StartUnix)return 0;
        if(at>=goal.ExpiryUnix)return 1;
        var seed=Seed(goal.Id,"curve");
        double Weight(long hour)
        {
            var start=goal.StartUnix+hour*3600;
            var hourOfDay=(start%86400+86400)%86400/3600.0;
            var diurnal=1+DiurnalAmplitude*Math.Cos(2*Math.PI*(hourOfDay-21)/24);
            return diurnal*(1+HourlyJitter*(Unit(seed,(ulong)hour)*2-1));
        }
        double Cumulative(long time)
        {
            var elapsed=time-goal.StartUnix;var hours=elapsed/3600;double sum=0;
            for(long h=0;h<hours;h++)sum+=Weight(h);
            var rest=elapsed-hours*3600;
            if(rest>0)sum+=Weight(hours)*rest/3600.0;
            return sum;
        }
        return Math.Clamp(Cumulative(at)/Cumulative(goal.ExpiryUnix),0,1);
    }

    /// <summary>
    /// The first instant at or after <paramref name="from"/> (and not after the expiry) when the community total plus <paramref name="contribution"/>
    /// reaches the top tier, or 0 when it never does. The total is monotone in time, so this bisects to the second; a contribution made at
    /// <paramref name="from"/> completes the goal then or at this (possibly future) instant, independent of when anything is read.
    /// </summary>
    /// <summary>
    /// The first instant in [start, <paramref name="until"/>] at which the community total plus <paramref name="contribution"/> reaches tier
    /// <paramref name="tier"/> (1-based): the state time of a "tier reached" world event. <paramref name="until"/> when it is not reached by then.
    /// </summary>
    internal static long TierCrossing(CommunityGoal goal,int tier,long contribution,long until)
    {
        var start=goal.StartUnix;until=Math.Max(start,Math.Min(until,goal.ExpiryUnix));
        if(tier<1||tier>goal.Tiers.Count)return until;
        var target=goal.Tiers[tier-1].Target;contribution=Math.Max(0,contribution);
        bool Reached(long t)=>(long)Math.Round(goal.FinalTotal*Math.Pow(Fraction(goal,t),goal.TotalExponent))+contribution>=target;
        if(Reached(start))return start;
        if(!Reached(until))return until;
        long low=start,high=until;
        while(high-low>1){var mid=low+(high-low)/2;if(Reached(mid))high=mid;else low=mid;}
        return high;
    }
    internal static long Crossing(CommunityGoal goal,long from,long contribution)
    {
        if(contribution<=0||goal.Tiers.Count==0)return 0;
        from=Math.Max(from,goal.StartUnix);
        if(from>=goal.ExpiryUnix)return 0;
        var top=goal.Tiers[^1].Target;
        if(contribution>=top)return from;
        bool Reached(long t)=>(long)Math.Round(goal.FinalTotal*Math.Pow(Fraction(goal,t),goal.TotalExponent))+contribution>=top;
        if(Reached(from))return from;
        if(!Reached(goal.ExpiryUnix))return 0;
        long low=from,high=goal.ExpiryUnix;
        while(high-low>1){var mid=low+(high-low)/2;if(Reached(mid))high=mid;else low=mid;}
        return high;
    }

    /// <summary>Rank (1 = best) and percentile (1..100) of <paramref name="contribution"/> among <paramref name="contributors"/> log-normal peers.</summary>
    internal static (long Rank,int Percentile) Standing(long communityTotal,long contributors,long contribution)
    {
        if(contribution<=0)return (0,100);
        if(contributors<=0||communityTotal<=0)return (1,1);
        var mean=(double)communityTotal/contributors;
        var mu=Math.Log(mean)-ContributionSigma*ContributionSigma/2;
        var above=contributors*UpperTail((Math.Log(contribution)-mu)/ContributionSigma);
        var rank=1+(long)Math.Floor(Math.Min(contributors,Math.Max(0,above)));
        var percentile=(int)Math.Clamp(Math.Ceiling(100.0*rank/(contributors+1)),1,100);
        return (rank,percentile);
    }
    /// <summary>P(Z &gt; z) of a standard normal: erfc(z/√2)/2 (Numerical Recipes erfcc, fractional error below 1.2e-7).</summary>
    internal static double UpperTail(double z)
    {
        var x=z/Math.Sqrt(2);var a=Math.Abs(x);var t=1/(1+0.5*a);
        var r=t*Math.Exp(-a*a-1.26551223+t*(1.00002368+t*(0.37409196+t*(0.09678418+t*(-0.18628806+t*(0.27886807+t*(-1.13520398+t*(1.48851587+t*(-0.82215223+t*0.17087277)))))))));
        var erfc=x>=0?r:2-r;
        return erfc/2;
    }

    internal static ulong Seed(ulong id,string purpose)=>BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,$"edo-cg:{purpose}:{id}"))));
    /// <summary>Deterministic uniform value in [0, 1) for (seed, index).</summary>
    internal static double Unit(ulong seed,ulong index)
    {
        Span<byte> input=stackalloc byte[16];
        BitConverter.TryWriteBytes(input,seed);BitConverter.TryWriteBytes(input[8..],index);
        Span<byte> hash=stackalloc byte[32];SHA256.HashData(input,hash);
        return (BitConverter.ToUInt64(hash)>>11)*(1.0/(1UL<<53));
    }
}

/// <summary>Generator settings (pack "generator" object; defaults apply without a pack).</summary>
internal sealed record CommunityGoalGeneratorSettings(bool Enabled=true,int IntervalDays=3,int DurationDays=7)
{
    internal static CommunityGoalGeneratorSettings Default{get;}=new();
}

/// <summary>
/// The private pack <c>community-goals.json</c> (format "edo-community-goals/1"): explicit goals plus the generator settings. Goals use the
/// <see cref="CommunityGoal"/> member names in camelCase; commodities may be native ids or native names; a goal with "recurDays" repeats
/// every that many days (occurrence k: start/expiry + k·recur, id + k·<see cref="RecurIdStep"/>), so a captured catalogue can be replayed
/// after its original window. Any structural error rejects the whole pack (the host then runs as without a pack).
/// </summary>
internal sealed class CommunityGoalPack
{
    internal const string Format="edo-community-goals/1";
    internal const ulong RecurIdStep=100_000;
    internal const int MaximumGoals=64;
    internal IReadOnlyList<(CommunityGoal Goal,long RecurSeconds)> Goals{get;}
    internal CommunityGoalGeneratorSettings Generator{get;}
    private CommunityGoalPack(IReadOnlyList<(CommunityGoal,long)> goals,CommunityGoalGeneratorSettings generator){Goals=goals;Generator=generator;}

    internal static CommunityGoalPack Load(string path)
    {
        var bytes=File.ReadAllBytes(path);
        if(bytes.Length>8*1024*1024)throw new InvalidDataException("The community goal pack exceeds 8 MiB.");
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=16});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||Text(root,"format")!=Format)throw new InvalidDataException("The community goal pack has no format "+Format+".");
        var generator=CommunityGoalGeneratorSettings.Default;
        if(root.TryGetProperty("generator",out var settings))
        {
            if(settings.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid community goal generator settings.");
            generator=new(Bool(settings,"enabled",true),(int)Long(settings,"intervalDays",3,1,30),(int)Long(settings,"durationDays",7,1,30));
        }
        var goals=new List<(CommunityGoal,long)>();
        if(root.TryGetProperty("goals",out var list))
        {
            if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>MaximumGoals)throw new InvalidDataException("Invalid community goal list.");
            foreach(var item in list.EnumerateArray())goals.Add(Goal(item));
        }
        if(goals.Select(value=>value.Item1.Id).Distinct().Count()!=goals.Count)throw new InvalidDataException("Duplicate community goal id.");
        if(goals.Any(value=>value.Item1.Id>=CommunityGoalGenerator.FirstId))throw new InvalidDataException("Pack community goal ids must stay below "+CommunityGoalGenerator.FirstId+".");
        // Occurrence ids are id + k*RecurIdStep, so two templates equal modulo the step would share ids (one ledger entry for two goals).
        if(goals.Select(value=>value.Item1.Id%RecurIdStep).Distinct().Count()!=goals.Count)
            throw new InvalidDataException("Pack community goal ids must differ modulo "+RecurIdStep+" (recurring occurrences would collide).");
        return new(goals,generator);
    }

    /// <summary>The goal instances (recurring ones expanded) whose window plus <paramref name="retention"/> contains <paramref name="now"/>.</summary>
    internal IEnumerable<CommunityGoal> Instances(long now,long retention)
    {
        foreach(var (goal,recur) in Goals)
        {
            if(recur<=0){if(now<=goal.ExpiryUnix+retention)yield return goal;continue;}
            if(now<goal.StartUnix){yield return goal;continue;}
            var current=(now-goal.StartUnix)/recur;
            for(var k=Math.Max(0,current-(goal.ExpiryUnix-goal.StartUnix+retention)/recur-1);k<=current;k++)
            {
                // Occurrence ids stay below the generator range (FirstId), so pack and generated goals never share an id or a ledger entry.
                var id=goal.Id+(ulong)k*RecurIdStep;if(id>=CommunityGoalGenerator.FirstId)break;
                var instance=goal.Copy();instance.Id=id;instance.StartUnix=goal.StartUnix+k*recur;instance.ExpiryUnix=goal.ExpiryUnix+k*recur;
                if(now<=instance.ExpiryUnix+retention&&now>=instance.StartUnix)yield return instance;
            }
        }
    }

    /// <summary>The goal instance (a recurring one: the occurrence) with this id whatever its window; null when the pack has none.</summary>
    internal CommunityGoal? Find(ulong id)
    {
        foreach(var (goal,recur) in Goals)
        {
            if(goal.Id==id)return recur<=0?goal:goal.Copy();
            if(recur<=0||id<goal.Id||id>=CommunityGoalGenerator.FirstId||(id-goal.Id)%RecurIdStep!=0)continue;
            var k=(long)((id-goal.Id)/RecurIdStep);
            var instance=goal.Copy();instance.Id=id;instance.StartUnix=goal.StartUnix+k*recur;instance.ExpiryUnix=goal.ExpiryUnix+k*recur;
            return instance;
        }
        return null;
    }

    private static (CommunityGoal,long) Goal(JsonElement item)
    {
        if(item.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid community goal entry.");
        var id=(ulong)Long(item,"id",null,1,uint.MaxValue);
        var goal=new CommunityGoal
        {
            Id=id,GoalType=Text(item,"goalType"),ActivityType=Text(item,"activityType"),IconOverride=Text(item,"iconOverride",""),
            Title=Text(item,"title"),Subtitle=Text(item,"subtitle",""),Body=Text(item,"body",""),Success=Text(item,"success",""),Fail=Text(item,"fail",""),
            UnitText=Text(item,"unitText",""),SystemAddress=(ulong)Long(item,"systemAddress",null,1,(long)FactionIdentity.SystemMask),SystemName=Text(item,"systemName"),
            MarketId=ULong(item,"marketId"),MarketName=Text(item,"marketName"),StartUnix=Long(item,"startUnix",null,1,long.MaxValue/4),
            ExpiryUnix=Long(item,"expiryUnix",null,1,long.MaxValue/4),TopNContributors=(int)Long(item,"topNContributors",10,0,1000),Source="pack",
        };
        if(item.TryGetProperty("commodities",out var commodities))
        {
            if(commodities.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Invalid community goal commodities.");
            foreach(var value in commodities.EnumerateArray())
                goal.Commodities.Add(value.ValueKind==JsonValueKind.Number&&value.TryGetUInt32(out var number)&&number>0?number
                    :value.ValueKind==JsonValueKind.String&&CommunityGoalGenerator.Commodity(value.GetString()!) is {} named?named
                    :throw new InvalidDataException("Unknown community goal commodity "+value.GetRawText()+"."));
        }
        if(item.TryGetProperty("categories",out var categories))
        {
            if(categories.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Invalid community goal categories.");
            goal.Categories=categories.EnumerateArray().Select(value=>value.ValueKind==JsonValueKind.String?value.GetString()!:throw new InvalidDataException("Invalid community goal category.")).ToList();
        }
        if(item.TryGetProperty("rewardLevels",out var levels))
        {
            if(levels.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Invalid community goal reward levels.");
            goal.RewardLevels=levels.EnumerateArray().Select(value=>value.ValueKind==JsonValueKind.Number&&value.TryGetInt32(out var level)?level:throw new InvalidDataException("Invalid community goal reward level.")).ToList();
        }
        if(!item.TryGetProperty("tiers",out var tiers)||tiers.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Community goal "+id+" has no tiers.");
        foreach(var tier in tiers.EnumerateArray())
        {
            if(tier.ValueKind!=JsonValueKind.Object||!tier.TryGetProperty("cash",out var cash)||cash.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Invalid community goal tier.");
            goal.Tiers.Add(new()
            {
                Label=Text(tier,"label",$"Tier {goal.Tiers.Count+1}"),Target=Long(tier,"target",null,1,long.MaxValue/4),Bonus=Text(tier,"bonus",""),
                Cash=cash.EnumerateArray().Select(value=>value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var credits)?credits:throw new InvalidDataException("Invalid community goal cash.")).ToList()
            });
        }
        if(!item.TryGetProperty("faction",out var faction)||faction.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Community goal "+id+" has no faction.");
        var factionId=ULong(faction,"id");
        goal.Faction=new(){Id=factionId,Name=Text(faction,"name"),HomeSystem=faction.TryGetProperty("homeSystem",out _)?ULong(faction,"homeSystem"):FactionIdentity.HomeSystem(factionId),
            Government=Text(faction,"government",""),Allegiance=Text(faction,"allegiance","")};
        // Unset community members are drawn from the goal's seed exactly as for a generated goal.
        var (total,contributors)=CommunityGoalGenerator.Community(goal);
        goal.FinalTotal=Long(item,"finalTotal",total,1,long.MaxValue/4);
        goal.FinalContributors=Long(item,"finalContributors",contributors,1,10_000_000);
        goal.TotalExponent=Double(item,"totalExponent",CommunityGoalModel.DefaultTotalExponent);
        goal.ContributorExponent=Double(item,"contributorExponent",CommunityGoalModel.DefaultContributorExponent);
        var recur=Long(item,"recurDays",0,0,365)*86400;
        if(recur>0&&recur<goal.ExpiryUnix-goal.StartUnix)throw new InvalidDataException("Community goal "+id+" recurs before its window ends.");
        if(item.TryGetProperty("texts",out var texts))goal.Texts=Texts(texts,goal.Tiers.Count,id);
        goal.Validate();
        // Each language variant passes the same checks (bounds, XML characters, tier labels).
        foreach(var language in goal.Texts?.Keys??Enumerable.Empty<string>())goal.For(language).Validate();
        return (goal,recur);
    }

    /// <summary>Pack <c>"texts"</c>: {"en"|"ru": {title, subtitle, body, success, fail, unitText (all optional strings), tiers (optional labels)}}.</summary>
    private static Dictionary<string,CommunityGoalTexts> Texts(JsonElement value,int tiers,ulong id)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Community goal "+id+" texts is not an object.");
        var output=new Dictionary<string,CommunityGoalTexts>(StringComparer.Ordinal);
        foreach(var language in value.EnumerateObject())
        {
            if(language.Name is not("en" or "ru"))throw new InvalidDataException("Community goal "+id+" texts language "+language.Name+" is not en or ru.");
            var item=language.Value;
            if(item.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Community goal "+id+" texts."+language.Name+" is not an object.");
            var text=new CommunityGoalTexts{Title=Text(item,"title",""),Subtitle=Text(item,"subtitle",""),Body=Text(item,"body",""),Success=Text(item,"success",""),
                Fail=Text(item,"fail",""),UnitText=Text(item,"unitText","")};
            if(item.TryGetProperty("tiers",out var labels))
            {
                if(labels.ValueKind!=JsonValueKind.Array||labels.GetArrayLength()>tiers)throw new InvalidDataException("Community goal "+id+" texts."+language.Name+".tiers is not an array of at most "+tiers+" labels.");
                text.Tiers=labels.EnumerateArray().Select(label=>label.ValueKind==JsonValueKind.String?label.GetString()!:throw new InvalidDataException("Community goal "+id+" tier label is not a string.")).ToList();
            }
            output[language.Name]=text;
        }
        return output;
    }

    private static string Text(JsonElement item,string name,string? fallback=null)
    {
        if(!item.TryGetProperty(name,out var value))return fallback??throw new InvalidDataException("Missing community goal member "+name+".");
        return value.ValueKind==JsonValueKind.String?value.GetString()!:throw new InvalidDataException("Community goal member "+name+" is not a string.");
    }
    private static long Long(JsonElement item,string name,long? fallback,long minimum,long maximum)
    {
        if(!item.TryGetProperty(name,out var value))return fallback??throw new InvalidDataException("Missing community goal member "+name+".");
        return value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var number)&&number>=minimum&&number<=maximum?number
            :throw new InvalidDataException("Community goal member "+name+" is out of range.");
    }
    private static ulong ULong(JsonElement item,string name)
    {
        if(!item.TryGetProperty(name,out var value))throw new InvalidDataException("Missing community goal member "+name+".");
        return value.ValueKind==JsonValueKind.Number&&value.TryGetUInt64(out var number)&&number>0?number
            :value.ValueKind==JsonValueKind.String&&ulong.TryParse(value.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out number)&&number>0?number
            :throw new InvalidDataException("Community goal member "+name+" is not a positive integer.");
    }
    private static double Double(JsonElement item,string name,double fallback)
    {
        if(!item.TryGetProperty(name,out var value))return fallback;
        return value.ValueKind==JsonValueKind.Number&&value.TryGetDouble(out var number)&&double.IsFinite(number)?number:throw new InvalidDataException("Community goal member "+name+" is not a number.");
    }
    private static bool Bool(JsonElement item,string name,bool fallback)=>!item.TryGetProperty(name,out var value)?fallback
        :value.ValueKind switch{JsonValueKind.True=>true,JsonValueKind.False=>false,_=>throw new InvalidDataException("Community goal member "+name+" is not a boolean.")};
}

/// <summary>A market a generated goal may be hosted at, with its system and controlling faction.</summary>
internal sealed record CommunityGoalSite(ulong SystemAddress,string SystemName,EconomyMarket Market,StarsystemFaction Faction,string Government,string Allegiance);

/// <summary>
/// POLICY generator: with no pack (or a pack whose generator is enabled) a new goal opens every IntervalDays (slots aligned to
/// <see cref="Anchor"/>, Thursday 2026-01-01 10:00 UTC; SOURCED: official CGs run about a week, Thursday to Thursday) at a market near the
/// commander when the slot is first observed. Its id is <see cref="FirstId"/> + slot, its curve seed that id, and the goal is stored in the
/// commander's ledger, so it stays where it was placed. Synthetic content only: titles, commodity choices, tier targets and cash tables
/// below are local policy, not official values.
/// </summary>
internal static class CommunityGoalGenerator
{
    internal const long Anchor=1_767_261_600;
    /// <summary>Generator ids start here; pack ids and every recurring occurrence stay below it (a weekly replay reaches it after ~380 years).</summary>
    internal const ulong FirstId=2_000_000_000;
    /// <summary>POLICY counted commodities (native names).</summary>
    internal static readonly string[] TradeCommodities=["FoodCartridges","Fruitandvegetables","Grain","BasicMedicines","AgriculturalMedicines","Clothing","ConsumerTechnology",
        "DomesticAppliances","SurvivalEquipment","Evacuationshelter","WaterPurifiers","PowerGenerators","Superconductors","Polymers","Semiconductors","CeramicComposites",
        "CMMComposite","InsulatingMembrane","LiquidOxygen","Water","Steel","Titanium","Aluminium","Copper"];
    internal static readonly string[] MiningCommodities=["Painite","Platinum","LowTemperatureDiamond","Osmium","Gold","Silver","Palladium","Bertrandite","Bromellite",
        "Monazite","Musgravite","Rhodplumsite","Serendibite","Grandidierite","Alexandrite","Benitoite","Opal","Tritium","Indite","Gallite","Coltan","Uraninite"];
    /// <summary>POLICY tier-1 targets per activity (units: tons, tons, credits, credits, sold scan items) and the ×2 tier ratio.</summary>
    private static readonly Dictionary<string,long> FirstTarget=new(StringComparer.Ordinal)
        {["tradelist"]=8_000_000,["mining"]=2_000_000,["bounty"]=15_000_000_000,["combatbond"]=20_000_000_000,["carto"]=400_000};
    /// <summary>POLICY cash: tier i pays 20M·(1 + 0.5·i) scaled per row (top N, top 25 %, 50 %, 75 %, 100 %), rounded to 100k.</summary>
    private static readonly double[] RowFactor=[2.0,1.0,0.7,0.45,0.2];
    /// <summary>POLICY community outcome: the final tier (1..4 of 5) drawn with these weights.</summary>
    private static readonly double[] OutcomeWeights=[0.25,0.35,0.25,0.15];

    internal static uint? Commodity(string name)
    {
        if(uint.TryParse(name,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id>0)return id;
        return EconomyReference.BundledNative.Values.Where(value=>string.Equals(value.Name,name.Trim(),StringComparison.OrdinalIgnoreCase)).Select(value=>(uint?)value.Id).FirstOrDefault();
    }

    /// <summary>The seeded community outcome of a goal: a final total inside the drawn tier band and a contributor count in 4000..12000.</summary>
    internal static (long Total,long Contributors) Community(CommunityGoal goal)
    {
        var seed=CommunityGoalModel.Seed(goal.Id,"community");
        var contributors=4000+(long)(CommunityGoalModel.Unit(seed,0)*8001);
        var fraction=0.1+0.8*CommunityGoalModel.Unit(seed,2);
        if(goal.Tiers.Count==0)return (1,contributors);
        // A single-tier goal is never completed by the community alone: it ends at 50..90 % of its target.
        if(goal.Tiers.Count==1)return (Math.Max(1,(long)(goal.Tiers[0].Target*(0.5+0.4*fraction))),contributors);
        var bands=Math.Min(goal.Tiers.Count-1,OutcomeWeights.Length);
        var pick=CommunityGoalModel.Unit(seed,1)*OutcomeWeights.Take(bands).Sum();
        var tier=bands;var cumulative=0.0;
        for(var t=1;t<=bands;t++){cumulative+=OutcomeWeights[t-1];if(pick<cumulative){tier=t;break;}}
        var low=goal.Tiers[tier-1].Target;var high=goal.Tiers[tier].Target;
        return (Math.Min(high-1,low+(long)((high-low)*fraction)),contributors);
    }

    internal static long Slot(long now,CommunityGoalGeneratorSettings settings)=>Math.Max(0,(now-Anchor)/(settings.IntervalDays*86400L));
    internal static long SlotStart(long slot,CommunityGoalGeneratorSettings settings)=>Anchor+slot*settings.IntervalDays*86400L;

    /// <summary>A goal for <paramref name="slot"/> at one of <paramref name="sites"/>, or null when no site suits any activity.</summary>
    internal static CommunityGoal? Create(long slot,CommunityGoalGeneratorSettings settings,IReadOnlyList<CommunityGoalSite> sites)
    {
        var id=FirstId+(ulong)slot;
        var seed=CommunityGoalModel.Seed(id,"generator");
        var kinds=CommunityGoalModel.CapturedKinds;
        var start=(int)(CommunityGoalModel.Unit(seed,0)*kinds.Length);
        for(var attempt=0;attempt<kinds.Length;attempt++)
        {
            var (goalType,activity)=kinds[(start+attempt)%kinds.Length];
            var usable=sites.Where(site=>Suits(site.Market,goalType)).OrderBy(site=>site.Market.MarketId).ToArray();
            if(usable.Length==0)continue;
            var site=usable[(int)(CommunityGoalModel.Unit(seed,1)*usable.Length)];
            var goal=new CommunityGoal
            {
                Id=id,GoalType=goalType,ActivityType=activity,IconOverride=goalType=="mining"?"MissionIcons_Mining":"",Source="generator",
                SystemAddress=site.SystemAddress,SystemName=site.SystemName,MarketId=site.Market.MarketId,MarketName=site.Market.Name,
                StartUnix=SlotStart(slot,settings),ExpiryUnix=SlotStart(slot,settings)+settings.DurationDays*86400L,
                Faction=new(){Id=site.Faction.Id,Name=site.Faction.Name,HomeSystem=site.Faction.HomeSystem,Government=site.Government,Allegiance=site.Allegiance},
            };
            var pool=goalType=="trade"?TradeCommodities:goalType=="mining"?MiningCommodities:[];
            var picks=goalType=="trade"?2:goalType=="mining"?3:0;
            for(var i=0;i<pool.Length&&goal.Commodities.Count<picks;i++)
                if(Commodity(pool[(int)((CommunityGoalModel.Unit(seed,10+(ulong)i)*pool.Length+i)%pool.Length)]) is {} commodity&&!goal.Commodities.Contains(commodity))goal.Commodities.Add(commodity);
            if(picks>0&&goal.Commodities.Count==0)continue;
            var names=string.Join(", ",goal.Commodities.Select(value=>EconomyReference.BundledNative.TryGetValue(value,out var info)?info.Name:value.ToString(CultureInfo.InvariantCulture)));
            (goal.Title,goal.Subtitle,goal.Body)=activity switch
            {
                "tradelist"=>($"{site.Faction.Name} Trade Initiative",$"Deliver {names} to {site.Market.Name} in the {site.SystemName} system.",
                    $"{site.Faction.Name} is stockpiling supplies at {site.Market.Name}. Pilots are asked to sell {names} at the station's commodity market. Sign up at the mission board before delivering; only deliveries made after signing up count."),
                "mining"=>($"{site.Faction.Name} Mining Initiative",$"Deliver mined {names} to {site.Market.Name} in the {site.SystemName} system.",
                    $"{site.Faction.Name} is buying raw minerals at {site.Market.Name}. Pilots are asked to sell {names} at the station's commodity market. Sign up at the mission board before delivering."),
                "bounty"=>($"{site.Faction.Name} Security Initiative",$"Hand in bounty vouchers in the {site.SystemName} system.",
                    $"{site.Faction.Name} is clearing criminal activity around {site.SystemName}. Pilots are asked to redeem bounty vouchers at any station in the system. Sign up at the mission board first."),
                "combatbond"=>($"{site.Faction.Name} Combat Initiative",$"Hand in bounty vouchers and combat bonds in the {site.SystemName} system.",
                    $"{site.Faction.Name} is fighting lawlessness around {site.SystemName}. Pilots are asked to redeem bounty vouchers and combat bonds at any station in the system. Sign up at the mission board first."),
                _=>($"{site.Faction.Name} Exploration Initiative",$"Sell exploration data at {site.Market.Name} in the {site.SystemName} system.",
                    $"{site.Faction.Name} is charting the region around {site.SystemName}. Pilots are asked to sell cartographic data at {site.Market.Name}. Each body sold counts once; mapped bodies count three times."),
            };
            goal.Success=$"The {goal.Title} has concluded. Thank you to every pilot who contributed.";
            var first=FirstTarget[activity];
            for(var tier=0;tier<5;tier++)
                goal.Tiers.Add(new(){Label=$"Tier {tier+1}",Target=first<<tier,Cash=RowFactor.Select(factor=>(long)Math.Round(20_000_000*(1+0.5*tier)*factor/100_000)*100_000).ToList()});
            (goal.FinalTotal,goal.FinalContributors)=Community(goal);
            goal.Validate();
            return goal;
        }
        return null;
    }

    /// <summary>Trade and mining need a commodity market, exploration Universal Cartographics; combat counts redemptions anywhere in the system.</summary>
    private static bool Suits(EconomyMarket market,string goalType)=>!market.IsFleetCarrier&&market.Name.Length is >0 and <=128&&goalType switch
    {
        "trade" or "mining"=>market.HasService("Market")||market.HasService("Commodities"),
        "exploration"=>market.HasService("Universal Cartographics"),
        _=>true,
    };
}

/// <summary>
/// The commander's community-goal state (not part of the savegame): sign-ups and contributions per goal, generated goals and the
/// generator's last slot. Older state files load an empty ledger. Bounded: <see cref="MaximumEntries"/> entries, <see cref="MaximumGenerated"/>
/// generated goals; both are pruned once a goal is past its retention.
/// </summary>
public sealed class NativeCommunityGoalLedger
{
    internal const int MaximumEntries=128,MaximumGenerated=32;
    public long GeneratorSlot{get;set;}=-1;
    /// <summary>The interval <see cref="GeneratorSlot"/> is counted in (0 in older state = unknown); a change restarts the slot count.</summary>
    public int GeneratorIntervalDays{get;set;}
    public List<CommunityGoal> Generated{get;set;}=[];
    public List<NativeCommunityGoalEntry> Entries{get;set;}=[];
    internal static bool Valid(NativeCommunityGoalLedger? ledger)
    {
        if(ledger is not{Generated:{} generated,Entries:{} entries}||generated.Count>MaximumGenerated||entries.Count>MaximumEntries||ledger.GeneratorSlot<-1||ledger.GeneratorIntervalDays is <0 or >30)return false;
        if(entries.Any(entry=>entry is null||entry.Id==0||entry.Contribution is <0 or >CommunityGoalModel.MaximumContribution||entry.RewardPaid<0)
            ||entries.Select(entry=>entry.Id).Distinct().Count()!=entries.Count)return false;
        try{foreach(var goal in generated)(goal??throw new InvalidDataException("null goal")).Validate();}
        catch(InvalidDataException){return false;}
        return generated.Select(goal=>goal.Id).Distinct().Count()==generated.Count
            &&generated.All(goal=>goal.Source=="director"?goal.Action?.Valid(goal)==true:goal.Action is null);
    }
}
public sealed class NativeCommunityGoalEntry
{
    public ulong Id{get;set;}
    public bool Subscribed{get;set;}
    public long SubscribedUnix{get;set;}
    public long Contribution{get;set;}
    /// <summary>The instant the sum first reached the top tier (an early completion); 0 otherwise.</summary>
    public long CompletedUnix{get;set;}
    public bool Redeemed{get;set;}
    public long RewardPaid{get;set;}
    /// <summary>The goal's expiry when last seen, for pruning after the goal itself is gone.</summary>
    public long ExpiryUnix{get;set;}
}
