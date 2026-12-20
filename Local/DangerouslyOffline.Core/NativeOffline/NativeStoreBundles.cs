using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace DangerouslyOffline.Core;

/// <summary>
/// ARX ready-made ships (store bundles), testing_tools/living-world/backend/TEST-CHEATS.md "ARX ship bundles".
/// <list type="bullet">
/// <item>EVIDENCE (full-20261029-213852 and full-20261025-194220-0a8ea3): the ship store is GET shipyard/livery/featured?storeType=2; a
/// bundle is a featured module whose itemslist holds its cosmetics plus one item per ship with module_type_category "loadout" (sku
/// *_LOADOUT_00N, server_id = the loadout id, item_name = the hull symbol). The order is the ordinary PUT shipyard/livery/order.</item>
/// <item>EVIDENCE: GET resources/loadouts (captured verbatim in 8 sessions, 1,004,307 bytes) defines every loadout: sku → {id, name (hull),
/// loadoutTemplate, ship, itemList{slot → {module{id, name, ammo?, modifiers?, recipe*}}}, locStrings, receipt}.</item>
/// <item>EVIDENCE (full-20261025-203347, full-20261026-230732): shipyard/ships/list lists each bought, unredeemed loadout under
/// &lt;bundles&gt;&lt;ship&gt;{id, name, variant, sku, modules, fixedModules}; PUT shipyard/bundles/redeem?bundleId=&lt;loadout id&gt;&amp;marketId
/// answers {"ship":{...}}: a new ship stored at the redeeming market (not made current), value/saleValue/excess 0, the loadout's
/// modules; the entry then leaves &lt;bundles&gt;.</item>
/// </list>
/// This class reads the staged definitions only; the ledger (<see cref="NativeArxLedger.Bundles"/>) and the ship factory
/// (NativeShipyardServices.BuildBundle) own the rest.
/// </summary>
internal static class NativeStoreBundles
{
    internal const string Loadouts="/2.0/elite/resources/loadouts";
    /// <summary>Reference key of the staged ship-store front page (GET shipyard/livery/featured?storeType=2). Not a client route.</summary>
    internal const string FeaturedBundles="/edo/store/featured-bundles";
    internal const string LoadoutCategory="loadout";
    private const int MaximumLoadouts=1024,MaximumSlots=128,MaximumModifiers=64;

    /// <summary>One fitted module of a loadout: slot, official identity, ammunition and pre-applied engineering (all as listed).</summary>
    internal sealed record LoadoutModule(string Slot,uint Id,string Name,NativeModuleAmmo? Ammo,NativeModuleEngineering? Engineering);
    /// <summary>
    /// A deliverable loadout: sku, loadout id (the bundleId of redeem), hull symbol, variant (loadoutTemplate) and the fitted modules.
    /// <see cref="Stock"/> marks the LOCAL POLICY fallback (no staged resources/loadouts entry): the hull with its stock fit.
    /// </summary>
    internal sealed record Loadout(string Sku,uint Id,string Hull,string Variant,IReadOnlyList<LoadoutModule> Modules,bool Stock=false);

    private sealed record LoadoutIndex(Dictionary<string,Loadout> Items);
    private static readonly ConditionalWeakTable<string,LoadoutIndex> Parsed=new();
    private static readonly ConditionalWeakTable<string,LoadoutIndex> FeaturedItems=new();

    /// <summary>
    /// The loadout behind store sku <paramref name="sku"/>: the staged resources/loadouts entry; without one, the ship-store loadout
    /// item (server_id, item_name = hull) as a stock fit (LOCAL POLICY); null when neither document names it.
    /// </summary>
    internal static Loadout? Resolve(Func<string,NativeDataReply?> reference,string sku)
    {
        if(reference(Loadouts) is {} staged&&LoadoutsOf(staged.Payload).TryGetValue(sku,out var loadout))return loadout;
        foreach(var key in new[]{FeaturedBundles,NativeStoreServices.Featured})
            if(reference(key) is {} featured&&StockOf(featured.Payload).TryGetValue(sku,out var stock))return stock;
        return null;
    }

