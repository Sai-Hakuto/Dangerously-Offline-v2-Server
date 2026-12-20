using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// ARX store front of the private offline world (TEST-CHEATS.md, "ARX store"). Player decision: the whole captured store is shown as
/// NOT owned and the commander buys with a private ARX balance (granted by native/grant-arx).
/// <list type="bullet">
/// <item>GET shipyard/livery/featured serves the staged official featured document of the requested storeType verbatim: storeType=2
/// (the ship store, captured full-20261029-213852 18:49:10) reads <see cref="NativeStoreBundles.FeaturedBundles"/>, every other
/// storeType (0 = the livery store) reads the reference operation Featured. Only when a module's <c>owned</c> flag differs from the
/// commander's ownership is the document rewritten with that flag changed. Without a staged document the answer is the captured shape
/// with empty sections.</item>
/// <item>GET commander/dlc lists the staged store catalogue (reference key <see cref="Catalogue"/>: the union of every captured
/// commander/dlc slice, owned=false) with <c>owned</c> set from the commander's ownership, honouring ownedonly and
/// filters[attribute_code].</item>
/// <item>PUT shipyard/livery/order charges the module's current_price in ARX, marks the sku and its items owned and answers the
/// captured {balance{total_balance,debit,credit}, purchases{sku:1}} shape. A ship bundle (an itemslist entry of category "loadout")
/// also records one undelivered ship per loadout item (<see cref="NativeArxLedger.Bundles"/>; shipyard/ships/list &lt;bundles&gt; and
/// shipyard/bundles/redeem deliver it, NativeStoreBundles). A launch-bay store loadout item (the Nomad) is not a ship: owning its sku
/// unlocks the vehicle for shipyard/vehiclebay/specialise (LAUNCHBAY.md "Nomad").</item>
/// </list>
/// Ownership = the commander's entitlement set (<see cref="NativeCosmetics"/>: the ledger <see cref="NativeArxLedger.Owned"/>, default
/// items, derived packs; the imported owned cosmetics of a profile import (NativeProfileLedger.Cosmetics) only with
/// EDO_STORE_IMPORTED_COSMETICS=1, off by default), the same set GET /2.0/elite/user and the session vector report. A module is owned when
/// its purchase_sku is owned, or when it lists items and every item sku is owned (a single-item module shares its sku with its item).
/// Legacy ship bundles remain repeatable on 4.4. In 4.5 a paid store product is bought once per account.
/// </summary>
internal static partial class NativeStoreServices
{
    internal const string Categories="/2.0/elite/shipyard/livery/categories",Featured="/2.0/elite/shipyard/livery/featured",
        Order="/2.0/elite/shipyard/livery/order",Dlc="/2.0/elite/commander/dlc";
    /// <summary>Reference-library key of the staged commander/dlc store catalogue. Not a client route: the generic reference branch never serves it.</summary>
    internal const string Catalogue="/edo/store/dlc-catalogue";
    internal const string CatalogueFormat="edo-store-catalogue/1";
    /// <summary>Launch variable: "1" also counts the imported owned cosmetics as owned (the previous behaviour). Absent: off.</summary>
    internal const string ImportedCosmeticsVariable="EDO_STORE_IMPORTED_COSMETICS";
    internal const int MaximumPrice=10_000_000;
    /// <summary>Empty-page sections: the ship store (storeType=2: "loadout big left/right" carry no modules) and the livery store
    /// (storeType=0, captured full-20261029-213852 18:42:46: featured, carousel, big left, big right, sidebar).</summary>
    private static readonly string[] BundleSections=["loadout big left","loadout big right","loadout carousel","loadout featured","loadout sidebar"],
        LiverySections=["featured","carousel","big left","big right","sidebar"];
    private const int MaximumSkus=64,MaximumSkuLength=128,MaximumModules=8192,MaximumItems=256;
    private static readonly ConditionalWeakTable<string,object> Parsed=new();

    internal static bool ImportedCosmeticsFromEnvironment()=>Environment.GetEnvironmentVariable(ImportedCosmeticsVariable)=="1";

