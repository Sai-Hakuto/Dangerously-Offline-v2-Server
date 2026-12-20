namespace DangerouslyOffline.Core.Economy.FactionWars;

public enum WarOutcome{None,Repelled,Blitz,Decided,Draw}

/// <summary>The stage counters of one war (tactical: copied to and from BgsConflict's optional fields; strategic: a StrategicWar).</summary>
public sealed class WarProgress
{
    public const int Preparation=0,Opening=1,Escalation=2,WindDown=3;
    public int Stage{get;set;}
    /// <summary>Days (ticks) completed in the current stage.</summary>
    public int StageDay{get;set;}
    public int Fought{get;set;}
    public int WonA{get;set;}
    public int WonB{get;set;}
    public double OpenA{get;set;}
    public double OpenB{get;set;}
    public bool Hot{get;set;}
    /// <summary>Round 3 (FW-D42 Q5): the won-days gap after the first Escalation day was at least <see cref="FactionWarOptions.OneSidedGap"/>; such a war never reaches the hottest point.</summary>
    public bool OneSided{get;set;}
    public WarProgress Copy()=>(WarProgress)MemberwiseClone();
}

/// <summary>One fought day's inputs: the players' primary/secondary war-day scores (6.1, without the background), the players' opening points,
/// the background battle's day winner (+1 A, −1 B, 0 tie), whether the attacker is criminal (raid: no Escalation) and whether both sides are desperate.</summary>
public readonly record struct WarDayInput(double PrimaryA,double PrimaryB,double SecondaryA,double SecondaryB,double OpenA,double OpenB,int Background,bool Raid,bool BothDesperate);
/// <summary>What one tick did: the day's winner (+1/−1/0), the outcome when the war ended, whether the stage changed, became active, or became hot.</summary>
public readonly record struct WarDayResult(bool Fought,int Day,WarOutcome Outcome,bool StageChanged,bool Activated,bool BecameHot);

/// <summary>
/// The stage machine of one war (docs/faction-wars/SPEC-2026-11-20.md 6.1, FW-R1..FW-R3): Preparation → Opening (2–3 days; decided at θ_open and
/// twice the other's score: defender = repelled, attacker = blitz) → Escalation (2–3 days, first to 4 won days from its second day; the hottest point,
/// FW-D24) → Wind-down. Pure: the caller draws the background battle and applies the outcome. Side A is the attacker.
/// </summary>
public static class WarStages
{
    /// <summary>Advances one tick of a war in stage 0, 1 or 2 (Wind-down is a timer the caller runs).</summary>
    public static WarDayResult Tick(WarProgress p,WarDayInput input,FactionWarOptions o)
    {
        if(p.Stage==WarProgress.Preparation)
        {
            p.StageDay++;
            if(p.StageDay<o.PreparationTicks)return new(false,0,WarOutcome.None,false,false,false);
            p.Stage=WarProgress.Opening;p.StageDay=0;
            return new(false,0,WarOutcome.None,true,true,false);
        }
        if(p.Stage is not(WarProgress.Opening or WarProgress.Escalation))return new(false,0,WarOutcome.None,false,false,false);
        // The war day (6.1): primary with the background half point, ties to the secondary.
        var pa=input.PrimaryA+(input.Background>0?o.DayBackground:0);
        var pb=input.PrimaryB+(input.Background<0?o.DayBackground:0);
        var day=Compare(pa,pb) is var x&&x!=0?x:Compare(input.SecondaryA,input.SecondaryB);
        p.Fought++;if(day>0)p.WonA++;else if(day<0)p.WonB++;
        p.StageDay++;
        if(p.Stage==WarProgress.Opening)
        {
            p.OpenA+=input.OpenA+(input.Background>0?o.OpeningBackground:0);
            p.OpenB+=input.OpenB+(input.Background<0?o.OpeningBackground:0);
            if(p.StageDay>=o.OpeningMinDays)
            {
                if(Decides(p.OpenA,p.OpenB,o))return End(p,day,WarOutcome.Blitz);
                if(Decides(p.OpenB,p.OpenA,o))return End(p,day,WarOutcome.Repelled);
                var sum=p.OpenA+p.OpenB;
                var lead=sum>0?Math.Max(p.OpenA,p.OpenB)/sum:0;
                if(p.StageDay>=o.OpeningMaxDays||p.StageDay==o.OpeningMinDays&&lead<o.OpeningLeadShare)
                {
                    // A raid (criminal attacker) skips Escalation: decided by won days or drawn.
                    if(input.Raid)return End(p,day,p.WonA==p.WonB?WarOutcome.Draw:WarOutcome.Decided);
                    p.Stage=WarProgress.Escalation;p.StageDay=0;
                    return new(true,day,WarOutcome.None,true,false,false);
                }
            }
            return new(true,day,WarOutcome.None,false,false,false);
        }
        // Escalation day e = StageDay.
        var e=p.StageDay;
        if(e>=o.EscalationMinDays&&(p.WonA>=o.WinDays||p.WonB>=o.WinDays))return End(p,day,WarOutcome.Decided);
        if(e>=o.EscalationMaxDays)return End(p,day,p.WonA==p.WonB?WarOutcome.Draw:WarOutcome.Decided);
        var hot=false;
        if(e==1&&Math.Abs(p.WonA-p.WonB)>=o.OneSidedGap)p.OneSided=true;
        if(!p.Hot&&!p.OneSided)
        {
            // FW-D24: won days within 1 and a really fought day (or both desperate); forced at the end of escalation day 2 when level.
            if(Math.Abs(p.WonA-p.WonB)<=1&&(pa+pb>=o.HotMinPrimary-1e-9||input.BothDesperate))hot=true;
            else if(e==o.HotForcedDay&&p.WonA==p.WonB)hot=true;
            if(hot)p.Hot=true;
        }
        return new(true,day,WarOutcome.None,false,false,hot);
    }
    private static bool Decides(double self,double other,FactionWarOptions o)=>self>=o.OpeningThreshold-1e-9&&self>=o.OpeningRatio*other-1e-9;
    private static WarDayResult End(WarProgress p,int day,WarOutcome outcome)
    {
        p.Stage=WarProgress.WindDown;p.StageDay=0;
        return new(true,day,outcome,true,false,false);
    }
    /// <summary>The side the outcome favours: +1 attacker (blitz, decided A), −1 defender (repelled, decided B), 0 draw.</summary>
    public static int Winner(WarProgress p,WarOutcome outcome)=>outcome switch
    {
        WarOutcome.Blitz=>1,WarOutcome.Repelled=>-1,WarOutcome.Decided=>p.WonA>p.WonB?1:p.WonB>p.WonA?-1:0,_=>0,
    };
    private static int Compare(double a,double b)=>Math.Abs(a-b)<1e-9?0:a>b?1:-1;

