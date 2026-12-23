using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// The economy pack's PRIVATE starsystem overlay (format edo-starsystem-overlay/1, built by build_starsystem_overlay.py from captured
/// official documents; it lives only inside the private pack): <c>overlay/manifest.json</c> {format, counts, systemsSha256, rulesSha256},
/// <c>overlay/systems.json.gz</c> {"address": record} and <c>overlay/rules.json</c> (tables for uncaptured systems). The pack manifest names
/// sha256(overlay/manifest.json) as <see cref="ManifestKey"/>; every file is verified before parsing and any mismatch or invalid content
/// throws <see cref="InvalidDataException"/> (the caller serves documents without the overlay). Records carry faction NAMES, never ids, so
/// the host's faction-id policy stays the only id source. See SYSTEM-CONTENT.md.
/// </summary>
public sealed class StarsystemOverlay
{
    public const string Format="edo-starsystem-overlay/1",DirectoryName="overlay",ManifestKey="starsystemOverlaySha256";
    private const long MaximumManifest=1<<20,MaximumSystems=64L<<20,MaximumRules=16L<<20;
    private readonly Dictionary<ulong,JsonObject> systems;

    private StarsystemOverlay(Dictionary<ulong,JsonObject> systems,JsonObject rules){this.systems=systems;Rules=rules;}

    /// <summary>Rule tables derived from all captured documents (illegalCommodities, illegalMicroresources, carrierActivity).</summary>
    public JsonObject Rules{get;}
    public int SystemCount=>systems.Count;

    /// <summary>The captured record of a system, or null (rules only).</summary>
    public JsonObject? Find(ulong address)=>systems.GetValueOrDefault(address);

    /// <summary>Env override: another overlay directory (verified against its own manifest only); "" disables the overlay.</summary>
    public const string Variable="EDO_STARSYSTEM_OVERLAY";

    /// <summary>
    /// Opens the overlay of the pack at <paramref name="packRoot"/> (null when the pack manifest names none), or the directory named by
    /// <paramref name="overrideDirectory"/> (null = no override, "" = disabled).
    /// </summary>
    public static StarsystemOverlay? TryOpen(string packRoot,string? overrideDirectory=null)
    {
        if(overrideDirectory is {Length:0})return null;
        string root;byte[] manifestBytes;
        if(overrideDirectory is not null)
        {
            root=overrideDirectory;manifestBytes=Read(Path.Combine(root,"manifest.json"),MaximumManifest);
        }
        else
        {
            string? expected;
            using(var pack=JsonDocument.Parse(Read(Path.Combine(packRoot,"manifest.json"),MaximumManifest)))
                expected=pack.RootElement.TryGetProperty(ManifestKey,out var key)&&key.ValueKind==JsonValueKind.String?key.GetString():null;
            if(expected is null)return null;
            root=Path.Combine(packRoot,DirectoryName);
            manifestBytes=Read(Path.Combine(root,"manifest.json"),MaximumManifest);
            Verify(manifestBytes,expected,"overlay/manifest.json");
        }
        using var manifest=JsonDocument.Parse(manifestBytes);
        var value=manifest.RootElement;
        if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("format",out var format)||format.GetString()!=Format)
            throw new InvalidDataException("Starsystem overlay manifest has an unsupported format.");
        var compressed=Read(Path.Combine(root,"systems.json.gz"),MaximumSystems);
        Verify(compressed,Hash(value,"systemsSha256"),"overlay/systems.json.gz");
        var rulesBytes=Read(Path.Combine(root,"rules.json"),MaximumRules);
        Verify(rulesBytes,Hash(value,"rulesSha256"),"overlay/rules.json");
        using var input=new GZipStream(new MemoryStream(compressed),CompressionMode.Decompress);
        using var buffer=new MemoryStream();
        var chunk=new byte[81920];int read;
        while((read=input.Read(chunk,0,chunk.Length))>0){buffer.Write(chunk,0,read);if(buffer.Length>MaximumSystems)throw new InvalidDataException("Starsystem overlay expands beyond its bound.");}
        if(JsonNode.Parse(buffer.ToArray()) is not JsonObject all||JsonNode.Parse(rulesBytes) is not JsonObject rules)
            throw new InvalidDataException("Starsystem overlay content is not a JSON object.");
        var map=new Dictionary<ulong,JsonObject>();
        foreach(var (key,record) in all)
        {
            if(!ulong.TryParse(key,NumberStyles.None,CultureInfo.InvariantCulture,out var address)||address==0||record is not JsonObject system)
                throw new InvalidDataException("Starsystem overlay has an invalid system entry.");
            map[address]=system;
        }
        return new(map,rules);
    }

    private static string Hash(JsonElement manifest,string name)
        =>manifest.TryGetProperty(name,out var hash)&&hash.ValueKind==JsonValueKind.String?hash.GetString()!:throw new InvalidDataException("Starsystem overlay manifest lacks "+name+".");
    private static void Verify(byte[] bytes,string expected,string name)
    {
        if(!Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(expected.ToLowerInvariant(),StringComparison.Ordinal))
            throw new InvalidDataException(name+" does not match its recorded sha256.");
    }
    private static byte[] Read(string path,long limit)
    {
        var info=new FileInfo(path);
        if(!info.Exists)throw new InvalidDataException("Starsystem overlay file is missing: "+Path.GetFileName(path));
        if(info.Length>limit)throw new InvalidDataException("Starsystem overlay file exceeds its bound: "+Path.GetFileName(path));
        return File.ReadAllBytes(path);
    }
}

/// <summary>
/// A synthetic fleet carrier placed in a system (same identity and pose as fleetcarrier/system serves). BodyAddress: the body the position is
/// relative to (0 = body 0, the system address: every synthetic carrier); Distance: light seconds from the arrival star when known (else |pos|/c);
/// Placed: when the carrier was placed, for the document's lastChanged, when it differs from the (back-dated) arrival timestamp (else Arrival).
/// Departure: the owned carrier's scheduled jump (null: none, or withheld; synthetic carriers never carry one).
/// </summary>
public sealed record SyntheticCarrierSite(ulong Id,ulong MarketId,string Callsign,int Instance,double[] Position,double[] Rotation,long Arrival,
    ulong BodyAddress=0,double? Distance=null,long? Placed=null,CarrierSiteOwner? Owner=null,CarrierSiteDeparture? Departure=null,
    CarrierSiteDeparture? Incoming=null);

