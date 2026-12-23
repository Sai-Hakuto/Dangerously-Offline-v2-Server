using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

public sealed record MarketDataMarket(ulong MarketId,string SystemName,string Name,double Distance,string MarketState,ulong SystemAddress,bool BlackMarket,bool CommoditiesService,
    IReadOnlyList<MarketCommodity> Commodities,bool AllowDumping,long SimulatedAt,bool SmallPads,bool MediumPads,bool LargePads,bool Surface,
    bool CommodityOverridesOnly=false,bool AcceptsStolenWithoutBlackmarket=false,bool CriminalMarket=false);
public sealed record MarketDataSystem(ulong Address,string Name,bool HasFleetCarriers,IReadOnlyList<MarketDataMarket> Markets,string TechBroker,string MaterialTrader,
    bool BlackMarket,bool Facilitator,bool VoucherRedemption,bool CarrierVendor,bool ModulePacks,long CacheUntil,bool Underworld=false,bool CriminalMarket=false);
public sealed record EconomyShare(string Id,string Name,double Proportion);
/// <summary>Starsystem-document market members (see <see cref="EconomyMappers.WriteStarsystemFields"/>).</summary>
public sealed record StarsystemMarketFields(IReadOnlyList<KeyValuePair<string,string>> Imported,IReadOnlyList<KeyValuePair<string,string>> Exported,
    IReadOnlyList<EconomyShare> Economies,IReadOnlyList<string> Services,(int Small,int Medium,int Large) Pads);

/// <summary>
/// Pure JSON mappers for the captured wire shapes; member names and order follow the captured responses.
/// Utf8JsonWriter only: exact order, exact UInt64 numbers, AOT-safe.
/// </summary>
public static class EconomyMappers
{
    /// <summary>Captured member order of a market/list and market/trade commodity entry.</summary>
    public static readonly string[] CommodityMembers=["id","categoryname","name","stock","buyPrice","sellPrice","fencePrice","demand","legality","meanPrice","demandBracket","stockBracket","consumer","producer","rare"];
    /// <summary>marketdata cacheuntil = now + 9 h (observed about 35000 s ahead).</summary>
    public const long CacheSeconds=9*3600;
    /// <summary>
    /// Starsystem-document service keys (official lowercase spellings) with the Spansh service names that yield each one.
    /// Derived from 797 stations matched by market id between captured official documents and an economy pack:
    /// - every dockable official station carries "stationmenu" (the client's station-services panel gate: without it every
    ///   service except hangar/launch is greyed out), "dock", "autodock" and "contacts"; Spansh lists "Station Operations" and
    ///   "Flight Controller" on exactly those stations (Jaccard 1.00 over 765), while its own "Station Menu"/"Dock" entries miss
    ///   some, so either implies the core set (<see cref="CoreServices"/>);
    /// - "flightController"/"stationOperations" are never emitted: officially they appear only as "unavailable" on gameplayPOI entries;
    /// - "Fleet Carrier Administration" → modulepacks and "Construction Services" → colonisationcontribution rest on one station each (weak);
    /// - "Fleet Carrier Vendor" → carriervendor (the station-services gate of the carrier vendor contact): 1 of 1 official carriervendor station
    ///   matches, 0 contradictions over 2,984 markets of 63 captured systems (weak; official order shop, carriervendor, modulepacks);
    /// - not emitted (no pack source): registeringcolonisation ("faction"/"ok" semantics unknown) and non-"ok" status strings
    ///   (unavailable, unmanned, debtState, private, decommissioned). Official key order varies per station, so order is fixed here.
    /// </summary>
    public static readonly (string Key,string[] Spansh)[] DocumentServices=
    [
        ("dock",["Dock","Docking"]),("contacts",["Contacts"]),("exploration",["Universal Cartographics"]),("socialspace",["Social Space"]),
        ("commodities",["Market"]),("blackmarket",["Black Market"]),("refuel",["Refuel"]),("repair",["Repair"]),("rearm",["Restock","Rearm"]),
        ("outfitting",["Outfitting"]),("shipyard",["Shipyard"]),("missionsgenerated",["Missions Generated"]),("crewlounge",["Crew Lounge"]),
        ("autodock",["Autodock"]),("tuning",["Tuning"]),("searchrescue",["Search and Rescue"]),("techbroker",["Technology Broker"]),
        ("materialtrader",["Material Trader"]),("facilitator",["Interstellar Factors Contact"]),("voucherredemption",["Redemption Office"]),
        ("stationmenu",["Station Menu"]),("shop",["Shop"]),("apexinterstellar",["Apex Interstellar"]),("bartender",["Bartender"]),
        ("frontlinesolutions",["Frontline Solutions"]),("pioneersupplies",["Pioneer Supplies"]),("vistagenomics",["Vista Genomics"]),
        ("missions",["Missions"]),("engineer",["Workshop"]),("refinery",["Refinery Contact"]),("livery",["Livery"]),("powerplay",["Powerplay"]),
        ("squadronbank",["Squadron Bank"]),("carrierfuel",["Fleet Carrier Fuel"]),("carriermanagement",["Fleet Carrier Management"]),
        ("carriervendor",["Fleet Carrier Vendor"]),("modulepacks",["Fleet Carrier Administration"]),("colonisationcontribution",["Construction Services"]),
    ];
    /// <summary>Keys every dockable official station carries; implied by any of <see cref="DockableMarkers"/>.</summary>
    public static readonly string[] CoreServices=["dock","contacts","autodock","stationmenu"];
    /// <summary>Spansh services that mark a dockable station.</summary>
    public static readonly string[] DockableMarkers=["Station Operations","Flight Controller","Dock","Docking","Station Menu"];

