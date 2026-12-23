using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// Persistence format for one touched market: {"format":"edo-economy-delta/1","marketId":U64,
/// "commodities":{"<id>":{"stock":L,"demand":L,"updated":unixMs[,"pricedStock":L,"pricedDemand":L]}}}. Root stores one such object per market in
/// DatabaseState.MarketDeltas. The optional priced pair is the S4 price basis (<see cref="CommodityDelta.Priced"/>); entries without it stay valid.
/// </summary>
public static class EconomyDeltaJson
{
    public const string Format="edo-economy-delta/1";
    public const int MaximumCommodities=4096;
    public static string FileName(ulong marketId)=>marketId.ToString(CultureInfo.InvariantCulture)+".json";

    public static byte[] Serialize(MarketDeltaState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if(state.Commodities.Count>MaximumCommodities)throw new ArgumentException("Delta state exceeds its bound.");
        var buffer=new ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();writer.WriteString("format",Format);writer.WriteNumber("marketId",state.MarketId);
            writer.WriteStartObject("commodities");
            foreach(var (id,delta) in state.Commodities.OrderBy(item=>item.Key))
            {
                writer.WriteStartObject(id.ToString(CultureInfo.InvariantCulture));
                writer.WriteNumber("stock",delta.Stock);writer.WriteNumber("demand",delta.Demand);writer.WriteNumber("updated",delta.UpdatedUnixMs);
                if(delta.Priced is {} priced){writer.WriteNumber("pricedStock",priced.Stock);writer.WriteNumber("pricedDemand",priced.Demand);}
                writer.WriteEndObject();
            }
            writer.WriteEndObject();writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }
    public static MarketDeltaState Deserialize(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader=new Utf8JsonReader(json,new JsonReaderOptions{MaxDepth=8});
            using var document=JsonDocument.ParseValue(ref reader);
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||EconomyPack.Text(root,"format")!=Format||!root.TryGetProperty("marketId",out var id)||!id.TryGetUInt64(out var marketId)||marketId==0
                ||!root.TryGetProperty("commodities",out var list)||list.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Economy delta state is invalid.");
            var result=new Dictionary<uint,CommodityDelta>();
            foreach(var item in list.EnumerateObject())
            {
                if(result.Count>=MaximumCommodities||!uint.TryParse(item.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var commodity)||commodity==0||item.Value.ValueKind!=JsonValueKind.Object
                    ||!item.Value.TryGetProperty("stock",out var s)||!s.TryGetInt64(out var stock)||!item.Value.TryGetProperty("demand",out var d)||!d.TryGetInt64(out var demand)
                    ||!item.Value.TryGetProperty("updated",out var u)||!u.TryGetInt64(out var updated)||Math.Abs(stock)>1_000_000_000_000||Math.Abs(demand)>1_000_000_000_000)
                    throw new InvalidDataException("Economy delta commodity is invalid.");
                var hasStock=item.Value.TryGetProperty("pricedStock",out var ps);var hasDemand=item.Value.TryGetProperty("pricedDemand",out var pd);
                (long,long)? priced=null;
                if(hasStock||hasDemand)
                {
                    if(!hasStock||!hasDemand||!ps.TryGetInt64(out var pricedStock)||!pd.TryGetInt64(out var pricedDemand)||Math.Abs(pricedStock)>1_000_000_000_000||Math.Abs(pricedDemand)>1_000_000_000_000)
                        throw new InvalidDataException("Economy delta price basis is invalid.");
                    priced=(pricedStock,pricedDemand);
                }
                result[commodity]=new(stock,demand,updated){Priced=priced};
            }
            return new(marketId,result);
        }
        catch(JsonException error){throw new InvalidDataException("Economy delta JSON is malformed.",error);}
        catch(InvalidOperationException error){throw new InvalidDataException("Economy delta has a mistyped member.",error);}
    }
    /// <summary>Drops commodities whose recovered delta (<see cref="MarketModel.Recover"/> at this market) is zero; returns null when nothing remains (root may delete the file).</summary>
    public static MarketDeltaState? Prune(MarketDeltaState state,long nowUnixMs,EconomyMarket market,SystemEconomy? system,EconomyReference reference,EconomyModelOptions? options=null,
        bool lawAndDisorder=false)
    {
        ArgumentNullException.ThrowIfNull(state);ArgumentNullException.ThrowIfNull(market);ArgumentNullException.ThrowIfNull(reference);
        options??=EconomyModelOptions.Default;options.Validate();
        // Kept while the delta or the deviation the listed price still uses (S4) is not zero.
        var flow=lawAndDisorder&&system is not null&&market.HasBlackMarket&&!market.IsFleetCarrier?MarketModel.Evaluate(market,system,state,nowUnixMs,reference,options,true).Flow:null;
        var law=flow is null?null:new BlackMarketLaw(market,system,reference);
        bool Moved(uint id)=>flow!.Current(id) is not {Stock:0,Demand:0}||flow.Settled(id) is not {Stock:0,Demand:0};
        var kept=state.Commodities.Where(item=>(item.Key&ContrabandFlow.UnderTheCounter)!=0
                // Gone once the open market stopped trading the good (the key is the good itself then) or no black market is left.
                // A trade by a commander without the 4.5 market does not know these and leaves them alone.
                ?!lawAndDisorder||flow is not null&&flow.Key(item.Key&~ContrabandFlow.UnderTheCounter)==item.Key&&Moved(item.Key&~ContrabandFlow.UnderTheCounter)
                :law?.IsIllegal(item.Key)==true
                ?Moved(item.Key)
                :MarketModel.Recover(market,system,item.Key,item.Value,nowUnixMs,reference,options) is not {Stock:0,Demand:0}
                ||MarketModel.PriceBasis(market,system,item.Key,item.Value,nowUnixMs,reference,options) is not {Stock:0,Demand:0})
            .ToDictionary(item=>item.Key,item=>item.Value);
        return kept.Count==0?null:new(state.MarketId,kept);
    }
}
