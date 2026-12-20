using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core;

internal static partial class NativeStoreServices
{
    // 337337 also sends a body-only PUT from the in-station screen. The server log
    // confirms method, query keys and size only. Never substitute a caller-supplied price.
    private static IReadOnlyDictionary<string,string> LiveryOrderFields(IReadOnlyDictionary<string,string> query,byte[] body)
    {
        static NativeDataException Invalid()=>new(400,"Invalid livery order body.");
        if(body.Length>16384)throw Invalid();
        var fields=new Dictionary<string,string>(query,StringComparer.Ordinal);
        void Add(string name,string value)
        {
            var key=name switch
            {
                "sku" or "purchase_sku" or "purchaseSku"=>"sku",
                "item_skus" or "itemSkus"=>"item_skus",
                "price" or "current_price" or "cost"=>"quotedPrice",
                _=>null
            };
            if(key is null)return;
            if(fields.TryGetValue(key,out var prior)&&prior!=value)throw Invalid();
            fields[key]=value;
        }
        try
        {
            var text=System.Text.Encoding.UTF8.GetString(body).Trim();
            if(text.StartsWith('{'))
            {
                using var document=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=6});
                // Livery checks out a single product, including when 4.5 uses the Store2
                // basket envelope. Do not touch the actual basket or accept a partial order.
                bool hasLine=false;
                foreach(var field in document.RootElement.EnumerateObject())
                {
                    if(field.Name=="skus")
                    {
                        if(hasLine||field.Value.ValueKind!=JsonValueKind.Array||field.Value.GetArrayLength()!=1)throw Invalid();
                        hasLine=true;
                        var line=field.Value[0];
                        if(line.ValueKind!=JsonValueKind.Object||line.EnumerateObject().Count()!=2||
                            !line.TryGetProperty("sku",out var product)||product.ValueKind!=JsonValueKind.String||
                            product.GetString() is not {} sku||!ValidSku(sku)||
                            !line.TryGetProperty("price",out var quote)||quote.ValueKind!=JsonValueKind.Number||
                            !quote.TryGetInt32(out var price)||price is <0 or >MaximumPrice)throw Invalid();
                        Add("sku",sku);
                        Add("price",price.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else if(field.Name is "item_skus" or "itemSkus"&&field.Value.ValueKind==JsonValueKind.Array)
                    {
                        if(field.Value.GetArrayLength()>MaximumSkus+1)throw Invalid();
                        Add(field.Name,string.Join(",",field.Value.EnumerateArray().Select(v=>
                            v.ValueKind==JsonValueKind.String&&v.GetString() is {} sku&&(sku.Length==0||ValidSku(sku))?sku:throw Invalid())));
                    }
                    else if(field.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)Add(field.Name,field.Value.ToString());
                    else if(field.Name is "sku" or "item_skus" or "itemSkus" or "purchase_sku" or "purchaseSku" or "price" or "cost" or "current_price")throw Invalid();
                }
            }
            else
                foreach(var pair in text.Split('&'))
                {
                    int split=pair.IndexOf('=');
                    if(split<1)throw Invalid();
                    Add(System.Net.WebUtility.UrlDecode(pair[..split]),System.Net.WebUtility.UrlDecode(pair[(split+1)..]));
                }
        }
        catch(JsonException){throw Invalid();}
        if(!fields.ContainsKey("sku"))throw Invalid();
        return fields;
    }

    // The 4.5 shop and the older in-station livery screen use different documents.
    // Link their real offer SKUs to fittable IDs. Neither source alone has both.
    // A reload of either pack changes the cache key. Ownership never enters this cache.
    private static readonly ConditionalWeakTable<NativeStore2Pack.Snapshot,ConditionalWeakTable<string,StoreCatalogue>> LiveryPages=new();

    private static StoreCatalogue LiveryFor(NativeStore2Pack.Snapshot snapshot,string loadouts)=>
        LiveryPages.GetValue(snapshot,static _=>new()).GetValue(loadouts,text=>BuildLivery(snapshot,text));

