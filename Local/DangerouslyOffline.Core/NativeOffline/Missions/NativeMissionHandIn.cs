using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// Where a mission can be handed in (owner report 2026-11-20, TEST: a passenger mission was sent to Haber's Inheritance in Kuanes, a planetary outpost
/// whose pack row lists only Dock, Autodock, Flight Controller, Station Operations and Station Menu; docked there the client showed no mission board,
/// so the mission could not be handed in).
/// <para><b>Rule.</b> A family whose turn-in is a landing at its destination (<see cref="NativeMissionFamily.LandsAtDestination"/>: courier, delivery,
/// passenger and every variant on their graphs, including the lounge families) only targets a station that has a medium or large pad
/// (<see cref="NativeMissionPads.Landable"/>) AND a mission board (<see cref="NativeMissionDestination.MissionBoard"/>). Every other family hands in at
/// its giver (the only other <see cref="NativeMissionFamily.TurnInTarget"/>), so its targets need no board: massacre, assassination, scan and on-foot
/// settlement targets are unchanged.</para>
/// <para><b>Mission board.</b> The mission depot (turn-in) is reached from the mission board or the passenger lounge; the lounge is the same board
/// (RPC80 PassengerBoard) and has no service of its own (no lounge key in <see cref="EconomyMappers.DocumentServices"/>). So the board is the starsystem
/// document's "missions" service, from the pack's "Missions" (or "Missions Generated"). EVIDENCE (economy pack 2026-10-29, shards 599, 4c1 and a3b):
/// every docking station with "Missions Generated" also lists "Missions"; 350 planetary outposts and 550 settlements list "Missions" without "Missions
/// Generated"; 38 planetary outposts, 6 planetary ports and 20 settlements with a medium or large pad list neither (Haber's Inheritance is one).
/// A market with no service list at all is unknown and kept (the pack has such rows only for markets without pads, which no landing family targets).</para>
/// <para>Not required: a commodity market for deliveries (the cargo is handed in at the mission depot, not sold) and a separate passenger lounge.</para>
/// </summary>
internal static class NativeMissionHandIn
{
    /// <summary>Whether a pack market has a mission board: "Missions" or "Missions Generated" in its service list; an empty list (unknown) counts as one.</summary>
    internal static bool Board(EconomyMarket market)=>market.Services.Count==0||market.HasService("Missions")||market.HasService("Missions Generated");
    /// <summary>Whether a mission can be handed in at a destination by landing there: a medium or large pad and a mission board.</summary>
    internal static bool Possible(NativeMissionDestination value)=>NativeMissionPads.Landable(value)&&value.MissionBoard;
    /// <summary>
    /// Whether an offer's hand-in station (the destination, for a family that lands there) has a mission board, read from the pack market (a board built
    /// before this rule may still hold such an offer until it expires). Giver hand-ins, offers without a destination and markets the pack does not list
    /// are kept. <paramref name="cache"/> holds the answers of one query.
    /// </summary>
    internal static bool Served(INativeMissionWorld world,NativeMissionFamily family,NativeMissionOffer offer,Dictionary<(ulong,ulong),bool>? cache=null)
    {
        if(!family.LandsAtDestination||offer.DestinationSystem==0||offer.DestinationMarket==0)return true;
        var key=(offer.DestinationSystem,offer.DestinationMarket);
        if(cache?.TryGetValue(key,out var known)==true)return known;
        var result=world.System(offer.DestinationSystem)?.Market(offer.DestinationMarket) is not {} market||Board(market);
        if(cache is not null)cache[key]=result;
        return result;
    }
}
