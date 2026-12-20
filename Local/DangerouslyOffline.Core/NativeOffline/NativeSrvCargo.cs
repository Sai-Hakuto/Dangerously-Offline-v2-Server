using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The SRV cargo hold and its transfer to the ship (Rhino slice R3, docs/srv/RHINO.md). No SRV cargo exchange was ever captured.
/// <list type="bullet">
/// <item>EVIDENCE (client text roleswitch_cargo_description): "When boarding, any cargo stored on your SRV will be transferred to your ship. If
/// there is no available ship cargo space, you must jettison any SRV cargo before boarding." codex text surfacemining_description_14: recovered
/// minerals go to the SRV's onboard refinery and are processed into cargo.</item>
/// <item>INFERENCE: the SRV refinery uses PUT cargo/refinery/process with requestingVesselID = the launched SRV's vehicle id
/// (<see cref="NativeRefinery"/>); its completed tonnes join this hold, not the ship's. The hold is served in that route's &lt;inventory&gt;.</item>
/// <item>EVIDENCE (LAUNCHBAY.md): vehicle/dock carries cargoQty (0 for every captured Scarab/Scorpion/Nomad dock): only a count, no rows. So the
/// server keeps the rows itself (<see cref="NativeMiningLedger.VehicleHolds"/>, keyed by vehicle id) and cargoQty is a cross-check only: it
/// never creates cargo.</item>
/// <item>POLICY (dock): every row that fits the ship's free capacity moves (whole tonnes, merged into the ship's stacks). Rows that do not fit
/// stay in the server's SRV hold (not lost) and move on a later dock; <c>srv.cargo.overflow</c> is logged. The dock itself is never refused.</item>
/// <item>POLICY (capacity, INFERENCE): the loadout's cargo racks by the ship rule 2^size (the Rhino: Int_CargoRack_Size6_Class1 64 t +
/// Int_CargoRack_Size3_Class1 8 t = 72 t). The Scarab and Scorpion have no refinery, so nothing reaches their hold here.</item>
/// <item>POLICY (loss): the hold and the SRV refinery bins go with the vehicle (fighter/death with its id, commander/death vesselType=vehicle, a
/// specialise into another vehicle).</item>
/// </list>
/// </summary>
internal static class NativeSrvCargo
{
    /// <summary>A deployed bay vehicle of the commander's current ship, with its loadout; null when <paramref name="vehicleId"/> is not one.</summary>
    internal static (NativeLaunchbayEntry Entry,NativeLaunchbay.Loadout Loadout)? Deployed(NativeCommanderSave save,uint vehicleId)
    {
        if(NativeLaunchbay.Entries(save,save.Snapshot.CurrentVesselId).FirstOrDefault(value=>value.VehicleId==vehicleId&&value.Deployed) is not {} entry)return null;
        return NativeLaunchbay.Find(entry.Template,entry.Variant) is {} loadout?(entry,loadout):null;
    }
    /// <summary>Any bay entry (deployed or not) of the current ship with this vehicle id.</summary>
    internal static bool InBay(NativeCommanderSave save,uint vehicleId)=>NativeLaunchbay.Entries(save,save.Snapshot.CurrentVesselId).Any(value=>value.VehicleId==vehicleId);
    /// <summary>The vehicle's refinery module name in lower case ("" without one): the Rhino's Int_RefinerySRV_Size1_Class3.</summary>
    internal static string Refinery(NativeLaunchbay.Loadout loadout)=>loadout.Modules.Select(slot=>slot.Module?.Name)
        .FirstOrDefault(name=>name?.StartsWith("int_refinery",StringComparison.OrdinalIgnoreCase)==true)?.ToLowerInvariant()??"";
    private static readonly Regex RackSize=new("^Int_CargoRack_Size([0-9])_",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    /// <summary>The vehicle's hold capacity in tonnes (see the class remarks).</summary>
    internal static long Capacity(NativeLaunchbay.Loadout loadout)=>loadout.Modules.Select(slot=>slot.Module?.Name??"").Select(name=>RackSize.Match(name))
        .Where(match=>match.Success).Sum(match=>1L<<int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture));
    /// <summary>The commander piloting a deployed vehicle of the current ship: that entry, else null.</summary>
    internal static NativeLaunchbayEntry? Piloted(NativeCommanderSave save)=>
        NativeLaunchbay.Entries(save,save.Snapshot.CurrentVesselId).FirstOrDefault(value=>value.Deployed&&value.PlayerControlled);

