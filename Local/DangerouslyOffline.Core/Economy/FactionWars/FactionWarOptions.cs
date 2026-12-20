namespace DangerouslyOffline.Core.Economy.FactionWars;

/// <summary>
/// Every constant of the faction-wars design (docs/faction-wars/SPEC-2026-11-20.md, sections 6.1 to 6.8). Owner decisions (FW-D16..FW-D21) are
/// fixed rules; the numbers marked "proposal" are maintainer proposals the harness tunes (spec section 11 records every change).
/// </summary>
public sealed record FactionWarOptions
{
    public static FactionWarOptions Default{get;}=new();

    // ---------------------------------------------------------------- 6.1 stage machine
    /// <summary>6.1: stage 0 Preparation lasts this many ticks (served "pending").</summary>
    public int PreparationTicks{get;init;}=1;
    /// <summary>6.1: Opening lasts 2 to 3 days (owner FW-D3); the decision is checked at the end of these days.</summary>
    public int OpeningMinDays{get;init;}=2;
    public int OpeningMaxDays{get;init;}=3;
    /// <summary>6.1: θ_open; a side decides the opening when its score reaches it and is at least <see cref="OpeningRatio"/> times the other's.</summary>
    public double OpeningThreshold{get;init;}=12;
    public double OpeningRatio{get;init;}=2;
    /// <summary>6.1: undecided after day 2 when neither side holds this share of the combined opening score (else a third day).</summary>
    public double OpeningLeadShare{get;init;}=0.6;
    /// <summary>6.1 opening score: per ship war kill, per completed war mission (the side's CombatMissions bucket), the background day winner.</summary>
    public double OpeningKill{get;init;}=1;
    public double OpeningMission{get;init;}=0.5;
    public double OpeningBackground{get;init;}=3;
    /// <summary>6.1: Escalation lasts 2 to 3 days; from its second day the war ends at <see cref="WinDays"/> won days (opening days count).</summary>
    public int EscalationMinDays{get;init;}=2;
    public int EscalationMaxDays{get;init;}=3;
    public int WinDays{get;init;}=4;
    /// <summary>6.1: Wind-down (served "recovering") lasts this many ticks (ConflictRecoveringTicks 1 → 2 under the switch).</summary>
    public int WindDownTicks{get;init;}=2;
    /// <summary>Q9 (FW-D39): a won ground zone counts this much opening score (an incident start opens the stake settlement from Opening day 1).</summary>
    public double OpeningGroundZone{get;init;}=4;
    /// <summary>Owner FW-D38: scales every cause's incident chance (the share of incident starts; tuned so on-foot fights near the hubs never run dry).</summary>
    public double IncidentScale{get;init;}=1.5;
    /// <summary>Owner FW-D38/FW-D40: news of the stories (server switch) and of decisive commanders (server switch; a commander can also opt out).</summary>
    public bool StoryNews{get;init;}=true;
    public bool HeroNews{get;init;}=true;
    /// <summary>FW-D40: a commander is decisive with at least this share of the side's score (and <see cref="HeroMinimum"/> points).</summary>
    public double HeroShare{get;init;}=0.6;
    public double HeroMinimum{get;init;}=3.0;
    /// <summary>FW-D40: a commander is named at most once in this many days (rare, so it feels special).</summary>
    public int HeroCooldownDays{get;init;}=10;
    /// <summary>6.1 war day primary: + this per war mission and + <see cref="DayBackground"/> to the background battle's day winner.</summary>
    public double DayMission{get;init;}=0.15;
    public double DayBackground{get;init;}=0.5;
    /// <summary>6.1 (owner FW-D21): a repelled attacker loses this influence to the defender and sinks <see cref="RepelPenaltyDays"/> days of opening upkeep.</summary>
    public double RepelSwing{get;init;}=0.015;
    public double RepelPenaltyDays{get;init;}=3;

    // ---------------------------------------------------------------- 6.2 background battle
    /// <summary>6.2: S = c^exponent × home × distance × military.</summary>
    public double StrengthExponent{get;init;}=0.45;
    /// <summary>6.6 (coordinator Q2, FW-D36): the exponent of the strengths a faction uses to estimate P_win when it chooses a target (the daily battle
    /// uses <see cref="StrengthExponent"/>): factions judge by the spec's 0.7, the battle itself is closer.</summary>
    public double UtilityStrengthExponent{get;init;}=0.7;
    public double HomeFactor{get;init;}=1.3;
    public double ControllerFactor{get;init;}=1.15;
    /// <summary>6.2: the attacker's distance factor 1/(1 + d/scale), d from its nearest owned asset.</summary>
    public double DistanceScaleLy{get;init;}=40;
    public double MilitaryFactor{get;init;}=1.1;
    /// <summary>6.2: a day is a tie with <see cref="TieChance"/> when |S_A − S_B|/(S_A + S_B) is below this band.</summary>
    public double TieBand{get;init;}=0.4;
    public double TieChance{get;init;}=0.6;
    /// <summary>7 "Both sides broke": the background battle uses this commitment for a broke side (no division by zero).</summary>
    public double BrokeCommitment{get;init;}=0.1;

