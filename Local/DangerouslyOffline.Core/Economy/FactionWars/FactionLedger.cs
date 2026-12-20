using System.Text.Json;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.Core.Economy.FactionWars;

/// <summary>One faction's money and war state (docs/faction-wars/SPEC-2026-11-20.md 3, 6.4). MCr. Compact keys like edo-bgs/1.</summary>
public sealed class FactionRecord
{
    [JsonPropertyName("t")]public double Treasury{get;set;}
    /// <summary>War debt (≥ 0): desperate war spending past the treasury, down to the floor; interest daily; half of income repays it first.</summary>
    [JsonPropertyName("d")]public double Debt{get;set;}
    [JsonPropertyName("w")]public double Weariness{get;set;}
    /// <summary>Last tick the record spent, was attacked or fought (pruning).</summary>
    [JsonPropertyName("a")]public long Active{get;set;}
    /// <summary>Last daily income (MCr), for the floor, budgets and pruning.</summary>
    [JsonPropertyName("i")]public double Income{get;set;}
    /// <summary>War mission rewards paid today and the tick of "today" (the daily mission budget resets at the tick).</summary>
    [JsonPropertyName("p")]public double Paid{get;set;}
    [JsonPropertyName("pk")]public long PaidTick{get;set;}
    /// <summary>Revanche: the faction that last beat this one in a decided war, and the tick.</summary>
    [JsonPropertyName("rv")]public string Revanche{get;set;}="";
    [JsonPropertyName("rk")]public long RevancheTick{get;set;}
    /// <summary>Markets captured recently (market → tick), for integration N.</summary>
    [JsonPropertyName("cp")]public Dictionary<ulong,long>? Captured{get;set;}
    /// <summary>Tick of the faction's last foothold campaign (Q11: at most one per <see cref="FactionWarOptions.FootholdOutsiderDays"/>).</summary>
    [JsonPropertyName("fh")]public long LastFoothold{get;set;}
}

/// <summary>Per (system, pair) cooldown: the pair cannot fight in that system before <see cref="Until"/>.</summary>
public sealed class PairCooldown
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("a")]public string A{get;set;}="";
    [JsonPropertyName("b")]public string B{get;set;}="";
    [JsonPropertyName("u")]public long Until{get;set;}
    /// <summary>Round 4 (FW-D43): the pair fought here until this tick + 30 days (a small penalty in target choice); 0: no memory.</summary>
    [JsonPropertyName("r")]public long Recent{get;set;}
}

/// <summary>A war of a system nobody simulates (6.8): the same stage machine, background battles only.</summary>
public sealed class StrategicWar
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("y")]public string Type{get;set;}=BgsModel.War;
    [JsonPropertyName("a")]public string A{get;set;}="";
    [JsonPropertyName("b")]public string B{get;set;}="";
    [JsonPropertyName("sg")]public int Stage{get;set;}
    [JsonPropertyName("sd")]public int StageDay{get;set;}
    [JsonPropertyName("d")]public int Fought{get;set;}
    [JsonPropertyName("wa")]public int WonA{get;set;}
    [JsonPropertyName("wb")]public int WonB{get;set;}
    [JsonPropertyName("oa")]public double OpenA{get;set;}
    [JsonPropertyName("ob")]public double OpenB{get;set;}
    [JsonPropertyName("hp")]public bool Hot{get;set;}
    [JsonPropertyName("os")]public bool OneSided{get;set;}
    [JsonPropertyName("ka")]public ulong StakeA{get;set;}
    [JsonPropertyName("kb")]public ulong StakeB{get;set;}
    [JsonPropertyName("st")]public long Start{get;set;}
    [JsonPropertyName("u")]public long Until{get;set;}
    /// <summary>Adopted from the pack snapshot (its pack state is replaced on seeding); concluded adopted wars stay as Done until then.</summary>
    [JsonPropertyName("pk")]public bool Pack{get;set;}
    [JsonPropertyName("dn")]public bool Done{get;set;}
    [JsonPropertyName("w")]public string Winner{get;set;}="";
    internal object MemberwiseCopy()=>MemberwiseClone();
    internal WarProgress Progress=>new(){Stage=Stage,StageDay=StageDay,Fought=Fought,WonA=WonA,WonB=WonB,OpenA=OpenA,OpenB=OpenB,Hot=Hot,OneSided=OneSided};
    internal void Store(WarProgress p){Stage=p.Stage;StageDay=p.StageDay;Fought=p.Fought;WonA=p.WonA;WonB=p.WonB;OpenA=p.OpenA;OpenB=p.OpenB;Hot=p.Hot;OneSided=p.OneSided;}
}

/// <summary>An asset owner change from a strategic war (6.8), applied by Seed after the pack owners.</summary>
public sealed class OwnerDelta
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("m")]public ulong Market{get;set;}
    [JsonPropertyName("o")]public string Owner{get;set;}="";
    [JsonPropertyName("c")]public bool Controller{get;set;}
}

