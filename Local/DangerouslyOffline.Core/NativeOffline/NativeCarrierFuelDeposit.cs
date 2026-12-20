using System.Globalization;
using System.Text.Json;
using DangerouslyOffline.Client;

namespace DangerouslyOffline.Core;

/// <summary>
/// The Tritium Depot donation: PUT fleetcarrier/fuel/deposit (was 404 + carrier.route.unserved). Design and evidence: CARRIER-VENDOR.md, section
/// "Tritium Depot (fuel/deposit)".
/// <para>EVIDENCE (client 334925, Ghidra proj-b): the carrier fuel contact (ctor 1E826C0, "CarrierFuelContact", request object method 3 = PUT
/// "2.0/elite/fleetcarrier/fuel/deposit" at +0x270); sender 1F66680: held = the ship's tritium count (cargo component vt+0x18, with the stolen
/// flag of the selected stack), qty = min(requested, held), finalQty = held - qty, then builder 340C5A0 appends &amp;fleetCarrierId= (U64, +0x260)
/// &amp;commodityName= ("Tritium", raw) &amp;shipId= (U32, +0x258) &amp;qty= &amp;finalQty= (U32) &amp;stolen= (bool), and right after sending calls
/// the cargo component's vt+0x70 with qty (INFERENCE: an optimistic local removal). The reply handler 1EAEDC0 (via vt+0x78 1F178C0) parses the body
/// first, whatever the status: a JSON object root goes to the same cargo component's vt+0x140(body, 1) (the method the market/trade reply handler
/// 1E266E0 feeds the market/trade reply to, whose served inventory + lastModified are live-proven) and to the carrier component's vt+0x50 (the
/// fleetcarrier/info parser 145BE20: top-level "fleetcarrier"). Only on 2xx it then sends the telemetry EDCarrierFuelDonation {Amount, Owner} and
/// writes the journal CarrierDepositFuel {CarrierID, Amount = the requested qty, Total = the carrier record's fuel after the parse (vt+0xF0)}
/// (key hashes e02b31b1, 4ca04a9a, a771a2f9, 0e2de2e9 resolved by djb2). No official reply was captured.</para>
/// <para>LOCAL POLICY reply (success and refusal alike, so the client's optimistic removal is always corrected): {fleetCarrierId, marketId (decimal
/// strings, as every owner reply), fleetcarrier: the carrier's info members (owner view for the owner, visitor view otherwise; fuel = the depot
/// after the deposit), inventory: the donor's authoritative hold (market/trade's item shape), lastModified}. A refusal carries the same members
/// with its 4xx status (no carrier member when the carrier is unknown).</para>
/// <para>LOCAL POLICY rules: the carrier is any player-owned carrier the state holds (the donor's own or another account's, for co-op); the donor must
/// be docked at its market, name Tritium, own the tritium (mission cargo excluded) and send stolen=0 (the save keeps no stolen flag, as market/trade);
/// shipId, when sent, names the current ship; finalQty, when sent, equals held - qty. The depot is capped at its capacity: min(qty, capacity - fuel)
/// is moved and only that leaves the hold (the journal's Amount still shows the requested qty); a full depot refuses.</para>
/// </summary>
internal sealed partial class NativeCarrierManagement
{
    internal const string FuelDeposit=Root+"fuel/deposit";
    internal const string Tritium="tritium";