    /// <summary>6.3 escalation ramp: the ground zones of a war at stage 2: ceil(n/2) of the n eligible settlements (stakes first, then by market
    /// hash), all n once hot. Stages 0, 1 and 3 serve none.</summary>
    public static IReadOnlyList<ulong> GroundZones(int stage,bool hot,IReadOnlyList<ulong> eligible,ulong stakeA,ulong stakeB,bool incident=false)
    {
        // Owner FW-D38 (answers Q1 for incident starts): an incident start opens the stake settlement as a ground fight from Opening day 1 (the
        // defender's stake when it is an eligible settlement, else the attacker's, else the first eligible settlement by market hash).
        if(stage==WarProgress.Opening&&incident&&eligible.Count>0)
            return [eligible.Contains(stakeB)?stakeB:eligible.Contains(stakeA)?stakeA:eligible.OrderBy(m=>Hash(m)).ThenBy(m=>m).First()];
        if(stage!=WarProgress.Escalation||eligible.Count==0)return [];
        if(hot||eligible.Count==1)return eligible;
        var take=(eligible.Count+1)/2;
        return eligible.OrderBy(m=>m==stakeA||m==stakeB?0:1).ThenBy(m=>Hash(m)).ThenBy(m=>m).Take(take).ToArray();
    }
    private static ulong Hash(ulong z)
    {
        z+=0x9E37_79B9_7F4A_7C15UL;z=(z^(z>>30))*0xBF58_476D_1CE4_E5B9UL;z=(z^(z>>27))*0x94D0_49BB_1331_11EBUL;return z^(z>>31);
    }
}

