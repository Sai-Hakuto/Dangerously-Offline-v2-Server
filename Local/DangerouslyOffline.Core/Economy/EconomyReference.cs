using System.Globalization;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Native commodity reference row from Local/data/native-commodities.json (embedded resource). CreatedAnywhere is the client table's
/// createdAnywhere flag: false for rare goods (e.g. EraninPearlWhisky, LyraeWeed) and mission-only salvage; absent means true.
/// </summary>
public sealed record NativeCommodityInfo(uint Id,string Name,string Category,long? MeanPrice,bool CreatedAnywhere=true);

/// <summary>
/// Commodity naming/category/mean-price lookup. Native data (the client's own commodity table) wins;
/// pack statistics are the fallback. Categories are kept verbatim (e.g. "Waste " has a trailing space).
/// Neither source carries a rare flag today, so Rare is 0 unless a pack commodity sets "rare".
/// </summary>
public sealed class EconomyReference
{
    private static readonly Lazy<IReadOnlyDictionary<uint,NativeCommodityInfo>> bundled=new(LoadBundled);
    public static IReadOnlyDictionary<uint,NativeCommodityInfo> BundledNative=>bundled.Value;
    private readonly IReadOnlyDictionary<uint,EconomyPackCommodity> pack;
    private readonly IReadOnlyDictionary<uint,NativeCommodityInfo> native;
    private readonly Dictionary<string,uint> symbols=new(StringComparer.OrdinalIgnoreCase);
    public EconomyReference(IReadOnlyDictionary<uint,EconomyPackCommodity>? pack,IReadOnlyDictionary<uint,NativeCommodityInfo>? native=null)
    {
        this.pack=pack??new Dictionary<uint,EconomyPackCommodity>();this.native=native??BundledNative;
        foreach(var value in this.native.Values.OrderBy(value=>value.Id))symbols.TryAdd(value.Name,value.Id);
        foreach(var value in this.pack.Values.OrderBy(value=>value.Id)){if(value.Symbol.Length>0)symbols.TryAdd(value.Symbol,value.Id);if(value.Name.Length>0)symbols.TryAdd(value.Name,value.Id);}
    }
    public string Name(uint id)=>native.TryGetValue(id,out var n)&&n.Name.Length>0?n.Name:pack.TryGetValue(id,out var p)&&p.Name.Length>0?p.Name:id.ToString(CultureInfo.InvariantCulture);
    /// <summary>Symbol used for starsystem imported/exported maps: native name (inventory style), else pack symbol.</summary>
    public string Symbol(uint id)=>native.TryGetValue(id,out var n)&&n.Name.Length>0?n.Name:pack.TryGetValue(id,out var p)&&p.Symbol.Length>0?p.Symbol:id.ToString(CultureInfo.InvariantCulture);
    public string Category(uint id)=>native.TryGetValue(id,out var n)&&n.Category.Length>0?n.Category:pack.TryGetValue(id,out var p)?p.Category:"";
    /// <summary>Native cost_mean when present, else pack sell mean, else pack buy mean, else 0.</summary>
    public long MeanPrice(uint id)=>native.TryGetValue(id,out var n)&&n.MeanPrice is {} mean?mean:pack.TryGetValue(id,out var p)?p.SellMean??p.BuyMean??0:0;
    public int Rare(uint id)=>pack.TryGetValue(id,out var p)&&p.Rare?1:0;
    /// <summary>Native createdAnywhere when the client table has the commodity, else "not a pack rare"; unknown commodities are false.</summary>
    public bool CreatedAnywhere(uint id)=>native.TryGetValue(id,out var n)?n.CreatedAnywhere:pack.TryGetValue(id,out var p)&&!p.Rare;
    private IReadOnlyList<uint>? smuggler,rareContraband;
    private bool Contraband(uint id)=>BlackMarketLaw.ContrabandCategories.Contains(Category(id).Trim(),StringComparer.OrdinalIgnoreCase);
    /// <summary>Goods a black market can deal in as ordinary lots: the smuggler catalogue and the ordinary goods of the contraband categories.</summary>
    public IReadOnlyList<uint> SmugglerGoods=>smuggler??=native.Keys.Where(id=>MeanPrice(id)>0&&(ContrabandLaws.Stocked.Contains(id)||Contraband(id)&&CreatedAnywhere(id))).Order().ToArray();
    /// <summary>Rare goods of the contraband categories, without the two an engineer asks for (Lavian Brandy, Kamitra Cigars).</summary>
    public IReadOnlyList<uint> RareContraband=>rareContraband??=native.Keys.Where(id=>MeanPrice(id)>0&&!CreatedAnywhere(id)&&Contraband(id)&&!ContrabandLaws.Known.Contains(id)
        &&id is not (128666747 or 128667081)).Order().ToArray();
    public uint? IdForSymbol(string symbol)=>symbols.TryGetValue(symbol,out var id)?id:null;

