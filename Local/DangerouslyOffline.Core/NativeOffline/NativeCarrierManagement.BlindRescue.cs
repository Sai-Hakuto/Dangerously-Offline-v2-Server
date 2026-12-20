using System.Globalization;
using DangerouslyOffline.Client;
using DangerouslyOffline.Client.Storage;

namespace DangerouslyOffline.Core;

/// <summary>
/// The owner's rescue point of the last blind jump he rode (EDO_CARRIER_BLIND_ABOARD): his native save position just before the ride-along moved
/// him (<see cref="NativeCarrierManagement.Carry"/> changes the current system and its key, the commander frame and the frames of the vessels at
/// the carrier). <c>/carrier rescue</c> or the management op <c>carrier/blind-rescue</c> puts him back there (<see cref="NativeCarrierManagement.BlindRescue"/>).
/// The latest one only; cleared by a rescue.
/// </summary>
public sealed class NativeBlindRescue
{
    public ulong CarrierId{get;set;}
    public ulong CurrentVesselId{get;set;}
    public ulong FromSystem{get;set;}
    public string FromSystemKey{get;set;}="";
    /// <summary>The commander frame before the jump (docked at the carrier: the carrier's frame at its old pose).</summary>
    public NativeLocationStringValue Location{get;set;}
    public ulong ToSystem{get;set;}
    public long CreatedUnix{get;set;}
    /// <summary>The carrier's arrival time of the latest blind hop the record covers; a later arrival (anything else) makes the record stale.</summary>
    public long ArrivalUnix{get;set;}
}

/// <summary>What a blind-jump rescue did: Done, else the refusal Code (no-record, no-commander, jumping, unservable, inconsistent) and its Message.</summary>
internal sealed record BlindRescueOutcome(bool Done,string Code,string Message,ulong System=0);

internal sealed partial class NativeCarrierManagement
{
    /// <summary>Internal TEST switch (GameSettingsRegistry.Internal): 1/on/true lets the owner ride a blind jump (rescue point kept); off refuses it.</summary>
    internal const string BlindAboardVariable="EDO_CARRIER_BLIND_ABOARD";
    /// <summary>The owner may ride a blind jump (<see cref="BlindAboardVariable"/>); false: refused while aboard, cancelled if he boards later.</summary>
    internal bool BlindAboard{get;set;}
    internal static bool BlindAboardFromValue(string? value)=>value?.Trim().ToLowerInvariant() is "1" or "on" or "true";
    internal static bool BlindAboardFromEnvironment()=>BlindAboardFromValue(Environment.GetEnvironmentVariable(BlindAboardVariable));

