using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DangerouslyOffline.Client.Storage;
using DangerouslyOffline.Core.Economy;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// Market lookup (system, market), the server price list, pack systems (names and coordinates), the server clock
/// (unix seconds) and the optional module catalogue (EDO_MODULE_CATALOGUE). Lookups may return null; a null clock is the system clock.
/// </summary>
internal sealed record ShipyardCatalogue(Func<ulong,ulong,EconomyMarket?> Market,Func<NativeReferencePrices?> Prices,
    Func<ulong,SystemEconomy?>? Systems=null,Func<long>? Clock=null,Func<NativeModuleCatalogue?>? Modules=null,
    Func<uint,NativeStoreServices.CosmeticItem?>? Cosmetics=null,Func<string,NativeStoreBundles.Loadout?>? Bundles=null,
    Func<AccountState,NativeStoreServices.CosmeticItem,bool>? Owns=null,Func<ulong,ulong,uint?>? StationBody=null,
    NativeLockedModules? Locked=null,Func<ulong,ulong,NativeLocationStringValue?>? SurfacePort=null,NativePowerplayRewards? Powerplay=null,
    Func<NativeReferencePrices?>? LawAndDisorderPrices=null,Func<string,NativeStoreBundles.Loadout?>? LawAndDisorderBundles=null,
    Func<uint,NativeStoreServices.CosmeticItem?>? LawAndDisorderCosmetics=null)
{
    /// <summary>
    /// The catalogue as <paramref name="account"/>'s client build sees it (docs/v2/V2-CONTENT.md, <see cref="NativeContentBuild"/>). A legacy
    /// (334925) commander gets this very catalogue, unchanged. A 337337 commander gets the price list with the 4.5 supplement
    /// (<see cref="LawAndDisorderPrices"/>, EDO_REFERENCE_PRICES_337337) and the Kill Warrant Scanner withdrawn
    /// (<see cref="NativeReferencePrices.LawAndDisorder"/>), store bundles resolved from the 4.5 loadouts document first, and cosmetic fits resolved
    /// through the 4.5 documents first (<see cref="LawAndDisorderCosmetics"/>, NativeStoreServices.FindCosmetic45, which falls back to the legacy ones).
    /// </summary>
    internal ShipyardCatalogue For(AccountState account)
    {
        if(!NativeContentBuild.LawAndDisorder(account))return this;
        var basePrices=Prices;var supplement=LawAndDisorderPrices;var bundles=Bundles;var v2Bundles=LawAndDisorderBundles;
        return this with
        {
            Prices=()=>basePrices() is {} prices?prices.LawAndDisorder(supplement?.Invoke()):null,
            Bundles=v2Bundles is null?bundles:sku=>v2Bundles(sku)??bundles?.Invoke(sku),
            Cosmetics=LawAndDisorderCosmetics??Cosmetics,
            LawAndDisorderPrices=null,LawAndDisorderBundles=null,LawAndDisorderCosmetics=null
        };
    }
    /// <summary>Where a ship parked at a surface market stands (<see cref="NativeShipyardServices.SurfacePlacement"/>): the market's served arrival
    /// frame and whether the pack lists it as a surface market.</summary>
    internal NativeShipyardServices.SurfacePlacement Surface=>new(SurfacePort,(system,market)=>Market(system,market)?.IsSurface==true);
    /// <summary>The commander's technology broker unlocks, plus the EDO_LOCKED_MODULES set when that policy is on (the ledger is not written).</summary>
    /// <remarks>Powerplay S2: plus the power module families the commander's rank unlocks now (NativePowerplayRewards; none after a leave or on probation).</remarks>
    internal IReadOnlyCollection<string> Unlocked(AccountState account)
    {
        var unlocked=Locked?.Merge(account.NativeProfile.TechBrokerModules)??account.NativeProfile.TechBrokerModules;
        return Powerplay?.Modules(account) is {Count:>0} power?unlocked.Concat(power).Distinct(StringComparer.OrdinalIgnoreCase).ToArray():unlocked;
    }
    /// <summary>The weapon cost multiplier (Powerplay weaponModuleCost) of the commander in the system; 1 without a perk.</summary>
    internal double WeaponMultiplier(AccountState? account,ulong system)=>account is null||Powerplay is null?1:Powerplay.WeaponMultiplier(account,system);
    /// <summary>Whether the commander owns the store item: the entitlement set (NativeCosmetics.Owns), else the ARX ledger alone.</summary>
    internal bool OwnsCosmetic(AccountState account,NativeStoreServices.CosmeticItem item)=>Owns?.Invoke(account,item)??NativeStoreServices.OwnsCosmetic(account,item);
    /// <summary>The staged loadout behind a ship-bundle loadout sku (NativeStoreBundles.Resolve), or null.</summary>
    internal NativeStoreBundles.Loadout? Bundle(string sku)=>Bundles?.Invoke(sku);
    /// <summary>The staged ARX store item (sku, item_name) that grants cosmetic module <paramref name="id"/>, or null.</summary>
    internal NativeStoreServices.CosmeticItem? Cosmetic(uint id)=>Cosmetics?.Invoke(id);
    internal NativeModuleCatalogue? ModuleCatalogue()=>Modules?.Invoke();
    internal static readonly ShipyardCatalogue None=new((_,_)=>null,()=>null);
    internal long Now()=>Clock?.Invoke()??DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal SystemEconomy? System(ulong address)=>address==0?null:Systems?.Invoke(address);
}

