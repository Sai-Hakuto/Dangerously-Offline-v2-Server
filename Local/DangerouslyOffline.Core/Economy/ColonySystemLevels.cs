using System.Globalization;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core.Economy;

/// <summary>One finished colony facility: its catalogue key, its catalogue marketEffects (docs COLONY-LEVELS-PIRACY-BRIEF section 3.1) and how many whole
/// UTC days ago it was finished (0 on the day it finished).</summary>
public sealed record ColonyFacilityEffect(string Template,int Security,int Tech,int Wealth,int StandardOfLiving,int Development,long InitialPopulation,long MaxPopulation,
    long DaysFinished);

/// <summary>
/// A colony system's computed levels (<see cref="ColonySystemLevels.Of"/>): the base security, wealth, standard of living and development (clamped to 0..127,
/// not floored: the threshold tables use them as they are), the tech level and the population. Served values: <see cref="StarsystemProfile.Levels"/>.
/// </summary>
public sealed record ColonyLevels(double Security,double Wealth,double StandardOfLiving,double Development,double Tech,long Population)
{
    /// <summary>The catalogue security sum S: Σ securityChange over every finished facility, the port included (brief B4, B5).</summary>
    public int CatalogueSecurity{get;init;}
    /// <summary>Finished Pirate Base installations (Installation_Pirate_Base_001/002).</summary>
    public int PirateBases{get;init;}
    /// <summary>The controlling faction shows Pirate Attack (brief B4; set only with online.economy.colonyPiracy).</summary>
    public bool PirateAttack{get;init;}
    /// <summary>The controlling faction's government is Anarchy (brief B5; set only with online.economy.colonyPiracyAnarchy).</summary>
    public bool Anarchy{get;init;}
    /// <summary>Every served input as text: a change drops the cached document (OfflineGameData.ObserveColonies).</summary>
    public string Key=>string.Join(",",new[]{Security,Wealth,StandardOfLiving,Development,Tech}.Select(value=>value.ToString("R",CultureInfo.InvariantCulture)))
        +","+Population.ToString(CultureInfo.InvariantCulture)+","+CatalogueSecurity.ToString(CultureInfo.InvariantCulture)+","+PirateBases.ToString(CultureInfo.InvariantCulture)
        +","+PirateAttack+","+Anarchy;
}

/// <summary>A colony port's links (brief A4; docs/COLONISATION-LIBRARY-AUDIT.md 3.3): strong links (facilities on or orbiting the port's body) and weak link
/// counts per economy, both with the official economy names (Agri, HighTech, Service, ...), in the order the facilities were built.</summary>
public sealed record ColonyLinks(IReadOnlyList<(ulong MarketId,string Economy,string Template)> Primary,IReadOnlyList<(string Economy,int Count)> Secondary)
{
    public static readonly ColonyLinks None=new([],[]);
    /// <summary>The captured wire shape: {"primary":{"0":{market_id, economy, template}, ...},"secondary":{Economy: count, ...}} (EVIDENCE, captures 2026-11-17).</summary>
    public JsonObject Json()
    {
        var primary=new JsonObject();
        for(var index=0;index<Primary.Count;index++)
            primary[index.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["market_id"]=Primary[index].MarketId,["economy"]=Primary[index].Economy,["template"]=Primary[index].Template};
        var secondary=new JsonObject();
        foreach(var (economy,count) in Secondary)secondary[economy]=count;
        return new JsonObject{["primary"]=primary,["secondary"]=secondary};
    }
    public string Key=>string.Join(";",Primary.Select(link=>link.MarketId.ToString(CultureInfo.InvariantCulture)+"="+link.Economy+"/"+link.Template))+"|"
        +string.Join(";",Secondary.Select(link=>link.Economy+"="+link.Count.ToString(CultureInfo.InvariantCulture)));
}