    /// <summary>
    /// The dock transfer (<see cref="NativeShipyardServices"/> vehicle/dock): returns the candidate with the fitting rows in the ship's hold, and the
    /// rows left in the SRV. The caller commits the candidate first and then stores <c>Left</c> (<see cref="NativeMiningLedger.SetHold"/>).
    /// </summary>
    internal static (NativeCommanderSave Candidate,IReadOnlyList<NativeCargoSnapshot> Left,long Moved) Transfer(NativeCommanderSave candidate,uint shipId,IReadOnlyList<NativeCargoSnapshot> hold)
    {
        if(hold.Count==0)return(candidate,[],0);
        var ship=candidate.Snapshot.Vessels.Single(value=>value.Id==shipId);
        var free=Math.Max(0,NativeStationModel.CargoCapacity(ship)-ship.Cargo.Sum(row=>(long)row.Quantity));
        var moved=new List<NativeCargoSnapshot>();var left=new List<NativeCargoSnapshot>();long count=0;
        foreach(var row in hold)
        {
            var take=(uint)Math.Min(row.Quantity,Math.Max(0,free-count));
            if(take>0){moved.Add(Part(row,take));count+=take;}
            if(take<row.Quantity)left.Add(Part(row,row.Quantity-take));
        }
        if(count==0)return(candidate,left,0);
        var changed=ship with{Cargo=NativeStationModel.MergeCargo([..ship.Cargo,..moved])};
        return(candidate with{Snapshot=candidate.Snapshot with{Vessels=candidate.Snapshot.Vessels.Select(value=>value.Id==shipId?changed:value).ToArray()}},left,count);
    }
    /// <summary>A part of a row; its value scales with the quantity.</summary>
    internal static NativeCargoSnapshot Part(NativeCargoSnapshot row,uint quantity)=>quantity==row.Quantity?row:
        row with{Quantity=quantity,TotalValue=checked((long)((Int128)row.TotalValue*quantity/row.Quantity))};

    internal static void Log(string level,string name,string message,Dictionary<string,string?> fields)=>
        OfflineDiagnostics.Current?.Write(level,"business.mining",name,message,fields);
    internal static string Number(long value)=>value.ToString(CultureInfo.InvariantCulture);
}

public sealed partial class NativeMiningLedger
{
    internal const int MaximumVehicleHolds=32,MaximumHoldRows=64;
    internal const long MaximumHoldTonnes=100_000;
    /// <summary>The SRV holds (<see cref="NativeSrvCargo"/>), the most recently changed last. Null (omitted) until an SRV first holds cargo.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public List<NativeVehicleHold>? VehicleHolds{get;set;}

    /// <summary>The vehicle's hold rows (empty when none).</summary>
    internal IReadOnlyList<NativeCargoSnapshot> Hold(uint vehicle)=>VehicleHolds?.FirstOrDefault(value=>value.VehicleId==vehicle)?.Cargo??[];
    /// <summary>Stores the vehicle's hold; an empty hold removes its record.</summary>
    internal void SetHold(uint vehicle,IEnumerable<NativeCargoSnapshot> cargo)
    {
        var rows=cargo.Where(row=>row.Quantity>0).ToList();
        var list=VehicleHolds??=[];
        list.RemoveAll(value=>value.VehicleId==vehicle);
        if(rows.Count>0)list.Add(new(){VehicleId=vehicle,Cargo=rows});
        if(list.Count>MaximumVehicleHolds)list.RemoveRange(0,list.Count-MaximumVehicleHolds);
        if(list.Count==0)VehicleHolds=null;
    }
    /// <summary>Drops a lost vehicle's hold and refinery bins.</summary>
    internal void ForgetVehicle(uint vehicle)
    {
        VehicleHolds?.RemoveAll(value=>value.VehicleId==vehicle);
        if(VehicleHolds is {Count:0})VehicleHolds=null;
        Forget(vehicle);
    }

    private bool ValidHolds()=>VehicleHolds is null||VehicleHolds is {Count:<=MaximumVehicleHolds} holds
        &&holds.All(value=>value is {VehicleId:not 0,Cargo:{Count:>0 and <=MaximumHoldRows} rows}
            &&rows.All(row=>row is {Commodity.Length:>0 and <=NativeRefinery.MaximumType,Quantity:>0}&&row.TotalValue>=0)
            &&rows.Sum(row=>(long)row.Quantity)<=MaximumHoldTonnes)
        &&holds.Select(value=>value.VehicleId).Distinct().Count()==holds.Count;
}
public sealed class NativeVehicleHold
{
    public uint VehicleId{get;set;}
    public List<NativeCargoSnapshot> Cargo{get;set;}=[];
}
