using System.Globalization;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>Produce and consume intensity of one commodity for one economy mix, each in [0, 1] (<see cref="EconomyIntensity"/>).</summary>
public readonly record struct Intensity(double Produce,double Consume)
{
    public static Intensity None{get;}=new(0,0);
}

/// <summary>
/// THE produce/consume table of the live economy (docs/ECONOMY-LIVE.md section 4): for each station economy type and commodity, the share of
/// trade-grade markets of that economy that SELL it (supply &gt; 0) and that only BUY it (demand &gt; 0, supply 0). Built from the economy pack's market
/// rows by testing_tools/economy-live/build_intensity_table.py and shipped as Local/data/economy-intensity.json (EVIDENCE: the 2026-10-29 pack,
/// derived from the public station dump; 251,426 markets). It is the one place a goods choice reads "what an economy type makes and needs":
/// a market's own rows decide what it buys and sells, the table weights the choice among them and stands in for a market without rows.
/// A later flow layer (sources and sinks per economy type and population) reads the same table.
/// </summary>
public sealed class EconomyIntensity
{
    public const string Format="edo-economy-intensity/1";
    private static readonly Lazy<EconomyIntensity> bundled=new(LoadBundled);
    /// <summary>The shipped table (empty when the resource is missing).</summary>
    public static EconomyIntensity Bundled=>bundled.Value;
    private readonly Dictionary<string,int> economies=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int Economy,uint Commodity),Intensity> cells=[];
    public IReadOnlyList<string> Economies{get;}
    /// <summary>Trade-grade market weight per economy in the source sample (diagnostics; a station split over two economies counts in both by share).</summary>
    public IReadOnlyList<double> MarketWeight{get;}

    private EconomyIntensity(IReadOnlyList<string> names,IReadOnlyList<double> weight,IEnumerable<(int Economy,uint Commodity,Intensity Value)> rows)
    {
        Economies=names;MarketWeight=weight;
        for(var i=0;i<names.Count;i++)economies[names[i]]=i;
        var total=weight.Count==names.Count?weight.Sum():0;
        foreach(var (economy,commodity,value) in rows)
        {
            cells[(economy,commodity)]=value;
            if(value.Produce>maxProduce.GetValueOrDefault(commodity))maxProduce[commodity]=value.Produce;
            if(total>0)ubiquity[commodity]=ubiquity.GetValueOrDefault(commodity)+value.Produce*weight[economy]/total;
        }
    }
    private readonly Dictionary<uint,double> ubiquity=[];
    /// <summary>The market-weighted share of all trade-grade markets that sell a commodity (hydrogen fuel and biowaste ≈ 0.95: every station makes
    /// them). A delivery that no destination asks for prefers goods that are not everywhere.</summary>
    public double Ubiquity(uint commodity)=>ubiquity.GetValueOrDefault(commodity);
    private readonly Dictionary<uint,double> maxProduce=[];
    /// <summary>The largest produce share of a commodity over the economies (0: no economy type sells it, e.g. salvage, rare goods sold at one
    /// station, mission-only goods). A mission only names goods with a share of at least <see cref="ProducedThreshold"/>, so they can be bought.</summary>
    public double MaxProduce(uint commodity)=>maxProduce.GetValueOrDefault(commodity);
    /// <summary>POLICY: a good counts as produced somewhere when at least 0.5% of one economy type's markets sell it.</summary>
    public const double ProducedThreshold=0.005;
    public static EconomyIntensity Empty{get;}=new([],[],[]);

    /// <summary>Intensity of one commodity for one economy type ("High Tech", case-insensitive); zero for an unknown economy or commodity.</summary>
    public Intensity Of(string economy,uint commodity)=>economies.TryGetValue(economy,out var index)&&cells.TryGetValue((index,commodity),out var value)?value:Intensity.None;
    /// <summary>The share-weighted intensity of an economy mix (economy → share, any positive scale; unknown economies count as zero).</summary>
    public Intensity Of(IReadOnlyDictionary<string,double> mix,uint commodity)
    {
        double total=0,produce=0,consume=0;
        foreach(var (economy,share) in mix)
        {
            if(!(share>0)||!double.IsFinite(share))continue;
            total+=share;var value=Of(economy,commodity);produce+=share*value.Produce;consume+=share*value.Consume;
        }
        return total<=0?Intensity.None:new(produce/total,consume/total);
    }
    /// <summary>POLICY: the economy mix of a market: its own station economies when the pack lists them, else the system's primary (0.7) and
    /// secondary (0.3) economy, else the market's primary economy.</summary>
    public static IReadOnlyDictionary<string,double> Mix(EconomyMarket? market,SystemEconomy? system)
    {
        if(market?.Economies is {Count:>0} own&&own.Values.Any(value=>value>0))return own;
        var mix=new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase);
        static bool Named(string? value)=>value is {Length:>0}&&!value.Equals("None",StringComparison.OrdinalIgnoreCase);
        if(Named(system?.PrimaryEconomy))mix[system!.PrimaryEconomy]=0.7;
        if(Named(system?.SecondaryEconomy))mix[system!.SecondaryEconomy]=mix.GetValueOrDefault(system!.SecondaryEconomy)+0.3;
        if(mix.Count==0&&Named(market?.PrimaryEconomy))mix[market!.PrimaryEconomy]=1;
        return mix;
    }

    /// <summary>Parses the table (format <see cref="Format"/>); throws InvalidDataException for anything else.</summary>
    public static EconomyIntensity Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader=new Utf8JsonReader(json,new JsonReaderOptions{MaxDepth=8});
            using var document=JsonDocument.ParseValue(ref reader);
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.GetString()!=Format)throw new InvalidDataException("Intensity table has another format.");
            var names=root.GetProperty("economies").EnumerateArray().Select(value=>value.GetString()??throw new InvalidDataException("Economy name is not a string.")).ToArray();
            var weight=root.TryGetProperty("marketWeight",out var w)?w.EnumerateArray().Select(value=>value.GetDouble()).ToArray():[];
            var rows=new List<(int,uint,Intensity)>();
            foreach(var row in root.GetProperty("rows").EnumerateArray())
            {
                if(row.GetArrayLength()!=4)throw new InvalidDataException("Intensity row is not [commodity, economy, produce, consume].");
                var commodity=row[0].GetUInt32();var economy=row[1].GetInt32();double produce=row[2].GetDouble(),consume=row[3].GetDouble();
                if(economy<0||economy>=names.Length||produce is <0 or >1||consume is <0 or >1)throw new InvalidDataException("Intensity row is out of range.");
                rows.Add((economy,commodity,new(produce,consume)));
            }
            return new(names,weight,rows);
        }
        catch(Exception error)when(error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {throw new InvalidDataException("Intensity table is malformed.",error);}
    }
    private static EconomyIntensity LoadBundled()
    {
        var assembly=typeof(EconomyIntensity).Assembly;
        var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith(".economy-intensity.json",StringComparison.Ordinal));
        if(name is null)return Empty;
        using var stream=assembly.GetManifestResourceStream(name)!;using var memory=new MemoryStream();stream.CopyTo(memory);
        return Parse(memory.ToArray());
    }
    public override string ToString()=>string.Create(CultureInfo.InvariantCulture,$"{Economies.Count} economies, {cells.Count} cells");
}
