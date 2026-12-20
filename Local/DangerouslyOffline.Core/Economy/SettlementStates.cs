using System.Runtime.CompilerServices;
using System.Text.Json;

namespace DangerouslyOffline.Core.Economy;

/// <summary>One on-foot settlement as a served starsystem document lists it: its bodysiteId, its bgs_state and its scenarioCSMState.</summary>
public sealed record ServedSettlement(ulong Market,ulong Site,string BgsState,string CsmState)
{
    /// <summary>The final document may reserve this location for a ground CZ even when CSM is Online.</summary>
    public bool MissionTarget{get;init;}=true;
    /// <summary>The settlement is served powered down (<see cref="SettlementStates.IsOffline"/>).</summary>
    public bool Offline=>SettlementStates.IsOffline(CsmState);
}

/// <summary>
/// The on-foot settlement state (starsystem document member <c>scenarioCSMState</c>, next to <c>bgs_state</c>; docs/missions REMAINING-2026-11-21.md
/// section 4 on branch development).
/// <para>REC (official rule; 6298 observations of 3413 settlements in the private captures, testing_tools/mission-client-data/settlement_states.py):
/// the state follows the settlement's OWN bgs_state, with no exception either way: outbreak, bust, blight, lockdown → <c>Offline</c> (21 of 21);
/// civilunrest, pirateattack, terrorism → <c>Offline_Damaged_Human</c> (22 of 22); every other non-war word (none, expansion, boom, civilliberty, election,
/// drought, investment, publicholiday) → <c>Online</c> (2182). War and civil war settlements are the ground conflict zones (<see cref="ConflictZones"/>).
/// services and missions.target stay as they are (all services ok, target true). The state is per settlement, not per faction: inside one faction of one
/// system some settlements were Offline and the others Online with another bgs_state (2 of 38 during an outbreak; 6 of 6, 5 of 6 and 1 of 2 in other
/// groups).</para>
/// <para>PROVEN (client 334925): the client knows eleven state words (enum table at 0x51E458C); <c>Offline_Damaged_Thargoid</c> exists for Thargoid damage
/// (Generate_Encounters: turrets to team Defender, skimmer waves) but no bgs_state maps to it in the recordings, so this server never serves it.</para>
/// <para>POLICY (which settlements of a faction carry its offline-type state; the official choice is not visible): a stable third of the owner faction's
/// settlements in the system (at least one), chosen by a hash of the market id and the state word; the others are served bgs_state "none" and Online, so
/// the official rule holds for every served settlement. A settlement held by an accepted mission keeps the word it was offered with
/// (<see cref="SystemEconomy.SettlementPins"/>).</para>
/// </summary>
public static class SettlementStates
{
    public const string Online="Online",Offline="Offline",OfflineDamagedHuman="Offline_Damaged_Human",OfflineDamagedThargoid="Offline_Damaged_Thargoid";

    /// <summary>The scenarioCSMState of a settlement whose own bgs_state is <paramref name="bgsState"/> (normalized lower-case word; "" or unknown: Online).</summary>
    public static string CsmState(string? bgsState)=>bgsState switch
    {
        "outbreak" or "bust" or "blight" or "lockdown"=>Offline,
        "civilunrest" or "pirateattack" or "terrorism"=>OfflineDamagedHuman,
        _=>Online,
    };

    /// <summary>A settlement served powered down by a human cause, the target of the abandoned / offline jobs and of the parent script's scavengers.</summary>
    public static bool IsOffline(string? csmState)=>csmState is Offline or OfflineDamagedHuman;

    /// <summary>
    /// The bgs_state a built document serves for the on-foot settlement <paramref name="market"/> of a system whose markets are <paramref name="markets"/>:
    /// the pinned word, else the owner's state when it keeps the settlement Online, else (an offline-type state) that state for the chosen third of the
    /// owner's settlements with that state and "none" for the rest (class summary, POLICY).
    /// </summary>
    public static string ServedBgsState(EconomyMarket market,IReadOnlyList<EconomyMarket> markets,IReadOnlyDictionary<ulong,string>? pins)
    {
        if(pins is not null&&pins.TryGetValue(market.MarketId,out var pinned))return Word(pinned);
        var state=Word(market.ControllingFactionState);
        if(CsmState(state)==Online)return state;
        var siblings=markets.Where(m=>IsSettlement(m)&&string.Equals(m.ControllingFaction,market.ControllingFaction,StringComparison.Ordinal)&&Word(m.ControllingFactionState)==state)
            .Select(m=>m.MarketId).Distinct().ToList();
        if(!siblings.Contains(market.MarketId))siblings.Add(market.MarketId);
        var salt=Salt(state);
        var chosen=siblings.OrderBy(id=>BodySiteFields.Mix(id^salt)).ThenBy(id=>id).Take(Math.Max(1,siblings.Count/3));
        return chosen.Contains(market.MarketId)?state:"none";
    }