/// <summary>
/// A scheduled departure of a carrier market's active instance: the destination record (system, body, instance, pose, key) with the departure
/// time (unix seconds) and its in-world state (pending, confirmed, processed). PlannedState: the state of departureTime.arrival (EVIDENCE: the
/// official departureTime keeps "confirmed" while the departure is already "processed").
/// </summary>
public sealed record CarrierSiteDeparture(ulong System,ulong BodyAddress,int Instance,double[] Position,double[] Rotation,long Timestamp,string State,
    string PlannedState,string SystemKey)
{
    /// <summary>Same served content (record equality compares the pose arrays by reference).</summary>
    public bool SameAs(CarrierSiteDeparture? other)=>other is not null&&System==other.System&&BodyAddress==other.BodyAddress&&Instance==other.Instance
        &&Position.SequenceEqual(other.Position)&&Rotation.SequenceEqual(other.Rotation)&&Timestamp==other.Timestamp&&State==other.State
        &&PlannedState==other.PlannedState&&SystemKey==other.SystemKey;
}

/// <summary>
/// The owned carrier's owner-managed entry members (null for synthetic carriers): the services map in captured order with values derived from its
/// roster, and its theme (activity_type).
/// </summary>
/// Station: the entry's station model (EVIDENCE: CarrierDockB_Squadron on 146 of 146 captured starsystem entries of squadron carriers, CarrierDockB
/// on every personal one).
public sealed record CarrierSiteOwner(IReadOnlyList<(string Key,string Value)> Services,string Theme,string Station="CarrierDockB");

/// <summary>Inputs of <see cref="StarsystemContent.Apply"/>: the overlay (null = code rules only) and the system's synthetic carriers.</summary>
public sealed record StarsystemContentSource(StarsystemOverlay? Overlay,IReadOnlyList<SyntheticCarrierSite>? Carriers)
{
    /// <summary>
    /// Carriers owned by the commander the document is built for (fleetcarrier/vendor/buy). They are added like synthetic carriers but never
    /// replace the pack's carrier markets on their own: without a synthetic set (<see cref="Carriers"/> null) the pack carriers stay.
    /// </summary>
    public IReadOnlyList<SyntheticCarrierSite> Owned{get;init;}=[];
    /// <summary>The commander's colonisation construction hubs in this system (docs/COLONISATION-PLAYABLE-SPEC.md 4.2), added as Brewer Corporation
    /// markets in the captured depot shape. A hub whose market id the system already lists is skipped.</summary>
    public IReadOnlyList<ColonyDepotSite> Colonies{get;init;}=[];
    /// <summary>The commander's established colony ports of this system (slice 2): the primary port's document members and isColonised.</summary>
    public IReadOnlyList<ColonyPortSite> Ports{get;init;}=[];
    /// <summary>F2 (GROUND-CONFLICT-ZONES.md "Settlement height"): the base origin a client reported for a served bodysiteId of this system
    /// (system address, bodysiteId) -> (client body index, position in the body frame), or null. Null: none learned.</summary>
    public Func<ulong,ulong,(uint Body,double X,double Y,double Z)?>? LearnedAnchors{get;init;}
    /// <summary>Synthetic and owned carriers by market id (first wins on a duplicate id).</summary>
    public IReadOnlyDictionary<ulong,SyntheticCarrierSite> AllCarriers()
    {
        var all=new Dictionary<ulong,SyntheticCarrierSite>();
        foreach(var carrier in (Carriers??[]).Concat(Owned))all.TryAdd(carrier.MarketId,carrier);
        return all;
    }
    /// <summary>Spansh carrier type written for synthetic carrier markets (keeps every carrier code path on one type).</summary>
    public const string CarrierType="Drake-Class Carrier";
    /// <summary>Spansh service names of a synthetic carrier market (mapped to official keys by <see cref="EconomyMappers.DocumentServices"/>).</summary>
    public static readonly string[] CarrierServices=["Dock","Autodock","Market","Contacts","Crew Lounge","Restock","Refuel","Repair","Workshop","Flight Controller",
        "Station Operations","Station Menu","Fleet Carrier Management","Fleet Carrier Fuel","Social Space"];

    /// <summary>
    /// The system with its Spansh fleet-carrier markets (real player carriers) replaced by the synthetic carriers of this system, owned by the
    /// FleetCarrier faction, plus the commander's owned carriers. Without a synthetic carrier set (null) the pack carriers stay; without owned
    /// carriers as well the system is returned unchanged.
    /// </summary>
    public SystemEconomy WithCarriers(SystemEconomy system)
    {
        if(Carriers is null&&Owned.Count==0&&Colonies.Count==0)return system;
        // Strongholds belong to a Power and must survive replacement of transient player carriers.
        var kept=Carriers is null?system.Markets.ToList():system.Markets.Where(market=>!market.IsFleetCarrier||market.Type=="Stronghold Carrier").ToList();
        var used=kept.Select(market=>market.MarketId).ToHashSet();
        foreach(var carrier in (Carriers??[]).Concat(Owned))
        {
            if(!used.Add(carrier.MarketId))continue;
            var distance=carrier.Distance??(carrier.Position.Length==3?Math.Sqrt(carrier.Position.Sum(v=>v*v))/299_792_458.0:0);
            kept.Add(new EconomyMarket(carrier.MarketId,carrier.Callsign,CarrierType,double.IsFinite(distance)?distance:0,CarrierServices,
                new Dictionary<string,double>{["Private Enterprise"]=100},"FleetCarrier","",[],[])
                {PrimaryEconomy="Private Enterprise",Government="Private Ownership",Pads=(8,4,4)});
        }
        foreach(var depot in Colonies)if(used.Add(depot.MarketId))kept.Add(ColonyDepots.Market(depot));
        return system with{Markets=kept};
    }
}

