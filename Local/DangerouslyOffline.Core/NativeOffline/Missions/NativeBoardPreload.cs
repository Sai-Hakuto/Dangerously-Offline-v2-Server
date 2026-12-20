using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

internal static partial class NativeMissionServices
{
    internal readonly record struct BoardRead(ulong Address,bool Market);

    /// <summary>Addresses only, never shared catalog or account objects. Plan under the store lease,
    /// load the pack outside it, then build at most one system document in each subsequent read.
    /// Real placement and mission eligibility are rechecked by WorldInputs at publication.</summary>
    internal static BoardRead[] DraftReads(AccountState pilot,INativeMissionWorld world,ulong system,NativeMissionGate gate)
    {
        if(pilot.NativeSave is not {} save||world.System(system) is not {} here)return [];
        var seen=new HashSet<ulong>{system};
        var output=new List<BoardRead>();
        void Add(ulong raw,bool market)
        {
            var address=raw&FactionIdentity.SystemMask;
            if(address!=0&&seen.Add(address))output.Add(new(address,market));
        }
        // Preserve the ordinary destination preference: faction homes, stored ships, close neighbours.
        var shards=new HashSet<int>{EconomyPack.ShardKey(system)};
        var homes=(world.Factions(system)??[]).Select(f=>f.HomeSystem);
        foreach(var address in homes.Concat(save.Snapshot.Vessels.Select(v=>v.Location.Address&FactionIdentity.SystemMask)).Distinct().Take(256))
        {
            if(output.Count>=MaximumDestinationSystems-1)break;
            if(address==0||address==system)continue;
            if(world.Coordinates(address) is {} point&&here.Coords is {} origin&&Distance(origin,point)>DestinationLy+CandidateMarginLy)continue;
            Add(address,true);
            shards.Add(EconomyPack.ShardKey(address));
        }
        if(here.Coords is {} at)
        {
            var probes=0;
            foreach(var near in world.Neighbours(system,at,DestinationLy,MaximumNeighbours))
            {
                if(probes>=MaximumNeighbourProbes)break;
                if(seen.Contains(near.System)||!shards.Contains(EconomyPack.ShardKey(near.System)))continue;
                Add(near.System,true);probes++;
            }
        }
        // Group long-distance reads by shard and prefer the current shard. The cache also serves
        // the current system, stations and other foreground requests. Leave at least a third free.
        using var display=NativeMissionDisplay.Scope(NativeGameLanguage.Russian(pilot),world);
        var enabled=NativeMissionFamilies.Enabled(gate).ToArray();
        var hunters=enabled.OfType<NativeMegashipFamily>().ToArray();
        var tours=enabled.Any(f=>f is NativeSightseeingFamily);
        if(hunters.Length!=0)
        {
            var targets=NativeMegashipFamily.TargetSystems(world,here,hunters,false);
            foreach(var target in tours?targets.Take(NativeStarsystemCatalog.BuiltCapacity/4):targets)Add(target.Key,false);
        }
        if(tours)
        {
            var stops=NativeSightseeingFamily.Prospects(world,here);
            // Rotate candidate order per board so the budget cannot permanently exclude the same distant stops.
            var sequence=pilot.NativeMissions.LastBoard;
            foreach(var region in stops.GroupBy(stop=>EconomyPack.ShardKey(stop.System))
                .OrderByDescending(g=>shards.Contains(g.Key)).ThenBy(g=>RotatingSeat(sequence,unchecked((ulong)g.Key))))
                foreach(var stop in region.OrderBy(s=>RotatingSeat(sequence,s.System)))Add(stop.System,false);
        }
        return output.Take(NativeStarsystemCatalog.BuiltCapacity*2/3).ToArray();
    }
}