    // ---------------------------------------------------------------- 6.3 escalation ramp and pay table
    /// <summary>6.3 stage pay table: per stage the families with their multiplier over the family's normal reward; covert rows use the covert band
    /// (2.0 + (M − 0.7)/1.1) instead of factor × M; planetary rows carry the existing planetary premium.</summary>
    public IReadOnlyList<(int Stage,string Family,double Factor,bool Covert,bool Planetary)> Families{get;init;}=
    [
        (0,"soldiers",1.3,false,false),(0,"covert",0,true,false),(0,"stockpile",1.3,false,false),
        (1,"massacre",1.15,false,false),(1,"support",1.2,false,false),(1,"covert",1.5,false,false),
        (2,"ground",1.4,false,true),(2,"wing",1.3,false,false),(2,"planet-delivery",1.5,false,true),(2,"evacuation",1.4,false,false),
        (3,"wounded",1.5,false,false),(3,"medicines",1.6,false,false),(3,"weapons-parts",1.4,false,false),
    ];
    /// <summary>6.3 other premiums of the modelled offer stream (harness only; "far station up to 2, scarcity"): shares and factors; planetary 1.3.</summary>
    public IReadOnlyList<(double Share,double Factor)> Premiums{get;init;}=[(0.6,1.0),(0.25,1.15),(0.15,1.4)];
    public double PlanetaryPremium{get;init;}=1.3;
    /// <summary>6.3 (FW-D24, proposal): a day is "really fought" when the combined primary score reaches this.</summary>
    public double HotMinPrimary{get;init;}=0.0;
    /// <summary>6.3: the escalation day at whose end a level war is forced hot when it was not hot yet.</summary>
    public int HotForcedDay{get;init;}=2;
    /// <summary>Round 3 (FW-D42 Q5): a war whose won-days gap after its first Escalation day is at least this is one-sided and never reaches the hottest point.</summary>
    public int OneSidedGap{get;init;}=2;