/// <summary>6.2 background battle: S = c^0.7 × home × distance × military; the day to A with S_A/(S_A+S_B), a near-even day a tie with 0.3.</summary>
public static class WarStrength
{
    public static double Strength(double commitment,bool home,bool controller,bool attacker,double distanceLy,bool military,FactionWarOptions o,double? exponent=null)
        =>Math.Pow(Math.Max(commitment,o.BrokeCommitment),exponent??o.StrengthExponent)*(home?o.HomeFactor:controller?o.ControllerFactor:1)
          *(attacker?1/(1+Math.Max(0,distanceLy)/o.DistanceScaleLy):1)*(military?o.MilitaryFactor:1);
    /// <summary>+1 A, −1 B, 0 tie; deterministic from (system, tick, pair) like BgsModel.Unit.</summary>
    public static int Battle(double sa,double sb,ulong address,long tick,string a,string b,FactionWarOptions o)
    {
        var total=sa+sb;
        if(!(total>0))return 0;
        if(Math.Abs(sa-sb)/total<o.TieBand&&BgsModel.Unit(address,tick,"fw-tie|"+a+"|"+b)<o.TieChance)return 0;
        return BgsModel.Unit(address,tick,"fw-battle|"+a+"|"+b)<sa/total?1:-1;
    }
    public static double WinChance(double self,double other)=>self+other>0?self/(self+other):0.5;
}

/// <summary>6.4 / 6.3 / 6.6.2 pay rules (FW-R5, FW-R14, FW-R16).</summary>
public static class WarPay
{
    /// <summary>M = clamp(1 + 0.6·(−position) + 0.4·stakeShare + 0.2·loserInWindDown, 0.7, 1.8); 1.0 at the debt floor.</summary>
    public static double Multiplier(int wonSelf,int wonEnemy,int fought,double stakeShare,bool loserInWindDown,bool atDebtFloor,FactionWarOptions o)
    {
        if(atDebtFloor)return 1.0;
        var position=(wonSelf-wonEnemy)/(double)Math.Max(1,fought);
        return Math.Clamp(1+o.PayPosition*-position+o.PayStake*Math.Clamp(stakeShare,0,1)+o.PayLoser*(loserInWindDown?1:0),o.PayMinimum,o.PayMaximum);
    }
    /// <summary>The covert stage-0 band 2.0 + (M − 0.7)/1.1 (2.0 to 3.0), its own cap (Q3).</summary>
    public static double CovertCombined(double m,double premium,FactionWarOptions o)=>Math.Min(o.CovertCap,Covert(m,o)*premium);
    public static double Covert(double m,FactionWarOptions o)=>o.CovertBase+(m-o.PayMinimum)/(o.PayMaximum-o.PayMinimum);
    /// <summary>The combined factor over the family's normal reward: stage × WarPay (or the covert band) × other premiums, capped at 3.0.</summary>
    public static double Combined(double stageFactor,double m,double premium,FactionWarOptions o)=>Math.Min(o.WarCap,stageFactor*m*premium);
    /// <summary>6.6.2 foothold pay F = 2.5 + 1.5·calm, times other premiums, capped at 4.0.</summary>
    public static double Foothold(double calm,double premium,FactionWarOptions o)=>Math.Min(o.FootholdCap,(o.FootholdBase+o.FootholdCalm*Math.Clamp(calm,0,1))*premium);
    /// <summary>6.4 daily mission budget B_m = max(0.15 × income, 100 MCr).</summary>
    public static double Budget(double income,FactionWarOptions o)=>Math.Max(o.MissionBudgetShare*Math.Max(0,income),o.MissionBudgetMinimum);
    /// <summary>6.4 / Q4 offer count factor: above B_m half, from stop × B_m none.</summary>
    public static double OfferFactor(double paidToday,double budget,double stop=2)=>paidToday>=stop*budget-1e-9?0:paidToday>budget?0.5:1;
    /// <summary>Q4: the largest single reward a faction pays (a share of its daily income).</summary>
    public static double RewardCap(double income,FactionWarOptions o)=>o.MissionRewardShare*Math.Max(0,income);
    /// <summary>Q4: the most one faction pays in war rewards in a day.</summary>
    public static double DailyCap(double income,FactionWarOptions o)=>o.MissionBudgetStop*Budget(income,o);

    /// <summary>6.3 stage family multipliers of one stage (<see cref="FactionWarOptions.Families"/>).</summary>
    public static IEnumerable<(string Family,double Factor,bool Covert,bool Planetary)> Families(int stage,FactionWarOptions o)
        =>o.Families.Where(f=>f.Stage==Math.Clamp(stage,0,3)).Select(f=>(f.Family,f.Factor,f.Covert,f.Planetary));
    /// <summary>The other premium of an offer from a uniform draw (harness offer stream).</summary>
    public static double Premium(double unit,bool planetary,FactionWarOptions o)
    {
        var factor=o.Premiums[^1].Factor;double acc=0;
        foreach(var (share,value) in o.Premiums){acc+=share;if(unit<acc){factor=value;break;}}
        return factor*(planetary?o.PlanetaryPremium:1);
    }
}
