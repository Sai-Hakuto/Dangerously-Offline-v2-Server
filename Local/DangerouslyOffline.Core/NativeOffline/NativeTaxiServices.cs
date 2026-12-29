using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;
using DangerouslyOffline.Core.Economy;
using static DangerouslyOffline.Core.NativeStationModel;

namespace DangerouslyOffline.Core;

/// <summary>
/// The commander's Apex taxi booking (PUT taxi/booking until the ride ends at vessel/disembark?taxi=1, or DELETE taxi/booking).
/// <see cref="Cost"/> is the debited price (refunded by a cancel, and kept so an identical client retry is recognised);
/// <see cref="Boarded"/> is set by vessel/embark?taxi=1. <see cref="Dropship"/> marks a Frontline dropship booking (type=dropship; not written
/// when false, so taxi bookings keep their stored form). Server-owned; absent in older files. See testing_tools/living-world/backend/TAXI.md and
/// GROUND-CONFLICT-ZONES.md.
/// <para><see cref="DestinationSystem"/> marks a long-range (inter-system) booking (EDO_TAXI_LONG_RANGE, TAXI.md "Long-range taxi"): the destination's
/// system, while <see cref="System"/> stays the source's; 0 (not written) for an in-system booking, so older files and in-system bookings keep their form.</para>
/// </summary>
public sealed record NativeTaxiBooking(ulong Id,ulong System,ulong Source,ulong Destination,long Cost,bool Boarded=false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool Dropship=false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] ulong DestinationSystem=0) : StateRecord
{
    internal static void Validate(NativeTaxiBooking? booking)
    {
        if(booking is null)return;
        if(booking.Id is < NativeTaxiServices.MinimumId or >= NativeTaxiServices.MaximumId||booking.System is 0 or > SystemMask
            ||booking.Source==0||booking.Destination==0||booking.Source==booking.Destination||booking.Cost is <0 or >MaximumCredits
            ||booking.DestinationSystem!=0&&(booking.DestinationSystem>SystemMask||booking.DestinationSystem==booking.System||booking.Dropship||booking.Cost<NativeTaxiServices.FixedCost))
            throw new ArgumentException("Invalid native taxi booking.");
    }
    /// <summary>The system the ride ends in: <see cref="DestinationSystem"/> for a long-range booking, else <see cref="System"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public ulong EndSystem=>DestinationSystem!=0?DestinationSystem:System;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;
}

/// <summary>
/// Apex taxi and Frontline dropship routes (testing_tools/living-world/backend/TAXI.md).
/// <para>EVIDENCE (one official capture, build 334925, one in-system ride with a cancelled first booking): GET taxi/prices
/// ?systemAddr&amp;type=taxi[&amp;sourceType=market&amp;sourceId] answered {destinations:[{systemAddress, systemName, systemKey, type market, id, name,
/// fixedCost 100, hyperspaceCost 0, totalCost 100, supercruiseCost 0}], unavailable:[]} (3 samples, identical bodies with and without the source;
/// the source station itself is listed); type=dropship answered {destinations:[], unavailable:[]} (2 samples). PUT taxi/booking?destType=market
/// &amp;destId&amp;cost&amp;finalCredits&amp;type=taxi&amp;sourceType=market&amp;sourceId (2 samples, finalCredits = credits - cost) answered {credits, debt,
/// booking{id, type, state "booked", destination, refund, hyperspaceDistance, fuelLevel, source, cost{fixed, hyperspace, total}}}.
/// DELETE taxi/booking?type=taxi answered {credits, debt, refund} with the full cost refunded. Then vessel/embark?taxi=1 (no vessel id) and,
/// after the AI-flown ride, vessel/disembark?loadout&amp;taxi=1&amp;marketId=&lt;destination&gt;&amp;cmdrLocation&amp;cmdrEnvironmentType=1.</para>
/// <para>EVIDENCE (the official GET savegame after the ride): the commander stands at the destination market (currentMarket, docked, the suit
/// as current vessel) while the current ship stays docked at the source. Locally the destination is <see cref="NativeOnFoot.MarketId"/>.</para>
/// </summary>
internal static class NativeTaxiServices
{
    internal const string Prices="/2.0/elite/taxi/prices",Booking="/2.0/elite/taxi/booking";
    /// <summary>EVIDENCE: every captured in-system destination costs fixed 100, hyperspace 0, supercruise 0 (61 of 61, 3 documents).</summary>
    internal const long FixedCost=100;
    /// <summary>EVIDENCE (ground conflict-zone capture 2026-10-31): every dropship destination costs 0 (18 of 18, 3 documents) and both bookings cost 0.</summary>
    internal const long DropshipCost=0;
    /// <summary>POLICY: booking ids are nine decimal digits, as both captured ids (random here; never reused by the next booking).</summary>
    internal const ulong MinimumId=100_000_000,MaximumId=1_000_000_000;
    private const ulong SystemMask=0x007F_FFFF_FFFF_FFFFUL;

    /// <summary>The market the commander is at: the taxi destination they walk at (away from the current ship), else the docked market.</summary>
    internal static ulong? CommanderMarket(NativeCommanderSave save)=>save.OnFoot?.MarketId??DockedMarket(save);

    /// <param name="systems">Pack system view (the host's market view, carriers included; they are filtered out here).</param>
    /// <param name="stationBody">Body index of a station's frame (its own index when the client reported it, else its parent), or null when unknown.</param>
    /// <param name="battlesites">Ground conflict zones of a system's served document (GET starsystem/factionconflicts battlesites); null: none.</param>
    /// <param name="clock">Unix seconds for the owned carrier's departure state (<see cref="OwnCarrier"/>); null: the wall clock.</param>
    /// <param name="longRange">Long-range taxi (EDO_TAXI_LONG_RANGE, <see cref="LongRange"/>); null (the default): off, other systems answer empty lists
    /// and PUT taxi/hyperspace answers 409 (no long-range ride can be under way).</param>
    internal static NativeDataReply? Handle(AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body,
        Func<ulong,SystemEconomy?> systems,Func<ulong,ulong,uint?>? stationBody=null,Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>>? battlesites=null,
        Func<long>? clock=null,LongRange? longRange=null)
    {
        if(path is not(Prices or Booking or Hyperspace))return null;
        NativeProfileData.NoBody(body);NativeProfileData.OwnCommander(account,query);
        var zones=battlesites??(_=>[]);var now=(clock??WallClock)();
        if(path==Hyperspace){NativeProfileData.Verb(method,"PUT");return TaxiHyperspace(account,query,longRange);}
        if(path==Prices){NativeProfileData.Verb(method,"GET");return PriceList(account,query,systems,zones,now,longRange);}
        if(method=="DELETE")return Cancel(account,query);
        NativeProfileData.Verb(method,"PUT");
        return Book(account,query,systems,stationBody,zones,now,longRange);
    }

    // ---------- long-range (inter-system) taxi (MOD switch EDO_TAXI_LONG_RANGE; TAXI.md "Long-range taxi") ----------
    internal const string Hyperspace="/2.0/elite/taxi/hyperspace";
    /// <summary>
    /// Override (GameSettingsRegistry.Internal), default on only for faithful access: "1", "on" or "true" serves taxi destinations of other systems, long-range
    /// bookings and PUT taxi/hyperspace (the AI taxi's jumps). Off: the price and booking routes behave exactly as without it and taxi/hyperspace
    /// answers 409 (no long-range ride can exist). Read once by the host.
    /// </summary>
    internal const string LongRangeVariable="EDO_TAXI_LONG_RANGE";
    internal static bool LongRangeFromEnvironment(bool faithful=false)=>Environment.GetEnvironmentVariable(LongRangeVariable)?.Trim().ToLowerInvariant() switch
    {
        null or ""=>faithful,
        "1" or "on" or "true"=>true,
        _=>false
    };
    /// <summary>
    /// EVIDENCE-fit (official long-range capture 2026-11-13, 8 quotes from 4 to 99 ly, distances from pack coordinates): hyperspaceCost =
    /// round(499 x distance in ly); 7 of 8 exact, one 14 credits (0.05%) above, within the coordinate error of that system. fixedCost stays 100,
    /// supercruiseCost 0, totalCost = fixed + hyperspace (every captured row).
    /// </summary>
    internal const long HyperspacePerLightYear=499;
    /// <summary>POLICY: the longest served ride (the captured rides reached 99 ly; the client's taxi system map asks fleetcarrier/galaxymap with radius 200).</summary>
    internal const double MaximumLightYears=200;
    internal static long HyperspaceCost(double lightYears)=>(long)Math.Round(lightYears*HyperspacePerLightYear,MidpointRounding.AwayFromZero);