    /// <summary>
    /// GET 2.0/elite/ingamestore?cmdrId&amp;language&amp;platform&amp;type: the client asks the server for a link to one of Frontier's web pages.
    /// <para>RE (client 334925): the serializer 342CAC0 appends &amp;platform= ("steam", else "forc") and &amp;type= one of None, GeneralStore, BuyArx,
    /// IssueTracker, CustomerSupport, CommanderRename; its callers are the web-store dialog 1F84110 (on success it opens the result through
    /// "OpenWebStore", else it shows $DIALOG_FAILED_OPEN_STORE;), the ARX panel 254DB10 and 1D84F40. All three requests are the same base request
    /// class (14099F4F0, vtable 14511F9D0) as the vendors/* routes, whose 501 the client retried and whose 4xx it did not (LIVE v24).</para>
    /// <para>EVIDENCE (official 4.5 capture full-20261209-201817 18:29:15, client 337337, the ARX panel's "buy ARX"): GET ingamestore?cmdrId&amp;
    /// language=en&amp;platform=steam&amp;type=BuyArx answered 200 <c>{"url":"https://auth.frontierstore.net/exchange/storetoken?redirect_url=...&amp;token=..."}</c>,
    /// a one-time token link into Frontier's web store. No other type and no 334925 exchange was captured. POLICY (both builds, unchanged): 404
    /// with the standard error body and a store.ingamestore.unserved log (type and platform only), never the retried 501: the offline server has
    /// no web store, ARX purchase, support or rename page to link to, and a link to Frontier's store is never handed out. What the 4.5 GameStore2
    /// screen shows on that 404 was not observed (the failed-store dialog above is 334925 RE). LIVE (TEST 2026-11-13): the 501 was requested
    /// three times within six seconds.</para>
    /// </summary>
    internal const string InGameStore="/2.0/elite/ingamestore";
    internal static NativeDataReply? HandleInGameStore(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path!=InGameStore)return null;
        NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        static string Bounded(IReadOnlyDictionary<string,string> query,string key)
            =>query.TryGetValue(key,out var value)?new string(value.Take(32).Select(ch=>char.IsAsciiLetterOrDigit(ch)?ch:'?').ToArray()):"";
        OfflineDiagnostics.Current?.Write("info","business.store","store.ingamestore.unserved",
            "The client asked for a Frontier web page link; none exists offline, answered 404 (the client does not retry a 4xx).",
            new Dictionary<string,string?>{["type"]=Bounded(query,"type"),["platform"]=Bounded(query,"platform")});
        throw new NativeDataException(404,"No web store link is available on the offline server.");
    }

    /// <param name="deliverable">Ship bundles: null when the loadout can be delivered as a ship (a known slot table), else the reason; an
    /// order of a bundle with an undeliverable loadout is refused (409) before the ledger changes. Null: every resolved loadout is deliverable.</param>
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<string,NativeDataReply?>? reference=null,bool importedCosmetics=false,Func<NativeStoreBundles.Loadout,string?>? deliverable=null)
        =>path is not(Categories or Featured or Order or Dlc)?null:Handle(account,method,path,query,body,new NativeCosmetics(reference??(_=>null),null,importedCosmetics),deliverable);
    /// <param name="cosmetics">The commander's one entitlement source: every owned flag and the order's "already owned" price read it.</param>
    /// <param name="stations">The architect's colony ports for the station liveries of commander/dlc (<see cref="StationLiveries"/>); null: none listed.</param>
    /// <param name="definitions">The reader of the shipyard/livery/categories document whose ship_model and extra_type classes commander/dlc filters by:
    /// the commander's build library (a 337337 commander reads the 4.5 document first, docs/v2/V2-CONTENT.md, so the Copperhead's ship_model 720
    /// is a ship, not a ship-agnostic attribute). Null: the store's own reference (<see cref="NativeCosmetics.Reference"/>), as for a legacy commander.</param>
    /// <param name="store2">Current 4.5 product and price source for both livery listing and checkout.</param>
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        NativeCosmetics cosmetics,Func<NativeStoreBundles.Loadout,string?>? deliverable=null,StationLiveryScope? stations=null,
        Func<string,NativeDataReply?>? definitions=null,NativeStore2Services? store2=null)
    {
        if(path is not(Categories or Featured or Order or Dlc))return null;
        var reference=cosmetics.Reference;var importedCosmetics=cosmetics.ImportedCosmetics;
        var snapshot=NativeContentBuild.LawAndDisorder(account)?store2?.LiverySource():null;
        var discounts=snapshot?.Promotion?.Prices;
        void Price(JsonObject row,Offer offer)
        {
            if(discounts!=null&&discounts.TryGetValue(offer.Sku,out var price))
            {
                row["original_price"]=snapshot!.Promotion!.Original[offer.Sku];
                row["current_price"]=price;
            }
        }
        bool Withdrawn(Offer offer)=>NativeContentBuild.LawAndDisorder(account)&&(snapshot?.Hidden(offer.Sku)??NativeStore2Services.Withdrawn(offer.Sku));
        NativeProfileData.OwnCommander(account,query);
        if(path==Order&&method=="PUT"&&body.Length>0&&NativeContentBuild.LawAndDisorder(account))
            query=LiveryOrderFields(query,body);
        else NativeProfileData.NoBody(body);
        var extra=path is Dlc or Order&&snapshot is not null
            &&definitions?.Invoke(NativeStoreBundles.Loadouts) is {Status:200} loadouts
            ?LiveryFor(snapshot,loadouts.Payload):null;
        switch(path)
        {
            case Categories:
                NativeProfileData.Verb(method,"GET");
                // Without a staged document: the captured port_model filter (id 411) only, so the facility customisation panel can select its station model.
                return NativeDataReply.Json(new JsonObject{["filters"]=new JsonArray(PortModelFilter()),
                    ["ship_model"]=Filter(1,"Ship","ship_model"),["extra_type"]=Filter(2,"Type","extra_type")});
            case Featured:
            {
                NativeProfileData.Verb(method,"GET");
                if(reference(FeaturedKey(query)) is {} staged)
                {
                    var owned=Ownership(account,cosmetics);
                    if(FeaturedOf(staged.Payload).Modules.All(module=>discounts?.ContainsKey(module.Offer.Sku)!=true&&!Withdrawn(module.Offer)&&module.Owned==owned.Owns(module.Offer)))return staged;
                    var document=JsonNode.Parse(staged.Payload)!.AsObject();
                    foreach(var section in document)
                        if(section.Value?["modules"] is JsonArray modules)
                            foreach(var module in modules.OfType<JsonObject>().ToArray())
                            {
                                var offer=Offer.From(module);
                                if(Withdrawn(offer))modules.Remove(module);
                                else {module["owned"]=owned.Owns(offer);Price(module,offer);}
                            }
                    return Unescaped(document);
                }
                var output=new JsonObject();
                foreach(var section in FeaturedKey(query)==Featured?LiverySections:BundleSections)
                {
                    var entry=new JsonObject{["category"]=""};
                    if(section is not("loadout big left" or "loadout big right"))entry["modules"]=new JsonArray();
                    output[section]=entry;
                }
                return NativeDataReply.Json(output);
            }
            case Dlc:
            {
                // The bare modules list is the captured listing shape; content gating comes from the user XML.
                NativeProfileData.Verb(method,"GET");
                if(query.TryGetValue("ownedonly",out var ownedOnly)&&ownedOnly is not("0" or "1"))throw new NativeDataException(400,"Invalid native owned-only selection.");
                if(query.TryGetValue("refresh",out var refresh)&&refresh is not("0" or "1"))throw new NativeDataException(400,"Invalid native refresh selection.");
                var filters=Filters(query);
                var catalogue=reference(Catalogue) is {} staged?CatalogueOf(staged.Payload):null;
                var imported=importedCosmetics?account.NativeProfile.Cosmetics:null;
                var classes=Classes((definitions??reference)(Categories))??catalogue?.AttributeClasses??imported?.AttributeClasses??new Dictionary<string,List<ulong>>();
                var owned=Ownership(account,cosmetics);
                var modules=new JsonArray();var listed=new HashSet<string>(StringComparer.Ordinal);
                if(extra is not null)
                    foreach(var (element,offer) in extra.Modules)
                    {
                        var isOwned=owned.Owns(offer);
                        if(!isOwned&&(ownedOnly=="1"||Withdrawn(offer)||!extra.Offers.ContainsKey(offer.Sku)))continue;
                        if(!Matches(element,filters,classes))continue;
                        listed.Add(offer.Sku);
                        var row=JsonNode.Parse(element.GetRawText())!.AsObject();
                        row["owned"]=isOwned;
                        Price(row,offer);
                        modules.Add(row);
                    }
                if(catalogue is not null)
                    foreach(var (element,offer) in catalogue.Modules)
                    {
                        if(extra?.Offers.ContainsKey(offer.Sku)==true&&listed.Contains(offer.Sku))continue;
                        listed.Add(offer.Sku);
                        var isOwned=owned.Owns(offer);
                        if(!isOwned&&(ownedOnly=="1"||Withdrawn(offer))||!Matches(element,filters,classes))continue;
                        var module=JsonNode.Parse(element.GetRawText())!.AsObject();module["owned"]=isOwned;Price(module,offer);modules.Add(module);
                    }
                // EDO_STORE_IMPORTED_COSMETICS=1 only: imported owned modules the catalogue does not list, verbatim.
                if(imported is not null)
                    foreach(var module in imported.Modules)
                        if(listed.Add(module.GetProperty("purchase_sku").GetString()!)&&Matches(module,filters,classes))modules.Add(JsonNode.Parse(module.GetRawText()));
                // The station liveries of the architect's colony port (facility customisation panel); free and owned (POLICY, Economy.ColonyPortLiveries).
                foreach(var module in StationLiveries(query,filters,classes,stations))
                    if(listed.Add(module["purchase_sku"]!.GetValue<string>()))modules.Add(module);
                return Unescaped(new JsonObject{["modules"]=modules});
            }
            default:
                NativeProfileData.Verb(method,"PUT");
                return Purchase(account,query,cosmetics,deliverable,stations,extra,snapshot);
        }
    }

    /// <summary>
    /// PUT shipyard/livery/order?sku=&amp;item_skus=a,b, (captured full-20261025-194220-0a8ea3: a featured bundle with its two itemslist
    /// skus and the client's trailing separator; reply purchases {bundle:1, a:1, b:1, "":1} and debit 0 for that free bundle).
    /// INFERRED (no paid order was captured): debit = the ARX charged (the module's current_price; 0 when the module is already owned),
    /// total_balance = the balance after the charge, credit 0. A short balance answers 409 (no official refusal shape was captured).
    /// An unknown sku answers 404; an item sku outside the module's itemslist 400. Everything is checked before the ledger changes.
    /// </summary>
    /// <summary>
    /// A staged featured page re-written only for its owned flags, serialized as the official server sends it: UTF-8 text and HTML
    /// characters unescaped. The default escaping (every non-ASCII character and &lt;&gt;&amp;'+ as \uXXXX) grew the captured 1,377,035-byte
    /// ship-store page to 3,287,556 bytes, and the client failed to open the ship store on that reply (owner, live rs105 2026-11-10).
    /// </summary>
    internal static NativeDataReply Unescaped(JsonNode document)
    {
        using var buffer=new MemoryStream();
        using(var writer=new Utf8JsonWriter(buffer,new JsonWriterOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))
            document.WriteTo(writer);
        if(buffer.Length>8*1024*1024)throw new InvalidDataException("Native completion exceeds its bound.");
        return new NativeDataReply(200,System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(),0,checked((int)buffer.Length)));
    }

    /// <summary>storeType=2 is the ship store (its own staged page); any other value is the livery store.</summary>
    internal static string FeaturedKey(IReadOnlyDictionary<string,string> query)=>query.TryGetValue("storeType",out var type)&&type=="2"?NativeStoreBundles.FeaturedBundles:Featured;

    private static NativeDataReply Purchase(AccountState account,IReadOnlyDictionary<string,string> query,NativeCosmetics cosmetics,
        Func<NativeStoreBundles.Loadout,string?>? deliverable,StationLiveryScope? stations,StoreCatalogue? extra,NativeStore2Pack.Snapshot? snapshot)
    {
        var reference=cosmetics.Reference;var importedCosmetics=cosmetics.ImportedCosmetics;
        var sku=Sku(NativeProfileData.Field(query,"sku"));
        var discounts=snapshot?.Promotion?.Prices;
        if(NativeContentBuild.LawAndDisorder(account)&&(snapshot?.Hidden(sku)??NativeStore2Services.Withdrawn(sku)))
            throw new NativeDataException(404,"Withdrawn native store item.");
        var items=new List<string>();var separator=false;
        if(query.TryGetValue("item_skus",out var list))
            foreach(var item in list.Split(','))
            {
                if(item.Length==0){separator=true;continue;} // the client's trailing separator, officially answered as "":1
                var itemSku=Sku(item);
                if(!items.Contains(itemSku,StringComparer.Ordinal))items.Add(itemSku);
                if(items.Count>MaximumSkus)throw new NativeDataException(400,"Too many native store items.");
            }
        var offer=extra?.Offers.GetValueOrDefault(sku)??FindOffer(sku,reference,importedCosmetics?account.NativeProfile.Cosmetics:null,stations)
            ??throw new NativeDataException(404,"Unknown native store item.");
        if(discounts!=null&&discounts.TryGetValue(sku,out var currentPrice))offer=offer with{Price=currentPrice};
        if(query.TryGetValue("quotedPrice",out var quote)&&(!int.TryParse(quote,System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,out int priceShown)||priceShown!=offer.Price))
            throw new NativeDataException(409,"The livery price has changed.");
        if(items.Any(item=>!offer.Items.Contains(item,StringComparer.Ordinal)))throw new NativeDataException(400,"The store item is not part of the ordered module.");
        var ledger=account.NativeArx;
        if(NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2&&(offer.Price>0||offer.Loadouts.Length>0)
           &&ledger.Owned.Contains(offer.Sku,StringComparer.Ordinal))
            throw new NativeDataException(409,"The commander already owns this store product.");
        var price=Ownership(account,cosmetics).Owns(offer)?0:offer.Price;
        if(price>ledger.TotalBalance)throw new NativeDataException(409,"Insufficient ARX balance.");
        // A ship bundle delivers one ship per loadout item; each must resolve to a deliverable loadout before anything is charged.
        foreach(var loadoutSku in offer.Loadouts)
        {
            var loadout=NativeStoreBundles.Resolve(reference,loadoutSku)??throw new NativeDataException(409,"The ship of this store bundle is not defined locally.");
            if(deliverable?.Invoke(loadout) is {} reason)throw new NativeDataException(409,"The ship of this store bundle cannot be delivered locally: "+reason);
        }
        if(ledger.Bundles.Count+offer.Loadouts.Length>NativeArxLedger.MaximumBundles)throw new NativeDataException(409,"Too many undelivered store ships.");
        var owned=new HashSet<string>(ledger.Owned,StringComparer.Ordinal);var additions=new List<string>();
        foreach(var value in offer.Items.Prepend(offer.Sku))
            if(owned.Add(value))additions.Add(value);
        if(ledger.Owned.Count+additions.Count>NativeArxLedger.MaximumOwned)throw new NativeDataException(409,"The private store ledger is full.");
        // The ledger keeps every sku of the module (purchase_sku and all itemslist skus: a pack expands to its items, as the official order
        // reply lists them); the entitlement view (NativeCosmetics) reads it. The revision advances only when a sku was added.
        ledger.TotalBalance-=price;ledger.Owned.AddRange(additions);ledger.Bundles.AddRange(offer.Loadouts);
        if(additions.Count>0)ledger.Revision++;
        var purchases=new JsonObject{[sku]=1};
        foreach(var item in items)purchases[item]=1;
        if(separator)purchases[""]=1;
        return NativeDataReply.Json(new JsonObject
        {
            ["balance"]=new JsonObject{["total_balance"]=ledger.TotalBalance,["debit"]=price,["credit"]=0},
            ["purchases"]=purchases
        });
    }
    private static Offer? FindOffer(string sku,Func<string,NativeDataReply?> reference,NativeCosmeticInventory? imported,StationLiveryScope? stations)
    {
        // A private station livery sku (free; the store lists it owned, so an order only records it): only for a commander who owns an established
        // colony port of that livery's family (the same scope that lists it); for anyone else it is unknown (404), never written to the ledger.
        if(ColonyPortLiveries.FromSku(sku) is {} station)return stations?.Owned.Contains(station.Family)==true?new(sku,0,[sku],[]):null;
        if(reference(Catalogue) is {} catalogue&&CatalogueOf(catalogue.Payload).Offers.TryGetValue(sku,out var offer))return offer;
        foreach(var key in new[]{Featured,NativeStoreBundles.FeaturedBundles})
            if(reference(key) is {} featured&&FeaturedOf(featured.Payload).Modules.FirstOrDefault(value=>value.Offer.Sku==sku) is {} promoted)return promoted.Offer;
        foreach(var module in imported?.Modules??[])
            if(module.GetProperty("purchase_sku").GetString()==sku)return Offer.From(module);
        return null;
    }

    /// <summary>
    /// The store item that grants cosmetic module <paramref name="moduleId"/>: an itemslist entry of the staged catalogue (or one of the
    /// featured pages: livery, then ship store) whose server_id is that id, with its sku and item_name. Null when no staged document lists it.
    /// <see cref="CosmeticItem.Skus"/> holds every staged sku that grants the id (catalogue and both pages): a cosmetic bought inside a
    /// ship bundle (official item sku) is owned even when the private catalogue also lists it under a POLICY sku.
    /// </summary>
    internal static CosmeticItem? FindCosmetic(Func<string,NativeDataReply?> reference,uint moduleId)
    {
        CosmeticItem? found=null;var skus=new List<string>();
        foreach(var key in new[]{Catalogue,Featured,NativeStoreBundles.FeaturedBundles})
            if(reference(key) is {} document&&CosmeticsOf(document.Payload).TryGetValue(moduleId,out var item)){found??=item;skus.AddRange(item.Skus);}
        return found is null?null:found with{Skus=skus.Distinct(StringComparer.Ordinal).ToArray()};
    }
    /// <summary>
    /// <see cref="FindCosmetic"/> for a 337337 (4.5) commander (docs/v2/STORE2.md "Cosmetics of the 4.5 store"): the 4.5 documents first, then the legacy ones.
    /// <list type="bullet">
    /// <item>Name: the 4.5 listing carries no server_id, so the module id is read from the 4.5 resources/loadouts (<paramref name="v2Reference"/>:
    /// itemList entries of a cosmetic category, module {id, name}), else from the legacy store documents (<paramref name="legacyReference"/>).</item>
    /// <item>Skus: every 4.5 store sku that grants that item_name (<paramref name="store45"/>, NativeStore2Pack content); then, for a ship kit part only,
    /// the loadout entry's own sku when a 4.5 store module includes it (<paramref name="sold45"/>: a ship kit sku grants bumper, spoiler and wings but the store names only one part,
    /// e.g. FORC_FDEV_V_MEDIUMSMUGGLER01_KIT_1006 = ShipkitB_Wings1, while the loadouts give each part that sku); then every legacy sku of the id.
    /// The first is <see cref="CosmeticItem.Sku"/>.</item>
    /// </list>
    /// Null when no store sells the item (as for the legacy lookup: an unlisted cosmetic is not a store item); a loadout sku no store sells grants nothing.
    /// </summary>
    internal static CosmeticItem? FindCosmetic45(Func<string,NativeDataReply?> v2Reference,Func<string,IReadOnlyList<string>> store45,Func<string,bool> sold45,
        Func<string,NativeDataReply?> legacyReference,uint moduleId)
    {
        var legacy=FindCosmetic(legacyReference,moduleId);
        LoadoutCosmetic? listed=null;
        if(v2Reference(NativeStoreBundles.Loadouts) is {Status:200} loadouts&&LoadoutCosmeticsOf(loadouts.Payload).TryGetValue(moduleId,out var entry))listed=entry;
        if(listed is null&&legacy is null&&NativeLocalCosmetics.Parts.TryGetValue(moduleId,out var part)
            &&store45(part.Name).Contains(part.Sku,StringComparer.Ordinal))return new CosmeticItem(part.Sku,part.Name);
        var name=listed?.Name??legacy?.Name;
        if(name is null)return null;
        var skus=new List<string>();
        void Add(string sku){if(ValidSku(sku)&&!skus.Contains(sku,StringComparer.Ordinal))skus.Add(sku);}
        foreach(var sku in store45(name))Add(sku);
        if(listed is {Sku:{} own,Kit:true}&&sold45(own))Add(own);
        foreach(var sku in legacy?.Skus??[])Add(sku);
        return skus.Count==0?null:new CosmeticItem(skus[0],name){Skus=skus.ToArray()};
    }
    /// <summary>The cosmetic module categories of a resources/loadouts itemList entry (captured 337337: paintjob 41, shipkit 151, decal 10, nameplate 2,
    /// bobblehead 1, detailing 59 entries).</summary>
    private static readonly HashSet<string> LoadoutCosmeticCategories=new(StringComparer.Ordinal){"paintjob","shipkit","decal","nameplate","bobblehead","detailing"};
    // Mirror FindCosmetic45 in the reverse direction. Carrier, voice and station items use separate fitting paths.
    internal static HashSet<string> Unfittable45(NativeStore2Pack.Snapshot snapshot,Func<string,NativeDataReply?> legacy,Func<string,NativeDataReply?> current)
    {
        var known=new HashSet<string>(StringComparer.Ordinal);
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadout=current(NativeStoreBundles.Loadouts) is {Status:200} doc?LoadoutCosmeticsOf(doc.Payload):null;
        if(loadout is not null)foreach(var item in loadout.Values)
        {
            names.Add(item.Name);
            if(item is {Kit:true,Sku:{} sku})known.Add(sku);
        }
        var ids=new HashSet<uint>();
        foreach(var key in new[]{Catalogue,Featured,NativeStoreBundles.FeaturedBundles})
            if(legacy(key) is {Status:200} page)
                foreach(var (id,item) in CosmeticsOf(page.Payload))
                {
                    known.UnionWith(item.Skus);
                    if(ids.Add(id)&&loadout?.ContainsKey(id)!=true)names.Add(item.Name);
                }
        var missing=new HashSet<string>(StringComparer.Ordinal);
        if(snapshot.LocalParts)
            foreach(var part in NativeLocalCosmetics.Parts.Values)
            {
                if(!snapshot.Included.Contains(part.Sku)||known.Contains(part.Sku)||names.Contains(part.Name))continue;
                if(loadout is {Count:>0}&&NativeLocalCosmetics.Matches(snapshot,part)&&!ids.Contains(part.Id)&&!loadout.ContainsKey(part.Id))
                    known.Add(part.Sku);
                else missing.Add(part.Sku);
            }
        foreach(var (name,skus) in snapshot.Cosmetics)
        {
            if(names.Contains(name)||!RequiresModuleId(name))continue;
            foreach(var sku in skus)if(!known.Contains(sku))missing.Add(sku);
        }
        // A kit can include both a valid and an unresolvable part. A ship loadout is a separate entitlement.
        var unavailable=snapshot.Products.Values.Where(p=>!NativeStore2Services.ShipLoadouts(p).Any()&&p.Included.Any(missing.Contains))
            .Select(p=>p.Sku).ToArray();
        missing.UnionWith(unavailable);
        return missing;
    }
    private static bool RequiresModuleId(string name)=>
        name.StartsWith("PaintJob_",StringComparison.OrdinalIgnoreCase)
        ||name.StartsWith("Humanoid_",StringComparison.OrdinalIgnoreCase)
        ||name.StartsWith("SuitMale_",StringComparison.OrdinalIgnoreCase)
        ||name.StartsWith("SuitFemale_",StringComparison.OrdinalIgnoreCase)
        ||name.StartsWith("Bobble_",StringComparison.OrdinalIgnoreCase)
        ||name.StartsWith("PantherMkII_Hologram",StringComparison.OrdinalIgnoreCase)
        ||name.StartsWith("MediumSmuggler01_PP",StringComparison.OrdinalIgnoreCase);
    private sealed record LoadoutCosmetic(string Name,string? Sku,string Category,int ModuleType)
    {
        internal bool Kit=>Category=="shipkit";
    }
    private sealed record LoadoutCosmeticIndex(Dictionary<uint,LoadoutCosmetic> Names);
    private static readonly ConditionalWeakTable<string,LoadoutCosmeticIndex> LoadoutCosmetics=new();
    /// <summary>module id → (module name, the entry's sku when valid, whether it is a ship kit part) of every cosmetic itemList entry of a staged
    /// resources/loadouts document (lenient: a malformed entry is skipped, the loadout validation itself is NativeStoreBundles.ParseLoadouts').
    /// Only a ship kit part's own sku is used (<see cref="FindCosmetic45"/>): in the captured 337337 loadouts every other sold sku whose store name differs
    /// from the entry is a wrong pairing (Nameplate_ShipID_DoubleLine_White carries FORC_FDEV_V_PLATE_1012, which the store sells as the Grey plate).</summary>
    private static Dictionary<uint,LoadoutCosmetic> LoadoutCosmeticsOf(string payload)=>LoadoutCosmetics.GetValue(payload,value=>
    {
        var names=new Dictionary<uint,LoadoutCosmetic>();
        try
        {
            using var document=JsonDocument.Parse(value);
            if(document.RootElement.ValueKind!=JsonValueKind.Object)return new(names);
            foreach(var loadout in document.RootElement.EnumerateObject())
            {
                if(loadout.Value.ValueKind!=JsonValueKind.Object||!loadout.Value.TryGetProperty("itemList",out var items)||items.ValueKind!=JsonValueKind.Object)continue;
                foreach(var slot in items.EnumerateObject())
                    if(slot.Value.ValueKind==JsonValueKind.Object&&slot.Value.TryGetProperty("module_type_category",out var category)&&category.ValueKind==JsonValueKind.String
                        &&LoadoutCosmeticCategories.Contains(category.GetString()!)&&slot.Value.TryGetProperty("module",out var module)&&module.ValueKind==JsonValueKind.Object
                        &&module.TryGetProperty("id",out var id)&&id.ValueKind==JsonValueKind.Number&&id.TryGetUInt32(out var moduleId)&&moduleId!=0
                        &&module.TryGetProperty("name",out var name)&&name.ValueKind==JsonValueKind.String&&name.GetString() is {Length:>0 and <=128} moduleName)
                        names.TryAdd(moduleId,new(moduleName,slot.Value.TryGetProperty("sku",out var sku)&&sku.ValueKind==JsonValueKind.String&&ValidSku(sku.GetString()!)?sku.GetString():null,
                            category.GetString()!,slot.Value.TryGetProperty("module_type_id",out var type)&&type.ValueKind==JsonValueKind.Number&&type.TryGetInt32(out var number)?number:0));
            }
        }
        catch(JsonException){names.Clear();}
        return new(names);
    }).Names;
    /// <summary>
    /// The staged store item whose item_name is <paramref name="name"/> (case-insensitive; catalogue, then the featured pages): its server_id and
    /// item_name as staged. Null when no staged document lists it (owner/livery resolves carrier cosmetics the client names in lower case).
    /// </summary>
    internal static (string Name,long Id)? FindCosmeticByName(Func<string,NativeDataReply?> reference,string name)
    {
        foreach(var key in new[]{Catalogue,Featured,NativeStoreBundles.FeaturedBundles})
            if(reference(key) is {} document)
                foreach(var (id,item) in CosmeticsOf(document.Payload))
                    if(string.Equals(item.Name,name,StringComparison.OrdinalIgnoreCase))return (item.Name,id);
        return null;
    }
    /// <summary>True when the commander's ARX ledger owns any store sku that grants the item (its own, or another listing of the same id).
    /// Ledger only; the equip checks of the live server use the full entitlement set (<see cref="NativeCosmetics.Owns"/>).</summary>
    internal static bool OwnsCosmetic(AccountState account,CosmeticItem item)=>item.Skus.Any(sku=>account.NativeArx.Owned.Contains(sku,StringComparer.Ordinal));
    internal sealed record CosmeticItem(string Sku,string Name)
    {
        /// <summary>Every staged sku granting the same server_id (the first is <see cref="Sku"/>).</summary>
        internal string[] Skus{get;init;}=[Sku];
    }
    private sealed record CosmeticIndex(Dictionary<uint,CosmeticItem> Items);
    private static readonly ConditionalWeakTable<string,CosmeticIndex> Cosmetics=new();
    /// <summary>server_id → (sku, item_name) of every well-formed itemslist entry of a staged store document (catalogue or featured).</summary>
    private static Dictionary<uint,CosmeticItem> CosmeticsOf(string payload)=>Cosmetics.GetValue(payload,value=>
    {
        var items=new Dictionary<uint,CosmeticItem>();
        using var document=JsonDocument.Parse(value);
        void Scan(JsonElement node,int depth)
        {
            if(depth>8)return;
            if(node.ValueKind==JsonValueKind.Array){foreach(var entry in node.EnumerateArray())Scan(entry,depth+1);return;}
            if(node.ValueKind!=JsonValueKind.Object)return;
            if(node.TryGetProperty("itemslist",out var list)&&list.ValueKind==JsonValueKind.Array)
                foreach(var item in list.EnumerateArray())
                    if(item.ValueKind==JsonValueKind.Object&&item.TryGetProperty("server_id",out var id)&&id.ValueKind==JsonValueKind.Number&&id.TryGetUInt32(out var serverId)&&serverId!=0
                        &&item.TryGetProperty("item_name",out var name)&&name.ValueKind==JsonValueKind.String&&name.GetString() is {Length:>0 and <=128} itemName
                        &&item.TryGetProperty("sku",out var sku)&&sku.ValueKind==JsonValueKind.String&&ValidSku(sku.GetString()!))
                        items[serverId]=items.TryGetValue(serverId,out var known)
                            ?known.Skus.Contains(sku.GetString()!)?known:known with{Skus=[..known.Skus,sku.GetString()!]}
                            :new(sku.GetString()!,itemName);
            foreach(var property in node.EnumerateObject())
                if(property.Name!="itemslist")Scan(property.Value,depth+1);
        }
        Scan(document.RootElement,0);
        return new CosmeticIndex(items);
    }).Items;

    /// <summary>The commander's colony ports for the station-livery listing: the station families of the established ports (the architect owns their
    /// customisation) and the family of the port the commander is docked at (null when docked elsewhere).</summary>
    internal sealed record StationLiveryScope(IReadOnlyList<ColonyPortLiveries.Family> Owned,ColonyPortLiveries.Family? Docked);

    /// <summary>
    /// The station-livery modules of one commander/dlc request (docs/COLONISATION-PORT-FEATURES.md section 3). STATIC (client 0x484CBB0): the facility
    /// customisation panel pre-selects the port_model attribute whose display name equals its station's model (captured categories: 696 Orbis ... 702 Dodec)
    /// and sends it as filters[port_model]. Listed: the 38 liveries of each requested family the commander owns a colony port of. INFERENCE fallback (the
    /// filter VALUES the client sent were never logged): a request that carries the filters[port_model] key empty and no ship filter (the panel's key set,
    /// TEST log 2026-11-17; the ship pages send filters[ship_model] / filters[extra_type]) while docked at the architect's own port lists that port's family.
    /// Every request carrying the port_model key is logged with its filter values (store.dlc.port), so one panel visit settles which branch the client takes.
    /// The remaining filters apply as for any module (<see cref="Matches"/>).
    /// </summary>
    internal static IReadOnlyList<JsonObject> StationLiveries(IReadOnlyDictionary<string,string> query,List<(string Code,HashSet<ulong> Ids)> filters,
        IReadOnlyDictionary<string,List<ulong>> classes,StationLiveryScope? stations)
    {
        var key="filters["+ColonyPortLiveries.PortModelCode+"]";
        if(!query.ContainsKey(key))return [];
        var requested=filters.Where(filter=>filter.Code==ColonyPortLiveries.PortModelCode).SelectMany(filter=>filter.Ids).ToHashSet();
        var owned=stations?.Owned??[];
        List<ColonyPortLiveries.Family> families;string branch;
        // A ship or product-type filter means a ship / suit / weapon page: never a station livery there, whatever port_model says.
        if(filters.Any(filter=>filter.Code is "ship_model" or "extra_type")){families=[];branch="ship-filter";}
        else if(requested.Count>0){families=owned.Where(family=>requested.Contains(family.PortModel)).Distinct().ToList();branch="port_model";}
        else if(stations?.Docked is {} docked&&owned.Contains(docked)){families=[docked];branch="docked-fallback";}
        else{families=[];branch="none";}
        var output=new List<JsonObject>();
        foreach(var family in families)
            for(var style=0;style<ColonyPortLiveries.Styles.Count;style++)
            {
                var module=ColonyPortLiveries.Module(family,style);
                using var document=JsonDocument.Parse(module.ToJsonString());
                // The other filters of the request (colour, manufacturer, ...) still apply; the docked fallback has no port_model filter to pass.
                if(Matches(document.RootElement,filters,classes))output.Add(module);
            }
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","business.cosmetics","store.dlc.port","commander/dlc with the port_model filter key (facility customisation or the store browser).",
            new Dictionary<string,string?>
            {
                ["filters"]=string.Join(";",query.Where(pair=>pair.Key.StartsWith("filters[",StringComparison.Ordinal)&&pair.Key.EndsWith(']')).OrderBy(pair=>pair.Key,StringComparer.Ordinal)
                    .Select(pair=>new string(pair.Key[8..^1].Take(32).ToArray())+"="+new string(pair.Value.Take(64).Select(ch=>char.IsAsciiDigit(ch)||ch==','?ch:'?').ToArray()))),
                ["ownedonly"]=query.GetValueOrDefault("ownedonly"),["branch"]=branch,["portFamilies"]=string.Join(",",owned.Select(family=>family.Prefix)),
                ["docked"]=stations?.Docked?.Prefix,["served"]=output.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        return output;
    }

    /// <summary>The owned flags of every listing: the commander's entitlement set (NativeCosmetics), the same set /user and the session report.</summary>
    private static OwnedSet Ownership(AccountState account,NativeCosmetics cosmetics)=>new(cosmetics.Set(account),
        NativeCrimeModels.Of(account)==NativeCrimeModel.Crime2?account.NativeArx.Owned.ToHashSet(StringComparer.Ordinal):null);
    /// <summary>attribute_code → attribute ids from a staged shipyard/livery/categories document (ship_model and extra_type), or null.</summary>
    private static Dictionary<string,List<ulong>>? Classes(NativeDataReply? categories)
    {
        if(categories is null)return null;
        using var document=JsonDocument.Parse(categories.Payload);
        var classes=new Dictionary<string,List<ulong>>(StringComparer.Ordinal);
        foreach(var code in new[]{"ship_model","extra_type"})
            if(document.RootElement.TryGetProperty(code,out var filter)&&filter.TryGetProperty("attributes",out var attributes))
                classes[code]=attributes.EnumerateObject().Select(entry=>ulong.Parse(entry.Name,System.Globalization.CultureInfo.InvariantCulture)).ToList();
        return classes;
    }

    /// <summary>filters[attribute_code]=id,id, (the client sends a trailing separator). An empty list filters nothing.</summary>
    internal static List<(string Code,HashSet<ulong> Ids)> Filters(IReadOnlyDictionary<string,string> query)
    {
        var filters=new List<(string,HashSet<ulong>)>();
        foreach(var (key,value) in query)
        {
            if(!key.StartsWith("filters[",StringComparison.Ordinal))continue;
            var code=key.Length>9&&key[^1]==']'?key[8..^1]:"";
            if(code.Length is 0 or >64||!code.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||value.Length>4096)throw new NativeDataException(400,"Invalid native store filter.");
            var ids=new HashSet<ulong>();
            foreach(var item in value.Split(','))
            {
                if(item.Length==0)continue;
                if(!ulong.TryParse(item,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var id))throw new NativeDataException(400,"Invalid native store filter.");
                ids.Add(id);
            }
            if(ids.Count>0)filters.Add((code,ids));
        }
        return filters;
    }
    /// <summary>The suit models of the ship_model attribute class (flightsuit, explorationsuit_class1, tacticalsuit_class1,
    /// utilitysuit_class1 of the captured shipyard/livery/categories) and the extra_type id of suit customisation.</summary>
    internal static readonly HashSet<ulong> SuitModels=[313,314,315,316];
    internal const ulong SuitCustomisation=312;
    /// <summary>
    /// Every filter must match (AND). A module matches a filter when its attribute_list holds one of the requested ids. From the official
    /// samples: extra_type is strict (45/45 modules of a filters[extra_type] answer carry the id); ship_model also lists ship-agnostic
    /// modules (a filters[ship_model] answer: 49 carry the ship, 242 name no ship_model attribute, 0 name another ship). Without the
    /// ship_model attribute class the ship filter is strict too.
    /// <para>Suits (EVIDENCE: the two captured suit pages, filters[extra_type]=312 with filters[ship_model]=314 in full-20261030-050722
    /// and =316 in full-20261113-012159): a suit-model filter lists the modules of EVERY suit model (133 flight suit, 8+8+8 for the
    /// three suits) plus the suit modules that name no ship_model; the requested model's own modules appear twice in the official answer
    /// (8 unique, 16 entries), which is not reproduced. The weapon pages (extra_type 317, models 318-328) stay strict: 12/12 answers carry
    /// only the requested weapon. A model-less module is agnostic only on its own side: suit customisation (extra_type 312) is never listed
    /// on a ship page (no captured non-suit answer lists one) and a suit-model filter lists no ship-side module.</para>
    /// </summary>
    internal static bool Matches(JsonElement module,List<(string Code,HashSet<ulong> Ids)> filters,IReadOnlyDictionary<string,List<ulong>> classes)
    {
        if(filters.Count==0)return true;
        var attributes=module.GetProperty("attribute_list").EnumerateArray().Select(value=>value.GetUInt64()).ToHashSet();
        foreach(var (code,ids) in filters)
        {
            if(attributes.Overlaps(ids))continue;
            if(code=="ship_model")
            {
                var suitFilter=ids.Overlaps(SuitModels);
                if(suitFilter&&attributes.Overlaps(SuitModels))continue;
                if(classes.TryGetValue("ship_model",out var ships)&&!attributes.Overlaps(ships)&&attributes.Contains(SuitCustomisation)==suitFilter)continue;
            }
            return false;
        }
        return true;
    }
    internal static bool ValidSku(string value)=>value.Length is >0 and <=MaximumSkuLength&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.');
    /// <summary>The captured port_model filter (shipyard/livery/categories, full capture): id 411 "Port Model", 696 Orbis ... 702 Dodec.</summary>
    internal static JsonObject PortModelFilter()=>new()
    {
        ["id"]=411,["display_name"]="Port Model",["attribute_code"]=ColonyPortLiveries.PortModelCode,
        ["attributes"]=new JsonObject{["696"]="Orbis",["698"]="Coriolis",["699"]="Ocellus",["700"]="Asteroid base",["701"]="Outpost",["702"]="Dodec"},
    };
    private static JsonObject Filter(int id,string name,string code)=>new(){["id"]=id,["display_name"]=name,["attribute_code"]=code,["attributes"]=new JsonObject()};
    private static string Sku(string value)=>ValidSku(value)
        ?value:throw new NativeDataException(400,"Invalid native store item.");

    // ---------- staged documents (validated when the reference library loads them; parsed once per payload instance) ----------

    /// <summary>A store module: purchase sku, ARX price, item skus and the skus of its loadout (ship) items.</summary>
    internal sealed record Offer(string Sku,int Price,string[] Items,string[] Loadouts)
    {
        internal static Offer From(JsonElement module)=>ModuleOffer(module);
        internal static Offer From(JsonObject module){using var document=JsonDocument.Parse(module.ToJsonString());return ModuleOffer(document.RootElement);}
    }
    private sealed record OwnedSet(HashSet<string> Skus,HashSet<string>? Purchased)
    {
        internal bool Owns(Offer offer)=>offer.Loadouts.Length>0?Purchased?.Contains(offer.Sku)==true
            :Skus.Contains(offer.Sku)||offer.Items.Length>0&&offer.Items.All(Skus.Contains);
    }
    internal sealed record FeaturedModule(Offer Offer,bool Owned);
    internal sealed record FeaturedDocument(List<FeaturedModule> Modules);
    internal sealed record StoreCatalogue(List<(JsonElement Module,Offer Offer)> Modules,Dictionary<string,Offer> Offers,Dictionary<string,List<ulong>> AttributeClasses);

    private static StoreCatalogue CatalogueOf(string payload)=>(StoreCatalogue)Parsed.GetValue(payload,value=>{using var document=JsonDocument.Parse(value);return ParseCatalogue(document.RootElement);});
    private static FeaturedDocument FeaturedOf(string payload)=>(FeaturedDocument)Parsed.GetValue(payload,value=>{using var document=JsonDocument.Parse(value);return ParseFeatured(document.RootElement);});

    /// <summary>
    /// The staged store catalogue (stage_reference_docs.py): {format:"edo-store-catalogue/1", modules:[captured commander/dlc module
    /// objects, owned:false], attributeClasses:{code:[ids]}}. Store definitions only: an owned module is refused.
    /// <para>Shared purchase_sku (EVIDENCE: the suit page of full-20261113-012159 lists 23 free rank decals, humanoid decals of extra_type
    /// 312, under the purchase_sku of a ship-side module, a ship decal of extra_type 179 or a voice pack of 265, captured on the ship pages;
    /// every item of both carries that one sku, and every capture shows both modules owned). The catalogue keeps both modules, each listed
    /// with its own items and owned flag; the order of that sku is one offer (<see cref="StoreCatalogue.Offers"/>) whose items are the
    /// union of every module's items. POLICY (the capture holds no purchase of such a sku): one order of a shared sku grants the items of
    /// both modules, as the sku semantics imply (owning the sku owns every item that carries it). The modules of a shared sku must agree
    /// on the price and must not carry a ship loadout.</para>
    /// </summary>
    internal static StoreCatalogue ParseCatalogue(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||root.EnumerateObject().Any(member=>member.Name is not("format" or "modules" or "attributeClasses"))
            ||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=CatalogueFormat
            ||!root.TryGetProperty("modules",out var list)||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>MaximumModules)
            throw new InvalidDataException("Invalid local store catalogue.");
        var modules=new List<(JsonElement,Offer)>();var offers=new Dictionary<string,Offer>(StringComparer.Ordinal);
        foreach(var module in list.EnumerateArray())
        {
            var offer=ModuleOffer(module);
            if(module.GetProperty("owned").ValueKind!=JsonValueKind.False)throw new InvalidDataException("Invalid local store catalogue module (owned:false).");
            if(offers.TryGetValue(offer.Sku,out var shared))
            {
                if(shared.Price!=offer.Price||shared.Loadouts.Length>0||offer.Loadouts.Length>0)
                    throw new InvalidDataException("Invalid local store catalogue module (a shared purchase_sku needs one price and no ship loadout).");
                offers[offer.Sku]=shared with{Items=shared.Items.Union(offer.Items,StringComparer.Ordinal).ToArray()};
            }
            else offers.Add(offer.Sku,offer);
            modules.Add((module.Clone(),offer));
        }
        var classes=new Dictionary<string,List<ulong>>(StringComparer.Ordinal);
        if(root.TryGetProperty("attributeClasses",out var map))
        {
            if(map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid local store attribute classes.");
            foreach(var entry in map.EnumerateObject())
            {
                if(entry.Name.Length is 0 or >64||!entry.Name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||!Ids(entry.Value))
                    throw new InvalidDataException("Invalid local store attribute classes.");
                classes[entry.Name]=entry.Value.EnumerateArray().Select(id=>id.GetUInt64()).ToList();
            }
        }
        return new(modules,offers,classes);
    }
    /// <summary>The staged official featured document: section name → {category, modules?:[module objects]} (a module may repeat across sections).</summary>
    internal static FeaturedDocument ParseFeatured(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object||root.EnumerateObject().Count() is 0 or >64)throw new InvalidDataException("Invalid local featured store document.");
        var modules=new List<FeaturedModule>();
        foreach(var section in root.EnumerateObject())
        {
            // The livery page (storeType=0) carries sections whose category is null (captured "launcher40 featured", "store 2.0 featured").
            if(section.Value.ValueKind!=JsonValueKind.Object||!section.Value.TryGetProperty("category",out var category)||category.ValueKind is not(JsonValueKind.String or JsonValueKind.Null))
                throw new InvalidDataException("Invalid local featured store section.");
            if(!section.Value.TryGetProperty("modules",out var list))continue;
            if(list.ValueKind!=JsonValueKind.Array||modules.Count+list.GetArrayLength()>MaximumModules)throw new InvalidDataException("Invalid local featured store section.");
            foreach(var module in list.EnumerateArray())
            {
                var offer=ModuleOffer(module);var owned=module.GetProperty("owned");
                if(owned.ValueKind is not(JsonValueKind.True or JsonValueKind.False))throw new InvalidDataException("Invalid local featured store module.");
                modules.Add(new(offer,owned.ValueKind==JsonValueKind.True));
            }
        }
        // A sku repeated across sections is one offer with one price.
        if(modules.GroupBy(module=>module.Offer.Sku,StringComparer.Ordinal).Any(group=>group.Select(module=>module.Offer.Price).Distinct().Count()>1))
            throw new InvalidDataException("A featured store module has two prices.");
        return new(modules);
    }
    private static Offer ModuleOffer(JsonElement module)
    {
        if(module.ValueKind!=JsonValueKind.Object
            ||!module.TryGetProperty("purchase_sku",out var sku)||sku.ValueKind!=JsonValueKind.String||!ValidSku(sku.GetString()!)
            ||!module.TryGetProperty("current_price",out var price)||price.ValueKind!=JsonValueKind.Number||!price.TryGetInt32(out var cost)||cost is <0 or >MaximumPrice
            ||!module.TryGetProperty("owned",out _)||!module.TryGetProperty("name",out var name)||name.ValueKind!=JsonValueKind.String
            ||!module.TryGetProperty("attribute_list",out var attributes)||!Ids(attributes)
            ||!module.TryGetProperty("itemslist",out var items)||items.ValueKind!=JsonValueKind.Array||items.GetArrayLength()>MaximumItems
            ||items.EnumerateArray().Any(item=>item.ValueKind!=JsonValueKind.Object||!item.TryGetProperty("sku",out var itemSku)
                ||itemSku.ValueKind!=JsonValueKind.String||!ValidSku(itemSku.GetString()!)))
            throw new InvalidDataException("Invalid local store module.");
        // A modelled launch-bay store loadout (the Nomad's FORC_FDEV_V_LANDER01_LOADOUT_001) is an unlock, not a ship: its bundle is an ordinary
        // owned bundle (EVIDENCE: the order reply is the usual {balance, purchases}; the loadout is then a cost-0 modules/list item specialised
        // into a fighter-bay subslot, LAUNCHBAY.md). POLICY: a permanent unlock, so the bundle is owned once bought and never charged again.
        return new(sku.GetString()!,cost,items.EnumerateArray().Select(item=>item.GetProperty("sku").GetString()!).Distinct(StringComparer.Ordinal).ToArray(),
            NativeStoreBundles.LoadoutItems(module).Select(item=>item.Sku).Where(item=>NativeLaunchbay.StoreLoadout(item) is null).Distinct(StringComparer.Ordinal).ToArray());
    }
    private static bool Ids(JsonElement list)=>list.ValueKind==JsonValueKind.Array&&list.GetArrayLength()<=4096
        &&list.EnumerateArray().All(id=>id.ValueKind==JsonValueKind.Number&&id.TryGetUInt64(out _));
}