/// <summary>
/// The levels, population and links of a colony system from its finished facilities (switch <c>online.economy.colonyLevels</c>, off by default; docs
/// COLONY-LEVELS-PIRACY-BRIEF section 4, decisions D51-D53). Pure: no clock, no state.
/// <para>EVIDENCE (capture fit 2026-11-17, 23 of 23 colonies with one finished facility, all four members): base = floor + 7 · (primary port's catalogue
/// delta + tier bonus), floors security 18, wealth 10, standard of living 23, development 24, tier bonus tier_1 0, tier_2 1, tier_3 2.</para>
/// <para>POLICY (measured approximations, not resolved): other facilities add <see cref="OtherWeights"/> per unit; tech level
/// 30 + 6 · port tech + {0, 11, 17}[tier] + 4 · Σ other tech; population: each facility ramps linearly from its initialPopulationIncrease to
/// 4 × maxPopulationIncrease over 7 days after it finished, then grows 0.03 % per day, never below its initial value (D53). Clamp 0..127.</para>
/// </summary>
public static class ColonySystemLevels
{
    /// <summary>EVIDENCE floors (security, wealth, standard of living, development) and the port's weight per catalogue unit.</summary>
    public const double FloorSecurity=18,FloorWealth=10,FloorStandardOfLiving=23,FloorDevelopment=24,PortWeight=7;
    /// <summary>POLICY weights of every other finished facility per catalogue unit (security, wealth, standard of living, development).</summary>
    public static readonly (double Security,double Wealth,double StandardOfLiving,double Development) OtherWeights=(5,3.5,4,4.5);
    /// <summary>POLICY tech level: base, per port unit, per tier and per unit of every other facility.</summary>
    public const double TechBase=30,TechPerPortUnit=6,TechPerOtherUnit=4;
    private static readonly double[] TechTier=[0,11,17];
    /// <summary>POLICY population: target = this × maxPopulationIncrease, reached after <see cref="RampDays"/>, then <see cref="DailyGrowth"/> per day.</summary>
    public const double PopulationFactor=4,DailyGrowth=0.0003;
    public const int RampDays=7;
    /// <summary>Growth stops counting after this many days (a bound, not a rule: about 1.35 × after 1,000 days, the cap far beyond any play time).</summary>
    public const long MaximumGrowthDays=36_500;
    public const long MaximumPopulation=100_000_000_000;

    /// <summary>The tier bonus of a primary port by its catalogue primaryStarportRecipe: Outpost tier_1 (0), Tier2 (Coriolis) tier_2 (1), Tier3 and Dodec tier_3 (2).</summary>
    public static int Tier(string? recipe)=>recipe switch{"Tier2"=>1,"Tier3" or "Dodec"=>2,_=>0};

    /// <summary>The colony's levels from its primary port (<paramref name="port"/>, of tier <paramref name="tier"/>) and every other finished facility.</summary>
    public static ColonyLevels Of(ColonyFacilityEffect port,int tier,IReadOnlyList<ColonyFacilityEffect> others)
    {
        ArgumentNullException.ThrowIfNull(port);ArgumentNullException.ThrowIfNull(others);
        tier=Math.Clamp(tier,0,TechTier.Length-1);
        double Level(double floor,int portDelta,Func<ColonyFacilityEffect,int> delta,double weight)
            =>Clamp(floor+PortWeight*(portDelta+tier)+others.Sum(facility=>weight*delta(facility)));
        var security=Level(FloorSecurity,port.Security,facility=>facility.Security,OtherWeights.Security);
        var wealth=Level(FloorWealth,port.Wealth,facility=>facility.Wealth,OtherWeights.Wealth);
        var living=Level(FloorStandardOfLiving,port.StandardOfLiving,facility=>facility.StandardOfLiving,OtherWeights.StandardOfLiving);
        var development=Level(FloorDevelopment,port.Development,facility=>facility.Development,OtherWeights.Development);
        var tech=Clamp(TechBase+TechPerPortUnit*port.Tech+TechTier[tier]+TechPerOtherUnit*others.Sum(facility=>facility.Tech));
        var population=Math.Min(MaximumPopulation,others.Aggregate(Population(port),(sum,facility)=>Math.Min(MaximumPopulation,sum+Population(facility))));
        return new(security,wealth,living,development,tech,population)
        {
            CatalogueSecurity=port.Security+others.Sum(facility=>facility.Security),PirateBases=others.Count(facility=>IsPirateBase(facility.Template)),
        };
    }