    /// <summary>Starsystem-document service keys for one market (see <see cref="DocumentServices"/>), each with value "ok".</summary>
    public static IReadOnlyList<string> DocumentServiceKeys(EconomyMarket market)
    {
        var dockable=DockableMarkers.Any(market.HasService);
        return DocumentServices.Where(service=>service.Spansh.Any(market.HasService)||dockable&&CoreServices.Contains(service.Key))
            .Select(service=>service.Key).ToArray();
    }

    /// <summary>GET /2.0/elite/market/list: {inventory, commodities, allowsDumping}.</summary>
    public static string MarketList(JsonElement inventory,IEnumerable<MarketCommodity> commodities,bool allowsDumping=true)=>Write(writer=>
    {
        writer.WriteStartObject();
        WriteInventory(writer,inventory);WriteCommodities(writer,commodities);writer.WriteBoolean("allowsDumping",allowsDumping);
        writer.WriteEndObject();
    });
    /// <summary>PUT /2.0/elite/market/trade: {credits, debt, inventory, lastModified{sec,ms}, commodities, allowsDumping}.</summary>
    public static string MarketTrade(long credits,long debt,JsonElement inventory,long lastModifiedUnixMs,IEnumerable<MarketCommodity> commodities,bool allowsDumping=true)=>Write(writer=>
    {
        if(lastModifiedUnixMs<0)throw new ArgumentOutOfRangeException(nameof(lastModifiedUnixMs));
        writer.WriteStartObject();
        writer.WriteNumber("credits",credits);writer.WriteNumber("debt",debt);
        WriteInventory(writer,inventory);
        writer.WriteStartObject("lastModified");writer.WriteNumber("sec",lastModifiedUnixMs/1000);writer.WriteNumber("ms",lastModifiedUnixMs%1000);writer.WriteEndObject();
        WriteCommodities(writer,commodities);writer.WriteBoolean("allowsDumping",allowsDumping);
        writer.WriteEndObject();
    });
    /// <summary>
    /// GET /2.0/elite/starsystem/marketdata. Commodity entries: producer (supply&gt;0, takes precedence) →
    /// {buyPrice, sellPrice, illegalJurisdictionQty, type}; consumer → {sellPrice, illegalJurisdictionQty, type}; prohibited goods
    /// append "illegal":1. Captured illegalJurisdictionQty values (e.g. 37, 13) have unknown meaning: emitted as 1 when prohibited, else 0.
    /// Goods neither produced nor consumed are omitted. A fleet-carrier market adds "commodityOverridesOnly":true after simulatedAt
    /// (captured: present, always true, on 350 of 350 callsign-named carrier markets and on no other market of 3,331).
    /// </summary>
    /// <param name="lawAndDisorder">A 337337 commander: the 4.5 shape (<see cref="IllegalElsewhere45"/>); false (legacy): the 4.4 shape, unchanged.</param>
    public static string StarsystemMarketData(IEnumerable<MarketDataSystem> systems,bool lawAndDisorder=false)=>Write(writer=>
    {
        writer.WriteStartObject();writer.WriteStartObject("starsystems");
        foreach(var system in systems)
        {
            writer.WriteStartObject(Id(system.Address));
            writer.WriteBoolean("hasFleetCarriers",system.HasFleetCarriers);writer.WriteString("name",system.Name);
            writer.WriteStartObject("markets");
            foreach(var market in system.Markets)
            {
                writer.WriteStartObject(Id(market.MarketId));
                writer.WriteString("id",Id(market.MarketId));writer.WriteString("systemName",market.SystemName);writer.WriteString("name",market.Name);
                writer.WriteNumber("distFromSystem",market.Distance);writer.WriteString("market_state",market.MarketState);writer.WriteString("starsystem_id",Id(market.SystemAddress));
                writer.WriteString("service_blackmarket",market.BlackMarket?"1":"0");writer.WriteString("service_commodities",market.CommoditiesService?"1":"0");
                writer.WriteNull("maxCreateCommodities");writer.WriteNull("colonisationTemplate");
                writer.WriteStartObject("commodities");
                foreach(var c in market.Commodities.OrderBy(value=>value.Id))
                {
                    if(c.Consumer==0&&c.Producer==0)continue;
                    var illegal=c.Legality.Length>0;
                    writer.WriteStartObject(Id(c.Id));
                    if(c.Producer!=0)writer.WriteNumber("buyPrice",c.BuyPrice);
                    writer.WriteNumber("sellPrice",c.SellPrice);
                    if(lawAndDisorder)
                    {
                        var elsewhere=IllegalElsewhere45.Contains(c.Id)?1:0;
                        writer.WriteNumber("illegalJurisdictionQty",elsewhere);writer.WriteNumber("illegalElsewhere",elsewhere);
                    }
                    else writer.WriteNumber("illegalJurisdictionQty",illegal?1:0);
                    writer.WriteString("type",c.Producer!=0?"producer":"consumer");
                    if(illegal)writer.WriteNumber("illegal",1);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
                writer.WriteBoolean("allowDumping",market.AllowDumping);
                if(lawAndDisorder)writer.WriteBoolean("acceptsStolenWithoutBlackmarket",market.AcceptsStolenWithoutBlackmarket);
                writer.WriteNumber("simulatedAt",market.SimulatedAt);
                if(market.CommodityOverridesOnly)writer.WriteBoolean("commodityOverridesOnly",true);
                writer.WriteBoolean("smallPads",market.SmallPads);writer.WriteBoolean("mediumPads",market.MediumPads);writer.WriteBoolean("largePads",market.LargePads);
                writer.WriteBoolean("surface",market.Surface);
                if(lawAndDisorder)writer.WriteBoolean("criminalMarket",market.CriminalMarket);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteString("techBroker",system.TechBroker);writer.WriteString("materialTrader",system.MaterialTrader);
            writer.WriteBoolean("blackMarket",system.BlackMarket);
            if(lawAndDisorder){writer.WriteBoolean("underworld",system.Underworld);writer.WriteBoolean("criminalMarket",system.CriminalMarket);}
            else writer.WriteBoolean("facilitator",system.Facilitator);
            writer.WriteBoolean("voucherredemption",system.VoucherRedemption);
            writer.WriteBoolean("carrierVendor",system.CarrierVendor);writer.WriteBoolean("modulepacks",system.ModulePacks);writer.WriteNumber("cacheuntil",system.CacheUntil);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();writer.WriteEndObject();
    });

    /// <summary>
    /// Builds the marketdata input for one pack system. System flags are derived from station services (local mapping):
    /// "Black Market" → blackMarket; "Interstellar Factors Contact" → facilitator; "Redemption Office" → voucherredemption;
    /// "Fleet Carrier Vendor" → carrierVendor; "Technology Broker" → techBroker by station primary economy (High Tech "guardian",
    /// otherwise "human"); "Material Trader" → materialTrader by economy (Industrial "manufactured", High Tech/Military "encoded",
    /// otherwise "raw"). The first station in pack order wins; none → "none"/false. modulepacks has no pack source and is false.
    /// </summary>
    /// <param name="lawAndDisorder">4.5 criminal flags are independent of a station's black-market service.
    /// underworld and criminalMarket (system) = <see cref="EconomyTrade.CriminalSystem"/>; criminalMarket (market) = the same, except a fleet carrier
    /// (its own carrier jurisdiction); acceptsStolenWithoutBlackmarket = <see cref="EconomyTrade.CriminalOwner"/>, the rule the stolen open-market sale
    /// uses. CAPTURE sanity check: the 9 captured 4.5 systems are not anarchy-controlled (digest governmentId 3, 5, 10) and serve all of them false.</param>
    public static MarketDataSystem ForSystem(SystemEconomy system,Func<EconomyMarket,MarketSnapshot> evaluate,long nowUnixSeconds,bool allowDumping=true,bool lawAndDisorder=false)
    {
        var criminal=lawAndDisorder&&EconomyTrade.CriminalSystem(system);
        var markets=system.Markets.Select(market=>new MarketDataMarket(market.MarketId,system.Name,market.Name,market.Distance,"",system.Address,market.HasBlackMarket,
            market.HasService("Market")||market.Commodities.Count>0,evaluate(market).Commodities,allowDumping,nowUnixSeconds,
            market.Pads.Small>0,market.Pads.Medium>0,market.Pads.Large>0,market.IsSurface,market.IsFleetCarrier,
            lawAndDisorder&&EconomyTrade.CriminalOwner(market,system),criminal&&!market.IsFleetCarrier)).ToArray();
        string Trader(Func<EconomyMarket,string> select,string service)=>system.Markets.FirstOrDefault(m=>m.HasService(service)) is {} m?select(m):"none";
        return new(system.Address,system.Name,system.Markets.Any(market=>market.IsFleetCarrier),markets,
            Trader(m=>Economy(m.PrimaryEconomy) is "hightech"?"guardian":"human","Technology Broker"),
            Trader(MaterialTraderType,"Material Trader"),
            system.Markets.Any(m=>m.HasBlackMarket),system.Markets.Any(m=>m.HasService("Interstellar Factors Contact")),
            system.Markets.Any(m=>m.HasService("Redemption Office")),system.Markets.Any(m=>m.HasService("Fleet Carrier Vendor")),false,
            checked(nowUnixSeconds+CacheSeconds),criminal,criminal);
    }

    /// <summary>
    /// The goods a 4.5 marketdata entry flags illegalElsewhere=1. CAPTURE (full-20261209-201817/-203438/-205116, 235 markets): the flag is a property of
    /// the good, not of the market: 26 goods were ever illegal somewhere in those replies; these 17 carry it on (nearly) every market (a few single
    /// markets serve 0, unexplained), the rest (foods such as Algae, Tea, Coffee) never, even where illegal here. The pack's contraband categories do
    /// not predict it (Reactive Armour and Non-Lethal Weapons are Weapons and never flagged; Consumer Technology, Toxic Waste, Combat Stabilisers,
    /// Hafnium 178, Nerve Agents and Onionhead Gamma are flagged), so the captured set is served; a good never captured serves 0.
    /// illegalJurisdictionQty: captured &gt; 0 exactly when illegalElsewhere is 1 (values such as 37, 13 unexplained, and 0 for a good illegal here only),
    /// so the 4.5 shape serves the flag value (1/0) for it; "illegal":1 still marks a good prohibited here.
    /// </summary>
    public static readonly IReadOnlySet<uint> IllegalElsewhere45=new HashSet<uint>
    {
        128049212,128049213,128049214,128049215,128049216,   // Basic Narcotics, Tobacco, Beer, Wine, Liquor
        128049233,128049234,128049240,128049243,128049245,   // Personal Weapons, Battle Weapons, Consumer Technology, Slaves, Toxic Waste
        128049670,128667728,128668549,128672304,128672306,   // Combat Stabilisers, Imperial Slaves, Hafnium 178, Nerve Agents, Bootleg Liquor
        128672312,128983059,                                  // Landmines, Onionhead Gamma Strain
    };
    private static string Economy(string name)=>new string(name.Where(char.IsAsciiLetter).Select(char.ToLowerInvariant).ToArray());
    /// <summary>
    /// The material trader type of a market by its primary economy (local heuristic, see <see cref="ForSystem"/>): Industrial "manufactured",
    /// High Tech/Military "encoded", otherwise "raw". Shared by the galaxy-map flag and the station's materialtrader/list, so both agree.
    /// Evidence: Kepler Gateway (Kruger 60, High Tech) served the captured "encoded" trader.
    /// </summary>
    public static string MaterialTraderType(EconomyMarket market)=>Economy(market.PrimaryEconomy) switch{"industrial"=>"manufactured","hightech" or "military"=>"encoded",_=>"raw"};

    /// <summary>
    /// Starsystem-document fields for one market. imported = current demand&gt;0, exported = current stock&gt;0 (CamelCase symbol);
    /// services = <see cref="DocumentServiceKeys"/>; hasLandingPads = pack pad presence (written as 0/1).
    /// economies needs an economy name → id table; the repo has none, so without <paramref name="economyIds"/> it is empty.
    /// Pack proportions above 1 are treated as percentages (80 → 0.8).
    /// </summary>
    public static StarsystemMarketFields StarsystemFields(EconomyMarket market,MarketSnapshot snapshot,IReadOnlyDictionary<string,uint>? economyIds=null)=>new(
        snapshot.Commodities.Where(c=>c.Demand>0).Select(c=>KeyValuePair.Create(Id(c.Id),c.Symbol)).ToArray(),
        snapshot.Commodities.Where(c=>c.Stock>0).Select(c=>KeyValuePair.Create(Id(c.Id),c.Symbol)).ToArray(),
        economyIds is null?[]:market.Economies.Where(item=>economyIds.ContainsKey(item.Key))
            .Select(item=>new EconomyShare(Id(economyIds[item.Key]),item.Key,item.Value>1?item.Value/100:item.Value)).ToArray(),
        DocumentServiceKeys(market),
        (market.Pads.Small,market.Pads.Medium,market.Pads.Large));
    /// <summary>Writes "imported", "exported", "economies", "services" and "hasLandingPads" as members of the currently open object.</summary>
    public static void WriteStarsystemFields(Utf8JsonWriter writer,StarsystemMarketFields fields)
    {
        writer.WriteStartObject("imported");foreach(var (k,v) in fields.Imported)writer.WriteString(k,v);writer.WriteEndObject();
        writer.WriteStartObject("exported");foreach(var (k,v) in fields.Exported)writer.WriteString(k,v);writer.WriteEndObject();
        writer.WriteStartObject("economies");
        foreach(var e in fields.Economies){writer.WriteStartObject(e.Id);writer.WriteString("name",e.Name);writer.WriteNumber("proportion",e.Proportion);writer.WriteEndObject();}
        writer.WriteEndObject();
        writer.WriteStartObject("services");foreach(var key in fields.Services)writer.WriteString(key,"ok");writer.WriteEndObject();
        // Official hasLandingPads members are presence flags (0/1), not pad counts.
        writer.WriteStartObject("hasLandingPads");writer.WriteNumber("small",Math.Clamp(fields.Pads.Small,0,1));writer.WriteNumber("medium",Math.Clamp(fields.Pads.Medium,0,1));
        writer.WriteNumber("large",Math.Clamp(fields.Pads.Large,0,1));writer.WriteEndObject();
    }
    /// <summary>Commodity ids of inventory entries flagged stolen=true (by "commodity" symbol, case-insensitive).</summary>
    public static IReadOnlyList<uint> StolenCommodities(JsonElement inventory,EconomyReference reference)=>
        inventory.ValueKind!=JsonValueKind.Array?[]:inventory.EnumerateArray()
            .Where(item=>item.ValueKind==JsonValueKind.Object&&item.TryGetProperty("stolen",out var s)&&s.ValueKind==JsonValueKind.True)
            .Select(item=>reference.IdForSymbol(EconomyPack.Text(item,"commodity"))).OfType<uint>().Distinct().Order().ToArray();
    /// <summary>Units of each commodity in the inventory entries, clean and stolen together, without mission cargo (its rows alone carry "mission"; never traded).</summary>
    public static IReadOnlyDictionary<uint,long> HeldCommodities(JsonElement inventory,EconomyReference reference)
    {
        var held=new Dictionary<uint,long>();
        if(inventory.ValueKind!=JsonValueKind.Array)return held;
        foreach(var item in inventory.EnumerateArray())
            if(item.ValueKind==JsonValueKind.Object&&item.TryGetProperty("qty",out var qty)&&qty.ValueKind==JsonValueKind.Number&&qty.TryGetInt64(out var units)&&units>0&&!item.TryGetProperty("mission",out _)
                &&reference.IdForSymbol(EconomyPack.Text(item,"commodity")) is {} id)held[id]=held.GetValueOrDefault(id)+units;
        return held;
    }

    public static void WriteCommodity(Utf8JsonWriter writer,MarketCommodity c)
    {
        writer.WriteStartObject(Id(c.Id));
        writer.WriteNumber("id",c.Id);writer.WriteString("categoryname",c.Category);writer.WriteString("name",c.Name);
        writer.WriteNumber("stock",c.Stock);writer.WriteNumber("buyPrice",c.BuyPrice);writer.WriteNumber("sellPrice",c.SellPrice);writer.WriteNumber("fencePrice",c.FencePrice);
        writer.WriteNumber("demand",c.Demand);writer.WriteString("legality",c.Legality);writer.WriteNumber("meanPrice",c.MeanPrice);
        writer.WriteNumber("demandBracket",c.DemandBracket);writer.WriteNumber("stockBracket",c.StockBracket);
        writer.WriteNumber("consumer",c.Consumer);writer.WriteNumber("producer",c.Producer);writer.WriteNumber("rare",c.Rare);
        writer.WriteEndObject();
    }
    private static void WriteCommodities(Utf8JsonWriter writer,IEnumerable<MarketCommodity> commodities)
    {
        writer.WriteStartObject("commodities");foreach(var c in commodities.OrderBy(value=>value.Id))WriteCommodity(writer,c);writer.WriteEndObject();
    }
    private static void WriteInventory(Utf8JsonWriter writer,JsonElement inventory)
    {
        writer.WritePropertyName("inventory");
        if(inventory.ValueKind==JsonValueKind.Array)inventory.WriteTo(writer);
        else if(inventory.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null){writer.WriteStartArray();writer.WriteEndArray();}
        else throw new ArgumentException("Inventory must be a JSON array.");
    }
    private static string Id(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
    private static string Write(Action<Utf8JsonWriter> body)
    {
        var buffer=new ArrayBufferWriter<byte>();
        using(var writer=new Utf8JsonWriter(buffer,new JsonWriterOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))body(writer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
