using System.Globalization;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// POLICY tuning of the live demand/supply view and the scarcity reward (docs/ECONOMY-LIVE.md section 6; owner decision 2026-11-08: a scarcity
/// multiplier may exceed x2, up to x4 in general and x10 for rare or expensive goods such as complex technology and medicine).
/// </summary>
public sealed record LiveTradeOptions
{
    public static LiveTradeOptions Default{get;}=new();
    /// <summary>Reward multiplier = 1 + RewardScale × (need − 1), clamped to [1, cap]: Outbreak medicines (need 6) pay x4, War weapons (need 3) x2.2.</summary>
    public double RewardScale{get;init;}=0.6;
    public double GeneralCap{get;init;}=4;
    public double HighValueCap{get;init;}=10;
    /// <summary>A good is high-value when its category is listed here, it is a rare good (not created anywhere), or its galactic mean is at least
    /// <see cref="HighValueMeanPrice"/>.</summary>
    public IReadOnlyList<string> HighValueCategories{get;init;}=["Medicines","Technology"];
    public long HighValueMeanPrice{get;init;}=10_000;
    /// <summary>Choice weight = need^NeedExponent × (BaseIntensity + intensity) × sqrt(min(quantity, QuantityCap)): states dominate, the economy type
    /// shapes the rest, and bulk rows do not drown everything else.</summary>
    public double NeedExponent{get;init;}=2;
    public double BaseIntensity{get;init;}=0.25;
    public long QuantityCap{get;init;}=100_000;
    internal void Validate()
    {
        if(!double.IsFinite(RewardScale)||RewardScale is <0 or >10||!double.IsFinite(GeneralCap)||GeneralCap<1||!double.IsFinite(HighValueCap)||HighValueCap<GeneralCap
            ||HighValueMeanPrice<0||!double.IsFinite(NeedExponent)||NeedExponent is <0 or >8||!double.IsFinite(BaseIntensity)||BaseIntensity is <0 or >10||QuantityCap<1)
            throw new ArgumentException("Invalid live trade options.");
    }
}