    private static StoreCatalogue BuildLivery(NativeStore2Pack.Snapshot snapshot,string loadouts)
    {
        var modules=new List<(JsonElement,Offer)>();
        var offers=new Dictionary<string,Offer>(StringComparer.Ordinal);
        var bySku=new Dictionary<string,List<(uint Id,LoadoutCosmetic Part)>>(StringComparer.Ordinal);
        void Index(uint id,LoadoutCosmetic part)
        {
            void Link(string sku)
            {
                if(!bySku.TryGetValue(sku,out var parts))bySku.Add(sku,parts=[]);
                if(!parts.Any(entry=>entry.Id==id))parts.Add((id,part));
            }
            if(snapshot.Cosmetics.TryGetValue(part.Name,out var matches))
                foreach(var sku in matches)Link(sku);
            // One kit SKU covers several slots while its store listing names a single part.
            if(part is {Kit:true,Sku:{} kit}&&snapshot.Included.Contains(kit))Link(kit);
        }
        var native=LoadoutCosmeticsOf(loadouts);
        foreach(var (id,part) in native)
            if(part.Category is ("paintjob" or "shipkit" or "decal")&&part.ModuleType>0)Index(id,part);
        if(snapshot.LocalParts&&native.Count>0)
            foreach(var part in NativeLocalCosmetics.Parts.Values)
                if(!native.ContainsKey(part.Id)&&!bySku.ContainsKey(part.Sku)&&NativeLocalCosmetics.Matches(snapshot,part))
                    bySku[part.Sku]=[(part.Id,new(part.Name,part.Sku,part.Category,part.Type))];
        // Personal carrier cosmetics use names in owner/livery. Reuse the vendor mapping
        // to join those names to Store2's real content SKUs without creating store products.
        foreach(var style in NativeCarrierVendor.Styles.Values)
            Index(style.Id,new(style.Name,null,style.Slot=="Layout"?"shipkit":"detailing",1));
        var ownedOnly=new Dictionary<string,(string Name,ulong[] Models)>(StringComparer.Ordinal);
        foreach(var (raw,attributes) in snapshot.Modules)
        {
            if(!attributes.Overlaps([179UL,180UL,203UL,298UL,300UL,301UL,554UL]))continue;
            using var document=JsonDocument.Parse(raw);
            var entry=document.RootElement;
            var product=snapshot.Products[entry.GetProperty("purchase_sku").GetString()!];
            var known=product.Included.Where(bySku.ContainsKey).ToArray();
            if(known.Length==0)continue;
            // Never sell a partial pack or turn a ship bundle into a cheap standalone item.
            // Its already-owned parts must still be selectable after redemption.
            if(!product.Available||known.Length!=product.Included.Length||NativeStore2Services.ShipLoadouts(product).Any()
                ||attributes.Contains(554)||entry.TryGetProperty("visible",out var visible)&&visible.ValueKind==JsonValueKind.False)
            {
                foreach(var sku in known)
                    ownedOnly.TryAdd(sku,(bySku[sku][0].Part.Name,attributes.Where(a=>a is not (554 or 179 or 180 or 203)).ToArray()));
                continue;
            }
            var order=new Offer(product.Sku,product.Price,known,[]);
            if(known.Length<=MaximumSkus&&known.Sum(s=>bySku[s].Count)<=MaximumItems)
            {
                offers.Add(order.Sku,order);
                Append(order,product.Name,attributes,true);
            }
        }
        var covered=offers.Values.SelectMany(offer=>offer.Items).ToHashSet(StringComparer.Ordinal);
        foreach(var (sku,info) in ownedOnly)
            if(!covered.Contains(sku)&&!offers.ContainsKey(sku))
                Append(new Offer(sku,0,[sku],[]),info.Name,info.Models,false);
        return new(modules,offers,[]);

        void Append(Offer order,string label,IEnumerable<ulong> attributes,bool available)
        {
            var parts=order.Items.SelectMany(sku=>bySku[sku].Select(item=>(sku,item.Id,item.Part))).ToArray();
            var tags=attributes.ToHashSet();
            foreach(var (_,_,part) in parts)
            {
                if(NativeCarrierVendor.Styles.TryGetValue(part.Name,out var style))
                {
                    // ATC and drive colours in Store2 lack a ship_model attribute.
                    tags.Add(297);
                    tags.Add(style.Section);
                }
                else tags.Add(part.Category switch{"decal"=>179UL,"paintjob"=>180UL,_=>203UL});
            }
            JsonArray Tags()=>new(tags.Select(value=>(JsonNode)JsonValue.Create(value)!).ToArray());
            var items=new JsonArray();
            foreach(var (sku,id,part) in parts)
                items.Add(new JsonObject
                {
                    ["sku"]=sku,["attribute_list"]=Tags(),["title"]=label,["description"]="",
                    ["server_id"]=id,["item_name"]=part.Name,["module_type_id"]=part.ModuleType,["module_type_category"]=part.Category
                });
            var module=new JsonObject
            {
                ["name"]=label,["shop_name"]="TBC",["purchase_sku"]=order.Sku,["current_price"]=order.Price,
                ["original_price"]=order.Price,["available"]=available,["owned"]=false,["itemslist"]=items,
                ["attribute_list"]=Tags(),["position"]=0,["requires_odyssey"]=false
            };
            using var document=JsonDocument.Parse(module.ToJsonString());
            modules.Add((document.RootElement.Clone(),order));
        }
    }
}
