namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Host switches of the event director, read from server.json <c>online.director</c> (docs/EVENT-DIRECTOR-SPEC.md section 7). Deliberately not an EDO_*
/// variable (see <see cref="EconomySettings"/>). Absent block or member = off. Each switch is independent, and with every switch off the served documents,
/// markets and boards are byte-identical to a build without the director.
/// </summary>
/// <param name="Enabled">Generate events (phase 1). Without it nothing else below is read.</param>
/// <param name="Markets">Market shocks (phase 2, the factor in <see cref="MarketModel.Equilibrium"/>). Needs its live test before any default on.</param>
/// <param name="States">Events may set faction states from the owner's list (lever L6/L9, not live-tested: owner decision 10). Needs <paramref name="Markets"/> and
/// <c>online.economy.liveStates</c>; otherwise the event is a pure market shock.</param>
/// <param name="News">Local News, GalNet and <c>/events</c> (phase 3).</param>
/// <param name="DevCommands"><c>/director</c>: preview, status, spawn, end (Administrator accounts only).</param>
/// <param name="Seed">The director's own seed (S1), independent of the state schedule. A new seed is a new event history.</param>
/// <param name="Realised">The near-commander layer (phase 4): events placed around active commanders, player relief, twists, written to <c>state.json</c>. Needs <paramref name="Enabled"/> and <paramref name="Markets"/>.</param>
/// <param name="Missions">Event missions (phase 5): extra board offers for a realised event near the commander. Needs <paramref name="Realised"/> (which needs <paramref name="Enabled"/> and <paramref name="Markets"/>); off leaves every board byte-identical.</param>
public sealed record DirectorSettings(bool Enabled=false,bool Markets=false,bool States=false,bool News=false,bool DevCommands=false,ulong Seed=0,bool Realised=false,bool Missions=false);

