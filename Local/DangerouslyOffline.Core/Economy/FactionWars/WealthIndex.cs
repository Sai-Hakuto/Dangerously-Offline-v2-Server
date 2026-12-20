namespace DangerouslyOffline.Core.Economy.FactionWars;

/// <summary>One asset of the wealth index: market id, station rank (BgsAsset.Rank) and the market's primary economy.</summary>
public readonly record struct WealthAsset(ulong Market,int Rank,string Economy);
/// <summary>Daily wealth of one populated system (6.4): the three terms in MCr, the asset values and economy factors per market, coordinates.</summary>
public sealed record WealthSystem(ulong Address,long Population,double Pop,double Trade,double Assets,IReadOnlyDictionary<ulong,(double Value,double Economy,int Rank)> Markets,
    (double X,double Y,double Z)? Coords)
{
    public double Total=>Pop+Trade+Assets;
}

/// <summary>
/// System wealth W_sys = W_pop + W_trade + W_assets per populated system (docs/faction-wars/SPEC-2026-11-20.md 6.4), built once per pack load from pack
/// figures the caller hands in (no I/O here). Pure and immutable after <see cref="Add"/>s; the strategic pass and the tactical hooks read it.
/// </summary>
public sealed class WealthIndex(FactionWarOptions options)
{
    private readonly Dictionary<ulong,WealthSystem> systems=new();
    public FactionWarOptions Options=>options;
    public int Count=>systems.Count;
    public IEnumerable<WealthSystem> Systems=>systems.Values;
    public WealthSystem? Find(ulong address)=>systems.GetValueOrDefault(address);

    /// <summary>6.4: the week's stock and demand turning over, Σ_markets Σ_rows (Supply × BuyPrice + Demand × SellPrice) / 7 / 10^6 MCr; fleet carriers excluded.</summary>
    public static double Turnover(IEnumerable<EconomyMarket> markets)
    {
        double sum=0;
        foreach(var m in markets)
        {
            if(m.IsFleetCarrier)continue;
            foreach(var r in m.Commodities)sum+=Math.Max(0,r.Supply)*(double)Math.Max(0,r.BuyPrice)+Math.Max(0,r.Demand)*(double)Math.Max(0,r.SellPrice);
        }
        return sum/7/1e6;
    }
    /// <summary>6.4 W_pop.</summary>
    public static double PopulationTerm(long population,FactionWarOptions o)=>Math.Max(0,o.PopulationScale*Math.Log10(Math.Max(population,o.PopulationMinimum))-o.PopulationOffset);
    /// <summary>6.4 E_f of an economy name (pack text or code): High Tech, Industrial, Refinery 1.1; Extraction, Military 1.0; Agriculture, Tourism,
    /// Service 0.9; Colony 0.7; anything else 1.0.</summary>
    public static double EconomyFactor(string economy)
    {
        var code=StarsystemDocumentBuilder.Code(economy.Replace("$economy_","",StringComparison.OrdinalIgnoreCase));
        return code switch
        {
            "hightech" or "industrial" or "refinery" =>1.1,
            "extraction" or "military" =>1.0,
            "agriculture" or "agri" or "tourism" or "service" =>0.9,
            "colony" =>0.7,
            _ =>1.0,
        };
    }
    public static bool IsMilitary(string economy)=>StarsystemDocumentBuilder.Code(economy.Replace("$economy_","",StringComparison.OrdinalIgnoreCase))=="military";

    /// <summary>Adds (or replaces) one system.</summary>
    public WealthSystem Add(ulong address,long population,double turnover,IEnumerable<WealthAsset> assets,(double X,double Y,double Z)? coords)
    {
        var markets=new Dictionary<ulong,(double,double,int)>();
        foreach(var a in assets)markets[a.Market]=(options.Asset(a.Rank),EconomyFactor(a.Economy),a.Rank);
        var k=options.WealthScale;
        var system=new WealthSystem(address,Math.Max(0,population),k*PopulationTerm(population,options),k*options.TradeFactor*Math.Max(0,turnover),
            k*markets.Values.Sum(m=>m.Item1),markets,coords);
        systems[address]=system;
        return system;
    }

    /// <summary>
    /// 6.4 income split of one system: every present faction's share, I_f = W_sys × (w × assetShare_f + (1 − w) × influence_f) × E_f × N (weariness
    /// is the caller's). <paramref name="owners"/> maps market → owner; <paramref name="influence"/> the present factions; <paramref name="captured"/>
    /// tells whether a market was captured by its owner within the integration window (it then counts at half its A). Shares sum to W_sys when no
    /// asset is integrating and every E is 1.
    /// </summary>
    public static Dictionary<string,double> Split(WealthSystem system,IReadOnlyDictionary<ulong,string> owners,IEnumerable<(string Name,double Influence)> influence,
        FactionWarOptions o,Func<ulong,bool>? captured=null)
    {
        var present=influence.Where(x=>x.Influence>0).ToArray();
        var total=present.Sum(x=>x.Influence);
        var owned=new Dictionary<string,double>(StringComparer.Ordinal);
        var best=new Dictionary<string,(double Value,double Economy)>(StringComparer.Ordinal);
        double sumA=0;
        foreach(var (market,owner) in owners)
        {
            if(!system.Markets.TryGetValue(market,out var m))continue;
            sumA+=m.Value;
            if(owner.Length==0)continue;
            var value=captured?.Invoke(market)==true?m.Value*o.IntegrationFactor:m.Value;
            owned[owner]=owned.GetValueOrDefault(owner)+value;
            if(!best.TryGetValue(owner,out var b)||m.Value>b.Value)best[owner]=(m.Value,m.Economy);
        }
        var result=new Dictionary<string,double>(StringComparer.Ordinal);
        var w=sumA>0?o.AssetShareWeight:0;
        foreach(var (name,inf) in present)
        {
            var share=w*(sumA>0?owned.GetValueOrDefault(name)/sumA:0)+(1-w)*(total>0?inf/total:0);
            var e=best.TryGetValue(name,out var b)?b.Economy:1.0;
            result[name]=system.Total*share*e;
        }
        return result;
    }
}