/// <summary>
/// Post-generation content of a built starsystem document (SYSTEM-CONTENT.md, gaps 2, 3, 5, 7, 8, 11, 12, 15):
/// code rules for every system (derived from 50 captured official documents; no game values beyond member shapes),
/// rule tables from the private overlay for uncaptured systems, then the captured system's verbatim official members.
/// Faction references are always resolved by name through the built document's own minorFactions, so ids stay the host policy's.
/// </summary>
public static class StarsystemContent
{
    private static readonly string[] SiteMembers=["station","gameplay","interiorGameplay","decoration","cruiseDecoration","extraDecoration","dbname","dust",
        "difficulty","tags","safeDropDistance","fssSignalType","bodysiteprototype","scenarioCSMName","scenarioCSMState","overrides","scriptName",
        "scriptStartDistance","audioLayer","audioMessage","flatteningTextureOverride","movePlayerOnLogin"];
    private static readonly string[] PlainMembers=["name","outpostType","activity_type","livery_modules","licensing","bodyName","universalCartographicsTithe"];
    private static readonly string[] SystemMembers=["security","population","techlevel","developmentlevel","standardofliving","wealth","isColonised"];
    private static readonly HashSet<string> SurfaceKinds=["dockablePlanetStation","onFootSettlement","gameplayPOI"];

    /// <summary>Applies rules and overlay to <paramref name="json"/>; <paramref name="placed"/> receives the site ids of added surface markets.
    /// <paramref name="sameBody"/> (<see cref="SystemBodySites.SameBody"/>; null = 1:1): the client index of the body an official body index
    /// names, for a verbatim added market's captured poses; a market whose body has none is withheld (its site id goes to <paramref name="withheld"/>),
    /// because its poses name an official body index the client tree may not have (GALAXY-STORE.md "Confirmed bodies").
    /// <paramref name="strictUnowned"/> (<see cref="SystemBodySites.UnkeyedRule"/>): the overlay's unowned entries follow <paramref name="sameBody"/> as
    /// surface poses too (an entry whose body has no counterpart is left out); otherwise they are copied as captured.</summary>
    public static string Apply(string json,ulong address,string systemName,StarsystemContentSource source,List<ulong> placed,
        Func<uint,bool,uint?>? sameBody=null,List<ulong>? withheld=null,bool strictUnowned=false)
        =>Apply(json,address,systemName,source,placed,0,out _,sameBody,withheld,strictUnowned);

    /// <summary>As above; when an official (F1) or learned (F2) arrival replaced a built one, lastChanged moves forward (last + 1 + 2 h + hash of the
    /// sites and positions mod 1 h, else last + 1, never beyond <paramref name="nowUnixSeconds"/>; 0: never moved), so a client holding the copy with
    /// the sphere-height arrival refetches it; <paramref name="lastChanged"/> is the moved stamp, else null.</summary>
    public static string Apply(string json,ulong address,string systemName,StarsystemContentSource source,List<ulong> placed,long nowUnixSeconds,out long? lastChanged,
        Func<uint,bool,uint?>? sameBody=null,List<ulong>? withheld=null,bool strictUnowned=false)
    {
        lastChanged=null;
        var arrivalPrint=0UL;var arrivals=0;
        if(JsonNode.Parse(json) is not JsonObject root||root["starsystem"] is not JsonObject outer||outer["starsystem"] is not JsonObject inner)return json;
        var record=source.Overlay?.Find(address);var rules=source.Overlay?.Rules;
        var factionIds=new Dictionary<string,ulong>(StringComparer.Ordinal);
        if(inner["minorFactions"] is JsonObject factions)
            foreach(var (_,node) in factions)
                if(node is JsonObject f&&f["name"]?.GetValue<string>() is {} name&&Id(f["id"]) is {} id)factionIds.TryAdd(name,id);
        var carriers=source.AllCarriers();
        var colonies=source.Colonies.GroupBy(depot=>depot.MarketId).ToDictionary(group=>group.Key,group=>group.First());
        var ports=source.Ports.GroupBy(port=>port.MarketId).ToDictionary(group=>group.Key,group=>group.First());

        ApplySystem(inner,record);
        if(ports.Count>0)inner["isColonised"]=true;
        ApplyFactions(inner,record);
        var controllerMarket=Id(inner["systemcontroller_market_id"]);
        if(outer["polities"] is JsonObject polities)
        {
            foreach(var (_,node) in polities)
            {
                if(node is not JsonObject polity)continue;
                var owner=Id(polity["controllingMinorFaction"]);
                var ownerName=factionIds.FirstOrDefault(pair=>pair.Value==owner).Key;
                ApplyLegality(polity,ownerName,record,rules);
                if(polity["markets"] is not JsonObject markets)continue;
                foreach(var (key,marketNode) in markets.ToArray())
                {
                    if(marketNode is not JsonObject market||Id(market["id"]) is not {} marketId)continue;
                    if(carriers.TryGetValue(marketId,out var carrier)){markets[key]=CarrierMarket(market,carrier,address,systemName,rules);continue;}
                    // A colonisation hub (a Brewer Corporation market the content added): the captured depot shape, never the overlay's rules.
                    // A finished secondary facility: its captured shape too, in the polity of the colony's faction that owns it.
                    if(colonies.TryGetValue(marketId,out var depot)&&(ownerName==ColonyDepots.Owner||depot.Facility is not null&&ownerName==depot.Owner))
                    {markets[key]=ColonyDepots.Entry(market,depot,address,systemName);continue;}
                    ApplyMarketRules(market);
                    if(ports.TryGetValue(marketId,out var port))ColonyDepots.ApplyPort(market,port);
                    var officialArrival=false;
                    if(record?["markets"]?[marketId.ToString(CultureInfo.InvariantCulture)] is JsonObject official)
                    {
                        markets[key]=market=ApplyOfficialMarket(market,official);
                        officialArrival=ApplyOfficialArrival(market,official,address,sameBody);
                    }
                    if(officialArrival||ApplyLearnedAnchor(market,address,source.LearnedAnchors))
                    {
                        arrivals++;
                        var pos=Arrival(market);
                        arrivalPrint=BodySiteFields.Mix(arrivalPrint^marketId^(ulong)(long)Math.Round(Number(pos?["posX"])??0)^((ulong)(long)Math.Round(Number(pos?["posY"])??0)<<1)
                            ^((ulong)(long)Math.Round(Number(pos?["posZ"])??0)<<2));
                    }
                }
                if(record?["addedMarkets"] is JsonArray added&&ownerName is not null)
                    foreach(var entry in added)
                        if(entry?["owner"]?.GetValue<string>()==ownerName&&entry["market"] is JsonObject official&&Id(official["id"]) is {} id
                            &&!AnyMarket(polities,id))
                        {
                            var market=(JsonObject)official.DeepClone();
                            var pose=official.ContainsKey("bodysiteId");   // a body site: a surface pose on the official sphere
                            if(sameBody is not null&&!ToClientFrame(market,address,body=>sameBody(body,pose)))
                            {if(official.ContainsKey("bodysiteId"))withheld?.Add((ulong)BodySiteFields.SyntheticSiteId(id));continue;}
                            markets[id.ToString(CultureInfo.InvariantCulture)]=AddedMarket(market,id,placed);
                        }
            }
            ApplyStakes(inner,polities,record,factionIds,controllerMarket);
        }
        if(arrivals>0&&nowUnixSeconds>0&&Id(inner["lastChanged"]) is {} last)
        {
            var bumped=(long)last+1+7200+(long)(arrivalPrint%3600);
            if(bumped>nowUnixSeconds)bumped=(long)last+1;
            if(bumped<=nowUnixSeconds){inner["lastChanged"]=bumped;lastChanged=bumped;}
        }
        if(record?["unowned"] is JsonArray unowned)outer["unownedSettlements"]=Unowned(unowned,factionIds,strictUnowned&&sameBody is not null
            ?entry=>ToClientFrame(entry,address,body=>sameBody(body,true)):null);
        // The colonisation beacon object of a megaship hub (MEGASHIP-SPEC 2.2), after the overlay pass that replaces unownedSettlements (later passes append).
        foreach(var depot in colonies.Values)
            if(depot.Beacon is {} beacon)
            {
                if(outer["unownedSettlements"] is not JsonObject sites)outer["unownedSettlements"]=sites=new JsonObject();
                var key=sites.Count;
                while(sites.ContainsKey(key.ToString(CultureInfo.InvariantCulture)))key++;
                sites[key.ToString(CultureInfo.InvariantCulture)]=ColonyDepots.BeaconEntry(depot,beacon,address);
            }
        return root.ToJsonString(Options);
    }

