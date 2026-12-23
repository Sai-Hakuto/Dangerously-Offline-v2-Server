namespace DangerouslyOffline.Core.Economy;

/// <summary>Tuning for the offline economy. Each member says whether its default is EVIDENCE (measured, ECONOMY-FINDINGS) or POLICY (local choice).</summary>
public sealed record EconomyModelOptions
{
    /// <summary>The shipped tiers (one shared instance, so default options compare equal; declared before Default, static initializers run in order).</summary>
    public static readonly IReadOnlyList<(long FromMeanPrice,double Rise)> DefaultBuyRise=[(0,0.33),(5_000,0.06),(20_000,0.02)];
    public static readonly IReadOnlyList<(long FromMeanPrice,double Fall)> DefaultSellFall=[(0,0.76),(500,0.32),(5_000,0.18),(20_000,0)];
    public static readonly IReadOnlyList<(double Minutes,int Weight)> DefaultRepricePeriods=[(60,30),(120,20),(240,25),(360,25)];
    public static readonly IReadOnlyDictionary<string,double> DefaultRestockSlowdowns=new Dictionary<string,double>(StringComparer.Ordinal){["infrastructurefailure"]=5};
    public static EconomyModelOptions Default{get;}=new();
    /// <summary>POLICY: a black market's offer stock (<see cref="BlackMarketStock"/>) recovers from purchases with this half-life. Market rows restock by S5 below.</summary>
    public double RecoveryHalfLifeHours{get;init;}=24;
    /// <summary>
    /// S5 restock, EVIDENCE (docs/ECONOMY-CALIBRATION.md section 2, EDDN trade-like drops): stock regrows LINEARLY in units at cap/T per hour until it
    /// reaches the cap (T flat across drop sizes up to 5,000 Cr, n 11,411), with T = RestockCoefficientHours × meanPrice^RestockPriceExponent = 10^1.09 × meanPrice^0.238
    /// (fit over drops of at least 50% of cap, 46 commodities, median 79 h: 37 h at 100 Cr, 64 h at 1,000 Cr, 110 h at 10,000 Cr, 161 h at
    /// 50,000 Cr; a full buy-out regrew in 55-70 h at any price). Demand regrows about 80 h after a full drain and 1-2.5× slower after partial
    /// sales: POLICY T_demand = max(DemandRestockMinimumHours, DemandRestockFactor × T) (calibration §7 item 14). Replaces 48 h + meanPrice/60 h
    /// and 2.5 × T (community).
    /// </summary>
    public double RestockCoefficientHours{get;init;}=12.3;
    public double RestockPriceExponent{get;init;}=0.238;
    public double DemandRestockMinimumHours{get;init;}=80;
    public double DemandRestockFactor{get;init;}=1.5;
    /// <summary>EVIDENCE (calibration §2c): regeneration slowdown by state code; Infrastructure Failure ×5 (measured 0.0016 vs 0.0087 of cap per hour).</summary>
    public IReadOnlyDictionary<string,double> RestockSlowdowns{get;init;}=DefaultRestockSlowdowns;
    /// <summary>
    /// S4 price curve, EVIDENCE (docs/ECONOMY-CALIBRATION.md section 3a: listed price over the at-cap price by stock/cap, trade-like drops followed
    /// at least 6 h): the buy price is FLAT down to <see cref="BuyKnee"/> (60%) of the cap and then rises linearly to ×(1 + kB) at empty,
    /// buy = base × (1 + kB × max(0, (knee − stock/cap) / knee)); the sell price stays flat until demand falls below <see cref="SellKnee"/> (50%) of
    /// its cap and then falls to ×(1 − kS) at exhausted demand. kB and kS by the commodity's galactic mean price (from the threshold of each tier
    /// up): buy 0.33 below 5,000 Cr (500-5k measured ×1.26-1.34; below 500 POLICY, too few low-stock pairs), 0.06 at 5,000-20,000, 0.02 from
    /// 20,000; sell 0.76 below 500, 0.32 at 500-5,000, 0.18 at 5,000-20,000, 0 from 20,000. No jump at any stock fraction or bracket. Stock above
    /// the cap (a player sale into a producer) does not make buying cheaper, and demand above its cap does not raise the sale price. Replaces the
    /// power law (stock/eq)^-0.15 / (demand/eq)^0.18 and the bracket caps.
    /// </summary>
    public double BuyKnee{get;init;}=0.6;
    public double SellKnee{get;init;}=0.5;
    public IReadOnlyList<(long FromMeanPrice,double Rise)> BuyRise{get;init;}=DefaultBuyRise;
    public IReadOnlyList<(long FromMeanPrice,double Fall)> SellFall{get;init;}=DefaultSellFall;
    /// <summary>
    /// POLICY (owner decision 2026-11-08; not in the data: the calibration measured no decline for goods above 20,000 Cr, and sales are not capped
    /// by demand): a gentle glut decline for very large sales, so high-value goods (Painite, Low Temperature Diamonds, Platinum, ...) cannot be
    /// sold in unlimited quantity at full price. The units sold beyond <see cref="GlutThreshold"/> × the demand cap and not yet regenerated
    /// (the overflow, in caps) lower the sale price by GlutMaxDecline × (1 − e^(−overflow / GlutScale)): −11.4% after selling twice the demand,
    /// −15.6% at three times, −17.7% at five times, never more than −18%. It sits on top of the measured curve and is read from the priced
    /// deviation, so list and trade compute the same price. One transaction is always charged one price (the client's unitPrice × quantity; root
    /// compares finalCredits with it, so no per-unit slide inside a trade is possible). A sale that takes the unregenerated sales past the
    /// threshold stores its new deviation as the price basis at once (<see cref="EconomyTrade.Apply"/>), so the very next list and trade show the
    /// decline instead of waiting up to 6 h for the market's boundary; a dump cannot repeat at full price inside one window. Below the threshold
    /// the normal lag applies. It recovers with the normal demand regeneration (cap / T_demand per hour). Zero overflow leaves the price exactly as before.
    /// </summary>
    public double GlutThreshold{get;init;}=1.0;
    public double GlutMaxDecline{get;init;}=0.18;
    public double GlutScale{get;init;}=1.0;
    /// <summary>POLICY guards on any price factor (the floor sits below the measured ×0.24 of a cheap good's exhausted demand).</summary>
    public double MinPriceFactor{get;init;}=0.2;
    public double MaxPriceFactor{get;init;}=1.5;
    /// <summary>
    /// S4 listed-price lag. EVIDENCE §3 (ECONOMY-FINDINGS): after a purchase of 10% or more of stock the listed price was unchanged in 159 of 168
    /// snapshots. EVIDENCE (docs/ECONOMY-CALIBRATION.md 3a, n 0.55 M supply pairs): the re-price is NOT tied to a global clock (no 5-360 minute
    /// grid), about half of trades are re-priced within the hour and the rest within about 6 h; each market re-prices on its own schedule.
    /// Stock and demand change at once; the listed price is recomputed at the boundaries of the MARKET's own windows: a period drawn per market
    /// from <see cref="RepricePeriods"/> (minutes, weights; POLICY fit: 30% 1 h, 20% 2 h, 25% 4 h, 25% 6 h → 50% of trades re-priced within
    /// the hour, every one within 6 h) and a per-market phase, both a pure function of the market id. The listed price is therefore the price a
    /// trade is charged at any moment (one rule for list, trade, grace and prune). An empty list falls back to one global window of
    /// <see cref="PriceRecomputeMinutes"/> (the pre-calibration rule); both empty/0 recompute on every read.
    /// </summary>
    public IReadOnlyList<(double Minutes,int Weight)> RepricePeriods{get;init;}=DefaultRepricePeriods;
    public double PriceRecomputeMinutes{get;init;}
    /// <summary>
    /// S4 POLICY grace: for this many minutes after a window boundary, a normal trade whose client unitPrice equals the previous window's listed
    /// price is charged that price (a list fetched just before the boundary, a trade just after it), unless the good was already traded in the new
    /// window (then the client holds the trade reply's current list). 0 disables it.
    /// </summary>
    public double PriceGraceMinutes{get;init;}=5;
    /// <summary>S1-S3: scale rows by the measured state effects of current/snapshot states (<see cref="MarketModel.Equilibrium"/>). Off serves the pack rows as captured.</summary>
    public bool ApplyBgsModifiers{get;init;}=true;
    /// <summary>
    /// INFERRED owner-requested layer (docs/ECONOMY-DYNAMIC.md, default off; server.json <c>online.economy.stateMarketEffects</c>): on top of the
    /// measured effects, the controlling-faction state also moves prices and demand of the categories a war, famine, outbreak or bust touches
    /// (<see cref="MarketModel.ConsequenceMultipliers"/>). It contradicts EVIDENCE §7 (states move volumes, not prices), hence opt-in. Needs
    /// <see cref="ApplyBgsModifiers"/>.
    /// </summary>
    public bool StateConsequences{get;init;}
    /// <summary>
    /// The event director's market shocks (docs/EVENT-DIRECTOR-SPEC.md 4.1, server.json <c>online.director.markets</c>): null, the default, leaves every read byte-identical.
    /// Read at each market's re-price window start (<see cref="MarketModel.ShockAt"/>), so the listed price is the charged price.
    /// </summary>
    public IShockSource? Shocks{get;init;}
    /// <summary>
    /// S6 (POLICY switch, default on): a commodity market the pack has no rows for (new or colonised station, station-pack system) is served the
    /// deterministic rows of <see cref="MarketGenerator.Fill"/> instead of an empty market.
    /// </summary>
    public bool GenerateMissingMarkets{get;init;}=true;
    /// <summary>Accepted relative deviation of the client unitPrice from the model price.</summary>
    public double TradeTolerance{get;init;}=0.10;
    public long MaxTradeQuantity{get;init;}=10_000;
    /// <summary>
    /// POLICY (owner decision 2026-11-24, "opportunistic buyer"): the bottom price at which a market buys a legal good nobody there consumes, as a share of the galactic mean:
    /// max(1, round(mean x rate)). It prices (a) every legal good a full station market (<see cref="MarketModel.ServesOpportunisticBuyer"/>) does not trade, as a sell-only row,
    /// and (b) the sell side of a legal buy-only row at any market (kept below its buy price), so the client never shows a held good at 0 Cr. 0 turns both off.
    /// server.json <c>online.economy.opportunisticSellPercent</c> (<see cref="EconomySettings"/>). EVIDENCE for listing such goods at all: official full markets list ~404 goods,
    /// those with stock 0 and demand 0 at a positive price (sell/mean 0.01-0.77 in one capture); the 10% rate itself is not measured.
    /// </summary>
    public double OpportunisticSellRate{get;init;}=0.10;
    /// <summary>The demand an opportunistic row shows (bracket 1). A sale never changes it: the row is a fixed bottom price, not a consumer.</summary>
    public long OpportunisticDemand{get;init;}=100;
    /// <summary>
    /// Black-market price of an illegal good as a multiple of its galactic mean (floor; a higher market sell price wins).
    /// Captured official illegal rows with demand sell at about 1.2-1.4 x mean (fencePrice == sellPrice); 1.25 is a local choice.
    /// </summary>
    public double BlackMarketPremium{get;init;}=1.25;
    /// <summary>
    /// LOCAL POLICY switch (default on; <see cref="BlackMarketBuyVariable"/>): a black market also SELLS the contraband it buys
    /// (<see cref="BlackMarketLaw.Offers"/>) from a small stock at a high price. No official black-market purchase was captured; the
    /// client trade builder takes blackMarket and buy/sell as independent arguments, so the offer is accepted under either flag.
    /// </summary>
    public bool BlackMarketBuys{get;init;}=true;
    /// <summary>Black-market sale price to the commander as a multiple of the galactic mean (owner policy: very expensive). Always above the black-market buy price.</summary>
    public double BlackMarketBuyPremium{get;init;}=2.0;
    /// <summary>Units of each offered contraband a black market holds when untouched; purchases lower it and it recovers with <see cref="RecoveryHalfLifeHours"/>.</summary>
    public long BlackMarketStock{get;init;}=25;
    public const string BlackMarketBuyVariable="EDO_BLACKMARKET_BUY";
    /// <summary>
    /// Defaults plus <see cref="BlackMarketBuyVariable"/> (read through <paramref name="variable"/>, default the process environment):
    /// "0", "false" or "off" disables black-market purchases; absent or any other value keeps them on.
    /// </summary>
    public static EconomyModelOptions FromEnvironment(Func<string,string?>? variable=null)=>
        new(){BlackMarketBuys=EconomyPack.ParseBlackMarketEverywhere((variable??Environment.GetEnvironmentVariable)(BlackMarketBuyVariable))};
    /// <summary>A tier table starts at 0, rises strictly and holds finite, nonnegative factors.</summary>
    private static bool Tiers(IReadOnlyList<(long From,double Factor)> tiers)=>tiers.Count>0&&tiers[0].From==0
        &&tiers.Zip(tiers.Skip(1)).All(pair=>pair.Second.From>pair.First.From)&&tiers.All(tier=>double.IsFinite(tier.Factor)&&tier.Factor>=0);
    /// <summary>The factor of the tier holding a mean price.</summary>
    internal static double Tier(IReadOnlyList<(long From,double Factor)> tiers,long meanPrice)=>tiers.Last(tier=>tier.From<=Math.Max(0,meanPrice)).Factor;
    internal void Validate()
    {
        if(!double.IsFinite(RecoveryHalfLifeHours)||RecoveryHalfLifeHours<=0||!double.IsFinite(RestockCoefficientHours)||RestockCoefficientHours<=0
            ||!double.IsFinite(RestockPriceExponent)||RestockPriceExponent is <0 or >1||!double.IsFinite(DemandRestockMinimumHours)||DemandRestockMinimumHours<0
            ||!double.IsFinite(BuyKnee)||BuyKnee is <=0 or >1||!double.IsFinite(SellKnee)||SellKnee is <=0 or >1||!Tiers(BuyRise)||!Tiers(SellFall)
            ||SellFall.Any(tier=>tier.Item2>1)||!double.IsFinite(PriceRecomputeMinutes)||PriceRecomputeMinutes is <0 or >10_080
            ||PriceRecomputeMinutes is >0 and <1.0/60||!double.IsFinite(PriceGraceMinutes)||PriceGraceMinutes is <0 or >60
            ||RepricePeriods.Any(period=>!double.IsFinite(period.Minutes)||period.Minutes is <1.0/60 or >10_080||period.Weight<1)
            ||RestockSlowdowns.Values.Any(value=>!double.IsFinite(value)||value is <1 or >100)
            ||!double.IsFinite(GlutThreshold)||GlutThreshold<0||!double.IsFinite(GlutMaxDecline)||GlutMaxDecline is <0 or >=1||!double.IsFinite(GlutScale)||GlutScale<=0
            ||!double.IsFinite(DemandRestockFactor)||DemandRestockFactor<=0
            ||!double.IsFinite(MinPriceFactor)||!double.IsFinite(MaxPriceFactor)||MinPriceFactor<=0||MaxPriceFactor<MinPriceFactor
            ||!double.IsFinite(TradeTolerance)||TradeTolerance<0||MaxTradeQuantity is <1 or >1_000_000
            ||!double.IsFinite(BlackMarketPremium)||BlackMarketPremium is <1 or >10
            ||!double.IsFinite(BlackMarketBuyPremium)||BlackMarketBuyPremium is <1 or >20||BlackMarketStock is <0 or >1_000_000
            ||!double.IsFinite(OpportunisticSellRate)||OpportunisticSellRate is <0 or >1||OpportunisticDemand is <0 or >1_000_000)throw new ArgumentException("Invalid economy model options.");
    }
}

