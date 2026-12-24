using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// On-foot vendors (Pioneer Supplies at stations and fleet carriers, the bartender, suit cosmetics): GET vendors/items, PUT vendors/personafittables/equip,
/// the trades of NativeOnFootVendorTrade.cs, and a 404 answer for every other vendors/* route. Design and evidence: ONFOOT-VENDORS.md
/// (testing_tools/living-world/backend).
/// <para>EVIDENCE (official captures: on foot aboard a visited player carrier, and at a station): GET vendors/items?cmdrId&amp;marketId&amp;vendorType=1 answered 200
/// {premiumstock:null, premiumStockKey:null, outfitting{tax_rate, personaweapon, personasuit, priceModifiersUpgrade, priceModifiersBase,
/// priceModifiersModsSell, priceModifiersModsBuy, upgradePriceResources}, microresources{tax_rate, Consumable}}: one document carries all three
/// Pioneer Supplies tabs (weapons, suits, consumables). Every item's credits_basevalue = base + credits_tax and credits_tax = base × tax_rate / 100
/// (20 of 20 items at rate 15; the base equals the savegame "value" of the same weapon). The station document has no tax_rate and no credits_tax
/// members and credits_basevalue = the same untaxed base (12 of 12 items in common), a subset of the carrier's stock, and a premiumstock object
/// (engineered items) where the carrier had null. Client exe 334925: the request builder 34257B0 appends
/// &amp;marketId=&amp;vendorType=; the route literals of every vendors/* route the client can send (see <see cref="ClientRoutes"/>).</para>
/// <para>LIVE (v24): without a handler the client retried the 501 and the vendor screen hung on loading; every vendors/* path is therefore answered.</para>
/// </summary>
internal static partial class NativeOnFootVendorServices
{
    internal const string Root="/2.0/elite/vendors/",Items=Root+"items",Equip=Root+"personafittables/equip";
    /// <summary>EVIDENCE: the vendors/* route literals of client exe 334925 (strings).</summary>
    internal static readonly string[] ClientRoutes=
    [
        Items,Equip,Root+"touch",Root+"handin",Root+"microresources/buy",Root+"microresources/multibuy",Root+"microresources/multisell",Barter,
        Root+"personafittables/buy",Root+"personafittables/sell",Root+"personafittables/upgrade",Root+"suits/buy",Root+"suits/sell",Root+"suits/upgrade",
        Root+"engineers/applyweaponmodification",Root+"engineers/applysuitmodification",
    ];
    /// <summary>
    /// The vendorType values the client sends (exe 334925). EVIDENCE: 1 = Pioneer Supplies (the captured document; caller 1E49060, parser 1E346B0
    /// reads outfitting.personasuit/personaweapon and microresources.Consumable {credits_basevalue, credits_tax}); 2 or 50 (caller 1E491C0, 50 when
    /// its +0x50 field is -1) parsed by 1E32AB0 = microresources.&lt;category&gt;.&lt;item&gt; {id, credits_sell_baseprice, trade_in_value,
    /// trade_for_value, optional quantity+capacity}: the bartender (INFERENCE from the fields); 100 (caller 1E493D0) parsed by 1E35030 =
    /// onfootmodifications.personasuit/personaweapon through the cost reader 1E35CA0: the on-foot engineer's modification prices.
    /// </summary>
    internal const int PioneerSupplies=1,Bartender=2,BartenderAlternate=50,EngineerModifications=100;
    internal const int MaximumTaxRate=100;

