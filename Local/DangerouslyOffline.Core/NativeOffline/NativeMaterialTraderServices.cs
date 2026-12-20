using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Material trader (GET materialtrader/list, PUT materialtrader/trade), stable host only. Official evidence: full-20261029-213852,
/// Kepler Gateway (Kruger 60, marketId 3228884736, an "encoded" trader), 19:46–19:53 UTC:
/// <list type="bullet">
/// <item>list?marketId → <c>{"materialTrader":{"type","recipes":[{subtype, order, uprate 6, downrate 3, siderate 6, grade1..grade5:{id,
/// capacity}}]},"microresources":{"inventory":{...}},"powerMultipliers":{"upRate":1,"downRate":1}}</c>; recipes sorted by subtype; the
/// inventory member has no "discovered". A list after a trade adds <c>"undoToken"</c> with the last trade as strings.</item>
/// <item>trade?marketId,buyingId,sellingId,boughtQty,soldQty,soldFinalQty,leastEfficient=0 (empty body) →
/// <c>{"undoTokenCreated":{sell_resource_id, sell_qty, buy_resource_id, buy_qty},"inventory":{...}}</c>. soldFinalQty is the selling stack
/// after the trade. Six trades confirm the multiplicative rates: one grade up costs 6 of the lower grade, one grade down gives 3, another
/// subtype costs ×6 (e.g. 36 G4 → 1 G5 of another subtype; 4 G2 → 2 G1 of another subtype).</item>
/// </list>
/// Recipes: which materials each trader type deals in is captured (resources/microresources "tradedAt": raw 28, manufactured 50, encoded 30).
/// Encoded subtypes and their order are captured. Manufactured groups follow the catalogue id layout exactly like encoded (id = first +
/// (grade-1) × subtypes + order-1; grade capacities 300/250/200/150/100); their subtype names are LOCAL POLICY. Raw groups (7 × 4 grades,
/// capacities 300/250/200/150) and their names are LOCAL POLICY (game knowledge, not captured). The trader type comes from the market's
/// primary economy (EconomyMappers.MaterialTraderType) and only markets whose pack services list "Material Trader" have one.
/// <para>LOCAL POLICY: the last trade is kept as the undo token of its market (served by list); an exact reversal of it at that market is
/// accepted without the rate check and clears it (no undo route exists in the client strings, so how the client undoes is unknown). The
/// soldFinalQty is the replay key: a retry of the last committed trade changes nothing; a soldFinalQty that differs from the server
/// stack is logged and the server delta applied (as commander/microresources/collect does).</para>
/// </summary>
internal static class NativeMaterialTraderServices
{
    internal const string List="/2.0/elite/materialtrader/list",Trade="/2.0/elite/materialtrader/trade";
    internal const int UpRate=6,DownRate=3,SideRate=6,MaximumQuantity=1000,MaximumSold=100_000;
    internal sealed record Recipe(string Subtype,int Order,IReadOnlyList<uint> Grades);

