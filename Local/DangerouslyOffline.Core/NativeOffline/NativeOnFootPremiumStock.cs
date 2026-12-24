using System.Globalization;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The Pioneer Supplies premium stock: suits and weapons delivered already upgraded (class 2 or 3), some with one engineer modification
/// (ONFOOT-VENDORS.md, "Premium stock").
/// <para>EVIDENCE (11 official market-weeks, 15 rows): premiumstock {personaweapon: [...], personasuit: [...]} at stations and settlements, null at
/// player carriers; premiumStockKey = the Unix time of the last Thursday 07:00 UTC, and the rows of a market stay the same within that week. A
/// weapon row's id is a string, a suit row's a number; mods lists every slot (null = empty); quantity 0 = sold out (RE 24D4720: such a row cannot be bought).</para>
/// <para>EVIDENCE (RE, client 334925 builders 24FB380 / 24FB5E0, serializers 34083D0 / 3408790; the 337337 serializers have the same fields): a premium purchase is the
/// ordinary buy request with the row's credits_withmods_value as the price, plus premiumStockKey and premiumStockItemId = the row's index in its list.</para>
/// <para>POLICY: the delivery is drawn from the market id and the week alone, so every commander finds the same goods at a market; what a commander
/// bought is his own record (<see cref="NativeOnFootInventory.PremiumBought"/>).</para>
/// </summary>
internal static partial class NativeOnFootVendorServices
{
    internal const string PremiumKeyField="premiumStockKey",PremiumItemField="premiumStockItemId";
    /// <summary>EVIDENCE (15 of 15 rows): the price factor of a class (1-5) and of the number of filled modification slots (0-4).</summary>
    internal static readonly int[] PremiumClassFactors=[1,5,25,50,100],PremiumFilledFactors=[1,3,5,8,10];

    /// <summary>One delivered item. <paramref name="Mods"/>: one entry per modification slot (class - 1), null = empty.</summary>
    internal sealed record PremiumRow(bool Suit,uint Id,string Name,int Class,long Base,IReadOnlyList<string?> Mods)
    {
        internal long Price=>checked(Base*PremiumClassFactors[Class-1]*PremiumFilledFactors[Mods.Count(mod=>mod is not null)]);
        /// <summary>modifications.slots of the item: every slot, Mod1 first.</summary>
        internal JsonObject Slots()
        {
            var slots=new JsonObject();
            for(var i=0;i<Mods.Count;i++)slots["Mod"+(i+1).ToString(CultureInfo.InvariantCulture)]=Mods[i];
            return slots;
        }
    }

    /// <summary>The key of the week: its start, Thursday 07:00 UTC.</summary>
    internal static long PremiumKey(long now)=>NativeCarrierUpkeep.Start(NativeCarrierUpkeep.Week(now));

    /// <summary>The end of the carrier market ids: the client's own band, the owned and NPC carriers in it, and the simulated players' carriers from 3,790,000,000.</summary>
    private const ulong CarrierMarketLimit=3_800_000_000;
    /// <summary>EVIDENCE: a player carrier has no premium stock.</summary>
    internal static bool HasPremiumStock(AccountState account,ulong? market)
        =>market is {} id&&id is not(>=NativeColonies.ClientCarrierMarketMin and <CarrierMarketLimit)&&TaxRate(account,market) is null;

    /// <summary>
    /// The delivery of a market in a week. POLICY, set close to the official sample: 0-3 rows (10 / 45 / 35 / 10 %; official 1 of 11 empty, mean 1.4), suits
    /// and weapons in equal parts (8 and 7), one in five of class 3 (3 of 15), one in three with its first slot filled (5 of 15, never two). Classes 4 and 5
    /// were never seen and are not delivered. No item is listed twice. <paramref name="inferred"/> false leaves out the suits this server would refuse to
    /// write (<see cref="InferredIds"/>): never list what cannot be bought.
    /// </summary>
    internal static IReadOnlyList<PremiumRow> PremiumStock(ulong market,long key,bool inferred)
    {
        var state=Economy.MarketModel.Mix(market^Economy.MarketModel.Mix((ulong)key^0x5052_454D_4955_4DUL));
        int Next(int bound){state=Economy.MarketModel.Mix(state+0x9E37_79B9_7F4A_7C15UL);return (int)(state%(ulong)bound);}
        var roll=Next(100);var count=roll<10?0:roll<55?1:roll<90?2:3;
        var weapons=Weapons.Where(Sold).ToArray();
        var rows=new List<PremiumRow>();
        for(var i=0;i<count;i++)
        {
            var suit=Next(2)==0;var grade=Next(5)==0?3:2;var modified=Next(3)==0;
            var item=suit?Suits[Next(Suits.Length)]:weapons[Next(weapons.Length)];
            var pool=suit?SuitModificationNames():WeaponModificationNames(item.Name);
            var mods=new string?[grade-1];
            var mod=pool[Next(pool.Count)];
            if(modified)mods[0]=mod;
            if(suit)
            {
                var kind=SuitOf(item.Name)!.Value.Kind;
                if(!inferred&&!Verified(kind,grade))continue;
                item=new(kind.Ids[grade-1],kind.Prefix+"_Class"+grade.ToString(CultureInfo.InvariantCulture),grade,item.Base);
            }
            if(rows.Any(row=>row.Name==item.Name))continue;
            rows.Add(new(suit,item.Id,item.Name,grade,item.Base,mods));
        }
        return rows;
    }
    // Not a static field: ModificationCosts is initialised in another file of this class, and the order between files is not defined.
    private static IReadOnlyList<string> SuitModificationNames()=>ModificationCosts.Where(cost=>cost.Type=="suit").Select(cost=>cost.Name).Distinct().ToArray();
    /// <summary>
    /// The engineer modifications a delivered weapon may carry: those priced for its manufacturer. POLICY: the rocket launcher gets no headshot damage and no
    /// sound suppression (nothing in the captures shows them on it; weapon_scope is captured).
    /// </summary>
    internal static IReadOnlyList<string> WeaponModificationNames(string weapon)
        =>ModificationCosts.Where(cost=>cost.Type=="weapon"&&(cost.Manufacturer==""||cost.Manufacturer==WeaponManufacturer(weapon))
            &&!(weapon.Contains("_Launcher_",StringComparison.Ordinal)&&(cost.Name=="weapon_headshotdamage"||cost.Name.StartsWith("weapon_suppression",StringComparison.Ordinal))))
            .Select(cost=>cost.Name).Distinct().ToArray();