    internal sealed record Fittable(uint Id,string Name,int Class,long Base);
    /// <summary>EVIDENCE: the captured Pioneer Supplies weapons (catalogue ids and names, class 1, untaxed base = credits_basevalue − credits_tax), in captured order.</summary>
    internal static readonly Fittable[] Weapons=
    [
        new(128937269,"Wpn_M_AssaultRifle_Laser_FAuto",1,125_000),new(128937279,"Wpn_M_SubMachineGun_Laser_FAuto",1,75_000),new(128937288,"Wpn_S_Pistol_Laser_SAuto",1,50_000),
        new(128937271,"Wpn_M_AssaultRifle_Kinetic_FAuto",1,125_000),new(128937276,"Wpn_M_SubMachineGun_Kinetic_FAuto",1,75_000),new(128937309,"Wpn_M_Launcher_Rocket_SAuto",1,175_000),
        new(128937316,"Wpn_S_Pistol_Kinetic_SAuto",1,50_000),new(128937281,"Wpn_S_Pistol_Plasma_Charged",1,50_000),new(128937290,"Wpn_M_AssaultRifle_Plasma_FAuto",1,125_000),
        new(128937319,"Wpn_M_Sniper_Plasma_Charged",1,175_000),new(128962698,"Wpn_M_Shotgun_Plasma_DoubleBarrel",1,100_000),
    ];
    /// <summary>EVIDENCE: the captured Pioneer Supplies suits (class 1), in captured order.</summary>
    internal static readonly Fittable[] Suits=
    [
        new(128957874,"TacticalSuit_Class1",1,150_000),new(128958394,"UtilitySuit_Class1",1,150_000),new(128958659,"ExplorationSuit_Class1",1,150_000),
    ];
    /// <summary>EVIDENCE: the captured consumables (catalogue ids, untaxed base); sell, trade-in and trade-for values were 0 on every row.</summary>
    internal static readonly (uint Id,long Base)[] Consumables=[(128932270,1_000),(128941245,1_000),(128951161,2_000),(128951162,2_000),(128951163,2_000),(128961251,25_000)];
    /// <summary>EVIDENCE: the grade upgrade material sets (game constants): three shared ids then two manufacturer ids, quantities per grade 2-5.</summary>
    private static readonly (string Type,string Manufacturer,uint[] Materials)[] UpgradeSets=
    [
        ("Suit","Remlok",[128962609,128961566,128972331,128961526,128064021]),("Suit","Supratech",[128962609,128961566,128972331,128961524,128064021]),
        ("Suit","Manticore",[128962609,128961566,128972331,128961549,128064021]),("Weapon","KinematicArmaments",[128962614,128965840,128972331,128961551,128965845]),
        ("Weapon","Manticore",[128962614,128961570,128972331,128961528,128964025]),("Weapon","Takada",[128962614,128961570,128972331,128964025,128961544]),
    ];
    /// <summary>EVIDENCE: quantities of the five materials for grades 2, 3, 4 and 5 (identical in all six captured sets).</summary>
    private static readonly int[][] UpgradeQuantities=[[1,1,1,2,2],[2,2,2,5,5],[4,4,4,9,9],[5,5,5,12,12]];

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<uint,string?>? cosmeticName=null,bool inferred=false,NativeCarrierNpcTradeOptions? carrierTrade=null,
        Func<ulong,IReadOnlySet<string>?>? engineerOffers=null,long? unixNow=null)
    {
        // One clock reading per request: the premium stock changes with the week (Thursday 07:00 UTC).
        var now=unixNow??DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(!path.StartsWith(Root,StringComparison.Ordinal))return null;
        if(path==Items)
        {
            NativeProfileData.Verb(method,"GET");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
            // EVIDENCE (34257B0): marketId is the literal "Invalid" when the vendor has no market id.
            var market=NativeProfileData.Field(query,"marketId")=="Invalid"?(ulong?)null:ULong(query,"marketId");
            if(!int.TryParse(NativeProfileData.Field(query,"vendorType"),NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var vendorType))
                throw new NativeDataException(400,"Invalid native field: vendorType");
            // POLICY mod: vendorType 50 at the commander's own carrier lists the concourse bar's simulated stock (CarrierBarStock).
            var carrierBar=vendorType==BartenderAlternate?CarrierBarStock(account,market,carrierTrade??NativeCarrierNpcTradeOptions.Default):null;
            if(vendorType is not(PioneerSupplies or Bartender or EngineerModifications)&&carrierBar is null)
                Log("info","vendor.items.empty","Vendor type without a local catalogue; answered the empty document of its shape.",path,method,query,body);
            return NativeDataReply.Json(vendorType switch
            {
                PioneerSupplies=>WithPremiumStock(Catalogue(TaxRate(account,market),stocked:true),account,market,now,inferred),
                Bartender=>BartenderCatalogue(),
                // POLICY (no sample): elsewhere, and at the own carrier without stock or with the bar not running, the parsed root with no rows
                // (no item to sell, trade or modify), never an error the client retries.
                BartenderAlternate=>carrierBar??new JsonObject{["microresources"]=new JsonObject()},
                EngineerModifications=>ModificationCatalogue(market is {} base_?engineerOffers?.Invoke(base_):null),
                _=>Catalogue(TaxRate(account,market),stocked:false)
            });
        }
        if(path==Equip)
        {
            NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
            return NativeDataReply.Json(EquipCosmetic(account,query,cosmeticName));
        }
        if(path is MicroresourceBuy or MultiSell or MultiBuy or Barter or FittableBuy or FittableSell or SuitSell)
        {
            NativeProfileData.Verb(method,"PUT");NativeProfileData.OwnCommander(account,query);
            if(path is not(MultiSell or MultiBuy or Barter))NativeProfileData.NoBody(body);
            NativeCombatServices.RequireAlive(account);
            return NativeDataReply.Json(path switch
            {
                MicroresourceBuy=>BuyConsumable(account,query),MultiSell=>SellMicroresources(account,query,body,carrierTrade??NativeCarrierNpcTradeOptions.Default),
                Barter=>BarterComponents(account,query,body),
                MultiBuy=>BuyFromCarrierBar(account,query,body,carrierTrade??NativeCarrierNpcTradeOptions.Default),
                FittableBuy=>BuyWeapon(account,query,now,inferred),SuitSell=>SellSuit(account,query),_=>SellWeapon(account,query)
            });
        }
        if(path is SuitBuy or SuitUpgrade or FittableUpgrade or ApplyWeaponModification or ApplySuitModification)
        {
            NativeProfileData.Verb(method,"PUT");NativeProfileData.OwnCommander(account,query);
            if(path==SuitBuy)NativeProfileData.NoBody(body);
            NativeCombatServices.RequireAlive(account);
            return NativeDataReply.Json(path switch
            {
                SuitBuy=>BuySuit(account,query,now,inferred),SuitUpgrade=>Upgrade(account,query,body,suit:true,inferred),FittableUpgrade=>Upgrade(account,query,body,suit:false,inferred),
                ApplyWeaponModification=>ApplyModification(account,query,body,suit:false),_=>ApplyModification(account,query,body,suit:true)
            });
        }
        // Every other vendors/* route: 404 + log, never the retried 501 (the client stops retrying a 4xx).
        Log("warning","vendor.route.unserved","On-foot vendor route without a local model; answered 404 (the client stops retrying a 4xx).",path,method,query,body);
        NativeProfileData.OwnCommander(account,query);
        throw new NativeDataException(404,"This on-foot vendor operation is not available locally.");
    }

    /// <summary>
    /// The Pioneer Supplies tax rate of a market: the commander's own carrier → its owner/taxrate "pioneersupplies" rate (0 when never set; served
    /// whether or not the service is crewed, POLICY: the client only opens the vendor where the starsystem document offers it); any other market →
    /// null = the untaxed station form (EVIDENCE: station sample). POLICY: other commanders' carriers also get the station form (no local owner rate).
    /// </summary>
    internal static int? TaxRate(AccountState account,ulong? market)
    {
        if(market is not null&&account.NativeFleetCarrier?.ByMarket(market) is {} carrier)
            return Math.Clamp(carrier.TaxRates?.GetValueOrDefault("pioneersupplies")??0,0,MaximumTaxRate);
        return null;
    }
    /// <summary>The tax of an untaxed base at a rate (EVIDENCE: base × rate / 100; INFERENCE: integer division, every captured value was exact).</summary>
    internal static long Tax(long value,int rate)=>checked(value*rate)/100;

    /// <summary>
    /// The vendors/items document (captured key order). <paramref name="rate"/> null: the station form (no tax_rate, no credits_tax); a rate: the
    /// carrier form. <paramref name="stocked"/> false: the same members with empty item maps. POLICY: every market stocks the whole captured
    /// catalogue (all 11 weapons have known default parts since the capture of 2026-11-05; <see cref="Sold"/> still guards the list: never list
    /// what cannot be bought; the official station stock is itself a market-specific subset with no known rule). premiumstock is null here (the
    /// carrier sample's value); <see cref="WithPremiumStock"/> fills it at stations and settlements.
    /// </summary>
    internal static JsonObject Catalogue(int? rate,bool stocked)
    {
        JsonObject Fittables(Fittable[] list)
        {
            var map=new JsonObject();
            if(stocked)foreach(var item in list)
            {
                var entry=new JsonObject{["id"]=Number(item.Id),["name"]=item.Name,["class"]=item.Class,["credits_basevalue"]=item.Base};
                if(rate is {} taxed){var tax=Tax(item.Base,taxed);entry["credits_basevalue"]=checked(item.Base+tax);entry["credits_tax"]=tax;}
                map[Number(item.Id)]=entry;
            }
            return map;
        }
        static JsonObject Classes(params int[] values){var map=new JsonObject();for(var i=0;i<values.Length;i++)map["Class"+(i+1)]=values[i];return map;}
        static JsonObject Mods(params double[] values){var map=new JsonObject();for(var i=0;i<values.Length;i++)map["Mods"+i]=values[i];return map;}
        var upgrades=new JsonObject();
        foreach(var (type,manufacturer,materials) in UpgradeSets)
            for(var grade=2;grade<=5;grade++)
            {
                var resources=new JsonObject();
                for(var i=0;i<materials.Length;i++)resources[Number(materials[i])]=UpgradeQuantities[grade-2][i];
                upgrades[type+manufacturer+grade]=new JsonObject{["upgradeType"]=type,["manufacturer"]=manufacturer,["upgrade"]=grade,["microresources"]=resources};
            }
        var consumables=new JsonObject();
        if(stocked)foreach(var (id,value) in Consumables)
        {
            var entry=new JsonObject{["id"]=id,["credits_basevalue"]=value,["credits_sell_baseprice"]=0,["trade_in_value"]=0,["trade_for_value"]=0};
            if(rate is {} taxed){var tax=Tax(value,taxed);entry["credits_basevalue"]=checked(value+tax);entry["credits_tax"]=tax;}
            consumables[Number(id)]=entry;
        }
        var outfitting=new JsonObject();
        if(rate is not null)outfitting["tax_rate"]=rate;
        outfitting["personaweapon"]=Fittables(Weapons.Where(Sold).ToArray());outfitting["personasuit"]=Fittables(Suits);
        outfitting["priceModifiersUpgrade"]=Classes(0,4,15,30,50);outfitting["priceModifiersBase"]=Classes(1,3,5,8,10);
        outfitting["priceModifiersModsSell"]=Mods(0.6,1.1,1.2,1.3,1.4);outfitting["priceModifiersModsBuy"]=Mods(1,5,25,50,100);outfitting["upgradePriceResources"]=upgrades;
        var microresources=new JsonObject();
        if(rate is not null)microresources["tax_rate"]=rate;
        microresources["Consumable"]=consumables;
        return new JsonObject{["premiumstock"]=null,["premiumStockKey"]=null,["outfitting"]=outfitting,["microresources"]=microresources};
    }

    /// <summary>EVIDENCE: the suit slots the captured suits mark cosmetics:true (the equip requests used EVA_Suit, EVA_Helmet, EVA_Torso and EVA_Legs).</summary>
    internal static readonly HashSet<string> CosmeticSlots=new(StringComparer.Ordinal)
    {
        "EVA_Suit","EVA_Helmet","EVA_Torso","EVA_ShoulderLeft","EVA_ShoulderRight","EVA_ArmLeft","EVA_ArmRight","EVA_Legs","EVA_KneeLeft","EVA_KneeRight",
        "SuitDecal_Left","SuitDecal_Right",
    };
    /// <summary>
    /// PUT vendors/personafittables/equip?cmdrId&amp;suitUid&amp;suitSlot&amp;moduleId (empty body). EVIDENCE (14 exchanges, all 200): the reply is
    /// {suit: the savegame "suits" entry of that uid after the change}, and only slotsConfig[slot].{name, id (decimal string)} and
    /// modules[slot].module.{id, name, default.id, default.name} change (the suit-loadout vessels keep empty EVA slots: the client draws
    /// cosmetics from the suit). The state lives in the imported on-foot inventory (PROFILE-IMPORT.md), which the savegame serves verbatim.
    /// <para>The request names the module by id only. Its name comes from an imported suit already wearing it, the captured catalogue pairs
    /// (<see cref="CosmeticNames"/>), then the staged store catalogue; an unknown id is refused (404) rather than given an invented name.
    /// POLICY: free cosmetics have no local ownership record. FlightSuit uses slots and flat loadout modules, handled separately.
    /// Re-equipping the worn module changes nothing (a retry is idempotent).</para>
    /// <para>The weapon form (weaponUid&amp;weaponSlot[&amp;moduleId]) is <see cref="EquipWeaponCosmetic"/>; exactly one of suitUid and weaponUid
    /// must be present (400 otherwise).</para>
    /// </summary>
    private static JsonObject EquipCosmetic(AccountState account,IReadOnlyDictionary<string,string> query,Func<uint,string?>? cosmeticName)
    {
        // RE (client 334925): the suit form comes from the suit cosmetics screen, the weapon form (serializer 341F470) from the weapon one.
        var weapon=query.ContainsKey("weaponUid");
        if(weapon==query.ContainsKey("suitUid"))throw new NativeDataException(400,"Invalid native field: "+(weapon?"suitUid":"weaponUid"));
        return weapon?EquipWeaponCosmetic(account,query,cosmeticName):EquipSuitCosmetic(account,query,cosmeticName);
    }
    private static JsonObject EquipSuitCosmetic(AccountState account,IReadOnlyDictionary<string,string> query,Func<uint,string?>? cosmeticName)
    {
        NativeCombatServices.RequireAlive(account);
        var uid=ULong(query,"suitUid");var slot=NativeProfileData.Field(query,"suitSlot");
        if(!CosmeticSlots.Contains(slot)&&!NativeFlightSuit.ClothingSlot(slot))
            throw new NativeDataException(400,"Invalid native field: suitSlot");
        uint moduleId=0;
        if(query.TryGetValue("moduleId",out var raw)&&!uint.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out moduleId))
            throw new NativeDataException(400,"Invalid native field: moduleId");
        if(account.NativeProfile.OnFoot is not {} onFoot||onFoot.Suits.ValueKind!=JsonValueKind.Array)throw Refuse(404,"Suit not found.","no-inventory");
        var suits=JsonNode.Parse(onFoot.Suits.GetRawText())!.AsArray();
        var suit=suits.OfType<JsonObject>().FirstOrDefault(value=>value["uid"] is JsonValue id&&id.TryGetValue<ulong>(out var value2)&&value2==uid)
            ??throw Refuse(404,"Suit not found.","suit");
        if(Text(suit["name"])=="FlightSuit" && suit["slots"] is JsonObject slots)
            return EquipFlightClothing(onFoot,suits,suit,slots,uid,slot,moduleId,cosmeticName);
        if(!CosmeticSlots.Contains(slot)||moduleId==0)
            throw new NativeDataException(400,"Invalid native suit cosmetic.");
        if(suit["slotsConfig"] is not JsonObject config||suit["modules"] is not JsonObject modules||!config.ContainsKey(slot)||!modules.ContainsKey(slot))
            throw Refuse(409,"This suit has no cosmetic slot of that name.","slot");
        var name=ImportedName(suits,moduleId)??CosmeticNames.GetValueOrDefault(moduleId)??cosmeticName?.Invoke(moduleId)
            ??throw Refuse(404,"Unknown suit cosmetic.","module");
        if(slot.StartsWith("SuitDecal_",StringComparison.Ordinal)!=name.StartsWith("Humanoid_Decal_",StringComparison.Ordinal))throw Refuse(409,"That cosmetic does not fit this slot.","fit");
        var id=Number(moduleId);
        if(config[slot] is JsonObject worn&&worn["id"]?.GetValueKind()==JsonValueKind.String&&worn["id"]!.GetValue<string>()==id)return new JsonObject{["suit"]=suit.DeepClone()};
        // Captured slotsConfig and module entries of a fitted cosmetic (the other members as every captured cosmetic slot carries them).
        config[slot]=new JsonObject{["name"]=name,["id"]=id,["uid"]=0,["cosmetics"]=true,["moduleConfig"]=true};
        modules[slot]=new JsonObject{["module"]=new JsonObject
        {
            ["id"]=moduleId,["uid"]=0,["name"]=name,["value"]=0,["unloaded"]=0,["free"]=true,["health"]=1_000_000,["on"]=true,["priority"]=1,["excess"]=0,
            ["default"]=new JsonObject{["id"]=moduleId,["name"]=name,["cost"]=0}
        }};
        onFoot.Suits=JsonSerializer.SerializeToElement(suits,CoreJsonContext.Default.JsonNode);
        OfflineDiagnostics.Current?.Write("info","business.onfoot","vendor.equip","Suit cosmetic equipped.",
            new Dictionary<string,string?>{["slot"]=slot,["moduleId"]=id});
        return new JsonObject{["suit"]=suit.DeepClone()};
    }
    // The flight suit has a string id in inventory and a flat numeric module in each matching loadout.
    // Unlike EVA equipment it has no nested "module" or populated slotsConfig.
    private static JsonObject EquipFlightClothing(NativeOnFootInventory inventory,JsonArray suits,JsonObject suit,JsonObject slots,
        ulong uid,string slot,uint requested,Func<uint,string?>? cosmeticName)
    {
        if(!NativeFlightSuit.ClothingSlot(slot)||!slots.ContainsKey(slot))
            throw Refuse(409,"This flight suit has no such cosmetic slot.","slot",("slot",slot));
        // An empty selection restores essential clothing and clears optional pieces.
        var id=requested!=0?requested:NativeFlightSuit.DefaultClothing(slot);
        var entry=new JsonObject();
        if(id!=0)
        {
            var name=ImportedName(suits,id)??CosmeticNames.GetValueOrDefault(id)??cosmeticName?.Invoke(id)
                ??throw Refuse(404,"Unknown flight suit cosmetic.","module",("slot",slot),("moduleId",Number(id)));
            if(!NativeFlightSuit.Fits(slot,name))
                throw Refuse(409,"That cosmetic does not fit this flight suit slot.","fit",("slot",slot),("moduleId",Number(id)));
            entry=new JsonObject{["name"]=name,["id"]=Number(id),["cosmetics"]=true};
        }
        slots[slot]=entry;
        var loadouts=inventory.Loadouts.Select(value=>JsonNode.Parse(value.GetRawText())!.AsObject()).ToList();
        foreach(var loadout in loadouts)
        {
            if(Uid(loadout)!=uid||Text(loadout["name"])!="FlightSuit")continue;
            if(loadout["modules"] is not JsonObject modules)throw Refuse(409,"Invalid flight suit loadout.","slots");
            modules[slot]=NativeFlightSuit.ClothingModule(entry);
        }
        Assign(inventory,Validate(inventory,suits:suits,loadouts:loadouts));
        OfflineDiagnostics.Current?.Write("info","business.onfoot","vendor.equip","Flight suit cosmetic updated.",
            new Dictionary<string,string?>{["slot"]=slot,["moduleId"]=Number(id),["reset"]=(requested==0).ToString()});
        PresentFlightClothing(suit);
        return new JsonObject{["suit"]=suit.DeepClone()};
    }

    // Preview: the designer consumes the equipped configuration of EVA suits. Supply this
    // view on both response paths, while keeping the flight suit's saved slots unchanged.
    internal static void PresentFlightClothing(JsonObject suit)
    {
        if(Text(suit["name"])!="FlightSuit"||suit["slots"] is not JsonObject slots)return;
        var config=suit["slotsConfig"] as JsonObject;
        var modules=suit["modules"] as JsonObject;
        foreach(var (key,value) in slots)
        {
            if(!NativeFlightSuit.ClothingSlot(key)||value is not JsonObject item)continue;
            if(config is null)suit["slotsConfig"]=config=new JsonObject();
            if(modules is null)suit["modules"]=modules=new JsonObject();
            if(item.Count==0)
            {
                config[key]=new JsonObject();
                modules[key]=new JsonObject();
                continue;
            }
            if(!uint.TryParse(Text(item["id"]),NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0||
               Text(item["name"]) is not {} name||!NativeFlightSuit.Fits(key,name))continue;
            config[key]=CosmeticConfig(id,name);
            modules[key]=CosmeticModule(id,name);
        }
    }

    /// <summary>The name of a cosmetic id some imported suit already wears, else null.</summary>
    private static string? ImportedName(JsonArray suits,uint moduleId)
    {
        var id=Number(moduleId);
        foreach(var suit in suits.OfType<JsonObject>())
            if((Text(suit["name"])=="FlightSuit"?suit["slots"]:suit["slotsConfig"]) is JsonObject config)
                foreach(var (_,entry) in config)
                    if(entry is JsonObject slot&&slot["id"] is JsonValue value&&value.GetValueKind()==JsonValueKind.String&&value.GetValue<string>()==id
                        &&slot["name"] is JsonValue name&&name.GetValueKind()==JsonValueKind.String&&name.GetValue<string>() is {Length:>0} text&&text.StartsWith("Humanoid_",StringComparison.Ordinal))
                        return text;
        return null;
    }
    /// <summary>
    /// EVIDENCE: (id, name) pairs of suit cosmetics fitted in captured official documents (savegame suits, equip replies, loadouts): game catalogue
    /// definitions, no conflict across captures. The "Humanoid_" prefix is omitted here. Not a complete catalogue (the game files do not list it).
    /// </summary>
    internal static readonly IReadOnlyDictionary<uint,string> CosmeticNames=Pairs(
        "128978336=BaseSuit_FreePack01Black;128978337=BaseSuit_FreePack01Blue;128978338=BaseSuit_FreePack01Green;128978339=BaseSuit_FreePack01Grey;"
        +"128978340=BaseSuit_FreePack01Red;128978341=BaseSuit_FreePack01White;128980723=EVASuit_Sal01Day1C1_Head;128980729=EVASuit_Sal01Day1C1_Suit;"
        +"128980732=EVASuit_Qst01Day1C1_ArmR;128980733=EVASuit_Qst01Day1C1_Legs;128980734=EVASuit_Qst01Day1C1_Head;128980735=EVASuit_Qst01Day1C1_ShoulderL;"
        +"128980736=EVASuit_Qst01Day1C1_ShoulderR;128980737=EVASuit_Qst01Day1C1_Suit;128980751=EVASuit_Skr01Day1C1_Head;128980754=EVASuit_Skr01Day1C1_Legs;"
        +"128980757=EVASuit_Skr01Day1C1_Suit;128980758=EVASuit_Skr01Day1C1_UpperBody;128980844=EVASuit_ExoBio01_Head;128980856=EVASuit_ExoBio02_Suit;"
        +"128980869=EVASuit_Merc01_KneeL;128980870=EVASuit_Merc01_KneeR;128980879=EVASuit_Merc02_KneeL;128980880=EVASuit_Merc02_KneeR;128980884=EVASuit_Merc02_Suit;"
        +"128980896=Decal_CombatHarmless_Red_Left;128980905=Decal_CombatNovice_Blue_Left;128980912=Decal_CombatExpert_Red_Left;128980926=Decal_CombatDeadly_Black_Left;"
        +"128980930=Decal_CombatElite_Black_Left;128981022=Decal_Imperial01_Black_Left;128981027=Decal_Imperial02_White_Left;128981031=Decal_Pirate01_White_Left;"
        +"128981041=Decal_Pirate04_Blue_Left;128981065=Decal_CombatNovice_Blue_Right;128981068=Decal_CombatCompetent_Red_Right;128981090=Decal_CombatElite_Black_Right;"
        +"128981182=Decal_Imperial01_Black_Right;128981190=Decal_Pirate01_Black_Right;128981191=Decal_Pirate01_White_Right;128981201=Decal_Pirate04_Blue_Right;"
        +"128981863=EVASuit_Qst01Day1C2_Head;128981867=EVASuit_Qst01Day1C2_Suit;128981871=EVASuit_Qst01Day1C3_Head;128981873=EVASuit_Qst01Day1C3_ShoulderL;"
        +"128981874=EVASuit_Qst01Day1C3_ShoulderR;128981875=EVASuit_Qst01Day1C3_Suit;128981885=EVASuit_Sal01Day1C2_Suit;128981889=EVASuit_Sal01Day1C3_Head;"
        +"128981890=EVASuit_Sal01Day1C3_KneeL;128981906=EVASuit_Skr01Day1C2_UpperBody;128981907=EVASuit_Skr01Day1C3_ArmL;128981908=EVASuit_Skr01Day1C3_ArmR;"
        +"128981909=EVASuit_Skr01Day1C3_Head;128981912=EVASuit_Skr01Day1C3_Legs;128981916=EVASuit_Skr01Day1C3_UpperBody;128982344=EVASuit_Skr02StyleA_C3_UpperBody;"
        +"128982691=Decal_TripleElite_Blue_Left;128982692=Decal_TripleElite_Blue_Right;128982696=Decal_TripleElite_White_Right;128982793=FlightSuit_Helmet;"
        +"128982794=FlightSuit_Helmet2;128984343=EVASuit_Wth03_StyleA_C1_ArmL;128984344=EVASuit_Wth03_StyleA_C1_ArmR;128984345=EVASuit_Wth03_StyleA_C1_Head;"
        +"128984346=EVASuit_Wth03_StyleA_C1_Legs;128984347=EVASuit_Wth03_StyleA_C1_ShoulderL;128984348=EVASuit_Wth03_StyleA_C1_ShoulderR;"
        +"128984350=EVASuit_Wth03_StyleA_C1_Suit_Tactical;128984351=EVASuit_Wth03_StyleA_C1_Suit_Utility;128984352=EVASuit_Wth03_StyleA_C1_UpperBody;"
        +"128984393=EVASuit_Wth03_StyleA_C6_ArmL;128984394=EVASuit_Wth03_StyleA_C6_ArmR;128984395=EVASuit_Wth03_StyleA_C6_Head;128984396=EVASuit_Wth03_StyleA_C6_Legs;"
        +"128984397=EVASuit_Wth03_StyleA_C6_ShoulderL;128984398=EVASuit_Wth03_StyleA_C6_ShoulderR;128984401=EVASuit_Wth03_StyleA_C6_Suit_Utility;"
        +"128984402=EVASuit_Wth03_StyleA_C6_UpperBody;128984977=EVASuit_Qst03StyleD_C3_ArmL;128984979=EVASuit_Qst03StyleD_C3_Head;128984980=EVASuit_Qst03StyleD_C3_Legs;"
        +"128984981=EVASuit_Qst03StyleD_C3_ShoulderL;128984982=EVASuit_Qst03StyleD_C3_ShoulderR;128984984=EVASuit_Qst03StyleD_C3_UpperBody;128988410=EVASuit_Cos_Ren_C1_Legs;"
        +"128988427=EVASuit_Cos_Rog_C3_UpperBody;128988430=EVASuit_Cos_Rog_C5_Legs;128988431=EVASuit_Cos_Rog_C5_UpperBody;128988752=EVASuit_Pum_A_C4_Head;"
        +"128990094=EVASuit_Pum_A_C3_Suit_Utility;129002248=EVASuit_Sno_A_C1_Head;129012338=EVASuit_Nom_B_C4_Head;129012340=EVASuit_Nom_B_C4_Legs;"
        +"129012343=EVASuit_Nom_B_C4_Suit_Tactical;129012345=EVASuit_Nom_B_C4_UpperBody;129012348=EVASuit_Nom_B_C5_Head;129012364=EVASuit_Nom_B_C6_Suit_Utility;"
        +"129041391=EVASuit_Empire01_ArmL;129041392=EVASuit_Empire01_ArmR;129041393=EVASuit_Empire01_Head;129041394=EVASuit_Empire01_KneeL;129041395=EVASuit_Empire01_KneeR;"
        +"129041396=EVASuit_Empire01_Legs;129041397=EVASuit_Empire01_ShoulderL;129041398=EVASuit_Empire01_ShoulderR;129041399=EVASuit_Empire01_Suit;"
        +"129041403=EVASuit_Empire01_UpperBody;129041417=EVASuit_Ind01_ArmL;129041418=EVASuit_Ind01_ArmR;129041419=EVASuit_Ind01_Head;129041422=EVASuit_Ind01_Legs;"
        +"129041423=EVASuit_Ind01_ShoulderL;129041424=EVASuit_Ind01_ShoulderR;129041425=EVASuit_Ind01_Suit;129041429=EVASuit_Ind01_UpperBody");
    private static Dictionary<uint,string> Pairs(string table)=>table.Split(';').Select(pair=>pair.Split('='))
        .ToDictionary(pair=>uint.Parse(pair[0],CultureInfo.InvariantCulture),pair=>"Humanoid_"+pair[1]);

    private static ulong ULong(IReadOnlyDictionary<string,string> query,string field)
        =>ulong.TryParse(NativeProfileData.Field(query,field),NumberStyles.None,CultureInfo.InvariantCulture,out var value)&&value!=0?value:throw new NativeDataException(400,"Invalid native field: "+field);
    private static string Number(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
    /// <summary>vendor.refused: reason and status, plus optional bounded detail fields (numbers or client slot names; never identity fields).</summary>
    private static NativeDataException Refuse(int status,string message,string reason,params (string Key,string Value)[] details)
    {
        var fields=new Dictionary<string,string?>{["reason"]=reason,["httpStatus"]=status.ToString(CultureInfo.InvariantCulture)};
        foreach(var (key,value) in details)fields[key]=new string(value.Take(64).Select(ch=>ch is >=' ' and <='~'?ch:'?').ToArray());
        OfflineDiagnostics.Current?.Write("warning","business.onfoot","vendor.refused",message,fields);
        return new(status,message);
    }
    /// <summary>vendor.route.unserved / vendor.items.empty: route, method, query fields (identity and token fields dropped) and the bounded body text.</summary>
    private static void Log(string level,string code,string message,string path,string method,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(OfflineDiagnostics.Current is not {} log)return;
        var fields=new Dictionary<string,string?>{["path"]=path,["method"]=method,["queryFields"]=string.Join(",",query.Keys),["bodyBytes"]=body.Length.ToString(CultureInfo.InvariantCulture)};
        foreach(var (key,value) in query)if(key is not("cmdrId" or "fTime" or "machineId" or "machineToken" or "authToken" or "language"))fields["q."+key]=value.Length<=256?value:value[..256];
        if(body.Length>0)
        {
            try{fields["body"]=new UTF8Encoding(false,true).GetString(body,0,Math.Min(body.Length,2048));}
            catch(DecoderFallbackException){fields["bodyHex"]=Convert.ToHexStringLower(body.AsSpan(0,Math.Min(body.Length,256)));}
        }
        try{log.Write(level,"business.onfoot",code,message,fields);}catch(ArgumentException){}
    }
}