    private static readonly JsonSerializerOptions Options=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};

    private static ulong? Id(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<ulong>(out var id)?id
        :node is JsonValue other&&other.GetValueKind()==JsonValueKind.Number&&ulong.TryParse(other.ToJsonString(),NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:null;
    private static JsonNode? Clone(JsonNode? node)=>node?.DeepClone();
    private static string? Text(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var text)?text:null;

    /// <summary>Official members only when present in the captured document; powerplay_v2 is omitted officially when the system has no power.</summary>
    private static void ApplySystem(JsonObject inner,JsonObject? record)
    {
        if(inner.TryGetPropertyValue("powerplay_v2",out var v2)&&v2 is null)inner.Remove("powerplay_v2");
        if(record?["system"] is not JsonObject system)return;
        foreach(var name in SystemMembers)if(system.TryGetPropertyValue(name,out var value))inner[name]=Clone(value);
        if(record["powerplayV2"] is JsonValue hasV2&&hasV2.TryGetValue<bool>(out var keep)&&!keep)inner.Remove("powerplay_v2");
        if(system.TryGetPropertyValue("powerplay",out var powerplay))inner["powerplay"]=Clone(powerplay);
    }

    /// <summary>
    /// Official minor-faction members the builder lacks, in official order: influence_direction/trend, influenceHistory (8 entries; the
    /// newest equals the current influence; hidden factions have 7 nulls), ep/sp with direction/trend, group_id, happiness. Values default
    /// to the most common official shape (0, null/"" directions, Band2) and come from the captured record by faction name when present.
    /// </summary>
    private static void ApplyFactions(JsonObject inner,JsonObject? record)
    {
        if(inner["minorFactions"] is not JsonObject factions)return;
        foreach(var (key,node) in factions.ToArray())
        {
            if(node is not JsonObject f)continue;
            var hidden=f["hidden"] is JsonValue h&&h.TryGetValue<bool>(out var isHidden)&&isHidden;
            var influence=f["influence"]?.DeepClone()??JsonValue.Create(0);
            var official=Text(f["name"]) is {} name?record?["factions"]?[name] as JsonObject:null;
            JsonNode? Pick(string member,JsonNode? fallback)=>official is not null&&official.TryGetPropertyValue(member,out var value)?Clone(value):fallback;
            var trend=hidden?null:JsonValue.Create("");
            var history=new JsonObject();
            for(var i=0;i<8;i++)history[i.ToString(CultureInfo.InvariantCulture)]=hidden&&i<7?null:influence.DeepClone();
            var rebuilt=new JsonObject();
            foreach(var (member,value) in f.ToArray())
            {
                f.Remove(member);
                if(member=="influence_trend")continue;
                if(member=="isFindable")
                {
                    rebuilt["happiness"]=Pick("happiness","$Faction_HappinessBand2;");
                    rebuilt["happinessDescription"]=Pick("happinessDescription","$Faction_HappinessBand2_Description;");
                }
                rebuilt[member]=value;
                if(member=="influence")
                {
                    rebuilt["influence_direction"]=Pick("influence_direction",trend?.DeepClone());rebuilt["influence_trend"]=Pick("influence_trend",trend?.DeepClone());
                    rebuilt["influenceHistory"]=history;
                    rebuilt["ep"]=Pick("ep",0);rebuilt["ep_direction"]=Pick("ep_direction",trend?.DeepClone());rebuilt["ep_trend"]=Pick("ep_trend",trend?.DeepClone());
                    rebuilt["sp"]=Pick("sp",0);rebuilt["sp_direction"]=Pick("sp_direction",trend?.DeepClone());rebuilt["sp_trend"]=Pick("sp_trend",trend?.DeepClone());
                }
                if(member=="government_name")rebuilt["group_id"]=Pick("group_id",null);
            }
            factions[key]=rebuilt;
        }
    }

    /// <summary>illegalCommodities / illegalMicroresources: the captured polity of the same owner, else the rule table of the polity's
    /// allegiance/government (official lists are one per allegiance/government), else the builder's pack-derived list.</summary>
    private static void ApplyLegality(JsonObject polity,string? owner,JsonObject? record,JsonObject? rules)
    {
        JsonObject? official=null;
        if(owner is not null&&record?["polities"] is JsonArray list)
            official=list.OfType<JsonObject>().FirstOrDefault(p=>Text(p["owner"])==owner&&Text(p["government"])==Text(polity["government"]));
        var key=Text(polity["faction"])+"/"+Text(polity["government"]);
        foreach(var member in new[]{"illegalCommodities","illegalMicroresources"})
        {
            var value=official?[member] as JsonObject??rules?[member]?[key] as JsonObject;
            if(value is null)continue;
            // One captured Empire owner bans Imperial Slaves, but four of five Empire markets with a list do not (pack, 2026-12-23): its side's rule
            // does not carry that ban over to other owners unless their own lists have it. The market applies the same law (ContrabandLaws).
            if(official?[member] is null&&member=="illegalCommodities"&&key.StartsWith("empire/",StringComparison.Ordinal)
                &&!(polity[member] is JsonObject own&&own.Any(item=>Text(item.Value)=="ImperialSlaves")))
                value=new JsonObject(value.Where(item=>Text(item.Value)!="ImperialSlaves").Select((item,index)=>
                    KeyValuePair.Create<string,JsonNode?>(index.ToString(CultureInfo.InvariantCulture),item.Value?.DeepClone())));
            polity[member]=value.DeepClone();
        }
    }

    /// <summary>
    /// Code rules for every non-carrier market (official shapes over 50 captured documents):
    /// livery_modules {"stationlivery":null}; activity_type Trader when docking, Smuggler with an open black market, Mercenary for an
    /// undockable settlement, {} for installations; SearchAndRescue after Trader on a docking market with a Rescue economy (EVIDENCE 1 of 1: the
    /// captured rescue megaship serves {"0":"Trader","1":"SearchAndRescue"}; 0 of 3 High Tech megaships with the searchrescue service carry it, so
    /// the economy decides, not the service; INFERRED for uncaptured rescue megaships); licensing by kind (settlements 1/1, planetary ports 1/0, installations null, else 0/0);
    /// registeringcolonisation "ok" on starports, outposts and planetary ports, "faction" on megaships and construction depots;
    /// refinery only on planetary ports and colonisationcontribution only on settlements and construction depots (never elsewhere officially).
    /// </summary>
    private static void ApplyMarketRules(JsonObject market)
    {
        var poi=Text(market["poiType"])??"";
        var services=market["services"] as JsonObject;
        if(services is not null)
        {
            if(poi!="dockablePlanetStation")services.Remove("refinery");
            // EVIDENCE (capture full-20261113-212536): the colonisation megaship (poiType colonisationmegaship) is the contribution market and registers
            // colonisation "faction". Our own hub entry bypasses these rules (ColonyDepots.Entry); a pack market of that type keeps its contact too.
            if(poi is not("onFootSettlement" or "spaceConstructionDepot" or "planetaryConstructionDepot" or "colonisationmegaship"))services.Remove("colonisationcontribution");
            var registering=poi switch{"starport" or "outpost" or "dockablePlanetStation"=>"ok",
                "megaship" or "colonisationmegaship" or "spaceConstructionDepot" or "planetaryConstructionDepot"=>"faction",_=>null};
            if(registering is not null&&services.Count>0)services["registeringcolonisation"]=registering;
        }
        var dock=Text(services?["dock"])=="ok";
        var activity=new JsonObject();
        void Add(string value)=>activity[activity.Count.ToString(CultureInfo.InvariantCulture)]=value;
        if(poi=="onFootSettlement"&&!dock)Add("Mercenary");
        else if(poi!="gameplayPOI"&&dock)Add("Trader");
        if(poi!="gameplayPOI"&&dock&&HasEconomy(market,"Rescue"))Add("SearchAndRescue");
        if(Text(services?["blackmarket"])=="ok")Add("Smuggler");
        InsertAfter(market,"services","livery_modules",new JsonObject{["stationlivery"]=null});
        InsertAfter(market,"missions","activity_type",activity);
        if(!market.ContainsKey("licensing"))
        {
            JsonNode? licensing=poi switch
            {
                "gameplayPOI"=>null,"onFootSettlement"=>License(1,1),"dockablePlanetStation"=>License(1,0),_=>License(0,0),
            };
            market["licensing"]=licensing;
        }
        if(poi=="gameplayPOI"&&services is not null&&services.Count==0){services["flightController"]="unavailable";services["stationOperations"]="unavailable";}
    }
    /// <summary>Whether the built market's economies member names <paramref name="name"/> (official form {"id": {"name", "proportion"}}).</summary>
    private static bool HasEconomy(JsonObject market,string name)=>market["economies"] is JsonObject economies
        &&economies.Any(item=>item.Value is JsonObject economy&&Text(economy["name"])==name);
    private static JsonObject License(int horizons,int odyssey)=>new(){["horizons"]=horizons,["odyssey"]=odyssey};

    /// <summary>A learned base more than this far (metres, along the surface) from the served point is stale (the served placement moved) and not used.</summary>
    public const double LearnedAnchorReach=2_000;

    /// <summary>
    /// F1 (owner decision 2026-11-28; GROUND-CONFLICT-ZONES.md "Settlement height"): the captured official arrival position and orientation of a
    /// placed pack surface market (overlay member <c>arrival</c>: the official bodyAddr, posX/Y/Z, rotX/Y/Z) replace the built ones; the bodysiteId
    /// stays the host's synthetic id. EVIDENCE: the dropship and the Apex taxi fly to the booking ua, which is the served arrival; the built arrival
    /// lies on the body sphere (terrain height ignored: the tested settlement 1,874.7 m below the official one), the official one stands on the ground
    /// where the client puts the base (its own RPC136 pose 1.5 m from it). Only when the built arrival names the same body (official index
    /// mapped by <paramref name="sameBody"/> to the client's): otherwise the built placement stays. Returns whether the official arrival was applied.
    /// </summary>
    internal static bool ApplyOfficialArrival(JsonObject market,JsonObject official,ulong address,Func<uint,bool,uint?>? sameBody)
    {
        if(!market.ContainsKey("bodysiteId")||official["arrival"] is not JsonObject captured||Arrival(market) is not {} built)return false;
        if(Id(captured["bodyAddr"]) is not {} officialAddress||(officialAddress&SurfaceSystemMask)!=address||(officialAddress>>55) is not (>0 and var officialBody))return false;
        var client=sameBody is null?(uint)officialBody:sameBody((uint)officialBody,true);
        if(client is null||Id(built["bodyAddr"]) is not {} builtAddress||builtAddress>>55!=client)return false;
        var values=new double[6];
        for(var i=0;i<6;i++){if(Number(captured[ArrivalMembers[i]]) is not {} value)return false;values[i]=value;}
        for(var i=0;i<6;i++)built[ArrivalMembers[i]]=values[i];
        return true;
    }
    private static readonly string[] ArrivalMembers=["posX","posY","posZ","rotX","rotY","rotZ"];

    /// <summary>
    /// F2: the base origin a client reported for this placed market's bodysiteId (<see cref="StarsystemContentSource.LearnedAnchors"/>) replaces the
    /// built arrival position (orientation kept: the same surface normal within <see cref="LearnedAnchorReach"/>), when it names the built body and lies
    /// within <see cref="LearnedAnchorReach"/> of the built point along the surface. An official arrival (<see cref="ApplyOfficialArrival"/>) wins.
    /// </summary>
    internal static bool ApplyLearnedAnchor(JsonObject market,ulong address,Func<ulong,ulong,(uint Body,double X,double Y,double Z)?>? learned)
    {
        if(learned is null||Id(market["bodysiteId"]) is not {} site||Arrival(market) is not {} built)return false;
        if(learned(address,site) is not {} anchor||Id(built["bodyAddr"]) is not {} builtAddress||builtAddress>>55!=anchor.Body)return false;
        if(Number(built["posX"]) is not {} x||Number(built["posY"]) is not {} y||Number(built["posZ"]) is not {} z)return false;
        double r=Math.Sqrt(x*x+y*y+z*z),a=Math.Sqrt(anchor.X*anchor.X+anchor.Y*anchor.Y+anchor.Z*anchor.Z);
        if(r<=0||a<=0)return false;
        var cos=Math.Clamp((x*anchor.X+y*anchor.Y+z*anchor.Z)/(r*a),-1,1);
        if(Math.Acos(cos)*r>LearnedAnchorReach)return false;
        built["posX"]=anchor.X;built["posY"]=anchor.Y;built["posZ"]=anchor.Z;
        return true;
    }

    private static JsonObject? Arrival(JsonObject market)=>market["instances"] is JsonObject instances&&instances["0"] is JsonObject first&&first["arrival"] is JsonObject arrival?arrival:null;
    private static double? Number(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.Number&&value.TryGetValue<double>(out var number)&&double.IsFinite(number)?number:null;
    private const ulong SurfaceSystemMask=0x007F_FFFF_FFFF_FFFFUL;

    /// <summary>Verbatim official members of a captured market. Body-site members only when the built market is placed (has bodysiteId).</summary>
    private static JsonObject ApplyOfficialMarket(JsonObject market,JsonObject official)
    {
        var placed=market.ContainsKey("bodysiteId");
        foreach(var member in PlainMembers)
            if(official.TryGetPropertyValue(member,out var value))
            {
                if(member=="activity_type")InsertAfter(market,"missions",member,Clone(value));
                else if(member=="livery_modules")InsertAfter(market,"services",member,Clone(value));
                else market[member]=Clone(value);
            }
        if(placed)foreach(var member in SiteMembers)if(official.TryGetPropertyValue(member,out var value)&&market.ContainsKey(member))market[member]=Clone(value);
        // REC (SettlementStates): a plain settlement's scenarioCSMState follows the bgs_state this document serves, not the captured day's state (the war
        // pass rewrites the conflict zones afterwards).
        if(placed&&Text(market["poiType"])=="onFootSettlement"&&Text(market["scenarioCSMName"]) is null or "")
            market["scenarioCSMState"]=SettlementStates.CsmState(Text(market["bgs_state"]));
        if(market["services"] is JsonObject services)
        {
            var set=official["servicesSet"] as JsonObject;
            if(set is null||!set.ContainsKey("registeringcolonisation"))services.Remove("registeringcolonisation");
            if(set is not null)foreach(var (name,value) in set)services[name]=Clone(value);
            if(official["servicesAbsent"] is JsonArray absent)foreach(var name in absent.Select(Text).OfType<string>())services.Remove(name);
        }
        return market;
    }

    /// <summary>
    /// Moves every body address of a captured (official-frame) object of this system — "bodyAddr" members at any depth, e.g. instances[].arrival — to
    /// the client index of the same body (<paramref name="sameBody"/>). Returns false, changing nothing, when one of them has no client counterpart:
    /// the object is then withheld (a captured pose is valid only on that very body). A body address naming the system itself (index 0 with the
    /// system address: the main star) is kept.
    /// </summary>
    internal static bool ToClientFrame(JsonObject node,ulong address,Func<uint,uint?> sameBody)
    {
        var found=new List<(JsonObject Owner,uint Client)>();
        bool Walk(JsonNode? current)
        {
            switch(current)
            {
                case JsonObject obj:
                    foreach(var (name,value) in obj)
                    {
                        if(name=="bodyAddr"&&Id(value) is {} addr&&(addr&0x007F_FFFF_FFFF_FFFFUL)==address&&addr>>55 is var body and >0)
                        {
                            if(sameBody((uint)body) is not {} client)return false;
                            if(client!=body)found.Add((obj,client));
                        }
                        else if(!Walk(value))return false;
                    }
                    return true;
                case JsonArray array:return array.All(Walk);
                default:return true;
            }
        }
        if(!Walk(node))return false;
        foreach(var (owner,client) in found)owner["bodyAddr"]=((ulong)client<<55)|address;
        return true;
    }

    /// <summary>An official market absent from the pack (an installation without docking): verbatim, with the host's synthetic site id.</summary>
    internal static JsonObject AddedMarket(JsonObject official,ulong id,List<ulong> placed)
    {
        var market=(JsonObject)official.DeepClone();
        if(market.ContainsKey("bodysiteId"))
        {
            var site=(ulong)BodySiteFields.SyntheticSiteId(id);
            market["bodysiteId"]=site;placed.Add(site);
            if(market["instances"] is JsonObject instances)
                foreach(var (_,instance) in instances)if(instance is JsonObject value&&value.ContainsKey("body_site_id"))value["body_site_id"]=site;
        }
        return market;
    }

    private static bool AnyMarket(JsonObject polities,ulong id)
        =>polities.Any(p=>p.Value?["markets"] is JsonObject markets&&markets.ContainsKey(id.ToString(CultureInfo.InvariantCulture)));

    /// <summary>A synthetic carrier as the official document carries a fleet carrier (FleetCarrierBodySite, CarrierDockB, pose of fleetcarrier/system).</summary>
    private static JsonObject CarrierMarket(JsonObject built,SyntheticCarrierSite carrier,ulong address,string systemName,JsonObject? rules)
    {
        // Key order as all 194 captured official carrier entries (imported/exported before services; hasLandingPads; colonisationLinks before bodyName).
        var market=new JsonObject();
        foreach(var member in new[]{"id","name","outpostType","poiType","colonisationTemplate"})market[member]=Clone(built[member]);
        foreach(var member in new[]{"imported","exported"})if(built.TryGetPropertyValue(member,out var value))market[member]=Clone(value);
        if(carrier.Owner is {} owner)market["services"]=new JsonObject(owner.Services.Select(service=>KeyValuePair.Create(service.Key,(JsonNode?)service.Value)));
        else
        {
            market["services"]=Clone(built["services"]);
            if(market["services"] is JsonObject services){services.Remove("refinery");services["registeringcolonisation"]="faction";}
        }
        market["livery_modules"]=new JsonObject{["stationlivery"]=null};
        foreach(var member in new[]{"economies","market_state","bgs_state","next_bgs_state","links"})
            if(built.TryGetPropertyValue(member,out var value))market[member]=Clone(value);
        market["missions"]=new JsonObject{["target"]=false};
        // The owned carrier: activity_type follows its theme (captured: {"0": theme} for 75 of 75 themed carriers; {} for 37 of 49 with theme None).
        market["activity_type"]=carrier.Owner is {} themed?themed.Theme=="None"?new JsonObject():new JsonObject{["0"]=themed.Theme}:CarrierActivity(carrier.Id,rules);
        market["customizationStates"]=new JsonObject();
        market["bodysiteId"]=carrier.Id;market["bodyrot"]=0;market["bodyrotInSpace"]=0;market["hidden"]=0;market["station"]=carrier.Owner?.Station??"CarrierDockB";
        foreach(var member in new[]{"gameplay","interiorGameplay","decoration","cruiseDecoration","extraDecoration"})market[member]="";
        market["levels"]=new JsonObject();market["bodysiteprototype"]="FleetCarrierBodySite";market["fssSignalType"]="Body_Human_Generic";
        foreach(var member in new[]{"overrides","scenarioCSMName","scenarioCSMState","dbname","dust","difficulty","audioLayer","audioMessage"})market[member]="";
        market["audioStart"]=null;market["audioInterval"]=null;market["audioRepeatCount"]=null;market["flatteningTextureOverride"]="";
        market["flatteningTextureWidth"]=null;market["flatteningTextureHeight"]=null;market["encounters"]=new JsonObject();market["movePlayerOnLogin"]=0;
        market["safeDropDistance"]=10000;market["distFromSystem"]=Clone(built["distFromSystem"]);
        market["scriptName"]="";market["scriptStartDistance"]=8000;market["scriptParameters"]=new JsonObject();market["tags"]=new JsonObject();
        market["generated"]=true;market["activeInstance"]=carrier.Instance;
        var arrival=new JsonObject{["instance_id"]=carrier.Instance,["starsystem_id"]=address,["systemAddress"]=address,["bodyAddr"]=carrier.BodyAddress!=0?carrier.BodyAddress:address,
            ["posX"]=carrier.Position[0],["posY"]=carrier.Position[1],["posZ"]=carrier.Position[2],
            ["rotX"]=carrier.Rotation[0],["rotY"]=carrier.Rotation[1],["rotZ"]=carrier.Rotation[2],
            ["timestamp"]=carrier.Arrival,["state"]="success",["suppressInActiveIsland"]=false,["alwaysVisible"]=false};
        var instance=new JsonObject{["systemAddress"]=address,["body_site_id"]=carrier.Id,["instance_id"]=carrier.Instance,["arrival"]=arrival};
        market["instances"]=new JsonObject{[carrier.Instance.ToString(CultureInfo.InvariantCulture)]=instance};
        // EVIDENCE (official capture 20261101-000606, the destination of two jumping carriers): before the jump executes, the destination document
        // lists the carrier with only its NEW instance {systemAddress, body_site_id, instance_id, arrival} (arrival = the destination record, timestamp
        // = the departure time, state confirmed / processed / success), activeInstance still the OLD instance id, and departureTime = the planned
        // location (state confirmed). After the jump it is the parked shape (active = new instance, departureTime null).
        if(carrier.Incoming is {} coming)
        {
            market["instances"]=new JsonObject{[coming.Instance.ToString(CultureInfo.InvariantCulture)]=new JsonObject{["systemAddress"]=address,
                ["body_site_id"]=carrier.Id,["instance_id"]=coming.Instance,["arrival"]=DepartureRecord(coming,coming.State)}};
            market["departureTime"]=new JsonObject{["systemAddress"]=coming.System,["body_site_id"]=carrier.Id,["instance_id"]=coming.Instance,
                ["arrival"]=DepartureRecord(coming,coming.PlannedState)};
        }
        // EVIDENCE (client 334925, instance reader 3466FC0 <- body-site parser 346EF60 <- markets 3469AE0; carrier-jump-arming-334925.md 2.1): the
        // in-world record's departure timestamp (+0xA8) and state (+0x154) come from instances.<id>.departure, read only when it is an object; the
        // 5 s tick polls bodysite/state only for a record with a departure. EVIDENCE (official starsystem census): a departing carrier's active
        // instance carries departure with the arrival's 15 keys (destination system, body, instance and pose; integer unix-seconds timestamp; the
        // time-staged state), and departureTime is the planned location {systemAddress, body_site_id, instance_id, arrival} whose arrival equals
        // that departure except its state, which stays "confirmed" once the departure is "processed". A parked carrier has neither.
        if(carrier.Incoming is not null){/* departureTime written above */}
        else if(carrier.Departure is {} next)
        {
            instance["departure"]=DepartureRecord(next,next.State);
            market["departureTime"]=new JsonObject{["systemAddress"]=next.System,["body_site_id"]=carrier.Id,["instance_id"]=next.Instance,
                ["arrival"]=DepartureRecord(next,next.PlannedState)};
        }
        else market["departureTime"]=null;
        market["universalCartographicsTithe"]=0.25;
        market["hasLandingPads"]=new JsonObject{["small"]=1,["medium"]=1,["large"]=1};
        market["licensing"]=License(0,0);
        if(built.TryGetPropertyValue("colonisationLinks",out var links))market["colonisationLinks"]=Clone(links);
        market["bodyName"]=systemName;
        return market;
    }

    /// <summary>A departure record in the captured key order (the same 15 keys as fleetcarrier/system's departure); also the colonisation megaship's.</summary>
    internal static JsonObject DepartureRecord(CarrierSiteDeparture next,string state)=>new()
    {
        ["instance_id"]=next.Instance,["starsystem_id"]=next.System,["systemAddress"]=next.System,["bodyAddr"]=next.BodyAddress,
        ["posX"]=next.Position[0],["posY"]=next.Position[1],["posZ"]=next.Position[2],["rotX"]=next.Rotation[0],["rotY"]=next.Rotation[1],["rotZ"]=next.Rotation[2],
        ["timestamp"]=next.Timestamp,["state"]=state,["systemKey"]=next.SystemKey,["suppressInActiveIsland"]=false,["alwaysVisible"]=false
    };

    /// <summary>Carrier activity_type: the captured official distribution (rules carrierActivity, weights), picked by a stable hash of the carrier id.</summary>
    private static JsonObject CarrierActivity(ulong id,JsonObject? rules)
    {
        var output=new JsonObject();
        if(rules?["carrierActivity"] is not JsonArray table||table.Count==0)return output;
        var rows=table.OfType<JsonArray>().Where(row=>row.Count==2&&row[0] is JsonArray&&row[1] is JsonValue).ToArray();
        var total=rows.Sum(row=>(long)row[1]!.GetValue<int>());
        if(total<=0)return output;
        var pick=(long)(BodySiteFields.Mix(id)%(ulong)total);
        foreach(var row in rows)
        {
            pick-=row[1]!.GetValue<int>();
            if(pick>=0)continue;
            var i=0;foreach(var value in (JsonArray)row[0]!)output[(i++).ToString(CultureInfo.InvariantCulture)]=Clone(value);
            break;
        }
        return output;
    }

    /// <summary>
    /// conflictDetails stake markets: the captured stake of the same faction pair when its market is in the document, else (rule; official
    /// stakes are always a market of that faction, 30/31) the faction's highest-ranked non-carrier market with market_systemcontroller 1 when
    /// it is the system controller's market; null members when the faction owns none.
    /// </summary>
    private static void ApplyStakes(JsonObject inner,JsonObject polities,JsonObject? record,IReadOnlyDictionary<string,ulong> factionIds,ulong? controller)
    {
        if(inner["conflictDetails"] is not JsonObject details)return;
        var owned=new Dictionary<ulong,List<JsonObject>>();
        foreach(var (_,node) in polities)
        {
            if(node is not JsonObject polity||Id(polity["controllingMinorFaction"]) is not {} owner||polity["markets"] is not JsonObject markets)continue;
            if(!owned.TryGetValue(owner,out var list))owned[owner]=list=[];
            list.AddRange(markets.Select(m=>m.Value).OfType<JsonObject>().Where(m=>Text(m["poiType"])!="fleetcarrier"));
        }
        var ids=owned.Values.SelectMany(m=>m).Select(m=>Id(m["id"])).OfType<ulong>().ToHashSet();
        foreach(var (_,node) in details)
        {
            if(node is not JsonObject detail)continue;
            var official=(record?["stakes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(s=>Text(s["faction1"])==Text(detail["faction_name1"])
                &&Text(s["faction2"])==Text(detail["faction_name2"])&&Text(s["type"])==Text(detail["type"]));
            foreach(var side in new[]{"1","2"})
            {
                if(official is not null&&(official["market_id"+side] is null||Id(official["market_id"+side]) is {} oid&&ids.Contains(oid)))
                {
                    detail["market_id"+side]=Clone(official["market_id"+side]);detail["market_name"+side]=Clone(official["market_name"+side]);
                    detail["market_systemcontroller"+side]=Clone(official["market_systemcontroller"+side]);
                    continue;
                }
                var stake=Id(detail["faction_id"+side]) is {} faction&&owned.TryGetValue(faction,out var markets)
                    ?markets.OrderBy(m=>Rank(Text(m["poiType"]))).FirstOrDefault():null;
                if(stake is null){detail["market_id"+side]=null;detail["market_name"+side]=null;detail["market_systemcontroller"+side]=null;continue;}
                var id=Id(stake["id"]);
                detail["market_id"+side]=id;detail["market_name"+side]=Clone(stake["name"]);detail["market_systemcontroller"+side]=id==controller?1:0;
            }
        }
    }
    private static int Rank(string? poi)=>poi switch{"starport"=>0,"dockablePlanetStation"=>1,"outpost"=>2,"onFootSettlement"=>3,"gameplayPOI"=>4,_=>5};

    /// <summary>Captured unownedSettlements (tourist beacons, listening posts, megaships, on-foot conflict zones). Script faction
    /// parameters name factions; an entry whose faction is not listed in the built document is dropped.</summary>
    private static JsonObject Unowned(JsonArray entries,IReadOnlyDictionary<string,ulong> factionIds,Func<JsonObject,bool>? keep=null)
    {
        var output=new JsonObject();
        foreach(var entry in entries.OfType<JsonObject>())
        {
            var copy=(JsonObject)entry.DeepClone();
            if(keep is not null&&!keep(copy))continue;
            var resolved=true;
            if(copy["scriptParameters"] is JsonObject parameters)
                foreach(var (name,value) in parameters.ToArray())
                    if(value is JsonObject reference&&Text(reference["faction"]) is {} faction)
                    {
                        if(factionIds.TryGetValue(faction,out var id))parameters[name]=id;else resolved=false;
                    }
            if(resolved)output[output.Count.ToString(CultureInfo.InvariantCulture)]=copy;
        }
        return output;
    }

    /// <summary>Inserts (or replaces) <paramref name="name"/> right after <paramref name="anchor"/> (appended when the anchor is absent).</summary>
    private static void InsertAfter(JsonObject target,string anchor,string name,JsonNode? value)
    {
        if(target.ContainsKey(name)){target[name]=value;return;}
        var index=target.IndexOf(anchor);
        if(index<0){target[name]=value;return;}
        target.Insert(index+1,name,value);
    }
}
