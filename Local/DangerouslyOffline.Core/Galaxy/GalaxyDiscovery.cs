using DangerouslyOffline.Client;
using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core.Galaxy;

/// <summary>Who discovered the community-known bodies (spec 2026-11-01-galaxy-deep-tier-design.md section 2; GALAXY-STORE.md "Deep tier").</summary>
public enum GalaxyDiscoveryMode
{
    /// <summary>Default ("like at game launch"): bodies of populated systems and systems with stations stay discovered and mapped; every other body
    /// known only from the community packs (body pack, deep pack, the packs' own overlays) is undiscovered and unmapped.</summary>
    Fresh,
    /// <summary>The rule before the deep tier: every community-known body counts as discovered and mapped (no first-discovery bonus).</summary>
    Known,
}

/// <summary>The discovery switch <see cref="Variable"/> (launcher profile testOptIns) and its settled-system rule.</summary>
public static class GalaxyDiscovery
{
    public const string Variable="EDO_DISCOVERY_MODE";
    private static int reported;

    /// <summary>"known" = <see cref="GalaxyDiscoveryMode.Known"/>; absent, empty or "fresh" = <see cref="GalaxyDiscoveryMode.Fresh"/>; another value is
    /// reported once and read as the default.</summary>
    public static GalaxyDiscoveryMode Parse(string? value)
    {
        switch(value?.Trim().ToLowerInvariant())
        {
            case "known":return GalaxyDiscoveryMode.Known;
            case null or "" or "fresh":return GalaxyDiscoveryMode.Fresh;
            default:
                if(Interlocked.Exchange(ref reported,1)==0)
                    OfflineDiagnostics.Current?.Write("warning","data.authority","galaxy.discovery.mode","EDO_DISCOVERY_MODE is neither fresh nor known; fresh is used.",
                        new Dictionary<string,string?>{["value"]=value});
                return GalaxyDiscoveryMode.Fresh;
        }
    }
    public static GalaxyDiscoveryMode FromEnvironment()=>Parse(Environment.GetEnvironmentVariable(Variable));

    /// <summary>
    /// POLICY (maintainer, spec section 2): a settled system keeps its bodies discovered and mapped in <see cref="GalaxyDiscoveryMode.Fresh"/>: the economy
    /// pack lists a population above 0 or a market that is not a fleet carrier, or a station layer (station pack, overlays) lists a station that is
    /// not a fleet carrier. Carriers alone do not settle a system (they park anywhere).
    /// </summary>
    public static bool Settled(SystemEconomy? economy,IEnumerable<GalaxyStation> stations)
        =>economy is {Population:>0}||economy?.Markets.Any(market=>!market.IsFleetCarrier)==true||stations.Any(station=>!station.Carrier);
}