/// <summary>
/// POLICY: how strongly a state makes a station need a commodity category (1 = no extra need), and which states are crises (docs/ECONOMY-LIVE.md
/// section 5). Directions are EVIDENCE where captured (official Collect offers by giver state: Famine → foods, Outbreak → AdvancedMedicines and
/// ProgenitorCells, Civil Unrest → BattleWeapons 47 of 51; the measured demand multipliers of MarketModel's state table) and the owner's rule
/// for war (weapons, medicine, food). The values are tunable POLICY.
/// </summary>
public static class StateNeeds
{
    private const string Table="""
        famine | foods 6
        outbreak | medicines 6
        war | weapons 3 | medicines 3 | foods 2
        civilwar | weapons 3 | medicines 3 | foods 2
        civilunrest | weapons 4
        naturaldisaster | foods 5 | medicines 6 | machinery 2
        drought | foods 4 | chemicals 2
        blight | foods 4 | medicines 2
        infrastructurefailure | machinery 3 | industrialmaterials 3 | technology 2
        pirateattack | weapons 3 | medicines 2
        terroristattack | medicines 4 | weapons 2
        publicholiday | foods 3 | legaldrugs 4
        lockdown | foods 2 | medicines 2
        boom | consumeritems 2 | technology 2 | machinery 1.5 | foods 1.5
        investment | machinery 2 | industrialmaterials 2 | technology 1.5
        bust | foods 1.5 | medicines 1.5
        expansion | machinery 1.5 | industrialmaterials 1.5
        """;
    private static readonly Dictionary<string,Dictionary<string,double>> needs=Parse();
    private static Dictionary<string,Dictionary<string,double>> Parse()
    {
        var result=new Dictionary<string,Dictionary<string,double>>(StringComparer.Ordinal);
        foreach(var line in Table.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var parts=line.Split('|',StringSplitOptions.TrimEntries);
            result[parts[0]]=parts.Skip(1).Select(cell=>cell.Split(' ')).ToDictionary(cell=>cell[0],cell=>double.Parse(cell[1],CultureInfo.InvariantCulture),StringComparer.Ordinal);
        }
        return result;
    }
    /// <summary>Product of the needs of <paramref name="states"/> for a category (1 without any).</summary>
    public static double Need(IEnumerable<string> states,string category)=>NeedOf(states.Select(MarketModel.NormalizeState).Distinct().ToArray(),MarketModel.NormalizeCategory(category));
    /// <summary><see cref="Need"/> over states and a category already normalized (distinct states); allocation-free.</summary>
    internal static double NeedOf(IReadOnlyList<string> normalizedStates,string normalizedCategory)
    {
        var need=1.0;
        for(var i=0;i<normalizedStates.Count;i++)
            if(needs.TryGetValue(normalizedStates[i],out var row)&&row.TryGetValue(normalizedCategory,out var value))need*=value;
        return need;
    }
    /// <summary>
    /// POLICY crisis table: the evacuation reward factor of a state (0: no evacuation) and whether it calls for aid (commodity donations, rescues).
    /// EVIDENCE for war: every captured evacuation offer was in a system with a War or Civil War faction (33 offers, 3 boards), none elsewhere
    /// (134 passenger offers, 4 boards). INFERRED for the others (no captured board in those states).
    /// </summary>
    public static readonly IReadOnlyDictionary<string,(double Evacuation,bool Aid)> Crises=new Dictionary<string,(double,bool)>(StringComparer.Ordinal)
    {
        ["war"]=(1.25,true),["civilwar"]=(1.5,true),["outbreak"]=(1.5,true),["naturaldisaster"]=(2.0,true),["infrastructurefailure"]=(1.25,true),
        ["terroristattack"]=(1.25,true),["famine"]=(1.25,true),["drought"]=(0,true),["blight"]=(0,true),["pirateattack"]=(0,true),
    };
    /// <summary>The categories a state raises (normalized state; strongest first, the table's order for ties); empty for a state without a row.</summary>
    public static IReadOnlyList<(string Category,double Factor)> NeedsOf(string normalizedState)=>
        needs.TryGetValue(normalizedState,out var row)?row.OrderByDescending(cell=>cell.Value).Select(cell=>(cell.Key,cell.Value)).ToArray():[];
    /// <summary>Whether the state raises the need for any category.</summary>
    public static bool Lists(string state)=>needs.ContainsKey(MarketModel.NormalizeState(state));
    /// <summary>The active states of every faction of a system (normalized, distinct).</summary>
    public static IReadOnlyList<string> SystemStates(SystemEconomy? system)=>system is null?[]
        :system.Factions.SelectMany(f=>f.ActiveStates.Append(f.State)).Select(MarketModel.NormalizeState).Where(s=>s.Length>0&&s!="none").Distinct().ToArray();
    /// <summary>The largest evacuation factor among the system's active states (0: no faction is in an evacuation crisis).</summary>
    public static double Evacuation(SystemEconomy? system)=>SystemStates(system).Select(s=>Crises.TryGetValue(s,out var c)?c.Evacuation:0).DefaultIfEmpty(0).Max();
    /// <summary>True when a faction of the system is in a state that calls for aid.</summary>
    public static bool Aid(SystemEconomy? system)=>SystemStates(system).Any(s=>Crises.TryGetValue(s,out var c)&&c.Aid);
}

/// <summary>One good of a station's view: what it sells (stock) or buys (demand) at its state-scaled equilibrium, the economy intensity and the
/// state need of its category.</summary>
public sealed record TradeGood(uint Commodity,string Symbol,string Category,long Quantity,Intensity Intensity,double Need);