    /// <summary>PUT fleetcarrier/fuel/deposit; null for any other path. <paramref name="state"/> resolves a carrier of another account.</summary>
    internal NativeDataReply? HandleFuelDeposit(DatabaseState state,AccountState account,string method,string path,IReadOnlyDictionary<string,string> query,byte[] body)
    {
        if(path!=FuelDeposit)return null;
        Log(path,method,query,body);
        NativeProfileData.OwnCommander(account,query);
        NativeProfileData.Verb(method,"PUT");
        if(!ulong.TryParse(NativeProfileData.Field(query,"fleetCarrierId"),NumberStyles.None,CultureInfo.InvariantCulture,out var carrierId)||carrierId==0)
            throw new NativeDataException(400,"Invalid native field: fleetCarrierId");
        var owner=account.NativeFleetCarrier?.ById(carrierId) is not null?account
            :state.Accounts.Values.FirstOrDefault(other=>!other.Disabled&&other.NativeFleetCarrier?.ById(carrierId) is not null);
        var carrier=owner?.NativeFleetCarrier?.ById(carrierId);
        var save=NativeStationModel.Current(account);
        var now=clock();
        var current=save.ExportCurrent(account).Snapshot;
        var vessel=current.Vessels.Single(value=>value.Id==current.CurrentVesselId);
        static bool Donatable(NativeCargoSnapshot row)=>!NativeCargoDocuments.IsMission(row)&&string.Equals(row.Commodity,Tritium,StringComparison.OrdinalIgnoreCase);
        var held=vessel.Cargo.Where(Donatable).Sum(row=>(long)row.Quantity);
        var missionHeld=vessel.Cargo.Where(row=>NativeCargoDocuments.IsMission(row)&&string.Equals(row.Commodity,Tritium,StringComparison.OrdinalIgnoreCase)).Sum(row=>(long)row.Quantity);
        NativeDataReply Refused(int status,string reason,string message)
        {
            // The counts make a live refusal explain itself (e.g. whether the client's finalQty counted mission tritium, or an unresolved shipId).
            var fields=new Dictionary<string,string?>{["route"]="fuel/deposit",["reason"]=reason,["httpStatus"]=Number(status),
                ["owner"]=ReferenceEquals(owner,account)?"true":"false",["held"]=Number(held),["missionHeld"]=Number(missionHeld),
                ["qty"]=query.GetValueOrDefault("qty"),["finalQty"]=query.GetValueOrDefault("finalQty"),["shipId"]=query.GetValueOrDefault("shipId"),
                ["currentShip"]=Number((long)current.CurrentVesselId),["fuel"]=carrier is null?null:Number(carrier.Fuel)};
            OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.fuel.deposit.refused",message,fields);
            return new(status,DepositReply(account,owner,carrier,now,message));
        }
        if(carrier is null)return Refused(404,"unknown-carrier","No player fleet carrier with this id is simulated locally.");
        if(NativeStationModel.DockedMarket(save)!=carrier.MarketId)return Refused(409,"not-docked","The commander is not docked at that fleet carrier.");
        if(!string.Equals(NativeProfileData.Field(query,"commodityName").Trim(),Tritium,StringComparison.OrdinalIgnoreCase))
            return Refused(400,"commodity","The Tritium Depot takes tritium only.");
        if(!uint.TryParse(NativeProfileData.Field(query,"qty"),NumberStyles.None,CultureInfo.InvariantCulture,out var quantity)||quantity==0)
            return Refused(400,"qty","Invalid native field: qty");
        if(query.GetValueOrDefault("stolen") is "1" or "true" or "True")return Refused(409,"stolen","Stolen cargo is not modelled by the local save.");
        if(query.TryGetValue("shipId",out var shipText)&&(!uint.TryParse(shipText,NumberStyles.None,CultureInfo.InvariantCulture,out var ship)||ship!=save.Snapshot.CurrentVesselId))
            return Refused(409,"ship","The deposit names another ship than the current one.");
        if(held<quantity)return Refused(409,"cargo","The ship holds less tritium than the deposit.");
        if(query.TryGetValue("finalQty",out var finalText)&&(!long.TryParse(finalText,NumberStyles.None,CultureInfo.InvariantCulture,out var final)||final!=held-quantity))
            return Refused(409,"final-qty","The deposit's final quantity differs from the local cargo.");
        var free=(long)carrier.FuelCapacity-carrier.Fuel;
        if(free<=0)return Refused(409,"depot-full","The carrier's Tritium Depot is full.");
        var moved=(uint)Math.Min(quantity,free);

        // Validate everything, then commit the hold (as market/trade sells) and only then the depot.
        var cargo=vessel.Cargo.ToList();
        var remaining=moved;
        for(var index=0;index<cargo.Count&&remaining>0;)
        {
            var row=cargo[index];
            if(!Donatable(row)||row.Quantity==0){index++;continue;}
            var take=Math.Min(row.Quantity,remaining);remaining-=take;
            var left=row.Quantity-take;
            if(left==0){cargo.RemoveAt(index);continue;}
            cargo[index]=row with{Quantity=left,TotalValue=checked((long)((Int128)row.TotalValue*left/row.Quantity))};
            index++;
        }
        var previous=(Save:account.NativeSave,Cargo:account.Commander.Cargo,Revision:account.Commander.Revision);
        if(account.Commander.Revision==long.MaxValue)return Refused(409,"revision","Native inventory revision exhausted.");
        var baseline=account.NativeSave!;
        var vessels=baseline.Snapshot.Vessels.Select(value=>value.Id==baseline.Snapshot.CurrentVesselId?value with{Cargo=cargo.ToArray()}:value).ToArray();
        var candidate=baseline with{Snapshot=baseline.Snapshot with{Vessels=vessels}};
        try
        {
            account.NativeSave=candidate;
            account.Commander.Cargo=cargo.Select((row,index)=>new InventoryStack{Id=NativeCommanderProjection.CargoKey(index),Name=row.Commodity,Quantity=checked((int)row.Quantity),Category="cargo"}).ToList();
            account.Commander.Revision=checked(previous.Revision+1);
            candidate.ValidateCurrent(account);
        }
        catch
        {
            account.NativeSave=previous.Save;account.Commander.Cargo=previous.Cargo;account.Commander.Revision=previous.Revision;
            throw;
        }
        carrier.Fuel+=(int)moved;
        // The served version follows the change (as every owner change; the fuel is an info member).
        carrier.ModifiedUnix=Math.Max(now,carrier.ModifiedUnix+1);
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.fuel.deposit","Tritium donated to a fleet carrier's Tritium Depot.",
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["owner"]=ReferenceEquals(owner,account)?"true":"false",["requested"]=Number(quantity),
                ["moved"]=Number(moved),["held"]=Number(held),["fuel"]=Number(carrier.Fuel),["capacity"]=Number(carrier.FuelCapacity)});
        return new(200,DepositReply(account,owner,carrier,now,null));
    }

    /// <summary>The deposit reply (see the class remarks): ids and the carrier view when the carrier is known, the donor's inventory, lastModified, a refusal message.</summary>
    private string DepositReply(AccountState donor,AccountState? owner,NativeOwnedCarrier? carrier,long now,string? message)
    {
        using var inventory=NativeMarketServices.Inventory(donor);
        NativeSyntheticPlayers.CarrierView? view=null;
        var mine=ReferenceEquals(owner,donor);
        if(owner is not null&&carrier is not null&&NativeCarrierVendor.OwnedView(owner,carrier,now,mine?NpcTradeOptions:null) is {} full)
            view=mine?full:full with{Owner=null};   // a visitor sees the visitor members only
        return NativeSyntheticPlayers.Render(writer=>
        {
            writer.WriteStartObject();
            if(view is not null)
            {
                WriteIds(writer,view);
                WriteOwnerView(writer,view,SystemKey(donor,carrier!.SystemAddress));
            }
            writer.WritePropertyName("inventory");inventory.RootElement.WriteTo(writer);
            writer.WriteStartObject("lastModified");writer.WriteNumber("sec",now);writer.WriteNumber("ms",0);writer.WriteEndObject();
            if(message is not null)writer.WriteString("message",message);
            writer.WriteEndObject();
        });
    }
}
