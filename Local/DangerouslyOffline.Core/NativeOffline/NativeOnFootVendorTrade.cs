using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// On-foot vendor purchases and sales (ONFOOT-VENDORS.md): consumables (microresources/buy), weapons (personafittables/buy|sell) and the bartender
/// (vendorType=2 catalogue, microresources/multisell). State: the imported on-foot inventory (PROFILE-IMPORT.md) that commander/savegame serves
/// verbatim, and the save's credits. Consumable purchases and bartender sales use the ship locker of NativeOnFootLocker (the imported one, or the
/// host-owned one a commander without an imported inventory gets on first use); weapon trades need the imported weapon rack and are refused (409 /
/// 404) without one, without a debit.
/// <para>EVIDENCE (official station capture): every request is a PUT with an empty body except multisell, and carries marketId and vendorType;
/// replies carry absolute credits, so the client never applies a delta of its own. The requests carry no replay key (the fdev-request-id header
/// does not reach the host): each accepted request is a new trade. Every refusal is decided before the first assignment, so it changes nothing.</para>
/// </summary>
internal static partial class NativeOnFootVendorServices
{
    internal const string MicroresourceBuy=Root+"microresources/buy",MultiSell=Root+"microresources/multisell",MultiBuy=Root+"microresources/multibuy",FittableBuy=Root+"personafittables/buy",
        FittableSell=Root+"personafittables/sell",SuitBuy=Root+"suits/buy",SuitSell=Root+"suits/sell";
    /// <summary>POLICY bounds: units per purchase, units per locker row, and the multisell body and row counts.</summary>
    internal const int MaximumPurchase=1000,MaximumStack=100_000,MaximumSellBody=64*1024,MaximumSellRows=512;

    // ---------- bartender ----------

    /// <summary>
    /// EVIDENCE: the station bartender document (GET vendors/items?vendorType=2): {premiumstock:null, premiumStockKey:null, microresources{Item,
    /// Component, Data: {id: {id, credits_basevalue 0, credits_sell_baseprice, trade_in_value, trade_for_value}}}} with rows in id order; game
    /// catalogue prices. Trade values are non-zero on components only. Rows: id=sell or id=sell/tradeIn/tradeFor. Served at every market (POLICY).
    /// POLICY: 128972367 (Smear Campaign Plans) is not in the captured document, which lacks the illicit items; the client asks the pilot to sell five
    /// to bartenders for Yarden Bond. Its price is that of Opinion Polls.
    /// POLICY (owner 2026-12-23): 128962607 (Push, illicit, Domino Green's referral item) is bought at 35000, the price of comparable goods.
    /// </summary>
    private static readonly (string Category,string Locker,string Rows)[] BartenderTable=
    [
        ("Item","items","128959449=35000;128961556=100000;128961557=35000;128961564=35000;128961565=10000;128961566=10000;128961567=35000;128961568=15000;"
            +"128961569=25000;128961570=35000;128961584=15000;128961586=75000;128961590=100000;128961591=100000;128962315=100000;128962597=25000;128962598=10000;"
            +"128962599=25000;128962601=10000;128962602=20000;128962604=20000;128962605=10000;128962606=10000;128962607=35000;128962608=25000;128962609=50000;128962610=10000;"
            +"128962612=10000;128962613=70000;128962614=35000;128965837=50000;128965838=50000;128965839=50000;128965840=35000;128965841=15000;128965842=50000;"
            +"129028835=200000;129028836=210000;129029520=100000;129029521=100000;129029522=100000;129029523=100000;129029524=100000;129029525=100000;"
            +"129029526=100000;129029527=100000;129029528=100000;129029529=100000;129029530=100000;129029531=100000;129029532=100000;129029533=100000;"
            +"129029534=100000;129036476=250000"),
        ("Component","components","128064021=1300/13/23;128961524=500/5/9;128961526=600/6/11;128961527=400/4/7;128961528=500/5/9;128961529=500/5/9;"
            +"128961530=200/2/4;128961531=300/3/5;128961532=500/5/9;128961533=200/2/4;128961534=300/3/5;128961537=200/2/4;128961538=500/5/9;128961539=400/4/7;"
            +"128961540=300/3/5;128961541=300/3/5;128961542=400/4/7;128961543=300/3/5;128961544=600/6/11;128961545=500/5/9;128961547=300/3/5;128961549=600/6/11;"
            +"128961550=300/3/5;128961551=600/6/11;128961552=600/6/11;128962572=400/4/7;128962573=500/5/9;128962574=300/3/5;128962575=300/3/5;128962576=300/3/5;"
            +"128964025=900/9/16;128965844=500/5/9;128965845=1000/10/18"),
        ("Data","datas","128672130=20000;128964034=24000;128972280=25000;128972281=24000;128972282=4000;128972283=3000;128972284=7000;128972285=17000;"
            +"128972286=12000;128972288=14000;128972289=18000;128972290=12000;128972291=1000;128972292=8000;128972293=12000;128972294=10000;128972295=9000;"
            +"128972296=21000;128972298=7000;128972299=3000;128972300=9000;128972301=8000;128972302=15000;128972303=5000;128972304=1000;128972305=12000;"
            +"128972306=8000;128972307=5000;128972308=4000;128972309=20000;128972310=3000;128972313=9000;128972314=10000;128972315=6000;128972316=15000;"
            +"128972317=6000;128972318=1000;128972319=17000;128972320=17000;128972321=21000;128972322=12000;128972323=7000;128972324=1000;128972325=23000;"
            +"128972326=15000;128972327=1000;128972329=2000;128972330=2000;128972331=9000;128972332=19000;128972333=24000;128972334=1000;128972335=5000;"
            +"128972336=7000;128972337=3000;128972338=6000;128972339=23000;128972340=13000;128972341=7000;128972342=5000;128972343=9000;128972344=14000;"
            +"128972345=6000;128972346=3000;128972347=5000;128972348=10000;128972349=19000;128972350=11000;128972351=10000;128972352=17000;128972353=8000;"
            +"128972354=4000;128972355=16000;128972356=8000;128972357=2000;128972358=8000;128972359=2000;128972360=7000;128972361=16000;128972362=11000;"
            +"128972363=20000;128972364=22000;128972365=17000;128972367=5000;128972368=13000;128972369=9000;128972370=19000;128972371=18000;128972372=16000;128972373=12000;"
            +"128972374=2000;128972375=16000;128972376=4000;128972377=4000;128972378=13000;128972379=18000;128972380=14000;128972382=6000;128972383=9000;"
            +"128972384=15000;128972385=25000;128972386=6000;128972387=10000;128972388=22000;128972389=14000;128972390=21000;129029259=17000;129029260=21000;"
            +"129029517=12000;129029518=18000;129029519=35000;129041384=16000;129045427=16000"),
    ];
    internal sealed record BartenderRow(uint Id,string Category,string Locker,long Sell,int TradeIn,int TradeFor);
    internal static readonly IReadOnlyList<BartenderRow> BartenderRows=BartenderTable.SelectMany(table=>table.Rows.Split(';').Select(row=>
    {
        var pair=row.Split('=');var values=pair[1].Split('/');
        return new BartenderRow(uint.Parse(pair[0],CultureInfo.InvariantCulture),table.Category,table.Locker,long.Parse(values[0],CultureInfo.InvariantCulture),
            values.Length>1?int.Parse(values[1],CultureInfo.InvariantCulture):0,values.Length>1?int.Parse(values[2],CultureInfo.InvariantCulture):0);
    })).ToArray();
    private static readonly Dictionary<uint,BartenderRow> BartenderById=BartenderRows.ToDictionary(row=>row.Id);