    // ---------------------------------------------------------------- 6.4 wealth, income and spending
    /// <summary>6.4: W_pop = scale × log10(max(population, min)) − offset.</summary>
    public double PopulationScale{get;init;}=300;
    public double PopulationOffset{get;init;}=900;
    public double PopulationMinimum{get;init;}=1e4;
    /// <summary>6.4: W_trade = factor × weekly turnover (MCr). S2 calibration (FW-R19): 0.01 puts trade at about 20% of W_sys in the median market-heavy
    /// system (top 10% by turnover, pack economy-20261029c); the spec's first guess 0.3 gave 88%.</summary>
    public double TradeFactor{get;init;}=0.01;
    /// <summary>6.4 (FW-D16 scale, proposal): every wealth term is multiplied by this (1 = the spec's numbers). It sets the size of faction money against
    /// pilot pay (the pilot-share rows of section 8) and changes no ratio between factions.</summary>
    public double WealthScale{get;init;}=2.0;
    /// <summary>6.4: A(rank) for station ranks 0..5 (starport, planetary port, outpost, settlement, POI, other).</summary>
    public IReadOnlyList<double> AssetValues{get;init;}=[1500,900,400,100,10,10];
    /// <summary>6.4: I_f = W_sys × (share × assetShare + (1 − share) × influence) × E × N × weariness.</summary>
    public double AssetShareWeight{get;init;}=0.6;
    /// <summary>6.4 N: an asset captured within this many days counts at <see cref="IntegrationFactor"/> of its A for its new owner.</summary>
    public int IntegrationDays{get;init;}=7;
    public double IntegrationFactor{get;init;}=0.5;
    /// <summary>6.4 weariness: +1 per active war day, +3 per draw, −0.5 per peace day; income × (1 − min(max, slope × W)).</summary>
    public double WearinessPerWarDay{get;init;}=1;
    public double WearinessPerDraw{get;init;}=3;
    public double WearinessPeaceDecay{get;init;}=0.5;
    public double WearinessIncomeSlope{get;init;}=0.02;
    public double WearinessIncomeMax{get;init;}=0.3;
    /// <summary>6.4 upkeep per front and day as a share of the contested system's W_sys, by stage 0..3.</summary>
    public IReadOnlyList<double> Upkeep{get;init;}=[0.05,0.10,0.20,0.05];
    /// <summary>6.4 daily commitment c = r × max(T, 0) / fronts: normal, leading by <see cref="LeadDays"/>+ won days, desperate.</summary>
    public double CommitNormal{get;init;}=0.15;
    public double CommitLeading{get;init;}=0.08;
    public double CommitDesperate{get;init;}=0.35;
    public int LeadDays{get;init;}=2;
    /// <summary>6.4 treasury: start at this many days of income, cap at <see cref="TreasuryCapDays"/>.</summary>
    public double TreasuryStartDays{get;init;}=10;
    public double TreasuryCapDays{get;init;}=30;
    /// <summary>6.4 (proposal): extra intervention utility while the treasury sits at its cap ("the surplus raises intervention utility").</summary>
    public double CapUtilityBonus{get;init;}=0.25;
    /// <summary>6.4 debt: floor −days × income, interest per day, share of income that repays debt first.</summary>
    public double DebtFloorDays{get;init;}=10;
    public double DebtInterest{get;init;}=0.01;
    public double DebtRepayShare{get;init;}=0.5;
    /// <summary>6.4 WarPay: M = clamp(1 + position·(−position) + stake·stakeShare + loser·loserInWindDown, min, max).</summary>
    public double PayPosition{get;init;}=0.3;
    public double PayStake{get;init;}=0.2;
    public double PayLoser{get;init;}=0.2;
    public double PayMinimum{get;init;}=0.7;
    public double PayMaximum{get;init;}=1.8;
    /// <summary>6.4: the covert stage-0 band 2.0 + (M − 0.7)/1.1.</summary>
    public double CovertBase{get;init;}=2.0;
    /// <summary>6.3 war cap of the combined factor; 6.6.2 foothold factor 2.5 + 1.5 × calm with its own cap.</summary>
    public double WarCap{get;init;}=2.6;
    /// <summary>Coordinator Q3 (FW-D36): the covert preparation band keeps its own cap (×2 to ×3); the foothold band its 4.0.</summary>
    public double CovertCap{get;init;}=3.0;
    public double FootholdBase{get;init;}=2.5;
    public double FootholdCalm{get;init;}=1.5;
    public double FootholdCap{get;init;}=4.0;
    /// <summary>6.4 daily mission budget B_m = max(share × income, minimum) MCr. Coordinator Q4 (owner rule "real resources", FW-D36): one reward is
    /// at most <see cref="MissionRewardShare"/> of the giver's daily income; above B_m its offers halve; at <see cref="MissionBudgetStop"/> × B_m it posts
    /// no more paid war offers that day (a small faction offers fewer and smaller missions instead of paying a large share of its income).</summary>
    public double MissionBudgetShare{get;init;}=0.04;
    public double MissionBudgetMinimum{get;init;}=0;
    public double MissionRewardShare{get;init;}=0.05;
    public double MissionBudgetStop{get;init;}=2;

    // ---------------------------------------------------------------- 6.5 counterweights
    /// <summary>6.5 rule 1: maxFronts = clamp(1 + floor(log2(1 + income/scale)), 1, max).</summary>
    public double FrontIncomeScale{get;init;}=1000;
    public int MaximumFronts{get;init;}=5;
    /// <summary>6.5 rule 7: the loser of a decided war gets this extra utility against the winner for <see cref="RevancheDays"/> days.</summary>
    public double RevancheBonus{get;init;}=0.2;
    public int RevancheDays{get;init;}=60;

