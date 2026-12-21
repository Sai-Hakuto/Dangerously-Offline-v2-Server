namespace DangerouslyOffline.Core;

/// <summary>
/// Stock 4.5 campaign. The opening is authored so the first login can request the AX digest before
/// the route indexes finish loading. Later fronts use the normal populated neighbour and exclusion filters.
/// The three 25 ly regions are disjoint. Reconstructing the region from saved coordinates keeps old saves valid.
/// </summary>
internal static class NativeThargoidCampaign
{
    internal const string Setting="campaign";
    private sealed record Origin(ulong Address,string Name,(double X,double Y,double Z) Coords,NativeEscalationStage Stage);
    private static readonly Origin[] Origins=
    [
        new(6681123623626,"Deciat",(122.625,-0.8125,-47.28125),NativeEscalationStage.Invasion),
        new(216054883492,"Asterope",(-80.15625,-144.09375,-333.375),NativeEscalationStage.Alert),
        new(13870731240993,"Coalsack Sector VU-O b6-6",(418.65625,24.25,304.5625),NativeEscalationStage.Incursion),
    ];

    // A user's edited war file remains authoritative, including explicit tiers, station or reward changes.
    internal static bool Stock(NativeThargoidWar war)=>
        war.Here is null&&war.BoardTabs==NativeThargoidBoardTabs.Thargoid&&war.RewardScale==1&&war.MassacreRadiusLy==20&&war.NeighbourRadiusLy==20
        &&war.FileSystems is [{Phase:NativeThargoidWarPhase.Invasion,Titan:false,AxZones:null} entry]
        &&entry.Address==Origins[0].Address&&entry.Stations.Count==1
        &&entry.Stations.TryGetValue("Garay Terminal",out var state)&&state==NativeThargoidStationState.UnderAttack;

    internal static bool Fresh(NativeEscalationState state)=>state is {LastSeen:0,NextSeedAt:0,Fronts.Count:0,Retired.Count:0};

    internal static IReadOnlyList<NativeThargoidWar.WarSystem> Centres{get;}=Origins.Select(o=>
        new NativeThargoidWar.WarSystem(o.Address,o.Name,NativeThargoidWarPhase.Alert,new Dictionary<string,NativeThargoidStationState>())).ToArray();

    internal static IEnumerable<NativeEscalationFront> Opening(long now,NativeEscalationPolicy policy)=>
        Origins.Take(policy.MaximumFronts).Select(o=>new NativeEscalationFront
            {Address=o.Address,System=o.Name,Coords=o.Coords,Stage=o.Stage,Since=now,Changed=now});

    // Filter after time transitions so a region vacated on this tick can receive a new wave.
    internal static bool Available(NativeEscalationCandidate candidate,NativeEscalationState state,double radius)
    {
        var region=Region(candidate.Address,candidate.Coords,radius);
        return region!=0&&!state.Fronts.Any(f=>Region(f.Address,f.Coords,radius)==region);
    }

    private static ulong Region(ulong address,(double X,double Y,double Z)? coords,double radius)
    {
        foreach(var origin in Origins)
        {
            if(NativeEscalationMachine.Same(address,origin.Address))return origin.Address;
            if(coords is not {} p)continue;
            var (x,y,z)=(origin.Coords.X-p.X,origin.Coords.Y-p.Y,origin.Coords.Z-p.Z);
            if(x*x+y*y+z*z<=radius*radius)return origin.Address;
        }
        return 0;
    }
}
