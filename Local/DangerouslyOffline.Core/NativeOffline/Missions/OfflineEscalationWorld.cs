using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The host's view the war escalation needs (docs/TW-WAR-BOARDS-SPEC.md section 15.2): seeding candidates from the route catalogue (names, id64, coordinates of the
/// populated systems) and the neighbour index (populated systems near the war file's systems), minus the host's exclusions (the owner's colonies, permit
/// systems). Null while either index still builds, so the engine retries at its next evaluation. No shard is read.
/// </summary>
/// <param name="reported">The coordinates a client journal reported for a system (an unpopulated system near a front, where hunting-ground signals appear), or null.</param>
internal sealed class OfflineEscalationWorld(Func<NativeMissionNeighbourIndex?> neighbours,Func<NativeCarrierRouteCatalog?> catalogue,Func<ulong,bool> excluded,
    Func<ulong,(double X,double Y,double Z)?>? reported=null):INativeEscalationWorld
{
    /// <summary>At most this many neighbours per war-file system are considered.</summary>
    internal const int MaximumNeighbours=64;

    public IReadOnlyList<NativeEscalationCandidate>? Candidates(IReadOnlyList<string>? seeds,IReadOnlyList<NativeThargoidWar.WarSystem> file,double radiusLy)
    {
        if(catalogue() is not {} names)return null;
        var found=new List<NativeEscalationCandidate>();
        if(seeds is {Count:>0})
        {
            // The owner's names: a name the catalogue does not know exactly is skipped (the front needs the id64).
            foreach(var seed in seeds)
                if(names.Exact(seed,null) is {} row)found.Add(new(names.Address(row),names.Name(row),names.Coords(row)));
        }
        else
        {
            if(neighbours() is not {} grid)return null;
            foreach(var listed in file)
            {
                var address=listed.Address!=0?listed.Address&FactionIdentity.SystemMask:names.Exact(listed.Name,null) is {} named?names.Address(named):0;
                if(address==0)continue;
                var point=grid.Coordinates(address)??(names.Row(address) is {} at?names.Coords(at):null);
                if(point is not {} centre)continue;
                foreach(var near in grid.Near(centre,address,radiusLy,MaximumNeighbours))
                    if(names.Row(near.System) is {} row)found.Add(new(names.Address(row),names.Name(row),names.Coords(row)));
            }
        }
        return found.Where(candidate=>!excluded(candidate.Address)).ToArray();
    }

    /// <summary>The populated indexes first, then the journal's reported position: a kill in an unpopulated system within the hunting radius of a front counts
    /// only when one of them knows where that system is (docs/TW-WAR-BOARDS-SPEC.md section 15.3).</summary>
    public (double X,double Y,double Z)? Coordinates(ulong address)=>
        neighbours()?.Coordinates(address)??(catalogue() is {} names&&names.Row(address) is {} row?((double X,double Y,double Z)?)names.Coords(row):null)??reported?.Invoke(address);
}