    /// <summary>
    /// Keeps the owner's pre-jump position of a blind ride-along (<paramref name="before"/>, the save Carry started from) as the rescue point. A
    /// record of the same carrier already there (a further blind hop) is kept: its system is the last known-safe one; only the hop's arrival
    /// time and destination advance.
    /// </summary>
    private static void RecordBlindRescue(AccountState account,NativeOwnedCarrier carrier,NativeCarrierJump jump,NativeCommanderSave before,long arrival,long now)
    {
        if(account.NativeFleetCarrier.BlindRescue is {} kept&&kept.CarrierId==carrier.Id)
        {
            kept.ArrivalUnix=arrival;kept.ToSystem=jump.SystemAddress;
            OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.blind.aboard","The owner rides a further blind jump; the first rescue point is kept.",
                new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["from"]=Number(before.Profile.CurrentSystem),["to"]=Number(jump.SystemAddress),
                    ["rescueSystem"]=Number(kept.FromSystem)});
            return;
        }
        account.NativeFleetCarrier.BlindRescue=new NativeBlindRescue
        {
            CarrierId=carrier.Id,CurrentVesselId=before.Snapshot.CurrentVesselId,FromSystem=before.Profile.CurrentSystem,FromSystemKey=before.Profile.CurrentSystemKey,
            Location=before.Snapshot.Location,ToSystem=jump.SystemAddress,CreatedUnix=now,ArrivalUnix=arrival,
        };
        OfflineDiagnostics.Current?.Write("warning","business.carrier","carrier.blind.aboard",
            "The owner rides a blind jump (unproven pose); a rescue point was recorded (/carrier rescue).",
            new Dictionary<string,string?>{["carrierId"]=Number(carrier.Id),["from"]=Number(before.Profile.CurrentSystem),["to"]=Number(jump.SystemAddress),
                ["bodyAddr"]=Number(jump.BodyAddress),["vesselId"]=Number(before.Snapshot.CurrentVesselId)});
    }

    private static void ClearBlindRescue(AccountState account,string reason)
    {
        if(account.NativeFleetCarrier.BlindRescue is not {} rescue)return;
        account.NativeFleetCarrier.BlindRescue=null;
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.blind.rescue.cleared","The blind-jump rescue point no longer applies and was cleared.",
            new Dictionary<string,string?>{["carrierId"]=Number(rescue.CarrierId),["system"]=Number(rescue.FromSystem),["reason"]=reason});
    }

    /// <summary>The rescue with this server's hyperspace resolver (authored metadata restored as a jump would).</summary>
    internal BlindRescueOutcome BlindRescue(AccountState account,long now)=>BlindRescue(account,now,resolveDestination);

    /// <summary>
    /// <c>/carrier rescue</c> and the management op <c>carrier/blind-rescue</c> (POLICY, owner request 2026-11-25): moves the commander back to the
    /// recorded rescue point (<see cref="NativeBlindRescue"/>): current system and key as before the jump, in the current ship (current and parent
    /// vessel the same, not on foot), undocked (no market) in space at the recorded frame; the commander ships' active flag follows the unchanged
    /// current vessel. Validated like a jump commit; commander revision +1; the record is cleared. Refused without a record, without a native
    /// commander, while the recorded carrier is mid-jump (departed, not arrived), or when the system cannot be served (<paramref name="resolve"/>).
    /// </summary>
    internal static BlindRescueOutcome BlindRescue(AccountState account,long now,HyperspaceDestinationResolver? resolve)
    {
        if(account.NativeFleetCarrier?.BlindRescue is not {} rescue)return new(false,"no-record","No blind-jump rescue point is recorded.");
        if(account.NativeSave is not {} save)return new(false,"no-commander","There is no native commander to move.");
        // The record only holds while it describes the commander's situation: the same carrier, no arrival since, the same ship.
        if(account.NativeFleetCarrier.ById(rescue.CarrierId) is not {} carrier)
        {ClearBlindRescue(account,"carrier-gone");return new(false,"stale","The carrier of the blind jump is no longer yours; the rescue point was cleared.");}
        if(carrier.Jump is {} jump&&now>=jump.DepartureUnix)return new(false,"jumping","The carrier is jumping; try again after it arrives.");
        if(carrier.ArrivalUnix>rescue.ArrivalUnix)
        {ClearBlindRescue(account,"later-arrival");return new(false,"stale","The carrier has arrived somewhere since the blind jump; the rescue point was cleared.");}
        var recorded=save.Snapshot.Vessels.FirstOrDefault(ship=>ship.Id==rescue.CurrentVesselId);
        var shipName=recorded is null?"the ship you rode the blind jump in":"your "+recorded.Name;
        if(save.OnFoot is not null||save.Snapshot.CurrentVesselId!=rescue.CurrentVesselId||save.Snapshot.ParentVesselId!=save.Snapshot.CurrentVesselId)
            return new(false,"not-in-ship","Board "+shipName+" in space first (not on foot, not in an SRV or another ship).");
        if(recorded is not {} current)return new(false,"inconsistent","The save has no current ship.");
        NativeSystemMetadata? metadata=null;
        if(save.Profile.CurrentSystem==rescue.FromSystem)metadata=save.SystemMetadata;
        else
        {
            bool servable;
            try{servable=resolve is null||resolve(account,rescue.FromSystem,out metadata);}
            catch(NativeDataException){servable=false;}
            if(!servable)return new(false,"unservable","The rescue system cannot be served locally.");
        }
        var vessels=save.Snapshot.Vessels.Select(ship=>ship.Id!=current.Id?ship:ship with
        {
            Location=rescue.Location,MarketLocation=null,LastLocation=ship.Location,LastMarketLocation=ship.MarketLocation??ship.LastMarketLocation
        }).ToArray();
        var candidate=save with
        {
            Profile=save.Profile with{CurrentSystem=rescue.FromSystem,CurrentSystemKey=rescue.FromSystemKey},
            Snapshot=save.Snapshot with{Vessels=vessels,Location=rescue.Location,ParentVesselId=current.Id},
            SystemMetadata=metadata?.Address==rescue.FromSystem?metadata:null
        };
        if(account.Commander.Revision==long.MaxValue)return new(false,"inconsistent","The commander revision cannot advance.");
        try{candidate.ValidateCurrent(new AccountState{NativeUserId=account.NativeUserId,NativeSave=candidate,Commander=account.Commander});}
        catch(Exception error)when(error is ArgumentException or InvalidOperationException or OverflowException or NativeDataException)
        {return new(false,"inconsistent","The rescued save would be inconsistent ("+error.GetType().Name+").");}
        account.NativeSave=candidate;account.Commander.Revision=checked(account.Commander.Revision+1);
        account.NativeFleetCarrier.BlindRescue=null;
        OfflineDiagnostics.Current?.Write("info","business.carrier","carrier.blind.rescued","The commander was moved back to the blind-jump rescue point.",
            new Dictionary<string,string?>{["carrierId"]=Number(rescue.CarrierId),["system"]=Number(rescue.FromSystem),["from"]=Number(save.Profile.CurrentSystem),
                ["vesselId"]=Number(current.Id)});
        return new(true,"rescued","Moved back to the system the blind jump left ("+rescue.FromSystem.ToString(CultureInfo.InvariantCulture)
            +"), in your ship in open space. Relog (main menu, then continue) to load there.",rescue.FromSystem);
    }
}
