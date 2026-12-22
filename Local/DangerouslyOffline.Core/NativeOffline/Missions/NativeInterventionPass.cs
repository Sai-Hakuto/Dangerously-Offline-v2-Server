using DangerouslyOffline.Core.Economy;

namespace DangerouslyOffline.Core;

/// <summary>
/// The intervention offers of a mission board (EDO_INTERVENTION, docs/factions/INTERVENTION-SPEC.md 4.3; off: <see cref="INativeMissionWorld.Interventions"/> is null and this
/// class is never reached). Runs right after the event director's pass, with its own byte stream per intervention, board, giver and slot, so no earlier offer moves. The
/// director places first; the two share <see cref="NativeMissionServices.MaximumEventOffers"/> per board (T12), so the board's offer bound is unchanged.
/// <list type="bullet">
/// <item>Giver: the intervening faction only, on boards in its source system.</item>
/// <item>Destinations: stations of the target with a mission board and a medium or large pad (<see cref="NativeMissionHandIn.Possible"/>), never a carrier market (T17);
/// read only when the target is in memory, else the target is warmed and no offer is placed now (T13).</item>
/// <item>Families (S1, proven live): Courier (Mission_Courier_Expansion), Delivery (its base name: the client has no _Expansion name for it), Salvage (Mission_Salvage_Expansion
/// with its official cargo when the opt-in SalvageCrisis family is on, else the base Salvage). Reward × 1.3; the family's own deadline, never past the window end + 12 h.</item>
/// <item>Held cap (T7): a commander holding <see cref="InterventionModel.HeldCap"/> intervention missions gets none.</item>
/// </list>
/// </summary>
internal static class NativeInterventionPass
{
    internal static readonly string[] Families=["Courier","Delivery","Salvage"];
    internal const string CourierName="Mission_Courier_Expansion";
    internal const double RewardFactor=1.3;
    private const long Hour=3600,MinimumSeconds=2*Hour,GraceSeconds=12*Hour;

    /// <summary>The offers of this board, in placement order (at most <paramref name="room"/>); empty when no intervention runs from this system or its target is cold.</summary>
    internal static IReadOnlyList<NativeDirectorPass.Placement> Build(NativeMissionContext board,NativeInterventionMissions source,INativeMissionWorld world,SystemEconomy here,
        IReadOnlyList<StarsystemFaction> givers,uint boardNumber,NativeMissionGate gate,int room,AccountState account,Func<ulong,bool>? locked=null)
    {
        var placed=new List<NativeDirectorPass.Placement>();
        if(room<=0||givers.Count==0||NativeInterventionMissions.HeldCapReached(account))return placed;
        foreach(var record in source.Running(board.System))
        {
            if(locked?.Invoke(record.Target)==true)continue;
            var ordinal=-1;
            for(var i=0;i<givers.Count;i++)if(givers[i].Name==record.Faction){ordinal=i;break;}
            if(ordinal<0)continue;
            var giver=givers[ordinal];
            if(NativeMissionServices.TargetDestinations(world,here,record.Target,board.Market) is not {Count:>0} targets)
            {
                source.Warm?.Invoke(record.Target);
                continue;
            }
            var deadline=Math.Max(board.Now+MinimumSeconds,source.UntilUnix(record)+GraceSeconds);
            for(var slot=0;slot<Families.Length&&placed.Count<room;slot++)
            {
                var stream=NativeDirectorPass.Stream(NativeDirectorRealised.Mix(Seed(record.Id)^NativeDirectorRealised.Mix(boardNumber)^NativeDirectorRealised.Mix(giver.Id)^(ulong)(slot+1)*0x9E37_79B9_7F4A_7C15UL));
                var context=board with{Random=stream,Test=null,Live=null,Destinations=targets};
                if(Make(Families[slot],context,giver,ordinal,gate) is not {} offer)continue;
                offer.Intervention=record.Id;
                if(offer.Family=="Courier")offer.StateName=CourierName;
                if(!context.VanillaLike)
                {
                    offer.BaseReward=Math.Round(offer.BaseReward*RewardFactor,MidpointRounding.AwayFromZero);
                    foreach(var option in offer.Options)option.Credits=Math.Round(option.Credits*RewardFactor,MidpointRounding.AwayFromZero);
                }
                offer.Expiry=Math.Min(offer.Expiry,deadline);
                placed.Add(new(offer,giver,stream));
            }
            if(placed.Count>=room)break;
        }
        return placed;
    }
    /// <summary>One offer of a family, built by its own code over the target's destinations; null when the gate does not enable it or it cannot build one.</summary>
    private static NativeMissionOffer? Make(string key,NativeMissionContext context,StarsystemFaction giver,int ordinal,NativeMissionGate gate)
    {
        if(key=="Salvage"&&NativeMissionFamilies.Find("SalvageCrisis") is NativeSalvageCrisisFamily crisis&&gate.Enabled(crisis))
            return crisis.Expansion(crisis.Scoped(context),giver).FirstOrDefault();
        if(NativeMissionFamilies.Find(key) is not {} family||!gate.Enabled(family))return null;
        return family.Generate(family.Scoped(context),giver,ordinal).FirstOrDefault();
    }
    /// <summary>A stable 64-bit seed of an intervention id (FNV-1a).</summary>
    private static ulong Seed(string id)
    {
        var hash=0xCBF2_9CE4_8422_2325UL;
        foreach(var c in id){hash^=c;hash*=0x0000_0100_0000_01B3UL;}
        return hash;
    }
}