/// <summary>The persisted edo-fw/1 map (3): sparse faction records, cooldowns, strategic wars, owner deltas.</summary>
public sealed class FactionWarState
{
    public const string Format="edo-fw/1";
    [JsonPropertyName("f")]public string Version{get;set;}=Format;
    [JsonPropertyName("r")]public Dictionary<string,FactionRecord> Records{get;set;}=new(StringComparer.Ordinal);
    [JsonPropertyName("cd")]public List<PairCooldown> Cooldowns{get;set;}=[];
    [JsonPropertyName("sw")]public List<StrategicWar> Wars{get;set;}=[];
    [JsonPropertyName("ao")]public List<OwnerDelta> Owners{get;set;}=[];
    /// <summary>Policy state that must survive a restart (coordinator A5): declared-war pre-war splits, supporters, foothold campaigns, recent war ticks.</summary>
    [JsonPropertyName("ds")]public List<DeclaredShare> Declared{get;set;}=[];
    [JsonPropertyName("sp")]public List<SupporterRecord> Supporters{get;set;}=[];
    [JsonPropertyName("fc")]public List<CampaignRecord> Campaigns{get;set;}=[];
    [JsonPropertyName("lw")]public List<LastWarTick> LastWars{get;set;}=[];
    /// <summary>Strategic arrivals (Q6): expansions into unsimulated systems, applied by Seed.</summary>
    [JsonPropertyName("ar")]public List<ArrivalRecord> Arrivals{get;set;}=[];
    /// <summary>War stories (FW-D38..FW-D40): cause, chain, facts, published beats, credits of every running war.</summary>
    [JsonPropertyName("st")]public List<StoryRecord> Stories{get;set;}=[];
    /// <summary>The tick each commander key was last named in the news (FW-D40 rarity).</summary>
    [JsonPropertyName("hk")]public Dictionary<string,long> Heroes{get;set;}=new(StringComparer.Ordinal);
    /// <summary>The tick of the first daily pass: a governance record that is not written is the replay of the pack from this day (6.10).</summary>
    [JsonPropertyName("fd")]public long FirstDay{get;set;}
    /// <summary>S3 (spec 10.1): what the daily pass left for the ticks of its day and what the ticks journaled until the day closes; null before the first pass.</summary>
    [JsonPropertyName("dy")]public FactionWarDay? Day{get;set;}
    /// <summary>S3 P7 (FW-D42 Q6, FW-D43 Q4): the factions each commander key fought for and the last tick, for the news audience; kept 30 days.</summary>
    [JsonPropertyName("ff")]public Dictionary<string,List<FoughtFor>>? FoughtFor{get;set;}
}
public sealed class FoughtFor
{
    [JsonPropertyName("f")]public string Faction{get;set;}="";
    [JsonPropertyName("k")]public long Tick{get;set;}
}

/// <summary>
/// S3 (docs/faction-wars/SPEC-2026-11-20.md 10.1): the day section of edo-fw/1. On a server the daily pass and the ticks of its day run in different
/// transactions, so everything the pass hands to the ticks (declarations, foothold arrivals, wars to ignite, the anchors' quiet days) and everything the
/// ticks journal for the day's close (spending, bond changes, presence changes, the keys already applied, what each tick consumed) is stored here.
/// </summary>
public sealed class FactionWarDay
{
    /// <summary>The tick of the last daily pass (its idempotency key is (pass, tick): it runs at most once per game day).</summary>
    [JsonPropertyName("k")]public long Tick{get;set;}
    /// <summary>The id of the day's tables (a host shares them by it; a digest of the pass's map, null in the harness).</summary>
    [JsonPropertyName("id")]public string? Id{get;set;}
    /// <summary>The pack wars of unsimulated systems were adopted (the strategic tier's first pass, once).</summary>
    [JsonPropertyName("ad")]public bool Adopted{get;set;}
    [JsonPropertyName("dc")]public List<DayPair>? Declarations{get;set;}
    [JsonPropertyName("ig")]public List<DayPair>? Ignite{get;set;}
    [JsonPropertyName("fa")]public List<DayArrival>? Arrivals{get;set;}
    [JsonPropertyName("qt")]public Dictionary<ulong,int>? Quiet{get;set;}
    [JsonPropertyName("pd")]public Dictionary<string,int>? Presence{get;set;}
    [JsonPropertyName("jn")]public List<DaySpend>? Journal{get;set;}
    [JsonPropertyName("bj")]public List<RelationDelta>? Bonds{get;set;}
    /// <summary>The (system, tick) keys whose effects are journaled; a tick replayed with a key already here journals nothing again.</summary>
    [JsonPropertyName("ky")]public List<DayKey>? Keys{get;set;}
    /// <summary>What each (system, tick) consumed of the pass's lists, given back to a replay of the same key.</summary>
    [JsonPropertyName("cs")]public List<DayConsumed>? Consumed{get;set;}
}
public sealed class DayPair
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("a")]public string A{get;set;}="";
    [JsonPropertyName("b")]public string B{get;set;}="";
}
public sealed class DayArrival
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("o")]public string Outsider{get;set;}="";
    [JsonPropertyName("i")]public double Influence{get;set;}
    [JsonPropertyName("c")]public double Calm{get;set;}
    /// <summary>Null on legacy rows whose day pass already emitted the arrival. Only keys travel to the placement tick.</summary>
    [JsonPropertyName("st")]public long? CampaignStart{get;set;}
    [JsonPropertyName("hk")]public string[]? HeroKeys{get;set;}
}
public sealed class DaySpend
{
    [JsonPropertyName("f")]public string Faction{get;set;}="";
    [JsonPropertyName("a")]public double Amount{get;set;}
    [JsonPropertyName("b")]public bool MayBorrow{get;set;}
    [JsonPropertyName("w")]public double Weariness{get;set;}
}
public sealed class DayKey
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("k")]public long Tick{get;set;}
}
public sealed class DayConsumed
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("k")]public long Tick{get;set;}
    [JsonPropertyName("dc")]public List<DayPair>? Declarations{get;set;}
    [JsonPropertyName("ig")]public List<DayPair>? Ignite{get;set;}
    [JsonPropertyName("fa")]public List<DayArrival>? Arrivals{get;set;}
}