/// <summary>
/// Shipyard and outfitting routes over the owned fleet in the native save.
/// Stored ships at other stations are vessels whose MarketLocation names that
/// market; stored modules are NativeCommanderSave.StoredModules. Ship and module
/// purchases are priced by the server: offers are the economy pack market's
/// shipyard/outfitting ids that the reference price list prices, at exactly the
/// listed price (no station or rank discount). Without both, offer lists are
/// empty and purchases are refused (409). See
/// testing_tools/living-world/backend/SHIPYARD-PRICES.md. Launch bays (fighter
/// specialise, vehicle launch/dock) follow testing_tools/living-world/backend/LAUNCHBAY.md.
/// </summary>
internal static class NativeShipyardServices
{
    internal const string ShipsList="/2.0/elite/shipyard/ships/list",Sell="/2.0/elite/shipyard/ships/sell",Buy="/2.0/elite/shipyard/ships/buy",
        Swap="/2.0/elite/shipyard/ships/swap",Transfer="/2.0/elite/commander/ship/transfer",ModulesList="/2.0/elite/shipyard/modules/list",
        ModulesTrade="/2.0/elite/shipyard/modules/trade",ModulesTransfer="/2.0/elite/shipyard/modules/transfer",Specialise="/2.0/elite/shipyard/vehiclebay/specialise",
        Launch="/2.0/elite/vehicle/launch",Dock="/2.0/elite/vehicle/dock",FighterDeath="/2.0/elite/fighter/death",
        Redeem="/2.0/elite/shipyard/bundles/redeem",
        // In the client's route table, never captured, no reply shape known (CARRIER-CONTRACTS.md section 6: possibly the CLEAN AND STORE request).
        ModulesStore="/2.0/elite/shipyard/modules/store";
    /// <summary>Local storage capacity reported by modules/list; matches the stored-module validator bound.</summary>
    internal const int StorageCapacity=600; // official storageCapacity (commander/storedmodules, full-20261027-004142)

    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,ShipyardCatalogue? catalogue=null)
    {
        var shop=(catalogue??ShipyardCatalogue.None).For(account);
        if(path is not(ShipsList or Sell or Buy or Swap or Transfer or ModulesList or ModulesTrade or ModulesTransfer or Specialise or Launch or Dock or FighterDeath or Redeem
            or ModulesStore))return null;
        NativeProfileData.OwnCommander(account,query);
        // modules/store may carry a body (its shape is unknown: it is logged, never refused).
        if(path!=ModulesStore)NativeProfileData.NoBody(body);
        if(path is Sell or Buy or Swap or ModulesTrade or ModulesTransfer or Specialise or Launch or Dock or Redeem||path is Transfer&&method=="PUT")NativeCombatServices.RequireAlive(account);
        switch(path)
        {
            case ShipsList:
            {
                NativeProfileData.Verb(method,"GET");var save=Current(account);var market=ULong(query,"marketId");
                // Only buildable, priced hulls are offered; no pack market or price list is a real zero-offer list.
                var ships=new XElement("ships");var unavailable=new XElement("unavailableShips");var current=CurrentShip(save);
                if(Offers(shop,save,market) is {} offers)
                {
                    var stock=offers.Prices.ShipyardStock(offers.Market);
                    foreach(var id in stock)
                        if(offers.Prices.Ships.TryGetValue(id,out var offer)&&Listed(save,offer,offers.Prices,current,out var vessel))
                        {
                            // EVIDENCE (full-20261027-004142, full-20261026-192450): a stocked navy hull above the commander's rank is listed under
                            // unavailableShips as id, name, basevalue, an empty sku, unavailableReason "Insufficient Rank", factionId, requiredRank,
                            // modules, fixedModules (NativeRankRewards). At or above the rank it is an ordinary offer.
                            if(NativeRankRewards.ShipLock(account,offer.Name) is {} rule)
                                unavailable.Add(new XElement("ship",new XElement("id",offer.Id),new XElement("name",offer.Name),new XElement("basevalue",offer.BaseValue),
                                    new XElement("sku"),new XElement("unavailableReason",NativeRankRewards.InsufficientRank),
                                    new XElement("factionId",NativeRankRewards.NavyFaction(rule.Navy)),new XElement("requiredRank",rule.Rank),
                                    OfferSlots("modules",vessel.Modules),OfferSlots("fixedModules",vessel.FixedModules)));
                            else ships.Add(new XElement(offer.Name,new XElement("id",offer.Id),new XElement("name",offer.Name),new XElement("basevalue",offer.BaseValue),new XElement("sku"),
                                OfferSlots("modules",vessel.Modules),OfferSlots("fixedModules",vessel.FixedModules)));
                        }
                    // Captured: every other hull of the price list is listed as <ship> with unavailableReason "Unavailable" (a station without a
                    // shipyard lists all of them). Faction-locked hulls are not modelled.
                    var sold=stock.ToHashSet();
                    foreach(var offer in offers.Prices.Ships.Values.Where(value=>!sold.Contains(value.Id)).OrderBy(value=>value.Id))
                        if(Listed(save,offer,offers.Prices,current,out var vessel))
                            unavailable.Add(new XElement("ship",new XElement("id",offer.Id),new XElement("name",offer.Name),new XElement("basevalue",offer.BaseValue),
                                new XElement("unavailableReason","Unavailable"),OfferSlots("modules",vessel.Modules),OfferSlots("fixedModules",vessel.FixedModules)));
                }
                // Shipyard contracts delivered to this owned carrier (CARRIER-CONTRACTS.md): each hull type once, at basevalue 1 (the price paid at the order).
                var now=shop.Now();
                if(market is {} here&&shop.Prices() is {} contractPrices)
                    foreach(var contract in NativeCarrierContractRules.Stock(account,here,now,NativeCarrierContract.Ship).DistinctBy(value=>value.ItemId))
                        if(contractPrices.Ships.TryGetValue(contract.ItemId,out var offer)&&Listed(save,offer,contractPrices,current,out var vessel))
                        {
                            ships.Elements().Where(element=>element.Element("id")?.Value==offer.Id.ToString(CultureInfo.InvariantCulture)).Remove();
                            unavailable.Elements().Where(element=>element.Element("id")?.Value==offer.Id.ToString(CultureInfo.InvariantCulture)).Remove();
                            ships.Add(new XElement(offer.Name,new XElement("id",offer.Id),new XElement("name",offer.Name),new XElement("basevalue",NativeCarrierContractRules.CollectPrice),
                                new XElement("sku"),OfferSlots("modules",vessel.Modules),OfferSlots("fixedModules",vessel.FixedModules)));
                        }
                // Captured: ownedShips are the commander's ships at this station, the current one included; ships in transit are only counted.
                var owned=save.Snapshot.Vessels.Where(ship=>ship.ParentShipId is null&&InTransit(save,ship.Id,now) is null
                    &&(ship.MarketLocation?.MarketId==market||ship.Id==current.Id&&save.OnFoot?.MarketId is null));
                var transit=save.Snapshot.Vessels.Count(ship=>ship.ParentShipId is null&&InTransit(save,ship.Id,now) is not null);
                // discount_list is not emitted (no discounts, see SHIPYARD-PRICES.md).
                return XmlReply(new XElement("data",new XElement("tax_rate",0),ships,Bundles(account,save,shop),new XElement("numShipsInTransit",transit),unavailable,
                    new XElement("currentShipId",current.Id),Xml("currentShip",YardShip(account,ListedShip(save,current,shop,false,account.NativeMining))),new XElement("currentShipBuyoutCost",0),
                    new XElement("currentShipStorageCost",0),new XElement("ownedShips",owned.Select(ship=>Xml("ship",YardShip(account,ListedShip(save,ship,shop,true,account.NativeMining)))))));
            }
            case Transfer when method=="PUT":return TransferShip(account,query,shop);
            case Transfer:
            {
                NativeProfileData.Verb(method,"GET");var save=Current(account);var market=ULong(query,"marketId");
                if(query.TryGetValue("squadronsUse",out var squadrons)&&squadrons is not("0" or "1"))throw new NativeDataException(400,"Invalid squadron selection.");
                var now=shop.Now();var remote=new JsonObject();
                foreach(var ship in save.Snapshot.Vessels)
                {
                    if(ship.ParentShipId is not null||ship.Id==save.Snapshot.CurrentVesselId&&save.OnFoot?.MarketId is null)continue;
                    var transit=InTransit(save,ship.Id,now);
                    // Captured: a delivered ship at this market is local (not listed); one still in transit is listed here.
                    if(transit is null&&ship.MarketLocation?.MarketId==market)continue;
                    var entry=RemoteShip(save,ship,shop);
                    if(transit is not null){entry["shipInTransit"]=true;entry["transitArrival"]=transit.Arrival;}
                    else
                    {
                        var quote=Quote(save,ship,shop);
                        entry["transferDistance"]=quote.Distance;entry["transferCost"]=quote.Cost;entry["transferTime"]=quote.Time;
                    }
                    remote[Key(ship.Id)]=entry;
                }
                return NativeDataReply.Json(new JsonObject{["remoteShips"]=remote});
            }
            case Sell:
            {
                NativeProfileData.Verb(method,"PUT");var save=Current(account);
                var market=ULong(query,"marketId");var id=ShipId(query,"ownedShipId");
                var ship=save.Snapshot.Vessels.SingleOrDefault(value=>value.Id==id)??throw new NativeDataException(404,"Private vessel not found.");
                // POLICY (ship/destroyed/vacant): a destroyed ship is never sold, swapped into or transferred; only a rebuy replaces it.
                if(!ship.Alive)throw new NativeDataException(409,"The vessel is destroyed; only a rebuy replaces it.");
                if(ship.Id==save.Snapshot.CurrentVesselId||ship.Id==save.Snapshot.ParentVesselId||save.Snapshot.Vessels.Count<2
                    ||save.Snapshot.Vessels.Any(value=>value.ParentShipId==ship.Id))
                    throw new NativeDataException(409,"The current, parent or last vessel cannot be sold.");
                if(InTransit(save,ship.Id,shop.Now()) is not null)throw new NativeDataException(409,"The vessel is still in transit.");
                // A remote sale names the station where that ship is stored.
                if(ship.MarketLocation?.MarketId!=market)throw new NativeDataException(409,"The vessel is not stored at that market.");
                var credits=checked(save.Snapshot.Credits+(long)SaleValue(ship));
                var candidate=WithoutVessel(save with
                {
                    Snapshot=save.Snapshot with{Credits=credits,Vessels=save.Snapshot.Vessels.Where(value=>value.Id!=ship.Id).ToArray()}
                },ship.Id);
                Commit(account,candidate);
                // OWNER RULE (2026-11-21, POLICY): the sold ship's hold and cabins leave with it; a mission whose cargo or passengers were aboard fails.
                // The failure penalty may change the balance (a depot fine for units in that hold): the reply carries the balance after it.
                if(NativeMissionServices.MissionHoldLost(account,ship,shop.Now(),"sold",death:false)>0){candidate=Current(account);credits=candidate.Snapshot.Credits;}
                return XmlReply(Balance(candidate,credits));
            }
            case Buy:
            {
                // Bays of existing ships take their ids before the new hull's.
                NativeProfileData.Verb(method,"PUT");var save=NativeLaunchbay.Reconcile(Current(account));var market=ULong(query,"marketId");
                var name=NativeProfileData.Field(query,"shipName");var finalCredits=Long(query,"finalCredits");
                var transferCargo=Flag(query,"transferCargo",required:false);
                // finalQty is parsed only: captures show it need not equal the transferred cargo quantity.
                if(query.ContainsKey("finalQty"))Long(query,"finalQty",0,int.MaxValue);
                // replace=1 is the part exchange ("Exchange current ship"): the current ship is sold with the purchase (see TradeIn below).
                var replace=Flag(query,"replace",required:false);
                var current=CurrentShip(save);
                RequireShipyardMarket(save,market);
                if(save.Snapshot.ParentVesselId!=current.Id)throw new NativeDataException(409,"A launched vehicle cannot buy a ship.");
                if(replace)
                {
                    RequireTradeInHere(save,current,market,shop.Now());
                    // A retry is matched only once the commander and the ship are verifiably here (the new hull of a completed trade-in is).
                    if(TradeInReplay(account,save,current,market,name,finalCredits,shop.Now(),shop) is {} replay)return replay;
                    RequireTradeIn(account,save,current,transferCargo);
                }
                // A shipyard contract delivered to this owned carrier sells its hull for 1 Cr (the price was charged at the order); the ship keeps its list value.
                var contract=NativeCarrierContractRules.Stock(account,market,shop.Now(),NativeCarrierContract.Ship)
                    .FirstOrDefault(value=>string.Equals(value.Symbol,name,StringComparison.OrdinalIgnoreCase));
                ReferenceShip? offer;NativeReferencePrices shipPrices;long charge;
                if(contract is not null)
                {
                    shipPrices=shop.Prices()??throw new NativeDataException(409,"No local shipyard price data for this market.");
                    offer=shipPrices.Ships.GetValueOrDefault(contract.ItemId)??throw new NativeDataException(409,"The contracted ship has no local price data.");
                    charge=NativeCarrierContractRules.CollectPrice;
                }
                else
                {
                    var offers=Offers(shop,save,market)??throw new NativeDataException(409,"No local shipyard price data for this market.");
                    offer=offers.Prices.Ship(name);shipPrices=offers.Prices;
                    if(offer is null||!offers.Prices.ShipyardStock(offers.Market).Contains(offer.Id))throw new NativeDataException(409,"That ship is not sold at this market.");
                    // A navy hull needs the navy rank (NativeRankRewards); a shipyard contract above (the black market) does not.
                    if(NativeRankRewards.ShipLock(account,offer.Name) is {} rule)throw new NativeDataException(409,"That ship needs a higher "+rule.Navy+" navy rank.");
                    charge=offer.BaseValue;
                }
                // A trade-in keeps the fleet size (one ship out, one in).
                if(!replace&&save.Snapshot.Vessels.Count>=MaximumVessels)throw new NativeDataException(409,"The private fleet is full.");
                var floor=Math.Max(save.VesselIdHighWater,save.Snapshot.Vessels.Max(value=>value.Id));
                if(floor>=uint.MaxValue-1)throw new NativeDataException(409,"Native vessel identities are exhausted.");
                var id=floor+1;
                var destination=Berth(account,save,current,market,shop);
                if(Build(save,offer,shipPrices,id,destination,out var vessel,out var definitions) is {} reason)throw new NativeDataException(409,reason);
                var sale=replace?checked((long)SaleValue(current)):0;
                var credits=replace?SettleTradeIn(offer.Name,save.Snapshot.Credits,charge,sale,finalCredits):Settle(save.Snapshot.Credits,charge,finalCredits);
                var outgoing=current;
                if(transferCargo&&HoldInReach(current,market)&&current.Cargo.Count>0)
                {
                    var merged=MergeCargo(current.Cargo);
                    if(merged.Sum(row=>(long)row.Quantity)>CargoCapacity(vessel))throw new NativeDataException(409,"The new vessel lacks cargo capacity for the transfer.");
                    vessel=vessel with{Cargo=merged};outgoing=current with{Cargo=[]};
                }
                // Plain buy: the old ship stays stored at this market (its MarketLocation is unchanged). Trade-in: it leaves the fleet.
                var candidate=save with
                {
                    Snapshot=save.Snapshot with{Credits=credits,CurrentVesselId=id,ParentVesselId=id,Location=vessel.Location,
                        Vessels=replace?[..save.Snapshot.Vessels.Where(value=>value.Id!=current.Id),vessel]
                            :[..save.Snapshot.Vessels.Select(value=>value.Id==outgoing.Id?outgoing:value),vessel]},
                    Catalogue=definitions,VesselIdHighWater=id,OnFoot=save.OnFoot is {} foot?foot with{VesselId=id}:null
                };
                if(replace)candidate=WithoutVessel(candidate,current.Id);
                // A bay in the default fit takes the ids right after the hull's (the sold ship's bay entries are dropped with it).
                candidate=NativeLaunchbay.Reconcile(candidate);
                Commit(account,candidate);
                var now=shop.Now();
                if(replace)
                {
                    account.NativeShipTradeIn=new(market,name,finalCredits,current.Id,id,sale,now,save.Snapshot.Credits);
                    DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","shipyard","ships.buy.tradein","Current ship traded in with the purchase.",
                        new Dictionary<string,string?>{["ship"]=offer.Name,["soldShip"]=current.Name,["price"]=Number(charge),["sale"]=Number(sale),["credits"]=Number(credits)});
                }
                // The contract closes only after the save commit succeeded; the enclosing StateStore transaction persists both.
                if(contract is not null)NativeCarrierContractRules.Collect(account,contract,now);
                return NativeDataReply.Json(new JsonObject{["credits"]=credits,["debt"]=candidate.Profile.Debt,["ship"]=ReplyShip(candidate,vessel,shop,account.NativeMining)});
            }
            case Swap:
            {
                NativeProfileData.Verb(method,"PUT");var save=Current(account);
                var market=ULong(query,"marketId");var id=ShipId(query,"ownedShipId");
                var transferCargo=Flag(query,"transferCargo",required:false);
                if(Flag(query,"replace",required:false))throw new NativeDataException(501,"Part-exchange swaps are not implemented locally.");
                var current=CurrentShip(save);
                RequireShipyardMarket(save,market);
                var target=save.Snapshot.Vessels.SingleOrDefault(value=>value.Id==id)??throw new NativeDataException(404,"Private vessel not found.");
                if(!target.Alive)throw new NativeDataException(409,"The vessel is destroyed; only a rebuy replaces it.");
                if(target.ParentShipId is not null||save.Snapshot.ParentVesselId!=current.Id)throw new NativeDataException(409,"Launchable vessels cannot be swapped.");
                if(InTransit(save,target.Id,shop.Now()) is not null)throw new NativeDataException(409,"The vessel is still in transit.");
                if(target.MarketLocation?.MarketId!=market||(target.Location.Address&0x007F_FFFF_FFFF_FFFFUL)!=save.Profile.CurrentSystem)
                    throw new NativeDataException(409,"The vessel is stored at another station.");
                if(target.Id==current.Id)return NativeDataReply.Json(new JsonObject{["ship"]=YardShip(account,ReplyShip(save,current,shop,account.NativeMining))});
                var outgoing=current;var incoming=target;
                if(transferCargo&&HoldInReach(current,market)&&current.Cargo.Count>0)
                {
                    var merged=MergeCargo(target.Cargo.Concat(current.Cargo));
                    if(merged.Sum(row=>(long)row.Quantity)>CargoCapacity(target))throw new NativeDataException(409,"The target vessel lacks cargo capacity for the transfer.");
                    incoming=target with{Cargo=merged};outgoing=current with{Cargo=[]};
                }
                var vessels=save.Snapshot.Vessels.Select(value=>value.Id==outgoing.Id?outgoing:value.Id==incoming.Id?incoming:value).ToArray();
                var candidate=NativeLaunchbay.Reconcile(save with{Snapshot=save.Snapshot with{CurrentVesselId=incoming.Id,ParentVesselId=incoming.Id,Location=incoming.Location,Vessels=vessels},
                    ShipTransits=WithoutTransit(save,incoming.Id),OnFoot=save.OnFoot is {} foot?foot with{VesselId=incoming.Id}:null});
                Commit(account,candidate);
                return NativeDataReply.Json(new JsonObject{["ship"]=YardShip(account,ReplyShip(candidate,incoming,shop,account.NativeMining))});
            }
            case ModulesList:
            {
                NativeProfileData.Verb(method,"GET");var save=Current(account);RequireDocked(save,query);
                return XmlReply(new XElement("data",ModuleOffers(shop,save,DockedMarket(save),shop.Unlocked(account),account),StorageDocument(save,shop,shop.Now()),
                    StorageSlots(save),new XElement("storageCapacity",StorageCapacity),
                    Xml("ship",YardShip(account,Ship(save,CurrentShip(save)))),VehicleOffers(shop,save,DockedMarket(save),account.NativeArx.Owned),
                    FighterOffers(shop,save,DockedMarket(save),account.NativeArx.Owned)));
            }
            case ModulesTrade:NativeProfileData.Verb(method,"PUT");return LoggedTrade(account,query,shop);
            case ModulesStore:return Unchanged(account,query,shop,"modules.store.unserved","Outfitting modules/store is not served; answered with the unchanged module document.",method,body);
            case Redeem:NativeProfileData.Verb(method,"PUT");return RedeemBundle(account,query,shop);
            case ModulesTransfer:NativeProfileData.Verb(method,"PUT");NativeProfileData.NoBody(body);return TransferModule(account,query,shop);
            case Launch:NativeProfileData.Verb(method,"PUT");return LaunchVehicle(account,query,shop);
            case Dock:NativeProfileData.Verb(method,"PUT");return DockVehicle(account,query);
            case FighterDeath:NativeProfileData.Verb(method,"PUT");return LoseFighter(account,query);
            default:NativeProfileData.Verb(method,"PUT");return SpecialiseVehicle(account,query,shop);
        }
    }

    // ---------- launch bays (testing_tools/living-world/backend/LAUNCHBAY.md) ----------
    /// <summary>
    /// Fighters are offered where outfitting is: priced variants whose loadout is known locally. An unlocked store loadout (the Nomad, its loadout
    /// sku owned) follows in the captured item shape {id, category loadout, name, cost 0, sku, stock -1, variant, restock 0, bundle 1}
    /// (EVIDENCE: modules/list 132755, after the ARX order; INFERENCE: not listed before the unlock).
    /// </summary>
    private static XElement FighterOffers(ShipyardCatalogue shop,NativeCommanderSave save,ulong? market,IReadOnlyCollection<string> owned)
    {
        var fighters=new XElement("fighters");
        if(Offers(shop,save,market) is {} offers&&offers.Market.Outfitting.Count>0)
            foreach(var fighter in offers.Prices.Fighters.Where(value=>value.Cost>0&&NativeLaunchbay.Find(value.Name,value.Variant) is {Kind:NativeLaunchbay.Fighter}))
                fighters.Add(new XElement("item",new XElement("id",fighter.Id),new XElement("category","fighter"),new XElement("name",fighter.Name),
                    new XElement("cost",fighter.Cost),new XElement("sku"),new XElement("stock",-1),new XElement("variant",fighter.Variant),new XElement("restock",fighter.Restock)));
        if(market is {} id&&shop.Market(save.Profile.CurrentSystem,id) is {Outfitting.Count:>0})
            foreach(var row in NativeLaunchbay.StoreVehiclePrices)
                if(NativeLaunchbay.Find(row.Name,row.Variant)?.BundleSku is {} sku&&owned.Contains(sku))
                    fighters.Add(new XElement("item",new XElement("id",row.Id),new XElement("category","loadout"),new XElement("name",row.Name),new XElement("cost",0),
                        new XElement("sku",sku),new XElement("stock",-1),new XElement("variant",row.Variant),new XElement("restock",row.Restock),new XElement("bundle",1)));
        return fighters;
    }
    /// <summary>
    /// modules/list <c>vehicles</c> (docs/srv/RHINO.md), captured order and shapes (EVIDENCE: every owned modules/list, e.g. full-20261117-130312):
    /// one row per planetary vehicle of <see cref="NativeLaunchbay.Vehicles"/>; a vehicle sold for credits as {id, category vehicle, name, cost, sku,
    /// stock -1, variant, restock}, every other one as {name, variant, restock}. At a market with outfitting the TestBuggy and the Scorpion are sold
    /// (<see cref="NativeLaunchbay.PricedVehicles"/>), and an unlocked Rhino store loadout (its loadout sku owned) is listed in the Nomad's captured
    /// loadout item shape {id, category loadout, name, cost 0, sku, stock -1, variant, restock 0, bundle 1} (INFERENCE: the Nomad's row in
    /// <c>fighters</c>, here in <c>vehicles</c> because the Rhino's resources/loadouts ship block has category vehicle).
    /// </summary>
    private static XElement VehicleOffers(ShipyardCatalogue shop,NativeCommanderSave save,ulong? market,IReadOnlyCollection<string> owned)
    {
        var vehicles=new XElement("vehicles");
        var outfitting=market is {} id&&shop.Market(save.Profile.CurrentSystem,id) is {Outfitting.Count:>0};
        foreach(var row in NativeLaunchbay.Vehicles)
        {
            var priced=NativeLaunchbay.PricedVehicles.FirstOrDefault(value=>value.Name==row.Name&&value.Variant==row.Variant);
            if(outfitting&&priced.Cost>0)
                vehicles.Add(new XElement("item",new XElement("id",row.Id),new XElement("category","vehicle"),new XElement("name",row.Name),new XElement("cost",priced.Cost),
                    new XElement("sku",NativeLaunchbay.VehicleSku),new XElement("stock",-1),new XElement("variant",row.Variant),new XElement("restock",row.Restock)));
            else if(outfitting&&NativeLaunchbay.Find(row.Name,row.Variant) is {BundleSku:{} sku}&&owned.Contains(sku))
                vehicles.Add(new XElement("item",new XElement("id",row.Id),new XElement("category","loadout"),new XElement("name",row.Name),new XElement("cost",0),
                    new XElement("sku",sku),new XElement("stock",-1),new XElement("variant",row.Variant),new XElement("restock",row.Restock),new XElement("bundle",1)));
            else vehicles.Add(new XElement("item",new XElement("name",row.Name),new XElement("variant",row.Variant),new XElement("restock",row.Restock)));
        }
        return vehicles;
    }
    private static NativeLaunchbayEntry Subslot(NativeCommanderSave save,uint ship,IReadOnlyDictionary<string,string> query)
    {
        var slot=NativeProfileData.Field(query,"slot");var sub=NativeProfileData.Field(query,"subslot");
        return NativeLaunchbay.Entries(save,ship).FirstOrDefault(value=>value.Slot==slot&&value.SubSlot==sub)
            ??throw new NativeDataException(404,"No launch-bay subslot is recorded there.");
    }
    /// <summary>Commits a launch-bay change, or only a pending first reconciliation; an unchanged save is not committed.</summary>
    private static void CommitBay(AccountState account,NativeCommanderSave candidate)
    {
        if(JsonSerializer.Serialize(candidate,Wire.Json)!=JsonSerializer.Serialize(Current(account),Wire.Json))Commit(account,candidate);
    }
    /// <summary>
    /// Replaces a launch-bay subslot's template (LAUNCHBAY.md, docs/srv/RHINO.md). Exactly the server price is debited; the vehicle id, rebuilds
    /// and cooldown stay. A request for the template the subslot already holds is the client's duplicate send (two identical requests
    /// 1 ms apart in the capture): it is answered from the current state without a second debit.
    /// <list type="bullet">
    /// <item>A store loadout (the Nomad in a fighter bay, a Rhino in a large SRV hangar): its loadout sku owned, price exactly 0.</item>
    /// <item>A fighter in a fighter bay: the market's reference fighter price.</item>
    /// <item>An SRV in an SRV hangar (EVIDENCE full-20261117-130312: type=testbuggy&amp;variant=starter&amp;price=4368 into Slot03_Size4 SubSlot1 of an
    /// Int_BuggyBay_Size4_Class2, credits debited by exactly the price): the modules/list vehicles cost (<see cref="NativeLaunchbay.PricedVehicles"/>).</item>
    /// </list>
    /// The vehicle must fit the bay module: same bay family, and a large hangar for the Rhino (409 otherwise).
    /// </summary>
    private static NativeDataReply SpecialiseVehicle(AccountState account,IReadOnlyDictionary<string,string> query,ShipyardCatalogue shop)
    {
        var type=NativeProfileData.Field(query,"type");var variant=NativeProfileData.Field(query,"variant");var price=Long(query,"price",0);
        var save=NativeLaunchbay.Reconcile(Current(account));var current=CurrentShip(save);
        var docked=RequireDockedAt(save,ULong(query,"marketId"));
        if(save.Snapshot.ParentVesselId!=current.Id)throw new NativeDataException(409,"A launched vehicle cannot specialise a bay.");
        var entry=Subslot(save,current.Id,query);
        var bay=current.Modules.FirstOrDefault(value=>value.Name==entry.Slot)?.Module?.Name;
        var family=NativeLaunchbay.BayLayout(bay)?.Kind??throw new NativeDataException(404,"No launch-bay subslot is recorded there.");
        // Docked means no vehicle is out: a launched flag here is stale (lost reply, vehicle destroyed) and is cleared.
        if(entry.Deployed){entry=entry with{Deployed=false,PlayerControlled=false};save=NativeLaunchbay.With(save,current.Id,entry);}
        var loadout=NativeLaunchbay.Find(type,variant);
        if(loadout is not null&&loadout.Bay==family&&!NativeLaunchbay.Accepts(bay,loadout))throw new NativeDataException(409,"That vehicle needs a large planetary vehicle hangar.");
        if(loadout is {Bundle:not null}&&loadout.Bay==family)
        {
            // EVIDENCE (full-20261031-123111): type=lander01&variant=base&price=0 into the fighter-bay subslot after the ARX order of
            // FORC_FDEV_V_LANDER01_BUNDLE_001; modules/list then listed the loadout item (category loadout, cost 0, its sku, bundle 1).
            // INFERENCE: the store loadout is unlocked by owning its loadout sku (no pre-purchase list was captured); the Rhino follows the Nomad.
            // POLICY: an outfitting service like the fighter path, so a pack market with outfitting is required; no credits move (price 0, exactly).
            if(shop.Market(save.Profile.CurrentSystem,docked) is not {Outfitting.Count:>0})throw new NativeDataException(409,"No outfitting at this market.");
            if(!account.NativeArx.Owned.Contains(loadout.BundleSku!,StringComparer.Ordinal))throw new NativeDataException(409,"That vehicle loadout is not unlocked.");
            if(price!=0)throw new NativeDataException(409,"Native vehicle price differs from the server price.");
        }
        else if(family==NativeLaunchbay.Buggy)
        {
            if(shop.Market(save.Profile.CurrentSystem,docked) is not {Outfitting.Count:>0})throw new NativeDataException(409,"No outfitting at this market.");
            var sold=NativeLaunchbay.PricedVehicles.FirstOrDefault(value=>string.Equals(value.Name,type,StringComparison.OrdinalIgnoreCase)&&value.Variant==variant);
            if(sold.Cost<=0||loadout is not {Bay:NativeLaunchbay.Buggy,Bundle:null})throw new NativeDataException(409,"That vehicle is not sold at this market.");
            if(price!=sold.Cost)throw new NativeDataException(409,"Native vehicle price differs from the server price.");
        }
        else
        {
            var offers=Offers(shop,save,docked);
            if(offers is not {} found||found.Market.Outfitting.Count==0)throw new NativeDataException(409,"No local fighter price data for this market.");
            var fighter=found.Prices.Fighter(type,variant)??throw new NativeDataException(409,"That fighter is not sold at this market.");
            if(loadout?.Kind!=NativeLaunchbay.Fighter||fighter.Cost<=0)throw new NativeDataException(409,"No local loadout is known for that fighter variant.");
            if(price!=fighter.Cost)throw new NativeDataException(409,"Native fighter price differs from the server price.");
        }
        var candidate=save;
        if(entry.Template!=loadout.Template||entry.Variant!=loadout.Variant)
        {
            if(save.Snapshot.Credits<price)throw new NativeDataException(409,"Insufficient credits for this native operation.");
            // EVIDENCE: the Nomad keeps the subslot's vehicle id (26) and reads rebuilds 6 = the Int_FighterBay_Size5_Class1 capacity (INFERENCE:
            // its infinite rebuilds fill the bay); back to a fighter the rebuilds stay. PurchasedAt dates the store loadout (POLICY: server time).
            var store=loadout.Bundle is not null;
            var capacity=NativeLaunchbay.BayLayout(current.Modules.FirstOrDefault(value=>value.Name==entry.Slot)?.Module?.Name)?.Rebuilds??entry.Rebuilds;
            // The kept weapon groups number the old vehicle's slots and its cosmetics belong to its hull: the new one starts from its own loadout.
            entry=entry with{Template=loadout.Template,Variant=loadout.Variant,PurchasedAt=store?shop.Now():null,Rebuilds=store?Math.Max(capacity,entry.Rebuilds):entry.Rebuilds,
                Firegroups=null,FiregroupSelected=null,Cosmetics=null};
            candidate=NativeLaunchbay.With(save,current.Id,entry) with{Snapshot=save.Snapshot with{Credits=save.Snapshot.Credits-price}};
        }
        CommitBay(account,candidate);
        // Slice R3: another vehicle in the subslot keeps the vehicle id but not the old vehicle's hold or refinery bins.
        if(!ReferenceEquals(candidate,save))account.NativeMining?.ForgetVehicle(entry.VehicleId);
        return XmlReply(new XElement("data",new XElement("commander",new XElement("credits",candidate.Snapshot.Credits),new XElement("debt",candidate.Profile.Debt)),
            Xml("ship",Ship(candidate,current)),Xml("vehicle",NativeLaunchbay.VehicleDocument(candidate,current.Id,entry,null))));
    }
    /// <summary>
    /// Launch from the current ship (LAUNCHBAY.md). An NPC-crewed fighter (playerControlled=0, PROVEN), a player-controlled SRV
    /// (playerControlled=1, PROVEN: rebuilds 1 → 0, reply without npcCrewId) or a player-controlled fighter (INFERRED, same path).
    /// An SRV always has its pilot aboard, so playerControlled=0 on an SRV subslot is refused (409). A player launch marks the
    /// vehicle as the one the commander pilots (the ship stays the current vessel: bay vehicles are not owned vessels here) and
    /// ends a stale on-foot state. Launching takes one rebuild; a launch while the subslot is already marked launched (a retry,
    /// or a vehicle lost without docking) takes none and is answered from the current state.
    /// </summary>
    private static NativeDataReply LaunchVehicle(AccountState account,IReadOnlyDictionary<string,string> query,ShipyardCatalogue shop)
    {
        var save=NativeLaunchbay.Reconcile(Current(account));var current=CurrentShip(save);
        var vehicleId=ShipId(query,"vehicleId");var player=Flag(query,"playerControlled");
        if(query.TryGetValue("npcCrewId",out var crew)&&crew.Length>0&&!ulong.TryParse(crew,NumberStyles.None,CultureInfo.InvariantCulture,out _))
            throw new NativeDataException(400,"Invalid native field: npcCrewId");
        if(!NativeLocationStringCodec.TryParse(NativeProfileData.Field(query,"location"),out var location))throw new NativeDataException(400,"Invalid native launch location.");
        if(save.Snapshot.ParentVesselId!=current.Id)throw new NativeDataException(409,"Only the current ship can launch its vehicles.");
        // Identity (404 subslot, 409 vehicle) before position: the bay decides which vehicle exists at all.
        var entry=Subslot(save,current.Id,query);
        if(entry.VehicleId!=vehicleId)throw new NativeDataException(409,"That vehicle is not in the named subslot.");
        if((location.Address&0x007F_FFFF_FFFF_FFFFUL)!=save.Profile.CurrentSystem)throw new NativeDataException(409,"The launch location is in another system.");
        var loadout=NativeLaunchbay.Find(entry.Template,entry.Variant)??throw new NativeDataException(409,"No local loadout is known for that vehicle.");
        // By document type: the Nomad ("buggy" in a fighter bay) is player-only too (POLICY: only a player launch of it was captured).
        if(!player&&loadout.Kind!=NativeLaunchbay.Fighter)throw new NativeDataException(409,"An SRV can only be launched with its pilot aboard.");
        if(!entry.Deployed)
        {
            // EVIDENCE: the Nomad (hasInfiniteRebuilds 1) launches with rebuilds 6 → 6 in the reply; it never takes or needs a rebuild.
            if(loadout.Bundle is null)
            {
                if(entry.Rebuilds==0)throw new NativeDataException(409,"No rebuilds remain in that bay.");
                entry=entry with{Rebuilds=entry.Rebuilds-1};
            }
            entry=entry with{Deployed=true};
        }
        entry=entry with{PlayerControlled=player};
        if(player && NativeSurfaceResume.Rover(entry) && NativeSurfaceResume.Matches(save,location))
            entry=entry with{SurfaceFrame=location};
        var candidate=player?NativeLaunchbay.Pilot(save,entry.VehicleId):save;
        candidate=NativeLaunchbay.With(candidate,current.Id,entry);
        if(player)candidate=candidate with{OnFoot=null};
        CommitBay(account,candidate);
        var vehicle=NativeLaunchbay.VehicleDocument(candidate,current.Id,entry,location,shop.Now());
        // Docking can leave refined tonnes in this Rhino when the parent ship is full.
        if(loadout.Kind==NativeLaunchbay.Buggy&&NativeSrvCargo.Refinery(loadout).Length>0
            &&account.NativeMining?.Hold(entry.VehicleId) is {Count:>0} hold)
            vehicle["cargo"]=new JsonArray(hold.Select(row=>(JsonNode)NativeCargoDocuments.Node(row)).ToArray());
        return NativeDataReply.Json(new JsonObject{["vehicle"]=vehicle,["rebuilds"]=entry.Rebuilds,
            ["legalStates"]=NativeCombatServices.LegalStates(account,"vehicle"),["currentCrew"]=new JsonArray()});
    }
    /// <summary>
    /// Returns a launched vehicle to its bay and clears its player-controlled mark. repair=1 restores the bay's rebuild capacity (captured: 5 → 6);
    /// repair=0 returns the docked fighter's own rebuild. The cooldown comes from the query.
    /// </summary>
    private static NativeDataReply DockVehicle(AccountState account,IReadOnlyDictionary<string,string> query)
    {
        var save=NativeLaunchbay.Reconcile(Current(account));
        var vehicleId=ShipId(query,"dockingVesselId");var target=ShipId(query,"targetVesselId");
        var repair=Flag(query,"repair");
        long? cargoQty=query.ContainsKey("cargoQty")?Long(query,"cargoQty",0,int.MaxValue):null;
        if(!double.TryParse(NativeProfileData.Field(query,"cooldown"),NumberStyles.Float,CultureInfo.InvariantCulture,out var cooldown)
            ||!double.IsFinite(cooldown)||cooldown is <0 or >NativeLaunchbay.MaximumCooldown)
            throw new NativeDataException(400,"Invalid native field: cooldown");
        var ship=save.Snapshot.Vessels.SingleOrDefault(value=>value.Id==target&&value.ParentShipId is null)??throw new NativeDataException(404,"Private vessel not found.");
        // Only the current carrier, in the current system, takes its fighter back; a stored ship elsewhere never does.
        if(ship.Id!=save.Snapshot.CurrentVesselId||save.Snapshot.ParentVesselId!=ship.Id
            ||(ship.Location.Address&0x007F_FFFF_FFFF_FFFFUL)!=save.Profile.CurrentSystem)
            throw new NativeDataException(409,"Only the current ship can dock its vehicles.");
        var entry=Subslot(save,ship.Id,query);
        if(entry.VehicleId!=vehicleId)throw new NativeDataException(409,"That vehicle is not in the named subslot.");
        var capacity=NativeLaunchbay.BayLayout(ship.Modules.FirstOrDefault(value=>value.Name==entry.Slot)?.Module?.Name)?.Rebuilds??entry.Rebuilds;
        var rebuilds=repair?Math.Max(capacity,entry.Rebuilds):entry.Deployed?Math.Min(capacity,entry.Rebuilds+1):entry.Rebuilds;
        entry=entry with{Deployed=false,PlayerControlled=false,Rebuilds=rebuilds,Cooldown=cooldown};
        var candidate=NativeLaunchbay.With(save,ship.Id,entry);
        // The commander comes back aboard with the vehicle: an on-foot state next to it ends.
        if(candidate.OnFoot?.VesselId==vehicleId)candidate=candidate with{OnFoot=null};
        // Slice R3 (NativeSrvCargo): the SRV's hold moves into the ship as far as it fits; cargoQty is a cross-check only.
        var hold=account.NativeMining?.Hold(vehicleId)??[];
        var (transferred,left,moved)=NativeSrvCargo.Transfer(candidate,ship.Id,hold);
        CommitBay(account,transferred);
        if(hold.Count>0)account.NativeMining!.SetHold(vehicleId,left);
        var held=hold.Sum(row=>(long)row.Quantity);
        if(NativeLaunchbay.Kind(entry.Template)==NativeLaunchbay.Buggy&&(held>0||cargoQty is >0))
            NativeSrvCargo.Log(cargoQty is {} reported&&reported!=held?"warning":"info","srv.cargo.dock","An SRV docked; its server-held cargo moved to the ship.",new()
            {
                ["vehicleId"]=NativeSrvCargo.Number(vehicleId),["template"]=entry.Template,["cargoQty"]=cargoQty?.ToString(CultureInfo.InvariantCulture),
                ["held"]=NativeSrvCargo.Number(held),["moved"]=NativeSrvCargo.Number(moved),["left"]=NativeSrvCargo.Number(held-moved)
            });
        if(left.Count>0)
            NativeSrvCargo.Log("warning","srv.cargo.overflow","SRV cargo did not fit the ship; it stays in the SRV hold for a later dock.",new()
                {["vehicleId"]=NativeSrvCargo.Number(vehicleId),["left"]=NativeSrvCargo.Number(held-moved)});
        // The reply ship is the state after the transfer (the target is the current ship, checked above).
        var after=Current(account);
        return XmlReply(new XElement("data",new XElement("commander",new XElement("alive",1)),Xml("ship",Ship(after,CurrentShip(after),compactBay:true)),new XElement("rebuilds",entry.Rebuilds)));
    }
    /// <summary>
    /// A launched fighter was destroyed (LAUNCHBAY.md "Fighter death"). STATIC (client 334925): request builder 3420180, called once per
    /// destruction from 2dde460 with fighterID (%u, "Invalid" for -1), cooldown (%f, the vehicle/dock formatter) and crewCmdrId
    /// only for a multicrew pilot; the request has no response parser of its own (generic vtable), and consumer 2ddb210 only checks
    /// success: a failure disconnects with reason FighterDeath, a 5xx is retried first. EVIDENCE (official capture 2026-11-04, one sample): the reply is
    /// 200 {"result":"OK"}, and the report was sent for a destroyed SRV (fighterID = the SRV's vehicle id, cooldown 0) just before its commander/death
    /// vesselType=vehicle. So every well-formed report is answered 200 {"result":"OK"}.
    /// POLICY: the named deployed vehicle of the current ship, of any kind (INFERENCE from the SRV sample; else the only deployed fighter) is lost: not deployed, not
    /// piloted, its launch rebuild not refunded, cooldown stored. The commander is not killed (the pilot returns to the mothership), and
    /// a dead commander, a docked or unknown fighter, or a retry changes nothing.
    /// </summary>
    private static NativeDataReply LoseFighter(AccountState account,IReadOnlyDictionary<string,string> query)
    {
        var save=NativeLaunchbay.Reconcile(Current(account));
        var text=NativeProfileData.Field(query,"fighterID");
        uint? id=uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:
            text=="Invalid"||text=="-1"?null:throw new NativeDataException(400,"Invalid native field: fighterID");
        if(!double.TryParse(NativeProfileData.Field(query,"cooldown"),NumberStyles.Float,CultureInfo.InvariantCulture,out var cooldown)||!double.IsFinite(cooldown))
            throw new NativeDataException(400,"Invalid native field: cooldown");
        cooldown=Math.Clamp(cooldown,0,NativeLaunchbay.MaximumCooldown);
        if(query.TryGetValue("crewCmdrId",out var crew)&&!ulong.TryParse(crew,NumberStyles.None,CultureInfo.InvariantCulture,out _))
            throw new NativeDataException(400,"Invalid native field: crewCmdrId");
        var ship=save.Snapshot.CurrentVesselId;
        var fighters=NativeLaunchbay.Entries(save,ship).Where(value=>NativeLaunchbay.Kind(value.Template)==NativeLaunchbay.Fighter).ToArray();
        var named=id is {} vehicle?NativeLaunchbay.Entries(save,ship).FirstOrDefault(value=>value.VehicleId==vehicle):null;
        var deployed=fighters.Where(value=>value.Deployed).ToArray();
        var lost=named??(deployed.Length==1?deployed[0]:null);
        if(save.Snapshot.Alive&&lost is {Deployed:true})
        {
            var candidate=NativeLaunchbay.With(save,ship,lost with{Deployed=false,PlayerControlled=false,Cooldown=cooldown});
            if(candidate.OnFoot?.VesselId==lost.VehicleId)candidate=candidate with{OnFoot=null};
            CommitBay(account,candidate);
            // Slice R3: an SRV's hold and refinery bins are lost with it.
            account.NativeMining?.ForgetVehicle(lost.VehicleId);
        }
        else CommitBay(account,save);
        return NativeDataReply.Json(new JsonObject{["result"]="OK"});
    }
    /// <summary>
    /// A ship of shipyard/ships/list (currentShip and each ownedShips entry) in the captured shape: every official reply of the
    /// full-* captures sends the <see cref="FullShip"/> members with the compact launchbay {slot, commander_id}, and
    /// ownedShips entries then add isRankLocked, isEarlyAccess and hasTechBrokerModule (currentShip does not). location.name and
    /// lastLocation.name are the station name. The client places a stored ship by its location: the former compact projection had none,
    /// so a ship stored at the docked station was dropped from "your ships" and from the local storage count.
    /// POLICY: an owned ship's rank lock (ranks never fall; a black-market hull is the commander's), early-access hulls and technology-broker
    /// modules are not modelled, so the three flags are 0
    /// (the captured early-access AnacondaMkII reads isEarlyAccess 1). bundle/bundleSKU are omitted as in <see cref="FullShip"/>.
    /// </summary>
    private static void Named(JsonNode? location,string name){if(location is JsonObject value&&value.ContainsKey("name"))value["name"]=name;}
    /// <summary>
    /// The ship member of the ships/buy and ships/swap replies. EVIDENCE (full-20261031-044401: a buy, and a swap to a ship transferred to the taxi
    /// destination): both carry the full ship document (<see cref="FullShip"/> members with location and lastLocation naming the station), not the
    /// compact projection served before 2026-11-23, which had no location: the client then kept the location it last loaded for the swapped-in
    /// ship, which after a transfer or a taxi ride is another station (live 2026-11-23, TAXI.md "Docked frame form").
    /// </summary>
    private static JsonObject ReplyShip(NativeCommanderSave save,NativeShipSnapshot ship,ShipyardCatalogue shop,NativeMiningLedger? mining)
    {
        var output=FullShip(save,ship,mining);
        Named(output["location"],MarketName(shop,ship.Location,ship.MarketLocation));
        Named(output["lastLocation"],MarketName(shop,ship.LastLocation??ship.Location,ship.LastMarketLocation??ship.MarketLocation));
        return output;
    }
    private static JsonObject ListedShip(NativeCommanderSave save,NativeShipSnapshot ship,ShipyardCatalogue shop,bool owned,NativeMiningLedger? mining)
    {
        var output=FullShip(save,ship,mining,compactBay:true);
        Named(output["location"],MarketName(shop,ship.Location,ship.MarketLocation));
        Named(output["lastLocation"],MarketName(shop,ship.LastLocation??ship.Location,ship.LastMarketLocation??ship.MarketLocation));
        if(owned){output["isRankLocked"]=false;output["isEarlyAccess"]=false;output["hasTechBrokerModule"]=false;}
        return output;
    }

    // ---------- ship transfer ----------
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
    internal readonly record struct TransferQuote(double Distance,long Cost,long Time);
    /// <summary>
    /// Official rule, exact on 15 distinct captured quotes (9 hull types, 19-269 ly, full-precision distance):
    /// time = floor(300 + 10 d) seconds, cost = floor(1000 + value (0.0002 + 0.00006 d)) credits, where value is the
    /// listed ship value (hull + modules) and d the distance in ly. Evaluated in double, as fitted.
    /// </summary>
    internal static TransferQuote Quote(ulong value,double distance)=>
        new(distance,(long)Math.Floor(1000+value*(0.0002+0.00006*distance)),(long)Math.Floor(300+10*distance));
    /// <summary>
    /// Euclidean distance between the stored ship's system and the commander's system from pack coordinates.
    /// Same system is 0. Authored policy: a system without pack coordinates is quoted at distance 0, so the price
    /// shown by GET is always the price charged by PUT.
    /// </summary>
    internal static double Distance(ShipyardCatalogue shop,ulong from,ulong to)
    {
        if(from==to||shop.System(from)?.Coords is not {} a||shop.System(to)?.Coords is not {} b)return 0;
        var (x,y,z)=(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
        return Math.Sqrt(x*x+y*y+z*z);
    }
    private static TransferQuote Quote(NativeCommanderSave save,NativeShipSnapshot ship,ShipyardCatalogue shop)=>
        Quote(ShipValue(ship),Distance(shop,ship.Location.Address&SystemMask,save.Profile.CurrentSystem));
    /// <summary>The pending transit of a vessel at <paramref name="now"/>, or null once arrived (arrival is evaluated lazily).</summary>
    internal static NativeShipTransit? InTransit(NativeCommanderSave save,uint id,long now)=>
        save.ShipTransits.TryGetValue(id,out var transit)&&now<transit.Arrival?transit:null;
    private static Dictionary<uint,NativeShipTransit> WithoutTransit(NativeCommanderSave save,uint id)=>
        save.ShipTransits.Where(pair=>pair.Key!=id).ToDictionary();
    private static string Key(uint id)=>id.ToString(CultureInfo.InvariantCulture);
    private static string SystemName(NativeCommanderSave save,ShipyardCatalogue shop,ulong address)=>
        (address==save.Profile.CurrentSystem?save.SystemMetadata?.Name:null)??shop.System(address)?.Name??"";
    private static string MarketName(ShipyardCatalogue shop,NativeLocationStringValue? location,NativeMarketLocation? market)=>
        location is {} at&&market is not null?shop.Market(at.Address&SystemMask,market.MarketId)?.Name??"":"";
    /// <summary>Captured remoteShips entry fields up to destFines; slot and the map key are the vessel id (the PUT sends it as slot).</summary>
    private static JsonObject RemoteShip(NativeCommanderSave save,NativeShipSnapshot ship,ShipyardCatalogue shop)
    {
        var label=save.ShipLabels.GetValueOrDefault(ship.Id);
        return new JsonObject
        {
            ["slot"]=ship.Id,["type"]=ship.Name,["location"]=SystemName(save,shop,ship.Location.Address&SystemMask),["value"]=ShipValue(ship),["saleValue"]=SaleValue(ship),
            ["vanity"]=new JsonObject{["name"]=label?.Name??"",["shipid"]=NativeLiveryServices.Ident(label)},
            // EVIDENCE: an impounded ship is listed with isImpounded and its impoundReleaseFee (released by crime/vessel/release).
            ["wantedAtSource"]=false,["wantedAtDestination"]=false,["isHot"]=false,["isImpounded"]=save.Impounds.ContainsKey(ship.Id),
            ["engineeredModuleCount"]=0,["guardianModuleCount"]=0,["powerplayModuleCount"]=0,
            ["fines"]=0,["bounties"]=0,["finesCount"]=0,["bountiesCount"]=0,["impoundReleaseFee"]=save.Impounds.GetValueOrDefault(ship.Id),
            ["marketId"]=ship.MarketLocation?.MarketId??0,["marketName"]=MarketName(shop,ship.Location,ship.MarketLocation),
            ["lastMarketId"]=ship.LastMarketLocation?.MarketId??0,["lastMarketName"]=MarketName(shop,ship.LastLocation??ship.Location,ship.LastMarketLocation),
            ["destBounties"]=0,["destFines"]=0
        };
    }
    /// <summary>
    /// PUT commander/ship/transfer (marketId, slot, finalCredits): delivers a stored ship to the docked market.
    /// As captured, the ship's location becomes the destination at order time, a transit lasts the quoted time,
    /// the reply is {credits, debt, ship, destinationSystem}, and an embargoed arrival message is put in the inbox
    /// in the same commit. A retry of a completed order (ship already in transit here, finalCredits within the
    /// tolerance of the current balance) returns the same reply without a second debit.
    /// </summary>
    private static NativeDataReply TransferShip(AccountState account,IReadOnlyDictionary<string,string> query,ShipyardCatalogue shop)
    {
        var save=Current(account);var market=ULong(query,"marketId");var id=ShipId(query,"slot");var finalCredits=Long(query,"finalCredits");
        var current=CurrentShip(save);var now=shop.Now();
        RequireShipyardMarket(save,market);
        if(save.Snapshot.ParentVesselId!=current.Id)throw new NativeDataException(409,"A launched vehicle cannot order a ship transfer.");
        var ship=save.Snapshot.Vessels.SingleOrDefault(value=>value.Id==id)??throw new NativeDataException(404,"Private vessel not found.");
        if(!ship.Alive)throw new NativeDataException(409,"The vessel is destroyed; only a rebuy replaces it.");
        if(ship.ParentShipId is not null||ship.Id==current.Id&&save.OnFoot?.MarketId is null)throw new NativeDataException(409,"This vessel cannot be transferred.");
        // EVIDENCE: the official client released the impounded ship (crime/vessel/release) before ordering its transfer.
        if(save.Impounds.ContainsKey(ship.Id))throw new NativeDataException(409,"The vessel is impounded; release it first.");
        var system=save.Profile.CurrentSystem;var destinationSystem=SystemName(save,shop,system);
        if(InTransit(save,ship.Id,now) is {} pending)
        {
            if(ship.MarketLocation?.MarketId==market&&Int128.Abs((Int128)finalCredits-save.Snapshot.Credits)<=Tolerance(pending.Cost))
                return TransferReply(save,ship,save.Snapshot.Credits,destinationSystem,pending.Arrival,shop,account.NativeMining);
            throw new NativeDataException(409,"The vessel is still in transit.");
        }
        if(ship.MarketLocation?.MarketId==market&&(ship.Location.Address&SystemMask)==system)throw new NativeDataException(409,"The vessel is already at this market.");
        var quote=Quote(save,ship,shop);
        var credits=Settle(save.Snapshot.Credits,quote.Cost,finalCredits);
        var arrival=checked(now+quote.Time);
        var (placed,moved)=PlaceAt(account,save,ship,market,shop.StationBody,shop.Surface);
        var transits=save.ShipTransits.Where(pair=>pair.Value.Arrival>now&&pair.Key!=ship.Id).ToDictionary();
        transits[ship.Id]=new(arrival,quote.Cost);
        var marketName=shop.Market(system,market)?.Name??"";
        // Captured keys: the hull's $<TYPE>_NAME localisation key (one sample, upper-cased type), the market and system names.
        var shipKey="$"+ship.Name.ToUpperInvariant()+"_NAME;";
        var message=NativeInboxMessage.Create(save.Inbox,now,arrival,
            "$Inbox_Ship_Transfer_Arrived_Title:#shipName="+shipKey+":#marketName="+marketName+";",
            "$Inbox_Ship_Transfer_Arrived_Body:#shipName="+shipKey+":#marketName="+marketName+":#systemName="+destinationSystem+";");
        var candidate=placed with{Snapshot=placed.Snapshot with{Credits=credits},ShipTransits=transits,Inbox=NativeInboxMessage.Prepend(save.Inbox,message)};
        Commit(account,candidate);
        if(moved.Cargo.Count>0)CargoKept(moved,moved.Id==current.Id);
        return TransferReply(candidate,moved,credits,destinationSystem,arrival,shop,account.NativeMining);
    }
    /// <summary>
    /// POLICY (owner request 2026-11-17): a transferred ship keeps its hold. The client warns that a transfer discards the active ship's cargo
    /// (the on-foot transfer of the current ship) and empties its own hold on confirm, but nothing it sends removes cargo here: the PUT carries no
    /// cargo, the savegame upload never writes cargo (NativeSavegameUpload; the hot save path refuses a cargo change, NativeSaveModuleAdapter),
    /// and no journal event is applied to the hold. The transfer reply ship and every later GET commander/savegame serve the kept hold, mission
    /// cargo included. Whether the official server empties the hold is not captured (every captured transfer had no cargo). Counts only are logged.
    /// </summary>
    private static void CargoKept(NativeShipSnapshot ship,bool current)=>
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","shipyard","ship.transfer.cargo.kept",
            "A transferred ship keeps its hold on the server; the client shows it again once it re-reads the save.",
            new Dictionary<string,string?>{["vessel"]=ship.Id.ToString(CultureInfo.InvariantCulture),["current"]=current?"true":"false",
                ["rows"]=ship.Cargo.Count.ToString(CultureInfo.InvariantCulture),["units"]=ship.Cargo.Sum(row=>(long)row.Quantity).ToString(CultureInfo.InvariantCulture),
                ["missionRows"]=ship.Cargo.Count(NativeCargoDocuments.IsMission).ToString(CultureInfo.InvariantCulture)});
    /// <summary>Where a ship handed over at <paramref name="market"/> stands: the current ship's place record moved to <see cref="ShipyardFrame"/> and that
    /// market, without a pad list. EVIDENCE (private captures, 7 of 7 ships/buy and 3 of 3 bundles/redeem replies, small to large hulls): the new ship's
    /// location and lastLocation carry validLandingPads "". The list is the client's own choice for one hull, best pad first: copied from the current ship
    /// it put a large hull in a small hangar (live 2026-12-24, an ARX ship taken over from a Sidewinder).</summary>
    private static NativeShipSnapshot Berth(AccountState account,NativeCommanderSave save,NativeShipSnapshot current,ulong market,ShipyardCatalogue shop)=>
        current with{Location=ShipyardFrame(account,save,market,shop.StationBody,shop.Surface),
            MarketLocation=new(market)};
    /// <summary>A cargo transfer moves the hold of a ship docked at this market; after a taxi ride the current ship is elsewhere and keeps its cargo.</summary>
    private static bool HoldInReach(NativeShipSnapshot current,ulong market)=>current.Alive&&current.MarketLocation?.MarketId==market;
    private static ulong RequireShipyardMarket(NativeCommanderSave save,ulong market)
    {
        if(NativeTaxiServices.CommanderMarket(save)!=market)throw new NativeDataException(409,"The commander is not at that market.");
        return market;
    }
    /// <summary>
    /// Places <paramref name="ship"/> at <paramref name="market"/> of the current system as a ship transfer delivers it: located at
    /// <see cref="ShipyardFrame"/>, docked at the market (no pad list, as captured: the list belongs to one hull, see <see cref="Berth"/>), its previous
    /// location kept as the last one; the snapshot location follows when it is the current ship. Loadout, cargo, fuel and health are untouched.
    /// Credits, transit time and the arrival message stay with the caller (<see cref="TransferShip"/>); the taxi ship-follow test aid
    /// (NativeTaxiServices.ShipFollows, TAXI.md) uses it without any of them.
    /// </summary>
    internal static (NativeCommanderSave Save,NativeShipSnapshot Moved) PlaceAt(AccountState account,NativeCommanderSave save,NativeShipSnapshot ship,ulong market,
        Func<ulong,ulong,uint?>? stationBody,SurfacePlacement? surface=null)
    {
        var current=CurrentShip(save);
        var moved=ship with{Location=ShipyardFrame(account,save,market,stationBody,surface),MarketLocation=new NativeMarketLocation(market),
            LastLocation=ship.Location,LastMarketLocation=ship.MarketLocation};
        return (save with{Snapshot=save.Snapshot with{Location=ship.Id==current.Id?moved.Location:save.Snapshot.Location,
            Vessels=save.Snapshot.Vessels.Select(value=>value.Id==ship.Id?moved:value).ToArray()}},moved);
    }
    /// <summary>The frame of a ship delivered to <paramref name="market"/>: at the commander's on-foot market the owned carrier's current body when that
    /// market is the owned carrier in this system, else the commander's captured frame (zero position), else the station frame resolver
    /// (<paramref name="stationBody"/>); at any other market the current ship's own location.</summary>
    /// <remarks>The carrier wins over the captured frame: the commander's frame is recorded at the disembark and does not follow a later carrier
    /// relocation (an in-system jump to another body keeps the system, so the save stays valid with the old body), while the carrier record is
    /// moved by the jump itself.</remarks>
    internal static NativeLocationStringValue ShipyardFrame(AccountState account,NativeCommanderSave save,ulong market,Func<ulong,ulong,uint?>? stationBody,
        SurfacePlacement? surface=null)
    {
        var ship=CurrentShip(save);
        if(save.OnFoot is {MarketId:{} at} foot&&at==market)
        {
            if(account.NativeFleetCarrier.ByMarket(market) is {} carrier&&carrier.SystemAddress==save.Profile.CurrentSystem)
                return new(carrier.BodyAddress!=0?carrier.BodyAddress:save.Profile.CurrentSystem,new(0,0,0),new(0,0,0),false);
            if(SurfaceFrame(save,market,foot.MarketFrame,surface) is {} port)return port;
            // EVIDENCE (full-20261031-044401, an Apex ride then a transfer of the current ship to the destination and a buy at the source while on
            // foot): the client's cmdrLocation inside a station names the station's own body in the rotating frame (flag 1), while every docked ship
            // the official server served there (buy and transfer replies) is that body with a zero position, a zero rotation and flag 0. The flag is
            // not the ship's: copied, the docked ship sat at the centre of a rotating frame, the live client could not bring it to a pad and its next
            // savegame upload carried an unreadable location (live 2026-11-23, TAXI.md "Docked frame form").
            if(foot.MarketFrame is {} frame)return DockedFrame(frame);
            // Older saves have no captured on-foot frame. Resolve the destination station frame (its own index once the client reported it,
            // else its parent: OfflineGameData.StationBody, GAL-27), never borrow the source ship's frame.
            var body=stationBody?.Invoke(save.Profile.CurrentSystem,market)??0;
            return new(save.Profile.CurrentSystem|((ulong)body<<55),new(0,0,0),new(0,0,0),false);
        }
        return ship.Location;
    }
    /// <summary>What the host knows about surface markets: <paramref name="Arrival"/>(system, market) is the market's served arrival frame
    /// (instances.0.arrival with flag 1, NativeStarsystemCatalog.MarketArrival) or null; <paramref name="IsSurface"/>(system, market) is true for a
    /// planetary port, outpost or settlement of the pack.</summary>
    internal sealed record SurfacePlacement(Func<ulong,ulong,NativeLocationStringValue?>? Arrival,Func<ulong,ulong,bool>? IsSurface);
    /// <summary>
    /// The pose of a ship parked at the surface market <paramref name="market"/> of the current system, or null for an orbital market.
    /// EVIDENCE (private captures, 7 of 7 surface ports with both a docked ship and the served starsystem document: savegame, restock and resurrect
    /// replies): an official docked ship at a surface port is exactly the market's instances.0.arrival: the same body, position and rotation, frame
    /// flag 1. So the served arrival is used. POLICY fallbacks for a surface market without one (logged <c>shipyard surface.port.unplaced</c>): the
    /// commander's captured on-foot frame there as reported (flag 1, a real surface position beside the port), else null (the caller's docked form).
    /// </summary>
    internal static NativeLocationStringValue? SurfaceFrame(NativeCommanderSave save,ulong market,NativeLocationStringValue? captured,SurfacePlacement? surface)
    {
        var system=save.Profile.CurrentSystem;
        if(surface?.Arrival?.Invoke(system,market) is {} arrival&&(arrival.Address&SystemMask)==system&&arrival.Address>>55!=0)return arrival;
        if(surface?.IsSurface?.Invoke(system,market)!=true)return null;
        var real=captured is {FrameFlag:true} frame&&(frame.Address&SystemMask)==system&&frame.Position!=new NativeLocationVector3(0,0,0)?captured:null;
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","shipyard","surface.port.unplaced",
            "A ship parked at a surface market without a served arrival frame; it stands at the commander's captured position, else in the docked form.",
            new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["market"]=market.ToString(CultureInfo.InvariantCulture),
                ["used"]=real is null?"docked-form":"commander-frame",["label"]="POLICY"});
        return real;
    }
    /// <summary>The official docked form of a ship at a market in <paramref name="frame"/>'s body: the same address, a zero position and rotation, frame
    /// flag 0 (EVIDENCE: every captured buy and transfer reply, see <see cref="ShipyardFrame"/>).</summary>
    internal static NativeLocationStringValue DockedFrame(NativeLocationStringValue frame)=>
        new(frame.Address,new(0,0,0),new(0,0,0),false);
    /// <summary>True for the form the taxi destination path stored before 2026-11-23: a zero position and rotation in a rotating frame (flag 1), which
    /// no captured docked ship has (see <see cref="ShipyardFrame"/>; recovery in <see cref="RepairDockedFrames"/>).</summary>
    internal static bool RotatingZeroFrame(NativeLocationStringValue frame)=>
        frame.FrameFlag&&frame.Position==new NativeLocationVector3(0,0,0)&&frame.RotationVector==new NativeLocationVector3(0,0,0);
    /// <summary>
    /// Login recovery (TAXI.md "Docked frame form" and "Surface ports"): saves written before 2026-11-23 hold ships that the taxi destination path
    /// (buy, transfer, the B0 ship-follow) placed in a zero pose. A docked ship's frame (location while its marketLocation is set, lastLocation while
    /// lastMarketLocation is set) is rewritten only when it has a zero position and rotation:
    /// <list type="bullet">
    /// <item>at a pack surface market (<paramref name="surface"/>, never a fleet carrier) with a served arrival frame, either flag: to that
    /// arrival frame (the official docked pose there, <see cref="SurfaceFrame"/>);</item>
    /// <item>otherwise in the rotating zero form (<see cref="RotatingZeroFrame"/>): to <see cref="DockedFrame"/> (same body, flag 0).</item>
    /// </list>
    /// A frame with a real position (a client-reported pose, e.g. a ship that landed on a surface pad) is never touched, nor is a flag-0 zero frame at
    /// a market without an arrival (the orbital docked form). The commander's snapshot location follows when it was the rewritten frame. Markets,
    /// loadouts and holds stay; no ship changes market. One <c>shipyard ship.frame.repaired</c> line per ship (<c>form</c>: docked or surface); a
    /// second run changes nothing. Returns the number of frames rewritten.
    /// </summary>
    internal static int RepairDockedFrames(AccountState account,SurfacePlacement? surface=null)
    {
        if(account.NativeSave is not {} save)return 0;
        var fixes=0;var snapshot=save.Snapshot;var location=snapshot.Location;
        // The arrival lookup reads (and may build) the served document of a system: asked only for a zero pose at a pack surface market that is no
        // fleet carrier (an orbital docked ship never costs a document read), once per (system, market) within this call.
        var ports=new Dictionary<(ulong System,ulong Market),NativeLocationStringValue?>();
        NativeLocationStringValue? Port(ulong system,ulong market)
        {
            if(ports.TryGetValue((system,market),out var known))return known;
            NativeLocationStringValue? found=null;
            if(surface?.Arrival is {} arrival&&surface.IsSurface?.Invoke(system,market)==true&&account.NativeFleetCarrier.ByMarket(market) is null
                &&account.NativeFleetCarrier.Carrier?.MarketId!=market
                &&arrival(system,market) is {} port&&(port.Address&SystemMask)==system&&port.Address>>55!=0)found=port;
            ports[(system,market)]=found;
            return found;
        }
        NativeLocationStringValue? Repaired(NativeLocationStringValue frame,ulong market,out string form)
        {
            form="";
            if(frame.Position!=new NativeLocationVector3(0,0,0)||frame.RotationVector!=new NativeLocationVector3(0,0,0))return null;
            var system=frame.Address&SystemMask;
            if(Port(system,market) is {} port&&port!=frame){form="surface";return port;}
            if(frame.FrameFlag){form="docked";return DockedFrame(frame);}
            return null;
        }
        var vessels=snapshot.Vessels.Select(ship=>
        {
            var moved=ship;var members=new List<string>();var forms=new SortedSet<string>(StringComparer.Ordinal);
            if(ship.MarketLocation is {} here&&Repaired(ship.Location,here.MarketId,out var form) is {} fixedFrame)
            {
                if(location==ship.Location)location=fixedFrame;
                moved=moved with{Location=fixedFrame};members.Add("location");forms.Add(form);
            }
            if(ship.LastMarketLocation is {} before&&ship.LastLocation is {} last&&Repaired(last,before.MarketId,out var lastForm) is {} fixedLast)
            {moved=moved with{LastLocation=fixedLast};members.Add("lastLocation");forms.Add(lastForm);}
            if(members.Count==0)return ship;
            fixes+=members.Count;
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","shipyard","ship.frame.repaired",
                "A docked ship's saved frame was a zero pose no official docked ship has there; it now has the official form (orbital: flag 0, same body; surface: the port's arrival frame).",
                new Dictionary<string,string?>{["vessel"]=ship.Id.ToString(CultureInfo.InvariantCulture),["hull"]=ship.Name,
                    ["market"]=ship.MarketLocation?.MarketId.ToString(CultureInfo.InvariantCulture),["members"]=string.Join(",",members),["form"]=string.Join(",",forms)});
            return moved;
        }).ToArray();
        if(fixes==0)return 0;
        account.NativeSave=save with{Snapshot=snapshot with{Location=location,Vessels=vessels}};
        return fixes;
    }
    /// <summary>
    /// Login alignment of the current ship docked at a surface port (TAXI.md "Surface ports", "Docked at a surface port at login"). EVIDENCE (7 of 7
    /// captured surface ports): an official docked ship there is served exactly at the market's served arrival frame (instances.0.arrival: body,
    /// position, rotation, frame flag 1). Live 2026-11-29 (39 Herculis 5 c): a client-reported pad pose kept in the save while the served arrival
    /// moved (a learned settlement anchor, StarsystemOverlay.ApplyLearnedAnchor) hung the login (WaitForLocationReadyActivity-timeout); lifting the
    /// ship into space fixed it. So the current ship docked (marketLocation set, not departing) in the current system at a pack surface market that
    /// is no owned fleet carrier always gets that market's served arrival frame from <paramref name="surface"/> (the host resolver reads the same
    /// served document the client receives: overlays, the surface cut and learned anchors included). No distance check: the saved client pose and
    /// the document arrival are not in comparable frames (investigation 2026-11-29), so any difference is rewritten.
    /// <list type="bullet">
    /// <item>The commander's snapshot location follows when the commander is aboard (no on-foot record), and on foot when it was the ship's old location (the
    /// savegame upload keeps it there while the commander walks beside the ship). A commander's own frame (the taxi on-foot frame, a long-range ride's frame) is a
    /// separate frame and stays.</item>
    /// <item>Stored ships, lastLocation, orbital markets and carriers are untouched; no market changes.</item>
    /// <item>A surface market without a resolvable arrival: the save stays and <c>shipyard ship.frame.surface-docked.unresolved</c> is logged.</item>
    /// </list>
    /// One <c>shipyard ship.frame.surface-docked</c> info line per rewrite (system, market, the moved distance in the saved units when both frames
    /// name the same body). Idempotent: a ship already at the arrival frame is not rewritten and <see cref="AccountState.NativeSave"/> keeps its
    /// instance. Returns true when the save changed.
    /// </summary>
    internal static bool AlignSurfaceDocked(AccountState account,SurfacePlacement? surface)
    {
        if(account.NativeSave is not {} save||surface?.Arrival is not {} arrival||surface.IsSurface is not {} isSurface)return false;
        if(save.Snapshot.Vessels.FirstOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId) is not {MarketLocation:{Departing:false} here} ship)return false;
        var system=save.Profile.CurrentSystem&SystemMask;var market=here.MarketId;
        // A ship left behind in another system (long-range ride) is not where the commander logs in; a carrier's pose is the carrier's (it moves).
        if((ship.Location.Address&SystemMask)!=system||save.ShipSystemKey is not null)return false;
        if(account.NativeFleetCarrier.ByMarket(market) is not null||account.NativeFleetCarrier.Carrier?.MarketId==market)return false;
        if(!isSurface(system,market))return false;
        var port=arrival(system,market);
        if(port is not {} served||(served.Address&SystemMask)!=system||served.Address>>55==0)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","shipyard","ship.frame.surface-docked.unresolved",
                "The current ship is docked at a surface market without a served arrival frame; its saved pose stays as it is.",
                new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["market"]=market.ToString(CultureInfo.InvariantCulture),
                    ["vessel"]=ship.Id.ToString(CultureInfo.InvariantCulture)});
            return false;
        }
        if(ship.Location==served)return false;
        var old=ship.Location;
        var moved=ship with{Location=served};
        var snapshot=save.Snapshot;
        // Aboard (not on foot) the commander is where the docked ship is; on foot only when the save still had them at the ship (a separate on-foot frame stays).
        var follows=save.OnFoot is null||snapshot.Location==old;
        account.NativeSave=save with{Snapshot=snapshot with{Location=follows?served:snapshot.Location,
            Vessels=snapshot.Vessels.Select(value=>value.Id==ship.Id?moved:value).ToArray()}};
        var sameBody=old.Address==served.Address;
        double Distance(NativeLocationVector3 a,NativeLocationVector3 b)=>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y)+(a.Z-b.Z)*(a.Z-b.Z));
        var fields=new Dictionary<string,string?>{["system"]=system.ToString(CultureInfo.InvariantCulture),["market"]=market.ToString(CultureInfo.InvariantCulture),
            ["vessel"]=ship.Id.ToString(CultureInfo.InvariantCulture),["sameBody"]=sameBody?"true":"false",
            ["oldRadius"]=Distance(old.Position,new(0,0,0)).ToString("0.0",CultureInfo.InvariantCulture),
            ["newRadius"]=Distance(served.Position,new(0,0,0)).ToString("0.0",CultureInfo.InvariantCulture),
            ["commander"]=follows?"followed":"kept"};
        // A distance between frames of different bodies means nothing: logged only within one body frame.
        if(sameBody)fields["distance"]=Distance(old.Position,served.Position).ToString("0.0",CultureInfo.InvariantCulture);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","shipyard","ship.frame.surface-docked",
            "The current ship docked at a surface port now stands at the port's served arrival frame (the official docked pose there).",fields);
        return true;
    }
    /// <summary>
    /// The PUT commander/ship/transfer reply {credits, debt, ship, destinationSystem}, for the order and for its retry alike.
    /// EVIDENCE (both captured orders, full-20261026-192450 and full-20261026-204051): ship is the full ship document (<see cref="FullShip"/>
    /// members and key order, launchbay in the full vehicle form) whose location is the transit block
    /// {type "transit", transitArrival, market, name, ua, system, systemAddress, systemName, validLandingPads "", marketState ""} naming the
    /// destination (validLandingPads empty although the destination has pads; transitArrival = server time + transferTime), and whose
    /// lastLocation is the source market block (its pads, no marketState). Both names are market names; location.systemName equals
    /// destinationSystem. STATIC (client 334925): the ship parser 2400CC0 requires location.{type,ua} and reserve.lvl (see
    /// NativeCombatServices.ShipDocument). The former compact projection had neither, and the live client exited right after reading that
    /// reply (NATIVE_JSON_MISSING location, 2026-11-13, a transfer to the owned carrier). bundle/bundleSKU are omitted (as in FullShip).
    /// </summary>
    private static NativeDataReply TransferReply(NativeCommanderSave save,NativeShipSnapshot ship,long credits,string destinationSystem,long arrival,ShipyardCatalogue shop,NativeMiningLedger? mining)=>
        NativeDataReply.Json(new JsonObject{["credits"]=credits,["debt"]=save.Profile.Debt,["ship"]=TransitShip(save,ship,arrival,shop,mining),["destinationSystem"]=destinationSystem});
    // A surface destination keeps its surface pose (flag 1, the port's arrival frame: SurfaceFrame); the captured transit ua (orbital destinations) is
    // the station body with a zero pose.
    private static JsonObject TransitShip(NativeCommanderSave save,NativeShipSnapshot ship,long arrival,ShipyardCatalogue shop,NativeMiningLedger? mining)
    {
        var output=FullShip(save,ship,mining);
        var system=ship.Location.Address&SystemMask;
        output["location"]=new JsonObject
        {
            ["type"]="transit",["transitArrival"]=arrival,["market"]=ship.MarketLocation?.MarketId??0,["name"]=MarketName(shop,ship.Location,ship.MarketLocation),
            ["ua"]=NativeLocationStringCodec.Format(ship.Location.FrameFlag?ship.Location:ship.Location with{Position=new(0,0,0),RotationVector=new(0,0,0)}),["system"]=system,["systemAddress"]=system,["systemName"]=SystemName(save,shop,system),
            ["validLandingPads"]="",["marketState"]=""
        };
        if(output["lastLocation"] is JsonObject last)
        {
            var source=ship.LastLocation??ship.Location;
            Named(last,MarketName(shop,source,ship.LastMarketLocation??ship.MarketLocation));
            last["systemName"]=SystemName(save,shop,source.Address&SystemMask);
        }
        return output;
    }

    // ---------- remote stored-module transfer (testing_tools/living-world/backend/SHIP-TRANSFER.md "Stored modules") ----------
    /// <summary>
    /// PROVEN on every captured stored-module entry (the transfer reply lists their quotes, 17.6-59.5 ly): time = floor(300 + 10 d) seconds
    /// (as for ships) and cost = floor(100 + value (0.0002 + 0.00006 d)) credits (ships: 1000 + ...).
    /// </summary>
    internal static TransferQuote ModuleQuote(long value,double distance)=>
        new(distance,(long)Math.Floor(100+value*(0.0002+0.00006*distance)),(long)Math.Floor(300+10*distance));
    private static TransferQuote ModuleQuote(NativeCommanderSave save,NativeStoredModule entry,ShipyardCatalogue shop)=>
        ModuleQuote(entry.Value,entry.SystemAddress is {} from?Distance(shop,from&SystemMask,save.Profile.CurrentSystem&SystemMask):0);
    /// <summary>
    /// PUT shipyard/modules/transfer (marketId, slotId; empty body): fetches a stored module to the docked market. As captured, the entry names the
    /// destination at order time, is in transit for the quoted time (journal FetchRemoteModule TransferTime), and the reply is the XML module
    /// document [modules, storage, storageSlots, storageCapacity, credits, debt, ship] whose storage items carry their transfer quotes. The
    /// request carries no finalCredits: the server charges the quote (409 when the balance is short). POLICY: a retry for an entry already
    /// travelling to this market returns the document without a second charge; an entry already here is a 409.
    /// </summary>
    private static NativeDataReply TransferModule(AccountState account,IReadOnlyDictionary<string,string> query,ShipyardCatalogue shop)
    {
        var save=Current(account);var market=ULong(query,"marketId");var now=shop.Now();
        RequireDockedAt(save,market);
        var id=checked((uint)Long(query,"slotId",1,uint.MaxValue-1L));
        var entry=save.StoredModules.SingleOrDefault(value=>value.SlotId==id)??throw new NativeDataException(404,"Stored module not found.");
        if(entry.Travelling(now))
        {
            if(entry.MarketId==market)return XmlReply(ModuleTransferDocument(save,shop,now,save.Snapshot.Credits,shop.Unlocked(account),account));
            throw new NativeDataException(409,"The stored module is still in transit.");
        }
        if(entry.MarketId==market||entry.MarketId==0)throw new NativeDataException(409,"The stored module is already at this market.");
        var quote=ModuleQuote(save,entry,shop);
        if(save.Snapshot.Credits<quote.Cost)throw new NativeDataException(409,"Insufficient credits for this native operation.");
        var credits=save.Snapshot.Credits-quote.Cost;
        var moved=entry with{MarketId=market,SystemAddress=save.Profile.CurrentSystem,SystemName=save.SystemMetadata?.Name??entry.SystemName,InTransit=true,
            TransferTime=0,ArrivalTime=checked(now+quote.Time)};
        var candidate=save with{Snapshot=save.Snapshot with{Credits=credits},StoredModules=save.StoredModules.Select(value=>value.SlotId==id?moved:value).ToArray()};
        Commit(account,candidate);
        return XmlReply(ModuleTransferDocument(candidate,shop,now,credits,shop.Unlocked(account),account));
    }
    /// <summary>The captured transfer reply: storage entries (<see cref="StorageDocument"/>) and the module document around them.</summary>
    private static XElement ModuleTransferDocument(NativeCommanderSave save,ShipyardCatalogue shop,long now,long credits,IReadOnlyCollection<string> unlocked,AccountState account)
    {
        var docked=DockedMarket(save);var storage=StorageDocument(save,shop,now);
        return new XElement("data",ModuleOffers(shop,save,docked,unlocked,account),storage,StorageSlots(save),new XElement("storageCapacity",StorageCapacity),
            new XElement("credits",credits),new XElement("debt",save.Profile.Debt),Xml("ship",Ship(save,CurrentShip(save))));
    }

    /// <summary>
    /// <see cref="Trade"/> with an info record of every refusal: the transaction, slot and module fields (never the query's tokens), the
    /// resolved module name with its size/class and the fitted module, so a refused outfitting step can be reconstructed from the log.
    /// </summary>
    private static NativeDataReply LoggedTrade(AccountState account,IReadOnlyDictionary<string,string> query,ShipyardCatalogue shop)
    {
        try{return Trade(account,query,shop);}
        catch(NativeDataException error)
        {
            string? Field(string key)=>query.TryGetValue(key,out var value)?value:null;
            string? moduleName=null,fitted=null;
            try
            {
                if(account.NativeSave?.ExportCurrent(account) is {} save)
                {
                    var slotName=Field("slotName");
                    fitted=save.Snapshot.Vessels.FirstOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId)?.Modules.FirstOrDefault(value=>value.Name==slotName)?.Module?.Name;
                    if(uint.TryParse(Field("moduleId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id))
                        moduleName=save.Catalogue.Modules.FirstOrDefault(value=>value.Id==id)?.Name
                            ??(Offers(shop,save,DockedMarket(save)) is {} offers?offers.Prices.Modules.TryGetValue(id,out var offer)?offer.Name
                                :UnlockedOffers(shop,save,offers.Prices,shop.Unlocked(account)).FirstOrDefault(value=>value.Id==id)?.Name:null);
                }
            }
            catch(Exception lookup) when(lookup is NativeDataException or InvalidOperationException or ArgumentException){}
            var sizeClass=moduleName is null?null:Regex.Match(moduleName,"_Size([0-9]+)_Class([0-9]+)",RegexOptions.IgnoreCase) is {Success:true} match
                ?$"{match.Groups[1].Value}/{match.Groups[2].Value}":null;
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","shipyard","modules.trade.rejected","Outfitting module trade refused.",
                new Dictionary<string,string?>{["httpStatus"]=error.Status.ToString(CultureInfo.InvariantCulture),["reason"]=error.Message,
                    ["marketId"]=Field("marketId"),["transactionType"]=Field("transactionType"),["slotName"]=Field("slotName"),["moduleId"]=Field("moduleId"),["moduleName"]=moduleName,
                    ["moduleSizeClass"]=sizeClass,["fittedModule"]=fitted,["storeOldModule"]=Field("storeOldModule"),["slotId"]=Field("slotId"),
                    ["unitPrice"]=Field("unitPrice"),["finalCredits"]=Field("finalCredits"),["finalMercCoins"]=Field("finalMercCoins")});
            throw;
        }
    }

    private static NativeDataReply Trade(AccountState account,IReadOnlyDictionary<string,string> query,ShipyardCatalogue shop)
    {
        var save=NativeLaunchbay.Reconcile(Current(account));
        var type=NativeProfileData.Field(query,"transactionType");
        var cosmeticFit=CosmeticFit(query,type);
        // Main-menu Livery has no station context. Resolve its zero sentinel from the docked ship only for free fits.
        var docked=RequireDockedAt(save,query.TryGetValue("marketId",out var marketText)&&!(cosmeticFit&&marketText=="0")
            ?ULong(query,"marketId"):null);
        // An unknown transaction type (e.g. the client's CLEAN of a hot module, never captured) is answered 200 with the unchanged document and logged
        // with every query field, as the REPLAY answer below: the outfitting screens treat a failed trade as fatal (livery: disconnect).
        // "Buy and store" (journal ModuleBuyAndStore): a buy without slotName, vesselId or slotId; the module goes straight to storage.
        var toStorage=type=="buytostorage";
        if(type is not("buy" or "buytostorage" or "sell" or "store" or "retrieve" or "sellfromstorage"))
            return Unchanged(account,query,shop,"modules.trade.unknown","Outfitting trade of an unknown transaction type answered with the unchanged module document.");
        var finalCredits=Long(query,"finalCredits");
        // finalMercCoins is the client's expected coin balance after the trade (as finalCredits is; captured 0 in all 20 official trades, at
        // balance 0). It is never a refusal reason: the client's coin display is stale after a mission turn-in (RPC87 carries no coins), and
        // the livery screen treats any failed trade as fatal. A difference from the server's result is logged (CoinsDiffer); an
        // unparsable value is ignored.
        long? finalCoins=query.TryGetValue("finalMercCoins",out var merc)&&long.TryParse(merc,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var parsed)?parsed:null;
        long coinCost=0;
        var ship=CurrentShip(save);var storage=save.StoredModules.ToList();var unlocked=shop.Unlocked(account);
        if(cosmeticFit)
        {
            if(!uint.TryParse(NativeProfileData.Field(query,"moduleId"),NumberStyles.None,CultureInfo.InvariantCulture,out var cosmetic)||cosmetic==0)
                throw new NativeDataException(400,"Invalid native field: moduleId");
            var slotName=NativeProfileData.Field(query,"slotName");
            // The Livery screen names the vessel it shows (EVIDENCE: vesselId in every captured fit; the client takes the ship's id, or for a bay
            // vehicle the "slot" of its launchbay entry, 337337 0x4882110 and 0x48F20F5). A vehicle's cosmetic must never reach the ship: a Scorpion
            // paint in the ship's PaintJob slot crashed the session when the ship was shown (owner 2026-12-23).
            var vessel=uint.TryParse(query.GetValueOrDefault("vesselId"),NumberStyles.None,CultureInfo.InvariantCulture,out var named)?named:ship.Id;
            var (parent,vehicle)=vessel==ship.Id?default:save.LaunchBays.SelectMany(pair=>pair.Value.Select(entry=>(pair.Key,Entry:entry))).FirstOrDefault(pair=>pair.Entry.VehicleId==vessel);
            var replay=false;NativeCommanderSave? fitted=null;
            if(vessel==ship.Id)fitted=FitCosmetic(account,save,ship,type,slotName,cosmetic,shop,out replay);
            else if(vehicle is null)CosmeticUnapplied(type,slotName,cosmetic,"the save holds no vessel "+vessel.ToString(CultureInfo.InvariantCulture)+" to paint");
            else fitted=FitVehicleCosmetic(account,save,parent,vehicle,type,slotName,cosmetic,shop,out replay);
            if(fitted is not null){Commit(account,fitted);save=fitted;ship=CurrentShip(fitted);}
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","shipyard","cosmetic.fit","Livery fit answered.",new Dictionary<string,string?>
                {["vesselId"]=vessel.ToString(CultureInfo.InvariantCulture),["vessel"]=vehicle?.Template??(vessel==ship.Id?ship.Name:null),["transactionType"]=type,["slotName"]=slotName,
                 ["moduleId"]=cosmetic.ToString(CultureInfo.InvariantCulture),["result"]=fitted is not null?"applied":replay?"replay":"unchanged"});
            CoinsDiffer(finalCoins,save.MercCoins,type);
            // EVIDENCE (337337 0x48EA290, 0x49428A0): the screen reads the reply's "ship" and ignores a document whose name is not the hull it shows, so a
            // painted vehicle is answered with its own document (the shape of the specialise reply).
            var painted=vehicle is null?null:NativeLaunchbay.Entries(save,parent).FirstOrDefault(value=>value.VehicleId==vessel);
            var document=TradeDocument(shop,save,docked,save.Snapshot.Credits,ship,unlocked,account,
                painted is not null&&NativeLaunchbay.Find(painted.Template,painted.Variant) is not null?NativeLaunchbay.VehicleDocument(save,parent,painted,null):null);
            // Captured (full-20261029-213852 18:48:13): a buy naming the module the slot already holds answers 200 with <status>REPLAY</status>
            // as the first child, the rest of the document unchanged.
            if(replay)document.AddFirst(new XElement("status","REPLAY"));
            return XmlReply(document);
        }
        NativeSlotSnapshot Slot()
        {
            var name=NativeProfileData.Field(query,"slotName");
            return ship.Modules.SingleOrDefault(value=>value.Name==name)??throw new NativeDataException(404,"Unknown native slot.");
        }
        void Match(NativeModuleSnapshot module,bool required=false)
        {
            if(!query.TryGetValue("moduleId",out var text)||text.Length==0)
            {
                if(required)throw new NativeDataException(400,"Missing native field: moduleId");
                return;
            }
            if(!uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id!=module.Id)
                throw new NativeDataException(409,"The native slot holds a different module.");
        }
        // The storage entry is slotId. Captured retrieve (full-20261025-215931 19:12:43Z): slotId=579 (that entry leaves storage and 579
        // rejoins storageSlots) while storageId repeats moduleId. storageId is read only when slotId is absent (older local callers).
        NativeStoredModule Stored()
        {
            var field=query.ContainsKey("slotId")?"slotId":"storageId";
            var id=checked((uint)Long(query,field,1,uint.MaxValue-1L));
            return storage.SingleOrDefault(value=>value.SlotId==id)??throw new NativeDataException(404,"Stored module not found.");
        }
        void Here(NativeStoredModule entry)
        {
            // MarketId 0 is the managed fleet editor's unlocated storage entry.
            if(entry.MarketId!=0&&entry.MarketId!=docked)throw new NativeDataException(409,"The stored module is at another market.");
            if(entry.Travelling(shop.Now()))throw new NativeDataException(409,"The stored module is still in transit.");
        }
        var highWater=NativeStoredModule.HighWater(save);
        // A carrier collection has no request/contract id. A lost reply can be retried after a reload or after
        // the last unit left stock. A fresh 1 Cr buy quotes a lower balance even in the same slot, in the same second.
        if(type is "buy" or "buytostorage"&&finalCredits==save.Snapshot.Credits
            &&account.NativeFleetCarrier?.ByMarket(docked)?.Contracts is {} book
            &&uint.TryParse(query.GetValueOrDefault("moduleId"),NumberStyles.None,CultureInfo.InvariantCulture,out var claimed)
            &&book.Items.Any(item=>item.Kind==NativeCarrierContract.Module&&item.ItemId==claimed&&item.UnitsBought>0)
            &&(!query.ContainsKey("unitPrice")||Long(query,"unitPrice")==NativeCarrierContractRules.CollectPrice)
            &&(toStorage?storage.Any(entry=>entry.MarketId==docked&&entry.Module.Id==claimed):Slot().Module?.Id==claimed))
            return XmlReply(TradeDocument(shop,save,docked,save.Snapshot.Credits,ship,unlocked,account));
        // displacedSale: the value of a module sold out of the slot (storeOldModule=0), credited on top of the price (SettleDisplacedSale).
        long cost;long displacedSale=0;NativeShipSnapshot changed;var catalogue=save.Catalogue;NativeCarrierContract? collected=null;
        switch(type)
        {
            case "buy" or "buytostorage" when ContractModule(account,query,docked,shop) is {} contract:
            {
                // A shipyard contract delivered to this owned carrier (CARRIER-CONTRACTS.md): sold for 1 Cr, the module keeps its ordinary value; a black-market
                // one arrives hot (NativeModuleSnapshot.Hot, served when stored). The contract closes after the save commit below.
                if(query.ContainsKey("unitPrice")&&Long(query,"unitPrice")!=NativeCarrierContractRules.CollectPrice)
                    throw new NativeDataException(409,"Native module price differs from the server price.");
                var slot=toStorage?null:Slot();
                // A contracted locked-table module (Mk II, Powerplay: sold on the black market whatever EDO_LOCKED_MODULES says) takes the table's slot rule, so a
                // paid Mk II thruster or cabin can always be fitted; every ordinary offer keeps FitsUnder.
                if(slot is not null&&(!NativeModuleRules.Current.AllowsHull(contract.Symbol,ship.Name)
                    ||!FitsUnder(shop,ship.Name,slot.Name,slot.Module?.Name,contract.Symbol)&&!ContractTable.AllowsSwap(slot.Name,slot.Module?.Name,contract.Symbol)))
                    throw new NativeDataException(409,"The module does not fit that slot.");
                var known=save.Catalogue.Modules.FirstOrDefault(value=>value.Id==contract.ItemId);
                if(known is not null&&!string.Equals(known.Name,contract.Symbol,StringComparison.Ordinal)
                    ||save.Catalogue.Modules.Any(value=>!value.MercVariant&&value.Id!=contract.ItemId&&string.Equals(value.Name,contract.Symbol,StringComparison.Ordinal)))
                    throw new NativeDataException(409,"The module identity conflicts with the private catalogue.");
                var definition=known??new NativeModuleDefinition(contract.ItemId,contract.Symbol);
                if(slot?.Module is {} old)
                {
                    if(old.Id==0)throw new NativeDataException(409,"The occupied slot holds a module that cannot be replaced.");
                    if(Flag(query,"storeOldModule",required:false))highWater=Store(save,storage,old,docked,highWater);
                    else displacedSale=ModuleSale(save,ship,slot.Name,old,shop);
                }
                var module=Fresh(definition.Id,definition.Name,(ulong)contract.BasePrice) with{Ammo=NewAmmo(save,shop.ModuleCatalogue(),definition)};
                // S14 (docs/v2/V2-SERVER-ADAPTATION.md, docs/v2/V2-CONTENT.md): 4.5 has no hot modules, so a 337337 commander's black-market module arrives clean.
                if(contract.BlackMarket&&!NativeContentBuild.LawAndDisorder(account))module=module with{Hot=true,CleanCost=contract.CleanCost};
                cost=NativeCarrierContractRules.CollectPrice;collected=contract;
                if(catalogue.Modules.All(value=>value.Id!=definition.Id))catalogue=catalogue with{Modules=[..catalogue.Modules,definition]};
                if(slot is null){highWater=Store(save,storage,module,docked,highWater);changed=ship;}
                else changed=ship with{Modules=ship.Modules.Select(value=>value.Name==slot.Name?value with{Module=module}:value).ToArray()};
                break;
            }
            case "buy" or "buytostorage":
            {
                var offers=Offers(shop,save,docked)??throw new NativeDataException(409,"No local outfitting price data for this market.");
                if(!uint.TryParse(NativeProfileData.Field(query,"moduleId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0)
                    throw new NativeDataException(400,"Invalid native field: moduleId");
                // A technology broker unlock (UnlockedOffer) is sold wherever outfitting is, like the modules/list offer.
                var unlockedOffer=offers.Market.Outfitting.Count>0?UnlockedOffers(shop,save,offers.Prices,unlocked)
                    .FirstOrDefault(value=>value.Id==id&&NativeLockedModules.SoldAt(value.Name,offers.Market)):null;
                var offer=MarketModule(offers.Market,offers.Prices,id)
                    ??unlockedOffer??throw new NativeDataException(409,"That module is not sold at this market.");
                var listedOffer=offer;offer=Priced(shop,account,save,offer);
                // A coin offer's unitPrice form is not captured: its credit cost (0) or its coin price is accepted.
                if(query.ContainsKey("unitPrice")&&Long(query,"unitPrice") is var unit&&unit!=offer.Cost&&!(offer.ForCoins&&unit==offer.MercCoins))
                    throw new NativeDataException(409,"Native module price differs from the server price.");
                coinCost=offer.ForCoins?offer.MercCoins:0;
                // The client re-sends a request whose reply it lost. A coin buy leaves the credits as they are, so finalCredits cannot tell the repeat; the
                // slot (or this market's storage) already holding the module and the coins already at the expected balance can (a second purchase expects a lower one).
                if(coinCost>0&&finalCoins==save.MercCoins&&(toStorage?storage.Any(value=>value.Module.Id==id&&value.MarketId==docked):Slot().Module?.Id==id))
                    return XmlReply(TradeDocument(shop,save,docked,save.Snapshot.Credits,ship,unlocked,account));
                if(save.MercCoins<coinCost)throw new NativeDataException(409,"Insufficient merc coins for this module.");
                var slot=toStorage?null:Slot();
                if(slot is not null&&!FitsUnder(shop,ship.Name,slot.Name,slot.Module?.Name,offer.Name))throw new NativeDataException(409,"The module does not fit that slot.");
                var names=new Definitions(save.Catalogue,offers.Prices);
                var definition=names.Resolve(id)??(ReferenceEquals(listedOffer,unlockedOffer)?new NativeModuleDefinition(offer.Id,offer.Name):null)
                    ??throw new NativeDataException(409,"The module identity conflicts with the private catalogue.");
                // A price list without blueprints (the 4.5 correction file is missing): the save checks refuse a plain item under a vendor variant.
                if(definition.MercVariant&&offer.PreEngineering is null)
                    throw new NativeDataException(409,"This Merc Gear cannot be sold without its blueprint.");
                if(slot?.Module is {} old)
                {
                    // A displaced module is stored with storeOldModule=1, otherwise sold (SettleDisplacedSale).
                    if(old.Id==0)throw new NativeDataException(409,"The occupied slot holds a module that cannot be replaced.");
                    if(Flag(query,"storeOldModule",required:false))highWater=Store(save,storage,old,docked,highWater);
                    else displacedSale=ModuleSale(save,ship,slot.Name,old,shop);
                }
                var module=Fresh(definition.Id,definition.Name,(ulong)offer.Cost) with{Ammo=NewAmmo(save,shop.ModuleCatalogue(),definition,offer.PreEngineering),Engineering=offer.PreEngineering};
                cost=offer.Cost;catalogue=names.With(null);
                if(catalogue.Modules.All(value=>value.Id!=definition.Id))catalogue=catalogue with{Modules=[..catalogue.Modules,definition]};
                if(slot is null){highWater=Store(save,storage,module,docked,highWater);changed=ship;}
                else changed=ship with{Modules=ship.Modules.Select(value=>value.Name==slot.Name?value with{Module=module}:value).ToArray()};
                break;
            }
            case "sell":
            {
                var slot=Slot();var module=slot.Module??throw new NativeDataException(404,"The native slot is empty.");Match(module);
                if(!Detachable(save,ship,slot.Name)||module.Id==0)throw new NativeDataException(409,"This native module cannot be removed.");
                cost=-ModuleSale(save,ship,slot.Name,module,shop);
                changed=ship with{Modules=ship.Modules.Select(value=>value.Name==slot.Name?value with{Module=null}:value).ToArray()};
                break;
            }
            case "store":
            {
                var slot=Slot();var module=slot.Module??throw new NativeDataException(404,"The native slot is empty.");Match(module);
                if(!Detachable(save,ship,slot.Name)||module.Id==0)throw new NativeDataException(409,"This native module cannot be removed.");
                highWater=Store(save,storage,module,docked,highWater);cost=0;
                changed=ship with{Modules=ship.Modules.Select(value=>value.Name==slot.Name?value with{Module=null}:value).ToArray()};
                break;
            }
            case "retrieve":
            {
                // Every slot may take a stored module; the slot rule below (FitsUnder) decides. A stored core module (thrusters, life support,
                // sensors, fuel tank: stored by a buy or retrieve with storeOldModule=1) can therefore be fitted again.
                var slot=Slot();
                var entry=Stored();Match(entry.Module,required:true);
                if(entry.Travelling(shop.Now()))throw new NativeDataException(409,"The stored module is in transit.");
                // The outfitting slot rule (Fits): weapon/utility modules to hardpoints of their size, internals to optional slots of their
                // class, a power plant/distributor (ordinary or Guardian) or frame shift drive (ordinary or SCO) to its core slot up to the hull's class for it.
                if(!FitsUnder(shop,ship.Name,slot.Name,slot.Module?.Name,entry.Module.Name))throw new NativeDataException(409,"The stored module does not fit that slot.");
                Here(entry);
                storage.Remove(entry);
                if(slot.Module is {} old)
                {
                    // As on buy: storeOldModule=1 stores the displaced module, otherwise it is sold. Captured (full-20261025-215931 19:12:43Z,
                    // Slot09_Size3 holding a value-0 module, storeOldModule=0): storage 118 -> 117 and finalCredits = balance.
                    if(old.Id==0)throw new NativeDataException(409,"The occupied slot holds a module that cannot be replaced.");
                    if(Flag(query,"storeOldModule",required:false))highWater=Store(save,storage,old,docked,highWater);
                    else displacedSale=ModuleSale(save,ship,slot.Name,old,shop);
                }
                cost=0;
                // A stored module recorded without ammunition (techbroker grants before the module catalogue) is fitted with a full load;
                // an engineered magazine this server cannot compute is left as recorded.
                var fitted=entry.Module.Ammo is null&&FullAmmo(shop.ModuleCatalogue(),entry.Module.Id,entry.Module.Name,entry.Module.Engineering) is {} full?entry.Module with{Ammo=full}:entry.Module;
                changed=ship with{Modules=ship.Modules.Select(value=>value.Name==slot.Name?value with{Module=fitted}:value).ToArray()};
                break;
            }
            case "sellfromstorage":
            {
                var entry=Stored();Match(entry.Module,required:true);
                if(entry.Travelling(shop.Now()))throw new NativeDataException(409,"The stored module is in transit.");
                Here(entry);storage.Remove(entry);
                cost=-entry.Value;changed=ship;
                break;
            }
            default:throw new InvalidOperationException("Unreachable: unknown transaction types are answered before the switch.");
        }
        long credits;
        // The normal +/-2 Cr minimum tolerance spans multiple paid units. Match the exact quote for a
        // delivered module only, including the existing alternate quote that nets the displaced sale.
        if(collected is not null&&finalCredits!=save.Snapshot.Credits-cost&&finalCredits!=checked(save.Snapshot.Credits-cost+displacedSale))
            throw new NativeDataException(409,"Native balance differs from the server price.");
        if(displacedSale>0)credits=SettleDisplacedSale(type,NativeProfileData.Field(query,"slotName"),save.Snapshot.Credits,cost,displacedSale,finalCredits);
        else if(cost<0)
        {
            credits=checked(save.Snapshot.Credits-cost);
            RequireWithin(finalCredits,credits,-cost);
        }
        else credits=Settle(save.Snapshot.Credits,cost,finalCredits);
        // Adjust the recorded module value by the fitted difference only; a
        // recorded ship's figure need not equal the plain sum of its slots.
        static long Fitted(NativeShipSnapshot value)=>value.Modules.Where(slot=>slot.Module is not null).Sum(slot=>checked((long)slot.Module!.Value));
        var modulesValue=checked((long)ship.Value.Modules+Fitted(changed)-Fitted(ship));
        changed=changed with{Value=changed.Value with{Modules=(ulong)Math.Max(0,modulesValue)}};
        // Optional slots stay optional once emptied; mirror the managed fleet editor. A coin offer's price leaves the coin balance in the
        // same commit as the credits and the fit.
        var coins=save.MercCoins-coinCost;
        CoinsDiffer(finalCoins,coins,type);
        var candidate=WithShip(save,changed,credits) with{MercCoins=coins,StoredModules=storage,StorageSlotHighWater=highWater,Catalogue=catalogue with{Ships=catalogue.Ships.Select(definition=>definition.Name==changed.Name
            ?definition with{Modules=definition.Modules.Select(slotRule=>Removable(slotRule.Name)?slotRule with{RequiredModule=false}:slotRule).ToArray()}:definition).ToArray()}};
        // A fitted bay gets its vehicle ids; a removed one drops its subslots.
        candidate=NativeLaunchbay.Reconcile(candidate);
        Commit(account,candidate);
        NativeCommanderStatistics.MercCoinsSpent(account,save.MercCoins-coins,NativeCommanderStatistics.MercGearSpend);   // 337337 commander/stats
        // POLICY: a refinery taken out leaves its contents behind; one fitted again later starts with empty bins.
        if(NativeRefinery.FittedRefinery(changed).Length==0)account.NativeMining?.Forget(changed.Id);
        // A contract closes only after the save commit succeeded; the enclosing StateStore transaction persists both (the reply lists the stock left).
        if(collected is not null)NativeCarrierContractRules.Collect(account,collected,shop.Now());
        // From the committed save: the commit fits the fuel capacity to the tanks (NativeFuelTanks).
        var stored=account.NativeSave!;
        return XmlReply(TradeDocument(shop,stored,docked,credits,CurrentShip(stored),unlocked,account));
    }
    private static readonly NativeLockedModules ContractTable=NativeLockedModules.Parse("all")!;
    /// <summary>The Powerplay rows of the module table: identities and base costs of rank-unlocked power modules while EDO_LOCKED_MODULES is off.</summary>
    internal static readonly NativeLockedModules PowerplayTable=NativeLockedModules.Parse("powerplay")!;
    /// <summary>
    /// Powerplay S2 weaponModuleCost (§7.2): a credit-priced weapon offer (Hpt_) costs the multiplier × its price, rounded half up. Then a ship-specific
    /// Mk II module costs <see cref="NativeLockedModules.ForeignHullFactor"/> × off its home hull (the current ship; owner 2026-12-20). The list and the
    /// buy take the same value, so the client's price check and the module's value agree. Coin offers are unchanged.
    /// </summary>
    private static ReferenceModule Priced(ShipyardCatalogue shop,AccountState? account,NativeCommanderSave save,ReferenceModule offer)
    {
        if(offer.ForCoins||offer.Cost<=0)return offer;
        if(offer.Name.StartsWith("Hpt_",StringComparison.OrdinalIgnoreCase)&&shop.WeaponMultiplier(account,save.Profile.CurrentSystem) is var multiplier&&multiplier!=1)
            offer=offer with{Cost=Math.Max(1,NativePowerplayRewards.Apply(offer.Cost,multiplier))};
        var hull=NativeLockedModules.HullPrice(offer.Name,CurrentShip(save).Name,offer.Cost);
        return hull==offer.Cost?offer:offer with{Cost=hull};
    }
    /// <summary>
    /// A 200 with the captured modules/trade document and no state change, for an outfitting request whose shape is not known locally; every query field but
    /// the commander id is logged so the real request can be built from one live run (<paramref name="code"/>).
    /// </summary>
    private static NativeDataReply Unchanged(AccountState account,IReadOnlyDictionary<string,string> query,ShipyardCatalogue shop,string code,string message,string? method=null,
        byte[]? body=null)
    {
        var fields=query.Where(pair=>pair.Key!="cmdrId").OrderBy(pair=>pair.Key,StringComparer.Ordinal).ToDictionary(pair=>pair.Key,pair=>(string?)pair.Value);
        if(method is not null)fields["method"]=method;
        if(body is {Length:>0})fields["body"]=System.Text.Encoding.UTF8.GetString(body,0,Math.Min(body.Length,2048));
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","shipyard",code,message,fields);
        var save=NativeLaunchbay.Reconcile(Current(account));
        var docked=RequireDockedAt(save,query.TryGetValue("marketId",out var text)&&ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var market)?market:null);
        return XmlReply(TradeDocument(shop,save,docked,save.Snapshot.Credits,CurrentShip(save),shop.Unlocked(account),account));
    }
    /// <summary>The delivered shipyard contract the buy's moduleId names at this owned carrier (oldest first), else null (the ordinary offer rules apply).</summary>
    private static NativeCarrierContract? ContractModule(AccountState account,IReadOnlyDictionary<string,string> query,ulong docked,ShipyardCatalogue shop)=>
        uint.TryParse(query.GetValueOrDefault("moduleId"),NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0
            ?NativeCarrierContractRules.Stock(account,docked,shop.Now(),NativeCarrierContract.Module).FirstOrDefault(value=>value.ItemId==id):null;
    /// <summary>A client coin expectation that differs from the server's result (stale display or unknown request form), logged, never refused.</summary>
    private static void CoinsDiffer(long? client,long server,string type)
    {
        if(client is not {} value||value==server)return;
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","shipyard","modules.trade.coins","Outfitting trade coin balance differs from the client's.",
            new Dictionary<string,string?>{["transactionType"]=type,["clientFinalMercCoins"]=value.ToString(CultureInfo.InvariantCulture),
                ["serverMercCoins"]=server.ToString(CultureInfo.InvariantCulture)});
    }
    /// <summary>
    /// What selling a fitted module returns: its value, and for a launch bay the price of every fighter its subslots hold (reference price
    /// list, Fighter(template, variant).Cost). PROVEN live (334925): selling Int_FighterBay_Size5_Class1 bought for 561 253 with one
    /// independent fighter (list cost 14 889) carried unitPrice 576 142 = 561 253 + 14 889, and the journal ModuleSell SellPrice 576 142.
    /// An SRV subslot adds nothing: no SRV purchase price is known locally (the captured vehicles list carries restock prices only).
    /// </summary>
    internal static long ModuleSale(NativeCommanderSave save,NativeShipSnapshot ship,string slot,NativeModuleSnapshot module,ShipyardCatalogue shop)
    {
        var sale=checked((long)module.Value);
        if(NativeLaunchbay.BayLayout(module.Name) is not null&&shop.Prices() is {} prices)
            foreach(var entry in NativeLaunchbay.Entries(save,ship.Id).Where(value=>value.Slot==slot&&NativeLaunchbay.Kind(value.Template)==NativeLaunchbay.Fighter))
                sale=checked(sale+Math.Max(0,prices.Fighter(entry.Template,entry.Variant)?.Cost??0));
        return sale;
    }
    // ---------- ship part exchange (ships/buy replace=1; SHIPYARD-PRICES.md "Part exchange") ----------
    /// <summary>Removes a vessel's server-side records with it (ship sale and trade-in): its label, transit, upload extras and impound,
    /// and raises the vessel-id high-water mark so the id is never reused. The caller removes the vessel itself.</summary>
    internal static NativeCommanderSave WithoutVessel(NativeCommanderSave save,uint id)
    {
        var labels=new Dictionary<uint,NativeShipLabel>(save.ShipLabels);labels.Remove(id);
        return save with
        {
            ShipLabels=labels,VesselIdHighWater=Math.Max(save.VesselIdHighWater,id),ShipTransits=WithoutTransit(save,id),
            Impounds=save.Impounds.Where(pair=>pair.Key!=id).ToDictionary(),
            UploadState=save.UploadState is {} upload?upload with{VesselExtras=upload.VesselExtras.Where(pair=>pair.Key!=id).ToDictionary()}:null
        };
    }
    /// <summary>
    /// Where a trade-in may happen (409; nothing changes): the current ship is not in transit and is docked at this market, as ships/sell
    /// requires (the commander on foot here after a taxi ride while the ship is docked elsewhere cannot sell it). Checked before a retry is matched.
    /// </summary>
    private static void RequireTradeInHere(NativeCommanderSave save,NativeShipSnapshot current,ulong market,long now)
    {
        if(InTransit(save,current.Id,now) is not null)throw new NativeDataException(409,"The vessel is still in transit.");
        if(current.MarketLocation?.MarketId!=market)throw new NativeDataException(409,"The vessel is not stored at that market.");
    }
    /// <summary>
    /// The other trade-in refusals (409; nothing changes). The messages are the client's own shipyard denial texts where one fits (localisation
    /// shipyard_option_denied_*; INFERRED mapping: no official refusal was captured). The current ship must be intact, not impounded, carry no
    /// launchable vessels (as ships/sell) and have no fighter or SRV out: a deployed bay vehicle would be deleted with the sold ship's bay, unrefunded.
    /// The client has no shipyard text for that (the nearest, dockingfailed_activefighter, reads "Recall Fighter Before Docking"); POLICY: the flag
    /// is refused as recorded, even if a lost dock or death report left it stale (vehicle/dock or a fighter death clears it). Passengers of an
    /// active passenger mission aboard would be lost with the ship: refused. Cargo is never destroyed: it moves to the new ship (transferCargo=1,
    /// which the client always sends, EVIDENCE static RE 0x1F85180) under the plain-buy capacity check; a hold that is not transferred is
    /// refused. Selling the only ship is allowed: the fleet never empties.
    /// </summary>
    private static void RequireTradeIn(AccountState account,NativeCommanderSave save,NativeShipSnapshot current,bool transferCargo)
    {
        if(!current.Alive)throw new NativeDataException(409,"The vessel is destroyed; only a rebuy replaces it.");
        if(save.Impounds.ContainsKey(current.Id))throw new NativeDataException(409,"This ship is currently impounded");
        if(save.Snapshot.Vessels.Any(value=>value.ParentShipId==current.Id))throw new NativeDataException(409,"The current ship carries launchable vessels and cannot be sold.");
        if(NativeLaunchbay.Entries(save,current.Id).Any(entry=>entry.Deployed))
            throw new NativeDataException(409,"Recall your fighter or SRV before selling this ship.");
        if((account.NativeMissions?.Active??[]).Any(mission=>mission.PassengerVessel==current.Id&&NativeMissionFamilies.Find(mission.Offer.Family) is NativePassengerFamily))
            throw new NativeDataException(409,"You have passengers in your current ship.");
        if(!transferCargo&&current.Cargo.Count>0)throw new NativeDataException(409,"You must empty your cargo hold first.");
    }
    /// <summary>
    /// Settles a part exchange. The sale is <see cref="NativeStationModel.SaleValue"/> of the current ship (floor of 90% of hull+modules, the
    /// captured ships/sell rule and the currentShip.saleValue that ships/list serves; cargo is not part of it). EVIDENCE (static RE, client 334925,
    /// buy call site in 0x1F85180): the client sends finalCredits = credits - price whether it stores or sells the old ship, and logs the sale
    /// separately (journal ShipyardBuy SellPrice); no official replace=1 capture exists. POLICY (as <see cref="SettleDisplacedSale"/>): the client
    /// figure is accepted within the price tolerance of balance - price, or of the net balance - price + sale (a client that nets the sale), and
    /// the sale is credited: the new balance is balance - price + sale. A negative client figure is valid (the sale covers the shortfall); a
    /// net below zero is refused. Ours vs the client's figure is logged for calibration.
    /// </summary>
    private static long SettleTradeIn(string ship,long balance,long price,long sale,long clientFinal)
    {
        if(price<0||sale<0)throw new NativeDataException(409,"Native cost cannot be negative.");
        var net=checked(balance-price+sale);
        if(net<0)throw new NativeDataException(409,"You cannot afford this.");
        var accepted=Within(clientFinal,balance-price,price)||Within(clientFinal,net,price);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write(accepted?"info":"warning","shipyard","ships.buy.tradein.settle",
            accepted?"Ship trade-in settled.":"Ship trade-in refused: client balance outside the server bound.",
            new Dictionary<string,string?>{["ship"]=ship,["price"]=Number(price),["sale"]=Number(sale),["ours"]=Number(net),["client"]=Number(clientFinal),
                ["accepted"]=accepted?"true":"false"});
        if(!accepted)throw new NativeDataException(409,"Native balance differs from the server price.");
        return net;
    }
    /// <summary>Retry window of a trade-in in seconds (the carrier vendor's NativeCarrierVendor.ReplaySeconds).</summary>
    internal const long TradeInReplaySeconds=300;
    /// <summary>
    /// LOCAL POLICY (the carrier vendor's replay rule, <see cref="TradeInReplaySeconds"/>). A request with the shape of the last committed
    /// trade-in (same market, ship and exact finalCredits) is that request again: the client prices finalCredits from its balance, so a new
    /// trade-in carries the same figure only when the balance is back at the one the recorded trade was priced from.
    /// <list type="bullet">
    /// <item>Within the window, while its new hull is still the current ship: the client's retry after a lost reply. It is answered again from the
    /// current state ({credits, debt, ship}) and nothing changes.</item>
    /// <item>Otherwise, while the balance differs from the recorded balance before that trade: a stale repeat, refused 409 (nothing changes). Priced
    /// as a fresh trade-in it could pass the settlement tolerance and sell the hull just bought (a Sidewinder whose sale is about a tenth of the new
    /// ship's price nets exactly to the stale figure).</item>
    /// </list>
    /// Returns null when the request is no repeat.
    /// </summary>
    private static NativeDataReply? TradeInReplay(AccountState account,NativeCommanderSave save,NativeShipSnapshot current,ulong market,string name,long finalCredits,long now,ShipyardCatalogue shop)
    {
        if(account.NativeShipTradeIn is not {} last||last.MarketId!=market||last.ClientFinal!=finalCredits
            ||!string.Equals(last.Ship,name,StringComparison.OrdinalIgnoreCase))return null;
        if(last.VesselId==current.Id&&now-last.Unix is >=0 and <=TradeInReplaySeconds)
        {
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","shipyard","ships.buy.tradein.replay","Ship trade-in repeated; answered without a second trade.",
                new Dictionary<string,string?>{["ship"]=current.Name,["credits"]=Number(save.Snapshot.Credits)});
            return NativeDataReply.Json(new JsonObject{["credits"]=save.Snapshot.Credits,["debt"]=save.Profile.Debt,["ship"]=ReplyShip(save,current,shop,account.NativeMining)});
        }
        if(save.Snapshot.Credits==last.BalanceBefore)return null;
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","shipyard","ships.buy.tradein.stale","Stale repeat of a completed ship trade-in refused.",
            new Dictionary<string,string?>{["ship"]=current.Name,["credits"]=Number(save.Snapshot.Credits),["ageSeconds"]=Number(now-last.Unix)});
        throw new NativeDataException(409,"That ship trade-in was already completed.");
    }
    /// <summary>
    /// Settles a buy or retrieve that sells the displaced module (storeOldModule=0). PROVEN live (334925, two pairs at one balance): the
    /// client sends finalCredits = balance − unit price whether it stores or sells the old module (sell-old and store-old requests for the
    /// same module carried the same figure), while its journal ModuleBuy reports the sale (SellPrice = the old module's value). Captured
    /// official sell-old trades (full-20261028-213150 18:45:31Z buy, full-20261025-215931 19:12:43Z retrieve) displaced value-0 modules,
    /// so they cannot tell whether the official server credits the sale. POLICY: the client figure is accepted within the price tolerance
    /// of balance − price, or of balance − price + sale (a client that nets the sale), and the sale is credited: the new balance is
    /// balance − price + sale, as the journal reports. A net below zero is refused. Ours vs the client's figure is logged for calibration.
    /// </summary>
    private static long SettleDisplacedSale(string type,string slot,long balance,long price,long sale,long clientFinal)
    {
        var net=checked(balance-price+sale);
        if(net<0)throw new NativeDataException(409,"Insufficient credits for this native operation.");
        var accepted=Within(clientFinal,balance-price,price)||Within(clientFinal,net,price);
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("info","shipyard","modules.trade.settle","Displaced module sold with the trade.",
            new Dictionary<string,string?>{["transactionType"]=type,["slotName"]=slot,["price"]=Number(price),["sale"]=Number(sale),["ours"]=Number(net),
                ["client"]=Number(clientFinal),["accepted"]=accepted?"true":"false"});
        if(!accepted)throw new NativeDataException(409,"Native balance differs from the server price.");
        return net;
    }
    /// <summary>
    /// The captured modules/trade body (every official reply, cosmetic fits included): modules (offers), credits, debt, mercCoins,
    /// ship, storage, storageSlots, storageCapacity. mercCoins is the commander's absolute coin balance after the trade (the client
    /// assigns it, X-177), so any outfitting trade also refreshes a coin display left stale by a mission turn-in.
    /// <paramref name="painted"/>: the document of a painted launch-bay vehicle, served as "ship" in place of the current ship.
    /// </summary>
    private static XElement TradeDocument(ShipyardCatalogue shop,NativeCommanderSave save,ulong docked,long credits,NativeShipSnapshot ship,IReadOnlyCollection<string> unlocked,
        AccountState account,JsonObject? painted=null)=>
        new("data",ModuleOffers(shop,save,docked,unlocked,account),new XElement("credits",credits),new XElement("debt",save.Profile.Debt),new XElement("mercCoins",save.MercCoins),
            Xml("ship",painted??TradeShip(save,ship,account.NativeMining)),StorageDocument(save,shop,shop.Now()),StorageSlots(save),new XElement("storageCapacity",StorageCapacity));
    /// <summary>
    /// The modules/trade ship: the compact <see cref="NativeStationModel.Ship"/> plus the refinery member of a ship with a refinery fitted
    /// (EVIDENCE full-20261119-231024: the two trades of a refinery ship carry it, the ten trades before it was fitted do not). POLICY: the
    /// official trade ship is the full ship (refinery after cargoLastModified); the compact one has no cargo, so the member goes before launchbay.
    /// </summary>
    private static JsonObject TradeShip(NativeCommanderSave save,NativeShipSnapshot ship,NativeMiningLedger? mining)
    {
        var output=Ship(save,ship);
        NativeRefinery.Place(output,mining,ship);
        return output;
    }
    /// <summary>
    /// A free cosmetic fit (paint, colours, ship kit, decal, nameplate, bobblehead, string lights) at unitPrice 0 and finalCredits 0.
    /// Captured (full-20261025-215931): buy WeaponColour/ShipKitWings puts the module into the slot, sell PaintJob empties it, and the
    /// reply ship shows the change. A fitted cosmetic is value 0, unloaned 0, free 0, health 1e6, on 1, priority 1 (ship kits) or 2
    /// (weapon colour); the priority of the other cosmetic families is INFERRED (2). Returns the changed save, or null when nothing
    /// changes: the ship holds no such slot (some local ships carry no cosmetic slots), the module is already fitted, a sell finds the
    /// slot already empty, or the fit cannot be applied (below).
    /// Identity: the save catalogue first, then the staged ARX store item (server_id to item_name), then the price list; never invented.
    /// A store-listed cosmetic must be owned in the ARX ledger unless the save already knows it (fitted or imported earlier).
    /// An unresolved identity, an unowned item or a name bound to another id is NOT refused: the reply is the unchanged ship plus a
    /// cosmetic.unapplied warning. The client treats a failed transaction on this screen as fatal (disconnect "Livery"), so a refusal
    /// would cost the session; the unchanged answer is the pre-existing behaviour. A sell empties the slot even when the client names
    /// another module than the recorded one (client and save disagree; the client's view of its own cosmetics wins, logged).
    /// <paramref name="replay"/> is true when a buy names the module the slot already holds (the captured REPLAY: the same trade
    /// repeated); never for an unapplied fit or a sell of an empty slot (not captured).
    /// </summary>
    internal static NativeCommanderSave? FitCosmetic(AccountState account,NativeCommanderSave save,NativeShipSnapshot ship,string type,string slotName,uint id,ShipyardCatalogue shop,
        out bool replay)
    {
        replay=false;var index=-1;
        for(var position=0;position<ship.Modules.Count;position++)if(ship.Modules[position].Name==slotName){index=position;break;}
        if(index<0)return Unapplied("the ship has no such slot");
        var current=ship.Modules[index].Module;
        NativeModuleSnapshot? module;var catalogue=save.Catalogue;
        if(type=="sell")
        {
            if(current is null)return null;
            if(current.Id!=id)Unapplied("the slot held module "+current.Id.ToString(CultureInfo.InvariantCulture)+"; emptied anyway");
            module=null;
        }
        else
        {
            var name=CosmeticName(account,catalogue,ship.Name,slotName,id,shop,out var problem);
            if(name is null)return Unapplied(problem!);
            // The slot's own resource default (VesselVoice: VoicePack_Verity) is free and always available: fitted back in the zero-id
            // resource form the starter factory and ship purchases record, never as an ARX purchase or a second catalogue binding.
            var resource=catalogue.Ships.FirstOrDefault(value=>value.Name==ship.Name)?.Modules.FirstOrDefault(value=>value.Name==slotName)?.ResourceDefaultName
                ??current?.Default?.Name;
            if(resource is not null&&string.Equals(name,resource,StringComparison.OrdinalIgnoreCase))
            {
                if(current is {Id:0}&&string.Equals(current.Name,resource,StringComparison.OrdinalIgnoreCase)){replay=true;return null;}
                var free=new NativeModuleSnapshot{Id=0,Name=resource,Value=0,Excess=0,On=true,Priority=2,HealthMillion=FullHealth,Free=true,Default=current?.Default};
                return WithShip(save,ship with{Modules=ship.Modules.Select((value,position)=>position==index?value with{Module=free}:value).ToArray()},save.Snapshot.Credits);
            }
            if(BindCosmetic(account,catalogue,id,name,shop,out problem) is not {} bound)return Unapplied(problem!);
            catalogue=bound;
            if(current?.Id==id){replay=true;return null;}
            // The voice slot keeps its resource default block (captured VesselVoice modules carry default VoicePack_Verity, cost 0).
            module=new(){Id=id,Name=name,Value=0,Excess=0,On=true,Priority=slotName.StartsWith("ShipKit",StringComparison.Ordinal)?1u:2u,
                HealthMillion=FullHealth,Free=false,Default=slotName==VoiceSlot?current?.Default:null};
        }
        var changed=ship with{Modules=ship.Modules.Select((value,position)=>position==index?value with{Module=module}:value).ToArray()};
        return WithShip(save,changed,save.Snapshot.Credits) with{Catalogue=catalogue};
        NativeCommanderSave? Unapplied(string reason)=>CosmeticUnapplied(type,slotName,id,reason);
    }
    /// <summary>
    /// The same fit on a launch-bay vehicle: identity, ownership, replay and the never-refused rule are those of <see cref="FitCosmetic"/>; the change is kept on
    /// the bay entry (<see cref="NativeLaunchbayEntry.Cosmetics"/>). The loadout's own module needs no ownership. INFERENCE: no official fit of a vehicle was
    /// captured, the module takes the captured ship form.
    /// </summary>
    private static NativeCommanderSave? FitVehicleCosmetic(AccountState account,NativeCommanderSave save,uint parent,NativeLaunchbayEntry entry,string type,string slotName,uint id,
        ShipyardCatalogue shop,out bool replay)
    {
        replay=false;
        if(NativeLaunchbay.Find(entry.Template,entry.Variant) is not {} loadout||loadout.Modules.FirstOrDefault(value=>value.Name==slotName) is not {} slot)
            return CosmeticUnapplied(type,slotName,id,"the vehicle has no such slot");
        var current=NativeLaunchbay.Fitted(entry,loadout).First(value=>value.Name==slotName).Module;
        NativeModuleDefinition? module=null;var catalogue=save.Catalogue;
        if(type=="sell")
        {
            if(current is null||current==slot.Module&&current.Default)return null;
            if(current.Id!=id)CosmeticUnapplied(type,slotName,id,"the slot held module "+current.Id.ToString(CultureInfo.InvariantCulture)+"; emptied anyway");
        }
        else
        {
            if(current?.Id==id){replay=true;return null;}
            if(slot.Module is {} own&&own.Id==id)module=new(own.Id,own.Name);
            else
            {
                var name=CosmeticName(account,catalogue,loadout.Hull,slotName,id,shop,out var problem);
                if(name is null)return CosmeticUnapplied(type,slotName,id,problem!);
                if(BindCosmetic(account,catalogue,id,name,shop,out problem) is not {} bound)return CosmeticUnapplied(type,slotName,id,problem!);
                catalogue=bound;module=new(id,name);
            }
        }
        return NativeLaunchbay.With(save,parent,NativeLaunchbay.Dress(entry,slot,module)) with{Catalogue=catalogue};
    }
    private static NativeCommanderSave? CosmeticUnapplied(string type,string slotName,uint id,string reason)
    {
        DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","data.authority","cosmetic.unapplied","A cosmetic fit was acknowledged without applying it.",
            new Dictionary<string,string?>{["transactionType"]=type,["slotName"]=slotName,["moduleId"]=id.ToString(CultureInfo.InvariantCulture),["reason"]=reason});
        return null;
    }
    /// <summary>The name behind cosmetic <paramref name="id"/> for a vessel of hull <paramref name="hull"/> (save catalogue, staged store item, price list), or null and why.</summary>
    private static string? CosmeticName(AccountState account,NativeSavegameCatalogue catalogue,string hull,string slotName,uint id,ShipyardCatalogue shop,out string? problem)
    {
        var known=catalogue.Modules.FirstOrDefault(value=>value.Id==id);var item=shop.Cosmetic(id);problem=null;
        if(NativeLocalCosmetics.Parts.TryGetValue(id,out var local)
            &&(item is null||item.Name!=local.Name||known!=null&&known.Name!=local.Name
                ||slotName!=local.Slot||!string.Equals(hull,local.Hull,StringComparison.OrdinalIgnoreCase)
                ||!shop.OwnsCosmetic(account,item)))problem="local cosmetic is not owned or does not match this ship and slot";
        else if((known?.Name??item?.Name??(shop.Prices() is {} prices&&prices.Modules.TryGetValue(id,out var listed)?listed.Name:null)) is not {} name)
            problem="no staged store item, catalogue or price entry names the module";
        else if(NativeLaunchbay.CosmeticHull(name) is {} other&&!string.Equals(other,hull,StringComparison.OrdinalIgnoreCase))problem="the item is made for "+other;
        else return name;
        return null;
    }
    /// <summary>The catalogue binding <paramref name="id"/> to <paramref name="name"/> once the commander may use it (the entitlement set the store, GET user and the
    /// session vector report, NativeCosmetics), or null and why not; never a 4xx (Livery disconnect).</summary>
    private static NativeSavegameCatalogue? BindCosmetic(AccountState account,NativeSavegameCatalogue catalogue,uint id,string name,ShipyardCatalogue shop,out string? problem)
    {
        problem=null;
        if(catalogue.Modules.Any(value=>value.Id==id))return catalogue;
        if(shop.Cosmetic(id) is {} item&&!shop.OwnsCosmetic(account,item))problem="store item "+item.Sku+" is not owned";
        else if(catalogue.Modules.Any(value=>string.Equals(value.Name,name,StringComparison.Ordinal)))problem="the name is bound to another id";
        else return catalogue with{Modules=[..catalogue.Modules,new NativeModuleDefinition(id,name)]};
        return null;
    }
    // ---------- ARX ship bundles (NativeStoreBundles; TEST-CHEATS.md "ARX ship bundles") ----------
    /// <summary>
    /// shipyard/ships/list &lt;bundles&gt;: one &lt;ship&gt;{id (loadout id), name (hull), variant (loadoutTemplate), sku (loadout sku),
    /// modules, fixedModules} per distinct undelivered loadout of the ARX ledger, in the captured order of members. A loadout that
    /// cannot be delivered now (<see cref="Deliver"/>) is not listed, so the client never redeems it.
    /// </summary>
    private static XElement Bundles(AccountState account,NativeCommanderSave save,ShipyardCatalogue shop)
    {
        var bundles=new XElement("bundles");
        foreach(var sku in account.NativeArx.Bundles.Distinct(StringComparer.Ordinal))
            if(shop.Bundle(sku) is {} loadout&&Deliver(account,save,shop,loadout,out _,out var vessel) is null)
                bundles.Add(new XElement("ship",new XElement("id",loadout.Id),new XElement("name",loadout.Hull),new XElement("variant",loadout.Variant),
                    new XElement("sku",loadout.Sku),OfferSlots("modules",vessel.Modules),OfferSlots("fixedModules",vessel.FixedModules)));
        return bundles;
    }
    /// <summary>
    /// PUT shipyard/bundles/redeem?bundleId=&amp;marketId= (captured full-20261025-203347, full-20261026-230732): with the commander at marketId, the
    /// undelivered loadout whose id is bundleId becomes a new ship stored at that market (the current ship stays current) and leaves the
    /// ledger; the reply is {"ship": the full ship}. As for a purchase, the commander may be there on foot with the current ship docked elsewhere
    /// (a taxi ride): the new ship is placed at the commander's market (<see cref="ShipyardFrame"/>), never beside the ship left behind. An unknown or already delivered bundleId answers 404, an unbuildable loadout 409
    /// (nothing changes in either case).
    /// </summary>
    private static NativeDataReply RedeemBundle(AccountState account,IReadOnlyDictionary<string,string> query,ShipyardCatalogue shop)
    {
        var save=NativeLaunchbay.Reconcile(Current(account));var bundleId=ULong(query,"bundleId");var market=ULong(query,"marketId");
        var current=CurrentShip(save);RequireShipyardMarket(save,market);
        if(save.Snapshot.ParentVesselId!=current.Id)throw new NativeDataException(409,"A launched vehicle cannot redeem a ship.");
        var ledger=account.NativeArx;var index=-1;NativeStoreBundles.Loadout? loadout=null;
        for(var position=0;position<ledger.Bundles.Count&&loadout is null;position++)
            if(shop.Bundle(ledger.Bundles[position]) is {} pending&&pending.Id==bundleId){index=position;loadout=pending;}
        if(loadout is null)throw new NativeDataException(404,"No undelivered store ship has that bundle id.");
        var berth=Berth(account,save,current,market,shop);
        if(Deliver(account,save,shop,loadout,out var candidate,out var vessel,berth) is {} reason)throw new NativeDataException(409,reason);
        Commit(account,candidate);
        ledger.Bundles.RemoveAt(index);
        var delivered=account.NativeSave!;
        return NativeDataReply.Json(new JsonObject{["ship"]=FullShip(delivered,delivered.Snapshot.Vessels.Single(value=>value.Id==vessel.Id),account.NativeMining)});
    }
    /// <summary>Null when <paramref name="loadout"/> can be delivered to the commander's fleet now, else the reason (the store's order check).</summary>
    internal static string? BundleProblem(AccountState account,ShipyardCatalogue shop,NativeStoreBundles.Loadout loadout)
    {
        try{return Deliver(account,NativeLaunchbay.Reconcile(Current(account)),shop.For(account),loadout,out _,out _);}
        catch(NativeDataException error){return error.Message;}
    }
    /// <summary>
    /// Null when every loadout of one order can be delivered together, else the reason (the 4.5 store's order check). Cumulative: the fleet must
    /// hold the current ships, the bundles already bought and not yet redeemed (each will take a slot) and every ship of the order; then the
    /// order's ships are delivered one after another onto the same candidate save, so ids and the save validation see them all.
    /// </summary>
    internal static string? BundlesProblem(AccountState account,ShipyardCatalogue shop,IReadOnlyList<NativeStoreBundles.Loadout> loadouts)
    {
        if(loadouts.Count==0)return null;
        try
        {
            var save=NativeLaunchbay.Reconcile(Current(account));var catalogue=shop.For(account);
            if((long)save.Snapshot.Vessels.Count+account.NativeArx.Bundles.Count+loadouts.Count>MaximumVessels)return "The private fleet is full.";
            foreach(var loadout in loadouts)
            {
                if(Deliver(account,save,catalogue,loadout,out var candidate,out _) is {} reason)return reason;
                save=candidate;
            }
            return null;
        }
        catch(NativeDataException error){return error.Message;}
    }
    /// <summary>
    /// The save after delivering <paramref name="loadout"/> (a new vessel above the id high-water mark, fleet bound 128, the built ship and
    /// its catalogue identities) and that ship, checked exactly as the commit will check it (NativeStationModel.Validate); null on
    /// success, else the reason. The order check, the &lt;bundles&gt; listing and the redeem share it, so a ship the save would refuse is
    /// never sold, listed or redeemed.
    /// </summary>
    private static string? Deliver(AccountState account,NativeCommanderSave save,ShipyardCatalogue shop,NativeStoreBundles.Loadout loadout,
        out NativeCommanderSave candidate,out NativeShipSnapshot vessel,NativeShipSnapshot? berth=null)
    {
        candidate=save;vessel=null!;
        if(save.Snapshot.Vessels.Count>=MaximumVessels)return "The private fleet is full.";
        var floor=Math.Max(save.VesselIdHighWater,save.Snapshot.Vessels.Max(value=>value.Id));
        if(floor>=uint.MaxValue-1)return "Native vessel identities are exhausted.";
        var id=floor+1;
        if(BuildBundle(save,shop,loadout,id,out vessel,out var definitions,berth) is {} reason)return reason;
        candidate=save with{Snapshot=save.Snapshot with{Vessels=[..save.Snapshot.Vessels,vessel]},Catalogue=definitions,VesselIdHighWater=id};
        try{Validate(account,candidate);}
        catch(Exception error) when(error is ArgumentException or InvalidOperationException or InvalidDataException or FormatException or OverflowException
            or KeyNotFoundException or NativeDataException or JsonException)
        {
            return "The delivered ship fails the save validation: "+error.Message;
        }
        return null;
    }
    /// <summary>
    /// Builds the ship of a bundle loadout at the current ship's location: the hull's stock build (<see cref="Build"/>: slot table, fixed
    /// modules, fuel, health, firegroups) with every loadout module fitted into its slot under its official identity (the loadout
    /// document's id and name, ammunition and pre-applied engineering; a slot whose stock module already is that module keeps it, so a
    /// zero-id resource default such as VoicePack_Verity keeps its resource form). Captured redeemed ship: value, saleValue, excess and
    /// every module value are 0. The main tank follows the fitted tanks (NativeFuelTanks, full). A LOCAL POLICY stock loadout (no
    /// staged definition) is the hull's stock build at value 0. Refused (reason) without a slot table for the hull, for a loadout slot
    /// the hull does not have, or for an id or name bound to another module in the save catalogue.
    /// </summary>
    internal static string? BuildBundle(NativeCommanderSave save,ShipyardCatalogue shop,NativeStoreBundles.Loadout loadout,uint id,
        out NativeShipSnapshot vessel,out NativeSavegameCatalogue catalogue,NativeShipSnapshot? berth=null)
    {
        vessel=null!;catalogue=save.Catalogue;
        if(shop.Prices() is not {} prices||prices.Ship(loadout.Hull) is not {} offer)return "No slot table is known locally for that ship type.";
        var fills=loadout.Modules.Select(entry=>entry.Slot).ToHashSet(StringComparer.Ordinal);
        if(Build(save,offer,prices,id,berth??CurrentShip(save),out var stock,out var built,fills) is {} reason)return reason;
        var modules=stock.Modules.ToArray();var fixedModules=stock.FixedModules.ToArray();var definitions=built.Modules.ToList();
        var moduleCatalogue=shop.ModuleCatalogue();
        foreach(var entry in loadout.Modules)
        {
            var slots=modules;var index=Array.FindIndex(slots,slot=>slot.Name==entry.Slot);
            if(index<0){slots=fixedModules;index=Array.FindIndex(slots,slot=>slot.Name==entry.Slot);}
            if(index<0)return "The loadout names a slot that ship type does not have: "+entry.Slot;
            var current=slots[index].Module;
            if(current is not null&&string.Equals(current.Name,entry.Name,StringComparison.OrdinalIgnoreCase)&&(current.Id==entry.Id||current.Id==0)&&entry.Engineering is null)
                continue;
            NativeModuleDefinition definition;
            if(definitions.FirstOrDefault(value=>value.Id==entry.Id) is {} known)
            {
                if(!string.Equals(known.Name,entry.Name,StringComparison.OrdinalIgnoreCase))return "A loadout module id is bound to another module locally.";
                definition=known;
            }
            else if(definitions.FirstOrDefault(value=>!value.MercVariant&&string.Equals(value.Name,entry.Name,StringComparison.OrdinalIgnoreCase)) is {} named)
            {
                // A module the catalogue holds only as a zero-id resource default keeps that form; any other id binding is a conflict.
                if(named.Id!=0)return "A loadout module name is bound to another id locally.";
                definition=named;
            }
            else{definition=new(entry.Id,entry.Name);definitions.Add(definition);}
            slots[index]=slots[index] with{Module=Fresh(definition.Id,definition.Name,0) with
                {Ammo=entry.Ammo??NewAmmo(save,moduleCatalogue,definition),Engineering=entry.Engineering}};
        }
        static NativeSlotSnapshot Zero(NativeSlotSnapshot slot)=>slot.Module is {} module?slot with{Module=module with{Value=0,Excess=0}}:slot;
        modules=modules.Select(Zero).ToArray();fixedModules=fixedModules.Select(Zero).ToArray();
        var fuel=stock.Fuel;
        if(NativeFuelTanks.Capacity(modules) is {} capacity)fuel=fuel with{Capacity=capacity,Level=capacity};
        vessel=stock with{Modules=modules,FixedModules=fixedModules,Value=new(0,0,0),Excess=0,Fuel=fuel};
        // A recorded definition of the hull is relaxed for the slots the delivered ship leaves empty, not for those the loadout fills
        // (the stock build relaxed every slot its stock fit left empty); a definition the stock build created already matches the ship.
        var ships=save.Catalogue.Ships.Any(value=>value.Name==offer.Name)?save.Catalogue.Ships:built.Ships;
        catalogue=Relaxed(built with{Modules=definitions,Ships=ships},offer.Name,modules);
        return null;
    }
    /// <summary>
    /// The official identity of a module named by the technology broker: the save catalogue first, then the reference price list
    /// (priced entries, then unpriced moduleIdentities). The returned name is the identity source's symbol, never the caller's spelling.
    /// Null when no source lists the name, or when the listed id is bound to another symbol in the save catalogue: no module id is
    /// ever invented.
    /// </summary>
    internal static NativeModuleDefinition? Identify(NativeSavegameCatalogue catalogue,NativeReferencePrices? prices,string name)
    {
        if(catalogue.Modules.FirstOrDefault(module=>!module.MercVariant&&module.Id!=0&&string.Equals(module.Name,name,StringComparison.OrdinalIgnoreCase)) is {} known)return known;
        if(prices?.Identify(name) is not {} listed||catalogue.Modules.Any(module=>module.Id==listed.Id))return null;
        return new(listed.Id,listed.Name);
    }
    /// <summary>
    /// Stores new instances of <paramref name="modules"/> (identities from <see cref="Identify"/>) at <paramref name="market"/>, exactly
    /// as a module stored from outfitting: never-reused storage ids, full health, 5% excess, priority 2, a full ammunition load (the buy
    /// rule, <see cref="NewAmmo"/>). Missing identities join the save catalogue. A full storage refuses the whole set (409) before
    /// anything changes.
    /// </summary>
    internal static NativeCommanderSave StoreGranted(NativeCommanderSave save,IReadOnlyList<(NativeModuleDefinition Module,ulong Value)> modules,ulong market,
        NativeModuleCatalogue? moduleCatalogue=null)
    {
        if(save.StoredModules.Count+modules.Count>StorageCapacity)throw new NativeDataException(409,"Native module storage is full.");
        var catalogue=save.Catalogue;var storage=save.StoredModules.ToList();var highWater=NativeStoredModule.HighWater(save);
        foreach(var (definition,value) in modules)
        {
            if(!catalogue.Modules.Any(module=>module.Id==definition.Id))catalogue=catalogue with{Modules=[..catalogue.Modules,definition]};
            highWater=Store(save,storage,Fresh(definition.Id,definition.Name,value) with{Ammo=NewAmmo(save,moduleCatalogue,definition)},market,highWater);
        }
        return save with{StoredModules=storage,StorageSlotHighWater=highWater,Catalogue=catalogue};
    }
    /// <summary>
    /// The ammunition of a new module instance: the module catalogue's full load; without a catalogue entry, the load of an owned
    /// instance of the same module whose ammunition is not engineered (an engineered magazine is not a new module's load); otherwise none.
    /// Merc Gear (<paramref name="factory"/>: its blueprint) is sold with the load its modifiers give, never with another instance's.
    /// </summary>
    internal static NativeModuleAmmo? NewAmmo(NativeCommanderSave save,NativeModuleCatalogue? catalogue,NativeModuleDefinition definition,NativeModuleEngineering? factory=null)=>
        factory is not null?FullAmmo(catalogue,definition.Id,definition.Name,factory):FullAmmo(catalogue,definition.Id,definition.Name)??save.Snapshot.Vessels.SelectMany(AllSlots).Select(slot=>slot.Module).Concat(save.StoredModules.Select(entry=>entry.Module))
            .FirstOrDefault(module=>module?.Id==definition.Id&&module.Ammo is not null&&!AmmoEngineered(module))?.Ammo;
    /// <summary>Allocates a never-reused storage id above the persisted high-water mark; returns the new mark.</summary>
    internal static uint Store(NativeCommanderSave save,List<NativeStoredModule> storage,NativeModuleSnapshot module,ulong market,uint highWater)
    {
        var id=NativeStoredModule.Allocate(ref highWater,storage);
        storage.Add(new(){SlotId=id,SystemName=save.SystemMetadata?.Name??"Local",MarketId=market,SystemAddress=save.Profile.CurrentSystem,InTransit=false,TransferTime=0,
            Value=checked((long)module.Value),Module=module});
        return id;
    }
    /// <summary>
    /// Official stored-module entry, one shape for every carrier (shipyard/modules list/trade/transfer XML and commander/storedmodules JSON;
    /// every captured entry, 4512 XML + 235 JSON): slot_id, system_name, marketId, inTransit, transferTime, arrivalTime, distance, transferCost,
    /// value, module, hazardModifier. The module carries id, name, value, unloaned, free, health, on, priority, then ammo and engineering when
    /// present, and no excess. An entry here (or unlocated, MarketId 0) or travelling quotes time, distance and cost 0; any other entry carries
    /// its remote-transfer quote (distance 0 without a catalogue). The XML entries are elements named "storage": the client reads only those,
    /// so the former "item" entries left the outfitting stored-module list (and journal StoredModules) empty and stored modules unrefittable.
    /// </summary>
    internal static JsonObject StoredEntry(NativeCommanderSave save,NativeStoredModule entry,ShipyardCatalogue? shop,long now)
    {
        var docked=save.Snapshot.Vessels.FirstOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId)?.MarketLocation?.MarketId;
        var travelling=entry.Travelling(now);var here=entry.MarketId==docked||entry.MarketId==0;
        var quote=travelling||here?new TransferQuote(0,0,0):shop is null?ModuleQuote(entry.Value,0):ModuleQuote(save,entry,shop);
        var module=Module(entry.Module);module.Remove("excess");
        // S14: a 337337 save is never served a hot module (4.5 removed them; a module stored hot under 334925 reads clean).
        if(entry.Module.Hot==true&&!NativeContentBuild.LawAndDisorder(save))module=HotModule(module,entry.Module.CleanCost??0);
        return new JsonObject{["slot_id"]=entry.SlotId,["system_name"]=entry.SystemName,["marketId"]=entry.MarketId,["inTransit"]=travelling,
            ["transferTime"]=quote.Time,["arrivalTime"]=entry.ArrivalTime,["distance"]=quote.Distance,["transferCost"]=quote.Cost,["value"]=entry.Value,
            ["module"]=module,["hazardModifier"]=0};
    }
    /// <summary>
    /// A hot stored module (NativeModuleSnapshot.Hot, a black-market shipyard contract): EVIDENCE (official commander/storedmodules JSON and modules/list XML,
    /// capture full-20261027-004142 bodies 000161997 and 000027608, 13 entries): <c>isHot</c> true and <c>cleanCost</c> follow <c>priority</c> inside
    /// <c>module</c>; the client journals such an entry StoredModules "Hot":true. Absent on every other entry (as captured).
    /// </summary>
    private static JsonObject HotModule(JsonObject module,long cleanCost)
    {
        var output=new JsonObject();
        foreach(var (key,value) in module.ToArray())
        {
            module.Remove(key);output[key]=value;
            if(key=="priority"){output["isHot"]=true;output["cleanCost"]=cleanCost;}
        }
        if(!output.ContainsKey("isHot")){output["isHot"]=true;output["cleanCost"]=cleanCost;}
        return output;
    }
    internal static XElement StorageDocument(NativeCommanderSave save,ShipyardCatalogue? shop,long now)=>
        new("storage",save.StoredModules.Select(entry=>Xml("storage",StoredEntry(save,entry,shop,now))));
    // ---------- purchases ----------
    /// <summary>Same bound as the savegame validator's vessel list.</summary>
    private const int MaximumVessels=128;
    /// <summary>Captured new modules and hulls carry an insurance excess of 5% of their value, rounded half up.</summary>
    internal static ulong Excess(ulong value)=>(ulong)Math.Round(value*0.05m,MidpointRounding.AwayFromZero);
    private static NativeModuleSnapshot Fresh(uint id,string name,ulong value)=>new()
        {Id=id,Name=name,Value=value,Excess=Excess(value),On=true,Priority=2,HealthMillion=FullHealth,Free=false};
    private static (EconomyMarket Market,NativeReferencePrices Prices)? Offers(ShipyardCatalogue shop,NativeCommanderSave save,ulong? market)=>
        market is {} id&&shop.Prices() is {} prices&&shop.Market(save.Profile.CurrentSystem,id) is {} found?(found,prices):null;
    /// <summary>One shared stock/price rule for list and buy. A reviewed supplement never creates outfitting at a bare market,
    /// changes a price, or grants a technology-broker unlock. Existing pack and coin offers retain their rules.</summary>
    private static ReferenceModule? MarketModule(EconomyMarket market,NativeReferencePrices prices,uint id)
    {
        var stocked=market.Outfitting.Contains(id)||market.Outfitting.Count>0
            &&(prices.OrdinaryOutfitting.TryGetValue(market.MarketId,out var extra)&&extra.Contains(id)||prices.AddedToOutfitting(market,id));
        // A 4.5 coin offer (merc gear priced by the supplement: CoinStock) is never sold at a fleet carrier, even where the pack's carrier stock lists
        // its id (POLICY owner 2026-12-10). CoinStock is empty on a list without the supplement, so a legacy reply never changes.
        return stocked&&prices.Modules.TryGetValue(id,out var offer)&&(offer.ForCredits||offer.ForCoins&&!(market.IsFleetCarrier&&prices.CoinStock.Contains(id)))
            &&NativeLockedModules.SoldAt(offer.Name,market)?offer:null;
    }
    /// <summary>
    /// modules/list offer items in the captured shape; unpriced entries are never offered, merc-gear entries only when their row carries a
    /// coin price (<see cref="ReferenceModule.ForCoins"/>). Modules the commander unlocked at the technology broker (<paramref name="unlocked"/>,
    /// symbols) are added at every market with outfitting (UnlockedOffer).
    /// </summary>
    private static XElement ModuleOffers(ShipyardCatalogue shop,NativeCommanderSave save,ulong? market,IReadOnlyCollection<string> unlocked,AccountState? account=null)
    {
        var modules=new XElement("modules");
        // Shipyard contracts delivered to this owned carrier (CARRIER-CONTRACTS.md): one item per module id at cost 1, stock -1 as every captured item (the
        // count is enforced here: a buy past the delivered contracts finds none and takes the ordinary path, refused at a carrier); they take
        // the place of a same-id offer (an owned carrier has no pack outfitting today).
        var contracts=account is not null&&market is {} here?NativeCarrierContractRules.Stock(account,here,shop.Now(),NativeCarrierContract.Module):[];
        var contracted=contracts.Select(value=>value.ItemId).ToHashSet();
        if(Offers(shop,save,market) is {} offers)
        {
            var listed=new HashSet<uint>();
            var extra=offers.Market.Outfitting.Count>0?offers.Prices.OrdinaryOutfitting.GetValueOrDefault(offers.Market.MarketId)??[]:[];
            foreach(var id in offers.Market.Outfitting.Concat(extra).Concat(offers.Prices.OutfittingStockAdditions(offers.Market)))
                if(MarketModule(offers.Market,offers.Prices,id) is {} offer&&!contracted.Contains(offer.Id)&&listed.Add(offer.Id))modules.Add(OfferItem(Priced(shop,account,save,offer)));
            if(offers.Market.Outfitting.Count>0)
                foreach(var offer in UnlockedOffers(shop,save,offers.Prices,unlocked))
                    if(NativeLockedModules.SoldAt(offer.Name,offers.Market)&&!contracted.Contains(offer.Id)&&listed.Add(offer.Id))modules.Add(OfferItem(Priced(shop,account,save,offer)));
        }
        foreach(var group in contracts.GroupBy(value=>value.ItemId))
        {
            var first=group.First();
            modules.Add(new XElement("item",new XElement("id",first.ItemId),new XElement("category",first.Category),new XElement("name",first.Symbol),
                new XElement("cost",NativeCarrierContractRules.CollectPrice),new XElement("sku"),new XElement("stock",-1)));
        }
        return modules;
    }
    /// <summary>
    /// Preserve the original shape of ordinary modules and older price-only supplements.
    /// </summary>
    internal static XElement OfferItem(ReferenceModule offer)
    {
        var gear=offer.PreEngineering;
        var item=new XElement("item",new XElement("id",offer.Id),new XElement("category",offer.Category),new XElement("name",offer.Name),
            gear is null?null:new XElement("nameEngineered",gear.MercName),new XElement("cost",offer.Cost),
            offer.ForCoins?new XElement("additionalCost",new XElement("mercCoins",offer.MercCoins)):null,new XElement("sku"),new XElement("stock",-1));
        if(gear is not null)item.Add(new XElement("tags",gear.MercTags),new XElement("recipeName",gear.RecipeName),new XElement("recipeLevel",gear.RecipeLevel),
            new XElement("modifiers",new XElement("modifiers",gear.Modifiers.Select(m=>new XElement("item",new XElement("name",m.Name),
                new XElement("value",m.Value),new XElement("type",m.Type)))),new XElement("type","merc"),new XElement("progress",gear.Progress)),
            new XElement("restrictions",new XElement("removal",NativeModuleEngineering.LockReason),new XElement("experimental",NativeModuleEngineering.LockReason)));
        return item;
    }
    private static IEnumerable<ReferenceModule> UnlockedOffers(ShipyardCatalogue shop,NativeCommanderSave save,NativeReferencePrices prices,IReadOnlyCollection<string> unlocked)
    {
        var catalogue=unlocked.Count>0?shop.ModuleCatalogue():null;
        foreach(var name in unlocked)
            if(UnlockedOffer(save,prices,catalogue,name,shop.Locked) is {} offer)yield return offer;
    }
    /// <summary>
    /// The outfitting offer for a module unlocked at the technology broker. Identity from <see cref="Identify"/>; price: the reference price
    /// list when it sells the id for credits, otherwise the module catalogue's cost, otherwise its published base cost (no captured
    /// outfitting list carries Guardian modules). Null when no identity or no positive price is known locally: such a module is neither
    /// offered nor sold, and no price is invented. Category follows the price list's convention (Hpt_ weapon, otherwise module).
    /// </summary>
    internal static ReferenceModule? UnlockedOffer(NativeCommanderSave save,NativeReferencePrices prices,NativeModuleCatalogue? catalogue,string name,NativeLockedModules? locked=null)
    {
        // A locked-module (EDO_LOCKED_MODULES) symbol the price list does not identify takes its table id; a recorded binding always wins.
        // Powerplay S2: a rank-unlocked power module takes its identity and base cost from the Powerplay rows whatever EDO_LOCKED_MODULES names.
        if((Identify(save.Catalogue,prices,name)??(prices.Identify(name) is null?locked?.Identity(name,save.Catalogue,prices)??PowerplayTable.Identity(name,save.Catalogue,prices):null)) is not {} definition)return null;
        if(prices.Modules.TryGetValue(definition.Id,out var listed))
        {
            if(listed.ForCredits)return listed;
            if(string.Equals(listed.Category,"mercgear",StringComparison.OrdinalIgnoreCase))return null;
            // A module the 4.5 list withdraws (the Kill Warrant Scanner, docs/v2/V2-CONTENT.md) is not sold through an unlock either.
            if(listed.Category==NativeReferencePrices.Withdrawn)return null;
        }
        var entry=catalogue?.Module(definition.Id,definition.Name);
        var cost=entry?.Cost is long exact&&exact>0?exact:entry?.BaseCost is long published&&published>0?published:locked?.Module(name)?.BaseCost??PowerplayTable.Module(name)?.BaseCost??0;
        if(cost<=0)return null;
        return new(definition.Id,definition.Name,definition.Name.StartsWith("Hpt_",StringComparison.OrdinalIgnoreCase)?"weapon":"module",cost);
    }
    private static XElement OfferSlots(string name,IReadOnlyList<NativeSlotSnapshot> slots)=>new(name,slots.Select(slot=>new XElement(slot.Name,slot.Module is {} module
        ?new XElement("module",new XElement("id",module.Id),new XElement("name",module.Name),new XElement("value",0),new XElement("unloaned",0),new XElement("free",0),
            new XElement("health",FullHealth),new XElement("on",1),new XElement("priority",2)):null)));

    /// <summary>Module definitions resolved by catalogue id first, then by the price list; a name bound to another id is refused.</summary>
    private sealed class Definitions(NativeSavegameCatalogue catalogue,NativeReferencePrices prices)
    {
        private readonly List<NativeModuleDefinition> added=[];
        internal NativeModuleDefinition? Resolve(uint id)
        {
            if((catalogue.Modules.FirstOrDefault(value=>value.Id==id)??added.FirstOrDefault(value=>value.Id==id)) is {} known)return known;
            if(!prices.Modules.TryGetValue(id,out var module))return null;
            var merc=module.PreEngineering is {IsMerc:true};
            if(!merc&&catalogue.Modules.Concat(added).Any(value=>!value.MercVariant&&value.Name==module.Name))return null;
            var definition=new NativeModuleDefinition(id,module.Name){MercVariant=merc};added.Add(definition);return definition;
        }
        /// <summary>A built-in part by name: the catalogue's own entry, else a new one without an id (the form a fixed slot accepts).</summary>
        internal NativeModuleDefinition BuiltIn(string name)
        {
            if(catalogue.Modules.Concat(added).FirstOrDefault(value=>!value.MercVariant&&value.Name==name) is {} known)return known;
            var definition=new NativeModuleDefinition(0,name);added.Add(definition);return definition;
        }
        internal NativeSavegameCatalogue With(NativeShipDefinition? ship)=>catalogue with{Modules=[..catalogue.Modules,..added],Ships=ship is null?catalogue.Ships:[..catalogue.Ships,ship]};
    }

    /// <summary>Whether ships/list can show the hull, with its stock build. A priced hull that cannot be built leaves the list, so the reason is
    /// logged, once per hull and reason for the life of the process.</summary>
    private static bool Listed(NativeCommanderSave save,ReferenceShip offer,NativeReferencePrices prices,NativeShipSnapshot current,out NativeShipSnapshot vessel)
    {
        if(Build(save,offer,prices,1,current,out vessel,out _) is not {} reason)return true;
        if(offer.BaseValue>0&&unlisted.TryAdd((offer.Name,reason),true))
            DangerouslyOffline.Client.OfflineDiagnostics.Current?.Write("warning","shipyard","ship.unlisted","A priced ship is missing from the shipyard list: it cannot be built.",
                new Dictionary<string,string?>{["hull"]=offer.Name,["reason"]=reason});
        return false;
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Hull,string Reason),bool> unlisted=new();

    /// <summary>
    /// Builds the purchased hull with its default fit. The slot table comes from the save catalogue's definition of that
    /// type (fixed modules templated from an owned vessel of the type, else from the slot, the price list or, for the starter
    /// hull, the client's slot table) or, for a new type, from the optional price-list slot fields. Module values are the listed module
    /// costs, scaled down pro rata when they would exceed the hull price; the hull value is the remainder, so value.hull+value.modules equals the price paid.
    /// Returns a refusal reason, or null on success. <paramref name="fills"/> names slots the caller fits afterwards (a store bundle's
    /// loadout): a required slot among them may stay empty here.
    /// </summary>
    internal static string? Build(NativeCommanderSave save,ReferenceShip offer,NativeReferencePrices prices,uint id,NativeShipSnapshot current,
        out NativeShipSnapshot vessel,out NativeSavegameCatalogue catalogue,IReadOnlySet<string>? fills=null)
    {
        vessel=null!;catalogue=save.Catalogue;
        // A store bundle (fills given) delivers at value 0 whatever the list price: an ARX-only hull without a credit price (the 4.5 Copperhead,
        // docs/v2/V2-CONTENT.md) is still deliverable. No credit purchase or listing builds an unpriced hull.
        // Legacy (334925) saves keep the former rule for every delivery.
        if(offer.BaseValue<=0&&(fills is null||!NativeContentBuild.LawAndDisorder(save)))return "That ship has no credit price locally.";
        var definition=save.Catalogue.Ships.FirstOrDefault(value=>value.Name==offer.Name);
        var template=save.Snapshot.Vessels.FirstOrDefault(value=>value.Name==offer.Name&&value.ParentShipId is null);
        if(definition is null&&(offer.Slots is null||offer.FixedModules is null))return "No slot table is known locally for that ship type.";
        // Optional slots stay optional (as after outfitting); only core slots must receive a module. A recorded definition marks every slot
        // its recorded ship had filled as required (TEST 2026-11-17: an owned Anaconda Mk II's Cargo01, Military01/02, ShipKit* and
        // WeaponColour), but a new ship's non-core slots may be empty (EmptyOnNewShip).
        var slots=definition?.Modules.Select(value=>(value.Name,value.ResourceDefaultName,RequiredModule:value.RequiredModule&&!EmptyOnNewShip(value.Name))).ToArray()
            ??offer.Slots!.Select(value=>(Name:value,ResourceDefaultName:(string?)null,RequiredModule:false)).ToArray();
        if(offer.DefaultModules.Keys.Any(key=>!slots.Any(slot=>slot.Name==key)))return "The default fit names a slot that ship type does not have.";
        var names=new Definitions(save.Catalogue,prices);
        var fit=new List<(string Slot,NativeModuleDefinition? Module,long Cost)>();var resourceDefaults=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var slot in slots)
        {
            NativeModuleDefinition? module=null;long cost=0;
            if(offer.DefaultModules.TryGetValue(slot.Name,out var moduleId))
            {
                module=names.Resolve(moduleId);
                // For a new type, a default the catalogue already holds as a zero-id resource default (e.g. the voice pack) keeps that form.
                if(module is null&&definition is null&&prices.Modules.TryGetValue(moduleId,out var listed)&&save.Catalogue.Modules.Any(value=>value.Id==0&&value.Name==listed.Name))
                    {module=new(0,listed.Name);resourceDefaults[slot.Name]=listed.Name;}
                if(module is null&&slot.ResourceDefaultName is null)return "A default module is not catalogued locally.";
                cost=module is not null&&prices.Modules.TryGetValue(moduleId,out var priced)?priced.Cost:0;
            }
            if(module is null&&slot.ResourceDefaultName is {} resource)module=new(0,resource);
            if(module is null&&slot.RequiredModule&&fills?.Contains(slot.Name)!=true)return "A required slot has no default module: "+slot.Name;
            fit.Add((slot.Name,module,cost));
        }
        var total=fit.Sum(entry=>entry.Cost);
        ulong Value(long cost)=>total<=offer.BaseValue?(ulong)cost:(ulong)(cost*(decimal)offer.BaseValue/total);
        var ordinary=fit.Select(entry=>new NativeSlotSnapshot(entry.Slot,entry.Module is {} module?Fresh(module.Id,module.Name,Value(entry.Cost)):null)).ToArray();
        // A fixed module the catalogue already holds as a zero-id resource default keeps that form (fixed slots allow id 0).
        NativeModuleSnapshot? Fixed(uint moduleId)=>prices.Modules.TryGetValue(moduleId,out var listed)&&save.Catalogue.Modules.Any(value=>value.Id==0&&value.Name==listed.Name)
            ?Fresh(0,listed.Name,0):names.Resolve(moduleId) is {} resolved?Fresh(resolved.Id,resolved.Name,0):null;
        var fixedModules=new List<NativeSlotSnapshot>();
        if(definition is not null)
            foreach(var slot in definition.FixedModules)
            {
                var templated=template?.FixedModules.FirstOrDefault(value=>value.Name==slot.Name)?.Module;
                NativeModuleSnapshot? module=templated is not null?templated with{Uid=null,HealthMillion=FullHealth}
                    :slot.ResourceDefaultName is {} resource?Fresh(0,resource,0)
                    :offer.FixedModules?.FirstOrDefault(value=>value.Key==slot.Name) is {Value:>0} pair?Fixed(pair.Value):null;
                // The starter save requires 21 fixed slots of its Sidewinder without naming their modules, and price lists know only cockpit and hatch:
                // without an owned one as template (sold or traded in) the rest comes from the table the starter ship itself was built from.
                if(module is null&&NativeSidewinderSaveFactory.FixedDefault(offer.Name,slot.Name) is {} part){var builtIn=names.BuiltIn(part);module=Fresh(builtIn.Id,builtIn.Name,0);}
                if(module is null&&slot.RequiredModule)return "A fixed module of that ship type is not known locally.";
                fixedModules.Add(new(slot.Name,module));
            }
        else
            foreach(var (slot,moduleId) in offer.FixedModules!)
                fixedModules.Add(new(slot,Fixed(moduleId)));
        if(fixedModules.Any(slot=>slot.Module is null)&&definition is null)return "A fixed module of that ship type is not catalogued locally.";
        // Main tank capacity from the default tanks (NativeFuelTanks; Sidewinder 2 t, Cobra Mk V 16 t in captures).
        if(NativeFuelTanks.Capacity(ordinary) is not {} capacity)return "The default fit has no recognised fuel tank.";
        // The savegame reserve.lvl is a fill fraction (a captured partly used tank reads level/capacity); all 3 captured
        // purchases deliver a full reserve, lvl 1. The price list may override it per type.
        var reserve=offer.ReserveFuel??1f;
        var modulesValue=ordinary.Sum(slot=>(long)(slot.Module?.Value??0));var hull=(ulong)(offer.BaseValue-modulesValue);
        // Captured purchases: 8 empty firegroups, 3 capacitors at 4 pips without energy, radar 6, weapon mode 3, 300 s oxygen.
        // Health as in every captured purchase: hull and shield 1e6 (intact), integrity and paintwork 0 (wear, 0 = new; NewHealth).
        vessel=new()
        {
            Id=id,Name=offer.Name,Alive=true,CockpitBreached=false,Excess=Excess(hull),OxygenRemainingMilliseconds=300_000,RadarRangeSelection=6,WeaponMode=3,
            Fuel=new(capacity,capacity,reserve),Value=new((ulong)modulesValue,hull,(ulong)modulesValue),Health=NewHealth,
            Location=current.Location,LastLocation=current.Location,MarketLocation=current.MarketLocation,LastMarketLocation=current.MarketLocation,
            Modules=ordinary,FixedModules=fixedModules,Firegroups=Enumerable.Range(0,8).Select(index=>new NativeFiregroupSnapshot((uint)index,[],[])).ToArray(),
            Capacitors=Enumerable.Range(0,3).Select(index=>new NativeCapacitorSnapshot((uint)index,4,null)).ToArray(),Cargo=[]
        };
        catalogue=names.With(definition is not null?null:new NativeShipDefinition(offer.Name,
            ordinary.Select(slot=>new NativeSlotDefinition(slot.Name,slot.Module is not null&&!Removable(slot.Name),resourceDefaults.GetValueOrDefault(slot.Name))).ToArray(),
            fixedModules.Select(slot=>new NativeSlotDefinition(slot.Name,true)).ToArray()));
        if(definition is not null)catalogue=Relaxed(catalogue,offer.Name,ordinary);
        return null;
    }
    /// <summary>
    /// Slots a newly delivered ship may leave empty although a recorded definition marks them required: every slot but the core internals
    /// and the planetary approach suite (<see cref="CoreSlots"/>), i.e. hardpoints, optional slots, cosmetic slots (PaintJob, ShipKit*,
    /// WeaponColour, CockpitColour, ...) and dedicated compartments (CargoNN, MilitaryNN, PassengerNN, LimpetController01, FighterBay01).
    /// EVIDENCE: the captured stock fits of the price list leave such slots empty (Anaconda Mk II Cargo01/Military01/02, Type-11 Prospector
    /// LimpetController01/FighterBay01), and official store loadouts deliver them empty (FORC_FDEV_V_ANACONDA_MKII_LOADOUT_001: Cargo01,
    /// Military01, Military02; PANTHER_MKII_LOADOUT_001: Cargo02; LAKON_MINER_LOADOUT_001: LimpetController01, FighterBay01).
    /// </summary>
    internal static bool EmptyOnNewShip(string slot)=>!CoreSlots.Contains(slot);
    private static readonly HashSet<string> CoreSlots=new(StringComparer.Ordinal)
        {"Armour","PowerPlant","MainEngines","FrameShiftDrive","LifeSupport","PowerDistributor","Radar","FuelTank","PlanetaryApproachSuite"};
    /// <summary>
    /// The catalogue with hull <paramref name="hull"/>'s definition made consistent with a new ship of that type: removable slots become
    /// optional (as after outfitting), and so does every <see cref="EmptyOnNewShip"/> slot the new ship leaves empty (the save validation
    /// refuses an empty required slot). A slot the new ship fills keeps its recorded flag. The definition is per hull type, so a relaxed
    /// compartment also becomes detachable on an owned ship of that type (<see cref="Detachable"/>); POLICY, consistent with the evidence
    /// above that official ships of the type leave it empty (the recorded flag only says the recorded ship had it filled).
    /// </summary>
    private static NativeSavegameCatalogue Relaxed(NativeSavegameCatalogue catalogue,string hull,IReadOnlyList<NativeSlotSnapshot> modules)=>catalogue with
    {
        Ships=catalogue.Ships.Select(value=>value.Name!=hull?value:value with{Modules=value.Modules.Select(slot=>slot.RequiredModule
            &&(Removable(slot.Name)||EmptyOnNewShip(slot.Name)&&modules.FirstOrDefault(fitted=>fitted.Name==slot.Name)?.Module is null)
            ?slot with{RequiredModule=false}:slot).ToArray()}).ToArray()
    };

    /// <summary>The ordinary rule (<see cref="Fits(string?,string,string?,string)"/>) on hull <paramref name="hull"/>, or a swap <see cref="LockedSwap"/> allows.</summary>
    // A hull-restricted module clone (NativeModuleRules) fits only its listed hulls, whichever rule would admit it.
    private static bool FitsUnder(ShipyardCatalogue shop,string hull,string slot,string? current,string module)=>NativeModuleRules.Current.AllowsHull(module,hull)
        &&(Fits(shop.Prices()?.HullSlotClasses??NativeHullSlotClasses.Bundled,hull,slot,current,module)||LockedSwap(shop,slot,current,module));
    /// <summary>
    /// A swap the EDO_LOCKED_MODULES policy allows, or (with any setting, also off) replacing a fitted table module by an ordinary one.
    /// POLICY (unchanged): no slot class check here, the client filters class itself (NativeLockedModules).
    /// </summary>
    private static bool LockedSwap(ShipyardCatalogue shop,string slot,string? current,string module)=>
        shop.Locked?.AllowsSwap(slot,current,module)==true||NativeLockedModules.AllowsReturn(slot,current,module);
    /// <summary>The slot rule without a hull: every capacity comes from the slot name or the fitted module (see the hull overload).</summary>
    internal static bool Fits(string slot,string? current,string module)=>Fits(null,slot,current,module);
    /// <summary>
    /// Module-to-slot rule. Hardpoints take hpt_ modules: utilities (a _tiny or _size0 segment) only in Tiny mounts, weapons in a mount
    /// of at least their _small/_medium/_large/_huge size (by the slot name; the client tables agree on every player hull). An optional
    /// slot takes int_ modules except core internals, up to the slot's class. Armour takes the same hull's _Armour_ grades. Other core
    /// slots and dedicated passenger/limpet/fighter compartments take the current module's family up to the slot's class.
    /// The class is the client's own (<see cref="NativeHullSlotClasses"/>, by <paramref name="hull"/>): EVIDENCE, seven official optional
    /// slots are larger than their names say (Type-7 Slot03_Size5 is class 6). Without a hull, or for a hull or slot missing from the
    /// table (logged once), the class falls back to the size in the SlotNN_SizeM name, to the fitted module's size in a core slot, and to
    /// any size in a cargo/military compartment. Anything else is refused.
    /// </summary>
    internal static bool Fits(string? hull,string slot,string? current,string module)=>Fits(NativeHullSlotClasses.Bundled,hull,slot,current,module);
    /// <summary>
    /// The slot rule with an explicit class table: the bundled one, or the reference prices' table with a paired mod bundle's declared
    /// classes (<see cref="NativeReferencePrices.HullSlotClasses"/>). A declared hardpoint class (a hardpoint resize mod) replaces the name
    /// rule for that hull and slot only; every other hardpoint keeps the name rule (NPC fighter tables carry class 8 on SmallHardpoint1).
    /// </summary>
    internal static bool Fits(NativeHullSlotClasses classes,string? hull,string slot,string? current,string module)
    {
        // Module clones restricted to some hulls (price list moduleHulls, the client's fittable hull list): never on another hull or without one.
        if(!NativeModuleRules.Current.AllowsHull(module,hull))return false;
        var name=module.ToLowerInvariant();var currentName=current?.ToLowerInvariant();
        static int Size(string value){var match=Regex.Match(value,"_size([0-9]+)",RegexOptions.IgnoreCase);return match.Success?int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture):0;}
        int? Capacity()=>hull is null?null:classes.ClassOrReport(hull,slot);
        if(slot.Contains("Hardpoint",StringComparison.Ordinal))
        {
            if(name.StartsWith("hpt_",StringComparison.Ordinal) is false)return false;
            var sizes=new[]{"tiny","small","medium","large","huge"};var capacity=Array.FindIndex(sizes,value=>slot.StartsWith(value,StringComparison.OrdinalIgnoreCase));
            if(capacity>0&&classes.Override(hull,slot) is {} declared and >0)capacity=Math.Min(declared,sizes.Length-1);
            // A utility has a _tiny or _size0 segment, or no size word at all (4.5 Hpt_ScanJammer, Hpt_ManifestScanNeutraliser: official Copperhead
            // loadout FORC_FDEV_V_MEDIUMSMUGGLER01_LOADOUT_002 fits them in TinyHardpoint3/4).
            var segments=name.Split('_');var utility=segments.Contains("tiny")||segments.Contains("size0")||!sizes.Any(segments.Contains);
            if(capacity<=0||utility)return capacity==0&&utility;
            var size=Array.FindLastIndex(sizes,value=>segments.Contains(value));return size>=1&&capacity>=size;
        }
        if(slot.StartsWith("Slot",StringComparison.Ordinal))return name.StartsWith("int_",StringComparison.Ordinal)&&Size(name)<=(Capacity()??Size(slot))
            &&!new[]{"int_powerplant_","int_engine_","int_hyperdrive_","int_lifesupport_","int_powerdistributor_","int_sensors_",
                "int_guardianpowerplant_","int_guardianpowerdistributor_","int_mkiiagileboost_engine_"}.Any(name.StartsWith);
        // Dedicated compartments: CargoNN (Panther Mk II Cargo01/Cargo02, Anaconda Mk II Cargo01 as captured) takes cargo racks only,
        // MilitaryNN takes reinforcement packages only, both up to the compartment's class (Panther Mk II Cargo01 8 / Cargo02 7, Anaconda Mk II
        // Cargo01 6; Military01 2..5). Their names carry no size, so without a known class POLICY accepts any size of the right kind.
        if(CargoCompartment(slot))return new[]{"int_cargorack_","int_largecargorack_"}.Any(name.StartsWith)&&Size(name)<=(Capacity()??int.MaxValue);
        if(MilitaryCompartment(slot))return MilitaryFamilies.Any(name.StartsWith)&&Size(name)<=(Capacity()??int.MaxValue);
        // Fighter bay, limpet controller and passenger compartments take their kind, empty or not, up to the compartment's class (official loadouts
        // LAKON_MINER_LOADOUT_002 Int_FighterBay_Size5_Class1 and _004 Int_MkIILargeBuggyBay_Size4_Class3 in FighterBay01; the client's slot rows).
        if(KindCompartment(slot) is {} kinds)return kinds.Any(name.StartsWith)&&Size(name)<=(Capacity()??int.MaxValue);
        // The approach suite has no size in its name and its slot may be empty (Copperheads sold before 2026-12-29).
        if(slot=="PlanetaryApproachSuite")return name.StartsWith("int_planetapproachsuite",StringComparison.Ordinal);
        if(currentName is null)return false;
        if(slot=="Armour")return currentName.IndexOf("_armour_",StringComparison.Ordinal) is var armour and >0&&name.StartsWith(currentName[..(armour+8)],StringComparison.Ordinal);
        var prefix=currentName.Split("_size",StringSplitOptions.None)[0];
        // Guardian power plants and distributors and SCO frame shift drives replace the ordinary family in the same core slot (and back).
        var family=CoreFamilies.FirstOrDefault(value=>value.Slot==slot&&(prefix==value.Ordinary||prefix==value.Alternate));
        string[] accepted=family.Slot is null?[prefix]:[family.Ordinary,family.Alternate];
        return accepted.Any(value=>name.StartsWith(value+"_size",StringComparison.Ordinal))
            &&Size(name)<=((NativeHullSlotClasses.Sized(slot)?Capacity():null)??Size(currentName));
    }
    /// <summary>
    /// Core slots where a second module family stands in for the ordinary one, both ways: the Guardian power plant and distributor
    /// (technology broker), and the SCO frame shift drive (Int_Hyperdrive_Overcharge_*, module catalogue slot "core" like Int_Hyperdrive_*).
    /// These are also the core slots that take a module from storage (retrieve).
    /// </summary>
    private static readonly (string Slot,string Ordinary,string Alternate)[] CoreFamilies=
        [("PowerPlant","int_powerplant","int_guardianpowerplant"),("PowerDistributor","int_powerdistributor","int_guardianpowerdistributor"),
            ("FrameShiftDrive","int_hyperdrive","int_hyperdrive_overcharge")];
    /// <summary>
    /// Module families a military compartment takes: hull, meta-alloy hull and module reinforcement (captured fitted in Military0N), their
    /// Guardian forms, and the Guardian shield reinforcement (live: the client offers it for an empty Military01). Shield cell banks are
    /// not accepted: no capture or catalogue field shows one in a military compartment.
    /// </summary>
    private static readonly string[] MilitaryFamilies=["int_hullreinforcement_","int_modulereinforcement_","int_guardianhullreinforcement_",
        "int_guardianmodulereinforcement_","int_metaalloyhullreinforcement_","int_guardianshieldreinforcement_"];
    internal static bool Removable(string slot)=>slot.Contains("Hardpoint",StringComparison.Ordinal)||slot.StartsWith("Slot",StringComparison.Ordinal);
    private static bool CargoCompartment(string slot)=>Regex.IsMatch(slot,"^Cargo[0-9]+$");
    private static bool MilitaryCompartment(string slot)=>Regex.IsMatch(slot,"^Military[0-9]+$");
    private static bool Compartment(string slot)=>CargoCompartment(slot)||MilitaryCompartment(slot)||KindCompartment(slot) is not null;
    /// <summary>The module families of a fighter bay, limpet controller or passenger compartment (FighterBayNN, LimpetControllerNN, PassengerNN); null for any other slot.</summary>
    private static string[]? KindCompartment(string slot)=>Regex.IsMatch(slot,"^FighterBay[0-9]+$")?["int_fighterbay_","int_fighterbaymk2_","int_buggybay_","int_largebuggybay_","int_mkiilargebuggybay_"]
        :Regex.IsMatch(slot,"^LimpetController[0-9]+$")?["int_dronecontrol_","int_multidronecontrol_"]
        :Regex.IsMatch(slot,"^Passenger[0-9]+$")?["int_passengercabin_","int_mkii_passengercabin_"]:null;
    /// <summary>
    /// Whether outfitting may empty <paramref name="slot"/> (sell/store): hardpoints and optional slots, and cargo/military compartments
    /// unless the hull's catalogue definition marks the compartment required (the Panther Mk II's Cargo01 as recorded).
    /// </summary>
    private static bool Detachable(NativeCommanderSave save,NativeShipSnapshot ship,string slot)=>Removable(slot)||Compartment(slot)
        &&save.Catalogue.Ships.FirstOrDefault(value=>value.Name==ship.Name)?.Modules.FirstOrDefault(value=>value.Name==slot)?.RequiredModule!=true;
    /// <summary>
    /// Official storageSlots (commander/storedmodules JSON int array, shipyard/modules XML items; full-20261027-004142: 118 stored,
    /// 482 listed, capacity 600) lists the FREE storage ids. The client refuses a store ("Maximum number of modules stored") when the
    /// list is empty. Ids are the ones the never-reused allocator hands out next, as many as the capacity leaves free.
    /// </summary>
    internal static uint[] FreeStorageSlots(NativeCommanderSave? save)
    {
        if(save is null)return Enumerable.Range(1,StorageCapacity).Select(value=>(uint)value).ToArray();
        var free=Math.Max(0,StorageCapacity-save.StoredModules.Count);var floor=(ulong)NativeStoredModule.HighWater(save);
        return Enumerable.Range(1,free).Select(offset=>floor+(ulong)offset).Where(value=>value<uint.MaxValue-1).Select(value=>(uint)value).ToArray();
    }
    private static XElement StorageSlots(NativeCommanderSave save)=>new("storageSlots",FreeStorageSlots(save).Select(id=>new XElement("item",id)));
    /// <summary>
    /// Paint, colour, ship-kit, decal, bobblehead, nameplate (ShipName*/ShipID*), string-light, hologram and COVAS voice slots: cosmetic,
    /// never priced in credits (the slot list of every captured ship, e.g. the redeemed bundle ship of full-20261026-230732). Live
    /// (334925): a COVAS change is a modules/trade buy of VesselVoice at unitPrice 0 and finalCredits 0 (VoicePack_* are ARX store items,
    /// e.g. sku FORC_FDEV_V_VP_1000 grants server_id 128843318 VoicePack_Eden); it was refused as an outfitting purchase (409 "That
    /// module is not sold at this market"). It is now a cosmetic fit, owned per the ARX ledger like any store cosmetic.
    /// </summary>
    internal const string VoiceSlot="VesselVoice";
    internal static bool CosmeticSlot(string slot)=>slot is "PaintJob" or "WeaponColour" or "EngineColour" or "StringLights" or "Hologram" or VoiceSlot
        ||slot.StartsWith("ShipKit",StringComparison.Ordinal)||slot.StartsWith("Decal",StringComparison.Ordinal)||slot.StartsWith("Bobble",StringComparison.Ordinal)
        ||slot.StartsWith("ShipName",StringComparison.Ordinal)||slot.StartsWith("ShipID",StringComparison.Ordinal);
    /// <summary>A buy or sell of a cosmetic slot at unit price 0 (its finalMercCoins is never checked). The client then sends finalCredits 0, not the balance.</summary>
    private static bool CosmeticFit(IReadOnlyDictionary<string,string> query,string type)=>type is "buy" or "sell"
        &&query.TryGetValue("slotName",out var slot)&&CosmeticSlot(slot)&&query.TryGetValue("unitPrice",out var price)&&price=="0";
}

/// <summary>
/// The last committed part-exchange ship purchase (<see cref="AccountState.NativeShipTradeIn"/>): the market, the bought ship symbol as the client
/// sent it, the client's exact finalCredits, the sold and the new vessel ids, the sale credited, the server time (unix seconds) and the balance
/// the trade was priced from (before it).
/// </summary>
public sealed record NativeShipTradeIn(ulong MarketId,string Ship,long ClientFinal,uint SoldVesselId,uint VesselId,long Sale,long Unix,long BalanceBefore) : StateRecord;
