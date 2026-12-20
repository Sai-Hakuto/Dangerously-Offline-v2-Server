using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>Persisted wording, not navigation or landing eligibility. Unknown preserves the caller's legacy form.</summary>
public enum NativeMissionDestinationKind { Unknown, Station, Port, Settlement, MegaShip }

internal static class NativeMissionDestinationText
{
    internal static NativeMissionDestinationKind Classify(EconomyMarket market)=>Classify(market.Type,market.IsSurface,
        StarsystemDocumentBuilder.StationType(market.Type,market.PrimaryEconomy,market.Services.Count>0).PoiType=="onFootSettlement");
    // Captured ordinary outposts use STATION (including type 21). Do not substitute OUTPOST merely because its loc key exists.
    // POLICY for uncaptured combinations: settlement and megaship use their existing client localisation keys.
    internal static NativeMissionDestinationKind Classify(string type,bool surface=false,bool settlement=false)
    {
        type=type.Trim();
        if(settlement||type.Contains("Settlement",StringComparison.OrdinalIgnoreCase))
            return NativeMissionDestinationKind.Settlement;
        if(surface||type.Contains("Planetary",StringComparison.OrdinalIgnoreCase)||type.Contains("Surface",StringComparison.OrdinalIgnoreCase)
            ||type.Equals("CraterOutpost",StringComparison.OrdinalIgnoreCase)||type.Equals("CraterPort",StringComparison.OrdinalIgnoreCase))
            return NativeMissionDestinationKind.Port;
        if(type.Equals("MegaShip",StringComparison.OrdinalIgnoreCase)||type.Equals("Mega Ship",StringComparison.OrdinalIgnoreCase))return NativeMissionDestinationKind.MegaShip;
        return type.ToLowerInvariant() switch
        {
            "coriolis" or "coriolis starport" or "orbis" or "orbis starport" or "ocellus" or "ocellus starport" or "outpost"
                or "asteroidbase" or "asteroid base" or "starport" or "bernal" or "dodec"=>NativeMissionDestinationKind.Station,
            _=>NativeMissionDestinationKind.Unknown,
        };
    }

    /// <summary>Change only the destination label. The caller retains its captured value grammar, parameter type and extra records.</summary>
    internal static string Key(string legacy,NativeMissionDestinationKind kind)
    {
        if(kind is not (NativeMissionDestinationKind.Station or NativeMissionDestinationKind.Port or NativeMissionDestinationKind.Settlement or NativeMissionDestinationKind.MegaShip))return legacy;
        // Ordinary planetary ports are also called STATION in captured courier/delivery and passenger redirect records.
        // Keep that family-specific form and its suffix, rather than reinterpreting PORT as a universal surface rule.
        if(kind is NativeMissionDestinationKind.Station or NativeMissionDestinationKind.Port)return legacy;
        // No settlement/megaship pickup/dropoff suffix keys exist in the checked localisation. Use the base label (POLICY).
        return kind==NativeMissionDestinationKind.Settlement?"$MISSIONUTIL_CONTRACT_GOTO_SETTLEMENT;":"$MISSIONUTIL_CONTRACT_GOTO_MEGA_SHIP;";
    }
}