/// <summary>Relations map edo-fwr/1 (Q5: kept apart from edo-fw/1): the dynamic part per pair.</summary>
public sealed class RelationsState
{
    public const string Format="edo-fwr/1";
    [JsonPropertyName("f")]public string Version{get;set;}=Format;
    [JsonPropertyName("rl")]public List<RelationDelta> Bonds{get;set;}=[];
}
/// <summary>Governance map edo-fwg/1 (Q5): materialized controller-effect records.</summary>
public sealed class GovernanceState
{
    public const string Format="edo-fwg/1";
    [JsonPropertyName("f")]public string Version{get;set;}=Format;
    [JsonPropertyName("gv")]public List<GovernanceRecord> Records{get;set;}=[];
}
public sealed class DeclaredShare
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("a")]public string A{get;set;}="";
    [JsonPropertyName("b")]public string B{get;set;}="";
    [JsonPropertyName("st")]public long Start{get;set;}
    [JsonPropertyName("v")]public double Share{get;set;}
}
public sealed class SupporterRecord
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("x")]public string Faction{get;set;}="";
    [JsonPropertyName("y")]public string Side{get;set;}="";
}
public sealed class CampaignRecord
{
    [JsonPropertyName("t")]public ulong Target{get;set;}
    [JsonPropertyName("o")]public string Outsider{get;set;}="";
    [JsonPropertyName("st")]public long Start{get;set;}
    [JsonPropertyName("c")]public double Calm{get;set;}
    [JsonPropertyName("d")]public int Days{get;set;}
    [JsonPropertyName("m")]public double Missions{get;set;}
    [JsonPropertyName("cr")]public List<StoryCredit> Credits{get;set;}=[];
}
public sealed class ArrivalRecord
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("n")]public string Faction{get;set;}="";
    [JsonPropertyName("gv")]public string Government{get;set;}="";
    [JsonPropertyName("al")]public string Allegiance{get;set;}="";
    [JsonPropertyName("i")]public double Influence{get;set;}
    [JsonPropertyName("k")]public long Tick{get;set;}
}
public sealed class LastWarTick
{
    [JsonPropertyName("s")]public ulong System{get;set;}
    [JsonPropertyName("k")]public long Tick{get;set;}
}

/// <summary>The dynamic relation of a faction pair (6.6.1).</summary>
public sealed class RelationDelta
{
    [JsonPropertyName("a")]public string A{get;set;}="";
    [JsonPropertyName("b")]public string B{get;set;}="";
    [JsonPropertyName("d")]public double Value{get;set;}
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingDefault,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(FactionWarState))]
[JsonSerializable(typeof(RelationsState))]
[JsonSerializable(typeof(GovernanceState))]
internal partial class FactionWarJsonContext:JsonSerializerContext;

/// <summary>
/// The faction ledger (6.4, FW-R4, FW-R14): sparse records (a faction without one has 10 days of income), daily income, debt and interest,
/// weariness, war spending through a journal applied in a fixed order at day end (so the order systems tick in never matters), mission pay only
/// from a positive treasury, and the compact edo-fw/1 serialization with per-record validation (an invalid record is dropped, not the map).
/// </summary>
public sealed class FactionLedger(FactionWarOptions options)
{
    public FactionWarState State{get;private set;}=new();
    /// <summary>Today's income per faction (all factions, recorded or not), set by <see cref="Credit"/> (a new map each day: a host shares it between the
    /// copies of one day, S3).</summary>
    private IReadOnlyDictionary<string,double> income=new Dictionary<string,double>(StringComparer.Ordinal);
    private readonly List<(string Faction,double Amount,bool MayBorrow,double Weariness)> journal=[];
    private readonly List<(string A,string B,double Delta)> bondJournal=[];
    private readonly Dictionary<(ulong,string,string),long> cooldowns=new();
    private readonly Dictionary<(string,string),double> bonds=new();
    private Dictionary<ulong,GovernanceRecord> governance=new();

    // ---------------------------------------------------------------- S3 (spec 10.1): idempotency keys, the day's journal and the shared day maps
    private readonly HashSet<(ulong System,long Tick)> keys=[];
    /// <summary>True while the current key was already journaled (a tick recomputed after a failed commit or replayed): its spending and bond changes are not journaled twice.</summary>
    public bool Replaying{get;private set;}
    /// <summary>Starts journaling under the key (system, tick); the daily pass uses (0, tick). A key is applied at most once until <see cref="Close"/>.</summary>
    public void BeginKey(ulong system,long tick)=>Replaying=!keys.Add((system,tick));
    public int KeyCount=>keys.Count;
    public int JournalCount=>journal.Count;
    /// <summary>Today's income map (shared read-only by the copies of one day).</summary>
    public IReadOnlyDictionary<string,double> IncomeMap=>income;
    /// <summary>Takes the day's income map computed by the daily pass (S3: a copy of the policy for one transaction reads the pass's map).</summary>
    public void UseIncome(IReadOnlyDictionary<string,double> map)=>income=map;
    /// <summary>The governance records (shared read-only by the copies of one day: only the daily pass changes them, on its own copy, <see cref="ForkGovernance"/>).</summary>
    public Dictionary<ulong,GovernanceRecord> GovernanceMap=>governance;
    public void UseGovernance(Dictionary<ulong,GovernanceRecord> map)=>governance=map;
    /// <summary>Copies every governance record before the daily pass changes them (the previous day's map stays as it was for a pass that does not commit).</summary>
    public void ForkGovernance()=>governance=governance.ToDictionary(x=>x.Key,x=>x.Value.Copy());
    /// <summary>The day's journal for edo-fw/1 (S3: written with the BGS change that caused it, applied by <see cref="Close"/> after a restart too).</summary>
    public (List<DaySpend> Journal,List<RelationDelta> Bonds,List<DayKey> Keys) ExportDay()=>(
        journal.Select(x=>new DaySpend{Faction=x.Faction,Amount=Math.Round(x.Amount,6),MayBorrow=x.MayBorrow,Weariness=Math.Round(x.Weariness,6)}).ToList(),
        bondJournal.Select(x=>new RelationDelta{A=x.A,B=x.B,Value=Math.Round(x.Delta,6)}).ToList(),
        keys.OrderBy(x=>x.System).ThenBy(x=>x.Tick).Select(x=>new DayKey{System=x.System,Tick=x.Tick}).ToList());
    public void ImportDay(IEnumerable<DaySpend>? spends,IEnumerable<RelationDelta>? bondChanges,IEnumerable<DayKey>? applied)
    {
        foreach(var x in spends??[])journal.Add((x.Faction,x.Amount,x.MayBorrow,x.Weariness));
        foreach(var x in bondChanges??[])bondJournal.Add((x.A,x.B,x.Value));
        foreach(var x in applied??[])keys.Add((x.System,x.Tick));
    }
    public int Pruned{get;private set;}
    public int WrittenOff{get;private set;}
    public double WrittenOffAmount{get;private set;}

