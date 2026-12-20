using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

// The catalogue stays shared. Only the final choice of cards depends on the pilot.
internal sealed class NativeStore2Feature
{
    private const int Limit=12;
    private readonly object gate=new();
    private NativeStore2Pack.Snapshot? source;
    private int month;
    private NativeStore2Pack.Snapshot? projected;

    internal NativeStore2Pack.Snapshot For(NativeStore2Pack.Snapshot pack,DateTimeOffset time)
    {
        var utc=time.UtcDateTime;
        var index=(utc.Year-2026)*12+utc.Month-12;
        lock(gate)
        {
            if(projected!=null&&ReferenceEquals(source,pack)&&month==index)return projected;
            var result=Build(pack,index);
            source=pack;
            month=index;
            return projected=result;
        }
    }

    private static NativeStore2Pack.Snapshot Build(NativeStore2Pack.Snapshot pack,int index)
    {
        // A model tag plus 554 identifies a ship edition. The starter pack and ground vehicles
        // also have 554, so require a ship loadout and a real matching set of model cosmetics.
        var rows=new List<(NativeStore2Pack.Product Product,HashSet<ulong> Tags,JsonElement Data)>();
        foreach(var (raw,tags) in pack.Modules)
        {
            if(!tags.Overlaps([554,180,203]))continue;
            using var doc=JsonDocument.Parse(raw);
            var row=doc.RootElement;
            var product=pack.Products[row.GetProperty("purchase_sku").GetString()!];
            if(!product.Available||product.Price<=0||row.TryGetProperty("visible",out var visible)&&visible.ValueKind==JsonValueKind.False)continue;
            rows.Add((product,tags,row.Clone()));
        }
        var ships=rows.Where(r=>r.Tags.Count==2&&r.Tags.Contains(554)&&NativeStore2Services.ShipLoadouts(r.Product).Any())
            .GroupBy(r=>r.Tags.Single(tag=>tag!=554)).ToDictionary(g=>g.Key,g=>g.ToArray());
        var models=ships.Keys.Where(model=>rows.Any(r=>r.Tags.Contains(model)&&r.Tags.Contains(180))).Order().ToArray();
        if(models.Length==0)return pack;
        // Shuffle a complete deck once. Each model gets one turn per cycle, including across restarts.
        var shuffle=new Random(202612);
        shuffle.Shuffle(models.AsSpan());
        var first=Array.IndexOf(models,720UL);
        if(first>=0)(models[0],models[first])=(models[first],models[0]);
        var model=models[(index%models.Length+models.Length)%models.Length];
        var editions=ships[model].OrderBy(r=>r.Product.Price).ThenBy(r=>r.Product.Sku,StringComparer.Ordinal).ToArray();
        var rotation=new Random(index);
        rotation.Shuffle(editions.AsSpan());
        var extras=rows.Where(r=>r.Tags.Contains(model)&&!r.Tags.Contains(554)&&!NativeStore2Services.ShipLoadouts(r.Product).Any())
            .OrderBy(r=>r.Product.Sku,StringComparer.Ordinal).ToArray();
        rotation.Shuffle(extras.AsSpan());
        var products=new Dictionary<string,NativeStore2Pack.Product>(pack.Products,StringComparer.Ordinal);
        var discounts=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var (product,_,_) in editions.Concat(extras))
        {
            var price=Math.Max(1,(int)((product.Price*4L+2)/5));
            discounts.Add(product.Sku,price);
            products[product.Sku]=product with{Price=price};
        }

        JsonObject Reprice(JsonElement data,string sku)
        {
            var result=JsonNode.Parse(data.GetRawText())!.AsObject();
            result["original_price"]=pack.Products[sku].Price;
            result["current_price"]=discounts[sku];
            return result;
        }
        var updated=editions.Concat(extras).ToDictionary(r=>r.Product.Sku,r=>Reprice(r.Data,r.Product.Sku).ToJsonString(),StringComparer.Ordinal);
        string ContentRow(JsonElement row)=>updated.TryGetValue(row.GetProperty("purchase_sku").GetString()!,out var text)?text:row.GetRawText();
        string ContentPage(string page)
        {
            using var doc=JsonDocument.Parse(page);
            if(!doc.RootElement.EnumerateArray().Any(r=>discounts.ContainsKey(r.GetProperty("purchase_sku").GetString()!)))return page;
            return "["+string.Join(",",doc.RootElement.EnumerateArray().Select(ContentRow))+"]";
        }
        var modules=pack.Modules.Select(m=>
        {
            if(!m.Attributes.Contains(model))return m;
            using var doc=JsonDocument.Parse(m.Raw);
            return (updated.GetValueOrDefault(doc.RootElement.GetProperty("purchase_sku").GetString()!,m.Raw),m.Attributes);
        }).ToList();

        Card MakeCard(JsonElement data,NativeStore2Pack.Product product,bool hero=false)
        {
            var card=Reprice(data,product.Sku);
            // Older ship editions have a tile and a full product image but no dedicated carousel artwork.
            if(hero&&card["cdn_images"] is JsonObject images
                &&images["carousel_image"]?.GetValue<string>() is null or "" or "no_selection"
                &&images["image"]?.GetValue<string>() is { Length:>1 } path&&path.StartsWith('/'))
            {
                images["carousel_image"]=path;
                card["carousel_image"]="media/catalog/product"+path;
            }
            // The featured wire schema uses empty strings for the included names.
            var grants=new JsonObject();
            foreach(var item in product.Included)grants[item]="";
            card["included_skus"]=grants;
            return new(product.Sku,card.ToJsonString());
        }
        var cards=new Cards(discounts,discounts.Keys.ToDictionary(k=>k,k=>pack.Products[k].Price,StringComparer.Ordinal),
            editions.Select(r=>MakeCard(r.Data,r.Product,true)).ToArray(),
            extras.Where(r=>r.Tags.Contains(180)).Select(r=>MakeCard(r.Data,r.Product)).ToArray(),
            extras.Where(r=>r.Tags.Contains(203)&&!r.Tags.Contains(180)).Select(r=>MakeCard(r.Data,r.Product)).ToArray());
        return pack with{Products=products,Content=pack.Content.ToDictionary(p=>p.Key,p=>ContentPage(p.Value)),Modules=modules,Promotion=cards};
    }

    internal sealed record Card(string Sku,string Json);
    internal sealed record Cards(Dictionary<string,int> Prices,Dictionary<string,int> Original,Card[] Ships,Card[] Paints,Card[] Kits)
    {
        internal string Page(NativeStore2Pack.Snapshot pack,HashSet<string> owned)
        {
            bool Visible(Card card)=>!NativeStore2Services.Owns(pack.Products[card.Sku],owned);
            static void Append(JsonArray list,Card card)
            {
                var row=JsonNode.Parse(card.Json)!.AsObject();
                row["sort_field"]=list.Count+1;
                list.Add(row);
            }
            var carousel=new JsonArray();
            if(Ships.FirstOrDefault(Visible) is {} ship)Append(carousel,ship);
            var featured=new JsonArray();
            var paints=new Queue<Card>(Paints.Where(Visible));
            var kits=new Queue<Card>(Kits.Where(Visible));
            while(featured.Count<Limit&&(paints.Count>0||kits.Count>0))
            {
                var kit=paints.Count==0||featured.Count%3==2&&kits.Count>0;
                Append(featured,(kit?kits:paints).Dequeue());
            }
            return new JsonObject{["featured"]=featured,["carousel"]=carousel}.ToJsonString();
        }
    }
}