    /// <summary>The normalized bgs_state word of a pack or pinned state ("" → "none").</summary>
    public static string Word(string? state)=>MarketModel.NormalizeState(state??"") is {Length:>0} word?word:"none";

    /// <summary>Whether a pack market is an Odyssey on-foot settlement (the document's poiType onFootSettlement).</summary>
    public static bool IsSettlement(EconomyMarket market)=>StarsystemDocumentBuilder.StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0).PoiType=="onFootSettlement";

    /// <summary>A stable salt of the state word (FNV-1a, never the process-randomized string hash).</summary>
    private static ulong Salt(string word)
    {
        var hash=0xCBF2_9CE4_8422_2325UL;
        foreach(var c in word){hash^=c;hash*=0x0000_0100_0000_01B3UL;}
        return hash;
    }

    private static readonly ConditionalWeakTable<string,IReadOnlyDictionary<ulong,ServedSettlement>> servedCache=new();

    /// <summary>
    /// Every on-foot settlement a served starsystem document lists with a bodysiteId (polities' markets and unownedSettlements), by market id, with the
    /// state words exactly as served (after the overlay, the war pass and the pins). One parse per document text; an unreadable document lists none.
    /// </summary>
    public static IReadOnlyDictionary<ulong,ServedSettlement> Served(string? json)
    {
        if(string.IsNullOrEmpty(json))return new Dictionary<ulong,ServedSettlement>();
        return servedCache.GetValue(json,text=>
        {
            var result=new Dictionary<ulong,ServedSettlement>();
            try
            {
                using var document=JsonDocument.Parse(text);
                if(!document.RootElement.TryGetProperty("starsystem",out var outer)||outer.ValueKind!=JsonValueKind.Object)return result;
                void Take(JsonElement market)
                {
                    if(market.ValueKind!=JsonValueKind.Object||!market.TryGetProperty("poiType",out var poi)||poi.ValueKind!=JsonValueKind.String||poi.GetString()!="onFootSettlement")return;
                    if(!market.TryGetProperty("id",out var id)||!id.TryGetUInt64(out var marketId)||!market.TryGetProperty("bodysiteId",out var site)||!site.TryGetUInt64(out var siteId))return;
                    var bgs=market.TryGetProperty("bgs_state",out var b)&&b.ValueKind==JsonValueKind.String?b.GetString()??"":"";
                    var csm=market.TryGetProperty("scenarioCSMState",out var s)&&s.ValueKind==JsonValueKind.String?s.GetString()??"":"";
                    var blocked=market.TryGetProperty("missions",out var missions)&&missions.ValueKind==JsonValueKind.Object
                        &&missions.TryGetProperty("target",out var target)&&target.ValueKind==JsonValueKind.False;
                    var battle=market.TryGetProperty("scriptName",out var script)&&script.ValueKind==JsonValueKind.String
                        &&script.GetString()==ConflictZones.SettlementScript;
                    result[marketId]=new(marketId,siteId,bgs,csm){MissionTarget=!blocked&&!battle};
                }
                if(outer.TryGetProperty("polities",out var polities)&&polities.ValueKind==JsonValueKind.Object)
                    foreach(var polity in polities.EnumerateObject())
                        if(polity.Value.ValueKind==JsonValueKind.Object&&polity.Value.TryGetProperty("markets",out var markets)&&markets.ValueKind==JsonValueKind.Object)
                            foreach(var market in markets.EnumerateObject())Take(market.Value);
                if(outer.TryGetProperty("unownedSettlements",out var unowned)&&unowned.ValueKind==JsonValueKind.Object)
                    foreach(var market in unowned.EnumerateObject())Take(market.Value);
            }
            catch(JsonException){result.Clear();}
            return result;
        });
    }

    /// <summary>A stable signature of the served settlement states of a document (0: none), so a rebuild that changed one is told apart.</summary>
    public static long Signature(string? json)
    {
        var hash=0xCBF2_9CE4_8422_2325UL;
        foreach(var entry in Served(json).Values.OrderBy(v=>v.Market))
        {
            hash=BodySiteFields.Mix(hash^entry.Market);
            hash=BodySiteFields.Mix(hash^Salt(entry.BgsState+"|"+entry.CsmState));
            if(!entry.MissionTarget)hash=BodySiteFields.Mix(hash^1UL);
        }
        return Served(json).Count==0?0:(long)(hash&0x7FFF_FFFF_FFFF_FFFFUL);
    }
}