/// <summary>
/// The per-station demand/supply view of the live economy (docs/ECONOMY-LIVE.md section 5): a station SELLS a good with a legal row with stock and
/// a buy price, and BUYS one with a legal row with demand, a sell price and no stock (a pure consumer, EVIDENCE: 102 of 115 official Collect offers
/// asked for such a good, none for a good the giver sells). Quantities are the state-scaled equilibrium (<see cref="MarketModel.Equilibrium"/>) of
/// the simulated states, so a Famine station's food demand is the measured x10. The economy mix and <see cref="EconomyIntensity"/> weight the goods,
/// and the active states set the need (<see cref="StateNeeds"/>). Reused by the mission hooks now and by a later flow layer (sources and sinks).
/// Player deltas are not read (missions see the equilibrium, not one commander's trades).
/// </summary>
public sealed class StationTradeView
{
    public EconomyMarket Market{get;}
    public SystemEconomy System{get;}
    /// <summary>The states the market's rows are scaled by (<see cref="MarketModel.ActiveStates"/>: its owner's).</summary>
    public IReadOnlyList<string> States{get;}
    /// <summary>The states that set the need: <see cref="States"/> plus the owner faction's primary and active states (a market whose pack record
    /// names no state still follows its owner).</summary>
    public IReadOnlyList<string> NeedStates{get;}
    public IReadOnlyDictionary<string,double> Mix{get;}
    public IReadOnlyList<TradeGood> Sells{get;}
    public IReadOnlyList<TradeGood> Buys{get;}
    private readonly EconomyIntensity table;
    private readonly EconomyReference reference;
    private readonly LiveTradeOptions options;
    /// <summary>Per-view memos (a board scores up to 64 destinations × the giver's goods): sold and bought ids, need by category, intensity by id.</summary>
    private readonly HashSet<uint> sold=[],bought=[];
    private readonly Dictionary<string,double> needByCategory=new(StringComparer.Ordinal);
    private readonly Dictionary<uint,Intensity> intensityById=[];

