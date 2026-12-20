using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>
/// GET starsystem/factionconflicts (query cmdrId, starsystemId) built from the served starsystem document's <c>conflictDetails</c>, so the
/// pair, ids, names, superpowers, type, status, day counters and stake markets are exactly the ones the document gives the client.
/// Official shape (private captures, 38 replies):
/// - no conflict: exactly <c>{"conflicts":[],"battlesiteRewards":[]}</c> (empty arrays, not objects);
/// - otherwise <c>conflicts</c> is an object keyed "{attacker}-{other faction}" whose value is the document's conflictDetails entry
///   (same members, same order) followed by <c>defenderBattlesites</c>, <c>attackerBattlesites</c> (each
///   <c>{"id":{"market_id","body_site_id"},"defender":owner,"attacker":other}</c>) and <c>conflictZones</c> (bodysiteIds as strings);
///   <c>battlesiteRewards</c> is the constant Low 120000/1, Med 210000/2, High 300000/3.
/// - battlesites are exactly the document's ground conflict zones of the pair (settlements with the Watson_ConflictZone_Prototype CSM and the
///   pair as Primary/Secondary script parameters): in every reply paired with its document the counts match, both CSM states, day 0
///   included; settlements owned by the conflict's attacker are attackerBattlesites, the others defenderBattlesites; defender = owner.
/// - conflictZones are the pair's space zones (unownedSettlements Warzone_PointRace_* with the pair as script parameters) in most replies;
///   some official replies also list settlements or zones of other pairs (rule unknown; not reproduced).
/// Elections have neither. THEORY (uncaptured): pending conflicts are listed (every captured conflict was active). UNKNOWN: one official
/// reply (Wolf 1481) omitted one of the document's two civil wars; every listed conflict is served here.
/// </summary>
public static class FactionConflicts
{
    public const string Empty="{\"conflicts\":[],\"battlesiteRewards\":[]}";
    private static readonly (string Tier,int Bond,int Reputation)[] Rewards=[("Low",120000,1),("Med",210000,2),("High",300000,3)];

