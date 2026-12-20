using DangerouslyOffline.NativeFormat.Replication;

namespace DangerouslyOffline.Core;

/// <summary>C.A.C.S. space cover. The client controls the AI. Only the declared opposing team is hostile.</summary>
internal readonly record struct CarrierCombatCover(ulong Frame,double X,double Y,double Z,long Reported,long Expires)
{
    internal const double Range=15_000,ZoneRange=40_000;

    internal static CarrierCombatCover? Read(AccountState account,CarrierSupportSettings settings,long now)
    {
        if(!settings.Enabled||!settings.CombatCover||!NativeContentBuild.LawAndDisorder(account)
            ||account.NativeFleetCarrier?.Carrier is not {Jump:null,IsSquadron:false,Position:{Length:3} p} carrier
            ||account.NativeSave is not {OnFoot:null} save||carrier.SystemAddress!=save.Profile.CurrentSystem
            ||save.Snapshot.Vessels.FirstOrDefault(ship=>ship.Id==save.Snapshot.CurrentVesselId) is not {MarketLocation:null})return null;
        var ship=save.Snapshot.Location;
        var reported=account.LastSavegameUploadUnix;
        if(reported<=0||reported>now||now-reported>settings.MaxPositionAgeSeconds||ship.FrameFlag||
            ship.Address!=carrier.BodyAddress||ship.Address==0||!Near(p[0]-ship.Position.X,p[1]-ship.Position.Y,p[2]-ship.Position.Z,Range))return null;
        return new(ship.Address,p[0],p[1],p[2],reported,reported+settings.MaxPositionAgeSeconds);
    }
    private static bool Near(double x,double y,double z,double range)=>x*x+y*y+z*z<=range*range;
    internal bool Present(ScenarioPose zone,long now)=>now>=Reported&&now<=Expires&&Frame==zone.Anchor
        &&Near(zone.X-X,zone.Y-Y,zone.Z-Z,ZoneRange);

    // The High recording has both the allied faction slot and an explicit opposing team list.
    internal static ScenarioEvent Assign(ScenarioEvent arrival,string team,ulong faction)
    {
        if(team is not ("TeamA" or "TeamB")||faction is 0 or ulong.MaxValue)throw new ArgumentException("Missing combat side.");
        return arrival with{Bag=arrival.Bag with{
            Strings=[..arrival.Bag.Strings.Where(x=>x.Key is not (8 or 26)),new(8,team),new(26,team+"Spawn")],
            Ids=[..arrival.Bag.Ids.Where(x=>x.Key!=6),new(6,faction)],
            StringLists=[new(0,["ObjectiveObject","Conflict"]),new(6,[team=="TeamA"?"TeamB":"TeamA"])]}};
    }
}