    /// <summary>What the long-range taxi reads from the host.</summary>
    /// <param name="Keyed">True when the system's official systemKey is known and proves the tree (NativeSystemKeys.HasOfficial: an untrusted
    /// client-pack key does not). Any other system is offered only under <paramref name="Keyless"/>.</param>
    /// <param name="Key">The systemKey served for a system that is not the current one (NativeSystemKeys.Text).</param>
    /// <param name="Resolve">The hyperspace destination check commander/hyperspace uses (authored metadata restored, or a servable document).</param>
    /// <param name="Arrival">A surface market's arrival frame in the served starsystem document (instances.0.arrival), null when it has none.</param>
    /// <param name="Keyless">The served frames of a system without an official key; null: no such system is offered.</param>
    internal sealed record LongRange(Func<ulong,bool> Keyed,Func<ulong,string> Key,HyperspaceDestinationResolver Resolve,
        Func<ulong,ulong,FactionConflicts.BattlesiteArrival?>? Arrival=null,KeylessFrames? Keyless=null);

    /// <summary>
    /// Destinations in a system without an official key (TAXI.md "Systems without a key"). There the client builds its own planets, so a pack body is
    /// no proof of a frame; the fallback-key rule (EDO_UNKEYED_SURFACE hide or remap) serves only frames the client has: every orbital station under
    /// its own index (RPC67), and a surface site only on a client body learned from a full scan.
    /// </summary>
    /// <param name="Applies">True when that rule serves the system (GalaxyStore.UnkeyedApplies).</param>
    /// <param name="Station">An orbital station's OWN frame body in such a system, null when none is served (never its parent body).</param>
    /// <param name="Held">True for a surface market served only because a ship is docked there (SystemBodySites.UnkeyedHeld): its place is the old
    /// pack body, which the client need not have, so (as for missions) it is no destination, except for the commander whose ship stands there.</param>
    internal sealed record KeylessFrames(Func<ulong,bool> Applies,Func<ulong,ulong,uint?> Station,Func<ulong,ulong,bool> Held);

    /// <summary>Whether the taxi may go to this surface market of another or the current system (<see cref="SurfaceArrival"/>, <see cref="KeylessFrames.Held"/>).</summary>
    private static bool SurfaceOffered(LongRange range,NativeCommanderSave save,ulong system,ulong market)=>SurfaceArrival(range,system,market) is not null
        &&(range.Keyed(system)||range.Keyless?.Held(system,market)!=true||CurrentShip(save).MarketLocation?.MarketId==market);

    /// <summary>One quoted destination of another system.</summary>
    private sealed record Offer(ulong System,string SystemName,string Key,ulong Market,string Name,long Hyperspace);

    /// <summary>
    /// The destinations of <paramref name="address"/> offered from the commander's current system (a long-range price list), by market id.
    /// Empty (POLICY) for the current system itself, a system with neither an official key (<see cref="LongRange.Keyed"/>) nor served keyless frames
    /// (<see cref="KeylessFrames"/>; there an orbital station is offered only with its own frame), a system or current system without pack coordinates, or one beyond <see cref="MaximumLightYears"/>. The destinations follow the in-system rule (<see cref="Destinations"/>:
    /// padded, no carrier, megaship, depot or battlesite); a surface market is offered only with an arrival frame in the served document (POLICY: a
    /// body frame with a zero position would send the AI taxi to the body's centre; EVIDENCE: the captured settlement booking's ua carries the
    /// surface position and rotation).
    /// </summary>
    private static IReadOnlyList<Offer> LongRangeOffers(NativeCommanderSave save,ulong address,LongRange range,Func<ulong,SystemEconomy?> systems,
        Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>> battlesites)
    {
        if(address==save.Profile.CurrentSystem||address is 0 or > SystemMask)return [];
        var keyed=range.Keyed(address);
        if(!keyed&&range.Keyless?.Applies(address)!=true)return [];
        if(systems(save.Profile.CurrentSystem)?.Coords is not {} from||systems(address) is not {Coords:{} to} system)return [];
        var distance=Math.Sqrt((to.X-from.X)*(to.X-from.X)+(to.Y-from.Y)*(to.Y-from.Y)+(to.Z-from.Z)*(to.Z-from.Z));
        if(!double.IsFinite(distance)||distance>MaximumLightYears)return [];
        var cost=HyperspaceCost(distance);var key=range.Key(address);var name=SystemName(save,address,system);
        return Destinations(system,battlesites(address).Select(zone=>zone.Market).ToHashSet())
            .Where(market=>market.IsSurface?SurfaceOffered(range,save,address,market.MarketId)
                :keyed||range.Keyless!.Station(address,market.MarketId) is >0)
            .Select(market=>new Offer(address,name,key,market.MarketId,market.Name,cost)).ToArray();
    }
    private static NativeLocationStringValue? SurfaceArrival(LongRange? range,ulong system,ulong market)=>
        range?.Arrival?.Invoke(system,market) is {} arrival&&(arrival.Body&SystemMask)==system&&arrival.Body>>55!=0
            ?new NativeLocationStringValue(arrival.Body,new(arrival.X,arrival.Y,arrival.Z),new(arrival.RotX,arrival.RotY,arrival.RotZ),true):null;

    /// <summary>
    /// The systems of the long-range destinations quoted to each commander (market id → system): PUT taxi/booking names only destId, and market ids
    /// do not encode their system. In memory, bounded; a booking after a host restart needs a new price read (409 until then). The booking re-checks
    /// the quote against a fresh price list.
    /// </summary>
    private static readonly Dictionary<ulong,Dictionary<ulong,ulong>> quotes=new();
    private const int MaximumQuotedCommanders=64,MaximumQuotedMarkets=4096;
    private static void Remember(ulong commander,IReadOnlyList<Offer> offers)
    {
        if(offers.Count==0)return;
        lock(quotes)
        {
            if(!quotes.TryGetValue(commander,out var map)){if(quotes.Count>=MaximumQuotedCommanders)quotes.Clear();quotes[commander]=map=new();}
            if(map.Count+offers.Count>MaximumQuotedMarkets)map.Clear();
            foreach(var offer in offers)map[offer.Market]=offer.System;
        }
    }
    private static ulong? Quoted(ulong commander,ulong market){lock(quotes)return quotes.TryGetValue(commander,out var map)&&map.TryGetValue(market,out var system)?system:null;}
    /// <summary>Drops the remembered quotes of <paramref name="commander"/> (tests start from a host that has quoted nothing).</summary>
    internal static void ForgetQuotes(ulong commander){lock(quotes)quotes.Remove(commander);}