/// <summary>Tuning of the director (spec section 7). Every member is POLICY unless it says otherwise. The refusal of out-of-range values is <see cref="Validate"/>.</summary>
public sealed record DirectorOptions
{
    public static DirectorOptions Default{get;}=new();
    public ulong Seed{get;init;}
    public int CellLy{get;init;}=50;
    /// <summary>
    /// S2: raw candidates per cell per day. Tuned in the simulator against the owner's targets (decision 1: 3 to 4 accepted events a day within 50 ly of a bubble commander);
    /// the spec's 0.8 is the raw rate that gives them only without suppression.
    /// </summary>
    public double BaseRatePerDay{get;init;}=1.3;
    public double MoodSigma{get;init;}=0.8;
    public int MoodPeriodDaysMin{get;init;}=2;
    public int MoodPeriodDaysMax{get;init;}=10;
    /// <summary>S3: severity = min(1, s0 · u^(−1/α)).</summary>
    public double SeverityFloor{get;init;}=0.08;
    public double TailAlpha{get;init;}=1.8;
    public double NotableCut{get;init;}=0.3;
    public double MajorCut{get;init;}=0.6;
    public double CrisisCut{get;init;}=0.9;
    /// <summary>S10: budget cost by tier (minor, notable, major, crisis).</summary>
    public IReadOnlyList<int> TierCost{get;init;}=[1,3,8,20];
    /// <summary>
    /// S10: a raw candidate is suppressed when the raw cost of the 24 hours before it (itself excluded) has reached this budget. As built (POLICY deviation from spec 3.2):
    /// the spec counted the candidate's own cost, so a major (8) or a crisis (20) alone would exceed the budget and never fire. The budget is 8, not the spec's 4 (TBD calibration): tuned in the simulator.
    /// </summary>
    public int CellBudgetPerDay{get;init;}=8;
    /// <summary>
    /// S10: a raw candidate is suppressed when this many raw candidates of its cell are running at its onset. As built (POLICY deviation from spec 3.2, 3 at most): at the
    /// owner's rate a cell holds about 3 raw events on average, so a limit of 3 caps the accepted rate at less than half of the target. 20 only trims mood bursts.
    /// </summary>
    public int MaxBackgroundPerCell{get;init;}=20;
    /// <summary>
    /// A raw candidate is suppressed when its system had a raw candidate in the last <see cref="SystemCooldownDays"/>, or one of the same kind in the last
    /// <see cref="SameKindCooldownDays"/>. As built (POLICY deviation from spec 3.2, 7 days for any kind): most cells hold few systems, and 7 days on every kind suppressed
    /// about three quarters of all raw candidates and could not reach the owner's rate at any base rate.
    /// </summary>
    public int SystemCooldownDays{get;init;}=3;
    public int SameKindCooldownDays{get;init;}=7;
    public int RumourLeadHoursMin{get;init;}=2;
    public int RumourLeadHoursMax{get;init;}=12;
    /// <summary>Owner decision 2: the share of rumours that are false (the event never comes).</summary>
    public double FalseRumourShare{get;init;}=0.25;
    /// <summary>4.1: reach and fall-off of a region-scope shock.</summary>
    public double SpreadLy{get;init;}=20;
    public double SpreadStrength{get;init;}=0.5;
    /// <summary>6.3: the fairness clamps of a market row (owner decision 3: a direct price move stays within ×2.5 until the flow layer's threshold pricing exists).</summary>
    public double SupplyMin{get;init;}=0.15;
    public double SupplyMax{get;init;}=4;
    public double DemandMin{get;init;}=0.25;
    public double DemandMax{get;init;}=5;
    public double PriceMin{get;init;}=0.6;
    public double PriceMax{get;init;}=2.5;
    /// <summary>6.3: state × event on any row stays within this factor of the snapshot row, both ways.</summary>
    public double CombinedMax{get;init;}=12;
    /// <summary>4.6: Local News reach and the news budget.</summary>
    public double NewsRegionLy{get;init;}=20;
    public double NewsRadiusLy{get;init;}=200;
    public int GalnetPerDay{get;init;}=2;
    public int MaxLogEntries{get;init;}=32;
    /// <summary>The recovering phase listed after a state-borne event (hours; the schedule's three ticks).</summary>
    public int RecoveringHours{get;init;}=72;
    /// <summary>S7: near-commander draws per anchor cell per day, the ring shares (the commander's system, up to <see cref="FocusNearLy"/>, up to <see cref="FocusRadiusLy"/>; owner decision 2) and how recent an account's activity must be.</summary>
    public double FocusRatePerDay{get;init;}=1.5;
    public double FocusRingHere{get;init;}=0.1;
    public double FocusRingNear{get;init;}=0.6;
    public double FocusNearLy{get;init;}=30;
    public double FocusRadiusLy{get;init;}=60;
    public int FocusActiveHours{get;init;}=2;
    /// <summary>S10: the realised budget of a cell = <see cref="CellBudgetPerDay"/> × this.</summary>
    public double FocusBudgetBonus{get;init;}=1.5;
    /// <summary>6.4: at most one notable-or-bigger realised event within this distance of a commander per <see cref="NotablePaceHours"/>, one major-or-bigger per <see cref="MajorPaceHours"/>, and the commander's own system at most once per <see cref="HerePaceHours"/>.</summary>
    public double PaceRadiusLy{get;init;}=60;
    public int NotablePaceHours{get;init;}=12;
    public int MajorPaceHours{get;init;}=72;
    public int HerePaceHours{get;init;}=24;
    /// <summary>S8: a stored event twists at most once, at most this many steps from its root.</summary>
    public int ChainDepthMax{get;init;}=2;
    /// <summary>Owner decision 6: the relief share that ends an event, and the relief target (spec 7, tonnes): clamp(deficit × factor, min × tier scale, max × tier scale).</summary>
    public double ResolveShare{get;init;}=0.6;
    public double GapFactor{get;init;}=0.25;
    public int GapMin{get;init;}=200;
    public int GapMax{get;init;}=5000;
    /// <summary>5.2: the bounds of the stored layer.</summary>
    public int MaxRealised{get;init;}=48;
    public int HistoryRing{get;init;}=64;
    /// <summary>The event missions' board pass (phase 5, <c>NativeDirectorPass</c>); runs after every other pass (20 is the long-range expedition, 28 and up are the next mission batch).</summary>
    public const int EventMissionPass=32;
    /// <summary>Spec 7: the relief target of a mission hand-in in kills, by tier; a hand-in's share of it counts as that share of the event's tonnes target.</summary>
    public IReadOnlyList<int> MissionKillGap{get;init;}=[6,12,24,40];
    /// <summary>POLICY: an event assassination or salvage counts as this many kills of <see cref="MissionKillGap"/>.</summary>
    public int MissionTargetKills{get;init;}=3;
    internal void Validate()
    {
        static bool Positive(double value)=>double.IsFinite(value)&&value>0;
        if(CellLy is <10 or >200||!Positive(BaseRatePerDay)||BaseRatePerDay>24||!double.IsFinite(MoodSigma)||MoodSigma is <0 or >2||MoodPeriodDaysMin<1||MoodPeriodDaysMax<MoodPeriodDaysMin||MoodPeriodDaysMax>30
            ||!Positive(SeverityFloor)||SeverityFloor>=NotableCut||!double.IsFinite(TailAlpha)||TailAlpha<=1||TailAlpha>10||NotableCut>=MajorCut||MajorCut>=CrisisCut||CrisisCut>1
            ||TierCost.Count!=4||TierCost.Any(cost=>cost<1)||CellBudgetPerDay<1||MaxBackgroundPerCell<1||SystemCooldownDays is <0 or >14||SameKindCooldownDays<SystemCooldownDays||SameKindCooldownDays>14
            ||RumourLeadHoursMin<1||RumourLeadHoursMax<RumourLeadHoursMin||!double.IsFinite(FalseRumourShare)||FalseRumourShare is <0 or >1
            ||!Positive(SpreadLy)||!double.IsFinite(SpreadStrength)||SpreadStrength is <0 or >1||SupplyMin<=0||SupplyMax<1||DemandMin<=0||DemandMax<1
            ||PriceMin<=0||PriceMin>1||PriceMax<1||PriceMax>2.5||CombinedMax is <1 or >12||NewsRegionLy<0||NewsRadiusLy<=0||GalnetPerDay is <0 or >2||MaxLogEntries<0||RecoveringHours<0
            ||!Positive(FocusRatePerDay)||FocusRatePerDay>24||!double.IsFinite(FocusRingHere)||FocusRingHere is <0 or >1||!double.IsFinite(FocusRingNear)||FocusRingNear is <0 or >1||FocusRingHere+FocusRingNear>1
            ||!Positive(FocusNearLy)||FocusRadiusLy<FocusNearLy||FocusRadiusLy>200||FocusActiveHours is <1 or >48||!Positive(FocusBudgetBonus)||!Positive(PaceRadiusLy)||NotablePaceHours<0||MajorPaceHours<0||HerePaceHours<0
            ||ChainDepthMax is <0 or >8||!double.IsFinite(ResolveShare)||ResolveShare is <=0 or >1||!Positive(GapFactor)||GapMin<1||GapMax<GapMin||MaxRealised is <1 or >256||HistoryRing is <0 or >1024||MissionKillGap.Count!=4||MissionKillGap.Any(gap=>gap<1)||MissionTargetKills<1)
            throw new ArgumentException("Invalid director options.");
    }
}