/// <summary>
/// Player-caused deviation of one commodity from the baseline, as of UpdatedUnixMs. <see cref="Priced"/> is the deviation the listed price was
/// computed from when the last trade happened (S4): within that price window the price keeps it; null means priced from Stock/Demand.
/// </summary>
public sealed record CommodityDelta(long Stock,long Demand,long UpdatedUnixMs)
{
    public (long Stock,long Demand)? Priced{get;init;}
}
/// <summary>Per-market persisted state: only commodities a player traded.</summary>
public sealed record MarketDeltaState(ulong MarketId,IReadOnlyDictionary<uint,CommodityDelta> Commodities)
{
    public static MarketDeltaState Empty(ulong marketId)=>new(marketId,new Dictionary<uint,CommodityDelta>());
}
public sealed record MarketCommodity(uint Id,string Name,string Category,string Symbol,long Stock,long BuyPrice,long SellPrice,long FencePrice,long Demand,
    string Legality,long MeanPrice,int DemandBracket,int StockBracket,int Consumer,int Producer,int Rare);
public sealed record MarketSnapshot(ulong MarketId,long EvaluatedUnixMs,IReadOnlyList<string> States,IReadOnlyList<MarketCommodity> Commodities)
{
    /// <summary>The event director's multiplier on black-market prices of illegal goods (1 without an event).</summary>
    public double BlackMarketFactor{get;init;}=1;
    internal ContrabandFlow? Flow{get;init;}
    /// <summary>What the commodity market pays before the commander's own trades, for the goods where those moved the price (4.5 only).</summary>
    internal IReadOnlyDictionary<uint,long>? Undisturbed{get;init;}
    public MarketCommodity? Find(uint id)=>Commodities.FirstOrDefault(value=>value.Id==id);
}