    /// <summary>One facility's population share (D53, POLICY): linear from initialPopulationIncrease to 4 × maxPopulationIncrease over 7 days, then +0.03 % per
    /// day; never below initialPopulationIncrease.</summary>
    public static long Population(ColonyFacilityEffect facility)
    {
        var initial=Math.Max(0,facility.InitialPopulation);var target=PopulationFactor*Math.Max(0,facility.MaxPopulation);
        if(target<=initial)return Math.Min(initial,MaximumPopulation);
        var days=Math.Max(0,facility.DaysFinished);
        var value=days<RampDays?initial+(target-initial)*days/RampDays:target*Math.Pow(1+DailyGrowth,Math.Min(days,MaximumGrowthDays)-RampDays);
        return (long)Math.Min(MaximumPopulation,Math.Round(value,MidpointRounding.AwayFromZero));
    }

    public static bool IsPirateBase(string template)=>template is "Installation_Pirate_Base_001" or "Installation_Pirate_Base_002";

    private static double Clamp(double value)=>Math.Clamp(value,0,StarsystemProfile.MaximumLevel);

    /// <summary>POLICY (brief A3): the security band the document's band text follows, by the colony's served security level and the inverse of
    /// <see cref="DailyDigestDocument.SecurityLevel"/> (captured bands: Low below 40, Medium 40..79, High from 80); Anarchy only for an Anarchy government
    /// (brief B5), so a level of 0 is Low otherwise.</summary>
    public static string Band(double security,bool anarchy)=>anarchy?"Anarchy":security>=80?"High":security>=40?"Medium":"Low";

    // ---- links (brief A4) ------------------------------------------------------------------------------------------------------------------------------

    /// <summary>EVIDENCE (every captured linked port, docs/COLONISATION-LIBRARY-AUDIT.md 3.3): a strong link adds 0.4 to its economy of the port's economies,
    /// a weak link 0.05.</summary>
    public const double PrimaryLink=0.4,SecondaryLink=0.05;

    /// <summary>The pack economy a facility links with: its marketEconomy when that names one (a market), else its economyInfluence (an installation);
    /// Contraband is Service (EVIDENCE 3.2). Null when neither names a known economy (Colony or empty).</summary>
    public static string? LinkEconomy(string marketEconomy,string economyInfluence)
    {
        var market=ColonyPortEconomy.PackEconomy(marketEconomy);
        if(market!="Colony")return market;
        var influence=ColonyPortEconomy.PackEconomy(economyInfluence);
        return influence!="Colony"?influence:null;
    }

    /// <summary>The official document name of a pack economy (Agriculture → Agri, High Tech → HighTech, Service stays).</summary>
    public static string DocumentName(string pack)=>StarsystemProfile.EconomyNames.TryGetValue(pack,out var mapped)?mapped:new string(pack.Where(char.IsAsciiLetter).ToArray());

    /// <summary>The port's economies (pack names, served proportions) with the links added: <see cref="PrimaryLink"/> per strong and <see cref="SecondaryLink"/>
    /// per weak link to its economy (a new economy enters at that value), rounded to 2 decimals, highest first (ties by name). <paramref name="fallback"/> is the
    /// publication economy, used at 1.0 when <paramref name="economies"/> is empty.</summary>
    public static IReadOnlyList<(string Economy,double Proportion)> WithLinks(IReadOnlyList<(string Economy,double Proportion)> economies,string fallback,
        IEnumerable<(string Pack,bool Primary)> links)
    {
        var map=new Dictionary<string,double>(StringComparer.Ordinal);
        foreach(var (economy,proportion) in economies.Count>0?economies:[(fallback,1.0)])map[economy]=Math.Max(map.GetValueOrDefault(economy),proportion);
        var added=false;
        foreach(var (pack,primary) in links){map[pack]=map.GetValueOrDefault(pack)+(primary?PrimaryLink:SecondaryLink);added=true;}
        if(!added)return economies;
        return map.Select(pair=>(Economy:pair.Key,Proportion:Math.Round(pair.Value,2))).OrderByDescending(item=>item.Proportion).ThenBy(item=>item.Economy,StringComparer.Ordinal).ToArray();
    }
}
