using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The live market rows of one board build. A system is tiny next to the full pack shard; keep only the systems, never the shards,
/// and release them with the generation context. A new board observes a fresh BGS state. No offers or ledgers retain this object.
/// </summary>
internal sealed class NativeBoardSystems(INativeMissionWorld world,NativeBoardBudget? budget)
{
    private readonly Dictionary<ulong,SystemEconomy?> systems=[];

    internal void Remember(IEnumerable<SystemEconomy> destinations)
    {
        foreach(var row in destinations)systems[row.Address]=row;
    }

    internal SystemEconomy? Read(ulong address)
    {
        if(!systems.TryGetValue(address,out var system))systems[address]=system=world.System(address);
        return system;
    }

    /// <summary>Charge the chosen hub before any passenger or war rule dereferences it. Missing is distinct from deferred:
    /// a known absent system still uses the table's normal fallback. A deferred offer may be retried on the next board.</summary>
    internal bool AdmitHub(ulong address,bool surface=false)
    {
        if(budget?.Allows("routes",!systems.ContainsKey(address)&&world.SystemCold(address)||surface&&world.DocumentCold(address))==false)return false;
        Read(address);
        return true;
    }
}