    /// <summary>Encoded: captured (subtype, order, grade ids).</summary>
    private static readonly string[] EncodedSubtypes=["encoded_firmware","encoded_encryptedfiles","encoded_dataarchives","encoded_wakescans","encoded_emissiondata","encoded_shielddata"];
    /// <summary>Manufactured: the id layout is the catalogue's; the names are LOCAL POLICY (offset 0 GridResistors .. 9 ChemicalStorageUnits).</summary>
    private static readonly string[] ManufacturedSubtypes=["manufactured_capacitors","manufactured_crystals","manufactured_thermic","manufactured_conductive",
        "manufactured_mechanical","manufactured_heat","manufactured_shielding","manufactured_composite","manufactured_alloys","manufactured_chemical"];
    /// <summary>Raw: LOCAL POLICY grouping (grades 1..4): carbon, phosphorus, sulphur, iron, nickel, rhenium and lead families.</summary>
    private static readonly uint[][] RawGroups=
    [
        [128672322,128672328,128672334,128672337],  // Carbon, Vanadium, Niobium, Yttrium
        [128672324,128672327,128672333,128672340],  // Phosphorus, Chromium, Molybdenum, Technetium
        [128672323,128672325,128672330,128672341],  // Sulphur, Manganese, Cadmium, Ruthenium
        [128672318,128672321,128672320,128672326],  // Iron, Zinc, Tin, Selenium
        [128672319,128672329,128672331,128672338],  // Nickel, Germanium, Tungsten, Tellurium
        [128837857,128672332,128672336,128672339],  // Rhenium, Arsenic, Mercury, Polonium
        [128850245,128672335,128850246,128672342],  // Lead, Zirconium, Boron, Antimony
    ];
    internal static readonly IReadOnlyDictionary<string,Recipe[]> Recipes=new Dictionary<string,Recipe[]>(StringComparer.Ordinal)
    {
        ["encoded"]=Layout(EncodedSubtypes,128681610),
        ["manufactured"]=Layout(ManufacturedSubtypes,128673877),
        ["raw"]=RawGroups.Select((ids,index)=>new Recipe("raw_category"+(index+1).ToString(CultureInfo.InvariantCulture),index+1,ids)).ToArray(),
    };
    private static Recipe[] Layout(string[] subtypes,uint first)=>subtypes.Select((subtype,index)=>new Recipe(subtype,index+1,
        Enumerable.Range(0,5).Select(grade=>first+(uint)(grade*subtypes.Length+index)).ToArray())).ToArray();

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<ulong,ulong,EconomyMarket?> market,IReadOnlyList<NativeMaterialStack>? catalogue=null)
    {
        if(path is not(List or Trade))return null;
        NativeProfileData.OwnCommander(account,query);
        NativeProfileData.NoBody(body);
        catalogue??=BundledData.NativeMaterials;
        var save=NativeStationModel.Current(account);
        var marketId=NativeStationModel.ULong(query,"marketId");
        if(path==List)
        {
            NativeProfileData.Verb(method,"GET");
            NativeStationModel.RequireDocked(save,query);
            var listed=Trader(save,marketId,market);
            var rows=NativeMicroresourceServices.Rows(save.Materials,catalogue);
            var reply=new JsonObject
            {
                ["materialTrader"]=new JsonObject{["type"]=listed,["recipes"]=RecipeDocument(listed,rows)},
                ["microresources"]=new JsonObject{["inventory"]=Inventory(rows)},
                ["powerMultipliers"]=new JsonObject{["upRate"]=1,["downRate"]=1},
            };
            if(account.NativeMaterialTrader.Undo is {} token&&token.MarketId==marketId)
                reply["undoToken"]=new JsonObject{["sell_resource_id"]=Text(token.SellId),["sell_qty"]=Text(token.SellQuantity),
                    ["buy_resource_id"]=Text(token.BuyId),["buy_qty"]=Text(token.BuyQuantity)};
            return NativeDataReply.Json(reply);
        }
        NativeProfileData.Verb(method,"PUT");
        var buyId=Id(query,"buyingId");var sellId=Id(query,"sellingId");
        var bought=(int)NativeStationModel.Long(query,"boughtQty",1,MaximumQuantity);
        var sold=(int)NativeStationModel.Long(query,"soldQty",1,MaximumSold);
        var final=(int)NativeStationModel.Long(query,"soldFinalQty",0,MaximumQuantity);
        if(query.TryGetValue("leastEfficient",out var least)&&least is not("0" or "1"))throw new NativeDataException(400,"Invalid native field: leastEfficient");
        if(buyId==sellId)throw new NativeDataException(400,"A material trade needs two different materials.");
        NativeCombatServices.RequireAlive(account);
        NativeStationModel.RequireDockedAt(save,marketId);
        var type=Trader(save,marketId,market);
        var buy=Find(type,buyId)??throw new NativeDataException(409,"This trader does not deal in the requested material.");
        var sell=Find(type,sellId)??throw new NativeDataException(409,"This trader does not take the offered material.");
        var materials=NativeMicroresourceServices.Rows(save.Materials,catalogue);
        var buyIndex=materials.FindIndex(row=>row.Id==buyId);var sellIndex=materials.FindIndex(row=>row.Id==sellId);
        if(buyIndex<0||sellIndex<0)throw new NativeDataException(409,"The material is not in the local catalogue.");
        var ledger=account.NativeMaterialTrader;
        var created=new NativeMaterialTradeToken{MarketId=marketId,SellId=sellId,SellQuantity=sold,BuyId=buyId,BuyQuantity=bought};
        // A retry of the committed trade (its reply was lost): the stack already holds soldFinalQty and the token names this trade.
        if(ledger.Undo is {} last&&last.Same(created)&&materials[sellIndex].Quantity==final)return TradeReply(created,materials);
        var reversal=ledger.Undo is {} undo&&undo.MarketId==marketId&&undo.SellId==buyId&&undo.BuyId==sellId&&undo.SellQuantity==bought&&undo.BuyQuantity==sold;
        if(!reversal&&!Fair(buy,sell,bought,sold))throw new NativeDataException(409,"The quantities do not match the trader's rates.");
        if(materials[sellIndex].Quantity<sold)throw new NativeDataException(409,"Insufficient materials for this trade.");
        if(materials[buyIndex].Quantity+bought>materials[buyIndex].Capacity)throw new NativeDataException(409,"The bought material would exceed its capacity.");
        if(materials[sellIndex].Quantity-sold!=final)
            OfflineDiagnostics.Current?.Write("warning","materialtrader","trade.diverged","Material total differs from the server inventory; the server total is kept.",
                new Dictionary<string,string?>{["resourceId"]=sellId.ToString(CultureInfo.InvariantCulture)});
        materials[sellIndex]=materials[sellIndex] with{Quantity=materials[sellIndex].Quantity-sold};
        materials[buyIndex]=materials[buyIndex] with{Quantity=materials[buyIndex].Quantity+bought};
        NativeStationModel.Commit(account,save with{Materials=materials});
        // The ledger changes only after the save commit succeeded; the enclosing StateStore transaction persists both.
        ledger.Undo=reversal?null:created;
        return TradeReply(created,NativeMicroresourceServices.Rows(NativeStationModel.Current(account).Materials,catalogue));
    }

    /// <summary>
    /// The captured rate rule: with d = buying grade − selling grade, sold × 3^max(0,−d) = bought × 6^max(0,d) × (6 when the subtypes differ).
    /// </summary>
    internal static bool Fair((Recipe Recipe,int Grade) buy,(Recipe Recipe,int Grade) sell,long bought,long sold)
    {
        var difference=buy.Grade-sell.Grade;
        var given=sold*Power(DownRate,Math.Max(0,-difference));
        var taken=bought*Power(UpRate,Math.Max(0,difference))*(buy.Recipe.Subtype==sell.Recipe.Subtype?1:SideRate);
        return given==taken;
    }
    private static long Power(int value,int exponent){long result=1;for(var i=0;i<exponent;i++)result*=value;return result;}
    internal static (Recipe Recipe,int Grade)? Find(string type,uint id)
    {
        foreach(var recipe in Recipes[type])
            for(var grade=0;grade<recipe.Grades.Count;grade++)
                if(recipe.Grades[grade]==id)return (recipe,grade+1);
        return null;
    }
    /// <summary>The docked market's trader type; 404 when the pack market has no material trader (or is unknown).</summary>
    private static string Trader(NativeCommanderSave save,ulong marketId,Func<ulong,ulong,EconomyMarket?> market)=>
        market(save.Profile.CurrentSystem,marketId) is {} found&&found.HasService("Material Trader")
            ?EconomyMappers.MaterialTraderType(found):throw new NativeDataException(404,"No material trader at this market.");
    private static JsonArray RecipeDocument(string type,IReadOnlyList<NativeMaterialStack> rows)
    {
        var recipes=new JsonArray();
        foreach(var recipe in Recipes[type].OrderBy(value=>value.Subtype,StringComparer.Ordinal))
        {
            var item=new JsonObject{["subtype"]=recipe.Subtype,["order"]=recipe.Order,["uprate"]=UpRate,["downrate"]=DownRate,["siderate"]=SideRate};
            for(var grade=0;grade<recipe.Grades.Count;grade++)
            {
                var id=recipe.Grades[grade];
                // A material absent from the catalogue has no known capacity; its grade is omitted rather than invented.
                if(rows.FirstOrDefault(row=>row.Id==id) is not {} row)continue;
                item["grade"+(grade+1).ToString(CultureInfo.InvariantCulture)]=new JsonObject{["id"]=id,["capacity"]=row.Capacity};
            }
            recipes.Add(item);
        }
        return recipes;
    }
    private static JsonNode Inventory(IReadOnlyList<NativeMaterialStack> rows)=>NativeMaterials.Document(rows)["inventory"]!.DeepClone();
    private static NativeDataReply TradeReply(NativeMaterialTradeToken token,IReadOnlyList<NativeMaterialStack> rows)=>NativeDataReply.Json(new JsonObject
    {
        ["undoTokenCreated"]=new JsonObject{["sell_resource_id"]=token.SellId,["sell_qty"]=token.SellQuantity,["buy_resource_id"]=token.BuyId,["buy_qty"]=token.BuyQuantity},
        ["inventory"]=Inventory(rows),
    });
    private static uint Id(IReadOnlyDictionary<string,string> query,string field)=>checked((uint)NativeStationModel.Long(query,field,1,uint.MaxValue));
    private static string Text(long value)=>value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The commander's last material trade (the list's undoToken); older state files load an empty ledger.</summary>
public sealed class NativeMaterialTraderLedger
{
    public NativeMaterialTradeToken? Undo{get;set;}
    internal static bool Valid(NativeMaterialTraderLedger? ledger)=>ledger is not null&&(ledger.Undo is null||ledger.Undo is
        {MarketId:not 0,SellId:not 0,BuyId:not 0,SellQuantity:>0 and <=NativeMaterialTraderServices.MaximumSold,BuyQuantity:>0 and <=NativeMaterialTraderServices.MaximumQuantity}
        &&ledger.Undo.SellId!=ledger.Undo.BuyId);
}
public sealed class NativeMaterialTradeToken
{
    public ulong MarketId{get;set;}
    public uint SellId{get;set;}
    public int SellQuantity{get;set;}
    public uint BuyId{get;set;}
    public int BuyQuantity{get;set;}
    internal bool Same(NativeMaterialTradeToken other)=>MarketId==other.MarketId&&SellId==other.SellId&&SellQuantity==other.SellQuantity&&BuyId==other.BuyId&&BuyQuantity==other.BuyQuantity;
}