    /// <summary>
    /// PUT taxi/hyperspace?systemAddr&amp;fuelLvl&amp;fuelUsed (EVIDENCE, official long-range ride, 2 legs, both 200, Accept application/xml): the AI taxi's
    /// jump into systemAddr, chosen by the client. Reply &lt;data&gt;&lt;systemKey/&gt;&lt;systemaddress/&gt;&lt;nextEnc/&gt;&lt;/data&gt; as commander/hyperspace. Only
    /// while a long-range ride is under way (a boarded long-range booking, not on foot; 409 otherwise, nothing changes). The commander's side of a jump
    /// is committed as commander/hyperspace commits it (current system and key, the commander's location address, authored metadata restored or
    /// dropped; the same destination check, 409 without a servable document); the current ship stays where it is docked and its fuel is untouched
    /// (fuelLvl/fuelUsed are the taxi's: shape-checked only). A retry into the current system is answered again without a change. With the switch off
    /// the route still answers (409), so it is never an unhandled 501.
    /// </summary>
    private static NativeDataReply TaxiHyperspace(AccountState account,IReadOnlyDictionary<string,string> query,LongRange? range)
    {
        NativeCombatServices.RequireAlive(account);
        var system=ULong(query,"systemAddr");
        if(system is 0 or > SystemMask)throw new NativeDataException(400,"Invalid native address: systemAddr");
        foreach(var field in new[]{"fuelLvl","fuelUsed"})
            if(!float.TryParse(NativeProfileData.Field(query,field),NumberStyles.Float,CultureInfo.InvariantCulture,out var value)||!float.IsFinite(value)||value<0)
                throw new NativeDataException(400,"Invalid native quantity: "+field);
        var save=Current(account);
        if(save.TaxiBooking is not {Boarded:true,Dropship:false,DestinationSystem:not 0} ride||save.OnFoot is not null)
            throw new NativeDataException(409,"No long-range taxi ride is under way.");
        // A ride booked while the switch was on and flown after it was turned off: refused (the next login puts the commander back with the ship).
        if(range is null)throw new NativeDataException(409,"The long-range taxi is off on this server.");
        if(system==save.Profile.CurrentSystem)return NativeTravelServices.Reply(system,save.Profile.CurrentSystemKey);
        // The ship's system keeps the key the save carried for it when the commander left (an imported official key the table may lack).
        var shipSystem=CurrentShip(save).Location.Address&SystemMask;
        var keyText=system==shipSystem&&save.ShipSystemKey is {} pin&&pin.System==system?pin.Key:range.Key(system);
        if(!ulong.TryParse(keyText,NumberStyles.None,CultureInfo.InvariantCulture,out var key)||!NativeSystemKeys.Accepted(system,key))
            throw new NativeDataException(400,"Native system address fails the key pair check.");
        if(!range.Resolve(account,system,out var metadata))throw new NativeDataException(409,"No starsystem document is available for the hyperspace destination.");
        var candidate=save with
        {
            Profile=save.Profile with{CurrentSystem=system,CurrentSystemKey=keyText},
            // As commander/hyperspace: only the address moves; the client's next upload or the disembark frame replaces the pose.
            Snapshot=save.Snapshot with{Location=save.Snapshot.Location with{Address=system}},
            SystemMetadata=metadata?.Address==system?metadata:null,
            ShipSystemKey=system==shipSystem?null:save.Profile.CurrentSystem==shipSystem?new(shipSystem,save.Profile.CurrentSystemKey):save.ShipSystemKey
        };
        Commit(account,candidate);
        Log("taxi.hyperspace","The long-range taxi jumped; the commander's current system follows.",("system",(long)system),("destination",(long)ride.DestinationSystem),
            ("arrived",system==ride.DestinationSystem?1:0));
        return NativeTravelServices.Reply(system,keyText);
    }

    /// <summary>
    /// POLICY (never strand): puts the commander back with the current ship when a long-range ride left them in another system and the taxi state that
    /// allowed it is gone (a death, or a new session that ends the ride): current system and key (<paramref name="key"/>, default NativeSystemKeys.Text: the
    /// official key when known), the commander's location = the ship's, authored metadata restored by <paramref name="resolve"/> (or none). Unchanged when
    /// the ship is in the current system. The caller has already ended the ride (no boarded booking, no away market).
    /// </summary>
    internal static NativeCommanderSave Reunite(AccountState account,NativeCommanderSave save,HyperspaceDestinationResolver? resolve,Func<ulong,string>? key=null)
    {
        var ship=CurrentShip(save);var system=ship.Location.Address&SystemMask;
        if(system==save.Profile.CurrentSystem)return save.ShipSystemKey is null?save:save with{ShipSystemKey=null};
        NativeSystemMetadata? metadata=null;
        if(resolve is not null&&!resolve(account,system,out metadata))metadata=null;
        Log("taxi.reunited","The commander was put back with the ship in its system after a long-range ride ended.",("system",(long)system),("from",(long)save.Profile.CurrentSystem));
        return save with
        {
            // The key the save carried for the ship's system when the commander left it, else the table's (or address ^ 1).
            Profile=save.Profile with{CurrentSystem=system,CurrentSystemKey=save.ShipSystemKey is {} pin&&pin.System==system?pin.Key:(key??NativeSystemKeys.Text)(system)},
            Snapshot=save.Snapshot with{Location=ship.Location},SystemMetadata=metadata?.Address==system?metadata:null,ShipSystemKey=null
        };
    }
    internal static long WallClock()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>
    /// POLICY (user-requested MOD, a deliberate departure from official behaviour): the commander's OWN fleet carrier is a taxi destination of the
    /// system it is parked in. EVIDENCE against it officially: the captured list (61 destinations) had no carrier and the official filter drops
    /// carriers (<see cref="Destinations"/>); no capture shows a taxi to a carrier, so whether the client accepts and lands there is a live check
    /// (TAXI.md). Offered while the carrier is parked in <paramref name="save"/>'s current system with no jump scheduled; else null. POLICY: from
    /// the jump request on (the whole preparation, not only the processed T-180 edge) no ride to it starts, so a held booking to it is refused
    /// cleanly (409) and stays refundable, and no ride to it can be under way when it leaves. Other (synthetic) carriers stay excluded.
    /// <paramref name="now"/> keeps the callers on one clock (the rule itself does not depend on time).
    /// </summary>
    internal static NativeOwnedCarrier? OwnCarrier(AccountState account,NativeCommanderSave save,long now)=>account.NativeFleetCarrier?.Carrier is {Jump:null} carrier
        &&carrier.SystemAddress==save.Profile.CurrentSystem?carrier:null;

    /// <summary>
    /// POLICY (PUT commander/login, via the host's dispatch pre-pass and NativeCarrierManagement.OpenLoadWindow): a new session ends every taxi ride
    /// of the previous one. A boarded booking (a crash or relog during a ride sends no disembark) is dropped without a refund, as the next booking
    /// would drop it. A completed ride with a captured frame and an imported suit resumes on foot at its destination;
    /// older/unrenderable foot markers are cleared. An unflown booking stays held and refundable.
    /// Long-range (TAXI.md): a resumed completed ride may stay in another system than the ship (on foot at its destination); a ride that ends here
    /// while the ship is in another system puts the commander back with the ship (<see cref="Reunite"/>, metadata from <paramref name="resolve"/>).
    /// <para>A worn suit with its own verified surface pose also resumes, and so does a commander beside the ship docked at the market they left it
    /// at (<see cref="NativeSurfaceResume.Docked"/>; EVIDENCE: six official logins on foot at a docked market, docs/v2/LOGIN-RESUME-1220.md).
    /// A walk on open ground or on a fleet carrier ends in the commander's own vehicle (<see cref="NativeSurfaceResume.Boards"/>, owner rule 2026-12-28).
    /// Other markers still expire. For those the savegame serves the ship as the current vessel, the client loads
    /// aboard and sends no vessel/embark. HISTORY (owner session 2026-11-13/14): before the docked resume existed, a disembark at the owned carrier
    /// ended on foot, the next login served the commander aboard (our document, not official behaviour) and a kept marker then refused the
    /// navigator as "not aboard"; so a marker is kept only when the login document renders the commander on foot.</para>
    /// </summary>
    internal static bool EndRides(AccountState account,HyperspaceDestinationResolver? resolve=null)
    {
        if(account.NativeSave is not {} save)return false;
        // A new session never starts aboard a dropship (the ride state ends below): the ground zone's dropship wait is cleared.
        NativeScenarioFeeds.Shared.PublishDropship(account.NativeUserId,false);
        var resume=NativeSurfaceResume.Walking(account,save) || NativeSurfaceResume.Docked(account,save) is not null
            || save.OnFoot is {MarketId:not null,MarketFrame:not null} at
            &&NativeSurfaceResume.SuitRendered(account,save,at.LoadoutId);
        if(save.TaxiBooking is not {Boarded:true}&&(save.OnFoot is null||resume))return false;
        // OWNER RULE (2026-12-28): this login puts a walker into their own SRV or ship, without the client's embark transfer. So does the fallback
        // of a walk whose place is gone. Not for a dead commander (ClearBackpack) or a taxi passenger away from the ship.
        if(!resume&&save.OnFoot is {MarketId:null}&&save.Snapshot.Alive)
            NativeOnFootLocker.Unload(account,intoShip:NativeSurfaceResume.ActiveRover(save) is null);
        var ended=save with{TaxiBooking=save.TaxiBooking is {Boarded:true}?null:save.TaxiBooking,OnFoot=resume?save.OnFoot:null};
        if(!ended.AwayByTaxi)ended=Reunite(account,ended,resolve);
        Commit(account,ended);
        if(save.TaxiBooking is {Boarded:true}||save.OnFoot?.MarketId is not null)
            Log("taxi.login.rides-ended","A new session ended the taxi ride state of the previous one.",("boarded",save.TaxiBooking is {Boarded:true}?1:0),
                ("away",save.OnFoot?.MarketId is null?0:1));
        if(save.OnFoot is not null&&!resume)
            Log("login.aboard","A new session loads the commander aboard: the previous session's on-foot marker ended.",("vessel",save.OnFoot.VesselId),
                ("away",save.OnFoot.MarketId is null?0:1));
        return true;
    }

