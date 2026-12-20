using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Background simulation parameters (testing_tools/living-world/backend/BGS.md lists every row with its EVIDENCE / PUBLIC / POLICY label).
/// Influence values are fractions (0.07 = 7%); "Pp" values are percentage points.
/// </summary>
public sealed record BgsOptions
{
    /// <summary>EVIDENCE: state transitions per hour 16 h, 17 h, ... 02 h UTC (317, 620, 685, 558, 476, 415, 279, 228, 194, 178, 73); declared before Default (static initializers run in order).</summary>
    public static readonly IReadOnlyList<int> DefaultTickHourWeights=[317,620,685,558,476,415,279,228,194,178,73];
    public static BgsOptions Default{get;}=new();
    /// <summary>
    /// Tick window: each system ticks once a day at start + a deterministic per-system offset inside the window. EVIDENCE (docs/ECONOMY-CALIBRATION.md
    /// section 2d, EDDN 2026-11-01..08, 4,075 state transitions with a window under 3 h): the official tick runs 16:00-02:59 UTC and peaks at 17-19
    /// UTC; the offsets follow <see cref="TickHourWeights"/> (transitions per hour from 16 h) and are uniform inside each hour. Before 2026-11-08:
    /// 01:50-05:00 UTC, uniform. EDO_BGS_TICK (NativeBgsServices.ParseWindow) sets a window that is uniform again.
    /// </summary>
    public int TickStartSeconds{get;init;}=57_600;
    public int TickWindowSeconds{get;init;}=39_600;
    /// <summary>Weights of the window's hours (one per started hour; null: uniform over the window).</summary>
    public IReadOnlyList<int>? TickHourWeights{get;init;}=DefaultTickHourWeights;
    /// <summary>POLICY: at most this many missed ticks are simulated when a system is advanced; older missed days are skipped (frozen).</summary>
    public int CatchUpTicks{get;init;}=14;
    /// <summary>EVIDENCE: influence floor 1.0%.</summary>
    public double Floor{get;init;}=0.01;
    /// <summary>EVIDENCE: no faction in a conflict was below 7.1%; both sides must be at or above 7.0% (Doncaster, PUBLIC).</summary>
    public double ConflictMinimum{get;init;}=0.07;
    /// <summary>POLICY: two factions this close (0.1 pp) count as touching, like a crossing within the tick.</summary>
    public double ConflictTouch{get;init;}=0.001;
    /// <summary>EVIDENCE + PUBLIC: a non-native faction below 2.5% retreats.</summary>
    public double RetreatBelow{get;init;}=0.025;
    /// <summary>PUBLIC (consistent with EVIDENCE §9c): above 75% a faction expands and loses 15% at the end.</summary>
    public double ExpansionAbove{get;init;}=0.75;
    public double ExpansionTax{get;init;}=0.15;
    /// <summary>POLICY: influence an expanding faction arrives with in its target system; target search radius (PUBLIC 20 ly).</summary>
    public double ExpansionArrival{get;init;}=0.05;
    public double ExpansionRangeLy{get;init;}=20;
    /// <summary>EVIDENCE first to 4 won days, at most 7; PUBLIC 1 day pending and 1 day recovering.</summary>
    public int ConflictPendingTicks{get;init;}=1;
    public int ConflictMaxDays{get;init;}=7;
    public int ConflictWinDays{get;init;}=4;
    public int ConflictRecoveringTicks{get;init;}=1;
    /// <summary>PUBLIC (sinc 2024 / novaforce): expansion 5 pending, 5–7 active (6 here), recovering 2; retreat 1 pending, 6 active, 1 recovering.</summary>
    public int ExpansionPendingTicks{get;init;}=5;
    public int ExpansionActiveTicks{get;init;}=6;
    public int ExpansionRecoveringTicks{get;init;}=2;
    public int RetreatPendingTicks{get;init;}=1;
    public int RetreatActiveTicks{get;init;}=6;
    public int RetreatRecoveringTicks{get;init;}=1;
    /// <summary>PUBLIC, disputed: the winner gains and the loser loses this much after a decided conflict (sinc ±1.5%, Frontier 2019 ±4%).</summary>
    public double PostConflictSwing{get;init;}=0.015;
    /// <summary>POLICY neutral drift of a conflict day (other commanders): each conflict draws an attention p uniform in [0, NeutralDayChance) once;
    /// each active day, with chance p a random side gets <see cref="NeutralDayScore"/> background primary score. Fitted to EVIDENCE §11: ended
    /// conflicts' summed won days are roughly uniform over 0..7 with a bump at 4 (early ends), and 11 of 91 ended with no day won (uniform p: 1/8).</summary>
    public double NeutralDayChance{get;init;}=1.0;
    public double NeutralDayScore{get;init;}=0.5;
    /// <summary>POLICY fitted to EVIDENCE §13c: 74% of presences unchanged per tick; movers draw |Δ| from a lognormal (pp) with median ≈0.56,
    /// q(0.615)=0.8 pp, q(0.96)=4.6 pp, truncated at 12.4 pp; the sign leans back toward the seeded influence (reversion per unit deviation).</summary>
    public double DriftUnchanged{get;init;}=0.74;
    public double DriftMu{get;init;}=-0.573;
    public double DriftSigma{get;init;}=1.199;
    public double DriftMaxPp{get;init;}=12.4;
    public double DriftReversion{get;init;}=2.5;
    /// <summary>POLICY: percentage points of influence per community-model point (after the population factor); daily player move cap (EVIDENCE max 12.4 pp).</summary>
    public double PointPp{get;init;}=1.0;
    public double MaxDailyPp{get;init;}=12.4;
    /// <summary>POLICY: persisted systems (least recently seen evicted first).</summary>
    public int MaximumSystems{get;init;}=1024;
    /// <summary>POLICY (ONF-20, owner MOD "the mercenary loop"): capture points a side needs at a settlement to hold it. Every ended ground
    /// conflict zone gives its winner 1 point there, and every won war day 1 point at one settlement of the day's loser (<see cref="BgsModel.Point"/>).</summary>
    public int CaptureWins{get;init;}=2;

    internal void Validate()
    {
        if(TickStartSeconds is <0 or >=86400||TickWindowSeconds is <1 or >86400||CatchUpTicks is <1 or >365||MaximumSystems is <1 or >100_000
            ||TickHourWeights is {} weights&&(weights.Count!=(TickWindowSeconds+3599)/3600||weights.Any(weight=>weight<1))
            ||ConflictPendingTicks<1||ConflictMaxDays<1||ConflictWinDays<1||ConflictRecoveringTicks<1||ExpansionPendingTicks<1||ExpansionActiveTicks<1
            ||ExpansionRecoveringTicks<1||RetreatPendingTicks<1||RetreatActiveTicks<1||RetreatRecoveringTicks<1||CaptureWins is <1 or >100
            ||new[]{Floor,ConflictMinimum,ConflictTouch,RetreatBelow,ExpansionAbove,ExpansionTax,ExpansionArrival,PostConflictSwing,NeutralDayChance,DriftUnchanged}
                .Any(v=>!double.IsFinite(v)||v<0||v>1)
            ||!double.IsFinite(DriftMu)||!double.IsFinite(DriftSigma)||DriftSigma<0||!double.IsFinite(DriftMaxPp)||DriftMaxPp<0||!double.IsFinite(PointPp)||PointPp<0
            ||!double.IsFinite(MaxDailyPp)||MaxDailyPp<0||!double.IsFinite(NeutralDayScore)||NeutralDayScore<0||!double.IsFinite(ExpansionRangeLy)||ExpansionRangeLy<=0
            ||!double.IsFinite(DriftReversion)||DriftReversion<0)throw new ArgumentException("Invalid BGS options.");
    }
}

/// <summary>Player effects of one faction in one system since the last tick (credits, mission influence levels, counts).</summary>
public sealed class BgsEffects
{
    [JsonPropertyName("m")]public double Missions{get;set;}
    [JsonPropertyName("cm")]public double CombatMissions{get;set;}
    [JsonPropertyName("mf")]public double Failed{get;set;}
    [JsonPropertyName("b")]public double Bounty{get;set;}
    [JsonPropertyName("bd")]public double Bonds{get;set;}
    [JsonPropertyName("t")]public double Trade{get;set;}
    [JsonPropertyName("tl")]public double TradeLoss{get;set;}
    [JsonPropertyName("x")]public double Exploration{get;set;}
    [JsonPropertyName("k")]public double Murders{get;set;}
    [JsonPropertyName("sm")]public double Smuggling{get;set;}
    [JsonPropertyName("wk")]public double WarKills{get;set;}
    [JsonPropertyName("gk")]public double GroundKills{get;set;}
    /// <summary>Ended ground conflict zones this side won (ONF-20: each scores <see cref="BgsModel.GroundZoneScore"/> primary; the run's kills are not counted).</summary>
    [JsonPropertyName("gz")]public double GroundZones{get;set;}
    /// <summary>Live impact (online.economy.liveImpact): influence levels of the completed missions by direction; omitted unless used.</summary>
    [JsonPropertyName("eu")]public double EconomyUp{get;set;}
    [JsonPropertyName("ed")]public double EconomyDown{get;set;}
    [JsonPropertyName("su")]public double SecurityUp{get;set;}
    [JsonPropertyName("sd")]public double SecurityDown{get;set;}
    /// <summary>The part of <see cref="Smuggling"/> sold by 337337 (4.5) commanders (docs/v2 LAW-AND-DISORDER-RULES.md section 9): an anarchy owner's
    /// security gains from it (<see cref="LiveImpact.Deltas"/>). Influence still reads <see cref="Smuggling"/> alone. Omitted unless used, so a legacy
    /// commander's effects serialize exactly as before.</summary>
    [JsonPropertyName("s45")]public double Smuggling45{get;set;}
    internal IEnumerable<double> Values=>[Missions,CombatMissions,Failed,Bounty,Bonds,Trade,TradeLoss,Exploration,Murders,Smuggling,WarKills,GroundKills,GroundZones,EconomyUp,EconomyDown,SecurityUp,SecurityDown,Smuggling45];
}
/// <summary>What a recorded player action is (see <see cref="BgsModel.Add"/>).</summary>
public enum BgsEffect{Mission,CombatMission,MissionFailed,Bounty,Bond,Trade,TradeLoss,Exploration,Murder,Smuggling,WarKill,GroundKill,GroundZone,EconomyUp,EconomyDown,SecurityUp,SecurityDown,Smuggling45}