    /// <summary>
    /// The catalogue value of an on-foot item: the bartender sell price (items, components, data) or the Pioneer Supplies base (consumables); null
    /// for an id in neither list. EVIDENCE: the official downloaddata reply's backpack rows carry <c>value</c> = exactly this (18 of 18 rows).
    /// </summary>
    internal static long? CatalogueValue(uint id)=>BartenderById.TryGetValue(id,out var row)?row.Sell
        :Consumables.Any(item=>item.Id==id)?Consumables.First(item=>item.Id==id).Base:null;

    internal static JsonObject BartenderCatalogue()
    {
        var categories=new JsonObject();
        foreach(var (category,_,_) in BartenderTable)
        {
            var rows=new JsonObject();
            foreach(var row in BartenderRows.Where(row=>row.Category==category))
                rows[Number(row.Id)]=new JsonObject{["id"]=row.Id,["credits_basevalue"]=0,["credits_sell_baseprice"]=row.Sell,["trade_in_value"]=row.TradeIn,["trade_for_value"]=row.TradeFor};
            categories[category]=rows;
        }
        return new JsonObject{["premiumstock"]=null,["premiumStockKey"]=null,["microresources"]=categories};
    }

    /// <summary>
    /// GET vendors/items?vendorType=50 at the commander's own carrier (CARRIER-VENDOR.md "Simulated NPC trade", ONFOOT-VENDORS.md "Bartender").
    /// <para>EVIDENCE (live run log 2026-11-03): the client asked for vendorType 50 with the owned carrier's market id at the carrier's bartender;
    /// the server answered the empty root, so the bar showed nothing although the NPC trade had filled its stock.
    /// EVIDENCE (client exe 334925, parser 1E32AB0, re-read 2026-11-05): each row of microresources.&lt;category&gt;.&lt;id&gt; is read as
    /// id (resolved through the item catalogue; an unknown id is skipped), credits_sell_baseprice (int64), trade_in_value, trade_for_value, and,
    /// only when both members are present, quantity and capacity (a "limited stock" flag is set on the row).</para>
    /// <para>INFERENCE (no official carrier bar reply captured): quantity = the units in stock, capacity = the same (the whole stock is on offer),
    /// credits_sell_baseprice = the unit price a buyer pays, which is the NPC sale price of the owner view (owner/bartenderprice buyPrice);
    /// trade values 0 (no barter at a carrier bar is known).</para>
    /// <para>POLICY: served only at the commander's own carrier while its bartender is installed and running and the bar holds stock of a
    /// catalogued item; null otherwise (the caller keeps the former empty root, byte-identical).</para>
    /// </summary>
    internal static JsonObject? CarrierBarStock(AccountState account,ulong? market,NativeCarrierNpcTradeOptions options)
    {
        if(market is null||account.NativeFleetCarrier?.ByMarket(market) is not {} carrier)return null;
        if(carrier.Crew?.GetValueOrDefault(NativeCarrierNpcTrade.BarRole) is not {Enabled:true}||carrier.BartenderStock is not {Count:>0} stock)return null;
        var categories=new JsonObject();
        foreach(var (category,_,_) in BartenderTable)
        {
            var rows=new JsonObject();
            foreach(var held in stock)
            {
                if(held.Quantity<=0||held.Id>uint.MaxValue||!BartenderById.TryGetValue((uint)held.Id,out var row)||row.Category!=category)continue;
                if(NativeCarrierNpcTrade.BarMedian(held.Id) is not {} median)continue;
                rows[Number(row.Id)]=new JsonObject{["id"]=row.Id,["credits_basevalue"]=0,["credits_sell_baseprice"]=NativeCarrierNpcTrade.Price(median,options.SellPercent),
                    ["trade_in_value"]=0,["trade_for_value"]=0,["quantity"]=held.Quantity,["capacity"]=held.Quantity};
            }
            if(rows.Count>0)categories[category]=rows;
        }
        return categories.Count==0?null:new JsonObject{["microresources"]=categories};
    }

    // ---------- weapons ----------