    public double Income(string faction)=>income.GetValueOrDefault(faction);
    public FactionRecord? Find(string faction)=>State.Records.GetValueOrDefault(faction);
    /// <summary>The treasury (a faction without a record holds 10 days of today's income) and the debt.</summary>
    public double Treasury(string faction)=>State.Records.TryGetValue(faction,out var r)?r.Treasury:options.TreasuryStartDays*Income(faction);
    public double Debt(string faction)=>State.Records.TryGetValue(faction,out var r)?r.Debt:0;
    public double Weariness(string faction)=>State.Records.TryGetValue(faction,out var r)?r.Weariness:0;
    public double DebtFloor(string faction)=>options.DebtFloorDays*Math.Max(0,Income(faction));
    public bool AtDebtFloor(string faction)=>Debt(faction)>0&&Debt(faction)>=DebtFloor(faction)-1e-9;
    /// <summary>6.4 weariness factor of income.</summary>
    public double WearinessFactor(string faction)=>1-Math.Min(options.WearinessIncomeMax,options.WearinessIncomeSlope*Weariness(faction));

    /// <summary>The record of a faction, created at its default (10 days of income) on first touch.</summary>
    public FactionRecord Touch(string faction,long tick)
    {
        if(!State.Records.TryGetValue(faction,out var r))
            State.Records[faction]=r=new(){Treasury=options.TreasuryStartDays*Income(faction),Income=Income(faction),PaidTick=tick};
        r.Active=Math.Max(r.Active,tick);
        return r;
    }

    /// <summary>
    /// Start of a day: today's income per faction (already including weariness); recorded factions are credited (half repays debt first), debt
    /// accrues interest, weariness of factions not at war decays, the treasury is capped at 30 days, idle records are pruned.
    /// </summary>
    public void Credit(IReadOnlyDictionary<string,double> today,IReadOnlySet<string> atWar,long tick)
    {
        var fresh=new Dictionary<string,double>(StringComparer.Ordinal);
        foreach(var (name,value) in today)fresh[name]=Math.Max(0,value);
        income=fresh;
        foreach(var (name,r) in State.Records.OrderBy(x=>x.Key,StringComparer.Ordinal))
        {
            var i=Income(name);r.Income=i;
            if(r.Debt>0)
            {
                r.Debt*=1+options.DebtInterest;
                var repay=Math.Min(r.Debt,options.DebtRepayShare*i);
                r.Debt-=repay;r.Treasury+=i-repay;
                if(r.Debt<1e-9)r.Debt=0;
            }
            else r.Treasury+=i;
            if(today.ContainsKey(name)&&i>0)r.Treasury=Math.Min(r.Treasury,options.TreasuryCapDays*i);
            if(!atWar.Contains(name))r.Weariness=Math.Max(0,r.Weariness-options.WearinessPeaceDecay);
            if(r.PaidTick!=tick){r.Paid=0;r.PaidTick=tick;}
            if(r.Captured is {} cp){foreach(var m in cp.Where(x=>tick-x.Value>=options.IntegrationDays).Select(x=>x.Key).ToArray())cp.Remove(m);if(cp.Count==0)r.Captured=null;}
        }
        // Pruning (3): idle for 30 days with the treasury at (or below) its default, no debt, no weariness, no recent capture: the default holds the same.
        foreach(var name in State.Records.Where(x=>tick-x.Value.Active>=options.PruneIdleDays&&x.Value.Debt==0&&x.Value.Weariness<1e-9&&x.Value.Captured is null
            &&x.Value.Revanche.Length==0&&x.Value.Treasury<=options.TreasuryStartDays*Income(x.Key)+1e-6).Select(x=>x.Key).ToArray())
        {State.Records.Remove(name);Pruned++;}
    }

