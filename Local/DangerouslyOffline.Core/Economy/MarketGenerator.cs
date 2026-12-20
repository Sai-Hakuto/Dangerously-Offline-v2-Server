using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// S6: a deterministic commodity market for a station the pack has no rows for (a new or colonised station, a station-pack system).
/// EVIDENCE (docs/ECONOMY-CALIBRATION.md section 4, produce-consume-matrix.tsv on branch development; shipped as
/// Local/data/market-generator-intensity.json by testing_tools/market-calibration/build_generator_table.py): single-economy stations with no active
/// state, per station class × economy × commodity. A station of economy e sells the goods that at least half of e's stations of its class sell
/// (supply share ≥ 0.5) and buys the goods at least half of them buy, in the measured no-state quantity:
/// units = intensity (median, at 1 billion population) × station-type share × (population / 1e9)^slope (the MARKET-MODEL §5 constants the
/// intensity was normalised by, <see cref="StationFactors"/>). Prices: the measured median buy/mean and sell/mean of that cell (else 0.87 and
/// 1.15); a produced good sells at 0.956 × its buy price (§2b), so no station buys above its own sale price. A class without data uses "all".
/// Mixed economies (EVIDENCE: a good of an economy with share p = 0.1-0.2 is present at 22-31% of such stations, at p = 0.8-0.9 at 78-86%):
/// each good of a minor economy is present with probability 0.1 + 0.85 × p (a stable hash of market, economy and good), and its quantity is
/// scaled by p (POLICY). The rows are a no-state equilibrium that the current state then scales (S1). The population of a system without one is
/// POLICY. Replaces the POLICY base of 10,000 units and the cross-sectional goods lists (2026-11-08).
/// </summary>
public static class MarketGenerator
{
    public const double ReferencePopulation=1e9,DefaultPopulation=1e6;
    /// <summary>EVIDENCE §2.1: median per-commodity buy/mean and sell/mean (fallback when a cell has no price); §2b: producer sell/buy.</summary>
    public const double BuyOfMean=0.87,SellOfMean=1.15,ProducerSellOfBuy=0.956;
    /// <summary>The presence threshold of a good in a class × economy cell (share of stations that sell, respectively buy it).</summary>
    public const double PresenceShare=0.5;
    public const string TableResource="market-generator-intensity.json";
    internal sealed record Cell(uint Commodity,double SupplyShare,double SupplyIntensity,double DemandShare,double DemandIntensity,double? BuyOverMean,double? SellOverMean);
    private static readonly Lazy<Dictionary<(string Class,string Economy),Cell[]>> table=new(Load);
    /// <summary>The shipped table; a missing or malformed resource degrades to an empty table (logged once: rowless markets stay empty) instead of
    /// failing market reads.</summary>
    private static Dictionary<(string,string),Cell[]> Load()
    {
        try
        {
            var assembly=typeof(MarketGenerator).Assembly;
            var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith("."+TableResource,StringComparison.Ordinal))
                ??throw new InvalidDataException("The market generator table resource is missing.");
            using var stream=assembly.GetManifestResourceStream(name)!;using var reader=new StreamReader(stream);
            return Parse(reader.ReadToEnd());
        }
        catch(InvalidDataException error)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("error","economy","market.generator.invalid","The market generator table could not be read; rowless markets are served without generated rows.",exception:error);
            return [];
        }
    }
    /// <summary>Parses the generator table (format edo-market-generator/1); any malformed content is an InvalidDataException.</summary>
    internal static Dictionary<(string Class,string Economy),Cell[]> Parse(string json)
    {
        try
        {
            using var document=JsonDocument.Parse(json);
            if(document.RootElement.GetProperty("format").GetString()!="edo-market-generator/1")throw new InvalidDataException("The market generator table has another format.");
            static double? Number(JsonElement value)=>value.ValueKind==JsonValueKind.Number?value.GetDouble():null;
            return document.RootElement.GetProperty("rows").EnumerateArray()
                .Select(row=>(Key:(row[0].GetString()??throw new InvalidDataException("A class is missing."),row[1].GetString()??throw new InvalidDataException("An economy is missing.")),
                    Cell:new Cell(row[2].GetUInt32(),row[3].GetDouble(),Number(row[4])??0,row[5].GetDouble(),Number(row[6])??0,Number(row[7]),Number(row[8]))))
                .GroupBy(item=>item.Key).ToDictionary(group=>group.Key,group=>group.Select(item=>item.Cell).OrderBy(cell=>cell.Commodity).ToArray());
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException or OverflowException)
        {throw new InvalidDataException("The market generator table is malformed.",error);}
    }
    private static readonly Lazy<HashSet<string>> economyNames=new(()=>table.Value.Keys.Select(key=>key.Economy).ToHashSet(StringComparer.Ordinal));
    /// <summary>Lower-case letters without the journal "$economy_" prefix; "Agri" is Agriculture.</summary>
    public static string NormalizeEconomy(string name)
    {
        var key=new string(name.Where(char.IsAsciiLetter).Select(char.ToLowerInvariant).ToArray());
        if(key.StartsWith("economy",StringComparison.Ordinal))key=key[7..];
        return key=="agri"?"agriculture":key;
    }
    /// <summary>
    /// EVIDENCE analysis §6 (supply / demand share against a large orbital in the same system) and §5 (log-log population slope of supply / demand)
    /// by station type. Dodec (share not measured) and Asteroid base (share 1.39 on 45 pairs only) are POLICY 1; an unknown type is an outpost, or a
    /// settlement on a surface.
    /// </summary>
    public static (double Supply,double Demand,double SupplySlope,double DemandSlope) StationFactors(EconomyMarket market)
    {
        ArgumentNullException.ThrowIfNull(market);
        var key=new string(market.Type.Where(char.IsAsciiLetter).Select(char.ToLowerInvariant).ToArray());
        (double,double,double,double) outpost=(0.778,0.708,0.278,0.354),settlement=(0.016,0.006,0.06,0.034);
        if(key.Contains("coriolis"))return (1,1,0.35,0.375);
        if(key.Contains("orbis"))return (1,1,0.329,0.355);
        if(key.Contains("ocellus"))return (1,1,0.386,0.441);
        if(key.Contains("dodec"))return (1,1,0.471,0.47);
        if(key.Contains("asteroid"))return (1,1,0.13,0.128);
        if(key.Contains("mega"))return (0.349,0.801,0.457,0.40);
        if(key.Contains("planetaryport")||key.Contains("craterport"))return (0.142,0.067,0.123,0.10);
        if(key.Contains("planetaryoutpost")||key.Contains("crateroutpost")||key.Contains("surfacestation"))return (0.077,0.037,0.171,0.131);
        if(key.Contains("settlement"))return settlement;
        if(key.Contains("outpost"))return outpost;
        return market.IsSurface?settlement:outpost;
    }
    /// <summary>The station's economies with shares summing to 1 (pack percentages or fractions alike), else its primary economy; unknown economies are dropped.</summary>
    public static IReadOnlyList<(string Economy,double Share)> Shares(EconomyMarket market,SystemEconomy? system)
    {
        ArgumentNullException.ThrowIfNull(market);
        var listed=market.Economies.Where(item=>double.IsFinite(item.Value)&&item.Value>0).Select(item=>(Economy:NormalizeEconomy(item.Key),item.Value))
            .Where(item=>economyNames.Value.Contains(item.Economy)).ToArray();
        if(listed.Length==0)
        {
            var primary=NormalizeEconomy(market.PrimaryEconomy.Length>0?market.PrimaryEconomy:system?.PrimaryEconomy??"");
            return economyNames.Value.Contains(primary)?[(primary,1.0)]:[];
        }
        var total=listed.Sum(item=>item.Value);
        return listed.GroupBy(item=>item.Economy).Select(group=>(group.Key,group.Sum(item=>item.Value)/total)).OrderBy(item=>item.Key,StringComparer.Ordinal).ToArray();
    }
    /// <summary>A commodity market without rows: not a fleet carrier or construction depot, with a Market (pack) or commodities (journal) service.</summary>
    public static bool NeedsRows(EconomyMarket market)=>market.Commodities.Count==0&&!market.IsFleetCarrier&&!market.Type.Contains("Construction",StringComparison.OrdinalIgnoreCase)
        &&(market.HasService("Market")||market.HasService("commodities"));
    /// <summary>The calibration's station class of a market type: orbital (Coriolis, Orbis, Ocellus, Dodec, asteroid base), outpost, surface, settlement;
    /// else "all".</summary>
    public static string StationClass(EconomyMarket market)
    {
        var key=new string(market.Type.Where(char.IsAsciiLetter).Select(char.ToLowerInvariant).ToArray());
        if(key.Contains("coriolis")||key.Contains("orbis")||key.Contains("ocellus")||key.Contains("dodec")||key.Contains("asteroid")||key.Contains("bernal"))return "orbital";
        if(key.Contains("planetary")||key.Contains("crater")||key.Contains("surfacestation"))return "surface";
        if(key.Contains("settlement"))return "settlement";
        if(key.Contains("outpost"))return "outpost";
        return market.IsSurface?"settlement":"all";
    }
    private static ulong Mix(ulong z)
    {
        z+=0x9E37_79B9_7F4A_7C15UL;
        z=(z^(z>>30))*0xBF58_476D_1CE4_E5B9UL;z=(z^(z>>27))*0x94D0_49BB_1331_11EBUL;
        return z^(z>>31);
    }
    private static ulong Fnv(string text){var h=14695981039346656037UL;foreach(var c in text){h^=c;h*=1099511628211UL;}return h;}
    /// <summary>EVIDENCE fit (calibration §4 "Mixed economies"): the chance that a good of an economy with share p is listed.</summary>
    public static double Presence(double share)=>share>=0.99?1:Math.Clamp(0.1+0.85*share,0,1);
    private static bool Present(ulong market,string economy,uint commodity,double share)=>
        share>=0.99||(Mix(market^Fnv(economy)^((ulong)commodity*0x9E37_79B9UL))>>11)*(1.0/(1UL<<53))<Presence(share);
    /// <summary>
    /// The market with generated rows when it <see cref="NeedsRows"/> and has a known economy, else unchanged. The rows are a no-state equilibrium
    /// (<see cref="EconomyMarket.SnapshotStates"/> stays empty), so the current states scale them in full (S1).
    /// </summary>
    public static EconomyMarket Fill(EconomyMarket market,SystemEconomy? system,EconomyReference reference)
    {
        ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(reference);
        if(!NeedsRows(market)||Shares(market,system) is not {Count:>0} shares)return market;
        var factors=StationFactors(market);var stationClass=StationClass(market);
        var population=system?.Population is long known&&known>0?known:DefaultPopulation;
        var supplyScale=factors.Supply*Math.Pow(population/ReferencePopulation,factors.SupplySlope);
        var demandScale=factors.Demand*Math.Pow(population/ReferencePopulation,factors.DemandSlope);
        var supply=new Dictionary<uint,double>();var demand=new Dictionary<uint,double>();
        // The price ratios of the economy with the largest share that lists the good (ties: name order, Shares is sorted).
        var prices=new Dictionary<uint,(double Share,double? Buy,double? Sell)>();
        foreach(var (economy,share) in shares)
        {
            var cells=table.Value.GetValueOrDefault((stationClass,economy))??table.Value.GetValueOrDefault(("all",economy))??[];
            foreach(var cell in cells)
            {
                var sells=cell.SupplyShare>=PresenceShare&&cell.SupplyIntensity>0;var buys=cell.DemandShare>=PresenceShare&&cell.DemandIntensity>0;
                if(!sells&&!buys||!Present(market.MarketId,economy,cell.Commodity,share))continue;
                if(sells)supply[cell.Commodity]=supply.GetValueOrDefault(cell.Commodity)+share*cell.SupplyIntensity*supplyScale;
                if(buys)demand[cell.Commodity]=demand.GetValueOrDefault(cell.Commodity)+share*cell.DemandIntensity*demandScale;
                if(!prices.TryGetValue(cell.Commodity,out var best)||share>best.Share)prices[cell.Commodity]=(share,cell.BuyOverMean,cell.SellOverMean);
            }
        }
        static long Units(double value)=>Math.Max(1,(long)Math.Round(value,MidpointRounding.AwayFromZero));
        var rows=new List<EconomyMarketRow>();
        foreach(var id in supply.Keys.Union(demand.Keys).Order())
        {
            var mean=reference.MeanPrice(id);
            if(mean<=0)continue;
            var ratio=prices[id];
            var stock=supply.TryGetValue(id,out var s)?Units(s):0;var wanted=demand.TryGetValue(id,out var d)?Units(d):0;
            // A row sells or buys a good, not both (EVIDENCE: a pure consumer has no stock): the larger side of a mixed station is kept.
            if(stock>0&&wanted>0){if(stock>=wanted)wanted=0;else stock=0;}
            var buy=stock>0?Units(mean*(ratio.Buy is >0 and var b?b:BuyOfMean)):0;
            rows.Add(new(id,stock,wanted,buy,stock>0?Units(buy*ProducerSellOfBuy):Units(mean*(ratio.Sell is >0 and var x?x:SellOfMean))));
        }
        // The rows are a no-state equilibrium: drop any snapshot stamped on the rowless pack record, so the current state applies in full.
        return rows.Count==0?market:market with{Commodities=rows,SnapshotStates=[]};
    }
}