    /// <summary>
    /// POLICY (never strand; see <see cref="OwnCarrier"/>): why the owned carrier must not leave its system now, else null. The taxi state ties the
    /// commander to the carrier's system while (1) they stand on the carrier after a ride (<see cref="NativeOnFoot.MarketId"/> = its market, the ship
    /// elsewhere), (2) their ship is docked on it but they stand elsewhere after a taxi or dropship ride (the ride-along would move the commander's
    /// system away from where they stand), or (3) a ride is under way (a boarded booking, not on foot) to the carrier, or with the ship docked on it.
    /// NativeCarrierManagement.Schedule refuses a jump while a hold exists (418 "taxi-hold"); Advance cancels a scheduled jump from the processed
    /// edge on as a backstop for a hold that arose after scheduling (carrier.owner.jump.abandoned). With the ship docked on the carrier, an on-foot
    /// market equal to the carrier's never holds: the commander is with the ship and the ride-along carries both. Stale markers of a crashed or
    /// relogged session are cleared at the next login (<see cref="EndRides"/>).
    /// </summary>
    internal static string? CarrierHold(NativeCommanderSave save,ulong carrierMarket,bool shipAboard)
    {
        if(save.OnFoot?.MarketId is {} at)return at==carrierMarket?shipAboard?null:"taxi-passenger-aboard":shipAboard?"owner-away-by-taxi":null;
        return save.OnFoot is null&&save.TaxiBooking is {Boarded:true} ride&&(ride.Destination==carrierMarket||shipAboard)?"taxi-ride":null;
    }

    /// <summary>
    /// POLICY (vessel/embark?taxi=1 guard, MOD): a held, unboarded booking that can no longer be flown is refused with 409 (the booking stays held and
    /// DELETE refunds it; the commander stays on foot at the source): its destination is the owned carrier and the carrier is not offered any more
    /// (a jump scheduled, or jumped away), or the booking belongs to another system than the current one (only after an owned-carrier ride-along).
    /// Null: the embark proceeds as before (never refused for a missing or stale booking).
    /// </summary>
    /// <param name="longRange">The long-range switch (EDO_TAXI_LONG_RANGE). Off: a held long-range booking (made while it was on, before a host restart)
    /// is refused here too, so it stays unboarded and DELETE refunds it in full: boarded, the ride could never jump (taxi/hyperspace 409) and the
    /// next login would drop it without a refund.</param>
    internal static string? EmbarkProblem(AccountState account,NativeCommanderSave save,long now,bool longRange=false)
    {
        if(save.TaxiBooking is not {Boarded:false} held)return null;
        if(held.DestinationSystem!=0&&!longRange)return "Long-range taxi rides are off on this server; cancel the booking.";
        if(held.System!=save.Profile.CurrentSystem)return "The booked ride belongs to another system; cancel the booking.";
        return account.NativeFleetCarrier?.Carrier is {} carrier&&held.Destination==carrier.MarketId&&OwnCarrier(account,save,now) is null
            ?"The booked fleet carrier is no longer available; cancel the booking.":null;
    }

