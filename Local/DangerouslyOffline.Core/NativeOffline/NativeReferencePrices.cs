using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>One shipyard hull: list price and the default fit by slot name.</summary>
/// <param name="Slots">Optional ordered ordinary slot names (empty slots included) for a ship type absent from the save catalogue.</param>
/// <param name="FixedModules">Optional fixed slot → module id, in native order, for the same purpose.</param>
/// <param name="ReserveFuel">Optional reserve tank level for a ship type with no owned template vessel.</param>
internal sealed record ReferenceShip(uint Id,string Name,long BaseValue,IReadOnlyDictionary<string,uint> DefaultModules,
    IReadOnlyList<string>? Slots,IReadOnlyList<KeyValuePair<string,uint>>? FixedModules,float? ReserveFuel,
    IReadOnlyDictionary<string,int>? SlotClasses=null);
/// <param name="MercCoins">Optional coin price (price-list member mercCoins, the captured offer's additionalCost/mercCoins); 0 when absent.</param>
internal sealed record ReferenceModule(uint Id,string Name,string Category,long Cost,long MercCoins=0)
{
    internal NativeModuleEngineering? PreEngineering{get;init;}
    /// <summary>Merc-coin pre-engineered entries carry cost 0; they are never sold for credits.</summary>
    internal bool ForCredits=>Cost>0&&!string.Equals(Category,"mercgear",StringComparison.OrdinalIgnoreCase);
    /// <summary>
    /// A merc-gear entry whose row carries a coin price is sold for coins (POLICY, NativeMercCoinPolicy). The base price lists carry none (the
    /// extractor drops additionalCost); the 4.5 supplement's mercGear member prices the 25 captured items for 337337 commanders only
    /// (<see cref="NativeReferencePrices.LawAndDisorder"/>). Prices are never invented.
    /// </summary>
    internal bool ForCoins=>MercCoins>0&&string.Equals(Category,"mercgear",StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A module identity without a credit price (optional price-list member moduleIdentities): the official id, the official symbol
/// and, when the source lists them, category, class (size) and rating. Source names the evidence (a captured official document,
/// or an official-id relay cross-checked against the captured price list); ids are never derived. Used to store technology
/// broker modules; never offered for sale.
/// </summary>
internal sealed record ReferenceModuleIdentity(uint Id,string Name,string Category,int? Class,string? Rating,string Source);

/// <summary>A priced fighter variant (modules/list fighters item); the specialise query type is the lowercase name.</summary>
internal sealed record ReferenceFighter(uint Id,string Name,string Variant,long Cost,long Restock);

/// <summary>
/// Local server price list (format edo-reference-prices/1, built outside Git from captured official shipyard and
/// outfitting lists). Prices are used exactly as listed: no station discount, no rank discount.
/// </summary>
internal sealed class NativeReferencePrices
{
    internal const string Format="edo-reference-prices/1";
    internal const long MaximumFileBytes=32L<<20;
    private const int MaximumShips=1024,MaximumModules=16_384,MaximumSlots=512,MaximumName=160,MaximumFighters=256,MaximumIdentities=4096,MaximumAdditions=64;
    internal IReadOnlyDictionary<uint,ReferenceShip> Ships{get;}
    internal IReadOnlyDictionary<uint,ReferenceModule> Modules{get;}
    /// <summary>Optional (older files have none): priced fighters in file order.</summary>
    internal IReadOnlyList<ReferenceFighter> Fighters{get;}
    /// <summary>Optional (older files have none): unpriced module identities by id.</summary>
    internal IReadOnlyDictionary<uint,ReferenceModuleIdentity> Identities{get;}
    /// <summary>Explicitly reviewed ordinary station stock missing from the community pack. Identity/price stays in Modules;
    /// sourceSha256 in the file identifies the historical captured list, not a current entitlement or availability guarantee.</summary>
    internal IReadOnlyDictionary<ulong,IReadOnlyList<uint>> OrdinaryOutfitting{get;}
    /// <summary>
    /// POLICY (optional member shipyardAdditions): a priced hull the economy pack stocks nowhere is sold wherever one of its host hulls is sold, the rule
    /// for a hull the pack has no stock data for (Anaconda Mk II, sold only for ARX in the sources). The pack is 828 MB of hash-pinned shards, so the
    /// addition is a rule rather than a per-market list. Empty for every file without the member.
    /// </summary>
    internal IReadOnlyDictionary<uint,IReadOnlyList<uint>> ShipyardAdditions{get;}
    /// <summary>
    /// POLICY (optional member outfittingAdditions): a priced module the economy pack stocks nowhere is sold at every outfitting that stocks one of its
    /// host modules, the module counterpart of <see cref="ShipyardAdditions"/> (the 4.5 Copperhead modules, docs/v2/V2-CONTENT.md). Empty without the member.
    /// </summary>
    internal IReadOnlyDictionary<uint,IReadOnlyList<uint>> OutfittingAdditions{get;}
    /// <summary>Module clone rules (optional members moduleCargoCapacity and moduleHulls, <see cref="NativeModuleRules"/>); empty without them.</summary>
    internal NativeModuleRules ModuleRules{get;}
    /// <summary>
    /// Supplement member mercGear (docs/v2/V2-CONTENT.md "Merc Gear for merc coins"): base-list merc gear id → (symbol, coin price). Only a 4.5 supplement may
    /// carry it; <see cref="LawAndDisorder"/> puts the price on the base row (<see cref="ReferenceModule.MercCoins"/>). Empty for every other file.
    /// </summary>
    internal IReadOnlyDictionary<uint,(string Name,long MercCoins)> MercGearPrices{get;}
    private IReadOnlyDictionary<uint,NativeModuleEngineering> MercBlueprints{get;init;}=new Dictionary<uint,NativeModuleEngineering>();
    /// <summary>
    /// The coin-priced merc gear ids of a merged 4.5 list, sold at every outfitting that is not a fleet carrier's (CAPTURE: all 25 items at all 12
    /// captured outfittings; POLICY owner 2026-12-10 for the carrier exclusion). Empty for every unmerged list, so a legacy commander sees no change.
    /// </summary>
    internal IReadOnlySet<uint> CoinStock{get;}
    private NativeReferencePrices(IReadOnlyDictionary<uint,ReferenceShip> ships,IReadOnlyDictionary<uint,ReferenceModule> modules,IReadOnlyList<ReferenceFighter> fighters,
        IReadOnlyDictionary<uint,ReferenceModuleIdentity> identities,IReadOnlyDictionary<ulong,IReadOnlyList<uint>> ordinaryOutfitting,IReadOnlyDictionary<uint,IReadOnlyList<uint>> shipyardAdditions,
        IReadOnlyDictionary<uint,IReadOnlyList<uint>> outfittingAdditions,NativeModuleRules moduleRules,
        IReadOnlyDictionary<uint,(string Name,long MercCoins)>? mercGearPrices=null,IReadOnlySet<uint>? coinStock=null)
    {
        Ships=ships;Modules=modules;Fighters=fighters;Identities=identities;OrdinaryOutfitting=ordinaryOutfitting;ShipyardAdditions=shipyardAdditions;OutfittingAdditions=outfittingAdditions;ModuleRules=moduleRules;
        MercGearPrices=mercGearPrices??new Dictionary<uint,(string,long)>();CoinStock=coinStock??new HashSet<uint>();
    }
    /// <summary>
    /// A merged 4.5 list only: the credit module id → the merc gear ids of the same symbol. The community pack holds one id per symbol, and at about two
    /// thirds of the markets it is the merc gear one (never both, 30,315 markets checked 2026-12-27), so a merc gear id in the PACK stock says that the
    /// ordinary module is stocked there. CAPTURE full-20261025-194220 and -215931: official outfittings list both. A merc gear id of
    /// <see cref="CoinStock"/> that the pack does not list says nothing about the ordinary module. Empty for every unmerged list.
    /// </summary>
    private IReadOnlyDictionary<uint,uint[]> MercTwins{get;init;}=new Dictionary<uint,uint[]>();
    /// <summary>Whether the pack stocks <paramref name="id"/> at <paramref name="market"/>, under its own id or under its merc gear twin's.</summary>
    private bool InPackStock(EconomyMarket market,uint id)=>market.Outfitting.Contains(id)||MercTwins.TryGetValue(id,out var twins)&&twins.Any(market.Outfitting.Contains);
    /// <summary>The added modules a market's outfitting sells: the ordinary modules the pack lists under a merc gear id (<see cref="MercTwins"/>), every
    /// <see cref="OutfittingAdditions"/> entry with a host module in its pack stock, then (a merged 4.5 list only) every <see cref="CoinStock"/> id the
    /// pack stock does not list, unless the market is a fleet carrier.</summary>
    internal IEnumerable<uint> OutfittingStockAdditions(EconomyMarket market)
    {
        if(market.Outfitting.Count==0)return [];
        var added=MercTwins.Keys.Where(id=>!market.Outfitting.Contains(id)&&InPackStock(market,id)).Order()
            .Concat(OutfittingAdditions.Where(pair=>!market.Outfitting.Contains(pair.Key)&&pair.Value.Any(host=>InPackStock(market,host))).Select(pair=>pair.Key).Order());
        return CoinStock.Count==0||market.IsFleetCarrier?added:added.Concat(CoinStock.Where(id=>!market.Outfitting.Contains(id)).Order());
    }
    /// <summary>Whether <paramref name="id"/> is an added module stocked at <paramref name="market"/> (which has outfitting): under its merc gear twin's id,
    /// through one of its hosts, or a <see cref="CoinStock"/> id at a market that is not a fleet carrier.</summary>
    internal bool AddedToOutfitting(EconomyMarket market,uint id)=>InPackStock(market,id)
        ||OutfittingAdditions.TryGetValue(id,out var hosts)&&hosts.Any(host=>InPackStock(market,host))
        ||CoinStock.Contains(id)&&!market.IsFleetCarrier;
    /// <summary>
    /// The hulls a market sells: its pack stock, plus every addition with a host hull in that stock. The pack list itself when no addition applies,
    /// so a market or a file without additions answers exactly as before; a market without a shipyard has no host hull and stays without one.
    /// </summary>
    internal IReadOnlyList<uint> ShipyardStock(EconomyMarket market)
    {
        if(ShipyardAdditions.Count==0||market.Shipyard.Count==0)return market.Shipyard;
        var added=ShipyardAdditions.Where(pair=>!market.Shipyard.Contains(pair.Key)&&pair.Value.Any(market.Shipyard.Contains)).Select(pair=>pair.Key).ToArray();
        return added.Length==0?market.Shipyard:market.Shipyard.Concat(added).Order().ToArray();
    }
    /// <summary>
    /// The official (id, symbol) of a module named by <paramref name="name"/> (case-insensitive): a priced non-merc entry first, then an
    /// unpriced identity. Null when neither lists it.
    /// </summary>
    internal (uint Id,string Name)? Identify(string name)
    {
        if(Modules.Values.Where(module=>!string.Equals(module.Category,"mercgear",StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault(module=>string.Equals(module.Name,name,StringComparison.OrdinalIgnoreCase)) is {} priced)return (priced.Id,priced.Name);
        return Identities.Values.FirstOrDefault(identity=>string.Equals(identity.Name,name,StringComparison.OrdinalIgnoreCase)) is {} known?(known.Id,known.Name):null;
    }
    /// <summary>Fighter by name (case-insensitive: specialise sends "independent_fighter") and exact variant.</summary>
    internal ReferenceFighter? Fighter(string name,string variant)=>Fighters.FirstOrDefault(fighter=>
        string.Equals(fighter.Name,name,StringComparison.OrdinalIgnoreCase)&&string.Equals(fighter.Variant,variant,StringComparison.Ordinal));
    /// <summary>Ship by its shipyard symbol; ships/buy sends it lowercase ("cobramkv").</summary>
    internal ReferenceShip? Ship(string name)=>Ships.Values.FirstOrDefault(ship=>string.Equals(ship.Name,name,StringComparison.OrdinalIgnoreCase));
    private NativeHullSlotClasses? hullSlotClasses;
    /// <summary>
    /// The client slot classes the slot rule uses with this file: the bundled table with every ship's optional slotClasses member on top
    /// (a hull slot mod's paired bundle, testing_tools/mod-manager ops hull.slot.add/resize). Without the member it is the bundled table.
    /// </summary>
    internal NativeHullSlotClasses HullSlotClasses=>hullSlotClasses??=NativeHullSlotClasses.Bundled.With(
        Ships.Values.Where(ship=>ship.SlotClasses is {Count:>0}).Select(ship=>(ship.Name,ship.SlotClasses!)));
    /// <summary>
    /// Optional member slotClasses of a ship (format edo-reference-prices/1): slot name -> client class 0..8, written by the mod manager
    /// only where the server would otherwise derive another capacity (an added compartment, a resized optional row or hardpoint). Every
    /// named slot must be in the ship's slot list.
    /// </summary>
    private static IReadOnlyDictionary<string,int>? SlotClasses(JsonElement ship,IReadOnlyList<string>? slots)
    {
        if(!ship.TryGetProperty("slotClasses",out var member)||member.ValueKind==JsonValueKind.Null)return null;
        var classes=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var slot in Members(ship,"slotClasses",MaximumSlots))
        {
            var name=SlotName(slot.Name);
            if(slots is null||!slots.Contains(name)||slot.Value.ValueKind!=JsonValueKind.Number||!slot.Value.TryGetInt32(out var value)||value is <0 or >8)
                throw new InvalidDataException("Reference slot class is invalid.");
            classes[name]=value;
        }
        return classes;
    }

    /// <param name="supplement">The file is the 4.5 supplement (<see cref="LawAndDisorder"/>): its addition hosts may be ships and modules of the base
    /// list, so they are checked when the two are merged rather than here.</param>
    // The original offline Data archive is immutable. Only replace its exact incomplete stock supplement.
    // A player's edited price file (or a newer complete one) remains authoritative.
    internal const string OriginalSupplementHash="dbf7350fa98d2a2dfc9b7e96508d0dc95418c8aaddb9f31fa6b3208802f0ee9a";
    internal static NativeReferencePrices Load(string path,bool supplement=false,string? serverFolder=null)
    {
        if(!File.Exists(path))throw new InvalidDataException("Reference price file is missing.");
        if(new FileInfo(path).Length>MaximumFileBytes)throw new InvalidDataException("Reference price file exceeds its bound.");
        try
        {
            var bytes=File.ReadAllBytes(path);
            if(supplement&&Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))==OriginalSupplementHash)
            {
                var correction=Path.Combine(serverFolder??AppContext.BaseDirectory,"outfitting-45.json");
                if(File.Exists(correction))
                {
                    if(new FileInfo(correction).Length>MaximumFileBytes)throw new InvalidDataException("Outfitting correction exceeds its bound.");
                    bytes=File.ReadAllBytes(correction);
                }
                else OfflineDiagnostics.Current?.Write("warning","shipyard","prices.v2.correction-missing",
                    "outfitting-45.json is missing beside the server: the new mine launchers are not sold and Merc Gear has no special modifiers.");
            }
            return Parse(bytes,supplement);
        }
        catch(JsonException error){throw new InvalidDataException("Reference price file is malformed.",error);}
        catch(InvalidOperationException error){throw new InvalidDataException("Reference price file has a mistyped member.",error);}
        catch(FormatException error){throw new InvalidDataException("Reference price file has a malformed number.",error);}
    }
    internal static NativeReferencePrices Parse(ReadOnlySpan<byte> bytes,bool supplement=false)
    {
        using var document=JsonDocument.Parse(bytes.ToArray(),new JsonDocumentOptions{MaxDepth=16});
        var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("format",out var format)||format.ValueKind!=JsonValueKind.String||format.GetString()!=Format)
            throw new InvalidDataException($"Reference price file is not {Format}.");
        var modules=new Dictionary<uint,ReferenceModule>();
        foreach(var item in Members(root,"modules",MaximumModules))
        {
            var id=Id(item.Name);var value=item.Value;
            modules[id]=new(id,Name(value,"name"),value.TryGetProperty("category",out var c)&&c.ValueKind==JsonValueKind.String?c.GetString()!:"",Price(value,"cost"),
                value.TryGetProperty("mercCoins",out var coins)&&coins.ValueKind!=JsonValueKind.Null?Coins(coins):0);
        }
        // Merc-coin pre-engineered variants share their base module's name under other ids; credit entries must be unique.
        if(modules.Values.Where(module=>!string.Equals(module.Category,"mercgear",StringComparison.OrdinalIgnoreCase)).GroupBy(module=>module.Name,StringComparer.Ordinal).Any(group=>group.Count()>1))
            throw new InvalidDataException("Reference module names must be unique.");
        var ships=new Dictionary<uint,ReferenceShip>();
        foreach(var item in Members(root,"ships",MaximumShips))
        {
            var id=Id(item.Name);var value=item.Value;
            var defaults=new Dictionary<string,uint>(StringComparer.Ordinal);
            foreach(var slot in Members(value,"defaultModules",MaximumSlots))defaults[SlotName(slot.Name)]=slot.Value.ValueKind==JsonValueKind.Number&&slot.Value.TryGetUInt32(out var module)&&module!=0
                ?module:throw new InvalidDataException("Reference default module id is invalid.");
            IReadOnlyList<string>? slots=null;
            if(value.TryGetProperty("slots",out var list)&&list.ValueKind!=JsonValueKind.Null)
            {
                if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>MaximumSlots)throw new InvalidDataException("Reference slot list is invalid.");
                slots=list.EnumerateArray().Select(entry=>SlotName(entry.ValueKind==JsonValueKind.String?entry.GetString()!:"")).ToArray();
                if(slots.Distinct(StringComparer.Ordinal).Count()!=slots.Count||defaults.Keys.Any(key=>!slots.Contains(key)))throw new InvalidDataException("Reference slot list does not cover the default fit.");
            }
            IReadOnlyList<KeyValuePair<string,uint>>? fixedModules=null;
            if(value.TryGetProperty("fixedModules",out var fixedList)&&fixedList.ValueKind!=JsonValueKind.Null)
                fixedModules=Members(value,"fixedModules",MaximumSlots).Select(slot=>new KeyValuePair<string,uint>(SlotName(slot.Name),
                    slot.Value.ValueKind==JsonValueKind.Number&&slot.Value.TryGetUInt32(out var module)&&module!=0?module:throw new InvalidDataException("Reference fixed module id is invalid."))).ToArray();
            float? reserve=null;
            if(value.TryGetProperty("reserveFuel",out var r)&&r.ValueKind!=JsonValueKind.Null)
                reserve=r.ValueKind==JsonValueKind.Number&&r.GetSingle() is var level&&float.IsFinite(level)&&level is >=0 and <=1000?level:throw new InvalidDataException("Reference reserve fuel is invalid.");
            ships[id]=new(id,Name(value,"name"),Price(value,"basevalue"),defaults,slots,fixedModules,reserve,SlotClasses(value,slots));
        }
        if(ships.Values.GroupBy(ship=>ship.Name,StringComparer.OrdinalIgnoreCase).Any(group=>group.Count()>1))throw new InvalidDataException("Reference ship names must be unique.");
        var fighters=new List<ReferenceFighter>();
        if(root.TryGetProperty("fighters",out var fighterMap)&&fighterMap.ValueKind!=JsonValueKind.Null)
            foreach(var item in Members(root,"fighters",MaximumFighters))
            {
                var value=item.Value;
                if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Reference member fighters has a non-object entry.");
                var id=value.TryGetProperty("id",out var idValue)&&idValue.ValueKind==JsonValueKind.Number&&idValue.TryGetUInt32(out var parsed)&&parsed!=0
                    ?parsed:throw new InvalidDataException("Reference fighter id is invalid.");
                fighters.Add(new(id,Name(value,"name"),Name(value,"variant"),Price(value,"cost"),value.TryGetProperty("restock",out _)?Price(value,"restock"):0));
            }
        if(fighters.GroupBy(fighter=>(fighter.Name.ToLowerInvariant(),fighter.Variant)).Any(group=>group.Count()>1))throw new InvalidDataException("Reference fighter variants must be unique.");
        var identities=new Dictionary<uint,ReferenceModuleIdentity>();
        if(root.TryGetProperty("moduleIdentities",out var identityMap)&&identityMap.ValueKind!=JsonValueKind.Null)
        {
            foreach(var item in Members(root,"moduleIdentities",MaximumIdentities))
            {
                var id=Id(item.Name);var value=item.Value;
                if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Reference member moduleIdentities has a non-object entry.");
                int? size=null;
                if(value.TryGetProperty("class",out var c)&&c.ValueKind!=JsonValueKind.Null)
                    size=c.ValueKind==JsonValueKind.Number&&c.TryGetInt32(out var number)&&number is >=0 and <=8?number:throw new InvalidDataException("Reference module class is invalid.");
                string? rating=null;
                if(value.TryGetProperty("rating",out var r)&&r.ValueKind!=JsonValueKind.Null)
                    rating=r.ValueKind==JsonValueKind.String&&r.GetString() is {Length:1} letter&&char.IsAsciiLetterUpper(letter[0])?letter:throw new InvalidDataException("Reference module rating is invalid.");
                var identity=new ReferenceModuleIdentity(id,Name(value,"name"),Optional(value,"category"),size,rating,Optional(value,"source"));
                // An id or a symbol has one meaning across the whole file: identities never rebind a priced entry.
                if(modules.TryGetValue(id,out var priced)&&!string.Equals(priced.Name,identity.Name,StringComparison.Ordinal)
                    ||modules.Values.Any(module=>module.Id!=id&&!string.Equals(module.Category,"mercgear",StringComparison.OrdinalIgnoreCase)
                        &&string.Equals(module.Name,identity.Name,StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Reference module identity conflicts with the price list.");
                identities[id]=identity;
            }
            if(identities.Values.GroupBy(identity=>identity.Name,StringComparer.OrdinalIgnoreCase).Any(group=>group.Count()>1))
                throw new InvalidDataException("Reference module identity names must be unique.");
        }
        var ordinary=new Dictionary<ulong,IReadOnlyList<uint>>();
        if(root.TryGetProperty("ordinaryOutfitting",out _))
            foreach(var market in Members(root,"ordinaryOutfitting",4096))
            {
                if(!ulong.TryParse(market.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var marketId)||marketId==0
                    ||market.Value.ValueKind!=JsonValueKind.Object||ordinary.ContainsKey(marketId))
                    throw new InvalidDataException("Ordinary outfitting market is invalid or duplicated.");
                if(!market.Value.TryGetProperty("sourceSha256",out var source)||source.ValueKind!=JsonValueKind.String
                    ||source.GetString() is not {Length:64} hash||!hash.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException("Ordinary outfitting source hash is invalid.");
                var ids=new HashSet<uint>();
                foreach(var entry in Members(market.Value,"modules",4096))
                {
                    var id=Id(entry.Name);
                    if(!ids.Add(id)||entry.Value.ValueKind!=JsonValueKind.Object||!modules.TryGetValue(id,out var module)
                        ||!module.ForCredits||module.Category is not ("module" or "weapon" or "utility")
                        ||Name(entry.Value,"name")!=module.Name||Optional(entry.Value,"category")!=module.Category)
                        throw new InvalidDataException("Ordinary outfitting entry must match a unique positive-credit reference identity.");
                }
                ordinary.Add(marketId,ids.Order().ToArray());
            }
        var additions=new Dictionary<uint,IReadOnlyList<uint>>();
        if(root.TryGetProperty("shipyardAdditions",out var additionMember)&&additionMember.ValueKind!=JsonValueKind.Null)
        {
            foreach(var entry in Members(root,"shipyardAdditions",MaximumAdditions))
            {
                var id=Id(entry.Name);
                if(entry.Value.ValueKind!=JsonValueKind.Object||!ships.ContainsKey(id)||additions.ContainsKey(id)
                    ||!entry.Value.TryGetProperty("soldWith",out var hosts)||hosts.ValueKind!=JsonValueKind.Array||hosts.GetArrayLength() is 0 or >MaximumAdditions)
                    throw new InvalidDataException("Shipyard addition must name a listed ship and its host hulls.");
                var listed=new List<uint>();
                foreach(var host in hosts.EnumerateArray())
                    if(host.ValueKind!=JsonValueKind.Number||!host.TryGetUInt32(out var value)||value==id||!supplement&&!ships.ContainsKey(value)||listed.Contains(value))
                        throw new InvalidDataException("Shipyard addition host must be another listed ship, named once.");
                    else listed.Add(value);
                additions.Add(id,listed);
            }
            if(additions.Values.Any(hosts=>hosts.Any(additions.ContainsKey)))throw new InvalidDataException("Shipyard addition hosts must be stocked by the pack, not added themselves.");
        }
        var moduleAdditions=new Dictionary<uint,IReadOnlyList<uint>>();
        if(root.TryGetProperty("outfittingAdditions",out var moduleMember)&&moduleMember.ValueKind!=JsonValueKind.Null)
        {
            foreach(var entry in Members(root,"outfittingAdditions",MaximumModuleAdditions))
            {
                var id=Id(entry.Name);
                if(entry.Value.ValueKind!=JsonValueKind.Object||!modules.TryGetValue(id,out var added)||!added.ForCredits||moduleAdditions.ContainsKey(id)
                    ||!entry.Value.TryGetProperty("soldWith",out var hosts)||hosts.ValueKind!=JsonValueKind.Array||hosts.GetArrayLength() is 0 or >MaximumModuleAdditions)
                    throw new InvalidDataException("Outfitting addition must name a credit-priced module and its host modules.");
                var listed=new List<uint>();
                foreach(var host in hosts.EnumerateArray())
                    if(host.ValueKind!=JsonValueKind.Number||!host.TryGetUInt32(out var value)||value==id||!supplement&&!modules.ContainsKey(value)||listed.Contains(value))
                        throw new InvalidDataException("Outfitting addition host must be another listed module, named once.");
                    else listed.Add(value);
                moduleAdditions.Add(id,listed);
            }
            if(moduleAdditions.Values.Any(hosts=>hosts.Any(moduleAdditions.ContainsKey)))throw new InvalidDataException("Outfitting addition hosts must be stocked by the pack, not added themselves.");
        }
        var mercGear=new Dictionary<uint,(string Name,long MercCoins)>();
        var blueprints=new Dictionary<uint,NativeModuleEngineering>();
        if(root.TryGetProperty("mercGear",out var mercMember)&&mercMember.ValueKind!=JsonValueKind.Null)
        {
            // The rows are the base list's (they are checked against it in Merge), so only a supplement may price them.
            if(!supplement)throw new InvalidDataException("Only the 4.5 supplement may carry mercGear.");
            foreach(var entry in Members(root,"mercGear",MaximumModuleAdditions))
            {
                var id=Id(entry.Name);
                if(entry.Value.ValueKind!=JsonValueKind.Object||!entry.Value.TryGetProperty("mercCoins",out var coins))
                    throw new InvalidDataException("A mercGear entry must name a base merc gear row and its coin price.");
                var price=Coins(coins);
                if(price<=0)throw new InvalidDataException("A mercGear coin price must be positive.");
                mercGear.Add(id,(Name(entry.Value,"name"),price));
                if(entry.Value.TryGetProperty("modifiers",out var modifiers))
                {
                    if(modifiers.ValueKind!=JsonValueKind.Array||modifiers.GetArrayLength() is 0 or >64)
                        throw new InvalidDataException("Invalid Merc Gear modifier count.");
                    var list=new List<NativeModuleModifier>();
                    foreach(var modifier in modifiers.EnumerateArray())
                    {
                        if(modifier.ValueKind!=JsonValueKind.Object||!modifier.TryGetProperty("type",out var type)
                            ||type.ValueKind!=JsonValueKind.Number||!type.TryGetUInt32(out var kind)||kind is not (1 or 3)
                            ||!modifier.TryGetProperty("value",out var amount)||amount.ValueKind!=JsonValueKind.Number
                            ||!amount.TryGetDouble(out var value)||!double.IsFinite(value))
                            throw new InvalidDataException("Invalid Merc Gear modifier.");
                        list.Add(new(Name(modifier,"name"),value,kind));
                    }
                    var engineering=new NativeModuleEngineering{RecipeId=0,EngineerId=0,RecipeVersion=0,CraftCount=0,
                        RecipeName=Name(entry.Value,"recipeName"),RecipeLevel=1,Progress=1,Modifiers=list,
                        MercName=Optional(entry.Value,"nameEngineered"),MercTags=Optional(entry.Value,"tags")};
                    try{engineering.Validate();}
                    catch(ArgumentException e){throw new InvalidDataException("Invalid locked Merc Gear blueprint.",e);}
                    blueprints.Add(id,engineering);
                }
                if(modules.TryGetValue(id,out var addedMerc)&&(addedMerc.Category!="mercgear"||addedMerc.Cost!=0
                    ||addedMerc.Name!=mercGear[id].Name||!blueprints.ContainsKey(id)))
                    throw new InvalidDataException("An added Merc Gear module requires matching captured engineering.");
            }
        }
        return new(ships,modules,fighters,identities,ordinary,additions,moduleAdditions,ModuleRulesOf(root,modules,ships),mercGear){MercBlueprints=blueprints};
    }
    private const int MaximumModuleAdditions=256;
    /// <summary>Category of a module row the 4.5 list withdraws from sale (<see cref="LawAndDisorder"/>): never sold, its identity kept.</summary>
    internal const string Withdrawn="withdrawn";
    /// <summary>
    /// Rules section 12 (docs/v2/LAW-AND-DISORDER-RULES.md): the Kill Warrant Scanner is removed from the game in 4.5. Its rows stay known (a
    /// fitted or stored one keeps its identity and value; the 337337 client still has the item, client library blob 1c3c0045...) but are not sold.
    /// </summary>
    internal static bool WithdrawnIn45(string name)=>name.StartsWith("Hpt_CrimeScanner_",StringComparison.OrdinalIgnoreCase);
    private readonly object lawGate=new();
    private (NativeReferencePrices? Supplement,NativeReferencePrices Merged)? law;
    /// <summary>
    /// The list a 337337 ("Law and Disorder") commander is served (docs/v2/V2-CONTENT.md): this list, with the 4.5 supplement
    /// (EDO_REFERENCE_PRICES_337337, same format) added on top and the Kill Warrant Scanner withdrawn. The supplement only adds: a ship, module or
    /// identity id it shares with this list, or a name bound to another id, refuses it (logged; this list alone, KWS withdrawn, is served).
    /// Ordinary outfitting rows and shipyard additions are merged per market and per hull. The one exception to "only adds": mercGear puts a coin price
    /// on a base merc gear row of the same symbol (<see cref="CoinStock"/>). A legacy commander never gets this list.
    /// The result is cached per supplement instance.
    /// </summary>
    internal NativeReferencePrices LawAndDisorder(NativeReferencePrices? supplement)
    {
        lock(lawGate)
        {
            if(law is {} cached&&ReferenceEquals(cached.Supplement,supplement))return cached.Merged;
            NativeReferencePrices merged;
            try{merged=Merge(supplement);}
            catch(InvalidDataException error)
            {
                OfflineDiagnostics.Current?.Write("warning","shipyard","prices.v2.refused","The 337337 price supplement conflicts with the price list; it is not served.",exception:error);
                merged=Merge(null);
            }
            law=(supplement,merged);
            return merged;
        }
    }
    private NativeReferencePrices Merge(NativeReferencePrices? supplement)
    {
        var ships=new Dictionary<uint,ReferenceShip>(Ships);
        var modules=Modules.ToDictionary(pair=>pair.Key,pair=>WithdrawnIn45(pair.Value.Name)?pair.Value with{Cost=0,Category=Withdrawn,MercCoins=0}:pair.Value);
        var identities=new Dictionary<uint,ReferenceModuleIdentity>(Identities);
        var ordinary=OrdinaryOutfitting.ToDictionary(pair=>pair.Key,pair=>pair.Value);
        var additions=new Dictionary<uint,IReadOnlyList<uint>>(ShipyardAdditions);
        var moduleAdditions=new Dictionary<uint,IReadOnlyList<uint>>(OutfittingAdditions);
        var fighters=Fighters.ToList();
        var coinStock=new HashSet<uint>();
        if(supplement is not null)
        {
            foreach(var (id,ship) in supplement.Ships)
                if(!ships.TryAdd(id,ship)||Ships.Values.Any(value=>string.Equals(value.Name,ship.Name,StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("The 337337 supplement repeats a listed ship.");
            foreach(var (id,module) in supplement.Modules)
                if(!modules.TryAdd(id,module))throw new InvalidDataException("The 337337 supplement repeats a listed module id.");
            if(modules.Values.Where(module=>!string.Equals(module.Category,"mercgear",StringComparison.OrdinalIgnoreCase)).GroupBy(module=>module.Name,StringComparer.OrdinalIgnoreCase).Any(group=>group.Count()>1))
                throw new InvalidDataException("The 337337 supplement binds a listed module name to another id.");
            foreach(var (id,identity) in supplement.Identities)
                if(modules.ContainsKey(id)&&!string.Equals(modules[id].Name,identity.Name,StringComparison.Ordinal)||!identities.TryAdd(id,identity))
                    throw new InvalidDataException("The 337337 supplement repeats or rebinds a module identity.");
            // The Parse rules across both files: an identity name is unique and never names a credit module under another id.
            if(identities.Values.GroupBy(identity=>identity.Name,StringComparer.OrdinalIgnoreCase).Any(group=>group.Count()>1)
                ||identities.Values.Any(identity=>modules.Values.Any(module=>module.Id!=identity.Id&&!string.Equals(module.Category,"mercgear",StringComparison.OrdinalIgnoreCase)
                    &&string.Equals(module.Name,identity.Name,StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("The 337337 supplement binds a module identity name to another id.");
            foreach(var (market,ids) in supplement.OrdinaryOutfitting)
                ordinary[market]=ordinary.TryGetValue(market,out var listed)?listed.Union(ids).Order().ToArray():ids;
            foreach(var (hull,hosts) in supplement.ShipyardAdditions)
                if(!additions.TryAdd(hull,hosts))throw new InvalidDataException("The 337337 supplement repeats a shipyard addition.");
            if(additions.Values.Any(hosts=>hosts.Any(host=>!ships.ContainsKey(host)||additions.ContainsKey(host))))
                throw new InvalidDataException("A 337337 shipyard addition names an unlisted or added host.");
            foreach(var (module,hosts) in supplement.OutfittingAdditions)
                if(!moduleAdditions.TryAdd(module,hosts))throw new InvalidDataException("The 337337 supplement repeats an outfitting addition.");
            // A host withdrawn in 4.5 (the Kill Warrant Scanner) is still stocked by the pack, so it may host; it only has to be a listed module.
            if(moduleAdditions.Values.Any(hosts=>hosts.Any(host=>!modules.ContainsKey(host)||moduleAdditions.ContainsKey(host))))
                throw new InvalidDataException("A 337337 outfitting addition names an unlisted or added host.");
            fighters.AddRange(supplement.Fighters.Where(fighter=>!fighters.Any(value=>string.Equals(value.Name,fighter.Name,StringComparison.OrdinalIgnoreCase)&&value.Variant==fighter.Variant)));
            // Merc Gear (docs/v2/V2-CONTENT.md): each entry prices a base merc gear row of the same symbol that carries no other coin price.
            foreach(var (id,(name,coins)) in supplement.MercGearPrices)
            {
                if(!modules.TryGetValue(id,out var row)||!string.Equals(row.Category,"mercgear",StringComparison.OrdinalIgnoreCase)
                    ||!string.Equals(row.Name,name,StringComparison.Ordinal)||row.MercCoins!=0&&row.MercCoins!=coins)
                    throw new InvalidDataException("A 337337 mercGear entry names no listed merc gear row of that symbol.");
                modules[id]=row with{MercCoins=coins,PreEngineering=supplement.MercBlueprints.GetValueOrDefault(id)};
                coinStock.Add(id);
            }
        }
        var merc=modules.Values.Where(module=>string.Equals(module.Category,"mercgear",StringComparison.OrdinalIgnoreCase)).ToLookup(module=>module.Name,module=>module.Id,StringComparer.OrdinalIgnoreCase);
        var twins=modules.Values.Where(module=>module.ForCredits&&merc.Contains(module.Name)).ToDictionary(module=>module.Id,module=>merc[module.Name].ToArray());
        return new(ships,modules,fighters,identities,ordinary,additions,moduleAdditions,ModuleRules,coinStock:coinStock){MercTwins=twins};
    }
    private const int MaximumModuleRules=1024,MaximumRuleHulls=64;
    internal const long MaximumCloneCargo=4096;
    /// <summary>
    /// Optional members written by the mod manager's module.clone op: moduleCargoCapacity {symbol: tons} names a priced cargo rack
    /// (1..4096 t), moduleHulls {symbol: [hull symbol]} names a priced module and listed ships. Absent or null members are no rules.
    /// </summary>
    private static NativeModuleRules ModuleRulesOf(JsonElement root,IReadOnlyDictionary<uint,ReferenceModule> modules,IReadOnlyDictionary<uint,ReferenceShip> ships)
    {
        var priced=modules.Values.Where(module=>module.ForCredits).Select(module=>module.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var capacity=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
        if(root.TryGetProperty("moduleCargoCapacity",out var tonsMember)&&tonsMember.ValueKind!=JsonValueKind.Null)
            foreach(var entry in Members(root,"moduleCargoCapacity",MaximumModuleRules))
            {
                if(!priced.Contains(entry.Name)||!entry.Name.Contains("cargorack",StringComparison.OrdinalIgnoreCase)||capacity.ContainsKey(entry.Name)
                    ||entry.Value.ValueKind!=JsonValueKind.Number||!entry.Value.TryGetInt64(out var tons)||tons is <1 or >MaximumCloneCargo)
                    throw new InvalidDataException("Module cargo capacity must name a priced cargo rack once, with 1 to 4096 tons.");
                capacity.Add(entry.Name,tons);
            }
        var hulls=new Dictionary<string,IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if(root.TryGetProperty("moduleHulls",out var hullMember)&&hullMember.ValueKind!=JsonValueKind.Null)
        {
            var shipNames=ships.Values.Select(ship=>ship.Name).ToHashSet(StringComparer.Ordinal);
            foreach(var entry in Members(root,"moduleHulls",MaximumModuleRules))
            {
                if(!priced.Contains(entry.Name)||hulls.ContainsKey(entry.Name)||entry.Value.ValueKind!=JsonValueKind.Array||entry.Value.GetArrayLength() is 0 or >MaximumRuleHulls
                    ||entry.Value.EnumerateArray().Any(hull=>hull.ValueKind!=JsonValueKind.String||!shipNames.Contains(hull.GetString()!)))
                    throw new InvalidDataException("Module hull restriction must name a priced module once and listed ships.");
                hulls.Add(entry.Name,entry.Value.EnumerateArray().Select(hull=>hull.GetString()!).Distinct(StringComparer.Ordinal).ToArray());
            }
        }
        return capacity.Count==0&&hulls.Count==0?NativeModuleRules.Empty:new(capacity,hulls);
    }
    private static IEnumerable<JsonProperty> Members(JsonElement value,string name,int maximum)
    {
        if(!value.TryGetProperty(name,out var map)||map.ValueKind!=JsonValueKind.Object)throw new InvalidDataException($"Reference member {name} is not an object.");
        var members=map.EnumerateObject().ToArray();
        if(members.Length>maximum)throw new InvalidDataException($"Reference member {name} exceeds its bound.");
        if(members.Select(member=>member.Name).Distinct(StringComparer.Ordinal).Count()!=members.Length)throw new InvalidDataException($"Reference member {name} has duplicate keys.");
        if(name is "ships" or "modules"&&members.Any(member=>member.Value.ValueKind!=JsonValueKind.Object))throw new InvalidDataException($"Reference member {name} has a non-object entry.");
        return members;
    }
    private static uint Id(string text)=>uint.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id)&&id!=0?id:throw new InvalidDataException("Reference id is invalid.");
    private static string Name(JsonElement value,string name)=>value.TryGetProperty(name,out var x)&&x.ValueKind==JsonValueKind.String&&x.GetString() is {Length:>0 and <=MaximumName} text
        &&text.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch=='_')?text:throw new InvalidDataException("Reference name is invalid.");
    private static string Optional(JsonElement value,string name)=>!value.TryGetProperty(name,out var x)||x.ValueKind==JsonValueKind.Null?""
        :x.ValueKind==JsonValueKind.String&&x.GetString() is {Length:<=MaximumName} text&&text.All(ch=>ch>=' '&&ch<='~')?text:throw new InvalidDataException($"Reference member {name} is invalid.");
    private static string SlotName(string text)=>text.Length is >0 and <=MaximumName&&text.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch=='_')?text:throw new InvalidDataException("Reference slot name is invalid.");
    private static long Coins(JsonElement value)=>value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var coins)&&coins is >=0 and <=NativeMercCoinPolicy.MaximumBalance
        ?coins:throw new InvalidDataException("Reference coin price is invalid.");
    private static long Price(JsonElement value,string name)=>value.TryGetProperty(name,out var x)&&x.ValueKind==JsonValueKind.Number&&x.TryGetInt64(out var price)
        &&price is >=0 and <=NativeStationModel.MaximumCredits?price:throw new InvalidDataException("Reference price is invalid.");
}

/// <summary>
/// Lazily loads <see cref="NativeReferencePrices"/> from EDO_REFERENCE_PRICES. A missing or invalid file is logged and
/// retried after 30 s; meanwhile purchases stay refused (409) and offer lists stay empty. Prices are never invented.
/// </summary>
internal sealed class NativeReferencePriceSource
{
    internal const string Variable="EDO_REFERENCE_PRICES";
    internal const long RetryMilliseconds=30_000;
    private readonly object gate=new();
    private readonly string? path;
    private readonly bool supplement;
    private readonly Func<long> clock;
    private long nextAttempt=long.MinValue;
    private NativeReferencePrices? loaded;
    internal NativeReferencePriceSource(string? path,Func<long>? clock=null,bool supplement=false)
    {
        this.path=string.IsNullOrWhiteSpace(path)?null:path.Trim();
        this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        this.supplement=supplement;
    }
    /// <summary>The optional 4.5 supplement (docs/v2/V2-CONTENT.md): rows served to 337337 commanders only (<see cref="NativeReferencePrices.LawAndDisorder"/>).</summary>
    internal const string LawAndDisorderVariable="EDO_REFERENCE_PRICES_337337";
    internal static NativeReferencePriceSource FromEnvironment()=>new(Environment.GetEnvironmentVariable(Variable));
    internal static NativeReferencePriceSource LawAndDisorderFromEnvironment()=>new(Environment.GetEnvironmentVariable(LawAndDisorderVariable),supplement:true);
    internal NativeReferencePrices? Get()
    {
        lock(gate)
        {
            if(loaded is not null||path is null)return loaded;
            var now=clock();
            if(now<nextAttempt)return null;
            try{loaded=NativeReferencePrices.Load(path,supplement);}
            catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                nextAttempt=now+RetryMilliseconds;
                OfflineDiagnostics.Current?.Write("warning","shipyard","prices.unavailable","Local reference price file is invalid; purchases are refused.",exception:error);
            }
            return loaded;
        }
    }
}