    public static IReadOnlyDictionary<uint,NativeCommodityInfo> ParseNative(ReadOnlySpan<byte> json)
    {
        var result=new Dictionary<uint,NativeCommodityInfo>();
        try
        {
            var reader=new Utf8JsonReader(json,new JsonReaderOptions{MaxDepth=16});
            using var document=JsonDocument.ParseValue(ref reader);
            if(!document.RootElement.TryGetProperty("commodities",out var list)||list.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Native commodities have no array.");
            foreach(var item in list.EnumerateArray())
            {
                if(item.ValueKind!=JsonValueKind.Object||!item.TryGetProperty("id",out var idValue)||!idValue.TryGetUInt32(out var id)||id==0)throw new InvalidDataException("Native commodity id is invalid.");
                long? mean=null;
                if(item.TryGetProperty("cost_mean",out var cost))
                {
                    decimal parsed=0;
                    var ok=cost.ValueKind switch{JsonValueKind.String=>decimal.TryParse(cost.GetString(),NumberStyles.Number,CultureInfo.InvariantCulture,out parsed),JsonValueKind.Number=>cost.TryGetDecimal(out parsed),_=>false};
                    if(ok&&parsed>=0&&parsed<9_000_000_000_000)mean=(long)Math.Round(parsed,MidpointRounding.AwayFromZero);
                }
                var createdAnywhere=!item.TryGetProperty("createdAnywhere",out var created)||created.ValueKind!=JsonValueKind.False;
                result[id]=new(id,EconomyPack.Text(item,"name"),EconomyPack.Text(item,"categoryname"),mean,createdAnywhere);
            }
        }
        catch(JsonException error){throw new InvalidDataException("Native commodities JSON is malformed.",error);}
        return result;
    }
    private static readonly Lazy<string?> bundledDocument=new(LoadBundledDocument);
    /// <summary>The embedded native-commodities.json as text (the /2.0/elite/resources/commodities document whose cost_mean the client shows as a
    /// commodity's galactic average), or null when the resource is missing.</summary>
    public static string? BundledNativeDocument=>bundledDocument.Value;
    private static readonly Lazy<string?> bundledLawAndDisorder=new(()=>LoadBundledDocument(".native-commodities-337337.json"));
    /// <summary>
    /// The 4.5 commodities document (client 337337, capture full-20261209-205116 body 000000035, served bytes plus a newline; docs/v2/V2-CONTENT.md),
    /// served to 337337 commanders only. It differs from <see cref="BundledNativeDocument"/> in display flags of three rows (ImperialSlaves,
    /// BootlegLiquor, MetaAlloys) and BootlegLiquor's createdAnywhere; the server's own prices stay on the 334925 table.
    /// </summary>
    public static string? BundledLawAndDisorderDocument=>bundledLawAndDisorder.Value;
    private static string? LoadBundledDocument()=>LoadBundledDocument(".native-commodities.json");
    private static string? LoadBundledDocument(string suffix)
    {
        var assembly=typeof(EconomyReference).Assembly;
        var name=assembly.GetManifestResourceNames().FirstOrDefault(value=>value.EndsWith(suffix,StringComparison.Ordinal));
        if(name is null)return null;
        using var stream=assembly.GetManifestResourceStream(name)!;using var reader=new StreamReader(stream,System.Text.Encoding.UTF8,detectEncodingFromByteOrderMarks:true);
        return reader.ReadToEnd();
    }
    private static IReadOnlyDictionary<uint,NativeCommodityInfo> LoadBundled()=>
        BundledNativeDocument is {} document?ParseNative(System.Text.Encoding.UTF8.GetBytes(document)):new Dictionary<uint,NativeCommodityInfo>();
}