/// <summary>
/// Pure, deterministic market model: baseline (pack) scaled to the current states' equilibrium (S1-S3) + recovering player deltas at a given time.
/// Rounding is always MidpointRounding.AwayFromZero; output is ordered by commodity id.
/// </summary>
public static class MarketModel
{
    private const double HourMs=3_600_000;
    /// <summary>
    /// Cross-sectional state table (ECONOMY-FINDINGS §2.6, analysis/output.md §7: medians of a station in a state against "None", same economy +
    /// station type + commodity) for the three states the EDDN calibration has no transitions for: Lockdown, Natural Disaster and Blight.
    /// Row: state supply demand buy sell | category supply demand | ...; "-" marks a thin cell where the overall value applies. Every other state
    /// comes from the measured transition table (<see cref="StateTableResource"/>).
    /// </summary>
    private const string CrossSectionalStates="""
        lockdown 1.181 1.051 1 1 | chemicals - 1.29 | consumeritems - 1.01 | foods - 1.09 | industrialmaterials - 1.00 | legaldrugs - 1.01 | machinery 1.27 1.00 | medicines - 1.46 | metals - 1.43 | minerals - 1.01 | salvage - 1.00 | technology 1.18 1.00
        naturaldisaster 0.158 0.624 1 1 | chemicals - 0.39 | consumeritems - 0.60 | foods - 33.43 | legaldrugs - 0.39 | machinery - 1.33 | medicines - 70.75 | metals - 0.15 | minerals - 8.88 | salvage - 0.76
        blight 0.583 0.891 1 1 | chemicals 0.34 1.51 | consumeritems - 0.88 | foods - 20.42 | industrialmaterials - 1.07 | legaldrugs - 3.02 | machinery - 0.83 | medicines - 0.94 | metals 0.24 0.77 | minerals - 0.34 | salvage - 0.73 | technology 1.82 1.10
        """;
    /// <summary>
    /// EVIDENCE (docs/ECONOMY-CALIBRATION.md section 5 on branch development; EDDN 2026-11-01..08): the multipliers measured at the
    /// moment a station faction gains or loses a state, per side (S: stock and buy price, D: demand and sell price), state and category, shipped
    /// verbatim as Local/data/market-state-multipliers.tsv. Columns qty_x_use and price_x_use: the geometric mean of entry and inverse exit when they
    /// agree within 20%, else the entry p50. Read with three POLICY rules:
    /// <list type="bullet">
    /// <item>a multiplier within <see cref="StateNoiseBand"/> of 1 is 1 (log ratios are quantised to 0.01; tool noise);</item>
    /// <item>a category without a cell takes the state's "_all" value of that side;</item>
    /// <item>War, Civil War and Election are 1 everywhere (measured ×1.00 at the change, n 2,259 / 1,084 / 1,288 entry pairs).</item>
    /// </list>
    /// A state is applied at once on entry and removed at once on exit (EVIDENCE: entry and inverse exit agree for supply), through the
    /// current/snapshot ratio of <see cref="Equilibrium"/>.
    /// </summary>
    public const string StateTableResource="market-state-multipliers.tsv";
    public const double StateNoiseBand=0.05;
    private static readonly string[] UnitStates=["war","civilwar","election"];
    /// <summary>Supply, demand, buy-price and sell-price multipliers of a set of states (product over states).</summary>
    public readonly record struct StateEffect(double Supply,double Demand,double Buy,double Sell)
    {
        public static StateEffect None{get;}=new(1,1,1,1);
        public StateEffect Times(StateEffect other)=>new(Supply*other.Supply,Demand*other.Demand,Buy*other.Buy,Sell*other.Sell);
        public StateEffect Over(StateEffect other)=>new(Supply/other.Supply,Demand/other.Demand,Buy/other.Buy,Sell/other.Sell);
    }
    private static readonly Dictionary<string,(StateEffect Overall,Dictionary<string,StateEffect> Categories)> stateEffects=ParseStates();
    /// <summary>The state code of a calibration state name ("Terrorism" is the served name of Terrorist Attack).</summary>
    private static string CalibrationState(string name)=>NormalizeState(name) is "terrorism"?"terroristattack":NormalizeState(name);
    private static Dictionary<string,(StateEffect,Dictionary<string,StateEffect>)> ParseStates()
    {
        var result=new Dictionary<string,(StateEffect,Dictionary<string,StateEffect>)>(StringComparer.Ordinal);
        static double N(string text)=>double.Parse(text,System.Globalization.CultureInfo.InvariantCulture);
        foreach(var line in CrossSectionalStates.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var parts=line.Split('|',StringSplitOptions.TrimEntries);var head=parts[0].Split(' ');
            var overall=new StateEffect(N(head[1]),N(head[2]),N(head[3]),N(head[4]));
            result[head[0]]=(overall,parts.Skip(1).Select(cell=>cell.Split(' ')).ToDictionary(cell=>cell[0],
                cell=>overall with{Supply=cell[1]=="-"?overall.Supply:N(cell[1]),Demand=cell[2]=="-"?overall.Demand:N(cell[2])},StringComparer.Ordinal));
        }
        // A missing or malformed measured table degrades to the cross-sectional rows (logged once) instead of failing every market read.
        try{foreach(var (state,effect) in ParseCalibration(LoadStateTable()))result[state]=effect;}
        catch(Exception error)when(error is InvalidDataException or IOException or FormatException or IndexOutOfRangeException)
        {DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("error","economy","market.statetable.invalid","The measured market state table could not be read; only the cross-sectional states apply.",exception:error);}
        return result;
    }
    private static string LoadStateTable()
    {
        var assembly=typeof(MarketModel).Assembly;
        var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith("."+StateTableResource,StringComparison.Ordinal))
            ??throw new InvalidDataException("The market state table resource is missing.");
        using var stream=assembly.GetManifestResourceStream(name)!;using var reader=new StreamReader(stream);
        return reader.ReadToEnd();
    }
    /// <summary>The measured table (TSV text) as state → (overall, category) effects under the POLICY rules of <see cref="StateTableResource"/>.</summary>
    internal static Dictionary<string,(StateEffect Overall,Dictionary<string,StateEffect> Categories)> ParseCalibration(string tsv)
    {
        var cells=new Dictionary<(string State,string Side,string Category),(double? Quantity,double? Price)>();
        string[]? header=null;
        foreach(var raw in tsv.Split('\n'))
        {
            var line=raw.TrimEnd('\r');
            if(line.Length==0||line.StartsWith('#'))continue;
            var fields=line.Split('\t');
            if(header is null){header=fields;continue;}
            int Column(string name)=>Array.IndexOf(header,name) is var index and >=0?index:throw new InvalidDataException("The market state table lacks column "+name+".");
            double? Value(string name)=>fields.Length>Column(name)&&double.TryParse(fields[Column(name)],System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,out var value)&&double.IsFinite(value)&&value>0?value:null;
            cells[(CalibrationState(fields[Column("state")]),fields[Column("side")],fields[Column("category")])]=(Value("qty_x_use"),Value("price_x_use"));
        }
        if(header is null)throw new InvalidDataException("The market state table is empty.");
        static double Band(double? value)=>value is not double v||Math.Abs(v-1)<StateNoiseBand?1:v;
        var result=new Dictionary<string,(StateEffect,Dictionary<string,StateEffect>)>(StringComparer.Ordinal);
        foreach(var state in cells.Keys.Select(key=>key.State).Distinct().Order(StringComparer.Ordinal))
        {
            if(UnitStates.Contains(state)){result[state]=(StateEffect.None,new Dictionary<string,StateEffect>(StringComparer.Ordinal));continue;}
            var supplyAll=cells.GetValueOrDefault((state,"S","_all"));var demandAll=cells.GetValueOrDefault((state,"D","_all"));
            var overall=new StateEffect(Band(supplyAll.Quantity),Band(demandAll.Quantity),Band(supplyAll.Price),Band(demandAll.Price));
            var categories=new Dictionary<string,StateEffect>(StringComparer.Ordinal);
            foreach(var category in cells.Keys.Where(key=>key.State==state&&key.Category!="_all").Select(key=>key.Category).Distinct())
            {
                var supply=cells.TryGetValue((state,"S",category),out var s)?s:supplyAll;var demand=cells.TryGetValue((state,"D",category),out var d)?d:demandAll;
                categories[NormalizeCategory(category)]=new(Band(supply.Quantity??supplyAll.Quantity),Band(demand.Quantity??demandAll.Quantity),
                    Band(supply.Price??supplyAll.Price),Band(demand.Price??demandAll.Price));
            }
            result[state]=(overall,categories);
        }
        return result;
    }
    /// <summary>Lower-case letters only, with the native names of two pack categories folded in: Narcotics = Legal Drugs, Slaves = Slavery ("Waste " = waste).</summary>
    public static string NormalizeCategory(string category)
    {
        var key=new string(category.Where(char.IsAsciiLetter).Select(char.ToLowerInvariant).ToArray());
        return key switch{"narcotics"=>"legaldrugs","slaves"=>"slavery",_=>key};
    }
    public static string NormalizeState(string state)=>new string(state.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    /// <summary>Controlling-faction states: market controllingFactionState, the system controlling faction state, and its active states.</summary>
    public static IReadOnlyList<string> ActiveStates(EconomyMarket market,SystemEconomy? system)
    {
        var states=new List<string>();
        void Add(string value){var n=NormalizeState(value);if(n.Length>0&&n!="none"&&!states.Contains(n))states.Add(n);}
        Add(market.ControllingFactionState);
        if(system?.ControllingFaction is {} cf&&(market.ControllingFaction.Length==0||market.ControllingFaction==cf.Name)){Add(cf.State);foreach(var s in cf.ActiveStates)Add(s);}
        else if(system is not null&&market.ControllingFaction.Length>0&&system.Factions.FirstOrDefault(f=>f.Name==market.ControllingFaction) is {} owner)foreach(var s in owner.ActiveStates)Add(s);
        return states;
    }
    /// <summary>
    /// The states a market's prices and volumes use at <paramref name="nowUnixMs"/>: <see cref="ActiveStates"/>, with a state the event director set counted from its market's first
    /// re-price window start at or after the event's onset, up to the window start after its end (<see cref="SystemEconomy.DirectorStates"/>). A list served before the state is the
    /// list a trade is charged at, as for <see cref="ShockAt"/>. With no director state this is <see cref="ActiveStates"/> exactly.
    /// </summary>
    public static IReadOnlyList<string> PricedStates(EconomyMarket market,SystemEconomy? system,long nowUnixMs,EconomyModelOptions options)
    {
        var states=ActiveStates(market,system);
        if(system is not {DirectorStates.Count:>0})return states;
        var at=(WindowStart(nowUnixMs,market.MarketId,options)??nowUnixMs)/1000.0;
        var owner=market.ControllingFaction.Length>0?market.ControllingFaction:system.ControllingFaction?.Name??"";
        var result=states.ToList();
        foreach(var mark in system.DirectorStates)
        {
            if(mark.Faction!=owner)continue;
            if(at>=mark.Onset&&at<mark.End){if(!result.Contains(mark.Code))result.Add(mark.Code);}
            else result.Remove(mark.Code);
        }
        return result;
    }
    /// <summary>The event director's effect on a market, read at the start of its re-price window (<see cref="WindowStart"/>; null: no shock source, or nothing touches it).</summary>
    public static MarketShock? ShockAt(EconomyMarket market,SystemEconomy? system,long nowUnixMs,EconomyReference reference,EconomyModelOptions options)=>
        options.Shocks?.At(market,system,WindowStart(nowUnixMs,market.MarketId,options)??nowUnixMs,reference);
    /// <summary>Product of the measured effects of <paramref name="active"/> on a commodity category; unknown states have no effect.</summary>
    public static StateEffect StateMultipliers(IEnumerable<string> active,string category)
    {
        var key=NormalizeCategory(category);var result=StateEffect.None;
        foreach(var state in active.Select(NormalizeState).Distinct())
            if(stateEffects.TryGetValue(state,out var effect))result=result.Times(effect.Categories.TryGetValue(key,out var c)?c:effect.Overall);
        return result;
    }
    /// <summary>
    /// INFERRED (docs/ECONOMY-DYNAMIC.md §4; owner request, not measured): price and demand multipliers of the opt-in state-consequence layer
    /// (<see cref="EconomyModelOptions.StateConsequences"/>). Row: state overallPrice | category price demand | ... A category cell replaces the
    /// overall price for that category; demand is 1 outside the listed cells. Famine and Bust were removed on 2026-11-08: the measured transition
    /// table now gives their price effects (Famine foods sell ×2.79, buy ×0.78; Bust sell ×0.80–0.97), which the layer would have compounded.
    /// The price factor scales buy and sell alike, so the spread guard in
    /// <see cref="Evaluate"/> keeps the captured sell/buy ratio. Volumes the measured table already moves in the requested direction (Boom supply,
    /// Famine Foods demand x31, Drought Foods demand x26) get no extra volume factor here. Lockdown has no entry: nothing sources a
    /// blocked or limited market (EVIDENCE §7: Lockdown supply x1.181, demand x1.051 over 46 stations).
    /// </summary>
    private const string ConsequenceTable="""
        war 1 | weapons 1.20 1.50 | medicines 1.15 1.50 | foods 1.05 1.20
        civilwar 1 | weapons 1.20 1.50 | medicines 1.15 1.50 | foods 1.05 1.20
        """;
    /// <summary>POLICY bounds of the combined consequence factors of any set of states (product over states, then clamped).</summary>
    public const double ConsequencePriceMin=0.75,ConsequencePriceMax=2.0,ConsequenceDemandMin=0.5,ConsequenceDemandMax=3;
    /// <summary>
    /// POLICY (owner decision 2026-11-08: "sometimes even up to x2 if the war goes on long"; the data measures no war effect at all): the War and
    /// Civil War premiums of the layer grow linearly with the conflict's age, from the table's starting values to these caps after
    /// <see cref="WarRampDays"/> days. Official wars last 4-7 days (median 6.1), so only a war that runs its course reaches the cap. A war the BGS does not run stays at the table's values (<see cref="WarProgress"/>).
    /// </summary>
    public const double WarRampDays=6,WarWeaponsPriceCap=2.0,WarWeaponsDemandCap=2.5,WarMedicinesPriceCap=2.0,WarMedicinesDemandCap=2.5,WarFoodsPriceCap=1.5,WarFoodsDemandCap=1.7;
    private static readonly Dictionary<string,Consequence> warCaps=new(StringComparer.Ordinal)
        {["weapons"]=new(WarWeaponsPriceCap,WarWeaponsDemandCap),["medicines"]=new(WarMedicinesPriceCap,WarMedicinesDemandCap),["foods"]=new(WarFoodsPriceCap,WarFoodsDemandCap)};
    private const double DaySeconds=86_400;
    /// <summary>
    /// The ramp progress (0 to 1) of the war premium at a market: the age of its war, over <see cref="WarRampDays"/>. Only a war the BGS actually runs
    /// ages, so x2 stays what the owner asked for ("sometimes, if the war goes on long"): the market owner's active conflict, counted from
    /// <see cref="BgsConflictView.ActiveSinceUnix"/> (the activating tick, or the moment a pack war was seeded into the simulation).
    /// Everything else is 0, the table's starting values: a pack war the simulation does not run (it never ends), a fixed override, a state saved before
    /// the start time existed. The age is read at the START of the market's re-price window, so the price changes only at the market's own boundaries and
    /// list and trade agree. When the war ends the states no longer hold it and the premium comes off at once.
    /// </summary>
    public static double WarProgress(EconomyMarket market,SystemEconomy? system,IReadOnlyList<string>? current,long nowUnixMs,EconomyModelOptions options)
    {
        if(system is null||current is null||!current.Any(state=>NormalizeState(state) is "war" or "civilwar"))return 0;
        var owner=market.ControllingFaction.Length>0?market.ControllingFaction:system.ControllingFaction?.Name??"";
        var conflict=system.BgsConflicts.FirstOrDefault(c=>c.Status==BgsModel.Active&&c.Type is BgsModel.War or BgsModel.CivilWar&&(c.A==owner||c.B==owner));
        if(conflict is not {ActiveSinceUnix:>0})return 0;
        var at=(WindowStart(nowUnixMs,market.MarketId,options)??nowUnixMs)/1000.0;
        return Math.Clamp((at-conflict.ActiveSinceUnix)/DaySeconds/WarRampDays,0,1);
    }
    /// <summary>Price (buy and sell) and demand multipliers of the state-consequence layer.</summary>
    public readonly record struct Consequence(double Price,double Demand)
    {
        public static Consequence None{get;}=new(1,1);
    }
    private static readonly Dictionary<string,(double Price,Dictionary<string,Consequence> Categories)> consequences=ParseConsequences();
    private static Dictionary<string,(double,Dictionary<string,Consequence>)> ParseConsequences()
    {
        var result=new Dictionary<string,(double,Dictionary<string,Consequence>)>(StringComparer.Ordinal);
        static double N(string text)=>double.Parse(text,System.Globalization.CultureInfo.InvariantCulture);
        foreach(var line in ConsequenceTable.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var parts=line.Split('|',StringSplitOptions.TrimEntries);var head=parts[0].Split(' ');
            result[head[0]]=(N(head[1]),parts.Skip(1).Select(cell=>cell.Split(' ')).ToDictionary(cell=>cell[0],cell=>new Consequence(N(cell[1]),N(cell[2])),StringComparer.Ordinal));
        }
        return result;
    }
    /// <summary>
    /// Product of the INFERRED consequences of <paramref name="active"/> on a commodity category, clamped to
    /// [<see cref="ConsequencePriceMin"/>, <see cref="ConsequencePriceMax"/>] and [<see cref="ConsequenceDemandMin"/>, <see cref="ConsequenceDemandMax"/>];
    /// states without an entry have no effect. The layer is NEUTRAL wherever the measured transition table has an effect of its own: a state's
    /// price factor applies only where its measured buy and sell factors for the category are both 1, its demand factor only where the measured
    /// demand factor is 1, so the layer never compounds or contradicts a measurement. On 2026-11-08 that leaves War and Civil War (measured 1.00
    /// everywhere); Outbreak, Famine and Bust left the table (all measured).
    /// </summary>
    /// <param name="warProgress">The war ramp (<see cref="WarProgress"/>): 0 the table's starting values, 1 the caps.</param>
    public static Consequence ConsequenceMultipliers(IEnumerable<string> active,string category,double warProgress=0)
    {
        var key=NormalizeCategory(category);double price=1,demand=1;
        foreach(var state in active.Select(NormalizeState).Distinct())
            if(consequences.TryGetValue(state,out var effect))
            {
                var measured=StateMultipliers([state],category);
                var (p,d)=effect.Categories.TryGetValue(key,out var c)?(c.Price,c.Demand):(effect.Price,1.0);
                if(state is "war" or "civilwar"&&warProgress>0&&warCaps.TryGetValue(key,out var cap))
                    (p,d)=(p+(cap.Price-p)*Math.Min(1,warProgress),d+(cap.Demand-d)*Math.Min(1,warProgress));
                if(measured.Buy==1&&measured.Sell==1)price*=p;
                if(measured.Demand==1)demand*=d;
            }
        return new(Math.Clamp(price,ConsequencePriceMin,ConsequencePriceMax),Math.Clamp(demand,ConsequenceDemandMin,ConsequenceDemandMax));
    }
    /// <summary>
    /// S1-S3: the state-scaled equilibrium of one pack row. The row is a snapshot taken under <see cref="EconomyMarket.SnapshotStates"/>, so it is
    /// scaled by effect(current)/effect(snapshot): an untouched pack market is served exactly as captured, and a state change since capture moves
    /// supply and demand (and, for the three price-moving states, the price base). A zero supply or demand stays zero (a state never creates a
    /// producer or consumer); a positive one keeps at least 1. Fleet carriers are not state-scaled (carriers are excluded from the measurements),
    /// nor are limpets (<see cref="DronesId"/>: sold at the shipyard/prices unit price, <see cref="WithLimpets"/>).
    /// A null <paramref name="current"/> (state modifiers switched off) serves the row as captured.
    /// With <paramref name="consequences"/> (<see cref="EconomyModelOptions.StateConsequences"/>) the INFERRED layer
    /// (<see cref="ConsequenceMultipliers"/>) is applied by the same current/snapshot ratio, so a market captured in a state and still in it is
    /// unchanged, and only a state change since capture moves it.
    /// </summary>
    /// <param name="warProgress">The war ramp of the current states (<see cref="WarProgress"/>; the snapshot side always uses the starting values).</param>
    /// <param name="shock">The event director's factor on this row (<see cref="MarketShock.Factor"/>; null: none, the row is scaled exactly as without the director). It is one more term of the
    /// ratio, so every path that reads an equilibrium sees it. A volume alone would barely move the price (the curve reads stock against the shocked cap), so the shock carries its own price terms.</param>
    public static (long Stock,long Demand,double BuyPrice,double SellPrice) Equilibrium(EconomyMarketRow row,EconomyMarket market,IReadOnlyList<string>? current,string category,bool consequences=false,
        double warProgress=0,ShockFactor? shock=null)
    {
        var scaled=!market.IsFleetCarrier&&current is not null&&row.CommodityId!=DronesId;
        var ratio=scaled?EquilibriumRatio(market,current!,category,consequences,warProgress):StateEffect.None;
        if(shock is {} x&&!market.IsFleetCarrier&&row.CommodityId!=DronesId)ratio=ClampCombined(ratio.Times(new(x.Supply,x.Demand,x.Buy,x.Sell)),x.CombinedMax);
        return ApplyRatio(row,ratio);
    }
    /// <summary>The current/snapshot ratio of <see cref="Equilibrium"/> for one category: the part that does not depend on the row, so a scan of many rows computes it once per category (docs/ECONOMY-ROUTES.md).</summary>
    public static StateEffect EquilibriumRatio(EconomyMarket market,IReadOnlyList<string> current,string category,bool consequences=false,double warProgress=0)
    {
        var ratio=StateMultipliers(current,category).Over(StateMultipliers(market.SnapshotStates,category));
        if(consequences)
        {
            Consequence now=ConsequenceMultipliers(current,category,warProgress),then=ConsequenceMultipliers(market.SnapshotStates,category);
            double price=now.Price/then.Price,demand=now.Demand/then.Demand;
            ratio=ratio with{Demand=ratio.Demand*demand,Buy=ratio.Buy*price,Sell=ratio.Sell*price};
        }
        return ratio;
    }
    /// <summary>A pack row at a known ratio (<see cref="Equilibrium"/>'s rounding; a zero stays zero).</summary>
    public static (long Stock,long Demand,double BuyPrice,double SellPrice) ApplyRatio(EconomyMarketRow row,StateEffect ratio)=>ApplyRatio(row.Supply,row.Demand,row.BuyPrice,row.SellPrice,ratio);
    public static (long Stock,long Demand,double BuyPrice,double SellPrice) ApplyRatio(long supply,long demand,long buyPrice,long sellPrice,StateEffect ratio)
    {
        static long Scale(long value,double factor)=>value<=0?0:Math.Max(1,(long)Math.Round(value*factor,MidpointRounding.AwayFromZero));
        return (Scale(supply,ratio.Supply),Scale(demand,ratio.Demand),buyPrice*ratio.Buy,sellPrice*ratio.Sell);
    }
    private static StateEffect ClampCombined(StateEffect effect,double max)=>new(Math.Clamp(effect.Supply,1/max,max),Math.Clamp(effect.Demand,1/max,max),Math.Clamp(effect.Buy,1/max,max),Math.Clamp(effect.Sell,1/max,max));
    /// <summary>Exponential decay of a delta toward zero; a timestamp in the future means no decay (clock skew).</summary>
    public static CommodityDelta Decay(CommodityDelta delta,long nowUnixMs,double halfLifeHours)
    {
        var elapsed=nowUnixMs-delta.UpdatedUnixMs;
        if(elapsed<=0)return delta;
        var factor=Math.Pow(0.5,elapsed/(halfLifeHours*HourMs));
        return new((long)Math.Round(delta.Stock*factor,MidpointRounding.AwayFromZero),(long)Math.Round(delta.Demand*factor,MidpointRounding.AwayFromZero),nowUnixMs);
    }
    /// <summary>S5: hours a market row needs to regrow one full cap of stock: 12.3 × meanPrice^0.238 by default (EVIDENCE; a mean below 1 counts as 1).</summary>
    public static double RestockHours(long meanPrice,EconomyModelOptions options)=>options.RestockCoefficientHours*Math.Pow(Math.Max(1,meanPrice),options.RestockPriceExponent);
    /// <summary>S5: hours to regrow one full cap of demand: max(80 h, 1.5 × <see cref="RestockHours"/>) by default (EVIDENCE about 80 h after a full drain; POLICY).</summary>
    public static double DemandRestockHours(long meanPrice,EconomyModelOptions options)=>Math.Max(options.DemandRestockMinimumHours,options.DemandRestockFactor*RestockHours(meanPrice,options));
    /// <summary>
    /// S5: a market row's deviation moved back toward 0 LINEARLY IN UNITS at the cap rate, whatever its size: stock by stockEquilibrium / T units per
    /// hour, demand by demandEquilibrium / <see cref="DemandRestockHours"/>, T = <see cref="RestockHours"/> × <paramref name="slowdown"/> (EVIDENCE
    /// calibration §2: rate = cap / T until the cap). The rate does not depend on the deviation, so the result is the closed form from the trade time
    /// however often a trade re-saves the delta (up to the half-unit rounding of each save). A deficit beyond the cap takes longer than T. A row
    /// without a cap on that side (equilibrium 0) has nothing to return to: its deviation is dropped. A timestamp in the future means no change.
    /// </summary>
    /// <param name="slowdown">The regeneration slowdown of the current states (<see cref="RestockSlowdown"/>; 1 none).</param>
    public static CommodityDelta Restock(CommodityDelta delta,long nowUnixMs,long stockEquilibrium,long demandEquilibrium,long meanPrice,EconomyModelOptions options,
        double slowdown=1)
    {
        var elapsed=nowUnixMs-delta.UpdatedUnixMs;
        if(elapsed<=0)return delta;
        var hours=elapsed/HourMs;var factor=Math.Max(1,slowdown);
        static long Toward(long value,long equilibrium,double hours,double period)
        {
            if(value==0||equilibrium<=0)return 0;
            var left=Math.Abs(value)-equilibrium*hours/period;
            return left<=0?0:Math.Sign(value)*(long)Math.Round(left,MidpointRounding.AwayFromZero);
        }
        return delta with{Stock=Toward(delta.Stock,stockEquilibrium,hours,RestockHours(meanPrice,options)*factor),
            Demand=Toward(delta.Demand,demandEquilibrium,hours,DemandRestockHours(meanPrice,options)*factor),UpdatedUnixMs=nowUnixMs};
    }
    /// <summary>
    /// EVIDENCE (calibration §2c, n 148): under Infrastructure Failure the per-cap regeneration rate is about 5× slower (0.0016 against 0.0087 of
    /// the cap per hour); other states change the cap, not the rate. Product of <see cref="EconomyModelOptions.RestockSlowdowns"/> over the states.
    /// The rate is the current states', also for the time before a state change (POLICY simplification).
    /// </summary>
    public static double RestockSlowdown(IEnumerable<string>? states,EconomyModelOptions options)
    {
        if(states is null)return 1;
        var factor=1.0;
        foreach(var state in states.Select(NormalizeState).Distinct())if(options.RestockSlowdowns.TryGetValue(state,out var value))factor*=value;
        return factor;
    }
    /// <summary>
    /// One commodity's player delta at <paramref name="nowUnixMs"/>: a legal market row restocks toward its state-scaled equilibrium (S5); anything
    /// else (a black-market offer: a prohibited row or a good without a row) decays with <see cref="EconomyModelOptions.RecoveryHalfLifeHours"/>.
    /// Shared by <see cref="Evaluate"/>, <see cref="EconomyTrade.Apply"/> and <see cref="EconomyDeltaJson.Prune"/>.
    /// </summary>
    public static CommodityDelta Recover(EconomyMarket market,SystemEconomy? system,uint commodityId,CommodityDelta delta,long nowUnixMs,EconomyReference reference,EconomyModelOptions options)
    {
        if(market.Row(commodityId) is not {} row||market.IsProhibited(commodityId))return Decay(delta,nowUnixMs,options.RecoveryHalfLifeHours);
        var states=options.ApplyBgsModifiers?PricedStates(market,system,nowUnixMs,options):null;
        var eq=Equilibrium(row,market,states,reference.Category(commodityId),options.StateConsequences,options.StateConsequences?WarProgress(market,system,states,nowUnixMs,options):0,
            ShockAt(market,system,nowUnixMs,reference,options)?.Factor(commodityId));
        return Restock(delta,nowUnixMs,eq.Stock,eq.Demand,reference.MeanPrice(commodityId),options,RestockSlowdown(states,options));
    }
    /// <summary>True when listed prices lag behind trades in windows (per market, or the legacy global window).</summary>
    public static bool Windowed(EconomyModelOptions options)=>options.RepricePeriods.Count>0||options.PriceRecomputeMinutes>0;
    internal static ulong Mix(ulong z)
    {
        z+=0x9E37_79B9_7F4A_7C15UL;
        z=(z^(z>>30))*0xBF58_476D_1CE4_E5B9UL;z=(z^(z>>27))*0x94D0_49BB_1331_11EBUL;
        return z^(z>>31);
    }
    /// <summary>S4: a market's price window length in ms (its weighted pick of <see cref="EconomyModelOptions.RepricePeriods"/>, else the global
    /// window; at least 1 s); 0 when prices are recomputed on every read.</summary>
    public static long RepricePeriod(ulong marketId,EconomyModelOptions options)
    {
        if(options.RepricePeriods is {Count:>0} periods)
        {
            var pick=(long)(Mix(marketId^0x5EED_0F_FA1CEUL)%(ulong)periods.Sum(period=>(long)period.Weight));
            foreach(var (minutes,weight) in periods){if(pick<weight)return Math.Max(1000,(long)Math.Round(minutes*60_000));pick-=weight;}
        }
        return options.PriceRecomputeMinutes<=0?0:Math.Max(1000,(long)Math.Round(options.PriceRecomputeMinutes*60_000));
    }
    /// <summary>S4: a market's window phase in ms (0 for the legacy global window, whose boundaries are floor(t / period)).</summary>
    private static long Phase(ulong marketId,long period,EconomyModelOptions options)=>options.RepricePeriods.Count==0?0:(long)(Mix(marketId^0xC10C_4C0FFEEUL)%(ulong)period);
    /// <summary>S4: the price window of a time at a market (floor((t - phase) / period)); null when prices are recomputed on every read.</summary>
    private static long? Window(long unixMs,ulong marketId,EconomyModelOptions options)
    {
        var period=RepricePeriod(marketId,options);
        if(period==0)return null;
        var (q,r)=Math.DivRem(unixMs-Phase(marketId,period,options),period);
        return r<0?q-1:q;
    }
    /// <summary>S4: start of the market's price window holding <paramref name="unixMs"/>; null without windows.</summary>
    public static long? WindowStart(long unixMs,ulong marketId,EconomyModelOptions options)
    {
        if(Window(unixMs,marketId,options) is not {} window)return null;
        var period=RepricePeriod(marketId,options);
        return window*period+Phase(marketId,period,options);
    }
    /// <summary>
    /// S4: the deviation the listed price uses at <paramref name="nowUnixMs"/>. Inside the window of the last trade: the stored price basis
    /// (<see cref="CommodityDelta.Priced"/>; a delta without one is priced as it stands). From the next window on: the delta recovered to the start
    /// of the current window, so natural restock also reaches the price once per window. Without windows: the delta recovered to now.
    /// </summary>
    public static CommodityDelta PriceBasis(CommodityDelta delta,ulong marketId,long nowUnixMs,Func<long,CommodityDelta> recoverTo,EconomyModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(delta);ArgumentNullException.ThrowIfNull(recoverTo);
        if(Window(nowUnixMs,marketId,options) is not {} window)return recoverTo(nowUnixMs);
        if(Window(delta.UpdatedUnixMs,marketId,options)>=window)return delta.Priced is {} priced?delta with{Stock=priced.Stock,Demand=priced.Demand,Priced=null}:delta;
        return recoverTo(Math.Max(delta.UpdatedUnixMs,WindowStart(nowUnixMs,marketId,options)!.Value));
    }
    /// <summary><see cref="PriceBasis"/> of one commodity with its market's recovery rule (<see cref="Recover"/>).</summary>
    public static CommodityDelta PriceBasis(EconomyMarket market,SystemEconomy? system,uint commodityId,CommodityDelta delta,long nowUnixMs,EconomyReference reference,EconomyModelOptions options)=>
        PriceBasis(delta,market.MarketId,nowUnixMs,at=>Recover(market,system,commodityId,delta,at,reference,options),options);
    /// <summary>0 none (no baseline or nothing left), 1 low (&lt;33% of baseline), 2 medium (&lt;66%), 3 high otherwise.</summary>
    public static int Bracket(long current,long baseline)
    {
        if(baseline<=0||current<=0)return 0;
        var ratio=(double)current/baseline;
        return ratio<0.33?1:ratio<0.66?2:3;
    }
    /// <summary>ceil(0.75*sell): matches every captured pair (e.g. 59823 -> 44868, 53971 -> 40479).</summary>
    public static long FencePrice(long sell)=>sell<=0?0:checked(sell*3+3)/4;
    /// <summary>The buy-price factor at a stock fraction of the cap (<see cref="EconomyModelOptions.BuyKnee"/>, <see cref="EconomyModelOptions.BuyRise"/>).</summary>
    public static double BuyFactor(double stockOfCap,long meanPrice,EconomyModelOptions options)=>
        1+EconomyModelOptions.Tier(options.BuyRise,meanPrice)*Math.Max(0,(options.BuyKnee-Math.Max(0,stockOfCap))/options.BuyKnee);
    /// <summary>The sell-price factor at a demand fraction of its cap (<see cref="EconomyModelOptions.SellKnee"/>, <see cref="EconomyModelOptions.SellFall"/>).</summary>
    public static double SellFactor(double demandOfCap,long meanPrice,EconomyModelOptions options)=>
        1-EconomyModelOptions.Tier(options.SellFall,meanPrice)*Math.Max(0,(options.SellKnee-Math.Max(0,demandOfCap))/options.SellKnee);
    /// <summary>Buy price for the priced stock against the equilibrium (the kinked curve), within the POLICY guards; 0 without a baseline.</summary>
    public static long BuyPrice(double baseline,long stock,long equilibrium,long meanPrice,EconomyModelOptions options)=>
        Factor(baseline,BuyFactor(equilibrium>0?(double)stock/equilibrium:1,meanPrice,options),options);
    /// <summary>Sell price for the priced demand against the equilibrium (the kinked curve), within the POLICY guards; 0 without a baseline.</summary>
    /// <summary>The POLICY glut factor of a priced demand deviation against the demand cap (<see cref="EconomyModelOptions.GlutMaxDecline"/>): 1 while the
    /// unregenerated sales stay within <see cref="EconomyModelOptions.GlutThreshold"/> × the cap, then a smooth decline toward 1 − GlutMaxDecline.</summary>
    /// <remarks>Shared by <see cref="Evaluate"/> (the price) and <see cref="EconomyTrade.Apply"/> (the immediate basis of a sale past the threshold).</remarks>
    public static double GlutFactor(long demandDeviation,long equilibrium,EconomyModelOptions options)
    {
        if(equilibrium<=0||demandDeviation>=0)return 1;
        var overflow=Math.Max(0,-demandDeviation-options.GlutThreshold*equilibrium)/equilibrium;
        return overflow<=0?1:1-options.GlutMaxDecline*(1-Math.Exp(-overflow/options.GlutScale));
    }
    public static long SellPrice(double baseline,long demand,long equilibrium,long meanPrice,EconomyModelOptions options,double glut=1)=>
        Factor(baseline,SellFactor(equilibrium>0?(double)demand/equilibrium:1,meanPrice,options)*glut,options);
    private static long Factor(double baseline,double factor,EconomyModelOptions options)=>
        !(baseline>0)?0:Math.Max(1,(long)Math.Round(baseline*Math.Clamp(factor,options.MinPriceFactor,options.MaxPriceFactor),MidpointRounding.AwayFromZero));

    /// <summary>Limpets: commodity id, unit price (shipyard/prices.drones) and baseline stock (captured market/list row).</summary>
    public const uint DronesId=128066403;
    public const long DronesBuyPrice=100,DronesSellPrice=DronesBuyPrice-1,DronesSupply=219_261;
    /// <summary>
    /// The station's commodity market as the player trades on it (market/list and market/trade). Limpets (Drones, NonMarketable) are
    /// not in the economy pack. Captured market/list (full-20261028-213150): a commodity market lists Drones (stock 219261, buyPrice 91,
    /// sellPrice 90); shipyard/prices.drones is 100 in every capture. POLICY: every market with commodities sells them at the
    /// shipyard/prices unit price from a captured-size baseline stock. It buys them back at <see cref="DronesSellPrice"/>, one credit below
    /// (EVIDENCE: the official row's sellPrice is buyPrice - 1 in every full capture, 91/90 and 101/100; before 2026-11-24 the row carried sell 0,
    /// which the client shows as a 0 Cr sale of the limpets in the hold). No arbitrage: the buy price stays above it. System-level documents keep the pack rows.
    /// </summary>
    public static EconomyMarket WithLimpets(EconomyMarket market)=>market.Commodities.Count>0&&market.Commodities.All(row=>row.CommodityId!=DronesId)
        ?market with{Commodities=[..market.Commodities,new EconomyMarketRow(DronesId,DronesSupply,0,DronesBuyPrice,DronesSellPrice)]}:market;
    public static MarketSnapshot Evaluate(EconomyMarket market,SystemEconomy? system,MarketDeltaState? state,long nowUnixMs,EconomyReference reference,EconomyModelOptions? options=null,bool lawAndDisorder=false)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(reference);
        options??=EconomyModelOptions.Default;options.Validate();
        if(state is not null&&state.MarketId!=market.MarketId)throw new ArgumentException("Delta state belongs to another market.");
        var states=options.ApplyBgsModifiers?PricedStates(market,system,nowUnixMs,options):[];
        var slowdown=RestockSlowdown(states,options);
        var shock=ShockAt(market,system,nowUnixMs,reference,options);
        var warProgress=options.StateConsequences&&options.ApplyBgsModifiers?WarProgress(market,system,states,nowUnixMs,options):0;
        var items=new List<MarketCommodity>(market.Commodities.Count);
        Dictionary<uint,long>? undisturbed=null;
        foreach(var row in market.Commodities.OrderBy(row=>row.CommodityId))
        {
            var category=reference.Category(row.CommodityId);
            var eq=Equilibrium(row,market,options.ApplyBgsModifiers?states:null,category,options.StateConsequences,warProgress,shock?.Factor(row.CommodityId));
            var prohibited=market.IsProhibited(row.CommodityId);
            CommodityDelta? raw=state is not null&&state.Commodities.TryGetValue(row.CommodityId,out var d)?d:null;
            // Black-market stock and demand are applied only in the illicit quote. Feeding those
            // deltas through the legal curve too would discount a delivery twice.
            if(prohibited&&lawAndDisorder)raw=null;
            CommodityDelta At(long at)=>prohibited?Decay(raw!,at,options.RecoveryHalfLifeHours):Restock(raw!,at,eq.Stock,eq.Demand,reference.MeanPrice(row.CommodityId),options,slowdown);
            var delta=raw is null?new(0,0,nowUnixMs):At(nowUnixMs);
            var priced=raw is null?delta:PriceBasis(raw,market.MarketId,nowUnixMs,At,options);
            // A prohibited good is never bought from the commodity market here: its stock delta is the black market's own stock
            // (BlackMarketStock), so the pack row (marketdata, starsystem documents) keeps its baseline stock and price.
            var stock=Math.Max(0,eq.Stock+(prohibited?0:delta.Stock));
            var demand=Math.Max(0,eq.Demand+delta.Demand);
            // S1: price follows stock/demand relative to the state-scaled equilibrium; the measured state price factors scale the base.
            // S4: from the priced (lagged) deviation: flat near the cap, rising below 60% of stock, falling below 50% of demand (the kinked curve).
            var mean=reference.MeanPrice(row.CommodityId);
            var buy=BuyPrice(eq.BuyPrice,Math.Max(0,eq.Stock+(prohibited?0:priced.Stock)),eq.Stock,mean,options);
            var sell=SellPrice(eq.SellPrice,Math.Max(0,eq.Demand+priced.Demand),eq.Demand,mean,options,prohibited?1:GlutFactor(priced.Demand,eq.Demand,options));
            // A row with both prices keeps at most its captured sell/buy ratio, so independent stock/demand moves or leaving a price-moving state
            // (buy and sell scale by different factors) can never make the station pay more than it charges relative to the capture.
            if(row.BuyPrice>0&&row.SellPrice>0&&buy>0)sell=Math.Min(sell,Math.Max(1,(long)Math.Round(buy*(double)row.SellPrice/row.BuyPrice,MidpointRounding.AwayFromZero)));
            if(raw is not null&&lawAndDisorder)(undisturbed??=[])[row.CommodityId]=SellPrice(eq.SellPrice,eq.Demand,eq.Demand,mean,options,1);
            items.Add(new(row.CommodityId,reference.Name(row.CommodityId),category,reference.Symbol(row.CommodityId),stock,buy,sell,FencePrice(sell),demand,
                market.IsProhibited(row.CommodityId)?IllegalLegality:"",reference.MeanPrice(row.CommodityId),Bracket(demand,eq.Demand),Bracket(stock,eq.Stock),
                row.Demand>0?1:0,row.Supply>0?1:0,reference.Rare(row.CommodityId)));
        }
        return new(market.MarketId,nowUnixMs,states,items)
        {
            BlackMarketFactor=shock?.BlackMarket??1,Undisturbed=undisturbed,
            Flow=lawAndDisorder&&market.HasBlackMarket&&!market.IsFleetCarrier&&system is not null
                ?new ContrabandFlow(system,market,state,nowUnixMs,reference,options,states,slowdown,shock?.BlackMarket??1):null
        };
    }

    /// <summary>The station-service name that opens the Search and Rescue contact (the starsystem service key "searchrescue").</summary>
    public const string SearchRescueService="Search and Rescue";
    /// <summary>
    /// searchrescue=1 goods. EVIDENCE (6 of 6 official replies at 5 stations, 8 commodities each, always these): the same eight ids of category
    /// Salvage, stock 0, stockBracket 0, producer 0, legality "", rare 0, meanPrice = the commodity table's cost_mean, fencePrice = ceil(0.75 x sell);
    /// PoliticalPrisoner and ThargoidPod are never consumed (demand 0, bracket 0, consumer 0) and carry a buy price just above sell. The normal market/list
    /// never holds these eight; blackmarket=1 holds them too (normal map + these rows, 1 of 1).
    /// Prices and demand: EVIDENCE the official row of six of these goods equals the pack's market row where the pack has one (4 of 6 captured stations hold them: sell and
    /// demand verbatim, a few units apart on two rows captured at another time), so the pack row is used as is. Otherwise, and always for PoliticalPrisoner and ThargoidPod, which no pack row
    /// holds: INFERRED one fixed value per good, the median sell/mean and demand of the normal stations (official sell/mean is mostly 0.9-1.03 for the consumed goods, with
    /// outliers x0.1 and x2.04). A sale never moves them (the official list was identical after one).
    /// DECISION: the buy price of PoliticalPrisoner and ThargoidPod is kept as captured (6 of 6 official rows carry buyPrice &gt; 0 with stock 0): with no stock the row offers no
    /// purchase, and market/trade refuses to buy any of the eight (<see cref="EconomyTrade.Apply"/>).
    /// </summary>
    private static readonly (uint Id,decimal SellToMean,long Demand)[] SearchRescueGoods=
    [
        (128666752,0.9975m,192),   // USSCargoBlackBox
        (128672123,1.0196m,1092),  // WreckageComponents
        (128672125,0.9798m,115),   // OccupiedCryoPod
        (128672126,0.9959m,192),   // PersonalEffects
        (128672134,0.6172m,0),     // PoliticalPrisoner
        (128672135,0.9979m,192),   // Hostage
        (128672811,1.0109m,880),   // DamagedEscapePod
        (129022406,0.7742m,0),     // ThargoidPod
    ];
    /// <summary>INFERRED: the buy/sell ratio of the two goods with a buy price (official samples 1.0004-1.0100, median 1.0032, rounded).</summary>
    private const decimal SearchRescueBuyMarkup=1.003m;
    private static readonly HashSet<uint> SearchRescueIds=[..SearchRescueGoods.Select(good=>good.Id)];
    public static bool IsSearchRescueGood(uint commodityId)=>SearchRescueIds.Contains(commodityId);
    private static MarketCommodity? SearchRescueRow((uint Id,decimal SellToMean,long Demand) good,EconomyMarket market,EconomyReference reference)
    {
        var mean=reference.MeanPrice(good.Id);
        if(mean<=0)return null;
        var packed=market.Row(good.Id);
        var sell=packed is {SellPrice:>0} row?row.SellPrice:Math.Max(1,(long)decimal.Round(mean*good.SellToMean,0,MidpointRounding.AwayFromZero));
        // The six consumed goods have a table demand above 0; a pack row may report 0 (official: demand 0, demand bracket 1).
        var consumed=good.Demand>0;
        var demand=packed is not null?packed.Demand:good.Demand;
        var buy=consumed?0:(long)decimal.Ceiling(sell*SearchRescueBuyMarkup);
        return new(good.Id,reference.Name(good.Id),reference.Category(good.Id),reference.Symbol(good.Id),0,buy,sell,FencePrice(sell),demand,"",mean,!consumed?0:demand>0?3:1,0,consumed?1:0,0,0);
    }
    /// <summary>searchrescue=1 variant (EVIDENCE, see <see cref="SearchRescueGoods"/>): the official eight rows at a station with the service, none elsewhere.</summary>
    public static IReadOnlyList<MarketCommodity> SearchRescue(EconomyMarket market,EconomyReference reference)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(reference);
        if(!market.HasService(SearchRescueService))return [];
        return SearchRescueGoods.Select(good=>SearchRescueRow(good,market,reference)).OfType<MarketCommodity>().ToArray();
    }
    /// <summary>The listed row of one rescue good at this market, or null when it is not a rescue good or the market has no such contact.</summary>
    public static MarketCommodity? SearchRescueOffer(EconomyMarket market,uint commodityId,EconomyReference reference)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(reference);
        if(!market.HasService(SearchRescueService)||!IsSearchRescueGood(commodityId))return null;
        return SearchRescueRow(Array.Find(SearchRescueGoods,good=>good.Id==commodityId),market,reference);
    }
    /// <summary>Official market/list legality of an illegal row (every captured list writes "I"; legal rows write "").</summary>
    public const string IllegalLegality="I";
    /// <summary>Local bid based on the larger of the market quote and the event-adjusted illegal baseline.
    /// 4.5 applies local supply and demand. Zero means not sellable.</summary>
    public static long IllegalPrice(MarketSnapshot snapshot,uint commodityId,EconomyReference reference,EconomyModelOptions? options=null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(reference);
        options??=EconomyModelOptions.Default;options.Validate();
        var mean=reference.MeanPrice(commodityId);
        var price=IllegalBase(snapshot,commodityId,mean,options);
        return snapshot.Flow is {} flow&&mean>0?flow.Bid(commodityId,price):price;
    }
    private static long IllegalBase(MarketSnapshot snapshot,uint id,long mean,EconomyModelOptions options)=>
        Math.Max(snapshot.Find(id)?.SellPrice??0,mean<=0?0:checked((long)Math.Ceiling(mean*options.BlackMarketPremium*snapshot.BlackMarketFactor)));
    /// <summary>
    /// Black-market sale price (local policy, shared by market/list and market/trade so the client unit price always matches):
    /// a good illegal here (<see cref="BlackMarketLaw"/>) pays <see cref="IllegalPrice"/>; a stolen legal good pays the fence price
    /// ceil(0.75 x row sell), else ceil(0.75 x mean) (captured legal rows: fencePrice = ceil(0.75 x sellPrice)); anything else 0.
    /// </summary>
    public static long BlackMarketPrice(MarketSnapshot snapshot,BlackMarketLaw law,uint commodityId,bool stolen,EconomyReference reference,EconomyModelOptions? options=null)
    {
        ArgumentNullException.ThrowIfNull(law);
        if(law.IsIllegal(commodityId))return IllegalPrice(snapshot,commodityId,reference,options);
        if(!stolen)return 0;
        return snapshot.Find(commodityId) is {SellPrice:>0} row?row.FencePrice:FencePrice(reference.MeanPrice(commodityId));
    }
    /// <summary>
    /// The ask always exceeds the bid at full demand, even when the market is temporarily saturated.
    /// </summary>
    public static long BlackMarketBuyPrice(MarketSnapshot snapshot,uint commodityId,EconomyReference reference,EconomyModelOptions? options=null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(reference);
        options??=EconomyModelOptions.Default;options.Validate();
        var mean=reference.MeanPrice(commodityId);
        if(mean<=0)return 0;
        var baseline=IllegalBase(snapshot,commodityId,mean,options);
        // Above everything this station pays for the good, on the open market too, also after the commander's own sales there have recovered.
        if(snapshot.Flow is {} flow)return flow.Ask(commodityId,Math.Max(flow.Bid(commodityId,baseline,full:true),
            Math.Max(snapshot.Find(commodityId)?.SellPrice??0,snapshot.Undisturbed?.GetValueOrDefault(commodityId)??0)));
        return Math.Max(checked((long)Math.Ceiling(mean*options.BlackMarketBuyPremium)),checked(baseline+1));
    }
    /// <summary>Available stock after local supply and prior purchases.</summary>
    public static long BlackMarketStock(MarketSnapshot snapshot,MarketDeltaState? state,uint commodityId,EconomyModelOptions? options=null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        options??=EconomyModelOptions.Default;options.Validate();
        if(state is not null&&state.MarketId!=snapshot.MarketId)throw new ArgumentException("Delta state belongs to another market.");
        if(snapshot.Flow is {} flow)return flow.Stock(commodityId);
        var delta=state is not null&&state.Commodities.TryGetValue(commodityId,out var d)?Decay(d,snapshot.EvaluatedUnixMs,options.RecoveryHalfLifeHours).Stock:0;
        return Math.Max(0,options.BlackMarketStock+delta);
    }
    /// <summary>
    /// What the black market sells the commander (stock, unit price), or null when it sells nothing of this good: no black market,
    /// purchases switched off (<see cref="EconomyModelOptions.BlackMarketBuys"/>), or the good is not offered (<see cref="BlackMarketLaw.Offers"/>).
    /// </summary>
    public static BlackMarketOffer? BlackMarketOffer(MarketSnapshot snapshot,EconomyMarket market,BlackMarketLaw? law,MarketDeltaState? state,uint commodityId,
        EconomyReference reference,EconomyModelOptions? options=null)
    {
        ArgumentNullException.ThrowIfNull(market);
        options??=EconomyModelOptions.Default;options.Validate();
        if(law is null||!market.HasBlackMarket||!options.BlackMarketBuys||!(snapshot.Flow?.Carries(commodityId)??law.Offers(commodityId)&&law.IsIllegal(commodityId)))return null;
        var price=BlackMarketBuyPrice(snapshot,commodityId,reference,options);
        return price<=0?null:new(BlackMarketStock(snapshot,state,commodityId,options),price);
    }
    /// <summary>
    /// The market/list commodity map (normal variant): every evaluated row plus, for each other commodity in <paramref name="universe"/>, the row
    /// a black market prices (an illegal good). A good illegal here (<see cref="BlackMarketLaw"/>) is written as the captured official
    /// illegal rows are: legality "I" and sellPrice = fencePrice = <see cref="IllegalPrice"/>. Its stock and buyPrice are the black-market
    /// offer (<see cref="BlackMarketOffer"/>, from <paramref name="state"/>), else 0: a row advertises a purchase only when market/trade
    /// accepts it. Without a black market a prohibited row likewise shows no stock or buy price (the commodity market refuses to sell it).
    /// Other rows keep the model values.
    /// A legal good a full station market does not trade is an opportunistic-buyer row (<see cref="OpportunisticSellPrice"/>): sell only, at a bottom price. A legal
    /// buy-only row gets the same bottom sell price, below its buy price (<see cref="BottomSellPrice"/>).
    /// No row without any price is served (<see cref="Priced"/>; owner report 2026-11-24: Alexandrite in the hold showed "0 CR" with an active sell
    /// button at a market that does not trade it, and market/trade refuses such a sale): a commodity this market neither trades nor fences is absent,
    /// as at an official settlement market. EVIDENCE: no official market/list row has buyPrice 0 and sellPrice 0 (16 full replies of 404 rows, 13 small ones).
    /// </summary>
    public static IReadOnlyList<MarketCommodity> Listing(MarketSnapshot snapshot,EconomyMarket market,SystemEconomy? system,EconomyReference reference,IEnumerable<uint> universe,
        EconomyModelOptions? options=null,MarketDeltaState? state=null)=>
        AllRows(snapshot,market,system,reference,universe,options,state).Where(Priced).ToArray();
    /// <summary>
    /// Station types whose official market/list holds the whole commodity table (POLICY over the pack types the audit saw: the large stations). Settlements,
    /// outposts, planetary outposts, megaships, construction depots and fleet carriers keep only their own goods, as the official small markets do.
    /// </summary>
    public static readonly IReadOnlyList<string> OpportunisticBuyerTypes=["Coriolis Starport","Orbis Starport","Ocellus Starport","Dodec Starport","Asteroid base","Planetary Port"];
    public static bool ServesOpportunisticBuyer(EconomyMarket market)=>market.Commodities.Count>0&&!market.IsFleetCarrier
        &&OpportunisticBuyerTypes.Contains(market.Type.Trim(),StringComparer.OrdinalIgnoreCase);
    /// <summary>Categories never bought opportunistically: Powerplay goods (absent from every official full market, 43 of 43).</summary>
    public static readonly IReadOnlyList<string> OpportunisticExcludedCategories=["PowerPlay","Powerplay"];
    private static long Bottom(long basis,EconomyModelOptions options)=>Math.Max(1,(long)Math.Round(basis*options.OpportunisticSellRate,MidpointRounding.AwayFromZero));
    private static bool Excluded(uint commodityId,EconomyReference reference)=>commodityId==DronesId||IsSearchRescueGood(commodityId)
        ||OpportunisticExcludedCategories.Contains(reference.Category(commodityId).Trim(),StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// The opportunistic buyer's unit price for a good this market does not trade (<see cref="EconomyModelOptions.OpportunisticSellRate"/>), or 0 when it has none:
    /// not a full station market, the market trades the good (a pack row, limpets), the good is illegal here (prohibited, polity or contraband: the black market's
    /// business, <see cref="BlackMarketLaw"/>), a rescue good, a Powerplay good, no galactic mean, or the rate is 0. Never a buy price, so no buy-here, sell-here loop.
    /// </summary>
    public static long OpportunisticSellPrice(EconomyMarket market,SystemEconomy? system,uint commodityId,EconomyReference reference,EconomyModelOptions? options=null)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(reference);
        options??=EconomyModelOptions.Default;
        if(options.OpportunisticSellRate<=0||!ServesOpportunisticBuyer(market)||market.Row(commodityId) is not null||market.IsProhibited(commodityId)||Excluded(commodityId,reference))return 0;
        var mean=reference.MeanPrice(commodityId);
        if(mean<=0||new BlackMarketLaw(market,system,reference).IsIllegal(commodityId))return 0;
        return Bottom(mean,options);
    }
    /// <summary>
    /// The bottom sell price of a legal buy-only row (sell 0, buy &gt; 0; e.g. a carrier's sell order): the opportunistic price of its mean (the buy price without one),
    /// at most buy - 1, so selling back never pays more than buying. 0 when the row already has a sell price, is illegal or prohibited here, is a rescue, Powerplay
    /// or limpet row, its buy price is 1 or less, or the rate is 0. Any market type: a good the commander can buy here must never show a 0 Cr sale.
    /// </summary>
    public static long BottomSellPrice(EconomyMarket market,SystemEconomy? system,MarketCommodity row,EconomyReference reference,EconomyModelOptions? options=null)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(row);ArgumentNullException.ThrowIfNull(reference);
        options??=EconomyModelOptions.Default;
        if(options.OpportunisticSellRate<=0||row.SellPrice>0||row.BuyPrice<=1||row.Legality.Length>0||market.IsProhibited(row.Id)||Excluded(row.Id,reference)
            ||new BlackMarketLaw(market,system,reference).IsIllegal(row.Id))return 0;
        var mean=reference.MeanPrice(row.Id);
        return Math.Min(Bottom(mean>0?mean:row.BuyPrice,options),row.BuyPrice-1);
    }
    /// <summary>A row the client can show with a price: something to buy, to sell or to fence. Others are not served (<see cref="Listing"/>).</summary>
    public static bool Priced(MarketCommodity row)=>row.BuyPrice>0||row.SellPrice>0||row.FencePrice>0;
    private static MarketCommodity IllegalRow(MarketCommodity row,MarketSnapshot snapshot,EconomyMarket market,BlackMarketLaw law,
        MarketDeltaState? state,EconomyReference reference,EconomyModelOptions options)
    {
        var price=IllegalPrice(snapshot,row.Id,reference,options);
        var offer=BlackMarketOffer(snapshot,market,law,state,row.Id,reference,options);
        var stock=offer?.Stock??0;
        var flow=price>0&&reference.MeanPrice(row.Id)>0?snapshot.Flow:null;
        var demand=flow?.Demand(row.Id)??row.Demand;
        return row with{SellPrice=price,FencePrice=price,Legality=IllegalLegality,Stock=stock,BuyPrice=offer?.BuyPrice??0,
            StockBracket=Bracket(stock,flow?.Nominal(row.Id)??options.BlackMarketStock),Producer=stock>0?1:0,
            Demand=demand,DemandBracket=flow is null?row.DemandBracket:Bracket(demand,flow.Capacity(row.Id)),
            Consumer=flow is null?row.Consumer:demand>0?1:0};
    }
    /// <summary>Reprice existing 4.5 map entries with the station quote. Do not expand the multi-system
    /// response to the station's entire catalogue or introduce goods omitted by the producer/consumer filter.</summary>
    internal static MarketSnapshot ForMarketData(EconomyMarket market,SystemEconomy system,MarketDeltaState? state,long now,
        EconomyReference reference,EconomyModelOptions options,bool lawAndDisorder)
    {
        var snapshot=Evaluate(market,system,state,now,reference,options,lawAndDisorder);
        if(snapshot.Flow is null)return snapshot;
        var law=new BlackMarketLaw(market,system,reference);
        return snapshot with{Commodities=snapshot.Commodities.Select(row=>
            (row.Producer!=0||row.Consumer!=0)&&!IsSearchRescueGood(row.Id)&&law.IsIllegal(row.Id)
                ?IllegalRow(row,snapshot,market,law,state,reference,options):row).ToArray()};
    }
    private static List<MarketCommodity> AllRows(MarketSnapshot snapshot,EconomyMarket market,SystemEconomy? system,EconomyReference reference,IEnumerable<uint> universe,
        EconomyModelOptions? options,MarketDeltaState? state)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(reference);ArgumentNullException.ThrowIfNull(universe);
        options??=EconomyModelOptions.Default;options.Validate();
        // Without a black market nothing here can buy an illegal good, so no illegal price is advertised (a normal sale would 409).
        BlackMarketLaw? law=market.HasBlackMarket?new BlackMarketLaw(market,system,reference):null;
        var present=snapshot.Commodities.Select(value=>value.Id).ToHashSet();
        var result=new List<MarketCommodity>(snapshot.Commodities.Count);
        foreach(var row in snapshot.Commodities)
        {
            if(IsSearchRescueGood(row.Id))continue;   // EVIDENCE: the eight rescue goods are never rows of the normal list (404 official rows, none of them).
            if(law?.IsIllegal(row.Id)==true)result.Add(IllegalRow(row,snapshot,market,law,state,reference,options));
            else if(law is null&&market.IsProhibited(row.Id))result.Add(row with{Stock=0,BuyPrice=0,StockBracket=0,Producer=0});
            else if(row.SellPrice<=0&&BottomSellPrice(market,system,row,reference,options) is var bottom and >0)result.Add(row with{SellPrice=bottom,FencePrice=FencePrice(bottom)});
            else result.Add(row);
        }
        foreach(var id in universe.Distinct().Order())
        {
            if(!present.Add(id)||IsSearchRescueGood(id))continue;
            var row=new MarketCommodity(id,reference.Name(id),reference.Category(id),reference.Symbol(id),0,0,0,0,0,"",reference.MeanPrice(id),0,0,0,0,reference.Rare(id));
            if(law?.IsIllegal(id)==true)result.Add(IllegalRow(row,snapshot,market,law,state,reference,options));
            else if(OpportunisticSellPrice(market,system,id,reference,options) is var price and >0)
                result.Add(row with{SellPrice=price,FencePrice=FencePrice(price),Demand=options.OpportunisticDemand,DemandBracket=options.OpportunisticDemand>0?1:0});
            else result.Add(row);   // no price: dropped by Listing
        }
        return result;
    }
    /// <summary>
    /// blackmarket=1 variant. Captured official reply (one capture): the full normal commodity map, row for row identical,
    /// plus the Search-and-Rescue rows; the client picks what to show. Locally: <see cref="Listing"/> (the black-market offers) and the
    /// <see cref="SearchRescue"/> rows, over <paramref name="universe"/> plus stolen inventory goods; a stolen legal good absent from
    /// the market gets fencePrice = its black-market price. Empty when the market has no black market.
    /// </summary>
    public static IReadOnlyList<MarketCommodity> BlackMarket(MarketSnapshot snapshot,EconomyMarket market,SystemEconomy? system,EconomyReference reference,
        IEnumerable<uint> universe,IEnumerable<uint> stolenCommodities,EconomyModelOptions? options=null,MarketDeltaState? state=null)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(stolenCommodities);
        if(!market.HasBlackMarket)return [];
        var stolen=stolenCommodities.ToHashSet();
        var law=new BlackMarketLaw(market,system,reference);
        // The fence price of a stolen legal good is set before the unpriced rows are dropped, so a stolen good this market does not trade stays fenceable.
        return AllRows(snapshot,market,system,reference,universe.Concat(stolen),options,state)
            .Select(row=>stolen.Contains(row.Id)&&!law.IsIllegal(row.Id)&&row.SellPrice<=0
                ?row with{FencePrice=BlackMarketPrice(snapshot,law,row.Id,true,reference,options)}:row)
            .Where(Priced).Concat(SearchRescue(market,reference)).ToArray();
    }
    /// <summary>
    /// The rows of <see cref="BlackMarket"/> for a black market that also sells (POLICY owner 2026-10-29), served with allowsDumping=false. EVIDENCE (client
    /// 337337, 0x141f186a0 and 0x141eeb700): with allowsDumping=true, the official station reply, the black-market screen
    /// never creates a purchase row. With false it shows every row with stock as a purchase and every row with demand as a sale, whatever its legality,
    /// and hides a clean sale without demand even for cargo in the hold. So only the goods illegal here are served, plus the <paramref name="stolen"/>
    /// legal goods, which are fenced only, and at a criminal system the goods it sells under the counter while its commodity market only buys them. Every row carries the price market/trade pays (<see cref="BlackMarketPrice"/>), not the
    /// commodity market's opportunistic price or the rescue contact's. An exhausted demand is served as <paramref name="held"/> (units in the hold by commodity), so the cargo stays sellable.
    /// </summary>
    public static IReadOnlyList<MarketCommodity> SellingBlackMarket(IReadOnlyList<MarketCommodity> blackMarket,MarketSnapshot snapshot,EconomyMarket market,
        SystemEconomy? system,EconomyReference reference,IEnumerable<uint> stolen,IReadOnlyDictionary<uint,long> held,EconomyModelOptions? options=null)
    {
        ArgumentNullException.ThrowIfNull(blackMarket);ArgumentNullException.ThrowIfNull(stolen);ArgumentNullException.ThrowIfNull(held);
        var law=new BlackMarketLaw(market,system,reference);var fenced=stolen.ToHashSet();
        var rows=new List<MarketCommodity>();
        foreach(var listed in blackMarket)
        {
            var row=listed;
            if(law.IsIllegal(row.Id))
            {
                // A prohibited rescue good comes from the rescue contact's list, not from IllegalRow.
                if(row.Legality!=IllegalLegality&&BlackMarketPrice(snapshot,law,row.Id,false,reference,options) is var price)
                    row=row with{SellPrice=price,FencePrice=price,Legality=IllegalLegality,Stock=0,BuyPrice=0,StockBracket=0,Producer=0};
                rows.Add(row.Demand<=0&&held.GetValueOrDefault(row.Id) is var units and >0?row with{Demand=units,DemandBracket=1,Consumer=1}:row);
            }
            else
            {
                // A legal good is here to be fenced (stolen), or bought when the station only buys it openly. Its clean sale belongs to the commodity market: no demand.
                var offer=snapshot.Flow is null?null:BlackMarketOffer(snapshot,market,law,null,row.Id,reference,options);
                if(offer is not {Stock:>0}&&!fenced.Contains(row.Id))continue;
                rows.Add(row with{FencePrice=BlackMarketPrice(snapshot,law,row.Id,true,reference,options),Stock=offer?.Stock??0,BuyPrice=offer?.BuyPrice??0,
                    StockBracket=offer is null?0:Bracket(offer.Stock,snapshot.Flow!.Nominal(row.Id)),Producer=offer is {Stock:>0}?1:0,Demand=0,DemandBracket=0,Consumer=0});
            }
        }
        return rows;
    }
}