    /// <summary>The route reply for a served starsystem document (the GET starsystem reply JSON); <see cref="Empty"/> without conflicts.</summary>
    public static string Reply(string? documentJson)
    {
        if(string.IsNullOrEmpty(documentJson))return Empty;
        using var document=JsonDocument.Parse(documentJson);
        if(Details(document.RootElement) is not {} details)return Empty;
        var outer=Outer(document.RootElement);
        var entries=details.ValueKind switch
        {
            JsonValueKind.Object=>details.EnumerateObject().Select(p=>p.Value).ToArray(),
            JsonValueKind.Array=>details.EnumerateArray().ToArray(),
            _=>[],
        };
        var conflicts=new List<(string Key,JsonElement Detail)>();
        foreach(var detail in entries)
            if(detail.ValueKind==JsonValueKind.Object&&Key(detail) is {} key&&conflicts.All(c=>c.Key!=key))conflicts.Add((key,detail));
        if(conflicts.Count==0)return Empty;
        using var buffer=new MemoryStream();
        using(var writer=new Utf8JsonWriter(buffer,new JsonWriterOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("conflicts");
            foreach(var (key,detail) in conflicts)
            {
                writer.WriteStartObject(key);
                foreach(var member in detail.EnumerateObject())
                    if(member.Name is not("defenderBattlesites" or "attackerBattlesites" or "conflictZones"))member.WriteTo(writer);
                var (defenders,attackers,zones)=Battlesites(outer,detail);
                writer.WriteStartArray("defenderBattlesites");foreach(var site in defenders)WriteSite(writer,site);writer.WriteEndArray();
                writer.WriteStartArray("attackerBattlesites");foreach(var site in attackers)WriteSite(writer,site);writer.WriteEndArray();
                writer.WriteStartArray("conflictZones");foreach(var zone in zones)writer.WriteStringValue(zone.ToString(CultureInfo.InvariantCulture));writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteStartObject("battlesiteRewards");
            foreach(var (tier,bond,reputation) in Rewards)
            {
                writer.WriteStartObject(tier);writer.WriteNumber("combatBond",bond);writer.WriteNumber("reputation",reputation);writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private readonly record struct Site(ulong Market,ulong BodySite,ulong Owner,ulong Other,BattlesiteArrival? Arrival=null,string Tier="Low");

    /// <summary>The settlement's drop point: <c>instances.0.arrival</c> of the market (body address, position, rotation).</summary>
    public readonly record struct BattlesiteArrival(ulong Body,double X,double Y,double Z,double RotX,double RotY,double RotZ);
    /// <summary>A ground conflict zone (battlesite) of an active war: the settlement market, its owner (defender) and the opponent, and the
    /// settlement's intensity tier (tags "1": Low, Med or High; Low when absent or unknown).</summary>
    public readonly record struct Battlesite(ulong Market,ulong BodySite,ulong Owner,ulong Opponent,BattlesiteArrival? Arrival,string Tier="Low");

    /// <summary>The battlesiteRewards combatBond of a tier (the constant table this reply serves; an unknown tier is Low).</summary>
    public static long CombatBond(string tier)=>Rewards.FirstOrDefault(r=>r.Tier==tier) is {Tier:not null} reward?reward.Bond:Rewards[0].Bond;
    private static string Tier(JsonElement market)=>market.TryGetProperty("tags",out var tags)&&tags.ValueKind==JsonValueKind.Object
        &&tags.TryGetProperty("1",out var tier)&&tier.ValueKind==JsonValueKind.String&&Rewards.Any(r=>r.Tier==tier.GetString())?tier.GetString()!:"Low";

    /// <summary>
    /// The arrival frames (instances.0.arrival: body address, surface position, rotation) of every market in a served starsystem document's polities
    /// that has one, by market id, as <see cref="Battlesites"/> reads it for a battlesite; empty without a document. Used by the long-range taxi for
    /// surface destinations (TAXI.md).
    /// </summary>
    public static IReadOnlyDictionary<ulong,BattlesiteArrival> MarketArrivals(string? documentJson)
    {
        var map=new Dictionary<ulong,BattlesiteArrival>();
        if(string.IsNullOrEmpty(documentJson))return map;
        using var document=JsonDocument.Parse(documentJson);
        if(Outer(document.RootElement) is not {} outer||!outer.TryGetProperty("polities",out var polities)||polities.ValueKind!=JsonValueKind.Object)return map;
        foreach(var polity in polities.EnumerateObject())
            if(polity.Value.ValueKind==JsonValueKind.Object&&polity.Value.TryGetProperty("markets",out var markets)&&markets.ValueKind==JsonValueKind.Object)
                foreach(var entry in markets.EnumerateObject().Select(m=>m.Value))
                    if(entry.ValueKind==JsonValueKind.Object&&Number(entry,"id",out var id)&&Arrival(entry) is {} arrival)map.TryAdd(id,arrival);
        return map;
    }
    /// <summary>
    /// The string member <paramref name="member"/> (e.g. "gameplay", the client level of a surface market) of every market in a served starsystem
    /// document's polities that carries a non-empty one, by market id, as the document serves it; empty without a document. Read by the skimmer
    /// massacre's settlement filter (NativeMassacreSkimmerFamily).
    /// </summary>
    public static IReadOnlyDictionary<ulong,string> MarketStrings(string? documentJson,string member)
    {
        var map=new Dictionary<ulong,string>();
        if(string.IsNullOrEmpty(documentJson))return map;
        using var document=JsonDocument.Parse(documentJson);
        if(Outer(document.RootElement) is not {} outer||!outer.TryGetProperty("polities",out var polities)||polities.ValueKind!=JsonValueKind.Object)return map;
        foreach(var polity in polities.EnumerateObject())
            if(polity.Value.ValueKind==JsonValueKind.Object&&polity.Value.TryGetProperty("markets",out var markets)&&markets.ValueKind==JsonValueKind.Object)
                foreach(var entry in markets.EnumerateObject().Select(m=>m.Value))
                    if(entry.ValueKind==JsonValueKind.Object&&Number(entry,"id",out var id)&&entry.TryGetProperty(member,out var value)
                        &&value.ValueKind==JsonValueKind.String&&value.GetString() is {Length:>0} text)map.TryAdd(id,text);
        return map;
    }

    /// <summary>
    /// Every battlesite of a served starsystem document (the sites <see cref="Reply"/> lists in defenderBattlesites/attackerBattlesites, with the
    /// settlement's arrival when the document carries one), each market once. Empty without a document or an active war.
    /// </summary>
    public static IReadOnlyList<Battlesite> Battlesites(string? documentJson)
    {
        if(string.IsNullOrEmpty(documentJson))return [];
        using var document=JsonDocument.Parse(documentJson);
        if(Details(document.RootElement) is not {} details)return [];
        var outer=Outer(document.RootElement);
        var entries=details.ValueKind switch
        {
            JsonValueKind.Object=>details.EnumerateObject().Select(p=>p.Value).ToArray(),
            JsonValueKind.Array=>details.EnumerateArray().ToArray(),
            _=>[],
        };
        var list=new List<Battlesite>();
        foreach(var detail in entries)
        {
            if(detail.ValueKind!=JsonValueKind.Object||Key(detail) is null)continue;
            var (defenders,attackers,_)=Battlesites(outer,detail);
            foreach(var site in defenders.Concat(attackers))
                if(list.All(value=>value.Market!=site.Market))list.Add(new(site.Market,site.BodySite,site.Owner,site.Other,site.Arrival,site.Tier));
        }
        return list;
    }

    private static BattlesiteArrival? Arrival(JsonElement market)
    {
        if(!market.TryGetProperty("instances",out var instances)||instances.ValueKind!=JsonValueKind.Object||!instances.TryGetProperty("0",out var instance)
            ||instance.ValueKind!=JsonValueKind.Object||!instance.TryGetProperty("arrival",out var arrival)||!Number(arrival,"bodyAddr",out var body)||body==0)return null;
        double Coordinate(string name)=>arrival.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetDouble(out var number)&&double.IsFinite(number)?number:0;
        return new(body,Coordinate("posX"),Coordinate("posY"),Coordinate("posZ"),Coordinate("rotX"),Coordinate("rotY"),Coordinate("rotZ"));
    }
    private static void WriteSite(Utf8JsonWriter writer,Site site)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("id");writer.WriteNumber("market_id",site.Market);writer.WriteNumber("body_site_id",site.BodySite);writer.WriteEndObject();
        writer.WriteNumber("defender",site.Owner);writer.WriteNumber("attacker",site.Other);
        writer.WriteEndObject();
    }

    /// <summary>The object holding polities and unownedSettlements (GET starsystem reply or bare document), or null.</summary>
    private static JsonElement? Outer(JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object)return null;
        if(root.TryGetProperty("polities",out _))return root;
        return root.TryGetProperty("starsystem",out var outer)&&outer.ValueKind==JsonValueKind.Object&&outer.TryGetProperty("polities",out _)?outer:null;
    }

    /// <summary>The pair's ground conflict zones split by owner side, and its space zone ids (see the class remarks).</summary>
    private static (List<Site> Defenders,List<Site> Attackers,List<ulong> Zones) Battlesites(JsonElement? outer,JsonElement detail)
    {
        var defenders=new List<Site>();var attackers=new List<Site>();var zones=new List<ulong>();
        if(outer is not {} o||!Number(detail,"faction_id1",out var first)||!Number(detail,"faction_id2",out var second)
            ||!detail.TryGetProperty("type",out var type)||type.ValueKind!=JsonValueKind.String||type.GetString() is not("war" or "civilwar"))
            return (defenders,attackers,zones);
        var attacker=Number(detail,"attacker",out var a)?a:first;
        bool Pair(JsonElement entry)=>entry.TryGetProperty("scriptParameters",out var p)&&p.ValueKind==JsonValueKind.Object
            &&Number(p,"PrimaryFactionID",out var x)&&Number(p,"SecondaryFactionID",out var y)&&(x==first&&y==second||x==second&&y==first);
        if(o.TryGetProperty("polities",out var polities)&&polities.ValueKind==JsonValueKind.Object)
            foreach(var polity in polities.EnumerateObject())
            {
                if(!Number(polity.Value,"controllingMinorFaction",out var owner)||owner!=first&&owner!=second
                    ||!polity.Value.TryGetProperty("markets",out var markets)||markets.ValueKind!=JsonValueKind.Object)continue;
                foreach(var market in markets.EnumerateObject().Select(m=>m.Value))
                    if(market.ValueKind==JsonValueKind.Object&&market.TryGetProperty("scenarioCSMName",out var csm)&&csm.ValueKind==JsonValueKind.String
                        &&csm.GetString()==ConflictZones.SettlementScenario&&Pair(market)&&Number(market,"id",out var id)&&Number(market,"bodysiteId",out var site))
                        (owner==attacker?attackers:defenders).Add(new(id,site,owner,owner==first?second:first,Arrival(market),Tier(market)));
            }
        if(o.TryGetProperty("unownedSettlements",out var unowned)&&unowned.ValueKind==JsonValueKind.Object)
            foreach(var entry in unowned.EnumerateObject().Select(u=>u.Value))
                if(entry.ValueKind==JsonValueKind.Object&&entry.TryGetProperty("gameplay",out var gameplay)&&gameplay.ValueKind==JsonValueKind.String
                    &&gameplay.GetString()!.StartsWith("Warzone_",StringComparison.Ordinal)&&!NativeAxZone.IsAxLevel(gameplay.GetString()!)&&Pair(entry)&&Number(entry,"bodysiteId",out var zone))zones.Add(zone);
        return (defenders,attackers,zones);
    }
    private static bool Number(JsonElement value,string name,out ulong number)
    {
        number=0;
        return value.ValueKind==JsonValueKind.Object&&value.TryGetProperty(name,out var member)&&member.ValueKind==JsonValueKind.Number&&member.TryGetUInt64(out number);
    }

    /// <summary>conflictDetails of a GET starsystem reply ({"starsystem":{"starsystem":{...}}}) or of a bare starsystem object.</summary>
    private static JsonElement? Details(JsonElement root)
    {
        var system=root;
        for(var depth=0;depth<2&&system.ValueKind==JsonValueKind.Object&&system.TryGetProperty("starsystem",out var inner)&&inner.ValueKind==JsonValueKind.Object;depth++)
            system=inner;
        return system.ValueKind==JsonValueKind.Object&&system.TryGetProperty("conflictDetails",out var details)?details:null;
    }

    /// <summary>"{attacker}-{other}" from the entry's ids (raw number text, exact); null when the faction ids are missing.</summary>
    private static string? Key(JsonElement detail)
    {
        if(!Id(detail,"faction_id1",out var first)||!Id(detail,"faction_id2",out var second))return null;
        return Id(detail,"attacker",out var attacker)&&attacker==second?second+"-"+first:first+"-"+second;
    }
    private static bool Id(JsonElement detail,string name,out string text)
    {
        text="";
        if(!detail.TryGetProperty(name,out var value)||value.ValueKind!=JsonValueKind.Number||!value.TryGetUInt64(out _))return false;
        text=value.GetRawText();return true;
    }
}