    // ---------------------------------------------------------------- 6.6 intervention
    /// <summary>6.6 gate: treasury at least this many days of the target system's opening upkeep.</summary>
    public double TargetUpkeepDays{get;init;}=3;
    /// <summary>6.6 utility: I_target × horizon × P_win − C_war, C_war = expected upkeep (days of W_sys) + commitment over <see cref="CostCommitDays"/> days.</summary>
    public double UtilityHorizonDays{get;init;}=45;
    public double ExpectedUpkeepDays{get;init;}=0.7;
    public double CostCommitDays{get;init;}=5;
    public double UtilityThreshold{get;init;}=1.0;
    public double UtilityDistanceLy{get;init;}=20;
    public double RelationHostile{get;init;}=1.5;
    public double CalmPull{get;init;}=2;
    public double WearinessUtility{get;init;}=0.05;
    public double NativeHomePenalty{get;init;}=2;
    /// <summary>6.6 character: authoritarian offence, social offence and defence commitment, corporate port bonus, criminal offence.</summary>
    public double AuthoritarianOffence{get;init;}=1.3;
    public double SocialOffence{get;init;}=0.7;
    public double SocialDefence{get;init;}=1.2;
    public double CorporatePorts{get;init;}=1.5;
    public double CriminalOffence{get;init;}=1.2;
    /// <summary>6.6: intervention range from the attacker's nearest owned asset.</summary>
    public double RangeLy{get;init;}=20;
    /// <summary>BgsModel caps (16 conflicts per system, 7 factions, 7% to fight).</summary>
    public int MaximumConflicts{get;init;}=16;
    public int MaximumFactions{get;init;}=7;
    public double ConflictMinimum{get;init;}=0.07;

    /// <summary>6.6 (maintainer FW-D33): a declared war sets both influences equal for the served document; at its end the pair gets back its pre-war split.</summary>
    public bool RestoreDeclaredInfluence{get;init;}=true;

    // ---------------------------------------------------------------- 6.6.1 relations
    /// <summary>6.6.1 (FW-D22, proposal): allied at R ≥ this, hostile at R ≤ <see cref="HostileAt"/>; an ally adds this share of its commitment capacity.</summary>
    public int AlliedAt{get;init;}=2;
    public int HostileAt{get;init;}=-3;
    public double AllySupport{get;init;}=0.25;

    /// <summary>6.6.1 dynamic part (owner FW-D27; numbers maintainer FW-D30): opponents of a concluded war drift apart (draw: half), supporters of a side and
    /// factions sharing the loser as an enemy drift closer; the dynamic part decays toward 0 with this half-life and stays within ±max.</summary>
    public double DynamicHalfLifeDays{get;init;}=30;
    public double DynamicMaximum{get;init;}=2.5;
    public double DynamicOpponents{get;init;}=-1.0;
    public double DynamicDrawOpponents{get;init;}=-0.5;
    public double DynamicSupporters{get;init;}=0.5;
    public double DynamicSharedEnemy{get;init;}=0.25;

    // ---------------------------------------------------------------- 6.10 controller effects (owner FW-D28; numbers maintainer FW-D31)
    /// <summary>Security (0 anarchy .. 3 high): each lawful family pulls its system toward the pack level plus this offset; anarchic controllers toward
    /// the absolute <see cref="SecurityAnarchic"/>; daily share of the gap; loss per war day. Calibration: the pack's security is 1.5 on average under
    /// every lawful family (economy-20261029c), so offsets, not absolute targets.</summary>
    public double SecurityDemocratic{get;init;}=0.0;
    public double SecurityCorporate{get;init;}=-0.3;
    public double SecurityAuthoritarian{get;init;}=0.5;
    public double SecurityAnarchic{get;init;}=0.0;
    public double SecurityUnknown{get;init;}=0.0;
    public double SecurityRate{get;init;}=0.05;
    public double WarSecurityLoss{get;init;}=0.05;
    /// <summary>Prosperity (× W_sys) each family pulls its system toward; daily share of the gap; loss per war day; bounds.</summary>
    public double ProsperityDemocratic{get;init;}=1.20;
    public double ProsperityCorporate{get;init;}=1.25;
    public double ProsperityAuthoritarian{get;init;}=1.05;
    public double ProsperityAnarchic{get;init;}=0.45;
    public double ProsperityUnknown{get;init;}=1.0;
    public double ProsperityRate{get;init;}=0.02;
    public double WarProsperityLoss{get;init;}=0.003;
    public double ProsperityMinimum{get;init;}=0.3;
    public double ProsperityMaximum{get;init;}=1.3;
    /// <summary>A controller younger than this many days lowers the target by the penalty; security below 1 lowers it by penalty × (1 − security).</summary>
    public int NewControllerDays{get;init;}=30;
    public double NewControllerPenalty{get;init;}=0.10;
    public double LowSecurityPenalty{get;init;}=0.15;
    /// <summary>Ruined below this prosperity, recovered at or above <see cref="RecoverAbove"/>.</summary>
    public double RuinBelow{get;init;}=0.6;
    public double RecoverAbove{get;init;}=0.75;
    /// <summary>Liberation: a lawful (non-anarchic) attacker not allied to the controller gets utility × (1 + pull × ruin depth) against the controller's bloc.</summary>
    public double LiberationPull{get;init;}=2.0;

