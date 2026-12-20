using System.Globalization;
using DangerouslyOffline.Client;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// Technology broker unlocks (testing_tools/living-world/backend/TEST-CHEATS.md). No official techbroker/trade exchange was captured;
/// the wire facts below come from the client (EliteDangerous64.exe 2026.10.23.334925, sha ed5a8f8c...):
/// <list type="bullet">
/// <item>Request (builder 0x14345c7c0, called by the broker screen with its pending recipe id): PUT techbroker/trade with the base query
/// (cmdrId, language) plus <c>&amp;marketId=</c> (the literal <c>Invalid</c> when the client has none) and <c>&amp;recipeId=</c> (int),
/// and an empty body. No recipeJson is sent (that string belongs to another builder).</item>
/// <item>Reply consumer (0x141f04e00): any failure status disconnects the client ("type=4&amp;reason=TechBroker"). On success the body
/// goes to a commander-state component, and when it parses as a JSON object with "cargo" the hold is replaced from it (the shared
/// cargo reader); a missing or unparsable body is still a success. The screen then refreshes and the list shows the unlock.</item>
/// <item>List parser (0x141f410b0): a recipe whose availability is not exactly "available" or "complete" is dropped; "complete" is the
/// unlocked state.</item>
/// </list>
/// Behaviour: PUT techbroker/trade?recipeId looks the recipe up in the staged techbroker/list document (NativeReferenceLibrary) and
/// unlocks it permanently for the commander (NativeProfileLedger.TechBrokerUnlocks, the unlocked module symbols in TechBrokerModules),
/// consuming its ingredients: microresources from the commander's materials, commodities from the current hold (non-mission rows).
/// The unlocked modules are then sold in outfitting at every market with outfitting (NativeShipyardServices.UnlockedOffer), and the
/// recipe's entitlement SKUs (effects[].sku) join the GET user document's sku table (UnlockedSkus, NativeUserXml): the client re-reads
/// GET user after every trade (live v14 order) and, inferred from the v14 run, hides offered tech-broker modules whose SKU the
/// commander does not own. A repeat
/// for an unlocked recipe is answered with the current state and charges nothing. Missing ingredients are refused (409) before any
/// change. The reply is the captured crafting/engineer/craft shape minus the craft fields: {credits, debt, cargo{inventory,
/// lastModified}, microresources}. GET techbroker/list marks unlocked recipes "availability":"complete".
/// <para>TEST POLICY (off by default): EDO_TECHBROKER_PRICE_CREDITS = N (1..1,000,000,000) makes every unlock cost N credits instead of
/// its ingredients, and techbroker/list shows every recipe without ingredients (the recipe shape has no credit field).</para>
/// <para>TEST POLICY (off by default, only together with the price policy): EDO_TECHBROKER_STORE_MODULES=1 additionally stores every
/// module the recipe unlocks (one per listed size/class) at the docked market, like a module stored from outfitting
/// (NativeShipyardServices.StoreGranted), with values adding up to N. A recipe without a full set of local module identities (fighters,
/// unknown symbols) is unlocked without storing anything; no module id is invented.</para>
/// </summary>
internal static class NativeTechBrokerServices
{
    internal const string List="/2.0/elite/techbroker/list",Trade="/2.0/elite/techbroker/trade",PriceVariable="EDO_TECHBROKER_PRICE_CREDITS",
        StoreVariable="EDO_TECHBROKER_STORE_MODULES",Complete="complete";
    internal const long MaximumPrice=1_000_000_000;
    private const int MaximumUnlocks=4096,MaximumModules=64,MaximumIngredients=64,MaximumQuantity=100_000;
    private static readonly JsonSerializerOptions Output=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};

    /// <summary>The configured test price, or null (policy off). An invalid value is logged and leaves the policy off.</summary>
    internal static long? PriceFromEnvironment()=>ParsePrice(Environment.GetEnvironmentVariable(PriceVariable));
    internal static long? ParsePrice(string? text)
    {
        if(string.IsNullOrWhiteSpace(text))return null;
        if(long.TryParse(text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value is >=1 and <=MaximumPrice)return value;
        OfflineDiagnostics.Current?.Write("warning","techbroker","price.invalid",$"{PriceVariable} is invalid; the technology broker keeps its material prices.");
        return null;
    }
    /// <summary>The store-into-storage test policy: exactly "1" enables it.</summary>
    internal static bool StoreFromEnvironment()=>Environment.GetEnvironmentVariable(StoreVariable)?.Trim()=="1";

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        long? price,Func<string,NativeDataReply?> reference,Func<NativeReferencePrices?>? prices=null,Func<NativeModuleCatalogue?>? moduleCatalogue=null,
        bool storeModules=false)
    {
        if(path is not(List or Trade))return null;
        if(path==List)
        {
            // Without the price policy or any unlock the staged document is served unchanged by the ordinary reference route.
            if(price is null&&account.NativeProfile.TechBrokerUnlocks.Count==0||reference(List) is not {} document)return null;
            NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
            return new(200,Rewrite(document.Payload,price is not null,account.NativeProfile.TechBrokerUnlocks).ToJsonString(Output));
        }
        // The client sends an empty body; any body is ignored (the request carries everything in its query).
        NativeProfileData.Verb(method,"PUT");NativeProfileData.OwnCommander(account,query);NativeCombatServices.RequireAlive(account);
        var save=Current(account);
        var market=Market(save,query);
        var id=RecipeId(query);
        var catalogue=reference(List) is {} staged?Parse(staged.Payload):throw new NativeDataException(409,"No technology broker recipes are staged locally.");
        var recipe=catalogue["techBroker"]?["recipes"]?.AsArray().OfType<JsonObject>().FirstOrDefault(value=>value["_id"] is JsonValue key&&key.TryGetValue<int>(out var number)&&number==id)
            ??throw new NativeDataException(404,"No technology broker recipe has that identity.");
        var profile=account.NativeProfile;
        // Idempotent: an unlocked recipe is answered with the current state and charges nothing (a client retry never pays twice).
        if(profile.TechBrokerUnlocks.Contains(id))return Reply(account);
        if(profile.TechBrokerUnlocks.Count>=MaximumUnlocks)throw new NativeDataException(409,"The local technology broker ledger is full.");
        var unlocked=UnlockedModules(recipe);
        var modules=profile.TechBrokerModules.Concat(unlocked).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if(modules.Count>MaximumUnlocks)throw new NativeDataException(409,"The local technology broker ledger is full.");
        NativeCommanderSave next;
        if(price is {} cost)
        {
            next=save with{Snapshot=save.Snapshot with{Credits=Settle(save.Snapshot.Credits,cost,save.Snapshot.Credits-cost)}};
            // Resolve every module before anything is stored: a recipe without a full identity set is unlocked without storing.
            if(storeModules&&market is {} here&&Storable(save,unlocked,prices?.Invoke()) is {} granted)
            {
                var share=cost/granted.Count;
                next=NativeShipyardServices.StoreGranted(next,
                    granted.Select((module,index)=>(module,(ulong)(index==0?cost-share*(granted.Count-1):share))).ToArray(),here,moduleCatalogue?.Invoke());
            }
        }
        else next=Consume(save,Ingredients(recipe));
        Commit(account,next);
        // The ledger changes only after the save commit succeeded; the enclosing StateStore transaction persists both.
        profile.TechBrokerUnlocks.Add(id);
        profile.TechBrokerModules=modules;
        return Reply(account);
    }

    /// <summary>Captured crafting/engineer/craft reply members the broker consumer reads: credits, debt, cargo{inventory,lastModified}, microresources.</summary>
    private static NativeDataReply Reply(AccountState account)
    {
        var save=Current(account);
        JsonNode cargo;
        using(var inventory=NativeMarketServices.Inventory(account))cargo=JsonNode.Parse(inventory.RootElement.GetRawText())!;
        return new(200,new JsonObject
        {
            ["credits"]=save.Snapshot.Credits,["debt"]=save.Profile.Debt,
            ["cargo"]=new JsonObject{["inventory"]=cargo,["lastModified"]=new JsonObject{["sec"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),["ms"]=0}},
            ["microresources"]=NativeMaterials.Document(save.Materials)
        }.ToJsonString(Output));
    }

    /// <summary>The docked market. marketId must match it when numeric; the client's literal "Invalid" (no id known) is accepted.</summary>
    private static ulong? Market(NativeCommanderSave save,IReadOnlyDictionary<string,string> query)
    {
        var known=query.TryGetValue("marketId",out var text)&&text!="Invalid";
        if(known)RequireDocked(save,query);
        return DockedMarket(save)??(known?ULong(query,"marketId"):null);
    }
    internal static int RecipeId(IReadOnlyDictionary<string,string> query)=>
        int.TryParse(NativeProfileData.Field(query,"recipeId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id)?id
            :throw new NativeDataException(400,"Invalid native field: recipeId");

    private sealed record UnlockCache(string Payload,IReadOnlyList<string> Symbols);
    /// <summary>One immutable reference, swapped whole: a reader sees a payload with its own symbols, never a mix.</summary>
    private static volatile UnlockCache? everyUnlock;
    /// <summary>
    /// Every module symbol any recipe of the staged techbroker/list unlocks (the shipyard contract catalogue's "broker unlock" set, CARRIER-CONTRACTS.md);
    /// empty without the document or when it is unreadable. Cached per document payload.
    /// </summary>
    internal static IReadOnlyList<string> EveryUnlockedModule(Func<string,NativeDataReply?> reference)
    {
        if(reference(List) is not {Status:200} document)return [];
        if(everyUnlock is {} cached&&ReferenceEquals(cached.Payload,document.Payload))return cached.Symbols;
        IReadOnlyList<string> symbols;
        try
        {
            symbols=Parse(document.Payload)["techBroker"]?["recipes"] is JsonArray recipes
                ?recipes.OfType<JsonObject>().SelectMany(recipe=>UnlockedModules(recipe)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray():[];
        }
        catch(Exception error) when(error is JsonException or InvalidDataException or InvalidOperationException or NativeDataException){symbols=[];}
        everyUnlock=new(document.Payload,symbols);
        return symbols;
    }

    private static IReadOnlyList<string> UnlockedModules(JsonObject recipe)
    {
        var names=recipe["unlockedModules"] is JsonArray values
            ?values.Select(value=>value is JsonValue text&&text.TryGetValue<string>(out var name)?name:"").Where(name=>name.Length is >0 and <=160).ToArray():[];
        return names.Length<=MaximumModules?names:throw new NativeDataException(409,"This technology broker recipe exceeds its local bound.");
    }

    internal sealed record Ingredient(string Name,uint? Microresource,uint? Commodity,int Quantity);
    /// <summary>Recipe ingredients: {qty, name, microresource|commodity}. An unrecognised entry refuses the recipe (409); nothing is guessed.</summary>
    internal static IReadOnlyList<Ingredient> Ingredients(JsonObject recipe)
    {
        if(recipe["ingredients"] is not JsonArray values)return [];
        if(values.Count>MaximumIngredients)throw new NativeDataException(409,"This technology broker recipe exceeds its local bound.");
        var found=new List<Ingredient>();
        foreach(var value in values)
        {
            if(value is not JsonObject item||item["qty"] is not JsonValue qty||!qty.TryGetValue<int>(out var quantity)||quantity is <=0 or >MaximumQuantity
                ||item["name"] is not JsonValue nameValue||!nameValue.TryGetValue<string>(out var name)||string.IsNullOrEmpty(name))
                throw new NativeDataException(409,"A technology broker ingredient is not understood locally.");
            uint? Id(string member)=>item[member] is JsonValue key&&key.TryGetValue<uint>(out var number)&&number!=0?number:null;
            var microresource=Id("microresource");var commodity=Id("commodity");
            if(microresource is null==commodity is null)throw new NativeDataException(409,"A technology broker ingredient is not understood locally.");
            found.Add(new(name,microresource,commodity,quantity));
        }
        return found;
    }

    /// <summary>
    /// Removes the ingredients: microresources by id from the commander's materials, commodities by symbol (case-insensitive) from the
    /// current hold's non-mission rows, each row's value reduced pro rata. Any shortfall refuses the whole unlock (409).
    /// </summary>
    internal static NativeCommanderSave Consume(NativeCommanderSave save,IReadOnlyList<Ingredient> ingredients)
    {
        var materials=save.Materials.ToList();
        var ship=CurrentShip(save);var cargo=ship.Cargo.ToList();
        foreach(var ingredient in ingredients)
        {
            if(ingredient.Microresource is {} id)
            {
                var index=materials.FindIndex(row=>row.Id==id);
                if(index<0||materials[index].Quantity<ingredient.Quantity)throw new NativeDataException(409,"Insufficient materials for this technology broker recipe.");
                materials[index]=materials[index] with{Quantity=materials[index].Quantity-ingredient.Quantity};
                continue;
            }
            bool Matches(NativeCargoSnapshot row)=>!NativeCargoDocuments.IsMission(row)&&string.Equals(row.Commodity,ingredient.Name,StringComparison.OrdinalIgnoreCase);
            if(cargo.Where(Matches).Sum(row=>(long)row.Quantity)<ingredient.Quantity)throw new NativeDataException(409,"Insufficient cargo for this technology broker recipe.");
            var remaining=(uint)ingredient.Quantity;
            for(var index=0;index<cargo.Count&&remaining>0;)
            {
                var row=cargo[index];
                if(!Matches(row)){index++;continue;}
                var taken=Math.Min(row.Quantity,remaining);remaining-=taken;
                var left=row.Quantity-taken;
                if(left==0){cargo.RemoveAt(index);continue;}
                cargo[index]=row with{Quantity=left,TotalValue=checked((long)((Int128)row.TotalValue*left/row.Quantity))};
                index++;
            }
        }
        var vessels=save.Snapshot.Vessels.Select(value=>value.Id==ship.Id?value with{Cargo=cargo.ToArray()}:value).ToArray();
        return save with{Materials=materials,Snapshot=save.Snapshot with{Vessels=vessels}};
    }

    /// <summary>
    /// The official identities of a recipe's unlocked modules for the store policy, in recipe order; null when the recipe has no module,
    /// a non-module unlock (only hpt_/int_ symbols are ship modules; fighters are not) or any module without a local identity.
    /// </summary>
    internal static IReadOnlyList<NativeModuleDefinition>? Storable(NativeCommanderSave save,IReadOnlyList<string> unlocked,NativeReferencePrices? prices)
    {
        if(unlocked.Count==0)return null;
        var found=new List<NativeModuleDefinition>();
        foreach(var name in unlocked)
        {
            if(!name.StartsWith("hpt_",StringComparison.OrdinalIgnoreCase)&&!name.StartsWith("int_",StringComparison.OrdinalIgnoreCase))return null;
            if(NativeShipyardServices.Identify(save.Catalogue,prices,name) is not {} definition)return null;
            if(found.All(value=>value.Id!=definition.Id))found.Add(definition);
        }
        return found;
    }

    /// <summary>
    /// The entitlement SKUs the commander's unlocks grant, for the GET user document's sku table: every unlocked recipe's
    /// <c>effects[].sku</c> in the staged techbroker/list (captured: each recipe carries exactly one, e.g. the FSD booster recipe
    /// ELITE_HORIZONS_V_GUARDIAN_FSDBOOSTER), distinct and in recipe order. The client re-reads GET user after every PUT
    /// techbroker/trade; outfitting showed none of the offered unlocked modules while this table was empty (v14, inferred SKU gate;
    /// the official user body is withheld from every capture). Nothing is read without an unlock; an absent or
    /// unreadable document, a recipe without effects and an invalid SKU grant nothing (the user document must never fail login).
    /// </summary>
    internal static IReadOnlyList<string> UnlockedSkus(AccountState account,Func<string,NativeDataReply?> reference)
    {
        var unlocked=account.NativeProfile.TechBrokerUnlocks;
        if(unlocked.Count==0||reference(List) is not {Status:200} document)return [];
        try{return Skus(Parse(document.Payload),unlocked);}
        catch(Exception error) when(error is JsonException or InvalidDataException or InvalidOperationException)
        {
            OfflineDiagnostics.Current?.Write("warning","techbroker","skus.unreadable","The staged technology broker document is unreadable; no unlock SKU is granted.");
            return [];
        }
    }
    internal static IReadOnlyList<string> Skus(JsonObject catalogue,IReadOnlyCollection<int> unlocked)
    {
        var found=new List<string>();
        if(catalogue["techBroker"]?["recipes"] is not JsonArray recipes)return found;
        foreach(var recipe in recipes.OfType<JsonObject>())
        {
            if(recipe["_id"] is not JsonValue key||!key.TryGetValue<int>(out var id)||!unlocked.Contains(id)||recipe["effects"] is not JsonArray effects)continue;
            foreach(var effect in effects.Take(MaximumModules).OfType<JsonObject>())
                if(effect["sku"] is JsonValue value&&value.TryGetValue<string>(out var sku)&&NativeStoreServices.ValidSku(sku)
                    &&!found.Contains(sku,StringComparer.Ordinal)&&found.Count<MaximumUnlocks)found.Add(sku);
        }
        return found;
    }

    private static JsonObject Parse(string payload)=>JsonNode.Parse(payload) as JsonObject??throw new InvalidDataException("The technology broker document is not an object.");
    /// <summary>
    /// The reference document with unlocked recipes marked "availability":"complete" (the client's unlocked state) and, under the price
    /// policy, every recipe's ingredients emptied (the test price replaces them).
    /// </summary>
    internal static JsonObject Rewrite(string payload,bool emptyIngredients,IReadOnlyCollection<int> unlocked)
    {
        var root=Parse(payload);
        if(root["techBroker"]?["recipes"] is JsonArray recipes)
            foreach(var recipe in recipes.OfType<JsonObject>())
            {
                if(emptyIngredients)recipe["ingredients"]=new JsonArray();
                if(recipe["_id"] is JsonValue key&&key.TryGetValue<int>(out var id)&&unlocked.Contains(id))recipe["availability"]=Complete;
            }
        return root;
    }
}
