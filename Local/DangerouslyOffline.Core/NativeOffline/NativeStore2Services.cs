using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The 4.5 ("Law and Disorder") ARX store of client 337337 (docs/v2/STORE2.md, V2-SERVER-ADAPTATION.md S13): store/content, featured, new_products,
/// basket, basket/add, basket/remove, basket/purchase, instant_purchase and the store images (media/image_dxt_convert).
/// <para>Gate: only a commander whose save is build 337337 or later (<see cref="NativeCrimeModels.Of"/>). For a legacy (334925) commander every route
/// here returns null, so the legacy dispatch answers exactly as before.</para>
/// <para>Shapes. CAPTURE (full-20261209-201817, owner's Mac, 2026-12-09): the read routes, GET basket, POST basket/add?sku&amp;cost (no body),
/// POST instant_purchase with the JSON body {sku, price, item_skus} and its reply {balance{total_balance}, purchases{sku:1}, basket{...}},
/// image_dxt_convert?url&amp;size&amp;raw=1 (image/dds, or 204 with no body for an image the server has none of).
/// REVERSE-DERIVED (exe 337337, Ghidra project proj337): basket/remove is a POST with &amp;sku= (and &amp;category=&amp;cost= when known)
/// (request builder 0x1434C6880); basket/purchase is a POST whose body is {"skus":[{"sku","price"}],"item_skus":[...]} (0x1434C6410);
/// the purchase result handler 0x1446737D0 maps 409 to PricesChanged, 412 to AlreadyOwned, 418 to BasketChanged and 422 to NoLongerAvailable,
/// and hands the reply body to the reply reader on those four statuses only; every other failure shows the Generic message. The basket
/// add/remove handler 0x144672B80 reads the reply body for every status 1..499 (a "basket" member or the root as the basket document)
/// and re-queues the request on 0 or 5xx.</para>
/// <para>Purchases spend <see cref="NativeArxLedger.TotalBalance"/> and record every granted sku in <see cref="NativeArxLedger.Owned"/>, the
/// entitlement source GET /2.0/elite/user lists (NativeCosmetics); the 4.5 store listing carries no owned flag, so the client reads ownership
/// from that sku list. The product SKU is permanent even for a ship. Its loadout is a separate delivery ticket in
/// <see cref="NativeArxLedger.Bundles"/>. Redeeming or selling the hull never removes ownership of the store offer.</para>
/// </summary>
internal sealed class NativeStore2Services(string workspace,Func<NativeStore2Pack.Snapshot,HashSet<string>>? missingItems=null,TimeProvider? promotionClock=null,bool localParts=false)
{
    internal const string Root="/2.0/elite/store/",Content=Root+"content",Featured=Root+"featured",NewProducts=Root+"new_products",Basket=Root+"basket",
        BasketAdd=Basket+"/add",BasketRemove=Basket+"/remove",BasketPurchase=Basket+"/purchase",InstantPurchase=Root+"instant_purchase",
        Media="/2.0/elite/media/image_dxt_convert";
    /// <summary>REVERSE-DERIVED purchase refusal statuses (handler 0x1446737D0).</summary>
    internal const int PricesChanged=409,AlreadyOwned=412,BasketChanged=418,NoLongerAvailable=422;
    /// <summary>A refusal the client shows as $GameStore2_PurchaseFailed_Generic; (any status outside the four above). The exe has no
    /// "not enough ARX" branch: the store checks the balance it shows before it sends a purchase.</summary>
    internal const int Generic=400;
    /// <summary>POLICY: a purchase request repeated byte for byte within this many seconds, while the ARX ledger and the basket are still exactly as
    /// that purchase left them (<see cref="Fingerprint"/>), is the client's retry and gets the stored reply again (the requests carry no replay key
    /// the server sees; fdev-request-id is a header). Anything that changed the ledger since (another purchase, a basket/add, a redeem, a grant)
    /// makes the same bytes a new purchase.</summary>
    internal const long ReplaySeconds=120;
    private const int MaximumLines=64,MaximumItems=1024;
    private const string EmptyFeatured="{\"featured\":[],\"carousel\":[]}";
    private readonly NativeStore2Pack pack=new(workspace,missingItems,localParts);
    private readonly NativeStore2Feature monthly=new();
    internal NativeStore2Pack.Snapshot LiverySource()
    {
        var catalog=pack.Current();
        return promotionClock is null?catalog:monthly.For(catalog,promotionClock.GetUtcNow());
    }
    /// <summary>Every staged 4.5 content sku that grants the cosmetic item <paramref name="name"/> (case-insensitive), or none: the 4.5 side of the
    /// cosmetic lookups of a 337337 commander (NativeStoreServices.FindCosmetic45, NativeCosmetics.OwnsModule).</summary>
    internal IReadOnlyList<string> CosmeticSkus(string name)=>pack.Current().Cosmetics.TryGetValue(name,out var skus)?skus:[];
    /// <summary>True when a staged 4.5 store module includes <paramref name="sku"/> (ship-bundle loadouts excluded).</summary>
    internal bool Sells(string sku)=>pack.Current().Included.Contains(sku);