    /// <summary>Puts the delivery of the week into a station's vendors/items document; a carrier or a vendor without a market keeps the two nulls.</summary>
    private static JsonObject WithPremiumStock(JsonObject catalogue,AccountState account,ulong? market,long now,bool inferred)
    {
        if(!HasPremiumStock(account,market))return catalogue;
        var key=PremiumKey(now);
        var stock=PremiumStock(market!.Value,key,inferred);
        JsonArray Rows(bool suit)=>new(stock.Where(row=>row.Suit==suit).Select(row=>(JsonNode?)new JsonObject
        {
            ["name"]=row.Name,["id"]=suit?JsonValue.Create(row.Id):JsonValue.Create(Number(row.Id)),["class"]=row.Class,
            ["quantity"]=PremiumSold(account,market.Value,key,row)?0:1,["credits_basevalue"]=row.Base,["credits_withmods_value"]=row.Price,["mods"]=row.Slots()
        }).ToArray());
        catalogue["premiumstock"]=new JsonObject{["personaweapon"]=Rows(false),["personasuit"]=Rows(true)};
        catalogue["premiumStockKey"]=key;
        return catalogue;
    }

    /// <summary>The premium row a buy request asks for, or null for a request without the two premium fields (an ordinary purchase). Changes nothing.</summary>
    private static PremiumRow? RequestedPremium(AccountState account,IReadOnlyDictionary<string,string> query,bool suit,string name,long price,long now,bool inferred)
    {
        if(!query.ContainsKey(PremiumKeyField)&&!query.ContainsKey(PremiumItemField))return null;
        // The first row has index 0, so the reader that allows zero (ULong refuses it).
        var requested=Price(query,PremiumKeyField);var index=Price(query,PremiumItemField);
        if(Market(query) is not {} market||!HasPremiumStock(account,market))throw Refuse(404,"That vendor has no premium stock.","premium-market");
        var key=PremiumKey(now);
        if(requested!=key)throw Refuse(409,"The premium stock has changed since the vendor was opened.","premium-key",("clientKey",Long(requested)),("key",Long(key)));
        var rows=PremiumStock(market,key,inferred).Where(row=>row.Suit==suit).ToArray();
        // Names are unique within a delivery: the name decides, and an index that points elsewhere is only logged.
        var position=System.Array.FindIndex(rows,row=>string.Equals(row.Name,name,StringComparison.OrdinalIgnoreCase));
        if(position<0)throw Refuse(404,"That item is not in the premium stock.","premium-item");
        var found=rows[position];
        if(price!=found.Price)throw Refuse(409,"The price differs from the premium stock's.","price",("clientPrice",Long(price)),("expectedPrice",Long(found.Price)));
        if(PremiumSold(account,market,key,found))throw Refuse(409,"That item is sold out.","premium-sold");
        if(index!=position)OfflineDiagnostics.Current?.Write("info","business.onfoot","vendor.premium.index","The premium item id is not the row's index.",
            new Dictionary<string,string?>{["index"]=Long(index),["row"]=Long(position)});
        return found;
    }
    private static string PremiumMark(ulong market,PremiumRow row)=>Number(market)+":"+row.Name;
    private static bool PremiumSold(AccountState account,ulong market,long key,PremiumRow row)
        =>account.NativeProfile.OnFoot is {PremiumBought:{} bought} onFoot&&onFoot.PremiumWeek==key&&bought.Contains(PremiumMark(market,row));
    /// <summary>Records a committed premium purchase; the marks of an earlier week are dropped.</summary>
    private static void PremiumCommitted(AccountState account,NativeOnFootInventory onFoot,ulong market,PremiumRow row,long now)
    {
        var key=PremiumKey(now);
        if(onFoot.PremiumWeek!=key||onFoot.PremiumBought is null){onFoot.PremiumWeek=key;onFoot.PremiumBought=[];}
        onFoot.PremiumBought.Add(PremiumMark(market,row));
        NativeCommanderStatistics.PremiumStockBought(account,row.Price);
    }
}