public sealed class BgsFaction
{
    [JsonPropertyName("n")]public string Name{get;set;}="";
    [JsonPropertyName("i")]public double Influence{get;set;}
    /// <summary>Influence when the system was seeded (drift reverts toward it).</summary>
    [JsonPropertyName("b")]public double Base{get;set;}
    /// <summary>social, auth, corp or crim (StarsystemDocumentBuilder.FactionType).</summary>
    [JsonPropertyName("e")]public string Ethos{get;set;}="";
    [JsonPropertyName("h")]public bool Native{get;set;}
    [JsonPropertyName("g")]public bool Gone{get;set;}
    [JsonPropertyName("x")]public bool Added{get;set;}
    [JsonPropertyName("gv")]public string Government{get;set;}="";
    [JsonPropertyName("al")]public string Allegiance{get;set;}="";
    /// <summary>Live impact state (online.economy.liveImpact, <see cref="LiveImpact"/>); null, and not written, until the first effect.</summary>
    [JsonPropertyName("lv")]public BgsFactionImpact? Impact{get;set;}
}
/// <summary>A non-carrier market of the system (pack order), its station rank and current owner.</summary>
public sealed class BgsAsset
{
    [JsonPropertyName("m")]public ulong Market{get;set;}
    [JsonPropertyName("r")]public int Rank{get;set;}
    [JsonPropertyName("o")]public string Owner{get;set;}="";
}
public sealed class BgsConflict
{
    [JsonPropertyName("y")]public string Type{get;set;}="";
    [JsonPropertyName("a")]public string A{get;set;}="";
    [JsonPropertyName("b")]public string B{get;set;}="";
    [JsonPropertyName("ph")]public string Phase{get;set;}=BgsModel.Pending;
    [JsonPropertyName("d")]public int Fought{get;set;}
    [JsonPropertyName("wa")]public int WonA{get;set;}
    [JsonPropertyName("wb")]public int WonB{get;set;}
    [JsonPropertyName("ka")]public ulong StakeA{get;set;}
    [JsonPropertyName("kb")]public ulong StakeB{get;set;}
    [JsonPropertyName("w")]public string Winner{get;set;}="";
    [JsonPropertyName("u")]public long Until{get;set;}
    /// <summary>Tick the conflict was triggered or seeded (its neutral-drift attention is drawn from it).</summary>
    [JsonPropertyName("st")]public long Start{get;set;}
    /// <summary>
    /// When the simulation began running this conflict as active (Unix seconds; 0: pending, or written before this field existed). The start of its age
    /// for <see cref="MarketModel.WarProgress"/>: the activating tick, the moment a pack war was seeded, or the first dispatch after this field shipped.
    /// </summary>
    [JsonPropertyName("au")]public long ActiveSinceUnix{get;set;}
    /// <summary>Faction wars (docs/faction-wars/SPEC-2026-11-20.md 3, 6.1; only a <see cref="BgsWarPolicy"/> writes these): the stage 0..3 (null: the flat
    /// war of today), days in the stage, the opening scores, today's commitments (MCr) and the hottest point. All omitted when unset.</summary>
    [JsonPropertyName("sg")]public int? Stage{get;set;}
    [JsonPropertyName("sd")]public int StageDay{get;set;}
    [JsonPropertyName("oa")]public double OpenA{get;set;}
    [JsonPropertyName("ob")]public double OpenB{get;set;}
    [JsonPropertyName("ca")]public double CommitA{get;set;}
    [JsonPropertyName("cb")]public double CommitB{get;set;}
    [JsonPropertyName("hp")]public bool Hot{get;set;}
    /// <summary>Round 3 (FW-D42): the war will never reach the hottest point (one-sided after its first Escalation day).</summary>
    [JsonPropertyName("os")]public bool OneSided{get;set;}
    /// <summary>Round 3 (FW-D42): the anchor rule turned this war into a ground fight at its stake settlement from Opening (like an incident start).</summary>
    [JsonPropertyName("ig")]public bool Ignited{get;set;}
}
/// <summary>An expansion or retreat (or a seeded recovering conflict state) of one faction.</summary>
public sealed class BgsTimer
{
    [JsonPropertyName("n")]public string Faction{get;set;}="";
    [JsonPropertyName("k")]public string Kind{get;set;}="";
    [JsonPropertyName("ph")]public string Phase{get;set;}=BgsModel.Pending;
    [JsonPropertyName("u")]public long Until{get;set;}
    /// <summary>Copied from the pack snapshot: runs its course but applies no expansion tax or target (the source system is unknown).</summary>
    [JsonPropertyName("sd")]public bool Seeded{get;set;}
    /// <summary>Intervention (docs/factions/INTERVENTION-SPEC.md 3.1; NativeBgsServices writes these, BgsModel only reads and ends them): the target system the
    /// expansion goes to (0: a natural expansion), whether the threshold was reached, the arrival influence, the intervention id, whether a natural expansion was
    /// directed (it keeps its own tax), and a source tax that waits until the faction is out of its conflict. All omitted when unset.</summary>
    [JsonPropertyName("it")]public ulong Target{get;set;}
    [JsonPropertyName("ir")]public bool Ready{get;set;}
    [JsonPropertyName("ia")]public double Arrival{get;set;}
    [JsonPropertyName("iv")]public string? Intervention{get;set;}
    [JsonPropertyName("in")]public bool Directed{get;set;}
    [JsonPropertyName("dt")]public double DeferredTax{get;set;}
}
/// <summary>
/// Capture state of one settlement (ONF-20, owner MOD, every rule POLICY; GROUND-CONFLICT-ZONES.md "Settlement capture"): the points each side
/// has towards holding it, the side that last reached <see cref="BgsOptions.CaptureWins"/> points there, and the commander's side at its last
/// ended ground zone. The settlement's owner itself is its <see cref="BgsAsset.Owner"/> (settlements are pack markets, rank 3).
/// </summary>
public sealed class BgsSettlement
{
    [JsonPropertyName("m")]public ulong Market{get;set;}
    /// <summary>Points by faction name (1 .. CaptureWins-1); cleared when a side holds the settlement.</summary>
    [JsonPropertyName("p")]public Dictionary<string,int> Points{get;set;}=new(StringComparer.Ordinal);
    /// <summary>The side that last reached the points (a capture or a successful defence); "" before.</summary>
    [JsonPropertyName("h")]public string Holder{get;set;}="";
    /// <summary>The commander's side and its opponent at the last ground zone that ended here ("" when the commander never fought here).</summary>
    [JsonPropertyName("l")]public string Ally{get;set;}="";
    [JsonPropertyName("y")]public string Enemy{get;set;}="";
    /// <summary>Held by the commander's side (<see cref="Holder"/> was <see cref="Ally"/> when it reached the points): no longer a battlesite of
    /// the Ally/Enemy war (ConflictZones), not a target of background points; cleared when another side holds it or that war ends.</summary>
    [JsonPropertyName("s")]public bool Secured{get;set;}
    /// <summary>The last zone run counted here (NativeGroundZone.Key): the same run never counts twice.</summary>
    [JsonPropertyName("r")]public string Run{get;set;}="";
    /// <summary>Owner changes made by this rule (world-event ids), the last one's cause (<see cref="BgsModel.CauseMercenary"/>, ...), the owner
    /// before it and its time (unix seconds).</summary>
    [JsonPropertyName("n")]public int Captures{get;set;}
    [JsonPropertyName("c")]public string Cause{get;set;}="";
    [JsonPropertyName("w")]public string Previous{get;set;}="";
    [JsonPropertyName("at")]public long At{get;set;}
}
/// <summary>Persisted BGS state of one system (format <see cref="BgsModel.Format"/>), layered over the pack snapshot.</summary>
public sealed class BgsSystemState
{
    [JsonPropertyName("f")]public string Format{get;set;}=BgsModel.Format;
    [JsonPropertyName("a")]public ulong Address{get;set;}
    /// <summary>Last tick applied (tick k happens at <see cref="BgsModel.TickUnix"/>).</summary>
    [JsonPropertyName("t")]public long Tick{get;set;}
    /// <summary>Incremented on every change a document shows (built documents are cached per version).</summary>
    [JsonPropertyName("v")]public long Version{get;set;}
    /// <summary>Unix time of the last tick that changed the system (the document's lastChanged follows it).</summary>
    [JsonPropertyName("s")]public long Stamp{get;set;}
    /// <summary>Last tick a commander visited or acted here (eviction order).</summary>
    [JsonPropertyName("seen")]public long Seen{get;set;}
    [JsonPropertyName("p")]public long Population{get;set;}
    [JsonPropertyName("c")]public string Controller{get;set;}="";
    [JsonPropertyName("fa")]public List<BgsFaction> Factions{get;set;}=[];
    [JsonPropertyName("as")]public List<BgsAsset> Assets{get;set;}=[];
    [JsonPropertyName("cf")]public List<BgsConflict> Conflicts{get;set;}=[];
    [JsonPropertyName("tm")]public List<BgsTimer> Timers{get;set;}=[];
    [JsonPropertyName("e")]public Dictionary<string,BgsEffects> Effects{get;set;}=new(StringComparer.Ordinal);
    /// <summary>Settlement capture state (ONF-20); null (omitted, so older states keep their bytes) until the first point.</summary>
    [JsonPropertyName("se")]public List<BgsSettlement>? Settlements{get;set;}
}