    /// <summary>War spending of a side (upkeep, commitment, ally support, penalties) and weariness, journaled; applied at <see cref="Close"/>.</summary>
    public void Spend(string faction,double amount,bool mayBorrow,double weariness=0)
    {
        if(Replaying)return;
        if(amount>0||weariness!=0)journal.Add((faction,Math.Max(0,amount),mayBorrow,weariness));
    }
    /// <summary>End of a day: the journal in faction order; a desperate side borrows down to the floor, any other shortfall is written off.</summary>
    public void Close(long tick)
    {
        foreach(var (faction,amount,mayBorrow,weariness) in journal.OrderBy(x=>x.Faction,StringComparer.Ordinal).ThenBy(x=>x.Amount).ThenBy(x=>x.MayBorrow).ThenBy(x=>x.Weariness))
        {
            var r=Touch(faction,tick);
            r.Weariness=Math.Max(0,r.Weariness+weariness);
            var paid=Math.Min(amount,Math.Max(0,r.Treasury));
            r.Treasury-=paid;
            var rest=amount-paid;
            if(rest<=1e-12)continue;
            var room=mayBorrow?Math.Max(0,DebtFloor(faction)-r.Debt):0;
            var borrowed=Math.Min(rest,room);
            r.Debt+=borrowed;
            if(rest-borrowed>1e-9){WrittenOff++;WrittenOffAmount+=rest-borrowed;}
        }
        journal.Clear();
        foreach(var (a,b,delta) in bondJournal.OrderBy(x=>x.A,StringComparer.Ordinal).ThenBy(x=>x.B,StringComparer.Ordinal).ThenBy(x=>x.Delta))Bond(a,b,delta);
        bondJournal.Clear();
        keys.Clear();Replaying=false;
    }

    /// <summary>
    /// A mission reward paid by a faction (FW-D16, FW-R14): from a positive treasury only, the shortfall is written off (allies and donors), never debt.
    /// Returns the offer factor the faction's boards use after this payment (6.4 daily mission budget).
    /// </summary>
    public double Pay(string faction,double reward,long tick)=>PayCapped(faction,reward,tick).Factor;
    /// <summary>Q4: pays one reward under the owner rule: at most 5% of the giver's daily income, and nothing once the day's war rewards reach the
    /// stop line (fewer and smaller missions). Returns what the pilot receives and the offer factor afterwards. Only a positive treasury pays.</summary>
    public (double Paid,double Factor) PayCapped(string faction,double reward,long tick)
    {
        var r=Touch(faction,tick);
        if(r.PaidTick!=tick){r.Paid=0;r.PaidTick=tick;}
        var income=Income(faction);
        var room=Math.Max(0,WarPay.DailyCap(income,options)-r.Paid);
        var given=Math.Min(Math.Max(0,reward),Math.Min(WarPay.RewardCap(income,options),room));
        r.Treasury-=Math.Min(given,Math.Max(0,r.Treasury));
        r.Paid+=given;
        return (given,OfferFactor(faction,tick));
    }
    public double OfferFactor(string faction,long tick)
    {
        var paid=State.Records.TryGetValue(faction,out var r)&&r.PaidTick==tick?r.Paid:0;
        return WarPay.OfferFactor(paid,WarPay.Budget(Income(faction),options),options.MissionBudgetStop);
    }

    /// <summary>Records an asset its new owner captured at <paramref name="tick"/> (integration, 6.4 N).</summary>
    public void Captured(string owner,ulong market,long tick)=>(Touch(owner,tick).Captured??=new())[market]=tick;
    public bool Integrating(string owner,ulong market,long tick)=>State.Records.TryGetValue(owner,out var r)&&r.Captured is {} cp&&cp.TryGetValue(market,out var t)&&tick-t<options.IntegrationDays;
    /// <summary>The loser of a decided war remembers the winner (6.5 rule 7).</summary>
    public void Beaten(string loser,string winner,long tick){var r=Touch(loser,tick);r.Revanche=winner;r.RevancheTick=tick;}
    public bool Revanche(string faction,string target,long tick)=>State.Records.TryGetValue(faction,out var r)&&r.Revanche==target&&tick-r.RevancheTick<options.RevancheDays;

    // ---------------------------------------------------------------- cooldowns (6.7)
    private static (ulong,string,string) Key(ulong system,string a,string b)=>string.CompareOrdinal(a,b)<=0?(system,a,b):(system,b,a);
    public void Cool(ulong system,string a,string b,long until)
    {
        var key=Key(system,a,b);
        cooldowns[key]=Math.Max(until,cooldowns.GetValueOrDefault(key));
    }
    public bool Cooling(ulong system,string a,string b,long tick)=>cooldowns.TryGetValue(Key(system,a,b),out var until)&&tick<until;
    public int CooldownCount=>cooldowns.Count;
    private readonly Dictionary<(ulong,string,string),long> recent=new();
    /// <summary>Round 4 (FW-D43): a war of the pair in this system ended at <paramref name="tick"/>; remembered for <see cref="FactionWarOptions.PairMemoryDays"/>.</summary>
    public void Fought(ulong system,string a,string b,long tick){var key=Key(system,a,b);recent[key]=Math.Max(tick+options.PairMemoryDays,recent.GetValueOrDefault(key));}
    public bool Recently(ulong system,string a,string b,long tick)=>recent.TryGetValue(Key(system,a,b),out var until)&&tick<until;
    /// <summary>Drops expired cooldowns and pair memories (on write, 3).</summary>
    public void Expire(long tick)
    {
        foreach(var key in cooldowns.Where(x=>x.Value<=tick).Select(x=>x.Key).ToArray())cooldowns.Remove(key);
        foreach(var key in recent.Where(x=>x.Value<=tick).Select(x=>x.Key).ToArray())recent.Remove(key);
    }