    // Update 2 temporarily withdraws Dodec rights from the in-game shop. Store orders grant
    // entitlement strings, whereas only the architect can issue a usable deployment token.
    // Keep historical ownership and constructioneffort/purchase independent of this filter.
    internal static bool Withdrawn(string sku)=>NativeInteriorSales.Withdrawn(sku)
        ||sku is "FORC_FDEV_V_DODEC_BUILD_BUNDLE_1000" or "FORC_FDEV_V_DODEC_BUILD_1000";

    /// <param name="bundle">The loadout of a ship bundle sku, resolved exactly as the shipyard redeem resolves it (ShipyardCatalogue.For: for a
    /// 337337 commander the 4.5 loadouts first, then the 334925 library, per sku), so the order check and the redeem judge the same loadout.</param>
    /// <param name="entitlements">The commander's entitlement set (NativeCosmetics.Set): the AlreadyOwned check.</param>
    /// <param name="deliverable">Null when every resolved ship loadout of one order can be delivered together (with the bundles already pending),
    /// else the reason.</param>
    /// <param name="nowMilliseconds">Unix milliseconds (basket time stamps, replay window).</param>
    internal NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<string,NativeStoreBundles.Loadout?> bundle,Func<AccountState,HashSet<string>> entitlements,Func<IReadOnlyList<NativeStoreBundles.Loadout>,string?>? deliverable,Func<long> nowMilliseconds)
    {
        if(!path.StartsWith(Root,StringComparison.Ordinal)&&path!=Media)return null;
        if(NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2)return null; // legacy: the dispatch below answers as before
        NativeProfileData.OwnCommander(account,query);
        var snapshot=LiverySource();
        switch(path)
        {
            case Content:
            {
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                if(!query.TryGetValue("filter",out var text))
                    return new(200,VisibleProducts(account,"["+string.Join(",",snapshot.Modules.Select(module=>module.Raw))+"]",snapshot));
                if(!uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var filter))throw new NativeDataException(400,"Invalid native store filter.");
                // A captured page verbatim; any other filter by attribute membership (the rule holds for all 17 captured pages: each lists exactly the
                // modules whose attribute_list carries the filter id, in catalogue order). The module texts keep the official escaping.
                var listing=snapshot.Content.TryGetValue(filter,out var page)?page
                    :"["+string.Join(",",snapshot.Modules.Where(module=>module.Attributes.Contains(filter)).Select(module=>module.Raw))+"]";
                return new(200,VisibleProducts(account,listing,snapshot));
            }
            case Featured:
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                if(snapshot.Promotion is {} promotion)
                {
                    var owned=new HashSet<string>(entitlements(account),StringComparer.Ordinal);
                    owned.UnionWith(account.NativeArx.Owned);
                    return new(200,promotion.Page(snapshot,owned));
                }
                return new(200,VisibleProducts(account,snapshot.Featured??EmptyFeatured,snapshot));
            case NewProducts:
            {
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                var (skus,newest)=snapshot.NewProducts??([],0);
                // CAPTURE: basket_count followed the basket (0, then 1 after basket/add).
                var purchased=account.NativeArx.Owned.ToHashSet(StringComparer.Ordinal);
                bool Visible(string sku)=>!snapshot.Hidden(sku);
                return new(200,new JsonObject{["skus"]=new JsonArray(skus.Where(sku=>!purchased.Contains(sku)&&Visible(sku)).Select(sku=>(JsonNode)JsonValue.Create(sku)).ToArray()),["newest_item_time"]=newest,
                    ["basket_count"]=account.NativeStore2?.Basket.Count(line=>Visible(line.Sku))??0}.ToJsonString());
            }
            case Basket:
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                return Json(BasketDocument(account.NativeStore2,snapshot,nowMilliseconds()));
            case BasketAdd: return Add(account,method,query,snapshot,entitlements,nowMilliseconds());
            case BasketRemove:
            {
                NativeProfileData.Verb(method,"POST");
                var sku=Sku(NativeProfileData.Field(query,"sku"));
                if(account.NativeStore2 is {} ledger&&ledger.Basket.FindIndex(entry=>entry.Sku==sku) is >=0 and var index)ledger.Basket.RemoveAt(index);
                return Json(BasketDocument(account.NativeStore2,snapshot,nowMilliseconds()));
            }
            case BasketPurchase:
            case InstantPurchase:
                NativeProfileData.Verb(method,"POST");
                return Purchase(account,path,body,snapshot,bundle,entitlements,deliverable,nowMilliseconds());
            case Media:
            {
                NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);
                if(query.TryGetValue("raw",out var raw)&&raw!="1")throw new NativeDataException(400,"Invalid native media selection.");
                var url=NativeProfileData.Field(query,"url");var size=NativeProfileData.Field(query,"size");
                if(url.Length is 0 or >512||!url.StartsWith("https://",StringComparison.Ordinal)||url.Any(ch=>ch is <'!' or >'~')
                    ||size.Length is 0 or >32||!size.All(ch=>char.IsAsciiLetterLower(ch)||ch=='_'))
                    throw new NativeDataException(400,"Invalid native media request.");
                // CAPTURE: 9 of 111 official answers were 204 with no body (no image of that size); an image this server has not staged answers the same.
                return pack.Image(snapshot,size+" "+url) is {} image?NativeDataReply.Bytes(image,"image/dds"):new(204,"");
            }
            default:
                OfflineDiagnostics.Current?.Write("info","business.store","store2.unserved","A 4.5 store route this server does not serve was answered 404.",
                    new Dictionary<string,string?>{["route"]=path.Length<=96?path:path[..96],["method"]=method.Length<=8?method:method[..8]});
                throw new NativeDataException(404,"No such store route on this server.");
        }
    }

    // Never mutate the shared pack. Keep the original escaping and ordering of all retained modules.
    private static string VisibleProducts(AccountState account,string page,NativeStore2Pack.Snapshot snapshot)
    {
        var owned=account.NativeArx.Owned;
        var hidden=owned.ToHashSet(StringComparer.Ordinal);
        using var document=JsonDocument.Parse(page);
        bool Show(JsonElement module)
        {
            var sku=module.GetProperty("purchase_sku").GetString()!;
            return !hidden.Contains(sku)&&!snapshot.Hidden(sku);
        }
        string Visible(JsonElement items)=>"["+string.Join(",",items.EnumerateArray().Where(Show).Select(m=>m.GetRawText()))+"]";
        var root=document.RootElement;
        if(root.ValueKind==JsonValueKind.Array)return root.EnumerateArray().All(Show)?page:Visible(root);
        if(root.EnumerateObject().All(section=>section.Value.EnumerateArray().All(Show)))return page;
        return "{"+string.Join(",",root.EnumerateObject().Select(section=>JsonSerializer.Serialize(section.Name)+":"+Visible(section.Value)))+"}";
    }

    // Older 4.5 checkouts kept only the queued ship, granted cosmetics and last receipt.
    // Recover exact products at login, before either redeem or another purchase can erase the evidence.
    internal void RestoreShipPurchases(AccountState account)
    {
        var arx=account.NativeArx;
        var receipt=account.NativeStore2?.LastPurchase;
        if(NativeCrimeModels.Of(account)!=NativeCrimeModel.Crime2||arx.Bundles.Count==0&&receipt is null)return;
        var snapshot=pack.Current();
        var purchased=new HashSet<string>(StringComparer.Ordinal);
        if(receipt is not null)
        {
            try
            {
                using var doc=JsonDocument.Parse(receipt.Reply);
                if(doc.RootElement.ValueKind==JsonValueKind.Object&&doc.RootElement.TryGetProperty("purchases",out var items)&&items.ValueKind==JsonValueKind.Object)
                    foreach(var item in items.EnumerateObject())
                        if(item.Value.ValueKind==JsonValueKind.Number&&item.Value.TryGetInt32(out var count)&&count==1
                           &&snapshot.Products.TryGetValue(item.Name,out var product)&&ShipLoadouts(product).Any())
                            purchased.Add(product.Sku);
            }
            catch(JsonException){Log("store2.receipt.invalid","Skipped a malformed historical purchase receipt.");}
        }
        if(arx.Bundles.Count>0)
        {
            var pending=arx.Bundles.ToHashSet(StringComparer.Ordinal);
            var matches=snapshot.Products.Values.SelectMany(p=>ShipLoadouts(p).Where(pending.Contains)
                .Select(loadout=>(loadout,p.Sku))).GroupBy(pair=>pair.loadout,StringComparer.Ordinal);
            foreach(var group in matches)
                if(group.Count()==1)purchased.Add(group.Single().Sku);
        }
        var added=false;
        foreach(var sku in purchased.Order(StringComparer.Ordinal))
            if(!arx.Owned.Contains(sku,StringComparer.Ordinal)&&arx.Owned.Count<NativeArxLedger.MaximumOwned)
            {arx.Owned.Add(sku);added=true;}
        if(added)arx.Revision++;
        account.NativeStore2?.Basket.RemoveAll(line=>purchased.Contains(line.Sku));
    }

    /// <summary>POST basket/add?sku&amp;cost (CAPTURE; no body). The reply is the basket document. A refusal (unknown or unavailable product, already
    /// owned, full basket) is 400 with the basket document as its body (REVERSE-DERIVED: the client reads it and shows Basket_Add_Failed).</summary>
    private static NativeDataReply Add(AccountState account,string method,IReadOnlyDictionary<string,string> query,NativeStore2Pack.Snapshot snapshot,
        Func<AccountState,HashSet<string>> entitlements,long now)
    {
        NativeProfileData.Verb(method,"POST");
        var sku=Sku(NativeProfileData.Field(query,"sku"));
        if(query.TryGetValue("cost",out var cost)&&!int.TryParse(cost,NumberStyles.None,CultureInfo.InvariantCulture,out _))throw new NativeDataException(400,"Invalid native store cost.");
        var ledger=account.NativeStore2;
        string? problem=!snapshot.Products.TryGetValue(sku,out var product)||!product.Available?"unknown"
            :account.NativeArx.Owned.Contains(sku,StringComparer.Ordinal)||Owns(product,entitlements(account))?"owned"
            :ledger?.Basket.Any(entry=>entry.Sku==sku)==true?null
            :ledger?.Basket.Count>=NativeStore2Ledger.MaximumBasket?"full":null;
        if(problem is not null)
        {
            Log("store2.basket.refused","A basket/add was refused.",("sku",sku),("reason",problem));
            return Json(BasketDocument(ledger,snapshot,now),Generic);
        }
        ledger=account.NativeStore2??=new();
        // POLICY (no evidence of the official rule): starting_price is the product's price when it entered the basket, not the client's cost.
        if(!ledger.Basket.Any(entry=>entry.Sku==sku))ledger.Basket.Add(new(){Sku=sku,StartingPrice=product!.Price});
        return Json(BasketDocument(ledger,snapshot,now));
    }

    /// <summary>
    /// POST instant_purchase {sku, price, item_skus} (CAPTURE) and basket/purchase {skus:[{sku, price}], item_skus} (REVERSE-DERIVED). Every line
    /// must name an available product at its current price; the basket purchase must name exactly the server basket; nothing may already be owned;
    /// item_skus must belong to the bought products; ship loadouts must resolve and be deliverable; the ARX balance must cover the total.
    /// Everything is checked before the ledger changes. The reply is {balance{total_balance}, purchases{sku:1 for every line and item sku},
    /// basket{...}} (CAPTURE; purchases of a paid or multi-line order and item skus that differ from the line skus are INFERENCE).
    /// </summary>
    private static NativeDataReply Purchase(AccountState account,string path,byte[] body,NativeStore2Pack.Snapshot snapshot,Func<string,NativeStoreBundles.Loadout?> bundle,
        Func<AccountState,HashSet<string>> entitlements,Func<IReadOnlyList<NativeStoreBundles.Loadout>,string?>? deliverable,long now)
    {
        var key=Convert.ToHexStringLower(SHA256.HashData([..Encoding.UTF8.GetBytes(path+"\n"),..body]));
        if(account.NativeStore2?.LastPurchase is {} last&&last.Key==key&&now/1000-last.At is >=0 and <=ReplaySeconds&&last.State==Fingerprint(account))
        {
            Log("store2.purchase.replayed","A repeated purchase request got the stored reply; nothing was charged again.",("route",path));
            return new(200,last.Reply);
        }
        var (lines,itemSkus)=ParseOrder(path,body);
        var ledger=account.NativeStore2;var arx=account.NativeArx;
        NativeDataReply Refuse(int status,string code,string reason)
        {
            Log(code,"A 4.5 store purchase was refused.",("route",path),("reason",reason),("status",status.ToString(CultureInfo.InvariantCulture)));
            return Json(new JsonObject{["balance"]=new JsonObject{["total_balance"]=arx.TotalBalance},["purchases"]=new JsonObject(),["basket"]=BasketDocument(ledger,snapshot,now)},status);
        }
        if(path==BasketPurchase)
        {
            var basket=(ledger?.Basket??[]).Select(entry=>entry.Sku).ToHashSet(StringComparer.Ordinal);
            if(lines.Count==0||!basket.SetEquals(lines.Select(line=>line.Sku)))return Refuse(BasketChanged,"store2.purchase.refused","basket");
        }
        var products=new List<NativeStore2Pack.Product>();
        foreach(var (sku,price) in lines)
        {
            if(!snapshot.Products.TryGetValue(sku,out var product)||!product.Available)return Refuse(NoLongerAvailable,"store2.purchase.refused","unavailable");
            if(product.Price!=price)return Refuse(PricesChanged,"store2.purchase.refused","price");
            products.Add(product);
        }
        var owned=entitlements(account);
        if(products.Any(product=>arx.Owned.Contains(product.Sku,StringComparer.Ordinal)||Owns(product,owned)))return Refuse(AlreadyOwned,"store2.purchase.refused","owned");
        var granted=products.SelectMany(product=>product.Included.Prepend(product.Sku)).ToHashSet(StringComparer.Ordinal);
        if(itemSkus.Any(item=>!granted.Contains(item)))throw Refusal(path,"items","An item sku is not part of the ordered products.");
        var total=products.Sum(product=>(long)product.Price);
        var loadouts=products.SelectMany(ShipLoadouts).ToList();
        var resolved=loadouts.Select(sku=>bundle(sku)??throw Refusal(path,"loadout","The ship of this store bundle is not defined locally.")).ToList();
        // The whole order at once: two ships into a fleet with one free slot must fail here, not at the second redeem.
        if(resolved.Count>0&&deliverable?.Invoke(resolved) is {} reason)throw Refusal(path,"loadout","The ship of this store bundle cannot be delivered locally: "+reason);
        if(total>arx.TotalBalance)throw Refusal(path,"arx","Insufficient ARX balance.");
        var additions=new List<string>();var known=new HashSet<string>(arx.Owned,StringComparer.Ordinal);
        foreach(var product in products)
        {
            var ship=ShipLoadouts(product).ToHashSet(StringComparer.Ordinal);
            foreach(var sku in product.Included.Where(sku=>!ship.Contains(sku)).Prepend(product.Sku))
                if(known.Add(sku))additions.Add(sku);
        }
        if(arx.Owned.Count+additions.Count>NativeArxLedger.MaximumOwned||arx.Bundles.Count+loadouts.Count>NativeArxLedger.MaximumBundles)
            throw Refusal(path,"ledger","The private store ledger is full.");
        // ---- every check passed: charge, grant, empty the bought lines from the basket, keep the receipt for a retry ----
        arx.TotalBalance-=checked((int)total);arx.Owned.AddRange(additions);arx.Bundles.AddRange(loadouts);
        if(additions.Count>0)arx.Revision++;
        ledger=account.NativeStore2??=new();
        var bought=lines.Select(line=>line.Sku).ToHashSet(StringComparer.Ordinal);
        ledger.Basket.RemoveAll(entry=>bought.Contains(entry.Sku));
        var purchases=new JsonObject();
        foreach(var sku in lines.Select(line=>line.Sku).Concat(itemSkus))purchases[sku]=1;
        var reply=new JsonObject{["balance"]=new JsonObject{["total_balance"]=arx.TotalBalance},["purchases"]=purchases,["basket"]=BasketDocument(ledger,snapshot,now)}.ToJsonString();
        ledger.LastPurchase=reply.Length<=NativeStore2Ledger.MaximumReceipt?new(){Key=key,Reply=reply,At=now/1000,State=Fingerprint(account)}:null;
        Log("store2.purchase","A 4.5 store purchase was charged.",("route",path),("lines",lines.Count.ToString(CultureInfo.InvariantCulture)),
            ("arx",total.ToString(CultureInfo.InvariantCulture)),("ships",loadouts.Count.ToString(CultureInfo.InvariantCulture)));
        return new(200,reply);
    }

    /// <summary>
    /// The ledger state a purchase leaves behind (sha256 of the ARX balance, owned and bundle counts, entitlement revision and the basket skus):
    /// a retry finds it unchanged, while a second real purchase of a consumable ship bundle always follows a change (the first one's charge;
    /// for a basket purchase, the basket/add that refilled the basket). Revision alone is not enough: buying a second Copperhead grants nothing new.
    /// </summary>
    internal static string Fingerprint(AccountState account)
    {
        var arx=account.NativeArx;
        var text=string.Join("\n",arx.TotalBalance.ToString(CultureInfo.InvariantCulture),arx.Owned.Count.ToString(CultureInfo.InvariantCulture),
            arx.Bundles.Count.ToString(CultureInfo.InvariantCulture),arx.Revision.ToString(CultureInfo.InvariantCulture),
            string.Join(",",(account.NativeStore2?.Basket??[]).Select(entry=>entry.Sku)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>The order lines and item skus of a purchase body (bounded; a malformed body is 400).</summary>
    private static (List<(string Sku,int Price)> Lines,List<string> Items) ParseOrder(string path,byte[] body)
    {
        try
        {
            using var document=JsonDocument.Parse(body,new JsonDocumentOptions{MaxDepth=8});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)throw new NativeDataException(400,"Invalid native store order.");
            var lines=new List<(string,int)>();
            if(path==InstantPurchase)lines.Add(Line(root));
            else
            {
                if(!root.TryGetProperty("skus",out var skus)||skus.ValueKind!=JsonValueKind.Array||skus.GetArrayLength()>MaximumLines)throw new NativeDataException(400,"Invalid native store order.");
                foreach(var line in skus.EnumerateArray())lines.Add(Line(line));
            }
            if(lines.Select(line=>line.Item1).Distinct(StringComparer.Ordinal).Count()!=lines.Count)throw new NativeDataException(400,"Invalid native store order.");
            var items=new List<string>();
            if(root.TryGetProperty("item_skus",out var list))
            {
                if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>MaximumItems)throw new NativeDataException(400,"Invalid native store order.");
                foreach(var item in list.EnumerateArray())
                {
                    if(item.ValueKind!=JsonValueKind.String)throw new NativeDataException(400,"Invalid native store order.");
                    var sku=Sku(item.GetString()!);
                    if(!items.Contains(sku,StringComparer.Ordinal))items.Add(sku);
                }
            }
            return (lines,items);
        }
        catch(JsonException){throw new NativeDataException(400,"Invalid native store order.");}
        static (string,int) Line(JsonElement line)
        {
            if(line.ValueKind!=JsonValueKind.Object||!line.TryGetProperty("sku",out var sku)||sku.ValueKind!=JsonValueKind.String
                ||!line.TryGetProperty("price",out var price)||!price.TryGetInt32(out var cost)||cost is <0 or >NativeStoreServices.MaximumPrice)
                throw new NativeDataException(400,"Invalid native store order.");
            return (Sku(sku.GetString()!),cost);
        }
    }

    /// <summary>The basket document (CAPTURE: {skus:[{sku, starting_price, current_price}], unavailable:[], time_stamp_seconds, time_stamp_milliseconds};
    /// the unavailable entry {sku, loc_name, product_image} is REVERSE-DERIVED from the basket reader 0x144763BE0).</summary>
    internal static JsonObject BasketDocument(NativeStore2Ledger? ledger,NativeStore2Pack.Snapshot snapshot,long now)
    {
        var skus=new JsonArray();var unavailable=new JsonArray();
        foreach(var entry in ledger?.Basket??[])
            if(snapshot.Products.TryGetValue(entry.Sku,out var product)&&product.Available)
                skus.Add(new JsonObject{["sku"]=entry.Sku,["starting_price"]=entry.StartingPrice,["current_price"]=product.Price});
            else unavailable.Add(new JsonObject{["sku"]=entry.Sku,["loc_name"]=product?.Name??"",["product_image"]=product?.Image??""});
        return new JsonObject{["skus"]=skus,["unavailable"]=unavailable,["time_stamp_seconds"]=now/1000,["time_stamp_milliseconds"]=now%1000};
    }

    /// <summary>The ship loadout skus of a product: included *_LOADOUT_* skus that are not a launch-bay unlock (the Nomad's loadout is an owned
    /// unlock, LAUNCHBAY.md). The 4.5 listing has no module_type_category, so the sku family names the loadout.</summary>
    internal static IEnumerable<string> ShipLoadouts(NativeStore2Pack.Product product)=>
        product.Included.Where(sku=>sku.Contains("_LOADOUT_",StringComparison.Ordinal)&&NativeLaunchbay.StoreLoadout(sku) is null);
    /// <summary>Ship ownership requires the product SKU. Owning the same hull or its cosmetics is insufficient.</summary>
    internal static bool Owns(NativeStore2Pack.Product product,HashSet<string> owned)=>owned.Contains(product.Sku)
        ||product.Included.Length>0&&!ShipLoadouts(product).Any()&&product.Included.All(owned.Contains);

    private static NativeDataReply Json(JsonObject value,int status=200)=>new(status,value.ToJsonString());
    private static string Sku(string value)=>NativeStoreServices.ValidSku(value)?value:throw new NativeDataException(400,"Invalid native store item.");
    private static NativeDataException Refusal(string path,string reason,string message)
    {
        Log("store2.purchase.refused","A 4.5 store purchase was refused.",("route",path),("reason",reason),("status",Generic.ToString(CultureInfo.InvariantCulture)));
        return new NativeDataException(Generic,message);
    }
    private static void Log(string code,string message,params (string Key,string Value)[] fields)
        =>OfflineDiagnostics.Current?.Write("info","business.store",code,message,fields.ToDictionary(field=>field.Key,field=>(string?)(field.Value.Length<=128?field.Value:field.Value[..128])));
}