/// <summary>Read API (market model, documents, tests): one system's BGS state as served.</summary>
public sealed record BgsFactionView(string Name,double Influence,IReadOnlyList<string> Active,IReadOnlyList<string> Pending,IReadOnlyList<string> Recovering);
/// <summary>A pending or active conflict (Status "pending"/"active") or one in its recovering day ("recovering", Winner "" for a draw).</summary>
public sealed record BgsConflictView(string Type,string A,string B,string Status,int Fought,int WonA,int WonB,string Winner,ulong StakeA,ulong StakeB,long ActiveSinceUnix=0);
public sealed record BgsSystemView(ulong Address,long Tick,long LastTickUnix,long Stamp,long Version,string Controller,IReadOnlyList<BgsFactionView> Factions,
    IReadOnlyList<BgsConflictView> Conflicts,IReadOnlyDictionary<ulong,string> Owners);
/// <summary>One capture point at a settlement (<see cref="BgsModel.Point"/>): the side's points after it, whether the side now holds the
/// settlement (<see cref="Held"/>; the points were reset), whether that changed its owner (<see cref="Captured"/>, from <see cref="Previous"/>)
/// and whether it is now secured by the commander's side.</summary>
public sealed record BgsSettlementPoint(ulong Market,string Winner,string Loser,int Points,bool Held,bool Captured,string Previous,bool Secured);
/// <summary>An expansion that ended at <see cref="Tick"/> in a system: the faction looks for a target system (handled by the caller). An intervention names its
/// <see cref="Target"/> (the only system tried), its <see cref="Arrival"/> influence and its id.</summary>
public sealed record BgsExpansion(ulong Source,string Faction,string Government,string Allegiance,long Tick,ulong Target=0,double Arrival=0,string? Intervention=null);

/// <summary>
/// Pure, deterministic background simulation (BGS.md): seeding from a pack system, the daily tick (conflicts, timers, player effects, drift,
/// floor, triggers) and the overlay of a state onto a pack system. No I/O; every random draw is a hash of (system, tick, purpose).
/// </summary>
public static class BgsModel
{
    public const string Format="edo-bgs/1";
    public const string Pending="pending",Active="active",Recovering="recovering";
    public const string War="war",CivilWar="civilwar",Election="election",Expansion="expansion",Retreat="retreat";
    private const int MaximumFactions=32,MaximumAssets=1024,MaximumConflicts=16,MaximumTimers=32,MaximumEffects=64,MaximumSettlements=256,MaximumPointSides=8;
    /// <summary>The timer bound of one system (a host adding a timer checks it).</summary>
    internal const int TimerBound=MaximumTimers;
    /// <summary>Why a settlement changed hands (ONF-20): the commander's side won it with the commander (mercenary), the commander's side lost it
    /// in a zone the commander fought (retaken), or a won war day took it (background).</summary>
    public const string CauseMercenary="mercenary",CauseRetaken="retaken",CauseBackground="background";
    /// <summary>POLICY (ONF-20, owner MOD): primary war-day score of one ended ground conflict zone for its winner. One zone outweighs the 0.5
    /// neutral drift of a day; the zone's kills are not counted again (NativeBgsServices.Observe).</summary>
    public const double GroundZoneScore=1.0;
    /// <summary>The station rank of an onFootSettlement asset (<see cref="BgsAsset.Rank"/>).</summary>
    public const int SettlementRank=3;
    /// <summary>Pack state labels (MarketModel.NormalizeState maps them back to the codes).</summary>
    public static readonly IReadOnlyDictionary<string,string> Labels=new Dictionary<string,string>(StringComparer.Ordinal)
        {[War]="War",[CivilWar]="Civil War",[Election]="Election",[Expansion]="Expansion",[Retreat]="Retreat"};
    private static readonly string[] ConflictTypes=[War,CivilWar,Election];
    public static bool Managed(string state)=>Labels.ContainsKey(MarketModel.NormalizeState(state));

    // ------------------------------------------------------------------ time

    public static long Offset(ulong address,BgsOptions options)
    {
        var draw=Mix(address^0xB65);
        if(options.TickHourWeights is not {} weights)return options.TickStartSeconds+(long)(draw%(ulong)options.TickWindowSeconds);
        // The hour by its weight, then a uniform second inside it (the last hour may be partial).
        var pick=(long)(draw%(ulong)weights.Sum(weight=>(long)weight));var hour=0;
        while(pick>=weights[hour]){pick-=weights[hour];hour++;}
        var seconds=Math.Min(3600,options.TickWindowSeconds-hour*3600);
        return options.TickStartSeconds+hour*3600L+(long)((draw>>32)%(ulong)seconds);
    }
    /// <summary>Index of the last tick at or before <paramref name="unix"/> (floor division).</summary>
    public static long TickOf(ulong address,long unix,BgsOptions options)
    {
        var (q,r)=Math.DivRem(unix-Offset(address,options),86400L);
        return r<0?q-1:q;
    }
    public static long TickUnix(ulong address,long tick,BgsOptions options)=>tick*86400+Offset(address,options);

    // ------------------------------------------------------------------ persistence

    public static byte[] Serialize(BgsSystemState state)=>JsonSerializer.SerializeToUtf8Bytes(state,BgsJsonContext.Default.BgsSystemState);
    /// <summary>Parses and validates one persisted system; throws InvalidDataException for anything outside the format.</summary>
    public static BgsSystemState Deserialize(ReadOnlySpan<byte> json,ulong address)
    {
        BgsSystemState? state;
        try{state=JsonSerializer.Deserialize(json,BgsJsonContext.Default.BgsSystemState);}
        catch(JsonException error){throw new InvalidDataException("BGS state is not valid JSON.",error);}
        if(state is null||state.Format!=Format||state.Address!=address)throw new InvalidDataException("BGS state has another format or system.");
        static bool Name(string? n)=>n is {Length:>0 and <=256};
        static bool Fraction(double v)=>double.IsFinite(v)&&v is >=0 and <=1;
        if(state.Factions is not {Count:>0 and <=MaximumFactions}||state.Assets is not {Count:<=MaximumAssets}||state.Conflicts is not {Count:<=MaximumConflicts}
            ||state.Timers is not {Count:<=MaximumTimers}||state.Effects is not {Count:<=MaximumEffects}||state.Controller is null||state.Population<0
            ||state.Factions.Any(f=>f is null||!Name(f.Name)||!Fraction(f.Influence)||!Fraction(f.Base)||f.Ethos is null||f.Government is null||f.Allegiance is null)
            ||state.Factions.Select(f=>f.Name).Distinct(StringComparer.Ordinal).Count()!=state.Factions.Count
            ||state.Assets.Any(a=>a is null||a.Market==0||a.Owner is null)
            ||state.Conflicts.Any(c=>c is null||!ConflictTypes.Contains(c.Type)||!Name(c.A)||!Name(c.B)||c.A==c.B||c.Phase is not(Pending or Active or Recovering)
                ||c.Fought<0||c.WonA<0||c.WonB<0||c.Winner is null||c.ActiveSinceUnix<0||!WarFields(c))
            ||state.Timers.Any(t=>t is null||!Name(t.Faction)||!Labels.ContainsKey(t.Kind)||t.Phase is not(Pending or Active or Recovering)
                ||!double.IsFinite(t.Arrival)||t.Arrival is <0 or >1||!double.IsFinite(t.DeferredTax)||t.DeferredTax is <0 or >1||t.Intervention is {Length:0 or >256}
                ||t.Target!=0&&t.Kind!=Expansion)
            ||state.Effects.Any(e=>!Name(e.Key)||e.Value is null||e.Value.Values.Any(v=>!double.IsFinite(v)||v<0))
            ||state.Factions.Any(f=>!LiveImpact.Valid(f.Impact))
            ||state.Settlements is not null&&!ValidSettlements(state.Settlements))
            throw new InvalidDataException("BGS state is outside its bounds.");
        state.Effects=new(state.Effects,StringComparer.Ordinal);
        return state;
    }
    /// <summary>Bounds of the optional faction-wars fields: absent, or a stage 0..3 of a war or civil war with sane counters.</summary>
    private static bool WarFields(BgsConflict c)
    {
        static bool Score(double v)=>double.IsFinite(v)&&v is >=0 and <=1e9;
        static bool Money(double v)=>double.IsFinite(v)&&v is >=0 and <=1e12;
        if(c.Stage is null)return c.StageDay==0&&c.OpenA==0&&c.OpenB==0&&c.CommitA==0&&c.CommitB==0&&!c.Hot&&!c.OneSided&&!c.Ignited;
        return c.Stage is >=0 and <=3&&c.Type is War or CivilWar&&c.StageDay is >=0 and <=10&&Score(c.OpenA)&&Score(c.OpenB)&&Money(c.CommitA)&&Money(c.CommitB);
    }
    public static BgsSystemState Clone(BgsSystemState state)=>Deserialize(Serialize(state),state.Address);
    private static bool UnstampedWar(BgsConflict c)=>c.Phase==Active&&c.ActiveSinceUnix==0&&c.Type is War or CivilWar;
    /// <summary>True when a war of this state is active without a start time (a state saved before <see cref="BgsConflict.ActiveSinceUnix"/> existed).</summary>
    public static bool HasUnstampedWar(BgsSystemState state)=>state.Conflicts.Any(UnstampedWar);
    /// <summary>Starts the age of such wars at <paramref name="nowUnix"/>: their premium starts at the table's values, so the upgrade moves no price.</summary>
    public static void StampWars(BgsSystemState state,long nowUnix)
    {
        foreach(var conflict in state.Conflicts.Where(UnstampedWar))conflict.ActiveSinceUnix=nowUnix;
    }
    private static bool ValidSettlements(List<BgsSettlement> list)
    {
        static bool Text(string? t)=>t is {Length:<=256};
        return list.Count<=MaximumSettlements&&list.All(x=>x is not null&&x.Market!=0&&x.Points is {Count:<=MaximumPointSides}
                &&x.Points.All(p=>p.Key is {Length:>0 and <=256}&&p.Value is >0 and <=100)&&Text(x.Holder)&&Text(x.Ally)&&Text(x.Enemy)&&Text(x.Previous)
                &&Text(x.Run)&&x.Cause is ""or CauseMercenary or CauseRetaken or CauseBackground&&x.Captures>=0&&x.At>=0)
            &&list.Select(x=>x.Market).Distinct().Count()==list.Count;
    }