    // ---------------------------------------------------------------- dynamic relations (6.6.1) and governance (6.10)
    private static (string,string) Pair(string a,string b)=>string.CompareOrdinal(a,b)<=0?(a,b):(b,a);
    public double Bond(string a,string b)=>bonds.GetValueOrDefault(Pair(a,b));
    public int BondCount=>bonds.Count;
    public IEnumerable<(string A,string B)> BondKeys=>bonds.Keys;
    /// <summary>Moves the dynamic relation of a pair, bounded by ±max.</summary>
    public void Bond(string a,string b,double delta)
    {
        if(a==b||delta==0)return;
        var key=Pair(a,b);
        bonds[key]=Math.Clamp(bonds.GetValueOrDefault(key)+delta,-options.DynamicMaximum,options.DynamicMaximum);
    }
    /// <summary>A bond change from a system's tick, applied at <see cref="Close"/> in a fixed order (relations read during the day stay as they began).</summary>
    public void BondLater(string a,string b,double delta){if(!Replaying&&a!=b&&delta!=0)bondJournal.Add(string.CompareOrdinal(a,b)<=0?(a,b,delta):(b,a,delta));}
    /// <summary>A day of decay toward 0 (half-life <see cref="FactionWarOptions.DynamicHalfLifeDays"/>); tiny values are dropped.</summary>
    public void DecayBonds()
    {
        var factor=Math.Pow(0.5,1/options.DynamicHalfLifeDays);
        foreach(var key in bonds.Keys.ToArray()){var v=bonds[key]*factor;if(Math.Abs(v)<0.05)bonds.Remove(key);else bonds[key]=v;}
    }
    public GovernanceRecord? Governance(ulong system)=>governance.GetValueOrDefault(system);
    /// <summary>The governance record of a system. A missing one starts at the first pass's day (the controller then is no fresh controller) and is
    /// replayed to today under the same controller in peace: exactly what an unwritten (not materialized) record held.</summary>
    public GovernanceRecord Govern(ulong system,double security,string controller,GovernmentFamily family,long tick)
    {
        if(State.FirstDay==0)State.FirstDay=tick;
        if(!governance.TryGetValue(system,out var g))
        {
            var first=Math.Min(State.FirstDay,tick);
            governance[system]=g=new(){System=system,Security=security,BaseSecurity=security,Controller=controller,ControllerSince=first-options.NewControllerDays};
            for(var k=first;k<tick;k++)FactionWars.Governance.Day(g,controller,family,false,k,options);
        }
        return g;
    }
    public IReadOnlyCollection<GovernanceRecord> GovernanceRecords=>governance.Values;