    /// <summary>
    /// EVIDENCE: the default parts of an unmodified class-1 weapon (captured rack, loadout and buy-reply weapons; one form per weapon across all
    /// samples): the slot order, the fitted parts (own uid, value 1000) and the default paint job (uid 0, free). "Slot" = empty, "Slot:id:name" = fitted.
    /// All 11 catalogue weapons are evidenced: five from the earlier rack and buy samples, the other six from the official purchases of capture
    /// full-20261105-015004 (plasma pistol 128937281, plasma assault rifle 128937290, plasma sniper 128937319 and plasma shotgun 128962698 in the
    /// first part; laser SMG 128937279 and rocket launcher 128937309 in its tail). Two slot orders differ from the common one: the Executioner
    /// (plasma sniper 128937319) has Reload before Muzzle, and the Intimidator (plasma shotgun 128962698) has the four empty slots
    /// "Modification 1".."Modification 4" in place of Magazine..Accuracy. Slot names are kept verbatim (spaces included): the buy, sell, upgrade,
    /// engineer and loadout code never parses a weapon's module keys (engineering uses modifications.slots.ModN, a separate map).
    /// </summary>
    private static readonly Dictionary<uint,string[]> WeaponTemplates=new()
    {
        [128937269]=["Optics:128962673:Wpn_M_AssaultRifle_Laser_FAuto_Default_Optic","Magazine","Muzzle","Stability","Handling","Reload","Range","Accuracy",
            "PaintJob:128978290:PaintJob_LaserAssaultRifle_Default_Paintjob_01"],
        [128937271]=["Magazine:128941246:Wpn_M_AssaultRifle_Kinetic_FAuto_Magazine","Optics:128943312:Wpn_M_AssaultRifle_Kinetic_FAuto_Default_Optic","Muzzle",
            "Stability","Handling","Reload","Range","Accuracy","PaintJob:128978289:PaintJob_KinematicAssaultRifle_Default_Paintjob_01"],
        [128937276]=["Optics:128962678:Wpn_M_SubMachineGun_Kinetic_FAuto_Default_Optic","Magazine","Muzzle","Stability","Handling","Reload","Range","Accuracy",
            "PaintJob:128978295:PaintJob_KinematicSubmachineGun_Default_Paintjob_01"],
        [128937288]=["Optics:128962681:Wpn_S_Pistol_Laser_SAuto_Default_Optic","Magazine","Muzzle","Stability","Handling","Reload","Range","Accuracy",
            "PaintJob:128978298:PaintJob_LaserPistol_Default_Paintjob_01"],
        [128937316]=["Magazine:128951171:Wpn_S_Pistol_Kinetic_SAuto_Magazine","Optics:128962680:Wpn_S_Pistol_Kinetic_SAuto_Default_Optic","Muzzle","Stability",
            "Handling","Reload","Range","Accuracy","PaintJob:128978297:PaintJob_KinematicPistol_Default_Paintjob_01"],
        [128937279]=["Optics:128962679:Wpn_M_SubMachineGun_Laser_FAuto_Default_Optic","Magazine","Muzzle","Stability","Handling","Reload","Range","Accuracy",
            "PaintJob:128978296:PaintJob_LaserSubmachineGun_Default_Paintjob_01"],
        [128937309]=["Optics:128962675:Wpn_M_Launcher_Rocket_SAuto_Default_Optic","Magazine","Muzzle","Stability","Handling","Reload","Range","Accuracy",
            "PaintJob:128978292:PaintJob_KinematicLauncher_Default_Paintjob_01"],
        [128937281]=["Optics:128962682:Wpn_S_Pistol_Plasma_Charged_Default_Optic","Magazine","Muzzle","Stability","Handling","Reload","Range","Accuracy",
            "PaintJob:128978299:PaintJob_PlasmaPistol_Default_Paintjob_01"],
        [128937290]=["Optics:128962674:Wpn_M_AssaultRifle_Plasma_FAuto_Default_Optic","Magazine","Muzzle","Stability","Handling","Reload","Range","Accuracy",
            "PaintJob:128978291:PaintJob_PlasmaAssaultRifle_Default_Paintjob_01"],
        [128937319]=["Optics:128962677:Wpn_M_Sniper_Plasma_Charged_Default_Optic","Magazine","Reload","Muzzle","Stability","Handling","Range","Accuracy",
            "PaintJob:128978294:PaintJob_PlasmaSniper_Default_Paintjob_01"],
        [128962698]=["Optics:128962676:Wpn_M_Shotgun_Plasma_DoubleBarrel_Default_Optic","Modification 1","Modification 2","Modification 3","Modification 4",
            "PaintJob:128978293:PaintJob_PlasmaShotun_Default_Paintjob_01"],
    };
    /// <summary>A catalogue weapon Pioneer Supplies offers: one whose default parts are known (POLICY: never list what cannot be bought; since the
    /// capture of 2026-11-05 all 11 are).</summary>
    internal static bool Sold(Fittable weapon)=>WeaponTemplates.ContainsKey(weapon.Id);
    /// <summary>EVIDENCE: priceModifiersModsSell.Mods0 (an unmodified item sells for 60% of its value; the captured pistol: 50000 → 30000).</summary>
    internal const int UnmodifiedSellPercent=60;

    /// <summary>
    /// PUT vendors/microresources/buy?microresourceId&amp;microresourceQuantity&amp;microresourcePrice&amp;marketId&amp;vendorType=1. EVIDENCE (5 samples):
    /// microresourcePrice is the total (quantity × the served credits_basevalue), the reply is {locker: the four ship-locker lists after the purchase,
    /// credits}, and the bought units are added to the consumables row (a new row: {id, quantity, value: the untaxed base as a string}).
    /// </summary>
    private static JsonObject BuyConsumable(AccountState account,IReadOnlyDictionary<string,string> query)
    {
        RequireVendor(query,PioneerSupplies);
        var id=UInt(query,"microresourceId");var quantity=Quantity(query,"microresourceQuantity",MaximumPurchase);var price=Price(query,"microresourcePrice");
        var row=Consumables.FirstOrDefault(item=>item.Id==id);
        if(row.Id==0)throw Refuse(404,"That consumable is not sold here.","item");
        var rate=TaxRate(account,Market(query));
        var total=checked((row.Base+(rate is {} taxed?Tax(row.Base,taxed):0))*quantity);
        if(price!=total)throw Refuse(409,"The consumable price differs from the vendor's.","price");
        // The ship locker (NativeOnFootLocker): the imported one, or the host-owned one this purchase creates.
        var locker=NativeOnFootLocker.Locker(account);
        var save=NativeStationModel.Current(account);
        if(total>save.Snapshot.Credits)throw Refuse(409,"Insufficient credits for this native operation.","credits");
        var list=locker["consumables"]!.AsArray();
        if(list.OfType<JsonObject>().FirstOrDefault(entry=>Id(entry)==id&&entry["missionId"] is null) is {} held)
        {
            var after=checked(Count(held)+quantity);
            if(after>MaximumStack)throw Refuse(409,"The ship locker cannot hold that many.","stack");
            held["quantity"]=after;
        }
        else list.Add(new JsonObject{["id"]=id,["quantity"]=quantity,["value"]=row.Base.ToString(CultureInfo.InvariantCulture)});
        var credits=save.Snapshot.Credits-total;
        var validated=Validated(account,locker);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        NativeOnFootLocker.Assign(account,validated);
        Trade("vendor.buy.consumable",("id",Number(id)),("quantity",Number((ulong)quantity)),("price",Long(total)));
        return new JsonObject{["locker"]=locker.DeepClone(),["credits"]=credits};
    }

