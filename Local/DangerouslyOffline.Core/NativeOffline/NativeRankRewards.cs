using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// What a rank unlocks (RANKS.md "Rank rewards"): the navy hulls of a station shipyard and the rank-granted system permits.
/// Ranks are the ladder indices of <see cref="NativeProfileLedger.Ranks"/> (0-based, as the client's rankup_label_* texts).
/// </summary>
internal static class NativeRankRewards
{
    /// <summary>EVIDENCE: the captured shipyard/ships/list unavailableReason of a stocked hull above the commander's navy rank.</summary>
    internal const string InsufficientRank="Insufficient Rank";

    /// <summary>
    /// The factionId of a rank-locked unavailableShips entry. EVIDENCE: Empire 2 (Empire_Trader, Cutter in the captured lists).
    /// INFERENCE: Federation 3, the server's superpower id (<see cref="FactionIdentity.Federation"/>); no Federal lock was captured.
    /// </summary>
    internal static ulong NavyFaction(string navy)=>navy=="federation"?FactionIdentity.Federation:FactionIdentity.Empire;

    /// <summary>The navy rule of a hull the commander's rank does not reach yet; null for an ungated hull or a reached rank.</summary>
    internal static (string Navy,int Rank)? ShipLock(AccountState account,string shipName)=>
        NativeCarrierContractRules.RankLocks.TryGetValue(shipName,out var rule)&&account.NativeProfile.Ranks.GetValueOrDefault(rule.Navy)<rule.Rank?rule:null;

    /// <summary>One rank-granted system permit: granted when any of <see cref="Ladders"/> reaches <see cref="Rank"/>.</summary>
    internal sealed record PermitRule(uint Id,string Name,IReadOnlyList<string> Ladders,int Rank);

    private static readonly string[] Federation=["federation"],Empire=["empire"],Pilot=["combat","trade","explore","soldier","exobiologist"];
    /// <summary>
    /// Permit ids and names: EVIDENCE, the official GET resources/permits (hex descriptions decoded). The client's own texts tie them to
    /// the navies (permit_*_denied: "Federal authorised", "Imperial security clearance"; mission_*_permit rewards; Shinrarta's
    /// "high rank with the Pilots' Federation"), but name no rank. Ranks: SOURCED (public permit tables: Inara, the community wiki),
    /// consistent with one captured commander (Federation 12, Empire 5, trade Elite) who held every Federal one, Achenar and Founders
    /// World and neither Summerland nor Facece. Founders World (Shinrarta Dezhra): Elite (8) in any pilot ladder.
    /// </summary>
    internal static readonly IReadOnlyList<PermitRule> Permits=
    [
        new(5,"Sol",Federation,4),            // Petty Officer
        new(8,"Beta Hydri",Federation,5),     // Chief Petty Officer
        new(30,"Vega",Federation,5),          // Chief Petty Officer
        new(16,"PLX 695",Federation,6),       // Warrant Officer
        new(22,"Ross 128",Federation,7),      // Ensign
        new(19,"Exbeur",Federation,8),        // Lieutenant
        new(6,"Hors",Federation,10),          // Post Commander
        new(13,"Achenar",Empire,4),           // Squire
        new(11,"Summerland",Empire,7),        // Baron
        new(12,"Facece",Empire,10),           // Earl
        new(52,"Founders World",Pilot,8),     // Elite
    ];

    /// <summary>Elite (8) in any Pilots' Federation ladder: the Founders World rule, and the owner's rule that Elite opens every permit but the
    /// unkeyed story ones (NativePermitShop.GrantElite, docs/PERMITS.md).</summary>
    internal static bool Elite(AccountState account)=>Pilot.Any(ladder=>account.NativeProfile.Ranks.GetValueOrDefault(ladder)>=8);

    /// <summary>
    /// Appends every rank-granted permit the commander's ranks reach and does not hold yet (owned ids first, new ones in table order; never removed: ranks do
    /// not fall). Idempotent; returns the ids added. Called after a promotion (NativeRanks.AddPoints) and in the main-menu window, so an
    /// existing high-rank save gets its permits at the next login.
    /// </summary>
    internal static IReadOnlyList<uint> Grant(AccountState account,string source)
    {
        var profile=account.NativeProfile;var added=new List<uint>();
        foreach(var rule in Permits)
            if(!profile.SystemPermits.Contains(rule.Id)&&rule.Ladders.Any(ladder=>profile.Ranks.GetValueOrDefault(ladder)>=rule.Rank))
            {
                profile.SystemPermits.Add(rule.Id);added.Add(rule.Id);
            }
        if(added.Count>0)
            OfflineDiagnostics.Current?.Write("info","rank","rank.permits.granted","Rank permits granted.",new Dictionary<string,string?>
                {["source"]=source,["permits"]=string.Join(",",added.Select(id=>id.ToString(CultureInfo.InvariantCulture)))});
        return added;
    }
}