    // ---------------------------------------------------------------- persistence
    /// <summary>The compact edo-fw/1 bytes (cooldowns copied in; the bounds of section 3 applied: oldest records/cooldowns beyond the caps are not written).</summary>
    public byte[] Serialize()
    {
        State.Cooldowns=cooldowns.Keys.Union(recent.Keys).Select(k=>(Key:k,Until:cooldowns.GetValueOrDefault(k),Recent:recent.GetValueOrDefault(k)))
            .OrderByDescending(x=>Math.Max(x.Until,x.Recent)).ThenBy(x=>x.Key.Item1).ThenBy(x=>x.Key.Item2,StringComparer.Ordinal).ThenBy(x=>x.Key.Item3,StringComparer.Ordinal)
            .Take(options.MaximumCooldowns).Select(x=>new PairCooldown{System=x.Key.Item1,A=x.Key.Item2,B=x.Key.Item3,Until=x.Until,Recent=x.Recent}).ToList();
        // Money is written to 0.1 MCr, weariness and scores to 0.01 (compact; a reload moves a treasury by at most 0.05 MCr).
        static double R1(double v)=>Math.Round(v,1);static double R2(double v)=>Math.Round(v,2);
        var records=(State.Records.Count<=options.MaximumRecords?State.Records
                :State.Records.OrderByDescending(x=>x.Value.Active).ThenBy(x=>x.Key,StringComparer.Ordinal).Take(options.MaximumRecords).ToDictionary(x=>x.Key,x=>x.Value,StringComparer.Ordinal))
            .ToDictionary(x=>x.Key,x=>new FactionRecord{Treasury=R1(x.Value.Treasury),Debt=R1(x.Value.Debt),Weariness=R2(x.Value.Weariness),Active=x.Value.Active,Income=R1(x.Value.Income),
                Paid=R1(x.Value.Paid),PaidTick=x.Value.PaidTick,Revanche=x.Value.Revanche,RevancheTick=x.Value.RevancheTick,Captured=x.Value.Captured,LastFoothold=x.Value.LastFoothold},StringComparer.Ordinal);
        var written=new FactionWarState{Records=records,
            Cooldowns=State.Cooldowns,Wars=State.Wars.Take(options.MaximumStrategicWars).Select(w=>w.Done
                // A concluded pack war only marks its pair so Seed does not serve the pack state again: the pair is all it needs.
                ?new StrategicWar{System=w.System,A=w.A,B=w.B,Pack=true,Done=true,Type=null!,Winner=w.Winner.Length>0?w.Winner:null!}
                :Compact(w)).ToList(),
            Owners=State.Owners.Take(options.MaximumOwnerDeltas).ToList(),FirstDay=State.FirstDay,
            Declared=State.Declared,Supporters=State.Supporters,Campaigns=State.Campaigns,LastWars=State.LastWars,Arrivals=State.Arrivals,Stories=State.Stories,Heroes=State.Heroes,Day=State.Day,FoughtFor=State.FoughtFor};
        return JsonSerializer.SerializeToUtf8Bytes(written,FactionWarJsonContext.Default.FactionWarState);
    }
    private static StrategicWar Compact(StrategicWar w){var copy=(StrategicWar)w.MemberwiseCopy();copy.OpenA=Math.Round(w.OpenA,2);copy.OpenB=Math.Round(w.OpenB,2);return copy;}
    /// <summary>The relations map edo-fwr/1 (dynamic part only; the static base is derived from the pack).</summary>
    public byte[] SerializeRelations()=>JsonSerializer.SerializeToUtf8Bytes(new RelationsState{Bonds=bonds.OrderBy(x=>x.Key.Item1,StringComparer.Ordinal).ThenBy(x=>x.Key.Item2,StringComparer.Ordinal)
        .Select(x=>new RelationDelta{A=x.Key.Item1,B=x.Key.Item2,Value=Math.Round(x.Value,3)}).ToList()},FactionWarJsonContext.Default.RelationsState);
    /// <summary>The governance map edo-fwg/1 (materialized records only; the others replay from the first day).</summary>
    public byte[] SerializeGovernance()=>JsonSerializer.SerializeToUtf8Bytes(new GovernanceState{Records=governance.Values.Where(g=>g.Materialized).OrderBy(g=>g.System)
        .Select(g=>{var copy=g.Copy();copy.Prosperity=Math.Round(g.Prosperity,4);copy.Security=Math.Round(g.Security,4);return copy;}).ToList()},FactionWarJsonContext.Default.GovernanceState);
    /// <summary>Loads edo-fw/1: a wrong format throws; an invalid record, cooldown, war or delta is dropped (counted), never the whole map.</summary>
    public static FactionLedger Deserialize(ReadOnlySpan<byte> json,FactionWarOptions options,out int dropped)=>Deserialize(json,options,out dropped,default,default);
    /// <summary>Loads edo-fw/1 with the optional relations (edo-fwr/1) and governance (edo-fwg/1) maps.</summary>
    public static FactionLedger Deserialize(ReadOnlySpan<byte> json,FactionWarOptions options,out int dropped,ReadOnlySpan<byte> relations,ReadOnlySpan<byte> governanceJson)
    {
        FactionWarState? state;
        try{state=JsonSerializer.Deserialize(json,FactionWarJsonContext.Default.FactionWarState);}
        catch(JsonException error){throw new InvalidDataException("edo-fw/1 is not valid JSON.",error);}
        if(state is null||state.Version!=FactionWarState.Format)throw new InvalidDataException("edo-fw/1 has another format.");
        static bool Money(double v)=>double.IsFinite(v)&&Math.Abs(v)<1e12;
        static bool Name(string? n)=>n is {Length:>0 and <=256};
        dropped=0;
        var ledger=new FactionLedger(options);
        ledger.State.FirstDay=Math.Max(0,state.FirstDay);
        foreach(var (name,r) in state.Records??[])
        {
            if(!Name(name)||r is null||!Money(r.Treasury)||!Money(r.Debt)||r.Debt<0||!Money(r.Weariness)||r.Weariness<0||!Money(r.Income)||r.Income<0||!Money(r.Paid)||r.Paid<0
               ||r.Revanche is null||r.Revanche.Length>256||r.Captured is {Count:>256}||ledger.State.Records.Count>=options.MaximumRecords){dropped++;continue;}
            ledger.State.Records[name]=r;
        }
        foreach(var c in state.Cooldowns??[])
        {
            if(c is null||c.System==0||!Name(c.A)||!Name(c.B)||c.A==c.B||ledger.cooldowns.Count>=options.MaximumCooldowns){dropped++;continue;}
            if(c.Until>0)ledger.Cool(c.System,c.A,c.B,c.Until);
            if(c.Recent>0)ledger.recent[Key(c.System,c.A,c.B)]=c.Recent;
        }
        foreach(var w in state.Wars??[])
        {
            if(w is {Done:true}){w.Type??=BgsModel.War;w.Winner??="";}
            if(w is null||w.System==0||!Name(w.A)||!Name(w.B)||w.A==w.B||w.Stage is <0 or >3||w.StageDay is <0 or >10||w.Fought is <0 or >10||w.WonA<0||w.WonB<0
               ||!Money(w.OpenA)||!Money(w.OpenB)||w.Type is not(BgsModel.War or BgsModel.CivilWar)||w.Winner is null||ledger.State.Wars.Count>=options.MaximumStrategicWars){dropped++;continue;}
            ledger.State.Wars.Add(w);
        }
        foreach(var d in state.Declared??[]){if(d is null||d.System==0||!Name(d.A)||!Name(d.B)||!double.IsFinite(d.Share)||d.Share is <0 or >1){dropped++;continue;}ledger.State.Declared.Add(d);}
        foreach(var x in state.Supporters??[]){if(x is null||x.System==0||!Name(x.Faction)||!Name(x.Side)){dropped++;continue;}ledger.State.Supporters.Add(x);}
        foreach(var c in state.Campaigns??[]){if(c is null||c.Target==0||!Name(c.Outsider)||c.Days<0||!double.IsFinite(c.Missions)||c.Missions<0||!double.IsFinite(c.Calm)){dropped++;continue;}ledger.State.Campaigns.Add(c);}
        foreach(var w in state.LastWars??[]){if(w is null||w.System==0){dropped++;continue;}ledger.State.LastWars.Add(w);}
        foreach(var x in state.Stories??[])
        {
            if(x is null||x.System==0||!Name(x.A)||!Name(x.B)||x.Cause.Length==0||x.Chain.Length==0||x.Facts is null||x.Published is null||x.Published.Count>64||x.Credits is null||x.Credits.Count>16
               ||ledger.State.Stories.Count>=options.MaximumStrategicWars*4){dropped++;continue;}
            x.Facts=new(x.Facts,StringComparer.Ordinal);ledger.State.Stories.Add(x);
        }
        foreach(var (key,tick) in state.Heroes??[]){if(!Name(key)||ledger.State.Heroes.Count>=options.MaximumRecords){dropped++;continue;}ledger.State.Heroes[key]=tick;}
        foreach(var a in state.Arrivals??[]){if(a is null||a.System==0||!Name(a.Faction)||a.Government is null||a.Allegiance is null||!double.IsFinite(a.Influence)||a.Influence is <=0 or >0.2||ledger.State.Arrivals.Count>=options.MaximumOwnerDeltas){dropped++;continue;}ledger.State.Arrivals.Add(a);}
        var relationsState=relations.IsEmpty?null:Parse(relations,FactionWarJsonContext.Default.RelationsState,RelationsState.Format,x=>x.Version);
        foreach(var b in relationsState?.Bonds??[])
        {
            if(b is null||!Name(b.A)||!Name(b.B)||b.A==b.B||!double.IsFinite(b.Value)||Math.Abs(b.Value)>options.DynamicMaximum+1e-9){dropped++;continue;}
            ledger.bonds[Pair(b.A,b.B)]=b.Value;
        }
        var governanceState=governanceJson.IsEmpty?null:Parse(governanceJson,FactionWarJsonContext.Default.GovernanceState,GovernanceState.Format,x=>x.Version);
        foreach(var g in governanceState?.Records??[])
        {
            if(g is null||g.System==0||!double.IsFinite(g.Prosperity)||g.Prosperity is <0 or >10||!double.IsFinite(g.Security)||g.Security is <0 or >3||g.Controller is null||g.RuinController is null){dropped++;continue;}
            ledger.governance[g.System]=g;
        }
        foreach(var o in state.Owners??[])
        {
            if(o is null||o.System==0||o.Market==0||!Name(o.Owner)||ledger.State.Owners.Count>=options.MaximumOwnerDeltas){dropped++;continue;}
            ledger.State.Owners.Add(o);
        }
        if(state.Day is {} day)ledger.State.Day=ValidDay(day,options,ref dropped);
        foreach(var (key,list) in state.FoughtFor??[])
        {
            if(!Name(key)||list is null||list.Count>64||(ledger.State.FoughtFor?.Count??0)>=options.MaximumRecords||list.Any(x=>x is null||!Name(x.Faction))){dropped++;continue;}
            (ledger.State.FoughtFor??=new(StringComparer.Ordinal))[key]=list;
        }
        return ledger;
    }
    /// <summary>S3: the day section with every invalid entry dropped (counted); a bound past the caps drops the rest of that list.</summary>
    private static FactionWarDay ValidDay(FactionWarDay day,FactionWarOptions options,ref int dropped)
    {
        static bool Name(string? n)=>n is {Length:>0 and <=256};
        static bool Finite(double v)=>double.IsFinite(v)&&Math.Abs(v)<1e12;
        var cap=Math.Max(options.MaximumRecords,options.MaximumCooldowns)*4;
        var bad=0;
        List<T>? Keep<T>(List<T>? list,Func<T,bool> valid,int limit) where T:class
        {
            if(list is null)return null;
            var kept=new List<T>();
            foreach(var x in list){if(x is null||!valid(x)||kept.Count>=limit){bad++;continue;}kept.Add(x);}
            return kept;
        }
        bool Pair(DayPair p)=>p.System!=0&&Name(p.A)&&Name(p.B)&&p.A!=p.B;
        bool Arrival(DayArrival a)
        {
            if(a.System==0||!Name(a.Outsider)||!Finite(a.Influence)||a.Influence is <0 or >1||!Finite(a.Calm))return false;
            // Invalid news metadata must not cancel a valid placement.
            if(a.CampaignStart>day.Tick){a.CampaignStart=null;bad++;}
            if(a.HeroKeys is {} keys&&(a.CampaignStart is null||keys.Length>16||!keys.All(Name))){a.HeroKeys=null;bad++;}
            return true;
        }
        var clean=new FactionWarDay{Tick=day.Tick,Adopted=day.Adopted,Id=day.Id is {Length:>0 and <=64}?day.Id:null,
            Declarations=Keep(day.Declarations,Pair,cap),Ignite=Keep(day.Ignite,Pair,cap),Arrivals=Keep(day.Arrivals,Arrival,cap),
            Journal=Keep(day.Journal,x=>Name(x.Faction)&&Finite(x.Amount)&&x.Amount>=0&&Finite(x.Weariness),cap*4),
            Bonds=Keep(day.Bonds,x=>Name(x.A)&&Name(x.B)&&x.A!=x.B&&Finite(x.Value),cap),
            Keys=Keep(day.Keys,x=>x.Tick>long.MinValue,cap),
            Consumed=Keep(day.Consumed,x=>x.System!=0&&(x.Declarations??[]).All(p=>p is not null&&Pair(p))&&(x.Ignite??[]).All(p=>p is not null&&Pair(p))
                &&(x.Arrivals??[]).All(a=>a is not null&&Arrival(a)),cap)};
        if(day.Quiet is {} quiet){clean.Quiet=[];foreach(var (anchor,days) in quiet){if(anchor==0||days<0||clean.Quiet.Count>=64){bad++;continue;}clean.Quiet[anchor]=days;}}
        if(day.Presence is {} presence){clean.Presence=new(StringComparer.Ordinal);foreach(var (name,delta) in presence){if(!Name(name)||Math.Abs(delta)>10_000||clean.Presence.Count>=cap){bad++;continue;}clean.Presence[name]=delta;}}
        dropped+=bad;
        return clean;
    }
    private static T Parse<T>(ReadOnlySpan<byte> json,System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info,string format,Func<T,string> version) where T:class
    {
        T? value;
        try{value=JsonSerializer.Deserialize(json,info);}
        catch(JsonException error){throw new InvalidDataException(format+" is not valid JSON.",error);}
        if(value is null||version(value)!=format)throw new InvalidDataException(format+" has another format.");
        return value;
    }
}