/// <summary>A black market's sale to the commander: units on offer and the unit price (<see cref="MarketModel.BlackMarketOffer"/>).</summary>
public sealed record BlackMarketOffer(long Stock,long BuyPrice);

/// <summary>
/// Which goods a market's black market takes as illegal (LOCAL POLICY; the pack's per-market "prohibited" list is empty for about
/// 40% of commodity markets, e.g. Jameson Memorial). A good is illegal here when it is
/// (a) prohibited at this market, or
/// (b) prohibited at another market of the same controlling faction in the same system (the polity the starsystem document groups), or
/// (c) banned by the owner's side when none of the owner's markets here came with a list (<see cref="ContrabandLaws"/>: superpower and government; e.g. Imperial Slaves are ordinary cargo in the Empire), or
/// (d) a good that table does not decide in a contraband category of the commodity reference (<see cref="ContrabandCategories"/>; rare goods), or
/// (e) at a market without a law, any good of those categories (an owner without a known government), and of the smuggler catalogue (a criminal one),
/// unless this market trades it legally (a pack row with a price that is not prohibited here): the black market never buys what the
/// commodity market next to it sells or buys legally, so a buy-here, fence-here loop is impossible.
/// </summary>
public sealed class BlackMarketLaw
{
    /// <summary>Reference categories treated as contraband: native names (Narcotics, Slaves, Weapons) and their pack names (Legal Drugs, Slavery).</summary>
    public static readonly IReadOnlyList<string> ContrabandCategories=["Narcotics","Slaves","Weapons","Legal Drugs","Slavery"];
    private readonly EconomyMarket market;
    private readonly EconomyReference reference;
    private readonly HashSet<uint> polity;
    private readonly (string Allegiance,string Government) owner;
    private readonly bool lawless,listed;
    public BlackMarketLaw(EconomyMarket market,SystemEconomy? system,EconomyReference reference)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(reference);
        this.market=market;this.reference=reference;
        owner=ContrabandLaws.Owner(market,system);lawless=EconomyTrade.CriminalSystem(system)||owner.Government==EconomyTrade.CriminalGovernment;
        polity=market.ControllingFaction.Length==0||system is null?[]
            :system.Markets.Where(other=>other.MarketId!=market.MarketId&&string.Equals(other.ControllingFaction,market.ControllingFaction,StringComparison.Ordinal))
                .SelectMany(other=>other.Prohibited).ToHashSet();
        listed=market.Prohibited.Count>0||polity.Count>0;
    }
    public bool IsIllegal(uint commodityId)
    {
        if(market.IsProhibited(commodityId))return true;
        if(market.Row(commodityId) is {} row&&(row.BuyPrice>0||row.SellPrice>0))return false;
        if(polity.Contains(commodityId))return true;
        if(!ContrabandLaws.Known.Contains(commodityId))return IsContraband(commodityId);
        // The owner's captured lists are complete: a table good missing from them is allowed here.
        if(!lawless&&listed)return false;
        return (lawless?null:ContrabandLaws.Bans(commodityId,owner.Allegiance,owner.Government))??(IsContraband(commodityId)||lawless&&ContrabandLaws.Stocked.Contains(commodityId));
    }
    private bool IsContraband(uint commodityId)=>ContrabandCategories.Contains(reference.Category(commodityId).Trim(),StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Goods this black market also SELLS (LOCAL POLICY, owner decision 2026-10-29: buying there is allowed, very expensive): illegal here,
    /// in a contraband category (narcotics, slaves, weapons), made anywhere (the client table's createdAnywhere; rare goods are not), with a
    /// galactic mean. Salvage and mission goods stay sell-only, so a mission's cargo cannot be bought here. A few rare goods appear
    /// in small lots at criminal systems only (ContrabandFlow), never the two an engineer asks for.
    /// </summary>
    public bool Offers(uint commodityId)=>(ContrabandLaws.Stocked.Contains(commodityId)||IsContraband(commodityId)&&reference.CreatedAnywhere(commodityId))
        &&reference.MeanPrice(commodityId)>0&&(IsIllegal(commodityId)||lawless&&!SoldOpenly(commodityId));
    // A criminal market that only buys such a good openly still sells it under the counter; the open sale stays as it is.
    private bool SoldOpenly(uint commodityId)=>market.Row(commodityId) is {BuyPrice:>0};
}