    /// <summary>
    /// PUT vendors/microresources/multisell?marketId&amp;vendorType=2&amp;sellTotalCost, JSON body {backpackUpdateData, lockerUpdateData,
    /// soldMicroresourceData{id: {id, quantity}}}. EVIDENCE (3 samples): sellTotalCost = Σ quantity × credits_sell_baseprice of the sold rows; the reply
    /// is {locker after the sale (emptied rows removed), credits, debt (a number)}. lockerUpdateData repeats the client's whole locker view (including
    /// unsold rows); POLICY: the host's locker is authoritative, only soldMicroresourceData is applied, and sold units must be in the ship locker
    /// (the suit backpack is not modelled locally).
    /// </summary>
    private static JsonObject SellMicroresources(AccountState account,IReadOnlyDictionary<string,string> query,byte[] body,NativeCarrierNpcTradeOptions options)
    {
        NativeOwnedCarrier? bar=null;
        var vendor=VendorType(query);
        if(vendor==BartenderAlternate)
        {
            if(Market(query) is not {} market||account.NativeFleetCarrier?.ByMarket(market) is not {} carrier
                ||carrier.Crew?.GetValueOrDefault(NativeCarrierNpcTrade.BarRole) is not {Enabled:true}
                ||(account.NativeSave?.OnFoot?.MarketId is {} footMarket?footMarket!=market:!NativeCarrierManagement.DockedAtCarrier(account,carrier)))
                throw Refuse(409,"No active carrier bar at this berth.","carrier-bar");
            bar=carrier;
        }
        else if(vendor!=Bartender)throw Refuse(409,"That vendor does not offer this operation.","vendor-type",("vendorType",Long(vendor)));
        var expected=Price(query,"sellTotalCost");
        if(body.Length is 0 or >MaximumSellBody)throw new NativeDataException(400,"Invalid native multisell body.");
        JsonObject request;
        try{request=JsonNode.Parse(body)?.AsObject()??throw new NativeDataException(400,"Invalid native multisell body.");}
        catch(Exception error)when(error is JsonException or InvalidOperationException or ArgumentException){throw new NativeDataException(400,"Invalid native multisell body.");}
        if(request["soldMicroresourceData"] is not JsonObject sold||sold.Count is 0 or >MaximumSellRows)throw new NativeDataException(400,"Invalid native field: soldMicroresourceData");
        var sales=new List<(BartenderRow Row,int Quantity)>();
        foreach(var (key,value) in sold)
        {
            if(value is not JsonObject entry||!uint.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||Id(entry)!=id
                ||entry["quantity"] is not JsonValue count||!count.TryGetValue<int>(out var quantity)||quantity is <1 or >MaximumStack)
                throw new NativeDataException(400,"Invalid native field: soldMicroresourceData");
            sales.Add((BartenderById.GetValueOrDefault(id)??throw Refuse(404,"The bartender does not buy that item.","item"),quantity));
        }
        // Carrier sales are the reverse of a purchase at the quoted bar price. Validate the
        // entire batch against the same catalogue and keep outstanding order reserves intact.
        var total=0L;
        if(bar is null)
        {
            foreach(var (row,quantity) in sales)total=checked(total+row.Sell*quantity);
        }
        else
        {
            var units=sales.Sum(s=>(long)s.Quantity);
            if(units+NativeCarrierManagement.BartenderStocked(bar)+NativeCarrierManagement.BartenderReserved(bar)>NativeCarrierManagement.MicroresourceCapacity)
                throw Refuse(409,"Insufficient space in the carrier bar.","capacity");
            foreach(var (row,quantity) in sales)
            {
                if(bar.BartenderStock?.Any(s=>s.Id==row.Id&&s.Quantity>0)!=true||NativeCarrierNpcTrade.BarMedian(row.Id) is not {} median)
                    throw Refuse(409,"The carrier bar no longer lists that item.","stock");
                total=checked(total+NativeCarrierNpcTrade.Price(median,options.SellPercent)*quantity);
            }
            if(total>NativeCarrierManagement.Available(bar))throw Refuse(409,"Insufficient available carrier funds.","carrier-funds");
        }
        if(total!=expected)throw Refuse(409,"The sale total differs from the bartender's prices.","price",
            ("vendorType",Long(vendor)),("quoted",Long(total)),("submitted",Long(expected)),("rows",Long(sales.Count)));
        var locker=NativeOnFootLocker.Locker(account);
        foreach(var (row,quantity) in sales)
        {
            var list=locker[row.Locker]!.AsArray();
            // The plain stack: a mission item (a row with missionId) belongs to its mission and is never sold.
            var held=list.OfType<JsonObject>().FirstOrDefault(entry=>Id(entry)==row.Id&&entry["missionId"] is null);
            if(held is null||Count(held)<quantity)throw Refuse(409,"The ship locker does not hold that many.","locker");
            var left=Count(held)-quantity;
            if(left==0)list.Remove(held);else held["quantity"]=left;
        }
        var save=NativeStationModel.Current(account);
        var credits=checked(save.Snapshot.Credits+total);
        var validated=Validated(account,locker);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        NativeOnFootLocker.Assign(account,validated);
        if(bar is not null)
        {
            foreach(var (row,quantity) in sales)bar.BartenderStock!.First(s=>s.Id==row.Id).Quantity+=quantity;
            NativeCarrierWallet.Apply(bar,-total,NativeCarrierWallet.BarPurchases,
                new Dictionary<string,string>{["n"]=Number((ulong)sales.Sum(s=>s.Quantity)),["who"]="cmdr"},
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),frequent:true);
        }
        NativeCommanderStatistics.BartenderSold(account,sales.Select(sale=>(sale.Row.Category,sale.Quantity)));
        NativeEngineeringServices.BartenderSold(account,sales.Select(sale=>(sale.Row.Id,sale.Quantity)));
        Trade("vendor.sell.microresources",("vendorType",Long(vendor)),("rows",Number((ulong)sales.Count)),("price",Long(total)));
        return new JsonObject{["locker"]=locker.DeepClone(),["credits"]=credits,["debt"]=save.Profile.Debt};
    }

    /// <summary>
    /// PUT vendors/microresources/multibuy?marketId&amp;vendorType=50&amp;spentTotal, JSON body {backpackUpdateData, lockerUpdateData,
    /// boughtMicroresourceData{id: {id, quantity}}}: a purchase from the concourse bar of the commander's own carrier.
    /// <para>EVIDENCE (client exe 334925, request builder 3439010, read 2026-11-05): the query appends &amp;marketId, &amp;vendorType and
    /// &amp;spentTotal (int64); the body writes backpackUpdateData and lockerUpdateData (the same serializer 1914810 as multisell) and
    /// boughtMicroresourceData with one member per item keyed by its id, {id, quantity}. The route is a PUT (route table 2537930, same verb as
    /// multisell). No official reply was captured.</para>
    /// <para>INFERENCE: the reply mirrors multisell ({locker after the purchase, credits, debt}); spentTotal = Σ quantity × the served
    /// credits_sell_baseprice (the multisell rule with the bar's sale price).</para>
    /// <para>POLICY: only at the own carrier while its bartender runs (else 409); the bought units leave the bar stock (<see cref="CarrierBarStock"/>)
    /// and are added to the ship locker like a consumable purchase (value = the catalogue value, as the downloaddata rows); the commander pays the
    /// listed price and the carrier bank receives it (the owner pays himself through his carrier, as an NPC buyer would). Every check runs
    /// before anything moves: an unknown item 404, a total that differs, a short stock, short credits or a full stack 409 with nothing changed.
    /// lockerUpdateData and backpackUpdateData are not applied (the host locker is authoritative).</para>
    /// </summary>
    private static JsonObject BuyFromCarrierBar(AccountState account,IReadOnlyDictionary<string,string> query,byte[] body,NativeCarrierNpcTradeOptions options)
    {
        RequireVendor(query,BartenderAlternate);
        var expected=Price(query,"spentTotal");
        if(body.Length is 0 or >MaximumSellBody)throw new NativeDataException(400,"Invalid native multibuy body.");
        JsonObject request;
        try{request=JsonNode.Parse(body)?.AsObject()??throw new NativeDataException(400,"Invalid native multibuy body.");}
        catch(Exception error)when(error is JsonException or InvalidOperationException or ArgumentException){throw new NativeDataException(400,"Invalid native multibuy body.");}
        if(request["boughtMicroresourceData"] is not JsonObject bought||bought.Count is 0 or >MaximumSellRows)throw new NativeDataException(400,"Invalid native field: boughtMicroresourceData");
        var purchases=new List<(BartenderRow Row,int Quantity)>();
        foreach(var (key,value) in bought)
        {
            if(value is not JsonObject entry||!uint.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||Id(entry)!=id
                ||entry["quantity"] is not JsonValue count||!count.TryGetValue<int>(out var quantity)||quantity is <1 or >MaximumPurchase)
                throw new NativeDataException(400,"Invalid native field: boughtMicroresourceData");
            purchases.Add((BartenderById.GetValueOrDefault(id)??throw Refuse(404,"The bar does not sell that item.","item"),quantity));
        }
        var market=Market(query);
        if(market is null||account.NativeFleetCarrier?.ByMarket(market) is not {} carrier
            ||carrier.Crew?.GetValueOrDefault(NativeCarrierNpcTrade.BarRole) is not {Enabled:true})
            throw Refuse(409,"No running bar of the commander's carrier sells here.","carrier-bar");
        var stock=(carrier.BartenderStock??[]).ToDictionary(row=>row.Id,row=>row.Quantity);
        var total=0L;
        foreach(var (row,quantity) in purchases)
        {
            if(NativeCarrierNpcTrade.BarMedian(row.Id) is not {} median)throw Refuse(404,"The bar does not sell that item.","item");
            if(stock.GetValueOrDefault(row.Id)<quantity)throw Refuse(409,"The bar does not hold that many.","stock");
            total=checked(total+NativeCarrierNpcTrade.Price(median,options.SellPercent)*quantity);
        }
        if(total!=expected)throw Refuse(409,"The purchase total differs from the bar's prices.","price");
        var save=NativeStationModel.Current(account);
        if(total>save.Snapshot.Credits)throw Refuse(409,"Insufficient credits for this native operation.","credits");
        var locker=NativeOnFootLocker.Locker(account);
        foreach(var (row,quantity) in purchases)
        {
            var list=locker[row.Locker]!.AsArray();
            if(list.OfType<JsonObject>().FirstOrDefault(entry=>Id(entry)==row.Id&&entry["missionId"] is null) is {} held)
            {
                var after=checked(Count(held)+quantity);
                if(after>MaximumStack)throw Refuse(409,"The ship locker cannot hold that many.","stack");
                held["quantity"]=after;
            }
            else list.Add(new JsonObject{["id"]=row.Id,["quantity"]=quantity,["value"]=row.Sell.ToString(CultureInfo.InvariantCulture)});
            stock[row.Id]-=quantity;
        }
        var credits=save.Snapshot.Credits-total;
        var validated=Validated(account,locker);
        var balance=checked(carrier.Balance+total);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        NativeOnFootLocker.Assign(account,validated);
        var left=stock.Where(pair=>pair.Value>0).OrderBy(pair=>pair.Key).Select(pair=>UnknownMembers.Carry(
            carrier.BartenderStock!.First(row=>row.Id==pair.Key),new NativeCarrierStock{Id=pair.Key,Quantity=pair.Value})).ToList();
        carrier.BartenderStock=left.Count==0?null:left;
        // The carrier wallet bar-sales row (CARRIER-WALLET.md): the owner bought from his own bar (frequent: rolled up per UTC day after 48 h). POLICY: wall clock (this vendor has no clock seam).
        NativeCarrierWallet.Apply(carrier,total,NativeCarrierWallet.BarSales,new Dictionary<string,string>{["n"]=Number((ulong)purchases.Sum(sale=>(long)sale.Quantity)),["who"]="cmdr"},
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),frequent:true);
        Trade("vendor.buy.carrierbar",("rows",Number((ulong)purchases.Count)),("price",Long(total)),("carrierBalance",Long(balance)));
        return new JsonObject{["locker"]=locker.DeepClone(),["credits"]=credits,["debt"]=save.Profile.Debt};
    }

    /// <summary>
    /// PUT vendors/personafittables/buy?fittableName&amp;fittablePrice&amp;marketId&amp;vendorType=1. EVIDENCE (1 sample): fittableName is the catalogue
    /// name in lower case, fittablePrice the served credits_basevalue; the reply is {personaFittable: {module: the new weapon (value = untaxed base, new
    /// uids for the weapon and each fitted part, ammo {})}, modifications: null, uid, credits, debt: "0" (a string), first_purchase}. The savegame
    /// weaponRack lists each fitted part with its own uid as its own entry before its weapon (captured rack), so the parts are added the same way.
    /// POLICY: first_purchase false (its rule is unknown: the captured weapon purchase answered false for a weapon type the commander did not own);
    /// new uids are above every uid of the imported inventory.
    /// <para>A premium row (<see cref="RequestedPremium"/>) sells the same weapon with its class and modification slots. RE (reply reader 26209A0): the
    /// client reads personaFittable.module.modifications.slots only when the reply's own modifications member is an object.</para>
    /// </summary>
    private static JsonObject BuyWeapon(AccountState account,IReadOnlyDictionary<string,string> query,long now,bool inferred)
    {
        RequireVendor(query,PioneerSupplies);
        var name=NativeProfileData.Field(query,"fittableName");var price=Price(query,"fittablePrice");
        // A weapon the catalogue does not list (no known default parts) is refused like any unlisted name: the client never offers it.
        var item=Weapons.FirstOrDefault(weapon=>string.Equals(weapon.Name,name,StringComparison.OrdinalIgnoreCase));
        if(item is null||!WeaponTemplates.TryGetValue(item.Id,out var template))throw Refuse(404,"That weapon is not sold here.","item");
        var premium=RequestedPremium(account,query,suit:false,name,price,now,inferred);
        var rate=TaxRate(account,Market(query));
        var total=premium?.Price??checked(item.Base+(rate is {} taxed?Tax(item.Base,taxed):0));
        if(price!=total)throw Refuse(409,"The weapon price differs from the vendor's.","price");
        var onFoot=Inventory(account);
        var save=NativeStationModel.Current(account);
        if(total>save.Snapshot.Credits)throw Refuse(409,"Insufficient credits for this native operation.","credits");
        var next=checked(HighestUid(onFoot)+1);ulong Uid()=>next++;
        var weaponUid=Uid();var parts=new List<JsonObject>();var modules=new JsonObject();
        foreach(var slot in template)
        {
            var fields=slot.Split(':');
            if(fields.Length==1){modules[fields[0]]=new JsonObject();continue;}
            var id=uint.Parse(fields[1],CultureInfo.InvariantCulture);
            if(fields[0]=="PaintJob")
            {
                modules[fields[0]]=new JsonObject{["module"]=new JsonObject{["id"]=id,["uid"]=0,["name"]=fields[2],["value"]=0,["free"]=true,["health"]=1_000_000,["on"]=true,
                    ["priority"]=1,["excess"]=0,["default"]=new JsonObject{["id"]=id,["name"]=fields[2],["cost"]=0}}};
                continue;
            }
            var part=new JsonObject{["id"]=id,["name"]=fields[2],["value"]=1000,["free"]=false,["health"]=1_000_000,["on"]=true,["priority"]=1,["excess"]=0,
                ["uid"]=Uid(),["class"]=1,["modules"]=new JsonObject()};
            parts.Add(part);modules[fields[0]]=new JsonObject{["module"]=part.DeepClone()};
        }
        var weapon=new JsonObject{["id"]=item.Id,["name"]=item.Name,["value"]=item.Base,["free"]=false,["health"]=1_000_000,["on"]=true,["priority"]=1,["excess"]=0,
            ["uid"]=weaponUid,["class"]=premium?.Class??item.Class,["modules"]=modules,["ammo"]=new JsonObject()};
        if(premium is not null)weapon["modifications"]=new JsonObject{["slots"]=premium.Slots()};
        var rack=onFoot.WeaponRack.ValueKind==JsonValueKind.Array?JsonNode.Parse(onFoot.WeaponRack.GetRawText())!.AsArray():new JsonArray();
        foreach(var part in parts)rack.Add(new JsonObject{["module"]=part});
        rack.Add(new JsonObject{["module"]=weapon.DeepClone()});
        var credits=save.Snapshot.Credits-total;
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        onFoot.WeaponRack=JsonSerializer.SerializeToElement(rack,CoreJsonContext.Default.JsonNode);
        if(premium is not null)PremiumCommitted(account,onFoot,Market(query)!.Value,premium,now);
        Trade(premium is null?"vendor.buy.weapon":"vendor.buy.weapon.premium",("id",Number(item.Id)),("price",Long(total)));
        return new JsonObject{["personaFittable"]=new JsonObject{["module"]=weapon},["modifications"]=weapon["modifications"]?.DeepClone(),["uid"]=weaponUid,["credits"]=credits,
            ["debt"]=save.Profile.Debt.ToString(CultureInfo.InvariantCulture),["first_purchase"]=false};
    }

    /// <summary>
    /// PUT vendors/personafittables/sell?fittableUid&amp;fittableSellPrice&amp;marketId&amp;vendorType=1. EVIDENCE (1 sample): the sold weapon's value ×
    /// 60% (<see cref="UnmodifiedSellPercent"/>); reply {credits, debt (a number), uid}. The weapon leaves the rack with the part entries of its fitted
    /// parts. POLICY: a weapon a suit loadout still holds is refused (the loadout routes are not modelled locally, so the loadout would name a missing
    /// weapon), as is a modified weapon (its sell rule has no sample) and an unknown uid (never credited: a repeated sale cannot pay twice).
    /// </summary>
    private static JsonObject SellWeapon(AccountState account,IReadOnlyDictionary<string,string> query)
    {
        RequireVendor(query,PioneerSupplies);
        var uid=ULong(query,"fittableUid");var price=Price(query,"fittableSellPrice");
        if(account.NativeProfile.OnFoot is not {} onFoot||onFoot.WeaponRack.ValueKind!=JsonValueKind.Array)throw Refuse(404,"Weapon not found.","no-inventory");
        var rack=JsonNode.Parse(onFoot.WeaponRack.GetRawText())!.AsArray();
        var entry=rack.OfType<JsonObject>().FirstOrDefault(value=>value["module"] is JsonObject module&&Uid(module)==uid
            &&module["name"]?.GetValueKind()==JsonValueKind.String&&module["name"]!.GetValue<string>().StartsWith("Wpn_",StringComparison.Ordinal)&&module["ammo"] is not null)
            ??throw Refuse(404,"Weapon not found.","weapon");
        var weapon=entry["module"]!.AsObject();
        if(weapon["modifications"] is JsonObject mods&&mods["slots"] is JsonObject slots&&slots.Any(slot=>slot.Value is not null))
            throw Refuse(409,"Modified weapons cannot be sold locally.","modified");
        if(onFoot.Loadouts.Any(loadout=>Uids(loadout).Contains(uid)))throw Refuse(409,"A suit loadout still holds that weapon.","loadout");
        if(weapon["value"] is not JsonValue valueNode||!valueNode.TryGetValue<long>(out var value)||value<0)throw Refuse(409,"The weapon has no value.","value");
        var expected=checked(value*UnmodifiedSellPercent)/100;
        if(price!=expected)throw Refuse(409,"The sale price differs from the vendor's.","price");
        var removed=new HashSet<ulong>{uid};
        foreach(var (_,slot) in weapon["modules"] as JsonObject??new JsonObject())
            if(slot?["module"] is JsonObject part&&Uid(part)!=0)removed.Add(Uid(part));
        foreach(var stale in rack.OfType<JsonObject>().Where(value=>value["module"] is JsonObject module&&removed.Contains(Uid(module))).ToArray())rack.Remove(stale);
        var save=NativeStationModel.Current(account);
        var credits=checked(save.Snapshot.Credits+price);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        onFoot.WeaponRack=JsonSerializer.SerializeToElement(rack,CoreJsonContext.Default.JsonNode);
        Trade("vendor.sell.weapon",("price",Long(price)));
        return new JsonObject{["credits"]=credits,["debt"]=save.Profile.Debt,["uid"]=uid};
    }

    /// <summary>
    /// PUT vendors/suits/sell?suitUid&amp;suitSellPrice&amp;marketId&amp;vendorType=1 (empty body). EVIDENCE (3 samples, 2026-11-08: class-1 suits of value
    /// 150000 sold for 90000): the suit's value × 60% (<see cref="UnmodifiedSellPercent"/>); reply {credits, debt (a number), removedLoadouts, uid}.
    /// The entry leaves the savegame suits and commander/stats drops Suits_Owned by one (no spent or profit counter moves).
    /// <para>RE (client 334925, reply reader 2625D60): removedLoadouts is an array of uint32 loadout ids (reader 4C0F090), each passed to the routine
    /// 25EF780 that also serves the $Notification_LoadoutDeleted_Label path. INFERENCE (no sample: every captured sold suit was in no loadout): the
    /// ids are the loadouts of that suit; they leave the inventory. LIVE CHECK.</para>
    /// <para>POLICY: refused with no change: an unknown uid (404, so a repeated sale never pays twice), the default FlightSuit, a graded or modified
    /// suit (its sell rule has no sample: a class-3 suit keeps value 150000 in the save, so the value alone cannot give its price), the worn suit, and
    /// a vendor at another market than the one the commander stands at.</para>
    /// </summary>
    private static JsonObject SellSuit(AccountState account,IReadOnlyDictionary<string,string> query)
    {
        RequireVendor(query,PioneerSupplies);
        var uid=ULong(query,"suitUid");var price=Price(query,"suitSellPrice");
        var save=NativeStationModel.Current(account);
        // On foot the save names the market the commander walks at (an Apex or dropship ride leaves the ship elsewhere); otherwise the ship's berth.
        if(Market(query) is {} vendor&&(save.OnFoot?.MarketId??NativeStationModel.DockedMarket(save)) is {} here&&here!=vendor)
            throw Refuse(409,"The commander is not at that vendor.","market");
        if(account.NativeProfile.OnFoot is not {} onFoot||onFoot.Suits.ValueKind!=JsonValueKind.Array)throw Refuse(404,"Suit not found.","no-inventory");
        var suits=Array(onFoot.Suits);
        var suit=suits.OfType<JsonObject>().FirstOrDefault(value=>Uid(value)==uid)??throw Refuse(404,"Suit not found.","suit");
        var name=suit["name"]?.GetValueKind()==JsonValueKind.String?suit["name"]!.GetValue<string>():null;
        if(SuitOf(name) is not {} sold)throw Refuse(409,"That suit cannot be sold.","default-suit");
        if(sold.Class!=1||suit["modifications"] is JsonObject mods&&mods["slots"] is JsonObject slots&&slots.Any(slot=>slot.Value is not null))
            throw Refuse(409,"Graded or modified suits cannot be sold locally.","graded");
        if(suit["value"] is not JsonValue valueNode||!valueNode.TryGetValue<long>(out var value)||value<0)throw Refuse(409,"The suit has no value.","value");
        var expected=checked(value*UnmodifiedSellPercent)/100;
        if(price!=expected)throw Refuse(409,"The sale price differs from the vendor's.","price");
        var loadouts=onFoot.Loadouts.Select(loadout=>JsonNode.Parse(loadout.GetRawText())!.AsObject()).ToList();
        var removed=loadouts.Where(loadout=>Uid(loadout)==uid).ToArray();
        if(removed.Any(loadout=>LoadoutId(loadout) is {} id&&(id==save.OnFoot?.LoadoutId||id==onFoot.CurrentLoadout)))throw Refuse(409,"The suit is being worn.","worn");
        suits.Remove(suit);
        foreach(var loadout in removed)loadouts.Remove(loadout);
        var validated=Validate(onFoot,suits:suits,loadouts:loadouts);
        var credits=checked(save.Snapshot.Credits+price);
        NativeStationModel.Commit(account,save with{Snapshot=save.Snapshot with{Credits=credits}});
        Assign(onFoot,validated);
        Trade("vendor.sell.suit",("price",Long(price)),("removedLoadouts",Long(removed.Length)));
        return new JsonObject{["credits"]=credits,["debt"]=save.Profile.Debt,["removedLoadouts"]=new JsonArray(removed.Select(loadout=>(JsonNode?)JsonValue.Create(LoadoutId(loadout))).ToArray()),["uid"]=uid};
    }

    // ---------- helpers ----------

    /// <summary>The changed locker through the import validator before any assignment (a refusal changes nothing).</summary>
    private static JsonElement Validated(AccountState account,JsonObject locker)
    {
        try{return NativeOnFootLocker.Validate(account,locker);}
        catch(InvalidDataException){throw Refuse(409,"The ship locker cannot hold that.","locker-invalid");}
    }
    /// <summary>A full local or imported outfit is required. Never charge for an item the savegame cannot show.</summary>
    private static NativeOnFootInventory Inventory(AccountState account)=>NativeOnFootLocker.Equipment(account)
        ??throw Refuse(409,"No on-foot equipment is available.","no-inventory");
    /// <summary>The ship locker as a mutable object with the four captured lists (a missing list starts empty).</summary>
    private static JsonObject Locker(NativeOnFootInventory onFoot)
    {
        var locker=onFoot.ShipLocker.ValueKind==JsonValueKind.Object?JsonNode.Parse(onFoot.ShipLocker.GetRawText())!.AsObject():new JsonObject();
        foreach(var list in new[]{"items","components","consumables","datas"})if(locker[list] is not JsonArray)locker[list]=new JsonArray();
        return locker;
    }
    private static ulong? Market(IReadOnlyDictionary<string,string> query)
        =>query.TryGetValue("marketId",out var text)&&text!="Invalid"?ULong(query,"marketId"):null;
    private static int VendorType(IReadOnlyDictionary<string,string> query)
    {
        if(!int.TryParse(NativeProfileData.Field(query,"vendorType"),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var type))throw new NativeDataException(400,"Invalid native field: vendorType");
        return type;
    }
    private static void RequireVendor(IReadOnlyDictionary<string,string> query,int expected)
    {
        if(VendorType(query)!=expected)throw Refuse(409,"That vendor does not offer this operation.","vendor-type");
    }
    private static uint UInt(IReadOnlyDictionary<string,string> query,string field)
        =>uint.TryParse(NativeProfileData.Field(query,field),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value!=0?value:throw new NativeDataException(400,"Invalid native field: "+field);
    private static int Quantity(IReadOnlyDictionary<string,string> query,string field,int maximum)
        =>int.TryParse(NativeProfileData.Field(query,field),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value>=1&&value<=maximum?value:throw new NativeDataException(400,"Invalid native quantity: "+field);
    private static long Price(IReadOnlyDictionary<string,string> query,string field)
        =>long.TryParse(NativeProfileData.Field(query,field),NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:throw new NativeDataException(400,"Invalid native field: "+field);
    private static uint Id(JsonObject entry)=>entry["id"] is JsonValue value&&value.TryGetValue<uint>(out var id)?id:0;
    private static int Count(JsonObject entry)=>entry["quantity"] is JsonValue value&&value.TryGetValue<int>(out var count)&&count>=0?count:0;
    private static ulong? LoadoutId(JsonObject loadout)=>loadout["id"] is JsonValue value&&value.TryGetValue<ulong>(out var id)?id:null;
    private static ulong Uid(JsonObject module)=>module["uid"] is JsonValue value&&value.TryGetValue<ulong>(out var uid)?uid:0;
    /// <summary>Every uid (and usedUniqueIds entry) anywhere in an element.</summary>
    private static HashSet<ulong> Uids(JsonElement element)
    {
        var found=new HashSet<ulong>();
        void Walk(JsonElement value)
        {
            switch(value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach(var member in value.EnumerateObject())
                    {
                        if(member.Name=="uid"&&member.Value.ValueKind==JsonValueKind.Number&&member.Value.TryGetUInt64(out var uid))found.Add(uid);
                        else if(member.Name=="usedUniqueIds"&&member.Value.ValueKind==JsonValueKind.Array)
                            foreach(var id in member.Value.EnumerateArray())if(id.ValueKind==JsonValueKind.Number&&id.TryGetUInt64(out var used))found.Add(used);
                        Walk(member.Value);
                    }
                    break;
                case JsonValueKind.Array:foreach(var item in value.EnumerateArray())Walk(item);break;
            }
        }
        Walk(element);return found;
    }
    private static ulong HighestUid(NativeOnFootInventory onFoot)
        =>new[]{onFoot.Suits,onFoot.WeaponRack}.Concat(onFoot.Loadouts).SelectMany(Uids).DefaultIfEmpty(0UL).Max();
    private static string Long(long value)=>value.ToString(CultureInfo.InvariantCulture);
    private static void Trade(string code,params (string Key,string Value)[] fields)
        =>OfflineDiagnostics.Current?.Write("info","business.onfoot",code,"On-foot vendor trade committed.",fields.ToDictionary(field=>field.Key,field=>(string?)field.Value));
}