    private StationTradeView(EconomyMarket market,SystemEconomy system,EconomyReference reference,EconomyIntensity table,LiveTradeOptions options,Func<uint,bool> tradable)
    {
        Market=market;System=system;this.table=table;this.reference=reference;this.options=options;
        States=MarketModel.ActiveStates(market,system);Mix=EconomyIntensity.Mix(market,system);
        var ownerName=market.ControllingFaction.Length>0?market.ControllingFaction:system.ControllingFaction?.Name??"";
        var owner=system.Factions.FirstOrDefault(f=>f.Name==ownerName);
        NeedStates=States.Concat(owner is null?[]:owner.ActiveStates.Append(owner.State)).Select(MarketModel.NormalizeState).Where(s=>s.Length>0&&s!="none").Distinct().ToArray();
        var sells=new List<TradeGood>();var buys=new List<TradeGood>();
        if(!market.IsFleetCarrier)
            foreach(var row in market.Commodities.OrderBy(row=>row.CommodityId))
            {
                if(market.IsProhibited(row.CommodityId)||!tradable(row.CommodityId))continue;
                var category=reference.Category(row.CommodityId);
                // The state-scaled equilibrium (MarketModel.Equilibrium), with the current/snapshot ratio computed once per category.
                var eq=Equilibrium(row,category);
                var good=(long quantity)=>new TradeGood(row.CommodityId,reference.Symbol(row.CommodityId),category,quantity,IntensityOf(row.CommodityId),NeedOfCategory(category));
                if(eq.Stock>0&&row.BuyPrice>0){sells.Add(good(eq.Stock));sold.Add(row.CommodityId);}
                else if(eq.Demand>0&&row.SellPrice>0&&row.Supply<=0){buys.Add(good(eq.Demand));bought.Add(row.CommodityId);}
            }
        Sells=sells;Buys=buys;
    }
    private readonly Dictionary<string,MarketModel.StateEffect> ratioByCategory=new(StringComparer.Ordinal);
    private (long Stock,long Demand) Equilibrium(EconomyMarketRow row,string category)
    {
        if(row.CommodityId==MarketModel.DronesId){var plain=MarketModel.Equilibrium(row,Market,States,category);return (plain.Stock,plain.Demand);}
        if(!ratioByCategory.TryGetValue(category,out var ratio))
            ratioByCategory[category]=ratio=MarketModel.StateMultipliers(States,category).Over(MarketModel.StateMultipliers(Market.SnapshotStates,category));
        static long Scale(long value,double factor)=>value<=0?0:Math.Max(1,(long)Math.Round(value*factor,MidpointRounding.AwayFromZero));
        return (Scale(row.Supply,ratio.Supply),Scale(row.Demand,ratio.Demand));
    }
    /// <param name="tradable">The goods the caller may name (missions: an ordinary marketable good with a mean price); null: every row.</param>
    public static StationTradeView Of(EconomyMarket market,SystemEconomy system,EconomyReference reference,EconomyIntensity? table=null,LiveTradeOptions? options=null,
        Func<uint,bool>? tradable=null)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(system);ArgumentNullException.ThrowIfNull(reference);
        options??=LiveTradeOptions.Default;options.Validate();
        return new(market,system,reference,table??EconomyIntensity.Bundled,options,tradable??(_=>true));
    }
    /// <summary>The economy intensity of any commodity for this station's mix.</summary>
    public Intensity IntensityOf(uint commodity)
    {
        if(!intensityById.TryGetValue(commodity,out var value))intensityById[commodity]=value=table.Of(Mix,commodity);
        return value;
    }
    /// <summary>True when this station sells / only buys the commodity (O(1)).</summary>
    public bool SellsGood(uint commodity)=>sold.Contains(commodity);
    public bool BuysGood(uint commodity)=>bought.Contains(commodity);
    /// <summary>The state need of a commodity's category here (1: none).</summary>
    public double Need(uint commodity)=>NeedOfCategory(reference.Category(commodity));
    private double NeedOfCategory(string category)
    {
        if(!needByCategory.TryGetValue(category,out var need))needByCategory[category]=need=StateNeeds.NeedOf(NeedStates,MarketModel.NormalizeCategory(category));
        return need;
    }
    /// <summary>The choice weight of a good this station consumes (see <see cref="LiveTradeOptions.NeedExponent"/>).</summary>
    public double DemandWeight(TradeGood good)=>Math.Pow(good.Need,options.NeedExponent)*(options.BaseIntensity+good.Intensity.Consume)*Math.Sqrt(Math.Min(Math.Max(1,good.Quantity),options.QuantityCap));
    /// <summary>The choice weight of a good this station produces (no need factor: the need is the buyer's).</summary>
    public double SupplyWeight(TradeGood good)=>(options.BaseIntensity+good.Intensity.Produce)*Math.Sqrt(Math.Min(Math.Max(1,good.Quantity),options.QuantityCap));
    /// <summary>The weight of a commodity this station would take without a row for it (economy consume intensity and state need).</summary>
    public double NeedWeight(uint commodity)=>Math.Pow(Need(commodity),options.NeedExponent)*(options.BaseIntensity+IntensityOf(commodity).Consume);

    /// <summary>True for a high-value good (<see cref="LiveTradeOptions.HighValueCategories"/>, a rare good, or a mean at least the threshold).</summary>
    public static bool HighValue(uint commodity,EconomyReference reference,LiveTradeOptions? options=null)
    {
        options??=LiveTradeOptions.Default;
        var category=reference.Category(commodity).Trim();
        return options.HighValueCategories.Contains(category,StringComparer.OrdinalIgnoreCase)||!reference.CreatedAnywhere(commodity)
            ||reference.MeanPrice(commodity)>=options.HighValueMeanPrice;
    }
    /// <summary>The scarcity reward multiplier of a commodity at this station: 1 + RewardScale × (need − 1), clamped to [1, cap] (x4, x10 high-value).</summary>
    public double Scarcity(uint commodity)=>Scarcity(Need(commodity),HighValue(commodity,reference,options),options);
    public static double Scarcity(double need,bool highValue,LiveTradeOptions? options=null)
    {
        options??=LiveTradeOptions.Default;
        var raw=1+options.RewardScale*(Math.Max(1,need)-1);
        return Math.Clamp(raw,1,highValue?options.HighValueCap:options.GeneralCap);
    }

    /// <summary>A deterministic weighted pick: <paramref name="draw"/> (a uniform 32-bit draw) chooses among <paramref name="items"/> by weight;
    /// null when no item has a positive weight.</summary>
    public static T? Pick<T>(IReadOnlyList<T> items,Func<T,double> weight,uint draw) where T:class
    {
        var weights=items.Select(item=>Math.Max(0,weight(item)) is var w&&double.IsFinite(w)?w:0).ToArray();
        var total=weights.Sum();
        if(!(total>0))return null;
        var target=draw/4294967296.0*total;
        for(var i=0;i<items.Count;i++){if(target<weights[i])return items[i];target-=weights[i];}
        for(var i=items.Count-1;i>=0;i--)if(weights[i]>0)return items[i];
        return null;
    }
}