/// <summary>The 4.5 store basket and the last purchase receipt of one commander (<see cref="AccountState.NativeStore2"/>).</summary>
public sealed class NativeStore2Ledger
{
    public const int MaximumBasket=64,MaximumReceipt=256*1024;
    public List<NativeStore2BasketEntry> Basket { get; set; } = [];
    /// <summary>The reply of the last successful purchase and its request key (sha256 of route and body), replayed for a retry (NativeStore2Services.ReplaySeconds).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeStore2Receipt? LastPurchase { get; set; }
    internal static bool Valid(NativeStore2Ledger? ledger)=>ledger is null||ledger.Basket is {} basket&&basket.Count<=MaximumBasket
        &&basket.All(entry=>entry is {Sku:{} sku,StartingPrice:>=0 and <=NativeStoreServices.MaximumPrice}&&NativeStoreServices.ValidSku(sku))
        &&basket.Select(entry=>entry.Sku).Distinct(StringComparer.Ordinal).Count()==basket.Count
        &&(ledger.LastPurchase is null||ledger.LastPurchase is {Key:{Length:64} key,Reply:{} reply,At:>=0}&&key.All(c=>char.IsAsciiDigit(c)||c is >='a' and <='f')&&reply.Length<=MaximumReceipt
            &&(ledger.LastPurchase.State is null||ledger.LastPurchase.State is {Length:64} state&&state.All(c=>char.IsAsciiDigit(c)||c is >='a' and <='f')));
}
public sealed class NativeStore2BasketEntry
{
    public string Sku { get; set; } = "";
    /// <summary>The product's ARX price when it entered the basket (served as starting_price).</summary>
    public int StartingPrice { get; set; }
}
public sealed class NativeStore2Receipt
{
    public string Key { get; set; } = "";
    public string Reply { get; set; } = "";
    /// <summary>Unix seconds of the purchase.</summary>
    public long At { get; set; }
    /// <summary>NativeStore2Services.Fingerprint of the ledger right after the purchase: a retry is replayed only while it is unchanged. Null on a
    /// receipt written before the field existed (never replayed).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? State { get; set; }
}