    // ------------------------------------------------------------------ seeding

    /// <summary>Factions the BGS simulates: listed with influence above 0 (EDSM keeps departed factions at 0) and not an engineer, prison or carrier.</summary>
    public static bool Simulated(EconomyFaction faction)=>faction.Name.Length>0&&faction.Influence is >0 and <=1
        &&StarsystemDocumentBuilder.Government(faction.Government) is not("engineer" or "prison" or "carrier");
    private static int Rank(EconomyMarket market)=>StarsystemDocumentBuilder.StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0).PoiType switch
        {"starport"=>0,"dockablePlanetStation"=>1,"outpost"=>2,"onFootSettlement"=>3,"gameplayPOI"=>4,_=>5};

    /// <summary>
    /// A new state for a pack system at <paramref name="tick"/> (no catch-up: the first sight serves the snapshot unchanged): influences and
    /// assets as listed; the snapshot's war/civil war/election states become conflicts (paired like the document, influences kept, day 0) and
    /// its expansion/retreat states timers. Null when the system has no simulated faction.
    /// </summary>
    public static BgsSystemState? Seed(SystemEconomy pack,long tick,Func<string,bool>? native=null,BgsOptions? options=null,long? nowUnix=null,BgsWarPolicy? policy=null)
    {
        options??=BgsOptions.Default;
        // A war already active in the pack enters the simulation now: its age starts here, so seeding it on a visit moves no price.
        var seededUnix=nowUnix??TickUnix(pack.Address,tick,options);
        var listed=pack.Factions.Where(Simulated).DistinctBy(f=>f.Name).Take(MaximumFactions).ToArray();
        if(listed.Length==0)return null;
        var controller=pack.ControllingFaction?.Name??"";
        var state=new BgsSystemState{Address=pack.Address,Tick=tick,Seen=tick,Version=1,Population=Math.Max(0,pack.Population??0),Controller=controller};
        foreach(var f in listed)
        {
            var influence=Round(f.Influence!.Value);
            state.Factions.Add(new(){Name=f.Name,Influence=influence,Base=influence,Native=native?.Invoke(f.Name)??f.Name==controller,
                Government=f.Government,Allegiance=f.Allegiance,
                Ethos=StarsystemDocumentBuilder.FactionType(StarsystemDocumentBuilder.Government(f.Government),StarsystemDocumentBuilder.Code(f.Allegiance))});
        }
        foreach(var m in pack.Markets.Where(m=>!m.IsFleetCarrier).DistinctBy(m=>m.MarketId).Take(MaximumAssets))
            state.Assets.Add(new(){Market=m.MarketId,Rank=Rank(m),Owner=m.ControllingFaction.Length>0?m.ControllingFaction:controller});
        static IEnumerable<string> Codes(IEnumerable<string> states)=>states.Select(MarketModel.NormalizeState);
        var taken=new HashSet<string>(StringComparer.Ordinal);
        foreach(var type in ConflictTypes)
        {
            var sides=listed.Where(f=>!taken.Contains(f.Name))
                .Select(f=>(Faction:f,Phase:Codes(f.ActiveStates).Contains(type)?Active:Codes(f.PendingStates).Contains(type)?Pending:null))
                .Where(x=>x.Phase is not null).OrderByDescending(x=>x.Faction.Influence).ToArray();
            for(var i=0;i+1<sides.Length&&state.Conflicts.Count<MaximumConflicts;i+=2)
            {
                var (a,b)=(sides[i].Faction.Name,sides[i+1].Faction.Name);
                var phase=sides[i].Phase==Active&&sides[i+1].Phase==Active?Active:Pending;
                state.Conflicts.Add(new(){Type=type,A=a,B=b,Phase=phase,Until=phase==Pending?tick+options.ConflictPendingTicks:0,StakeA=Stake(state,a),StakeB=Stake(state,b),Start=tick,ActiveSinceUnix=phase==Active?seededUnix:0});
                taken.Add(a);taken.Add(b);
            }
        }
        foreach(var f in listed)
        {
            void Timer(string kind,string phase,int ticks){if(state.Timers.Count<MaximumTimers)state.Timers.Add(new(){Faction=f.Name,Kind=kind,Phase=phase,Until=tick+ticks,Seeded=true});}
            foreach(var kind in new[]{Expansion,Retreat})
            {
                var (pending,active,recovering)=kind==Expansion?(options.ExpansionPendingTicks,options.ExpansionActiveTicks,options.ExpansionRecoveringTicks)
                    :(options.RetreatPendingTicks,options.RetreatActiveTicks,options.RetreatRecoveringTicks);
                if(Codes(f.ActiveStates).Contains(kind))Timer(kind,Active,active);
                else if(Codes(f.PendingStates).Contains(kind))Timer(kind,Pending,pending);
                else if(Codes(f.RecoveringStates).Contains(kind))Timer(kind,Recovering,recovering);
            }
            foreach(var type in ConflictTypes)
                if(!taken.Contains(f.Name)&&Codes(f.RecoveringStates).Contains(type))Timer(type,Recovering,options.ConflictRecoveringTicks);
        }
        policy?.Seeded(state,seededUnix,options);
        return state;
    }

    // ------------------------------------------------------------------ effects

    /// <summary>Accumulates a player effect for the next tick (amounts are credits, mission influence levels or counts; negative amounts ignored).</summary>
    public static void Add(BgsSystemState state,string faction,BgsEffect effect,double amount)
    {
        if(!double.IsFinite(amount)||amount<=0||state.Factions.All(f=>f.Name!=faction||f.Gone))return;
        if(!state.Effects.TryGetValue(faction,out var e))
        {
            if(state.Effects.Count>=MaximumEffects)return;
            state.Effects[faction]=e=new();
        }
        static double Sum(double a,double b)=>Math.Min(1e15,a+b);
        switch(effect)
        {
            case BgsEffect.Mission:e.Missions=Sum(e.Missions,amount);break;
            case BgsEffect.CombatMission:e.CombatMissions=Sum(e.CombatMissions,amount);break;
            case BgsEffect.MissionFailed:e.Failed=Sum(e.Failed,amount);break;
            case BgsEffect.Bounty:e.Bounty=Sum(e.Bounty,amount);break;
            case BgsEffect.Bond:e.Bonds=Sum(e.Bonds,amount);break;
            case BgsEffect.Trade:e.Trade=Sum(e.Trade,amount);break;
            case BgsEffect.TradeLoss:e.TradeLoss=Sum(e.TradeLoss,amount);break;
            case BgsEffect.Exploration:e.Exploration=Sum(e.Exploration,amount);break;
            case BgsEffect.Murder:e.Murders=Sum(e.Murders,amount);break;
            case BgsEffect.Smuggling:e.Smuggling=Sum(e.Smuggling,amount);break;
            case BgsEffect.WarKill:e.WarKills=Sum(e.WarKills,amount);break;
            case BgsEffect.GroundKill:e.GroundKills=Sum(e.GroundKills,amount);break;
            case BgsEffect.GroundZone:e.GroundZones=Sum(e.GroundZones,amount);break;
            case BgsEffect.EconomyUp:e.EconomyUp=Sum(e.EconomyUp,amount);break;
            case BgsEffect.EconomyDown:e.EconomyDown=Sum(e.EconomyDown,amount);break;
            case BgsEffect.SecurityUp:e.SecurityUp=Sum(e.SecurityUp,amount);break;
            case BgsEffect.SecurityDown:e.SecurityDown=Sum(e.SecurityDown,amount);break;
            case BgsEffect.Smuggling45:e.Smuggling45=Sum(e.Smuggling45,amount);break;
        }
    }
    /// <summary>
    /// PUBLIC community model (sinc 2024, "Diminishing returns", after Cmdr Taipandot / Cluster Fox): points per bucket and day
    /// bounty 1.33·log2(cr/450k), exploration 0.5·log2(cr/1M), trade 0.5·log2(profit/100k), missions 0.5·log2(influence); POLICY: log2(1+x) so
    /// small amounts never go negative, mission influence in levels (+ … +++++), and the negative buckets (failed missions, trade at a loss,
    /// smuggling, murders) use the same curves with a minus sign (murder 1.33·log2(1+count)). An anarchy (crim) owner gains from smuggling.
    /// </summary>
    public static double Points(BgsEffects e,string ethos)
    {
        static double L(double x)=>Math.Log2(1+Math.Max(0,x));
        var smuggling=0.5*L(e.Smuggling/100_000);
        var positive=1.33*L(e.Bounty/450_000)+0.5*L(e.Exploration/1_000_000)+0.5*L(e.Trade/100_000)+0.5*L(e.Missions+e.CombatMissions)+(ethos=="crim"?smuggling:0);
        var negative=0.5*L(e.Failed)+0.5*L(e.TradeLoss/100_000)+1.33*L(e.Murders)+(ethos=="crim"?0:smuggling);
        return positive-negative;
    }
    /// <summary>PUBLIC (sinc 2024, Cluster Fox): effect = max(0.025, 1 − log10(population)/10.875) × effort.</summary>
    public static double PopulationFactor(long population)=>Math.Max(0.025,1-Math.Log10(Math.Max(1,population))/10.875);
    /// <summary>POLICY (PUBLIC direction, sinc: influence flows to low-influence factions more easily): 2·(1 − influence) within 0.3–1.5.</summary>
    public static double InfluenceFactor(double influence)=>Math.Clamp(2*(1-influence),0.3,1.5);
    /// <summary>Daily influence change of a faction from its effects, in percentage points (bounded by <see cref="BgsOptions.MaxDailyPp"/>).</summary>
    public static double PlayerPp(BgsEffects e,BgsFaction faction,long population,BgsOptions options)
        =>Math.Clamp(Points(e,faction.Ethos)*PopulationFactor(population)*InfluenceFactor(faction.Influence)*options.PointPp,-options.MaxDailyPp,options.MaxDailyPp);
    /// <summary>
    /// Conflict day score (primary, tie-breaker). PUBLIC (sinc 2024): a war day goes to the side with more conflict-zone wins, ties to the combat
    /// hand-ins; an election day to the side with more non-combat missions, ties to trade/exploration. POLICY: the server sees kills, not zone
    /// wins, so 10 warzone ship kills count one low space zone (0.1 each) and an on-foot zone kill 0.025 (ground zones ≈ ¼, sinc table 2).
    /// POLICY (ONF-20, owner MOD): an ended ground conflict zone is seen as a zone and scores <see cref="GroundZoneScore"/> for its winner; the
    /// kills of that run are not recorded as ground kills.
    /// </summary>
    public static (double Primary,double Secondary) Score(string type,BgsEffects e)=>type==Election
        ?(e.Missions,(e.Trade+e.Exploration)/1_000_000)
        :(0.1*e.WarKills+0.025*e.GroundKills+GroundZoneScore*e.GroundZones,(e.Bonds+e.Bounty)/1_000_000+0.1*(e.Missions+e.CombatMissions));

    // ------------------------------------------------------------------ tick

    /// <summary>
    /// Advances the state to <paramref name="target"/> (inclusive). More than <see cref="BgsOptions.CatchUpTicks"/> missed ticks: the older ones are
    /// skipped (nothing happens on them). Returns whether anything a document shows changed, and the expansions that ended.
    /// <paramref name="held"/> names factions a fixed conflict override controls (ConflictOverrides): their simulated conflicts are released
    /// before every tick and they start none. <paramref name="observe"/> (world events) sees a copy of the state before each tick that changed
    /// something and the state right after it (it must read the state at once: the next tick mutates it). <paramref name="impact"/> (null: off) runs the live impact levels on each tick
    /// and decays them over the skipped ticks.
    /// </summary>
    public static (bool Changed,IReadOnlyList<BgsExpansion> Expansions) Advance(BgsSystemState state,long target,BgsOptions? options=null,Func<string,bool>? held=null,
        Action<BgsSystemState,BgsSystemState>? observe=null,LiveImpactGate? impact=null,BgsWarPolicy? policy=null)
    {
        options??=BgsOptions.Default;
        if(target<=state.Tick)return (false,[]);
        if(target-state.Tick>options.CatchUpTicks)
        {
            if(impact is not null)LiveImpact.Decay(state,target-options.CatchUpTicks-state.Tick,impact.Options);
            state.Tick=target-options.CatchUpTicks;
        }
        var changed=false;var expansions=new List<BgsExpansion>();
        for(var k=state.Tick+1;k<=target;k++)
        {
            var prior=observe is null?null:Clone(state);
            var released=held is not null&&Release(state,held);
            var ticked=Tick(state,k,options,expansions,held,impact,policy)||released;
            if(ticked){changed=true;state.Version++;state.Stamp=TickUnix(state.Address,k,options);}
            state.Tick=k;
            if(ticked&&prior is not null)observe!(prior,state);
        }
        return (changed,expansions);
    }
    /// <summary>
    /// Removes every simulated conflict with a faction <paramref name="held"/> names (a fixed override now decides its conflicts): no winner, no
    /// stake moves, both sides unlocked. Bumps <see cref="BgsSystemState.Version"/> when anything was removed.
    /// </summary>
    public static bool Release(BgsSystemState state,Func<string,bool> held)
    {
        if(state.Conflicts.RemoveAll(c=>held(c.A)||held(c.B))==0)return false;
        state.Version++;
        return true;
    }
    /// <summary>The factions that can give or take influence: present and not locked in a pending or active conflict.</summary>
    internal static List<BgsFaction> Unlocked(BgsSystemState s,BgsFaction? except=null)=>s.Factions
        .Where(x=>!x.Gone&&x!=except&&s.Conflicts.All(c=>c.Phase==Recovering||c.A!=x.Name&&c.B!=x.Name)).ToList();

    private static readonly BgsEffects None=new();
    private static bool Tick(BgsSystemState s,long k,BgsOptions o,List<BgsExpansion> expansions,Func<string,bool>? held,LiveImpactGate? impact,BgsWarPolicy? policy)
    {
        var changed=false;
        policy?.BeginTick(s,k);
        var effects=s.Effects;s.Effects=new(StringComparer.Ordinal);
        BgsEffects E(string name)=>effects.GetValueOrDefault(name)??None;
        BgsFaction? Find(string name)=>s.Factions.FirstOrDefault(f=>f.Name==name&&!f.Gone);
        var before=s.Factions.Where(f=>!f.Gone).ToDictionary(f=>f.Name,f=>f.Influence,StringComparer.Ordinal);

        // 1. Conflicts: recovering ends, pending becomes active, an active day is scored (players + neutral drift), first to 4 / day 7 ends it.
        foreach(var c in s.Conflicts.ToArray())
        {
            if(Find(c.A) is null||Find(c.B) is null){s.Conflicts.Remove(c);EndContest(s,c.A,c.B);changed=true;policy?.Removed(s,c,k);continue;}
            if(policy is not null&&c.Type is War or CivilWar&&policy.Step(s,c,k,o,E(c.A),E(c.B))){changed=true;continue;}
            switch(c.Phase)
            {
                case Recovering when k>=c.Until:s.Conflicts.Remove(c);changed=true;break;
                case Pending when k>=c.Until:c.Phase=Active;c.ActiveSinceUnix=TickUnix(s.Address,k,o);changed=true;break;
                case Active:
                {
                    var (pa,sa)=Score(c.Type,E(c.A));var (pb,sb)=Score(c.Type,E(c.B));
                    var attention=o.NeutralDayChance*Unit(s.Address,c.Start,"attention|"+c.A+"|"+c.B);
                    if(Unit(s.Address,k,"cz|"+c.A+"|"+c.B)<attention){if(Unit(s.Address,k,"cz-side|"+c.A+"|"+c.B)<0.5)pa+=o.NeutralDayScore;else pb+=o.NeutralDayScore;}
                    var day=Compare(pa,pb) is var x&&x!=0?x:Compare(sa,sb);
                    c.Fought++;if(day>0)c.WonA++;else if(day<0)c.WonB++;
                    if(day!=0&&c.Type is War or CivilWar)BackgroundPoint(s,c,day>0,k,o);
                    changed=true;
                    if(c.WonA>=o.ConflictWinDays||c.WonB>=o.ConflictWinDays||c.Fought>=o.ConflictMaxDays)Finish(s,c,k,o);
                    break;
                }
            }
        }
        // 2. Timers: expansion and retreat phases.
        foreach(var t in s.Timers.ToArray())
        {
            // An intervention's source tax that waited for its conflict (spec 5.5, I-9) is taken at the first recovering tick the faction is free; it lapses with the timer.
            if(t.DeferredTax>0&&t.Phase==Recovering&&Find(t.Faction) is {} owing&&!Locked(s,owing.Name))
            {Shift(s,owing,-Math.Min(t.DeferredTax,Math.Max(0,owing.Influence-o.Floor)),o);t.DeferredTax=0;changed=true;}
            if(k<t.Until)continue;
            var f=Find(t.Faction);
            if(f is null){s.Timers.Remove(t);changed=true;continue;}
            changed=true;
            switch(t.Phase)
            {
                case Pending:t.Phase=Active;t.Until=k+(t.Kind==Expansion?o.ExpansionActiveTicks:o.RetreatActiveTicks);break;
                case Active when t.Kind==Expansion&&t.Target!=0:EndDirected(s,t,f,k,o,expansions,policy);break;
                case Active when t.Kind==Expansion:
                    if(!t.Seeded)
                    {
                        if(policy is null||!policy.ExpansionTax(s,f,Math.Min(o.ExpansionTax,f.Influence-o.Floor),o))Shift(s,f,-Math.Min(o.ExpansionTax,f.Influence-o.Floor),o);
                        expansions.Add(new(s.Address,f.Name,f.Government,f.Allegiance,k));
                    }
                    t.Phase=Recovering;t.Until=k+o.ExpansionRecoveringTicks;break;
                case Active when t.Kind==Retreat:
                    if(f.Influence<o.RetreatBelow&&!f.Native&&!Owns(s,f.Name)&&(policy is null||policy.MayRetreat(s,f)))
                    {
                        // POLICY: the leaver's influence must go somewhere; while every other faction is locked in a conflict the retreat stays
                        // active and is decided again at the next tick.
                        if(!Remove(s,f)){t.Until=k+1;break;}
                        s.Timers.RemoveAll(x=>x.Faction==f.Name);break;
                    }
                    t.Phase=Recovering;t.Until=k+o.RetreatRecoveringTicks;break;
                default:s.Timers.Remove(t);break;
            }
        }
        // 3. Influence of the factions not locked in a pending/active conflict: player effects, then zero-sum drift among the movers, then the floor.
        var locked=s.Conflicts.Where(c=>c.Phase!=Recovering).SelectMany(c=>new[]{c.A,c.B}).ToHashSet(StringComparer.Ordinal);
        var free=s.Factions.Where(f=>!f.Gone&&!locked.Contains(f.Name)).ToList();
        var total=free.Sum(f=>f.Influence);
        foreach(var f in free.ToArray())
            if(effects.TryGetValue(f.Name,out var e)&&PlayerPp(e,f,s.Population,o) is var pp&&pp!=0)Shift(s,f,pp/100,o);
        // A lone mover cannot move (zero-sum), so the per-faction draw is raised until the expected moving share is 1 − DriftUnchanged.
        var chance=MoverChance(free.Count,1-o.DriftUnchanged);
        var movers=free.Where(f=>Unit(s.Address,k,"move|"+f.Name)<chance).ToList();
        if(movers.Count>=2)
        {
            var deltas=movers.Select(f=>
            {
                var z=Math.Sqrt(-2*Math.Log(1-Unit(s.Address,k,"mag1|"+f.Name)))*Math.Cos(2*Math.PI*Unit(s.Address,k,"mag2|"+f.Name));
                var magnitude=Math.Min(o.DriftMaxPp,Math.Exp(o.DriftMu+o.DriftSigma*z))/100;
                var down=0.5+Math.Clamp(o.DriftReversion*(f.Influence-f.Base),-0.4,0.4);
                return Unit(s.Address,k,"sign|"+f.Name)<down?-magnitude:magnitude;
            }).ToArray();
            var mean=deltas.Average();
            for(var i=0;i<movers.Count;i++)movers[i].Influence+=deltas[i]-mean;
        }
        if(policy is not null&&policy.Influence(s,k,o,free))changed=true;
        Floor(free,o.Floor);
        Settle(free,total);
        // 4. Triggers: conflicts (both ≥ 7%, crossed or touching, a stake at risk), expansion (> 75%), retreat (non-native, assetless, < 2.5%).
        var busy=s.Conflicts.SelectMany(c=>new[]{c.A,c.B}).Concat(s.Timers.Where(t=>t.Kind==Retreat&&t.Phase!=Recovering).Select(t=>t.Faction))
            .Concat(held is null?[]:free.Where(f=>held(f.Name)).Select(f=>f.Name)).ToHashSet(StringComparer.Ordinal);
        var candidates=new List<(BgsFaction A,BgsFaction B,double Gap)>();
        for(var i=0;i<free.Count;i++)for(var j=i+1;j<free.Count;j++)
        {
            var (a,b)=(free[i],free[j]);
            if(busy.Contains(a.Name)||busy.Contains(b.Name)||a.Influence<o.ConflictMinimum||b.Influence<o.ConflictMinimum)continue;
            var gap=Math.Abs(a.Influence-b.Influence);
            var crossed=before.TryGetValue(a.Name,out var ba)&&before.TryGetValue(b.Name,out var bb)&&Math.Sign(ba-bb)!=Math.Sign(a.Influence-b.Influence);
            if((crossed||gap<=o.ConflictTouch+1e-9)&&(Stake(s,a.Name)!=0||Stake(s,b.Name)!=0))candidates.Add((a,b,gap));
        }
        foreach(var (a,b,_) in candidates.OrderBy(x=>x.Gap).ThenBy(x=>x.A.Name,StringComparer.Ordinal).ThenBy(x=>x.B.Name,StringComparer.Ordinal))
        {
            if(busy.Contains(a.Name)||busy.Contains(b.Name)||s.Conflicts.Count>=MaximumConflicts)continue;
            if(policy is not null)
            {
                var (pa,pd)=before.GetValueOrDefault(a.Name)<=before.GetValueOrDefault(b.Name)?(a,b):(b,a);
                if(!policy.Allow(s,pa,pd,Type(pa,pd),k))continue;
            }
            // EVIDENCE (148/148 pending pairs): the two influences are set exactly equal at the trigger and stay locked.
            var sum=a.Influence+b.Influence;var mean=Round(sum/2);a.Influence=mean;b.Influence=mean;
            var residue=Round(sum-2*mean);
            if(residue!=0&&free.Where(f=>f!=a&&f!=b).MaxBy(f=>f.Influence) is {} other)other.Influence=Round(other.Influence+residue);
            // The attacker (faction 1) is the faction that rose to meet the other (the lower one before the tick).
            var (attacker,defender)=before.GetValueOrDefault(a.Name)<=before.GetValueOrDefault(b.Name)?(a,b):(b,a);
            var conflict=new BgsConflict{Type=Type(attacker,defender),A=attacker.Name,B=defender.Name,Phase=Pending,Until=k+o.ConflictPendingTicks,
                StakeA=Stake(s,attacker.Name),StakeB=Stake(s,defender.Name),Start=k};
            s.Conflicts.Add(conflict);
            policy?.Started(s,conflict,k);
            busy.Add(a.Name);busy.Add(b.Name);changed=true;
        }
        if(policy is not null&&policy.Declare(s,k,o,busy))changed=true;
        foreach(var f in free.Where(f=>f.Influence>o.ExpansionAbove&&s.Timers.All(t=>t.Faction!=f.Name||t.Kind!=Expansion)&&s.Timers.Count<MaximumTimers))
        {s.Timers.Add(new(){Faction=f.Name,Kind=Expansion,Phase=Pending,Until=k+o.ExpansionPendingTicks});changed=true;}
        foreach(var f in free.Where(f=>!f.Native&&f.Influence<o.RetreatBelow&&!Owns(s,f.Name)&&!busy.Contains(f.Name)
            &&s.Timers.All(t=>t.Faction!=f.Name||t.Kind!=Retreat)&&s.Timers.Count<MaximumTimers&&(policy is null||policy.MayRetreat(s,f))))
        {s.Timers.Add(new(){Faction=f.Name,Kind=Retreat,Phase=Pending,Until=k+o.RetreatPendingTicks});changed=true;}
        // 5. Live impact (online.economy.liveImpact): levels decay and move; a level past its threshold starts a state (documents show that; the levels alone change none).
        if(impact is not null&&LiveImpact.Step(s,k,effects,impact))changed=true;
        return changed||s.Factions.Any(f=>!f.Gone&&(!before.TryGetValue(f.Name,out var v)||v!=f.Influence));
    }

    /// <summary>
    /// The end of an intervention's active window (spec 4.2.4, 5.5): a ready timer emits the expansion with its target and arrival (the host places it and taxes the
    /// source by the outcome); one that never reached the threshold emits nothing and pays the failure tax. A directed natural expansion keeps its own 15% tax
    /// either way. Both recover for the usual ticks.
    /// </summary>
    private static void EndDirected(BgsSystemState s,BgsTimer t,BgsFaction f,long k,BgsOptions o,List<BgsExpansion> expansions,BgsWarPolicy? policy)
    {
        if(t.Directed)
        {
            var tax=Math.Min(o.ExpansionTax,f.Influence-o.Floor);
            if(policy is null||!policy.ExpansionTax(s,f,tax,o))Shift(s,f,-tax,o);
        }
        else if(!t.Ready)Tax(s,t,InterventionModel.FailedTax,o);
        if(t.Ready)expansions.Add(new(s.Address,f.Name,f.Government,f.Allegiance,k,t.Target,t.Arrival,t.Intervention));
        t.Phase=Recovering;t.Until=k+o.ExpansionRecoveringTicks;
    }
    /// <summary>A faction in a pending or active conflict (its influence is locked equal to its rival's).</summary>
    internal static bool Locked(BgsSystemState s,string faction)=>s.Conflicts.Any(c=>c.Phase!=Recovering&&(c.A==faction||c.B==faction));
    /// <summary>
    /// An intervention's source tax (spec 5.5): taken now through the unlocked factions, or, while the faction is locked in a conflict (taking it would break the
    /// equal-and-locked pair, I-9), kept on its timer for the first free recovering tick. Never below the floor.
    /// </summary>
    internal static void Tax(BgsSystemState s,BgsTimer t,double amount,BgsOptions o)
    {
        if(amount<=0||s.Factions.FirstOrDefault(x=>x.Name==t.Faction&&!x.Gone) is not {} f)return;
        if(Locked(s,f.Name)){t.DeferredTax=Round(amount);return;}
        Shift(s,f,-Math.Min(amount,Math.Max(0,f.Influence-o.Floor)),o);
    }
    /// <summary>
    /// The host's tax on an intervention source after its placement (arrived: <see cref="InterventionModel.ArrivedTax"/>, refused: the failure tax): as <see cref="Tax"/>,
    /// then the free factions are rounded and the document version and stamp move (one second past the last, never past <paramref name="nowUnix"/>). False when the
    /// timer is gone.
    /// </summary>
    public static bool TaxIntervention(BgsSystemState s,string intervention,double amount,BgsOptions? options=null,long nowUnix=long.MaxValue)
    {
        options??=BgsOptions.Default;
        // A directed natural expansion already paid its own tax at the end of its window.
        if(s.Timers.FirstOrDefault(t=>t.Intervention==intervention) is not {} timer||timer.Directed)return false;
        Tax(s,timer,amount,options);
        var free=Unlocked(s);
        Settle(free,free.Sum(x=>x.Influence));
        s.Version++;
        s.Stamp=Math.Min(nowUnix,Math.Max(s.Stamp+1,TickUnix(s.Address,s.Tick,options)));
        return true;
    }

    /// <summary>The per-faction chance q with q·(1 − (1 − q)^(n − 1)) = <paramref name="share"/> (bisection; 0 for fewer than two factions).</summary>
    public static double MoverChance(int factions,double share)
    {
        if(factions<2||share<=0)return 0;
        double low=0,high=1;
        for(var i=0;i<40;i++){var q=(low+high)/2;if(q*(1-Math.Pow(1-q,factions-1))<share)low=q;else high=q;}
        return high;
    }
    /// <summary>Ends a conflict: the winner (more won days; a tie is a draw) takes the loser's stake, the swing moves between the two, both recover.</summary>
    private static void Finish(BgsSystemState s,BgsConflict c,long k,BgsOptions o)
    {
        c.Phase=Recovering;c.Until=k+o.ConflictRecoveringTicks;
        c.Winner=c.WonA>c.WonB?c.A:c.WonB>c.WonA?c.B:"";
        EndContest(s,c.A,c.B);
        if(c.Winner.Length==0)return;
        var loser=c.Winner==c.A?c.B:c.A;var stake=c.Winner==c.A?c.StakeB:c.StakeA;
        if(stake!=0&&s.Assets.FirstOrDefault(a=>a.Market==stake) is {} asset)
        {
            // The system changes hands when the controller loses its highest-ranked asset (the one it staked for control).
            if(loser==s.Controller&&Stake(s,loser)==stake)s.Controller=c.Winner;
            asset.Owner=c.Winner;
        }
        var w=s.Factions.First(f=>f.Name==c.Winner);var l=s.Factions.First(f=>f.Name==loser);
        var swing=Math.Max(0,Math.Min(o.PostConflictSwing,l.Influence-o.Floor));
        w.Influence=Round(w.Influence+swing);l.Influence=Round(l.Influence-swing);
    }
    // ------------------------------------------------------------------ settlement capture (ONF-20, owner MOD, POLICY)

    /// <summary>
    /// One capture point for <paramref name="winner"/> at a settlement (GROUND-CONFLICT-ZONES.md "Settlement capture", every rule POLICY):
    /// the side's points rise by 1; at <see cref="BgsOptions.CaptureWins"/> the side holds the settlement: its asset owner becomes the side
    /// (a capture when that changes the owner) and both sides' points reset. A held settlement is <see cref="BgsSettlement.Secured"/> when the side
    /// is the commander's side there. <paramref name="run"/> (a zone run key) is counted once per settlement; <paramref name="ally"/> /
    /// <paramref name="enemy"/> record the commander's side of that run; <paramref name="owner"/> names the owner of a settlement that is no
    /// asset. Null when nothing was counted (a repeated run, invalid names, a full table). Bumps <see cref="BgsSystemState.Version"/> when the
    /// holder, the secured flag or the owner changed (the document shows them); the caller moves the stamp.
    /// </summary>
    public static BgsSettlementPoint? Point(BgsSystemState s,ulong market,string winner,string loser,long time,string cause,BgsOptions? options=null,
        string run="",string ally="",string enemy="",string owner="")
    {
        options??=BgsOptions.Default;
        if(market==0||winner is not {Length:>0 and <=256}||loser is not {Length:>0 and <=256}||winner==loser
            ||cause is not(CauseMercenary or CauseRetaken or CauseBackground)||run.Length>256||ally.Length>256||enemy.Length>256||owner.Length>256)return null;
        var list=s.Settlements??=[];
        var record=list.FirstOrDefault(x=>x.Market==market);
        if(record is null)
        {
            if(list.Count>=MaximumSettlements)return null;
            list.Add(record=new(){Market=market});
        }
        if(run.Length>0&&record.Run==run)return null;
        if(run.Length>0)record.Run=run;
        if(ally.Length>0){record.Ally=ally;record.Enemy=enemy;}
        var points=record.Points.GetValueOrDefault(winner)+1;
        var asset=s.Assets.FirstOrDefault(a=>a.Market==market);
        var previous=asset is {Owner.Length:>0}?asset.Owner:record.Holder.Length>0?record.Holder:owner;
        if(points<options.CaptureWins)
        {
            if(record.Points.ContainsKey(winner)||record.Points.Count<MaximumPointSides)record.Points[winner]=points;
            return new(market,winner,loser,points,false,false,previous,record.Secured);
        }
        record.Points.Clear();
        var secured=record.Ally.Length>0&&winner==record.Ally;
        var captured=previous!=winner;
        if(record.Holder!=winner||record.Secured!=secured||captured)s.Version++;
        record.Holder=winner;record.Secured=secured;
        if(asset is not null)asset.Owner=winner;
        if(captured){record.Captures++;record.Cause=cause;record.Previous=previous;record.At=Math.Max(0,time);}
        return new(market,winner,loser,points,true,captured,previous,secured);
    }
    /// <summary>Settlements the commander's side holds against its war opponent (ConflictZones serves them as plain settlements while that
    /// pair is at war): market → (holder, opponent). A settlement whose asset owner moved since (a war's stake) is not listed.</summary>
    public static IReadOnlyDictionary<ulong,(string Holder,string Opponent)> Secured(BgsSystemState s)=>(s.Settlements??[])
        .Where(x=>x.Secured&&x.Holder.Length>0&&x.Enemy.Length>0&&(s.Assets.FirstOrDefault(a=>a.Market==x.Market) is not {} asset||asset.Owner==x.Holder))
        .ToDictionary(x=>x.Market,x=>(x.Holder,x.Enemy));
    /// <summary>
    /// POLICY (ONF-20): the side that won a war day gains one point at one settlement of the day's loser (an onFootSettlement asset the loser
    /// owns and the commander's side has not secured), chosen deterministically from (system, day, pair): settlements change hands slowly
    /// without the commander, under the same rule.
    /// </summary>
    internal static void BackgroundPoint(BgsSystemState s,BgsConflict c,bool aWon,long k,BgsOptions o)
    {
        var (winner,loser)=aWon?(c.A,c.B):(c.B,c.A);
        var secured=(s.Settlements??[]).Where(x=>x.Secured).Select(x=>x.Market).ToHashSet();
        var candidates=s.Assets.Where(a=>a.Rank==SettlementRank&&a.Owner==loser&&!secured.Contains(a.Market)).OrderBy(a=>a.Market).ToArray();
        if(candidates.Length==0)return;
        var pick=candidates[Math.Min(candidates.Length-1,(int)(Unit(s.Address,k,"settlement|"+c.A+"|"+c.B)*candidates.Length))];
        Point(s,pick.Market,winner,loser,TickUnix(s.Address,k,o),CauseBackground,o);
    }
    /// <summary>A war between <paramref name="a"/> and <paramref name="b"/> ended: their points lapse and the settlements the commander's side
    /// secured in it are targets again in a later war (rule 7: the holder and the owner stay).</summary>
    internal static void EndContest(BgsSystemState s,string a,string b)
    {
        foreach(var x in s.Settlements??[])
        {
            x.Points.Remove(a);x.Points.Remove(b);
            if(x.Ally==a&&x.Enemy==b||x.Ally==b&&x.Enemy==a){x.Secured=false;x.Ally="";x.Enemy="";}
        }
    }

    /// <summary>Election for the same ethos (anarchies always fight), civil war when both are native, else war (sinc / Novaforce ethos table).</summary>
    public static string Type(BgsFaction a,BgsFaction b)=>a.Ethos==b.Ethos&&a.Ethos!="crim"?Election:a.Native&&b.Native?CivilWar:War;
    /// <summary>The faction's stake: its highest-ranked asset (pack order on ties; StarsystemOverlay rule, official stakes 30/31); 0 when it owns none.</summary>
    public static ulong Stake(BgsSystemState s,string faction)=>s.Assets.Where(a=>a.Owner==faction).OrderBy(a=>a.Rank).FirstOrDefault()?.Market??0;
    internal static bool Owns(BgsSystemState s,string faction)=>s.Assets.Any(a=>a.Owner==faction);
    /// <summary>A retreated faction leaves: its influence goes to the unlocked factions in proportion. False (nothing changed) when there is no
    /// unlocked faction with influence to receive it, so the system total is never lost.</summary>
    internal static bool Remove(BgsSystemState s,BgsFaction f)
    {
        var others=Unlocked(s,f);
        var total=others.Sum(x=>x.Influence);
        if(total<=0)return false;
        var kept=total+f.Influence;
        foreach(var x in others)x.Influence+=f.Influence*x.Influence/total;
        f.Gone=true;f.Influence=0;f.Impact=null;
        Settle(others,kept);
        s.Effects.Remove(f.Name);
        return true;
    }
    /// <summary>Moves <paramref name="delta"/> of influence to (or from) one faction; the other unlocked factions pay (or receive) in proportion.</summary>
    private static void Shift(BgsSystemState s,BgsFaction f,double delta,BgsOptions o)
    {
        var others=Unlocked(s,f);
        if(others.Count==0||delta==0)return;
        if(delta>0)
        {
            var room=others.Sum(x=>Math.Max(0,x.Influence-o.Floor));
            delta=Math.Min(delta,room);if(delta<=0)return;
            foreach(var x in others)x.Influence-=delta*Math.Max(0,x.Influence-o.Floor)/room;
            f.Influence+=delta;
        }
        else
        {
            var take=Math.Min(-delta,Math.Max(0,f.Influence-o.Floor));
            var total=others.Sum(x=>x.Influence);if(take<=0||total<=0)return;
            foreach(var x in others)x.Influence+=take*x.Influence/total;
            f.Influence-=take;
        }
    }
    private static void Floor(List<BgsFaction> free,double floor)
    {
        var deficit=free.Where(f=>f.Influence<floor).Sum(f=>floor-f.Influence);
        if(deficit<=0)return;
        var room=free.Where(f=>f.Influence>floor).Sum(f=>f.Influence-floor);
        foreach(var f in free)f.Influence=f.Influence<floor?floor:room>0?f.Influence-deficit*(f.Influence-floor)/room:f.Influence;
    }
    /// <summary>Rounds to 6 decimals (persisted precision) and puts the rounding residue on the largest faction, so the free total is kept.</summary>
    internal static void Settle(List<BgsFaction> free,double total)
    {
        foreach(var f in free)f.Influence=Round(Math.Clamp(f.Influence,0,1));
        var residue=Round(Round(total)-free.Sum(f=>f.Influence));
        if(residue!=0&&free.MaxBy(f=>f.Influence) is {} top)top.Influence=Round(top.Influence+residue);
    }
    private static int Compare(double a,double b)=>Math.Abs(a-b)<1e-9?0:a>b?1:-1;
    public static double Round(double value)=>Math.Round(value,6,MidpointRounding.AwayFromZero);

    /// <summary>
    /// Adds an expanding faction to a target state at the arrival influence (the unlocked factions pay in proportion). False, with nothing
    /// changed, when it cannot join: 7 factions, already present, or the unlocked factions cannot pay the full arrival above the floor (all
    /// locked in conflicts). The change stamp moves to the target's current tick (at least one second past the previous stamp, never past
    /// <paramref name="nowUnix"/>), so a client holding the earlier document refetches it.
    /// </summary>
    public static bool Arrive(BgsSystemState target,BgsExpansion expansion,BgsOptions? options=null,long nowUnix=long.MaxValue)
    {
        options??=BgsOptions.Default;
        if(target.Factions.Count(f=>!f.Gone)>=7||target.Factions.Any(f=>f.Name==expansion.Faction&&!f.Gone))return false;
        if(Unlocked(target).Where(x=>x.Name!=expansion.Faction).Sum(x=>Math.Max(0,x.Influence-options.Floor))<options.ExpansionArrival)return false;
        var f=target.Factions.FirstOrDefault(x=>x.Name==expansion.Faction);
        if(f is null)
        {
            if(target.Factions.Count>=MaximumFactions)return false;
            target.Factions.Add(f=new(){Name=expansion.Faction,Added=true,Government=expansion.Government,Allegiance=expansion.Allegiance,
                Ethos=StarsystemDocumentBuilder.FactionType(StarsystemDocumentBuilder.Government(expansion.Government),StarsystemDocumentBuilder.Code(expansion.Allegiance))});
        }
        f.Gone=false;f.Influence=0;f.Native=false;
        Shift(target,f,options.ExpansionArrival,options);
        var free=Unlocked(target);
        Settle(free,free.Sum(x=>x.Influence));
        f.Base=f.Influence;target.Version++;
        target.Stamp=Math.Min(nowUnix,Math.Max(target.Stamp+1,TickUnix(target.Address,target.Tick,options)));
        return true;
    }

    // ------------------------------------------------------------------ overlay

    public static BgsSystemView View(BgsSystemState s,BgsOptions? options=null)
    {
        options??=BgsOptions.Default;
        var factions=s.Factions.Where(f=>!f.Gone).Select(f=>
        {
            var (active,pending,recovering)=Phases(s,f.Name);
            return new BgsFactionView(f.Name,f.Influence,active,pending,recovering);
        }).ToArray();
        var conflicts=s.Conflicts.Select(c=>new BgsConflictView(c.Type,c.A,c.B,c.Phase,c.Fought,c.WonA,c.WonB,c.Winner,c.StakeA,c.StakeB,c.ActiveSinceUnix)).ToArray();
        return new(s.Address,s.Tick,TickUnix(s.Address,s.Tick,options),s.Stamp,s.Version,s.Controller,factions,conflicts,
            s.Assets.ToDictionary(a=>a.Market,a=>a.Owner));
    }
    /// <summary>The managed state codes of a faction by phase (conflicts first, then expansion/retreat).</summary>
    private static (string[] Active,string[] Pending,string[] Recovering) Phases(BgsSystemState s,string name)
    {
        string[] Of(string phase)=>s.Conflicts.Where(c=>c.Phase==phase&&(c.A==name||c.B==name)).Select(c=>c.Type)
            .Concat(s.Timers.Where(t=>t.Phase==phase&&t.Faction==name).Select(t=>t.Kind)).Distinct().ToArray();
        return (Of(Active),Of(Pending),Of(Recovering));
    }

    /// <summary>
    /// The pack system with the state applied: influences and managed states of the simulated factions (their other pack states are kept),
    /// retreated factions removed, arrived factions added, market owners and the controller after conflicts, conflicts with day counters
    /// (<see cref="SystemEconomy.BgsConflicts"/>), the change stamp, and the snapshot's controller and names for faction ids.
    /// </summary>
    public static SystemEconomy Apply(SystemEconomy pack,BgsSystemState s)
    {
        var states=s.Factions.ToDictionary(f=>f.Name,StringComparer.Ordinal);
        EconomyFaction Map(EconomyFaction source,BgsFaction f)
        {
            var (active,pending,recovering)=Phases(s,f.Name);
            static string[] Keep(IEnumerable<string> list)=>list.Where(x=>!Managed(x)).ToArray();
            string[] Labelled(IEnumerable<string> codes)=>codes.Select(code=>Labels[code]).ToArray();
            var activeStates=Labelled(active).Concat(Keep(source.ActiveStates)).ToArray();
            var state=active.Length>0?Labels[active[0]]:Managed(source.State)?Keep(source.ActiveStates).FirstOrDefault()??"None":source.State;
            return source with{Influence=f.Influence,State=state,ActiveStates=activeStates,PendingStates=Labelled(pending).Concat(Keep(source.PendingStates)).ToArray(),
                RecoveringStates=Labelled(recovering).Concat(Keep(source.RecoveringStates)).ToArray(),Impact=f.Impact};
        }
        var factions=new List<EconomyFaction>();
        foreach(var source in pack.Factions)
        {
            if(!states.TryGetValue(source.Name,out var f)){factions.Add(source);continue;}
            if(!f.Gone)factions.Add(Map(source,f));
        }
        foreach(var f in s.Factions.Where(f=>f.Added&&!f.Gone&&pack.Factions.All(p=>p.Name!=f.Name)))
            factions.Add(Map(new EconomyFaction(f.Name,"None",[]){Allegiance=f.Allegiance,Government=f.Government},f));
        var owners=s.Assets.ToDictionary(a=>a.Market,a=>a.Owner);
        var markets=pack.Markets.Select(m=>
        {
            var owner=owners.TryGetValue(m.MarketId,out var o)&&o.Length>0?o:m.ControllingFaction;
            var faction=factions.FirstOrDefault(f=>f.Name==owner);
            if(owner==m.ControllingFaction&&(faction is null||!states.ContainsKey(owner)))return m;
            return m with{ControllingFaction=owner,ControllingFactionState=faction?.State??m.ControllingFactionState};
        }).ToArray();
        var controllerName=s.Controller.Length>0?s.Controller:pack.ControllingFaction?.Name??"";
        var controller=factions.FirstOrDefault(f=>f.Name==controllerName)??pack.ControllingFaction;
        // A surface-cut view (Economy.SurfaceCut): the state was seeded from the raw pack, so its controller may own only cut markets; the outward
        // view follows the cut's controller rule over the remaining markets (the state itself is unchanged, so switching the cut off restores it).
        if(pack.SurfaceCutMarkets>0&&SurfaceCut.Successor(controller?.Name,markets,factions) is {} successor)controller=successor;
        var changedHands=controller is not null&&controller.Name!=pack.ControllingFaction?.Name;
        var conflicts=s.Conflicts.Select(c=>new BgsConflictView(c.Type,c.A,c.B,c.Phase,c.Fought,c.WonA,c.WonB,c.Winner,c.StakeA,c.StakeB,c.ActiveSinceUnix)).ToArray();
        return pack with
        {
            Factions=factions,ControllingFaction=controller,Markets=markets,BgsConflicts=conflicts,BgsStamp=s.Stamp,BgsVersion=s.Version,SecuredSettlements=Secured(s),
            Allegiance=changedHands&&controller!.Allegiance.Length>0?controller.Allegiance:pack.Allegiance,
            Government=changedHands&&controller!.Government.Length>0?controller.Government:pack.Government,
            IdentityController=pack.IdentityController??pack.ControllingFaction?.Name??"",
            IdentityNames=pack.IdentityNames.Count>0?pack.IdentityNames.Concat(s.Factions.Select(f=>f.Name)).Distinct(StringComparer.Ordinal).ToArray()
                :pack.Factions.Select(f=>f.Name).Concat(s.Factions.Select(f=>f.Name)).Distinct(StringComparer.Ordinal).ToArray(),
        };
    }

    // ------------------------------------------------------------------ deterministic draws

    /// <summary>A uniform draw in [0,1) from (system, tick, purpose): the same inputs always give the same value.</summary>
    public static double Unit(ulong address,long tick,string purpose)
    {
        var h=14695981039346656037UL;
        foreach(var c in purpose){h^=c;h*=1099511628211UL;}
        return (Mix(Mix(address^0x9E37_79B9_7F4A_7C15UL)^Mix((ulong)tick)^h)>>11)*(1.0/(1UL<<53));
    }
    private static ulong Mix(ulong z)
    {
        z+=0x9E37_79B9_7F4A_7C15UL;
        z=(z^(z>>30))*0xBF58_476D_1CE4_E5B9UL;z=(z^(z>>27))*0x94D0_49BB_1331_11EBUL;
        return z^(z>>31);
    }
    internal static string Text(long value)=>value.ToString(CultureInfo.InvariantCulture);
}