    internal static Dictionary<string,Loadout> LoadoutsOf(string payload)=>Parsed.GetValue(payload,value=>
    {
        using var document=JsonDocument.Parse(value);
        return new LoadoutIndex(ParseLoadouts(document.RootElement));
    }).Items;

    /// <summary>
    /// Validates the staged resources/loadouts document (captured shape) and indexes it by sku. Each entry needs a numeric string id
    /// (the loadout id), a hull name, a loadoutTemplate and an itemList whose entries name valid slots with module{id, name}. A malformed
    /// document disables the whole reference snapshot (NativeReferenceLibrary), as for the other staged definitions.
    /// </summary>
    internal static Dictionary<string,Loadout> ParseLoadouts(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid local loadout definitions.");
        var loadouts=new Dictionary<string,Loadout>(StringComparer.Ordinal);var ids=new HashSet<uint>();
        foreach(var entry in root.EnumerateObject())
        {
            var value=entry.Value;
            if(loadouts.Count>=MaximumLoadouts||!NativeStoreServices.ValidSku(entry.Name)||value.ValueKind!=JsonValueKind.Object
                ||!value.TryGetProperty("id",out var idElement)||idElement.ValueKind!=JsonValueKind.String
                ||!uint.TryParse(idElement.GetString(),NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0||!ids.Add(id)
                ||!value.TryGetProperty("name",out var hull)||hull.ValueKind!=JsonValueKind.String||!Symbol(hull.GetString())
                ||!value.TryGetProperty("loadoutTemplate",out var template)||template.ValueKind!=JsonValueKind.String||!Symbol(template.GetString())
                ||!value.TryGetProperty("itemList",out var items)||items.ValueKind!=JsonValueKind.Object)
                throw new InvalidDataException("Invalid local loadout definition.");
            var modules=new List<LoadoutModule>();
            foreach(var item in items.EnumerateObject())
            {
                if(modules.Count>=MaximumSlots||!Symbol(item.Name)||item.Value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid local loadout slot.");
                if(!item.Value.TryGetProperty("module",out var module)||module.ValueKind==JsonValueKind.Null)continue; // an empty slot
                modules.Add(Module(item.Name,module));
            }
            if(modules.Select(module=>module.Slot).Distinct(StringComparer.Ordinal).Count()!=modules.Count)throw new InvalidDataException("Invalid local loadout slot.");
            // A repeated sku (JsonDocument keeps duplicate names) is a malformed document, never an ArgumentException.
            if(!loadouts.TryAdd(entry.Name,new(entry.Name,id,hull.GetString()!,template.GetString()!,modules)))throw new InvalidDataException("Duplicate local loadout definition.");
        }
        return loadouts;
    }
    private static LoadoutModule Module(string slot,JsonElement module)
    {
        if(module.ValueKind!=JsonValueKind.Object||!module.TryGetProperty("id",out var idElement)||idElement.ValueKind!=JsonValueKind.Number
            ||!idElement.TryGetUInt32(out var id)||id==0||!module.TryGetProperty("name",out var name)||name.ValueKind!=JsonValueKind.String||!Symbol(name.GetString()))
            throw new InvalidDataException("Invalid local loadout module.");
        NativeModuleAmmo? ammo=null;
        if(module.TryGetProperty("ammo",out var ammoElement))
        {
            // Captured: 5 of 216 loadout ammunition blocks (Int_MiningRigDeployment) carry "hopper":null; a null count reads 0.
            static bool Count(JsonElement block,string name,out uint value)
            {
                value=0;
                return block.TryGetProperty(name,out var element)&&(element.ValueKind==JsonValueKind.Null||element.ValueKind==JsonValueKind.Number&&element.TryGetUInt32(out value));
            }
            if(ammoElement.ValueKind!=JsonValueKind.Object||!Count(ammoElement,"clip",out var clipValue)||!Count(ammoElement,"hopper",out var hopperValue))
                throw new InvalidDataException("Invalid local loadout ammunition.");
            ammo=new(clipValue,hopperValue);
        }
        NativeModuleEngineering? engineering=null;
        if(module.TryGetProperty("modifiers",out var blueprint))
        {
            try
            {
                var applied=blueprint.GetProperty("modifiers");
                if(applied.ValueKind!=JsonValueKind.Array||applied.GetArrayLength()>MaximumModifiers)throw new InvalidDataException("Invalid local loadout engineering.");
                engineering=new()
                {
                    RecipeId=blueprint.GetProperty("recipeID").GetUInt32(),EngineerId=blueprint.GetProperty("engineerID").GetUInt32(),
                    // 2 of the 75 captured engineered loadout modules carry the legacy blueprint form {id, engineerID, recipeID, slotIndex,
                    // moduleTags, modifiers, legacy:true} without progress. INFERRED: a legacy blueprint is complete at its level (progress 1).
                    Progress=blueprint.TryGetProperty("progress",out var progress)?progress.GetDouble():1,RecipeName=module.GetProperty("recipeName").GetString()!,
                    RecipeLevel=module.GetProperty("recipeLevel").GetUInt32(),RecipeVersion=module.GetProperty("recipeVersion").GetUInt32(),
                    // craftCount is absent on 2 of the 75 captured engineered loadout modules: absent reads 0.
                    CraftCount=module.TryGetProperty("craftCount",out var crafts)?crafts.GetUInt32():0,
                    Modifiers=applied.EnumerateArray().Select(entry=>new NativeModuleModifier(entry.GetProperty("name").GetString()!,
                        entry.GetProperty("value").GetDouble(),entry.GetProperty("type").GetUInt32())).ToArray()
                };
                engineering.Validate();
            }
            catch(Exception error) when(error is KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
            {
                throw new InvalidDataException("Invalid local loadout engineering.",error);
            }
        }
        return new(slot,id,name.GetString()!,ammo,engineering);
    }
    /// <summary>LOCAL POLICY fallback: every loadout item (module_type_category "loadout") of a staged featured page, as a stock-fit loadout.</summary>
    private static Dictionary<string,Loadout> StockOf(string payload)=>FeaturedItems.GetValue(payload,value=>
    {
        var items=new Dictionary<string,Loadout>(StringComparer.Ordinal);
        using var document=JsonDocument.Parse(value);
        foreach(var section in document.RootElement.EnumerateObject())
        {
            if(section.Value.ValueKind!=JsonValueKind.Object||!section.Value.TryGetProperty("modules",out var modules)||modules.ValueKind!=JsonValueKind.Array)continue;
            foreach(var module in modules.EnumerateArray())
                foreach(var item in LoadoutItems(module))
                    items.TryAdd(item.Sku,new(item.Sku,item.Id,item.Hull,"",[],Stock:true));
        }
        return new LoadoutIndex(items);
    }).Items;
    /// <summary>The loadout items of a store module: itemslist entries with module_type_category "loadout", a valid sku, server_id and hull.</summary>
    internal static IEnumerable<(string Sku,uint Id,string Hull)> LoadoutItems(JsonElement module)
    {
        if(module.ValueKind!=JsonValueKind.Object||!module.TryGetProperty("itemslist",out var list)||list.ValueKind!=JsonValueKind.Array)yield break;
        foreach(var item in list.EnumerateArray())
            if(item.ValueKind==JsonValueKind.Object&&item.TryGetProperty("module_type_category",out var category)&&category.ValueKind==JsonValueKind.String
                &&category.GetString()==LoadoutCategory&&item.TryGetProperty("sku",out var sku)&&sku.ValueKind==JsonValueKind.String&&NativeStoreServices.ValidSku(sku.GetString()!)
                &&item.TryGetProperty("server_id",out var id)&&id.ValueKind==JsonValueKind.Number&&id.TryGetUInt32(out var serverId)&&serverId!=0
                &&item.TryGetProperty("item_name",out var hull)&&hull.ValueKind==JsonValueKind.String&&Symbol(hull.GetString()))
                yield return (sku.GetString()!,serverId,hull.GetString()!);
    }
    private static bool Symbol(string? value)=>value is {Length:>0 and <=128}&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-');
}