    /// <summary>
    /// Taxi destinations of a system: every pack market with a landing pad that is not a fleet carrier, megaship, construction depot or ground
    /// conflict zone (<paramref name="zones"/>), by market id.
    /// EVIDENCE: the captured list equals the system document's markets with landing pads minus one megaship (no carrier was present);
    /// markets without pads were absent. EVIDENCE (ground conflict-zone capture, 3 taxi lists of a civil-war system): the battlesite settlement,
    /// which has a small pad, is the only padded market missing. POLICY: the order (the captured lists were id-ascending except one entry appended last).
    /// </summary>
    internal static IReadOnlyList<EconomyMarket> Destinations(SystemEconomy? system,IReadOnlyCollection<ulong>? zones=null)=>system is null?[]:system.Markets.Where(market=>
    {
        if(market.IsFleetCarrier||market.Pads.Large+market.Pads.Medium+market.Pads.Small<=0||zones?.Contains(market.MarketId)==true)return false;
        var (poi,_)=StarsystemDocumentBuilder.StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0);
        return poi is not("fleetcarrier" or "megaship" or "spaceConstructionDepot" or "planetaryConstructionDepot");
    }).OrderBy(market=>market.MarketId).ToArray();

    /// <summary>
    /// Dropship destinations: none unless the system has a ground conflict zone; then the taxi destinations plus every battlesite settlement of the
    /// pack, by market id. EVIDENCE (ground conflict-zone capture 2026-10-31, civil-war system with one battlesite): 3 dropship lists (at the source
    /// station before and after the battle, at the settlement for the retreat), identical, = the 17 taxi destinations + the battlesite, all cost 0;
    /// TAXI.md: 2 dropship lists at stations of another system were empty. INFERENCE: the list is empty exactly when the system has no battlesite.
    /// POLICY (ONF-20, owner MOD): a settlement the commander's side secured (<see cref="SystemEconomy.SecuredSettlements"/>, served plain by the
    /// war pass) is no dropship destination at all, so the Frontline intendant list shrinks by it; the taxi list and the stranding fallback keep it.
    /// </summary>
    internal static IReadOnlyList<EconomyMarket> DropshipDestinations(SystemEconomy? system,IReadOnlyList<FactionConflicts.Battlesite> zones)
    {
        if(system is null||zones.Count==0)return [];
        var markets=zones.Select(zone=>zone.Market).ToHashSet();
        var hidden=markets.Concat(system.SecuredSettlements.Keys).ToHashSet();
        return Destinations(system,hidden).Concat(system.Markets.Where(market=>markets.Contains(market.MarketId))).OrderBy(market=>market.MarketId).ToArray();
    }

    /// <summary>
    /// POLICY (stranding fallback, not captured): the commander stands at a market a held dropship booking set them down at (its destination) or
    /// is about to leave from (its source), and that market is no longer a battlesite (the war ended, the system became authored, a changed pack
    /// or override after a restart). Then a dropship with no battlesite left still offers every taxi destination of the system at cost 0, so
    /// the retreat is never refused and the commander is never left on foot at the former zone.
    /// </summary>
    internal static bool Stranded(NativeCommanderSave save,IReadOnlyList<FactionConflicts.Battlesite> zones)=>
        save.TaxiBooking is {Dropship:true} held&&save.OnFoot?.MarketId is {} at&&(at==held.Destination||at==held.Source)&&zones.All(zone=>zone.Market!=at);

    /// <summary>The offered destinations by market id: the pack lists above plus, for a taxi only, the owned carrier <paramref name="carrier"/> (<see cref="OwnCarrier"/>).
    /// POLICY: in a system without an official key (<see cref="KeylessFrames"/>) a taxi offers a surface market only with its served arrival frame: before a
    /// full scan the game has no such settlement. The market the commander is at stays listed.</summary>
    private static IReadOnlyList<(ulong Id,string Name)> Offered(string type,SystemEconomy? system,IReadOnlyList<FactionConflicts.Battlesite> zones,NativeCommanderSave save,
        NativeOwnedCarrier? carrier,LongRange? range)
    {
        var markets=type!="dropship"?Destinations(system,zones.Select(zone=>zone.Market).ToHashSet())
            :zones.Count==0&&Stranded(save,zones)?Destinations(system):DropshipDestinations(system,zones);
        if(type!="dropship"&&system is not null&&range is {Keyless:{} keyless}&&!range.Keyed(system.Address)&&keyless.Applies(system.Address))
        {
            var here=CommanderMarket(save);
            markets=markets.Where(market=>!market.IsSurface||market.MarketId==here||SurfaceOffered(range,save,system.Address,market.MarketId)).ToArray();
        }
        var offered=markets.Where(market=>market.MarketId!=carrier?.MarketId).Select(market=>(market.MarketId,market.Name));
        // POLICY (MOD): the carrier's market name is its callsign (as the starsystem overlay names its market); merged into the id order.
        return (type=="taxi"&&carrier is not null?offered.Append((carrier.MarketId,carrier.Callsign)):offered).OrderBy(market=>market.MarketId).ToArray();
    }

    private static NativeDataReply PriceList(AccountState account,IReadOnlyDictionary<string,string> query,Func<ulong,SystemEconomy?> systems,
        Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>> battlesites,long now,LongRange? longRange)
    {
        var address=ULong(query,"systemAddr");var type=NativeProfileData.Field(query,"type");
        if(type is not("taxi" or "dropship"))throw new NativeDataException(400,"Invalid native field: type");
        // The source is optional (one captured in-flight request had none and got the same body); only its form is checked.
        if(query.ContainsKey("sourceType")&&NativeProfileData.Field(query,"sourceType")!="market")throw new NativeDataException(400,"Invalid native field: sourceType");
        if(query.ContainsKey("sourceId"))ULong(query,"sourceId");
        var destinations=new JsonArray();
        // Dropship: the system's ground conflict zones decide (DropshipDestinations); every dropship price is 0 (EVIDENCE).
        // POLICY: only the current system is served, unless the long-range switch is on (LongRangeOffers; taxi only, never a dropship).
        var save=Current(account);
        // POLICY (MOD): the owned carrier is listed as a station is (type market, the fixed in-system price), also in a system without pack data.
        var carrier=address==save.Profile.CurrentSystem?OwnCarrier(account,save,now):null;
        if(address==save.Profile.CurrentSystem&&(systems(address) is not null||carrier is not null))
        {
            var system=systems(address);var systemName=SystemName(save,address,system);
            var price=type=="dropship"?DropshipCost:FixedCost;
            foreach(var market in Offered(type,system,battlesites(address),save,carrier,longRange))
                destinations.Add(new JsonObject
                {
                    ["systemAddress"]=address,["systemName"]=systemName,["systemKey"]=save.Profile.CurrentSystemKey,["type"]="market",["id"]=market.Id,
                    ["name"]=market.Name,["fixedCost"]=price,["hyperspaceCost"]=0,["totalCost"]=price,["supercruiseCost"]=0
                });
        }
        else if(type=="taxi"&&longRange is not null&&address!=save.Profile.CurrentSystem)
        {
            // EVIDENCE (long-range capture): the same row shape with the destination system's key and the hyperspace part; some systems answered the
            // empty lists (no destinations); unavailable stayed empty in every reply.
            var offers=LongRangeOffers(save,address,longRange,systems,battlesites);
            Remember(account.NativeUserId,offers);
            foreach(var offer in offers)
                destinations.Add(new JsonObject
                {
                    ["systemAddress"]=address,["systemName"]=offer.SystemName,["systemKey"]=offer.Key,["type"]="market",["id"]=offer.Market,["name"]=offer.Name,
                    ["fixedCost"]=FixedCost,["hyperspaceCost"]=offer.Hyperspace,["totalCost"]=FixedCost+offer.Hyperspace,["supercruiseCost"]=0
                });
        }
        return NativeDataReply.Json(new JsonObject{["destinations"]=destinations,["unavailable"]=new JsonArray()});
    }

    /// <summary>
    /// PUT taxi/booking. The source must be the commander's market and the destination one of its system's offered destinations; cost must be
    /// the quoted price and finalCredits the balance after it (<see cref="Settle"/>). Retry: the same booking already held with finalCredits
    /// at the current balance is answered again without a second debit. POLICY: a different booking while an unflown one is held replaces it
    /// and refunds the held cost in the same commit (the client cannot see a held booking after a relog: savegame taxiBookings stays empty).
    /// <para>Dropship (GROUND-CONFLICT-ZONES.md): EVIDENCE (2 bookings, both 200): the outbound booking carries sourceType/sourceId like a taxi, the
    /// retreat booking from the battlesite has neither; both cost 0 and the retreat reply reused the outbound booking's id. Local: the source is
    /// the commander's market (after the zone disembark, the battlesite; <see cref="DropshipDisembark"/>), the destination one of the dropship
    /// destinations, and a held dropship booking (boarded or not) lends its id to the next dropship booking.</para>
    /// </summary>
    private static NativeDataReply Book(AccountState account,IReadOnlyDictionary<string,string> query,Func<ulong,SystemEconomy?> systems,Func<ulong,ulong,uint?>? stationBody,
        Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>> battlesites,long now,LongRange? longRange)
    {
        NativeCombatServices.RequireAlive(account);
        var type=NativeProfileData.Field(query,"type");
        if(type is not("taxi" or "dropship"))throw new NativeDataException(400,"Invalid native field: type");
        var dropship=type=="dropship";
        if(NativeProfileData.Field(query,"destType")!="market")throw new NativeDataException(409,"Only market destinations are offered locally.");
        var save=Current(account);var credits=save.Snapshot.Credits;var system=save.Profile.CurrentSystem;
        ulong source;
        if(!dropship||query.ContainsKey("sourceType")||query.ContainsKey("sourceId"))
        {
            if(NativeProfileData.Field(query,"sourceType")!="market")throw new NativeDataException(409,"Only market sources are offered locally.");
            source=ULong(query,"sourceId");
            if(CommanderMarket(save)!=source)throw new NativeDataException(409,"The commander is not at that market.");
        }
        else source=CommanderMarket(save)??throw new NativeDataException(409,"The commander is not at a market.");
        var destination=ULong(query,"destId");
        var cost=Long(query,"cost",0,MaximumCredits);var finalCredits=Long(query,"finalCredits");
        // POLICY: a booking still marked boarded belongs to a ride that is over (the client books on foot at a station, and a death or relog
        // during a ride sends no disembark): it is dropped without a refund.
        var held=save.TaxiBooking is {Boarded:true}?null:save.TaxiBooking;
        var zones=battlesites(system);
        // The owned carrier (MOD) is booked like a station while it is offered; once it is not (a jump scheduled, or jumped away), even an identical
        // retry of a held booking to it is refused here (409, nothing changes) while DELETE still refunds that booking.
        var offered=Offered(type,systems(system),zones,save,OwnCarrier(account,save,now),longRange).Any(market=>market.Id==destination);
        // Long-range (switch on, taxi only): a destination quoted by a price read of another system, re-checked against a fresh list of that system.
        ulong far=0;long price=dropship?DropshipCost:FixedCost;
        if(!offered&&!dropship&&longRange is not null&&Quoted(account.NativeUserId,destination) is {} quoted
            &&LongRangeOffers(save,quoted,longRange,systems,battlesites).FirstOrDefault(offer=>offer.Market==destination) is {} offer)
        {
            offered=true;far=quoted;price=FixedCost+offer.Hyperspace;
        }
        if(!offered||destination==source)throw new NativeDataException(409,"That "+type+" destination is not offered.");
        if(cost!=price)throw new NativeDataException(409,"The "+type+" price differs from the server price.");
        if(held is not null&&held.Dropship==dropship&&held.System==system&&held.DestinationSystem==far&&held.Source==source&&held.Destination==destination&&held.Cost==cost
            &&Within(finalCredits,credits,cost))
            return Reply(account,save,held,credits,systems,stationBody,battlesites,longRange);
        var balance=checked(Settle(credits,cost,finalCredits)+(held?.Cost??0));
        if(balance>MaximumCredits)throw new NativeDataException(409,"Native credits would exceed the private bound.");
        ulong id;
        if(dropship&&save.TaxiBooking is {Dropship:true} previous)id=previous.Id;
        else do id=(ulong)RandomNumberGenerator.GetInt32((int)MinimumId,(int)MaximumId);while(id==held?.Id);
        var booking=new NativeTaxiBooking(id,system,source,destination,cost,Dropship:dropship,DestinationSystem:far);
        var candidate=save with{Snapshot=save.Snapshot with{Credits=balance},TaxiBooking=booking};
        Commit(account,candidate);
        Log(dropship?"dropship.booked":held is null?"taxi.booked":"taxi.rebooked",dropship?"Dropship booked.":held is null?"Taxi booked.":"Taxi booking replaced; the held booking was refunded.",
            far==0?[("cost",cost),("refund",held?.Cost??0)]:[("cost",cost),("refund",held?.Cost??0),("destinationSystem",(long)far)]);
        return Reply(account,candidate,booking,balance,systems,stationBody,battlesites,longRange);
    }

    /// <summary>
    /// DELETE taxi/booking?type=taxi: refunds the held booking's full cost (EVIDENCE: refund = cost, 1 sample) and clears it. POLICY: with no
    /// booking of that type held nothing changes and refund is 0, so a retry never refunds twice; a boarded taxi cannot be cancelled (409).
    /// POLICY (no dropship cancel captured): type=dropship cancels a held dropship booking the same way (its cost, 0, is the refund).
    /// </summary>
    private static NativeDataReply Cancel(AccountState account,IReadOnlyDictionary<string,string> query)
    {
        var type=NativeProfileData.Field(query,"type");
        if(type is not("taxi" or "dropship"))throw new NativeDataException(400,"Invalid native field: type");
        var save=Current(account);var held=save.TaxiBooking is {} booking&&booking.Dropship==(type=="dropship")?booking:null;
        if(held is null)return NativeDataReply.Json(new JsonObject{["credits"]=save.Snapshot.Credits,["debt"]=save.Profile.Debt,["refund"]=0});
        if(held.Boarded)throw new NativeDataException(409,"The taxi has already departed.");
        var balance=Math.Min(MaximumCredits,checked(save.Snapshot.Credits+held.Cost));
        Commit(account,save with{Snapshot=save.Snapshot with{Credits=balance},TaxiBooking=null});
        Log("taxi.cancelled","Taxi booking cancelled and refunded.",("refund",held.Cost));
        return NativeDataReply.Json(new JsonObject{["credits"]=balance,["debt"]=save.Profile.Debt,["refund"]=held.Cost});
    }

    /// <summary>
    /// The booking reply. EVIDENCE (long-range capture, 2 bookings): the same shape; destination = the other system's market with that system's key,
    /// cost {fixed 100, hyperspace, total}, refund = total, and still hyperspaceDistance 0 and fuelLevel 1.
    /// </summary>
    private static NativeDataReply Reply(AccountState account,NativeCommanderSave save,NativeTaxiBooking booking,long credits,Func<ulong,SystemEconomy?> systems,
        Func<ulong,ulong,uint?>? stationBody,Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>> battlesites,LongRange? longRange)
    {
        var system=systems(booking.System);var carrier=account.NativeFleetCarrier?.Carrier;var zones=battlesites(booking.System);
        var far=booking.DestinationSystem!=0;
        var destination=far?Place(save,booking.DestinationSystem,booking.Destination,systems(booking.DestinationSystem),stationBody,battlesites(booking.DestinationSystem),null,longRange)
            :Place(save,booking.System,booking.Destination,system,stationBody,zones,carrier);
        return NativeDataReply.Json(new JsonObject
        {
            ["credits"]=credits,["debt"]=save.Profile.Debt,
            ["booking"]=new JsonObject
            {
                ["id"]=booking.Id,["type"]=booking.Dropship?"dropship":"taxi",["state"]="booked",["destination"]=destination,
                ["refund"]=booking.Cost,["hyperspaceDistance"]=0,["fuelLevel"]=1,["source"]=Place(save,booking.System,booking.Source,system,stationBody,zones,carrier),
                ["cost"]=new JsonObject{["fixed"]=far?FixedCost:booking.Cost,["hyperspace"]=far?booking.Cost-FixedCost:0,["total"]=booking.Cost}
            }
        });
    }
    /// <summary>
    /// A booking end point {type market, market, name, ua, system, systemAddress, systemName, validLandingPads "", systemKey} (captured order).
    /// EVIDENCE: ua is the station's OWN body address with a zero position (capture 2026-10-31: both client-reported station indices of the
    /// ride's stations, journal Location/SupercruiseExit BodyType Station, equal the booking ua bodies; GAL-27). POLICY: the docked ship's frame
    /// address for its own market; else the station frame resolver (OfflineGameData.StationBody: the client-reported station index, else the
    /// parent body as a logged fallback); else the system address (body 0). The key is the saved key of the current system.
    /// EVIDENCE (dropship bookings): a battlesite settlement's ua is its document arrival (body address, position, rotation) with the frame flag
    /// set; local: the served document's instances.0.arrival of the battlesite (<see cref="FactionConflicts.Battlesite.Arrival"/>).
    /// POLICY (MOD): the owned carrier, when in that system, is named by its callsign and located like a station: its body (the system address for
    /// body 0) with a zero position.
    /// Long-range (<paramref name="longRange"/>, another system than the current one): a surface market is located at its served arrival frame
    /// (EVIDENCE: the captured settlement destination ua carries body, surface position, rotation and the frame flag), a station like an in-system one;
    /// the key is the other system's (<see cref="LongRange.Key"/>).
    /// </summary>
    private static JsonObject Place(NativeCommanderSave save,ulong system,ulong market,SystemEconomy? economy,Func<ulong,ulong,uint?>? stationBody,
        IReadOnlyList<FactionConflicts.Battlesite> zones,NativeOwnedCarrier? owned,LongRange? longRange=null)
    {
        var ship=CurrentShip(save);var carrier=owned is {} value&&value.MarketId==market&&value.SystemAddress==system?value:null;
        var far=longRange is not null&&system!=save.Profile.CurrentSystem;
        string ua;
        if(far&&economy?.Market(market) is {IsSurface:true}&&SurfaceArrival(longRange,system,market) is {} surface)
            ua=NativeLocationStringCodec.Format(surface);
        else if(carrier is not null)
            ua=NativeLocationStringCodec.Format(new NativeLocationStringValue(carrier.BodyAddress!=0?carrier.BodyAddress:system,new(0,0,0),new(0,0,0),false));
        else if(zones.FirstOrDefault(zone=>zone.Market==market).Arrival is {} arrival&&(arrival.Body&SystemMask)==system)
            ua=NativeLocationStringCodec.Format(new NativeLocationStringValue(arrival.Body,new(arrival.X,arrival.Y,arrival.Z),new(arrival.RotX,arrival.RotY,arrival.RotZ),true));
        else
        {
            // GAL-27: the docked ship's own frame first (exact for its market), then the station frame resolver, else the system.
            // A ship frame without body bits (the bare system address) is never used: it would drop the player in open space (review).
            var address=ship.MarketLocation?.MarketId==market&&(ship.Location.Address&SystemMask)==system&&(ship.Location.Address>>55)!=0?ship.Location.Address
                :stationBody?.Invoke(system,market) is {} body?((ulong)body<<55)|system:system;
            ua=NativeLocationStringCodec.Format(new NativeLocationStringValue(address,new(0,0,0),new(0,0,0),false));
        }
        var name=carrier?.Callsign??economy?.Market(market)?.Name??"";var systemName=SystemName(save,system,economy);
        return new JsonObject
        {
            ["type"]="market",["market"]=market,["name"]=name,["ua"]=ua,["system"]=system,["systemAddress"]=system,["systemName"]=systemName,
            ["validLandingPads"]="",["systemKey"]=system==save.Profile.CurrentSystem?save.Profile.CurrentSystemKey:far?longRange!.Key(system):NativeSystemKeys.Text(system)
        };
    }

    private static string SystemName(NativeCommanderSave save,ulong system,SystemEconomy? economy)=>
        economy?.Name??(save.SystemMetadata is {} metadata&&metadata.Address==system?metadata.Name:"");

    /// <summary>
    /// vessel/embark?taxi=1 (no vessel id: EVIDENCE, 1 sample, reply {}): marks the held booking boarded, leaves the on-foot state and pilots no
    /// vehicle. POLICY: without a booking the embark is still accepted (a refused embark would strand the client) and logged.
    /// </summary>
    internal static NativeCommanderSave Embark(NativeCommanderSave save)
    {
        if(save.TaxiBooking is null)Log("taxi.embark.unbooked","Taxi embark without a held booking; accepted.");
        var boarded=NativeLaunchbay.Pilot(save,null);
        var booking=save.TaxiBooking is {} held?held with{Boarded=true}:null;
        return boarded.OnFoot is null&&boarded.TaxiBooking==booking?boarded:boarded with{OnFoot=null,TaxiBooking=booking};
    }
    /// <summary>
    /// vessel/disembark?taxi=1&amp;marketId: the ride ends at the named market. The commander is on foot there, next to the current ship (which
    /// stays where it is docked): <see cref="NativeOnFoot.MarketId"/> holds the market when it is not the ship's. The booking is cleared (its
    /// cost was taken at booking). POLICY: a missing booking or another market is accepted (a refused disembark disconnects the client) and logged.
    /// </summary>
    internal static NativeCommanderSave Disembark(NativeCommanderSave save,ulong market,ulong loadout)
    {
        if(save.TaxiBooking is not {} held||held.Destination!=market)
            Log("taxi.disembark.unexpected","Taxi disembark without a matching booking; the named market is used.",("booked",save.TaxiBooking is null?0:1));
        var ship=CurrentShip(save);
        var foot=new NativeOnFoot(ship.Id,loadout,ship.MarketLocation?.MarketId==market?null:market);
        var left=NativeLaunchbay.Pilot(save,null);
        return left.OnFoot==foot&&left.TaxiBooking is null?left:left with{OnFoot=foot,TaxiBooking=null};
    }

    /// <summary>
    /// vessel/disembark?loadout&amp;taxi=1&amp;vesselLocation&amp;cmdrLocation&amp;cmdrEnvironmentType (no marketId): the dropship has set the commander down
    /// at a ground conflict zone. EVIDENCE (1 sample, 200): vesselLocation = cmdrLocation (the planet surface), cmdrEnvironmentType 0, reply
    /// {currentLoadout} only (located by ua, landed false; no exploration, no lastMarketId); the following savegame upload lists the suit at the
    /// battlesite market {market, departing false}. Local: the commander is on foot at the held dropship booking's destination (the battlesite,
    /// <see cref="NativeOnFoot.MarketId"/>), next to the current ship (still docked at the source), and the booking stays held, unboarded, so the
    /// retreat booking reuses its id (EVIDENCE) and finds the battlesite as its source. POLICY: without a held dropship booking the disembark is
    /// accepted (a refused disembark disconnects the client) and logged; the commander is then on foot without a market.
    /// </summary>
    internal static NativeCommanderSave DropshipDisembark(NativeCommanderSave save,ulong loadout)
    {
        var held=save.TaxiBooking is {Dropship:true} booking?booking:null;
        if(held is null)Log("dropship.disembark.unbooked","Dropship disembark without a held dropship booking; accepted.");
        var ship=CurrentShip(save);
        var market=held is null||ship.MarketLocation?.MarketId==held.Destination?(ulong?)null:held.Destination;
        var foot=new NativeOnFoot(ship.Id,loadout,market);
        var left=NativeLaunchbay.Pilot(save,null);
        // A boarded taxi booking without a dropship one belongs to a ride that is over (as at the other disembarks): dropped.
        var kept=held is not null?held with{Boarded=false}:save.TaxiBooking is {Boarded:true}?null:save.TaxiBooking;
        return left.OnFoot==foot&&left.TaxiBooking==kept?left:left with{OnFoot=foot,TaxiBooking=kept};
    }

    // ---------- B0: the ship follows the ride (MOD, test aid; TAXI.md "Ship follows the ride") ----------
    /// <summary>
    /// Hidden owner switch (GameSettingsRegistry.Internal), off by default: "1", "on" or "true" makes a taxi or dropship ride that ends at a padded
    /// market of the current system also move the commander's current ship there (<see cref="ShipFollows"/>). A deliberate departure from official
    /// behaviour (EVIDENCE: officially the ship stays docked at the source, TAXI.md); meant for the test server. Read once by the host.
    /// </summary>
    internal const string MovesShipVariable="EDO_TAXI_MOVES_SHIP";
    internal static bool MovesShipFromEnvironment()=>Environment.GetEnvironmentVariable(MovesShipVariable)?.Trim().ToLowerInvariant() is "1" or "on" or "true";

    /// <summary>What the ship-follow step reads from the host: the pack market view (as <see cref="Handle"/>), the station frame resolver and the
    /// ground conflict zones of a system (null: none).</summary>
    /// <param name="SurfacePort">A surface market's served arrival frame (flag 1), where a ship parked there stands (NativeShipyardServices.SurfaceFrame).</param>
    internal sealed record ShipFollow(Func<ulong,SystemEconomy?> Systems,Func<ulong,ulong,uint?>? StationBody=null,
        Func<ulong,IReadOnlyList<FactionConflicts.Battlesite>>? Battlesites=null,Func<ulong,ulong,NativeLocationStringValue?>? SurfacePort=null)
    {
        internal NativeShipyardServices.SurfacePlacement Surface=>new(SurfacePort,(system,market)=>Systems(system)?.Market(market)?.IsSurface==true);
    }

    /// <summary>
    /// POLICY (public ship data, not captured): hulls that land on any pad, and hulls that need a medium pad at most, by the internal hull name
    /// (case-insensitive). Every other hull, including one these lists do not know, needs a large pad: an unknown hull is refused rather than
    /// parked at a market it cannot leave.
    /// </summary>
    private static readonly HashSet<string> SmallHulls=new(StringComparer.OrdinalIgnoreCase)
    {
        "SideWinder","Eagle","Hauler","Adder","Empire_Eagle","Viper","Viper_MkIV","CobraMkIII","CobraMkIV","CobraMkV","DiamondBack","DiamondBackXL",
        "Empire_Courier","Vulture","Dolphin","SmallCombat01_NX",
    },MediumHulls=new(StringComparer.OrdinalIgnoreCase)
    {
        "Asp","Asp_Scout","Type6","Type8","Independant_Trader","TypeX","TypeX_2","TypeX_3","Federation_Dropship","Federation_Dropship_MkII","Federation_Gunship",
        "Krait_MkII","Krait_Light","Mamba","FerDeLance","Python","Python_NX","Mandalay","Corsair","LakonMiner",
    };
    /// <summary>The smallest pad <paramref name="hull"/> lands on: 'S', 'M' or 'L' (see <see cref="SmallHulls"/>).</summary>
    internal static char PadSize(string hull)=>SmallHulls.Contains(hull)?'S':MediumHulls.Contains(hull)?'M':'L';
    private static bool Fits(char pad,(int Large,int Medium,int Small) pads)=>pad switch
    {
        'S'=>pads.Large+pads.Medium+pads.Small>0,'M'=>pads.Large+pads.Medium>0,_=>pads.Large>0,
    };

    /// <summary>
    /// B0 (MOD, test aid behind <see cref="MovesShipVariable"/>): after <see cref="Disembark"/> has set the commander down at <paramref name="market"/>
    /// (<paramref name="left"/>, its captured frame recorded), the current ship is placed there exactly as a ship transfer delivers it
    /// (NativeShipyardServices.PlaceAt: the destination frame with a zero position, docked at the market, the source kept as the last location) and
    /// the commander stands beside it (the on-foot record without a market, as <see cref="Disembark"/> leaves it at the ship's own market).
    /// Loadout, cargo, fuel and health are kept. POLICY: free and instant (no fee, no transit time, no inbox message), unlike a transfer: a test aid.
    /// <para>The ship stays where it is (one log line with the reason) when: it is already there; the current vessel is no owned, piloted ship (the
    /// taxi itself is never an owned vessel, so only a launched vehicle or a missing ship qualify); no booking to this market was held; the
    /// ride did not end in its booked system or the ship is in another system than the ride's source (a long-range ride moves it across systems,
    /// TAXI.md "Long-range taxi"); the ship is destroyed, impounded, in transit or has a
    /// vehicle out; it is docked on the owned carrier while a jump is scheduled; the destination is the owned carrier (not served yet), a
    /// battlesite, unknown to the pack, has no landing pad, is no taxi port (megaship, depot, other carrier) or has no pad the hull fits.</para>
    /// </summary>
    /// <param name="ride">The booking held before the disembark (<see cref="Disembark"/> clears it).</param>
    internal static NativeCommanderSave ShipFollows(AccountState account,NativeTaxiBooking? ride,NativeCommanderSave left,ulong market,ShipFollow follow,long now)
    {
        var ship=left.Snapshot.Vessels.FirstOrDefault(value=>value.Id==left.Snapshot.CurrentVesselId);
        if(FollowProblem(account,ride,left,ship,market,follow,now) is {} reason)
        {
            Decision("taxi.ship.stays","The ship stays where it is after the ride.",reason,market,ship);
            return left;
        }
        var (placed,moved)=NativeShipyardServices.PlaceAt(account,left,ship!,market,follow.StationBody,follow.Surface);
        Decision("taxi.ship.moved","The ship followed the ride to its destination.",null,market,ship);
        return placed with{OnFoot=new NativeOnFoot(moved.Id,left.OnFoot!.LoadoutId)};
    }

    /// <summary>A dropship set-down at a ground conflict zone (<see cref="DropshipDisembark"/>) never moves the ship (B0): logged when the switch is on.</summary>
    internal static void ShipStaysAtZone(NativeCommanderSave save)
    {
        var ship=save.Snapshot.Vessels.FirstOrDefault(value=>value.Id==save.Snapshot.CurrentVesselId);
        Decision("taxi.ship.stays","The ship stays where it is after the ride.","battlesite",save.TaxiBooking is {Dropship:true} held?held.Destination:0,ship);
    }

    private static string? FollowProblem(AccountState account,NativeTaxiBooking? ride,NativeCommanderSave left,NativeShipSnapshot? ship,ulong market,ShipFollow follow,long now)
    {
        var system=left.Profile.CurrentSystem;
        if(ship is null||ship.ParentShipId is not null||left.Snapshot.ParentVesselId!=ship.Id)return "no-current-ship";
        if(ship.MarketLocation?.MarketId==market&&(ship.Location.Address&SystemMask)==system)return "already-at-destination";
        if(left.OnFoot is not {MarketId:{} at}||at!=market)return "not-at-destination";
        if(ride is null||ride.Destination!=market)return "no-matching-booking";
        // Long-range (TAXI.md): the ship follows from the ride's source system to its destination system once the ride ended there; any other system
        // pairing (a disembark short of the destination system, a ship left in a third system by an earlier ride) keeps it where it is.
        var shipSystem=ship.Location.Address&SystemMask;
        if(ride.EndSystem!=system||shipSystem!=system&&(ride.DestinationSystem==0||shipSystem!=ride.System))return "other-system";
        if(NativeCombatServices.ShipGone(account.NativeCombat,ship))return "ship-destroyed";
        if(left.Impounds.ContainsKey(ship.Id))return "impounded";
        if(NativeShipyardServices.InTransit(left,ship.Id,now) is not null)return "in-transit";
        if(NativeLaunchbay.Entries(left,ship.Id).Any(entry=>entry.Deployed))return "vehicle-deployed";
        if(account.NativeFleetCarrier.ByMarket(ship.MarketLocation?.MarketId) is {Jump:not null})return "carrier-jump";
        // POLICY: a ship moved onto the owned carrier would need the carrier's docking bookkeeping; not served yet.
        if(account.NativeFleetCarrier.ByMarket(market) is not null||account.NativeFleetCarrier.Carrier?.MarketId==market)return "carrier-destination";
        var zones=follow.Battlesites?.Invoke(system)??[];
        if(zones.Any(zone=>zone.Market==market))return "battlesite";
        var economy=follow.Systems(system);
        if(economy?.Market(market) is not {} destination)return "unknown-market";
        if(destination.Pads.Large+destination.Pads.Medium+destination.Pads.Small<=0)return "no-landing-pad";
        if(Destinations(economy,zones.Select(zone=>zone.Market).ToHashSet()).All(value=>value.MarketId!=market))return "not-a-port";
        return Fits(PadSize(ship.Name),destination.Pads)?null:"pad-too-small";
    }

    /// <summary>
    /// The host pre-pass (NativeLaunchbay.Split, switch on): after <see cref="ShipFollows"/> the client still uploads the current ship at the market
    /// it last loaded until it reloads its fleet (EVIDENCE, TAXI.md: after the captured disembark, and during the ride, the ship entry still names
    /// the source). While the commander is away from the cockpit (on foot, or riding a taxi), the ship cannot move under the client's control, so a
    /// current-ship entry naming another market than the server's is that stale cache (also after two rides without a relog, or a move followed
    /// by a refused one): its location is replaced by the server's (frame and market, no pad metadata), so the upload neither moves the ship back
    /// nor is refused for want of docking authority. An entry naming the server's market passes unchanged. Returns true when it was rewritten.
    /// <para>A stored (not current) ship never moves under the client's control at all. After a buy or a swap at the destination the followed ship
    /// is a stored one (live 2026-11-23: bought a ship beside it), and the client's cache may still name the market it was at before the follow:
    /// an entry naming the ship's server-recorded last market (<see cref="NativeShipSnapshot.LastMarketLocation"/>) is corrected the same way.
    /// Any other market for a stored ship is left to the ordinary upload rules (refused).</para>
    /// </summary>
    internal static bool FollowedShipUpload(NativeCommanderSave save,uint id,JsonObject entry)
    {
        var current=id==save.Snapshot.CurrentVesselId;
        if(current&&save.OnFoot is null&&save.TaxiBooking is not {Boarded:true})return false;
        var ship=save.Snapshot.Vessels.FirstOrDefault(value=>value.Id==id&&value.ParentShipId is null);
        if(ship?.MarketLocation is not {} here)return false;
        if(entry["location"] is not JsonObject location||location["market"] is not JsonValue value||!value.TryGetValue<ulong>(out var uploaded)||uploaded==here.MarketId)
            return false;
        if(!current&&ship.LastMarketLocation?.MarketId!=uploaded)return false;
        location["ua"]=NativeLocationStringCodec.Format(ship.Location);location["market"]=here.MarketId;location.Remove("validLandingPads");
        Decision("taxi.ship.upload-corrected","A stale upload of the followed ship was corrected to its server location.",null,here.MarketId,ship,uploaded);
        return true;
    }

    /// <param name="uploaded">upload-corrected only: the market the client's upload named (its stale cache); "from" is the ship's market before the
    /// decision, which for a correction is the server's market itself.</param>
    private static void Decision(string code,string message,string? reason,ulong market,NativeShipSnapshot? ship,ulong? uploaded=null)
    {
        var fields=new Dictionary<string,string?>{["market"]=market.ToString(CultureInfo.InvariantCulture),["from"]=ship?.MarketLocation?.MarketId.ToString(CultureInfo.InvariantCulture),
            ["vesselId"]=ship?.Id.ToString(CultureInfo.InvariantCulture),["hull"]=ship?.Name};
        if(reason is not null)fields["reason"]=reason;
        if(uploaded is {} sent)fields["uploaded"]=sent.ToString(CultureInfo.InvariantCulture);
        OfflineDiagnostics.Current?.Write("info","business.taxi",code,message,fields);
    }

    /// <summary>
    /// The top-level "taxi" member of a savegame PUT while the commander rides (EVIDENCE: {location, landed}, 3 uploads, the first ~0.4 s before
    /// vessel/embark?taxi=1; the suit entry is absent meanwhile). The taxi is not an owned vessel and its runtime position is not persisted:
    /// the member is checked (only those two keys, a parseable ua in the current system, landed a boolean) and removed by the host pre-pass.
    /// EVIDENCE (ground conflict-zone capture): during a dropship ride the same {location, landed} member is named "dropship" (5 uploads, both
    /// legs); it gets the same check.
    /// </summary>
    internal static void CheckUpload(JsonNode? taxi,ulong currentSystem)
    {
        if(taxi is not JsonObject member||member.Any(pair=>pair.Key is not("location" or "landed")))throw new NativeDataException(400,"Invalid native taxi delta.");
        if(member["landed"] is {} landed&&landed.GetValueKind() is not(JsonValueKind.True or JsonValueKind.False))throw new NativeDataException(400,"Invalid native taxi delta.");
        if(member["location"] is {} location)
        {
            if(location is not JsonValue value||!value.TryGetValue<string>(out var text)||text.Length>512||!NativeLocationStringCodec.TryParse(text,out var frame))
                throw new NativeDataException(400,"Invalid native taxi location.");
            if((frame.Address&SystemMask)!=currentSystem)throw new NativeDataException(409,"A taxi cannot report another system.");
        }
    }

    private static void Log(string code,string message,params (string Key,long Value)[] fields)=>OfflineDiagnostics.Current?.Write("info","business.taxi",code,message,
        fields.ToDictionary(field=>field.Key,field=>(string?)field.Value.ToString(CultureInfo.InvariantCulture)));
}