    // ---------------------------------------------------------------- 6.6.2 foothold
    /// <summary>6.6.2 (FW-D23, proposal): calm = min(1, peace days / calmDays) × dominance.</summary>
    public int CalmDays{get;init;}=30;
    /// <summary>6.6.2: only systems at least this calm are foothold targets (a cut to keep the daily pass small; 0 = every system).</summary>
    public double FootholdMinimumCalm{get;init;}=0.75;
    /// <summary>6.6.2: a faction weighs at most this many of the nearest calm or ruined systems within range (bounds the daily pass, like expansions).</summary>
    public int FootholdCandidates{get;init;}=8;
    public int InfiltrationDays{get;init;}=3;
    public double InfiltrationUpkeep{get;init;}=0.05;
    public double ArrivalBase{get;init;}=0.05;
    public double ArrivalPerMission{get;init;}=0.005;
    public double ArrivalCap{get;init;}=0.12;
    /// <summary>6.6.2 stand-in for other commanders: foothold missions completed per infiltration day by nobody in particular, uniform 0..2 × mean.</summary>
    public double FootholdBackgroundMissions{get;init;}=1.5;
    public int FootholdCooldownDays{get;init;}=14;
    /// <summary>Q8/Q11 (FW-D36): new foothold campaigns a day per 1,000 populated systems at most; the calm systems that have waited longest go first;
    /// one outsider starts at most one campaign per <see cref="FootholdOutsiderDays"/>.</summary>
    public double FootholdDailyPer1000{get;init;}=1.0;
    public int FootholdOutsiderDays{get;init;}=7;
    /// <summary>Round 7 (owner FW-D48): a foothold's utility threshold is UtilityThreshold − pull × calm (days of own income; a calm system draws
    /// outsiders even when the war utility judges it a loss); a foothold keeps this share of the war's treasury reserve.</summary>
    public double FootholdThresholdPull{get;init;}=6.0;
    public double FootholdReserveShare{get;init;}=0.25;
    /// <summary>Q7 (FW-D36): an anchor with no war within its radius for this many days gets the best available war declared there.</summary>
    public int AnchorQuietDays{get;init;}=2;
    /// <summary>Round 3 (FW-D42 Q1): every anchor keeps at least one on-foot war within this radius at all times (an incident war, or an ongoing war
    /// turned into a ground fight at its stake settlement).</summary>
    public double AnchorGroundLy{get;init;}=20;
    /// <summary>Round 4 (FW-D43): when no valid pair exists within <see cref="AnchorGroundLy"/>, the anchor rule searches up to this radius (the mercenary taxi range).</summary>
    public double AnchorFallbackLy{get;init;}=30;

    // ---------------------------------------------------------------- 6.7 draws, cooldowns, occupation
    public double DrawNudge{get;init;}=0.01;
    /// <summary>Pair cooldown after a decided war / a draw (round 3, FW-D42 Q1: 30/40 → 14/21).</summary>
    public int CooldownDecidedDays{get;init;}=14;
    public int CooldownDrawDays{get;init;}=21;
    /// <summary>Round 4 (FW-D43): a pair that fought in a system within this many days gets <see cref="PairRecentPenalty"/> off its target-choice utility.</summary>
    public int PairMemoryDays{get;init;}=30;
    public double PairRecentPenalty{get;init;}=0.5;
    /// <summary>6.7 occupation (FW-D25, proposal): a bloc with this share of ΣA occupies; outsiders lose fixed + rate × influence a day.</summary>
    public double OccupationShare{get;init;}=0.75;
    public double OccupationFixed{get;init;}=0.003;
    public double OccupationRate{get;init;}=0.05;
    public int OccupationAssetDays{get;init;}=3;
    /// <summary>Round 3 (FW-D42 Q3): a faction locked in a war or civil war is pushed out at this share of the normal influence loss (no asset moves while at war).</summary>
    public double OccupationAtWar{get;init;}=0.5;

    // ---------------------------------------------------------------- 3 stored-state bounds
    public int MaximumRecords{get;init;}=4096;
    public int MaximumCooldowns{get;init;}=4096;
    public int MaximumStrategicWars{get;init;}=2048;
    public int MaximumOwnerDeltas{get;init;}=8192;
    public int PruneIdleDays{get;init;}=30;

    /// <summary>A(rank) of 6.4 (unknown ranks count as POI).</summary>
    public double Asset(int rank)=>rank>=0&&rank<AssetValues.Count?AssetValues[rank]:AssetValues[^1];
}
